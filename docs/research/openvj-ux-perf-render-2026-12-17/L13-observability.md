# L13 — Performance observability for realtime GPU apps (OpenVJ)

Date: 2026-12-17 · Lane L13 · Scope: `FrameMetricsTracker`, F10 metrics
window, status-bar HUD, allocation probe. Hardware targets in spec: Apple
M5 1080p60 ≈ 8–12 ms/frame, Intel UHD 620 720p30 ≈ 20–28 ms/frame — neither
benchmarked on real target hardware to date (project brief).

**Method.** `websearch` across six themes (percentile pitfalls, PIX/ETW/D3D12
capture, dotnet-trace/EventPipe allocations, frame-time CI regression +
golden frames, live-operator HUD design, thermal throttling), then
`webfetch` **opened** the 18–22 distinct sources in §2. Search-result
snippets were not counted; every `[S#]` below was opened. Local evidence was
read directly: `FrameMetricsTracker.cs`, `RenderLoop.cs` (metrics snapshot,
pacer, e2p), `MetricsWindow.cs`, `MainWindow.axaml.cs:1324-1410`
(`BuildMetricsReport`/`FormatMetrics`), `AllocationProbe.cs`,
`AutoDegradeController.cs`.

---

## 1. Executive answer

OpenVJ's in-app counters are a good **CPU-submit + pacing** dashboard and a
poor **GPU/display** dashboard. They can answer "is the render thread
submitting inside the interval, and is the pacer late?" They cannot answer
the questions an operator actually loses a show over: *Is the GPU saturated
or starved? Did the frame reach the screen? Why did it get slow at minute
40 (thermal/power)? Which pass/effect ate the frame?* None of those four
signals is measured today. The fix is mostly additive and cheap: one D3D12
timestamp query heap, percentiles computed the way benchmark tools define
them (named, time-aware, plus "% over budget"), per-frame CSV export, and a
HUD reduced to health-vs-budget. PIX/PresentMon/dotnet-trace already exist
for the deep dives — OpenVJ needs the hooks (PIX events, an EventSource,
documented repro steps), not new profilers.

---

## 2. Sources opened (22)

| # | Source | Used for |
|---|---|---|
| S1 | Google SRE Book, *Service Level Objectives* — https://sre.google/sre-book/service-level-objectives | Distributions vs averages; handful of SLIs |
| S2 | Microsoft Azure Well-Architected, *Monitoring workload performance* — https://learn.microsoft.com/en-us/azure/well-architected/performance-efficiency/monitoring | Percentile alerting, baselines, health-model alerts |
| S3 | CapFrameX, *Explanation of different performance metrics* — https://www.capframex.com/blog/post/Explanation%20of%20different%20performance%20metrics | Frame-count vs time-weighted percentiles, 1% low definitions |
| S4 | NVIDIA, *Using Nsight Systems for Fixing Stutters in Games* — https://developer.nvidia.com/blog/using-nsight-systems-for-fixing-stutters-in-games/ | CPU vs GPU frame duration, stutter frames, Frame Health |
| S5 | NVIDIA, *Understanding and Measuring PC Latency* — https://developer.nvidia.com/blog/understanding-and-measuring-pc-latency/ | I2FS+FS2P+P2D decomposition, dropped-frame correction |
| S6 | Microsoft PIX, *Collect timing data in GPU Captures* — https://learn.microsoft.com/en-us/windows/pix/gpu-captures/collect-timing-data | TOP→EOP vs EOP→EOP, replay distortion |
| S7 | Microsoft PIX, *Profile the CPU and GPU with timing captures* — https://learn.microsoft.com/en-us/windows/win32/direct3dtools/pix/articles/timing-captures/pix-timing-captures | Budgets/Metrics/Comparison, circular captures, SysMon counters |
| S8 | Microsoft, *WinPixEventRuntime overview* — https://learn.microsoft.com/en-us/windows/pix/winpixeventruntime/winpixeventruntime-overview | CPU/GPU PIX events, compile-out in Release |
| S9 | microsoft/PixEvents (GitHub) — https://github.com/microsoft/PixEvents | ETW batching, no `sprintf` in-process, decoder |
| S10 | Microsoft, *About GPUView* — https://learn.microsoft.com/en-us/windows-hardware/drivers/display/using-gpuview | ETW traces, admin, 30–60 s repro, trace size |
| S11 | Microsoft, *Timing (Direct3D 12)* — https://learn.microsoft.com/en-us/windows/win32/direct3d12/timing | Timestamp frequency/calibration, bottom-of-pipe, stable power |
| S12 | Microsoft, *DXGI_FRAME_STATISTICS* — https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ns-dxgi-dxgi_frame_statistics | PresentCount/PresentRefreshCount glitch detection |
| S13 | GameTechDev/PresentMon (GitHub) — https://github.com/GameTechDev/PresentMon | ETW frame analysis, CPU/GPU/display metrics, vendor telemetry service, CSV |
| S14 | Microsoft, *dotnet-trace* — https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-trace | Profiles, GC allocation-sampling keywords, ~1000 Hz thread sampling |
| S15 | Microsoft, *EventPipe overview* — https://learn.microsoft.com/en-us/dotnet/core/diagnostics/eventpipe | Managed-only scope, no admin same-user, vs ETW |
| S16 | Microsoft, *dotnet-counters* — https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-counters | GC collections/pause/heap, alloc rate, lock contention |
| S17 | Microsoft, *Measure performance using EventCounters* — https://learn.microsoft.com/en-us/dotnet/core/diagnostics/event-counter-perf | Aggregate in-process, report periodically |
| S18 | giltene/HdrHistogram (GitHub) — https://github.com/giltene/HdrHistogram | Bounded-error mergeable histograms, coordinated omission |
| S19 | OBS Project, *Encoding Performance Troubleshooting* — https://obsproject.com/kb/encoding-performance-troubleshooting | GPU headroom for compositing, leave capacity for other GPU work |
| S20 | NVIDIA NVML, *NvmlClocksEventReasons* — https://docs.nvidia.com/deploy/nvml-api/api/group__nvmlClocksEventReasons.html | SW/HW thermal slowdown, power cap, board limit bits |
| S21 | Microsoft, *Thermal management in Windows* — https://learn.microsoft.com/en-us/windows-hardware/design/device-experiences/thermal-management-in-windows | Passive cooling = throttle clock/voltage; diagnosability principle |
| S22 | google/filament `test/renderdiff` (GitHub) — https://github.com/google/filament/blob/main/test/renderdiff/README.md | Golden-image CI: per-platform goldens, same-host rule, pinned rasterizer |

---

## 3. Findings

### 3.1 Percentiles, means, and what "p95" hides

**F1 — Averages lie about tails; distributions are the SLI.** Google SRE:
"most metrics are better thought of as *distributions* rather than
averages… although a typical request is served in about 50 ms, 5% of
requests are 20 times slower! Monitoring and alerting based only on the
average latency would show no change" [S1]. Azure states the same rule
prescriptively: measure with p50/p95/p99, "not averages. Averages can be
misleading" [S2]. For frame times the tail *is* the user experience — a
60 fps average with periodic 100 ms frames is a slideshow with good
statistics.

**F2 — Frame percentiles count frames, not time.** CapFrameX's central
warning: a percentile over N frames says "99% of *frames* were above X fps",
not "99% of *time*". Worked example from the source: a 20 s capture at P1 =
45 fps whose ignored worst 1% contains four 500 ms outliers spend ≥10% of
wall time below 45 fps — "4 times of half a second without any moving
image" [S3]. OpenVJ's 120-sample ring has the same property, amplified:
at 60 fps the ring spans 2 s and p95 **discards the 6 worst frames by
construction**; those 6 could be 6×500 ms = 3 s of frozen output inside a
2 s window and p95 would not move. Long frames are under-represented
exactly when they hurt most.

**F3 — "1% low" is three different metrics wearing one name.** CapFrameX
documents: (a) percentile boundary (stable, ignores outliers), (b) mean of
the slowest 1% (every outlier counts, always ≤ P1), (c) time-integral
("above X fps 99% of the *time*" — slow frames accumulated until they sum
to 1% of total time), plus interpolation differences up to ~0.5 fps on
identical raw data [S3]. It also warns P0.1 needs >1000 frames or it is
2–3 frames of noise. Any OpenVJ number named "p95" must state: over what
window, frame-count or time-weighted, which interpolation. Today the F10
window states none of these (§5, C2).

**F4 — Closed-loop sampling omits the stall (coordinated omission).**
HdrHistogram's canonical example: sampled every 10 ms, perfect (1 ms) for
100 s, then a 100 s pause recorded as one sample — raw histogram shows
~99.99% ≤1 ms; corrected for the missing samples only ~50% are [S18].
OpenVJ has a structural analogue: `frameStart` is taken *after*
`ApplyOutputPacing()` (`RenderLoop.cs:655-656`), and the frame/work rings
record only frames that were produced. A GPU stall that delays the loop
produces *fewer samples*, not worse samples; the missed frame slots never
enter the distribution. The pacer-lateness ring partially compensates
(it is measured against the scheduled due time, `RenderLoop.cs:1333-1345`)
— the frame/work rings do not. Correct recording anchors each sample to
its **scheduled** start, and a stall should backfill the omitted slots
(the `recordValueWithExpectedInterval` idea [S18]).

**F5 — Mergeable bounded-error histograms beat re-sorting rings.**
HdrHistogram: 3 significant digits over 1 µs–1 h keeps ≤0.1% error, fixed
~185 KB footprint, no allocation in the record path, histograms are
additive so per-thread/per-window snapshots merge after the fact [S18].
OpenVJ currently copies+sorts 120 doubles twice and 600 doubles up to
three times per report (`FrameMetricsTracker.cs:98-109`,
`RenderLoop.cs:1509-1525`). At 0.12–0.5 s cadence that is negligible
*compute*, but the design cannot produce a session histogram, a
before/after comparison, or p99.9 — the ring forgets everything older
than 2 s (§5, C3).

### 3.2 CPU time ≠ GPU time ≠ displayed time

**F6 — The single most important missing split is CPU-busy vs GPU-busy.**
PresentMon's whole value proposition is per-frame CPU/GPU/display
durations *and latencies* from ETW, plus a service adding vendor
telemetry (power, temperature, utilisation) [S13]. Nsight Systems makes
the same cut visually: CPU frame duration (end-of-Present to
end-of-Present) vs GPU frame duration (first command start to last
command end), slow frames > target highlighted, stutter frames (≫
neighbours) flagged separately, and a Frame Health row of accumulated
CPU time in stutter-prone API calls [S4]. Its case study: a
`vkCreateRayTracingPipelinesNV` call costing 30.8 ms CPU in one frame —
invisible in any average, found because the tool separates the two
clocks [S4]. OpenVJ's "work" is `frameStart → renderEndTimestamp`, where
`renderEndTimestamp` is stamped **before** `Present`
(`RenderLoop.cs:720-728`) and GPU work is asynchronous submit: work p95
is CPU submit time. A GPU-bound UHD 620 frame whose submit is fast but
whose execution queues behind the previous frame shows up only as a
growing `acquire` *average* — and means hide tails (F1). OBS's docs make
the operational version of the same point: compositing needs GPU time
even with a hardware encoder, and a GPU at full throttle leaves nothing
for the compositor [S19].

**F7 — D3D12 can measure GPU time in-process; the caveats are known.**
`ID3D12CommandQueue::GetTimestampFrequency` gives ticks/sec per queue;
timestamps are bottom-of-pipe (sampled when preceding work finishes);
`GetClockCalibration` correlates GPU ticks with QPC; results must be
divided using floating point (`ticks / (double)Frequency`); GPU clocks
can stop ticking when idle on some hardware, which is what
`SetStablePowerState` (dev only) guards against [S11]. Direct/compute
queues always support timestamp queries; copy queues optionally
(`CopyQueueTimestampQueriesSupported`) [S11]. That is enough to add
per-pass GPU ms (resolve a small query heap a few frames delayed) without
any profiler attached.

**F8 — External ETW capture is the ground truth for "displayed".**
GPUView reads `.etl` traces containing context switches, all GPU command
submissions, driver start/end times and vsync intervals; capture needs
admin, a 30 s–1 min repro, and produces files of several hundred MB;
`Log m` trades detail for size [S10]. PresentMon needs the *Performance
Log Users* group for full process info, and warns GPU metrics are
~0.5 ms late/large when Hardware-Accelerated GPU Scheduling is on [S13].
PIX GPU Captures replay one frame's D3D12 calls and report TOP→EOP
(exec duration, inflated by contention) vs EOP→EOP (can be 0 for work
finished in parallel); async-compute overlap is *not* replayed in
parallel, so totals read long while parts read short — use a Timing
Capture for overlap [S6]. Timing Captures add sequential/circular modes
(circular = overnight lab runs), Budgets layouts ("define the
performance targets… for different hardware specifications"), Metrics
and statistical Comparison views, and SysMon counters including
MsBetweenPresents and MsUntilRenderComplete [S7]. Instrumentation is
`PIXBeginEvent` with/without a D3D12 context; the runtime batches ETW
blocks and does no `sprintf` in-process, so overhead is designed to be
near-zero, and calls compile out unless `USE_PIX`/`DBG`/`_DEBUG`/
`PROFILE` is defined [S8][S9]. Practical consequence for OpenVJ: wrap
passes in PIX events in a PROFILE flavour and document a 1-minute
PIX/PresentMon repro in the F10 window — today there is no per-pass
attribution path at all.

**F9 — "e2p" currently measures to Present() returning, not to a pixel.**
NVIDIA's PC-latency decomposition is the model: PCL = avg
input-to-frame-start + frame-start-to-present + **present-to-displayed**;
the last term is PresentMon's `msUntilDisplayed`, and dropped frames
must be excluded/corrected (their example: 2.5 + 5 + 4.5 = 12 ms when
the tagged frame and its successor are dropped on a 60 Hz display) [S5].
DXGI's own glitch detector is the same idea in-process:
`PresentCount` vs `PresentRefreshCount` divergence means a glitch;
flip-model only, and `SyncGPUTime` is reserved-always-0 [S12]. OpenVJ
stamps `_lastEventToPixelMs` right after the Present calls return
(`RenderLoop.cs:727-728`) and then holds the last value indefinitely —
so "e2p 4.1 ms" is really "command→submit", and can be arbitrarily
stale. The name promises the one quantity the pipeline does not measure.

### 3.3 Managed allocations in the hot loop

**F10 — Thread-local byte counters see one thread and no pauses.**
`FrameMetricsTracker` samples `GC.GetAllocatedBytesForCurrentThread()`
on the render thread only (`FrameMetricsTracker.cs:77-80`); decoder,
inference, mask, UI and encoder-queue threads are invisible, and bytes
say nothing about *when* a GC pause lands inside a frame. `dotnet-counters`
exposes exactly the missing process-level signals over EventPipe:
allocation rate, Gen0/1/2 collection counts, GC pause time, heap size
per generation, lock contention count, CPU usage [S16]. `dotnet-trace`
profiles: default `dotnet-common` + `dotnet-sampled-thread-time`
(~1000 Hz stack sampling, tunable); `gc-verbose` samples allocations;
`gc-collect` is GC events only at very low overhead; allocation
sampling keywords (`gcsampledobjectallocationhigh/low`,
`allocationsampling`) exist but are the expensive option [S14].
EventPipe's hard limit matters for attribution: managed frames only —
native/kernel events need ETW [S15]. And the EventCounters tutorial's
design rule fits OpenVJ exactly: for sub-10 ms events, aggregate
*in-process* and report statistics periodically instead of logging every
event [S17]. `AllocationProbe.MeasureAvg` (warmup 120, `GC.Collect`
twice, average over 600) is a dev-machine assertion aid, explicitly not
CI [AllocationProbe.cs:4-7] — it cannot catch an effect that allocates
only on a scene change, and its forced GCs destroy the thing being
measured.

### 3.4 Regression testing: goldens ≠ timings

**F11 — Golden frames prove pixels; they say nothing about milliseconds.**
Filament's renderdiff keeps **separate goldens per platform/backend**
("a `web-webgl` golden is never compared against a `desktop-opengl`
one"), pins browser build, rasterizer and render size, and insists
goldens be produced by the presubmit CI host because different hosts
produce different pixels for unrelated reasons; local comparison is
"advisory" [S22]. OpenVJ's `EffectGoldenTests` are determinism/
heuristic checks rather than committed reference PNGs (repo audit), so
even the pixel half of that discipline is partial — and there is no
timing half at all: no scripted scene run, no stored baseline, no
drift alert. Azure's framing applies directly: baselines are expected
performance used to detect drift, timelines should be annotated with
deployments/config changes so shifts have a cause [S2]. PresentMon's
console CSV mode is the ready-made capture format for a nightly
dedicated-hardware run [S13] — frame-time gates belong on a pinned
machine, never on shared CI runners.

### 3.5 HUD / operator information design

**F12 — Few indicators, one health state, thresholds with meaning.**
SRE: pick "a handful of representative indicators"; too many "makes it
hard to pay the right level of attention to the indicators that
matter" [S1]. Azure: alert on a health model's state transitions so
compound problems surface as **one actionable alert** instead of a
flood of threshold breaches, each alert naming the breached threshold,
impact and components [S2]. PIX Budgets embodies it for GPU work:
targets defined per hardware profile, violations visible against the
budget line [S7]. PresentMon's overlay is deliberately configurable —
graphs/histograms of chosen metrics, not everything [S13]. Mapped to a
live VJ operator: the status bar should answer three questions in
seconds — *am I inside budget? is it getting worse? did I drop
anything, where?* — and everything else belongs one keypress away (F10),
grouped by pipeline stage with the budget printed next to the number.

### 3.6 Thermal / power throttling

**F13 — Throttling is a first-class, diagnosable signal — on NVIDIA.**
NVML clock-event reasons distinguish SW thermal slowdown (clocks
optimised so GPU/memory temp stays under max), HW thermal slowdown
(cores cut ≥2×), SW power cap, board limit, display-clock setting,
reliability, sync-boost [S20]. Windows' thermal framework is built on
the same physics: passive cooling throttles by cutting clock, voltage,
or disabling the device; zones trip at `_PSV`/`_HOT`/`_CRT`; and one of
the five stated principles is **diagnosability** — mitigations should
be identifiable in the field [S21]. The uncomfortable part for OpenVJ:
its two target GPUs (Apple M5, Intel UHD 620) expose none of this to a
desktop app through a stable public API, and PresentMon's telemetry
comes from vendor APIs such as NVAPI where available [S13][S20]. So on
target hardware OpenVJ cannot read temperature today — but it *can*
detect the symptom signature (sustained upward drift of work/GPU p95
and pacer lateness at constant scene load, minutes into a set) and it
must at minimum not mislabel thermal drift as "scene got heavy".

---

## 4. Numbers worth keeping

| Number | Meaning | Source |
|---|---|---|
| 5% of requests 20× slower at ~50 ms typical | Average unchanged while tail explodes | S1 |
| p50/p95/p99 = typical / under load / worst-case | The percentile trio for alerting | S2 |
| 4×500 ms outliers in 20 s = ≥10% of time below P1 fps | Frame-count percentiles hide time | S3 |
| >1000 frames needed before P0.1 (2–3 frames) means anything | Minimum sample for 0.1% cuts | S3 |
| ~0.5 fps spread from percentile interpolation methods alone | Same data, different tools | S3 |
| 100 s good + 100 s stall: raw 99.99% ≤1 ms vs corrected ~50% | Coordinated omission size | S18 |
| 3 sig digits, 1 µs–1 h, ≤0.1% error, ~185 KB fixed | HdrHistogram cost/accuracy | S18 |
| 3–6 ns per histogram record, zero alloc | Record-path cost | S18 |
| 30.8 ms single `vkCreateRayTracingPipelinesNV` call | One stutter frame, root-caused | S4 |
| 2.5 + 5 + 4.5 = 12 ms corrected input latency | Dropped-frame correction | S5 |
| ~0.5 ms GPU metric inflation with HWS on | PresentMon caveat | S13 |
| 30 s–1 min repro; traces several hundred MB | GPUView practical limits | S10 |
| ~1000 Hz default thread sampling (1 ms) | dotnet-trace sampled-thread-time | S14 |
| HW thermal slowdown cuts cores ≥2× | NVML throttle severity | S20 |
| 16.67 ms @60 / 33.33 ms @30 | Frame intervals the budgets must derive from | S19 (60→16.67 computed) |

Local constants (verified in code): frame/work ring **120** samples
(`FrameMetricsTracker.cs:11`); pacer lateness ring **600**
(`RenderLoop.cs:1333`); report cadence 0.5 s / 0.12 s with fast
telemetry (tracker:12-13); degrade steps down after **3** consecutive
over-budget reports, recovers after **5 s** below 85% of budget
(`AutoDegradeController.cs:19-21,96-139`); degrade budget hard-coded
**16.67 ms** at construction (`RenderLoop.cs:188`), independent of the
selected output fps.

---

## 5. OpenVJ metrics-window critique

Preserve (already right): degrade label pinned to the **front** of the
status line so it never truncates; conditional fields (mask/drop/e2p
only when active); ring reset on record↔preview transitions so take
timings cannot poison preview degrade; record counters frozen at take
end instead of zeroing; Copy button; hide-not-close window geometry;
topmost toggle.

| # | Critique | Evidence |
|---|---|---|
| C1 | **Work p95 is CPU submit, GPU execution unmeasured.** GPU-bound slowdown surfaces only as rising acquire *average*. The auto-degrade watchdog therefore reacts to the wrong clock on exactly the target iGPU. | `renderEnd` stamped pre-Present, `RenderLoop.cs:720-728`; F6/F7 |
| C2 | **No number states its window or definition.** F10 prints `fps`, `frame avg/p95`, `work avg/p95` with no window, sample count, or budget. Frame avg spans the 120-ring (2 s @60, 4 s @30) while fps spans the 0.12–0.5 s report window — adjacent numbers, different populations. | `FrameMetricsTracker.cs:71-75,148-152`; F2/F3 |
| C3 | **120-ring p95 discards the worst 6 frames; no p99/max/%over-budget for frame/work.** Pa­cer got p50/p95/p99 over 600 — frame and work, the numbers that drive degrade, got less. A single 500 ms hitch is 1 sample in 120 and invisible to p95. | tracker:11,122-123; `RenderLoop.cs:1509-1525`; F2 |
| C4 | **Closed-loop omission.** Samples anchor at post-pacer `frameStart`; missed slots during a stall never enter frame/work distributions. | `RenderLoop.cs:655-656,783`; F4 |
| C5 | **Degrade budget is 16.67 ms regardless of output fps.** At a 30 fps target (the UHD 620 profile) a healthy 20 ms work p95 — inside its 33.3 ms interval — still steps the ladder down; at 120 fps it never fires. Budget must derive from `1000/outputFps`. | `RenderLoop.cs:188`; `AutoDegradeController.cs:33`; §4 |
| C6 | **"3 consecutive windows" counts overlapping rings.** Reports fire every 0.12–0.5 s over a 2 s ring, so one bad 2 s period can satisfy the streak three times from substantially the same samples. Down-step latency and hysteresis are therefore not what the constants suggest. Recovery (5 s < 85%) is sound and should stay. | tracker:12-13,127-128; controller:103-111 |
| C7 | **e2p is misnamed and can go silently stale.** Measured command→Present-return, held forever after the last command (`_lastEventToPixelMs` never expires). No displayed-pixel term, no freshness. | `RenderLoop.cs:727-728,1563`; F9 |
| C8 | **Acquire/present are averages only** in both F10 and HUD — the two signals most likely to show queue back-pressure are tail-blind (F1). Drops are cumulative counts with no rate or window, so "drop 12" cannot distinguish 12 last hour from 12 in the last second. | `MainWindow.axaml.cs:1335,1391-1393` |
| C9 | **Alloc signal is one thread, bytes only.** No GC pause time, no gen0/2 counts, no lock contention, no per-stage attribution; `AllocationProbe` forces GC and is dev-only by design. | tracker:77-80; `AllocationProbe.cs:11-31`; F10 |
| C10 | **HUD duplicates F10's densest line.** The full pacer segment (miss, p50/p95/p99, acq, pres) is appended to the status bar after mask/drop/e2p/stress segments — the exact clutter pattern F12 warns against, and the first thing truncated on a narrow window despite the front-pinned degrade label. | `MainWindow.axaml.cs:1398-1403` |
| C11 | **No per-pass/per-effect cost, no session view, no export.** F10 is a flat snapshot list: no sparkline of the 120 ring it already holds, no worst-frame stamp, no reset/baseline delta, no per-frame CSV for offline comparison with a previous build. Record stage stats are a single opaque text line. | `MetricsWindow.cs:37-45`; `MainWindow.axaml.cs:1324-1357` |
| C12 | **No thermal/clock/power signal or drift view.** Minute-40 slowdowns are indistinguishable from scene load; nothing records session-elapsed drift, and "unavailable" is never distinguished from zero. | grep: no temperature/clock telemetry in Desktop rendering; F13 |

---

## 6. Improvements, smallest first

**P0 — make the existing numbers honest (no new subsystems).**
1. Derive degrade budget from output fps: `budgetMs = 1000.0 / outputFps`
   (fall back 16.67 when pacer off), and print the budget in F10 next to
   work p95. Fixes C5; one line at the construction site plus plumbing
   the existing `_outputFps` on change.
2. From the already-sorted ring, also emit frame/work **p99, max, and
   % samples > budget** — free at report time. Fixes C3's invisibility
   ("worst 6 frames" become a printed count).
3. Time-weighted companion: **% of wall time over budget** and
   **longest frame in window** — computable from the same ring plus
   timestamps; this is the number F2 shows operators actually feel.
4. Print each F10 line's window + sample count (`work p95 9.8 ms ·
   120 fr · 2.0 s`) and fix the fps/avg window mismatch (C2).
5. Rename e2p → `submit` (command→Present return) and add age
   (`submit 4.1 ms · 3 s ago`); expire to `—` after ~2 s idle. Fixes C7
   without new measurement.
6. Add **Reset** (baseline snapshot) to F10: drops/lateness shown as
   Δ since reset with elapsed — the OBS-stats lesson, and it makes
   C8's cumulative counts readable.

**P1 — measure the GPU and export (the real gaps).**
7. D3D12 timestamp query heap on the direct queue: per-frame GPU busy
   (two timestamps around the frame's command lists, resolved a few
   frames later, ring of last N), shown as p50/p95 in F10 and as
   `gpu 9.1 / wait 7.6 ms` in HUD [S11]. Guard copy-queue support via
   `CopyQueueTimestampQueriesSupported`; float division; document the
   idle-clock caveat. This single metric separates C1's two failure
   modes (GPU-bound vs CPU-bound) the way PresentMon/Nsight do [S4][S13].
8. **Per-frame CSV export** button in F10 (frame #, QPC start, work ms,
   gpu ms, pacer lateness, drops Δ, degrade level, alloc Δ) — enables
   before/after build comparison and PresentMon cross-checks [S13].
9. Replace sort-per-report with an additive histogram (HdrHistogram
   shape [S18]) for work/gpu/lateness so F10 gains a **session**
   p50/p95/p99/99.9 and Copy includes a mergeable baseline; keep the
   120-ring only for a sparkline (the data already exists).
10. Publish an `OpenVJ` EventSource (work-p95, gpu-p95, pacer misses/s)
    aggregated in-process per S17's rule, and read back
    `System.Runtime` GC pause/collections/alloc-rate deltas into an F10
    "GC" line via the same sampling tick [S16][S17]. Document the
    `dotnet-trace --profile gc-verbose` repro [S14].

**P2 — attribution and drift.**
11. PIX events around major passes (scene, mask, stress, record draw)
   behind the PROFILE compile gate [S8][S9]; F10 footer documents the
   1-minute PIX Timing Capture / PresentMon / GPUView repros [S6][S7][S10][S13].
12. Thermal proxy: F10 line `drift: work p95 8→11 ms over 12 min
    (scene unchanged)` — compare early-session vs now at same scene
    hash; optional PDH/vendor temperature shown as `—` when unavailable,
    never 0 [S20][S21].
13. Nightly dedicated-hardware timing job: scripted golden scene, ≥60 s,
    CSV → histogram JSON baseline committed per GPU profile (M5/UHD620
    when eventually available); warn on >10% p99 drift, never gate on
    shared runners [S2][S22]. Keep golden *pixels* and golden *times*
    as separate baselines with separate hosts pinned.

**HUD redesign (from F12):** status bar shows exactly three things —
health vs budget (`60.0 fps · work p95 9.8/16.7 ms`), a drop **rate**
by stage only when non-zero (`drop render 3/min`), and the degrade
label (already front-pinned). Pacer detail, acquire/present tails, GC,
thermal proxy and record pipeline move to F10 grouped
Render/GPU/Pacing/Input/Record/GC with budgets printed inline. Never
colour-only status [S2].

---

## 7. Gaps (not measured anywhere today)

1. **GPU busy / GPU wait per frame** — no D3D12 timestamp queries; the
   M5 8–12 ms and UHD 620 20–28 ms budgets are therefore unverifiable
   even on a dev machine, let alone target hardware (F6/F7).
2. **Present→displayed latency** — no DXGI frame-statistics glitch
   check, no `msUntilDisplayed` equivalent; "e2p" stops at Present
   return (F9).
3. **Per-pass / per-effect CPU+GPU cost** — no PIX events, no stage
   timers around scene/mask/stress/record passes; a slow effect choice
   is indistinguishable from a slow GPU.
4. **GC pauses and cross-thread allocations** — render-thread byte
   delta only; no pause time, generation counts, lock contention (F10).
5. **Thermal/power/clock state or drift** — absent, and on M5/UHD 620
   not readable through a public desktop API; proxy drift (item 12) is
   the honest substitute (F13).
6. **Capture→present frame age for live sources** — mask age exists;
   camera/file frame age at composite does not.
7. **Encoder queue depth / encode time** — record counters are counts
   (captured/written/dropped/failures) plus one opaque pipeline-stats
   string; no encode-ms distribution, so "encoder overloaded" vs
   "renderer overloaded" can still blur together despite separate
   drop counters.
8. **Any timing baseline** — no stored reference run, no regression
   gate, no target-HW numbers; golden frames cover determinism, not time (F11).

---

*Count check: 22 opened sources (§2). Local claims cite file:line from
the working tree at time of writing.*
