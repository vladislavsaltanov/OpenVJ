using OpenVJ.Audio;
using OpenVJ.Core.Modulation;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Bridges per-stream desktop audio analyzers to the control-graph modulation matrix: keyed reads resolve strictly
/// from <see cref="AudioStreamRegistry"/> with zero fallback, preventing global loopback bleed into unwired nodes.
/// </summary>
internal sealed class AudioModulationInput : IModulationInput
{
    private readonly AudioStreamRegistry _registry;
    private readonly SpectrumAnalyzer? _legacyGlobalAnalyzer;

    public AudioModulationInput(SpectrumAnalyzer analyzer)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        _registry = new AudioStreamRegistry();
        _legacyGlobalAnalyzer = analyzer;
    }

    public AudioModulationInput(AudioStreamRegistry registry, SpectrumAnalyzer? legacyGlobalAnalyzer = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _legacyGlobalAnalyzer = legacyGlobalAnalyzer;
    }

    /// <summary>[Query] Legacy unkeyed band vector; false when no global fallback analyzer is attached.</summary>
    public bool TryGetBands(out ReadOnlySpan<float> bands)
    {
        if (_legacyGlobalAnalyzer is null || _legacyGlobalAnalyzer.Frames <= 0)
        {
            bands = default;
            return false;
        }

        bands = _legacyGlobalAnalyzer.Bands;
        return true;
    }

    /// <summary>[Query] Zero-alloc band snapshot scoped strictly to <paramref name="streamKey"/>.</summary>
    public bool TryGetBands(string streamKey, out ReadOnlySpan<float> bands)
        => _registry.TryGetBands(streamKey, out bands);

    /// <summary>[Query] Zero-alloc beat snapshot scoped strictly to <paramref name="streamKey"/>.</summary>
    public bool TryGetBeat(string streamKey, out BeatSnapshot beat)
    {
        if (!_registry.TryGet(streamKey, out SpectrumAnalyzer? analyzer) || analyzer is null || analyzer.Frames <= 0)
        {
            beat = default;
            return false;
        }

        beat = new BeatSnapshot(
            analyzer.BeatPulse,
            analyzer.BeatPhase,
            analyzer.BeatTempoNormalized,
            analyzer.BeatConfidence,
            analyzer.BeatCount,
            analyzer.BeatStrength);
        return true;
    }

    /// <summary>[Query] No MIDI adapter here; controller values arrive through <see cref="CompositeModulationInput"/>.</summary>
    public bool TryGetController(int channel, int controller, out float value)
    {
        value = 0f;
        return false;
    }

    /// <summary>[Query] No MIDI note gate here; controller gates arrive through <see cref="CompositeModulationInput"/>.</summary>
    public bool TryGetTrigger(int channel, out float gate, out float velocity)
    {
        gate = 0f;
        velocity = 0f;
        return false;
    }
}
