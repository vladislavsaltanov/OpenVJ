# OpenVJ v0.2 Track 3 — Gradients, Procedural Generators & UV Deformations

**Branch:** `feat/v02-gradients-procedural` (branched from `feat/v02-multi-input-math`)  
**Date:** 2026-12-07  
**Goal:** Add immutable 8-stop `ParamType.Gradient` with interactive `GradientEditorControl`, `fx.gradient_map` (`Stylize`), 4 procedural generators (`FBM Noise`, `Simple Noise`, `Voronoi`, `SDF Shape`) driven by a zero-alloc phase accumulator (`phase += dt * speed`), and 5 UV deformations (`Polar Coordinates`, `Tile & Offset`, `Twirl`, `Spherize`, `Radial Shear`).

---

## 1. Architecture & Design Decisions

### 1.1 Gradient Data Model & Contract (`OpenVJ.Plugin.Contract`)
- **`ParamType.cs`:** Add `ParamType.Gradient` (`ParamValue.SlotCountOf(ParamType.Gradient) == 0`; packed into dedicated fixed SkSL array uniforms, never occupying a `ParamValue` scalar slot).
- **`GradientStop` & `GradientValue` (`GradientValue.cs`):**
  - `public readonly record struct GradientStop(float Position, float R, float G, float B, float A = 1f)`
  - `public sealed record GradientValue` (`MaxStops = 8`, `MinStops = 2`, immutable sorted `IReadOnlyList<GradientStop> Stops`, `bool StepInterpolation`).
  - Zero-alloc `WriteUniformData(Span<float> colorsRgba, Span<float> positions, out int stopCount, out float stepFlag)` + `Evaluate(float t)` for UI preview & stop insertion.
  - **`GradientPresets`:** Built-in 1-click starter palettes (`Thermal`, `Cyber Neon`, `Acid`, `Sunset`, `Plasma`, `Duotone`, `Rainbow`).
- **`IEffectInstance.cs`:** Default interface method `void SetGradients(IReadOnlyDictionary<string, GradientValue>? gradients) { }`.
- **`IEffect.Gradients` / `EffectParam`:** Effects declare `new EffectParam("gradient", ParamType.Gradient, "Gradient", GradientPresets.Thermal)`.

### 1.2 Scene Model & Preset Serialization (`OpenVJ.Core`)
- **`SceneNode.cs`:** Optional trailing `IReadOnlyDictionary<string, GradientValue>? Gradients = null` (`EmptyGradients` frozen empty map, frozen in `SceneNode.Freeze()`). Zero impact on existing constructors and zero overhead when absent.
- **`ScenePresetSerializer.cs` (`scene/3`):**
  - Writes optional `"gradients"` object on `SceneNode` only when `Gradients` is non-empty (`{ "step": bool, "stops": [ { "pos": float, "color": [r, g, b, a] }, ... ] }`).
  - Validates 2..8 stops, finite positions `[0..1]`, finite RGBA `[0..1]` -> throws `ScenePresetException` on malformed input. Old `scene/3` presets remain bit-identical.
- **`GraphScheduler.cs`:** `BuildRuntimes` and `ApplyNodeEdits` sync `node.Gradients` cleanly onto `instance.SetGradients(...)` when changed without recompiling shaders or recreating instances.

### 1.3 GPU Uniform Arrays & Phase Accumulator (`OpenVJ.Effects`, `OpenVJ.Platform.Win`)
- **Fixed SkSL Array Uniforms (zero 1D texture, zero per-frame allocs):**
  - When an `SkSlEffect` declares a `ParamType.Gradient` parameter, `BuildLayout` emits 4 layout fields matching SkSL globals:
    - `uGradColors` (`float4[8]` -> `128` bytes)
    - `uGradPos` (`float[8]` -> `32` bytes)
    - `uGradCount` (`float` -> `4` bytes)
    - `uGradStep` (`float` -> `4` bytes)
  - **`CompiledSkShader.Build`:** For `ByteSize > 16 && ByteSize % sizeof(float) == 0`, uses `MemoryMarshal.Cast<byte, float>(source)` (`ReadOnlySpan<float>`) directly into `_uniforms[field.Name]` — zero allocations.
  - **`SkSlEffect.Instance.SetGradients`:** Updates `_block` only when gradient value changes.
- **Phase Accumulator (`uPhase`):**
  - `SkSlEffect.PhaseId = "uPhase"` (`AutoDriven: true`).
  - `SkSlEffect.Instance` stores `double _lastTimeSeconds`, `bool _hasLastTime`, `double _phase`. Each frame:
    - `double dt = _hasLastTime ? Math.Clamp(ctx.TimeSeconds - _lastTimeSeconds, 0.0, 5.0) : 0.0;`
    - `_hasLastTime = true; _lastTimeSeconds = ctx.TimeSeconds;`
    - `_phase += dt * modulatedSpeed;` -> packed into `uPhase`.
  - Guarantee: identical `TimeSeconds` yields `dt = 0` (preserves deterministic golden tests), while live modulation of `Speed` advances monotonically without time jumping backwards.

### 1.4 New Catalog Effects (`50 -> 60` entries)
- **`Stylize` (`+6`, via `FoundationEffects.cs` / `SpatialEffects.cs`):**
  1. `fx.gradient_map` — **`Gradient Map`**: `channel` (`Luma`, `R`, `G`, `B`, `Alpha`), modulatable `offset` & `scale`, `wrap` (`Clamp`, `Repeat`, `PingPong`), `amount`, `gradient` (`ParamType.Gradient`), `uResolution`.
  2. `fx.polar_coords` — **`Polar Coordinates`**: `mode` (`Rect -> Polar`, `Polar -> Rect`), `centerX`, `centerY`, `zoom`, `angleOffset`, `repeat`, `uResolution`.
  3. `fx.tile_offset` — **`Tile & Offset`**: `tileX`, `tileY`, `offsetX`, `offsetY`, `edgeMode` (`Repeat`, `Mirror`, `Clamp`), `uResolution`.
  4. `fx.twirl` — **`Twirl`**: `strength`, `radius`, `centerX`, `centerY`, `uResolution`.
  5. `fx.spherize` — **`Spherize`**: `strength` (`-1..1`), `radius`, `centerX`, `centerY`, `uResolution`.
  6. `fx.radial_shear` — **`Radial Shear`**: `strengthX`, `strengthY`, `centerX`, `centerY`, `offsetX`, `offsetY`, `uResolution`.
- **`Generator` (`+4`, via `GeneratorEffects.cs`):**
  All 4 share `scale`, `offsetX`, `offsetY`, `seed`, `speed` + `uPhase` accumulator and output `[0..1]` monochrome `(v, v, v, 1)` ready for `Gradient Map` / `Masked Blend` / `Displace`:
  7. `gen.fbm_noise` — **`FBM Noise`**: 3D value/gradient noise evolving smoothly along `Z = uPhase`, `octaves` (`1..6`), `lacunarity`, `gain`, `contrast`.
  8. `gen.simple_noise` — **`Simple Noise`**: fast lightweight animated value noise with `contrast`.
  9. `gen.voronoi` — **`Voronoi`**: `mode` (`Distance`, `Cells`, `Edges`), `angleOffset`, `edgeWidth`.
  10. `gen.sdf_shape` — **`SDF Shape`**: `shape` (`Circle`, `Ring`, `Rounded Rect`, `Polygon`, `Star`), `radius`, `thickness`, `sides`, `softness`, `rotation`, `tile`, `invert`.

### 1.5 Desktop UI (`OpenVJ.Desktop`)
- **`GradientEditorControl.axaml` / `.axaml.cs`:**
  - Interactive gradient strip (SKia/Avalonia `LinearGradientBrush` stops + `Step` visual quantization), clickable to insert stop (max 8), draggable stop thumbs with position readout, click stop opens existing `ColorPickerControl`, right-click or delete button removes stop (min 2), `Smooth / Step` toggle, and 7 palette chips (`Thermal`, `Cyber Neon`, `Acid`, `Sunset`, `Plasma`, `Duotone`, `Rainbow`).
- **`NodeParamsViewModel.cs` & `NodeParamsPopup.axaml` / `.axaml.cs`:**
  - `ShowGradient => Type == ParamType.Gradient`, `GradientChanged` -> `NodeCanvasViewModel.UpdateNodeGradient` (with `SceneHistory` `MergeKey` during drag transactions!).
  - Add `GradientEditorControl` to `IsContinuousControl` in `NodeParamsPopup.axaml.cs` for smooth undo transaction grouping.
- **`NodeQuickSearchViewModel.cs`:** Bilingual search aliases for `gradient_map`, `fbm_noise`, `simple_noise`, `voronoi`, `sdf_shape`, `polar_coords`, `tile_offset`, `twirl`, `spherize`, `radial_shear`.

---

## 2. Verification Plan
- `OpenVJ.Tests` (`net10.0`): `GradientValue` clamping/sorting/evaluation & presets, `ScenePresetSerializer` gradient round-trip & malformed rejection, `SceneNode` immutability, `ParamLayout` + `GraphScheduler` gradient sync, `EffectBrowser` (`50 -> 60`), `NodeQuickSearch`, `ParamViewModel` gradient editing.
- `OpenVJ.Tests.Windows` (`net10.0-windows`): `CompiledSkShader` array uniform writing (`uGradColors[8]`, `uGradPos[8]`), `SkSlEffect` `uPhase` monotonic phase accumulator under changing `Speed` & determinism on constant timestamp, `EffectCatalogTests` (60 entries), `GeneratorMaskCatalogTests` (11 generators), `ResolutionContractTests`, `EffectGoldenTests` + 10 new baseline PNGs & behavior pixel assertions.
