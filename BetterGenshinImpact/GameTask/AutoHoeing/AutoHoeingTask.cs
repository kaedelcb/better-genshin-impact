using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoHoeing.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun;
using BetterGenshinImpact.Shared.CooperativeRerun;
using System.Globalization;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.GameLoading;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Shell;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Execution;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.Core.Simulator.Extensions;


namespace BetterGenshinImpact.GameTask.AutoHoeing;

/// <summary>
/// 锄地一条龙 - BetterGI原生C#独立任务
/// 将JS脚本"锄地一条龙"的全部功能转写为原生任务
/// </summary>
public partial class AutoHoeingTask : ISoloTask
{
    public string Name => "锄地一条龙";

    private readonly ILogger<AutoHoeingTask> _logger = App.GetLogger<AutoHoeingTask>();
    private AutoHoeingConfig _config = null!;
    private CancellationToken _ct;

    /// <summary>
    /// 配置组传入的地图追踪配置（含队伍、战斗策略等），为null时使用默认配置
    /// </summary>
    private PathingPartyConfig? _partyConfig;
    private Mistletoe.Shared.RoomExecutionRules? _roomRules;
    internal string? RoomTaskIdentity { get; set; }

    /// <summary>
    /// 配置组传入的独立任务配置覆盖，为null时使用全局AutoHoeingConfig
    /// </summary>
    private readonly Dictionary<string, object?>? _settingsOverride;

    /// <summary>
    /// 配置组名称
    /// </summary>
    private readonly string? _groupName;

    // 数据目录（路线文件、怪物信息、运行记录等）
    private string _dataDir = "";

    // 服务
    private readonly MonsterInfoRepository _monsterRepo = new();
    private readonly CdManager _cdManager = new();
    private readonly MultiWorldProgressStore _multiWorldProgressStore = new();
    private bool _isInitialHost; // 初始组队时固定：本机是否为本场发起房主（hoeing-multiworld-host-restart-resume-round）
    private readonly RouteSelector _routeSelector = new();
    private readonly TimeRestrictionChecker _timeChecker = new();
    private readonly TemplatePickupService _pickupService = new();
    private readonly AnomalyDetector _anomalyDetector = new();
    private readonly DumperService _dumperService = new();
    private readonly BlacklistManager _blacklistManager = new();
    private readonly CookingService _cookingService = new();
    private RouteConsistencyChecker? _consistencyChecker;
    private CoordinatorClient? _coordinatorClientRef;
    private RouteExecutionEngine? _executionEngine;
    private MultiplayerCoordinator? _multiplayerCoordinator;
    private WorldStateMonitor? _worldStateMonitor;
    private bool _shouldSwitchFurina;
    
    private volatile bool _sessionTerminated;
    private string? _stopReason;
    private CancellationTokenSource? _linkedStopCts;

    // 基于经验判断停止锄地：本次结束是否由"全员达经验上限"触发（multiplayer-hoeing-exp-cap-stop）。
    // 仅此路径在退世界后额外传送七天神像（任务结束时可能停在怪堆/危险地形，去神像收尾更安全）；
    // 其它停止路径（超时/被踢/掉房/正常跑完）不触发，保持原行为。
    private volatile bool _expCapStopTriggered;
    private volatile bool _restrictionStopTriggered;

    // 基于经验判断停止锄地：保存最后一轮（被中断时）的统计信息，供 Start.finally 补输出"本轮锄地结束统计"格式日志。
    // 仅经验上限触发（_expCapStopTriggered）且确实进入过 ProcessRoutesByGroup（_expCapTotalRoutes > 0）时使用。
    private string? _expCapRoundPrefix;         // 最后一轮的 roundPrefix
    private int _expCapCompletedCount;           // 最后一轮的 completedCount
    private int _expCapSkippedCount;             // 最后一轮的 skippedCount
    private int _expCapTotalRoutes;              // 最后一轮的 groupRoutes.Count
    private DateTime _expCapGroupStartTime;      // 最后一轮的 groupStartTime

    // === 路线边界锚点（route-anchor）===
    // 会话内固定 effective mode：进入路线循环前一次性判定，运行中改配置不影响本会话。
    private RouteAnchorClient? _routeAnchor;
    private bool _routeAnchorEnabledThisSession;
    private string _routeAnchorPlanId = "";
    private int _routeAnchorLastBoundary = -1;
    private int _routeAnchorSkippedSnapshot;
    /// <summary>本轮路线总数（供边界判定纯函数使用；每轮初始化时写入）。</summary>
    private int _routeAnchorRouteCount;

    // === 联机锄地守护自动重开（hoeing-multiplayer-guard-auto-restart）===
    // 本次运行是否由守护重开产生（新实例置 true）。true 时结束后不再触发重开（次数上限 1，R3）。
    private bool _isGuardRestartRun;
    // 本次任务累计"计划应跑线路总数"与"已执行到的线路数"（跨组/跨多世界轮累加）。
    // 未执行数 = _guardPlannedRouteCount − _guardExecutedRouteCount（HoeingGuardDecisions.ComputeUnexecutedCount）。
    private int _guardPlannedRouteCount;
    private int _guardExecutedRouteCount;
    // 本次运行是否到达过"正常完成点"（hoeing-guard-false-restart-on-normal-close 防线 B）。
    // 仅在多世界"跑满全部轮次"一处置 true（由 RunMultiWorldAsync 的 allRoundsCompleted 严格把关）；
    // 中途异常（取消/掉线/会话终止 break/本轮初始化失败 break）均不置位。
    // 单世界路径刻意不置位——那条路径有多个"正常 return 但未跑完"的分支无法区分（见缺陷 2 注释），
    // 其正常完成由防线 A（未执行线路数为 0）识别。
    // 守护据此区分"正常收尾关房"与"房主掉线关房"——二者 _stopReason 文字相同，无法用文字判别。
    // volatile：赋值发生在任务线程，读取发生在 Start 尾部守护块，保证可见性。
    private volatile bool _completedNormally;

    // 本次任务开始时间（用于上限退出时输出总用时汇总）。在 Start() 入口设置。
    private DateTime _taskStartTime = DateTime.MinValue;

    // 联机组队是否达到"可开锄"状态。仅在 InitializeMultiplayerAsync 成功走到末尾时置 true；
    // 任何失败/降级路径（连不上服务器、加不进房间、拿不到房主 UID、房主未就绪超时、
    // 加入世界失败、等待组队超时、初始化异常）都会提前 return，标志保持 false。
    // RunTask 据此守卫：false 且非单人调试模式 → 不进入锄地，杜绝成员在自己世界单跑。
    private bool _multiplayerPartyReady;
    // 本次运行组队阶段是否失败（hoeing-multiplayer-party-fail-restart）。
    // 组队失败时尚未开锄，_guardPlannedRouteCount 恒为 0，未执行线路数为 0 会触发
    // HoeingGuardDecisions 防线 A 短路（误判为"全跑完了"）。组队失败路径由 MarkPartyFailed
    // 同时写入 _stopReason 并置本标志，Start 尾部守护块据此以 partyFailed 豁免防线 A，
    // 使组队失败也能触发重开。volatile：赋值发生在任务线程，读取发生在 Start 尾部守护块。
    // 注：多世界模式下防线 A 由 unexecutedZeroProvesComplete=false 整体关闭（防线 B 完工单权威），
    // 本豁免仅对单世界路径生效（hoeing-multiplayer-coordinated-abort-restart）。
    private volatile bool _partyFailed;

    // 收到/触发协同中止 → 守护强制重开（hoeing-multiplayer-coordinated-abort-restart）。
    // 由各中止 handler 与 4 个绕过 TriggerCoordinatedStop 的真异常点经 MarkCoordinatedRestartRequired 置位；
    // 守护块以 coordinatedRestartRequired 传入 HoeingGuardDecisions.ShouldRestart，跳过阈值与 stopReason 判空直接重开。
    private volatile bool _coordinatedRestartRequired;
    // 主执行已返回（收尾期），被动中止信号不再强制重开（hoeing-multiplayer-coordinated-abort-restart）。
    // 正常收尾阶段成员逐一退世界必然产生 Offline/RoomClosed 信号，若不门控会把每场正常收尾变成误重开。
    private volatile bool _mainExecutionReturned;
    // 真正进入了多世界轮次循环（playerOrder 非空）才为 true。playerOrder==0 的"仅执行第1轮"降级路径
    // 语义等同单世界（无防线 B 完工单置位点），守护块据此保留防线 A（hoeing-multiplayer-coordinated-abort-restart）。
    private volatile bool _multiWorldRoundLoopEngaged;

    // hoeing-multiplayer-sync-execution-params §C2 通道 C：成员回填时暂存被覆盖的全局
    // PickDropsAfterFightSeconds 原值，finally（§C4）恢复，保证单机 ScanPickTask 零感知。
    // 用 ??= 只在首次回填记录，多世界多次回填不覆盖真正原值。
    private int? _savedGlobalPickDropsAfterFightSeconds;
    
    private bool _teamAlreadySwitched = false;
    private bool _worldPermissionSet = false;
    // 开锄前换武器仅首轮执行一次的标志（hoeing-multiplayer-preswitch-weapon）。
    // 注意：绝不在多世界轮换重置点（_teamAlreadySwitched = false 处）一起重置，保证仅首轮换武器一次。
    private bool _preSwitchWeaponDone = false;
    // 解析后的两行换武器配置（来自配置组 settings['preSwitchWeaponRows']），ApplyPreSwitchWeaponRowsOverride 内填充。
    private List<Multiplayer.PreSwitchWeaponRow> _preSwitchWeaponRows = new();
    // 解析后的按线路切角色映射（来自配置组 settings['perRouteSwitchRoles']），ApplyPerRouteSwitchRolesOverride 内填充。
    private Dictionary<string, Multiplayer.RouteRoleEntry> _perRouteSwitchRoles = new();
    // 按线路切角色 Provider（封装 RouteId 推导 + Hook 构造），注入 RouteExecutionEngine。
    private Multiplayer.PerRouteSwitchRolesProvider? _perRouteSwitchProvider;

    /// <summary>
    /// 隐藏服务器地址的前半部分（隐私保护）
    /// </summary>
    private static string MaskServerUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return url ?? "";
        try
        {
            // 例如 http://121.4.78.52:8080/hub -> http://***:****/***
            var uri = new Uri(url);
            var maskedPath = string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/" ? "" : "/***";
            return $"{uri.Scheme}://***:****{maskedPath}";
        }
        catch
        {
            return url;
        }
    }

    /// <summary>
    /// route-variant-sync-by-logical-id spec / R14：对单条计划路线执行
    /// LogicalRouteId 加载 + 变体偏好查询 + 必要时切换文件 + fallback 处理。
    /// 返回 (实际加载的 PathingTask, schemaItem)。
    /// schemaItem.LogicalRouteId 为空字符串时表示老路径，调用方不应纳入 R6 上报比较。
    /// </summary>
    private (PathingTask? actualTask, RouteVariantSchemaItem schemaItem) ResolveAndLoadActualVariant(
        string hostFileName, string hostFullPath, string pathingDir)
    {
        PathingTask? loaded;
        try
        {
            loaded = PathingTask.BuildFromFilePath(hostFullPath);
        }
        catch (InvalidRouteException ex)
        {
            // 代表文件本身就坏（重复 SyncPointId）→ 让调用方拿到 null 后跳过/报错
            _logger.LogError(ex, "[变体] 代表路线 {Host} 加载失败（InvalidRouteException）", hostFileName);
            return (null, new RouteVariantSchemaItem { ActualVariantFileName = hostFileName });
        }
        catch (Exception ex)
        {
            // hoeing-variant-route-empty-json-crash-and-discovery-fix / EB-A：
            // 空文件 / 不含合法 JSON token / 反序列化失败（如历史遗留的占位 JSON）
            // 会让 STJ 抛 JsonException。此处兜底跳过该路线（返回 null）、
            // 由调用方剔除出执行/上报列表并继续其余路线，不终止整个一条龙任务。
            _logger.LogWarning(ex, "[变体] 代表路线 {Host} 加载失败（空/损坏 JSON），跳过该路线", hostFileName);
            return (null, new RouteVariantSchemaItem { ActualVariantFileName = hostFileName });
        }
        if (loaded == null)
        {
            return (null, new RouteVariantSchemaItem { ActualVariantFileName = hostFileName });
        }

        // route-variant-sync-by-logical-id spec / §15.5：文件夹式变体派生身份。
        // 代表文件所在变体文件夹 → 基名（= 配对键 = syncId 命名空间）；其总文件夹名 → 偏好 key。
        var repFolder = RouteVariantNaming.TryGetVariantFolder(hostFullPath);
        var baseName = repFolder == null ? null : RouteVariantNaming.StripBaseName(hostFileName, repFolder);
        var topFolderName = RouteVariantNaming.TryGetTopFolderName(hostFullPath);

        // 老路径（非变体布局）OR 单机模式 → 直接返回，不进入替换分支（R15.4）
        if (string.IsNullOrEmpty(baseName) || _multiplayerCoordinator == null)
        {
            return (loaded, BuildSchemaItem(loaded, loaded.FileName));
        }

        // 加载后强制进手动同步模式：syncId 命名空间 = 基名（即使没替换，代表也得进手动模式才能跨变体对齐）
        loaded.LogicalRouteId = baseName;

        // topDir = 变体子文件夹的父目录（总线路文件夹，如 传奇）
        var topDir = Path.GetDirectoryName(Path.GetDirectoryName(hostFullPath)) ?? pathingDir;
        var scan = RouteVariantScanner.ScanVariants(topDir, forceRefresh: false);
        var prefs = _config.VariantPreferences ?? new Dictionary<string, string>();

        var result = RouteVariantResolver.Resolve(
            representativeFileName: hostFileName,
            representativeAbsolutePath: hostFullPath,
            baseName: baseName,
            topFolderName: topFolderName,
            variantPreferences: prefs,
            scanByBaseName: scan);

        if (result.Reason != RouteVariantResolver.FallbackReason.None)
        {
            _logger.LogWarning("[变体] 偏好不可用，回退到代表 {Host}（原因: {Reason}, 总文件夹={Top}, 基名={Base}）",
                hostFileName, result.Reason, topFolderName, baseName);
        }

        PathingTask actualTask = loaded;
        if (!string.Equals(result.ActualAbsolutePath, hostFullPath, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var reloaded = PathingTask.BuildFromFilePath(result.ActualAbsolutePath);
                if (reloaded == null)
                {
                    _logger.LogWarning("[变体] 偏好文件 {Pref} 加载返回 null，回退到代表 {Host}",
                        result.ActualFileName, hostFileName);
                    actualTask = loaded;
                }
                else
                {
                    // 偏好变体同样强制进手动模式，命名空间 = 同一基名（保证与代表/其他变体对齐）
                    reloaded.LogicalRouteId = baseName;
                    actualTask = reloaded;
                }
            }
            catch (InvalidRouteException ex)
            {
                _logger.LogWarning(ex, "[变体] 偏好文件 {Pref} 加载抛 InvalidRouteException，回退到代表 {Host}",
                    result.ActualFileName, hostFileName);
                actualTask = loaded;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[变体] 偏好文件 {Pref} 加载失败（FilePreferenceUnreadable），回退到代表 {Host}",
                    result.ActualFileName, hostFileName);
                actualTask = loaded;
            }
        }

        _logger.LogInformation("[变体] 实际执行 {Actual}（代表={Host}, 基名={Base}）",
            actualTask.FileName, hostFileName, baseName);

        return (actualTask, BuildSchemaItem(actualTask, actualTask.FileName));
    }

    /// <summary>
    /// 从加载完成的 PathingTask 提取 SyncPointList + TeleportSyncPointSequence 用于 R6 上报。
    /// 段切分必须与 PathExecutor.ConvertWaypointsForTrack 完全一致
    /// （teleport 遇到且当前段非空时起新段、第一个若是 teleport 则为段0 wpIdx0）。
    /// </summary>
    private static RouteVariantSchemaItem BuildSchemaItem(PathingTask task, string actualFileName)
    {
        var item = new RouteVariantSchemaItem
        {
            LogicalRouteId = task.LogicalRouteId ?? string.Empty,
            ActualVariantFileName = actualFileName,
            SyncPointList = new List<string>(),
            TeleportSyncPointSequence = new List<int[]>()
        };
        if (string.IsNullOrEmpty(task.LogicalRouteId)) return item;

        // 复刻 ConvertWaypointsForTrack 的段切分
        var segments = new List<List<Waypoint>>();
        var temp = new List<Waypoint>();
        foreach (var wp in task.Positions)
        {
            if (wp.Type == "teleport" && temp.Count > 0)
            {
                segments.Add(temp);
                temp = new List<Waypoint>();
            }
            temp.Add(wp);
        }
        segments.Add(temp);

        for (int listIdx = 0; listIdx < segments.Count; listIdx++)
        {
            var seg = segments[listIdx];
            for (int wpIdx = 0; wpIdx < seg.Count; wpIdx++)
            {
                var wp = seg[wpIdx];
                if (!string.IsNullOrEmpty(wp.SyncPointId))
                {
                    item.SyncPointList.Add(wp.SyncPointId);
                }
                if (wp.Type == "teleport")
                {
                    item.TeleportSyncPointSequence.Add(new[] { listIdx, wpIdx });
                }
            }
        }
        return item;
    }

    /// <summary>
    /// 把 KazuhaSyncWaitSeconds 钳到合法范围 [0, 30]。纯函数，PBT 友好。
    /// </summary>
    private static int ClampSyncWait(int value) => Math.Clamp(value, 0, 30);

    /// <summary>
    /// 把 KazuhaSyncTimeoutSeconds 钳到合法范围 [5, 120]。纯函数，PBT 友好。
    /// </summary>
    private static int ClampSyncTimeout(int value) => Math.Clamp(value, 5, 120);

    /// <summary>
    /// 把 KazuhaWaitSkillCdSeconds 钳到合法范围 [3, 10]。纯函数，PBT 友好。
    /// </summary>
    private static int ClampWaitCd(int value) => Math.Clamp(value, 3, 10);

    /// <summary>
    /// 把 KazuhaSecondApproachMaxSteps 钳到合法范围 [1, 30]。纯函数，PBT 友好。
    /// multiplayer-kazuha-collect-point-broadcast: 二段精接近步数上限，每步约 80ms。
    /// </summary>
    private static int ClampSecondApproachMaxSteps(int value) => Math.Clamp(value, 1, 30);

    /// <summary>
    /// 客户端识别本地联机队伍是否含万叶，含则向服务端声明候选身份（kazuha-player-auto-detection）。
    /// 调用时机：
    ///   1. 房主路径：联机队伍切换完成（MultiplayerPartyName/MultiplayerStartAvatarName）后、第一条路线开锄前
    ///   2. 成员路径：JoinHostWorldAsync 完成后、第一条路线开锄前
    ///   3. 多世界第 N 轮：新房间 SetRoomConfigAsync 完成后再次调用
    /// 失败静默：识别失败/SignalR 失败仅 LogWarning 不阻塞主任务。
    /// </summary>
    private async Task DeclareKazuhaCapabilityIfPresentAsync(CancellationToken ct)
    {
        // 守卫语义：声明能否进行只取决于联机连接状态，不再依赖 _multiplayerCoordinator 是否已构造
        // kazuha-declare-after-team-switch: 删除原 if (_multiplayerCoordinator == null) return; 这一行
        if (!_config.MultiplayerEnabled) return;       // 单机路径不感知
        if (!_config.EnableKazuhaSync) return;          // 用户未开启同步不声明

        var client = _coordinatorClientRef;
        if (client == null || !client.IsConnected) return;  // SignalR 未就绪不声明

        // kazuha-declare-multi-recognition-vote:
        // 把"信一次识别"升级为"3 次完整识别 + 严格多数表决"，拦截单次识别抖动导致的假阳性。
        const int sampleCount = 3; // Sample_Count，硬编码 3（不做配置项）
        var votes = new List<bool>(sampleCount);

        for (var i = 0; i < sampleCount; i++)
        {
            BetterGenshinImpact.GameTask.AutoFight.Model.CombatScenes? combatScenes;
            try
            {
                // 3 次均 forceRefresh: true（每次回主界面重新识别，最大化去抖）
                combatScenes = await RunnerContext.Instance.GetCombatScenes(ct, forceRefresh: true);
            }
            catch (OperationCanceledException)
            {
                // Requirement 4：取消必须透传，绝不降级为 false 票、绝不声明
                throw;
            }
            catch (Exception ex)
            {
                // 非取消异常：沿用现有"静默兜底"语义，但降级为该次记 false 票后继续，而非整体 return
                _logger.LogWarning(ex, "[联机][聚物] 第 {Index}/{Total} 次识别队伍场景失败，记为不含万叶一票", i + 1, sampleCount);
                votes.Add(false);
                continue;
            }

            if (combatScenes == null)
            {
                // Requirement 1.3：识别返回 null 记 false 票（保守），保留原"CombatScenes 不可用"日志
                _logger.LogInformation("[联机][聚物] 第 {Index}/{Total} 次 CombatScenes 不可用，记为不含万叶一票", i + 1, sampleCount);
                votes.Add(false);
                continue;
            }

            votes.Add(combatScenes.SelectAvatar("枫原万叶") != null);
        }

        var hasKazuha = KazuhaTeamDetectionDecisions.ShouldDeclareKazuha(votes);

        // 票型诊断日志（事后排查抖动用）
        _logger.LogInformation(
            "[联机][聚物] 万叶识别表决: 票型={Votes} 结论={Result}",
            string.Join(",", votes.Select(v => v ? "T" : "F")),
            hasKazuha ? "含" : "不含");

        if (hasKazuha)
        {
            await client.DeclareKazuhaCapabilityAsync();
            _logger.LogInformation("[联机][聚物] 本地联机队伍含万叶，已向服务端声明候选身份");
        }
        else
        {
            _logger.LogInformation("[联机][聚物] 本地联机队伍不含万叶，跳过声明");
        }
    }

    /// <summary>
    /// 保证 KazuhaWaitSkillCdSeconds &lt; KazuhaSyncTimeoutSeconds 的派生约束。
    /// 当违例时把 KazuhaSyncTimeoutSeconds 提升为 KazuhaWaitSkillCdSeconds + 5。
    /// </summary>
    private static void NormalizeKazuhaTimeoutOrder(AutoHoeingConfig config)
    {
        if (config.KazuhaWaitSkillCdSeconds >= config.KazuhaSyncTimeoutSeconds)
        {
            config.KazuhaSyncTimeoutSeconds = config.KazuhaWaitSkillCdSeconds + 5;
        }
    }

    /// <summary>
    /// 多世界模式下，保存第一任房主的配置，后续轮次都使用这个配置
    /// </summary>
    private RoomConfig? _firstHostConfig;
    
    public static volatile bool SkipPartyWait = false; // 房主点击"立即开始"时设为 true
    public static volatile bool IsWaitingForParty = false; // 是否正在等待组队（进入F2页面）

    public AutoHoeingTask(PathingPartyConfig? partyConfig = null, Dictionary<string, object?>? settings = null, string? groupName = null)
    {
        _partyConfig = partyConfig;
        _settingsOverride = settings;
        _groupName = groupName;
    }

    internal async Task HandleWorldExitConfirmedAsync(bool isHost, string reason)
    {
        // 换世界期间子协调器可以为空；取消还可能同步触发清理，须在取消前捕获。
        var coordinator = _multiplayerCoordinator;
        _stopReason = reason;
        MarkCoordinatedRestartRequired();
        if (!isHost) _sessionTerminated = true;
        try { _linkedStopCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch { }
        if (coordinator != null)
            await coordinator.TriggerCoordinatedStop(isHost, reason);
    }

    public async Task Start(CancellationToken ct)
    {
        var coordinated = CoordinatedHoeingScope.Current;
        using var attempt = coordinated?.BeginNative();
        var root = ExecutionScope.Current;
        var runtimeService = coordinated != null && _pot == null ? App.GetService<GameRuntimeService>() : null;
        var runtime = runtimeService?.Current;
        GameRuntime? exited = null;
        void OnGameExit(GameRuntime lost)
        {
            if (!ReferenceEquals(lost, runtime) || root?.IsCurrentOwner != true || ct.IsCancellationRequested
                || _config is not { MultiplayerEnabled: true, SoloDebugMode: false }
                || _completedNormally || _mainExecutionReturned || _expCapStopTriggered || _restrictionStopTriggered)
                return;
            Volatile.Write(ref exited, lost);
            coordinated!.BeginGameRecovery();
        }

        if (runtime?.Kind == GameRuntimeKind.Win32Window) runtimeService!.UnexpectedGameExit += OnGameExit;
        try
        {
            await StartCore(ct, attempt);
            if (attempt != null) ct.ThrowIfCancellationRequested();
            attempt?.Complete();
        }
        catch (Exception) when (Volatile.Read(ref exited) is { } && ct.IsCancellationRequested)
        {
            // 旧路线和房间已经收尾。只恢复本机游戏，越过原线路令牌时仍受同一个根流程的停止约束。
            attempt?.Cancel();
            await RecoverExitedGameAsync(runtimeService!, exited!, root!, coordinated!);
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException)
        {
            attempt?.Cancel();
            throw;
        }
        catch
        {
            attempt?.Fail();
            throw;
        }
        finally
        {
            if (runtime?.Kind == GameRuntimeKind.Win32Window) runtimeService!.UnexpectedGameExit -= OnGameExit;
        }
    }

    private async Task RecoverExitedGameAsync(GameRuntimeService service, GameRuntime exited, ExecutionScope root,
        CoordinatedHoeingScope coordinated)
    {
        var exitVersion = Interlocked.Read(ref exited.UnexpectedExitVersion);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(root.Token);
            budget.CancelAfter(TimeSpan.FromMinutes(5));
            void Verify()
            {
                root.ThrowIfStopped();
                budget.Token.ThrowIfCancellationRequested();
                if (service.StopVersion != exitVersion)
                    throw new OperationCanceledException("游戏恢复期间运行环境已停止");
            }

            Verify();
            _logger.LogWarning("[联机] 本机游戏在锄地期间退出，正在重新启动并等待就绪（最长5分钟）");
            await ScriptService.WaitColdStartedGameReadyAsync(service, budget.Token, exited, Verify);
            Verify();
            var recovered = service.Current;
            coordinated.RecoveredGameIsReady = () => service.StopVersion == exitVersion
                && ReferenceEquals(service.Current, recovered) && recovered?.Window.IsAlive == true;
            _logger.LogInformation("[联机] 本机游戏已就绪，交回现有全队重开流程");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && root.Token.IsCancellationRequested)
                _logger.LogInformation("[联机] 上层任务已请求停止，本机结束游戏恢复");
            else
                _logger.LogWarning(ex, "[联机] 本机游戏未能恢复到就绪状态，本次锄地结束。原因：{Reason}", ex.Message);
        }
    }

    private async Task StartCore(CancellationToken ct,
        BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.NativeAttempt? attempt)
    {
        Exception? executionFailure = null;
        bool? stopWorldOwner = null;
        var teamManaged = BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive;
        _taskStartTime = DateTime.Now;
        _ct = ct;
        _config = TaskContext.Instance().Config.AutoHoeingConfig;

        // 如果有配置组传入的覆盖配置，在全局配置的深拷贝上应用，避免污染全局状态
        if (_settingsOverride != null && _settingsOverride.Count > 0)
        {
            var json = JsonSerializer.Serialize(_config);
            _config = JsonSerializer.Deserialize<AutoHoeingConfig>(json) ?? _config;

            // 重置所有可能被其他配置组污染的字段为默认值
            // 这些字段若配置组 settings 里有显式配置，ApplySettingsOverride 会覆盖；
            // 若没有配置，则保持干净的默认值，不受上一次执行的残留影响
            _config.MultiplayerEnabled = false;
            _config.DebugMode = false;
            _config.StartRouteIndex = 0;
            _config.RouteFilterKeywords = "";
            _config.SyncPointMinDistance = 30.0;
            _config.EnableKazuhaSync = false;
            _config.MultiplayerUseFixedFightStrategy = true;  // 默认 ON（保持现有固定策略行为）
            _config.KazuhaSyncWaitSeconds = 1;
            _config.KazuhaSyncTimeoutSeconds = 20;
            _config.KazuhaWaitSkillCdSeconds = 5;
            _config.KazuhaSecondApproachMaxSteps = 6;
            _config.MultiWorldEnabled = false;
            _config.MultiWorldCount = 2;
            _config.FightExtraWaitSeconds = 60;
            _config.RejoinMaxWaitSeconds = 300;

            // === 集体卡死监测重置（multiplayer-mutual-wait-collective-skip §3.10）===
            _config.EnableMutualWaitCollectiveSkip = true;
            _config.MutualWaitMinWaitersRatio = 0.5;
            _config.MutualWaitStableSeconds = 30;
            _config.MaxConsecutiveCollectiveSkips = 3;

            // === 快速同步点抢报重置（multiplayer-fast-sync-host-controlled spec FR4）===
            _config.FastSyncPointEnabled = false;
            _config.FastSyncPathingDistance = 10.0;
            _config.FastSyncTeleportLoadingDelayMs = 0;

            // === 共享战斗配额结束同步重置（multiplayer-shared-fight-end-quorum-sync spec）===
            _config.SharedFightEndQuorumEnabled = false;
            _config.SharedFightEndQuorumRatio = 0.5;

            // === 基于经验判断停止锄地重置（multiplayer-hoeing-exp-cap-stop）===
            _config.EnableExpCapStop = false;
            _config.EnablePickupStop = false;
            _config.ExpCapDetectAllExp = false;

            // === 守护模式重置（hoeing-multiplayer-guard-auto-restart）默认开启===
            _config.HoeingGuardMode = true;
            _config.GuardUnexecutedRouteThreshold = 3;
            _config.AutoUpdateRoutes = true;

            // === 单人调试模式重置（hoeing-multiplayer-solo-debug-mode，纯本地）===
            _config.SoloDebugMode = false;

            // === 按周期吃食物重置（multiplayer-hoeing-auto-eat-food-by-period，纯本地）===
            _config.MedicineFoodSlot1 = 1;
            _config.MedicineFoodSlot2 = 2;
            _config.MedicineFoodSlot3 = 3;
            _config.MedicineFoodSlot4 = 4;
            _config.MedicineFoodPeriod1 = 0;
            _config.MedicineFoodPeriod2 = 0;
            _config.MedicineFoodPeriod3 = 0;
            _config.MedicineFoodPeriod4 = 0;
            _config.MedicineFoodRouteKeywords1 = "";
            _config.MedicineFoodRouteKeywords2 = "";
            _config.MedicineFoodRouteKeywords3 = "";
            _config.MedicineFoodRouteKeywords4 = "";
            // 线路重试模式（hoeing-multiplayer-route-retry-mode spec，纯本地）
            _config.RouteRetryModeKeywords = "";

            ApplySettingsOverride();
            if (CoordinatedHoeingScope.Current?.ExpectedParticipantUids is { Count: > 0 } participants)
                _config.ExpectedPlayerCount = participants.Count;
        }

        var rules = _pot == null ? CoordinatedHoeingScope.Current?.RoomRules
            : Service.ExternalInterface.RoomExecutionSettings.ReadRules(_pot.Round.ExecutionRulesJson, _pot.Plan == null ? "pot" : "chuansan");
        _roomRules = rules is { Values.Count: > 0 } && _config.MultiplayerEnabled ? rules : null;
        if (rules != null && (_config.MultiplayerEnabled || _pot?.IsSolo == true))
        {
            if (ReferenceEquals(_config, TaskContext.Instance().Config.AutoHoeingConfig))
                _config = JsonSerializer.Deserialize<AutoHoeingConfig>(JsonSerializer.Serialize(_config))!;
            if (_pot?.Plan != null && _partyConfig == null) _partyConfig = PathingPartyConfig.BuildDefault().CloneForSoloTask();
            var member = _pot?.Round.ExecutionEnvironmentUid ?? _config.PlayerUid;
            if (_pot?.IsStandby != true && (_pot != null && !_pot.IsMain || !string.IsNullOrEmpty(_groupName) && RoomTaskIdentity != null) && !string.IsNullOrWhiteSpace(member))
            {
                var personal = Service.ExternalInterface.RoomExecutionSettings.ReadPersonal(Global.UserRoot, rules.Registration,
                    member, rules.RoomType, _groupName, RoomTaskIdentity);
                if (_pot != null && _partyConfig == null && personal.Values.Count > 0)
                    _partyConfig = PathingPartyConfig.BuildDefault().CloneForSoloTask();
                Service.ExternalInterface.RoomExecutionSettings.ApplyPersonal(personal, _config, _partyConfig);
            }
        }
        if (_roomRules != null)
        {
            if (_partyConfig != null)
            {
                var json = JsonSerializer.Serialize(_partyConfig, Service.ConfigService.JsonOptions);
                _partyConfig = JsonSerializer.Deserialize<PathingPartyConfig>(json, Service.ConfigService.JsonOptions)!.CloneForSoloTask();
            }
            Service.ExternalInterface.RoomExecutionSettings.ApplyRules(_roomRules, _config, _partyConfig);
            _logger.LogInformation("[联机] 已采用本轮房间设置版本 {Revision}", _roomRules.Revision);
        }
        if (_pot != null)
        {
            _config.HoeingGuardMode = false;
            _config.CurrentRoomCode = "";
            RequirePotIdentity();
        }
        // Only the final configuration used by this invocation can prove a multiplayer success.
        attempt?.SetMultiplayerMode(_config.MultiplayerEnabled);
        _hostWorldRoom = _standbyOnly;
        if (_standbyOnly) RequireStandbyConfiguration();
        bool? savedAutoFetchDispatch = _partyConfig?.DisableAutoFetchDispatch;

        // 数据目录：使用JS脚本原有的pathing目录
        _dataDir = Path.Combine(Global.UserRoot, "JsScript", "AutoHoeingOneDragon");

        // 缺必要资源必须失败；用户停止或失去执行归属优先于资源判断。
        // 罐子待机房主仅需受管线路、账号 CD 和内置组队识别，不依赖 JS 跑线模板。
        if (_pot?.IsStandby != true)
            HoeingMissingResourceBoundary.RequireScriptDirectory(_dataDir, ct,
                static () => BetterGenshinImpact.Service.Execution.ExecutionScope.Current?.ThrowIfStopped(),
                requirePathing: !_config.MultiplayerEnabled && _pot == null);

        if (!string.IsNullOrEmpty(_groupName))
        {
            _logger.LogInformation("锄地一条龙任务启动 [配置组: {Group}]，数据目录: {Dir}", _groupName, _dataDir);
        }
        else
        {
            _logger.LogInformation("锄地一条龙任务启动，数据目录: {Dir}", _dataDir);
        }

        // 查询当前任务直接读取这份实际配置；配置引用跟随本次执行，包含收尾阶段。
        using var currentHoeing = BetterGenshinImpact.Service.Execution.ExecutionScope.Current?.UseHoeingConfig(_config);
        if (rules != null)
        {
            var batch = CoordinatedHoeingScope.Current?.BatchId ?? _pot?.Round.RoundId;
            var participants = CoordinatedHoeingScope.Current?.ExpectedParticipantUids?.ToArray() ?? _pot?.Round.MemberNames.Keys.ToArray() ?? [];
            ExecutionScope.Current?.SetRoomSettingsView(() => new Dictionary<string, string>
            {
                ["registration"] = rules.Registration, ["uid"] = _pot?.Round.ExecutionEnvironmentUid ?? _config.PlayerUid, ["group"] = _groupName ?? "",
                ["本轮版本"] = rules.Revision, ["批次"] = batch ?? "待确认", ["实际参与者"] = string.Join("、", participants),
                ["预期人数"] = _config.ExpectedPlayerCount.ToString(), ["线路包"] = _routePackageId, ["本地线路回退"] = _roomUsesLocalRoutes ? "是" : "否",
                ["当前线路"] = _config.SelectedBuiltinRoute, ["集合点距离"] = _config.SyncPointMinDistance.ToString(),
                ["联机战斗超时（秒）"] = _config.FightTimeoutSeconds.ToString(), ["万叶精接近步数"] = _config.KazuhaSecondApproachMaxSteps.ToString(),
                ["回血时机"] = (_partyConfig?.RecoverTiming ?? TaskContext.Instance().Config.PathingConditionConfig.RecoverTiming) switch
                {
                    RecoverTiming.OnlyTeleport => "仅传送点", RecoverTiming.Never => "不回复", _ => "任何路径点"
                }
            });
        }
        try
        {
            // 清空联机锄地队伍识别稳定性缓冲（每次任务启动重置一次）
            // 详见 .kiro/specs/combat-scenes-recognition-stability-buffer/design.md §2.3
            BetterGenshinImpact.GameTask.AutoFight.AutoFightTask.ResetRecognitionStabilityBuffer();

            // 成员先取得房主配置，以免在房主关闭更新时提前下载 current。
            if ((_config.MultiplayerEnabled || _pot != null) && _config.MultiplayerRole != "member")
                await RunAutoUpdateRoutesAsync();

            await RunTask();
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested || _ct.IsCancellationRequested || _restrictionStopTriggered || _expCapStopTriggered)
                _logger.LogInformation("锄地一条龙任务被取消，正在收尾。原因：{Reason}",
                    ct.IsCancellationRequested ? "上层任务已请求停止" : _stopReason ?? "本机收到停止信号");
            else
                _logger.LogWarning(ex, "锄地一条龙任务被取消，当前操作中断，正在收尾。详情：{Reason}", ex.Message);
        }
        catch (Exception ex)
        {
            executionFailure = ex;
            if (ex is HoeingStartupException) MarkPartyFailed(ex.Message);
            else if (_hostWorldRoom) _stopReason ??= ex.Message;
            _logger.LogError(ex, "锄地一条龙任务异常终止，正在收尾。原因：{Reason}", ex.Message);
        }
        finally
        {
            if (_worldPlanAdmission != null && !_completedNormally && !_mainExecutionReturned)
            {
                using var planCleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await _coordinatorClientRef!.AbortWorldPlanAsync(_worldPlanAdmission, planCleanup.Token); }
                catch (Exception ex) { _logger.LogDebug(ex, "[续开重跑] 终止原计划上报失败"); }
            }

            // 所有线路读取/执行都已停止，才允许其它进程更新整包。
            await _routePackagePreparation.WaitAsync();
            try
            {
                _routePackageTaskEnded = true;
                if (_routePackageLease != null) await _routePackageLease.DisposeAsync();
                _routePackageLease = null;
            }
            finally { _routePackagePreparation.Release(); }

            // 清除全局联机锄地进度信号
            AutoHoeingProgress.Clear();

            // 通道 C 恢复（hoeing-multiplayer-sync-execution-params §C4）：还原成员回填时覆盖的
            // 全局 PickDropsAfterFightSeconds，保证单机 ScanPickTask 后续读到原值。无条件恢复（HasValue 守护）。
            if (_savedGlobalPickDropsAfterFightSeconds.HasValue)
            {
                TaskContext.Instance().Config.AutoFightConfig.PickDropsAfterFightSeconds = _savedGlobalPickDropsAfterFightSeconds.Value;
                _savedGlobalPickDropsAfterFightSeconds = null;
            }
            // 清除联机战斗超时覆盖值
            PathingConditionConfig.MultiplayerFightTimeoutOverride = null;
            // multiplayer-hoeing-selectable-fight-strategy §C5: 复位战斗策略开关静态信号为默认 true（保持现有固定行为）
            PathingConditionConfig.MultiplayerUseFixedFightStrategyOverride = true;
            PathExecutor.CurrentWorldStateMonitor = null;
            PathExecutor.CurrentMultiplayerCoordinator = null;
            // 第2层（hoeing-multiplayer-otherworld-teammate-avatar-misrecognition-fix）：
            // 成对清空 provider，确保单机/下次任务零残留。
            PathingConditionConfig.AuthoritativePlayerCountProvider = null;

            // 当前轮世界主人可能不是初始配置标记的房主。
            stopWorldOwner = _multiplayerCoordinator?.IsHost ?? _coordinatorClientRef?.IsHost;
            if (_hostWorldRoom && _coordinatorClientRef != null && !_completedNormally && stopWorldOwner == false)
            {
                // Explicit leave wakes the still-assembled peers even after local cancellation.
                try { await _coordinatorClientRef.LeaveRoomAsync(); }
                catch (Exception ex) { _logger.LogDebug(ex, "[借世界] 未确认成员离房，等待服务端连接清退"); }
            }
            if (_multiplayerCoordinator?.IsHost == true || stopWorldOwner == true && _coordinatorClientRef?.NegotiatesPlayerStandby == true)
            {
                try { await _coordinatorClientRef!.CloseRoomAsync(); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[联机] 房主收尾时未能确认关闭房间，本机继续清理。原因：{Reason}", ex.Message);
                }
            }

            // 停止世界状态监测（需求 2）
            if (_worldStateMonitor != null)
            {
                await _worldStateMonitor.StopAsync();
                _worldStateMonitor = null;
            }

            // 先 dispose coordinator（取消事件订阅），再 dispose linkedStopCts
            // 避免 dispose 后 RoomClosed 事件触发 TriggerCoordinatedStop 时 Cancel 已 dispose 的 CTS
            if (_multiplayerCoordinator != null)
            {
                await _multiplayerCoordinator.DisposeAsync();
                
                // 路线边界锚点：先尽力通知服务端取消（否则其余成员要等满锚点超时才会停），再释放订阅
                if (_routeAnchorEnabledThisSession && _routeAnchor != null)
                {
                    using var anchorTeardown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try { await _routeAnchor.CancelAsync("task-teardown", anchorTeardown.Token); }
                    catch (Exception __anchorCancelEx)
                    {
                        _logger.LogDebug(__anchorCancelEx, "[联机][锚点] 收尾取消失败（已忽略）");
                    }
                }
                // 路线边界锚点：同一纪律——订阅挂在 CoordinatorClient 上，不释放会逐轮累积
                _routeAnchor?.Dispose();
                _routeAnchor = null;
                _routeAnchorEnabledThisSession = false;
                _routeAnchorLastBoundary = -1;
                _routeAnchorSkippedSnapshot = 0;
                _multiplayerCoordinator = null;
            }

            if (_linkedStopCts != null)
            {
                _linkedStopCts.Dispose();
                _linkedStopCts = null;
            }
            // 多世界模式下 _coordinatorClientRef 由 RunTask 管理，这里只做兜底清理
            if (_coordinatorClientRef != null)
            {
                await _coordinatorClientRef.DisposeAsync();
                _coordinatorClientRef = null;
            }

            if (_hostWorldRoom && savedAutoFetchDispatch.HasValue && _partyConfig != null)
                _partyConfig.DisableAutoFetchDispatch = savedAutoFetchDispatch.Value;
            if (_hostWorldRoom) _config.CurrentRoomCode = "";

            // 挂机房主清理只关闭服务端房间，不触发回城或神像传送输入。
            // 联机中断时通知用户并退出世界
            if (_pot == null && executionFailure is not GameResourceUpdateTimeoutException
                && !(_standbyOnly && stopWorldOwner == true) && !string.IsNullOrEmpty(_stopReason)
                && _config.MultiplayerEnabled && !ct.IsCancellationRequested)
            {
                // 房主和成员都退出联机世界回到单人世界
                try
                {
                    _logger.LogInformation("[联机] ===== 联机锄地退出（原因: {Reason}）=====", _stopReason);
                    _logger.LogInformation("[联机] 本机正在退出游戏内的多人世界");
                    // 使用 60 秒超时，给 LeaveWorldAsync 的 5 次重试留出充足时间。
                    // 每次重试约需 25-30 秒（回主界面 10s + 开F2 + 弹窗 8s + 等待加载 10s + 复核 1.5s），
                    // 60 秒足够 2 次完整重试。15 秒太紧，一次弹窗处理稍慢就超时，后续重试全浪费。
                    using var leaveWorldCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    leaveWorldCts.CancelAfter(TimeSpan.FromSeconds(60));
                    var autoParty = new AutoPartyTask();
                    var left = await autoParty.LeaveWorldAsync(leaveWorldCts.Token);
                    if (!left)
                        _logger.LogWarning("[联机] 退出世界未确认成功");

                    // === 基于经验判断停止锄地：仅此路径退世界后额外传送七天神像（multiplayer-hoeing-exp-cap-stop）===
                    // 任务在此结束时角色可能停在怪堆/危险地形，回到自己世界后传送到最近七天神像收尾更安全。
                    // 仅 _expCapStopTriggered 时执行；超时/被踢/掉房/正常跑完等其它停止路径不受影响（零回归）。
                    if (_expCapStopTriggered && !_standbyOnly)
                    {
                        try
                        {
                            _logger.LogInformation("[联机][经验上限] 正在尝试传送至最近的七天神像收尾");
                            using var tpStatueCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                            await new AutoTrackPath.TpTask(tpStatueCts.Token).TpToStatueOfTheSeven();
                        }
                        catch (Exception exTp)
                        {
                            _logger.LogWarning(exTp, "[联机][经验上限] 传送七天神像失败（忽略）");
                        }

                        // === 基于经验判断停止锄地：输出完整汇总日志（multiplayer-hoeing-exp-cap-stop）===
                        // 经验上限触发的退出在 ProcessRoutesByGroup 中被 OperationCanceledException 中断，
                        // 路线循环末尾的汇总日志（完成数/跳过数/用时）不会被执行。
                        // 这里在 finally 块中补输出，确保用户能看到本次锄地的完整信息。
                        var taskElapsed = DateTime.Now - _taskStartTime;
                        _logger.LogInformation(
                            "[联机][经验上限] ===== 本次锄地汇总（经验上限退出）=====");
                        _logger.LogInformation(
                            "[联机][经验上限] 总用时: {H}时{Min}分{S}秒",
                            (int)taskElapsed.TotalHours, taskElapsed.Minutes, taskElapsed.Seconds);
                        _logger.LogInformation(
                            "[联机][经验上限] 停止原因: {Reason}", _stopReason);
                        _logger.LogInformation(
                            "[联机][经验上限] 本轮身份：{Role}",
                            stopWorldOwner switch { true => "房主", false => "成员", null => "未确认" });
                        if (_config.MultiWorldEnabled)
                        {
                            _logger.LogInformation(
                                "[联机][经验上限] 多世界模式: 启用（配置 {Count} 轮）",
                                _config.MultiWorldCount);
                        }

                        // 补输出被中断那轮的"本轮锄地结束统计"格式日志（含完成数/跳过数），
                        // 与正常轮次的日志格式一致，方便用户了解最后一轮的执行情况。
                        // 仅当确实进入过 ProcessRoutesByGroup 时（_expCapTotalRoutes > 0）才输出。
                        if (_expCapTotalRoutes > 0)
                        {
                            var roundElapsed = DateTime.Now - _expCapGroupStartTime;
                            var prefix = _expCapRoundPrefix ?? "";
                            _logger.LogInformation(
                                "{Prefix}本轮锄地结束统计（经验上限退出）：用时 {H}时{Min}分{S}秒，完成 {Done} 条 / 跳过 {Skip} 条（计划共 {Total} 条）",
                                prefix,
                                (int)roundElapsed.TotalHours, roundElapsed.Minutes, roundElapsed.Seconds,
                                _expCapCompletedCount, _expCapSkippedCount, _expCapTotalRoutes);
                        }

                        _logger.LogInformation(
                            "[联机][经验上限] ==========================================");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[联机] 本机收尾时未确认已退出多人世界。原因：{Reason}", ex.Message);
                }

                var reason = _stopReason;
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    Wpf.Ui.Violeta.Controls.Toast.Warning($"联机中断：{reason}");
                });
            }
        }

        if (_pot != null)
        {
            ct.ThrowIfCancellationRequested();
            if (_pot.Plan is { StopOnAllExp: true } && _expCapStopTriggered && _pot.Report.Stage == "running")
                _pot.CompleteChuanSan(expCap: true);
            if (executionFailure != null || !_pot.Successful)
            {
                _pot.Fail(executionFailure?.Message ?? _stopReason ?? "未确认本轮全部线路完成");
                throw new HoeingStartupException("罐子收尾", _pot.Report.Reason!, executionFailure);
            }
            return; // 原轮次不能交给普通锄地守护重开。
        }
        if (executionFailure is GameResourceUpdateTimeoutException updateTimeout) throw updateTimeout;

        if (_usedStandbyRoom || _hostWorldRoom || _standbyAdmissionPending)
        {
            // 协商未确认时也不能自行按普通房间重开；关房不等于正常收尾。
            ct.ThrowIfCancellationRequested();
            if ((!_completedNormally && !_expCapStopTriggered) || executionFailure != null)
                throw new HoeingStartupException("借世界收尾", _stopReason ?? "未确认成功终态", executionFailure);
            return;
        }

        // 团队批次保留原 Incomplete 路径；单机只对明确缺资源异常补齐失败传播。
        if (!teamManaged)
            HoeingMissingResourceBoundary.RethrowAfterCleanup(executionFailure, ct,
                static () => BetterGenshinImpact.Service.Execution.ExecutionScope.Current?.ThrowIfStopped());

        // === 联机锄地守护自动重开（hoeing-multiplayer-guard-auto-restart R2/R3）===
        // 放在 finally 之后：首次运行已完全收尾（连接/监测/CTS 已释放，异常已退世界回到自己世界）。
        // 用 Start 的原始外部 ct（未被 RunTask 内替换污染的局部参数）判定手动停止；满足全部条件则新建实例重开一次。
        var guardUnexecuted = Multiplayer.HoeingGuardDecisions.ComputeUnexecutedCount(
            _guardPlannedRouteCount, _guardExecutedRouteCount);
        // 联机批次由全队协调器统一恢复；不得在本机偷偷重开、与助手下一组竞争。
        if (teamManaged)
        {
            ct.ThrowIfCancellationRequested();
            if (_restrictionStopTriggered)
                throw new OperationCanceledException("联机批次达到时间限制");
            if (Multiplayer.CoordinatedHoeingOutcome.IsIncomplete(
                    executionFailed: executionFailure != null, expCapStop: _expCapStopTriggered,
                    completedNormally: _completedNormally, sessionTerminated: _sessionTerminated,
                    setupIncomplete: _config.MultiplayerEnabled && !_config.SoloDebugMode && !_multiplayerPartyReady && !_worldPlanNoWorkConfirmed,
                    multiWorldExpected: _config.MultiplayerEnabled && _config.MultiWorldEnabled,
                    unexecutedCount: guardUnexecuted))
            {
                BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.MarkIncomplete();
                BetterGenshinImpact.Service.Execution.ExecutionScope.Current?.Observe(TaskRunResult.Failed);
                _logger.LogWarning("[联机批次] 本机锄地未完整结束，交回批次处理。组队就绪={PartyReady}，未执行路线={Unexecuted}，原因：{Reason}",
                    _multiplayerPartyReady, guardUnexecuted, _stopReason ?? executionFailure?.Message ?? "未取得完成确认");
                throw new InvalidOperationException("hoeing_incomplete: " + (_stopReason ?? "联机锄地未完整结束"), executionFailure);
            }
            return;
        }
        var guardShouldRestart = Multiplayer.HoeingGuardDecisions.ShouldRestart(
            guardMode: _config.HoeingGuardMode && !_restrictionStopTriggered,
            multiplayerEnabled: _config.MultiplayerEnabled,
            stopReason: _stopReason,
            unexecutedCount: guardUnexecuted,
            threshold: Multiplayer.HoeingGuardDecisions.ClampThreshold(_config.GuardUnexecutedRouteThreshold),
            userCancelled: ct.IsCancellationRequested,   // 原始外部令牌（Start 参数，非字段 _ct）
            expCapStopTriggered: _expCapStopTriggered,
            isGuardRestartRun: _isGuardRestartRun,
            completedNormally: _completedNormally,       // 防线 B（hoeing-guard-false-restart-on-normal-close）
            partyFailed: _partyFailed,                   // 组队失败豁免防线 A（hoeing-multiplayer-party-fail-restart）
            coordinatedRestartRequired: _coordinatedRestartRequired, // 协同中止强制重开（hoeing-multiplayer-coordinated-abort-restart）
            unexecutedZeroProvesComplete: !_multiWorldRoundLoopEngaged); // 真多世界轮次循环防线 B 完工单权威，关闭防线 A；单世界与多世界降级路径保留

        if (guardShouldRestart)
        {
            _logger.LogWarning(
                "[联机][守护] 本次锄地未正常完成（原因: {Reason}，未执行线路数: {Unexec}），触发守护自动重开一次",
                string.IsNullOrEmpty(_stopReason) ? "未执行数达阈值" : _stopReason, guardUnexecuted);
            // 整块包 try/catch：构造/重开若抛异常不得逸出 Start，与首次运行"所有异常被 try/catch 消化、
            // Start 正常返回"的既有契约一致。OCE（重开期间手动停止）与首次运行一样仅记日志。
            try
            {
                try
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        Wpf.Ui.Violeta.Controls.Toast.Information("锄地守护模式：本次未跑完，正在自动重开一次"));
                }
                catch { /* toast 失败不影响重开 */ }

                var restart = CreateGuardRestartTask();
                await restart.Start(ct);   // 复用原始外部 ct；重开的运行 isGuardRestartRun=true → 结束时不再重开（R3）
                executionFailure = null; // 有限重开已经实际成功，原启动失败已恢复。
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("[联机][守护] 守护重开期间任务被取消");
            }
            catch (Exception ex)
            {
                executionFailure = ex;
                _logger.LogError(ex, "[联机][守护] 本机自动重开失败，本次不再重试。原因：{Reason}", ex.Message);
            }
        }
        else if (_config.MultiplayerEnabled)
        {
            // 否决日志：守护判定不重开时输出全部判定输入，便于排查"该重开却没重开"（hoeing-multiplayer-coordinated-abort-restart）
            _logger.LogInformation(
                "[联机][守护] 本机不再重开。守护启用={GuardMode}，收到停止请求={UserCancelled}，经验达上限={ExpCap}，已重开过={IsRestart}，正常完工={Completed}，组队失败={PartyFailed}，协同中止={Coordinated}，停止原因={Reason}，未执行路线={Unexec} 条（阈值 {Threshold} 条）",
                _config.HoeingGuardMode && !_restrictionStopTriggered, ct.IsCancellationRequested, _expCapStopTriggered, _isGuardRestartRun, _completedNormally, _partyFailed, _coordinatedRestartRequired, _stopReason ?? "无记录", guardUnexecuted, Multiplayer.HoeingGuardDecisions.ClampThreshold(_config.GuardUnexecutedRouteThreshold));
        }
        HoeingStartupBoundary.RethrowAfterCleanup(executionFailure, ct);
    }

    /// <summary>
    /// 标记组队阶段失败（hoeing-multiplayer-party-fail-restart）：
    /// 写入 _stopReason（重开判定的异常输入）并置 _partyFailed。
    /// 组队失败时 _guardPlannedRouteCount 恒为 0（尚未开锄），未执行线路数为 0 会触发
    /// HoeingGuardDecisions 防线 A 短路；Start 尾部守护块以 _partyFailed 豁免该短路，
    /// 使组队失败（只要有异常原因）也能触发守护重开，保证全队重新组队跑完。
    /// 注：多世界模式下防线 A 由 unexecutedZeroProvesComplete=false 整体关闭（防线 B 完工单权威），
    /// 本豁免仅对单世界路径生效（hoeing-multiplayer-coordinated-abort-restart）。
    /// </summary>
    private void MarkPartyFailed(string reason)
    {
        _stopReason = reason;
        _partyFailed = true;
    }

    /// <summary>
    /// 标记"协同中止要求强制重开"（hoeing-multiplayer-coordinated-abort-restart）。
    /// 收尾期（已发完工单/主执行已返回）的信号不强制重开：正常收尾阶段成员逐一退世界
    /// 必然产生 Offline/RoomClosed 信号，若强制重开会把每场正常收尾都变成误重开。
    /// </summary>
    private void MarkCoordinatedRestartRequired()
    {
        if (_completedNormally || _mainExecutionReturned)
        {
            _logger.LogDebug("[联机][守护] 收尾期中止信号，不置强制重开标志（completedNormally={Completed}, mainReturned={Returned}）",
                _completedNormally, _mainExecutionReturned);
            return;
        }
        _coordinatedRestartRequired = true;
    }

    private static async Task RequireStartupAdmissionAsync(CoordinatorClient? client, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scope = BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.Current;
        if (scope == null) return;
        if (client == null) throw new HoeingStartupException("固定成员就绪", "协调连接不存在");
        await client.VerifyHoeingStartupAsync(scope.BatchId, scope.ExpectedParticipantUids, ct);
    }

    internal void RequireMatchingRoomBatch(RoomConfig room)
    {
        if (_roomRules?.Revision != room.RoomSettingsRevision || _roomRules?.Values.ContainsKey("recoverTiming") == true
            && room.RoomRecoverTiming != (int?)_partyConfig?.RecoverTiming)
            throw new HoeingStartupException("房间设置", "本轮房主设置版本或回血规则与派工不符");
        var scope = BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.Current;
        if (scope == null) return;
        HoeingStartupBoundary.RequireParticipants(scope.BatchId, scope.ExpectedParticipantUids,
            room.HoeingBatchId, room.ExpectedParticipantUids, room.ExpectedParticipantUids, true, CancellationToken.None);
    }

    private async Task InitializeMultiplayerAsync()
    {
        // 进入即置 false；仅在成功走到方法末尾时置 true（见字段注释）。
        _multiplayerPartyReady = false;
        try
        {
            var client = new CoordinatorClient { SyncWaitRules = _roomRules };
            // 从创建起由 Start.finally 持有清理责任，查房/连接期间取消也必须释放心跳和连接。
            _coordinatorClientRef = client;
            // 隐藏服务器地址前半部分
            // 只在本次连接使用归一后的地址，不写回 _config（未用配置组时它就是全局配置，写回会触发保存 config.json）
            // BGI「联机服务器设置」填了锄地任务服务器就统一使用它，否则用配置组/设置页地址
            var serverUrl = OnlineServerConfig.EffectiveHoeingTaskServer(_config.CoordinatorServerUrl);
            var maskedUrl = MaskServerUrl(serverUrl);
            _logger.LogInformation("[联机] 本机作为{Role}连接协调服务器 {Url}，目标 {Expected} 人（含房主）",
                _config.MultiplayerRole == "member" ? "成员" : "房主", maskedUrl, _config.ExpectedPlayerCount);
            _logger.LogDebug("[联机] 协调服务器完整地址: {Url}", serverUrl);
            var connected = await client.ConnectAsync(serverUrl, _ct);
            if (!connected)
            {
                _ct.ThrowIfCancellationRequested();
                _logger.LogWarning("[联机] 未能连接协调服务器，组队准备结束。请检查联机设置中的服务器地址和网络连接");
                MarkPartyFailed("连接协调服务器失败");
                return;
            }
            _logger.LogInformation("[联机] 连接成功");
            if ((_standbyOnly || _pot != null) && CoordinatedHoeingScope.IsActive && !client.SupportsCoordinatedStandby)
                throw new HoeingStartupException("仅组队，不跟跑", "当前协调服务器尚未支持一键锄地的独立待机");

            // 解析白名单
            var whitelist = string.IsNullOrEmpty(_config.RoomWhitelist)
                ? null
                : new List<string>(_config.RoomWhitelist.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            // 根据角色决定创建或加入房间
            var isMember = _config.MultiplayerRole == "member";

            if (isMember)
            {
                // 成员模式：根据加入方式获取房间码
                string? roomCodeToJoin = null;

                // 指定房主名为空时，自动降级为随机加入
                if (_config.MemberJoinMode != "random" && string.IsNullOrEmpty(_config.TargetHostName))
                {
                    _logger.LogWarning("[联机] 成员模式指定房主名为空，自动切换为随机加入模式");
                    _config.MemberJoinMode = "random";
                }

                if (_pot != null || _config.MemberJoinMode == "random")
                {
                    // 罐子先按精确房主 UID 选候选房间；每次 JoinRoom 再由游戏服务验证本轮批次。
                    if (_pot != null) _logger.LogInformation("[罐子] 正在等待本轮指定房主创建游戏房间");
                    else _logger.LogInformation("[联机] 成员模式，随机加入现有房间（超时 {T}s）...", _config.PartyTimeoutSeconds);
                    var deadline = DateTime.UtcNow.AddSeconds(_config.PartyTimeoutSeconds);
                    int attempt = 0;
                    while (DateTime.UtcNow < deadline)
                    {
                        attempt++;
                        var rooms = await client.GetOnlineRoomsAsync();
                        var candidates = rooms.Where(r => r.PlayerCount < r.MaxPlayers && (_pot == null || _pot.MatchesTarget(r))).ToList();
                        if (candidates.Count == 0)
                        {
                            _logger.LogInformation("[联机] 暂无可用房间，等待中...（第{N}次）", attempt);
                            await Task.Delay(5000, _ct);
                            continue;
                        }

                        bool joined = false;
                        foreach (var room in candidates)
                        {
                            _logger.LogInformation("[联机] 尝试加入房间: {Code}（房主: {Host}，{N}/{Max}人）",
                                room.Code, room.HostName, room.PlayerCount, room.MaxPlayers);
                            var ok = await client.JoinRoomAsync(room.Code, _config.PlayerName, _config.PlayerUid, _ct,
                                acceptsStandby: CanOfferStandby(isMember), standbyOnly: _standbyOnly);
                            if (ok)
                            {
                                roomCodeToJoin = room.Code;
                                _logger.LogInformation("[联机] 成功加入房间: {Code}", room.Code);
                                joined = true;
                                break;
                            }
                            _logger.LogWarning("[联机] 本次未能加入房间 {Code}，继续检查其他候选房间", room.Code);
                        }

                        if (joined) break;

                        _logger.LogInformation("[联机] 本轮所有候选房间均加入失败，5秒后重试（第{N}次）", attempt);
                        await Task.Delay(5000, _ct);
                    }
                    if (roomCodeToJoin == null)
                    {
                        _logger.LogError("[联机] 等待超时（{T}s），未能加入任何可用房间，停止联机锄地", _config.PartyTimeoutSeconds);
                        MarkPartyFailed(_pot != null ? "未能加入本轮指定房主和批次的游戏房间" : "加入房间超时（随机模式）");
                        return;
                    }
                }
                else
                {
                    // 指定房主名：轮询房间列表，找到对应房主的房间
                    var targetHost = _config.TargetHostName;
                    _logger.LogInformation("[联机] 成员模式，等待房主 [{Host}] 的房间（超时 {T}s）...", targetHost, _config.PartyTimeoutSeconds);
                    var deadline = DateTime.UtcNow.AddSeconds(_config.PartyTimeoutSeconds);
                    int attempt = 0;
                    while (DateTime.UtcNow < deadline)
                    {
                        attempt++;
                        var rooms = await client.GetOnlineRoomsAsync();
                        var target = rooms.FirstOrDefault(r =>
                            r.HostName.Equals(targetHost, StringComparison.OrdinalIgnoreCase) &&
                            r.PlayerCount < r.MaxPlayers);
                        if (target != null)
                        {
                            roomCodeToJoin = target.Code;
                            _logger.LogInformation("[联机] 找到房主 [{Host}] 的房间: {Code}", targetHost, target.Code);
                            break;
                        }
                        _logger.LogInformation("[联机] 未找到房主 [{Host}] 的房间，等待中...（第{N}次）", targetHost, attempt);
                        await Task.Delay(5000, _ct);
                    }
                    if (roomCodeToJoin == null)
                    {
                        _logger.LogError("[联机] 等待超时（{T}s），未找到房主 [{Host}] 的房间，停止联机锄地", _config.PartyTimeoutSeconds, targetHost);
                        MarkPartyFailed("加入房间超时（指定房主）");
                        return;
                    }
                }

                // 加入找到的房间（带重试）
                // 注意：随机加入模式下，JoinRoomAsync 已在轮询循环中成功调用，无需重复加入
                _config.CurrentRoomCode = roomCodeToJoin;
                bool joinedRoom = _pot != null || _config.MemberJoinMode == "random"; // 已在候选列表中按批次加入成功
                bool roomClosed = false;
                Action<string> roomClosedHandler = _ => roomClosed = true;
                client.RoomClosed += roomClosedHandler;
                try
                {
                    if (!joinedRoom)
                    {
                        for (int retry = 1; retry <= 10; retry++)
                        {
                            if (roomClosed) { _logger.LogWarning("[联机] 房间已被关闭，停止加入"); break; }
                            _logger.LogInformation("[联机] 尝试加入房间: {Code}（第{N}次）", roomCodeToJoin, retry);
                            joinedRoom = await client.JoinRoomAsync(roomCodeToJoin, _config.PlayerName, _config.PlayerUid, _ct,
                                acceptsStandby: CanOfferStandby(isMember), standbyOnly: _standbyOnly);
                            if (joinedRoom) { _logger.LogInformation("[联机] 成功加入房间: {Code}", roomCodeToJoin); break; }
                            _logger.LogWarning("[联机] 房间 {Code} 第 {Attempt}/10 次加入未成功，等待 3 秒", roomCodeToJoin, retry);
                            await Task.Delay(3000, _ct);
                        }
                    }
                }
                finally
                {
                    client.RoomClosed -= roomClosedHandler;
                }
                if (!joinedRoom)
                {
                    _logger.LogError("[联机] 无法加入房间 {Code}（{Reason}），停止联机锄地",
                        roomCodeToJoin, roomClosed ? "房间已关闭" : "重试耗尽");
                    MarkPartyFailed("无法加入房间");
                    return;
                }
                if (_standbyOnly && !client.NegotiatesPlayerStandby)
                    throw new HoeingStartupException("仅组队，不跟跑", "房间未确认参与独立待机协商");
                // 加入房间后立刻发心跳，确保服务器知道成员在线
                await client.SendHeartbeatAsync();
            }
            else
            {
                // 房主模式：始终创建新房间（避免重启后尝试加入已不存在的旧房间）
                if (!string.IsNullOrEmpty(_config.CurrentRoomCode))
                {
                    _logger.LogInformation("[联机] 清除旧房间码 {Code}，创建新房间", _config.CurrentRoomCode);
                    _config.CurrentRoomCode = "";
                }
                _logger.LogInformation("[联机] 无房间码，创建新房间");
                var newCode = await client.CreateRoomAsync(_config.PlayerName, whitelist, _config.PlayerUid,
                    _config.ExpectedPlayerCount, _ct, negotiateStandby: CanOfferStandby(isMember), standbyOnly: _standbyOnly);
                if (newCode != null)
                {
                    _config.CurrentRoomCode = newCode;
                    _logger.LogInformation("[联机] 已创建房间: {Code}", newCode);
                }
                else
                {
                    _logger.LogWarning("[联机] 房主未取得新房间码，组队准备结束");
                    MarkPartyFailed("创建房间失败");
                    return;
                }
            }

            _standbyAdmissionPending = client.NegotiatesPlayerStandby;
            if (_pot != null && !_standbyAdmissionPending)
                throw new HoeingStartupException("罐子组队", "游戏房未确认本轮独立待机协商");
            // 房主/成员标识（用于后续配置同步）
            var isHost = !isMember;
            // kazuha-declare-after-team-switch: 删除此处旧调用——
            // 此位置早于 _multiplayerCoordinator 构造（line 582）且早于 PrepareMultiplayerPartyAndAvatar 完成，
            // 调用窗口非法。新调用点已移至 RunTask 内 InitializeMultiplayerAsync 返回之后。

            // 配置同步：房主上传，成员拉取
            if (isHost)
            {
                // 第一次上传前必须确定本轮使用整包还是现有本地线路。
                await RunAutoUpdateRoutesAsync();
                var roomConfig = new Multiplayer.Models.RoomConfig
                {
                    HoeingBatchId = BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.Current?.BatchId,
                    ExpectedParticipantUids = BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.Current?.ExpectedParticipantUids.ToList() ?? new(),
                    SyncPointMinDistance = _config.SyncPointMinDistance,
                    StartRouteIndex = _config.StartRouteIndex,
                    RouteFilterKeywords = _config.RouteFilterKeywords,
                    // 线路重试模式关键词房主同步（hoeing-multiplayer-route-retry-mode §0 / EB-v2-4）
                    RouteRetryModeKeywords = _config.RouteRetryModeKeywords,
                    UseFixedDebugRoutes = _config.UseFixedDebugRoutes,
                    FixedDebugRoutePath = _config.FixedDebugRoutePath,
                    DebugMode = _config.DebugMode,
                    EnableKazuhaSync = _config.EnableKazuhaSync,
                    KazuhaSyncWaitSeconds = _config.KazuhaSyncWaitSeconds,
                    KazuhaSyncTimeoutSeconds = _config.KazuhaSyncTimeoutSeconds,
                    KazuhaWaitSkillCdSeconds = _config.KazuhaWaitSkillCdSeconds,
                    KazuhaSecondApproachMaxSteps = _config.KazuhaSecondApproachMaxSteps,
                    PartyTimeoutSeconds = _config.PartyTimeoutSeconds,
                    MultiWorldEnabled = _config.MultiWorldEnabled,
                    MultiWorldCount = _config.MultiWorldCount,
                    SelectedBuiltinRoute = _config.SelectedBuiltinRoute,
                    FightTimeoutSeconds = _config.FightTimeoutSeconds,
                    FightExtraWaitSeconds = _config.FightExtraWaitSeconds,
                    RejoinMaxWaitSeconds = _config.RejoinMaxWaitSeconds,
                    // === 集体卡死监测（multiplayer-mutual-wait-collective-skip §8.8）===
                    EnableMutualWaitCollectiveSkip = _config.EnableMutualWaitCollectiveSkip,
                    EnableRouteAnchor = _config.EnableRouteAnchor,
                    MutualWaitMinWaitersRatio = _config.MutualWaitMinWaitersRatio,
                    MutualWaitStableSeconds = _config.MutualWaitStableSeconds,
                    MaxConsecutiveCollectiveSkips = _config.MaxConsecutiveCollectiveSkips,
                    // === 快速同步点抢报上传（multiplayer-fast-sync-host-controlled spec FR4）===
                    FastSyncPointEnabled = _config.FastSyncPointEnabled,
                    FastSyncPathingDistance = _config.FastSyncPathingDistance,
                    FastSyncTeleportLoadingDelayMs = _config.FastSyncTeleportLoadingDelayMs,
                    // === 共享战斗配额结束同步上传（multiplayer-shared-fight-end-quorum-sync spec）===
                    SharedFightEndQuorumEnabled = _config.SharedFightEndQuorumEnabled,
                    SharedFightEndQuorumRatio = _config.SharedFightEndQuorumRatio,
                    LagSegmentThreshold = _config.LagSegmentThreshold,
                    // === 基于经验判断停止锄地上传（multiplayer-hoeing-exp-cap-stop）===
                    EnableExpCapStop = _config.EnableExpCapStop,
                    EnablePickupStop = _config.EnablePickupStop,
                    ExpCapDetectAllExp = _config.ExpCapDetectAllExp,
                    // === 守护模式上传（hoeing-multiplayer-guard-auto-restart）===
                    HoeingGuardMode = _config.HoeingGuardMode,
                    GuardUnexecutedRouteThreshold = Multiplayer.HoeingGuardDecisions.ClampThreshold(_config.GuardUnexecutedRouteThreshold),
                    // === 自动更新线路上传（hoeing-autoupdate-routes）===
                    AutoUpdateRoutes = CanAutoUpdateRoutes,
                    RoutePackageId = _routePackageId,
                    UseLocalRouteFallback = _roomUsesLocalRoutes,
                    // === 执行期参数房主同步（hoeing-multiplayer-sync-execution-params spec §C1）===
                    // 上传源统一取房主当前配置组 _partyConfig（房主锄地实际生效实例，OQ-1）；
                    // _partyConfig 为 null 时退回全局 AutoFightConfig（AutoFight 类）或字段默认。
                    PartyTimeoutAction = _config.PartyTimeoutAction,
                    PickDropsAfterFightEnabled = _partyConfig?.AutoFightConfig?.PickDropsAfterFightEnabled
                        ?? TaskContext.Instance().Config.AutoFightConfig.PickDropsAfterFightEnabled,
                    PickDropsAfterFightSeconds = SyncExecParamsDecisions.ClampSeconds(
                        _partyConfig?.AutoFightConfig?.PickDropsAfterFightSeconds
                        ?? TaskContext.Instance().Config.AutoFightConfig.PickDropsAfterFightSeconds),
                    QuicklySkip = _partyConfig?.QuicklySkip ?? false,
                    CombatScriptEndDelayMs = SyncExecParamsDecisions.ClampDelayMs(
                        _partyConfig?.CombatScriptEndDelayMs ?? 900),
                    OnlyInTeleportRecover = _partyConfig?.OnlyInTeleportRecover ?? false,
                    RoomSettingsRevision = _roomRules?.Revision,
                    RoomRecoverTiming = _roomRules?.Values.ContainsKey("recoverTiming") == true ? (int?)_partyConfig?.RecoverTiming : null,
                    SwimmingEnabled = _partyConfig?.AutoFightConfig?.SwimmingEnabled
                        ?? TaskContext.Instance().Config.AutoFightConfig.SwimmingEnabled,
                    // === 房间白名单上传（spec: sync-roomwhitelist-to-roomconfig）===
                    RoomWhitelist = _config.RoomWhitelist ?? "",
                };
                
                // 房主上传配置，带重试机制（最多3次）
                bool uploadSuccess = false;
                for (int retry = 1; retry <= 3; retry++)
                {
                    try
                    {
                        await client.SetRoomConfigAsync(roomConfig, _ct);
                        uploadSuccess = true;
                        _logger.LogInformation("[联机] 房主配置已上传到服务器（第{N}次尝试），落后追赶阈值为 {Threshold} 段", retry, roomConfig.LagSegmentThreshold);
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (retry < 3)
                        {
                            _logger.LogWarning(ex, "[联机] 上传房主配置失败（第{N}次尝试），2秒后重试", retry);
                            await Task.Delay(2000, _ct);
                        }
                        else
                        {
                            _logger.LogError(ex, "[联机] 上传房主配置失败（重试3次后仍失败）");
                        }
                    }
                }
                
                // 多世界模式下配置上传失败是严重错误，必须终止
                if (!uploadSuccess)
                {
                    _logger.LogError("[联机] 房主的组队配置上传失败，结束本次组队准备");
                    MarkPartyFailed("房主配置上传失败");
                    return;
                }
                
                // 多世界模式：保存第一任房主的配置
                if (_config.MultiWorldEnabled && uploadSuccess)
                {
                    _firstHostConfig = roomConfig;
                    _logger.LogInformation("[联机] 多世界模式：已锁定第一任房主配置");
                }
            }

            var resolver = new SyncPointResolver();
            _multiplayerCoordinator = new MultiplayerCoordinator(client, resolver, _config);

            // 路线边界锚点：跨轮必须重建客户端并复位轮内状态（第十一轮修复）。
            // 锚点客户端与"已提交边界"都是**轮内**状态：跨轮复用会让第二轮边界索引全部
            // <= 上一轮最大值而被判"已提交"→ 门控从第二轮起静默失效；且旧客户端仍挂着
            // 上一轮 CoordinatorClient 的事件订阅（多世界每轮换房间/换客户端）→ 订阅累积。
            _routeAnchor?.Dispose();
            _routeAnchor = null;
            _routeAnchorEnabledThisSession = false;
            _routeAnchorLastBoundary = -1;
            _routeAnchorSkippedSnapshot = 0;

            _logger.LogInformation("[联机] 房间 {Room} 已开始同步组队信息", _config.CurrentRoomCode);

            // 联机模式：设置战斗超时覆盖值（不修改原始配置，通过 PathingConditionConfig 传递给 AutoFightHandler）
            PathingConditionConfig.MultiplayerFightTimeoutOverride = _config.FightTimeoutSeconds;
            // multiplayer-hoeing-selectable-fight-strategy §C5: 纯本地开关，读本机 _config（非 hostConfig）
            PathingConditionConfig.MultiplayerUseFixedFightStrategyOverride = _config.MultiplayerUseFixedFightStrategy;

            // 打印所有房主同步的参数
            _logger.LogInformation("[联机] 当前本机组队参数（成员将在房主就绪后同步配置）");
            _logger.LogInformation("[联机] 集合点最小距离={MinDist}", _config.SyncPointMinDistance);
            _logger.LogInformation("[联机] 战斗超时={FightTimeout}s，启用万叶聚物同步={Sync}，从第{Start}条路线开始",
                _config.FightTimeoutSeconds, _config.EnableKazuhaSync, _config.StartRouteIndex);
            _logger.LogInformation("[联机] 调试模式={Debug}", _config.DebugMode);
            _logger.LogInformation("[联机] 组队超时={PartyTimeout}s，多世界={MultiWorld}（{Rounds}轮），内置线路={Route}",
                _config.PartyTimeoutSeconds, _config.MultiWorldEnabled, _config.MultiWorldCount, _config.SelectedBuiltinRoute);
            _logger.LogInformation("[联机] 战斗额外等待={FightExtra}s，重新加入最大等待={RejoinMax}s，传送必同步（默认）",
                _config.FightExtraWaitSeconds, _config.RejoinMaxWaitSeconds);
            _logger.LogInformation("[联机] 集体卡死监测：启用={E}, 阈值比例={R:F2}, 稳定秒={S}, 上限={M}",
                _config.EnableMutualWaitCollectiveSkip, _config.MutualWaitMinWaitersRatio,
                _config.MutualWaitStableSeconds, _config.MaxConsecutiveCollectiveSkips);
            _logger.LogInformation("[联机] 快速同步点抢报：启用={E}, 路径距离阈值={D:F1}米, 传送延迟={T}ms",
                _config.FastSyncPointEnabled, _config.FastSyncPathingDistance, _config.FastSyncTeleportLoadingDelayMs);
            _logger.LogInformation("[联机] 共享战斗配额结束同步：启用={E}, 配额比例={R:F2}",
                _config.SharedFightEndQuorumEnabled, _config.SharedFightEndQuorumRatio);
            _logger.LogInformation("[联机] 基于经验判断停止锄地：启用={E}，检测模式={M}（房主同步，全员连续2场无经验后统一结束）",
                _config.EnableExpCapStop, _config.ExpCapDetectAllExp ? "所有经验" : "仅精英经验");
            _logger.LogInformation("[联机] =====================================");

            var initialRoomCoordinator = _multiplayerCoordinator;
            initialRoomCoordinator.LocalStopRequested += reason =>
            {
                if (!ReferenceEquals(_multiplayerCoordinator, initialRoomCoordinator) || !initialRoomCoordinator.OwnsCurrentRoom) return;
                _stopReason ??= reason;
                _sessionTerminated = true;
                if (!_expCapStopTriggered) MarkCoordinatedRestartRequired();
            };
            _multiplayerCoordinator.OnDegraded += reason =>
            {
                _logger.LogWarning("[联机] 房间协作遇到问题。原因：{Reason}", reason);
            };

            // 连续超时退出处理（需求 5）
            _multiplayerCoordinator.OnConsecutiveSyncTimeoutExceeded += async (isHost) =>
            {
                if (isHost)
                {
                    _logger.LogError("[联机] 房主连续超时达到上限，广播关闭房间并停止");
                    try { await _coordinatorClientRef!.CloseRoomAsync(); } catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[联机] 广播关闭房间失败（静默忽略，成员靠心跳超时感知）");
                    }
                }
                else
                {
                    _logger.LogError("[联机] 成员连续超时达到上限，上报 Offline 并退出");
                    try { await _coordinatorClientRef!.ReportMemberStatusAsync(MemberStatus.Offline); } catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[联机] 上报 Offline 失败（静默忽略）");
                    }
                }
                // 降级停止后续同步等待
                _multiplayerCoordinator?.Degrade("连续超时达到上限");
            };

            // 路线一致性验证（延迟到路线筛选后执行，只验证本次要跑的路线）
            _consistencyChecker = new RouteConsistencyChecker();

            // 启动世界状态监测（需求 2）
            // 注入单人调试模式标志（纯本地，显式依赖）：为 true 时 WorldStateMonitor 跳过
            // connected-but-not-in-game 被踢出终止判定，供单人世界调试线路。hoeing-multiplayer-solo-debug-mode。
            _worldStateMonitor = new WorldStateMonitor(client, _config.PlayerUid, _ct, _config.SoloDebugMode,
                _config.HoeingGuardMode && !_hostWorldRoom, allowVisualRecovery: !_standbyOnly);
            client.WorldStateMonitor = _worldStateMonitor;
            _worldStateMonitor.OnExitConfirmed += HandleWorldExitConfirmedAsync;
            _worldStateMonitor.OnDroppedFromRoom += async () =>
            {
                _stopReason = "掉出房间且重试失败";
                MarkCoordinatedRestartRequired(); // 协同中止 → 守护强制重开（hoeing-multiplayer-coordinated-abort-restart）
                if (!_multiplayerCoordinator!.IsHost) _sessionTerminated = true;
                try { _linkedStopCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                catch { }
                var isHost = _multiplayerCoordinator!.IsHost;
                await _multiplayerCoordinator.TriggerCoordinatedStop(isHost, "掉出房间且重试失败");
            };
            // 创建 linked CTS，协调停止时通过 Cancel 传播停止信号（需求 2.1）
            _linkedStopCts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            _multiplayerCoordinator.StopCts = _linkedStopCts;
            // 关键：将 _ct 替换为 linked token，这样 _linkedStopCts.Cancel() 能取消所有使用 _ct 的操作
            _ct = _linkedStopCts.Token;

            // 成员侧：监听 RoomClosed 事件，设置 _sessionTerminated 确保多世界模式不继续下一轮
            // 房主多世界轮次切换会主动调用 CloseRoomAsync，会触发 SignalR 回环 RoomClosed 广播；
            // 通过 ConsumeSelfClosingRoomFlag 识别为自触发并跳过取消，避免误终止后续轮次。
            // 多世界轮次切换期间（成员尚未离开旧 Group），旧房主关旧房间也会广播 RoomClosed，
            // 必须用 WorldStateMonitor.IsRoundSwitching 抑制，否则成员会被误终止整个任务。
            client.RoomClosed += reason =>
            {
                if (client.ConsumeSelfClosingRoomFlag())
                {
                    _logger.LogInformation("[联机] 收到 RoomClosed（自触发关房）: {Reason}，不取消任务（多世界轮次切换）", reason);
                    return;
                }
                if (_worldStateMonitor != null && _worldStateMonitor.IsRoundSwitching)
                {
                    _logger.LogInformation("[联机] 收到 RoomClosed（轮次切换中）: {Reason}，不取消任务（旧房间关闭广播）", reason);
                    return;
                }
                if (_hostWorldRoutePhase) return; // 用精确房间实例核对关闭前记录的终态。
                _stopReason = $"房间已关闭: {reason}";
                MarkCoordinatedRestartRequired(); // 协同中止 → 守护强制重开（hoeing-multiplayer-coordinated-abort-restart）
                _sessionTerminated = true;
                try { _linkedStopCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                catch { }
            };

            // === 协同中止广播（hoeing-multiplayer-coordinated-abort-restart）===
            // 任一端真异常中止时经服务端广播 sync.coordinatedAborted；接收端不再等 30s 视觉窗，秒级取消。
            // 接收端不再重复上报（reportAbortToRoom: false），上报由触发端负责。
            client.CoordinatedAbortReceived += (reason, reporterUid) =>
            {
                // 收尾期（已完工/主执行已返回）只记日志：本端已正常结束，按"完工单优先于强制标志"设计不参与重开；
                // 不能写 _stopReason——否则 finally 会误报"联机中断" Toast 并多做一次退世界。
                if (_hostWorldRoutePhase) return; // 已锁存的中止原因由终态查询确认。
                if (_completedNormally || _mainExecutionReturned)
                {
                    _logger.LogInformation("[联机] 收尾期收到协同中止广播（上报者: {Reporter}），本端已正常结束，忽略", reporterUid);
                    return;
                }
                _logger.LogWarning("[联机] 收到协同中止广播（上报者: {Reporter}），原因: {Reason}，协同中止重开", reporterUid, reason);
                MarkCoordinatedRestartRequired();
                _stopReason ??= $"协同中止: {reason}";
                _sessionTerminated = true;
                try { _linkedStopCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                catch { }
                // fire-and-forget 与 MemberStatusChanged Offline handler 一致；TriggerCoordinatedStop 幂等。
                // 局部变量捕获：多世界轮间 coordinator 会 Dispose 重建置 null，避免实参二次解引用 NRE。
                var mc = _multiplayerCoordinator;
                if (mc != null)
                    _ = mc.TriggerCoordinatedStop(mc.IsHost, reason ?? "协同中止", reportAbortToRoom: false);
            };

            // === 基于经验判断停止锄地：全员达上限广播 → 设 _stopReason 走退世界流程（multiplayer-hoeing-exp-cap-stop）===
            // 关键：MultiplayerCoordinator.OnAllReachedExpCap 只做 TriggerCoordinatedStop（置 IsExitTriggered + 房主关房 + Cancel），
            // 不设 _stopReason。这里补一处 task 级订阅，保证房主与成员收到广播后 finally 都能走 LeaveWorldAsync 退回单人世界，
            // 而不是把角色停在房主世界里。与 RoomClosed 处理器同构（设 _stopReason + _sessionTerminated + Cancel，幂等）。
            client.AllReachedExpCap += () =>
            {
                if (_hostWorldRoom) return; // 借世界通过权威终态停止，房主不执行退世界后的神像传送。
                _stopReason = "全员达经验上限，自动结束联机锄地";
                _sessionTerminated = true;
                _expCapStopTriggered = true; // 标记此路径，退世界后额外去七天神像收尾
                try { _linkedStopCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                catch { }
            };

            // === 成员掉线广播 → 仅执行阶段协同中止重开（guard-multiplayer-peerdrop-visual-blind 方案A）===
            // 服务端 HeartbeatMonitor 掉线删除时广播 MemberStatusChanged(uid,"Offline")。
            // 仅"执行阶段"收到且非自己才触发；组队阶段靠"等全员超时结束"既有机制、轮换窗口尊重 IsRoundSwitching 抑制。
            // 幂等：_stopReason==null 检查，防与视觉失明检测重复触发。
            client.MemberStatusChangedReceived += (playerUid, status, targetProgress) =>
            {
                if (_hostWorldRoutePhase) return; // 不把正常完工后成员离场误作掉线重开。
                if (!string.Equals(status, "Offline", System.StringComparison.Ordinal)) return; // 只看掉线
                if (_stopReason != null) return; // 幂等：已触发过协同中止
                bool inExecutionPhase = _worldStateMonitor != null
                    && !_worldStateMonitor.IsPartyPhase
                    && !_worldStateMonitor.IsRoundSwitching
                    && !_worldStateMonitor.IsRoleSwitching
                    && !_worldStateMonitor.IsEatingMedicine;
                if (!inExecutionPhase) return; // 仅执行阶段；组队/轮换/换角色/吃药窗口不额外中止
                _logger.LogWarning("[联机] 收到成员 Offline 广播: 玩家={PlayerUid}，执行阶段触发协同中止重开", playerUid);
                _stopReason = "检测到成员离线（服务端广播），协同中止重开";
                MarkCoordinatedRestartRequired(); // 协同中止 → 守护强制重开（hoeing-multiplayer-coordinated-abort-restart）
                _sessionTerminated = true;
                try { _linkedStopCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                catch { }
                // P1 兜底：与 AllReachedExpCap 双层模式对齐（coordinator 级 TriggerCoordinatedStop）。
                // 房主收到 Offline 主动 CloseRoomAsync 广播 RoomClosed，给"漏收 Offline 的在线端"第二通道强制停止。
                // TriggerCoordinatedStop 幂等（IsExitTriggered/Cancel 重复无害）；fire-and-forget 与 OnAllReachedExpCap 一致。
                _ = _multiplayerCoordinator!.TriggerCoordinatedStop(_multiplayerCoordinator.IsHost, "检测到成员离线（服务端广播），协同中止重开");
            };

            _worldStateMonitor.Start();
            _logger.LogInformation("[联机] 路线一致性验证将在路线筛选后执行");

            // 自动组队：游戏内加入/等待
            _worldStateMonitor.IsPartyPhase = true;
            if (_pot?.Plan != null)
            {
                if (!client.SupportsWorldPlan) throw new HoeingStartupException("传三组队", "协调服务器不支持多世界计划");
                _pot.Party = _potWindow;
            }
            if ((_pot == null || _pot.Plan != null) && (!client.NegotiatesPlayerStandby || !isHost || _config.MultiWorldEnabled)
                && await TryPrepareWorldStartAsync(client, isHost)) return;
            if (_pot?.Plan != null && _worldStartPlan == null)
                throw new HoeingStartupException("传三组队", "未确认本组世界计划，不能按普通锄地启动");
            await RequireWorldPlanTargetAsync(client, _ct);
            var autoParty = new AutoPartyTask { RequireVerifiedApplicant = _pot != null };
            if (isHost)
            {
                if (_pot != null)
                {
                    await RequirePotWorldAsync(solo: true, _ct);
                    _pot.Party = _potWindow;
                }
                var allowCurrentParty = false;
                // 上报房主就绪，通知成员可以开始申请
                await client.ReportHostReadyAsync(_ct);

                var hotkeyHint = string.IsNullOrEmpty(TaskContext.Instance().Config.HotKeyConfig.SkipPartyWaitHotkey)
                    ? "（可在快捷键设置中配置快捷键）"
                    : $"（可按快捷键 {TaskContext.Instance().Config.HotKeyConfig.SkipPartyWaitHotkey} 立即开始）";
                _logger.LogInformation("[联机] 房主正在等待成员进入游戏世界 {Hint}", hotkeyHint);
                var partyWhitelist = string.IsNullOrEmpty(_config.RoomWhitelist)
                    ? null
                    : _config.RoomWhitelist.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var requiredParty = RequiredWorldParticipants ?? (client.NegotiatesPlayerStandby
                    ? CoordinatedHoeingScope.Current?.ExpectedParticipantUids : null);
                var actualCount = await autoParty.WaitForMembersAsync(
                    InitialPartySize(), partyWhitelist, client, RemainingPartyWaitSeconds(), _ct,
                    allowSkipWait: requiredParty == null,
                    remainingSeconds: _legacyPartySize.HasValue ? RemainingPartyWaitSeconds : null);

                if (requiredParty != null && actualCount != requiredParty.Count)
                {
                    _worldStateMonitor.IsPartyPhase = false;
                    _logger.LogWarning("[联机] 房主未确认固定的 {Expected} 名队员全部进入游戏世界，本次组队准备结束", requiredParty.Count);
                    MarkPartyFailed("已确认的开队成员尚未全部进入世界");
                    return;
                }

                if (actualCount < 0)
                {
                    // 初始化失败（未检测到主界面等）
                    _logger.LogError("[联机] 房主未能进入游戏内组队界面，本次无法确认队员人数。请查看前面的 [自动组队-房主] 提示");
                    _worldStateMonitor.IsPartyPhase = false;
                    MarkPartyFailed("自动组队初始化失败");
                    return;
                }
                else if (actualCount == 0)
                {
                    // 超时
                    if (_config.PartyTimeoutAction == 1)
                    {
                        // 现有人数锄地
                        var currentCount = client.CurrentRoomPlayerCount;
                        _logger.LogWarning("[联机] 组队超时，以当前 {N} 人开始锄地", currentCount);
                        _config.ExpectedPlayerCount = currentCount > 0 ? currentCount : 1;
                        allowCurrentParty = true;
                    }
                    else
                    {
                        _logger.LogError("[联机] 房主组队超时，未确认预期的 {Expected} 人全部进入世界，按组队超时设置停止锄地", _config.ExpectedPlayerCount);
                        _worldStateMonitor.IsPartyPhase = false;
                        MarkPartyFailed("组队超时");
                        return;
                    }
                }
                else if (actualCount < _config.ExpectedPlayerCount)
                {
                    // 房主手动跳过（ESC），以实际人数开始
                    _logger.LogInformation("[联机] 房主跳过等待，以实际 {N} 人开始锄地", actualCount);
                    _config.ExpectedPlayerCount = actualCount;
                    allowCurrentParty = true;
                }
                else
                {
                    _logger.LogInformation("[联机] 人齐，共 {N} 人，开始锄地", actualCount);
                }

                if (client.NegotiatesPlayerStandby)
                {
                    await SealHostWorldPartyAsync(client, actualCount, allowCurrentParty);
                }
                else
                {
                    // 房主也上报 WorldJoined，触发 AllWorldJoined 广播给成员
                    // 先注册监听再上报，避免信号在上报和等待之间丢失
                    var hostAllJoinedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Action hostAllJoinedHandler = () => hostAllJoinedTcs.TrySetResult(true);
                    client.AllWorldJoined += hostAllJoinedHandler;
                    try
                    {
                        await HoeingStartupBoundary.WaitForWorldReadyAsync(hostAllJoinedTcs,
                            token => client.ReportWorldJoinedAsync(token),
                            TimeSpan.FromSeconds(RemainingPartyWaitSeconds()), _ct);
                        _logger.LogInformation("[联机] 所有成员已就绪，开始锄地");
                    }
                    catch (HoeingStartupException ex) when (RequiredWorldParticipants == null && _legacyPartySize == null && allowCurrentParty && client.IsConnected
                        && !BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive
                        && ex.Stage == "全员进入世界")
                    {
                        _ct.ThrowIfCancellationRequested();
                        _logger.LogWarning("[联机] 按用户选择，以当前 {Count} 人开始；不声明原预期成员全员就绪", _config.ExpectedPlayerCount);
                    }
                    finally
                    {
                        client.AllWorldJoined -= hostAllJoinedHandler;
                    }
                }
                _worldStateMonitor.IsPartyPhase = false;
            }
            else
            {
                // 从服务器获取房主 UID（PlayerList 第一个玩家）
                // 等待 PlayerListUpdated 到达（最多 10 秒超时）
                if (string.IsNullOrEmpty(client.HostPlayerUid))
                {
                    _logger.LogInformation("[联机] 成员正在等待服务器发送房间名单，以获取房主 UID（最多 10 秒）");
                    var playerListTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Action<List<PlayerInfo>> playerListHandler = _ => playerListTcs.TrySetResult(true);
                    client.PlayerListUpdated += playerListHandler;
                    try
                    {
                        using var playerListCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_ct, playerListCts.Token);
                        using var reg = linkedCts.Token.Register(() => playerListTcs.TrySetResult(false));
                        
                        var received = await playerListTcs.Task;
                        if (!received)
                        {
                            if (_ct.IsCancellationRequested)
                                _logger.LogInformation("[联机] 成员收到停止信号，结束等待房间名单");
                            else
                                _logger.LogWarning("[联机] 成员等待房间名单 10 秒仍未收到更新，将检查是否已有房主 UID");
                        }
                        else
                        {
                            _logger.LogInformation("[联机] 成员已收到服务器发送的房间名单");
                        }
                    }
                    finally
                    {
                        client.PlayerListUpdated -= playerListHandler;
                    }
                }
                
                var hostUid = client.HostPlayerUid;
                if (string.IsNullOrEmpty(hostUid))
                {
                    // 成员拿不到房主 UID = 组队失败，不能在自己世界开锄，提前终止（_multiplayerPartyReady 保持 false）
                    if (!_ct.IsCancellationRequested)
                        _logger.LogError("[联机] 成员未取得房主 UID，无法在游戏内搜索房主，结束组队准备");
                    _worldStateMonitor.IsPartyPhase = false;
                    MarkPartyFailed("无法获取房主 UID");
                    return;
                }
                else
                {
                    // 等待房主就绪后再申请加入
                    _logger.LogInformation("[联机] 正在查询房间 {Room} 的房主状态；如果尚未就绪，再等待最多 {Seconds} 秒", _config.CurrentRoomCode, _config.PartyTimeoutSeconds);
                    var hostReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Action<bool> readyHandler = ready => { if (ready) hostReadyTcs.TrySetResult(true); };
                    client.HostReadyChanged += readyHandler;
                    try
                    {
                        // 先查一次当前状态
                        if (await client.IsHostReadyAsync(_ct))
                        {
                            _logger.LogInformation("[联机] 房主已就绪");
                        }
                        else
                        {
                            using var readyCts = new CancellationTokenSource(TimeSpan.FromSeconds(_config.PartyTimeoutSeconds));
                            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_ct, readyCts.Token);
                            using var reg = linkedCts.Token.Register(() => hostReadyTcs.TrySetResult(false));

                            // 同时启动轮询，防止事件推送丢失（服务器可能不持久化就绪状态）
                            _ = Task.Run(async () =>
                            {
                                while (!hostReadyTcs.Task.IsCompleted)
                                {
                                    try
                                    {
                                        await Task.Delay(3000, linkedCts.Token);
                                        if (await client.IsHostReadyAsync(_ct))
                                            hostReadyTcs.TrySetResult(true);
                                    }
                                    catch { break; }
                                }
                            }, linkedCts.Token);

                            var ready = await hostReadyTcs.Task;
                            if (!ready)
                            {
                                if (_ct.IsCancellationRequested)
                                    _logger.LogInformation("[联机] 成员收到停止信号，结束等待房主就绪");
                                else
                                    _logger.LogError("[联机] 成员等待房间 {Room} 的房主就绪超时（{Seconds} 秒），本次不申请进入世界",
                                        _config.CurrentRoomCode, _config.PartyTimeoutSeconds);
                                _worldStateMonitor.IsPartyPhase = false;
                                MarkPartyFailed("等待房主就绪超时");
                                return;
                            }
                            _logger.LogInformation("[联机] 房主已就绪");
                        }
                    }
                    finally
                    {
                        client.HostReadyChanged -= readyHandler;
                    }

                    // 房主就绪后拉取配置（确保房主已上传配置）
                    RoomConfig? hostConfig = null;
                    for (int retry = 1; retry <= 3; retry++)
                    {
                        hostConfig = await client.GetRoomConfigAsync(_ct);
                        if (hostConfig != null)
                        {
                            _logger.LogInformation("[联机] 成功拉取房主配置（第{N}次尝试）", retry);
                            break;
                        }
                        if (retry < 3)
                        {
                            _logger.LogWarning("[联机] 拉取房主配置失败（第{N}次尝试），2秒后重试", retry);
                            await Task.Delay(2000, _ct);
                        }
                    }

                    if (hostConfig != null)
                    {
                        RequireMatchingRoomBatch(hostConfig);
                        await ApplyPinnedHostConfigAsync(hostConfig, _ct);
                        if (client.NegotiatesPlayerStandby) RequireHostWorldModeAllowed();

                        // 多世界模式：保存第一任房主的配置
                        if (_config.MultiWorldEnabled)
                        {
                            _firstHostConfig = hostConfig;
                            _logger.LogInformation("[联机] 多世界模式：已保存第一任房主配置");
                        }

                        _logger.LogInformation(
                            "[联机] 已同步房主配置：最小距离={Dist}，快速同步点抢报启用={FastEn}，路径距离阈值={FastDist:F1}米，传送延迟={FastDelay}ms，落后追赶阈值={Lag}段",
                            hostConfig.SyncPointMinDistance,
                            _config.FastSyncPointEnabled, _config.FastSyncPathingDistance, _config.FastSyncTeleportLoadingDelayMs, _config.LagSegmentThreshold);
                    }
                    else
                    {
                        // 多世界模式下配置同步失败是严重错误，必须终止
                        if (_config.MultiWorldEnabled || BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive)
                        {
                            _logger.LogError("[联机] 成员连续 3 次未取得房主配置，无法确认本轮使用的设置，结束组队准备");
                            _worldStateMonitor.IsPartyPhase = false;
                            MarkPartyFailed("无法获取房主配置");
                            return;
                        }
                        throw new HoeingStartupException("线路整包身份", "无法获取房主配置，不允许使用本地配置代替本轮 pin");
                    }

                    // 加入世界前先确认自己在房间花名册，掉了就用房间码重新加入（网络抖动容错）
                    HoeingStartupBoundary.RequireConfirmed(await client.EnsureInRoomAsync(_ct), "房间成员登记", _ct);
                    await RequireWorldPlanTargetAsync(client, _ct);

                    if (_pot != null)
                    {
                        if (hostUid != _pot.Round.HostUid || client.HostPlayerUid != hostUid || client.IsHost)
                            throw new HoeingStartupException("罐子组队", "实际房主 UID 不符，未申请进入世界");
                        await RequirePotWorldAsync(solo: true, _ct);
                        _pot.Party = _potWindow;
                    }
                    _logger.LogInformation("[联机] 当前为成员，尝试加入房主世界，房主 UID: {Uid}", AutoPartyTask.MaskUid(hostUid));
                    var joinOk = await autoParty.JoinHostWorldAsync(hostUid, _ct);
                    if (joinOk)
                    {
                        if (_pot != null) await VerifyPotHostAsync(autoParty);
                        _logger.LogInformation("[联机] 已进入房主世界，等待所有人就绪...");

                        if (client.NegotiatesPlayerStandby)
                        {
                            await ReportHostWorldMemberJoinedAsync(client);
                            if (!_hostWorldRoom) _worldStateMonitor.IsPartyPhase = false;
                            // 执行前查询封存的执行名册及路线，不依赖全员入世界广播一定到达。
                        }
                        else
                        {
                            // 先注册 AllWorldJoined 监听，再上报，避免信号在上报和等待之间丢失
                            var waitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            Action handler = () => waitTcs.TrySetResult(true);
                            client.AllWorldJoined += handler;
                            try
                            {
                                await HoeingStartupBoundary.WaitForWorldReadyAsync(waitTcs,
                                    token => client.ReportWorldJoinedAsync(token),
                                    TimeSpan.FromSeconds(_config.PartyTimeoutSeconds), _ct);
                                _logger.LogInformation("[联机] 所有人已就绪，开始锄地");
                            }
                            finally
                            {
                                client.AllWorldJoined -= handler;
                            }
                            _worldStateMonitor.IsPartyPhase = false;
                        }
                    }
                    else
                    {
                        _logger.LogError("[联机] 加入房主世界失败，停止联机锄地");
                        _worldStateMonitor.IsPartyPhase = false;
                        MarkPartyFailed("加入房主世界失败");
                        _multiplayerCoordinator?.Degrade("加入房主世界失败");
                        return;
                    }
                }
            }

            await RequireStartupAdmissionAsync(client, _ct);

            // 注入到执行引擎
            _executionEngine?.SetCoordinator(_multiplayerCoordinator);
            _executionEngine?.SetWorldStateMonitor(_worldStateMonitor);
            _logger.LogInformation("[联机] 初始化完成，房间码：{Code}", _config.CurrentRoomCode);

            // 房主路径：开锄前锁定房间，从此服务端拒绝非重连新玩家（spec lock-room-after-start §4.2 / bugfix §2.8）
            // 成员路径不调（成员无房主权限，调了服务端也会拒）
            if (client.IsHost && (!client.NegotiatesPlayerStandby || _config.MultiWorldEnabled))
            {
                var requireRoundOrder = _worldStartPlan == null && _config.MultiWorldEnabled
                    && HasRoundOrderWhitelist(_firstHostConfig?.RoomWhitelist);
                if (requireRoundOrder || client.NegotiatesPlayerStandby)
                    await client.MarkFrozenRoomStartedAsync(_ct, RequiredWorldParticipants != null, requireRoundOrderStartup: requireRoundOrder);
                else
                    await LockCurrentHoeingRoomAsync(client);
            }

            // 只有走到这里（所有组队/加入/等待环节均未提前 return）才算组队成功，允许后续开锄。
            // 任何失败/降级/超时路径都在上方提前 return，本标志保持 false，RunTask 据此拦截开锄。
            _multiplayerPartyReady = true;

            // 锄地房间信号：已成功加入联机锄地房间（IsInRoom=true）即视为"锄地中"，
            // 立即同步全局进度载体，供 IPC task.status 读取。离开房间由 Start finally 的 Clear() 复位。
            if (!_standbyOnly)
            {
                lock (AutoHoeingProgress.Sync) AutoHoeingProgress.IsRunning = true;
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ex is HoeingStartupException or GameResourceUpdateTimeoutException) throw;
            _logger.LogError(ex, "[联机] 本机作为{Role}准备组队时出错。原因：{Reason}",
                _config.MultiplayerRole == "member" ? "成员" : "房主", ex.Message);
            if (_worldStateMonitor != null) _worldStateMonitor.IsPartyPhase = false;
            // 手动停止（OperationCanceledException）不标记组队失败——Start 尾部 userCancelled 会兜底不重开。
            if (ex is not OperationCanceledException)
                MarkPartyFailed(ex.Message);
        }
    }

    /// <summary>
    /// 尝试启动联机助手（MultiplayerHoeingAssistant.exe）。启动失败不抛异常，仅记日志。
    /// </summary>
    private void TryLaunchAssistant()
    {
        try
        {
            var assistantPath = Path.Combine(AppContext.BaseDirectory, @"Tools\MultiplayerHoeingAssistant\MultiplayerHoeingAssistant.exe");
            if (File.Exists(assistantPath))
            {
                var process = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = assistantPath,
                        Arguments = "--minimized",
                        UseShellExecute = true
                    }
                };
                process.Start();
                _logger.LogInformation("[联机] 已自动启动联机助手（最小化）");
                // 注意：此处不再置任何"助手已接管"标志（IsMultiplayerAssistantActivated 已拆除）——
                // "助手进程存在"不等于"助手会驱动一条龙后续组"，接管判定以批次名单（RunnerContext.BatchGroupNames）为准。
            }
            else
            {
                _logger.LogWarning("[联机] 联机助手不存在，无法自动启动: {Path}", assistantPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 自动启动联机助手失败");
        }
    }

    /// <summary>
    /// 联机前准备：切换队伍和角色
    /// </summary>
    private async Task PrepareMultiplayerPartyAndAvatar()
    {
        if (!_config.MultiplayerEnabled)
        {
            return;
        }
        
        _logger.LogInformation("[联机] 开始准备联机队伍和角色");

        // 0a. 设置世界权限为确认后才能加入
        await SetWorldPermissionToConfirmJoin();
        
        // 1. 切换队伍
        if (!string.IsNullOrEmpty(_config.MultiplayerPartyName))
        {
            await SwitchMultiplayerParty();
        }
        
        // 2. 切换角色
        if (!string.IsNullOrEmpty(_config.MultiplayerStartAvatarName))
        {
            await SwitchMultiplayerAvatar();
        }

        // 2.5 开锄前换武器（hoeing-multiplayer-preswitch-weapon）：仅首轮、切队+切角色之后执行。
        // 多世界轮换后续轮次 _preSwitchWeaponDone 已为真 → 跳过（不重复换武器）。
        if (!_preSwitchWeaponDone)
        {
            await ExecutePreSwitchWeaponAsync();
            _preSwitchWeaponDone = true; // 无论是否有可执行行都置真，避免后续轮次重复判定
        }

        _logger.LogInformation("[联机] 队伍和起始角色的准备步骤已结束");
    }

    /// <summary>
    /// 切换联机队伍（带重试）
    /// </summary>
    private async Task SwitchMultiplayerParty()
    {
        // 避免重复切换队伍
        if (_teamAlreadySwitched)
        {
            _logger.LogInformation("[联机] 队伍已切换过，跳过重复切换");
            return;
        }
        
        bool switchSuccess = false;
        
        for (int retry = 1; retry <= 5; retry++)
        {
            bool attemptFailed = false;
            try
            {
                switchSuccess = await new SwitchPartyTask().Start(_config.MultiplayerPartyName, _ct);
                if (switchSuccess)
                {
                    _logger.LogInformation("[联机] 切换队伍成功（第{N}次尝试）", retry);
                    _teamAlreadySwitched = true; // 标记已切换
                    break;
                }

                // Start() 返回 false 也算本次失败
                attemptFailed = true;
            }
            catch (Exception ex)
            {
                // 战斗中打不开队伍界面会抛 PartySetupFailedException，
                // 与返回 false 统一当作"本次换队失败"处理，走同一兜底分支
                attemptFailed = true;
                if (ex is not OperationCanceledException || !_ct.IsCancellationRequested)
                    _logger.LogWarning(ex, "[联机] 切换到队伍 {Party} 时出错（第 {N}/5 次）。原因：{Reason}", _config.MultiplayerPartyName, retry, ex.Message);
            }

            // 本次失败（无论 false 还是抛异常）且仍有重试机会：
            // 第 1 次失败起，每次失败都先传送七天神像再重试（传送时世界时停，战斗不阻挡传送）
            if (SwitchPartyRetryDecisions.ShouldTeleportBeforeRetry(retry, attemptFailed))
            {
                if (!_ct.IsCancellationRequested)
                    _logger.LogWarning("[联机] 第 {N}/5 次切换队伍未成功，尝试传送至七天神像后重试", retry);
                try
                {
                    await new TpTask(_ct).TpToStatueOfTheSeven(requireLoadingScreen: true);
                    await Task.Delay(1000, _ct);
                }
                catch (Exception ex)
                {
                    // 传送失败仅告警，不中断；靠后续重试 + 战斗自然结束兜底
                    if (ex is not OperationCanceledException || !_ct.IsCancellationRequested)
                        _logger.LogWarning(ex, "[联机] 换队前传送七天神像失败。原因：{Reason}", ex.Message);
                }
            }
        }
        
        if (!switchSuccess)
        {
            if (!_ct.IsCancellationRequested)
                _logger.LogWarning("[联机] 5 次尝试后仍未能切换到队伍 {Party}，将使用当前队伍继续", _config.MultiplayerPartyName);
        }
        else
        {
            await Task.Delay(500, _ct); // 等待队伍切换完成
        }
    }

    /// <summary>
    /// 切换联机角色（带重试）
    /// </summary>
    private async Task SwitchMultiplayerAvatar()
    {
        bool avatarSwitchSuccess = false;
        
        for (int retry = 1; retry <= 3; retry++)
        {
            try
            {
                // 获取当前战斗场景
                using var ra = CaptureToRectArea();
                var combatScenes = new CombatScenes().InitializeTeam(ra);
                
                if (combatScenes.CheckTeamInitialized())
                {
                    // 通过角色名称查找角色
                    var targetAvatar = combatScenes.SelectAvatar(_config.MultiplayerStartAvatarName);
                    
                    if (targetAvatar != null)
                    {
                        // 尝试切换到该角色
                        if (targetAvatar.TrySwitch(10))
                        {
                            avatarSwitchSuccess = true;
                            _logger.LogInformation("[联机] 切换到角色[{Name}]成功（第{R}次尝试）", 
                                _config.MultiplayerStartAvatarName, retry);
                            break;
                        }
                    }
                    else
                    {
                        // 当前队伍没有该角色，切换到1号位
                        _logger.LogWarning("[联机] 当前队伍没有角色[{Name}]，切换到1号位角色", 
                            _config.MultiplayerStartAvatarName);
                        var firstAvatar = combatScenes.SelectAvatar(1);
                        if (firstAvatar.TrySwitch(10))
                        {
                            avatarSwitchSuccess = true;
                            _logger.LogInformation("[联机] 切换到1号位角色[{Name}]成功", firstAvatar.Name);
                            break;
                        }
                    }
                }
                
                if (retry < 3)
                {
                    _logger.LogWarning("[联机] 切换角色失败（第{N}次尝试），1秒后重试", retry);
                    await Task.Delay(1000, _ct);
                }
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException || !_ct.IsCancellationRequested)
                    _logger.LogWarning(ex, "[联机] 切换到起始角色 {Avatar} 时出错（第 {N}/3 次）。原因：{Reason}", _config.MultiplayerStartAvatarName, retry, ex.Message);
                if (retry < 3)
                {
                    await Task.Delay(1000, _ct);
                }
            }
        }
        
        if (!avatarSwitchSuccess)
        {
            if (!_ct.IsCancellationRequested)
                _logger.LogWarning("[联机] 3 次尝试后仍未确认角色切换成功，继续使用当前出场角色（配置的起始角色为 {Avatar}）", _config.MultiplayerStartAvatarName);
        }
    }

    /// <summary>
    /// 开锄前换武器编排（hoeing-multiplayer-preswitch-weapon）：
    /// Row1 -> Row2 顺序，仅处理 Row_Enabled 行（勾选且 Character/Weapon 非空，不去重）；
    /// 每行用其 6 参数作 settings 覆盖构造 OcrSwitchWeaponTask 并 Start(ct)；
    /// 全部完成后切回 MultiplayerStartAvatarName（仅当至少执行过一行）。
    /// 单行非取消异常记 LogWarning 不阻断后续行与开锄；OperationCanceledException 透传不吞。
    /// </summary>
    private async Task ExecutePreSwitchWeaponAsync()
    {
        var enabledRows = _preSwitchWeaponRows
            .Where(r => Multiplayer.PreSwitchWeaponDecisions.IsRowEnabled(r))
            .ToList();
        if (enabledRows.Count == 0)
        {
            _logger.LogInformation("[开锄前换武器] 无启用行，跳过");
            return; // 无行执行 → 不额外切回起始角色
        }

        bool anyExecuted = false;
        foreach (var row in enabledRows)
        {
            _ct.ThrowIfCancellationRequested(); // 取消透传，停止后续行
            try
            {
                var rowSettings = Multiplayer.PreSwitchWeaponDecisions.BuildRowSettingsDict(row);
                _logger.LogInformation("[开锄前换武器] 为角色[{Char}]换武器[{Weapon}]", row.Character, row.Weapon);
                await new OcrSwitchWeapon.OcrSwitchWeaponTask(_partyConfig, rowSettings, _groupName).Start(_ct);
                anyExecuted = true;
            }
            catch (OperationCanceledException)
            {
                throw; // 取消异常不吞，透传中断
            }
            catch (Exception ex)
            {
                // 单行换武器失败记结构化警告日志，不阻断后续行与开锄流程
                _logger.LogWarning(ex, "[开锄前换武器] 角色[{Char}]换武器失败，跳过该行继续", row.Character);
            }
        }

        // 至少执行过一行 → 切回联机起始角色（复用现有联机切角色能力，含重试/兜底）
        if (anyExecuted && !string.IsNullOrEmpty(_config.MultiplayerStartAvatarName))
        {
            try
            {
                _ct.ThrowIfCancellationRequested();
                await SwitchMultiplayerAvatar();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 切回起始角色非取消异常记日志后继续后续联机流程（开锄阶段本身也有角色识别兜底）
                _logger.LogWarning(ex, "[开锄前换武器] 切回起始角色失败，继续后续联机流程");
            }
        }
    }

    private async Task RunTask()
    {
        // 1. 加载配置
        var accountName = string.IsNullOrEmpty(_config.AccountName) ? "默认账户" : _config.AccountName;
        if (_pot == null) LoadGroupSettings(accountName, _config.MultiplayerEnabled);

        // hoeing-multiplayer-account-name-config：任务启动即确保账户 CD 记录文件存在。
        // 无论单机/联机、房主/成员，新账户名一经运行即在 records 目录生成 {账户名}.json，
        // 不再依赖"某条路线成功跑完才写盘"（联机被踢/中断时那条路径不会触发）。
        _cdManager.Load(_dataDir, accountName);
        if (_pot?.IsHost == true && _pot.Plan == null)
        {
            if (!_cdManager.LoadSucceeded) throw new HoeingStartupException("罐子线路", "本机房主 CD 无法读取");
            var preview = LoadRoutesBasedOnConfig();
            CheckPotPackage(SelectHostWorldRoutes(preview, preview: true));
        }
        if (!_standbyOnly && _pot == null) _cdManager.EnsureFileExists();

        // 2. 解析时间限制
        _timeChecker.ParseRestrictions(_config.NoRunPeriod);

        // 3. 加载怪物信息
        var monsterInfoPath = Path.Combine(_dataDir, "assets", "monsterInfo.json");
        // 联机的实际房主配置尚未同步：固定线路不依赖怪物表，普通选线在准备时严格要求。
        if (!_config.MultiplayerEnabled && _pot == null) _monsterRepo.Load(monsterInfoPath);

        // 3.5 初始化并发服务。罐子待机房主不加载拾取、异常、料理模板，也不创建执行引擎。
        if (_pot?.IsStandby != true)
        {
            var assetsDir = Path.Combine(_dataDir, "assets");
            _pickupService.LoadTemplates(assetsDir, _config.PickupMode);
            if (_pot != null && _config.PickupMode.Contains("模板匹配") && !_pickupService.HasPickupTemplates)
                throw new HoeingMissingResourceException("本机缺少当前拾取方式所需的锄地拾取模板，未开采");
            _anomalyDetector.LoadTemplates(assetsDir);
            _blacklistManager.Load(_dataDir, accountName);
            _blacklistManager.LoadItemFullTemplate(assetsDir);
            _cookingService.LoadTemplates(assetsDir);
            _executionEngine = new RouteExecutionEngine(
                _pickupService, _anomalyDetector, _dumperService, _blacklistManager, _config, _partyConfig);

            _perRouteSwitchProvider = new Multiplayer.PerRouteSwitchRolesProvider(
                _perRouteSwitchRoles, _partyConfig, _groupName, _logger);
            _executionEngine.SetPerRouteSwitchProvider(_perRouteSwitchProvider);
        }
        if (_pot?.IsSolo == true)
        {
            await RequirePotWorldAsync(solo: true, _ct);
            _pot.Party = _potWindow;
        }

        // 联机模式初始化
        if (_config.MultiplayerEnabled)
        {
            // 联机锄地第一时间：自动启动联机助手（如果配置了自动启动）
            if (_config.AutoLaunchAssistant)
            {
                TryLaunchAssistant();
            }

            // 联机模式下禁用自动领取派遣，避免打断锄地流程
            // （_partyConfig 为 null 时由 RouteExecutionEngine 在每条路线执行前处理）
            if (_partyConfig != null)
                _partyConfig.DisableAutoFetchDispatch = true;

            // 任务最开始：检测当前是否在多人联机世界（前一次任务残留），如是则先退出。
            // 必须在所有联机准备步骤之前一次性做完，且只做一次——
            // 否则放在 PrepareMultiplayerPartyAndAvatar 里会被多世界每一轮重复调用，
            // 把刚刚 WaitForMembersAsync 拉进来的成员误当残留踢出去。
            await EnsureInOwnWorldBeforeMultiplayerAsync();
            if (_pot != null) await RequirePotWorldAsync(solo: true, _ct);

            // 联机前准备：切换队伍和角色
            await PrepareMultiplayerPartyAndAvatar();

            await InitializeMultiplayerAsync();

            if (_worldPlanNoWorkConfirmed)
            {
                if (_pot?.Plan != null) _pot.Finish("noRoutes", "本组所有指定世界都没有可执行的传奇线路");
                _mainExecutionReturned = true;
                return;
            }

            // 组队守卫（方案A）：只要联机组队没有达到"可开锄"状态（连接失败 / 加入房间失败 /
            // 拿不到房主 UID / 房主未就绪超时 / 加入房主世界失败 / 等待全员就绪超时 / 初始化异常等），
            // 一律不进入锄地，杜绝成员在自己世界单跑、房主未满员被动开跑。
            // 例外：单人调试模式（SoloDebugMode）是开发者故意独自跑线路，组队本就不会满员，必须放行。
            // 注意：房主主动"立即开始(当前人数)" / ESC 跳过 / 超时按现有人数锄地 这三条属于人为选择，
            // 它们走的是 WaitForMembersAsync 正常返回 + 成功走到 InitializeMultiplayerAsync 末尾，
            // _multiplayerPartyReady 为 true，不受本守卫影响。
            if (!_multiplayerPartyReady && (!_config.SoloDebugMode
                || BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive))
            {
                if (!_ct.IsCancellationRequested)
                    _logger.LogError("[联机] 组队未成功，本机不会开始跑线。原因：{Reason}", _stopReason ?? "未取得全员就绪确认");
                if (_worldStateMonitor != null) _worldStateMonitor.IsPartyPhase = false;
                _ct.ThrowIfCancellationRequested();
                // Start.finally 统一按监测、协调器、连接的顺序释放，不能在这里丢失清理责任。
                throw new HoeingStartupException("联机初始化", _stopReason ?? "未达到全员就绪条件");
            }

            // kazuha-declare-after-team-switch: 合法声明窗口
            // 时序保证：PrepareMultiplayerPartyAndAvatar 已返回（tTeam ≤ tCall）
            //         + InitializeMultiplayerAsync 内 _multiplayerCoordinator 已构造（tCoord ≤ tCall）
            //         + 第一条路线尚未开锄（tCall < tRoute）
            // 多世界第 1 轮幂等：本调用 + RunMultiWorldAsync round==0 内同名调用，由服务端 Hub 幂等检查保证安全
            if (!_hostWorldRoom) await DeclareKazuhaCapabilityIfPresentAsync(_ct);

            // 多世界模式：循环执行多轮
            if (_config.MultiWorldEnabled && _coordinatorClientRef != null)
            {
                // 在进入多世界循环前先加载 CD 记录（单世界路径在下面加载，多世界需要在这里加载）
                _cdManager.Load(_dataDir, accountName);
                await RunMultiWorldAsync(accountName);
                if (_pot?.Plan != null && _completedNormally && !_expCapStopTriggered) _pot.CompleteChuanSan(expCap: false);
                // 主执行已返回：此后进入收尾期，被动中止信号（Offline/RoomClosed/协同中止广播）不再强制重开
                // （hoeing-multiplayer-coordinated-abort-restart，见 MarkCoordinatedRestartRequired 门控）。
                _mainExecutionReturned = true;
                return;
            }
        }

        // 4. 加载CD记录
        _cdManager.Load(_dataDir, accountName);
        if (_pot?.IsHost == true && !_cdManager.LoadSucceeded)
            throw new HoeingStartupException("罐子线路", "未能重新确认房主 CD，不能按空记录执行");

        // 5. 构建分组标签
        var groupTags = BuildGroupTags();

        if (_hostWorldRoom)
            await RunHostWorldAsync(accountName, groupTags, _coordinatorClientRef!.IsHost);
        else
            await RunSingleWorldAsync(accountName, groupTags);

        // 主执行已返回：此后进入收尾期，被动中止信号（Offline/RoomClosed/协同中止广播）不再强制重开
        // （hoeing-multiplayer-coordinated-abort-restart，见 MarkCoordinatedRestartRequired 门控）。
        _mainExecutionReturned = true;

        // 防线 B 不在此置位（hoeing-guard-false-restart-on-normal-close 缺陷 2）：
        // RunSingleWorldAsync / ProcessRoutesByGroup 内有多条"正常 return 但并未跑完"的路径
        // （成员等房主路线列表超时 90s、路线一致性校验失败、变体 schema 校验失败、
        //  服务端不支持变体、线路同步协调 Abort、固定调试线路无文件……），
        // 它们均不抛异常，方法照常返回，此处无法区分"跑完"与"中途放弃"，置位必然误发完工单。
        // 单世界正常跑完时未执行线路数天然为 0，防线 A 已足够识别，无需完工单。

        if (_pot != null)
        {
            if (!_completedNormally || _expCapStopTriggered)
                throw new HoeingStartupException("罐子采集", _stopReason ?? "未取得本轮完整执行凭证");
            _pot.Complete(_potEmpty);
            return; // 退队统一在本次独立作业内进行，不能用原生返回或关房当作退队证明。
        }

        // 联机模式任务结束：成员退回自己的世界
        if (_config.MultiplayerEnabled && _coordinatorClientRef != null)
        {
            var isMember = _config.MultiplayerRole == "member";
            if (isMember && !(_hostWorldRoom && _expCapStopTriggered))
            {
                _logger.LogInformation("[联机] 任务结束，成员退回自己的世界");
                try
                {
                    var autoParty = new AutoPartyTask();
                    var left = await autoParty.LeaveWorldAsync(_ct);
                    if (!left)
                        _logger.LogWarning("[联机] 退出世界未确认成功");
                }
                catch (Exception ex) { _logger.LogWarning(ex, "[联机] 退出世界失败，忽略"); }
            }
        }
    }

    /// <summary>
    /// 多世界连续锄地：按玩家列表顺序，每轮换一个房主，共 MultiWorldCount 轮
    /// </summary>
    private async Task RunMultiWorldAsync(string accountName)
    {
        var client = _coordinatorClientRef!;

        // 已确认的世界计划、有白名单的逐家路径、空白名单兼容路径，按此顺序选择。
        var snapshot = _worldStartPlan?.Players ?? new List<PlayerInfo>(client.CurrentPlayerList);
        var initialHostUid = client.HostPlayerUid;
        _isInitialHost = _worldStartPlan == null ? client.IsHost : _worldStartPlan.InitialHostUid == _config.PlayerUid;
        var resumeOrderSignature = MultiWorldResumeDecisions.ComputeOrderSignature(snapshot.Select(p => p.PlayerUid));
        bool confirmedWhitelistOrder = false;
        List<string>? authoritativeUids = null;
        if (_worldStartPlan != null)
        {
            authoritativeUids = _worldStartPlan.RemainingHostUids;
            if (authoritativeUids.Count == 0)
                throw new InvalidOperationException("已确认的多世界开锄计划未提供待执行世界");
        }
        else if (_firstHostConfig == null || HasRoundOrderWhitelist(_firstHostConfig.RoomWhitelist))
        {
            var epoch = client.CurrentRoomEpoch;
            try
            {
                if (_firstHostConfig == null)
                    throw new InvalidOperationException("未确认房主白名单配置");
                // A peer might leave the source immediately after all confirmations.
                _worldStateMonitor?.BeginRoundSwitch(120);
                authoritativeUids = await client.ConfirmWhitelistRoundOrderAsync(snapshot, initialHostUid, _config.MultiWorldCount, _ct);
                _manualFrozenParty = snapshot.Select(p => p.PlayerUid).ToArray();
                confirmedWhitelistOrder = true;
            }
            catch (Exception ex) when (!_ct.IsCancellationRequested)
            {
                const string reason = "无法确认全员采用同一份白名单轮换顺序";
                _logger.LogWarning(ex, "[多世界] {Reason}", reason);
                MarkPartyFailed(reason);
                if (epoch.HasValue)
                {
                    try { await client.ReportCoordinatedAbortAsync(reason, epoch); }
                    catch (Exception reportError) { _logger.LogWarning(reportError, "[多世界] 白名单轮换中止上报失败"); }
                }
                throw new InvalidOperationException(reason, ex);
            }
        }
        else if (!string.IsNullOrEmpty(_config.PlayerUid))
        {
            // 短重试给房主 MarkRoomStarted 留时间（成员可能早于房主生成序列），最多 ~3s。
            for (int i = 0; i < 6; i++)
            {
                authoritativeUids = await client.GetRoundHostOrderAsync();
                if (authoritativeUids != null && authoritativeUids.Count > 0) break;
                await Delay(500, _ct);
            }
        }

        var playerOrder = !confirmedWhitelistOrder && client.UsesV1WorldPlanServer
            ? RoundHostOrderClientMapping.BuildV1PlayerOrder(snapshot, authoritativeUids, initialHostUid, _config.MultiWorldCount)
            : RoundHostOrderClientMapping.BuildPlayerOrder(snapshot, authoritativeUids);
        if (RoundHostOrderClientMapping.UsedAuthoritative(authoritativeUids))
        {
            _logger.LogInformation("[多世界] 采用服务端权威轮换序列（{N} 项）: {Order}",
                playerOrder.Count, string.Join(" → ", playerOrder.Select(p => p.PlayerName)));
        }
        else
        {
            // 降级：旧服务端 / 未填 UID / 未生成 → 本地快照（后续掉线不影响已锁定顺序）。
            _logger.LogWarning("[多世界] 服务端未返回轮换序列，降级本地 CurrentPlayerList 快照（{N} 人）", playerOrder.Count);
        }

        if (playerOrder.Count == 0)
        {
            if (snapshot.Count > 0 && authoritativeUids is { Count: > 0 })
            {
                _completedNormally = true;
                if (_isInitialHost)
                {
                    _multiWorldProgressStore.Load(_dataDir, accountName);
                    _multiWorldProgressStore.Clear();
                }
                _logger.LogInformation("[多世界续跑] 原计划的世界已全部完成，不增加计划外世界");
                await LeaveCurrentWorldAsync(client.IsHost, client);
                return;
            }
            _logger.LogWarning("[多世界] 玩家列表为空，仅执行第1轮");
            if (_hostWorldRoom) await RunHostWorldAsync(accountName, BuildGroupTags(), client.IsHost);
            else await RunSingleWorldCoreAsync(accountName);
            return;
        }

        // 进入真多世界轮次循环：防线 B 完工单（allRoundsCompleted → _completedNormally）覆盖所有正常收尾，
        // 守护块据此关闭防线 A（hoeing-multiplayer-coordinated-abort-restart）。
        _multiWorldRoundLoopEngaged = true;

        // 轮数 = min(配置轮数, 实际玩家数)，超出玩家数的轮数没有意义
        var totalRounds = Math.Min(_config.MultiWorldCount, playerOrder.Count);
        if (totalRounds < _config.MultiWorldCount)
            _logger.LogWarning("[多世界] 配置轮数({Cfg})超过实际玩家数({N})，实际执行 {Total} 轮",
                _config.MultiWorldCount, playerOrder.Count, totalRounds);

        _logger.LogInformation("[多世界] 共 {Total} 轮，轮换顺序: {Players}",
            totalRounds, string.Join(" → ", playerOrder.Select(p => p.PlayerName)));

        // 重开续跑：加载本地进度 + 计算当前轮换序列签名（hoeing-multiworld-host-restart-resume-round）
        _multiWorldProgressStore.Load(_dataDir, accountName);
        // 签名使用全员名册，不能用裁剪后的剩余房主序列。

        // 组队完成时仍在初始房主世界；续跑首项换了房主，必须先正常退组再进入目标世界。
        bool switchBeforeFirstRound = !string.IsNullOrEmpty(initialHostUid)
            && !string.Equals(playerOrder[0].PlayerUid, initialHostUid, StringComparison.Ordinal);
        if (switchBeforeFirstRound)
        {
            _logger.LogInformation("[多世界] 首轮目标不在初始组队世界，转入 {Host}", playerOrder[0].PlayerName);
            if (!confirmedWhitelistOrder)
            {
                _worldStateMonitor?.BeginRoundSwitch(120);
                await SyncRoundEndAsync(-1, client);
            }
            _ct.ThrowIfCancellationRequested();
            await LeaveCurrentWorldAsync(client.IsHost, client, requireExit: confirmedWhitelistOrder);
            await DisposeRoundCoordinatorAsync();
        }
        else if (confirmedWhitelistOrder)
            _worldStateMonitor?.EndRoundSwitch();

        bool lastRoundAmIHost = client.IsHost;
        // 是否跑满全部轮次（hoeing-guard-false-restart-on-normal-close 防线 B）。
        // 循环内任一 break（会话终止 / 本轮初始化失败）都置 false —— break 只跳出 for，
        // 不跳出方法，若不区分则异常中止也会流到循环外的"完工单"处被误判为正常完成。
        bool allRoundsCompleted = true;
        for (int round = 0; round < totalRounds; round++)
        {
            if (_sessionTerminated || _multiplayerCoordinator?.IsExitTriggered == true)
            {
                _logger.LogWarning("[多世界] 第 {Round}/{Total} 轮开始前联机已停止，跳过剩余轮次。原因：{Reason}",
                    round + 1, totalRounds, _stopReason ?? "本机收到停止信号");
                allRoundsCompleted = false;   // 会话中途终止，未跑满，不发完工单
                break;
            }

            _ct.ThrowIfCancellationRequested();

            var roundHostPlayer = playerOrder[round];
            // 身份判断优先级：UID > 名称 > 列表位置（都为空时用位置，第0个是第1轮房主）
            bool amIHost;
            if (!string.IsNullOrEmpty(_config.PlayerUid))
                amIHost = roundHostPlayer.PlayerUid == _config.PlayerUid;
            else if (!string.IsNullOrEmpty(_config.PlayerName))
                amIHost = roundHostPlayer.PlayerName == _config.PlayerName;
            else
            {
                // UID 和名称都未填，无法可靠判断，降级：只有第1轮的第1个玩家是房主
                amIHost = round == 0 && _config.MultiplayerRole == "host";
                _logger.LogWarning("[多世界] 玩家 UID 和名称均未填写，身份判断可能不准确，建议填写 UID");
            }
            lastRoundAmIHost = amIHost;
            // _isInitialHost 固定为本场发起房主，不能被续跑后的首个目标房主替换。

            _logger.LogInformation("[多世界] 第 {Round}/{Total} 轮，房主: {Host}，我是{Role}",
                round + 1, totalRounds, roundHostPlayer.PlayerName, amIHost ? "房主" : "成员");

            if (round > 0 || switchBeforeFirstRound)
            {
                if (_pot?.Plan != null) await RequirePotWorldAsync(solo: true, _ct);
                // 注意：第 1 轮结束后房主和成员都已通过 LeaveCurrentWorldAsync 主动回到自己世界，
                // 因此本轮开始时 IsInMultiGame 必然为 false，不能在此处用"是否在联机世界"做兜底检测。
                // 成员被踢/掉线的异常场景由 WorldStateMonitor.OnDroppedFromRoom 和 RoomClosed 事件兜底。

                // === 在自己世界内强制切回 MultiplayerStartAvatarName ===
                // 游戏机制：访客在房主世界只能操控进世界瞬间的活跃角色。前一轮锄完时活跃角色
                // 可能不是 MultiplayerStartAvatarName（典型为辅助角色），导致本轮做客时该角色不在场。
                // 必须在 SetupNextRoundAsync 加入新房主世界之前，在自己世界内强制切回 MultiplayerStartAvatarName。
                // 详见 design.md §1 / bugfix.md 2.1 / 2.2 / 2.7
                _teamAlreadySwitched = false;
                _logger.LogInformation("[多世界] 第 {Round} 轮组队前，本机先在自己的世界检查配置的队伍和起始角色", round + 1);
                await PrepareMultiplayerPartyAndAvatar();

                // 非第一轮：需要重新组队进入新房主的世界，并重新加载 CD
                // 抑制墙钟兜底按集合点超时联动（PartyTimeoutSeconds + 余量，Resolve 内叠加）：
                // SetupNextRoundAsync 内部多处等待（WaitForMembers / AllJoined / HostReady）均以
                // PartyTimeoutSeconds 为单次超时，故兜底以同一量级 + 余量作上界，避免误杀重组队长等待。
                // 但 PartyTimeoutSeconds 可能被用户设得很长（如 3600s），钳到 120s 安全下限，保证
                // 墙钟兜底至少能覆盖 WaitForMembers 的 120s 最小超时，同时避免 3660s 的不合理兜底。
                var roundSwitchTimeout = Math.Max(120, _config.PartyTimeoutSeconds);
                _worldStateMonitor?.BeginRoundSwitch(roundSwitchTimeout);
                var setupGroupTags = BuildGroupTags();
                var setupOutcome = await SetupNextRoundAsync(round, roundHostPlayer, amIHost, client, snapshot.Count, setupGroupTags);
                _worldStateMonitor?.EndRoundSwitch();

                _multiplayerCoordinator?.ResetForNewRound();
                if (setupOutcome == RoundSetupOutcome.Abort || _multiplayerCoordinator == null)
                {
                    if (_ct.IsCancellationRequested)
                        _logger.LogInformation("[多世界] 第 {Round} 轮组队期间收到停止信号，结束后续轮次", round + 1);
                    else
                        _logger.LogError("[多世界] 第 {Round} 轮组队未就绪，停止后续轮次。原因：{Reason}", round + 1, _stopReason ?? "未取得组队确认");
                    // 尝试回到自己世界，避免卡在别人世界
                    try { await LeaveCurrentWorldAsync(amIHost, client); }
                    catch (Exception ex) { _logger.LogWarning(ex, "[多世界] 离开世界失败，忽略"); }
                    allRoundsCompleted = false;   // 本轮初始化失败，未跑满，不发完工单
                    break;
                }
                _cdManager.Load(_dataDir, accountName);
            }

            // 第 1 轮：在 if (round > 0) 分支没走过 Prepare，由这里调（在自己世界内）
            // 第 N+1 轮（round > 0）：if (round > 0) 分支开头已经调过 Prepare，这里跳过避免重复
            //                       —— 重复调会在房主世界内尝试切换（无效且会触发游戏内 UI 干扰）
            // 详见 design.md §2 / bugfix.md 2.4
            if (round == 0 && !switchBeforeFirstRound)
            {
                await PrepareMultiplayerPartyAndAvatar();
            }

            // kazuha-declare-after-team-switch: 合法声明窗口（每轮所有客户端各自识别）
            // 时序保证：本轮 PrepareMultiplayerPartyAndAvatar 已返回（tTeam ≤ tCall）
            //         + _multiplayerCoordinator 已就绪（round==0 由 InitializeMultiplayerAsync 构造，
            //           round>0 由 SetupNextRoundAsync 末尾重建，均早于本调用，tCoord ≤ tCall）
            //         + RunSingleWorldCoreAsync 尚未开锄（tCall < tRoute）
            // 第 1 轮 2 次声明（RunTask 内 + 此处 round==0）由服务端 Hub 幂等检查保证安全
            if (!_hostWorldRoom) await DeclareKazuhaCapabilityIfPresentAsync(_ct);

            // 执行本轮锄地
            var groupTags = BuildGroupTags();
            var roundContext = new MultiWorldRoundContext
            {
                Round1Based = round + 1,
                TotalRounds = totalRounds,
                HostPlayerName = roundHostPlayer.PlayerName,
            };
            // 初始房间的服务端轮次是 0；切房才调用 ResetForNewWorldRound(round + 1)。
            if (_multiplayerCoordinator != null)
                _multiplayerCoordinator.PositionRendezvousRound = round > 0 || switchBeforeFirstRound ? round + 1 : 0;
            if (_hostWorldRoom) await RunHostWorldAsync(accountName, groupTags, amIHost, roundContext);
            else await RunSingleWorldCoreAsync(accountName, groupTags, roundContext);
            if (_expCapStopTriggered && (_hostWorldRoom || _pot?.Plan != null))
            {
                allRoundsCompleted = false;
                break; // 经验上限是有依据的停止，不把未完成的轮次写作完工。
            }

            if (_pot?.Plan != null)
            {
                EnsureCooperativeExecutionAllowed();
                if (!_standbyOnly && !_hostWorldExecutorReachedEnd)
                    throw new HoeingStartupException("传三", "本轮未确认全部线路完成");
                _pot.RecordWorld(roundHostPlayer.PlayerUid);
            }
            // 重开续跑：本轮锄地核心已完成，发起房主记录该轮房主 UID 并落盘（绝不预写）。
            // 放在 if (round < totalRounds-1) 之前，确保最后一轮也被标记。
            if (_pot?.Plan == null && _isInitialHost && roundHostPlayer.PlayerUid is { Length: > 0 } completedHostUid)
                _multiWorldProgressStore.MarkHostCompleted(completedHostUid, resumeOrderSignature);

            // 本轮结束：全员同步后离开世界（最后一轮不需要离开）
            if (round < totalRounds - 1)
            {
                _logger.LogInformation("[多世界] 第 {Round} 轮锄地完成，等待全员同步", round + 1);
                // 轮次切换期间忽略 WorldStateMonitor 的 IsInMultiGame 检测（需求 2）
                // SyncRoundEndAsync 用固定 120s 构造 SyncBarrier（轮次同步只需等所有人跑完当前轮，
                // 不应使用 PartyTimeoutSeconds 组队超时，用户可能设得很长如 3600s）。
                // 墙钟兜底同样以 120s 为基准 + 60s 余量 = 180s，确保兜底 > 集合点超时。
                _worldStateMonitor?.BeginRoundSwitch(120);
                await SyncRoundEndAsync(round, client);

                // 离开世界：成员先主动离开，房主等待后再关闭房间
                // 这样避免房主关闭房间时成员还在执行 LeaveWorldAsync 的竞态
                await LeaveCurrentWorldAsync(amIHost, client);

                await DisposeRoundCoordinatorAsync();
            }
        }

        // 防线 B：仅"跑满全部轮次"才声明正常完成（hoeing-guard-false-restart-on-normal-close）。
        // break 只跳出 for 不跳出方法，故必须用 allRoundsCompleted 区分：
        //   - 跑满 totalRounds 轮自然结束 → true  → 发完工单
        //   - 会话终止 / 初始化失败 break → false → 不发（守护据未执行线路数正常判定重开）
        //   - 取消异常（掉线触发）        → 直接跳出方法，连这里都到不了 → 不发
        // 必须置于收尾 LeaveCurrentWorldAsync 之前——收尾会触发关房广播写入 _stopReason，
        // 而本标志正是用来让守护无视该 _stopReason 的。
        if (allRoundsCompleted)
        {
            _logger.LogInformation("[多世界] 全部 {Total} 轮锄地完成", totalRounds);
            _completedNormally = true;

            // 重开续跑：整场全部完成，清空本地进度，避免下一整场首启被旧进度污染误跳。
            if (_pot?.Plan == null && _isInitialHost) _multiWorldProgressStore.Clear();
        }
        else
        {
            _logger.LogWarning("[多世界] 未跑满 {Total} 轮即中止，不标记正常完成（守护将按未执行线路数判定是否重开）",
                totalRounds);
        }

        // 任务结束：所有人退回自己的世界
        _logger.LogInformation("[多世界] 任务结束，退回自己的世界");
        try { await LeaveCurrentWorldAsync(lastRoundAmIHost, client); }
        catch (Exception ex) { _logger.LogWarning(ex, "[多世界] 任务结束退出世界失败，忽略"); }
    }

    private async Task DisposeRoundCoordinatorAsync()
    {
        // 清理本轮的 coordinator，下一轮重新建
        if (_multiplayerCoordinator != null)
        {
            // 必须真 Dispose：coordinator 挂在常驻 CoordinatorClient 上的事件订阅
            // （RequestSkipToProgress / CollectiveSkipDegraded / AllReachedExpCap）不解除会逐轮叠加，
            // 第 N 轮同一广播触发 N 次处理（日志 ×N、重复触发协调停止/CloseRoomAsync）。
            await _multiplayerCoordinator.DisposeAsync();

            // 路线边界锚点：先尽力通知服务端取消（否则其余成员要等满锚点超时才会停），再释放订阅
            if (_routeAnchorEnabledThisSession && _routeAnchor != null)
            {
                using var anchorTeardown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await _routeAnchor.CancelAsync("task-teardown", anchorTeardown.Token); }
                catch (Exception __anchorCancelEx)
                {
                    _logger.LogDebug(__anchorCancelEx, "[联机][锚点] 收尾取消失败（已忽略）");
                }
            }
            // 路线边界锚点：同一纪律——订阅挂在 CoordinatorClient 上，不释放会逐轮累积
            _routeAnchor?.Dispose();
            _routeAnchor = null;
            _routeAnchorEnabledThisSession = false;
            _routeAnchorLastBoundary = -1;
            _routeAnchorSkippedSnapshot = 0;
            _multiplayerCoordinator = null;
        }
        _executionEngine?.SetCoordinator(null);
        _executionEngine?.SetWorldStateMonitor(null);
    }

    // A negotiated Legacy decision (including guard restart) always probes the full order.
    // Old on-disk progress is retained for compatibility, never sent as a skip instruction.
    private Task LockCurrentHoeingRoomAsync(CoordinatorClient client)
        => RequiredWorldParticipants == null ? client.MarkRoomStartedAsync()
            : client.MarkFrozenRoomStartedAsync(_ct);

    private static bool HasRoundOrderWhitelist(string? whitelist) =>
        whitelist?.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > 0;

    /// <summary>SetupNextRoundAsync 的结果：决定多世界主循环后续走向。</summary>
    private enum RoundSetupOutcome
    {
        /// <summary>正常完成建房/加入，进入本轮锄地。</summary>
        Proceed,
        /// <summary>建房/配置等致命失败 → 主循环 break（沿用原 _multiplayerCoordinator==null 语义）。</summary>
        Abort,
    }

    /// <summary>
    /// 设置下一轮：新房主创建房间，成员加入
    /// </summary>
    private async Task<RoundSetupOutcome> SetupNextRoundAsync(int round, PlayerInfo roundHostPlayer, bool amIHost,
        CoordinatorClient client, int playerCount, List<List<string>> groupTags)
    {
        try
        {
            var autoParty = new AutoPartyTask(waiting => _worldStateMonitor?.SetLocalResourceUpdateWaiting(waiting))
                { RequireVerifiedApplicant = _pot?.Plan != null };
            var roundRoster = RequiredWorldParticipants ?? _rotationStandbyRoles?.ExecutorUids
                .Concat(_rotationStandbyRoles.StandbyUids ?? []).ToArray();
            var whitelist = string.IsNullOrEmpty(_config.RoomWhitelist)
                ? null
                : _config.RoomWhitelist.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            // 多世界模式下：无论用户是否配置 _config.RoomWhitelist，都必须把"上一轮 client.CurrentPlayerList
            // 中所有非空 PlayerName"自动注入新房间白名单——否则用户白名单为空时新房间裸奔，
            // 任何陌生人都能在 GetOnlineRooms 看到新房间并 JoinRoom（spec lock-room-after-start §5 / bugfix §1.6 / §2.10）。
            // 用户原始白名单（whitelist）取并集保留，确保用户已配置但不在 CurrentPlayerList 中
            // 的玩家不丢失（bugfix §3.13）。
            var allPlayerNames = (_worldStartPlan?.Players ?? client.CurrentPlayerList)
                .Select(p => p.PlayerName)
                .Where(n => !string.IsNullOrEmpty(n));
            List<string> multiWorldWhitelist = whitelist != null
                ? whitelist.Union(allPlayerNames).ToList()
                : allPlayerNames.ToList();
            _logger.LogInformation("[多世界] 第 {Round} 轮白名单（含所有参与玩家）: {List}",
                round + 1, string.Join(", ", multiWorldWhitelist));

            if (amIHost)
            {
                // 我是本轮房主：创建新房间，带重试机制（最多3次）
                _logger.LogInformation("[多世界] 第 {Round} 轮我是房主，创建新房间", round + 1);
                string? newCode = null;
                for (int retry = 1; retry <= 3; retry++)
                {
                    if (_worldPlanAdmission != null && round == 0)
                    {
                        var targetPlan = await client.CreateWorldPlanTargetAsync(_worldPlanAdmission, _ct, _standbyOnly);
                        _worldStartPlan = targetPlan;
                        newCode = targetPlan.TargetRoomCode;
                    }
                    else
                        newCode = await client.CreateRoomAsync(_config.PlayerName, multiWorldWhitelist, _config.PlayerUid,
                            playerCount, _ct, roundRoster, negotiateStandby: CanOfferStandby(isMember: false), standbyOnly: _standbyOnly);
                    if (newCode != null)
                    {
                        _logger.LogInformation("[多世界] 第 {Round} 轮创建房间成功（第{N}次尝试）: {Code}", round + 1, retry, newCode);
                        break;
                    }
                    if (retry < 3)
                    {
                        _logger.LogWarning("[多世界] 第 {Round} 轮创建房间失败（第{N}次尝试），2秒后重试", round + 1, retry);
                        await Task.Delay(2000, _ct);
                    }
                }
                
                if (newCode == null)
                {
                    _logger.LogError("[多世界] 第 {Round} 轮创建房间失败（重试3次后仍失败），终止多世界模式", round + 1);
                    MarkPartyFailed("创建房间失败");
                    return RoundSetupOutcome.Abort;
                }
                AdoptRotatedRoom(client);
                _config.CurrentRoomCode = newCode;
                _logger.LogInformation("[多世界] 新房间码: {Code}", newCode);

                // 重置 WorldJoinedSet，确保新轮次独立计数
                await client.ResetWorldJoinedAsync();
                _logger.LogDebug("[多世界] 第 {Round} 轮已调用服务器的入队记录重置接口", round + 1);

                // 重置多轮世界等待点状态（skip-route-wait-point-report 修复）
                if (client.NegotiatesPlayerStandby) await client.ResetStandbyWorldRoundAsync(round + 1, _ct);
                else await client.ResetForNewWorldRoundAsync(round + 1);
                _logger.LogDebug("[多世界] 第 {Round} 轮已调用服务器的等待点重置接口", round + 1);

                // 上传配置：使用第一任房主的配置（已在第1轮保存）
                if (_firstHostConfig != null)
                {
                    // 房主上传配置，带重试机制（最多3次）
                    bool uploadSuccess = false;
                    for (int retry = 1; retry <= 3; retry++)
                    {
                        try
                        {
                            await client.SetRoomConfigAsync(_firstHostConfig, _ct);
                            uploadSuccess = true;
                            _logger.LogInformation("[多世界] 第 {Round} 轮已上传第一任房主的配置（第{N}次尝试）", round + 1, retry);

                            // kazuha-declare-after-team-switch: 删除此处旧调用——
                            // 此位置只在房主分支触发（成员永远不调用），且早于 line 1647 的 _multiplayerCoordinator 重建。
                            // 新调用点已移至 RunMultiWorldAsync 主循环内 RunSingleWorldCoreAsync 之前，每轮所有客户端都触发。
                            break;
                        }
                        catch (Exception ex)
                        {
                            if (retry < 3)
                            {
                                _logger.LogWarning(ex, "[多世界] 第 {Round} 轮上传配置失败（第{N}次尝试），2秒后重试", round + 1, retry);
                                await Task.Delay(2000, _ct);
                            }
                            else
                            {
                                _logger.LogError(ex, "[多世界] 第 {Round} 轮上传配置失败（重试3次后仍失败），终止多世界模式", round + 1);
                            }
                        }
                    }
                    
                    if (!uploadSuccess)
                    {
                        MarkPartyFailed("上传配置失败");
                        _multiplayerCoordinator = null;
                        return RoundSetupOutcome.Abort;
                    }
                }
                else
                {
                    // 多世界模式下_firstHostConfig为null是严重错误，必须终止
                    _logger.LogError("[多世界] 第 {Round} 轮房主缺少首轮保存的房间配置，无法让全队沿用同一份设置，停止轮换", round + 1);
                    MarkPartyFailed("房主配置丢失");
                    _multiplayerCoordinator = null;
                    return RoundSetupOutcome.Abort;
                }

                await RequireWorldPlanTargetAsync(client, _ct, round);
                await client.ReportHostReadyAsync(_ct);

                var actualCount = await autoParty.WaitForMembersAsync(
                    playerCount, multiWorldWhitelist.ToArray(), client, _config.PartyTimeoutSeconds, _ct, allowSkipWait: roundRoster == null);

                if (actualCount <= 0 || (roundRoster != null && actualCount != playerCount))
                {
                    _logger.LogError("[多世界] 第 {Round} 轮房主组队失败，预期 {Expected} 人（含房主）。结果：{Result}",
                        round + 1, playerCount, actualCount switch
                        {
                            < 0 => "游戏组队界面未就绪",
                            0 => "等待成员入队超时",
                            _ => $"已确认 {actualCount} 人，与固定名单人数不符"
                        });
                    MarkPartyFailed("等待成员超时");
                    return RoundSetupOutcome.Abort;
                }

                if (client.NegotiatesPlayerStandby)
                    await SealHostWorldPartyAsync(client, actualCount, allowCurrentParty: roundRoster == null && actualCount < playerCount);
                else
                {
                // 先注册监听再上报，避免信号在上报和等待之间丢失
                var hostAllJoinedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Action hostAllJoinedHandler = () => hostAllJoinedTcs.TrySetResult(true);
                client.AllWorldJoined += hostAllJoinedHandler;
                try
                {
                    await HoeingStartupBoundary.WaitForWorldReadyAsync(hostAllJoinedTcs,
                        token => client.ReportWorldJoinedAsync(token), TimeSpan.FromSeconds(_config.PartyTimeoutSeconds), _ct);
                    _logger.LogInformation("[多世界] 第 {Round} 轮所有成员已就绪", round + 1);
                }
                finally
                {
                    client.AllWorldJoined -= hostAllJoinedHandler;
                }
                }
            }
            else
            {
                // 我是成员：先找到新房主的房间并加入，再等待就绪
                _logger.LogInformation("[多世界] 第 {Round} 轮我是成员，等待房主 [{Host}] 创建房间",
                    round + 1, roundHostPlayer.PlayerName);

                // 轮询找到新房主的房间并加入
                string? newRoomCode = null;
                var deadline = DateTime.UtcNow.AddSeconds(_config.PartyTimeoutSeconds);
                int attempt = 0;
                while (DateTime.UtcNow < deadline)
                {
                    attempt++;
                    if (_worldPlanAdmission != null && round == 0)
                    {
                        var targetPlan = await client.ReadWorldPlanAsync(_worldPlanAdmission, _ct);
                        if (targetPlan.Stage == "Aborted") throw new InvalidOperationException("本次开队已中止");
                        if (!string.IsNullOrEmpty(targetPlan.TargetRoomCode))
                        {
                            _worldStartPlan = targetPlan;
                            if (await client.JoinRoomAsync(targetPlan.TargetRoomCode, _config.PlayerName, _config.PlayerUid, _ct,
                                    acceptsStandby: CanOfferStandby(isMember: true), standbyOnly: _standbyOnly))
                            { newRoomCode = targetPlan.TargetRoomCode; break; }
                        }
                        await Task.Delay(500, _ct);
                        continue;
                    }
                    var rooms = await client.GetOnlineRoomsAsync();
                    var target = rooms.FirstOrDefault(r =>
                        (!string.IsNullOrEmpty(roundHostPlayer.PlayerUid) && r.HostUid == roundHostPlayer.PlayerUid) ||
                        (roundRoster == null && r.HostName.Equals(roundHostPlayer.PlayerName, StringComparison.OrdinalIgnoreCase)));
                    if (target != null)
                    {
                        _logger.LogInformation("[多世界] 找到新房主 [{Host}] 的房间: {Code}", roundHostPlayer.PlayerName, target.Code);
                        var joined = await client.JoinRoomAsync(target.Code, _config.PlayerName, _config.PlayerUid, _ct,
                            acceptsStandby: CanOfferStandby(isMember: true), standbyOnly: _standbyOnly);
                        if (joined)
                        {
                            newRoomCode = target.Code;
                            _logger.LogInformation("[多世界] 成功加入新房间: {Code}", target.Code);
                            break;
                        }
                        _logger.LogWarning("[多世界] 加入房间 {Code} 失败，重试", target.Code);
                    }
                    else
                    {
                        _logger.LogInformation("[多世界] 未找到新房主 [{Host}] 的房间，等待中...（第{N}次）", roundHostPlayer.PlayerName, attempt);
                    }
                    await Task.Delay(3000, _ct);
                }

                if (newRoomCode == null)
                {
                    _logger.LogError("[多世界] 第 {Round} 轮成员在 {Seconds} 秒内未能加入房主 [{Host}] 的房间，停止轮换",
                        round + 1, _config.PartyTimeoutSeconds, roundHostPlayer.PlayerName);
                    MarkPartyFailed("未找到新房主房间");
                    _multiplayerCoordinator = null;
                    return RoundSetupOutcome.Abort;
                }

                AdoptRotatedRoom(client);
                // 加入房间后立刻发心跳，确保服务器知道成员在线（避免 AllOnlineMembersReported 提前触发）
                await client.SendHeartbeatAsync();
                _logger.LogDebug("[多世界] 第 {Round} 轮成员已调用房间心跳接口", round + 1);

                // 等待房主就绪
                var hostReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Action<bool> readyHandler = ready => { if (ready) hostReadyTcs.TrySetResult(true); };
                client.HostReadyChanged += readyHandler;
                try
                {
                    if (!await client.IsHostReadyAsync(_ct))
                    {
                        using var readyCts = new CancellationTokenSource(TimeSpan.FromSeconds(_config.PartyTimeoutSeconds));
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_ct, readyCts.Token);
                        using var reg = linked.Token.Register(() => hostReadyTcs.TrySetResult(false));
                        while (_pot?.Plan != null && !hostReadyTcs.Task.IsCompleted)
                        {
                            if (await Task.WhenAny(hostReadyTcs.Task, Task.Delay(3000, linked.Token)) == hostReadyTcs.Task) break;
                            if (!linked.IsCancellationRequested && await client.IsHostReadyAsync(linked.Token)) hostReadyTcs.TrySetResult(true);
                        }
                        if (!await hostReadyTcs.Task)
                        {
                            if (_ct.IsCancellationRequested)
                                _logger.LogInformation("[多世界] 第 {Round} 轮收到停止信号，结束等待房主就绪", round + 1);
                            else
                                _logger.LogError("[多世界] 第 {Round} 轮成员等待房主 [{Host}] 就绪超时（{Seconds} 秒），停止轮换",
                                    round + 1, roundHostPlayer.PlayerName, _config.PartyTimeoutSeconds);
                            MarkPartyFailed("等待房主就绪超时");
                            return RoundSetupOutcome.Abort;
                        }
                    }
                }
                finally { client.HostReadyChanged -= readyHandler; }

                // 拉取新配置，带重试机制（最多3次）
                RoomConfig? hostConfig = null;
                for (int retry = 1; retry <= 3; retry++)
                {
                    hostConfig = await client.GetRoomConfigAsync(_ct);
                    if (hostConfig != null)
                    {
                        _logger.LogInformation("[多世界] 第 {Round} 轮成功拉取房主配置（第{N}次尝试）", round + 1, retry);
                        break;
                    }
                    if (retry < 3)
                    {
                        _logger.LogWarning("[多世界] 第 {Round} 轮拉取房主配置失败（第{N}次尝试），2秒后重试", round + 1, retry);
                        await Task.Delay(2000, _ct);
                    }
                }
                
                if (hostConfig != null)
                {
                    RequireMatchingRoomBatch(hostConfig);
                    if (_pot?.Plan != null) _pot.RequireHostSettings(hostConfig);
                    _config.SyncPointMinDistance = hostConfig.SyncPointMinDistance;
                    _config.StartRouteIndex = hostConfig.StartRouteIndex;
                    _config.RouteFilterKeywords = hostConfig.RouteFilterKeywords;
                    // 线路重试模式关键词房主同步（hoeing-multiplayer-route-retry-mode §0 / EB-v2-4）
                    _config.RouteRetryModeKeywords = hostConfig.RouteRetryModeKeywords;
                    _config.UseFixedDebugRoutes = hostConfig.UseFixedDebugRoutes;
                    _config.FixedDebugRoutePath = hostConfig.FixedDebugRoutePath;
                    _config.DebugMode = hostConfig.DebugMode;
                    _config.EnableKazuhaSync = hostConfig.EnableKazuhaSync;
                    _config.KazuhaSyncWaitSeconds = hostConfig.KazuhaSyncWaitSeconds;
                    _config.KazuhaSyncTimeoutSeconds = hostConfig.KazuhaSyncTimeoutSeconds;
                    _config.KazuhaWaitSkillCdSeconds = hostConfig.KazuhaWaitSkillCdSeconds;
                    _config.KazuhaSecondApproachMaxSteps = hostConfig.KazuhaSecondApproachMaxSteps;
                    _config.PartyTimeoutSeconds = hostConfig.PartyTimeoutSeconds;
                    _config.MultiWorldEnabled = hostConfig.MultiWorldEnabled;
                    _config.MultiWorldCount = hostConfig.MultiWorldCount;
                    _config.SelectedBuiltinRoute = hostConfig.SelectedBuiltinRoute;
                    _config.FightExtraWaitSeconds = hostConfig.FightExtraWaitSeconds;
                    _config.RejoinMaxWaitSeconds = hostConfig.RejoinMaxWaitSeconds;
                    // === 集体卡死监测同步（multiplayer-mutual-wait-collective-skip §8.8）===
                    _config.EnableMutualWaitCollectiveSkip = hostConfig.EnableMutualWaitCollectiveSkip;
                    _config.EnableRouteAnchor = hostConfig.EnableRouteAnchor;
                    _config.EnablePickupStop = hostConfig.EnablePickupStop;
                    _config.MutualWaitMinWaitersRatio = hostConfig.MutualWaitMinWaitersRatio;
                    _config.MutualWaitStableSeconds = hostConfig.MutualWaitStableSeconds;
                    _config.MaxConsecutiveCollectiveSkips = hostConfig.MaxConsecutiveCollectiveSkips;
                    // === 快速同步点抢报同步（multiplayer-fast-sync-host-controlled spec FR5）===
                    _config.FastSyncPointEnabled = hostConfig.FastSyncPointEnabled;
                    _config.FastSyncPathingDistance = FastSyncDecisions.ClampPathingDistance(hostConfig.FastSyncPathingDistance);
                    _config.FastSyncTeleportLoadingDelayMs = FastSyncDecisions.ClampTeleportDelay(hostConfig.FastSyncTeleportLoadingDelayMs);
                    // === 共享战斗配额结束同步同步（multiplayer-shared-fight-end-quorum-sync spec，多世界轮换块）===
                    _config.SharedFightEndQuorumEnabled = hostConfig.SharedFightEndQuorumEnabled;
                    _config.SharedFightEndQuorumRatio = Multiplayer.SharedFightEndQuorumDecisions.ClampRatio(hostConfig.SharedFightEndQuorumRatio);
                    _config.LagSegmentThreshold = hostConfig.LagSegmentThreshold;
                    // === 守护模式同步（hoeing-multiplayer-guard-auto-restart，多世界轮换块，成员回填房主下发值）===
                    _config.HoeingGuardMode = hostConfig.HoeingGuardMode;
                    _config.GuardUnexecutedRouteThreshold = Multiplayer.HoeingGuardDecisions.ClampThreshold(hostConfig.GuardUnexecutedRouteThreshold);
                    AdoptRoomRoutePackage(hostConfig);
                    await RunAutoUpdateRoutesAsync();
                    _config.RoomWhitelist = hostConfig.RoomWhitelist ?? "";

                    // === 执行期参数房主同步（hoeing-multiplayer-sync-execution-params §C2，多世界轮换块，R6）===
                    if (_pot?.Plan == null) ApplyHostExecParams(hostConfig);

                    // 联机模式：设置战斗超时覆盖值（不修改原始配置）
                    PathingConditionConfig.MultiplayerFightTimeoutOverride = hostConfig.FightTimeoutSeconds;
                    // multiplayer-hoeing-selectable-fight-strategy §C5: 战斗策略开关纯本地，读本机 _config（不读 hostConfig）
                    PathingConditionConfig.MultiplayerUseFixedFightStrategyOverride = _config.MultiplayerUseFixedFightStrategy;

                    _logger.LogInformation(
                        "[多世界] 第 {Round} 轮成员已同步房主配置：最小距离={Dist}，快速同步点抢报启用={FastEn}，路径距离阈值={FastDist:F1}米，传送延迟={FastDelay}ms，落后追赶阈值={Lag}段",
                        round + 1, hostConfig.SyncPointMinDistance,
                        _config.FastSyncPointEnabled, _config.FastSyncPathingDistance, _config.FastSyncTeleportLoadingDelayMs, _config.LagSegmentThreshold);
                }
                else
                {
                    // 多世界模式下配置同步失败是严重错误，必须终止
                    _logger.LogError("[多世界] 第 {Round} 轮成员无法获取房主配置（重试3次后仍失败），终止多世界模式", round + 1);
                    MarkPartyFailed("无法获取房主配置");
                    _multiplayerCoordinator = null;
                    return RoundSetupOutcome.Abort;
                }

                // 加入世界前先确认自己在房间花名册，掉了就用房间码重新加入（网络抖动容错）
                HoeingStartupBoundary.RequireConfirmed(await client.EnsureInRoomAsync(_ct), "房间成员登记", _ct);

                // 加入新房主世界
                await RequireWorldPlanTargetAsync(client, _ct, round);
                var joinOk = await autoParty.JoinHostWorldAsync(roundHostPlayer.PlayerUid, _ct);
                if (!joinOk)
                {
                    _logger.LogError("[多世界] 加入第 {Round} 轮房主世界失败", round + 1);
                    MarkPartyFailed("加入房主世界失败");
                    return RoundSetupOutcome.Abort;
                }

                if (_pot?.Plan != null) await VerifyPotHostAsync(autoParty);
                if (client.NegotiatesPlayerStandby) await ReportHostWorldMemberJoinedAsync(client);
                else
                {
                // 先注册 AllWorldJoined 监听，再上报，避免信号在上报和等待之间丢失
                var allJoinedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Action allJoinedHandler = () => allJoinedTcs.TrySetResult(true);
                client.AllWorldJoined += allJoinedHandler;
                try
                {
                    await HoeingStartupBoundary.WaitForWorldReadyAsync(allJoinedTcs,
                        token => client.ReportWorldJoinedAsync(token),
                        TimeSpan.FromSeconds(_config.PartyTimeoutSeconds), _ct);
                }
                finally { client.AllWorldJoined -= allJoinedHandler; }
                }
            }

            // 重建 coordinator
            var resolver = new SyncPointResolver();
            _multiplayerCoordinator = new MultiplayerCoordinator(client, resolver, _config);

            // 路线边界锚点：跨轮必须重建客户端并复位轮内状态（第十一轮修复）。
            // 锚点客户端与"已提交边界"都是**轮内**状态：跨轮复用会让第二轮边界索引全部
            // <= 上一轮最大值而被判"已提交"→ 门控从第二轮起静默失效；且旧客户端仍挂着
            // 上一轮 CoordinatorClient 的事件订阅（多世界每轮换房间/换客户端）→ 订阅累积。
            _routeAnchor?.Dispose();
            _routeAnchor = null;
            _routeAnchorEnabledThisSession = false;
            _routeAnchorLastBoundary = -1;
            _routeAnchorSkippedSnapshot = 0;
            // 将当前 _linkedStopCts 赋给新 coordinator，确保协调停止能传播到 _ct
            _multiplayerCoordinator.StopCts = _linkedStopCts;

            var nextRoomCoordinator = _multiplayerCoordinator;
            nextRoomCoordinator.LocalStopRequested += reason =>
            {
                if (!ReferenceEquals(_multiplayerCoordinator, nextRoomCoordinator) || !nextRoomCoordinator.OwnsCurrentRoom) return;
                _stopReason ??= reason;
                _sessionTerminated = true;
                if (!_expCapStopTriggered) MarkCoordinatedRestartRequired();
            };
            _multiplayerCoordinator.OnDegraded += reason =>
                _logger.LogWarning("[联机] 房间协作遇到问题。原因：{Reason}", reason);
            // 连续超时退出处理（需求 5）— 多世界模式每轮重建时也需要注册
            _multiplayerCoordinator.OnConsecutiveSyncTimeoutExceeded += async (isHost) =>
            {
                if (isHost)
                {
                    _logger.LogError("[联机] 房主连续超时达到上限，广播关闭房间并停止");
                    try { await _coordinatorClientRef!.CloseRoomAsync(); } catch (Exception ex2)
                    {
                        _logger.LogWarning(ex2, "[联机] 广播关闭房间失败（静默忽略，成员靠心跳超时感知）");
                    }
                }
                else
                {
                    _logger.LogError("[联机] 成员连续超时达到上限，上报 Offline 并退出");
                    try { await _coordinatorClientRef!.ReportMemberStatusAsync(MemberStatus.Offline); } catch (Exception ex2)
                    {
                        _logger.LogWarning(ex2, "[联机] 上报 Offline 失败（静默忽略）");
                    }
                }
                _multiplayerCoordinator?.Degrade("连续超时达到上限");
            };
            _consistencyChecker = new RouteConsistencyChecker();
            _executionEngine?.SetCoordinator(_multiplayerCoordinator);
            _executionEngine?.SetWorldStateMonitor(_worldStateMonitor);
            // 重置路线进度信息（需求 6），避免上一轮的旧进度在新轮次心跳中上报
            _coordinatorClientRef?.UpdateRouteProgress(-1, DateTime.UtcNow, 0);
            // 轮次切换完成，恢复 WorldStateMonitor 检测（需求 2）
            _worldStateMonitor?.EndRoundSwitch();
            _logger.LogInformation("[多世界] 第 {Round} 轮初始化完成", round + 1);

            // 多世界轮换：新房主路径锁定新房间（spec lock-room-after-start §4.3 / bugfix §2.9）
            // 新房间天然 IsStarted=false，需要重新调一次 MarkRoomStartedAsync
            // 成员路径不调（amIHost==client.IsHost；成员无房主权限）
            if (amIHost)
            {
                // 重开续跑边界：第 N 轮新房主重建房间的序列无人再查询（死数据），不裁剪。
                // 全组跳过的唯一入口是首轮 InitializeMultiplayerAsync 的上报点 A。保持全量序列。
                if (client.NegotiatesPlayerStandby)
                    await client.MarkFrozenRoomStartedAsync(_ct, requireWorldPlanRoster: roundRoster != null);
                else
                    await LockCurrentHoeingRoomAsync(client);
            }

            return RoundSetupOutcome.Proceed;
        }
        catch (GameResourceUpdateTimeoutException) { throw; }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && _ct.IsCancellationRequested)
                _logger.LogInformation("[多世界] 第 {Round} 轮组队已取消", round + 1);
            else
                _logger.LogError(ex, "[多世界] 第 {Round} 轮本机作为{Role}组队时出错。原因：{Reason}",
                    round + 1, amIHost ? "房主" : "成员", ex.Message);
            // 手动停止（OperationCanceledException）不标记组队失败——Start 尾部 userCancelled 会兜底不重开。
            if (ex is not OperationCanceledException)
                MarkPartyFailed("轮次初始化异常");
            _multiplayerCoordinator = null;
            // 初始化失败也要恢复 WorldStateMonitor 检测（需求 2）
            _worldStateMonitor?.EndRoundSwitch();
            return RoundSetupOutcome.Abort;
        }
    }

    // ===================== 路线边界锚点（route-anchor）=====================

    /// <summary>
    /// 会话内一次性初始化路线边界锚点。
    /// 未启用时不构造客户端、不发送任何锚点协议（单机与未开启房间行为零变化）。
    /// </summary>
    private void EnsureRouteAnchorInitialized(IReadOnlyList<RouteInfo> routes)
    {
        if (_routeAnchor != null) return;
        if (_coordinatorClientRef == null) return;

        var client = _coordinatorClientRef;
        _routeAnchorEnabledThisSession = RouteAnchorActivationDecisions.ShouldActivate(
            configEnabled: _config.EnableRouteAnchor,
            multiplayerEnabled: _config.MultiplayerEnabled,
            inRoom: client.IsInRoom && client.IsConnected,
            serverSupportsCapability: client.SupportsRouteAnchor);

        _routeAnchorPlanId = _routeAnchorEnabledThisSession
            ? RouteAnchorActivationDecisions.BuildPlanId(routes.Select(r => r.FileName).ToList())
            : "";

        // 没有计划就没有边界：宁可关闭，也不在无计划情况下建立锚点
        if (_routeAnchorEnabledThisSession && string.IsNullOrEmpty(_routeAnchorPlanId))
        {
            _routeAnchorEnabledThisSession = false;
            _logger.LogWarning("[联机][锚点] 路线计划为空，本会话不启用路线边界锚点");
        }

        _routeAnchor = new RouteAnchorClient(client) { Enabled = _routeAnchorEnabledThisSession };

        _logger.LogInformation(
            "[联机][锚点] 本会话 effective mode: Enabled={Enabled}（配置={Config}, 服务端能力={Cap}），planId={PlanId}",
            _routeAnchorEnabledThisSession, _config.EnableRouteAnchor, client.SupportsRouteAnchor, _routeAnchorPlanId);
    }

    /// <summary>
    /// 进入第 <paramref name="currentRouteIndex"/> 条路线前的边界门控：
    /// 提交上一条路线的边界（Report + Ready）并等待服务端放行。
    ///
    /// 返回 true 仅当允许继续：未启用 / 首条路线 / 同一边界已提交过 / 已 Released。
    /// 其余结果（Stopped / Failed / Cancelled）一律返回 false，调用方必须停止本轮。
    /// </summary>
    private async Task<bool> TryPassRouteBoundaryAsync(
        int currentRouteIndex, int startIndex, int skippedCountSnapshot, int skippedCountNow, CancellationToken ct)
    {
        if (!_routeAnchorEnabledThisSession || _routeAnchor == null) return true;

        // 是否需要为"上一条边界"走收口（首条路线 / 同一边界已提交 / 越界 一律跳过）。
        // 判定抽成纯函数并有测试覆盖：这里正是第十一轮"跨轮未复位导致门控静默失效"的缺陷位置。
        if (!RouteAnchorBoundaryDecisions.ShouldSubmitBoundary(
                currentRouteIndex, startIndex, _routeAnchorRouteCount, _routeAnchorLastBoundary))
            return true;

        var completedBoundary = currentRouteIndex - 1;

        var outcome = RouteAnchorActivationDecisions.ResolveOutcome(skippedCountSnapshot, skippedCountNow);
        _logger.LogInformation("[联机][锚点] 提交路线边界：{Boundary} → {Next}（{Outcome}）",
            completedBoundary, currentRouteIndex, outcome);

        var result = await _routeAnchor.CompleteBoundaryAsync(
            _routeAnchorPlanId, completedBoundary, currentRouteIndex, outcome, ct);

        if (RouteAnchorActivationDecisions.AllowsNextRoute(result))
        {
            _routeAnchorLastBoundary = completedBoundary;
            return true;
        }

        _logger.LogError("[联机][锚点] 未获放行（{Result}），停止本轮：边界={Boundary} → {Next}",
            result, completedBoundary, currentRouteIndex);
        return false;
    }

    /// <summary>
    /// 轮末边界收口（最后一条路线完成 → Finished）。未启用 / 本轮未执行路线 / 已停止时直接放行。
    /// </summary>
    private async Task<bool> TryFinishRoundBoundaryAsync(int lastRouteIndex, int skippedCountSnapshot, int skippedCountNow, CancellationToken ct)
    {
        if (!_routeAnchorEnabledThisSession || _routeAnchor == null) return true;
        if (!RouteAnchorBoundaryDecisions.ShouldFinishRound(
                lastRouteIndex, startIndex: 0, _routeAnchorRouteCount, _routeAnchorLastBoundary, _sessionTerminated))
            return true;

        var outcome = RouteAnchorActivationDecisions.ResolveOutcome(skippedCountSnapshot, skippedCountNow);
        _logger.LogInformation("[联机][锚点] 轮末收口：最后一条路线 {Last} 完成（{Outcome}）", lastRouteIndex, outcome);

        var result = await _routeAnchor.CompleteRoundEndAsync(_routeAnchorPlanId, lastRouteIndex, outcome, ct);
        if (RouteAnchorActivationDecisions.AllowsNextRoute(result))
        {
            _routeAnchorLastBoundary = lastRouteIndex;
            return true;
        }

        _logger.LogError("[联机][锚点] 轮末未获放行（{Result}），停止本轮：最后路线={Last}", result, lastRouteIndex);
        return false;
    }

    /// <summary>全员同步本轮结束</summary>
    private async Task SyncRoundEndAsync(int round, CoordinatorClient client)
    {
        // 协调停止已触发，跳过轮次同步等待（避免等 120s 超时）
        if (_sessionTerminated || _multiplayerCoordinator?.IsExitTriggered == true)
        {
            _logger.LogWarning("[多世界] 协调停止已触发，跳过轮次结束同步");
            return;
        }

        try
        {
            var syncId = $"round_end_{round}";
            _logger.LogInformation("[多世界] 同步轮次结束: {SyncId}", syncId);
            // 用固定 120s 作为超时：轮次同步只需等所有人跑完本轮路线，不应使用
            // PartyTimeoutSeconds（组队超时，用户可能设得很长如 3600s）。
            var barrier = new SyncBarrier(client, 120);
            var confirmed = await barrier.WaitAsync(syncId, _ct);
            if (_hostWorldRoom && !confirmed)
                throw new HoeingStartupException("换世界", "未确认全员准备离开本轮房间");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (!_hostWorldRoom)
        {
            _logger.LogWarning(ex, "[多世界] 轮次结束同步异常，继续");
        }
    }

    /// <summary>离开当前世界（成员退出，房主关闭房间）</summary>
    private async Task LeaveCurrentWorldAsync(bool amIHost, CoordinatorClient client, bool requireExit = false)
    {
        var autoParty = new AutoPartyTask(waiting => _worldStateMonitor?.SetLocalResourceUpdateWaiting(waiting));
        if (amIHost)
        {
            // 房主：等待成员有足够时间主动离开（LeaveWorldAsync 约需 5-20 秒）
            // 然后关闭房间，被动踢出还未离开的成员
            // 等待时间 = min(PartyTimeoutSeconds/10, 15) 秒，默认 15 秒
            var waitMs = Math.Min(_config.PartyTimeoutSeconds / 10 * 1000, 15000);
            _logger.LogInformation("[多世界] 房主等待成员离开（最多 {T}s，踢出按钮归零即提前退出）后关闭房间", waitMs / 1000);

            // 方向 B：进入等待前建立一次稳定起点（回主界面，关闭可能的菜单/弹窗），
            // F2 在首轮 CountKickButtonsInF2Async 内打开一次，之后停留 F2 每轮仅截图+计数。
            try
            {
                await new BetterGenshinImpact.GameTask.Common.Job.ReturnMainUiTask().Start(_ct, token => autoParty.WaitForResourceUpdateAsync(token));
                await Task.Delay(500, _ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (GameResourceUpdateTimeoutException) { throw; }
            catch (Exception ex)
            {
                // 可恢复：建立起点失败按"首轮检测自动开 F2"处理，不中断退世界流程
                _logger.LogWarning(ex, "[多世界] 进入等待阶段回主界面异常，首轮将自动打开 F2");
            }

            // 轮询提前退出：停留 F2 每轮截图→数踢出按钮，连续 3 次为 0 即确认无残留成员，提前继续。
            // 真实墙钟累计（含检测耗时），到 waitMs 兜底强制继续。间隔固定 1000ms。
            long fallbackMs = waitMs;
            var swStart = Environment.TickCount;
            int consecutiveZero = 0;
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                long elapsed = Environment.TickCount - swStart;
                int kickCount = await autoParty.CountKickButtonsInF2Async(_ct);
                consecutiveZero = HostLeaveEarlyExitDecisions.NextConsecutiveZero(consecutiveZero, kickCount);
                var leaveDecision = HostLeaveEarlyExitDecisions.Decide(kickCount, consecutiveZero, elapsed, fallbackMs, 3);
                if (leaveDecision == HostLeaveWaitDecision.EarlyExit)
                {
                    _logger.LogInformation("[多世界] 房主检测到成员已全部离开（连续 {N} 次 0 踢出按钮），提前退出等待", consecutiveZero);
                    break;
                }
                if (leaveDecision == HostLeaveWaitDecision.FallbackForceExit)
                {
                    _logger.LogInformation("[多世界] 房主等待达兜底上限（{T}s），强制继续（残留踢出按钮={Kick}）", fallbackMs / 1000, kickCount);
                    break;
                }
                await Task.Delay(1000, _ct);
            }

            await client.CloseRoomAsync();
            _logger.LogDebug("[多世界] 房主已结束本次关房操作");
            await Task.Delay(2000, _ct);
            // 房主也需要退出多人世界，回到自己的世界
            _logger.LogInformation("[多世界] 房主退出多人世界");
        }
        else
        {
            // 成员：主动离开，回到自己的世界
            _logger.LogInformation("[多世界] 成员离开当前世界");
        }

        var left = await autoParty.LeaveWorldAsync(_ct);
        if (!left)
        {
            if (requireExit)
            {
                const string reason = "首轮切换未确认离开初始世界，停止白名单轮换";
                MarkPartyFailed(reason);
                throw new InvalidOperationException(reason);
            }
            _logger.LogWarning("[多世界] 离开世界操作未确认成功，继续下一轮");
        }
        await Task.Delay(1000, _ct);
    }

    /// <summary>单世界锄地核心（从 RunTask 提取，供多世界循环复用）</summary>
    private async Task RunSingleWorldCoreAsync(string accountName, List<List<string>>? groupTags = null, MultiWorldRoundContext? roundContext = null)
    {
        groupTags ??= BuildGroupTags();
        await RunSingleWorldAsync(accountName, groupTags, roundContext);
    }

    private async Task RunSingleWorldAsync(string accountName, List<List<string>> groupTags, MultiWorldRoundContext? roundContext = null)
    {
        // 根据操作模式执行
        var operationMode = _config.OperationMode;

        if (operationMode == "启用仅指定怪物模式")
        {
            await RunTargetMonsterMode(accountName, groupTags, roundContext);
        }
        else if (_config.UseFixedDebugRoutes)
        {
            // 固定调试线路模式：使用三级优先级逻辑加载路线
            _logger.LogInformation("[固定调试线路] 开始加载路线");
            var fixedRoutes = LoadRoutesBasedOnConfig();
            HoeingMissingResourceBoundary.RequireFixedRoutes(fixedRoutes.Count, _ct,
                static () => BetterGenshinImpact.Service.Execution.ExecutionScope.Current?.ThrowIfStopped());
            _logger.LogInformation("[固定调试线路] 共加载 {Count} 条路线，按文件名顺序执行", fixedRoutes.Count);

            // 队伍校验
            ValidateTeam();

            await ProcessRoutesByGroup(fixedRoutes, accountName, roundContext);
        }
        else
        {
            var routes = PrepareNormalWorldRoutes(groupTags);

            if (operationMode == "调试路线分配")
            {
                RouteGroupAssigner.PrintGroupSummary(routes, _config, _dataDir);
                _cdManager.UpdateAllRecords(routes);
            }
            else if (operationMode == "运行锄地路线")
            {
                // 队伍校验
                ValidateTeam();

                _logger.LogInformation("开始运行锄地路线");
                _cdManager.UpdateAllRecords(routes);
                await ProcessRoutesByGroup(routes, accountName, roundContext);
            }
            else // 强制刷新所有运行记录
            {
                _logger.LogInformation("强制刷新所有运行记录");
                _cdManager.ClearAll();
                // 同时清除内存中路线对象上的CD和运行记录
                foreach (var route in routes)
                {
                    route.CdTime = DateTime.MinValue;
                    route.Records.Clear();
                }
                _cdManager.UpdateAllRecords(routes);
            }
        }
    }

    private async Task RunTargetMonsterMode(string accountName, List<List<string>> groupTags, MultiWorldRoundContext? roundContext = null)
    {
        var targetMonsters = ParseChineseTags(_config.TargetMonsters);
        if (targetMonsters.Count == 0)
        {
            _logger.LogError("目标怪物为空，请检查配置");
            return;
        }

        _logger.LogInformation("目标怪物模式：{Monsters}", string.Join("、", targetMonsters));

        var routes = PrepareTargetWorldRoutes(targetMonsters);

        var selectedCount = routes.Count(p => p.Selected);
        _logger.LogInformation("目标怪物模式：共找到 {Count} 条相关路线", selectedCount);

        _cdManager.UpdateAllRecords(routes);
        await ProcessRoutesByGroup(routes, accountName, roundContext);
    }

    private sealed class CooperativeTaskScope
    {
        public CooperativeRerunSession? Session { get; set; }
        public List<CooperativeRoutePlan> Plans { get; } = new();
        public HashSet<string> NormalCompleted { get; } = new(StringComparer.Ordinal);
        public bool EmptyRound { get; set; }

        /// <summary>房间不满足协同重跑前置条件时置位：本次退回旧轮末重跑路径，而不是判整轮失败。</summary>
        public bool Downgraded { get; set; }

        /// <summary>
        /// 本轮是否真的走到了"轮末重跑"这一步。正常轮可能因等房主路线超时、变体校验失败、
        /// 本组无可执行路线等原因提前结束——那是旧语义里的"结束本轮"，不能升级成协作会话失败。
        /// </summary>
        public bool FlowReachedEnd { get; set; }
    }

    /// <summary>
    /// 是否为"环境不满足协同重跑"的降级信号（而非真实运行故障）。
    /// 这类错误重试永远不会成功，且应当退回旧路径继续锄地：
    /// 房间内有旧版本成员（能力）、名册不干净、未登记、scope 不一致、身份不匹配。
    /// </summary>
    private static bool IsCooperativeDowngradeSignal(Exception ex)
        => ex is BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Gateway.GatewayErrorException gw
           && gw.Code is "rerun_capability_required" or "rerun_invalid_roster" or "rerun_not_enrolled"
               or "rerun_scope_mismatch" or "rerun_identity" or "rerun_binding" or "rerun_not_participant";

    private async Task ProcessRoutesByGroup(List<RouteInfo> routes, string accountName, MultiWorldRoundContext? roundContext = null)
    {
        // 兼容门控：功能开关开启但服务端/房间未宣告 hoeing.rerun.v1 时，整体退回旧轮末重跑路径。
        // 为什么要退回而不是硬失败：房间里有旧版本成员时，硬失败会把整轮正常锄地一起拖停，
        // 而旧路径本身仍然可用；确认规则要求的是"不得半启用新机制"，不是"惩罚整轮"。
        var rerunKeywordConfigured = CooperativeRerunTaskDecisions.IsEnabled(
            _config.MultiplayerEnabled, _config.RouteRetryModeKeywords);
        var capabilityAvailable = _coordinatorClientRef?.SupportsCooperativeRerun == true;
        if (rerunKeywordConfigured && !capabilityAvailable)
        {
            if (_hostWorldRoom || BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive)
                throw new InvalidOperationException("借世界房间或联机批次要求全员及服务器支持共同重跑，请统一升级");
            _logger.LogWarning("[共同重跑] 已配置重跑关键词，但服务器/房间未宣告 {Cap}，本次退回旧轮末重跑路径（不启用新协同重跑）",
                RerunProtocol.Capability);
        }
        if (!CooperativeRerunTaskDecisions.IsEnabled(
                _config.MultiplayerEnabled, _config.RouteRetryModeKeywords, capabilityAvailable))
        {
            await ProcessRoutesByGroupCore(routes, accountName, roundContext);
            return;
        }

        var cooperative = new CooperativeTaskScope();
        var originalToken = _ct;
        using var scopeCts = CancellationTokenSource.CreateLinkedTokenSource(originalToken);
        _ct = scopeCts.Token;
        var restrictionWatch = WatchCooperativeRestrictionAsync(scopeCts);
        try
        {
            EnsureCooperativeExecutionAllowed();
            if (_coordinatorClientRef == null || _multiplayerCoordinator == null || _executionEngine == null)
                throw new InvalidOperationException("共同重跑要求有效的联机执行会话");

            await ProcessRoutesByGroupCore(routes, accountName, roundContext, cooperative);
            EnsureCooperativeExecutionAllowed();
            if (BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive
                && (cooperative.Downgraded || (!cooperative.EmptyRound && !cooperative.FlowReachedEnd)))
                throw new InvalidOperationException("联机批次本轮未走到完整收尾，禁止按成功推进");
            if (cooperative.EmptyRound && cooperative.Session == null)
            {
                cooperative.Session = await CooperativeRerunSession.StartAsync(
                    _coordinatorClientRef, cooperative.Plans,
                    (roundContext?.Round1Based ?? 1).ToString(CultureInfo.InvariantCulture), _ct);
                await cooperative.Session.CompleteNormalAsync(_ct);
                await cooperative.Session.FinishAsync(_ct);
            }
            // 本轮在进入轮末重跑前就提前结束了（等房主路线超时 / 变体校验失败 / 本组无可执行路线等）：
            // 这是旧语义里的"结束本轮"，不能升级成协作会话失败而连带跳过剩余世界轮。
            // 只有在会话仍未到终态时才需要收口（有界中止），避免留下孤儿会话挡住下一轮；
            // 空轮路径已在上面把会话走到 Completed，不应再报"提前结束"。
            if (!cooperative.Downgraded && !cooperative.FlowReachedEnd
                && cooperative.Session?.Snapshot.Stage is RerunStage stage
                && stage is not (RerunStage.Completed or RerunStage.Aborted))
            {
                _logger.LogWarning("[共同重跑] 本轮在进入轮末重跑前提前结束，按旧语义收口本轮（不判会话失败）");
                try { await cooperative.Session!.AbortAsync("本轮提前结束，未进入轮末重跑"); }
                catch (Exception abortEx) { _logger.LogWarning(abortEx, "[共同重跑] 提前结束时的收尾中止上报失败"); }
            }

            // 降级（房间不满足前置条件）或本轮提前结束时都不校验协作完成度。
            if (!cooperative.Downgraded && cooperative.FlowReachedEnd
                && cooperative.Session?.Snapshot.Stage != RerunStage.Completed)
                throw new InvalidOperationException("共同重跑未完成确认，禁止记录本世界完成");

        }
        catch (Exception ex)
        {
            _sessionTerminated = true;
            _stopReason ??= _restrictionStopTriggered ? "接近或处于限制时间，停止执行" : $"共同重跑中止: {ex.Message}";
            if (cooperative.Session != null)
            {
                try { await cooperative.Session.AbortAsync(_stopReason); }
                catch (Exception abortEx) { _logger.LogWarning(abortEx, "[共同重跑] 中止上报失败"); }
            }
            throw;
        }
        finally
        {
            scopeCts.Cancel();
            try { await restrictionWatch; }
            catch (OperationCanceledException) { }
            _ct = originalToken;
            if (cooperative.Session != null)
                await cooperative.Session.DisposeAsync();
        }
    }

    private async Task WatchCooperativeRestrictionAsync(CancellationTokenSource scopeCts)
    {
        while (!scopeCts.IsCancellationRequested)
        {
            if (_timeChecker.IsInRestrictedPeriod() || _timeChecker.IsApproachingRestriction())
            {
                _restrictionStopTriggered = true;
                _sessionTerminated = true;
                _stopReason ??= "接近或处于限制时间，停止执行";
                scopeCts.Cancel();
                return;
            }
            await Task.Delay(1000, scopeCts.Token);
        }
    }

    private void EnsureCooperativeExecutionAllowed()
    {
        _ct.ThrowIfCancellationRequested();
        if (_sessionTerminated || _expCapStopTriggered || _multiplayerCoordinator?.IsExitTriggered == true)
            throw new OperationCanceledException("联机会话已停止", _ct);
        if (_timeChecker.IsInRestrictedPeriod() || _timeChecker.IsApproachingRestriction())
        {
            _restrictionStopTriggered = true;
            _sessionTerminated = true;
            _stopReason ??= "接近或处于限制时间，停止执行";
            throw new OperationCanceledException(_stopReason, _ct);
        }
    }

    private async Task ProcessRoutesByGroupCore(List<RouteInfo> routes, string accountName,
        MultiWorldRoundContext? roundContext = null, CooperativeTaskScope? cooperative = null)
    {
        var targetGroup = _config.GroupIndex;
        var groupRoutes = routes.Where(r => r.Group == targetGroup && r.Selected).ToList();
        if (_pot?.IsSolo == true) groupRoutes = SelectHostWorldRoutes(groupRoutes, preview: false);

        // === 路线跳过对齐修复（sync-point-route-skip-alignment）===
        // 每轮开始时重置成员路线进度缓存，防止跨轮误判
        if (_coordinatorClientRef != null)
        {
            _coordinatorClientRef.ResetMemberProgressCache();
            _logger.LogDebug("[联机] 新一轮开始：成员路线进度缓存已重置");
        }
        
        // 连续不跳过重试计数（防止无限循环）
        int consecutiveNoSkipRetryCount = 0;
        const int MaxNoSkipRetries = 3;
        
        // 智能跳过决策辅助方法
        bool ShouldSkipRoute(int currentRouteIndex)
        {
            if (_multiplayerCoordinator == null || _coordinatorClientRef == null)
                return true; // 单机模式或无协调器时无条件跳过

            // 获取所有对方玩家中最小路线索引
            int? minPeerRouteIndex = GetMinPeerRouteIndex();

            // 查询失败兜底：返回 true（无条件跳过）
            if (minPeerRouteIndex == null)
            {
                _logger.LogWarning("[联机] 智能跳过决策：查询对方进度失败，兜底为无条件跳过");
                return true;
            }

            // 目标路线索引 = 当前路线索引 + 1（跳过后将进入的路线）
            int targetRouteIndex = currentRouteIndex + 1;

            // 对方路线索引 <= 目标路线索引 → 不跳过（对方还在目标路线或更早）
            if (minPeerRouteIndex <= targetRouteIndex)
            {
                _logger.LogInformation("[联机] 智能跳过决策：不跳过路线 {Current}（对方进度 {Peer} <= 目标路线 {Target}）",
                    currentRouteIndex, minPeerRouteIndex, targetRouteIndex);
                return false;
            }

            // 对方已超前 → 跳过
            _logger.LogInformation("[联机] 智能跳过决策：跳过路线 {Current}（对方进度 {Peer} > 目标路线 {Target}）",
                currentRouteIndex, minPeerRouteIndex, targetRouteIndex);
            return true;
        }
        
        // 获取所有对方玩家中最小路线索引
        int? GetMinPeerRouteIndex()
        {
            if (_coordinatorClientRef == null || _coordinatorClientRef.CurrentPlayerList == null)
                return null;

            // 过滤掉自己
            var myUid = _config.PlayerUid;
            var peerPlayers = _coordinatorClientRef.CurrentPlayerList
                .Where(p => p.PlayerUid != myUid && _coordinatorClientRef.IsRouteExecutor(p.PlayerUid))
                .ToList();

            if (peerPlayers.Count == 0)
            {
                _logger.LogDebug("[联机] 无对方玩家，返回 null");
                return null;
            }

            // 获取所有对方玩家的路线索引，取最小值（最落后玩家）
            int? minIndex = null;
            foreach (var player in peerPlayers)
            {
                var peerIndex = _coordinatorClientRef.GetPeerRouteIndex(player.PlayerUid);
                if (peerIndex.HasValue)
                {
                    minIndex = minIndex.HasValue ? Math.Min(minIndex.Value, peerIndex.Value) : peerIndex.Value;
                    _logger.LogDebug("[联机] 玩家 {Uid} 路线索引: {Index}", player.PlayerUid, peerIndex.Value);
                }
                else
                {
                    _logger.LogDebug("[联机] 玩家 {Uid} 路线索引: 未缓存", player.PlayerUid);
                }
            }

            _logger.LogDebug("[联机] 最小对方路线索引: {Index}", minIndex?.ToString() ?? "null");
            return minIndex;
        }
        // === 路线跳过对齐修复结束 ===

        // 步骤1：联机模式路线列表同步（必须在验证之前，确保两端用相同路线集合验证）
        if (_config.MultiplayerEnabled && _coordinatorClientRef != null)
        {
            // 房主身份判断：优先使用 UID 匹配，仅在 PlayerUid 为空时使用 MultiplayerRole 兜底
            bool isHost = !string.IsNullOrEmpty(_config.PlayerUid)
                ? _coordinatorClientRef.HostPlayerUid == _config.PlayerUid
                : _config.MultiplayerRole == "host";

            if (!_hostWorldRoom && (isHost || string.IsNullOrEmpty(_coordinatorClientRef.HostPlayerUid)))
            {
                // 普通房间房主：CD 过滤后上传最终路线文件名列表
                var hostRouteNames = SelectHostWorldRoutes(groupRoutes, preview: false)
                    .Select(r => r.FileName).ToList();
                await _coordinatorClientRef.SetHostRouteListAsync(hostRouteNames);
                if (cooperative != null && hostRouteNames.Count == 0) cooperative.EmptyRound = true;
                _logger.LogInformation("[联机] 房主已上传路线列表，共 {Count} 条（CD+关键词过滤后）", hostRouteNames.Count);

                // 用过滤后的列表替换 groupRoutes
                var hostRouteSet = new HashSet<string>(hostRouteNames);
                groupRoutes = groupRoutes.Where(r => hostRouteSet.Contains(r.FileName)).ToList();
            }
            else
            {
                List<string> hostRouteNames;
                if (_hostWorldRoom)
                {
                    hostRouteNames = _hostWorldRouteNames?.ToList()
                        ?? throw new HoeingStartupException("借世界线路", "未确认房间发布的路线");
                }
                else
                {
                    // 成员：等待房主路线列表就绪事件，或轮询兜底
                    var routeListTcs = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Action<List<string>> routeListHandler = names => routeListTcs.TrySetResult(names);
                    _coordinatorClientRef.HostRouteListReady += routeListHandler;
                    try
                    {
                        // 先尝试直接拉取（房主可能已经上传了）。
                        // 原子查询 (uploaded, names) 同源，消除 TOCTOU：避免房主在两次独立查询之间上传非空列表，
                        // 导致拿到 uploaded=true + count=0 误判跳过（multiplayer-member-skip-round-stuck-roundend-sync-fix）。
                        var (hostUploadedNow, existing) = await _coordinatorClientRef.GetHostRouteListStatusAsync();
                        if (existing.Count > 0)
                        {
                            hostRouteNames = existing;
                            _logger.LogInformation("[联机] 直接获取到房主路线列表，共 {Count} 条", hostRouteNames.Count);
                        }
                        else
                        {
                            // 拿到空列表：可能是"房主还没上传"，也可能是"房主上传了空列表（CD全过滤）"。
                            // hostUploadedNow 与 existing 来自同一原子快照：uploaded=true 且 count=0 才是真·空列表。
                            // 不能用 IsHostReadyAsync 代理：房主在组队阶段就上报就绪（早于路线上传），会误判。
                            // multiplayer-host-empty-route-member-wait-timeout-fix（方案A）+ multiplayer-member-skip-round-stuck-roundend-sync-fix（原子快照）。
                            if (HostRouteListDecisions.ClassifyMemberRouteListResult(hostUploadedNow, 0, timedOut: false)
                                == HostRouteListDecisions.MemberRouteListOutcome.SkipRoundEmpty)
                            {
                                if (_pot != null) throw NoPotRoutes();
                                _logger.LogWarning("[联机] 房主已上传且路线列表为空（可能全部在CD中），跳过本轮执行");
                                if (cooperative != null) cooperative.EmptyRound = true;
                                return;
                            }

                            // 房主尚未上传：等待推送事件，最多90秒
                            _logger.LogInformation("[联机] 等待房主上传路线列表...");
                            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_ct, timeoutCts.Token);
                            using var reg = linked.Token.Register(() => routeListTcs.TrySetResult([]));
                            hostRouteNames = await routeListTcs.Task;
                            if (hostRouteNames.Count > 0)
                            {
                                _logger.LogInformation("[联机] 收到房主路线列表推送，共 {Count} 条", hostRouteNames.Count);
                            }
                            else
                            {
                                // 等待结束仍为空：再查一次服务端原子快照，区分"房主路线为空"与"纯超时未收到"。
                                var (hostUploadedAfter, namesAfter) = await _coordinatorClientRef.GetHostRouteListStatusAsync();
                                // 极端情况：等待期间推送丢失但服务端已有非空列表 → 用快照内容兜底正常继续。
                                if (namesAfter.Count > 0)
                                {
                                    hostRouteNames = namesAfter;
                                    _logger.LogInformation("[联机] 二次确认获取到房主路线列表，共 {Count} 条", hostRouteNames.Count);
                                }
                                else
                                {
                                    var outcome = HostRouteListDecisions.ClassifyMemberRouteListResult(hostUploadedAfter, namesAfter.Count, timedOut: true);
                                    if (outcome == HostRouteListDecisions.MemberRouteListOutcome.SkipRoundEmpty)
                                    {
                                        if (_pot != null) throw NoPotRoutes();
                                        _logger.LogWarning("[联机] 房主已上传且路线列表为空（可能全部在CD中），跳过本轮执行");
                                        if (cooperative != null) cooperative.EmptyRound = true;
                                        return;
                                    }

                                    _ct.ThrowIfCancellationRequested();
                                    throw new HoeingStartupException("房主路线列表", "等待90秒仍未确认房主上传，不能按空轮完成");
                                }
                            }
                        }
                    }
                    finally
                    {
                        _coordinatorClientRef.HostRouteListReady -= routeListHandler;
                    }
                }

                // 先从完整路线列表查找（不限于当前 group 过滤后的结果）
                // 对同名变体（A变体/B变体... 同名 json）按代表 A→B→C→D 收敛到单一份，
                // 使本行对重复 FileName 绝对安全（不依赖上游是否已去重），避免 ToDictionary 撞键崩溃。
                // 选代表与房主、与一致性校验比对的文件一致（成员要跑的变体由下游 ResolveAndLoadActualVariant 解析替换）。
                var allRoutesDict = routes
                    .GroupBy(r => r.FileName)
                    .ToDictionary(g => g.Key, g => g
                        .OrderBy(r =>
                        {
                            var folder = RouteVariantNaming.TryGetVariantFolder(r.FullPath);
                            var idx = folder == null ? -1 : Array.IndexOf(RouteVariantNaming.VariantFolders, folder);
                            return idx < 0 ? int.MaxValue : idx;
                        })
                        .First());
                var found = hostRouteNames
                    .Where(name => allRoutesDict.ContainsKey(name))
                    .Select(name => allRoutesDict[name])
                    .ToList();

                _logger.LogDebug("[联机] 第一处映射: routes {Routes} 条, hostRouteNames {Host} 条, 命中 found {Found} 条",
                    routes.Count, hostRouteNames.Count, found.Count);

                if (_pot != null)
                    HoeingStartupBoundary.RequireRouteCoverage(hostRouteNames.Count, found.Count, true, _ct);
                // 如果有路线在本地找不到，尝试从 pathing 目录重新加载全量路线
                if (found.Count < hostRouteNames.Count)
                {
                    _logger.LogDebug("[联机] 第一处映射命中 {Found}/{Host} 条，进入兜底重载",
                        found.Count, hostRouteNames.Count);

                    var pathingDir = PathingDirectory;
                    var allRoutes = RouteInfoLoader.LoadRoutes(pathingDir, _monsterRepo, _config.IgnoreRate, new List<string>());

                    // 兜底重载按变体「代表」(A→B→C→D) 收敛到单一文件，
                    // 避免 A变体/B变体 同名文件平铺导致 ToDictionary(r => r.FileName) 撞键崩溃。
                    // 与 LoadFixedDebugRoutes 一致用代表（不传偏好）：保证此处映射到的文件与一致性校验
                    // 比对的代表文件相同；成员要跑的变体在校验后由 ResolveAndLoadActualVariant 解析替换。
                    var allFullPaths = allRoutes
                        .Where(r => !string.IsNullOrEmpty(r.FullPath))
                        .Select(r => r.FullPath!)
                        .ToArray();
                    var hasVariantLayout = allFullPaths.Any(f => RouteVariantNaming.TryGetVariantFolder(f) != null);

                    IEnumerable<RouteInfo> convergedRoutes = allRoutes;
                    if (hasVariantLayout)
                    {
                        var repPaths = SelectVariantRepresentatives(pathingDir, allFullPaths);
                        var repSet = new HashSet<string>(repPaths, StringComparer.OrdinalIgnoreCase);
                        convergedRoutes = allRoutes.Where(r =>
                            !string.IsNullOrEmpty(r.FullPath) && repSet.Contains(r.FullPath!)).ToList();

                        var dupNames = allRoutes
                            .GroupBy(r => r.FileName)
                            .Where(g => g.Count() > 1)
                            .Select(g => g.Key)
                            .ToList();
                        if (dupNames.Count > 0)
                            _logger.LogInformation("[联机] 兜底重载存在同名多变体 {Count} 项，已按变体代表(A→B→C→D)收敛到单一文件: {Files}",
                                dupNames.Count, string.Join(", ", dupNames));

                        _logger.LogDebug("[联机] 兜底重载收敛: 原 {Before} 条 → 收敛后 {After} 条（hasVariantLayout={HasVariant}）",
                            allRoutes.Count, ((List<RouteInfo>)convergedRoutes).Count, hasVariantLayout);
                    }

                    var fullDict = convergedRoutes.ToDictionary(r => r.FileName);
                    found = hostRouteNames
                        .Where(name => fullDict.ContainsKey(name))
                        .Select(name => fullDict[name])
                        .ToList();

                    var missing = hostRouteNames.Where(name => !fullDict.ContainsKey(name)).ToList();
                    if (missing.Count > 0)
                        _logger.LogWarning("[联机] 成员本地缺少以下路线文件（路线一致性验证将检测到差异）: {Files}", string.Join(", ", missing));
                }
                HoeingStartupBoundary.RequireRouteCoverage(hostRouteNames.Count, found.Count,
                    cooperative != null || RequiresLocalRouteValidation || _hostWorldRoom, _ct);
                groupRoutes = found;
                if (_hostWorldRoom && _hostWorldManifestDigest != ComputeHostWorldManifestDigest(groupRoutes.Select(r => r.FullPath), _ct))
                    throw new HoeingStartupException("借世界路线", "本地线路与房主发布的清单内容不一致");
                _logger.LogInformation("[联机] 成员已同步房主路线列表，共 {Count} 条", groupRoutes.Count);
            }
        }

        // 路线边界锚点：会话内固定 effective mode（计划冻结之后、路线循环之前一次性判定）
        // 轮内状态每次进入路线循环前复位：边界索引是"本轮"语义，跨轮不沿用
        _routeAnchorLastBoundary = -1;
        _routeAnchorSkippedSnapshot = 0;
        _routeAnchorRouteCount = groupRoutes.Count;
        EnsureRouteAnchorInitialized(groupRoutes);

        // 步骤1.5：路线同步完成后的同步点，确保房主和成员同时进入验证阶段
        if (_multiplayerCoordinator != null && _config.MultiplayerEnabled)
        {
            // 路线为0时直接跳过后续流程
            if (groupRoutes.Count == 0)
            {
                if (_pot != null) throw NoPotRoutes();
                _logger.LogWarning("[联机] 路线列表为空（可能全部在CD中），跳过本轮执行");
                return;
            }
            _logger.LogInformation("[联机] 等待所有玩家完成路线同步...");
            HoeingStartupBoundary.RequireConfirmed(
                await _multiplayerCoordinator.WaitForAllPlayers("route_sync_done", _ct), "路线同步", _ct);
            _logger.LogInformation("[联机] 所有玩家路线同步完成，开始验证");
        }

        // 步骤2：路线一致性验证（在同步后的路线集合上验证）
        var routeHashesVerified = false;
        if (_multiplayerCoordinator != null && _consistencyChecker != null && _coordinatorClientRef != null)
        {
            if (_config.DebugMode && !RequiresLocalRouteValidation && !BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive)
            {
                _logger.LogInformation("[联机] 调试模式：跳过路线一致性验证，共 {Count} 条路线", groupRoutes.Count);
            }
            else
            {
                _logger.LogInformation("[联机] 开始路线一致性验证，本次路线数量: {Count}", groupRoutes.Count);
                using var verifyCts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                verifyCts.CancelAfter(TimeSpan.FromSeconds(120));
                try
                {
                    var verified = await _consistencyChecker.VerifyRoutesAsync(
                        _coordinatorClientRef,
                        groupRoutes.Select(r => r.FullPath),
                        verifyCts.Token);
                    if (verified == false)
                    {
                        if (_routePackageExecutionStarted || _roomUsesLocalRoutes || !_roomAllowsRouteUpdate
                            || !string.IsNullOrWhiteSpace(_config.FixedDebugRoutePath)
                            || AutoHoeingRoutePaths.IsLocalSelection(_config.SelectedBuiltinRoute))
                            throw new HoeingStartupException("路线一致性", "本地线路不一致，请核对各成员本地文件");
                        _logger.LogWarning("[联机] 路线不一致，尝试按房主本轮线路包修复；全员随后重新校验");
                        if (await RunAutoUpdateRoutesAsync(forceRepair: true))
                            groupRoutes = ReloadPinnedRoutes(routes, groupRoutes);
                        _logger.LogInformation("[联机] 重新进行路线一致性验证");
                        using var retryVerifyCts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                        retryVerifyCts.CancelAfter(TimeSpan.FromSeconds(120));
                        try
                        {
                            var retryVerified = await _consistencyChecker.VerifyRoutesAsync(
                                _coordinatorClientRef,
                                groupRoutes.Select(r => r.FullPath),
                                retryVerifyCts.Token);
                            if (retryVerified == false)
                            {
                                throw new HoeingStartupException("路线一致性", "重新校验仍不一致，请核对各成员使用的线路");
                            }
                            else if (retryVerified == null)
                                HoeingStartupBoundary.RequireConfirmed(retryVerified, "路线一致性重试", _ct);
                            else
                                _logger.LogInformation("[联机] 重试后路线一致性验证通过");
                        }
                        catch (OperationCanceledException)
                        {
                            if (_ct.IsCancellationRequested) throw;
                            throw new HoeingStartupException("路线一致性重试", "等待确认超时");
                        }
                    }
                    else if (verified == null)
                        HoeingStartupBoundary.RequireConfirmed(verified, "路线一致性", _ct);
                    else
                        _logger.LogInformation("[联机] 路线一致性验证通过");
                    routeHashesVerified = true;
                }
                catch (OperationCanceledException)
                {
                    if (_ct.IsCancellationRequested) throw;
                    throw new HoeingStartupException("路线一致性", "等待确认超时");
                }
                catch (Exception ex) when (ex is not HoeingStartupException && ex is not OperationCanceledException)
                {
                    throw new HoeingStartupException("路线一致性", "校验请求失败", ex);
                }
            }
        }

        // 步骤3：路线验证同步等待（等待所有玩家完成验证后再开始执行）
        // 注意：RouteVerificationPassed 事件已在步骤2的 VerifyRoutesAsync 中被消费，
        // 当 VerifyRoutesAsync 返回时，说明服务器已收到所有玩家的路线上报并完成了对比，
        // 因此无需再次等待。跳过此步骤避免竞态条件（事件在订阅前已触发）。
        if (_multiplayerCoordinator != null && _config.MultiplayerEnabled)
        {
            // 验证已在步骤2完成（服务器收到所有玩家上报后才广播 RouteVerificationPassed）
            // 无需额外等待
            _logger.LogDebug("[联机] 路线验证已在步骤2完成，跳过额外同步等待");
        }

        var potManifest = _pot == null ? null : CheckPotPackage(groupRoutes);
        // Eligibility follows the host representative name, before local variant replacement.
        if (_hostWorldRoom && _worldOwnerIsStandby)
            _originalRouteNames = groupRoutes.ToDictionary(route => route, route => route.FileName);
        var retryKeywords = RouteRetryModeDecisions.ParseKeywords(_config.RouteRetryModeKeywords);
        var eligibleRoutes = cooperative == null ? null : new HashSet<RouteInfo>(groupRoutes.Where(r =>
            RouteRetryModeDecisions.IsRetryRoute(Path.GetFileNameWithoutExtension(r.FileName), retryKeywords)));

        // === route-variant-sync-by-logical-id spec / R6 + R14：变体解析 + 启动期 schema 校验 ===
        // R6.9：仅启动期一次性触发，执行过程不再校验。
        if (_multiplayerCoordinator != null && _config.MultiplayerEnabled)
        {
            var variantSchemaItems = new List<RouteVariantSchemaItem>();
            var failedRoutes = new List<RouteInfo>();
            foreach (var route in groupRoutes)
            {
                if (string.IsNullOrEmpty(route.FullPath)) continue;
                var pathingDir = Path.GetDirectoryName(route.FullPath) ?? "";
                var (actualTask, schemaItem) = ResolveAndLoadActualVariant(route.FileName, route.FullPath, pathingDir);

                // hoeing-variant-route-empty-json-crash-and-discovery-fix / EB-A 2.2：
                // 加载失败（空/损坏 JSON）→ 该路线既不纳入执行列表也不上报 R6 校验，
                // 跳过它继续其余路线，避免空占位 JSON 终止整任务。
                if (actualTask == null)
                {
                    if (_hostWorldRoom || cooperative != null || BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive)
                        throw new HoeingStartupException("路线加载", route.FileName);
                    _logger.LogWarning("[变体] 路线 {File} 加载失败，已从本场执行列表剔除", route.FileName);
                    failedRoutes.Add(route);
                    continue;
                }

                // R14：若解析出的实际变体与 Host 默认不同，就地替换 route 指向变体文件，
                // 使 ExecuteRoute 自然加载变体（actualTask 非空且 FullPath 改变时）。
                if (!string.IsNullOrEmpty(actualTask.FullPath)
                    && !string.Equals(actualTask.FullPath, route.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    route.FullPath = actualTask.FullPath;
                    route.FileName = actualTask.FileName;
                }
                variantSchemaItems.Add(schemaItem);
            }

            if (failedRoutes.Count > 0)
            {
                groupRoutes.RemoveAll(r => failedRoutes.Contains(r));
            }

            // 调试模式跳过网络校验（与 MD5 校验的 DebugMode 跳过一致），但变体替换已完成
            if (_config.DebugMode && !RequiresLocalRouteValidation && !BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive)
            {
                _logger.LogInformation("[变体校验] 调试模式：跳过跨玩家 schema 网络校验（变体替换已完成）");
            }
            else
            {
                bool variantOk;
                try
                {
                    variantOk = await _multiplayerCoordinator.VerifyRouteVariantSchemaAsync(variantSchemaItems, _ct);
                }
                catch (InvalidOperationException ex)   // R8.7：服务端不支持变体功能
                {
                    _logger.LogError(ex, "[变体校验] 服务端版本不支持变体功能，停止本场联机锄地");
                    try { Wpf.Ui.Violeta.Controls.Toast.Warning("服务端版本不支持变体功能，请升级 BgiCoordinatorServer"); } catch { }
                    throw new HoeingStartupException("路线变体校验", "服务端不支持变体功能", ex);
                }
                if (!variantOk)
                {
                    HoeingStartupBoundary.RequireConfirmed(false, "路线变体校验", _ct);
                }
                _logger.LogInformation("[变体校验] 跨玩家 schema 校验通过");
            }
        }

        // 路线为0时直接返回，避免卡住
        if (groupRoutes.Count == 0)
        {
            _logger.LogWarning("路径组{G} 没有可执行的路线（可能全部在CD中或未选中），跳过", targetGroup);
            return;
        }

        // 从此刻起包括异步成员配置在内，所有安装调用都不得再替换本轮目录。
        if (_config.MultiplayerEnabled || _pot != null)
            await SealRoutePackageForExecutionAsync(_ct, routeHashesVerified || _pot?.IsSolo == true);

        // 计算组内总计信息
        var totalElites = groupRoutes.Sum(r => r.EliteMonsterCount);
        var totalMonsters = groupRoutes.Sum(r => r.NormalMonsterCount);
        var totalGain = groupRoutes.Sum(r => r.EliteMoraGain + r.NormalMoraGain);
        var totalEstimatedTime = groupRoutes.Sum(r => r.AdjustedTime);

        var tsTotal = TimeSpan.FromSeconds(totalEstimatedTime);
        _logger.LogInformation("当前组 路径组{G} 共 {Count} 条路线，精英{E}，小怪{M}，预计用时 {H}时{Min}分{S}秒",
            targetGroup, groupRoutes.Count, totalElites, totalMonsters,
            (int)tsTotal.TotalHours, tsTotal.Minutes, tsTotal.Seconds);

        // 切换队伍
        if (!string.IsNullOrEmpty(_config.PartyName))
        {
            if (_config.MultiplayerEnabled)
            {
                _logger.LogInformation("[联机] 联机模式下队伍已在准备阶段切换，跳过重复切换");
            }
            else
            {
                _logger.LogInformation("切换至配置队伍: {Name}", _config.PartyName);
                var switchSuccess = await new SwitchPartyTask().Start(_config.PartyName, _ct);
                if (!switchSuccess)
                {
                    _logger.LogWarning("切换队伍失败: {Name}，继续执行", _config.PartyName);
                }
                await Delay(500, _ct);
            }
        }
        else
        {
            _logger.LogInformation("[DEBUG] 未配置队伍名称，跳过切换队伍");
        }

        int count = 0;
        int consecutiveSkipCount = 0; // 联机模式：连续跳过路线计数（需求 1）
        int completedCount = 0; // 保留原轮末统计口径；逐条结果按实际执行结果单独记录。
        int skippedCount = 0;   // 本轮被跳过的线路数（联机跳过/CD跳过，用于轮结束统计日志）
        var groupStartTime = DateTime.Now;
        double remainingEstimatedTime = totalEstimatedTime;
        double consumedEstimatedTime = 0;

        // 调试用：从指定索引开始（1-based，0表示从头）
        var startIndex = Math.Max(0, _config.StartRouteIndex - 1);
        var hostWorldCompletedRoutes = _hostWorldRoom || _pot != null ? new HashSet<RouteInfo>() : null;
        if (startIndex > 0 && startIndex < groupRoutes.Count)
        {
            _logger.LogInformation("[调试] 从第 {Start} 条路线开始执行（跳过前 {Skip} 条）",
                startIndex + 1, startIndex);
        }

        var roundPrefix = MultiWorldRoundLogPrefix.Format(roundContext);
        _logger.LogInformation("[DEBUG] 开始遍历路线，共 {Count} 条，startIndex={Start}", groupRoutes.Count, startIndex);

        // === 守护自动重开：累计本组计划应跑线路数（扣除 StartRouteIndex 调试前缀）===
        // hoeing-multiplayer-guard-auto-restart：未执行数 = 计划数 − 已执行数。此处在 groupRoutes 最终确定
        // （CD/关键词/房主列表/变体过滤完）且 startIndex 已算出后累加，跨组/跨多世界轮只增不减。
        _guardPlannedRouteCount += Math.Max(0, groupRoutes.Count - startIndex);

        if (cooperative != null)
        {
            EnsureCooperativeExecutionAllowed();
            for (var originalIndex = 0; originalIndex < groupRoutes.Count; originalIndex++)
            {
                var plannedRoute = groupRoutes[originalIndex];
                var plan = CooperativeRoutePlan.Build(plannedRoute, originalIndex, _config.SyncPointMinDistance);
                plan.Manifest.Eligible = eligibleRoutes!.Contains(plannedRoute);
                cooperative.Plans.Add(plan);
            }
            try
            {
                cooperative.Session = await CooperativeRerunSession.StartAsync(
                    _coordinatorClientRef!, cooperative.Plans,
                    (roundContext?.Round1Based ?? 1).ToString(CultureInfo.InvariantCulture), _ct);
            }
            catch (Exception ex) when (IsCooperativeDowngradeSignal(ex))
            {
                if (_hostWorldRoom || BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive)
                    throw new HoeingStartupException("共同重跑登记", "固定成员会话被拒绝，未执行首条线路", ex);
                // 兼容门控（关键补全）：本端只看得到**服务端**是否宣告能力，看不到房间内其他参与者是否宣告；
                // 而服务端要求"固定全员都宣告 hoeing.rerun.v1"。因此房间里只要有一个成员的客户端是旧版本，
                // Enroll 就会被拒绝。此时必须降级回旧的轮末重跑路径，而不是把整轮锄地判失败。
                cooperative.Session = null;
                cooperative.Downgraded = true;
                _logger.LogWarning(ex,
                    "[共同重跑] 房间未满足协同重跑前置条件（服务端要求固定全员宣告 {Cap}），本次退回旧轮末重跑路径",
                    RerunProtocol.Capability);
            }
        }

        if (_pot != null) await WaitForPotPermitAsync(potManifest!, groupRoutes.Count);
        else await RequireStartupAdmissionAsync(_coordinatorClientRef, _ct);

        // === 路线外层循环：索引驱动（route-anchor 阶段 4 第一步）===
        // 由 foreach+Skip 改为显式索引循环，**行为等价**（routeIndex 恒等于原 entry.Index）。
        // 目的：为"服务端 Pull 真正跳到指定路线"提供可写的循环变量——
        // 现有 `count = target - startIndex; continue;` 只是改标签的假跳转（见方案附录 A.3），
        // 无法真正切换枚举目标；索引循环是后续接真跳转的必要前提。
        // 注意：本轮只做等价改造，尚未接入跳转；count / currentRouteIndex 记账保持原样。
        if (_multiplayerCoordinator != null) _multiplayerCoordinator.ExecutableRouteCount = groupRoutes.Count;
        for (int routeIndex = startIndex; routeIndex < groupRoutes.Count; routeIndex++)
        {
            var route = groupRoutes[routeIndex];
            // 降级后不再创建协作上下文：标记与异常走旧回调，轮末由旧实现收口。
            var cooperativePlan = cooperative?.Session == null ? null : cooperative.Plans[routeIndex];
            if (cooperative != null) EnsureCooperativeExecutionAllowed();
            // === 守护自动重开：循环走到即算"已执行到"（无论后续完成/跳过/未完整/异常）===
            _guardExecutedRouteCount++;

            // === 中断重对齐检查（multiplayer-abort-and-realign spec）===
            if (_multiplayerCoordinator?.IsAbortRequested == true)
            {
                var targetRoute = _multiplayerCoordinator.GetAbortTargetRouteIndex();
                _logger.LogWarning("[联机] 收到中断指令，跳转到目标路线 {TargetRoute}", targetRoute);
                
                // 等待服务器广播的 StartRoute 指令（带超时）
                var startRoute = await _multiplayerCoordinator.WaitForStartRouteAsync(30, _ct);
                if (startRoute >= 0)
                {
                    // 清除中断状态
                    _multiplayerCoordinator.ClearAbortState();
                    
                    // 检查目标路线是否有效
                    if (startRoute >= 0 && startRoute < groupRoutes.Count)
                    {
                        // 跳转到目标路线
                        count = startRoute - startIndex;
                        if (count < 0) count = 0; // 目标路线已经过了，从头开始
                        
                        _logger.LogInformation("[联机] 跳转到路线 {TargetRoute}", startRoute);
                        continue; // 重新开始循环，跳转到目标路线
                    }
                }
                else
                {
                    if (!_ct.IsCancellationRequested)
                        _logger.LogWarning("[联机] 未取得重新开始的路线编号，继续处理当前路线 {Name}", route.FileName);
                    _multiplayerCoordinator.ClearAbortState();
                }
            }

            // 每条路线开始时重置连续超时计数（需求 5），避免跨路线累积误触发
            _multiplayerCoordinator?.ResetSyncTimeoutCount();

            // 当前路线索引
            int currentRouteIndex = startIndex + count;

            // === 强制线路同步检查（multiplayer-route-enforcement spec）===
            if (_multiplayerCoordinator?.IsRouteEnforceSyncRequested == true)
            {
                var enforceTarget = _multiplayerCoordinator.GetEnforceTargetRouteIndex();
                _logger.LogWarning("[联机] 收到强制线路同步指令，需要跳转到目标线路 {TargetRoute}，当前线路 {CurrentRoute}",
                    enforceTarget, currentRouteIndex);
                
                // 清除强制同步状态
                _multiplayerCoordinator.ClearRouteEnforceSync();
                
                // 检查目标线路是否有效且在当前线路之前
                if (enforceTarget >= 0 && enforceTarget < currentRouteIndex && enforceTarget < groupRoutes.Count)
                {
                    // 计算跳转后的 count 值
                    count = enforceTarget - startIndex;
                    if (count < 0) count = 0; // 目标线路已经过了，从头开始
                    
                    _logger.LogInformation("[联机] 强制线路同步：跳转到线路 {TargetRoute}", enforceTarget);
                    continue; // 重新开始循环，跳转到目标线路
                }
                else
                {
                    _logger.LogInformation("[联机] 目标线路 {TargetRoute} 不在当前线路 {CurrentRoute} 之前，无需跳转",
                        enforceTarget, currentRouteIndex);
                }
            }

            // === 线路同步检查点（需求 10）：路线开始时检查同步 ===
            if (_multiplayerCoordinator?.RouteSyncCoordinator != null && _config.MultiplayerEnabled)
            {
                try
                {
                    var syncDecision = await _multiplayerCoordinator.RouteSyncCoordinator.CheckSyncAtRouteStart(currentRouteIndex, _ct);
                    
                    if (syncDecision == RouteSyncDecision.SkipToTarget)
                    {
                        // 正常玩家落后，需要追赶异常玩家
                        _logger.LogInformation("[联机] 线路同步检查：需要跳到目标线路追赶");
                        
                        // 刷新进度缓存
                        _multiplayerCoordinator.RouteSyncCoordinator.RefreshCache();
                        
                        // 上报 Rejoining 状态，触发路线跳过流程追赶
                        _logger.LogInformation("[联机] 上报 Rejoining 状态，触发路线跳过流程追赶");
                        await _coordinatorClientRef.ReportMemberStatusAsync(MemberStatus.Rejoining, ct: _ct);
                        
                        // 继续执行当前路线，在路线执行时会检测到 Rejoining 状态并触发跳过
                    }
                    else if (syncDecision == RouteSyncDecision.Abort)
                    {
                        // 协调失败，需要结束锄地
                        _logger.LogWarning("[联机] 线路同步检查：协调失败，需要结束锄地");
                        return;
                    }
                    // RouteSyncDecision.Proceed: 正常执行
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[联机] 线路同步检查异常，继续执行当前路线");
                }
            }

            // 上报当前路线进度信息（需求 6），下次心跳时自动携带
            _coordinatorClientRef?.UpdateRouteProgress(currentRouteIndex, DateTime.UtcNow, route.AdjustedTime);

            _logger.LogInformation("[DEBUG] 进入路线循环，count={Count}，route={Name}", count + 1, route.FileName);
            // 联机协调停止检查（需求 2.2）——必须置于 _ct.ThrowIfCancellationRequested() 之前：
            // 经验上限/协调停止时 IsExitTriggered=true 且 _ct 已取消。若先抛取消异常，异常会从
            // foreach 内直接跳出整个方法，跳过 foreach 之后的"本轮锄地结束统计"汇总日志（含完成/跳过数）。
            // 先在此 break 让 foreach 正常结束，轮末统计 try 才能正常打印该轮汇总。仅在 IsExitTriggered
            // 才命中；普通取消（IsExitTriggered=false）仍走下方 _ct.ThrowIfCancellationRequested()，行为不变。
            if (_multiplayerCoordinator?.IsExitTriggered == true)
            {
                _logger.LogWarning("[联机] 协调停止已触发，退出路线循环");
                break;
            }
            _ct.ThrowIfCancellationRequested();
            if (_multiplayerCoordinator != null)
                await _multiplayerCoordinator.EnsureExecutionAllowedAsync(_ct);
            count++;

            // 时间限制检查
            if (_timeChecker.IsInRestrictedPeriod() || _timeChecker.IsApproachingRestriction())
            {
                _logger.LogWarning("接近或处于限制时间，停止执行");
                break;
            }

            // === 路线边界锚点：消费 Pull（route-anchor，默认关闭）===
            // 本版在**路线边界**消费 Pull：此处上一条路线已结束、下一条尚未开始，
            // 因此没有正在执行的路线子任务需要中断——这是刻意的安全取舍（见文档附录 T）：
            // "立即中断进行中的路线"需要子令牌 + 输入清理 + 等待真正退出，属后续增强。
            // 顺序：先消费 Pull 再走边界门控——跳转后下一次迭代恰好落在 target，
            // 届时边界门控会对 (target-1 → target) 这个边界执行 Enroll(幂等)+Report+Ready。
            if (_routeAnchorEnabledThisSession && _routeAnchor != null)
            {
                var pullExec = await new RouteAnchorPullExecutor(_routeAnchor).ExecuteIfPendingAsync(
                    routeIndex, startIndex, groupRoutes.Count,
                    abortCurrentRouteAsync: _ => Task.FromResult(true),   // 边界处无路线子任务在跑
                    ct: _ct);

                if (pullExec.Result == RouteAnchorPullExecutionResult.Applied)
                {
                    _logger.LogWarning("[联机][锚点] 收到 Pull，跳转到路线 {Target}（当前 {Current}）",
                        pullExec.TargetRouteIndex, routeIndex);
                    // 同时修正 count：不变量为 currentRouteIndex = startIndex + count（见附录 A.1），
                    // 只改 routeIndex 会让后续日志/进度/守护计数与实际执行的路线错位。
                    routeIndex = pullExec.RequiredLoopIndex;
                    count = RouteAnchorBoundaryDecisions.ResolveCountAfterJump(pullExec.TargetRouteIndex, startIndex);
                    continue;   // for 自增后恰好进入 target
                }

                if (pullExec.ShouldStopRound)
                {
                    _logger.LogError("[联机][锚点] Pull 未成功（{Result}），停止本轮", pullExec.Result);
                    _stopReason = "路线边界锚点 Pull 失败";
                    MarkCoordinatedRestartRequired(); // 真异常中止：守护强制重开 + 上报房间协同中止（hoeing-multiplayer-coordinated-abort-restart）
                    _ = _multiplayerCoordinator?.ReportCoordinatedAbortAsync("路线边界锚点 Pull 失败");
                    _sessionTerminated = true;
                    try { _linkedStopCts?.Cancel(); }
                    catch (ObjectDisposedException) { }
                    catch { }
                    break;
                }
            }

            // === 路线边界锚点门控（route-anchor，默认关闭）===
            // 进入本条路线前，先确认上一条路线的边界已由服务端放行；未放行则停止本轮。
            // 位置理由（方案附录 A.3）：这是"所有会真正执行路线的路径"的唯一公共入口；
            // CD/关键词跳过的 continue 分支仅单机生效，不需要边界收口。
            if (!await TryPassRouteBoundaryAsync(currentRouteIndex, startIndex, _routeAnchorSkippedSnapshot, skippedCount, _ct))
            {
                _stopReason = "路线边界锚点未放行";
                MarkCoordinatedRestartRequired(); // 真异常中止：守护强制重开 + 上报房间协同中止（hoeing-multiplayer-coordinated-abort-restart）
                _ = _multiplayerCoordinator?.ReportCoordinatedAbortAsync("路线边界锚点未放行");
                _sessionTerminated = true;
                try { _linkedStopCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                catch { }
                break; // 退出路线循环，走既有轮末收尾
            }
            _routeAnchorSkippedSnapshot = skippedCount;

            // CD检查（StartRouteIndex > 0 时跳过CD检查，强制执行；填0则正常检测CD）
            // 联机模式下成员不检测CD，由房主路线列表控制
            if (!_config.MultiplayerEnabled && _config.StartRouteIndex <= 0 && _cdManager.IsOnCooldown(route))
            {
                _logger.LogInformation("路线 {Name} 未刷新，跳过", route.FileName);
                remainingEstimatedTime -= route.AdjustedTime;
                skippedCount++;
                continue;
            }

            // 关键词过滤（与 CD 过滤独立叠加，Req 4.5）。
            // 联机由房主上传前过滤，成员不二次过滤（决策 e）：仅单机生效。
            if (!_config.MultiplayerEnabled)
            {
                var keywords = RouteKeywordFilterDecisions.ParseKeywords(_config.RouteFilterKeywords);
                var nameNoExt = Path.GetFileNameWithoutExtension(route.FileName);
                if (RouteKeywordFilterDecisions.ShouldSkip(nameNoExt, keywords))
                {
                    var hit = RouteKeywordFilterDecisions.MatchedKeyword(nameNoExt, keywords);
                    _logger.LogInformation("路线 {Name} 命中关键词「{Keyword}」，跳过", route.FileName, hit);
                    remainingEstimatedTime -= route.AdjustedTime;
                    skippedCount++;
                    continue;
                }
            }

            var tsRouteEstimate = TimeSpan.FromSeconds(Math.Max(0, route.AdjustedTime));
            var tsRoundRemain = TimeSpan.FromSeconds(Math.Max(0, remainingEstimatedTime));
            _logger.LogInformation(
                "{Prefix}当前进度：开始第 {N}/{T} 条线路: {Name}，本线路预计用时 {EH}时{EMin}分{ES}秒，本轮预计剩余 {H}时{Min}分{S}秒",
                roundPrefix, startIndex + count, groupRoutes.Count, route.FileName,
                (int)tsRouteEstimate.TotalHours, tsRouteEstimate.Minutes, tsRouteEstimate.Seconds,
                (int)tsRoundRemain.TotalHours, tsRoundRemain.Minutes, tsRoundRemain.Seconds);

            // 写入全局进度载体（供 IPC task.status 读取）
            lock (AutoHoeingProgress.Sync)
            {
                AutoHoeingProgress.IsRunning = true;
                AutoHoeingProgress.RoundPrefix = roundPrefix;
                AutoHoeingProgress.CurrentRouteIndex = startIndex + count;
                AutoHoeingProgress.TotalRoutes = groupRoutes.Count;
                AutoHoeingProgress.RouteFileName = route.FileName;
                AutoHoeingProgress.RouteEstimatedSeconds = route.AdjustedTime;
                AutoHoeingProgress.RoundRemainingSeconds = remainingEstimatedTime;
            }

            // 白芙切换
            if (_shouldSwitchFurina)
            {
                _logger.LogInformation("上条路线检测到白芙，执行强制黑芙切换");
                _shouldSwitchFurina = false;
                var switchPath = Path.Combine(_dataDir, "assets", "强制黑芙.json");
                if (File.Exists(switchPath))
                {
                    var switchTask = PathingTask.BuildFromFilePath(switchPath);
                    if (switchTask != null)
                    {
                        var executor = new PathExecutor(_ct);
                        executor.PartyConfig = _partyConfig;
                        await executor.Pathing(switchTask);
                    }
                }
            }

            // 料理buff
            _logger.LogInformation("[DEBUG] 开始料理buff检查");
            await _cookingService.TryUseCooking(_config.CookingNames, _ct);
            _logger.LogInformation("[DEBUG] 料理buff检查完成，准备执行路线");

            var sw = Stopwatch.StartNew();

            try
            {
                if (_executionEngine != null)
                {
                    var executionIndex = cooperativePlan?.Manifest.OriginalIndex ?? currentRouteIndex;
                    var execResult = await _executionEngine.ExecuteRoute(route, _ct, executionIndex,
                        cooperativeContext: cooperativePlan == null ? null : cooperative!.Session!.CreateContext(cooperativePlan, false),
                        resolvePositionRendezvousSyncId: executionIndex == currentRouteIndex && routeIndex == currentRouteIndex
                            && routeIndex + 1 < groupRoutes.Count
                            ? () => GetPositionRendezvousSyncId(groupRoutes[routeIndex + 1]) : null);
                    if (_multiplayerCoordinator?.PickupRoundEnded == true)
                    {
                        EnsureCooperativeExecutionAllowed();
                        // 剩余路线不记 CD、也不进入轮末重跑。外层多世界循环照常同步换房。
                        skippedCount += groupRoutes.Count - routeIndex;
                        _logger.LogInformation("{Prefix}采集提前结束，已完成 {Done} 条，跳过 {Skip} 条（含当前路线）",
                            roundPrefix, completedCount, skippedCount);
                        if (cooperative != null)
                        {
                            cooperative.FlowReachedEnd = true;
                            if (cooperative.Session != null)
                                await cooperative.Session.AbortAsync("全员连续空采，结束本轮重跑");
                        }
                        if (_pot != null) _potEmpty = true;
                        if (_hostWorldRoom)
                            _hostWorldExecutorReachedEnd = true; // 仍需提交 finish 并等待全员终态。
                        else if (roundContext == null || roundContext.Round1Based == roundContext.TotalRounds)
                        {
                            // 最后一轮没有外层换房同步，房主须等所有成员收到决定后再关房。
                            var barrier = new SyncBarrier(_multiplayerCoordinator.Client, 30);
                            if (!await barrier.WaitAsync($"pickup_end_{_multiplayerCoordinator.PositionRendezvousRound}", _ct))
                                throw new MultiplayerSessionFailedException("采集提前结束未确认全员收尾");
                            if (!_multiWorldRoundLoopEngaged) _completedNormally = true;
                        }
                        return;
                    }
                    if (cooperative != null)
                    {
                        EnsureCooperativeExecutionAllowed();
                        CooperativeRerunTaskDecisions.ThrowIfTerminalFailure(execResult.CooperativeOutcome);
                        if (execResult.CooperativeOutcome == RerunRouteOutcome.Completed)
                            cooperative.NormalCompleted.Add(cooperativePlan!.Manifest.RouteId);
                    }
                    _shouldSwitchFurina = execResult.ShouldSwitchFurina;
                    sw.Stop();
                    var duration = execResult.ActualDuration;

                    // 直接累计已执行线路的预计用时，避免从总量中扣除剩余和跳过用时产生消减误差。
                    remainingEstimatedTime -= route.AdjustedTime;
                    consumedEstimatedTime += route.AdjustedTime;

                    // 联机模式：检测路线跳过（需求 1）
                    if (execResult.SkipRouteRequested && _multiplayerCoordinator != null && _coordinatorClientRef != null)
                    {
                        if (execResult.PositionRendezvousSyncId is { } rendezvousSyncId)
                        {
                            _logger.LogWarning("[定位恢复] 路线 {Route} 未完整执行，等待原房间集合指令：{SyncId}", route.FileName, rendezvousSyncId);
                            await _multiplayerCoordinator.RequestPositionRendezvousAsync(currentRouteIndex, rendezvousSyncId, _ct);
                            skippedCount++;
                            continue; // 下一条执行实际传送并等待同一个同步点，不给本条写 CD。
                        }
                        if (execResult.InterruptedFightTargetRoute is int target)
                        {
                            _ct.ThrowIfCancellationRequested();
                            if (target <= routeIndex || target >= groupRoutes.Count)
                                throw new MultiplayerSessionFailedException($"战斗跳段目标已不在当前路线表内：{target}");
                            // 一次命令可能跨数条路线。实际移动循环索引，不写 CD，
                            // 不把中间路线逐一当成异常消耗熔断额度；目标仍走正常的传送同步。
                            skippedCount += target - routeIndex;
                            remainingEstimatedTime -= groupRoutes.Skip(routeIndex + 1).Take(target - routeIndex - 1).Sum(r => r.AdjustedTime);
                            count = target - startIndex;
                            routeIndex = target - 1;
                            continue;
                        }
                        var roundEndRerunRequested = execResult.RoundEndRerunRequested;
                        if (roundEndRerunRequested)
                        {
                            // 复苏线路是本轮末重跑计划的一部分，不是会话级异常跳过：
                            // 保留路线进度对齐，但不得消耗连续跳过熔断额度，也不得重试当前线路。
                            consecutiveSkipCount = 0;
                            consecutiveNoSkipRetryCount = 0;
                            _logger.LogInformation("[联机][重试模式] 路线 {Name} 已标记轮末重跑，跳过本轮剩余执行（原因: {Reason}）",
                                route.FileName, execResult.SkipRouteReason);
                        }
                        else
                        {
                            consecutiveSkipCount++;
                            _logger.LogWarning("[联机] 路线 {Name} 被跳过（原因: {Reason}），连续跳过: {Count}/{Max}",
                                route.FileName, execResult.SkipRouteReason, consecutiveSkipCount, _config.MaxConsecutiveSkips);
                        }

                        // 不在这里上报 Normal — 保持 IsAbnormal 状态，
                        // 让 MemberStatusChanged 重评估能放行正在等的正常玩家。
                        // Normal 会在下一个同步点等待前上报（PathExecutor 中 _needReportNormalBeforeSync）。

                        // === 路线跳过对齐修复（sync-point-route-skip-alignment）===
                        // 智能跳过决策与进度广播
                        if (_multiplayerCoordinator != null)
                        {
                            // 获取当前路线索引（使用外部作用域的 currentRouteIndex）
                            // count 已递增，需要减1
                            int routeIdx = startIndex + count - 1;
                            
                            // 智能跳过决策
                            bool shouldSkip = roundEndRerunRequested || ShouldSkipRoute(routeIdx);
                            
                            if (!shouldSkip)
                            {
                                // 不跳过路线：递增连续不跳过重试计数
                                consecutiveNoSkipRetryCount++;
                                _logger.LogInformation("[联机] 智能跳过决策：不跳过路线 {Index}（对方进度 <= 目标路线），重试计数: {Retry}/{Max}",
                                    currentRouteIndex, consecutiveNoSkipRetryCount, MaxNoSkipRetries);
                                
                                if (consecutiveNoSkipRetryCount >= MaxNoSkipRetries)
                                {
                                    // 达到上限，强制跳过
                                    _logger.LogWarning("[联机] 连续不跳过重试达到上限（{Max}次），强制跳过路线 {Index}",
                                        MaxNoSkipRetries, currentRouteIndex);
                                    shouldSkip = true;
                                    consecutiveNoSkipRetryCount = 0;
                                }
                                else
                                {
                                    // 继续重试当前路线
                                    _logger.LogInformation("[联机] 继续重试当前路线 {Index}（新 PathExecutor 实例）", currentRouteIndex);
                                    continue; // 重新执行当前路线
                                }
                            }
                            
                            if (shouldSkip)
                            {
                                // 确认跳过：重置重试计数，广播进度，通知对方
                                consecutiveNoSkipRetryCount = 0;
                                
                                // 立即广播新进度（解决进度广播时机窗口期）
                                await _coordinatorClientRef.SendMemberProgressAsync(currentRouteIndex + 1);
                                _logger.LogDebug("[联机] 已广播跳过后进度: 路线 {Index}", currentRouteIndex + 1);
                                
                                // === 等待点上报修复（skip-route-wait-point-report）===
                                // 先发送 RouteSkipped（立即放行）
                                await _multiplayerCoordinator.NotifyRouteSkippedAsync(currentRouteIndex);
                                
                                // 再发送 WaitPointReport（等待点对齐）
                                // 获取当前世界轮次
                                int worldRound = GetCurrentWorldRound();
                                // 获取路线ID
                                string routeId = currentRouteIndex.ToString();
                                // 获取下一个同步点（优先选择"传送必同步"的同步点）
                                string nextSyncPointId = await GetNextSyncPointForWaitPointAsync(currentRouteIndex, groupRoutes);
                                
                                if (!string.IsNullOrEmpty(nextSyncPointId))
                                {
                                    try
                                    {
                                        // 上报等待点（带容错处理）
                                        bool reportSuccess = await _multiplayerCoordinator.ReportWaitPointAsync(routeId, nextSyncPointId, worldRound);
                                        
                                        if (reportSuccess)
                                        {
                                            _logger.LogInformation("[联机] 等待点上报成功: Route={RouteId}, SyncPoint={SyncPointId}, Round={WorldRound}", 
                                                routeId, nextSyncPointId, worldRound);
                                        }
                                        else
                                        {
                                            // 上报失败，记录日志但不阻塞执行
                                            _logger.LogWarning("[联机] 第 {WorldRound} 轮路线 {RouteId} 的等待点 {SyncPointId} 上报失败，本机沿用已发起的路线跳过通知",
                                                worldRound, routeId, nextSyncPointId);
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        // 异常处理：记录日志但不阻塞执行
                                        _logger.LogWarning(ex, "[联机] 第 {WorldRound} 轮路线 {RouteId} 的等待点 {SyncPointId} 上报出错，本机继续按路线跳过处理。原因：{Reason}",
                                            worldRound, routeId, nextSyncPointId, ex.Message);
                                    }
                                }
                                else
                                {
                                    _logger.LogWarning("[联机] 无法获取下一个同步点，跳过等待点上报");
                                }
                                // === 等待点上报修复结束 ===
                                
                                // 设置跳过下一个同步点标志
                                _multiplayerCoordinator.SetSkipNextSyncPoint();
                            }
                        }
                        // === 路线跳过对齐修复结束 ===

                        // 检查连续跳过是否达到上限
                        if (!roundEndRerunRequested && consecutiveSkipCount >= _config.MaxConsecutiveSkips)
                        {
                            _logger.LogError("[联机] 连续跳过达到上限（{Max}次），触发会话级异常退出", _config.MaxConsecutiveSkips);
                            // 连续跳过达上限 = 会话级异常退出，不再把这次误收尾成正常完成。
                            // 先补本地异常终止标记，再保留原有房主/成员散场分叉。
                            _stopReason = "连续跳过路线达到上限";
                            MarkCoordinatedRestartRequired(); // 真异常中止：守护强制重开 + 上报房间协同中止（hoeing-multiplayer-coordinated-abort-restart）
                            _ = _multiplayerCoordinator?.ReportCoordinatedAbortAsync("连续跳过路线达到上限");
                            _sessionTerminated = true;
                            try { _linkedStopCts?.Cancel(); }
                            catch (ObjectDisposedException) { }
                            catch { }
                            if (_multiplayerCoordinator.IsHost)
                            {
                                try { await _coordinatorClientRef.CloseRoomAsync(); } catch (Exception ex2)
                                {
                                    _logger.LogWarning(ex2, "[联机] 广播关闭房间失败（静默忽略）");
                                }
                            }
                            else
                            {
                                try { await _coordinatorClientRef.ReportMemberStatusAsync(MemberStatus.Offline); } catch (Exception ex2)
                                {
                                    _logger.LogWarning(ex2, "[联机] 上报 Offline 失败（静默忽略）");
                                }
                            }
                            _multiplayerCoordinator.Degrade("连续跳过路线达到上限");
                            break; // 退出路线循环
                        }

                        skippedCount++;
                        continue; // 跳到下一条路线，不记录 CD
                    }

                    var completedThisRoute = cooperative != null ? execResult.CooperativeOutcome == RerunRouteOutcome.Completed : execResult.FullyCompleted;
                    if (completedThisRoute)
                    {
                        hostWorldCompletedRoutes?.Add(route);
                        _pot?.RecordCompletedRoutes(hostWorldCompletedRoutes!.Count);
                        if (_hostWorldRoom) await ReportVerifiedStandbyOwnerRouteAsync(route, duration);
                        consecutiveSkipCount = 0; // 正常完成，归零连续跳过计数
                        consecutiveNoSkipRetryCount = 0; // 路线跳过对齐修复：正常完成时重置不跳过重试计数
                        // 联机模式：路线正常完成，确保状态为 Normal（可能之前是 Rejoining/Reviving）
                        if (_coordinatorClientRef != null && _multiplayerCoordinator != null)
                        {
                            try { await _coordinatorClientRef.ReportMemberStatusAsync(MemberStatus.Normal, ct: _ct); } catch { }
                        }
                        
                        // === 线路同步检查点（需求 10）：路线完成时上报进度 ===
                        if (_multiplayerCoordinator?.RouteSyncCoordinator != null && _config.MultiplayerEnabled)
                        {
                            try
                            {
                                await _multiplayerCoordinator.RouteSyncCoordinator.ReportRouteCompletion(currentRouteIndex);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "[联机] 路线完成进度上报异常");
                            }
                        }

                        // 联机模式下只有房主记录 CD（刷的是房主家的怪，成员只是协助）。
                        // 成员记 CD 会导致：第二轮自己当房主时上传给服务器的"非 CD 路线"少一大块，
                        // 自己家的怪没被刷却被记成已完成（测试反馈：4p 做地主只刷第 8 条，2/3p 做地主一条都不刷）。
                        // hoeing-multiplayer-solo-debug-mode Req5：单人调试模式恒不记 CD（无论单机/联机、房主/成员），
                        // 避免调试跑把线路标记为已完成，污染当天/CD 周期内的正常锄地。决策抽成纯函数（PBT 守护，Property 3）。
                        bool shouldRecordCd = SoloDebugDecisions.ShouldRecordCd(
                            _config.MultiplayerEnabled,
                            _multiplayerCoordinator?.IsHost ?? false,
                            _config.SoloDebugMode);
                        if (shouldRecordCd)
                        {
                            _cdManager.RecordCompletion(route, duration);
                            _cdManager.UpdateAllRecords(routes);
                        }
                        else if (_config.SoloDebugMode)
                        {
                            _logger.LogDebug("[单人调试模式] 路线 {Name} 正常完成，单人调试模式下不记本地 CD（避免污染当天正常锄地）", route.FileName);
                        }
                        else
                        {
                            _logger.LogDebug("[联机] 成员模式：路线 {Name} 正常完成，但刷的是房主世界，不记本地 CD", route.FileName);
                        }
                    }
                    else
                    {
                        _logger.LogWarning("路线 {Name} 未取得完整执行结果，本次未记录路线 CD", route.FileName);
                    }

                    // 计算预计剩余时间
                    var actualUsedTime = (DateTime.Now - groupStartTime).TotalSeconds;
                    var tsRemain = EstimateRemainingTime(remainingEstimatedTime, consumedEstimatedTime, actualUsedTime);

                    _logger.LogInformation(
                        "{Prefix}第 {N}/{T} 条线路 {Name}：{Result}。该组预计剩余: {H}时{Min}分{S}秒",
                        roundPrefix, startIndex + count, groupRoutes.Count, route.FileName,
                        completedThisRoute ? "已完整执行" : "未取得完整执行结果",
                        (int)tsRemain.TotalHours, tsRemain.Minutes, tsRemain.Seconds);
                    completedCount++;
                }
            }
            catch (MultiplayerSessionFailedException) { throw; }
            catch (OperationCanceledException) when (_multiplayerCoordinator != null) { throw; }
            catch (Exception) when (cooperative != null || _hostWorldRoom)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Prefix}执行路线 {Name} 出错: {Msg}，本条路线的处理已中断", roundPrefix, route.FileName, ex.Message);
            }
        }

        // === 路线边界锚点：轮末收口（route-anchor，默认关闭）===
        // 最后一条路线完成同样需要全员确认（Finished），避免个别成员提前关房/离场。
        if (!await TryFinishRoundBoundaryAsync(startIndex + count - 1, _routeAnchorSkippedSnapshot, skippedCount, _ct))
        {
            _stopReason = "轮末边界锚点未放行";
            MarkCoordinatedRestartRequired(); // 真异常中止：守护强制重开 + 上报房间协同中止（hoeing-multiplayer-coordinated-abort-restart）
            _ = _multiplayerCoordinator?.ReportCoordinatedAbortAsync("轮末边界锚点未放行");
            _sessionTerminated = true;
            try { _linkedStopCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            catch { }
        }

        // 本轮锄地结束统计：用时 + 完成/跳过线路数（需求：每轮结束输出统计信息）
        // 使用 try-catch 确保即使被取消（如经验上限触发）也能输出汇总日志。
        try
        {
            var roundElapsed = DateTime.Now - groupStartTime;
            _logger.LogInformation(
                "{Prefix}本轮锄地结束统计：用时 {H}时{Min}分{S}秒，完成 {Done} 条 / 跳过 {Skip} 条（计划共 {Total} 条）",
                roundPrefix,
                (int)roundElapsed.TotalHours, roundElapsed.Minutes, roundElapsed.Seconds,
                completedCount, skippedCount, groupRoutes.Count);
        }
        catch (OperationCanceledException)
        {
            // 取消异常：汇总日志已输出，继续向上传播取消信号
            var roundElapsed = DateTime.Now - groupStartTime;
            _logger.LogInformation(
                "{Prefix}本轮锄地结束统计（被中断）：用时 {H}时{Min}分{S}秒，完成 {Done} 条 / 跳过 {Skip} 条（计划共 {Total} 条）",
                roundPrefix,
                (int)roundElapsed.TotalHours, roundElapsed.Minutes, roundElapsed.Seconds,
                completedCount, skippedCount, groupRoutes.Count);

            // 保存被中断这轮的统计信息，供经验上限退出时在 Start.finally 补输出"本轮锄地结束统计"格式日志。
            // （该格式只在此 catch 块输出一次；Start.finally 的 [联机][经验上限] 汇总不含完成数/跳过数。）
            _expCapRoundPrefix = roundPrefix;
            _expCapCompletedCount = completedCount;
            _expCapSkippedCount = skippedCount;
            _expCapTotalRoutes = groupRoutes.Count;
            _expCapGroupStartTime = groupStartTime;
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Prefix}输出本轮锄地汇总日志时异常（忽略）", roundPrefix);
        }
        if (cooperative != null) cooperative.FlowReachedEnd = true;
        if (cooperative?.Session != null)
            await RunCooperativeRerunAsync(
                cooperative, roundPrefix, groupRoutes.Count,
                roundContext?.Round1Based ?? GetCurrentWorldRound());
        else
            await RunLegacyRoundEndRerunAsync(roundContext, groupRoutes, hostWorldCompletedRoutes);
        if (hostWorldCompletedRoutes != null)
        {
            EnsureCooperativeExecutionAllowed();
            if (cooperative?.Session != null)
                foreach (var plan in cooperative.Plans)
                    if (cooperative.NormalCompleted.Contains(plan.Manifest.RouteId)) hostWorldCompletedRoutes.Add(plan.Route);
            // In rotating worlds an ordinary per-route skip does not stop the whole round.
            // Individual CD evidence is separate; only a genuinely completed route earns it.
            _hostWorldExecutorReachedEnd = startIndex < groupRoutes.Count
                && (_multiWorldRoundLoopEngaged && _pot?.Plan == null || groupRoutes.Skip(startIndex).All(hostWorldCompletedRoutes.Contains));
            if (_pot != null)
            {
                _pot.RecordCompletedRoutes(hostWorldCompletedRoutes.Count);
                if (!_hostWorldRoom)
                {
                    // 普通单世界没有借世界的 finish 回执。末线全部执行者到齐再允许房主关房。
                    if (!_pot.IsSolo && !await new SyncBarrier(_coordinatorClientRef!).WaitAsync(
                            _pot.Plan == null ? "pot_end_1" : "chuansan_end_" + roundContext?.Round1Based, _pot.Round.MemberNames.Count, 120, _ct))
                        throw new MultiplayerSessionFailedException("本轮未确认所有罐子执行者收尾");
                    if (_pot.Plan == null) _completedNormally = _hostWorldExecutorReachedEnd;
                }
            }
        }
    }

    internal static TimeSpan EstimateRemainingTime(double remainingEstimatedTime, double consumedEstimatedTime, double actualUsedTime)
    {
        var remaining = Math.Max(0, remainingEstimatedTime);
        var predicted = consumedEstimatedTime > 0
            ? Math.Max(0, remaining * actualUsedTime / consumedEstimatedTime)
            : remaining;

        // 预测仅用于进度日志，无法转换为有效时长时沿用原始剩余用时。
        if (!double.IsFinite(predicted) || predicted >= TimeSpan.MaxValue.TotalSeconds)
            predicted = remaining;

        return TimeSpan.FromSeconds(predicted);
    }

    /// <summary>
    /// 旧轮末统一重跑（hoeing-route-retry-round-end-refactor 原实现）。
    ///
    /// 保留原因：新协同重跑需要房间内全员宣告 hoeing.rerun.v1。能力缺失时（房间内有旧版本成员、
    /// 或服务器较旧）本端按兼容门控**退回本路径**——"不启用新机制"不等于"不重跑"。
    /// 行为与原实现逐字一致（本地标记集合 + 轮末屏障 + syncId 后缀 + 至少一条重跑成功才去神像）。
    /// 协作路径（cooperative != null）不会走到这里。
    /// </summary>
    private async Task RunLegacyRoundEndRerunAsync(MultiWorldRoundContext? roundContext, List<RouteInfo> groupRoutes,
        HashSet<RouteInfo>? hostWorldCompletedRoutes)
    {
        if (_executionEngine == null || !_config.MultiplayerEnabled || _multiplayerCoordinator == null)
            return;

        var executionEngine = _executionEngine;
        try
        {
            var rerunSet = executionEngine.TakeRouteRerunMarkSet();
            var rerunSucceeded = false;
            if (rerunSet.Count > 0)
            {
                var rerunRound = roundContext?.Round1Based ?? GetCurrentWorldRound();
                var rerunSyncIdSuffix = $"_rerun_r{rerunRound}";
                _logger.LogInformation(
                    "[联机][重试模式] 本轮结束，检测到 {N} 条需重跑线路，开始轮末统一重跑（轮次={Round}，同步点后缀={Suffix}）",
                    rerunSet.Count, rerunRound, rerunSyncIdSuffix);

                // 先让每名成员实际传送到七天神像，再由协调服务确认全员就绪。
                // 任何超时/未确认都不能放行重跑，避免复苏者还没回血就进入线路。
                var statueReady = await EnsureAllPlayersAtStatueBeforeRerunAsync(rerunRound, _ct);
                if (!statueReady)
                {
                    _logger.LogWarning(
                        "[联机][重试模式] 七天神像门禁未完成，本轮只取消轮末重跑，保留联机房间和世界轮次");
                    return;
                }

                // 兼容性路线屏障：神像屏障已经严格确认全员就绪；本屏障只负责保留原有轮末路线收口语义。
                // 它超时放行不会绕过上面的神像确认。
                try
                {
                    var rerunBarrierId = $"round_rerun_{rerunRound}";
                    _logger.LogInformation("[联机][重试模式] 轮末重跑屏障开始等待全员: {SyncId}", rerunBarrierId);
                    var rerunBarrier = new SyncBarrier(_multiplayerCoordinator.Client, 120);
                    var barrierOk = await rerunBarrier.WaitAsync(rerunBarrierId, _ct);
                    _logger.LogInformation(
                        "[联机][重试模式] 轮末集合点 {SyncId} 的等待已结束，{Result}，继续处理已标记的重跑路线",
                        rerunBarrierId, barrierOk ? "已确认全员到达" : "未取得全员到达确认");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[联机][重试模式] 轮末重跑屏障异常，放行继续重跑");
                }

                foreach (var routeIdx in rerunSet)
                {
                    if (executionEngine.IsRouteRerunDone(routeIdx))
                        continue;

                    var rerunRoute = groupRoutes.ElementAtOrDefault(routeIdx);
                    if (rerunRoute == null)
                    {
                        _logger.LogWarning("[联机][重试模式] 轮末重跑线路索引 {Idx} 无效，跳过", routeIdx);
                        continue;
                    }

                    double? verifiedDuration = null;
                    try
                    {
                        var result = await executionEngine.ExecuteRoute(rerunRoute, _ct, routeIdx, rerunSyncIdSuffix);
                        if (hostWorldCompletedRoutes != null)
                        {
                            if (!result.FullyCompleted) continue;
                            verifiedDuration = result.ActualDuration;
                        }
                        executionEngine.MarkRouteRerunDone(routeIdx);
                        rerunSucceeded = true;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[联机][重试模式] 轮末重跑线路 {Idx} 异常，继续处理其他标记线路", routeIdx);
                        continue;
                    }
                    if (verifiedDuration.HasValue)
                    {
                        await ReportVerifiedStandbyOwnerRouteAsync(rerunRoute, verifiedDuration.Value);
                        hostWorldCompletedRoutes!.Add(rerunRoute);
                    }
                }

                if (rerunSucceeded)
                {
                    try
                    {
                        await TeleportToStatueForRerunAsync(_ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[联机][重试模式] 轮末收尾去神像失败，继续后续流程");
                    }
                }
            }
        }
        finally
        {
            executionEngine.ClearRerunRoundState();
        }
    }

    // 新旧轮末补跑共用此入口，保护覆盖打开地图、传送、回血；不覆盖后续全员屏障。
    private Task TeleportToStatueForRerunAsync(CancellationToken ct, bool prepareMap = false)
    {
        async Task Teleport(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var tp = new TpTask(token);
            if (prepareMap) await tp.OpenBigMapUi(retryCount: 2);
            await tp.TpToStatueOfTheSeven(requireLoadingScreen: prepareMap);
        }

        return _worldStateMonitor is { } monitor
            ? monitor.RunWithTeleportSuppressionAsync(Teleport, ct)
            : Teleport(ct);
    }

    private async Task<bool> EnsureAllPlayersAtStatueBeforeRerunAsync(int worldRound, CancellationToken ct)
    {
        if (_multiplayerCoordinator == null || _coordinatorClientRef == null)
            throw new InvalidOperationException("轮末重跑要求有效的联机协调会话");

        ct.ThrowIfCancellationRequested();
        var client = _coordinatorClientRef;
        var barrierId = $"round_rerun_statue_{worldRound}";
        var rosterCount = client.FrozenRouteExecutorCount
            ?? client.CurrentPlayerList?.Count(p => !string.IsNullOrWhiteSpace(p.PlayerUid)) ?? 0;
        var expectedCount = CooperativeRerunTaskDecisions.ResolveExpectedPlayerCount(
            rosterCount,
            _config.ExpectedPlayerCount);

        _logger.LogInformation(
            "[联机][重试模式] 重跑前先传送七天神像，固定等待本轮 {Expected} 名成员回血确认（轮次={Round}）",
            expectedCount, worldRound);

        const int maxTeleportAttempts = 3;
        Exception? lastTeleportError = null;
        for (var attempt = 1; attempt <= maxTeleportAttempts; attempt++)
        {
            try
            {
                // 复苏/回主页自愈可能把当前 UI 留在非地图界面；每次重试先显式恢复地图入口，
                // 再调用神像传送，避免把一次界面竞态升级为整组任务失败。
                await TeleportToStatueForRerunAsync(ct, prepareMap: true);
                lastTeleportError = null;
                break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastTeleportError = ex;
                _logger.LogWarning(ex,
                    "[联机][重试模式] 本机传送七天神像失败（{Attempt}/{Max}），等待门禁重试",
                    attempt, maxTeleportAttempts);
                if (CooperativeRerunTaskDecisions.ShouldRetryStatueTeleport(attempt, maxTeleportAttempts))
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }

        if (lastTeleportError != null)
        {
            var reason = $"本机七天神像传送失败: {lastTeleportError.Message}";
            await client.ReportBarrierFailureAsync(barrierId, reason);
            _logger.LogWarning("[联机][重试模式] {Reason}，广播门禁失败并取消本次重跑", reason);
            return false;
        }

        var barrier = new SyncBarrier(_multiplayerCoordinator.Client, 120);
        var result = await barrier.WaitForResultAsync(barrierId, expectedCount, 120, ct);
        if (!CooperativeRerunTaskDecisions.AllowsStatueRerun(result))
        {
            var reason = result == SyncBarrierWaitResult.Failed
                ? "其他成员七天神像传送/回血失败"
                : $"轮末七天神像确认超时（固定人数={expectedCount}）";
            // 超时也写入服务端失败状态，给尚未收到广播的成员补发同一终态。
            await client.ReportBarrierFailureAsync(barrierId, reason);
            _logger.LogWarning("[联机][重试模式] {Reason}，本次轮末重跑安全取消", reason);
            return false;
        }

        _logger.LogInformation(
            "[联机][重试模式] 固定成员已完成七天神像确认，允许开始轮末重跑（轮次={Round}，人数={Expected}）",
            worldRound, expectedCount);
        return true;
    }

    private async Task RunCooperativeRerunAsync(
        CooperativeTaskScope cooperative, string roundPrefix, int totalRoutes, int worldRound)
    {
        EnsureCooperativeExecutionAllowed();
        var session = cooperative.Session ?? throw new InvalidOperationException("共同重跑会话未建立");
        var snapshot = await session.CompleteNormalAsync(_ct);
        if (snapshot.Stage == RerunStage.Completed) return;
        var statueReady = await EnsureAllPlayersAtStatueBeforeRerunAsync(worldRound, _ct);
        if (!statueReady)
        {
            await CancelCooperativeReplayAsync(
                cooperative, session, snapshot.Plan,
                "轮末七天神像门禁失败，安全取消本次共同重跑");
            return;
        }
        var byId = cooperative.Plans.ToDictionary(p => p.Manifest.RouteId, StringComparer.Ordinal);
        var replayIds = snapshot.Plan.ToArray();
        var completed = 0;
        var incomplete = 0;
        var timer = Stopwatch.StartNew();
        foreach (var routeId in replayIds)
        {
            EnsureCooperativeExecutionAllowed();
            if (!byId.TryGetValue(routeId, out var plan))
                throw new InvalidOperationException("共同重跑计划包含本地不存在的路线: " + routeId);
            var context = session.CreateContext(plan, true);
            _multiplayerCoordinator?.ResetSyncTimeoutCount();
            var remaining = replayIds.Skip(completed + incomplete).Sum(id => byId[id].Route.AdjustedTime);
            lock (AutoHoeingProgress.Sync)
            {
                AutoHoeingProgress.IsRunning = true;
                AutoHoeingProgress.RoundPrefix = roundPrefix + "[重跑] ";
                AutoHoeingProgress.CurrentRouteIndex = plan.Manifest.OriginalIndex + 1;
                AutoHoeingProgress.TotalRoutes = totalRoutes;
                AutoHoeingProgress.RouteFileName = plan.Route.FileName;
                AutoHoeingProgress.RouteEstimatedSeconds = plan.Route.AdjustedTime;
                AutoHoeingProgress.RoundRemainingSeconds = remaining;
            }
            _coordinatorClientRef?.UpdateRouteProgress(plan.Manifest.OriginalIndex, DateTime.UtcNow, plan.Route.AdjustedTime);
            await PrepareCooperativeReplayAsync();
            var result = await _executionEngine!.ExecuteRoute(plan.Route, _ct, plan.Manifest.OriginalIndex, cooperativeContext: context);
            EnsureCooperativeExecutionAllowed();
            _shouldSwitchFurina = result.ShouldSwitchFurina;
            if (result.CooperativeOutcome is RerunRouteOutcome.Failed or RerunRouteOutcome.Cancelled)
            {
                // 失败/取消也必须先把本线路终态提交给服务端：服务端据此对全员统一 Abort 并给出同一原因，
                // 队友不会停在"等一个不会到达的人"。提交本身可能因服务端已中止而抛，属预期，按失败收口即可。
                try
                {
                    await session.CompleteRouteAsync(context, result.CooperativeOutcome, _ct);
                }
                catch (OperationCanceledException) when (_ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[共同重跑] 提交失败终态后服务端已中止，按失败收口");
                }
                CooperativeRerunTaskDecisions.ThrowIfTerminalFailure(result.CooperativeOutcome);
            }
            await session.CompleteRouteAsync(context, result.CooperativeOutcome, _ct);
            if (result.CooperativeOutcome == RerunRouteOutcome.Completed)
            {
                completed++;
                if (_hostWorldRoom) await ReportVerifiedStandbyOwnerRouteAsync(plan.Route, result.ActualDuration);
                if (!cooperative.NormalCompleted.Contains(routeId) && SoloDebugDecisions.ShouldRecordCd(
                    _config.MultiplayerEnabled, _multiplayerCoordinator?.IsHost ?? false, _config.SoloDebugMode))
                {
                    _cdManager.RecordCompletion(plan.Route, result.ActualDuration);
                    _cdManager.Save();
                }
                if (_coordinatorClientRef != null)
                    await _coordinatorClientRef.ReportMemberStatusAsync(MemberStatus.Normal, ct: _ct);
                cooperative.NormalCompleted.Add(routeId);
            }
            else incomplete++;
        }
        EnsureCooperativeExecutionAllowed();
        if (replayIds.Length > 0)
            await TeleportToStatueForRerunAsync(_ct);
        await session.FinishAsync(_ct);
        _logger.LogInformation("{Prefix}[共同重跑] 完成 {Done} / 未完整 {Incomplete} / 计划 {Total}，用时 {Seconds:F1} 秒",
            roundPrefix, completed, incomplete, replayIds.Length, timer.Elapsed.TotalSeconds);
    }

    /// <summary>
    /// 神像门禁失败时安全结束协同重跑：逐条提交 Incomplete + 整条线路豁免，
    /// 让服务端把会话正常收口到 Completed；不能用 Abort，否则守护会把整个联机组重开。
    /// </summary>
    private async Task CancelCooperativeReplayAsync(
        CooperativeTaskScope cooperative,
        CooperativeRerunSession session,
        IReadOnlyList<string> replayIds,
        string reason)
    {
        var byId = cooperative.Plans.ToDictionary(p => p.Manifest.RouteId, StringComparer.Ordinal);
        foreach (var routeId in replayIds)
        {
            EnsureCooperativeExecutionAllowed();
            if (!byId.TryGetValue(routeId, out var plan))
                throw new InvalidOperationException("共同重跑计划包含本地不存在的线路: " + routeId);

            var context = session.CreateContext(plan, true);
            context.MarkIncomplete(reason);
            await session.CompleteRouteAsync(context, RerunRouteOutcome.Incomplete, _ct);
        }

        if (replayIds.Count > 0)
            await session.FinishAsync(_ct);

        _logger.LogWarning("[共同重跑] {Reason}，已安全取消 {Count} 条重跑线路，未退出联机世界",
            reason, replayIds.Count);
    }

    private async Task PrepareCooperativeReplayAsync()
    {
        EnsureCooperativeExecutionAllowed();
        if (_shouldSwitchFurina)
        {
            _shouldSwitchFurina = false;
            var switchPath = Path.Combine(_dataDir, "assets", "强制黑芙.json");
            if (File.Exists(switchPath))
            {
                var task = PathingTask.BuildFromFilePath(switchPath);
                if (task != null)
                    await new PathExecutor(_ct) { PartyConfig = _partyConfig }.Pathing(task);
            }
        }
        await _cookingService.TryUseCooking(_config.CookingNames, _ct);
        EnsureCooperativeExecutionAllowed();
    }

    private bool RequiresLocalRouteValidation => _roomUsesLocalRoutes || _confirmedRoutePackageId != _routePackageId;
    private bool CanAutoUpdateRoutes =>
        (_roomRouteIdentityKnown ? _roomAllowsRouteUpdate : _config.AutoUpdateRoutes)
        && !_roomUsesLocalRoutes && !_routeUpdateFailed;

    /// <summary>选定本轮线路来源并持有租约。尝试修复后须重读线路，因为超时时安装事务可能已提交。</summary>
    private async Task<bool> RunAutoUpdateRoutesAsync(CancellationToken? operationToken = null, bool forceRepair = false)
    {
        var token = operationToken ?? _ct;
        await _routePackagePreparation.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (_routePackageTaskEnded) throw new HoeingStartupException("本地线路", "线路任务已经结束");
            if (_routesPrepared && !forceRepair) return false;
            if (_routePackageExecutionStarted)
                throw new HoeingStartupException("本地线路", "线路已经执行，不能重新安装或改变本轮线路包");

            var allowUpdate = CanAutoUpdateRoutes;
            if (forceRepair && !allowUpdate) return false;
            var pin = _routePackageId.Length == 0 ? null : _routePackageId;
            string? installed = null;
            if (allowUpdate)
            {
                using var downloadBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
                // 为第二次线路校验的 90 秒等待留出回退、重读和上报时间。
                if (forceRepair) downloadBudget.CancelAfter(TimeSpan.FromSeconds(60));
                else if (_config.MultiplayerRole == "member")
                    downloadBudget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_config.PartyTimeoutSeconds / 2, 15, 90)));
                var downloadToken = downloadBudget.Token;
                try
                {
                    // 统一线路下载地址 > 本机线路下载地址 > 按（统一后的）任务服务器地址推导；填写的地址原样使用（可填 IP/HTTP）。
                    var (routeAddress, exactRouteAddress) = AutoHoeingRouteUpdater.SelectDownloadAddress(
                        OnlineServerConfig.EffectiveRouteDownloadServer(_config.RouteDownloadUrl),
                        OnlineServerConfig.EffectiveHoeingTaskServer(_config.CoordinatorServerUrl));
                    installed = UpdateHoeingRoutes != null
                        ? await UpdateHoeingRoutes(pin, forceRepair, downloadToken)
                        : await EnsureRouteUpdaterLease().EnsureAsync(
                            routeAddress, pin, downloadToken,
                            forceRepair, _routePackageLease, exactServerAddress: exactRouteAddress);
                    token.ThrowIfCancellationRequested();
                    if (!NexusBGI.RoutePackages.RoutePackageArchive.IsValidId(installed) || (pin != null && installed != pin))
                        throw new InvalidDataException("安装器未确认目标线路包");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                    or System.Net.Http.HttpRequestException or JsonException or OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    _routeUpdateFailed = true;
                    installed = null;
                    _logger.LogWarning(ex, "[线路整包] 自动更新失败，尝试使用现有本地线路：{Reason}", ex.Message);
                }
            }

            var onlinePrepared = installed != null;
            if (!onlinePrepared)
            {
                try
                {
                    installed = await EnsureRouteUpdaterLease().VerifyInstalledAsync(_routePackageLease!, token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    throw new HoeingStartupException("本地线路", "无法安全读取现有线路：" + ex.Message, ex);
                }
            }
            token.ThrowIfCancellationRequested();
            if (!_roomRouteIdentityKnown)
            {
                _routePackageId = installed ?? "";
                _roomUsesLocalRoutes = !onlinePrepared;
                _roomAllowsRouteUpdate = onlinePrepared;
                _roomRouteIdentityKnown = true;
            }
            _confirmedRoutePackageId = installed ?? "";
            _routesPrepared = true;
            _logger.LogInformation(
                "[线路整包] {Source}：已确认={Package}，本轮目标={Target}，房主允许更新={RoomAllow}，本地模式={LocalMode}，下载失败={Failed}",
                onlinePrepared ? "已校验目标包" : "使用本地线路",
                installed ?? "无",
                _routePackageId.Length == 0 ? "无" : _routePackageId,
                _roomAllowsRouteUpdate,
                _roomUsesLocalRoutes,
                _routeUpdateFailed);
            return onlinePrepared || forceRepair;
        }
        finally { _routePackagePreparation.Release(); }
    }

    private AutoHoeingRouteUpdater EnsureRouteUpdaterLease()
    {
        _routePackageUpdater ??= AutoHoeingRouteUpdateTask.CreateUpdater();
        _routePackageLease ??= _routePackageUpdater.AcquireLease();
        return _routePackageUpdater;
    }

    private async Task SealRoutePackageForExecutionAsync(CancellationToken ct, bool routeHashesVerified)
    {
        await _routePackagePreparation.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_routePackageTaskEnded || !_routesPrepared || !_roomRouteIdentityKnown)
                throw new HoeingStartupException("本地线路", "本轮线路尚未准备完成");
            if (RequiresLocalRouteValidation && !routeHashesVerified)
                throw new HoeingStartupException("路线一致性", "本地线路尚未通过全队一致性校验");
            if (_routePackageLease != null) await _routePackageLease.SealForExecutionAsync(ct);
            _routePackageExecutionStarted = true;
        }
        finally { _routePackagePreparation.Release(); }
    }

    public static List<string> ResolveAllHoeingRouteDirs(AutoHoeingConfig config)
    {
        // 变体解析与执行来源一致；官方模式绝不从同名本地/旧 Assets 借用文件。
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(config.FixedDebugRoutePath)) dirs.Add(config.FixedDebugRoutePath);
        else if (AutoHoeingRoutePaths.IsLocalSelection(config.SelectedBuiltinRoute))
            dirs.Add(AutoHoeingRoutePaths.ResolveSelection(config.SelectedBuiltinRoute, config.MultiplayerEnabled));
        else if (config.MultiplayerEnabled)
        {
            dirs.Add(AutoHoeingRoutePaths.PathingRoot);
            dirs.Add(AutoHoeingRoutePaths.BuiltinRoot);
        }
        else
        {
            dirs.Add(Path.Combine(Global.UserRoot, "JsScript", "AutoHoeingOneDragon", "pathing"));
            dirs.Add(AutoHoeingRoutePaths.LegacyLocalRoot);
            dirs.Add(AutoHoeingRoutePaths.LocalRoot);
        }
        return dirs.Where(Directory.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<RouteInfo> LoadRoutesBasedOnConfig()
    {
        if (!string.IsNullOrWhiteSpace(_config.FixedDebugRoutePath))
            return LoadFixedDebugRoutes(_config.FixedDebugRoutePath);
        var path = ResolveSelectedRouteDirectory();
        if (!Directory.Exists(path))
        {
            if (_pot != null || _config.MultiplayerEnabled || AutoHoeingRoutePaths.IsLocalSelection(_config.SelectedBuiltinRoute))
                throw new HoeingMissingResourceException("所选线路目录不存在：" + path + "。请更新整包或明确选择本地线路，不会回退旧 Assets。");
            path = Path.Combine(AutoHoeingRoutePaths.LegacyLocalRoot, "DebugRoutes"); // 保持原单机默认行为。
        }
        return LoadFixedDebugRoutes(path);
    }

    private string ResolveSelectedRouteDirectory()
    {
        var managed = _config.MultiplayerEnabled || _pot != null;
        var path = AutoHoeingRoutePaths.ResolveSelection(_config.SelectedBuiltinRoute, managed);
        return managed && !AutoHoeingRoutePaths.IsLocalSelection(_config.SelectedBuiltinRoute)
            && _routePackageUpdater != null
            ? Path.Combine(_routePackageUpdater.CurrentDirectory, "builtin", Path.GetFileName(path))
            : path;
    }

    private List<RouteInfo> ReloadPinnedRoutes(List<RouteInfo> routes, List<RouteInfo> selected)
    {
        // 修复不能只重复散列旧 groupRoutes；完整重建所有元数据、代表路径与选中对象。
        var current = _routePackageUpdater?.CurrentDirectory ?? Path.Combine(AutoHoeingRoutePaths.ManagedRoot, "current");
        RouteVariantScanner.InvalidateUnderRoot(current);
        BetterGenshinImpact.Core.Script.Utils.JsonMerger.InvalidateUnderRoot(current);
        var refreshed = _config.OperationMode == "启用仅指定怪物模式"
            ? PrepareTargetWorldRoutes(ParseChineseTags(_config.TargetMonsters), strict: true)
            : _config.UseFixedDebugRoutes ? LoadRoutesBasedOnConfig() : PrepareNormalWorldRoutes(BuildGroupTags(), strict: true);
        var byName = refreshed.GroupBy(r => r.FileName).ToDictionary(g => g.Key, g => g.First());
        var result = selected.Select(old =>
        {
            if (!byName.TryGetValue(old.FileName, out var found))
                throw new HoeingStartupException("线路整包修复", "锁定包缺少本次权威线路：" + old.FileName);
            found.Group = old.Group;
            found.Selected = old.Selected;
            return found;
        }).ToList();
        routes.Clear();
        routes.AddRange(refreshed);
        return result;
    }

    /// <summary>
    /// 从固定目录加载调试线路，按文件名排序，全部标记为 Selected 且 Group=目标组
    /// </summary>
    private List<RouteInfo> LoadFixedDebugRoutes(string dirPath)
    {
        var routes = new List<RouteInfo>();
        if (!Directory.Exists(dirPath))
        {
            _logger.LogError("[固定调试线路] 目录不存在: {Dir}", dirPath);
            return routes;
        }

        // route-variant-sync-by-logical-id spec / §15.4 / R15.3：
        // 若目录下存在变体子文件夹（A变体/B变体/C变体/D变体），递归扫描并按基名去重，
        // 每个基名只产出一个代表（A→B→C→D 第一个存在的变体），避免同一逻辑线路的
        // 多个变体（_a/_b...）被全部跑一遍。非变体布局保持原"仅扫顶层 *.json"行为。
        var allJson = Directory.GetFiles(dirPath, "*.json", SearchOption.AllDirectories);
        var hasVariantLayout = allJson.Any(f => RouteVariantNaming.TryGetVariantFolder(f) != null);

        string[] files;
        if (!hasVariantLayout)
        {
            // 官方整包允许目录内递归布局；单机/自定义/本地目录保持原顶层扫描语义。
            var official = (_config.MultiplayerEnabled || _pot != null) && string.IsNullOrWhiteSpace(_config.FixedDebugRoutePath)
                && !AutoHoeingRoutePaths.IsLocalSelection(_config.SelectedBuiltinRoute);
            files = (official ? allJson : Directory.GetFiles(dirPath, "*.json"))
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        else
        {
            // 变体布局：加载阶段统一选「代表」(A→B→C→D 第一个存在)，使房主/成员加载与一致性校验
            // 比对的都是同一代表文件，MD5 校验照常通过。成员各自要跑的变体在校验之后由
            // ResolveAndLoadActualVariant 按 _config.VariantPreferences 解析替换（不在此处提前换，
            // 否则校验阶段会比到不同变体内容导致误判差异）。
            files = SelectVariantRepresentatives(dirPath, allJson);
        }

        for (int i = 0; i < files.Length; i++)
        {
            // 从线路JSON的 info.description 解析真实"预计用时X秒"（无描述或解析失败时回退60秒）
            var estimatedSeconds = ReadRouteEstimatedSeconds(files[i]);
            routes.Add(new RouteInfo
            {
                FileName = Path.GetFileName(files[i]),
                FullPath = files[i],
                Index = i + 1,
                Selected = true,
                Available = true,
                Group = _config.GroupIndex,
                EstimatedTime = estimatedSeconds,
                AdjustedTime = estimatedSeconds,
            });
        }

        return routes;
    }

    /// <summary>
    /// 从线路 JSON 的 info.description 中解析"预计用时X秒"，供固定调试线路 / 内置线路预估时长使用。
    /// 无 info.description 或解析失败时回退 fallback（默认60秒），保持与改造前一致的兜底行为。
    /// </summary>
    private static double ReadRouteEstimatedSeconds(string filePath, double fallback = 60)
    {
        try
        {
            if (!File.Exists(filePath)) return fallback;
            var json = File.ReadAllText(filePath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("info", out var infoEl)
                || infoEl.ValueKind != JsonValueKind.Object
                || !infoEl.TryGetProperty("description", out var descEl))
            {
                return fallback;
            }
            var desc = descEl.GetString();
            if (string.IsNullOrEmpty(desc)) return fallback;
            var (time, _) = RouteInfoLoader.ParseDescription(desc);
            return time > 0 ? time : fallback;
        }
        catch (Exception ex)
        {
            // 单个线路描述解析失败不回滚整批加载，日志记录后回退默认时长即可（可恢复异常）
            Logger.LogWarning("[固定调试线路] 解析线路 {File} 预计用时失败，回退 {Fallback}秒: {Msg}", filePath, fallback, ex.Message);
            return fallback;
        }
    }

    /// <summary>
    /// route-variant-sync-by-logical-id spec / §15.4：变体布局下选代表。
    /// - 变体子文件夹（A变体..D变体）内的文件：按基名分组，每基名取 A→B→C→D 第一个存在的代表。
    /// - 不在变体子文件夹里的普通文件：原样保留。
    /// 返回排序后的代表绝对路径数组（确定性，跨玩家一致）。
    /// </summary>
    private static string[] SelectVariantRepresentatives(string dirPath, string[] allJson, IReadOnlyDictionary<string, string>? variantPreferences = null)
    {
        // 基名 → (变体文件夹 → 绝对路径)
        var byBase = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var nonVariant = new List<string>();

        foreach (var path in allJson)
        {
            var folder = RouteVariantNaming.TryGetVariantFolder(path);
            if (folder == null)
            {
                nonVariant.Add(path);
                continue;
            }
            var baseName = RouteVariantNaming.StripBaseName(Path.GetFileName(path), folder);
            if (string.IsNullOrEmpty(baseName)) { nonVariant.Add(path); continue; }

            if (!byBase.TryGetValue(baseName, out var folderMap))
            {
                folderMap = new Dictionary<string, string>(StringComparer.Ordinal);
                byBase[baseName] = folderMap;
            }
            // 同一基名同一变体文件夹理论上只有一个文件；若重复以先扫到的为准
            if (!folderMap.ContainsKey(folder))
                folderMap[folder] = path;
        }

        var representatives = new List<string>();
        foreach (var (_, folderMap) in byBase)
        {
            // 偏好 key = 总文件夹名（从该基名任一变体文件路径派生，folderMap 各路径同属一个总文件夹）
            string? preferredFolder = null;
            if (variantPreferences != null)
            {
                var anyPath = folderMap.Values.FirstOrDefault();
                var topFolder = anyPath == null ? null : RouteVariantNaming.TryGetTopFolderName(anyPath);
                if (!string.IsNullOrEmpty(topFolder)
                    && variantPreferences.TryGetValue(topFolder, out var pref))
                {
                    preferredFolder = pref;
                }
            }
            var repFolder = RouteVariantNaming.PickPreferredFolder(folderMap.Keys, preferredFolder);
            if (repFolder != null && folderMap.TryGetValue(repFolder, out var repPath))
                representatives.Add(repPath);
        }
        representatives.AddRange(nonVariant);

        return representatives
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void ValidateTeam()
    {
        if (_config.SkipValidation)
        {
            _logger.LogWarning("已跳过校验阶段");
            return;
        }

        // 基本校验（窗口分辨率等）
        var gameInfo = TaskContext.Instance().SystemInfo;
        if (gameInfo.CaptureAreaRect.Width != 1920 || gameInfo.CaptureAreaRect.Height != 1080)
        {
            _logger.LogWarning("游戏窗口非 1920×1080，可能导致图像识别失败");
        }
    }

    private void LoadGroupSettings(string accountName, bool isMultiplayer = false)
    {
        if (_config.GroupIndex == 1)
        {
            // 路径组一：保存配置
            var settings = new AccountGroupSettings
            {
                TagsForGroup1 = _config.TagsForGroup1,
                TagsForGroup2 = _config.TagsForGroup2,
                TagsForGroup3 = _config.TagsForGroup3,
                TagsForGroup4 = _config.TagsForGroup4,
                TagsForGroup5 = _config.TagsForGroup5,
                TagsForGroup6 = _config.TagsForGroup6,
                TagsForGroup7 = _config.TagsForGroup7,
                TagsForGroup8 = _config.TagsForGroup8,
                TagsForGroup9 = _config.TagsForGroup9,
                TagsForGroup10 = _config.TagsForGroup10,
                DisableSelfOptimization = _config.DisableSelfOptimization,
                EfficiencyIndex = _config.EfficiencyIndex,
                CuriosityFactor = _config.CuriosityFactor.ToString(),
                IgnoreRate = _config.IgnoreRate,
                TargetEliteNum = _config.TargetEliteNum,
                TargetMonsterNum = _config.TargetMonsterNum,
                PriorityTags = _config.PriorityTags,
                ExcludeTags = _config.ExcludeTags
            };
            var filePath = Path.Combine(_dataDir, "settings", $"{accountName}.json");
            settings.SaveToFile(filePath);
        }
        else
        {
            // 非路径组一：加载配置
            var filePath = Path.Combine(_dataDir, "settings", $"{accountName}.json");
            var settings = AccountGroupSettings.LoadFromFile(filePath);
            if (settings != null)
            {
                _config.TagsForGroup1 = settings.TagsForGroup1;
                _config.TagsForGroup2 = settings.TagsForGroup2;
                _config.TagsForGroup3 = settings.TagsForGroup3;
                _config.TagsForGroup4 = settings.TagsForGroup4;
                _config.TagsForGroup5 = settings.TagsForGroup5;
                _config.TagsForGroup6 = settings.TagsForGroup6;
                _config.TagsForGroup7 = settings.TagsForGroup7;
                _config.TagsForGroup8 = settings.TagsForGroup8;
                _config.TagsForGroup9 = settings.TagsForGroup9;
                _config.TagsForGroup10 = settings.TagsForGroup10;
                _config.EfficiencyIndex = settings.EfficiencyIndex;
                _config.IgnoreRate = settings.IgnoreRate;
                _config.TargetEliteNum = settings.TargetEliteNum;
                _config.TargetMonsterNum = settings.TargetMonsterNum;
                _config.PriorityTags = settings.PriorityTags;
                _config.ExcludeTags = settings.ExcludeTags;
            }
            else
            {
                // hoeing-multiplayer-account-name-config R3：联机路径缺失 settings 文件静默走默认设置继续，
                // 不记录阻塞错误；单机路径保留现状 LogError（R3.4 / R4）。
                if (LoadGroupSettingsDecisions.ShouldLogMissingSettingsError(isMultiplayer))
                {
                    _logger.LogError("配置文件不存在，请先在路径组一运行一次");
                }
            }
        }
    }

    private List<List<string>> BuildGroupTags()
    {
        var groupSettings = new[]
        {
            _config.TagsForGroup1, _config.TagsForGroup2, _config.TagsForGroup3,
            _config.TagsForGroup4, _config.TagsForGroup5, _config.TagsForGroup6,
            _config.TagsForGroup7, _config.TagsForGroup8, _config.TagsForGroup9,
            _config.TagsForGroup10
        };

        var groupTags = groupSettings
            .Select(s => ParseChineseTags(s))
            .ToList();

        // 第0组 = 所有组标签的并集去重
        groupTags[0] = groupTags.SelectMany(t => t).Distinct().ToList();

        return groupTags;
    }

    private static List<string> ParseChineseTags(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return new();
        return input.Split('，')
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }

    /// <summary>
    /// hoeing-multiplayer-sync-execution-params §C2：成员回填房主同步的 6 类执行期参数。
    /// 单世界（~1140-1192）与多世界轮换（~2080-2115）两处回填共用，避免遗漏（DRY）。
    /// 通道 D：PartyTimeoutAction 回填 _config（仅回填，成员超时行为不变，见 §C3）。
    /// 通道 B：QuicklySkip/OnlyInTeleportRecover/CombatScriptEndDelayMs 写成员 _partyConfig（PathExecutor 读 PartyConfig.*）。
    /// 通道 B'：PickDropsAfterFightEnabled/SwimmingEnabled/PickDropsAfterFightSeconds 写 _partyConfig.AutoFightConfig。
    /// 通道 C：全局 PickDropsAfterFightSeconds（ScanPickTask 绕过 taskParams 读全局），存原值→覆盖，finally 恢复。
    /// </summary>
    private void ApplyHostExecParams(Multiplayer.Models.RoomConfig hostConfig)
    {
        // 通道 D：仅回填 _config，不改变成员超时行为
        _config.PartyTimeoutAction = hostConfig.PartyTimeoutAction;

        // 通道 B / B'：写成员本机 _partyConfig（及其下挂 AutoFightConfig）
        if (_partyConfig != null)
        {
            _partyConfig.QuicklySkip = hostConfig.QuicklySkip;
            _partyConfig.CombatScriptEndDelayMs = SyncExecParamsDecisions.ClampDelayMs(hostConfig.CombatScriptEndDelayMs);
            _partyConfig.OnlyInTeleportRecover = hostConfig.OnlyInTeleportRecover;
            if (hostConfig.RoomRecoverTiming is >= 0 and <= 2)
                _partyConfig.RecoverTiming = (RecoverTiming)hostConfig.RoomRecoverTiming.Value;
            if (_partyConfig.AutoFightConfig != null)
            {
                _partyConfig.AutoFightConfig.PickDropsAfterFightEnabled = hostConfig.PickDropsAfterFightEnabled;
                _partyConfig.AutoFightConfig.PickDropsAfterFightSeconds = SyncExecParamsDecisions.ClampSeconds(hostConfig.PickDropsAfterFightSeconds);
                _partyConfig.AutoFightConfig.SwimmingEnabled = hostConfig.SwimmingEnabled;
            }
        }

        // 新房间设置只作用在本次任务。战斗入口向 ScanPickTask 显式传递秒数。
        if (_roomRules != null) return;
        // 通道 C：ScanPickTask 读全局 AutoFightConfig.PickDropsAfterFightSeconds，绕过 taskParams。
        // 存原值（仅首次）→ 覆盖，finally（§C4）恢复。
        _savedGlobalPickDropsAfterFightSeconds ??=
            TaskContext.Instance().Config.AutoFightConfig.PickDropsAfterFightSeconds;
        TaskContext.Instance().Config.AutoFightConfig.PickDropsAfterFightSeconds =
            SyncExecParamsDecisions.ClampSeconds(hostConfig.PickDropsAfterFightSeconds);
    }

    /// <summary>
    /// 将配置组传入的覆盖值应用到当前配置
    /// </summary>
    private void ApplySettingsOverride()
    {
        if (_settingsOverride == null) return;

        T Get<T>(string key, T fallback)
        {
            if (_settingsOverride.TryGetValue(key, out var val) && val != null)
            {
                try
                {
                    // 处理 JsonElement 类型（System.Text.Json 反序列化 Dictionary<string, object?> 时的默认类型）
                    if (val is JsonElement jsonElement)
                    {
                        val = ConvertJsonElement(jsonElement);
                        if (val == null) return fallback;
                    }

                    // 处理 double -> int 转换时的 NaN/Infinity 和精度问题
                    if (typeof(T) == typeof(int) && val is double d)
                    {
                        // 处理 NaN/Infinity：直接返回 fallback，不做类型转换
                        if (double.IsNaN(d) || double.IsInfinity(d))
                            return fallback;
                        // 处理浮点数精度问题：如果值接近整数，进行取整
                        if (Math.Abs(d - Math.Round(d)) < 1e-9)
                            return (T)(object)Convert.ToInt32(Math.Round(d));
                        return (T)(object)Convert.ToInt32(d);
                    }
                    return (T)Convert.ChangeType(val, typeof(T));
                }
                catch { return fallback; }
            }
            return fallback;
        }

        // 将 JsonElement 转换为实际的值类型
        static object? ConvertJsonElement(JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => element.GetRawText()
            };
        }

        // groupIndex: 下拉框值是"路径组一"~"路径组十"，需要转换为数字1-10
        var groupIndexStr = Get("groupIndex", "");
        if (!string.IsNullOrEmpty(groupIndexStr))
        {
            var groupMap = new Dictionary<string, int>
            {
                ["路径组一"] = 1, ["路径组二"] = 2, ["路径组三"] = 3, ["路径组四"] = 4, ["路径组五"] = 5,
                ["路径组六"] = 6, ["路径组七"] = 7, ["路径组八"] = 8, ["路径组九"] = 9, ["路径组十"] = 10
            };
            if (groupMap.TryGetValue(groupIndexStr, out var idx))
                _config.GroupIndex = idx;
        }

        _config.OperationMode = Get("operationMode", _config.OperationMode);
        _config.PartyName = Get("partyName", _config.PartyName);
        _config.SortMode = Get("sortMode", _config.SortMode);
        _config.PickupMode = Get("pickupMode", _config.PickupMode);
        _config.UseRouteRelatedMaterialsOnly = Get("useRouteRelatedMaterialsOnly", _config.UseRouteRelatedMaterialsOnly);
        _config.DisableSecondaryValidation = Get("disableSecondaryValidation", _config.DisableSecondaryValidation);
        _config.DumperCharacters = Get("dumperCharacters", _config.DumperCharacters);
        _config.CookingNames = Get("cookingNames", _config.CookingNames);
        _config.NoRunPeriod = Get("noRunPeriod", _config.NoRunPeriod);
        _config.FindFInterval = Get("findFInterval", _config.FindFInterval);
        _config.PickupDelay = Get("pickupDelay", _config.PickupDelay);
        _config.RollingDelay = Get("rollingDelay", _config.RollingDelay);
        _config.ScrollCycle = Get("scrollCycle", _config.ScrollCycle);
        _config.LogMonsterCount = Get("logMonsterCount", _config.LogMonsterCount);
        _config.DisableAsync = Get("disableAsync", _config.DisableAsync);
        _config.EnableCoordinateCheck = Get("enableCoordinateCheck", _config.EnableCoordinateCheck);
        _config.SkipValidation = Get("skipValidation", _config.SkipValidation);
        _config.AccountName = Get("accountName", _config.AccountName);
        _config.TagsForGroup1 = Get("tagsForGroup1", _config.TagsForGroup1);
        _config.TagsForGroup2 = Get("tagsForGroup2", _config.TagsForGroup2);
        _config.TagsForGroup3 = Get("tagsForGroup3", _config.TagsForGroup3);
        _config.TagsForGroup4 = Get("tagsForGroup4", _config.TagsForGroup4);
        _config.TagsForGroup5 = Get("tagsForGroup5", _config.TagsForGroup5);
        _config.TagsForGroup6 = Get("tagsForGroup6", _config.TagsForGroup6);
        _config.TagsForGroup7 = Get("tagsForGroup7", _config.TagsForGroup7);
        _config.TagsForGroup8 = Get("tagsForGroup8", _config.TagsForGroup8);
        _config.TagsForGroup9 = Get("tagsForGroup9", _config.TagsForGroup9);
        _config.TagsForGroup10 = Get("tagsForGroup10", _config.TagsForGroup10);
        _config.DisableSelfOptimization = Get("disableSelfOptimization", _config.DisableSelfOptimization);
        _config.EfficiencyIndex = Get("efficiencyIndex", _config.EfficiencyIndex);
        _config.CuriosityFactor = Get("curiosityFactor", _config.CuriosityFactor);
        _config.IgnoreRate = Get("ignoreRate", _config.IgnoreRate);
        _config.TargetEliteNum = Get("targetEliteNum", _config.TargetEliteNum);
        _config.TargetMonsterNum = Get("targetMonsterNum", _config.TargetMonsterNum);
        _config.PriorityTags = Get("priorityTags", _config.PriorityTags);
        _config.ExcludeTags = Get("excludeTags", _config.ExcludeTags);
        _config.TargetMonsters = Get("targetMonsters", _config.TargetMonsters);

        // 联机配置
        _config.MultiplayerEnabled = Get("multiplayerEnabled", _config.MultiplayerEnabled);
        _config.MultiplayerPartyName = Get("multiplayerPartyName", _config.MultiplayerPartyName);
        _config.MultiplayerStartAvatarName = Get("multiplayerStartAvatarName", _config.MultiplayerStartAvatarName);
        _config.MultiplayerRole = _settingsOverride.ContainsKey("multiplayerRole")
            ? Get("multiplayerRole", _config.MultiplayerRole)
            : _config.MultiplayerRole;
        _config.MemberJoinMode = _settingsOverride.ContainsKey("memberJoinMode")
            ? Get("memberJoinMode", _config.MemberJoinMode)
            : _config.MemberJoinMode;
        _config.TargetHostName = Get("targetHostName", _config.TargetHostName);
        // 配置组里填写的联机地址照常生效；只有空值或旧版示例文字才按官方地址处理。
        _config.CoordinatorServerUrl = CoordinatorServerAddress.Effective(Get("coordinatorServerUrl", _config.CoordinatorServerUrl));
        _config.PlayerName = Get("playerName", _config.PlayerName);
        _config.PlayerUid = Get("playerUid", _config.PlayerUid);
        _config.ExpectedPlayerCount = Get("expectedPlayerCount", _config.ExpectedPlayerCount);
        _config.RoomWhitelist = Get("roomWhitelist", _config.RoomWhitelist);
        _config.PartyTimeoutSeconds = Get("partyTimeoutSeconds", _config.PartyTimeoutSeconds);
        _config.PartyTimeoutAction = Get("partyTimeoutAction", _config.PartyTimeoutAction);

        if (_config.MultiplayerEnabled)
        {
            // 联机模式：应用联机专属字段
            _config.SyncPointMinDistance = Get("syncPointMinDistance", _config.SyncPointMinDistance);
            _config.EnableKazuhaSync = Get("enableKazuhaSync", _config.EnableKazuhaSync);
            _config.MultiplayerUseFixedFightStrategy = Get("multiplayerUseFixedFightStrategy", _config.MultiplayerUseFixedFightStrategy);
            _config.KazuhaSyncWaitSeconds = ClampSyncWait(Get("kazuhaSyncWaitSeconds", _config.KazuhaSyncWaitSeconds));
            _config.KazuhaSyncTimeoutSeconds = ClampSyncTimeout(Get("kazuhaSyncTimeoutSeconds", _config.KazuhaSyncTimeoutSeconds));
            _config.KazuhaWaitSkillCdSeconds = ClampWaitCd(Get("kazuhaWaitSkillCdSeconds", _config.KazuhaWaitSkillCdSeconds));
            _config.KazuhaSecondApproachMaxSteps = ClampSecondApproachMaxSteps(Get("kazuhaSecondApproachMaxSteps", _config.KazuhaSecondApproachMaxSteps));
            // 万叶回点异常坐标重播种重识别修复：纯本地调试参数回读（阈值 double，次数 int；Get 泛型推断同 SyncPointMinDistance 的 double 用法）
            _config.KazuhaReturnAbnormalCoordThreshold = Get("kazuhaReturnAbnormalCoordThreshold", _config.KazuhaReturnAbnormalCoordThreshold);
            _config.KazuhaReturnReseedRetryCount = Get("kazuhaReturnReseedRetryCount", _config.KazuhaReturnReseedRetryCount);
            _config.KazuhaReturnPreDistanceZeroRetryTimeoutMs = Get("kazuhaReturnPreDistanceZeroRetryTimeoutMs", _config.KazuhaReturnPreDistanceZeroRetryTimeoutMs);
            _config.LagSegmentThreshold = Get("lagSegmentThreshold", _config.LagSegmentThreshold);
            // hoeing-multiplayer-solo-debug-mode：单人调试模式回读（纯本地，配置组场景必须经此 override 才能传到运行时 EffectiveConfig）
            _config.SoloDebugMode = Get("soloDebugMode", _config.SoloDebugMode);
            _config.AutoLaunchAssistant = Get("autoLaunchAssistant", _config.AutoLaunchAssistant);
            NormalizeKazuhaTimeoutOrder(_config);
            _config.FightTimeoutSeconds = Get("fightTimeoutSeconds", _config.FightTimeoutSeconds);
            _config.FightExtraWaitSeconds = Get("fightExtraWaitSeconds", _config.FightExtraWaitSeconds);
            _config.RejoinMaxWaitSeconds = Get("rejoinMaxWaitSeconds", _config.RejoinMaxWaitSeconds);
            _config.KazuhaReturnZeroCoordStableRetryCount = Get("kazuhaReturnZeroCoordStableRetryCount", _config.KazuhaReturnZeroCoordStableRetryCount);
            // === 集体卡死监测（multiplayer-mutual-wait-collective-skip §8.8 / OQ-1~OQ-5 默认值）===
            _config.EnableMutualWaitCollectiveSkip = Get("enableMutualWaitCollectiveSkip", _config.EnableMutualWaitCollectiveSkip);
            // 路线边界锚点（默认 false；第一版不进设置界面，仅配置 JSON / 房主下发）
            _config.EnableRouteAnchor = Get("enableRouteAnchor", _config.EnableRouteAnchor);
            _config.MutualWaitMinWaitersRatio = Get("mutualWaitMinWaitersRatio", _config.MutualWaitMinWaitersRatio);
            _config.MutualWaitStableSeconds = Get("mutualWaitStableSeconds", _config.MutualWaitStableSeconds);
            _config.MaxConsecutiveCollectiveSkips = Get("maxConsecutiveCollectiveSkips", _config.MaxConsecutiveCollectiveSkips);
            // === 快速同步点抢报（multiplayer-fast-sync-host-controlled spec FR4 / FR25 / FR26）===
            _config.FastSyncPointEnabled = Get("fastSyncPointEnabled", _config.FastSyncPointEnabled);
            _config.FastSyncPathingDistance = FastSyncDecisions.ClampPathingDistance(
                Get("fastSyncPathingDistance", _config.FastSyncPathingDistance));
            _config.FastSyncTeleportLoadingDelayMs = FastSyncDecisions.ClampTeleportDelay(
                Get("fastSyncTeleportLoadingDelayMs", _config.FastSyncTeleportLoadingDelayMs));
            // === 共享战斗配额结束同步（multiplayer-shared-fight-end-quorum-sync spec）===
            _config.SharedFightEndQuorumEnabled = Get("sharedFightEndQuorumEnabled", _config.SharedFightEndQuorumEnabled);
            _config.SharedFightEndQuorumRatio = Multiplayer.SharedFightEndQuorumDecisions.ClampRatio(
                Get("sharedFightEndQuorumRatio", _config.SharedFightEndQuorumRatio));
            // === 基于经验判断停止锄地（multiplayer-hoeing-exp-cap-stop）：配置组场景必须经此 override 才能传到运行时 EffectiveConfig ===
            _config.EnableExpCapStop = Get("enableExpCapStop", _config.EnableExpCapStop);
            _config.EnablePickupStop = Get("enablePickupStop", _config.EnablePickupStop);
            _config.ExpCapDetectAllExp = Get("expCapDetectAllExp", _config.ExpCapDetectAllExp);
            // === 守护模式（hoeing-multiplayer-guard-auto-restart）：配置组场景必须经此 override 才能传到运行时 EffectiveConfig ===
            _config.HoeingGuardMode = Get("hoeingGuardMode", _config.HoeingGuardMode);
            _config.GuardUnexecutedRouteThreshold = Multiplayer.HoeingGuardDecisions.ClampThreshold(
                Get("guardUnexecutedRouteThreshold", _config.GuardUnexecutedRouteThreshold));
            _config.AutoUpdateRoutes = Get("autoUpdateRoutes", _config.AutoUpdateRoutes);
            _config.RouteDownloadUrl = Get("routeDownloadUrl", _config.RouteDownloadUrl);

            // === 按周期吃食物（multiplayer-hoeing-auto-eat-food-by-period，纯本地）===
            _config.MedicineFoodSlot1 = Get("medicineFoodSlot1", _config.MedicineFoodSlot1);
            _config.MedicineFoodSlot2 = Get("medicineFoodSlot2", _config.MedicineFoodSlot2);
            _config.MedicineFoodSlot3 = Get("medicineFoodSlot3", _config.MedicineFoodSlot3);
            _config.MedicineFoodSlot4 = Get("medicineFoodSlot4", _config.MedicineFoodSlot4);
            _config.MedicineFoodPeriod1 = Get("medicineFoodPeriod1", _config.MedicineFoodPeriod1);
            _config.MedicineFoodPeriod2 = Get("medicineFoodPeriod2", _config.MedicineFoodPeriod2);
            _config.MedicineFoodPeriod3 = Get("medicineFoodPeriod3", _config.MedicineFoodPeriod3);
            _config.MedicineFoodPeriod4 = Get("medicineFoodPeriod4", _config.MedicineFoodPeriod4);
            _config.MedicineFoodRouteKeywords1 = Get("medicineFoodRouteKeywords1", _config.MedicineFoodRouteKeywords1);
            _config.MedicineFoodRouteKeywords2 = Get("medicineFoodRouteKeywords2", _config.MedicineFoodRouteKeywords2);
            _config.MedicineFoodRouteKeywords3 = Get("medicineFoodRouteKeywords3", _config.MedicineFoodRouteKeywords3);
            _config.MedicineFoodRouteKeywords4 = Get("medicineFoodRouteKeywords4", _config.MedicineFoodRouteKeywords4);
            // 线路重试模式（hoeing-multiplayer-route-retry-mode spec，纯本地）
            _config.RouteRetryModeKeywords = Get("routeRetryModeKeywords", _config.RouteRetryModeKeywords);
        }
        else
        {
            // 单机模式：重置真正的联机专属字段为安全默认值，避免全局配置残留影响
            _config.SyncPointMinDistance = 30.0;
            _config.EnableKazuhaSync = false;
            _config.MultiplayerUseFixedFightStrategy = true;  // 单机模式重置为默认，避免全局残留影响
            _config.KazuhaSyncWaitSeconds = 1;
            _config.KazuhaSyncTimeoutSeconds = 20;
            _config.KazuhaWaitSkillCdSeconds = 5;
            _config.KazuhaSecondApproachMaxSteps = 6;
            _config.FightTimeoutSeconds = 120;
            // === 集体卡死监测（单机模式重置为默认值，preservation §3.11）===
            _config.EnableMutualWaitCollectiveSkip = true;
            _config.MutualWaitMinWaitersRatio = 0.5;
            _config.MutualWaitStableSeconds = 30;
            _config.MaxConsecutiveCollectiveSkips = 3;
            // === 快速同步点抢报（单机重置为默认值，preservation UB1）===
            _config.FastSyncPointEnabled = false;
            _config.FastSyncPathingDistance = 10.0;
            _config.FastSyncTeleportLoadingDelayMs = 0;
            // === 共享战斗配额结束同步（单机重置为默认值）===
            _config.SharedFightEndQuorumEnabled = false;
            _config.SharedFightEndQuorumRatio = 0.5;
            // === 基于经验判断停止锄地（单机重置为默认值，multiplayer-hoeing-exp-cap-stop）===
            _config.EnableExpCapStop = false;
            _config.EnablePickupStop = false;
            _config.ExpCapDetectAllExp = false;

            // 单机模式：重置固定调试线路字段，避免联机全局配置残留影响
            // 如果 settings 显式包含这些键，后续 ContainsKey 逻辑会覆盖回来
            if (!_settingsOverride!.ContainsKey("useFixedDebugRoutes"))
                _config.UseFixedDebugRoutes = false;
            if (!_settingsOverride.ContainsKey("fixedDebugRoutePath"))
                _config.FixedDebugRoutePath = "";
            if (!_settingsOverride.ContainsKey("selectedBuiltinRoute"))
                _config.SelectedBuiltinRoute = "";
        }

        // 单机和联机均支持的字段
        _config.StartRouteIndex = Get("startRouteIndex", _config.StartRouteIndex);
        _config.RouteFilterKeywords = Get("routeFilterKeywords", _config.RouteFilterKeywords);
        _config.DebugMode = Get("debugMode", _config.DebugMode);
        if (_settingsOverride.ContainsKey("useFixedDebugRoutes"))
            _config.UseFixedDebugRoutes = Get("useFixedDebugRoutes", _config.UseFixedDebugRoutes);
        if (_settingsOverride.ContainsKey("fixedDebugRoutePath"))
            _config.FixedDebugRoutePath = Get("fixedDebugRoutePath", _config.FixedDebugRoutePath);
        if (_settingsOverride.ContainsKey("selectedBuiltinRoute"))
            _config.SelectedBuiltinRoute = Get("selectedBuiltinRoute", _config.SelectedBuiltinRoute);

        _standbyOnly = Get("standbyOnly", _config.MultiplayerRole != "member" && Get("hostProvidesWorldOnly", false));
        _config.MultiWorldEnabled = Get("multiWorldEnabled", _config.MultiWorldEnabled);
        _config.MultiWorldCount = Get("multiWorldCount", _config.MultiWorldCount);

        // route-variant-sync-by-logical-id spec / §15.7 / R15.5：
        // 配置组级变体偏好（key=线路基名, value=变体文件夹名）合并到 _config.VariantPreferences，
        // 配置组键覆盖全局键。_config 已是全局深拷贝，可安全 mutate（不污染全局单例）。
        ApplyVariantPreferencesOverride();
        ApplyPreSwitchWeaponRowsOverride();
        ApplyPerRouteSwitchRolesOverride();
    }

    /// <summary>
    /// 从配置组 settings['preSwitchWeaponRows'] 解析两行换武器配置（hoeing-multiplayer-preswitch-weapon）。
    /// 缺失（raw==null）→ 保持空列表（不执行换武器）；否则委托纯函数 ParseRows（内部异常兜底为默认两行）。
    /// 不写入 OcrSwitchWeaponConfig 全局（每行通过 settings 覆盖在 OcrSwitchWeaponTask 内部深拷贝上应用）。
    /// </summary>
    private void ApplyPreSwitchWeaponRowsOverride()
    {
        if (_settingsOverride == null) { _preSwitchWeaponRows = new(); return; }
        object? raw = _settingsOverride.TryGetValue("preSwitchWeaponRows", out var v) ? v : null;
        if (raw == null) { _preSwitchWeaponRows = new(); return; }
        _preSwitchWeaponRows = Multiplayer.PreSwitchWeaponDecisions.ParseRows(raw);
    }

    /// <summary>
    /// 从配置组 settings['perRouteSwitchRoles'] 解析按线路切角色映射（hoeing-multiplayer-per-route-switch-roles）。
    /// 缺失（raw==null）→ 保持空映射（不触发任何线路切角色）；否则委托纯函数 ParseRoutes（内部异常兜底为空映射，R3）。
    /// </summary>
    private void ApplyPerRouteSwitchRolesOverride()
    {
        if (_settingsOverride == null) { _perRouteSwitchRoles = new(); return; }
        object? raw = _settingsOverride.TryGetValue("perRouteSwitchRoles", out var v) ? v : null;
        if (raw == null) { _perRouteSwitchRoles = new(); return; }
        _perRouteSwitchRoles = Multiplayer.PerRouteSwitchRolesDecisions.ParseRoutes(raw);
    }
    /// _config.VariantPreferences。配置组键覆盖全局键；缺失或解析失败则保持全局值（可恢复）。
    /// </summary>
    private void ApplyVariantPreferencesOverride()
    {
        if (_settingsOverride == null) return;
        if (!_settingsOverride.TryGetValue("variantPreferences", out var raw) || raw == null) return;

        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (raw is JsonElement je && je.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in je.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var v = prop.Value.GetString();
                        if (!string.IsNullOrEmpty(prop.Name) && !string.IsNullOrEmpty(v))
                            parsed[prop.Name] = v!;
                    }
                }
            }
            else if (raw is IDictionary<string, object?> dict)
            {
                foreach (var (k, v) in dict)
                    if (!string.IsNullOrEmpty(k) && v is string s && !string.IsNullOrEmpty(s))
                        parsed[k] = s;
            }
            else if (raw is Dictionary<string, string> sd)
            {
                foreach (var (k, v) in sd)
                    if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                        parsed[k] = v;
            }
        }
        catch (Exception ex)
        {
            // 配置组变体偏好解析失败属可恢复异常：保持全局偏好不变，不阻塞任务启动。
            _logger.LogWarning(ex, "[变体] 配置组变体偏好解析失败，沿用全局偏好");
            return;
        }

        if (parsed.Count == 0) return;

        // 在全局深拷贝基础上叠加配置组键（覆盖同名 key）
        var merged = new Dictionary<string, string>(_config.VariantPreferences ?? new(), StringComparer.Ordinal);
        foreach (var (k, v) in parsed) merged[k] = v;
        _config.VariantPreferences = merged;
        _logger.LogInformation("[变体] 已应用配置组变体偏好 {Count} 条（覆盖全局）", parsed.Count);
    }

    /// <summary>
    /// 获取可配置参数定义（供UI编辑使用），顺序和说明与JS settings.json一致
    /// </summary>
    public static List<SoloTaskSettingItem> GetSettingDefinitions()
    {
        var config = TaskContext.Instance().Config.AutoHoeingConfig;
        // groupIndex: 数字转为下拉框选项
        var groupNames = new[] { "路径组一","路径组二","路径组三","路径组四","路径组五","路径组六","路径组七","路径组八","路径组九","路径组十" };
        var currentGroup = config.GroupIndex >= 1 && config.GroupIndex <= 10 ? groupNames[config.GroupIndex - 1] : "路径组一";

        return new List<SoloTaskSettingItem>
        {
            // ===== 第一部分：路径组执行配置 =====
            new() { Name = "operationMode", Label = "执行模式", Type = "select", DefaultValue = config.OperationMode,
                Options = new() { "运行锄地路线", "调试路线分配", "强制刷新所有运行记录", "启用仅指定怪物模式" } },
            new() { Name = "groupIndex", Label = "选择执行第几个路径组", Type = "select", DefaultValue = currentGroup,
                Options = new(groupNames) },
            new() { Name = "partyName", Label = "本路径组使用配队名称\n【注意】请只在这里填写要使用的配队，配置组中配队项留空", Type = "text", DefaultValue = config.PartyName },
            new() { Name = "sortMode", Label = "组内路线排序模式", Type = "select", DefaultValue = config.SortMode,
                Options = new() { "原文件顺序", "效率降序", "高收益优先" } },
            new() { Name = "pickupMode", Label = "拾取模式\n【注意】bgi原版拾取性能开销大，准确低，尽量不要使用", Type = "select", DefaultValue = config.PickupMode,
                Options = new() { "模板匹配拾取狗粮和怪物材料", "模板匹配仅拾取狗粮", "BGI原版拾取", "不拾取" } },
            new() { Name = "useRouteRelatedMaterialsOnly", Label = "只使用路线相关怪物材料进行识别，提高性能\n仅在选择模板匹配拾取狗粮和怪物材料时生效\n推荐先不勾选运行一段时间获取历史数据后勾选", Type = "bool", DefaultValue = config.UseRouteRelatedMaterialsOnly },
            new() { Name = "disableSecondaryValidation", Label = "禁用识别到物品后的二次校验，可能增加误捡概率", Type = "bool", DefaultValue = config.DisableSecondaryValidation },
            new() { Name = "dumperCharacters", Label = "泥头车模式，将在接近战斗点前提前释放部分角色E技能\n需要启用时填写角色在队伍中的编号，多个用中文逗号分隔\n【注意】精英路线启用泥头车将有可能导致狗粮损失", Type = "text", DefaultValue = config.DumperCharacters },
            new() { Name = "cookingNames", Label = "使用料理名称，将在路线之间尝试使用对应名称的料理\n多个料理名称之间使用中文逗号分隔，使用间隔为300秒", Type = "text", DefaultValue = config.CookingNames },
            new() { Name = "noRunPeriod", Label = "不运行时段\n示例：单个小时：8  连续区间：8-11 或 23:11-23:55\n多项用中文逗号分隔，留空=全天可运行", Type = "text", DefaultValue = config.NoRunPeriod },
            new() { Name = "findFInterval", Label = "识别间隔(ms)，两次检测F图标之间等待时间，建议10-200", Type = "number", DefaultValue = config.FindFInterval },
            new() { Name = "pickupDelay", Label = "拾取后延时(ms)，连续拾取相同物品时建议调大，建议32-200", Type = "number", DefaultValue = config.PickupDelay },
            new() { Name = "rollingDelay", Label = "滚动后延时(ms)，拾取错误时建议调大，建议16-100", Type = "number", DefaultValue = config.RollingDelay },
            new() { Name = "scrollCycle", Label = "单次滚动周期(ms)，上下滚动不全时建议调大，建议800-2000", Type = "number", DefaultValue = config.ScrollCycle },
            new() { Name = "logMonsterCount", Label = "运行路线时输出交互或拾取精英和小怪数量，便于在日志分析中比对", Type = "bool", DefaultValue = config.LogMonsterCount },
            new() { Name = "disableAsync", Label = "禁用异步操作，设备性能过低换队受影响时选择性勾选", Type = "bool", DefaultValue = config.DisableAsync },
            new() { Name = "enableCoordinateCheck", Label = "路线结尾时进行坐标检查\n用于在路线出现卡死等放弃时不记录CD信息", Type = "bool", DefaultValue = config.EnableCoordinateCheck },
            new() { Name = "skipValidation", Label = "跳过校验阶段\n确认跳过校验阶段，任何包括但不限于漏怪、卡死、不拾取等问题均由自己配置引起", Type = "bool", DefaultValue = config.SkipValidation },

            // ===== 第二部分：路线选择与分组配置 =====
            new() { Name = "accountName", Label = "账户名称\n用于多用户运行时区分不同账户的记录，单用户请勿修改", Type = "text", DefaultValue = config.AccountName },
            new() { Name = "tagsForGroup1", Label = "路径组一要【排除】的标签\n允许使用的标签：水免，次数盾，高危，传奇，蕈兽，小怪，沙暴，狭窄地形，环境伤害\n多个标签使用中文逗号分隔", Type = "text", DefaultValue = config.TagsForGroup1 },
            new() { Name = "tagsForGroup2", Label = "路径组二要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup2 },
            new() { Name = "tagsForGroup3", Label = "路径组三要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup3 },
            new() { Name = "tagsForGroup4", Label = "路径组四要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup4 },
            new() { Name = "disableSelfOptimization", Label = "禁用根据运行记录优化路线选择的功能\n完全使用路线原有信息", Type = "bool", DefaultValue = config.DisableSelfOptimization },
            new() { Name = "efficiencyIndex", Label = "摩拉/耗时权衡因数，填0及以上的数字\n越大越倾向于花费较多时间提高总收益\n含义为愿意为1摩拉多花多少秒", Type = "number", DefaultValue = config.EfficiencyIndex },
            new() { Name = "curiosityFactor", Label = "好奇系数，缺少记录的路线预期用时将被削减对应比例\n填0-1之间的数", Type = "number", DefaultValue = config.CuriosityFactor },
            new() { Name = "ignoreRate", Label = "小怪数量/精英数量大于该值的路线将被视为纯小怪路线\n忽略其中包含的精英", Type = "number", DefaultValue = config.IgnoreRate },
            new() { Name = "targetEliteNum", Label = "目标精英数量", Type = "number", DefaultValue = config.TargetEliteNum },
            new() { Name = "targetMonsterNum", Label = "目标小怪数量", Type = "number", DefaultValue = config.TargetMonsterNum },
            new() { Name = "priorityTags", Label = "优先关键词，含关键词的路线会被视为最高效率\n不同关键词使用中文逗号分隔\n仅优先选择，不影响路线排序", Type = "text", DefaultValue = config.PriorityTags },
            new() { Name = "excludeTags", Label = "排除关键词，含关键词的路线会被完全排除\n不同关键词使用中文逗号分隔", Type = "text", DefaultValue = config.ExcludeTags },
            new() { Name = "tagsForGroup5", Label = "路径组五要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup5 },
            new() { Name = "tagsForGroup6", Label = "路径组六要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup6 },
            new() { Name = "tagsForGroup7", Label = "路径组七要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup7 },
            new() { Name = "tagsForGroup8", Label = "路径组八要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup8 },
            new() { Name = "tagsForGroup9", Label = "路径组九要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup9 },
            new() { Name = "tagsForGroup10", Label = "路径组十要【选择】的标签", Type = "text", DefaultValue = config.TagsForGroup10 },

            // ===== 第三部分：仅指定怪物模式 =====
            new() { Name = "targetMonsters", Label = "目标怪物\n建议按照怪物图鉴中的名字填写，有多个目标时使用中文逗号分隔", Type = "text", DefaultValue = config.TargetMonsters },

            // ===== 第四部分：联机队伍和角色准备 =====
            new() { Name = "multiplayerPartyName", Label = "联机队伍名称\n留空则使用当前队伍", Type = "text", DefaultValue = config.MultiplayerPartyName },
            new() { Name = "multiplayerStartAvatarName", Label = "联机起始角色名称\n留空则使用当前角色，如：钟离、纳西妲", Type = "text", DefaultValue = config.MultiplayerStartAvatarName },

            // ===== 第五部分：联机角色配置 =====
            new() { Name = "multiplayerRole", Label = "联机角色", Type = "select", DefaultValue = config.MultiplayerRole,
                Options = new() { "host", "member" } },
            new() { Name = "memberJoinMode", Label = "成员加入方式", Type = "select", DefaultValue = config.MemberJoinMode,
                Options = new() { "byHostName", "random" } },
            new() { Name = "targetHostName", Label = "目标房主玩家名称\n仅在成员模式且加入方式为byHostName时生效", Type = "text", DefaultValue = config.TargetHostName },

            // ===== 第六部分：联机服务器和同步配置 =====
            new() { Name = "coordinatorServerUrl", Label = "协调服务器地址", Type = "text", DefaultValue = config.CoordinatorServerUrl },
            new() { Name = "playerName", Label = "玩家名(必填)\n联机时显示给其他玩家", Type = "text", DefaultValue = config.PlayerName },
            new() { Name = "playerUid", Label = "玩家UID(必填)\n用于进入世界和多世界切换", Type = "text", DefaultValue = config.PlayerUid },
            new() { Name = "expectedPlayerCount", Label = "房间期望人数（2-4）\n用于判断人齐条件", Type = "number", DefaultValue = config.ExpectedPlayerCount },
            new() { Name = "roomWhitelist", Label = "房间白名单\n逗号分隔的玩家名称", Type = "text", DefaultValue = config.RoomWhitelist },
            new() { Name = "partyTimeoutSeconds", Label = "组队等待超时（秒）\n超时后根据超时动作处理", Type = "number", DefaultValue = config.PartyTimeoutSeconds },
            new() { Name = "partyTimeoutAction", Label = "组队超时动作", Type = "select", DefaultValue = config.PartyTimeoutAction.ToString(),
                Options = new() { "0", "1" } },
            new() { Name = "enableKazuhaSync", Label = "启用万叶聚物同步\n勾选后战后回点时由声明顺序首位含万叶的玩家自动放 E 聚物", Type = "bool", DefaultValue = config.EnableKazuhaSync },
            new() { Name = "multiplayerUseFixedFightStrategy", Label = "固定使用联机战斗策略\n联机战斗策略为针对联机优化过的，大部分角色的普通战斗策略和联机可能不一样，建议使用联机战斗策略", Type = "bool", DefaultValue = config.MultiplayerUseFixedFightStrategy },
            new() { Name = "kazuhaSyncWaitSeconds", Label = "万叶聚物完成后非万叶玩家停留（秒）\n0-30，默认1，仅在指定万叶玩家+启用走回战斗点时生效", Type = "number", DefaultValue = config.KazuhaSyncWaitSeconds },
            new() { Name = "kazuhaSyncTimeoutSeconds", Label = "万叶聚物同步总超时（秒）\n5-120，默认20，所有玩家在战斗点等待万叶完成的最长时间", Type = "number", DefaultValue = config.KazuhaSyncTimeoutSeconds },
            new() { Name = "kazuhaWaitSkillCdSeconds", Label = "万叶 E 技 CD 等待上限（秒）\n3-10，默认5，超时后直接尝试释放 E 技", Type = "number", DefaultValue = config.KazuhaWaitSkillCdSeconds },
            new() { Name = "kazuhaSecondApproachMaxSteps", Label = "拾取前精接近步数（联机万叶聚物）\n1-30，默认6（约0.5s上限），战后回点完成第一段后再做二段精接近的最大步数", Type = "number", DefaultValue = config.KazuhaSecondApproachMaxSteps },
            new() { Name = "kazuhaReturnAbnormalCoordThreshold", Label = "回点异常坐标阈值\n默认50，战后回点/持续回点读到的坐标距战斗点超过此值视为识别漂移，触发重播种+重识别", Type = "number", DefaultValue = config.KazuhaReturnAbnormalCoordThreshold },
            new() { Name = "kazuhaReturnReseedRetryCount", Label = "回点重识别重试次数\n默认3，命中异常阈值后重播种战斗点锚点并重识别的最大重试次数", Type = "number", DefaultValue = config.KazuhaReturnReseedRetryCount },
            new() { Name = "kazuhaReturnPreDistanceZeroRetryTimeoutMs", Label = "回点距离预判(0,0)重试窗口(ms)\n默认2000，战后回点距离预判帧识别失败(0,0)时 GetPositionStable 全局匹配重试的总时长上限", Type = "number", DefaultValue = config.KazuhaReturnPreDistanceZeroRetryTimeoutMs },
            new() { Name = "syncPointMinDistance", Label = "集合点与战斗点的最小距离阈值\n小于此距离的点不作为集合点", Type = "number", DefaultValue = config.SyncPointMinDistance },

            // ===== 联机战斗配置 =====
            new() { Name = "fightTimeoutSeconds", Label = "联机战斗超时时间（秒）\n由房主设定并同步给所有成员，覆盖各自的自动战斗超时", Type = "number", DefaultValue = config.FightTimeoutSeconds },

            // ===== 集体卡死监测（multiplayer-mutual-wait-collective-skip spec）=====
            new() { Name = "enableMutualWaitCollectiveSkip", Label = "启用集体卡死监测\n服务端检测到多人在不同同步点互锁后，主动协调全员跳段，无需等到客户端 60s 超时", Type = "bool", DefaultValue = config.EnableMutualWaitCollectiveSkip },
            new() { Name = "mutualWaitMinWaitersRatio", Label = "触发阈值比例（0.5=半数）\ntotalWaiters ≥ ⌈online * Ratio⌉ 才进入稳定计时；0.5 表示 4 人房 2 人到达就开始计时", Type = "number", DefaultValue = config.MutualWaitMinWaitersRatio },
            new() { Name = "mutualWaitStableSeconds", Label = "稳定时长（秒）\nArrivalSets 快照保持稳定 N 秒后触发协同跳段，默认 30 秒", Type = "number", DefaultValue = config.MutualWaitStableSeconds },
            new() { Name = "maxConsecutiveCollectiveSkips", Label = "连续触发上限\n连续触发 N 次集体跳段后协调停止，默认 3", Type = "number", DefaultValue = config.MaxConsecutiveCollectiveSkips },

            // ===== 快速同步点抢报（multiplayer-fast-sync-host-controlled spec, host-controlled）=====
            new() { Name = "fastSyncPointEnabled", Label = "启用快速同步点抢报\n开启后路径同步点距离 ≤ 阈值 / 传送 loading 命中即抢先上报，减少队伍互等时间。包括战斗点（O1=A）", Type = "bool", DefaultValue = config.FastSyncPointEnabled },
            new() { Name = "fastSyncPathingDistance", Label = "路径抢报距离阈值（米，原神坐标系）\n距 waypoint ≤ 阈值时抢报，范围 5-30，默认 10。低值更保守、高值更激进", Type = "number", DefaultValue = config.FastSyncPathingDistance },
            new() { Name = "fastSyncTeleportLoadingDelayMs", Label = "传送 loading 抢报延迟（毫秒）\nloading 命中后延迟多少毫秒抢报，范围 0-3000，默认 0。高网络延迟环境可上调", Type = "number", DefaultValue = config.FastSyncTeleportLoadingDelayMs },

            // ===== 共享战斗配额结束同步（multiplayer-shared-fight-end-quorum-sync spec, host-controlled）=====
            new() { Name = "sharedFightEndQuorumEnabled", Label = "启用共享战斗配额结束同步（房主设置，同步成员）\n开启后联机共享战斗中本地判定结束改为投票，参与者中 done 数 ≥ ⌈人数×比例⌉ 时全队一起结束，避免无仇恨玩家提前离队", Type = "bool", DefaultValue = config.SharedFightEndQuorumEnabled },
            new() { Name = "sharedFightEndQuorumRatio", Label = "配额比例（0-1，默认 0.5 过半）\n达成条件 doneCount ≥ ⌈participants × ratio⌉", Type = "number", DefaultValue = config.SharedFightEndQuorumRatio },

            // ===== 联机落后追赶（房主设置，同步成员）=====
            new() { Name = "lagSegmentThreshold", Label = "落后触发阈值（落后多少段触发，范围 1-3，默认 1）", Type = "number", DefaultValue = config.LagSegmentThreshold },

            // ===== 第七部分：多世界连续锄地配置 =====
            new() { Name = "multiWorldEnabled", Label = "启用多世界连续锄地\n房主设定，完成一个世界后轮换到下一个玩家的世界", Type = "bool", DefaultValue = config.MultiWorldEnabled },
            new() { Name = "multiWorldCount", Label = "多世界锄地轮数（1-4）\n按房间白名单顺序轮换；名单留空或无人匹配时房主先跑，其余按 UID 升序", Type = "number", DefaultValue = config.MultiWorldCount },

            // ===== 线路关键词过滤（hoeing-route-keyword-filter spec，单机和联机均支持）=====
            new() { Name = "routeFilterKeywords", Label = "线路关键词过滤\n逗号分隔（支持全角，/半角,），文件名含任一关键词的线路跳过；留空=不过滤", Type = "text", DefaultValue = config.RouteFilterKeywords },
        };
    }

    /// <summary>
    /// 联机前检查：若当前已在多人联机世界，则先退出回到自己世界。
    /// 流程：返回主界面 → 截图判断 IsInMultiGame（带 1 次重试）→ 若是则调 LeaveWorldAsync 退出。
    /// 任何异常都不阻断后续流程，仅记日志，由后续步骤继续兜底。
    /// </summary>
    private async Task EnsureInOwnWorldBeforeMultiplayerAsync()
    {
        try
        {
            // 1. 回到主界面（DetectedMultiGameStatus 依赖右侧 HUD / 左上角图标可见）
            try
            {
                await new ReturnMainUiTask().Start(_ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[联机] 检测多人世界前回到主界面失败，继续尝试检测");
            }
            await Task.Delay(500, _ct);

            // 2. 检测多人状态（最多 2 次，避免单次模板匹配漏识造成误判）
            bool isInMultiGame = false;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    using var ra = CaptureToRectArea();
                    var status = PartyAvatarSideIndexHelper.DetectedMultiGameStatus(ra);
                    if (status.IsInMultiGame)
                    {
                        _logger.LogInformation("[联机] 检测到当前处于多人联机世界（第{N}次检测，房主={IsHost}，人数={Count}），先退出多人世界",
                            attempt, status.IsHost, status.PlayerCount);
                        isInMultiGame = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[联机] 多人世界检测异常（第{N}次），重试", attempt);
                }
                if (attempt < 2)
                    await Task.Delay(500, _ct);
            }

            if (!isInMultiGame)
            {
                _logger.LogDebug("[联机] 未检测到多人联机世界，跳过退出步骤");
                return;
            }

            // 3. 退出多人世界（带 60s 兜底超时，避免极端情况下卡死整个任务）
            using var leaveCts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            leaveCts.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                var autoParty = new AutoPartyTask { RequireVerifiedApplicant = _pot != null };
                var left = await autoParty.LeaveWorldAsync(leaveCts.Token);
                if (left)
                    _logger.LogInformation("[联机] 已退出多人世界，回到自己的世界");
                else
                    _logger.LogWarning("[联机] 退出多人世界未确认成功，后续步骤将继续尝试");
            }
            catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
            {
                _logger.LogWarning("[联机] 退出多人世界超时（60s），后续步骤将继续尝试");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 联机前多人世界检查异常，忽略并继续");
        }
    }

    /// <summary>
    /// 设置世界权限为确认后才能加入
    /// 参考 AutoPermission JS 脚本的点击坐标（基于1920x1080）
    /// </summary>
    private async Task SetWorldPermissionToConfirmJoin()
    {
        if (_worldPermissionSet)
        {
            _logger.LogInformation("[联机] 世界权限已设置过，跳过");
            return;
        }
        try
        {
            // 返回主界面再操作
            var returnMainUiTask = new ReturnMainUiTask();
            await returnMainUiTask.Start(_ct);

            _logger.LogInformation("[联机] 开始设置世界权限为确认后才能加入");
            // 按F2打开联机界面
            InputHub.Foreground.SimulateAction(GIActions.OpenCoOpScreen);
            await Task.Delay(1500, _ct);

            // 点击"世界权限"选项（坐标来自 AutoPermission JS 脚本）
            GameCaptureRegion.GameRegion1080PPosClick(330, 1010);
            await Task.Delay(800, _ct);

            // 点击"确认后可加入"选项
            GameCaptureRegion.GameRegion1080PPosClick(330, 960);
            await Task.Delay(500, _ct);

            // 按ESC关闭联机界面
            InputHub.Foreground.SimulateAction(GIActions.OpenCoOpScreen);
            await Task.Delay(800, _ct);

            _logger.LogInformation("[联机] 世界权限已设置为确认后才能加入");
            _worldPermissionSet = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 设置世界权限时发生异常，将继续执行");
        }
    }

    /// <summary>
    /// 获取当前世界轮次（skip-route-wait-point-report 修复）
    /// </summary>
    private int GetCurrentWorldRound()
    {
        try
        {
            // 从WaitPointStateManager获取当前轮次
            if (_multiplayerCoordinator != null)
            {
                // 通过状态统计获取当前轮次
                var stats = _multiplayerCoordinator.StateManager.GetStatistics();
                int currentRound = stats.CurrentWorldRound;
                _logger.LogDebug("[联机] 获取当前世界轮次: {Round}", currentRound);
                return currentRound;
            }

            // 默认返回1（第一轮）
            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[联机] 获取当前世界轮次时发生异常");
            return 1; // 异常时返回默认值
        }
    }

    private string? GetPositionRendezvousSyncId(RouteInfo nextRoute)
    {
        try
        {
            var task = PathingTask.BuildFromFilePath(nextRoute.FullPath);
            // 只接普通自动同步，手动变体的逻辑 ID 不是文件名，沿用其既有恢复路径。
            return task != null && !PathingTaskHelper.IsManualMode(task) && task.Positions.FirstOrDefault()?.Type == "teleport"
                && string.Equals(task.FileName, nextRoute.FileName, StringComparison.Ordinal)
                ? $"{nextRoute.FileName}_tp_0_0" : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "[定位恢复] 无法确认下一条首个传送点：{Route}", nextRoute.FileName);
            return null;
        }
    }

    /// <summary>
    /// 获取下一个同步点用于等待点上报（skip-route-wait-point-report 修复）
    /// 优先选择"传送必同步"的同步点
    /// 使用实际执行的路线列表（groupRoutes）而非配置的路线列表
    /// </summary>
    private async Task<string> GetNextSyncPointForWaitPointAsync(int currentRouteIndex, List<RouteInfo> actualRoutes)
    {
        try
        {
            // 获取下一个路线的索引
            int nextRouteIndex = currentRouteIndex + 1;

            // 使用实际执行的路线列表
            var routes = actualRoutes;
            if (nextRouteIndex >= routes.Count)
            {
                _logger.LogWarning("[联机] 下一个路线索引 {NextIndex} 超出范围（总路线数: {Total}）", 
                    nextRouteIndex, routes.Count);
                return string.Empty;
            }

            var nextRoute = routes[nextRouteIndex];
            _logger.LogDebug("[联机] 获取下一个同步点：路线索引={Index}, 文件名={FileName}", 
                nextRouteIndex, nextRoute.FileName);

            // 传送必同步：始终选择第一个传送点作为同步点
            // 同步点ID格式：{FileName}_tp_{listIdx}_{wpIdx}
            _logger.LogInformation("[联机] 传送必同步（默认启用），选择传送点作为等待点");
            return $"{nextRoute.FileName}_tp_0_0"; // 第一个路线的第一个传送点
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[联机] 获取下一个同步点时发生异常");
            return string.Empty;
        }
    }
}
