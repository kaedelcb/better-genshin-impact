using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class HolderLaunchRoomIntegrationTests
{
    [Fact]
    public async Task MemberEditsAnotherRoomWithoutJoiningItOrLaunchingHolders()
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
            var settings = new PurchaseRoomSettings([.. uids[4..]], 12, 34, 56, 78);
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
            Assert.Empty(h.RoomManager.GetControlRoomPlayers("CTRL_" + b));
            Assert.Null(h.RoomManager.GetRemoteUidByConnectionId("CTRL_" + b, editor.ConnectionId));
            Assert.Null(auth.GetPurchaseRoom(a).Settings);
            Assert.Equal(editor.ConnectionId, Assert.Single(h.RoomManager.GetControlRoomPlayers("CTRL_" + a)).ConnectionId);
            Assert.False((await Launch(new(b), "wrong")).Accepted);
            Assert.False((await Launch(new(a))).Accepted);
            Assert.False((await Launch(new(b, "pair"))).Accepted);
            Assert.False((await Launch(new(b, "start"))).Accepted);
            Assert.Equal(3, (await Launch(new(b))).Rows!.Count);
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
            Assert.Null(Poll(new(job.RequestId, true)));
            var client = await Client(h);
            await Join(h, client, room, ids[2], password, ids, false);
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

    private static async Task<GatewayHandlerContext> Client(GatewayTestHarness h)
    {
        var ctx = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(ctx, GatewayTestHarness.HelloEnvelope());
        return ctx;
    }

    private static async Task Join(GatewayTestHarness h, GatewayHandlerContext ctx, string roomCode, string uid,
        string password, string[] allowedUids, bool remote)
    {
        Assert.True((await Command<ControlRoomPlayersResult>(h, ctx, "control.joinRoom", new
        {
            roomCode, playerUid = uid, playerName = uid, password, allowedUids, requireReady = true,
            clientInstanceId = ctx.ConnectionId, isRemote = remote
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
