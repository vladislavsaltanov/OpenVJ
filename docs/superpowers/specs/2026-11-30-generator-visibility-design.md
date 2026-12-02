# P0-4 — Hide non-functional asset generators

## Intent

Stop presenting `gen.image` and `gen.video_loop` as working palette effects while preserving old preset compatibility. They currently render procedural placeholders and never decode their `path` parameter.

## Chosen behavior

- Keep both declarations in `EffectCatalog` and the engine registry so existing scenes still compile.
- Mark them invisible to the effect palette.
- Leave their placeholder rendering unchanged for old scenes.
- Add a short code comment explaining that visibility is intentional until a real asset pipeline exists.

## Goals

- Users no longer see misleading Image/Video Loop entries in the palette.
- Search and category filters cannot reveal hidden entries.
- Catalog count, ids, preset loading and golden coverage remain unchanged.

## Non-goals

- Real image/video decoding.
- Removing the effects from the registry or migrating presets.
- Adding an “asset not connected” placeholder row.

## Approaches considered

1. **Visibility metadata (chosen).** Add default-visible `IEffect.IsVisible`, override it on the two declarations, and filter in `EffectBrowserViewModel`. Smallest honest change with full preset compatibility.
2. **Remove from the catalog.** Simpler palette, but old presets with these ids fail compilation and require migration.
3. **Rename only.** Less code, but still advertises non-functional generators and does not satisfy the audit's hide/remove option.

## Design

- `IEffect.IsVisible` defaults to `true` so existing custom effects need no changes.
- `SkSlEffect.IsVisible` is init-only and defaults to `true`.
- `GeneratorEffects` marks `gen.image` and `gen.video_loop` as `IsVisible = false`.
- `EffectBrowserViewModel.Load` skips invisible declarations; engine registration still consumes the full catalog.
- Tests prove hidden ids remain registered, absent from `All`/`Visible`, and absent after search/category selection.
