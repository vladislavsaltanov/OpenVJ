# L15 — Output / Streaming Integrations: OBS Capture, Virtual Camera, Spout/NDI/SRT, Multi-Monitor Present

Lane: L15 Deep Research for OpenVJ (2026-12-17)
Context (from parent, not re-measured here): second-monitor clean output window exists;
virtual camera NOT implemented (`src/OpenVJ.VCam.Win/` is a csproj-only NativeAOT COM-proxy
stub, `docs/project-audit-2026-11-29.md:202`); cross-adapter present costs **+1–2.5 ms**
measured locally; OBS is the main downstream consumer.

Method: websearch + webfetch, **22 distinct opened sources** (numbered below, all URLs in
this file are from that set). Primary sources preferred: Microsoft Learn (mfvirtualcamera,
Frame Server, DXGI, WGC, DPI), OBS KB/GitHub, NDI docs, Spout/Syphon project pages.

---

## 1. Sources (22 opened)

| # | Source | What it proves here |
|---|--------|---------------------|
| 1 | [MFCreateVirtualCamera — Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/api/mfvirtualcamera/nf-mfvirtualcamera-mfcreatevirtualcamera) | Win11 Build 22000 min; `MFVirtualCameraLifetime_Session/System`; `AllUsers` needs admin; friendly name gets "Windows Virtual Camera" appended; webcam privacy `E_ACCESSDENIED`; UWP must not call on UI thread (consent deadlock) |
| 2 | [Frame Server Custom Media Source — Microsoft Learn](https://learn.microsoft.com/en-us/windows-hardware/drivers/stream/frame-server-custom-media-source) | Two legit paths (stub driver + COM DLL vs `MFCreateVirtualCamera`); source runs in **Session 0 as Local Service** in FrameServer `svchost`; `IMFMediaSource/Stream/Ex`, `IKsControl`, `IMFGetService` mandatory; samples via `MFCreateMemoryBuffer/2D/DXGISurfaceBuffer`, QPC timestamps; sensor-group instantiation must not do heavy work |
| 3 | [microsoft/Windows-Camera — Samples/VirtualCamera/README.md](https://github.com/microsoft/Windows-Camera/blob/master/Samples/VirtualCamera/README.md) | Reference architecture = 5 parts (MediaSource, Installer, MSI, WinRT manager+systray RPC, tests); MSI registers `HKLM\software\classes\CLSID\…\InProcServer32`; build 22621 `MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES`; only 1 vcam may wrap a given physical camera; wrapping a vcam in a vcam unsupported |
| 4 | [smourier/VCamSample](https://github.com/smourier/VCamSample) | Minimal real-world MF vcam: COM source must be registered **HKLM only, as admin** (`regsvr32`), never HKCU — loaded by multiple processes/services; `AccessDenied` on `IMFVirtualCamera::Start` if FrameServer (Local Service) / FrameServerMonitor (Local System) cannot read the DLL path (user-profile dirs fail; Mark-of-the-Web blocks); provides RGB32+NV12, GPU path if D3D manager supplied else CPU/WIC; open bug: preview OK but not rendered to Teams remote party |
| 5 | [Game Capture Source — OBS KB](https://obsproject.com/kb/game-capture-source) | "Most efficient way… should always be tried first" **for games**; default path is shared-texture capture, SLI/Crossfire memory capture is explicitly "less efficient… only if no other options"; Windows-only |
| 6 | [Window Capture Sources — OBS KB](https://obsproject.com/kb/window-capture-sources) | Captures one window even when occluded (advantage over Display Capture); Windows methods table: BitBlt "less efficient", Windows 10 (WGC) method exposes Client Area; Multi-Adapter Compatibility only for Win7 BitBlt |
| 7 | [Power of Projectors — OBS KB](https://obsproject.com/kb/power-of-projectors) | Clean-feed model: Program/Preview/Source/Scene/Multiview projectors, fullscreen or windowed, per-projector always-on-top + hide-cursor, save-on-exit; projector-as-Aux (in-venue ≠ broadcast); multi-display via merged displays, 2nd OBS instance via virtualcam/NDI, or `--multi` |
| 8 | [obs-studio PR #3087 "Add Windows Virtual Camera" (jp9000, 2020)](https://github.com/obsproject/obs-studio/pull/3087) | Built-in OBS vcam history: based on CatxFish plugin, reimplemented on `libdshowcapture` (not MS CBaseFilter, ~30 files); shared-memory queue cut **10–20 → 3 frames** ("delay is merely one frame at all times"); NV12 frames (was YUYV), cheap NV12→I420 for WebRTC browsers; scaling avoided, nearest-neighbour fallback; **DirectShow** filter (`regsvr32` 32+64-bit), not MF |
| 9 | [CatxFish/obs-virtual-cam issue #1 "Ideal OBS Settings for minimal latency?"](https://github.com/CatxFish/obs-virtual-cam/issues/1) | Predecessor plugin (the design PR #3087 [8] was loosely based on; repo archived 2021 when OBS built it in). Latency split = shared-memory flush + vcam buffering + receiver buffering; owner: "shortest latency of cross-program is **20–30 ms**"; vcam flow independent ofOBS RTMP/NVENC encode |
| 10 | [obsproject/obs-studio issue #9865 "Virtual Camera adds visible latency"](https://github.com/obsproject/obs-studio/issues/9865) | Report of **~300 ms** OBS vcam delay at 1080p on beefy Win11 workstations, reporter contrasts NDI Webcam with "no visible latency"; maintainer could not reproduce in Discord/Meet/Zoom; reporter later failed to reproduce and closed it — receiver/app-dependent, not a fixed number |
| 11 | [Off-World-Live/obs-spout2-plugin](https://github.com/Off-World-Live/obs-spout2-plugin) | OBS Spout reality check: plugin needs OBS default **D3D11 renderer** (OpenGL: only Tools output works); sender on **different GPU** → black preview + log `gs_texture_open_shared (D3D11): Failed to open shared 2D texture (80070057)`, fix = put both apps on same GPU in Windows Graphics settings; old SpoutCam route capped at 1920×1080 |
| 12 | [Dataton WATCHOUT — Spout Capture](https://docs.dataton.com/guide/watchout/devices/spout-capture.html) | Spout = same node **and same GPU**, no system-memory copy, no network, no compression, **sub-frame latency**, up to 32-bit float RGBA (NDI is lossy, 8-bit); cross-GPU logs "Invalid texture parameters (possible cross-GPU usage)"; sender competes for same GPU — heavy sender drops frames node-wide |
| 13 | [Syphon — Introducing Syphon](http://syphon.info/) | macOS equivalent: IOSurface GPU sharing, vendor claims "Zero latency. Zero copy.", arbitrary resolution/fps, alpha, OpenGL/Metal interop — same architectural slot as Spout, different OS |
| 14 | [NDI Technical Requirements — NDI Docs](https://docs.ndi.video/all/developing-with-ndi/ndi-certified/certification-guidelines/technical-requirements) | Certification latency ceilings: **High Bandwidth (SpeedHQ, I-frame only) < 100 ms**; **HX3 ≤ 100 ms glass-to-glass**, keyframe < 80 ms, GOP 20, low-latency CBR; **HX2 ≤ 150 ms** glass-to-glass |
| 15 | [NDI Performance and Implementation — NDI Docs](https://docs.ndi.video/all/developing-with-ndi/sdk/performance-and-implementation) | NDI is CPU/memory-bandwidth bound (AVX2/NEON, multi-core encode/decode); BGRA/BGRX send incurs penalty (bandwidth + YCbCr conversion) — if frames are on GPU, convert on GPU *before* download; UYVY/UYVA avoids conversion; **asynchronous frame submission "almost always yields significant performance benefits"**; NDI 5 reliable-UDP, USO/GSO offloads |
| 16 | [NDI for Video — ndi.video](https://ndi.video/tech/ndi-for-video) | Vendor bandwidth table (1080p60 / 2160p60): SpeedHQ ~165 / ~312 Mbps; HX2 H.264 ~16 / ~30 Mbps (≤150 ms); HX3 H.264 ~62 / ~110 Mbps, H.265 ~50 / ~84 Mbps (<100 ms); "sub-frame glass-to-glass" marketing claim for SpeedHQ vs the <100 ms certification ceiling in [14] |
| 17 | [For best performance, use DXGI flip model — Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/for-best-performance--use-dxgi-flip-model) | Blit model dead: use `FLIP_SEQUENTIAL/FLIP_DISCARD`; windowed flip ≈ exclusive fullscreen; **DirectFlip / Independent Flip / MPO** conditions (buffers match screen, nothing covering window); `FRAME_LATENCY_WAITABLE_OBJECT` → "down to 1 frame of latency" in Independent Flip; pre-Apr-2018 blit tearing on hybrid GPUs fixed at extra cost; use PresentMon + `CheckHardwareCompositionSupport` |
| 18 | [Desktop Duplication API — Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api) | `IDXGIOutputDuplication::AcquireNextFrame` returns composited desktop as DXGI surface (`B8G8R8A8_UNORM` always) + dirty/move rects; per-output, rotation handled per monitor; this is OBS Display Capture's class of mechanism (whole monitor, incl. whatever covers it) |
| 19 | [Screen capture (Windows.Graphics.Capture) — Microsoft Learn](https://learn.microsoft.com/windows/apps/develop/media-authoring-processing/screen-capture) | WGC: system picker consent, yellow border drawn by OS around captured item, `Direct3D11CaptureFramePool` on caller's D3D device, `SystemRelativeTime` = QPC; don't hold surface references past frame check-in |
| 20 | [High DPI Desktop Application Development — Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/hidpi/high-dpi-desktop-application-development-on-windows) | PMv2 required for mixed-DPI: `WM_DPICHANGED` (use the *suggested rect* or resize loops/mouse jump), never bitmap-stretched; System-DPI apps go blurry on secondary display; test move-between-displays, dock/undock, primary-display change + sign-out |
| 21 | [e-dream-ai/client issue #752 — mixed-refresh multi-monitor](https://github.com/e-dream-ai/client/issues/752) | PresentMon evidence (60 Hz + 29.97 Hz, Intel UHD): per-monitor vblank pacing cut undisplayed frames **45% → 3%** on the 30 Hz screen, but 60 Hz screen still lost ~15% (frames held 16.7/33/50 ms); with **two displays active every present is `Composed: Flip`** (never `Hardware: Independent Flip`) on either screen — same app gets Independent Flip with one display; cause not proven, suspect driver/system limit; proposed fix = one render thread per monitor, own vblank wait each |
| 22 | [SRT MiniServer — Delay measurement](http://srtminiserver.com/delay-measurement) | SRT measured glass-to-glass incl. encode/decode: LAN ~650 ms to NDI out / ~900 ms to SDI out, Internet direct ~850 ms, proxy ~600 ms, bonding ~1.5 s; author's optimized estimate 300–500 ms; explicit warning: SRT only controls transport leg, encode/decode often dominate — "ultra-low SRT ≠ ultra-low glass-to-glass" |

---

## 2. Latency numbers (only from opened sources)

| Path | Number | Basis / caveat |
|------|--------|----------------|
| Spout (same PC, same GPU) | **Sub-frame; effectively max 1 frame** (each app still renders on its own schedule) | [12] "sub-frame latency"; [11] texture handle opened on receiver's device, no encode. No vendor ms bench in opened sources |
| Syphon (macOS) | Vendor claim "zero latency, zero copy" | [13] claim only, no ms |
| OBS built-in vcam (DirectShow) | Design: 1-frame delay (3-frame queue) [8]; best cross-program **20–30 ms** [9]; field report **~300 ms, unreproduced** [10] | Receiver buffering decides; number is app-dependent, not vcam-intrinsic |
| MF vcam (Win11 `MFCreateVirtualCamera`) | No latency figure in MS docs or sample [1][3][4] | FrameServer + consumer-app buffers dominate; must bench locally (see §6) |
| NDI High Bandwidth | Cert ceiling **< 100 ms**; ~165 Mbps @1080p60, ~312 @2160p60 [14][16] | SpeedHQ intra-frame; CPU encode/decode cost [15] |
| NDI HX3 / HX2 | **≤ 100 ms / ≤ 150 ms** glass-to-glass cert; HX3 ~50–62 Mbps @1080p60 [14][16] | Inter-frame H.264/H.265, keyframe < 80 ms |
| SRT | Transport buffer is configurable; measured **glass-to-glass 600–900 ms** typical tests, 300–500 ms claimed optimized [22] | Includes camera encode + decode/display; not comparable to local paths |
| OBS Game Capture | "Most efficient", shared-texture default; memory-capture fallback slower [5] | OBS publishes no ms/% table in opened KB |
| OBS Window Capture | Automatic (WGC on Win10+) default; BitBlt "less efficient" [6] | WGC frames arrive on DWM schedule [19]; no ms published |
| DXGI flip present | Independent Flip + waitable object → **1 frame** latency floor [17] | Composed Flip adds DWM queue; mixed-refresh can force composed mode [21] |
| OpenVJ cross-adapter present | **+1–2.5 ms** (parent context) | Local measurement; same order as one composed-present penalty |

Reading: local zero-copy paths (Spout) are 1–2 orders of magnitude below network paths
(NDI cert ≤100 ms) and receiver-buffered paths (vcam 20–300 ms, SRT 300–900 ms measured).
For OBS-as-sink, the choice is not "which is fastest in theory" but "which path OBS can
ingest without a capture hack" — see §3–§4.

---

## 3. OBS as downstream: Game Capture vs Window Capture vs projector

- **Game Capture** [5] hooks DX/GL and shares the game's texture before composition —
  best for games, needs injection into the target process, Windows-only, anti-cheat hook
  caveats. OpenVJ is not a game: an Avalonia/D3D12 host window is a *window*, and Game
  Capture's "capture specific window" mode is documented as not suitable for non-game
  window capture [5]. Do not design the OBS workflow around Game Capture.
- **Window Capture** [6] on Windows 10+ defaults to Automatic → WGC method [19]:
  captures the window even when occluded, no injection, frames delivered as D3D11
  textures on OBS's device at DWM composition rate, OS draws a yellow border and
  requires picker consent in the WinRT form (OBS uses the interop form; either way the
  user sees capture chrome). BitBlt fallback is the slow path and the only one needing
  Multi-Adapter Compatibility. This is the zero-integration OBS path for OpenVJ's clean
  window, and it works cross-GPU (WGC employee-side capture does not require same
  adapter the way Desktop Duplication [18] does — device must be on the output's
  adapter there) — important given OpenVJ's +1–2.5 ms cross-adapter present.
- **Display Capture** [18] = Desktop Duplication of the whole output: captures
  everything on that monitor including OBS itself → feedback-loop risk if the clean
  window shares a monitor with OBS UI. Only safe on a dedicated output monitor.
- **Projector model** [7] is OBS's own clean/preview separation: Program projector =
  live clean feed, Preview projector = next scene, Source/Scene projector = aux feed
  (in-venue ≠ broadcast), always-on-top + hide-cursor + save-on-exit. OpenVJ's second
  monitor should mirror exactly this: **Program-equivalent surface only** (final
  composite), never the editor/preview canvas; separate presentation clock per output
  (§5); hide cursor over clean output; remember projector placement across restarts.

OBS workflow recommendation (document this in OpenVJ help):
1. Spout sender (when shipped, §6) → OBS `Spout2 Capture` source — primary, sub-frame.
2. Fallback today: OBS Window Capture (Automatic/WGC) on the clean-output window.
3. NDI source — only when OBS is on another machine/GPU (Spout impossible cross-GPU [11][12]).
4. Display Capture — only if clean window owns a whole monitor.

## 4. Virtual camera: two different technologies, only one is new

**History (the "SOOBSVirtualCamera" lineage):** CatxFish's third-party DirectShow plugin
[9] → rewritten as OBS built-in vcam in PR #3087 [8] (libdshowcapture filter, 3-frame
shared-memory NV12 queue, `regsvr32`-installed, works Win7+). OBS still ships that
DirectShow design; there is no MF-based OBS vcam in the opened sources. Anyone citing
"OBS virtualcam" latency [8][9][10] is citing DirectShow numbers (20–30 ms floor,
receiver-dependent spikes to ~300 ms), not MF numbers.

**MF virtual camera (Win11-only)** [1][3][4] is a different beast:
- Registration: `MFCreateVirtualCamera(type=SoftwareCameraSource, lifetime, access,
  friendlyName, sourceId=CLSID, categories)` then `IMFVirtualCamera::Start` [1].
  `AllUsers` ⇒ admin; session vs system lifetime; webcam privacy gate can deny.
- The frame producer is a **COM `IMFMediaSource` loaded in-process by FrameServer
  (Local Service, Session 0) and FrameServerMonitor (Local System)** [2][4] — hence:
  HKLM-only registration as admin, world-readable install dir (user-profile build
  outputs ⇒ `AccessDenied` on Start), no desktop interaction, no CLR assumptions.
  OpenVJ's planned NativeAOT COM proxy (no CLR in `svchost`, ACL `RX` for
  `ALL APPLICATION PACKAGES` per spec §10) is exactly the right shape — but it is the
  *hard* part, not a detail: MS's own sample needs an MSI + installer app + WinRT
  manager + systray RPC process just to register/unregister/list cameras [3].
- Frames must be `IMFSample`s (memory/2D/DXGI-surface buffers), QPC timestamps,
  `MF_DEVICESTREAM_FRAMESERVER_SHARED` for multi-app sharing [2]. DXGI-surface path
  exists (`MFCreateDXGISurfaceBuffer` via `SetD3DManager`), so zero-copy from OpenVJ's
  D3D11-present texture is *possible*, but consumers (Teams/Zoom/browsers) often run
  D3D-less and force the CPU/RGB32→NV12 path [4] — budget a CPU conversion.
- Compat gotchas from the sample: preview-visible-but-remote-black bug in one consumer
  app [4]; only one vcam may wrap a physical camera; vcam-of-vcam unsupported [3];
  recommended to also expose YUY2/MJPG media types for legacy DirectShow apps [2].

**Compat verdict:** MF vcam is the *only* path that makes OpenVJ selectable as a camera
in Zoom/Teams/browsers on Win11. It does nothing for OBS that Window Capture/Spout don't
already do better and cheaper. It is Win11-only (Build 22000+ [1]) — Win10 users get
capture/effects/record only, per OpenVJ spec invariant 10.

## 5. Spout / Syphon / NDI / SRT for OpenVJ specifically

- **Spout sender is the cheapest high-value output:** publish OpenVJ's existing
  D3D11 shared texture by name; OBS receives via mature third-party plugin [11];
  Resolume/TouchDesigner/Unreal/VTube ecosystem speaks it [11][12]. Cost: sub-frame,
  ~zero CPU. **Hard constraint: same GPU** [11][12] — with OpenVJ's measured
  cross-adapter present (+1–2.5 ms) this is the central risk: if the user runs OBS on
  the iGPU and OpenVJ on the dGPU (or vice versa), Spout opens black with error
  `80070057` [11]. Mitigation is documentation ("set both apps → High performance, same
  GPU") + detect-and-warn, exactly as the OBS plugin does. Syphon [13] is the macOS
  twin for a future macOS port — same design slot, IOSurface instead of DXGI handle.
- **NDI sender** solves cross-machine **and** cross-GPU (frames leave via CPU/network)
  at the price of: SDK licensing/distribution weight, CPU encode (memory-bandwidth
  bound [15]), BGRA penalty — OpenVJ's Skia output is BGRA-ish, so GPU-convert before
  readback or let the SDK convert [15] — and a <100 ms certification ceiling [14]
  (real loopback latency will be tens of ms, still ~50–100× Spout). NDI is the right
  *second* output, not the first.
- **SRT** is a WAN contribution protocol: measured glass-to-glass 600–900 ms in
  independent tests, 300–500 ms optimistic [22]. Wrong tool for local OBS ingest;
  relevant only if OpenVJ later streams to a remote OBS/encoder over the internet.
  Skip for MVP outputs.

## 6. Multi-monitor / DPI / mixed-refresh presentation bugs (the clean window's real enemies)

1. **Pacing must be per-output.** PresentMon evidence [21]: pacing the DX11 loop on the
   window's own monitor vblank fixed a 29.97 Hz screen (undisplayed frames 45%→3%), but
   with two active displays **every present stayed `Composed: Flip`** — Independent Flip
   never engaged on either screen, and the 60 Hz screen still lost ~15% of frames
   (held 16.7/33/50 ms). One render thread pacing all monitors serially was the
   anti-pattern; fix = one presentation clock/thread per output, shared timeline read
   by all. OpenVJ's clean window must therefore pace from *its own* output's vblank /
   waitable swapchain [17], never from the primary monitor's.
2. **Independent Flip is fragile:** needs backbuffer == monitor size, window covering
   screen, nothing on top [17][21]. Enabling a second display can silently demote the
   clean window to Composed Flip (extra DWM queue + frame). Verification = PresentMon
   `PresentMode` column in CI/manual QA, not eyeballing smoothness [17][21].
3. **DPI:** PMv2 + handle `WM_DPICHANGED` with the suggested rect [20]. A System-DPI
   clean window moved 4K@150% → 1080p@100% gets bitmap-stretched (blurry) and its
   swapchain size ≠ monitor size, which also breaks DirectFlip [17]. Test matrix:
   move window between displays, change scale live, change primary + sign out [20].
4. **Hybrid-GPU tearing:** blit/sequential swap effects tear on hybrid laptops;
   flip model required [17]. OpenVJ already targets flip/D3D11on12 per spec §5.2 —
   keep `FLIP_DISCARD` + `FRAME_LATENCY_WAITABLE_OBJECT`, and query
   `CheckHardwareCompositionSupport` before assuming GPU scaling/cursor behaviour [17].
5. **Capture-side:** WGC capture rate follows the *captured window's monitor* DWM
   composition [19]; Desktop Duplication is per-output and needs the device on that
   output's adapter [18]. If OBS sits on a 60 Hz iGPU monitor while the clean window
   is on a 144 Hz dGPU monitor, expect capture at the slower composition clock and
   possible frame duplication — measure, don't assume.

## 7. OpenVJ vcam decision analysis

| Option | Latency to OBS | Latency to Zoom/Teams/browser | Compat | Impl cost / risk |
|--------|----------------|-------------------------------|--------|------------------|
| **A. Build MF vcam now** | Worse than Spout/WindowCap (FrameServer + app buffers; DirectShow cousin measured 20–300 ms [9][10], MF number unknown) | **Only option** that appears as camera | Win11-only [1]; HKLM admin install; Session-0 LocalService COM [2][4]; consumer-app quirks [3][4] | High: NativeAOT COM proxy in `svchost`, MSI registration, ACLs, media-type matrix (NV12/RGB32/YUY2), graceful Win10 absence. Support burden for life |
| **B. Defer vcam, ship Spout-first** | **Sub-frame** [12], OBS native via plugin [11] | None (OBS only; Zoom users told to bridge OBS→OBS-VirtualCam, which OBS already ships [8]) | Win10+Win11; same-GPU constraint [11][12]; BSD-2 Spout SDK | Low–medium: one D3D11 shared-texture sender + name registration; reuse existing shared texture from present path |
| **C. Spout-first, NDI second, vcam last** | Spout sub-frame locally; NDI <100 ms cert cross-machine [14] | vcam when telemetry proves Zoom-direct demand | Broadest | Sequenced cost; NDI adds SDK licensing + CPU encode path [15] |

### Recommendation: **C — Spout-first → clean-window hardening → NDI → MF vcam last**

1. **Ship a Spout2 sender now** (option B core). It directly serves the stated main
   consumer (OBS), is sub-frame [12], and reuses the D3D11 shared texture OpenVJ
   already maintains for D3D11on12. Add same-GPU detection: if the texture can't be
   opened by a probe receiver, show the exact remedy the OBS plugin uses
   (both apps → High performance, same GPU) [11]. Name the sender `OpenVJ Clean` /
   `OpenVJ Program` so OBS users find it like other senders [11].
2. **Harden the second-monitor clean window as the fallback/documented path** (§3, §6):
   Program-only surface, per-output vblank pacing, PMv2 DPI, flip+waitable swapchain,
   PresentMon-verified present mode, hide-cursor/always-on-top/save-placement per OBS
   projector conventions [7]. Document OBS ingest order: Spout → Window Capture
   (Automatic/WGC) → Display Capture (dedicated monitor only) [5][6][18][19].
3. **NDI sender second**, only for cross-machine/cross-GPU OBS. Use async submission,
   GPU-side conversion before readback, UYVY if available [15]; target cert-shaped
   budget (<100 ms HB) [14] and ~165 Mbps @1080p60 planning number [16]. Gate on SDK
   licence review (proprietary SDK already flagged in OpenVJ spec §5).
4. **Defer MF vcam** until three gates pass: (a) user telemetry shows direct-to-Zoom/
   Teams demand that OBS-bridging doesn't satisfy; (b) the NativeAOT COM proxy loads
   in FrameServer Session 0 from an HKLM install dir with correct ACLs on a clean
   Win11 VM [2][4] — build this spike against [4]'s sample pitfalls first;
   (c) a local glass-to-glass bench (camera-app + browser `ImageCapture`) beats the
   DirectShow-era 20–30 ms floor [9] or at least matches it without the ~300 ms
   receiver blowups seen in [10]. Until then keep `OpenVJ.VCam.Win` as the documented
   stub (architecture tests already whitelist it) and point Zoom users at
   OpenVJ → Spout/WindowCap → OBS → OBS Virtual Camera [8].
5. **SRT: not now.** WAN contribution only; measured ≥600 ms glass-to-glass [22] makes
   it a streaming-ingest feature, not a local output. Revisit only with a remote-OBS
   requirement.

Sequencing vs Spout/NDI in one line: **Spout now (OBS-local, sub-frame), NDI next
(cross-GPU/machine), MF vcam last (Win11 camera-app compat, highest install/support
cost, latency owned by the receiver).**

## 8. Gaps / unverified

- No primary ms benchmark exists in opened sources for OBS Game vs Window vs Display
  Capture — OBS KB gives only ordinal guidance [5][6]. Measure on OpenVJ's target
  hardware (WGC vs BitBlt vs Spout-into-OBS) before publishing numbers.
- No MF virtual-camera latency figure in MS docs/sample [1][3][4]; the 20–30 ms /
  ~300 ms numbers are DirectShow-era [9][10] and may not transfer.
- Spout ms latency is vendor-claimed sub-frame [12][13]; no independent bench opened.
  The 0.55 ms Flush/Wait anecdote in SpoutCam source was search-snippet only — excluded.
- NDI cert ceilings (<100/150 ms [14]) are maxima, not loopback measurements; local
  glass-to-glass on the dev machines is unmeasured.
- SRT default buffer (120 ms libsrt) appeared only in search snippets, not in an opened
  primary page — [22] is used for measured glass-to-glass instead.
- Mixed-refresh cause in [21] is explicitly "not proven" (Intel UHD driver suspected);
  verify on OpenVJ's dGPU + iGPU matrix with PresentMon before coding around it.
- Chromium mixed-refresh issue was search-surfaced but its page did not open
  (login wall) — excluded from the 22 and from claims; [21] covers the topic instead.
- `SOOBSVirtualCamera` as a literal name appears in no opened source; the documented
  lineage is CatxFish plugin → OBS PR #3087 built-in [8][9]. Treat the task's name as
  referring to that lineage.
- OpenVJ-side numbers (+1–2.5 ms cross-adapter present, second-monitor window state)
  are parent-provided context, not re-measured in this lane.
