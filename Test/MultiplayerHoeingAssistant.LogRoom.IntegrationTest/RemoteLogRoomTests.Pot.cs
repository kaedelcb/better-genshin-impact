using System.IO;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    // 真实的助手网关和协调服；只代替游戏给出各端的准备及退队事实。
    [Fact]
    public async Task PotRoomAcrossAssistantGatewayUsesNoGroupAndWaitsForRealRelease()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        await using var server = CreateLogServer(root, new BgiCoordinatorServer.Services.ControlRoomAuth(root), trackCapabilities: true);
        await server.StartAsync(ct);
        var url = server.Urls.Single();
        const string a = "100000001", b = "100000002", pwd = "pot-fixture";
        List<string> members = [a, b];
        await using var editor = new MhaGatewayClient();
        await editor.ConnectAsync(url, true, ct, useUnifiedRoomServer: false);
        var creation = new { playerUid = a, password = pwd, roomType = "pot", allowedUids = members,
            gameNicknames = new Dictionary<string, string> { [a] = "主号甲", [b] = "小号乙" } };
        var created = await editor.InvokeCommandAsync("control.createRoom", creation, ct: ct);
        Assert.True(created.Payload!["created"]!.GetValue<bool>());
        var code = created.GetString("roomCode");
        Assert.Equal("pot", created.GetString("roomType"));
        await AssistantRoomOwnership.SavePotSettingsAsync(url, a, code, pwd, true, new([b], false, true, 1), () => { });
        var read = await AssistantRoomOwnership.ReadMemberRoomAsync(url, b, code, pwd, true, ct);
        Assert.Equal(b, Assert.Single(read.PotSettings!.HolderUids));
        Assert.False(read.PotSettings.MainWorlds);
        var repeated = await editor.InvokeCommandAsync("control.createRoom", creation, ct: ct);
        Assert.False(repeated.Payload?["created"]?.GetValue<bool>() == true);
        await using var main = new SignalRClient();
        await using var holder = new SignalRClient();
        foreach (var (client, uid) in new[] { (main, a), (holder, b) })
        {
            await client.ConnectAsync(url, code, pwd, uid, uid, members, clientInstanceId: uid,
                bypassSystemProxy: true, cancellationToken: ct, useUnifiedRoomServer: false);
            Assert.True(client.SupportsPot);
            await client.ReportControlStatusAsync(new ControlStatus { PlayerUid = uid, PlayerName = uid, RoomCode = code,
                TaskStatusAvailable = true, BgiStatus = "running" });
        }
        var reply = await main.SyncPotAsync(new(code, "manual", "fixture", [a]), ct);
        Assert.True(reply?.Accepted, reply?.Reason);
        Assert.NotNull(reply!.Assignment);
        var round = reply.Assignment!.Round;
        Assert.Equal(b, round.HostUid);
        Assert.True(round.HostStandby);
        Assert.Equal("主号甲", round.MemberNames[a]);
        var id = round.RoundId;
        Assert.Equal(id, (await holder.SyncPotAsync(new(code), ct))!.Assignment!.Round.RoundId);
        Assert.False((await main.SyncPotAsync(new(code, Report: new(id, "prepared", Manifest: "same")), ct))!.Assignment!.Permit);
        Assert.True((await holder.SyncPotAsync(new(code, Report: new(id, "prepared", Manifest: "same")), ct))!.Assignment!.Permit);
        Assert.True((await main.SyncPotAsync(new(code), ct))!.Assignment!.Permit);
        Assert.True((await main.SyncPotAsync(new(code, Report: new(id, "released", "completed")), ct))!.View!.Active);
        var settled = (await holder.SyncPotAsync(new(code, Report: new(id, "released", "completed")), ct))!.View!;
        Assert.False(settled.Active);
        Assert.Equal(1, settled.Members.Single(m => m.Uid == a).Completed);
        Assert.Equal("今日已用", settled.Members.Single(m => m.Uid == b).WorldState);
        Assert.Null((await main.SyncPotAsync(new(code, "manual", "repeat", [a]), ct))!.Assignment);
    }
}
