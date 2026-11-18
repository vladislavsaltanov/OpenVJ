# Handoff — OpenVJ Phase 1, next slice (fresh chat)

Self-contained briefing. Read the referenced files before touching anything; this document carries
the context that is NOT in the code.

---

## Task

Continue OpenVJ Phase 1 (`docs/spec-v2.2.md` §17, row «1. MVP») on branch **`feat/phase1-mvp`**.
The owner asked, in this order of intent:

1. **Control path** — `TransportClock` (Internal + Tap), LFO parameter modulation, scene banks and
   A/B decks with a crossfader (spec §12.4, §7.3, §12.3).
2. **Video import and export** — so effects can actually be seen working: import a video file as a
   source node, and export/render the result to a file. Today the only source is a synthetic NV12
   pattern and nothing can be written out.
3. **A real canvas** — drag-and-drop effects from the palette, build chains, reorder, zoom in/out:
   a working node canvas, not the current rank-layout picture (spec §7.1, §11.1).

Do them in that order unless the owner says otherwise; each is its own slice with its own gates.

## Repo state

- Repo: `E:/OtherProjects/OpenVJ`, branch **`feat/phase1-mvp`**, 11 commits, **not pushed**
  (`origin/feat/phase1-mvp` is behind; push only if asked). `main` holds Phase 0 (`9ecd04b`).
- Gates right now: `dotnet build OpenVJ.sln` = **0 errors**; `dotnet test` = **319/319 passing**.
- Task tracker: `.pi/active-task.md`. Plans: `docs/superpowers/plans/2026-11-18-phase1-slice1-engine-core.md`
  (done, with an «Amendments after the first audits» section) and `...-slice2-control-path.md`
  (written, not implemented — see «The next slice» below).
- A commit hook rejects subjects longer than **72 characters** — keep them short.

## What exists and works

| Area | Files | State |
|---|---|---|
| Scene DAG | `src/OpenVJ.Core/Scene/*.cs` — `SceneGraph` (validation, cycle detection with the path), `SceneCompiler` (graph → immutable `ExecutionPlan`, slot lifetime), `GraphScheduler` (frame execution, bypass, merge, degrade), `ParamLayout` (defaults/clamp/auto-driven) | done, 53 tests |
| Contracts | `src/OpenVJ.Plugin.Contract/*` — `IEffect`, `IEffectInstance.SetParams`, `IRenderContext` (`DrawPass`, `DrawPass2`, `Blit`, `Clear`, `Merge`, `GetHistoryFrame`, `RentTempTexture`), `ParamValue`, `EffectParam.AutoDriven` | done, ABI NOT final |
| Catalog | `src/OpenVJ.Effects/` — `SkSlEffect` (generic declaration → passes + uniform blob), `EffectCatalog.CreateAll(host)` = **26 effects** (7 glitch, 5 stylize, 5 generators, 5 feedback, 3 mask/key, `core.merge`) | done, 88 tests |
| Presets | `src/OpenVJ.Core/Presets/` — `scene/2` JSON, deterministic key order, atomic save, optional `"pos": [x, y]` per node | done, 15 tests |
| GPU backend | `src/OpenVJ.Desktop/Rendering/SkiaRenderBackend.cs` — O(1) slot table, temp pool, cached uniforms/children, image-backed slots, 16-frame history ring, mask child, merge, `Clear` | done |
| Frame loop | `RenderLoop.cs` + `SceneRenderer.cs` — capture → scene DAG → mask → present; plasma is the fallback when the graph has no output | done |
| UI shell | `src/OpenVJ.Desktop/Ui/` — `Shell.axaml` (+ VMs): palette with search/favourites/add, popover from declared params, DAG canvas, status row | done, laid out to the mockup |
| Command queue | `src/OpenVJ.Control/Commands/CommandQueue.cs` — lock-free SPSC ring, `TryEnqueue`/`Drain`, `DroppedTotal` counts refused attempts | done, drained by the loop |
| Capture rig | `src/OpenVJ.Platform.Win/Capture/` — MF camera + synthetic NV12, 11on12 bridge, video-processor conversion | works after the fix below |

Live numbers (RTX 3060 Ti, synthetic 720p, reference DAG of 7 nodes): **115–136 fps, 8.5–9.5 ms avg,
1650–1888 B/frame** (budget 2048), DML mask at 1481 Hz.

## Facts that cost hours — do not re-derive

1. **The viewport was black through all of Phase 0** and nobody saw it: metrics (fps, allocations,
   HUD) were green, no pixel was ever read. Root cause: the D3D11 video processor never had
   `VideoProcessorSetOutputTargetRect` / `SetStreamDestRect` / `SetStreamOutputRate` set, so
   `VideoProcessorBlt` returned **S_OK and wrote nothing**. Fixed in `D3D11On12Bridge.ConvertToRgba`
   (commit `65eb699`). **Any visual claim needs a pixel probe, not an fps number.**
2. **Probe harness (env-gated, kept in the tree)**: `OPENVJ_PROBE=1` prints mean RGBA of the capture
   and of the composite every 30 frames (`RenderLoop.ProbeOnce` + `SkiaRenderBackend.DebugCaptureRgba`);
   `OPENVJ_PROBE_ROUTING=1` prints `[gpu] nv12-luma / blt-target / wrapped-rgba` means with HRESULTs
   (`D3D11On12Bridge`). One run splits a black-viewport report into upload / blt / 11on12-copy /
   Skia-wrap.
3. **Skia runtime-effect uniforms pack TIGHT**, not std140: a `float2` after a float sits at offset 12,
   a `float3` after a float at offset 4. Any padding shifts every later field and feeds the shader
   garbage. Pinned by `Layout_AlignsVec3AndColorPerStd140`.
4. **`SKSurface.Snapshot()` + `SKShader.CreateImage()` per pass cost ~450 B each.** Slots now cache one
   `SKImage` (`SlotImage`) and one `SKShader` (`SlotShader`), invalidated by a single `MarkWritten`
   seam. That took 2.1 KB/frame down to 1.7 KB. Anything that writes a slot must go through that seam.
5. **Full-frame passes must draw with `SKBlendMode.Src`, not `SrcOver`**: pool slots are recycled and
   still hold the previous frame, so a `SrcOver` pass with alpha < 1 ghosts it into this one.
6. **`IRenderContext.Clear` exists** because a rented slot holds stale pixels: a bypassed node with an
   unbound input, a merge with no bound port and a node without a producer all clear their output.
7. **Disabled source vs missing source are different**: disabled clears (no frozen frame), missing keeps
   the last texture (camera unplugged, degrade-never-fail).
8. **Avalonia**: the `Canvas` panel keeps a realised container after `ItemsControl` items are cleared —
   replace the `ObservableCollection` instance (raise `PropertyChanged`) instead of mutating it, or a
   stale card stays on screen. The default `CheckBox`/`ToggleButton` paints the accent colour in
   `:checked` and **ignores** a `Background` override; the bypass square is a hand-drawn `Border`.
   Icon fonts: use `Segoe MDL2 Assets` (`&#xE713;` gear) — `&#x2699;` falls back to a circle.
9. **XAML compiled bindings** need `x:DataType` on the `UserControl` root, on every `DataTemplate`, and
   on a `Style` whose setter binds (`<Style Selector="..." x:DataType="ui:SomeVm">`).
10. **The `OpenVJ.Control` namespace collides with `Avalonia.Controls.Control`** — qualify the base
    class (`Avalonia.Controls.Control`) in Desktop files that use both.
11. **The lens LSP diagnostics are frequently stale in this repo** (it has claimed missing members
    hours after they compiled). Trust `dotnet build` / `dotnet test`; if a diagnostic looks wrong, do a
    `-t:Rebuild` and re-check before "fixing" anything.
12. ORT: `Microsoft.ML.OnnxRuntime.DirectML 1.24.4` **alone** (mixing with the plain package silently
    drops DML). Camera path on this box never negotiates NV12 → the session degrades to the synthetic
    source by design.

## How to run and verify

```cmd
taskkill //F //IM OpenVJ.Desktop.exe
dotnet build OpenVJ.sln -v q --nologo
dotnet test --nologo -v q
set OPENVJ_METRICS_STDOUT=1&& dotnet run --project src/OpenVJ.Desktop --no-build
```

- `OPENVJ_METRICS_STDOUT=1` echoes the HUD line; `OPENVJ_STRESS=1` arms the 10-pass stress chain
  (F9 toggles); `OPENVJ_PROBE=1` / `OPENVJ_PROBE_ROUTING=1` are the pixel probes above.
- The window takes focus only when nothing full-screen is running; the owner often plays a game, so
  capture it with `PrintWindow` instead of a foreground screen grab.
- `dotnet run` may fail with MSB3021/MSB3027/CS2012 if the app is still running: kill it first.

## The next slice — control path (plan already written)

`docs/superpowers/plans/2026-11-18-phase1-slice2-control-path.md` has the task breakdown, the exact
interfaces and the test lists for: `TransportClock` (Internal + Tap, `TimeProvider`, no timer thread,
missed beats emitted), `CommandQueue` (already done — use it), `ModulationMatrix` (LFO 5 shapes,
tempo-synced, pure function of beat phase), and `DeckPair` (A/B, crossfader, inactive deck sleeps and
releases its ring).

Integration points that do not exist yet and are the real work:

- `GraphScheduler` resolves params once per frame via `ParamLayout.Resolve`; the modulation matrix must
  write into that same `ParamValue[]` after the resolve, per node, addressed by `{instanceId}/{paramId}`.
  The node slot index is already carried by `PlanStep.NodeIndex`.
- The UI already enqueues `FrameCommand`s through `CommandQueue`; the loop drains it, but **only
  `SetBypass`/`SetParam` are wired**. `SelectBank`/`SetCrossfader`/`TapTempo` are declared and unused.
- Bank switching must rebuild the plan between frames (`GraphScheduler.Apply`) and never present a
  half-built graph. `DeckPair` needs two schedulers and a crossfader composite pass.

## Then: video import/export

Nothing here exists yet — this is the slice that makes the app *show* its effects.

- **Import**: a `gen.video_loop`-style source node backed by a real decoder. Platform path: Media
  Foundation `IMFSourceReader` on the same shared D3D11 device (`IMFDXGIDeviceManager`, sample textures
  already exist in `MfCameraSource`), feeding the existing 11on12 bridge so frames stay on the GPU.
  Decoder output is typically NV12 → reuse `ConvertToRgba` (the video-processor path is now proven).
  The source node's `effectId` becomes the file path (e.g. `src.file:{path}`) and `SceneRenderer`
  publishes it like `src.camera.1`.
- **Export**: Media Foundation `SinkWriter` (H.264) writing the presented frame, plus an offline
  render mode that steps the graph with fixed timesteps instead of vsync. Spec §15.2 budgets and the
  §12.4 note on `offlineAutomation.tempoTrack` apply.
- Pin both with headless tests where possible (frame count, timestamps, container durations) and one
  live run checked with **pixels**, not fps.

## Then: a real canvas

Today `NodeCanvasViewModel.Load` lays cards out by topological rank and draws edges in `EdgeLayer`;
`SceneNode.Position` exists and a preset can pin it, but **there is no drag gesture**.

- Add hit-testing + drag on `NodeCard` (pointer capture), writing the position back into the scene and
  the preset (the model and the `"pos"` field are already there).
- Dropping a palette effect onto a cable should split that cable and insert the node
  (`SceneEdit` already has `InsertBeforeOutput`; it needs `InsertOnEdge`/`Remove`/`Replace`).
- Chain building and reorder need edge editing: connect port→port by dragging from the card's output
  dot to another card's input dot, with the same DAG validation the compiler already enforces.
- Zoom/pan: a `ScaleTransform` on the canvas grid plus wheel/keyboard input; keep the edge geometry in
  scene coordinates and let the transform scale it (do not recompute per frame).

## Constraints that stay in force

- Never commit to `main` directly; commit subjects ≤ 72 characters.
- `OpenVJ.Core`, `OpenVJ.Plugin.Contract`, `OpenVJ.Effects`, `OpenVJ.Control` stay free of Avalonia,
  SkiaSharp and platform types (the architecture test enforces it — add new projects to its list).
- No CPU pixel copies on the frame path. Readbacks are the sanctioned exception: the 256×256 mask feed
  and the env-gated probes.
- All timing through `System.TimeProvider` so tests can use `FakeTimeProvider`.
- Degrade, never fail: a missing source, model, device or file keeps the frame flowing.
- English code and comments, signal-only (contract, invariant, non-obvious why — never narration).
- `docs/spec-v2.2.md` wins over any document, including this one.
