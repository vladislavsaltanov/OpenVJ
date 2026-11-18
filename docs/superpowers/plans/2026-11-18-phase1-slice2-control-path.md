# Phase 1 / Slice 2 — Control path: transport clock, frame commands, modulation

> **For agentic workers:** REQUIRED SUB-SKILL: use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax.

**Goal:** every live gesture — MIDI knob, UI slider, tap tempo, autopilot — becomes one command applied atomically at the next frame boundary, and tempo-dependent parameters (LFO) resolve deterministically from a single clock.

**Architecture:** `OpenVJ.Control` (pure `net10.0`) owns three things and nothing else: `TransportClock` (Internal + Tap, `TimeProvider`-driven), a preallocated lock-free `CommandQueue` that the render thread drains once per frame, and `ModulationMatrix`, which writes LFO/route values into the per-node `ParamValue[]` the scheduler already resolves. Platform MIDI adapters live in `OpenVJ.Platform.Win` behind `IMidiAdapter`; Control never names a platform type. The playlist/shell only writes commands.

**Spec:** `docs/spec-v2.2.md` §12.4 (transport), §12.6 (threading model, ≤1 frame latency, zero allocations), §12.7 (contracts), §7.3 (modulation), §6.3 (frame-boundary command application).

## Global Constraints

- `OpenVJ.Control` targets pure `net10.0`: no Avalonia, no SkiaSharp, no platform packages (the architecture test enforces it — add Control to the test's quarantine list).
- All time through `System.TimeProvider`; tests use `FakeTimeProvider`.
- The command path allocates **nothing** in steady state: a fixed-capacity ring, `Span`-based drain, no LINQ, no closures, no string interpolation.
- MIDI callbacks never touch the UI thread and never mutate the graph directly: they enqueue.
- English code/comments, signal-only comments.

## Review Focus

1. A command burst (500 events in one frame) must not drop an event silently, and must not reorder two commands addressed to the same parameter.
2. Tap tempo with irregular taps (human jitter) must converge, not oscillate; a single tap must not divide by zero.
3. `CommandQueue` full: the policy must be explicit (drop-oldest vs reject) and observable, never an exception on the MIDI callback thread.
4. LFO phase must be identical for the same `FakeTimeProvider` timeline regardless of how many frames were rendered (no accumulation drift from frame times).
5. A bank switch mid-frame sequence must apply entirely or not at all — no half-applied graph.

---

### Task 1: TransportClock (Internal + Tap)

**Files:** create `src/OpenVJ.Control/TransportClock.cs`, `TransportState.cs`, `BeatState.cs`; test `tests/OpenVJ.Tests/Control/TransportClockTests.cs`.

**Interfaces:**

```csharp
namespace OpenVJ.Control;

public enum TransportSource { Internal, Tap }

public readonly record struct BeatState(long Bar, int BeatInBar, double BeatPhase, double Bpm, double SecondsPerBeat);

public readonly record struct BeatEvent(long Bar, int BeatInBar, double Timestamp);

public interface ITransportClock
{
    TransportSource Source { get; }
    double Bpm { get; }
    BeatState CurrentBeat { get; }
    event Action<BeatEvent>? BeatTriggered;
    void Tap();                       // [Command] tap-tempo: integral average of the last 4-8 taps
    void SetBpm(double bpm);          // [Command] 30..300, clamps instead of throwing
    void Start();                     // [Command] anchors the phase at "now"
}

public sealed class TransportClock : ITransportClock, IDisposable
{
    public TransportClock(TimeProvider time, double bpm = 120.0, int beatsPerBar = 4);
}
```

**Rules:** `CurrentBeat` derives from `time.GetTimestamp()` minus the anchor — never accumulates per call, so the same timestamp always yields the same phase. `Tap()` keeps the last 8 intervals and averages them; the first tap only anchors. `BeatTriggered` fires for every whole beat crossed between two `CurrentBeat` reads (a long frame must emit all missed beats, not one). No timer thread: the shell polls `CurrentBeat` at the frame boundary.

**Tests:** square-wave determinism (advance FakeTimeProvider by 0/1/2.5 beats); missed-beat emission across a 3-beat jump; tap with 500 ms intervals converges to 120 BPM ±0.5; a single tap is a no-op; jittered taps (480/520 ms) stay within 5 BPM of 120 after 8 taps; `SetBpm(0)` clamps to 30.

---

### Task 2: Frame command queue and router

**Files:** create `src/OpenVJ.Control/Commands/*.cs` (`FrameCommand`, `CommandKind`, `CommandQueue`, `SceneCommandRouter`), `ISceneEdit.cs`; test `tests/OpenVJ.Tests/Control/CommandQueueTests.cs`, `SceneCommandRouterTests.cs`.

**Interfaces:**

```csharp
public enum CommandKind { SetParam, SetBypass, SelectBank, SetCrossfader, TapTempo, SetAutopilot, MidiBinding }

/// <summary>Fixed-size command: strings are interned ids, never freshly built per event.</summary>
public readonly record struct FrameCommand(CommandKind Kind, int Slot, int ParamIndex, float Value, float Value2);

public sealed class CommandQueue
{
    public CommandQueue(int capacity = 1024);
    public bool TryEnqueue(in FrameCommand command);        // [Command] lock-free producer (MIDI/UI thread)
    public int Drain(Span<FrameCommand> destination);       // [Command] consumer (render thread, frame boundary)
    public long DroppedTotal { get; }                       // [Query] observable drop policy
}
```

**Rules:** SPSC ring with a single `Interlocked` head/tail, no lock; producer never blocks and never throws — full means `TryEnqueue` returns false and `DroppedTotal` grows. `SetParam` addresses `(node slot, param index)` computed by the shell once per bank load, so the frame path does no dictionary lookups. `SceneCommandRouter` applies a drained batch to a `SceneEditState` (param overrides + bypass flags) in order, then hands the resulting state to the scheduler once per frame.

**Tests:** 500 enqueues drain in order; full-queue drop is counted and never throws; a producer thread + consumer thread run 10k commands with zero loss under capacity; `SetParam` twice on the same slot keeps the last value; router applies bypass before params in one batch.

---

### Task 3: Modulation matrix (LFO + route), deterministic

**Files:** create `src/OpenVJ.Control/Modulation/Modulator.cs`, `Lfo.cs`, `ModulationMatrix.cs`, `ModulationTarget.cs`; modify `src/OpenVJ.Core/Scene/ParamLayout.cs` only if a hook is needed; test `tests/OpenVJ.Tests/Control/ModulationTests.cs`.

**Interfaces:**

```csharp
public enum LfoShape { Sine, Triangle, Saw, Square, NoiseHold }

public sealed record Modulator(string TargetAddress, LfoShape Shape, double RateHz, float Depth, bool TempoSynced);

public sealed class ModulationMatrix
{
    public void SetModulators(IReadOnlyList<Modulator> modulators);   // [Command] between frames
    /// <summary>[Query] Adds every modulator for this node to the resolved values, in place.</summary>
    public void Apply(int nodeSlot, ReadOnlySpan<int> paramIndexes, in BeatState beat, Span<ParamValue> values);
}
```

**Rules:** LFO value is a pure function of `(beat phase, rate, shape, cycle index)` — no per-frame state, so a re-render of the same timeline yields identical pixels. `TempoSynced` interprets `RateHz` as cycles per beat. `NoiseHold` reseeds from the cycle index, not from a random generator. Depth scales the declared `[Min, Max]` span, then clamps.

**Tests:** sine at 0/quarter/half beat gives 0/1/0 ±1e-6; two different frame cadences over the same FakeTimeProvider timeline produce identical values; square flips exactly on the cycle edge; noise-hold is stable across two calls with the same cycle index; depth 0 leaves the base value untouched; clamping at both ends.

---

### Task 4: Scene banks, A/B decks, crossfader sleep

**Files:** create `src/OpenVJ.Control/Banks/SceneBank.cs`, `DeckPair.cs`, `BankSwitchMode.cs`; test `tests/OpenVJ.Tests/Control/DeckPairTests.cs`.

**Interfaces:**

```csharp
public enum BankTransition { Cut, Fade, StrobeCut }

public sealed record SceneBank(string Id, string Title, SceneGraph Graph, IReadOnlyList<Modulator> Modulators);

public sealed class DeckPair
{
    public void Load(Deck deck, SceneBank bank);        // [Command] between frames
    public void SetCrossfader(float value);             // [Command] 0 = A only, 1 = B only
    public bool IsSleeping(Deck deck);                  // [Query] crossfader at the extreme
    public float LevelFor(Deck deck);                   // [Query] deck gain, 0 when sleeping
}

public enum Deck { A, B }
```

**Rules:** crossfader exactly 0 or 1 puts the inactive deck to sleep (no passes issued, ring released) — pinned by a scheduler-level test that counts passes. A switch is atomic: `Load` compiles the new graph between frames and swaps the plan in one assignment.

**Tests:** crossfader 0 → deck B issues zero passes and its ring is released; 0.5 → both render; a `Fade` between two banks never presents a half-built plan (the scheduler sees either the old or the new plan, never a mix); loading an invalid bank keeps the previous one.

---

## Definition of done

- `dotnet build OpenVJ.sln` 0 errors; `dotnet test` green (271 + new).
- A live run with `OPENVJ_METRICS_STDOUT=1` drives a scene whose LFO-modulated parameter visibly animates, and a synthetic `IMidiAdapter` (a pump that emits CC every 100 ms) moves a parameter with the frame budget unchanged.
- `.pi/active-task.md` updated with measured numbers.
