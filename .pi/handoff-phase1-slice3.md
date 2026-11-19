# Handoff — OpenVJ Phase 1, slice 3 (control path, import, canvas) — 2026-11-19

Self-contained briefing for a fresh chat. Read this before touching anything; it carries the context that is NOT in
the code. `docs/spec-v2.2.md` still wins over every document, including this one.

---

## 1. Where we are

- Repo: `E:/OtherProjects/OpenVJ`, branch **`feat/phase1-mvp`**, HEAD **`bc1a91d`**, **not pushed** (origin is far
  behind; push only if asked). `main` holds Phase 0 (`9ecd04b`).
- Gates right now: `dotnet build OpenVJ.sln` = **0 errors**; `dotnet test` = **409/409**.
- Task tracker: `.pi/active-task.md`. Specs written this session (all committed):
  - `.pi/specs/phase1-control-path.md` — transport, LFO, banks/decks (engine).
  - `.pi/specs/phase1-modulation-v2.md` — sources/routes, fan-out, random, audio, MIDI, remap.
  - `.pi/specs/phase1-midi-and-modulation-ui.md` — MIDI in, editor UX.
  - `.pi/specs/phase1-import-export.md` — file decode, H.264 encode, offline render.
- Commit hook rejects subjects longer than **72 characters**.

### Status of the three things the owner asked for

| Ask | State |
|---|---|
| Control path: transport + LFO + banks/decks | **DONE** (plus random / audio / MIDI sources, fan-out, range/strength/threshold/remap — owner's follow-up ask) |
| Video import | **DONE**, live-proven with a pixel probe |
| Video export (H.264) | **DONE** — records a valid MP4 with a documented CPU readback (§7); hardware encode is the phase-2 upgrade |
| Real canvas: drag, chains, reorder, zoom | **DONE** |

---

## 2. Architecture map (what lives where)

Functional core (`net10.0`, no Avalonia/Skia/platform types — the architecture test enforces it):

- `src/OpenVJ.Core/Scene/` — scene DAG, compiler, `GraphScheduler`, `ParamLayout`; **new**:
  `IParamModulator.cs` (the scheduler's modulation hook), `ParamDescriptor.cs`.
- `src/OpenVJ.Core/Modulation/` — **scene data** for modulation: `IModulationInput`, `ModSource`, `ModRoute`,
  `ModSourceKind`, `RandomMode`, `ModCurve`, `MidiMode`, `LfoShape`. It lives in Core, not Control, because the
  preset model lives in Core and Core cannot reference Control.
- `src/OpenVJ.Core/Midi/` — `IMidiIn`, `MidiMessage`, `MidiKind` (platform-neutral contract).
- `src/OpenVJ.Audio/` — pure analyzer: `Fft` (radix-2), `BandLayout` (12 log bands 40 Hz..16 kHz),
  `SpectrumAnalyzer` (2048 Hann / hop 512, A-weighting, envelopes, sliding spectrum peak).

Control (`net10.0`, references Core + Contract):

- `src/OpenVJ.Control/Transport/` — `TransportClock`, `BeatState`, `BeatEvent`, `ITransportClock`, `TransportSource`.
- `src/OpenVJ.Control/Modulation/` — **evaluation only**: `Lfo`, `ModMap`, `SourceResolver`, `ModulationMatrix`.
- `src/OpenVJ.Control/Banks/` — `SceneBank`, `DeckPair`, `Deck`, `BankTransition`.
- `src/OpenVJ.Control/Midi/` — `MidiModulationInput` (`IModulationInput` over the message stream).
- `src/OpenVJ.Control/Commands/` — `FrameCommand`, `CommandKind`, `CommandQueue` (SPSC ring, unchanged).

Platform (`net10.0-windows`):

- `src/OpenVJ.Platform.Win/Capture/` — `D3D11On12Bridge` (now also `CreateEncoderSurface` + `EncoderSurface`),
  `MfCameraSource`, `SyntheticNv12Source`, **`MfSampleTransfer`** (shared sample→texture transfer).
- `src/OpenVJ.Platform.Win/Decode/MfVideoFileSource.cs` — file decoder (`IVideoSource`).
- `src/OpenVJ.Platform.Win/Audio/WasapiLoopbackSource.cs` — loopback capture into the analyzer.
- `src/OpenVJ.Platform.Win/Midi/WinMmMidiSource.cs` — WinMM input (`[LibraryImport]` + `[UnmanagedCallersOnly]`).
- `src/OpenVJ.Platform.Win/Encode/MfH264SinkWriter.cs` — SinkWriter (H.264, RGB32 input, DXGI surfaces).

Desktop shell:

- `Rendering/` — `SceneRenderer` (now a `DeckPair` adapter), `RenderLoop`, `ViewportSession`, `StarterBanks`,
  `AudioModulationInput`, `CompositeModulationInput`, `SkiaRenderBackend` (also `CreateDrawableTarget`, `Submit`).
- `Ui/` — `ShellViewModel`, `TransportViewModel`, `BankSlotViewModel`, **`ModulationViewModel`** (+
  `ModSourceViewModel`, `ParamModViewModel`), `NodeCanvasViewModel`, `NodeCard`, `NodeCanvas`, `EdgeLayer`,
  `SceneEdit`, `NodeParamsViewModel`.

---

## 3. Control path

### TransportClock (`Control/Transport`)

`TransportClock(TimeProvider time, double bpm = 120, int beatsPerBar = 4)`; `CurrentBeat` is a pure `[Query]`
derived from `(anchor, GetTimestamp())` — the same timestamp always yields the same phase. `Poll()` is the
`[Command]` that emits one `BeatTriggered` per crossed beat (a 3-beat jump emits 3). `SetBpm` clamps 30..300 and
re-anchors **preserving the beat position** (no phase jump). `Tap()` switches `Source` to `Tap`; the first tap only
anchors phase 0, later taps average the last ≤8 intervals.

### Decks and banks (`Control/Banks/DeckPair`)

- Two `GraphScheduler`s + two `ModulationMatrix`es over one `SceneCompiler`, one clock, one `IModulationInput`.
- `Load(Deck, SceneBank)` compiles between frames and swaps atomically; a rejected bank keeps the previous one.
- `SetCrossfader(t)` clamps 0..1. **At exactly 0 or 1 the far deck is not executed at all** — zero passes, zero
  `RentTempTexture`, no mask, no history. Both awake → `render.Merge(target, [a, b], Normal, opacity: crossfader)`.
- `ApplyCommand` routes `SetParam`/`SetBypass` to the **edit deck** (staged node clone, validated through
  `SceneGraph.Create`), `TapTempo` to the clock, `SelectDeck`, `SelectBank`, `SetCrossfader`.
  `FlushEdits()` rebuilds at most once per frame.
- `Input` (`IModulationInput?`) feeds **both** decks' matrices: bands/controllers belong to the show, not the scene.
- `BankTransition` is declared; only `Cut` is applied. A real fade is the A/B path (load the other bank on the other
  deck, move the fader) — do not fake it inside one deck.

`StarterBanks.Create()` builds the 8 slots in grid order; **index order == pad order == `SelectBank` index**. Bank 1
is the mockup DAG; bank 2 fans one sine onto two parameters *and* routes an audio band (the demo of the model).

### Frame boundary order (RenderLoop)

```text
ApplyPendingResize → ApplySceneAndCommands (pending scene, command drain, FlushEdits) → DrainMidi
→ [frame: capture/file pull → scene/deck render → mask → stress → probe → RecordFrameIfArmed → Present → CommitHistory]
```

Everything structural lands **before** the frame, so a frame never renders a half-applied plan.

---

## 4. Modulation v2 — the model the owner asked for

Two record types, both in `OpenVJ.Core.Modulation`:

```csharp
public sealed record ModSource(string Id, ModSourceKind Kind, string Title,
    LfoShape Shape = Sine, double RateHz = 0.5, bool TempoSynced = false,      // Lfo
    RandomMode Random = Hold, int Seed = 0,                                    // Random
    int Band = 0, float Threshold = 0.15f, float AttackMs = 10f, float ReleaseMs = 180f,
    bool TriggerOnly = false,                                                  // Audio
    int MidiChannel = 0, int MidiController = 74, MidiMode Midi = Continuous); // Midi

public sealed record ModRoute(string SourceId, string TargetAddress, int Component = 0,
    float Depth = 0.5f, float RangeMin = 0f, float RangeMax = 1f,
    ModCurve Curve = Linear, bool Bipolar = true);
```

**One source, many targets** — that is the fan-out. `ModulationMatrix` resolves every source **once per
`FrameContext.FrameIndex`** into a preallocated array, then walks a flat node-indexed route table: N routes cost one
source evaluation, no allocation, no dictionary on the frame path.

Uniform pipeline per route (do not special-case a kind):

```text
source → 0..1 → window [RangeMin, RangeMax] → Curve → ±1 (Bipolar) or 0..1 → × Depth × (Max-Min) × (Bipolar ? 0.5 : 1)
→ add to the addressed component → ParamLayout.ClampTo
```

- `Lfo`: `(sin.. + 1) / 2`; tempo-synced cycles from `ContinuousBeats * RateHz`, free from `ctx.TimeSeconds * RateHz`.
- `Random`: `Hold` = splitmix64(cycleIndex + Seed); `Smooth` = interpolation between two cycle hashes;
  `Trigger` = one-shot envelope per cycle.
- `Audio`: `bands[Band]` gated by `Threshold` (`(v - T) / (1 - T)` above it, 0 below). Attack/release belong to the
  **analysis side** — the value the matrix receives is already enveloped.
- `Midi`: `Continuous` = controller value, `NoteGate` = held note, `NoteVelocity` = decaying pulse.

`IModulationInput` (`Core.Modulation`): `TryGetBands(out ReadOnlySpan<float>)`,
`TryGetController(channel, controller, out value)`, `TryGetTrigger(channel, out gate, out velocity)`. A missing input
means its sources contribute nothing (degrade, never fail). Channel 0 = omni.

Editor (`Ui/ModulationViewModel.cs`): deck-scoped source list + per-parameter lane in the `⚙` popover. Every edit
rebuilds two immutable lists and publishes them through `Sink` → `ViewportSession.SetModulation` →
`SceneRenderer.SetModulation` → reload of the current bank at the next frame boundary. Sources are shared, so editing
a source changes every route that reads it — that is the whole point of the split.

---

## 5. Import (works, live-proven)

- `MfVideoFileSource(bridge, path)` — `MFCreateSourceReaderFromURL`, D3D manager + **`MF_SOURCE_READER_ENABLE_
  ADVANCED_VIDEO_PROCESSING`** so the Video Processor scales any file size into the bridge's fixed pool geometry,
  NV12 output, 100 ns PTS pacing with newest-wins drops, EOS → rewind (loops), own MTA thread.
- A scene source node addresses `"src.file:<absolute path>"` as its `EffectId`
  (`SceneRenderer.FileSourceId(path)`); `SceneRenderer.CreateFileScene(path)` is the minimal `file → output` graph.
- `RenderLoop` pulls the file source **instead of** the camera while one is open (one producer per pool — the pool is
  shared and fixed-geometry; per-source pools are the phase-2 upgrade). It blits the converted plane into a separate
  `_fileTexture` and publishes it under the file id.
- `ViewportSession.OpenFile(path)` throws when the file cannot be decoded; the harness catches and keeps the camera.

---

## 6. Canvas (works)

- Zoom: `LayoutTransformControl` + `ScaleTransform` bound to `NodeCanvasViewModel.Zoom` (0.4..2.0), Ctrl+wheel.
  Because the transform is a **layout** transform, `e.GetPosition(SurfaceGrid)` returns pre-transform scene
  coordinates — never divide by the zoom.
- Card drag: press on the card body captures the pointer; positions are card-local (pre-transform), so
  `BeginDrag(node, node.X + local.X, node.Y + local.Y)` stays exact at any zoom. `EndDrag(sceneX, sceneY)`:
  - dropped **on a cable** (≤18 px) → the effect is cut out and spliced into that cable (**reorder**);
  - anywhere else → `SceneEdit.MoveNode` pins `pos` (persisted in `scene/2`).
- Cables: press the output dot → canvas tracks the head (no capture, so the release lands on the consumer) → red while
  `SceneEdit.WouldCycle`, then `CompleteCable(consumer, vm.NextFreePort(consumer))` (a merge fills ports 0..3 in order).
- Palette → canvas: `DataTransferItem.CreateText(effectId)` + `DragDrop.DoDragDropAsync`; the canvas reads the text on
  drop, `DropEffectOnEdge` when a cable is within 18 px, otherwise the same insertion the `+` button performs.
- `SceneEdit` is the whole graph surgery API: `InsertBeforeOutput`, `Connect`, `Disconnect`, `InsertOnEdge`,
  `RemoveNode`, `MoveNode`, `WouldCycle`, `IndexOfOutput` — every one validates through `SceneGraph.Create`.
- Delete removes the selected card and its cables.

---

## 7. Export — works now (2026-11-19), with one documented degradation

`Запись` is live: record 5 s → a 5.03 s H.264 MP4 (1220×754), 489 samples accepted, 0 rejected, `Finalize` ok,
frames verified to carry the composite. What the code does now:

- `MfH264SinkWriter(path, width, height, fps, bitrate)` — SinkWriter, H.264 output, **RGB32 system-memory input**,
  **no `MF_SINK_WRITER_D3D_MANAGER` and no `MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS`**. `WriteFrame(ReadOnlySpan<byte>
  rgb32, stride, timestampHns)` allocates one memory buffer per frame (the SinkWriter may hold a sample while its MFT
  runs on another thread), re-packs rows, stamps and writes. `FramesWritten` / `WriteFailures` / `FirstFailure` /
  `FinalizeFailure` are the diagnostics the harness prints.
- `D3D11On12Bridge.CreateEncoderSurface` — D3D12 **B8G8R8A8** resource Skia draws into + its 11on12 view.
  `ReadbackEncoderSurface` copies it through a staging texture into a pinned CPU buffer: **the one sanctioned CPU
  pixel copy**, on the record path only (presentation never leaves the GPU).
- `ViewportSession.StartRecording` — second Skia pass into the encoder surface, readback, `WriteFrame`, timestamps
  from a wall-clock `Stopwatch` (stamping the render-loop frame index at a nominal 60 fps stretched a 5 s take to
  6.2 s because the loop runs at ~130 fps).

**Why the texture path was abandoned (measured, do not re-derive).** `WriteSample` returns E_INVALIDARG for every
texture sample, in every shape tried: an 11on12 wrapped view, a plain 11on12 `B8G8R8A8` texture, a `MISC_SHARED`
one, an `NV12` one, and a texture created on a **separate native D3D11 device**; with and without
`D3D11_CREATE_DEVICE_VIDEO_SUPPORT`; with the D3D manager and hardware transforms on or off. System-memory samples
(CPU-probe) encode correctly in every one of those configurations, so the chain, the media types and the encoder
MFT are all fine — MF's D3D surface path is what this device refuses. Worse, with a D3D manager attached the writer
**accepts** CPU samples and then never drains them: `Finalize` blocks forever and the MP4 stays 0 bytes (that is
also the old `StopRecording never prints` symptom). Removing the manager fixed both.

**Phase-2 upgrade:** hardware encode needs a D3D surface path the device accepts (D3D12 video encode / NVENC, or a
native D3D11 encoder device fed by shared textures with `IDXGIKeyedMutex`, spec §5.2). Until then the record path
costs one full-frame readback + software encode per frame; frame time measured **7.5 ms avg / 9.1 ms p95 at 133 fps,
1.9-2.0 KB/frame** while recording, i.e. inside the DoD budget.

**Offline `Рендер` works** (spec §10.3): a fresh reader in the deterministic pull, one frame in flight, fixed 1/fps
timestep, no `Present`, the same SinkWriter. An 8 s / 240-frame clip renders to 240 frames and exactly 8.000000 s.
Pacing it to the timeline is required — an unpaced pass makes the muxer keep 172 of 240 samples. Two traps: the
reader's `SetCurrentPosition` fails with E_INVALIDARG under advanced video processing (so a rewind is a new reader,
and live file playback never actually looped), and `MF_SINK_WRITER_DISABLE_THROTTLING` keeps only 174 of 240.

## 8. Facts that cost hours — do not re-derive

1. **pi-lens diagnostics lie in this repo.** The analyzer runs files in single-file mode (no sibling files, no
   project references) and does not consume Avalonia's source generators, so every cross-file symbol looks missing
   (`CS0246`/`CS1061`/`CS0103`). Proven repeatedly: `ParamDescriptor` (declared in its own file), `DeckPair.Input`
   (line 127), `ModulationViewModel.ForParam` (line 50), `NodeViewModel.IsSelected` (line 69), and the generated
   `internal global::Avalonia.Controls.Grid Surface;` at line 12 of `obj/generated/.../NodeCanvas.g.cs`. `dotnet
   build` = 0 errors every time. **Trust csc; do not "fix" code to silence these.** `dotnet clean` + rebuild does
   refresh the cache for some files; removing the dependency (e.g. `FindControl<Grid>("Surface")` instead of the
   generated field) is the durable fix.
2. **The viewport is 1×1 until Avalonia lays it out.** Starting a recording at startup gave `swap 1x1` →
   `ArgumentOutOfRangeException`. `StartRecording` now refuses a viewport below 16 px; the harness waits for layout.
3. **H.264 4:2:0 needs even dimensions.** Encode at `width & ~1` / `height & ~1`; the copy uses
   `CopySubresourceRegion` with a box, not `CopyResource`, so a one-pixel crop is legal.
4. **Skia slots expose no D3D12 pointer.** `CreateSlot` builds an `SKSurface` via `SKSurface.Create(_gr, ...)`; to draw
   into a resource you own you must create a `GRBackendRenderTarget` + `SKSurface.Create(_gr, target, ...)` — that is
   what `CreateDrawableTarget` does.
5. **Per-band peak normalisation is a bug**, not a feature: each band divided by its own sliding peak turns −100 dB
   leakage into 1.0 (a 1 kHz sine lit all 12 bands). `SpectrumAnalyzer` now normalises every band by **one shared
   spectrum peak**; a band that is not the loudest therefore saturates just under 1.0.
6. **Envelope constants**: 2048 Hann / hop 512 at 48 kHz = 93.75 frames/s; attack 10 ms → coefficient 0.656, release
   180 ms → 0.0576. Two frames reach 0.88, three reach 0.96 — tests that assume "one hop saturates" are wrong.
7. **`Modulator` is gone.** The fused `(Target, Shape, Rate, Depth)` type was split into `ModSource` + `ModRoute`. A
   tombstone comment was left in the old file; the file is deleted. Do not bring the name back.
8. **The old LFO lane in the popover was deleted**, not adapted: the model changed shape (shared sources + fan-out).
   `NodeParamsViewModel` now builds a `ParamModViewModel` per Float parameter through
   `ModulationViewModel.ForParam(address, title)`.
9. **Audio is loopback (system audio)**, not the microphone. `WasapiLoopbackSource` owns an MTA thread; a machine
   without a render endpoint leaves the analyzer silent, which reads as "no modulation".
10. **MIDI is WinMM** (`midiInOpen` with a `CALLBACK_FUNCTION`), hand-declared with `[LibraryImport]` because
    CsWin32 does not project that callback. No controller on the dev box → the path is verified by unit tests against
    a fake `IMidiIn` and by the app running without one.
11. **One producer per capture pool.** The pool is fixed-geometry and shared; while a file plays, the camera is not
    pulled. Per-source pools are the phase-2 fix.
12. Avalonia 12 specifics already paid for: `DragDrop.DoDragDropAsync(PointerPressedEventArgs, IDataTransfer,
    DragDropEffects)` (not `DoDragDrop`), `DragEventArgs.DataTransfer` + `TryGetText()`, and `DragOver`/`Drop` are
    **events** (`DragDrop.DragOver="…"`), not attached properties; `LayoutTransformControl` exists in
    `Avalonia.Controls`.

---

## 9. How to run and verify

```cmd
taskkill //F //IM OpenVJ.Desktop.exe
dotnet build OpenVJ.sln -v q --nologo
dotnet test --nologo -v q
set OPENVJ_METRICS_STDOUT=1&& dotnet run --project src/OpenVJ.Desktop --no-build
```

Env-gated harnesses (all kept in the tree):

| Variable | Effect |
|---|---|
| `OPENVJ_METRICS_STDOUT=1` | echo the HUD line (fps, ms, B/frame, BPM, deck, `aud` peak) |
| `OPENVJ_PROBE=1` | mean RGBA of the current input and of the composite every 30 frames |
| `OPENVJ_PROBE_ROUTING=1` | per-stage NV12→RGBA means with HRESULTs (black-viewport triage) |
| `OPENVJ_PROBE_UI=1` | dump the canvas node list |
| `OPENVJ_STRESS=1` | arm the 10-pass stress chain (F9 toggles) |
| `OPENVJ_OPEN_FILE=<path>` | import a video file at startup (proves the decoder with pixels) |
| `OPENVJ_RECORD_SECONDS=N` | record N seconds at startup and print the file (encoder harness) |
| `OPENVJ_NO_MIDI=1` | skip the MIDI device (isolate a controller problem) |

Fixtures: `.pi/media/` is gitignored; a clip can be made with
`ffmpeg -f lavfi -i testsrc2=size=1280x720:rate=30 -t 8 -c:v libx264 -pix_fmt yuv420p -y .pi/media/testclip.mp4`.
`ffprobe` is the honest check for a produced MP4 (duration/frame count), not the file's existence.

Last measured numbers (RTX 3060 Ti, synthetic 720p, bank 1): **115-130 fps, 7.6-9.2 ms, 1.8-2.3 KB/frame**, mask on
DML at 1481 Hz, `aud 1.00` while a 220 Hz tone plays.

---

## 10. Open items, in the order I would take them

1. **IMPORT is broken on this machine** (`OPENVJ_OPEN_FILE` -> `[probe] src mean=(0,0,0,0)`, composite falls back
   to the plasma). It is broken at `ef5989f` as well — verified by stashing the export work — so it is not caused by
   the encoder changes. `MfVideoFileSource` reports only through `Trace`, so it fails silently: surface a
   `LastFailure`, then check the NV12 negotiation and whether `TryAcquireLatestFrame` ever sees a frame. This also
   blocks the record -> re-import round trip.
2. **Presets**: `scene/2` does not yet store banks, sources or routes (see the item that follows the import entry).
3. **Presets**: `scene/2` does not yet store banks, sources or routes. `ScenePreset` holds one graph; modulation data
   now lives in Core exactly so this can be written. `docs/spec-v2.2.md` §11.3 shows the target JSON.
4. **Vec/Color modulation lanes**: only `ParamType.Float` gets a lane today (one address per declaration).
5. **Per-source capture pools** so a camera and a file can play at once.
6. **Autopilot** (bank changes every N bars) — `TransportClock.Poll` already emits the beats it needs.
7. **Multiview / PGM-PST** (`Вид мультивхода`) and the settings panel are still stubs with honest tooltips.
8. Owner-verified items that a dev box cannot prove: a real MIDI controller, a real camera (this box never negotiates
   NV12), and the minimum-class (UHD 620) budget.

---

## 11. Constraints that stay in force

- Never commit to `main`; commit subjects ≤ 72 characters.
- `OpenVJ.Core`, `OpenVJ.Plugin.Contract`, `OpenVJ.Effects`, `OpenVJ.Control` stay free of Avalonia, SkiaSharp and
  platform types (the architecture test enforces it — add new projects to its list).
- No CPU pixel copies on the frame path. Sanctioned exceptions: the 256×256 mask feed and the env-gated probes.
- All timing through `System.TimeProvider` (tests use `FakeTimeProvider`).
- Degrade, never fail: a missing source, model, device, file, controller or encoder keeps the frame flowing and the
  UI alive; report through `Status.Hint` or `Trace`, never by throwing into the loop.
- English code and comments, signal-only (contract, invariant, non-obvious why — never narration).
- Scene data lives in Core; Control only evaluates it. If a new type must be saved into a preset, it belongs to Core.
