using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BgiCoordinatorServer.Services;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

[Collection("GlobalUserRoot")]
public sealed class PickupStopTests
{
    [Theory]
    [InlineData(";万叶 attack(0.02),keydown(E),wait(0.47),keyup(E),attack(0.2);雷泽 e(hold);wait(0.5)", true, false)]
    [InlineData(";万叶 keydown(E),wait(0.47),keyup(E)", true, false)]
    [InlineData(";万叶 attack(0.02);雷泽 e(hold)", false, false)]
    [InlineData("wait(0.5)", false, true)]
    [InlineData("keydown(w),wait(0.3),dash,keyup(w)", false, false)]
    public void OnlyCollectionOpensWindow(string script, bool collection, bool tail)
    {
        var p = new Waypoint { Type = "target", Action = "combat_script", ActionParams = script };
        Assert.Equal(collection, PickupStopWindow.IsCollection(p));
        Assert.Equal(tail, PickupStopWindow.IsTail(p));
        p.Type = "path";
        Assert.False(PickupStopWindow.IsCollection(p));
    }

    [Fact]
    public void LateRowCancelsOnlyExtraWait()
    {
        Assert.Equal(1500, PickupStopWindow.RemainingWaitMs(2500, false));
        Assert.Equal(0, PickupStopWindow.RemainingWaitMs(4300, false));
        using var progress = PickupWaypointProgress.TryBegin(1, counting: false)!;
        var empty = new PickupRowObservation(true, []);
        for (var i = 0; i < 3; i++) progress.Observe(empty);
        progress.BeginEmptyCheck();
        progress.Observe(empty);
        Assert.False(progress.AcquisitionResult());
        var row = new PickupRowObservation(true, [new PickupVisualRow(560, 456)]);
        progress.Observe(row);
        Assert.Null(progress.AcquisitionResult());
        progress.Observe(row);
        Assert.True(progress.AcquisitionResult());
        Assert.Equal(0, PickupStopWindow.RemainingWaitMs(3100, progress.Count > 0));
    }

    [Fact]
    public void UnavailableOrInterruptedFramesNeverProveEmpty()
    {
        using var progress = PickupWaypointProgress.TryBegin(1, counting: false)!;
        var empty = new PickupRowObservation(true, []);
        for (var i = 0; i < 3; i++) progress.Observe(empty);
        progress.BeginEmptyCheck();
        progress.Observe(PickupRowObservation.Interrupted);
        for (var i = 0; i < 4; i++) progress.Observe(empty);
        Assert.Null(progress.AcquisitionResult());
    }

    [Fact]
    public void AllExecutorsMustConfirmSamePairIncludingAcrossRoutes()
    {
        string[] team = ["A", "B"];
        var world = new PickupRoundState();
        foreach (var uid in team) Assert.Equal("continue", world.Report(team, uid, "07:5", "", true, 0));
        Assert.Equal("pending", world.Report(team, "A", "07:10", "07:5", true, 1));
        Assert.Equal("continue", world.Report(team, "B", "07:10", "", false, 2));
        Assert.Equal("continue", world.Report(team, "A", "07:10", "07:5", true, 3));
        Assert.Equal("continue", world.Report(team, "A", "08:3", "07:10", true, 4));
        Assert.Equal("continue", world.Report(team, "B", "08:3", "", true, 5));
        Assert.Equal("pending", world.Report(team, "A", "08:8", "08:3", true, 6));
        Assert.Equal("pending", world.Report(team, "A", "08:8", "08:3", true, 7));
        Assert.Equal("skip", world.Report(team, "B", "08:8", "08:3", true, 8));
        Assert.Equal("skip", world.Report(team, "A", "08:8", "08:3", true, 9));
        var next = new PickupRoundState();
        Assert.Equal("continue", next.Report(team, "A", "08:8", "08:3", true, 10));
    }

    [Fact]
    public void StaleMissingOrDifferentPointCannotTriggerSkip()
    {
        string[] team = ["A", "B"];
        var world = new PickupRoundState();
        foreach (var uid in team) world.Report(team, uid, "07:10", "", true, 0);
        Assert.Equal("pending", world.Report(team, "A", "08:3", "07:10", true, 5));
        Assert.Equal("continue", world.Report(team, "B", "08:3", "07:10", true, 15005));
        Assert.Equal("continue", world.Report(team, "A", "08:3", "07:10", true, 15006));
        Assert.Equal("pending", world.Report(team, "A", "08:8", "08:3", true, 15007));
        Assert.Equal("continue", world.Report(team, "B", "08:8", "07:10", true, 15008));
    }
}
