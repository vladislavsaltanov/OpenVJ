# L12 — Live-Show Reliability Engineering for OpenVJ

Date: 2026-12-17 · Lane: L12 Deep Research (degrade-never-fail, backpressure, crash-safe recording, watchdog, autosave)
Method: websearch for discovery, **webfetch OPEN only** for evidence. 21 distinct sources opened and cited below as [S#]. Search-result snippets that were never opened are **not** cited as findings (see Gaps).
Local grounding (verified in repo, not web): current ffmpeg record args add only `-movflags +faststart` for mp4/mov (`src/OpenVJ.Platform.Win/Encode/FfmpegCommandBuilder.cs:186,238`); startup recovery scans only legacy `<take>.video.mkv` + `.audio.wav` pairs (`src/OpenVJ.Desktop/Rendering/RecordingRecovery.cs:12-13,16-34`); `docs/settings-and-recording.md:63` states interrupted new ffmpeg takes can remain an unfinished container; auto-degrade is preview-only, record frames excluded from its observation (`docs/spec-v2.2.md` degrade section, `docs/settings-and-recording.md:42,46`); ffmpeg locator probes encoder capability with tiny lavfi encodes and accepts major >= 6 (`src/OpenVJ.Desktop/Rendering/FfmpegLocator.cs:26-27,103-130`); preset `scene/3` save already writes `<path>.tmp` then `File.Move(overwrite:true)` (`src/OpenVJ.Core/Presets/ScenePresetSerializer.cs:141-145`), while settings save truncates in place via `File.WriteAllText` (`src/OpenVJ.Desktop/AppSettings.cs:218`); autosave interval/mode already exists (default 5 min, modes separate/project/appdata, `AppSettings.cs:18-21,180-197`).

---

## Sources opened (21 distinct)

| ID | Source (opened via webfetch) | Used for |
|---|---|---|
| S1 | OBS blog, "Writing an MP4 Muxer for Fun and Profit" (Hybrid MP4) — https://obsproject.com/blog/obs-studio-hybrid-mp4 | moov-at-end fragility, fragmented downsides, hybrid soft-remux design |
| S2 | OBS KB, Encoding Performance Troubleshooting — https://obsproject.com/kb/encoding-performance-troubleshooting | reduce output resolution / 60→30 fps rungs; GPU overload framing |
| S3 | OBS forum guide, fragmented MP4 crash fix (`frag_keyframe+empty_moov`, GOP-loss claim, ~0.1% overhead report) — https://obsproject.com/forum/resources/how-to-fix-mp4-mov-files-corrupting-when-obs-studio-crashes.1293/ | per-GOP fragment loss window |
| S4 | FFmpeg Formats Documentation, MOV/MP4 muxer § Fragmentation + Options — https://ffmpeg.org/ffmpeg-formats.html | fragmentation triggers (`frag_duration`, `frag_size`, `+frag_keyframe`), `hybrid_fragmented` semantics, memory note |
| S5 | RFC 9559, Matroska Media Container — https://www.ietf.org/rfc/rfc9559 | EBML layout, Cluster/Cues, error-resilience design goal, damaged-stream resync |
| S6 | Microsoft Learn, Handling Video Device Loss — https://learn.microsoft.com/en-us/windows/win32/medfound/handling-video-device-loss | `WM_DEVICECHANGE` + symbolic-link device-loss detection |
| S7 | Microsoft Learn, MPEG-4 File Sink — https://learn.microsoft.com/en-us/windows/win32/medfound/mpeg-4-file-sink | MF sink `moof` support (Win8+), `mfra` not supported, finalization constraints |
| S8 | Microsoft Learn, MFCreateFMPEG4MediaSink — https://learn.microsoft.com/en-us/windows/win32/api/mfidl/nf-mfidl-mfcreatefmpeg4mediasink | dedicated fragmented-MP4 sink API |
| S9 | Microsoft Learn, MF_MPEG4SINK_MOOV_BEFORE_MDAT — https://learn.microsoft.com/en-us/windows/win32/medfound/mf-mpeg4sink-moov-before-mdat | moov-first costs an extra copy/remux; not free on MF path |
| S10 | Resolume support, Composition (FrameRate section) — https://resolume.com/support/composition | fps dipping 40–60 under load; deliberate 30 fps cap for constant frame time |
| S11 | Resolume support, Live Streaming with Resolume & OBS — https://resolume.com/support/en/streaming | Resolume→OBS via NDI delegation pattern (encode/stream is a separate sink) |
| S12 | OBS KB, Stream Connection Troubleshooting — https://obsproject.com/kb/stream-connection-troubleshooting | dynamic bitrate: lower bitrate instead of dropping frames; does not fix root cause |
| S13 | systemd.service man page (WatchdogSec / Restart= / RestartSteps) — https://www.freedesktop.org/software/systemd/man/latest/systemd.service.html | heartbeat watchdog + exponential-backoff restart + burst cap pattern (transferable design) |
| S14 | AWS MediaConnect, Source failover — https://docs.aws.amazon.com/mediaconnect/latest/ug/source-failover.html | 500 ms no-data failover trigger; merge-mode binary-identical + recovery-window tradeoff |
| S15 | Haivision SRT README — https://github.com/haivision/srt | ARQ retransmission, constant-latency buffer, bonding/broadcast redundancy |
| S16 | NDI-RECV SDK docs — https://docs.ndi.video/all/developing-with-ndi/sdk/ndi-recv | auto-reconnect receiver, frame-sync drop/duplicate, dropped-frame counter API, short receiver queue |
| S17 | 0xkiire, Crash Consistency: fsync(), rename(), Durable Writes — https://0xkiire.com/crash-consistency-fsync-rename | temp+fsync+rename+fsync-dir pattern; write ≠ durable |
| S18 | SQLite, Atomic Commit In SQLite — https://www.sqlite.org/atomiccommit.html | journal flush before commit instant; hot-journal rollback after power loss |
| S19 | FFmpeg Cookbook, moov atom not found / fragmented recovery — https://ffmpeg-cookbook.com/en/articles/moov-atom/ | `frag_duration 4000000` example; hybrid cannot combine with faststart; remux repair `-c copy` |
| S20 | Wikipedia, Uncompressed video (Data rates) — https://en.wikipedia.org/wiki/Uncompressed_video | rate = depth × W × H × fps; 4K60 24-bit = 11.9 Gbit/s anchor |
| S21 | Pro Gear DB, Uncompressed Video Data Rate — https://new-cinema.com/en/glossary/video/uncompressed-video-data-rate/ | bits/pixel by sampling (4:2:0 = 1.5×depth, 4:2:2 = 2×, 4:4:4 = 3×), stride/packing overhead, queue-burst model |

Excluded: two Ableton autosave/recovery help pages were attempted via webfetch and failed to load; per the OPEN-only rule they are not counted or cited (see Gaps).

---

## Findings

### F1. Regular MP4 is structurally crash-fragile; the failure is total, not partial

A normal MP4 keeps `mdat` (media) first and writes the `moov` index at finalization; `moov` is required to interpret `mdat`, so interruption by crash, BSOD, disk-full or power loss before finalization leaves a file that is "extremely difficult — if not impossible — to recover" [S1]. FFmpeg's own formats doc states the same contract from the muxer side: a fragmented file "is decodable even if the writing is interrupted (while a normal MOV/MP4 is undecodable if it is not properly finished)", and fragmentation also bounds muxer memory on very long files because a normal MP4 stores per-packet info until close [S4]. Repair of a moov-less regular MP4 is not a decode problem FFmpeg can solve alone — without `moov` neither player nor FFmpeg can locate frames; recovery tools rebuild `moov` from a donor file with identical settings [S19]. This is exactly OpenVJ's current exposure: live ffmpeg takes go straight to the final container with `+faststart` [local: FfmpegCommandBuilder.cs:186], and `faststart` only relocates a *finished* index to the front for playback start [S19] — it provides zero crash resilience (and, per S19, `hybrid_fragmented` cannot be combined with `faststart` at all).

### F2. Fragmented MP4 bounds loss to one fragment; Hybrid MP4 removes its compatibility cost

Fragmented MP4 writes an initially incomplete `moov` plus a `moof`+`mdat` pair per fragment; everything up to the last complete fragment remains readable after interruption [S1]. With `frag_keyframe+empty_moov`, each GOP is its own fragment, so a crash loses "at worst, a single GOP" [S3]; fragment cutting in FFmpeg can be triggered by `frag_duration`, `frag_size`, `min_frag_duration`, `+frag_keyframe` or `+frag_custom`, cutting when any specified condition fires [S4], e.g. `-frag_duration 4000000` caps fragments at 4 s (microseconds), with keyframe cuts allowed earlier [S19]. Pure fragmented downsides documented by OBS: poor editor/player support, slow start-from-HDD/network (per-fragment headers must be read), missing duration in file browsers, and livestream-style playback without seeking in some players [S1].

Hybrid MP4 keeps fragmentation during recording, then at clean stop writes a full `moov` at the end and overwrites the placeholder `free` box with an `mdat` header spanning the whole file, hiding fragments inside — the result "appears to be a regular MP4" while an unfinalized interrupted file "still [is] a valid fragmented MP4 that can be remuxed if necessary" [S1]. FFmpeg exposes the same idea as `hybrid_fragmented`: write fragmented for recoverability (readable mid-write / after unclean abort), convert to regular non-fragmented on successful finish for compatibility and seeking [S4]; an aborted hybrid file can be remuxed to regular with `ffmpeg -i broken.mp4 -c copy fixed.mp4` [S19]. OBS notes its implementation adds safety nets beyond FFmpeg's and that FFmpeg merged an equivalent feature independently [S1] — i.e. this is now a convergent industry pattern, not an OBS quirk.

### F3. MKV was resilient locally but pays with a separate mux step and split A/V

Matroska (RFC 9559) lists error resilience ("can recover playback even when the stream is damaged") as a design goal [S5]; its layout requires `Info`+`Tracks` before the first `Cluster` to be playable, allows unknown-size `Segment`/`Cluster` (live-friendly), and puts timestamps in each `Cluster` specifically to help resynchronize on damaged streams [S5]. `Cues` (seek index) is recommended for seeking, not required for playability — without it a reader must "hunt and peck" [S5]. That is why OpenVJ's legacy `.video.mkv`+`.audio.wav` intermediates survive crashes well; the cost is structural: two files, clock-skew compensation at mux time (visible in `BuildMuxArgs` audio-rate reinterpretation, FfmpegCommandBuilder.cs:193-194), a final remux that must itself complete, and temp files deleted only after success. Container comparison for a live take:

| Container strategy | Interrupted write result | Clean-stop result | Editor compat | Extra cost |
|---|---|---|---|---|
| Regular MP4 (`+faststart`, current) | Undecodable (no `moov`), donor-file repair only [S1][S19] | Regular MP4, index front | Universal | None |
| Fragmented MP4 (`frag_keyframe+empty_moov`) | Playable to last complete fragment; lose ≤1 fragment/GOP [S3] | Fragmented file | Weak in editors/players, slow seek [S1] | ~0.1% size in one reported test [S3] (single-user, indicative only) |
| **Hybrid MP4 (fragmented → finalized)** | Valid fragmented MP4, remux-to-regular with `-c copy` [S1][S19] | Appears regular MP4, seekable [S1][S4] | Universal after clean stop | Finalization overwrite only; incompatible with `faststart` [S19] |
| MKV intermediate + WAV, mux at stop (legacy) | Both intermediates survive; mux later [local] | Final container after remux | Final file universal | Two files, skew handling, remux window [local] |

### F4. The MF (Media Foundation) record path has its own fragmented option — audit needed

Windows is not ffmpeg-only for OpenVJ (hardware MP4 record path exists in the Windows suite). MF provides `MFCreateFMPEG4MediaSink` explicitly "for authoring fragmented MP4 files" [S8], and the standard MPEG-4 sink supports movie fragments (`moof`) since Windows 8 while not supporting `mfra` [S7]. Forcing `moov`-before-`mdat` on the MF sink "involves an additional file copying/remuxing" [S9] — so on MF, moov-first is a post-pass, not a recording property. Which sink the current hardware record path actually uses was not verified in this lane (Gap G4); the recommendation (F2) applies to whichever path writes live takes, ffmpeg first because it is the confirmed vulnerable one.

### F5. Backpressure policy: drop a frame, degrade the work — never stall the show

Three distinct, separately-counted failure signals recur across vendors, and conflating them produces wrong fixes: (a) rendering/composition cannot produce a frame in budget, (b) encoder cannot consume frames at line rate, (c) network/disk cannot drain encoded bytes. OBS's KB treats (b) under "encoding overloaded" and prescribes reducing output resolution and dropping 60→30 fps [S2]; its connection KB defines network dropped frames as frames the program was "forced to drop … in order to compensate", rising to disconnect if sustained [S12]. Resolume documents the same physics from the VJ side: under load fps "will start dipping … fluctuating between 40 fps and 60 fps", and deliberately capping at 30 fps makes "every frame takes exactly the same time to render" and playback "perceivably smoother" — while also warning that raising a cap does nothing when the machine renders at 23 fps [S10].

Policy synthesis for OpenVJ (engineering recommendation, consistent with all three):

1. **Pre-encode drops are free; post-encode drops are not.** Dropping an input frame before encoding merely changes what the encoder sees. Dropping compressed packets after encoding breaks inter-frame references — recovery must align to the next IDR/keyframe (the existing drop-to-next-IDR rule for LAN ingest is the same principle at the receiver). Fragment boundaries should therefore coincide with GOP boundaries (F2).
2. **Drop frame → halve fps → halve resolution → lower bitrate/preset**, in that order for the *preview/live* path. OBS dynamic bitrate is the bitrate rung in isolation: it "will lower the bitrate when your connection cannot keep up, rather than dropping frames" but "doesn't solve the root cause" and reduces quality [S12] — a continuity tool, not a repair.
3. **Stall is the only forbidden response.** A stalled producer blocks vsync/audio and converts a transient overload into unbounded latency (see queue math). OpenVJ's current record-path rule (record frames always full-res, never dropped, excluded from degrade observation [local]) is correct for *quality* but must be paired with an explicit record-side emergency policy: if the encoder/disk truly cannot keep up, the ladder for recording is bitrate/preset first, then fps, then resolution — announced in metrics — rather than silent unbounded buffering or a frozen show. Today that record-side ladder is unspecified (Gap G2).

### F6. Queue-sizing math at 4K60 (computed, §Queue math)

Uncompressed queue cost is dominated by format, not by depth tweaks: a single 4K60 NV12 frame is 12,441,600 B (11.87 MiB); RGBA8 is 31.64 MiB/frame. Any CPU-side queue measured in *frames* is therefore a memory commitment of ~12–32 MiB per buffered frame and 16.7 ms of latency per frame at 60 fps. Compressed-packet queues are three orders of magnitude cheaper per second of stall cover (~5.4 MiB per second at 45 Mbit/s). Consequence: keep queues bounded in **frames** on the GPU (texture ring, zero-copy per invariant 2), bounded in **seconds** for compressed packets, and never let the ffmpeg rawvideo stdin path become an unbounded frame queue — a 10% producer/consumer rate mismatch at 4K60 NV12 accumulates ~71 MiB/s, i.e. ~4.3 GiB/min, before any OOM recovery conversation. Full table below.

### F7. Watchdog/auto-restart: detect by identity + staleness, restart with backoff and a cap

Media Foundation's documented device-loss mechanism is identity-based: register for `KSCATEGORY_CAPTURE` device notifications, handle `WM_DEVICECHANGE`, compare the notification's device-interface name against the device's symbolic link (`MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK`), and close only on match [S6]. Identity matters because a re-enumerated camera is a *new* device object even when it is the same physical camera — index-based reopening is the classic failure. The NDI receiver SDK embodies the complementary pattern: it may "remain 'connected' … even when they are no longer available" and "will automatically reconnect if the source becomes available again", exposes dropped-frame and queue-depth counters, and uses a frame synchronizer that drops/duplicates to absorb clock differences [S16] — i.e. reconnect is a background state, not a user prompt during a show.

For restart discipline, systemd's service watchdog is the clearest published model: the service must heartbeat (`WATCHDOG=1`) at least twice per `WatchdogSec` window; a missed deadline fails the unit (SIGABRT by default) and `Restart=on-watchdog|on-failure` restarts it after `RestartSec`, with optional exponential steps (`RestartSteps`/`RestartMaxDelaySec`, ratio = (max/seq)^(1/steps)) and a start-rate limit (`StartLimitBurst` per interval) that stops infinite restart loops [S13]. Transfer to OpenVJ's Windows in-process watchdog (recommendation): heartbeat = last-presented frame timestamp per capture source; thresholds — warn at >250 ms stale, reopen-by-symbolic-link at >500 ms (borrowing MediaConnect's published 500 ms no-data switch trigger [S14]), synthetic/black degrade (already the FrameHold philosophy [local]) if reopen fails; backoff 1s→2s→4s→… capped, max ~5 reopen attempts per 5 min before parking the source as failed-and-announced. Transport note: SRT reaches the same goal differently — constant-latency ARQ buffer plus bonding/broadcast duplicate paths for hitless failover [S15]; MediaConnect merge mode generalizes this but requires binary-identical sources and trades recovery-window delay for correction room [S14]. For OpenVJ's LAN/NDI ingest, the actionable imports are the counter API idea [S16] and the 500 ms trigger [S14], not SRT itself.

### F8. Show-file autosave: rename gives atomicity, fsync gives durability — OpenVJ has the first, not the second

The durable-write recipe is sequential and every step guards a different boundary: write temp in the target directory → `fsync` temp → `rename` over target → `fsync` directory; "`write()` returns before data is durable; only `fsync` forces it to storage" and "rename gives an atomic name switch but not durability on its own" [S17]. SQLite's atomic commit is the same shape at transaction scale: journal content is flushed to stable storage *before* the commit instant (journal deletion), and a hot journal left by power loss is rolled back on next open [S18]. Mapped to OpenVJ (verified locally): `ScenePresetSerializer.Save` already does temp-write + `File.Move(overwrite)` with an explicit crash comment [local: ScenePresetSerializer.cs:141-145] — process-crash-safe visibility, but no `Flush(true)`/fsync before the move, so a power loss in the window can still expose a zero/garbage preset; `AppSettingsStore.Save` writes in place with `File.WriteAllText` [local: AppSettings.cs:218] — a torn settings file, mitigated by degrade-to-defaults on load [local: AppSettings.cs:107-110,170-177] but still the weakest writer. Autosave cadence/modes exist already (5 min default; separate/project/appdata [local]); what is missing is (i) fsync on the preset path, (ii) a keep-last-N autosave rotation so a *valid-but-wrong* autosave (bad edit auto-saved) does not clobber the last good show file, and (iii) a startup rule: if the project file fails `scene/3` validation, offer the newest autosave instead of a hard failure.

---

## Queue-sizing math (computed for this lane)

Formulae: frame bytes = W × H × avg bytes/pixel, where avg bits/pixel = 1.5×depth (4:2:0), 2×depth (4:2:2), 3×depth (4:4:4/RGB), 4×depth (RGBA) [S21]; 4K60 24-bit anchor = 11.9 Gbit/s [S20]. Numbers below were computed by script for this document (3840×2160 = 8,294,400 px).

| Format @3840×2160 | Bytes/frame | MiB/frame | @60 fps throughput |
|---|---|---|---|
| NV12 8-bit 4:2:0 (1.5 B/px) | 12,441,600 | 11.87 | 746.5 MB/s |
| P010 / RGB24 (3 B/px) | 24,883,200 | 23.73 | 1,493.0 MB/s |
| RGBA8 (4 B/px) | 33,177,600 | 31.64 | 1,990.7 MB/s |
| NV12 half-res 1920×1080 | 3,110,400 | 2.97 | 186.6 MB/s |

Bounded-queue cost = depth × frame size; latency added = depth / fps.

| Queue depth (frames) | NV12 4K60 memory | Latency @60 | Latency @120 |
|---|---|---|---|
| 2 | 23.7 MiB | 33 ms | 17 ms |
| 4 | 47.5 MiB | 67 ms | 33 ms |
| 8 | 94.9 MiB | 133 ms | 67 ms |
| 16 | 189.8 MiB | 267 ms | 133 ms |
| 60 (1 s) | 711.9 MiB | 1000 ms | 500 ms |

Compressed-side cover (video only; add audio ≈0.2 MB/s per stereo AAC-128k): at 45 Mbit/s (5.625 MB/s), buffering 0.5 s / 1 s / 2 s / 5 s of encoder stall costs 2.68 / 5.36 / 10.73 / 26.82 MiB. GOP/fragment loss window: 60 / 120 / 250 frames = 1.00 / 2.00 / 4.17 s at 60 fps — the fragment duration *is* the worst-case recording loss on crash, so it should be chosen deliberately (recommendation: 2 s = 120 frames @60, keyframe-aligned).

Rules that follow: (1) bound every queue in frames *and* bytes, with the byte bound derived from the table for the active format (stride/padding can exceed W×H×bpp [S21] — use the allocator's real frame size, not the ideal); (2) a queue deeper than ~8 frames @4K60 is buying >130 ms latency and >95 MiB to hide a sustained rate mismatch that dropping/halving would fix cheaper; (3) alert on sustained queue occupancy, not just overflow — occupancy is the early-warning signal (§Failure scenarios).

---

## Failure scenarios

| # | Scenario | Detection signal (must exist) | Immediate degrade (show continues) | Recording impact | Recovery path | Reset / hysteresis |
|---|---|---|---|---|---|---|
| 1 | GPU render p95 > frame budget | work p95 over budget 3 frames running (existing trigger [local]) | Preview: frame-skip → half-res; record excluded [local] | None (by design) | Auto when headroom returns | Step up only after 5 s sustained improvement [local spec] |
| 2 | Encoder/ffmpeg stdin stalls (queue full) | Encoded-writer lag counter; queue occupancy > threshold sustained | Drop pre-encode frames (preview first); then fps halve; never block render thread | If sustained: declared record ladder bitrate→fps→res (F5) with metric banner | Encoder drains; no restart needed for transient | Occupancy back under low-water for N s before restoring rate |
| 3 | Disk full / write stall mid-take | Write-return errors; free-space preflight at record start | Continue show + preview; announce record failure once, keep trying next take | Regular MP4: total loss [S1]. Hybrid: valid fMP4 to last fragment [S1] | Preflight free-space check; fragmented/hybrid write (F2) | n/a (operator frees space) |
| 4 | Process crash / kill during take | `moov` absent / finalization flag missing on next startup scan | n/a (post-mortem) | Regular: undecodable [S1][S19]. Hybrid: remux `-c copy` [S19] | Extended startup scan: legacy mkv+wav pairs *and* unfinished hybrid/fragmented mp4 → offer remux (F2) | Delete fragments only after successful remux [local pattern] |
| 5 | Power loss during take or preset save | Hot journal / torn temp on restart [S18] | n/a | Same as #4; preset visible-but-not-durable window (F8) | Fragment remux; preset tmp+rename (+flush to add) [S17][S18] | n/a |
| 6 | Capture device unplugged / preempted | `WM_DEVICECHANGE` symbolic-link match [S6]; frame staleness >500 ms [S14] | Hold last texture / synthetic / black for that source; graph continues [local] | Source freezes/black in record (declared, not silent) | Background re-enumerate by symbolic link, reopen same format; backoff 1→2→4 s, cap attempts (F7) [S13][S16] | Source healthy for ≥2 s of frames before restoring full rate |
| 7 | Device returns as new index/format change | Enumeration diff; format-change event [S16] | Remain on held/synthetic until formats lock | Gap bounded by reopen time | Re-acquire negotiated format; do not assume old index [S6] | Two consecutive good intervals |
| 8 | Live-source encoder fails to start | Capability probe at startup [local: FfmpegLocator] | Fall back next codec in probe order; then MF path; then explicit "record unavailable" | No take, but show unaffected | Probe already exists — extend it to muxer flags (F2/G1) | n/a |
| 9 | LAN/NDI ingest jitter or loss burst | Receiver dropped-frame counter + queue depth [S16]; frame variance | Frame-sync drop/duplicate [S16]; below that, drop-to-next-IDR | Record has declared gap, timestamps continuous | Auto-reconnect background state [S16]; 500 ms switch trigger for redundant source [S14] | Counter rate normal for ≥5 s |
| 10 | Audio device loss / clock drift | Capture timestamps vs nominal rate (skew already compensated at mux [local]) | Video-only record degrade (existing deterministic degrade [local]) | Video take preserved; audio marked absent | Reopen device; keep WAV-sidecar legacy recovery [local] | n/a |
| 11 | Corrupt/invalid `scene/3` on load | Serializer validation exception [local] | Load last-good autosave instead of failing show load (F8) | n/a | Keep-last-N autosave rotation; surface which generation loaded | n/a |
| 12 | Thermal/sustained throttle | Frame-time p95 creep with low instantaneous load | Same ladder as #1, one rung at a time (prefer fps cap for constant frame time [S10]) | Record ladder only if encoder-bound (F5) | Cooling/headroom returns | 5 s hysteresis as #1 |

---

## OpenVJ implications (prioritized)

**P0 — Crash-safe live recording (adopt hybrid fragmented MP4).** For ffmpeg live takes in mp4/mov: replace `-movflags +faststart` with fragmented writing (`+frag_keyframe` matched to encoder GOP, `-frag_duration` cap ≈2 s) finalized via `hybrid_fragmented` where supported; drop `+faststart` for live takes (incompatible [S19]; final hybrid file is a regular MP4 by appearance [S1]). Capability-probe the flag at startup exactly like encoders are probed today [local: FfmpegLocator.ProbeAsync] — do not gate on version number alone, since the accepted floor is currently major ≥6 [local] and flag availability is a muxer property. Fallback for incapable ffmpeg: plain fragmented (`frag_keyframe+empty_moov`) + automatic post-stop remux-to-regular pass, or leave fragmented and surface remux in the recovery UI. Extend `RecordingRecovery.Scan` beyond `.video.mkv` pairs to unfinished fragmented/hybrid finals (detect: no final `moov` / probe failure with valid fragmented header), offering the same mux-then-delete-temps flow that already exists [local]. Keep the legacy MKV+WAV scan indefinitely — old crash dirs exist on user machines [local].

**P0 — Record-side degrade ladder, declared.** Keep preview-only auto-degrade and record-frame exclusion [local], but specify the record emergency ladder (encoder preset/bitrate → fps → resolution) with metrics/HUD surfacing, so sustained encoder/disk overload degrades the *take* explicitly instead of stalling the show or growing memory (F5/F6). Split counters permanently: render-lag / encode-lag / write-lag / dropped-to-IDR, mirroring the three-signal discipline in S2/S12/S16.

**P1 — Bounded queues with byte budgets.** Audit every frame/packet queue on capture→GPU→encode→ffmpeg-stdin path against the §Queue math table; bound in frames and bytes using real allocated stride sizes [S21]; alert on sustained occupancy. Compressed-packet buffering of 1–2 s is cheap insurance (5–11 MiB @45 Mbit/s); uncompressed buffering beyond ~8 frames @4K60 is not.

**P1 — Capture watchdog.** Implement `WM_DEVICECHANGE` symbolic-link matching [S6] plus a staleness watchdog (warn >250 ms, reopen >500 ms [S14]) running off the render thread, reopen-by-identity with exponential backoff and an attempts cap (pattern from S13), held-texture/synthetic degrade while down, and a dropped/stale counter per source (API shape from S16). Never modal-dialog during a show.

**P1 — Autosave hardening.** Add `Flush(true)` (fsync) on the preset temp file before `File.Move` [S17][S18] (one-line change at ScenePresetSerializer.cs:143-144 pattern); apply the same to settings save or accept its degrade-to-defaults mitigation explicitly; keep-last-N timestamped autosaves with load-fallback to newest *valid* generation (F8). Versioning itself (`scene/3` + migrations [local]) is already sound; this lane adds durability + rotation, not a new schema.

**P1 — MF record path audit.** Determine which MF sink the hardware record path uses; if it finalizes a regular MP4, evaluate `MFCreateFMPEG4MediaSink` [S8] for the same crash property, remembering moov-first on MF costs a remux copy [S9] and `mfra` is unsupported [S7].

**P2 — Fragmented-file UX.** Pure-fragmented leftovers need a one-click "remux to MP4" in recovery UI (editors/players are weak on fragments [S1]); hybrid clean-stop files need none. Consider post-stop optional faststart remux only as an explicit export step, never as the recording format.

### Verdict on fragmented MP4 for live record safety

**Adopt — via Hybrid MP4, not pure fragmented, and not plain `+faststart`.** The evidence is convergent across OBS's shipped muxer [S1], FFmpeg's muxer options [S4], and independent recovery guidance [S19]: fragmented writing converts catastrophic total loss (missing `moov`) into loss bounded by one fragment (≤ GOP/frag_duration window [S3][S19]), and hybrid finalization restores universal MP4 compatibility on clean stop while leaving interrupted files remuxable with `-c copy` [S1][S19]. Conditions: (1) capability-probe `hybrid_fragmented`, fall back to `frag_keyframe+empty_moov` + remux; (2) remove `+faststart` from live mp4/mov args (incompatible [S19]); (3) align fragments to keyframes and cap duration (~2 s) so worst-case loss is deliberate; (4) extend startup recovery to unfinished fragmented/hybrid files; (5) kill-test matrix before shipping — SIGKILL ffmpeg mid-take, kill app mid-take, disk-full simulation — verifying playability, duration, and A/V sync of the recovered take (the OBS forum's kill-test is the same acceptance shape [S3]).

---

## Gaps and unverified claims

- **G1 — `hybrid_fragmented` version floor unverified in opened sources.** The opened FFmpeg doc describes the flag's semantics [S4] but the fetched text used here does not pin the first release containing it. Do not hard-code a version gate; probe capability by attempting a tiny fragmented encode to a temp file (extending the existing lavfi probe pattern [local]).
- **G2 — OpenVJ record-side overload policy unspecified.** Preview degrade and record exclusion are documented [local], but what happens when the *encoder/disk* cannot sustain a take (drop? stall? unbounded stdin buffer?) is not specified in the files inspected. F5's ladder is a recommendation, not a description of current behavior.
- **G3 — OBS encoder-queue depth not in opened sources.** The opened OBS KB pages establish the reduce-resolution/drop-fps rungs [S2] and network-drop definition [S12] but do not publish a numeric encoder queue depth; queue numbers here are derived from frame-size math (§Queue math), not vendor disclosure.
- **G4 — MF record sink identity unverified.** Whether the current Windows hardware record path uses the regular MPEG-4 sink or the fragmented sink [S7][S8] was not inspected in this lane; P1 audit required before claiming MF-path safety either way.
- **G5 — Vendor autosave cadence unverified.** Ableton's crash-recovery/backup documentation failed to fetch and is excluded per OPEN-only rule; rotation recommendations in F8 rest on SQLite/rename theory [S17][S18] and OpenVJ-local inspection only.
- **G6 — Fragment overhead figure is single-source.** The ~0.1% / 6 KB-per-file overhead and 250-frame default GOP are one user's 2021 measurements [S3]; treat as indicative. Overhead on OpenVJ's NVENC/AMF long-GOP takes is unmeasured — measure during the P0 kill-test.
- **G7 — No on-hardware validation.** All queue/fragment numbers are arithmetic from published formulae [S20][S21]; sustained-write behavior (fill state, thermal, simultaneous preview) still requires the representative-duration test both OBS-lineage guidance [S2] and S21's planning workflow imply.
