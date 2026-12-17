# L9 — Audio/Video Sync Engineering for OpenVJ Record

Lane: L9 Deep Research · Date: 2026-12-17 · Scope: WASAPI loopback clock drift,
timestamp/sample-rate compensation, AAC priming + edit lists, CFR vs VFR
container semantics, named-pipe/SinkWriter interleaving starvation, lip-sync
tolerances, WASAPI shared-mode SRC quality.

## OpenVJ context (given + verified in-tree)

- Measured on the target rig: WASAPI loopback device clock lags QPC by
  **−62 ppm** (parenthetical given: −48 ms / 10 min — see Discrepancy D1 below;
  the two numbers do not reconcile arithmetically).
- No post-compensation in either record backend today (verified:
  `src/OpenVJ.Platform.Win/Encode/FfmpegCommandBuilder.cs` `BuildVideoArgs`
  stamps the stdin NV12 video with `-use_wallclock_as_timestamps 1` (line 48)
  but the named-pipe PCM audio input gets only `-ar <nominal>` (lines 53–59) —
  i.e. **video PTS = QPC wall-clock, audio PTS = samplecount / nominal rate**.
  That asymmetry is the drift mechanism. `BuildMuxArgs` (legacy WAV recovery,
  lines 196–242) already reinterprets an integer measured rate via `-ar`, but
  the live path does not.)
- Live record audio arrives only via Output-bus routing (mixer → record tap).
- Frame timing default CFR: `-vsync cfr -r <fps>` dup/drop on the wall-clock
  grid (FfmpegCommandBuilder lines 158–161); VFR option = `-vsync vfr`.
- AAC in MP4 on both backends. ffmpeg path: named pipe → ffmpeg mux.
  Built-in path: `MfH264SinkWriter` (Media Foundation SinkWriter → MPEG-4
  sink), throttling deliberately left ON (MfH264SinkWriter.cs line 236),
  `WriteAudio(pcm, timestampHns)` timestamps supplied by caller.

### Discrepancy D1 — "−62 ppm (−48 ms/10 min)" does not reconcile

Executed arithmetic (this lane): 62 ppm × 600 s = **37.2 ms**, not 48 ms.
48 ms / 600 s = **80 ppm**. One of the two given figures is wrong, or the
−48 ms includes a constant offset (e.g. start anchoring priming/buffer) on top
of slope. **Every absolute number below is therefore given for both 62 ppm
and 80 ppm where it matters, and the design section makes slope re-measurement
(step 1) a precondition.** Sign convention: + = audio leads picture (ITU).
"Slope sign" must be confirmed from the regression definition in §5 step 1 —
magnitude tables are unsigned.

---

## Method and source count

Web searches (15 queries) + web fetches. **Counted: 22 distinct sources
successfully OPENED** (target 18–22 met at the ceiling). Two FFmpeg
trac/forgejo pages returned bot-wall interstitials and are **not** counted;
their search-excerpt content is used only in Counter-evidence, labelled
"search-only, not opened".

### Sources opened (22)

| # | Source | Type | Used for |
|---|---|---|---|
| S1 | Microsoft Learn, AUDCLNT_STREAMFLAGS_* Constants | Primary (MS) | AUTOCONVERTPCM, SRC_DEFAULT_QUALITY, RATEADJUST render-only |
| S2 | Microsoft Learn, Device Formats | Primary (MS) | Shared-mode limited conversion; channels/rate must match mix format |
| S3 | Microsoft Learn, IAudioCaptureClient::GetBuffer | Primary (MS) | devicePosition + QPCPosition (100 ns) per packet; discontinuity flags |
| S4 | Microsoft Learn, Loopback Recording | Primary (MS) | Loopback = shared-mode only; engine copy vs hardware pin |
| S5 | FFmpeg Resampler Documentation | Primary (FFmpeg) | swr/soxr options; `async`, `first_pts`, `min_comp`, `min_hard_comp` semantics |
| S6 | FFmpeg Documentation (ffmpeg.html) | Primary (FFmpeg) | Streamcopy/transcode/muxer model; `-fps_mode` passthrough/cfr/vfr/auto |
| S7 | Apple TN2258, AAC Encoder Delay and Synchronization | Primary (Apple) | 2112-sample priming, remainder, trim-to-sync rule |
| S8 | Microsoft Learn, MPEG-4 File Sink (Media Foundation) | Primary (MS) | Sink capabilities; **"does not support edit lists"**; B-frame PTS+DTS rule |
| S9 | IETF RFC 9559, Matroska Specification | Primary (IETF) | Block/Cluster timestamps, DefaultDuration, CodecDelay model |
| S10 | libsamplerate (Secret Rabbit Code) home | Primary (upstream) | Arbitrary/time-varying ratio; best converter 145 dB SNR claim |
| S11 | rubato (Rust async resampler) README | Primary (upstream) | Async sinc vs poly vs `Slip` clutch for ppm drift; ratio ramping |
| S12 | Mediabunny, "Project Sync" (2026-11-03) | Measured engineering | Cross-correlation priming measurement (44 ms = 2112 @48k Apple; ffmpeg = 1024); negative timestamps → elst/CodecDelay per container |
| S13 | Mason K, "Find and fix AAC priming drift…" (DEV, 2026-12-17) | Measured lab (FFmpeg 6.1.1) | 1024 priming = +21.4 ms late when audio leaves MP4; stacks per generation; fixture method |
| S14 | TV Technology, "Managing lip sync" | Standards summary | BT.1359 detect +45/−125, accept +90/−185; ATSC +15/−45; EBU R37 +40/−60 |
| S15 | TV Technology, "ATSC Recommends AV Sync Rules" | Standards summary | ATSC IS-191 +15/−45 at encoder input; end-to-end +30/−90 |
| S16 | Sekin, FFmpeg separate audio/video pipes without deadlocks | Engineering how-to | One worker per input; thread_queue_size is not a deadlock cure; drain stderr |
| S17 | Mathew Sachin, "Piping to ffmpeg.exe with C#" | Engineering (C#) | **ffmpeg reads inputs sequentially; pipes stall**; pipe disclaimer: no VFR, hiccup → desync |
| S18 | Wikipedia, Audio-to-video synchronization | Secondary synthesis | EBU R37 +40/−60 end-to-end, +5/−15 per stage; ATSC/ITU cross-check |
| S19 | Microsoft Learn, MFCreateMPEG4MediaSink | Primary (MS) | Max 1 video + 1 audio; seekable byte stream required |
| S20 | Microsoft Learn, MF_SINK_WRITER_DISABLE_THROTTLING | Primary (MS) | Default WriteSample blocks/rate-limits the caller |
| S21 | Mark Heath, "Automatic Sample Rate Conversion with WASAPI" | MS-MVP engineering | AUTOCONVERTPCM works in NAudio; exclusive mode unsupported; faster than DMO resampler |
| S22 | Matthew van Eerde (Microsoft), "How to negotiate a WASAPI format" | Primary-author (MS audio team) | GetMixFormat vs AUTOCONVERTPCM choice; "less preferred" than app-side conversion |

Search-only corroboration (NOT counted, not opened — bot-blocked or
snippet-only): FFmpeg trac #1663 (multiple named pipes deadlock),
FFmpeg Forgejo #24053 (live piped wallclock mux stall regression since 7.0),
Forgejo #26600 (`aresample=first_pts=0` reinit silence/OOM bug),
ffmpeg-devel 2013 "MP4 VFR" thread (MP4 VFR disabled → forced CFR),
`-vsync`→`-fps_mode` deprecation notices, HE-AAC 4224 priming patch note.

---

## Numbers (executed this lane)

### ppm → accumulated error

error_ms = ppm × duration_s / 1000. (1 ppm = 1 µs/s = 0.001 ms/s.)

| Drift | 1 min | 10 min | 30 min | 1 h | 4 h |
|---:|---:|---:|---:|---:|---:|
| 10 ppm | 0.6 ms | 6.0 ms | 18.0 ms | 36.0 ms | 144.0 ms |
| 20 ppm | 1.2 | 12.0 | 36.0 | 72.0 | 288.0 |
| 50 ppm | 3.0 | 30.0 | 90.0 | 180.0 | 720.0 |
| **62 ppm (given)** | **3.7** | **37.2** | **111.6** | **223.2** | **892.8** |
| 80 ppm (=48 ms/10 min, D1) | 4.8 | 48.0 | 144.0 | 288.0 | 1152.0 |
| 100 ppm | 6.0 | 60.0 | 180.0 | 360.0 | 1440.0 |
| 1000 ppm (1 ms/s) | 60.0 | 600.0 | 1800.0 | 3600.0 | 14400.0 |

Typical crystal tolerance is ±20…50 ppm initial + temperature/aging (search-
level corroboration; no opened primary needed — the point is OpenVJ's
measured 62–80 ppm is a normal device, not a defect). Any uncompensated
consumer audio clock will walk out of ATSC tolerance within minutes.

### Time to breach each lip-sync limit at 62 ppm (80 ppm in brackets)

| Limit | Threshold | Breached after |
|---|---:|---:|
| EBU R37 per-stage (lag) | −15 ms | 4.0 min (3.1) |
| ATSC IS-191 lead | +15 ms | 4.0 min (3.1) |
| EBU R37 overall lead | +40 ms | 10.8 min (8.3) |
| ATSC IS-191 lag | −45 ms | 12.1 min (9.4) |
| EBU R37 overall lag | −60 ms | 16.1 min (12.5) |
| ITU BT.1359 detect (lead) | +45 ms | 12.1 min (9.4) |
| ITU BT.1359 accept (lead) | +90 ms | 24.2 min (18.8) |
| ITU BT.1359 detect (lag) | −125 ms | 33.6 min (26.0) |
| ITU BT.1359 accept (lag) | −185 ms | 49.7 min (38.5) |

**Design consequence:** holding EBU per-stage −15 ms over a 4 h take by
one-shot rate correction requires residual slope < 15 ms / 14400 s ≈ **1.0 ppm**
— below practical one-shot measurement accuracy. The correction must be
**continuous** (ratio tracked during the take), which bounds error by
estimator noise + SRC slip granularity, not by ppm × duration.

### Compensation capacity checks

- 62 ppm at 48 kHz = 62e-6 × 48000 = **2.98 samples/s** to insert/remove
  (80 ppm → 3.84/s). One sample slip every ~0.34 s (62 ppm).
- FFmpeg `aresample=async=1000` allows up to 1000 samples/s stretch/squeeze
  = 20 833 ppm at 48 kHz (S5) — 300× headroom. Even `async=10` suffices for
  any crystal; community default `async=1000` is oversized but harmless when
  `min_hard_comp` gates hard trims (see §1.3 caution).
- Integer-Hz reinterpretation (`-ar 47997` for true 47997.02…): rounding
  residual ≤ 0.5 Hz ≈ **10.4 ppm worst case** → 37 ms/h — still breaches
  ATSC lag in ~72 min. Fractional argument needed for long takes (see §5).

### AAC priming converted to time

| Encoder | Priming | @48 kHz | @44.1 kHz |
|---|---:|---:|---:|
| FFmpeg native AAC (`aac`) | 1024 samples | 21.3 ms | 23.2 ms |
| Apple / legacy common (TN2258) | 2112 samples | 44.0 ms | 47.9 ms |
| HE-AAC with SBR (search-only) | 4224 samples | 88.0 ms | 95.8 ms |

AAC frame quantum is 1024 samples = 21.3 ms @48k — priming error alone can
consume the entire ATSC lag budget (−45 ms) at Apple's 2112, and half the
EBU budget at FFmpeg's 1024, **before any clock drift**.

---

## Findings

### 1. Clock drift: measurement and correction

**1.1 WASAPI gives you both clocks per packet — use them.**
`IAudioCaptureClient::GetBuffer` returns `pu64DevicePosition` (frames from
stream start) and `pu64QPCPosition` (performance counter at that frame,
converted to 100 ns units: `·10^7·t/f`) — together "a time stamp for the
first audio frame in the data packet" (S3). Flags `AUDCLNT_BUFFERFLAGS_
TIMESTAMP_ERROR` / `_DATA_DISCONTINUITY` mark packets whose position is
unreliable and must be excluded from regression (S3). This pair is exactly
the slope-measurement instrument: regress ΔdevicePosition/ΔQPC against
nominal rate over ≥60 s → signed ppm. Loopback capture is shared-mode only
and the samples may come from an engine copy rather than a hardware pin
(S4) — either way the device/QPC pair describes the clock that produced
the samples OpenVJ records.

**1.2 Timestamp correction alone cannot fix drift.**
MP4/MKV audio duration is sample-count/rate; relabelling PTS without
changing sample count creates gaps/overlaps that muxers resolve by padding,
trimming, or non-monotonic stts — the decoded content still spans the wrong
duration. Correction must change the sample count (resample/slip) or change
the labelled rate (reinterpret + resample back). This is the standard
async-SRC framing: "input and output sample rates are not locked, ratio may
vary slightly over time… allows changing the resampling ratio at any time
to compensate for this drift" (S11).

**1.3 FFmpeg-side correction (`aresample=async`) needs honest PTS.**
Per S5: `async=1` enables fill/trim, larger values = max samples/s
stretch/squeeze; `first_pts` anchors padding/trim at stream start (e.g.
trim encoder-delay negatives); `min_comp` (default FLT_MAX = off) gates soft
compensation; `min_hard_comp` (default 0.1 s) selects hard trim/fill above
that error. **Critical precondition:** async compares PTS against sample
count — with OpenVJ's current pipe (PTS generated from sample count at
nominal rate) there is no discrepancy to correct. Async only works paired
with wall-clock/QPC-based audio PTS. Counter-evidence C2/C3 below covers
its failure modes; it is a residual-trim tool, not the primary corrector.

**1.4 Resampler quality ladder (for any SRC chosen).**
- `Slip` clutch (S11): no interpolation/filtering; inserts/drops single
  frames behind a short crossfade; zero added delay; intended exactly for
  "a few ppm off, ratio very close to 1.0". At 62–80 ppm a slip lands every
  ~0.3 s — periodic 20 µs discontinuities, masked by crossfade; measurable
  on null-test, inaudible on program material in practice.
- Polynomial async (S11, `Async::new_poly`): no anti-alias filter, much
  cheaper; quality loss "often subtle". Mixxx measurements (search-only)
  put libsamplerate fastest-sinc at ~57 µs/buffer vs linear ~10 µs.
- Sinc async (S11 `Async::new_sinc`; S10 libsamplerate `SRC_SINC_*`;
  S5 FFmpeg `soxr` precision 20 = HQ, 28 = VHQ; swr default Kaiser-windowed
  sinc, filter_size 32): the quality reference; CPU-heavy relative to poly
  but at 48 kHz stereo it is a small single-digit % of one core class.
  Rubberband is a **time-stretch/pitch** tool (phase vocoder), not a drift
  SRC — wrong tool here unless pitch preservation at large ratios is needed;
  at ppm ratios plain resampling pitch shift is 0.001 % (inaudible).
- FFmpeg soxr is unavailable unless the bundled build enables it (S5:
  "where available") — must probe the shipped ffmpeg build, not assume.

**1.5 Continuous tracking beats one-shot rate.**
One-shot (measure at start, `asetrate` once) integrates estimator error
over the whole take (§Numbers: <1 ppm needed for 4 h at EBU per-stage).
Continuous ratio updates (S11 adjustable ratio/ramping; slip feedback loop)
re-lock constantly. For slip/SRC the update granularity is trivially fine:
correcting 3 samples/s in 1-sample slips bounds residual timing error to
<1 sample (20 µs) plus crossfade smear, independent of take length.

### 2. WASAPI shared-mode SRC quality — and what it does not do

- By default the audio engine performs **only sample-size conversion**;
  stream format "typically must have the same number of channels and the
  same sample rate as the stream format used by the device" (S2). Clients
  must negotiate via `GetMixFormat`/`IsFormatSupported` or accept the mix
  format (S2, S22).
- `AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM` inserts "a channel matrixer and a
  sample rate converter… between the uncompressed format supplied to
  Initialize and the audio engine mix format"; adding
  `SRC_DEFAULT_QUALITY` uses "a sample rate converter with better quality
  than the default conversion but with a higher performance cost… if the
  audio is ultimately intended to be heard by humans" (S1). van Eerde (S22,
  MS audio team) presents AUTOCONVERTPCM as a convenience option, "less
  preferred" than using the mix format and converting in-app; it works for
  uncompressed PCM/float, not compressed formats. NAudio field experience
  (S21): built-in conversion works well, is faster/more responsive than the
  legacy DMO resampler, and is unavailable in exclusive mode.
- **No published quality numbers** (SNR, passband, alias rejection) for the
  Windows engine SRC appear in any opened Microsoft source — the quality
  claim is purely ordinal ("better… higher cost"). Treat WASAPI SRC quality
  as unmeasured (Gap G2); measure with a swept-sine/alias fixture if relied
  upon.
- **Drift caveat (load-bearing):** engine SRC converts between *labelled*
  rates at the device's true clock. If the device crystal runs 62 ppm slow,
  the engine faithfully delivers samples at the true (slow) rate labelled
  nominal. AUTOCONVERTPCM therefore does **not** correct ppm labelling
  error — OpenVJ must still measure slope from S3 positions and correct
  downstream. `RATEADJUST`/`IAudioClockAdjustment` exists for **rendering**
  endpoints only (S1) — no equivalent API to re-clock a capture/loopback
  stream.

### 3. AAC encoder delay / priming and edit lists

**3.1 Priming is encoder-specific, always present, must be trimmed.**
AAC prepends priming (encoder delay) silence and appends remainder padding
to a multiple of 1024-sample access units; playback must discard priming at
start and on every seek or "audio will be 2112 samples behind the video"
(S7). FFmpeg's native encoder uses the minimum 1024; Apple's uses 2112 =
1024+1024+64 (S12 cross-correlation measurement; S7 documents 2112 as the
historical assumed value because no explicit signalling existed in MPEG-4/
ADTS). Q: which value does OpenVJ's *Media Foundation* AAC encoder use?
**Unknown — never measured in opened sources (Gap G1).** The impulse-peak
method (S12: impulse at sample 4096, locate peak after round-trip) measures
any encoder empirically in seconds and is the recommended rig procedure.

**3.2 Container signalling differs — this decides who eats the error.**
- **MP4/MOV (ffmpeg mux):** negative start timestamps are signalled by an
  edit list (`edts/elst`, media_time = priming); media data still starts at
  t=0 and compliant readers trim (S12). FFmpeg writes this correctly for its
  own 1024-priming encoder (S13 lab: sync perfect in MP4/M4A).
- **MP4 (Media Foundation MPEG-4 sink — OpenVJ Built-in path):** Microsoft
  states the limitation plainly: **"The MPEG-4 file sink does not support
  edit lists ('edts' and 'elst' boxes)"** (S8). It also supports at most one
  video + one audio stream and requires a seekable byte stream (S8, S19).
  Consequence: Built-in files encode priming into the stream with no
  container trim → decoded audio sits priming-duration late (21–44 ms
  depending on MF encoder) in every compliant player. Players that ignore
  elst additionally double-apply on ffmpeg files (S13 `-ignore_editlist`
  measurement: −58.6 ms apparent offset incl. B-frame video shift).
- **MKV/Matroska:** explicit `CodecDelay` (S9 schema; S12: muxers store the
  shift there instead of negative timestamps; reader support varies, VLC
  called out). **ADTS/raw AAC:** no place to store delay → +21.4 ms per
  hand-off, stacking linearly per generation: +42.7, +64.0, +85.4, +106.7 ms
  over 5 passes (S13 measured).

**3.3 OpenVJ implications.** (a) ffmpeg path: verify elst presence in CI via
ffprobe `start_time` ≈ −1024 samples — do not assume the bundled build
writes it. (b) MF path: container cannot express priming trim, so sync must
be achieved in the sample domain — options in §5 (video-start shift by
priming duration is the lossless variant; PCM head-trim loses the first
21–44 ms of content to encoder smear and is the fallback). (c) Never use
ADTS intermediates between capture and mux in any future refactor (S13).

### 4. CFR vs VFR container semantics

- **FFmpeg `-fps_mode`** (S6): `passthrough` = timestamps untouched;
  `cfr` = duplicate/drop to exactly the requested constant rate; `vfr` =
  pass timestamps, drop frames that would share a timestamp; `auto`
  (default) = muxer-dependent. OpenVJ currently emits deprecated `-vsync`
  (FfmpegCommandBuilder lines 159–161) — works today, removed in FFmpeg 9
  per search-only corroboration; migration to per-output `-fps_mode` is
  low-cost hygiene, not sync-critical.
- **MP4:** ISO-BMFF sample tables (`stts`) can encode per-sample durations,
  so VFR is representable, but historically FFmpeg forced CFR for MP4
  because track timestamps must start at 0 or be compensated by edit list
  (search-only ffmpeg-devel 2013). Practical effect today: `-fps_mode auto`
  → MP4 gets CFR-ish dedup, MKV gets VFR (search-only, consistent with
  matroska muxer differences OpenVJ already observed).
- **MKV/Matroska (S9):** every Block carries its own relative timestamp;
  `DefaultDuration` is an optional per-track hint (CFR is the subset where
  deltas are constant). VFR is native; no edit-list gymnastics except
  CodecDelay/codec priming. MKV is therefore the honest crash-safe
  intermediate (streamable clusters, no moov rewrite).
- **MOV:** same ISO-BMFF family as MP4 (stts + optional elst); behaves like
  MP4 for these purposes.
- **OpenVJ-specific interaction (verified):** CFR-on-wallclock + sample-count
  audio guarantees growing A/V offset *and* an end-duration mismatch
  (audio track shorter/longer than video by the integrated drift). CFR is
  not itself the bug — it makes the video grid honest (wall-clock) and
  exposes the audio clock error. The fix is correcting audio to the same
  grid (§5), after which CFR output is editor-friendly (constant rate,
  real duration) and VFR passthrough becomes unnecessary for sync. VFR's
  remaining value: smaller files on static scenes and no dup-frame bitrate
  waste on long sets.

### 5. Named-pipe / interleaving starvation (ffmpeg + MF histories)

**5.1 ffmpeg multi-input pipes.** "ffmpeg reads all of its inputs
sequentially, so the pipes must be written to independently of each other,
or ffmpeg may stall waiting for data on one pipe while another is blocked"
(S17, C# named-pipe guidance, PipeOptions.Asynchronous). General form (S16):
OS pipe buffers are finite; a single thread writing one stream until its
buffer fills blocks while ffmpeg waits for the other stream. Remedies:
one async producer task per input with bounded queues (S16, S17), start
ffmpeg before opening writers (FIFO open rendezvous), drain stderr
continuously, size `-thread_queue_size` for bursts — explicitly **not** a
deadlock cure (S16). OpenVJ already sets queue 512 live (FfmpegCommandBuilder
line 27) — sufficient buffering, but if its video-stdin and audio-pipe
writers ever share one thread/event loop, the S16/S17 stall is one slow
NV12 copy (3 MB/frame @1080p) away. S17's standing disclaimer applies to
OpenVJ's design directly: pipes "do not support variable frame rate…
any hiccup will cause frame drops, audio/video desync" — OpenVJ mitigates
with wallclock stamps + CFR fill, which is the right shape.

**5.2 Sync-specific stall history.** Search-only (not opened, bot-blocked):
FFmpeg Forgejo #24053 reports live-piped H.264+PCM with
`-use_wallclock_as_timestamps` intermittently stalling (regression since
7.0; 6.1.1 clean on same machine). OpenVJ uses wallclock on the *video*
pipe today. Treat as a watch item: pin/verify the bundled ffmpeg version,
keep the audio correction producer-side (§5 Option B) so wallclock is not
also loaded onto the audio pipe (Option A1 risk).

**5.3 Media Foundation SinkWriter (Built-in path).** By default
`IMFSinkWriter::WriteSample` "limits the data rate by blocking the calling
thread" (S20). The MPEG-4 sink interleaves both streams, so WriteSample on
one stream blocks while the other stream's timeline catches up — the
classic symptom is A+V encode far slower than separate encodes, and
stalls when only one stream is fed. OpenVJ deliberately keeps throttling
ON to avoid accepting samples faster than the encoder drains them
(MfH264SinkWriter.cs line 236) and calls WriteAudio from the render/MTA
thread — meaning a throttling block parks the frame loop. The two failure
modes trade off: throttling ON → render-thread stalls under encoder load;
OFF → unbounded sink-internal buffering unless OpenVJ adds its own bounded
queues + drop policy. Either way, **audio correctness depends on pacing
both streams from one timeline** — with drift-uncorrected audio timestamps
the sink's interleave window progressively starves one leg (§5 timestamp
fix makes both legs share the QPC grid, which also stabilises pacing).

### 6. Lip-sync tolerances — the budget everything must fit

Sign: + audio leads, − audio lags (S14, S15, S18 consistent).

| Standard | Scope | Lead limit | Lag limit |
|---|---|---:|---:|
| ITU-R BT.1359-1 | Detectability (viewer) | +45 ms | −125 ms |
| ITU-R BT.1359-1 | Acceptability (viewer) | +90 ms | −185 ms |
| ATSC IS-191 | At DTV encoder input | +15 ms | −45 ms |
| ATSC IS-191 | End-to-end (SEWG) | +30 ms | −90 ms |
| EBU R37-2007 | End-to-end to transmitter | +40 ms | −60 ms |
| EBU R37-2007 | Per production stage | +5 ms | −15 ms |

(S14 for BT.1359/ATSC/EBU headline values; S15 for IS-191 encoder-input and
end-to-end split; S18 for EBU per-stage. Primary EBU R37 PDF was not opened
— Gap G3; values are corroborated by two independent opened secondaries.)

Audio-lead errors are detected ~3× sooner than lag (light-before-sound
impossibility; S15, S12). **OpenVJ budget adopted for design: end-of-take
error within ATSC encoder-input (+15/−45 ms) with stretch goal EBU per-stage
(+5/−15 ms) — achievable only with continuous correction (§1.5).** Note the
budget must also absorb AAC priming residue (§3: up to 44 ms if unhandled —
already the whole ATSC lag budget) and pipe jitter. Priming handling is
therefore not optional polish; it is half the budget.

---

## Counter-evidence and risks to the above

- **C1 (D1 restated):** given −62 ppm and −48 ms/10 min are mutually
  inconsistent (37.2 vs 48.0 ms). Resolution requires the §5-step-1
  regression on the actual device/QPC pairs; until then plan for 80 ppm.
- **C2: `aresample=async` is fragile with reinit.** Search-only Forgejo
  #26600: mid-stream filtergraph reconfiguration re-applies
  `first_pts=0`, injecting hours of bogus silence / multi-GB OOM in
  `swr_inject_silence` (verified on 6.1 and 8.1.3 per reporter). OpenVJ's
  audio format is fixed per take, but a device switch mid-take would hit
  this. Mitigation: use async only as bounded residual trim, never as sole
  corrector; consider `-reinit_filter 0` awareness.
- **C3: wallclock-stamped live pipes have a stall regression** (search-only
  #24053, §5.2). Any design that adds `-use_wallclock_as_timestamps` to the
  audio pipe inherits this risk on ffmpeg ≥7.1 builds.
- **C4: MP4 VFR support is player-dependent.** Representable via stts, but
  the format's start-at-zero/edit-list constraints made FFmpeg force CFR
  historically (search-only 2013 thread). Do not ship VFR MP4 as the sync
  fix; CFR-with-corrected-audio is the safe combination (§4).
- **C5: WASAPI SRC quality is unverifiable from docs** (§2): no SNR/band
  data published; van Eerde (S22) himself prefers app-side conversion.
  Any reliance on AUTOCONVERTPCM for the record path needs a measured
  alias/ripple fixture first.
- **C6: Throttling OFF is not a free fix** (§5.3): Microsoft documents the
  block as rate-limiting by design (S20); OpenVJ's comment records the
  buffering failure mode observed with it off. Queue-and-drop policy must
  be designed, not assumed.
- **C7: Slip correction is lossy at sample level.** Dropping/duplicating
  3 samples/s creates periodic discontinuities (crossfade-masked, S11).
  For broadcast-grade archival takes prefer sinc SRC; slip is acceptable
  for live VJ record where the alternative is guaranteed drift. Noted as
  quality/cost dial, not a blocker.
- **C8: EBU R37 per-stage numbers rest on secondary sources** in this lane
  (S18 citing R37 PDF; S14 headline). If product/legal needs the primary,
  fetch `tech.ebu.ch/docs/r/r037.pdf` directly (Gap G3).

---

## OpenVJ compensation design options (concrete, costed)

Common prerequisite for all options — **Step 0 (measurement):** in the
WASAPI capture/loopback packet loop (the code behind `IAudioCapture`
`src/OpenVJ.Platform.Contract/IAudioCapture.cs`), log per packet
(devicePosition, qpcPosition, flags) per S3; regress slope over 60 s
buffers excluding `TIMESTAMP_ERROR`/`DATA_DISCONTINUITY`; store signed ppm
per endpoint. Resolves D1, drives every option below. Cost: ~30 lines,
zero runtime overhead beyond a ring buffer. **Do this first regardless of
option chosen.**

### Option A — ffmpeg-filter-side correction (ffmpeg backend only)

- **A1 (wallclock audio + async):** add `-use_wallclock_as_timestamps 1`
  to the audio pipe input and `-af aresample=async=1000:min_hard_comp=0.05:
  first_pts=0` (S5 semantics) before the AAC encoder. *Pros:* no new DSP
  code; ffmpeg absorbs residual. *Cons:* inherits C2/C3 pipe risks; PTS
  jitter from pipe arrival becomes correction error; does nothing for the
  Built-in backend. **Not recommended as primary.**
- **A2 (fractional reinterpretation):** reinterpret pipe rate at measured
  fractional rate and resample to nominal with soxr if available:
  `-af asetrate=<measured_expr>,aresample=48000:resampler=soxr:precision=28`
  (S5). asetrate accepts expressions (e.g. `48000*(1-62e-6)` → integerised
  internally; residual ≤10.4 ppm worst-case §Numbers). *Pros:* deterministic,
  no wallclock on audio pipe, ~5 lines in `BuildVideoArgs`
  (`FfmpegCommandBuilder.cs` lines 50–60/163–176). *Cons:* one-shot slope
  (needs <1 ppm for 4 h EBU; realistically holds ATSC for ≲1 h at 62 ppm if
  slope measured to ±2 ppm); integer-Hz quantisation; ffmpeg-only.
  Cost: negligible CPU (soxr HQ on one stereo stream). **Acceptable as the
  ffmpeg-path complement, not sufficient alone for long takes.**

### Option B — Producer-side continuous correction in OpenVJ (RECOMMENDED)

Correct once, in the Output-bus record tap that feeds *both* writers, so
ffmpeg and MF paths inherit identical, QPC-gridded PCM:

1. **Slope tracker:** EWMA regression on (devicePosition, qpcPosition)
   packets (S3), 60–120 s window, discontinuity packets excluded; publish
   `ratio = trueRate/nominal` at 1 Hz.
2. **Corrector (choose by quality dial):** default **async sinc SRC**
   (libsamplerate `SRC_SINC_FASTEST` class or soxr HQ via P/Invoke/native
   lib; ratio = 1/ratio_measured, ramped per S11) — transparent at ppm
   ratios. Budget option: **Slip clutch** (S11) — insert/drop 1 sample per
   correction quantum behind a 1–2 ms crossfade; zero latency/CPU, small
   periodic artefacts (C7). Either runs on the existing audio record thread;
   no new thread, no allocation in the callback (S11 real-time guidance).
3. **Timestamps:** after correction, stamp audio by QPC anchored at take
   start (first packet QPC ≡ t0 ≡ first video frame wallclock). Sample
   count now matches PTS duration by construction; CFR video grid and audio
   share one clock domain. MF `WriteAudio` caller passes QPC-HNS timestamps;
   ffmpeg pipe PTS (sample-count) now agrees with wallclock video PTS.
4. **Priming (per backend, §3.3):** ffmpeg — assert elst in tests (ffprobe
   start_time ≈ −priming), no DSP change. MF Built-in — measure MF AAC
   priming by impulse fixture (§3.1); compensate losslessly by shifting
   **video** start PTS by +priming duration (first frame held for priming
   duration; audio content then aligns) — sub-frame issue: at 30 fps CFR
   the 21.3 ms ffmpeg-class priming is <1 frame; implement as audio
   timestamp offset −priming if the sink accepts negative first PTS
   (empirical GO/NO-GO test on rig), else video-shift with VFR first-frame
   duration. Fallback: PCM head-trim of priming samples (loses ≤44 ms of
   head content to encoder smear — documented, bounded).
5. **Pacing:** keep MF throttling ON for now (C6); QPC-gridded timestamps
   stabilise SinkWriter interleave (§5.3). Revisit only if stalls persist,
   then bounded per-stream queues + drop-oldest on the writer thread.

*Cost:* slope tracker trivial; sinc SRC ≪1 core at 48 kHz stereo (poly/slip
≈ free); added latency = SRC filter delay (sinc ~hundreds of samples ≈ ms —
irrelevant for record, must not be inserted in the live *monitoring* path);
code touchpoints: WASAPI capture packet loop, record tap (Output bus →
writer), `MfH264SinkWriter.WriteAudio` timestamp origin, one priming
fixture test. *Risk:* lowest of all options — fixes both backends, no
ffmpeg-pipe behaviour change, no filtergraph reinit exposure (C2 avoided).

### Option C — Timestamp-only correction (REJECTED as sole fix)

Stamp AAC packets with QPC PTS, keep sample count. Decoded duration is
still samplecount/rate (§1.2); muxers will pad/trim at packet quantum
(21.3 ms) producing steps, not smooth sync. Useful only as the *pairing*
mechanism inside Option B step 3. Reject standalone.

### Option D — Audio-clock-as-master (variant, situational)

Stamp video by audio-device position instead of QPC (both legs drift
together; A/V offset constant; CFR grid derived from device clock).
*Pros:* zero DSP. *Cons:* file duration becomes device-clock duration
(planted error vs wall-clock programme length); breaks with capture-card/
file-deck sources on third clocks (multi-source sets need per-source
regression to a common master anyway); live wallclock video path
(FfmpegCommandBuilder line 48) would need rework. Viable only for
single-loopback-source rigs. **Not recommended as the general design;**
Option B subsumes it (B's QPC master + audio SRC achieves the same constant
offset with honest wall-clock duration).

### Comparison

| Option | Backends fixed | Long-take (4 h) accuracy | CPU | Quality risk | Code risk |
|---|---|---|---|---|---|
| A1 wallclock+async | ffmpeg only | Good (continuous) | ~0 | C2 reinit bug; C3 stall | Low code, high pipe risk |
| A2 fractional asetrate | ffmpeg only | ATSC ≲1 h; EBU fails | ~0 (soxr small) | Integer-Hz residual | Lowest |
| **B producer SRC (rec.)** | **both** | **Bounded <1 ms + priming residue** | **small (sinc) / ~0 (slip)** | **C7 only if slip chosen** | **Moderate, localised** |
| C timestamp-only | both (cosmetic) | Fails (§1.2) | 0 | Packet-step artefacts | — |
| D audio-master | both | Constant offset, wrong duration | 0 | Multi-source clocks | Moderate rework |

---

## Recommended sequence for OpenVJ

1. **Measure (resolves D1):** packet-pair regression logger (§5 Step 0);
   confirm signed slope (expect ≈ −62 or ≈ −80 ppm) on the target device.
2. **Option B core:** continuous slope → sinc SRC (slip behind a build flag
   for CPU-poor rigs) in the Output-bus record tap; QPC-anchored timestamps
   to both writers. Acceptance: 30 min loopback record, beep/flash fixture
   (S13 method) offset < ±5 ms end-to-end.
3. **Priming closure:** impulse-measure MF AAC priming on rig; implement
   MF compensation (negative first PTS if accepted, else video-start
   shift); add ffprobe elst assertion for ffmpeg output + A/V-offset
   fixture to CI (S13 pattern, <5 ms gate).
4. **Hygiene (opportunistic, same PR series):** migrate `-vsync` →
   `-fps_mode` (per-output, S6); probe shipped ffmpeg for soxr; confirm the
   two pipe writers are independent async tasks (§5.1) — if not, split them
   before adding any correction load.

## Gaps

- **G1:** Media Foundation AAC encoder priming unmeasured (impulse fixture
  required; expect 1024 or 2112, must not assume).
- **G2:** Windows engine SRC (AUTOCONVERTPCM default vs SRC_DEFAULT_QUALITY)
  has no published quality metrics (S1/S2/S22 ordinal only); measure before
  relying on it anywhere in the record path.
- **G3:** EBU R37 primary PDF not opened (bot/secondary only, S14/S18);
  ATSC IS-191 and BT.1359 primaries likewise via opened summaries.
- **G4:** Per-device slope stability over temperature/session (does ppm
  wander ±10s of ppm during a set?) — the Step-0 logger over a full set
  answers this; continuous tracking (Option B) is robust either way.
- **G5:** Process-loopback and capture-device clocks may each carry their
  own slope vs QPC; Output-bus-only recording (current design) has one
  clock to correct, but any future multi-source record needs per-source
  trackers feeding the same QPC master.
- **G6:** Whether the MF MPEG-4 sink accepts negative first audio PTS
  (Option B step 4 GO/NO-GO) — rig test, minutes to answer.
- **G7:** Bundled ffmpeg build inventory: soxr present? version ≥7.1
  wallclock-pipe regression exposure (C3)? elst written for the native AAC
  encoder in the shipped build?

---

*Skipped: primary EBU/ATSC/ITU PDFs (secondary opened sources used, G3);
Rubberband evaluation (wrong tool class for ppm SRC, §1.4). Risk: MF AAC
priming value and MF sink negative-PTS acceptance are unmeasured on the
target rig (G1/G6) — both are fixture tests, not design unknowns.*

---

## Source URLs (verified re-open 2026-12-17)

Each URL below was re-fetched with webfetch on 2026-12-17 (follow-up fix);
"Opened successfully" means the fetch returned the identified page content
(title/headings matched to the S-row), not a redirect shell or bot wall.
**Result: 22 of 22 re-verified. None dropped, none UNVERIFIED.**

| ID | URL | Confirmation (2026-12-17 re-open) |
|---|---|---|
| S1 | https://learn.microsoft.com/en-us/windows/win32/coreaudio/audclnt-streamflags-xxx-constants | Opened successfully — "AUDCLNT_STREAMFLAGS_XXX Constants", canonicalUrl matches; AUTOCONVERTPCM/SRC_DEFAULT_QUALITY rows present |
| S2 | https://learn.microsoft.com/en-us/windows/win32/coreaudio/device-formats | Opened successfully — "Device Formats"; shared-mode limited-conversion paragraph present |
| S3 | https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudiocaptureclient-getbuffer | Opened successfully — "IAudioCaptureClient::GetBuffer"; pu64DevicePosition/pu64QPCPosition params present |
| S4 | https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording | Opened successfully — "Loopback Recording"; shared-mode-only loopback statement present |
| S5 | https://ffmpeg.org/ffmpeg-resampler.html | Opened successfully — "FFmpeg Resampler Documentation"; async/first_pts/min_comp/min_hard_comp options present |
| S6 | https://ffmpeg.org/ffmpeg.html | Opened successfully — "ffmpeg Documentation" (large page, fetched and identified; fps_mode documented in §5) |
| S7 | https://developer.apple.com/library/archive/technotes/tn2258/_index.html | Opened successfully — "Technical Note TN2258: AAC Audio - Encoder Delay and Synchronization"; 2112 priming section present |
| S8 | https://learn.microsoft.com/en-us/windows/win32/medfound/mpeg-4-file-sink | Opened successfully — "MPEG-4 File Sink"; Limitations bullet "does not support edit lists ('edts' and 'elst' boxes)" re-confirmed |
| S9 | https://www.ietf.org/rfc/rfc9559 | Opened successfully — "RFC 9559: Matroska Media Container Format Specification" (RFC Editor page) |
| S10 | https://libsndfile.github.io/libsamplerate/ | Opened successfully — libsamplerate home; arbitrary/time-varying ratio + 145 dB claim present |
| S11 | https://github.com/HEnquist/rubato | Opened successfully — "HEnquist/rubato" README; Asynchronous resampling + Slip sections present |
| S12 | https://mediabunny.dev/blog/project-sync | Opened successfully — "Project Sync: The journey to sample-perfect audio/video sync with WebCodecs" (2026-11-03); 2112 @48 kHz = 44 ms measurement present |
| S13 | https://dev.to/masonwritescode/find-and-fix-aac-priming-drift-in-ffmpeg-pipelines-that-split-out-the-audio-34f | Opened successfully — "Find and fix AAC priming drift in FFmpeg pipelines…"; +21.4 ms stacking lab present |
| S14 | https://tvtechnology.com/opinions/managing-lip-sync-267386 | Opened successfully — TV Tech "Managing lip sync" (Brad Dick, 2012-05-11); BT.1359 +45/−125, ATSC +15/−45, EBU R37 +40/−60 present |
| S15 | https://www.tvtechnology.com/opinions/atsc-recommends-av-sync-rules | Opened successfully — TV Tech "ATSC Recommends AV Sync Rules" (2004-01-07); IS-191 +15/−45 encoder-input present |
| S16 | https://sekin.in/how-to-run-ffmpeg-with-separate-audio-and-video-pipes-without-deadlocks | Opened successfully — "How to Run FFmpeg with Separate Audio and Video Pipes Without Deadlocks"; one-worker-per-input / thread_queue_size-not-a-cure present |
| S17 | https://mathewsachin.github.io/blog/2017/07/28/ffmpeg-pipe-csharp.html | Opened successfully — "Piping to ffmpeg.exe with C#"; "ffmpeg reads all of its inputs sequentially…" present |
| S18 | https://en.wikipedia.org/wiki/Audio-to-video_synchronization | Opened successfully — "Audio-to-video synchronization"; EBU R37 +40/−60 end-to-end, +5/−15 per stage present |
| S19 | https://learn.microsoft.com/en-us/windows/win32/api/mfidl/nf-mfidl-mfcreatempeg4mediasink | Opened successfully — "MFCreateMPEG4MediaSink function"; max 1 video + 1 audio, seekable stream present |
| S20 | https://learn.microsoft.com/en-us/windows/win32/medfound/mf-sink-writer-disable-throttling | Opened successfully — "MF_SINK_WRITER_DISABLE_THROTTLING attribute"; default WriteSample blocks/rate-limits present |
| S21 | https://markheath.net/post/2022/4/30/wasapi-sample-rate-conversion | Opened successfully — "Automatic Sample Rate Conversion with WASAPI" (2022-04-30); AUTOCONVERTPCM works, exclusive-mode caveat present |
| S22 | https://matthewvaneerde.wordpress.com/2017/10/17/how-to-negotiate-an-audio-format-for-a-windows-audio-session-api-wasapi-client/ | Opened successfully — "How to negotiate an audio format for a WASAPI client" (2017-10-17); AUTOCONVERTPCM acceptance table present |

### Load-bearing in-tree claims — re-verified 2026-12-17

1. **QPC-vs-sample-count asymmetry (ffmpeg live path) — CONFIRMED.**
   `src/OpenVJ.Platform.Win/Encode/FfmpegCommandBuilder.cs`:
   - Lines 38–42: comment states live video is stamped by arrival wall clock,
     with CFR fill keeping file duration real-time.
   - Line 48 (live branch): `-framerate <fps> -use_wallclock_as_timestamps 1 -i pipe:0`
     — video stdin gets wall-clock timestamps.
   - Lines 53–59: audio named-pipe input gets only
     `-f <pcm> -ar <nominal SampleRate> -ac <Channels> -i <audioPipePath>` —
     **no** `-use_wallclock_as_timestamps`, **no** `aresample`/`asetrate`
     correction in `BuildVideoArgs`. Audio PTS are therefore generated from
     sample count at the nominal rate while video PTS track wall clock —
     exactly the asymmetry §1/§5 of this ledger relies on. (The legacy
     `BuildMuxArgs`, lines 196–242, is the only place with integer-rate
     reinterpretation, lines 209–211 and 226–227; it is not the live path.)
2. **MF sink has no edit-list support — CONFIRMED (external) + in-tree usage.**
   S8 (Microsoft Learn, MPEG-4 File Sink, Limitations): "The MPEG-4 file sink
   does not support edit lists ('edts' and 'elst' boxes)" — re-confirmed on
   the 2026-12-17 re-open above. In-tree built-in writer:
   `src/OpenVJ.Platform.Win/Encode/MfH264SinkWriter.cs` —
   `CreateConfiguredWriter()` at line 226 opens the sink via
   `MFCreateSinkWriterFromURL` at line 248 (null attributes; throttling
   deliberately left ON per comment lines 236–238) and configures audio via
   `ConfigureAudioStreams(writer!, audio)` at line 285. No edts/elst handling
   exists in this file (and none is possible through this sink, per S8) —
   hence §3.2/§3.3's conclusion that Built-in MP4s cannot trim AAC priming
   in-container stands.
