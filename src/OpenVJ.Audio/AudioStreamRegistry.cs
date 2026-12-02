using System.Collections.Concurrent;

namespace OpenVJ.Audio;

/// <summary>
/// Thread-safe registry of active named audio spectrum streams (<c>streamKey -> SpectrumAnalyzer</c>).
/// Producer tasks register/remove analyzers on control-graph reconciliation and feed them on their own threads;
/// the render/control thread queries bands lock-free via <see cref="TryGetBands"/> with zero per-frame allocations.
/// </summary>
public sealed class AudioStreamRegistry
{
    private readonly ConcurrentDictionary<string, SpectrumAnalyzer> _streams = new(StringComparer.Ordinal);

    /// <summary>[Command] Returns the analyzer registered under <paramref name="streamKey"/> or creates it via <paramref name="factory"/>.</summary>
    public SpectrumAnalyzer GetOrAdd(string streamKey, Func<SpectrumAnalyzer> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamKey);
        ArgumentNullException.ThrowIfNull(factory);
        return _streams.GetOrAdd(streamKey, _ => factory());
    }

    /// <summary>[Query] Looks up the analyzer registered for <paramref name="streamKey"/> without allocating.</summary>
    public bool TryGet(string streamKey, out SpectrumAnalyzer? analyzer)
    {
        if (string.IsNullOrEmpty(streamKey))
        {
            analyzer = null;
            return false;
        }

        return _streams.TryGetValue(streamKey, out analyzer);
    }

    /// <summary>
    /// [Query] Zero-alloc band snapshot for <paramref name="streamKey"/>; returns false when the stream is not
    /// registered or has not produced a full analysis frame yet.
    /// </summary>
    public bool TryGetBands(string streamKey, out ReadOnlySpan<float> bands)
    {
        if (string.IsNullOrEmpty(streamKey) || !_streams.TryGetValue(streamKey, out SpectrumAnalyzer? analyzer)
            || analyzer.Frames <= 0)
        {
            bands = default;
            return false;
        }

        bands = analyzer.Bands;
        return true;
    }

    /// <summary>[Command] Removes <paramref name="streamKey"/> when no awake scene references that stream.</summary>
    public bool Remove(string streamKey)
    {
        if (string.IsNullOrEmpty(streamKey))
            return false;

        return _streams.TryRemove(streamKey, out _);
    }

    /// <summary>[Command] Removes every registered stream.</summary>
    public void Clear() => _streams.Clear();
}
