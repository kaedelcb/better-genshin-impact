using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Mistletoe.Shared;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class ArtifactsGroupPurchasingIpcTests
{
    [Fact]
    public void SoloRequiresMatchingHudEvidenceAcrossFreshSamples()
    {
        Assert.True(ArtifactsGroupPurchasingGame.ConfirmSolo((0, 10), (0, 11)));
        Assert.True(ArtifactsGroupPurchasingGame.ConfirmSolo((0, null), (0, null)));
        Assert.False(ArtifactsGroupPurchasingGame.ConfirmSolo((2, 10), (2, 11)));
        Assert.Null(ArtifactsGroupPurchasingGame.ConfirmSolo((0, 10), (0, 10)));
        Assert.Null(ArtifactsGroupPurchasingGame.ConfirmSolo((0, 10), (2, 11)));
        Assert.Null(ArtifactsGroupPurchasingGame.ConfirmSolo((0, 10), (null, 11)));
    }

    [Fact]
    public async Task SoloQueryReportsExplicitUnknownWithoutGameCapture()
    {
        var response = await ArtifactsGroupPurchasingIpc.SoloAsync(
            InstanceIpcEnvelope.Request(ArtifactsGroupPurchasingIpc.SoloOperation), CancellationToken.None);
        Assert.True(response.Success);
        Assert.Equal(JTokenType.Null, response.Data!["solo"]!.Type);
    }

    [Fact]
    public void PurchaseStopAcrossProcessRestartRequiresTheSameMonotonicTimeline()
    {
        var frequency = System.Diagnostics.Stopwatch.Frequency;
        var wall = DateTime.UtcNow.Ticks;
        var recorded = $"{frequency}|{wall}|{frequency}";
        var after = wall + TimeSpan.TicksPerSecond;
        Assert.Equal(frequency, BetterGenshinImpact.Service.Execution.PurchaseManualStopHistory.ReadTimestamp(recorded, frequency * 2, after));
        Assert.Null(BetterGenshinImpact.Service.Execution.PurchaseManualStopHistory.ReadTimestamp(recorded, frequency * 2, after + TimeSpan.TicksPerDay));
        Assert.Null(BetterGenshinImpact.Service.Execution.PurchaseManualStopHistory.ReadTimestamp(recorded, frequency / 2, after));
    }

    [Fact]
    public async Task ManualHolderReleaseRejectsAnotherProcessBeforeTouchingTheGame()
    {
        var epoch = BetterGenshinImpact.Service.Execution.JobRegistry.CurrentEpoch;
        var request = InstanceIpcEnvelope.Request(ArtifactsGroupPurchasingIpc.ReleaseOperation,
            new { uid = "10005", bgiEpoch = new { processId = epoch.ProcessId + 1, epoch.StartTicksUtc }, expectedStopVersion = 0 });
        var reply = await ArtifactsGroupPurchasingIpc.ReleaseAfterManualActionAsync(request, CancellationToken.None);
        Assert.False(reply.Success);
    }

    [Fact]
    public async Task ManualHolderReleaseRejectsAnObsoleteStopVersionBeforeTouchingTheGame()
    {
        var epoch = BetterGenshinImpact.Service.Execution.JobRegistry.CurrentEpoch;
        var request = InstanceIpcEnvelope.Request(ArtifactsGroupPurchasingIpc.ReleaseOperation,
            new { uid = "10005", bgiEpoch = new { epoch.ProcessId, epoch.StartTicksUtc }, expectedStopVersion = -1 });
        var reply = await ArtifactsGroupPurchasingIpc.ReleaseAfterManualActionAsync(request, CancellationToken.None);
        Assert.False(reply.Success);
        Assert.Equal("manual_stop_fence", reply.ErrorCode);
    }

    [Fact]
    public async Task SameRoundRecoveryKeepsNativeReportsAndAcknowledgementsWithTheirOriginalJob()
    {
        var context = new PurchaseContext("retry-round", "x", "a", new Dictionary<string, string>
        { ["a"] = "a", ["x"] = "x", ["y"] = "y", ["z"] = "z" });
        IDisposable? Enter(string key) => ArtifactsGroupPurchasingIpc.Enter(InstanceIpcEnvelope.Request("ext.task.start",
            new { artifactsGroupPurchasing = context, idempotencyKey = key }));
        InstanceIpcEnvelope Exchange(string key, long acknowledged = 0, PurchaseSnapshot? snapshot = null) =>
            ArtifactsGroupPurchasingIpc.Exchange(InstanceIpcEnvelope.Request("ext.artifactsGroupPurchasing.exchange",
                new { roundId = context.RoundId, idempotencyKey = key, acknowledged, snapshot }));

        using (Enter("old-job"))
        {
            var old = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
            await old.Channel.ReportAsync(old.Context, new(ArtifactsGroupPurchasingPhase.Released), CancellationToken.None);
        }
        Assert.False(Exchange("new-job").Data!["active"]!.Value<bool>());

        using var replacement = Enter("new-job");
        var active = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
        await active.Channel.ReportAsync(active.Context, new(ArtifactsGroupPurchasingPhase.Positioned, 2), CancellationToken.None);
        Assert.False(Exchange("old-job", 1, new(true, [new("x", 4, PurchasePhase.Positioned)])).Data!["active"]!.Value<bool>());
        Assert.Null(await active.Channel.ReadAsync(active.Context, CancellationToken.None));
        Assert.Equal((int)PurchasePhase.Positioned, Assert.Single(Exchange("new-job").Data!["reports"]!)["report"]!["phase"]!.Value<int>());
    }

    [Fact]
    public async Task SegmentCheckpointWaitsForThisJobsAcknowledgementAndHonorsStop()
    {
        var context = new PurchaseContext("checkpoint", "a", "a", new Dictionary<string, string>
            { ["a"] = "a", ["x"] = "x", ["y"] = "y", ["z"] = "z" });
        using var scope = ArtifactsGroupPurchasingIpc.Enter(InstanceIpcEnvelope.Request("ext.task.start",
            new { artifactsGroupPurchasing = context, idempotencyKey = "current" }));
        var active = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
        InstanceIpcEnvelope Exchange(string? key, long acknowledged, PurchaseSnapshot? snapshot = null) => ArtifactsGroupPurchasingIpc.Exchange(
            InstanceIpcEnvelope.Request("ext.artifactsGroupPurchasing.exchange",
                new { roundId = context.RoundId, idempotencyKey = key, acknowledged, snapshot }));
        var actions = 0;
        async Task Start(string route, CancellationToken ct)
        {
            if (await active.Channel.CheckpointAsync(active.Context, new(ArtifactsGroupPurchasingPhase.RouteStarted, Route: route), ct))
                actions++;
        }
        var first = Start("高塔.json|第1段", default);
        Assert.Equal(0, actions);
        Assert.False(Exchange("old", 1).Data!["active"]!.Value<bool>());
        Assert.False(Exchange(null, 1).Data!["active"]!.Value<bool>());
        Assert.Single(Exchange("current", 100).Data!["reports"]!);
        Assert.False(first.IsCompleted);
        Assert.Empty(Exchange("current", 1).Data!["reports"]!);
        Assert.False(first.IsCompleted);
        Exchange("current", 1, new(true, [], UnconfirmedRoutes: ["高塔.json|第1段"]));
        await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, actions);
        using var stop = new CancellationTokenSource();
        var second = Start("高塔.json|第2段", stop.Token);
        Assert.Single(Exchange("current", 1).Data!["reports"]!);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Exchange("current", 2);
        var alreadyDone = Start("高塔.json|第3段", default);
        Exchange("current", 3, new(true, [], CompletedRoutes: ["高塔.json|第3段"]));
        await alreadyDone.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, actions);
    }

    [Fact]
    public async Task StandingCheckpointRequiresReceiptAndTheExactObservationForTheCurrentVisit()
    {
        var context = new PurchaseContext("standing-checkpoint", "x", "a", new Dictionary<string, string>
            { ["a"] = "a", ["x"] = "x", ["y"] = "y", ["z"] = "z" });
        using var scope = ArtifactsGroupPurchasingIpc.Enter(InstanceIpcEnvelope.Request("ext.task.start",
            new { artifactsGroupPurchasing = context, idempotencyKey = "holder" }));
        var active = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
        var prior = new PurchaseMember("x", 2, PurchasePhase.Positioned, true, Visit: 3, ObservationId: 7);
        JToken Exchange(long acknowledged, PurchaseMember member) => ArtifactsGroupPurchasingIpc.Exchange(
            InstanceIpcEnvelope.Request("ext.artifactsGroupPurchasing.exchange", new
            {
                roundId = context.RoundId, idempotencyKey = "holder", acknowledged,
                snapshot = new PurchaseSnapshot(true, [member])
            })).Data!["reports"]!;
        Assert.Empty(Exchange(0, prior));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var checkpoint = active.Channel.CheckpointAsync(active.Context,
            new(ArtifactsGroupPurchasingPhase.Positioned, 2, Visit: 3), timeout.Token);

        var entry = Assert.Single(Exchange(0, prior));
        Assert.Equal(8L, entry["report"]!["observationId"]!.Value<long>());
        var confirmed = prior with { ObservationId = 8 };
        Exchange(0, confirmed);
        Assert.False(checkpoint.IsCompleted);
        Assert.Empty(Exchange(1, prior));
        Assert.False(checkpoint.IsCompleted);
        Exchange(1, confirmed with { Visit = 2 });
        Assert.False(checkpoint.IsCompleted);
        Exchange(1, confirmed with { Seat = 4 });
        Assert.False(checkpoint.IsCompleted);
        Exchange(1, confirmed);
        Assert.True(await checkpoint);
    }

    [Fact]
    public async Task FreshStandingObservationsKeepTheirVisitAndRefreshAfterEachAcknowledgement()
    {
        var context = new PurchaseContext("standing", "x", "a", new Dictionary<string, string>
            { ["a"] = "a", ["x"] = "x", ["y"] = "y", ["z"] = "z" });
        using var scope = ArtifactsGroupPurchasingIpc.Enter(InstanceIpcEnvelope.Request("ext.task.start",
            new { artifactsGroupPurchasing = context, idempotencyKey = "holder" }));
        var active = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
        const long visit = (long)int.MaxValue + 55;
        JToken Exchange(long acknowledged, PurchaseSnapshot? snapshot = null) => ArtifactsGroupPurchasingIpc.Exchange(
            InstanceIpcEnvelope.Request("ext.artifactsGroupPurchasing.exchange",
                new { roundId = context.RoundId, idempotencyKey = "holder", acknowledged, snapshot })).Data!["reports"]!;
        Assert.Empty(Exchange(0, new(true, [new("x", 2, PurchasePhase.Positioned, true, Visit: visit)])));
        var current = await active.Channel.ReadAsync(active.Context, default);
        Assert.Equal(visit, Assert.Single(current!.Members).Visit);
        var standing = new ArtifactsGroupPurchasingReport(ArtifactsGroupPurchasingPhase.Positioned, 2, Visit: visit);
        for (var i = 1; i <= 3; i++)
        {
            await active.Channel.ReportAsync(active.Context, standing, default);
            var entry = Assert.Single(Exchange(i - 1));
            Assert.Equal((long)i, entry["sequence"]!.Value<long>());
            Assert.Equal(visit, entry["report"]!["visit"]!.Value<long>());
            Assert.Equal((long)i, entry["report"]!["observationId"]!.Value<long>());
            Assert.True(JToken.DeepEquals(entry, Assert.Single(Exchange(i - 1)))); // 同一份报告在确认前重传。
            Assert.Empty(Exchange(i));
        }
        await active.Channel.ReportAsync(active.Context, standing, default);
        await active.Channel.ReportAsync(active.Context, standing, default);
        Assert.Equal(5L, Assert.Single(Exchange(3))["sequence"]!.Value<long>());
        await active.Channel.ReportAsync(active.Context, new(ArtifactsGroupPurchasingPhase.LeftWorld, 2, Visit: visit), default);
        await active.Channel.ReportAsync(active.Context, standing with { Visit = visit + 1 }, default);
        Assert.Equal(new[] { visit, visit, visit + 1 }, Exchange(3).Select(r => r["report"]!["visit"]!.Value<long>()));
    }

    [Fact]
    public async Task ProjectedStandingKeepsItsOriginalDeadlineAndRestoredSequence()
    {
        var context = new PurchaseContext("freshness", "x", "a", new Dictionary<string, string>
        { ["a"] = "a", ["x"] = "x", ["y"] = "y", ["z"] = "z" });
        using var scope = ArtifactsGroupPurchasingIpc.Enter(InstanceIpcEnvelope.Request("ext.task.start",
            new { artifactsGroupPurchasing = context, idempotencyKey = "holder" }));
        var active = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
        var origin = new DateTime(2026, 12, 11, 1, 0, 0, DateTimeKind.Utc);
        var x = new PurchaseMember("x", 2, PurchasePhase.Positioned, true, Visit: 2, ObservationId: 55, PositionedAtUtc: origin);
        JToken Exchange(int seconds) => ArtifactsGroupPurchasingIpc.Exchange(InstanceIpcEnvelope.Request(
            "ext.artifactsGroupPurchasing.exchange", new { roundId = context.RoundId, idempotencyKey = "holder",
                snapshot = new PurchaseSnapshot(true, [x, new("y", 3, PurchasePhase.Positioned, true,
                    PositionedAtUtc: origin.AddSeconds(seconds))], ServerTimeUtc: origin.AddSeconds(seconds)) })).Data!["reports"]!;
        Exchange(1);
        Assert.Equal(ArtifactsGroupPurchasingPhase.Positioned, (await active.Channel.ReadAsync(active.Context, default))!.Members[0].Phase);
        Exchange(21);
        Exchange(1); // 旧快照迟到，不能复活已经过期的同一份站位。
        var stale = await active.Channel.ReadAsync(active.Context, default);
        Assert.Equal(ArtifactsGroupPurchasingPhase.Recovering, stale!.Members[0].Phase);
        Assert.Equal(ArtifactsGroupPurchasingPhase.Positioned, stale.Members[1].Phase);
        await active.Channel.ReportAsync(active.Context, new(ArtifactsGroupPurchasingPhase.Positioned,
            2, Visit: 2, ObservedAfterUtc: stale.ServerTimeUtc), default);
        var report = Assert.Single(Exchange(22))["report"]!.ToObject<PurchaseReport>()!;
        Assert.Equal(56L, report.ObservationId);
        Assert.Equal(stale.ServerTimeUtc, report.ObservedAfterUtc);
    }

    [Fact]
    public async Task ArrivalUpperBoundUsesTheAcknowledgedServerSampleAndSurvivesRetransmission()
    {
        var context = new PurchaseContext("arrival", "a", "a", new Dictionary<string, string>
        { ["a"] = "a", ["x"] = "x", ["y"] = "y", ["z"] = "z" });
        using var scope = ArtifactsGroupPurchasingIpc.Enter(InstanceIpcEnvelope.Request("ext.task.start",
            new { artifactsGroupPurchasing = context, idempotencyKey = "host" }));
        var active = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
        var origin = new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        JToken Exchange(int ack, int seconds) => ArtifactsGroupPurchasingIpc.Exchange(InstanceIpcEnvelope.Request(
            "ext.artifactsGroupPurchasing.exchange", new { roundId = context.RoundId, idempotencyKey = "host", acknowledged = ack,
                snapshot = new PurchaseSnapshot(true, [], ServerTimeUtc: origin.AddSeconds(seconds)) })).Data!["reports"]!;
        await active.Channel.ReportAsync(active.Context, new(ArtifactsGroupPurchasingPhase.HostReady), default);
        Assert.Single(Exchange(0, 0));
        Assert.Empty(Exchange(1, 1));
        await active.Channel.ReportAsync(active.Context, new(ArtifactsGroupPurchasingPhase.Collecting, 2, "x", Visit: 2), default);
        var arrival = Assert.Single(Exchange(1, 10))["report"]!.ToObject<PurchaseReport>()!;
        Assert.InRange(arrival.ObservedByUtc!.Value, origin.AddSeconds(1), origin.AddSeconds(10));
        Assert.Equal(arrival, Assert.Single(Exchange(1, 30))["report"]!.ToObject<PurchaseReport>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingTaskStartScopeAndLocalExchangeUseTheSameRoundAndPhase(bool handoffComplete)
    {
        var context = new PurchaseContext("fixture-round", "x", "a", new Dictionary<string, string>
        { ["a"] = "a", ["x"] = "x", ["y"] = "y", ["z"] = "z" });
        using var scope = ArtifactsGroupPurchasingIpc.Enter(InstanceIpcEnvelope.Request("ext.task.start", new { artifactsGroupPurchasing = context }));
        var active = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
        Assert.Equal("x", active.Context.LocalUid);
        Assert.Null(await active.Channel.ReadAsync(active.Context, CancellationToken.None));
        var phase = handoffComplete ? PurchasePhase.Releasing : PurchasePhase.Positioning;
        var snapshot = JObject.FromObject(new PurchaseSnapshot(true, [new("x", 2, phase,
            WasPositioned: handoffComplete, ReleaseRequested: handoffComplete, HandoffComplete: handoffComplete)]), InstanceIpcProtocol.Serializer);
        if (!handoffComplete) Assert.IsType<JObject>(Assert.Single(snapshot["members"]!)).Remove("handoffComplete");
        var update = ArtifactsGroupPurchasingIpc.Exchange(InstanceIpcEnvelope.Request("ext.artifactsGroupPurchasing.exchange",
            new { roundId = context.RoundId, snapshot, acknowledged = 0 }));
        Assert.True(update.Success);
        var received = await active.Channel.ReadAsync(active.Context, CancellationToken.None);
        var member = Assert.Single(received!.Members);
        Assert.Equal(2, member.Seat);
        Assert.Equal((ArtifactsGroupPurchasingPhase)phase, member.Phase);
        Assert.Equal(handoffComplete, member.HandoffComplete);
        await active.Channel.ReportAsync(active.Context, new(ArtifactsGroupPurchasingPhase.Positioned, 2), CancellationToken.None);
        var reports = ArtifactsGroupPurchasingIpc.Exchange(InstanceIpcEnvelope.Request("ext.artifactsGroupPurchasing.exchange",
            new { roundId = context.RoundId, acknowledged = 0 }));
        var entry = Assert.Single(reports.Data!["reports"]!);
        Assert.Equal((int)PurchasePhase.Positioned, entry["report"]!["phase"]!.Value<int>());
        var acknowledged = ArtifactsGroupPurchasingIpc.Exchange(InstanceIpcEnvelope.Request("ext.artifactsGroupPurchasing.exchange",
            new { roundId = context.RoundId, acknowledged = 1 }));
        Assert.Empty(acknowledged.Data!["reports"]!);
    }
}
