# VJ Spatial Effects Design (`fx.kaleidoscope`, `fx.pixelate`, `fx.mirror_tile`, `fx.zoom_blur`)

**Date:** 2026-12-01
**Branch:** `feat/phase1-mvp`
**Audit ref:** `docs/effects-nodes-audit-2026-11-30.md` §7.2 (Stage 2, Priority 1 remainder)

## 1. Goal

Complete the remaining Priority-1 Stage-2 foundational VJ effects from §7.2:
1. `fx.kaleidoscope` — polar wedge mirror-fold (`segments` 2..12, `rotation`, `centerX/Y`, `amount` dry/wet mix, aspect-corrected).
2. `fx.pixelate` — resolution-normalized mosaic (`cellSize` at 720p reference, `smooth` boundary interpolation).
3. `fx.mirror_tile` — axis mirror / quad / tile repetition (`mode`, `tiles`, `offsetX/Y`).
4. `fx.zoom_blur` — radial zoom blur toward center (`strength`, `samples` 4..16, `centerX/Y`).

## 2. Contract & Placement

- **Category:** `EffectCategory.Stylize` (keeps `OpenVJ.Plugin.Contract` ABI and UI chip bar unchanged).
- **File:** `src/OpenVJ.Effects/Catalog/SpatialEffects.cs` registered in `EffectCatalog.CreateAll` (catalog grows `29 -> 33`, visible `27 -> 31`, `Stylize` `8 -> 12`).
- **Parameters:** `Float` / `Enum` only for user controls + `AutoDriven` `uResolution` (`Vec2`).
- **Premultiplied alpha:** All four shaders sample `srcTex` in premultiplied space with normalized weights (`sum == 1.0`) and safe UV folding/clamping, preserving `RGB <= A`.
