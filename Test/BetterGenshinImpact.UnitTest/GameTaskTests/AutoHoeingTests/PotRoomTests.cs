using System.IO.Pipes;
using System.Reflection;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Microsoft.Extensions.Logging.Abstractions;
using Mistletoe.Shared;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

[Collection("TaskTakeoverIncident")]
public sealed class PotRoomTests
{
    private const string Host = "100000001", Guest = "100000002", Other = "100000003";
    private const BindingFlags Fields = BindingFlags.NonPublic | BindingFlags.Instance;

    private static InstanceIpcEnvelope Start(string uid = Host, bool standby = true, bool solo = false, bool more = false)
    {
        var id = Guid.NewGuid().ToString("N");
        var names = new Dictionary<string, string> { [Host] = "房主甲" };
        if (!solo) names.Add(Guest, "队员乙");
        if (more) names.Add(Other, "队员丙");
        return InstanceIpcEnvelope.Request("ext.pot.start", new
        {
            expectedUid = uid, idempotencyKey = $"pot/{id}/{uid}", expectedStopVersion = ExecutionScope.StopVersionNow,
            bgiEpoch = new { processId = JobRegistry.CurrentEpoch.ProcessId, startTicksUtc = JobRegistry.CurrentEpoch.StartTicksUtc },
            round = new { roundId = id, hostUid = Host, hostStandby = standby, memberNames = names }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChuanSanKeepsRosterAndSeparatesWorldOrderAndStandby(bool follow, bool mainWorlds)
    {
        var start = Start(Guest, standby: !follow && !mainWorlds, more: true);
        var round = (JObject)start.Data!["round"]!;
        var mains = new[] { Guest };
        var worlds = mainWorlds ? new[] { Guest, Host, Other } : new[] { Host, Other };
        round["hostUid"] = worlds[0];
        round["chuanSan"] = JObject.FromObject(new { MainUids = mains, Worlds = worlds, HoldersFollow = follow, StopOnAllExp = true });
        Assert.Null(PotRoomIpc.ReadRun(start.Data));
        start.Data["mainBinding"] = "本机锄地组";
        var run = Run(start);
        Assert.Equal("传奇（4人）", run.Settings()["selectedBuiltinRoute"]);
        Assert.Equal(worlds.Length, run.Settings()["multiWorldCount"]);
        Assert.Equal(3, run.Settings()["expectedPlayerCount"]);
        Assert.Equal(true, run.Settings()["enableExpCapStop"]);
        Assert.Equal(true, run.Settings()["expCapDetectAllExp"]);
        Assert.Equal(false, run.Settings()["enablePickupStop"]);
        Assert.DoesNotContain("accountName", run.Settings().Keys);
        Assert.Equal(!follow, new PotRoundRun(run.Round, Other).IsStandby);
        Assert.Equal("chuansan-" + Other, new PotRoundRun(run.Round, Other).Settings()["accountName"]);
        var permit = run.WaitForPermitAsync("manifest", 6, _ => Task.CompletedTask, CancellationToken.None);
        Assert.False(permit.IsCompleted);
        run.Signal(true, false);
        await permit;
        run.RecordWorld(worlds[0]);
        run.CompleteChuanSan(expCap: true);
        Assert.Equal("expCap", run.Report.Result);
        Assert.Equal(worlds[0], Assert.Single(run.Report.CompletedWorlds!));
        run.ConfirmRelease(true, false);
        Assert.Equal("finished", run.Report.Stage);
        run.ConfirmRelease(true, true);
        Assert.Equal("released", run.Report.Stage);
        round["chuanSan"]!["Worlds"] = new JArray(Host, Host);
        Assert.Null(PotRoomIpc.ReadRun(start.Data));
    }

    [Fact]
    public void ChuanSanExecutionSettingsRequireTheOriginalEnvironmentAndKeepDispatchFieldsLocked()
    {
        var start = Start(Guest, standby: false, more: true);
        var round = (JObject)start.Data!["round"]!;
        round["chuanSan"] = JObject.FromObject(new { MainUids = new[] { Guest }, Worlds = new[] { Host }, HoldersFollow = true, StopOnAllExp = true });
        start.Data["mainBinding"] = "本机锄地组";
        var json = System.Text.Json.JsonSerializer.Serialize(new { RoomCode = "ABC123", RoomType = "chuansan", Registration = new string('A', 64),
            Revision = "v1", Values = new Dictionary<string, string> { ["fightTimeoutSeconds"] = "55" } });
        round["executionRulesJson"] = json;
        Assert.Null(PotRoomIpc.ReadRun(start.Data));
        round["executionEnvironmentUid"] = Host;
        Assert.Null(PotRoomIpc.ReadRun(start.Data));
        round["executionEnvironmentUid"] = Guest;
        var run = Run(start);
        Assert.Equal(Guest, run.Round.ExecutionEnvironmentUid);
        Assert.Equal("传奇（4人）", run.Settings()["selectedBuiltinRoute"]);
        Assert.Equal(true, run.Settings()["enableExpCapStop"]);
        Assert.Equal(false, run.Settings()["enablePickupStop"]);
        round["executionRulesJson"] = json.Replace("fightTimeoutSeconds", "selectedBuiltinRoute");
        Assert.Null(PotRoomIpc.ReadRun(start.Data));
        round["executionRulesJson"] = json.Replace("chuansan", "pot");
        Assert.Null(PotRoomIpc.ReadRun(start.Data));
    }

    [Fact]
    public void ChuanSanLoginStateDoesNotGuessUidOrClickUnknownDialogs()
    {
        static BetterGenshinImpact.Service.OneDragon.ChuanSanAccountSwitch.Screen State(params string[] names)
            => BetterGenshinImpact.Service.OneDragon.ChuanSanAccountSwitch.Detect(names.Contains);
        Assert.Equal("Main", State("Paimon").ToString());
        Assert.Equal("Menu", State("Menu").ToString());
        Assert.Equal("Logout", State("Menu", "PrepareToLogOut").ToString());
        Assert.Equal("Login", State("SwitchAccount").ToString());
        Assert.Equal("Exit", State("Exit", "SwitchAccount").ToString());
        Assert.Equal("Enter", State("EnterGame", "LoginOther").ToString());
        Assert.Equal("Select", State("SelectAccount").ToString());
        Assert.Equal("Credentials", State("ForgotPassword", "LoginByPhone").ToString());
        Assert.Equal("Confirm", State("Confirm", "EnterGame", "LoginOther").ToString());
        Assert.Equal("NoAccount", State("Login").ToString());
        Assert.Equal("Unknown", State("EnterGame").ToString());
    }

    private static PotRoundRun Run(InstanceIpcEnvelope start) => Assert.IsType<PotRoundRun>(PotRoomIpc.ReadRun(start.Data));
    private static InstanceIpcEnvelope Exchange(InstanceIpcEnvelope start, bool permit = false, bool cancel = false)
        => InstanceIpcEnvelope.Request("ext.pot.exchange", new
        {
            roundId = start.Data!["round"]!["roundId"], idempotencyKey = start.Data["idempotencyKey"], permit, cancel,
            bgiEpoch = start.Data["bgiEpoch"]
        });

    [Fact]
    public async Task DedicatedOperationsRequireHelloAndDoNotRelaxOrdinaryStarts()
    {
        await using var connection = new InstanceConnection(new NamedPipeClientStream("pot-test"), null!, NullLogger.Instance);
        var session = ExternalInterfaceSession.GetOrCreate(connection);
        var start = Start();
        var solo = InstanceIpcEnvelope.Request("ext.pot.solo");
        foreach (var operation in new[] { start, Exchange(start, permit: true), solo })
            Assert.Equal("handshake_required", (await session.RouteAsync(null!, operation, default)).ErrorCode);
        var hello = await session.RouteAsync(null!, InstanceIpcEnvelope.Request("ext.hello"), default);
        Assert.True(hello.Data!["capabilities"]!["pot.v1"]!.Value<bool>());
        Assert.Equal(JTokenType.Null, (await session.RouteAsync(null!, solo, default)).Data!["solo"]!.Type);
        var ordinary = InstanceIpcEnvelope.Request("ext.task.start", start.Data);
        Assert.Equal("invalid_request", ExecutionRequestContract.Validate(ordinary)?.ErrorCode);
        var unknown = await session.RouteAsync(null!, Exchange(start), default);
        Assert.False(unknown.Data!["active"]!.Value<bool>());
        Assert.Null(unknown.Data["report"]);
    }

    [Fact]
    public void ZeroAcceptanceRejectionsPreserveTheOriginalRequestAndNeverEnterTheQueue()
    {
        using var queue = new BgiTaskCoordinator(() => false, (_, _) => { }, NullLogger.Instance);
        var channel = new PotRoomIpc(queue);
        void Rejected(InstanceIpcEnvelope request, string code = "invalid_request")
        {
            var reply = channel.Start(request);
            Assert.False(reply.Success);
            Assert.Equal(code, reply.ErrorCode);
            Assert.Equal("server_rejected_before_acceptance", reply.Data!["executionDisposition"]!.Value<string>());
            Assert.False(reply.Data["accepted"]!.Value<bool>());
            Assert.True(JToken.DeepEquals(request.Data, reply.Data["request"]));
            Assert.Equal(0, queue.QueueDepth);
        }
        Rejected(Start(Other));
        Rejected(Start(solo: true));
        var changed = Start();
        changed.Data!["round"]!["memberNames"]![Guest] = "房主甲";
        Rejected(changed);
        changed = Start();
        changed.Data!["round"]!["memberNames"]![Guest] = "队员乙,别人";
        Rejected(changed);
        changed = Start();
        changed.Data!["expectedStopVersion"] = ExecutionScope.StopVersionNow + 1;
        Rejected(changed, "manual_stop_fence");
        changed = Start();
        changed.Data!["bgiEpoch"]!["processId"] = -1;
        Rejected(changed, "stale_epoch");
        changed = Start();
        changed.Data!["groupName"] = "不能带组";
        Rejected(changed);
        changed = Start();
        changed.Data!.Remove("expectedStopVersion");
        Rejected(changed);
        changed = Start();
        changed.Data!["takeoverTicket"] = "revoked";
        Rejected(changed, "takeover_conflict");
    }

    [Fact]
    public async Task WithdrawalCoversLateStartAndQueuedStartWithoutAffectingTheNextJob()
    {
        using var queue = new BgiTaskCoordinator(() => false, (_, _) => { }, NullLogger.Instance);
        var channel = new PotRoomIpc(queue);
        var late = Start();
        var withdrawn = await channel.ExchangeAsync(Exchange(late, cancel: true), default);
        Assert.Equal("rejected", withdrawn.Data!["report"]!["result"]!.Value<string>());
        Assert.Equal("pot_withdrawn", channel.Start(late).ErrorCode);
        var current = Start();
        var accepted = channel.Start(current);
        Assert.Equal("accepted", accepted.Data!["status"]!.Value<string>());
        var handle = Guid.Parse(accepted.Data["taskHandle"]!.Value<string>()!);
        Assert.Equal(JobKind.Solo, queue.QueryRetainedJob(handle)!.Submission.RegistryKind);
        Assert.Null(queue.QueryRetainedJob(handle)!.Submission.GroupName);
        Assert.Null(queue.QueryRetainedJob(handle)!.Submission.ConfigName);
        Assert.Equal("pending", queue.QueryItemStatus(handle).Status);
        await channel.ExchangeAsync(Exchange(late, permit: true, cancel: true), default);
        Assert.Equal("pending", queue.QueryItemStatus(handle).Status);
        var cancelled = await channel.ExchangeAsync(Exchange(current, cancel: true), default);
        Assert.Equal("released", cancelled.Data!["report"]!["stage"]!.Value<string>());
        Assert.Equal("cancelled", cancelled.Data["report"]!["result"]!.Value<string>());
        Assert.Equal("queueCancelled", queue.QueryItemStatus(handle).Status);
        Assert.True(JToken.DeepEquals(accepted.Data, channel.Start(current).Data));
        Assert.Equal(0, queue.QueueDepth);
    }

    [Fact]
    public async Task CancelWaitingExecutorStopsOnlyThatJobAndRejectsLatePermit()
    {
        using var queue = new BgiTaskCoordinator(() => true, (_, _) => { }, NullLogger.Instance);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = 0;
        var channel = new PotRoomIpc(queue, async (run, job, ct) =>
        {
            using var root = ExecutionScope.Start(job);
            var permit = run.WaitForPermitAsync("manifest", 1, _ => Task.CompletedTask, ct);
            waiting.SetResult();
            try { await permit; }
            catch (OperationCanceledException) { run.Fail("已撤回", cancelled: true); return true; }
            Interlocked.Increment(ref actions);
            return false;
        });
        var start = Start(Guest);
        var handle = Guid.Parse(channel.Start(start).Data!["taskHandle"]!.Value<string>()!);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var wrongProcess = Exchange(start, permit: true);
        wrongProcess.Data!["bgiEpoch"]!["processId"] = -1;
        Assert.Equal("stale_epoch", (await channel.ExchangeAsync(wrongProcess, default)).ErrorCode);
        await channel.ExchangeAsync(Exchange(start, permit: true, cancel: true), default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!queue.QueryItemStatus(handle).ExecutionExitConfirmed) await Task.Delay(10, timeout.Token);
        var released = await channel.ExchangeAsync(Exchange(start, permit: true), default);
        Assert.Equal("released", released.Data!["report"]!["stage"]!.Value<string>());
        Assert.Equal("cancelled", released.Data["report"]!["result"]!.Value<string>());
        Assert.Equal(0, actions);
        Assert.True(queue.Acknowledge(Run(start).Key, handle));
    }

    [Fact]
    public async Task AdmissionAndQueuedWithdrawalPersistActualNoHarvestProof()
    {
        var dir = Directory.CreateTempSubdirectory("pot-native-queue-");
        try
        {
            using var queue = new BgiTaskCoordinator(() => false, (_, _) => { }, NullLogger.Instance);
            var store = new PotRoundReceiptStore(dir.FullName);
            var channel = new PotRoomIpc(queue, receipts: store);
            var start = Start(Guest);
            var key = Run(start).Key;
            Assert.True(channel.Start(start).Success);
            var accepted = Assert.IsType<PotRoundReceipt>(store.Read(key));
            Assert.Equal("starting", accepted.Report.Stage);
            Assert.False(accepted.Report.HarvestStarted);
            Assert.False(accepted.PartyTouched);
            await channel.ExchangeAsync(Exchange(start, cancel: true), default);
            var done = Assert.IsType<PotRoundReceipt>(store.Read(key));
            Assert.Equal("released", done.Report.Stage);
            Assert.Equal("cancelled", done.Report.Result);
            Assert.False(done.Report.HarvestStarted);
            Assert.False(done.Report.ManualStop); // 协同撤销不是本机 F11。
            Assert.True(channel.Start(start).Success); // 同键仍返回原 handle。
            Assert.Equal(0, queue.QueueDepth);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("prepared", false, 0, null, "failed")]
    [InlineData("running", true, 1, null, "partial")]
    [InlineData("finished", true, 2, "completed", "completed")]
    public async Task ExitedBgiReturnsOriginalDurableResultOnlyAfterPhysicalRelease(string stage, bool started, int completed,
        string? result, string expected)
    {
        var dir = Directory.CreateTempSubdirectory("pot-native-recover-");
        try
        {
            using var queue = new BgiTaskCoordinator(() => false, (_, _) => { }, NullLogger.Instance);
            var store = new PotRoundReceiptStore(dir.FullName);
            var start = Start(Guest);
            var run = Run(start);
            var report = run.Report with { Stage = stage, Result = result, Manifest = "manifest", HarvestStarted = started,
                ManualStop = false, CompletedRoutes = completed, PlannedRoutes = 2 };
            var saved = new PotRoundReceipt(run.Key, "old-fingerprint", new(1234, 5678), 0, run.Round, run.Uid, report, PartyTouched: true);
            var original = saved.Epoch;
            store.Save(saved);
            bool exited = false, solo = false;
            var replacement = new PotRoomIpc(queue, receipts: store, processExited: _ => exited,
                observeReleased: _ => Task.FromResult(solo));
            var exchange = Exchange(start);
            exchange.Data!["originalBgiEpoch"] = new JObject { ["processId"] = original.ProcessId, ["startTicksUtc"] = original.StartTicksUtc };
            Assert.Equal("pot_recovery_required", replacement.Start(start).ErrorCode);
            Assert.Equal("pot_original_process_pending", (await replacement.ExchangeAsync(exchange, default)).ErrorCode);
            exited = true;
            var unsettled = await replacement.ExchangeAsync(exchange, default);
            Assert.Equal("finished", unsettled.Data!["report"]!["stage"]!.Value<string>());
            Assert.Equal(expected, unsettled.Data["report"]!["result"]!.Value<string>());
            solo = true;
            var released = await replacement.ExchangeAsync(exchange, default);
            Assert.Equal(original.ProcessId, released.Data!["originalBgiEpoch"]!["processId"]!.Value<int>());
            Assert.Equal("released", released.Data["report"]!["stage"]!.Value<string>());
            Assert.Equal(expected, released.Data["report"]!["result"]!.Value<string>());
            Assert.Equal(started, released.Data["report"]!["harvestStarted"]!.Value<bool>());
            Assert.Equal(completed, released.Data["report"]!["completedRoutes"]!.Value<int>());
            Assert.Equal("released", store.Read(run.Key)!.Report.Stage);
            Assert.Equal(0, queue.QueueDepth);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void GameExitProofDoesNotConfuseUnboundRuntimeWithExitedGame()
    {
        Assert.Null(PotWorldProbe.NoGameProcess(desktop: false, liveBoundWindow: false, () => false));
        Assert.False(PotWorldProbe.NoGameProcess(desktop: true, liveBoundWindow: true, () => false));
        Assert.False(PotWorldProbe.NoGameProcess(desktop: true, liveBoundWindow: false, () => true));
        Assert.True(PotWorldProbe.NoGameProcess(desktop: true, liveBoundWindow: false, () => false));
        Assert.Null(PotWorldProbe.NoGameProcess(desktop: true, liveBoundWindow: false, () => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task PermitAndReleaseAreBoundToTheOriginalHandleAndActualExit()
    {
        using var queue = new BgiTaskCoordinator(() => true, (_, _) => { }, NullLogger.Instance);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var channel = new PotRoomIpc(queue, async (run, job, ct) =>
        {
            using var root = ExecutionScope.Start(job);
            Interlocked.Increment(ref calls);
            var wait = run.WaitForPermitAsync("digest", 2, _ => Task.CompletedTask, ct);
            ready.SetResult();
            await wait;
            run.RecordCompletedRoutes(2);
            run.Complete();
            done.SetResult();
            await leave.Task.WaitAsync(ct);
            return false;
        });
        var start = Start(Guest);
        var accepted = channel.Start(start);
        var handle = Guid.Parse(accepted.Data!["taskHandle"]!.Value<string>()!);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var prepared = await channel.ExchangeAsync(Exchange(start), default);
        Assert.Equal("prepared", prepared.Data!["report"]!["stage"]!.Value<string>());
        Assert.Equal("digest", prepared.Data["report"]!["manifest"]!.Value<string>());
        await channel.ExchangeAsync(Exchange(Start(), permit: true), default);
        Assert.False(done.Task.IsCompleted);
        Assert.True(JToken.DeepEquals(accepted.Data, channel.Start(start).Data));
        var different = InstanceIpcEnvelope.Request("ext.pot.start", start.Data);
        different.Data!["round"]!["hostStandby"] = false;
        Assert.Equal("idempotency_conflict", channel.Start(different).ErrorCode);
        await channel.ExchangeAsync(Exchange(start, permit: true), default);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = await channel.ExchangeAsync(Exchange(start), default);
        Assert.Equal("finished", pending.Data!["report"]!["stage"]!.Value<string>());
        Assert.Equal("task_busy", channel.Start(Start()).ErrorCode);
        leave.SetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!queue.QueryItemStatus(handle).ExecutionExitConfirmed) await Task.Delay(10, timeout.Token);
        var released = await channel.ExchangeAsync(Exchange(start), default);
        Assert.False(released.Data!["active"]!.Value<bool>());
        Assert.Equal("released", released.Data["report"]!["stage"]!.Value<string>());
        Assert.Equal("completed", released.Data["report"]!["result"]!.Value<string>());
        Assert.True(queue.Acknowledge(Run(start).Key, handle));
        Assert.True(JToken.DeepEquals(released.Data, (await channel.ExchangeAsync(Exchange(start, cancel: true), default)).Data));
        Assert.True(JToken.DeepEquals(accepted.Data, channel.Start(start).Data));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(Host, true, false, true)]
    [InlineData(Guest, true, false, false)]
    [InlineData(Host, false, false, false)]
    [InlineData(Host, false, true, false)]
    public void NativeRegistryAppliesOnlyThisRoundsSettings(string uid, bool standby, bool solo, bool waits)
    {
        var run = Run(Start(uid, standby, solo));
        var task = Assert.IsType<AutoHoeingTask>(SoloTaskRegistry.CreateTask(PotRoundRun.TaskName, null, run.Settings()));
        var config = new AutoHoeingConfig
        {
            FixedDebugRoutePath = "other", SelectedBuiltinRoute = "local/other", StartRouteIndex = 5,
            DebugMode = true, MultiWorldEnabled = true, RouteFilterKeywords = "冬", MultiplayerPartyName = "本机队伍",
            PartyTimeoutAction = 1, MultiplayerStartAvatarName = "本机角色", RoomWhitelist = "其他房间"
        };
        typeof(AutoHoeingTask).GetField("_config", Fields)!.SetValue(task, config);
        typeof(AutoHoeingTask).GetMethod("ApplySettingsOverride", Fields)!.Invoke(task, null);
        Assert.Equal(waits, typeof(AutoHoeingTask).GetField("_standbyOnly", Fields)!.GetValue(task));
        Assert.Equal(uid, config.PlayerUid);
        Assert.Equal(!solo, config.MultiplayerEnabled);
        Assert.Equal(!solo, config.EnablePickupStop);
        Assert.Equal(solo ? 1 : 2, config.ExpectedPlayerCount);
        Assert.Equal(uid == Host ? "host" : "member", config.MultiplayerRole);
        Assert.False(config.DebugMode || config.SoloDebugMode || config.MultiWorldEnabled);
        Assert.True(config.UseFixedDebugRoutes);
        Assert.Equal("【额外狗粮】至冬-盗罐者", config.SelectedBuiltinRoute);
        Assert.Empty(config.FixedDebugRoutePath);
        Assert.Empty(config.RouteFilterKeywords);
        Assert.Equal(0, config.StartRouteIndex);
        Assert.Equal(0, config.PartyTimeoutAction);
        Assert.Equal(solo ? "" : "队员乙", config.RoomWhitelist);
        Assert.Equal(waits ? "" : "本机队伍", config.MultiplayerPartyName);
        Assert.Equal(waits ? "" : "本机角色", config.MultiplayerStartAvatarName);
    }

    [Fact]
    public void TargetUsesExactUidAndSealedRolesNotTheHostNickname()
    {
        var run = Run(Start(Guest, more: true));
        Assert.False(run.MatchesTarget(new RoomSummary { HostName = "房主甲", HostUid = Other, ExpectedPlayerCount = 3 }));
        Assert.True(run.MatchesTarget(new RoomSummary { HostUid = Host, ExpectedPlayerCount = 3 }));
        var sealedTeam = new HostWorldState("room", Host, [Guest, Other], "ready", null, null, StandbyUids: [Host]);
        run.RequireRoles(sealedTeam);
        Assert.Throws<HoeingStartupException>(() => run.RequireRoles(sealedTeam with { HostUid = Other }));
        Assert.Throws<HoeingStartupException>(() => run.RequireRoles(sealedTeam with { StandbyUids = [Host, Guest] }));
        Assert.Throws<HoeingStartupException>(() => run.RequireRoles(sealedTeam with { ExecutorUids = [Guest] }));
        var config = new RoomConfig
        {
            UseFixedDebugRoutes = true, SelectedBuiltinRoute = PotRoundRun.RouteDirectory, EnablePickupStop = true,
            RoutePackageId = Guid.NewGuid().ToString("N"), HoeingGuardMode = false
        };
        run.RequireHostSettings(config);
        config.FixedDebugRoutePath = "local/other";
        Assert.Throws<HoeingStartupException>(() => run.RequireHostSettings(config));
    }

    [Fact]
    public async Task SingleAndMultiplayerUseTheSameVerifiedPackAndCannotRunAStatueAlone()
    {
        using var fixture = new AutoHoeingRouteUpdaterTests.Fixture();
        var prefix = "builtin/" + PotRoundRun.RouteDirectory + "/";
        const string collection = """{"info":{"name":"采集"},"positions":[{"x":1,"y":2,"type":"target","move_mode":"walk","action":"combat_script","action_params":"万叶 keydown(E),wait(0.47),keyup(E)"}]}""";
        const string statue = """{"info":{"name":"神像"},"positions":[{"x":1,"y":2,"type":"teleport","move_mode":"walk"}]}""";
        var pin = fixture.Add((prefix + "a.json", collection), (prefix + "b.json", statue)).Id;
        using var lease = fixture.Updater.AcquireLease();
        await fixture.Ensure(pin, lease: lease);
        var verified = await fixture.Updater.VerifyInstalledAsync(lease, default);
        string? manifest = null;
        foreach (var run in new[] { Run(Start()), Run(Start(Guest)), Run(Start(Host, false)), Run(Start(Host, false, true)) })
        {
            var task = new AutoHoeingTask(settings: run.Settings());
            void Set(string field, object? value) => typeof(AutoHoeingTask).GetField(field, Fields)!.SetValue(task, value);
            object? Invoke(string method, params object[] args) => typeof(AutoHoeingTask).GetMethod(method, Fields)!.Invoke(task, args);
            Set("_config", new AutoHoeingConfig());
            Set("_pot", run);
            Set("_routePackageUpdater", fixture.Updater);
            Set("_routePackageId", pin);
            Set("_confirmedRoutePackageId", verified);
            Invoke("ApplySettingsOverride");
            var routes = Assert.IsType<List<RouteInfo>>(Invoke("LoadRoutesBasedOnConfig"));
            Assert.Equal(new[] { "a.json", "b.json" }, routes.Select(r => r.FileName));
            var digest = Assert.IsType<string>(Invoke("CheckPotPackage", routes));
            manifest ??= digest;
            Assert.Equal(manifest, digest);
            Assert.NotEqual(digest, Invoke("CheckPotPackage", routes.Take(1).ToList()));
            Set("_confirmedRoutePackageId", "");
            Assert.IsType<HoeingStartupException>(Assert.Throws<TargetInvocationException>(() => Invoke("CheckPotPackage", routes)).InnerException);
            Set("_confirmedRoutePackageId", verified);
            Assert.Throws<TargetInvocationException>(() => Invoke("CheckPotPackage", routes.Skip(1).ToList()));
            Assert.Equal("noRoutes", run.Report.Result);
            Assert.Null(run.Report.Manifest);
        }
    }

    [Fact]
    public async Task OldGameDayPermitNeverStartsHarvestInTheNewDay()
    {
        var original = Run(Start(Guest));
        var run = new PotRoundRun(original.Round with { GameDay = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(4)).AddDays(-1) }, Guest);
        var pending = run.WaitForPermitAsync("plan", 2, _ => Task.CompletedTask, default);
        run.Signal(true, false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.False(run.Report.HarvestStarted);
        Assert.Equal("prepared", run.Report.Stage);
    }

    [Fact]
    public async Task CancellationWinsOverPermitAndDisconnectCannotGrantPermission()
    {
        var run = Run(Start(Guest));
        run.Signal(true, false);
        var pending = run.WaitForPermitAsync("plan", 2, _ => Task.CompletedTask, default);
        Assert.False(pending.IsCompleted);
        run.Signal(false, false);
        Assert.False(pending.IsCompleted);
        run.Signal(true, true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        run.Signal(true, false);
        run.Fail("已撤回");
        Assert.Equal("cancelled", run.Report.Result);
    }

    [Theory]
    [InlineData(false, false, 1, "partial")]
    [InlineData(false, false, 2, "completed")]
    [InlineData(false, true, 0, "empty")]
    [InlineData(true, false, 0, "completed")]
    public async Task FinishedNeedsIndependentReleaseProof(bool standby, bool empty, int completed, string result)
    {
        var run = Run(Start(Host, standby));
        var permit = run.WaitForPermitAsync("plan", 2, _ => Task.CompletedTask, default);
        run.Signal(true, false);
        await permit;
        Assert.Equal("running", run.Report.Stage);
        run.RecordCompletedRoutes(completed);
        run.Complete(empty);
        run.ConfirmRelease(false, true);
        run.ConfirmRelease(true, false);
        Assert.Equal("finished", run.Report.Stage);
        run.ConfirmRelease(true, true);
        Assert.Equal("released", run.Report.Stage);
        Assert.Equal(result, run.Report.Result);
        Assert.Equal("plan", run.Report.Manifest);
    }

    [Fact]
    public void SinglePlayerProofRequiresTwoFreshRealHudObservations()
    {
        var solo = new PotWorldProbe.Hud(false, false, 1, 1);
        Assert.False(PotWorldProbe.Matches(null, solo, true, 1));
        Assert.False(PotWorldProbe.Matches(solo, solo, true, 1));
        Assert.False(PotWorldProbe.Matches(solo, solo with { FrameId = 2, Multiplayer = true }, true, 1));
        Assert.True(PotWorldProbe.Matches(solo, solo with { FrameId = 2 }, true, 1));
        var visitor = new PotWorldProbe.Hud(true, false, 2, 1);
        Assert.False(PotWorldProbe.Matches(visitor, visitor with { FrameId = 2 }, true, 2));
        Assert.True(PotWorldProbe.Matches(visitor, visitor with { FrameId = 2 }, false, 2));
    }
}
