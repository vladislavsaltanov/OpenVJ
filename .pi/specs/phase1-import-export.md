# Phase 1 / Slice B — video import and export (Windows)

Goal: the app *shows* its effects on real footage (decode a file into the same GPU pool the camera
writes) and hands the composite back out (H.264 MP4). Spec §9.1 (`FileSource`), §10.2 (recording),
§10.3 (offline render), §2.3.1 (zero-copy: no CPU pixel copy on the frame path).

## What already exists (do not re-derive)

- `MfCameraSource` (`src/OpenVJ.Platform.Win/Capture/`) is the template: own MTA thread, `MFStartup`,
  `IMFSourceReader` + `IMFDXGIDeviceManager` over the bridge's D3D11 device, DXGI media buffer →
  `ID3D11Texture2D` (by hand-declared vtable slot 3), `bridge.BeginD3D11/CopyPlanesFrom/EndD3D11`,
  then `ConvertToRgba` on the 11on12 video processor (which only works because the processor rects are
  set — commit `65eb699`; without them `VideoProcessorBlt` returns S_OK and writes nothing).
- `D3D11On12Bridge.CreateTexture(Format, w, h, ResourceStates)` (`private`, line ~454) is the seam that
  makes a D3D12 resource plus its `ID3D11Texture2D` wrapped view — exactly what an encoder surface needs.
- `SkiaRenderBackend.CreateExternalTexture(nint nativeHandle, w, h, format)` wraps a native D3D12
  resource into a backend slot, and `BlitExternal` draws into it (the capture path uses both).
- The pool is fixed-geometry (`PoolDepth = 4`), and an externally owned bridge fixes the geometry: a
  camera session conforms its media type to the bridge size.

## Import — `MfVideoFileSource : IVideoSource`

`src/OpenVJ.Platform.Win/Decode/MfVideoFileSource.cs`. Same shape as `MfCameraSource`, differences:

1. `MFCreateSourceReaderFromURL(path, attributes, out reader)` instead of a device source.
2. Attributes carry the D3D manager **and** `MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING`; request
   NV12 with `MF_MT_FRAME_SIZE` = bridge geometry. The Video Processor MFT then scales/letterboxes a file
   of any size into the pool, so the fixed pool is not a limitation.
3. Pacing: samples carry 100 ns timestamps. Publish in real time (compare the sample PTS against
   `TimeProvider.GetElapsedTime(startedAt)`, publish when due) and drop-to-newest when the renderer is
   behind — the same newest-wins rule the camera path already has.
4. End of stream → seek to zero (`SetCurrentPosition` with `MF_POSITION_FORMAT_RESHANDBYTE`) and keep
   looping. A missing/undecodable file fails `StartAsync` (never the frame path).

Desktop wiring: a scene source node addresses `src.file:<absolute path>` as its `EffectId`; the shell
publishes that id's texture every frame like `src.camera.1`. `SceneRenderer`'s fixed source table grows
to 16 entries (still a linear scan, still no allocation).

First failure to expect: `MF_E_TOPO_CODEC_NOT_FOUND` when NV12 is not offered for the file — the
advanced-processing flag above is what makes the conversion legal.

## Export — `MfH264SinkWriter`

`src/OpenVJ.Platform.Win/Encode/MfH264SinkWriter.cs`:

1. SinkWriter attributes: `MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS`, output H.264 at the frame size and a
   chosen bitrate, `MF_SINK_WRITER_D3D_MANAGER` = the bridge's device manager → the encoder reads D3D11
   textures, so the composite never reaches the CPU.
2. Surfaces: the writer owns 2–3 textures made through a new
   `D3D11On12Bridge.CreateEncoderSurface(width, height)` (public wrapper over `CreateTexture`); each is
   wrapped into a backend slot with `CreateExternalTexture` and released on stop.
3. Frame: blit the composite into the current surface slot, then `MFCreateDXGISurfaceBuffer` +
   `IMFSample` + `WriteSample` with the frame's PTS.

Two entry points:

- **Запись (live)**: `RenderLoop` blits each presented frame into the encoder surface before `Present`.
  Start/stop from the UI button; a start/stop request is a pending flag applied at the frame boundary.
- **Рендер (offline)**: headless pass with a fixed 1/fps timestep, the file source decoded sequentially
  (no realtime pacing, `FileSource` in "offline" mode publishes every frame), then the same SinkWriter.
  Progress goes to the status row. Spec §10.3: feedback rings are warmed by the first frames.

## Gates

1. Import: a real file plays and the pixel probe shows changing RGB (`OPENVJ_PROBE=1`); fps/allocation
   numbers stay inside the current envelope.
2. Export: the MP4's duration and frame count match wall clock ±1 frame; playback of the result shows the
   effects; `OPENVJ_PROBE=1` shows zero readbacks on the live path.
3. Both pinned by headless tests where possible: timestamp math, `EffectId` → source id routing, the
   offline stepper's frame count and timestamps, encoder start/stop state machine.

## Order

1. `MfVideoFileSource` + `src.file:` routing + a «Видеофайл…» entry on the canvas (import first: it is
   what makes the effects visible).
2. `MfH264SinkWriter` + the live Запись button.
3. Offline Рендер dialog (source file + output file + fps) and the progress row.
