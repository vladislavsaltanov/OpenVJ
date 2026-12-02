# P0-4 Generator Visibility Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Hide the non-functional `gen.image` and `gen.video_loop` declarations from the effect palette while keeping them registered for old presets.

**Architecture:** Add default-visible `IEffect.IsVisible`, let `SkSlEffect` override it, mark the two placeholders invisible, and filter them in `EffectBrowserViewModel.Load`.

**Tech Stack:** .NET 10, C#, Avalonia MVVM, xUnit.

**Spec:** `docs/superpowers/specs/2026-11-30-generator-visibility-design.md`

## Global Constraints

- Catalog and registry still contain all 26 ids.
- Preset JSON and placeholder rendering remain unchanged.
- Search/category/favourites filters must not reveal invisible effects.
- Existing custom effects remain visible without changes.

## Review Focus

- Palette behavior: hidden ids are absent from `All`, `Visible`, search and generator-category views.
- Registry compatibility: both ids remain in `EffectCatalog.CreateAll` and can still compile old scenes.
- Default visibility: effects that do not opt out remain visible.
- No accidental removal from goldens or catalog count tests.

---

### Task 1: Visibility metadata and palette filtering

**Files:**
- Modify: `src/OpenVJ.Plugin.Contract/IEffect.cs`
- Modify: `src/OpenVJ.Effects/SkSlEffect.cs`
- Modify: `src/OpenVJ.Effects/Catalog/GeneratorEffects.cs`
- Modify: `src/OpenVJ.Desktop/Ui/EffectBrowserViewModel.cs`
- Test: `tests/OpenVJ.Tests/Ui/EffectBrowserViewModelTests.cs`
- Test: `tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs`
- Test: `tests/OpenVJ.Tests.Windows/Effects/GeneratorMaskCatalogTests.cs`

**Interfaces:**
- Produces: `IEffect.IsVisible` with default `true`; `SkSlEffect.IsVisible` init-only override.

- [ ] **Step 1: Write failing palette tests**

Load the real catalog into `EffectBrowserViewModel`; assert `gen.image` and `gen.video_loop` are absent from `All` and `Visible`, remain absent after searching “Image”/“Video” and selecting the Generator category, and the visible catalog count is 24.

- [ ] **Step 2: Run tests and verify RED**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~EffectBrowserViewModelTests" --nologo`
Expected: hidden generator ids are still present in the palette.

- [ ] **Step 3: Implement visibility**

Add default-visible `IEffect.IsVisible`, an init-only `SkSlEffect.IsVisible = true`, mark both generator stubs false, and skip invisible declarations in `EffectBrowserViewModel.Load`.

- [ ] **Step 4: Add registry/default-visibility guards**

Assert the full catalog still has 26 entries including both hidden ids; assert noise/gradient remain visible; assert a plain `SkSlEffect` defaults to visible.

- [ ] **Step 5: Run targeted tests and verify GREEN**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~EffectBrowserViewModelTests" --nologo && dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~EffectCatalogTests|FullyQualifiedName~GeneratorMaskCatalogTests" --nologo`
Expected: all pass.

- [ ] **Step 6: Run full verification**

Run: `dotnet test OpenVJ.sln --nologo --no-restore && dotnet build OpenVJ.sln -c Release --no-restore --nologo && dotnet test OpenVJ.sln -c Release --no-build --no-restore --nologo`
Expected: 0 build errors and all tests pass.

- [ ] **Step 7: Commit**

```bash
git add src/OpenVJ.Plugin.Contract/IEffect.cs src/OpenVJ.Effects/SkSlEffect.cs src/OpenVJ.Effects/Catalog/GeneratorEffects.cs src/OpenVJ.Desktop/Ui/EffectBrowserViewModel.cs tests
git commit -m "fix(desktop): hide non-functional asset generators" -m "Co-Authored-By: Claude Code <noreply@anthropic.com>"
```
