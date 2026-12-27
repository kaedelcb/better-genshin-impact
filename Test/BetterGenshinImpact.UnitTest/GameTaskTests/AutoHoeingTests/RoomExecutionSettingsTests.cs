using System.Reflection;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.Service;
using Xunit.Abstractions;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.ExternalInterface;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Pipes;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

[Collection("GlobalConfigService")]
public sealed class RoomExecutionSettingsTests(ITestOutputHelper output)
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(3000, true, false)]
    [InlineData(3000, false, false)]
    [InlineData(3000, true, true)]
    public async Task LoadingReportRespectsDelayAndRechecksCurrentRoom(int milliseconds, bool connected, bool cancel)
    {
        using var source = new CancellationTokenSource();
        var calls = new List<int>();
        bool current = true;
        Task<bool> Run() => GameTask.AutoTrackPath.TpTaskFastDrag.ReportAfterLoadingAsync(milliseconds, () => current,
            (ms, token) => { calls.Add(ms); current = connected; if (cancel) source.Cancel(); return Task.CompletedTask; },
            token => { calls.Add(-1); return Task.CompletedTask; }, source.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else Assert.Equal(connected, await Run());
        Assert.Equal(milliseconds == 0 ? new[] { -1 } : connected && !cancel ? new[] { milliseconds, -1 } : new[] { milliseconds }, calls);
    }

    [Fact]
    public void OriginalTaskEditsChangeSyncRouteAndRecoveryDecisions()
    {
        var configField = typeof(ConfigService).GetField("<Config>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = configField.GetValue(null);
        try
        {
            configField.SetValue(null, new AllConfig());
            var snapshot = Service.Execution.TaskConfigurationContract.Parse(System.Text.Encoding.UTF8.GetBytes("""
                {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled",
                 "soloTaskSettingsObject":{"multiplayerEnabled":true,"multiplayerRole":"host","fastSyncPointEnabled":false,"lagSegmentThreshold":3}}]}
                """), false);
            AutoHoeingConfig ReadTask()
            {
                var group = Core.Script.Group.ScriptGroup.FromJson(snapshot.Document.ToString());
                var task = new AutoHoeingTask(settings: group.Projects.Single().SoloTaskSettingsObject);
                var config = new AutoHoeingConfig();
                typeof(AutoHoeingTask).GetField("_config", PrivateInstance)!.SetValue(task, config);
                typeof(AutoHoeingTask).GetMethod("ApplySettingsOverride", PrivateInstance)!.Invoke(task, null);
                return config;
            }
            var before = ReadTask();
            var edits = new Newtonsoft.Json.Linq.JObject
            {
                ["快速抢报"] = "开启", ["抢报距离（米）"] = "15", ["传送抢报延迟（毫秒）"] = "3000",
                ["万叶聚物"] = "开启", ["聚物后停留（秒）"] = "3", ["聚物总超时（秒）"] = "25", ["技能等待（秒）"] = "6",
                ["共享战斗结束"] = "开启", ["结束比例"] = "0.75", ["线路边界同步"] = "开启", ["落后追赶段数"] = "1",
                ["经验停止"] = "开启", ["锄地守护"] = "开启", ["未执行线路阈值"] = "2",
                ["线路过滤关键词"] = "雪山，沙漠", ["线路重试关键词"] = "遗迹,海岛", ["回点异常坐标阈值"] = "20",
                ["零坐标重试窗口（毫秒）"] = "500", ["食物1槽位"] = "4", ["食物1周期"] = "30", ["食物2线路关键词"] = "海岛"
            };
            Assert.True(RoomExecutionSettings.Patch(snapshot, "hoeing", snapshot.Tasks.Single().TaskId, edits, ""));
            var after = ReadTask();
            bool Fast(AutoHoeingConfig c, double distance) => FastSyncDecisions.ShouldFastReportInPathing(distance,
                c.FastSyncPathingDistance, "S", c.MultiplayerEnabled, true, false, c.FastSyncPointEnabled);
            Assert.False(Fast(before, 15));
            Assert.True(Fast(after, 15));
            Assert.False(Fast(after, 15.1));
            Assert.Equal(3000, after.FastSyncTeleportLoadingDelayMs);
            Assert.False(KazuhaCollectSyncDecisions.IsEnabled(before, true));
            Assert.True(KazuhaCollectSyncDecisions.IsEnabled(after, true));
            Assert.Equal(3000, KazuhaCollectSyncDecisions.ComputePostSecondApproachWaitMs(after));
            Assert.Equal(6000, KazuhaCollectExecutor.ComputeOcrWaitMs(9, after.KazuhaWaitSkillCdSeconds));
            Assert.False(SharedFightEndQuorumDecisions.IsEnabled(true, true, before.SharedFightEndQuorumEnabled));
            Assert.True(SharedFightEndQuorumDecisions.IsEnabled(true, true, after.SharedFightEndQuorumEnabled));
            Assert.False(SharedFightEndQuorumDecisions.IsQuorumReached(2, 4, after.SharedFightEndQuorumRatio));
            Assert.True(SharedFightEndQuorumDecisions.IsQuorumReached(3, 4, after.SharedFightEndQuorumRatio));
            Assert.True(RouteAnchorActivationDecisions.ShouldActivate(after.EnableRouteAnchor, after.MultiplayerEnabled, true, true));
            Assert.False(RouteAnchorActivationDecisions.ShouldActivate(after.EnableRouteAnchor, after.MultiplayerEnabled, true, false));
            Assert.False(LaggingCatchUpDecisions.ShouldCatchUp(true, true, 0, 1000, before.LagSegmentThreshold));
            Assert.True(LaggingCatchUpDecisions.ShouldCatchUp(true, true, 0, 1000, after.LagSegmentThreshold));
            Assert.False(ExpCapDecisions.IsEnabled(before.EnableExpCapStop, true));
            Assert.True(ExpCapDecisions.IsEnabled(after.EnableExpCapStop, true));
            bool Restart(AutoHoeingConfig c, bool cancelled) => HoeingGuardDecisions.ShouldRestart(c.HoeingGuardMode,
                c.MultiplayerEnabled, null, 2, c.GuardUnexecutedRouteThreshold, cancelled, false, false);
            Assert.False(Restart(before, false));
            Assert.True(Restart(after, false));
            Assert.False(Restart(after, true));
            Assert.True(RouteKeywordFilterDecisions.ShouldSkip("雪山北", RouteKeywordFilterDecisions.ParseKeywords(after.RouteFilterKeywords)));
            Assert.True(RouteRetryModeDecisions.IsRetryRoute("海岛东", RouteRetryModeDecisions.ParseKeywords(after.RouteRetryModeKeywords)));
            Assert.False(KazuhaCollectPositionGuardDecisions.IsRecognizedPositionTrustworthy(30, 0, 0, 0, after.KazuhaReturnAbnormalCoordThreshold));
            Assert.False(KazuhaReturnPreDistanceDecisions.ShouldRetryWithinDeadline(100, 600, after.KazuhaReturnPreDistanceZeroRetryTimeoutMs));
            var now = DateTime.UtcNow;
            var rows = new MedicineEatDecisions.FoodRow[]
            {
                new(after.MedicineFoodSlot1, after.MedicineFoodPeriod1, after.MedicineFoodRouteKeywords1),
                new(after.MedicineFoodSlot2, after.MedicineFoodPeriod2, after.MedicineFoodRouteKeywords2)
            };
            Assert.Empty(MedicineEatDecisions.BuildPlan(rows, _ => now.AddSeconds(-29), now, true, true, "山谷").FoodSlots);
            Assert.Equal(new[] { 2, 4 }, MedicineEatDecisions.BuildPlan(rows, _ => now.AddSeconds(-30), now, true, true, "海岛").FoodSlots);
        }
        finally { configField.SetValue(null, original); }
    }

    [Theory]
    [InlineData(RecoverTiming.Never, 0, true)]
    [InlineData(RecoverTiming.OnlyTeleport, 8, true)]
    [InlineData(RecoverTiming.AnyWaypoint, 15, false)]
    public void HostOriginalSettingsSurviveMemberFallbackWithoutChangingGlobal(RecoverTiming timing, int seconds, bool groupEnabled)
    {
        var global = new AllConfig();
        global.PathingConditionConfig.RecoverTiming = RecoverTiming.AnyWaypoint;
        global.AutoFightConfig.PickDropsAfterFightSeconds = 15;
        global.AutoFightConfig.PickDropsAfterFightEnabled = false;
        global.AutoFightConfig.SwimmingEnabled = false;
        var host = new PathingPartyConfig { Enabled = groupEnabled, AutoFightEnabled = groupEnabled, RecoverTiming = timing,
            QuicklySkip = true, CombatScriptEndDelayMs = 400 };
        host.AutoFightConfig.PickDropsAfterFightEnabled = true;
        host.AutoFightConfig.PickDropsAfterFightSeconds = seconds;
        host.AutoFightConfig.SwimmingEnabled = true;
        var room = new RoomConfig();
        AutoHoeingTask.FillHostExecutionValues(room, host, global);
        Assert.Equal((int)timing, room.RoomRecoverTiming);
        Assert.Equal(timing == RecoverTiming.OnlyTeleport, room.OnlyInTeleportRecover);
        Assert.Equal(seconds, room.PickDropsAfterFightSeconds);
        Assert.Equal(groupEnabled, room.PickDropsAfterFightEnabled);
        Assert.Equal(groupEnabled, room.SwimmingEnabled);
        var member = new PathingPartyConfig { Enabled = false, AutoFightEnabled = false, RecoverTiming = RecoverTiming.AnyWaypoint };
        RoomExecutionSettings.ApplyHostPartyValues(member, room);
        var resolved = new PathingPartyConfig { Enabled = false, AutoFightEnabled = false, MainAvatarIndex = "2" };
        RoomExecutionSettings.RestorePartyValues(member, resolved);
        Assert.Equal("2", resolved.MainAvatarIndex);
        Assert.Equal(timing, resolved.RecoverTiming);
        Assert.Equal(timing != RecoverTiming.Never, PathExecutor.CanRecoverAtWaypoint(resolved.RecoverTiming, "teleport"));
        Assert.True(resolved.QuicklySkip);
        Assert.Equal(400, resolved.CombatScriptEndDelayMs);
        var configField = typeof(ConfigService).GetField("<Config>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = configField.GetValue(null);
        var previousSwimming = GameTask.AutoFight.AutoFightParam.SwimmingEnabled;
        try
        {
            configField.SetValue(null, global);
            var battle = new GameTask.AutoFight.AutoFightParam("fixture", global.AutoFightConfig);
            RoomExecutionSettings.ApplyFightRules(resolved, battle);
            Assert.Equal(seconds, battle.PickDropsAfterFightSeconds);
            Assert.Equal(groupEnabled, battle.PickDropsAfterFightEnabled);
            Assert.Equal(groupEnabled, GameTask.AutoFight.AutoFightParam.SwimmingEnabled);
            Assert.Equal(15, global.AutoFightConfig.PickDropsAfterFightSeconds);
            Assert.False(global.AutoFightConfig.PickDropsAfterFightEnabled || global.AutoFightConfig.SwimmingEnabled);
        }
        finally
        {
            GameTask.AutoFight.AutoFightParam.SwimmingEnabled = previousSwimming;
            configField.SetValue(null, original);
        }
        room.RoomRecoverTiming = null;
        room.OnlyInTeleportRecover = true;
        RoomExecutionSettings.ApplyHostPartyValues(member, room);
        Assert.Equal(RecoverTiming.OnlyTeleport, member.RecoverTiming);
        room.OnlyInTeleportRecover = false;
        RoomExecutionSettings.ApplyHostPartyValues(member, room);
        Assert.Equal(RecoverTiming.AnyWaypoint, member.RecoverTiming);
    }

    [Theory]
    [InlineData("任何路径点", true, true)]
    [InlineData("仅传送点", false, true)]
    [InlineData("不回复", false, false)]
    public void RoomRecoveryChangesTheActualWaypointGate(string value, bool path, bool teleport)
    {
        var rules = RoomExecutionSettings.ReadRules("""{"RoomCode":"ABC123","RoomType":"hoeing","Registration":"reg","Revision":"r","Values":{}}""", "hoeing")!;
        var party = new PathingPartyConfig();
        RoomExecutionSettings.ApplyRules(rules with { Values = new() { ["recoverTiming"] = value } }, new AutoHoeingConfig(), party);
        Assert.Equal(path, PathExecutor.CanRecoverAtWaypoint(party.RecoverTiming, "path"));
        Assert.Equal(teleport, PathExecutor.CanRecoverAtWaypoint(party.RecoverTiming, "teleport"));
    }

    [Fact]
    public void PersonalStrategyAndPickupChooseRuntimeInputsWithoutChangingGlobalOrGroup()
    {
        var root = Directory.CreateTempSubdirectory("room-strategy-");
        var startup = Global.StartUpPath;
        try
        {
            Global.StartUpPath = root.FullName;
            Assert.StartsWith(root.FullName, Global.UserRoot);
            var dir = Directory.CreateDirectory(Path.Combine(Global.UserRoot, "AutoFight"));
            var personalPath = Path.Combine(dir.FullName, "个人.json");
            var fixedPath = Path.Combine(dir.FullName, "联机战斗策略.txt");
            File.WriteAllText(personalPath, "fixture");
            var original = RoomExecutionSettings.ReadPersonal(Global.UserRoot, new string('A', 64), "100", "hoeing", "G", "task");
            var settings = RoomExecutionSettings.SavePersonal(Global.UserRoot, original, new() { ["战斗策略"] = "个人", ["固定联机策略"] = "关闭",
                ["滚动周期（毫秒）"] = "1200", ["查找 F 间隔（毫秒）"] = "140", ["拾取延迟（毫秒）"] = "85", ["滚动延迟（毫秒）"] = "55" }, "op", () => true);
            var party = new PathingPartyConfig { Enabled = false };
            var config = new AutoHoeingConfig();
            RoomExecutionSettings.ApplyPersonal(settings, config, party);
            var fallback = Path.Combine(dir.FullName, "原组.txt");
            string Resolve(bool enabled) => GameTask.AutoPathing.Handler.AutoFightHandler.ResolveRoomFightStrategy(party, "原组", fixedPath, enabled).Path;
            Assert.Equal(personalPath, Resolve(true));
            File.WriteAllText(fixedPath, "fixture");
            Assert.Equal(personalPath, Resolve(config.MultiplayerUseFixedFightStrategy));
            Assert.Equal(fixedPath, Resolve(true));
            Assert.False(party.Enabled);
            Assert.Equal((70, 540, 660), TemplatePickupService.PickupTiming(config.FindFInterval, config.ScrollCycle));
            Assert.Equal(85, config.PickupDelay);
            Assert.Equal(55, config.RollingDelay);
            Assert.Equal((8, 450, 550), TemplatePickupService.PickupTiming(1, 1000));
            var resolved = new PathingPartyConfig { Enabled = false, AutoFightEnabled = false, GuardianAvatarIndex = "2" };
            RoomExecutionSettings.RestorePartyValues(party, resolved);
            Assert.Equal("个人", resolved.RoomStrategyName);
            Assert.Equal("2", resolved.GuardianAvatarIndex);
            Assert.False(resolved.AutoFightEnabled);
            Assert.Equal(fixedPath, GameTask.AutoPathing.Handler.AutoFightHandler.ResolveRoomFightStrategy(null, "原组", fixedPath, true).Path);
            File.WriteAllText(fallback, "fixture");
            Assert.Equal(fallback, GameTask.AutoPathing.Handler.AutoFightHandler.ResolveRoomFightStrategy(null, "原组", fixedPath, false).Path);
        }
        finally { Global.StartUpPath = startup; root.Delete(true); }
    }

    [Fact]
    public async Task HostValuesReachTheTaskAndDetermineAutomaticSyncPoints()
    {
        var configField = typeof(ConfigService).GetField("<Config>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = configField.GetValue(null);
        var timeout = PathingConditionConfig.MultiplayerFightTimeoutOverride;
        var fixedStrategy = PathingConditionConfig.MultiplayerUseFixedFightStrategyOverride;
        try
        {
            var global = new AllConfig();
            configField.SetValue(null, global);
            global.AutoHoeingConfig.SyncPointMinDistance = 30;
            global.AutoHoeingConfig.KazuhaSecondApproachMaxSteps = 6;
            var party = new PathingPartyConfig { RecoverTiming = RecoverTiming.Never };
            var task = new AutoHoeingTask(party);
            var effective = new AutoHoeingConfig { MultiplayerEnabled = true };
            typeof(AutoHoeingTask).GetField("_config", PrivateInstance)!.SetValue(task, effective);
            typeof(AutoHoeingTask).GetMethod("ApplyWorldHostConfig", PrivateInstance)!.Invoke(task, [new RoomConfig
            {
                UseLocalRouteFallback = true, SyncPointMinDistance = 10, KazuhaSecondApproachMaxSteps = 2,
                OnlyInTeleportRecover = true, PickDropsAfterFightSeconds = global.AutoFightConfig.PickDropsAfterFightSeconds,
                FightTimeoutSeconds = 37, EnableExpCapStop = true, ExpCapDetectAllExp = true, EnablePickupStop = true,
                AutoUpdateRoutes = false, PartyTimeoutAction = 1, PartyTimeoutSeconds = 45, RoomWhitelist = "甲，乙",
                MultiWorldEnabled = true, MultiWorldCount = 2, FastSyncPointEnabled = true, FastSyncPathingDistance = 15,
                FastSyncTeleportLoadingDelayMs = 100, EnableMutualWaitCollectiveSkip = true, MutualWaitMinWaitersRatio = .75,
                MutualWaitStableSeconds = 10, MaxConsecutiveCollectiveSkips = 2, EnableRouteAnchor = true, LagSegmentThreshold = 1,
                SharedFightEndQuorumEnabled = true, SharedFightEndQuorumRatio = .8, HoeingGuardMode = true, GuardUnexecutedRouteThreshold = 2,
                QuicklySkip = true, CombatScriptEndDelayMs = 400, RoomRecoverTiming = (int)RecoverTiming.OnlyTeleport
            }]);
            Assert.Equal(37, effective.FightTimeoutSeconds);
            Assert.Equal(37, PathingConditionConfig.MultiplayerFightTimeoutOverride);
            Assert.True(effective.EnableExpCapStop && effective.ExpCapDetectAllExp && effective.EnablePickupStop);
            Assert.Equal(1, effective.PartyTimeoutAction);
            Assert.Equal(45, effective.PartyTimeoutSeconds);
            Assert.Equal("甲，乙", effective.RoomWhitelist);
            Assert.True(effective.MultiWorldEnabled);
            Assert.Equal(2, effective.MultiWorldCount);
            Assert.True(effective.FastSyncPointEnabled);
            Assert.Equal(15, effective.FastSyncPathingDistance);
            Assert.Equal(100, effective.FastSyncTeleportLoadingDelayMs);
            Assert.True(effective.EnableMutualWaitCollectiveSkip);
            Assert.Equal(.75, effective.MutualWaitMinWaitersRatio);
            Assert.Equal(10, effective.MutualWaitStableSeconds);
            Assert.Equal(2, effective.MaxConsecutiveCollectiveSkips);
            Assert.True(effective.EnableRouteAnchor);
            Assert.Equal(1, effective.LagSegmentThreshold);
            Assert.True(effective.SharedFightEndQuorumEnabled);
            Assert.Equal(.8, effective.SharedFightEndQuorumRatio);
            Assert.True(effective.HoeingGuardMode);
            Assert.Equal(2, effective.GuardUnexecutedRouteThreshold);
            Assert.True(party.QuicklySkip);
            Assert.Equal(400, party.CombatScriptEndDelayMs);
            Assert.Equal(RecoverTiming.OnlyTeleport, party.RecoverTiming);
            Assert.False((bool)typeof(AutoHoeingTask).GetProperty("CanAutoUpdateRoutes", PrivateInstance)!.GetValue(task)!);
            Assert.Equal(10, effective.SyncPointMinDistance);
            Assert.Equal(2, effective.KazuhaSecondApproachMaxSteps);
            Assert.Equal(30, global.AutoHoeingConfig.SyncPointMinDistance);
            Assert.Equal(6, global.AutoHoeingConfig.KazuhaSecondApproachMaxSteps);
            await using var client = new CoordinatorClient();
            await using var coordinator = new MultiplayerCoordinator(client, new SyncPointResolver(), effective);
            var executor = new PathExecutor(CancellationToken.None) { MultiplayerCoordinator = coordinator };
            var route = new PathingTask { FileName = "test" };
            var points = new List<List<WaypointForTrack>> { new() { Point(0), Point(20), Point(40, "fight") } };
            typeof(PathExecutor).GetMethod("BuildSyncPointMapAuto", PrivateInstance)!.Invoke(executor, [route, points]);
            var map = (Dictionary<int, string?>)typeof(PathExecutor).GetField("_syncPointMap", PrivateInstance)!.GetValue(executor)!;
            output.WriteLine($"自动集合点索引 {map.Keys.Single()}，回血时机 {party.RecoverTiming}，旧开关 {party.OnlyInTeleportRecover}");
            Assert.Equal(1, map.Keys.Single());
            Assert.Equal(2, executor.GetKazuhaApproachSteps());
            effective.KazuhaReturnAbnormalCoordThreshold = 20;
            effective.KazuhaReturnPreDistanceZeroRetryTimeoutMs = 500;
            global.AutoHoeingConfig.KazuhaReturnAbnormalCoordThreshold = 50;
            global.AutoHoeingConfig.KazuhaReturnPreDistanceZeroRetryTimeoutMs = 2000;
            AutoHoeingConfig ReturnConfig() => (AutoHoeingConfig)typeof(PathExecutor).GetProperty("EffectiveHoeingConfig", PrivateInstance)!.GetValue(executor)!;
            Assert.False(KazuhaCollectPositionGuardDecisions.IsRecognizedPositionTrustworthy(30, 0, 0, 0, ReturnConfig().KazuhaReturnAbnormalCoordThreshold));
            Assert.False(KazuhaReturnPreDistanceDecisions.ShouldRetryWithinDeadline(0, 500, ReturnConfig().KazuhaReturnPreDistanceZeroRetryTimeoutMs));
            executor.MultiplayerCoordinator = null;
            Assert.Equal(6, executor.GetKazuhaApproachSteps());
            Assert.True(KazuhaCollectPositionGuardDecisions.IsRecognizedPositionTrustworthy(30, 0, 0, 0, ReturnConfig().KazuhaReturnAbnormalCoordThreshold));
            Assert.True(KazuhaReturnPreDistanceDecisions.ShouldRetryWithinDeadline(0, 500, ReturnConfig().KazuhaReturnPreDistanceZeroRetryTimeoutMs));
        }
        finally
        {
            PathingConditionConfig.MultiplayerFightTimeoutOverride = timeout;
            PathingConditionConfig.MultiplayerUseFixedFightStrategyOverride = fixedStrategy;
            configField.SetValue(null, original);
        }
    }

    [Fact]
    public void WorldRotationRejectsDifferentRulesOrRecoverTimingAndAcceptsTheOriginalBatch()
    {
        var party = new PathingPartyConfig { RecoverTiming = RecoverTiming.Never };
        var task = new AutoHoeingTask(party);
        var rules = RoomExecutionSettings.ReadRules("""{"RoomCode":"ABCDEF","RoomType":"hoeing","Registration":"id","Revision":"rev-1","Values":{"recoverTiming":"不回复"}}""", "hoeing")!;
        typeof(AutoHoeingTask).GetField("_roomRules", PrivateInstance)!.SetValue(task, rules);
        using var scope = new Service.Execution.CoordinatedHoeingScope(true, "batch-1", ["1", "2"]);
        var host = new RoomConfig { RoomSettingsRevision = "rev-1", RoomRecoverTiming = (int)RecoverTiming.Never,
            HoeingBatchId = "batch-1", ExpectedParticipantUids = ["1", "2"] };
        task.RequireMatchingRoomBatch(host);
        host.RoomSettingsRevision = "rev-2";
        Assert.Throws<HoeingStartupException>(() => task.RequireMatchingRoomBatch(host));
        host.RoomSettingsRevision = "rev-1";
        host.RoomRecoverTiming = (int)RecoverTiming.AnyWaypoint;
        Assert.Throws<HoeingStartupException>(() => task.RequireMatchingRoomBatch(host));
        host.RoomRecoverTiming = (int)RecoverTiming.Never;
        host.ExpectedParticipantUids = ["1", "3"];
        Assert.Throws<HoeingStartupException>(() => task.RequireMatchingRoomBatch(host));
    }

    [Fact]
    public async Task AssistantAndBgiExchangeSettingsOverTheActualPipeProtocol()
    {
        var root = Directory.CreateTempSubdirectory("settings-pipe-");
        var path = Global.StartUpPath;
        var field = typeof(ConfigService).GetField("<Config>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = field.GetValue(null);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = lifetime.Token;
        try
        {
            Global.StartUpPath = root.FullName;
            Assert.StartsWith(root.FullName, Global.UserRoot);
            field.SetValue(null, new AllConfig());
            using var client = new MultiplayerHoeingAssistant.Services.BgiExternalClient(root.FullName);
            // 未打包目录共用默认管道名；测试必须独占新管道，不碰运行中的 BGI。
            var name = "room-settings-" + Guid.NewGuid().ToString("N");
            client.GetType().GetField("_pipeName", PrivateInstance)!.SetValue(client, name);
            await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var server = Task.Run(async () =>
            {
                await pipe.WaitForConnectionAsync(ct);
                await using var connection = new InstanceConnection(pipe, null!, NullLogger.Instance);
                var session = ExternalInterfaceSession.GetOrCreate(connection);
                for (var i = 0; i < 65; i++)
                {
                    var frame = await InstanceIpcProtocol.ReadFrameAsync(pipe, ct);
                    var response = await session.RouteAsync(null!, InstanceIpcProtocol.ReadJson(frame!.Value), ct);
                    await connection.WriteJsonAsync(response, ct);
                }
            });
            await client.StartAsync(ct);
            while (client.State != MultiplayerHoeingAssistant.Services.BgiExternalLinkState.Ready) await Task.Delay(10, ct);
            Assert.True(client.HasCapability("roomSettings.write.v1"));
            Assert.True((await client.SendCommandAsync("ext.roomAction.peek", cancellationToken: ct)).Success);
            const string uid = "100000001";
            var registration = new string('A', 64);
            var target = new { roomType = "pot", uid, registration };
            var initial = await client.SendCommandAsync("ext.roomSettings.read", target, cancellationToken: ct);
            Assert.True(initial.Success, initial.ErrorMessage);
            var saved = await client.SendCommandAsync("ext.roomSettings.write", new
            {
                scope = "personal", roomType = "pot", uid, registration, expectedConfigRevision = "initial",
                changes = new Dictionary<string, string> { ["拾取延迟（毫秒）"] = "90" },
                idempotencyKey = Guid.NewGuid().ToString("N"), bgiEpoch = new { processId = client.ServerEpoch!.ProcessId, startTicksUtc = client.ServerEpoch.StartTicksUtc }, expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(1)
            }, cancellationToken: ct);
            Assert.True(saved.Success, saved.ErrorMessage);
            var read = await client.SendCommandAsync("ext.roomSettings.read", target, cancellationToken: ct);
            Assert.True(read.Success, read.ErrorMessage);
            var data = Newtonsoft.Json.Linq.JObject.Parse(read.Data!);
            Assert.Equal("90", data["personal"]!["values"]!["拾取延迟（毫秒）"]!.ToString());
            var fromAssistant = new List<double>();
            var fromBgi = new List<double>();
            var profile = RoomExecutionSettings.ReadPersonal(Global.UserRoot, registration, uid, "pot", null);
            for (var i = 0; i < 30; i++)
            {
                var expected = (100 + i).ToString();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var result = await client.SendCommandAsync("ext.roomSettings.write", new
                {
                    scope = "personal", roomType = "pot", uid, registration, expectedConfigRevision = profile.Revision,
                    changes = new Dictionary<string, string> { ["拾取延迟（毫秒）"] = expected },
                    idempotencyKey = Guid.NewGuid().ToString("N"), expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(1)
                }, cancellationToken: ct);
                Assert.True(result.Success, result.ErrorMessage);
                profile = RoomExecutionSettings.ReadPersonal(Global.UserRoot, registration, uid, "pot", null);
                Assert.Equal(expected, profile.Values["pickupDelay"]);
                Assert.Equal(profile.Revision, Newtonsoft.Json.Linq.JObject.Parse(result.Data!)["revision"]!.ToString());
                fromAssistant.Add(clock.Elapsed.TotalMilliseconds);
                clock.Restart();
                expected = (200 + i).ToString();
                profile = RoomExecutionSettings.SavePersonal(Global.UserRoot, profile, new() { ["拾取延迟（毫秒）"] = expected }, Guid.NewGuid().ToString("N"), () => true);
                var observed = await client.SendCommandAsync("ext.roomSettings.read", target, cancellationToken: ct);
                Assert.True(observed.Success, observed.ErrorMessage);
                var personal = Newtonsoft.Json.Linq.JObject.Parse(observed.Data!)["personal"]!;
                Assert.Equal(expected, personal["values"]!["拾取延迟（毫秒）"]!.ToString());
                Assert.Equal(profile.Revision, personal["revision"]!.ToString());
                fromBgi.Add(clock.Elapsed.TotalMilliseconds);
            }
            foreach (var (direction, samples) in new[] { ("助手到BGI", fromAssistant), ("BGI到助手", fromBgi) })
            {
                samples.Sort();
                output.WriteLine($"{direction} · 本机管道 · {samples.Count} 次 · 失败 0 · 未知 0 · P95 {samples[28]:F2} ms · 最大 {samples[^1]:F2} ms");
                Assert.InRange(samples[28], 0, 2000);
            }
            await server;
        }
        finally
        {
            lifetime.Cancel();
            field.SetValue(null, original);
            Global.StartUpPath = path;
            root.Delete(true);
        }
    }

    [Fact]
    public async Task ReadOnlyAndLegacyModesDoNotDeleteSavedValuesOrReplayOldWrites()
    {
        const string key = "BGI_ROOM_SETTINGS_MODE";
        var old = Environment.GetEnvironmentVariable(key);
        using var lifetime = new CancellationTokenSource();
        try
        {
            await using var connection = new InstanceConnection(new NamedPipeClientStream("settings-rollback"), null!, NullLogger.Instance);
            var session = ExternalInterfaceSession.GetOrCreate(connection);
            Task<InstanceIpcEnvelope> Send(InstanceIpcEnvelope request) => session.RouteAsync(null!, request, lifetime.Token);
            var enabled = InstanceIpcEnvelope.Request("ext.roomSettings.write", new { scope = "personal" });
            var settings = InstanceIpcEnvelope.Request("ext.roomSettings.read", new { roomType = "pot" });
            var raw = """{"RoomCode":"ABC123","Registration":"reg","Revision":"1","RoomType":"hoeing","Values":{"fightTimeoutSeconds":"30"}}""";
            Environment.SetEnvironmentVariable(key, "readonly");
            var hello = (await Send(InstanceIpcEnvelope.Request("ext.hello"))).Data!["capabilities"]!;
            Assert.True(hello["roomSettings.read.v1"]!.ToObject<bool>());
            Assert.True(hello["roomSettings.receipt.v1"]!.ToObject<bool>());
            Assert.False(hello["roomSettings.write.v1"]!.ToObject<bool>());
            Assert.Equal("room_settings_rejected", (await Send(enabled)).ErrorCode);
            Assert.NotNull(RoomExecutionSettings.ReadRules(raw, "hoeing"));
            Environment.SetEnvironmentVariable(key, "legacy");
            var legacy = (await Send(InstanceIpcEnvelope.Request("ext.hello"))).Data!["capabilities"]!;
            Assert.False(legacy["roomSettings.read.v1"]!.ToObject<bool>() || legacy["roomSettings.receipt.v1"]!.ToObject<bool>()
                || legacy["roomSettings.write.v1"]!.ToObject<bool>() || legacy["room.execution.v1"]!.ToObject<bool>());
            Assert.True(legacy["config.list"]!.ToObject<bool>() && legacy["config.remoteEdit"]!.ToObject<bool>());
            Assert.Equal("unsupported_operation", (await Send(settings)).ErrorCode);
            Assert.Equal("room_settings_rejected", (await Send(enabled)).ErrorCode);
            Assert.Throws<InvalidDataException>(() => RoomExecutionSettings.ReadRules(raw, "hoeing"));
            Assert.Null(RoomExecutionSettings.ReadRules(raw.Replace("\"fightTimeoutSeconds\":\"30\"", ""), "hoeing"));
            Environment.SetEnvironmentVariable(key, null);
            Assert.NotNull(RoomExecutionSettings.ReadRules(raw, "hoeing"));
            Assert.Equal("room_settings_peer_required", (await Send(enabled)).ErrorCode);
        }
        finally { Environment.SetEnvironmentVariable(key, old); lifetime.Cancel(); }
    }

    [Fact]
    public async Task SettingsIpcChecksPeerAndEpochAndReadsBackOnlyTheSelectedRoom()
    {
        var root = Directory.CreateTempSubdirectory("room-ipc-");
        var path = Global.StartUpPath;
        var field = typeof(ConfigService).GetField("<Config>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = field.GetValue(null);
        using var lifetime = new CancellationTokenSource();
        try
        {
            Global.StartUpPath = root.FullName;
            Assert.StartsWith(root.FullName, Global.UserRoot);
            field.SetValue(null, new AllConfig());
            await using var connection = new InstanceConnection(new NamedPipeClientStream("settings-test"), null!, NullLogger.Instance);
            var session = ExternalInterfaceSession.GetOrCreate(connection);
            Task<InstanceIpcEnvelope> Send(InstanceIpcEnvelope request) => session.RouteAsync(null!, request, lifetime.Token);
            const string uid = "100000001";
            var registration = new string('A', 64);
            var read = InstanceIpcEnvelope.Request("ext.roomSettings.read", new { roomType = "pot", uid, registration });
            Assert.Equal("room_settings_peer_required", (await Send(read)).ErrorCode);
            var hello = await Send(InstanceIpcEnvelope.Request("ext.hello"));
            Assert.True((await Send(InstanceIpcEnvelope.Request("ext.roomAction.peek"))).Success);
            var initial = await Send(read);
            Assert.True(initial.Success, initial.ErrorMessage);
            var write = InstanceIpcEnvelope.Request("ext.roomSettings.write", new
            {
                scope = "personal", roomType = "pot", uid, registration, instance = "test-instance", expectedConfigRevision = "initial",
                changes = new Dictionary<string, string> { ["单人队伍"] = "甲队", ["回血时机"] = "仅传送点", ["茶包赶路角色"] = "玛薇卡" },
                idempotencyKey = Guid.NewGuid().ToString("N"), bgiEpoch = hello.Data!["bgiEpoch"], expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(1)
            });
            var saved = await Send(write);
            Assert.True(saved.Success, saved.ErrorMessage);
            Assert.Equal(saved.Data!["revision"]!.ToString(), (await Send(write)).Data!["revision"]!.ToString());
            foreach (var type in new[] { "hoeing", "purchase", "chuansan" })
            {
                var duplicate = InstanceIpcEnvelope.Request("ext.roomSettings.write", new
                {
                    scope = "personal", roomType = type, groupName = "G", uid, registration, expectedConfigRevision = "initial",
                    changes = new Dictionary<string, string> { ["联机队伍"] = "乙队" },
                    idempotencyKey = Guid.NewGuid().ToString("N"), bgiEpoch = hello.Data!["bgiEpoch"], expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(1)
                });
                var denied = await Send(duplicate);
                Assert.Equal("room_settings_rejected", denied.ErrorCode);
                Assert.Contains("原任务或配置组", denied.ErrorMessage);
            }
            var values = (await Send(read)).Data!["personal"]!["values"]!;
            Assert.Equal("甲队", values["单人队伍"]!.ToString());
            var config = new AutoHoeingConfig();
            var party = new PathingPartyConfig();
            RoomExecutionSettings.ApplyPersonal(RoomExecutionSettings.ReadPersonal(Global.UserRoot, registration, uid, "pot", null), config, party);
            Assert.Equal(RecoverTiming.OnlyTeleport, party.RecoverTiming);
            Assert.Equal("玛薇卡", party.TeapotHurryOnAvatar);
            read.Data!["registration"] = new string('B', 64);
            Assert.Equal("initial", (await Send(read)).Data!["personal"]!["revision"]!.ToString());
            var file = Directory.GetFiles(Path.Combine(Global.UserRoot, "RoomExecution"), "*.json").Single();
            var originalBytes = await File.ReadAllBytesAsync(file);
            lifetime.Cancel();
            using var reconnect = new CancellationTokenSource();
            await using var replacement = new InstanceConnection(new NamedPipeClientStream("settings-reconnect"), null!, NullLogger.Instance);
            var peer = ExternalInterfaceSession.GetOrCreate(replacement);
            Task<InstanceIpcEnvelope> Retry(InstanceIpcEnvelope request) => peer.RouteAsync(null!, request, reconnect.Token);
            Assert.True((await Retry(InstanceIpcEnvelope.Request("ext.hello"))).Success);
            Assert.True((await Retry(InstanceIpcEnvelope.Request("ext.roomAction.peek"))).Success);
            Assert.Equal("room_settings_peer_required", (await session.RouteAsync(null!, write, CancellationToken.None)).ErrorCode);
            read.Data!["registration"] = registration;
            var lookup = new Newtonsoft.Json.Linq.JObject
            {
                ["operationId"] = write.Data!["idempotencyKey"]!.DeepClone(), ["scope"] = "personal", ["instance"] = "test-instance",
                ["expectedConfigRevision"] = "initial", ["epoch"] = hello.Data!["bgiEpoch"]!.DeepClone()
            };
            read.Data["receipt"] = lookup;
            async Task<string> Status() => (await Retry(read)).Data!["receipt"]!["status"]!.ToString();
            Assert.Equal("saved", await Status());
            Assert.Equal(saved.Data!["revision"]!.ToString(), (await Retry(read)).Data!["receipt"]!["revision"]!.ToString());
            foreach (var name in new[] { "uid", "registration" })
            {
                var previous = read.Data[name]!.ToString();
                read.Data[name] = name == "uid" ? "100000002" : new string('B', 64);
                Assert.Equal("unknown", await Status());
                read.Data[name] = previous;
            }
            foreach (var name in new[] { "scope", "instance", "expectedConfigRevision", "operationId" })
            {
                var previous = lookup[name]!.ToString();
                lookup[name] = name == "operationId" ? Guid.NewGuid().ToString("N") : "other";
                Assert.Equal("unknown", await Status());
                lookup[name] = previous;
            }
            lookup["epoch"]!["processId"] = -1;
            Assert.Equal("unknown", await Status());
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(file));
            // 另验旧版同号重放语义，与上面的纯查询分开。
            var replay = await Retry(write);
            Assert.True(replay.Success, replay.ErrorMessage);
            Assert.Equal(saved.Data!["revision"]!.ToString(), replay.Data!["revision"]!.ToString());
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(file));
            Assert.Equal(saved.Data!["revision"]!.ToString(), (await Retry(read)).Data!["personal"]!["revision"]!.ToString());
            write.Data!["bgiEpoch"]!["processId"] = -1;
            Assert.Equal("stale_epoch", (await Retry(write)).ErrorCode);
            reconnect.Cancel();
        }
        finally
        {
            lifetime.Cancel();
            field.SetValue(null, original);
            Global.StartUpPath = path;
            root.Delete(true);
        }
    }

    [Fact]
    public async Task NativeSetupCreatesOnlyOnceAndPreservesOtherProjects()
    {
        var root = Directory.CreateTempSubdirectory("native-setup-");
        try
        {
            var store = new Service.Execution.TaskConfigurationContract(root.FullName);
            var changes = new Newtonsoft.Json.Linq.JObject { ["角色"] = "成员" };
            Task<Service.Execution.TaskConfigurationContract.Snapshot> Add(string revision, string type)
                => store.PatchRoomGroupAsync("G", revision, snapshot => Service.ExternalInterface.RoomExecutionSettings.AddNativeTask(
                    snapshot, type, "100000001", "成员甲", type == "purchase" ? new() : changes), action => { action(); return Task.CompletedTask; }, (_, _, publish) => publish());
            var created = await Add("new", "hoeing");
            Assert.True(Assert.Single(created.Tasks).Enabled);
            var first = created.Document["projects"]![0]!;
            Assert.Equal("member", first["soloTaskSettingsObject"]!["multiplayerRole"]!.ToString());
            Assert.Equal("100000001", first["soloTaskSettingsObject"]!["playerUid"]!.ToString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Add("new", "hoeing"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Add(created.Revision, "hoeing"));
            var updated = await Add(created.Revision, "purchase");
            Assert.Equal(2, updated.Tasks.Count);
            Assert.True(Newtonsoft.Json.Linq.JToken.DeepEquals(first, updated.Document["projects"]![0]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Add(created.Revision, "purchase"));
            Assert.Equal(updated.Revision, (await store.ReadAsync("G", false)).Revision);
            var native = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(updated.Document.ToString());
            var identity = RoomExecutionSettings.TaskIdentity(native.Projects[0]);
            Assert.NotNull(identity);
            var registration = new string('D', 64);
            var original = RoomExecutionSettings.ReadPersonal(root.FullName, registration, "100", "hoeing", "G", identity);
            var personal = RoomExecutionSettings.SavePersonal(root.FullName, original, new() { ["拾取延迟（毫秒）"] = "75" }, "operation", () => true);
            Assert.Equal("75", personal.Values["pickupDelay"]);
            Assert.Empty(RoomExecutionSettings.ReadPersonal(root.FullName, registration, "100", "hoeing", "G", "other").Values);
            native.Projects[1].TaskCenterTaskId = native.Projects[0].TaskCenterTaskId;
            Assert.Null(RoomExecutionSettings.TaskIdentity(native.Projects[0]));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ReadOnlyProjectionKeepsDuplicateTasksDistinctAndExcludesUnrelatedSettings()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("""
            {"config":{"pathingConfig":{"enabled":true,"autoFightConfig":{"strategyName":"策略甲"}}},"projects":[
            {"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{"fightTimeoutSeconds":30,"playerUid":"private-uid"}},
            {"name":"锄地一条龙（联机）","type":"SoloTask","status":"Disabled","soloTaskSettingsObject":{"fightTimeoutSeconds":50}},
            {"name":"其他任务","type":"Javascript","jsScriptSettingsObject":{"password":"private-value"}}]}
            """);
        var snapshot = Service.Execution.TaskConfigurationContract.Parse(bytes, false);
        var global = new AllConfig();
        global.AutoHoeingConfig.FixedDebugRoutePath = @"C:\private-path";
        var result = Service.ExternalInterface.RoomExecutionSettings.Project("hoeing", "G", snapshot, global,
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var data = Newtonsoft.Json.Linq.JObject.FromObject(result);
        Assert.Equal(snapshot.Revision, data["Revision"]!.ToString());
        Assert.Equal("策略甲", data["GroupValues"]!["战斗策略"]!.ToString());
        var tasks = data["Tasks"]!;
        Assert.Equal(2, tasks.Count());
        Assert.Equal(snapshot.Tasks[0].TaskId, tasks[0]!["TaskId"]!.ToString());
        Assert.Equal(snapshot.Tasks[1].TaskId, tasks[1]!["TaskId"]!.ToString());
        Assert.NotEqual(tasks[0]!["TaskId"]!.ToString(), tasks[1]!["TaskId"]!.ToString());
        Assert.Equal("30", tasks[0]!["Values"]!["联机战斗超时（秒）"]!.ToString());
        Assert.Equal("50", tasks[1]!["Values"]!["联机战斗超时（秒）"]!.ToString());
        Assert.DoesNotContain("private-", data.ToString());
        Assert.DoesNotContain("其他任务", data.ToString());
    }

    [Theory]
    [InlineData("枫丹高塔", true, true, "枫原万叶", 0.5, 16, 60)]
    [InlineData("茶叶", true, false, "", 1, 1000, 2000)]
    [InlineData("清籁丸", false, true, "钟离", 0.9, 50, 100)]
    [InlineData("风息花", false, false, "枫原万叶", 0.97, 80, 120)]
    public void PurchaseEditsRoundTripThroughNativeSettings(string route, bool extra, bool snow, string avatar, double threshold, int scan, int interaction)
    {
        var snapshot = Service.Execution.TaskConfigurationContract.Parse(System.Text.Encoding.UTF8.GetBytes("""
            {"name":"G","projects":[{"name":"狗粮团购","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{}}]}
            """), false);
        var changes = new Newtonsoft.Json.Linq.JObject { ["联机队伍"] = "测试队伍", ["联机起始角色"] = avatar, ["主号先跑路线"] = route,
            ["普通额外路线"] = extra ? "开启" : "关闭", ["至冬罐罐路线"] = snow ? "开启" : "关闭",
            ["拾取匹配阈值"] = threshold.ToString(System.Globalization.CultureInfo.InvariantCulture), ["空扫等待（毫秒）"] = scan.ToString(),
            ["按 F 后等待（毫秒）"] = interaction.ToString() };
        var id = snapshot.Tasks.Single().TaskId;
        Assert.True(RoomExecutionSettings.Patch(snapshot, "purchase", id, changes, ""));
        var group = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(snapshot.Document.ToString());
        var settings = GameTask.AutoArtifactsGroupPurchasing.ArtifactsGroupPurchasingSettings.Read(group.Projects.Single().SoloTaskSettingsObject);
        Assert.Equal("测试队伍", settings.PartyName);
        Assert.Equal(avatar, settings.StartAvatarName);
        Assert.Equal(route, settings.P1EndingRoute);
        Assert.Equal(extra, settings.RunExtra);
        Assert.Equal(snow, settings.RunExtraSnezhnaya);
        Assert.Equal(threshold, settings.Pickup.MatchThreshold);
        Assert.Equal(scan, settings.Pickup.ScanDelayMs);
        Assert.Equal(interaction, settings.Pickup.InteractionDelayMs);
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            var data = Newtonsoft.Json.Linq.JObject.FromObject(RoomExecutionSettings.Project("purchase", "G", snapshot,
                new AllConfig(), Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
            var row = Assert.Single(data["Tasks"]!);
            Assert.Equal(id, row["TaskId"]!.ToString());
            var values = Assert.IsType<Newtonsoft.Json.Linq.JObject>(row["Values"]);
            Assert.Equal(8, values.Count);
            Assert.Equal(changes.Properties().Select(p => p.Name).Order(), values.Properties().Select(p => p.Name).Order());
            Assert.Equal(threshold.ToString("F2", System.Globalization.CultureInfo.InvariantCulture), values["拾取匹配阈值"]!.ToString());
            Assert.Equal(GameTask.AutoArtifactsGroupPurchasing.ArtifactsGroupPurchasingSettings.P1Routes,
                data["TaskOptions"]!["主号先跑路线"]!.ToObject<string[]>());
            Assert.Equal(new[] { "开启", "关闭" }, data["TaskOptions"]!["普通额外路线"]!.ToObject<string[]>());
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
        Assert.Throws<InvalidDataException>(() => RoomExecutionSettings.Patch(snapshot, "purchase", id, new() { ["空扫等待（毫秒）"] = "15" }, ""));
        Assert.Throws<InvalidDataException>(() => RoomExecutionSettings.Patch(snapshot, "purchase", id, new() { ["按 F 后等待（毫秒）"] = "2001" }, ""));
        Assert.Throws<InvalidDataException>(() => RoomExecutionSettings.Patch(snapshot, "purchase", id, new() { ["拾取匹配阈值"] = "0.49" }, ""));
    }

    [Fact]
    public void RoomTaskEditsReachNativeWeaponRouteAndVariantParsersWithoutChangingOtherRows()
    {
        var root = Directory.CreateTempSubdirectory("route-settings-");
        try
        {
            var route = root.CreateSubdirectory("AutoHoeingLocalRoutes/测试线路/甲/A变体");
            File.WriteAllText(Path.Combine(route.FullName, "线路_a.json"), "{}");
            var snapshot = Service.Execution.TaskConfigurationContract.Parse(System.Text.Encoding.UTF8.GetBytes("""
                {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{
                "preSwitchWeaponRows":[{"Character":"甲","Weapon":"甲武器","enabled":true,"unknown":4}],
                "perRouteSwitchRoles":[{"routeId":"其他/保留.json","position1":"原角色"}],"variantPreferences":{"其他":"B变体"}}}]}
                """), false);
            var changes = new Newtonsoft.Json.Linq.JObject { ["开锄换武器 2 · 启用"] = "开启", ["开锄换武器 2 · 角色"] = "乙",
                ["开锄换武器 2 · 武器"] = "乙武器", ["线路角色 1 · local/测试线路/甲/A变体/线路_a.json"] = "丙", ["线路变体 · 甲"] = "A变体" };
            var id = snapshot.Tasks.Single().TaskId;
            Assert.True(RoomExecutionSettings.Patch(snapshot, "hoeing", id, changes, root.FullName));
            var task = snapshot.Document["projects"]![0]!["soloTaskSettingsObject"]!;
            Assert.Equal(4, task["preSwitchWeaponRows"]![0]!["unknown"]!.ToObject<int>());
            var group = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(snapshot.Document.ToString());
            var settings = group.Projects.Single().SoloTaskSettingsObject!;
            var rows = PreSwitchWeaponDecisions.ParseRows(settings["preSwitchWeaponRows"]);
            Assert.True(PreSwitchWeaponDecisions.IsRowEnabled(rows[1]));
            Assert.Equal("乙武器", rows[1].Weapon);
            var roles = PerRouteSwitchRolesDecisions.ParseRoutes(settings["perRouteSwitchRoles"]);
            Assert.Equal("丙", roles["local/测试线路/甲/A变体/线路_a.json"].Position1);
            Assert.Equal("原角色", roles["其他/保留.json"].Position1);
            Assert.Equal("B变体", task["variantPreferences"]!["其他"]!.ToString());
            Assert.Equal("A变体", task["variantPreferences"]!["甲"]!.ToString());
            Assert.Throws<InvalidDataException>(() => RoomExecutionSettings.Patch(snapshot, "hoeing", id,
                new() { ["线路角色 1 · ../伪造.json"] = "丁" }, root.FullName));
            var projected = Newtonsoft.Json.Linq.JObject.FromObject(RoomExecutionSettings.Project("hoeing", "G", snapshot, new AllConfig(), root.FullName));
            Assert.Equal("丙", projected["Tasks"]![0]!["Values"]!["线路角色 1 · local/测试线路/甲/A变体/线路_a.json"]!.ToString());
            Assert.DoesNotContain(root.FullName, projected.ToString());
            var registration = new string('A', 64);
            var original = RoomExecutionSettings.ReadPersonal(root.FullName, registration, "100", "pot", null);
            Directory.CreateDirectory(Path.Combine(root.FullName, "AutoFight"));
            File.WriteAllText(Path.Combine(root.FullName, "AutoFight", "甲策略.txt"), "fixture");
            var personal = RoomExecutionSettings.SavePersonal(root.FullName, original, new() { ["战斗策略"] = "甲策略", ["玛薇卡到点距离（米）"] = "9" }, "op", () => true);
            var party = new PathingPartyConfig { Enabled = false };
            RoomExecutionSettings.ApplyPersonal(personal, new AutoHoeingConfig(), party);
            Assert.Equal("甲策略", party.RoomStrategyName);
            Assert.False(party.Enabled);
            Assert.Equal(9, party.GetTeapotArrivalDistance("玛薇卡"));
            Assert.DoesNotContain("甲策略", System.Text.Json.JsonSerializer.Serialize(party));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task NativeGroupSaveAndRoomEditShareOneFileAndRejectThePreviousRevision()
    {
        var root = Directory.CreateTempSubdirectory("native-room-group-");
        try
        {
            var path = Path.Combine(root.FullName, "ScriptGroup", "G.json");
            var group = Core.Script.Group.ScriptGroup.FromJson("""
                {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","runNum":1,
                  "soloTaskSettingsObject":{"multiplayerEnabled":true,"multiplayerRole":"host","fightTimeoutSeconds":50,"pickupDelay":80}},
                  {"name":"其他任务","type":"SoloTask","status":"Disabled","soloTaskSettingsObject":{"pickupDelay":70}}]}
                """);
            var store = new Service.Execution.TaskConfigurationContract(root.FullName);
            var global = new AllConfig();
            var settings = group.Projects[0].SoloTaskSettingsObject!;
            var vm = new ViewModel.Pages.View.MultiplayerHoeingSettingsViewModel(settings, global.AutoHoeingConfig, ["路径组一"], "路径组一");
            vm.FightTimeoutSeconds = "45";
            vm.PickupDelay = 75;
            vm.WriteMultiplayerSettings(settings);
            group.WriteToFileAtomically(path);
            var first = await store.ReadAsync("G", false);
            var projection = Newtonsoft.Json.Linq.JObject.FromObject(RoomExecutionSettings.Project("hoeing", "G", first, global, root.FullName));
            Assert.Equal("45", projection["Tasks"]![0]!["Values"]!["联机战斗超时（秒）"]!.ToString());
            Assert.Equal("75", projection["Tasks"]![0]!["Values"]!["拾取延迟（毫秒）"]!.ToString());
            Task<Service.Execution.TaskConfigurationContract.Snapshot> Edit(string revision) => store.PatchRoomGroupAsync("G", revision,
                snapshot => RoomExecutionSettings.Patch(snapshot, "hoeing", first.Tasks[0].TaskId, new() { ["联机战斗超时（秒）"] = "30" }, root.FullName),
                action => { action(); return Task.CompletedTask; }, (_, _, publish) => publish());
            var next = await Edit(first.Revision);
            var reloaded = Core.Script.Group.ScriptGroup.FromJson(await File.ReadAllTextAsync(path));
            var native = new ViewModel.Pages.View.MultiplayerHoeingSettingsViewModel(reloaded.Projects[0].SoloTaskSettingsObject!, global.AutoHoeingConfig, ["路径组一"], "路径组一");
            Assert.Equal("30", native.FightTimeoutSeconds);
            Assert.Equal(75, native.PickupDelay);
            Assert.Equal("70", reloaded.Projects[1].SoloTaskSettingsObject!["pickupDelay"]!.ToString());
            native.FightTimeoutSeconds = "55";
            native.WriteMultiplayerSettings(reloaded.Projects[0].SoloTaskSettingsObject!);
            reloaded.WriteToFileAtomically(path);
            var bytes = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Edit(next.Revision));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "RoomExecution")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task GroupWritePreservesUnknownValuesAndRejectsStaleOrWrongTask()
    {
        var root = Directory.CreateTempSubdirectory("room-settings-");
        try
        {
            var path = Path.Combine(root.CreateSubdirectory("ScriptGroup").FullName, "G.json");
            var text = """
                {"name":"G","config":{"pathingConfig":{"autoFightConfig":{"strategyName":"旧策略"}}},"projects":[
                {"name":"锄地一条龙（联机）","type":"SoloTask","soloTaskSettingsObject":{"fightTimeoutSeconds":50}},
                {"name":"锄地一条龙（联机）","type":"SoloTask","soloTaskSettingsObject":{"fightTimeoutSeconds":70,"future":"2026-01-01T00:00:00Z"}}]}
                """;
            await File.WriteAllTextAsync(path, text.ReplaceLineEndings("\r\n"), new System.Text.UTF8Encoding(true));
            var store = new Service.Execution.TaskConfigurationContract(root.FullName);
            var before = await store.ReadAsync("G", false);
            var task = before.Tasks[1].TaskId;
            var changes = new Newtonsoft.Json.Linq.JObject { ["联机战斗超时（秒）"] = "30" };
            Task<Service.Execution.TaskConfigurationContract.Snapshot> Apply(string revision, string? id, Newtonsoft.Json.Linq.JObject patch)
                => store.PatchRoomGroupAsync("G", revision, snapshot => Service.ExternalInterface.RoomExecutionSettings.Patch(snapshot,
                    "hoeing", id, patch, root.FullName), action => { action(); return Task.CompletedTask; }, (_, _, publish) => publish());
            var saved = await Apply(before.Revision, task, changes);
            Assert.NotEqual(before.Revision, saved.Revision);
            Assert.Equal(saved.Revision, (await Apply(saved.Revision, task, changes)).Revision);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(before.Revision, task, changes));
            await Assert.ThrowsAsync<InvalidDataException>(() => Apply(saved.Revision, "missing", changes));
            await Assert.ThrowsAsync<InvalidDataException>(() => Apply(saved.Revision, task, new() { ["联机战斗超时（秒）"] = "0" }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Apply(saved.Revision, null, new() { ["战斗策略"] = "../其他" }));
            var next = await Apply(saved.Revision, null, new() { ["战斗策略"] = "根据队伍自动选择" });
            var projects = next.Document["projects"]!;
            Assert.Equal(50, projects[0]!["soloTaskSettingsObject"]!["fightTimeoutSeconds"]!.ToObject<int>());
            Assert.Equal(30, projects[1]!["soloTaskSettingsObject"]!["fightTimeoutSeconds"]!.ToObject<int>());
            Assert.Equal("根据队伍自动选择", next.Document["config"]!["pathingConfig"]!["autoFightConfig"]!["strategyName"]!.ToString());
            Assert.Contains("2026-01-01T00:00:00Z", await File.ReadAllTextAsync(path));
            Assert.True((await File.ReadAllBytesAsync(path)).AsSpan().StartsWith(new byte[] { 239, 187, 191 }));
            Assert.Contains("\r\n", await File.ReadAllTextAsync(path));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("hoeing")]
    [InlineData("pot")]
    [InlineData("chuansan")]
    public void EveryPublicRuleCanBeParsedAndAppliedToTheRuntimeCopy(string type)
    {
        var prototype = RoomExecutionSettings.ReadRules(System.Text.Json.JsonSerializer.Serialize(new
        {
            RoomCode = "ABC123", RoomType = type, Registration = "reg", Revision = "v1", Values = new Dictionary<string, string>()
        }), type)!;
        var fields = prototype.GetType().GetMethod("For")!.Invoke(null, [type]) as System.Collections.IEnumerable;
        foreach (var field in fields!)
        {
            var metadata = Newtonsoft.Json.Linq.JObject.FromObject(field);
            var key = metadata["Key"]!.ToString();
            var value = metadata["Toggle"]!.ToObject<bool>() ? "开启" : metadata["Choices"] is Newtonsoft.Json.Linq.JArray choices ? choices[0]!.ToString()
                : key is "selectedBuiltinRoute" or "roomWhitelist" or "routeFilterKeywords" or "routeRetryModeKeywords" ? "示例"
                : metadata["Min"]!.ToObject<double>().ToString(System.Globalization.CultureInfo.InvariantCulture);
            var config = new AutoHoeingConfig { KazuhaSyncTimeoutSeconds = 20 };
            var party = new PathingPartyConfig();
            var rules = prototype with { Values = new() { [key] = value } };
            Assert.Null(rules.Validate());
            RoomExecutionSettings.ApplyRules(rules, config, party);
            var name = char.ToUpperInvariant(key[0]) + key[1..];
            var owner = new object[] { config, party, party.AutoFightConfig }.Single(x => x.GetType().GetProperty(name) != null);
            var result = owner.GetType().GetProperty(name)!.GetValue(owner);
            if (metadata["Toggle"]!.ToObject<bool>()) Assert.Equal(true, result);
            else if (metadata["Choices"] is Newtonsoft.Json.Linq.JArray) Assert.Equal(0, Convert.ToInt32(result));
            else Assert.Equal(value, Convert.ToString(result, System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void SharedRulesApplyOnlyToTheSuppliedRuntimeObjects()
    {
        var config = new AutoHoeingConfig { FightTimeoutSeconds = 50, SyncPointMinDistance = 30 };
        var party = new PathingPartyConfig { RecoverTiming = RecoverTiming.AnyWaypoint };
        var values = new Dictionary<string, string> { ["fightTimeoutSeconds"] = "30", ["syncPointMinDistance"] = "10",
            ["recoverTiming"] = "不回复", ["quicklySkip"] = "开启", ["pickDropsAfterFightSeconds"] = "8" };
        var json = System.Text.Json.JsonSerializer.Serialize(new { RoomCode = "ABCDEF", RoomType = "hoeing", Registration = "A", Revision = "V", Values = values });
        var rules = Service.ExternalInterface.RoomExecutionSettings.ReadRules(json, "hoeing")!;
        Service.ExternalInterface.RoomExecutionSettings.ApplyRules(rules, config, party);
        Assert.Equal(30, config.FightTimeoutSeconds);
        Assert.Equal(10, config.SyncPointMinDistance);
        Assert.Equal(RecoverTiming.Never, party.RecoverTiming);
        Assert.True(party.QuicklySkip);
        Assert.Equal(8, party.AutoFightConfig.PickDropsAfterFightSeconds);
        var fallback = new PathingPartyConfig { Enabled = false, AutoFightEnabled = false, MainAvatarIndex = "3" };
        RoomExecutionSettings.RestorePartyValues(party, fallback);
        Assert.False(fallback.Enabled || fallback.AutoFightEnabled);
        Assert.Equal("3", fallback.MainAvatarIndex);
        Assert.True(fallback.QuicklySkip);
        Assert.False(PathExecutor.CanRecoverAtWaypoint(fallback.RecoverTiming, "teleport"));
        Assert.Equal(8, fallback.AutoFightConfig.PickDropsAfterFightSeconds);
        Assert.Throws<InvalidDataException>(() => Service.ExternalInterface.RoomExecutionSettings.ReadRules(json, "pot"));
        Assert.False(Service.ExternalInterface.RoomExecutionSettings.TryReadRules(json.Replace("fightTimeoutSeconds", "playerUid"), "hoeing", out _));
        Assert.Null(Service.ExternalInterface.RoomExecutionSettings.ReadRules(null, "hoeing"));
    }

    [Fact]
    public void ChuanSanPersonalValuesAreScopedToTheEnvironmentNotTheRotatingGameAccount()
    {
        var root = Directory.CreateTempSubdirectory("chuansan-settings-");
        try
        {
            var registration = new string('C', 64);
            var initial = RoomExecutionSettings.ReadPersonal(root.FullName, registration, "200", "chuansan", null);
            var saved = RoomExecutionSettings.SavePersonal(root.FullName, initial, new() { ["联机队伍"] = "环境队伍", ["回血时机"] = "不回复" }, "op", () => true);
            Assert.Empty(RoomExecutionSettings.ReadPersonal(root.FullName, registration, "300", "chuansan", null).Values);
            Assert.Empty(RoomExecutionSettings.ReadPersonal(root.FullName, registration, "200", "pot", null).Values);
            Assert.Throws<InvalidDataException>(() => RoomExecutionSettings.SavePersonal(root.FullName, saved, new() { ["拾取停止"] = "开启" }, "other", () => true));
            var config = new AutoHoeingConfig { PlayerUid = "300", SelectedBuiltinRoute = "传奇（4人）" };
            var party = new PathingPartyConfig();
            RoomExecutionSettings.ApplyPersonal(saved, config, party);
            Assert.Equal("300", config.PlayerUid);
            Assert.Equal("传奇（4人）", config.SelectedBuiltinRoute);
            Assert.Equal("环境队伍", config.MultiplayerPartyName);
            Assert.Equal(RecoverTiming.Never, party.RecoverTiming);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void PersonalSettingsAreBoundToRoomMemberAndGroupAndNeverReplaceTheOriginal()
    {
        var root = Directory.CreateTempSubdirectory("room-personal-");
        try
        {
            var registration = new string('A', 64);
            var original = Service.ExternalInterface.RoomExecutionSettings.ReadPersonal(root.FullName, registration, "100", "pot", null);
            var changes = new Newtonsoft.Json.Linq.JObject { ["单人队伍"] = "队伍甲", ["拾取延迟（毫秒）"] = "80" };
            var next = Service.ExternalInterface.RoomExecutionSettings.SavePersonal(root.FullName, original, changes, "op", () => true);
            var config = new AutoHoeingConfig { PartyName = "原队伍" };
            Service.ExternalInterface.RoomExecutionSettings.ApplyPersonal(next, config);
            Assert.Equal("队伍甲", config.PartyName);
            Assert.Equal(80, config.PickupDelay);
            Assert.Empty(Service.ExternalInterface.RoomExecutionSettings.ReadPersonal(root.FullName, registration, "101", "pot", null).Values);
            Assert.Empty(Service.ExternalInterface.RoomExecutionSettings.ReadPersonal(root.FullName, new string('B', 64), "100", "pot", null).Values);
            Assert.Empty(Service.ExternalInterface.RoomExecutionSettings.ReadPersonal(root.FullName, registration, "100", "hoeing", "G").Values);
            Assert.Throws<InvalidOperationException>(() => Service.ExternalInterface.RoomExecutionSettings.SavePersonal(root.FullName, original, changes, "old", () => true));
            Assert.Throws<InvalidDataException>(() => Service.ExternalInterface.RoomExecutionSettings.SavePersonal(root.FullName, next,
                new() { ["角色"] = "房主" }, "role", () => true));
            Assert.Throws<InvalidOperationException>(() => Service.ExternalInterface.RoomExecutionSettings.SavePersonal(root.FullName, next,
                new() { ["单人队伍"] = "队伍乙" }, "stop", () => false));
            var cleared = Service.ExternalInterface.RoomExecutionSettings.SavePersonal(root.FullName, next,
                new() { ["单人队伍"] = Newtonsoft.Json.Linq.JValue.CreateNull() }, "clear", () => true);
            Assert.False(cleared.Values.ContainsKey("partyName"));
            Assert.Equal("80", cleared.Values["pickupDelay"]);
        }
        finally { root.Delete(true); }
    }

    // 只构造地图转换完成后的坐标，避免测试依赖游戏画面与本机地图文件。
    private static WaypointForTrack Point(double x, string action = "")
    {
        var point = (WaypointForTrack)RuntimeHelpers.GetUninitializedObject(typeof(WaypointForTrack));
        point.Type = "path";
        point.MoveMode = "walk";
        point.X = x;
        point.Action = action;
        return point;
    }
}
