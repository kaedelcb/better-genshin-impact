using System.IO;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    [Fact]
    public async Task MemberSettingsUseRealGatewayAndOnlyTheSelectedInstanceReceivesTheRequest()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        await using var server = CreateLogServer(root, new BgiCoordinatorServer.Services.ControlRoomAuth(root), trackCapabilities: true);
        await server.StartAsync(ct);
        var url = server.Urls.Single();
        const string a = "100000001", b = "100000002", c = "100000003", pwd = "fixture-only";
        List<string> members = [a, b, c];
        await using var seed = new MhaGatewayClient();
        await seed.ConnectAsync(url, true, ct, useUnifiedRoomServer: false);
        var reply = await seed.InvokeCommandAsync("control.createRoom", new { playerUid = a, password = pwd, roomType = "hoeing", allowedUids = members }, ct: ct);
        Assert.True(reply.Payload!["created"]!.GetValue<bool>());
        var code = reply.GetString("roomCode");
        var rules = await AssistantRoomOwnership.ReadExecutionRulesAsync(url, b, code, pwd, true, ct);
        Assert.NotNull(rules);
        await using var sender = new SignalRClient();
        await using var target = new SignalRClient();
        await using var peer = new SignalRClient();
        foreach (var (client, uid) in new[] { (sender, b), (target, c), (peer, a) })
            await client.ConnectAsync(url, code, pwd, uid, uid, members, clientInstanceId: uid,
                bypassSystemProxy: true, cancellationToken: ct, useUnifiedRoomServer: false);
        var requests = 0;
        var unsolicited = 0;
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.MemberSettingsReceived += env => { if (env.Name.StartsWith("execution.member.")) Interlocked.Increment(ref unsolicited); };
        target.MemberSettingsReceived += env =>
        {
            if (env.Name != "execution.member.requested") return;
            Interlocked.Increment(ref requests);
            received.TrySetResult(env.Payload!["request"]!["id"]!.GetValue<string>());
        };
        var id = Guid.NewGuid().ToString("N");
        var machine = HostMachineIdentity.Current;
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.RequestMemberSettingsAsync(
            new(id, code, c, "old", machine, rules!.Registration, "save", "{}"), ct));
        var pending = sender.RequestMemberSettingsAsync(new(id, code, c, c, machine, rules!.Registration, "save", "{}"), ct);
        Assert.Equal(id, await received.Task.WaitAsync(ct));
        await peer.ReplyMemberSettingsAsync(new(id, code, c, c, machine, "ok", "wrong"));
        Assert.False(pending.IsCompleted);
        await target.ReplyMemberSettingsAsync(new(id, code, c, c, machine, "ok", "confirmed"));
        Assert.Equal("confirmed", (await pending).Payload);
        Assert.Equal(1, requests);
        Assert.Equal(0, unsolicited);
        await server.StopAsync(ct);
    }
}
