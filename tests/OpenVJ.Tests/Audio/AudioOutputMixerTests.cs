using OpenVJ.Audio;
using Xunit;

namespace OpenVJ.Tests.Audio;

public sealed class AudioOutputMixerTests
{
    [Fact]
    public void RenderMix_QuadraticMasterTaperMuteClearAndZeroAllocWorkCleanly()
    {
        var mixer = new AudioOutputMixer();
        mixer.SyncRoutes([new AudioOutputSlotSpec("s1", OutputGain: 1f, ViewportGain: 1f)]);
        mixer.SetMaster(volume: 0.5f, muted: false); // quadratic taper -> 0.25 gain

        float[] tone = new float[960 * 2];
        for (int i = 0; i < 960; i++)
        {
            float v = 0.8f * MathF.Sin(2f * MathF.PI * 440f * i / AudioOutputMixer.SampleRate);
            tone[i * 2] = v;
            tone[i * 2 + 1] = v;
        }
        mixer.PushPcm("s1", tone);

        float[] rendered = new float[960 * 2];
        // Warm up ramp so MasterGain settles at 0.25 and ring settles.
        mixer.RenderMix(rendered, 480);

        long before = GC.GetAllocatedBytesForCurrentThread();
        mixer.RenderMix(rendered, 480);
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, after - before);

        float peak = 0f;
        for (int i = 0; i < rendered.Length; i++)
            peak = MathF.Max(peak, MathF.Abs(rendered[i]));

        // 0.8 input * 0.25 quadratic master gain ~= 0.20 peak; Output VU remains near ~0.8 (-2 dB).
        Assert.InRange(peak, 0.17f, 0.23f);
        Assert.True(mixer.OutputMeterLevel > 0.8f);
        Assert.InRange(mixer.OutputDb, -4f, -1f);

        // Muting viewport drops speaker output smoothly toward 0 without muting Output bus capability.
        mixer.SetMaster(volume: 1f, muted: true);
        mixer.PushPcm("s1", tone);
        mixer.RenderMix(rendered, 480);
        mixer.RenderMix(rendered, 480);
        float mutedTailPeak = 0f;
        for (int i = 0; i < rendered.Length; i++)
            mutedTailPeak = MathF.Max(mutedTailPeak, MathF.Abs(rendered[i]));
        Assert.Equal(0f, mutedTailPeak, 5);

        // ClearStream immediately flushes remaining PCM so pause/seek leaves silence.
        mixer.SetMaster(1f, muted: false);
        mixer.ClearStream("s1");
        mixer.RenderMix(rendered, 480);
        float clearedPeak = 0f;
        for (int i = 0; i < rendered.Length; i++)
            clearedPeak = MathF.Max(clearedPeak, MathF.Abs(rendered[i]));
        Assert.Equal(0f, clearedPeak, 5);
    }

    [Fact]
    public void RenderMix_ViewportMuteZeroStillDrivesOutputMeterAndDecaysSmoothlyOnSilence()
    {
        var mixer = new AudioOutputMixer();
        mixer.SyncRoutes([new AudioOutputSlotSpec("muted_node", OutputGain: 1f, ViewportGain: 0f)]);

        float[] tone = new float[480 * 2];
        Array.Fill(tone, 0.5f);
        mixer.PushPcm("muted_node", tone);

        float[] spk = new float[480 * 2];
        mixer.RenderMix(spk, 480);

        // Speaker remains completely silent while Output VU shows -6 dBFS (~0.875 normalized over -48..0 dB).
        Assert.All(spk, s => Assert.Equal(0f, s));
        Assert.InRange(mixer.OutputDb, -7f, -5f);
        float activeMeter = mixer.OutputMeterLevel;
        Assert.True(activeMeter > 0.7f);

        // Silence blocks decay VU smoothly rather than freezing or dropping instantaneously to -48 dB.
        mixer.RenderMix(spk, 480);
        Assert.True(mixer.OutputMeterLevel < activeMeter);
        Assert.True(mixer.OutputMeterLevel > 0.4f);
    }
}
