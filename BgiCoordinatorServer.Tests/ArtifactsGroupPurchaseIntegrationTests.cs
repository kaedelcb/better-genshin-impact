using System.Reflection;
using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Moq;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class ArtifactsGroupPurchaseIntegrationTests
{
    private const string Password = "fixture-purchase";
    private static readonly string[] Uids = ["10001", "10002", "10003", "10004", "10005", "10006", "10007"];

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Task StopPurchase(GatewayTestHarness h, GatewayHandlerContext sender, string code, params string[] targets) =>
        h.Ops.SendRemoteCommandAsync(sender, new RemoteCommand
        {
            RoomCode = code, Cmd = "stop", Sender = Uids[0], SenderUid = Uids[0],
            CommandId = Guid.NewGuid().ToString("N"), Target = targets.ToList(), Params = new() { ["stopScope"] = "all" }
        });

    private static RemoteCommand[] RemoteDeliveries(GatewayTestHarness h, string commandId) => h.GatewayClientProxy.Invocations
        .Select(call => (call.Arguments[1] as object?[])?.FirstOrDefault()).OfType<GatewayEnvelope>()
        .Where(e => e.Name == "control.remoteCommand" && e.Payload?["command"]?["commandId"]?.GetValue<string>() == commandId)
        .Select(e => e.Payload!["command"]!.Deserialize<RemoteCommand>(GatewayJson.Options)!).ToArray();

    private static async Task<(GatewayTestHarness Harness, string Code, Dictionary<string, GatewayHandlerContext> Clients)> Room(
        Dictionary<string, string>? gameNicknames = null, ControlRoomAuth? auth = null, string? roomType = null,
        TimeProvider? controlTimeProvider = null, string[]? members = null)
    {
        members ??= Uids;
        var h = new GatewayTestHarness(controlTimeProvider: controlTimeProvider, controlRoomAuth: auth);
        var clients = new Dictionary<string, GatewayHandlerContext>();
        foreach (var uid in members)
        {
            var ctx = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
            await h.Dispatcher.DispatchAsync(ctx, GatewayTestHarness.HelloEnvelope());
            clients[uid] = ctx;
        }
        var created = await Command<ControlRoomCreateResult>(h, clients[Uids[0]], "control.createRoom",
            new { playerUid = Uids[0], password = Password, allowedUids = members, gameNicknames, roomType });
        Assert.True(created.Success);
        Assert.Equal(roomType ?? ControlRoomType.Auto, created.RoomType);
        if (gameNicknames != null) Assert.True(created.NicknamesSaved);
        var code = created.RoomCode;
        foreach (var uid in members) await JoinExecutor(h, code, clients[uid], uid, members: members);
        return (h, code, clients);
    }

    private static async Task JoinExecutor(GatewayTestHarness h, string code, GatewayHandlerContext ctx, string uid,
        bool requireReady = true, string? clientInstanceId = null, string[]? members = null)
    {
        var joined = await Command<ControlRoomPlayersResult>(h, ctx, "control.joinRoom", new
        {
            roomCode = code, playerUid = uid, playerName = uid, password = Password,
            allowedUids = members ?? Uids, requireReady, clientInstanceId = clientInstanceId ?? ctx.ConnectionId
        });
        Assert.True(joined.Success);
        if (!requireReady) return;
        var ready = await Command<ControlRoomPlayersResult>(h, ctx, "control.readyRoom",
            new { status = new ControlStatus { RoomCode = code, PlayerUid = uid, BgiStatus = "running" } });
        Assert.True(ready.Success);
    }

    private static async Task<T> Command<T>(GatewayTestHarness h, GatewayHandlerContext ctx, string name, object payload) where T : class
    {
        var envelope = await h.Dispatcher.DispatchAsync(ctx, new GatewayEnvelope
        {
            Name = name, Type = GatewayProtocol.MessageTypes.Command, RequestId = Guid.NewGuid().ToString("N"),
            Payload = GatewayEnvelope.ToPayload(payload)
        });
        Assert.Null(GatewayTestHarness.ErrorCode(envelope));
        return Assert.IsType<T>(envelope.Payload!.Deserialize<T>(GatewayJson.Options));
    }

    private static Task<PurchaseSyncReply> Sync(GatewayTestHarness h, GatewayHandlerContext ctx, PurchaseSyncRequest request) =>
        Command<PurchaseSyncReply>(h, ctx, "control.artifactsPurchase.sync", new { request });

    private static Task<PurchaseManualReply> Manual(GatewayTestHarness h, GatewayHandlerContext ctx, PurchaseManualRequest request) =>
        Command<PurchaseManualReply>(h, ctx, "control.artifactsPurchase.manual", new { request });

    private static async Task<GatewayHandlerContext> JoinMonitor(GatewayTestHarness h, string code)
    {
        var monitor = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(monitor, GatewayTestHarness.HelloEnvelope());
        var joined = await Command<ControlRoomPlayersResult>(h, monitor, "control.joinRoom", new
        {
            roomCode = code, playerUid = Uids[0], playerName = Uids[0], password = Password,
            allowedUids = Uids, requireReady = true, isRemote = true, clientInstanceId = monitor.ConnectionId
        });
        Assert.True(joined.Success);
        var ready = await Command<ControlRoomPlayersResult>(h, monitor, "control.readyRoom",
            new { status = new ControlStatus { RoomCode = code, PlayerUid = Uids[0] } });
        Assert.True(ready.Success);
        return monitor;
    }

    [Theory]
    [InlineData(1, 3, false)]
    [InlineData(1, 3, true)]
    [InlineData(2, 6, false)]
    [InlineData(2, 6, true)]
    [InlineData(3, 4, false)]
    [InlineData(4, 3, true)]
    [InlineData(5, 15, false)]
    [InlineData(6, 3, true)]
    public async Task SavedRolesDriveAutomaticAndManualQuartets(int mainCount, int holderCount, bool manual)
    {
        var all = Enumerable.Range(10001, mainCount + holderCount).Select(i => i.ToString()).ToArray();
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase, members: all);
        var mains = all[..mainCount];
        var holders = all[mainCount..];
        var settings = new PurchaseRoomSettings([.. holders], MainOnlineWaitSeconds: 42, ShortRouteMode: true);
        var save = await Command<ControlRoomManagementResult>(h, clients[all[0]], GatewayProtocol.Names.ControlRoomMemberPurchase,
            new { roomCode = code, playerUid = all[0], password = Password, settings });
        Assert.True(save.Success);
        var read = await Sync(h, clients[all[^1]], new(code, false, false, 0));
        Assert.Equal(holders, read.Settings!.HolderUids);
        Assert.Equal(42, read.Settings.MainOnlineWaitSeconds);
        Assert.True(read.Settings.ShortRouteMode);
        Assert.Equal(mains, read.View!.Members.Where(m => m.Role == "main").Select(m => m.Uid));
        foreach (var holder in holders)
            await Sync(h, clients[holder], new(code, true, true, 1, AutomaticHolderOnline: true));

        // 手工优先选名单末尾的主号，自动按登记顺序；不要求其余主号先上线。
        var groups = Math.Min(mainCount, holderCount / 3);
        var targets = manual ? mains[^groups..] : mains[..groups];
        if (manual) Assert.True((await Manual(h, clients[all[0]], new(code, targets))).Accepted);
        foreach (var (uid, index) in targets.Select((uid, index) => (uid, index)))
        {
            string[] ack = [];
            if (manual)
            {
                var pending = await Sync(h, clients[uid], new(code, true, false, 0));
                ack = [Assert.Single(pending.Instructions, i => i.Kind == "ManualOnline").Id];
            }
            var result = await Sync(h, clients[uid], new(code, true, true, 1, "A", Acknowledged: ack));
            var start = Assert.Single(result.Instructions, i => i.Kind == "StartRound");
            Assert.Equal(uid, start.Context!.HostUid);
            Assert.Equal(new[] { uid }.Concat(holders.Skip(3 * index).Take(3)), start.Context.MemberNames.Keys);
            Assert.Equal(index + 1, result.View!.ActiveRounds!.Count);
            Assert.Equal((manual ? targets : mains).Skip(index + 1), result.View.PendingQueue);
        }
    }

    [Fact]
    public async Task PurchaseQueueFollowsManualPriorityRatherThanMemberOrderOnBothClients()
    {
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase);
        var monitor = await JoinMonitor(h, code);
        var holders = Uids[4..];
        await Sync(h, monitor, new(code, false, false, 0, Settings: new([.. holders])));
        foreach (var uid in holders) await Sync(h, clients[uid], new(code, true, true, 1));
        var first = await Sync(h, clients[Uids[0]], new(code, true, true, 1, "A"));
        Assert.Equal(Uids[1..4], first.View!.PendingQueue);

        Assert.True((await Manual(h, monitor, new(code, [Uids[3]]))).Accepted);
        var expected = new[] { Uids[3], Uids[1], Uids[2] };
        var observed = await Sync(h, monitor, new(code, false, false, 0));
        Assert.Equal(expected, observed.View!.PendingQueue);
        Assert.Equal(Uids[..4], observed.View.Members.Where(m => m.Role == "main").Select(m => m.Uid));
        var executor = await Sync(h, clients[Uids[0]], new(code, true, true, 1, "A"));
        Assert.Equal(expected, executor.View!.PendingQueue);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task ReleasedSeatCanJoinAnotherLiveGroupAndIgnoresLateFirstRoundReports(int mainCount)
    {
        var all = Enumerable.Range(10001, mainCount + 5).Select(i => i.ToString()).ToArray();
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase, members: all);
        var settings = new PurchaseRoomSettings(all.Skip(mainCount).ToList());
        Task<PurchaseSyncReply> Poll(int i, params PurchaseEvent[] events) =>
            Sync(h, clients[all[i]], new(code, true, true, 1, "A", Events: events));
        await Sync(h, clients[all[0]], new(code, true, false, 0, Settings: settings));
        for (var i = mainCount; i < all.Length; i++) await Poll(i);
        var a = Assert.Single((await Poll(0)).Instructions, i => i.Kind == "StartRound");
        await Poll(1);
        await Poll(0, new PurchaseEvent(a.RoundId, "report", new(PurchasePhase.HostReady), StartInstructionId: a.Id));
        var first = Assert.Single((await Poll(mainCount)).Instructions, i => i.Kind == "StartRound");
        for (var i = mainCount; i < mainCount + 3; i++)
        {
            var start = Assert.Single((await Poll(i)).Instructions, item => item.Kind == "StartRound");
            await Poll(i, new PurchaseEvent(a.RoundId, "report", new(PurchasePhase.Positioned, i - mainCount + 2), StartInstructionId: start.Id));
        }
        await Poll(0, new PurchaseEvent(a.RoundId, "report", new(PurchasePhase.ReleaseRequested, 2, all[mainCount]), StartInstructionId: a.Id));
        var released = new PurchaseEvent(a.RoundId, "report", new(PurchasePhase.Released), StartInstructionId: first.Id);
        var done = new PurchaseEvent(a.RoundId, "groupCompleted", StartInstructionId: first.Id);
        Assert.Single((await Poll(mainCount, released)).View!.ActiveRounds!);
        var next = await Poll(mainCount, done);
        var replacement = Assert.Single(next.Instructions, i => i.Kind == "StartRound");
        Assert.Equal(all[1], replacement.Context!.HostUid);
        Assert.Equal(2, next.View!.ActiveRounds!.Count);
        var replay = await Poll(mainCount, released, done);
        Assert.Equal(replacement.RoundId, replay.View!.RoundFor(all[mainCount]));
        Assert.Single(replay.Rounds.Single(r => r.RoundId == a.RoundId).Snapshot.Members, m => m.Released && m.HandoffComplete);
        Assert.All(replay.Rounds.Single(r => r.RoundId == replacement.RoundId).Snapshot.Members, m => Assert.False(m.Released));
    }

    [Fact]
    public async Task ParallelDispatchFreezesSeparateQuartetsAndOnlyStopsTheAssignedGroup()
    {
        string[] all = [.. Uids, "10008", "10009", "10010"];
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase, members: all);
        var settings = new PurchaseRoomSettings(all.Skip(4).ToList());
        Task<ControlRoomManagementResult> Save(PurchaseRoomSettings value) => Command<ControlRoomManagementResult>(h,
            clients[all[0]], GatewayProtocol.Names.ControlRoomMemberPurchase,
            new { roomCode = code, playerUid = all[0], password = Password, settings = value });
        Assert.True((await Save(settings)).Success);
        Assert.False((await Save(new([.. settings.HolderUids, all[4]]))).Success);
        Assert.False((await Save(new(settings.HolderUids.Take(2).ToList()))).Success);
        Assert.False((await Save(new([.. all]))).Success);
        Assert.False((await Save(new([.. settings.HolderUids, "99999"]))).Success);
        var saved = await Sync(h, clients[all[0]], new(code, true, false, 0));
        Assert.Equal(settings.HolderUids, saved.Settings!.HolderUids);
        Task<PurchaseSyncReply> Poll(int i, params PurchaseEvent[] events) =>
            Sync(h, clients[all[i]], new(code, true, true, 1, "A", Events: events));
        for (int i = 4; i < all.Length; i++) await Poll(i);
        var a = Assert.Single((await Poll(0)).Instructions, i => i.Kind == "StartRound");
        var b = Assert.Single((await Poll(1)).Instructions, i => i.Kind == "StartRound");
        Assert.NotEqual(a.RoundId, b.RoundId);
        Assert.Equal(new[] { all[0], all[4], all[5], all[6] }, a.Context!.MemberNames.Keys);
        Assert.Equal(new[] { all[1], all[7], all[8], all[9] }, b.Context!.MemberNames.Keys);
        var holder = Assert.Single((await Poll(7)).Instructions, i => i.Kind == "StartRound");
        var pause = new RemoteCommand { RoomCode = code, Cmd = "hotkey_execute", SenderUid = all[0], CommandId = "pause-both",
            Target = [all[0], all[7]], Params = new() { ["hotkeyConfigName"] = "SuspendHotkey" } };
        await h.Ops.SendRemoteCommandAsync(clients[all[0]], pause);
        var delivered = RemoteDeliveries(h, pause.CommandId);
        Assert.Equal(2, delivered.Length);
        Assert.Equal(new[] { a.Id, holder.Id }.Order(), delivered.Select(c => c.Params!["purchasePauseInstruction"].ToString()).Order());
        pause.CommandId = "stale-pause";
        pause.Target = [all[7]];
        pause.Params["purchasePauseInstruction"] = a.Id;
        await h.Ops.SendRemoteCommandAsync(clients[all[0]], pause);
        Assert.Empty(RemoteDeliveries(h, pause.CommandId));
        var wrong = await Poll(7, new PurchaseEvent(a.RoundId, "report", new(PurchasePhase.Positioning, 2), StartInstructionId: holder.Id));
        Assert.Equal(2, wrong.View!.ActiveRounds!.Count);
        Assert.Equal(b.RoundId, wrong.View.RoundFor(all[7]));
        Assert.All(wrong.Rounds.SelectMany(r => r.Snapshot.Members), m => Assert.False(m.Released || m.ReleaseRequested));
        await StopPurchase(h, clients[all[0]], code, all[7]);
        var stopped = await Sync(h, clients[all[7]], new(code, true, false, 1));
        var stop = Assert.Single(stopped.Instructions, i => i.Kind == "StopPurchase");
        Assert.Equal(b.RoundId, stop.RoundId);
        Assert.Equal(holder.Id, stop.SupersededStartInstructionId);
        Assert.All(stopped.Rounds.Single(r => r.RoundId == a.RoundId).Snapshot.Members,
            m => Assert.False(m.ReleaseRequested || m.Released));
    }

    [Theory]
    [InlineData(ControlRoomType.Auto, false, true)]
    [InlineData(ControlRoomType.Hoeing, false, false)]
    [InlineData(ControlRoomType.Purchase, true, true)]
    public async Task CreatedRoomTypeControlsBothMonitorAndExecutor(string type, bool initiallyPurchase, bool afterBinding)
    {
        var (h, code, clients) = await Room(roomType: type);
        var monitor = await JoinMonitor(h, code);
        var initial = await Sync(h, monitor, new(code, false, false, 0));
        Assert.Equal(type, initial.RoomType);
        Assert.Equal(initiallyPurchase, initial.IsPurchaseRoom);
        var knownOrdinary = await Sync(h, clients[Uids[0]], new(code, false, false, 0, BindingKnown: true));
        Assert.Equal(initiallyPurchase, knownOrdinary.IsPurchaseRoom);
        var bound = await Sync(h, clients[Uids[0]], new(code, true, false, 0));
        Assert.Equal(type, bound.RoomType);
        Assert.Equal(afterBinding, bound.IsPurchaseRoom);
        var observed = await Sync(h, monitor, new(code, false, false, 0));
        Assert.Equal(type, observed.RoomType);
        Assert.Equal(afterBinding, observed.IsPurchaseRoom);
        if (type == ControlRoomType.Hoeing) Assert.True(observed.RoomPurposeConfirmed);
    }

    [Fact]
    public async Task EditingTypeOverridesRecognitionAndReturningToAutoPreservesSharedSettings()
    {
        var (h, code, clients) = await Room();
        var member = clients[Uids[0]];
        var monitor = await JoinMonitor(h, code);
        var settings = new PurchaseRoomSettings(Uids.Skip(4).ToList(), 90, 3000, 2400, 900);
        await Sync(h, member, new(code, true, false, 0, Settings: settings));
        Task<ControlRoomManagementResult> Change(string roomType, string password = Password) =>
            Command<ControlRoomManagementResult>(h, member, "control.roomMemberType",
                new { playerUid = Uids[0], roomCode = code, password, roomType });
        Assert.False((await Change(ControlRoomType.Hoeing, "incorrect")).Success);
        Assert.True((await Change(ControlRoomType.Hoeing)).Success);
        Assert.False((await Sync(h, member, new(code, true, false, 0))).IsPurchaseRoom);
        Assert.False((await Sync(h, monitor, new(code, false, false, 0))).IsPurchaseRoom);
        Assert.Equal(ControlRoomType.Hoeing, Assert.Single(h.Ops.SearchRegisteredControlRooms(code, 1, 10, null, null, null, purpose: "hoeing").Rooms).RoomType);
        Assert.True(h.Ops.ChangeRegisteredRoomType(code, ControlRoomType.Purchase).Success);
        Assert.Equal(ControlRoomType.Purchase, Assert.Single(h.Ops.SearchRegisteredControlRooms(code, 1, 10, null, null, null, purpose: "purchase").Rooms).RoomType);
        var forced = await Sync(h, member, new(code, false, false, 0, BindingKnown: true));
        Assert.True(forced.IsPurchaseRoom);
        Assert.Equal(settings.HolderUids, forced.Settings!.HolderUids);
        Assert.Equal(900, forced.Settings.GatheringRecoveryWaitSeconds);
        Assert.True((await Change(ControlRoomType.Auto)).Success);
        Assert.False((await Sync(h, monitor, new(code, false, false, 0))).IsPurchaseRoom);
        var automatic = await Sync(h, member, new(code, true, false, 0));
        Assert.True(automatic.IsPurchaseRoom);
        Assert.Equal(ControlRoomType.Auto, automatic.RoomType);
        Assert.Equal(90, automatic.Settings!.MainOnlineWaitSeconds);
        await Sync(h, member, new(code, true, true, 1));
        Assert.False((await Change(ControlRoomType.Hoeing)).Success);
    }

    [Fact]
    public async Task CheckedRoomTypeWriteRejectsMissingMalformedAndStaleOriginalType()
    {
        var auth = new ControlRoomAuth();
        var (h, code, clients) = await Room(auth: auth);
        Task<ControlRoomManagementResult> Change(string uid, string roomType, string expectedRoomType) =>
            Command<ControlRoomManagementResult>(h, clients[uid], "control.roomMemberTypeChecked",
                new { playerUid = uid, roomCode = code, password = Password, roomType, expectedRoomType });
        var draft = new { playerUid = Uids[0], roomCode = code, password = Password, roomType = ControlRoomType.Hoeing };
        foreach (var incomplete in new object[] { draft, new { draft.playerUid, draft.roomCode, draft.password, draft.roomType, expectedRoomType = 42 } })
            Assert.False((await Command<ControlRoomManagementResult>(h, clients[Uids[0]], "control.roomMemberTypeChecked", incomplete)).Success);
        Assert.False((await Change(Uids[0], ControlRoomType.Hoeing, "invalid")).Success);
        Assert.Equal(ControlRoomType.Auto, auth.GetPurchaseRoom(code).RoomType);

        var writes = await Task.WhenAll(
            Task.Run(() => Change(Uids[0], ControlRoomType.Hoeing, ControlRoomType.Auto)),
            Task.Run(() => Change(Uids[1], ControlRoomType.Pot, ControlRoomType.Auto)));
        Assert.Single(writes, reply => reply.Success);
        var persistedType = writes[0].Success ? ControlRoomType.Hoeing : ControlRoomType.Pot;
        Assert.Equal(persistedType, auth.GetPurchaseRoom(code).RoomType);
        Assert.False((await Change(Uids[0], persistedType, ControlRoomType.Auto)).Success);
        Assert.Equal(persistedType, auth.GetPurchaseRoom(code).RoomType);

        Assert.True((await Command<ControlRoomManagementResult>(h, clients[Uids[0]], "control.roomMemberType",
            draft with { roomType = ControlRoomType.Auto })).Success);
        Assert.Equal(ControlRoomType.Auto, auth.GetPurchaseRoom(code).RoomType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedShortRoutesFollowTheRoomAtDispatchAndOnlyChangeHostCollection(bool enabled)
    {
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase);
        var monitor = await JoinMonitor(h, code);
        var holders = Uids.Skip(4).ToList();
        var settings = new PurchaseRoomSettings(holders, ShortRouteMode: enabled);
        var saved = await Sync(h, monitor, new(code, false, false, 0, Settings: settings));
        Assert.Equal(enabled, saved.Settings!.ShortRouteMode);
        foreach (var uid in holders) await Sync(h, clients[uid], new(code, true, true, 1));
        var main = await Sync(h, clients[Uids[0]], new(code, true, true, 1, BulkRoute: "A"));
        var start = Assert.Single(main.Instructions, i => i.Kind == "StartRound");
        Assert.Equal(enabled, start.Context!.ShortRouteMode);
        var changed = await Sync(h, clients[Uids[1]], new(code, true, false, 0, Settings: settings with { ShortRouteMode = !enabled }));
        Assert.Equal(!enabled, changed.Settings!.ShortRouteMode);
        var repeated = await Sync(h, clients[Uids[0]], new(code, true, true, 1, BulkRoute: "A"));
        Assert.Equal(enabled, Assert.Single(repeated.Instructions, i => i.Id == start.Id).Context!.ShortRouteMode);
        var holder = await Sync(h, clients[holders[0]], new(code, true, true, 1));
        Assert.False(Assert.Single(holder.Instructions, i => i.Kind == "StartRound").Context!.ShortRouteMode);
    }

    [Fact]
    public async Task AuthenticatedMonitorReadsAndSavesSharedPurchaseSettingsWithoutBecomingAnExecutor()
    {
        var (h, code, clients) = await Room();
        var monitor = await JoinMonitor(h, code);
        Task<PurchaseSyncReply> Sync(GatewayHandlerContext ctx, PurchaseSyncRequest request) =>
            Command<PurchaseSyncReply>(h, ctx, "control.artifactsPurchase.sync", new { request });
        var unknown = await Sync(monitor, new(code, false, false, 0));
        Assert.False(unknown.IsPurchaseRoom);
        Assert.False(unknown.RoomPurposeConfirmed);
        var settings = new PurchaseRoomSettings(Uids.Skip(4).ToList());
        // 原成员状态目录已经有实际原生任务，但团购专用同步尚未到达。
        var status = new ControlStatus { RoomCode = code, PlayerUid = Uids[0], BgiStatus = "running",
            OnlineHoeingGroupNames = ["联机测试"], OnlineHoeingGroupTypes = ["group"],
            ConfigGroupTasksWithStatus = new() { ["联机测试"] = [new { name = "狗粮团购", type = "SoloTask" }] } };
        var report = await h.Dispatcher.DispatchAsync(clients[Uids[0]], new GatewayEnvelope
        {
            Name = "control.reportStatus", Type = GatewayProtocol.MessageTypes.Command, RequestId = Guid.NewGuid().ToString("N"),
            Payload = GatewayEnvelope.ToPayload(new { status })
        });
        Assert.Null(GatewayTestHarness.ErrorCode(report));
        var observed = await Sync(monitor, new(code, false, false, 0));
        Assert.True(observed.IsPurchaseRoom);
        Assert.True(observed.RoomPurposeConfirmed);
        Assert.Equal(3600, observed.Settings!.HolderPreparationWaitSeconds);
        Assert.Empty(observed.Instructions);
        var edited = settings with { MainOnlineWaitSeconds = 90, FinalOnlineWaitSeconds = 3000,
            HolderPreparationWaitSeconds = 2400, GatheringRecoveryWaitSeconds = 900 };
        var saved = await Sync(monitor, new(code, false, false, 0, Settings: edited));
        Assert.True(saved.IsPurchaseRoom);
        Assert.Equal(900, saved.Settings!.GatheringRecoveryWaitSeconds);
        Assert.Empty(saved.Instructions);
        Assert.Empty(saved.Rounds);
        var executor = await Sync(clients[Uids[0]], new(code, true, false, 0));
        Assert.Equal(90, executor.Settings!.MainOnlineWaitSeconds);
        Assert.Equal(3000, executor.Settings.FinalOnlineWaitSeconds);
        Assert.Equal(2400, executor.Settings.HolderPreparationWaitSeconds);
        Assert.Equal(900, executor.Settings.GatheringRecoveryWaitSeconds);
        Assert.Equal(settings.HolderUids, executor.Settings.HolderUids);
        Assert.True(string.IsNullOrEmpty(executor.View?.BatchId));
        Assert.Equal(7, h.RoomManager.GetControlRoomPlayers("CTRL_" + code).Count);
        foreach (var client in clients.Values)
            h.RoomManager.RemoveFromControlRoom("CTRL_" + code, client.ConnectionId);
        var alone = await Sync(await JoinMonitor(h, code), new(code, false, false, 0));
        Assert.True(alone.IsPurchaseRoom);
        Assert.True(alone.RoomPurposeConfirmed);
        Assert.Equal(edited.HolderUids, alone.Settings!.HolderUids);
        Assert.Equal(900, alone.Settings.GatheringRecoveryWaitSeconds);
    }

    [Fact]
    public async Task BindingSwitchRetainsSharedSettingsAndNeverRestoresOldCurrentBatch()
    {
        var (h, code, clients) = await Room();
        var monitor = await JoinMonitor(h, code);
        var initial = new PurchaseRoomSettings(Uids.Skip(4).ToList(), 90, 3000, 2400, 900);
        await Sync(h, clients[Uids[0]], new(code, true, false, 0, Settings: initial));
        var edited = initial with { HolderUids = [Uids[3], Uids[5], Uids[6]] };
        var before = await Sync(h, monitor, new(code, false, false, 0, Settings: edited));
        Assert.Equal(edited.HolderUids, before.View!.Members.Where(m => m.Role == "holder").Select(m => m.Uid));
        var executor = await Sync(h, clients[Uids[0]], new(code, true, false, 0));
        Assert.Equal(before.View.Members.ToArray(), executor.View!.Members.ToArray());
        PurchaseSyncReply? settled = null;
        foreach (var uid in Uids.Except(edited.HolderUids))
            settled = await Sync(h, clients[uid], new(code, true, true, 1, BulkRoute: "B"));
        Assert.True(settled!.View!.Ended);
        // 模拟成员刚改绑时目录状态还留着前次团购；监控不能用旧状态恢复用途。
        await Command<Dictionary<string, object>>(h, clients[Uids[0]], "control.reportStatus", new
        {
            status = new ControlStatus { RoomCode = code, PlayerUid = Uids[0], BgiStatus = "running",
                OnlineHoeingGroupNames = ["团购旧目录"], OnlineHoeingGroupTypes = ["group"],
                ConfigGroupTasksWithStatus = new() { ["团购旧目录"] = [new { name = "狗粮团购", type = "SoloTask" }] } }
        });
        Assert.False((await Sync(h, clients[Uids[0]], new(code, false, false, 1, BindingKnown: true))).IsPurchaseRoom);
        var ordinary = await Sync(h, monitor, new(code, false, false, 0));
        Assert.False(ordinary.IsPurchaseRoom);
        Assert.True(ordinary.RoomPurposeConfirmed);
        var rebound = await Sync(h, clients[Uids[0]], new(code, true, false, 0));
        var observed = await Sync(h, monitor, new(code, false, false, 0));
        Assert.True(rebound.IsPurchaseRoom);
        Assert.Equal(edited.HolderUids, rebound.Settings!.HolderUids);
        Assert.Equal(90, rebound.Settings.MainOnlineWaitSeconds);
        Assert.Equal(3000, rebound.Settings.FinalOnlineWaitSeconds);
        Assert.Equal(2400, rebound.Settings.HolderPreparationWaitSeconds);
        Assert.Equal(900, rebound.Settings.GatheringRecoveryWaitSeconds);
        Assert.True(string.IsNullOrEmpty(rebound.View?.BatchId));
        Assert.False(rebound.View!.Ended);
        Assert.Equal(observed.View!.Members.ToArray(), rebound.View.Members.ToArray());
        Assert.Empty(rebound.Instructions);
        Assert.Empty(rebound.Rounds);
    }

    [Fact]
    public void LegacyRegistrationRetainsRolesAndWaitsAcrossPurposeSwitchAndReload()
    {
        var root = Path.Combine(Path.GetTempPath(), "purchase-registration-" + Guid.NewGuid().ToString("N"));
        try
        {
            var auth = new ControlRoomAuth(root);
            var code = auth.Create(Password, Uids[0], Uids).RoomCode;
            var settings = new PurchaseRoomSettings(Uids.Skip(4).ToList(), 9, 10, 30, 40);
            auth.UpdatePurchaseRoom(code, true, settings);
            // 旧登记只保存 purchaseSettings，缺少新的用途字段。
            var file = Path.Combine(root, "registry.json");
            var registry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            registry[code]!.AsObject().Remove("purchaseEnabled");
            File.WriteAllText(file, registry.ToJsonString());
            var legacy = new ControlRoomAuth(root);
            Assert.Equal(settings.HolderUids, legacy.GetPurchaseRoom(code).Settings!.HolderUids);
            Assert.Null(legacy.UpdatePurchaseRoom(code, false, null));
            var ordinary = new ControlRoomAuth(root);
            Assert.True(ordinary.GetPurchaseRoom(code).ExplicitlyDisabled);
            Assert.Null(ordinary.GetPurchaseRoom(code).Settings);
            var restored = ordinary.UpdatePurchaseRoom(code, true, null)!;
            Assert.Equal(settings.HolderUids, restored.HolderUids);
            Assert.Equal(9, restored.MainOnlineWaitSeconds);
            Assert.Equal(10, restored.FinalOnlineWaitSeconds);
            Assert.Equal(30, restored.HolderPreparationWaitSeconds);
            Assert.Equal(40, restored.GatheringRecoveryWaitSeconds);
            var manual = new ControlRoomAuth(root);
            Assert.NotNull(manual.GetPurchaseRoom(code).Settings);
            Assert.True(manual.SetRoomType(code, ControlRoomType.Hoeing, () => false).Success);
            manual = new ControlRoomAuth(root);
            Assert.Equal(ControlRoomType.Hoeing, manual.GetPurchaseRoom(code).RoomType);
            Assert.Null(manual.UpdatePurchaseRoom(code, true, null));
            Assert.True(manual.SetRoomType(code, ControlRoomType.Purchase, () => false).Success);
            manual = new ControlRoomAuth(root);
            Assert.Equal(ControlRoomType.Purchase, manual.GetPurchaseRoom(code).RoomType);
            Assert.Equal(settings.HolderUids, manual.GetPurchaseRoom(code).Settings!.HolderUids);
            Assert.True(manual.SetRoomType(code, ControlRoomType.Auto, () => false).Success);
            manual = new ControlRoomAuth(root);
            Assert.Null(manual.GetPurchaseRoom(code).Settings);
            Assert.Equal(40, manual.UpdatePurchaseRoom(code, true, null)!.GatheringRecoveryWaitSeconds);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HolderStopIsLocalAndCancelledHostCanQueueRetryBeforeOldReleaseCompletes(bool directOnline)
    {
        var (h, code, clients) = await Room();
        var monitor = await JoinMonitor(h, code);
        var main = Uids[0];
        var holders = Uids.Skip(4).ToList();
        await Sync(h, clients[holders[0]], new(code, true, true, 1, Settings: new(holders)));
        foreach (var holder in holders.Skip(1)) await Sync(h, clients[holder], new(code, true, true, 1));
        var started = await Sync(h, clients[main], new(code, true, true, 1, BulkRoute: "A"));
        var start = Assert.Single(started.Instructions.Where(i => i.Kind == "StartRound"));
        Assert.True((await Manual(h, monitor, new(code, [main]))).Accepted);
        var priority = await Sync(h, clients[main], new(code, true, true, 1, Acknowledged: [start.Id]));
        Assert.Equal(start.RoundId, Assert.Single(priority.Instructions.Where(i => i.Kind == "PrioritizeRound")).RoundId);
        Assert.DoesNotContain(priority.Instructions, i => i.Kind == "StartRound");

        string[]? resetAck = null;
        if (directOnline)
        {
            var reset = await Command<CoordinatedBatchResetResult>(h, clients[main], GatewayProtocol.Names.ControlBatchReset,
                new { resetId = "reset-holder", targetUids = new[] { holders[0] } });
            Assert.False(reset.Found); // 没有普通联机批次，仍应撤回指定团购小号。
            var pending = Assert.Single((await Sync(h, clients[holders[0]], new(code, true, false, 1))).Instructions,
                i => i.Kind == "ResetLocal");
            Assert.Equal(reset.ResetId, pending.Id);
            resetAck = [pending.Id];
        }
        else await Sync(h, clients[holders[0]], new(code, true, false, 1));
        var waiting = await Sync(h, clients[holders[1]], new(code, true, true, 1));
        var waitingSnapshot = Assert.Single(waiting.Rounds).Snapshot;
        Assert.False(waitingSnapshot.HostReady);
        Assert.False(waitingSnapshot.CollectionTimedOut);
        Assert.True(waitingSnapshot.Members.Single(m => m.Uid == holders[0]).ReleaseRequested);
        Assert.False(waitingSnapshot.Members.Single(m => m.Uid == holders[0]).HandoffComplete);
        Assert.False(waitingSnapshot.Members.Single(m => m.Uid == holders[1]).ReleaseRequested);

        var cancelled = await Sync(h, clients[main], new(code, true, false, 1,
            Events: [new(start.RoundId, "groupCancelled")], Acknowledged: [start.Id]));
        Assert.Equal("Cancelled", cancelled.View!.Members.Single(m => m.Uid == main).State);
        if (directOnline)
        {
            var confirmed = await Command<ControlRoomResult>(h, clients[main], "control.reportOnlineEvent",
                new { roomCode = code, generation = 2, isOnlineReady = true });
            Assert.True(confirmed.Success);
            await Sync(h, clients[main], new(code, true, false, 1)); // 旧撤回先到，新上线登记仍应有效。
            var waitingForRelease = await Sync(h, clients[main], new(code, true, true, 2, BulkRoute: "A"));
            Assert.Equal(start.RoundId, waitingForRelease.View!.CurrentRoundId);
        }
        else
        {
            var manual = await Manual(h, monitor, new(code, [main]));
            Assert.True(manual.Accepted);
            Assert.Contains("等待原轮占位释放", manual.Reason);
        }
        var oldPoll = await Sync(h, clients[main], new(code, true, false, 1));
        Assert.DoesNotContain(oldPoll.Instructions, i => i.Kind == "ManualOnline");
        foreach (var holder in holders)
            await Sync(h, clients[holder], new(code, true, holder != holders[0], 1,
                Events: [new(start.RoundId, "groupCancelled")],
                Acknowledged: holder == holders[0] ? resetAck : null));
        var ready = await Sync(h, clients[main], new(code, true, false, 1));
        var manualAcks = directOnline ? Array.Empty<string>()
            : new[] { Assert.Single(ready.Instructions.Where(i => i.Kind == "ManualOnline")).Id };
        if (directOnline)
            Assert.True((await Command<ControlRoomResult>(h, clients[holders[0]], "control.reportOnlineEvent",
                new { roomCode = code, generation = 2, isOnlineReady = true })).Success);
        await Sync(h, clients[holders[0]], new(code, true, true, 2));
        var retry = await Sync(h, clients[main], new(code, true, true, 2, Acknowledged: manualAcks));
        var next = Assert.Single(retry.Instructions.Where(i => i.Kind == "StartRound"));
        Assert.NotEqual(start.RoundId, next.RoundId);
        Assert.Equal(main, next.Context!.HostUid);
    }

    [Fact]
    public async Task ReplayedExitReportDoesNotReleaseOrRedispatchTheNewHolderAttempt()
    {
        var (h, code, clients) = await Room();
        var main = Uids[0];
        var holders = Uids.Skip(4).ToList();
        var holder = holders[0];
        await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(holders)));
        foreach (var other in holders.Skip(1)) await Sync(h, clients[other], new(code, true, true, 1));
        var opened = await Sync(h, clients[main], new(code, true, true, 1, BulkRoute: "A"));
        var round = Assert.Single(opened.Instructions.Where(i => i.Kind == "StartRound")).RoundId;
        await Sync(h, clients[main], new(code, true, true, 1, Events: [new(round, "report", new(PurchasePhase.HostReady))]));
        var original = Assert.Single((await Sync(h, clients[holder], new(code, true, true, 1))).Instructions);
        PurchaseEvent[] exited =
        [
            new(round, "report", new(PurchasePhase.Released), StartInstructionId: original.Id),
            new(round, "groupFailed", StartInstructionId: original.Id),
        ];
        var recovery = await Sync(h, clients[holder], new(code, true, true, 1, Events: exited, Acknowledged: [original.Id]));
        var next = Assert.Single(recovery.Instructions);
        Assert.Equal("StartRound", next.Kind);
        Assert.NotEqual(original.Id, next.Id);

        // 第一次回复丢失，客户端会原样重发旧执行退出凭据。
        var replay = await Sync(h, clients[holder], new(code, true, true, 1, Events: exited, Acknowledged: [original.Id]));
        Assert.Equal(next.Id, Assert.Single(replay.Instructions).Id);
        Assert.False(replay.View!.Members.Single(m => m.Uid == holder).ReleaseConfirmed);
        var positioned = await Sync(h, clients[holder], new(code, true, true, 1,
            Events: [new(round, "report", new(PurchasePhase.Positioned, Seat: 2), StartInstructionId: next.Id)], Acknowledged: [next.Id]));
        Assert.Equal("Positioned", positioned.View!.Members.Single(m => m.Uid == holder).State);

        var late = await Sync(h, clients[holder], new(code, true, true, 1, Events: exited));
        Assert.Equal("Positioned", late.View!.Members.Single(m => m.Uid == holder).State);
        Assert.Empty(late.Instructions);
    }

    [Fact]
    public async Task ManualCommandUsesActualRoomAuthorizationAndOnlySelectedConnectedMainIntents()
    {
        var (h, code, clients) = await Room();
        var monitor = await JoinMonitor(h, code);
        var outsider = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(outsider, GatewayTestHarness.HelloEnvelope());
        var holders = Uids.Skip(4).ToArray();
        var a = Uids[0];
        var b = Uids[1];
        var d = Uids[3];
        await Sync(h, clients[holders[0]], new(code, true, true, 1, Settings: new(holders.ToList())));
        foreach (var holder in holders.Skip(1)) await Sync(h, clients[holder], new(code, true, true, 1));
        Assert.False((await Manual(h, outsider, new(code, [b]))).Accepted);
        Assert.False((await Manual(h, monitor, new("OTHERROOM", [b]))).Accepted);
        h.RoomManager.RemoveFromControlRoom("CTRL_" + code, clients[d].ConnectionId);
        Assert.False((await Manual(h, monitor, new(code, [d, holders[0]]))).Accepted);
        Assert.True((await Manual(h, monitor, new(code, [d, b, holders[0], b]))).Accepted);
        var observed = await Sync(h, monitor, new(code, false, true, 22));
        Assert.Empty(observed.Instructions);
        Assert.Null(observed.View!.CurrentHostUid);
        Assert.All(observed.View.Members.Where(m => m.Role == "main" && m.Uid != b), m => Assert.Equal("idle", m.State));
        var waiting = await Sync(h, clients[b], new(code, true, false, 0));
        var manual = Assert.Single(waiting.Instructions);
        Assert.Equal("ManualOnline", manual.Kind);
        Assert.Null(manual.Context);
        // 普通/迟到的未消费同步不能代替本机受理新意图。重复点同一项只更新本次选项。
        Assert.True((await Manual(h, clients[a], new(code, [b], RunCompletionAction: true))).Accepted);
        var beforeAck = await Sync(h, clients[b], new(code, true, true, 1, BulkRoute: "B"));
        Assert.Equal(manual.Id, Assert.Single(beforeAck.Instructions).Id);
        Assert.Null(beforeAck.View!.CurrentHostUid);
        var admitted = await Sync(h, clients[b], new(code, true, true, 1, BulkRoute: "B", Acknowledged: [manual.Id]));
        var start = Assert.Single(admitted.Instructions);
        Assert.Equal("StartRound", start.Kind);
        Assert.Equal(b, start.Context!.HostUid);
        Assert.Equal(new[] { b }.Concat(holders).Order(), start.Context.MemberNames.Keys.Order());
        var unselected = await Sync(h, clients[a], new(code, true, true, 1, BulkRoute: "B"));
        Assert.Empty(unselected.Instructions);
        Assert.Equal("idle", unselected.View!.Members.Single(m => m.Uid == a).State);
        await Sync(h, clients[b], new(code, true, true, 1, Events: [new(start.RoundId, "report", new(PurchasePhase.HostReady))], Acknowledged: [start.Id]));
        foreach (var (holder, index) in holders.Select((uid, index) => (uid, index)))
            await Sync(h, clients[holder], new(code, true, true, 1, Events: [new(start.RoundId, "report", new(PurchasePhase.Positioned, Seat: index + 2))]));
        foreach (var holder in holders)
        {
            await Sync(h, clients[b], new(code, true, true, 1, Events: [new(start.RoundId, "report", new(PurchasePhase.ReleaseRequested, MemberUid: holder))]));
            await Sync(h, clients[holder], new(code, true, true, 1, Events: [new(start.RoundId, "report", new(PurchasePhase.Released)), new(start.RoundId, "groupCompleted")]));
        }
        var completed = await Sync(h, clients[b], new(code, true, true, 1, Events: [new(start.RoundId, "groupCompleted")]));
        Assert.True(completed.View!.Ended);
        Assert.Equal(true, Assert.Single(completed.Instructions.Where(i => i.Kind == "CompletionAction")).RunCompletionAction);
        Assert.True((await h.Ops.ReportOnlineEventAsync(clients[b], 1, true, code)).Success);
        var settledOffline = await Sync(h, clients[b], new(code, true, false, 1));
        Assert.Contains(settledOffline.Instructions, instruction => instruction.Kind == "CompletionAction");
        Assert.False(h.RoomManager.HasLiveOnlineIntent("CTRL_" + code, b, h.RoomManager.ControlUtcNow));
        Assert.Empty((await Sync(h, clients[a], new(code, true, true, 1))).Instructions);
        foreach (var holder in holders)
        {
            var done = await Sync(h, clients[holder], new(code, true, true, 1));
            Assert.Equal(true, Assert.Single(done.Instructions.Where(i => i.Kind == "CompletionAction")).RunCompletionAction);
        }
        // 本批结清后明确补跑，新批保留旧后动作请求而不是把旧结果当作当日次数门槛。
        Assert.True((await Manual(h, monitor, new(code, [b]))).Accepted);
        var makeup = await Sync(h, clients[b], new(code, true, true, 1));
        Assert.NotEqual(completed.View.BatchId, makeup.View!.BatchId);
        Assert.Null(makeup.View.CurrentHostUid);
        var makeupManual = Assert.Single(makeup.Instructions.Where(i => i.Kind == "ManualOnline"));
        Assert.Single(makeup.Instructions.Where(i => i.Kind == "CompletionAction"));
        Assert.DoesNotContain(makeup.Instructions, i => i.Kind == "StartRound");
        // 旧后动作和上线撤回不是对本次新手工项的取消。各端真实消费旧动作后以自己的新代次继续。
        await Sync(h, clients[b], new(code, true, false, 1, Acknowledged: makeup.Instructions.Where(i => i.Kind != "ManualOnline").Select(i => i.Id).ToArray()));
        await Sync(h, clients[b], new(code, true, true, 2, BulkRoute: "B", Acknowledged: [makeupManual.Id]));
        Assert.True((await h.Ops.ReportOnlineEventAsync(clients[b], 2, true, code)).Success);
        var staleOffline = await Sync(h, clients[b], new(code, true, false, 1));
        Assert.Empty(staleOffline.Instructions);
        Assert.True(h.RoomManager.HasLiveOnlineIntent("CTRL_" + code, b, h.RoomManager.ControlUtcNow));
        foreach (var holder in holders)
        {
            var oldCompletion = await Sync(h, clients[holder], new(code, true, true, 1));
            Assert.Equal(completed.View.BatchId, Assert.Single(oldCompletion.Instructions.Where(i => i.Kind == "CompletionAction")).RoundId);
            await Sync(h, clients[holder], new(code, true, false, 1, Acknowledged: oldCompletion.Instructions.Select(i => i.Id).ToArray()));
            await Sync(h, clients[holder], new(code, true, true, 2));
        }
        var makeupStart = Assert.Single((await Sync(h, clients[b], new(code, true, true, 2))).Instructions.Where(i => i.Kind == "StartRound"));
        Assert.NotEqual(start.RoundId, makeupStart.RoundId);
        var failed = await Sync(h, clients[b], new(code, true, true, 2, Events: [new(makeupStart.RoundId, "groupFailed", Reason: "测试配置组异常")], Acknowledged: [makeupStart.Id]));
        Assert.Equal("Failed", failed.View!.Members.Single(m => m.Uid == b).State);
        Assert.Equal(false, Assert.Single(failed.Instructions.Where(i => i.Kind == "CompletionAction")).RunCompletionAction);
        PurchaseSyncReply? finished = null;
        foreach (var holder in holders)
            finished = await Sync(h, clients[holder], new(code, true, true, 2, Events: [new(makeupStart.RoundId, "groupNotStarted")]));
        Assert.True(finished!.View!.Ended);
        Assert.Equal(false, Assert.Single(finished.Instructions.Where(i => i.Kind == "CompletionAction")).RunCompletionAction);
    }

    [Fact]
    public async Task PurchaseOfflineResetCollisionDoesNotSilentlyConsumeFiveManualRetries()
    {
        var clock = new Clock();
        var (h, code, clients) = await Room(controlTimeProvider: clock);
        var main = Uids[0];
        var operatorClient = clients[Uids[1]];
        var holders = Uids.Skip(4).ToList();
        var settings = new PurchaseRoomSettings(holders, MainOnlineWaitSeconds: 60);
        var original = clients[main];
        await Sync(h, original, new(code, true, false, 0, Settings: settings));
        Assert.True((await Manual(h, operatorClient, new(code, [main]))).Accepted);
        var manual = Assert.Single((await Sync(h, original, new(code, true, false, 0))).Instructions, i => i.Kind == "ManualOnline");
        await Sync(h, original, new(code, true, true, 45, "A", Acknowledged: [manual.Id]));
        await h.Ops.HandleDisconnectAsync(original, null);
        var reset = await h.Ops.ResetCoordinatedBatchAsync(operatorClient, "reset-absent", [main]);
        var current = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(current, GatewayTestHarness.HelloEnvelope());
        await JoinExecutor(h, code, current, main, clientInstanceId: original.ConnectionId);
        await Sync(h, current, new(code, true, false, 0, Acknowledged: [reset.ResetId]));
        foreach (var u in holders)
        {
            var previous = await Sync(h, clients[u], new(code, true, false, 0));
            await Sync(h, clients[u], new(code, true, false, 0, Acknowledged: previous.Instructions.Select(i => i.Id).ToArray()));
        }
        async Task Online(int generation) => Assert.True((await Command<ControlRoomResult>(h, current, "control.reportOnlineEvent",
            new { roomCode = code, generation, isOnlineReady = true })).Success);
        await Online(44);
        await Sync(h, current, new(code, true, true, 44, "A"));
        foreach (var u in holders) await Sync(h, clients[u], new(code, true, true, 1));
        var first = Assert.Single((await Sync(h, current, new(code, true, true, 44, "A"))).Instructions, i => i.Kind == "StartRound");
        await Sync(h, current, new(code, true, false, 44,
            Events: [new(first.RoundId, "groupCancelled", StartInstructionId: first.Id)], Acknowledged: [first.Id]));
        foreach (var u in holders)
        {
            var start = Assert.Single((await Sync(h, clients[u], new(code, true, true, 1))).Instructions, i => i.Kind == "StartRound");
            await Sync(h, clients[u], new(code, true, true, 1, Events: [new(first.RoundId, "groupNotStarted", StartInstructionId: start.Id)], Acknowledged: [start.Id]));
        }
        await Online(45);
        var registration = 45;
        var t = clock.Now;
        var orders = new HashSet<string>();
        foreach (var seconds in new[] { 17, 31, 207, 259, 601 })
        {
            clock.Now = t.AddSeconds(seconds);
            Assert.True((await Manual(h, operatorClient, new(code, [main]))).Accepted);
            var offer = await Sync(h, current, new(code, true, true, registration, "A", RecoveryVersion: 1));
            var received = offer.Instructions.Where(i => i.Kind == "ManualOnline").Select(i => i.Id).ToArray();
            var ack = await Sync(h, current, new(code, true, true, registration, "A", Acknowledged: received, RecoveryVersion: 1));
            if (seconds == 17)
            {
                Assert.DoesNotContain(ack.Instructions, i => i.Kind == "StartRound");
                Assert.NotNull(ack.Registration);
                Assert.False(ack.Registration.Registered);
                Assert.True(ack.Registration.GenerationFloor >= 45);
                registration = ack.Registration.GenerationFloor + 1;
                await Online(registration);
                ack = await Sync(h, current, new(code, true, true, registration, "A", Acknowledged: received, RecoveryVersion: 1));
                Assert.Contains(ack.Instructions, i => i.Kind == "StartRound");
            }
            foreach (var order in ack.Instructions.Where(i => i.Kind == "StartRound")) orders.Add(order.Id);
        }
        Assert.Single(orders);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FullPurchaseResetSkipsIdleOfflineMainsButPreservesRequiredCleanup(bool explicitTargets, bool legacyRecord)
    {
        var root = Path.Combine(Path.GetTempPath(), "purchase-role-reset-" + Guid.NewGuid().ToString("N"));
        try
        {
            var auth = new ControlRoomAuth(root);
            var (h, code, clients) = await Room(auth: auth, roomType: ControlRoomType.Purchase);
            var owner = clients[Uids[4]];
            var idle = Uids[0];
            var waiting = Uids[1];
            var holder = Uids[6];
            await Sync(h, owner, new(code, true, false, 0, Settings: new(Uids.Skip(4).ToList())));
            Assert.True((await Manual(h, owner, new(code, [waiting]))).Accepted);
            var notice = Assert.Single((await Sync(h, clients[waiting], new(code, true, false, 0))).Instructions, i => i.Kind == "ManualOnline");
            await Sync(h, clients[waiting], new(code, true, true, 8, "A", Acknowledged: [notice.Id]));
            foreach (var uid in new[] { idle, waiting, Uids[2], holder }) await h.Ops.HandleDisconnectAsync(clients[uid], null);
            var reset = await h.Ops.ResetCoordinatedBatchAsync(owner, "role-reset", explicitTargets ? Uids : ["*"]);
            var saved = auth.ReadPurchaseState(code)!;
            Assert.DoesNotContain(saved.Instructions[idle], i => i.Kind == "ResetLocal");
            Assert.DoesNotContain(saved.Instructions[Uids[2]], i => i.Kind == "ResetLocal");
            foreach (var uid in new[] { waiting, Uids[3], Uids[4], Uids[5], holder })
                Assert.Contains(saved.Instructions[uid], i => i.Kind == "ResetLocal" && i.Id == reset.ResetId);
            if (legacyRecord)
            {
                // 模拟旧版按完整名单无条件保存的指令。原候场及占位清理仍应保留。
                saved.Instructions[idle].Add(new(reset.ResetId, "ResetLocal", "", ResetGeneration: reset.Generation));
                foreach (var uid in new[] { idle, waiting, holder })
                    saved.ResetOnline![uid] = saved.ResetOnline[uid] with { LocalResetRequired = null };
                auth.SavePurchaseState(code, saved);
            }
            var restarted = new GatewayTestHarness(controlRoomAuth: new ControlRoomAuth(root));
            foreach (var uid in new[] { Uids[4], waiting, idle, holder })
            {
                await restarted.Dispatcher.DispatchAsync(clients[uid], GatewayTestHarness.HelloEnvelope());
                await JoinExecutor(restarted, code, clients[uid], uid);
            }
            foreach (var uid in new[] { waiting, holder })
                Assert.Contains((await Sync(restarted, clients[uid], new(code, true, false, 0, RecoveryVersion: 1))).Instructions,
                    i => i.Kind == "ResetLocal" && i.Id == reset.ResetId);
            var returned = clients[idle];
            Assert.DoesNotContain((await Sync(restarted, returned, new(code, true, false, 0, RecoveryVersion: 1))).Instructions, i => i.Kind == "ResetLocal");
            Assert.True((await Command<ControlRoomResult>(restarted, returned, "control.reportOnlineEvent",
                new { roomCode = code, generation = 1, isOnlineReady = true })).Success);
            var ready = await Sync(restarted, returned, new(code, true, true, 1, "A", RecoveryVersion: 1));
            Assert.True(ready.Registration?.Registered, ready.Registration?.BlockedReason);
            await restarted.Ops.ResetCoordinatedBatchAsync(owner, reset.ResetId, Uids);
            var replay = await Sync(restarted, returned, new(code, true, true, 1, "A", RecoveryVersion: 1));
            Assert.True(replay.Registration?.Registered);
            Assert.DoesNotContain(replay.Instructions, i => i.Kind == "ResetLocal");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(true, "A")]
    [InlineData(false, "A")]
    [InlineData(true, "B")]
    public async Task ResetWaitingMainNeedsFreshOnlineReceiptAndRetainsOrdinaryRules(bool alreadyCancelled, string route)
    {
        var (h, code, clients) = await Room();
        var a = Uids[0];
        var b = Uids[1];
        var holders = Uids.Skip(4).ToArray();
        foreach (var holder in holders) await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(holders.ToList())));
        var first = await Sync(h, clients[a], new(code, true, true, 1, "A"));
        var round = first.View!.CurrentRoundId;
        Assert.NotNull(round);
        Task<PurchaseSyncReply> Poll(int generation, bool ready = true, string bulk = "A", string[]? ack = null) =>
            Sync(h, clients[b], new(code, true, ready, generation, bulk, Acknowledged: ack));
        Task<ControlRoomResult> Online(int generation) => Command<ControlRoomResult>(h, clients[b], "control.reportOnlineEvent",
            new { roomCode = code, generation, isOnlineReady = true });
        Task<CoordinatedBatchResetResult> Reset() => Command<CoordinatedBatchResetResult>(h, clients[a], GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "reset-waiting-b", targetUids = new[] { b } });
        string State(PurchaseSyncReply reply) => reply.View!.Members.Single(m => m.Uid == b).State;
        var old = Assert.Single((await Poll(37)).Instructions);
        Assert.Equal("WaitingTask", old.Kind);
        Assert.True((await Online(37)).Success);
        if (alreadyCancelled) Assert.Equal("Cancelled", State(await Poll(37, false)));
        Assert.False((await Reset()).Found); // 没有锄地批次也能重置团购主号。
        var idle = await Poll(37, false);
        Assert.Equal("idle", State(idle));
        var pending = Assert.Single(idle.Instructions);
        Assert.Equal("ResetLocal", pending.Kind);
        Assert.Equal(round, idle.View!.CurrentRoundId);
        Assert.Equal("idle", State(await Poll(37)));
        Assert.Equal("idle", State(await Poll(38, bulk: route))); // 预同步不能代替正式上线。
        Assert.True((await Online(38)).Success);
        var premature = await Poll(38, bulk: route, ack: [old.Id]);
        Assert.Equal("idle", State(premature));
        Assert.Equal(pending, Assert.Single(premature.Instructions)); // 上线回执和旧指令确认均不能消费重置。
        Assert.Empty((await Poll(37, false, ack: [pending.Id])).Instructions);
        Assert.True((await Online(39)).Success);
        Assert.Equal("idle", State(await Poll(37, false))); // 迟到的旧撤回不能清掉新事件。
        var resumed = await Poll(39, bulk: route);
        Assert.Equal(route == "B" ? "SkippedWholesaleB" : "Waiting", State(resumed));
        var action = Assert.Single(resumed.Instructions);
        Assert.Equal(route == "B" ? "CompletionAction" : "WaitingTask", action.Kind);
        Assert.Null(action.RunCompletionAction);
        Assert.NotEqual(old.Id, action.Id);
        await Reset(); // 重发同一 resetId 不得撤销新的工作。
        await Poll(37, bulk: "B");
        await Poll(37, false);
        var duplicate = await Poll(39, bulk: route);
        Assert.Equal(State(resumed), State(duplicate));
        Assert.Equal(action.Id, Assert.Single(duplicate.Instructions).Id);
        Assert.Equal(round, duplicate.View!.CurrentRoundId);
        Assert.Equal(a, duplicate.View.CurrentHostUid);
    }

    [Theory]
    [InlineData(false, true, true, "ready")]
    [InlineData(true, true, true, "ready")]
    [InlineData(false, true, false, "awaitingOnline")]
    [InlineData(false, false, false, "withdrawn")]
    public async Task YesterdayEndedBatchDoesNotMaskTodaysActualHolderReadiness(bool alsoResetMain,
        bool resetHolder, bool reportOnline, string expected)
    {
        var clock = new Clock();
        var auth = new ControlRoomAuth();
        var (h, code, clients) = await Room(auth: auth, roomType: ControlRoomType.Purchase, controlTimeProvider: clock);
        var main = clients[Uids[0]];
        var holder = clients[Uids[4]];
        var settings = new PurchaseRoomSettings(Uids.Skip(4).ToList());
        await Sync(h, main, new(code, true, true, 1, "A", Settings: settings));
        await StopPurchase(h, main, code, "*");
        var yesterday = (await Sync(h, holder, new(code, true, false, 0))).View!;
        Assert.True(yesterday.Ended);
        clock.Now = clock.Now.AddDays(1);
        RoomMonitorControlRoom Live()
        {
            var readiness = new Dictionary<(string Code, string Uid), string>();
            var rooms = h.Ops.GetPurchaseRoomViews(readiness);
            return RoomMonitorSnapshot.Create(h.RoomManager, clock.Now.UtcDateTime, TimeSpan.FromMinutes(2),
                auth: auth, purchaseRooms: rooms, readiness: readiness).ControlRooms.Single(r => r.Code == code);
        }
        string? State() => Live().Members.Single(m => m.Uid == Uids[4]).PurchaseReadiness;
        if (resetHolder)
        {
            var grant = await h.Ops.ResetCoordinatedBatchAsync(main, "reset-today", alsoResetMain ? [Uids[4], Uids[0]] : [Uids[4]]);
            Assert.Equal("resetPending", State());
            await Sync(h, holder, new(code, true, false, 0, Acknowledged: [grant.ResetId]));
            if (alsoResetMain) await Sync(h, main, new(code, true, false, 0, Acknowledged: [grant.ResetId]));
            if (reportOnline)
                Assert.True((await Command<ControlRoomResult>(h, holder, "control.reportOnlineEvent",
                    new { roomCode = code, generation = 2, isOnlineReady = true })).Success);
            Assert.Equal("awaitingOnline", State());
            await Sync(h, holder, new(code, true, true, 2));
        }
        Assert.Equal(expected, State());
        Assert.Equal(yesterday.BatchId, Live().Purchase!.BatchId);
        Assert.Equal(yesterday.Members.Single(m => m.Uid == Uids[4]).State,
            Live().Purchase!.Members.Single(m => m.Uid == Uids[4]).State);
        Assert.DoesNotContain("purchaseReadiness", JsonSerializer.Serialize(h.Ops.GetPurchaseRoomViews()[code], GatewayJson.Options));
    }

    [Fact]
    public async Task PurchaseResetToDisconnectedHolderIsDeliveredAfterRejoinUntilAcknowledged()
    {
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase);
        var uid = Uids[4];
        var owner = clients[Uids[0]];
        await Sync(h, owner, new(code, true, false, 0, Settings: new(Uids.Skip(4).ToList())));
        await StopPurchase(h, owner, code, "*");
        await h.Ops.HandleDisconnectAsync(clients[uid], null);
        var grant = await Command<CoordinatedBatchResetResult>(h, owner, GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "offline-holder-reset", targetUids = new[] { uid } });
        Assert.Contains(uid, grant.TargetUids);
        Assert.True((await Command<ControlRoomResult>(h, owner, "control.reportOnlineEvent",
            new { roomCode = code, generation = 2, isOnlineReady = true })).Success);
        var nextBatch = await Sync(h, owner, new(code, true, true, 2, "A"));
        Assert.False(nextBatch.View!.Ended); // 其他成员开新批不能消费断线小号的人工重置。
        var replacement = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(replacement, GatewayTestHarness.HelloEnvelope());
        await JoinExecutor(h, code, replacement, uid, requireReady: false);

        Task<PurchaseSyncReply> Read(params string[] acks) =>
            Sync(h, replacement, new(code, true, false, 0, Acknowledged: acks));
        var reset = Assert.Single((await Read()).Instructions, i => i.Kind == "ResetLocal");
        Assert.Equal(grant.ResetId, reset.Id);
        Assert.NotNull(reset.RequestedAtUtc);
        Assert.Contains((await Read()).Instructions, i => i.Kind == "ResetLocal" && i.Id == reset.Id);
        Assert.DoesNotContain((await Read(reset.Id)).Instructions, i => i.Kind == "ResetLocal");
    }

    [Fact]
    public async Task ResetStoppedHolderKeepsOriginalReleaseProofAndRearmsOnlyFreshAuthenticatedOnline()
    {
        var (h, code, clients) = await Room();
        var host = clients[Uids[0]];
        var holders = Uids.Skip(4).ToList();
        var uid = holders[0];
        var holder = clients[uid];
        Task<ControlRoomResult> Online(int generation) => Command<ControlRoomResult>(h, holder, "control.reportOnlineEvent",
            new { roomCode = code, generation, isOnlineReady = true });
        Assert.True((await Online(17)).Success);
        foreach (var member in holders)
            await Sync(h, clients[member], new(code, true, true, member == uid ? 17 : 1, Settings: new(holders)));
        var started = await Sync(h, host, new(code, true, true, 1, "A"));
        var round = Assert.Single(started.Instructions.Where(i => i.Kind == "StartRound")).RoundId;
        var start = Assert.Single((await Sync(h, holder, new(code, true, true, 17))).Instructions);
        await Sync(h, host, new(code, true, true, 1, Events: [new(round, "report", new(PurchasePhase.HostReady))]));
        await Sync(h, holder, new(code, true, true, 17, Acknowledged: [start.Id],
            Events: [new(round, "report", new(PurchasePhase.Positioning, Seat: 2), StartInstructionId: start.Id)]));
        await StopPurchase(h, host, code, uid);
        Assert.Contains((await Sync(h, holder, new(code, true, false, 17))).Instructions, i => i.Kind == "StopPurchase");

        var reset = await Command<CoordinatedBatchResetResult>(h, host, GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "reset-stopped-holder", targetUids = new[] { uid } });
        Assert.False(reset.Found);
        var waiting = await Sync(h, holder, new(code, true, true, 17));
        Assert.Contains(waiting.Instructions, i => i.Kind == "ResetLocal" && i.Id == reset.ResetId);
        var release = Assert.Single(waiting.Instructions.Where(i => i.Kind == "EndRound"));
        Assert.Equal(start.Context!.LocalUid, release.Context?.LocalUid);
        Assert.Equal(start.Context.HostUid, release.Context?.HostUid);
        Assert.Equal(start.Id, release.SupersededStartInstructionId);
        Assert.True(Assert.Single(waiting.Rounds).Snapshot.Members.Single(m => m.Uid == uid).ReleaseRequested);

        var oldProof = await Sync(h, holder, new(code, true, true, 17, Acknowledged: [reset.ResetId, release.Id], Events:
        [
            new(round, "report", new(PurchasePhase.Released), StartInstructionId: "stale-dispatch"),
            new(round, "groupNotStarted", StartInstructionId: start.Id)
        ]));
        Assert.Equal(release.Id, Assert.Single(oldProof.Instructions).Id);
        Assert.False(oldProof.View!.Members.Single(m => m.Uid == uid).ReleaseConfirmed);
        Assert.True((await Online(18)).Success);
        var onlyGameExit = await Sync(h, holder, new(code, true, true, 18,
            Events: [new(round, "report", new(PurchasePhase.Released), StartInstructionId: start.Id)]));
        Assert.False(onlyGameExit.View!.Members.Single(m => m.Uid == uid).ReleaseConfirmed);
        Assert.DoesNotContain(onlyGameExit.Instructions, i => i.Kind == "StartRound");
        var exited = await Sync(h, holder, new(code, true, true, 18,
            Events: [new(round, "groupCancelled", StartInstructionId: start.Id)]));
        Assert.True(exited.View!.Members.Single(m => m.Uid == uid).ReleaseConfirmed);
        Assert.Empty(exited.Instructions);
        Assert.Empty((await Sync(h, holder, new(code, true, true, 18, AutomaticHolderOnline: true))).Instructions);
        var rearmed = Assert.Single((await Sync(h, holder, new(code, true, true, 18))).Instructions);
        Assert.Equal("StartRound", rearmed.Kind);
        Assert.Equal(round, rearmed.RoundId);
        Assert.NotEqual(start.Id, rearmed.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetHolderWaitingForPeersOnlyGetsCompletionAfterActualRedispatch(bool redispatch)
    {
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase);
        var host = clients[Uids[0]];
        var holders = Uids.Skip(4).ToList();
        var uid = holders[0];
        var holder = clients[uid];
        foreach (var member in holders)
            await Sync(h, clients[member], new(code, true, true, 1, Settings: new(holders)));
        Assert.True((await Manual(h, host, new(code, [Uids[0]], RunCompletionAction: true))).Accepted);
        var manual = Assert.Single((await Sync(h, host, new(code, true, false, 0))).Instructions);
        var first = await Sync(h, host, new(code, true, true, 1, "A", Acknowledged: [manual.Id]));
        var start = Assert.Single(first.Instructions, i => i.Kind == "StartRound");
        var round = start.RoundId;
        var original = Assert.Single((await Sync(h, holder, new(code, true, true, 1))).Instructions);
        await Sync(h, host, new(code, true, true, 1, Acknowledged: [start.Id],
            Events: [new(round, "report", new(PurchasePhase.HostReady))]));
        Task<PurchaseSyncReply> FinishHost() => Sync(h, host, new(code, true, true, 1, Events: [new(round, "groupCompleted")]));
        Task<PurchaseSyncReply> Release(string member, int generation, string dispatch) => Sync(h, clients[member],
            new(code, true, true, generation, Acknowledged: [dispatch], Events:
            [
                new(round, "report", new(PurchasePhase.Released), StartInstructionId: dispatch),
                new(round, "groupCompleted", StartInstructionId: dispatch)
            ]));
        if (!redispatch) await FinishHost();
        var reset = await h.Ops.ResetCoordinatedBatchAsync(host, "reset-before-peers-finish", [uid]);
        await Sync(h, holder, new(code, true, false, 1, Acknowledged: [reset.ResetId]));
        var released = await Release(uid, 1, original.Id);
        Assert.True(released.View!.Members.Single(m => m.Uid == uid).ReleaseConfirmed);
        Assert.True((await Command<ControlRoomResult>(h, holder, "control.reportOnlineEvent",
            new { roomCode = code, generation = 2, isOnlineReady = true })).Success);
        var ready = await Sync(h, holder, new(code, true, true, 2));
        Assert.False(ready.View!.Ended);
        if (redispatch)
        {
            var retry = Assert.Single(ready.Instructions, i => i.Kind == "StartRound");
            Assert.NotEqual(original.Id, retry.Id);
            await FinishHost();
            await Release(uid, 2, retry.Id);
        }
        else Assert.DoesNotContain(ready.Instructions, i => i.Kind == "StartRound");
        foreach (var peer in holders.Skip(1))
        {
            var dispatch = Assert.Single((await Sync(h, clients[peer], new(code, true, true, 1))).Instructions,
                i => i.Kind == "StartRound");
            await Release(peer, 1, dispatch.Id);
        }
        var ended = await Sync(h, holder, new(code, true, true, 2));
        Assert.True(ended.View!.Ended);
        var memberView = ended.View.Members.Single(m => m.Uid == uid);
        Assert.Equal("waiting", memberView.State);
        Assert.Equal(redispatch, memberView.CompletionActionRequested);
        Assert.Equal(redispatch, ended.Instructions.Any(i => i.Kind == "CompletionAction"));
        Assert.Contains((await Sync(h, clients[holders[1]], new(code, true, true, 1))).Instructions,
            i => i.Kind == "CompletionAction" && i.RunCompletionAction == true);
        if (redispatch) return;

        // 再经过一批全 B 也没有实际派工，不能补发被重置撤销的收尾。
        var hostAcks = (await Sync(h, host, new(code, true, true, 1))).Instructions.Select(i => i.Id).ToArray();
        await Sync(h, host, new(code, true, false, 1, Acknowledged: hostAcks));
        foreach (var main in Uids.Take(4)) await Sync(h, clients[main], new(code, true, true, 2, "B"));
        var skipped = await Sync(h, holder, new(code, true, true, 2));
        Assert.NotEqual(ended.View.BatchId, skipped.View!.BatchId);
        Assert.True(skipped.View.Ended);
        Assert.DoesNotContain(skipped.Instructions, i => i.Kind == "CompletionAction");
    }

    [Fact]
    public async Task ResetDispatchedMainWaitsForOldOwnershipThenAcceptsNewManualRequest()
    {
        var (h, code, clients) = await Room();
        var uid = Uids[0];
        var host = clients[uid];
        var holders = Uids.Skip(4).ToList();
        foreach (var member in holders)
            await Sync(h, clients[member], new(code, true, true, 1, Settings: new(holders)));
        var first = await Sync(h, host, new(code, true, true, 1, "A"));
        var start = Assert.Single(first.Instructions.Where(i => i.Kind == "StartRound"));
        var round = start.RoundId;
        Task<PurchaseSyncReply> Poll(int generation, bool ready, string[]? ack = null, params PurchaseEvent[] events) =>
            Sync(h, host, new(code, true, ready, generation, "A", Events: events, Acknowledged: ack));
        await Poll(1, true, [start.Id], new PurchaseEvent(round, "report", new(PurchasePhase.HostReady), StartInstructionId: start.Id));
        Task<CoordinatedBatchResetResult> Reset() => Command<CoordinatedBatchResetResult>(h, host, GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "reset-active-main", targetUids = new[] { uid } });
        Assert.False((await Reset()).Found);

        var ending = await Poll(1, false);
        var pendingReset = Assert.Single(ending.Instructions.Where(i => i.Kind == "ResetLocal"));
        var instruction = Assert.Single(ending.Instructions.Where(i => i.Kind == "EndRound"));
        Assert.Equal(start.Id, instruction.SupersededStartInstructionId);
        Assert.Equal(uid, instruction.Context?.LocalUid);
        Assert.Equal("Ending", (await Poll(1, false, [pendingReset.Id, instruction.Id])).View!.Members.Single(m => m.Uid == uid).State);
        Assert.True((await Manual(h, clients[Uids[1]], new(code, [uid], RunWaitingTask: false, RunCompletionAction: false))).Accepted);
        var cancelled = await Poll(1, false, null, new PurchaseEvent(round, "groupCancelled", StartInstructionId: start.Id));
        Assert.Equal(round, cancelled.View!.CurrentRoundId);
        Assert.Equal("Cancelled", cancelled.View.Members.Single(m => m.Uid == uid).State);
        Assert.Empty(cancelled.Instructions);
        foreach (var member in holders)
            await Sync(h, clients[member], new(code, true, true, 1, Events: [new(round, "groupNotStarted")]));
        var after = await Poll(1, false);
        var manual = Assert.Single(after.Instructions);
        Assert.Equal("ManualOnline", manual.Kind);
        Assert.Null(after.View!.CurrentRoundId);
        Assert.DoesNotContain((await Poll(2, true, [manual.Id])).Instructions, i => i.Kind == "StartRound");
        Assert.True((await Command<ControlRoomResult>(h, host, "control.reportOnlineEvent",
            new { roomCode = code, generation = 2, isOnlineReady = true })).Success);
        var next = Assert.Single((await Poll(2, true)).Instructions);
        Assert.Equal("StartRound", next.Kind);
        Assert.True(next.Manual);
        Assert.NotEqual(round, next.RoundId);
        await Reset();
        Assert.Equal(next.Id, Assert.Single((await Poll(2, true)).Instructions).Id);
    }

    [Fact]
    public async Task PurchaseResetWithHistoricalOrdinaryBatchUsesCurrentTargetsAndRejectsDelayedDelivery()
    {
        var (h, code, clients) = await Room();
        var owner = clients[Uids[0]];
        var holders = Uids.Skip(4).ToList();
        var uid = holders[0];
        await h.Ops.ReportControlStatusAsync(owner, new ControlStatus
        {
            RoomCode = code, PlayerUid = Uids[0], OnlineHoeingGroupNames = ["旧锄地组"], OnlineHoeingGroupTypes = ["group"],
            ExpectedHoeingPlayers = 1
        });
        var old = await h.Ops.BeginManualCoordinatedBatchAsync(owner, "old-hoeing", [Uids[0]], null);
        await h.Ops.ResetCoordinatedBatchAsync(owner, "close-old-hoeing", [Uids[0]], old.Generation, old.BatchId);
        Assert.True((await h.Ops.ConfirmCoordinatedResetCleanedAsync(owner, "close-old-hoeing", old.BatchId)).CleanupComplete);
        await Sync(h, owner, new(code, true, false, 0, Settings: new(holders)));
        await StopPurchase(h, owner, code, uid);
        Assert.Contains((await Sync(h, clients[uid], new(code, true, false, 0))).Instructions, i => i.Kind == "StopPurchase");

        var reset = await Command<CoordinatedBatchResetResult>(h, owner, GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "reset-current-purchase", targetUids = new[] { "*" }, expectedBatchId = "stale-card", expectedGeneration = 1 });
        Assert.False(reset.Found);
        Assert.Equal(Uids, reset.TargetUids);
        Assert.True(h.Ops.CurrentCoordinatedBatch(owner)!.CleanupComplete);
        Assert.Equal(reset.ResetId, Assert.Single((await Sync(h, clients[uid], new(code, true, false, 0))).Instructions).Id);
        var remote = new RemoteCommand
        {
            RoomCode = code, Cmd = "reset_state", SenderUid = Uids[0], Target = [uid], CommandId = reset.ResetId,
            Params = new() { ["resetId"] = reset.ResetId, ["batchId"] = old.BatchId, ["generation"] = old.Generation }
        };
        await h.Ops.SendRemoteCommandAsync(owner, remote); // 初次授权回执丢失：发送方只知道旧批次信息。
        var command = Assert.Single(RemoteDeliveries(h, reset.ResetId));
        Assert.Equal(reset.Generation.ToString(), command.Params!["generation"].ToString());
        Assert.Equal("", command.Params["batchId"].ToString());
        Assert.True(command.Params.ContainsKey("purchaseResetRequestedAtUtc"));
        Assert.True((await Command<ControlRoomResult>(h, clients[uid], "control.reportOnlineEvent",
            new { roomCode = code, generation = 1, isOnlineReady = true })).Success);
        await h.Ops.SendRemoteCommandAsync(owner, remote);
        Assert.Single(RemoteDeliveries(h, reset.ResetId)); // 已有上线回执时暂缓实时补发，等待本机同步。
        var pending = Assert.Single((await Sync(h, clients[uid], new(code, true, false, 0))).Instructions);
        Assert.Equal("ResetLocal", pending.Kind);
        Assert.Equal(reset.ResetId, pending.Id);
        Assert.Empty((await Sync(h, clients[uid], new(code, true, false, 0, Acknowledged: [pending.Id]))).Instructions);
    }

    [Fact]
    public async Task MixedShortcutResetKeepsOfflineNoticeAndExactOrdinaryCleanupAuthority()
    {
        const string key = "一键传奇";
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase);
        var owner = clients[Uids[0]];
        var uid = Uids[4];
        await Sync(h, owner, new(code, true, false, 0, Settings: new(Uids.Skip(4).ToList())));
        Task ReportShortcut(GatewayHandlerContext client, string member) => h.Ops.ReportControlStatusAsync(client,
            new ControlStatus { RoomCode = code, PlayerUid = member, QuickCommands = new() { [key] = "GROUP:联机快捷组" } });
        await ReportShortcut(owner, Uids[0]);
        await ReportShortcut(clients[uid], uid);
        var batch = await h.Ops.BeginManualCoordinatedBatchAsync(owner, "shortcut", [Uids[0], uid], null, quickCommandKey: key);
        await h.Ops.UpdateCoordinatedBatchAsync(owner, batch.Generation, "owner-token", batch.BatchId, "group", 0, 0, "", "registered");
        await h.Ops.UpdateCoordinatedBatchAsync(clients[uid], batch.Generation, "holder-token", batch.BatchId, "group", 0, 0, "", "registered");
        await h.Ops.HandleDisconnectAsync(clients[uid], null);

        var grant = await h.Ops.ResetCoordinatedBatchAsync(owner, "mixed-shortcut-reset", [Uids[0], uid], batch.Generation, batch.BatchId);
        Assert.True(grant.Found);
        Assert.Equal(batch.BatchId, grant.BatchId);
        Assert.Equal(batch.Generation, grant.Generation);
        var raw = new RemoteCommand
        {
            RoomCode = code, Cmd = "reset_state", CommandId = grant.ResetId, SenderUid = Uids[0], Target = [Uids[0]],
            Params = new() { ["resetId"] = grant.ResetId, ["batchId"] = grant.BatchId, ["generation"] = grant.Generation }
        };
        await h.Ops.SendRemoteCommandAsync(owner, raw);
        var sent = Assert.Single(RemoteDeliveries(h, raw.CommandId));
        var onlineReset = Assert.Single((await Sync(h, owner, new(code, true, false, 0))).Instructions, i => i.Kind == "ResetLocal");
        Assert.Equal(grant.ResetId, onlineReset.Id);
        Assert.Equal(grant.BatchId, onlineReset.ResetBatchId);
        Assert.Equal(grant.Generation, onlineReset.ResetGeneration);
        Assert.Equal(onlineReset.RequestedAtUtc, Assert.IsType<JsonElement>(sent.Params!["purchaseResetRequestedAtUtc"]).GetDateTimeOffset());
        await Sync(h, owner, new(code, true, false, 0, Acknowledged: [onlineReset.Id]));
        Assert.False(h.Ops.CurrentCoordinatedBatch(owner)!.CleanupComplete);
        await h.Ops.SendRemoteCommandAsync(owner, raw);
        Assert.Single(RemoteDeliveries(h, raw.CommandId));
        Assert.False((await h.Ops.ConfirmCoordinatedResetCleanedAsync(owner, grant.ResetId, grant.BatchId)).CleanupComplete);

        var replacement = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(replacement, GatewayTestHarness.HelloEnvelope());
        await JoinExecutor(h, code, replacement, uid, clientInstanceId: clients[uid].ConnectionId);
        var offlineReset = Assert.Single((await Sync(h, replacement, new(code, true, false, 0))).Instructions, i => i.Kind == "ResetLocal");
        Assert.Equal(onlineReset, offlineReset);
        // 同一执行端重连也不能把尚未建立的物理清理屏障当作已结清。
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.ConfirmCoordinatedResetCleanedAsync(replacement, grant.ResetId, grant.BatchId));
        Assert.False(h.Ops.CurrentCoordinatedBatch(owner)!.CleanupComplete);
        var repair = await h.Ops.ResetCoordinatedBatchAsync(replacement, "repair-old-shortcut", [uid], grant.Generation, grant.BatchId);
        Assert.True(repair.Found);
        Assert.True((await h.Ops.ConfirmCoordinatedResetCleanedAsync(replacement, repair.ResetId, grant.BatchId)).CleanupComplete);

        await ReportShortcut(replacement, uid);
        var successor = await h.Ops.BeginManualCoordinatedBatchAsync(owner, "next-shortcut", [Uids[0], uid], null, quickCommandKey: key);
        Assert.True(successor.Generation > grant.Generation);
        var deferred = Assert.Single((await Sync(h, replacement, new(code, true, false, 0))).Instructions, i => i.Kind == "ResetLocal");
        Assert.Equal(repair.ResetId, deferred.Id);
        Assert.Equal(grant.BatchId, deferred.ResetBatchId);
        Assert.Equal(grant.Generation, deferred.ResetGeneration);
        await h.Ops.SendRemoteCommandAsync(owner, raw);
        Assert.Single(RemoteDeliveries(h, raw.CommandId));
        Assert.Equal(successor.BatchId, h.Ops.CurrentCoordinatedBatch(owner)!.BatchId);
    }

    [Theory]
    [InlineData("ManualOnline")]
    [InlineData("WaitingTask")]
    [InlineData("StopPurchase")]
    [InlineData("StartRound")]
    public async Task OrdinaryCleanupRepairDoesNotResetLaterPurchaseWork(string expectedInstruction)
    {
        const string key = "一键传奇";
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase);
        var owner = clients[Uids[0]];
        var holders = Uids.Skip(4).ToList();
        var uid = expectedInstruction == "StartRound" ? holders[0] : Uids[1];
        await Sync(h, owner, new(code, true, false, 0, Settings: new(holders)));
        await h.Ops.ReportControlStatusAsync(clients[uid], new ControlStatus
            { RoomCode = code, PlayerUid = uid, QuickCommands = new() { [key] = "GROUP:联机快捷组" } });
        var batch = await h.Ops.BeginManualCoordinatedBatchAsync(owner, "old-shortcut", [uid], null, quickCommandKey: key);
        await h.Ops.UpdateCoordinatedBatchAsync(clients[uid], batch.Generation, "old-token", batch.BatchId, "group", 0, 0, "", "registered");
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.ResetCoordinatedBatchAsync(clients[uid],
            "reset_cleanup_unrelated", [uid], batch.Generation, batch.BatchId));
        await h.Ops.HandleDisconnectAsync(clients[uid], null);
        var grant = await h.Ops.ResetCoordinatedBatchAsync(owner, "original-reset", [uid], batch.Generation, batch.BatchId);
        var rejoined = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(rejoined, GatewayTestHarness.HelloEnvelope());
        await JoinExecutor(h, code, rejoined, uid, clientInstanceId: clients[uid].ConnectionId);
        Task<PurchaseSyncReply> Poll() => Sync(h, rejoined, new(code, true, false, 0));
        Assert.Equal(grant.ResetId, Assert.Single((await Poll()).Instructions, i => i.Kind == "ResetLocal").Id);
        await Sync(h, rejoined, new(code, true, false, 0, Acknowledged: [grant.ResetId]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.ConfirmCoordinatedResetCleanedAsync(rejoined, grant.ResetId, batch.BatchId));

        if (expectedInstruction == "StopPurchase") await StopPurchase(h, owner, code, uid);
        else if (expectedInstruction == "StartRound")
        {
            foreach (var peer in holders.Skip(1)) await Sync(h, clients[peer], new(code, true, true, 1));
            await Sync(h, owner, new(code, true, true, 1, "A"));
        }
        else Assert.True((await Manual(h, owner, new(code, [uid], RunWaitingTask: true))).Accepted);
        if (expectedInstruction is "WaitingTask" or "StartRound")
        {
            Assert.True((await Command<ControlRoomResult>(h, rejoined, "control.reportOnlineEvent",
                new { roomCode = code, generation = 1, isOnlineReady = true })).Success);
            var acks = (await Poll()).Instructions.Where(i => i.Kind == "ManualOnline").Select(i => i.Id).ToArray();
            await Sync(h, rejoined, new(code, true, true, 1, "A", Acknowledged: acks));
        }
        var pending = Assert.Single((await Poll()).Instructions);
        Assert.Equal(expectedInstruction, pending.Kind);
        var repairId = "reset_cleanup_" + Guid.NewGuid().ToString("N");
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.ResetCoordinatedBatchAsync(owner,
            repairId, [uid], batch.Generation, batch.BatchId));
        var mismatch = await h.Ops.ResetCoordinatedBatchAsync(rejoined, repairId, [uid], batch.Generation + 1, batch.BatchId);
        Assert.Equal("stale_reset", mismatch.Reason);
        if (expectedInstruction == "ManualOnline")
        {
            // 模拟原回执被挤出、第一次补报响应丢失。下一次补报不应在签发时就被淘汰。
            var cache = Assert.IsType<Dictionary<string, CoordinatedBatchResetResult>>(typeof(RoomOperations)
                .GetField("_processedResetResults", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(h.Ops));
            for (var i = cache.Count; i < 1024; i++) cache.Add("old-" + i, new());
            Assert.True((await h.Ops.ResetCoordinatedBatchAsync(rejoined, "reset_cleanup_lost", [uid], batch.Generation, batch.BatchId)).Found);
        }
        var repair = await Command<CoordinatedBatchResetResult>(h, rejoined, GatewayProtocol.Names.ControlBatchReset,
            new { resetId = repairId, targetUids = new[] { uid }, expectedGeneration = batch.Generation, expectedBatchId = batch.BatchId });
        Assert.True(repair.Found);
        Assert.False(h.Ops.CurrentCoordinatedBatch(owner)!.CleanupComplete);
        Assert.Equal(pending.Id, Assert.Single((await Poll()).Instructions).Id);
        await h.Ops.SendRemoteCommandAsync(owner, new RemoteCommand
            { RoomCode = code, Cmd = "reset_state", SenderUid = Uids[0], Target = [uid], CommandId = repairId });
        Assert.Empty(RemoteDeliveries(h, repairId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.ConfirmCoordinatedResetCleanedAsync(owner, repairId, batch.BatchId));
        var cleaned = await Command<CoordinatedBatchSnapshot>(h, rejoined, GatewayProtocol.Names.ControlBatchResetCleaned,
            new { resetId = repairId, batchId = batch.BatchId });
        Assert.True(cleaned.CleanupComplete);
        var late = await h.Ops.ResetCoordinatedBatchAsync(rejoined, "reset_cleanup_after_terminal", [uid], batch.Generation, batch.BatchId);
        Assert.False(late.Found);
        Assert.Equal(cleaned.Revision, h.Ops.CurrentCoordinatedBatch(owner)!.Revision);
        Assert.Equal(pending.Id, Assert.Single((await Poll()).Instructions).Id);
        if (expectedInstruction is "WaitingTask" or "StartRound")
            Assert.True(h.RoomManager.GetControlRoomPlayers("CTRL_" + code).Single(p => p.PlayerUid == uid).OnlineReady);
    }

    [Fact]
    public async Task PurchaseResetWithoutInMemoryGrantUsesSyncAndStaysRevokedAfterStop()
    {
        var root = Path.Combine(Path.GetTempPath(), "purchase-reset-restart-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (h, code, clients) = await Room(auth: new ControlRoomAuth(root), roomType: ControlRoomType.Purchase);
            var owner = clients[Uids[0]];
            var uid = Uids[4];
            var member = clients[uid];
            await Sync(h, owner, new(code, true, false, 0, Settings: new(Uids.Skip(4).ToList())));
            var grant = await h.Ops.ResetCoordinatedBatchAsync(owner, "persisted-reset", [uid]);

            var restarted = new GatewayTestHarness(controlRoomAuth: new ControlRoomAuth(root));
            foreach (var target in new[] { Uids[0], uid })
            {
                await restarted.Dispatcher.DispatchAsync(clients[target], GatewayTestHarness.HelloEnvelope());
                await JoinExecutor(restarted, code, clients[target], target);
            }
            var legacyReset = new RemoteCommand
            {
                RoomCode = code, Cmd = "reset_state", SenderUid = Uids[0], Target = [uid], CommandId = grant.ResetId
            };
            Task<PurchaseSyncReply> Poll() => Sync(restarted, member, new(code, true, false, 0));
            await restarted.Ops.SendRemoteCommandAsync(owner, legacyReset);
            Assert.Empty(RemoteDeliveries(restarted, grant.ResetId));
            var pending = Assert.Single((await Poll()).Instructions, i => i.Kind == "ResetLocal");
            Assert.Equal(grant.ResetId, pending.Id);

            await StopPurchase(restarted, owner, code, uid);
            await restarted.Ops.SendRemoteCommandAsync(owner, legacyReset);
            Assert.Empty(RemoteDeliveries(restarted, grant.ResetId));
            var stop = Assert.Single((await Poll()).Instructions);
            Assert.Equal("StopPurchase", stop.Kind);
            Assert.Equal(grant.ResetId, stop.SupersededResetId);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ResetBeforeBatchDoesNotCompareFreshReplacementIntentToOldExecutorCounter()
    {
        var (h, code, clients) = await Room();
        var holders = Uids.Skip(4).ToList();
        var uid = holders[0];
        foreach (var member in holders)
            await Sync(h, clients[member], new(code, true, true, 99, Settings: new(holders)));
        await StopPurchase(h, clients[Uids[0]], code, uid);
        await Command<CoordinatedBatchResetResult>(h, clients[Uids[0]], GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "reset-holder-before-batch", targetUids = new[] { uid } });
        await h.Ops.HandleDisconnectAsync(clients[uid], null);
        var replacement = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(replacement, GatewayTestHarness.HelloEnvelope());
        await JoinExecutor(h, code, replacement, uid);
        var beforeReceipt = await Sync(h, replacement, new(code, true, true, 1));
        var pending = Assert.Single(beforeReceipt.Instructions, i => i.Kind == "ResetLocal");
        var waiting = await Sync(h, clients[Uids[0]], new(code, true, true, 1, "A"));
        Assert.Null(waiting.View!.CurrentRoundId);
        await Sync(h, replacement, new(code, true, false, 0, Acknowledged: [pending.Id]));
        Assert.True((await Command<ControlRoomResult>(h, replacement, "control.reportOnlineEvent",
            new { roomCode = code, generation = 1, isOnlineReady = true })).Success);
        var assigned = await Sync(h, replacement, new(code, true, true, 1));
        Assert.Equal(Uids[0], assigned.View!.CurrentHostUid);
        Assert.Equal("StartRound", Assert.Single(assigned.Instructions).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetAfterReattachChecksTheSourceOfAnEqualPurchaseGeneration(bool sameExecutor)
    {
        var (h, code, clients) = await Room();
        var holders = Uids.Skip(4).ToList();
        var uid = holders[0];
        foreach (var member in holders)
            await Sync(h, clients[member], new(code, true, true, 1, Settings: new(holders)));
        await h.Ops.HandleDisconnectAsync(clients[uid], null);
        var rejoined = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(rejoined, GatewayTestHarness.HelloEnvelope());
        await JoinExecutor(h, code, rejoined, uid, clientInstanceId: sameExecutor ? clients[uid].ConnectionId : rejoined.ConnectionId);
        var host = clients[Uids[0]];
        var reset = await h.Ops.ResetCoordinatedBatchAsync(host, "reset-after-reattach", [uid]);
        Assert.Null((await Sync(h, host, new(code, true, true, 1, "A"))).View!.CurrentRoundId);
        var beforeReceipt = await Sync(h, rejoined, new(code, true, true, 1, Acknowledged: [reset.ResetId]));
        Assert.Empty(beforeReceipt.Instructions);
        async Task<PurchaseSyncReply> Register(int generation)
        {
            Assert.True((await Command<ControlRoomResult>(h, rejoined, "control.reportOnlineEvent",
                new { roomCode = code, generation, isOnlineReady = true })).Success);
            return await Sync(h, rejoined, new(code, true, true, generation));
        }
        var assigned = await Register(1);
        if (sameExecutor)
        {
            Assert.Null(assigned.View!.CurrentRoundId);
            Assert.Empty(assigned.Instructions);
            assigned = await Register(2);
        }
        Assert.Equal(Uids[0], assigned.View!.CurrentHostUid);
        Assert.Equal("StartRound", Assert.Single(assigned.Instructions).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualPriorityKeepsRejoinedGenerationUntilCurrentStop(bool acknowledgeManual)
    {
        var (h, code, clients) = await Room();
        var a = Uids[0];
        var b = Uids[1];
        var c = Uids[2];
        var holders = Uids.Skip(4).ToArray();
        foreach (var holder in holders) await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(holders.ToList())));
        var first = await Sync(h, clients[a], new(code, true, true, 1, "A"));
        var other = Assert.Single((await Sync(h, clients[c], new(code, true, true, 1, "A"))).Instructions);
        Task<PurchaseSyncReply> Poll(int generation, bool ready = true, string bulk = "A", string[]? ack = null) =>
            Sync(h, clients[b], new(code, true, ready, generation, bulk, Acknowledged: ack));
        Task<ControlRoomResult> Online(int generation, bool ready = true) => Command<ControlRoomResult>(h, clients[b],
            "control.reportOnlineEvent", new { roomCode = code, generation, isOnlineReady = ready });
        PurchaseMemberView Main(PurchaseSyncReply reply) => reply.View!.Members.Single(m => m.Uid == b);
        await Poll(37);
        Assert.True((await Online(37)).Success);
        Assert.Equal("Cancelled", Main(await Poll(37, false)).State);
        await Command<CoordinatedBatchResetResult>(h, clients[a], GatewayProtocol.Names.ControlBatchReset,
            new { resetId = "reset-before-priority", targetUids = new[] { b } });
        var awaitingReset = await Poll(38);
        Assert.Equal("idle", Main(awaitingReset).State);
        var reset = Assert.Single(awaitingReset.Instructions);
        Assert.Equal("ResetLocal", reset.Kind);
        await Poll(37, false, ack: [reset.Id]);
        Assert.True((await Online(38)).Success);
        Assert.Equal("WaitingTask", Assert.Single((await Poll(38)).Instructions).Kind);
        Assert.True((await Manual(h, clients[a], new(code, [b]))).Accepted);
        var manual = Assert.Single((await Poll(38)).Instructions);
        Assert.Equal("ManualOnline", manual.Kind);
        if (acknowledgeManual) await Poll(38, ack: [manual.Id]);

        var late = await Poll(37, bulk: "B");
        var withdrawn = await Poll(37, false);
        Assert.Equal("Waiting", Main(withdrawn).State);
        Assert.Equal("A", Main(late).Wholesale);
        if (!acknowledgeManual) Assert.True((await Online(38, false)).Success);
        var stopped = await Poll(38, false);
        Assert.Equal("Cancelled", Main(stopped).State);
        Assert.Empty(stopped.Instructions);
        Assert.Equal(first.View!.CurrentRoundId, stopped.View!.CurrentRoundId);
        Assert.Equal(other.Id, Assert.Single((await Sync(h, clients[c], new(code, true, true, 1, "A"))).Instructions).Id);
    }

    [Fact]
    public async Task AcceptedOnlineWithdrawalCannotCancelALaterManualPurchaseRequest()
    {
        var auth = new ControlRoomAuth();
        var (h, code, clients) = await Room(auth: auth, roomType: ControlRoomType.Purchase);
        var group = "CTRL_" + code;
        var owner = clients[Uids[0]];
        var uid = Uids[1];
        var member = clients[uid];
        await Sync(h, owner, new(code, true, true, 1, "A", Settings: new(Uids.Skip(4).ToList())));
        Task<ControlRoomResult> Online(bool ready) => Command<ControlRoomResult>(h, member, "control.reportOnlineEvent",
            new { roomCode = code, generation = 7, isOnlineReady = ready });
        Assert.True((await Online(true)).Success);
        var registered = await Sync(h, member, new(code, true, true, 7, "A"));
        Assert.Equal("Waiting", registered.View!.Members.Single(m => m.Uid == uid).State);

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var registryGate = typeof(ControlRoomAuth).GetField("_gate", flags)!.GetValue(auth)!;
        var batchGate = typeof(RoomOperations).GetField("_batchGate", flags)!.GetValue(h.Ops)!;
        var request = new PurchaseManualRequest(code, [uid]);
        Task<ControlRoomResult> withdrawal;
        PurchaseManualReply? manual = null;
        lock (registryGate)
        {
            // 暂停房间用途读取，尝试在上线意图已撤回、团购尚未更新时插入后到的人工请求。
            withdrawal = Task.Run(() => Online(false));
            Assert.True(SpinWait.SpinUntil(() => !h.RoomManager.GetControlRoomPlayers(group)
                .Single(p => p.PlayerUid == uid).OnlineReady, TimeSpan.FromSeconds(5)));
            if (Monitor.TryEnter(batchGate, TimeSpan.FromSeconds(1)))
            {
                try { manual = h.Ops.RequestManualArtifactsPurchase(owner, request); }
                finally { Monitor.Exit(batchGate); }
            }
        }
        Assert.True((await withdrawal.WaitAsync(TimeSpan.FromSeconds(5))).Success);
        manual ??= await Manual(h, owner, request);
        Assert.True(manual.Accepted);

        var current = await Sync(h, member, new(code, true, false, 0));
        Assert.Equal("Waiting", current.View!.Members.Single(m => m.Uid == uid).State);
        Assert.Single(current.Instructions.Where(i => i.Kind == "ManualOnline"));
    }

    [Fact]
    public async Task ControlWithdrawalOnlyCancelsItsCurrentPurchaseGeneration()
    {
        var (h, code, clients) = await Room();
        var uid = Uids[1];
        var member = clients[uid];
        await Sync(h, clients[Uids[0]], new(code, true, true, 1, "A", Settings: new(Uids.Skip(4).ToList())));
        Task<ControlRoomResult> Online(int generation, bool ready = true) => Command<ControlRoomResult>(h, member,
            "control.reportOnlineEvent", new { roomCode = code, generation, isOnlineReady = ready });
        async Task<string> Purchase(int generation, bool ready) => (await Sync(h, member,
            new(code, true, ready, generation, "A"))).View!.Members.Single(m => m.Uid == uid).State;
        Assert.True((await Online(7)).Success);
        Assert.Equal("Waiting", await Purchase(7, true));
        Assert.Equal("Waiting", await Purchase(8, true)); // 团购先登记，控制通道尚未登记第 8 代。

        Assert.True((await Online(7, false)).Success); // 只接受撤回控制通道的旧意图。
        Assert.Equal("Waiting", await Purchase(7, false));
        Assert.True((await Online(8)).Success);
        Assert.True((await Online(8, false)).Success);
        Assert.Equal("Cancelled", await Purchase(0, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopOrResetBetweenLastPurchaseSyncAndAutomaticDepartureDoesNotBlockManualDeparture(bool reset)
    {
        var (h, code, clients) = await Room();
        var uid = Uids[0];
        var holders = Uids.Skip(4).ToArray();
        var completed = await Sync(h, clients[uid], new(code, true, true, 8, "B", Settings: new(holders.ToList())));
        var completion = Assert.Single(completed.Instructions.Where(i => i.Kind == "CompletionAction"));
        await Sync(h, clients[uid], new(code, true, false, 8, Acknowledged: [completion.Id]));
        if (reset) await h.Ops.ResetCoordinatedBatchAsync(clients[Uids[1]], "reset-before-departure", [uid]);
        else await StopPurchase(h, clients[Uids[1]], code, uid);
        var automatic = await Command<ControlRoomLeaveResult>(h, clients[uid], "control.leaveRoom",
            new { roomCode = code, bgiPrioritySwitch = true, purchaseCompletionGeneration = 8 });
        Assert.False(automatic.Success);
        Assert.True(automatic.PurchaseCompletionStopped);
        Assert.Contains((await Sync(h, clients[uid], new(code, true, false, 0))).Instructions,
            i => i.Kind == (reset ? "ResetLocal" : "StopPurchase"));
        var manual = await Command<ControlRoomLeaveResult>(h, clients[uid], "control.leaveRoom",
            new { roomCode = code, withdrawOnlineIntent = true, bgiPrioritySwitch = true });
        Assert.True(manual.Success);
    }

    [Fact]
    public async Task ManualDepartureRetriesWhileActualHolderReleaseIsMissingButDoesNotWaitForTheOtherHolders()
    {
        var (h, code, clients) = await Room();
        var main = Uids[0];
        var holders = Uids.Skip(4).ToArray();
        var holder = holders[0];
        foreach (var uid in holders) await Sync(h, clients[uid], new(code, true, true, 1, Settings: new(holders.ToList())));
        var start = Assert.Single((await Sync(h, clients[main], new(code, true, true, 1, "A")))
            .Instructions.Where(i => i.Kind == "StartRound"));
        await Sync(h, clients[main], new(code, true, true, 1, Events: [new(start.RoundId, "report", new(PurchasePhase.HostReady))]));
        var holderStart = Assert.Single((await Sync(h, clients[holder], new(code, true, true, 1)))
            .Instructions.Where(i => i.Kind == "StartRound"));
        await Sync(h, clients[holder], new(code, true, true, 1, Acknowledged: [holderStart.Id],
            Events: [new(start.RoundId, "report", new(PurchasePhase.Positioned, Seat: 2), StartInstructionId: holderStart.Id)]));
        // 旧撤回已确认送达，显式切房仍需可恢复的原派工和独立退队证据。
        var stopped = await Sync(h, clients[holder], new(code, true, false, 1));
        var oldRelease = Assert.Single(stopped.Instructions.Where(i => i.Kind == "EndRound"));
        await Sync(h, clients[holder], new(code, true, false, 0, Acknowledged: [oldRelease.Id]));
        Task<ControlRoomLeaveResult> Leave() => Command<ControlRoomLeaveResult>(h, clients[holder], "control.leaveRoom",
            new { roomCode = code, withdrawOnlineIntent = true, bgiPrioritySwitch = true });

        // The first pre-leave release report was lost. The original authenticated connection must remain usable.
        var waiting = await Leave();
        Assert.False(waiting.Success);
        Assert.True(waiting.Busy);
        var current = await Sync(h, clients[holder], new(code, true, false, 0));
        Assert.Equal(start.RoundId, current.View!.CurrentRoundId);
        Assert.False(current.View.Members.Single(m => m.Uid == holder).ReleaseConfirmed);
        var restored = Assert.Single(current.Instructions.Where(i => i.Kind == "EndRound"));
        Assert.NotEqual(oldRelease.Id, restored.Id);
        Assert.Equal(holder, restored.Context?.LocalUid);
        Assert.Equal(holderStart.Id, restored.SupersededStartInstructionId);
        var released = await Sync(h, clients[holder], new(code, true, false, 0, Events:
        [
            new(start.RoundId, "report", new(PurchasePhase.Released), StartInstructionId: holderStart.Id),
            new(start.RoundId, "groupCancelled", StartInstructionId: holderStart.Id)
        ]));
        Assert.True(released.View!.Members.Single(m => m.Uid == holder).ReleaseConfirmed);
        Assert.True((await Leave()).Success);
        // The original batch need not end before the matching holder can leave the control room.
        var after = await Sync(h, clients[main], new(code, true, true, 1));
        Assert.Equal(start.RoundId, after.View!.CurrentRoundId);
    }

    [Fact]
    public async Task UnsavedManualOnlineReceiptAllowsRegistrationWithoutConsumingTheOriginalInstruction()
    {
        var (h, code, clients) = await Room();
        var a = Uids[0];
        var b = Uids[1];
        var holders = Uids.Skip(4).ToArray();
        foreach (var holder in holders) await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(holders.ToList())));
        await Sync(h, clients[a], new(code, true, true, 1, "A"));
        Assert.True((await Manual(h, clients[a], new(code, [b], RunWaitingTask: true))).Accepted);
        var manual = Assert.Single((await Sync(h, clients[b], new(code, true, false, 0))).Instructions.Where(i => i.Kind == "ManualOnline"));
        Task<PurchaseSyncReply> Poll(string id) => Sync(h, clients[b], new(code, true, true, 2, "A", LiveManualOnlineAcknowledged: [id]));
        Assert.DoesNotContain((await Poll(manual.Id)).Instructions, i => i.Kind == "WaitingTask");
        Assert.True((await Command<ControlRoomResult>(h, clients[b], "control.reportOnlineEvent",
            new { roomCode = code, generation = 2, isOnlineReady = true })).Success);
        Assert.DoesNotContain((await Poll("old-manual")).Instructions, i => i.Kind == "WaitingTask");
        var pending = await Poll(manual.Id);
        Assert.Contains(pending.Instructions, i => i.Kind == "WaitingTask");
        Assert.Contains(pending.Instructions, i => i.Id == manual.Id);
        var saved = await Sync(h, clients[b], new(code, true, true, 2, "A", Acknowledged: [manual.Id]));
        Assert.DoesNotContain(saved.Instructions, i => i.Id == manual.Id);
    }

    [Fact]
    public async Task ManualStopWithdrawsPendingNotificationWithoutDiscardingOtherRequests()
    {
        var (h, code, clients) = await Room();
        var monitor = await JoinMonitor(h, code);
        await Sync(h, clients[Uids[0]], new(code, true, false, 0, Settings: new(Uids.Skip(4).ToList())));
        Assert.True((await Manual(h, monitor, new(code, [Uids[0], Uids[1]]))).Accepted);
        var previous = Assert.Single((await Sync(h, clients[Uids[0]], new(code, true, false, 0))).Instructions);
        await StopPurchase(h, monitor, code, Uids[0]);
        var stopped = await Sync(h, clients[Uids[0]], new(code, true, false, 0));
        Assert.Equal("Cancelled", stopped.View!.Members.Single(m => m.Uid == Uids[0]).State);
        var stop = Assert.Single(stopped.Instructions);
        Assert.Equal("StopPurchase", stop.Kind);
        Assert.Null(stop.OnlineGeneration);
        Assert.Single((await Sync(h, clients[Uids[1]], new(code, true, false, 0))).Instructions.Where(i => i.Kind == "ManualOnline"));
        Assert.True((await Manual(h, monitor, new(code, [Uids[0]]))).Accepted);
        var replacement = await Sync(h, clients[Uids[0]], new(code, true, false, 0));
        Assert.Equal(new[] { "StopPurchase", "ManualOnline" }, replacement.Instructions.Select(i => i.Kind));
        var fresh = Assert.Single((await Sync(h, clients[Uids[0]], new(code, true, false, 0, Acknowledged: [previous.Id, stop.Id]))).Instructions);
        Assert.Equal("ManualOnline", fresh.Kind);
        Assert.NotEqual(previous.Id, fresh.Id);
    }

    [Fact]
    public async Task PurchaseStopAtTheSameOnlineGenerationUsesServerTimeAndSupersedesOnlyItsCurrentReset()
    {
        var clock = new Clock();
        var (h, code, clients) = await Room(roomType: ControlRoomType.Purchase, controlTimeProvider: clock);
        var owner = clients[Uids[0]];
        var uid = Uids[1];
        var member = clients[uid];
        await Sync(h, owner, new(code, true, false, 0, Settings: new(Uids.Skip(4).ToList())));
        Assert.True((await Command<ControlRoomResult>(h, member, "control.reportOnlineEvent",
            new { roomCode = code, generation = 8, isOnlineReady = true })).Success);
        await Sync(h, member, new(code, true, true, 8, "A"));

        async Task<RemoteCommand> SendStop(string commandId)
        {
            await h.Ops.SendRemoteCommandAsync(owner, new RemoteCommand
            {
                RoomCode = code, Cmd = "stop", CommandId = commandId, SenderUid = Uids[0], Target = [uid],
                Params = new()
                {
                    ["stopScope"] = "all", ["purchaseStopGeneration"] = 100,
                    ["purchaseStopRequestedAtUtc"] = clock.Now.AddHours(1), ["supersededPurchaseResetId"] = "client-supplied"
                }
            });
            return Assert.Single(RemoteDeliveries(h, commandId));
        }

        var earlyParams = (await SendStop("stop-before-reset")).Params!;
        var earlyTime = Assert.IsType<JsonElement>(earlyParams["purchaseStopRequestedAtUtc"]).GetDateTimeOffset();
        Assert.Equal(clock.Now, earlyTime);
        Assert.Equal(8, Assert.IsType<JsonElement>(earlyParams["purchaseStopGeneration"]).GetInt32());
        Assert.False(earlyParams.ContainsKey("supersededPurchaseResetId"));
        clock.Now = clock.Now.AddSeconds(1);
        var grant = await h.Ops.ResetCoordinatedBatchAsync(owner, "reset-between-stops", [uid]);
        var reset = Assert.Single((await Sync(h, member, new(code, true, false, 8))).Instructions, i => i.Kind == "ResetLocal");
        Assert.Equal(clock.Now, reset.RequestedAtUtc);
        Assert.True(earlyTime < reset.RequestedAtUtc);

        clock.Now = clock.Now.AddSeconds(1);
        var currentParams = (await SendStop("stop-after-reset")).Params!;
        var current = await Sync(h, member, new(code, true, false, 8));
        var stop = Assert.Single(current.Instructions, i => i.Kind == "StopPurchase");
        Assert.DoesNotContain(current.Instructions, i => i.Kind == "ResetLocal");
        Assert.Equal(8, stop.OnlineGeneration);
        Assert.Equal(clock.Now, stop.RequestedAtUtc);
        Assert.Equal(grant.ResetId, stop.SupersededResetId);
        Assert.Equal(stop.OnlineGeneration, Assert.IsType<JsonElement>(currentParams["purchaseStopGeneration"]).GetInt32());
        Assert.Equal(stop.RequestedAtUtc, Assert.IsType<JsonElement>(currentParams["purchaseStopRequestedAtUtc"]).GetDateTimeOffset());
        Assert.Equal(stop.SupersededResetId, currentParams["supersededPurchaseResetId"].ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopRevokesOfflineSettledCompletionAcrossRestartAndNewBatch(bool all)
    {
        var root = Path.Combine(Path.GetTempPath(), "purchase-stop-" + Guid.NewGuid().ToString("N"));
        try
        {
            var auth = new ControlRoomAuth(root);
            var (h, code, clients) = await Room(auth: auth);
            var group = "CTRL_" + code;
            var monitor = await JoinMonitor(h, code);
            var a = Uids[0];
            var b = Uids[1];
            var holder = Uids[4];
            await Sync(h, clients[holder], new(code, true, true, 4, Settings: new(Uids.Skip(4).ToList())));
            foreach (var main in Uids.Take(4)) await Sync(h, clients[main], new(code, true, true, 8, "B"));
            var completed = await Sync(h, clients[b], new(code, true, true, 8));
            Assert.True(completed.View!.Ended);
            Assert.Contains(completed.Instructions, i => i.Kind == "CompletionAction");
            h.RoomManager.RemoveFromControlRoom(group, clients[b].ConnectionId);
            h.RoomManager.RemoveFromControlRoom(group, clients[holder].ConnectionId);
            await StopPurchase(h, monitor, code, all ? "*" : b);

            var reloadedAuth = new ControlRoomAuth(root);
            var persisted = reloadedAuth.ReadPurchaseState(code)!;
            var stop = Assert.Single(persisted.Instructions[b].Where(i => i.Kind == "StopPurchase"));
            Assert.Equal(8, stop.OnlineGeneration);
            Assert.DoesNotContain(persisted.Instructions[b], i => i.Kind == "CompletionAction");
            Assert.Equal(!all, persisted.Instructions[holder].Any(i => i.Kind == "CompletionAction"));
            if (all)
            {
                Assert.Equal(4, Assert.Single(persisted.Instructions[holder].Where(i => i.Kind == "StopPurchase")).OnlineGeneration);
                Assert.Null(Assert.Single(persisted.Instructions[Uids[5]].Where(i => i.Kind == "StopPurchase")).OnlineGeneration);
            }
            else Assert.DoesNotContain(persisted.Instructions[holder], i => i.Kind == "StopPurchase");

            var restarted = new GatewayTestHarness(controlRoomAuth: reloadedAuth);
            foreach (var uid in new[] { a, b })
            {
                var ctx = clients[uid] = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
                await restarted.Dispatcher.DispatchAsync(ctx, GatewayTestHarness.HelloEnvelope());
                await JoinExecutor(restarted, code, ctx, uid);
            }
            var next = await Sync(restarted, clients[a], new(code, true, true, 9, "A",
                Acknowledged: persisted.Instructions[a].Where(i => i.Kind != "StopPurchase").Select(i => i.Id).ToArray()));
            Assert.NotEqual(completed.View.BatchId, next.View!.BatchId);
            Assert.Contains(next.Instructions, i => i.Kind == "WaitingTask");
            var reconnected = await Sync(restarted, clients[b], new(code, true, true, 8));
            Assert.Equal(stop, Assert.Single(reconnected.Instructions));
            var afterAck = await Sync(restarted, clients[b], new(code, true, false, 8, Acknowledged: [stop.Id]));
            Assert.Empty(afterAck.Instructions);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task StopOfUnacknowledgedHostDispatchCanSettleBeforeNewOnlineRegistration()
    {
        var (h, code, clients) = await Room();
        var a = Uids[0];
        var b = Uids[1];
        var holders = Uids.Skip(4).ToList();
        foreach (var holder in holders) await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(holders)));
        var opened = await Sync(h, clients[a], new(code, true, true, 37, "A"));
        var start = Assert.Single(opened.Instructions);
        var waiting = Assert.Single((await Sync(h, clients[b], new(code, true, true, 1, "A"))).Instructions);
        Assert.True((await Manual(h, clients[b], new(code, [a]))).Accepted);
        await StopPurchase(h, clients[b], code, a);

        var stopped = await Sync(h, clients[a], new(code, true, true, 37, Acknowledged: [start.Id]));
        var stop = Assert.Single(stopped.Instructions.Where(i => i.Kind == "StopPurchase"));
        Assert.Equal(37, stop.OnlineGeneration);
        Assert.Equal(start.RoundId, stop.RoundId);
        Assert.Equal(a, stop.Context!.LocalUid);
        Assert.DoesNotContain(stopped.Instructions, i => i.Kind is "StartRound" or "PrioritizeRound" or "CompletionAction");
        Assert.Equal(waiting, Assert.Single((await Sync(h, clients[b], new(code, true, true, 1))).Instructions));

        Assert.True((await Command<ControlRoomResult>(h, clients[a], "control.reportOnlineEvent",
            new { roomCode = code, generation = 38, isOnlineReady = true })).Success);
        await Sync(h, clients[a], new(code, true, true, 38, "A"));
        var settled = await Sync(h, clients[a], new(code, true, true, 38, "A",
            Events: [new(stop.RoundId, "groupCancelled")], Acknowledged: stopped.Instructions.Select(i => i.Id).ToArray()));
        Assert.Equal("Cancelled", settled.View!.Members.Single(m => m.Uid == a).State);
        await Sync(h, clients[a], new(code, true, true, 38, "A"));
        foreach (var holder in holders)
            await Sync(h, clients[holder], new(code, true, true, 1, Events: [new(stop.RoundId, "groupNotStarted")]));
        var resumed = await Sync(h, clients[a], new(code, true, true, 38, "A"));
        var next = Assert.Single(resumed.Instructions.Where(i => i.Kind == "StartRound"));
        Assert.NotEqual(stop.RoundId, next.RoundId);
        await Sync(h, clients[a], new(code, true, true, 37, "B")); // 旧代次不能倒写新报名的围栏。
        var late = await Sync(h, clients[a], new(code, true, false, 37, Acknowledged: [stop.Id]));
        Assert.Equal(next.Id, Assert.Single(late.Instructions.Where(i => i.Kind == "StartRound")).Id);
        Assert.Equal(next.RoundId, late.View!.CurrentRoundId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedHoldersCanRegisterBeforeNextMainUnlessStopped(bool stopped)
    {
        var (h, code, clients) = await Room();
        var holders = Uids.Skip(4).ToArray();
        Task<ControlRoomResult> Report(string uid, int generation) => Command<ControlRoomResult>(h, clients[uid],
            "control.reportOnlineEvent", new { roomCode = code, generation, isOnlineReady = true });
        Task<PurchaseSyncReply> Poll(string uid, int generation, bool online, string[]? ack = null) =>
            Sync(h, clients[uid], new(code, true, online, generation, Acknowledged: ack, AutomaticHolderOnline: online, RecoveryVersion: 1));
        await Sync(h, clients[holders[0]], new(code, true, false, 0, Settings: new([.. holders])));
        foreach (var uid in holders)
        {
            Assert.True((await Report(uid, 1)).Success);
            Assert.True((await Poll(uid, 1, true)).Registration!.Registered);
        }
        foreach (var uid in Uids.Take(4))
        {
            Assert.True((await Report(uid, 1)).Success);
            await Sync(h, clients[uid], new(code, true, true, 1, "B", RecoveryVersion: 1));
        }
        var ended = (await Poll(holders[0], 1, true)).View!;
        Assert.True(ended.Ended);
        foreach (var uid in holders)
        {
            var pending = await Poll(uid, 1, true);
            Assert.Contains(pending.Instructions, i => i.Kind == "CompletionAction");
            var ack = pending.Instructions.Select(i => i.Id).ToArray();
            await Poll(uid, 1, false, ack);
            await Poll(uid, 1, false, ack); // 首次回执丢失，旧代次重传不能变成人工撤回。
            if (stopped && uid == holders[0]) await StopPurchase(h, clients[Uids[0]], code, uid);
            Assert.True((await Report(uid, 2)).Success);
            var next = await Poll(uid, 2, true);
            Assert.Equal(!stopped || uid != holders[0], next.Registration!.Registered);
            Assert.Equal(ended.BatchId, next.View!.BatchId);
            Assert.True(next.View.Ended);
            Assert.DoesNotContain(next.Instructions, i => i.Kind == "StartRound");
            Assert.Equal(next.Registration.Registered, (await Poll(uid, 2, true)).Registration!.Registered);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewAutomaticBatchKeepsUnacknowledgedCompletionsUntilHoldersRejoin(bool holdersStillOnline)
    {
        var (h, code, clients) = await Room();
        var a = Uids[0];
        var b = Uids[1];
        var holders = Uids.Skip(4).ToArray();
        Task<PurchaseSyncReply> Poll(string uid, int generation, bool ready = true, string route = "A", string[]? ack = null) =>
            Sync(h, clients[uid], new(code, true, ready, generation, route, Acknowledged: ack));
        static PurchaseInstruction Completion(PurchaseSyncReply reply) => Assert.Single(reply.Instructions.Where(i => i.Kind == "CompletionAction"));
        foreach (var holder in holders)
        {
            await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(holders.ToList())));
            if (holdersStillOnline)
                Assert.True((await Command<ControlRoomResult>(h, clients[holder], "control.reportOnlineEvent",
                    new { roomCode = code, generation = 1, isOnlineReady = true })).Success);
        }
        foreach (var main in Uids.Take(4)) await Poll(main, 1, route: "B");
        var ended = await Poll(a, 1);
        Assert.True(ended.View!.Ended);
        var previous = Completion(await Poll(b, 1));
        var holderCompletion = Completion(await Poll(holders[0], 1));
        await Poll(a, 1, false, ack: ended.Instructions.Select(i => i.Id).ToArray());

        var next = await Poll(a, 2);
        Assert.NotEqual(ended.View.BatchId, next.View!.BatchId);
        Assert.Null(next.View.CurrentRoundId);
        Assert.Equal("WaitingTask", Assert.Single(next.Instructions).Kind);
        Assert.Equal(previous, Completion(await Poll(b, 1)));
        Assert.Equal(previous, Completion(await Poll(b, 1)));
        Assert.DoesNotContain((await Poll(b, 1, false, ack: [previous.Id])).Instructions, i => i.Kind == "CompletionAction");
        Assert.Equal("SkippedWholesaleB", (await Poll(b, 2, route: "B")).View!.Members.Single(m => m.Uid == b).State);
        foreach (var holder in holders)
        {
            var old = await Poll(holder, 1);
            Assert.Null(old.View!.CurrentRoundId);
            Assert.Equal(ended.View.BatchId, Completion(old).RoundId);
            if (holder == holders[0]) Assert.Equal(holderCompletion, Completion(old));
            var ack = await Poll(holder, 1, false, ack: old.Instructions.Select(i => i.Id).ToArray());
            Assert.Empty(ack.Instructions);
            Assert.Null(ack.View!.CurrentRoundId);
            await Poll(holder, 2);
        }
        var started = await Poll(a, 2);
        var start = Assert.Single(started.Instructions);
        Assert.Equal("StartRound", start.Kind);
        Assert.Equal(next.View.BatchId + ":1", start.RoundId);
        Assert.Equal(start.Id, Assert.Single((await Poll(a, 2)).Instructions).Id);
    }

    [Fact]
    public async Task ConsecutiveWholesaleBOnlyBatchesDoNotQueueTwoCompletionsForAnUnreturnedHolder()
    {
        var (h, code, clients) = await Room();
        var holder = Uids[4];
        await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(Uids.Skip(4).ToList())));
        async Task<PurchaseSyncReply> SkipBatch(int generation)
        {
            foreach (var main in Uids.Take(4))
            {
                var skipped = await Sync(h, clients[main], new(code, true, true, generation, "B"));
                await Sync(h, clients[main], new(code, true, false, generation, Acknowledged: skipped.Instructions.Select(i => i.Id).ToArray()));
            }
            var reply = await Sync(h, clients[holder], new(code, true, true, 1));
            Assert.True(reply.View!.Ended);
            return reply;
        }
        static PurchaseInstruction Completion(PurchaseSyncReply reply) => Assert.Single(reply.Instructions.Where(i => i.Kind == "CompletionAction"));
        var first = Completion(await SkipBatch(1));
        Assert.Equal(first, Completion(await SkipBatch(2)));
        await StopPurchase(h, clients[Uids[0]], code, holder);
        var stopped = await SkipBatch(3);
        Assert.Contains(stopped.Instructions, i => i.Kind == "StopPurchase");
        Assert.DoesNotContain(stopped.Instructions, i => i.Kind == "CompletionAction");
    }

    [Fact]
    public async Task ActiveRoundKeepsActualRolesWhenSharedRoleConfigurationChanges()
    {
        var (h, code, clients) = await Room();
        var monitor = await JoinMonitor(h, code);
        var holders = Uids.Skip(4).ToArray();
        foreach (var holder in holders)
            await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(holders.ToList())));
        var host = await Sync(h, clients[Uids[0]], new(code, true, true, 1));
        var round = Assert.Single(host.Instructions.Where(i => i.Kind == "StartRound")).RoundId;
        var edited = new PurchaseRoomSettings([Uids[3], holders[1], holders[2]]);
        var monitorView = await Sync(h, monitor, new(code, false, false, 0, Settings: edited));
        var executorView = await Sync(h, clients[Uids[0]], new(code, true, true, 1));
        Assert.Equal(edited.HolderUids, monitorView.Settings!.HolderUids);
        Assert.Equal(holders, monitorView.View!.Members.Where(m => m.Role == "holder").Select(m => m.Uid));
        Assert.Equal(monitorView.View.Members.ToArray(), executorView.View!.Members.ToArray());
        Assert.Equal(round, executorView.View.CurrentRoundId);
        Assert.Equal(holders, Assert.Single(executorView.Rounds).Snapshot.Members.Select(m => m.Uid));
    }

    [Fact]
    public async Task RoomGameNicknamesPersistAndUseAuthenticatedRosterEdits()
    {
        var root = Path.Combine(Path.GetTempPath(), "purchase-nicknames-" + Guid.NewGuid().ToString("N"));
        try
        {
            var auth = new ControlRoomAuth(root);
            var (h, code, clients) = await Room(new() { [Uids[0]] = "主号原名", [Uids[4]] = "小号原名" }, auth);
            auth.RememberMemberName(code, Uids[4], "机器备注");
            var editor = clients[Uids[1]];
            async Task<RoomOperations.RoomRegistrationView> Read()
            {
                var reply = await h.Dispatcher.QueryAsync(editor, new GatewayEnvelope
                {
                    Name = "control.roomMemberGet", Type = GatewayProtocol.MessageTypes.Query, RequestId = Guid.NewGuid().ToString("N"),
                    Payload = GatewayEnvelope.ToPayload(new { roomCode = code, playerUid = Uids[1], password = Password })
                });
                Assert.Null(GatewayTestHarness.ErrorCode(reply));
                Assert.True(reply.Payload!["success"]!.GetValue<bool>());
                return reply.Payload!["room"]!.Deserialize<RoomOperations.RoomRegistrationView>(GatewayJson.Options)!;
            }
            Task<ControlRoomManagementResult> Save(Dictionary<string, string> gameNicknames, string uid, string password) =>
                Command<ControlRoomManagementResult>(h, editor, "control.roomMemberNicknames", new { roomCode = code, playerUid = uid, password, gameNicknames });
            var initial = await Read();
            Assert.Equal("小号原名", initial.GameNicknames![Uids[4]]);
            Assert.False((await Save(new() { [Uids[4]] = "错误" }, Uids[1], "wrong")).Success);
            Assert.False((await Save(new() { [Uids[4]] = "错误" }, "99999", Password)).Success);
            Assert.False((await Save(new() { ["99999"] = "名单外" }, Uids[1], Password)).Success);
            Assert.True((await Save(new() { [Uids[4]] = "小号新名", [Uids[5]] = "另一位小号" }, Uids[1], Password)).Success);
            Assert.True((await Save(new() { [Uids[0]] = "" }, Uids[1], Password)).Success);
            var saved = (await Read()).GameNicknames!;
            Assert.False(saved.ContainsKey(Uids[0]));
            Assert.Equal("小号新名", saved[Uids[4]]);
            Assert.Equal("另一位小号", saved[Uids[5]]);
            Assert.Equal(saved.OrderBy(p => p.Key), new ControlRoomAuth(root).ReadGameNicknames(code).OrderBy(p => p.Key));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("groupCompleted", false)]
    [InlineData("groupCompleted", true)]
    [InlineData("groupFailed", true)]
    public async Task HolderTerminalWithoutWorldExitWaitsForPhysicalEvidenceBeforeReassignment(string terminal, bool hadDrift)
    {
        var (h, code, clients) = await Room();
        var holders = Uids.Skip(4).ToList();
        var host = Uids[0];
        foreach (var holder in holders)
            await Sync(h, clients[holder], new(code, true, true, 1, Settings: new(holders)));
        var started = await Sync(h, clients[host], new(code, true, true, 1, "A"));
        var round = Assert.Single(started.Instructions.Where(i => i.Kind == "StartRound")).RoundId;
        var member = holders[0];
        var initial = await Sync(h, clients[member], new(code, true, true, 1));
        var dispatch = Assert.Single(initial.Instructions.Where(i => i.Kind == "StartRound"));
        await Sync(h, clients[host], new(code, true, true, 1, Events: [new(round, "report", new(PurchasePhase.HostReady))]));
        Task<PurchaseSyncReply> Member(params PurchaseEvent[] events) =>
            Sync(h, clients[member], new(code, true, true, 1, Events: events, Acknowledged: [dispatch.Id]));
        if (hadDrift)
        {
            await Member(new PurchaseEvent(round, "report", new(PurchasePhase.Positioned, 2), StartInstructionId: dispatch.Id));
            await Member(new PurchaseEvent(round, "report", new(PurchasePhase.Positioning, 2), StartInstructionId: dispatch.Id));
        }

        var exited = await Member(new PurchaseEvent(round, terminal, StartInstructionId: dispatch.Id));
        var recovering = exited.View!.Members.Single(m => m.Uid == member);
        Assert.Equal(hadDrift ? "Positioning" : "Recovering", recovering.State);
        Assert.False(recovering.ReleaseConfirmed);
        Assert.DoesNotContain(exited.Instructions, i => i.Kind == "StartRound");

        var recovered = await Member(new(round, "report", new(PurchasePhase.Released), StartInstructionId: dispatch.Id),
            new(round, "groupCancelled", StartInstructionId: dispatch.Id));
        if (hadDrift)
        {
            Assert.DoesNotContain(recovered.Instructions, i => i.Kind == "StartRound");
            Assert.True(recovered.View!.Members.Single(m => m.Uid == member).ReleaseConfirmed);
            Assert.True(Assert.Single(recovered.Rounds).Snapshot.Members.Single(m => m.Uid == member).RegionInvalid);
        }
        else
        {
            var retry = Assert.Single(recovered.Instructions.Where(i => i.Kind == "StartRound"));
            Assert.Equal(round, retry.RoundId);
            Assert.NotEqual(dispatch.Id, retry.Id);
        }
    }

    [Fact]
    public async Task LateAutomaticHolderOnlineCannotOverrideStopWithNoPreviouslyObservedGeneration()
    {
        var (h, code, clients) = await Room();
        var holder = Uids[4];
        await Sync(h, clients[holder], new(code, true, false, 0, Settings: new(Uids.Skip(4).ToList())));
        await StopPurchase(h, clients[Uids[0]], code, holder);
        Assert.True((await Command<ControlRoomResult>(h, clients[holder], "control.reportOnlineEvent",
            new { roomCode = code, generation = 7, isOnlineReady = true })).Success);
        var automatic = await Sync(h, clients[holder], new(code, true, true, 7, AutomaticHolderOnline: true));
        Assert.Null(Assert.Single(automatic.Instructions.Where(i => i.Kind == "StopPurchase")).OnlineGeneration);
        Assert.False(h.RoomManager.GetControlRoomPlayers("CTRL_" + code).Single(p => p.PlayerUid == holder).OnlineReady);
        Assert.True((await Command<ControlRoomResult>(h, clients[holder], "control.reportOnlineEvent",
            new { roomCode = code, generation = 8, isOnlineReady = true })).Success);
        var manual = await Sync(h, clients[holder], new(code, true, true, 8));
        Assert.DoesNotContain(manual.Instructions, i => i.Kind == "StopPurchase");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ExecutorAttachUsesRegistrationTimeForHolderPreparationDeadline(bool beforeDeadline, bool requireReady)
    {
        var clock = new Clock();
        var (h, code, clients) = await Room(controlTimeProvider: clock);
        var group = "CTRL_" + code;
        var host = clients[Uids[0]];
        var holders = Uids.Skip(4).ToList();
        var settings = new PurchaseRoomSettings(holders, HolderPreparationWaitSeconds: 7);
        foreach (var holder in holders)
            await Sync(h, clients[holder], new(code, true, true, 1, Settings: settings));
        var returning = holders[0];
        await h.Ops.HandleDisconnectAsync(clients[returning], null);
        Task<PurchaseSyncReply> PollHost() => Sync(h, host, new(code, true, true, 1, "A"));
        var waiting = (await PollHost()).View!;
        var deadline = clock.Now.AddSeconds(7);
        Assert.Equal(deadline.UtcDateTime, waiting.WaitUntilUtc);
        Assert.Null(waiting.CurrentRoundId);

        var reconnect = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(reconnect, GatewayTestHarness.HelloEnvelope());
        clock.Now = deadline.AddSeconds(-1);
        var readyAt = beforeDeadline ? clock.Now : deadline;
        h.GatewayGroups.Setup(g => g.AddToGroupAsync(reconnect.ConnectionId, group, It.IsAny<CancellationToken>()))
            .Callback(() => clock.Now = readyAt).Returns(Task.CompletedTask);
        h.LegacyGroupProxy.Setup(p => p.SendCoreAsync("ControlRoomPlayersUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback(() => clock.Now = deadline.AddSeconds(1)).Returns(Task.CompletedTask);
        await JoinExecutor(h, code, reconnect, returning, requireReady);

        var after = await PollHost();
        Assert.Equal(waiting.BatchId, after.View!.BatchId);
        if (beforeDeadline)
        {
            Assert.False(after.View.Ended);
            Assert.Equal(Uids[0], after.View.CurrentHostUid);
            var start = Assert.Single(after.Instructions.Where(i => i.Kind == "StartRound"));
            Assert.Equal(after.View.CurrentRoundId, start.RoundId);
            Assert.Equal(readyAt.AddSeconds(180).UtcDateTime, after.View.WaitUntilUtc);
        }
        else
        {
            Assert.True(after.View.Ended);
            Assert.Null(after.View.CurrentRoundId);
            Assert.Equal("holders_preparation_timeout", after.View.Members.Single(m => m.Uid == Uids[0]).Reason);
            Assert.DoesNotContain(after.Instructions, i => i.Kind == "StartRound");
        }
    }

    [Fact]
    public async Task ActualHostDispatchDisablesPreparationTimeoutBeforeGathering()
    {
        var clock = new Clock();
        var (h, code, clients) = await Room(controlTimeProvider: clock);
        var holders = Uids.Skip(4).ToList();
        var a = Uids[0];
        var settings = new PurchaseRoomSettings(holders, HolderPreparationWaitSeconds: 7, GatheringRecoveryWaitSeconds: 5);
        foreach (var holder in holders) await Sync(h, clients[holder], new(code, true, true, 1, Settings: settings));
        var before = await Sync(h, clients[a], new(code, true, true, 1, "A"));
        var start = Assert.Single(before.Instructions);
        var deadline = clock.Now.AddSeconds(180).UtcDateTime;
        Assert.Equal(deadline, before.View!.WaitUntilUtc);

        clock.Now = clock.Now.AddSeconds(179);
        var holderReport = await Sync(h, clients[holders[0]], new(code, true, true, 1, Events: [new(start.RoundId, "groupStarted")]));
        Assert.Equal(deadline, holderReport.View!.WaitUntilUtc);
        var staleRound = await Sync(h, clients[a], new(code, true, true, 1, Events: [new("old-round", "groupStarted")]));
        Assert.Equal(deadline, staleRound.View!.WaitUntilUtc);

        clock.Now = clock.Now.AddSeconds(1);
        var accepted = await Sync(h, clients[a], new(code, true, true, 1,
            Events: [new(start.RoundId, "groupStarted")], Acknowledged: [start.Id]));
        Assert.Null(accepted.View!.WaitUntilUtc);
        Assert.False(Assert.Single(accepted.Rounds).Snapshot.HostReady);
        Assert.Empty(accepted.Instructions);

        h.RoomManager.RemoveFromControlRoom("CTRL_" + code, clients[holders[0]].ConnectionId);
        clock.Now = clock.Now.AddMinutes(20);
        await Sync(h, clients[a], new(code, true, true, 1));
        clock.Now = clock.Now.AddMinutes(20);
        var gathering = await Sync(h, clients[a], new(code, true, true, 1,
            Events: [new(start.RoundId, "report", new(PurchasePhase.HostReady))]));
        Assert.True(Assert.Single(gathering.Rounds).Snapshot.HostReady);
        Assert.Equal(clock.Now.AddSeconds(5).UtcDateTime, gathering.View!.WaitUntilUtc);
        clock.Now = clock.Now.AddSeconds(5);
        var timedOut = await Sync(h, clients[a], new(code, true, true, 1));
        var end = Assert.Single(timedOut.Instructions.Where(i => i.Kind == "EndRound"));
        Assert.Equal("gathering_recovery_timeout", end.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FourParticipantsAndEarlyHolderHandoffDoNotWaitForPreviousMainCompletion(bool stopDuringRecovery)
    {
        var clock = new Clock();
        var (h, code, clients) = await Room(new() { [Uids[0]] = "主号昵称", [Uids[4]] = "占位昵称" }, controlTimeProvider: clock);
        var settings = new PurchaseRoomSettings(Uids.Skip(4).ToList());
        Task<PurchaseSyncReply> Sync(string uid, bool ready = true, PurchaseEvent[]? events = null,
            PurchaseRoomSettings? configure = null, string? route = "A", string[]? ack = null) =>
            Command<PurchaseSyncReply>(h, clients[uid], "control.artifactsPurchase.sync", new
            {
                request = new PurchaseSyncRequest(code, true, ready, ready ? 1 : 0, route, configure, events, ack)
            });
        var holders = Uids.Skip(4).ToArray();
        Assert.True((await Sync(holders[0], configure: settings)).IsPurchaseRoom);
        await Sync(holders[1]);
        await Sync(holders[2]);
        var first = await Sync(Uids[0]);
        var start = Assert.Single(first.Instructions.Where(i => i.Kind == "StartRound"));
        Assert.Equal(Uids[0], start.Context!.HostUid);
        Assert.Equal(4, start.Context.MemberNames.Count);
        Assert.Equal("主号昵称", start.Context.MemberNames[Uids[0]]);
        Assert.Equal("占位昵称", start.Context.MemberNames[Uids[4]]);
        Assert.Equal(Uids[5], start.Context.MemberNames[Uids[5]]); // 旧房间未配置昵称的兼容行为
        var edit = await Command<ControlRoomManagementResult>(h, clients[Uids[1]], "control.roomMemberNicknames", new
        {
            roomCode = code, playerUid = Uids[1], password = Password,
            gameNicknames = new Dictionary<string, string> { [Uids[4]] = "占位新名", [Uids[1]] = "第二主号" }
        });
        Assert.True(edit.Success);
        var holderStart = Assert.Single((await Sync(holders[0])).Instructions.Where(i => i.Kind == "StartRound"));
        Assert.Equal("占位昵称", holderStart.Context!.MemberNames[Uids[4]]);
        var round = start.RoundId;
        // 真实已有上线入口不得在团购房创建锄地同步批次。
        var online = await Command<ControlRoomResult>(h, clients[Uids[0]], "control.reportOnlineEvent",
            new { roomCode = code, generation = 1, isOnlineReady = true });
        Assert.True(online.Success);
        Assert.Empty((await Sync(Uids[1])).Instructions.Where(i => i.Kind == "StartRound"));
        await Sync(Uids[0], events: [new(round, "report", new(PurchasePhase.HostReady))], ack: [start.Id]);
        for (var i = 0; i < holders.Length; i++)
            await Sync(holders[i], events: [new(round, "report", new(PurchasePhase.Positioning, Seat: i + 2))]);
        var seated = (await Sync(holders[0])).Rounds.Single(r => r.RoundId == round).Snapshot;
        Assert.Equal(new[] { 2, 3, 4 }, seated.Members.Select(m => m.Seat).Order());
        Assert.All(seated.Members, m => Assert.False(m.WasPositioned));
        for (var i = 0; i < holders.Length; i++)
            await Sync(holders[i], events: [new(round, "report", new(PurchasePhase.Positioned, Seat: i + 2))]);
        var uncertain = await Sync(holders[0], events: [new(round, "report", new(PurchasePhase.Recovering, Seat: 2))]);
        Assert.Equal(PurchasePhase.Recovering, uncertain.Rounds.Single().Snapshot.Members.Single(m => m.Uid == holders[0]).Phase);
        var correcting = await Sync(holders[0], events:
        [
            new(round, "report", new(PurchasePhase.Positioning, Seat: 2)),
            new(round, "report", new(PurchasePhase.Recovering, Seat: 2))
        ]);
        var correctingHolder = correcting.Rounds.Single().Snapshot.Members.Single(m => m.Uid == holders[0]);
        Assert.Equal(PurchasePhase.Positioning, correctingHolder.Phase);
        Assert.True(correctingHolder.WasPositioned);
        Assert.False(correctingHolder.RegionInvalid);
        await Sync(holders[0], events: [new(round, "report", new(PurchasePhase.Positioned, Seat: 2))]);
        foreach (var holder in holders.Take(2))
        {
            var handoff = await Sync(Uids[0], events: [new(round, "report", new(PurchasePhase.ReleaseRequested, MemberUid: holder))]);
            var member = handoff.Rounds.Single(r => r.RoundId == round).Snapshot.Members.Single(m => m.Uid == holder);
            Assert.True(member.HandoffComplete);
            Assert.True(member.ReleaseRequested);
            await Sync(holder, events: [new(round, "report", new(PurchasePhase.Released)), new(round, "groupCompleted")]);
        }
        // 最后一个小号已实际退队，迟到的本轮交接确认与轮换发生在同一次更新。
        var lastHolder = holders[^1];
        await Sync(Uids[0], events: [new(round, "report", new(PurchasePhase.Collecting, MemberUid: lastHolder))]);
        var beforeHandoff = await ArtifactsGroupPurchaseIntegrationTests.Sync(h, clients[lastHolder],
            new(code, true, false, 1, Events: [new(round, "report", new(PurchasePhase.Released)), new(round, "groupCancelled")]));
        var releasedHolder = beforeHandoff.Rounds.Single(r => r.RoundId == round).Snapshot.Members.Single(m => m.Uid == lastHolder);
        Assert.True(releasedHolder.ReleaseRequested);
        Assert.False(releasedHolder.HandoffComplete);
        await Sync(Uids[0], events: [new(round, "report", new(PurchasePhase.ReleaseRequested, MemberUid: lastHolder))]);
        await ArtifactsGroupPurchaseIntegrationTests.Sync(h, clients[lastHolder], new(code, true, true, 2));
        var second = await Sync(Uids[1]);
        Assert.All(second.Rounds.Single(r => r.RoundId == round).Snapshot.Members, m => Assert.True(m.HandoffComplete));
        var secondStart = Assert.Single(second.Instructions.Where(i => i.Kind == "StartRound"));
        Assert.NotEqual(round, secondStart.RoundId);
        Assert.Equal("第二主号", secondStart.Context!.MemberNames[Uids[1]]);
        Assert.Equal("占位新名", secondStart.Context.MemberNames[Uids[4]]);
        Assert.Equal(Uids[1], second.View!.CurrentHostUid);
        Assert.Equal("Finishing", second.View.Members.Single(m => m.Uid == Uids[0]).State);
        // 原主号重启时，三个小号已转入下一轮。只更新原主号独立收尾的快照时间。
        var released = second.Rounds.Single(r => r.RoundId == round).Snapshot;
        Assert.All(released.Members, m => Assert.True(m.Released));
        clock.Now = clock.Now.AddMinutes(23);
        var recovering = await Sync(Uids[0], events: [new(round, "report", new(PurchasePhase.Recovering), StartInstructionId: start.Id)]);
        var resumed = recovering.Rounds.Single(r => r.RoundId == round).Snapshot;
        clock.Now = clock.Now.AddSeconds(21);
        var next = await Sync(Uids[0]);
        var refreshed = next.Rounds.Single(r => r.RoundId == round).Snapshot;
        Assert.Equal(recovering.ServerTimeUtc!.Value.UtcDateTime, resumed.ServerTimeUtc);
        Assert.Equal(next.ServerTimeUtc!.Value.UtcDateTime, refreshed.ServerTimeUtc);
        Assert.Equal(released.Members, refreshed.Members);
        Assert.False(refreshed.CollectionTimedOut);
        Assert.Equal(Uids[1], next.View!.CurrentHostUid);
        Assert.Equal(released.ServerTimeUtc, (await Sync(Uids[1])).Rounds.Single(r => r.RoundId == round).Snapshot.ServerTimeUtc);
        clock.Now = clock.Now.AddSeconds(1);
        if (stopDuringRecovery)
        {
            await StopPurchase(h, clients[Uids[0]], code, Uids[0]);
            var stopped = await Sync(Uids[0], ready: false);
            Assert.Contains(stopped.Instructions, i => i.Kind == "StopPurchase" || i.Kind == "EndRound");
            var ended = stopped.Rounds.Single(r => r.RoundId == round).Snapshot;
            Assert.True(ended.CollectionTimedOut);
            Assert.Equal(released.ServerTimeUtc, ended.ServerTimeUtc);
            Assert.Equal(Uids[1], stopped.View!.CurrentHostUid);
            return;
        }
        var firstDone = await Sync(Uids[0], events: [new(round, "groupCompleted")]);
        Assert.Equal(released.ServerTimeUtc, firstDone.Rounds.Single(r => r.RoundId == round).Snapshot.ServerTimeUtc);
        Assert.Single(firstDone.Instructions.Where(i => i.Kind == "CompletionAction"));
        Assert.Equal(Uids[1], firstDone.View!.CurrentHostUid);
    }
}
