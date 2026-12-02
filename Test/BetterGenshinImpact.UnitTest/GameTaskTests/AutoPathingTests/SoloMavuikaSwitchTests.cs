using BetterGenshinImpact.GameTask.AutoPathing;
using static BetterGenshinImpact.GameTask.AutoPathing.SoloMavuikaSwitch;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class SoloMavuikaSwitchTests
{
    [Fact]
    public void HealthyTargetDoesNotSendInput()
    {
        Assert.Equal(Step.Ready, new SoloMavuikaSwitch(2).Observe(Frame.Active, true));
    }

    [Fact]
    public void OnlyFreshTargetHudResumesAfterRevival()
    {
        var attempt = new SoloMavuikaSwitch(2);
        Assert.Equal(Step.Confirm, attempt.Observe(Frame.Revive, true));
        Assert.Equal(Step.Wait, attempt.Observe(Frame.Unknown, true));
        Assert.Equal(Step.Switch, attempt.Observe(Frame.Other, true));
        Assert.Equal(Step.Ready, attempt.Observe(Frame.Active, true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void StillReviveAfterLastAllowedConfirmImmediatelyHandsOff(int remaining)
    {
        var attempt = new SoloMavuikaSwitch(remaining);
        for (var i = 0; i < remaining; i++) Assert.Equal(Step.Confirm, attempt.Observe(Frame.Revive, true));
        Assert.Equal(Step.Statue, attempt.Observe(Frame.Revive, true));
    }

    [Fact]
    public void OrdinarySwitchFailureFallsBackWithoutMedicineOrTeleport()
    {
        var attempt = new SoloMavuikaSwitch(0);
        for (var i = 0; i < 3; i++) Assert.Equal(Step.Switch, attempt.Observe(Frame.Other, true));
        Assert.Equal(Step.Walk, attempt.Observe(Frame.Other, true));
        Assert.Equal(Step.Walk, new SoloMavuikaSwitch(2).Observe(Frame.Other, false));
    }

    [Fact]
    public void DisappearingPopupIsNotAConfirmedFailureEvenAtCap()
    {
        var attempt = new SoloMavuikaSwitch(1);
        Assert.Equal(Step.Confirm, attempt.Observe(Frame.Revive, true));
        for (var i = 0; i < 3; i++) Assert.Equal(Step.Wait, attempt.Observe(Frame.Unknown, true));
        Assert.Equal(Step.Walk, attempt.Observe(Frame.Unknown, true));
    }
}
