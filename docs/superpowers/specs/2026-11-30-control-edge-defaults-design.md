# P0-5 — ControlEdge defaults design

## Intent

Make omitted `ControlEdge` fields match their documented target semantics and stop partial presets from silently halving or inverting signal-port cables.

## Chosen defaults

- Signal input port: `Amount = 1`, `Bipolar = false` — unity pass-through.
- Node parameter: `Amount = 0.5`, `Bipolar = true` — existing UI modulation depth/signed behavior.
- Explicit JSON values always win, including when only one of the two fields is present.

## Goals

- Add `ControlEdge.ForPort` and `ControlEdge.ForParam` factories.
- Make the record's direct-construction defaults safe unity/unipolar.
- Use the factories in UI cable creation.
- Make preset deserialization choose defaults from the target node/port, not one global constant.
- Preserve full JSON round trips and legacy migration behavior.

## Non-goals

- Preset schema/version change.
- Control-cable validation or UI highlighting (separate P1 item).
- Changing explicit legacy values.

## Approaches considered

1. **Target-aware factories (chosen).** Small core API, exact semantics, partial JSON fixed without schema migration.
2. **One global default change.** Smaller diff, but parameter targets would lose their intended `0.5/true` UI behavior.
3. **Always require fields.** Rejects partial presets and breaks compatibility.

## Design

- `ControlEdge` primary defaults become `Amount = 1`, `Bipolar = false`.
- `ForPort(...)` creates a unity/unipolar edge; `ForParam(...)` creates a `0.5/true` edge.
- `NodeCanvasViewModel` uses the matching factory for signal ports and parameter targets.
- `ScenePresetSerializer.ReadControlEdges` receives the parsed nodes, resolves `ControlNodeCatalog.FindInput(toTarget)` on the target, chooses the factory, then applies explicit optional fields over it.
- Tests cover direct/factory defaults, partial signal JSON, partial parameter JSON, explicit-value preservation, and UI-created cables.
