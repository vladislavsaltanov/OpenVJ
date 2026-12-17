# L11 — Control-path latency & musical sync (OpenVJ)

Date: 2026-12-17 · Lane L11 · Method: websearch + webfetch, **20 distinct sources successfully fetched** (target 18–22). One additional source (E-RM jitter PDF) was search-discovered but its PDF fetch failed; its numbers below are flagged as search-excerpt, not fetch-verified.

OpenVJ context verified in-repo (not web): WinMM-only input at `src/OpenVJ.Platform.Win/Midi/WinMmMidiSource.cs` behind `IMidiIn` (its own comment anticipates a second adapter behind the same ring), `WinMmMidiAdapter` wired in `WindowsPlatformRig.CreateMidiAdapter()`, frame-boundary application in `src/OpenVJ.Control/Midi/ControlRouter.cs` (`ApplyMidiBatch`, render thread) and `MidiModulationInput.Apply(batch, deltaSeconds)`, `TransportClock` (`src/OpenVJ.Control/Transport/TransportClock.cs`) with anchor-based beat position, Tap window = 8 intervals, `Poll()` once per frame, no MIDI Clock slave yet.

## Sources (20 fetched, distinct)

| # | Source | URL |
|---|---|---|
| S1 | Microsoft, About Windows MIDI Services | https://microsoft.github.io/MIDI/ |
| S2 | Microsoft DevBlog, Windows MIDI Services Oct 2024 Update (Pete Brown) | https://devblogs.microsoft.com/windows-music-dev/windows-midi-services-oct-2024-update/ |
| S3 | microsoft/MIDI issue #56 "Ensure Latency, Jitter, Throughput are as good or better than WinMM" (closed Apr 2024) | https://github.com/microsoft/MIDI/issues/56 |
| S4 | Windows MIDI Services Overview (service/transport/transform architecture) | https://microsoft.github.io/MIDI/overview |
| S5 | MidiClock SDK reference (100 ns ticks, timer-period caveats) | https://microsoft.github.io/MIDI/sdk-reference/MidiClock |
| S6 | MidiEndpointConnection SDK reference (timestamped send, handler-fast rule) | https://microsoft.github.io/MIDI/sdk-reference/MidiEndpointConnection |
| S7 | JUCE forum, high-accuracy MIDI-only scheduling (960 µs/byte, PLL needed) | https://forum.juce.com/t/high-accuracy-scheduling-for-midi-only-so-no-audio-interface-or-process-block-callback/63659 |
| S8 | Cantabile blog, MIDI Clock Sensitivity (averaging → DLL) | https://www.cantabilesoftware.com/blog/midi-clock-sensitivity-303e4feccfce/ |
| S9 | Zynthian discourse, "No more jitter when syncing to external MIDI clock" (2nd-order PLL simulation) | https://discourse.zynthian.org/t/no-more-jitter-when-syncing-to-external-midi-clock/13812 |
| S10 | Dan Luu, Computer latency 1977–2017 (frame-boundary + buffered frames) | https://danluu.com/input-lag/ |
| S11 | Allen Pestaluky, why no 0 ms input lag (scanout table) | https://allenwp.com/blog/2020/11/12/why-are-there-no-tvs-or-monitors-that-have-0ms-input-lag/ |
| S12 | InputLag.app, Input Lag vs FPS (sampling-delay math) | https://inputlag.app/guides/input-lag-vs-fps |
| S13 | Meier et al., Real-Time Beat Tracking with Zero Latency (TISMIR 2024) | https://transactions.ismir.net/articles/10.5334/tismir.189 |
| S14 | Glover et al., Real-time onset detection (Springer 2011) | https://link.springer.com/article/10.1186/1687-6180-2011-68 |
| S15 | Tonalux, Zipper Noise & the One-Pole Filter (2026) | https://tonalux.org/blog/zipper-noise-parameter-smoothing-dsp |
| S16 | JUCE forum, Reducing Zipper Noise (gain-ramp / one-pole / LinearSmoothedValue) | https://forum.juce.com/t/reducing-zipper-noise-in-volume-and-pan-changes/4372 |
| S17 | Neil Robertson, First-Order IIR Filter (DSPRelated) | https://dsprelated.com/showarticle/1769/the-first-order-iir-filter-more-than-meets-the-eye.php |
| S18 | Midilize, How to Fix MIDI Latency on Mac (USB 1–3 ms, BLE 5–15 ms, DIN ≈1 ms/NoteOn) | https://midilize.com/guides/midi-latency-mac |
| S19 | Sound On Sound, Truth About Latency Pt.2 (2002 measured WinMM-era thru/jitter) | https://www.soundonsound.com/techniques/truth-about-latency-part-2 |
| S20 | aud_midi_apple 0.1.2 (pub.dev, verified CoreMIDI scheduled-send medians 26–30 µs) | https://pub.dev/packages/aud_midi_apple/versions/0.1.2 |

Search-only (fetch failed, flagged wherever used): E-RM, "The Impact of Clock Jitter on MIDI syncable DAWs" (Rest, 2014) — https://www.e-rm.de/data/E-RM_report_Jitter_02_14_EN.pdf

## Findings

### 1. WinMM vs Windows MIDI Services (UMP) — latency

- **Microsoft claims, no published paired numbers.** S1: new infrastructure "much faster at sending and receiving," "no built-in speed caps," jitter "in the low microsecond range even without any compensation," incoming messages timestamped by the service, outgoing schedulable by high-resolution timestamp. S3 is the only quantitative-adjacent artefact: issue #56 closed Apr 2024 with the single comment "Testing has shown that we're as fast or faster for USB MIDI in WinMM today" — **no dataset, device, or ms values published**. Treat "≥ WinMM, µs-class jitter" as vendor assertion, not measurement.
- **Architecture that plausibly delivers it:** `midisrv.exe` mediates all endpoints; WinMM and WinRT MIDI 1.0 APIs are repointed to the service (multi-client for free, no app change) [S4]; new UMP driver uses a cross-process buffer "faster than the approach used with MIDI 1.0 drivers" [S4]; inside the service everything is UMP, scheduler is a Transform [S4]. S2 notes the old WinMM couldn't support "timestamps and scheduled messages" — that is the real delta, not raw throughput.
- **Timestamp resolution ≠ scheduling resolution.** `MidiClock` ticks are 100 ns (QPC) [S5], but waits default to a ~15.6 ms timer period unless the process calls `BeginLowLatencySystemTimerPeriod` (~1 ms), and that does **not** speed the service-side scheduler [S5]. Incoming timestamping is service-side, so this caveat hits OpenVJ's own polling/sleep loops, not message stamps.
- **Handler discipline matters more than stack:** service waits for the `MessageReceived` handler to finish before delivering the next message; docs explicitly say copy-to-own-queue if slow [S6] — exactly OpenVJ's lock-free-ring → frame-boundary design.
- **Historical WinMM baseline (aged, directional only):** S19 measured software-Thru spreads of 3.5–5.0 ms (Sonar 2.0/Win98SE), 3.7–3.8 ms (Cubase SX/XP, PCI iface), 4.8–6.7 ms (USB iface/XP), jitter ~2–3 ms, occasional jumps pre-fix. 2002 drivers/USB1.1 — unusable as 2026 absolute numbers, useful as "WinMM-era jitter was single-digit ms, not tens."
- **Device/transport floor dominates the stack delta:** USB hardware→OS 1–3 ms, DIN ≈0.96 ms/byte on the wire (3-byte NoteOn ≈1 ms, a 5-note chord ≈5 ms serialised) [S18][S7]; BLE MIDI adds 5–15 ms with jitter [S18]. Modern UMP removes the DIN/USB-FS speed cap [S2] but a MIDI-1.0 controller still quantises CC to 7 bits (see §4).
- **CoreMIDI comparison point (for the planned macOS adapter):** scheduled sends measured 12–57 µs late, medians 26/30 µs over virtual ports; taps delivered in 35 µs [S20]. CoreMIDI processing <1 ms in normal conditions [S18]. µs-class OS scheduling is achievable on both platforms; neither is the bottleneck at frame rates (see §3).

### 2. MIDI Clock (24 ppqn) jitter & slave algorithms

- Tick period: 60/(BPM·24) — 20.8 ms @120 BPM, 17.9 ms @140, 12.5 ms @200. A 1 ms-accuracy timer therefore rounds a 140 BPM tick (17.857 ms) to 17 or 18 ms → 147 or 139 BPM; jittery-but-average-clean sending plus a smoothing receiver is the standard answer [S7].
- **E-RM measurements (search-excerpt, fetch failed — treat as lower-confidence):** Ableton Live as master at 120 BPM produced cycle-to-cycle clock jitter with peaks of **−38 ms** (larger than the 20.1 ms tick itself); slave beat-offset std ≈2.28 ms, peaks ≈9 ms through a pro interface, settling offsets −7…−8 ms through a cheap USB-MIDI converter (lost ticks → PLL re-locks at unknown phase). With a jitter-free master (400 ns C2C), beat-offset spread fell ~48× to **210 µs**. Conclusion in-paper: residual jitter is mostly slave DAW + interface + driver.
- **Naive interval timing is unusable:** a 2 ms jitter at 120 BPM makes beat-by-beat tempo swing ±14% (≈104–136 BPM) [S9]. Any consumer that derives BPM per-tick (delay sync, autopilot clip lengths) will audibly/visibly wobble.
- **What works — DLL/PLL with two bandwidths:** Cantabile replaced interval averaging with a Delay Locked Loop, explicitly "more stable," plus a sensitivity/stability setting because tempo-sensitive plugins glitch on jittering BPM [S8]. Zynthian's replacement `onExtClock()` (simulated, 48 kHz/256-frame): second-order loop, **2 Hz bandwidth while acquiring (first 2 beats / after large error), 0.5 Hz once locked**; ticks neither skipped nor duplicated; 120 BPM + 2 ms jitter → displayed 119.7–120.2 BPM, phase error RMS 0.45 ms / max 1.3 ms; with period-quantised timestamps RMS 0.35 ms. Large jumps (120→90, 174↔60) re-converge; 3 consecutive same-direction errors trigger period re-estimate; **4 missed pulses → unlock, free-run at last tempo** [S9].
- **Master-clock sending:** OS timestamp scheduling (not app timers) is the reliable path; receiver PLL is assumed anyway [S7]. For OpenVJ as *slave* this is the whole design; as *master* (sending clock to DAW/hardware) it means using WMS scheduled sends, never a UI/thread timer.

### 3. Frame-boundary quantisation cost (OpenVJ applies control at frame boundary)

Sampling delay is uniform on [0, framePeriod], mean = half a frame [S12][S10]:

| Rate | Period | Mean wait | Worst |
|---|---|---|---|
| 60 fps | 16.67 ms | **8.33 ms** | 16.67 ms |
| 120 fps | 8.33 ms | **4.17 ms** | 8.33 ms |
| 144 fps | 6.94 ms | **3.47 ms** | 6.94 ms |

- This is *in addition to* scanout: a centre-screen change appears ~half a frame after frame start on a top-to-bottom panel (avg frame-transmission contribution 8.3/4.2/3.5 ms at 60/120/144 Hz) [S11], and typical OS stacks add ~2 buffered frames beyond the naive wait (LuU's 24→165 Hz sweep: 90 ms improvement vs 18 ms predicted ⇒ ≈2 frames buffered) [S10]. TouchDesigner practitioners report the same floor: minimum latency ≈1 frame at max FPS (16 ms @60) [search-excerpt, TD forum].
- **Frame quantisation dominates the MIDI stack delta by an order of magnitude:** mean 8.3 ms @60 fps vs ≤1–3 ms device+OS and µs-class service jitter [S1][S18][S20]. Optimising WinMM→UMP before addressing buffering/frame rate is optimising the smallest term.

### 4. LFO/modulation smoothing & zipper noise (visual analogue)

- 7-bit MIDI CC = 128 steps per full travel; each step is a discontinuity → clicks in audio, visible stair-stepping/judder in visuals [S15]. UMP/MIDI 2.0 CC is 32-bit [S2][S6] — migration eventually deletes this problem at the source for capable controllers, but the installed base is 7-bit.
- Standard fix is a one-pole (exponential) smoother on the *parameter*, `y += α(target−y)`, `α = 1−exp(−2πf_c/f_s)` [S15][S17]; smooth the user parameter (e.g. Hz, gain), **never** smooth derived filter coefficients directly [S15]. JUCE practice converges on the same two options: per-sample one-pole, or linear gain-ramp over the block [S16].
- Numbers [S15]: f_c=10 Hz ⇒ τ≈16 ms to 63%, ≈73 ms to 99%. Practical band 5–20 Hz (1–5 Hz feels sluggish, 50+ Hz still clicks). Cost ≈3 FLOPs/sample/param.
- **Translated to OpenVJ's per-frame control rate:** at 60 fps the same one-pole with f_c=10 Hz has α_frame = 1−2π·10/60 ⇒ α≈0.65/frame — i.e. 63% in 1 frame, 99% in ~4–5 frames (73 ms). At 120 fps α≈0.41/frame, same time constants. Smoothing in the *time* domain (τ ms) rather than α-per-frame keeps behaviour frame-rate-invariant — the pole-matching form α=1−exp(−T/τ) [S17 discussion]. Recommendation: τ≈5–15 ms (f_c≈10–30 Hz) for continuous CC→effect mappings, **zero smoothing for toggles/gates/bypass** (a gate through a 10 Hz one-pole smears 16th-note strobes), and smooth LFO/audio-envelope sources only if the source itself is stepped (MIDI), not if it's already continuous (LFO phase, FFT bands).

### 5. Beat tracking from audio envelope — latency

- Frame-size floor: latency ≥ one frame period T=M/F_s; 512 @44.1 kHz = **11.61 ms** [S13]. Onset peak-picking needs the *next* frame to confirm a local max ⇒ total ≈2 buffers = **23.2 ms** (1,536 samples = 34.8 ms for the sinusoidal PAD variant); "real-time" onset systems are conventionally budgeted ≤50 ms [S14].
- Published online trackers: RNN-PLP-On 11.61 ms @ F1 74.72% (GTZAN); BEAST-1 46.44 ms @ 80.04%; Böck-FF 46.44 ms @ 74.18% [S13]. A 46 ms tracker delay is perceptible as a distinct event — unsuitable for tight audio/visual sync without compensation.
- **Lookahead is nearly free:** shifting the decision line 1 frame (11.61 ms) ahead costs −0.04% F1 and yields mathematical zero latency; 10 frames (116 ms) costs −0.41%; degradation only bites ≥50 frames (580 ms, −2.3%) [S13]. For OpenVJ: a beat predictor that fires 1–2 audio-frames early, combined with frame-boundary quantisation, lands the *visual* on the beat instead of after it. Kernel/context size (PLP uses 4–12 s windows, 6 s default) trades tempo-change responsiveness, not latency [S13].
- Implication for OpenVJ's existing design: envelope→beat must budget **audio buffer (WASAPI, device-dependent, unmeasured here) + FFT frame 11.6 ms + peak-pick 11.6 ms** before any control-graph cost. Tap BPM and MIDI Clock slave bypass the audio path entirely — another reason clock slave is attractive (§Implications).

## Counter-evidence & weaknesses

- **No independent WinMM-vs-WMS benchmark exists in the fetched set.** S3's closure is assertion-only; S1/S2 are vendor pages. The "µs jitter" claim [S1] is unaccompanied by a dataset. Any OpenVJ decision needing a number must measure locally (loopback endpoint + `MidiClock.Now` stamps exist precisely for this [S4][S5]).
- **S19 is 2002** (Win98SE/XP, USB 1.1, class drivers of the era). Directionally useful (jitter was ms-class, driver-dependent), not a 2026 baseline.
- **E-RM numbers are search-excerpt only** (PDF fetch failed) and from Ableton Live 9 @50% CPU in 2014. The −38 ms C2C peak and 2.28 ms std are plausible and consistent with S7/S9 theory, but unverified at fetch level — flagged accordingly.
- **S9's PLL results are simulation**, not hardware loopback; RMS 0.45 ms assumes the model in the extracted function. Still the best concrete algorithm sketch available (bandwidths, jump/loss rules).
- **CoreMIDI µs numbers [S20] are virtual-port only**; physical USB/DIN floors are ms-class [S18], so macOS advantage is in scheduling/timestamping, not transport.
- Luu's "2 buffered frames" [S10] is inferred from terminal latency on one machine/OS; present-queue depth in OpenVJ's D3D12 swapchain is OpenVJ's own choice and measurable, not inherited.

## Quantified latency budget — OpenVJ control path (estimates)

Path: controller contact → USB/DIN → OS MIDI → lock-free ring → **frame-boundary apply** → control-graph eval (incl. optional smoothing) → render/present → scanout → photons. Display GtG (~10 ms typical on a "1 ms" panel [S10]) listed separately as it is venue-hardware, not OpenVJ.

| Stage | Typical | Worst | Basis |
|---|---|---|---|
| USB controller scan/poll | 1–3 ms (use 2) | 3 ms | [S18]; DIN adds ~1 ms/NoteOn serialised [S18][S7] |
| OS MIDI delivery (WinMM today / WMS after repoint) | 1–2 ms | ~5 ms (old drivers [S19]) | [S1][S18][S19] |
| Ring → frame-boundary quantisation @60/120/144 fps | **8.3 / 4.2 / 3.5 ms mean** | 16.7 / 8.3 / 6.9 ms | [S12][S10][S11] |
| Control-graph eval | ≪1 ms | ~1 ms | zero-alloc evaluator (in-repo design); smoothing adds τ (below) |
| Optional one-pole smoothing (continuous CC only) | τ 8–16 ms to 63% (f_c 10–20 Hz) | 99% at ~36–73 ms | [S15] — *excluded from totals; apply per-mapping* |
| Present queue (1 extra buffered frame, worst-typical) | ~0–8 ms @60 | 16.7 ms @60 | [S10] inferred 2-frame buffering |
| Scanout to centre of screen | 8.3 / 4.2 / 3.5 ms mean | 16.7 / 8.3 / 6.9 ms (bottom row) | [S11] |
| **Total to photons (excl. smoothing, excl. GtG), USB, mean** | **≈24 ms @60 · ≈16 ms @120 · ≈15 ms @144** | ≈45 ms @60 | sum of means / sum of worsts |
| Display GtG (venue, additive) | +5–10 ms | +10 ms+ | [S10] |

Audio-beat path (additive instead of MIDI rows 1–3): WASAPI buffer (unmeasured, assume 5–15 ms) + FFT frame 11.6 ms + peak-pick 11.6 ms [S13][S14] ⇒ **beat-triggered visuals lag sound by ≈28–38 ms before frame quantisation**, ≈36–46 ms @60 fps mean total. A 1–2 frame lookahead predictor removes 11.6–23.2 ms of that for −0.04…−0.1% F1 [S13].

Reading of the budget: at 60 fps the two frame-rate terms (quantisation + scanout, ≈16.7 ms mean combined) exceed *all* MIDI-stack terms combined (≈3–5 ms) by ~3–5×. At 144 fps they shrink to ≈6.9 ms mean combined and the device/OS terms become comparable. Jitter (variation) is dominated by frame quantisation's uniform distribution, not by WinMM vs WMS.

## OpenVJ implications

1. **UMP migration priority: low for latency, medium for capability — do it as an adapter swap, not a rewrite.** Win11 25H2/ff. repoints WinMM onto the service already [S1][S4], so today's WinMM adapter gets multi-client and service timestamping of *delivery* without code change; what WinMM cannot give is scheduled/timestamped *sends*, UMP device discovery, and 32-bit CC [S2][S6]. Expected latency gain is sub-ms to ~1–2 ms against a 15–24 ms total — not worth a disruptive migration. It becomes worth it exactly when (a) MIDI Clock *master* sending or autopilot scheduling needs timestamped sends, or (b) 32-bit CC controllers arrive (deletes zipper quantisation at source). The existing seam (`IMidiIn` ring, `IMidiAdapter`) [in-repo] makes this a one-adapter change; CoreMIDI adapter for macOS should capture OS timestamps from day one (µs-class [S20]) even though they barely move the budget.
2. **MIDI Clock slave: worth building, but only as a PLL/DLL — naive averaging is worse than Tap.** Evidence: naive per-tick BPM swings ±14% under 2 ms jitter [S9]; averaging was abandoned by Cantabile for a DLL [S8]; a 2 Hz-acquire / 0.5 Hz-locked second-order loop holds phase to RMS 0.45 ms under the same jitter [S9]. Design (from S8+S9): ingest ticks with service timestamps (not arrival poll time), estimate period+phase in one loop, generate beats from the *predicted* grid (`TransportClock` anchor model already fits: feed it a continuously-corrected anchor instead of Tap averages), publish smoothed BPM only, handle Start/Continue/Stop + SPP for bar alignment, 3-error jump re-estimate, 4-missed-pulse unlock→free-run. This gives DAW-locked autopilot/beat effects at sub-ms phase error vs Tap's human ±10–30 ms — and bypasses the 28–38 ms audio-beat path entirely. Effort is contained (~one new `TransportClock` source mode); risk is edge-case lock behaviour, mitigated by falling back to internal clock on unlock.
3. **Frame-boundary application is correct but is the budget.** Keep it (thread-safety, spec §12.2), but: (a) expose/measure present-queue depth — dropping one buffered frame is worth more than any MIDI optimisation [S10]; (b) consider 120 Hz control-graph ticks decoupled from render on 60 Hz outputs? Quantisation mean halves (4.2 vs 8.3 ms) at trivial CPU cost for a control graph — worth prototyping; (c) never add smoothing to gates/triggers.
4. **Smoothing:** add per-mapping one-pole in the time domain (τ ms, pole-matched α=1−exp(−Δt/τ) [S17]) for continuous MIDI→parameter routes, default τ≈8 ms, none for NoteGate/bypass/toggles. Applies to `MidiModulationInput`/control-graph MidiIn node, not to LFO phase (already continuous).
5. **Beat-from-audio:** if pursued, use lookahead prediction (fire 1–2 frames early) and a stability/confidence gate [S13]; budget ≥23 ms + WASAPI and do not promise sample-tight sync. Prefer Clock slave > Tap > audio-beat, in that order.

## Gaps

- No paired, same-device WinMM vs Windows MIDI Services latency/jitter dataset (vendor assertion only [S3]).
- E-RM jitter figures unverified at fetch level (PDF fetch failed); 2014/ Live 9 provenance.
- Zynthian PLL is simulation-only; no hardware loopback validation in fetched set.
- No OpenVJ-specific measurements: WASAPI buffer latency, D3D12 present-queue depth, actual swapchain frame→photon on target displays, controller scan rates for VJ-class controllers (APC/Akai etc.).
- No VJ-tool (Resolume/TouchDesigner) measured MIDI→photon figures in fetched sources; TD forum evidence is anecdotal (fetch failed).
- BLE/network MIDI budgets for live VJ (expected 5–15 ms+ [S18]) not quantified beyond that range.
- Perceptual threshold for *visual* beat offset (vs audio's ~5 ms jitter sensitivity [S19]) not established in sources — musical-sync targets here are engineering budgets, not perception studies.

