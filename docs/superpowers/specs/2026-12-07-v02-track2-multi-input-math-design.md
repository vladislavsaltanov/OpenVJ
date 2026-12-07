# OpenVJ v0.2 Track 2 — Multi-Input Pipeline, Image Math & Channels

**Branch:** `feat/v02-multi-input-math` (branched from `feat/v02-canvas-mod`)  
**Date:** 2026-12-07  
**Goal:** Add pixel-level frame mathematics, masked blending, UV displacement, channel operations, and color key/replace effects powered by declarative 1–4 named video input ports with zero-allocation fallback textures.

---

## 1. Architecture & Design Decisions

### 1.1 Plugin & Render Contract (`OpenVJ.Plugin.Contract`, `OpenVJ.Platform.Contract`)
All additions preserve ABI quarantine (`net10.0`, zero SkiaSharp/Avalonia types) and backward compatibility with existing single-input effects and test doubles:

- **`EffectCategory`:** Add `Math` (`Математика`).
- **`PortFallbackKind`:** Enum `{ Black, White, Gray05, Transparent }`.
  - `Black` = `(0, 0, 0, 1)` premultiplied
  - `White` = `(1, 1, 1, 1)` premultiplied
  - `Gray05` = `(128/255, 128/255, 128/255, 1)` premultiplied (neutral displacement center `0.5`)
  - `Transparent` = `(0, 0, 0, 0)` (matches existing `_emptyTexture` default)
- **`EffectInputPort`:** `public sealed record EffectInputPort(string Id, string Title, PortFallbackKind Fallback = PortFallbackKind.Transparent);`
- **`EffectParam`:** Optional trailing parameter `IReadOnlyList<string>? EnumLabels = null` so effects declare human-readable dropdown labels directly alongside `Min`/`Max` without hardcoding parameter IDs in `OpenVJ.Desktop`.
- **`IEffect`:** Default interface property `IReadOnlyList<EffectInputPort> InputPorts` returning a single shared 1-port array `[new("in", "Вход", PortFallbackKind.Transparent)]`.
- **`IEffectInstance`:** Default interface method:
  ```csharp
  void Process(in FrameContext ctx, IRenderContext render, ReadOnlySpan<GpuTextureRef> inputs, GpuTextureRef dst)
      => Process(in ctx, render, inputs.Length > 0 ? inputs[0] : default, dst);
  ```
- **`IRenderContext` & `IEngineRenderBackend`:** Add `DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources, ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)` with a default fallback to single-input `DrawPass` so existing unit-test mocks stay untouched.

### 1.2 Scene Graph, Compiler & Scheduler (`OpenVJ.Core`)
- **Pure `SceneGraph` Decoupling:** `SceneGraph.Create(nodes, edges, controlEdges)` remains registry-free for synchronous undo snapshots (`SceneHistory`) and JSON preset deserialization (`scene/3`). `SceneGraph.PortCountOf(NodeKind)` returns `MergePortCount` (4) for both `NodeKind.Merge` and `NodeKind.Effect`, and `1` for `NodeKind.Output` and `NodeKind.Reroute`.
- **Exact Port Validation in `SceneCompiler`:** `SceneCompiler.Compile` inspects `Registry.TryGet(node.EffectId, out IEffect? effect)` for each `NodeKind.Effect`:
  - Rejects wired `SceneEdge.ToPort >= effect.InputPorts.Count` (after collapsing video `Reroute` nodes) with `SceneValidationException`.
  - Sizes `PlanStep.InputSteps` cleanly to `Math.Max(1, effect.InputPorts.Count)` and tracks `lastConsumer` for all wired input steps so slot lifetime pooling releases intermediate buffers at the exact last consumer.
- **Zero-Alloc `GraphScheduler.ExecuteEffect`:** Allocates `Span<GpuTextureRef> inputs = stackalloc GpuTextureRef[4]` sized to `Math.Max(1, step.InputSteps.Length)`, resolving `InputTexture(plan, step, port)` per port (`default` if unwired) and dispatching `instance.Process(in ctx, render, inputs, output)`. On bypass/fault, passes port `0` via `BlitOrClear`.

### 1.3 GPU Multi-Input Binding & `SkSlEffect` (`OpenVJ.Platform.Win`, `OpenVJ.Effects`)
- **`SkiaRenderBackend` Fallback Slots:** Allocates `_fallbackBlack`, `_fallbackWhite`, `_fallbackGray05` (`1x1` premul slots cleared once at construction; `Transparent` reuses `_emptyTexture`). Zero per-frame allocations.
- **`DrawPassMulti` & `CompiledSkShader`:** Binds `srcTex0`..`srcTex{N-1}` for `N >= 2` (or `srcTex` for 1-input), picking each port's valid texture slot or preallocated fallback slot with `SKShaderTileMode.Clamp`. Raises `CompiledSkShader.ChildCapacity` default to 4 (growing automatically if mask/history children coexist).
- **`SkSlEffect` Multi-Input Support & `uHasInputs`:**
  - Constructor overload / fluent builder `.WithInputs(params EffectInputPort[] ports)` (supports 1..4 ports; requires `srcTex0..srcTex{N-1}` in pass SkSL when `N >= 2`, preserving `srcTex` check for single-input shaders).
  - Auto-driven `uHasInputs` (`ParamType.Color` / `float4`): `SkSlEffect.Instance.Process(ctx, render, inputs, dst)` updates `(inputs[i].IsValid ? 1f : 0f)` for `i = 0..3` before invoking `render.DrawPassMulti`. This lets `Image Math` reliably distinguish an unwired port `B` (`uHasInputs.y < 0.5` -> use modulatable `Value B`) from a wired black video stream, and guarantees exact zero displacement on `Displace` when `Map` is unwired.
  - CPU golden test harness (`CpuSkiaRenderHarness`) implements identical 1x1 fallback slots and `DrawPassMulti`.

### 1.4 Track 2 Effect Catalog (`OpenVJ.Effects`)
`EffectCatalog.Prewarm` is updated to skip only `"core.merge"` rather than skipping all `EffectCategory.Composite` effects.

9 new effects (total catalog entries: `41 -> 50`):

| Category | Id | Title | Input Ports (Fallbacks) | Key Parameters |
|---|---|---|---|---|
| `Math` | `fx.image_math` | `Image Math` | `A` (`Transparent`), `B` (`Black`) | `mathOp` (Add, Subtract, Multiply, Divide, Min, Max, AbsDiff, Power, Step, Modulo), `valueB` (`Color`, default 0.5/0.5/0.5/1), `clamp01` (`Toggle`), `affectAlpha` (`Toggle`), `uHasInputs` |
| `Math` | `fx.image_remap` | `Image Remap` | `In` (`Transparent`) | `remapOp` (Smoothstep, Step, Remap, Invert, Power, Abs, Frac, Posterize, Sin, Cos), `channel` (RGB, Luma, Alpha), `edge0`, `edge1`, `outMin`, `outMax`, `gamma`, `steps` |
| `Math` | `fx.channel_extract` | `Channel Extract` | `In` (`Transparent`) | `channel` (R, G, B, A, Luma), `invert` (`Toggle`) |
| `Math` | `fx.channel_combine` | `Channel Combine` | `R` (`Black`), `G` (`Black`), `B` (`Black`), `A` (`White`) | `srcR/G/B/A` channel selectors (optional/Luma-by-default -> direct RGB+A combine + optional source channel pick: Auto/R/G/B/A/Luma) |
| `Math` | `fx.channel_swizzle` | `Channel Swizzle` | `In` (`Transparent`) | `outR`, `outG`, `outB`, `outA` (`R`, `G`, `B`, `A`, `0`, `1`), `invertR`, `invertG`, `invertB`, `invertA` |
| `Composite` | `fx.masked_blend` | `Masked Blend` | `A` (`Transparent`), `B` (`Transparent`), `Mask` (`Black`) | `maskChannel` (Luma, R, G, B, A), `invertMask` (`Toggle`), `opacity` (`Float`), `uResolution` |
| `Stylize` | `fx.displace` | `Displace` | `Source` (`Transparent`), `Map` (`Gray05`) | `strengthX`, `strengthY`, `center` (`Float`, default `0.5`), `edgeMode` (`Clamp`, `Repeat`, `Mirror`), `uResolution`, `uHasInputs` |
| `MaskKey` | `fx.color_mask` | `Color Mask` | `In` (`Transparent`) | `keyColor` (`Color`), `range` (`Float`), `fuzziness` (`Float`), `invert` (`Toggle`) |
| `MaskKey` | `fx.replace_color` | `Replace Color` | `In` (`Transparent`) | `fromColor` (`Color`), `toColor` (`Color`), `range` (`Float`), `fuzziness` (`Float`), `preserveLuma` (`Toggle`) |

*Note on SkSL premultiplied alpha:* All targets in OpenVJ use `Rgba8` `SKAlphaType.Premul`. Shaders unpremultiply safely (`unpremul = c.rgb / max(c.a, 1e-4)`) where color matching / math / channel ops operate on color values, and re-premultiply (`rgb * outA`) before returning `half4`.

### 1.5 Desktop UI & Smart Cable Drop (`OpenVJ.Desktop`)
- **`NodeViewModel` & `NodeCard.axaml`:**
  - Introduce `VideoInputPin(int PortIndex, string Title, string ToolTip, double CenterX, double Left, double LabelLeft)`.
  - If `Kind == NodeKind.Effect` and effect has `>= 2` `InputPorts`: render 2–4 pins spaced evenly at `(i + 1) / (N + 1.0) * Width` with crisp 9px port caption (`A`, `B`, `Mask`, `Map`, `R`, `G`, `B`, `A`) and tooltip.
  - `HasSingleInputPort` remains true for `Effect` with `<= 1` port, `Output`, and video/unwired `Reroute`.
- **`NodeCanvasViewModel`:**
  - Resolve port count for `NodeViewModel` via `Find(node.EffectId)?.InputPorts.Count` (for `Effect`), `4` (for `Merge`), `1` otherwise.
  - `NextFreePort(to)` picks the first unconnected slot `[0 .. portCount - 1]` or returns `-1` when all ports are taken (caller drops onto `0` when `-1` if appropriate / respects `ToPort` on direct socket drop).
  - `BuildEdges` computes `toX = to.GetVideoInputCenterX(edge.ToPort)` and sets `Label` on edges targeting multi-port `Effect` nodes to the port's short title (`A`, `B`, `Mask`, `Map`, `R`, `G`, `B`, `A`), while keeping `1..4` on `Merge`.
- **`EffectBrowserViewModel` & `NodeQuickSearchViewModel`:**
  - Add category chip `("Математика", EffectCategory.Math)` in `EffectBrowserViewModel`.
  - Include `EffectCategory.Composite` effects in `NodeQuickSearchViewModel` except `core.merge` (`effect.Id != "core.merge"`), map `EffectCategory.Math => "Математика"`, and add search aliases (`math`, `remap`, `lerp`, `blend`, `displace`, `warp`, `channel`, `swizzle`, `mask`, `color`, `replace`, `математика`, `каналы`, `маска`, `искажение`).
  - Support `EnumLabels` in `NodeParamsViewModel.BuildEnumOptions`.

---

## 2. Verification Plan
- `OpenVJ.Tests` (`net10.0`):
  - Multi-port `SceneGraph`, `SceneCompiler` validation & reroute collapse, `GraphScheduler` multi-input routing & bypass/fault fallback.
  - `EffectBrowserViewModelTests`, `NodeQuickSearchViewModelTests` (new `Math` tab, 50 catalog effects, `core.merge` still excluded from quick-search effect list while `fx.masked_blend` is included).
  - `NodeCanvasViewModelTests` (`NextFreePort`, explicit port drop, multi-port edge geometry/labels, `VideoInputPins`).
  - `ParamViewModelTests` (`EnumLabels`).
  - `ArchitectureTests` (ABI quarantine preserved).
- `OpenVJ.Tests.Windows` (`net10.0-windows`):
  - `SkSlEffectTests` (`srcTex0..srcTex3`, `WithInputs`, `uHasInputs` auto-driven check, zero-alloc multi-pass check).
  - `EffectCatalogPrewarmTests` / `EffectCatalogTests` / `EffectGoldenTests`: startup prewarm succeeds for all 50 effects, golden pixel assertions on `CpuSkiaRenderHarness` for all 9 new effects (`Image Math` wired & unwired `Value B`, `Image Remap`, `Masked Blend`, `Displace`, `Channel Extract`, `Channel Combine`, `Channel Swizzle`, `Color Mask`, `Replace Color`) including fallback behavior (`Black`, `White`, `Gray05`, `Transparent`).
