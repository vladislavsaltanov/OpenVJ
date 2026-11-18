# Phase 1 / Slice A — control path: transport, LFO, banks, decks

Supersedes the engine half of `docs/superpowers/plans/2026-11-18-phase1-slice2-control-path.md` with the
decisions made while tracing the code (that plan predates `CommandQueue` landing and the UI shell).
Spec: §12.3 (banks, A/B decks, sleep), §12.4 (transport), §7.3 (modulation), §12.6 (threading), §6.3
(frame-boundary commands), §11.1-11.4 (drawer, hotkeys).

## Decisions that differ from the old plan

1. `IParamModulator` lives in **Core**, `ModulationMatrix` implements it in **Control**. Core must not
   reference Control (`Core -> Contract` only), and the scheduler needs the hook. `Control -> Core` is
   allowed: it links no Avalonia/SkiaSharp/platform package.
2. Modulation addresses a **declaration index**, not a flattened uniform slot: `ParamLayout.Resolve` fills
   one `ParamValue` per declaration, so `{instanceId}/{paramId}` maps to `ParamLayout.IndexOf(paramId)`.
   The flattened-slot addressing stays where it already is — `FrameCommand` (`SetParam`).
3. LFO phase comes from the transport for tempo-synced modulators and from `FrameContext.TimeSeconds`
   (the render clock) otherwise. One clock read per frame, cached by `FrameIndex`, so every node in one
   frame sees an identical phase and an offline render with fixed timesteps is reproducible.
4. Decks: `DeckPair` (Control) owns two `GraphScheduler`s and composites with the existing
   `IRenderContext.Merge` (port 1 flat, next blended at the crossfader level). A sleeping deck is not
   executed at all — zero passes, zero rentals, no mask, no history read.
5. `BankTransition.Fade/StrobeCut` stay declared but only `Cut` is applied inside one deck; a real fade is
   the A/B path (load bank on the other deck, move the fader). Documented in code, not faked.

## Pinned interfaces

### Core

```csharp
// src/OpenVJ.Core/Scene/IParamModulator.cs
public interface IParamModulator
{
    /// [Query] Applies this frame's modulation for one step in place; never allocates.
    void Modulate(int nodeIndex, ParamLayout layout, Span<ParamValue> values, in FrameContext ctx);
}

// src/OpenVJ.Core/Scene/ParamLayout.cs (additions)
public readonly record struct ParamDescriptor(int Index, string Id, ParamType Type, int SlotBase, int SlotCount,
    float Min, float Max);
public ParamDescriptor Describe(int index);
public int IndexOf(string paramId);              // -1 when the effect declares no such param
public ParamValue ClampTo(int index, ParamValue value);

// src/OpenVJ.Core/Scene/GraphScheduler.cs (addition)
public IParamModulator? Modulator { get; set; }  // called after Resolve, before SetParams
```

### Control (`src/OpenVJ.Control`)

```csharp
namespace OpenVJ.Control.Transport;

public enum TransportSource { Internal, Tap }
public readonly record struct BeatState(long Bar, int BeatInBar, double BeatPhase, double Bpm,
    double SecondsPerBeat, int BeatsPerBar)
{
    public double ContinuousBeats { get; }   // bar * BeatsPerBar + BeatInBar + BeatPhase
}
public readonly record struct BeatEvent(long Bar, int BeatInBar, double TimestampSeconds);

public interface ITransportClock
{
    TransportSource Source { get; }
    double Bpm { get; }
    BeatState CurrentBeat { get; }            // [Query] pure: same timestamp => same phase
    event Action<BeatEvent>? BeatTriggered;
    BeatState Poll();                         // [Command] emits every beat crossed since the last poll
    void Tap();                               // [Command]
    void SetBpm(double bpm);                  // [Command] clamps 30..300, re-anchors phase-preserving
    void Start();                             // [Command]
}

public sealed class TransportClock : ITransportClock, IDisposable
{
    public TransportClock(TimeProvider time, double bpm = 120.0, int beatsPerBar = 4);
}

namespace OpenVJ.Control.Modulation;

public enum LfoShape { Sine, Triangle, Saw, Square, NoiseHold }

/// One LFO route; TargetAddress is "{instanceId}/{paramId}" (spec §7.3). Immutable + JSON-friendly.
public sealed record Modulator(string TargetAddress, LfoShape Shape = LfoShape.Sine, double RateHz = 0.5,
    float Depth = 0.5f, bool TempoSynced = false, int Component = 0);

public sealed class ModulationMatrix : IParamModulator
{
    public ModulationMatrix(ITransportClock clock);
    public void SetModulators(SceneGraph graph, IReadOnlyList<IEffect> catalog,
        IReadOnlyList<Modulator> modulators);       // [Command] between frames, immutable swap
    public IReadOnlyList<Modulator> Source { get; } // [Query] what the preset writer needs back
    public void Modulate(int nodeIndex, ParamLayout layout, Span<ParamValue> values, in FrameContext ctx);
}

namespace OpenVJ.Control.Banks;

public enum Deck { A, B }
public enum BankTransition { Cut, Fade, StrobeCut }

public sealed record SceneBank(string Id, string Title, SceneGraph Graph,
    IReadOnlyList<Modulator> Modulators);

public sealed class DeckPair : IDisposable
{
    public DeckPair(SceneCompiler compiler, ITransportClock clock);
    public Deck EditDeck { get; }
    public void SetEditDeck(Deck deck);                  // [Command] render thread
    public void Load(Deck deck, SceneBank bank);         // [Command] atomic swap, keeps the old bank on failure
    public SceneBank? BankOf(Deck deck);                 // [Query]
    public SceneGraph GraphOf(Deck deck);                // [Query]
    public void SetCrossfader(float value);              // [Command] clamp 0..1
    public float Crossfader { get; }
    public bool IsSleeping(Deck deck);                   // [Query]
    public float LevelFor(Deck deck);                    // [Query]
    public bool ApplyCommand(in FrameCommand command);   // [Command] SetParam/SetBypass -> EditDeck, TapTempo -> clock
    public void FlushEdits();                            // [Command] one rebuild per frame
    public bool RequiresPersonMask { get; }
    public int HistoryFramesRequired { get; }
    /// [Command] Draws both awake decks into `target`; false when neither deck has an output this frame.
    public bool Render(in FrameContext ctx, IRenderContext render, ISourceFrameProvider sources,
        GpuTextureRef target);
}
```

### Command kinds added to `FrameCommand`

`SelectDeck` (`Slot` = 0 A / 1 B), `SelectBank` (`Slot` = bank index). Existing `SetCrossfader`
(`Value`), `TapTempo` become live.

### Desktop seam

`SceneRenderer` keeps its name and public surface (`Graph`, `SetScene`, `ApplyCommand`, `FlushEdits`,
`Render`, `SetSource`) but holds a `DeckPair`; the shell reads the edit deck's graph. New:
`SetBank(Deck, SceneBank)`, `Banks` -> `IReadOnlyList<SceneBank>`, `SetModulators(IReadOnlyList<Modulator>)`,
`Transport` (`ITransportClock`).

## Waves

| Wave | Owner | Files |
|---|---|---|
| 0 | Main | Core seam: `IParamModulator`, `ParamLayout` additions, `GraphScheduler.Modulator`, `FrameCommand` kinds, `Control` csproj refs |
| 1a | coder | `Control/Transport/*`, `Control/Modulation/*`, `Control/Banks/DeckPair.cs`, `SceneBank.cs`, `Control/Commands/SceneCommandRouter.cs`; tests `Control/TransportClockTests`, `ModulationTests`, `DeckPairTests` |
| 1b | coder | `Desktop/Ui/SceneEdit.cs` graph surgery (`InsertOnEdge`, `Remove`, `Connect`, `Disconnect`, `ReplaceNode`) + `Ui/SceneEditTests` — pure, no UI |
| 2 | Main | `SceneRenderer` -> `DeckPair`, `RenderLoop` command/modulator drain, `ViewportSession` wiring |
| 3a | coder | UI: transport drawer VM + XAML, LFO editor in the params popover, hotkeys |
| 3b | coder | Canvas: zoom/pan, node drag, port-to-port cabling, drop-on-cable, delete |

## Gates

- `dotnet build OpenVJ.sln` 0 errors; `dotnet test` green; every new project on the architecture test list.
- Live: `OPENVJ_METRICS_STDOUT=1` run where a tempo-synced LFO visibly moves a parameter (pixel probe or
  param echo), tap tempo lands on a BPM, the crossfader at an extreme drops the other deck's passes.
- No allocation on the frame path: bytes/frame must not regress beyond the current 1.65-1.9 KB envelope.
