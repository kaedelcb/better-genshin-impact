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
