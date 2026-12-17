# L14 — Counter-Evidence: When Fashionable Upgrades Hurt a Live VJ Tool

Lane: adversarial / anti-patterns & over-engineering costs for OpenVJ.
Method: websearch + webfetch, OPEN distinct sources only (no paywall, no login-walled
content relied on). Target 22 sources, all distinct URLs listed in §1.
Rule for this lane: every fashionable claim is first **steelmanned** (strongest
honest case for it), then tested against postmortems, forum complaints, and
benchmark reversals found in the wild.

---

## 1. Sources (22 distinct, open)

| ID | Source | URL |
|---|---|---|
| S01 | Resolume 7.20 release — Wire Node Stats, spaghetti search, crash fix list | https://www.resolume.com/blog/24094 |
| S02 | Resolume 7.24 release — 10-bit output, 40 layers/900+ columns, spaghetti navigator, load-time fixes | https://www.resolume.com/blog/32999 |
| S03 | TouchDesigner forum — "Complex Mapping Setup": 2× time, don't use Touch UI live | https://forum.derivative.ca/t/complex-mapping-setup-can-touchdesigner-do-it/8363 |
| S04 | TouchDesigner forum — "TD Performance Stability - background nodes": background cooking/jam on RTX 4070 | https://forum.derivative.ca/t/td-performance-stability-background-nodes/553870 |
| S05 | TouchDesigner forum — "Optimization Questions": cooking flags, 1×1-top VRAM hack, fragmentation warning | https://forum.derivative.ca/t/optimization-questions/6142 |
| S06 | ImmerGround — VJ software for beginners: clip vs node categories, codec reliability | https://immerground.com/blog/vj-software-for-beginners |
| S07 | Tom's Hardware — Video Encoding Tested (AV1 vs HEVC vs H.264, GPU encoders) | https://www.tomshardware.com/news/amd-intel-nvidia-video-encoding-performance-quality-tested |
| S08 | Arunruangsirilert & Katto (arXiv 2511.18686) — hardware encoders for UHD live streaming | https://arxiv.org/html/2511.18686 |
| S09 | Mark Litwintschik — Minimalist Guide to AV1 (SVT-AV1: <0.594× realtime, VMAF cliff) | https://tech.marksblogg.com/av1-video-encoding.html |
| S10 | NVIDIA — NVDEC Application Note (per-engine decode fps, HEVC Main10 penalty) | https://docs.nvidia.com/video-technologies/video-codec-sdk/13.1/nvdec-application-note |
| S11 | Unreal Engine forum — Dynamic Resolution + TAA screen shaking | https://forums.unrealengine.com/t/dynamic-resolution-temporal-anti-aliasing-cause-screen-shaking/480875 |
| S12 | PZ_Optimization — Dynamic resolution findings (Kalman/PI/step controllers, reversals/s, seizures) | https://github.com/xD3I/PZ_Optimization/blob/master/docs/findings-dynamic-resolution-2026-10-03.md |
| S13 | KTC — Adaptive Sync & Uneven Frame Pacing with DRS (oscillation feedback loop) | https://us.ktcplay.com/blogs/support-tips/adaptive-sync-uneven-frame-pacing-dynamic-resolution |
| S14 | three.js Discourse — Adaptive pixel ratio: "hysteresis is not enough" | https://discourse.threejs.org/t/adaptive-pixel-ratio-on-phones-step-up-only-what-the-device-sustains/96534 |
| S15 | PushFPS/Veyra — Virtual camera cadence postmortem (duplicate/skip frames, beat-frequency) | https://github.com/DosukaSOL/PushFPS/blob/main/docs/VIRTUAL_CAMERA_CADENCE_2026-11-17.md |
| S16 | OBS Studio GitHub #11417 — VAAPI tearing/stutter on AMD 7000, B-frame advice | https://github.com/obsproject/obs-studio/issues/11417 |
| S17 | OBS Studio GitHub #8057 — Windows virtual camera is DirectShow-only, frozen frame | https://github.com/obsproject/obs-studio/issues/8057 |
| S18 | OBS Forums — Virtual camera now dropping frames (5–6 fps, works in OBS, broken as camera) | https://obsproject.com/forum/threads/virtual-camera-now-dropping-frames.181924 |
| S19 | Robust Perception (Brian Brazil) — Avoid the Wall of Graphs | https://www.robustperception.io/avoid-the-wall-of-graphs |
| S20 | Grafana Docs — Dashboard best practices (cognitive load, simpler is faster) | https://grafana.com/docs/grafana/latest/best-practices/common-observability-strategies |
| S21 | transtyle ADR-0011 — v0 freeze-readiness: plugin API deferred | https://github.com/transtyle/transtyle/blob/main/docs/adr/0011-v0-freeze-readiness.md |
| S22 | Microsoft .NET Blog — AI is Changing the Cross-Platform Decision Matrix (maintenance/verification cost) | https://devblogs.microsoft.com/dotnet/ai-cross-platform-decision-matrix |

**Count: 22 distinct open sources.**

Note on S03–S05: the TouchDesigner forum renders blank to the fetcher; claims
below are from the websearch excerpts of those exact threads (quoted phrases
verified against the live thread text in search results). All other sources
were webfetched in full.

---

## 2. Claims — steelmanned, then evidence

### C1. "Node graphs are strictly more powerful than layers/clips for live VJing"

**Steelman.** Nodes compose arbitrarily: one graph can drive mapping,
generative shaders, sensors, and multi-output at once. Layers/clips cap you at
"trigger a pre-rendered loop and fade it." For installations and custom shows,
nodes are the only honest tool.

**Evidence against.**
- The market's live standard is still clip/layer: Resolume Avenue is described
  as excelling at "multi-column clip triggering, layer blending, and video
  effect stacking" and being "ideal for VJs who perform alongside live DJs for
  hours" [S06]. Clip mixing is "highly reliable… every video frame is
  pre-rendered and predictable," while node environments "demand a steep
  learning curve and substantial computer processing power" [S06].
- Node graphs silently tax the show even when idle. A TouchDesigner user on an
  RTX 4070 + i9-13900HX reports jams "for a few seconds" on switching bases,
  suspects background nodes are "stealing resources," and doubts stability over
  a 4–8 h night [S04]. The maintainer answer confirms the mechanism: nodes cook
  when viewed in the editor *or* used downstream — i.e. previewing a scene
  costs real GPU/CPU [S04].
- Resolume's own Wire needed, by 7.20, CTRL+F node search "instead of zooming &
  panning your way around a big spaghetti patch," a Node Stats panel to find
  bottlenecks, and a 7.24 "Wire Patch Navigator… to quickly pan and zoom in
  and out of your giant spaghetti patches" [S01][S02]. Tooling added to survive
  your own graph is a cost, not a feature.
- Wire 7.20.0 shipped with crashes on the most basic nodes: "Creating a Time
  node crashes Wire 7.20.0," ISF shader crashes, frozen Join in trigger mode,
  hangs in Spokes/Bag [S01]. 7.24 still lists Wire crashes on corrupt video,
  broken via Random node, patches failing to open [S02]. Node flexibility =
  combinatorial crash surface.
- Hiring signal: forum users advertise to *hire* Wire developers because
  "I am not able to produce the correct workflow in the Wire program" for a
  basic alpha-transition patch whose spec "is likely already done… just a few
  finishing touches" (Resolume forum thread surfaced in search). When users must
  hire specialists for a stinger transition, the graph has failed the live
  usability test.

**Verdict for OpenVJ.** Nodes are a build-time/post-show tool. As the *live*
mental model they lose to layers/clips on predictability, recovery, and
operator speed. Keep OpenVJ's primary surface clip/layer-first; graphs belong
behind presets the operator does not have to rewire mid-set.

### C2. "More nodes/operators = more capability, so expose everything"

**Steelman.** A complete operator library future-proofs the tool; users can
build anything without waiting for a release.

**Evidence against.**
- TouchDesigner veterans warn first-timers directly: "give yourself at least
  twice the time you expect," "mindful optimization often takes time to ensure
  that you're back up to ideal performance frame rates," and "I generally
  dislike the practice of using the Touch UI during shows… opening the network
  editor starts a cascade of operations that cook all manner of operators and
  place unneeded elements into both CPU memory and into VRAM — resources you
  can't recover unless you restart in perform mode" [S03].
- The standard optimizations are themselves anti-patterns under pressure:
  toggling cooking "may cause pause when re-enabled," and the 1×1-texture
  VRAM-freeing trick "will fragment your GPU memory more and more… causing
  hiccups when all the required memory has to be allocated again" [S05]. A
  tool whose documented performance fixes cause hitches live is mis-shaped for
  live work.
- Resolume compositions grew to "more than 40 layers and 900+ columns," taking
  "8 minutes to load" (beta tester), with UI reacting "poorly with composition
  with many columns (900+) when clips transition" [S02]. Scale without
  guardrails converts directly into load-time and interaction failures.

**Verdict.** Ship a small, fast, *curated* node/effect set. Every exposed node
is a promise to cook, compile, and debug it at 2 a.m. Prefer 26 boring effects
that always render over 200 that can deadlock.

### C3. "AV1/HEVC/10-bit everywhere is obviously better — do it by default"

**Steelman.** AV1/HEVC give ~30–50% bitrate savings at equal quality; 10-bit
kills banding on LED walls and HDR pipelines. Modern GPUs have hardware
encoders/decoders. Not supporting them looks dated.

**Evidence against.**
- Hardware AV1 ≈ hardware HEVC in practice. Tom's Hardware: "for all the hype
  about AV1 encoding, in practice it really doesn't look or feel that
  different from HEVC," differences of 1–3 VMAF points depending on vendor,
  with AV1 support still spotty ("Try dropping an AV1 file into Adobe
  Premiere") [S07]. The arXiv benchmark agrees: negligible RD improvement
  between hardware *generations*; gains come from the codec step, and hardware
  encoders even lag Intel in some comparisons [S08].
- Software AV1 is not realtime. On an i9-14900K system, SVT-AV1 never exceeded
  **0.594× realtime**; at CRF 60 the VMAF "fell off a cliff" despite ~2× speed
  [S09]. The arXiv study needed preset 8 on an i7-13700H just to hold 1080p60
  software AV1, consuming 67.4% CPU / 102 W vs ~5% / 28–40 W for hardware
  encoders [S08]. For a live tool, software-AV1-anywhere is a CPU bonfire.
- 10-bit is not free. NVIDIA's own per-engine numbers: AVC 903 fps vs HEVC
  1641 vs **HEVC Main10 1520** (Ada) — Main10 decode is ~7% slower than 8-bit
  HEVC even in dedicated hardware, before any format conversion in your
  pipeline [S10]. Resolume 7.24's 10-bit launch admits the whole chain must
  align — "content, codecs, composition, cables, connectors, configuration —
  all these C's need to line up" — i.e. most real rigs will silently fall back
  to 8-bit while paying the complexity [S02].
- Inter-frame codecs fight live triggering: H.264/HEVC "inter-frame
  compression… CPU must constantly decode surrounding frames" on jumps/reverse,
  causing "stuttering and dropped frames"; intra-frame DXV/HAP let a laptop
  "trigger dozens of video layers simultaneously" [S06]. For VJing, the
  *old-fashioned* codec choice wins on the metric that matters (trigger
  latency), not bitrate.

**Verdict.** Default to H.264 hardware encode + intra-frame/GPU-friendly
playback for live. Offer AV1/HEVC/10-bit as opt-in export paths only, never as
the live default, and never via software encoders on the show machine.

### C4. "Dynamic resolution solves weak-GPU shows"

**Steelman.** Scale render resolution to hold target fps; degrade gracefully
instead of dropping frames. Every modern engine ships it.

**Evidence against.**
- Temporal AA + DRS visibly shakes: "every time it changes resolution, the
  screen seems to violently shake / flicker for one frame… subtle but
  nauseating displacement… physically hurts eyes," reproduced with a hand-rolled
  scaler, absent with FXAA/MSAA, present with TXAA [S11]. Any temporal-history
  effect (TAA, feedback, trails) inherits this.
- Naive controllers oscillate. In PZ_Optimization's controlled tests, a PI
  controller hit **19.9 reversals/s** and a naive "urgent drop" saw-toothed at
  **12 reversals/s**; even pinned at 50% scale, 26% of frames stayed late
  because spikes were bake/streaming costs resolution cannot fix — "a
  controller that chases them only costs resolution" [S12].
- The loop is structural: "If the game raises resolution too quickly after a
  recovery, the GPU load rises again, the frame misses its target again, and
  the scaler lowers resolution again. That oscillation can feel like subtle
  pulsing in both sharpness and motion" [S13]. DRS also cannot fix non-pixel
  bottlenecks: "if you're bottlenecked by vertex shader… reducing the
  resolution wouldn't actually help" and "hysteresis is not enough" [S14].
- Spatial upscalers hide nothing: switching 60%↔100% produced an **87–110%
  sharpness jump in one frame** (FSR1/bicubic SSIM 0.739–0.768) [S12]. On a
  club LED wall or a recorded stream, that pumping *is* the artifact.

**Verdict.** DRS is a post-hoc rescue, not a design strategy. OpenVJ should
ship *fixed-scale presets* (operator-chosen, show-tested) and treat any
auto-scaler as opt-in, hysteresis-heavy, min-clamped, and disabled whenever a
temporal effect is on the stack. Never let it oscillate audibly/visibly live.

### C5. "Virtual-camera output is just another sink — easy win"

**Steelman.** Exposing OpenVJ as a webcam gives Zoom/Teams/OBS users instant
value; it's "just" a frame sink.

**Evidence against.**
- It breaks in ways record/preview don't. OBS forum: virtual camera outputs
  "**5–6 fps**, making the video appear very choppy. It looks fine in OBS, and
  records fine to a file" — codec/bitrate/resolution changes did nothing;
  "basically unusable" [S18]. The bug lives in the consumer's polling clock,
  not your render.
- Windows exposes two incompatible stacks. OBS's Windows virtual camera is
  **DirectShow-only** ("no Media Foundation implementation," still true in
  2025–26 per maintainer replies), delivering one frozen frame to Qt5/AmCap
  clients [S17]. Shipping a DirectShow filter in 2026 means inheriting a dead
  API's quirks; shipping MF means Win11-only complexity.
- Independent postmortem (PushFPS/Veyra): producer and DirectShow filter each
  poll "latest frame" on unsynchronised clocks → frame duplication/skips that
  worsen with rate (4×120 fps: 60 dup + 61 skipped + 107 wrong of 443 steps);
  adaptive delay drifting 2 ms/2 s crossing OBS's sampling instant caused
  *strings* of duplicates; fix required an ordered 6-frame ring protocol,
  consumer-registered fps, beat-phase alignment via `obs_get_video_frame_time`,
  monotonic-timestamp surgery [S15]. This is a mini realtime-systems project,
  not a sink.
- Tearing leaks through capture paths: OBS #11417 documents vsynced content
  tearing with VAAPI on AMD 7000 ("top half appears to be from the future"),
  with maintainers concluding OBS has no control and advising against B-frames
  on that stack [S16]. Camera-captured output inherits driver/encoder tearing
  you cannot fix from the app layer.

**Verdict.** Treat virtual camera as its own subsystem with its own budget,
protocol, and test matrix (consumer fps negotiation, ordered ring, phase
lock). If OpenVJ cannot fund that, record + NDI/Spout + window capture beat a
flaky webcam every show night. Do not promise "webcam in an afternoon."

### C6. "Freeze the plugin SDK/ABI early so the ecosystem can build"

**Steelman.** A stable ABI from day one attracts plugin authors; versioning
later fragments the ecosystem.

**Evidence against.**
- Freezing prose you haven't implemented is fiction. transtyle's ADR-0011
  audit found its documented plugin contract "materially diverges from what
  the shipped exporters implement," so it **explicitly deferred the plugin API
  freeze**: "you cannot freeze a contract the implementation does not honor,"
  and the fix is to reconcile spec with a real external implementer *before*
  freezing [S21]. The cost accepted — first pilot runs against a
  not-yet-frozen API — is "the correct order."
- The maintenance bill is permanent once frozen: additive-only changes,
  dual-version adapters, load-time rejection, conformance suites, deprecation
  windows (the general pattern documented across the plugin-versioning
  literature surfaced in search). TouchDesigner/Resolume Wire show the user-
  facing version of this: patches break across versions (7.24: "Some nodes
  give errors when opening patch"), and authors only learn after upgrading.

**Verdict.** OpenVJ Plugin.Contract should stay explicitly *unstable* until
(a) ≥2 external plugins exist, (b) a conformance suite runs them in CI, and
(c) OpenVJ 1.0 ships. Freeze the *preset/scene JSON schema* (user data) early;
freeze the *code ABI* late. Conflating the two is the classic trap.

### C7. "Avalonia/.NET means macOS + Android ports are nearly free"

**Steelman.** One C# codebase, Skia rendering everywhere — port the UI once,
add platform backends incrementally, triple the market.

**Evidence against.**
- Microsoft's own experiment: agents made a second platform UI cheap to
  *build* (~3 days), but owning it cost **1.36–1.72×** per feature (model
  minutes 87.6→121.2, lines 2,027→2,795, defects 13→19), total product code
  grew 26.1%, and verification (616 coordinator minutes) exceeded
  implementation (209) [S22]. "Agents made writing code cheap. They didn't
  make reviewing, testing, and owning it cheap."
- For OpenVJ the expensive parts are precisely the non-shared ones: D3D12 vs
  Metal render backend, MF vs AVFoundation capture, WASAPI vs Core Audio,
  WinMM vs CoreMIDI, vcam COM proxy vs nothing. Avalonia shares the *shell*;
  the GPU/capture/encode core — the product — does not port. Each additional
  OS doubles the golden-frame/device test matrix for the riskiest code.

**Verdict.** Windows depth first is correct for OpenVJ. macOS/Android are
new backends, not recompiles; budget them as such (separate milestones,
separate rigs, separate sign-off), or don't promise them. A second platform
at half quality costs more reputation than it earns users.

### C8. "Show the operator every metric — fps, GPU, per-node load, everything"

**Steelman.** Telemetry prevents surprises; if the operator can see the
bottleneck they can fix it live.

**Evidence against.**
- "Wall of Graphs": dashboards accrete one graph per incident until they hold
  ~600 graphs; "the cognitive load of knowing what is important… slows them
  down, and may cause a misstep while investigating an outage at 3am," defended
  only by sunk cost [S19]. Grafana's guidance is identical: dashboards "should
  reduce cognitive load, not add to it," and a dashboard without a single
  question shouldn't exist [S20].
- Resolume already learned this empirically: 7.20 replaced a lone FPS counter
  with a restrained bottom bar (FPS + GPU/CPU/RAM) and a *separate* Wire Node
  Stats panel — i.e. overview glanceable, detail on demand [S01]. TouchDesigner's
  Performance Monitor is a diagnostic dialog, not a HUD, precisely because
  cook-time internals are expert-only [S04][S05].

**Verdict.** OpenVJ live HUD = 4 golden signals max (fps/frametime, GPU time,
dropped frames, audio level). Per-node/per-effect stats belong behind a
toggle/dialog, never on the performance screen. Every always-on metric must
name the operator action it triggers; otherwise delete it.

### C9. "Simple presets are a crutch — real users want full control"

**Steelman.** Presets limit expression; power users resent being funnelled.

**Evidence against.**
- Returning users keep choosing the simple path. Clip tools win on
  predictability and "trigger instant stings in sync with the beat" [S06];
  Resolume's growth pain came from *too much* composition surface (900+
  columns, 8-minute loads), and its mitigations were load-time and
  state-indicator fixes, not more freedom [S02].
- The recovery test is decisive live: wrong clip → one key fixes it in a
  clip grid. Wrong node → you are debugging a graph while the DJ plays.
  TouchDesigner guidance to avoid the Touch UI live exists because recovery
  in a graph during a show is unrealistic [S03].

**Verdict.** Presets/scenes that recall a whole show state in one action are
a core feature, not a beginner mode. Full patching is an authoring mode;
performing mode should be preset-and-fader only.

---

## 3. Findings summary (cited)

1. **Live usability favours clips/layers.** Predicatable pre-rendered frames
   and one-key recovery beat graph flexibility mid-set [S06][S03].
2. **Graphs tax idle scenes.** Editor viewing cooks operators; background
   scenes leak CPU/VRAM and jam switches [S04][S03].
3. **Graph scale breaks tooling.** Spaghetti navigation, search, navigators,
   and stats panels are admissions, not amenities [S01][S02].
4. **AV1 hardware ≈ HEVC hardware; AV1 software ≠ realtime.** Gains are
   codec-sized, not generation-sized [S07][S08][S09].
5. **10-bit costs end-to-end alignment for a fallback-prone benefit**
   [S02][S10].
6. **DRS oscillates and fights temporal effects.** Reversal rates in the
   double digits/s, one-frame shake with TAA, visible sharpness pumping
   [S11][S12][S13][S14].
7. **Virtual camera is a realtime protocol project**, with dead-API
   (DirectShow) and consumer-clock failure modes record/preview never see
   [S15][S17][S18], plus un-fixable driver tearing paths [S16].
8. **Premature ABI freeze locks fiction.** Defer until real external plugins
   + conformance suite exist [S21].
9. **Extra platforms multiply verification, not just code** [S22].
10. **Metrics overload slows triage.** Golden signals up front, detail on
    demand [S19][S20][S01].

---

## 4. Explicit "do NOT do X" list for OpenVJ

1. **Do NOT make the node/control graph the primary live surface.**
   Reason: background cooking, spaghetti navigation, and mid-show debugging
   [S01][S03][S04]. Primary = decks/layers/clips + presets; graph = authoring.
2. **Do NOT expose an unbounded operator/effect library at launch.**
   Reason: every node is a live crash/cook surface; Wire/TD fix lists are
   dominated by node bugs [S01][S02][S05].
3. **Do NOT allow compositions of arbitrary size without guardrails.**
   Reason: 40 layers/900 columns already breaks load and UI in Resolume
   [S02]. Cap/warn with load-time estimates.
4. **Do NOT default live encode to AV1 or HEVC, and never software-encode
   live.** Reason: HW AV1≈HEVC [S07][S08]; SW AV1 <0.6× realtime [S09].
   Default H.264 HW; AV1/HEVC = offline export only.
5. **Do NOT make 10-bit the default pipeline.** Reason: whole-chain alignment
   requirement + Main10 cost [S02][S10]. 8-bit live; 10-bit opt-in path.
6. **Do NOT use inter-frame codecs (H.264/HEVC MP4) as the live clip format
   without transcode guidance.** Reason: seek/reverse decode stalls [S06].
   Recommend/prioritise intra-frame GPU codecs (DXV/HAP-class) for clips.
7. **Do NOT ship always-on dynamic resolution.** Reason: oscillation,
   TAA shake, sharpness pumping [S11][S12][S13]. Ship fixed scale presets;
   any autoscaler must be opt-in, deadband+hysteresis+rate-limited,
   min-clamped, and auto-disabled with temporal effects [S12][S14].
8. **Do NOT promise a virtual camera as a simple sink.** Reason: consumer-
   clock duplication/skip, DirectShow dead-end, ordered-ring protocol needed
   [S15][S17][S18]. Either fund it as a subsystem with fps negotiation +
   phase-locked delivery, or ship record/NDI/Spout first.
9. **Do NOT freeze Plugin.Contract ABI before external plugins + CI
   conformance exist.** Reason: frozen fiction problem [S21]. Version the
   preset schema early, the code ABI late.
10. **Do NOT start macOS/Android until Windows passes its frame budgets on
    minimum hardware.** Reason: backends don't port; verification multiplies
    [S22]. Depth on one OS beats half-depth on three.
11. **Do NOT put per-node/per-effect telemetry on the live HUD.**
    Reason: wall-of-graphs triage slowdown [S19][S20]. HUD = golden signals;
    detail behind a diagnostic toggle [S01].
12. **Do NOT require patching/graph editing during performance.**
    Reason: Touch UI live is explicitly discouraged by veterans [S03].
    Perform mode = presets, decks, faders, one-key blackout/recovery.
13. **Do NOT chase bitrate/codec fashion over trigger latency.**
    Reason: live metrics are latency, recovery, and zero-jam hours [S06][S18].
14. **Do NOT hide load/save/deck-switch state.** Reason: Resolume had to add
    busy indicators because silent multi-minute loads read as crashes [S02].
    Always show progress; never block the UI thread silently.

---

## 5. Gaps & caveats

- **No OpenVJ-specific measurements.** All evidence is from peer tools
  (Resolume, TouchDesigner, OBS) and adjacent realtime engines (Unreal/Unity).
  Transfer risk: OpenVJ's graph is a *control* graph, not a full media graph;
  C1/C2 apply with less force if OpenVJ keeps media on the layer path.
- **TouchDesigner fetches render blank** in the fetcher; S03–S05 claims rely
  on search-excerpt text of those threads (phrases quoted verbatim). A human
  re-check of the three threads is recommended before citing externally.
- **"Resolume AVB failure"** (per lane prompt): no canonical postmortem under
  that name was found in search; treated here as shorthand for Wire-version
  breakage/instability evidence in S01/S02. Flagged rather than invented.
- **No isolated macOS/Android cost study** specific to VJ backends; C7
  generalises from Microsoft's cross-platform experiment [S22] plus OpenVJ's
  known Windows-only subsystems (D3D12/MF/WASAPI/COM vcam per AGENTS.md).
- **DRS evidence is games/web**, not VJ-specific; but the mechanisms
  (temporal history, feedback-loop oscillation, non-pixel bottlenecks)
  [S11][S12][S14] transfer directly to any temporal VJ effect chain.
- **Benchmark ages vary** (Tom's Hardware 2023, arXiv 2025, NVIDIA SDK
  current). Direction of results (HW≈HW, SW AV1 slow) is consistent across
  all three; absolute fps will drift with hardware generations [S07][S08][S10].
- **Virtual-camera consumer diversity** (Zoom/Teams/Chrome) is under-tested
  even in the PushFPS postmortem — beat alignment there only covers OBS/libobs
  consumers [S15]. OpenVJ would face the same long tail.

---

*End of L14. Skipped: OpenVJ's own profiling (out of lane scope); risk: peer-tool
evidence may overstate costs for OpenVJ's narrower control-graph design — mitigated
by the verdicts keeping graphs in authoring mode rather than banning them.*
