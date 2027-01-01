using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class ControlRoomSwitchTests
{
    private const string Password = "fixture-only-password";
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<GatewayHandlerContext> Connect(GatewayTestHarness h)
    {
        var ctx = GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
        await h.Dispatcher.DispatchAsync(ctx, GatewayTestHarness.HelloEnvelope());
        return ctx;
    }

    private static Task<GatewayEnvelope> Command(GatewayTestHarness h, GatewayHandlerContext ctx, string name, object payload)
        => h.Dispatcher.DispatchAsync(ctx, new()
        {
            Name = name, Type = GatewayProtocol.MessageTypes.Command, RequestId = Guid.NewGuid().ToString("N"),
            Payload = GatewayEnvelope.ToPayload(payload),
        });

    private static Task<GatewayEnvelope> Query(GatewayTestHarness h, GatewayHandlerContext ctx, string name, object payload)
        => h.Dispatcher.QueryAsync(ctx, new()
        {
            Name = name, Type = GatewayProtocol.MessageTypes.Query, RequestId = Guid.NewGuid().ToString("N"),
            Payload = GatewayEnvelope.ToPayload(payload),
        });

    private static T Payload<T>(GatewayEnvelope envelope) where T : class
    {
        Assert.Null(GatewayTestHarness.ErrorCode(envelope));
        return Assert.IsType<T>(envelope.Payload!.Deserialize<T>(GatewayJson.Options));
    }

    private static async Task<ControlRoomCreateResult> Create(GatewayTestHarness h, GatewayHandlerContext ctx,
        string owner, string[] roster) => Payload<ControlRoomCreateResult>(await Command(h, ctx, "control.createRoom",
        new { playerUid = owner, password = Password, allowedUids = roster }));

    private static async Task<ControlRoomPlayersResult> Join(GatewayTestHarness h, GatewayHandlerContext ctx,
        string roomCode, string playerUid, string[]? allowedUids = null, string password = Password, string? playerName = null)
        => Payload<ControlRoomPlayersResult>(await Command(h, ctx, "control.joinRoom", new
        {
            roomCode, playerUid, playerName = playerName ?? playerUid, password, allowedUids, requireReady = true,
            clientInstanceId = ctx.ConnectionId,
        }));

    private static ControlStatus Status(string room, string uid, int expected = 2) => new()
    {
        RoomCode = room, PlayerUid = uid, BgiStatus = "running", ExpectedHoeingPlayers = expected,
        OnlineHoeingGroupNames = ["该房间的绑定"], OnlineHoeingGroupTypes = ["group"],
    };

    private static async Task<ControlRoomPlayersResult> Ready(GatewayTestHarness h, GatewayHandlerContext ctx, ControlStatus status)
        => Payload<ControlRoomPlayersResult>(await Command(h, ctx, "control.readyRoom", new { status }));

    private static async Task<ControlRoomLeaveResult> Leave(GatewayTestHarness h, GatewayHandlerContext ctx,
        string roomCode, bool withdrawOnlineIntent = false, bool bgiPrioritySwitch = false)
        => Payload<ControlRoomLeaveResult>(await Command(h, ctx, "control.leaveRoom", new { roomCode, withdrawOnlineIntent, bgiPrioritySwitch }));

    private static async Task<ControlRoomAccessResult> Access(GatewayTestHarness h, GatewayHandlerContext ctx, string roomCode, string playerUid)
        => Payload<ControlRoomAccessResult>(await Command(h, ctx, "control.roomAccess", new { roomCode, password = Password, playerUid }));

    private static async Task<ControlRoomResult> Online(GatewayTestHarness h, GatewayHandlerContext ctx,
        string roomCode, int generation, bool isOnlineReady = true)
        => Payload<ControlRoomResult>(await Command(h, ctx, "control.reportOnlineEvent", new { roomCode, generation, isOnlineReady }));

    [Theory]
    [InlineData("failed")]
    [InlineData("retryable")]
    [InlineData("unknown")]
    [InlineData("stopped")]
    public async Task ChuanSanWakesOnlyOnceMoreAfterConfirmedFailure(string outcome)
    {
        var directory = Directory.CreateTempSubdirectory("chuansan-launch-");
        try
        {
            var clock = new Clock();
            var auth = new ControlRoomAuth();
            var broker = new HostLaunchBroker(Path.Combine(directory.FullName, "launch.json"), clock);
            var h = new GatewayTestHarness(controlRoomAuth: auth, hostLaunch: broker, controlTimeProvider: clock);
            const string main = "10001", holder = "20001";
            var code = auth.Create(Password, main, [main, holder], roomType: ControlRoomType.ChuanSan,
                chuanSanSettings: new([main], 1, 1, false, false, false, true)).RoomCode;
            var client = await Connect(h);
            Assert.True((await Join(h, client, code, main)).Success);
            var status = Status(code, main);
            status.TaskStatusAvailable = true;
            status.ConfigGroupTasks = new() { ["该房间的绑定"] = ["锄地一条龙（联机）"] };
            Assert.True((await Ready(h, client, status)).Success);
            var pool = h.Ops.ManageChuanSanPool(new(code, main, Password));
            Assert.True(h.Ops.ManageChuanSanPool(new(code, main, Password,
                [new("账号", "fixture", holder, "小号")], Revision: pool.Revision)).Accepted);
            var scope = auth.GetHostLaunchScope(code)!;
            var device = broker.Pair(new(broker.MakePairCode(scope), "测试宿主"))!;
            var action = new HostLaunchActionInfo(Guid.NewGuid().ToString("N"), "小号");
            Assert.True(broker.SetSettings(scope, new(false, [new(holder, device.DeviceId, action.Id)]), [holder]));
            HostLaunchJob? Device(HostLaunchReceipt? receipt = null) => broker.Poll(device.DeviceId, device.Token, new([action], receipt, true))!.Job;
            ChuanSanReply Poll() => h.Ops.SyncChuanSan(client, new(code));
            var batch = h.Ops.SyncChuanSan(client, new(code, "start", "start", Revision: auth.ReadChuanSanRegistration(code)!.Value.Revision));
            var first = Assert.IsType<HostLaunchJob>(Device());
            if (outcome == "unknown") clock.Now = clock.Now.AddMinutes(1);
            else
            {
                var retry = Device(new(first.RequestId, false, Retryable: outcome == "retryable"));
                if (outcome == "retryable")
                    Assert.Null(Device(new(Assert.IsType<HostLaunchJob>(retry).RequestId, false)));
            }
            if (outcome == "stopped") h.Ops.SyncChuanSan(client, new(code, "stop", ExpectedBatch: batch.BatchId));
            var waiting = Poll();
            if (outcome != "stopped") Assert.Contains(holder, waiting.Summary);
            if (outcome == "failed")
            {
                var second = Assert.IsType<HostLaunchJob>(Device());
                Assert.NotEqual(first.RequestId, second.RequestId);
                Assert.Null(Device(new(second.RequestId, false)));
            }
            Poll();
            Assert.Null(Device());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("reconnect")]
    [InlineData("instance")]
    [InlineData("machine")]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("duplicate")]
    [InlineData("duplicate-online")]
    public async Task ChuanSanConfirmedStartRequiresEveryOriginalMainExecutor(string change)
    {
        var auth = new ControlRoomAuth();
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        const string main = "10001", peer = "10002", holder = "20001";
        var settings = new ChuanSanRoomSettings([main, peer], 1, 1, false, false, false, true);
        var code = auth.Create(Password, main, [main, peer, holder], roomType: ControlRoomType.ChuanSan,
            chuanSanSettings: settings).RoomCode;

        async Task<GatewayHandlerContext> Enter(string uid, string suffix = "")
        {
            var client = await Connect(h);
            Assert.True(Payload<ControlRoomPlayersResult>(await Command(h, client, "control.joinRoom", new
            {
                roomCode = code, playerUid = uid, playerName = uid, password = Password, requireReady = true,
                clientInstanceId = "instance-" + uid + suffix, machineId = "machine-" + uid + suffix,
            })).Success);
            var status = Status(code, uid, expected: settings.PartySize);
            status.TaskStatusAvailable = true;
            status.ConfigGroupTasks = new() { ["该房间的绑定"] = ["锄地一条龙（联机）"] };
            Assert.True((await Ready(h, client, status)).Success);
            return client;
        }

        var owner = await Enter(main);
        var original = await Enter(peer);
        var pool = h.Ops.ManageChuanSanPool(new(code, main, Password));
        Assert.True(h.Ops.ManageChuanSanPool(new(code, main, Password,
            [new("账号", "fixture", holder, "小号")], Revision: pool.Revision)).Accepted);

        async Task<ConfirmedRoomExecutor[]> ReadTargets()
        {
            var snapshot = await h.Ops.GetControlRoomSnapshotAsync(owner, code);
            Assert.True(snapshot.Success);
            return settings.MainUids.Select(uid =>
            {
                var player = Assert.Single(snapshot.PlayersUpdate!.Players!.Where(p => p.Online && p.PlayerUid == uid));
                return new ConfirmedRoomExecutor(uid, player.ClientInstanceId, player.MachineId, player.ConnectionId);
            }).ToArray();
        }

        async Task<ChuanSanReply> Send(ChuanSanRequest request) =>
            Payload<ChuanSanReply>(await Command(h, owner, "control.chuansan.sync", new { request }));

        var confirmed = await ReadTargets();
        GatewayHandlerContext? duplicate = null;
        if (change == "reconnect")
        {
            await h.Ops.HandleDisconnectAsync(original, null);
            var reconnected = await Enter(peer);
            Assert.Equal(confirmed[1] with { ConnectionId = reconnected.ConnectionId }, (await ReadTargets())[1]);
        }
        else if (change == "duplicate-online") duplicate = await Enter(peer, "-other");

        var settingsRevision = auth.ReadChuanSanRegistration(code)!.Value.Revision;
        var start = new ChuanSanRequest(code, ChuanSanRequest.ConfirmedStartOperation, "original-confirmation", Revision: settingsRevision)
        {
            ConfirmedExecutors = change switch
            {
                "instance" => [confirmed[0], confirmed[1] with { InstanceId = "old-instance" }],
                "machine" => [confirmed[0], confirmed[1] with { MachineId = "old-machine" }],
                "missing" => null,
                "partial" => [confirmed[0]],
                "duplicate" => [confirmed[0], confirmed[0]],
                _ => confirmed,
            },
        };
        var rejected = await Send(start);
        Assert.False(rejected.Accepted);
        Assert.Contains("未创建批次", rejected.Reason);
        var idle = await Send(new(code));
        Assert.False(idle.Active);
        Assert.Null(idle.BatchId);
        Assert.Null(idle.Prepare);

        if (duplicate != null) await h.Ops.HandleDisconnectAsync(duplicate, null);
        var refreshed = start with { RequestId = "new-confirmation", ConfirmedExecutors = await ReadTargets() };
        var started = await Send(refreshed);
        Assert.True(started.Accepted);
        Assert.True(started.Active);
        Assert.NotNull(started.BatchId);
        Assert.False(Assert.IsType<ChuanSanPreparation>(started.Prepare).Cancel);
        Assert.Equal(started.BatchId, (await Send(refreshed)).BatchId);
    }

    [Fact]
    public void ChuanSanDesktopStartKeepsOriginalWireShape()
    {
        var payload = GatewayEnvelope.ToPayload(new ChuanSanRequest("room", "start", "request", Revision: "revision"))!;
        Assert.Equal("start", payload["operation"]!.GetValue<string>());
        Assert.False(payload.ContainsKey("confirmedExecutors"));
    }

    [Fact]
    public async Task ChuanSanFreezesRulesPerGroupAndBindsOnlyTheAssignedEnvironment()
    {
        var auth = new ControlRoomAuth();
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        const string main = "10001", holder = "20001", game = "30001";
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ownerKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var code = auth.Create(Password, main, [main, holder], ownerKey, roomType: ControlRoomType.ChuanSan,
            chuanSanSettings: new([main], 1, 1, false, true, false, true), gameNicknames: new() { [main] = "主号", [holder] = "环境" }).RoomCode!;
        var initial = auth.ReadExecutionSettings(code, main, Password).Rules!;
        var edit = new RoomExecutionRuleEdit(initial.Registration, initial.Revision, "chuansan", new() { ["fightTimeoutSeconds"] = "55" }, Guid.NewGuid().ToString("N"));
        var saved = auth.SaveExecutionSettings(code, main, ownerKey, edit).Rules!;
        async Task<GatewayHandlerContext> Enter(string uid)
        {
            var client = await Connect(h);
            Assert.True((await Join(h, client, code, uid)).Success);
            var status = Status(code, uid);
            status.TaskStatusAvailable = true;
            status.ConfigGroupTasks = new() { ["该房间的绑定"] = ["锄地一条龙（联机）"] };
            Assert.True((await Ready(h, client, status)).Success);
            return client;
        }
        var owner = await Enter(main);
        var executor = await Enter(holder);
        var pool = h.Ops.ManageChuanSanPool(new(code, main, Password));
        Assert.True(h.Ops.ManageChuanSanPool(new(code, main, Password, [new("账号", "fixture", holder, "小号")], Revision: pool.Revision)).Accepted);
        var start = new ChuanSanRequest(code, "start", "start", Revision: auth.ReadChuanSanRegistration(code)!.Value.Revision);
        var started = h.Ops.SyncChuanSan(owner, start);
        Assert.True(started.Active);
        Assert.NotNull(started.Prepare);
        Assert.True(h.Ops.SyncChuanSan(owner, new(code, Login: new(started.Prepare!.Id, main))).Accepted);
        ChuanSanReply Poll(ChuanSanLoginReport? login = null) => h.Ops.SyncChuanSan(executor, new(code, Login: login));
        var first = Poll().Prepare!;
        var change = Poll(new(first.Id, holder)).Prepare!;
        h.Capabilities.UnsupportedCapabilities.Add((executor.ConnectionId, RoomExecutionRules.ChuanSanCapability));
        var waiting = Poll(new(change.Id, game));
        Assert.Null(waiting.Assignment);
        Assert.Contains("统一参数", waiting.Summary);
        h.Capabilities.UnsupportedCapabilities.Clear();
        var round = Poll().Assignment!.Round;
        Assert.Equal(holder, round.ExecutionEnvironmentUid);
        Assert.Equal(game, round.HostUid);
        Assert.Equal(saved.Revision, JsonSerializer.Deserialize<RoomExecutionRules>(round.ExecutionRulesJson!)!.Revision);
        Assert.True(auth.SaveExecutionSettings(code, main, ownerKey, edit with { Revision = saved.Revision,
            OperationId = Guid.NewGuid().ToString("N"), Changes = new() { ["fightTimeoutSeconds"] = "80" } }).Success);
        var mainRound = h.Ops.SyncChuanSan(owner, new(code)).Assignment!.Round;
        Assert.Equal(main, mainRound.ExecutionEnvironmentUid);
        Assert.Equal(round.ExecutionRulesJson, mainRound.ExecutionRulesJson);
        Assert.Equal(round.RoundId, mainRound.RoundId);
    }

    [Theory]
    [InlineData("preparing")]
    [InlineData("verified")]
    [InlineData("round")]
    [InlineData("stopped")]
    [InlineData("replaced")]
    [InlineData("unknown")]
    public async Task ChuanSanResetAndReconnectionRespectOriginalSeatAndRelease(string scenario)
    {
        var auth = new ControlRoomAuth();
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        const string main = "10001", holder = "20001", game = "30001";
        var settings = new ChuanSanRoomSettings([main], 1, 1, false, false, false, true);
        var code = auth.Create(Password, main, [main, holder], roomType: ControlRoomType.ChuanSan,
            chuanSanSettings: settings, gameNicknames: new() { [main] = "主号", [holder] = "环境" }).RoomCode;
        async Task<GatewayHandlerContext> Enter(string uid)
        {
            var client = await Connect(h);
            Assert.True((await Join(h, client, code, uid)).Success);
            var status = Status(code, uid);
            status.TaskStatusAvailable = true;
            status.ConfigGroupTasks = new() { ["该房间的绑定"] = ["锄地一条龙（联机）"] };
            Assert.True((await Ready(h, client, status)).Success);
            return client;
        }
        var owner = await Enter(main);
        var executor = await Enter(holder);
        var pool = h.Ops.ManageChuanSanPool(new(code, main, Password));
        Assert.True(h.Ops.ManageChuanSanPool(new(code, main, Password,
            [new("账号", "fixture", holder, "小号")], Revision: pool.Revision)).Accepted);
        var start = new ChuanSanRequest(code, "start", "start", Revision: auth.ReadChuanSanRegistration(code)!.Value.Revision);
        var batch = h.Ops.SyncChuanSan(owner, start);
        Assert.True(batch.Active);
        ChuanSanReply Poll(ChuanSanLoginReport? login = null, PotReport? report = null, string? reset = null) =>
            h.Ops.SyncChuanSan(executor, new(code, Login: login, Report: report, CompletedResetId: reset));
        var first = Poll().Prepare!;
        var change = Poll(new(first.Id, holder)).Prepare!;
        if (scenario is not ("preparing" or "unknown")) Poll(new(change.Id, game));
        if (scenario is "replaced" or "unknown")
        {
            await h.Ops.HandleDisconnectAsync(executor, null);
            executor = await Enter(holder);
            var recovered = Poll(new(change.Id, game));
            Assert.Equal(batch.BatchId, recovered.BatchId);
            if (scenario == "unknown")
            {
                Assert.Null(recovered.Prepare);
                Assert.Contains(holder, recovered.Summary);
                Assert.Contains("原账号准备", recovered.Summary);
                return;
            }
            Assert.NotNull(recovered.Prepare);
            Assert.False(recovered.Prepare!.Switch);
            Assert.NotEqual(change.Id, recovered.Prepare.Id);
            Assert.Null(recovered.Prepare.Password);
            return;
        }
        PotRound? round = null;
        if (scenario == "round")
        {
            var prepare = batch.Prepare!;
            round = h.Ops.SyncChuanSan(owner, new(code, Login: new(prepare.Id, main))).Assignment!.Round;
        }
        var grant = await h.Ops.ResetCoordinatedBatchAsync(owner, "resume", [holder], onlineAfterReset: true);
        Assert.True(grant.OnlineAfterReset);
        Assert.Equal(grant.ResetId, Poll().ResumeResetId);
        Assert.Null(Poll(reset: "stale").Prepare?.Login);
        if (scenario == "stopped")
        {
            h.Ops.SyncChuanSan(owner, new(code, "stop", ExpectedBatch: batch.BatchId));
            var stopped = Poll(reset: grant.ResetId);
            Assert.Null(stopped.Prepare);
            Assert.Null(stopped.ResumeResetId);
            var cancelled = h.Ops.SyncChuanSan(owner, new(code)).Prepare!;
            Assert.True(cancelled.Cancel);
            Assert.False(h.Ops.SyncChuanSan(owner, new(code, Login: new(cancelled.Id, null))).Active);
            return;
        }
        if (scenario == "preparing")
        {
            var cancel = Poll(reset: grant.ResetId).Prepare!;
            Assert.True(cancel.Cancel);
            Assert.Null(cancel.Password);
            Assert.Equal(change.Id, cancel.Id);
            Poll(new(cancel.Id, null));
        }
        if (round != null)
        {
            Assert.True(Poll(reset: grant.ResetId).Assignment!.Cancel);
            var release = new PotReport(round.RoundId, "released", "cancelled", HarvestStarted: false);
            Assert.Null(Poll(report: release).Prepare);
            Assert.Null(Poll(report: release).Prepare);
            h.Ops.SyncChuanSan(owner, new(code, Report: release));
        }
        var resumed = Poll(reset: grant.ResetId);
        Assert.Equal(batch.BatchId, resumed.BatchId);
        Assert.Null(resumed.ResumeResetId);
        Assert.NotNull(resumed.Prepare);
        Assert.NotEqual(change.Id, resumed.Prepare!.Id);
        Assert.False(resumed.Prepare.Switch);
        Assert.Equal(resumed.Prepare.Id, Poll(new(change.Id, game), reset: grant.ResetId).Prepare!.Id);
        var next = Poll(new(resumed.Prepare.Id, game));
        if (round != null)
        {
            Assert.NotEqual(round.RoundId, next.Assignment!.Round.RoundId);
            Assert.Equal(next.Assignment.Round.RoundId, Poll(report: new(round.RoundId, "released", "cancelled")).Assignment!.Round.RoundId);
        }
    }

    [Theory]
    [InlineData(2, 30, 30, false, false, false)]
    [InlineData(3, 30, 30, true, false, false)]
    [InlineData(4, 30, 30, true, true, false)]
    [InlineData(4, 5, 4, false, false, false)]
    [InlineData(4, 30, 2, true, false, true)]
    public async Task ChuanSanRotatesOnePartyUntilTargetOrStop(int environments, int target, int expected,
        bool mainWorlds, bool follow, bool stop)
    {
        var auth = new ControlRoomAuth();
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        string[] mains = ["10001", "10002"];
        var roster = mains.Concat(Enumerable.Range(1, environments).Select(i => (20000 + i).ToString())).ToArray();
        var settings = new ChuanSanRoomSettings(mains, 2, target, mainWorlds, follow, true, true);
        var room = auth.Create(Password, mains[0], roster, roomType: ControlRoomType.ChuanSan,
            chuanSanSettings: settings, gameNicknames: roster.ToDictionary(x => x, x => "玩家" + x)).RoomCode;
        var clients = new Dictionary<string, GatewayHandlerContext>();
        foreach (var id in roster)
        {
            var client = clients[id] = await Connect(h);
            Assert.True((await Join(h, client, room, id)).Success);
            var status = Status(room, id);
            status.TaskStatusAvailable = true;
            status.ConfigGroupTasks = new() { ["该房间的绑定"] = ["锄地一条龙（联机）"] };
            Assert.True((await Ready(h, client, status)).Success);
        }
        var pool = h.Ops.ManageChuanSanPool(new(room, mains[0], Password));
        var accounts = Enumerable.Range(1, target + 3).Select(i => new ChuanSanAccount("账号" + i, "fixture-" + i, Nickname: "小号" + i)).ToArray();
        Assert.False(h.Ops.ManageChuanSanPool(new(room, mains[1], Password, accounts, Revision: pool.Revision)).Accepted);
        var imported = h.Ops.ManageChuanSanPool(new(room, mains[0], Password, accounts, Revision: pool.Revision));
        Assert.True(imported.Accepted, imported.Reason);
        Assert.DoesNotContain("fixture-", JsonSerializer.Serialize(imported));
        ChuanSanReply Poll(string id, ChuanSanLoginReport? login = null, PotReport? report = null) =>
            h.Ops.SyncChuanSan(clients[id], new(room, Login: login, Report: report));
        var start = new ChuanSanRequest(room, "start", "start-one", Revision: auth.ReadChuanSanRegistration(room)!.Value.Revision);
        var batch = h.Ops.SyncChuanSan(clients[mains[0]], start);
        Assert.True(batch.Accepted, batch.Reason);
        Assert.Equal(batch.BatchId, h.Ops.SyncChuanSan(clients[mains[0]], start).BatchId);
        var completed = new HashSet<string>();
        var used = new HashSet<string>();
        var groups = 0;
        var failures = 0;
        var maxPrepared = 0;
        for (var step = 0; step < 250; step++)
        {
            foreach (var id in roster)
            {
                var reply = Poll(id);
                Assert.True(reply.Accepted, reply.Reason);
                if (reply.Prepare is not { } prep) continue;
                if (prep.Cancel) { Poll(id, new(prep.Id, null)); continue; }
                if (!prep.Switch)
                {
                    Assert.Null(prep.Password);
                    Poll(id, new(prep.Id, id));
                    continue;
                }
                Assert.DoesNotContain(id, mains);
                var index = int.Parse(prep.Login![2..]);
                Assert.Equal("fixture-" + index, prep.Password);
                if (index <= 3) { failures++; Poll(id, new(prep.Id, null, "测试登录失败")); }
                else { used.Add(prep.Login); Poll(id, new(prep.Id, (30000 + index).ToString())); }
            }
            var view = Poll(mains[0]);
            if (!view.Active) break;
            if (view.Assignment is not { } first) continue;
            var round = first.Round;
            var party = roster.Where(id => Poll(id).Assignment?.Round.RoundId == round.RoundId).ToArray();
            Assert.Equal(4, party.Length);
            Assert.Equal(4, round.MemberNames.Count);
            Assert.Equal(2, round.ChuanSan!.Worlds.Count(uid => !mains.Contains(uid)));
            Assert.Equal(mainWorlds && groups == 0 ? mains : [], round.ChuanSan.Worlds.Where(mains.Contains));
            Assert.Equal(follow, round.ChuanSan.HoldersFollow);
            Assert.Equal(2, round.ChuanSan.Worlds.Count(uid => !mains.Contains(uid)));
            Assert.All(party, id => Assert.False(Poll(id).Assignment!.Permit));
            foreach (var id in party) Poll(id, report: new(round.RoundId, "prepared", Manifest: "same", PlannedRoutes: 6));
            Assert.All(party, id => Assert.True(Poll(id).Assignment!.Permit));
            maxPrepared = Math.Max(maxPrepared, roster.Count(id => Poll(id).Prepare != null));
            foreach (var id in party)
                Poll(id, report: new(round.RoundId, "released", "completed", CompletedWorlds: round.ChuanSan.Worlds));
            foreach (var uid in round.ChuanSan.Worlds) Assert.True(completed.Add(uid));
            groups++;
            if (stop) h.Ops.SyncChuanSan(clients[mains[0]], new(room, "stop", ExpectedBatch: batch.BatchId));
        }
        var final = Poll(mains[0]);
        Assert.False(final.Active, final.Summary);
        Assert.Equal(expected, completed.Count(id => !mains.Contains(id)));
        Assert.Equal(expected / 2, groups);
        Assert.Equal(3, failures);
        Assert.Equal(environments - 2, maxPrepared);
        Assert.Contains($"{expected}/{target}", final.Summary);
        Assert.False(h.Ops.SyncChuanSan(clients[mains[0]], start).Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChuanSanRecoversOnlyUnfinishedWorldAfterRestartOrStopsOnExp(bool exp)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var auth = new ControlRoomAuth(root);
        string[] ids = ["10001", "20001", "20002", "20003"];
        var settings = new ChuanSanRoomSettings([ids[0]], 2, 2, false, false, false, true);
        var code = auth.Create(Password, ids[0], ids, roomType: ControlRoomType.ChuanSan,
            chuanSanSettings: settings, gameNicknames: ids.ToDictionary(x => x, x => "玩家" + x)).RoomCode;
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        var clients = new Dictionary<string, GatewayHandlerContext>();
        async Task ConnectRoster()
        {
            foreach (var id in ids)
            {
                var client = clients[id] = await Connect(h);
                Assert.True(Payload<ControlRoomPlayersResult>(await Command(h, client, "control.joinRoom", new
                {
                    roomCode = code, playerUid = id, playerName = id, password = Password, requireReady = true,
                    clientInstanceId = "stable-" + id
                })).Success);
                var status = Status(code, id);
                status.TaskStatusAvailable = true;
                status.ConfigGroupTasks = new() { ["该房间的绑定"] = ["锄地一条龙（联机）"] };
                Assert.True((await Ready(h, client, status)).Success);
            }
        }
        await ConnectRoster();
        var pool = h.Ops.ManageChuanSanPool(new(code, ids[0], Password));
        var accounts = new[] { new ChuanSanAccount("A", "test-a", ids[1]), new ChuanSanAccount("B", "test-b", ids[2]) };
        Assert.False(h.Ops.ManageChuanSanPool(new(code, ids[0], Password, [accounts[0], accounts[0]], Revision: pool.Revision)).Accepted);
        Assert.True(h.Ops.ManageChuanSanPool(new(code, ids[0], Password, accounts, Revision: pool.Revision)).Accepted);
        var start = new ChuanSanRequest(code, "start", "recovery", Revision: auth.ReadChuanSanRegistration(code)!.Value.Revision);
        ChuanSanReply Poll(string id, ChuanSanLoginReport? login = null, PotReport? report = null) =>
            h.Ops.SyncChuanSan(clients[id], new(code, Login: login, Report: report));
        var batch = h.Ops.SyncChuanSan(clients[ids[0]], start);
        Assert.True(batch.Accepted, batch.Reason);
        foreach (var id in ids[..3])
        {
            var prep = Poll(id).Prepare!;
            var verified = Poll(id, new(prep.Id, id));
            if (id == ids[0]) continue;
            Assert.True(verified.Prepare!.Switch);
            Assert.Equal(id == ids[1] ? "A" : "B", verified.Prepare.Login);
            Assert.Equal(verified.Prepare.Id, Poll(id, new(prep.Id, id)).Prepare!.Id);
            Poll(id, new(verified.Prepare.Id, id == ids[1] ? "30001" : "30002", Nickname: "实际" + id));
        }
        var round = Poll(ids[0]).Assignment!.Round;
        Assert.Null(Poll(ids[3]).Prepare);
        Assert.Equal("实际20001", round.MemberNames["30001"]);
        foreach (var id in ids[..3]) Poll(id, report: new(round.RoundId, "prepared", Manifest: "same", PlannedRoutes: 6));
        Assert.True(Poll(ids[0]).Assignment!.Permit);
        var released = new PotReport(round.RoundId, "released", "failed", CompletedWorlds: ["30001"]);
        Poll(ids[0], report: exp ? released with { Result = "expCap" } : released);
        Poll(ids[1], report: released);
        auth = new ControlRoomAuth(root);
        h = new GatewayTestHarness(controlRoomAuth: auth);
        await ConnectRoster();
        Assert.Equal(batch.BatchId, h.Ops.SyncChuanSan(clients[ids[0]], start).BatchId);
        Assert.Equal(round.RoundId, Poll(ids[2]).Assignment!.Round.RoundId);
        Assert.True(Poll(ids[2]).Assignment!.Cancel);
        var after = Poll(ids[2], report: released);
        Assert.Contains("1/2", after.Summary);
        if (exp)
        {
            Assert.False(after.Active);
            Assert.Contains("所有经验", after.Summary);
            return;
        }
        var resumed = after.Assignment!.Round;
        Assert.NotEqual(round.RoundId, resumed.RoundId);
        Assert.Equal(round.MemberNames.Keys, resumed.MemberNames.Keys);
        Assert.Equal("30002", Assert.Single(resumed.ChuanSan!.Worlds));
        Assert.False(Poll(ids[0], report: released with { Result = "expCap" }).Assignment!.Permit);
        foreach (var id in ids[..3]) Poll(id, report: new(resumed.RoundId, "prepared", Manifest: "same", PlannedRoutes: 6));
        foreach (var id in ids[..3]) Poll(id, report: new(resumed.RoundId, "released", "completed", CompletedWorlds: ["30002"]));
        Assert.False(Poll(ids[0]).Active);
        Assert.Contains("2/2", Poll(ids[0]).Summary);
    }

    [Fact]
    public async Task ChuanSanSettingsAreAtomicVersionedAndNeverStartOrdinaryHoeing()
    {
        var root = Path.Combine(Path.GetTempPath(), "chuansan-" + Guid.NewGuid().ToString("N"));
        string[] roster = ["10001", "10002", "10003"];
        var settings = new ChuanSanRoomSettings(["10001", "10002"], 2, 5, true, false, true, false);
        var server = new GatewayTestHarness(controlRoomAuth: new ControlRoomAuth(root));
        var client = await Connect(server);
        var payload = new { playerUid = roster[0], password = Password, allowedUids = roster,
            roomType = ControlRoomType.ChuanSan, chuanSanSettings = settings };
        Assert.False(Payload<ControlRoomCreateResult>(await Command(server, client, "control.createRoom", payload)).Success);
        var hello = await Command(server, client, "session.hello", new { clientKind = "assistant", clientVersion = "test",
            protocolVersion = 3, capabilities = new[] { ChuanSanRoomSettings.Capability } });
        Assert.Contains(ChuanSanRoomSettings.Capability, hello.Payload!["capabilities"]!.Deserialize<string[]>()!);
        var created = Payload<ControlRoomCreateResult>(await Command(server, client, "control.createRoom", payload));
        Assert.True(created.Created, created.Reason);
        var roomCode = created.RoomCode;
        var member = new { roomCode, playerUid = roster[1], password = Password };
        var read = await Query(server, client, "control.roomMemberGet", member);
        var revision = read.Payload!["room"]!["chuanSanRevision"]!.GetValue<string>();
        Assert.Equal(5, read.Payload["room"]!["chuanSanSettings"]!["holderWorlds"]!.GetValue<int>());
        Assert.False((await Query(server, client, "control.roomMemberGet", member with { password = "wrong" })).Payload!["success"]!.GetValue<bool>());
        var update = new { roomCode, member.playerUid, password = Password, roomType = ControlRoomType.ChuanSan,
            chuanSanSettings = settings with { HolderWorlds = 30, HoldersFollow = true }, expectedChuanSanRevision = revision };
        Assert.False((await Command(server, client, "control.roomMemberType", update with { chuanSanSettings = settings with { HoldersPerGroup = 3 } })).Payload!["success"]!.GetValue<bool>());
        Assert.True((await Command(server, client, "control.roomMemberType", update)).Payload!["success"]!.GetValue<bool>());
        Assert.False((await Command(server, client, "control.roomMemberType", update with { chuanSanSettings = settings })).Payload!["success"]!.GetValue<bool>());
        Assert.False(Payload<ControlRoomCreateResult>(await Command(server, client, "control.createRoom", payload)).Created);
        var auth = new ControlRoomAuth(root);
        var restored = auth.ReadMemberRegistration(roomCode, roster[0], Password)!;
        Assert.Equal(30, restored.ChuanSanSettings!.HolderWorlds);
        Assert.True(restored.ChuanSanSettings.HoldersFollow);
        Assert.Null(restored.MemberPurchaseSettings);
        Assert.True((await Join(server, client, roomCode, roster[0])).Success);
        Assert.True((await Ready(server, client, Status(roomCode, roster[0]))).Success);
        Assert.False((await Online(server, client, roomCode, 1)).Success);
        foreach (var key in new[] { "", "一键传奇" })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => server.Ops.BeginManualCoordinatedBatchAsync(
                client, Guid.NewGuid().ToString("N"), [roster[0]], null, quickCommandKey: key));
            Assert.Equal("hoeing_room_type_chuansan", error.Message);
        }
        Assert.False(server.Ops.ManagePotSettings(new(roomCode, roster[0], Password, new([roster[2]]))).Accepted);
        Assert.False(server.Ops.SaveMemberPurchaseSettings(roomCode, roster[0], Password, new([.. roster])).Success);
        Assert.False(server.Ops.SaveMemberRoomType(roomCode, roster[0], Password, ControlRoomType.Hoeing, expectedChuanSanRevision: revision).Success);
        Assert.True(server.Ops.SaveMemberRoomType(roomCode, roster[0], Password, ControlRoomType.Hoeing,
            expectedChuanSanRevision: restored.ChuanSanRevision).Success);
        Assert.Null(new ControlRoomAuth(root).ReadMemberRegistration(roomCode, roster[0], Password)!.ChuanSanSettings);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(1, 3)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 1)]
    public void ChuanSanValidatesFixedPartyAndMainRoster(int mains, int holders)
    {
        string[] roster = ["1", "2", "3", "4"];
        var settings = new ChuanSanRoomSettings(roster[..mains], holders, 30, false, false, false, false);
        Assert.Null(settings.Validate(roster));
        Assert.Equal(mains + holders, settings.PartySize);
        Assert.NotNull((settings with { MainUids = [] }).Validate(roster));
        Assert.NotNull((settings with { MainUids = ["1", "1"] }).Validate(roster));
        Assert.NotNull((settings with { MainUids = ["5"] }).Validate(roster));
        Assert.NotNull((settings with { MainUids = roster }).Validate(roster));
        Assert.NotNull((settings with { HoldersPerGroup = 0 }).Validate(roster));
        Assert.NotNull((settings with { HoldersPerGroup = 5 - mains }).Validate(roster));
        Assert.NotNull((settings with { HolderWorlds = 0 }).Validate(roster));
    }

    [Fact]
    public async Task RegistrationsKeepIdsCredentialsAndQuotaAcrossServiceRestart()
    {
        Assert.Equal(30, ControlRoomAuth.DefaultMaxRoomsPerUid);
        var root = Path.Combine(Path.GetTempPath(), "control-registry-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = new GatewayTestHarness(controlRoomAuth: new ControlRoomAuth(root));
            var oldCode = RoomLogContext.ComputeControlCode(["10001", "10002"]);
            var firstConnection = await Connect(first);
            Assert.True((await Join(first, firstConnection, oldCode, "10001", ["10002", "10001"])).Success);
            var issued = new HashSet<string>(StringComparer.Ordinal);
            var creator = await Connect(first);
            Assert.Equal(oldCode, (await Create(first, creator, "10001", ["10002", "10001"])).RoomCode);
            for (var i = 0; i < ControlRoomAuth.DefaultMaxRoomsPerUid; i++)
            {
                string[] roster = ["10001", "10002", (20000 + i).ToString()];
                var created = await Create(first, creator, "10001", roster);
                Assert.True(created.Success);
                Assert.Equal(RoomLogContext.ComputeControlCode(roster), created.RoomCode);
                Assert.True(issued.Add(created.RoomCode));
            }
            Assert.DoesNotContain(Password, File.ReadAllText(Path.Combine(root, "registry.json")), StringComparison.Ordinal);

            var restarted = new GatewayTestHarness(controlRoomAuth: new ControlRoomAuth(root));
            var fresh = await Connect(restarted);
            Assert.Equal(oldCode, (await Create(restarted, fresh, "10002", ["10002", "10001"])).RoomCode);
            Assert.False((await Create(restarted, fresh, "10001", ["10001", "99999"])).Success);
            Assert.True((await Create(restarted, fresh, "10002", ["10002"])).Success);
            foreach (var code in issued.Append(oldCode))
                Assert.True((await Access(restarted, fresh, code, "10002")).Success);
            Assert.False((await Join(restarted, fresh, oldCode, "10002", password: "incorrect")).Success);
            Assert.False((await Join(restarted, fresh, issued.First(), "10003")).Success);
            Assert.False((await Join(restarted, fresh, "NOEXST", "10002")).Success);
            Assert.True((await Join(restarted, fresh, oldCode, "10002")).Success);
            Assert.True((await Ready(restarted, fresh, Status(oldCode, "10002"))).Success);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ExistingNonDerivedCodeIsReusedWithoutChangingItsRegistration()
    {
        var root = Path.Combine(Path.GetTempPath(), "control-registry-previous-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string oldCode = "OLD123";
            string[] roster = ["10001", "10002"];
            var auth = new ControlRoomAuth(root);
            var created = auth.Create(Password, roster[0], roster, roomType: "hoeing");
            var path = Path.Combine(root, "registry.json");
            // Model a registration made by the previous random-number version.
            var registry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            registry[oldCode] = registry[created.RoomCode]!.DeepClone();
            registry.Remove(created.RoomCode);
            File.WriteAllText(path, registry.ToJsonString());

            var reopened = new ControlRoomAuth(root);
            var reused = reopened.Create(Password, roster[1], roster.Reverse().ToArray(), roomType: "purchase");
            Assert.True(reused.Success);
            Assert.Equal(oldCode, reused.RoomCode);
            Assert.Equal("hoeing", reused.RoomType);
            Assert.Single(reopened.ReadRegistrations());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task OwnerCanDeleteOnlyBoundIdleRoomsAndOnlyExplicitCreateRebuildsTheSameCode()
    {
        const string uid = "10001";
        var root = Path.Combine(Path.GetTempPath(), "control-registry-owner-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var owner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var ownerKey = Convert.ToBase64String(owner.ExportSubjectPublicKeyInfo());
            var auth = new ControlRoomAuth(root, 1);
            var h = new GatewayTestHarness(controlRoomAuth: auth);
            var manager = await Connect(h);
            // Pre-upgrade registration has the creator's UID but no management key.
            var room = (await Create(h, manager, uid, [uid, "10002"])).RoomCode;
            Assert.False(auth.BindOwner(room, "10002", ownerKey).Success);
            Assert.True(auth.BindOwner(room, uid, ownerKey).Success);

            async Task<object> Proof(string action, string code, ECDsa key, GatewayHandlerContext ctx)
            {
                var response = await Query(h, ctx, GatewayProtocol.Names.ControlRoomOwnerChallenge,
                    new { action, playerUid = uid, roomCode = code });
                var challenge = response.Payload!["challenge"]!.GetValue<string>();
                return new
                {
                    playerUid = uid, roomCode = code, challenge,
                    ownerPublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                    signature = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes($"{action}\n{uid}\n{code}\n{challenge}"), HashAlgorithmName.SHA256))
                };
            }

            var list = await Query(h, manager, GatewayProtocol.Names.ControlRoomOwnerList, await Proof("list", "", owner, manager));
            Assert.Equal(room, Assert.Single(list.Payload!["rooms"]!.AsArray())!["roomCode"]!.GetValue<string>());
            var unrelated = await Query(h, manager, GatewayProtocol.Names.ControlRoomOwnerList, await Proof("list", "", other, manager));
            Assert.Empty(unrelated.Payload!["rooms"]!.AsArray());
            var impostorDelete = await Command(h, manager, GatewayProtocol.Names.ControlRoomOwnerDelete, await Proof("delete", room, other, manager));
            Assert.False(Payload<ControlRoomManagementResult>(impostorDelete).Success);

            var member = await Connect(h);
            var delete = await Proof("delete", room, owner, manager);
            Assert.False(Payload<ControlRoomManagementResult>(await Command(h, member, GatewayProtocol.Names.ControlRoomOwnerDelete, delete)).Success);
            Assert.True((await Join(h, member, room, "10002", playerName: "测试成员")).Success);
            Assert.False(Payload<ControlRoomManagementResult>(await Command(h, manager, GatewayProtocol.Names.ControlRoomOwnerDelete, delete)).Success);
            Assert.True((await Ready(h, member, Status(room, "10002"))).Success);
            auth.RememberMemberName(room, "99999", "名单外昵称");
            var loggedMembers = (await Query(h, manager, GatewayProtocol.Names.ControlRoomOwnerList, await Proof("list", "", owner, manager)))
                .Payload!["rooms"]!.AsArray()[0]!["members"]!.Deserialize<RoomHoeingMember[]>(GatewayJson.Options)!;
            Assert.Equal(new[] { new RoomHoeingMember(uid, ""), new RoomHoeingMember("10002", "测试成员") }, loggedMembers);
            Assert.Single(h.Ops.SearchRegisteredControlRooms("测试成员", 1, 10, "busy", "bound", "members").Rooms);
            Assert.Empty(h.Ops.SearchRegisteredControlRooms("测试成员", 1, 10, "idle", "bound", "members").Rooms);
            Assert.Single(new ControlRoomAuth(root, 1).ReadRegistrations(uid)[0].Members.Where(m => m.Name == "测试成员"));
            Assert.False(h.Ops.DeleteRegisteredControlRoom(room).Success);
            Assert.True((await Leave(h, member, room)).Success);
            Assert.True(Payload<ControlRoomManagementResult>(await Command(h, manager, GatewayProtocol.Names.ControlRoomOwnerDelete, delete)).Success);
            Assert.True(Payload<ControlRoomManagementResult>(await Command(h, manager, GatewayProtocol.Names.ControlRoomOwnerDelete, delete)).Success);

            var restartedAuth = new ControlRoomAuth(root, 1);
            var restarted = new GatewayTestHarness(controlRoomAuth: restartedAuth);
            Assert.Equal(ControlRoomAuthResult.RoomNotFound, restartedAuth.Authenticate(room, Password, uid, [uid], allowLegacyCreate: true));
            Assert.Empty(restartedAuth.ReadRegistrations(uid));
            var reconnected = await Connect(restarted);
            var staleDelete = await ProofOn(restarted, reconnected);
            const string newPassword = "fixture-rebuilt-password";
            object Rebuild(string password, string type, string nickname) => new
            {
                playerUid = uid, password, allowedUids = new[] { "10002", uid }, ownerPublicKey = ownerKey,
                roomType = type, gameNicknames = new Dictionary<string, string> { [uid] = nickname }
            };
            var rebuilt = Payload<ControlRoomCreateResult>(await Command(restarted, reconnected, GatewayProtocol.Names.ControlCreateRoom,
                Rebuild(newPassword, "purchase", "重建昵称")));
            Assert.True(rebuilt.Success);
            Assert.Equal(room, rebuilt.RoomCode);
            Assert.Equal("purchase", rebuilt.RoomType);
            Assert.True(rebuilt.NicknamesSaved);
            Assert.False(Payload<ControlRoomManagementResult>(await Command(restarted, reconnected, GatewayProtocol.Names.ControlRoomOwnerDelete, staleDelete)).Success);
            Assert.False((await Access(restarted, reconnected, room, uid)).Success);
            var repeated = Payload<ControlRoomCreateResult>(await Command(restarted, reconnected, GatewayProtocol.Names.ControlCreateRoom,
                Rebuild(newPassword, "hoeing", "不应覆盖")));
            Assert.Equal(room, repeated.RoomCode);
            Assert.Equal("purchase", repeated.RoomType);
            Assert.False(repeated.NicknamesSaved);
            Assert.Equal("重建昵称", restartedAuth.ReadGameNicknames(room)[uid]);
            Assert.Single(restartedAuth.ReadRegistrations(uid, ownerKey));
            Assert.True((await Join(restarted, reconnected, room, uid, password: newPassword)).Success);

            async Task<object> ProofOn(GatewayTestHarness harness, GatewayHandlerContext ctx)
            {
                var response = await Query(harness, ctx, GatewayProtocol.Names.ControlRoomOwnerChallenge,
                    new { action = "delete", playerUid = uid, roomCode = room });
                var challenge = response.Payload!["challenge"]!.GetValue<string>();
                return new { playerUid = uid, roomCode = room, challenge, ownerPublicKey = ownerKey,
                    signature = Convert.ToBase64String(owner.SignData(Encoding.UTF8.GetBytes($"delete\n{uid}\n{room}\n{challenge}"), HashAlgorithmName.SHA256)) };
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task RegisteredMemberCanReadAndDeleteIdleLegacyRoomWithoutCreatorOrOwnerKey()
    {
        var auth = new ControlRoomAuth();
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        const string member = "10002";
        var legacy = RoomLogContext.ComputeControlCode(["10001", member]);
        var unrelated = "TEST01";
        Assert.Equal(ControlRoomAuthResult.Joined, auth.Authenticate(legacy, Password, "10001", ["10001", member], allowLegacyMigration: true));
        Assert.Equal(ControlRoomAuthResult.Joined, auth.Authenticate(unrelated, Password, member, [], allowLegacyCreate: true));
        var ctx = await Connect(h);
        var payload = new { roomCode = legacy, playerUid = member, password = Password };
        var success = (await Query(h, ctx, GatewayProtocol.Names.ControlRoomMemberGet, payload)).Payload!;
        Assert.True(success["success"]!.GetValue<bool>());
        Assert.Null(success["room"]!["creatorUid"]);
        Assert.Equal(2, success["room"]!["members"]!.AsArray().Count);
        Assert.False(success["room"]!["busy"]!.GetValue<bool>());
        foreach (var denied in new[] { new { roomCode = legacy, playerUid = member, password = "wrong" },
                     new { roomCode = legacy, playerUid = "10003", password = Password },
                     new { roomCode = unrelated, playerUid = member, password = Password } })
        {
            var result = (await Query(h, ctx, GatewayProtocol.Names.ControlRoomMemberGet, denied)).Payload!;
            Assert.False(result["success"]!.GetValue<bool>());
            Assert.Null(result["room"]);
            Assert.False(Payload<ControlRoomManagementResult>(await Command(h, ctx, GatewayProtocol.Names.ControlRoomMemberDelete, denied)).Success);
        }
        var active = await Connect(h);
        Assert.True((await Join(h, active, legacy, "10001")).Success);
        Assert.False(Payload<ControlRoomManagementResult>(await Command(h, ctx, GatewayProtocol.Names.ControlRoomMemberDelete, payload)).Success);
        Assert.True((await Leave(h, active, legacy)).Success);
        h.Ops.SetControlRoomUidBlocked(member, true);
        Assert.False(Payload<ControlRoomManagementResult>(await Command(h, ctx, GatewayProtocol.Names.ControlRoomMemberDelete, payload)).Success);
        h.Ops.SetControlRoomUidBlocked(member, false);
        Assert.True(Payload<ControlRoomManagementResult>(await Command(h, ctx, GatewayProtocol.Names.ControlRoomMemberDelete, payload)).Success);
        Assert.Equal(ControlRoomAuthResult.RoomNotFound, auth.Authenticate(legacy, Password, "10001", ["10001", member], allowLegacyMigration: true));
        Assert.Single(auth.ReadRegistrations(), room => room.RoomCode == unrelated);
    }

    [Fact]
    public async Task BlacklistDisconnectsCurrentMemberAndBlocksBothJoinPathsAndCreationAcrossRestart()
    {
        const string uid = "10001";
        var root = Path.Combine(Path.GetTempPath(), "control-registry-block-" + Guid.NewGuid().ToString("N"));
        try
        {
            var h = new GatewayTestHarness(controlRoomAuth: new ControlRoomAuth(root));
            var creator = await Connect(h);
            var room = (await Create(h, creator, "10002", [uid, "10002"])).RoomCode;
            var disconnected = false;
            var member = (await Connect(h)) with { AbortConnection = () => disconnected = true };
            Assert.True((await Join(h, member, room, uid)).Success);
            Assert.True((await Ready(h, member, Status(room, uid))).Success);
            h.Ops.SetControlRoomUidBlocked(uid, true);
            Assert.True(disconnected);
            Assert.Empty(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Where(player => player.Online));
            Assert.False((await Online(h, member, room, 1)).Success);
            Assert.True((await Join(h, creator, room, "10002")).Success);

            var auth = new ControlRoomAuth(root);
            var restarted = new GatewayTestHarness(controlRoomAuth: auth);
            var fresh = await Connect(restarted);
            var worldHost = await Connect(restarted);
            var world = await restarted.Ops.CreateRoomAsync(worldHost, playerUid: "10002", reportedVersion: "1.0.0");
            var legacyWorld = await restarted.Ops.CreateRoomAsync(GatewayHandlerContext.Legacy("legacy-world-host"), playerUid: "10003", reportedVersion: "1.0.0");
            var rejectedCreate = await Command(restarted, fresh, GatewayProtocol.Names.RoomCreate, new { playerUid = uid, reportedVersion = "1.0.0" });
            Assert.Equal(ControlRoomAuth.BlockedUidReason, rejectedCreate.Payload!["error"]!["message"]!.GetValue<string>());
            var noUid = await Command(restarted, fresh, GatewayProtocol.Names.RoomCreate, new { reportedVersion = "1.0.0" });
            Assert.NotNull(GatewayTestHarness.ErrorCode(noUid));
            var rejectedJoin = await Command(restarted, fresh, GatewayProtocol.Names.RoomJoin, new { roomCode = world.Code, playerUid = uid, reportedVersion = "1.0.0" });
            Assert.Equal(ControlRoomAuth.BlockedUidReason, rejectedJoin.Payload!["error"]!.GetValue<string>());
            var legacyCtx = GatewayHandlerContext.Legacy("legacy-world-client");
            var legacyCreate = await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Ops.CreateRoomAsync(legacyCtx, playerUid: uid));
            Assert.Equal(ControlRoomAuth.BlockedUidReason, legacyCreate.Message);
            Assert.Equal(ControlRoomAuth.BlockedUidReason, (await restarted.Ops.JoinRoomAsync(legacyCtx, legacyWorld.Code, playerUid: uid)).Error);
            Assert.Single(restarted.RoomManager.GetRoom(world.Code)!.Players);
            Assert.Single(restarted.RoomManager.GetRoom(legacyWorld.Code)!.Players);
            Assert.Equal(new[] { uid }, auth.ReadBlockedUids());
            Assert.Equal(ControlRoomAuth.BlockedUidReason, (await Create(restarted, fresh, uid, [uid])).Reason);
            Assert.Equal(ControlRoomAuth.BlockedUidReason, (await Join(restarted, fresh, room, uid)).Reason);
            var legacy = await restarted.Ops.JoinControlRoomAsync(GatewayHandlerContext.Legacy("legacy-blocked"),
                room, Password, uid, "blocked");
            Assert.Equal(ControlRoomAuth.BlockedUidReason, legacy.Reason);
            restarted.Ops.SetControlRoomUidBlocked(uid, false);
            Assert.Empty(new ControlRoomAuth(root).ReadBlockedUids());
            Assert.True((await Join(restarted, fresh, room, uid)).Success);
            var worldAborted = false;
            var directBgi = (await Connect(restarted)) with { AbortConnection = () => worldAborted = true };
            Assert.True((await restarted.Ops.JoinRoomAsync(directBgi, world.Code, playerUid: uid, reportedVersion: "1.0.0")).Success);
            restarted.Ops.SetControlRoomUidBlocked(uid, true);
            Assert.True(worldAborted);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task CandidateIsReadOnlyAndOnlyFlushesValidCommandsForItsOwnRoomAfterReady()
    {
        var clock = new Clock();
        var h = new GatewayTestHarness(controlTimeProvider: clock);
        var senderA = await Connect(h); var senderB = await Connect(h); var candidate = await Connect(h);
        var a = (await Create(h, senderA, "sender-a", ["sender-a", "same-uid"])).RoomCode;
        var b = (await Create(h, senderB, "sender-b", ["sender-b", "same-uid"])).RoomCode;
        Assert.True((await Join(h, senderA, a, "sender-a")).Success);
        Assert.True((await Ready(h, senderA, Status(a, "sender-a"))).Success);
        Assert.True((await Join(h, senderB, b, "sender-b")).Success);
        Assert.True((await Ready(h, senderB, Status(b, "sender-b"))).Success);

        async Task Send(GatewayHandlerContext sender, string roomCode, string targetUid, string id, int seconds) =>
            await h.Ops.SendRemoteCommandAsync(sender, new RemoteCommand
            {
                Cmd = "pause", RoomCode = roomCode, Target = [targetUid], CommandId = id,
                ExpiresAtUtc = clock.Now.AddSeconds(seconds),
            });
        await Send(senderA, a, "same-uid", "only-A", 60);
        await Send(senderB, b, "same-uid", "expired-B", 1);
        await Send(senderB, b, "same-uid", "valid-B", 60);
        clock.Now += TimeSpan.FromSeconds(2);
        var prepared = await Join(h, candidate, b, "same-uid");
        Assert.True(prepared.Success);
        Assert.True(prepared.PlayersUpdate!.Full);
        Assert.Equal("sender-b", Assert.Single(prepared.PlayersUpdate.Players!).PlayerUid);
        Assert.False((await Join(h, candidate, a, "same-uid")).Success);
        Assert.False((await Leave(h, candidate, a)).Success);
        Assert.False(Payload<ControlRoomPlayersResult>(await Command(h, candidate, "control.roomSnapshot", new { roomCode = a })).Success);
        Assert.True(Payload<ControlRoomPlayersResult>(await Command(h, candidate, "control.roomSnapshot", new { roomCode = b })).Success);
        Assert.False((await Online(h, candidate, b, 1)).Success);
        Assert.False((await Ready(h, candidate, Status(b, "someone-else"))).Success);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.BeginManualCoordinatedBatchAsync(candidate, "attempt", ["sender-b"], null));
        await Send(candidate, b, "sender-b", "not-ready", 60);
        h.GatewayGroups.Verify(g => g.AddToGroupAsync(candidate.ConnectionId, "CTRL_" + b,
            It.IsAny<CancellationToken>()), Times.Never);

        var activated = await Ready(h, candidate, Status(b, "same-uid"));
        Assert.True(activated.Success);
        var member = Assert.Single(activated.PlayersUpdate!.Players!.Where(player => player.PlayerUid == "same-uid"));
        Assert.Equal(new[] { "该房间的绑定" }, member.OnlineHoeingGroupNames);
        Assert.True((await Ready(h, candidate, Status(b, "same-uid"))).Success);
        var delivered = Assert.Single(h.GatewayClientProxy.Invocations
            .Select(call => (call.Arguments[1] as object?[])?.FirstOrDefault()).OfType<GatewayEnvelope>()
            .Where(env => env.Name == "control.remoteCommand"));
        Assert.Equal(b, delivered.RoomCode);
        Assert.Equal("valid-B", delivered.Payload!["command"]!["commandId"]!.GetValue<string>());
        Assert.Equal("only-A", Assert.Single(h.RoomManager.GetAndClearPendingCommands("CTRL_" + a, "same-uid")).CommandId);
    }

    [Fact]
    public async Task LiveOnlineHeartbeatRenewsIntentWhileDuplicateGenerationAndExpiredIntentCannotRearm()
    {
        var clock = new Clock();
        var h = new GatewayTestHarness(controlTimeProvider: clock);
        var member = await Connect(h); var peer = await Connect(h);
        var room = (await Create(h, member, "member", ["member", "peer"])).RoomCode;
        Assert.True((await Join(h, member, room, "member")).Success);
        Assert.True((await Ready(h, member, Status(room, "member"))).Success);
        Assert.True((await Join(h, peer, room, "peer")).Success);
        Assert.True((await Ready(h, peer, Status(room, "peer"))).Success);
        Assert.True((await Online(h, member, room, 7)).Success);
        Assert.False((await Online(h, member, "OTHER1", 7)).Success);
        Assert.False((await Online(h, member, room, 6)).Success);
        Assert.True((await Leave(h, member, room)).Busy);
        var initialExpires = h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "member").OnlineReadyExpireTime;

        // 未携带 OnlineReady=true 的普通心跳不续期；携带 OnlineReady=true 的存活心跳顺延 30 分钟
        clock.Now += TimeSpan.FromMinutes(20);
        await h.Ops.ReportControlStatusAsync(member, Status(room, "member"));
        Assert.Equal(initialExpires, h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "member").OnlineReadyExpireTime);

        var status = Status(room, "member"); status.OnlineReady = true; status.OnlineMode = "command";
        await h.Ops.ReportControlStatusAsync(member, status);
        var renewedExpires = h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "member").OnlineReadyExpireTime;
        Assert.Equal(clock.Now.UtcDateTime + TimeSpan.FromMinutes(30), renewedExpires);
        Assert.True(renewedExpires > initialExpires);

        // 重复上报同一 generation 仅返回幂等回执，不延长到期时间
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.True((await Online(h, member, room, 7)).Success);
        Assert.Equal(renewedExpires, h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "member").OnlineReadyExpireTime);

        // 超过最初的 30 分钟节点后，已由心跳续期的成员仍保持就绪与忙碌
        clock.Now = new DateTimeOffset(initialExpires, TimeSpan.Zero);
        Assert.True((await Access(h, peer, room, "member")).Busy);
        Assert.True(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "member").OnlineReady);

        // 停止心跳直到续期后的到期点：准入与访问在扫描前即判定超时过期，且晚到心跳/重复代序号不能复活
        clock.Now = new DateTimeOffset(renewedExpires, TimeSpan.Zero);
        Assert.False((await Access(h, peer, room, "member")).Busy);
        Assert.True((await Online(h, peer, room, 8)).Success);
        Assert.Null(h.Ops.CurrentCoordinatedBatch(peer));
        var expiredMember = h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "member");
        Assert.False(expiredMember.OnlineReady);
        Assert.Equal("none", expiredMember.OnlineMode);
        Assert.Equal(7, expiredMember.ExpiredOnlineEventGeneration);

        await h.Ops.ReportControlStatusAsync(member, status);
        Assert.False((await Access(h, peer, room, "member")).Busy);
        Assert.False(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "member").OnlineReady);
        Assert.True((await Online(h, member, room, 7)).Success); // receipt only, never rearms
        Assert.True((await Leave(h, member, room)).Success);
        Assert.True((await Leave(h, member, room)).Success);
        Assert.False((await Access(h, peer, room, "member")).Joined);
        await h.Ops.ReportControlStatusAsync(member, status);
        Assert.False((await Online(h, member, room, 7)).Success);
        Assert.False((await Join(h, member, room, "member")).Success);

        // 显式撤回上线后，晚到的 OnlineReady=true 心跳也不能复活意图
        Assert.True((await Online(h, peer, room, 8, isOnlineReady: false)).Success);
        var peerStatus = Status(room, "peer"); peerStatus.OnlineReady = true; peerStatus.OnlineMode = "command";
        await h.Ops.ReportControlStatusAsync(peer, peerStatus);
        Assert.False((await Access(h, peer, room, "peer")).Busy);
        Assert.False(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "peer").OnlineReady);
        Assert.True((await Leave(h, peer, room)).Success);
    }

    [Fact]
    public async Task EarlyOnlineMembersStayArmedAcrossHoursOfHeartbeatsAndStartBatchWhenLastMemberJoins()
    {
        var clock = new Clock();
        var h = new GatewayTestHarness(controlTimeProvider: clock);
        var c1 = await Connect(h); var c2 = await Connect(h); var c3 = await Connect(h); var c4 = await Connect(h);
        string[] roster = ["u1", "u2", "u3", "u4"];
        var room = (await Create(h, c1, "u1", roster)).RoomCode;
        foreach (var (ctx, uid) in new[] { (c1, "u1"), (c2, "u2"), (c3, "u3"), (c4, "u4") })
        {
            Assert.True((await Join(h, ctx, room, uid)).Success);
            Assert.True((await Ready(h, ctx, Status(room, uid, expected: 4))).Success);
        }

        // 05:11 成员 1 先上线；随后 05:48 / 05:51 成员 2、3 上线；期间持续 15 分钟心跳与定时扫描超过 2 小时
        Assert.True((await Online(h, c1, room, 51)).Success);
        var armed = new HashSet<(GatewayHandlerContext Ctx, string Uid)> { (c1, "u1") };
        for (var step = 1; step <= 9; step++)
        {
            clock.Now += TimeSpan.FromMinutes(15);
            foreach (var (ctx, uid) in armed)
            {
                var st = Status(room, uid, expected: 4);
                st.OnlineReady = true;
                st.OnlineMode = "command";
                await h.Ops.ReportControlStatusAsync(ctx, st);
            }
            await h.Ops.ScanControlRoomTimeoutsAsync();
            if (step == 2)
            {
                Assert.True((await Online(h, c2, room, 21)).Success);
                armed.Add((c2, "u2"));
            }
            else if (step == 3)
            {
                Assert.True((await Online(h, c3, room, 20)).Success);
                armed.Add((c3, "u3"));
            }
        }

        var playersBeforeFourth = h.RoomManager.GetControlRoomPlayers("CTRL_" + room);
        Assert.All(["u1", "u2", "u3"], uid =>
        {
            var p = playersBeforeFourth.Single(x => x.PlayerUid == uid);
            Assert.True(p.OnlineReady);
            Assert.Equal(0, p.ExpiredOnlineEventGeneration);
        });
        Assert.Null(h.Ops.CurrentCoordinatedBatch(c1));

        // 2 小时 15 分钟后第 4 人上线，应立刻凑齐 4/4 开批
        Assert.True((await Online(h, c4, room, 19)).Success);
        var batch = h.Ops.CurrentCoordinatedBatch(c4);
        Assert.NotNull(batch);
        Assert.Equal(4, batch!.ParticipantUids.Count);

        // 开批消费后，晚到心跳不得复活上线状态，且不被标为超时过期
        var late = Status(room, "u1", expected: 4); late.OnlineReady = true; late.OnlineMode = "command";
        await h.Ops.ReportControlStatusAsync(c1, late);
        var u1After = h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(x => x.PlayerUid == "u1");
        Assert.False(u1After.OnlineReady);
        Assert.Equal(0, u1After.ExpiredOnlineEventGeneration);
    }

    [Fact]
    public async Task ExplicitLeaveWithdrawsOnlyTheDepartingMembersWaitingIntent()
    {
        var h = new GatewayTestHarness();
        var leaving = await Connect(h);
        var peer = await Connect(h);
        var room = (await Create(h, leaving, "leaving", ["leaving", "peer"])).RoomCode;
        foreach (var (ctx, uid) in new[] { (leaving, "leaving"), (peer, "peer") })
        {
            Assert.True((await Join(h, ctx, room, uid)).Success);
            Assert.True((await Ready(h, ctx, Status(room, uid, expected: 3))).Success);
            Assert.True((await Online(h, ctx, room, 1)).Success);
        }

        Assert.True((await Leave(h, leaving, room)).Busy);
        Assert.True((await Leave(h, leaving, room, withdrawOnlineIntent: true)).Success);
        Assert.True((await Leave(h, leaving, room, withdrawOnlineIntent: true)).Success);
        Assert.False((await Online(h, leaving, room, 2)).Success);
        var departed = await Access(h, peer, room, "leaving");
        Assert.False(departed.Joined);
        Assert.False(departed.Busy);
        var remaining = await Access(h, peer, room, "peer");
        Assert.True(remaining.Joined);
        Assert.True(remaining.Busy);
        Assert.Null(h.Ops.CurrentCoordinatedBatch(peer));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CleanedMemberCanSwitchBeforePeerCleanupAndBgiDepartureReleasesTheirAdmission(bool bgiSwitch, bool peerStillRunning)
    {
        var h = new GatewayTestHarness();
        var leaving = await Connect(h);
        var peer = await Connect(h);
        var target = await Connect(h);
        var sourceRoom = (await Create(h, leaving, "leaving", ["leaving", "peer"])).RoomCode;
        var targetRoom = (await Create(h, target, "leaving", ["leaving"])).RoomCode;
        foreach (var (ctx, uid) in new[] { (leaving, "leaving"), (peer, "peer") })
        {
            Assert.True((await Join(h, ctx, sourceRoom, uid)).Success);
            Assert.True((await Ready(h, ctx, Status(sourceRoom, uid))).Success);
        }
        var batch = await h.Ops.BeginManualCoordinatedBatchAsync(leaving, "prior", ["leaving", "peer"], null);
        Task<CoordinatedBatchSnapshot> Update(GatewayHandlerContext ctx, string token, string stage, string result = "") =>
            h.Ops.UpdateCoordinatedBatchAsync(ctx, batch.Generation, token, batch.BatchId, "group",
                batch.Index, batch.Attempt, result, stage);
        foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
        {
            batch = await Update(leaving, "leaving-token", stage);
            batch = await Update(peer, "peer-token", stage);
        }
        Assert.Equal("running", batch.Phase);
        Assert.True((await Leave(h, leaving, sourceRoom, withdrawOnlineIntent: true)).Busy);
        batch = await Update(leaving, "leaving-token", "takeoverConfirmed", "succeeded");
        if (!peerStillRunning) batch = await Update(peer, "peer-token", "takeoverConfirmed", "succeeded");
        Assert.True((await Leave(h, leaving, sourceRoom, withdrawOnlineIntent: true, bgiPrioritySwitch: bgiSwitch)).Busy);
        batch = await Update(leaving, "leaving-token", peerStillRunning ? "roomSwitchCleaned" : "cleaned");
        Assert.Equal(peerStillRunning ? "running" : "completed", batch.Phase);
        Assert.False(batch.CleanupComplete);
        Assert.False((await Access(h, peer, sourceRoom, "leaving")).Busy);
        Assert.True((await Access(h, peer, sourceRoom, "peer")).Busy);
        Assert.True((await Leave(h, leaving, sourceRoom, withdrawOnlineIntent: true, bgiPrioritySwitch: bgiSwitch)).Success);
        Assert.True((await Join(h, target, targetRoom, "leaving")).Success);
        Assert.True((await Ready(h, target, Status(targetRoom, "leaving", expected: 1))).Success);
        Assert.False(h.Ops.CurrentCoordinatedBatch(peer)!.CleanupComplete);
        if (bgiSwitch)
        {
            var peerBlocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                h.Ops.BeginManualCoordinatedBatchAsync(target, "with-peer", ["leaving", "peer"], null));
            Assert.Equal("participant_batch_active_in_another_room", peerBlocked.Message);
            Assert.NotEqual(batch.BatchId, (await h.Ops.BeginManualCoordinatedBatchAsync(target, "next", ["leaving"], null)).BatchId);
        }
        else
        {
            var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                h.Ops.BeginManualCoordinatedBatchAsync(target, "next", ["leaving"], null));
            Assert.Equal("participant_batch_active_in_another_room", blocked.Message);
        }
        if (peerStillRunning) batch = await Update(peer, "peer-token", "takeoverConfirmed", "succeeded");
        batch = await Update(peer, "peer-token", "cleaned");
        Assert.True(batch.CleanupComplete);
        Assert.NotEqual(batch.BatchId, (await h.Ops.BeginManualCoordinatedBatchAsync(target, "next", ["leaving"], null)).BatchId);
    }

    [Fact]
    public async Task OnlineReceiptIsReadOnlyAndBoundToOriginalRoomConnectionAndGeneration()
    {
        var h = new GatewayTestHarness();
        var source = await Connect(h); var peer = await Connect(h); var replacement = await Connect(h);
        var room = (await Create(h, source, "source", ["source", "peer"])).RoomCode;
        foreach (var (ctx, uid) in new[] { (source, "source"), (peer, "peer") })
        {
            Assert.True((await Join(h, ctx, room, uid)).Success);
            Assert.True((await Ready(h, ctx, Status(room, uid))).Success);
        }
        async Task<bool> Receipt(GatewayHandlerContext ctx, string code, int generation) =>
            (await Query(h, ctx, "control.onlineReceipt", new { roomCode = code, generation })).Payload!["accepted"]!.GetValue<bool>();
        Assert.False(await Receipt(source, room, 7));
        Assert.True((await Online(h, source, room, 7)).Success);
        Assert.True(await Receipt(source, room, 7));
        Assert.False(await Receipt(peer, room, 7));
        Assert.False(await Receipt(source, "OTHER", 7));
        Assert.False(await Receipt(source, room, 8));
        Assert.True((await Online(h, source, room, 7, isOnlineReady: false)).Success);
        Assert.True(await Receipt(source, room, 7)); // Receipt survives withdrawal, but lookup must not re-arm it.
        Assert.False(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "source").OnlineReady);
        Assert.True((await Leave(h, source, room)).Success);
        Assert.False(await Receipt(source, room, 7));
        Assert.True((await Join(h, replacement, room, "source")).Success);
        Assert.True((await Ready(h, replacement, Status(room, "source"))).Success);
        Assert.False(await Receipt(replacement, room, 7));
        Assert.True((await Online(h, replacement, room, 7)).Success);
        var staleWithdraw = await Command(h, replacement, "control.reportOnlineEvent", new
            { roomCode = room, generation = 7, isOnlineReady = false, expectedConnectionId = source.ConnectionId });
        Assert.False(Payload<ControlRoomResult>(staleWithdraw).Success);
        Assert.True(h.RoomManager.GetControlRoomPlayers("CTRL_" + room).Single(p => p.PlayerUid == "source").OnlineReady);
        Assert.Null(h.Ops.CurrentCoordinatedBatch(replacement));
    }

    [Fact]
    public async Task FourthOnlineAfterConfirmedSwitchStartsOneNewRoomBatchWhileOldPeerFinishes()
    {
        var h = new GatewayTestHarness();
        var departing = await Connect(h);
        var staying = await Connect(h);
        var source = (await Create(h, departing, "moving", ["moving", "staying"])).RoomCode;
        foreach (var (ctx, uid) in new[] { (departing, "moving"), (staying, "staying") })
        {
            Assert.True((await Join(h, ctx, source, uid)).Success);
            Assert.True((await Ready(h, ctx, Status(source, uid))).Success);
        }
        var old = await h.Ops.BeginManualCoordinatedBatchAsync(departing, "old", ["moving", "staying"], null);
        Task<CoordinatedBatchSnapshot> Report(GatewayHandlerContext ctx, string stage, string result = "") =>
            h.Ops.UpdateCoordinatedBatchAsync(ctx, old.Generation, ctx.ConnectionId, old.BatchId, "group", 0, 0, result, stage);
        foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
        {
            await Report(departing, stage);
            await Report(staying, stage);
        }
        await Report(departing, "takeoverConfirmed", "succeeded");
        await Report(staying, "takeoverConfirmed", "succeeded");
        await Report(departing, "cleaned");

        string[] roster = ["first", "second", "third", "moving"];
        var clients = new[] { await Connect(h), await Connect(h), await Connect(h), await Connect(h) };
        var target = (await Create(h, clients[0], roster[0], roster)).RoomCode;
        for (var i = 0; i < 3; i++)
        {
            Assert.True((await Join(h, clients[i], target, roster[i])).Success);
            Assert.True((await Ready(h, clients[i], Status(target, roster[i], expected: 4))).Success);
            Assert.True((await Online(h, clients[i], target, 1)).Success);
        }
        Assert.Null(h.Ops.CurrentCoordinatedBatch(clients[0]));
        Assert.True((await Leave(h, departing, source, bgiPrioritySwitch: true)).Success);
        Assert.True((await Join(h, clients[3], target, roster[3])).Success);
        Assert.True((await Ready(h, clients[3], Status(target, roster[3], expected: 4))).Success);
        Assert.True((await Online(h, clients[3], target, 1)).Success);
        var started = Assert.IsType<CoordinatedBatchSnapshot>(h.Ops.CurrentCoordinatedBatch(clients[0]));
        Assert.Equal("online", started.Source);
        Assert.Equal("registering", started.Phase);
        Assert.NotEqual(old.BatchId, started.BatchId);
        Assert.Equal(roster.Order(), started.ParticipantUids.Order());
        Assert.False(h.Ops.CurrentCoordinatedBatch(staying)!.CleanupComplete);

        Assert.False((await Online(h, departing, source, 2)).Success);
        Assert.True((await Report(staying, "cleaned")).CleanupComplete);
        Assert.True((await Online(h, clients[3], target, 1)).Success);
        Assert.All(clients, ctx => Assert.Equal(started.BatchId, h.Ops.CurrentCoordinatedBatch(ctx)!.BatchId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeaveAndManualAdmissionCannotBothSucceedForTheSameMember(bool withdrawOnlineIntent)
    {
        var h = new GatewayTestHarness();
        var target = await Connect(h); var starter = await Connect(h);
        var room = (await Create(h, starter, "starter", ["starter", "target"])).RoomCode;
        Assert.True((await Join(h, starter, room, "starter")).Success);
        Assert.True((await Ready(h, starter, Status(room, "starter"))).Success);
        Assert.True((await Join(h, target, room, "target")).Success);
        Assert.True((await Ready(h, target, Status(room, "target"))).Success);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaveTask = Task.Run(async () => { await go.Task; return await Leave(h, target, room, withdrawOnlineIntent); });
        var beginTask = Task.Run(async () =>
        {
            await go.Task;
            return await Command(h, starter, "control.batch.begin", new { requestId = "race", targetUids = new[] { "target" } });
        });
        go.SetResult();
        var left = await leaveTask;
        var begin = await beginTask;
        if (left.Success)
        {
            Assert.NotNull(GatewayTestHarness.ErrorCode(begin));
            Assert.Null(h.Ops.CurrentCoordinatedBatch(starter));
        }
        else
        {
            Assert.True(left.Busy);
            Assert.Null(GatewayTestHarness.ErrorCode(begin));
            Assert.Equal(new[] { "target" }, h.Ops.CurrentCoordinatedBatch(starter)!.ParticipantUids);
        }
    }

    [Fact]
    public async Task AnotherRoomCannotOpenBatchForUidUntilOldBatchCleans_AndStopStaysRoomScoped()
    {
        var h = new GatewayTestHarness();
        var old = await Connect(h); var next = await Connect(h);
        var a = (await Create(h, old, "uid", ["uid"])).RoomCode;
        var b = (await Create(h, next, "uid", ["uid", "next-peer"])).RoomCode;
        Assert.NotEqual(a, b);
        Assert.True((await Join(h, old, a, "uid")).Success);
        Assert.True((await Ready(h, old, Status(a, "uid"))).Success);
        Assert.True((await Join(h, next, b, "uid")).Success);
        Assert.True((await Ready(h, next, Status(b, "uid"))).Success);
        var original = await h.Ops.BeginManualCoordinatedBatchAsync(old, "old", ["uid"], null);
        await h.Ops.UpdateCoordinatedBatchAsync(old, original.Generation, "token", original.BatchId,
            "group", original.Index, original.Attempt, "", "registered");
        Assert.True((await Access(h, next, a, "uid")).Busy);
        Assert.True((await Online(h, next, b, 3)).Success);
        Assert.True((await Leave(h, next, b)).Busy);

        async Task Stop(GatewayHandlerContext ctx, string roomCode) => await h.Ops.SendRemoteCommandAsync(ctx, new()
        {
            Cmd = "stop", RoomCode = roomCode, Target = ["*"], Params = new() { ["stopScope"] = "all" },
        });
        await Stop(next, b);
        Assert.False((await Access(h, next, b, "uid")).Busy);
        Assert.True((await Online(h, next, b, 3)).Success);
        Assert.False((await Access(h, next, b, "uid")).Busy);
        Assert.Equal("preparing", h.Ops.CurrentCoordinatedBatch(old)!.Phase);

        await Stop(old, a);
        Assert.Equal("aborted", h.Ops.CurrentCoordinatedBatch(old)!.Phase);
        Assert.True((await Leave(h, old, a)).Busy);
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Ops.BeginManualCoordinatedBatchAsync(next, "new", ["uid"], null));
        Assert.Equal("participant_batch_active_in_another_room", blocked.Message);
        await h.Ops.UpdateCoordinatedBatchAsync(old, original.Generation, "token", original.BatchId,
            "group", original.Index, original.Attempt, "", "cleaned");
        Assert.True((await Leave(h, old, a)).Success);
        Assert.NotEqual(original.BatchId, (await h.Ops.BeginManualCoordinatedBatchAsync(next, "new", ["uid"], null)).BatchId);
        await h.Ops.HandleDisconnectAsync(old, null);
        Assert.Equal("uid", h.RoomManager.GetUidByConnectionId("CTRL_" + b, next.ConnectionId));
    }
}
