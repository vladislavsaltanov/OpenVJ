# P0-7 Startup Validation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** prewarm the effect catalog at startup and keep a bank rendering when one effect instance fails.

**Architecture:** a pure `EffectCatalog.Prewarm` compiles/disposes every declaration through the real host and returns failed ids; `GraphScheduler.BuildRuntimes` substitutes a `Blit`-only instance when a single `IEffect.Create` throws. No evaluator or preset changes.

**Tech Stack:** .NET 10, xUnit, Avalonia shell, existing `IEffectHost`/`IEffectInstance` seams.

**Spec:** `docs/superpowers/specs/2026-11-30-startup-validation-design.md`

## Global Constraints

- Core stays free of SkiaSharp/platform references; only plugin-contract types in the fallback instance.
- Frame path stays zero-allocation; fallback is compile-time only.
- Verify with full Debug and Release suites after each task.

## Review Focus

- A broken effect with a declared history/mask requirement must not change the plan's mask/history bindings — pinned by the fallback test.
- Prewarm must dispose every instance it creates, including on mixed success/failure — pinned by the prewarm test.
- A broken effect must not suppress a later healthy node in the same scene — pinned by the fallback test.
- Startup must not throw when all catalog entries fail — pinned by the prewarm test.
- Legacy preset format remains byte-compatible — no serializer changes.

---

### Task 1: per-node passthrough fallback

**Files:** `src/OpenVJ.Core/Scene/GraphScheduler.cs:385-408`; `tests/OpenVJ.Tests/Scene/GraphSchedulerTests.cs`.

- [x] **Step 1:** add a failing test `BrokenEffectNode_FallsBackToPassthroughAndKeepsTheBank`: a scene source → broken effect → output; `IEffect.Create` throws; assert `Apply` does not throw, `Execute` produces a blit from the camera to the output slot, and the host log names the effect id. Add `ThrowOnCreate` to the test double and a log list to `FakeEffectHost`.
- [x] **Step 2:** run it, expect FAIL on the thrown exception.
- [x] **Step 3:** in `BuildRuntimes`, wrap `effect.Create(_compiler.Host)` in try/catch; on failure log via `_compiler.Host.Log`, set `runtime.Instance = new PassthroughEffectInstance()`, keep the declared `ParamLayout` and buffer. Define the private instance with `Process` = `render.Blit(src, dst)`, zero history/mask needs, no-op `SetParams`/`Initialize`/`Dispose`.
- [x] **Step 4:** run targeted tests, expect PASS.
- [x] **Step 5:** full Debug/Release suites, commit `fix(core): keep a bank rendering when one effect fails`.

### Task 2: startup prewarm

**Files:** `src/OpenVJ.Effects/EffectCatalog.cs:17-33`; `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:67-73`; `tests/OpenVJ.Tests/Effects/EffectCatalogTests.cs` (or nearest existing catalog test file).

**Interfaces:** Task 1 produces no dependency for this task; both are independent.

- [x] **Step 1:** add a failing test `Prewarm_CompilesAndDisposesEveryEffect_AndLogsFailures`: fake host counts `CompileShader` calls and instances; one declaration throws on `Create`; assert Prewarm returns that id, logs it, and every successfully created instance was disposed.
- [x] **Step 2:** run it, expect compile failure.
- [x] **Step 3:** add `public static IReadOnlyList<string> Prewarm(IEffectHost host, IReadOnlyList<IEffect> effects)` in `EffectCatalog`: for each effect `Create(host)`, `Dispose()`, catch and log. Call it once in `ViewportSession` after registration with `EffectCatalog.CreateAll(host)` results; ignore the returned list except for logging already done inside.
- [x] **Step 4:** run targeted tests, expect PASS.
- [x] **Step 5:** full Debug/Release suites, commit `feat(desktop): prewarm the effect catalog at startup`.

## Execution

Native inline; owner said "делай" after the approach was described. Fresh whole-slice review after both tasks.

Verification: targeted 19/19 + 24/24; full Debug and Release 752/752 (390 core + 362 Windows).
Review fixes: passthrough uses `BlitOrClear` for unbound inputs; prewarm skips metadata-only composite declarations.
