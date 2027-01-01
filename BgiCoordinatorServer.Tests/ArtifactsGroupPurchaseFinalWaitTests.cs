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

    [Fact]
    public async Task ConfirmedPurchaseStartDoesNotArrangeWorkForAReplacedExecutor()
    {
        Assert.True((await _h.Ops.JoinControlRoomAsync(_monitor, _code, Password, Uids[0], Uids[0], [.. Uids], isRemote: true)).Success);
        _h.Ops.SyncArtifactsPurchase(_monitor, new(_code, false, false, 0, Settings: new(Uids[4..].ToList(), 0, 3600)));
        var current = GatewayHandlerContext.V3("new-purchase-connection");
        Assert.True((await _h.Ops.JoinControlRoomAsync(current, _code, Password, Uids[0], Uids[0], [.. Uids],
            clientInstanceId: "shared-instance", machineId: "new-machine")).Success);
        var attempt = View().Members.First(m => m.Uid == Uids[0]).AttemptId ?? "";
        var request = new PurchaseManualRequest(_code, [Uids[0]], OperationId: "web-original",
            ExpectedAttempts: new Dictionary<string, string> { [Uids[0]] = attempt });
        var result = _h.Ops.RequestManualArtifactsPurchase(_monitor, request,
            [new(Uids[0], "shared-instance", "old-machine", "old-purchase-connection")]);
        Assert.False(result.Accepted);
        Assert.Contains("已变化", result.Results![Uids[0]]);
        Assert.False(View().Members.First(m => m.Uid == Uids[0]).Registered == true);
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
            new(start.RoundId, "report", new(PurchasePhase.Completed)), new(start.RoundId, "groupCompleted")], ack: [start.Id]);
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

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 10)]
    [InlineData(10, 0)]
    public async Task ConnectedManualRequestWaitsForFormalRegistrationEvenWithZeroWaits(int mainWait, int finalWait)
    {
        await Prepare();
        _h.Ops.SyncArtifactsPurchase(_monitor, new(_code, false, false, 0,
            Settings: new(Uids[4..].ToList(), mainWait, finalWait, 0)));
        var request = new PurchaseManualRequest(_code, [Uids[0]], RunCompletionAction: true);
        Assert.True(_h.Ops.RequestManualArtifactsPurchase(_monitor, request).Accepted);
        var pending = Assert.Single(Poll(0).Instructions, i => i.Kind == "ManualOnline");
        for (var i = 0; i < 4; i++)
        {
            _clock.Now = _clock.Now.AddMinutes(1);
            Assert.True(_h.Ops.RequestManualArtifactsPurchase(_monitor, request).Accepted);
            var before = Poll(0);
            Assert.Equal(pending.Id, Assert.Single(before.Instructions, i => i.Kind == "ManualOnline").Id);
            Assert.Null(before.View!.WaitUntilUtc);
            Assert.Null(before.View.CurrentRoundId);
            Assert.False(before.View.Ended);
        }
        var ready = Poll(0, "B", ack: [pending.Id]);
        var round = Assert.Single(ready.Instructions, i => i.Kind == "StartRound");
        Assert.Equal(Uids[0], round.Context!.HostUid);
        Assert.DoesNotContain(ready.Instructions, i => i.Kind is "ManualOnline" or "CompletionAction");
        foreach (var holder in Enumerable.Range(4, 3))
            Assert.Equal(round.RoundId, Assert.Single(Poll(holder).Instructions, i => i.Kind == "StartRound").RoundId);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task InvalidOrEndedSeatRequiresBothWorldAndGroupExitInEitherOrder(bool invalidated, bool groupFirst)
    {
        await Prepare();
        var host = Assert.Single(Poll(0).Instructions, i => i.Kind == "StartRound");
        var r = host.RoundId;
        var x = Assert.Single(Poll(4).Instructions, i => i.Kind == "StartRound");
        Poll(0, events: [new(r, "report", new(PurchasePhase.HostReady), StartInstructionId: host.Id)], ack: [host.Id]);
        Poll(4, events: [new(r, "report", new(PurchasePhase.Positioned, 2, Visit: 1), StartInstructionId: x.Id)], ack: [x.Id]);
        if (invalidated)
            Poll(4, events: [new(r, "report", new(PurchasePhase.LeftWorld, 2, Visit: 1), StartInstructionId: x.Id)]);
        else Poll(0, events: [new(r, "groupFailed", StartInstructionId: host.Id)]);
        var world = new PurchaseEvent(r, "report", new(PurchasePhase.Released, 2, Visit: 1), StartInstructionId: x.Id);
        var group = new PurchaseEvent(r, "groupCancelled", StartInstructionId: x.Id);
        var first = groupFirst ? group : world;
        var last = groupFirst ? world : group;
        PurchaseMember Seat(PurchaseSyncReply reply) => reply.Rounds.Single(v => v.RoundId == r).Snapshot.Members.Single(m => m.Uid == Uids[4]);
        var partial = Poll(4, events: [first, first]);
        Assert.True(Seat(partial).ReleaseRequested);
        Assert.False(Seat(partial).Released);
        Assert.Equal(r, partial.View!.RoundFor(Uids[4]));
        Assert.DoesNotContain(partial.Instructions, i => i.Kind == "StartRound");
        var complete = Poll(4, events: [last, last, first]);
        Assert.True(Seat(complete).Released);
        Assert.False(Seat(complete).HandoffComplete);
        Assert.Equal(invalidated, Seat(complete).RegionInvalid);
        Assert.Null(complete.View!.RoundFor(Uids[4]));
        Assert.DoesNotContain(complete.Instructions, i => i.Kind == "StartRound");
        Assert.Null(complete.View.FinalWait);
    }

    [Fact]
    public async Task EachTimelyWholesaleBStartsANewFinalWaitAndOnlyActualParticipantsFinish()
    {
        await Prepare();
        var first = Assert.IsType<PurchaseFinalWait>(Poll(0, "B").View!.FinalWait);
        _clock.Now = _clock.Now.AddMinutes(59);
        await Join(1);
        Assert.Equal(first.WaitUntilUtc, View().FinalWait!.WaitUntilUtc);
        var next = Assert.IsType<PurchaseFinalWait>(Poll(1, "B").View!.FinalWait);
        Assert.Equal(first.BatchId, next.BatchId);
        Assert.Equal(_clock.Now.AddHours(1).UtcDateTime, next.WaitUntilUtc);
        Assert.NotEqual(first.ConfirmationId, next.ConfirmationId);
        Assert.False(End(first).Accepted);
        _clock.Now = _clock.Now.AddMinutes(59);
        await Join(2);
        var last = Assert.IsType<PurchaseFinalWait>(Poll(2, "B").View!.FinalWait);
        Assert.Equal(Uids[3], Assert.Single(last.MainUids));
        Assert.Equal(_clock.Now.AddHours(1).UtcDateTime, last.WaitUntilUtc);
        _clock.Now = _clock.Now.AddHours(1);
        await _h.Ops.ScanControlRoomTimeoutsAsync();
        var ended = View();
        Assert.True(ended.Ended);
        Assert.Equal("NotExecuted", ended.Members.Single(m => m.Uid == Uids[3]).State);
        Assert.False(ended.Members.Single(m => m.Uid == Uids[3]).CompletionActionRequested);
        foreach (var i in new[] { 0, 1, 2, 4, 5, 6 })
        {
            var reply = Poll(i, "B");
            Assert.DoesNotContain(reply.Instructions, action => action.Kind == "StartRound");
            var completion = Assert.Single(reply.Instructions, action => action.Kind == "CompletionAction");
            Assert.Equal(first.BatchId, completion.RoundId);
            Assert.Null(completion.RunCompletionAction);
            Assert.DoesNotContain(Poll(i, "B", ack: [completion.Id]).Instructions, action => action.Kind == "CompletionAction");
        }
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(10, false)]
    [InlineData(11, false)]
    public void RestoreJudgesFirstReconnectAgainstSavedDeadlineBeforeApplyingAvailability(int seconds, bool timely)
    {
        var now = _clock.Now.UtcDateTime;
        var state = new ArtifactsGroupPurchaseState(Uids, Uids[..4], Uids[4..], new(0, 10));
        foreach (var uid in Uids[4..]) state.Register(uid, ArtifactsGroupPurchaseWholesale.Unknown, now);
        state.Register(Uids[0], ArtifactsGroupPurchaseWholesale.B, now);
        state.Register(Uids[1], ArtifactsGroupPurchaseWholesale.A, now, available: false);
        Assert.Equal(now.AddSeconds(10), state.Snapshot().FinalOnlineDeadline);
        var restored = ArtifactsGroupPurchaseState.Restore(state.Snapshot());
        var actions = restored.SetAvailability([Uids[1], .. Uids[4..]], now.AddSeconds(seconds));
        Assert.Equal(!timely, restored.IsTerminal);
        if (timely)
        {
            Assert.Equal(Uids[1], Assert.Single(actions, a => a.Kind == ArtifactsGroupPurchaseActionKind.StartRound).MainUid);
            Assert.Null(restored.Snapshot().FinalOnlineDeadline);
        }
        else
        {
            Assert.DoesNotContain(actions, a => a.Kind == ArtifactsGroupPurchaseActionKind.StartRound);
            Assert.Equal("final_online_wait_timeout", restored.Snapshot().Mains.Single(m => m.Uid == Uids[1]).Reason);
            Assert.Empty(restored.Register(Uids[1], ArtifactsGroupPurchaseWholesale.B, now.AddSeconds(seconds), explicitUserRequest: true));
            Assert.Empty(restored.RequestManual([Uids[1]], true, true, now.AddSeconds(seconds)));
        }
    }

    [Fact]
    public void FinalWaitEditsReuseItsStartAndCannotReopenAnExpiredBatch()
    {
        var now = _clock.Now.UtcDateTime;
        var state = new ArtifactsGroupPurchaseState(Uids, Uids[..4], Uids[4..], new(0, 10));
        state.Register(Uids[0], ArtifactsGroupPurchaseWholesale.B, now);
        var old = state.FinalWaitConfirmationId;
        state.UpdateWaitSettings(new(0, 7), now.AddSeconds(6));
        Assert.Equal(now.AddSeconds(7), state.Snapshot().FinalOnlineDeadline);
        Assert.NotEqual(old, state.FinalWaitConfirmationId);
        Assert.Empty(state.EndFinalWait(old, now.AddSeconds(6)));
        var expired = state.UpdateWaitSettings(new(0, 30), now.AddSeconds(7));
        Assert.Single(expired, a => a.Kind == ArtifactsGroupPurchaseActionKind.BatchCompleted);
        Assert.True(state.IsTerminal);
        Assert.All(state.Snapshot().Mains.Skip(1), m => Assert.Equal("final_online_wait_timeout", m.Reason));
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
