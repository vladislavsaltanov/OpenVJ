# P0-3 Frame Hold Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace `fx.frame_hold` periodic fading with a private GPU capture and rising-edge pulse-toggle Hold/Live behavior plus crossfade.

**Architecture:** `IEffectHost` exposes the existing backend persistent-texture lifecycle. A custom `FrameHoldEffect` owns one capture texture, keeps a small C# state machine, and reuses the one-frame `DrawPassHistory` binding path for its private `histTex` capture child.

**Tech Stack:** .NET 10, C#, SkiaSharp/SkSL, xUnit, existing `IRenderBackend.CreateTexture`/`ReleaseTexture`.

**Spec:** `docs/superpowers/specs/2026-11-30-frame-hold-design.md`

## Global Constraints

- GPU-only capture/crossfade; no CPU pixel copy.
- No per-frame allocation after initialization/resize.
- Old preset parameter ids/ranges remain unchanged.
- `release` remains a 0/1 Toggle transport; only rising edges trigger.
- Capture is private to the node and does not request the deck history ring.
- Resize returns the effect to Live rather than displaying an uninitialized capture.

## Review Focus

- Held-high `release`: repeated true frames must not retrigger or recapture.
- Capture source: entering Hold captures the current node input, not deck history or a downstream composite.
- Premultiplied alpha: capture clears before blit so translucent frames do not accumulate.
- Resize/dispose: old capture is released once, new geometry is valid, double dispose is safe.
- Hot path: steady frames do not allocate and `HistoryFramesRequired` stays zero.

---

### Task 1: Private capture and pulse-toggle state machine

**Files:**
- Create: `src/OpenVJ.Effects/Catalog/FrameHoldEffect.cs`
- Modify: `src/OpenVJ.Plugin.Contract/IEffectHost.cs`
- Modify: `src/OpenVJ.Desktop/Rendering/EffectHost.cs`
- Modify: `src/OpenVJ.Effects/Catalog/FeedbackEffects.cs`
- Test: `tests/OpenVJ.Tests.Windows/Effects/FrameHoldEffectTests.cs`
- Test utilities: `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs`, `tests/OpenVJ.Tests.Windows/Effects/SkSlEffectTests.cs`
- Existing callers: `tests/OpenVJ.Tests.Windows/Effects/FeedbackCatalogTests.cs`, `tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs`, `tests/OpenVJ.Tests/Control/ControlRouterTests.cs`, `tests/OpenVJ.Tests/Scene/GraphSchedulerTests.cs`, `tests/OpenVJ.Tests/Ui/EffectBrowserViewModelTests.cs`

**Interfaces:**
- Produces: `IEffectHost.CreateTexture(int width, int height, TexturePixelFormat format)` and `IEffectHost.ReleaseTexture(GpuTextureRef texture)`.
- Produces: `FrameHoldEffect` with `SkSl`, `Layout`, `Create(IEffectHost)`, `HistoryFramesRequired == 0`.

- [ ] **Step 1: Add CPU-harness texture lifecycle instrumentation**

Track created/released persistent refs in `CpuSkiaRenderHarness`; implement idempotent `ReleaseTexture`. Add a history-request counter so tests can prove frame-hold never reads the deck ring.

- [ ] **Step 2: Write failing behavior tests**

Create `FrameHoldEffectTests` using real CPU-Skia solid colors:

- `FrameHold_StartsLiveAndPassesThrough`: red source, `release=0` → red output.
- `FrameHold_RisingEdgeCapturesCurrentFrameAndHoldsIt`: red live; rising edge with green input → green; next blue input with `release` still high → green.
- `FrameHold_SecondRisingEdgeCrossfadesBackToLive`: held green; falling edge does not release; next rising edge starts at green, `holdSec=0.5` midpoint is approximately `(127,255,127)`, completion is live white.
- `FrameHold_ResizeAndDisposeReleaseCaptureOnce`: initialize 4×4, resize 8×8, dispose; created/released lists prove one release per capture and no double release.
- `FrameHold_DoesNotRequestDeckHistory`: after processing, harness history-request count is zero.
- `FrameHold_RecaptureReplacesTranslucentFrame`: a second capture of alpha=128 red stays alpha=128 instead of accumulating.
- `FrameHold_SteadyStateDoesNotAllocate`: 100 unchanged frames allocate less than 512 bytes.

- [ ] **Step 3: Run tests and verify RED**

Run: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~FrameHoldEffectTests" --nologo`
Expected: current periodic-fade implementation fails capture/state/crossfade/lifecycle assertions.

- [ ] **Step 4: Add host texture lifecycle**

Add `CreateTexture`/`ReleaseTexture` to `IEffectHost`; forward through desktop `EffectHost`. Implement real lifecycle in `CpuSkiaRenderHarness`, synthetic refs in `CompilingEffectHost`, and no-op implementations in the remaining test hosts.

- [ ] **Step 5: Implement `FrameHoldEffect` and register it**

Compile `srcTex + histTex + uLiveMix` in `Create`. `Initialize` creates/resizes the private capture and resets to Live on geometry change. `Process` detects rising edges, captures with clear+blit, computes smoothstep crossfade from `FrameContext.TimeSeconds`, stack-packs `uLiveMix`, and draws through one-frame `DrawPassHistory`. `Dispose` releases the capture. Replace the `SkSlEffect` entry in `FeedbackEffects.CreateAll` and remove the obsolete shader constant.

- [ ] **Step 6: Adapt existing feedback/catalog tests**

Keep parameter-id/range tests unchanged. Treat frame-hold as a custom one-shader effect with `HistoryFramesRequired=0`; exclude it from ring-required assertions and assert it uses `DrawPassHistory` with its private capture without `GetHistoryFrame`.

- [ ] **Step 7: Run targeted tests and verify GREEN**

Run: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~FrameHoldEffectTests|FullyQualifiedName~FeedbackCatalogTests|FullyQualifiedName~EffectCatalogTests" --nologo`
Expected: all pass.

- [ ] **Step 8: Refresh the frame-hold baseline and run full verification**

Run: `OPENVJ_UPDATE_BASELINES=1 dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~Effect_MatchesCommittedReferenceFrame" --nologo`
Expected: `fx.frame_hold.png` changes only if the canonical 64×64/t=0.5 frame differs; the initial Live passthrough may leave it unchanged.

Run: `dotnet test OpenVJ.sln --nologo --no-restore`
Expected: all pass.

Run: `dotnet build OpenVJ.sln -c Release --no-restore --nologo && dotnet test OpenVJ.sln -c Release --no-build --no-restore --nologo`
Expected: 0 build errors and all tests pass.

- [ ] **Step 9: Commit**

```bash
git add src/OpenVJ.Effects/Catalog/FrameHoldEffect.cs src/OpenVJ.Effects/Catalog/FeedbackEffects.cs src/OpenVJ.Plugin.Contract/IEffectHost.cs src/OpenVJ.Desktop/Rendering/EffectHost.cs tests
git commit -m "fix(effects): capture and crossfade frame hold" -m "Co-Authored-By: Claude Code <noreply@anthropic.com>"
```
