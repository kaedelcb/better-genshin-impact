using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class PurchaseGatewayRecoveryTests : IDisposable
{
    private const string Password = "purchase-recovery-fixture";
    private const string A = "10001", B = "10002", X = "10003", Y = "10004", Z = "10005";
    private readonly string _root = Directory.CreateTempSubdirectory("purchase-gateway-").FullName;
    private readonly string[] _uids = [A, B, X, Y, Z, "10006", "10007", "10008"];
    private readonly GatewayHandlerContext _monitor = GatewayHandlerContext.V3("monitor");
    private GatewayTestHarness _h = null!;
    private string _code = "";
    private string StatePath => Path.Combine(_root, _code + ".purchase.json");
    private static GatewayHandlerContext Client(string uid) => GatewayHandlerContext.V3("connection-" + uid);
    private static PurchaseMemberView Member(PurchaseSyncReply reply, string uid) => reply.View!.Members.Single(m => m.Uid == uid);
    private static PurchaseInstruction Instruction(PurchaseSyncReply reply, string kind) => Assert.Single(reply.Instructions, i => i.Kind == kind);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task Join(string uid, GatewayHandlerContext? context = null, string? instance = null)
    {
        var client = context ?? Client(uid);
        await _h.Dispatcher.DispatchAsync(client, GatewayTestHarness.HelloEnvelope());
        Assert.True((await _h.Ops.JoinControlRoomAsync(client, _code, Password, uid, uid, [.. _uids],
            clientInstanceId: instance ?? "executor-" + uid)).Success);
    }

    private async Task Connect(bool create = true, bool expanded = false, TimeProvider? clock = null)
    {
        _h = new(controlRoomAuth: new ControlRoomAuth(_root), controlTimeProvider: clock);
        if (create)
        {
            var created = _h.Ops.CreateControlRoom(_monitor, Password, A, _uids, roomType: ControlRoomType.Purchase);
            Assert.True(created.Success);
            _code = created.RoomCode;
        }
        await _h.Dispatcher.DispatchAsync(_monitor, GatewayTestHarness.HelloEnvelope());
        Assert.True((await _h.Ops.JoinControlRoomAsync(_monitor, _code, Password, A, A, [.. _uids], isRemote: true)).Success);
        if (create)
        {
            var holders = expanded ? _uids[2..] : _uids[2..5];
            Assert.True(_h.Ops.SyncArtifactsPurchase(_monitor, new(_code, false, false, 0, Settings: new([.. holders]))).IsPurchaseRoom);
        }
    }

    private async Task Online(string uid, int generation = 1) =>
        Assert.True((await _h.Ops.ReportOnlineEventAsync(Client(uid), generation, true, _code)).Success);

    private PurchaseSyncReply Sync(string uid, int generation = 0, string[]? ack = null, PurchaseEvent[]? events = null,
        bool probe = false, bool deferred = false, bool? ready = null, string route = "A", int version = 1) =>
        _h.Ops.SyncArtifactsPurchase(Client(uid), new(_code, true, ready ?? generation > 0, generation, route,
            Events: events, Acknowledged: ack, RecoveryVersion: version, DeferForManualWork: deferred, RegistrationProbe: probe));

    private PurchaseSyncReply View() => _h.Ops.SyncArtifactsPurchase(_monitor, new(_code, false, false, 0, RecoveryVersion: 1));

    private PurchaseManualRequest Select(string operation, params string[] uids)
    {
        var current = View();
        return new(_code, uids, OperationId: operation, ExpectedAttempts: uids.ToDictionary(uid => uid, uid => Member(current, uid).AttemptId!));
    }

    private async Task<PurchaseManualReply> Manual(PurchaseManualRequest request)
    {
        var reply = await _h.Dispatcher.DispatchAsync(_monitor, new GatewayEnvelope
        {
            Type = GatewayProtocol.MessageTypes.Command, Name = "control.artifactsPurchase.manual",
            RequestId = Guid.NewGuid().ToString("N"), Payload = GatewayEnvelope.ToPayload(new { request })
        });
        Assert.Null(GatewayTestHarness.ErrorCode(reply));
        return Assert.IsType<PurchaseManualReply>(reply.Payload!.Deserialize<PurchaseManualReply>(GatewayJson.Options));
    }

    private Task Stop(string id, string target) => _h.Ops.SendRemoteCommandAsync(_monitor, new RemoteCommand
    {
        RoomCode = _code, SenderUid = A, Cmd = "stop", Target = [target], CommandId = id,
        Params = new() { ["stopScope"] = "all" }
    });

    private async Task PrepareHolders(params string[] holders)
    {
        foreach (var uid in holders)
        {
            await Join(uid);
            await Online(uid);
            var status = Sync(uid, 1);
            Assert.True(status.Registration!.Registered, $"{uid}：{status.Registration.BlockedReason}，下限={status.Registration.GenerationFloor}，指令={string.Join(',', status.Instructions.Select(i => i.Kind))}");
        }
    }

    private sealed class RecoveryClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetHoldersKeepLiveRegistrationAcrossEndedHistoryUntilMainArrives(bool withdraw)
    {
        var clock = new RecoveryClock();
        await Connect(clock: clock);
        await PrepareHolders(X, Y, Z);
        await Join(A);
        await Stop("end-old-batch", "*");
        var history = View().View!;
        Assert.True(history.Ended);
        Assert.Equal("manual_stop", Member(View(), X).Reason);
        var reset = await _h.Ops.ResetCoordinatedBatchAsync(Client(A), "reset-holders", [X, Y, Z]);
        foreach (var uid in new[] { X, Y, Z })
        {
            Assert.Equal(reset.ResetId, Instruction(Sync(uid), "ResetLocal").Id);
            Sync(uid, ack: [reset.ResetId]);
            await Online(uid, 2);
            Assert.True(Sync(uid, 2).Registration!.Registered);
            var next = Sync(uid, 2);
            Assert.True(next.Registration!.Registered, next.Registration.BlockedReason);
            Assert.Equal(0, next.Registration.GenerationFloor);
            Assert.False(Member(next, uid).Registered);
            Assert.Equal("manual_stop", Member(next, uid).Reason);
        }
        for (var i = 0; i < 6; i++)
        {
            clock.Now = clock.Now.AddMinutes(20);
            foreach (var uid in new[] { X, Y, Z })
            {
                await _h.Ops.ReportControlStatusAsync(Client(uid), new ControlStatus
                    { RoomCode = _code, PlayerUid = uid, OnlineReady = true });
                Assert.True(Sync(uid, 2).Registration!.Registered);
            }
        }
        Assert.Equal(history.BatchId, View().View!.BatchId);
        if (withdraw)
        {
            Assert.False(Sync(X, 2, ready: false).Registration!.Registered);
            Assert.False(Sync(X, 2).Registration!.Registered);
        }
        await Online(A, 2);
        var main = Sync(A, 2);
        if (withdraw)
        {
            Assert.Null(main.View!.CurrentRoundId);
            Assert.False(Member(main, X).Registered);
            Assert.DoesNotContain(Sync(X, 2).Instructions, i => i.Kind == "StartRound");
            return;
        }
        var start = Instruction(main, "StartRound");
        Assert.Equal(start.Id, Instruction(Sync(A, 2), "StartRound").Id);
        foreach (var uid in new[] { X, Y, Z })
            Assert.Equal(start.RoundId, Instruction(Sync(uid, 2), "StartRound").RoundId);
    }

    [Fact]
    public async Task ExpiredConfirmedHolderReceiptDoesNotLoseAcceptedMainRequestsAndSameRoundRecovers()
    {
        var clock = new RecoveryClock();
        await Connect(clock: clock);
        _h.Ops.SyncArtifactsPurchase(_monitor, new(_code, false, false, 0,
            Settings: new([X, Y, Z], HolderPreparationWaitSeconds: 2, GatheringRecoveryWaitSeconds: 2)));
        await PrepareHolders(X, Y, Z);
        clock.Now = clock.Now.AddMinutes(31);
        await _h.Ops.ScanControlRoomTimeoutsAsync();
        var collision = Sync(X, 1);
        Assert.False(collision.Registration!.Registered);
        Assert.Equal(1, collision.Registration.GenerationFloor);
        Assert.True(Member(collision, X).Registered);
        await Online(Y, 2);
        Assert.True(Sync(Y, 2).Registration!.Registered);
        await Online(Z, 2);
        Assert.True(Sync(Z, 2).Registration!.Registered);

        await Join(A);
        await Join(B);
        Assert.True((await Manual(Select("both", A, B))).Accepted);
        var a = Instruction(Sync(A), "ManualOnline");
        var b = Instruction(Sync(B), "ManualOnline");
        await Online(A);
        await Online(B);
        Sync(A, 1, [a.Id]);
        var waiting = Sync(B, 1, [b.Id]);
        var batch = waiting.View!.BatchId;
        var attempt = Member(waiting, A).AttemptId;
        clock.Now = clock.Now.AddSeconds(5);
        await _h.Ops.ScanControlRoomTimeoutsAsync();
        Assert.False(View().View!.Ended);
        Assert.Equal("Waiting", Member(View(), A).State);
        Assert.Equal("Waiting", Member(View(), B).State);
        Assert.Equal("recovering", Member(View(), X).State);
        Assert.Contains("报名回执", Member(View(), X).Reason);
        Assert.Null(View().View!.WaitUntilUtc);

        // 协调服重启，回执都要重新核实，但原批次、报名和候场顺序保留。
        await Connect(create: false, clock: clock);
        foreach (var uid in new[] { A, B, X, Y, Z }) await Join(uid);
        var pending = Sync(X, 1);
        Assert.False(pending.Registration!.Registered);
        Assert.Equal(0, pending.Registration.GenerationFloor); // 当前新连接尚无回执，先补原号，而非不停换号。
        foreach (var (uid, generation) in new[] { (A, 1), (B, 1), (Y, 2), (Z, 2), (X, 2) })
        {
            await Online(uid, generation);
            Assert.True(Sync(uid, generation).Registration!.Registered);
        }
        var opened = Sync(A, 1);
        var start = Instruction(opened, "StartRound");
        var seat = Instruction(Sync(X, 2), "StartRound");
        Assert.Equal(batch, opened.View!.BatchId);
        Assert.Equal(attempt, Member(opened, A).AttemptId);
        Assert.Equal(start.RoundId, seat.RoundId);
        Assert.NotNull(seat.RequestedAtUtc);
        Sync(A, 1, [start.Id], [new(start.RoundId, "report", new(PurchasePhase.HostReady), StartInstructionId: start.Id),
            new(start.RoundId, "report", new(PurchasePhase.RouteCompleted, Route: "prior-route"), StartInstructionId: start.Id)]);
        await _h.Ops.HandleDisconnectAsync(Client(X), null);
        clock.Now = clock.Now.AddSeconds(10);
        await _h.Ops.ScanControlRoomTimeoutsAsync();
        Assert.Equal(start.RoundId, View().View!.RoundFor(A));
        Assert.Equal("Gathering", Member(View(), A).State);
        await Join(X);
        await Online(X, 2);
        var recovered = Sync(X, 2);
        Assert.Equal(seat.Id, Instruction(recovered, "StartRound").Id);
        var original = Sync(A, 1);
        Assert.Contains("prior-route", original.Rounds.Single(r => r.RoundId == start.RoundId).Snapshot.CompletedRoutes!);
        Assert.Equal(attempt, Member(original, A).AttemptId);
        Assert.Equal("Waiting", Member(original, B).State);
        await Stop("new-explicit-stop", X);
        var withdrawn = Sync(X, 2);
        var stop = Instruction(withdrawn, "StopPurchase");
        Assert.Equal(seat.Id, stop.SupersededStartInstructionId);
        Assert.False(withdrawn.Registration!.Registered);
        var blocked = _h.Ops.SyncArtifactsPurchase(Client(X), new(_code, true, true, 3,
            Acknowledged: [stop.Id], RecoveryVersion: 1, AutomaticHolderOnline: true));
        Assert.False(blocked.Registration!.Registered);
        Assert.Equal("已人工下线，等待新的明确上线", blocked.Registration.BlockedReason);
        Assert.Equal(start.RoundId, View().View!.RoundFor(A));
        Assert.Equal("Waiting", Member(View(), B).State);
    }

    [Fact]
    public async Task RenewedControlReceiptCanBeWithdrawnBeforeFormalRegistrationAndDoesNotReviveTheHolder()
    {
        await Connect();
        await PrepareHolders(X);
        await Online(X, 2);
        // 控制通道已更新但正式团购仍是 1。撤回当前号也撤掉这份原待命。
        var withdrawn = Sync(X, 2, ready: false);
        Assert.False(Member(withdrawn, X).Registered);
        await Online(X, 3);
        var automatic = _h.Ops.SyncArtifactsPurchase(Client(X), new(_code, true, true, 3,
            RecoveryVersion: 1, AutomaticHolderOnline: true));
        Assert.False(automatic.Registration!.Registered);
        Assert.Equal("已人工下线，等待新的明确上线", automatic.Registration.BlockedReason);
    }

    [Fact]
    public async Task DelayedRenewalCannotUndoTheStopAgainstItsOriginalRegistration()
    {
        await Connect();
        await PrepareHolders(X);
        await Stop("stop-before-renewal-control-receipt", X);
        await Online(X, 2);
        var renewed = _h.Ops.SyncArtifactsPurchase(Client(X), new(_code, true, true, 2,
            RecoveryVersion: 1, ReplacedRegistrationGenerations: [1]));
        Assert.False(renewed.Registration!.Registered);
        Assert.False(Member(renewed, X).Registered);
        Assert.Contains(renewed.Instructions, i => i.Kind == "StopPurchase");
        // 新的明确上线不携旧授权的别名，仍可重新参加。
        await Online(X, 3);
        Assert.True(Sync(X, 3).Registration!.Registered);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistoricalFloorStopOnlyCancelsTheRenewalOfAnAlreadyConfirmedRegistration(bool confirmed)
    {
        await Connect();
        await PrepareHolders(X);
        await Online(X, 23);
        Assert.True(Sync(X, 23).Registration!.Registered);
        await Stop("historical-floor-stop", X);
        await Online(X, 24);
        var renewed = _h.Ops.SyncArtifactsPurchase(Client(X), new(_code, true, true, 24,
            RecoveryVersion: 1, ReplacedRegistrationGenerations: [13], RenewedConfirmedRegistration: confirmed));
        Assert.Equal(!confirmed, renewed.Registration!.Registered);
        Assert.Equal(!confirmed, Member(renewed, X).Registered);
    }

    [Fact]
    public async Task WithdrawalOfUnsentFinalRenewalWithdrawsTheIntermediateRegisteredGeneration()
    {
        await Connect();
        await PrepareHolders(X);
        await Online(X, 2);
        Assert.True(Sync(X, 2).Registration!.Registered);
        var withdrawn = _h.Ops.SyncArtifactsPurchase(Client(X), new(_code, true, false, 3,
            RecoveryVersion: 1, ReplacedRegistrationGenerations: [1, 2]));
        Assert.False(Member(withdrawn, X).Registered);
        Assert.False(Member(View(), X).Registered);
    }

    [Fact]
    public async Task FirstDecisionIncludesOfflineMembersAcrossReconnectRestartAndChangedContent()
    {
        await Connect();
        await Join(A);
        var request = Select("first", A, B);
        var first = await Manual(request);
        Assert.True(first.Accepted);
        Assert.Contains("不在线", first.Results![B]);
        var original = Instruction(Sync(A), "ManualOnline");
        await Connect(create: false);
        await Join(A);
        await Join(B);
        var replay = await Manual(request);
        Assert.Equal(first.Results[B], replay.Results![B]);
        Assert.Equal(original.Id, Instruction(Sync(A), "ManualOnline").Id);
        Assert.False(Member(Sync(B), B).Participating);
        Assert.False((await Manual(request with { RunCompletionAction = true })).Accepted);
        Assert.Empty(Sync(B).Instructions);
        Assert.True((await Manual(Select("second", B))).Accepted);
        Assert.True(Member(Sync(B), B).Participating);
        Assert.Equal(original.Id, Instruction(Sync(A), "ManualOnline").Id);
    }

    [Fact]
    public async Task ProbeAndEarlyAcknowledgementWaitForReceiptAndDoNotWithdrawTheCurrentRegistration()
    {
        await Connect();
        await Join(A);
        Assert.True((await Manual(Select("join", A) with { RunWaitingTask = true })).Accepted);
        var manual = Instruction(Sync(A), "ManualOnline");
        var pending = Sync(A, 7, [manual.Id]);
        Assert.False(pending.Registration!.Registered);
        Assert.Equal(0, pending.Registration.GenerationFloor);
        Assert.Equal(manual.Id, Instruction(pending, "ManualOnline").Id);
        await Online(A, 7);
        var probe = Sync(A, 7, [manual.Id], probe: true, route: "B");
        Assert.False(Member(probe, A).Registered);
        Assert.Equal(manual.Id, Instruction(probe, "ManualOnline").Id);
        var registered = Sync(A, 7);
        Assert.True(registered.Registration!.Registered);
        Assert.DoesNotContain(registered.Instructions, i => i.Kind == "ManualOnline");
        var waiting = Instruction(registered, "WaitingTask");
        var stale = Sync(A, 7, [waiting.Id], probe: true, ready: false);
        Assert.True(Member(stale, A).Registered);
        Assert.Equal(waiting.Id, Instruction(Sync(A, 7), "WaitingTask").Id);
        Assert.True((await Manual(Select("update", A) with { RunWaitingTask = true })).Accepted);
        Assert.Equal(Member(registered, A).AttemptId, Member(Sync(A, 7), A).AttemptId);
    }

    [Fact]
    public async Task DelayedChangeCannotCreateARetryAndAnOldStopCannotCancelANewOrder()
    {
        await Connect();
        await Join(A);
        var original = Select("initial", A);
        Assert.True((await Manual(original)).Accepted);
        var oldChange = Select("old-change", A) with { RunWaitingTask = true };
        var first = Instruction(Sync(A), "ManualOnline");
        await Stop("stop-K", "*");
        var cancelled = Sync(A);
        Assert.Equal("Cancelled", Member(cancelled, A).State);
        Assert.False((await Manual(oldChange)).Accepted);
        Assert.True((await Manual(original)).Accepted);
        Assert.DoesNotContain(Sync(A).Instructions, i => i.Kind == "ManualOnline");
        Assert.True((await Manual(Select("retry", A))).Accepted);
        var pending = Sync(A);
        var replacement = Instruction(pending, "ManualOnline");
        Assert.NotEqual(first.Id, replacement.Id);
        Assert.False((await Manual(oldChange with { OperationId = "second-delay" })).Accepted);
        await Connect(create: false);
        await Join(A);
        await Stop("stop-K", "*");
        Assert.Equal(replacement.Id, Instruction(Sync(A), "ManualOnline").Id);
        await Online(A, 2);
        var registered = Sync(A, 2, [replacement.Id, Instruction(pending, "StopPurchase").Id]);
        Assert.True(registered.Registration!.Registered);
        Assert.DoesNotContain(registered.Instructions, i => i.Kind == "WaitingTask");
        await Stop("stop-K2", "*");
        Assert.Equal("Cancelled", Member(Sync(A), A).State);
    }

    [Fact]
    public async Task RunningFeedbackAndRetriedStopPreserveTheSameDispatchUntilAFreshStop()
    {
        await Connect();
        await Join(A);
        Assert.True((await Manual(Select("first", A))).Accepted);
        await Stop("K", "*");
        Assert.True((await Manual(Select("second", A))).Accepted);
        var next = Sync(A);
        await PrepareHolders(X, Y, Z);
        await Online(A, 2);
        var opened = Sync(A, 2, [Instruction(next, "ManualOnline").Id, Instruction(next, "StopPurchase").Id]);
        var start = Instruction(opened, "StartRound");
        Sync(A, 2, [start.Id], [new(start.RoundId, "groupStarted", StartInstructionId: start.Id)]);
        var click = await Manual(Select("already-running", A));
        Assert.True(click.Accepted);
        Assert.Contains("已在执行", click.Results![A]);
        await Stop("K", "*");
        var stillRunning = Sync(A, 2);
        Assert.Equal(start.RoundId, stillRunning.View!.RoundFor(A));
        Assert.Equal(start.Id, Member(stillRunning, A).StartInstructionId);
        Assert.DoesNotContain(stillRunning.Instructions, i => i.Kind is "StopPurchase" or "StartRound" or "PrioritizeRound");
        await Stop("K2", A);
        var stopped = Sync(A);
        Assert.Equal(start.Id, Instruction(stopped, "StopPurchase").SupersededStartInstructionId);
        var settled = Sync(A, events: [new(start.RoundId, "groupCancelled", StartInstructionId: start.Id)]);
        Assert.Equal("Cancelled", Member(settled, A).State);
        Assert.DoesNotContain(settled.Instructions, i => i.Kind == "CompletionAction");
    }

    [Fact]
    public async Task NewRegistrationCanBypassOlderWorkButCannotConsumeAnUnrelatedDispatch()
    {
        await Connect(expanded: true);
        await Join(A);
        await Join(B);
        await PrepareHolders(X, Y, Z, _uids[5], _uids[6], _uids[7]);
        await Online(A);
        await Online(B);
        var waiting = Sync(A, 1, deferred: true);
        Assert.True(waiting.Registration!.Registered);
        Assert.Empty(waiting.View!.ActiveRounds!);
        var first = Instruction(Sync(B, 1), "StartRound");
        var second = Instruction(Sync(A, 1), "StartRound");
        Assert.NotEqual(first.RoundId, second.RoundId);
        var other = GatewayHandlerContext.V3("different-instance");
        await Join(A, other, "other");
        var terminal = new PurchaseEvent(second.RoundId, "groupCompleted", StartInstructionId: second.Id);
        var wrong = _h.Ops.SyncArtifactsPurchase(other, new(_code, true, true, 1, Acknowledged: [second.Id],
            Events: [terminal], RecoveryVersion: 1));
        Assert.Empty(wrong.Instructions);
        Assert.False(wrong.Persisted);
        var downgrade = Sync(A, 1, [second.Id], [terminal], version: 0);
        Assert.Empty(downgrade.Instructions);
        Assert.Empty(downgrade.Rounds);
        Assert.Contains("版本", downgrade.Registration!.BlockedReason);
        var owner = Sync(A, 1, events: [terminal with { StartInstructionId = null }, terminal with { StartInstructionId = first.Id }]);
        Assert.Equal(second.Id, Instruction(owner, "StartRound").Id);
        Assert.Equal(2, owner.View!.ActiveRounds!.Count);
        Assert.Equal("Preparing", Member(owner, A).State);
        var ended = Sync(A, 1, [second.Id], [terminal]);
        Assert.Equal("Failed", Member(ended, A).State);
        Assert.Contains("原生", Member(ended, A).Reason);
        Assert.Equal(first.RoundId, ended.View!.RoundFor(B));
    }

    [Fact]
    public async Task OnlyCurrentVisitCanReleaseAHolderWhenGroupExitArrivesFirst()
    {
        await Connect();
        await Join(A);
        await PrepareHolders(X, Y, Z);
        await Online(A);
        var host = Instruction(Sync(A, 1), "StartRound");
        Sync(A, 1, [host.Id], [new(host.RoundId, "report", new(PurchasePhase.HostReady), StartInstructionId: host.Id)]);
        var holder = Instruction(Sync(X, 1), "StartRound");
        PurchaseEvent Report(PurchasePhase phase, long visit) => new(host.RoundId, "report", new(phase, 2, Visit: visit), StartInstructionId: holder.Id);
        PurchaseMember Seat(PurchaseSyncReply reply) => reply.Rounds.Single(r => r.RoundId == host.RoundId).Snapshot.Members.Single(m => m.Uid == X);
        var arrived = Sync(X, 1, [holder.Id], [Report(PurchasePhase.Positioning, 1), Report(PurchasePhase.LeftWorld, 1),
            Report(PurchasePhase.Positioned, 2), Report(PurchasePhase.LeftWorld, 1)]);
        Assert.Equal(2L, Seat(arrived).Visit);
        Assert.True(Seat(arrived).WasPositioned);
        Assert.False(Seat(arrived).RegionInvalid);
        var groupOnly = Sync(X, 1, events: [new(host.RoundId, "groupFailed", StartInstructionId: holder.Id), Report(PurchasePhase.Released, 1)]);
        Assert.False(Member(groupOnly, X).ReleaseConfirmed);
        var released = Sync(X, 1, events: [Report(PurchasePhase.Released, 2)]);
        Assert.True(Member(released, X).ReleaseConfirmed);
        Assert.True(Seat(released).RegionInvalid);
        Assert.False(Seat(released).HandoffComplete);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SettledMainCanLeaveDuringNextRoundOnlyForItsOwnGeneration(bool lostFinalSync, bool newerOnline)
    {
        await Connect();
        await Join(A);
        await Join(B);
        await PrepareHolders(X, Y, Z);
        Assert.True((await Manual(Select("both", A, B) with { RunCompletionAction = true })).Accepted);
        await Online(A, 3);
        await Online(B);
        var host = Instruction(Sync(A, 3, [Instruction(Sync(A), "ManualOnline").Id]), "StartRound");
        Sync(B, 1, [Instruction(Sync(B), "ManualOnline").Id]);
        PurchaseEvent Report(PurchaseReport report) => new(host.RoundId, "report", report, StartInstructionId: host.Id);
        Task<ControlRoomLeaveResult> Leave() => _h.Ops.LeaveControlRoomAsync(Client(A), _code,
            bgiPrioritySwitch: true, purchaseCompletionGeneration: 3);
        Sync(A, 3, [host.Id], [Report(new(PurchasePhase.HostReady))]);
        var holders = new[] { X, Y, Z };
        var starts = holders.ToDictionary(uid => uid, uid => Instruction(Sync(uid, 1), "StartRound").Id);
        for (var i = 0; i < holders.Length; i++)
        {
            var id = starts[holders[i]];
            Sync(holders[i], 1, [id], [new(host.RoundId, "report", new(PurchasePhase.Positioned, i + 2), StartInstructionId: id)]);
        }
        foreach (var uid in holders)
        {
            Sync(A, 3, events: [Report(new(PurchasePhase.ReleaseRequested, MemberUid: uid))]);
            Sync(uid, 1, events: [new(host.RoundId, "report", new(PurchasePhase.Released), StartInstructionId: starts[uid]),
                new(host.RoundId, "groupCompleted", StartInstructionId: starts[uid])]);
        }

        // 小号已转给下一位，第一位的独立额外路线仍未结束。
        var next = Instruction(Sync(B, 1), "StartRound");
        var finishing = Sync(A, 3, events: [Report(new(PurchasePhase.RouteStarted, Route: "额外"))]);
        Assert.Equal("Finishing", Member(finishing, A).State);
        Assert.DoesNotContain(finishing.Instructions, i => i.Kind == "CompletionAction");
        var premature = await Leave();
        Assert.False(premature.Success);
        Assert.True(premature.PurchaseCompletionStopped);
        var settled = Sync(A, 3, events: [Report(new(PurchasePhase.RouteCompleted, Route: "额外")),
            Report(new(PurchasePhase.Completed)), new(host.RoundId, "groupCompleted", StartInstructionId: host.Id)]);
        var completion = Instruction(settled, "CompletionAction");
        Assert.Equal(3, completion.OnlineGeneration);
        if (newerOnline) await Online(A, 4);
        if (!lostFinalSync) Sync(A, 3, [completion.Id], ready: false);
        Sync(A, probe: true);
        var leave = await Leave();
        Assert.Equal(!newerOnline, leave.Success);
        Assert.Equal(newerOnline, _h.RoomManager.HasLiveOnlineIntent("CTRL_" + _code, A, _h.RoomManager.ControlUtcNow));
        var current = View();
        Assert.False(current.View!.Ended);
        Assert.Equal("Succeeded", Member(current, A).State);
        Assert.Equal(next.RoundId, current.View.RoundFor(B));
        Assert.Equal(next.Id, Instruction(Sync(B, 1), "StartRound").Id);
        Assert.True(_h.RoomManager.HasLiveOnlineIntent("CTRL_" + _code, B, _h.RoomManager.ControlUtcNow));
    }

    [Fact]
    public async Task CaptureOfKnownResultIsRequiredForMakeupAndOldCompletionCannotSwitchRooms()
    {
        await Connect();
        await Join(A);
        await Online(A, 3);
        var skipped = Sync(A, 3, route: "B");
        Assert.Equal("SkippedWholesaleB", Member(skipped, A).State);
        var completion = Instruction(skipped, "CompletionAction");
        var request = Select("makeup", A);
        Assert.True((await Manual(request)).Accepted);
        var pending = Sync(A, 3);
        Assert.DoesNotContain(pending.Instructions, i => i.Id == completion.Id);
        Assert.Equal(3, pending.Registration!.GenerationFloor);
        var leave = await _h.Ops.LeaveControlRoomAsync(Client(A), _code, bgiPrioritySwitch: true, purchaseCompletionGeneration: 3);
        Assert.False(leave.Success);
        Assert.True(leave.PurchaseCompletionStopped);
        await Online(A, 4);
        var next = Sync(A, 4, [Instruction(pending, "ManualOnline").Id]);
        Assert.True(next.Registration!.Registered);
        Assert.Equal("Waiting", Member(next, A).State);
        Assert.False((await Manual(request with { OperationId = "stale-makeup" })).Accepted);
    }

    [Fact]
    public async Task LocalStopBeforeDeliveryDeclinesOnlyTheOriginalManualOffer()
    {
        await Connect();
        await Join(A);
        Assert.True((await Manual(Select("manual-before-stop", A))).Accepted);
        var old = Instruction(Sync(A), "ManualOnline");
        var decline = new PurchaseEvent("", "declineManual", StartInstructionId: old.Id);
        var cancelled = Sync(A, events: [decline]);
        Assert.DoesNotContain(cancelled.Instructions, i => i.Kind == "ManualOnline");
        Assert.Equal("Cancelled", Member(cancelled, A).State);
        Assert.True((await Manual(Select("manual-after-stop", A))).Accepted);
        var next = Instruction(Sync(A, events: [decline]), "ManualOnline");
        Assert.NotEqual(old.Id, next.Id);
        await Online(A, 2);
        Assert.True(Sync(A, 2, [next.Id]).Registration!.Registered);
    }

    [Fact]
    public async Task UnselectedAutomaticPollIsNotACollisionAndCannotReopenTheNextBatch()
    {
        await Connect();
        await Join(A);
        await Join(B);
        Assert.True((await Manual(Select("only-a", A))).Accepted);
        await Online(B, 9);
        for (var i = 0; i < 3; i++)
        {
            var excluded = Sync(B, 9);
            Assert.False(excluded.Registration!.Registered);
            Assert.Equal(0, excluded.Registration.GenerationFloor);
            Assert.False(Member(excluded, B).Participating);
        }
        await Stop("stop-only-a", A);
        var previous = View().View!;
        Assert.True(previous.Ended);
        var late = Sync(B, 9);
        Assert.Equal(previous.BatchId, late.View!.BatchId);
        Assert.Equal(0, late.Registration!.GenerationFloor);
        await Online(B, 10);
        var fresh = Sync(B, 10);
        Assert.True(fresh.Registration!.Registered);
        Assert.NotEqual(previous.BatchId, fresh.View!.BatchId);
    }

    [Fact]
    public async Task DamagedAndLockedStateSurviveBothMonitorAndExecutorReadThenResume()
    {
        await Connect();
        await Join(A);
        Assert.True((await Manual(Select("first", A))).Accepted);
        var id = Instruction(Sync(A), "ManualOnline").Id;
        var original = File.ReadAllBytes(StatePath);
        await Connect(create: false);
        File.WriteAllText(StatePath, "{\"state\":null}");
        await Join(A);
        Assert.Null(View().View);
        Assert.Empty(_h.Ops.GetPurchaseRoomViews());
        var damaged = Sync(A);
        Assert.False(damaged.Persisted);
        Assert.Contains("损坏", damaged.Registration!.BlockedReason);
        Assert.Equal("{\"state\":null}", File.ReadAllText(StatePath));
        File.WriteAllBytes(StatePath, original);
        using (File.Open(StatePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(View().View);
            Assert.False(Sync(A).Persisted);
        }
        Assert.NotNull(View().View);
        Assert.Equal(original, File.ReadAllBytes(StatePath));
        Assert.Equal(id, Instruction(Sync(A), "ManualOnline").Id);
    }

    [Fact]
    public async Task StopWhileLedgerLockedSurvivesRestartWithoutCancellingAFreshRequest()
    {
        await Connect();
        await Join(A);
        Assert.True((await Manual(Select("first", A))).Accepted);
        var original = Instruction(Sync(A), "ManualOnline");
        using (File.Open(StatePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Connect(create: false);
            await Join(A);
            Assert.False(Sync(A).Persisted);
            await Stop("offline-stop", A);
        }
        await Connect(create: false);
        await Join(A);
        var restored = Sync(A);
        Assert.DoesNotContain(restored.Instructions, i => i.Id == original.Id);
        var stop = Instruction(restored, "StopPurchase");
        Sync(A, ack: [stop.Id]);
        Assert.True((await Manual(Select("second", A))).Accepted);
        var fresh = Instruction(Sync(A), "ManualOnline");
        await Connect(create: false);
        await Join(A);
        await Stop("offline-stop", A);
        Assert.Equal(fresh.Id, Instruction(Sync(A), "ManualOnline").Id);
    }

    [Fact]
    public async Task OrdinaryBatchCollisionIsOnlyForTheSameExecutorAndOnlyWithAnOnlineRequest()
    {
        await Connect(expanded: true);
        foreach (var uid in new[] { A, B })
        {
            await Join(uid);
            await Online(uid, 5);
            var skipped = Sync(uid, 5, route: "B");
            Sync(uid, 5, [Instruction(skipped, "CompletionAction").Id], ready: false);
        }
        var ended = View().View!;
        Assert.True(ended.Ended);
        Assert.Equal(0, Sync(A, 5, ready: false).Registration!.GenerationFloor);
        var replay = Sync(A, 5, probe: true);
        Assert.False(replay.Registration!.Registered);
        Assert.Equal(5, replay.Registration.GenerationFloor);
        Assert.Equal(ended.BatchId, Sync(A, 5).View!.BatchId);
        await _h.Ops.HandleDisconnectAsync(Client(A), null);
        await Join(A, instance: "replacement");
        await Online(A, 5);
        var fresh = Sync(A, 5);
        Assert.True(fresh.Registration!.Registered);
        Assert.Equal(0, fresh.Registration.GenerationFloor);
        Assert.NotEqual(ended.BatchId, fresh.View!.BatchId);
    }

    [Fact]
    public async Task OnlyAnAuthorizedNewOperationCanActInARebuiltRoom()
    {
        await Connect();
        await Join(A);
        var prior = _h.Ops.GetControlRoomAccess(_code, Password, A);
        Assert.False(string.IsNullOrWhiteSpace(prior.RoomInstanceId));
        Assert.Null(_h.Ops.GetControlRoomAccess(_code, Password + "wrong", A).RoomInstanceId);
        Assert.Equal(prior.RoomInstanceId, _h.Ops.GetControlRoomAccess(_code, Password, A).RoomInstanceId);
        var request = Select("old-operation", A);
        Assert.True((await Manual(request)).Accepted);
        await Stop("stop-before-rebuild", "*");
        await _h.Ops.HandleDisconnectAsync(Client(A), null);
        await _h.Ops.HandleDisconnectAsync(_monitor, null);
        var auth = new ControlRoomAuth(_root);
        Assert.True(auth.Delete(_code, () => false, verifiedMemberUid: A).Success);
        await Connect();
        await Join(A);
        Assert.NotEqual(prior.RoomInstanceId, _h.Ops.GetControlRoomAccess(_code, Password, A).RoomInstanceId);
        Assert.False((await Manual(request)).Accepted);
        Assert.DoesNotContain(Sync(A).Instructions, i => i.Kind == "ManualOnline");
        Assert.True((await Manual(Select("fresh", A))).Accepted);
        var id = Instruction(Sync(A), "ManualOnline").Id;
        await Stop("stop-before-rebuild", "*");
        Assert.Equal(id, Instruction(Sync(A), "ManualOnline").Id);
    }

    [Fact]
    public async Task InterruptedMainDepartureWaitsForItsOwnOriginalTerminalOnly()
    {
        await Connect();
        await Join(A);
        await PrepareHolders(X, Y, Z);
        await Online(A);
        var host = Instruction(Sync(A, 1), "StartRound");
        Sync(A, 1, [host.Id], [new(host.RoundId, "groupStarted", StartInstructionId: host.Id)]);
        Task<ControlRoomLeaveResult> Leave() => _h.Ops.LeaveControlRoomAsync(Client(A), _code,
            withdrawOnlineIntent: true, bgiPrioritySwitch: true);
        Assert.True((await Leave()).Busy);
        var end = Instruction(Sync(A), "EndRound");
        Assert.Equal(host.Id, end.SupersededStartInstructionId);
        var cancelled = Sync(A, events: [new(host.RoundId, "groupCancelled", StartInstructionId: host.Id)]);
        Assert.Equal("Cancelled", Member(cancelled, A).State);
        Assert.DoesNotContain(cancelled.Instructions, i => i.Kind == "CompletionAction");
        Assert.True((await Leave()).Success);
        Assert.Equal(host.RoundId, View().View!.RoundFor(X));
    }

    [Fact]
    public async Task StopDuringReadFailurePrecedesDeliveryAfterTheFileIsAvailable()
    {
        await Connect();
        await Join(A);
        Assert.True((await Manual(Select("pending", A))).Accepted);
        await Connect(create: false);
        using (File.Open(StatePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Stop("while-locked", A);
            Assert.Null(View().View);
        }
        await Join(A);
        var reply = Sync(A);
        Assert.Equal("Cancelled", Member(reply, A).State);
        Assert.DoesNotContain(reply.Instructions, i => i.Kind == "ManualOnline");
        Instruction(reply, "StopPurchase");
    }

    [Fact]
    public async Task FailedWriteDoesNotAcknowledgeEvidenceAndSameReportIsSafeAfterRecovery()
    {
        await Connect();
        await Join(A);
        await PrepareHolders(X, Y, Z);
        await Online(A);
        var host = Instruction(Sync(A, 1), "StartRound");
        var report = new PurchaseEvent(host.RoundId, "report", new(PurchasePhase.RouteStarted, Route: "segment-1"), StartInstructionId: host.Id);
        File.Move(StatePath, StatePath + ".previous");
        Directory.CreateDirectory(StatePath);
        var failed = Sync(A, 1, [host.Id], [report]);
        Assert.False(failed.Persisted);
        Directory.Delete(StatePath);
        File.Move(StatePath + ".previous", StatePath);
        var retried = Sync(A, 1, [host.Id], [report]);
        Assert.True(retried.Persisted);
        Assert.DoesNotContain(retried.Instructions, i => i.Kind == "StartRound");
        var saved = new ControlRoomAuth(_root).ReadPurchaseState(_code)!;
        Assert.Equal("segment-1", Assert.Single(saved.RunningRoutes[host.RoundId + ":" + A]));
    }
}
