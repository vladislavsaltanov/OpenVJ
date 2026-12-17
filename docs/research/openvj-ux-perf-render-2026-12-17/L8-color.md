# L8 — Color pipeline for live recording (OpenVJ research, 2026-12-17)

Scope: BT.709 vs BT.2020 primaries/matrix/range mismatches, NV12/`yuv420p` chroma
subsampling quality, 10-bit/P010/HEVC Main10, HDR PQ/HLG → SDR tone mapping,
QuickTime/Safari/YouTube player compatibility (`avc1` vs `hvc1`, `yuv444p`
unsupported), Windows Advanced Color / flip-model HDR swapchain.

OpenVJ baseline assumed (verified in code during this lane): ffmpeg H.264
`profile=high` default; D3D11 VideoProcessor converts full-range BGRA →
limited-range BT.709 NV12 (`src/OpenVJ.Platform.Win/Encode/D3D11Nv12SurfacePool.cs:99-114`);
ffmpeg tags `-color_primaries bt709 -color_trc bt709 -colorspace bt709 -color_range tv`
(`FfmpegCommandBuilder.cs:147`); HEVC MP4/MOV gets `-tag:v hvc1` + `+faststart` on both
live and mux-copy paths (`FfmpegCommandBuilder.cs:181-186, 235-238`); GPU adapter picker
and Windows D3D12 rendering exist. UI pixel-format choices are `yuv420p` / `yuv444p` /
`p010le` (`ShellViewModel.cs:766`).

**Distinct sources opened: 22** (see §1). Two further fetches were attempted and excluded
from the count: `trac.ffmpeg.org` (Anubis bot wall) and Apple's HDR-metadata PDF
(fetch failure) — see Gaps.

---

## 1. Sources (distinct, opened)

| ID | Source | URL |
|----|--------|-----|
| S01 | FFmpeg filters docs (`zscale`, `tonemap`, `colorspace`, `scale`) | https://ffmpeg.org/ffmpeg-filters.html |
| S02 | FFmpeg main docs (color options, rawvideo input) | https://ffmpeg.org/ffmpeg.html |
| S03 | Microsoft — Use DirectX with Advanced Color (HDR/WCG, flip model, FP16 scRGB, SDR white level) | https://learn.microsoft.com/en-us/windows/win32/direct3darticles/high-dynamic-range |
| S04 | Microsoft — `DXGI_SWAP_EFFECT` | https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ne-dxgi-dxgi_swap_effect |
| S05 | Microsoft — `DXGI_COLOR_SPACE_TYPE` enum | https://learn.microsoft.com/en-us/windows/win32/api/dxgicommon/ne-dxgicommon-dxgi_color_space_type |
| S06 | Microsoft — `DXGI_HDR_METADATA_HDR10` (ST.2086-style fields) | https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_5/ns-dxgi1_5-dxgi_hdr_metadata_hdr10 |
| S07 | Microsoft — Video Processor MFT (formats, color attributes, tone mapping) | https://learn.microsoft.com/en-us/windows/win32/medfound/video-processor-mft |
| S08 | Microsoft — `MFCreateVirtualCamera` | https://learn.microsoft.com/en-us/windows/win32/api/mfvirtualcamera/nf-mfvirtualcamera-mfcreatevirtualcamera |
| S09 | Microsoft — `DXVA2_VideoChromaSubSampling` (siting flags) | https://learn.microsoft.com/en-us/windows/win32/api/dxva2api/ne-dxva2api-dxva2_videochromasubsampling |
| S10 | ITU-T H.273 V4 (07/2024) — code points for primaries/trc/matrix/chroma loc | https://www.itu.int/epublications/publication/itu-t-h-273-v4-2024-07-coding-independent-code-points-for-video-signal-type-identification |
| S11 | ITU-R BT.2020-2 recommendation page | https://www.itu.int/rec/r-rec-bt.2020/en |
| S12 | ITU-R BT.709-6 recommendation page | https://www.itu.int/rec/R-REC-BT.709-6-201506-I/en |
| S13 | Apple — HLS Authoring Specification for Apple devices | https://developer.apple.com/documentation/http-live-streaming/hls-authoring-specification-for-apple-devices |
| S14 | YouTube Help — Upload HDR videos | https://support.google.com/youtube/answer/7126552 |
| S15 | YouTube Help — Recommended upload encoding settings | https://support.google.com/youtube/answer/1722171 |
| S16 | MDN — Web video codec guide | https://developer.mozilla.org/en-US/docs/Web/Media/Guides/Formats/Video_codecs |
| S17 | ASWF ORI — Chroma Siting (measured player behaviour) | https://academysoftwarefoundation.github.io/EncodingGuidelines/ChromaSiting.html |
| S18 | ASWF ORI — H.264 Encoding (bitdepth/browser tests, Dec 2026) | https://academysoftwarefoundation.github.io/EncodingGuidelines/Encodeh264.html |
| S19 | ASWF ORI — HEVC/H.265 Encoding (`hvc1` test, encoder formats) | https://academysoftwarefoundation.github.io/EncodingGuidelines/EncodeHevc.html |
| S20 | NVIDIA — Using FFmpeg with NVIDIA GPU Hardware Acceleration | https://docs.nvidia.com/video-technologies/video-codec-sdk/13.1/ffmpeg-with-nvidia-gpu |
| S21 | Chrome for Developers — From Media Foundation to D3D12 video encoding (Dec 2026) | https://developer.chrome.com/blog/d3d12-video-encoding |
| S22 | Intel — Enable Billions of Colors with 10-Bit HEVC (Main10/P010, BT.2020) | https://www.intel.com/content/www/us/en/developer/articles/technical/enable-10bpp.html |

Secondary corroboration (search excerpts, not counted above): FFmpeg trac wiki
`colorspace` and `Encode/H.264` ("Encoding for dumb players"), Apple *High Dynamic
Range Metadata for Apple Devices* PDF.

---

## 2. Findings

### F1. Primaries, matrix, transfer and range are four independent axes — a tag is not a conversion

H.273 assigns separate code points per axis [S10]: primaries `1` = BT.709
(R 0.640/0.330, G 0.300/0.600, B 0.150/0.060, D65), `9` = BT.2020
(R 0.708/0.292, G 0.170/0.797, B 0.131/0.046, D65); matrix `1` = BT.709
(KR 0.2126, KB 0.0722), `9` = BT.2020 non-constant-luminance (KR 0.2627, KB 0.0593);
transfer `1` = BT.709, `16` = PQ (ST 2084), `18` = HLG (BT.2100). BT.709-6 defines
the OETF and `Y′ = 0.2126R′ + 0.7152G′ + 0.0722B′` [S12]; BT.2020-2 defines the wider
primaries triangle and 10/12-bit coding, explicitly *not* a transfer function — the
same BT.2020 primaries can pair with PQ, HLG or a gamma curve [S11]. Changing only
the metadata tag therefore reinterprets the same code values against different
primaries/matrix; a correct conversion must linearise, gamut-map, and re-encode
with the target transfer [S01][S17]. Microsoft's enum encodes the same orthogonality:
e.g. `YCBCR_STUDIO_G22_LEFT_P709` (8, "commonly used for H.264 and HEVC"),
`YCBCR_STUDIO_G22_LEFT_P2020` (10), `YCBCR_STUDIO_G2084_LEFT_P2020` (13),
`_TOPLEFT_P2020` variants (15/16) [S05].

### F2. Limited vs full range: the two classic symptoms, and why midtones hide them

8-bit limited (TV/studio) range: luma black 16, white 235 (220 codes); chroma
16–240. Full (PC/JPEG) range: 0–255. In 10-bit limited is 64–940 [S05] (range table:
FULL 0–1023, STUDIO 64–940). If limited pixels are read as full, black renders at
16/255 ≈ 6.3 % grey and white at 235/255 ≈ 92 % — the "washed out / foggy" look;
if full pixels are read as limited, values below 16 and above 235 crush/clip —
harsh contrast, lost shadow/highlight detail. Mid-grey barely moves (≈128 either
way), so the defect is routinely missed on a small preview and spotted later [S03, S05;
range arithmetic corroborated by multiple secondary sources]. OpenVJ's chain is
internally consistent *today*: the VideoProcessor is told full-range BGRA in /
limited BT.709 out, and ffmpeg tags `tv` [code refs above] — but correctness rests
entirely on that one VideoProcessor configuration; nothing on the rawvideo input
side (`-pixel_format nv12` only, `FfmpegCommandBuilder.cs:34`) re-declares the range.

### F3. Chroma siting is a separate half-pixel trap (NV12 conversion)

For 4:2:0, chroma position matters as much as subsampling: `left`
(co-sited horizontally, centred vertically — H.264/HEVC SDR default),
`topleft` (co-sited both ways — BT.2020/HDR10 per H.265 Annex E), `center`
(JPEG/MPEG-1) [S17][S09]. libswscale (`scale` filter, and FFmpeg's implicit insert)
centres chroma — half a pixel off on every tested version — while `zscale` defaults
to `left` for SDR and needs `chromal=topleft` for HDR10 [S17]. Most players ignore
the siting tag and assume `left`, so pixels must physically sit where players
assume; a label that disagrees with pixels is worse than no label [S17]. macOS
specifically misreads H.264 `topleft` as `center` (HEVC `topleft` is read correctly),
so never signal `topleft` on H.264 [S17]. Microsoft's siting flags mirror this:
MPEG2 = horizontally co-sited, not vertically; `Cosited` = both [S09]. OpenVJ's
D3D11 VideoProcessor Blt into NV12 leaves siting implicit/driver-chosen and
undocumented in code — unverified (see Gaps).

### F4. NV12 / `yuv420p` is the delivery lingua franca; 4:4:4 quality is real but unplayable

4:2:0 stores colour at half resolution in both axes — fine for camera footage,
blur on coloured text and fine lines (screen content is exactly a VJ use case)
[S21]. The trap is the fix: encoding RGB/screenshot sources without an explicit
`-pix_fmt yuv420p` makes FFmpeg/libx264 choose `yuv444p` → **High 4:4:4 Predictive**,
which VLC/Chrome may software-decode but QuickTime, Safari/WebKit and most hardware
decoders refuse (silent black box / `MEDIA_ERR_SRC_NOT_SUPPORTED`) [S18; FFmpeg
`Encode/H.264` "dumb players" excerpt]. ASWF's Dec 2026 browser tests: Firefox on
Windows played *only* 8-bit 4:2:0 H.264 (10-bit, 4:2:2, 4:4:4 all failed); Chrome/
Edge/Safari played more, with per-machine variance [S18]. `-pix_fmt yuv420p` is the
only universally safe H.264 delivery format [S16][S18].

### F5. 10-bit means P010 + Main10 (or High10 for H.264) — and the pipe must actually carry 10 bits

HEVC **Main 10** = 8–10-bit, 4:2:0 [S16][S22]; NVENC needs `p010` input for 10-bit
HEVC (`yuv444p`/`p210` for 4:4:4/4:2:2 10-bit) [S20]. P010 is 10-bit 4:2:0 carried in
16-bit words — with a nasty variant: classic P010 is LSB-aligned, FFmpeg's is
MSB-aligned [S22]. Chrome's D3D12 encoder signals BT.2020 + PQ/HLG per frame and
writes HDR10 SEI for HEVC Main10 [S21]. Apple requires, for HDR HEVC: sample entry
`hvc1`, Main10 profile, `hvcC` present, `colr` atom present with primaries 9 /
transfer 16 (PQ) or 18 (HLG) / matrix 9, and `mdcv`+`clli` in `hvcC` or SEI
(Apple HDR-metadata PDF, search-verified). H.264 10-bit (`yuv420p10le` → High 10)
is the worst of both worlds: a distinct profile most hardware decoders and Firefox/
Windows reject [S16][S18]. ⇒ A `p010le` output flag fed from an 8-bit NV12 pipe
adds no precision; it only changes the profile label and breaks players.

### F6. HDR → SDR is a conversion, not a retag (PQ and HLG differ)

Simply re-encoding PQ/HLG pixels as BT.709 (or just `-pix_fmt yuv420p`) leaves PQ
values tagged SDR: flat, grey, lifted blacks [S01]. The correct chain [S01]:
linearise (`zscale=t=linear:npl=100` for PQ; HLG needs explicit input transfer,
no `npl` concept — it is scene-relative), float RGB, gamut-map primaries
2020→709, tone-map in linear light (`tonemap=hable|mobius|bt2390`, `desat`
controls highlight fade-to-white), then BT.709 transfer/matrix/limited range,
end with `format=yuv420p`, and delete mastering-display/content-light sidedata.
Skip the primaries step and saturated colours go dull (grey is unchanged — the
defect hides); skip the `format=` terminator and FFmpeg lands on `yuv444p10le`
High 4:4:4 neighbours — unplayable [S01][S17]. PQ encodes most of its range in
shadows, so shadow noise survives compression visibly [S14]. Windows' own stack
recommends adapting to the display's MaxCLL/gamut with a tone mapper
(Reinhard/ACES/BT.2390 EETF) rather than clipping [S03].

### F7. Windows Advanced Color: flip-model swapchains or silent SDR clipping

To display HDR swapchain formats/colour spaces a **flip model is required**;
otherwise content is composed and clipped in SDR (sRGB 0–1) [S04]. D3D12 only
supports flip effects, so OpenVJ's D3D12 render host is structurally safe here —
but the display side is not automatic: Microsoft's two sanctioned setups are
(1) FP16 `R16G16B16A16_FLOAT` + scRGB (`RGB_FULL_G10_NONE_P709`, the default for
float swapchains; 1.0 = 80 nits scene-referred on HDR, display-referred on SDR
Advanced-Color displays), or (2) `R10G10B10A2_UNORM` + `SetColorSpace1(RGB_FULL_G2084_NONE_P2020)`
(HDR10) only for HDR displays, D3D11/12, no alpha blending [S03]. Apps must query
current capability (`DXGI_OUTPUT_DESC1.ColorSpace` via `IDXGIOutput6`, or
`AdvancedColorInfo`), react to changes (`IsCurrent()` false per frame, `WM_SIZE`,
re-enumerate outputs by window intersection — never `GetContainingOutput`, which
goes stale) [S03]. If an app composites SDR UI into its own HDR surface it must
scale SDR content by `SdrWhiteLevelInNits / 80` in linear light, else UI renders
dim on HDR monitors (typical SDR white ≈ 200 nits; nominal 80) [S03]. HDR10
static metadata for presentation is `DXGI_HDR_METADATA_HDR10` (primaries ×50000,
mastering/min luminance, MaxCLL/MaxFALL) via `SetHDRMetaData` [S06]. Minimums:
Win10 1709 (HDR) / Win11 22H2 (SDR AC), WDDM 2.7+, Pascal/RX400/Ice-Lake-class
GPUs [S03]. The Video Processor MFT exposes the full colour attribute set
(primaries, transfer, matrix, chroma siting, nominal range, mastering luminance)
and P010/P016 formats — the tools exist for a correct MF-side conversion [S07].

### F8. Apple playback: `avc1`/`hvc1` sample entries, profile ceilings, SDR fallback mandatory

Apple's HLS authoring spec (the binding compat statement for iOS/macOS players):
use parameter sets in sample descriptions — `'avc1'`, `'hvc1'`, `'dvh1'`, **not**
`'avc3'`/`'hev1'`/`'dvhe'` (rule 1.10); H.264 ≤ High@5.2, max-compat ≤ High@4.1;
HEVC ≤ Main10@5.1 High Tier, max-compat ≤ Main10@4.0 Main Tier; HDR HEVC must be
HDR10/HLG/Dolby Vision with static SEI in `hvcC`, not in samples; streams should
use a single colour space; **SDR streams MUST be provided** for backward compat
(rules 1.3–1.12, 1.21, 1.24) [S13]. Nuance ASWF measured (Dec 2026): Safari played
both `hev1` and `hvc1`, but **QuickTime Player would not open `hev1` MP4/MOV**
(8/10-bit); without `-tag:v hvc1` FFmpeg writes `hev1` [S19]. So QuickTime/Finder —
not Safari — is the binding constraint, and OpenVJ's fix (with its slightly
overbroad "QuickTime/Safari/Finder reject" comment) targets the right failure.

### F9. YouTube: untagged ⇒ BT.709 assumed; full range is converted; HDR is all-or-nothing

SDR uploads: BT.709 for transfer, primaries *and* matrix (all H.273 value 1);
unspecified TRC/matrix/primaries are assumed BT.709; mixed 601/709 is normalised
via the matrix; anything else is pixel-mapped to BT.709; **full range is converted
to limited**; BT.2020 without a supported HDR transfer is converted to 8-bit
BT.709; RGB matrix uploads are discouraged (sRGB TRC → BT.709 TRC) [S15]. Container
guidance: MP4, no edit lists, `moov` first (faststart), H.264 High, CABAC, closed
GOP = half frame rate, 4:2:0 [S15]. HDR uploads require 10/12-bit, Rec.2020
primaries, Rec.2020-NCL matrix, PQ or HLG EOTF, and (for PQ) ST.2086 mastering
metadata + MaxCLL/MaxFALL — missing metadata ⇒ YouTube substitutes the Sony
BVM-X300 values; P3 content tagged as Rec.2020 comes out oversaturated [S14].
OpenVJ's current SDR tags/output already match YouTube's SDR expectation exactly,
including `+faststart`.

### F10. HEVC is *not* "plays everywhere" — H.264 `avc1` remains the universal fallback

MDN: Chrome HEVC needs hardware (Win8+/macOS 11+/Android 5+); Edge (Chromium)
needs the Microsoft Store HEVC extension on Windows 10 1709+ (software decode on
Windows may require a paid extension in Firefox 134+); Safari supports HEVC from
High Sierra [S16]. ASWF's hardware tests found Chrome/Edge playing HEVC without
the extension on a modern NVIDIA GPU, Edge only 4:2:0 8/10-bit, Firefox/Windows
partial on an older GPU, Chrome/Linux none — i.e. support follows the OS/GPU
decoder, not the browser brand [S19]. Apple says the same thing normatively:
always include some H.264 content so older players have something playable [S13].

---

## 3. Failure-mode table (symptom → cause → fix)

| Symptom | Cause | Fix |
|---|---|---|
| Washed-out, grey blacks, dull whites | Limited-range (16–235) pixels tagged/shown as full range (`pc`/`yuvj420p`), or range expanded twice | Verify `signalstats` YMIN/YMAX (16/235) vs tag; set `color_range tv` (retag only if pixels truly limited) or re-encode `in_range=pc:out_range=tv` with BT.709 matrix — never fix by brightening |
| Crushed blacks, blown whites, harsh contrast | Full-range (0–255) pixels read as limited; shadows <16 and highlights >235 clipped | Tag `pc`, or convert to limited on encode; clipped detail is unrecoverable — fix at encode, not grade |
| Hue/saturation shifted, greys correct | Matrix mismatch (BT.601↔709, or 709↔2020): luma weights 0.299/0.587/0.114 vs 0.2126/0.7152/0.0722 vs 0.2627/0.6780/0.0593 | Check primaries+matrix consistency (both `1` or both `9`); re-encode with matrix conversion (`zscale`/`scale out_color_matrix`), retagging alone does not move pixels |
| Oversaturated colours after upload | P3 (or 2020) content tagged Rec.2020, or 2020 pixels displayed as 709 without gamut mapping [S14] | Master/tag in one system: convert primaries with gamut mapping, or tag what the pixels actually are |
| HDR file looks flat grey on SDR player | PQ/HLG values merely retagged BT.709 — no linearise/tonemap/gamut step [S01] | Full chain: `zscale=t=linear:npl=100` (PQ) → float → `p=bt709` → `tonemap` → `t=bt709:m=bt709:r=tv` → `format=yuv420p`; strip mastering/CLL sidedata |
| SDR UI/content too dim on HDR monitor | Scene-referred HDR: SDR white sits at 80 nits while the OS SDR white level is ~200 nits [S03] | Scale SDR content by `SdrWhiteLevelInNits/80` in linear light when compositing into one surface, or let DWM compose separate surfaces |
| Colour fringes shifted half a pixel vs detail (text edges) | Chroma siting `center` (libswscale/JPEG) written where players assume `left`; or `topleft` on H.264 misread by macOS [S17] | Convert with `zscale` (default `left` SDR; `chromal=topleft` HDR10 HEVC only); set siting on the conversion, not just the label |
| Coloured text/lines blurry, luma sharp | Inherent 4:2:0 chroma subsampling (NV12/`yuv420p`) [S21] | No encoder setting restores chroma resolution in a 420 file; keep a 444 intermediate for sharpness-critical work, deliver 420 |
| Plays in VLC/Chrome, black/refused in QuickTime/Safari | `yuv444p` (High 4:4:4 Predictive) or `yuv420p10le` (High 10) sniffed from RGB/10-bit source; or auto level above device support | `ffprobe` pix_fmt/profile; force `-pix_fmt yuv420p -profile:v high` and cap `-level:v` for the target (Apple max-compat High@4.1) [S13][S18] |
| HEVC plays in Safari/VLC, won't open in QuickTime/Finder thumbnails | `hev1` (or `avc3`) sample entry — parameter sets in-band instead of sample description | `-tag:v hvc1` (done in OpenVJ); verify `codec_tag_string` with ffprobe [S13][S19] |
| HDR badge absent / HDR plays as grey SDR | 8-bit Main instead of Main10, missing `colr` (9/16/9 or 18), or SEI in samples instead of `hvcC`; missing `mdcv`/`clli` [S13, Apple HDR PDF] | HEVC Main10 + `hvc1` + `colr` + SEI/metadata in `hvcC`; PQ needs ST.2086 + MaxCLL/MaxFALL or players substitute defaults [S14] |
| Banding on skies/gradients/fades | 8-bit limited range has only 220 luma codes; PQ shadow noise amplified; no dither on quantise | Carry 10-bit where players allow; dither on 8-bit output; denoise before PQ encode [S14][S22] |
| Correct recording, wrong only on the HDR/second monitor | Non-flip swapchain clipped to SDR by DWM [S04]; or stale DXGI output after window moves displays [S03] | Flip model (mandatory in D3D12); re-enumerate outputs when `IsCurrent()` goes false / on `WM_SIZE` |

---

## 4. OpenVJ implications

**Already correct (verified in code, keep):**
- VideoProcessor full-range BGRA → limited BT.709 NV12 matches the ffmpeg
  `-color_* bt709/tv` tags — the F1/F2 axes agree end-to-end for the SDR default path.
- `profile high` default for H.264 encoders (`FfmpegCommandBuilder.cs:139-143`),
  `hvc1` + `+faststart` for HEVC MP4/MOV on both live and mux-copy paths — F8/F9 satisfied.
- Docs already warn that mkv/AV1/VP9/`yuv444p`/`p010le`/Main10 won't open natively in
  QuickTime (`docs/settings-and-recording.md:34`).

**Trap 1 — UI pixel formats outrun the pipe and the tags.**
`PixelFormat` offers `yuv444p` and `p010le`, but (a) the rawvideo pipe is always
8-bit NV12, (b) colour tags are hardcoded BT.709/`tv`/trc `bt709` regardless of the
chosen format. Consequences: `yuv444p` ⇒ High 4:4:4 Predictive (F4 — refuses in
QuickTime/Safari/Firefox-Windows); `p010le` on H.264 ⇒ High 10, no extra precision,
broad hardware refusal (F5); `p010le` on HEVC ⇒ Main10-shaped file still tagged
SDR BT.709 (not HDR, not useful). Minimum guardrail: constrain the choice per codec
(H.264 delivery = `yuv420p` only; HEVC = `yuv420p`, or `p010le` only with matching
`main10` profile + consistent tags), or warn inline. Note `ExtraArgs` is appended
*after* the builder's `-profile:v`/`-pix_fmt`/colour tags, so power users can
silently override any of this — acceptable, but it means UI guardrails are advisory.

**Trap 2 — no level cap.**
Profile is pinned but `-level:v` is never set. FFmpeg/NVENC auto-selects level from
resolution/bitrate/fps; a high-bitrate 1080p60 or 4K take can land above Apple's
max-compat High@4.1 (and above older iOS hardware), producing a file YouTube and
VLC accept but iPhones refuse (F4/F8). Cap level by resolution/fps table or expose it.

**Trap 3 — the pipeline is SDR-only and doesn't say so.**
Render output is treated as full-range sRGB BGRA; the VideoProcessor converts only
matrix+range (its struct has no primaries/transfer/tonemap fields in current use);
tags are always SDR. There is no PQ/HLG input path, no tone mapping, and no
generation of mastering-display/MaxCLL metadata — so (i) YouTube HDR is impossible
today (needs F5+F6+F9 all together), and (ii) if a user enables Windows HDR /
Advanced Color, preview correctness depends on the D3D12 flip-model host and Skia
composition behaving (F7) — unverified for the Avalonia/Skia host (see Gaps). The
cheap, honest move is to declare recording as SDR BT.709 in UI/docs; any HDR lane
is a separate feature (10-bit P010 pipe — mind the LSB/MSB variant [S22] — Main10,
2020/PQ-or-HLG tags, `mdcv`/`clli`, and SDR fallback variant per Apple rule 1.24).

**Smaller items:**
- Declare colour on the rawvideo *input* side too (`-color_range tv` etc.), so the
  truth doesn't rest solely on the VideoProcessor config surviving future edits (F2).
- If conversion ever moves from the VideoProcessor to an FFmpeg filter, use `zscale`,
  not `scale` — siting + range correctness (F3). Verify current VP-blitted NV12 siting
  with ASWF's player chart before assuming `left`.
- Add a QA probe to the encode tests: ffprobe `pix_fmt,profile,level,codec_tag_string,
  color_*` + `signalstats` YMIN/YMAX — the existing tests already assert tags/profile/`hvc1`.
- 8-bit limited range = 220 luma codes: slow shader fades/gradients will band on
  record even when everything is "correct" (F-table). Worth a docs line; dither is a
  VideoProcessor/driver behaviour question (Gap).

---

## 5. Gaps / unverified

- `trac.ffmpeg.org` was unreachable (Anubis bot wall) for both the `colorspace` wiki
  and `Encode/H.264`; their content is cited from search excerpts and cross-checked
  against ffmpeg.org docs [S01][S02] and ASWF [S17–S19], not fetched directly.
- Apple's *High Dynamic Range Metadata for Apple Devices* PDF failed to fetch;
  its constraints (hvc1, Main10, `colr` 9/16/9, `mdcv`/`clli` placement) are cited
  from the search excerpt of that PDF plus the fetched HLS spec [S13].
- No playback test was performed in this lane (QuickTime/Safari/YouTube upload):
  player claims rest on Apple's spec [S13], YouTube's docs [S14][S15], and ASWF's
  Dec 2026 measured browser/player matrix [S17–S19].
- D3D11 VideoProcessor chroma siting and dither behaviour for the NV12 Blt are
  driver-dependent and not documented in the fetched Microsoft pages [S07][S09];
  needs a capture test chart to confirm `left`.
- Avalonia/Skia swapchain colour-space behaviour on Advanced Color (HDR/WCG)
  displays is unverified — [S03] covers DXGI/D2D directly, not the Skia GRContext host.
- HLG 4:2:0 siting: specifications disagree and ASWF has no HLG player measurements
  [S17]; irrelevant today (SDR-only pipeline) but blocks any casual HLG addition.
- P010 LSB-vs-MSB variants [S22] are moot for the current 8-bit NV12 pipe; they become
  load-bearing only if a 10-bit lane is added.
