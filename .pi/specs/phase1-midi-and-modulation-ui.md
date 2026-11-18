# Phase 1 / Slice A3 — MIDI input and the modulation editor

Continues `.pi/specs/phase1-modulation-v2.md`. Owner's ask, item by item: «midi-триггер» and the per-parameter
UI for every source (range, strength, activation threshold, remap).

## MIDI in (WinMM first, the model is transport-neutral)

Spec §12.5: Windows MIDI Services is the Win11 path, WinMM (`midiInOpen`) is the documented Win10 fallback and
carries Note/CC/PC byte-identically. The contract is the same either way, so the first adapter is WinMM and a
MIDI 2.0/UMP adapter can land behind it without touching anything below.

```csharp
// src/OpenVJ.Core/Midi/IMidiIn.cs — platform-neutral, so Platform.Win implements and Control consumes.
public enum MidiKind : byte { NoteOn, NoteOff, ControlChange, ProgramChange, PitchBend, ChannelPressure }
public readonly record struct MidiMessage(long TimestampNs, MidiKind Kind, int Channel, int Number, int Value)
{
    public float Normalized => Value / 127f;   // [Query] the 0..1 view every route wants
}
public interface IMidiIn : IDisposable
{
    /// [Query] Non-blocking drain from a preallocated ring (spec §12.6: no allocation on the callback thread).
    int DrainMessages(Span<MidiMessage> destination);
}
```

- `src/OpenVJ.Platform.Win/Midi/WinMmMidiSource.cs` — device pick (first port, or by substring), `midiInOpen`
  with a **function callback** kept alive by a static root, callback writes into a `MidiMessage` ring
  (producer-only, `Interlocked` head) and returns immediately; `DrainMessages` is the consumer end. Own MTA
  thread reasons: WinMM calls back on its own thread; nothing here touches the UI or the graph.
- `src/OpenVJ.Control/Midi/MidiModulationInput.cs` — `IModulationInput` over the message stream:
  `float[16 * 128]` latest controller values, `bool[16]` note gates, `float[16]` velocity pulses that decay with
  `VelocityDecayMs`, all preallocated. `void Apply(ReadOnlySpan<MidiMessage> batch, double deltaSeconds)`.
  `TryGetBands` returns false (no audio here); `TryGetController`/`TryGetTrigger` answer from the arrays.
- `src/OpenVJ.Desktop/Rendering/CompositeModulationInput.cs` — `IModulationInput` that delegates bands to the
  audio analyzer and controller/trigger reads to the MIDI view. One object handed to `ModulationMatrix.Input`.
- `RenderLoop` gains an optional `IMidiIn? midi` and a `MidiModulationInput`; per frame, at the boundary:
  drain into a reused `MidiMessage[64]` stack buffer, `Apply`, then the matrix reads it. Degrade: no port, no
  device, or a failed open just means the MIDI sources stay silent.

## Modulation editor (per parameter, and a shared-source list)

Right panel, `⚙` popover, under each editable parameter: a row of source chips.

- **No source** (default): just the slider, exactly as today.
- **One source on this parameter**: chip shows the source ("Sin · такт 1/4", "Random · smooth", "Audio · низ",
  "MIDI · CC74"), with a compact editor: source kind, its two or three parameters, `Range` (two handles or
  lo/hi fields), `Strength` (depth), `Threshold` (audio/MIDI activation — shown only for those kinds),
  `Remap` (curve picker: линейная / exp / log / square / s-curve), bipolar toggle, one-shot toggle.
- **Reuse a shared source**: the picker lists existing sources first ("Sin 1", "Random 1", "Audio низ") next to
  "новый источник". Picking an existing one adds a *route* — the fan-out the owner asked for: one LFO, several
  parameters, each with its own range/strength/curve.
- **Fan-out visibility**: a parameter driven by a shared source shows a small count badge ("×3"), and the
  popover lists the other targets so the user sees what else moves.

Wire shape (VM level, no engine types in XAML):
`ModulationEditorViewModel` (per node) holds `IReadOnlyList<SourceOptionViewModel>` (shared sources + "новый") and
`IReadOnlyList<ParamModulationViewModel>` (one per declared param: selected source, range lo/hi, depth,
threshold, curve index, bipolar, oneShot). Every edit raises `RoutesChanged(IReadOnlyList<ModSource>,
IReadOnlyList<ModRoute>)`, which the shell forwards to `ViewportSession.SetSources(...)` — one immutable swap
applied at the frame boundary, exactly like `SetModulators` today (that call is renamed and takes both lists).

Source editing happens **once per source**, not per route: the same popover shows a "Источники" section listing
every shared source of the edited deck with its own controls (rate, mode, band, controller, attack/release) and
a delete button that also removes its routes.

## Gates

- MIDI: a `FakeMidiIn` (test double) drives a `NoteGate` route and a `CC` route; no port = silent, no throw.
- Live: with a controller attached, a knob moves a parameter (`OPENVJ_METRICS_STDOUT` run + a probe on the pixel
  mean); with none attached the app behaves exactly as today.
- Editor: fan-out from one source to three parameters of two nodes visible in one popover, each with its own
  range/curve; a range of 0.25..0.75 halves the swing (asserted headlessly).
