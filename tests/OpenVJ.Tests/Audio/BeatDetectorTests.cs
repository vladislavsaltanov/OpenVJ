using OpenVJ.Audio;
using Xunit;

namespace OpenVJ.Tests.Audio;

public sealed class BeatDetectorTests
{
    private const int SampleRate = 48_000;

    [Fact]
    public void SpectrumAnalyzer_DetectsTempoAndBeatsFromClickTrack()
    {
        SpectrumAnalyzer analyzer = new();
        float[] track = ClickTrack(bpm: 120.0, seconds: 5.0);
        PushInChunks(analyzer, track, 480);

        Assert.InRange(analyzer.BeatBpm, 110f, 130f);
        Assert.True(analyzer.BeatCount >= 7, $"Expected at least 7 beats, got {analyzer.BeatCount}.");
        Assert.True(analyzer.BeatConfidence > 0.4f, $"Confidence too low: {analyzer.BeatConfidence}.");
        Assert.InRange(analyzer.BeatPhase, 0f, 0.999f);
        Assert.InRange(analyzer.BeatTempoNormalized, 0.3f, 0.52f);
        Assert.True(analyzer.BeatStrength > 0.05f, $"Strength too low: {analyzer.BeatStrength}.");
    }

    [Fact]
    public void SpectrumAnalyzer_SteadyToneDoesNotKeepFiringBeats()
    {
        SpectrumAnalyzer analyzer = new();
        float[] tone = Sine(440f, SampleRate * 2, amplitude: 0.4f);
        PushInChunks(analyzer, tone, 512);

        Assert.InRange(analyzer.BeatCount, 0, 1);
        Assert.Equal(0f, analyzer.BeatBpm);
        Assert.True(analyzer.BeatConfidence < 0.3f);
    }

    [Fact]
    public void BeatDetector_ResetClearsTempoPulseAndCount()
    {
        SpectrumAnalyzer analyzer = new();
        PushInChunks(analyzer, ClickTrack(bpm: 120.0, seconds: 3.0), 480);
        Assert.True(analyzer.BeatCount > 0);
        Assert.True(analyzer.BeatBpm > 0f);

        analyzer.Reset();

        Assert.Equal(0, analyzer.BeatCount);
        Assert.Equal(0f, analyzer.BeatBpm);
        Assert.Equal(0f, analyzer.BeatPulse);
        Assert.Equal(0f, analyzer.BeatPhase);
        Assert.Equal(0f, analyzer.BeatConfidence);
    }

    private static float[] ClickTrack(double bpm, double seconds)
    {
        int length = (int)(SampleRate * seconds);
        float[] samples = new float[length];
        double interval = 60.0 / bpm;
        int clickLength = 64;
        for (double time = 0.06; time < seconds; time += interval)
        {
            int start = (int)Math.Round(time * SampleRate);
            for (int i = 0; i < clickLength && start + i < length; i++)
            {
                float envelope = 1f - i / (float)clickLength;
                samples[start + i] += 0.9f * MathF.Sin(2f * MathF.PI * 1000f * i / SampleRate) * envelope;
            }
        }

        return samples;
    }

    private static float[] Sine(float hz, int length, float amplitude)
    {
        float[] samples = new float[length];
        for (int i = 0; i < length; i++)
            samples[i] = amplitude * MathF.Sin(2f * MathF.PI * hz * i / SampleRate);
        return samples;
    }

    private static void PushInChunks(SpectrumAnalyzer analyzer, float[] samples, int chunk)
    {
        for (int offset = 0; offset < samples.Length; offset += chunk)
        {
            int count = Math.Min(chunk, samples.Length - offset);
            analyzer.Push(samples.AsSpan(offset, count));
        }
    }
}
