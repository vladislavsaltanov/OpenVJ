using System.Buffers.Binary;
using System.Text.RegularExpressions;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects;

/// <summary>
/// Generic param-driven catalog effect: one or two fullscreen SkSL passes plus a uniform block derived from
/// the declared params (declaration order, std140-aligned slot widths). Skia stays out of this assembly:
/// compilation arrives as <see cref="IEffectHost.CompileShader"/> when a node is instantiated, drawing as
/// <see cref="IRenderContext.DrawPass"/> once per frame.
/// </summary>
public sealed class SkSlEffect : IEffect, IDescribableEffect
{
    /// <summary>Child slot every single-input pass source declares and <c>DrawPass</c> binds.</summary>
    private const string SourceChild = "srcTex";
    private const int MaxInputPorts = 4;
    private const int MaxHistoryFrames = HistoryShaderChildren.MaxFrames;
    private static readonly EffectInputPort[] DefaultSingleInput = [new("in", "Вход", PortFallbackKind.Transparent)];
    private static readonly PortFallbackKind[] DefaultSingleFallback = [PortFallbackKind.Transparent];
    private static readonly string[] MultiSourceChildren = ["srcTex0", "srcTex1", "srcTex2", "srcTex3"];
    private static readonly Regex ShaderComments = new(@"//[^\r\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);

    private readonly string[] _passes;
    private readonly UniformField[] _layout;
    private readonly int[] _paramByteOffsets;
    private readonly GradientFieldBinding[] _gradientBindings;
    private readonly int _uniformSize;
    private readonly int _tempDivisor;
    private readonly int[] _resolutionSlots;
    private readonly int[] _assetSizeSlots;
    private readonly int[] _hasInputsSlots;
    private readonly int[] _phaseSlots;
    private readonly int[] _deltaTimeSlots;
    private readonly int _speedParamIndex;
    private EffectInputPort[] _inputPorts = DefaultSingleInput;
    private PortFallbackKind[] _fallbacks = DefaultSingleFallback;
    private int _historyFrames;

    /// <summary>Declares a single-pass effect; compilation happens in <see cref="Create"/>.</summary>
    public SkSlEffect(string id, string title, EffectCategory category, string sksl, params EffectParam[] parameters)
        : this(id, title, category, [sksl], parameters, 1)
    {
    }

    /// <summary>
    /// Two-pass declaration. <paramref name="tempDivisor"/> resizes the intermediate: 1 keeps the destination
    /// size, 2 rents a half-res texture (the pass sources scale their samples by the inverse factor).
    /// </summary>
    internal SkSlEffect(string id, string title, EffectCategory category, string[] passes,
        EffectParam[] parameters, int tempDivisor)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(title);
        ArgumentNullException.ThrowIfNull(passes);
        ArgumentNullException.ThrowIfNull(parameters);
        if (passes.Length is < 1 or > 2)
            throw new ArgumentException("An SkSL effect has one or two passes.", nameof(passes));
        if (tempDivisor < 1)
            throw new ArgumentOutOfRangeException(nameof(tempDivisor), tempDivisor, "Temp divisor must be positive.");

        foreach (string? pass in passes)
        {
            ArgumentException.ThrowIfNullOrEmpty(pass);
            // Fail at declaration time instead of rendering a black frame: DrawPass only binds this child.
            if (!pass.Contains(SourceChild, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Every pass source must declare and use the '{SourceChild}' shader child: {id}.",
                    nameof(passes));
            }
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (EffectParam parameter in parameters)
        {
            ArgumentNullException.ThrowIfNull(parameter);
            if (!ids.Add(parameter.Id))
                throw new ArgumentException($"Duplicate parameter id '{parameter.Id}' in {id}.", nameof(parameters));
        }

        Id = id;
        Title = title;
        Category = category;
        Params = [.. parameters];
        _passes = [.. passes];
        _tempDivisor = tempDivisor;
        _layout = BuildLayout(Params, out int uniformSize, out _paramByteOffsets, out _gradientBindings);
        _uniformSize = uniformSize;
        _resolutionSlots = AutoDrivenSlotsOf(Params, ResolutionId, ParamType.Vec2);
        _assetSizeSlots = AutoDrivenSlotsOf(Params, AssetSizeId, ParamType.Vec2);
        _maskSizeSlots = AutoDrivenSlotsOf(Params, MaskSizeId, ParamType.Vec2);
        _hasInputsSlots = AutoDrivenSlotsOf(Params, HasInputsId, ParamType.Color);
        _phaseSlots = AutoDrivenSlotsOf(Params, PhaseId, ParamType.Float);
        _deltaTimeSlots = AutoDrivenSlotsOf(Params, DeltaTimeId, ParamType.Float);
        _speedParamIndex = FindParamIndex(Params, "speed");
    }

    /// <summary>
    /// Declarations the instance keeps in sync with the frame size: <c>uResolution</c> is a Vec2 the engine
    /// cannot derive from <c>FrameContext</c> alone, so the node writes it on <c>Initialize</c>. A pixel-space
    /// effect that normalises by it stays resolution-independent instead of baking 720p constants.
    /// </summary>
    public const string ResolutionId = "uResolution";

    /// <summary>
    /// Auto-driven Vec2 uniform updated on each pass with the bound input texture pixel dimensions, or (0, 0) when
    /// no valid asset texture is bound so media generators fall back cleanly to their procedural placeholder.
    /// </summary>
    public const string AssetSizeId = "uAssetSize";

    /// <summary>
    /// Auto-driven Vec2 uniform updated on each pass with the active R8 mask bus slot pixel dimensions so
    /// unletterboxed masks from any aspect ratio sample 1:1 onto the composite canvas.
    /// </summary>
    public const string MaskSizeId = "uMaskSize";

    /// <summary>
    /// Auto-driven Vec4/Color uniform holding <c>1.0</c> per connected input port (<c>0..3</c>) and
    /// <c>0.0</c> when that port has no wired producer, allowing shaders to distinguish an unwired fallback
    /// from valid black/transparent video.
    /// </summary>
    public const string HasInputsId = "uHasInputs";

    /// <summary>
    /// Auto-driven scalar uniform integrating <c>dt * speed</c> per frame so speed modulation never rewinds
    /// animated procedural generators backwards in time.
    /// </summary>
    public const string PhaseId = "uPhase";

    /// <summary>
    /// Auto-driven scalar uniform receiving the wall-clock frame delta in seconds (clamped to 5 s on stalls),
    /// so time-based cleanup stays frame-rate independent.
    /// </summary>
    public const string DeltaTimeId = "uDeltaTime";

    /// <summary>Uniform names backing a <see cref="ParamType.Gradient"/> parameter inside SkSL shaders.</summary>
    public const string GradColorsId = "uGradColors";
    public const string GradPositionsId = "uGradPos";
    public const string GradCountId = "uGradCount";
    public const string GradStepId = "uGradStep";

    private readonly int[] _maskSizeSlots;

    private static int FindParamIndex(IReadOnlyList<EffectParam> parameters, string id)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            if (string.Equals(parameters[i].Id, id, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static int[] AutoDrivenSlotsOf(IReadOnlyList<EffectParam> parameters, string id, ParamType type)
    {
        List<int> slots = [];
        for (int i = 0; i < parameters.Count; i++)
        {
            if (parameters[i] is { AutoDriven: true } parameter
                && parameter.Type == type
                && string.Equals(parameter.Id, id, StringComparison.Ordinal))
            {
                slots.Add(i);
            }
        }

        return [.. slots];
    }

    public string Id { get; }

    public string Title { get; }

    public EffectCategory Category { get; }

    /// <summary>One-line explanation; empty until the catalog's description table is applied.</summary>
    public string Description { get; private set; } = string.Empty;

    public bool IsVisible { get; init; } = true;

    public IReadOnlyList<EffectInputPort> InputPorts => _inputPorts;

    public IReadOnlyList<EffectParam> Params { get; private set; }

    void IDescribableEffect.ApplyDescription(string summary, IReadOnlyDictionary<string, string> paramTexts)
    {
        Description = summary;
        Params = EffectDescriptionWriter.Describe(Params, paramTexts);
    }

    /// <summary>First pass source; the headless catalog test compiles it with <c>SKRuntimeEffect</c>.</summary>
    public string SkSl => _passes[0];

    /// <summary>
    /// Every pass source in draw order. A two-pass effect whose second stage fails to compile would ship
    /// uncaught if the tests only looked at <see cref="SkSl"/>, so the catalog test walks this list.
    /// </summary>
    public IReadOnlyList<string> Passes => _passes;

    /// <summary>
    /// Uniform fields in declaration order. Offsets use the std140 alignment SkSL applies to runtime-effect
    /// uniforms (float 4, float2 8, float3/float4 16); Texture/Curve params own no field.
    /// </summary>
    public ReadOnlySpan<UniformField> Layout => _layout;

    /// <summary>[Command] Stable child name for a multi-input pass port (<c>srcTex0</c>.. <c>srcTex3</c>).</summary>
    public static string MultiSourceChildName(int portIndex) => MultiSourceChildren[portIndex];

    /// <summary>
    /// [Command] Declares 1..4 named input ports with safe fallback textures. For 2..4 inputs the pass
    /// shader must declare <c>uniform shader srcTex0</c>.. <c>srcTex{N-1}</c>.
    /// </summary>
    public SkSlEffect WithInputs(params EffectInputPort[] ports)
    {
        ArgumentNullException.ThrowIfNull(ports);
        if (ports.Length is < 1 or > MaxInputPorts)
            throw new ArgumentOutOfRangeException(nameof(ports), ports.Length, "An effect declares 1..4 input ports.");

        if (ports.Length >= 2)
        {
            if (_passes.Length != 1)
                throw new InvalidOperationException("Multi-input ports are supported on single-pass effects only.");

            string shader = ShaderComments.Replace(_passes[0], string.Empty);
            for (int i = 0; i < ports.Length; i++)
            {
                string child = MultiSourceChildName(i);
                if (!DeclaresShaderChild(shader, child))
                {
                    throw new ArgumentException(
                        $"A {ports.Length}-input effect must declare the '{child}' shader child: {Id}.",
                        nameof(ports));
                }
            }
        }

        _inputPorts = [.. ports];
        _fallbacks = Array.ConvertAll(ports, static p => p.Fallback);
        return this;
    }

    /// <summary>
    /// [Command] Declares that this effect reads the history ring (spec §7.4 feedback pack), so the engine
    /// keeps <paramref name="frames"/> frames alive and the draw seam binds <c>histTex</c> .. <c>histTexN</c>.
    /// Call it at declaration time, before the first <see cref="Create"/>; the instance reads it once at construction.
    /// </summary>
    public SkSlEffect WithHistory(int frames)
    {
        if (frames is < 1 or > MaxHistoryFrames)
            throw new ArgumentOutOfRangeException(nameof(frames), frames, "History depth must be 1..16 frames.");
        if (_passes.Length != 1)
            throw new InvalidOperationException("History is supported on single-pass effects only.");
        string shader = ShaderComments.Replace(_passes[0], string.Empty);
        for (int i = 1; i <= frames; i++)
        {
            string child = HistoryChildName(i);
            if (!DeclaresShaderChild(shader, child))
            {
                throw new ArgumentException(
                    $"A {frames}-frame history effect must declare the '{child}' shader child: {Id}.",
                    nameof(frames));
            }
        }

        _historyFrames = frames;
        return this;
    }

    /// <summary>Child slot a feedback pass reads its previous frame through; bound by <c>DrawPass2</c>.</summary>
    public const string HistoryChild = "histTex";

    /// <summary>[Query] Stable child name for a committed history frame, where 1 is the newest frame.</summary>
    public static string HistoryChildName(int framesAgo) => HistoryShaderChildren.Name(framesAgo);

    private static bool DeclaresShaderChild(string shader, string child)
        => Regex.IsMatch(shader, $@"\buniform\s+shader\s+{Regex.Escape(child)}\s*;");

    /// <summary>Child slot a cutout pass reads the mask bus through; bound by every pass when declared.</summary>
    public const string MaskChild = "maskTex";

    /// <summary>[Command] Compiles every pass through the host and returns the per-node instance.</summary>
    public IEffectInstance Create(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.SupportsShaderLanguage(ShaderLanguage.SkSl))
            throw new NotSupportedException($"The active backend cannot compile SkSL, so {Id} cannot run.");

        ICompiledShader[] shaders = new ICompiledShader[_passes.Length];
        for (int i = 0; i < shaders.Length; i++)
            shaders[i] = host.CompileShader(_passes[i], ShaderLanguage.SkSl, _layout);

        return new Instance(this, shaders);
    }

    private readonly record struct GradientFieldBinding(
        string ParamId,
        GradientValue Default,
        int ColorsOffset,
        int PosOffset,
        int CountOffset,
        int StepOffset);

    private static UniformField[] BuildLayout(
        IReadOnlyList<EffectParam> parameters,
        out int size,
        out int[] paramByteOffsets,
        out GradientFieldBinding[] gradientBindings)
    {
        List<UniformField> fields = new(parameters.Count + 4);
        paramByteOffsets = new int[parameters.Count];
        Array.Fill(paramByteOffsets, -1);
        List<GradientFieldBinding> grads = [];
        int offset = 0;
        for (int i = 0; i < parameters.Count; i++)
        {
            EffectParam parameter = parameters[i];
            if (parameter.Type == ParamType.Gradient)
            {
                const int colorBytes = GradientValue.MaxStops * 4 * sizeof(float);
                const int posBytes = GradientValue.MaxStops * sizeof(float);
                int colorsOffset = offset;
                fields.Add(new UniformField(GradColorsId, ParamType.Gradient, colorsOffset, colorBytes));
                offset += colorBytes;

                int posOffset = offset;
                fields.Add(new UniformField(GradPositionsId, ParamType.Gradient, posOffset, posBytes));
                offset += posBytes;

                int countOffset = offset;
                fields.Add(new UniformField(GradCountId, ParamType.Float, countOffset, sizeof(float)));
                offset += sizeof(float);

                int stepOffset = offset;
                fields.Add(new UniformField(GradStepId, ParamType.Float, stepOffset, sizeof(float)));
                offset += sizeof(float);

                GradientValue defaultGrad = parameter.Default as GradientValue ?? GradientPresets.Thermal;
                grads.Add(new GradientFieldBinding(parameter.Id, defaultGrad, colorsOffset, posOffset, countOffset, stepOffset));
                continue;
            }

            int slots = ParamValue.SlotCountOf(parameter.Type);
            if (slots == 0)
                continue;

            int alignment = AlignmentOf(parameter.Type);
            offset = (offset + alignment - 1) / alignment * alignment;
            paramByteOffsets[i] = offset;
            fields.Add(new UniformField(parameter.Id, parameter.Type, offset, slots * sizeof(float)));
            offset += slots * sizeof(float);
        }

        size = offset;
        gradientBindings = grads.Count == 0 ? [] : [.. grads];
        return [.. fields];
    }

    /// <summary>
    /// Skia's runtime-effect uniforms pack tight: every declared slot starts where the previous one ended, with no
    /// std140 padding (a float3 after a float sits at offset 4, not 16). Verified against
    /// <c>SKRuntimeEffect.UniformSize</c> by <c>Layout_AlignsVec3AndColorPerStd140</c> — padding here would shift
    /// every later field and feed the shader garbage.
    /// </summary>
    private static int AlignmentOf(ParamType type) => sizeof(float);

    /// <summary>
    /// Per-node instance: one cached uniform block, repacked only when a declared slot actually changed, so the
    /// frame path allocates nothing.
    /// </summary>
    private sealed class Instance : IEffectInstance
    {
        private readonly SkSlEffect _owner;
        private readonly ICompiledShader[] _shaders;
        private readonly ParamValue[] _values;
        private readonly GradientValue?[] _activeGradients;
        private readonly byte[] _block;
        private int _width = 1;
        private int _height = 1;
        private double _lastTimeSeconds;
        private double _phase;
        private bool _hasLastTime;

        public Instance(SkSlEffect owner, ICompiledShader[] shaders)
        {
            _owner = owner;
            _shaders = shaders;
            _values = new ParamValue[owner.Params.Count];
            for (int i = 0; i < _values.Length; i++)
                _values[i] = ToValue(owner.Params[i]);

            _block = new byte[owner._uniformSize];
            _activeGradients = new GradientValue?[owner._gradientBindings.Length];
            Repack();
            for (int g = 0; g < owner._gradientBindings.Length; g++)
            {
                GradientValue initial = owner._gradientBindings[g].Default;
                _activeGradients[g] = initial;
                PackGradient(in owner._gradientBindings[g], initial);
            }
        }

        public int HistoryFramesRequired => _owner._historyFrames;

        // Derived from the declaration: any pass that samples the mask bus pays for the inference gate.
        public bool RequiresPersonMask
        {
            get
            {
                foreach (string pass in _owner._passes)
                {
                    if (pass.Contains(MaskChild, StringComparison.Ordinal))
                        return true;
                }

                return false;
            }
        }

        /// <summary>[Command] Declared order; a short span leaves the remaining params on their defaults.</summary>
        public void SetParams(ReadOnlySpan<ParamValue> values)
        {
            int count = Math.Min(values.Length, _values.Length);
            bool changed = false;
            for (int i = 0; i < count; i++)
            {
                if (IsAutoEngineSlot(i))
                    continue; // Initialize owns uResolution; ParamLayout defaults must never clobber it to (1,1)

                ParamValue value = values[i];
                ParamValue current = _values[i];
                if (current.X == value.X && current.Y == value.Y && current.Z == value.Z && current.W == value.W)
                    continue;

                _values[i] = value;
                changed = true;
            }

            if (changed)
                Repack();
        }

        /// <summary>[Command] Updates cached gradient uniform arrays only when stops or step mode changed.</summary>
        public void SetGradients(IReadOnlyDictionary<string, GradientValue>? gradients)
        {
            GradientFieldBinding[] bindings = _owner._gradientBindings;
            for (int i = 0; i < bindings.Length; i++)
            {
                GradientValue next = gradients is not null
                    && gradients.TryGetValue(bindings[i].ParamId, out GradientValue? found)
                    ? found
                    : bindings[i].Default;
                if (Equals(_activeGradients[i], next))
                    continue;

                _activeGradients[i] = next;
                PackGradient(in bindings[i], next);
            }
        }

        private bool IsAutoEngineSlot(int index)
            => ContainsSlot(_owner._resolutionSlots, index)
                || ContainsSlot(_owner._assetSizeSlots, index)
                || ContainsSlot(_owner._maskSizeSlots, index)
                || ContainsSlot(_owner._hasInputsSlots, index)
                || ContainsSlot(_owner._phaseSlots, index)
                || ContainsSlot(_owner._deltaTimeSlots, index);

        private static bool ContainsSlot(int[] slots, int index)
        {
            foreach (int slot in slots)
            {
                if (slot == index)
                    return true;
            }

            return false;
        }

        public void Initialize(in FrameInfo frame)
        {
            _width = Math.Max(1, frame.Width);
            _height = Math.Max(1, frame.Height);

            if (UpdateSlot(_owner._resolutionSlots, new ParamValue(_width, _height), components: 2))
                Repack();
        }

        private bool UpdateSlot(int[] slots, ParamValue value, int components)
        {
            bool changed = false;
            foreach (int slot in slots)
            {
                ParamValue cur = _values[slot];
                bool same = cur.X == value.X && cur.Y == value.Y
                    && (components < 4 || (cur.Z == value.Z && cur.W == value.W));
                if (same)
                    continue;

                _values[slot] = value;
                changed = true;
            }

            return changed;
        }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
        {
            Span<GpuTextureRef> single = stackalloc GpuTextureRef[1];
            single[0] = src;
            ProcessMulti(in ctx, render, single, dst);
        }

        public void ProcessMulti(in FrameContext ctx, IRenderContext render, ReadOnlySpan<GpuTextureRef> inputs, GpuTextureRef dst)
        {
            ArgumentNullException.ThrowIfNull(render);

            GpuTextureRef src = inputs.Length > 0 ? inputs[0] : default;
            if (_owner._assetSizeSlots.Length > 0)
            {
                ParamValue assetSize = src.IsValid ? new ParamValue(src.Width, src.Height) : default;
                if (UpdateSlot(_owner._assetSizeSlots, assetSize, components: 2))
                    Repack();
            }

            if (_owner._maskSizeSlots.Length > 0)
            {
                GpuTextureRef mask = render.GetMaskTexture();
                ParamValue maskSize = mask.IsValid ? new ParamValue(mask.Width, mask.Height) : new ParamValue(1f, 1f);
                if (UpdateSlot(_owner._maskSizeSlots, maskSize, components: 2))
                    Repack();
            }

            if (_owner._hasInputsSlots.Length > 0)
            {
                ParamValue flags = new(
                    inputs.Length > 0 && inputs[0].IsValid ? 1f : 0f,
                    inputs.Length > 1 && inputs[1].IsValid ? 1f : 0f,
                    inputs.Length > 2 && inputs[2].IsValid ? 1f : 0f,
                    inputs.Length > 3 && inputs[3].IsValid ? 1f : 0f);
                if (UpdateSlot(_owner._hasInputsSlots, flags, components: 4))
                    Repack();
            }

            if (_owner._phaseSlots.Length > 0 || _owner._deltaTimeSlots.Length > 0)
            {
                double dt = _hasLastTime ? Math.Clamp(ctx.TimeSeconds - _lastTimeSeconds, 0.0, 5.0) : 0.0;
                _hasLastTime = true;
                _lastTimeSeconds = ctx.TimeSeconds;
                if (_owner._phaseSlots.Length > 0)
                {
                    double speed = _owner._speedParamIndex >= 0 ? _values[_owner._speedParamIndex].X : 1.0;
                    _phase += dt * speed;
                    if (UpdateSlot(_owner._phaseSlots, ParamValue.Of((float)_phase), components: 1))
                        Repack();
                }

                if (_owner._deltaTimeSlots.Length > 0
                    && UpdateSlot(_owner._deltaTimeSlots, ParamValue.Of((float)dt), components: 1))
                {
                    Repack();
                }
            }

            if (_owner._inputPorts.Length >= 2)
            {
                int portCount = _owner._inputPorts.Length;
                Span<GpuTextureRef> buffer = stackalloc GpuTextureRef[MaxInputPorts];
                Span<GpuTextureRef> resolved = buffer[..portCount];
                for (int i = 0; i < portCount; i++)
                    resolved[i] = i < inputs.Length ? inputs[i] : default;

                render.DrawPassMulti(_shaders[0], resolved, _owner._fallbacks, dst, _block);
                return;
            }

            if (_shaders.Length == 1)
            {
                if (_owner._historyFrames > 0)
                {
                    // The engine owns the ring; an unusable ref is bound as the source by the backend, so a
                    // feedback node's first frame renders its input instead of failing.
                    if (_owner._historyFrames == 1)
                    {
                        render.DrawPass2(_shaders[0], src, render.GetHistoryFrame(1), dst, _block);
                        return;
                    }

                    Span<GpuTextureRef> history = stackalloc GpuTextureRef[MaxHistoryFrames];
                    for (int i = 0; i < _owner._historyFrames; i++)
                        history[i] = render.GetHistoryFrame(i + 1);
                    render.DrawPassHistory(_shaders[0], src, history[.._owner._historyFrames], dst, _block);
                    return;
                }

                render.DrawPass(_shaders[0], src, dst, _block);
                return;
            }

            int width = Math.Max(1, _width / _owner._tempDivisor);
            int height = Math.Max(1, _height / _owner._tempDivisor);
            GpuTextureRef temp = render.RentTempTexture(width, height);
            if (!temp.IsValid)
            {
                // Degrade, never fail: a pass scaled by tempDivisor > 1 (e.g. fx.kuwahara) expects a downscaled
                // intermediate in pass 2, so running pass 2 on full-res src would crop/zoom — blit passthrough instead.
                if (_owner._tempDivisor > 1)
                {
                    if (src.IsValid)
                        render.Blit(src, dst);
                    else
                        render.Clear(dst);
                }
                else
                    render.DrawPass(_shaders[1], src, dst, _block);
                return;
            }

            render.DrawPass(_shaders[0], src, temp, _block);
            render.DrawPass(_shaders[1], temp, dst, _block);
        }

        // Shaders are owned by the backend's compile cache; the instance owns nothing disposable.
        public void Dispose()
        {
        }

        private static ParamValue ToValue(EffectParam parameter) => parameter.Default switch
        {
            ParamValue value => value,
            float value => ParamValue.Of(value),
            int value => ParamValue.Of(value),
            double value => ParamValue.Of((float)value),
            bool value => ParamValue.Of(value ? 1f : 0f),
            _ => default,
        };

        private void Repack()
        {
            int[] offsets = _owner._paramByteOffsets;
            for (int i = 0; i < _values.Length; i++)
            {
                int offset = offsets[i];
                if (offset < 0)
                    continue;

                int bytes = ParamValue.SlotCountOf(_owner.Params[i].Type) * sizeof(float);
                ParamValue value = _values[i];
                BinaryPrimitives.WriteSingleLittleEndian(_block.AsSpan(offset), value.X);
                if (bytes >= 2 * sizeof(float))
                    BinaryPrimitives.WriteSingleLittleEndian(_block.AsSpan(offset + sizeof(float)), value.Y);
                if (bytes >= 3 * sizeof(float))
                    BinaryPrimitives.WriteSingleLittleEndian(_block.AsSpan(offset + 2 * sizeof(float)), value.Z);
                if (bytes >= 4 * sizeof(float))
                    BinaryPrimitives.WriteSingleLittleEndian(_block.AsSpan(offset + 3 * sizeof(float)), value.W);
            }
        }

        private void PackGradient(in GradientFieldBinding binding, GradientValue gradient)
        {
            Span<float> colors = stackalloc float[GradientValue.MaxStops * 4];
            Span<float> positions = stackalloc float[GradientValue.MaxStops];
            gradient.WriteUniformData(colors, positions, out float count, out float stepFlag);

            Span<byte> colorBytes = _block.AsSpan(binding.ColorsOffset, colors.Length * sizeof(float));
            for (int i = 0; i < colors.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(colorBytes[(i * sizeof(float))..], colors[i]);

            Span<byte> posBytes = _block.AsSpan(binding.PosOffset, positions.Length * sizeof(float));
            for (int i = 0; i < positions.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(posBytes[(i * sizeof(float))..], positions[i]);

            BinaryPrimitives.WriteSingleLittleEndian(_block.AsSpan(binding.CountOffset), count);
            BinaryPrimitives.WriteSingleLittleEndian(_block.AsSpan(binding.StepOffset), stepFlag);
        }
    }
}
