using System;
using System.Collections.Generic;
using System.Linq;
using LiteMonitor.Contracts;
using LiteMonitor.Core;

namespace LiteMonitor.src.Core.Alerts
{
    /// <summary>
    /// T06：把一组规则接到一次采集批次上。只负责采样/状态机，不负责 UI 或通知。
    /// 同一批次只递增一次 BatchId，避免多规则各自计时造成抖动。
    /// </summary>
    public sealed class AlertRuntime
    {
        private AlertEvaluator _evaluator = new();
        private long _batchId;
        private IReadOnlyList<AlertRule>? _rulesSnapshot;
        private readonly Dictionary<string, AlertRule> _previousRules = new(StringComparer.Ordinal);
        private readonly HashSet<string> _presentRuleIds = new(StringComparer.Ordinal);
        private readonly List<string> _removedRuleIds = new();
        private readonly Dictionary<string, HashSet<string>> _devicesByMetric = new(StringComparer.Ordinal);

        // 快照时间戳与 UI 消费时刻不是同一时间轴：首个批次建立映射，
        // 后续批次只按源时间推进，排队/重绘延迟不能算作越限持续。
        private double? _sourceOriginMonoMs;
        private DateTimeOffset _sourceOriginWall;
        private int? _lastSnapshotEpoch;
        private int? _lastEvaluatedEpoch;
        private long _lastEvaluatedBatchId;

        public string SessionId { get; } = Guid.NewGuid().ToString("N");

        public long CurrentBatchId => _batchId;

        /// <summary>
        /// 按快照批次和稳定设备标识评估告警。规则改变时重新评估当前批次。
        /// </summary>
        public IReadOnlyList<AlertTransition> Evaluate(
            IReadOnlyList<AlertRule> rules,
            HardwareSnapshot snapshot,
            DateTimeOffset now)
        {
            if (rules == null || snapshot == null)
                return Array.Empty<AlertTransition>();

            if (_lastEvaluatedEpoch == snapshot.SessionEpoch && snapshot.BatchId < _lastEvaluatedBatchId)
                return Array.Empty<AlertTransition>();

            bool rulesChanged = ApplyRuleSetChange(rules);
            if (!rulesChanged
                && _lastEvaluatedEpoch == snapshot.SessionEpoch
                && _lastEvaluatedBatchId == snapshot.BatchId)
            {
                return Array.Empty<AlertTransition>();
            }

            if (_lastSnapshotEpoch != snapshot.SessionEpoch)
            {
                _lastSnapshotEpoch = snapshot.SessionEpoch;
                _sourceOriginMonoMs = null;
                _devicesByMetric.Clear();
            }

            var samples = HardwareSnapshotValueIndex.ForSnapshot(snapshot);

            long batchId = snapshot.BatchId;
            string sessionId = "snapshot:" + snapshot.SessionEpoch;
            List<AlertTransition>? transitions = null;
            var present = new HashSet<string>(StringComparer.Ordinal);

            foreach (AlertRule rule in rules)
            {
                if (rule == null || !rule.Enabled) continue;

                if (!_devicesByMetric.TryGetValue(rule.MetricKey, out HashSet<string>? known))
                    _devicesByMetric[rule.MetricKey] = known = new(StringComparer.Ordinal);

                present.Clear();
                foreach (MetricSample sample in samples.GetSamples(rule.MetricKey))
                {
                    if (string.IsNullOrWhiteSpace(sample.StableDeviceId) ||
                        !present.Add(sample.StableDeviceId))
                        continue;

                    known.Add(sample.StableDeviceId);
                    bool good = sample.Quality == SampleQuality.Good && sample.Value.HasValue &&
                        float.IsFinite(sample.Value.Value) &&
                        sample.SampleAgeMs <= rule.MaxSampleInterval.TotalMilliseconds;
                    DateTimeOffset at = MapObservedAt(
                        snapshot.TimestampMonoMs - Math.Max(0, sample.SampleAgeMs), now);
                    EvaluateDevice(rule, sample.StableDeviceId, sample.Value, good,
                        at, sessionId, batchId, ref transitions);
                }

                DateTimeOffset observedAt = MapObservedAt(snapshot.TimestampMonoMs, now);
                foreach (string missing in known)
                {
                    if (!present.Contains(missing))
                        EvaluateDevice(rule, missing, null, false, observedAt, sessionId, batchId, ref transitions);
                }
                if (known.Count == 0)
                    EvaluateDevice(rule, "default", null, false, observedAt, sessionId, batchId, ref transitions);
            }

            _lastEvaluatedEpoch = snapshot.SessionEpoch;
            _lastEvaluatedBatchId = snapshot.BatchId;
            return (IReadOnlyList<AlertTransition>?)transitions ?? Array.Empty<AlertTransition>();
        }

        private void EvaluateDevice(
            AlertRule rule,
            string deviceId,
            double? value,
            bool valid,
            DateTimeOffset observedAt,
            string sessionId,
            long batchId,
            ref List<AlertTransition>? transitions)
        {
            var alertSample = new AlertSample(
                rule.MetricKey,
                deviceId,
                value,
                observedAt,
                sessionId,
                batchId,
                IsValid: valid);

            IReadOnlyList<AlertTransition> result = _evaluator.Evaluate(rule, alertSample);
            if (result.Count > 0)
            {
                transitions ??= new List<AlertTransition>();
                transitions.AddRange(result);
            }
        }

        private DateTimeOffset MapObservedAt(double sourceMonoMs, DateTimeOffset now)
        {
            if (sourceMonoMs <= 0) return now;

            if (!_sourceOriginMonoMs.HasValue)
            {
                _sourceOriginMonoMs = sourceMonoMs;
                _sourceOriginWall = now;
                return now;
            }

            // 源时间倒退（旧批次/时钟异常）时按源时间原样映射；评估器会
            // 丢弃倒序样本，不会倒扣持续时间。
            return _sourceOriginWall.AddMilliseconds(
                sourceMonoMs - _sourceOriginMonoMs.Value);
        }

        private bool ApplyRuleSetChange(IReadOnlyList<AlertRule> rules)
        {
            bool changed = false;
            _presentRuleIds.Clear();
            foreach (AlertRule rule in rules)
            {
                if (rule == null || string.IsNullOrWhiteSpace(rule.RuleId)) continue;
                _presentRuleIds.Add(rule.RuleId);
                if (_previousRules.TryGetValue(rule.RuleId, out AlertRule? previous))
                {
                    if (!ReferenceEquals(previous, rule) && !RuleBehaviorEquals(previous, rule))
                    {
                        // 同一 RuleId 的阈值/方向/持续/采样窗变化，旧 Pending 不能沿用。
                        _evaluator.ResetRule(rule.RuleId);
                        _previousRules[rule.RuleId] = rule;
                        changed = true;
                    }
                    else if (!ReferenceEquals(previous, rule))
                    {
                        _previousRules[rule.RuleId] = rule;
                    }
                }
                else
                {
                    _previousRules[rule.RuleId] = rule;
                    changed = true;
                }
            }

            if (_previousRules.Count > _presentRuleIds.Count)
            {
                _removedRuleIds.Clear();
                foreach (string existingId in _previousRules.Keys)
                {
                    if (!_presentRuleIds.Contains(existingId))
                    {
                        _removedRuleIds.Add(existingId);
                    }
                }

                for (int i = 0; i < _removedRuleIds.Count; i++)
                {
                    string removed = _removedRuleIds[i];
                    _evaluator.ResetRule(removed);
                    _previousRules.Remove(removed);
                    changed = true;
                }
            }

            _rulesSnapshot = rules;
            return changed;
        }

        private static bool RuleBehaviorEquals(AlertRule a, AlertRule b)
        {
            return string.Equals(a.MetricKey, b.MetricKey, StringComparison.Ordinal)
                && a.Direction == b.Direction
                && BitConverter.DoubleToInt64Bits(a.TriggerThreshold) == BitConverter.DoubleToInt64Bits(b.TriggerThreshold)
                && BitConverter.DoubleToInt64Bits(a.RecoveryThreshold) == BitConverter.DoubleToInt64Bits(b.RecoveryThreshold)
                && a.TriggerDuration == b.TriggerDuration
                && a.RecoveryDuration == b.RecoveryDuration
                && a.MaxSampleInterval == b.MaxSampleInterval
                && a.NotificationCooldown == b.NotificationCooldown
                && a.ReminderInterval == b.ReminderInterval
                && a.Enabled == b.Enabled
                && a.Muted == b.Muted;
        }

        public IReadOnlyList<AlertTransition> Evaluate(
            IReadOnlyList<AlertRule> rules,
            Func<string, double?> readValue,
            DateTimeOffset now)
        {
            if (rules == null || rules.Count == 0 || readValue == null)
                return Array.Empty<AlertTransition>();

            if (!ReferenceEquals(_rulesSnapshot, rules))
            {
                _rulesSnapshot = rules;
                _evaluator = new AlertEvaluator();
                _batchId = 0;
            }

            long batchId = ++_batchId;
            var transitions = new List<AlertTransition>();
            foreach (AlertRule rule in rules)
            {
                if (rule == null || !rule.Enabled) continue;

                double? value = readValue(rule.MetricKey);
                bool valid = value.HasValue && double.IsFinite(value.Value);
                var sample = new AlertSample(
                    rule.MetricKey,
                    "default",
                    value,
                    now,
                    SessionId,
                    batchId,
                    IsValid: valid);

                transitions.AddRange(_evaluator.Evaluate(rule, sample));
            }

            return transitions;
        }

        public void Reset()
        {
            _evaluator = new AlertEvaluator();
            _batchId = 0;
            _previousRules.Clear();
            _devicesByMetric.Clear();
            _sourceOriginMonoMs = null;
            _lastSnapshotEpoch = null;
            _lastEvaluatedEpoch = null;
            _lastEvaluatedBatchId = 0;
        }

        public AlertState GetState(string ruleId, string deviceId = "default")
            => _evaluator.GetState(ruleId, deviceId);
    }
}
