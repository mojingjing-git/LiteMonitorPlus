using LiteMonitor.Contracts;
using LiteMonitor.src.Core;

namespace LiteMonitor.Core;

internal enum MetricReadingState
{
    Current,
    Stale,
    Starting,
    NoReading,
    NoSensor,
    Failed
}

internal readonly record struct HardwareMetricPresentation(MetricReadingState State, bool HasAlert)
{
    public static HardwareMetricPresentation From(MetricSample? sample, bool hasAlert, HardwareState health)
    {
        MetricReadingState state = sample switch
        {
            { Quality: SampleQuality.Good, Value: float value } when float.IsFinite(value) =>
                health == HardwareState.Unresponsive ? MetricReadingState.Stale : MetricReadingState.Current,
            { Quality: SampleQuality.Stale, Value: float value } when float.IsFinite(value) => MetricReadingState.Stale,
            { Quality: SampleQuality.Error } or { MissingReason: "collection-failed" } => MetricReadingState.Failed,
            { MissingReason: "no-sensor" } => MetricReadingState.NoSensor,
            _ when health == HardwareState.Unresponsive => MetricReadingState.Failed,
            _ when health == HardwareState.Starting => MetricReadingState.Starting,
            _ => MetricReadingState.NoReading
        };
        return new(state, hasAlert && state == MetricReadingState.Current);
    }

    public bool HasValue => State is MetricReadingState.Current or MetricReadingState.Stale;

    public string Prefix => State == MetricReadingState.Stale ? "~" : HasAlert ? "! " : "";

    public string StatusText => State switch
    {
        MetricReadingState.Stale => LanguageManager.T("Menu.MetricReading.Stale"),
        MetricReadingState.Starting => LanguageManager.T("Menu.MetricReading.Starting"),
        MetricReadingState.NoReading => LanguageManager.T("Menu.MetricReading.NoReading"),
        MetricReadingState.NoSensor => LanguageManager.T("Menu.MetricReading.NoSensor"),
        MetricReadingState.Failed => LanguageManager.T("Menu.MetricReading.Failed"),
        _ => HasAlert ? LanguageManager.T("Menu.MetricReading.Alert") : ""
    };

    public int GetColorState(string key, int thresholdState)
    {
        if (HasAlert) return MetricUtils.STATE_CRIT;
        if (State != MetricReadingState.Current || GpuKey.ToBaseKey(key) is "CPU.Load" or "GPU.Load" or "GPU.Core.Load")
            return MetricUtils.STATE_SAFE;
        return Math.Min(thresholdState, MetricUtils.STATE_WARN);
    }
}

internal sealed record HardwareAlertPresentation(
    IHardwareClient Client, HardwareSnapshot Snapshot, IReadOnlySet<(string Key, string Device)> Active)
{
    public bool HasAlert(MetricSample? sample) =>
        sample?.StableDeviceId is { Length: > 0 } device &&
        Active.Contains((sample.Key.ToUpperInvariant(), device));
}
