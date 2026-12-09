# OpenVJ v0.2 Track 4 Implementation Plan — Descriptions & Live Node Mini-Previews

**Spec:** [`2026-12-08-v02-track4-node-previews-descriptions-design.md`](../specs/2026-12-08-v02-track4-node-previews-descriptions-design.md)
**Branch:** `feat/v02-node-previews`

---

### Step 1 — Contract: `Description` on params and effects (`OpenVJ.Plugin.Contract`)
- **Files:** `EffectParam.cs` (trailing `string? Description = null`), `IEffect.cs` (`string Description => string.Empty`).
- **Verify:** `dotnet build src/OpenVJ.Plugin.Contract --nologo`

### Step 2 — Description table + in-place binder (`OpenVJ.Effects`)
- **Files:**
  - `Catalog/EffectDescriptions.cs` (new): table for all 60 catalog entries, `Apply(IEffect)` with fail-fast on
    unknown effect id, unknown param id, or missing text.
  - `IDescribableEffect.cs` (new, internal seam) implemented by `SkSlEffect`, `GenPlasmaEffect`, `FrameHoldEffect`,
    `MergeEffect`, `PassEffect`.
  - `EffectCatalog.CreateAll` applies the table to every entry.
- **Verify:** `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~EffectCatalogTests" --nologo`

### Step 3 — Control + Output descriptions (`OpenVJ.Core`)
- **Files:** `ControlNodeCatalog.cs` (`ControlNodeDescriptor.Description` + `Description:` on all 56 params and 18
  descriptors), `OutputNodeCatalog.cs` (4 params).
- **Verify:** `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ControlNodeCatalog|FullyQualifiedName~OutputNodeCatalog" --nologo`

### Step 4 — Description surfaces (`OpenVJ.Desktop`)
- **Files:** `EffectItemViewModel.cs`, `NodeDescriptions.cs` (new resolver), `NodeViewModel.cs`,
  `NodeCanvasViewModel.cs`, `NodeParamsViewModel.cs` (`ParamViewModel.Description`), `EffectBrowser.axaml`,
  `NodeCard.axaml`, `NodeParamsPopup.axaml`.
- **Verify:** `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~Ui" --nologo`

### Step 5 — Description coverage tests
- **Files:** `tests/OpenVJ.Tests.Windows/Effects/EffectDescriptionTests.cs` (new),
  `tests/OpenVJ.Tests/Scene/NodeDescriptionCoverageTests.cs` (new), UI assertions in existing VM tests.
- **Verify:** `dotnet test tests/OpenVJ.Tests --nologo && dotnet test tests/OpenVJ.Tests.Windows --nologo`

### Step 6 — Engine surface for previews (`OpenVJ.Core`, `OpenVJ.Control`, `OpenVJ.Desktop`)
- **Files:** `GraphScheduler.cs` (`OutputStepCount`, `TryGetStepOutput`), `DeckPair.cs`
  (`NodeStepCount`, `TryGetNodeOutput`), `SceneRenderer.cs` (edit-deck passthrough).
- **Verify:** `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~GraphScheduler|FullyQualifiedName~DeckPair" --nologo`

### Step 7 — Thumbnail readback (`OpenVJ.Platform.Contract`, `OpenVJ.Platform.Win`)
- **Files:** `IEngineRenderBackend.cs` (`TryCaptureRgba` with a `false` default), `SkiaRenderBackend.cs`
  (preview surface + pinned scratch + `PreviewFit` geometry), tests for `PreviewFit`.
- **Verify:** `dotnet build src/OpenVJ.Platform.Win --nologo && dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~Preview" --nologo`

### Step 8 — Store, pump, canvas previews (`OpenVJ.Desktop`)
- **Files:** `Rendering/NodePreviewStore.cs` (new), `Rendering/NodePreviewPump.cs` (new), `Rendering/RenderLoop.cs`
  (pump call + `Previews`), `Rendering/ViewportSession.cs` (`NodePreviews`), `Ui/NodeViewModel.cs`
  (`CanPreview`, `Preview`, `UpdatePreview`), `Ui/NodeCanvasViewModel.cs` (`PreviewRequests`,
  `RefreshPreviews`), `Ui/NodeCard.axaml` (thumbnail), `MainWindow.axaml.cs` (request forwarding + timer).
- **Verify:** `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~Preview|FullyQualifiedName~NodeCanvasViewModel" --nologo`

### Step 9 — Full verification & release gate
- **Verify:**
  `dotnet test tests/OpenVJ.Tests --nologo && dotnet test tests/OpenVJ.Tests.Windows --nologo && dotnet build OpenVJ.sln -c Release --nologo`

---

## Results

All nine steps landed on `feat/v02-node-previews`.

**Step 1 — Contract.** `EffectParam.Description` (trailing, optional) and `IEffect.Description` (default
`string.Empty`). Metadata only: never reaches `ParamLayout`, the uniform block, `scene/3` or the scheduler.

**Step 2 — Effect catalog.** `Catalog/EffectDescriptions.cs` carries Russian text for all 60 entries and every
user-facing parameter; `Apply` is fail-fast on a missing effect entry, a declared parameter without text, an empty
string, a duplicate key and a table key that names no declared parameter. `IDescribableEffect` +
`EffectDescriptionWriter` mutate declarations **in place**, so `SkSlEffect` casts in tests and callers keep working.
`EffectCatalog.CreateAll` applies the table to every entry, so drift fails at startup.

**Step 3 — Control + Output.** `ControlNodeDescriptor.Description` plus text on all 18 descriptors and all 56
parameters (the six remaining nodes — `ctrl.math`, `ctrl.mix`, `ctrl.smooth`, `ctrl.gate`, `ctrl.switch`,
`ctrl.combine` — were finished in this pass), and the four `OutputNodeCatalog` params. Text was written against the
evaluator, not guessed: `ctrl.mix` Select picks the input with the largest `|weight|`, `ctrl.combine` steps encode
operation/value/second-bound in the colour param with alpha as the enable flag.

**Step 4 — UI surfaces.** `NodeDescriptions` resolves Source (camera vs `src.file:`), Output and Reroute; effects
and control nodes read their own catalog text. Tooltips only: palette row (`ToolTip`), card body (`ToolTip` = title +
description), inspector header line, and one tooltip per parameter row and slider. No card grows, no layout moves.

**Step 5 — Coverage tests.** `EffectDescriptionTests` (Windows, 6), `NodeDescriptionCoverageTests` (Core, 5) and
`NodeDescriptionUiTests` (UI wiring, 6).

**Step 6 — Engine surface.** `GraphScheduler.OutputStepCount` / `TryGetStepOutput`, `DeckPair.NodeStepCount` /
`TryGetNodeOutput` (sleeping deck reports 0), `SceneRenderer` passthrough for the edit deck.

**Step 7 — Readback.** `IEngineRenderBackend.TryCaptureRgba` with a `false` default (every existing fake keeps
compiling); `SkiaRenderBackend` implements it with its own cached offscreen surface and pinned scratch, separate
from the square mask capture. `PreviewFit` is a pure aspect-fit + centre helper.

**Step 8 — Store, pump, canvas.** `NodePreviewStore` (seqlock, one volatile layout swap, zero alloc in steady
state), `NodePreviewPump` (round-robin over the edit deck, ≤ 2 captures per frame), `RenderLoop.Previews` and the
in-frame pump call, `ViewportSession.NodePreviews`, `NodeViewModel.CanPreview` / `Preview` / `UpdatePreview`,
`NodeCanvasViewModel.PreviewRequests` / `PreviewRequestsChanged` / `RefreshPreviews`, the `NodeCard` thumbnail band
and a ~15 Hz `DispatcherTimer` in `MainWindow`.

**Geometry note.** The preview band makes a video card 77 px taller, so the canvas row pitch is now
`NodeHeight + PreviewBandHeight + RowGap` (`RowPitch`), exposed pins shift by the band, and the canvas extent grows
from the cards actually built. `NodeCanvasViewModelTests.ReferenceScene_LaysSourcesOnTheTopRowAndEachRankBelow`
was updated to the new pitch — every other Track 1 geometry test passes unchanged, because cable and pin geometry
reads `Width`/`Height` from the view model.

**Step 9 — Gate.**

- `dotnet test tests/OpenVJ.Tests` — 580/580 passed.
- `dotnet test tests/OpenVJ.Tests.Windows` — 663/663 passed.
- `dotnet build OpenVJ.sln -c Release` — 0 errors, 15 pre-existing warnings (PInvoke004 / CA1416 / AVLN5001 /
  AVLN3001 / xUnit2013).
