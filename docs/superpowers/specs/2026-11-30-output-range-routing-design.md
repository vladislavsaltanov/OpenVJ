#Editable modulation band design

## Intent

The owner wants to keep the `Сила` slider and, in addition, drag the ends of the green band on a
parameter slider. The two representations must stay in sync in both directions: dragging a band end
changes `Amount`/`Offset` (and therefore the `Сила`/`Сдвиг` sliders); changing `Сила`, `Сдвиг`,
window, curve or bipolar flag changes the band. No new output-range field in the preset format.

## Goals

- Band ends are draggable and act as another editor for the same route parameters.
- `Сила` and `Сдвиг` remain visible and move when a band end is dragged.
- Existing presets and evaluator semantics stay untouched.

## Non-goals

- New `ControlEdge` fields, preset migration or evaluator changes.
- Changing what `Диапазон` (source window), `Кривая` and `±` mean.
- Making a band end exact when several routes contribute to the same parameter.

## Constraints

- `ControlEdge` is immutable; the UI edits it through `ControlEdgeRouteViewModel.Update`.
- `ModulationMath` mirrors the evaluator; its `DeltaRange` gives the reachable offset interval of one
  route, `ModulationMath.Band` gives the union in parameter units (clamped to the declaration).
- `ParamSlider` already has geometry helpers (`ValueToX`/`XToValue`) and pointer capture.

## Approaches

- **Explicit output range on the edge** (previous proposal): exact band editing but `Сила` becomes
  redundant and old routes need a compatibility branch in the evaluator. Rejected: the owner wants the
  existing controls to stay linked, not replaced.
- **Two-way inversion in the UI (chosen):** treat `[BandLo, BandHi]` as another view of the selected
  route's `Amount`/`Offset`. Dragging solves for those two values; all other edits flow through the
  existing `Tick()` recomputation. No engine or format change.

## Design

- Math, for one route with declared span `s`, base value `v` and target bounds `lo`/`hi`:
  - unipolar: `Offset = (lo - v) / s`, `Amount = (hi - lo) / s`;
  - bipolar: `Offset = ((lo + hi) / 2 - v) / s`, `Amount = (hi - lo) / s`.
  These are exact inverses of `ModMap.Scale` + `Signed` as long as `Window`/`Curve` reach both ends;
  non-linear curves still reach 0 and 1, so the reachable bounds remain correct.
- `ParamSlider`: hit-test the band end ticks within a small pixel radius; pointer press on a tick
  starts a band-edge drag (instead of moving the parameter value); pointer move reports the new bound
  in parameter units through a new event/command; normal presses keep the current value behaviour.
- `NodeParamsViewModel`: a command applies the solved `Amount`/`Offset` to the route selected in the
  inspector, seeding from its current values when the band is a union of several routes. After every
  route edit, `Tick()` recomputes the band, so `Сила`/`Сдвиг` and the band always move together.
- Multi-route rule (my call): the edge edits the selected route; other routes keep contributing, so the
  displayed union band may remain wider. No hidden rebalancing of other routes.
- Any route edit that pushes the reachable band outside the declaration rewrites `Amount`/`Offset` from
  the clamped bounds (`NormalizeRoute`), so `0` and `1` become real bounds instead of a display-only clip.
- Tests: inversion round-trips (unipolar/bipolar, clamped declaration), slider hit-test vs value press,
  and a view-model test that a band drag updates `Amount`/`Offset` and that changing `Amount` moves the
  band and clamps it into the declaration.

## Decisions made here

- Keep `Сила`/`Сдвиг` visible; no evaluator or preset changes.
- The band is a derived view with an inverse, not a stored field.
- When several routes exist, the inspector's selected route is the one edited.
