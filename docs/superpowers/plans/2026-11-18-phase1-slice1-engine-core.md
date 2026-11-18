# Phase 1 / Slice 1 — Scene DAG engine core, effect catalog, presets

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Execute the agreed scene DAG on the frame path (topological order, cycle rejection, history ring, `core.merge`), ship the 25-effect MVP catalog with declared params, and round-trip scenes as versioned `scene/2` JSON.

**Architecture:** `OpenVJ.Core` owns the scene model, the compiler (graph → flat immutable `ExecutionPlan`) and the scheduler that drives `IRenderContext`. `OpenVJ.Effects` owns the catalog as pure declarations (`SkSlEffect` = SkSL string + `EffectParam[]`), compiled through `IEffectHost` and drawn through `IRenderContext.DrawPass`. `OpenVJ.Desktop` implements the new context operations over the existing `SkiaRenderBackend` (history ring, merge, pass bind) and drives the scheduler from `RenderLoop`. Core/Contract/Effects stay Skia-free — the architecture test enforces it.

**Tech Stack:** .NET 10, SkiaSharp 4.157 (SkSL runtime effects), xUnit, `System.TimeProvider`.

**Spec:** `docs/spec-v2.2.md` §6 (frame pipeline), §7.1–7.5 (scene model, contracts, catalog), §14 (versioning). Handoff context: `.pi/handoff-phase1.md`.

## Global Constraints

- `OpenVJ.Core`, `OpenVJ.Plugin.Contract`, `OpenVJ.Effects` never reference SkiaSharp/Avalonia/platform packages (architecture test — do not relax it).
- No CPU pixel copies on the frame path. The only sanctioned readback is the existing 256×256 mask downscale.
- All timing through `System.TimeProvider`; tests use `FakeTimeProvider`.
- English code, English comments, signal-only comments (contract/invariant/non-obvious why — never narration).
- Every added contract member carries the `NOT ABI-final` comment line (Phase-3 `abiVersion: 1` freeze).
- Degrade, never fail: a missing source, an unbound port, a disabled node or a resize must never throw out of the frame loop.
- Params default to the range `0..1` unless the declaration says otherwise; the engine clamps into `[Min, Max]`.
- Every project-scoped verification command in this plan runs from the repo root.

## Review Focus

Inputs/conditions the spec implies but names no test for. Each one has a test pinned in the owning task below.

1. **A cycle** in the graph — a reasonable user connects "Выход 1" back into an effect. Must be rejected at compile time with the cycle path, never a stack overflow or a hang.
2. **A partially wired merge** (port 2 empty, or only one port wired) — the frame must still render (identity of the wired port), not black and not a throw.
3. **A bypassed node** (`enabled=false`) — its input must pass through unchanged, not black and not skip downstream wiring.
4. **A source that disappears mid-session** (camera unplugged) — the frame keeps rendering with the last usable texture/black, never throws.
5. **A ring that holds textures of a previous frame size** (viewport resize with feedback nodes) — history reads must be size-safe: reset the ring on resize rather than sampling a stale-size texture.

---

### Task 0: Contract additives (Main executor, no subagent)

**Files:**
- Create: `src/OpenVJ.Plugin.Contract/ParamValue.cs`
- Modify: `src/OpenVJ.Plugin.Contract/EffectParam.cs` (add `AutoDriven`)
- Modify: `src/OpenVJ.Plugin.Contract/IEffectInstance.cs` (add `SetParams`)
- Modify: `src/OpenVJ.Plugin.Contract/IRenderContext.cs` (add `DrawPass`, `Merge`)
- Modify: `src/OpenVJ.Plugin.Contract/IEffectHost.cs` (add `CompileShader`)
- Modify: `src/OpenVJ.Effects/GenPlasmaEffect.cs`, `src/OpenVJ.Effects/PassEffects.cs` (implement `SetParams` as a no-op with a why-comment)
- Modify: `src/OpenVJ.Desktop/Rendering/EffectHost.cs` (implement `CompileShader`)

**Interfaces (Produced — every later task relies on these exact signatures):**

```csharp
// Plugin.Contract
public readonly record struct ParamValue(float X, float Y = 0f, float Z = 0f, float W = 0f)
{
    public static ParamValue Of(float x);
    public static implicit operator ParamValue(float x);
}

public sealed record EffectParam(
    string Id, ParamType Type, string Title, object Default,
    float Min = 0f, float Max = 1f, float Step = 0.01f, bool AutoDriven = false);

public interface IEffectInstance : IDisposable
{
    void SetParams(ReadOnlySpan<ParamValue> values); // declaration order of IEffect.Params
    void Initialize(in FrameInfo frame);
    void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst);
    int HistoryFramesRequired { get; }
    bool RequiresPersonMask { get; }
}

public interface IRenderContext
{
    GpuTextureRef GetHistoryFrame(int framesAgo);
    GpuTextureRef GetMaskTexture();
    GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8);
    ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout);
    void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock);
    void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock);
    void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal);
    void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity, bool swapInputs);
}

public interface IEffectHost
{
    string ResolveAssetPath(string relativePath);
    void Log(string message);
    bool SupportsShaderLanguage(ShaderLanguage language);
    ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout);
}
```

**Semantics every task must honour:**
- `ParamValue` slots by `ParamType`: `Float`/`Toggle`/`Enum` → `X`; `Vec2` → `X,Y`; `Vec3` → `X,Y,Z`; `Color` → `X,Y,Z,W`; `Texture`/`Curve` → ignored (no uniform).
- `AutoDriven` params are engine-written each frame: id `uTime` → `ctx.TimeSeconds`, id `uFrame` → `ctx.FrameIndex`. The UI never shows them.
- `Merge`: textual order of `inputs` is port order 1..N. `swapInputs` reverses it. Port 1 is written flat (replace), ports 2..N blend with `blend` at `opacity`. One input = plain blit; zero inputs = leave `target` untouched.
- `DrawPass` binds `source` to the shader child named `srcTex` and draws over the whole `destination`.

- [ ] Write the contract edits above; make both existing `IEffectInstance` implementations compile (`SetParams` no-op with a why-comment).
- [ ] Verify: `dotnet build src/OpenVJ.Core` and `dotnet test tests/OpenVJ.Tests` still green (49/49).

---

### Task 1: Core scene model + compiler + scheduler

**Files:**
- Create: `src/OpenVJ.Core/Scene/NodeKind.cs`, `SceneNode.cs`, `SceneEdge.cs`, `SceneGraph.cs`, `SceneValidationException.cs`, `EffectRegistry.cs`, `ISourceFrameProvider.cs`, `ExecutionPlan.cs`, `SceneCompiler.cs`, `GraphScheduler.cs`, `ParamLayout.cs`
- Test: `tests/OpenVJ.Tests/Scene/SceneGraphTests.cs`, `SceneCompilerTests.cs`, `GraphSchedulerTests.cs`, `ParamLayoutTests.cs`

**Consumes:** Task 0 contracts (`ParamValue`, `EffectParam.AutoDriven`, `IEffectInstance.SetParams`, `IRenderContext.Merge/DrawPass/RentTempTexture`).

**Produces:**

```csharp
namespace OpenVJ.Core.Scene;

public enum NodeKind { Source, Effect, Merge, Output }

public sealed record SceneNode(string InstanceId, NodeKind Kind, string EffectId, bool Enabled,
    IReadOnlyDictionary<string, ParamValue> Params);

public readonly record struct SceneEdge(string FromInstanceId, string ToInstanceId, int ToPort);

public sealed class SceneValidationException : Exception
{
    public IReadOnlyList<string> CyclePath { get; }  // empty unless the failure is a cycle
}

public sealed class SceneGraph
{
    public static SceneGraph Empty { get; }
    public static SceneGraph Create(IEnumerable<SceneNode> nodes, IEnumerable<SceneEdge> edges); // throws SceneValidationException
    public IReadOnlyList<SceneNode> Nodes { get; }
    public IReadOnlyList<SceneEdge> Edges { get; }
}

public sealed class EffectRegistry
{
    public void Register(IEffect effect);                       // duplicate id => ArgumentException
    public bool TryGet(string effectId, out IEffect effect);     // [Query]
    public IReadOnlyList<IEffect> All { get; }
}

public interface ISourceFrameProvider
{
    bool TryGetSource(string sourceId, out GpuTextureRef texture);   // [Query]
}

public readonly record struct PlanStep(
    int NodeIndex,
    NodeKind Kind,
    string InstanceId,
    string EffectId,
    bool Enabled,
    int[] InputSteps,        // PlanStep index per port, -1 for an unbound port
    int OutputSlot,          // index into ExecutionPlan.TextureSlots, -1 for the terminal output
    bool RequiresPersonMask,
    int HistoryFramesRequired);

public sealed class ExecutionPlan
{
    public IReadOnlyList<PlanStep> Steps { get; }
    public int TerminalSlot { get; }                    // slot index holding the graph output
    public bool RequiresPersonMask { get; }
    public int HistoryFramesRequired { get; }
    public int SlotCount { get; }                       // number of intermediate textures the frame needs
}

public sealed class SceneCompiler
{
    public SceneCompiler(EffectRegistry registry, IEffectHost host);
    public ExecutionPlan Compile(SceneGraph graph);      // [Query] throws SceneValidationException
}

public sealed class GraphScheduler : IDisposable
{
    public GraphScheduler(SceneCompiler compiler);
    public void Apply(SceneGraph graph);                                     // [Command] compile + rebuild instances
    public GpuTextureRef Execute(in FrameContext ctx, IRenderContext render, ISourceFrameProvider sources);
    public ExecutionPlan Plan { get; }
}
```

**Rules the executor implements:**
- `SceneGraph.Create` validates: unique `InstanceId`; every edge endpoint exists; `ToPort >= 0`; ports unique per target; merge nodes allow ports `0..3`, every other kind only `0`; no cycle (Kahn; on failure build the path from the remaining nodes and throw `SceneValidationException` with `CyclePath`). At least one `Output` node is NOT required by `Create` (an empty scene is legal) — the compiler rejects a graph with no output.
- `SceneCompiler.Compile` runs a stable topological order (Kahn over node index, ascending, so the same graph always yields the same plan), assigns one output slot per non-terminal node, and sets `TerminalSlot` to the single `Output` node's input step output. Two `Output` nodes: the first by node order wins, the rest are wired but ignored (documented in a comment).
- Slot reuse: `SlotCount` = max simultaneously-live slots, computed from `lastConsumer` indices (spec §6.2.3). Executor may keep it simple but the number must be computed, not `Steps.Count`.
- `GraphScheduler.Execute` allocates `SlotCount` textures through `render.RentTempTexture(width, height)` using the plan's output size (`FrameInfo` from the first source texture), runs each step in plan order:
  - `Source`: `sources.TryGetSource(effectId: "src.camera.1" | "src.camera.bg" | generator ids)`; missing → `render.GetMaskTexture()` is NOT the fallback — use the previous frame's slot for that source if any, else a `default` ref and let downstream render black (degrade, never fail; comment it).
  - `Effect`: `instance.Process(ctx, render, input, outputSlotTexture)`; when `!Enabled` → `render.Blit(input, outputSlotTexture)` (bypass passthrough).
  - `Merge`: gather bound input textures in port order and `render.Merge(output, inputs, blend, opacity, swap)`; params read from the node: `blendMode` (Enum), `opacity` (Float), `swapInputs` (Toggle).
  - `Output`: nothing to draw — its input slot IS the terminal slot.
  - Mask and history flags come from the compiled instances (`RequiresPersonMask`/`HistoryFramesRequired` OR-ed across enabled steps).
- `SetParams` is called once per frame per instance with a `ParamValue[]` reused across frames (no per-frame allocation): declared defaults ← node values ← clamping ← auto-driven values from `ctx`.

**Tests (TDD, headless with a fake `IRenderContext`):**
1. Kahn order: diamond graph executes each node once, inputs before consumers.
2. Cycle `a→b→c→a` throws `SceneValidationException` with the 3 ids in `CyclePath` and the message names them.
3. Duplicate `InstanceId` and unknown edge endpoint throw `SceneValidationException`.
4. Merge port bounds: port `3` on a 2-port merge is legal (0..3), port `4` throws; a port on a non-merge node other than `0` throws.
5. Partial merge: one bound input → scheduler issues exactly one `Blit`-free `Merge` with a single-element span; zero bound inputs → `Merge` called with an empty span and no throw.
6. Bypass: `Enabled=false` effect node produces exactly one `Blit(input → output)` and no `Process`.
7. Missing source: provider returns `false` → `Execute` completes without throwing.
8. Slot reuse: chain of 5 effects uses fewer than 5 intermediate slots (`Assert.True(plan.SlotCount < 5)` for a chain where each output has one consumer... use a chain a→b→c→d→e with a single terminal; expect `SlotCount == 2`).
9. `AutoDriven`: a node whose effect declares `uTime` receives `ctx.TimeSeconds` at the right index (`ParamLayoutTests`).
10. `SetParams` receives values in declaration order for a 3-param effect with a Vec2 (packing test).

**Verify:** `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~Scene"` then the full `dotnet test`.

---

### Task 2: Effect catalog — 25 effects + `core.merge` declaration

**Files:**
- Create: `src/OpenVJ.Effects/SkSlEffect.cs` (generic param-driven effect: SkSL + `EffectParam[]` + instance)
- Create: `src/OpenVJ.Effects/Catalog/GlitchEffects.cs` (7), `StylizeEffects.cs` (5), `GeneratorEffects.cs` (4 new; `gen.plasma` stays in `GenPlasmaEffect`), `MaskKeyEffects.cs` (2 new; `fx.cutout` is the existing `ApplyMask` seam and is declared here as a pass-through wrapper), `FeedbackEffects.cs` (5), `CompositeEffects.cs` (`core.merge` metadata only)
- Create: `src/OpenVJ.Effects/EffectCatalog.cs` — `public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)`; registers every effect + `core.merge`
- Test: `tests/OpenVJ.Tests/Effects/CatalogTests.cs`, `SkSlEffectTests.cs`

**Consumes:** Task 0 contracts. Nothing from Task 1 (the catalog is declaration-only).

**Produces:**

```csharp
namespace OpenVJ.Effects;

public sealed class SkSlEffect : IEffect
{
    public SkSlEffect(string id, string title, EffectCategory category, string sksl, params EffectParam[] parameters);
    public string SkSl { get; }
    public ReadOnlySpan<UniformField> Layout { get; }   // derived: offset/type from the declarations, in order
    public IEffectInstance Create(IEffectHost host);
}

public static class EffectCatalog
{
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host);
}
```

**Effect rules:**
- Every effect's SkSL declares `uniform shader srcTex;` (generators: `srcTex` still declared and left unbound — generators ignore it) plus one uniform per non-`Texture`/`Curve` param, **named exactly the param id**.
- Uniform types: `Float`/`Toggle`/`Enum` → `float`; `Vec2` → `float2`; `Vec3` → `float3`; `Color` → `float4`.
- Animated effects declare `new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true)` and use it.
- Ids and params come from spec §7.4 verbatim (table above the task list in the spec): `fx.rgb_shift`, `fx.chroma_bleed`, `fx.scanlines`, `fx.block_glitch`, `fx.pixel_sort`, `fx.vhs`, `fx.bad_tracking`, `fx.trails`, `fx.datamosh_lite`, `fx.frame_hold`, `fx.ghost`, `fx.slit_scan`, `gen.plasma`, `gen.noise`, `gen.gradient`, `gen.image`, `gen.video_loop`, `fx.ascii`, `fx.dither`, `fx.halftone`, `fx.posterize`, `fx.kuwahara`, `fx.cutout`, `fx.bg_replace`, `fx.luma_key`, `core.merge`.
- Each declaration carries `Min`/`Max` from the spec where the spec pins a range; otherwise the 0..1 default.
- `HistoryFramesRequired` is 1 for `fx.trails`, `fx.slit_scan`, `fx.datamosh_lite`, `fx.ghost` (2 for `fx.ghost` when `copies > 2` — keep 8), 0 otherwise; `RequiresPersonMask` true for `fx.cutout` and `fx.bg_replace`.
- Multi-pass effects (`fx.chroma_bleed`, `fx.datamosh_lite`, `fx.kuwahara`) use `render.RentTempTexture` for the intermediate; everything else is a single pass.
- `fx.cutout` samples `render.GetMaskTexture()` and writes alpha; `core.merge` is NOT an `IEffectInstance` producer — it is declared for metadata/UI with a `Create` that throws `NotSupportedException("core.merge is executed by the scheduler")`; the catalog test asserts that behaviour explicitly.
- `gen.image` / `gen.video_loop` resolve their asset through `IEffectHost.ResolveAssetPath`; with no path they render a black frame plus their placeholder pattern (degrade, never fail). No real decoder in this slice — comment it as the phase-2 seam.

**Tests (TDD, headless `SKRuntimeEffect` compile — CPU, no device):**
1. Theory over `EffectCatalog.CreateAll(stubHost)` → 26 entries, unique ids.
2. For every effect: SkSL compiles with no errors; the effect declares the `srcTex` child (generators included); every declared uniform exists in `effect.Uniforms` with the type-derived size (`effect.UniformSize()` equals the sum of the layout sizes).
3. Every `readonly` param range: `Min <= Default <= Max`.
4. `fx.trails`/`fx.ghost`/`fx.slit_scan`/`fx.datamosh_lite` report `HistoryFramesRequired >= 1`; `fx.cutout`/`fx.bg_replace` report `RequiresPersonMask`.
5. `SkSlEffect.Instance.SetParams` packs a Vec2 param at the right byte offsets (Assert on the block bytes through a stub `ICompiledShader` + captured `DrawPass` block).
6. `core.merge.Create` throws `NotSupportedException`.

**Verify:** `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~Effects"`.

---

### Task 3: Desktop render seam — history ring, merge, pass draw, scene-driven loop

**Files:**
- Modify: `src/OpenVJ.Desktop/Rendering/SkiaRenderBackend.cs` (implement contract additions + ring)
- Modify: `src/OpenVJ.Desktop/Rendering/RenderFrameContext.cs` (history, DrawPass, Merge, CompileShader)
- Modify: `src/OpenVJ.Desktop/Rendering/EffectHost.cs` (CompileShader — already Task 0)
- Create: `src/OpenVJ.Desktop/Rendering/SceneRenderer.cs`
- Modify: `src/OpenVJ.Desktop/Rendering/RenderLoop.cs` (scene-driven frame; plasma stays the fallback when the scene has no output)
- Modify: `src/OpenVJ.Desktop/Rendering/ViewportSession.cs` (wire the scene + default scene = the reference DAG)
- Test: `tests/OpenVJ.Tests/Rendering/HistoryRingTests.cs`, `MergeBlendTests.cs` (headless Skia CPU raster: draw into `SKSurface.Create(new SKImageInfo(...))` and assert pixel values)

**Consumes:** Task 0 contracts, Task 1 (`ExecutionPlan`, `GraphScheduler`, `ISourceFrameProvider`), Task 2 (catalog for the default scene).

**Produces:**
- `SkiaRenderBackend.RentTempTexture` already exists; add `void CommitHistory(GpuTextureRef frame)`, `GpuTextureRef HistoryFrame(int framesAgo)` (0 = current input), `void ResetHistory()` (called on resize), `Merge`, `DrawPass2`-equivalent via the existing `DrawPass`.
- `SceneRenderer`:

```csharp
internal sealed class SceneRenderer : IDisposable
{
    public SceneRenderer(SkiaRenderBackend backend, IEffectHost host);
    public void SetScene(SceneGraph graph);                  // [Command] UI thread; applied between frames
    public void SetSource(string sourceId, GpuTextureRef texture);   // [Command] per frame boundary
    public GpuTextureRef Render(in FrameContext ctx, IRenderContext render);
    public bool RequiresPersonMask { get; }
    public int HistoryFramesRequired { get; }
}
```
- Merge implemented as: `inputs.Length == 0` → no-op; `1` → `Blit(inputs[0], target)`; `N` → blit port 1 flat, then ports 2..N with `blend` and paint alpha = `opacity`. `opacity` is applied via the cached blit paint's colour alpha (reset afterwards — a leak here tints every later blit).
- History ring: 16 textures at the current frame size; `CommitHistory` copies the frame into `ring[head]` and advances `head`. `HistoryFrame(0)` returns the frame registered by `BeginFrame` as current input (`SetCurrentInput`), `1..16` map backwards from `head`. Ring reset on size change.

**Tests:**
1. Ring: commit 3 distinct colours, read `HistoryFrame(1..3)` back (CPU raster) — newest first; `HistoryFrame(0)` is the current input; `HistoryFrame(17)` returns `default` (no throw).
2. Ring resize: `ResetHistory()` then reads return `default` until new commits (no stale-size sampling).
3. Merge: two half-opaque red/blue inputs with `Add` → magenta-ish pixels asserted on exact channel values with tolerance; `swapInputs` swaps dominance; empty span leaves the target untouched; `opacity=0` for port 2 leaves port 1 untouched.
4. Bypass/blend-mode coverage: each of the 7 `BlendMode` values maps to the expected Skia mode (assert the produced pixel for a 50% grey over a known colour, tolerance 2/255).

**Verify:** `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~Rendering"`.

---

### Task 4: Presets `scene/2` (versioned JSON, round-trip)

**Files:**
- Create: `src/OpenVJ.Core/Presets/ScenePreset.cs` (DTO + `SchemaVersion = 2`)
- Create: `src/OpenVJ.Core/Presets/ScenePresetSerializer.cs`
- Test: `tests/OpenVJ.Tests/Presets/ScenePresetTests.cs`

**Consumes:** Task 1 (`SceneGraph`, `SceneNode`, `SceneEdge`, `NodeKind`, `ParamValue`).

**Produces:**

```csharp
namespace OpenVJ.Core.Presets;

public sealed class ScenePreset
{
    public const string SchemaId = "scene/2";
    public string Id { get; init; }
    public string Title { get; init; }
    public int SchemaVersion { get; init; } = 2;
    public SceneGraph Graph { get; init; }
}

public static class ScenePresetSerializer
{
    public static string Serialize(ScenePreset preset);              // [Query] stable, indented
    public static ScenePreset Deserialize(string json);              // [Query] throws ScenePresetException
    public static void Save(ScenePreset preset, string path);        // [Command]
    public static ScenePreset Load(string path);                     // [Query]
}

public sealed class ScenePresetException : Exception
```

**JSON shape (pin it — the UI and Phase-2 tools read it):**

```json
{
  "schema": "scene/2",
  "schemaVersion": 2,
  "id": "vhs-singer",
  "title": "VHS сингер",
  "nodes": [
    { "instanceId": "n_cam1", "kind": "source", "effectId": "src.camera.1", "enabled": true },
    { "instanceId": "n_glitch", "kind": "effect", "effectId": "fx.rgb_shift", "enabled": true,
      "params": { "amount": 0.02, "splitMode": 1 } },
    { "instanceId": "n_merge", "kind": "merge", "effectId": "core.merge", "enabled": true,
      "params": { "blendMode": 0, "opacity": 1, "swapInputs": 0 } },
    { "instanceId": "n_out", "kind": "output", "effectId": "core.output", "enabled": true }
  ],
  "edges": [
    { "from": "n_cam1", "to": "n_glitch", "toPort": 0 },
    { "from": "n_glitch", "to": "n_merge", "toPort": 0 },
    { "from": "n_merge", "to": "n_out", "toPort": 0 }
  ]
}
```

**Tests:** round-trip (serialize → deserialize → graph-equal); `schemaVersion: 3` is rejected with a message naming the supported version; unknown node `kind` and unknown `schema` rejected; param with a scalar and a Vec2/Color array both round-trip; a preset saved and loaded from a temp file is graph-equal; `SceneGraph` validation errors surface as `ScenePresetException` wrapping the original message.

**Verify:** `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~Preset"`.

---

## Amendments after the first audits (2026-11-18)

Applied to the slice and pinned by tests; the task text above predates them.

1. **`IRenderContext.Clear(GpuTextureRef)`** — a freshly rented slot still holds the previous frame's pixels,
   so "leave the target untouched" presented stale garbage. Bypass with an unbound input, a merge with no
   bound port and a node without a producer now clear their output. Pinned by
   `GraphSchedulerTests.MergeWithoutInputs_ClearsItsOutput` and
   `BypassedEffectWithUnboundInput_ClearsInsteadOfBlittingGarbage`.
2. **Disabled vs missing source** — a *disabled* source clears its slot (no frozen frame); a *missing* source
   (camera unplugged) keeps the last texture it delivered and the graph keeps rendering (degrade, never fail).
   Pinned by `DisabledSource_StopsPresentingItsLastFrame` and `MissingSource_KeepsTheLastTexture_AndNeverThrows`.
3. **Neutral source sampler** — the backend binds a 1x1 white slot as `srcTex` when a port has no producer, so
   generators (which declare but never sample the child) and half-wired graphs run without touching the frame
   loop's error path.
4. **`uResolution` (Vec2, AutoDriven)** — the instance writes width/height on `Initialize`; effects normalise
   their pixel-space work by it instead of baking 1280/720 constants (audit MAJOR).
5. **Uniform packing is tight, not std140** — verified against `SKRuntimeEffect.UniformSize`: a `float2` after a
   float sits at offset 12, a `float3` after a float at offset 4. Any padding here shifts every later field.
   Pinned by `Layout_AlignsVec3AndColorPerStd140`.
6. **`SkSlEffect.Passes`** — the catalog tests compile *every* pass, not just pass 0, so a broken second stage
   cannot ship uncaught.
7. **`GraphScheduler.Apply` runs between frames only** — instances, plan and slot table are rebuilt there; a
   mid-frame call would tear the running frame. Documented on the method (a debug guard is a later slice).

## Definition of done for this slice

- `dotnet build OpenVJ.sln` = 0 errors; `dotnet test` = all green (49 existing + new).
- The reference scene from `docs/reference/main-ui-concept.png` (`Камера 1` → `Glitch`, `Фон камера` → `Cut out` → `Объединение` → `Smear` → `Выход 1`) compiles to a plan, executes on the live viewport and stays inside the phase-0 measured budget (frame ≤ 12 ms at 720p on this box; HUD allocation budget unchanged).
- `.pi/active-task.md` updated with measured numbers for the slice.
- Commits: one per task (`feat(core): scene dag scheduler`, `feat(effects): mvp catalog`, `feat(desktop): scene-driven frame path`, `feat(presets): scene/2 json`).
