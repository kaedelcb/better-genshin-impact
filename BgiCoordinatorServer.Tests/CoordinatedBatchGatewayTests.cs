using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public class CoordinatedBatchGatewayTests
{
    private static GatewayEnvelope Command(string name, object payload) => new()
    {
        Type = GatewayProtocol.MessageTypes.Command, Name = name,
        RequestId = Guid.NewGuid().ToString("N"), Payload = GatewayEnvelope.ToPayload(payload),
    };

    private static async Task<(GatewayTestHarness H, GatewayHandlerContext[] Clients, string Room)> Setup(int count = 1)
    {
        var h = new GatewayTestHarness();
        var room = "B" + Guid.NewGuid().ToString("N")[..8];
        return (h, await JoinExecutors(h, room, count), room);
    }

    private static async Task<GatewayHandlerContext[]> JoinExecutors(GatewayTestHarness h, string room, int count)
    {
        var clients = Enumerable.Range(0, count).Select(_ => GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"))).ToArray();
        for (var i = 0; i < count; i++)
        {
            await h.Dispatcher.DispatchAsync(clients[i], GatewayTestHarness.HelloEnvelope());
            await h.Ops.JoinControlRoomAsync(clients[i], room, "pw", "u" + i, "name" + i, clientInstanceId: "instance" + i);
            await h.Ops.ReportControlStatusAsync(clients[i], new ControlStatus
            {
                RoomCode = room, PlayerUid = "u" + i, ExpectedHoeingPlayers = count,
                OnlineHoeingGroupNames = ["group" + i], OnlineHoeingGroupTypes = ["group"],
            });
        }
        return clients;
    }

    private static CoordinatedBatchSnapshot Snapshot(GatewayEnvelope response)
    {
        Assert.Null(GatewayTestHarness.ErrorCode(response));
        return response.Payload!.Deserialize<CoordinatedBatchSnapshot>(GatewayJson.Options)!;
    }

    private static Task<GatewayEnvelope> Begin(GatewayTestHarness h, GatewayHandlerContext client,
        string request = "request", string[]? targets = null, DateTimeOffset? expiry = null)
        => h.Dispatcher.DispatchAsync(client, Command(GatewayProtocol.Names.ControlBatchBegin,
            new { requestId = request, targetUids = targets ?? ["u0"], expiresAtUtc = expiry ?? DateTimeOffset.UtcNow.AddMinutes(2) }));

    private static Task<GatewayEnvelope> Update(GatewayTestHarness h, GatewayHandlerContext client,
        CoordinatedBatchSnapshot s, string uid = "u0", string stage = "", string result = "", string reason = "",
        string? batchId = null, string? token = null, bool restartEligible = false, string? restartProof = null,
        string restartEvidence = "")
        => h.Dispatcher.DispatchAsync(client, Command(GatewayProtocol.Names.ControlBatchUpdate, new
        {
            generation = s.Generation, token = token ?? uid, batchId = batchId ?? s.BatchId,
            layout = "group", index = s.Index, attempt = s.Attempt, stage, result, reason,
            restartEligible, restartProof, restartEvidence,
        }));

    private static async Task<CoordinatedBatchSnapshot> Run(GatewayTestHarness h, GatewayHandlerContext[] clients, CoordinatedBatchSnapshot state)
    {
        foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
            for (var i = 0; i < clients.Length; i++) state = Snapshot(await Update(h, clients[i], state, "u" + i, stage));
        Assert.Equal("running", state.Phase);
        return state;
    }

    private static Task<GatewayEnvelope> ResetCleaned(GatewayTestHarness h, GatewayHandlerContext client,
        string resetId, string batchId)
        => h.Dispatcher.DispatchAsync(client, Command(GatewayProtocol.Names.ControlBatchResetCleaned,
            new { resetId, batchId }));

    private static Task<GatewayEnvelope> CancelBegin(GatewayTestHarness h, GatewayHandlerContext client,
        CoordinatedBatchSnapshot state, string? request = null, string? batchId = null, int? generation = null)
        => h.Dispatcher.DispatchAsync(client, Command(GatewayProtocol.Names.ControlBatchCancelBegin,
            new { requestId = request ?? state.RequestId, batchId = batchId ?? state.BatchId, generation = generation ?? state.Generation }));

    private static void AssertNoResetGrants(GatewayTestHarness h)
    {
        foreach (var field in new[] { "_processedResetResults", "_resetCleanupExecutors" })
        {
            var grants = (System.Collections.IDictionary)typeof(RoomOperations)
                .GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(h.Ops)!;
            Assert.Empty(grants);
        }
    }

    private static int Events(GatewayTestHarness h, string name) => h.GatewayClientProxy.Invocations.Count(call =>
        call.Arguments.Count >= 2 && call.Arguments[0] as string == GatewayProtocol.Callbacks.Event
        && call.Arguments[1] is object?[] { Length: > 0 } args && args[0] is GatewayEnvelope e && e.Name == name);

    [Fact]
    public async Task PendingExecutorCanRegisterFromReplayedStartAfterItsStatusReport()
    {
        var (h, clients, room) = await Setup(2);
        var batch = Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"]));
        var pending = Snapshot(await Update(h, clients[0], batch, stage: "registered"));
        Assert.Equal("registering", pending.Phase);

        // The first start was not handled by u1. Capture only its subsequent delivery.
        var pendingExecutor = new Mock<ISingleClientProxy>();
        pendingExecutor.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        h.GatewayHub.Setup(hub => hub.Clients.Client(clients[1].ConnectionId)).Returns(pendingExecutor.Object);
        h.GatewayClientProxy.Invocations.Clear();

        Task ReportStatus(int member) => h.Ops.ReportControlStatusAsync(clients[member], new ControlStatus
        {
            RoomCode = room, PlayerUid = "u" + member, ExpectedHoeingPlayers = 2,
            OnlineHoeingGroupNames = ["group" + member], OnlineHoeingGroupTypes = ["group"],
        });
        IEnumerable<GatewayEnvelope> Starts() => pendingExecutor.Invocations
            .SelectMany(call => (object?[])call.Arguments[1])
            .OfType<GatewayEnvelope>().Where(e => e.Name == GatewayProtocol.Events.ControlBatchStart);

        await ReportStatus(0);
        Assert.Empty(Starts());
        Assert.Equal(0, Events(h, GatewayProtocol.Events.ControlBatchStart));
        await ReportStatus(1);
        await ReportStatus(1);
        var replay = Assert.Single(Starts()).Payload!.Deserialize<CoordinatedBatchSnapshot>(GatewayJson.Options)!;
        Assert.Equal(pending.BatchId, replay.BatchId);
        Assert.Equal(pending.Generation, replay.Generation);
        Assert.Equal(pending.Revision, replay.Revision);
        Assert.Equal(pending.ParticipantUids, replay.ParticipantUids);
        Assert.Equal("preparing", Snapshot(await Update(h, clients[1], replay, "u1", "registered")).Phase);
        await ReportStatus(1);
        Assert.Single(Starts());
    }

    [Fact]
    public async Task AllReadyCreatesAuthorityAndGatewayReturnsRealSnapshot()
    {
        var (h, clients, _) = await Setup();
        Assert.Null((await h.Dispatcher.DispatchAsync(clients[0], Command(GatewayProtocol.Names.ControlBatchCurrent, new { }))).Payload);
        await h.Ops.ReportOnlineEventAsync(clients[0], 7, true);
        var state = Snapshot(await h.Dispatcher.DispatchAsync(clients[0], Command(GatewayProtocol.Names.ControlBatchCurrent, new { })));
        Assert.Equal("registering", state.Phase);
        Assert.True(state.StateContinuation);
        Assert.Contains(GatewayProtocol.HoeingStateContinuationCapability, GatewayProtocol.ServerCapabilities);
        Assert.Equal("online", state.Source);
        Assert.Equal(7, state.IntentGenerations["u0"]);
        Assert.True(state.Generation > 0);
        Assert.Equal(1, Events(h, GatewayProtocol.Events.ControlBatchStart));
        Assert.Equal(0, Events(h, "control.allReady"));
        state = Snapshot(await Update(h, clients[0], state, stage: "registered"));
        Assert.Equal("preparing", state.Phase);
        state = Snapshot(await Update(h, clients[0], state, stage: "prepared"));
        Assert.Equal("takeover", state.Phase);
        Assert.Equal("running", Snapshot(await Update(h, clients[0], state, stage: "takeoverConfirmed")).Phase);
    }

    [Fact]
    public async Task UnregisteredPreviousRound_NextAllReadyKeepsOriginalAuthority()
    {
        var (h, clients, _) = await Setup();
        await h.Ops.ReportOnlineEventAsync(clients[0], 48, true);
        var first = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        await h.Ops.ReportOnlineEventAsync(clients[0], 49, true);
        var current = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        Assert.Equal(first.BatchId, current.BatchId);
        Assert.Equal(first.Revision, current.Revision);
        Assert.Equal("registering", current.Phase);
        Assert.Equal(1, Events(h, GatewayProtocol.Events.ControlBatchStart));
    }

    [Fact]
    public async Task ManualStartSupersedesPartiallyRegisteredAutomaticBatch()
    {
        var (h, clients, _) = await Setup(2);
        await h.Ops.ReportOnlineEventAsync(clients[0], 7, true);
        await h.Ops.ReportOnlineEventAsync(clients[1], 8, true);
        var automatic = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        automatic = Snapshot(await Update(h, clients[0], automatic, stage: "registered"));
        Assert.Equal("registering", automatic.Phase);
        h.GatewayClientProxy.Invocations.Clear();

        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "invalid", ["missing"])));
        Assert.Equal(automatic.Revision, h.Ops.CurrentCoordinatedBatch(clients[0])!.Revision);

        var manual = Snapshot(await Begin(h, clients[0], "manual", ["u0", "u1"]));
        Assert.Equal("manual", manual.Source);
        Assert.True(manual.Generation > automatic.Generation);
        var events = h.GatewayClientProxy.Invocations
            .SelectMany(call => call.Arguments[1] as object?[] ?? [])
            .OfType<GatewayEnvelope>()
            .Where(e => e.Name is GatewayProtocol.Events.ControlBatchState or GatewayProtocol.Events.ControlBatchStart)
            .ToArray();
        Assert.Equal(new[] { GatewayProtocol.Events.ControlBatchState, GatewayProtocol.Events.ControlBatchState,
            GatewayProtocol.Events.ControlBatchStart, GatewayProtocol.Events.ControlBatchStart }, events.Select(e => e.Name));
        foreach (var evt in events.Take(2))
        {
            var replaced = Snapshot(evt);
            Assert.Equal(automatic.BatchId, replaced.BatchId);
            Assert.Equal("aborted", replaced.Phase);
            Assert.Equal("manual_start_superseded", replaced.Reason);
            Assert.True(replaced.CleanupComplete);
        }
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, clients[1], automatic, "u1", "registered")));
        Assert.Equal(manual.BatchId, Snapshot(await Begin(h, clients[0], "manual", ["u0", "u1"])).BatchId);
        Assert.Equal(2, Events(h, GatewayProtocol.Events.ControlBatchStart));
        Assert.Equal("running", (await Run(h, clients, manual)).Phase);
    }

    [Fact]
    public async Task ManualStartLeavesAutomaticBatchInPreparationIntact()
    {
        var (h, clients, _) = await Setup();
        await h.Ops.ReportOnlineEventAsync(clients[0], 7, true);
        var automatic = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        automatic = Snapshot(await Update(h, clients[0], automatic, stage: "registered"));
        Assert.Equal("preparing", automatic.Phase);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "manual")));
        var current = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        Assert.Equal(automatic.BatchId, current.BatchId);
        Assert.Equal(automatic.Revision, current.Revision);
    }

    [Fact]
    public async Task ActivePreviousRound_NextGenerationDoesNotAbortOrBroadcastPhantomStart()
    {
        var (h, clients, _) = await Setup();
        await h.Ops.ReportOnlineEventAsync(clients[0], 48, true);
        var first = await Run(h, clients, h.Ops.CurrentCoordinatedBatch(clients[0])!);
        await h.Ops.ReportOnlineEventAsync(clients[0], 49, true);
        var current = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        Assert.Equal(first.BatchId, current.BatchId);
        Assert.Equal(first.Revision, current.Revision);
        Assert.Equal("running", current.Phase); // 旧f541571e7断言aborted；新开始必须无损拒绝。
        Assert.Equal(1, Events(h, GatewayProtocol.Events.ControlBatchStart));
        Assert.Equal(0, Events(h, GatewayProtocol.Events.ControlBatchState));
    }

    [Fact]
    public async Task OfflinePostMemberReleasesOnlyItsWait_AndNextRoundCanStartAfterOnlinePeerCleans()
    {
        var (h, clients, room) = await Setup(2);
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        state = Snapshot(await Update(h, clients[0], state, result: "succeeded"));
        state = Snapshot(await Update(h, clients[1], state, "u1", result: "succeeded"));
        Assert.Equal("completed", state.Phase);
        await h.Ops.ReportControlStatusAsync(clients[1], new ControlStatus
        {
            RoomCode = room, PlayerUid = "u1", HoeingBatchId = state.BatchId,
            HoeingStartPhase = "completionPending", HoeingStartMessage = "正在跟踪同一个绑定完成动作",
            HoeingCompletionAction = new("runSpecified", "onedragon", "收尾一条龙", 0),
        });
        await h.Ops.HandleDisconnectAsync(clients[1], null);
        var released = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        var offline = Assert.Single(released.Members.Where(m => m.Uid == "u1"));
        Assert.True(offline.CompletionWaitReleased);
        Assert.Equal("succeeded", offline.Result);
        Assert.NotEqual("cleaned", offline.Stage); // 没有伪造执行端的物理清理回执。
        Assert.False(released.CleanupComplete); // 在线成员的后续仍须结束。
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next", ["u0"])));
        var row = Assert.Single(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Where(p => p.PlayerUid == "u1"));
        Assert.False(row.Online);
        Assert.Null(row.HoeingBatchId);
        Assert.Equal("收尾一条龙", row.HoeingCompletionAction!.TaskName); // 只清运行状态，保留绑定配置。
        Assert.Equal("offlineCompletion", row.HoeingStartPhase);
        Assert.True(row.HoeingCompletionWaitReleased);
        Assert.Equal("成员已离线，后续任务状态未确认，不影响下次联机锄地。", row.HoeingStartMessage);
        state = Snapshot(await Update(h, clients[0], state, stage: "cleaned"));
        Assert.True(state.CleanupComplete);
        var next = Snapshot(await Begin(h, clients[0], "next", ["u0"]));
        Assert.NotEqual(state.BatchId, next.BatchId);
        // 旧成员重连后的旧回执不能清掉或改写新一轮。
        var rejoined = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(rejoined, GatewayTestHarness.HelloEnvelope());
        await h.Ops.JoinControlRoomAsync(rejoined, room, "pw", "u1", "name1", clientInstanceId: "instance1");
        Assert.Null(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "u1").HoeingStartPhase);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, rejoined, state, "u1", stage: "cleaned")));
        Assert.Equal(next.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
        Assert.Equal("registering", h.Ops.CurrentCoordinatedBatch(clients[0])!.Phase);
        // 旧任务在重连后重新上报执行中，释放事实仍须随成员列表下发。
        await h.Ops.ReportControlStatusAsync(rejoined, new ControlStatus
        {
            RoomCode = room, PlayerUid = "u1", HoeingBatchId = state.BatchId,
            HoeingStartPhase = "completionPending", HoeingStartMessage = "正在跟踪同一个绑定完成动作",
        });
        Assert.True(row.Online);
        Assert.True(row.HoeingCompletionWaitReleased);
        Assert.Equal(next.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
    }

    [Fact]
    public async Task MemberDisconnectsBeforeLastPeerFinishes_WaitReleasesOnlyAfterJointCompletion()
    {
        var (h, clients, _) = await Setup(2);
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        state = Snapshot(await Update(h, clients[1], state, "u1", result: "succeeded"));
        await h.Ops.HandleDisconnectAsync(clients[1], null);
        Assert.False(h.Ops.CurrentCoordinatedBatch(clients[0])!.Members.Single(m => m.Uid == "u1").CompletionWaitReleased);
        state = Snapshot(await Update(h, clients[0], state, result: "succeeded"));
        Assert.Equal("completed", state.Phase);
        Assert.True(state.Members.Single(m => m.Uid == "u1").CompletionWaitReleased);
        state = Snapshot(await Update(h, clients[0], state, stage: "cleaned"));
        Assert.True(state.CleanupComplete);
        Assert.NotEqual(state.BatchId, Snapshot(await Begin(h, clients[0], "next", ["u0"])).BatchId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineMemberCannotReleaseRunningOrAbortedHoeing(bool abort)
    {
        var (h, clients, _) = await Setup(2);
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        if (abort) state = Snapshot(await Update(h, clients[0], state, result: "cancelled"));
        await h.Ops.HandleDisconnectAsync(clients[1], null);
        var current = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        Assert.False(current.Members.Single(m => m.Uid == "u1").CompletionWaitReleased);
        Assert.False(current.CleanupComplete);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next", ["u0"])));
        Assert.Equal(state.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
    }

    [Fact]
    public async Task OrphanedPostStatusBroadcastsReleasedFact_AndNewBatchDoesNotInheritIt()
    {
        var (h, clients, room) = await Setup();
        ControlStatus Post(string batch) => new()
        {
            RoomCode = room, PlayerUid = "u0", HoeingBatchId = batch,
            HoeingStartPhase = "completionPending", HoeingStartMessage = "正在跟踪同一个绑定完成动作",
            OnlineHoeingGroupNames = ["group0"], OnlineHoeingGroupTypes = ["group"],
        };
        await h.Ops.ReportControlStatusAsync(clients[0], Post("old-server-before-restart"));
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
        var row = Assert.Single(h.RoomManager.GetControlRoomPlayers("CTRL_" + room));
        Assert.True(row.HoeingCompletionWaitReleased);
        var invocation = h.LegacyGroupProxy.Invocations.Last(i => i.Arguments[0] as string == "ControlRoomPlayersUpdated");
        var update = Assert.IsType<ControlRoomPlayersUpdate>(((object?[])invocation.Arguments[1])[0]);
        var sent = Assert.Single(update.Changed!);
        Assert.True(sent.HoeingCompletionWaitReleased);
        var packet = JsonSerializer.SerializeToNode(update, GatewayJson.Options)!;
        Assert.True(packet["changed"]![0]!["hoeingCompletionWaitReleased"]!.GetValue<bool>());

        var current = Snapshot(await Begin(h, clients[0]));
        await h.Ops.ReportControlStatusAsync(clients[0], Post(current.BatchId));
        Assert.False(row.HoeingCompletionWaitReleased);
        Assert.True(sent.HoeingCompletionWaitReleased); // 已排队广播不被新上报改写。
        Assert.Equal("old-server-before-restart", sent.HoeingBatchId);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next")));
        await h.Ops.HandleDisconnectAsync(clients[0], null);
        Assert.False(row.HoeingCompletionWaitReleased); // 当前轮尚未结束，离线不能伪造已解除。
    }

    [Fact]
    public async Task KnownCompletedCardIsPreservedWhenMemberDisconnectsAfterCleanup()
    {
        var (h, clients, room) = await Setup();
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0])));
        state = Snapshot(await Update(h, clients[0], state, result: "succeeded"));
        state = Snapshot(await Update(h, clients[0], state, stage: "cleaned"));
        await h.Ops.ReportControlStatusAsync(clients[0], new ControlStatus
        {
            RoomCode = room, PlayerUid = "u0", HoeingBatchId = state.BatchId,
            HoeingStartPhase = "completed", HoeingStartMessage = "联机锄地和后续任务全部完成。",
        });
        await h.Ops.HandleDisconnectAsync(clients[0], null);
        var row = Assert.Single(h.RoomManager.GetControlRoomPlayers("CTRL_" + room));
        Assert.Null(row.HoeingBatchId);
        Assert.Equal("completed", row.HoeingStartPhase);
        Assert.Equal("联机锄地和后续任务全部完成。", row.HoeingStartMessage);
        Assert.True(state.CleanupComplete);
    }

    [Fact]
    public async Task StaleDisconnectCannotReleaseReconnectedOnlinePostMember()
    {
        var (h, clients, room) = await Setup(2);
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        state = Snapshot(await Update(h, clients[0], state, result: "succeeded"));
        state = Snapshot(await Update(h, clients[1], state, "u1", result: "succeeded"));
        var replacement = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(replacement, GatewayTestHarness.HelloEnvelope());
        await h.Ops.JoinControlRoomAsync(replacement, room, "pw", "u1", "name1", clientInstanceId: "instance1");
        await h.Ops.HandleDisconnectAsync(clients[1], null);
        Assert.False(h.Ops.CurrentCoordinatedBatch(clients[0])!.Members.Single(m => m.Uid == "u1").CompletionWaitReleased);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next", ["u0"])));
    }

    [Fact]
    public async Task ManualReplayReturnsOriginalIdentityWithoutAnotherStart()
    {
        var (h, clients, _) = await Setup();
        var first = Snapshot(await Begin(h, clients[0]));
        var repeat = Snapshot(await Begin(h, clients[0]));
        Assert.Equal(first.BatchId, repeat.BatchId);
        Assert.Equal(first.Generation, repeat.Generation);
        Assert.Equal(1, Events(h, GatewayProtocol.Events.ControlBatchStart));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "another")));
        Assert.Equal(first.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
        Assert.Equal(first.Revision, h.Ops.CurrentCoordinatedBatch(clients[0])!.Revision);
    }

    // Ordinary begin cancellation is distinct from reset: only real registered executors
    // owe cleaned, and replay/identity failures must never revoke an accepted successor.
    [Fact]
    public async Task CancelUnregisteredManualBegin_ReturnsTerminalSnapshotAndImmediatelyAllowsNextBatch()
    {
        var (h, clients, _) = await Setup(2);
        var state = Snapshot(await Begin(h, clients[0], "cancel-request", ["u0", "u1"]));
        var cancelled = Snapshot(await CancelBegin(h, clients[0], state));
        Assert.Equal(state.BatchId, cancelled.BatchId);
        Assert.Equal(state.Generation, cancelled.Generation);
        Assert.Equal("cancel-request", cancelled.RequestId);
        Assert.Equal("manual", cancelled.Source);
        Assert.Equal("aborted", cancelled.Phase);
        Assert.Equal("begin_cancelled", cancelled.Reason);
        Assert.True(cancelled.CleanupComplete);
        Assert.All(cancelled.Members, member => Assert.Equal("cleaned", member.Stage));
        Assert.Equal(clients.Length, Events(h, GatewayProtocol.Events.ControlBatchState));
        AssertNoResetGrants(h);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await ResetCleaned(h, clients[0], state.RequestId, state.BatchId)));
        var next = Snapshot(await Begin(h, clients[0], "next", ["u0", "u1"]));
        Assert.NotEqual(state.BatchId, next.BatchId);
        Assert.True(next.Generation > state.Generation);
        Assert.Equal("registering", next.Phase);
        Assert.Equal(2 * clients.Length, Events(h, GatewayProtocol.Events.ControlBatchStart));
    }

    [Theory]
    [InlineData("partiallyRegistered")]
    [InlineData("registered")]
    [InlineData("running")]
    [InlineData("completed")]
    public async Task CancelRegisteredRunningOrCompletedManualBegin_RequiresRealCleanedAndPreservesResults(string phase)
    {
        var (h, clients, _) = await Setup(2);
        var state = Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"]));
        if (phase is "running" or "completed") state = await Run(h, clients, state);
        else
        {
            state = Snapshot(await Update(h, clients[0], state, stage: "registered"));
            if (phase == "registered") state = Snapshot(await Update(h, clients[1], state, "u1", stage: "registered"));
        }
        if (phase == "completed")
        {
            state = Snapshot(await Update(h, clients[0], state, result: "succeeded"));
            state = Snapshot(await Update(h, clients[1], state, "u1", result: "succeeded"));
            Assert.Equal("completed", state.Phase);
            Assert.False(state.CleanupComplete); // Retained post-task responsibility must also be revoked.
        }
        var cancelled = Snapshot(await CancelBegin(h, clients[0], state));
        Assert.Equal("aborted", cancelled.Phase);
        Assert.Equal("begin_cancelled", cancelled.Reason);
        Assert.Equal(state.BatchId, cancelled.BatchId);
        Assert.Equal(state.Generation, cancelled.Generation);
        Assert.False(cancelled.CleanupComplete);
        Assert.All(cancelled.Members, member =>
        {
            var original = state.Members.Single(m => m.Uid == member.Uid);
            Assert.Equal(original.Result, member.Result);
            Assert.Equal(original.Stage == "pending" ? "cleaned" : original.Stage, member.Stage);
            Assert.False(member.CompletionWaitReleased);
        });
        AssertNoResetGrants(h);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next", ["u0", "u1"])));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, clients[0], cancelled, stage: "cleaned", token: "wrong-token")));
        var late = Snapshot(await Update(h, clients[0], cancelled, stage: "takeoverConfirmed", result: "succeeded"));
        Assert.Equal(cancelled.Revision, late.Revision); // A late execution report cannot undo the cancellation.
        Assert.Equal("aborted", late.Phase);
        Assert.Equal("begin_cancelled", late.Reason);
        var cleaned = Snapshot(await Update(h, clients[0], cancelled, stage: "cleaned"));
        if (phase != "partiallyRegistered")
        {
            Assert.False(cleaned.CleanupComplete);
            Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next", ["u0", "u1"])));
            cleaned = Snapshot(await Update(h, clients[1], cleaned, "u1", stage: "cleaned"));
        }
        Assert.True(cleaned.CleanupComplete); // Ordinary cleaned is sufficient: cancellation created no reset wait.
        AssertNoResetGrants(h);
        Assert.NotEqual(state.BatchId, Snapshot(await Begin(h, clients[0], "next", ["u0", "u1"])).BatchId);
    }

    [Theory]
    [InlineData("request")]
    [InlineData("batch")]
    [InlineData("generation")]
    [InlineData("uid")]
    [InlineData("emptyRequest")]
    [InlineData("emptyBatch")]
    [InlineData("zeroGeneration")]
    public async Task CancelBeginWithWrongIdentity_RejectsWithoutMutatingCurrentBatch(string mismatch)
    {
        var (h, clients, _) = await Setup(2);
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        var events = Events(h, GatewayProtocol.Events.ControlBatchState);
        var rejected = await CancelBegin(h, mismatch == "uid" ? clients[1] : clients[0], state,
            request: mismatch == "request" ? "other-request" : mismatch == "emptyRequest" ? "" : state.RequestId,
            batchId: mismatch == "batch" ? "other-batch" : mismatch == "emptyBatch" ? "" : state.BatchId,
            generation: mismatch == "generation" ? state.Generation + 1 : mismatch == "zeroGeneration" ? 0 : state.Generation);
        Assert.NotNull(GatewayTestHarness.ErrorCode(rejected));
        var current = Snapshot(await h.Dispatcher.DispatchAsync(clients[0], Command(GatewayProtocol.Names.ControlBatchCurrent, new { })));
        Assert.Equal(JsonSerializer.Serialize(state, GatewayJson.Options), JsonSerializer.Serialize(current, GatewayJson.Options));
        Assert.Equal(events, Events(h, GatewayProtocol.Events.ControlBatchState));
        Assert.Equal(clients.Length, Events(h, GatewayProtocol.Events.ControlBatchStart));
        AssertNoResetGrants(h);
    }

    [Fact]
    public async Task CancelOnlineBegin_CannotRevokeNonmanualBatch()
    {
        var (h, clients, _) = await Setup();
        await h.Ops.ReportOnlineEventAsync(clients[0], 73, true);
        var state = await Run(h, clients, h.Ops.CurrentCoordinatedBatch(clients[0])!);
        Assert.Equal("online", state.Source);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await CancelBegin(h, clients[0], state)));
        var current = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        Assert.Equal(JsonSerializer.Serialize(state, GatewayJson.Options), JsonSerializer.Serialize(current, GatewayJson.Options));
        Assert.Equal(0, Events(h, GatewayProtocol.Events.ControlBatchState));
        Assert.Equal(1, Events(h, GatewayProtocol.Events.ControlBatchStart));
        AssertNoResetGrants(h);
    }

    [Fact]
    public async Task CancelBeginReplay_ReturnsOriginalSnapshotWithoutMutatingOrDisarmingSuccessor()
    {
        var (h, clients, room) = await Setup(2);
        var original = Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"]));
        var cancelled = Snapshot(await CancelBegin(h, clients[0], original));
        foreach (var client in clients) h.RoomManager.ReportOnlineEvent("CTRL_" + room, client.ConnectionId, 90);
        var terminalEvents = Events(h, GatewayProtocol.Events.ControlBatchState);
        var duplicate = Snapshot(await CancelBegin(h, clients[0], original));
        Assert.Equal(cancelled.Revision, duplicate.Revision);
        Assert.Equal(terminalEvents, Events(h, GatewayProtocol.Events.ControlBatchState));
        Assert.All(h.RoomManager.GetControlRoomPlayers("CTRL_" + room), player => Assert.False(player.OnlineEventConsumed));
        // The same request string belongs to a different initiating UID, so it is a new request.
        var next = await Run(h, clients, Snapshot(await Begin(h, clients[1], targets: ["u0", "u1"])));
        Assert.NotEqual(original.BatchId, next.BatchId);
        foreach (var client in clients) h.RoomManager.ReportOnlineEvent("CTRL_" + room, client.ConnectionId, 91);
        var events = Events(h, GatewayProtocol.Events.ControlBatchState);
        for (var i = 0; i < 2; i++)
        {
            var replay = Snapshot(await CancelBegin(h, clients[0], original));
            Assert.Equal(JsonSerializer.Serialize(cancelled, GatewayJson.Options), JsonSerializer.Serialize(replay, GatewayJson.Options));
            var current = h.Ops.CurrentCoordinatedBatch(clients[0])!;
            Assert.Equal(JsonSerializer.Serialize(next, GatewayJson.Options), JsonSerializer.Serialize(current, GatewayJson.Options));
            Assert.All(h.RoomManager.GetControlRoomPlayers("CTRL_" + room), player => Assert.False(player.OnlineEventConsumed));
            Assert.Equal(events, Events(h, GatewayProtocol.Events.ControlBatchState));
            Assert.Equal(2 * clients.Length, Events(h, GatewayProtocol.Events.ControlBatchStart));
        }
        AssertNoResetGrants(h);
    }

    [Theory]
    [InlineData("unregistered")]
    [InlineData("running")]
    [InlineData("completed")]
    public async Task CancelBeginDuringPhysicalReset_CannotBypassExistingResetCleanupBarrier(string phase)
    {
        var (h, clients, _) = await Setup();
        var state = Snapshot(await Begin(h, clients[0]));
        if (phase != "unregistered") state = await Run(h, clients, state);
        if (phase == "completed")
        {
            state = Snapshot(await Update(h, clients[0], state, result: "succeeded"));
            state = Snapshot(await Update(h, clients[0], state, stage: "cleaned"));
            Assert.True(state.CleanupComplete);
        }
        var resetReply = await h.Dispatcher.DispatchAsync(clients[0], Command(GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "physical-reset", targetUids = new[] { "u0" }, expectedBatchId = state.BatchId, expectedGeneration = state.Generation }));
        Assert.Null(GatewayTestHarness.ErrorCode(resetReply));
        Assert.True(resetReply.Payload!.Deserialize<CoordinatedBatchResetResult>(GatewayJson.Options)!.Found);
        var cancelled = Snapshot(await CancelBegin(h, clients[0], state));
        Assert.Equal(state.BatchId, cancelled.BatchId);
        Assert.Equal(state.Generation, cancelled.Generation);
        Assert.Equal("aborted", cancelled.Phase);
        Assert.Equal(phase == "completed" ? "begin_cancelled" : "manual_reset", cancelled.Reason);
        Assert.False(cancelled.CleanupComplete);
        Assert.Equal(state.Members.Single().Result, cancelled.Members.Single().Result);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next")));
        Assert.False(Snapshot(await Update(h, clients[0], cancelled, stage: "cleaned")).CleanupComplete);
        Assert.False(Snapshot(await CancelBegin(h, clients[0], state)).CleanupComplete);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await ResetCleaned(h, clients[0], state.RequestId, state.BatchId)));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next")));
        Assert.True(Snapshot(await ResetCleaned(h, clients[0], "physical-reset", state.BatchId)).CleanupComplete);
        Assert.NotEqual(state.BatchId, Snapshot(await Begin(h, clients[0], "next")).BatchId);
    }

    [Fact]
    public async Task CompletedAndAbortedBatchesKeepOwnershipUntilEveryRegisteredMemberCleans()
    {
        foreach (var result in new[] { "succeeded", "cancelled" })
        {
            var (h, clients, _) = await Setup();
            var state = await Run(h, clients, Snapshot(await Begin(h, clients[0])));
            state = Snapshot(await Update(h, clients[0], state, result: result));
            Assert.False(state.CleanupComplete);
            Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next")));
            var cleaned = Snapshot(await Update(h, clients[0], state, stage: "cleaned"));
            Assert.True(cleaned.CleanupComplete);
            var next = Snapshot(await Begin(h, clients[0], "next"));
            Assert.NotEqual(state.BatchId, next.BatchId);
            Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, clients[0], state, stage: "cleaned")));
            Assert.Equal(next.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
        }
    }

    [Fact]
    public async Task MissingCapabilityRejectsWholeRosterBeforeAnyStartNotification()
    {
        var (h, clients, _) = await Setup(2);
        h.Capabilities.AllowAll = false;
        h.Capabilities.SupportedConnections.Add(clients[0].ConnectionId);
        var rejected = await Begin(h, clients[0], targets: ["u0", "u1"]);
        Assert.NotNull(GatewayTestHarness.ErrorCode(rejected));
        Assert.Contains("hoeing_start_capability_required:u1", rejected.Payload!.ToJsonString());
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
        Assert.Equal(0, Events(h, GatewayProtocol.Events.ControlBatchStart));
        await h.Ops.ReportOnlineEventAsync(clients[0], 1, true);
        await h.Ops.ReportOnlineEventAsync(clients[1], 1, true);
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
        Assert.Equal(0, Events(h, GatewayProtocol.Events.ControlBatchStart));
    }

    [Fact]
    public async Task PreparationFailureImmediatelyNotifiesFixedRosterWithoutTakeover()
    {
        var (h, clients, _) = await Setup(2);
        var state = Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"]));
        state = Snapshot(await Update(h, clients[0], state, stage: "registered"));
        state = Snapshot(await Update(h, clients[1], state, "u1", "registered"));
        var failed = Snapshot(await Update(h, clients[1], state, "u1", result: "preparation_failed", reason: "config_missing"));
        Assert.Equal("aborted", failed.Phase);
        Assert.Contains("u1:preparing:config_missing", failed.Reason);
        Assert.DoesNotContain(failed.Members, m => m.Stage == "takeoverConfirmed");
        Assert.Equal(2, Events(h, GatewayProtocol.Events.ControlBatchState));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejoinAfterInterruption_OnlyLiveBatchAcceptsOrdinaryFailureReports(bool restart)
    {
        // 重启只保留控制房间登记。两组使用相同的执行实例，均通过新连接重新入房。
        var registry = new ControlRoomAuth();
        var h = new GatewayTestHarness(controlRoomAuth: registry);
        const string room = "B12345678";
        string[] uids = ["u0", "u1", "u2", "u3"];
        var clients = await JoinExecutors(h, room, uids.Length);
        var original = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: uids)));
        if (restart) h = new GatewayTestHarness(controlRoomAuth: registry);
        else foreach (var client in clients) await h.Ops.HandleDisconnectAsync(client, null);
        clients = await JoinExecutors(h, room, uids.Length);

        var current = await h.Dispatcher.DispatchAsync(clients[0], Command(GatewayProtocol.Names.ControlBatchCurrent, new { }));
        Assert.Null(GatewayTestHarness.ErrorCode(current));
        var failure = await Update(h, clients[0], original, result: "failed", reason: "hoeing_incomplete");
        if (restart)
        {
            // 无法用普通旧回执证明原批次仍有执行权，尤其不能由一个人重新开队。
            Assert.Null(current.Payload);
            Assert.Contains("batch_not_found", failure.Payload!.ToJsonString());
            Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
            Assert.Equal(0, Events(h, GatewayProtocol.Events.ControlBatchStart));
            return;
        }

        Assert.Equal(original.BatchId, Snapshot(current).BatchId);
        var next = Snapshot(failure);
        for (var i = 1; i < clients.Length; i++)
        {
            Assert.Equal("stopping", next.Phase);
            Assert.Equal(original.Attempt, next.Attempt);
            next = Snapshot(await Update(h, clients[i], original, uids[i], result: "stopped"));
        }
        Assert.Equal("shared_recovery", next.Reason);
        Assert.Equal(original.Index, next.Index);
        Assert.Equal(original.Attempt + 1, next.Attempt);
        var duplicate = Snapshot(await Update(h, clients[0], original, result: "failed"));
        Assert.Equal(next.Attempt, duplicate.Attempt);
        Assert.Equal("running", duplicate.Phase);
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("allFailed")]
    [InlineData("reset")]
    [InlineData("stop")]
    [InlineData("superseded")]
    public async Task RestartRequiresEveryOriginalExecutorAndActualFailure(string scenario)
    {
        var keys = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        var registry = new ControlRoomAuth();
        GatewayTestHarness Service() => new(controlRoomAuth: registry, dataProtection: keys);
        var h = Service();
        const string room = "B12345678";
        string[] uids = ["u0", "u1", "u2", "u3"];
        var clients = await JoinExecutors(h, room, uids.Length);
        var old = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: uids)));
        foreach (var i in Enumerable.Range(0, 3))
            Assert.Null(Snapshot(await Update(h, clients[i], old, uids[i], restartEligible: true)).RestartProof);
        var proofs = new string[4];
        foreach (var i in new[] { 3, 0, 1, 2 })
        {
            var response = Snapshot(await Update(h, clients[i], old, uids[i], restartEligible: true));
            proofs[i] = Assert.IsType<string>(response.RestartProof);
        }
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0])!.RestartProof);
        h = Service();
        clients = await JoinExecutors(h, room, uids.Length);
        Task<GatewayEnvelope> Confirm(int i, bool failed = false, string? proof = null) =>
            Update(h, clients[i], old, uids[i], "takeoverConfirmed", failed ? "failed" : "",
                restartProof: proof ?? proofs[i], restartEvidence: failed ? "incomplete" : "active");
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Confirm(0, true, proofs[1])));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Confirm(0, true, "invalid")));
        if (scenario == "allFailed")
        {
            foreach (var i in new[] { 3, 1, 0, 1 })
                Assert.Equal("batch_restart_waiting", GatewayTestHarness.ErrorCode(await Confirm(i, true)));
            Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
            Assert.Equal("stopping", Snapshot(await Confirm(2, true)).Phase);
            foreach (var i in new[] { 0, 1, 3, 2 }) await Confirm(i, true);
            var retried = h.Ops.CurrentCoordinatedBatch(clients[0])!;
            Assert.Equal("shared_recovery", retried.Reason);
            Assert.Equal(old.Attempt + 1, retried.Attempt);
            return;
        }
        foreach (var i in new[] { 3, 1, 0, 2 })
            Assert.Equal("batch_restart_waiting", GatewayTestHarness.ErrorCode(await Confirm(i)));
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
        // 一名队友失去确认后，旧的运行中回执不能用于放行。重新确认后才可进入重试。
        if (scenario == "retry")
        {
            Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, clients[3], old, uids[3], result: "unknown")));
            Assert.Equal("batch_restart_waiting", GatewayTestHarness.ErrorCode(await Confirm(0, true)));
            Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
            Assert.Equal("stopping", Snapshot(await Confirm(3)).Phase);
        }
        if (scenario == "stop")
        {
            await h.Ops.SendRemoteCommandAsync(clients[0], new RemoteCommand
            {
                RoomCode = room, Cmd = "stop", SenderUid = "u0", Sender = "name0", Target = ["*"],
                CommandId = Guid.NewGuid().ToString("N"), Params = new() { ["stopScope"] = "all" }
            });
            Assert.Contains("batch_restart_not_authorized", (await Confirm(0, true)).Payload!.ToJsonString());
            Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
            return;
        }
        if (scenario == "reset")
        {
            var reset = await h.Dispatcher.DispatchAsync(clients[0], Command(GatewayProtocol.Names.ControlBatchReset,
                new { resetId = "stop", targetUids = new[] { "*" }, expectedBatchId = old.BatchId }));
            Assert.Null(GatewayTestHarness.ErrorCode(reset));
            Assert.NotNull(GatewayTestHarness.ErrorCode(await Confirm(0, true)));
            Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
            return;
        }
        if (scenario == "superseded")
        {
            var manual = Snapshot(await Begin(h, clients[0], "manual", uids));
            Assert.NotNull(GatewayTestHarness.ErrorCode(await Confirm(0, true)));
            Assert.Equal(manual.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
            return;
        }
        var stopping = Snapshot(await Confirm(0, true));
        Assert.Equal("stopping", stopping.Phase);
        Assert.Equal(old.BatchId, stopping.BatchId);
        Assert.True(stopping.Revision > old.Revision);
        Assert.Equal("stopping", Snapshot(await Confirm(0, true)).Phase);
        foreach (var i in new[] { 2, 1, 3 })
        {
            Assert.Equal(old.Attempt, stopping.Attempt);
            stopping = Snapshot(await Update(h, clients[i], old, uids[i], result: "stopped"));
        }
        Assert.Equal("running", stopping.Phase);
        Assert.Equal("shared_recovery", stopping.Reason);
        Assert.Equal(old.Attempt + 1, stopping.Attempt);
        Assert.Equal(stopping.Attempt, Snapshot(await Confirm(0, true)).Attempt);
        Assert.Equal(0, Events(h, GatewayProtocol.Events.ControlBatchStart));
    }

    [Fact]
    public async Task KnownParticipantFailureRetainsPriorityRecoveryWithOwnerIdentity()
    {
        var (h, clients, _) = await Setup();
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0])));
        var retry = Snapshot(await Update(h, clients[0], state, result: "failed"));
        Assert.Equal("running", retry.Phase);
        Assert.Equal(1, retry.Attempt);
        Assert.Equal("shared_recovery", retry.Reason);
        Assert.True(retry.PriorityRecovery);
        var next = Snapshot(await Update(h, clients[0], retry, result: "failed"));
        Assert.Equal("shared_recovery", next.Reason);
        Assert.Equal("running", next.Phase);
        Assert.Equal(2, next.Attempt);
    }

    [Fact]
    public async Task UnknownResultKeepsOriginalRequestUntilTheActualResultArrives()
    {
        var (h, clients, _) = await Setup();
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0])));
        var unknown = Snapshot(await Update(h, clients[0], state, result: "unknown", reason: "reply_lost"));
        Assert.True(unknown.StateContinuation);
        Assert.Equal("running", unknown.Phase);
        var member = Assert.Single(unknown.Members);
        Assert.Equal("u0", member.Uid);
        Assert.Equal("unknown", member.Result);
        Assert.Equal("reply_lost", member.Reason);
        Assert.Equal(state.BatchId, unknown.BatchId);
        Assert.Equal(state.Index, unknown.Index);
        Assert.Equal(state.Attempt, unknown.Attempt);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "replacement")));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, clients[0], unknown, stage: "cleaned")));
        var completed = Snapshot(await Update(h, clients[0], unknown, result: "succeeded"));
        Assert.Equal("completed", completed.Phase);
        Assert.Equal(state.BatchId, completed.BatchId);
        Assert.Equal("succeeded", Assert.Single(completed.Members).Result);
    }

    [Fact]
    public async Task ReplayedResetAndStaleBatchCannotAbortLaterBatch()
    {
        var (h, clients, _) = await Setup();
        var first = await Run(h, clients, Snapshot(await Begin(h, clients[0])));
        var resetCommand = Command(GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "reset", targetUids = new[] { "*" }, expectedGeneration = first.Generation, expectedBatchId = first.BatchId });
        var reset = await h.Dispatcher.DispatchAsync(clients[0], resetCommand);
        Assert.Null(GatewayTestHarness.ErrorCode(reset));
        Assert.Equal(1, Events(h, GatewayProtocol.Events.ControlBatchState));
        Assert.False(Snapshot(await Update(h, clients[0], first, stage: "cleaned")).CleanupComplete);
        Snapshot(await ResetCleaned(h, clients[0], "reset", first.BatchId));
        var next = Snapshot(await Begin(h, clients[0], "next"));
        var replay = await h.Dispatcher.DispatchAsync(clients[0], resetCommand);
        Assert.Equal(first.BatchId, replay.Payload!.Deserialize<CoordinatedBatchResetResult>(GatewayJson.Options)!.BatchId);
        var stale = await h.Dispatcher.DispatchAsync(clients[0], Command(GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "stale", targetUids = new[] { "*" }, expectedBatchId = first.BatchId }));
        Assert.Equal("stale_reset", stale.Payload!.Deserialize<CoordinatedBatchResetResult>(GatewayJson.Options)!.Reason);
        Assert.Equal(next.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
        Assert.Equal("registering", h.Ops.CurrentCoordinatedBatch(clients[0])!.Phase);
    }

    [Fact]
    public async Task FrozenBindingAndManualIntentConsumptionOnlyAffectSelectedMembers()
    {
        var (h, clients, room) = await Setup(2);
        await h.Ops.ReportOnlineEventAsync(clients[0], 4, true);
        h.RoomManager.ReportOnlineEvent("CTRL_" + room, clients[1].ConnectionId, 9);
        var state = Snapshot(await Begin(h, clients[0], targets: ["u0"]));
        Assert.True(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "u0").OnlineEventConsumed);
        Assert.False(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "u1").OnlineEventConsumed);
        await h.Ops.ReportControlStatusAsync(clients[0], new ControlStatus
        {
            RoomCode = room, PlayerUid = "u0", OnlineHoeingGroupNames = ["changed"], OnlineHoeingGroupTypes = ["onedragon"],
            HoeingBatchId = state.BatchId, HoeingStartPhase = "preparing", HoeingStartMessage = "检查资源",
        });
        Assert.Equal("group0", h.Ops.CurrentCoordinatedBatch(clients[0])!.Bindings["u0"][0].Name);
        Assert.Equal("group", state.Bindings["u0"][0].Type);
        var player = h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "u0");
        Assert.Equal("preparing", player.HoeingStartPhase);
        await h.Ops.ReportControlStatusAsync(clients[0], new ControlStatus { RoomCode = room, PlayerUid = "u0" });
        Assert.Null(player.HoeingBatchId);
        Assert.Null(player.HoeingStartPhase);
        Assert.Null(player.HoeingStartMessage);
    }

    [Fact]
    public async Task ExpiredManualRequestAndReplacedExecutorAreRejectedWithoutMutatingBatch()
    {
        var (h, clients, room) = await Setup();
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], expiry: DateTimeOffset.UtcNow.AddSeconds(-1))));
        var state = Snapshot(await Begin(h, clients[0]));
        var replacement = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(replacement, GatewayTestHarness.HelloEnvelope());
        await h.Ops.JoinControlRoomAsync(replacement, room, "pw", "u0", "replacement", clientInstanceId: "other-instance");
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, replacement, state, stage: "registered")));
        Assert.Equal(state.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
        Assert.Equal("registering", h.Ops.CurrentCoordinatedBatch(clients[0])!.Phase);
    }

    [Fact]
    public async Task FixedRosterWorldReadinessCannotUseOnlyCurrentlyPresentMembers()
    {
        var (h, clients, _) = await Setup(2);
        var batch = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        var host = GatewayHandlerContext.V3("game-host-" + Guid.NewGuid().ToString("N"));
        var member = GatewayHandlerContext.V3("game-member-" + Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(host, GatewayTestHarness.HelloEnvelope());
        await h.Dispatcher.DispatchAsync(member, GatewayTestHarness.HelloEnvelope());
        var create = await h.Dispatcher.DispatchAsync(host, Command(GatewayProtocol.Names.RoomCreate,
            new { playerName = "host", playerUid = "u0", expectedPlayerCount = 1, reportedVersion = "1.0.0",
                hoeingBatchId = batch.BatchId, expectedParticipantUids = batch.ParticipantUids }));
        Assert.Null(GatewayTestHarness.ErrorCode(create));
        var roomCode = create.Payload!["roomCode"]!.GetValue<string>();
        var room = h.RoomManager.GetRoom(roomCode)!;
        Assert.Equal(2, room.ExpectedPlayerCount);
        Assert.False(h.RoomManager.RecordWorldJoined(roomCode, host.ConnectionId));
        Assert.False((await h.Ops.GetHoeingStartupReadyAsync(host, batch.BatchId, batch.ParticipantUids)).Ready);
        var wrongBatch = await h.Ops.JoinRoomAsync(member, roomCode, "member", "u1", hoeingBatchId: "stale-batch");
        Assert.False(wrongBatch.Success);
        Assert.Equal("hoeing_start_identity_mismatch", wrongBatch.Error);
        var rejected = await h.Ops.JoinRoomAsync(member, roomCode, "host", "outsider", reportedVersion: room.Players[0].ReportedVersion, hoeingBatchId: batch.BatchId);
        Assert.False(rejected.Success);
        Assert.Equal("hoeing_start_not_participant", rejected.Error);
        Assert.True((await h.Ops.JoinRoomAsync(member, roomCode, "member", "u1", reportedVersion: room.Players[0].ReportedVersion, hoeingBatchId: batch.BatchId)).Success);
        Assert.False((await h.Ops.GetHoeingStartupReadyAsync(host, batch.BatchId, batch.ParticipantUids)).Ready);
        Assert.True(h.RoomManager.RecordWorldJoined(roomCode, member.ConnectionId));
        var readyQuery = Command(GatewayProtocol.Names.RoomGetState,
            new { section = "hoeingStartupReady", batchId = batch.BatchId, participantUids = batch.ParticipantUids });
        var readyReply = await h.Dispatcher.QueryAsync(host, readyQuery);
        Assert.Null(GatewayTestHarness.ErrorCode(readyReply));
        var ready = readyReply.Payload!["value"]!.Deserialize<HoeingStartupReadySnapshot>(GatewayJson.Options)!;
        Assert.True(ready.Ready);
        Assert.Equal(batch.ParticipantUids.Order(), ready.WorldJoinedUids.Order());
        room.GracePendingMembers[member.ConnectionId] = DateTime.UtcNow.AddSeconds(30);
        Assert.False((await h.Ops.GetHoeingStartupReadyAsync(host, batch.BatchId, batch.ParticipantUids)).Ready);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.GetHoeingStartupReadyAsync(host, "stale", batch.ParticipantUids));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.SetRoomConfigAsync(host,
            new RoomConfig { HoeingBatchId = "another", ExpectedParticipantUids = ["u0"] }));
        await h.Ops.SetRoomConfigAsync(host, new RoomConfig
            { HoeingBatchId = batch.BatchId, ExpectedParticipantUids = batch.ParticipantUids.ToList() });
        Assert.Equal(batch.BatchId, room.HostConfig!.HoeingBatchId);
    }

    [Fact]
    public async Task LegacyQuickCommandCannotBypassCapabilityAndBatchAuthority()
    {
        var (h, clients, room) = await Setup();
        h.Capabilities.AllowAll = false;
        await h.Ops.SendRemoteCommandAsync(clients[0], new RemoteCommand
        {
            RoomCode = room, Cmd = "start_group", CommandId = "old-quick", SenderUid = "u0", Target = ["u0"],
            Params = new Dictionary<string, object> { ["key"] = "一键锄地" },
        });
        Assert.Equal(0, Events(h, "control.remoteCommand"));
        Assert.Equal(0, Events(h, GatewayProtocol.Events.ControlBatchStart));
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
    }

    // These gateway regressions prove the admission decision at each physical-reset boundary;
    // old cleaned/token/post-task evidence alone cannot establish the new reset's completion.
    [Fact]
    public async Task UnregisteredReset_BlocksBeginAndOldCleanedUntilResetCleaned()
    {
        var (h, clients, _) = await Setup(2);
        var state = Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"]));
        var reset = await h.Ops.ResetCoordinatedBatchAsync(clients[0], "unregistered", ["u0"],
            expectedGeneration: state.Generation, expectedBatchId: state.BatchId);
        Assert.True(reset.Found);
        var pending = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        Assert.Equal("aborted", pending.Phase);
        Assert.All(pending.Members, member => Assert.Equal("cleaned", member.Stage));
        Assert.False(pending.CleanupComplete);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next")));
        Assert.False(Snapshot(await Update(h, clients[0], state, stage: "cleaned")).CleanupComplete);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await ResetCleaned(h, clients[1], reset.ResetId, state.BatchId)));
        Assert.True(Snapshot(await ResetCleaned(h, clients[0], reset.ResetId, state.BatchId)).CleanupComplete);
        Assert.NotEqual(state.BatchId, Snapshot(await Begin(h, clients[0], "next")).BatchId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlreadyCleanedTerminalReset_RequiresNewPhysicalConfirmation(bool completed)
    {
        var (h, clients, _) = await Setup();
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0])));
        state = Snapshot(await Update(h, clients[0], state, result: completed ? "succeeded" : "cancelled"));
        state = Snapshot(await Update(h, clients[0], state, stage: "cleaned"));
        Assert.True(state.CleanupComplete);
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "terminal-reset", ["u0"], expectedBatchId: state.BatchId);
        Assert.False(h.Ops.CurrentCoordinatedBatch(clients[0])!.CleanupComplete);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next")));
        Assert.False(Snapshot(await Update(h, clients[0], state, stage: "cleaned")).CleanupComplete);
        Assert.True(Snapshot(await ResetCleaned(h, clients[0], "terminal-reset", state.BatchId)).CleanupComplete);
        // Replaying the issued reset is idempotent and must not reopen a completed barrier.
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "terminal-reset", ["u0"], expectedBatchId: state.BatchId);
        Assert.True(h.Ops.CurrentCoordinatedBatch(clients[0])!.CleanupComplete);
        Assert.NotEqual(state.BatchId, Snapshot(await Begin(h, clients[0], "next")).BatchId);
    }

    [Fact]
    public async Task ReleasedOfflineCompletion_ResetDoesNotInventAnUndeliveredPhysicalWait()
    {
        var (h, clients, room) = await Setup(2);
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        state = Snapshot(await Update(h, clients[0], state, result: "succeeded"));
        state = Snapshot(await Update(h, clients[1], state, "u1", result: "succeeded"));
        await h.Ops.HandleDisconnectAsync(clients[1], null);
        state = Snapshot(await Update(h, clients[0], state, stage: "cleaned"));
        Assert.True(state.CleanupComplete);
        Assert.True(state.Members.Single(m => m.Uid == "u1").CompletionWaitReleased);
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "offline-reset", ["u0", "u1"], expectedBatchId: state.BatchId);
        Assert.False(h.Ops.CurrentCoordinatedBatch(clients[0])!.CleanupComplete); // Online u0 must really reset.
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next")));
        state = Snapshot(await ResetCleaned(h, clients[0], "offline-reset", state.BatchId));
        Assert.True(state.CleanupComplete);
        Assert.NotEqual("cleaned", state.Members.Single(m => m.Uid == "u1").Stage); // Never forge offline cleanup.
        var next = Snapshot(await Begin(h, clients[0], "next"));
        Assert.NotEqual(state.BatchId, next.BatchId);
        var rejoined = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(rejoined, GatewayTestHarness.HelloEnvelope());
        await h.Ops.JoinControlRoomAsync(rejoined, room, "pw", "u1", "name1", clientInstanceId: "instance1");
        Assert.NotNull(GatewayTestHarness.ErrorCode(await ResetCleaned(h, rejoined, "offline-reset", state.BatchId)));
        Assert.Equal(next.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
    }

    [Fact]
    public async Task OutstandingOnlineReset_SurvivesDisconnectAndOfflineReauthorization()
    {
        var (h, clients, room) = await Setup(2);
        var state = Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"]));
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "online-reset", ["u1"], expectedBatchId: state.BatchId);
        await h.Ops.HandleDisconnectAsync(clients[1], null);
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "offline-repair", ["u1"], expectedBatchId: state.BatchId);
        Assert.False(h.Ops.CurrentCoordinatedBatch(clients[0])!.CleanupComplete);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next")));
        var rejoined = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(rejoined, GatewayTestHarness.HelloEnvelope());
        await h.Ops.JoinControlRoomAsync(rejoined, room, "pw", "u1", "name1", clientInstanceId: "instance1");
        Assert.NotNull(GatewayTestHarness.ErrorCode(await ResetCleaned(h, rejoined, "online-reset", state.BatchId)));
        Assert.True(Snapshot(await ResetCleaned(h, rejoined, "offline-repair", state.BatchId)).CleanupComplete);
        Assert.NotEqual(state.BatchId, Snapshot(await Begin(h, clients[0], "next")).BatchId);
    }

    [Fact]
    public async Task NewResetSupersedesOnlyItsTargets_AndStaleOrDuplicateResetsCannotClearIt()
    {
        var (h, clients, _) = await Setup(2);
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "first-reset", ["*"], expectedBatchId: state.BatchId);
        Snapshot(await ResetCleaned(h, clients[0], "first-reset", state.BatchId));
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "later-reset", ["u0"], expectedBatchId: state.BatchId);
        var stale = await h.Ops.ResetCoordinatedBatchAsync(clients[0], "stale-reset", ["*"],
            expectedGeneration: state.Generation + 1, expectedBatchId: state.BatchId);
        Assert.Equal("stale_reset", stale.Reason);
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "first-reset", ["*"], expectedBatchId: state.BatchId);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await ResetCleaned(h, clients[0], "first-reset", state.BatchId)));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await ResetCleaned(h, clients[0], "stale-reset", state.BatchId)));
        // The later u0-only reset must not steal u1's still-valid first-reset receipt.
        Assert.False(Snapshot(await ResetCleaned(h, clients[1], "first-reset", state.BatchId)).CleanupComplete);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next", ["u0", "u1"])));
        Assert.True(Snapshot(await ResetCleaned(h, clients[0], "later-reset", state.BatchId)).CleanupComplete);
        Assert.True(Snapshot(await ResetCleaned(h, clients[0], "later-reset", state.BatchId)).CleanupComplete);
        Assert.NotEqual(state.BatchId, Snapshot(await Begin(h, clients[0], "next", ["u0", "u1"])).BatchId);
    }

    [Fact]
    public async Task IndependentAndNonparticipantReset_CannotAbortOrDisarmCurrentBatch()
    {
        var (h, clients, room) = await Setup(2);
        var independent = await h.Ops.ResetCoordinatedBatchAsync(clients[0], "no-batch", ["u0"]);
        Assert.False(independent.Found);
        Assert.Equal("", independent.BatchId);
        Assert.True(independent.Generation > 0);
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
        var state = Snapshot(await Begin(h, clients[0]));
        Assert.True(state.Generation > independent.Generation);
        h.RoomManager.ReportOnlineEvent("CTRL_" + room, clients[0].ConnectionId, 27);
        var nonparticipant = await h.Ops.ResetCoordinatedBatchAsync(clients[1], "unrelated", ["u1"],
            expectedBatchId: state.BatchId, expectedGeneration: state.Generation);
        Assert.False(nonparticipant.Found);
        Assert.Equal("", nonparticipant.BatchId);
        var empty = await h.Ops.ResetCoordinatedBatchAsync(clients[0], "empty", [], expectedBatchId: state.BatchId);
        Assert.False(empty.Found);
        var current = h.Ops.CurrentCoordinatedBatch(clients[0])!;
        Assert.Equal(state.BatchId, current.BatchId);
        Assert.Equal(state.Revision, current.Revision);
        Assert.Equal("registering", current.Phase);
        Assert.False(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "u0").OnlineEventConsumed);
    }

    [Fact]
    public async Task ExplicitResetCleanupCanReleaseLostTokenButCannotTouchSuccessor()
    {
        var (h, clients, _) = await Setup(2);
        var state = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "physical-reset", ["u0"],
            expectedBatchId: state.BatchId);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, clients[0], state, stage: "cleaned", token: "restarted")));
        var denied = await h.Dispatcher.DispatchAsync(clients[1], Command(GatewayProtocol.Names.ControlBatchResetCleaned,
            new { resetId = "physical-reset", batchId = state.BatchId }));
        Assert.NotNull(GatewayTestHarness.ErrorCode(denied));
        var cleaned = Snapshot(await h.Dispatcher.DispatchAsync(clients[0], Command(GatewayProtocol.Names.ControlBatchResetCleaned,
            new { resetId = "physical-reset", batchId = state.BatchId })));
        Assert.False(cleaned.CleanupComplete);
        cleaned = Snapshot(await Update(h, clients[1], state, "u1", stage: "cleaned"));
        Assert.True(cleaned.CleanupComplete);
        var next = Snapshot(await Begin(h, clients[0], "next", ["u0", "u1"]));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await h.Dispatcher.DispatchAsync(clients[0],
            Command(GatewayProtocol.Names.ControlBatchResetCleaned, new { resetId = "physical-reset", batchId = state.BatchId }))));
        Assert.Equal(next.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
        Assert.Equal("registering", h.Ops.CurrentCoordinatedBatch(clients[0])!.Phase);
    }

    [Fact]
    public async Task ReplacementExecutorNeedsNewExplicitResetBeforeItCanCleanOldBatch()
    {
        var (h, clients, room) = await Setup();
        var old = await Run(h, clients, Snapshot(await Begin(h, clients[0])));
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "before-replacement", ["u0"], expectedBatchId: old.BatchId);
        await h.Ops.HandleDisconnectAsync(clients[0], null);
        var replacement = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(replacement, GatewayTestHarness.HelloEnvelope());
        await h.Ops.JoinControlRoomAsync(replacement, room, "pw", "u0", "replacement", clientInstanceId: "replacement-instance");
        Assert.NotNull(GatewayTestHarness.ErrorCode(await h.Dispatcher.DispatchAsync(replacement,
            Command(GatewayProtocol.Names.ControlBatchResetCleaned, new { resetId = "before-replacement", batchId = old.BatchId }))));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, replacement, old, stage: "registered")));
        await h.Ops.ResetCoordinatedBatchAsync(replacement, "replacement-reset", ["u0"],
            expectedGeneration: old.Generation, expectedBatchId: old.BatchId);
        var cleaned = Snapshot(await h.Dispatcher.DispatchAsync(replacement,
            Command(GatewayProtocol.Names.ControlBatchResetCleaned, new { resetId = "replacement-reset", batchId = old.BatchId })));
        Assert.True(cleaned.CleanupComplete);
        await h.Ops.ReportControlStatusAsync(replacement, new ControlStatus
        {
            RoomCode = room, PlayerUid = "u0", ExpectedHoeingPlayers = 1,
            OnlineHoeingGroupNames = ["group0"], OnlineHoeingGroupTypes = ["group"],
        });
        var next = Snapshot(await Begin(h, replacement, "next"));
        Assert.NotEqual(old.BatchId, next.BatchId);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, clients[0], next, stage: "registered")));
        Assert.Equal("registering", h.Ops.CurrentCoordinatedBatch(replacement)!.Phase);
    }

    [Fact]
    public async Task LostResetReceiptCanBeReauthorizedAndOldMemberCannotBlockOrMutateNextBatch()
    {
        var (h, clients, _) = await Setup(2);
        var old = await Run(h, clients, Snapshot(await Begin(h, clients[0], targets: ["u0", "u1"])));
        await h.Ops.ResetCoordinatedBatchAsync(clients[0], "lost-reset", ["*"],
            expectedGeneration: old.Generation, expectedBatchId: old.BatchId);
        var receipts = (System.Collections.IDictionary)typeof(RoomOperations)
            .GetField("_processedResetResults", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(h.Ops)!;
        receipts.Clear(); // Simulate reset-receipt eviction while physical BGI reset is in flight.
        Assert.NotNull(GatewayTestHarness.ErrorCode(await h.Dispatcher.DispatchAsync(clients[1],
            Command(GatewayProtocol.Names.ControlBatchResetCleaned, new { resetId = "lost-reset", batchId = old.BatchId }))));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, clients[0], "next", ["u0", "u1"])));
        for (var i = 0; i < clients.Length; i++)
        {
            var client = clients[i];
            var repairId = "repair-" + client.ConnectionId;
            var repair = await h.Ops.ResetCoordinatedBatchAsync(client, repairId, ["u" + i],
                expectedGeneration: old.Generation, expectedBatchId: old.BatchId);
            Assert.Equal(old.BatchId, repair.BatchId);
            Snapshot(await h.Dispatcher.DispatchAsync(client, Command(GatewayProtocol.Names.ControlBatchResetCleaned,
                new { resetId = repairId, batchId = old.BatchId })));
        }
        Assert.True(h.Ops.CurrentCoordinatedBatch(clients[0])!.CleanupComplete);
        var next = Snapshot(await Begin(h, clients[0], "next", ["u0", "u1"]));
        Assert.NotEqual(old.BatchId, next.BatchId);
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Update(h, clients[1], old, "u1", stage: "cleaned")));
        Assert.Equal(next.BatchId, h.Ops.CurrentCoordinatedBatch(clients[0])!.BatchId);
        Assert.Equal("registering", h.Ops.CurrentCoordinatedBatch(clients[0])!.Phase);
    }

    [Fact]
    public async Task WebBeginRequiresSuccessfulPasswordJoinAndCannotCrossRoomsBySenderPrefix()
    {
        var (h, clients, room) = await Setup();
        var web = GatewayHandlerContext.V3("web-" + Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(web, GatewayTestHarness.HelloEnvelope());
        await h.Ops.JoinControlRoomAsync(web, room, "wrong-password", "web_user", "web");
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, web)));
        await h.Ops.SendRemoteCommandAsync(web, new RemoteCommand
        {
            RoomCode = room, Cmd = "start_group", SenderUid = "web_fake", Target = ["u0"],
            Params = new Dictionary<string, object> { ["groupName"] = "group0" },
        });
        Assert.Equal(0, Events(h, "control.remoteCommand"));
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));

        await h.Ops.JoinControlRoomAsync(web, room, "pw", "web_user", "name0");
        var accepted = Snapshot(await Begin(h, web));
        Assert.Equal("manual", accepted.Source);
        Assert.Equal(new[] { "u0" }, accepted.ParticipantUids);

        var otherRoom = "B" + Guid.NewGuid().ToString("N")[..8];
        var other = GatewayHandlerContext.V3("other-" + Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(other, GatewayTestHarness.HelloEnvelope());
        await h.Ops.JoinControlRoomAsync(other, otherRoom, "other-pw", "other-uid", "other");
        await h.Ops.ReportControlStatusAsync(other, new ControlStatus
            { RoomCode = otherRoom, OnlineHoeingGroupNames = ["other-group"], OnlineHoeingGroupTypes = ["group"] });
        await h.Ops.SendRemoteCommandAsync(web, new RemoteCommand
        {
            RoomCode = otherRoom, Cmd = "start_group", SenderUid = "web_user", Target = ["other-uid"],
            Params = new Dictionary<string, object> { ["key"] = "一键锄地" },
        });
        Assert.Null(h.Ops.CurrentCoordinatedBatch(other));
        Assert.NotNull(GatewayTestHarness.ErrorCode(await Begin(h, web, "wrong-room", ["other-uid"])));
        Assert.Equal(1, Events(h, GatewayProtocol.Events.ControlBatchStart));
    }

    [Fact]
    public async Task SeparateGameCoordinatorFreezesContractWithoutLocalControlBatch()
    {
        var h = new GatewayTestHarness();
        var host = GatewayHandlerContext.V3("host-" + Guid.NewGuid().ToString("N"));
        var created = await h.Ops.CreateRoomAsync(host, playerUid: "host", expectedPlayerCount: 1,
            hoeingBatchId: "external-control-batch", expectedParticipantUids: ["host"]);
        Assert.True(h.RoomManager.RecordWorldJoined(created.Code, host.ConnectionId));
        Assert.True((await h.Ops.GetHoeingStartupReadyAsync(host, "external-control-batch", ["host"])).Ready);
    }
}
