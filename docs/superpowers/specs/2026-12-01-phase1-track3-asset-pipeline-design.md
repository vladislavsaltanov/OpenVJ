# OpenVJ Phase 1 Track 3 Design Spec: Asset Pipeline (`gen.image` & `gen.video_loop`)

**Date:** 2026-12-01
**Branch:** `feat/phase1-mvp`
**Status:** Proposed for approval

## 1. Goal & Scope

Replace the procedural placeholders for `gen.image` and `gen.video_loop` with a real, GPU zero-copy asset pipeline covering:

1. **Core Model & `scene/3` Persistence:** `SceneNode.Assets` map (`"path"` -> string file path) serialized optionally as `"assets"` in `scene/3` with zero allocations on the frame path and no managed strings inside `FrameCommand`.
2. **Platform-Abstracted Decoding (`OpenVJ.Platform.Contract` / `OpenVJ.Platform.Win`):**
   - `IAssetDecoder` decodes PNG / JPG / WebP asynchronously off UI/render threads into capped premultiplied RGBA8888 buffers (`SKCodec` with EXIF `EncodedOrigin` handling and `<= 4096 px` max edge on Windows).
   - `gen.video_loop` reuses `ICaptureRig.CreateFileSourceAsync` (2s probe + HW 3.5s -> SW 4s fallback + dedicated `D3D11On12Bridge` + generation-guard/CTS), adding `SetLoop(bool)` / `SetPlaybackSpeed(float)` and supporting `offline: true` deterministic pull.
3. **Render-Thread GPU Ownership & Lifecycle (`AssetSession`):**
   - All GPU texture creation, CPU->GPU upload (`UploadRgba`), video plane blits (`WrapPlane` + `BlitExternal`), and `ReleaseTexture` happen **strictly on the render thread** at the frame boundary.
   - Multi-node + dual-deck (`Deck.A`/`Deck.B`) reconciliation releases unused GPU textures and disposes retired `IVideoSource`s cleanly on path change, node removal, preset/bank switch, or **sleeping deck** (`crossfader == 0f` or `1f`).
4. **Shaders (`ImageSkSl` / `VideoLoopSkSl`) & `uAssetSize`:**
   - Un-hide `gen.image` and `gen.video_loop` (`IsVisible = true`).
   - Support `fit` (`0 = Cover`, `1 = Contain` with transparent premultiplied bars, `2 = Stretch`) on both nodes using engine-driven `uAssetSize`.
   - Maintain strict premultiplied alpha (`RGB <= A`) and graceful degradation to placeholder + inspector error status when files are missing or corrupt.
5. **UI Palette & Inspector Picker:**
   - Surface `ParamType.Texture` parameters in `NodeParamsViewModel` / `NodeParamsPopup.axaml` with file picker (`*.png;*.jpg;*.jpeg;*.webp` vs `*.mp4;*.mov;*.mkv;*.avi;*.wmv`), clear button, and live load status.

---

## 2. Core Data Model & ABI Quarantine (`OpenVJ.Core`, `OpenVJ.Plugin.Contract`)

### 2.1 `SceneNode` & `ScenePresetSerializer` (`OpenVJ.Core`)
- Extend `SceneNode` cleanly while preserving backward compatibility:
  ```csharp
  public sealed record SceneNode(
      string InstanceId,
      NodeKind Kind,
      string EffectId,
      bool Enabled,
      IReadOnlyDictionary<string, ParamValue> Params,
      CanvasPosition? Position = null,
      IReadOnlyDictionary<string, string>? Assets = null)
  ```
  - Add `public static IReadOnlyDictionary<string, string> EmptyAssets` (shared 0-alloc sentinel) and `[Query] string? AssetOf(string paramId)`.
- Extend `ScenePresetSerializer`:
  - `ReadNode`: read optional `"assets"` JSON object (`string -> string`, non-empty key, throw `ScenePresetException` on non-object or non-string value).
  - `WriteNode`: emit `"assets"` object (ordinal key order) **only when `node.Assets is { Count: > 0 }`** — existing presets serialize byte-identically.
- Extend `DeckPair.TryUpdatePositions`:
  - Include `AssetsEqual(live.Assets, next.Assets)` in `HasIdenticalTopology` so updating an asset path never falls back to a position-only in-place update and always triggers `GraphScheduler.Apply` + `AssetSession` reconcile.

### 2.2 Zero-Alloc Texture Binding (`ISourceFrameProvider` + `GraphScheduler` + `SkSlEffect`)
- **Exception-free path canonicalization & explicit `deckTag`:**
  - Shared helper `AssetPathKey.Canonicalize(string? rawPath)` trims whitespace and attempts `Path.GetFullPath`, catching `ArgumentException` / `NotSupportedException` / `PathTooLongException` / `SecurityException` and falling back to trimmed `rawPath` so malformed preset paths never crash `Apply` or `Compile`.
  - `DeckPair` passes explicit `deckTag` (`"A"` / `"B"`) into each `DeckSlot`'s `GraphScheduler` (default `""` for standalone single-graph tests) so `GraphScheduler` and `AssetSession` build identical keys.
- **Precomputed key in `GraphScheduler.Apply` (`NodeRuntime`):**
  - When a `NodeRuntime` has `ParamType.Texture` (`"path"`) and a non-empty `SceneNode.Assets["path"]`, precompute one immutable `string? AssetSourceKey` string during `Apply(SceneGraph)` (zero per-frame string allocations):
    - `gen.image`: shared key `"asset.img:" + canonicalPath` (immutable decoded image textures are shared across identical paths).
    - `gen.video_loop`: node-scoped key `"asset.vid:" + deckTag + ":" + step.InstanceId + ":" + canonicalPath` so multiple `gen.video_loop` nodes (even using the same clip with independent `speed`/`seekLoop`/deck state) never collide.
  - Inside `GraphScheduler.ExecuteEffect`: if `runtime.AssetSourceKey is { Length: > 0 } key` and `sources.TryGetSource(key, out GpuTextureRef assetTexture)` succeeds, pass `assetTexture` as `src` to `instance.Process(in ctx, render, assetTexture, output)`; otherwise pass `default` (`IsValid == false`). `SkiaRenderBackend.DrawPass` binds `_emptyTexture` (`1x1` transparent slot) when `!source.IsValid`, ensuring `ImageSkSl`/`VideoLoopSkSl` deterministically enter their `uAssetSize == (0, 0)` placeholder branch without undefined `srcTex` state.
- **`uAssetSize` in `SkSlEffect` (`OpenVJ.Effects`):**
  - Declare `new EffectParam("uAssetSize", ParamType.Vec2, "Asset Size", default(ParamValue), 0f, 16384f, 1f, AutoDriven: true)` on `gen.image` and `gen.video_loop`.
  - Cache `_assetSizeSlots` alongside `_resolutionSlots` in `SkSlEffect`.
  - Inside `SkSlEffect.Instance.Process`: check `src.IsValid ? (src.Width, src.Height) : (0f, 0f)`; update `_values` and call `Repack()` **only if changed** — zero per-frame allocation, hidden from inspector UI (`AutoDriven: true`).

---

## 3. Platform Seam & Native Implementations (`OpenVJ.Platform.Contract` / `Win`)

### 3.1 `IAssetDecoder` & `DecodedImage` (`OpenVJ.Platform.Contract`)
- `public sealed record DecodedImage(int Width, int Height, byte[] PremulRgba);` (`TexturePixelFormat.Rgba8`, tight stride `Width * 4`, premultiplied `RGB <= A`).
- `public interface IAssetDecoder`:
  - `Task<DecodedImage> DecodeImageAsync(string path, int maxDimension = 4096, CancellationToken cancellationToken = default);`
- Expose optional `IAssetDecoder? Assets => null;` on `IPlatformRig` (default `null` preserves existing test mocks) and implement `WindowsAssetDecoder` on `WindowsPlatformRig`.

### 3.2 `WindowsAssetDecoder` (`OpenVJ.Platform.Win`)
- Uses `SKCodec.Create(path)` off the UI/render threads:
  - Validates file presence & readable stream; cancels cleanly before heavy pixel decode.
  - Reads `codec.EncodedOrigin` (`SKEncodedOrigin`) to orient output upright (swapping target dimensions on 90°/270° rotated origins and applying orientation matrix when drawing into premul surface).
  - Caps largest dimension to `Math.Min(maxDimension, 4096)` using `codec.GetScaledDimensions` + high-quality downscale when needed.
  - Rasterizes into `SKImageInfo(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul)` and copies tight RGBA8888 premultiplied bytes (`RGB <= A` guaranteed even for transparent/semi-transparent PNGs and WebPs).
  - Invalid/missing/corrupted images throw descriptive exceptions caught safely by `AssetSession` -> degraded placeholder + inspector error status.

### 3.3 `IEngineRenderBackend.UploadRgba` (`OpenVJ.Platform.Contract` -> `SkiaRenderBackend`)
- Add `void UploadRgba(GpuTextureRef target, int width, int height, ReadOnlySpan<byte> premulRgba);` on `IEngineRenderBackend` (matching `UploadMask`):
  - Allocates persistent slot via `CreateTexture(width, height, TexturePixelFormat.Rgba8)` on render thread.
  - Uses `fixed (byte* ptr = premulRgba)` + `using SKPixmap pixmap = new(info, (nint)ptr, width * 4);` + `using SKImage image = SKImage.FromPixels(pixmap);` (avoiding `FromPixelCopy` extra 64 MB copy on 4K images!) + draws with `SKBlendMode.Src` into `slot.Surface.Canvas` + `MarkWritten(slot)` + warms `SlotShader(slot)`.
  - Released synchronously on render thread via existing `ReleaseTexture(tex)`.

### 3.4 `gen.video_loop` Enhancements on `IVideoLoopControl` / `MfVideoFileSource`
- Optional interface `IVideoLoopControl` (or members on `IMediaPlayback`) in `OpenVJ.Platform.Contract`:
  - `void SetLoop(bool loop);`
  - `void SetPlaybackSpeed(float speed);`
- Implemented in `MfVideoFileSource`:
  - When `loop == false` (`seekLoop` toggled off), EOS stops advancing and holds the final decoded frame cleanly rather than reopening the reader.
  - When `speed <= 0.001f`, live decode pauses advancing wall-clock frames; when `speed > 0`, `due` paces by `relSeconds / speed` (`_hasPassAnchor` resets cleanly when speed changes by `> 1%`).
  - When `offline == true`, `CreateFileSourceAsync(path, offline: true, startPaused: false, ct)` exposes synchronous deterministic frame pull via `_consumed` handshake just like single-file offline render.

---

## 4. Render-Thread `AssetSession` & Lifecycle (`OpenVJ.Desktop/Rendering`)

`AssetSession` lives alongside `SceneRenderer` inside `RenderLoop` (`ViewportSession`), strictly keeping GPU resources on the render thread:

1. **Frame-Boundary Reconciliation (`Reconcile`):**
   - Called on the render thread whenever a bank/scene/crossfader changes (or periodically while awake graphs exist).
   - Walks **awake decks only** (`crossfader < 1f` -> Deck A; `crossfader > 0f` -> Deck B), plus checks active offline mode (`offline`).
   - Builds the desired set of active asset entries (using preallocated/reused scratch collections — zero steady-state frame allocations).
   - **Image Entries (`gen.image`, keyed by `canonicalPath`):**
     - First encounter starts `Task.Run(() => _assets.DecodeImageAsync(path, 4096, entryCts.Token))` with generation token.
     - Completed `DecodedImage` queue is drained on the render thread at frame start: creates `CreateTexture(w, h, Rgba8)` + `UploadRgba(...)` and registers in `_scene.SetSource(sourceKey, tex)`.
     - Once orphaned (path changed, node deleted, bank/preset switched, or deck put to sleep), cancels pending decode CTS, releases `GpuTextureRef` via `_backend.ReleaseTexture`, and drops source binding.
   - **Video Loop Entries (`gen.video_loop`, keyed by `(deckTag, instanceId, canonicalPath, offline)`):**
     - First encounter starts `ICaptureRig.CreateFileSourceAsync(path, offline, startPaused: false, entryCts.Token)` cleanly (reusing Track 1's 3.5s HW -> 4s SW fallback and dedicated bridge).
     - Cancelled/superseded opens immediately dispose via `_capture.ReleaseFileSource` inside continuation — never overwriting a newer path or leaking bridges.
     - Each live frame on the render thread pulls `TryAcquireLatestFrame` -> `WrapPlane` -> `BlitExternal` into the loop entry's own `GpuTextureRef` slot (`sourceWidth x sourceHeight` capped to `<= 4096`), then calls `ReleaseFrame` in `finally`.
     - Syncs `speed` and `seekLoop` parameter changes onto `IVideoLoopControl` when changed.
     - When orphaned or deck sleeps: clears `_scene.SetSource(key, default)`, releases any cached external `WrapPlane` (`_backend.ReleaseExternalTexture`), calls `_backend.FlushSynchronous()` so no in-flight `BlitExternal` command references `D3D11On12Bridge`, releases `_backend.ReleaseTexture(slot)`, and then dispatches `IVideoSource` teardown off-thread via `_capture.ReleaseFileSource(source)`.
   - **Shutdown (`RenderLoop.Dispose`):**
     - Cancels all in-flight asset CTSs, calls `_backend.FlushSynchronous()` before releasing GPU asset textures/external wraps inside `RenderLoop` `finally`, and disposes all `IVideoSource`s.

2. **Offline Deterministic Mode (`BeginOfflinePass`):**
   - When `RenderLoop._offline` runs a graph containing `gen.image` and/or `gen.video_loop` nodes:
     - `BeginOfflinePass` awaits readiness (under a bounded timeout) and executes `UploadRgba` for all active `gen.image` assets AND awaits initial `CreateFileSourceAsync(path, offline: true, ...)` readiness for all active `gen.video_loop` nodes before frame 0 renders, guaranteeing frame 0 never draws a placeholder.
     - Inside `StepOffline`, pulls one frame per active `gen.video_loop` entry (bounded by `OfflineFrameSpins`) before `RenderScene`, advancing frames deterministically 1:1 with the offline render clock.

---

## 5. Shaders & UI (`OpenVJ.Effects` & `OpenVJ.Desktop/Ui`)

### 5.1 SkSL Fit Modes (`ImageSkSl` & `VideoLoopSkSl`)
- Both shaders declare `uniform shader srcTex;`, `uniform float fit;`, `uniform vec2 uResolution;`, `uniform vec2 uAssetSize;`, plus existing `parallax`/`speed`/`seekLoop`/`uTime`.
- When `uAssetSize.x <= 0.5 || uAssetSize.y <= 0.5`: render the existing clean placeholder pattern (using `srcTick = 1.0 - max(0.0, -float(srcTex.eval(...).a))` so `srcTex` remains bound) — zero crash or black hang on loading/missing/broken files.
- When `uAssetSize.x > 0.5 && uAssetSize.y > 0.5`:
  - Map normalized destination `uv = p / res` through `fit`:
    - `0` (**Cover**): uniform scale preserving aspect ratio filling destination (`max` axis match) + clamped sample.
    - `1` (**Contain**): uniform scale preserving aspect ratio fitting inside destination (`min` axis match); UVs outside `[0, 1]` return `half4(0.0)` transparent premul black.
    - `2` (**Stretch**): direct `uv` mapping.
  - Sample `srcTex.eval(clamp(sampleUv * uAssetSize, float2(0.5), max(uAssetSize - 0.5, float2(0.5))))` and clamp `RGB <= A`.
  - Remove `IsVisible = false` on both `gen.image` and `gen.video_loop`.

### 5.2 Inspector & Palette UI
- Provide `EnumLabels` `"Cover"`, `"Contain"`, `"Stretch"` for `"fit"` in `NodeParamsViewModel` (matching `fx.bg_replace`/`gen.image`).
- **Lock-free status propagation (`AssetSession` -> `NodeParamsViewModel`):**
  - `AssetSession` maintains a `ConcurrentDictionary<string, AssetLoadStatus>` snapshot updated **only on state transitions** (`Loading`, `Ready(W, H)`, `Error(message)`), paired with an optional status-changed callback/version counter — zero allocations on steady-state frames.
- Add asset row to `NodeParamsViewModel` & `NodeParamsPopup.axaml` when the inspected effect declares a `ParamType.Texture` param:
  - Shows current file basename (or `"Файл не выбран"`), `AssetStatusText` from the snapshot (`"Загрузка…"`, `"1920x1080"`, or concise error), `"Выбрать..."` button (`PickAssetCommand`), and `"Сбросить"` (`ClearAssetCommand`).
  - `MainWindow.axaml.cs` wires `PickAssetFileRequested` with Avalonia `OpenFilePickerAsync` (`*.png;*.jpg;*.jpeg;*.webp` for `gen.image`, `*.mp4;*.mov;*.mkv;*.avi;*.wmv` for `gen.video_loop`).

---

## 6. Verification Strategy

- **`OpenVJ.Tests` (`net10.0`, CI-safe):**
  - `ScenePresetTests`: `scene/3` round-trip of `gen.image` & `gen.video_loop` nodes with `"assets": { "path": ... }`, plus verification that nodes without assets omit `"assets"` cleanly.
  - `DeckPair` tests: `TryUpdatePositions` returns `false` when `Assets` change; sleeping deck (`crossfader = 0` / `1`) excludes Deck B/A graphs from awake query.
  - `GraphScheduler` / `AssetSession` unit tests (with fake `IAssetDecoder`, fake `ICaptureRig`, fake `IEngineRenderBackend`): multi-node reuse vs isolation, refcount release on path change / node delete / preset switch / deck sleep, corrupt/missing file degradation, cancellation generation guard, and offline deterministic pull.
  - `EffectBrowserViewModelTests` & `NodeQuickSearchViewModelTests`: verify `gen.image` and `gen.video_loop` are visible in UI palette (`39 -> 41` entries), searchable, and `NodeParamsViewModel` exposes asset picker + status cleanly.
- **`OpenVJ.Tests.Windows` (`net10.0-windows`):**
  - `WindowsAssetDecoderTests`: decodes synthetic PNG, JPG, and WebP bitmaps with transparency (`alpha = 128` -> strict `RGB <= A`), EXIF orientation (`Rotate90` swaps WxH upright), oversize `> 4096` clamping, and corrupt/missing error handling.
  - `Track3AssetRenderTests` (CPU Skia + D3D12/MF integration): `gen.image` `Cover`/`Contain`/`Stretch` fit math + transparent letterbox premul checks (`maxAbsDiff <= 2`); `gen.video_loop` live + `offline: true` deterministic multi-frame pull using `.pi/media/testclip.mp4`.
  - Update `EffectCatalogTests`, `GeneratorMaskCatalogTests`, `ResolutionContractTests`, and `EffectGoldenTests` for the `uAssetSize` uniform and visible `gen.image`/`gen.video_loop` declarations.
