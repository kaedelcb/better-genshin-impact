using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Gateway;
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
        Assert.Equal(2000, PickupStopWindow.RemainingWaitMs(16000, false, 0));
        Assert.Equal(0, PickupStopWindow.RemainingWaitMs(16000, true, 0));
        Assert.Equal(2500, PickupStopWindow.RemainingWaitMs(1500, false, 100));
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

    private static void StableEmpty(PickupWaypointProgress progress)
    {
        for (var i = 0; i < 3; i++) progress.Observe(new PickupRowObservation(true, []));
    }

    [Fact]
    public void BriefBlurRequiresStableEmptyOnBothSides()
    {
        using var progress = PickupWaypointProgress.TryBegin(1, counting: false)!;
        StableEmpty(progress);
        progress.BeginEmptyCheck();
        progress.ConfirmCollectionBaseline();
        progress.Observe(default);
        Assert.Null(progress.AcquisitionResult());
        StableEmpty(progress);
        Assert.False(progress.AcquisitionResult());
        progress.Observe(default);
        progress.Observe(new PickupRowObservation(true, [new PickupVisualRow(560, 123)]));
        StableEmpty(progress);
        Assert.Null(progress.AcquisitionResult());
    }

    [Fact]
    public void LongBlurAfterSkillCannotProveEmpty()
    {
        using var progress = PickupWaypointProgress.TryBegin(1, counting: false)!;
        StableEmpty(progress);
        progress.BeginEmptyCheck();
        progress.ConfirmCollectionBaseline();
        progress.Observe(default, frameTime: System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency);
        StableEmpty(progress);
        Assert.Null(progress.AcquisitionResult(out var reason));
        Assert.NotNull(reason);
    }

    [Theory]
    [InlineData(1, true, true)]
    [InlineData(1, false, false)]
    [InlineData(8, true, false)]
    public void FreshFramesWithoutMainUiOnlyRecoverWhenBriefAndFreeOfCandidates(
        int missedFrames, bool emptyPickupArea, bool confirmedEmpty)
    {
        using var progress = PickupWaypointProgress.TryBegin(1, counting: false)!;
        StableEmpty(progress);
        progress.BeginEmptyCheck();
        progress.ConfirmCollectionBaseline();
        var empty = new PickupRowObservation(true, []);
        var unrecognized = emptyPickupArea ? empty : new PickupRowObservation(true, [new PickupVisualRow(560, 123)]);
        var frameTime = System.Diagnostics.Stopwatch.GetTimestamp();
        var frameInterval = System.Diagnostics.Stopwatch.Frequency / 20;
        progress.ObserveFrame(empty, default, frameTime, 50);
        for (var frame = 1; frame <= missedFrames; frame++)
            progress.ObserveFrame(unrecognized, default, frameTime + frame * frameInterval, 50, mainUiRecognized: false);

        Assert.Null(progress.AcquisitionResult());
        for (var frame = missedFrames + 1; frame <= missedFrames + 3; frame++)
            progress.ObserveFrame(empty, default, frameTime + frame * frameInterval, 50);
        if (confirmedEmpty)
            Assert.False(progress.AcquisitionResult());
        else
            Assert.Null(progress.AcquisitionResult());
    }

    [Fact]
    public void MissingFreshFramesAfterSkillCannotProveEmpty()
    {
        using var progress = PickupWaypointProgress.TryBegin(1, counting: false)!;
        StableEmpty(progress);
        progress.BeginEmptyCheck();
        progress.ConfirmCollectionBaseline();
        var empty = new PickupRowObservation(true, []);
        var frameTime = System.Diagnostics.Stopwatch.GetTimestamp();
        progress.ObserveFrame(empty, default, frameTime, 50);
        progress.ObserveFrame(empty, default, frameTime + System.Diagnostics.Stopwatch.Frequency, 50);
        StableEmpty(progress);
        Assert.Null(progress.AcquisitionResult(out var reason));
        Assert.Equal("新截图间隔过长", reason);
    }

    [Fact]
    public void ApproachPickupSurvivesRendezvous()
    {
        using var progress = PickupWaypointProgress.TryBegin(1, counting: false)!;
        StableEmpty(progress);
        progress.BeginEmptyCheck();
        var row = new PickupRowObservation(true, [new PickupVisualRow(560, 321)]);
        progress.Observe(row);
        progress.Observe(row);
        progress.ConfirmCollectionBaseline();
        Assert.True(progress.AcquisitionResult());
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, true)]
    public async Task FirstRoundAcrossRoutesRequiresFourConfirmedEmptyReports(
        bool teammateEmpty, bool interruptedAfterSkill, bool briefMainUiMiss, bool skip)
    {
        string[] team = ["A", "B", "C", "D"];
        const string first = "2:09.json:9";
        const string second = "3:10.json:3";
        var world = new PickupRoundState();
        await using var client = new CoordinatorClient { _testIsConnectedOverride = true };
        await using var coordinator = new MultiplayerCoordinator(client, new SyncPointResolver(),
            new AutoHoeingConfig { EnablePickupStop = true }) { PositionRendezvousRound = 0 };
        var reports = new List<(string Point, string Previous, bool Empty)>();
        client.GetOrCreateGatewayForTest()._testInvokeOverride = (_, request, _) =>
        {
            var point = request.GetString("point");
            var previous = request.GetString("previous");
            var empty = request.GetBool("empty");
            reports.Add((point, previous, empty));
            foreach (var uid in team.Skip(1))
            {
                var otherEmpty = point == first || uid != "D" || teammateEmpty;
                world.Report(team, uid, point, point == second && otherEmpty ? first : "", otherEmpty, 0);
            }
            var decision = world.Report(team, "A", point, previous, empty, 1);
            return Task.FromResult(new GatewayEnvelope { Type = GatewayProtocol.MessageTypes.Response,
                Name = request.Name, Payload = GatewayEnvelope.ToPayload(new { decision }) });
        };
        Assert.False(await coordinator.ReportPickupAsync(first, "", false, null, default));
        using var window = new PickupStopWindow(coordinator);
        var skill = new Waypoint { Type = "target", Action = "combat_script", ActionParams = ";万叶 keydown(E)" };
        var tail = new Waypoint { Type = "target", Action = "combat_script", ActionParams = "wait(0.5)" };
        window.Approach(2, skill, tail, 3, 0, "10.json", false, default);
        var progress = PickupWaypointProgress.Capture()!;
        window.Arrive(2, true);
        progress.Observe(PickupRowObservation.Interrupted);
        StableEmpty(progress);
        window.ActionStarting();
        window.ActionFinished(true);
        Assert.False(await window.FinishAsync(2, default));
        if (interruptedAfterSkill) progress.Observe(PickupRowObservation.Interrupted);
        if (briefMainUiMiss)
        {
            progress.ObserveFrame(new PickupRowObservation(true, []), default,
                System.Diagnostics.Stopwatch.GetTimestamp(), 50, mainUiRecognized: false);
            Assert.Null(progress.AcquisitionResult());
        }
        StableEmpty(progress);
        window.Arrive(3, true);
        window.ActionStarting();
        window.ActionFinished(true);
        var finish = window.FinishAsync(3, default);
        while (!finish.IsCompleted)
        {
            StableEmpty(progress);
            await Task.Delay(50);
        }
        Assert.Equal(skip, await finish);
        Assert.Equal(skip, coordinator.PickupRoundEnded);
        Assert.Equal(2, reports.Count);
        Assert.Equal((second, interruptedAfterSkill ? "" : first, !interruptedAfterSkill), reports[1]);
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
