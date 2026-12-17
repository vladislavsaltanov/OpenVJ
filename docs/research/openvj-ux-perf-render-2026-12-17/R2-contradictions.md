# R2 — Snowball / Counter Lane: Contradictions & Failure Reports vs Round-1 Top Recommendations

Date: 2026-12-17 · Lane: Round-2 counter-evidence (adversarial re-check of L12/L15/L9/L5/L7 top picks)
Method: websearch for discovery, **webfetch OPEN only** for evidence. Dedup: all URLs in L1–L16
extracted by script first (verified: 0 overlap); the 20 sources below are new distinct URLs. Failed fetches
(FFmpeg trac direct = Anubis bot wall, StackOverflow, SuperUser, Reddit ×2, Egosoft forum) are
**excluded and not cited** — see Gaps.

Round-1 recommendations under attack:

| # | Rec (source lane) | R1 confidence claimed/implied |
|---|---|---|
| 1 | Hybrid fragmented MP4 for live takes, drop `+faststart` (L12 P0) | High — "convergent industry pattern", clean-stop = regular MP4 |
| 2 | Spout-first output to OBS, sub-frame latency (L15 Rec C) | High — "primary, sub-frame", ~zero-copy |
| 3 | Producer-side continuous sinc SRC drift correction, both backends (L9 Option B) | High — "transparent at ppm ratios", lowest risk |
| 4 | Multi-rung dynamic resolution / auto-degrade (L5; L14 already warns vs always-on) | Medium-high as designed rescue |
| 5 | Keep NVENC `constqp`, do not switch to CQ (L7) | Medium-high — "KEEP constQP", warn only in prose |

---

## Sources opened (20 NEW distinct)

### Topic 1 — Hybrid/fragmented MP4 in practice

| ID | Source | URL |
|---|---|---|
| R1 | OBS Forum, "Hybrid mp4 is a lie" (Jun 2025, 2 power outages) | https://obsproject.com/forum/threads/hybrid-mp4-is-a-lie.186371/ |
| R2 | OBS Forum, "Issue With New Hybrid MP4 Files" (Aug 2024, 2 OBS crashes) | https://obsproject.com/forum/threads/issue-with-new-hybrid-mp4-files.179021/ |
| R3 | obs-studio issue #10903, Hybrid MP4 corrupting files when split by size (Jun 2024, fixed via #10904) | https://github.com/obsproject/obs-studio/issues/10903 |
| R4 | FFmpeg-devel patch thread, "disallow buggy flags combination" `hybrid_fragmented`+`faststart` (May 2025) | https://ffmpeg.org/pipermail/ffmpeg-devel/2025-May/344137.html |
| R5 | OBS KB, "Hybrid MP4 & Hybrid MOV Formats" (vendor spec, opened for its own caveats) | https://obsproject.com/kb/hybrid-mp4 |

### Topic 2 — Spout cross-GPU / latency in practice

| ID | Source | URL |
|---|---|---|
| R6 | Spout2.com, "Spout2 Black Screen on a Laptop? The Dual-GPU Fix" (Oct 2026) | https://spout2.com/spout2-black-screen-fix/ |
| R7 | Spout Discourse #617, "Spout works on desktop PC, doesn't work on notebook" | https://spout.discourse.group/t/spout-works-on-desktop-pc-doesnt-work-on-notebook-in-my-code/617 |
| R8 | Spout Discourse #641, TouchDesigner/MediaPipe SpoutCam black/pink-noise | https://spout.discourse.group/t/touchdesigner-and-mediapipe-spoutcam-connection-not-working-properly/641 |
| R9 | Off-World-Live obs-spout2-plugin releases (1.13–1.15 fixes: torn frames, blank retry, sleep/driver-reset) | https://github.com/Off-World-Live/obs-spout2-plugin/releases/ |

### Topic 3 — Continuous SRC / async drift correction artifacts

| ID | Source | URL |
|---|---|---|
| R10 | FFmpeg-trac #4131 via pipermail mirror, `aresample=async=1000:first_pts=0` out-of-sync + non-monotonous DTS (Gyan Doshi root-cause) | https://ffmpeg.org/pipermail/ffmpeg-trac/2023-December/067986.html |
| R11 | libsoxr README (raw), latency note for HQ real-time resampling | https://raw.githubusercontent.com/chirlu/soxr/master/README |
| R12 | SourceForge soxr discussion, variable-rate drift compensation clicks at 1:1 | https://sourceforge.net/p/soxr/discussion/general/thread/9f2d0a1b?limit=25 |

### Topic 4 — Dynamic resolution scaling, shipped-tool complaints

| ID | Source | URL |
|---|---|---|
| R13 | PCGamesN, Final Fantasy XVI on Steam Deck — DRS blurring in motion | https://pcgamesn.com/steam-deck/final-fantasy-xvi-demo-performance |
| R14 | Wccftech (citing Digital Foundry), FFXVI performance mode drops to 720p + FSR 1 mediocre upscaling | https://wccftech.com/final-fantasy-xvi-resolution-drops-as-low-as-720p-in-performance-mode-uses-amd-fsr-1/ |
| R15 | GameRant, Horizon Forbidden West PC settings — "Disable [DRS] as turning it on caused the game to look extremely grainy" | https://gamerant.com/horizon-forbidden-west-best-pc-settings-visual-performance |
| R16 | Digital Foundry, Horizon Forbidden West PC settings — DRS "game-changing" with DLSS on PC, yet unsustainable even at 720p/lowest on Steam Deck; XeSS soft/smearing | https://www.digitalfoundry.net/articles/digitalfoundry-2024-horizon-forbidden-west-the-best-pc-settings-look-a-lot-like-guerrillas-choices-for-playstation-5 |

### Topic 5 — NVENC constQP on noisy/grain content

| ID | Source | URL |
|---|---|---|
| R17 | rigaya/NVEnc issue #552, "Parameters to obtain more grain" (NVEnc owner replies) | https://github.com/rigaya/NVEnc/issues/552 |
| R18 | TokDL, "How to Add Film Grain to a Video: A Measured Guide" (Oct 2026, libx264 measured curve) | https://tokdl.com/add-film-grain-to-video |
| R19 | NVIDIA Developer Forums #331787, NVENC tune in constqp mode (RTX 5090, `-qp 1` sizes) | https://forums.developer.nvidia.com/t/nvencs-tune-parameter-results-in-lower-quality-in-constqp-mode-for-av1-encoding/331787 |
| R20 | OBS KB, "Advanced NVENC Options (31.0)" — new capped VBR-target-quality mode added because CQP is unbounded | https://obsproject.com/kb/advanced-nvenc-options |

**Count: 20 NEW distinct sources.**

---

## Findings (contradictions, per topic)

### T1. Hybrid MP4: clean-stop compat is real; crash-recovery promise fails at the editor door

- **Unfinalized hybrid files play in VLC but not in editors — repeatedly, in current OBS.** After two
  power outages an user reports the hybrid recording is "totally unusable in any software. The only
  thing I can do is view it with VLC" and had to screen-record it to edit [R1]. Crucially, the
  prescribed recovery also failed for them: OBS remux returned "Recording remuxed, but the file may
  be incomplete" and "I don't even get my remuxed file saved at all" [R1]. A second user, after two
  OBS crashes while recording hybrid MP4, "can view the recording in VLC but cannot import it into
  any video editors, be it Resolve or Adobe Premiere", explicitly contrasting this with MKV, where
  crashed recordings *were* importable [R2]. Forum answer: use OBS File > Remux Recordings first,
  preferably to `.mov` because MP4 codec set excludes PCM [R2] — i.e. recovery is a manual,
  container-specific extra step, not the seamless property L12 implies.
- **Split recordings corrupt from segment 2 onward.** With split-by-size enabled, "only the first
  file is not corrupted": VLC plays all, but HandBrake refuses files from the second cut on,
  DaVinci Resolve shows only the first seconds then renders black, and Shutter Encoder crashes [R3].
  Manual OBS remux did **not** fix it ("Unfortunately not") [R3]; the maintainer's recovery path was
  a hex-editor byte patch to restore the fragmented structure, then remux [R3]. Fixed in #10904
  before 30.2 release [R3] — but it proves the soft-remux finalization has shipped segment-boundary
  failure modes that a naive "fragmented while writing" mental model misses. OpenVJ's equivalent
  risk: any take-splitting, pause/resume, or second-segment write must be kill-tested, not assumed.
- **FFmpeg's `hybrid_fragmented` is young and still being fenced off.** An FFmpeg maintainer patch
  (May 2025) hard-rejects the combination because "Usage of hybrid_fragmented and faststart together
  can result in files with loss of sync and bitstream parsing errors upon playback" [R4]. L12
  already knew faststart is incompatible (compatibility ≠ safety), but R4 shows the failure mode is
  *silent A/V desync*, not a clean error — a version-probe alone is insufficient; OpenVJ must
  positively exclude the combination and pin/test the ffmpeg build.
- **The vendor's own spec carries compat caveats L12's "universal after clean stop" omits.**
  Hybrid MP4 audio: PCM is flagged "not supported in all applications" (Hybrid MOV recommended
  instead) [R5]; the default `use_negative_cts` muxer option "May not be compatible with older
  software" [R5]; chapter markers "are not recoverable in the event of a crash" [R5]. None of these
  is fatal, but together they move the claim from "appears regular, universally compatible" to
  "compatible modulo codec set, CTS mode, and player age".
- **Overhead:** no opened source quantifies hybrid/fragmented byte or CPU overhead for long VJ
  takes; the only overhead evidence remains L12's single-user ~0.1% forum figure. Finalization
  writes a full `moov` at end-of-file [R5] — a seek+write on the stop path whose cost on
  multi-GB files/network drives is unmeasured in opened sources (Gap G1).

### T2. Spout: the black-screen failure is silent, intermittent, and NOT fixable from the sender app

- **Signature failure:** sender appears in the receiver's sender list, preview stays black, because
  name registration is machine-wide while texture sharing requires the same GPU [R6]. On dual-GPU
  laptops Windows routinely splits the pair (light sender apps → iGPU, OBS → dGPU), and the split
  can *change between sessions* with power state and can be silently reset by driver updates —
  "a laptop can run a flawless Spout2 setup for a month, take a driver update, and come back with
  the sender quietly moved to the integrated GPU again" [R6]. OpenVJ cannot fix this from its own
  process if OBS (the receiver) is the mis-pinned side; the user's fix is pinning *both* exes +
  full relaunch + Task Manager GPU-engine verification [R6].
- **Code-level reproduction:** a custom receiver on a Lenovo Yoga 2 (Iris Xe + RTX 2050) gets
  `ReceiveImage() == true` with an all-zero buffer, while OBS receives the same Resolume sender
  fine; Spout's own log ends `[error] spoutDirectX::OpenDX11shareHandle failed: error = 87` [R7].
  Maintainer verdict: dual-GPU notebook, all programs must use the same GPU [R7]. Success is thus
  not a property of the sender implementation alone — receiver-side adapter choice decides it.
- **Intermittent unexplained breakage:** a TouchDesigner→MediaPipe SpoutCam chain that "used to
  work on a colleague's laptop has stopped working after reboot"; on laptop it produces pink noise
  instead of black; after the colleague "managed to get it working again… we did not figure out
  what the issue was"; maintainer guess: driver-related [R8]. Black ≠ only failure mode — garbage
  frames (pink noise) also occur [R8].
- **"Zero-latency" in practice includes torn frames and stalls until recently fixed.** Plugin
  1.15.0 changelog: "Frames are now received under Spout's access lock, so you no longer see torn
  or half-drawn frames (#86)"; a sender whose texture can't be opened previously "stay[ed] blank"
  (now retried, #73); Spout Output previously "stopped sending until OBS was restarted" after
  sleep/resume or graphics-driver reset (#108) — all fixed only in 1.15.0 [R9]. Also: 1.15 requires
  OBS 33+ (older OBS shows "plugins failed to load"), 1.13 fixed sources "looking too bright on
  10-bit and HDR canvases", and another plugin can hijack the Spout2 Capture source id and hide it
  from the Sources list [R9]. L15's "sub-frame, no vendor ms bench" framing understates that the
  shipped receiver had a frame-integrity race at all.
- **Privilege mismatch is a second silent-black cause:** sender and receiver at different elevation
  levels can fail to open the shared texture; running OBS as administrator is the documented test
  [R6].

### T3. Continuous SRC: the math is fine; the implementations click, delay, and lose state

- **`aresample=async` loses state on reinit — now confirmed on primary evidence.** Gyan Doshi
  root-caused trac #4131 (opened here via mirror): "it's due to the resampling context getting
  reinitialized and losing the state of some variables", producing out-of-sync audio and
  non-monotonous DTS warnings; his demo shows the unpatched filter emitting frames with PTS
  resetting to 0 mid-stream [R10]. This upgrades L9's search-only C2 from anecdote to mechanism.
  Any OpenVJ design that lets an ffmpeg filtergraph reinitialize (device/format change mid-take)
  inherits it.
- **soxr variable-rate mode clicks exactly in the drift-compensation use case.** A developer using
  libsoxr variable-rate as a drift compensator between clock domains reports 48k→48k conversion
  "produces audible clicks"; maintainer Rob Sykes explains the trap: create-time rates define the
  *maximum* I/O ratio, and exceeding it ("every subsequent call to soxr_set_io_ratio must have
  I/O ratio <= 1; if not then audible clicks can occur") [R12]. A continuous corrector whose
  measured ratio wanders across a create-time bound clicks instead of drifting.
- **Sinc/FFT SRC delay is tens of ms, not "hundreds of samples ≈ ms" as L9 budgets.** libsoxr's own
  README: for real-time use "libsoxr may have a higher latency than non-FFT based resamplers…
  when using the High Quality configuration to resample between 44100Hz and 48000Hz, the latency
  is around 1000 output samples, i.e. roughly 20ms" [R11]. Uncompensated, a 20 ms corrector delay
  alone consumes the entire EBU per-stage lag budget (+5/−15 ms per L9 §3) and most of ATSC's.
  L9 Option B must therefore *measure and subtract* corrector group delay like priming — currently
  only priming is budgeted.

### T4. Dynamic resolution: shipped defaults visibly hurt; quality depends on the upscaler, not the scaler

- **FFXVI (shipped, default-on DRS):** "visible blurring around the edges of character models and
  scenery… down to the dynamic resolution scaling option being on by default. Disabling this and
  selecting the Quality setting improved the image quality, but dropped the average fps to 26"
  (from 31) [R13]. Performance mode internally drops "all the way down to 720p" using FSR 1,
  producing "mediocre upscaling, resulting in artifacts and blurriness", and reviewers recommend
  Quality mode at locked 30 fps *over* the blurry 60 fps mode [R14]. The visible artifact is not
  subtle pumping — it is persistent softness users are told to accept or disable the feature.
- **HFW PC guide verdict:** best-settings guidance says set Dynamic Resolution Scaling to Off —
  "Disable as turning it on caused the game to look extremely grainy" [R15].
- **Bounding counterpoint (honest limit of the contradiction):** Digital Foundry calls DRS
  "game-changing… DRS is used heavily in all modes on PS5 and you should use it on PC too" *when
  paired with DLSS*, while the same article reports that even at 720p/lowest with DRS it could not
  sustain 30 fps on Steam Deck, and XeSS (DP4a path) is "generally very soft, with all particles
  presenting with giant smearing artefacts" [R16]. Read together: DRS outcomes are upscaler- and
  platform-dominated. OpenVJ's bilinear blit is FSR-1-class or worse (no temporal/AI upscale), so
  the FFXVI/HFW-grainy end of the evidence, not the DLSS end, is the transferable one. For a VJ
  tool whose output is recorded/streamed, degraded-preview softness that leaks into perception of
  the show is a quality defect, not a free rescue.

### T5. NVENC constQP: on grain/noise the size is unbounded — and capping it blurs the grain instead

- **NVEnc maintainer (rigaya), on CQP vs capped modes:** "generally cqp allows to follow temporal
  changes better, however bitrate spikes can occur and there is no control over the maximum
  bitrate" [R17]. On preserving grain specifically: "I found it difficult to keep the grains in
  NVENC encoding… very difficult to avoid getting blurry" even increasing bitrate [R17]. The
  double bind for VJ content: pure constQP preserves grain by exploding size; any cap preserves
  size by blurring grain. There is no constQP setting that gives both.
- **Measured noise→size multipliers (libx264 CRF 23, 720p; direction transfers to quality-held
  modes incl. NVENC constQP):** moving (per-frame regenerated) grain at strength 32 cost
  **4,331×** the clean static file (42.96 MB vs 9.9 KB); fixed-pattern grain cost 51× [R18].
  On real clips at strength 16: detailed footage 1.90→5.60 MB (3.0×), low-detail 0.30→4.53 MB
  (**15.1×**); at strength 64 low-detail grows 151× [R18]. VJ shader output — animated particles,
  glitch, temporal noise — is the "moving grain" case by construction. At fixed bitrate instead,
  the same grain collapses PSNR from 41.6/59.1 dB to ~28 dB on both clip types [R18]: bits go to
  noise, picture pays.
- **constQP extreme is not theoretical on NVENC itself:** RTX 5090 AV1 `-rc constqp -qp 1`,
  500 frames 720p50 (10 s): output 327–381 MB depending only on `-tune` (≈270–320 Mbit/s) [R19].
  NVIDIA staff note the mechanism is B-frame structure under constQP, and advise multi-point
  BD-rate rather than single-point PSNR [R19]. OpenVJ's QP 12–20 presets sit far from qp1, but the
  point stands: constQP size is whatever the content demands, with no ceiling between "fine" and
  "disk full mid-take" (L12 failure scenario #3).
- **The ecosystem has already routed around pure CQP:** OBS 31 added "Variable Bitrate with Target
  Quality… behaving similarly to CQP, but with the option to set a maximum bitrate to provide a
  high quality while limiting file size" [R20]. That mode exists precisely because CQP's unbounded
  size is a defect for recording. L7's "keep constQP, don't switch to CQ" now reads as keeping the
  mode the reference recorder is actively supplementing with a capped equivalent.

---

## Per-recommendation confidence downgrades

| # | Recommendation | R1 → R2 confidence | Reason (one line) | Revised guardrail |
|---|---|---|---|---|
| 1 | Hybrid MP4 live recording (L12) | **High → Medium** | Clean-stop files are fine, but crash-recovered files repeatedly fail editor import and sometimes OBS's own remux [R1][R2][R3]; ffmpeg hybrid mode still has sync-loss flag traps [R4]; vendor spec caveats PCM/negative-CTS/chapters [R5] | Keep hybrid, but ship remux-to-MKV/MOV in recovery UI as a *primary* path (not edge case), kill-test editor import (Resolve/Premiere) + split/pause cases, positively forbid `hybrid_fragmented+faststart`, pin/probe ffmpeg build |
| 2 | Spout-first to OBS (L15) | **High → Low** (Medium only on single-GPU desktop with pinned apps) | Silent black/garbage frames whenever sender/receiver split across GPUs — unfixable from inside OpenVJ, intermittent across reboots/driver updates [R6][R7][R8]; receiver shipped with torn-frame race + sleep/driver-reset stalls until 1.15 [R9] | Downgrade to "same-GPU-desktop primary"; detect/report cross-adapter risk at startup (adapter enumeration + sender-GPU check), publish pin-both-exes guidance, always ship Window Capture fallback; never promise Spout on dual-GPU laptops |
| 3 | Continuous producer sinc SRC (L9 Opt. B) | **High → Medium** | Async resampling loses state on reinit [R10]; soxr VR clicks if ratio exceeds create-time max [R12]; HQ sinc delay ~20 ms unbudgeted vs EBU +5/−15 ms [R11] | Keep Option B, add: ratio bounds strictly inside create-time max with headroom, ramped ratio updates, measured corrector-delay compensation (like priming), reinit/discontinuity test, slip fallback retained |
| 4 | Dynamic resolution auto-degrade (L5) | **Medium-high → Low** as default-on behavior | Shipped default-on DRS causes visible blur/grain users disable [R13][R15]; good outcomes require DLSS-class upscaling OpenVJ lacks [R14][R16]; bilinear half-res is the bad end of the evidence | Default off / fixed operator-chosen scale presets; auto-degrade opt-in only, preview-only (already), floor at 67% before fps tier, never record path; label quality cost in UI |
| 5 | Keep NVENC constQP (L7) | **Medium-high → Low** for noisy VJ content | CQP has no maximum bitrate by design [R17]; moving noise multiplies quality-held size by orders of magnitude [R18]; OBS shipped a capped CQP-like mode to limit file size [R20] | Replace pure constQP defaults with capped VBR-target-quality (`cq` + `maxrate`/VBV ceiling) or constQP+hard maxrate; add disk-space preflight + live bitrate/size telemetry with user-visible warning on noisy content; keep pure constQP only as explicit "unbounded size" expert preset |

Net effect: none of the five Round-1 picks is *wrong* in its core mechanism, but all five were
stated ~one confidence level too high. The pattern is uniform: the mechanism works in the clean
case its advocates tested, and fails at a boundary (crash, second GPU, ratio bound, default-on,
noisy content) that live VJ routinely crosses.

---

## Gaps / excluded

- **G1 — Hybrid overhead unquantified.** No opened source measures hybrid/fragmented encode-time
  or finalization cost on multi-GB takes; L12's ~0.1% remains the only figure (single user, 2021).
  Measure stop-path finalization latency on 4K60 long takes before shipping.
- **G2 — Failed fetches excluded (not counted, not cited):** `trac.ffmpeg.org/ticket/4131` and
  `/6739` (Anubis bot wall — #4131 evidence above uses the pipermail mirror R10, which opened);
  StackOverflow soxr-click question; SuperUser AV1-NVENC-CQ question; Reddit FFXVI/HFW threads;
  Egosoft forum. Search snippets from these were used for discovery only.
- **G3 — Spout latency still has no independent ms measurement in opened sources.** R9 proves
  frame-integrity failures existed, not their latency cost; L15's "no vendor ms bench" gap stands.
  A loopback timestamp bench (sender frame ID → OBS output) remains the missing experiment.
- **G4 — TokDL numbers are libx264 CRF, not NVENC constQP** [R18]. Transfer argument is
  directional (quality-held ⇒ size follows unpredictable detail); NVENC-specific noisy-content
  QP sweeps on VJ shader material remain unmeasured — same gap L7 already flagged, now with
  measured software-encoder stakes.
- **G5 — DRS evidence is games, not VJ tools.** No opened source reports Resolume/TD/Notch
  dynamic-resolution quality complaints; transfer rests on the shared mechanism (bilinear-class
  upscale of a degraded render, visible on LED/stream). R16 bounds the claim: DLSS-paired DRS
  can be excellent — OpenVJ has no DLSS-class upscaler.

*Skipped: re-opening L1–L16 sources (dedup was by URL list, §Method); risk: hybrid overhead (G1)
and Spout ms latency (G3) remain unmeasured — both are rig experiments, not literature questions.*
