# Group B item 10 — spec actualization

**Status:** DONE 2026-11-30 (`a0b8714`, 652 tests). The spec now matches the shipped Windows stack, schema,
catalog, monitor output, AAC track and HUD extras; two non-blocking follow-ups are recorded in the seams plan.

**Source:** [`2026-11-29-platform-seams.md`](2026-11-29-platform-seams.md) → "Phase 1 remainder", group B
item 10. `docs/spec-v2.2.md` predates the shipped Windows MVP: it says `scene/2`, SkiaSharp 3.x /
`GRContext` over Metal/D3D11, 25 effects, and a HUD/record section without the monitor output or the AAC
track. AGENTS.md is already current; the spec must stop describing a system that does not exist.

## Constraints

- Targeted edits only: do not rewrite sections, change budgets/DoD numbers, or touch macOS/future-phase
  designs except where they state a current-platform fact that is now wrong.
- Keep the Russian language and the document's style.
- The spec remains the design authority: describe what ships in Phase 1 **and** keep future requirements
  (the missing HUD DoD fields stay requirements; they are not deleted to match the code).
- No code changes except one doc comment.

## Task 1 — Actualize the spec and the serializer comment

**Files:** `docs/spec-v2.2.md`, `src/OpenVJ.Core/Presets/ScenePresetSerializer.cs` (doc comment only).

Apply these facts, each at its existing section (grep for the stale text first; line numbers are approximate):

1. **Schema `scene/3`.** §11.3 and the control-bindings text say `OpenVJ.scene/2`; the shipped serializer
   writes `OpenVJ.scene/3` and migrates `scene/2`. Update the current-format statements to `scene/3` (keep
   `scene/2` only as the migrated older version). Fix `ScenePresetSerializer`'s doc comment, which currently
   says it writes `scene/2`.
2. **Render stack.** The tech table row (~line 125) and the phase-0 checklist (~lines 943, 961) say
   "SkiaSharp 3.x" and "GRContext over Metal/D3D11". State the shipped Windows stack: SkiaSharp 4.157 +
   SkSL behind `IRenderBackend`; `GRContext` runs on the swapchain's D3D12 device
   (SkiaSharp.Direct3D.Vortice), with a D3D11on12 bridge for capture/encode; the macOS Metal backend is not
   implemented yet (keep it as the future half).
3. **Effect catalog.** §7.4 says 25 effects; the shipped catalog is 25 effects + `core.merge` = 26 effect
   ids (`fx.*`, `gen.*`, `core.*`). Update the section title/body to "25 эффектов + базовый композитор
   (`core.merge`)" or the closest accurate phrasing; do not rename effects.
4. **HUD §15.1.** Keep the DoD fields (fps, p95, mask latency/age, dropped frames per source, allocations,
   event→pixel). Add the fields the shipped HUD actually shows: stress-chain issue ms, audio peak, the
   auto-degrade label, and the active monitor display index. One or two sentences, in the existing style.
5. **Record/offline §10.2/§10.3.** Document the AAC audio track: live takes tap the same WASAPI loopback
   the analyzer hears (stereo int16 PCM at the device rate, AAC-LC ~192 kbps, wall-clock timestamps);
   offline renders decode the source file's own audio track and stamp it on the frame timeline; a missing
   encoder/loopback/audio track degrades to a video-only MP4; the zero-copy hardware muxer carries both
   streams, and offline passes use the frame-exact CPU writer. Note that playback/monitor audio is not part
   of Phase 1 (no loopback feedback path).
6. **Monitor output.** Add to §10.2 (or the output section): a second borderless, topmost, non-activating
   swapchain over the shared D3D12 device/queue, per-bank `monitor` setting (0 = off, 1..8 = 1-based display
   index), letterboxed to the display, preview vsync paces while the monitor presents with sync interval 0,
   device loss disables the monitor only.
7. **Version header:** add one changelog line in the existing header style, e.g.
   "**Изменения 2.3 (2026-11-30):** актуализация под Windows MVP — `scene/3`, SkiaSharp 4.157/D3D12,
   монитор-выход, AAC-дорожка записи/рендера." (Match the header's actual format; do not restyle it.)

Do not add a new phase, do not mark unimplemented features as done (vcam/Android/MIDI Clock/plugin SDK stay
future), and do not delete the macOS design.

**Gates:**
1. `dotnet build OpenVJ.sln` — 0 errors (comment-only code change).
2. `dotnet test OpenVJ.sln` once — all green (the then-current baseline; 616 before the golden item's tests).
3. `git diff --stat` shows only the two files; re-read the edited passages for factual accuracy against
   `AGENTS.md` and the code named in them.
Commit with a Conventional Commit + trailer; no push.

## Out of scope

The missing HUD fields themselves (group B item 8), target-hardware runs (items 5-7), CI (item 11), any
rewrite of the architecture or budgets.
