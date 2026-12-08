using OpenVJ.Desktop.Rendering;
using Xunit;

namespace OpenVJ.Tests.Rendering;

public sealed class RecordingRecoveryTests
{
    [Fact]
    public void Scan_FindsVideoAudioPairsAndVideoOnlyTakes()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"openvj-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "take1.mp4.video.mkv"), [1]);
            File.WriteAllBytes(Path.Combine(folder, "take1.mp4.audio.wav"), [2]);
            File.WriteAllBytes(Path.Combine(folder, "take2.mkv.video.mkv"), [3]);
            File.WriteAllBytes(Path.Combine(folder, "unrelated.txt"), [4]);

            IReadOnlyList<RecordingRecoveryCandidate> found = RecordingRecovery.Scan(folder);

            Assert.Equal(2, found.Count);
            RecordingRecoveryCandidate withAudio = found.Single(c => c.TempAudioPath is not null);
            Assert.Equal(Path.Combine(folder, "take1.mp4"), withAudio.FinalPath);
            Assert.Equal(Path.Combine(folder, "take1.mp4.audio.wav"), withAudio.TempAudioPath);
            RecordingRecoveryCandidate videoOnly = found.Single(c => c.TempAudioPath is null);
            Assert.Equal(Path.Combine(folder, "take2.mkv"), videoOnly.FinalPath);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Scan_MissingFolderReturnsEmpty()
        => Assert.Empty(RecordingRecovery.Scan(Path.Combine(Path.GetTempPath(), $"openvj-missing-{Guid.NewGuid():N}")));
}
