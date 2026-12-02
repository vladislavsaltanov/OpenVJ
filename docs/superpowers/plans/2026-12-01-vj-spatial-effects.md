# VJ Spatial Effects Implementation Plan (`fx.kaleidoscope`, `fx.pixelate`, `fx.mirror_tile`, `fx.zoom_blur`)

**Goal:** implement `fx.kaleidoscope`, `fx.pixelate`, `fx.mirror_tile`, and `fx.zoom_blur` in `OpenVJ.Effects`, register in `EffectCatalog`, and cover with catalog, behavioral, resolution-invariance, premul-alpha, and golden-baseline tests.

**Spec:** `docs/superpowers/specs/2026-12-01-vj-spatial-effects-design.md`

## Atomic Steps

- [x] **Step 1: Add `SpatialEffects` and register in `EffectCatalog`**
  - Files: `src/OpenVJ.Effects/Catalog/SpatialEffects.cs` (new), `src/OpenVJ.Effects/EffectCatalog.cs`.
  - Update `EffectCatalogTests.cs`, `EffectGoldenTests.cs`, `EffectBrowserViewModelTests.cs` (`29 -> 33`, visible `27 -> 31`, `Stylize` `8 -> 12`).
  - Verify: `EffectBrowserViewModelTests` and `EffectCatalogTests`.

- [x] **Step 2: Add behavioral, premul-alpha, and resolution tests (`SpatialEffectsTests` + `ResolutionContractTests`)**
  - Files: `tests/OpenVJ.Tests.Windows/Effects/SpatialEffectsTests.cs` (new), `tests/OpenVJ.Tests.Windows/Effects/ResolutionContractTests.cs`.
  - Verify wedge symmetry & `mix=0` passthrough (`fx.kaleidoscope`), cell snapping & `smooth` blending (`fx.pixelate`), all 4 mirror/tile modes (`fx.mirror_tile`), radial tap count & `strength=0` identity (`fx.zoom_blur`), `RGB <= A` premul invariant on semi-transparent inputs, and 2x resolution invariance.

- [x] **Step 3: Generate golden baselines for the 4 new effects and run Debug + Release verification**
  - Files: `tests/OpenVJ.Tests.Windows/Effects/Baselines/fx.{kaleidoscope,pixelate,mirror_tile,zoom_blur}.png`.
  - Verify `OpenVJ.Tests` and `OpenVJ.Tests.Windows` in both Debug and Release, then commit cleanly.
