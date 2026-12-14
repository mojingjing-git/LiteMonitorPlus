using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using LiteMonitor.Contracts;

namespace LiteMonitor.Core;

/// <summary>
/// Immutable lookup view over one published hardware snapshot.
/// </summary>
internal sealed class HardwareSnapshotValueIndex
{
    private static readonly ConditionalWeakTable<HardwareSnapshot, HardwareSnapshotValueIndex> s_cache = new();

    private readonly Dictionary<string, MetricSample> _firstSampleByKey;
    private readonly Dictionary<string, List<MetricSample>>? _overflowByKey;

    public static HardwareSnapshotValueIndex ForSnapshot(HardwareSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return s_cache.GetValue(snapshot, static s => new HardwareSnapshotValueIndex(s));
    }

    public HardwareSnapshotValueIndex(HardwareSnapshot snapshot)
    {
        Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        IReadOnlyList<MetricSample> rawSamples = snapshot.Samples ?? Array.Empty<MetricSample>();
        var firstSampleByKey = new Dictionary<string, MetricSample>(rawSamples.Count, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<MetricSample>>? overflowByKey = null;
        HashSet<string>? duplicateKeys = null;

        for (int i = 0; i < rawSamples.Count; i++)
        {
            MetricSample sample = rawSamples[i];
            if (sample is null || string.IsNullOrWhiteSpace(sample.Key)) continue;

            if (!firstSampleByKey.TryAdd(sample.Key, sample))
            {
                duplicateKeys ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                duplicateKeys.Add(sample.Key);

                overflowByKey ??= new Dictionary<string, List<MetricSample>>(StringComparer.OrdinalIgnoreCase);
                if (!overflowByKey.TryGetValue(sample.Key, out List<MetricSample>? list))
                {
                    list = new List<MetricSample>(2) { firstSampleByKey[sample.Key], sample };
                    overflowByKey[sample.Key] = list;
                }
                else
                {
                    list.Add(sample);
                }
            }
        }

        _firstSampleByKey = firstSampleByKey;
        _overflowByKey = overflowByKey;
        AmbiguousKeys = duplicateKeys is { Count: > 0 }
            ? new ReadOnlyCollection<string>(new List<string>(duplicateKeys))
            : Array.Empty<string>();
        GpuCount = CountGpus(rawSamples);
    }

    public HardwareSnapshot Snapshot { get; }

    /// <summary>Keys that occur more than once. Consumers can surface this as a contract diagnostic.</summary>
    public IReadOnlyList<string> AmbiguousKeys { get; }

    public int GpuCount { get; }

    /// <summary>
    /// Returns the deterministic first sample for a key. When duplicate device identities exist,
    /// callers that know the expected device must use <see cref="TryGetSample(string,string?,out MetricSample?)"/>.
    /// </summary>
    public bool TryGetSample(string? key, out MetricSample? sample)
    {
        sample = null;
        if (string.IsNullOrWhiteSpace(key) ||
            !_firstSampleByKey.TryGetValue(key, out MetricSample? first))
        {
            return false;
        }

        sample = first;
        return true;
    }

    public IEnumerable<MetricSample> GetSamples(string key)
    {
        if (_overflowByKey?.TryGetValue(key, out List<MetricSample>? samples) == true)
        {
            foreach (MetricSample sample in samples)
                yield return sample;
        }
        else if (_firstSampleByKey.TryGetValue(key, out MetricSample? sample))
        {
            yield return sample;
        }
    }

    /// <summary>Returns the first sample matching both key and stable device identity.</summary>
    public bool TryGetSample(string? key, string? stableDeviceId, out MetricSample? sample)
    {
        sample = null;
        if (string.IsNullOrWhiteSpace(key) ||
            !_firstSampleByKey.TryGetValue(key, out MetricSample? first))
        {
            return false;
        }

        if (stableDeviceId is null || string.Equals(first.StableDeviceId, stableDeviceId, StringComparison.Ordinal))
        {
            sample = first;
            return true;
        }

        if (_overflowByKey != null && _overflowByKey.TryGetValue(key, out List<MetricSample>? samples))
        {
            for (int i = 1; i < samples.Count; i++)
            {
                MetricSample candidate = samples[i];
                if (string.Equals(candidate.StableDeviceId, stableDeviceId, StringComparison.Ordinal))
                {
                    sample = candidate;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns a usable panel value. Stale values remain visible; missing/error samples are not
    /// converted into the valid numeric value zero.
    /// </summary>
    public bool TryGetValue(string? key, out float value) =>
        TryGetValue(key, stableDeviceId: null, out value);

    public bool TryGetValue(string? key, string? stableDeviceId, out float value)
    {
        value = 0;
        if (!TryGetSample(key, stableDeviceId, out MetricSample? sample) ||
            sample is null ||
            sample.Quality is not (SampleQuality.Good or SampleQuality.Stale) ||
            !sample.Value.HasValue)
        {
            return false;
        }

        value = sample.Value.Value;
        return true;
    }

    public bool TryGetGoodValue(string? key, out float value) =>
        TryGetGoodValue(key, stableDeviceId: null, out value);

    public bool TryGetGoodValue(string? key, string? stableDeviceId, out float value)
    {
        value = 0;
        if (!TryGetSample(key, stableDeviceId, out MetricSample? sample) ||
            sample is null ||
            sample.Quality != SampleQuality.Good ||
            !sample.Value.HasValue)
        {
            return false;
        }

        value = sample.Value.Value;
        return true;
    }

    private static int CountGpus(IReadOnlyList<MetricSample> samples)
    {
        int maxIndex = -1;
        bool hasUsableLegacyGpu = false;

        for (int i = 0; i < samples.Count; i++)
        {
            MetricSample sample = samples[i];
            if (sample is null || string.IsNullOrWhiteSpace(sample.Key)) continue;

            if (TryParseIndexedGpuKey(sample.Key, out int index))
            {
                if (index > maxIndex) maxIndex = index;
                continue;
            }

            if (sample.Key.StartsWith("GPU.", StringComparison.OrdinalIgnoreCase) &&
                sample.Quality is SampleQuality.Good or SampleQuality.Stale &&
                sample.Value.HasValue)
            {
                hasUsableLegacyGpu = true;
            }
        }

        return maxIndex >= 0 ? maxIndex + 1 : hasUsableLegacyGpu ? 1 : 0;
    }

    private static bool TryParseIndexedGpuKey(string key, out int index)
    {
        index = -1;
        const string prefix = "GPU.";
        if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

        int dot = key.IndexOf('.', prefix.Length);
        if (dot <= prefix.Length) return false;

        ReadOnlySpan<char> indexText = key.AsSpan(prefix.Length, dot - prefix.Length);
        return int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out index)
            && index >= 0
            && dot + 1 < key.Length;
    }
}
