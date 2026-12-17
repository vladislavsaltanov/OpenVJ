# Lane L5 — GPU shader-effect pipeline performance: SkSL caching, ping-pong history, dynamic resolution & auto-degrade

Date: 2026-12-17. Method: websearch, then webfetch of opened pages only.
**Distinct opened URLs counted: 20** (failed fetches excluded: GPUOpen async-queues, Apple Metal 4, Epic UE shader-stutter tutorial, SkiaSharp 4.159 release page — 4 failures, not counted).

OpenVJ context checked locally: `AutoDegradeController` (`src/OpenVJ.Control/Transport/`), `FrameMetricsTracker` + half-res path (`src/OpenVJ.Desktop/Rendering/`), `CompiledSkShader` (`src/OpenVJ.Platform.Win/Rendering/`), `EffectCatalog.Prewarm` (`src/OpenVJ.Effects/`), `HistoryRing` + per-deck commit (`SkiaRenderBackend.cs:533`, `HistoryRing.cs`).

## Sources (20 opened)

| # | URL | Type / relevance |
|---|---|---|
| 1 | https://github.com/mono/SkiaSharp/issues/3859 | SkiaSharp perf issue: `ToData()`/`ToArray()` alloc per `ToShader()` — primary, still open |
| 2 | https://github.com/mono/SkiaSharp/issues/5737 | SkiaSharp perf issue + BenchmarkDotNet numbers: jagged-uniform flattening alloc |
| 3 | https://skia.org/docs/user/sksl/ | Skia official SkSL/runtime-effects doc: one assembled fragment shader per draw |
| 4 | https://learn.microsoft.com/en-us/dotnet/api/skiasharp.skruntimeeffect?view=skiasharp | MS Learn API: compile-once `SKRuntimeEffect`, `ToShader(uniforms, children, matrix)` |
| 5 | https://drawnui.net/articles/shaders.html | Production SkiaSharp hot-path wrapper: caching contract, `PrecompileAsync` |
| 6 | https://martinfullerblog.wordpress.com/2023/10/11/dynamic-resolution-scaling-drs-implementation-best-practice/ | Practitioner DRS best practice (ex-343 Industries graphics), D3D12 aliasing, debug modes |
| 7 | https://martinfullerblog.wordpress.com/2025/01/06/dynamic-resolution-scaling-on-pc/ | Same author: PC-specific DRS (clocks, shared GPU, latency) |
| 8 | https://learn.microsoft.com/en-us/samples/microsoft/xbox-gdk-samples/amdfidelityfxcas/ | Microsoft/Xbox sample: CAS scaling designed for DRS |
| 9 | https://learn.microsoft.com/zh-tw/samples/microsoft/xbox-gdk-samples/amdfidelityfxsuperresolution/ | Microsoft/Xbox sample: FSR1/FSR2 DRS guidance + quality-mode table (canonical en-us page) |
| 10 | https://docs.unity3d.com/Packages/com.unity.render-pipelines.high-definition@14.0/manual/Dynamic-Resolution.html | Unity HDRP docs: evaluation count, scale up/down durations, upscale filters |
| 11 | https://github.com/Unity-Technologies/DynamicResolutionSample/blob/main/DynamicResolution.cs | Unity sample code (page opened; code body not rendered in fetch — weak evidence, docs #10 carries the substance) |
| 12 | https://gpuopen.com/fidelityfx-cas/ | AMD GPUOpen CAS page: single-pass scale+sharpen for DRS |
| 13 | https://ostefani.dev/tech-notes/ping-pong-technique | Ping-pong feedback explanation: read/write same texture is forbidden |
| 14 | https://wethegit.github.io/wtc-gl/docs/cookbook/ping-pong | wtc-gl cookbook: swap discipline, resize resets, 8-bit fade quantization |
| 15 | https://docs.godotengine.org/en/stable/tutorials/performance/pipeline_compilations.html | Godot docs: shader vs pipeline compilation, ubershaders, precompilation monitors |
| 16 | https://docs.godotengine.org/en/4.7/tutorials/3d/resolution_scaling.html | Godot docs: bilinear vs FSR1/FSR2 cost on slow GPUs, per-axis scale math |
| 17 | https://developer.nvidia.com/blog/vulkan-dos-donts/ | NVIDIA engineering blog: submissions, barriers, async pipelines, overlap limits |
| 18 | https://yggdrasil-917.github.io/posts/dynamic-resolution/dynamic-resolution | Tempest engine DRS writeup: buffered GPU timers, headroom, dampening |
| 19 | https://learn.microsoft.com/en-us/windows/win32/direct3d12/timing | MS D3D12 timing docs: timestamp queries, queue support, clock drift |
| 20 | https://34bigthings.com/redout-a-technical-analysis-on-the-offline-dynamic-resolution-scaler/ | Redout shipped DRS: offline per-segment profiling table (Xbox One X data) |

## Findings

### F1. The SkiaSharp allocation trap is real, open, and NOT fixed by caching your uniforms object

Issue #3859 (opened May 2026, still open, milestone 4.160.0-preview.1): "`SKRuntimeEffectUniforms.ToData()` and `SKRuntimeEffectChildren.ToArray()` allocate on every call to `ToShader`, `ToColorFilter`, `ToBlender`, and `ToImageFilter`. These are called in hot rendering paths." Per call: `ToData()` → `SKData.CreateCopy` copies the *entire uniform buffer* into a new `SKData`; `children.ToArray()` allocates a new `SKObject[]`. Internal `AsData()`/`AsArray()` helpers were added as a first step, but no fix has landed in 4.157/4.159 [1].

DrawnUI's production wrapper states the steady-state contract the other way: uniforms, children and texture shaders are **cached on the instance and rebuilt only when effect/source/sampling changes**; "the only unavoidable per-frame allocation is the final `SKShader` returned by `ToShader(...)` — SkiaSharp snapshots uniforms at that call, so it has to be recreated each frame"; standard uniform arrays are pre-allocated `float[]` fields; subclass `CreateUniforms` must mutate the base instance and never allocate per frame [5]. It also ships `SkSl.PrecompileAsync(...)` to warm shaders before first frame [5].

Reconciliation: DrawnUI's "only unavoidable allocation" phrasing understates #3859 — the snapshot inside `ToShader` is precisely the `ToData()` copy + `ToArray()` copy. **Caching `SKRuntimeEffectUniforms`/`Children` (which OpenVJ's `CompiledSkShader` does) avoids *your* allocations, not SkiaSharp's internal per-`ToShader` copies.** OpenVJ still pays one `ToShader` per node per frame (`CompiledSkShader.Build`, line 192-193), so the trap cost scales with node count × frame rate, ~41–80 effects deep. Secondary: #5737 shows the jagged `float[][]` uniform API grows an unsized `List<float>` + `ToArray()` per upload; BenchmarkDotNet (NET 10, EPYC): 64 rows × 4 floats = 388 ns / 3280 B → 306 ns / 1048 B with a single pre-sized array; 4 rows = 51 ns/304 B → 22 ns/88 B. PR #5738 open, not in 4.157 [2]. OpenVJ's blob-span writes (`MemoryMarshal.Read/Cast`, `WriteField` memcmp-skip) already avoid this path — keep it that way; never pass `float[][]` uniforms.

### F2. Skia assembles ONE fragment program per draw from the whole shader tree — prewarming single effects does not warm the program cache

skia.org: "even if the `SkPaint` has a complex tree of objects … there is still only a *single* GPU fragment shader. Each node in that tree creates a single function" plus clip, geometry/AA, blend and color-space-conversion functions [3]. Consequence: the Ganesh/D3D12 program identity is a product of (effect tree × children × blend × sampling × color space), not of any single SkSL source. Compiling each catalog effect once (`SKRuntimeEffect.CreateShader`, MS Learn API [4]) warms the SkSL→runtime-effect step only; the first real draw of a novel *combination* still pays full program/pipeline compilation on the render thread.

### F3. Pipeline compilation hitches are a driver-step problem; the fixes are async creation, cache, and draw-time prewarm — not SkSL compile

Godot docs distinguish *shader compilation* (source → SPIR-V/DXIL/MIL) from *pipeline compilation* (intermediate → driver binary): "for each shader, there can be dozens of pipelines or more", the driver cache "is usually deleted when the driver is updated", and pre-4.4 engines hit "the infamous shader stutter … during the first playthrough". Their mitigations: ubershaders (one precompiled pipeline, specialize later in background) and pipeline precompilation at load/resource-load time, on background threads; a hidden offscreen instance of a dynamically-spawned effect forces its pipelines early [15]. NVIDIA says the same for Vulkan: create pipelines asynchronously to rendering, use the pipeline cache, start with general/fast-compiling pipelines and generate specializations later, minimize `vkCmdBindPipeline` calls and distinct pipeline stage-sets [17]. DrawnUI's `PrecompileAsync` at startup is the SkiaSharp-level equivalent [5].

**OpenVJ gap (local evidence):** `EffectCatalog.Prewarm` does `effect.Create(host).Dispose()` for every declaration — it compiles SkSL and *throws the compiled effect away*, and never draws a frame. Per F2 that cannot populate Ganesh program/driver caches for real draws. First use of each effect/pair on a live deck is a hitch candidate, and custom user effects compile on first use by definition.

### F4. Ping-pong feedback: two targets, swap every frame, rebind uniforms every frame; resize/degrade invalidates history

Both ping-pong sources state the invariant: a shader cannot read a texture while rendering into it (undefined behavior/crashes in GL; same class of hazard in D3D12 resource states) — use two identical targets, read from A write to B, swap roles after each frame [13][14]. wtc-gl adds three operational rules OpenVJ should mirror: (a) **rebind the previous-frame uniform every frame** from the current read target — a cached uniform silently reads the wrong target after a swap [14]; (b) resize creates new targets, history restarts from nothing [14]; (c) 8-bit feedback fade quantizes: `10/255 × 0.97` rounds back to `10/255`, ghosts persist forever — use half-float targets or subtract `1/255` per frame [14]. ostefani notes the same swap object (`read`/`write` references exchanged in `swap()`) [13].

**OpenVJ local check:** `SkiaRenderBackend.CommitHistory(deck, …)` keeps a *per-deck* `DeckHistory` (A/B separate, line 539), sized to `requiredFrames` (clamped 1..16), copies the deck's finished output into the ring *before* crossfade merge, and drops/reallocates the ring on any size change (`HistoryRing.Remember` returns true → release + new ring). `ReserveWriteSlot`/`CommitWrite` split prevents publishing a stale slot on copy failure. This satisfies the isolation and invalidation rules. Differences vs textbook ping-pong: (i) it is a *copy ring* (N copies/frame) not a role-swap (0 copies) — justified only because graph effects read arbitrary `framesAgo` 1..16, not just previous frame; (ii) ring textures are Rgba8-class targets, so wtc-gl's quantization-ghost caveat applies to fade/trail feedback decks; (iii) a half-res toggle changes committed size → ring dropped → feedback trails visibly restart on every degrade transition (correctness over continuity; Tempest does the same deliberately for temporal passes, below).

### F5. DRS done right: measure GPU time on the critical path, scale down fast, scale up slowly with hysteresis + cooldown, many small steps

Convergent evidence from four independent implementations:

- **Fuller (console DRS):** don't create/resize render targets per frame — in D3D12, pre-create an array of differently-sized resources *aliasing the same physical pages* (`CreatePlacedResource`), max-memory size wins; viewport-only scaling has stale-edge and clear-optimization problems [6]. Choose resolution from GPU frame time vs target (e.g. aim 16 ms inside a 16.6 ms/60 fps budget; typical shipped content sits at ~14 ms leaving 2.6 ms combat-effect headroom) [6]. Resolution→time is **non-linear**: shadow/culling/particle/BVH costs don't scale, vertex costs dominate at low res — so a fixed table (console) or dynamically-learned, confidence-weighted history (PC) is needed [6][7]. Advanced impls monitor presentation latency for a "panic mode" that drops resolution aggressively when latency is low [6]. Scale *settings* as well as resolution (LOD, VRS tolerances) [6]. Debug with a resolution/GPU-time graph and a mode that jumps resolution every frame to expose assumptions [6].
- **Unity HDRP:** averages GPU frame time over `EvaluationFrameCount` frames; separate `ScaleUpDuration`/`ScaleDownDuration` (consecutive evaluations) and step counts; hardware DRS allocates max-size targets and rescales the viewport [10]. Note the tension with Fuller on viewports (see counter-evidence).
- **Tempest:** buffers GPU timer queries across frames-in-flight+1 so readout never stalls CPU; decision flow checks GPU-bound first; **decrease can happen any frame, increase only at an interval and only above a "GPU headroom before increasing" threshold**; on oscillation (up→down ping-pong) a growing *dampening* factor converges the scale instead of bouncing; an API lets the game flag known one-off expensive frames (env-probe generation) to ignore [18].
- **Redout (shipped):** the offline extreme — AI-racer profiling per 150 m track segment produced a fixed screen-% table (Xbox One X: 100% only 0.27% of track, 80% for 59.22%, 50% for 1.94%, and 5.05% were *CPU* hiccups DRS cannot fix) [20]. Proves the fixed-cost floor: segments were CPU-bound regardless of resolution.

D3D12 measurement basis (MS): `D3D12_QUERY_TYPE_TIMESTAMP` on DIRECT and COMPUTE queues always supported; COPY queue only if `CopyQueueTimestampQueriesSupported`; timestamps are bottom-of-pipe; GPU clocks can stop when idle and drift vs CPU — `SetStablePowerState` exists for dev measurement [19]. Fuller: time only the critical path with selective timestamp queries, don't double-count async queues, and watch for "frame time bubbles" where async compute hides inside a graphics gap — PIX finds them [6].

### F6. Step granularity: nobody ships a binary 100%↔50% jump; floors cluster at 1.5× upscale (67% scale)

- Fuller: "2 pixel increments can be a good choice"; horizontal-first scaling gives more usable increments [6].
- Microsoft FSR sample: "In DRS mode, we recommend 1.5x scale factor — the 'Quality' mode — be the lowest possible upscale. If your system scales all the way down to native 1x, the performance impact of the FSR 2 pass … can be significant, without any notable quality gains." Quality = 1.5×/dim (2.25× area), Balanced 1.7×, Performance 2.0×, Ultra Performance 3.0× [9].
- Unity: "It is best practice to keep the screen percentage above 50%" [10].
- Tempest: minimum height typically 50% of native [18] — i.e. 50% is a *floor*, reached gradually, not a first step.
- Godot math: scale is per-axis, so 0.5 scale = ¼ pixels (1080p: 2.07 MPix → 0.52 MPix) [16]. A 1.0→0.5 jump is a 4× pixel cliff in one step.

### F7. Upscaling filter economics on weak GPUs: bilinear is often correct; FSR/CAS are not free, and FSR2 needs data OpenVJ doesn't have

- Godot (explicit): FSR1 "slower, but higher quality compared to bilinear… On very slow GPUs, the cost of FSR1 may be too expensive to be worth using it over bilinear scaling"; FSR2 slowest, and you must lower render scale further to match FSR1 speed [16]. Their troubleshooting section: if perf doesn't improve at 0.5 scale, "it likely means the bottleneck is elsewhere… CPU bottleneck" [16].
- Microsoft FSR sample: FSR2 is temporal — needs depth, motion vectors, jitter, exposure; replaces TAA; higher compute cost than FSR1 especially at high ratios; reactive masks for particles [9]. FSR1 is spatial (EASU+RCAS), needs an already-antialiased input, perceptual color, negative mip bias `−log2(display/source)` [9]. Selective DCC gave "~100us performance gain on Series X doing a 1080p→4K upscale" — order-of-magnitude for how cheap/expensive upscalers are relative to a 16.7 ms budget [9].
- MS/GPUOpen CAS: single pass that up/down-samples *and* sharpens, explicitly "designed to support DRS… scaling prior to compositing the fixed-resolution UI" [8][12].
- Unity filter comparison: Catmull-Rom (4 bilinear taps, cheapest) "can cause blurry images"; CAS sharp/aggressive but **"Do not use this option when the dynamic resolution screen percentage is less than 50%"**; TAA-upscale sharpest but forces post at output res (more GPU cost) [10].

For OpenVJ: SkSL pass graphs have no velocity/depth buffers, so FSR2-class temporal upscaling is out of scope regardless of cost. The choice at half-res is bilinear (current `LinearSampling` blit) vs bilinear+CAS-like sharpen. At exactly 50% scale both Unity and MS guidance say you're at/below the quality floor where sharpening artifacts bite.

### F8. GPU work scheduling/overlap: overlap is real but narrow; submissions, barriers and flushes are the usual taxes

NVIDIA (Vulkan, transferable principles): minimize queue submissions (each has significant CPU cost); don't submit tiny amounts of work — GPU finishes before CPU submits more; **compute in one command buffer cannot overlap compute in subsequent command buffers even without barriers**; don't wait for a submission to finish (prepare next frame); a barrier "may cause a GPU pipeline flush" — minimize redundant barriers, prefer image/buffer barriers over general memory barriers, use optimal stage masks [17]. Fuller: multiple queues need critical-path-only timing; bubbles between command lists hide async work that DRS should price in [6]. MS timing: copy-queue timestamps are hardware-optional, which matters if you ever time a copy engine [19].

OpenVJ implication is bounded: Skia Ganesh owns the D3D12 direct queue behind `GRContext`; there is no exposed async-compute/copy overlap for the effect graph itself. The overlap OpenVJ already has is outside Skia (mask inference worker, capture/encode). Any "copy queue for history copies" idea must first check `CopyQueueTimestampQueriesSupported` and accept that Skia's single-owner invariant (AGENTS.md #3) makes a second queue for *graph* work an architecture change, not a tweak. The actionable NVIDIA lesson locally is the flush discipline: every pass that forces a Skia flush to materialize an `SKImage` serializes CPU/GPU — chains should stay as shader trees (F2) and flush only at history-commit/screen boundaries.

### F9. Temporal history × resolution change: invalidate, don't blend across scales

Tempest: when scale changes, temporal passes (volumetric fog froxels) must stop using previous-frame data and clear buffers "so there is no stale data" — reprojection across a scale change is incorrect data, not just soft [18]. Fuller makes the same point from the RT side: history/temporal RTs use *last frame's* resolution choice deliberately, and aliasing keeps out-of-bounds reads consistent [6]. OpenVJ's `Remember()` drop-on-size-change (F4) is exactly this policy, already implemented.

### F10. PC DRS must assume hostile measurement: shared GPU, dynamic clocks, no presentation-latency oracle

Fuller PC follow-up: PC has no predictable platform — GPU clock varies (battery/overclock tools), other processes steal GPU time and can land inside your timestamp window, driver updates change the resolution→time curve, and presentation latency is not observable. Practical defenses: learn the curve online (derivative of recent choices, confidence-weighted history per resolution), and run a higher safety margin (aim 15.8 ms vs 16.3 ms for 60 fps) at the cost of wasted GPU [7]. This is the correct frame for OpenVJ on Windows: a UHD 620 in a laptop is precisely the dynamic-clock, shared-GPU case.

## Numbers worth keeping

| Figure | Value | Source |
|---|---|---|
| SkiaSharp per-`ToShader` allocs | whole-uniform-buffer `SKData` copy + `SKObject[]` copy, every call | [1] |
| Jagged-uniform fix gain (unshipped) | 64×4 floats: 388→306 ns, 3280→1048 B; 4×4: 51→22 ns, 304→88 B | [2] |
| Console DRS target discipline | 16.0 ms aim in 16.6 ms frame; ~14 ms typical + 2.6 ms headroom at 60 fps | [6] |
| PC safety margin | aim 15.8 ms vs 16.3 ms console | [7] |
| FSR DRS floor | 1.5× upscale (67% scale) lowest recommended; 2.0× = "Performance", visibly worse | [9] |
| Unity screen-% guidance | keep >50%; CAS forbidden <50% | [10] |
| Half scale pixel math | 0.5/axis = 0.25× pixels (1080p 2.07→0.52 MPix) | [16] |
| Dual-DRS example | output at 1800p instead of 2160p ⇒ 69% of pixels for post passes | [6] |
| Redout shipped table | 80% scale covered 59% of track; 5.05% of frames CPU-bound at any resolution | [20] |
| Upscaler cost scale | selective DCC ≈100 µs on 1080p→4K FSR2 (Series X) | [9] |
| 8-bit feedback decay floor | ×0.97 fade stalls at ~10/255 in 8-bit; half-float or subtract 1/255 | [14] |

## Counter-evidence / tensions

1. **DrawnUI vs #3859** (F1): the "only unavoidable allocation is the final SKShader" claim and the issue report cannot both be literally complete — the issue (maintainer-filed, with code pointers) wins on mechanism; DrawnUI wins on *practice* (cache everything cacheable). OpenVJ should budget the residual per-`ToShader` cost, not assume zero.
2. **Viewport DRS (Unity) vs aliased RTs (Fuller):** Unity HDRP ships hardware DRS by viewport-rescale into max-size targets and cites faster clears [10]; Fuller warns viewport scaling leaves stale data on two edges, breaks OOB-read assumptions, and defeats full-target clear/compression optimizations [6]. Resolution: Fuller's hazards are shader-assumption bugs (fixable, and his own debug mode finds them); Unity's simplicity is real but Skia owns surface allocation in OpenVJ, so neither D3D12 aliasing nor viewport tricks are directly available — OpenVJ's separate fixed half-res target is the Skia-shaped equivalent.
3. **"Upscalers are free quality" vs Godot/NVIDIA reality:** on very slow GPUs FSR1/2 can cost more than the resolution reduction saves [16]; at 1× upscale FSR2 costs significantly for no gain [9]. A cheap bilinear blit is a defensible engineering choice on UHD 620 — the counter-evidence only bites on *quality* at 2× upscale (softness), not on perf.
4. **Offline profiling (Redout) vs purely online regulator:** Redout's per-segment table is unbeatable where content is fixed and predictable [20]; OpenVJ scenes are user-built graphs — no segment table exists. Online-only is forced; Fuller's confidence-weighted history [6][7] is the applicable form.
5. **Fuller's CPU-matching trick cuts both ways:** letting DRS *raise* resolution to consume CPU-overrun time [6 §9] can mask CPU inefficiency and punishes future CPU optimisations in user perception. OpenVJ's current design (degrade on CPU work-time, F-implications below) risks the mirror-image error: lowering resolution for a CPU-bound frame spends quality for zero speed.

## OpenVJ implications — is the auto-degrade design right or wrong?

Local design as found: `AutoDegradeController` — 4 tiers (Full → HalfRes → HalfResMaskQuarter (mask every 4th) → HalfRate (÷2 rate, mask every 8th)); step down after **3 consecutive** over-budget observations of rolling work-p95 (120-frame ring, report every 0.12 s fast-telemetry / 0.5 s otherwise, so ~0.36–1.5 s + ring lag); step up one tier after **5 s** continuously below 85% of budget; budget hard-coded 16.67 ms at construction in `RenderLoop`; resolution scale is binary 1.0/0.5; half-res renders the graph into a preallocated half-size texture and bilinear-blits up; **preview-only** (recording always full-res, ring reset on record toggle); UI/metrics excluded from the degrade path.

**Verdict: skeleton right, granularity and signal wrong in three specific, evidence-backed ways.**

Right (keep):
- Hysteresis shape matches every source: fast-ish down, slow up, one tier at a time, 0.85 headroom band ≈ Unity up/down durations [10] + Tempest headroom threshold [18]. 5 s/tier recovery is conservative but in-family; worst case full recovery ≈15 s.
- Quality ladder beyond resolution (mask decimation, then frame-rate) matches Fuller's "scale settings as well as resolution" [6] and attacks fixed costs that resolution scaling can't (F5/Redout CPU floor [20]).
- Preview-only degrade + fixed-res UI/recording matches the universal "never degrade the output/UI plane" rule [6][10][12].
- Preallocated half target (no per-frame alloc) matches the anti-reallocation rule [6][18].

Wrong / coarse (fix candidates, in impact order):
1. **Binary 1.0 → 0.5 scale cliff.** One step = 4× fewer pixels, 2.0× upscale — FSR "Performance"-class softness territory [9][16], below Unity's >50% guidance the moment it engages [10], with no intermediate rungs (0.85/0.75/0.67) that every shipped DRS uses [6][9][18]. Evidence says OpenVJ will spend most degraded time *over*-corrected (unnecessarily blurry) or oscillating around the cliff. Fix: 3–4 preallocated rungs (1.0/0.85/0.75/0.67, floor 0.5 only as last resort before HalfRate), same hysteresis.
2. **Signal is CPU wall work-time p95, not GPU critical-path time.** `FrameMetricsTracker` feeds `workP95` = elapsed `frameStart→renderEnd` on the CPU thread. Per [6][7][16][19], resolution scaling only pays when GPU-bound; a CPU-bound spike (graph rebuild, mask submit, GC) will halve resolution for no speedup and then take ≥5 s to recover. Fix: D3D12 timestamp queries (DIRECT queue, bottom-of-pipe) buffered frames-in-flight+1 [18][19], critical-path only [6]; if CPU > GPU, prefer mask/rate tiers before resolution tiers. (Caveat: Skia/Ganesh may not expose query readback on its queue — fallback is the current work-time but gated by a GPU-busy proxy; flag as implementation research, don't assume.)
3. **Budget is fixed 16.67 ms regardless of output fps.** At a 30 fps output target (spec's UHD 620 720p30 budget band is 20–28 ms), work-p95 of e.g. 24 ms is *in budget* for the frame yet trips the controller. Fix: derive budget from pacing fps (≈0.95 × frame time, Fuller's 16.0-in-16.6 [6], PC margin 15.8 [7]).
4. Secondary: down-trigger latency. 3 reports × (0.12–0.5 s) atop a 120-frame p95 ring means ~0.5–2 s to first degrade — too slow to prevent visible frame drops under sustained overload (Fuller's panic-mode argument [6]), yet the p95 ring rightly ignores single spikes. Fix shape: keep 3-window path for tier steps, add a fast path (e.g. p95 > 1.5× budget, or N consecutive emitted frames > 2× budget → immediate one-tier drop) plus Tempest-style "ignore next K frames" around known one-offs (scene load, prewarm draws) [18]. Add oscillation dampening: each up→down reversal doubles the recovery cooldown [18].

Adjacent (not auto-degrade per se, same evidence):
- `EffectCatalog.Prewarm` should draw each effect once offscreen (keep compiled instance; don't `Dispose`) — F2/F3 [3][15][17]. Spread across startup; pair-combination warming is unbounded, so warm singles + `core.merge` two-input shapes, accept remaining first-use hitches for exotic chains.
- `CompiledSkShader` caching is correct per DrawnUI [5] but cannot beat #3859's internal copies [1]; the only further lever is fewer `ToShader` calls: fuse pass chains into single SkSL trees where the graph allows (Skia assembles one program anyway [3]), and measure steady-state alloc/frame via the existing `FrameMetrics.AllocPerFrame` to size the residual before optimising blind.
- History ring: keep per-deck isolation; consider half-float ring targets (or epsilon-subtract fade) for feedback decks per [14]; accept trail reset on degrade transitions per [18] but note it in QA expectations.
- Bilinear blit at half scale is the right perf choice on UHD 620 [16]; if quality work is funded later, a CAS-style single-pass sharpen is the cheapest credible upgrade [8][12] — but test at exactly 50% scale against Unity's <50% CAS warning [10], and never budget FSR2 (needs motion/depth OpenVJ lacks [9]).

## Gaps

- No opened source covers Ganesh program-cache size/eviction or SkiaSharp 4.157-specific `ToShader` behaviour (issue #3859 describes current code; 4.157 binary not benchmarked here). The Apple Metal 4 compilation API and GPUOpen async-queues pages failed to fetch (excluded from count) — overlap evidence rests on NVIDIA + Fuller + MS timing instead.
- Unity sample repo page opened but code body didn't render in fetch — Unity numbers above rest on the HDRP docs page only.
- No OpenVJ-side GPU timestamp capability check was performed (`CopyQueueTimestampQueriesSupported`, Ganesh query exposure) — implication #2's fix feasibility is unverified on the target hardware.
- M5 1080p60 8–12 ms / UHD 620 720p30 20–28 ms budgets are from the task brief/spec; no external source in this lane validates those specific hardware numbers.
- Upscale-quality claims (FSR vs bilinear vs CAS at 2×) are vendor/doc qualitative guidance; no perceptual study was opened. Quality-ladder rung *values* (0.85/0.75/0.67) are interpolated from FSR/Unity/Tempest guidance, not measured on OpenVJ content.
- History-texture pixel format in production path was inferred (Rgba8-class) from slot allocation code (`TexturePixelFormat.Rgba8` for half target); ring format not fully traced — the 8-bit fade caveat [14] is conditional on that.
