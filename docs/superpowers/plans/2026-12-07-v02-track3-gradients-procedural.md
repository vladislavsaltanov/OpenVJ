# OpenVJ v0.2 Track 3 Implementation Plan

**Spec:** [`2026-12-07-v02-track3-gradients-procedural-design.md`](../specs/2026-12-07-v02-track3-gradients-procedural-design.md)  
**Branch:** `feat/v02-gradients-procedural`

---

### Step 1 — Gradient Types & Contract (`OpenVJ.Plugin.Contract`)
- **Files:**
  - `src/OpenVJ.Plugin.Contract/ParamType.cs` (add `Gradient`)
  - `src/OpenVJ.Plugin.Contract/ParamValue.cs` (`SlotCountOf(ParamType.Gradient) => 0`)
  - `src/OpenVJ.Plugin.Contract/GradientValue.cs` (new: `GradientStop`, `GradientValue`, `GradientPresets` with 7 starter palettes, `Evaluate`, `WriteUniforms`)
  - `src/OpenVJ.Plugin.Contract/IEffectInstance.cs` (default `SetGradients(IReadOnlyDictionary<string, GradientValue>? gradients)`)
- **Verify:**
  `dotnet build src/OpenVJ.Plugin.Contract --nologo && dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ArchitectureTests" --nologo`

### Step 2 — Scene Gradients, Preset Serialization & Scheduler Sync (`OpenVJ.Core`)
- **Files:**
  - `src/OpenVJ.Core/Scene/SceneNode.cs` (add `Gradients` frozen dictionary + `EmptyGradients`)
  - `src/OpenVJ.Core/Scene/ParamLayout.cs` (clamp `Gradient` to default no-op like `Texture`/`Curve`)
  - `src/OpenVJ.Core/Presets/ScenePresetSerializer.cs` (serialize/deserialize optional `"gradients"` on `SceneNode` in `scene/3`)
  - `src/OpenVJ.Core/Scene/GraphScheduler.cs` (sync `node.Gradients` into `instance.SetGradients(...)` in `BuildRuntimes` and `ApplyNodeEdits`)
  - `tests/OpenVJ.Tests/Presets/ScenePresetSerializerTests.cs` & `tests/OpenVJ.Tests/Scene/GradientValueTests.cs` (new unit tests)
- **Verify:**
  `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~GradientValue|FullyQualifiedName~ScenePreset|FullyQualifiedName~GraphScheduler" --nologo`

### Step 3 — Uniform Array Packing, `uPhase` Accumulator & `SkSlEffect` Gradient Support (`OpenVJ.Effects`, `OpenVJ.Platform.Win`)
- **Files:**
  - `src/OpenVJ.Platform.Win/Rendering/CompiledSkShader.cs` (support `ReadOnlySpan<float>` uniform array writes for `ByteSize > 16 && ByteSize % 4 == 0`, zero allocations)
  - `src/OpenVJ.Effects/SkSlEffect.cs` (expand `ParamType.Gradient` into `uGradColors[8]`, `uGradPos[8]`, `uGradCount`, `uGradStep`; implement `SetGradients`; add `PhaseId = "uPhase"` accumulator `phase += dt * speed` using modulated `speed` and timestamp clamping `[0..5s]`)
  - `tests/OpenVJ.Tests.Windows/Effects/SkSlEffectTests.cs` (array uniforms compile + pack, `uPhase` advances monotonically when speed changes and repeats deterministically on equal timestamps, zero-alloc steady frame)
- **Verify:**
  `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~SkSlEffectTests" --nologo`

### Step 4 — Track 3 Catalog: `Gradient Map`, 4 Procedural Generators & 5 UV Deformations (`OpenVJ.Effects`)
- **Files:**
  - `src/OpenVJ.Effects/Catalog/FoundationEffects.cs` (add `fx.gradient_map` in `EffectCategory.Stylize`)
  - `src/OpenVJ.Effects/Catalog/SpatialEffects.cs` (add `fx.polar_coords`, `fx.tile_offset`, `fx.twirl`, `fx.spherize`, `fx.radial_shear` in `EffectCategory.Stylize`)
  - `src/OpenVJ.Effects/Catalog/GeneratorEffects.cs` (add `gen.fbm_noise`, `gen.simple_noise`, `gen.voronoi`, `gen.sdf_shape` in `EffectCategory.Generator` with shared `scale/offsetX/offsetY/seed/speed/uPhase` UX)
  - `src/OpenVJ.Effects/EffectCatalog.cs` (update doc count `50 -> 60`)
- **Verify:**
  `dotnet build src/OpenVJ.Effects --nologo`

### Step 5 — `GradientEditorControl`, Inspector Binding, Undo Merge & Quick Search (`OpenVJ.Desktop`)
- **Files:**
  - `src/OpenVJ.Desktop/Ui/GradientEditorControl.axaml` & `.axaml.cs` (new interactive 8-stop bar + drag thumbs + inline `ColorPickerControl` + `Smooth/Step` + 7 1-click palette buttons)
  - `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs` (`ShowGradient`, `GradientValue`, `UpdateGradient` command/callback, palette presets)
  - `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml` & `.axaml.cs` (host `GradientEditorControl`, add to `IsContinuousControl` for undo gesture merge)
  - `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs` (`SetNodeGradient` updating `SceneNode.Gradients` with `SceneHistory` `MergeKey`)
  - `src/OpenVJ.Desktop/Ui/NodeQuickSearchViewModel.cs` (bilingual aliases for all 10 Track 3 effects)
  - `tests/OpenVJ.Tests/Ui/EffectBrowserViewModelTests.cs` (`50 -> 60`), `NodeQuickSearchViewModelTests.cs`, `ParamViewModelTests.cs`
- **Verify:**
  `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~EffectBrowser|FullyQualifiedName~NodeQuickSearch|FullyQualifiedName~ParamViewModel|FullyQualifiedName~NodeCanvasViewModel" --nologo`

### Step 6 — Golden Pixel & Catalog Integration Tests (`OpenVJ.Tests.Windows`)
- **Files:**
  - `tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs` (`50 -> 60`, `ExpectedIds`, `Stylize` 22, `Generator` 12)
  - `tests/OpenVJ.Tests.Windows/Effects/GeneratorMaskCatalogTests.cs` (`11` SkSL generators, `uPhase` animation, `Gradient` uniform expansion compatibility)
  - `tests/OpenVJ.Tests.Windows/Effects/ResolutionContractTests.cs` (update `GeneratorIds` / `PixelScaledIds` as applicable)
  - `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs` (+ 10 new golden baselines and pixel tests for `Gradient Map` palettes/wrap/step, procedural `FBM`/`Voronoi`/`SDF`, phase accumulator monotonicity, and 5 UV warps)
- **Verify:**
  `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~EffectGoldenTests|FullyQualifiedName~GeneratorMaskCatalogTests|FullyQualifiedName~EffectCatalogTests|FullyQualifiedName~ResolutionContractTests" --nologo`

### Step 7 — Full Verification & Release Build Gate
- **Verify:**
  `dotnet test tests/OpenVJ.Tests --nologo && dotnet test tests/OpenVJ.Tests.Windows --nologo && dotnet build OpenVJ.sln -c Release --nologo`
