# L4 — D3D12/DXGI Frame Pacing: flip model, tearing, waitable swapchain, VRR, cross-adapter

OpenVJ context: D3D12 swapchain via Vortice (`D3D12Swapchain.cs`: `FlipDiscard`, 3 buffers, own per-buffer fence in `AcquireBackBuffer`, `Present(1,None)` preview by default, `Present(0,ALLOW_TEARING)` only when requested **and** `IDXGIFactory5::CheckFeatureSupport(DXGI_FEATURE_PRESENT_ALLOW_TEARING)` passes), Skia `GRContext` on D3D12, `SystemFramePacer`/`HighResFramePacer`. Known measurement: tearing did not help the measured 4K120 scene — bottleneck was frame production (~8.7 ms CPU vs ~2.6 ms GPU), not vblank; cross-adapter present cost +1–2.5 ms.

**Distinct opened URLs: 22** (websearch → webfetch, counted only on successful open).

## Sources

| # | Title | URL |
|---|---|---|
| S1 | For best performance, use DXGI flip model (MS) | https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/for-best-performance--use-dxgi-flip-model |
| S2 | Swap Chains — D3D12 (MS) | https://learn.microsoft.com/en-us/windows/win32/direct3d12/swap-chains |
| S3 | Reduce latency with DXGI 1.3 swap chains (MS) | https://learn.microsoft.com/en-us/windows/uwp/gaming/reduce-latency-with-dxgi-1-3-swap-chains |
| S4 | Variable refresh rate displays (MS) | https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/variable-refresh-rate-displays |
| S5 | DXGI_PRESENT constants (MS) | https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/dxgi-present |
| S6 | DXGI_SWAP_EFFECT (MS) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ne-dxgi-dxgi_swap_effect |
| S7 | IDXGISwapChain::Present (MS) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-present |
| S8 | DXGI_FEATURE enum (MS) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_5/ne-dxgi1_5-dxgi_feature |
| S9 | IDXGISwapChain2::SetMaximumFrameLatency (MS) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_3/nf-dxgi1_3-idxgiswapchain2-setmaximumframelatency |
| S10 | IDXGISwapChain2::GetFrameLatencyWaitableObject (MS) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_3/nf-dxgi1_3-idxgiswapchain2-getframelatencywaitableobject |
| S11 | IDXGISwapChain1::Present1 (MS) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgiswapchain1-present1 |
| S12 | Waiting on an event when rendering is unnecessary / occlusion (MS) | https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/waiting-when-occluded |
| S13 | Supporting Cross-Adapter Resource Scan-Out, CASO (MS drivers) | https://learn.microsoft.com/en-us/windows-hardware/drivers/display/supporting-caso |
| S14 | Multi-adapter systems — D3D12 (MS) | https://learn.microsoft.com/en-us/windows/win32/direct3d12/multi-engine |
| S15 | Improving performance with multiple swap chains per device (MS) | https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/dxgi-multiple-swap-chains |
| S16 | Hardware Flip Queue (MS drivers) | https://learn.microsoft.com/en-us/windows-hardware/drivers/display/hardware-flip-queue |
| S17 | DXGI flip model / frame synchronization & glitch recovery (MS) | https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/dxgi-flip-model |
| S18 | Present Latency, DWM and Waitable Swapchains — Jack M. (2018, PresentMon/Intel-tool captures) | https://jackmin.home.blog/2018/12/14/swapchains-present-and-present-latency/ |
| S19 | DWM, DXGI, swap chains, latency, throughput and you — D. Pandza (2017) | https://natillum.com/en/article/16/dwm,-dxgi,-swap-chains,-latency,-throughput-and-you |
| S20 | Swapchains and frame pacing — R. Levien (2021) | https://raphlinus.github.io/ui/graphics/gpu/2021/10/22/swapchain-frame-pacing.html |
| S21 | IDXGIFactory5::CheckFeatureSupport (MS) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_5/nf-dxgi1_5-idxgifactory5-checkfeaturesupport |
| S22 | IDXGISwapChain::GetFrameStatistics (MS) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-getframestatistics |

## Findings

### 1. Flip model is mandatory on D3D12 and is the latency foundation; blt is a copy tax

D3D12 supports only `FLIP_SEQUENTIAL`/`FLIP_DISCARD` [S2][S6]. In blt, every `Present` copies the back buffer into a DWM redirection surface (extra Read+Write); in flip, back buffers are shared with DWM and composed directly, no copy [S6][S17][S1]. Microsoft: blt "could result in visible tearing on hybrid GPUs" pre-April-2018 fix, and the fix's extra work at high res/high framerate (e.g. 4K) hurts — flip avoids it [S1]. `FLIP_DISCARD` additionally enables reverse-composition DirectFlip (DWM scribbles overlay content onto the app buffer instead of copying) [S1][S6]; `FLIP_SEQUENTIAL` preserves buffer contents across presents [S6]. OpenVJ already uses `FlipDiscard`×3 in `D3D12Swapchain.Initialize` — correct choice, nothing to change. Buffer count 2–16 recommended "to prevent a performance penalty from waiting on DWM to release the previous buffer" [S17]; 3 is the sweet spot for OpenVJ's two-consumers-per-device case (see §7).

### 2. Composed flip costs ≥1 full frame interval; Independent Flip removes the compositor frame

Composed path: frame ready at 3 ms → DWM picks it up at next vblank (17 ms), composites (~1 ms), flips at following vblank (34 ms) ⇒ ~31 ms added at 60 Hz [S18]. WoW DX12 windowed composed: ~24.35 ms present latency at ~144 fps on a 60 Hz panel ≈ render 6.93 ms + 16.67 ms interval [S18]; Overwatch borderless composed: 28–40 ms [S18]. Minimum DWM penalty ≈ 1 interval, usually slightly more [S18][S19]. When the window covers the screen with matching buffers, DirectFlip/Independent Flip bypasses DWM composition entirely; with the waitable object, "down to 1 frame of latency on recent Windows, graceful fallback to minimum when composed" [S1] (older Win10 AU had a 2-frame floor, fixed in Fall Creators' Update [S1]). Present statistics in windowed flip mode let the app detect missed intervals/glitches and skip frames (`SYNC` 0 discards, `DXGI_PRESENT_RESTART` discards all queued) [S17][S22]. **Pacer implication:** `GetFrameStatistics` (`PresentRefreshCount` vs `SyncRefreshCount`) is the ground truth for whether `SystemFramePacer`'s chosen rate is actually landing on vblanks — but stats are "not reliable in many multiple-monitor scenarios" and may need `DwmFlush` on HW-flip-queue systems [S22].

### 3. `PRESENT_ALLOW_TEARING` — exact conditions, and what it actually buys

Conditions (violating any ⇒ `DXGI_ERROR_INVALID_CALL`) [S5][S4]:
- Swapchain created/`ResizeBuffers` with `DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING` — same flag must be passed to `ResizeBuffers` as to `Present` [S4];
- `SyncInterval == 0` only [S4][S5];
- **Windowed / borderless only — never fullscreen-exclusive** (`SetFullscreenState(TRUE)`); use borderless + `MakeWindowAssociation(NO_ALT_ENTER)` [S5];
- Support verified at runtime via `IDXGIFactory5::CheckFeatureSupport(DXGI_FEATURE_PRESENT_ALLOW_TEARING)` [S8][S21][S4]; feature = "display supports tearing, a requirement of VRR displays" [S8].

What it buys: bypasses compositor vsync → "lowest present-to-display latency" [S2]; "even lower latency than the waitable object, even in a window on systems with MPO support" [S1]. In True Immediate Independent Flip, `MsUntilDisplayed == MsUntilRenderComplete` — latency collapses to render time itself, the architectural minimum [S18]. Microsoft's sample guidance: "always pass this tearing flag when using sync interval 0 if tearing is supported and the app is windowed" [S4] — **but that guidance is game-input-latency-centric** (see counter-evidence).

OpenVJ correlation: current code (`Present(0, AllowTearing)` + pacer-owned rate) matches the contract exactly, including the feature probe. The measured non-win is exactly what theory predicts when production (8.7 ms CPU) dominates: tearing removes a vblank *wait*, it cannot remove production time; at a pacer-capped 120 fps on a ≥120 Hz panel the vblank wait was already ≈0–8.3 ms and largely overlapped, so gain ≈ noise.

### 4. Present-queue latency: frame latency is the dominant, controllable term

Without a waitable object, `Present` blocks until a prior frame is displayed, then queues — the loop settles into "waiting almost a full extra frame" of staleness [S3]. Default device max latency = 3 ⇒ baseline input latency >50 ms (>66 ms once blocking `Present` re-queues each frame), before 60–80 ms display-transmission latency [S19] (2017 figures, directionally still valid). `SetMaximumFrameLatency` (per-swapchain, waitable-only; default 1; else `DXGI_ERROR_INVALID_CALL`) [S9][S3] is the knob: 1 = least latency, least CPU–GPU parallelism; 2 = needed when CPU <16.7 ms and GPU <16.7 ms individually but CPU+GPU >16.7 ms — without it 60 fps is unreachable [S3]. D3D12 docs warn the symmetric bug: `Present(1,0)` without a fence lets the CPU run ahead unboundedly, building queue latency; always cap frames-in-flight (typically buffers−1) [S2]. OpenVJ's per-buffer fence in `AcquireBackBuffer` already caps in-flight frames at buffer count — functionally equivalent protection, simpler than adopting both mechanisms.

### 5. Waitable swapchain: wins latency, can halve throughput (counter-evidence core)

Mechanism: create with `FRAME_LATENCY_WAITABLE_OBJECT` (flag **cannot** be added/removed at `ResizeBuffers` [S3]), `SetMaximumFrameLatency`, then `WaitForSingleObjectEx(GetFrameLatencyWaitableObject())` **before rendering every frame, including the first** [S3][S10]. Waiting on the swapchain instead of blocking in `Present` means input is sampled fresh just before render — in vsync'd cases where CPU+GPU <16.67 ms, latency drops with *zero* fps loss [S18].

Backfire (measured, Intel tool captures [S18]):
- MaxLatency=1 serializes CPU→GPU: CPU 102 fps + GPU 77 fps ⇒ **45 fps total**; you trade throughput for latency.
- If CPU+GPU slightly exceeds one interval, a frame barely misses vblank ⇒ displayed 2 intervals ⇒ **effective 30 fps from 76 fps GPU / 170 fps CPU**, and present latency *doubles* — the opposite of the intent. MaxLatency=2 restores throughput at the cost of +1 queued frame of latency.
- Conclusion from captures: "waitable with latency 2 behaves at worst as good as no waitable; latency 1 is better only if the machine renders much faster than refresh; with tearing/VRR off-vsync it is unnecessary" [S18].
- MS concurs on the parallelism cost and the 16.7 ms sum rule [S3], and notes sleeping on the wait saves power (mobile) [S3][S20].

**OpenVJ risk:** Skia `GRContext` flush + Vortice queue submit + OpenVJ's own fence already serialize production; adding a MaxLatency=1 waitable wait on top would double-serialize the 8.7 ms CPU path and invite the half-rate cliff at 120 fps (8.33 ms budget < 8.7 ms CPU ⇒ guaranteed miss ⇒ 60 fps). If ever adopted: MaxLatency=2, and only after production < ~½ interval.

### 6. VRR: tearing is a *requirement*, not an optimization — and it changes the pacer math

VRR (G-Sync/FreeSync via DXGI flip) requires `ALLOW_TEARING` + sync 0 [S4][S7]; the panel refreshes at present rate within its VRR range, so pacer quantization should target *frame-time stability*, not refresh divisors. Benefits: no vblank wait, no judder from divisor mismatch, missed deadline costs one frame-time not one refresh interval [S20] (idealized VRR). Costs/edges: below the panel's minimum VRR rate (commonly ~40–48 Hz) behavior falls back (LFC or stutter) — a 30 fps pacer target on a VRR panel may sit under the floor; tearing flag with vsync-interval presentations is invalid [S5]; and "disabling vsync does not necessarily uncap" if other throttles (e.g. `CompositionTarget::Rendering`) exist [S4] — OpenVJ's equivalent throttle is `SystemFramePacer` itself, which must own the rate when tearing is on (as it does today).

### 7. Multi-adapter / cross-adapter and multiple swapchains per device — OpenVJ's real tax

- **Cross-adapter present (pre-CASO):** render on dGPU → copy1 to cross-adapter resource → copy2 to iGPU display adapter → scanout. Two full-frame copies "limit performance, especially for low-latency apps" [S13]. **CASO (WDDM 2.9+/Win11, Tier-3 `CrossAdapterResourceScanout`):** one copy, scanout directly from the cross-adapter surface ⇒ reduced bandwidth/power/latency [S13]. HybridIntegrated drivers must declare Tier 3 from WDDM 3.0 [S13].
- Derived arithmetic (not a source claim): 4K RGBA8 = 3840×2160×4 B = 33.18 MB/frame; at 120 fps one copy ≈ 3.98 GB/s, the pre-CASO two-copy path ≈ 7.96 GB/s of extra traffic — consistent with OpenVJ's measured +1–2.5 ms cross-adapter present penalty and with MS's advice to present a *lower-resolution* swapchain when it isn't the primary interaction surface [S1].
- **Multiple swapchains, one device (OpenVJ preview + monitor outputs!):** device-level `SetMaximumFrameLatency` is per-device, not per-chain — with 2 presents/frame across chains, latency must be ≥2, never 1, or presents miss intended vsync [S15]. Queued presents must stay < buffer count of the smallest chain; simultaneous multi-target rendering with 2-buffer chains cannot hit the same vsync (off by one interval) — MS recommends ≥3 buffers for that pattern [S15]. OpenVJ's 3-buffer choice already satisfies this; but if a waitable object is ever added, it must be per-swapchain (`IDXGISwapChain2`) not device-level, and latency budget split across preview+monitor chains [S3][S15].
- MPO: only 3–4 hardware overlays exist; overlay engagement is compositor-heuristic and invisible to the app except via PresentMon — transitions between overlay/composed can jank [S20][S1]. A second-monitor program output may silently lose Independent Flip when the preview window is also fullscreen-ish.

### 8. Occlusion, pacer quantization, and the hardware flip queue

- **Occlusion:** `Present` returns `DXGI_STATUS_OCCLUDED`; `DXGI_PRESENT_TEST` is *only* for detecting exit from idle ("do not use to determine when to switch to idle") [S5][S7]. Proper idle: `RegisterOcclusionStatusWindow/Event` — OS signals when monitors off / session disconnected / other desktop; waiting instead of rendering saves power [S12]. OpenVJ's `CheckOccluded()` via `Present(TEST)` matches the exit-probe use; the gap is proactively sleeping on the occlusion event instead of polling (minor, preview is rarely occluded in kiosk use).
- **Quantization:** with vsync on, effective rates quantize to refresh divisors; mixed 16.6/33.3 ms display durations look worse than a steady 30 [S20][S19]. Rule for `SystemFramePacer`: choose pacer rates that divide the panel refresh (30/60/120 on 120 Hz; on 144 Hz, 120 is *not* a divisor — Present(1) will quantize to 72/144 patterns or judder). Triple-buffering-style unthrottled production adds uniform [0, interval) jitter and wasted discarded frames/power/thermal [S20] — the exact waste `Present(0)` flip mode commits by design: sync-0 frames discard queued predecessors [S7][S11].
- **Hardware flip queue (WDDM 3.0):** display controller queues multiple future flips; removes the CPU roundtrip that could miss vblank when GPU finishes just before it, and lets CPU sleep across vblanks [S16]. OS subtracts ½ interval from target flip times as glitch guard [S16]. Transparent to apps — another reason production headroom, not present flags, is the lever.

## Quantitative summary (ms)

| Quantity | Value | Source |
|---|---|---|
| Frame interval 60 / 120 / 144 / 240 Hz | 16.67 / 8.33 / 6.94 / 4.17 | arithmetic; [S18][S19] |
| Composed DWM added latency (min) | ≥1 interval (+pickup phase) | [S18][S19] |
| Composed example: ready 3 ms → on screen | 34 ms (~31 ms added) | [S18] |
| WoW DX12 composed @144 fps, 60 Hz panel | ~24.35 ms (6.93 render + 16.67) | [S18] |
| Overwatch borderless composed | 28–40 ms | [S18] |
| True Immediate Independent Flip latency | = render-complete time (minimum possible) | [S18] |
| Independent Flip + waitable, modern Windows | 1 frame (2 pre-Fall-Creators) | [S1] |
| Default max latency 3 ⇒ baseline input latency | >50 ms; >66 ms with blocking Present | [S19] |
| Waitable MaxLatency1 serialization example | 102 CPU / 77 GPU fps → 45 fps | [S18] |
| Waitable MaxLatency1 missed-vblank cliff | 170 CPU / 76 GPU → 30 fps, latency ×2 | [S18] |
| 60 fps feasibility rule | CPU<16.7 ∧ GPU<16.7 ∧ sum>16.7 ⇒ need latency 2 | [S3] |
| Sync-0 flip queue example A3 B0 C0 D1 E0 | A shown 1 interval, B/C discarded, D 1, E until next | [S7][S11] |
| Cross-adapter 4K120 traffic | 33.18 MB/frame; ~3.98 GB/s/copy, ~7.96 GB/s two-copy (derived) | [S13] + arithmetic |
| OpenVJ measured (given) | CPU ~8.7 ms vs GPU ~2.6 ms @4K120; cross-adapter +1–2.5 ms | task brief |

## Counter-evidence — when tearing hurts / when waitable backfires

**Tearing hurts:**
1. **Audience-visible program output.** MS's "always tearing at sync 0" [S4] optimizes game input latency. For a VJ, a tear line *is* content corruption on the projector/broadcast feed — horizontal pans during a mid-scanout flip. The preview window tolerates it; the program/monitor output generally does not.
2. **Production-bound scenes (OpenVJ's measured case).** Tearing removes queue/vblank wait only; with 8.7 ms CPU production at 120 fps target (8.33 ms budget) there is no wait to remove — measured intervals unchanged [task brief; mechanism S3][S18].
3. **Pacer rate < refresh with vsync available.** At 30/60 pacer on a 120 Hz panel, vsync quantization is clean; tearing discards queued flip frames (sync-0 semantics [S7]) — wasted GPU work, power, thermal [S20].
4. **Composed (non-Independent-Flip) windows.** Without DirectFlip/MPO engagement the tear path may not even engage; overlay availability is opportunistic (3–4 planes) and can flap [S20][S1].
5. **Invalid-call risk:** any sync≠0, FSE, or missing creation flag ⇒ `DXGI_ERROR_INVALID_CALL` [S5] — must be gated exactly as OpenVJ does.

**Waitable swapchain backfires:**
1. MaxLatency=1 + CPU/GPU sum ≳ interval ⇒ half-rate cliff (30 fps from 76/170 fps hardware) and doubled latency [S18] — OpenVJ at 4K120 (CPU 8.7 > 8.33 ms) is in the cliff zone today.
2. Serializes already-serial Skia submit path; reduces CPU–GPU overlap [S3][S18].
3. Flag is immutable across `ResizeBuffers` [S3] — a mid-session tearing/waitable toggle needs swapchain recreation, not a resize.
4. With tearing enabled, waitable is redundant: True Immediate already minimizes latency [S18][S1].

## OpenVJ implications

1. **Keep tearing OFF by default** (current `allowTearing=false` default + checkbox in `docs/settings-and-recording.md` is correct). Enable per-output only when **all** hold: (a) `CheckFeatureSupport` true [S21], (b) windowed/borderless preview (never FSE) [S5], (c) measured Present/vblank-wait dominates production (i.e. CPU+GPU ≪ interval with headroom), or panel is VRR and operator opted in [S4], (d) output is preview/operator-facing, not the audience program feed.
2. **Keep `SystemFramePacer` as rate owner when tearing is on** — matches MS's "uncap requires removing other throttles" caveat inverted: the pacer is the intended throttle [S4]; quantize pacer choices to divisors of the *actual* panel refresh (query output refresh; warn when 120 pacer meets 144 Hz panel) [S20]. On VRR panels, prefer divisor-free stable frame times and avoid dropping below the panel VRR floor [S4][S20].
3. **Do not adopt waitable-object now.** OpenVJ's own fence caps in-flight frames [S2]; revisit only if production CPU falls below ~½ interval at target rate, and then with MaxLatency=2 [S3][S18]. If adopted: per-swapchain latency split across preview+monitor chains (≥2 total presents/frame) [S15], wait before first frame [S10].
4. **Cross-adapter is the bigger lever than tearing:** prefer CASO-capable paths (Win11/WDDM2.9+, render and present on same adapter where possible) [S13]; for secondary/preview surfaces consider reduced swapchain resolution to cut copy bandwidth [S1]. Validate with PresentMon presentation mode (Composed vs Independent Flip) before tuning flags [S1][S18].
5. **Telemetry:** surface `GetFrameStatistics` glitch count (expected vs actual `PresentRefreshCount`) in HUD/metrics alongside existing `AcquireWaitAvgMs`/`PresentAvgMs`; note multi-monitor unreliability [S22][S17]. Poll `DXGI_STATUS_OCCLUDED` handling is already correct; occlusion-event sleep is optional polish [S12].
6. **Two-output pacing:** preview `Present(1)` + monitor sync-0 on the same device share the device frame-latency budget [S15]; keep 3 buffers [S15] and don't set any device-level latency to 1.

## Gaps

- No Bloch/PresentMon capture in sources proving ALLOW_TEARING engagement (True Immediate) on OpenVJ's specific child-HWND preview (child windows may not qualify for Independent Flip — untested).
- Vortice projection completeness for `GetFrameLatencyWaitableObject`/`SetMaximumFrameLatency`/`GetFrameStatistics` not verified against the pinned Vortice version (web sources are Microsoft C++ docs).
- VRR minimum-rate/LFC thresholds are panel-specific; no source quantifies OpenVJ target panels.
- CASO engagement depends on driver Tier-3 declaration per adapter pair [S13] — not queryable from app-level docs opened; needs runtime probe on target laptop (dGPU render + iGPU panel).
- MS guidance conflict (games: always tearing at sync 0 [S4]) vs VJ content-correctness not addressed by any source — resolved here by output role (preview vs program), flagged as judgment, not sourced fact.

## Direct answer

**Yes — keep tearing off by default.** Theory ([S3][S18]) and OpenVJ's own 4K120 measurement agree: when frame production (~8.7 ms CPU) is the bottleneck, vblank bypass buys ~nothing, while costing a visible tear artifact on program output and inviting discarded-frame waste. Keep it as an opt-in, pacer-owned, feature-gated mode for latency-critical preview use and VRR panels.
