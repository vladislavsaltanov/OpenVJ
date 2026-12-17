# L10 — Real-time segmentation inference performance

Lane: L10 Deep Research for OpenVJ · Date: 2026-12-17
Scope: RVM / MediaPipe selfie-segmentation latency+accuracy, ONNX Runtime EP
comparison (DirectML / CoreML / XNNPACK / TensorRT), dynamic shapes,
threading/pipelining, FP16 quality loss, temporal smoothing.
OpenVJ baseline under test: ORT DirectML + CPU fallback, RVM MobileNetV3
fp32 (15 MB), letterbox, async newest-wins bus, ~129 Hz at 256 input,
13–49 ms/frame variance on owner's rig, 3-frame EP parity ≤1.5%.

Method note: every source below was OPENED (webfetch) and is distinct.
Search-only snippets are not cited as evidence.

## Sources (20 opened, distinct)

- [S1] RVM official repo — speed table, model formats, GPL-3.0, downsample notes. https://github.com/PeterL1n/RobustVideoMatting
- [S2] Lin et al., *Robust High-Resolution Video Matting with Temporal Guidance* (WACV 2022), arXiv HTML — architecture, dtSSD, size/speed tables, temporal ablation. https://arxiv.org/html/2108.11515
- [S3] Google AI Edge, MediaPipe Image Segmenter — Pixel 6 whole-task latency, model shapes, LIVE_STREAM drop policy. https://developers.google.com/mediapipe/solutions/vision/image_segmenter
- [S4] Grishchenko et al. (Google), *Body Segmentation with MediaPipe and TensorFlow.js* — selfie IoU by domain, cross-device FPS. https://blog.tensorflow.org/2022/01/body-segmentation.html
- [S5] suitenumerique/meet-matting benchmark README (25 videos) — head-to-head P95/IoU/Boundary-F/FWE for 9 models. https://github.com/suitenumerique/meet-matting/blob/main/benchmark/README.md
- [S6] salihcantekin/rbs person-matte spike (2026-11-24) — same-clip RVM/MODNet/MediaPipe timings on M4 Pro + RTX 4090 DirectML, CoreML partition counts. https://github.com/salihcantekin/rbs/blob/main/docs/research/person-matte-spike-2026-11.md
- [S7] Paul, *Selecting Person Segmentation Models for Real-Time Video Call Backgrounds on the CPU*, arXiv:2611.14558 — 20 setups, one laptop CPU (i7-13620H), pipeline FPS, temporal-step evidence. https://arxiv.org/html/2611.14558v1
- [S8] ONNX Runtime docs, DirectML EP — sustained-engineering status, mandatory session options, shape-at-creation tuning. https://onnxruntime.ai/docs/execution-providers/DirectML-ExecutionProvider.html
- [S9] ONNX Runtime docs, CoreML EP — ModelFormat default, `RequireStaticInputShapes`, `ModelCacheDirectory` (disabled by default), compute units. https://onnxruntime.ai/docs/execution-providers/CoreML-ExecutionProvider.html
- [S10] ONNX Runtime docs, XNNPACK EP — separate threadpool contention, recommended thread configuration. https://onnxruntime.ai/docs/execution-providers/Xnnpack-ExecutionProvider.html
- [S11] ONNX Runtime docs, TensorRT EP — engine/timing/embedded caches, build-time numbers, dynamic-shape profiles, 1 GB default workspace. https://onnxruntime.ai/docs/execution-providers/TensorRT-ExecutionProvider.html
- [S12] ONNX Runtime docs, Thread management — intra-op default = physical cores, inter-op only under `ORT_PARALLEL`, spinning cost. https://onnxruntime.ai/docs/performance/tune-performance/threading.html
- [S13] ONNX Runtime docs, Float16/mixed precision — size/accuracy trade-off, blocked-op casts, CPU EP lacks FP16 ops. https://onnxruntime.ai/docs/performance/model-optimizations/float16.html
- [S14] ONNX Runtime docs, *Make dynamic input shape fixed* — NNAPI rejects dynamic shapes; CoreML prefers fixed. https://onnxruntime.ai/docs/tutorials/mobile/helpers/make-dynamic-shape-fixed.html
- [S15] nietras, ORT TensorRT/CUDA/DirectML/C# build + RTX 3070 benchmark (ResNet152-v1, batch 1). https://nietras.com/2021/01/25/onnxruntime
- [S16] Xybrid, *How We Made ONNX Runtime 6.8x Faster on Apple Silicon with CoreML* (M2) — fixed vs dynamic vs tiny-model CoreML rules, 1–5 s cold start. https://www.xybrid.ai/blog/onnx-runtime-6x-faster-apple-silicon-coreml
- [S17] NVIDIA, *Deploy High-Performance AI Models in Windows Applications on NVIDIA RTX AI PCs* (2025-09-23) — TensorRT-for-RTX vs prior DirectML, EP-context/runtime cache, IO-binding copy elimination. https://developer.nvidia.com/blog/deploy-ai-models-faster-with-windows-ml-on-rtx-pcs
- [S18] Mohammad, *ONNX Runtime & CoreML May Silently Convert Your Model to FP16* (2025-12-22) — NeuralNetwork-format FP16 proof (round-trip test, 2 flipped predictions), MLProgram fix. https://ym2132.github.io/ONNX_MLProgram_NN_exploration
- [S19] Apple CoreMLTools docs, *Convert Models to ML Programs* — MLProgram FP16-by-default in coremltools ≥5.0b3, `compute_precision` override, typed execution. https://apple.github.io/coremltools/docs-guides/source/convert-to-ml-program.html
- [S20] Park et al., *Real-time open-vocabulary perception…on edge devices*, Frontiers in Robotics and AI (2025) — FP32→FP16 mIoU good cases (0.91→0.85/0.91) and catastrophic cases (mIoU 0, 0.42–0.55). https://www.frontiersin.org/journals/robotics-and-ai/articles/10.3389/frobt.2025.1693988/full

## Latency table (with citations)

All rows are inference-only unless stated. Tensor-throughput numbers are
**not** end-to-end pipeline numbers [S1 note 3].

| # | Model / EP / hardware | Input | Latency | Quality | Source |
|---|---|---|---|---|---|
| 1 | RVM MobileNetV3, PyTorch FP32, GTX 1080 Ti | 1920×1080, s=0.25 | 104 FPS ≈ 9.6 ms | dtSSD 1.90 (HD), MAD 6.57–8.67 | [S2 T4/T6] |
| 2 | RVM, FP16, RTX 3090 / RTX 2060 Super | HD s=0.25; 4K s=0.125 | 172 / 134 FPS HD; 154 / 108 FPS 4K | — | [S1] |
| 3 | RVM, PyTorch/MPS (meet-matting run) | dynamic, 1080p videos | **58.34 ms P95** (pipeline 5.25 FPS incl. eval) | IoU 0.972, Boundary-F 0.942, FWE 0.0067 | [S5] |
| 4 | RVM fp32, ORT CPU, M4 Pro (ORT 1.19.2) | 960×640, ratio 0.25 | **14.2 ms median**, p90 15.7; ~5.8 cores busy; 25.6 ms @2 thr; 44.0 ms @1 thr | best hair edges by eye; alpha-change ×1000 = 0.23 (still clip) | [S6] |
| 5 | RVM fp32, ORT CoreML (ALL/GPU/ANE), M4 Pro | 960×640, ratio 0.25 | **20.6–20.9 ms**, p90 23.8 — *slower than CPU* | 244/303 nodes on CoreML in **48 partitions** | [S6] |
| 6 | RVM fp32, ORT DirectML, RTX 4090 (ORT 1.24.4) | 960×640 | **8.1 ms median / 8.9 p90** (host-memory in/out; +3–7 ms CPU resize/normalise extra) | only 9/260 nodes CPU (Slice/Concat/Gather/Unsqueeze) | [S6] |
| 7 | RVM, ORT CPU, i7-13620H laptop, ratio 0.4 / 0.8 | 640×480 frame | ratio 0.4: 25–29 FPS (inference 25–29 ms); ratio 0.8: ~10 FPS (88 ms) | steady frame-to-frame; keeps fingers at 0.4 | [S7] |
| 8 | MediaPipe Selfie (square 256², FP16), Pixel 6 whole task | 256×256 | 33.46 ms CPU / 35.15 ms GPU (avg, incl. Android pre/post) | IoU 0.976 conference / 0.979 ASL / 0.807 yoga / 0.863 dance (TF blog domains) | [S3][S4] |
| 9 | MediaPipe Selfie landscape (144×256) | 144×256 | 34.19 CPU / 33.55 GPU ms Pixel 6; **2.5 ms CPU** on M4 Pro [S6]; 3.6–11 ms laptop CPU [S7] | meet-matting: P95 3.16 ms, IoU 0.900, B-F 0.813, FWE 0.0185 | [S3][S5][S6][S7] |
| 10 | MediaPipe Selfie Multiclass 256² | 256×256 | Pixel 6: 217.76 CPU / 71.24 GPU ms; M4 Pro CoreML 7.6 ms vs CPU 2.5 ms (256²) [S6]; 116–133 ms laptop CPU [S7] | IoU 0.930, B-F 0.878, FWE 0.0129 (P95 19.35 ms in [S5] run) | [S3][S5][S6][S7] |
| 11 | MODNet (per-frame matting, no recurrence) | 512 / 256 | laptop CPU: 161–166 ms @512 (~6 FPS), 40–43 ms @256 (~20 FPS); RTX 4090 DirectML 6.7 ms @768×512, 4.5 ms @384×256; M4 Pro CPU 134 ms @768×512 | dtSSD 2.23 vs RVM 1.36 @512×288; FWE 0.0265 worst in [S5] | [S2][S5][S6][S7] |
| 12 | ResNet152-v1 batch 1, RTX 3070: TensorRT / DirectML / CUDA / CPU | 224² | **5.80 / 7.80 / 9.05 / 37.5 ms** (TRT 1.56× CUDA; DML 1.16× CUDA → TRT ≈1.35× DML) | — | [S15] |
| 13 | MobileNetV2, M2 MacBook Pro: CoreML-ANE vs CPU | [1,3,224,224] fixed | **1.8 ms vs 12.4 ms (6.8×)**; tiny MNIST 0.8 vs 0.15 ms (0.2×, slower); dynamic Kokoro 290 vs 280 ms (~1×) | — | [S16] |
| 14 | TensorRT-for-RTX via Windows ML vs prior DirectML, RTX 5090 | 760-model avg FP16 suite | **+50% throughput** (vendor figure, generation workloads) | — | [S17] |
| 15 | RVM recurrent warmup (paper ablation) | VM clips | alpha MAD drops significantly over first ~15 frames, then stable; zeroing recurrent state worsens quality+consistency | dtSSD is the flicker metric | [S2 §6.1] |

Reading the table honestly: rows 1–2 (tensor throughput, desktop NVIDIA,
PyTorch/TorchScript) and row 3 (MPS, P95, eval pipeline) differ by ~6× for
the "same" model. Runtime, preprocessing location, copy path and percentile
dominate. Any OpenVJ claim must state which of these it measured.

## Findings

### 1. RVM quality lead is real; its speed lead is hardware-conditional
RVM tops every quality table opened: IoU 0.972 / Boundary-F 0.942 /
FWE 0.0067 on 25 real videos [S5]; VM512 dtSSD 1.36 vs MODNet 2.23, HD
dtSSD 1.90 vs 3.08 [S2]. But 104 FPS HD is GTX 1080 Ti tensor throughput
at s=0.25 [S1][S2]; the same model is 58 ms P95 in an MPS pipeline [S5],
14.2 ms CPU on M4 Pro [S6], 25–29 ms CPU on a laptop i7 at ratio 0.4
[7], and 8.1 ms on RTX 4090 DirectML [S6]. **Implication:** OpenVJ's
~129 Hz at 256 input (≈7.8 ms mean) is plausible only as a small-input,
GPU-resident mean; the 13–49 ms spread is the number to engineer against
(p95/p99, copy path, shader-compile spikes), not the mean.

### 2. MediaPipe selfie is 5–10× cheaper, materially worse at edges
Landscape selfie: 1.3–2.5 ms on modern CPU/GPU [S6], 3.16 ms P95 with
IoU 0.900 / B-F 0.813 / FWE 0.0185 [S5], vs RVM 0.972 / 0.942 / 0.0067.
It also leaks busy backgrounds (solid flag patch kept in [S7] test
image) and drops arms/fingers at 256-wide inputs [S6][S7]. Pixel 6
whole-task 33–35 ms [S3] shows phone-task overhead dominates the tiny
model — do not extrapolate phone task latency to desktop GPU inference.
**Implication:** a MediaPipe-class fast tier is defensible for
degraded/weak-GPU mode; it is not a drop-in RVM replacement for hair.

### 3. DirectML is sufficient on Windows; TensorRT is faster but heavier to ship
DirectML already runs every RVM convolution on GPU (9/260 shape-only
nodes fall back) at 8.1 ms/8.9 p90 on RTX 4090 [S6], and beats CUDA EP
on ResNet152/RTX 3070 (7.80 vs 9.05 ms) [S15]. TensorRT beats both
(5.80 ms, ≈1.35× over DirectML there [S15]; NVIDIA claims +50%
throughput for TensorRT-for-RTX vs prior DirectML on RTX 5090 [S17]) —
but TensorRT session creation without cache is minutes-scale
(384 s SD-UNet example; 42 s timing cache; 9 s engine cache; 1.9 s
embedded) [S11], engines are per-GPU-arch/per-version non-portable,
default workspace is 1 GB [S11]. DirectML first session is 2.7–3.8 s,
0.3 s with cached shaders [S6]. **Implication:** DirectML-only costs
~25–35% peak NVIDIA throughput vs TensorRT on large CNNs, buys
vendor-neutral Windows + fast cold start. For a 15 MB model at 256
input that trade is favourable in v1.

### 4. CoreML EP currently *hurts* RVM — partition copies dominate
M4 Pro: CoreML 20.6–20.9 ms vs CPU 14.2 ms for RVM because unsupported
ops (`ceil_mode=1` pooling, 1-D Concat) shatter the graph into 48
partitions; fixed-shape export was worse (~40 ms) [S6]. Same pattern
for MediaPipe (7.6 ms CoreML vs 2.5 ms CPU, split 16+11) [S6]. Contrast
MobileNetV2 fixed-shape CNN: 6.8× ANE speedup [S16]. Rule from [S16]:
fixed-shape regular CNNs win big; tiny models (<1 MB / <1 ms CPU) lose
to dispatch (MNIST 0.2×); dynamic shapes get ~1×. **Implication:**
macOS cannot assume CoreML helps RVM; it must be benchmarked per ORT
version, with CPU as the likely default — exactly OpenVJ's current
"CoreML/XNNPACK not wired" gap, and it is a *correct* gap to have.

### 5. CoreML FP16 silent conversion is confirmed — and format-dependent
Default ORT CoreML `ModelFormat=NeuralNetwork` runs intermediates in
FP16 on GPU/ANE despite FP32 I/O: proven by FP16 round-trip identity,
error 3.7e-4 (FP16-scale) vs 1.17e-7 (FP32-scale), and 2 threshold
flips at 0.5 [S18]. `MLProgram` preserves dtype [S18][S9]. Counter-nuance:
Apple's own coremltools MLProgram conversion defaults to FLOAT16 since
5.0b3 — you must pass `compute_precision=FLOAT32` explicitly [S19].
ORT also warns: without `ModelCacheDirectory` (disabled by default)
CoreML recompiles "even minutes" per session [S9]. **Implication:**
spec §4.1/§6 risk is real and current; if CoreML is ever enabled,
mandate `ModelFormat=MLProgram` + cache dir + static shapes (§6 below)
and re-run mask parity — never trust the 1.5% DirectML/CPU figure to
transfer.

### 6. Fixed shapes are a first-order perf feature, not a nicety
DirectML: shapes known at session creation unlock constant folding,
weight preprocessing, layout/Gconcat elimination; free dimensions must
be frozen via model edit or `AddFreeDimensionOverride*` [S8]. CoreML:
dynamic inputs "may be negatively impacted"; each new shape triggers
recompilation, cold start 1–5 s [S9][S16]; NNAPI rejects dynamic
shapes outright [S14]. TensorRT needs explicit min/opt/max profiles
and rebuilds outside them [S11]. **Implication:** OpenVJ's fixed
256-letterbox is the right architecture. Any future resolution/aspect
switch must be session-per-bucket (pre-created sessions per shape
bucket), never per-frame shape mutation. RVM's own `downsample_ratio`
(0.25 @1080p portrait, 0.4 full-body [S1]) is the sanctioned quality/
speed dial — cheaper than changing EP.

### 7. Threading: CPU fallback is a whole-machine cost; DirectML forbids the knobs
ORT CPU default intra-op = physical cores [S12]; RVM CPU needs them:
14.2 ms @~6 cores → 25.6 ms @2 → 44.0 ms @1 thread on M4 Pro [S6].
Spinning pools burn CPU even when idle [S12]. XNNPACK has its *own*
pool — ORT docs prescribe ORT intra=1 + spinning off + XNNPACK
threads = physical cores, or the two pools contend [S10]. DirectML
mandates `ORT_SEQUENTIAL` + mem-pattern off and forbids concurrent
`Run` on one session [S8]. **Implication:** (a) CPU fallback must be
thread-capped *and* input-shrunk (ratio 0.4 ≈ 25 ms still eats a
33 ms budget; §8), or it will starve render/encode; (b) OpenVJ's
single-inference-thread + newest-wins bus matches both the DirectML
constraint and MediaPipe LIVE_STREAM semantics ("automatically drops
frames when busy") [S3][S8]. Pipelining gains must come from
asynchronous copy/compute queues (DML1 device+queue API [S8];
IO-binding copy elimination ~75× copy-time cut in [S17]'s loop
example), not from parallel sessions on one GPU.

### 8. FP16: usually free for CNNs, occasionally catastrophic, useless on CPU EP
General segmentation evidence: FP32→FP16 mIoU 0.9119→0.8465 (L0) and
0.9160→0.9143 (L1) in good cases, but mIoU **0** (L2/XL0/XL1) and
0.42–0.55 ("best" mixed precision) in bad cases on the same study
[S20]. ORT: FP16 halves size, "may be some accuracy loss", blocked ops
get casts, and **CPU EP doesn't support FP16 ops** [S13] — so an FP16
artifact penalises exactly the fallback path. RVM ships official FP16
ONNX [S1] and MediaPipe selfie is trained FP16 (244 KB) [S3], so the
risk is model-specific, not generic. **Implication:** keeping RVM
fp32/15 MB in v1 is defensible (VRAM/bandwidth cost is small at
256²); revisit FP16 only with per-clip mask-diff gates (IoU/dtSSD on
hair + low-light + fast-motion frames), and only for GPU EPs.

### 9. Temporal smoothing: recurrence beats post-hoc filtering, but neither is free
RVM's ConvGRU state is the single biggest flicker lever: FWE 0.0067
vs 0.0129 (next best) [S5]; dtSSD roughly halves vs per-frame MODNet
[S2]; disabling recurrence (zero states) measurably worsens alpha
MAD/dtSSD [S2 §6.1]. For per-frame models, a motion-based temporal
step + joint-bilateral upsampling cut flicker while holding 33–35 FPS
on laptop CPU [S7]. Costs/risks: smoothing lags fast hands (Webinar
pipeline blurred raised hands [S7]); RVM state must be reset on scene
cut / source change / shape change or it ghosts (paper shows learned
forgetting on cuts, but explicit reset is safer [S2]); first ~15
frames are warmup-transient [S2]. **Implication:** rely on RVM
recurrence, add at most a light motion-adaptive EMA for EP-switch or
CPU-fallback tiers, reset recurrent tensors on any graph/source
change, and judge parity over ≥30–60 frames — a 3-frame ≤1.5% check
cannot see convergence, flicker, or state-reset bugs.

### 10. Warmup/cold-start is a UX budget item per EP
DirectML: 0.3 s cached-shader vs 2.7–3.8 s first session [S6].
CoreML: 1–5 s first-run ANE compile [S16], minutes if no cache [S9].
TensorRT: minutes→seconds only with caches [S11]. ORT CPU: pool
spin-up + mem-pattern recording on first frames [S12]. **Implication:**
budget explicit warmup (discard first N runs, pre-create sessions for
all shape buckets at startup) and report cold-start separately from
steady-state p95; never amortise it into "ms/frame".

## Counter-evidence / conflicting numbers

- **"RVM is 104 FPS" vs 58 ms P95 [S2][S1] vs [S5]:** both true on
  their rigs. Tensor-throughput (batch 1, chunk 1, no decode/copy,
  desktop NVIDIA) vs MPS pipeline P95 incl. Python/eval overhead.
  Any single-number claim without rig+percentile+copy-path is void.
- **"GPU EP is faster" fails repeatedly:** CoreML slower than CPU for
  RVM and MediaPipe [S6]; CoreML slower for tiny MNIST [S16]; DirectML
  session creation 3× CPU-class on first run [S6]. Provider presence
  ≠ placement ≠ speed — profile node assignment (OpenVJ already
  benefits: 9/260 CPU nodes [S6] is the healthy pattern).
- **TensorRT superiority is vendor-measured on generation/LLM suites**
  [S17] and ResNet152 [S15]; no opened source benchmarks TensorRT vs
  DirectML *on RVM at 256*. The ~1.35× ResNet152 ratio [S15] is the
  best available proxy, not a measurement.
- **MediaPipe Pixel 6 33 ms [S3] vs 2.5 ms M4 Pro [S6]:** whole-task
  phone overhead vs bare inference. Cross-device extrapolations of
  the selfie model are invalid without stating the boundary.
- **MLProgram ≠ automatically FP32:** ORT MLProgram preserves ONNX
  dtype [S18], coremltools MLProgram defaults FP16 [S19]. Two
  different converters, opposite defaults — a real footgun for a
  future macOS port.
- **FP16 evidence cuts both ways** [S20]: −0.002 mIoU (L1) vs
  −0.91 mIoU→0 (XL1). Architecture/encoder-dependent; massless
  "FP16 is safe" claims are unsupported.
- RVM is **GPL-3.0** [S1][S7] — perf-optimal but a distribution
  constraint for a closed-source product; MODNet (Apache-2.0) is the
  permissive fallback at ~20 FPS CPU @256 [S7]. Legal decision, not
  perf, but it gates the model choice.

## OpenVJ EP strategy implications

1. **v1 Windows: DirectML + CPU fallback is the right scope** (see
   verdict). Keep fp32 RVM, fixed letterbox buckets, one inference
   thread, newest-wins bus. Add: session-per-bucket pre-creation +
   warmup discard; recurrent-state reset on scene/source/shape change;
   p95/p99 + copy-path instrumentation (resize/normalise was +3–7 ms
   at 1080p in [S6] — at 256 it should be ~1 ms; verify).
2. **CPU fallback contract:** cap intra-op threads (2–4) *and* drop
   input/ratio together (256 letterbox → ratio-equivalent shrink);
   at 1 thread RVM is 44 ms [S6] — that tier cannot hold 30 fps and
   must degrade (lower inference rate + mask reuse) rather than spin.
   Disable pool spinning when inference is idle [S12].
3. **EP benchmark upgrade (cheap, high value):** ≥60-run warmup-aware
   runs, report median/p95/p99 + cold start separately; parity over
   ≥30 frames incl. hair/low-light/fast-motion clips, asserting
   IoU + dtSSD-style temporal diff, not just mean abs diff ≤1.5%.
   Profile node assignment per EP (partition count is the predictor
   of CoreML/DirectML disappointment [S6]).
4. **Do not add TensorRT in v1.** Revisit as an optional NVIDIA EP
   (WinML/TensorRT-for-RTX [S17]) only if a target rig misses budget
   on DirectML; ship engine/timing cache strategy at that point
   [S11], accept per-arch rebuild cost.
5. **macOS (future):** default CPU (or XNNPACK with the [S10] thread
   recipe) until CoreML-MLProgram is *measured* on RVM with
   `ModelCacheDirectory` + `RequireStaticInputShapes=1` + FP32-typed
   conversion [S9][S18][S19]. Budget 1–5 s warmup [S16]. Apple Vision
   tiers (3.4/9.8/30.1 ms ANE fast/balanced/accurate [S6]) are a
   competing native option worth a spike.
6. **Android (future):** XNNPACK/QNN territory; MediaPipe-class tiny
   models are the proven phone pattern [S3]. Not a DirectML concern.
7. **FP16:** keep as a *measured experiment*, not a default. Gate:
   GPU-only artifacts, per-clip IoU/dtSSD vs fp32, no FP16 on CPU
   fallback path [S13][S20].
8. **Watch item:** DirectML is in sustained engineering (1.15.2,
   opset ≤20) with feature development moved to WinML [S8]. Pin ORT
   version, keep the EP behind `IPlatformRigFactory`-style seam, and
   re-validate parity on every ORT bump.

## Gaps (not found in opened sources)

- No DirectML RVM benchmark at exactly 256² letterbox, and none on
  weak iGPUs (UHD 620-class OpenVJ minimum) — the single most
  important missing measurement for spec §3.2/§15.2 budgets.
- No TensorRT-vs-DirectML head-to-head on RVM/MODNet at any size.
- No FP16-vs-FP32 RVM mask-quality (IoU/dtSSD) numbers on real clips.
- CoreML RVM data is ORT 1.19.2-era [S6]; current ORT CoreML
  partitioning for RVM (ceil-pooling/Concat support) unverified.
- XNNPACK EP availability/performance in the shipped desktop NuGet
  (docs emphasise Android/iOS/WASM [S10]) — Windows value unclear.
- End-to-end (capture→mask→composite→encode) latency for any EP;
  all opened numbers are inference-boundary measurements.
- Mask-age/latency-perception under newest-wins dropping at the
  observed 13–49 ms variance (no opened source measures this).

## Verdict: is DirectML-only + CPU fallback defensible for v1?

**Yes, for the Windows MVP scope — with the conditions in §Implications
1–3.** Evidence: DirectML runs RVM's convolutions on GPU with a
healthy 9/260-node fallback split at 8.1/8.9 ms median/p90 on a discrete
GPU [S6] and beats CUDA EP on a large CNN [S15]; it avoids TensorRT's
minutes-scale non-portable engine builds [S11] for a ~25–35% peak
throughput premium [S15][S17] that a 15 MB model at fixed 256² input
does not need; CPU fallback is a proven ~15–30 ms path at reduced
ratio on modern laptop CPUs [S6][S7], adequate as a degrade tier if
thread-capped and input-shrunk. It is **not** defensible as a
cross-platform EP strategy: macOS must not assume CoreML accelerates
RVM (measured slower, 48 partitions [S6]) and must handle the
FP16-default trap explicitly [S18][S19]; Android needs XNNPACK/QNN.
Missing before claiming spec budgets: weak-iGPU measurement and
warmup-aware p95/parity over ≥30 frames (3-frame parity is necessary
but nowhere near sufficient given recurrent warmup transients [S2]).
