using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Mistletoe.Shared;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class ArtifactsGroupPurchasingIpcTests
{
    [Fact]
    public async Task ExistingTaskStartScopeAndLocalExchangeUseTheSameRoundAndPhase()
    {
        var context = new PurchaseContext("fixture-round", "x", "a", new Dictionary<string, string>
        { ["a"] = "a", ["x"] = "x", ["y"] = "y", ["z"] = "z" });
        using var scope = ArtifactsGroupPurchasingIpc.Enter(InstanceIpcEnvelope.Request("ext.task.start", new { artifactsGroupPurchasing = context }));
        var active = Assert.IsType<ArtifactsGroupPurchasingScope>(ArtifactsGroupPurchasingScope.Current);
        Assert.Equal("x", active.Context.LocalUid);
        Assert.Null(await active.Channel.ReadAsync(active.Context, CancellationToken.None));
        var snapshot = new PurchaseSnapshot(true, [new("x", 2, PurchasePhase.Positioning)]);
        var update = ArtifactsGroupPurchasingIpc.Exchange(InstanceIpcEnvelope.Request("ext.artifactsGroupPurchasing.exchange",
            new { roundId = context.RoundId, snapshot, acknowledged = 0 }));
        Assert.True(update.Success);
        var received = await active.Channel.ReadAsync(active.Context, CancellationToken.None);
        Assert.Equal(2, Assert.Single(received!.Members).Seat);
        Assert.Equal(ArtifactsGroupPurchasingPhase.Positioning, Assert.Single(received.Members).Phase);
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
