using OpenVJ.Audio;
using Xunit;

namespace OpenVJ.Tests.Audio;

/// <summary>
/// §13 analyzer checks. The analyzer is pure arithmetic, so the spectral and temporal contract is verifiable
/// headless: a tone lands in its band, silence publishes silence, the envelope attacks faster than it releases,
/// and the steady-state push path does not allocate.
/// </summary>
public sealed class SpectrumAnalyzerTests
{
    private const int Rate = SpectrumAnalyzer.DefaultSampleRate;
    private const int WindowSize = SpectrumAnalyzer.DefaultWindowSize;
    private const int HopSize = SpectrumAnalyzer.DefaultHopSize;

    [Fact]
    public void OneKilohertzSine_LandsInItsOwnBand_AndNeighboursAreLower()
    {
        SpectrumAnalyzer analyzer = new();
        analyzer.Push(Sine(1000f, 40 * HopSize));

        int expected = analyzer.Layout.BandContaining(1000f);
        ReadOnlySpan<float> bands = analyzer.Bands;
        int loudest = Loudest(bands);

        Assert.InRange(expected, 1, SpectrumAnalyzer.BandCount - 2); // the neighbour checks below stay in range
        Assert.Equal(expected, loudest);
        Assert.True(bands[loudest] > 0.9f);
        Assert.True(bands[expected - 1] < bands[expected] * 0.5f, Dump(analyzer, expected));
        Assert.True(bands[expected + 1] < bands[expected] * 0.5f, Dump(analyzer, expected));
    }

    private static string Dump(SpectrumAnalyzer analyzer, int expected)
    {
        System.Text.StringBuilder text = new($"expected band {expected}; bands:");
        for (int i = 0; i < SpectrumAnalyzer.BandCount; i++)
            text.Append(' ').Append(i).Append('=').Append(analyzer.Bands[i].ToString("0.0000",
                System.Globalization.CultureInfo.InvariantCulture));
        return text.ToString();
    }

    [Fact]
    public void Silence_PublishesZeroLevels()
    {
        SpectrumAnalyzer analyzer = Primed();
        float[] silence = new float[HopSize];
        for (int frame = 0; frame < 50; frame++)
            analyzer.Push(silence);

        Assert.True(analyzer.Frames > 0);
        Assert.Equal(0f, analyzer.Peak);
        foreach (float band in analyzer.Bands)
            Assert.Equal(0f, band);
    }

    [Fact]
    public void LouderSine_SettlesHigher_ThanQuieterSine()
    {
        SpectrumAnalyzer analyzer = Primed();
        int band = analyzer.Layout.BandContaining(1000f);

        analyzer.Push(Sine(1000f, 24 * HopSize, 0.8f));
        float loudLevel = analyzer.Bands[band];

        // Fixed absolute dB scale: quiet input settles to its real lower level instead of being normalised up.
        analyzer.Push(Sine(1000f, 80 * HopSize, 0.05f));
        float quietLevel = analyzer.Bands[band];

        Assert.True(loudLevel > 0.9f, $"loud level {loudLevel:0.000}");
        Assert.True(quietLevel < loudLevel - 0.3f, $"quiet {quietLevel:0.000} vs loud {loudLevel:0.000}");
        Assert.InRange(quietLevel, 0.35f, 0.55f); // -26 dBFS sine maps onto the -48..0 dB scale near 0.46
    }

    [Fact]
    public void Envelope_AttacksFasterThanItReleases()
    {
        SpectrumAnalyzer analyzer = Primed();
        int band = analyzer.Layout.BandContaining(1000f);
        float[] loud = Sine(1000f, 20 * HopSize, 0.8f);

        // Envelope and peak share the same target scale, so one hop from silence publishes the attack
        // coefficient itself, independent of how much of the window the tone already fills.
        analyzer.Push(loud.AsSpan(0, HopSize));
        float attackStep = analyzer.Bands[band];

        // Two more hops: the attack coefficient is ~0.66 per frame, so full scale needs three frames, not one.
        analyzer.Push(loud.AsSpan(HopSize, HopSize));
        analyzer.Push(loud.AsSpan(2 * HopSize, HopSize));
        float saturated = analyzer.Bands[band];

        analyzer.Push(new float[HopSize]);
        float releaseStep = saturated - analyzer.Bands[band];

        Assert.True(attackStep is > 0.3f and < 0.9f, $"attack {attackStep:0.000} after one hop");

        // The normaliser is shared with the loudest band, so this band saturates just under full scale while the
        // loudest one reaches it: both facts are pinned here.
        Assert.True(Loudest(analyzer.Bands) > 0.95f, $"loudest band {Loudest(analyzer.Bands):0.000}");
        Assert.True(saturated > 0.85f, $"saturated {saturated:0.000}");
        Assert.True(attackStep > 3f * releaseStep, $"attack {attackStep:0.000} release {releaseStep:0.000}");
    }

    [Fact]
    public void Push_AcceptsBlockSizesThatAreNotHopMultiples()
    {
        SpectrumAnalyzer analyzer = new();
        float[] tone = Sine(1000f, (40 * HopSize) + 137);
        int[] blocks = [1, 37, 512, 999, 2000];

        int offset = 0;
        for (int block = 0; offset < tone.Length; block++)
        {
            int length = Math.Min(blocks[block % blocks.Length], tone.Length - offset);
            analyzer.Push(tone.AsSpan(offset, length));
            offset += length;
        }

        Assert.True(analyzer.Frames > 0);
        Assert.Equal(analyzer.Layout.BandContaining(1000f), Loudest(analyzer.Bands));
    }

    [Fact]
    public void Push_EmptyBlock_IsIgnored()
    {
        SpectrumAnalyzer analyzer = Primed();

        analyzer.Push([]);

        Assert.Equal(0L, analyzer.Frames);
    }

    [Fact]
    public void NonFiniteSamples_DoNotPoisonTheEnvelopes()
    {
        SpectrumAnalyzer analyzer = Primed();
        float[] poisoned = new float[HopSize];
        poisoned[0] = float.NaN;
        poisoned[1] = float.PositiveInfinity;

        analyzer.Push(poisoned);

        foreach (float band in analyzer.Bands)
            Assert.True(float.IsFinite(band) && band is >= 0f and <= 1f);
    }

    [Fact]
    public void SteadyStatePush_DoesNotAllocate()
    {
        SpectrumAnalyzer analyzer = new();
        float[] tone = Sine(440f, HopSize, 0.5f);
        for (int warmup = 0; warmup < 8; warmup++)
            analyzer.Push(tone);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 0; frame < 100; frame++)
            analyzer.Push(tone);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(analyzer.Frames > 0);
        Assert.True(allocated < 1024, $"Steady-state Push allocated {allocated} bytes.");
    }

    [Fact]
    public void Reset_DropsTheFramesAndTheLevels()
    {
        SpectrumAnalyzer analyzer = Primed();
        analyzer.Push(Sine(1000f, 8 * HopSize));
        Assert.True(analyzer.Frames > 0);

        analyzer.Reset();

        Assert.Equal(0L, analyzer.Frames);
        Assert.Equal(0f, analyzer.Peak);
        foreach (float band in analyzer.Bands)
            Assert.Equal(0f, band);
    }

    [Fact]
    public void AdvanceIdle_DecaysLoudBandsTowardZeroWithoutAllocating()
    {
        SpectrumAnalyzer analyzer = Primed();
        analyzer.Push(Sine(1000f, 12 * HopSize, 0.8f));
        int hotBand = analyzer.Layout.BandContaining(1000f);
        float before = analyzer.Bands[hotBand];
        Assert.True(before > 0.4f);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int step = 0; step < 6; step++)
            analyzer.AdvanceIdle(0.25);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.Equal(0L, allocated);
        Assert.True(analyzer.Bands[hotBand] < 0.05f, $"expected idle decay near zero, got {analyzer.Bands[hotBand]}");
        analyzer.AdvanceIdle(0.25); // once decayed the analyzer snaps its envelopes to exact silence
        foreach (float band in analyzer.Bands)
            Assert.Equal(0f, band);

        // Once settled, further idle calls cost nothing and do not keep publishing silent FFT frames.
        long settledFrames = analyzer.Frames;
        for (int step = 0; step < 100; step++)
            analyzer.AdvanceIdle(0.25);
        Assert.Equal(settledFrames, analyzer.Frames);
    }

    [Fact]
    public void TransientBurst_DoesNotDuckFollowingSteadySignal()
    {
        SpectrumAnalyzer analyzer = Primed();
        int band = analyzer.Layout.BandContaining(1000f);
        float[] steady = Sine(1000f, 80 * HopSize, 0.2f);
        analyzer.Push(steady);
        float before = analyzer.Bands[band];
        Assert.True(before > 0.65f, $"steady level {before:0.000}");

        // A short loud hit decays back to the same absolute steady level instead of ducking the normaliser.
        analyzer.Push(Sine(1000f, 4 * HopSize, 0.8f));
        analyzer.Push(Sine(1000f, 80 * HopSize, 0.2f));
        float after = analyzer.Bands[band];
        Assert.InRange(after, before - 0.02f, before + 0.02f);
    }

    [Fact]
    public void QuietNoise_ReadsLow_WhileLoudNoiseRisesWithoutClippingToMax()
    {
        SpectrumAnalyzer quiet = new();
        quiet.Push(Noise(48_000, 0.02f, 7));
        SpectrumAnalyzer loud = new();
        loud.Push(Noise(48_000, 0.2f, 7));

        float quietMax = 0f;
        float quietAverage = 0f;
        float loudMax = 0f;
        float loudAverage = 0f;
        for (int band = 0; band < SpectrumAnalyzer.BandCount; band++)
        {
            quietMax = MathF.Max(quietMax, quiet.Bands[band]);
            quietAverage += quiet.Bands[band] / SpectrumAnalyzer.BandCount;
            loudMax = MathF.Max(loudMax, loud.Bands[band]);
            loudAverage += loud.Bands[band] / SpectrumAnalyzer.BandCount;
        }

        Assert.True(quietMax < 0.15f, $"quiet noise should stay low, got max {quietMax:0.000}");
        Assert.True(quietAverage < 0.05f, $"quiet noise average too high: {quietAverage:0.000}");
        Assert.True(loudMax > 0.4f && loudMax < 0.8f, $"loud noise max out of range: {loudMax:0.000}");
        Assert.True(loudAverage > quietAverage + 0.12f,
            $"loud avg {loudAverage:0.000} should exceed quiet avg {quietAverage:0.000}");
        Assert.True(quiet.Peak < 0.25f && loud.Peak > quiet.Peak + 0.2f,
            $"peaks quiet={quiet.Peak:0.000} loud={loud.Peak:0.000}");
    }

    [Fact]
    public void BandLayout_Covers20HzTo16kHz()
    {
        SpectrumAnalyzer analyzer = Primed();
        Assert.Equal(20f, BandLayout.LowestFrequency);
        Assert.Equal(16000f, BandLayout.HighestFrequency);
        Assert.Equal(0, analyzer.Layout.BandContaining(20f));
        Assert.InRange(analyzer.Layout.BandContaining(25f), 0, SpectrumAnalyzer.BandCount - 1);
        Assert.Equal(-1, analyzer.Layout.BandContaining(15f));
        Assert.Equal(SpectrumAnalyzer.BandCount, BandLayout.BandCount);
    }

    [Fact]
    public void Constructor_RejectsEnvelopeTimesOutsideTheSpecRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpectrumAnalyzer(attackMilliseconds: 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpectrumAnalyzer(attackMilliseconds: 80f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpectrumAnalyzer(releaseMilliseconds: 50f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpectrumAnalyzer(releaseMilliseconds: 900f));
    }

    // A full window of silence consumes the warm-up gate, so the next hop publishes exactly one frame.
    private static SpectrumAnalyzer Primed()
    {
        SpectrumAnalyzer analyzer = new();
        analyzer.Push(new float[WindowSize]);
        return analyzer;
    }

    private static float[] Sine(float frequency, int samples, float amplitude = 0.8f)
    {
        float[] signal = new float[samples];
        for (int index = 0; index < samples; index++)
            signal[index] = amplitude * MathF.Sin(2f * MathF.PI * frequency * index / Rate);

        return signal;
    }

    private static float[] Noise(int samples, float amplitude, int seed)
    {
        var random = new Random(seed);
        float[] signal = new float[samples];
        for (int index = 0; index < samples; index++)
            signal[index] = (float)((random.NextDouble() * 2.0) - 1.0) * amplitude;
        return signal;
    }

    private static int Loudest(ReadOnlySpan<float> bands)
    {
        int loudest = 0;
        for (int band = 1; band < bands.Length; band++)
        {
            if (bands[band] > bands[loudest])
                loudest = band;
        }

        return loudest;
    }
}

/// <summary>§13 transform checks: the pure FFT must agree with the textbook answer for DC and for a bin-exact tone.</summary>
public sealed class FftTests
{
    [Fact]
    public void Forward_DcInput_KeepsAllEnergyInBinZero()
    {
        const int size = 64;
        Fft fft = new(size);
        float[] real = new float[size];
        float[] imaginary = new float[size];
        Array.Fill(real, 1f);

        fft.Forward(real, imaginary);

        Assert.True(MathF.Abs(real[0] - size) < 0.5f);
        for (int bin = 1; bin < size; bin++)
            Assert.True(Magnitude(real[bin], imaginary[bin]) < 0.01f);
    }

    [Fact]
    public void Forward_SineOnAnExactBin_PeaksInThatBin()
    {
        const int size = 2048;
        const int expectedBin = 64;
        Fft fft = new(size);
        float[] real = new float[size];
        float[] imaginary = new float[size];
        for (int index = 0; index < size; index++)
            real[index] = MathF.Cos(2f * MathF.PI * expectedBin * index / size);

        fft.Forward(real, imaginary);

        int loudest = 0;
        float loudestMagnitude = 0f;
        for (int bin = 0; bin <= size / 2; bin++)
        {
            float magnitude = Magnitude(real[bin], imaginary[bin]);
            if (magnitude <= loudestMagnitude)
                continue;

            loudestMagnitude = magnitude;
            loudest = bin;
        }

        Assert.Equal(expectedBin, loudest);
        Assert.True(loudestMagnitude > size / 4f);
    }

    [Fact]
    public void Constructor_RejectsSizesThatAreNotPowersOfTwo()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Fft(1000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Fft(0));
    }

    [Fact]
    public void Forward_RejectsMismatchedSpans()
    {
        Fft fft = new(64);
        float[] real = new float[64];
        float[] imaginary = new float[32];

        Assert.Throws<ArgumentException>(() => fft.Forward(real, imaginary));
    }

    private static float Magnitude(float real, float imaginary) => MathF.Sqrt((real * real) + (imaginary * imaginary));
}
