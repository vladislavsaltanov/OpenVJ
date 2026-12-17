# L6 — Zero-copy capture-to-encode pipeline on Windows

Lane: L6 (capture). Date: 2026-12-17. Method: websearch, then webfetch of open pages.
**Counted opened URLs: 22 distinct** (target 18–22). Three fetches hit bot walls
(FFmpeg trac `Capture/Desktop`, FFmpeg trac `Hardware/AMF`, punktfunk commit) and returned
no readable content; they are **excluded** from the count and from citations — figures that
only appeared in search-result snippets are labelled "search-snippet only, not counted"
where mentioned at all.

Local code references (`[L]`) are to the OpenVJ tree at `E:\OtherProjects\OpenVJ`, inspected
directly: `src/OpenVJ.Platform.Win/Capture/D3D11On12Bridge.cs`,
`Capture/MfCameraSource.cs`, `Decode/MfVideoFileSource.cs`,
`Encode/D3D11Nv12SurfacePool.cs`, `Encode/FfmpegVideoEncoder.cs`,
`Encode/H264HardwareEncoder.cs`.

---

## Sources (22 opened)

1. [S1] Direct3D 11 on 12 — https://learn.microsoft.com/en-us/windows/win32/direct3d12/direct3d-11-on-12
2. [S2] ID3D11On12Device::AcquireWrappedResources — https://learn.microsoft.com/en-us/windows/win32/api/d3d11on12/nf-d3d11on12-id3d11on12device-acquirewrappedresources
3. [S3] ID3D11On12Device::ReleaseWrappedResources — https://learn.microsoft.com/en-us/windows/win32/api/d3d11on12/nf-d3d11on12-id3d11on12device-releasewrappedresources
4. [S4] IDXGIKeyedMutex::AcquireSync — https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgikeyedmutex-acquiresync
5. [S5] IDXGIResource1::CreateSharedHandle — https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgiresource1-createsharedhandle
6. [S6] ID3D11VideoContext::VideoProcessorBlt — https://learn.microsoft.com/en-us/windows/win32/api/d3d11/nf-d3d11-id3d11videocontext-videoprocessorblt
7. [S7] ID3D11VideoDevice::CreateVideoProcessorEnumerator — https://learn.microsoft.com/en-us/windows/win32/api/d3d11/nf-d3d11-id3d11videodevice-createvideoprocessorenumerator
8. [S8] ID3D11Multithread — https://learn.microsoft.com/en-us/windows/win32/api/d3d11_4/nn-d3d11_4-id3d11multithread
9. [S9] IMFSourceReader::ReadSample — https://learn.microsoft.com/en-us/windows/win32/api/mfreadwrite/nf-mfreadwrite-imfsourcereader-readsample
10. [S10] Using the Source Reader in Asynchronous Mode — https://learn.microsoft.com/en-us/windows/win32/medfound/using-the-source-reader-in-asynchronous-mode
11. [S11] Supporting Direct3D 11 Video Decoding in Media Foundation — https://learn.microsoft.com/en-us/windows/win32/medfound/supporting-direct3d-11-video-decoding-in-media-foundation
12. [S12] Direct3D-Aware MFTs — https://learn.microsoft.com/en-us/windows/win32/medfound/direct3d-aware-mfts
13. [S13] MFCreateDXGISurfaceBuffer — https://learn.microsoft.com/en-us/windows/win32/api/mfapi/nf-mfapi-mfcreatedxgisurfacebuffer
14. [S14] IMF2DBuffer — https://learn.microsoft.com/en-us/windows/win32/api/mfobjects/nn-mfobjects-imf2dbuffer
15. [S15] Uncompressed Video Buffers — https://learn.microsoft.com/en-us/windows/win32/medfound/uncompressed-video-buffers
16. [S16] Basic MFT Processing Model — https://learn.microsoft.com/en-us/windows/win32/medfound/basic-mft-processing-model
17. [S17] Processing Data in the Encoder — https://learn.microsoft.com/en-us/windows/win32/medfound/processing-data-in-the-encoder
18. [S18] NVIDIA forum: DirectX Synchronized Shared Surfaces & CUDA graphs deadlock — https://forums.developer.nvidia.com/t/directx-synchronized-shared-surfaces-cuda-graphs/141740
19. [S19] NVIDIA forum: VideoProcessorBlt P010→RGB colour offset, NV12 exact (RTX 4090) — https://forums.developer.nvidia.com/t/d3d11-videoprocessorblt-p010-rgb-colour-offset-r-b-about-2-levels-nv12-exact-rtx-4090-621-35/390035
20. [S20] Xpra issue #4828: MediaFoundation hardware decoder prototype + measurements — https://github.com/Xpra-org/xpra/issues/4828
21. [S21] PyAV issue #2433: missing D3D11 hw-frame path, AMF measurements — https://github.com/PyAV-Org/PyAV/issues/2433
22. [S22] AMD AMF wiki: FFmpeg and AMF HW Acceleration — https://github.com/GPUOpen-LibrariesAndSDKs/AMF/wiki/FFmpeg-and-AMF-HW-Acceleration

17 of 22 are Microsoft Learn (primary). [S18][S19] are driver-vendor forum reports; [S20][S21]
are measured prototypes in other open-source projects; [S22] is AMD's own FFmpeg guide.

---

## Findings

### 1. D3D11on12 shared surfaces are hazard-tracked, not free

- A D3D12 resource becomes usable from D3D11 only via `CreateWrappedResource`; it starts in
  the "acquired" state and Acquire/Release manipulate that state [S1].
- `AcquireWrappedResources` marks resources "acquired" in hazard tracking; keyed-mutex
  resources **cannot** be passed to it — use `IDXGIKeyedMutex::AcquireSync` instead [S2].
- `ReleaseWrappedResources` must be called **prior to Flush**; it inserts the barrier to the
  creation-time "out" state. Resources are "not acquired" until Acquire is called again [S3].
- Ordering rule: the D3D11 immediate context must be flushed before more D3D12 work is
  submitted to the same queue, and **the queue given to D3D11On12 must be drainable at all
  times — any waits on it must eventually be satisfied even if the D3D11 render thread blocks
  indefinitely** [S1]. This is the platform-level deadlock contract behind any 11on12 bridge.
- Cost honesty from Microsoft: "not optimized for performance… moderate CPU overhead compared
  to a standard D3D11 driver, minimal GPU overhead, and significant memory overhead… not
  recommended for complicated 3D scenes… recommended for simple scenes, or 2D rendering" [S1].
- Teardown: release all views, then Flush for deferred destruction, then release the wrapped
  resource; D3D12 still requires waiting for GPU completion before full release [S1].

OpenVJ [L]: `D3D11On12Bridge` wraps D3D12 textures into D3D11 (`BeginD3D11`/`EndD3D11`
acquire/release + Flush + fence signal) and enables multithread protection on the 11 context —
consistent with [S1][S8]. The capture→Skia hop is genuinely same-memory; the 11on12 tax is CPU
overhead per draw/batch, not a pixel copy.

### 2. IDXGIKeyedMutex: correct key discipline or indefinite stall

- `AcquireSync(Key, dwMilliseconds)`: succeeds only when the owner released with the **same**
  key. On an unowned surface only key 0 succeeds initially; any other key **stalls the calling
  CPU thread** [S4].
- No recursive acquires. Wake order among multiple waiters using the same key is **undefined** [S4].
- Return values are trapdoors: `WAIT_ABANDONED` (surface+mutex inconsistent → **release and
  recreate both**) and `WAIT_TIMEOUT` are returned as DWORD constants — checking only
  `SUCCEEDED(hr)` misses them; Microsoft explicitly warns to check explicitly [S4].
- `INFINITE` timeout = never elapses [S4]. OpenVJ [L] correctly polls key 0 with timeout 0 on
  the render side (`TryAcquireKeyedMutex(candidate.RenderMutex, 0, 0, …)` in
  `D3D11Nv12SurfacePool.TryAcquireRenderSlot`), uses a bounded 2 000 ms acquire of key 1 on the
  encoder side, releases render→1 (handoff) and encoder→0 (return) — textbook ping-pong.
  Its raw-COM acquire exists precisely because Vortice's void projection would swallow
  `WAIT_TIMEOUT`/`WAIT_ABANDONED` [L: `D3D11Nv12SurfacePool.cs:434-447`] — matches [S4]'s warning.

Lifetime / handle rules that bound pool design [S5]:

- `CreateSharedHandle` returns an NT handle **only** if the resource was created with
  `D3D11_RESOURCE_MISC_SHARED_NTHANDLE | SHARED_KEYEDMUTEX`; then `GetSharedHandle` fails.
- It can be called **only once** per shared resource; further handles need `DuplicateHandle`;
  close with `CloseHandle` or leak.
- The handle is passed to `OpenSharedResource1` on another device. Named resources
  (`lpName`) can be squatted by another user/process — use random names [S5].
- OpenVJ [L] uses the older `GetSharedHandle`/`OpenSharedResource` pair
  (`D3D11Nv12SurfacePool.CreateSharedSlot`, encoder device creates, 11on12 device opens).
  Works in-process on one adapter; the NT-handle path is the one to prefer if sharing ever
  crosses processes (it does not today).

### 3. Where zero-copy actually starts in Media Foundation

Preference order for an uncompressed frame buffer, per Microsoft [S15]:

1. **Underlying D3D surface** via `MFGetService(…, MR_BUFFER_SERVICE, …)` — "recommended when
   the component is designed to use Direct3D" [S15].
2. `IMF2DBuffer::Lock2D` — native pitch (may include padding, may be negative); only fall back
   to `IMFMediaBuffer::Lock` if unavailable, because Lock guarantees contiguity "by copying
   data into a new buffer… and Unlock copies it back" — **up to two buffer copies** [S14][S15].
3. `IMFMediaBuffer::Lock` — contiguous, minimum stride [S15].

The bridge between a D3D11 texture and an MF sample is `MFCreateDXGISurfaceBuffer(riid,
punkSurface, uSubresourceIndex, fBottomUpWhenLinear, …)`; the returned buffer supports
`IMF2DBuffer`, `IMF2DBuffer2`, `IMFDXGIBuffer`, `IMFMediaBuffer` [S13]. One buffer per
subresource/slice — texture-array pools map naturally to one media buffer per slice [S11][S13].

D3D-awareness contract [S11][S12]:

- MFT exposes `MF_SA_D3D11_AWARE = TRUE`; client sends `MFT_MESSAGE_SET_D3D_MANAGER` with an
  `IMFDXGIDeviceManager` (from `MFCreateDXGIDeviceManager` + `ResetDevice`); MFT opens a device
  handle and queries `ID3D11Device`/`ID3D11VideoDevice` via `GetVideoService` [S11].
- If no DXVA-compatible configuration exists, the MFT returns `MF_E_UNSUPPORTED_D3D_TYPE` from
  both SetInputType/SetOutputType, the client resends SET_D3D_MANAGER with NULL, and the MFT
  **must fall back to software** [S11][S12]. Zero-copy is negotiated, never assumed.
- A D3D-aware MFT using DXVA allocates its **own** output texture array
  (`MFT_OUTPUT_STREAM_PROVIDES_SAMPLES`), sized from `MF_SA_MINIMUM_OUTPUT_SAMPLE_COUNT`
  bounded for "some reasonable upper and lower limits, for example **3–32**", including
  reference surfaces + 3 deinterlace surfaces + buffering; bind flags include
  `D3D11_BIND_DECODER` plus `MF_SA_D3D11_BINDFLAGS` [S11].
- Sample lifetime is tracked with `IMFTrackedSample::SetAllocator` + `IMFAsyncCallback`:
  the renderer releasing a sample is what returns the surface to the free list [S11].
  (OpenVJ's MF encoder keeps its own slot state instead — equivalent outcome, own bookkeeping.)
- Microsoft recommends `SetMultithreadProtected(true)` specifically "to prevent deadlock
  issues that can sometimes happen when you call GetDecoderBuffer/ReleaseDecoderBuffer" [S11].
  In D3D11 the protection is **off by default**; turning it on "will increase the overhead of
  each immediate context call" [S8]. OpenVJ [L] enables it on every D3D11 device it creates
  (bridge, camera, file source, both encoders) — the safe side of the trade.

OpenVJ [L]: `MfCameraSource` and `MfVideoFileSource` both set `MF_SOURCE_READER_D3D_MANAGER`
and `MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS` (file source falls back to hardware=0 on
failure); `H264HardwareEncoder` creates the DXGI device manager, builds samples with
`MFCreateDXGISurfaceBuffer` (`H264HardwareEncoder.cs:785`) and feeds the HW MFT — the [S11]
pattern end to end. **But** the first hop from a typical UVC camera is still a CPU buffer
(`MFVideoFormat_NV12`/YUY2 from the driver) that the bridge uploads into its staging textures
[L: `D3D11On12Bridge` CopyPlane/upload path] — zero-copy begins at the first GPU texture, not
at the sensor. That is a property of camera drivers, not of OpenVJ.

### 4. IMFSourceReader async: one outstanding read, callback on a worker thread

- Mode is fixed at creation via `MF_SOURCE_READER_ASYNC_CALLBACK`; **you cannot switch modes
  after creating the Source Reader** [S10].
- Sync mode: `ReadSample` blocks until the next sample [S9][S10].
- Async mode: all `[out]` params must be NULL (else `E_INVALIDARG`), the call returns
  immediately, and `IMFSourceReaderCallback::OnReadSample` fires **once per ReadSample call** —
  to get the next frame you must call `ReadSample` again; on error `OnReadSample` may be the
  only place the failure appears (`hrStatus`), so check both the return value and `hrStatus` [S9][S10].
- The callback **must be thread-safe**: callbacks arrive from worker threads [S10]. Doing
  heavy work inline blocks MF's reader thread; the documented pattern is signal-and-process
  elsewhere [S10].
- In async mode `SetNativeMediaType` fails while a read is pending — wait for the callback
  first (platform corollaries from search; the mode-lock itself is [S10]).

Implication for backpressure: async Source Reader gives you at most one frame in flight per
outstanding `ReadSample`. If the consumer (bridge pool) has no free entry, the correct move is
to **not re-issue ReadSample** (or drain-and-drop on camera timestamps), never to block inside
`OnReadSample` waiting for a pool slot — that couples MF's worker thread to your slowest
consumer and risks the [S1] drainability violation.

### 5. ID3D11VideoProcessor NV12 conversion: GPU fixed-function, with a driver caveat

- Pipeline: `CreateVideoProcessorEnumerator(contentDesc)` → `CreateVideoProcessor(enum, rateIdx)`
  → input/output views → `VideoProcessorBlt(processor, outputView, frameIdx, streamCount, streams)`;
  processor state (stream/output colour space, source/dest/output rects, output rate) is set on
  the video context and persists [S6][S7]. The content desc fixes input/output width/height,
  frame rates and usage **at enumerator creation** — geometry is not renegotiable per-Blt [S7].
- `VideoProcessorSetStreamColorSpace`/`SetOutputColorSpace` (or the `…1` DXGI-colour-space
  variants) own range/matrix/primaries handling; rects default to nothing — unset stream/output
  rects "blit nothing and leave the target untouched" (OpenVJ learned this the hard way [L:
  `D3D11On12Bridge.cs:176-180`], and pins rects + Normal output rate explicitly).

Placement verdict for BGRA→NV12 (encode) and NV12→RGBA (capture preview):

- **VideoProcessorBlt (GPU fixed-function) is the right default.** One pass does conversion +
  range/matrix + scaling if needed, output lands directly in the encoder-consumable NV12
  texture. Measured driver behaviour in [S19]: NV12↔RGB conversion is **exact** (±0.2/255)
  on RTX 4090 / driver 621.35.
- **Shader conversion is the correctness fallback, not the perf path.** Same repro: shader-based
  conversion of P010 frames is exact where the driver VideoProcessor is not (see Numbers).
- **CPU conversion is never right** on this path — it reintroduces the readback the whole
  pipeline exists to avoid (see §7).

### 6. Backpressure in the MFT model is explicit: NOTACCEPTING / NEED_MORE_INPUT

- `ProcessInput` fails with `MF_E_NOTACCEPTING` whenever the transform has output waiting;
  the client must call `ProcessOutput` at least once before more input is accepted [S17].
- Canonical loop: pull output until `MF_E_TRANSFORM_NEED_MORE_INPUT`; "several input samples
  might be needed to produce one output sample, or a single input sample might generate
  several output samples" — never assume 1:1 [S16][S17].
- Drain = `MFT_MESSAGE_COMMAND_DRAIN` then `ProcessOutput` until NEED_MORE_INPUT; while
  draining, no new input is accepted; flush discards input entirely [S16].
- The basic model "keeps as little data as possible in the MFT" — buffering lives in the
  **client's sample pool**, sized by the client [S16]. For hardware MFTs the async model
  (`METransformHaveOutput` events) replaces polling; OpenVJ's sync `ProcessInputWithDrain`
  [L: `H264HardwareEncoder.cs:496-503`] handles NOTACCEPTING by draining — acceptable, but it
  makes input acceptance rate = output drain rate on the feeder thread.

Pool/ring sizing consequences:

- Ring depth must cover **turnaround latency × fps + pipeline stages in flight** (producer
  writing, converting, encoder holding, muxing). Below that, excess frames are dropped by
  design (live capture) rather than queued — correct for a VJ tool, but the drop counter must
  be visible.
- AMD's guide says the same for its capture filter: ensure the HW frames pool is "sufficiently
  large… increase the `extra_hw_frames` parameter" or frames drop [S22].
- Microsoft's only concrete sizing anchor for MF pools is the decoder guidance 3–32 surfaces
  (incl. references + 3 deinterlace) [S11] — a sanity band, not a formula.

### 7. FFmpeg side: zero-copy exists, but only in-process with a d3d11 AVFrame

- FFmpeg/AMF: `-hwaccel d3d11va -hwaccel_output_format d3d11 … -c:v hevc_amf` keeps frames as
  D3D11 surfaces into the encoder; AMD recommends it: "To avoid raw data copy between GPU
  memory and system memory… will improve transcoding speed greatly. This is the best setting
  we recommend" [S22]. Native AMF→AMF ("no GPU ↔ system memory copies") is the fully
  zero-copy variant [S22].
- The catch, stated by AMD: with a **software** encoder the frames are "automatically
  downloaded to system memory and the hardware output format does not provide any benefit"
  [S22] — the consumer decides, not the producer.
- Scale filters in a CLI pipeline force CPU processing ("the filter processing is finished in
  the CPU in the above example" when `scale` is used with hwaccel) [S22]. Any CPU filter
  (drawtext, software scale, format conversion outside the HW path) breaks the chain.
- PyAV's measured proof [S21]: `h264_amf`/`hevc_amf` accept `AV_PIX_FMT_D3D11` frames with a
  `d3d11va` device; handing a `format=d3d11` frame straight to the encoder cost **0.417 ms
  CPU/frame vs 1.875 ms** for a software frame fed through `HWAccel("amf")` (which uploads
  device→host→device every frame) at 1080p on RX 7900 XT, identical PSNR (43.8/53.0 dB),
  1.23× wall-clock. Their honest boundary: "end-to-end wall-clock is unchanged when a GPU
  pipeline is already saturated; the win is CPU time" [S21].
- Construction requirement [S21]: `av_hwdevice_ctx_create(D3D11VA)` →
  `av_hwframe_ctx_alloc(format=d3d11, sw_format=nv12/p010)` → `av_hwframe_get_buffer` →
  point `AVFrame->data[0]` at the caller's `ID3D11Texture2D`, and the device **must match**
  (same adapter/LUID) — a second D3D11 device cannot read the first device's non-shared
  textures. OpenVJ already knows this shape: its pool lives on the encoder device and the
  render side opens shared handles to it [L].

---

## Numbers

| # | Measurement | Value | Source |
|---|---|---|---|
| N1 | MF DXVA decode prototype, per-frame at 1808×1024 (Snapdragon X Elite): `ProcessInput` | 20–50 µs | [S20] |
| N2 | same: `ProcessOutput` + GPU decode | 1–3 ms | [S20] |
| N3 | same: **`extract` = `IMF2DBuffer::Lock2D` GPU→CPU staging map — dominates** | **4–17 ms @ ~1080p** | [S20] |
| N4 | same: NV12→YUV420P deinterleave copy | 0.4–1.8 ms (Python slice); ~70 µs with libyuv at 2560×1440 | [S20] |
| N5 | same: client latency before→after MF decode | 158 ms → 20 ms (Wi-Fi 1800×1060); 7–8 ms @ 2560×1440 Ethernet; `pixels_decoded/s` 80M → 168M | [S20] |
| N6 | FFmpeg AMF encode @1080p, RX 7900 XT: SW frame → `HWAccel("amf")` (upload each frame) | 1.875 ms CPU/frame | [S21] |
| N7 | same: `format=d3d11` hw frame direct to encoder | **0.417 ms CPU/frame** (4.5× less CPU), 1.23× wall, PSNR identical 43.8/53.0 dB | [S21] |
| N8 | VideoProcessorBlt P010→RGB error @ white (RTX 4090, drv 621.35) | R −2.0, G −0.7, B −2.2 (of 255); NV12 identical colours: ±0.2 | [S19] |
| N9 | MF decoder surface-pool guidance (incl. ref frames + 3 deinterlace) | bound example 3–32 surfaces | [S11] |
| N10 | Smart Access Video (AMF decode+encode across VCN instances) | up to +30% transcode perf, supported HW only | [S22] |
| N11 | *(search-snippet only, NOT opened/counted)* punktfunk AMF commit @1080p120 HDR P010 on Ryzen 7000 iGPU: sysmem readback submit 2.7–2.9 ms p50 (6.6 p99) vs zero-copy D3D11 pool 0.26 ms p50 (0.5 p99) | ~10× submit cost | search excerpt of git.unom.io commit (bot-walled on fetch) |
| N12 | *(local OpenVJ constants, not web)* capture bridge `PoolDepth=4` @60 fps ≈ 67 ms ring; ffmpeg pool 6 slots ≈ 100 ms @60 fps; MF encoder pool 8 slots ≈ 133 ms @60 fps; encoder mutex acquire timeout 2 000 ms; bridge fence timeout 2 000 ms | — | [L] |

Frame-size arithmetic (for §"Verdict"): NV12 @1080p = 1920·1080·1.5 ≈ **3.11 MB/frame**
→ 187 MB/s @60 fps for one readback pass. The ffmpeg path pays it **three times**
(GPU→CPU readback, pipe write, encoder upload) ≈ 560 MB/s of extra traffic, plus a blocking
`Map` per frame on the feeder thread. @4K60 multiply by 4.

---

## Counter-evidence: where "zero-copy" claims break

1. **Consumer is not GPU-aware → forced download.** Software encoder, CPU filter, GL upload,
   or an MF writer that rejects texture samples all silently reintroduce the copy [S22][S20].
   Xpra: true D3D11↔OpenGL zero-copy is impossible on ARM64 Windows (OpenGL runs on the
   D3D12/OpenGLOn12 translation layer); their "hardware decode" still pays 4–17 ms/fame at
   `Lock2D` [S20]. OpenVJ has hit the MF variant locally: SinkWriter returns `E_INVALIDARG`
   for every texture-sample flavour on the tested hardware, hence the staging fallback
   [L: `D3D11On12Bridge.cs:368-372`]. Zero-copy is a property of the **weakest stage**.
2. **Wrong-key / callback-held locks deadlock.** `AcquireSync` with a key nobody will release
   stalls forever [S4]; a lock held across a callback deadlocks even with a plain
   `std::mutex` substituted for the keyed mutex (NVIDIA CUDA-graph repro: contention in
   `NtGdiDdDDIAcquireKeyedMutex2` vs the graph host node) [S18]. The 11on12 drainability rule
   [S1] is the same hazard one level up.
3. **Driver VideoProcessor is not a colour oracle.** P010→RGB through `VideoProcessorBlt`
   reads ~1–2/255 low on R/B at white on RTX 4090 (matching 8-bit constants applied to 10-bit
   data: black 16/255 instead of 4096/65535 etc.), while NV12 is exact and a shader is exact
   for both [S19]. Any pipeline that trusts the fixed-function block for 10-bit/HDR without a
   golden-frame check will ship a colour shift. (OpenVJ is 8-bit NV12 today — exposed on the
   capture side only if a P010 source arrives.)
4. **Format negotiation quietly downgrades to software.** Requesting I420 from a DXVA MFT
   that only offers NV12/P010 forces software decode [S20]; the MF contract's fallback is
   `MF_E_UNSUPPORTED_D3D_TYPE` → NULL-manager renegotiation [S11]. "Hardware encoder selected"
   logs are not proof the HW path ran — verify output samples actually carry D3D surfaces
   (`IMFDXGIBuffer` query succeeds, `MF_SA_D3D11_AWARE` true).
5. **Cross-device/cross-adapter sharing is conditional.** Shared textures must be opened on a
   compatible device (same adapter); PyAV lists device/LUID matching as an open design
   question [S21]. `CreateSharedHandle` succeeds once per resource and only with the
   NTHANDLE+KEYEDMUTEX flag pair [S5]. A second D3D11 device (e.g. a fresh ffmpeg-side device)
   cannot read non-shared textures made on the render device.
6. **Tearing = reading without ownership.** There is no separate "tear" API to fear: a shared
   texture read while the producer owns it (wrong key, or 11on12 resource used without
   Acquire/Release matching the creation states [S1][S2][S3]) yields either a stall [S4] or a
   half-written frame. Xpra reports exactly this class of symptom — "occasional minor colour
   artifacts… possibly due to GPU synchronization timing" in an otherwise working MF pipeline
   [S20]. Fences (bridge) and key ping-pong (encoder pool) are the mitigations; timestamps
   alone do not make a frame safe to read.
7. **"Faster" is CPU-time, not always wall-time.** PyAV: 4.5× less CPU but only 1.23× wall,
   and zero wall gain when the GPU pipeline is already saturated [S21]. Zero-copy buys CPU
   headroom, latency (N5), and memory bandwidth — on iGPUs it also stops readback competing
   with rendering for shared bandwidth (search-snippet N11, unverified). It does not make a
   saturated encoder faster.
8. **Pool too small drops frames silently-by-design.** Live pipelines prefer drop-over-stall
   (AMF capture pool note [S22]; OpenVJ ffmpeg feeder drops when all staging slots are in
   flight [L]). A "zero-copy" pipeline with an undersized ring shows up as mysterious frame
   drops at higher resolutions/fps, not as errors.

---

## OpenVJ implications

### What OpenVJ already does right (keep)

- Capture bridge: same-memory D3D12↔D3D11 via wrapped resources, fence-published entries,
  `PoolDepth = 4`, multithread protection on [L]. Matches [S1][S8].
- Encoder pool: shared keyed-mutex BGRA ring (render side, key 0 poll) → `VideoProcessorBlt`
  BGRA→NV12 (encoder side, key 1 timed acquire) → NV12 textures [L]. Matches [S4][S6].
- Built-in MF record path is **already zero-copy**: NV12 texture → `MFCreateDXGISurfaceBuffer`
  → `IMFSample` → HW encoder MFT `ProcessInput`, with NOTACCEPTING drain handling [L];
  MF contract per [S11][S13][S17]. Slot count 8 [L].
- Camera/file sources set `MF_SOURCE_READER_D3D_MANAGER` + hardware transforms [L];
  multithread protection everywhere [L] per [S11].

### Fixing the startup-fixed pool / resolution change

Diagnosis [L]: geometry is baked into three immutable layers —

1. `D3D11Nv12SurfacePool` stores `_width/_height` readonly; the VideoProcessor enumerator's
   content desc, every NV12/shared texture, and both view arrays are created at that size in
   `Create(...)` [L: `D3D11Nv12SurfacePool.cs:63-161`]. D3D textures cannot be resized in place.
2. `TryReadbackNv12` lazily creates **one** staging texture at first use and reuses it at that
   size forever [L: `:300,348-356`] — a second, hidden fixed-size assumption.
3. `FfmpegVideoEncoder.Start(path,w,h,fps)` allocates `_nv12Buffer = w·h·3/2`, bakes `w/h/fps`
   into the ffmpeg rawvideo args, and creates the pool at that geometry [L: `:122-190`].
   The capture bridge is likewise fixed at construction (`_width/_height` readonly,
   `AlignUp16` staging, enumerator pinned to ctor size, `PoolDepth=4` const) [L].

Correction to the lane premise: the record pool is recreated **per `Start()`** (per take), so
changing record resolution *between takes* needs Stop→Start of the recording, not an app
restart — provided the shell actually stops/restarts the encoder when the record format
changes (wiring not verified in this lane; see Gaps). What genuinely needs a rebuild is a
**mid-take** change, and any capture-source format change (bridge rebuild).

Minimum fix (no new abstraction):

1. **Explicit recreate-on-Start keyed by geometry.** In both encoders' `Start`, if a pool
   already exists with different `(w,h,fps)`, dispose it (including `_nv12Staging` — already
   in `DisposeEncoderSide`) before `Create`. Today `Start` creates a fresh pool/device
   unconditionally [L], so this is mostly a guard + disposal audit, not new machinery.
2. **Mid-take resize = drain → teardown → rebuild.** Stop accepting slots; finish/convert
   ready slots; drain the MFT (`ProcessOutput` until `MF_E_TRANSFORM_NEED_MORE_INPUT` [S16])
   or close ffmpeg stdin; dispose pool+processor+views+staging; recreate at the new geometry;
   restart ffmpeg (rawvideo size is in its args). Accept a timestamp discontinuity — do not
   try to stretch frames across the boundary.
3. **Capture side:** rebuild the bridge on source-format change (new ctor geometry), driven by
   the source-switch path that already disposes/recreates sources [L]. Never mutate
   `_width/_height` under live entries.
4. **Size depth from turnaround, not folklore.** Depth ≥ `ceil(p99_turnaround × fps) + 2`
   (producer + converter + encoder-held + margin), clamped to Microsoft's 3–32 sane band [S11].
   OpenVJ already instruments the numbers (`convert/readback/write/encode/turnaround` ticks in
   `FfmpegVideoEncoder` DSP string [L: `:100-118`]) — log them at 1080p60 and 4K30 and set
   `PoolSlotCount`/`SlotCount`/`PoolDepth` from evidence. At 4K, readback cost quadruples
   (N3-class `Map` time grows with pixels) while 6 slots @60 fps still only cover 100 ms.
5. **If ffmpeg readback stays, de-serialize the staging copy.** One shared `_nv12Staging` +
   blocking `Map` means GPU-copy and CPU-repack/write never overlap [L: `:289-346`].
   Per-slot (or double-buffered) staging textures are the cheapest real win available
   without changing the ffmpeg process model.

### Capture-path notes

- `IMFSourceReader` async (one outstanding read, thread-safe callback [S9][S10]) is the safe
  camera/file ingestion shape if OpenVJ moves off its current reader usage; never block in
  `OnReadSample` on a bridge entry — re-issue `ReadSample` only when the pool has a free slot,
  else drop by timestamp and count it.
- Keep `SetMultithreadProtected(true)` on all shared D3D11 devices [S8][S11]; the per-call
  overhead is the price of the deadlock insurance, and [S18] shows the failure mode is not
  theoretical.
- Prefer NT handles (`SHARED_NTHANDLE|SHARED_KEYEDMUTEX` + `CreateSharedHandle` +
  `OpenSharedResource1` [S5]) if any future path shares textures across processes or to a
  child encoder process; keep the current in-process `GetSharedHandle` otherwise.

---

## Verdict: ffmpeg CPU-readback path vs zero-copy alternative

**Keep the ffmpeg CPU-readback path as the compatibility fallback; do not extend it. The
zero-copy MF hardware-encoder path (already built) should be the default record path, and any
new ffmpeg-based recording should be in-process libavcodec with `AV_PIX_FMT_D3D11` frames —
not stdin rawvideo.**

Why, in one paragraph: today's ffmpeg path pays the single most expensive operation in the
whole pipeline — a blocking GPU→CPU `Map` of a staging texture (4–17 ms class at ~1080p [S20],
vs 20–50 µs to hand a sample to the encoder [S20]) — then ships the bytes through a pipe so
ffmpeg's encoder can upload them back to the same GPU. At 1080p60 that is ~187 MB/s readback
+ 187 MB/s pipe + 187 MB/s upload, serialized through **one** staging texture on the feeder
thread [L]. The measured cost of feeding a hardware encoder a CPU frame instead of a D3D11
frame is 1.875 ms vs 0.417 ms CPU/frame at 1080p [S21] — 4.5× the CPU for identical output.
The MF path avoids all of it with parts OpenVJ already has: the same NV12 pool slot becomes an
`MFCreateDXGISurfaceBuffer` sample and is consumed in-process by the HW MFT [L][S13].

Conditions and honest limits:

- In-process ffmpeg zero-copy requires the encoder to accept `d3d11` frames on the **same**
  `ID3D11Device` (shared device, matching adapter/LUID) [S21][S22]; a child ffmpeg process fed
  over stdin can never be zero-copy. This is an integration project (hwdevice/hwframes ctx
  wrapping of pool textures, per-vendor encoder format matrices: NVENC vs AMF vs QSV differ),
  not a flag flip.
- Gains are CPU time and latency/headroom, not magic wall-clock when the GPU encoder is
  saturated [S21][S20]. @4K60 the readback+pipe also becomes a bandwidth problem on iGPUs,
  which is where zero-copy stops being optional.
- `VideoProcessorBlt` BGRA→NV12 stays GPU-side in both paths; shader conversion is the
  fallback only if a driver fails the format check or 10-bit/P010 support is added (driver
  P010 bug [S19]). CPU pixel conversion is out.
- Immediate cheap improvements to the existing ffmpeg path, in order: (1) per-slot/double
  staging to overlap `Map` with pipe write; (2) slot count from measured turnaround (see
  pool fix #4); (3) explicit geometry-recreate on `Start` (pool fix #1).

---

## Gaps / not verified

- **Shell wiring for resolution change:** whether changing record resolution between takes
  actually stops/restarts the encoder (vs requiring app restart) was not traced in this lane.
  The beat-level precondition (pool recreated per `Start`) holds [L]; the UI/settings path
  that calls `Start` needs one check.
- **Camera native formats:** most UVC cameras deliver YUY2/MJPEG, not D3D surfaces; the exact
  fraction of OpenVJ's camera path that is CPU-upload vs surface-direct depends on
  `MfCameraSource` media-type negotiation [L] — not fully traced here. MF docs opened cover
  the D3D-aware contract [S11][S12] but not per-driver camera behaviour.
- **Async MFT event model** (`METransformHaveOutput`, async encoder MFTs): not opened;
  OpenVJ uses the sync drain model [S16][S17][L] and it is adequate at current slot counts.
- **NVENC-specific `d3d11` input support** in FFmpeg: [S21] proves the AMF case; [S22] is
  AMD-only. NVENC/QSV frame-format matrices were not opened (FFmpeg trac pages were
  bot-walled and excluded).
- **"Tearing" as a named phenomenon** for shared textures: no Microsoft page opened uses the
  term for this; the hazard is covered operationally by key ownership [S4] and 11on12
  acquire/release discipline [S1][S2][S3], plus OpenVJ's fence publication [L].
- **Skia GRContext-on-D3D12 specifics** (how Skia samples bridge textures, whether
  `UnwrapUnderlyingResource` is ever preferable to wrapped views): out of lane scope; the
  wrapped-resource contract [S1] is the governing doc.
- **Numbers provenance:** N11 (punktfunk ~10× submit) is a search snippet only — directionally
  consistent with N3/N6/N7 but unverified; do not quote it as measured OpenVJ data. No
  OpenVJ-local benchmarks were run in this lane; the encoder already emits
  convert/readback/write/turnaround timings [L] and those should be captured at 1080p60/4K30
  before resizing any pool.
- Cross-adapter shared-handle failure modes (LUID mismatch) are asserted by [S21]'s open
  question, not documented on an opened Microsoft page.
