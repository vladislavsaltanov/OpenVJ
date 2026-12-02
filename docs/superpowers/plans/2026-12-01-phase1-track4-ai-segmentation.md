# OpenVJ Phase 1 Track 4 Implementation Plan — Real AI Segmentation (`fx.cutout` / `fx.bg_replace`)

**Design spec:** [`docs/superpowers/specs/2026-12-01-phase1-track4-ai-segmentation-design.md`](../specs/2026-12-01-phase1-track4-ai-segmentation-design.md)  
**Branch:** `feat/phase1-mvp`

> **Execution constraints:** Follow each step atomically with file-scoped verification commands before moving on. Commit each verified step locally (never `git push`). Keep `OpenVJ.Tests` (`net10.0`) independent of heavy `.onnx` weights and DirectML native binaries.

---

### Step 1: Manifest, Model Fetcher, Checksum Locator & MachineProfile Versioning

**Files:**
- Create: `models/models.manifest.json`, `scripts/fetch-mask-model.ps1`
- Modify: `.gitignore` (`models/rvm_*.onnx`, `.pi/models/`), `src/OpenVJ.Host.Win/OpenVJ.Host.Win.csproj` (copy `models.manifest.json`)
- Create: `src/OpenVJ.Inference/MaskModelManifest.cs`, `src/OpenVJ.Inference/MaskModelLocator.cs`
- Modify: `src/OpenVJ.Inference/MachineProfile.cs` (add `ModelId` field, bump/invalidate legacy profiles missing matching `ModelId`)
- Update / Create tests: `tests/OpenVJ.Tests.Windows/Inference/MachineProfileTests.cs` & `tests/OpenVJ.Tests/Inference/MaskModelLocatorTests.cs`

**Changes:**
1. Create `scripts/fetch-mask-model.ps1` fetching official `PeterL1n/RobustVideoMatting` `v1.0.0` `rvm_mobilenetv3_fp32.onnx`, verify actual downloaded `byteSize` and `sha256`, print GPL-3.0 notice, and lock verified `byteSize` + `sha256` into `models/models.manifest.json` (`openvj.models/1`).
2. Implement pure `MaskModelManifest` JSON parser + `MaskModelLocator.Resolve(...)`:
   - `OPENVJ_MASK_MODEL` override allowed with explicit warning (`"[mask] using custom OPENVJ_MASK_MODEL without manifest SHA-256 verification"`).
   - Otherwise check `<BaseDir>/models/rvm_mobilenetv3_fp32.onnx` -> `%LocalAppData%/OpenVJ/models/rvm_mobilenetv3_fp32.onnx` with strict streaming `SHA-256` + `byteSize` check -> fallback `<BaseDir>/models/segmentation_standin.onnx`.
3. Extend `MachineProfile` with `string ModelId` (`TryLoad` returns `false` when `modelId` mismatches).

**Verification:**
- `dotnet test tests/OpenVJ.Tests -c Release --filter "FullyQualifiedName~MaskModelLocatorTests|FullyQualifiedName~ArchitectureTests" --nologo`
- `dotnet test tests/OpenVJ.Tests.Windows -c Release --filter "FullyQualifiedName~MachineProfileTests" --nologo`

---

### Step 2: Core Letterbox Geometry, Extended `IMaskSource`, and Zero-Alloc `MaskTransforms`

**Files:**
- Create: `src/OpenVJ.Core/Inference/MaskLetterbox.cs`
- Modify: `src/OpenVJ.Core/Inference/IMaskSource.cs` (add default-implemented `TrySubmit(..., int sourceWidth, int sourceHeight)` and `ResetState()`)
- Modify: `src/OpenVJ.Inference/MaskTransforms.cs` (keep `ToNchw`, add zero-alloc `ExtractContentMask(ReadOnlySpan<float> logits, int boxSize, in MaskContentRect rect, Span<byte> r8)`)
- Create / Modify tests: `tests/OpenVJ.Tests/Inference/MaskLetterboxTests.cs`, `tests/OpenVJ.Tests.Windows/Inference/MaskTransformsTests.cs`

**Changes:**
1. Implement pure `MaskLetterbox.ComputeContentRect(int srcWidth, int srcHeight, int boxSize)` returning `(PadX, PadY, ContentWidth, ContentHeight)` cleanly clamped to `[1, boxSize]`.
2. Add default-implemented `TrySubmit(..., int sourceWidth, int sourceHeight)` + `ResetState()` on `IMaskSource` so all existing test doubles (`FakeMaskSource`) remain compatible and HUD metrics semantics are untouched.
3. Add `MaskTransforms.ExtractContentMask` extracting active `ContentWidth x ContentHeight` R8 bytes with `NaN`-to-`0` fold and rounding without touching letterbox padding bars.

**Verification:**
- `dotnet test tests/OpenVJ.Tests -c Release --filter "FullyQualifiedName~MaskLetterboxTests|FullyQualifiedName~SingleSlotChannelTests|FullyQualifiedName~ArchitectureTests" --nologo`
- `dotnet test tests/OpenVJ.Tests.Windows -c Release --filter "FullyQualifiedName~MaskTransformsTests" --nologo`

---

### Step 3: EP Isolation, DirectML Parity Benchmark, and Zero-Alloc RVM `OrtMaskSource`

**Files:**
- Create: `src/OpenVJ.Inference/MaskExecutionProviderFactory.cs` (isolated `SessionOptions` builder: `DmlExecutionProvider` with `ORT_SEQUENTIAL` + `EnableMemoryPattern = false`, `CPUExecutionProvider`, clean seam for future CoreML FP16 disable option)
- Create: `src/OpenVJ.Inference/ModelContract.cs` (`Rvm` vs `SingleMask` detection via `session.InputMetadata`/`OutputMetadata`)
- Modify: `src/OpenVJ.Inference/EpBenchmark.cs` (accept `modelId`, benchmark with matching RVM/single contract, verify 3-frame `DirectML vs CPU` parity + Zero-NaN + Liveness guard before accepting `DmlExecutionProvider`)
- Modify: `src/OpenVJ.Inference/OrtMaskSource.cs`:
  - `ResetState()` via atomic `_resetRequested` flag + automatic reset on `ContentRect` change
  - One-time warmup with `[1, 1, 1, 1]` `r1i..r4i` to discover exact `r1o..r4o` shapes
  - Pre-allocated ping-pong banks `rBankA[4]` / `rBankB[4]`, `srcBuf`, `dsBuf = [1.0f]`, `phaBuf`, and dual `FixedBufferOnnxValue[]` bindings created once after warmup and disposed in `DisposeAsync()`
  - Zero-alloc steady-state `Infer(...)` using `session.Run(inputNames, inputs, outputNames, outputs)` and `Array.Clear` on full-shape banks for `ResetState()` (never reverting to `[1,1,1,1]`)

**Verification:**
- Download real `rvm_mobilenetv3_fp32.onnx` to `%LocalAppData%/OpenVJ/models/` using `scripts/fetch-mask-model.ps1` and verify SHA-256.
- Add & run `tests/OpenVJ.Tests.Windows/Inference/OrtMaskSourceRvmTests.cs`:
  - Warmup + 3-frame recurrent inference (`RVM`) on CPU & DirectML
  - Strict `DirectML vs CPU` numerical parity (`0` NaNs, `MAE <= 0.015f`, `<= 1.5%` pixel diff `> 0.08f`)
  - Static-shape `ResetState()` determinism test (post-reset output matches fresh session frame 0 bit-exact / within epsilon)
  - Stand-in fallback & missing/corrupt SHA-256 graceful degradation test
- Command: `dotnet test tests/OpenVJ.Tests.Windows -c Release --filter "FullyQualifiedName~OrtMaskSourceRvmTests|FullyQualifiedName~MachineProfileTests" --nologo`

---

### Step 4: GPU Letterbox Capture, Rectangular `UploadMask`, `uMaskSize` SkSL & RenderLoop Wiring

**Files:**
- Modify: `src/OpenVJ.Platform.Contract/IEngineRenderBackend.cs` (add `void UploadMask(ReadOnlySpan<byte> r8, int width, int height);` + keep existing square overload)
- Modify: `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs`:
  - `CaptureRgb256`: draw source into `MaskLetterbox.ComputeContentRect(...)` using `SKBlendMode.SrcOver` over `SKColors.Black`
  - `EnsureMaskSlot(int width, int height)`: call `MarkWritten(previous)` + `previous.Dispose()` cleanly on size change
  - `UploadMask(ReadOnlySpan<byte> r8, int width, int height)`
- Modify: `src/OpenVJ.Effects/SkSlEffect.cs` (add `MaskSizeId = "uMaskSize"`, auto-populated from `render.GetMaskTexture()` only when effect declares `uMaskSize`)
- Modify: `src/OpenVJ.Effects/Catalog/MaskKeyEffects.cs` (`fx.cutout` and `fx.bg_replace` declare `uMaskSize` and sample `clamp(p / max(uResolution, 1) * uMaskSize, 0.5, max(uMaskSize - 0.5, 0.5))`)
- Modify: `src/OpenVJ.Platform.Win/WindowsPlatformRig.cs`, `src/OpenVJ.Desktop/Rendering/RenderLoop.cs`, `src/OpenVJ.Desktop/Rendering/ViewportSession.cs`:
  - Resolve model via `MaskModelLocator` in `WindowsPlatformRig.CreateMaskSource()` and pass active model label into diagnostics
  - In `RenderLoop`: pass `CurrentInputTexture.Width, CurrentInputTexture.Height` to `_mask.TrySubmit(...)`, handle `mask.Width x mask.Height` in `UploadMask`, call `_mask.ResetState()` on source/file swap, `RebuildTargets()`, `Enabled: false -> true`, `StepOffline` frame `0` (before `AwaitMaskFrame(0)`) & offline exit, and enforce offline `interval = 1`
- Modify existing `FakeBackend`s in `tests/OpenVJ.Tests/Rendering/*` (`UploadMask(ReadOnlySpan<byte> r8, int width, int height)`) and `tests/OpenVJ.Tests.Windows/Effects/GeneratorMaskCatalogTests.cs` (`uMaskSize`)

**Verification:**
- `dotnet test tests/OpenVJ.Tests -c Release --nologo`
- `dotnet test tests/OpenVJ.Tests.Windows -c Release --filter "FullyQualifiedName~GeneratorMaskCatalog|FullyQualifiedName~EffectGolden|FullyQualifiedName~ResolutionContract" --nologo`

---

### Step 5: Portrait Fixture Quality Tests, Alignment Verification & Full Regression Gate

**Files:**
- Add deterministic lightweight (~20–30 KB) public-domain/CC0 portrait fixture: `tests/OpenVJ.Tests.Windows/Assets/portrait_test.jpg`
- Create: `tests/OpenVJ.Tests.Windows/Inference/Track4MaskQualityTests.cs`:
  - End-to-end quality test on `portrait_test.jpg`: foreground torso/head center `mean(alpha) >= 0.80`, outer background `mean(alpha) <= 0.15`, non-empty soft transition edge band (`0 < alpha < 255`)
  - Exact spatial alignment test of `CaptureRgb256` -> `RVM` -> `UploadMask` -> `fx.cutout` & `fx.bg_replace` on both `16:9` (`320x180`) and `9:16` (`180x320`) canvases (zero black-bar bleed, person mask centered on subject)
- Update `docs/project-audit-2026-11-29.md` §13 / verification notes once measured

**Verification:**
- Full build: `dotnet build OpenVJ.sln -c Release --nologo`
- Full suites (Debug & Release): `OpenVJ.Tests` & `OpenVJ.Tests.Windows`
- Live Release run (`OpenVJ.Host.Win` with `OPENVJ_METRICS_STDOUT=1` + `fx.cutout` / `fx.bg_replace` + `rvm_mobilenetv3_fp32.onnx`): verify real `maskProvider`, `mask Hz`, `MaskAgeMs`, `MaskDroppedFrames`, and `AllocBytesPerFrame < 2048 B/frame`.
