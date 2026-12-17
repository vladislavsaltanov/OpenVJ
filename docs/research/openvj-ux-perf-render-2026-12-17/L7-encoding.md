# L7 — Video Encoding Quality/Speed Tradeoffs 2024–2026 vs OpenVJ Record Presets

Date: 2026-12-17. Lane L7. Opened distinct URLs counted: **23** (only successfully fetched+inspected pages; search snippets excluded).

## OpenVJ current state (local evidence, not web)

- Built-in: MF HW H.264 MFT, VBR 12 Mbps default (0/empty), CPU-readback writer fallback (fps ladder 120→60→30, HEVC if level exceeded). NVIDIA MFT fails `ActivateObject` (`E_UNEXPECTED`) on owner's machine → ffmpeg/NVENC on NVIDIA. `docs/settings-and-recording.md:25,67`
- ffmpeg presets (`ShellViewModel.cs:770-793`, mapping `FfmpegCommandBuilder.cs:87-133`):
  - **Fast 1080p60**: mp4, `h264_nvenc`, "crf"→`-rc constqp -qp 20`, `-preset p5`, 1920×1080@60, AAC 192. Builder adds `-profile:v high`, `-movflags +faststart` (mp4/mov only).
  - **High quality 4K60**: mkv, `hevc_nvenc`, constqp 16, p4, 3840×2160@60, AAC 192.
  - **Lossless-ish**: mkv, `libx264`, `-crf 12`, preset `slow`, `yuv444p`, FLAC.
  - **Lossless-ish NVENC**: mkv, `h264_nvenc`, constqp 12, p5, `yuv444p`, FLAC.
- Builder sets **no** NVENC `-tune`, `-g`, `-bf`, `-rc-lookahead`, `-multipass`, `-spatial-aq` → all preset/driver defaults. Input is always rawvideo `nv12` on stdin. Local claim: NVENC `-cq` saturates ("cq 5 and cq 12 produce byte-identical soft encodes"); `p7` "на 1080p60 может не успевать" in local docs (contradicted partly below). Local measured: 4K60 HEVC ffmpeg on RTX 3060 Ti holds 59–60 fps after throttle fix.

## Sources (S1–S23, distinct opened URLs)

| # | Source | Type |
|---|---|---|
| S1 | https://developer.nvidia.com/blog/improving-video-quality-and-performance-with-av1-and-nvidia-ada-lovelace-architecture/ | NVIDIA vendor bench |
| S2 | https://ffmpeg.org/ffmpeg-codecs.html | primary docs (NVENC §9.29, QSV §9.32, libx264) |
| S3 | https://chipsandcheese.com/p/gpu-hardware-video-encoders-how-good-are-they | independent VMAF bench 2022 |
| S4 | https://www.forasoft.com/learn/video-quality/articles-vqm/encoder-comparison-x264-x265-svt-av1 | 2026 BD-rate house bench, numbers |
| S5 | https://github.com/HandBrake/HandBrake/issues/2231 | HandBrake maintainers + users, CQ vs constQP |
| S6 | https://arxiv.org/html/2511.18687v1 | arXiv 2025, NVENC SFE, RTX 4070 Ti S, fps/VMAF/latency tables |
| S7 | https://learn.microsoft.com/en-us/windows/win32/api/mftransform/nf-mftransform-imftransform-setinputtype | MS MFT semantics |
| S8 | https://obsproject.com/forum/threads/true-constant-quality-mode-for-h264_nvenc-and-hevc_nvenc.158363/ | OBS forum CQ vs CQP test |
| S9 | https://developer.nvidia.com/blog/turing-h264-video-encoding-speed-and-quality/ | NVIDIA vendor bench 2019 (PSNR) |
| S10 | https://developer.nvidia.com/blog/nvidia-video-codec-sdk-13-1-zero-copy-transcode-av1-b-frames-and-frame-accurate-seek/ | NVIDIA SDK 13.1 (2026) |
| S11 | https://github.com/GPUOpen-LibrariesAndSDKs/AMF | AMD AMF SDK repo/history |
| S12 | https://www.ffmpeg.org/ffmpeg-formats.html | primary docs, mov muxer/faststart |
| S13 | https://obsproject.com/forum/threads/nvenc-preset-to-match-quality-pre-v29-x.167853/ | OBS forum, NVIDIA fps sheet scaling |
| S14 | https://developer.nvidia.com/blog/introducing-video-codec-sdk-10-presets/ | NVIDIA preset design p1–p7 × tune |
| S15 | https://encoding.info/the-video-buffering-verifier.html | VBV model + x264 demo numbers 2026 |
| S16 | https://www.wink.co/documentation/WINK-Engineering-Musing-H264-Live-Optimization-2026 | measured live H.264: lookahead/GOP/B-frames BD-rate |
| S17 | https://aws.amazon.com/blogs/media/how-to-compete-with-broadcast-latency-using-current-adaptive-bitrate-technologies-part-2/ | AWS latency: B-frames, GOP, buffer=size delay |
| S18 | https://slhck.info/video/2017/03/01/rate-control.html | rate-control theory CQP/CRF/ABR/VBV |
| S19 | https://obsproject.com/forum/threads/can-the-fastest-computer-in-the-world-do-this-in-obs.168568/ | RTX 4090 4K60 p6/p7 overload report |
| S20 | https://developer.nvidia.com/blog/nvidia-video-codec-sdk-13-0-powered-by-nvidia-blackwell/ | NVIDIA SDK 13.0 Blackwell |
| S21 | https://github.com/intel/libvpl (requested intel/oneVPL, redirects here) | Intel VPL runtimes/generations |
| S22 | https://github.com/GPUOpen-LibrariesAndSDKs/AMF/wiki/GPU-and-APU-HW-Features-and-Support | AMD VCN codec matrix |
| S23 | https://developer.nvidia.com/blog/nvidia-ffmpeg-transcoding-guide/ | NVIDIA ffmpeg HW path (PCIe copies) |

Attempted but **not counted**: NVIDIA docs.nvidia.com prog-guide (fetch fail), NVIDIA Ada benchmark PDF (fetch fail), trac.ffmpeg.org/wiki/Encode/H.264 (Anubis bot wall), intel.com developer article guess (generic redirect), 2× learn.microsoft.com guesses (fetch fail).

## Claims with quotes

### NVENC presets p1–p7, tune, rate control (primary semantics)

- S2: "`p1` Fastest, lowest quality … `p7` Slowest, best quality"; "Use 'p1' through 'p7' with tune and multipass instead of the deprecated aliases"; default preset `p4`, default tune `hq`. Tune values: `hq|ll|ull|lossless|uhq` (uhq HEVC SDK≥12.2, AV1 SDK≥13.0, not H.264).
- S2: "`cq` Set the target quality for constant quality mode in VBR rate control… range 0 to 51 for H.264 and HEVC, or 0 to 63 for AV1"; `qp` range −1..51 (AV1 −1..255). Generic `b/maxrate/bufsize` = average/max bitrate/VBV buffer; "the NVENC default for b is '2M'".
- S2: `g`/`bf` default −1 "leave the values of the preset unchanged"; `rc-lookahead` default 0 (override); `spatial-aq`/`temporal-aq` default 0. Dynamic bitrate change (non-constqp) "reset the encoder and force an IDR".
- S14: presets+tune orthogonal (28 combos); preset "determines the set of tools used… GOP structure, B frames, look-ahead encoding". SDK10 goal: predictable near-linear quality/perf scaling vs scattered legacy presets.
- S10: SDK 13.1 AV1 hierarchical B-frames "increases NVENC's maximum number of B-frames from 7 to 31… does not add any performance penalty, but video memory consumption goes higher"; UHQ temporal filtering "yielding average coding gains of 4–5% on natural content".
- S20: Blackwell UHQ HEVC 5 B-frames, AV1 7 B-frames, fixed GOP; 8→10-bit encode ≈3% compression gain "without any significant impact on encoder performance"; new 4:2:2 encode (NV16/P210).

### constQP vs CQ vs VBR/CBR — the OpenVJ mapping question

- S5 (issue opener): "'constqp' unnecessarily wastes disk space… equivalent to CRF is 'rc=vbr' with 'cq', 'qmin' and 'qmax' set". Maintainer sr55 counter: "VBR behaves oddly in that it is severely bitrate restricted… (Seems to top out around ~2100kbits)" — i.e. ffmpeg default `b=2M` caps CQ unless `-b:v 0`.
- S5 (daygeckoart): "cq=## only has an effect above about 25. From 1 to 25 there seems to be no difference"; settled `qmin=20 qmax=25`; later: "Equivalent average bitrate to CQ=20 QMIN=20 QMAX=25 is CONSTQP QP=24 or 25" and "CONSTQP… does seem better quality".
- S5 (fmnijk 2023): NVIDIA's VBR suggestion tested bad; "`-c:v hevc_nvenc -rc constqp -qp 34 -b:v 0K` has much better result. Almost same size but obvious higher quality."
- S8 (whitepuzzle): "at the same file size, CQ mode actually has worse quality than CQP, at least at lower bitrates" (hevc_nvenc). DayGeckoArt: "settled on rc=constqp… big changes in bitrate depending on the details in the scene, which is exactly what you want".
- S18 (theory, x264-centric): CQP "waste space, or you have no control of the actual bitrate… suggested not use this mode"; CRF "Good for: Archival". **Transfer caveat:** NVENC CQ≠x264 CRF (no mbtree/lookahead equivalence; plus `b=2M` cap trap) — S18's anti-CQP argument only partially transfers.
- S3: NVENC "tends to overshoot the bitrate target" in CBR (worse on complex clip); x264/VCN overshoot only at low end, undershoot at 10 Mbps.

### libx264 CRF vs NVENC QP, HW vs SW efficiency

- S4 (BD-rate vs x264 medium anchor, 1080p, VMAF): NVENC H.264 p7 **+5%** @600 fps; NVENC HEVC p7 −30% @500; NVENC AV1 p7 −40% @480; AMF AV1 −33% @450; QSV AV1 −38% @400; x264 medium 0% @95, veryslow −10% @12, veryfast +18% @240; SVT-AV1 p2 −58% @1.2. "software wins efficiency by 6 to 18 BD-rate points and hardware wins speed by 8× to 400×".
- S9 (NVIDIA Turing, vendor): x264 run with "`-tune psnr`… `-threads 4`", preset medium; claim "same or slightly better… ~1 dB better at same bitrate" low-latency. Counter S5 (bradleysepos): "they tune for PSNR but then do not disable this tuning… x264 with a CRF value that produces the same average bit rate would be visually superior"; "NVENC's slowest presets cannot approach what x264's slower presets do".
- S3 (independent, VMAF): streaming CBR 1080p — Turing NVENC matches/beats x264 `faster` on simple clip, x264 slight lead on complex ESO clip; recording QP 4K — HW beats x264 `ultrafast` (only preset >60 fps on 1 CCX); transcoding slowest — "software encoding provides a clear quality advantage above 10 mbps"; all converge >30 Mbps ("differences become indistinguishable").
- S1 (NVIDIA Ada AV1): "~1.5-2 dB higher PSNR… AV1 achieves 42 dB PSNR at 7 Mbps compared to 11 Mbps for H.264"; "40% bit rate savings for AV1 over H.264 at 1080p60"; AV1 18 Mbps ≈ x264 medium 30 Mbps, "throughput of the AV1 encoder is 500 fps, almost 9x faster than the x264 encoder".

### Preset speed / realtime ceilings (conflicting numbers — see counter-evidence)

- S6 (RTX 4070 Ti SUPER, black-frame throughput, CBR GOP120): 4K HEVC HQ p7 45.2 fps (no SFE) → 88.8 (SFE); p4 129→245; AV1 p7 69.9→135.3. "enabling SFE can allow for the use of slower presets… offsetting the minor RD penalty". SFE RD penalty avg −0.04 dB / −0.05 VMAF (HEVC 4K), worst UHQ-2pass p1 AV1 −0.24 dB/−0.68 VMAF.
- S13/S19 (NVIDIA app-note sheet via OBS): Ada 1080p p7 HQ = **178 fps**, LL = 282 fps; scale by pixels → 4K60 needs 240 fps-equiv ⇒ p7 HQ ≈44.5 fps-equiv (fail), LL ≈70.5 (borderline). S19: RTX 4090, "gpu records on the P5 setting with 35% usage… If I put the preset on P6 or P7 the OBS encoder maxes out and I get stuttering" at 4K60; "The P5 handles 4K60 well".
- S13 (koala): "if you intend to record 1920x1080 @60 fps, you can safely use p7"; for CQP "these 'quality' settings simply activate some optimization that squeeze slightly better compression out… Only file size is different" — disputed S19 (AaronD): "They are relevant. They don't affect the visible quality, but they do affect the file size and data rate."

### B-frames, GOP, lookahead latency

- S17: "more B Frames… encoding latency increased by a few frames for each B Frame"; zero B-frames needs higher bitrate for same quality; closed GOP 1 s (→2 s segments); buffer 2×bitrate = 2 s decoder delay, 0.5× = 0.5 s "more severe" quality impact.
- S16 (measured, x264): delay = max(B-frames, rc-lookahead)+1 frame; defaults veryfast 29–32 f, medium 59–62, veryslow 84–87. "B-frames alone are not [the win]… 2 B-frames, no lookahead" = **+11%** BD-rate (worse) on Street A; lookahead 10 (+550 ms @20 fps) = −45%. GOP lever: 1 s→2 s→4 s→10 s progressively −52%/−59%/−71% vs 1 s zerolatency baseline, but "busiest second grew from 1.25× average at 1 s to ~2× at 4–10 s".
- S6: e2e latency 5 frames HEVC vs 7–8 AV1 (OBS→SRS→WebRTC @60p); "AV1 codec adds 2-3 frames of latency" vs HEVC; LL and ULL tunings produced identical outputs (authors flag as unexplained).

### VBV

- S15: rule "bits in T seconds ≤ rate × T + size". Demo CRF26 (avg 638 kbit/s, peak 901): cap 600 kbit/s + 1 s buffer → 196/300 frames QP-raised, busy QP 28.4→29.9, avg 566, busiest second still 807 kbit; 0.5 s buffer → 734; 3 s → 901 (=unconstrained). "A larger buffer permits longer bursts and can add delay."
- S16: zerolatency+1 s GOP+1 s buffer → post-IDR quality sawtooth (VMAF high-50s→80s); lookahead flattens. Capped-CRF without lookahead "worse than useless… slammed into the VBV ceiling on every keyframe".
- OpenVJ builder NVENC CBR: `-maxrate =bitrate -bufsize =2×bitrate` (=2 s buffer, S17-consistent generous); AMF CBR sets no bufsize; QSV bitrate sets no maxrate/bufsize. Inconsistent.

### AMF / QSV parity; AV1 readiness

- S4: HW AV1 spread is small: NVENC −40% < QSV −38% < AMF −33% (BD-rate vs x264 medium), speeds 480/400/450 fps @1080p.
- S3 (2022 gen): AMD VCN "can't even match Nvidia's last generation NVENC" (text says Turing; context RDNA2 vs Turing) at streaming bitrates; "VCN thus ends up being good enough" at 4K recording bitrates where all converge.
- S11: AMF 1.4.36 "Added B-frame support… for AV1 encoder. New high quality presets for HEVC and AVC"; 1.4.35 split-frame + multi-instance; 1.4.33 native DX12 encode + PreAnalysis.
- S22: AV1 encode only VCN 4.0+ (RX 7900/7700-class, 8/10-bit 8K); VCN 3.x = no AV1 encode. All codecs 4:2:0.
- S21: Intel VPL runtime = Iris Xe+ (TGL/DG1+); older = MediaSDK; DG2 Arc / MTL+ = VPL. Implication: UHD 620 min-spec = MediaSDK path, no AV1 encode.
- S2 QSV: `global_quality` → CQP (with qscale) / ICQ / LA_ICQ, range 1–51 (1 best); preset names veryfast…veryslow; `forced_idr` exists.
- S1/S20/S10: AV1 HW encode = Ada+ NVENC (Blackwell adds UHQ/lookahead), RDNA3+ AMF, Arc/MTL QSV. Decode support still the gate for sharing (S4: x264 survives "on decode support, not efficiency").

### MF built-in path

- S7: output type must be set before input (`MF_E_TRANSFORM_TYPE_NOT_SET`); DXVA absence → `MF_E_UNSUPPORTED_D3D_TYPE`. Vendor MFT fragility class consistent with local NVIDIA `ActivateObject E_UNEXPECTED` (local fact, no public NVENC-MFT numbers found).

### faststart / moov

- S12: "`faststart`: Run a second pass moving the index (moov atom) to the beginning of the file" — i.e. rewrite at finalize; interrupted takes have no moov (locally acknowledged). MKV presets avoid this entirely.

## Quantitative table (cross-source, anchors differ — do not mix blindly)

| Encoder/config | Efficiency vs anchor | Speed 1080p | Speed 4K60-relevant | Source |
|---|---|---|---|---|
| NVENC H.264 p7 HQ | +5% bitrate vs x264-med (BD-rate) | 600 fps (S4 house) / 178 fps Ada sheet (S13) | — | S4 vs S13 conflict |
| NVENC HEVC p7 HQ | −30% | 500 fps | 45 fps no-SFE / 89 SFE (black frames) | S4, S6 |
| NVENC AV1 p7 HQ | −40% | 480 fps | 70 / 135 SFE | S4, S6 |
| QSV AV1 (TU1) | −38% | 400 fps | n/a | S4 |
| AMF AV1 (quality) | −33% | 450 fps | n/a | S4 |
| x264 medium / veryslow | 0% / −10% | 95 / 12 fps | veryslow ≪60 | S4 |
| x264 default delay | — | veryfast 29–32 f, medium 59–62 f, veryslow 84–87 f buffered | — | S16 |
| NVENC AV1 vs NVENC H.264 | 42 dB PSNR @7 vs 11 Mbps (−40%) | ~500 fps | — | S1 (vendor, PSNR) |
| Turing NVENC vs x264-med CBR | ≥ x264 faster (simple), ≤ x264 (complex) | >100 fps all HW | 4K QP: HW > x264 ultrafast | S3 |
| Lookahead 10 x264 (static cam) | −43…45% BD-rate, CPU 1.1× | +550 ms @20fps | handheld floor −21% | S16 |
| VBV cap 600k/1 s on 638 k avg | avg→566 k, 196/300 f QP↑ | — | — | S15 |

## Counter-evidence / conflicts

1. **NVIDIA "NVENC ≥ x264" (S9) is PSNR-tuned**: x264 `-tune psnr`, 4 threads. S5 maintainers + S4 BD-rate (+5% for NVENC H.264 p7 vs x264 medium) contradict vendor claim for non-realtime. Trust S4/S3 ordering: SW slow ≫ HW for efficiency; HW ≫ SW for realtime.
2. **Speed numbers don't transfer**: S4 p7 600 fps vs S13 Ada sheet 178 fps HQ vs S6 black-frame P1 285 fps @4K HEVC. Different gen/tune/content (black frames!). OpenVJ must bench on RTX 3060 Ti + real VJ content; web numbers only rank presets.
3. **CQ>constQP theory (S5 opener, S18) vs empirical saturation (S5 later, S8, local byte-identical cq5/cq12)**: NVENC CQ without `-b:v 0`+qmin/qmax is capped by default 2 Mbps (S2/S5). OpenVJ's constQP choice is defensible *for file recording*, but S18 warning stands: constQP bitrate explodes on noise/grain (VJ shaders!) — no cap exists.
4. **"Preset irrelevant in CQP" (S13) overstated**: preset selects B-frames/lookahead/GOP tools (S14); at fixed QP it changes RD efficiency/file size (S19 AaronD), just not nominal quality target.
5. **WINK lookahead wins are static-camera best case** (S16 self-note: handheld floor −21%, savings scale with static fraction). VJ content is handheld-like; don't budget −45%.
6. **S6 LL=ULL identical outputs** and black-frame throughput: treat S6 fps as upper bounds, latency table as suspicious for tune effect.

## OpenVJ preset implications (keep / change / drop)

| OpenVJ preset | Verdict | Why |
|---|---|---|
| **Fast 1080p60** (NVENC H.264 p5 QP20 mp4) | **KEEP** (minor change) | p5 is the safe realtime point: 1080p60 p7 is OK on Ada (S13) but p5 protects older GPUs (owner 3060 Ti) and S19 shows p6/p7 overload at 4K — margin philosophy correct. QP20 in documented practical 18–22. Change: set `-tune hq` explicitly (don't rely on ffmpeg default) + optional `-g 120` 2 s GOP for seek/drop-IDR consistency (cost ~few % bits, S16). Keep mp4+faststart for sharing. |
| **High quality 4K60** (NVENC HEVC p4 QP16 mkv) | **KEEP + CHANGE container option** | p4 (not p7) correctly avoids S6/S13/S19 4K60 p7 ceiling (45 fps-equiv HQ); local 3060 Ti measured 59–60. QP16 sensible. Change: offer mp4+hvc1 (builder already tags hvc1) as sharing variant — MKV+HEVC fails QuickTime; keep MKV for long-take crash-safety (no moov rewrite). Long-term add AV1 variant (Ada+ only, −40% vs H.264 S1/S4) but warn decode/macOS compat. |
| **Lossless-ish** (libx264 slow CRF12 yuv444 mkv) | **CHANGE (rename + realtime warning)** | Not lossless (CRF12 lossy) and `slow` is not live-safe (S16 delays, S4 veryslow 12 fps; slow similar order) and yuv444 is fake: source is NV12 4:2:0 stdin, so 444 only CPU-upsamples chroma (S2 builder `-pix_fmt`). Rename "Archive x264 slow (offline)", drop yuv444p→yuv420p, or make true-lossless CRF0 ultrafast offline preset. Keep only as offline/render preset. |
| **Lossless-ish NVENC** (NVENC p5 QP12 yuv444 mkv) | **CHANGE (rename, drop 444)** | QP12 ≠ lossless (ffmpeg has `-tune lossless`/qp0, S2). Same fake-444 problem + likely CPU scale filter negating NV12 path. Rename "Near-lossless NVENC QP12", yuv420p, keep p5. If true lossless wanted: separate preset `-tune lossless -qp 0` with huge-file warning. |
| **Built-in MF** (fallback) | **KEEP as zero-install fallback** | No public quality data; S7 explains vendor-MFT fragility class. On NVIDIA owners it already fails → suggest ffmpeg. VBR 12 Mbps/1080p60 is sane (S3: >10 Mbps convergence zone). |

Cross-preset changes (evidence-based):
- **Don't switch NVENC presets to CQ**: would need `-rc vbr -b:v 0 -cq N -qmin=qmax=N` and still empirically ≤ constQP at same size (S5/S8). Keep constQP, but label UI "QP" not "CRF" for NVENC, and warn unbounded bitrate on grain/noise content.
- **Preset-name mapping per family is broken risk**: built-in preset `p5` passed to AMF `-quality p5` / QSV `-preset p5` is invalid (AMF quality ≠ p-names; QSV = veryfast…veryslow, S2). Map or reset preset when codec family changes; probe currently only tests default encode.
- **GOP policy**: recording file → preset default GOP fine; LAN/drop-to-IDR outputs → fixed 1–2 s closed GOP, force IDR on join/drop (S2 QSV `forced_idr`, NVENC dynamic-bitrate IDR S2), bf=0/ll tune only if interactive latency matters (S17). Recording ≠ streaming: B-frames cost file-reorder delay, not glass-to-glass.
- **VBV**: file/constQP → none needed. CBR streaming → bufsize ≥1×, prefer 2× bitrate (OpenVJ NVENC already 2×; fix AMF/QSV branches to match). Small bufsize + short GOP = post-IDR QP slam (S15/S16).
- **AV1**: add as optional, not default. HW-ready Ada+/RDNA3+/Arc (S1/S22/S21), −33…40% (S4), but decode/QuickTime compat incomplete and AV1 adds +2–3 frames latency (S6). Note ffmpeg AV1 qp range 0–255 vs OpenVJ clamp 51 (S2) — fine (conservative) but CQ scale differs (0–63).

## Gaps

- No OpenVJ-side VMAF/QP sweep on VJ shader content (particles/grain = constQP worst case); no 3060 Ti p4/p5@4K60 or p5@1080p60 fps with real content in literature.
- NVENC tune/GOP/B-frame defaults per preset+driver not documented in opened sources (S2/S14 only say preset *determines* them); OpenVJ sets none → behaviour may drift across ffmpeg/driver versions.
- AMF/QSV preset mapping + QSV `global_quality` feel on UHD 620/Amd iGPU untested; MF MFT vs NVENC at same bitrate: no public bench.
- yuv444 NVENC H.264 support by GPU gen and the CPU-scale cost of `-pix_fmt yuv444p` from NV12 stdin not quantified in sources.
- S4 is a single-machine house bench (their content/machine unnamed in fetched text); treat BD-rate points as ±several points, rankings robust, absolute fps not portable.
