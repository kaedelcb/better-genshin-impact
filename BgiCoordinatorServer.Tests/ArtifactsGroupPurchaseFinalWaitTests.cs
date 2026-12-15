using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class ArtifactsGroupPurchaseFinalWaitTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 12, 16, 14, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly string[] Uids = ["10001", "10002", "10003", "10004", "10005", "10006", "10007"];
    private readonly Clock _clock = new();
    private readonly GatewayTestHarness _h;
    private readonly GatewayHandlerContext _monitor = GatewayHandlerContext.V3("monitor");
    private readonly string _code;
    private const string Password = "final-wait-fixture";

    public ArtifactsGroupPurchaseFinalWaitTests()
    {
        _h = new(controlTimeProvider: _clock);
        var created = _h.Ops.CreateControlRoom(_monitor, Password, Uids[0], Uids, roomType: ControlRoomType.Purchase);
        Assert.True(created.Success);
        _code = created.RoomCode;
    }

    private static GatewayHandlerContext Client(int i) => GatewayHandlerContext.V3(Uids[i]);
    private async Task Join(int i) => Assert.True((await _h.Ops.JoinControlRoomAsync(Client(i), _code, Password,
        Uids[i], Uids[i], [.. Uids], clientInstanceId: Uids[i])).Success);

    private PurchaseSyncReply Poll(int i, string route = "A", PurchaseEvent[]? events = null, string[]? ack = null) =>
        _h.Ops.SyncArtifactsPurchase(Client(i), new(_code, true, true, 1, route, Events: events, Acknowledged: ack));

    private PurchaseRoomView View() => _h.Ops.SyncArtifactsPurchase(_monitor, new(_code, false, false, 0)).View!;
    private PurchaseManualReply End(PurchaseFinalWait wait) => _h.Ops.RequestManualArtifactsPurchase(_monitor,
        new(_code, [], EndFinalWait: wait));

    private async Task Prepare()
    {
        await _h.Dispatcher.DispatchAsync(_monitor, GatewayTestHarness.HelloEnvelope());
        Assert.True((await _h.Ops.JoinControlRoomAsync(_monitor, _code, Password, Uids[0], Uids[0], [.. Uids], isRemote: true)).Success);
        _h.Ops.SyncArtifactsPurchase(_monitor, new(_code, false, false, 0, Settings: new(Uids[4..].ToList(), 0, 3600)));
        await Join(0);
        for (var i = 4; i < 7; i++) { await Join(i); Poll(i); }
    }

    [Fact]
    public async Task OnlyAfterLastReleaseCanMonitorEndRemainingWaitWithoutRepeatingPersonalCompletion()
    {
        await Prepare();
        var start = Assert.Single(Poll(0).Instructions, i => i.Kind == "StartRound");
        for (var i = 1; i < 3; i++) { await Join(i); Poll(i, "B"); }
        var finished = Poll(0, events: [new(start.RoundId, "report", new(PurchasePhase.HostReady)),
            new(start.RoundId, "groupCompleted")], ack: [start.Id]);
        var original = Assert.Single(finished.Instructions, i => i.Kind == "CompletionAction");
        for (var i = 4; i < 7; i++)
        {
            var releasing = View();
            Assert.Null(releasing.FinalWait);
            Assert.False(End(new(releasing.BatchId!, _clock.Now.AddHours(1).UtcDateTime, [Uids[3]], "stale")).Accepted);
            var dispatch = Assert.Single(Poll(i).Instructions, x => x.Kind == "StartRound");
            Poll(i, events: [new(start.RoundId, "report", new(PurchasePhase.Released)),
                new(start.RoundId, "groupCompleted")], ack: [dispatch.Id]);
        }

        var view = View();
        var wait = Assert.IsType<PurchaseFinalWait>(view.FinalWait);
        Assert.Equal(Uids[3], Assert.Single(wait.MainUids));
        Assert.Contains(Uids[3], view.WaitReason);
        Assert.Equal(_clock.Now.AddHours(1).UtcDateTime, wait.WaitUntilUtc);
        Assert.Equal(wait.WaitUntilUtc, view.WaitUntilUtc);
        Assert.NotNull(wait.ConfirmationId);
        var request = new PurchaseManualRequest(_code, [], EndFinalWait: wait);
        var reply = await _h.Dispatcher.DispatchAsync(_monitor, new GatewayEnvelope
        {
            Name = "control.artifactsPurchase.manual", Type = GatewayProtocol.MessageTypes.Command,
            RequestId = Guid.NewGuid().ToString("N"), Payload = GatewayEnvelope.ToPayload(new { request })
        });
        Assert.Null(GatewayTestHarness.ErrorCode(reply));
        Assert.True(reply.Payload!.Deserialize<PurchaseManualReply>(GatewayJson.Options)!.Accepted);
        Assert.False(End(wait).Accepted);
        var closed = View();
        Assert.True(closed.Ended);
        Assert.Null(closed.FinalWait);
        Assert.Null(closed.WaitUntilUtc);
        Assert.Equal("Succeeded", closed.Members.Single(m => m.Uid == Uids[0]).State);
        Assert.Equal(original, Assert.Single(Poll(0).Instructions, i => i.Kind == "CompletionAction"));
        var skipped = closed.Members.Single(m => m.Uid == Uids[3]);
        Assert.Equal("NotExecuted", skipped.State);
        Assert.Contains("人工", skipped.Reason);
        Assert.False(skipped.CompletionActionRequested);
        for (var i = 4; i < 7; i++)
        {
            var instructions = Poll(i).Instructions;
            Assert.Equal(wait.BatchId, Assert.Single(instructions, x => x.Kind == "CompletionAction").RoundId);
            Assert.Single(instructions, x => x.Kind == "BatchCompleted");
            Assert.DoesNotContain(instructions, x => x.Kind is "StopPurchase" or "ResetLocal" or "StartRound");
        }
    }

    [Fact]
    public async Task RejectsForeignSenderMixedRequestsChangedRosterDeadlineAndReconnectedMain()
    {
        await Prepare();
        var wait = Poll(0, "B").View!.FinalWait!;
        Assert.Equal(Uids[1..4], wait.MainUids);
        Assert.False(_h.Ops.RequestManualArtifactsPurchase(Client(1), new(_code, [], EndFinalWait: wait)).Accepted);
        Assert.False(_h.Ops.RequestManualArtifactsPurchase(_monitor, new(_code, [Uids[0]], EndFinalWait: wait)).Accepted);
        Assert.False(End(wait with { BatchId = "old" }).Accepted);
        Assert.False(End(wait with { MainUids = [Uids[1]] }).Accepted);
        Assert.False(End(wait with { WaitUntilUtc = wait.WaitUntilUtc.AddSeconds(1) }).Accepted);
        Assert.False(End(wait with { ConfirmationId = null }).Accepted);
        Assert.Equal(wait.ConfirmationId, View().FinalWait!.ConfirmationId);

        await Join(1); // 已连接但还未上报团购报名，不得代为跳过。
        Assert.Null(View().FinalWait!.ConfirmationId);
        Assert.False(End(wait).Accepted);
        var joined = Poll(1);
        Assert.Equal(Uids[1], joined.View!.CurrentHostUid);
        Assert.Null(joined.View.FinalWait);
        Assert.False(End(wait).Accepted);
        Assert.Equal(joined.View.CurrentRoundId, View().CurrentRoundId);
    }

    [Fact]
    public async Task ResetInvalidatesOpenConfirmationAndOnlyOneConcurrentRequestCanSettle()
    {
        await Prepare();
        var wait = Poll(0, "B").View!.FinalWait!;
        await _h.Ops.ResetCoordinatedBatchAsync(_monitor, "reset-holder", [Uids[4]]);
        Assert.False(End(wait).Accepted);
        var current = View().FinalWait!;
        Assert.NotEqual(wait.ConfirmationId, current.ConfirmationId);
        Assert.Equal(wait.WaitUntilUtc, current.WaitUntilUtc);
        var replies = await Task.WhenAll(Task.Run(() => End(current)), Task.Run(() =>
            _h.Ops.RequestManualArtifactsPurchase(Client(0), new(_code, [], EndFinalWait: current))));
        Assert.Single(replies, r => r.Accepted);
        Assert.DoesNotContain(Poll(4).Instructions, i => i.Kind == "CompletionAction");
        Assert.Single(Poll(5).Instructions, i => i.Kind == "CompletionAction");
    }

    [Fact]
    public void RestoreAndNewStopInvalidateConfirmationButKeepOriginalDeadline()
    {
        var now = _clock.Now.UtcDateTime;
        var state = new ArtifactsGroupPurchaseState(Uids, Uids[..4], Uids[4..], new(0, 3600));
        state.Register(Uids[0], ArtifactsGroupPurchaseWholesale.B, now);
        var original = Assert.IsType<string>(state.FinalWaitConfirmationId);
        var saved = state.Snapshot();
        var restored = ArtifactsGroupPurchaseState.Restore(saved);
        Assert.Null(restored.FinalWaitConfirmationId);
        Assert.Empty(restored.EndFinalWait(original, now));
        restored.SetAvailability(Uids[4..], now.AddSeconds(1));
        var refreshed = Assert.IsType<string>(restored.FinalWaitConfirmationId);
        Assert.NotEqual(original, refreshed);
        restored.StopMember(Uids[4], now.AddSeconds(2));
        Assert.Empty(restored.EndFinalWait(refreshed, now.AddSeconds(3)));
        Assert.Equal(saved.FinalOnlineDeadline, restored.Snapshot().FinalOnlineDeadline);
        var actions = restored.EndFinalWait(restored.FinalWaitConfirmationId, now.AddSeconds(4));
        Assert.True(restored.IsTerminal);
        Assert.Equal(Uids[5..], actions.Where(a => a.Kind == ArtifactsGroupPurchaseActionKind.CompletionAction).Select(a => a.Uid));
    }

    [Fact]
    public async Task LateConfirmationDoesNotReplaceAutomaticTimeoutReason()
    {
        await Prepare();
        var wait = Poll(0, "B").View!.FinalWait!;
        _clock.Now = _clock.Now.AddHours(1);
        Assert.False(End(wait).Accepted);
        await _h.Ops.ScanControlRoomTimeoutsAsync();
        var ended = View();
        Assert.True(ended.Ended);
        Assert.All(ended.Members.Where(m => wait.MainUids.Contains(m.Uid)), m => Assert.Equal("final_online_wait_timeout", m.Reason));
    }
}
