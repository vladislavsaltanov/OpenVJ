# Custom Function Nodes — Design

**Date:** 2026-12-09
**Status:** Awaiting owner approval to build (key decisions below were made by the owner in chat; language choices delegated to builder and made here)
**Related:** `docs/shadergraph-node-library-reference.md` §8 lists Unity Custom Function as N/A — this design supersedes that row for the two v1 nodes below.

## Intent

Two user-written function nodes, one per domain:

1. **Video custom node** (`fx.custom`) — processes a frame. The user declares named inputs (arguments) and writes the inside herself; the node does what she wrote.
2. **Control custom node** (`ctrl.custom`) — computes a number for modulation. The user declares a named scalar input and scalar arguments, writes a formula; the output feeds the control graph like any processor node.

Precedent in our own catalog: every built-in effect is an SkSL string in C#. These nodes move that authoring into the UI at runtime.

## Owner decisions (chat, 2026-12-09)

- Two separate nodes: numbers/modulation vs frame processing.
- v1: **1 input, 1 output** for both. Arbitrary texture inputs/outputs are deferred (they require graph-core surgery: `SceneEdge` has no `FromPort`, `PlanStep` has a single `OutputSlot` — a separate phase if ever needed).
- Inside-language choice delegated to builder → made below.
- Order: `fx.image_math` split first (done, commit `27ce4db`), custom nodes second.

## Builder choices (this doc)

### Video node: SkSL body with generated wrapper

The user writes a **body fragment**, not a full shader. The engine generates:

```sksl
uniform shader srcTex;
uniform float2 uResolution;
uniform float uTime;
uniform float arg0;   // one per declared scalar argument, fixed slots
uniform float arg1;
// ...
half4 main(float2 p) {
    half4 <inputName> = srcTex.eval(p);   // the declared texture input, sampled at p
    float <argName1> = arg0;              // declared scalar arguments under their declared names
    float <argName2> = arg1;
    half4 out = <inputName>;              // default: identity
    // ==== user body ====
    out.rgb *= 1.0 + <argName1>;
    return out;
}
```

Why body-mode: uniform/child plumbing stays engine-owned (the single-input seam requires the `srcTex` child), compile errors point into user lines without wrapper noise, and identity-by-default means an empty custom node is a clean passthrough.

Rules (validated on save, shown in the inspector):

- Identifiers (input name, argument names): `[A-Za-z_][A-Za-z0-9_]*`, unique, not reserved (`in` is allowed as a name? no — `in` is an SkSL qualifier; reserve `in`/`out` conflict handled by suffixing the output variable as `out` only; input named `out` rejected).
- Reserved: `p`, `main`, `srcTex`, `uResolution`, `uTime`, `arg0`..`arg7`, `out`.
- Scalar arguments: fixed slots `arg0`..`arg7` (max 8), Float parameters, range −4..4 (the `ctrl.value` precedent), modulatable through existing param edges. Declared metadata per instance: name + default value only (no per-arg min/max in v1).
- Texture input: exactly 1 (engine cap is 4 texture ports, but v1 keeps the single-input seam; multi-texture is the deferred phase).

Implementation shape: hand-written `IEffect` like `GenPlasmaEffect` (catalog entry `fx.custom`, Category.Math). Its instance receives code+args via a new default interface method `SetCustom(...)` on `IEffectInstance` — the exact `SetGradients` precedent (scheduler `RuntimeEntry` carries per-node data, reference-compared, pushed on create/reuse). Shader compiles via `IEffectHost.CompileShader`; on compile failure the instance logs, keeps the error text, and passes the input through unchanged (degrade, never fail — invariant 8). Empty code = identity passthrough.

### Control node: own expression language, CPU evaluator

No scripting dependency exists in the repo; adding Roslyn for this is not justified. A small expression language in `OpenVJ.Core` (pure `net10.0`, headless-testable):

- Grammar: ternary `?:`, `||`, `&&`, `== != < <= > >=`, `+ -`, `* / %`, power `^` (right-assoc), unary `- + !`, parentheses, numbers, identifiers, function calls.
- Variables: the declared input name (default `in`→ exposed as the declared name; the graph port id stays `in`), declared argument names (same fixed `arg0`..`arg7` slots in the descriptor, range −4..4), constants `pi`, `e`.
- Builtins: `sin cos tan asin acos atan atan2 sqrt exp log log2 log10 abs sign min max clamp lerp smoothstep fract floor ceil round trunc pow` (smoothstep arg order `(x, lo, hi)`).
- Semantics (matching existing control precedents): division/modulo by zero → 0 (`ctrl.math.div`), non-finite result → 0 (`EvalMath`), comparisons yield 1/0. Pure functions only — no assignments, no state; stateful smoothing remains `ctrl.smooth`'s job.
- Compiled once per plan compile to an AST; evaluated per frame with zero allocation (recursive eval over the tree reading the step's input + arg slots). Parse errors are compile-time: stored on the step, evaluation yields 0, error text surfaces in the inspector.

Descriptor: static catalog entry `ctrl.custom` (ports `in`→`out`, slot params `arg0`..`arg7`) for palette/validation; `TryGetForNode` synthesizes a per-node descriptor (precedent: `SourceAudioDescriptor`) carrying the code text + arg-name mapping for the evaluator and inspector. `MapOp` gains a `Custom` op; compile builds the AST from the node's code.

### Storage (shared by both nodes)

One new optional field on `SceneNode`: `CustomNodeData? Custom` — a Core record `{ string Code; string InputName; CustomArg[] Args }`, `CustomArg { string Name; float Default }`. Frozen in `SceneNode.Freeze()` like gradients. Preset JSON: a single additive `"custom": { "code", "input", "args": [{ "name", "default" }] }` object, emitted only when non-null, so existing pinned-shape tests and old presets are unaffected. Scalar argument *values* keep living in the regular `Params` dict under slot ids (`arg0`…), so modulation/UI machinery needs no changes.

### UI

- Palette: `fx.custom` appears via the catalog; `ctrl.custom` via `ControlNodeCatalog.All`. No palette work beyond entries.
- Inspector (`NodeParamsViewModel` special-cases by effect id, precedent: texture/gradient editors): multiline code editor with the generated-wrapper template as placeholder text, input-name field, argument list editor (add/remove/rename, max 8), live validation label (identifier rules + SkSL compile attempt for video / parse attempt for control). This editor is the largest single work item and the main estimate risk.

## Out of scope (v1)

- More than 1 texture input or output; `FromPort`/`OutputSlots` graph surgery (deferred phase).
- Vector/color arguments, per-argument min/max/step, texture-typed arguments beyond the single frame input.
- Control-node state/memory across frames, side effects, looping.
- Code signing/sandboxing: user SkSL compiles to GPU code only; user expressions are pure arithmetic. Same trust level as opening a preset.

## Verification plan

- Core (headless): expression parser/evaluator tests (operators, builtins, div-by-zero, parse errors); preset round-trip of both custom node kinds (pinned shape unchanged for other nodes); `RewriteLegacyImageMath`-style load isn't needed (new fields only).
- Control: evaluator test — custom formula over input+args produces expected output through a compiled plan.
- Windows: golden test for `fx.custom` with a sample body (e.g. `out.rgb *= 1.0 + amount;`) and passthrough-on-broken-code test; catalog/description counts 80→82.
- Full suite green (`dotnet test OpenVJ.sln`).

## Estimate

3–5 dev-days including tests: storage+serializer ~0.5d, expression language+evaluator ~1d, video effect+wrapper ~0.5–1d, inspector editor ~1–2d, goldens/polish ~0.5d. Biggest unknowns: inspector editor ergonomics and scheduler `RuntimeEntry` plumbing details (pattern confirmed, details at build time).

## Open questions for builder (not owner-blocking)

- Exact `SetCustom` signature (struct payload vs separate code/args params) — settle at build time against `RuntimeEntry`.
- Whether the control evaluator's per-step arg slots should be resolved by name at compile (planned) — verify against `EvalParamBuffer` layout code during build.

## Implementation notes (2026-12-14)

- **Video wrapper names: `In` / `Out`.** SkSL reserves both `input` and `out` as keywords (verified by
  SKRuntimeEffect compile failure), so the generated wrapper samples into the declared input (default name
  `In`) and exposes the output copy as `Out`: `half4 Out = In;` … `return Out;`. User body example:
  `Out.rgb *= 1.0 + amount;`. `Out` is reserved; `In`, `in`, `out`, `input` are rejected as input/arg names.
- **Inspector validation:** identifiers + arg rules live-validate in the editor; for `ctrl.custom` the
  expression is parsed live via `CustomExpression.TryParse`. Desktop has no SkiaSharp dependency, so the
  video SkSL compile attempt happens when Apply reaches the engine: compile errors are logged, kept on the
  instance (`CustomEffect.Instance.Error`) and the node passes the input through.
- **Scene sync:** `NodeCanvasViewModel.SyncNodeCustom` updates the local graph and raises `SceneChanged`;
  `DeckPair.TryUpdatePositions` returns false on custom-data change so `TryUpdateControlEdges` recompiles the
  control plan (updated AST) and pushes `SetCustom` to the video instance in place.
- **Registered catalog:** `fx.custom` under Math; `ctrl.custom` in `ControlNodeCatalog` (19 control nodes).
  Control arg defaults fall back to `CustomNodeData.Args[i].Default` when the param slot is absent.
