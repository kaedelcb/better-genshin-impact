using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class HolderLaunchRoomIntegrationTests
{
    [Theory]
    [InlineData(false, "stopped")]
    [InlineData(false, "failed")]
    [InlineData(false, "closeSent")]
    [InlineData(true, "stopped")]
    public async Task AbsentStopRearmsForAllThreeWithoutAnAutomaticStart(bool automatic, string result)
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        var holders = new[] { await room.Enter(4), await room.Enter(5), await room.Enter(6) };
        var mode = result == "closeSent" ? "session" : "game";
        await room.Save(owner, new(automatic, [room.E, room.F, room.G], StopMode: mode,
            Rules: [new("absent", "stop")], AutoStop: true));
        var ids = new HashSet<string>();
        for (var round = 0; round < 2; round++)
        {
            if (round != 0) { room.Advance(30); owner = await room.Enter(0); }
            if (mode == "session") room.EnableSessionClose();
            var other = await room.Enter(1);
            Assert.True((await room.H.Ops.LeaveControlRoomAsync(owner, room.Code)).Success);
            foreach (var holder in holders) Assert.Null(await room.Sync(holder));
            Assert.True((await room.H.Ops.LeaveControlRoomAsync(other, room.Code)).Success);
            foreach (var holder in holders)
            {
                var stop = Assert.IsType<HolderInstruction>(await room.Sync(holder));
                Assert.True(stop.Automatic && stop.Operation == "stop" && stop.Mode == mode);
                Assert.True(ids.Add(stop.Id));
                Assert.True((await HolderOp(room.H, holder, new(room.Code, "report", RequestId: stop.Id,
                    Result: result, Managed: true))).Accepted);
            }
            Assert.Null(room.Poll());
            foreach (var holder in holders) Assert.Null(await room.Sync(holder));
        }
    }

    [Theory]
    [InlineData("reconnect")]
    [InlineData("mainReturns")]
    [InlineData("cancelStop")]
    [InlineData("newInstance")]
    [InlineData("expired")]
    [InlineData("elsewhere")]
    [InlineData("leave")]
    [InlineData("changeMode")]
    public async Task AbsentStopWaitsOnlyForTheOriginalDisconnectedHolders(string scenario)
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        var holders = new[] { await room.Enter(4), await room.Enter(5), await room.Enter(6) };
        var settings = new HolderLaunchSettings(false, [room.E, room.F, room.G], StopMode: "game", Rules: [new("absent", "stop")]);
        await room.Save(owner, settings);
        foreach (var holder in holders)
        {
            if (scenario == "leave") Assert.True((await room.H.Ops.LeaveControlRoomAsync(holder, room.Code)).Success);
            else await room.H.Ops.HandleDisconnectAsync(holder, null);
        }
        Assert.True((await room.H.Ops.LeaveControlRoomAsync(owner, room.Code)).Success);
        room.Advance(scenario == "expired" ? 601 : 10);
        if (scenario == "mainReturns") await room.Enter(1);
        if (scenario is "cancelStop" or "changeMode")
        {
            var observer = await Client(room.H);
            await Join(room.H, observer, room.Code, room.Uids[0], LaunchRoom.Password, room.Uids, remote: true);
            if (scenario == "changeMode") await room.Save(observer, settings with { StopMode = "assistant" });
            else Assert.True((await HolderOp(room.H, observer, new(room.Code, "cancelStop", Managed: true))).Accepted);
        }
        if (scenario == "elsewhere")
        {
            string[] roster = [room.E.Uid, "22001", "22002", "22003"];
            var other = room.Auth.Create(LaunchRoom.Password, room.E.Uid, roster, roomType: ControlRoomType.Hoeing).RoomCode;
            Assert.NotEqual(room.Code, other);
            var switched = await Client(room.H);
            // 在两次定时核对之间切走又切回，旧房不能再补发。
            await Join(room.H, switched, other, room.E.Uid, LaunchRoom.Password, roster, remote: false,
                instance: holders[0].ConnectionId);
            Assert.True((await room.H.Ops.LeaveControlRoomAsync(switched, other)).Success);
        }
        for (var i = 0; i < holders.Length; i++)
        {
            var resumed = await Client(room.H);
            await Join(room.H, resumed, room.Code, room.Uids[4 + i], LaunchRoom.Password, room.Uids,
                remote: false, instance: scenario == "newInstance" ? null : holders[i].ConnectionId);
            var stop = await room.Sync(resumed);
            if (scenario == "reconnect" || scenario == "elsewhere" && i != 0)
            {
                Assert.Equal("stop", stop?.Operation);
                Assert.Null(room.Poll());
                Assert.Equal(stop, await room.Sync(resumed));
            }
            else Assert.Null(stop);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task MemberEditsAnotherRoomWithoutJoiningItOrLaunchingHolders(int mainCount)
    {
        var directory = Directory.CreateTempSubdirectory("member-settings-");
        try
        {
            var auth = new ControlRoomAuth();
            var broker = new HostLaunchBroker(Path.Combine(directory.FullName, "launch.json"));
            var h = new GatewayTestHarness(controlRoomAuth: auth, hostLaunch: broker);
            string[] uids = ["10001", "10002", "10003", "10004", "10005", "10006", "10007"];
            const string password = "fixture-password";
            var uid = uids[0];
            var a = auth.Create(password, uid, [uid, "10008"], roomType: ControlRoomType.Hoeing).RoomCode;
            var b = auth.Create(password, uid, uids, roomType: ControlRoomType.Purchase).RoomCode;
            var editor = await Client(h);
            await Join(h, editor, a, uid, password, [uid, "10008"], remote: false);
            Task<ControlRoomManagementResult> Save(string roomCode, PurchaseRoomSettings settings, string playerUid, string pass) =>
                Command<ControlRoomManagementResult>(h, editor, "control.roomMemberPurchase", new { roomCode, playerUid, password = pass, settings });
            Task<HolderLaunchRoomReply> Launch(HolderLaunchRoomRequest request, string pass = password) =>
                Command<HolderLaunchRoomReply>(h, editor, "control.roomMemberHolderLaunch", new { playerUid = uid, password = pass, request });
            var settings = new PurchaseRoomSettings([.. uids[mainCount..]], 12, 34, 56, 78, ShortRouteMode: true);
            Assert.False((await Save(a, settings, uid, password)).Success);
            Assert.False((await Save(b, settings, "99999", password)).Success);
            Assert.False((await Save(b, settings, uid, "wrong")).Success);
            Assert.False((await Save(b, settings with { MainOnlineWaitSeconds = -1 }, uid, password)).Success);
            Assert.False((await Save(b, settings with { HolderUids = [uid, uid, uid] }, uid, password)).Success);
            Assert.True((await Save(b, settings, uid, password)).Success);
            var reply = await h.Dispatcher.QueryAsync(editor, new GatewayEnvelope
            {
                Name = "control.roomMemberGet", Type = GatewayProtocol.MessageTypes.Query, RequestId = Guid.NewGuid().ToString("N"),
                Payload = GatewayEnvelope.ToPayload(new { roomCode = b, playerUid = uid, password })
            });
            Assert.True(reply.Payload!["supportsPurchaseSettings"]!.GetValue<bool>());
            var saved = reply.Payload["room"]!["purchaseSettings"]!.Deserialize<PurchaseRoomSettings>(GatewayJson.Options)!;
            Assert.Equal(settings.HolderUids, saved.HolderUids);
            Assert.Equal(settings, saved with { HolderUids = settings.HolderUids });
            Assert.True((await Save(b, settings with { ShortRouteMode = null }, uid, password)).Success);
            Assert.True(auth.GetPurchaseRoom(b).Settings!.ShortRouteMode); // 旧版成员保存等待设置不覆盖开关
            Assert.Empty(h.RoomManager.GetControlRoomPlayers("CTRL_" + b));
            Assert.Null(h.RoomManager.GetRemoteUidByConnectionId("CTRL_" + b, editor.ConnectionId));
            Assert.Null(auth.GetPurchaseRoom(a).Settings);
            Assert.Equal(editor.ConnectionId, Assert.Single(h.RoomManager.GetControlRoomPlayers("CTRL_" + a)).ConnectionId);
            Assert.False((await Launch(new(b), "wrong")).Accepted);
            Assert.False((await Launch(new(a))).Accepted);
            Assert.False((await Launch(new(b, "pair"))).Accepted);
            Assert.False((await Launch(new(b, "start"))).Accepted);
            Assert.Equal(settings.HolderUids.Count, (await Launch(new(b))).Rows!.Count);
            var scope = auth.GetHostLaunchScope(b)!;
            var device = broker.Pair(new(broker.MakePairCode(scope), "测试设备"))!;
            var action = new HostLaunchActionInfo(Guid.NewGuid().ToString("N"), "测试动作");
            var bindings = new HolderLaunchSettings(true, [new(uids[4], device.DeviceId, action.Id)]);
            var main = await Client(h);
            await Join(h, main, b, uids[1], password, uids, remote: false);
            Assert.True((await Launch(new(b, "save", bindings))).Accepted);
            var view = await Launch(new(b));
            Assert.True(view.Settings!.Automatic);
            Assert.Equal(bindings.Bindings[0], Assert.Single(view.Settings.Bindings));
            Assert.True(h.Ops.RefreshHolderLaunch(scope));
            Assert.Null(broker.Poll(device.DeviceId, device.Token, new([action], null, true))!.Job);
            Assert.Equal(main.ConnectionId, Assert.Single(h.RoomManager.GetControlRoomPlayers("CTRL_" + b)).ConnectionId);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ObserverDoesNotTriggerButMainJoiningReadyDoesWithoutOnlineIntentOrHoeing()
    {
        var directory = Directory.CreateTempSubdirectory("holder-launch-room-");
        try
        {
            var broker = new HostLaunchBroker(Path.Combine(directory.FullName, "app-launch.json"));
            var h = new GatewayTestHarness(hostLaunch: broker);
            string[] uids = ["10001", "10002", "10003", "10004", "10005", "10006", "10007"];
            var mainUid = uids[0];
            const string password = "launch-fixture";
            var monitor = await Client(h);
            var created = await Command<ControlRoomCreateResult>(h, monitor, "control.createRoom",
                new { playerUid = mainUid, password, allowedUids = uids, roomType = ControlRoomType.Purchase });
            Assert.True(created.Success);
            var room = created.RoomCode;
            var holders = uids[4..];
            await Join(h, monitor, room, mainUid, password, uids, remote: true);
            var synced = await Command<PurchaseSyncReply>(h, monitor, "control.artifactsPurchase.sync",
                new { request = new PurchaseSyncRequest(room, false, false, 0, Settings: new(holders.ToList())) });
            Assert.True(synced.IsPurchaseRoom);
            var outsider = await Client(h);
            Assert.False((await HolderOp(h, outsider, new(room, "pair"))).Accepted);
            var code = (await HolderOp(h, monitor, new(room, "pair"))).PairCode;
            var device = Assert.IsType<HostLaunchPairReply>(broker.Pair(new(code!, "测试宿主")));
            var actionIds = holders.Select(_ => Guid.NewGuid().ToString("N")).ToArray();
            var actions = actionIds.Select(id => new HostLaunchActionInfo(id, "fixture")).ToArray();
            var bindings = holders.Select((uid, i) => new HolderLaunchBinding(uid, device.DeviceId, actionIds[i])).ToArray();
            Assert.True((await HolderOp(h, monitor, new(room, "save", new(true, bindings)))).Accepted);
            Assert.Null(broker.Poll(device.DeviceId, device.Token, new(actions, null, true))!.Job);

            var executor = await Client(h);
            await Join(h, executor, room, mainUid, password, uids, remote: false);
            var first = Assert.IsType<HostLaunchJob>(broker.Poll(device.DeviceId, device.Token, new(actions, null, true))!.Job);
            Assert.Equal(actionIds[0], first.ActionId);
            Assert.False(first.Pacing!.Bypass);
            Assert.Null(broker.Poll(device.DeviceId, device.Token, new(actions, new(first.RequestId, true), true))!.Job);
            var nextUid = holders[2];
            Assert.True((await HolderOp(h, monitor, new(room, "start", Uid: nextUid))).Accepted);
            var overrideJob = Assert.IsType<HostLaunchJob>(broker.Poll(device.DeviceId, device.Token, new(actions, null, true))!.Job);
            Assert.Equal(actionIds[2], overrideJob.ActionId);
            Assert.True(overrideJob.Pacing!.Bypass);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task LaterMainEnteringStartsMissingHolderButRepeatedPresenceDoesNot()
    {
        var directory = Directory.CreateTempSubdirectory("holder-main-join-");
        try
        {
            var auth = new ControlRoomAuth();
            var broker = new HostLaunchBroker(Path.Combine(directory.FullName, "launch.json"));
            var h = new GatewayTestHarness(controlRoomAuth: auth, hostLaunch: broker);
            string[] uids = ["10001", "10002", "10003", "10004", "10005", "10006", "10007"];
            const string password = "fixture-password";
            var room = auth.Create(password, uids[0], uids, roomType: ControlRoomType.Purchase).RoomCode;
            auth.UpdatePurchaseRoom(room, true, new([.. uids[4..]]));
            var scope = auth.GetHostLaunchScope(room)!;
            var device = broker.Pair(new(broker.MakePairCode(scope), "测试宿主"))!;
            var action = new HostLaunchActionInfo(Guid.NewGuid().ToString("N"), "E");
            Assert.True(broker.SetSettings(scope, new(true, [new(uids[4], device.DeviceId, action.Id)]), uids[4..]));
            HostLaunchJob? Poll() => broker.Poll(device.DeviceId, device.Token, new([action], null, true))!.Job;

            var holder = await Client(h);
            await Join(h, holder, room, uids[4], password, uids, remote: false);
            await Join(h, await Client(h), room, uids[0], password, uids, remote: false);
            Assert.Null(Poll()); // A 入房时 E 已在线。
            h.RoomManager.RemoveFromControlRoom("CTRL_" + room, holder.ConnectionId);
            Assert.True(h.Ops.RefreshHolderLaunch(scope));
            Assert.Null(Poll()); // 只有 E 离房，不应强制拉回。
            await Join(h, await Client(h), room, uids[1], password, uids, remote: false);
            Assert.Equal(action.Id, Assert.IsType<HostLaunchJob>(Poll()).ActionId);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void RecreatedRoomRejectsThePreviousDeviceScopeEvenWithTheSameRoomCode()
    {
        var directory = Directory.CreateTempSubdirectory("holder-launch-scope-");
        try
        {
            var auth = new ControlRoomAuth();
            var broker = new HostLaunchBroker(Path.Combine(directory.FullName, "launch.json"));
            var h = new GatewayTestHarness(controlRoomAuth: auth, hostLaunch: broker);
            string[] roster = ["10001", "10002", "10003", "10004", "10005", "10006", "10007"];
            var first = auth.Create("fixture-password", roster[0], roster, roomType: ControlRoomType.Purchase);
            Assert.True(first.Success);
            var previous = Assert.IsType<string>(auth.GetHostLaunchScope(first.RoomCode));
            var paired = Assert.IsType<HostLaunchPairReply>(broker.Pair(new(broker.MakePairCode(previous), "旧宿主")));
            Assert.True(h.Ops.RefreshHolderLaunch(previous));
            Assert.True(auth.Delete(first.RoomCode, () => false).Success);
            Assert.False(h.Ops.RefreshHolderLaunch(previous));
            var rebuilt = auth.Create("fixture-password", roster[0], roster, roomType: ControlRoomType.Purchase);
            Assert.True(rebuilt.Success);
            Assert.Equal(first.RoomCode, rebuilt.RoomCode);
            Assert.Equal(previous, broker.AuthenticatedScope(paired.DeviceId, paired.Token));
            Assert.False(h.Ops.RefreshHolderLaunch(previous));
            Assert.NotEqual(previous, auth.GetHostLaunchScope(rebuilt.RoomCode));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task HoeingWaitsForIntentAndOnlyTheSelectedClientCanReportReady()
    {
        var directory = Directory.CreateTempSubdirectory("holder-hoeing-");
        try
        {
            var auth = new ControlRoomAuth();
            var broker = new HostLaunchBroker(Path.Combine(directory.FullName, "launch.json"));
            var h = new GatewayTestHarness(controlRoomAuth: auth, hostLaunch: broker);
            string[] ids = ["11001", "11002", "11003"];
            const string password = "fixture-password";
            var room = auth.Create(password, ids[0], ids, roomType: ControlRoomType.Hoeing).RoomCode;
            var owner = await Client(h);
            await Join(h, owner, room, ids[0], password, ids, false);
            var view = await HolderOp(h, owner, new(room, Managed: true));
            Assert.True(view.IsHoeing && view.SupportsManagement);
            Assert.Equal(ids, view.Rows!.Select(r => r.Uid));
            var pair = await HolderOp(h, owner, new(room, "pair", Managed: true));
            var device = broker.Pair(new(pair.PairCode!, "主机"))!;
            var action = new HostLaunchActionInfo(Guid.NewGuid().ToString("N"), "C");
            var binding = new HolderLaunchBinding(ids[2], device.DeviceId, action.Id);
            var settings = new HolderLaunchSettings(true, [binding], [ids[2]]);
            Assert.True((await HolderOp(h, owner, new(room, "save", settings, Managed: true))).Accepted);
            Assert.False((await HolderOp(h, owner, new(room, "start", Uid: ids[1], Managed: true))).Accepted);
            HostLaunchJob? Poll(HostLaunchReceipt? receipt = null) => broker.Poll(device.DeviceId, device.Token, new([action], receipt, true))!.Job;
            Assert.Null(Poll());
            Assert.True((await h.Ops.ReportOnlineEventAsync(owner, 1, true, room)).Success);
            var job = Assert.IsType<HostLaunchJob>(Poll());
            Assert.Equal(ids[2], job.Uid);
            Assert.Equal(room, job.RoomCode);
            Assert.Null(Poll(new(job.RequestId, true)));
            async Task<HolderLaunchRow> ReadTarget() =>
                (await HolderOp(h, owner, new(room, Managed: true))).Rows!.Single(r => r.Uid == ids[2]);
            var target = await ReadTarget();
            Assert.Equal("started", target.Status);
            Assert.False(target.Ready);
            var originalRequestId = target.RequestId;
            Assert.False(string.IsNullOrEmpty(originalRequestId));

            // 同 UID 在另外一个房间作为执行端上线，也不能结算这个房间的启动请求。
            string[] elsewhereIds = ["22001", "22002", ids[2]];
            var elsewhere = auth.Create(password, elsewhereIds[0], elsewhereIds, roomType: ControlRoomType.Hoeing).RoomCode;
            Assert.NotEqual(room, elsewhere);
            var otherClient = await Client(h);
            await Join(h, otherClient, elsewhere, ids[2], password, elsewhereIds, false);
            Assert.True((await h.Ops.ReportOnlineEventAsync(otherClient, 1, true, elsewhere)).Success);
            target = await ReadTarget();
            Assert.Equal("started", target.Status);
            Assert.False(target.Ready);
            Assert.Equal(originalRequestId, target.RequestId);
            // 还在别房等待开批时，先撤回那边的上线意图，再建立目标房连接。
            Assert.False((await h.Ops.LeaveControlRoomAsync(otherClient, elsewhere)).Success);
            Assert.True((await h.Ops.LeaveControlRoomAsync(otherClient, elsewhere, withdrawOnlineIntent: true)).Success);

            var client = await Client(h);
            await Join(h, client, room, ids[2], password, ids, false);
            target = await ReadTarget();
            Assert.Equal("online", target.Status);
            Assert.False(target.Ready);
            Assert.Equal(originalRequestId, target.RequestId);
            var instruction = (await HolderOp(h, client, new(room, "sync", Managed: true))).Instruction!;
            Assert.True(instruction.AutoReady);
            Assert.Null((await HolderOp(h, owner, new(room, "sync", Managed: true))).Instruction);
            var request = new HolderLaunchRoomRequest(room, "report", RequestId: instruction.Id, Result: "ready", Managed: true);
            Assert.False((await HolderOp(h, owner, request)).Accepted);
            Assert.True((await h.Ops.ReportOnlineEventAsync(client, 1, true, room)).Success);
            Assert.True((await HolderOp(h, client, request)).Accepted);
            Assert.True((await HolderOp(h, owner, new(room, Managed: true))).Rows!.Single(r => r.Uid == ids[2]).Ready);
            Assert.Null(Poll());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task BulkWithOnlyOneEligibleHolderRespectsSpacingAndMemberEditsCannotStop()
    {
        var dir = Directory.CreateTempSubdirectory("holder-bulk-");
        try
        {
            var auth = new ControlRoomAuth();
            var broker = new HostLaunchBroker(Path.Combine(dir.FullName, "launch.json"));
            var h = new GatewayTestHarness(controlRoomAuth: auth, hostLaunch: broker);
            string[] ids = ["21001", "21002", "21003"];
            const string password = "fixture-password";
            var code = auth.Create(password, ids[0], ids, roomType: ControlRoomType.Hoeing).RoomCode;
            var owner = await Client(h);
            await Join(h, owner, code, ids[0], password, ids, false);
            var paired = await HolderOp(h, owner, new(code, "pair", Managed: true));
            var device = broker.Pair(new(paired.PairCode!, "书房"))!;
            var actions = ids.Skip(1).Select(uid => new HostLaunchActionInfo(Guid.NewGuid().ToString("N"), uid)).ToArray();
            var bindings = actions.Select(a => new HolderLaunchBinding(a.Name, device.DeviceId, a.Id)).ToArray();
            var settings = new HolderLaunchSettings(false, bindings, ids[1..]);
            var saved = await HolderOp(h, owner, new(code, "save", settings, Managed: true));
            Assert.True(saved.Accepted);
            var unjoined = new HolderLaunchRoomRequest(code, "stop", Managed: true);
            Assert.False((await Command<HolderLaunchRoomReply>(h, owner, "control.roomMemberHolderLaunch",
                new { playerUid = ids[0], password, request = unjoined })).Accepted);
            Assert.True((await HolderOp(h, owner, new(code, "start", Uid: ids[1], Managed: true))).Accepted);
            HostLaunchJob? Poll(HostLaunchReceipt? receipt = null) => broker.Poll(device.DeviceId, device.Token, new(actions, receipt, true))!.Job;
            var first = Assert.IsType<HostLaunchJob>(Poll());
            Assert.Null(Poll(new(first.RequestId, true)));
            Assert.True((await HolderOp(h, owner, new(code, "start", Uids: [ids[2]], Managed: true))).Accepted);
            Assert.Null(Poll());
            Assert.True((await HolderOp(h, owner, new(code, "start", Uid: ids[2], Managed: true))).Accepted);
            Assert.True(Poll()!.Pacing!.Bypass);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task StopAllBeforeFirstHolderSyncWithdrawsAutomaticStartButAllowsManualStart()
    {
        using var room = new LaunchRoom(hoeing: true);
        var owner = await room.Enter(0);
        await room.Save(owner, new(true, [room.E], [room.E.Uid]));
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(owner, 1, true, room.Code)).Success);
        room.ConfirmDeviceStartOfE();
        var holder = await room.Enter(4);

        await room.H.Ops.SendRemoteCommandAsync(owner, new RemoteCommand
        {
            Cmd = "stop", Sender = room.Uids[0], SenderUid = room.Uids[0], RoomCode = room.Code,
            Target = ["*"], CommandId = Guid.NewGuid().ToString("N"),
            Params = new() { ["stopScope"] = JsonSerializer.SerializeToElement("all") }
        });
        Assert.False(room.H.RoomManager.HasLiveOnlineIntent("CTRL_" + room.Code, room.Uids[0], room.H.RoomManager.ControlUtcNow));
        Assert.Null(await room.Sync(holder));

        Assert.True((await HolderOp(room.H, owner, new(room.Code, "start", Uid: room.E.Uid, Managed: true))).Accepted);
        var manual = Assert.IsType<HolderInstruction>(await room.Sync(holder));
        Assert.Equal("start", manual.Operation);
        Assert.False(manual.Automatic);
        Assert.Null(room.Poll());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MainSigningUpOnlyAsksConnectedHoeingHolderToRegisterWhenAutoReady(bool autoReady)
    {
        using var room = new LaunchRoom(hoeing: true);
        var owner = await room.Enter(0);
        await room.Save(owner, new(true, [room.E], [room.E.Uid], AutoReady: autoReady));
        var holder = await room.Enter(4);
        Assert.Null(await room.Sync(holder));
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(owner, 1, true, room.Code)).Success);
        Assert.Null(room.Poll());
        var instruction = await room.Sync(holder);
        if (autoReady)
        {
            var start = Assert.IsType<HolderInstruction>(instruction);
            Assert.Equal("start", start.Operation);
            Assert.True(start.Automatic && start.AutoReady);
        }
        else Assert.Null(instruction);
    }

    [Fact]
    public async Task PurchaseReadyRuleWaitsForFormalMainSignupButDoesNotRepeatAfterConfirmation()
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        await room.Save(owner, new(true, [room.E], Rules: [new("ready", "start")]));
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(owner, 4, true, room.Code)).Success);
        var signup = new PurchaseSyncRequest(room.Code, true, true, 4, "A", RecoveryVersion: 1);
        room.H.Ops.SyncArtifactsPurchase(owner, signup with { RegistrationProbe = true });
        Assert.Null(room.Poll());
        Assert.True(room.H.Ops.SyncArtifactsPurchase(owner, signup).Registration!.Registered);
        room.ConfirmDeviceStartOfE();
        room.Advance(65);
        Assert.True(room.H.Ops.SyncArtifactsPurchase(owner, signup).Registration!.Registered);
        Assert.Null(room.Poll());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PurchaseIndividualStopSurvivesMainReentryWithoutBlockingOtherHolders(bool holderStop)
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        await room.Save(owner, new(true, [room.E, room.F]));
        if (holderStop)
            Assert.True((await HolderOp(room.H, owner, new(room.Code, "stop", Uid: room.E.Uid, Managed: true))).Accepted);
        else
            await room.StopPurchase(owner, room.E.Uid);
        Assert.True((await room.H.Ops.LeaveControlRoomAsync(owner, room.Code)).Success);
        room.Advance(65);
        var returning = await room.Enter(1);
        var launched = Assert.IsType<HostLaunchJob>(room.Poll());
        Assert.Equal(room.F.Uid, launched.Uid);
        Assert.Null(room.Poll(new(launched.RequestId, true)));
        room.Advance(65);
        Assert.Null(room.Poll());
        Assert.True((await HolderOp(room.H, returning, new(room.Code, "start", Uid: room.E.Uid, Managed: true))).Accepted);
        Assert.Equal(room.E.Uid, Assert.IsType<HostLaunchJob>(room.Poll()).Uid);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PurchaseReadyRequiresCurrentRegistrationAndCannotOutliveWithdrawal(bool stop)
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        var holder = await room.Enter(4);
        await room.Save(owner, new(false, [room.E]));
        Assert.True((await HolderOp(room.H, owner, new(room.Code, "start", Uid: room.E.Uid, Managed: true))).Accepted);
        var start = Assert.IsType<HolderInstruction>(await room.Sync(holder));
        var ready = new HolderLaunchRoomRequest(room.Code, "report", RequestId: start.Id, Result: "ready", Managed: true);
        async Task<HolderLaunchRow> Read() => (await HolderOp(room.H, owner, new(room.Code, Managed: true)))
            .Rows!.Single(r => r.Uid == room.E.Uid);

        Assert.False((await HolderOp(room.H, holder, ready)).Accepted);
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(holder, 7, true, room.Code)).Success);
        var signup = new PurchaseSyncRequest(room.Code, true, true, 7, AutomaticHolderOnline: true, RecoveryVersion: 1);
        room.H.Ops.SyncArtifactsPurchase(holder, signup with { RegistrationProbe = true });
        Assert.False((await Read()).Ready);
        Assert.False((await HolderOp(room.H, holder, ready)).Accepted);
        Assert.Equal(start, await room.Sync(holder));

        Assert.True(room.H.Ops.SyncArtifactsPurchase(holder, signup).Registration!.Registered);
        Assert.True((await HolderOp(room.H, holder, ready)).Accepted);
        Assert.True((await HolderOp(room.H, holder, ready)).Accepted);
        Assert.True((await Read()).Ready);
        if (stop)
            await room.StopPurchase(owner, room.E.Uid);
        else Assert.True((await room.H.Ops.ReportOnlineEventAsync(holder, 7, false, room.Code)).Success);
        var withdrawn = await Read();
        Assert.Equal(stop ? "cancelled" : "online", withdrawn.Status); // 助手仍在房间，业务报名已撤回。
        Assert.False(withdrawn.Ready);
        Assert.False((await HolderOp(room.H, holder, ready)).Accepted);
        Assert.Null(await room.Sync(holder));
        Assert.Null(room.Poll());
    }

    [Fact]
    public async Task PurchasePendingStartSurvivesDisconnectOnlyForOriginalInstanceAndDoesNotRelaunch()
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        await room.Save(owner, new(true, [room.E]));
        room.ConfirmDeviceStartOfE();
        var holder = await room.Enter(4);
        var start = Assert.IsType<HolderInstruction>(await room.Sync(holder));
        var ready = new HolderLaunchRoomRequest(room.Code, "report", RequestId: start.Id, Result: "ready", Managed: true);
        async Task<HolderLaunchRow> Read() => (await HolderOp(room.H, owner, new(room.Code, Managed: true)))
            .Rows!.Single(r => r.Uid == room.E.Uid);
        await room.H.Ops.HandleDisconnectAsync(holder, null);
        room.Advance(65);
        Assert.False((await Read()).Ready);
        Assert.Null(room.Poll());

        var other = await room.Enter(4);
        Assert.Null(await room.Sync(other));
        Assert.False((await HolderOp(room.H, other, ready)).Accepted);
        var resumed = await Client(room.H);
        await Join(room.H, resumed, room.Code, room.E.Uid, LaunchRoom.Password, room.Uids,
            remote: false, instance: holder.ConnectionId);
        Assert.Null(await room.Sync(resumed)); // 同一 UID 双在线，等待确认唯一执行端。
        Assert.True((await room.H.Ops.LeaveControlRoomAsync(other, room.Code)).Success);
        Assert.Equal(start, await room.Sync(resumed));
        Assert.False((await HolderOp(room.H, resumed, ready)).Accepted);
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(resumed, 9, true, room.Code)).Success);
        var signup = new PurchaseSyncRequest(room.Code, true, true, 9, AutomaticHolderOnline: true, RecoveryVersion: 1);
        Assert.True(room.H.Ops.SyncArtifactsPurchase(resumed, signup).Registration!.Registered);
        Assert.True((await HolderOp(room.H, resumed, ready)).Accepted);
        Assert.True((await Read()).Ready);

        // 同实例直接替换旧连接，尚未广播任何离线状态，也必须重新核验当前连接、代次和团购报名。
        var reconnected = await Client(room.H);
        await Join(room.H, reconnected, room.Code, room.E.Uid, LaunchRoom.Password, room.Uids,
            remote: false, instance: holder.ConnectionId);
        Assert.False((await Read()).Ready);
        Assert.False((await HolderOp(room.H, reconnected, ready)).Accepted);
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(reconnected, 10, true, room.Code)).Success);
        Assert.False((await Read()).Ready);
        Assert.True(room.H.Ops.SyncArtifactsPurchase(reconnected, signup with { OnlineGeneration = 10 }).Registration!.Registered);
        Assert.True((await Read()).Ready);
        Assert.Null(room.Poll());
    }

    [Fact]
    public async Task PurchaseRoleEditsLeavePendingHolderRulesAndCurrentBatchRosterIntact()
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        var nextHolder = room.Uids[1];
        await room.Save(owner, new(true, [room.E], Rules: [new("joined", "start", Members: [nextHolder])]));
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(owner, 1, true, room.Code)).Success);
        var batch = room.H.Ops.SyncArtifactsPurchase(owner, new(room.Code, true, true, 1, "A", RecoveryVersion: 1));
        Assert.False(string.IsNullOrEmpty(batch.View!.BatchId));
        var edited = new PurchaseRoomSettings([nextHolder, room.F.Uid, room.G.Uid]);
        Assert.True(room.H.Ops.SaveMemberPurchaseSettings(room.Code, room.Uids[0], LaunchRoom.Password, edited).Success);
        var current = await HolderOp(room.H, owner, new(room.Code, Managed: true));
        Assert.Equal(room.Uids[4..], current.Rows!.Select(r => r.Uid));
        Assert.Equal(room.E, Assert.Single(current.Settings!.Bindings));
        Assert.Null(room.Poll());

        var stillMain = await room.Enter(1);
        Assert.Null(await room.Sync(stillMain));
        room.ConfirmDeviceStartOfE();
        var holder = await room.Enter(4);
        var start = Assert.IsType<HolderInstruction>(await room.Sync(holder));
        Assert.True(start.Automatic);
        Assert.Equal(room.E.Uid, start.Uid);
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(holder, 2, true, room.Code)).Success);
        var signed = room.H.Ops.SyncArtifactsPurchase(holder,
            new(room.Code, true, true, 2, AutomaticHolderOnline: true, RecoveryVersion: 1));
        Assert.Equal(batch.View.BatchId, signed.View!.BatchId);
        Assert.True((await HolderOp(room.H, holder, new(room.Code, "report", RequestId: start.Id,
            Result: "ready", Managed: true))).Accepted);
        await room.StopPurchase(owner, "*");
        var after = await HolderOp(room.H, owner, new(room.Code, Managed: true));
        Assert.Equal(edited.HolderUids, after.Rows!.Select(r => r.Uid));
        Assert.Empty(after.Settings!.Bindings);
        Assert.Null(await room.Sync(holder));
    }

    [Fact]
    public async Task WholesaleBOnlyBatchWaitsForHolderCompletionAcknowledgementBeforeAutomaticStop()
    {
        using var room = new LaunchRoom();
        var clients = new GatewayHandlerContext[room.Uids.Length];
        for (var i = 0; i < clients.Length; i++) clients[i] = await room.Enter(i);
        await room.Save(clients[0], new(false, [room.E], Rules: [new("batch", "stop")], AutoStop: true, WaitForIdle: true));
        foreach (var holder in clients[4..])
            room.H.Ops.SyncArtifactsPurchase(holder, new(room.Code, true, true, 1));
        PurchaseSyncReply? result = null;
        foreach (var main in clients[..4])
            result = room.H.Ops.SyncArtifactsPurchase(main, new(room.Code, true, true, 1, BulkRoute: "B"));
        Assert.True(result!.View!.Ended);

        var e = clients[4];
        Assert.Null(await room.Sync(e));
        var pending = room.H.Ops.SyncArtifactsPurchase(e, new(room.Code, true, true, 1));
        var completion = Assert.Single(pending.Instructions.Where(i => i.Kind == "CompletionAction"));
        Assert.Null(await room.Sync(e));
        var acknowledged = room.H.Ops.SyncArtifactsPurchase(e, new(room.Code, true, true, 1, Acknowledged: [completion.Id]));
        Assert.DoesNotContain(acknowledged.Instructions, i => i.Kind == "CompletionAction");
        var stop = Assert.IsType<HolderInstruction>(await room.Sync(e));
        Assert.Equal("stop", stop.Operation);
        Assert.True(stop.Automatic && stop.WaitForIdle);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SavingAddedBindingWhileMainIsPresentLaunchesOnlyFromJoinedEditor(bool managed, bool joined)
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        await room.Save(owner, new(true, [room.E]), managed);
        room.ConfirmDeviceStartOfE();
        room.Advance(65);
        var settings = new HolderLaunchSettings(true, [room.E, room.F]);
        if (joined)
        {
            await room.Save(owner, settings, managed);
            Assert.Equal(room.F.ActionId, Assert.IsType<HostLaunchJob>(room.Poll()).ActionId);
        }
        else
        {
            var request = new HolderLaunchRoomRequest(room.Code, "save", settings, Managed: managed);
            var saved = await Command<HolderLaunchRoomReply>(room.H, await Client(room.H), "control.roomMemberHolderLaunch",
                new { playerUid = room.Uids[1], password = LaunchRoom.Password, request });
            Assert.True(saved.Accepted, saved.Message);
            Assert.Contains(room.F, saved.Settings!.Bindings);
            Assert.Null(room.Poll());
        }
    }

    [Theory]
    [InlineData(59)]
    [InlineData(66)]
    public async Task LaterMainCanRelaunchHolderDisconnectedBeforeRegistrationAfterSpacing(int seconds)
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        await room.Save(owner, new(true, [room.E]));
        var original = room.ConfirmDeviceStartOfE();
        var holder = await room.Enter(4);
        Assert.Null(room.Poll());
        room.H.RoomManager.RemoveFromControlRoom("CTRL_" + room.Code, holder.ConnectionId);
        Assert.Null(room.Poll());
        room.Advance(seconds);
        await room.Enter(1);
        if (seconds < 60)
        {
            Assert.Null(room.Poll());
            room.Advance(60 - seconds);
        }
        var rejoin = Assert.IsType<HostLaunchJob>(room.Poll());
        Assert.Equal(room.E.ActionId, rejoin.ActionId);
        Assert.Equal(original.LeaseId, rejoin.ReplacesConnectedLease);
        Assert.False(rejoin.Pacing!.Bypass);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("cancelStart")]
    public async Task LaterMainCannotReviveManuallyStoppedOrCancelledHolderInSameCycle(string operation)
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        var saved = await room.Save(owner, new(true, [room.E]));
        Assert.NotNull(saved.Rows!.Single(row => row.Uid == room.E.Uid).RequestId);
        Assert.True((await HolderOp(room.H, owner, new(room.Code, operation, Uid: room.E.Uid, Managed: true))).Accepted);
        room.Advance(66);
        await room.Enter(1);
        Assert.Null(room.Poll());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutomaticCrossRoomSwitchWaitsForSourceSignupButManualCanTakeOver(bool automatic)
    {
        using var room = new LaunchRoom();
        var sourceIds = new[] { room.E.Uid, "22001", "22002", "22003" };
        var source = room.Auth.Create(LaunchRoom.Password, room.E.Uid, sourceIds, roomType: ControlRoomType.Hoeing).RoomCode;
        var holder = await Client(room.H);
        await Join(room.H, holder, source, room.E.Uid, LaunchRoom.Password, sourceIds, remote: false);
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(holder, 1, true, source)).Success);
        var owner = await room.Enter(0);
        await room.Save(owner, new(automatic, [room.E]));
        if (!automatic)
            Assert.True((await HolderOp(room.H, owner, new(room.Code, "start", Uid: room.E.Uid, Managed: true))).Accepted);
        var request = new HolderLaunchRoomRequest(room.Code, "peek", Managed: true);
        HolderInstruction? Peek() => room.H.Ops.ManageMemberHolderLaunch(room.E.Uid, LaunchRoom.Password, request).Instruction;
        Assert.Null(room.Poll());
        if (automatic) Assert.Null(Peek());
        else Assert.False(Assert.IsType<HolderInstruction>(Peek()).Automatic);
        Assert.True(room.H.RoomManager.HasLiveOnlineIntent("CTRL_" + source, room.E.Uid, room.H.RoomManager.ControlUtcNow));
        Assert.True((await room.H.Ops.ReportOnlineEventAsync(holder, 1, false, source)).Success);
        Assert.Equal(automatic, Assert.IsType<HolderInstruction>(Peek()).Automatic);
    }

    [Fact]
    public async Task LocalStopWithdrawsOnlyTheConnectedSenderAndLateReceiptCannotRearmIt()
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        await room.Save(owner, new(true, [room.E, room.F]));
        var lease = Assert.IsType<HostLaunchJob>(room.Poll());
        var holder = await room.Enter(4);
        Assert.True((await HolderOp(room.H, holder, new(room.Code, "withdrawSelf", Uid: room.F.Uid, Managed: true))).Accepted);
        Assert.Null(await room.Sync(holder));
        Assert.Null(room.Poll(new(lease.RequestId, true)));
        room.Advance(66);
        Assert.Equal(room.F.Uid, Assert.IsType<HostLaunchJob>(room.Poll()).Uid);
        Assert.Null(await room.Sync(holder));
    }

    [Fact]
    public async Task OnlySubscribedMembersReceiveRelevantLocalTaskFiltersDuringSync()
    {
        using var room = new LaunchRoom();
        var owner = await room.Enter(0);
        var other = await room.Enter(1);
        var e = await room.Enter(4);
        async Task<IReadOnlyList<HolderRule>?> Filters(GatewayHandlerContext member) =>
            (await HolderOp(room.H, member, new(room.Code, "sync", Managed: true))).TaskRules;
        Assert.Null(await Filters(owner));
        HolderRule[] rules = [new("taskSuccess", "start", [room.Uids[0]], TaskType: "group", TaskName: "批发"),
            new("taskEnd", "stop", TaskType: "workflow", Targets: [room.F.Uid]),
            new("taskStart", "stop", TaskType: "dragon"), new("taskEnd", "stop", TaskType: "purchase"), new("batch", "stop")];
        var settings = new HolderLaunchSettings(false, [room.E], Rules: rules, DisabledRules: [2]);
        await room.Save(owner, settings);
        Assert.Null(await Filters(owner));
        await room.Save(owner, settings with { Automatic = true });
        var trigger = Assert.Single((await Filters(owner))!);
        Assert.Equal("批发", trigger.TaskName);
        Assert.Null(trigger.Members);
        Assert.Null(await Filters(other));
        Assert.Null(await Filters(e));
        await room.Save(owner, settings with { Automatic = false, Bindings = [room.E, room.F], DisabledRules = null });
        Assert.Equal(2, (await Filters(other))!.Count);
        await room.Save(owner, settings with { AutoStop = false, DisabledRules = null });
        Assert.Null(await Filters(owner));
    }

    private sealed class LaunchRoom : IDisposable
    {
        private sealed class Clock : TimeProvider
        {
            public DateTimeOffset Now = DateTimeOffset.UtcNow;
            public override DateTimeOffset GetUtcNow() => Now;
        }

        public const string Password = "fixture-password";
        public readonly string[] Uids = ["11001", "11002", "11003", "11004", "11005", "11006", "11007"];
        public readonly GatewayTestHarness H;
        public readonly ControlRoomAuth Auth = new();
        public readonly string Code;
        public readonly HolderLaunchBinding E, F, G;
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("holder-room-");
        private readonly Clock _clock = new();
        private readonly HostLaunchBroker _broker;
        private readonly string _scope;
        private readonly HostLaunchPairReply _device;
        private readonly HostLaunchActionInfo[] _actions = [new(Guid.NewGuid().ToString("N"), "E"), new(Guid.NewGuid().ToString("N"), "F"), new(Guid.NewGuid().ToString("N"), "G")];

        public LaunchRoom(bool hoeing = false)
        {
            _broker = new HostLaunchBroker(Path.Combine(_directory.FullName, "launch.json"), _clock);
            H = new GatewayTestHarness(controlRoomAuth: Auth, hostLaunch: _broker);
            Code = Auth.Create(Password, Uids[0], Uids, roomType: hoeing ? ControlRoomType.Hoeing : ControlRoomType.Purchase).RoomCode;
            if (!hoeing) Auth.UpdatePurchaseRoom(Code, true, new([.. Uids[4..]]));
            _scope = Auth.GetHostLaunchScope(Code)!;
            _device = _broker.Pair(new(_broker.MakePairCode(_scope), "测试宿主"))!;
            E = new(Uids[4], _device.DeviceId, _actions[0].Id);
            F = new(Uids[5], _device.DeviceId, _actions[1].Id);
            G = new(Uids[6], _device.DeviceId, _actions[2].Id);
        }

        public async Task<GatewayHandlerContext> Enter(int index)
        {
            var client = await Client(H);
            await Join(H, client, Code, Uids[index], Password, Uids, remote: false);
            return client;
        }

        public async Task<HolderLaunchRoomReply> Save(GatewayHandlerContext owner, HolderLaunchSettings settings, bool managed = true)
        {
            var saved = await HolderOp(H, owner, new(Code, "save", settings, Managed: managed));
            Assert.True(saved.Accepted, saved.Message);
            return saved;
        }

        public Task StopPurchase(GatewayHandlerContext owner, string target) => H.Ops.SendRemoteCommandAsync(owner, new RemoteCommand
        {
            Cmd = "stop", Sender = Uids[0], SenderUid = Uids[0], RoomCode = Code, Target = [target],
            CommandId = Guid.NewGuid().ToString("N"), Params = new() { ["stopScope"] = JsonSerializer.SerializeToElement("all") }
        });

        public async Task<HolderInstruction?> Sync(GatewayHandlerContext holder)
        {
            var reply = await HolderOp(H, holder, new(Code, "sync", Managed: true));
            Assert.True(reply.Accepted, reply.Message);
            return reply.Instruction;
        }

        public void EnableSessionClose()
        {
            var actions = _actions.Select((a, i) => a with { Uid = Uids[4 + i], CloseKind = "session" }).ToArray();
            Assert.Null(_broker.Poll(_device.DeviceId, _device.Token, new(actions, null, true, SupportsManagement: true))!.Job);
        }

        public HostLaunchJob? Poll(HostLaunchReceipt? receipt = null)
        {
            Assert.True(H.Ops.RefreshHolderLaunch(_scope));
            return _broker.Poll(_device.DeviceId, _device.Token, new(_actions, receipt, true))!.Job;
        }

        public HostLaunchJob ConfirmDeviceStartOfE()
        {
            var job = Assert.IsType<HostLaunchJob>(Poll());
            Assert.Equal(E.ActionId, job.ActionId);
            Assert.Null(Poll(new(job.RequestId, true)));
            return job;
        }

        public void Advance(int seconds) => _clock.Now = _clock.Now.AddSeconds(seconds);
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private static async Task<GatewayHandlerContext> Client(GatewayTestHarness h)
    {
        var ctx = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(ctx, GatewayTestHarness.HelloEnvelope());
        return ctx;
    }

    private static async Task Join(GatewayTestHarness h, GatewayHandlerContext ctx, string roomCode, string uid,
        string password, string[] allowedUids, bool remote, string? instance = null)
    {
        Assert.True((await Command<ControlRoomPlayersResult>(h, ctx, "control.joinRoom", new
        {
            roomCode, playerUid = uid, playerName = uid, password, allowedUids, requireReady = true,
            clientInstanceId = instance ?? ctx.ConnectionId, isRemote = remote
        })).Success);
        Assert.True((await Command<ControlRoomPlayersResult>(h, ctx, "control.readyRoom", new
        { status = new ControlStatus { RoomCode = roomCode, PlayerUid = uid } })).Success);
    }

    private static Task<HolderLaunchRoomReply> HolderOp(GatewayTestHarness h, GatewayHandlerContext ctx, HolderLaunchRoomRequest request)
        => Command<HolderLaunchRoomReply>(h, ctx, "control.holderLaunch", new { request });

    private static async Task<T> Command<T>(GatewayTestHarness h, GatewayHandlerContext ctx, string name, object payload) where T : class
    {
        var reply = await h.Dispatcher.DispatchAsync(ctx, new GatewayEnvelope
        {
            Name = name, Type = GatewayProtocol.MessageTypes.Command, RequestId = Guid.NewGuid().ToString("N"),
            Payload = GatewayEnvelope.ToPayload(payload)
        });
        Assert.Null(GatewayTestHarness.ErrorCode(reply));
        return Assert.IsType<T>(reply.Payload!.Deserialize<T>(GatewayJson.Options));
    }
}
