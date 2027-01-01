using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class PotRoomGatewayTests
{
    private const string Password = "test-password";

    [Fact]
    public async Task ConfirmedPotStartRejectsAReplacedExecutorBeforeCreatingTheBatch()
    {
        var clock = new Clock();
        var server = new Server(clock, new ControlRoomAuth());
        var room = await server.Room(["10001"], ["10002"]);
        var old = server.Client(room, "10001");
        await server.H.Ops.LeaveControlRoomAsync(old, room);
        var current = await server.Connect(room, "10001", machine: "new-machine");
        var view = (await server.Poll(room, "10001")).View!;
        var request = new PotSyncRequest(room, "manualConfirmed", "web-confirmed", ["10001"],
            ExpectedIntentVersion: view.IntentVersion,
            ConfirmedExecutors: [new("10001", "app-10001", "old-machine", old.ConnectionId)]);
        Assert.False((await server.Send<PotSyncReply>(current, "sync", request)).Accepted);
        Assert.Equal(view.IntentVersion, (await server.Poll(room, "10001")).View!.IntentVersion);
        Assert.True((await server.Send<PotSyncReply>(current, "sync", request with
        {
            ConfirmedExecutors = [new("10001", "app-10001", "new-machine", current.ConnectionId)]
        })).Accepted);
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 15, 19, 58, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Server(Clock clock, ControlRoomAuth auth, HostLaunchBroker? broker = null)
    {
        public readonly GatewayTestHarness H = new(controlTimeProvider: clock, controlRoomAuth: auth, hostLaunch: broker);
        public readonly Dictionary<(string Code, string Uid), GatewayHandlerContext> Clients = [];
        public GatewayHandlerContext Client(string code, string uid) => Clients[(code, uid)];
        public async Task<GatewayHandlerContext> Connect(string code, string uid, bool observer = false, string? instance = null, string machine = "")
        {
            var client = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
            var hello = await H.Dispatcher.DispatchAsync(client, new GatewayEnvelope
            {
                Name = GatewayProtocol.Names.SessionHello, Type = "command",
                Payload = GatewayEnvelope.ToPayload(new { clientKind = "assistant", clientVersion = "test", protocolVersion = 3, capabilities = new[] { "pot.v1" } })
            });
            Assert.Contains("pot.v1", hello.Payload!["capabilities"]!.Deserialize<string[]>()!);
            var joined = await H.Ops.JoinControlRoomAsync(client, code, Password, uid, "备注" + uid,
                isRemote: observer, clientInstanceId: instance ?? "app-" + uid, machineId: machine);
            Assert.True(joined.Success, joined.Reason);
            if (!observer)
            {
                Clients[(code, uid)] = client;
                await H.Ops.ReportControlStatusAsync(client, new ControlStatus { RoomCode = code, PlayerUid = uid,
                    ExpectedHoeingPlayers = 1, TaskStatusAvailable = true, BgiStatus = "running" });
            }
            return client;
        }

        public async Task<string> Room(string[] mains, string[] holders, bool mainWorlds = true, bool holderWorlds = true,
            int limit = 6, bool offlineHolders = false, bool nicknames = true)
        {
            string[] roster = [.. mains, .. holders];
            var created = auth.Create(Password, mains[0], roster, roomType: ControlRoomType.Pot,
                gameNicknames: nicknames ? roster.ToDictionary(uid => uid, uid => "游戏" + uid) : null);
            Assert.True(created.Success && created.Created, created.Reason);
            var code = created.RoomCode;
            var settings = H.Ops.ManagePotSettings(new(code, mains[0], Password, new([.. holders], mainWorlds, holderWorlds, limit)));
            Assert.True(settings.Accepted, settings.Reason);
            foreach (var uid in offlineHolders ? mains : roster) await Connect(code, uid);
            return code;
        }

        public async Task<T> Send<T>(GatewayHandlerContext client, string operation, object request)
        {
            var reply = await H.Dispatcher.DispatchAsync(client, new GatewayEnvelope
            {
                Name = "control.pot." + operation, Type = "command", RequestId = Guid.NewGuid().ToString("N"),
                Payload = GatewayEnvelope.ToPayload(new { request })
            });
            Assert.Null(GatewayTestHarness.ErrorCode(reply));
            return reply.Payload!.Deserialize<T>(GatewayJson.Options)!;
        }

        public async Task<PotSyncReply> Poll(string code, string uid, PotReport? report = null)
        {
            var response = await Send<PotSyncReply>(Client(code, uid), "sync", new PotSyncRequest(code, Report: report));
            Assert.True(response.Accepted, response.Reason);
            return response;
        }

        public async Task<PotSyncReply> Start(string code, string[] mains, string id = "manual", GatewayHandlerContext? from = null)
        {
            var reply = await Send<PotSyncReply>(from ?? Client(code, mains[0]), "sync", new PotSyncRequest(code, "manual", id, [.. mains]));
            Assert.True(reply.Accepted, reply.Reason);
            return reply;
        }

        public async Task Permit(string code, PotRound round)
        {
            var count = 0;
            foreach (var uid in round.MemberNames.Keys)
            {
                var order = (await Poll(code, uid)).Assignment!;
                Assert.Equal(round.RoundId, order.Round.RoundId);
                Assert.False(order.Permit || order.Cancel);
                var reply = await Poll(code, uid, new(round.RoundId, "prepared", Manifest: "routes-v1"));
                Assert.Equal(++count == round.MemberNames.Count, reply.Assignment!.Permit);
            }
            foreach (var uid in round.MemberNames.Keys)
                Assert.True((await Poll(code, uid, new(round.RoundId, "running"))).Assignment!.Permit);
        }

        public async Task<PotRoomView> Release(string code, PotRound round, string result = "completed")
        {
            PotSyncReply? last = null;
            foreach (var uid in round.MemberNames.Keys)
            {
                last = await Poll(code, uid, new(round.RoundId, "released", result));
                Assert.Null(last.Assignment);
            }
            return last!.View!;
        }
    }

    [Fact]
    public async Task OlderMemberWithoutExecutionSettingsStillReceivesOriginalPotAssignment()
    {
        var server = new Server(new Clock(), new ControlRoomAuth());
        var room = await server.Room(["a"], ["h"], mainWorlds: false, holderWorlds: true, limit: 1);
        server.H.Capabilities.UnsupportedCapabilities.Add((server.Client(room, "h").ConnectionId, RoomExecutionRules.Capability));
        await server.Start(room, ["a"]);
        var main = (await server.Poll(room, "a")).Assignment!.Round;
        var holder = (await server.Poll(room, "h")).Assignment!.Round;
        Assert.Equal(main.RoundId, holder.RoundId);
        Assert.Equal("h", main.HostUid);
        Assert.Null(main.ExecutionRulesJson);
        Assert.Null(holder.ExecutionRulesJson);
        Assert.Null(main.ExecutionEnvironmentUid);
        Assert.Null(holder.ExecutionEnvironmentUid);
        await server.Permit(room, main);
        var released = await server.Release(room, main);
        Assert.False(released.Active);
    }

    [Fact]
    public async Task AuthenticatedSettingsAndMonitoringNeverRegisterOrDispatchOrdinaryTasks()
    {
        var auth = new ControlRoomAuth();
        var s = new Server(new(), auth);
        var code = auth.Create(Password, "a", ["a", "b", "h"], roomType: ControlRoomType.Pot).RoomCode;
        var a = await s.Connect(code, "a");
        Assert.False(s.H.Ops.CreateControlRoom(a, Password, "a", ["a", "b", "h"], roomType: ControlRoomType.Hoeing).Created);
        var fresh = await s.Poll(code, "a");
        Assert.NotNull(fresh.Settings);
        Assert.Contains("尚未配置", fresh.View!.Summary);
        Assert.False((await s.H.Ops.ReportOnlineEventAsync(a, 1, true)).Success);
        Assert.False((await s.Send<PotSyncReply>(a, "sync", new PotSyncRequest(code, "manual", "early", ["a"]))).Accepted);
        Task<PotSettingsReply> Set(PotRoomSettings? settings = null, string password = Password, string uid = "a") =>
            s.Send<PotSettingsReply>(a, "settings", new PotSettingsRequest(code, uid, password, settings));
        Assert.False((await Set(password: "not-it")).Accepted);
        Assert.False((await Set(uid: "outside")).Accepted);
        foreach (var invalid in new PotRoomSettings[] { new(["outside"]), new(["a", "b", "h"]), new(["h", "h"]),
            new([], false, false), new([], false, true), new([], Limit: 7), new([], Limit: 0) }) Assert.False((await Set(invalid)).Accepted);
        Assert.True((await Set(new(["h"], false, true, 1))).Accepted);
        Assert.Equal("h", Assert.Single((await Set()).Settings!.HolderUids));
        Assert.True(s.H.Ops.SaveMemberGameNicknames(code, "a", Password, new() { ["a"] = "主号", ["h"] = "房主" }).Success);
        var h = await s.Connect(code, "h");
        var b = await s.Connect(code, "b");
        Assert.False((await s.Poll(code, "a")).View!.Active);
        Assert.Null(auth.UpdatePurchaseRoom(code, true, new(["h"])));
        Assert.Equal("hoeing_room_type_pot", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.H.Ops.BeginManualCoordinatedBatchAsync(a, "normal", ["a"], null))).Message);
        s.H.Capabilities.UnsupportedCapabilities.Add((b.ConnectionId, GatewayProtocol.PotCapability));
        Assert.False((await s.H.Ops.ReportOnlineEventAsync(b, 1, true)).Success);
        var monitor = await s.Connect(code, "a", true);
        var reply = await s.Start(code, ["a"], from: monitor);
        Assert.True(reply.View!.Active);
        Assert.Null(reply.Assignment);
        Assert.False((await Set(new([]))).Accepted);
        Assert.False(s.H.Ops.ChangeRegisteredRoomType(code, ControlRoomType.Hoeing).Success);
        var round = (await s.Poll(code, "h")).Assignment!.Round;
        Assert.Equal("房主", round.MemberNames["h"]);
        Assert.DoesNotContain("b", round.MemberNames.Keys);
        Assert.False((await s.Send<PotSyncReply>(monitor, "sync", new PotSyncRequest(code, Report: new(round.RoundId, "released", "rejected")))).Accepted);
        Assert.False((await s.Send<PotSyncReply>(h, "sync", new PotSyncRequest(code, "manual", "bad", ["h"]))).Accepted);
        var snapshot = RoomMonitorSnapshot.Create(s.H.RoomManager, DateTime.UtcNow, TimeSpan.FromSeconds(15), auth: auth,
            potRooms: s.H.Ops.GetPotRoomViews());
        Assert.Equal("pot", Assert.Single(snapshot.ControlRooms).Purpose);
        Assert.True(snapshot.ControlRooms.Single().Pot!.Active);
        var normal = auth.Create(Password, "z", ["z"], roomType: ControlRoomType.Auto).RoomCode;
        await s.Connect(normal, "z");
        var ordinary = await s.Poll(normal, "z");
        Assert.Null(ordinary.Settings);
        Assert.Null(ordinary.View);
    }

    [Theory]
    [InlineData(1, 1, false, 1, 1)]
    [InlineData(1, 6, false, 6, 6)]
    [InlineData(2, 4, true, 6, 12)]
    [InlineData(3, 3, true, 6, 18)]
    [InlineData(4, 3, true, 7, 24)]
    [InlineData(5, 1, false, 1, 3)]
    [InlineData(1, 1, true, 2, 2)]
    [InlineData(1, 0, true, 1, 1)]
    public async Task OneWorldAtATimeWithFrozenRostersAndIndividualCaps(int mainCount, int holderCount,
        bool mainWorlds, int expectedRounds, int participations)
    {
        var s = new Server(new(), new());
        var mains = Enumerable.Range(0, mainCount).Select(i => "m" + i).ToArray();
        var holders = Enumerable.Range(0, holderCount).Select(i => "h" + i).ToArray();
        var code = await s.Room(mains, holders, mainWorlds, nicknames: holderCount != 0);
        var first = await s.Start(code, mains);
        var view = first.View!;
        var visited = new HashSet<string>();
        var rounds = new HashSet<string>();
        while (view.Active)
        {
            var order = (await Task.WhenAll(mains.Select(uid => s.Poll(code, uid)))).First(r => r.Assignment != null).Assignment!;
            var round = order.Round;
            Assert.True(Guid.TryParseExact(round.RoundId, "N", out _));
            Assert.True(rounds.Add(round.RoundId));
            Assert.True(visited.Add(round.HostUid));
            Assert.Equal(holders.Contains(round.HostUid), round.HostStandby);
            if (mainCount == 1 && holderCount > 0 && visited.Count == 1 || !mainWorlds) Assert.True(round.HostStandby);
            Assert.InRange(round.MemberNames.Count, round.HostStandby ? 2 : 1, 4);
            Assert.Equal(round.HostStandby ? 1 : 0, round.MemberNames.Keys.Intersect(holders).Count());
            Assert.Contains(round.HostUid, round.MemberNames.Keys);
            await s.Permit(code, round);
            view = await s.Release(code, round);
            Assert.True(visited.Count <= expectedRounds);
        }
        Assert.Equal(expectedRounds, visited.Count);
        Assert.Equal(participations, view.Members.Sum(m => m.Completed));
        Assert.Equal(participations, view.Members.Sum(m => m.UsedToday));
        Assert.All(view.Members, member => Assert.InRange(member.UsedToday, 0, member.Holder ? 0 : 6));
        Assert.False((await s.Start(code, mains)).View!.Active); // 回执丢失后不重建批次。
        Assert.False((await s.Start(code, mains, "again")).View!.Active);
    }

    [Fact]
    public async Task MissingOrDuplicateGameNamesNeverFallBackToDisplayNamesOrSolo()
    {
        var s = new Server(new(), new());
        var code = await s.Room(["a", "b"], [], holderWorlds: false, nicknames: false);
        var waiting = await s.Start(code, ["a", "b"]);
        Assert.Null(waiting.Assignment);
        Assert.Contains("游戏昵称", waiting.View!.Summary);
        Assert.True(s.H.Ops.SaveMemberGameNicknames(code, "a", Password, new() { ["a"] = "同名", ["b"] = "同名" }).Success);
        Assert.Null((await s.Poll(code, "a")).Assignment);
        Assert.True(s.H.Ops.SaveMemberGameNicknames(code, "a", Password, new() { ["b"] = "另一位" }).Success);
        Assert.Equal(2, (await s.Poll(code, "a")).Assignment!.Round.MemberNames.Count);
    }

    [Fact]
    public async Task AutoRequiresReceiptsAndLateMembersOnlyJoinTheNextWorld()
    {
        var clock = new Clock();
        var s = new Server(clock, new());
        var code = await s.Room(["a", "b"], ["h", "k"], mainWorlds: false);
        var a = s.Client(code, "a");
        Assert.True((await s.H.Ops.ReportOnlineEventAsync(a, 7, true, code)).Success);
        Assert.True(s.H.Ops.HasOnlineReceipt(a, code, 7));
        Assert.Null(s.H.Ops.CurrentCoordinatedBatch(a));
        var merge = await s.Poll(code, "a");
        Assert.Equal(7, merge.ConsumedGeneration);
        Assert.Null(merge.Assignment);
        clock.Now = clock.Now.AddSeconds(2);
        var first = (await s.Poll(code, "a")).Assignment!.Round;
        Assert.True((await s.H.Ops.ReportOnlineEventAsync(s.Client(code, "b"), 1, true)).Success);
        Assert.Null((await s.Poll(code, "b")).Assignment);
        Assert.DoesNotContain("b", first.MemberNames.Keys);
        await s.Permit(code, first);
        var finished = await s.Poll(code, "a", new(first.RoundId, "finished", "empty"));
        Assert.True(finished.Assignment!.Permit);
        var progress = await s.Poll(code, "a", new(first.RoundId, "released"));
        var row = progress.View!.Members.Single(m => m.Uid == "a");
        Assert.Equal(0, row.Completed);
        Assert.Equal(1, row.UsedToday);
        Assert.Contains("空采", row.Status);
        Assert.Null((await s.Poll(code, "b")).Assignment);
        await s.Poll(code, "h", new(first.RoundId, "released", "completed"));
        var second = (await s.Poll(code, "b")).Assignment!.Round;
        Assert.Equal("k", second.HostUid);
        Assert.Contains("a", second.MemberNames.Keys);
        await s.Permit(code, second);
        Assert.False((await s.Release(code, second)).Active);
        await s.H.Ops.HandleDisconnectAsync(a, null);
        var reconnected = await s.Connect(code, "a");
        Assert.True((await s.H.Ops.ReportOnlineEventAsync(reconnected, 7, true)).Success);
        Assert.False((await s.Poll(code, "a")).View!.Active);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("reset")]
    [InlineData("leave")]
    [InlineData("withdraw")]
    [InlineData("manifest")]
    [InlineData("rejected")]
    public async Task CancellationsRetainOnlyIssuedWorkUntilRealRelease(string action)
    {
        var clock = new Clock();
        var s = new Server(clock, new());
        var code = await s.Room(["a"], ["h"], mainWorlds: false);
        var a = s.Client(code, "a");
        Assert.True((await s.H.Ops.ReportOnlineEventAsync(a, 17, true)).Success);
        clock.Now = clock.Now.AddSeconds(2);
        var round = (await s.Poll(code, "a")).Assignment!.Round;
        var id = round.RoundId;
        Assert.NotNull((await s.Poll(code, "h")).Assignment);
        Assert.False((await s.Poll(code, "h", new(id, "prepared", Manifest: "x"))).Assignment!.Permit);
        switch (action)
        {
            case "stop": await s.H.Ops.SendRemoteCommandAsync(a, new() { Cmd = "stop", RoomCode = code,
                CommandId = "halt", Target = ["*"], Params = new() { ["stopScope"] = "all" } }); break;
            case "reset": await s.H.Ops.ResetCoordinatedBatchAsync(a, "reset", ["*"]); break;
            case "leave": Assert.True((await s.H.Ops.LeaveControlRoomAsync(a, code, withdrawOnlineIntent: true)).Busy); break;
            case "withdraw": Assert.True((await s.H.Ops.ReportOnlineEventAsync(a, 17, false)).Success); break;
            case "manifest": await s.Poll(code, "a", new(id, "prepared", Manifest: "y")); break;
            case "rejected": await s.Poll(code, "a", new(id, "released", "rejected")); break;
        }
        var cancel = (await s.Poll(code, "h")).Assignment!;
        Assert.True(cancel.Cancel);
        Assert.False(cancel.Permit);
        Assert.True(s.H.Ops.PotRoomBusy("CTRL_" + code));
        await s.Poll(code, "a", new(id, "released", "rejected"));
        Assert.True(s.H.Ops.PotRoomBusy("CTRL_" + code));
        var released = await s.Poll(code, "h", new(id, "released", "cancelled"));
        Assert.All(released.View!.Members, m => Assert.Equal(0, m.UsedToday));
        if (action is "manifest" or "rejected")
        {
            // 暂时未取得许可的失败只结清该轮。退队确认后保留同一个批次，自动核实新的原生作业。
            Assert.True(released.View.Active);
            Assert.Null(released.Assignment);
            clock.Now = clock.Now.AddSeconds(11);
            var retry = await s.Poll(code, "a");
            Assert.Equal(released.View.BatchId, retry.View!.BatchId);
            Assert.NotEqual(id, retry.Assignment!.Round.RoundId);
            await s.Poll(code, "h", new(id, "released", "cancelled"));
            Assert.False((await s.Poll(code, "a")).Assignment!.Cancel);
            return;
        }
        Assert.False(released.View.Active);
        if (action == "leave") Assert.True((await s.H.Ops.LeaveControlRoomAsync(a, code, withdrawOnlineIntent: true)).Success);
        else
        {
            var next = await s.Start(code, ["a"]);
            Assert.NotEqual(id, next.Assignment!.Round.RoundId);
            await s.Poll(code, "h", new(id, "released", "cancelled"));
            Assert.False((await s.Poll(code, "a")).Assignment!.Cancel);
        }
    }

    [Fact]
    public async Task TwoRoomsCannotReserveSameAccountAndOrdinaryBatchAdmissionIsReciprocal()
    {
        var auth = new ControlRoomAuth();
        var s = new Server(new(), auth);
        var left = await s.Room(["a"], ["h"], mainWorlds: false);
        var right = await s.Room(["b"], ["h"], mainWorlds: false);
        var unrelated = await s.Room(["c"], ["z"], mainWorlds: false);
        var round = (await s.Start(left, ["a"])).Assignment!.Round;
        Assert.Null((await s.Start(right, ["b"])).Assignment);
        Assert.Null((await s.Poll(right, "h")).Assignment);
        Assert.NotNull((await s.Start(unrelated, ["c"])).Assignment);
        var normal = auth.Create(Password, "h", ["h"], roomType: ControlRoomType.Hoeing).RoomCode;
        var owner = await s.Connect(normal, "h");
        await s.H.Ops.ReportControlStatusAsync(owner, new() { RoomCode = normal, PlayerUid = "h", OnlineHoeingGroupNames = ["ordinary"] });
        Assert.Equal("participant_pot_active", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.H.Ops.BeginManualCoordinatedBatchAsync(owner, "normal", ["h"], null))).Message);
        await s.Permit(left, round);
        await s.Release(left, round);
        var exhausted = await s.Poll(right, "b");
        Assert.False(exhausted.View!.Active);
        Assert.Equal(0, exhausted.View.Members.Single(m => m.Uid == "b").UsedToday);
        Assert.True((await s.Poll(unrelated, "c")).View!.Active);
        await s.H.Ops.BeginManualCoordinatedBatchAsync(owner, "normal", ["h"], null);
        var conflict = await s.Room(["h"], ["x"], mainWorlds: false);
        Assert.Null((await s.Start(conflict, ["h"])).Assignment);
    }

    [Fact]
    public async Task RenewedConnectionAndCoordinatorRecoverOriginalPermitAndOnlyRefreshAtBeijingFour()
    {
        var directory = Directory.CreateTempSubdirectory("pot-ledger-");
        try
        {
            var clock = new Clock();
            Server Restart() => new(clock, new(directory.FullName));
            var s = Restart();
            var code = await s.Room(["a"], ["h"], mainWorlds: false);
            var round = (await s.Start(code, ["a"])).Assignment!.Round;
            await s.Permit(code, round);
            await s.H.Ops.HandleDisconnectAsync(s.Client(code, "a"), null);
            await s.Connect(code, "a", instance: "another-device");
            Assert.Null((await s.Poll(code, "a")).Assignment);
            s = Restart();
            await s.Connect(code, "h");
            await s.Connect(code, "a");
            var restored = await s.Poll(code, "a");
            Assert.Equal(round.RoundId, restored.Assignment!.Round.RoundId);
            Assert.True(restored.Assignment.Permit);
            Assert.Equal(1, restored.View!.Members.Single(m => m.Uid == "a").UsedToday);
            await s.Release(code, round);
            Assert.False((await s.Start(code, ["a"], "again")).View!.Active);
            var second = await s.Room(["b"], ["k"], mainWorlds: false);
            var old = (await s.Start(second, ["b"])).Assignment!.Round;
            clock.Now = clock.Now.AddMinutes(2);
            Assert.True((await s.Poll(second, "b")).Assignment!.Cancel);
            Assert.Null((await s.Poll(second, "k")).Assignment);
            await s.Poll(second, "b", new(old.RoundId, "released", "rejected"));
            var tomorrow = await s.Start(code, ["a"], "new-day");
            Assert.NotNull(tomorrow.Assignment);
            Assert.Equal(0, tomorrow.View!.Members.Single(m => m.Uid == "a").UsedToday);
            File.WriteAllText(Path.Combine(directory.FullName, "pot", "ledger.json"), "{}");
            s = Restart();
            await s.Connect(code, "a");
            var damaged = await s.Send<PotSyncReply>(s.Client(code, "a"), "sync", new PotSyncRequest(code));
            Assert.False(damaged.Accepted);
            Assert.Null(damaged.Assignment);
            Assert.Contains("记录", damaged.Reason);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task LocalCancellationAfterPermitOnlyRemovesThatMainAndNeverRefundsTheWorld()
    {
        var s = new Server(new(), new());
        var code = await s.Room(["a", "b"], ["h", "k"], mainWorlds: false);
        var first = (await s.Start(code, ["a", "b"])).Assignment!.Round;
        await s.Permit(code, first);
        await s.Poll(code, "a", new(first.RoundId, "released", "cancelled"));
        Assert.True((await s.Poll(code, "b")).Assignment!.Cancel);
        await s.Poll(code, "b", new(first.RoundId, "released", "partial"));
        await s.Poll(code, "h", new(first.RoundId, "released", "cancelled"));
        var next = await s.Poll(code, "b");
        Assert.Equal("k", next.Assignment!.Round.HostUid);
        Assert.DoesNotContain("a", next.Assignment.Round.MemberNames.Keys);
        var cancelled = next.View!.Members.Single(m => m.Uid == "a");
        Assert.Equal(0, cancelled.Completed);
        Assert.Equal(1, cancelled.UsedToday);
        Assert.Equal("已取消", cancelled.Status);
        Assert.Equal("今日已用", next.View.Members.Single(m => m.Uid == "h").WorldState);
    }

    [Fact]
    public async Task GrantedButNeverStartedReturnsReservationAndAutomaticallyContinuesSameBatch()
    {
        var clock = new Clock();
        var s = new Server(clock, new());
        var code = await s.Room(["a"], ["h"], mainWorlds: false, limit: 1);
        var first = await s.Start(code, ["a"]);
        var round = first.Assignment!.Round;
        await s.Poll(code, "h");
        var prepared = new PotReport(round.RoundId, "prepared", Manifest: "routes", HarvestStarted: false, ManualStop: false);
        Assert.False((await s.Poll(code, "a", prepared)).Assignment!.Permit);
        Assert.True((await s.Poll(code, "h", prepared)).Assignment!.Permit);
        Assert.Equal(0, (await s.Poll(code, "a")).View!.Members.Single(m => m.Uid == "a").UsedToday);
        await s.Poll(code, "a", new(round.RoundId, "released", "failed", HarvestStarted: false, ManualStop: false));
        var cancelling = (await s.Poll(code, "h")).Assignment!;
        Assert.True(cancelling.Cancel);
        Assert.True(cancelling.WasPermitted);
        Assert.False(cancelling.StopRequested);
        var released = await s.Poll(code, "h", new(round.RoundId, "released", "cancelled", HarvestStarted: false, ManualStop: false));
        Assert.True(released.View!.Active);
        Assert.All(released.View.Members, m => Assert.Equal(0, m.UsedToday));
        Assert.Equal("今日可用", released.View.Members.Single(m => m.Uid == "h").WorldState);
        clock.Now = clock.Now.AddSeconds(11);
        var retry = await s.Poll(code, "a");
        Assert.Equal(first.View!.BatchId, retry.View!.BatchId);
        Assert.Equal(first.Assignment.RequestedAtUtc, retry.Assignment!.RequestedAtUtc);
        Assert.NotEqual(round.RoundId, retry.Assignment.Round.RoundId);
        Assert.Equal(round.HostUid, retry.Assignment.Round.HostUid);
        await s.Permit(code, retry.Assignment.Round);
        var done = await s.Release(code, retry.Assignment.Round);
        Assert.False(done.Active);
        Assert.Equal(1, done.Members.Single(m => m.Uid == "a").UsedToday);
        Assert.Equal(1, done.Members.Single(m => m.Uid == "a").Completed);
    }

    [Fact]
    public async Task AfterPermitUnknownNeverReusesThatWorldOrErasesAnotherMembersCompletion()
    {
        var s = new Server(new(), new());
        var code = await s.Room(["a", "b"], ["h", "k"], mainWorlds: false, limit: 2);
        var first = (await s.Start(code, ["a", "b"])).Assignment!.Round;
        foreach (var uid in first.MemberNames.Keys)
        {
            await s.Poll(code, uid);
            await s.Poll(code, uid, new(first.RoundId, "prepared", Manifest: "plan", HarvestStarted: false, ManualStop: false));
        }
        Assert.True((await s.Poll(code, "a")).Assignment!.Permit);
        // 只有过去的 prepared 事实，无法证实进程退出前是否已按许可开始采集。
        await s.Poll(code, "a", new(first.RoundId, "released", "unknown", ManualStop: false));
        await s.Poll(code, "b", new(first.RoundId, "finished", "completed", HarvestStarted: true, ManualStop: false));
        // 重启后的迟到退队记录不得撤销已确认完成或退还用过的额度。
        await s.Poll(code, "b", new(first.RoundId, "released", "failed", HarvestStarted: false, ManualStop: false));
        await s.Poll(code, first.HostUid, new(first.RoundId, "released", "cancelled", HarvestStarted: false, ManualStop: false));
        var next = await s.Poll(code, "a");
        Assert.NotEqual(first.HostUid, next.Assignment!.Round.HostUid);
        Assert.Contains("a", next.Assignment.Round.MemberNames.Keys);
        Assert.Contains("b", next.Assignment.Round.MemberNames.Keys);
        Assert.Equal(0, next.View!.Members.Single(m => m.Uid == "a").Completed);
        Assert.Equal(1, next.View.Members.Single(m => m.Uid == "a").UsedToday);
        Assert.Equal(1, next.View.Members.Single(m => m.Uid == "b").Completed);
        Assert.Equal("今日已用", next.View.Members.Single(m => m.Uid == first.HostUid).WorldState);
        await s.Permit(code, next.Assignment.Round);
        var final = await s.Release(code, next.Assignment.Round);
        Assert.False(final.Active);
        Assert.Equal(1, final.Members.Single(m => m.Uid == "a").Completed);
        Assert.Equal(2, final.Members.Single(m => m.Uid == "a").UsedToday);
        Assert.Equal(2, final.Members.Single(m => m.Uid == "b").Completed);
        Assert.Contains("未完成", final.Summary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPotRegistrationRequiresDurableReceiptAndRespectsLaterStop(bool stop)
    {
        var directory = Directory.CreateTempSubdirectory("pot-register-");
        try
        {
            var clock = new Clock();
            var s = new Server(clock, new(directory.FullName));
            var code = await s.Room(["a"], ["h"], mainWorlds: false);
            var a = s.Client(code, "a");
            var ledger = Path.Combine(directory.FullName, "pot", "ledger.json");
            File.Move(ledger, ledger + ".saved");
            Directory.CreateDirectory(ledger);
            Assert.False((await s.H.Ops.ReportOnlineEventAsync(a, 7, true, code)).Success);
            Assert.False(s.H.Ops.HasOnlineReceipt(a, code, 7));
            Directory.Delete(ledger);
            File.Move(ledger + ".saved", ledger);
            if (stop) await s.H.Ops.SendRemoteCommandAsync(a, new() { Cmd = "stop", RoomCode = code,
                CommandId = "after-failed-register", Target = ["a"], Params = new() { ["stopScope"] = "all" } });
            var retried = await s.H.Ops.ReportOnlineEventAsync(a, 7, true, code);
            Assert.Equal(!stop, retried.Success);
            Assert.Equal(!stop, s.H.Ops.HasOnlineReceipt(a, code, 7));
            clock.Now = clock.Now.AddSeconds(2);
            Assert.Equal(!stop, (await s.Poll(code, "a")).View!.Active);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task OldExecutorReceiptSurvivesReplacementAndCannotCancelOrReopenNewerPotRequest()
    {
        var clock = new Clock();
        var server = new Server(clock, new());
        var code = await server.Room(["a"], ["h"], mainWorlds: false);
        var first = server.Client(code, "a");
        Assert.True((await server.H.Ops.ReportOnlineEventAsync(first, 7, true, code)).Success);
        await server.H.Ops.HandleDisconnectAsync(first, null);
        var replacement = await server.Connect(code, "a", instance: "other-device");
        Assert.True((await server.H.Ops.ReportOnlineEventAsync(replacement, 8, true, code)).Success);
        await server.H.Ops.HandleDisconnectAsync(replacement, null);
        var original = await server.Connect(code, "a");
        Assert.Equal("consumed", server.H.Ops.ReadRecoverableOnlineState(original, code, 7));
        Assert.True((await server.H.Ops.ReportOnlineEventAsync(original, 7, true, code)).Success);
        Assert.True((await server.H.Ops.ReportOnlineEventAsync(original, 7, false, code)).Success);
        await server.H.Ops.HandleDisconnectAsync(original, null);
        await server.Connect(code, "a", instance: "other-device");
        var view = await server.Poll(code, "a");
        Assert.Equal(8, view.ConsumedGeneration);
        Assert.True(view.View!.Active);
    }

    [Fact]
    public async Task LateOriginalOnlineEventDoesNotRefreshItsAuthorityAfterStop()
    {
        var clock = new Clock();
        var s = new Server(clock, new());
        var code = await s.Room(["a"], ["h"], mainWorlds: false);
        var a = s.Client(code, "a");
        await s.H.Ops.SendRemoteCommandAsync(a, new() { Cmd = "stop", RoomCode = code,
            CommandId = "halt-original", Target = ["a"], Params = new() { ["stopScope"] = "all" } });
        clock.Now = clock.Now.AddSeconds(2);
        Assert.False((await s.H.Ops.ReportOnlineEventAsync(a, 9, true, code, intentAgeMilliseconds: 3000)).Success);
        Assert.False((await s.Poll(code, "a")).View!.Active);
        Assert.True((await s.H.Ops.ReportOnlineEventAsync(a, 10, true, code, intentAgeMilliseconds: 0)).Success);
        clock.Now = clock.Now.AddSeconds(2);
        var renewed = await s.Poll(code, "a");
        Assert.Equal(10, renewed.ConsumedGeneration);
        Assert.Equal(clock.Now.AddSeconds(-2), renewed.Assignment!.RequestedAtUtc);
    }

    [Fact]
    public async Task DelayedOriginalManualRequestCannotStartAfterNewerStop()
    {
        var clock = new Clock();
        var s = new Server(clock, new());
        var code = await s.Room(["a"], ["h"], mainWorlds: false);
        var a = s.Client(code, "a");
        var view = (await s.Poll(code, "a")).View!;
        var delayed = new PotSyncRequest(code, "manual", "delayed", ["a"],
            ExpectedIntentVersion: view.IntentVersion, RequestedAtUtc: clock.Now);
        clock.Now = clock.Now.AddSeconds(1);
        await s.H.Ops.SendRemoteCommandAsync(a, new() { Cmd = "stop", RoomCode = code,
            CommandId = "halt", Target = ["a"], Params = new() { ["stopScope"] = "all" } });
        Assert.False((await s.Send<PotSyncReply>(a, "sync", delayed)).Accepted);
        Assert.False((await s.Poll(code, "a")).View!.Active);
        clock.Now = clock.Now.AddSeconds(1);
        var latest = (await s.Poll(code, "a")).View!;
        var request = delayed with { RequestId = "new", ExpectedIntentVersion = latest.IntentVersion, RequestedAtUtc = clock.Now };
        var accepted = await s.Send<PotSyncReply>(a, "sync", request);
        Assert.True(accepted.Accepted);
        var replay = await s.Send<PotSyncReply>(a, "sync", request);
        Assert.Equal(accepted.View!.BatchId, replay.View!.BatchId);
        Assert.Equal(accepted.Assignment!.Round.RoundId, replay.Assignment!.Round.RoundId);
    }

    [Fact]
    public async Task DuplicatePreparedDoesNotWriteAndPersistenceFailureCannotGrantOrCharge()
    {
        var directory = Directory.CreateTempSubdirectory("pot-write-failure-");
        try
        {
            var s = new Server(new(), new(directory.FullName));
            var code = await s.Room(["a"], ["h"], mainWorlds: false);
            var id = (await s.Start(code, ["a"])).Assignment!.Round.RoundId;
            await s.Poll(code, "h");
            var report = new PotReport(id, "prepared", Manifest: "route");
            Assert.False((await s.Poll(code, "a", report)).Assignment!.Permit);
            var ledger = Path.Combine(directory.FullName, "pot", "ledger.json");
            File.Move(ledger, ledger + ".saved");
            Directory.CreateDirectory(ledger);
            Assert.False((await s.Poll(code, "a", report)).Assignment!.Permit);
            var failure = await s.Send<PotSyncReply>(s.Client(code, "h"), "sync", new PotSyncRequest(code, Report: report));
            Assert.False(failure.Accepted);
            Assert.Null(failure.Assignment);
            var notGranted = await s.Poll(code, "a");
            Assert.False(notGranted.Assignment!.Permit);
            Assert.Equal(0, notGranted.View!.Members.Single(m => m.Uid == "a").UsedToday);
            Directory.Delete(ledger);
            File.Move(ledger + ".saved", ledger);
            Assert.True((await s.Poll(code, "h", report)).Assignment!.Permit);
            Assert.Equal(1, (await s.Poll(code, "a")).View!.Members.Single(m => m.Uid == "a").UsedToday);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SixAccountUsesSpanDifferentRoomsAndDeletingTheRegistrationNeverRefundsAWorld()
    {
        var auth = new ControlRoomAuth();
        var s = new Server(new(), auth);
        var first = await s.Room(["a"], ["h", "i", "j", "k", "l"], mainWorlds: false);
        await s.Start(first, ["a"]);
        for (var n = 0; n < 5; n++)
        {
            var round = (await s.Poll(first, "a")).Assignment!.Round;
            await s.Permit(first, round);
            await s.Release(first, round);
        }
        var code = await s.Room(["a"], ["x", "y"], mainWorlds: false);
        var sixth = (await s.Start(code, ["a"])).Assignment!.Round;
        await s.Permit(code, sixth);
        var end = await s.Release(code, sixth);
        Assert.False(end.Active);
        Assert.Equal(6, end.Members.Single(m => m.Uid == "a").UsedToday);
        Assert.Equal(1, end.Members.Single(m => m.Uid == "a").Completed);
        foreach (var uid in new[] { "a", "x", "y" }) Assert.True((await s.H.Ops.LeaveControlRoomAsync(s.Client(code, uid), code)).Success);
        Assert.True(s.H.Ops.DeleteRegisteredControlRoom(code).Success);
        var rebuilt = await s.Room(["x"], ["a", "y"], holderWorlds: false);
        Assert.Equal(code, rebuilt);
        var rebuiltView = (await s.Start(rebuilt, ["x"])).View!;
        Assert.False(rebuiltView.Active);
        Assert.Equal("今日已用", rebuiltView.Members.Single(m => m.Uid == "x").WorldState);
    }

    [Fact]
    public async Task OnlyOneAuthorizedLaunchIsQueuedAndStopRetractsTheDemand()
    {
        var directory = Directory.CreateTempSubdirectory("pot-launch-");
        try
        {
            var clock = new Clock();
            var auth = new ControlRoomAuth();
            var broker = new HostLaunchBroker(Path.Combine(directory.FullName, "launch.json"), clock);
            var s = new Server(clock, auth, broker);
            var code = await s.Room(["a"], ["h", "k"], mainWorlds: false, offlineHolders: true);
            var scope = auth.GetHostLaunchScope(code)!;
            var device = broker.Pair(new(broker.MakePairCode(scope), "device"))!;
            HostLaunchActionInfo[] actions = [new(Guid.NewGuid().ToString("N"), "h"), new(Guid.NewGuid().ToString("N"), "k")];
            HostLaunchJob? Poll(HostLaunchReceipt? receipt = null) => broker.Poll(device.DeviceId, device.Token,
                new(actions, receipt, true, SupportsManagement: true))!.Job;
            Assert.Null(Poll());
            var a = s.Client(code, "a");
            var settings = new HolderLaunchSettings(true, actions.Select(act => new HolderLaunchBinding(act.Name, device.DeviceId, act.Id)).ToArray());
            var saved = s.H.Ops.ManageHolderLaunch(a, new(code, "save", settings, Managed: true));
            Assert.True(saved.Accepted, saved.Message);
            Assert.Null(Poll());
            Assert.Null((await s.Start(code, ["a"])).Assignment);
            Assert.Equal("h", s.H.Ops.PotHolderDemand(code));
            var queued = s.H.Ops.ManageHolderLaunch(a, new(code, "read", Managed: true));
            Assert.Equal("h", Assert.Single(queued.Rows!, row => row.Status == "queued").Uid);
            await s.H.Ops.ResetCoordinatedBatchAsync(a, "withdraw", ["*"]);
            Assert.Null(s.H.Ops.PotHolderDemand(code));
            Assert.Null(Poll());
            Assert.False((await s.Poll(code, "a")).View!.Active);

            // 上批取消不会永久屏蔽小号。重复同步和真实设备轮询只派一份，明确失败才换下一位。
            await s.Start(code, ["a"], "restart");
            await s.Poll(code, "a");
            Assert.True(s.H.Ops.RefreshHolderLaunch(scope));
            var first = Assert.IsType<HostLaunchJob>(Poll());
            Assert.Equal("h", first.Uid);
            Assert.Equal(actions[0].Id, first.ActionId);
            await s.Poll(code, "a");
            Assert.Null(Poll());
            Assert.Null(Poll(new(first.RequestId, false)));
            await s.Poll(code, "a");
            var second = Assert.IsType<HostLaunchJob>(Poll());
            Assert.Equal("k", second.Uid);
            Assert.Null(Poll(new(second.RequestId, true)));
            await s.Connect(code, "k");
            Assert.Equal("k", (await s.Poll(code, "a")).Assignment!.Round.HostUid);
            Assert.Null(Poll());
        }
        finally { directory.Delete(recursive: true); }
    }
}
