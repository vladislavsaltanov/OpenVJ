## Target

P0-4 from `docs/effects-nodes-audit-2026-11-30.md`: stop advertising the non-functional `gen.image` and `gen.video_loop` placeholders while preserving preset compatibility.

## Dependents

- `src/OpenVJ.Plugin.Contract/IEffect.cs`: adds default-visible palette metadata.
- `src/OpenVJ.Effects/SkSlEffect.cs`: exposes an init-only visibility override.
- `src/OpenVJ.Effects/Catalog/GeneratorEffects.cs`: marks the two asset stubs invisible.
- `src/OpenVJ.Desktop/Ui/EffectBrowserViewModel.cs`: filters invisible declarations on load.
- `tests/OpenVJ.Tests/Ui/EffectBrowserViewModelTests.cs`: palette/search/category behavior.
- `tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs` and `GeneratorMaskCatalogTests.cs`: registry count, ids and default visibility.

## Affected Stories

- Phase 1 correctness: audit P0-4.
- Effect palette UX: declarations remain engine-visible but user-hidden.

## Test Coverage

- Catalog tests already pin all 26 ids and generator declarations.
- Browser tests already cover loading/search/category/filter behavior.
- Gap: no visibility metadata or hidden-effect regression.

## Risk: Medium

The change touches the public effect declaration and the palette loader, but engine registration and preset compilation remain unchanged. The main regression risk is accidentally filtering too much or changing the catalog count.

## Recommended action

Proceed with the approved small TDD slice: prove palette hiding first, add default-visible metadata, then verify the full 26-entry registry and full Debug/Release suites.
