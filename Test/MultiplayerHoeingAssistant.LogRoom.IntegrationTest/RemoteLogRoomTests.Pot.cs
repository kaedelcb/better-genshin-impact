using System.IO;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    [Fact]
    public async Task ChuanSanExecutorReadsAndWritesOnlyCurrentRoomThroughGateway()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        await using var server = CreateLogServer(root, new BgiCoordinatorServer.Services.ControlRoomAuth(root), trackCapabilities: true);
        await server.StartAsync(ct);
        var url = server.Urls.Single();
        const string uid = "100000001", pwd = "fixture-only";
        await using var editor = new MhaGatewayClient();
        await editor.ConnectAsync(url, true, ct, useUnifiedRoomServer: false);
        async Task<AssistantRoomProfile> Create(string id, string other, int worlds)
        {
            List<string> members = [uid, other];
            var reply = await editor.InvokeCommandAsync("control.createRoom", new
            {
                playerUid = uid, password = pwd, roomType = "chuansan", allowedUids = members,
                chuanSanSettings = new { mainUids = members, holdersPerGroup = 2, holderWorlds = worlds,
                    mainWorlds = true, holdersFollow = false, prepareNext = true, stopOnAllExp = false }
            }, ct: ct);
            Assert.True(reply.Payload!["created"]!.GetValue<bool>());
            return new() { Id = id, Name = id, RoomCode = reply.GetString("roomCode"), ServerUrl = url,
                Password = pwd, TeamUids = members, RoomType = "chuansan" };
        }
        var a = await Create("甲", "100000002", 5);
        var b = await Create("乙", "100000003", 30);
        var vm = new ViewModels.MainViewModel();
        var config = new AssistConfig { PlayerUid = uid, ClientInstanceId = "executor-a", BypassSystemProxy = true,
            RoomProfiles = [a, b], ActiveRoomProfileId = a.Id };
        SetField(vm, "_config", config);
        SetField(vm, "_configManager", new AssistConfigManager());
        void Select(AssistantRoomProfile profile)
        {
            config.ActiveRoomProfileId = profile.Id;
            profile.ApplyTo(config);
            vm.RoomCode = profile.RoomCode;
        }
        Select(a);
        var request = new RemoteCenterRequest { Operation = "room.chuansan.get", TargetInstanceId = config.ClientInstanceId,
            ExpectedMachineId = HostMachineIdentity.Current };
        var read = await vm.ExecuteChuanSanSettingsAsync(request);
        Assert.Equal("ok", read.Status);
        Assert.DoesNotContain(pwd, read.PayloadJson!);
        var snapshot = System.Text.Json.JsonDocument.Parse(read.PayloadJson!).RootElement.GetProperty("Room");
        Assert.Equal(5, snapshot.GetProperty("ChuanSanSettings").GetProperty("HolderWorlds").GetInt32());
        var settings = (await AssistantRoomOwnership.ReadMemberRoomAsync(url, uid, a.RoomCode, pwd, true, ct)).ChuanSanSettings!;
        request.Operation = "room.chuansan.save";
        request.ExpectedRevision = snapshot.GetProperty("ChuanSanRevision").GetString();
        request.PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { ProfileId = a.Id, Settings = settings with { HolderWorlds = 12 } });
        Select(b);
        Assert.Equal("rejected", (await vm.ExecuteChuanSanSettingsAsync(request)).Status);
        Select(a);
        request.TargetInstanceId = "executor-b";
        Assert.Equal("rejected", (await vm.ExecuteChuanSanSettingsAsync(request)).Status);
        request.TargetInstanceId = config.ClientInstanceId;
        Assert.Equal("ok", (await vm.ExecuteChuanSanSettingsAsync(request)).Status);
        Assert.Equal(12, (await AssistantRoomOwnership.ReadMemberRoomAsync(url, uid, a.RoomCode, pwd, true, ct)).ChuanSanSettings!.HolderWorlds);
        Assert.Equal(30, (await AssistantRoomOwnership.ReadMemberRoomAsync(url, uid, b.RoomCode, pwd, true, ct)).ChuanSanSettings!.HolderWorlds);
    }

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
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holder.MemberSettingsReceived += message =>
        {
            if (message.Name == "execution.settings.changed" && message.RoomCode == code) changed.TrySetResult();
        };
        await AssistantRoomOwnership.SavePotSettingsAsync(url, a, code, pwd, true, new([b], false, true, 2), () => { }, read.PotSettings);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        var refreshed = await AssistantRoomOwnership.ReadMemberRoomAsync(url, b, code, pwd, true, ct);
        Assert.Equal(2, refreshed.PotSettings!.Limit);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AssistantRoomOwnership.SavePotSettingsAsync(url, a, code, pwd, true,
            new([b], false, true, 3), () => { }, read.PotSettings));
        await AssistantRoomOwnership.SavePotSettingsAsync(url, a, code, pwd, true, read.PotSettings, () => { }, refreshed.PotSettings);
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
