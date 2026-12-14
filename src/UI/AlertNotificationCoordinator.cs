using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using LiteMonitor.Contracts;
using LiteMonitor.Core;
using LiteMonitor.Diagnostics;
using LiteMonitor.src.Core;
using LiteMonitor.src.Core.Alerts;
using LiteMonitor.src.Core.Trends;
using LiteMonitor.src.SystemServices;
using LiteMonitor.SystemServices;

namespace LiteMonitor.UI
{
    /// <summary>
    /// 告警规则评估结果诊断记录、活跃告警发布与托盘通知协调器（从 UIController 拆出）。
    /// </summary>
    internal static class AlertNotificationCoordinator
    {
        public static HardwareAlertPresentation? EvaluateAndPublish(
            AlertRuntime alertRuntime,
            Settings cfg,
            IHardwareClient hwClient,
            ShortTermTrendBuffer trendBuffer,
            Form form,
            HardwareSnapshot snapshot,
            HardwareSnapshotValueIndex snapshotValues)
        {
            IReadOnlyList<AlertRule> rules = cfg.AlertRules ?? (IReadOnlyList<AlertRule>)Array.Empty<AlertRule>();
            IReadOnlyList<AlertTransition> transitions;
            try
            {
                transitions = alertRuntime.Evaluate(rules, snapshot, DateTimeOffset.Now);
            }
            catch
            {
                HardwareGateway.PublishAlertPresentation(null);
                return null;
            }

            HashSet<(string Key, string Device)>? active = null;
            foreach (AlertRule rule in rules)
            {
                if (!rule.Enabled) continue;
                foreach (var sample in snapshotValues.GetSamples(rule.MetricKey))
                {
                    if (sample.StableDeviceId is { Length: > 0 } device &&
                        alertRuntime.GetState(rule.RuleId, device) is AlertState.Active or AlertState.Recovering)
                    {
                        active ??= new();
                        active.Add((sample.Key.ToUpperInvariant(), device));
                    }
                }
            }

            HardwareAlertPresentation? published = active is null
                ? null
                : new HardwareAlertPresentation(hwClient, snapshot, active);
            HardwareGateway.PublishAlertPresentation(published);

            if (transitions.Count == 0) return published;

            var alertLines = new List<string>();
            var targets = new List<AlertTrendTarget>();
            foreach (AlertTransition transition in transitions)
            {
                AlertRule? rule = rules.FirstOrDefault(r => r.RuleId == transition.RuleId);
                string ruleName = rule?.Name ?? transition.RuleId;

                DiagnosticSeverity severity = transition.Kind switch
                {
                    AlertEventKind.Triggered => DiagnosticSeverity.Warning,
                    AlertEventKind.InputUnavailable => DiagnosticSeverity.Warning,
                    AlertEventKind.Reminder => DiagnosticSeverity.Warning,
                    AlertEventKind.Recovered => DiagnosticSeverity.Info,
                    _ => DiagnosticSeverity.Info
                };

                try
                {
                    DiagnosticHub.Current.Record(
                        "alerts",
                        severity,
                        $"alert_{transition.Kind.ToString().ToLowerInvariant()}",
                        context: new Dictionary<string, string>
                        {
                            ["ruleId"] = transition.RuleId,
                            ["deviceId"] = transition.DeviceId,
                            ["state"] = transition.State.ToString(),
                            ["notification"] = transition.Notification.ToString(),
                            ["reason"] = transition.ReasonCode,
                            ["incidentId"] = transition.IncidentId ?? ""
                        },
                        utcTime: transition.ObservedAt);
                }
                catch
                {
                    // 诊断出口失败不阻塞告警通知。
                }

                if (!transition.ShouldNotify || cfg.AlertMuteAll) continue;

                if (transition.Kind == AlertEventKind.Triggered && rule is not null)
                {
                    string localizedName = LanguageManager.T("Items." + rule.MetricKey);
                    if (string.Equals(localizedName, rule.MetricKey, StringComparison.Ordinal))
                        localizedName = LanguageManager.T("Items." + GpuKey.ToBaseKey(rule.MetricKey));
                    if (string.IsNullOrEmpty(localizedName) || localizedName == GpuKey.ToBaseKey(rule.MetricKey))
                        localizedName = ruleName;

                    snapshotValues.TryGetSample(rule.MetricKey, transition.DeviceId, out var sample);
                    string FormatReading(float value) => MetricUtils.GetValueStr(rule.MetricKey, value) +
                        MetricUtils.GetUnitStr(rule.MetricKey, value, MetricUtils.UnitContext.Panel);
                    string reading = sample?.Value is float value ? $" ({FormatReading(value)})" : "";
                    string limit = FormatReading((float)rule.TriggerThreshold);
                    string detail = rule.TriggerDuration > TimeSpan.Zero
                        ? LanguageManager.T(rule.Direction == AlertDirection.Above
                            ? "Menu.AlertPresentation.AboveFor" : "Menu.AlertPresentation.BelowFor")
                        : LanguageManager.T(rule.Direction == AlertDirection.Above
                            ? "Menu.AlertPresentation.Above" : "Menu.AlertPresentation.Below");
                    alertLines.Add(string.Format(detail, localizedName + reading, limit,
                        rule.TriggerDuration.TotalSeconds));
                    targets.Add(new AlertTrendTarget(rule.MetricKey, transition.DeviceId,
                        transition.ObservedAt, snapshot.SessionEpoch, localizedName, (float)rule.TriggerThreshold));
                }
                else if (transition.Kind == AlertEventKind.Recovered)
                {
                    alertLines.Add(string.Format(LanguageManager.T("Menu.AlertPresentation.Recovered"), ruleName));
                }
            }

            if (alertLines.Count == 0) return published;

            try
            {
                string title = targets.Count > 0
                    ? LanguageManager.T("Menu.AlertPresentation.ViewTrend")
                    : LanguageManager.T("Menu.AlertTemp");
                ((MainForm)form).ShowNotification(title, string.Join("\n", alertLines),
                    targets.Count > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info,
                    targets.Count == 0 ? null : () => HardwareTrendForm.OpenAlerts(cfg, trendBuffer, targets));
                cfg.LastAlertTime = DateTime.Now;
            }
            catch
            {
                // 托盘未初始化时保留诊断事件与状态机。
            }

            return published;
        }
    }
}
