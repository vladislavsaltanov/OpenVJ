# OpenVJ Phase 1 Track 3 Implementation Plan

**Spec:** [`docs/superpowers/specs/2026-12-01-phase1-track3-asset-pipeline-design.md`](../specs/2026-12-01-phase1-track3-asset-pipeline-design.md)
**Branch:** `feat/phase1-mvp`

## Steps

### Step 1: Core Model, Exception-Free Canonicalizer & `scene/3` Persistence (`OpenVJ.Core`, `OpenVJ.Control`)
- **Files:**
  - `src/OpenVJ.Core/Scene/SceneNode.cs` (add `Assets`, `EmptyAssets`, `AssetOf`)
  - `src/OpenVJ.Core/Scene/AssetPathKey.cs` (pure `Canonicalize`, `ImageSourceKey`, `VideoLoopSourceKey` without throwing on invalid path strings)
  - `src/OpenVJ.Core/Presets/ScenePresetSerializer.cs` (`ReadAssets` / `WriteAssets` on `SceneNode` cleanly omitting empty `"assets"`)
  - `src/OpenVJ.Core/Scene/GraphScheduler.cs` (explicit `deckTag`, precompute `AssetSourceKey` in `Apply`, resolve via `ISourceFrameProvider.TryGetSource` in `ExecuteEffect` zero-alloc)
  - `src/OpenVJ.Control/Banks/DeckPair.cs` (pass `"A"` / `"B"` to `GraphScheduler`, check `AssetsEqual` in `TryUpdatePositions`, expose awake-deck inspection helper cleanly)
  - `tests/OpenVJ.Tests/Presets/ScenePresetTests.cs`, `tests/OpenVJ.Tests/Scene/GraphSchedulerAssetTests.cs`
- **Verify:** `dotnet test tests/OpenVJ.Tests -c Release --filter "FullyQualifiedName~ScenePresetTests|FullyQualifiedName~GraphScheduler|FullyQualifiedName~ArchitectureTests" --nologo`

### Step 2: Platform Seams & Native Windows Decoders (`OpenVJ.Platform.Contract`, `OpenVJ.Platform.Win`)
- **Files:**
  - `src/OpenVJ.Platform.Contract/IAssetDecoder.cs` (`DecodedImage`, `IAssetDecoder`)
  - `src/OpenVJ.Platform.Contract/IVideoLoopControl.cs` (`SetLoop`, `SetPlaybackSpeed`)
  - `src/OpenVJ.Platform.Contract/IPlatformRig.cs` (`IAssetDecoder? Assets => null;`)
  - `src/OpenVJ.Platform.Contract/IEngineRenderBackend.cs` (`UploadRgba`)
  - `src/OpenVJ.Platform.Win/Capture/WindowsAssetDecoder.cs` (`SKCodec` PNG/JPG/WebP, all 8 EXIF `EncodedOrigin` transforms, `<= 4096` scaling, premultiplied RGBA8888)
  - `src/OpenVJ.Platform.Win/WindowsPlatformRig.cs` (wire `WindowsAssetDecoder`)
  - `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs` (`UploadRgba` using `fixed` + `SKPixmap` + `SKImage.FromPixels` with `using`, zero extra copy)
  - `src/OpenVJ.Platform.Win/Decode/MfVideoFileSource.cs` (implement `IVideoLoopControl` `SetLoop`/`SetPlaybackSpeed`)
  - `tests/OpenVJ.Tests.Windows/Assets/WindowsAssetDecoderTests.cs`
- **Verify:** `dotnet test tests/OpenVJ.Tests.Windows -c Release --filter "FullyQualifiedName~WindowsAssetDecoderTests|FullyQualifiedName~SkiaRenderBackend" --nologo`

### Step 3: `SkSlEffect` `uAssetSize` & Real Shaders (`OpenVJ.Effects`, `GeneratorEffects.cs`)
- **Files:**
  - `src/OpenVJ.Effects/SkSlEffect.cs` (track `_assetSizeSlots` and write `uAssetSize` zero-alloc from `src.IsValid ? (src.Width, src.Height) : (0, 0)`)
  - `src/OpenVJ.Effects/Catalog/GeneratorEffects.cs` (unhide `gen.image` & `gen.video_loop`; add `fit` to `gen.video_loop`, `uAssetSize` to both; implement `Cover` / `Contain` transparent bars / `Stretch` + clamped `[0.5, uAssetSize - 0.5]` fetch + `RGB <= A` + placeholder fallback at `uAssetSize == 0`)
  - `tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs`, `GeneratorMaskCatalogTests.cs`, `ResolutionContractTests.cs`
- **Verify:** `dotnet test tests/OpenVJ.Tests.Windows -c Release --filter "FullyQualifiedName~EffectCatalog|FullyQualifiedName~GeneratorMaskCatalog|FullyQualifiedName~ResolutionContract" --nologo`

### Step 4: Render-Thread `AssetSession`, Lifecycle & Offline Determinism (`OpenVJ.Desktop/Rendering`)
- **Files:**
  - `src/OpenVJ.Desktop/Rendering/AssetSession.cs` (render-thread reconcile over awake decks, async image & video-loop opens with CTS/generation-guard, live `WrapPlane`+`BlitExternal` into per-loop slots, `FlushSynchronous()` + `ReleaseExternalTexture` before `ReleaseTexture` and off-thread `ReleaseFileSource`, `ConcurrentDictionary` status snapshot updated only on state changes, `BeginOfflinePass` bounded wait + `UploadRgba` for `gen.image` and deterministic pull for `gen.video_loop`)
  - `src/OpenVJ.Desktop/Rendering/SceneRenderer.cs` (helper to expose awake deck graphs cleanly, set/clear asset source keys)
  - `src/OpenVJ.Desktop/Rendering/RenderLoop.cs` & `ViewportSession.cs` (hook `AssetSession` into frame boundary, `StepOffline`, `BeginOfflinePass`, and `finally` shutdown cleanup)
  - `tests/OpenVJ.Tests/Rendering/AssetSessionTests.cs` (fake `IAssetDecoder`/`ICaptureRig`/`IEngineRenderBackend` verifying multi-node, A/B sleeping deck teardown, `FlushSynchronous()` before `ReleaseFileSource`, offline frame-0 image upload, corrupt/missing degrade, and status updates)
- **Verify:** `dotnet test tests/OpenVJ.Tests -c Release --filter "FullyQualifiedName~AssetSessionTests" --nologo`

### Step 5: Inspector Asset Picker UI & Status (`OpenVJ.Desktop/Ui`, `MainWindow.axaml.cs`)
- **Files:**
  - `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs` (expose `HasAssetPicker`, `AssetFileName`, `AssetStatusText`, `PickAssetCommand`, `ClearAssetCommand`, `"fit"` enum labels `["Cover", "Contain", "Stretch"]`, subscribe cleanly to `AssetSession` status snapshot)
  - `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml` (asset file selector + status row visible when `HasAssetPicker`)
  - `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs` (`PickAssetFileRequested`, `SetNodeAsset`, refresh canvas & send scene update)
  - `src/OpenVJ.Desktop/Ui/NodeLabels.cs` (show basename / status hint cleanly on `gen.image` / `gen.video_loop` cards if desired)
  - `src/OpenVJ.Desktop/MainWindow.axaml.cs` (wire Avalonia `OpenFilePickerAsync` image & video filters + pass asset status lookup)
  - `tests/OpenVJ.Tests/Ui/EffectBrowserViewModelTests.cs`, `NodeQuickSearchViewModelTests.cs`, `NodeParamsViewModelTests.cs`
- **Verify:** `dotnet test tests/OpenVJ.Tests -c Release --nologo`

### Step 6: Golden & Integration Verification (`OpenVJ.Tests`, `OpenVJ.Tests.Windows`)
- **Files:**
  - `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs` (update/keep baselines valid for `gen.image` & `gen.video_loop`)
  - `tests/OpenVJ.Tests.Windows/Effects/Track3AssetRenderTests.cs` (CPU Skia `gen.image` `Cover`/`Contain`/`Stretch` + premul PNG alpha test; D3D12/MF `gen.video_loop` live + `offline: true` deterministic multi-frame test with `.pi/media/testclip.mp4`; multi-node graph & sleeping deck GPU cleanup verification)
- **Verify:**
  - `dotnet build OpenVJ.sln -c Release --nologo`
  - `dotnet test tests/OpenVJ.Tests -c Release --no-build --nologo`
  - `dotnet test tests/OpenVJ.Tests.Windows -c Release --no-build --nologo`
  - `dotnet test tests/OpenVJ.Tests -c Debug --nologo`
  - `dotnet test tests/OpenVJ.Tests.Windows -c Debug --nologo`
