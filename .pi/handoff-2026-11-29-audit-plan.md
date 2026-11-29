# OpenVJ handoff — audit + plan continuation (2026-11-29)

> **Status update (2026-11-30, platform seams Tasks 1–6):** last code commit `dac4e15` (+ this docs update),
> tree clean, not pushed. **P1-04 is done** in `90cdb06` (+ docs `65967aa`): zero-copy hardware H.264 via a
> shared D3D11 texture with `IDXGIKeyedMutex` and an MF hardware MFT, CPU readback kept as the explicit
> fallback; implementation details and driver facts are in `.pi/handoff-2026-11-29.md`. **Platform seams:**
> Tasks 1–6 are done and verified (`b541472`, `788121a`, `3ee33b5`, `6eb67e3`, `6470ee7`, `dac4e15`) —
> 557/557 tests, desktop is a `net10.0` library and `OpenVJ.Host.Win` is the only executable. **Next: Task 7
> (split core/Windows test projects + Ubuntu core-test job).** The plan
> `docs/superpowers/plans/2026-11-29-platform-seams.md` carries per-task results, deviations and the Execution
> log; read it plus the section at the bottom of this file. Items 3–5 remain unchanged. Subagents work again
> after the model switch to DeepSeek V4.1 Flash; probe with one cheap agent before a large fan-out.

Repo: `E:\OtherProjects\OpenVJ`, branch `feat/phase1-mvp`, HEAD `ffd4ad5` at the time this plan was written
(superseded — see the status block above for the current state). Working tree clean. Not pushed
(AGENTS.md: push only on explicit user confirmation).

## What the next session is for

Continue **part 2 of the audit** (the remaining `docs/project-audit-2026-11-29.md` §9 items below), then the
output-settings plan's second part (monitor + audio) only if the user asks. Order matters: audit part 2 was the
original task and predates the output-node settings work. Do not start macOS fully before the platform seams and
P1-04 unless the user explicitly reprioritizes.

## Audit part 2 (P1-04 done; items 2–5 not started; from the same audit's §9)

Part 1 of the audit (defects P0-01/P1-02/P1-03 + P2-05..P2-08, docs) is done — see §12 of the audit and the
commit list at the bottom. What remains:

1. **P1-04 — zero-copy hardware encode — DONE (`90cdb06`).** The record path no longer reads back:
   `H264HardwareEncoder` uses a shared D3D11 texture with `IDXGIKeyedMutex` and a hardware H.264 MFT,
   muxed through the MPEG-4 media sink. `MfH264SinkWriter` + `ReadbackEncoderSurface` remain the explicit
   fallback. Live 5 s: 536/536 frames, 13.5 Mbps. Frame-budget measurement of the hardware encode is still
   open (add to the follow-ups in `.pi/handoff-2026-11-29.md`).
2. **Platform seams (§4.1–§4.5)** before a macOS port: `IRenderHost`/`IPlatformSwapchain`, `ICaptureRig` (platform
   frame pool), `IVideoEncoder`, `IAudioCapture`, `IMidiAdapter`. Base abstractions already exist
   (`IVideoSource`, `IMidiIn`, `IRenderBackend`/`IRenderContext`); `ViewportSession`/`RenderLoop` currently bind
   Windows concrete types, and `OpenVJ.Inference` is DirectML-only with Windows apartment usage; tests target
   `net10.0-windows`. Audit §4 has the file list.
3. **Spec actualization (§5 / §9 item 8)** — `docs/spec-v2.2.md` still says scene/2, SkiaSharp 3.x/GRContext,
   and has no modular control-graph section, while the code ships scene/3 and the D3D12/D3D11on12 stack. AGENTS.md
   was updated (`58c82af`); the spec itself needs a decision on how to document the engine/control graph.
4. **Split time model (§4.3)** — transport/degradation use `TimeProvider`, render/offline timeline uses
   `Stopwatch`/`Thread.Sleep`/wall clock (`RenderLoop.cs`, `ViewportSession.cs`); invariant 9 and deterministic
   offline tests suffer. Not yet in §9's numbered list but flagged by the audit.
5. **§6 / §9 item 11** — macOS, Android companion, vcam COM proxy are unimplemented; currently out of scope until
   1–2 are done.

## State of the audit

Authoritative artifact: `docs/project-audit-2026-11-29.md` (tracked). §9 is the priority list; §12 records what
was fixed on this branch with commit hashes. Fixed this session (all verified by build + tests):

- P0-01 control edges lost on param/bypass/no-output insert — `84684ef`.
- P1-02 deck-scoped feedback history + release on sleep — `eea7c2e`.
- P1-03 teardown under a live render thread — `9be4eab`.
- P2-05 offline mask frame-exact — `48b1bdf`.
- P2-06 async session init (UI freeze) — `133e122`; **this caused the 1×1-viewport regression** fixed in `dc44c8c`
  (see below).
- P2-07 opaque `GpuTextureRef` + arch test — `0d7a9d7`.
- P2-08 NativeAOT ILCompiler/runtime-pack pin 10.0.14 (NU1903 gone) — `4748258`.
- Docs actualization (`AGENTS.md`, audit status table, `specs/`) — `58c82af`, `335f78c`, `2d7bee4`.

Remaining audit work (P1-04 hardware encode, platform seams/macOS, spec actualization, split time model) is
broken down in "Audit part 2" below.

## UI fixes landed after the audit (user-reported, all live-verified where stated)

- Canvas: unbounded node coordinates (negative space allowed; drag/drop/layout clamps removed) — `cba68f5`.
- Canvas auto-camera: only real pan/zoom disables auto-fit — `bdc3be5`; temporary `LayoutOrigin` headroom removed
  by `cba68f5`.
- Camera-less synthetic source: replaced strobing sawtooth/counter bar with a calm slow sine band — `9514f1c`.
- `gen.gradient`: linear/conic use a mirrored (triangle) ramp, no 1→0 seam — `3908aac`.
- Effect palette: category chips (Все/Генераторы/Глитч/Feedback/Стилизация/Маска/Сборка) — `b8683c2`.
- Plasma fallback removed: empty/unwired graph clears to dark; sticky `_sceneBroken` reset on scene/preset/edit —
  `2f8e420`.
- `gen.noise`: precision-safe hash + default scale 8 — `bea3890`. NOTE: the "Noise renders as flat gradient"
  report was actually the 1×1 target below; this is still a harmless robustness improvement.
- **Root cause of the long "jumping/flat/white preview" chain**: `dc44c8c`. `ViewportHost` is created before the
  first layout pass (Ready carries 1×1); with the async session init the layout resize arrived while `_session`
  was null and was dropped, so the engine rendered every frame into a 1×1 swapchain stretched over the viewport.
  Fix: `ViewportHost.PixelSize` read after session assignment + `RequestResize`. When debugging preview size
  issues always check `OPENVJ_PROBE` `out (WxH)` first.

## Output node settings (approved plan: part 1 done, part 2 pending)

Plan: `C:\Users\vlads\.claude\plans\robust-seeking-glacier.md` (approved). Decisions: **per-bank** settings,
stored in the Output node's params; editable via the card's ⚙; banks are already editable in place and saved by
the existing preset Save/Open.

Part 1 of the plan — resolution + FPS — is implemented: `099f004` (Core `OutputNodeCatalog` + inspector +
command/bank path) and `ffd4ad5` (render at the bank's output size, FPS cap, recording uses the output size).
Live-verified: 720p/30 with a 1166×758 viewport → probe `out (1280x720)`, ~30 fps; Auto → `out (1166x758)`.

Part 2 of the plan — monitor output + audio — is **not started**: it was marked out of scope for the first
iteration in the approved plan, and a detailed plan for it does not exist yet.

Deliberately deferred = **part 2 of the approved plan** (needs its own detailed plan before coding):
- **Monitor output** (phase 2). Known constraints from recon:
  - `D3D12Swapchain` creates its own factory/device/queue/fence per instance; a program-output swapchain must
    share the existing device/queue (add a constructor variant that takes them), while `SkiaRenderBackend` today
    wraps one swapchain's backbuffers only — decide whether to extend the backend to wrap/present two swapchains or
    create a second backend/GRContext on the same device.
  - Need a borderless fullscreen output window (Avalonia `Window` or a raw `ViewportHost`-style HWND) placed on the
    chosen display; monitor enumeration via Avalonia 12.0.5 `TopLevel.Screens.All` (`Screen.Bounds`,
    `WorkingArea`, `IsPrimary`, `DisplayName`; `Screens.Changed` for hot-plug).
  - Settings: add a `monitor` enum to `OutputNodeCatalog` (0 = viewport, 1..N = displays; index-based, resolve at
    apply time with fallback). Per-bank persistence already works through node params.
  - Present path: `RenderLoop` currently calls `_backend.Present(frame, OutputTargets.Preview)`; extend it to also
    present to the monitor swapchain, including occlusion/device-lost/suspension handling and mixed refresh rates.
- **Audio** (phase 3). Product semantics must be chosen first: monitor/playback output (hear the source) vs an
  audio track in the recording/offline render, vs both. Current state: `WasapiLoopbackSource` is capture-only
  (feeds `SpectrumAnalyzer`); `MfH264SinkWriter` has one video stream (no audio mux); `MfVideoFileSource` decodes
  video only, so even playback needs an audio-decode path. Expected pieces: WASAPI render client (shared mode),
  MF SinkWriter audio stream (AAC) + timestamps/sync, offline audio from the source file (spec §10.2/§10.3).
  This is a subsystem, not a settings field — plan before coding.

Known caveats of the current slice: resolution changes during a recording apply to the next take; output settings
follow the **edit deck's bank** (during a crossfade the edited bank's settings are what apply); `StartRecording`
throws "Выход ещё не готов" if started before the first frame.

## Test/build state

- `dotnet build OpenVJ.sln` — 0 errors, 0 NU1903.
- `dotnet test OpenVJ.sln` — **507 passed**. One isolated flaky run was observed once during a busy live run;
  three consecutive reruns were green. Watch for it if CI flakes.
- Live smoke: 144 fps default, DirectML mask 1481 Hz; `OPENVJ_PROBE=1` and `OPENVJ_METRICS_STDOUT=1` are the
  cheapest end-to-end checks. Verification commands in AGENTS.md.

## Environment / tooling notes

- Subagents are currently unusable: every `Explore`/`general-purpose`/`Plan` launch failed with
  `API Error: 400 ... model sent to the API: muse-spark-1.3-contributor` (`Model is unavailable`), at both `max`
  and `xhigh` effort. The user asked to retry deepseek-v4.1-flash profiles but the Agent tool only exposes
  sonnet/opus/haiku/fable overrides; if the provider recovers, retry before doing broad recon by hand.
- Ponytail mode is active (`full`): smallest complete change, tests for non-trivial logic, short honest footer.
- `.pi/active-task.md` / `TASK_STATE.md` are local task state, not the audit. Do not trust `.pi` handoffs for
  current state — they are stale snapshots.

## Suggested skills for the next agent

Call the `Skill` tool with these before acting:

- `superpowers:verification-before-completion` — before any "done/fixed/passing" claim; re-run build + tests and
  quote the output.
- `superpowers:writing-plans` — if the next step is designing the remaining work (P1-04, monitor/audio phases,
  spec actualization).
- `superpowers:executing-plans` — if a plan already exists and is being executed in-session.
- `superpowers:systematic-debugging` — for any new defect report before proposing a fix (the 1×1 target saga is a
  case study: measure `OPENVJ_PROBE` first, don't patch symptoms).
- `superpowers:test-driven-development` — for each new fix/feature slice.
- `ponytail:ponytail-audit` — if the user asks for another audit pass rather than fixes.
- `mattpocock-skills:handoff` — when this session hands off again.

## Pointers

- Audit + status: `docs/project-audit-2026-11-29.md`.
- Approved output-settings plan: `C:\Users\vlads\.claude\plans\robust-seeking-glacier.md`.
- Project rules/invariants: `AGENTS.md`; design spec: `docs/spec-v2.2.md` (not yet updated for scene/3/control
  graph/current Windows stack).
- Audit companions: `specs/tech-architecture/tech-stack.md`, `specs/IMPACT_LATEST.md`.
- Recent commits: `ffd4ad5`, `099f004`, `dc44c8c`, `bea3890`, `2f8e420`, `b8683c2`, `3908aac`, `9514f1c`,
  `cba68f5`, `bdc3be5`, `5bcb813`, plus the audit fixes listed above.

## Session 2026-11-29 (later): modulation slider visuals + floating inspector (done)

Landed on `feat/phase1-mvp`, commits `cebddfc`..`a99dbff` (9, not pushed):
- Shared `RandomShape`; per-port control telemetry on `FrameMetrics.ControlPortLevels`;
  pure `ModulationMath`; custom `ParamSlider` + `RouteScope`; inspector band/marker/scope;
  the inspector is now an owned floating window (320–560 × 320–760, hides instead of closing,
  floats above the native viewport HWND); design + plan under `docs/superpowers/`.
- Verified: `dotnet build OpenVJ.sln` 0 errors, `dotnet test OpenVJ.sln` 546 passed; live:
  Dither Palette Size shows the 0.50–1.00 band, moving marker and the Sine scope with the
  modifier window above the preview. Temp verification hooks reverted.
- Known minors: inspector per-tick list/array allocations; `RouteScope` per-render geometry;
  frequency text stale when the source params change in another inspector; the 320 px live
  layout was validated in the HTML mockup but not in the running app.
- Close-path fix (`717afe1`): a hidden owned inspector kept the process alive under
  `OnLastWindowClose` (`OwnerWindowOnly` alone did not close the hidden window). App now uses
  `ShutdownMode.OnMainWindowClose` and closes the inspector in `MainWindow.OnClosing`; verified
  with the inspector opened → hidden → main window closed: exit code 0.
- UX copy pass (`64481e6`): route "Окно" → «Диапазон», "Ремап" → «Кривая», tooltips, handles
  never cross, pass-through pair reads «весь сигнал».

## Tech debt / backlog requested by the user (2026-11-29)

1. **Canvas insertion must not auto-connect unless dropped onto a cable.** Today
   `NodeCanvas.OnDrop` falls back to `NodeCanvasViewModel.AddEffect` → `SceneEdit.InsertBeforeOutput`,
   so a palette effect dropped on empty canvas is wired in before the output. Desired: a canvas drop
   creates a standalone node; only `DropEffectOnEdge` (snapped to a cable within 18 px) splices the
   node into that cable. Decide the palette **click** (no coordinates) separately — it can keep the
   convenience insert-before-output. Add a cable drop preview and a regression test for both paths.

2. **Dedicated math nodes: add, subtract, multiply, divide.** `ctrl.math` is one multi-op node
   (Multiply/Add/Subtract/Min/Max/Remap/Invert/Clamp with in/out ranges and const B). The user wants
   four separate, thoughtfully designed nodes. Decide before coding: two scalar inputs `A`/`B` plus a
   constant fallback when `B` is unwired; zero-division policy (0 output vs invalid/pass-through);
   finite/clamp rules; port titles; defaults; ids (`ctrl.math.add` / `.sub` / `.mul` / `.div`);
   whether the existing `ctrl.math` stays for remap/mix or is migrated; palette grouping; tests for
   each op and for unwired/NaN inputs; preset migration if ids change.

## Next session: platform seams Task 4

Tasks 1–3 are closed. The next task is **Task 4 — video encoder seam**. The implementation plan is
committed at `docs/superpowers/plans/2026-11-29-platform-seams.md`; read its Task 4 section plus the
per-task results and the Execution log before touching code. This section is the start bookkeeping; the
plan is authoritative for interfaces and steps.

**Read order:** `AGENTS.md` → `docs/project-audit-2026-11-29.md` §4, §9, §12 → this file →
`docs/superpowers/plans/2026-11-29-platform-seams.md` → `.pi/handoff-2026-11-29.md` (P1-04 facts).

**State:** branch `feat/phase1-mvp`; last code commit `dac4e15` (this docs update sits on top), tree clean,
not pushed. Debug build green; **557/557 tests**. Tasks 1–6 live-verified: host launch 144 fps, resize keeps
144 fps, clean close exit 0; import `copied=3 failure=none`; offline render A/B `frames=239 written=239
sinks=240 error=none` on `.pi/media/testclip.mp4`; 5 s hardware record 419 pulled / 418 written /
`finalize=ok`; 3 s host record `finalize=ok`.

**Plan tasks, in order (each ends with build + tests + a commit):**

1. [x] `b541472` — `OpenVJ.Platform.Contract` + `IRenderHost` / `IEngineRenderBackend`; RenderLoop,
   SceneRenderer, StressChain on the interfaces; two architecture guards.
2. [x] `788121a` — renderer moved to `OpenVJ.Platform.Win/Rendering`; five files, not two (the backend owns
   `CompiledSkShader`, `HistoryRing`, `RenderFrameContext`); Platform.Win → Control; Desktop left Vortice only
   through the encoder MemberRef.
3. [x] `3ee33b5` — `ICaptureRig` + `WindowsCaptureRig`; temporary `Bridge` property and MF cast documented for
   Task 4/6.
4. [x] `6eb67e3` — `IVideoEncoder` + `WindowsVideoEncoder`: the whole record path (hardware + CPU fallback)
   left `ViewportSession`; the bridge/pointer handoff is deleted; the arch guard forbids all Vortice in
   Desktop; `RenderFileAsync` reports the active encoder's counters for both paths.
5. [x] `6470ee7` — `IAudioCapture` + `IMidiAdapter`: WASAPI and WinMM behind interfaces; diagnostics read the
   seam's `IsRunning`.
6. [x] `dac4e15` — `IPlatformRig`/`IPlatformRigFactory`/`IDisplayStateMonitor`/`IMediaPlayback`;
   `WindowsPlatformRig`; Desktop is a `net10.0` library; `OpenVJ.Host.Win` owns `Program`/manifest/Win32
   display hooks; the MF file type is gone from the shared shell.
7. [ ] **Next — test split + CI:** `tests/OpenVJ.Tests` becomes `net10.0` (Core/Contract/Effects/Audio/
   Control/Desktop), Windows-bound tests move to `tests/OpenVJ.Tests.Windows` (`net10.0-windows`, references
   Platform.Win/Inference/VCam), add `CoreTests_DoNotReferenceWindowsPlatforms` and the `ubuntu-latest`
   core-test job.

**Execution method:** subagents work again after the 2026-11-29 model switch to DeepSeek V4.1 Flash (a
`general-purpose` probe returned `OK`; a second agent reviewed the Task 2 diff and found two real guard
issues). Probe with one cheap agent before a large fan-out, and fall back to native work if a provider
outage returns. Do not start Task 7 before Task 6 is committed and green; the tasks deliberately keep the
tree shippable.

**First move (Task 7):** create `tests/OpenVJ.Tests.Windows` (`net10.0-windows`) and `git mv` every test the
grep list from the plan names (MF/Vortice/Windows.Win32/Platform.Win/Inference references, including the Task 2
note's golden/shader/history/present/mask/rig tests); make `tests/OpenVJ.Tests` `net10.0` without Inference/
Platform.Win/VCam; move the `Inference_ReferencesNeitherSkiaSharpNorAvalonia` guard into the Windows project;
add `CoreTests_DoNotReferenceWindowsPlatforms` and the Ubuntu core-test job. Verify with
`dotnet build OpenVJ.sln -c Release` + `dotnet test -c Release`, then a core-only run; the Ubuntu job stays
unverified until CI runs. Commit `test(platform): split core and Windows test projects`.

**Verification commands:**

```powershell
dotnet build OpenVJ.sln
dotnet test tests/OpenVJ.Tests --no-build
$env:OPENVJ_METRICS_STDOUT = "1"; $env:OPENVJ_NO_MIDI = "1"; dotnet run --project src/OpenVJ.Desktop  # 10 s

# Task 4 also needs the P1-04 checks from .pi/handoff-2026-11-29.md:
$env:OPENVJ_HW_ENCODE_TEST = "1"
dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~HardwareEncodeIntegrationTests"
$env:OPENVJ_RECORD_SECONDS = "5"; $env:OPENVJ_NO_MIDI = "1"; dotnet run --project src/OpenVJ.Desktop
$env:OPENVJ_RENDER_FILE = ".pi\media\testclip.mp4"; dotnet run --project src/OpenVJ.Desktop
```

After Task 6 launch `dotnet run --project src/OpenVJ.Host.Win` and verify resize, record, file
import/render and clean window close.

**Out of scope for this plan:** §4.3 split time model, §4.4 inference EP portability, macOS host,
Android, vcam COM proxy, monitor/audio output part 2 — separate plans. Do not push; the owner confirms
pushes explicitly.

See "Audit part 2" above and `.pi/handoff-2026-11-29.md` for the P1-04 implementation facts and exact
verification commands.
