namespace OpenVJ.Audio;

/// <summary>
/// Log-spaced band map of the §13 analyzer: 13 bands from 20 Hz to 16 kHz, derived once for a sample rate and
/// window size, immutable afterwards, so the render thread can read it while the capture thread analyses.
/// Edges are geometric (equal ratios), which also makes every band a contiguous run of FFT bins: the analyzer
/// sums ranges instead of testing an edge per bin per frame.
/// </summary>
public sealed class BandLayout
{
    /// <summary>Band count from spec §13 (one extra band keeps the per-band log resolution when the floor drops to 20 Hz).</summary>
    public const int BandCount = 13;

    /// <summary>Lowest mapped frequency in hertz (spec §13).</summary>
    public const float LowestFrequency = 20f;

    /// <summary>Highest mapped frequency in hertz (spec §13).</summary>
    public const float HighestFrequency = 16000f;

    private const float EdgeRatio = HighestFrequency / LowestFrequency;

    private readonly float[] _edges = new float[BandCount + 1];
    private readonly float[] _centers = new float[BandCount];
    private readonly int[] _bandOfBin;
    private readonly int[] _firstBin = new int[BandCount];
    private readonly int[] _binsPerBand = new int[BandCount];

    /// <param name="sampleRate">Analysis rate in hertz; the 16 kHz top must stay below Nyquist.</param>
    /// <param name="fftSize">Analysis window length, a power of two.</param>
    public BandLayout(int sampleRate, int fftSize)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "The sample rate must be positive.");
        if (fftSize < 64 || (fftSize & (fftSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(fftSize), fftSize, "The FFT size must be a power of two of at least 64.");
        if (HighestFrequency >= sampleRate / 2f)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "The sample rate must place the 16 kHz band top below Nyquist.");

        SampleRate = sampleRate;
        FftSize = fftSize;

        for (int edge = 0; edge < BandCount; edge++)
            _edges[edge] = LowestFrequency * MathF.Pow(EdgeRatio, edge / (float)BandCount);

        // The geometric series drifts by a float ulp or two; the top edge is a documented constant instead.
        _edges[BandCount] = HighestFrequency;
        for (int band = 0; band < BandCount; band++)
            _centers[band] = MathF.Sqrt(_edges[band] * _edges[band + 1]);

        _bandOfBin = new int[BinCount];
        for (int band = 0; band < BandCount; band++)
        {
            _firstBin[band] = int.MaxValue;
        }

        for (int bin = 0; bin < _bandOfBin.Length; bin++)
        {
            int band = BandContaining(bin * (float)sampleRate / fftSize);
            _bandOfBin[bin] = band;
            if (band < 0)
                continue;

            if (_firstBin[band] > bin)
                _firstBin[band] = bin;
            _binsPerBand[band]++;
        }

        // A band narrower than one bin (small windows at low rates) reports zero energy instead of a hole.
        for (int band = 0; band < BandCount; band++)
        {
            if (_binsPerBand[band] == 0)
                _firstBin[band] = 0;
        }
    }

    /// <summary>[Query] Analysis rate the edges and bins were derived for.</summary>
    public int SampleRate { get; }

    /// <summary>[Query] Analysis window length the bin mapping was derived for.</summary>
    public int FftSize { get; }

    /// <summary>[Query] Number of usable spectrum bins: DC through the Nyquist bin.</summary>
    public int BinCount => (FftSize >> 1) + 1;

    /// <summary>[Query] The 14 half-open band edges in hertz: band i spans [edge i, edge i + 1).</summary>
    public ReadOnlySpan<float> Edges => _edges;

    /// <summary>[Query] Geometric centre of each band in hertz, for the band visualiser.</summary>
    public ReadOnlySpan<float> Centers => _centers;

    /// <summary>[Query] Band index for bins 0..<see cref="BinCount"/>, or -1 outside 20 Hz..16 kHz.</summary>
    public ReadOnlySpan<int> BandOfBin => _bandOfBin;

    /// <summary>[Query] First bin of each band; paired with <see cref="BinsPerBand"/>.</summary>
    public ReadOnlySpan<int> FirstBin => _firstBin;

    /// <summary>[Query] Bin count of each band; zero when the band is narrower than the bin spacing.</summary>
    public ReadOnlySpan<int> BinsPerBand => _binsPerBand;

    /// <summary>[Query] Band that contains a frequency, or -1 when the frequency is outside the mapped range.</summary>
    public int BandContaining(float frequency)
    {
        // Written as a positive test so NaN also falls through to -1.
        if (!(frequency >= LowestFrequency) || frequency >= HighestFrequency)
            return -1;

        for (int band = 0; band < BandCount; band++)
        {
            if (frequency < _edges[band + 1])
                return band;
        }

        return -1;
    }
}
