# Foundational VJ Effects Implementation Plan (`fx.transform`, `fx.color_grade`, `fx.blur`)

**Goal:** implement `fx.transform`, `fx.color_grade`, and `fx.blur` in `OpenVJ.Effects`, wire them into `EffectCatalog`, and cover them with catalog, behavioral, resolution-invariance, premultiplied-alpha, and golden-baseline tests.

**Architecture:** add `src/OpenVJ.Effects/Catalog/FoundationEffects.cs` using existing `SkSlEffect` (1-pass for transform/color grade, 2-pass `tempDivisor: 2` for blur). No Core/Contract/UI changes.

**Tech Stack:** .NET 10, SkiaSharp SkSL (`SKRuntimeEffect`), xUnit.

**Spec:** `docs/superpowers/specs/2026-12-01-foundational-effects-design.md`

## Atomic Steps

- [x] **Step 1: Implement `FoundationEffects` and register in `EffectCatalog`**
  - Files: `src/OpenVJ.Effects/Catalog/FoundationEffects.cs` (new), `src/OpenVJ.Effects/EffectCatalog.cs`, `src/OpenVJ.Desktop/Ui/EffectBrowserViewModel.cs` (stale count comment only, if needed).
  - Update `EffectCatalogTests.cs`, `EffectGoldenTests.cs` (`Catalog_HasAll25EffectsPlusMerge`), and `EffectBrowserViewModelTests.cs` for 29 catalog entries (27 visible, 8 Stylize).
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~EffectBrowserViewModelTests" --nologo` and `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~EffectCatalogTests" --nologo`.

- [x] **Step 2: Add behavioral, premul-alpha, and resolution tests (`FoundationEffectsTests` + `ResolutionContractTests`)**
  - Files: `tests/OpenVJ.Tests.Windows/Effects/FoundationEffectsTests.cs` (new), `tests/OpenVJ.Tests.Windows/Effects/ResolutionContractTests.cs`.
  - Verify `fx.transform` (identity, translate, scale, 16:9 aspect-preserving rotation, edge modes Transparent/Clamp/Mirror), `fx.color_grade` (identity, all 8 controls, premul `RGB <= A`), `fx.blur` (Gaussian smoothing, horizontal/vertical anisotropy, Fast/Smooth quality, half-res temp rental & invalid-temp blit fallback, premul `RGB <= A`), and 2x resolution invariance for `fx.transform` & `fx.blur`.
  - Verify: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~FoundationEffectsTests|FullyQualifiedName~ResolutionContractTests" --nologo`.

- [x] **Step 3: Add reference golden baselines for the 3 new effects and run Debug + Release verification**
  - Files: `tests/OpenVJ.Tests.Windows/Effects/Baselines/fx.transform.png`, `fx.color_grade.png`, `fx.blur.png` (new; existing baselines untouched).
  - Verify: `dotnet test OpenVJ.sln -c Debug --nologo` and `dotnet test OpenVJ.sln -c Release --nologo` (or project-scoped Debug/Release test runs for `OpenVJ.Tests` and `OpenVJ.Tests.Windows`), plus `git status` check that only intended baselines were added.
