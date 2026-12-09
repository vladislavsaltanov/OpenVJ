# OpenVJ v0.2 Track 4 — Node Descriptions & Live Node Mini-Previews

**Date:** 2026-12-08
**Branch:** `feat/v02-node-previews` (stacked on `feat/v02-gradients-procedural`)
**Scope:** every node the user can put on the canvas explains itself (node / effect / parameter), and every video
node shows a live 128x72 thumbnail of its own output.
**Out of scope:** macOS (owner parked it), Sub Graph foundation (separate design, next), plugin ABI freeze,
new effects.

---

## 1. Why

Track 1 made 15–30 node graphs legible (cables, reroutes, pins). Two gaps remain for a user who did not write the
catalog:

1. **Nothing says what a node does.** The palette shows `RGB Shift`, the inspector shows `Amount / Angle /
   Split Mode` — no sentence anywhere. A new user cannot tell `Refine` from `Feather` or `Lacunarity` from `Gain`.
2. **Nothing shows what a node produces.** A 12-node chain is a black box: the only picture is the viewport, so a
   broken middle node is found by toggling bypass one node at a time.

Both are pure product surface: no engine semantics change, no new shader, no preset migration.

---

## 2. Part A — Descriptions

### 2.1 Contract (`OpenVJ.Plugin.Contract`)

```csharp
public sealed record EffectParam(..., IReadOnlyList<string>? EnumLabels = null, string? Description = null);

public interface IEffect
{
    ...
    string Description => string.Empty;   // default keeps third-party declarations source-compatible
}
```

`Description` is metadata only: it never enters `ParamLayout`, the uniform block, `scene/3` JSON or the
scheduler. A plugin declares its own text; the built-in catalog ships a table (below).

### 2.2 Built-in effect catalog (`OpenVJ.Effects`)

The 60 declarations stay untouched (shader + params in one place, as today). Descriptions live in one reviewable
table, `Catalog/EffectDescriptions.cs`:

```csharp
EffectDescriptions.Apply(IEffect effect)   // throws on unknown effect id / unknown param id / missing text
```

* `Apply` mutates the declaration **in place** through an internal `IDescribableEffect` seam implemented by
  `SkSlEffect`, `GenPlasmaEffect`, `FrameHoldEffect`, `MergeEffect`, `PassEffect`. In place, not a decorator:
  tests and callers cast catalog entries to `SkSlEffect` (`Passes`, `SkSl`, `WithHistory` checks) and a wrapper
  would silently break them.
* `EffectCatalog.CreateAll` applies the table to every entry, so a missing description is a **startup** failure
  (`InvalidOperationException` naming the effect and parameter), not a silent hole.
* Auto-driven params (`uResolution`, `uTime`, `uPhase`, `uAssetSize`, `uMaskSize`, `uHasInputs`) are never shown in
  the UI, so they are exempt from the coverage gate.
* Text is Russian, matching the owner-facing UI (control nodes, tooltips, HUD). Ids stay English.

### 2.3 Control and Output nodes (`OpenVJ.Core`)

* `ControlNodeDescriptor` gains `Description`; all 18 descriptors and their 56 params carry text inline — the
  catalog is already the single source of truth for control nodes.
* `OutputNodeCatalog.Params` gains descriptions for `resolution / fps / monitor / audio`.
* Node kinds without a catalog entry get their text from a UI-side resolver (`NodeDescriptions`), next to the
  existing `NodeLabels`: `Source` (camera vs `src.file:`), `Output`, `Reroute`.

### 2.4 UI surfaces (`OpenVJ.Desktop`)

| Surface | Binding |
|---|---|
| Palette row | `ToolTip.Tip = {Binding Description}` on the row |
| Node card | `ToolTip.Tip = {Binding ToolTip}` (title + description) on `CardBody` |
| Inspector row | param label + slider tooltip = param description |
| Inspector header | node description line under the title |

Tooltips only: no layout change, no card growth, nothing that could disturb the Track 1 geometry tests.

---

## 3. Part B — Live node mini-previews

### 3.1 Invariants this must not break

* **UI never touches frames (invariant 4).** The UI thread never sees a `GpuTextureRef`. The render thread
  produces a ready-to-blit CPU thumbnail; the UI copies bytes into its own bitmap.
* **Zero-copy frame path (invariant 2).** The thumbnail is a second sanctioned readback next to the 256x256 mask
  feed: a small, budgeted, downscaled copy that never feeds the frame path. Documented in the method, counted in
  `B/frame` like any other allocation.
* **Zero-alloc steady state (spec §15.3).** Buffers are preallocated per preview slot; publish/read use a seqlock
  with no allocation and no lock on either thread.
* **Degrade, never fail (invariant 8).** A backend without thumbnail support, a sleeping deck, a bypassed or
  unwired node, a disposed slot — all mean "no thumbnail", never an exception on the frame path.

### 3.2 Data flow

```
GraphScheduler.Execute ──► _slots[step.OutputSlot]  (render thread, inside BeginFrame/EndFrame)
        │
        │  TryGetStepOutput(step, out instanceId, out texture)
        ▼
DeckPair.TryGetNodeOutput(editDeck, step, …) ──► SceneRenderer ──► RenderLoop pump
        │                                                        (≤ 2 nodes/frame, round-robin)
        ▼
IEngineRenderBackend.TryCaptureRgba(texture, span, 128, 72)     aspect-fit on opaque black
        │
        ▼
NodePreviewStore.Publish(instanceId, rgba)   seqlock slot, version++
        │                                                        (render thread writes)
        ▼
NodePreviewStore.TryRead(instanceId, knownVersion, span)        (UI thread, ~15 Hz timer)
        │
        ▼
NodeViewModel.Preview (WriteableBitmap 128x72, Rgba8888) ──► NodeCard Image
```

### 3.3 Engine surface

* **`GraphScheduler`** (Core, pure): `OutputStepCount` and `TryGetStepOutput(int step, out string instanceId, out
  GpuTextureRef texture)`. Render thread only, after `Execute`, before `EndFrame` — the slot rentals die at
  `EndFrame`. Returns `false` for a step without a live texture (unwired source, cleared slot).
* **`DeckPair`** (Control): `NodeStepCount(Deck)` / `TryGetNodeOutput(Deck, step, …)`; a sleeping deck reports 0.
* **`SceneRenderer`** (Desktop): the same two members for `EditDeck` — the deck the canvas edits.
* **`IEngineRenderBackend.TryCaptureRgba(source, Span<byte> rgba, int width, int height)`**: default interface
  implementation returns `false` so every existing fake/test backend keeps compiling; `SkiaRenderBackend`
  implements it with its own cached offscreen surface and pinned scratch buffer (the mask capture keeps its
  square surface — two caches, no shared state).
  Geometry is a pure static helper (`PreviewFit`, aspect-fit + centre) so the letterbox math is unit-tested
  without a GPU.

### 3.4 Store and pump (`OpenVJ.Desktop/Rendering`)

`NodePreviewStore`:

* `SetRequests(IReadOnlyList<string> instanceIds)` — UI thread, allocates only when the set changes; publishes an
  immutable layout (id → slot index, slot buffers) through one volatile reference swap.
* `Publish(string instanceId, ReadOnlySpan<byte> rgba)` — render thread, writes into the slot buffer between two
  sequence increments, then bumps `Version`. Returns `false` for an id that is not requested.
* `TryRead(string instanceId, long knownVersion, Span<byte> destination, out long version)` — UI thread; copies
  only when `version != knownVersion`, retries while the sequence says a write overlapped the copy. `false` means
  "nothing new" or "not requested".

`NodePreviewPump` (owned by `RenderLoop`): after the scene renders and before `EndFrame`, it walks the requested
ids round-robin and captures at most `MaxCapturesPerFrame` (2) per frame, so a 30-node graph refreshes every node
in ~15 frames (~10 Hz at 144 fps) and one readback never costs more than a fraction of a millisecond. Previews are
captured for the **edit deck** only — the deck the canvas shows.

### 3.5 UI

* `NodeViewModel.CanPreview` is true for `Source / Effect / Merge`; control nodes keep their live signal bar.
* `NodeViewModel.Preview` is a lazily created `WriteableBitmap` (128x72, `Rgba8888`, premul); `UpdatePreview(store)`
  returns `true` only when a newer version was copied in, so a card that is off-screen or unchanged costs nothing.
* `NodeCanvasViewModel.PreviewRequests` (video node ids of the loaded graph) + `PreviewRequestsChanged`; the
  window forwards the list to the session store and runs one `DispatcherTimer` (~15 Hz) that calls
  `Nodes.RefreshPreviews(store)`.
* `NodeCard` shows the thumbnail above the title row for previewable nodes; the card height grows by the preview
  band, and cable/pin geometry reads `Width`/`Height` from the VM, so Track 1 geometry stays correct by
  construction.

### 3.6 Failure modes

| Case | Behaviour |
|---|---|
| Backend without `TryCaptureRgba` | `false` → no thumbnail, card unchanged |
| Node disabled / no producer | scheduler returns an invalid texture → nothing published, thumbnail keeps the last frame (degrade) |
| Deck asleep or not the edit deck | pump skips, `NodeStepCount == 0` |
| Graph reload | canvas republishes requests; store rebuilds slots |
| Readback failure | caught inside the pump, logged once, frame continues |

---

## 4. Tests

* **Core:** `GraphScheduler` exposes each step's output texture after `Execute`; invalid for a source that never
  produced; empty plan reports 0 steps.
* **Desktop:** store publish/read/version gating, torn-read retry, request swap drops stale ids; pump round-robin
  and per-frame budget; `PreviewFit` geometry; `NodeViewModel.CanPreview` / request list from a graph.
* **Windows:** description coverage over the shipped catalog (60 effects, every user param, every control node and
  output param) plus a GPU-gated thumbnail readback check in the existing hardware collection.
* **Gate:** `dotnet test` for both projects and a Release build of the solution.

---

## 5. Risks

* **Readback cost on weak GPUs.** Bounded by `MaxCapturesPerFrame`; a future setting can drop it to 1 or 0.
* **Stale thumbnails after a graph edit.** Requests are republished on `Load`, and a node that stops producing
  keeps its last thumbnail — same "degrade, never fail" rule as a camera unplug.
* **Description drift.** A new effect without text fails at catalog construction, so drift cannot ship silently.
