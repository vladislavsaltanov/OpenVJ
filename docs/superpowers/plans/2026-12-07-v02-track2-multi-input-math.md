# OpenVJ v0.2 Track 2 Implementation Plan

**Spec:** [`2026-12-07-v02-track2-multi-input-math-design.md`](../specs/2026-12-07-v02-track2-multi-input-math-design.md)  
**Branch:** `feat/v02-multi-input-math`

---

### Step 1 — Multi-input & Category Contracts (`OpenVJ.Plugin.Contract` + `OpenVJ.Platform.Contract`)
- **Files:**
  - `src/OpenVJ.Plugin.Contract/EffectCategory.cs` (add `Math`)
  - `src/OpenVJ.Plugin.Contract/PortFallbackKind.cs` (new: `Black`, `White`, `Gray05`, `Transparent`)
  - `src/OpenVJ.Plugin.Contract/EffectInputPort.cs` (new: `Id`, `Title`, `Fallback`)
  - `src/OpenVJ.Plugin.Contract/EffectParam.cs` (add optional `IReadOnlyList<string>? EnumLabels = null`)
  - `src/OpenVJ.Plugin.Contract/IEffect.cs` (default `InputPorts`)
  - `src/OpenVJ.Plugin.Contract/IEffectInstance.cs` (default `Process(..., ReadOnlySpan<GpuTextureRef> inputs, GpuTextureRef dst)`)
  - `src/OpenVJ.Plugin.Contract/IRenderContext.cs` (default `DrawPassMulti(...)`)
  - `src/OpenVJ.Platform.Contract/IEngineRenderBackend.cs` (default `DrawPassMulti(...)`)
- **Verify:**
  `dotnet build src/OpenVJ.Plugin.Contract --nologo && dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ArchitectureTests" --nologo`

### Step 2 — Multi-Input Graph Validation, Compilation & Scheduling (`OpenVJ.Core`)
- **Files:**
  - `src/OpenVJ.Core/Scene/SceneGraph.cs` (allow up to `MaxVideoInputPorts = 4` ports on `NodeKind.Effect` and `NodeKind.Merge`, keeping `SceneGraph.Create` pure/registry-free)
  - `src/OpenVJ.Core/Scene/SceneCompiler.cs` (validate `ToPort < effect.InputPorts.Count`, track all wired input steps in `lastConsumer` and `PlanStep.InputSteps` sized to `Math.Max(1, effect.InputPorts.Count)`)
  - `src/OpenVJ.Core/Scene/GraphScheduler.cs` (`ExecuteEffect` collects `stackalloc GpuTextureRef[4]` for all effect input ports and calls `instance.Process(in ctx, render, inputs, output)`)
  - `tests/OpenVJ.Tests/Scene/SceneGraphTests.cs`, `SceneCompilerTests.cs`, `GraphSchedulerTests.cs` (tests for 2–4 input effects, reroute collapse to port 1..3, invalid port validation error, unwired ports passed as `!IsValid`, bypass on port 0)
- **Verify:**
  `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~SceneGraph|FullyQualifiedName~SceneCompiler|FullyQualifiedName~GraphScheduler" --nologo`

### Step 3 — GPU `DrawPassMulti`, Preallocated Fallbacks & `SkSlEffect` Multi-Input (`OpenVJ.Effects`, `OpenVJ.Platform.Win`)
- **Files:**
  - `src/OpenVJ.Effects/SkSlEffect.cs` (add `WithInputs(params EffectInputPort[])`, `InputPorts` implementation, `HasInputsId = "uHasInputs"`, `srcTex0..srcTex3` shader validation, multi-input `Instance.Process(..., ReadOnlySpan<GpuTextureRef> inputs, ...)` calling `DrawPassMulti`)
  - `src/OpenVJ.Platform.Win/Rendering/CompiledSkShader.cs` (raise `ChildCapacity` default to `4`)
  - `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs` (preallocate `1x1` `_fallbackBlack`, `_fallbackWhite`, `_fallbackGray05` alongside `_emptyTexture` (`Transparent`), implement `DrawPassMulti` zero-alloc child binding)
  - `src/OpenVJ.Platform.Win/Rendering/RenderFrameContext.cs` (delegate `DrawPassMulti` to `_backend.DrawPassMulti`)
  - `tests/OpenVJ.Tests.Windows/Effects/SkSlEffectTests.cs` (multi-input validation, `uHasInputs`, zero-alloc checks)
- **Verify:**
  `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~SkSlEffectTests" --nologo`

### Step 4 — Track 2 Effect Catalog (`Math`, `Composite`, `Stylize`, `MaskKey`)
- **Files:**
  - `src/OpenVJ.Effects/Catalog/MathEffects.cs` (new: `fx.image_math`, `fx.image_remap`, `fx.channel_extract`, `fx.channel_combine`, `fx.channel_swizzle`)
  - `src/OpenVJ.Effects/Catalog/CompositeEffects.cs` (add `fx.masked_blend`)
  - `src/OpenVJ.Effects/Catalog/SpatialEffects.cs` (add `fx.displace`)
  - `src/OpenVJ.Effects/Catalog/MaskKeyEffects.cs` (add `fx.color_mask`, `fx.replace_color`)
  - `src/OpenVJ.Effects/EffectCatalog.cs` (register `MathEffects.CreateAll(host)`, update `Prewarm` to skip only `"core.merge"`)
- **Verify:**
  `dotnet build src/OpenVJ.Effects --nologo`

### Step 5 — Named Multi-Input Pins, Smart Drop & Catalog UI (`OpenVJ.Desktop`)
- **Files:**
  - `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs` (`BuildEnumOptions` supports `declaration.EnumLabels`)
  - `src/OpenVJ.Desktop/Ui/NodeViewModel.cs` (add `VideoInputPin` collection + `HasMultiEffectInputPorts`, `GetVideoInputCenterX(int port)`, update `HasSingleInputPort` for single-port vs multi-port effects)
  - `src/OpenVJ.Desktop/Ui/NodeCard.axaml` & `NodeCard.axaml.cs` (render `ItemsControl` of named top pins for 2–4 input effects with short port labels & tooltips)
  - `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs` (`NextFreePort`, `BuildEdges` anchor & port-name label, `SceneEdit`/canvas port limits aware of effect input count)
  - `src/OpenVJ.Desktop/Ui/EffectBrowserViewModel.cs` (add `("Математика", EffectCategory.Math)` category chip)
  - `src/OpenVJ.Desktop/Ui/NodeQuickSearchViewModel.cs` (allow `Composite` shaders except `core.merge`, label `EffectCategory.Math`, add Track 2 search aliases)
  - `tests/OpenVJ.Tests/Ui/EffectBrowserViewModelTests.cs`, `NodeQuickSearchViewModelTests.cs`, `ParamViewModelTests.cs`, `NodeCanvasViewModelTests.cs`
- **Verify:**
  `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~EffectBrowser|FullyQualifiedName~NodeQuickSearch|FullyQualifiedName~ParamViewModel|FullyQualifiedName~NodeCanvasViewModel" --nologo`

### Step 6 — Golden Pixel & Catalog Integration Tests (`OpenVJ.Tests.Windows`)
- **Files:**
  - `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs` (extend `CpuSkiaRenderHarness` with 1x1 fallback slots + `DrawPassMulti`; add pixel golden tests for all 9 new effects covering wired vs unwired `Value B`, neutral `Gray05` `Displace`, `Masked Blend` channel/invert, `Channel Extract/Combine/Swizzle`, `Color Mask`, `Replace Color`)
  - `tests/OpenVJ.Tests.Windows/Effects/GeneratorMaskCatalogTests.cs` & `EffectCatalogTests.cs` (update catalog count/category assertions to match 50 effects and `Math` pack + `fx.masked_blend` prewarm)
- **Verify:**
  `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~EffectGoldenTests|FullyQualifiedName~GeneratorMaskCatalogTests|FullyQualifiedName~EffectCatalogTests" --nologo`

### Step 7 — Full Verification & Release Build Gate
- **Verify:**
  `dotnet test tests/OpenVJ.Tests --nologo && dotnet test tests/OpenVJ.Tests.Windows --nologo && dotnet build OpenVJ.sln -c Release --nologo`
