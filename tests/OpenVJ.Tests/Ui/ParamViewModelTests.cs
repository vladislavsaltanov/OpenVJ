using OpenVJ.Control.Commands;
using OpenVJ.Control.Midi;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Parameter formatting and packing (mockup requirement 3): the popover prints a value with the precision its step
/// declares, a vector exposes one addressable slot per component, and an enum exposes the contract's names.
/// </summary>
public sealed class ParamViewModelTests
{
    [Theory]
    [InlineData(0.01, 0.001, "0.010")]
    [InlineData(0.3, 0.01, "0.30")]
    [InlineData(16, 1, "16")]
    [InlineData(0.25, 0.25, "0.25")]
    [InlineData(-1.5, 0.5, "-1.5")]
    public void Scalar_UsesThePrecisionOfTheDeclaredStep(double value, double step, string expected)
        => Assert.Equal(expected, ParamFormat.Scalar(value, step));

    [Theory]
    [InlineData(0.001, 3)]
    [InlineData(0.01, 2)]
    [InlineData(0.25, 2)]
    [InlineData(0.5, 1)]
    [InlineData(1, 0)]
    [InlineData(16, 0)]
    [InlineData(0, 2)]
    public void DigitsOf_FollowsTheStep(double step, int expected)
        => Assert.Equal(expected, ParamFormat.DigitsOf(step));

    [Fact]
    public void FloatParam_ExposesASliderRangeAndItsSeedValue()
    {
        List<FrameCommand> sent = new();
        ParamViewModel param = ParamViewModel.Create(4, 0,
            new EffectParam("amount", ParamType.Float, "Amount", 0.2f, 0f, 0.5f, 0.001f),
            SceneNode.EmptyParams, command => sent.Add(command));

        Assert.True(param.ShowSlider);
        Assert.False(param.ShowEnum);
        Assert.False(param.ShowToggle);
        Assert.False(param.ShowVector);
        Assert.Equal(0d, param.Min);
        Assert.Equal(0.5d, param.Max);
        Assert.Equal("0.200", param.ValueText);

        param.Value = 0.75; // above Max: the control clamps before it queues
        Assert.Equal(0.5d, param.Value);
        Assert.Equal("0.500", param.ValueText);

        FrameCommand command = Assert.Single(sent);
        Assert.Equal(CommandKind.SetParam, command.Kind);
        Assert.Equal(4, command.Slot);
        Assert.Equal(0, command.ParamIndex);
        Assert.Equal(0.5f, command.Value);
    }

    [Fact]
    public void ToggleParam_SeedsFromTheDeclaredDefaultAndSendsOneOrZero()
    {
        List<FrameCommand> sent = new();
        ParamViewModel param = ParamViewModel.Create(2, 0,
            new EffectParam("release", ParamType.Toggle, "Release", true),
            SceneNode.EmptyParams, command => sent.Add(command));

        Assert.True(param.ShowToggle);
        Assert.True(param.IsChecked);

        param.IsChecked = false;

        FrameCommand command = Assert.Single(sent);
        Assert.Equal(0f, command.Value);
    }

    [Fact]
    public void EnumParam_OffersTheContractNamesAndSendsTheDeclaredEncoding()
    {
        EffectParam declaration = new("blendMode", ParamType.Enum, "Blend Mode", 0, 0f, 6f, 1f);
        ParamViewModel param = ParamViewModel.Create(5, 0, declaration, SceneNode.EmptyParams, _ => { });

        Assert.True(param.ShowEnum);
        Assert.Equal(Enum.GetValues<BlendMode>().Length, param.Options.Count);
        Assert.Equal("Normal", param.Options[0]);
        Assert.Equal("AlphaOver", param.Options[^1]);
        Assert.Equal(0, param.SelectedIndex);
    }

    [Fact]
    public void EnumParam_FitUsesNamedModesAndGenericEnumsFallBackToOrdinalLabels()
    {
        IReadOnlyList<string> fitOptions = ParamViewModel.EnumOptions(
            new EffectParam("fit", ParamType.Enum, "Fit", 0, 0f, 2f, 1f));
        IReadOnlyList<string> bayerOptions = ParamViewModel.EnumOptions(
            new EffectParam("bayerLevel", ParamType.Enum, "Bayer Level", 1, 0f, 2f, 1f));
        IReadOnlyList<string> genericOptions = ParamViewModel.EnumOptions(
            new EffectParam("palette", ParamType.Enum, "Palette", 0, 0f, 2f, 1f));

        Assert.Equal(new[] { "Cover", "Contain", "Stretch" }, fitOptions);
        Assert.Equal(new[] { "2x2", "4x4", "8x8" }, bayerOptions);
        Assert.Equal(new[] { "1", "2", "3" }, genericOptions);
    }

    [Fact]
    public void Vec2Param_ExposesOneAddressableSlotPerComponent()
    {
        List<FrameCommand> sent = new();
        ParamViewModel param = ParamViewModel.Create(3, 7,
            new EffectParam("pan", ParamType.Vec2, "Pan", new ParamValue(0.25f, -0.5f), -1f, 1f, 0.01f),
            SceneNode.EmptyParams, command => sent.Add(command));

        Assert.True(param.ShowVector);
        Assert.Equal(2, param.Components.Count);
        Assert.Equal("X", param.Components[0].Label);
        Assert.Equal("Y", param.Components[1].Label);
        Assert.Equal("0.25", param.Components[0].Text);

        param.Components[1].Text = "0.75";

        FrameCommand command = Assert.Single(sent);
        Assert.Equal(3, command.Slot);
        Assert.Equal(8, command.ParamIndex); // base slot 7 plus the Y component
        Assert.Equal(0.75f, command.Value);
    }

    [Fact]
    public void Vec2Param_IgnoresTextThatIsNotANumber()
    {
        List<FrameCommand> sent = new();
        ParamViewModel param = ParamViewModel.Create(0, 0,
            new EffectParam("pan", ParamType.Vec2, "Pan", new ParamValue(0f, 0f)),
            SceneNode.EmptyParams, command => sent.Add(command));

        param.Components[0].Text = "-";
        Assert.Empty(sent);

        param.Components[0].Text = "0.5";
        Assert.Single(sent);
    }

    [Fact]
    public void NodeOverrides_SeedTheControlInsteadOfTheDeclaredDefault()
    {
        SceneNode node = new("n_test", NodeKind.Effect, "fx.rgb_shift", true,
            new Dictionary<string, ParamValue>(StringComparer.Ordinal) { ["amount"] = 0.042f });

        ParamViewModel param = ParamViewModel.Create(0, 0,
            new EffectParam("amount", ParamType.Float, "Amount", 0.01f, 0f, 0.05f, 0.001f),
            node.Params, _ => { });

        Assert.Equal("0.042", param.ValueText);
    }

    [Fact]
    public void NodeParams_SkipsAutoDrivenAndUnexposedTypes()
    {
        InlineEffect effect = new(
            new EffectParam("amount", ParamType.Float, "Amount", 0.5f),
            new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
            new EffectParam("path", ParamType.Texture, "Image", 0f),
            new EffectParam("mode", ParamType.Enum, "Mode", 0, 0f, 1f, 1f));

        NodeViewModel node = new(0, new SceneNode("n_test", NodeKind.Effect, effect.Id, true, SceneNode.EmptyParams),
            "Test", true, _ => { }, _ => { });
        NodeParamsViewModel popover = new(node, effect, _ => { }, () => { });

        Assert.Equal(2, popover.Params.Count);
        Assert.Equal("Amount", popover.Params[0].Title);
        Assert.Equal("Mode", popover.Params[1].Title);
        Assert.Equal(0, popover.Params[1].SelectedIndex); // enum seeds from the declared default 0
        Assert.False(popover.HasHint);
    }

    [Fact]
    public void NodeParams_WithoutAnEffect_SaysSoInsteadOfShowingNothing()
    {
        NodeViewModel node = new(0, new SceneNode("n_src", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
            "Камера 1", false, _ => { }, _ => { });

        NodeParamsViewModel popover = new(node, null, _ => { }, () => { });

        Assert.Empty(popover.Params);
        Assert.False(popover.HasParams);
        Assert.True(popover.HasHint);
    }

    [Fact]
    public void VectorComponents_AndScalarParams_ExposeIncomingControlEdgeLanes()
    {
        InlineEffect effect = new(
            new EffectParam("amount", ParamType.Float, "Amount", 0.5f),
            new EffectParam("offset", ParamType.Vec2, "Offset", new ParamValue(0.1f, 0.2f), -1f, 1f, 0.01f),
            new EffectParam("tint", ParamType.Color, "Tint", new ParamValue(1f, 1f, 1f, 1f)));

        NodeViewModel node = new(0, new SceneNode("n_vec", NodeKind.Effect, effect.Id, true, SceneNode.EmptyParams),
            "Vec", true, _ => { }, _ => { });
        ControlEdge[] edges =
        [
            new("c_sin", "value", "n_vec", "amount", TargetComponent: 0, Amount: 0.4f),
            new("c_aud", "envelope", "n_vec", "offset", TargetComponent: 1, Amount: 0.6f),
            new("c_sin", "value", "n_vec", "tint", TargetComponent: 2, Amount: 0.3f),
        ];
        List<ControlEdge> updated = new();
        List<ControlEdge> deleted = new();

        NodeParamsViewModel popover = new(
            node, effect, _ => { }, () => { },
            incomingControlEdges: edges,
            resolveNodeTitle: id => id == "c_sin" ? "Синус" : "Аудио",
            onControlEdgeChanged: updated.Add,
            onControlEdgeDeleted: deleted.Add);

        ParamViewModel amount = popover.Params[0];
        Assert.True(amount.HasIncomingRoutes);
        ControlEdgeRouteViewModel amountRoute = Assert.Single(amount.IncomingRoutes);
        amountRoute.Amount = 0.85;
        // The declared 0..1 window caps the strength: base 0.5 leaves only 0.5 of upward travel.
        Assert.Equal(0.5f, updated[^1].Amount, 3);

        ParamViewModel offset = popover.Params[1];
        Assert.False(offset.HasIncomingRoutes);
        Assert.False(offset.Components[0].HasIncomingRoutes);
        Assert.True(offset.Components[1].HasIncomingRoutes);

        ParamViewModel tint = popover.Params[2];
        ControlEdgeRouteViewModel tintBlue = Assert.Single(tint.Components[2].IncomingRoutes);
        tintBlue.DeleteCommand.Execute(null);
        Assert.Single(deleted);
        Assert.False(tint.Components[2].HasIncomingRoutes);
    }

    [Fact]
    public void ControlNode_InspectsCatalogParamsWithNamedEnums()
    {
        SceneNode sine = new("c_sin", NodeKind.ControlSource, ControlNodeCatalog.SineId, true,
            ControlNodeCatalog.DefaultParamsFor(ControlNodeCatalog.SineId));
        NodeViewModel vm = new(0, sine, "Синус / LFO", true, _ => { }, _ => { });

        NodeParamsViewModel popover = new(vm, null, _ => { }, () => { });

        Assert.True(popover.HasParams);
        ParamViewModel shape = popover.Params[0];
        Assert.True(shape.ShowEnum);
        Assert.Contains("Sine", shape.Options);
        Assert.Contains("Triangle", shape.Options);
    }

    [Fact]
    public void MidiLearn_SecondClickCancelsAndUnbindClearsBinding()
    {
        ControlRouter router = new();
        InlineEffect effect = new(new EffectParam("amount", ParamType.Float, "Amount", 0.5f));
        NodeViewModel node = new(0, new SceneNode("n_eff", NodeKind.Effect, effect.Id, true, SceneNode.EmptyParams),
            "Eff", true, _ => { }, _ => { });
        NodeParamsViewModel popover = new(
            node,
            effect,
            _ => { },
            () => { },
            beginLearn: t => router.BeginLearn(t),
            cancelLearn: router.CancelLearn,
            queryBinding: t => router.Bindings.FirstOrDefault(b => b.Target == t)?.Binding,
            unbind: t => router.Unbind(t),
            getPendingLearn: () => router.PendingLearn);

        ParamViewModel param = popover.Params[0];
        param.LearnCommand.Execute(null);
        Assert.True(param.IsLearning);
        Assert.Equal("Ждёт...", param.LearnText);
        Assert.NotNull(router.PendingLearn);

        // Repeat click cancels active Learn cleanly.
        param.LearnCommand.Execute(null);
        Assert.False(param.IsLearning);
        Assert.Equal("MIDI", param.LearnText);
        Assert.Null(router.PendingLearn);

        // Existing binding displays CC and Unbind removes it cleanly.
        ControlTarget target = new(ControlTargetKind.NodeParam, "n_eff", "amount", 0);
        router.Bind(target, new ControlBinding("", MidiKind.ControlChange, 1, 21, BindMode.Direct));
        popover.RefreshLearnState(null);
        Assert.True(param.HasBinding);
        Assert.Equal("CC #21", param.LearnText);

        param.UnbindCommand.Execute(null);
        Assert.False(param.HasBinding);
        Assert.Equal("MIDI", param.LearnText);
        Assert.Empty(router.Bindings);
    }

    [Fact]
    public void SourceInspector_ShowsFullVideoPathDetailsInsidePopup()
    {
        const string filePath = @"C:\clips\folder\sample_clip.mp4";
        NodeViewModel node = new(0, new SceneNode("n_vid", NodeKind.Source, $"src.file:{filePath}", true, SceneNode.EmptyParams),
            "Видео", false, _ => { }, _ => { });
        NodeParamsViewModel popover = new(node, null, _ => { }, () => { }, changeSource: _ => { });

        Assert.True(popover.IsSourceNode);
        Assert.Equal("Видео", popover.Title);
        Assert.Contains("sample_clip.mp4", popover.SourceDetailsText, StringComparison.Ordinal);
        Assert.Contains(filePath, popover.SourceDetailsText, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiRouteAccordion_CollapsesExtraRoutesAndTracksExclusiveSelection()
    {
        EffectParam decl = new("amount", ParamType.Float, "Amount", 0.5f, 0f, 1f, 0.01f);
        List<ControlEdge> edited = new();
        ControlEdge[] edges =
        [
            new ControlEdge("c1", "value", "n_eff", "amount", Amount: 0.25f, Bipolar: false),
            new ControlEdge("c2", "value", "n_eff", "amount", Amount: 0.35f, Bipolar: false),
        ];

        ParamViewModel param = ParamViewModel.Create(
            0, 0, decl, SceneNode.EmptyParams, _ => { },
            incomingControlEdges: edges,
            resolveNodeTitle: id => id,
            onControlEdgeChanged: e => edited.Add(e),
            onControlEdgeDeleted: _ => { });

        Assert.Equal(2, param.IncomingRoutes.Count);
        Assert.True(param.IncomingRoutes[0].IsSelected);
        Assert.True(param.IncomingRoutes[0].IsExpanded);
        Assert.False(param.IncomingRoutes[1].IsSelected);
        Assert.False(param.IncomingRoutes[1].IsExpanded);

        // Clicking header of route 2 selects it exclusively and expands it.
        param.IncomingRoutes[1].ToggleExpandCommand.Execute(null);
        Assert.False(param.IncomingRoutes[0].IsSelected);
        Assert.True(param.IncomingRoutes[1].IsSelected);
        Assert.True(param.IncomingRoutes[1].IsExpanded);
        Assert.Equal("×0.35", param.IncomingRoutes[1].CompactAmountText);

        // Band edge change targets the newly selected second route.
        param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(IsLow: false, Value: 0.9));
        Assert.Contains(edited, e => e.FromInstanceId == "c2");
    }

    [Fact]
    public void ComponentText_AcceptsCommaDecimals()
    {
        List<FrameCommand> sent = new();
        ParamViewModel param = ParamViewModel.Create(2, 4,
            new EffectParam("pan", ParamType.Vec2, "Pan", new ParamValue(0.25f, 0.5f), -1f, 1f, 0.01f),
            SceneNode.EmptyParams, command => sent.Add(command));

        param.Components[0].Text = "0,75";

        FrameCommand command = Assert.Single(sent);
        Assert.Equal(4, command.ParamIndex);
        Assert.Equal(0.75f, command.Value, 4);
    }

    [Fact]
    public void ParamSlider_SnapToStepAndHitBandEdge_BehaviorIsDeterministic()
    {
        Assert.Equal(5d, ParamSlider.SnapToStep(4.7d, 2d, 16d, 1d));
        Assert.Equal(2d, ParamSlider.SnapToStep(1.2d, 2d, 16d, 1d));
        Assert.Equal(0.35d, ParamSlider.SnapToStep(0.348d, 0d, 1d, 0.05d));
        Assert.Equal(0.348d, ParamSlider.SnapToStep(0.348d, 0d, 1d, 0d));

        // Thumb within 8px beats a nearby band tick.
        Assert.Equal(0, ParamSlider.HitBandEdge(x: 52, loX: 50, hiX: 90, valueX: 50));
        Assert.Equal(-1, ParamSlider.HitBandEdge(x: 49, loX: 50, hiX: 90, valueX: 80));
        Assert.Equal(1, ParamSlider.HitBandEdge(x: 91, loX: 50, hiX: 90, valueX: 20));
    }

    [Fact]
    public void ControlEdgeRouteViewModel_ExposesInvertAndRangeReadouts()
    {
        List<ControlEdge> edits = new();
        ControlEdge edge = ControlEdge.ForParam("c1", "value", "n_eff", "amount");
        ControlEdgeRouteViewModel route = new(edge, "LFO · value", edits.Add, _ => { });

        Assert.False(route.Invert);
        Assert.Equal("0.00", route.RangeMinText);
        Assert.Equal("1.00", route.RangeMaxText);

        route.RangeMin = 0.25;
        route.RangeMax = 0.85;
        route.Invert = true;

        Assert.Equal("0.25", route.RangeMinText);
        Assert.Equal("0.85", route.RangeMaxText);
        Assert.True(edits[^1].Invert);
        Assert.Equal(0.25f, edits[^1].RangeMin, 3);
        Assert.Equal(0.85f, edits[^1].RangeMax, 3);
    }

    [Fact]
    public void EnumOptions_PrefersDeclaredEnumLabelsWhenProvided()
    {
        EffectParam param = new("mathOp", ParamType.Enum, "Operation", 0, 0f, 2f, 1f,
            EnumLabels: ["Add", "Subtract", "Multiply"]);

        IReadOnlyList<string> options = ParamViewModel.EnumOptions(param);

        Assert.Equal(["Add", "Subtract", "Multiply"], options);
    }

    [Fact]
    public void GradientParam_ShowsGradientEditorAndForwardsUpdates()
    {
        EffectParam param = new("gradient", ParamType.Gradient, "Gradient", GradientPresets.Duotone);
        List<(string Id, GradientValue Grad)> changes = [];
        ParamViewModel vm = ParamViewModel.Create(
            0, 0, param, new Dictionary<string, ParamValue>(), _ => { },
            currentGradient: GradientPresets.CyberNeon,
            onGradientChanged: (id, g) => changes.Add((id, g)));

        Assert.True(vm.ShowGradient);
        Assert.False(vm.ShowColor);
        Assert.False(vm.ShowSlider);
        Assert.Equal(GradientPresets.CyberNeon, vm.Gradient);

        vm.Gradient = GradientPresets.Rainbow;
        Assert.Single(changes);
        Assert.Equal(("gradient", GradientPresets.Rainbow), changes[0]);

        vm.ResetToDefaultCommand.Execute(null);
        Assert.Equal(GradientPresets.Duotone, vm.Gradient);
    }

    [Fact]
    public void ResetToDefaultCommand_RestoresScalarEnumToggleColorAndVector()
    {
        List<FrameCommand> commands = [];
        List<(string Id, ParamValue Value)> edits = [];

        EffectParam scalarParam = new("scale", ParamType.Float, "Scale", 1f, 0.1f, 8f, 0.01f);
        ParamViewModel scalar = ParamViewModel.Create(
            1, 0, scalarParam, new Dictionary<string, ParamValue> { ["scale"] = new(3.5f) },
            commands.Add, onParamChanged: (id, v) => edits.Add((id, v)));
        Assert.Equal(3.5, scalar.Value, 4);
        scalar.ResetToDefaultCommand.Execute(null);
        Assert.Equal(1.0, scalar.Value, 4);
        Assert.Equal(1f, commands[^1].Value, 4);

        EffectParam enumParam = new("wrap", ParamType.Enum, "Wrap", 1f, 0f, 2f, 1f, EnumLabels: ["Clamp", "Repeat", "PingPong"]);
        ParamViewModel enumVm = ParamViewModel.Create(
            1, 1, enumParam, new Dictionary<string, ParamValue> { ["wrap"] = new(2f) },
            commands.Add, onParamChanged: (id, v) => edits.Add((id, v)));
        Assert.Equal(2, enumVm.SelectedIndex);
        enumVm.ResetToDefaultCommand.Execute(null);
        Assert.Equal(1, enumVm.SelectedIndex);

        EffectParam toggleParam = new("invert", ParamType.Toggle, "Invert", 0f, 0f, 1f, 1f);
        ParamViewModel toggle = ParamViewModel.Create(
            1, 2, toggleParam, new Dictionary<string, ParamValue> { ["invert"] = new(1f) },
            commands.Add, onParamChanged: (id, v) => edits.Add((id, v)));
        Assert.True(toggle.IsChecked);
        toggle.ResetToDefaultCommand.Execute(null);
        Assert.False(toggle.IsChecked);

        EffectParam colorParam = new("tint", ParamType.Color, "Tint", new ParamValue(0.2f, 0.4f, 0.6f, 1f));
        ParamViewModel color = ParamViewModel.Create(
            1, 3, colorParam, new Dictionary<string, ParamValue> { ["tint"] = new(1f, 0f, 0f, 0.5f) },
            commands.Add, onParamChanged: (id, v) => edits.Add((id, v)));
        color.ResetToDefaultCommand.Execute(null);
        Assert.Equal(0.2f, color.ColorR, 4);
        Assert.Equal(0.4f, color.ColorG, 4);
        Assert.Equal(0.6f, color.ColorB, 4);
        Assert.Equal(1.0f, color.ColorA, 4);

        EffectParam vecParam = new("center", ParamType.Vec2, "Center", new ParamValue(0.5f, 0.25f), 0f, 1f, 0.01f);
        ParamViewModel vec = ParamViewModel.Create(
            1, 7, vecParam, new Dictionary<string, ParamValue> { ["center"] = new(0.9f, 0.1f) },
            commands.Add, onParamChanged: (id, v) => edits.Add((id, v)));
        vec.ResetToDefaultCommand.Execute(null);
        Assert.Equal("0.50", vec.Components[0].Text);
        Assert.Equal("0.25", vec.Components[1].Text);
        Assert.Contains(edits, e => e.Id == "center" && MathF.Abs(e.Value.X - 0.5f) < 1e-4f && MathF.Abs(e.Value.Y - 0.25f) < 1e-4f);
    }

    [Fact]
    public void TrySetValueFromText_AcceptsDotCommaClampsRangeAndRejectsInvalid()
    {
        List<FrameCommand> commands = [];
        EffectParam param = new("offset", ParamType.Float, "Offset", 0f, -2f, 2f, 0.005f);
        ParamViewModel vm = ParamViewModel.Create(0, 0, param, SceneNode.EmptyParams, commands.Add);

        Assert.True(vm.TrySetValueFromText(" 0,75 "));
        Assert.Equal(0.75, vm.Value, 4);
        Assert.Equal("0.750", vm.ValueText);

        Assert.True(vm.TrySetValueFromText("-0.125"));
        Assert.Equal(-0.125, vm.Value, 4);
        Assert.Equal("-0.125", vm.FormatEditableValue());

        // Finer precision than display step is preserved for subsequent inline edits.
        Assert.True(vm.TrySetValueFromText("0.1234"));
        Assert.Equal("0.1234", vm.FormatEditableValue());

        Assert.True(vm.TrySetValueFromText("99"));
        Assert.Equal(2.0, vm.Value, 4);

        Assert.True(vm.TrySetValueFromText("-99"));
        Assert.Equal(-2.0, vm.Value, 4);

        int countBeforeInvalid = commands.Count;
        Assert.False(vm.TrySetValueFromText("not-a-number"));
        Assert.False(vm.TrySetValueFromText("NaN"));
        Assert.False(vm.TrySetValueFromText("   "));
        Assert.Equal(-2.0, vm.Value, 4);
        Assert.Equal(countBeforeInvalid, commands.Count);
    }

    private sealed class InlineEffect : IEffect
    {
        private readonly EffectParam[] _parameters;

        public InlineEffect(params EffectParam[] parameters) => _parameters = parameters;

        public string Id => "test.inline";

        public string Title => "Inline";

        public EffectCategory Category => EffectCategory.Stylize;

        public IReadOnlyList<EffectParam> Params => _parameters;

        public IEffectInstance Create(IEffectHost host) => throw new NotSupportedException("declarations only");
    }
}
