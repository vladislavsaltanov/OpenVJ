using System;
using System.Collections.Generic;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Track 4 description contract for the engine-owned node kinds: every modular control node and every Output
/// setting explains itself, because the palette, the card tooltip and the inspector read this text directly.
/// </summary>
public sealed class NodeDescriptionCoverageTests
{
    [Fact]
    public void EveryControlNode_HasANonEmptyDescription()
    {
        Assert.Equal(18, ControlNodeCatalog.All.Count);

        foreach (ControlNodeDescriptor descriptor in ControlNodeCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Description), descriptor.Id);
            Assert.True(ControlNodeCatalog.TryGet(descriptor.Id, out ControlNodeDescriptor resolved));
            Assert.Equal(descriptor.Description, resolved.Description);
        }
    }

    [Fact]
    public void EveryControlNodeParameter_HasANonEmptyDescription()
    {
        int total = 0;

        foreach (ControlNodeDescriptor descriptor in ControlNodeCatalog.All)
        {
            foreach (EffectParam parameter in descriptor.Params)
            {
                total++;
                Assert.False(string.IsNullOrWhiteSpace(parameter.Description),
                    $"{descriptor.Id}.{parameter.Id}");
            }
        }

        Assert.Equal(56, total);
    }

    [Fact]
    public void EveryOutputParameter_HasANonEmptyDescription()
    {
        IReadOnlyList<EffectParam> parameters = OutputNodeCatalog.Params;

        Assert.Equal(4, parameters.Count);
        Assert.All(parameters, parameter =>
            Assert.False(string.IsNullOrWhiteSpace(parameter.Description), parameter.Id));
    }

    [Fact]
    public void Descriptions_DoNotChangeDeclaredDefaultsOrRanges()
    {
        ControlNodeDescriptor sine = Assert.Single(
            ControlNodeCatalog.All, descriptor => descriptor.Id == ControlNodeCatalog.SineId);
        EffectParam rate = Assert.Single(sine.Params, parameter => parameter.Id == "rateHz");

        Assert.Equal("Частота", rate.Title);
        Assert.Equal(0.5f, Assert.IsType<float>(rate.Default));
        Assert.Equal(0.05f, rate.Min);
        Assert.Equal(16f, rate.Max);
        Assert.Contains("герц", rate.Description!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VirtualAudioDescriptors_StayTextFree()
    {
        // Source/Output audio pins are engine concepts: their text comes from the UI-side resolver.
        Assert.Equal(string.Empty, ControlNodeCatalog.SourceAudioDescriptor.Description);
        Assert.Equal(string.Empty, ControlNodeCatalog.OutputAudioDescriptor.Description);
    }
}
