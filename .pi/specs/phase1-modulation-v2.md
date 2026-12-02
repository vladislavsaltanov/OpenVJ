# Phase 1 / Slice A2 — modulation v2: sources, fan-out, random, audio, MIDI

The owner asked for, per parameter: **random**, **audio reaction** (range, strength, activation threshold,
remap/map), **sin**, **MIDI trigger**, and **one source feeding several parameters** (fan-out).
This supersedes the LFO-only model in `.pi/specs/phase1-control-path.md` §ModulationMatrix.

## Model: a source is shared, a route is per target

The old `Modulator(Target, Shape, Rate, Depth, ...)` fused "what drives it" and "where it goes", so one
LFO could not drive two parameters. Split it:

```csharp
public enum ModSourceKind { Lfo, Random, Audio, Midi }
public enum RandomMode { Hold, Smooth, Trigger }         // sample@clock, interpolated, one value per trigger
public enum ModCurve { Linear, Exponential, Logarithmic, Square, SCurve }
public enum MidiMode { Continuous, NoteGate, NoteVelocity }

/// One driver instance; routes read it. Immutable, JSON-friendly.
public sealed record ModSource(
    string Id, ModSourceKind Kind, string Title,
    LfoShape Shape = LfoShape.Sine, double RateHz = 0.5, bool TempoSynced = false,   // Lfo
    RandomMode Random = RandomMode.Hold, int Seed = 0,                                // Random
    int Band = 0, float Threshold = 0.15f, float AttackMs = 10f, float ReleaseMs = 180f, // Audio
    bool TriggerOnly = false,                                                          // Audio/Random one-shot
    int MidiChannel = 0, int MidiController = 74, MidiMode Midi = MidiMode.Continuous);

/// One target of a source: every knob the owner asked for lives here, so the same source can hit many params.
public sealed record ModRoute(
    string SourceId, string TargetAddress, int Component = 0,
    float Depth = 0.5f,        // strength: 0..1 of the declared span
    float RangeMin = 0f,       // window of the normalized source value that maps onto the target span
    float RangeMax = 1f,
    ModCurve Curve = ModCurve.Linear,
    bool Bipolar = true);      // true: swings ±span/2, false: 0..+span
```

**Pipeline (one uniform rule for every kind):** source → normalized `0..1` → window `[RangeMin, RangeMax]`
→ `Curve` → bipolar `[-1, 1]` / unipolar `[0, 1]` → `* Depth * (Max-Min) * (Bipolar ? 0.5 : 1)` → added to the
resolved component → `ParamLayout.ClampTo`.

- **Lfo**: `(sin..)  -1..1` → `(v+1)/2`; tempo-synced reads `ContinuousBeats * RateHz`, free reads
  `FrameContext.TimeSeconds * RateHz`.
- **Random**: `Hold` = splitmix of the cycle index (deterministic, reseeded by `Seed`), `Smooth` = linear
  interpolation between two cycle-index hashes, `Trigger` = a one-shot envelope retriggered on the beat grid.
- **Audio**: band energy from `IModulationInput`, gated by `Threshold` (`< Threshold` contributes nothing, so a
  quiet room does not wobble the look), then an attack/release envelope (`AttackMs`/`ReleaseMs`) owned by the
  analysis side. `TriggerOnly` turns a threshold crossing into a one-shot envelope instead of a continuous value.
- **Midi**: `Continuous` = the 0..1 controller value, `NoteGate` = 1 while a note is held, `NoteVelocity` = a
  decaying 0..1 pulse from the last note-on.

**Fan-out is the point:** `ModulationMatrix` resolves every source **once per frame** into a preallocated array,
then routes are a flat node-indexed table of read-only entries — N routes cost one source evaluation, zero
allocation, no dictionary on the frame path.

## Runtime input seam

Audio and MIDI values arrive from outside Control:

```csharp
// src/OpenVJ.Core/Modulation/ — Core owns the data, because the preset model lives here and Core cannot
// reference Control. Control/Modulation keeps only the evaluator (Lfo, ModMap, SourceResolver, ModulationMatrix).
namespace OpenVJ.Core.Modulation;

/// Per-frame inputs a probe-fed source reads. Implementations update on their own thread and publish the latest
/// frame of values; a missing input makes its sources contribute nothing (degrade, never fail).
public interface IModulationInput
{
    /// [Query] Normalized 0..1 energy per band; false when no analyzer is running.
    bool TryGetBands(out ReadOnlySpan<float> bands);
    /// [Query] Normalized 0..1 controller value; false when no such controller is bound/seen.
    bool TryGetController(int channel, int controller, out float value);
    /// [Query] 0..1 gate (held note) and 0..1 decaying pulse (last note-on) for a channel.
    bool TryGetTrigger(int channel, out float gate, out float velocity);
}
```

`ModulationMatrix.Input { get; set; }` — settable from any thread between frames.

## Providers (separate waves)

1. **Audio analysis** — `src/OpenVJ.Audio`: WASAPI loopback capture (CsWin32 `IAudioClient`, shared mode,
   48 kHz, mono downmix) → 2048-sample Hann window, hop 512 → radix-2 FFT → 12 log-spaced bands (40 Hz..16 kHz)
   with perceived-loudness compensation → per-band attack/release envelope + sliding peak normalization.
   Publishes `IModulationInput`. Spec §13.
2. **MIDI in** — `src/OpenVJ.Platform.Win/Midi`: WinMM `midiInOpen` callback thread → preallocated ring → the
   matrix's `IModulationInput` view. Note/CC/PC, channel filter, per-controller latest value. Spec §12.5
   (Windows MIDI Services is the Win11 path; WinMM is the documented Win10 fallback and the same model).
3. **UI** — per-parameter modulation editor: a source picker (Sin / Random / Audio / MIDI + band/controller),
   range, strength, threshold, curve (remap) and a one-shot toggle; plus a shared-source list so one LFO can be
   assigned to several parameters (fan-out) and edited in one place.

## Files touched now (wave 1, engine only)

- `Control/Modulation/`: `ModSourceKind.cs`, `RandomMode.cs`, `ModCurve.cs`, `MidiMode.cs`, `ModSource.cs`,
  `ModRoute.cs`, `IModulationInput.cs`, `ModMap.cs` (range/curve/bipolar maths, pure), `SourceResolver.cs`
  (one frame of normalized values), rewrite `ModulationMatrix.cs`; keep `Lfo.cs`/`LfoShape.cs`.
- `Control/Banks/SceneBank.cs`: `Sources` + `Routes` instead of `Modulators`.
- Tests: fan-out, window, each curve, threshold gating, random determinism, audio/midi without input,
  bipolar vs unipolar, `DeckPair` still binds routes on load.

## Gates

- Build 0 errors, tests green, `Load`-time route binding still covers the deck path.
- A live run where (a) one LFO drives two parameters of one node, (b) a random source drives a third, and
  (c) the audio bands move a fourth once the analyzer lands.

## Desktop migration checklist (wave 2, Main — closes the build)

`src/OpenVJ.Desktop` is the only consumer of the old `Modulator`; it is migrated in one pass right after the
engine wave lands:

1. `Rendering/SceneRenderer.cs` — `_pendingModulators` becomes `(IReadOnlyList<ModSource> Sources, IReadOnlyList<ModRoute> Routes)`; `SetModulators` becomes `SetModulation(sources, routes)`; `FlushEdits` reloads the current bank with both lists.
2. `Rendering/StarterBanks.cs` — the `Lfo(...)` helper splits into a shared `ModSource` per bank plus `ModRoute`s (this is the first fan-out example: one `Sin 1` into two parameters in banks 2 and 4).
3. `Ui/ShellViewModel.cs` — `RoutesFor`/`SetNodeModulators`/`ModulatorSink` are replaced by a deck-level source list plus per-node route map, flattened into one `SetModulation` call.
4. `Ui/NodeParamsViewModel.cs` — delete `LfoViewModel` (the old lane); the editor wave installs `ModulationEditorViewModel` in its place.
5. `Ui/NodeCanvasViewModel.cs` — ctor loses the route delegates; `OpenParams` passes the node address only.
6. `MainWindow.axaml.cs` — `ModulatorSink` wiring removed; the editor's sink replaces it.
7. `tests/OpenVJ.Tests/Ui/TransportViewModelTests.cs` — `SceneBank(... Array.Empty<Modulator>())` becomes `Array.Empty<ModSource>(), Array.Empty<ModRoute>()`.
