# Lane L3 — Avalonia / .NET Desktop UI Performance & Responsiveness (OpenVJ)

Date: 2026-12-17 · Lane: L3 (UX-perf-render) · Scope: UI thread vs render thread, Skia composition,
binding performance, virtualization (effect palette), property-change storm throttling, accessibility
(keyboard / screen reader / high contrast), frozen-UI prevention, Dispatcher starvation.

Method note: websearch first, then webfetch of primary pages only. **Opened count = 22 distinct URLs**
(search-result snippets are NOT counted). Publishers: Avalonia official docs (docs.avaloniaui.net /
api-docs), Microsoft Learn (.NET / WPF / SkiaSharp API), dotnet/SkiaSharp repo. OpenVJ local evidence
was verified by reading/grepping the working tree (file sizes, EffectBrowser.axaml structure,
ViewModel call counts) — those are labelled “local” below, not web claims.

---

## 1. Sources table (22 opened)

| # | URL | Publisher / type | Used for |
|---|---|---|---|
| S1 | https://docs.avaloniaui.net/docs/app-development/performance/ | Avalonia official guide | Virtualization, layout/render perf, binding, collections batching, incremental loading, async/debounce, GPU cache, profiling |
| S2 | https://docs.avaloniaui.net/docs/app-development/threading | Avalonia official guide | Single-threaded UI model, Dispatcher Post/InvokeAsync, priorities, Yield, common mistakes (blocking, collections) |
| S3 | https://docs.avaloniaui.net/docs/fundamentals/architecture | Avalonia official guide | Retained-mode frame lifecycle, scene graph, software vs GPU composition, threading summary |
| S4 | https://docs.avaloniaui.net/docs/graphics-animation/custom-rendering | Avalonia official guide | Render() on UI thread, ICustomDrawOperation/SkiaSharp lease, CompositionCustomVisualHandler on render thread, perf notes |
| S5 | https://docs.avaloniaui.net/docs/app-development/accessibility | Avalonia official guide | Automation peers, AutomationProperties, LiveSetting, keyboard a11y, contrast checklist, platform support |
| S6 | https://docs.avaloniaui.net/docs/data-binding/compiled-bindings | Avalonia official guide | Compiled bindings default in v12, reflection cost, error timing |
| S7 | https://docs.avaloniaui.net/troubleshooting/app-performance-issues | Avalonia troubleshooting | Binding errors as perf dip, RelativeSource.FindAncestor, async load, reduced image sizes, TreeDataGrid |
| S8 | https://docs.avaloniaui.net/docs/how-to/itemscontrol-how-to | Avalonia how-to | ItemsControl vs ListBox, virtualized ItemsControl recipe, WrapPanel warning, lightweight templates |
| S9 | https://docs.avaloniaui.net/docs/input-interaction/focus | Avalonia official guide | Tab/disability navigation, XYFocus, FocusAdorner/:focus-visible |
| S10 | https://docs.avaloniaui.net/docs/input-interaction/keyboard-and-hotkeys | Avalonia official guide | HotKey, KeyBinding, access keys |
| S11 | https://docs.avaloniaui.net/docs/styling/theme-variants | Avalonia official guide | Requested/ActualThemeVariant, ThemeDictionaries, DynamicResource requirement |
| S12 | https://docs.avaloniaui.net/docs/how-to/theme-switching-how-to | Avalonia how-to | Light/Dark/Default, custom HighContrast variant example, ActualThemeVariantChanged |
| S13 | https://docs.avaloniaui.net/controls/data-display/collections/itemscontrol | Avalonia control ref | ItemsControl does NOT virtualize by default; ListBox does; ItemsRepeater removed in v12 |
| S14 | https://learn.microsoft.com/en-us/dotnet/api/skiasharp.skcanvas?view=skiasharp | Microsoft Learn (SkiaSharp API) | SKCanvas state, GRContext 1:1 with GL/Vulkan context, context must be current on thread |
| S15 | https://learn.microsoft.com/en-us/dotnet/api/skiasharp.grcontext?view=skiasharp | Microsoft Learn (SkiaSharp API) | GRContext CreateDirect3D/Gl/Metal/Vulkan, resource-cache limit APIs |
| S16 | https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/optimizing-performance-controls | Microsoft Learn (WPF perf) | UI vs data virtualization, container recycling, conditions that silently disable virtualization |
| S17 | https://docs.avaloniaui.net/api/avalonia/threading/dispatcher | Avalonia API ref | Dispatcher Post/InvokeAsync/Yield/Resume, default priorities (Invoke=Send, InvokeAsync=Default) |
| S18 | https://github.com/mono/SkiaSharp/blob/main/documentation/dev/architecture.md (redirects to dotnet/SkiaSharp) | SkiaSharp repo (dev doc) | Threading model: SKCanvas/SKPaint/SKPath NOT thread-safe (thread-local); SKImage/SKShader/SKTypeface shareable |
| S19 | https://learn.microsoft.com/en-us/dotnet/api/system.windows.threading.dispatcherpriority | Microsoft Learn (WPF API) | Priority enum semantics; “Dispatcher does not throttle … if it exceeds a certain percentage of CPU” |
| S20 | https://docs.avaloniaui.net/docs/data-binding/inotifypropertychanged | Avalonia official guide | INotifyPropertyChanged: setter raises event synchronously per change; MVVM Toolkit ObservableObject |
| S21 | https://docs.avaloniaui.net/docs/data-binding/collection-views | Avalonia official guide | No built-in ICollectionView; filter/sort in VM; DynamicData recommended; debounce search |
| S22 | https://docs.avaloniaui.net/docs/graphics-animation/hit-testing | Avalonia official guide | Linear visual-tree hit-test walk, no spatial partitioning; overlay/custom-render mitigations |

---

## 2. Findings (with citations)

### 2.1 UI thread is a hard single-thread bottleneck; Dispatcher priority ≠ pre-emption or throttling

- Avalonia is single-threaded for UI: “All interactions with the UI … must happen on the UI thread …
  All control creation, layout, rendering, and input processing happens on this thread”; cross-thread
  control access throws `InvalidOperationException` (“Call from invalid thread”) [S2]. The architecture
  page repeats: “All property changes, layout, and rendering happen on the UI thread” [S3].
- Marshalling primitives: `Dispatcher.UIThread.Post` = fire-and-forget, returns immediately;
  `InvokeAsync` = awaitable; `CheckAccess/VerifyAccess` guard [S2]. API defaults matter for
  starvation analysis: synchronous `Invoke` defaults to `DispatcherPriority.Send`, `InvokeAsync`
  defaults to `DispatcherPriority.Default` [S17].
- Priority ladder (high→low): Send > Normal > Default > Render > Loaded > Input > Background >
  ContextIdle > ApplicationIdle > SystemIdle [S2]; WPF enum gives the same ordering with numeric
  values Input=5, Loaded=6, Render=7, DataBind=8, Normal=9, Send=10 (of −1..10) [S19].
- **Counter-evidence / starvation mechanism:** “The Dispatcher does not throttle the execution of an
  operation if it exceeds a certain percentage of the CPU” [S19]; a `Send`-priority `Invoke` on its own
  dispatcher “bypasses the queue and is immediately executed” [S19]. I.e. priorities order *queued*
  work; they do not interrupt or slice a long-running callback, and flooding Normal/Default work
  (e.g. per-frame property posts) starves Input/Background work indefinitely. Throttling/deferral
  must be manual: `Dispatcher.Yield(priority)` / `Resume(priority)` [S2][S17], batching, sampling.
- Blocking mistakes are called out explicitly: `.Result` on UI thread = deadlock risk; modifying a
  bound `ObservableCollection` from a background thread can **silently drop items** (“may only add
  the first item”) rather than throw; after `await` (without `ConfigureAwait(false)`) execution
  resumes on UI thread via SynchronizationContext [S2].

### 2.2 Render-thread separation exists but is narrow: layout + Render() stay on UI thread

- Frame lifecycle per frame: input → property changes → **layout pass (Measure→Arrange, root-down)**
  → render pass (dirty controls rebuild scene-graph portion via `Render(DrawingContext)`, framework
  diffs) → composition (compositor submits draw calls to GPU backend) [S3]. Layout invalidation
  propagates to ancestors; invalidations are coalesced to one layout pass per frame [S3]; Avalonia
  “batches layout passes within a single dispatcher operation automatically” [S1].
- Two composition modes: **software** (scene graph rasterized on CPU with Skia, then blitted —
  “default on most platforms”) vs **GPU composition** (Direct3D on Windows / Metal / OpenGL-Vulkan
  where supported) [S3]. So “Avalonia uses Skia GPU” is not automatic for the shell UI.
- The genuinely off-UI-thread drawing path is `CompositionCustomVisualHandler`: “per-frame callbacks
  that run directly on the render thread, without blocking the UI thread”, for “smooth, continuous
  animations or real-time visualizations”; data crosses via `SendHandlerMessage` because the render
  callback “cannot directly access UI-thread state” [S4]. By contrast `TopLevel.RequestAnimationFrame`
  and `Control.Render()` run on the **UI thread** [S4].
- `ICustomDrawOperation` gives direct `SKCanvas` via `ISkiaSharpApiLeaseFeature.Lease()`, but
  “bypasses Avalonia's scene graph caching. Use it only when you need SkiaSharp-level control” [S4].
- Render perf rules: keep `Render` fast, avoid allocations, reuse `Pen`/`Brush`/`FormattedText`
  fields, use `AffectsRender` to avoid needless redraws, split frequently-changing regions into
  smaller controls [S4].
- SkiaSharp threading constraint (counter to a naive “just draw on the render thread”): `SKCanvas`,
  `SKPaint`, `SKPath` are **not thread-safe — keep thread-local**; immutable `SKImage/SKShader/
  SKTypeface` may be shared; rule: “Don’t use the same mutable object (Canvas/Paint/Path) from
  multiple threads” [S18]. GPU surfaces need a `GRContext` matched 1:1 with the GL/Vulkan context,
  and (OpenGL) “the correct OpenGL context has been made current to the current thread” [S14];
  `GRContext` offers `CreateDirect3D/CreateGl/CreateMetal/CreateVulkan` + cache-limit APIs [S15].

### 2.3 Binding performance: compiled = default in v12; errors and storms are the real cost

- “Compiled bindings resolve property paths at compile time, avoiding runtime reflection. They are
  enabled by default from Avalonia version 12”; use static values for never-changing props and
  `Mode=OneTime` for set-once values to avoid ongoing change tracking [S1]. Reflection is “known to
  be slow”; compiled binding = build error on bad path vs reflection = runtime/log error [S6].
- **Binding errors are a prevalent perf source**: each error causes a dip (resolution attempt + trace
  log); “the more binding errors present, the greater the impact”; `RelativeSource.FindAncestor` in
  DataTemplates is a significant contributor — avoid entirely, prefer attached-property inheritance
  down the visual tree [S7].
- `INotifyPropertyChanged` mechanics: the setter itself raises `PropertyChanged` synchronously;
  bound elements update on that event [S20]. There is no built-in coalescing/batching of notifications
  in the documented pattern — a VM setter that also raises N dependent properties (or a param drag
  raising per-tick) multiplies layout/render invalidations per change. (Avalonia coalesces *layout*
  passes per dispatcher operation [S1][S3], which mitigates layout cost but not binding evaluation.)
- Collections: no built-in `ICollectionView` in Avalonia; filtering/sorting/grouping is done in the VM
  before binding [S21]. Manual `Clear()` + re-`Add` on every keystroke is the documented naive
  pattern; for large/reactive collections **DynamicData is recommended** (incremental updates instead
  of rebuild-per-change), expose `ReadOnlyObservableCollection<T>`, debounce filter input [S21][S1].
- Batching rule: adding items one-by-one “triggers UI update for each add”; prefer replacing the
  collection once + one `OnPropertyChanged(nameof(Items))` [S1].

### 2.4 Virtualization: opt-in, fragile, and easy to silently lose (directly relevant to effect palette)

- “Virtualization ensures only visible items are created and rendered… controls that move off-screen
  are recycled and reused” [S1]. `ListBox` virtualizes by default; **`ItemsControl` does not
  virtualize by default** (default panel `StackPanel`, no scrollbar) — use ListBox or swap in a
  `VirtualizingStackPanel` inside a ScrollViewer [S8][S13]. `WrapPanel` as ItemsPanel “does not
  virtualize” — avoid for large collections [S8]. (`ItemsRepeater` removed in v12 [S13].)
- **Silently-disabled condition:** “Virtualization requires a constrained height. If the item is
  inside a control that gives it infinite height, virtualization is disabled” — DON’T: ListBox inside
  `StackPanel`; DO: `Grid RowDefinitions="*"` or DockPanel fill [S1]. WPF lists the same failure
  family (directly-added containers, mixed container types, CanContentScroll=false) [S16].
- `VirtualizingStackPanel.BufferFactor`: default `0`; `1` realizes one extra viewport above+below,
  “reduces recycling frequency… can eliminate stutter” at memory cost [S1].
- **Variable-height caveat:** the panel “is optimized for collections where all items have the same
  height”; variable heights cause “scroll bar jumps and layout recalculations”; mitigations =
  uniform height, flatten hierarchies, or limit realized items / load on demand [S1].
- Template weight dominates when virtualization is off: complex controls (e.g. TextBox) have deep
  visual trees; use lightweight display controls (TextBlock) and swap in editors on interaction, or
  re-template heavy controls [S1]. WPF equivalent: template expansion objects inflate the visual tree [S16].
- Non-virtualized fallback pattern: incremental loading in batches of **50**, `await
  Dispatcher.UIThread.Yield(DispatcherPriority.Background)` between batches so a frame can render [S1].
- Large structured data: Avalonia troubleshooting recommends `TreeDataGrid` (virtualized, thousands
  of rows) over `DataGrid` for display-heavy cases — but notes it is **Avalonia Pro as of Oct 2025**
  [S7] (paywall counter-evidence, see §4).

### 2.5 Layout / render micro-costs that compound in a node editor

- Deep nesting costs measure+arrange per element (layout pass runs twice per element) [S7]; flatten
  layout, prefer one `Grid` over nested StackPanels [S1]. Minimizing `InvalidateMeasure/Arrange`:
  batch property sets in one dispatcher operation [S1].
- `IsVisible=False` removes control from **both layout and rendering** and pauses subtree keyframe
  animations; `Opacity=0` still participates in layout, receives input, animations keep playing [S1].
  (Perf lever *and* a11y/input side-effect — see §2.7.)
- `ClipToBounds=True` creates a clip layer — use only when content truly overflows [S1].
  Overlapping semi-transparent elements and per-element `BoxShadow` each add render passes; put
  Opacity on the parent [S1].
- **Hit-testing is linear:** “Avalonia walks the visual tree and tests each element individually.
  There is no built-in spatial partitioning (such as a quadtree)”; symptom = click→PointerPressed
  delay growing linearly with child count while FPS stays normal [S22]. Mitigations: overlay
  hit-test with `IsHitTestVisible=False` on children + own spatial lookup (grid math/quadtree/
  R-tree), or single custom-rendered control; exclude non-interactive elements (grid lines, labels)
  from hit-testing [S22][S1]. This is the single most canvas-relevant perf finding for a node graph.
- `BitmapCache` rasterizes expensive-but-static subtrees once (props: RenderAtScale default 1,
  SnapsToDevicePixels, EnableClearType) [S1]; lower `BitmapInterpolationMode` for thumbnails [S1];
  use reduced-size images instead of decoding full-size then scaling (full-size decode is default) [S7].
- Region dirty-rect clipping: disabled by default from Avalonia 12.1 (frame-rate cost of tracking);
  `MaxDirtyRects` default 8 when enabled [S1]. GPU resource cache: Skia default ≈**28 MB**; exceeding
  it causes per-frame re-upload stutter; docs suggest 256 MB example / 256–512 MB “safe” on desktop
  iGPUs (≥2 GB shared) via `SkiaOptions.MaxGpuResourceSizeBytes` [S1].

### 2.6 Frozen-UI prevention patterns (consolidated)

1. Keep heavy work off UI thread: `await Task.Run(...)`, then assign results on UI thread [S1][S2];
   “ensure data is loaded asynchronously” — freezes “often stem from the way data is loaded” [S7].
2. Progress without flooding: `Progress<T>` callback runs on UI thread per report [S2] — reporter
   rate is the caller’s responsibility (see storm risk §5).
3. Yield in slices: `Dispatcher.Yield()` / `Yield(DispatcherPriority.ApplicationIdle)` between
   batches [S2][S1]; incremental-load batch=50 example [S1].
4. Defer low-priority work: `Post(..., DispatcherPriority.Background)` runs when idle [S1][S2].
5. Debounce rapid input: `WhenAnyValue(...).Throttle(300ms)` example for search-as-you-type [S1];
   collection-views doc: “Consider debouncing filter input … for search boxes” [S21].
6. Replace-not-append collections; DynamicData for frequent sort/filter [S1][S21].
7. Timers: `DispatcherTimer` tick runs on UI thread — callback cost is UI cost [S2].
8. Profiling: Avalonia DevTools (F12, Performance tab), dotTrace/dotMemory [S1].
   (Matches OpenVJ history: startup freeze was fixed by async init — the same class of fix; the
   remaining risk is *steady-state* synchronous work on UI thread: binding/layout/hit-test.)

### 2.7 Accessibility: opt-in metadata, keyboard completeness, live-region discipline

- Built-in controls get automation peers automatically (Button→button, TextBox→editable text…)
  exposed via UIA (Windows) / NSAccessibility / AT-SPI [S5]. Custom controls must override
  `OnCreateAutomationPeer` (GetAutomationControlTypeCore/GetNameCore/…) or they are effectively
  invisible/unnamed to AT [S5].
- Icon-only / ambiguous controls **must** set `AutomationProperties.Name` (screen reader otherwise
  announces icon content or nothing); `HelpText`, `LabeledBy`, stable `AutomationId` for tests,
  `AcceleratorKey/AccessKey` for shortcuts [S5]. (Local corollary: star-“Glyph” and “+” buttons —
  see §5.)
- Live regions: `LiveSetting=Polite` (announced when idle) vs `Assertive` (interrupts) [S5] —
  per-tick meters/levels must not be Assertive (or even Polite at tick rate) or they flood speech.
- Windows/Narrator specifics: landmarks need `AccessibilityView ≥ Control` for Narrator landmark
  navigation (Narrator+N); decorative elements should be `AccessibilityView="Raw"` [S5].
- Keyboard completeness checklist: all interactive controls Tab-reachable (`IsTabStop`, `TabIndex`
  order, `KeyboardNavigation.TabNavigation` modes Continue/Cycle/Contained/Once/None/Local) [S5][S9];
  directional `XYFocus` (Keyboard/Gamepad/Remote/Enabled) with strategies (Projection,
  NavigationDirectionDistance, RectilinearDistance) and explicit per-direction targets [S9];
  visible focus via `:focus-visible`/`FocusAdorner` (set `FocusAdorner=null` if you style your own,
  to avoid duplicates) [S5][S9]; pointer-only actions need `HotKey`/`KeyBinding` equivalents [S5][S10].
- Contrast checklist: “Text meets minimum contrast ratios (4.5:1 normal, 3:1 large)”; “Color is not
  the only way to convey information”; exclude decorative elements from the automation tree [S5].
- Validation errors surface automatically via `DataValidationErrors` (“no additional configuration”) [S5].

### 2.8 High contrast / theming: manual variant work, DynamicResource is load-bearing

- `RequestedThemeVariant`: `Default` (follow OS) / `Light` / `Dark`, settable at Application, Window,
  or `ThemeVariantScope` subtree; `ActualThemeVariant` is the inherited effective value [S11][S12].
- Theme-variant resources live in `ResourceDictionary.ThemeDictionaries` and are **only** reachable via
  `DynamicResource` — `StaticResource` “will not find these resources and will produce an exception”
  (unless a same-key non-theme resource exists) and “will not update when your user switches themes” [S11][S12].
- Custom variants are supported: e.g. `new ThemeVariant("HighContrast", ThemeVariant.Light)` with a
  matching ThemeDictionary, activated via `RequestedThemeVariant` [S12]. Runtime reactions for
  non-XAML resources (charts, canvas colors) via `ActualThemeVariantChanged` [S12].
- Limitation: `FluentTheme` supports only Light/Dark palettes; “it’s not possible to define palettes
  for custom variants” (per Themes doc surfaced in search; the *opened* theme-switching/theme-variants
  pages show custom dictionaries are the app’s job) [S11][S12]. No automatic Windows high-contrast
  detection is described in the opened pages — HC must be wired explicitly (gap §6).

---

## 3. Quantitative claims (all from opened docs unless labelled local; examples ≠ OpenVJ benchmarks)

| Claim | Value | Source |
|---|---|---|
| Skia GPU resource cache default | ≈ 28 MB; example raise to 256 MB; “256 MB or 512 MB safe” desktop iGPU ≥2 GB | S1 |
| Incremental-load batch size (example) | 50 items, then `Yield(Background)` | S1 |
| Search debounce (example) | `Throttle(300 ms)` | S1 |
| VirtualizingStackPanel BufferFactor | default 0; `1` = +1 viewport each side | S1 |
| Dirty-rect tracking cap | `MaxDirtyRects` default 8 (feature off by default in 12.1) | S1 |
| DispatcherPriority values (WPF enum) | Background=4, Input=5, Loaded=6, Render=7, DataBind=8, Normal=9, Send=10 | S19 |
| Contrast minima | 4.5:1 normal text, 3:1 large text | S5 |
| BitmapCache RenderAtScale | default 1; 0 disables caching | S1 |
| Compiled bindings | default ON from Avalonia 12; ≤11 default OFF unless `x:CompileBindings`/csproj flag | S6 |
| **Local: VM file sizes** | NodeCanvasViewModel.cs **118,863 B**; NodeParamsViewModel.cs **98,625 B**; ShellViewModel.cs **62,370 B** | local Get-ChildItem |
| **Local: manual OnPropertyChanged( calls** | NodeCanvasVM 12, NodeParamsVM 17, ShellVM 35 (Select-String count) | local |
| **Local: async patterns** | ShellVM: 7× `async void`, 7× `ConfigureAwait(true)`; NodeParamsVM: 2× `ConfigureAwait(true)`, 1× `Dispatcher.UIThread.Post` dispatch delegate (line 144) | local grep |

No opened source gives a % speedup for compiled bindings, virtualization, or render-thread drawing —
all such claims in docs are qualitative (“reflection is slow”, “significantly improves”). Treat any
OpenVJ % as unmeasured until profiled with DevTools/dotTrace [S1].

---

## 4. Counter-evidence & limits (what the docs do NOT let us claim)

1. **“UI/render thread separation” is partial.** Composition to GPU is off-thread, but Measure/Arrange,
   `Render(DrawingContext)`, hit-testing, and binding evaluation are UI-thread work [S3][S4][S22].
   A heavy `NodeCanvas` built from many controls still freezes on the UI thread even though pixels
   reach the GPU off-thread.
2. **Software composition is the default on most platforms** [S3] — Avalonia shell rendering may be
   CPU-rasterized+blitted. OpenVJ’s own GraphPipeline/Skia GPU path is a separate surface
   (ICustomDrawOperation/composition import [S4]); do not conflate the two caches/limits.
3. **Priority does not throttle.** Dispatcher “does not throttle … CPU %” [S19]; `Send` bypasses the
   queue [S19]. Starvation is prevented by *not flooding* + `Yield`/Background/sampling, not by flag.
4. **SkiaSharp objects are thread-hostile if shared.** SKCanvas/SKPaint/SKPath thread-local only [S18];
   GL context currency is the caller’s job [S14]. A render-thread canvas control must own its paints.
5. **Virtualization assumes uniform height** and constrained height [S1]; grid/wrap layouts and
   variable-height previews break the model. WPF recycling cases (state on container vs item) also
   apply conceptually: expanded/hover state must live on the item VM, not the container [S16].
6. **TreeDataGrid is Pro/paywalled** (as of Oct 2025) despite being the documented recommendation [S7] —
   licensing is a decision, not a free upgrade.
7. **High contrast is not automatic** in the opened docs: custom ThemeVariant+Dictionaries via
   DynamicResource are manual [S11][S12]; Fluent palettes cap at Light/Dark. Hardcoded hex brushes
   bypass the whole system (§5).
8. **A11y for custom-drawn surfaces is not automatic** [S5]: a canvas of shapes has no peers unless
   built; Browser/WASM a11y is only “Partial” (not OpenVJ-relevant, but shows platform variance) [S5].

---

## 5. OpenVJ implications (local evidence → risk → smallest fix)

Local layout facts verified: `EffectBrowser.axaml` rowsList is
`ScrollViewer (103) > Border > StackPanel (107) > ItemsControl.rowsList (108, ItemsSource={Binding Visible})`
with default StackPanel ItemsPanel and a heavy per-row template (Border with PointerPressed/Moved/
Released/Entered/Exited + Loaded/Unloaded, Grid, 2 Buttons, Canvas>Border>Image hover preview,
lines 111–164). `NodeCanvas` is a `UserControl` (NodeCanvas.axaml.cs:16) with no `Render` override /
`InvalidateVisual` found by grep — i.e. graph rendered as visual-tree controls, not one custom draw.

| # | Risk (evidence) | Implication / smallest fix |
|---|---|---|
| R1 | **Effect palette cannot virtualize as built**: ItemsControl (non-virtualizing [S13]) + infinite-height StackPanel host disables virtualization even if panel swapped [S1]. Fine at 26 effects; startup/scroll cost grows linearly with catalog + per-row preview Image decode (full-size by default [S7]). | Switch rows to constrained-height `ListBox` (default virtualization [S8]) in `Grid RowDefinitions="*"`; uniform row height; preview images pre-scaled thumbnails [S7]; keep hover-preview VM state on item, reset in `ContainerClearing`/`PreparingContainer` [S8]. |
| R2 | **NodeCanvas hit-test + layout linear walk**: hundreds/thousands of node/edge controls → PointerPressed delay grows linearly, FPS unaffected [S22]; each control also pays Measure+Arrange [S3][S7]. | Long-term: single custom-rendered canvas + overlay hit-test with spatial lookup [S22]; interim: `IsHitTestVisible=False` on edges/grid/labels (only draggable nodes interactive) [S1][S22], split static/dynamic subtrees, `IsVisible=False` (not Opacity=0) for hidden panels [S1]. |
| R3 | **Property-change storms from monolith VMs** (12/17/35 manual raises; 7 `async void` + 7 `ConfigureAwait(true)` in ShellVM; NodeParamsVM dispatches via `Dispatcher.UIThread.Post` fire-and-forget). INPC raises synchronously per set [S20]; Dispatcher doesn’t throttle [S19]. Audio/MIDI-modulated param at frame rate → binding+layout per tick on UI thread = perceived “GPU freeze” (invariant: UI never touches frames, AGENTS.md). | Coalesce before raising: sample/throttle modulated values (300 ms pattern [S1] scaled to frame budget), raise dependent props only on real change, replace-collection-once for rebuilds [S1], DynamicData for filter/sort [S21]; use `Yield(Background)`/Background-post for non-urgent UI writes [S1][S2]; audit `async void` handlers for unobserved exceptions (S2 background pattern) — prefer `async Task` at VM boundary. |
| R4 | **Dispatcher starvation by flooding**: unbounded Post-per-tick at Default/Normal starves Input/Background [S2][S19]; `Invoke` defaults to Send (bypass) [S17]. Post queue growth = memory + latency drift. | Latest-value-wins mailbox per modulated param (drop superseded posts), Background priority for stats/meters [S1], `CheckAccess` before dispatch [S2]; never `Invoke/Send` from render/audio threads. |
| R5 | **Startup freeze recurrence via sync init paths**: troubleshooting: freezes “often stem from the way data is loaded” [S7]. History: fixed once via async init. Huge VM constructors (118/98/62 KB files) that eagerly build collections/templates re-create the same freeze on scene load (not just app start). | Apply the S1 pattern everywhere scene/preset load touches VM: `Task.Run` build → single collection assignment on UI [S1][S2]; incremental batch-50 + Yield for non-virtualized grids [S1]; measure with DevTools Performance tab [S1]. |
| R6 | **Binding-error tax**: each unresolved binding logs + retries [S7]; monolith VMs with renamed props are prime suspects; `RelativeSource.FindAncestor` compounds it [S7]. | Zero binding errors in Output/trace is a perf gate; compiled bindings (v12 default [S6]) turn these into build errors — keep `x:DataType` strict, OneTime/static for constants [S1]. |
| R7 | **A11y invisibility of canvas + icon buttons**: custom-drawn/graph controls need peers [S5]; EffectBrowser star (“StarGlyph” binding) and “+” buttons (axaml:131–140) have no text content → screen reader announces glyph/nothing without `AutomationProperties.Name` [S5]. Node graph keyboard operability (Tab/XYFocus [S9]) and HotKey equivalents for pointer drag [S10] are undocumented locally. | `AutomationProperties.Name` on every icon-only button; custom peer or labelled list-fallback for node selection; `LiveSetting=Polite` only for discrete status (never per-tick meters) [S5]; visible `:focus-visible` on all focusables [S9]. |
| R8 | **High-contrast bypass**: sampled EffectBrowser brushes are hardcoded hex (#242424/#D6D6D6/#050505) — ThemeDictionaries/DynamicResource switching [S11][S12] cannot reach them; Fluent palettes won’t save you [S12]. | Theme brushes via DynamicResource keys; add custom `HighContrast` ThemeVariant dict [S12]; canvas/non-XAML colors subscribe to `ActualThemeVariantChanged` [S12]; verify 4.5:1/3:1 [S5]. |
| R9 | **GPU cache stutter (28 MB default)** [S1] if Avalonia compositor is left at defaults while preview thumbnails/hover images churn; separate from GraphPipeline VRAM. | Consider `SkiaOptions.MaxGpuResourceSizeBytes` 256 MB on desktop [S1] *after* confirming composition mode (software vs GPU [S3]) — measure first (gap §6). |

---

## 6. Gaps (not answered by opened sources or local inspection)

1. No OpenVJ measurements: UI-thread frame time, Dispatcher queue depth, binding-error count,
   PropertyChanged/sec under audio/MIDI modulation, typical/max node+edge counts, palette size today
   vs roadmap. All “risk” severities above are structural, unquantified — profile (DevTools F12
   Performance / dotTrace [S1]) before prioritizing R1–R9.
2. Unknown Avalonia composition mode in the shipped build (software vs Direct3D GPU [S3]) and whether
   `SkiaOptions`/`CompositionOptions` are set (28 MB cache [S1], dirty-rect default [S1]).
3. Unknown whether compiled bindings are actually default-on in OpenVJ’s csproj (`AvaloniaUseCompiledBindingsByDefault`, `x:DataType` coverage) [S6] — grep of bindings for `ReflectionBinding`/`Mode=` usage not done in this lane.
4. Windows high-contrast *detection* API in Avalonia 12 (how OS HC maps to a ThemeVariant, if at all) not in opened pages — only the manual custom-variant mechanism [S12].
5. Screen-reader reality (Narrator/NVDA) on the real NodeCanvas/params UI untested; automation-peer
   coverage of custom controls uninventoried [S5].
6. DynamicData adoption cost/licensing and performance vs current VM filtering unmeasured [S21];
   TreeDataGrid Pro licensing decision pending [S7].
7. Whether `CompositionCustomVisualHandler` (render-thread [S4]) is viable for OpenVJ preview surfaces
   given the existing GraphPipeline single-GPU-owner invariant — needs platform-spike, not docs.

Skipped / not checked: no runtime profiling, no Narrator/NVDA/HC hands-on test, no csproj binding-mode
audit, no node-count telemetry — structural risks only (see §6).
