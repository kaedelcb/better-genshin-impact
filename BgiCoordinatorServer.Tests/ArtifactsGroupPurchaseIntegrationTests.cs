using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class ArtifactsGroupPurchaseIntegrationTests
{
    private const string Password = "fixture-purchase";
    private static readonly string[] Uids = ["10001", "10002", "10003", "10004", "10005", "10006", "10007"];

    private static async Task<(GatewayTestHarness Harness, string Code, Dictionary<string, GatewayHandlerContext> Clients)> Room()
    {
        var h = new GatewayTestHarness();
        var clients = new Dictionary<string, GatewayHandlerContext>();
        foreach (var uid in Uids)
        {
            var ctx = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
            await h.Dispatcher.DispatchAsync(ctx, GatewayTestHarness.HelloEnvelope());
            clients[uid] = ctx;
        }
        var created = await Command<ControlRoomCreateResult>(h, clients[Uids[0]], "control.createRoom",
            new { playerUid = Uids[0], password = Password, allowedUids = Uids });
        Assert.True(created.Success);
        var code = created.RoomCode;
        foreach (var uid in Uids)
        {
            var joined = await Command<ControlRoomPlayersResult>(h, clients[uid], "control.joinRoom", new
            {
                roomCode = code, playerUid = uid, playerName = uid, password = Password,
                allowedUids = Uids, requireReady = true, clientInstanceId = clients[uid].ConnectionId
            });
            Assert.True(joined.Success);
            var ready = await Command<ControlRoomPlayersResult>(h, clients[uid], "control.readyRoom",
                new { status = new ControlStatus { RoomCode = code, PlayerUid = uid, BgiStatus = "running" } });
            Assert.True(ready.Success);
        }
        return (h, code, clients);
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

    [Fact]
    public async Task FourParticipantsAndEarlyHolderHandoffDoNotWaitForPreviousMainCompletion()
    {
        var (h, code, clients) = await Room();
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
        foreach (var holder in holders)
        {
            await Sync(Uids[0], events: [new(round, "report", new(PurchasePhase.ReleaseRequested, MemberUid: holder))]);
            await Sync(holder, events: [new(round, "report", new(PurchasePhase.Released)), new(round, "groupCompleted")]);
        }
        var second = await Sync(Uids[1]);
        var secondStart = Assert.Single(second.Instructions.Where(i => i.Kind == "StartRound"));
        Assert.NotEqual(round, secondStart.RoundId);
        Assert.Equal(Uids[1], second.View!.CurrentHostUid);
        Assert.Equal("Finishing", second.View.Members.Single(m => m.Uid == Uids[0]).State);
        var firstDone = await Sync(Uids[0], events: [new(round, "groupCompleted")]);
        Assert.Single(firstDone.Instructions.Where(i => i.Kind == "CompletionAction"));
        Assert.Equal(Uids[1], firstDone.View!.CurrentHostUid);
    }
}
