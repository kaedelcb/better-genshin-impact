using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class HostedLaunchTests
{
    private static readonly LocalHostPair Binding = new("http://127.0.0.1:32123", "test", "deviceA", "fixture", "roomA");
    private static readonly LocalHostAction Action = new("actionA", "test RDP", "", "", false,
        Uid: "11001", AllowedDeviceIds: [Binding.DeviceId], HostedTarget: new("accountA", "revisionA"));
    private static readonly HostLaunchJob Job = new("requestA", Action.Id, new("holder", 120),
        Uid: Action.Uid, RoomCode: Binding.RoomCode, LeaseId: "leaseA");

    [Fact]
    public async Task HostedStartUsesLocalTargetOnceAndDoesNotPublishItsIdentifiers()
    {
        using var data = new Fixture();
        using var transport = new RoomTransport { Job = Job };
        var attempts = new List<HostedLaunchTarget>();
        using var agent = data.Create(transport, (target, allowed, _) =>
        {
            Assert.True(allowed());
            attempts.Add(target);
            return Task.FromResult(new HostedLaunchResult(HostedLaunchOutcome.Connected, "test"));
        });
        Assert.True(await agent.PollAsync(Binding, default));
        Assert.True(await agent.PollAsync(Binding, default));
        Assert.Equal(Action.HostedTarget, Assert.Single(attempts));
        Assert.True(transport.Last!.Receipt!.Started);
        Assert.Equal(Job.RequestId, transport.Last.Receipt.RequestId);
        Assert.Equal(Action.Uid, Assert.Single(transport.Last.Actions).Uid);
        Assert.Equal(LocalHostRunState.Started, agent.Settings.Runs[Action.Id].State);
    }

    [Fact]
    public async Task WrongRoomUidAndCloseCannotReachTheHostedExecutor()
    {
        using var data = new Fixture();
        using var transport = new RoomTransport();
        using var agent = data.Create(transport, (_, _, _) => throw new InvalidOperationException("must not dispatch"));
        foreach (var job in new[]
        {
            Job with { RequestId = "wrongUid", Uid = "11002" },
            Job with { RequestId = "wrongRoom", RoomCode = "roomB" },
            Job with { RequestId = "wrongClosing", Operation = "close" },
        })
        {
            transport.Job = job;
            Assert.True(await agent.PollAsync(Binding, default));
            Assert.False(agent.Settings.Pairings.Single().Receipt!.Started);
            Assert.Equal("stale", agent.Settings.Pairings.Single().Receipt!.Result);
        }
        Assert.Empty(agent.Settings.Runs);
    }

    [Fact]
    public async Task SlowerConnectionDoesNotHoldTheGateAndPauseDoesNotGetRolledBack()
    {
        using var data = new Fixture();
        using var transport = new RoomTransport { Job = Job };
        var entered = new TaskCompletionSource<Func<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HostedLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var agent = data.Create(transport, (_, allowed, _) => { entered.SetResult(allowed); return release.Task; });
        var work = Task.Run(() => agent.PollAsync(Binding, default));
        try
        {
            var allowed = await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(agent.TrySuspendHosted());
            await Task.Run(() => agent.SetRoomPaused(Binding.DeviceId, true)).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(allowed());
        }
        finally { release.TrySetResult(new(HostedLaunchOutcome.NotStarted, "canceled before dispatch")); }
        Assert.True(await work.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.True(agent.Settings.Pairings.Single().Paused);
        Assert.Empty(agent.Settings.Runs);
        Assert.True(agent.TrySuspendHosted());
    }

    [Fact]
    public async Task UnknownResultAndReopenNeverRepeatTheSameRequest()
    {
        using var data = new Fixture();
        using (var first = new RoomTransport { Job = Job })
        using (var agent = data.Create(first, (_, _, _) => Task.FromResult(new HostedLaunchResult(HostedLaunchOutcome.Unknown, "not confirmed"))))
        {
            Assert.False(await agent.PollAsync(Binding, default));
            Assert.Null(agent.Settings.Pairings.Single().Receipt);
            Assert.Equal(LocalHostRunState.Starting, agent.Settings.Runs[Action.Id].State);
        }
        using var second = new RoomTransport { Job = Job };
        using var reopened = data.Create(second, (_, _, _) => throw new InvalidOperationException("must not replay"));
        await reopened.PollAsync(Binding, default);
        Assert.Equal(LocalHostRunState.Starting, reopened.Settings.Runs[Action.Id].State);
    }

    private sealed class RoomTransport : HttpMessageHandler
    {
        internal HostLaunchJob? Job;
        internal HostLaunchPoll? Last;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("accountA", content);
            Assert.DoesNotContain("revisionA", content);
            Last = JsonSerializer.Deserialize<HostLaunchPoll>(content, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new HostLaunchNext(Job, Binding.RoomCode)) };
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hosted-launch-");
        internal HostLaunchAgent Create(HttpMessageHandler transport,
            Func<HostedLaunchTarget, Func<bool>, CancellationToken, Task<HostedLaunchResult>> action)
        {
            var path = Path.Combine(_root.FullName, "settings.json");
            if (!File.Exists(path))
                File.WriteAllText(path, JsonSerializer.Serialize(new LocalHostSettings("", "", "", "", [Action]) { Pairings = [Binding] }));
            return new HostLaunchAgent(path, transport, null, action);
        }
        public void Dispose() => _root.Delete(recursive: true);
    }
}
