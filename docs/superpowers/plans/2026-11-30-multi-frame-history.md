# P0-2 Multi-Frame History Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Expose committed deck-history frames 1..8 to SkSL and make `fx.ghost` / `fx.slit_scan` consume distinct real frames.

**Architecture:** Add a multi-child `DrawPassHistory` seam beside the existing one-frame `DrawPass2`. `SkSlEffect` stack-fills history refs and calls it only for depth > 1; the Windows backend binds static `histTex`, `histTex2` .. `histTex16` child names. No new GPU textures or preset changes.

**Tech Stack:** .NET 10, C#, SkiaSharp/SkSL, xUnit, existing `HistoryRing` and `SkiaRenderBackend`.

**Spec:** `docs/superpowers/specs/2026-11-30-frame-history-design.md`

## Global Constraints

- Zero-copy: history stays on GPU; no CPU pixel copies.
- No per-frame heap allocation in effect or backend history binding.
- Missing history binds the source and never throws.
- `OpenVJ.Core` / `OpenVJ.Plugin.Contract` remain free of Skia/platform types.
- One-frame feedback keeps `DrawPass2`; multi-frame feedback uses `DrawPassHistory`.
- `frame_hold` capture/crossfade is out of scope and remains P0-3.

## Review Focus

- First frame / partially filled ring: every missing `histTexN` must degrade to source, not transparent garbage.
- One-frame effects: `trails`, `datamosh_lite`, `frame_hold` must still issue exactly one `DrawPass2` and request only frame 1.
- Allocation hot path: repeated multi-history `Process` calls must not allocate.
- Child-order mismatch: `histTex` means frame 1, `histTex2` frame 2, through `histTex8` frame 8 in both backend and test harness.
- Invalid depth/source: `WithHistory` rejects missing child declarations and depths outside 1..16; backend rejects invalid shader/history inputs without releasing slots.

---

### Task 1: Multi-history pass seam

**Files:**
- Create: `src/OpenVJ.Plugin.Contract/HistoryShaderChildren.cs`
- Modify: `src/OpenVJ.Plugin.Contract/IRenderContext.cs`
- Modify: `src/OpenVJ.Platform.Contract/IEngineRenderBackend.cs`
- Modify: `src/OpenVJ.Platform.Win/Rendering/RenderFrameContext.cs`
- Modify: `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs`
- Modify: `src/OpenVJ.Effects/SkSlEffect.cs`
- Test: `tests/OpenVJ.Tests.Windows/Effects/SkSlEffectTests.cs`
- Test callers: `tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs`, `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs`, `tests/OpenVJ.Tests/Control/DeckPairTests.cs`, `tests/OpenVJ.Tests/Scene/GraphSchedulerTests.cs`

**Interfaces:**
- Produces: `void DrawPassHistory(ICompiledShader shader, GpuTextureRef source, ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)` on `IRenderContext` and `IEngineRenderBackend`.
- Produces: `HistoryShaderChildren.Name(int framesAgo)` in `OpenVJ.Plugin.Contract`; `SkSlEffect.HistoryChildName` forwards to it.

- [ ] **Step 1: Write failing contract tests**

Add `WithHistory_RequiresEveryChildUpToTheDeclaredDepth`: an 8-frame effect declaring only `histTex` must throw `ArgumentException`.

Add `Process_EightFrameHistory_RequestsFramesOneThroughEightAndUsesDrawPassHistory`: a recording context records `GetHistoryFrame` calls and multi-history draws; expected requests are `[1,2,3,4,5,6,7,8]`, one multi-history draw, zero temp rentals.

Add `Process_OneFrameHistory_KeepsDrawPass2`: expected one `GetHistoryFrame(1)`, one `DrawPass2`, zero `DrawPassHistory`.

- [ ] **Step 2: Run tests and verify RED**

Run: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~SkSlEffectTests" --nologo`
Expected: missing-child validation and frame-request/draw-path assertions fail.

- [ ] **Step 3: Implement the seam**

Add `DrawPassHistory` to both contracts and forward it through `RenderFrameContext`. In `SkiaRenderBackend`, share the existing two-child draw core, bind static child names in span order, and replace invalid history refs with the source slot. In `SkSlEffect`, validate all required child names and stack-fill up to 16 refs; depth 1 keeps `DrawPass2`, depth > 1 calls `DrawPassHistory`.

- [ ] **Step 4: Update all in-repo `IRenderContext` implementations**

Recording/counting contexts capture or forward the new call. `CpuSkiaRenderHarness` binds `histTex`, `histTex2` .. to its history surfaces so later real-render tests use the same seam.

- [ ] **Step 5: Run tests and verify GREEN**

Run: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~SkSlEffectTests|FullyQualifiedName~EffectCatalogTests|FullyQualifiedName~HistoryRingTests" --nologo`
Expected: all pass.

- [ ] **Step 6: Add and run the allocation assertion**

Add `Process_EightFrameHistory_SteadyStateDoesNotAllocate`: use a non-copying counting context, warm once, then 100 `Process` calls with unchanged params; allocated bytes must remain below 512.

Run: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~SkSlEffectTests" --nologo`
Expected: all pass.

- [ ] **Step 7: Commit**

```bash
git add src/OpenVJ.Plugin.Contract/IRenderContext.cs src/OpenVJ.Platform.Contract/IEngineRenderBackend.cs src/OpenVJ.Platform.Win/Rendering/RenderFrameContext.cs src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs src/OpenVJ.Effects/SkSlEffect.cs tests
git commit -m "feat(effects): expose multi-frame history to shaders" -m "Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

### Task 2: Real ghost and slit-scan history

**Files:**
- Modify: `src/OpenVJ.Effects/Catalog/FeedbackEffects.cs`
- Test: `tests/OpenVJ.Tests.Windows/Effects/FeedbackCatalogTests.cs`
- Test: `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs`

**Interfaces:**
- Consumes: `DrawPassHistory` and `SkSlEffect.HistoryChildName` from Task 1.
- Produces: `fx.ghost` reads distinct committed frames for copies 1..8; `fx.slit_scan` maps bands across committed moments and bypasses at `timeWindow=0`.

- [ ] **Step 1: Write failing shader/render tests**

Add `Ghost_DeclaresAllEightHistoryChildren` and `SlitScan_DeclaresAllEightHistoryChildren`: compiled children must contain `srcTex` plus `histTex` .. `histTex8`.

Add `Ghost_UsesDistinctHistoryFrames`: solid white source, frame 1 red, frame 2 green, `copies=3`, `spread=0`, `opacityCurve=0`; assert center output is approximately `(182,170,170,255)`, not the one-frame result.

Add `SlitScan_UsesDifferentMomentsPerBand`: solid white source, eight distinct solid history frames, `slices=8`, `timeWindow=1`, `uTime=0`; assert the top band matches frame 1 and the bottom band matches frame 8.

Add `SlitScan_TimeWindowZero_IsLiveBypass`: output must equal the solid source.

- [ ] **Step 2: Run tests and verify RED**

Run: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~FeedbackCatalogTests" --nologo`
Expected: missing child declarations and one-frame render behavior fail.

- [ ] **Step 3: Implement the shaders**

Declare `histTex2` .. `histTex8` in both shaders. Ghost samples copy *i* from history child *i*. Slit-scan maps each band to a moment with explicit eight-way selection, interpolates only inside a nonzero window, and mixes fully to live at `timeWindow=0`. Update comments to describe real history rather than approximations.

- [ ] **Step 4: Run feedback tests and verify GREEN**

Run: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~FeedbackCatalogTests" --nologo`
Expected: all pass.

- [ ] **Step 5: Refresh affected baselines and run the full suite**

Run: `OPENVJ_UPDATE_BASELINES=1 dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~Effect_MatchesCommittedReferenceFrame" --nologo`
Expected: only `fx.ghost.png` and `fx.slit_scan.png` change.

Run: `dotnet test OpenVJ.sln --nologo --no-restore`
Expected: all tests pass.

- [ ] **Step 6: Commit**

```bash
git add src/OpenVJ.Effects/Catalog/FeedbackEffects.cs tests/OpenVJ.Tests.Windows/Effects
git commit -m "fix(effects): read real history in ghost and slit scan" -m "Co-Authored-By: Claude Code <noreply@anthropic.com>"
```
