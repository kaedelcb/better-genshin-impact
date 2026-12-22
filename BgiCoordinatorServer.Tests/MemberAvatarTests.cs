using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Microsoft.Extensions.Logging.Abstractions;
using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public class MemberAvatarTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bgi-member-avatar-" + Guid.NewGuid().ToString("N"));
    private MemberAvatarStore NewStore() => new(_root, NullLogger<MemberAvatarStore>.Instance);

    [Fact]
    public void CustomImage_IsLosslesslyEncodedAndReplaced_AndSurvivesRestart()
    {
        var store = NewStore();
        byte[] pixels = new byte[MemberAvatarCatalog.PixelBytes];
        new Random(42).NextBytes(pixels);
        store.Set("member-a", "custom", pixels, "#6FD8CE");
        var avatar = Assert.IsType<MemberAvatar>(store.Get("member-a"));
        Assert.True(MemberAvatarCatalog.IsCustom(avatar.Id));
        var image = Assert.IsType<byte[]>(store.GetImage(avatar.Id));
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, image[..8]);
        Assert.Equal(128, BinaryPrimitives.ReadInt32BigEndian(image.AsSpan(16, 4)));
        Assert.Equal(128, BinaryPrimitives.ReadInt32BigEndian(image.AsSpan(20, 4)));
        int idatLength = BinaryPrimitives.ReadInt32BigEndian(image.AsSpan(33, 4));
        using var input = new MemoryStream(image, 41, idatLength);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        var row = new byte[513];
        for (var y = 0; y < 128; y++)
        {
            zlib.ReadExactly(row);
            Assert.Equal(0, row[0]);
            Assert.Equal(pixels.AsSpan(y * 512, 512).ToArray(), row[1..]);
        }
        Assert.Equal(-1, zlib.ReadByte());
        var restarted = NewStore();
        Assert.Equal(avatar, restarted.Get("member-a"));
        Assert.Equal(image, restarted.GetImage(avatar.Id));
        Assert.Null(restarted.Get("member-b"));
        Assert.Throws<ArgumentException>(() => restarted.Set("member-a", "custom", new byte[15], "#6FD8CE"));
        Assert.Equal(avatar, restarted.Get("member-a"));
        restarted.Set("member-a", "10000002", null, null);
        Assert.Null(restarted.GetImage(avatar.Id));
        Assert.Equal("10000002", NewStore().Get("member-a")?.Id);
        Assert.Single(Directory.GetFiles(_root));
        restarted.Set("member-a", "", null, null);
        Assert.Null(NewStore().Get("member-a"));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Gateway_UpdatesOnlyJoinedRoomMember_AndPublishesSameUidAcrossRooms()
    {
        var store = NewStore();
        var h = new GatewayTestHarness(memberAvatars: store);
        GatewayHandlerContext pc = GatewayHandlerContext.V3("pc");
        GatewayHandlerContext monitor = GatewayHandlerContext.V3("monitor");
        GatewayHandlerContext web = GatewayHandlerContext.V3("web");
        GatewayHandlerContext peer = GatewayHandlerContext.V3("peer");
        foreach (var c in new[] { pc, monitor, web, peer })
            h.Tracker.CompleteHello(c.ConnectionId, new ClientHello { ClientKind = c == web ? "web" : "assistant", ProtocolVersion = 3 });
        // 使用显式建房和正常入房路径，监控端与网页各自使用房间授权。
        var a = h.Ops.CreateControlRoom(pc, "pw", "10001", ["10001"]);
        var b = h.Ops.CreateControlRoom(peer, "pw", "10001", ["10001", "10002"]);
        Assert.True(a.Success, a.Reason); Assert.True(b.Success, b.Reason);
        var room = a.RoomCode; var other = b.RoomCode;
        Assert.NotEqual(room, other);
        Assert.True((await h.Ops.JoinControlRoomAsync(pc, room, "pw", "10001", "成员")).Success);
        Assert.True((await h.Ops.JoinControlRoomAsync(monitor, room, "pw", "10001", "监控", isRemote: true)).Success);
        Assert.True((await h.Ops.JoinControlRoomAsync(web, room, "pw", "web_test", "成员")).Success);
        Assert.True((await h.Ops.JoinControlRoomAsync(peer, other, "pw", "10001", "成员")).Success);
        async Task<bool> Set(GatewayHandlerContext ctx, string code, string uid, string id, byte[]? pixels = null) =>
            (await h.Dispatcher.DispatchAsync(ctx, new GatewayEnvelope { Name = MemberAvatarCatalog.SetOperation,
                Type = GatewayProtocol.MessageTypes.Command, Payload = GatewayEnvelope.ToPayload(new { roomCode = code, targetUid = uid, id, pixels, ring = "#8FC1E8" }) }))
                .Payload?["success"]?.GetValue<bool>() == true;
        async Task<MemberAvatar?> Avatar(GatewayHandlerContext ctx, string code) =>
            Assert.Single((await h.Ops.GetControlRoomSnapshotAsync(ctx, code)).PlayersUpdate!.Players!, p => p.PlayerUid == "10001").Avatar;
        Assert.False(await Set(web, room, "10001", "10000002"));
        Assert.False(await Set(monitor, other, "10001", "10000002"));
        Assert.False(await Set(monitor, room, "99999", "10000002"));
        Assert.True(await Set(pc, room, "10001", "10000002"));
        Assert.Equal("10000002", (await Avatar(web, room))?.Id);
        var missingId = await h.Dispatcher.DispatchAsync(monitor, new GatewayEnvelope { Name = MemberAvatarCatalog.SetOperation,
            Type = GatewayProtocol.MessageTypes.Command, Payload = GatewayEnvelope.ToPayload(new { roomCode = room, targetUid = "10001" }) });
        Assert.False(missingId.Payload!["success"]!.GetValue<bool>());
        Assert.Equal("10000002", (await Avatar(web, room))?.Id);
        Assert.Equal(await Avatar(pc, room), await Avatar(peer, other));
        Assert.True(await Set(monitor, room, "10001", "custom", new byte[MemberAvatarCatalog.PixelBytes]));
        Assert.True(MemberAvatarCatalog.IsCustom((await Avatar(web, room))?.Id));
        Assert.Equal(await Avatar(web, room), await Avatar(peer, other));
        Assert.True(await Set(monitor, room, "10001", ""));
        Assert.Null(await Avatar(pc, room)); Assert.Null(await Avatar(peer, other));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
