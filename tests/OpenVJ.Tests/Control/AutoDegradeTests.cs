using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Transport;
using Xunit;

namespace OpenVJ.Tests.Control;

public sealed class AutoDegradeTests
{
    [Fact]
    public void Observe_StepsDownAfterThreeOverBudgetWindowsAndRecoversAfterFiveSeconds()
    {
        FakeTimeProvider time = new();
        AutoDegradeController controller = new(time, budgetMs: 16.0);

        Assert.Equal(DegradeLevel.Full, controller.Level);
        Assert.Equal(1f, controller.ResolutionScale);

        controller.Observe(18.0);
        controller.Observe(19.0);
        Assert.Equal(DegradeLevel.Full, controller.Level);

        controller.Observe(20.0);
        Assert.Equal(DegradeLevel.HalfRes, controller.Level);
        Assert.Equal(0.5f, controller.ResolutionScale);

        // Next 3 over-budget windows step down to HalfResMaskQuarter -> MaskInterval 4.
        controller.Observe(17.5);
        controller.Observe(17.5);
        controller.Observe(17.5);
        Assert.Equal(DegradeLevel.HalfResMaskQuarter, controller.Level);
        Assert.Equal(4, controller.MaskInterval);

        // Headroom (<= 85% of 16 = 13.6) must hold for 5 full seconds before stepping up one tier.
        controller.Observe(10.0);
        time.Advance(TimeSpan.FromSeconds(4.5));
        controller.Observe(10.0);
        Assert.Equal(DegradeLevel.HalfResMaskQuarter, controller.Level);

        time.Advance(TimeSpan.FromSeconds(0.6));
        controller.Observe(10.0);
        Assert.Equal(DegradeLevel.HalfRes, controller.Level);

        time.Advance(TimeSpan.FromSeconds(5.1));
        controller.Observe(10.0);
        Assert.Equal(DegradeLevel.Full, controller.Level);
        Assert.Equal(string.Empty, controller.Label);
    }

    [Fact]
    public void SetBudgetMs_RetunesTriggerToPacingPeriod()
    {
        FakeTimeProvider time = new();
        AutoDegradeController controller = new(time, budgetMs: 16.67);

        // 30 fps pacing: 20 ms work p95 fits the 33.3 ms period and must never step down.
        controller.SetBudgetMs(1000.0 / 30);
        Assert.Equal(1000.0 / 30, controller.BudgetMs, precision: 6);
        controller.Observe(20.0);
        controller.Observe(20.0);
        controller.Observe(20.0);
        Assert.Equal(DegradeLevel.Full, controller.Level);

        // 144 fps pacing: the same 20 ms now blows the 6.9 ms period three windows running.
        controller.SetBudgetMs(1000.0 / 144);
        controller.Observe(20.0);
        controller.Observe(20.0);
        controller.Observe(20.0);
        Assert.Equal(DegradeLevel.HalfRes, controller.Level);
    }

    [Fact]
    public void Disabling_ResetsToFullImmediately()
    {
        FakeTimeProvider time = new();
        AutoDegradeController controller = new(time, budgetMs: 12.0);
        controller.Observe(15.0);
        controller.Observe(15.0);
        controller.Observe(15.0);
        Assert.Equal(DegradeLevel.HalfRes, controller.Level);

        controller.Enabled = false;
        Assert.Equal(DegradeLevel.Full, controller.Level);
        Assert.Equal(DegradeLevel.Full, controller.Observe(25.0));
    }
}
