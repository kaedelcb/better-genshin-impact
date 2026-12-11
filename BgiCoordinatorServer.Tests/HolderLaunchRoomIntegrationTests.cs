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
