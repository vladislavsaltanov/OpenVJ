## Target

P0-5 from `docs/effects-nodes-audit-2026-11-30.md`: target-aware defaults for `ControlEdge.Amount`/`Bipolar`.

## Dependents

- `src/OpenVJ.Core/Scene/ControlEdge.cs`: record defaults and new factories.
- `src/OpenVJ.Core/Presets/ScenePresetSerializer.cs`: partial JSON reading needs target node metadata.
- `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs`: UI cable creation uses factories.
- `tests/OpenVJ.Tests/Presets/ScenePresetTests.cs`, `Ui/NodeCanvasViewModelTests.cs`, `Scene/SceneGraphTests.cs`: behavior and regression coverage.

## Affected Stories

- Phase 1 correctness: audit P0-5.
- Control graph compatibility: old scenes and presets must keep working.

## Test Coverage

- Existing preset tests cover full round trips and migration with explicit values.
- Existing UI tests create both signal-port and parameter cables.
- Gap: no partial JSON target-aware default tests and no factory default assertions.

## Risk: Medium

Changing record defaults affects only callers that omit Amount/Bipolar. Full presets keep explicit fields; legacy migration stays explicit. Main risk is wrong target classification in serialization.

## Recommended action

Proceed with the approved TDD plan; verify partial JSON cases and UI cable defaults before full suite.
