using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Factory;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun;
using BetterGenshinImpact.GameTask.Common;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using Microsoft.Extensions.Logging;
using Stfu.Linq;
using BetterGenshinImpact.Core.Script.Dependence;
using AutoFightOfficialConfig = BetterGenshinImpact.GameTask.AutoFightOfficial.AutoFightOfficialConfig;

namespace BetterGenshinImpact.GameTask.AutoPathing.Handler;

internal class AutoFightHandler : IActionHandler
{
    private readonly ILogger<AutoFightHandler> _logger = App.GetLogger<AutoFightHandler>();
    public async Task RunAsyncByScript(CancellationToken ct, WaypointForTrack? waypointForTrack = null, object? config = null)
    {
        await RunWithCooperativeFightAsync(ct, config, waypointForTrack);
    }

    public async Task RunAsync(CancellationToken ct, WaypointForTrack? waypointForTrack = null, object? config = null)
    {
        await RunWithCooperativeFightAsync(ct, config, waypointForTrack);
    }

    private async Task RunWithCooperativeFightAsync(CancellationToken routeCt, object? config, WaypointForTrack? waypoint)
    {
        if (await RunFightAsync(PathExecutor.CurrentCooperativeFight, routeCt, fightCt => StartFight(fightCt, config, waypoint)))
            TaskControl.Logger.LogInformation("[联机协作] 当前战斗按点停止，路线继续");
    }

    internal static async Task<bool> RunFightAsync(CooperativeFightScope? fight, CancellationToken routeCt,
        Func<CancellationToken, Task> startFight)
    {
        // 节点可能另带拾取达标令牌；新增的战斗作用域不能屏蔽调用方的取消。
        using var linked = fight != null && routeCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(fight.Token, routeCt) : null;
        var fightCt = linked?.Token ?? fight?.Token ?? routeCt;
        try
        {
            fightCt.ThrowIfCancellationRequested();
            await startFight(fightCt);
            fightCt.ThrowIfCancellationRequested();
            return false;
        }
        catch (Exception ex) when (fight?.IsInterrupted == true && fightCt.IsCancellationRequested
            && !routeCt.IsCancellationRequested && IsFightCancellation(ex))
        {
            // EQ 策略中也有同步等待；只吸收纯取消，不掩盖真实战斗异常。
            return true;
        }
        catch (OperationCanceledException ex) when (linked != null && ex.CancellationToken == fightCt && routeCt.IsCancellationRequested)
        {
            routeCt.ThrowIfCancellationRequested(); // 保留调用方的节点/停止令牌身份
            throw;
        }
    }

    private static bool IsFightCancellation(Exception ex)
    {
        if (ex is OperationCanceledException or NormalEndException) return true;
        if (ex is not AggregateException aggregate || aggregate.InnerExceptions.Count == 0) return false;
        foreach (var inner in aggregate.InnerExceptions)
            if (!IsFightCancellation(inner)) return false;
        return true;
    }
    
    private readonly PathingConditionConfig  _pathingConfig = TaskContext.Instance().Config.PathingConditionConfig;

    private async Task StartFight(CancellationToken ct, object? config = null , WaypointForTrack? waypointForTrack = null)
    {
        TaskControl.Logger.LogInformation("执行 {Text}", "自动战斗");

        // official-autofight-parallel-engine spec §4.3(E1)：公版/茶包版路由。
        // 联机锄地（MultiplayerFightTimeoutOverride.HasValue）恒走茶包版，无视开关（R3.3）。
        // 非联机场景：配置组作用域读 PathingPartyConfig.AutoFightConfig，否则读全局 Config.AutoFightConfig。
        var isMultiplayerHoeing = PathingConditionConfig.MultiplayerFightTimeoutOverride.HasValue;
        var scopeTeapotConfig = (config is PathingPartyConfig { Enabled: true, AutoFightEnabled: true } routePartyConfig)
            ? routePartyConfig.AutoFightConfig
            : TaskContext.Instance().Config.AutoFightConfig;
        if (BetterGenshinImpact.GameTask.AutoFightOfficial.OfficialAutoFightRouter.UseOfficial(scopeTeapotConfig, isMultiplayerHoeing))
        {
            var officialScopeConfig = (config is PathingPartyConfig { Enabled: true, AutoFightEnabled: true } officialPartyConfig)
                ? officialPartyConfig.AutoFightOfficialConfig
                : TaskContext.Instance().Config.AutoFightOfficialConfig;
            await StartOfficialFight(ct, officialScopeConfig, waypointForTrack);
            return;
        }

        // 爷们要战斗
        AutoFightParam taskParams = null;
        if (config is PathingPartyConfig { Enabled: true, AutoFightEnabled: true } partyConfig)
        {
            taskParams = GetFightAutoFightParam(partyConfig.AutoFightConfig);
            
            var isAutoFightStrategy = partyConfig.AutoFightConfig.StrategyName == "根据队伍自动选择";
            
            taskParams.CountryName = isAutoFightStrategy && taskParams.CountryName.Contains("自动") 
                ? _pathingConfig.CountryName : taskParams.CountryName;

            if (isAutoFightStrategy) _logger.LogInformation("地图追踪战斗将匹配 {StrategyName} 相关策略", string.Join(", ", taskParams.CountryName));
            // B5：waypoint 级战斗超时——Action 为 fight 且 ActionParams 为数字时注入；
            // 解析决策在 FightTimeoutResolver（纯函数，PBT 守护），与公版引擎路径共用。
            var waypointTimeout = FightTimeoutResolver.ResolveWaypointTimeout(waypointForTrack?.Action, waypointForTrack?.ActionParams);
            if (waypointTimeout.HasValue)
            {
                _logger.LogInformation("地图追踪设置战斗超时时间为 {Timeout} 秒", waypointTimeout.Value);
                taskParams.Timeout = waypointTimeout.Value;
            }

            ApplyWaypointRewardEndDetection(taskParams, waypointForTrack);

            ApplyCustomCtsFightFinishPolicy(taskParams, _logger);

            // 联机模式：房主同步的战斗超时覆盖（不修改原始配置）
            if (PathingConditionConfig.MultiplayerFightTimeoutOverride.HasValue)
            {
                taskParams.Timeout = PathingConditionConfig.MultiplayerFightTimeoutOverride.Value;
            }
        }
        else
        {
            taskParams = new AutoFightParam(GetFightStrategy(), TaskContext.Instance().Config.AutoFightConfig);
            ApplyWaypointRewardEndDetection(taskParams, waypointForTrack);

            // 联机模式：房主同步的战斗超时覆盖（不修改原始配置）
            if (PathingConditionConfig.MultiplayerFightTimeoutOverride.HasValue)
            {
                taskParams.Timeout = PathingConditionConfig.MultiplayerFightTimeoutOverride.Value;
            }
        }

        // 联机锄地：禁用 AutoFightTask 内置的万叶聚物拾取（kazuha-pickup-disable-in-multiplayer-hoeing）
        // 联机模式下"战后聚物"由 KazuhaCollectSyncCoordinator.WaitAtFightPointAsync 统一调度，
        // 否则会出现两套 E 聚物互相打架（AutoFightTask 战斗末尾放一次 E + 协调器战后回点又放一次 E）。
        // PathingConditionConfig.MultiplayerFightTimeoutOverride.HasValue 是联机锄地专属信号
        // （AutoHoeingTask 进入联机时设置、Start finally 块清空），单机路径不受影响。
        if (PathingConditionConfig.MultiplayerFightTimeoutOverride.HasValue)
        {
            if (Service.Execution.CoordinatedHoeingScope.Current?.RoomRules is { } rules)
                Service.ExternalInterface.RoomExecutionSettings.ApplyFightRules(rules, taskParams);
            // multiplayer-hoeing-fixed-fight-strategy §2: 联机锄地战斗策略路径强制覆盖为固定文件。
            // 决策函数为纯函数，依赖外部 File.Exists 通过 lambda 注入便于 PBT。
            // 文件不存在时静默回退到 taskParams.CombatStrategyPath 原值（即原 StrategyName 解析结果），
            // 不在运行时创建文件——UI"打开联机战斗策略文件"按钮才负责"不存在时创建空文件"。
            var fixedFightStrategyPath = Global.Absolute(@"User\AutoFight\联机战斗策略.txt");
            var originalStrategyName =
                (config as PathingPartyConfig)?.AutoFightConfig?.StrategyName
                ?? TaskContext.Instance().Config.AutoFightConfig.StrategyName;
            // multiplayer-hoeing-selectable-fight-strategy §C4: 按本机开关决定是否覆盖。
            // 开关关闭 → ShouldApplyFixedStrategy 返回 false → 决策函数等价"不覆盖"（返回 originalResolvedPath）。
            // 开关读自纯本地静态信号 MultiplayerUseFixedFightStrategyOverride（镜像超时覆盖，AutoHoeingTask 设置/清空）。
            var applyFixedStrategy = MultiplayerFightStrategyDecisions.ShouldApplyFixedStrategy(
                isMultiplayerHoeing: true,
                useFixedFightStrategy: PathingConditionConfig.MultiplayerUseFixedFightStrategyOverride);
            var (resolvedPath, shouldLogOverride) =
                MultiplayerFightStrategyDecisions.ResolveCombatStrategyPath(
                    isMultiplayer: applyFixedStrategy,
                    fixedFilePath: fixedFightStrategyPath,
                    originalResolvedPath: taskParams.CombatStrategyPath,
                    originalStrategyName: originalStrategyName,
                    fileExists: File.Exists);
            taskParams.CombatStrategyPath = resolvedPath;
            if (shouldLogOverride)
            {
                _logger.LogInformation(
                    "[联机][策略] 已使用联机战斗策略文件 {Path}，忽略 StrategyName={Name}",
                    resolvedPath, originalStrategyName);
            }

            taskParams.KazuhaPickupEnabled = false;

            // multiplayer-kazuha-pre-cast-positioning EB2: 联机锄地 + 当前为万叶玩家时，
            // 开启 SeekAndFightAsync 内"战斗中持续回点"模式，避免万叶玩家被怪追走脱离 fightPoint。
            // 单机路径下 CurrentMultiplayerCoordinator == null，不进入此分支；
            // 联机非万叶玩家路径下 IsCurrentPlayerKazuha == false，也不进入。
            if (PathExecutor.CurrentMultiplayerCoordinator?.KazuhaCollectSync?.IsCurrentPlayerKazuha == true)
            {
                taskParams.KazuhaContinuousReturn = true;
                _logger.LogInformation("[联机][万叶] 启用战斗中持续回点 (returnInterval=1000ms, distanceThreshold=1.0)");

                // multiplayer-kazuha-fixed-fight-overrides §2: 联机万叶玩家专属 10 项战斗参数覆盖
                // 8 项固定值（旋转寻敌=true, RotaryFactor=1, Q前检测=false, 尝试面敌=false,
                //          GoDistance=0, 不等待旋转结束=true, 快速连续检查=true, 派蒙模式=true）
                // 2 项钳制（FightWaitNotEndTime ≥ 1000ms, FastCheckDelay ∈ [0.08s, 0.4s]）
                var kazuhaOverride = MultiplayerKazuhaFightOverrides.Apply(taskParams);
                _logger.LogInformation(
                    "[联机][万叶] 已应用万叶战斗参数覆盖: " +
                    "RotateFindEnemy=true, Rotary=1, CheckBeforeBurst=false, IsFirstCheck=false, " +
                    "GoDistance=0, RotationMode=true, EndModel=true, PaimonEndModel=true, " +
                    "FightWaitNotEndTime={FinalFightWait}ms (player={PlayerFightWait}ms), " +
                    "FastCheckDelay={FinalFastCheck}s (player={PlayerFastCheck}s)",
                    kazuhaOverride.FinalFightWaitNotEndTime, kazuhaOverride.OriginalFightWaitNotEndTime,
                    kazuhaOverride.FinalFastCheckDelay, kazuhaOverride.OriginalFastCheckDelay);
            }
        }

        //根据怪物标签，调整拾取配置
        if (waypointForTrack!=null && waypointForTrack.EnableMonsterLootSplit)
        {
           // normal 小怪,elite 精英,legendary 传奇
           //不为精英或者小怪
           if (!(waypointForTrack.MonsterTag == "elite" || waypointForTrack.MonsterTag == "legendary"))
           {
               
               if (taskParams.OnlyPickEliteDropsMode == "AllowAutoPickupForNonElite" || taskParams.OnlyPickEliteDropsMode == "DisableAutoPickupForNonElite")
               {
                   //允许自动拾取，即只关闭配置上的拾取即刻
                   taskParams.KazuhaPickupEnabled = false;
                   taskParams.PickDropsAfterFightEnabled = false;
                   _logger.LogInformation("当前非精英或传奇点位，关闭战斗拾取配置！");
                   //禁止自动拾取，除了关闭配置拾取外，连自动拾取都关掉
                   if (taskParams.OnlyPickEliteDropsMode == "DisableAutoPickupForNonElite")
                   {
                       await RunnerContext.Instance.StopAutoPickRunTask(
                           async () => await CombatTaskFactoryProvider.GetFactory(taskParams.CombatStrategyPath).CreateTask(taskParams).Start(ct),
                           5);
                       return;
                   }
               }

           }
            
        }
        
        var fightSoloTask = CombatTaskFactoryProvider.GetFactory(taskParams.CombatStrategyPath).CreateTask(taskParams);
        await fightSoloTask.Start(ct);
    }

    internal static void ApplyCustomCtsFightFinishPolicy(AutoFightParam taskParams, ILogger logger)
    {
        if (Dispatcher.IsCustomCts)
        {
            logger.LogWarning("异步战斗任务，关闭打开队伍的战斗结束检测");
            taskParams.FightFinishDetectEnabled = false;
        }
    }

    private AutoFightParam GetFightAutoFightParam(AutoFightConfig? config)
    {
        AutoFightParam autoFightParam = new AutoFightParam(GetFightStrategy(config), config);
        return autoFightParam;
    }

    /// <summary>
    /// official-autofight-parallel-engine spec §4.3(E1)：以公版引擎执行地图追踪战斗。
    /// 仅注入公版 param 认识的字段（策略路径 + waypoint 超时）；茶包专属注入（RewardEndDetection、
    /// 怪物标签拾取调整、联机覆盖）不适用于公版——即"选公版即得公版行为"（已确认的降级 D1/点 A）。
    /// </summary>
    private async Task StartOfficialFight(CancellationToken ct, AutoFightOfficialConfig officialConfig, WaypointForTrack? waypointForTrack)
    {
        var (strategyPath, _) = BetterGenshinImpact.GameTask.AutoFightOfficial.AutoFightParam.ResolveStrategyPath(officialConfig.StrategyName);
        if (!File.Exists(strategyPath) && !Directory.Exists(strategyPath))
        {
            throw new Exception("战斗策略文件不存在");
        }

        var officialParam = new BetterGenshinImpact.GameTask.AutoFightOfficial.AutoFightParam(strategyPath, officialConfig);

        // waypoint 指定的战斗超时（数字）注入，与茶包路径共用 FightTimeoutResolver（公版 param 有 Timeout 字段）
        var officialWaypointTimeout = FightTimeoutResolver.ResolveWaypointTimeout(waypointForTrack?.Action, waypointForTrack?.ActionParams);
        if (officialWaypointTimeout.HasValue)
        {
            _logger.LogInformation("地图追踪设置战斗超时时间为 {Timeout} 秒", officialWaypointTimeout.Value);
            officialParam.Timeout = officialWaypointTimeout.Value;
        }

        var fightSoloTask = BetterGenshinImpact.GameTask.AutoFightOfficial.Factory.CombatTaskFactoryProvider
            .GetFactory(officialParam.CombatStrategyPath).CreateTask(officialParam);
        await fightSoloTask.Start(ct);
    }

    private string GetFightStrategy(AutoFightConfig config)
    {
        // 按文件存在性解析 .txt / .json 路径（支持 JSON 战斗策略）
        if (AutoFightParam.ComboStrategyName.Equals(config.StrategyName))
        {
            return config.StrategyName;
        }

        var path = AutoFightParam.ResolveStrategyPath(config.StrategyName);

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new Exception("战斗策略文件不存在");
        }

        return path;
    }

    private string GetFightStrategy()
    {
        return GetFightStrategy(TaskContext.Instance().Config.AutoFightConfig);
    }

    /// <summary>
    /// 将当前战斗点的奖励结束检测注入本次任务参数，不修改配置组或全局自动战斗配置。
    /// </summary>
    private void ApplyWaypointRewardEndDetection(AutoFightParam taskParams, WaypointForTrack? waypointForTrack)
    {
        var autoFight = waypointForTrack?.AutoFight;
        if (autoFight is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(autoFight.RewardType))
        {
            if (RewardEndDetectionConfig.TryCreate(autoFight.RewardType, autoFight.MoraValues, out var rewardEndDetection))
            {
                taskParams.RewardEndDetection = rewardEndDetection;
            }
            else
            {
                _logger.LogWarning("地图追踪点位的奖励结束检测参数无效：{RewardType}", autoFight.RewardType);
            }
        }
    }

}
