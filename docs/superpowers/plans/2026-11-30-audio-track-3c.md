# 3c — AAC track in record and offline render: implementation plan

**Status:** DONE 2026-11-30 (`51204cf`, `fc7ff9b`, `9e79478`, `d78fcaf`, `06d12f0`, `d40d799`, `e943700`;
616 tests). Live proof: video 5.0374 s / AAC 5.0560 s (18.6 ms apart, non-silent, hardware `finalize=ok`).
Offline proof: video 6.0000 s / AAC 5.9946 s (5.4 ms apart); a video-only clip renders with no audio stream.

**Extra pre-existing defects fixed by the proof:** `72a62f6` offline decode bridge matches the file's
native geometry (a 640x360 file used to fail with `MF_E_INVALIDMEDIATYPE`); `35e3edf` offline passes use the
frame-exact CPU writer because the async hardware MFT lost the head of a paced pass; `58588ca` the record
sink accepts only sequential offline frame indices so a live frame cannot slip into a take.

**Parent:** [`2026-11-30-monitor-audio-output.md`](2026-11-30-monitor-audio-output.md), group A item 3.
**Decisions:** record/offline AAC first, no playback (3b skipped), same WASAPI loopback tap for live, the
file's own audio for offline, no audio stream when no source exists, AAC-LC at the source rate, stereo,
~192 kbps; live wall clock / offline frame timestamps; duration within one video frame.

## Global constraints

- Invariants: zero-copy (audio is CPU PCM by nature; the video path must stay zero-copy), degrade-never-fail
  (no AAC encoder / no loopback / no audio track = video-only MP4, never a failed take), ABI quarantine
  (`OpenVJ.Platform.Contract` names no MF/Vortice/Skia type), `TimeProvider` for new timing where testable.
- Ponytail: one PCM tap shared by analyzer+encoder; one audio stream per take; no resampling, no per-bank
  audio settings, no playback, no DSP.
- Build/tests green after every task; baseline after 3a is 593 tests (adjust to the real number at dispatch).
- Commit each task; **no push**.

## Grounded facts

- `WasapiLoopbackSource` already parses the device mix format (`Describe`) and downmixes every packet to
  mono float for `SpectrumAnalyzer.Push`; `FillIdleGap` synthesizes silence for an idle endpoint.
- `MfH264SinkWriter` (CPU path) creates a SinkWriter from URL with one H.264 stream; it runs
  `MFStartup`/`MFShutdown` itself and accepts system-memory RGB32 frames on the render thread.
- `H264HardwareEncoder` writes Annex B samples into an `MFCreateMPEG4MediaSink` through a SinkWriter created
  lazily from the first encoded output (SPS/PPS needed); its submit worker is the only muxer writer today.
- `ViewportSession.StartRecording` installs the record sink `(frameTexture, frame) -> encoder.Encode(...)`
  on the render thread; `RenderFileAsync` drives the offline pass with `offlineTimestamps: true`, so the
  sink's `frame` is the video frame index and `timestampHns = frame * 10_000_000 / fps`.
- ffmpeg/ffprobe are installed at `C:\FFmpeg\bin` on the dev box — use them for live verification and test
  clip generation, never in CI tests.
- Existing env harness: `OPENVJ_RECORD_SECONDS=N`, `OPENVJ_RENDER_FILE=<path>`, `OPENVJ_METRICS_STDOUT=1`.

## Task 1 — Contract seams (`OpenVJ.Platform.Contract`)

**Files:** `AudioTrackOptions.cs` (new), `IAudioFileSource.cs` (new), `IVideoEncoder.cs`, `IAudioCapture.cs`,
`ICaptureRig.cs`; implement everywhere the compiler demands.

```csharp
public readonly record struct AudioTrackOptions(int SampleRate, int Channels, int BitsPerSample)
{
    public static AudioTrackOptions Default => new(48_000, 2, 16);
    public int BlockAlign => Channels * (BitsPerSample / 8);
    public int AverageBytesPerSecond => SampleRate * BlockAlign;
}

public interface IAudioFileSource : IDisposable
{
    AudioTrackOptions Format { get; }
    /// <summary>Next decoded PCM block and its presentation time; false at end of stream.</summary>
    bool TryRead(out ReadOnlyMemory<byte> pcm, out long timestampHns);
}
```

- `IVideoEncoder.Start(string path, int width, int height, int fps, AudioTrackOptions? audio = null);`
  (optional parameter keeps the four-argument call sites source-compatible; the only implementer is
  `WindowsVideoEncoder`).
- `IVideoEncoder.EncodeAudio(ReadOnlySpan<byte> pcm, long timestampHns);` — interleaved PCM in
  `audio` format; duration is derived from the byte count inside the encoder.
- `IVideoEncoder.AudioSamplesWritten { get; }` — chunks accepted, readable after `Stop` like
  `FramesWritten`.
- `IAudioCapture`: add `AudioTrackOptions? Format { get; }`, `int ReadPcm(Span<byte> destination)` (bytes
  copied, 0 when empty), `void ResetPcm()`.
- `ICaptureRig`: add `IAudioFileSource? CreateFileAudioSource(string path);` (null = no decodable audio
  track; never throws for a missing track).

**Gate:** solution build; the test suite still green. No behavior tests in this task.

## Task 2 — WASAPI PCM tap + tests

**Files:** `src/OpenVJ.Platform.Win/Audio/WasapiLoopbackSource.cs`,
`src/OpenVJ.Platform.Win/Audio/WindowsAudioCapture.cs`, `src/OpenVJ.Platform.Win/Audio/PcmTap.cs` (new),
`tests/OpenVJ.Tests.Windows/Audio/PcmTapTests.cs` (new).

- `PcmTap` (internal): a fixed ring of interleaved int16 stereo at the device rate (capacity 2 s), with
  `Write(ReadOnlySpan<byte>)` (drops the oldest bytes on overflow), `Read(Span<byte>)`, `Reset()`, all under
  one lock. Plus a pure `Downmix(ReadOnlySpan<byte> interleaved, int frames, in MixFormat format,
  Span<byte> stereo16)` helper that converts the device layout (float32 or int16, 1..8 channels) to
  stereo int16: mono duplicated, ≥2 channels take channels 0/1, values clamped to [-32768, 32767].
- `WasapiLoopbackSource.Publish` additionally calls `Downmix` + `Write` for the same packet (silent
  packets write zeros). `FillIdleGap` pushes the same synthesized silence into the tap, so the PCM stream
  stays continuous with wall clock exactly like the analyzer feed.
- Expose `AudioTrackOptions? Format` (device rate, 2 channels, 16 bits) once the client starts; null before
  / after. `ReadPcm`/`ResetPcm` forward to the tap. `WindowsAudioCapture` forwards the three members.
- Tests: float stereo downmix, mono duplication, clipping, int16 passthrough, ring wraparound, overflow
  drop count, `Reset` empties, `Read` returns 0 on empty.

**Gate:** Windows tests green; `dotnet build` 0 errors.

## Task 3 — CPU SinkWriter AAC track + MP4 probe + integration test

**Files:** `src/OpenVJ.Platform.Win/Encode/MfH264SinkWriter.cs`, new
`src/OpenVJ.Platform.Win/Encode/MfMp4Probe.cs`, `src/OpenVJ.Platform.Win/Encode/WindowsVideoEncoder.cs`,
`tests/OpenVJ.Tests.Windows/Encode/SinkWriterAudioTests.cs`.

- `MfH264SinkWriter` constructor gains `AudioTrackOptions? audio`.
  `ConfigureStreams`: after the video stream, add an AAC output stream and a PCM input stream:
  output `MFMediaType_Audio` / `MFAudioFormat_AAC`, `MF_MT_AUDIO_SAMPLES_PER_SECOND`,
  `MF_MT_AUDIO_NUM_CHANNELS`, `MF_MT_AUDIO_BITS_PER_SAMPLE=16`,
  `MF_MT_AUDIO_AVG_BYTES_PER_SECOND=24_000` (192 kbps); input `MFAudioFormat_PCM` with the same
  rate/channels/bits, block align and average bytes per second. If any audio configuration step throws,
  trace once and continue with the video stream only (degrade).
- `WriteAudio(ReadOnlySpan<byte> pcm, long timestampHns)`: fresh `IMFMediaBuffer` (same pattern as
  `CreateFrameBuffer`), sample time = timestamp, duration = `frames * 10_000_000 / rate`; a failure is
  counted in a new `AudioWriteFailures` and never thrown.
- `MfMp4Probe` (internal static): opens a file with `MFCreateSourceReaderFromURL`, reports whether a
  video and an audio stream exist and their durations (`IMediaSourceReader.GetPresentationAttribute` or a
  read-to-EOS drain). Used by tests and the record harness.
- Integration test (no GPU): 320x240/30 fps, 60 RGB32 frames (a solid colour) + 1 s of 440 Hz stereo
  PCM in 20 ms chunks; Stop; assert `FramesWritten == 60`, `AudioSamplesWritten >= 45`, and
  `MfMp4Probe` finds one audio stream with duration within one video frame of 1 s. ffprobe is not used in
  tests.
- `WindowsVideoEncoder` passes audio through to the writer and implements `EncodeAudio` (CPU path:
  writer.WriteAudio) and `AudioSamplesWritten`.

**Gate:** the new test passes locally; full Windows suite green.

## Task 4 — Hardware MPEG-4 sink with audio (env-gated proof)

**Files:** `src/OpenVJ.Platform.Win/Encode/H264HardwareEncoder.cs`, `WindowsVideoEncoder.cs`,
`tests/OpenVJ.Tests.Windows/Encode/HardwareEncodeIntegrationTests.cs`.

- `TryCreate`/`H264HardwareEncoder` take `AudioTrackOptions? audio`.
- `EnsureMuxer`: when audio is present, create the MPEG-4 sink with both the H.264 video type and the AAC
  output type, then `SetInputMediaType(1, pcmType, null)`. If the audio stream cannot be configured
  (missing AAC encoder, converter disabled), rebuild the muxer video-only and trace once — the take must
  still succeed. Try dropping `MF_READWRITE_DISABLE_CONVERTERS` only on the audio attempt if the PCM input
  is rejected; the video-only path keeps today's attributes.
- Audio jobs: `SubmitAudio(ReadOnlySpan<byte> pcm, long timestampHns)` copies into a bounded queue
  (timestamp+duration+bytes) under `_jobGate`; the existing submit worker is the only muxer writer. While
  the muxer does not exist, jobs wait; `EnsureMuxer` flushes them immediately after `BeginWriting`.
  Queue full = drop + failure count. `Stop` drains remaining audio after the video drain, before
  `Finalize`. Counters: `AudioSamplesWritten`.
- Extend the env-gated hardware test with a PCM feed and assert the probe finds the audio stream; run it
  once with `OPENVJ_HW_ENCODE_TEST=1` on this box and report the result.

**Gate:** env-gated test + full suite green.

## Task 5 — Offline file audio (`MfAudioFileSource`)

**Files:** `src/OpenVJ.Platform.Win/Decode/MfAudioFileSource.cs` (new),
`src/OpenVJ.Platform.Win/Capture/WindowsCaptureRig.cs`,
`tests/OpenVJ.Tests.Windows/Decode/MfAudioFileSourceTests.cs` (new).

- `MfAudioFileSource.TryOpen(path, out source)`: `MFCreateSourceReaderFromURL`, deselect all streams,
  select `MF_SOURCE_READER_FIRST_AUDIO_STREAM`, set the current media type to PCM 16-bit stereo at the
  source's native sample rate (read the native type first). If that type is not accepted, try the native
  type when it is already PCM 16-bit stereo; otherwise return null (no audio track, degrade). Never throw
  for a file without audio.
- `TryRead`: blocking `ReadSample` on the audio stream; EOS returns false; a sample is converted to a
  contiguous PCM block (`ReadOnlyMemory<byte>`), timestamp = sample time. `Format` = rate/2/16.
- `WindowsCaptureRig.CreateFileAudioSource` returns `MfAudioFileSource.TryOpen(path, out source) ? source : null`.
- Test: write a temporary 48 kHz/16-bit/stereo WAV (1 s, 440 Hz) with `BinaryWriter`; open it through the
  rig seam; read to EOS; assert ~1 s of PCM and monotonically increasing timestamps.

**Gate:** the new test + suite green.

## Task 6 — Session feeding + live verification

**Files:** `src/OpenVJ.Desktop/Rendering/ViewportSession.cs`, plus docs.

- `StartRecording`: choose `AudioTrackOptions? audio = offlineTimestamps ? _fileAudio?.Format : _audio.Format;`
  pass it to `encoder.Start(...)`; for live takes call `_audio.ResetPcm()` right after the encoder starts
  (discard pre-take loopback buffered in the ring).
- Record sink, live (`!offlineTimestamps`): after `Encode(video, ts)`, drain `_audio.ReadPcm` into a
  per-take 32 KB buffer and call `EncodeAudio(chunk, audioCursor * 10_000_000 / rate)`, advancing the
  cursor by the chunk's frame count. No allocation per chunk after the first.
- Record sink, offline: after `Encode(video, ts)`, drain `_fileAudio` blocks while
  `blockTimestamp <= ts + 10_000_000 / (2 * fps)` and call `EncodeAudio(block, blockTimestamp)`. Do not
  drain audio past the last video frame (keeps the MP4 duration equal to the video).
- `RenderFileAsync`: open `_fileAudio = _capture.CreateFileAudioSource(path)` before `StartRecording`,
  dispose it in the existing `finally`; a null source means a video-only render.
- Record harness log: append `audio={encoder.AudioSamplesWritten}` to the `[record] stopped` line.
- Live proof on this box:
  1. Start a tone into the default render endpoint in the background:
     `ffplay -nodisp -autoexit -f lavfi -i "sine=frequency=440:duration=8"`.
  2. `OPENVJ_RECORD_SECONDS=5 OPENVJ_METRICS_STDOUT=1 dotnet run --project src/OpenVJ.Host.Win`.
  3. `ffprobe -v error -show_entries stream=codec_type,codec_name,duration -of json <mp4>`: one H.264
     video stream and one AAC audio stream; audio duration within 0.15 s of video (measured over a 5 s
     take; the acceptance target is one frame for offline, record the measured live delta).
- Offline proof: generate a 6 s clip with audio
  (`ffmpeg -f lavfi -i testsrc2=size=640x360:rate=30 -f lavfi -i sine=frequency=440:sample_rate=48000
  -t 6 -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest .pi/media/audio-test.mp4`), run
  `OPENVJ_RENDER_FILE=.pi/media/audio-test.mp4 dotnet run --project src/OpenVJ.Host.Win`, then ffprobe the
  output: AAC present and its duration within one frame of the video duration. A clip without audio
  renders video-only (verify with a no-audio source).
- Update the parent plan progress + `.pi/active-task.md`, commit docs.

**Gate:** full suite green; both ffprobe proofs recorded in the task report.

## Out of scope

Playback/monitor audio (3b), audio DSP/effects, per-bank audio settings, 5.1/other channel layouts,
resampling, LAN audio, macOS.
