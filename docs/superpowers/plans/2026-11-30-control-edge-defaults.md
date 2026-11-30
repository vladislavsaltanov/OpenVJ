# P0-5 ControlEdge Defaults Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** Make omitted `ControlEdge.Amount`/`Bipolar` values depend on the cable target: unity/unipolar for signal ports, 0.5/bipolar for effect parameters.

**Architecture:** Add `ForPort`/`ForParam` factories on `ControlEdge`; use them from UI cable creation and preset deserialization. Explicit JSON fields override factory defaults.

**Tech Stack:** .NET 10, C#, xUnit.

**Spec:** `docs/superpowers/specs/2026-11-30-control-edge-defaults-design.md`

## Global Constraints

- Full preset JSON round trips remain byte-compatible.
- Legacy migration keeps explicit values.
- No schema/version bump.

## Review Focus

- Partial JSON onto signal port, partial JSON onto parameter, explicit one-field JSON.
- UI-created port/parameter cables.
- Existing full presets and control evaluation behavior.

---

### Task 1: Target-aware defaults

**Files:**
- Modify: `src/OpenVJ.Core/Scene/ControlEdge.cs`
- Modify: `src/OpenVJ.Core/Presets/ScenePresetSerializer.cs`
- Modify: `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs`
- Test: `tests/OpenVJ.Tests/Presets/ScenePresetTests.cs`, `tests/OpenVJ.Tests/Ui/NodeCanvasViewModelTests.cs`, `tests/OpenVJ.Tests/Scene/SceneGraphTests.cs`

**Interfaces:**
- Produces: `ControlEdge.ForPort(...)` → `Amount=1, Bipolar=false`; `ControlEdge.ForParam(...)` → `Amount=0.5, Bipolar=true`.

- [ ] **Step 1: Write failing tests**

Add tests for: partial signal-port edge JSON defaults to 1/false; partial parameter edge JSON defaults to 0.5/true; explicit amount-only and bipolar-only values preserve the explicit field and use target default for the omitted one; UI-created port cable is 1/false and parameter cable is 0.5/true.

- [ ] **Step 2: Run tests and verify RED**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ScenePresetTests|FullyQualifiedName~NodeCanvasViewModelTests" --nologo`
Expected: defaults are still 0.5/true everywhere.

- [ ] **Step 3: Implement factories and target-aware reading**

Change primary defaults to 1/false, add factories, use factories in UI and in `ReadControlEdges` with parsed target nodes; apply explicit optional fields over factory defaults.

- [ ] **Step 4: Run targeted and full verification**

Run targeted tests, then `dotnet test OpenVJ.sln --nologo --no-restore` and Release build/test.
Expected: all pass.

- [ ] **Step 5: Commit**

```bash
git add src/OpenVJ.Core/Scene/ControlEdge.cs src/OpenVJ.Core/Presets/ScenePresetSerializer.cs src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs tests docs/superpowers/specs/2026-11-30-control-edge-defaults-design.md docs/superpowers/plans/2026-11-30-control-edge-defaults.md specs/IMPACT_LATEST.md
git commit -m "fix(core): make control edge defaults target-aware" -m "Co-Authored-By: Claude Code <noreply@anthropic.com>"
```
