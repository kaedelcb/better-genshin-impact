using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class HostLaunchCompatibilityTests
{
    [Fact]
    public void LegacySettingsAreLoadedWithoutOverwritingAndPairingSurvivesLocalChanges()
    {
        var dir = Directory.CreateTempSubdirectory("holder-legacy-");
        try
        {
            var path = Path.Combine(dir.FullName, "fixture.json");
            var device = Guid.NewGuid().ToString("N");
            var action = Guid.NewGuid().ToString("N");
            var original = JsonSerializer.Serialize(new { Server = "https://example.invalid", Name = "隔离宿主",
                DeviceId = device, Token = "fixture", Actions = new[] { new { Id = action, Name = "E", Path = "fixture.exe", Arguments = "", Batch = false } } });
            File.WriteAllText(path, original);
            using (var agent = new HostLaunchAgent(path))
            {
                Assert.Null(agent.LoadError);
                Assert.Equal(original, File.ReadAllText(path));
                Assert.Equal(device, Assert.Single(agent.Settings.Pairings).DeviceId);
                Assert.Null(Assert.Single(agent.Settings.Actions).CloseKind);
                agent.Paused = true;
            }
            using var reopened = new HostLaunchAgent(path);
            Assert.True(reopened.Paused);
            Assert.Equal(device, Assert.Single(reopened.Settings.Pairings).DeviceId);
            Assert.Equal(action, Assert.Single(reopened.Settings.Actions).Id);
        }
        finally { dir.Delete(recursive: true); }
    }

    private sealed class DeviceTransport : HttpMessageHandler
    {
        internal HostLaunchJob? Job;
        internal HostLaunchPoll? Last;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var first = request.RequestUri!.AbsolutePath.Contains("deviceA");
            var data = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("fixture.exe", data);
            Last = JsonSerializer.Deserialize<HostLaunchPoll>(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = System.Net.Http.Json.JsonContent.Create(new HostLaunchNext(Job, first ? "roomA" : "roomB"))
            };
        }
    }

    [Fact]
    public async Task CrossRoomPacingAndCloseAreCheckedLocallyIncludingAfterRestart()
    {
        var directory = Directory.CreateTempSubdirectory("managed-holder-");
        try
        {
            var file = Path.Combine(directory.FullName, "fixture.exe");
            var path = Path.Combine(directory.FullName, "isolated.json");
            File.WriteAllBytes(file, []);
            LocalHostPair a = new("https://example.invalid", "桌面", "deviceA", "a", "roomA");
            LocalHostPair b = new("https://example.invalid", "桌面", "deviceB", "b", "roomB");
            LocalHostAction e = new("E", "E", file, "startE", false, "custom", "11001", [a.DeviceId], new(file, "stopE", false));
            LocalHostAction f = new("F", "F", file, "startF", false);
            File.WriteAllText(path, JsonSerializer.Serialize(new LocalHostSettings("", "", "", "", [e, f]) { Pairings = [a, b] }));
            var calls = new List<string>();
            bool Simulate(LocalHostCommand command) { calls.Add(command.Arguments); return true; }
            var transport = new DeviceTransport();
            HostLaunchPolicy pacing = new("purchase-holder", 60);
            var job = new HostLaunchJob("job-e", "E", pacing, Uid: "11001", RoomCode: "roomA", LeaseId: "lease-e");
            using (var agent = new HostLaunchAgent(path, transport, Simulate))
            {
                transport.Job = job;
                Assert.True(await agent.PollAsync(a, default));
                Assert.Equal("custom", transport.Last!.Actions[0].CloseKind);
                transport.Job = new("job-f", "F", pacing, Uid: "11002", RoomCode: "roomB", LeaseId: "lease-f");
                await agent.PollAsync(b, default);
                Assert.Null(transport.Last!.Actions[0].CloseKind);
                Assert.True(agent.Settings.Pairings[1].Receipt!.Deferred);
                Assert.Equal(new[] { "startE" }, calls);
            }
            transport = new DeviceTransport { Job = job };
            using var resumed = new HostLaunchAgent(path, transport, Simulate);
            await resumed.PollAsync(a, default);
            Assert.Single(calls);
            transport.Job = new("bad", "E", Operation: "close", Uid: "11001", RoomCode: "roomA", LeaseId: "wrong");
            await resumed.PollAsync(a, default);
            Assert.Equal("stale", resumed.Settings.Pairings[0].Receipt!.Result);
            transport.Job = new("stop", "E", Operation: "close", Uid: "11001", RoomCode: "roomA", LeaseId: "lease-e");
            await resumed.PollAsync(a, default);
            await resumed.PollAsync(a, default);
            Assert.Equal("closeSent", resumed.Settings.Pairings[0].Receipt!.Result);
            Assert.Equal(new[] { "startE", "stopE" }, calls);
            var logs = Directory.EnumerateFiles(Path.Combine(directory.FullName, "log"), "host_launcher.*.log", SearchOption.AllDirectories)
                .Select(File.ReadAllText).ToArray();
            var own = string.Join("\n", logs.Where(text => text.Contains("[房间 roomA]")));
            Assert.Contains("收到启动请求 UID=11001 请求=job-e", own);
            Assert.Contains("关闭授权或本次启动归属不符", own);
            Assert.Contains("关闭动作已发出，退出待确认", own);
            Assert.Contains("重复请求，复用原回执", own);
            Assert.DoesNotContain("job-f", own);
            Assert.DoesNotContain("fixture.exe", own);
            Assert.DoesNotContain("startE", own);
            Assert.DoesNotContain("stopE", own);
            Assert.DoesNotContain("lease-e", own);
            Assert.Contains(logs, text => text.Contains("[房间 roomB]") && text.Contains("job-f"));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(null, false, 0)]
    [InlineData("different", false, 0)]
    [InlineData("previous", true, 0)]
    [InlineData("previous", false, 1)]
    public async Task ConfirmedConnectionReplacesOnlyItsOwnStartupWait(string? lease, bool cooling, int calls)
    {
        var dir = Directory.CreateTempSubdirectory("holder-rejoin-");
        try
        {
            var path = Path.Combine(dir.FullName, "launcher.json");
            var file = Path.Combine(dir.FullName, "fixture.exe");
            File.WriteAllBytes(file, []);
            LocalHostPair pair = new("https://example.invalid", "desk", "deviceA", "token", "roomA");
            LocalHostAction action = new("E", "E", file, "", false);
            var now = DateTimeOffset.UtcNow;
            var settings = new LocalHostSettings("", "", "", "", [action], cooling ? new() { ["purchase-holder"] = now.AddMinutes(1) } : null)
            {
                Pairings = [pair], Runs = new() { [action.Id] = new(pair.DeviceId, pair.RoomCode, "11001", "previous", "prior",
                    now.AddSeconds(cooling ? -20 : -66), LocalHostRunState.Started, false) }
            };
            File.WriteAllText(path, JsonSerializer.Serialize(settings));
            var transport = new DeviceTransport { Job = new("retry", action.Id, new("purchase-holder", 60),
                Uid: "11001", RoomCode: pair.RoomCode, LeaseId: "retry", ReplacesConnectedLease: lease) };
            var count = 0;
            using var agent = new HostLaunchAgent(path, transport, _ => { count++; return true; });
            await agent.PollAsync(pair, default);
            Assert.Equal(calls, count);
            Assert.Equal(cooling, agent.Settings.Pairings.Single().Receipt!.Deferred);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void OnlyStartForTheExactProfileIsEligibleBeforeJoining()
    {
        var request = new HolderInstruction("request", "start", "11001", "room-b", "offline", true, true, true);
        Assert.True(MainViewModel.MatchesManagedHolder(request, "11001", "room-b", true));
        Assert.False(MainViewModel.MatchesManagedHolder(request, "11002", "room-b", true));
        Assert.False(MainViewModel.MatchesManagedHolder(request, "11001", "room-a", true));
        Assert.False(MainViewModel.MatchesManagedHolder(request with { Operation = "stop" }, "11001", "room-b", true));
        Assert.False(MainViewModel.MatchesManagedHolder(null, "11001", "room-b", false));
    }
}
