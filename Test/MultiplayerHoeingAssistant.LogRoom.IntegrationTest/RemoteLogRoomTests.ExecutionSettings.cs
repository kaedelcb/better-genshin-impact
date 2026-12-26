using System.IO;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    [Fact]
    public async Task FourMemberSettingsGatewayMeasuresBothDirectionsWithoutBroadcastingWrites()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        await using var server = CreateLogServer(root, new BgiCoordinatorServer.Services.ControlRoomAuth(root), trackCapabilities: true);
        await server.StartAsync(ct);
        var url = server.Urls.Single();
        const string pwd = "fixture-only";
        List<string> members = ["100000001", "100000002", "100000003", "100000004"];
        await using var seed = new MhaGatewayClient();
        await seed.ConnectAsync(url, true, ct, useUnifiedRoomServer: false);
        var created = await seed.InvokeCommandAsync("control.createRoom", new { playerUid = members[0], password = pwd, roomType = "hoeing", allowedUids = members }, ct: ct);
        var code = created.GetString("roomCode");
        var rules = await AssistantRoomOwnership.ReadExecutionRulesAsync(url, members[0], code, pwd, true, ct);
        var clients = members.Select(_ => new SignalRClient()).ToArray();
        var calls = new int[4];
        var machine = HostMachineIdentity.Current;
        try
        {
            for (var i = 0; i < clients.Length; i++)
            {
                var index = i;
                var uid = members[index];
                var client = clients[index];
                await client.ConnectAsync(url, code, pwd, uid, uid, members, clientInstanceId: uid,
                    bypassSystemProxy: true, cancellationToken: ct, useUnifiedRoomServer: false);
                client.MemberSettingsReceived += env =>
                {
                    if (env.Name != "execution.member.requested") return;
                    Interlocked.Increment(ref calls[index]);
                    var request = env.Payload!["request"]!;
                    _ = client.ReplyMemberSettingsAsync(new(request["id"]!.GetValue<string>(), code, uid, uid, machine, "ok", request["payload"]!.GetValue<string>()));
                };
            }
            foreach (var source in new[] { 0, 1 })
            {
                var samples = new List<double>();
                var uid = members[1 - source];
                for (var i = 0; i < 30; i++)
                {
                    var data = "{\"pickupDelay\":" + (100 + i) + "}";
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var reply = await clients[source].RequestMemberSettingsAsync(new(Guid.NewGuid().ToString("N"), code, uid, uid, machine, rules!.Registration, "save", data), ct);
                    Assert.Equal("ok", reply.Status);
                    Assert.Equal(data, reply.Payload);
                    samples.Add(clock.Elapsed.TotalMilliseconds);
                }
                samples.Sort();
                Console.WriteLine($"网关定向回环 {source} → {1 - source} · 30 次 · 失败 0 · 未知 0 · P95 {samples[28]:F2} ms · 最大 {samples[^1]:F2} ms");
                Assert.InRange(samples[28], 0, 2000);
            }
            Assert.Equal(new[] { 30, 30, 0, 0 }, calls);
        }
        finally
        {
            foreach (var client in clients) await client.DisposeAsync();
            await server.StopAsync(CancellationToken.None);
        }
    }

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
