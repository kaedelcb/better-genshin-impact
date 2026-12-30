using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.GameTask.AutoFight.Assets;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Handler;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoSkip;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Model.Area;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.AutoPathing.Suspend;
using BetterGenshinImpact.GameTask.Common;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;
using static BetterGenshinImpact.GameTask.SystemControl;
using ActionEnum = BetterGenshinImpact.GameTask.AutoPathing.Model.Enum.ActionEnum;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.GameTask.Common.Job;

namespace BetterGenshinImpact.GameTask.AutoPathing;

public partial class PathExecutor
{
    private readonly CameraRotateTask _rotateTask;
    private readonly TrapEscaper _trapEscaper;
    private readonly BlessingOfTheWelkinMoonTask _blessingOfTheWelkinMoonTask = new();
    private AutoSkipTrigger? _autoSkipTrigger;
    /// <summary>连续视角转动超时次数，达到 20 次后放弃本段，避免卡死在"不在主界面"的循环中</summary>
    private int _consecutiveRotationTimeoutCount;
    public int SuccessFight = 0;
    //路径追踪完全走完所有路径结束的标识
    public bool SuccessEnd = false;

    // 只有当前路线的单机茶包路点可以局部恢复。其它调用方仍按原来的 RetryException 处理。
    private sealed class TravelPointFailure(string message) : RetryException(message) { }
    internal bool SoloTravelPoint => ProtectTeapotFooting && MultiplayerCoordinator == null && CooperativeContext == null &&
        ReturnPositionScope == null && Collection == null && CurWaypoint.Item2 is { } point &&
        point.Type != WaypointType.Teleport.Code && string.IsNullOrEmpty(point.SyncPointId);

    internal async Task<(bool missed, int? resume)> FinishFailedTravelPointAsync(
        PickupWaypointApproachWindow pickupWindow, IReadOnlyList<WaypointForTrack> waypoints)
    {
        ct.ThrowIfCancellationRequested();
        StopUntrustedMovement();
        await DrainContinuousForwardCleanupAsync();
        if (_relayActionPoint is { MovementEnded: false } owner) await owner.StopRelayActionAsync(ct);
        ct.ThrowIfCancellationRequested();
        InvalidateTeapotTravel();
        _relayActionPoint = null;
        _consecutiveRotationTimeoutCount = 0;
        // 下一个移动点必须重新识别，不能把未到达点的坐标当作实际位置。
        if (prePosition != default && _prePositionMapKey == $"{CurWaypoint.Item2.MapName}|{CurWaypoint.Item2.MapMatchMethod}")
            Navigation.SetPrevPosition(prePosition.X, prePosition.Y);
        else
            Navigation.Reset();

        // 只有本点自己的拾取达标能替代动作，离点观察属于上一个节点。
        var point = CurWaypoint.Item2;
        bool reached = pickupWindow.GetForPoint(CurWaypoint.Item1, out _)?.ReachedToken.IsCancellationRequested == true;
        bool missed = !reached && (point.PickupTargetCount != null || point.Type == WaypointType.Target.Code ||
            !string.IsNullOrEmpty(point.Action) && point.Action != ActionEnum.StopFlying.Code);
        int? resume = reached ? pickupWindow.CompletePoint(waypoints, CurWaypoint.Item1)
            : pickupWindow.FinishDeparture(CurWaypoint.Item1);
        return (missed, resume);
    }

    // 团购把每个传送段交给独立执行器。进入采集后不能从头重走，其他入口不设置此回调。
    internal SinglePassCollection? Collection { get; init; }

    internal sealed class SinglePassCollection(Action begin)
    {
        public bool Started { get; private set; }
        public string? FirstFailure { get; private set; }

        // 已经调查的点不能整段重跑。保留首个缺项，并让余下独立点继续。
        internal void MarkIncomplete(int index, string reason) => FirstFailure ??= $"第 {index + 1} 点：{reason}";

        public void Start(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Started) return;
            Started = true; // 回调抛错时也无法断定没有发送过拾取输入。
            begin();
        }
    }

    /// <summary>联机模式：请求跳到下一个路线段（成员侧异常恢复，需求 1）</summary>
    public volatile bool SkipToNextSegment;

    /// <summary>联机模式：请求跳过当前路线（传递给 ProcessRoutesByGroup，需求 1）</summary>
    public volatile bool SkipRouteRequested;
    internal int? InterruptedFightTargetRoute { get; private set; }

    /// <summary>联机模式：请求跳过当前战斗（hoeing-route-retry-round-end-refactor spec §Fix Implementation 2b）。
    /// 仅在 retry-route 且本段第一次复苏时由 RouteExecutionEngine 写入，供 AutoFightTask 判断。 </summary>
    public volatile bool WantsSkipCurrentFight;

    /// <summary>
    /// 轮末统一重跑的同步点 ID 隔离后缀（multiplayer-hoeing-rerun-sync-isolation，如 "_rerun_r3"）。
    /// 非 空 时，本路线执行期间所有同步点 ID（集合点/传送点/显式点，含快报反查）都会追加该后缀：
    /// 服务端对"已广播过 AllArrived 的 syncId"会幂等补发放行（BroadcastedSyncIds 仅在多世界轮换时清理，
    /// 同一轮内首次跑线广播过的 ID 会一直残留），同名路线轮末重跑若复用原 ID，等待会在几十毫秒内被
    /// "全员已到"误放行（2026-09-02 实测 tp 46ms / fight 39ms），导致重跑各自为政。
    /// 首次执行该值为 null/空 → 不追加，syncId 逐字节不变（首次路径零回归）。
    /// </summary>
    public string? RerunSyncIdSuffix;

    /// <summary>
    /// 联机 retry-route 复苏广播的"待跳过战斗点"编号（segIdx*10000+wpIdx），-1 = 无。
    /// 收到同伴复苏广播（未命中当前战斗点）时记录；走到匹配战斗点时消费后复位（仍 -1）。
    /// 仅联机 retry-route 场景非 -1；单机 / 非 retry-route 恒 -1，逐字节零感知。
    /// </summary>
    public volatile int SkipRevivalFightPointId = -1;

    /// <summary>联机模式：跳过原因（先写 reason 再写标志位保证顺序）</summary>
    public string? SkipRouteReason;
    private PathingPartyConfig? _partyConfig;
    private CancellationToken ct;
    private PathExecutorSuspend pathExecutorSuspend;
    private string _hurryOnAvatar = "";
    private bool _MwkFly = true;
    // 玛薇卡挑飞触发距离阈值，从 PartyConfig.MwkFlyJumpDistance 读取（默认 75，0=不挑飞）
    private int _mwkFlyJumpDistance = 75;

    // 玛薇卡摩托状态模板匹配识别对象（战后回点下车检测用）。
    // 参考 AutoFontaineLeyLine/main.js：imageRecognition(mwk,2,0,0,1682,972,35,42,0.7,false)
    // —— 模板 mwk.png（绿底掩膜），ROI (1682,972,35,42)，阈值 0.7。模板文件位于
    // GameTask\AutoFight\Assets\1920x1080\mwk.png（随构建输出）。
    // 首次使用时惰性构建并缓存，避免每次回点重复读盘 / InitTemplate。
    private static RecognitionObject? _mwkMotorcycleRo;     // 另一种摩托图标（小ROI+掩码），命中直接true
    private static RecognitionObject? _mwkMotorcycleRo2;    // 主图标形状匹配（大ROI+掩码）
    private static RecognitionObject? _mwkMotorcycleRoGold; // 摩托金黄模板（无掩码）：验证颜色
    private readonly ReturnMainUiTask _returnMainUiTask = new();

    // 玛薇卡飞行等待期间的脱离飞行检测参数（ms）
    // 起飞瞬间未进入稳定飞行，宽限期内不检测，避免刚起飞就被误判打断
    private const int TakeoffGracePeriod = 400;
    // 宽限期后每隔该间隔截图判定一次运动状态
    private const int DetectInterval = 200;
    
    public PathingPartyConfig PartyConfig
    {
        get => _partyConfig ??= PathingPartyConfig.BuildDefault();
        set => _partyConfig = value;
    }
    
    public PathExecutor(CancellationToken ct)
    {
        _trapEscaper = new(ct);
        _rotateTask = new(ct);
        this.ct = ct;
        pathExecutorSuspend = new PathExecutorSuspend(this);
    }

    /// <summary>
    /// 用目标模板匹配判断玛薇卡是否处于摩托状态（战后回点下车检测用）。
    /// 参考 AutoFontaineLeyLine/main.js: imageRecognition(mwk,...,1682,972,35,42,...)，ROI (1682,972,35,42)。
    /// mwk.png 为绿底 + 白箭头（下车提示图标），故启用掩膜 UseMask=true，
    /// MaskColor 用默认绿 (0,255,0) 把绿底抠掉，只匹配白箭头本体（模板位于
    /// GameTask\AutoFight\Assets\1920x1080\mwk.png，随构建输出）。
    /// 匹配模式用 SqDiffNormed（OpenCV 支持掩膜；默认 CCoeffNormed 配掩膜会算出 NaN）。
    /// 实测 7 帧：SqDiffNormed 原始分 在摩托≤0.0144 / 徒步≥0.123，中间空档 0.11；
    /// C# 侧 isLowerBetter → scoreThreshold = 1 - Threshold，设 Threshold=0.93 即原始分≤0.07 判命中。
    /// 首次调用惰性构建并缓存 RecognitionObject，避免每次回点重复读盘 / InitTemplate。
    /// 传入已截取的当前画面 region，直接在其上 Find（不重复截图）。
    /// </summary>
    internal static bool IsMavuikaOnMotorcycleByTemplate(ImageRegion region)
    {
        if (_mwkMotorcycleRo == null || _mwkMotorcycleRo2 == null || _mwkMotorcycleRoGold == null)
        {
            var matMwk = GameTaskManager.LoadAssetImage("AutoFight", "mwk.png");     // 另一种摩托图标
            var matBai = GameTaskManager.LoadAssetImage("AutoFight", "mwkbai.png");   // 非摩托模板（白/绿背景）
            var matJin = GameTaskManager.LoadAssetImage("AutoFight", "mwkjin.png");   // 摩托金黄模板

            // 另一种摩托图标（小ROI+掩码）：命中直接判定为摩托
            _mwkMotorcycleRo = new RecognitionObject
            {
                Name = "MwkMotorcycle",
                RecognitionType = RecognitionTypes.TemplateMatch,
                TemplateImageMat = matMwk,
                RegionOfInterest = new Rect(1682, 972, 35, 42),
                TemplateMatchMode = TemplateMatchModes.SqDiffNormed,
                UseMask = true,
                Threshold = 0.99,
            }.InitTemplate();

            // 主图标形状匹配（大ROI+掩码）：命中后再用金黄模板验证颜色
            _mwkMotorcycleRo2 = new RecognitionObject
            {
                Name = "MwkMotorcycle2",
                RecognitionType = RecognitionTypes.TemplateMatch,
                TemplateImageMat = matBai,
                RegionOfInterest = new Rect(1662, 953, 76, 74),
                TemplateMatchMode = TemplateMatchModes.SqDiffNormed,
                UseMask = true,
                Use3Channels = true,
                Threshold = 0.99,
            }.InitTemplate();

            // 摩托金黄模板（无掩码）：用 mwkjin.png 的完整颜色验证
            _mwkMotorcycleRoGold = new RecognitionObject
            {
                Name = "MwkMotorcycleGold",
                RecognitionType = RecognitionTypes.TemplateMatch,
                TemplateImageMat = matJin,
                RegionOfInterest = new Rect(1662, 953, 76, 74),
                TemplateMatchMode = TemplateMatchModes.SqDiffNormed,
                UseMask = true,
                Use3Channels = true,
                Threshold = 0.998,
            }.InitTemplate();
        }

        // 1. 另一种摩托图标（小ROI）命中 → 直接判定为摩托
        using var result = region.Find(_mwkMotorcycleRo);
        if (result.IsExist())
            return true;

        // 2. 主图标形状匹配（大ROI）→ 再用金黄模板验证颜色
        using var result2 = region.Find(_mwkMotorcycleRo2);
        if (result2.IsExist())
        {
            using var resultGold = region.Find(_mwkMotorcycleRoGold);
            // Logger.LogWarning("[MwkMotorcycle] 形状匹配命中，金黄模板匹配 score={Score:F4} exist={Exist}",
            //     resultGold.MatchScore ?? -1, resultGold.IsExist());
            if (resultGold.IsExist())
                return true;
        }

        return false;
    }

    /// <summary>
    /// 判断是否中止地图追踪的条件
    /// </summary>
    public Func<ImageRegion, bool>? EndAction { get; set; }

    /// <summary>
    /// 联机协调器，为 null 时以单机模式运行，不引入任何额外逻辑。
    /// </summary>
    public MultiplayerCoordinator? MultiplayerCoordinator { get; set; }

    public BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun.CooperativeRouteContext? CooperativeContext { get; set; }

    /// <summary>Current fight scope; its PointId is captured at fight entry and is safe for delayed callbacks.</summary>
    public BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun.CooperativeFightScope? ActiveCooperativeFight { get; private set; }

    public static BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun.CooperativeFightScope? CurrentCooperativeFight
        => CurrentActiveInstance?.ActiveCooperativeFight;

    private string? _activeCooperativeFightKey;

    // 停止战斗输出后，仍保留原战斗点，直到确认离场或交接至下一战斗点。
    internal sealed record FightRevivalPoint(int SegmentIndex, int WaypointIndex, string? CooperativePointId);
    private sealed class FightRevivalRetryException(string message) : RetryException(message) { }
    private volatile FightRevivalPoint? _fightRevivalPoint;
    internal FightRevivalPoint? CurrentFightRevivalPoint => _fightRevivalPoint;
    internal Func<bool, Action?, CancellationToken, Task>? SettleFightRevivalAsync { get; set; }

    /// <summary>
    /// 本次重试前是否观察到过真实复苏（由 TryConsumeRevivalSignal 置位，在 catch(RetryException) 消费）。
    /// 仅用于决定是否向队友发布“恢复中”：本机局部保护重试（传送后复苏保护、卡死保护）同样抛
    /// RetryException，但没有真实复苏，不应占用重跑 RPC 门，也不应产生团队可见状态。单机恒 false。
    /// </summary>
    private volatile bool _cooperativeRecoveryPending;
    public static string? CurrentCooperativeFightKey => CurrentActiveInstance?._activeCooperativeFightKey;

    public static string? BuildCurrentCooperativeFightKey()
    {
        var instance = CurrentActiveInstance;
        var context = instance?.CooperativeContext;
        if (instance == null || context == null) return null;
        return instance._activeCooperativeFightKey;
    }

    /// <summary>
    /// 当前线路的同步点（第一个传送点）是否已到达。
    /// 用于判断异常发生在同步点前还是同步点后。
    /// </summary>
    private bool _syncPointReached = false;

    /// <summary>
    /// 按线路切角色 Hook（hoeing-multiplayer-per-route-switch-roles）。默认 null = 不启用。
    /// 由 RouteExecutionEngine 在「该线路配了角色」时注入。承载：本线路是否需切换 +
    /// 「传送完成后执行切角色」的异步委托。null 时所有相关分支短路（§Unchanged Behavior 第 2/3 条）。
    /// </summary>
    public PerRouteSwitchHook? PerRouteSwitchHook { get; set; }

    /// <summary>本线路是否已为「按线路切角色」触发过（每线路 new 新实例，实例级隔离，R4.3）。</summary>
    private bool _perRouteSwitchDone = false;

    /// <summary>
    /// 本次传送点的「按周期吃食物」计划（进程内运行时标记）：传送 loading 间隙由 BuildPlan 算出，
    /// 传送完成执行后清空。单机 / 非联机时恒为 Empty。multiplayer-hoeing-auto-eat-food-by-period spec。
    /// </summary>
    private BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.MedicineEatPlan _pendingMedicineEatPlan
        = BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.MedicineEatPlan.Empty;

    /// <summary>
    /// 异常恢复后，需要在下一个同步点等待前上报 Normal（恢复参与全员判定）。
    /// </summary>
    private bool _needReportNormalBeforeSync = false;

    /// <summary>
    /// 联机模式：检测到"已倒下"色块（队友/自己倒地复苏）信号位。
    /// 由 AnomalyDetector 通过 SignalMultiplayerRevival() 设置；
    /// PathExecutor 在战斗结束钩子 / 脱困入口 / 主循环检查 三处通过 TryConsumeRevivalSignal()
    /// CAS 消费，命中后先 TpStatueOfTheSeven 再抛 RetryException 走"同步点前/后"分流。
    ///
    /// 字段语义：0 = 未触发，1 = 已触发未消费。
    /// 用 int 而非 bool 是因为 Interlocked.CompareExchange 不支持 bool 重载。
    /// volatile 保证多线程下读到最新值（AnomalyDetector 后台线程写、PathExecutor 主线程读）。
    /// </summary>
    private volatile int _multiplayerRevivalDetected = 0;

    /// <summary>
    /// 联机模式：反复复苏升级动作（multi-revival-rapid-recurrence-fallback spec）。
    /// AnomalyDetector → RouteExecutionEngine → SignalMultiplayerRevival(action) 写入；
    /// RetryException catch 块在原"同步点前/后"分流之前先消费此字段。
    /// 0=Continue, 1=SkipSegment, 2=SkipRoute（与 RevivalEscalationAction 枚举对齐）。
    /// </summary>
    private volatile int _pendingRevivalEscalation = 0;

    /// <summary>
    /// 传送后复苏保护状态（multiplayer-hoeing-post-teleport-revival-protection spec）。
    /// 联机「明确传送同步点」（type == "teleport"）严格等待匹配 AllArrived 确认完成后，
    /// 建立固定 10 秒、每段一次的本地复苏保护窗口：窗口内本机复苏回到当前段起点重跑，
    /// 不进入团队 tracker/广播/升级/跳段流程。
    ///
    /// 状态机（状态属于当前 PathExecutor 实例，非协议/全局单例）：
    ///   Inactive                      → _protectionSegmentId == -1
    ///   Active(segmentId, syncId, completedAtUtc, consumed=false)
    ///                                 → _protectionSegmentId >= 0 && _protectionConsumed == 0
    ///   Consumed(segmentId)           → _protectionSegmentId >= 0 && _protectionConsumed == 1
    ///
    /// 窗口起点 = 匹配 AllArrived 被严格等待消费并完成的时刻（_protectionCompletedAtUtc），
    /// 不是 loading/FastSync 时刻。段切换/新路线/新轮次时由 Task 4.4 reset 回 Inactive。
    ///
    /// _protectionConsumed 用 int 而非 bool：Interlocked.CompareExchange 不支持 bool 重载，
    /// 消费用 CAS（CompareExchange(0→1)）保证同段并发复苏至多一个赢家，禁止暴露普通 bool 读后写。
    /// </summary>
    private int _protectionSegmentId = -1;
    private string? _protectionSyncPointId;
    private DateTime _protectionCompletedAtUtc = DateTime.MinValue;
    private volatile int _protectionConsumed = 0;

    // === 传送后卡死保护重跑跳过段起点同步等待标志（multiplayer-hoeing-post-teleport-stuck-protection）===
    // 卡死保护命中后置位，重跑到段起点传送同步点的"正常同步点"分支消费并复位；
    // 仅本机重跑路径上跳过该次 WaitForAllPlayers（队友已前进），段内其他同步点照常。
    // 默认 false；单机/普通路径恒 false，行为不变。
    private bool _skipSegmentStartSyncWaitOnStuckRetry = false;

    // === 传送后卡死保护专用异常（multiplayer-hoeing-post-teleport-stuck-protection）===
    // 用于把"卡死保护命中"从卡死脱困块抛到外层 catch(RetryException) 保护分支识别并重跑本段。
    // 用专用异常而非普通 RetryException 的原因：普通 RetryException 会落入 _syncPointReached
    // 跳段分流或 escalation 消费；本专用异常在 catch 块最前被 is 判别短路，避免误入跳段/升级。
    // 继承 RetryException，使现有 catch(RetryException) 能捕获（与 LaggingCatchUpSkipException 同模式）。
    internal sealed class PostTeleportStuckProtectionRetryException : RetryException
    {
        public PostTeleportStuckProtectionRetryException(string message) : base(message) { }
    }

    // === 集体跳段专用异常（collective-skip-applied-ack）===
    // 用于把"服务端集体卡死跳段请求命中"与普通 RetryException 彻底隔离：
    // 普通 RetryException 会落入 _syncPointReached 同步点前/后分流、escalation 消费与
    // Reviving 上报；集体跳段不是异常恢复，它是"协调跳段"，必须走独立分支，否则会与
    // 复苏/重试逻辑互相干扰（这是本次修复的核心问题之一）。
    // 继承 RetryException，使现有 catch(RetryException) 能捕获（与 LaggingCatchUpSkipException 同模式），
    // 专用分支在 catch 块最前被 is 判别短路。
    internal sealed class CollectiveSkipRetryException : RetryException
    {
        /// <summary>本次集体跳段的目标进度（来自服务端广播）。</summary>
        public long TargetProgress { get; }

        /// <summary>本次集体跳段的唯一标识（collective-skip-applied-ack）。空串=旧服务端无 skipId。</summary>
        public string SkipId { get; }

        public bool InterruptedFightHandoff { get; init; }

        public CollectiveSkipRetryException(string message, long targetProgress, string skipId)
            : base(message)
        {
            TargetProgress = targetProgress;
            SkipId = skipId ?? "";
        }
    }

    /// <summary>
    /// 联机模式专用：外部（AnomalyDetector）检测到联机已倒下界面时调用。
    /// 仅在联机模式下有效，单机模式忽略以保留原有行为。
    /// </summary>
    public void SignalMultiplayerRevival()
        => SignalMultiplayerRevival(BetterGenshinImpact.GameTask.AutoHoeing.Services.RevivalEscalationAction.Continue);

    /// <summary>
    /// 供 AutoFightTask 战斗主循环探测：当前是否应跳过本次战斗。
    /// CurrentActiveInstance==null（单机/无活动实例）时返回 false。
    /// </summary>
    public static bool ShouldAbortFightForRetryRevival()
    {
        var instance = CurrentActiveInstance;
        if (instance == null) return false;
        if (instance.WantsSkipCurrentFight) return true;
        // 协作重跑：本阶段已被服务端中止（成员掉线/任一方失败或取消/经验上限）→ 正在打的这场立即停战，
        // 不必等下一个 RPC 才发现，避免中止后仍把整场战斗打完。
        if (instance.CooperativeContext?.IsAborted == true) return true;
        // 协作重跑：队友在"本机正在打的这个战斗点"复苏时，本机这一场要立即停战（各自为政三态之一）。
        // scope 每 50ms 轮询本阶段标记，这里同步再判一次以便战斗主循环当帧退出；
        // 单机/正常轮无协作 scope（null）→ 恒 false，行为不变。
        var scope = instance.ActiveCooperativeFight;
        return scope != null && scope.CheckStop();
    }

    /// <summary>
    /// 联机模式专用：外部（RouteExecutionEngine）检测到反复复苏触发升级动作时调用。
    /// 仅在联机模式下有效，单机模式忽略以保留原有行为。
    /// 升级动作通过 _pendingRevivalEscalation 字段透传到 RetryException catch 块。
    /// </summary>
    public void SignalMultiplayerRevival(BetterGenshinImpact.GameTask.AutoHoeing.Services.RevivalEscalationAction action)
    {
        if (MultiplayerCoordinator == null) return;
        // 复苏后死亡前的小地图锚点和路径兜底坐标均不再可信。
        Navigation.Reset();
        _routePositionScope = null;
        prePosition = default;
        _prePositionUpdateTime = DateTime.MinValue;
        _prePositionMapKey = string.Empty;
        Logger.LogInformation("[联机] 复苏信号已清除小地图导航缓存和prePosition");
        // 写 escalation：用 Interlocked.Exchange 保证写入对所有线程立即可见
        System.Threading.Interlocked.Exchange(ref _pendingRevivalEscalation, (int)action);
        // 写信号位：与 TryConsumeRevivalSignal 的 CAS 配对
        MultiplayerRevivalGate.Signal(ref _multiplayerRevivalDetected);
        Logger.LogWarning("[联机] AnomalyDetector 信号：已倒下检测（escalation={Action}），将在战斗结束钩子 / 脱困入口 / 主循环检查 任一处先消费并去七天神像回血", action);
    }

    /// <summary>
    /// CAS 消费 <see cref="_multiplayerRevivalDetected"/> 信号位。
    /// 联机模式下：原值为 1 时返回 true 并将值置为 0；其他情况返回 false。
    /// 单机模式下：直接返回 false（信号位本就不会被设置，但额外守卫便于调用方写法统一）。
    ///
    /// 调用方典型用法：
    ///     if (TryConsumeRevivalSignal())
    ///     {
    ///         await TpStatueOfTheSeven();
    ///         throw new RetryException("...");
    ///     }
    ///
    /// 详见 design.md §1.3 / bugfix.md 2.5 / 2.11。
    /// </summary>
    private bool TryConsumeRevivalSignal()
    {
        var consumed = MultiplayerRevivalGate.TryConsume(ref _multiplayerRevivalDetected, MultiplayerCoordinator != null);
        // 记录“真的死过一次”，供后续 catch 决定是否向队友发布恢复中（局部保护重试不置位）。
        if (consumed) _cooperativeRecoveryPending = true;
        return consumed;
    }

    /// <summary>
    /// 联机传送后复苏保护：只读判定当前是否命中保护窗口（不消费）。
    ///
    /// 由 RouteExecutionEngine.OnMultiplayerDefeatedDetected 在 tracker / 路线标记 /
    /// 异常上报之前调用，命中则短路团队副作用（不 Track、不广播、不 ReportAnomalyAsync）。
    /// 真正的 CAS 消费由 catch(RetryException) 保护分支（Task 4.3）完成，此处只读判定、
    /// 不做任何状态变更，避免与消费点双重消费。
    ///
    /// 命中条件（与 catch 分支一致）：联机 + 当前段匹配 _protectionSegmentId + 未消费
    ///   + 复苏时间在窗口内（_protectionCompletedAtUtc 起 10 秒内）。
    /// 单机零感知：MultiplayerCoordinator == null 或 _protectionSegmentId == -1 时恒 false。
    /// </summary>
    public bool IsPostTeleportRevivalProtectionHit()
    {
        if (MultiplayerCoordinator == null) return false;
        if (_protectionSegmentId != CurWaypoints.Item1) return false;
        if (_protectionConsumed != 0) return false;
        var revivalNow = System.DateTime.UtcNow;
        return BetterGenshinImpact.GameTask.AutoHoeing.Services.PostTeleportRevivalProtectionDecisions.IsEligible(
            isMultiplayerHoeing: true,
            syncPointType: "teleport",
            strictWaitCompleted: true,
            completionTime: _protectionCompletedAtUtc,
            revivalTime: revivalNow,
            consumed: false);
    }

    /// <summary>
    /// 当前 JSON 路线在 ProcessRoutesByGroup 中的索引（路线级别），由外部注入。
    /// 用于计算全局进度值。
    /// </summary>
    public int CurrentJsonRouteIndex { get; set; } = 0;

    /// <summary>
    /// 计算全局进度值：路线索引 × 1,000,000 + 段索引 × 1,000 + waypoint索引
    /// </summary>
    private long ComputeProgress(int segmentIndex, int waypointIndex)
    {
        return (long)CurrentJsonRouteIndex * 1_000_000 + (long)segmentIndex * 1_000 + waypointIndex;
    }

    /// <summary>
    /// 当前线路索引（用于异常上报）。
    /// </summary>
    public int CurrentRouteIndex { get; set; }

    /// <summary>
    /// 世界状态监测器，传送期间用于抑制误报。
    /// </summary>
    public WorldStateMonitor? WorldStateMonitor { get; set; }

    /// <summary>
    /// 静态引用，供 Avatar.TpForRecover 等静态方法在传送时通知 WorldStateMonitor。
    /// </summary>
    public static WorldStateMonitor? CurrentWorldStateMonitor { get; set; }

    /// <summary>
    /// 静态引用，供 AutoFightHandler 在构造 AutoFightParam 时判断"当前是否联机锄地 + 万叶玩家"，
    /// 决定是否显式 set <see cref="AutoFightParam.KazuhaContinuousReturn"/> = true。
    /// 单机模式下值为 null，AutoFightHandler 不读取——零感知。
    /// 由 RouteExecutionEngine 注入、AutoHoeingTask finally 块清理，与 CurrentWorldStateMonitor 同生命周期。
    /// 详见 .kiro/specs/multiplayer-kazuha-pre-cast-positioning/design.md §3.4。
    /// </summary>
    public static MultiplayerCoordinator? CurrentMultiplayerCoordinator { get; set; }

    /// <summary>
    /// 当前活动 PathExecutor 实例，由 Pathing(...) 入口注入、finally 清除。
    /// 供外部静态调用方（如 TpTask）通过 SignalMultiplayerRevivalFromExternal 写信号位。
    ///
    /// 嵌套调用语义：仅由 Pathing(...) 入口管理。Pathing 方法体内进入时保存上一层 previous，
    /// 完成后还原；其他方法（如 MoveTo / TpStatueOfTheSeven）不动此字段，避免被嵌套覆盖。
    ///
    /// 详见 .kiro/specs/multiplayer-tp-revive-prompt-detection/design.md §3.2 / bugfix.md §"R2"。
    /// </summary>
    private static PathExecutor? CurrentActiveInstance { get; set; }

    /// <summary>
    /// 外部（非 PathExecutor 内部代码）通过此方法写复苏信号位。
    /// 等价于 AnomalyDetector → OnMultiplayerDefeatedDetected → SignalMultiplayerRevival 的语义路径。
    ///
    /// 用法：仅由 TpTaskFastDrag.WaitForTeleportCompletion 在传送中检测到复苏弹窗时调用。
    /// 当 CurrentActiveInstance == null（无活动 PathExecutor 实例）时，LogWarning 跳过、
    /// 不抛异常、不阻断主流程。
    ///
    /// 详见 .kiro/specs/multiplayer-tp-revive-prompt-detection/bugfix.md §"EB 2.8" / §"Q1"。
    /// </summary>
    public static void SignalMultiplayerRevivalFromExternal()
    {
        var instance = CurrentActiveInstance;
        if (instance == null)
        {
            // 不直接引用 TaskControl.Logger 静态字段（测试环境下其静态初始化依赖 App._host 会触发 NRE），
            // 改用 Debug.WriteLine 作为兜底诊断，生产/测试环境都安全。
            // 实际应用中此分支不应被触发：TpTaskFastDrag 总是在 PathExecutor.Pathing 调用栈内调用本方法。
            System.Diagnostics.Debug.WriteLine("[联机] SignalMultiplayerRevivalFromExternal 未找到活动 PathExecutor 实例，跳过信号位写入");
            return;
        }
        // 当前战斗点由异常检测器在实际点复苏后通知，传送只负责拒绝这次到达。
        if (instance.CurrentFightRevivalPoint == null)
            instance.SignalMultiplayerRevival();
    }

    /// <summary>
    /// fight waypoint 索引 → syncPointId 的映射，由 SyncPointResolver 预计算。
    /// key = waypointListIndex * 10000 + waypointIndex
    /// </summary>
    private Dictionary<int, string?> _syncPointMap = new();

    /// <summary>
    /// 段级缓存（fastsync-redesign-parameter-passing spec / OQ-1=c）：
    /// 当前段内 waypoint 索引 → 抢报 syncId（仅命中 _syncPointMap 的项）。
    /// 段循环开始时构建一次（投影 _syncPointMap 中 listIdx == 当前段 的项），
    /// 下一段重新构建。取代旧的 FastSyncMapKeyResolver 线性扫描——直接 O(1) 查询。
    /// 单机 / 无同步点段：保持 null，所有反查直接短路。
    /// </summary>
    private Dictionary<int, string?>? _wpIdxToSyncIdCache;

    public CombatScenes? _combatScenes;
    // private readonly Dictionary<string, string> _actionAvatarIndexMap = new();

    private DateTime _elementalSkillLastUseTime = DateTime.MinValue;
    private DateTime _useGadgetLastUseTime = DateTime.MinValue;
    private bool PathingGadgetDue => PartyConfig.UseGadgetIntervalMs > 0 &&
        (DateTime.UtcNow - _useGadgetLastUseTime).TotalMilliseconds > PartyConfig.UseGadgetIntervalMs;
    /// <summary>
    /// 玛薇卡跳飞上次执行时间，用于限制执行间隔（至少1.5秒）
    /// </summary>
    private DateTime _lastMwkFlyJumpTime = DateTime.MinValue;

    private const int RetryTimes = 2;
    private int _inTrap = 0;

    //记录当前相关点位数组
    public (int, List<WaypointForTrack>) CurWaypoints { get; set; }

    //记录当前点位
    public (int, WaypointForTrack) CurWaypoint { get; set; }

    //记录恢复点位数组
    private (int, List<WaypointForTrack>) RecordWaypoints { get; set; }

    //记录恢复点位
    private (int, WaypointForTrack) RecordWaypoint { get; set; }

    //跳过除走路径以外的操作
    private bool _skipOtherOperations = false;

    // 最近一次获取派遣奖励的时间
    private DateTime _lastGetExpeditionRewardsTime = DateTime.MinValue;

//记录上一个节点
    private WaypointForTrack? _lastWaypoint = null;

    /// <summary>
    /// 联机"基于经验判断停止锄地"当前战斗节点的经验检测器（multiplayer-hoeing-exp-cap-stop）。
    /// 仅 MultiplayerCoordinator.IsExpCapStopEnabled 时创建；战斗节点正常走完在 _lastWaypoint 赋值处
    /// 消费结果 + 释放；创建前防御式释放上一节点残留实例（重试/异常路径泄漏兜底）。
    /// 后台循环 _linkedCts 链接寻路 ct，任务结束 ct 取消即停，无长期泄漏。
    /// </summary>
    private BetterGenshinImpact.GameTask.AutoFight.IExperienceDetector? _expCapDetector = null;
    
    // 朝向标记位
    private bool _faceToMark = false;
    
    //当到达恢复点位
    public void TryCloseSkipOtherOperations()
    {
        // Logger.LogWarning("判断是否跳过地图追踪:" + (CurWaypoint.Item1 < RecordWaypoint.Item1));
        if (RecordWaypoints == CurWaypoints && CurWaypoint.Item1 < RecordWaypoint.Item1)
        {
            return;
        }

        if (_skipOtherOperations)
        {
            Logger.LogWarning("已到达上次点位，地图追踪功能恢复");
        }

        _skipOtherOperations = false;
    }

    //记录点位，方便后面恢复
    public void StartSkipOtherOperations()
    {
        // Logger.LogWarning("记录恢复点位，地图追踪将到达上次点位之前将跳过走路之外的操作 {t} - {t2}",PathingConditionConfig.AutoEatCount,CurWaypoints);
        _skipOtherOperations = true;
        RecordWaypoints = CurWaypoints;
        RecordWaypoint = CurWaypoint;
    }

    private async Task CheckMultiplayerBoundaryAsync()
    {
        await DrainContinuousForwardCleanupAsync();
        if (MultiplayerCoordinator == null) return;
        var check = MultiplayerCoordinator.EnsureExecutionAllowedAsync(ct, CooperativeContext?.IsReplay == true);
        // 即时检查放行不影响连续移动；真实等待、取消或失败时先收回 W 和旧技能动作。
        if (!check.IsCompletedSuccessfully) ReleaseContinuousForwardHandoff();
        await DrainContinuousForwardCleanupAsync();
        await check;
    }

    // 联机专用调用边界：共享脚本吞掉 OCE 后也必须在返回处重新观察停止。
    internal static async Task RunMultiplayerActionAsync(MultiplayerCoordinator? coordinator,
        bool replay, Func<Task> action, CancellationToken token)
    {
        if (coordinator != null) await coordinator.EnsureExecutionAllowedAsync(token, replay);
        await action();
        if (coordinator != null) await coordinator.EnsureExecutionAllowedAsync(token, replay);
    }

    // 只消费仍需前进的跳段；恢复期间已进入目标路线时，确认现有进度并继续。
    internal static async Task HandleCollectiveSkipAsync(MultiplayerCoordinator? coordinator,
        bool replay, long currentProgress, Func<CollectiveSkipRequest, Task> prepareSkip, CancellationToken token)
    {
        if (coordinator == null || replay) return;
        token.ThrowIfCancellationRequested();
        if (!coordinator.TryConsumeCollectiveSkip(out var request) || request == null) return;

        if (request.TargetProgress >= 0 && currentProgress >= request.TargetProgress)
        {
            if (!request.IsPositionRendezvous)
                await coordinator.ReportCollectiveSkipAppliedAsync(true, currentProgress, "already-at-target");
            token.ThrowIfCancellationRequested();
            return;
        }

        // 定位恢复由服务端指定整条目标路线；不逐段跳、也不先绕去神像。
        if (request.IsPositionRendezvous)
            throw new CollectiveSkipRetryException("[联机] 定位恢复，前往原房间集合路线", request.TargetProgress, request.SkipId);

        // 已中断的旧战斗不再绕去神像；目标路线自行传送，到达后才确认。
        // 真实复苏仍由战后优先级更高的 RecoverFightRevivalAsync 处理。
        if (coordinator.DeferFightSkipReceipt(request.SkipId))
        {
            token.ThrowIfCancellationRequested();
            throw new CollectiveSkipRetryException("[联机] 战斗中断，直接追赶目标路线", request.TargetProgress, request.SkipId)
                { InterruptedFightHandoff = true };
        }
        await prepareSkip(request);
        token.ThrowIfCancellationRequested();
        throw new CollectiveSkipRetryException("[联机] 集体大部队请求跳段",
            request.TargetProgress, request.SkipId);
    }

    public async Task Pathing(PathingTask task)
    {
        var previousInstance = CurrentActiveInstance;
        CurrentActiveInstance = this;
        try
        {
        // SuspendableDictionary;
        const string sdKey = "PathExecutor";
        var sd = RunnerContext.Instance.SuspendableDictionary;
        sd.Remove(sdKey);
        
        RunnerContext.Instance.SuspendableDictionary.TryAdd(sdKey, pathExecutorSuspend);

        if (!task.Positions.Any())
        {
            Logger.LogWarning("没有路径点，寻路结束");
            return;
        }

        using var routeCameraAlgorithm = CameraOrientationCalculator.BeginRoute(task.Info.UseNewCameraOrientation);
        Logger.LogDebug("[小地图] 线路视角识别算法：{Algorithm}",
            CameraOrientationCalculator.UseNewAlgorithm ? "新版物理边界" : "原版直方图");

        // 切换队伍
        if (!await SwitchPartyBefore(task))
        {
            return;
        }

        // 校验路径是否可以执行
        if (!await ValidateGameWithTask(task))
        {
            return;
        }

        InitializePathing(task);
        
        // 转换、按传送点分割路径
        var waypointsList = ConvertWaypointsForTrack(task.Positions, task);

        // 联机模式：预计算所有战斗点的集合点映射
        // key = listIdx * 10000 + syncPointIdx（集合点索引），value = syncPointId
        // route-variant-sync-by-logical-id spec / R2：自动 vs 手动模式分流。
        // 整条路线执行期间不切换模式（R2.4）。
        if (MultiplayerCoordinator != null)
        {
            _syncPointMap = new Dictionary<int, string?>();
            if (PathingTaskHelper.IsManualMode(task))
            {
                BuildSyncPointMapManual(task, waypointsList);   // R3 新拼法
            }
            else
            {
                BuildSyncPointMapAuto(task, waypointsList);     // 现有 SyncPointResolver 逻辑（R4 零回归）
            }

            // Replay uses the frozen canonical manifest; never derive or suffix replay sync IDs.
            if (CooperativeContext?.IsReplay == true)
                _syncPointMap = new Dictionary<int, string?>(CooperativeContext.Plan.SyncPointIds);

            // === 轮末统一重跑：同步点 ID 隔离（multiplayer-hoeing-rerun-sync-isolation）===
            // 在映射构建后统一收口追加后缀：下游所有消费方（段级抢报缓存 _wpIdxToSyncIdCache、
            // 传送点/集合点 WaitForAllPlayers、快报反查 IsFastReported、异常等待点比对）全部读自此映射，
            // 单点改写即全链路隔离。后缀为空（首次执行）时不进此分支，syncId 逐字节不变。
            if (CooperativeContext?.IsReplay != true && !string.IsNullOrEmpty(RerunSyncIdSuffix) && _syncPointMap.Count > 0)
            {
                var __suffixedMap = new Dictionary<int, string?>(_syncPointMap.Count);
                foreach (var __kv in _syncPointMap)
                {
                    __suffixedMap[__kv.Key] = __kv.Value == null ? null : __kv.Value + RerunSyncIdSuffix;
                }
                _syncPointMap = __suffixedMap;
                Logger.LogInformation("[联机] 轮末重跑：{Count} 个同步点 ID 已追加后缀{Suffix}，与服务端已广播集合隔离，强制真实等待",
                    _syncPointMap.Count, RerunSyncIdSuffix);
            }
        }

        await Delay(100, ct);
        Navigation.WarmUp(task.Info.MapMatchMethod);
        
        await InitializeAutoEat();//初始化自动吃药
        PathingConditionConfig.PartyConfigBackUp = PartyConfig;
        // Logger.LogError("开始寻路{t1}-{t2}",PathingConditionConfig.PartyConfigBackUp.RecoverAvatarIndex,PartyConfig.RecoverAvatarIndex);

        bool missedTravelAction = false;
        foreach (var waypoints in waypointsList) // 按传送点分割的路径
        {
            // 重置同步点到达标记（新线路开始）
            _syncPointReached = false;
            // 防御性重置：新段开始时清空复苏信号位，避免跨段残留
            // （正常情况下消费点会清理，但显式重置确保语义清晰）
            MultiplayerRevivalGate.Reset(ref _multiplayerRevivalDetected);

            // === 传送后复苏保护状态 reset（multiplayer-hoeing-post-teleport-revival-protection）===
            // 真正进入下一段时，清除上一段的完成时间与消费位，回到 Inactive。
            // 关键：此 reset 只发生在"段循环顶部 = 进入新段"，绝不放进 ResetRecoveryStateForNewAttempt()
            //（那是段内 retry / 保护回段起点的重试起点，同段重跑必须保持保护机会，见需求 2.6/2.7）。
            // 联机上下文（MultiplayerCoordinator != null）才有意义；单机时这些字段恒为 Inactive，
            // 此处重置是幂等安全操作，单机零感知。
            _protectionSegmentId = -1;
            _protectionSyncPointId = null;
            _protectionCompletedAtUtc = DateTime.MinValue;
            _protectionConsumed = 0;
            // 新增：卡死保护重跑跳过段起点同步等待标志，进入新段时复位（防止跨段残留）
            // 与 _protection* reset 同位置、同语义；真正进入下一段时复位，新段获得新的一次性保护机会。
            // ResetRecoveryStateForNewAttempt() 不触碰 _protection* 与跳过标志（段内重跑保持机会）。
            _skipSegmentStartSyncWaitOnStuckRetry = false;

            // 线路重试模式 v2 段级标志已移除；统一在轮末执行重跑（hoeing-route-retry-round-end-refactor spec）。

            // === 段级抢报缓存构建（fastsync-redesign-parameter-passing spec / OQ-1=c）===
            // 把 _syncPointMap 中属于本段的项投影到 wpIdx 索引，O(1) 查询。
            // 单机 / 无同步点段：保持 null，所有反查直接短路。
            _wpIdxToSyncIdCache = null;
            if (MultiplayerCoordinator != null && _syncPointMap.Count > 0)
            {
                var __segIdx = waypointsList.FindIndex(wps => wps == waypoints);
                var __cache = new Dictionary<int, string?>();
                foreach (var kv in _syncPointMap)
                {
                    var __listIdx = kv.Key / 10000;
                    var __wpIdx = kv.Key % 10000;
                    if (__listIdx == __segIdx) __cache[__wpIdx] = kv.Value;
                }
                _wpIdxToSyncIdCache = __cache;
            }

            await CheckMultiplayerBoundaryAsync();
            // === 协作重跑：会话已被中止 → 立即停止游戏动作（安全取消语义）===
            // 服务端因成员掉线租约到期、任一方失败/取消或经验上限而 Abort 时，其余成员不能继续跑完整条线路；
            // 这里在每段开始时同步判定一次（快照由会话轮询维护）。无协作上下文（单机/正常旧路径）恒不触发。
            if (CooperativeContext?.IsAborted == true)
            {
                Logger.LogWarning("[联机][共同重跑] 会话已中止，停止本线路游戏动作（不再继续执行剩余路点）");
                throw new OperationCanceledException("共同重跑会话已中止");
            }

            CurrentRouteIndex = waypointsList.FindIndex(wps => wps == waypoints);

            // === 实时中断检查（multiplayer-abort-and-realign spec）===
            // 在每个路线段开始时检查是否收到中断指令
            if (MultiplayerCoordinator?.IsAbortRequested == true)
            {
                Logger.LogWarning("[联机] 路线段循环中检测到中断指令，停止当前路线执行");
                SkipRouteRequested = true;
                SkipRouteReason = "收到中断重对齐指令";
                break;
            }
            
            // 联机模式成员：上一个段设置了 SkipToNextSegment，重置标志位，继续到本段（自动传送）
            if (SkipToNextSegment)
            {
                SkipToNextSegment = false;
                Logger.LogInformation("[联机] 跳到新路线段（段{Idx}），传送后在同步点前恢复正常状态", waypointsList.FindIndex(wps => wps == waypoints));
                // 标记：本段第一个同步点等待前需要上报 Normal
                _needReportNormalBeforeSync = true;
            }

            // 联机模式房主：SkipRouteRequested 已设置，跳过剩余所有段
            if (SkipRouteRequested)
            {
                Logger.LogInformation("[联机] 房主跳过路线，跳过剩余段");
                break;
            }

            AutoFightTask.IsTpForRecover = false;
            _faceToMark = false;
            CurWaypoints = (waypointsList.FindIndex(wps => wps == waypoints), waypoints);
            var pickupSegmentOffset = waypointsList.Take(CurWaypoints.Item1).Sum(segment => segment.Count);
            var pickupRouteName = string.IsNullOrWhiteSpace(task.FileName) ? task.Info.Name : task.FileName;

            for (var i = 0; i < RetryTimes; i++)
            {
                var networkRecoveryVersion = NetworkRecoveryVersion;
                try
                {
                    // 段入口也受原 RetryException 分支保护；使用本段起点，避免上段路点残留。
                    await HandleCollectiveSkipAsync(MultiplayerCoordinator, CooperativeContext?.IsReplay == true,
                        ComputeProgress(CurWaypoints.Item1, 0), async request =>
                        {
                            Logger.LogWarning("[联机] 段循环切换点收到集体跳段请求，skipId={SkipId}, target={Target}，前往七天神像回血",
                                request.SkipId, request.TargetProgress);
                            await TpStatueOfTheSeven(requireLoadingScreen: true);
                        }, ct);
                    ResetRecoveryStateForNewAttempt();
                    
                    await ResolveAnomalies(); // 异常场景处理

                    // 如果首个点是非TP点位，强制设置在这个点位附近优先做局部匹配
                    if (waypoints[0].Type != WaypointType.Teleport.Code)
                    {
                        Navigation.SetPrevPosition((float)waypoints[0].X, (float)waypoints[0].Y);
                        Collection?.Start(ct);
                    }
                    
                    Waypoint? nextWaypoint = null;
                    double? nextDdistance = null;
                    var last2Waypoints = false;
                    Point2f teleportOrigin = default; // 仅本次尝试中实际完成的联机传送可用于原地转向。
                    WaypointForTrack? pickupJumpFrom = null;
                    bool relocalizeAfterFailure = false;
                    using var pickupWindow = new PickupWaypointApproachWindow();
                    var pickupStopActivation = PickupStopActivation.Evaluate(
                        MultiplayerCoordinator?.EffectiveConfig, task, CooperativeContext?.IsReplay == true, RerunSyncIdSuffix);
                    using var pickupStop = pickupStopActivation.Enabled && MultiplayerCoordinator != null
                        ? new PickupStopWindow(MultiplayerCoordinator) : null;
                    if (MultiplayerCoordinator?.EffectiveConfig.EnablePickupStop == true)
                    {
                        if (pickupStop != null)
                            Logger.LogInformation("[联机][采集] 路线 {Route} 已启用空采检查：{Reason}",
                                pickupRouteName, pickupStopActivation.Reason);
                        else
                            Logger.LogWarning("[联机][采集] 路线 {Route} 未启用空采检查：{Reason}",
                                pickupRouteName, pickupStopActivation.Reason);
                    }
                    for (var waypointIndex = 0; waypointIndex < waypoints.Count; waypointIndex++)
                    {
                        var moveBeforeMainAvatarConfirmation = pickupWindow.EnterPoint(waypointIndex)
                            && PartyConfig.EnablePickupTargetCount;
                        var waypoint = waypoints[waypointIndex];
                        if (_continuousForwardHandoff.Pending && (!_continuousForwardHandoff.Matches(waypoint) || moveBeforeMainAvatarConfirmation))
                            ReleaseContinuousForwardHandoff();
                        int? pickupResumeIndex = null;
                        await CheckMultiplayerBoundaryAsync();
                        // === 实时中断检查（multiplayer-abort-and-realign spec）===
                        // 在每个路径点迭代时检查是否收到中断指令
                        if (MultiplayerCoordinator?.IsAbortRequested == true)
                        {
                            ReleaseContinuousForwardHandoff();
                            Logger.LogWarning("[联机] 路径点循环中检测到中断指令，停止当前路线执行");
                            SkipRouteRequested = true;
                            SkipRouteReason = "收到中断重对齐指令";
                            break;
                        }

                        // === 协作重跑：会话已被服务端中止 → 立即停止剩余路点 ===
                        // 只在段起点检查是不够的：长段（数十个路点、数百米纯移动）里没有战斗也没有
                        // 协作等待点时，中止会拖到下一段才生效，单段路线近似"整体跑完"。
                        // 无协作上下文（单机/正常旧路径）时恒不触发。
                        if (CooperativeContext?.IsAborted == true)
                        {
                            ReleaseContinuousForwardHandoff();
                            Logger.LogWarning("[联机][共同重跑] 会话已中止，停止剩余路点（路径点循环）");
                            throw new OperationCanceledException("共同重跑会话已中止");
                        }

                        if (_fightRevivalPoint != null) await RecoverFightRevivalAsync();

                        // === 联机模式：已倒下复苏信号（来自 AnomalyDetector 色块检测）===
                        // 把异步事件转为 RetryException，统一走"同步点前/后"异常处理流程：
                        //   - 同步点后 → 上报 Reviving + 跳到下一段
                        //   - 同步点前 → 重试本段，3 次失败后跳下一段
                        // 此为兜底路径：战斗结束钩子和脱困入口未能消费时由这里兜底处理
                        if (_fightRevivalPoint == null && TryConsumeRevivalSignal())
                        {
                            ReleaseContinuousForwardHandoff();
                            await DrainContinuousForwardCleanupAsync();
                            Logger.LogWarning("[联机] 主循环兜底路径检测到复苏信号，前往七天神像回血");
                            await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true);
                            throw new RetryException("联机：主循环检测到已倒下复苏，神像回血后按异常处理");
                        }
                        
                        CurWaypoint = (waypointIndex, waypoint);
                        if (SoloTravelPoint)
                        {
                            _inTrap = 0;
                            _faceToMark = false;
                        }

                        async Task ContinueAfterTravelFailureAsync(TravelPointFailure failure)
                        {
                            var (missed, resume) = await FinishFailedTravelPointAsync(pickupWindow, waypoints);
                            // 最后一个移动点失败时，不能把循环自然结束当成已抵达终点。
                            missedTravelAction |= missed || waypointIndex == waypoints.Count - 1 && waypoints == waypointsList.Last();
                            relocalizeAfterFailure = true;
                            last2Waypoints = false;
                            Logger.LogWarning("自动赶路：第 {Point} 点 {Reason}，{Result}，继续本路线",
                                pickupSegmentOffset + waypointIndex + 1, failure.Message, missed ? "本点动作未完成" : "结束本点移动");
                            if (resume.HasValue) waypointIndex = resume.Value - 1;
                        }

                        string? pickupPointLabel = null;
                        if (waypoint.PickupTargetCount.HasValue)
                        {
                            pickupPointLabel = $"{pickupRouteName} · JSON 第 {pickupSegmentOffset + waypointIndex + 1} 点";
                            if (!PartyConfig.EnablePickupTargetCount)
                                Logger.LogInformation("【拾取达标】{Point} 当前配置组开关未打开，按原路线执行", pickupPointLabel);
                        }

                        bool cooperativeFightInterrupted = false;
                        var observePickupPosition = PartyConfig.EnablePickupTargetCount
                            ? CreatePickupApproachObserver(pickupWindow, waypoints, waypointIndex,
                                CurWaypoints.Item1 == waypointsList.Count - 1, pickupRouteName, pickupSegmentOffset)
                            : null;
                        if (pickupWindow.IsDepartureFor(waypointIndex))
                            observePickupPosition = pickupWindow.WithDepartureObserver(waypoints, waypointIndex,
                                CanUseWaypointPickup, observePickupPosition);

                        // return-to-point-stale-prev-position-drift-fix (d) 线路中间节点首帧播种（进入该节点一次，Q8）：
                        // 区别于上方第 0 个 waypoint 首帧播种（waypoints[0] 非 TP 时已 SetPrevPosition）——此处处理 i>=1 的中间节点。
                        // 用"上一个 waypoint"坐标播种（角色刚从那走来，比目标节点 waypoint 更接近真实位置），
                        // 避免中间节点前恰好识别中断时局部匹配/异常 catch 沿用残留（BC3，低概率）。
                        // 当前/上一个 waypoint 任一为 TP 点则跳过（TP 后首帧由 pathexecutor-teleport-fresh-position-fallback-fix 覆盖）。
                        // 仅 SetPrevPosition 覆写 prev，绝不 Navigation.Reset()。识别成功立即用真值刷新 → 单机零回归。
                        {
                            var __curIdx = CurWaypoint.Item1;
                            if (__curIdx >= 1)
                            {
                                // 跳过补捡点时，用实际走过的 A 点播种，不使用跳过点的坐标。
                                var __prevWp = pickupJumpFrom ?? waypoints[__curIdx - 1];
                                pickupJumpFrom = null;
                                // 排除 orientation 朝向点：朝向点不移动角色，角色仍停在上一帧真实位置，
                                // 不能用 waypoint 坐标播种锚点（否则局部匹配锚错到目标点附近，导致坐标漂移、朝向角度跳变走歪）。
                                // 仅对会真实移动角色的节点做中间节点播种。
                                if (!relocalizeAfterFailure && !_continuousForwardHandoff.Matches(waypoint) && waypoint.Type != WaypointType.Teleport.Code
                                    && __prevWp.Type != WaypointType.Teleport.Code
                                    && waypoint.Type != WaypointType.Orientation.Code)
                                {
                                    var __seed = KazuhaCollectPositionGuardDecisions.ComputeMidRouteSeedAnchor(
                                        __prevWp.X, __prevWp.Y, waypoint.X, waypoint.Y);
                                    Navigation.SetPrevPosition((float)__seed.X, (float)__seed.Y);
                                }
                            }
                        }

                        // === 抢报 syncId 反查（fastsync-redesign-parameter-passing spec / OQ-1=c）===
                        // 段级缓存 _wpIdxToSyncIdCache 中查命中的 syncId（None 时为 null）。
                        // 透传给 MoveTo / MoveCloseTo / HandleTeleportWaypoint，函数内部循环
                        // 命中距离阈值时 inline 抢报。单机 / 缓存 null 时整链路短路。
                        string? __fastSyncId = null;
                        if (MultiplayerCoordinator != null && _wpIdxToSyncIdCache != null)
                        {
                            _wpIdxToSyncIdCache.TryGetValue(CurWaypoint.Item1, out __fastSyncId);
                        }

                        // === 段内"下一个还没抢报"的 syncPoint 反查（修复"非传送同步点不提前抢报"）===
                        // 走 wp0/wp1/wp2 时也要让 MoveTo 内部循环用「到 wp4(战斗+sync) 的距离」判定，
                        // 距离收敛到 FastSyncPathingDistance 时抢报 wp4 的 syncId。
                        string? __nextPendingSyncId = null;
                        WaypointForTrack? __nextPendingSyncWaypoint = null;
                        if (MultiplayerCoordinator != null && _wpIdxToSyncIdCache != null && _wpIdxToSyncIdCache.Count > 0)
                        {
                            // 找：当前段内 wpIdx >= CurWaypoint.Item1 && syncId != null && coordinator 还没记为已抢报
                            int __bestWpIdx = int.MaxValue;
                            string? __bestSyncId = null;
                            foreach (var __kv in _wpIdxToSyncIdCache)
                            {
                                if (__kv.Value == null) continue;
                                if (__kv.Key < CurWaypoint.Item1) continue;
                                if (MultiplayerCoordinator.IsFastReported(__kv.Value)) continue;
                                // strict 门控（hoeing-strict-syncpoint-no-lookahead-preclaim spec）：
                                // strict 同步点仅在该节点本身允许 look-ahead，前序节点跳过（继续向后找非 strict 候选，OQ-1 方案 a）。
                                if (!FastSyncDecisions.IsLookAheadAllowedForCandidate(__kv.Value, __kv.Key, CurWaypoint.Item1)) continue;
                                if (__kv.Key < __bestWpIdx)
                                {
                                    __bestWpIdx = __kv.Key;
                                    __bestSyncId = __kv.Value;
                                }
                            }
                            if (__bestSyncId != null && __bestWpIdx < waypoints.Count)
                            {
                                __nextPendingSyncId = __bestSyncId;
                                __nextPendingSyncWaypoint = waypoints[__bestWpIdx];
                            }
                        }

                        //计算下一个节点到当前节点的距离
                        nextWaypoint = waypointIndex + 1 < waypoints.Count ? waypoints[waypointIndex + 1] : null;
                        var continuousTarget = ContinuousMovementTarget(waypoints, waypointIndex);
                        pickupStop?.Approach(waypointIndex, waypoint, nextWaypoint, CurrentJsonRouteIndex,
                            pickupSegmentOffset, pickupRouteName, PartyConfig.EnablePickupTargetCount, ct);
                        if (pickupStop?.Observing == true)
                            observePickupPosition += position => pickupStop.ObserveApproach(waypoint, position);
                        if (nextWaypoint != null)
                        {
                           nextDdistance = Navigation.GetDistance(waypoint, new Point2f((float)nextWaypoint.X, (float)nextWaypoint.Y));
                           // if (nextDdistance < 20 && waypoint.MoveMode == MoveModeEnum.Dash.Code)
                           // {
                           //     Logger.LogWarning("测试：下一个节点距离很近，切换到行走");
                           //     waypoint.MoveMode = MoveModeEnum.Walk.Code;
                           // }
                        }
                        
                        TryCloseSkipOtherOperations();

                        // fastsync-preclaim-fires-after-rendezvous-fix（OQ-1=方案甲）：
                        // 形式集合等待块已从此处（迭代顶部、MoveTo 之前）挪到下方非传送分支的
                        // MoveTo/MoveCloseTo 之后、Action 块之前。原因：对「集合点紧跟传送、无前置
                        // 移动段」路线，顶部等待会先于任何对该 syncId 的抢报触发，导致抢报晚于集合完成。
                        // 挪动后玩家先走向集合点（MoveTo 内对 fastSyncWaypoint 的抢报先行），到达后再等全员。

                        // 茶包移动点在到点后再检查血量，不用上一点的血量限制途中接力。
                        bool recoverAtArrival = RecoverAtArrival(ProtectTeapotFooting, waypoint.Type);
                        if (!recoverAtArrival) await RecoverWhenLowHp(waypoint, PartyConfig.RedBloodSwitchOnly);

                        if (waypoint.Type == WaypointType.Teleport.Code)
                        {
                            relocalizeAfterFailure = false;
                            if (CurWaypoints.Item1 > 0)
                            {
                                var prevWaypoints = waypointsList[CurWaypoints.Item1 - 1];
                                var prevWaypoint = prevWaypoints[prevWaypoints.Count - 1];
                                if (prevWaypoint.Type == WaypointType.Teleport.Code
                                    || prevWaypoint.Action == ActionEnum.Fight.Code
                                    || prevWaypoint.Action == ActionEnum.NahidaCollect.Code
                                    || prevWaypoint.Action == ActionEnum.PickAround.Code)
                                {
                                    // No delay
                                }
                                else
                                {
                                    await Delay(1000, ct);
                                }
                            }
                            // 联机模式：把传送类异常（TpPointNotActivate、tpTask 内部 5 次重试耗尽抛出的 InvalidOperationException）
                            // 转成 RetryException，进入"同步点前/后"异常处理框架（重试 3 次后跳到下一段，而不是跳整个 JSON）。
                            // 单机模式：保留原有行为，让异常自然上抛。
                            //
                            // 抢报 syncId 反查（fastsync-redesign-parameter-passing spec / OQ-1=c）：
                            // 段级缓存中查命中的传送同步点 syncId（None 时为 null），
                            // 透传给 HandleTeleportWaypoint → TpTask.Tp，TpTask.IsLoadingScreen 命中时
                            // 内联抢报。单机 / 缓存 null 时整链路短路。
                            // fastsync-claim-respect-enable-toggle 修复：仅当用户开启"快速同步点抢报"
                            // 开关时才透传抢报 syncId；关闭时置 null → TpTask loading 命中也不 fire-and-forget。
                            // 传送后的严格等待（line ~666 tpSyncId）走独立查询、不受此开关影响。
                            string? __tpFastSyncId = null;
                            if (MultiplayerCoordinator != null
                                && _wpIdxToSyncIdCache != null
                                && MultiplayerCoordinator.EffectiveConfig.FastSyncPointEnabled)
                            {
                                _wpIdxToSyncIdCache.TryGetValue(CurWaypoint.Item1, out __tpFastSyncId);
                            }

                            // 按线路切角色（hoeing-multiplayer-per-route-switch-roles，R10.1/OQ-8）：
                            // 本线路首个 teleport 且配了切角色 → 抑制抢报（syncId 透传 null，先切角色再上报到达）。
                            // PerRouteSwitchHook==null 或本线路无切换时 ResolveFastSyncIdForWaypoint 恒等返回原值，逐字节不变。
                            bool __isFirstTeleportForSwitch = PerRouteSwitchHook is { RouteHasSwitch: true }
                                                              && !_perRouteSwitchDone && !_syncPointReached;
                            __tpFastSyncId = BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.PerRouteSwitchRolesDecisions
                                .ResolveFastSyncIdForWaypoint(__tpFastSyncId,
                                    PerRouteSwitchHook?.RouteHasSwitch ?? false, __isFirstTeleportForSwitch);

                            // 按周期吃食物（multiplayer-hoeing-auto-eat-food-by-period，检测时机=传送 loading 间隙）：
                            // 算本次吃药计划；ShouldEat 时把 __tpFastSyncId 置 null 抑制该传送点快速抢报（等吃完再严格上报）。
                            // 单机 / MultiplayerCoordinator==null 时不计算，plan 保持 Empty，__tpFastSyncId 逐字节不变（单机零回归）。
                            _pendingMedicineEatPlan = BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.MedicineEatPlan.Empty;
                            if (MultiplayerCoordinator != null)
                            {
                                var __medCfg = MultiplayerCoordinator.EffectiveConfig;
                                var __medCd = TaskContext.Instance().Config.MedicineEatCdConfig;
                                var __medRouteName = System.IO.Path.GetFileNameWithoutExtension(task.FileName ?? string.Empty);
                                var __medRows = new System.Collections.Generic.List<BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.MedicineEatDecisions.FoodRow>
                                {
                                    new(__medCfg.MedicineFoodSlot1, __medCfg.MedicineFoodPeriod1, __medCfg.MedicineFoodRouteKeywords1),
                                    new(__medCfg.MedicineFoodSlot2, __medCfg.MedicineFoodPeriod2, __medCfg.MedicineFoodRouteKeywords2),
                                    new(__medCfg.MedicineFoodSlot3, __medCfg.MedicineFoodPeriod3, __medCfg.MedicineFoodRouteKeywords3),
                                    new(__medCfg.MedicineFoodSlot4, __medCfg.MedicineFoodPeriod4, __medCfg.MedicineFoodRouteKeywords4),
                                };
                                _pendingMedicineEatPlan = BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.MedicineEatDecisions.BuildPlan(
                                    __medRows,
                                    __slot => __medCd.GetLastEatTime(__slot),
                                    DateTime.UtcNow,
                                    isMultiplayer: __medCfg.MultiplayerEnabled,
                                    isConnected: MultiplayerCoordinator.IsConnected,
                                    currentRouteName: __medRouteName);
                                __tpFastSyncId = BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.MedicineEatDecisions
                                    .ResolveFastSyncIdForMedicine(__tpFastSyncId, _pendingMedicineEatPlan.ShouldEat);
                            }

                            if (MultiplayerCoordinator != null)
                            {
                                try
                                {
                                    await HandleTeleportWaypoint(waypoint, fastSyncId: __tpFastSyncId);
                                    teleportOrigin = prePosition;
                                }
                                catch (TaskCanceledException) { throw; }
                                catch (NormalEndException) { throw; }
                                catch (HandledException) { throw; }
                                catch (RetryException) { throw; }
                                catch (RetryNoCountException) { throw; }
                                catch (Exception tpEx)
                                {
                                    Logger.LogWarning("[联机] 传送失败，转为 RetryException 进入异常处理流程，原因: {Msg}", tpEx.Message);
                                    throw new RetryException($"传送失败：{tpEx.Message}");
                                }
                            }
                            else
                            {
                                try { await HandleTeleportWaypoint(waypoint); }
                                catch (TpPointNotActivate ex) when (Collection is { Started: false } && !ct.IsCancellationRequested)
                                {
                                    // 公版传送面板未打开时已退回地图外。仅在还没开始拾取时使用本段的有限重试。
                                    throw new RetryException($"团购传送点暂未确认：{ex.Message}");
                                }
                            }

                            // 标记同步点已到达（第一个传送点）
                            if (!_syncPointReached)
                            {
                                _syncPointReached = true;
                            }
                            
                            var perRouteHook = !_perRouteSwitchDone && PerRouteSwitchHook is { RouteHasSwitch: true }
                                ? PerRouteSwitchHook : null;
                            CombatScenes? recognizedTeam = null;
                            if (_lastWaypoint == null || waypoint.MapName != _lastWaypoint.MapName)
                            {
                                var previousTeam = perRouteHook == null ? null : RunnerContext.Instance.CachedCombatScenes;
                                if (!await ValidateGameWithTask(task, true) && Collection is not null)
                                    throw new InvalidOperationException("传送后未通过队伍校验，未开始采集");
                                // 强制识别失败时可能返回旧缓存，不能用来判定本次无需换角。
                                if (perRouteHook != null && !ReferenceEquals(previousTeam, _combatScenes))
                                    recognizedTeam = _combatScenes;
                            }
                            Collection?.Start(ct);

                            // 首次传送完成 → 核对并按需切角 → 再走下方 WaitForAllPlayers 上报到达。
                            if (perRouteHook != null)
                            {
                                _perRouteSwitchDone = true;   // 每线路一次性（实例级，R4.3）
                                // 换角色期间抑制后台拾取输入（滚轮/按F），避免在配队筛选界面误滚动元素图标
                                BetterGenshinImpact.GameTask.AutoHoeing.Services.TemplatePickupService.SuppressPickupInput = true;
                                // 换角色期间暂停 WorldStateMonitor 被踢出检测，避免选角界面 IsInMultiGame=false 被误判踢出（回主页/退出）
                                WorldStateMonitor?.BeginRoleSwitch();
                                try
                                {
                                    Logger.LogInformation("[联机][按线路切角色] 本线路首个传送点到达，核对角色后上报到达");
                                    await perRouteHook.SwitchAsync(recognizedTeam, ct);
                                }
                                catch (OperationCanceledException) { throw; }   // R4.5/R10 取消透传
                                catch (Exception perRouteEx)
                                {
                                    // R4.4/R10.5：切角色失败记警告后仍继续 → 下方 WaitForAllPlayers 仍会上报到达，
                                    // 避免该成员永不上报导致队友无限等待。
                                    Logger.LogWarning(perRouteEx, "[联机][按线路切角色] 切角色失败，继续上报到达避免队友空等");
                                }
                                finally
                                {
                                    WorldStateMonitor?.EndRoleSwitch();
                                    BetterGenshinImpact.GameTask.AutoHoeing.Services.TemplatePickupService.SuppressPickupInput = false;
                                }
                            }

                            // 按周期吃食物执行（multiplayer-hoeing-auto-eat-food-by-period，执行时机=传送同步点）：
                            // 传送完成 → 若本次需吃药 → 打开食物页依次吃各到期格 → 仅当食物页成功打开才对每格写全局 CD 时间戳 →
                            // 随后落到下方既有 WaitForAllPlayers 严格上报（抢报已在传送前抑制）。
                            // plan.ShouldEat==false 或单机（plan 恒 Empty）时整块短路，不吃药路径逐字节不变。
                            if (MultiplayerCoordinator != null && _pendingMedicineEatPlan.ShouldEat)
                            {
                                var __medSlots = _pendingMedicineEatPlan.FoodSlots;
                                // 吃药打开食物页期间抑制后台拾取输入（滚轮/按F 会滚动食物格）与异常检测输入（ESC/空格会关背包），
                                // 复用换人块同一静态标志（TemplatePickupService.SuppressPickupInput，AnomalyDetector 也查它）。
                                BetterGenshinImpact.GameTask.AutoHoeing.Services.TemplatePickupService.SuppressPickupInput = true;
                                WorldStateMonitor?.BeginMedicineEat();   // 吃药开背包 IsInMultiGame=false 属合法窗口，抑制被踢误判
                                try
                                {
                                    var __medExecutor = new BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.MedicineEatExecutor();
                                    var __medResult = await __medExecutor.EatFoodAsync(__medSlots, ct);
                                    if (__medResult.Opened)
                                    {
                                        var __medCd2 = TaskContext.Instance().Config.MedicineEatCdConfig;
                                        var __medNow = DateTime.UtcNow;
                                        foreach (var __medSlot in __medSlots) __medCd2.SetLastEatTime(__medSlot, __medNow);
                                        Logger.LogInformation("[按周期吃食物] 已吃 {N} 格食物并更新 CD 时间戳", __medSlots.Count);

                                        // 恢复药格（需选角、不支持）→ 本次运行把对应配置行周期置 0，后续不再吃该格（仅改运行时 EffectiveConfig，不落盘）。
                                        if (__medResult.RecoverySlots.Count > 0)
                                        {
                                            var __medCfgRt = MultiplayerCoordinator.EffectiveConfig;
                                            foreach (var __recSlot in __medResult.RecoverySlots)
                                            {
                                                if (__medCfgRt.MedicineFoodSlot1 == __recSlot) __medCfgRt.MedicineFoodPeriod1 = 0;
                                                if (__medCfgRt.MedicineFoodSlot2 == __recSlot) __medCfgRt.MedicineFoodPeriod2 = 0;
                                                if (__medCfgRt.MedicineFoodSlot3 == __recSlot) __medCfgRt.MedicineFoodPeriod3 = 0;
                                                if (__medCfgRt.MedicineFoodSlot4 == __recSlot) __medCfgRt.MedicineFoodPeriod4 = 0;
                                            }
                                            Logger.LogInformation("[按周期吃食物] {N} 个恢复药格已在本次运行内停用（周期置0）", __medResult.RecoverySlots.Count);
                                        }
                                    }
                                    else
                                    {
                                        Logger.LogWarning("[按周期吃食物] 食物页未成功打开，本次不更新 CD，下个传送点自然重试");
                                    }
                                }
                                catch (OperationCanceledException) { throw; } // 取消透传
                                catch (Exception __medEx)
                                {
                                    // 可恢复：吃药失败不应中断锄地主流程，也不写 CD；落到下方严格上报避免队友空等
                                    Logger.LogWarning(__medEx, "[按周期吃食物] 执行异常，跳过本次吃药，继续上报同步点");
                                }
                                finally
                                {
                                    BetterGenshinImpact.GameTask.AutoHoeing.Services.TemplatePickupService.SuppressPickupInput = false; // 复位抑制（与换人块一致）
                                    WorldStateMonitor?.EndMedicineEat();
                                    _pendingMedicineEatPlan = BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.MedicineEatPlan.Empty; // 清标记
                                }
                            }

                            await CheckMultiplayerBoundaryAsync();
                            // 联机模式：传送完成后检查是否需要同步等待
                            // 异常等待点：强制等待，不依赖 SyncAtEveryTeleport 配置
                            // 正常同步点：按配置决定是否等待
                            if (MultiplayerCoordinator != null)
                            {
                                if (CooperativeContext?.IsReplay != true && string.IsNullOrEmpty(RerunSyncIdSuffix))
                                    await MultiplayerCoordinator.ConfirmFightSkipArrivalAsync(ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1), ct);
                                // 异常恢复后，在同步点等待前上报 Normal（恢复参与全员判定）
                                if (_needReportNormalBeforeSync)
                                {
                                    _needReportNormalBeforeSync = false;
                                    Logger.LogInformation("[联机] 异常恢复：在同步点前上报 Normal，恢复全员等待判定");
                                    try { await MultiplayerCoordinator.ReportMemberStatusAsync(MemberStatus.Normal, ct: ct); } catch { }
                                }

                                // 优先检查服务端指令的等待点（multiplayer-abnormal-wait-coordination）
                                if (CooperativeContext?.IsReplay != true && MultiplayerCoordinator.HasPendingWaitPoint)
                                {
                                    var pendingPoint = MultiplayerCoordinator.GetPendingWaitPoint();
                                    if (pendingPoint != null && pendingPoint.IsForced)
                                    {
                                        var progress = ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1);
                                        Logger.LogInformation("[联机] 传送完成，检测到服务端指令的统一等待点 {SyncId}，强制等待", pendingPoint.SyncPointId);
                                        _ = await WaitForPathSyncAsync(MultiplayerCoordinator, pendingPoint.SyncPointId, progress, ct);
                                        Logger.LogInformation("[联机] 服务端指令等待点同步完成，继续前进，syncId={SyncId}", pendingPoint.SyncPointId);
                                        MultiplayerCoordinator.ClearPendingWaitPoint();
                                    }
                                }
                                else
                                {
                                    var tpMapKey = CurWaypoints.Item1 * 10000 + CurWaypoint.Item1;
                                    if (_syncPointMap.TryGetValue(tpMapKey, out var tpSyncId) && tpSyncId != null)
                                    {
                                        var tpProgress = ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1);
                                        // 检查是否是异常等待点
                                        bool isAbnormalWaitingPoint = CooperativeContext?.IsReplay != true
                                             && MultiplayerCoordinator.IsAbnormalWaitingAtPoint(tpSyncId);
                                        
                                        // 异常等待点：强制同步等待
                                        if (isAbnormalWaitingPoint)
                                        {
                                            Logger.LogInformation("[联机] 传送完成，进入异常等待点 {SyncId}，强制等待，进度={P}", tpSyncId, tpProgress);
                                            _ = await WaitForPathSyncAsync(MultiplayerCoordinator, tpSyncId, tpProgress, ct);
                                            Logger.LogInformation("[联机] 异常等待点同步完成，继续前进，syncId={SyncId}", tpSyncId);
                                        }
                                        // 正常同步点：统一等待（传送必等待默认启用）
                                        else
                                        {
                                            // === 卡死保护重跑：跳过段起点同步等待（multiplayer-hoeing-post-teleport-stuck-protection）===
                                            // 卡死保护命中后重跑本段，本机再次走到段起点传送同步点；队友已前进到更远同步点，
                                            // 本机重跑不该再死等该传送点。仅跳过本次等待，消费即复位；段内其他同步点照常。
                                            // 不调用 WaitForAllPlayers，因此不会 _protectionConsumed=0 重置保护窗口（机会已消费，
                                            // 重跑期间 _protectionSegmentId 仍匹配、_protectionConsumed==1，不会再次获得保护，符合需求 2.7 一次性）。
                                            // 不进入落后追赶判定（避免本机重跑因落后触发 LaggingCatchUpSkipException 跳段）。
                                            if (_skipSegmentStartSyncWaitOnStuckRetry)
                                            {
                                                _skipSegmentStartSyncWaitOnStuckRetry = false;   // 消费即复位
                                                Logger.LogInformation("[联机] 卡死保护重跑：跳过段起点传送同步点 {SyncId} 的 WaitForAllPlayers（队友已前进），直接继续", tpSyncId);
                                                // 不 WaitForAllPlayers、不落后追赶判定、不建立/重置保护窗口，直接继续跑本段
                                            }
                                            else
                                            {
                                            // === 落后追赶判定（hoeing-multiplayer-lagging-member-catchup spec / 关键问题 1 + BUG-C/D/E）===
                                            // 仅此处（段起点传送点正常同步块=段边界）插入；集合点/异常点/强制点均不插入（BUG-E）。
                                            // 两项本地标志守卫：异常恢复未占用 SkipToNextSegment、本轮无待收尾跳段（关键问题 4）。
                                            // mySeg 用本地实时 ComputeProgress（不读缓存）。判定纯同步读内存、不引入不可取消阻塞。
                                            //
                                            if (CooperativeContext?.IsReplay != true && !SkipToNextSegment && !_needReportNormalBeforeSync)
                                            {
                                                long mySeg = ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1);
                                                if (MultiplayerCoordinator.TryGetLaggingCatchUpDecision(mySeg))
                                                {
                                                    // ① fire-and-forget 上报本段进度（推进服务端 CurrentProgress，避免 BUG-C 大部队空等）
                                                    await MultiplayerCoordinator.FastReportAsync(tpSyncId, tpProgress, ct);
                                                    // ② 抛 LaggingCatchUpSkipException 跳出 try 路点循环，由 catch(RetryException) 最前面的
                                                    //    非异常跳段分支处理（置 SkipToNextSegment + break）。不用 continue/裸 break/throw 普通 RetryException（BUG-D）。
                                                    Logger.LogWarning("[落后追赶] 段同步点 {SyncId} 判定落后，已 fire-and-forget 上报本段进度，抛 LaggingCatchUpSkipException 跳段，mySeg={My}", tpSyncId, mySeg);
                                                    throw new LaggingCatchUpSkipException("[落后追赶] 段级落后，跳段追赶");
                                                }
                                            }

                                            Logger.LogInformation("[联机] 传送完成，等待所有玩家同步，syncId={SyncId}, 进度={P}", tpSyncId, tpProgress);
                                            bool waitCompleted;
                                             if (CooperativeContext?.IsReplay == true)
                                             {
                                                 await CooperativeContext.WaitAsync(tpSyncId, ct);
                                                 waitCompleted = true;
                                             }
                                             else
                                             {
                                                 waitCompleted = await WaitForPathSyncAsync(MultiplayerCoordinator, tpSyncId, tpProgress, ct);
                                             }
                                            if (waitCompleted)
                                            {
                                                // 仅当确认匹配 AllArrived 被严格等待消费后记录完成时间并建立窗口。
                                                // 窗口起点 = 严格等待完成时刻（不是 loading/FastSync 时刻）。
                                                // 此块位于 waypoint.Type == WaypointType.Teleport.Code 分支内（明确传送同步点）。
                                                _protectionSegmentId = CurWaypoints.Item1;
                                                _protectionSyncPointId = tpSyncId;
                                                _protectionCompletedAtUtc = DateTime.UtcNow;
                                                _protectionConsumed = 0;
                                                Logger.LogInformation("[联机] 传送同步完成，建立传送后复苏保护窗口，syncId={SyncId}, segmentId={Segment}, completionTime={CompletionTime:O}",
                                                    tpSyncId, _protectionSegmentId, _protectionCompletedAtUtc);
                                            }
                                            else
                                            {
                                                Logger.LogInformation("[联机] 传送同步完成（未确认匹配 AllArrived，不建立保护窗口），继续前进，syncId={SyncId}", tpSyncId);
                                            }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        else
                        {
                            try
                            {
                                var orientationOrigin = TakeTeleportOrientationOrigin(ref teleportOrigin, waypoint);
                                await BeforeMoveToTarget(waypoint);

                                // Path不用走得很近，Target需要接近，但都需要先移动到对应位置
                                if (waypoint.Type == WaypointType.Orientation.Code)
                                {
                                    if (await TryPassContinuousOrientationAsync(waypoint, nextWaypoint,
                                            __fastSyncId == null && !CanUseWaypointPickup(waypoint) && !moveBeforeMainAvatarConfirmation))
                                    {
                                        last2Waypoints = false;
                                    }
                                    // 方位点，只需要朝向&& !(waypoint.Type == "orientation" && _lastWaypoint?.Action == ActionEnum.Fight.Code)
                                    // 考虑到方位点大概率是作为执行action的最后一个点，所以放在此处处理，不和传送点一样单独处理
                                    else if ((_lastWaypoint?.Action == ActionEnum.Fight.Code || last2Waypoints) && nextDdistance < 20  && waypoint.Misidentification.HandlingMode != "mapRecognition")//&& nextWaypoint == null
                                    {
                                        last2Waypoints = true;
                                        // Logger.LogWarning("战斗后节点较近！！-1");
                                    }
                                    else
                                    {
                                        last2Waypoints = false;
                                        // Logger.LogWarning("战斗后节点较近！！-1222");
                                        await FaceTo(waypoint, orientationOrigin);
                                    }
                                    // await FaceTo(waypoint);
                                }
                                else if (waypoint.Type == WaypointType.ActionOnly.Code)
                                {
                                    Logger.LogInformation("执行 {t}","ActionOnly");
                                    // 找到当前出战角色
                                     using var ra = CaptureToRectArea();
                                     for (int k = 1; k <= 4; k++)
                                     {
                                         var avatar = _combatScenes?.SelectAvatar(k);
                                         if (avatar != null && avatar.IsActive(ra))
                                         {
                                             Logger.LogInformation("当前出战角色 {t}",avatar.Name);
                                             if (!string.IsNullOrEmpty(waypoint.ActionParams))
                                             {
                                                 // waypoint.ActionParams = avatar.Name + " " + waypoint.ActionParams;
                                             }
                                             break;
                                         }
                                     }
                                }
                                else if (waypoint.Action != ActionEnum.UpDownGrabLeaf.Code)
                                {
                                    // Logger.LogWarning("测试44：{t}",nextDdistance);
                                    if (!relocalizeAfterFailure && !(ContinuousTeapot && ProtectTeapotFooting) &&
                                        (_lastWaypoint?.Action == ActionEnum.Fight.Code || last2Waypoints) && nextDdistance < 20 &&
                                        nextWaypoint == null && waypoint.Misidentification.HandlingMode != "mapRecognition")
                                    {
                                        last2Waypoints = true;
                                        // Logger.LogWarning("战斗后节点较近111！！-2");
                                    }
                                    else
                                    {
                                        // Logger.LogWarning("战斗后节点较近222！！-2");
                                        last2Waypoints = false;
                                        await MoveToCore(observePickupPosition, waypoint, true, task, nextWaypoint, nextDdistance,
                                            fastSyncId: __nextPendingSyncId, fastSyncWaypoint: __nextPendingSyncWaypoint,
                                            moveBeforeMainAvatarConfirmation: moveBeforeMainAvatarConfirmation,
                                            allowContinuousForwardHandoff: __fastSyncId == null && !CanUseWaypointPickup(waypoint) && !moveBeforeMainAvatarConfirmation,
                                            continuousMovementTarget: continuousTarget, relocalizeAtEntry: relocalizeAfterFailure,
                                            approachPickup: pickupWindow.GetForPoint(waypointIndex, out _));
                                        relocalizeAfterFailure = false;
                                    }
                                }

                                await BeforeMoveCloseToTarget(waypoint);

                                if (IsTargetPoint(waypoint))
                                {
                                    var arrivedAtTarget = await MoveCloseToCore(observePickupPosition, waypoint,
                                        fastSyncId: __nextPendingSyncId, fastSyncWaypoint: __nextPendingSyncWaypoint,
                                        arrivalPickup: PartyConfig.EnablePickupTargetCount ? pickupWindow.GetForArrival(waypointIndex) : null);
                                    pickupStop?.Arrive(waypointIndex, arrivedAtTarget);
                                    if (!arrivedAtTarget)
                                    {
                                        Collection?.MarkIncomplete(waypointIndex, "未确认抵达调查点");
                                        if (ContinuousTeapot && ProtectTeapotFooting && ContinuousTravelDecisions.GroundMove(waypoint.MoveMode))
                                        {
                                            ct.ThrowIfCancellationRequested();
                                            if (SoloTravelPoint) throw new TravelPointFailure("未确认抵达精确目标");
                                            throw new RetryException("连续赶路未确认抵达精确目标，停止本点动作");
                                        }
                                    }
                                }
                            }
                            catch (TravelPointFailure failure) when (SoloTravelPoint)
                            {
                                await ContinueAfterTravelFailureAsync(failure);
                                continue;
                            }

                            if (recoverAtArrival)
                            {
                                await RecoverWhenLowHp(waypoint, PartyConfig.RedBloodSwitchOnly);
                                if (waypoint.Action == ActionEnum.Fight.Code && _combatScenes?.GetAvatars().Count > 1 &&
                                    await SurvivalAvatarSwitchService.IsStillLowHpAsync(ct, SurvivalPixelScene.NearFight, sampleIntervalMs: 50))
                                {
                                    ct.ThrowIfCancellationRequested();
                                    await SurvivalAvatarSwitchService.SwitchAwayFromLowHpAsync(_combatScenes, PartyConfig,
                                        index => SwitchAvatar(index));
                                }
                            }
                            await CheckMultiplayerBoundaryAsync();
                            if (MultiplayerCoordinator != null && CooperativeContext?.IsReplay != true && string.IsNullOrEmpty(RerunSyncIdSuffix)
                                && IsTargetPoint(waypoint))
                                await MultiplayerCoordinator.ConfirmFightSkipArrivalAsync(ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1), ct);
                            // 补捡途中达标也让导航正常收尾；此时还没发送补捡动作的按键。
                            if (pickupWindow.FinishDeparture(waypointIndex) is { } departureResume
                                && CanUseWaypointPickup(waypoints[waypointIndex - 1]))
                            {
                                ReleaseContinuousForwardHandoff();
                                ct.ThrowIfCancellationRequested();
                                Logger.LogInformation("【拾取达标】{Route} · JSON 第 {Point} 点离点后达标，跳过当前补捡动作和后续 {Count} 个补捡点",
                                    pickupRouteName, pickupSegmentOffset + waypointIndex, departureResume - waypointIndex - 1);
                                _lastWaypoint = waypoint;
                                pickupJumpFrom = waypoint;
                                waypointIndex = departureResume - 1;
                                continue;
                            }

                            // === 形式集合等待块（fastsync-preclaim-fires-after-rendezvous-fix / OQ-1=方案甲）===
                            // 挪动后位置：MoveTo/MoveCloseTo（走向集合点）之后、Action 块之前。
                            // 守卫保持 waypoint.Type != Teleport（此分支本就是非传送），__fastSyncId 复用顶部反查。
                            // 语义：玩家已走到集合点（途中 MoveTo 对 fastSyncWaypoint 的抢报先行）→ 在此等全员
                            //       → 再执行本 waypoint 的 Action。形式等待原样保留（仍阻塞等全员，不删不改成非阻塞）。
                            if (MultiplayerCoordinator != null && __fastSyncId != null)
                            {
                                ReleaseContinuousForwardHandoff();
                                await DrainContinuousForwardCleanupAsync();
                                var progress = ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1);
                                Logger.LogInformation("[联机] 到达集合点，等待所有玩家，syncId={SyncId}, 进度={Progress}", __fastSyncId, progress);
                                if (CooperativeContext?.IsReplay == true)
                                    await CooperativeContext.WaitAsync(__fastSyncId, ct);
                                else
                                    _ = await WaitForPathSyncAsync(MultiplayerCoordinator, __fastSyncId, progress, ct);
                                Logger.LogInformation("[联机] 集合完成，继续前进，syncId={SyncId}", __fastSyncId);
                            }

                            await CheckMultiplayerBoundaryAsync();
                            if (CanUseWaypointPickup(waypoint) && pickupWindow.ActivateForPoint(waypointIndex))
                                Logger.LogInformation("【拾取达标】{Point} 已按原路线到点，开始计数（不追加靠近或等待）", pickupPointLabel);

                            var nodePickup = pickupWindow.GetForPoint(waypointIndex, out var nodePlannedResume);
                            if (nodePickup != null)
                            {
                                ReleaseContinuousForwardHandoff();
                                await DrainContinuousForwardCleanupAsync();
                            }
                            var nodeDepartureResume = nodePickup == null ? null
                                : PickupWaypointSkipDecisions.GetDepartureResumeIndex(waypoints, waypointIndex, nodePlannedResume);
                            async Task RunAfterWaypointAction()
                            {
                                ReleaseContinuousForwardHandoff();
                                await DrainContinuousForwardCleanupAsync();
                                bool changesSkills = waypoint.Action == ActionEnum.Fight.Code || waypoint.Action == ActionEnum.CombatScript.Code;
                                if (changesSkills) _teapotRelay?.CdProbe.Invalidate();
                                try
                                {
                                    pickupResumeIndex = await AfterMoveToTarget(waypoint, nextWaypoint,
                                        nodePickup, nodePlannedResume, pickupPointLabel, nodeDepartureResume.HasValue, pickupStop);
                                }
                                finally
                                {
                                    if (changesSkills) InvalidateTeapotTravel();
                                }
                                if (!pickupResumeIndex.HasValue && nodeDepartureResume is { } departure)
                                    pickupWindow.BeginDeparture(waypointIndex, departure);
                            }

                            using var nodeCancellation = nodePickup == null ? null
                                : CancellationTokenSource.CreateLinkedTokenSource(ct, nodePickup.ReachedToken);
                            // 策略执行器已有相同的输入所有权作用域，其余动作在节点边界统一接入。
                            using var nodeInputs = nodeCancellation != null && waypoint.Action != ActionEnum.CombatScript.Code
                                ? InputHub.BeginOperation(nodeCancellation.Token) : null;
                            try
                            {
                                nodeCancellation?.Token.ThrowIfCancellationRequested();
                                //skipOtherOperations如果重试，则跳过相关操作，
                                if ((!string.IsNullOrEmpty(waypoint.Action) && !_skipOtherOperations) ||
                                    waypoint.Action == ActionEnum.CombatScript.Code)
                                {
                                    if (waypoint.Action == ActionEnum.Fight.Code)
                                    {
                                        await FinishFightRevivalHandoffAsync(checkFrame: true);
                                        var cooperativePoint = CooperativeContext?.GetFightPointId(CurWaypoints.Item1, CurWaypoint.Item1);
                                        if (SettleFightRevivalAsync != null)
                                            _fightRevivalPoint = new FightRevivalPoint(CurWaypoints.Item1, CurWaypoint.Item1, cooperativePoint);
                                        if (cooperativePoint != null && CooperativeContext!.ShouldSkipFight(cooperativePoint))
                                        {
                                            CooperativeContext.MarkIncomplete("Fight skipped after arrival: " + cooperativePoint);
                                            _lastWaypoint = waypoint;
                                            continue;
                                        }

                                        // === 联机 v3：同伴复苏战斗点级跳过（hoeing-multiplayer-route-retry-mode §9 改动 B）===
                                        // 收到同伴复苏广播且当前走到复苏战斗点时，直接跳过本战斗点（不进战斗、不战后拾取）。
                                        // 仅联机 retry-route 场景非 -1；单机 MultiplayerCoordinator == null 短路，逐字节零感知。
                                        if (CooperativeContext == null && MultiplayerCoordinator != null && SkipRevivalFightPointId != -1)
                                        {
                                            var curFp = CurWaypoints.Item1 * 10000 + CurWaypoint.Item1;
                                            if (FightPointSkipDecisions.IsMatch(SkipRevivalFightPointId, curFp))
                                            {
                                                Logger.LogWarning("[联机][重试模式] 跳过复苏战斗点: fp={Fp}", curFp);
                                                SkipRevivalFightPointId = -1;      // 消费一次
                                                continue;                           // 不进战斗，跳过本战斗点及战后动作，走向下一 waypoint
                                            }
                                        }

                                        // === 基于经验判断停止锄地：战斗节点起点创建经验检测器（multiplayer-hoeing-exp-cap-stop）===
                                        // 创建前先释放上一节点残留实例（重试/异常路径泄漏兜底），保证至多一个存活。
                                        // 检测窗口覆盖：战斗 + 战后回点 + 万叶聚物/拾取，直到 _lastWaypoint 赋值处消费。
                                        if (MultiplayerCoordinator?.IsExpCapStopEnabled == true)
                                        {
                                            _expCapDetector?.Dispose();
                                            _expCapDetector = null;
                                            if (MultiplayerCoordinator.ExpCapDetectAllExp)
                                            {
                                                // 检测所有经验（精英+小怪）：复用好感任务 exp.png 通用模板
                                                _expCapDetector = new BetterGenshinImpact.GameTask.AutoFight.AllExpDetector(ct);
                                                _expCapDetector.Start();
                                            }
                                            else
                                            {
                                                // 仅检测精英经验（57/58/60 数字模板）：复用自动战斗 ExperienceDetector
                                                var expSysInfo = TaskContext.Instance().SystemInfo;
                                                var expCaptureRect = expSysInfo.ScaleMax1080PCaptureRect;
                                                var expAssets = AutoFightAssets.Get(expCaptureRect.Width, expCaptureRect.Height);
                                                var expRos = expAssets.InitializeRecognitionObjects();
                                                if (expRos.Count > 0)
                                                {
                                                    _expCapDetector = new BetterGenshinImpact.GameTask.AutoFight.ExperienceDetector(expRos, ct);
                                                    _expCapDetector.Start();
                                                }
                                            }
                                        }

                                        AutoFightTask.FightWaypoint = waypoint;
                                        PathingConditionConfig.CombatScenesGoBackUp = _combatScenes;//把地图追踪的战斗CD等同步给战斗节点

                                        bool continuousEntry = ContinuousTeapot && ProtectTeapotFooting && ContinuousGroundRoute.IsFight(waypoint);
                                        var plunge = Task.Run( () =>{
                                            if (continuousEntry) ct.ThrowIfCancellationRequested();
                                            using var screen2 = CaptureToRectArea();
                                            if ((_lastWaypoint?.Action != MoveModeEnum.Fly.Code && Bv.GetMotionStatus(screen2) == MotionStatus.Fly) ||
                                                    screen2.SrcMat.At<Vec3b>(1028, 1584).Item0 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item1 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item2 == 255)
                                            {
                                                if (continuousEntry) ct.ThrowIfCancellationRequested();
                                                Logger.LogWarning("战斗状态下落攻击");
                                                InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                            }
                                        });
                                        if (continuousEntry) await plunge;

                                    }
                                    else
                                    {
                                        AutoFightTask.FightEndFlag = true;
                                        AutoFightTask.FightWaypoint = null;
                                    }
                                    // 执行 action11

                                    //如果上一节点和当前节点坐标一致，不执行action以避免卡死
                                    // 联机模式：战斗节点上报 Fighting 状态（需求 4）
                                    if (waypoint.Action == ActionEnum.Fight.Code && MultiplayerCoordinator != null)
                                    {
                                        var context = CooperativeContext;
                                        var coordinator = MultiplayerCoordinator;
                                        var fightProgress = ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1);
                                        var fightPointId = context?.GetFightPointId(CurWaypoints.Item1, CurWaypoint.Item1)
                                            ?? context?.BuildFightKey(CurWaypoints.Item1, CurWaypoint.Item1) ?? "";
                                        var replayFight = context?.IsReplay == true || !string.IsNullOrEmpty(RerunSyncIdSuffix);
                                        var fightScope = new CooperativeFightScope(fightPointId,
                                            () => context?.ShouldSkipFight(fightPointId) == true
                                                || coordinator.ShouldInterruptFightForSkip(fightProgress, replayFight), ct, cooperativeCleanup: context != null);
                                        _activeCooperativeFightKey = context?.BuildFightKey(CurWaypoints.Item1, CurWaypoint.Item1);
                                        ActiveCooperativeFight = fightScope;
                                        try
                                        {
                                            await coordinator.ReportFightingStatusAsync(true, ct);
                                            await RunMultiplayerActionAsync(MultiplayerCoordinator, CooperativeContext?.IsReplay == true,
                                                RunAfterWaypointAction, ct);
                                            cooperativeFightInterrupted = fightScope.CheckStop();
                                            if (!cooperativeFightInterrupted && _multiplayerRevivalDetected == 0 && !ct.IsCancellationRequested)
                                                context?.CompleteFight(fightScope.PointId);
                                        }
                                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && fightScope.IsInterrupted)
                                        {
                                            cooperativeFightInterrupted = true;
                                        }
                                        finally
                                        {
                                            await fightScope.StopMonitoringAsync();
                                            cooperativeFightInterrupted |= fightScope.IsInterrupted;
                                            if (cooperativeFightInterrupted) context?.MarkIncomplete("Fight interrupted: " + fightScope.PointId);
                                            ActiveCooperativeFight = null;
                                            _activeCooperativeFightKey = null;
                                            fightScope.Dispose();
                                            // 无论战斗正常结束还是超时（AutoFightTask 内部处理），都清除 Fighting 状态
                                            if (!ct.IsCancellationRequested)
                                                await MultiplayerCoordinator.ReportFightingStatusAsync(false, ct);
                                        }
                                    }
                                    else
                                    {
                                        await RunMultiplayerActionAsync(MultiplayerCoordinator, CooperativeContext?.IsReplay == true,
                                            RunAfterWaypointAction, ct);
                                    }

                                    if (waypoint.Action == ActionEnum.Fight.Code)
                                    {
                                        if (PathingConditionConfig.CombatScenesGoBackUp is not null)
                                        {
                                            if (PathingConditionConfig.CombatScenesGoBackUp.Avatars.Select(avatar => avatar.Name).ToArray()
                                                .SequenceEqual(_combatScenes.Avatars.Select(a => a.Name).ToArray()))
                                            {
                                                Logger.LogInformation("地图追踪：继承自动战斗队伍Cd信息...");
                                                _combatScenes = PathingConditionConfig.CombatScenesGoBackUp;
                                                // foreach (var avatar in _combatScenes.GetAvatars())
                                                // {
                                                //     Logger.LogInformation("队伍角色 {Name} 当前剩余E技能CD：{Cd} 秒",
                                                //         avatar.Name,
                                                //         Math.Round(avatar.GetSkillCdSeconds(), 2));
                                                // }
                                            }
                                        }
                                        // === 联机模式：战斗中触发复苏的统一处理 ===
                                        // 优先级：先消费复苏信号 → 去神像 → 抛 RetryException 跳到下一段汇合
                                        // 设计参考 design.md §3 / bugfix.md 2.1 / 2.2 / 2.9
                                        // 钩子放在最开头：先于其他重置（MainAvatarIndex / AutoEatCount / CombatScenesGoBackUp），
                                        // 避免无谓重置后又抛异常
                                        await RecoverFightRevivalAsync();

                                        // === 集体卡死跳段消费点 3（multiplayer-mutual-wait-collective-skip §8.7 / OQ-6 A）===
                                        // 战斗结束后消费集体跳段信号位，与上面复苏信号消费点完全独立。
                                        await HandleCollectiveSkipAsync(MultiplayerCoordinator, CooperativeContext?.IsReplay == true,
                                            ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1), async request =>
                                            {
                                                Logger.LogWarning("[联机] 战斗结束收到集体跳段请求，skipId={SkipId}, target={Target}，前往七天神像回血",
                                                    request.SkipId, request.TargetProgress);
                                                await TpStatueOfTheSeven(requireLoadingScreen: true);
                                            }, ct);

                                        if(!string.IsNullOrEmpty(PartyConfig.MainAvatarIndex)) PartyConfig.MainAvatarIndex = PathingConditionConfig.InitialMainAvatarIndex;
                                        // fix-kazuha-collect-layer1-dead-code：清空前把战斗快照副本交给聚物协调器，
                                        // 修活三层取队第 1 层（零识别兜底）。共享字段清空时机不变，单机/非联机路径零感知。
                                        MultiplayerCoordinator?.KazuhaCollectSync?.CaptureCombatSnapshot(PathingConditionConfig.CombatScenesGoBackUp);
                                        PathingConditionConfig.CombatScenesGoBackUp = null;
                                        ResetRecoveryStateForNewAttempt();

                                        // 联机模式：战斗完成后走回战斗点集合
                                        if (MultiplayerCoordinator != null)
                                        {
                                            // 读 KazuhaCollectSync.IsConfigEnabled（持有 AutoHoeingTask 拷贝/覆盖后的 _config），
                                            // 不能读 TaskContext.Instance().Config.AutoHoeingConfig（全局）：
                                            // 配置组（ScriptGroup）启动时 AutoHoeingTask 在深拷贝上应用 ApplySettingsOverride，
                                            // 全局未被覆盖；若读全局会导致"配置组开了万叶聚物但 PathExecutor 跳过聚物分支"。
                                            // 此处用 IsConfigEnabled（仅判配置）而非 IsEnabled（含 IsConnected）：
                                            // SignalR 临时断开时仍进 WaitAtFightPointAsync，由其内部走兜底 Delay，
                                            // 与原代码 if (config.EnableKazuhaSync) 行为对齐。
                                            //
                                            // 同战斗点连战跳过：当前是 Fight ∧ nextWaypoint 也是 Fight ∧ 两点距离 < 10.0 时
                                            // 跳过整个聚物流程（路线由房主同步，所有客户端 nextWaypoint 一致，决策必然全员对齐，
                                            // 不会出现万叶等其他玩家、其他玩家在等万叶的死锁）。
                                            // 两战斗点距离 ≥ 10.0 时视为独立战斗点，仍正常聚物。
                                            // 详见 PathExecutorDecisions.ShouldSkipKazuhaCollectWhenNextIsFight。
                                            var distanceToNext = nextWaypoint == null
                                                ? double.PositiveInfinity
                                                : Navigation.GetDistance(waypoint, new Point2f((float)nextWaypoint.X, (float)nextWaypoint.Y));
                                            var skipForNextFight = PathExecutorDecisions.ShouldSkipKazuhaCollectWhenNextIsFight(
                                                waypoint.Action, nextWaypoint?.Action, distanceToNext, 10.0, ActionEnum.Fight.Code);
                                            if (MultiplayerCoordinator.KazuhaCollectSync?.IsConfigEnabled == true && !skipForNextFight)
                                            {
                                                Logger.LogInformation("[联机] 战斗完成，走回战斗点集合");
                                                waypoint.Type =  WaypointType.Target.Code;

                                                // kazuha-collect-synckey-rerun-isolation：把本轮重跑后缀同步给协调器，
                                                // 保证万叶侧广播 syncKey 与下方成员侧等待 syncKey 携带相同 _rerun_r{N} 后缀。
                                                // 覆盖 __coordTrusted==false 的路径（该路径跳过下方赋值但仍会进 WaitAtFightPointAsync）。
                                                MultiplayerCoordinator.KazuhaCollectSync.RerunSyncIdSuffix = RerunSyncIdSuffix;

                                                // 万叶切人前需等复核。其他成员直接回点，随定位帧检查下车。
                                                bool isKazuha = MultiplayerCoordinator.KazuhaCollectSync.IsCurrentPlayerKazuha;
                                                if (isKazuha && !KazuhaCollectSyncDecisions.ShouldRunBackgroundPreparation(
                                                        MultiplayerCoordinator.KazuhaCollectSync.IsEnabled,
                                                        isKazuha,
                                                        RunnerContext.Instance.HasCombatScenesCached))
                                                {
                                                    await PostFightMavuikaDismount.CheckAsync(_combatScenes, ct);
                                                }

                                                // 战后聚物：战斗点仅作搜索种子，测距、粗接近、两段精接近共享已验证锚点。
                                                var __hoeingCfg = EffectiveHoeingConfig;
                                                var __returnPosition = TrustedMiniMapPosition.ForReturn(waypoint,
                                                    __hoeingCfg.KazuhaReturnAbnormalCoordThreshold, isPostFightReturn: true);
                                                if (!isKazuha)
                                                {
                                                    var review = PostFightMavuikaDismount.CreateReturnReview(_combatScenes, ct);
                                                    if (review != null)
                                                        __returnPosition.ReviewDismount = frame =>
                                                            !MultiplayerCoordinator.KazuhaCollectSync.IsCurrentPlayerKazuha && review(frame);
                                                }
                                                var returnBudgetSeconds = MultiplayerCoordinator.EffectiveConfig?.KazuhaSyncTimeoutSeconds;
                                                var prepTask = MultiplayerCoordinator.KazuhaCollectSync.BeginPreparationAsync(ct);
                                                var currentPos = await __returnPosition.ReadWithRetryAsync(() => CaptureToRectArea(),
                                                    int.MaxValue, __hoeingCfg.KazuhaReturnPreDistanceZeroRetryTimeoutMs, ct);
                                                var returnClock = Stopwatch.StartNew();
                                                bool __coordTrusted = currentPos != default;
                                                if (__coordTrusted && PathExecutorDecisions.ShouldPreMoveTo(Navigation.GetDistance(waypoint, currentPos), 4.0))
                                                {
                                                    Logger.LogInformation("[联机] 距战斗点 {Dist:F1} > 4.0，先 MoveTo 粗接近", Navigation.GetDistance(waypoint, currentPos));
                                                    waypoint.MoveMode = MoveModeEnum.Walk.Code;
                                                    await MoveToCore(null, waypoint, isGetOut: false, task: null, nextWaypoint: null,
                                                        nextDistance: null, retryDis: 4, isPoint: false, escapeClimbOnReturn: true,
                                                        returnMoveBudgetSeconds: returnBudgetSeconds,
                                                        trustedPosition: __returnPosition);
                                                }
                                                if (!__coordTrusted)
                                                    Logger.LogWarning("[联机] 战后聚物预定位未恢复，精接近阶段重新确认，失败则交聚物同步兜底");

                                                // 第一段只需回到战斗点 2.0 以内；收到广播后再按到聚物点的实时距离调整步长。
                                                // multiplayer-kazuha-collect-point-broadcast: 非万叶玩家"等聚物点广播"与第一段并行。
                                                // ...（守卫四重 + 5s 超时见原注释）
                                                // 预定位为零仍保留原精接近兜底；每一步都须重新得到可信坐标才能移动。
                                                bool __returnArrived = false;
                                                {
                                                    var ks = MultiplayerCoordinator.KazuhaCollectSync;
                                                    // kazuha-collect-synckey-rerun-isolation：与协调器侧同源追加 RerunSyncIdSuffix，
                                                    // 重跑期间不与上一轮缓存的聚物点匹配（旧缓存 key 无后缀 → 自然失配）。
                                                    var collectPointSyncKey = waypoint == null
                                                        ? KazuhaSyncKeyBuilder.BuildSyncKey(MultiplayerCoordinator.CurrentRouteIndex, 0, 0, RerunSyncIdSuffix)
                                                        : KazuhaSyncKeyBuilder.BuildSyncKey(MultiplayerCoordinator.CurrentRouteIndex, waypoint.X, waypoint.Y, RerunSyncIdSuffix);
                                                    Task<bool>? collectPointWaitTask = null;
                                                    if (ks != null && !ks.IsCurrentPlayerKazuha && !__returnPosition.RecoveryExhausted)
                                                    {
                                                        collectPointWaitTask = ks.TryWaitForCollectPointAsync(collectPointSyncKey, timeoutMs: 5000, ct);
                                                    }

                                                    if (!__returnPosition.RecoveryExhausted)
                                                        __returnArrived = await MoveCloseToCore(null, waypoint, closeDistance: 2.0, tailDelayMs: 0, maxSteps: 5, escapeClimbOnReturn: true, trustedPosition: __returnPosition);

                                                    // 第一段走完，await 后台 wait task 看是否拿到广播 → 拿到则二段精接近聚物点。
                                                    // 超时未到 → 退化到第二段精接近"战斗点"（与原 spec closeDistance:1.0 单段路径等价的体验）。
                                                    // 任意失败：catch + LogWarning，不让二段失败传播到主流程，继续 WaitAtFightPointAsync 兜底。
                                                    try
                                                    {
                                                        if (ks != null && !ks.IsCurrentPlayerKazuha && collectPointWaitTask != null && !__returnPosition.RecoveryExhausted)
                                                        {
                                                            __returnArrived = false; // 二段目标不同，必须重新确认到达。
                                                            // 等待广播不消耗移动预算，收到新目标再继续计时。
                                                            returnClock.Stop();
                                                            var got = await collectPointWaitTask;
                                                            returnClock.Start();
                                                            double tx = 0, ty = 0;
                                                            bool hasCollectPoint = got && ks.TryGetCollectPointForCurrent(collectPointSyncKey, out tx, out ty);
                                                            if (hasCollectPoint)
                                                            {
                                                                Logger.LogInformation("[联机] 非万叶玩家：收到聚物点广播 ({CX:F1},{CY:F1})，二段精接近", tx, ty);
                                                            }
                                                            else
                                                            {
                                                                // 退化：等聚物点超时 / 未到 → 二段改为精接近"战斗点"，
                                                                // 把停点从距战斗点 < 2.0 缩到 < 0.5，体验等价于原 spec closeDistance:1.0 单段。
                                                                tx = waypoint.X; ty = waypoint.Y;
                                                                Logger.LogDebug("[联机] 非万叶玩家：等聚物点广播超时，退化为精接近战斗点 ({TX:F1},{TY:F1})", tx, ty);
                                                            }

                                                            // 构造临时 WaypointForTrack：MapName / MapMatchMethod 沿用 fightWaypoint，
                                                            // 但 X/Y/MatX/MatY 直接覆盖为 (tx, ty)（已经是小地图坐标系，
                                                            // 与 Navigation.GetPosition 返回值同坐标系，绕过基类构造的坐标系转换）。
                                                            // 两种接近方式均使用小地图 X/Y，GameX/GameY 不参与测距。
                                                            // 不修改原 waypoint 实例任何字段。
                                                            var tmp = new WaypointForTrack(
                                                                new Waypoint
                                                                {
                                                                    X = 0, Y = 0,
                                                                    Type = waypoint.Type,
                                                                    Action = string.Empty,
                                                                    MoveMode = MoveModeEnum.Walk.Code,
                                                                },
                                                                waypoint.MapName,
                                                                waypoint.MapMatchMethod)
                                                            {
                                                                X = tx, Y = ty,
                                                                MatX = tx, MatY = ty,
                                                                GameX = 0, GameY = 0,
                                                            };
                                                            // 收到广播时只限制精细短步次数；回战斗点兜底仍按原总步数限制。
                                                            var maxSteps = GetKazuhaApproachSteps();
                                                            __returnArrived = hasCollectPoint
                                                                ? await MoveToCollectPointAsync(tmp, __returnPosition, maxSteps, returnClock, returnBudgetSeconds)
                                                                : await MoveCloseToCore(null, tmp, closeDistance: 0.5, tailDelayMs: 0, maxSteps: maxSteps, escapeClimbOnReturn: true, trustedPosition: __returnPosition);
                                                        }
                                                    }
                                                    catch (OperationCanceledException) { throw; }
                                                    catch (Exception ex)
                                                    {
                                                        Logger.LogWarning(ex, "[联机] 非万叶玩家：二段精接近异常，跳过并进 WaitAtFightPointAsync 兜底");
                                                    }
                                                }

                                                // multiplayer-kazuha-collect-sync: 走"万叶分支 / 普通成员分支"的同步流程
                                                // 放弃回点也保留必要同步流程，但不把结束移动视为实际到达。
                                                ct.ThrowIfCancellationRequested();
                                                if (!__returnArrived)
                                                    Logger.LogWarning("[联机] 战后回点未确认到达，仅继续聚物兜底流程，不代表回点成功");
                                                else
                                                    Logger.LogInformation("[联机] 回点已确认到达，进入聚物同步流程");
                                                await MultiplayerCoordinator.KazuhaCollectSync.WaitAtFightPointAsync(waypoint, prepTask, ct, __returnArrived);
                                            }
                                        }
                                    }
                                }
                            }
                            catch (TravelPointFailure failure) when (SoloTravelPoint)
                            {
                                await ContinueAfterTravelFailureAsync(failure);
                                continue;
                            }
                            catch (OperationCanceledException error) when (nodePickup != null && nodeCancellation != null
                                && nodePickup.IsOwnCancellation(error, nodeCancellation.Token, ct)
                                && !cooperativeFightInterrupted && CooperativeContext?.IsAborted != true
                                && MultiplayerCoordinator?.IsAbortRequested != true)
                            {
                                if (waypoint.Action == ActionEnum.Fight.Code && CooperativeContext != null)
                                {
                                    // 此标记明确以拾取达标作为本点完成条件；不覆盖协作中止或未决状态。
                                    var pointId = CooperativeContext.GetFightPointId(CurWaypoints.Item1, CurWaypoint.Item1)
                                        ?? CooperativeContext.BuildFightKey(CurWaypoints.Item1, CurWaypoint.Item1);
                                    CooperativeContext.CompleteFight(pointId);
                                }
                                Logger.LogInformation("【拾取达标】{Point} 已请求停止节点动作，完成按键收尾后继续路线", pickupPointLabel);
                            }
                        }

                        if (pickupStop != null && await pickupStop.FinishAsync(waypointIndex, ct))
                            return; // 只结束该世界，仍由 finally 释放操作，不取消整场任务。

                        // === 基于经验判断停止锄地：战斗节点正常走完，消费经验检测结果（multiplayer-hoeing-exp-cap-stop）===
                        // 仅当本节点创建过检测器（战斗节点 + IsExpCapStopEnabled）才进入。走到此处说明未因
                        // 复苏/跳段 RetryException 中断（那些路径直接跳到 for-i 的 catch，不经过这里）。
                        if (_expCapDetector != null)
                        {
                            var detector = _expCapDetector;
                            _expCapDetector = null;
                            try
                            {
                                await detector.StopAsync();
                                if (!ct.IsCancellationRequested && MultiplayerCoordinator != null
                                    && CooperativeExecutionDecisions.ShouldReportExperience(
                                        CooperativeContext?.IsReplay == true,
                                        cooperativeFightInterrupted,
                                        detector.HasDetectedExperience))
                                {
                                    await MultiplayerCoordinator.OnFightNodeExpResultAsync(detector.HasDetectedExperience, ct);
                                }
                            }
                            finally
                            {
                                detector.Dispose();
                            }
                        }

                        if (CanUseWaypointPickup(waypoint))
                        {
                            if (pickupWindow.ActivateForPoint(waypointIndex))
                                Logger.LogInformation("【拾取达标】{Point} 节点已完成原移动，开始计数", pickupPointLabel);
                            var completedResume = pickupWindow.CompletePoint(waypoints, waypointIndex);
                            pickupResumeIndex ??= completedResume;
                        }

                        _lastWaypoint = waypoint;
                        if (pickupResumeIndex is { } resumeIndex)
                        {
                            ReleaseContinuousForwardHandoff();
                            ct.ThrowIfCancellationRequested();
                            var skipped = resumeIndex - waypointIndex - 1;
                            if (resumeIndex == waypoints.Count)
                            {
                                Logger.LogInformation("【拾取达标】{Point} 跳过末尾 {Count} 个补捡点，正常结束线路", pickupPointLabel, skipped);
                            }
                            else
                            {
                                Logger.LogInformation("【拾取达标】{Point} 跳过紧接的 {Count} 个补捡点", pickupPointLabel, skipped);
                                pickupJumpFrom = waypoint;
                            }

                            waypointIndex = resumeIndex - 1; // 下一次到续接点，或自然结束末段。
                        }
                    }

                    if (_fightRevivalPoint != null && !SkipRouteRequested)
                    {
                        await CheckMultiplayerBoundaryAsync();
                        // 在推进路段或上报 NormalDone 前结清原战斗点的复苏；没有复苏就正常离场。
                        await FinishFightRevivalHandoffAsync(checkFrame: true);
                    }

                    // ============================================================================
                    if (waypoints == waypointsList.Last())
                    {
                        SuccessEnd = !missedTravelAction && Collection?.FirstFailure == null;
                        if (Collection?.FirstFailure is { } failure) Logger.LogWarning("[狗粮团购] 本段未完整执行：{Failure}", failure);
                    }
                    break;
                }
                catch (HandledException handledException) when (Collection is null)
                {
                    SuccessEnd = !missedTravelAction;
                    break;
                }
                catch (NormalEndException normalEndException)
                {
                    Logger.LogInformation(normalEndException.Message);
                    if (!RunnerContext.Instance.isAutoFetchDispatch && RunnerContext.Instance.IsContinuousRunGroup)
                    {
                        throw;
                    }
                    else
                    {
                        break;
                    }
                }
                catch (TaskCanceledException e)
                {
                    if (MultiplayerCoordinator != null) throw;
                    if (!RunnerContext.Instance.isAutoFetchDispatch && RunnerContext.Instance.IsContinuousRunGroup)
                    {
                        throw;
                    }
                    else
                    {
                        break;
                    }
                }
                catch (RetryException retryException) when (Collection?.Started != true)
                {
                    ReleaseContinuousForwardHandoff();
                    // 本次重试已开始处理，丢弃后台赶路任务暂存的同类重试，避免同一次复苏重跑两次
                    Interlocked.Exchange(ref _pendingBackgroundRetry, null);
                    await CheckMultiplayerBoundaryAsync();
                    if (!TaskContext.Instance().Config.TpConfig.UseOfficialTeleport
                        && NetworkRecoveryVersion != networkRecoveryVersion
                        && (retryException.GetType() == typeof(RetryException) || retryException is TrustedPositionRecoveryException)
                        && !_cooperativeRecoveryPending)
                    {
                        ct.ThrowIfCancellationRequested();
                        i--;
                        StartSkipOtherOperations();
                        Logger.LogWarning("路线步骤经过网络恢复，保留当前段重试，不消耗失败次数");
                        ResetRecoveryStateForNewAttempt();
                        continue;
                    }
                    // 仅当本次重试确有真实复苏时才发布“恢复中”（Recovering 不豁免任何到达义务，
                    // 也不产生计划项；它只让队友知道本机在恢复）。局部保护重试/落后追赶不发布，
                    // 避免无谓占用重跑 RPC 门与产生团队可见噪声。
                    var cooperativeRecoveryPending = _cooperativeRecoveryPending;
                    _cooperativeRecoveryPending = false;
                    if (CooperativeContext != null && cooperativeRecoveryPending
                        && retryException is not LaggingCatchUpSkipException
                        && retryException is not PostTeleportStuckProtectionRetryException
                        && retryException is not CollectiveSkipRetryException)
                        await CooperativeContext.ReportRecoveryAsync(retryException.Message, ct);

                    // === 集体跳段专用分支（collective-skip-applied-ack）===
                    // 必须在 escalation 消费 / _syncPointReached 分流 / Reviving 上报之前短路：
                    // 集体跳段是"协调跳段"，不是异常恢复——因此不上报 Reviving、不消费 escalation、
                    // 不进入同步点前/后异常分流、不计入本段重试次数，只复用既有 SkipToNextSegment
                    // 段切换机制（与落后追赶同一条路径）并回报 Applied。
                    // 修复前它抛普通 RetryException → 会落入上面的异常分流，被当成复苏/异常处理，
                    // 这是"服务端以为跳了、客户端实际走别的分支"的根因之一。
                    if (retryException is CollectiveSkipRetryException collectiveSkip)
                    {
                        // 服务端给的 target 不可信（异常载荷）时不做不可逆跳段，如实回报失败，
                        // 等服务端重播或既有超时路径兜底——避免"盲目跳段 → 各跳各的"。
                        if (collectiveSkip.TargetProgress < 0 && collectiveSkip.SkipId.Length > 0)
                        {
                            Logger.LogWarning("[联机][集体跳段] 服务端 target 无效（{Target}），不做跳段并回报失败，skipId={SkipId}",
                                collectiveSkip.TargetProgress, collectiveSkip.SkipId);
                            if (MultiplayerCoordinator != null)
                            {
                                try
                                {
                                    await MultiplayerCoordinator.ReportCollectiveSkipAppliedAsync(
                                        false, -1, "invalid-target-progress");
                                }
                                catch (Exception __skipFailReportEx)
                                {
                                    Logger.LogWarning(__skipFailReportEx, "[联机][集体跳段] 回报 Applied 失败异常（已忽略）");
                                }
                            }
                            break;
                        }

                        ct.ThrowIfCancellationRequested();
                        bool positionRendezvous = collectiveSkip.SkipId.StartsWith(CollectiveSkipRequest.PositionRendezvousPrefix, StringComparison.Ordinal);
                        if (collectiveSkip.InterruptedFightHandoff || positionRendezvous)
                        {
                            // 目标是服务端给出的路线起点，可能不在下一条。交给拥有路线表的外层选择，
                            // 不把旧路线写成完成，也不在选中/传送前回报已到达。
                            SkipRouteRequested = true;
                            InterruptedFightTargetRoute = checked((int)(collectiveSkip.TargetProgress / 1_000_000));
                            SkipRouteReason = positionRendezvous ? "定位恢复：前往原房间集合路线" : "集体跳段：中断旧战斗，前往目标路线";
                            Logger.LogWarning("[联机][集体跳段] {Reason}：skipId={Id}, target={Target}", SkipRouteReason, collectiveSkip.SkipId, collectiveSkip.TargetProgress);
                            break;
                        }

                        // 回报值取"本机实际要去的下一段起点"（与服务端 target 同编码），
                        // 计算失败则回退为服务端 target——回报不能因为计算问题而中断跳段。
                        long collectiveAppliedProgress = collectiveSkip.TargetProgress;
                        try
                        {
                            var collectiveNextSegIdx = CurWaypoints.Item1 + 1;
                            collectiveAppliedProgress = collectiveNextSegIdx < waypointsList.Count
                                ? ComputeProgress(collectiveNextSegIdx, 0)
                                : (long)(CurrentJsonRouteIndex + 1) * 1_000_000;
                        }
                        catch (Exception __skipCalcEx)
                        {
                            Logger.LogWarning(__skipCalcEx, "[联机][集体跳段] 计算本机下一段进度失败，回报值回退为服务端 target={Target}",
                                collectiveSkip.TargetProgress);
                        }

                        SkipToNextSegment = true;
                        _needReportNormalBeforeSync = true;
                        Logger.LogWarning(
                            "[联机][集体跳段] 置 SkipToNextSegment：skipId={SkipId}, 服务端target={Target}, 本机下一段进度={Progress}, 原因: {Msg}",
                            collectiveSkip.SkipId, collectiveSkip.TargetProgress, collectiveAppliedProgress, retryException.Message);

                        ct.ThrowIfCancellationRequested();
                        if (MultiplayerCoordinator != null)
                        {
                            try
                            {
                                await MultiplayerCoordinator.ReportCollectiveSkipAppliedAsync(
                                    true, collectiveAppliedProgress, "");
                            }
                            catch (Exception __skipReportEx)
                            {
                                // 回报失败不影响本机跳段（服务端有重播 + 超时兜底）
                                Logger.LogWarning(__skipReportEx, "[联机][集体跳段] 回报 Applied 异常（已忽略）");
                            }
                        }

                        break; // 出 for-i 重试循环，外层段循环下一段顶部消费 SkipToNextSegment 传送到下一段
                    }

                    // === 落后追赶非异常跳段分支（BUG-D 修复，必须在 escalation 消费 / _syncPointReached 分流 / Reviving 上报之前）===
                    if (retryException is LaggingCatchUpSkipException)
                    {
                        // 落后追赶：Normal 语义跳段，不上报 Reviving、不消费 escalation、不走异常分流。
                        // 进度已在抛异常前 fire-and-forget 上报（BUG-C）。下一段起点经 _needReportNormalBeforeSync 上报 Normal。
                        SkipToNextSegment = true;
                        _needReportNormalBeforeSync = true;
                        Logger.LogInformation("[落后追赶] 跳段追赶：置 SkipToNextSegment，下一段起点上报 Normal，原因: {Msg}", retryException.Message);
                        break; // 出 for-i 重试循环，外层段循环下一段顶部消费 SkipToNextSegment 传送到下一段
                    }

                    // === 传送后卡死保护分支（multiplayer-hoeing-post-teleport-stuck-protection）===
                    // 必须在 escalation 消费 / _syncPointReached 分流 / Reviving 上报之前短路。
                    // 卡死保护命中已由卡死脱困块 CAS 消费共享机会并抛本专用异常；此处只需识别并重跑本段。
                    // 不 _inTrap++、不 _faceToMark、不 escalation、不 Reviving、不 tracker、不跳段。
                    if (retryException is PostTeleportStuckProtectionRetryException)
                    {
                        Logger.LogInformation("[联机] 传送后卡死保护重跑当前段，segmentId={Segment}, 原因: {Msg}",
                            CurWaypoints.Item1, retryException.Message);
                        StartSkipOtherOperations();
                        ResetRecoveryStateForNewAttempt();
                        continue; // 回到 for-i 重试循环，重跑本段起点（不是跳到下一传送点）
                    }

                    // === 传送后复苏保护分支（multiplayer-hoeing-post-teleport-revival-protection）===
                    // 必须在 escalation 消费 / _syncPointReached 分流 / Reviving 上报之前短路。
                    // 命中条件：当前段有 Active 保护窗口（_protectionSegmentId 匹配当前段）+ 未消费
                    //           + 复苏时间在窗口内（_protectionCompletedAtUtc 起 10 秒内）。
                    // 命中行为：原子消费机会（CAS），仅本机从当前段传送起点重跑，不 escalation、不 Reviving、
                    //          不 tracker、不跳段。命中直接 continue 回到 for-i 重试循环重跑本段起点，
                    //          不推进 _syncPointReached 分流，也不设置 SkipToNextSegment。
                    if (retryException is not FightRevivalRetryException
                        && MultiplayerCoordinator != null
                        && _protectionSegmentId == CurWaypoints.Item1
                        && _protectionConsumed == 0)
                    {
                        var revivalNow = DateTime.UtcNow;
                        bool hit = BetterGenshinImpact.GameTask.AutoHoeing.Services.PostTeleportRevivalProtectionDecisions.IsEligible(
                            isMultiplayerHoeing: true,
                            syncPointType: "teleport",
                            strictWaitCompleted: true,
                            completionTime: _protectionCompletedAtUtc,
                            revivalTime: revivalNow,
                            consumed: _protectionConsumed == 1);
                        if (hit && BetterGenshinImpact.GameTask.AutoHoeing.Services.PostTeleportRevivalProtectionDecisions.TryConsume(ref _protectionConsumed))
                        {
                            // 保护命中：从当前段起点重跑，不推进到下一段
                            Logger.LogInformation("[联机] 传送后复苏保护命中，从当前段起点重跑，segmentId={Segment}, 原因: {Msg}",
                                CurWaypoints.Item1, retryException.Message);
                            StartSkipOtherOperations();
                            ResetRecoveryStateForNewAttempt();
                            continue; // 回到 for-i 重试循环，重跑本段起点（不是跳到下一传送点）
                        }
                    }

                    // 计算目标进度：跳到下一段开头的传送点
                    // 当前段索引 = CurWaypoints.Item1，下一段 = CurWaypoints.Item1 + 1，传送点是该段的 waypoint 0
                    var nextSegmentIdx = CurWaypoints.Item1 + 1;
                    long targetProgress;
                    if (nextSegmentIdx < waypointsList.Count)
                    {
                        // 跳到当前 JSON 的下一段
                        targetProgress = ComputeProgress(nextSegmentIdx, 0);
                    }
                    else
                    {
                        // 已是最后一段，跳到下一个 JSON 的第一段
                        targetProgress = (long)(CurrentJsonRouteIndex + 1) * 1_000_000;
                    }

                    // === multi-revival-rapid-recurrence-fallback：先消费反复复苏 escalation ===
                    // RouteExecutionEngine 在 OnMultiplayerDefeatedDetected 回调中通过
                    // SignalMultiplayerRevival(action) 写入 _pendingRevivalEscalation。
                    // SkipRoute / SkipSegment 都需要先上报 Reviving + targetProgress 保留信号链路语义。
                    var escalation = (BetterGenshinImpact.GameTask.AutoHoeing.Services.RevivalEscalationAction)
                        System.Threading.Interlocked.Exchange(ref _pendingRevivalEscalation, 0);

                    if (escalation == BetterGenshinImpact.GameTask.AutoHoeing.Services.RevivalEscalationAction.SkipRoute
                        && MultiplayerCoordinator != null)
                    {
                        Logger.LogWarning("[联机] 反复复苏 escalation=SkipRoute → 标记路线跳过，目标进度={Target}，原因: {Msg}",
                            targetProgress, retryException.Message);
                        try
                        {
                            await MultiplayerCoordinator.ReportFightingStatusAsync(false, ct);
                            await MultiplayerCoordinator.ReportMemberStatusAsync(MemberStatus.Reviving, targetProgress, ct);
                            if (CooperativeContext != null) await CooperativeContext.ReportBypassAsync(CurWaypoints.Item1, true, ct);
                        }
                        catch { }
                        SkipRouteReason = "[联机] 路线累计复苏次数达上限（RouteRevivalCap），跳整路线";
                        SkipRouteRequested = true;
                        SkipToNextSegment = false; // 显式清掉，确保走"跳整路线"语义
                        _needReportNormalBeforeSync = true;
                        // 反复复苏跳整路线前先去七天神像回血（与 :1271 复苏路径一致）
                        await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true);
                        break;
                    }

                    if (escalation == BetterGenshinImpact.GameTask.AutoHoeing.Services.RevivalEscalationAction.SkipSegment
                        && MultiplayerCoordinator != null)
                    {
                        Logger.LogWarning("[联机] 反复复苏 escalation=SkipSegment → 跳到下一段，目标进度={Target}，原因: {Msg}",
                            targetProgress, retryException.Message);
                        try
                        {
                            await MultiplayerCoordinator.ReportFightingStatusAsync(false, ct);
                            await MultiplayerCoordinator.ReportMemberStatusAsync(MemberStatus.Reviving, targetProgress, ct);
                            if (CooperativeContext != null) await CooperativeContext.ReportBypassAsync(CurWaypoints.Item1, false, ct);
                        }
                        catch { }
                        SkipToNextSegment = true;
                        _needReportNormalBeforeSync = true;
                        // 反复复苏跳段前先去七天神像回血（与 :1271 复苏路径一致）
                        await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true);
                        break;
                    }

                    // === escalation == Continue：走原"同步点前/后"分流逻辑（preservation §3.4 完全不动）===

                    // 联机模式：同步点后异常 → 上报 Reviving + 目标进度 → 不重试 → 跳到下一段线路
                    if (_syncPointReached && MultiplayerCoordinator != null)
                    {
                        if (retryException is TrustedPositionRecoveryException && nextSegmentIdx == waypointsList.Count
                            && CooperativeContext?.IsReplay != true && MultiplayerCoordinator.CanRequestPositionRendezvous(CurrentJsonRouteIndex)
                            && ResolvePositionRendezvousSyncId?.Invoke() is { } rendezvousSyncId)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (CooperativeContext != null) await CooperativeContext.ReportBypassAsync(CurWaypoints.Item1, true, ct);
                            PositionRendezvousSyncId = rendezvousSyncId;
                            SkipRouteRequested = true;
                            SkipRouteReason = "最后一段定位恢复失败，等待服务端组织下一条集合";
                            break;
                        }
                        Logger.LogWarning("[联机] 同步点后异常：上报 Reviving，目标进度={Target}，跳到下一段，原因: {Msg}",
                            targetProgress, retryException.Message);
                        try
                        {
                            await MultiplayerCoordinator.ReportFightingStatusAsync(false, ct);
                            await MultiplayerCoordinator.ReportMemberStatusAsync(MemberStatus.Reviving, targetProgress, ct);
                            if (CooperativeContext != null) await CooperativeContext.ReportBypassAsync(CurWaypoints.Item1, false, ct);
                        }
                        catch { }
                        
                        // 跳到下一段线路（下一个传送点），不是跳过整个 JSON
                        SkipToNextSegment = true;
                        // 标记需要在下一个同步点前上报 Normal
                        _needReportNormalBeforeSync = true;
                        break;
                    }

                    // 联机模式：同步点前异常 → 上报 Reviving → 重试本线段（最多 3 次）→ 失败则跳到下一段
                    if (MultiplayerCoordinator != null)
                    {
                        // 关键修复（targetProgress 必须与玩家实际行为一致）：
                        //   - 还有重试机会 → 玩家会重新跑本段开头到结尾，本段那个还没过的同步点会再次到达
                        //                    → 应承诺"本段开头"，让服务端在本段同步点继续等本玩家
                        //   - 重试耗尽段跳 → 玩家会跳到下一段开头，本段同步点不会再到
                        //                    → 应承诺"下一段开头"
                        // 错误案例：重试时也报"下一段开头"，服务端按豁免逻辑放行了本段同步点的等待，
                        // 玩家重跑本段到达同步点时已无人在等，独自卡 60s 超时（测试反馈症状）。
                        bool willRetryCurrentSegment = i < RetryTimes - 1;
                        long progressForReport = willRetryCurrentSegment
                            ? ComputeProgress(CurWaypoints.Item1, 0)   // 本段开头
                            : targetProgress;                          // 下一段开头

                        try
                        {
                            await MultiplayerCoordinator.ReportFightingStatusAsync(false, ct);
                            await MultiplayerCoordinator.ReportMemberStatusAsync(MemberStatus.Reviving, progressForReport, ct);
                        }
                        catch { }

                        // 重试次数耗尽 → 跳到下一段线路
                        if (!willRetryCurrentSegment)
                        {
                            Logger.LogWarning("[联机] 同步点前异常重试耗尽，跳到下一段线路，目标进度={Target}，原因: {Msg}",
                                targetProgress, retryException.Message);
                            if (CooperativeContext != null) await CooperativeContext.ReportBypassAsync(CurWaypoints.Item1, false, ct);
                            SkipToNextSegment = true;
                            _needReportNormalBeforeSync = true;
                            break;
                        }

                        // 还有重试机会，继续重试
                        StartSkipOtherOperations();
                        Logger.LogWarning("[联机] 同步点前异常，重试（{N}/{Max}），目标进度={Target}（本段重跑），原因: {Msg}",
                            i + 1, RetryTimes, progressForReport, retryException.Message);
                        ResetRecoveryStateForNewAttempt();
                        continue; // 继续 for 循环重试
                    }

                    // 单机模式：保持原有重试行为
                    StartSkipOtherOperations();
                    Logger.LogWarning(retryException.Message);
                    ResetRecoveryStateForNewAttempt();
                }
                catch (RetryNoCountException retryException) when (Collection?.Started != true)
                {
                    //特殊情况下，重试不消耗次数
                    i--;
                    StartSkipOtherOperations();
                    Logger.LogWarning(retryException.Message);
                }
                finally
                {
                    // 不管咋样，松开移动和视角按键。跨点转交不跨段或重试。
                    try
                    {
                        ReleaseContinuousForwardHandoff();
                        await DrainContinuousForwardCleanupAsync();
                    }
                    finally
                    {
                        InputHub.ReleaseRouteInput(() => InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W));
                        InputHub.ReleaseRouteInput(() => InputHub.Foreground.Mouse.RightButtonUp());
                        PathingConditionConfig.CombatScenesGoBackUp = null;
                    }
                    
                    // using var ra = CaptureToRectArea();
                    // var pixelValue = ra.SrcMat.At<Vec3b>(32, 67);
                    // // 检查每个通道的值是否在允许的范围内
                    // if (!(Math.Abs(pixelValue[0] - 143) <= 10 &&
                    //       Math.Abs(pixelValue[1] - 196) <= 10 &&
                    //       Math.Abs(pixelValue[2] - 233) <= 10))
                    // {
                    //     Logger.LogWarning("检测到可能的游戏卡死，尝试点击屏幕并等待1秒");
                    //     await Delay(1000, ct);
                    // }
                    
                    //回到主界面
                    // await _returnMainUiTask.Start(ct);
                    
                }
            }
        }

        // 联机模式成员：段循环结束后如果 SkipToNextSegment 仍为 true（最后一个段异常），标记路线跳过
        if (SkipToNextSegment)
        {
            SkipToNextSegment = false;
            SkipRouteReason = "成员异常：最后一个路线段，跳到下一条路线";
            if (CooperativeContext != null) await CooperativeContext.ReportBypassAsync(CurWaypoints.Item1, true, ct);
            SkipRouteRequested = true;
            Logger.LogWarning("[联机] 成员异常发生在最后一个路线段，标记路线跳过");
        }
        }
        finally
        {
            try
            {
                ReleaseContinuousForwardHandoff();
                await DrainContinuousForwardCleanupAsync();
            }
            finally
            {
                _fightRevivalPoint = null;
                CurrentActiveInstance = previousInstance;
                // 取消或跳出战斗会绕过节点末尾，停止残留采样但不把它算作战斗经验。
                if (_expCapDetector is { } detector)
                {
                    _expCapDetector = null;
                    try { await detector.StopAsync(); }
                    finally { detector.Dispose(); }
                }
            }
        }
    }

    // 坐标与暂停探测可以在战斗回点后台运行，不能抢先消费尚待主路线处理的战斗复苏。
    private bool HasNoPendingMovementRevival()
        => _fightRevivalPoint != null ? _multiplayerRevivalDetected == 0 : !TryConsumeRevivalSignal();

    internal async Task FinishFightRevivalHandoffAsync(bool checkFrame, bool alreadyAtStatue = false)
    {
        if (_fightRevivalPoint == null) return;
        var confirmedRevival = false;
        await SettleFightRevivalAsync!(checkFrame, () =>
        {
            // 只消费本次交接收到的信号。确有复苏时，沿用原战斗点直到恢复传送完成。
            confirmedRevival = TryConsumeRevivalSignal();
            if (!confirmedRevival || alreadyAtStatue) _fightRevivalPoint = null;
        }, ct);
        if (confirmedRevival)
            await HandleConfirmedRevivalAsync(alreadyAtStatue, fromFightPoint: true);
    }

    private Task RecoverFightRevivalAsync() => TryConsumeRevivalSignal()
        ? HandleConfirmedRevivalAsync(alreadyAtStatue: false, fromFightPoint: _fightRevivalPoint != null)
        : Task.CompletedTask;

    private async Task HandleConfirmedRevivalAsync(bool alreadyAtStatue, bool fromFightPoint)
    {
        ReleaseContinuousForwardHandoff();
        await DrainContinuousForwardCleanupAsync();
        if (!alreadyAtStatue)
        {
            Logger.LogWarning("[联机] 战斗点触发复苏，前往七天神像回血");
            await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true, confirmArrival: fromFightPoint);
        }
        const string reason = "联机：战斗点触发复苏，神像回血后按战斗复苏处理";
        if (fromFightPoint) throw new FightRevivalRetryException(reason);
        throw new RetryException(reason);
    }

    // 恢复状态集中收口（autoeat-count-overloaded-sentinel-fix spec）：
    // 取代原散落 4 处 if(AutoEatCount<3) AutoEatCount=0 补丁（457/904-908/1327/1334）。
    // 仅在"进入新一轮寻路重试、恢复流程确已结束"时调用，防止计数残值 + 抑制态跨路径泄漏。
    // 保留 <3 门控：count==3 是"用户关吃药 / 未发现营养袋"的禁用哨兵，禁用态不得被本收口清成启用态。
    private void ResetRecoveryStateForNewAttempt()
    {
        if (PartyConfig.AutoEatEnabled && PathingConditionConfig.AutoEatCount < 3)
        {
            PathingConditionConfig.AutoEatCount = 0;
        }
        PathingConditionConfig.RecoverSuppressed = false;
    }

    private async Task InitializeAutoEat()
    {
        if (!PartyConfig.AutoEatEnabled)
        {
            PathingConditionConfig.AutoEatCount = 3;
            return;
        }
        
        using (var ra = CaptureToRectArea())
        {
            var nutritionBag = ra.Find(AutoFightAssets.Get(ra).NutritionBagRa);
            if (nutritionBag.IsExist())
            {
                nutritionBag.ClickTo(0,-200);
            }
            using var bloodtRect = ra.DeriveCrop(1817, 781, 4, 14);
            using var mask = OpenCvCommonHelper.Threshold(bloodtRect.SrcMat,new Scalar(185, 225, 95), new Scalar(200, 240, 110));//new Scalar(192, 233, 102), new Scalar(193, 233, 103
            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();

            var numLabels = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
                connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);
            
            if (numLabels <= 1)
            {
                // 首次检测失败，等待派蒙头像出现确认画面加载完成后复检
                Logger.LogInformation("自动吃药：首次检测未发现营养袋，等待派蒙头像出现后复检");
                var paimonFound = await Bv.WaitUntilFound(ElementAssets.Instance.PaimonMenuRo, ct, retryTimes: 10, delayMs: 200); // 2000ms超时
                if (!paimonFound)
                {
                    _returnMainUiTask.Start(ct).Wait(5000,ct);
                    await Delay(1000, ct);
                    Logger.LogWarning("自动吃药：等待派蒙头像超时(2000ms)，继续复检");
                }

                using (var ra2 = CaptureToRectArea())
                {
                    using var recheckRect = ra2.DeriveCrop(1817, 781, 4, 14);
                    using var recheckMask = OpenCvCommonHelper.Threshold(recheckRect.SrcMat, new Scalar(185, 225, 95), new Scalar(200, 240, 110));
                    using var recheckLabels = new Mat();
                    using var recheckStats = new Mat();
                    using var recheckCentroids = new Mat();

                    var recheckNumLabels = Cv2.ConnectedComponentsWithStats(recheckMask, recheckLabels, recheckStats, recheckCentroids,
                        connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);

                    if (recheckNumLabels > 1)
                    {
                        // 复检成功，启用自动吃药
                        Logger.LogInformation("自动吃药：复检成功，发现营养袋，自动吃药{text}", "开启");
                        PathingConditionConfig.AutoEatCount = 0;
                        return;
                    }
                }

                // 复检仍失败，按原有逻辑处理
                Logger.LogInformation("自动吃药：复检仍未发现营养袋");
                if (PathingConditionConfig.RetryAssemblyNum > 0)
                {
                    if (await RetryAssembly())
                    {
                        PathingConditionConfig.AutoEatCount = 0;
                        return;
                    }
                }
                PathingConditionConfig.AutoEatCount = 3;
                Logger.LogInformation("自动吃药：未发现营养袋，自动吃药{text}", "关闭");
            }
            else
            {
                PathingConditionConfig.AutoEatCount = 0;
                // Logger.LogInformation("自动吃药：已发现营养袋，自动吃药{text}", "开启");
            }
        }
    }
    
    private async Task<bool> RetryAssembly()
    { 
        var result = await NewRetry.WaitForAction( () =>
            {
                _returnMainUiTask.Start(ct).Wait(5000,ct);
                using (var ra2 = CaptureToRectArea())
                {
                    var boon = ra2.Find(AutoFightAssets.Get(ra2).NutritionBagRa);
                    if (boon.IsExist())
                    {
                        boon.Click();
                        return true;
                    }
                    Logger.LogWarning("自动吃药：小道具页面复检未发现营养袋1");
                }
                Logger.LogInformation("自动吃药：尝试装配便携式营养袋剩余次数 {t}",PathingConditionConfig.RetryAssemblyNum);
                Delay(1000, ct).Wait();
                InputHub.Foreground.SimulateAction(GIActions.QuickUseGadget, KeyType.KeyDown);
                Delay(1000, ct).Wait();
                InputHub.Foreground.SimulateAction(GIActions.QuickUseGadget, KeyType.KeyUp);
                Delay(1500, ct).Wait();
                using (var ra2 = CaptureToRectArea())
                {
                    var boon = ra2.Find(AutoFightAssets.Get(ra2).NutritionBagRa);
                    if (boon.IsExist())
                    {
                        boon.Click();
                        return true;
                    }
                    Logger.LogWarning("自动吃药：小道具页面未发现营养袋2");
                }
                //点击一下鼠标
                InputHub.Foreground.Mouse.LeftButtonClick();
                return false;
            },
            ct,
            1,
            1000
        );
        
        PathingConditionConfig.RetryAssemblyNum--;
        return result;
    }

    private bool IsTargetPoint(WaypointForTrack waypoint) => IsTargetPoint(waypoint, ContinuousTeapot && ProtectTeapotFooting);

    internal static bool IsTargetPoint(Waypoint waypoint, bool continuous)
    {
        // 方位点不需要接近
        if (waypoint.Type == WaypointType.Orientation.Code || waypoint.Action == ActionEnum.UpDownGrabLeaf.Code)
        {
            return false;
        }


        // ActionEnum.Values 未列出战斗与元素采集。仅连续赶路按这些动作声明的站位类型处理。
        if (continuous && waypoint.Type != WaypointType.ActionOnly.Code)
        {
            if (ContinuousGroundRoute.IsFight(waypoint)) return false;
            if (waypoint.Action == ActionEnum.HydroCollect.Code || waypoint.Action == ActionEnum.ElectroCollect.Code ||
                waypoint.Action == ActionEnum.AnemoCollect.Code || waypoint.Action == ActionEnum.PyroCollect.Code) return true;
        }
        var action = ActionEnum.GetEnumByCode(waypoint.Action);
        if (action is not null && action.UseWaypointTypeEnum != ActionUseWaypointTypeEnum.Custom)
        {
            // 强制点位类型的 action，以 action 为准
            return action.UseWaypointTypeEnum == ActionUseWaypointTypeEnum.Target;
        }

        // 其余情况和没有action的情况以点位类型为准
        return waypoint.Type == WaypointType.Target.Code;
    }

    private async Task<bool> SwitchPartyBefore(PathingTask task)
    {
        using var ra = CaptureToRectArea();

        // 切换队伍前判断是否全队死亡 // 可能队伍切换失败导致的死亡
        if (Bv.ClickIfInReviveModal(ra, ct))
        {
            if (await Bv.WaitForMainUi(ct))
            {
                Logger.LogInformation("复苏完成");
            }
            else
            {
                Logger.LogWarning("复苏未生效，界面未回到主界面");
            }

            await Delay(4000, ct);
            // 血量肯定不满，直接去七天神像回血
            await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true);
        }

        if (PartyConfig.SkipPartySwitch)
        {
            return true;
        }

        var pRaList = ra.FindMulti(RecognitionAssets.Get("AutoFight", "P", ra)); // 判断是否联机
        if (pRaList.Count > 0)
        {
            Logger.LogInformation("处于联机状态下，不切换队伍");
        }
        else
        {
            if (PartyConfig is { Enabled: false })
            {
                // 调度器未配置的情况下，根据地图追踪条件配置切换队伍
                var partyName = FilterPartyNameByConditionConfig(task);
                if (!await SwitchParty(partyName, false))
                {
                    Logger.LogError("切换队伍失败，无法执行此路径！请检查地图追踪设置！");
                    return false;
                }
            }
            else if (!string.IsNullOrEmpty(PartyConfig.PartyName))
            {
                if (!await SwitchParty(PartyConfig.PartyName, PartyConfig.IsVisitStatueBeforeSwitchParty))
                {
                    Logger.LogError("切换队伍失败，无法执行此路径！请检查配置组中的地图追踪配置！");
                    return false;
                }
            }
        }

        return true;
    }
    
    private void InitializePathing(PathingTask task)
    {
        LogScreenResolution();
        InitializeTravelMode();
        WeakReferenceMessenger.Default.Send(new PropertyChangedMessage<object>(this,
            "UpdateCurrentPathing", new object(), task));
    }

    private void InitializeTravelMode()
    {
        if (PartyConfig.UseNewHurrySystem)
        {
            InitHurryOnConfig();
        }
        else if (PartyConfig.HurryOnAvatar == "自动" && _combatScenes!= null)
        {
            foreach (var avatar in _combatScenes.GetAvatars())
            {
                if (PartyConfig.HurryOnAvatarList.Contains(avatar.Name))
                {
                    _hurryOnAvatar = avatar.Name;
                }
            }
        }
        else
        {
            _hurryOnAvatar = PartyConfig.HurryOnAvatar;
        }

        if (string.IsNullOrEmpty(PartyConfig.TravelMode))
        {
            PartyConfig.TravelMode = "精准靠近";
        }
        
        _MwkFly = PartyConfig.MwkFlyEnabled;
        // 一次赋值，供本次赶路执行中两处阈值判定共用，保证两处取值一致（R1.8）
        _mwkFlyJumpDistance = PartyConfig.MwkFlyJumpDistance;
        InitializeTeapotRelay();
    }

    private void LogScreenResolution()
    {
        var gameScreenSize = SystemControl.GetGameScreenRect(TaskContext.Instance().GameHandle);
        if (gameScreenSize.Width * 9 != gameScreenSize.Height * 16)
        {
            Logger.LogError("游戏窗口分辨率不是 16:9 ！当前分辨率为 {Width}x{Height} , 非 16:9 分辨率的游戏无法正常使用地图追踪功能！",
                gameScreenSize.Width, gameScreenSize.Height);
            throw new Exception("游戏窗口分辨率不是 16:9 ！无法使用地图追踪功能！");
        }

        if (gameScreenSize.Width < 1920 || gameScreenSize.Height < 1080)
        {
            Logger.LogError("游戏窗口分辨率小于 1920x1080 ！当前分辨率为 {Width}x{Height} , 小于 1920x1080 的分辨率的游戏地图追踪的效果非常差！",
                gameScreenSize.Width, gameScreenSize.Height);
            throw new Exception("游戏窗口分辨率小于 1920x1080 ！无法使用地图追踪功能！");
        }
    }

    /// <summary>
    /// 切换队伍
    /// </summary>
    /// <param name="partyName"></param>
    /// <param name="forceTp">切换前是否前往七天神像</param>
    /// <returns></returns>
    private async Task<bool> SwitchParty(string? partyName, bool forceTp)
    {
        bool success = true;
        if (!string.IsNullOrEmpty(partyName))
        {
            if (RunnerContext.Instance.PartyName == partyName)
            {
                return success;
            }

            if (forceTp) // 强制传送模式
            {
                await new TpTask(ct).TpToStatueOfTheSeven(requireLoadingScreen: true); // fix typos
                success = await new SwitchPartyTask().Start(partyName, ct);
            }
            else // 优先原地切换模式
            {
                try
                {
                    success = await new SwitchPartyTask().Start(partyName, ct);
                }
                catch (PartySetupFailedException)
                {
                    await new TpTask(ct).TpToStatueOfTheSeven(requireLoadingScreen: true);
                    success = await new SwitchPartyTask().Start(partyName, ct);
                }
            }

            if (success)
            {
                RunnerContext.Instance.PartyName = partyName;
                RunnerContext.Instance.ClearCombatScenes();
            }
        }

        return success;
    }


    private static string? FilterPartyNameByConditionConfig(PathingTask task)
    {
        var pathingConditionConfig = TaskContext.Instance().Config.PathingConditionConfig;
        var materialName = task.GetMaterialName();
        var specialActions = task.Positions
            .Select(p => p.Action)
            .Where(action => !string.IsNullOrEmpty(action))
            .Distinct()
            .ToList();
        var partyName = pathingConditionConfig.FilterPartyName(materialName, specialActions);
        return partyName;
    }

    /// <summary>
    /// 校验
    /// </summary>
    /// <param name="task"></param>
    ///  <param name="force">是否强制校验，默认false</param>
    /// <returns></returns>
    private async Task<bool> ValidateGameWithTask(PathingTask task , bool? force = false)
    {
        _combatScenes = await RunnerContext.Instance.GetCombatScenes(ct, force);
        if (_combatScenes == null)
        {
            return false;
        }

        // 没有强制配置的情况下，使用地图追踪内的条件配置
        // 必须放在这里，因为要通过队伍识别来得到最终结果
        var pathingConditionConfig = TaskContext.Instance().Config.PathingConditionConfig;
        var skipPartySwitch = PartyConfig.SkipPartySwitch;
        if (PartyConfig is { Enabled: false })
        {
            // 组内节点行为独立于“强制行走配置”总开关。
            var enablePickupTargetCount = PartyConfig.EnablePickupTargetCount;
            var purchaseNoDispatch = PartyConfig.DisableAutoFetchDispatch && AutoArtifactsGroupPurchasing.ArtifactsGroupPurchasingScope.Current != null;
            var resolved = pathingConditionConfig.BuildPartyConfigByCondition(_combatScenes);
            Service.ExternalInterface.RoomExecutionSettings.RestorePartyValues(PartyConfig, resolved);
            PartyConfig = resolved;
            if (purchaseNoDispatch) PartyConfig.DisableAutoFetchDispatch = true;
            PartyConfig.SkipPartySwitch = skipPartySwitch;
            PartyConfig.EnablePickupTargetCount = enablePickupTargetCount;
        }

        // 校验角色是否存在
        if (task.HasAction(ActionEnum.NahidaCollect.Code))
        {
            var avatar = _combatScenes.SelectAvatar("纳西妲");
            if (avatar == null)
            {
                Logger.LogError("此路径存在纳西妲收集动作，队伍中没有纳西妲角色，无法执行此路径！");
                return false;
            }

            // _actionAvatarIndexMap.Add("nahida_collect", avatar.Index.ToString());
        }

        // 把所有需要切换的角色编号记录下来
        Dictionary<string, ElementalType> map = new()
        {
            { ActionEnum.HydroCollect.Code, ElementalType.Hydro },
            { ActionEnum.ElectroCollect.Code, ElementalType.Electro },
            { ActionEnum.AnemoCollect.Code, ElementalType.Anemo },
            { ActionEnum.PyroCollect.Code, ElementalType.Pyro }
        };

        foreach (var (action, el) in map)
        {
            if (!ValidateElementalActionAvatarIndex(task, action, el, _combatScenes))
            {
                return false;
            }
        }
        
        return true;
    }

    private bool ValidateElementalActionAvatarIndex(PathingTask task, string action, ElementalType el,
        CombatScenes combatScenes)
    {
        if (task.HasAction(action))
        {
            foreach (var avatar in combatScenes.GetAvatars())
            {
                if (ElementalCollectAvatarConfigs.Get(avatar.Name, el) != null)
                {
                    return true;
                }
            }

            Logger.LogError("此路径存在 {El}元素采集 动作，队伍中没有对应元素角色:{Names}，无法执行此路径！", el.ToChinese(),
                string.Join(",", ElementalCollectAvatarConfigs.GetAvatarNameList(el)));
            return false;
        }
        else
        {
            return true;
        }
    }

    private List<List<WaypointForTrack>> ConvertWaypointsForTrack(List<Waypoint> positions, PathingTask task)
    {
        // 把 X Y 转换为 MatX MatY
        var allList = positions.Select(waypoint =>
        {
            WaypointForTrack wft = new WaypointForTrack(waypoint, task.Info.MapName, task.Info.MapMatchMethod);
            wft.Misidentification=waypoint.PointExtParams.Misidentification;
            wft.MonsterTag = waypoint.PointExtParams.MonsterTag;
            wft.EnableMonsterLootSplit = waypoint.PointExtParams.EnableMonsterLootSplit;
            // 奖励结束检测是点位级参数，转换后必须随对应战斗点传入处理器。
            wft.AutoFight = waypoint.PointExtParams.AutoFight;
            return wft;
        }).ToList();

        // 按照WaypointType.Teleport.Code切割数组
        var result = new List<List<WaypointForTrack>>();
        var tempList = new List<WaypointForTrack>();
        foreach (var waypoint in allList)
        {
            if (waypoint.Type == WaypointType.Teleport.Code)
            {
                if (tempList.Count > 0)
                {
                    result.Add(tempList);
                    tempList = new List<WaypointForTrack>();
                }
            }

            tempList.Add(waypoint);
        }

        result.Add(tempList);

        return result;
    }

    // 配置组和房主下发值保存在本轮副本中，不能从全局设置重新取值。
    private AutoHoeing.AutoHoeingConfig EffectiveHoeingConfig => MultiplayerCoordinator?.EffectiveConfig
        ?? TaskContext.Instance().Config.AutoHoeingConfig;

    internal int GetKazuhaApproachSteps()
    {
        var steps = EffectiveHoeingConfig.KazuhaSecondApproachMaxSteps;
        return steps is >= 1 and <= 30 ? steps : 6;
    }

    /// <summary>
    /// 自动同步模式（route-variant-sync-by-logical-id spec / R4）：现有 SyncPointResolver + Old_Sync_Id_Format。
    /// 行为与改动前完全一致。
    /// </summary>
    private void BuildSyncPointMapAuto(PathingTask task, List<List<WaypointForTrack>> waypointsList)
    {
        var resolver = new SyncPointResolver();
        var minDist = EffectiveHoeingConfig.SyncPointMinDistance;
        int totalFightPoints = 0;
        int mappedSyncPoints = 0;
        for (int listIdx = 0; listIdx < waypointsList.Count; listIdx++)
        {
            var syncResult = resolver.ResolveWithIndex(waypointsList[listIdx], minDist);
            foreach (var (fightIdx, syncPointIdx, syncPoint) in syncResult)
            {
                totalFightPoints++;
                if (syncPoint != null && syncPointIdx >= 0)
                {
                    var key = listIdx * 10000 + syncPointIdx;
                    var syncId = $"{task.FileName}_{listIdx}_{fightIdx}";
                    _syncPointMap[key] = syncId;
                    mappedSyncPoints++;
                    var isImmediate = syncPointIdx == fightIdx;
                    Logger.LogDebug("[联机] 路线段{ListIdx} 战斗点{FightIdx} → 集合点索引{SyncIdx}{Immediate}: {SyncId}",
                        listIdx, fightIdx, syncPointIdx,
                        isImmediate ? "（传送后立即等待）" : "",
                        syncId);
                }
                else
                {
                    Logger.LogDebug("[联机] 路线段{ListIdx} 战斗点{FightIdx} → 无集合点（跳过同步）", listIdx, fightIdx);
                }
            }
        }
        Logger.LogInformation("[联机] 路线 {Name} 预计算完成（自动模式）：{Total} 个战斗点，{Mapped} 个有集合点",
            task.FileName, totalFightPoints, mappedSyncPoints);

        Logger.LogInformation("[联机] 传送必同步已启用（默认），为所有传送点生成同步点");
        int teleportSyncCount = 0;
        for (int listIdx = 0; listIdx < waypointsList.Count; listIdx++)
        {
            for (int wpIdx = 0; wpIdx < waypointsList[listIdx].Count; wpIdx++)
            {
                if (waypointsList[listIdx][wpIdx].Type == "teleport")
                {
                    var key = listIdx * 10000 + wpIdx;
                    if (!_syncPointMap.ContainsKey(key))
                    {
                        var syncId = $"{task.FileName}_tp_{listIdx}_{wpIdx}";
                        _syncPointMap[key] = syncId;
                        teleportSyncCount++;
                        Logger.LogDebug("[联机] 路线段{ListIdx} 传送点{WpIdx} → 传送同步点: {SyncId}",
                            listIdx, wpIdx, syncId);
                    }
                }
            }
        }
        Logger.LogInformation("[联机] 传送点必同步：新增 {Count} 个传送同步点", teleportSyncCount);
    }

    /// <summary>
    /// 手动同步模式（route-variant-sync-by-logical-id spec / R3）：按显式 SyncPointId 标记 + LogicalRouteId 拼 syncId。
    /// 战斗 syncId 不含任何 fightIdx / wpIdx 索引，A、B 变体可任意调整 waypoint 数量与走法。
    /// 传送 syncId 仍按 (listIdx, wpIdx) 顺序自动编号，作者负责 A/B 变体传送序列一致。
    /// </summary>
    private void BuildSyncPointMapManual(PathingTask task, List<List<WaypointForTrack>> waypointsList)
    {
        // R3.6 + hoeing-variant-route 死等修复：LogicalRouteId 为空时的 fallback 命名空间。
        // 旧实现直接用 task.FileName（带 _a/_b 后缀和 .json），导致同一逻辑路线的不同变体
        // 或不同目录布局（变体子文件夹 vs 扁平 pathing 目录）下命名空间不一致 → syncId 永不相等 → 死等。
        // 改用 StripBaseNameAnyVariant 归一化到统一基名，使 fallback 命名空间与
        // BuildFromFilePath 派生的 LogicalRouteId（基名）一致，保证跨玩家/跨变体 syncId 对齐。
        string idNamespace = string.IsNullOrEmpty(task.LogicalRouteId)
            ? BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.RouteVariantNaming.StripBaseNameAnyVariant(task.FileName)
            : task.LogicalRouteId;
        bool isFallback = string.IsNullOrEmpty(task.LogicalRouteId);

        int markedSyncPoints = 0;
        int teleportSyncCount = 0;

        for (int listIdx = 0; listIdx < waypointsList.Count; listIdx++)
        {
            var waypoints = waypointsList[listIdx];
            for (int wpIdx = 0; wpIdx < waypoints.Count; wpIdx++)
            {
                var wp = waypoints[wpIdx];
                var key = listIdx * 10000 + wpIdx;

                if (!string.IsNullOrEmpty(wp.SyncPointId))
                {
                    var syncId = $"{idNamespace}_{wp.SyncPointId}";    // R3.1 / R3.2
                    _syncPointMap[key] = syncId;
                    markedSyncPoints++;
                    Logger.LogDebug("[联机] 路线段{ListIdx} waypoint{WpIdx} 显式同步点: {SyncId}{Fb}",
                        listIdx, wpIdx, syncId, isFallback ? "（fallback FileName 命名）" : "");
                }
                else if (wp.Type == "teleport")
                {
                    if (!_syncPointMap.ContainsKey(key))
                    {
                        var syncId = $"{idNamespace}_tp_{listIdx}_{wpIdx}";   // R3.4
                        _syncPointMap[key] = syncId;
                        teleportSyncCount++;
                        Logger.LogDebug("[联机] 路线段{ListIdx} 传送点{WpIdx} → 传送同步点: {SyncId}{Fb}",
                            listIdx, wpIdx, syncId, isFallback ? "（fallback FileName 命名）" : "");
                    }
                }
            }
        }

        Logger.LogInformation("[联机] 路线 {Name} 预计算完成（手动模式{Mode}）：{Marked} 个显式同步点，{Tp} 个传送同步点",
            task.FileName,
            isFallback ? "/Fallback" : "",
            markedSyncPoints, teleportSyncCount);
    }
    public Task<bool> TryPartyHealing(CombatScenes? combatScenes = null, PathingPartyConfig? partyConfig = null)
        => TryPartyHealingCore(combatScenes, partyConfig, waitForCompletion: false);

    private async Task<bool> TryPartyHealingCore(CombatScenes? combatScenes, PathingPartyConfig? partyConfig, bool waitForCompletion)
    {
        if (_combatScenes is null)
        {
            if (combatScenes is null)
            {
                Logger.LogWarning("回血失败，未获取到战斗场景");
                return false; 
            }
            _combatScenes = combatScenes;
        }

        if (_combatScenes is null)
        {
            Logger.LogWarning("回血失败，未获取到战斗场景2");
            return false; 
        }

        if (partyConfig is not null)
        {
            PartyConfig = partyConfig;
        }
        
        var avatars = _combatScenes.GetAvatars();

        // 联机回血走独立路径，不进入下方单机检测循环（关注点分离）：
        // 联机最多前台 + 后台两个角色，回血角色由用户通过 RecoverAvatarIndex 指定。
        // 直接切到该角色放 Q（跳过会在联机布局下错位的 AvatarQSkillAsync 检测），
        // fire-and-forget 不阻塞主流程；空放（无 Q 能量）无害。单机完全不受影响。
        var isInMultiGame = _combatScenes.CurrentMultiGameStatus?.IsInMultiGame == true;
        if (MultiplayerRecoverBurstDecisions.ShouldSkipQDetectionAndDirectBurst(isInMultiGame, PartyConfig.RecoverAvatarIndex)
            && int.TryParse(PartyConfig.RecoverAvatarIndex, out var recoverIdx))
        {
            var recoverAvatar = _combatScenes.SelectAvatar(recoverIdx);
            var burst = Task.Run(async () =>
            {
                try
                {
                    if (recoverAvatar != null && recoverAvatar.TrySwitch2())
                    {
                        Logger.LogWarning("[联机] 直接切换到指定回血角色 {Name}（索引 {Idx}）放 Q", recoverAvatar.Name, recoverIdx);
                        InputHub.Foreground.SimulateAction(GIActions.ElementalBurst);
                        await Delay(2000, ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 寻路取消导致的正常中断，无需处理。
                }
                catch (Exception ex)
                {
                    // 异步回血失败不应让主流程崩溃，记录告警便于排查（禁止静默吞）。
                    Logger.LogWarning(ex, "[联机] 直接放Q回血异步执行异常");
                }
            }, ct);
            // 采集与仅切人恢复均需确认本次治疗结束，避免治疗动作与切人/神像操作争抢输入。
            if (Collection != null || waitForCompletion) await burst;
            await Delay(500, ct);
            return true;
        }

        foreach (var avatar in avatars)
        {
            if (avatar.Name == "白术")
            {
                if (avatar.TrySwitch())
                {
                    //1命白术能两次
                    InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                    await Delay(800, ct);
                    InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                    await Delay(800, ct);
                    await SwitchAvatar(PartyConfig.MainAvatarIndex);
                    await Delay(4000, ct);
                    return true;
                }

                break;
            }
            else if (avatar.Name == "希格雯")
            {
                if (avatar.TrySwitch())
                {
                    InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                    await Delay(11000, ct);
                    await SwitchAvatar(PartyConfig.MainAvatarIndex);
                    return true;
                }

                break;
            }
            else if (avatar.Name == "珊瑚宫心海")
            {
                if (avatar.TrySwitch())
                {
                    InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                    await Delay(500, ct);
                    //尝试Q全队回血
                    InputHub.Foreground.SimulateAction(GIActions.ElementalBurst);
                    //单人血只给行走位加血
                    await SwitchAvatar(PartyConfig.MainAvatarIndex);
                    await Delay(5000, ct);
                    return true;
                }
            }
            else if (avatar.Name == "爱可菲" || avatar.Name == "闲云" || avatar.Index.ToString() == PartyConfig.RecoverAvatarIndex)
            {
                // //获取出战角色
                // var avatarCurrent = _combatScenes.CurrentAvatar();
                // //计算出战角色在avatars队伍中的序号
                // var currentIndex = avatars.FirstOrDefault(a => a.Name == avatarCurrent)?.Index;
                // if (currentIndex == null) return false;
               
                var currentIndex = 0;
                using (var bitmap = CaptureToRectArea())
                {
                    if (PartyConfig.RecoverAvatarIndex != null)
                    {
                        var avatarCount = AvatarSwitchIndexDecisions.EffectiveAvatarCount(_combatScenes?.GetAvatars().Count);
                        for (int i = 1; i <= avatarCount; i++)
                        {
                            var avatar2 = _combatScenes.SelectAvatar(i);
                            if (avatar2.IsActive(bitmap))
                            {
                                currentIndex = i;
                            }
                        }
                    
                        // Logger.LogInformation("当前行走角色序号：{Index}", currentIndex);

                        if (currentIndex == 0)
                        {
                            return false;
                        } 
                        var num = _combatScenes.GetAvatars().Count();
                        List<int> useEqList = Enumerable.Range(1, num).ToList();
                        try
                        {
                            var qSkill = await AutoFightSkill.AvatarQSkillAsync(bitmap, useEqList, currentIndex);
                            if (qSkill.Contains(avatar.Index))
                            {
                                if (avatar.TrySwitch())
                                {
                                    InputHub.Foreground.SimulateAction(GIActions.ElementalBurst);
                                    await Delay(5000, ct);
                                    await SwitchAvatar(PartyConfig.MainAvatarIndex);
                                    return true;
                                }
                            }
                            else if ((avatar.Name == "爱可菲" || avatar.Name == "闲云") && qSkill.Contains(avatar.Index))
                            {
                                if (avatar.TrySwitch())
                                {
                                    InputHub.Foreground.SimulateAction(GIActions.ElementalBurst);
                                    await Delay(5000, ct);
                                    await SwitchAvatar(PartyConfig.MainAvatarIndex);
                                    return true;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError("尝试识别元素爆发技能失败，原因：{Ex}", ex.Message);
                        }
                    }
                }
            }
        }

        return false;
    }

    // 团购只在没有完成治疗或新画面仍低血时回神像。保留非团购入口的原有判定。
    internal static bool NeedsHealingFallback(bool collecting, bool attempted, bool stillLow)
        => !attempted || (collecting ? stillLow : !stillLow);

    private async Task<bool> NeedsHealingFallbackAsync(bool switchOnly)
    {
        var attempted = await TryPartyHealingCore(null, null, waitForCompletion: switchOnly);
        if (switchOnly) return true; // 仅切人分支随后统一确认实际健康出战角色。
        using var regionAfterHeal = attempted ? CaptureToRectArea() : null;
        return NeedsHealingFallback(Collection != null, attempted, regionAfterHeal != null && Bv.CurrentAvatarIsLowHp(regionAfterHeal));
    }

    internal static bool RecoverAtArrival(bool teapot, string? waypointType) => teapot &&
        (waypointType == WaypointType.Path.Code || waypointType == WaypointType.Target.Code);

    internal static bool CanRecoverAtWaypoint(RecoverTiming timing, string? waypointType)
        => timing != RecoverTiming.Never && (timing != RecoverTiming.OnlyTeleport || waypointType == WaypointType.Teleport.Code);

    private async Task RecoverWhenLowHp(WaypointForTrack waypoint,bool switchOnly = false)
    {
        if (!CanRecoverAtWaypoint(PartyConfig.RecoverTiming, waypoint.Type)) return;
        using var region = CaptureToRectArea(ReleaseContinuousForwardHandoff);
        bool lowHp = Bv.CurrentAvatarIsLowHp(region);
        if (_continuousForwardHandoff.Pending && (lowHp || !Bv.IsInMainUi(region))) ReleaseContinuousForwardHandoff();
        await DrainContinuousForwardCleanupAsync();
        switchOnly &= PartyConfig.AutoEatEnabled;
        if (lowHp && await NeedsHealingFallbackAsync(switchOnly))
        {
            if (switchOnly)
            {
                // 吃药开关下的仅切人策略：实际找到健康出战位才算完成，失败时不进入永远不累积的吃药阶段。
                if (await SurvivalAvatarSwitchService.TrySwitchToHealthyAvatarAsync(_combatScenes, PartyConfig, ct,
                        index => SwitchAvatar(index))) return;
                ct.ThrowIfCancellationRequested();
                Logger.LogWarning("地图追踪：红血仅切角色，未找到可确认健康的出战角色，前往七天神像");
                InputHub.ReleaseAll();
                PathingConditionConfig.RecoverSuppressed = true;
                await TpStatueOfTheSeven(switchOnly: true, requireLoadingScreen: true);
                throw new RetryException("红血切人恢复失败，神像回血后重试路线");
            }

            Logger.LogInformation("当前角色血量过低，开始分级恢复（已尝试 {Count} 次）", PathingConditionConfig.AutoEatCount);

            // 红血生存切人（低血量生存切人域 → SurvivalAvatarSwitchService）：
            // 仍低血 → 行走位优先 / 轮换避万叶切人；无路可切时交由下方神像兜底。
            // PR 公版：公版 RecoverWhenLowHp 无此步，仅需插入此一行调用 + 零冲突新文件。
            await SurvivalAvatarSwitchService.TrySwitchWhenStillLowHpAsync(_combatScenes, PartyConfig, ct,
                index => SwitchAvatar(index));
            
            // 死亡/复苏确认弹窗处理（低血量生存域 → SurvivalAvatarSwitchService）
            await SurvivalAvatarSwitchService.TryHandleDeathConfirmPopupAsync(ct);
            
            // 联机模式：低血量去七天神像，由后续 RetryException 处理 Reviving 上报（带 targetProgress）
            // 这里不上报，避免覆盖 targetProgress 为 -1
            await TpStatueOfTheSeven(requireLoadingScreen: true);
            if (!AutoEatRecoveryDecisions.ShouldRetryRoute(PathingConditionConfig.AutoEatCount)) return;
            throw new RetryException("回血完成后重试路线-1");
        }
        else if (_fightRevivalPoint == null && Bv.ClickIfInReviveModal(region, ct))
        {
            ReleaseContinuousForwardHandoff();
            await DrainContinuousForwardCleanupAsync();
            if (await Bv.WaitForMainUi(ct))
            {
                Logger.LogInformation("复苏完成-1");
            }
            else
            {
                Logger.LogWarning("复苏未生效，界面未回到主界面");
            }

            await Delay(4000, ct);
            // 联机模式：复苏后去七天神像，由后续 RetryException 处理 Reviving 上报
            await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true);
            if (!AutoEatRecoveryDecisions.ShouldRetryRoute(PathingConditionConfig.AutoEatCount)) return;
            throw new RetryException("回血完成后重试路线-2");
        }
    }
    
    private async Task<bool> RecoverFailedTravelReviveAsync(Avatar target, int previousCount, bool targetConfirmed, ImageRegion frame)
    {
        int count = PathingConditionConfig.AutoEatCount;
        if (AutoFightTask.FightStatusFlag || targetConfirmed || !AutoEatRecoveryDecisions.ShouldGoStatue(count)) return targetConfirmed;
        if (!AutoEatRecoveryDecisions.ShouldRecoverFailedTravelRevive(false, previousCount, count, targetConfirmed,
                count <= previousCount && Bv.IsInRevivePrompt(frame))) return false;

        // 等最后一次用药/切换动画刷新，避免已恢复却仍用旧画面触发神像。
        await Delay(400, ct);
        ct.ThrowIfCancellationRequested();
        if (AutoFightTask.FightStatusFlag || !AutoEatRecoveryDecisions.ShouldGoStatue(PathingConditionConfig.AutoEatCount)) return false;
        using var recheck = CaptureToRectArea();
        if (Bv.IsInMainUi(recheck))
        {
            if (target.IsActive(recheck)) return true;
            // 复苏可能已成功但仍是原角色出战。只再发一次有界切换，不重新开启吃药预算。
            target.TrySwitch(3, needLog: false);
            await Delay(100, ct);
            using var finalFrame = CaptureToRectArea();
            if (Bv.IsInMainUi(finalFrame) && target.IsActive(finalFrame)) return true;
        }
        ct.ThrowIfCancellationRequested();
        if (AutoFightTask.FightStatusFlag || !AutoEatRecoveryDecisions.ShouldGoStatue(PathingConditionConfig.AutoEatCount)) return false;
        InputHub.ReleaseAll();
        PathingConditionConfig.RecoverSuppressed = true;
        Logger.LogWarning("地图追踪：复苏尝试达到上限（{Count} 次）且切换未确认，前往七天神像", count);
        await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true);
        throw new RetryException("赶路复苏失败，神像恢复后重试路线");
    }

    private async Task TpStatueOfTheSeven(bool switchOnly = false, bool requireLoadingScreen = false,
        bool forceStatue = false, bool confirmArrival = false)
    {
        // return-to-point-suspend-during-revival-teleport spec：
        // 进入神像传送即置位标志，使两条"战斗中回点"后台循环 return 终止本场回点循环，
        // 避免把刚传送到神像的角色又拉回战斗点。传送后角色必定不回战斗点，本循环已无意义，
        // 故直接终止；回点能力由下一场战斗重新启动的新循环恢复。finally 复位保证任何退出路径
        //（正常 / RetryException / 取消）都不会让标志永久悬挂。该方法是所有"去七天神像"的唯一
        // 收口点（单机 + 联机共用），故在此置位天然覆盖两种模式。详见 design.md 改动 5 / Property 4。
        AutoFightTask.IsTeleportingToStatue = true;
        try
        {
            await TpStatueOfTheSevenCore(switchOnly, requireLoadingScreen, forceStatue, confirmArrival);
        }
        finally
        {
            AutoFightTask.IsTeleportingToStatue = false;
        }
    }

    private async Task TpStatueOfTheSevenCore(bool switchOnly, bool requireLoadingScreen, bool forceStatue,
        bool confirmArrival)
    {
        // 线路重试模式 v2（hoeing-multiplayer-route-retry-mode §0）：forceStatue=true 时跳过"嗑药分级恢复"
        // （原逻辑第 1 次只嗑小道具就 return，走不到下方传送神像）→ 直接传送神像满血，保证"全员回神像重跑"落地。

        // === 方案 B：有界轮询等强制复活结束、角色恢复可控（再开图传送）===
        // 点复苏后角色被强制复活动画锁定约 5~10 秒，期间按 M 开不了大地图。
        // 判据：能成功打开大地图 = 已可控。轮询按 M 试开图，成功即 ESC 关掉（让下方正常流程重新干净开图），
        // 封顶 12 秒超时也继续（不卡死，由后续 CheckInBigMapUi 重试兜底）。仅 forceStatue（retry-mode 复苏）路径生效。
        if (forceStatue)
        {
            var __waitStart = DateTime.UtcNow;
            const int __maxWaitMs = 12000;
            bool __controllable = false;
            while ((DateTime.UtcNow - __waitStart).TotalMilliseconds < __maxWaitMs)
            {
                using (var __probe = CaptureToRectArea())
                {
                    if (Bv.IsInBigMapUi(__probe)) { __controllable = true; break; }
                }
                InputHub.Foreground.SimulateAction(GIActions.OpenMap);
                await Delay(700, ct);
                using (var __probe2 = CaptureToRectArea())
                {
                    if (Bv.IsInBigMapUi(__probe2)) { __controllable = true; break; }
                }
                // 未开出地图（仍在强制复活动画中）→ 关掉可能的半开状态，等一会再试
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                await Delay(800, ct);
            }
            if (__controllable)
            {
                Logger.LogInformation("[联机][重试模式] 强制复活结束、角色已可控（大地图可打开），耗时约 {S}s，开始传送神像",
                    (int)(DateTime.UtcNow - __waitStart).TotalSeconds);
                // ESC 关掉大地图，让下方正常流程（复苏弹窗检查 + CheckInBigMapUi）从干净状态重新开图
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                await Delay(500, ct);
            }
            else
            {
                Logger.LogWarning("[联机][重试模式] 等待强制复活结束超时（{Ms}ms），仍继续尝试传送神像（由开图重试兜底）", __maxWaitMs);
            }
        }

        // Logger.LogInformation("AutoEatCount111 {text}",PathingConditionConfig.AutoEatCount);
        if (AutoEatRecoveryDecisions.ShouldEnterGadgetPhase(PartyConfig.AutoEatEnabled, PathingConditionConfig.AutoEatCount,
                switchOnly, forceStatue, PathingConditionConfig.RecoverSuppressed))
        {
            if (DateTime.UtcNow > PathingConditionConfig.LastEatTime.AddSeconds(1.5))
            {
                InputHub.ReleaseAll();
                PathingConditionConfig.LastEatTime = DateTime.UtcNow;
                if (AutoEatRecoveryDecisions.ShouldFireGadgetThisTick(PathingConditionConfig.AutoEatCount))
                {
                    Logger.LogWarning("自动吃药：尝试使用小道具恢复-2");
                    InputHub.Foreground.SimulateAction(GIActions.QuickUseGadget);
                }
                PathingConditionConfig.AutoEatCount++;
                Logger.LogInformation("自动吃药：检测到红血，尝试恢复-3 {t}", PathingConditionConfig.AutoEatCount);
                
                using (var bitmap = CaptureToRectArea())
                {
                    var confirmRectArea = bitmap.Find(AutoFightAssets.Get(bitmap).ConfirmRa);
                    if (!confirmRectArea.IsEmpty())
                    {
                        InputHub.ReleaseAll();
                        confirmRectArea.Click();
                        await Task.Delay(399, ct);
                        confirmRectArea.ClickTo(-100, 0);
                        await Task.Delay(300, ct);
                        InputHub.Foreground.SimulateAction(GIActions.QuickUseGadget); 
                        await Task.Delay(500, ct);
                        // PathingConditionConfig.AutoEatCount++;
                    }
                }
            }
            else
            { 
                using (var bitmap = CaptureToRectArea())
                {
                    if (Bv.IsInRevivePrompt(bitmap))
                    {
                        PathingConditionConfig.AutoEatCount++;
                        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                    }
                }
                Logger.LogWarning("自动吃药：距离上次吃药时间过小，等待重试-3");
            }
            if(!AutoEatRecoveryDecisions.ShouldRetryRoute(PathingConditionConfig.AutoEatCount))return;
        }

        using (var bitmap = CaptureToRectArea())
        {
            if (Bv.IsInRevivePrompt(bitmap))
            {
                Logger.LogInformation("复苏弹窗出现，尝试复苏-4");
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                await Task.Delay(500, ct);
            }
        }

        // 仅真正进入神像传送阶段后记录，避免把仅切人/吃药尝试写成已开始传送。
        Logger.LogInformation("地图追踪：开始传送七天神像（恢复计数 {Count}）", PathingConditionConfig.AutoEatCount);
        WorldStateMonitor?.BeginTeleportSuppression();
        try
        {
            var tpTask = new TpTask(ct);
            if (MultiplayerCoordinator != null)
            {
                _routePositionScope = null;
                prePosition = default;
                _prePositionMapKey = string.Empty;
            }
            await RunnerContext.Instance.StopAutoPickRunTask(async () => await tpTask.TpToStatueOfTheSeven(requireLoadingScreen, confirmArrival || _fightRevivalPoint != null), 5);
        }
        finally
        {
            WorldStateMonitor?.EndTeleportSuppression();
        }
        PartyConfig.MainAvatarIndex = PathingConditionConfig.InitialMainAvatarIndex;
        Logger.LogInformation("血量恢复完成。【设置】-【七天神像设置】可以修改回血相关配置-k {t}。",PathingConditionConfig.AutoEatCount);
        await FinishFightRevivalHandoffAsync(checkFrame: false, alreadyAtStatue: true);
    }

    /// <summary>
    /// 尝试自动领取派遣奖励，
    /// </summary>
    /// <returns>是否可以领取派遣奖励</returns>
    private async Task<bool> TryGetExpeditionRewardsDispatch(TpTask? tpTask = null)
    {
        if (tpTask == null)
        {
            tpTask = new TpTask(ct);
        }
        
        // 最小5分钟间隔
        if (_combatScenes?.CurrentMultiGameStatus?.IsInMultiGame == true || (DateTime.UtcNow - _lastGetExpeditionRewardsTime).TotalMinutes < 5 || PartyConfig.DisableAutoFetchDispatch)
        {
            return false;
        }

        using (var bitmap = CaptureToRectArea())
        {
            if (bitmap.Find(AutoFightAssets.Get(bitmap).PRa).IsExist())
            {
                return false;
            }
        }

        //打开大地图操作
        await tpTask.OpenBigMapUi();
        bool changeBigMap = false;
        string adventurersGuildCountry =
            TaskContext.Instance().Config.OtherConfig.AutoFetchDispatchAdventurersGuildCountry;
        if (!RunnerContext.Instance.isAutoFetchDispatch && adventurersGuildCountry != "无" && !string.IsNullOrEmpty(adventurersGuildCountry))
        {
            using var ra1 = CaptureToRectArea();
            var textRect = new Rect(60, 20, 160, 260);
            using var textMat = new Mat(ra1.SrcMat, textRect);
            string text = OcrFactory.Paddle.Ocr(textMat);
            if (text.Contains("探索派遣奖励"))
            {
                changeBigMap = true;
                Logger.LogInformation("开始自动领取派遣任务！");
                try
                {
                    RunnerContext.Instance.isAutoFetchDispatch = true;
                    await RunnerContext.Instance.StopAutoPickRunTask(
                        async () => await new GoToAdventurersGuildTask().Start(adventurersGuildCountry, ct, null, true),
                        5);
                    Logger.LogInformation("自动领取派遣结束，回归原任务！");
                }
                catch (Exception e)
                {
                    Logger.LogInformation("未知原因，发生异常，尝试继续执行任务！");
                }
                finally
                {
                    RunnerContext.Instance.isAutoFetchDispatch = false;
                    _lastGetExpeditionRewardsTime = DateTime.UtcNow; // 无论成功与否都更新时间
                }
            }
        }

        return changeBigMap;
    }

    private async Task HandleTeleportWaypoint(WaypointForTrack waypoint, WaypointForTrack? lastWaypoint = null, string? fastSyncId = null)
    {
        WorldStateMonitor?.BeginTeleportSuppression();
        try
        {
            var forceTp = waypoint.Action == ActionEnum.ForceTp.Code;
            TpTask tpTask = new TpTask(ct);
            await TryGetExpeditionRewardsDispatch(tpTask);
            var (tpX, tpY) = await tpTask.Tp(waypoint.GameX, waypoint.GameY, waypoint.MapName, forceTp, requireLoadingScreen: true, fastSyncId: fastSyncId);
            var (tprX, tprY) = MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod)
                .ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f((float)tpX, (float)tpY));
            Navigation.SetPrevPosition(tprX, tprY); // 通过上一个位置直接进行局部特征匹配
            // 同步刷新 PathExecutor 的 prePosition / _prePositionUpdateTime / _prePositionMapKey 三件套，
            // 避免 TP 后第一帧识别失败时 GetPositionAndTime 的 previousDetectedPoint 兜底取到 TP 之前的 stale 坐标。
            // 详见 .kiro/specs/pathexecutor-teleport-fresh-position-fallback-fix/design.md §Fix Implementation 改动 3。
            prePosition = new Point2f(tprX, tprY);
            _prePositionUpdateTime = DateTime.UtcNow;
            _prePositionMapKey = $"{waypoint.MapName}|{waypoint.MapMatchMethod}";
            _routePositionScope = null; // 真传送（含同图）后以新的传送点为搜索种子。
            await Delay(500, ct); // 多等一会
            //如果前后地图不同
        }
        finally
        {
            WorldStateMonitor?.EndTeleportSuppression();
        }
    }

    public Task FaceTo(WaypointForTrack waypoint) => FaceTo(waypoint, default);

    private async Task FaceTo(WaypointForTrack waypoint, Point2f teleportOrigin)
    {
        Point2f position;
        using (var screen = CaptureToRectArea())
        {
            if (teleportOrigin != default && ReturnPositionScope == null && GetRoutePositionScope(waypoint) is { } scope)
                (position, _) = await ReadTrustedMovementAsync(scope, screen, waypoint, true, null, teleportOrigin);
            else
                position = await GetPosition(screen, waypoint);
        }

        // 零坐标防呆（Requirement 4）：开启且本帧 (0,0)（识别失败）时，用上一帧有效坐标算朝向，
        // 避免把 (0,0) 当真实坐标算出"从地图原点指向目标"的错误朝向。默认关闭 = 现状行为。
        var guardEnabled = TaskContext.Instance().Config.MiniMapMatchTuningConfig?.ZeroCoordGuardEnabled
                           ?? MiniMapMatchTuningConfig.DefaultZeroCoordGuardEnabled;
        var (effectivePosition, skip) = ZeroCoordGuard.ResolveOrientationPosition(position, prePosition, guardEnabled);
        if (skip)
        {
            Logger.LogInformation("[零坐标防呆] 本帧坐标(0,0)且无有效上一帧，跳过朝向更新");
            return;
        }

        var targetOrientation = Navigation.GetTargetOrientation(waypoint, effectivePosition);
        Logger.LogDebug("朝向点，位置({x2},{y2})", $"{waypoint.GameX:F1}", $"{waypoint.GameY:F1}");
        await WaitUntilRotatedTo(targetOrientation, 2);
        await Delay(500, ct);
    }

    public DateTime moveToStartTime;

    public Task MoveTo(WaypointForTrack waypoint, bool isGetOut = true, PathingTask? task = null,
        Waypoint? nextWaypoint = null, double? nextDistance = null, int retryDis = 4, bool isPoint = true,
        double? closeDistance = null, string? fastSyncId = null, WaypointForTrack? fastSyncWaypoint = null,
        bool escapeClimbOnReturn = false, double? returnMoveBudgetSeconds = null)
        => MoveToCore(null, waypoint, isGetOut, task, nextWaypoint, nextDistance, retryDis, isPoint, closeDistance,
            fastSyncId, fastSyncWaypoint, escapeClimbOnReturn, returnMoveBudgetSeconds);

    private async Task MoveToCore(Action<Point2f>? observePickupPosition, WaypointForTrack waypoint, bool isGetOut = true,
        PathingTask? task = null, Waypoint? nextWaypoint = null, double? nextDistance = null, int retryDis = 4,
        bool isPoint = true, double? closeDistance = null, string? fastSyncId = null, WaypointForTrack? fastSyncWaypoint = null,
        bool escapeClimbOnReturn = false, double? returnMoveBudgetSeconds = null,
        bool moveBeforeMainAvatarConfirmation = false, TrustedMiniMapPosition? trustedPosition = null,
        bool allowContinuousForwardHandoff = false, WaypointForTrack? continuousMovementTarget = null, bool relocalizeAtEntry = false,
        PickupWaypointProgress? approachPickup = null)
    {
        await DrainContinuousForwardCleanupAsync();
        trustedPosition ??= isPoint ? GetRoutePositionScope(waypoint) : ReturnPositionScope;
        var relay = isPoint && !PartyConfig.UseNewHurrySystem && _teapotRelay is { } configuredRelay
            && ResolveRelayCandidates(configuredRelay).Length > 0 ? configuredRelay : null;
        var originalMove = waypoint.MoveMode;
        bool keepForward = CanClaimContinuousForwardAtEntry(waypoint, isPoint, moveBeforeMainAvatarConfirmation);
        if (keepForward && (_continuousForwardHandoff.StartupOwner is { } owner &&
                (!TeapotRelayDecisions.GroundTravel(originalMove) &&
                    !(originalMove == MoveModeEnum.Walk.Code && owner.Bridges(waypoint, _continuousForwardHandoff.ActiveAvatar)) || (owner.RelayManaged
                    ? relay == null || relay.LastActive != _continuousForwardHandoff.ActiveAvatar
                    : relay != null || _hurryOnAvatar != _continuousForwardHandoff.ActiveAvatar ||
                      owner.GroundStartupRole == null && _continuousForwardHandoff.LegacyVaresa == null)) ||
            _continuousForwardHandoff.LegacyVaresa != null && (relay != null || _hurryOnAvatar != "瓦雷莎")))
        {
            ReleaseContinuousForwardHandoff();
            keepForward = false;
        }
        await DrainContinuousForwardCleanupAsync();
        if (!keepForward && relay?.LastActive == "瓦雷莎") ResetVaresaTravel(relay.Record("瓦雷莎"));
        bool bridgeAllowed = !relocalizeAtEntry && allowContinuousForwardHandoff && ContinuousTeapot && nextWaypoint is WaypointForTrack target &&
            SamePositionSpace(waypoint, target) && !CanUseWaypointPickup(target) &&
            (MultiplayerCoordinator == null || _wpIdxToSyncIdCache?.ContainsKey(CurWaypoint.Item1 + 1) != true);
        var previousPoint = bridgeAllowed ? PreviousMovementWaypoint() as WaypointForTrack : null;
        var following = CurWaypoints.Item2 is { } points && CurWaypoint.Item1 + 2 < points.Count ? points[CurWaypoint.Item1 + 2] : null;
        var bridgeRole = relay?.LastActive ?? _hurryOnAvatar;
        bool walkBridge = bridgeAllowed && (originalMove == MoveModeEnum.Walk.Code
            ? previousPoint != null && SamePositionSpace(previousPoint, waypoint) &&
                ContinuousTravelDecisions.WalkBetweenTravelPoints(previousPoint, waypoint, nextWaypoint, bridgeRole)
            : following is WaypointForTrack afterWalk && SamePositionSpace(waypoint, afterWalk) &&
                (MultiplayerCoordinator == null || _wpIdxToSyncIdCache?.ContainsKey(CurWaypoint.Item1 + 2) != true) &&
                ContinuousTravelDecisions.WalkBetweenTravelPoints(waypoint, nextWaypoint, afterWalk, bridgeRole));
        bool mavuikaBridge = bridgeAllowed && (relay == null ? _hurryOnAvatar == "玛薇卡" : ResolveRelayCandidates(relay).Contains("玛薇卡")) &&
            ContinuousTravelDecisions.CanBridgeMavuika(waypoint, nextWaypoint, _MwkFly) &&
            !RelayTurnTooSharp(waypoint, nextWaypoint, "玛薇卡");
        if (mavuikaBridge) continuousMovementTarget = (WaypointForTrack)nextWaypoint!;
        bool carryWalk = isPoint && ContinuousTeapot && originalMove == MoveModeEnum.Walk.Code &&
            (keepForward || relay?.ContinueAtNextPoint == true) && PreviousMovementWaypoint() is WaypointForTrack prior &&
            SamePositionSpace(prior, waypoint) && (walkBridge || TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, prior, waypoint,
                Navigation.GetDistance(prior, new Point2f((float)waypoint.X, (float)waypoint.Y))));
        var keepHurryAvatar = relay?.ContinueAtNextPoint == true && (TeapotRelayDecisions.GroundTravel(originalMove) || carryWalk ||
            relay.LastActive == "玛薇卡" && TeapotRelayDecisions.CanTravel("玛薇卡", originalMove, _MwkFly));
        if (relay != null)
        {
            relay.ContinueAtNextPoint = false;
            if (!keepHurryAvatar && !keepForward) relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
        }
        var travelAvatar = relay == null && isPoint && !PartyConfig.UseNewHurrySystem && _hurryOnAvatar == "玛薇卡"
            ? _combatScenes?.SelectAvatar(_hurryOnAvatar) : null;
        bool soloStallManaged = relay == null && isPoint && !PartyConfig.UseNewHurrySystem &&
            TeapotRelayDecisions.Supported(_hurryOnAvatar) && (TeapotRelayDecisions.GroundTravel(originalMove) || carryWalk) &&
            _combatScenes?.SelectAvatar(_hurryOnAvatar) != null;
        if (soloStallManaged && !keepForward) _teapotSoloStall.Observe(0, 0, TimeSpan.Zero, false);
        await using var teapotState = new TeapotHurryOnState
        {
            SoloMavuika = IsSoloMavuikaHurry(travelAvatar), ManagedMavuika = travelAvatar != null,
            RelayManaged = relay != null, StallManaged = soloStallManaged, CarryWalk = carryWalk,
            MavuikaBridgeTarget = mavuikaBridge ? nextWaypoint : null, WalkBridgeTarget = walkBridge ? nextWaypoint : null,
            RelayCdProbe = relay?.CdProbe, RelayWaypoint = relay != null ? waypoint : null, RelayOriginalMove = originalMove,
            MovementToken = ct, ContinuousGroundMovement = isPoint && ContinuousTeapot && ContinuousTravelDecisions.GroundMove(originalMove)
        };
        if (teapotState.ContinuousGroundMovement && teapotState.ControlsHurryInput && (carryWalk || TeapotRelayDecisions.GroundTravel(originalMove)))
            PrepareGroundRoute(teapotState, waypoint, allowContinuousForwardHandoff);
        _relayActionPoint = teapotState.ControlsHurryInput || teapotState.ContinuousGroundMovement ? teapotState : null;
        bool soloMain = teapotState.SoloMavuika && int.TryParse(PartyConfig.MainAvatarIndex, out var mainSlot)
            && travelAvatar!.Index == mainSlot;
        bool fastReported = false;  // 抢报一次性短路 bool（fastsync-redesign-parameter-passing spec）
        // 战斗结束后小地图可能短暂消失，等待派蒙头像出现（小地图可见的标志）
        {
            using var checkScreen = keepForward ? CaptureToRectArea(ReleaseContinuousForwardHandoff) : CaptureToRectArea();
            if (!Bv.IsInMainUi(checkScreen))
            {
                if (keepForward) { ReleaseContinuousForwardHandoff(); keepForward = false; }
                await DrainContinuousForwardCleanupAsync();
                var waitStart = DateTime.UtcNow;
                var recovered = false;
                while ((DateTime.UtcNow - waitStart).TotalMilliseconds < 2000)
                {
                    await Delay(100, ct);
                    using var retryScreen = CaptureToRectArea();
                    if (Bv.IsInMainUi(retryScreen))
                    {
                        recovered = true;
                        break;
                    }
                }
                if (!recovered)
                {
                    Logger.LogWarning("等待主界面恢复超时(2000ms)，继续执行");
                }
            }
        }
        using var screen = keepForward && trustedPosition != null
            ? await CaptureContinuousForwardFrameAsync(trustedPosition, claimed: false)
            : keepForward ? CaptureToRectArea(ReleaseContinuousForwardHandoff) : CaptureToRectArea();
        long entryFrameTick = ArrivalFrameTick(screen);
        bool yellowBlood = IsPossessed(screen);
        if (keepForward && (!_continuousForwardHandoff.Pending || yellowBlood || !ForwardKeyDown() || !ContinuousEntryFrameSafe(screen)))
        {
            ReleaseContinuousForwardHandoff();
            keepForward = false;
        }
        await DrainContinuousForwardCleanupAsync();
        if (yellowBlood)
        {
            InvalidateTeapotTravel();
            _jumpFlySafetyPending = false;
        }
        // 续行首帧在水中时先游向下一点，避免行走位切换阻塞普通导航。
        bool swimmingAfterFailure = relocalizeAtEntry && SwimmingConfirm(screen);
        // 单机玛薇卡兼任行走位时由下方统一确认，不另发后台数字键。
        if (!swimmingAfterFailure && !yellowBlood && !keepForward && relay == null && (!soloMain || moveBeforeMainAvatarConfirmation)) _ = Task.Run(() =>
        {
            if (!string.IsNullOrEmpty(PartyConfig.MainAvatarIndex) && isPoint)
            {
                var idxStr = PartyConfig.MainAvatarIndex.Trim();
                if (int.TryParse(idxStr, out var idx) && idx >= 1 && idx <= 4)
                {
                    var vk = idx switch
                    {
                        1 => User32.VK.VK_1,
                        2 => User32.VK.VK_2,
                        3 => User32.VK.VK_3,
                        4 => User32.VK.VK_4
                    };
                    InputHub.Foreground.Keyboard.KeyPress(vk);
                }
                // 其它值：不按按键
            }
        }, ct);
        // 接力由实际出战及剩余距离决定，不在长路段入口先无条件切回行走位。
        if (!swimmingAfterFailure && !keepForward && !keepHurryAvatar && !yellowBlood && _combatScenes?.GetAvatars().Count > 1
            && (relay == null || !TeapotRelayDecisions.GroundTravel(originalMove)))
        {
            if (moveBeforeMainAvatarConfirmation && isPoint
                && int.TryParse(PartyConfig.MainAvatarIndex, out var mainIndex) && mainIndex is >= 1 and <= 4)
                Logger.LogInformation("【拾取达标】上一点已捡够，下一点先走：行走位 {Index} 由后台照常切换，本点不等待切人确认（目标 {X:F1},{Y:F1}）",
                    mainIndex, waypoint.GameX, waypoint.GameY);
            else if (soloMain)
                await EnsureSoloHurryAvatarAsync(travelAvatar!, teapotState, canSwitch: true);
            else
                await SwitchAvatar(PartyConfig.MainAvatarIndex, false, task, true);
        }

        // 传送后这里保留的是传送锚点；途中则使用同地图最近一次可信位置。
        // 单独保存，避免后续误识别或备用坐标过期把重定位的参考点一起清掉。
        var recoveryAnchor = _prePositionMapKey == $"{waypoint.MapName}|{waypoint.MapMatchMethod}"
            ? prePosition
            : default;
        // 正常交接已确认当前角色，不会切人；可信定位也复用这张实际出战图，无需再截一帧。
        using var afterSwitch = teapotState.RefreshFrame || (trustedPosition != null && !keepForward) ? CaptureToRectArea() : null;
        if (afterSwitch != null) entryFrameTick = ArrivalFrameTick(afterSwitch);
        teapotState.RefreshFrame = false;
        bool groundHurry = soloStallManaged || relay != null && (TeapotRelayDecisions.GroundTravel(originalMove) || carryWalk);
        bool guardGroundAir = groundHurry && ProtectTeapotFooting && MavuikaGroundAirGuard.Applies(waypoint, nextWaypoint, mavuikaBridge) &&
            (travelAvatar != null || relay != null && ResolveRelayCandidates(relay).Contains("玛薇卡"));
        teapotState.UseGroundAirGuard = guardGroundAir;
        if (!guardGroundAir || relocalizeAtEntry) _mavuikaGroundAir.Reset();
        var approach = isPoint && !PartyConfig.UseNewHurrySystem && ContinuousTravelDecisions.GroundMove(originalMove) &&
            !TeapotTravelStopDecisions.IsExplicitAirAction(waypoint)
            ? new TeapotApproachGuard() : null;
        bool positionMatched = false;
        Action<bool> observeMatch = matched =>
        {
            positionMatched = matched;
            if (!matched)
            {
                if (teapotState.TravelStop.Walking) BrakeWalkingReview(teapotState.TravelStop);
                teapotState.TravelDistance.Invalidate();
                approach?.Reset();
            }
        };
        var (position, additionalTimeInMs) = trustedPosition == null
            ? await GetPositionAndTime(afterSwitch ?? screen, waypoint, isPoint, observePickupPosition,
                recoveryAnchor: relocalizeAtEntry ? recoveryAnchor : default, observeMatch: observeMatch)
            : await ReadTrustedMovementAsync(trustedPosition, afterSwitch ?? screen, waypoint, isPoint, observePickupPosition);
        if (trustedPosition != null && position == default) return;
        if (relocalizeAtEntry && (!positionMatched || !TrustedMiniMapPosition.IsValid(position)))
        {
            // 失败后的首帧只接受实测位置，禁止拿旧坐标起步或直接执行下一点动作。
            for (int attempt = 0; attempt < 8 && (!positionMatched || !TrustedMiniMapPosition.IsValid(position)); attempt++)
            {
                await Delay(100, ct);
                await CheckMovementInterruptionAsync(isPoint);
                using var retry = CaptureToRectArea();
                entryFrameTick = ArrivalFrameTick(retry);
                (position, additionalTimeInMs) = await GetPositionAndTime(retry, waypoint, isPoint, observePickupPosition,
                    recoveryAnchor: recoveryAnchor, observeMatch: observeMatch);
            }
            if (!positionMatched || !TrustedMiniMapPosition.IsValid(position))
                throw new TravelPointFailure("续行时未能重新定位");
        }
        if (position != default && Navigation.GetDistance(waypoint, position) <= 500)
        {
            recoveryAnchor = position;
        }
        var targetOrientation = Navigation.GetTargetOrientation(waypoint, position);
        Logger.LogDebug("粗略接近途经点，位置({x2},{y2})", $"{waypoint.GameX:F1}", $"{waypoint.GameY:F1}");
        long entrySampleTick = Environment.TickCount64;
        bool incomingSprint = false;
        double? continuousNextDistance = continuousMovementTarget == null ? null :
            Navigation.GetDistance(waypoint, new Point2f((float)continuousMovementTarget.X, (float)continuousMovementTarget.Y));
        var previousMovement = approach != null && !relocalizeAtEntry ? PreviousMovementWaypoint() : null;
        bool allowPass = allowContinuousForwardHandoff && previousMovement is WaypointForTrack priorTrack &&
            nextWaypoint is WaypointForTrack nextTrack && SamePositionSpace(priorTrack, waypoint) && SamePositionSpace(waypoint, nextTrack);
        // 即使大转角拒绝交接，也保留短路段的半径上限，不放宽越点条件。
        double fallbackRadius = approach != null && continuousMovementTarget != null
            ? ContinuousTravelDecisions.ArrivalRadius(PartyConfig, null, false, previousMovement, waypoint, continuousMovementTarget)
            : 4;

        // 正常交接优先。仅在轨迹异常时复核本帧真实赶路状态，不凭配置或旧图标认定高速移动。
        bool TryBrakeApproach(ImageRegion frame, long tick, bool fresh, double? radius)
        {
            if (approach == null || teapotState.TravelStopRequested && !teapotState.ReviewingDuringNavigation) return false;
            bool eligible = fresh && ContinuousTravelDecisions.FreshArrivalFrame(tick, Environment.TickCount64) &&
                !yellowBlood && !teapotState.StallMovementPaused && !teapotState.StallCancelling &&
                !teapotState.StallSuppressSprint && !teapotState.IsFlyingIn && !teapotState.MwktiaoIn && ForwardKeyDown();
            double limit = radius ?? fallbackRadius;
            var action = approach.Observe(waypoint, previousMovement, position, tick, eligible, limit, allowPass);
            if (action == TeapotApproachAction.None || !ContinuousForwardFrameSafe(frame)) return false;
            // 轨迹决定制动，只有本帧已确认技能才进入技能退出复核。
            var role = groundHurry && ProtectTeapotFooting ? ReadContinuousActiveSkill(relay, teapotState, frame, tick) : null;
            if (!ContinuousTravelDecisions.FreshArrivalFrame(tick, Environment.TickCount64)) return false;
            ct.ThrowIfCancellationRequested();
            BrakeApproach(teapotState, action, limit, role != null);
            Logger.LogInformation("自动赶路：{Role} {Reason}，停车复核，剩余距离 {Distance:F1}", role ?? "普通移动",
                action == TeapotApproachAction.Passed ? "已穿过途经点" : "过冲或绕点，改为徒步靠近", Navigation.GetDistance(waypoint, position));
            return true;
        }

        // 已经越过多个密集路点时，先用上一路段携来的可信采样判断本点，再决定是否转向它。
        if (keepForward && _continuousForwardHandoff.Matches(waypoint) && ForwardKeyDown() && position != default &&
            additionalTimeInMs == 0 && (trustedPosition != null || positionMatched) &&
            (afterSwitch == null || ContinuousEntryFrameSafe(afterSwitch)))
        {
            ct.ThrowIfCancellationRequested();
            var priorSample = _continuousForwardHandoff.PriorSample(entrySampleTick);
            var priorSampleTick = _continuousForwardHandoff.SampleTick;
            incomingSprint = _continuousForwardHandoff.Sprinting && priorSample.HasValue;
            if (_continuousForwardHandoff.TryClaim(waypoint, out var legacy, out var startup))
            {
                if (legacy != null) teapotState.LegacyVaresa = legacy;
                startup?.TransferStartupTo(teapotState);
                ObserveVaresaMovement(relay, teapotState, afterSwitch ?? screen, position, entryFrameTick, true,
                    TeapotRelayDecisions.GroundTravel(originalMove) || carryWalk);
                if (TryPrepareContinuousForwardHandoff(relay, teapotState, waypoint, nextWaypoint, continuousMovementTarget,
                        position, priorSample, afterSwitch ?? screen, allowContinuousForwardHandoff, true, yellowBlood,
                        incomingSprint, priorSampleTick, entryFrameTick, out var entryRadius))
                {
                    if (relay != null) relay.ContinueAtNextPoint = teapotState.Bridges(continuousMovementTarget, relay.LastActive) ||
                    TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, continuousMovementTarget, continuousNextDistance);
                    return;
                }
                if (priorSample is { } from) approach?.Observe(waypoint, previousMovement, from, priorSampleTick, true, 4, false);
                if (TryBrakeApproach(afterSwitch ?? screen, entryFrameTick, true, entryRadius)) keepForward = false;
                else
                {
                    // 大转角必须在发送鼠标旋转之前制动；小转角沿用主循环的增量转向。
                    float turnLimit = (relay?.LastActive == "玛薇卡" || relay == null && _hurryOnAvatar == "玛薇卡") &&
                        ReadContinuousActiveSkill(relay, teapotState, afterSwitch ?? screen, entryFrameTick) == "玛薇卡" ? 60 : 90;
                    float? handoffDiff = CameraRotateService.TryRotateToApproach(_rotateTask, targetOrientation, afterSwitch ?? screen, turnLimit);
                    if (!handoffDiff.HasValue || Math.Abs(handoffDiff.Value) >= turnLimit)
                    {
                        StopUntrustedMovement();
                        await SettleStoppedContinuousInputAsync(teapotState);
                        keepForward = false;
                    }
                }
            }
            else keepForward = false;
        }
        else if (keepForward)
        {
            ReleaseContinuousForwardHandoff();
            keepForward = false;
        }
        await DrainContinuousForwardCleanupAsync();
        if (!keepForward && !teapotState.TravelStopRequested)
        {
            if (soloStallManaged) _teapotSoloStall.Observe(0, 0, TimeSpan.Zero, false);
            await WaitUntilRotatedTo(targetOrientation, 5);
            incomingSprint = false;
        }
        moveToStartTime = DateTime.UtcNow;
        var stuckWindow = new OrdinaryStuckWindow(DateTime.UtcNow);
        var jumpWindow = isPoint && isGetOut && ProtectTeapotFooting && originalMove == MoveModeEnum.Jump.Code &&
            waypoint.Type == WaypointType.Path.Code && string.IsNullOrEmpty(waypoint.Action) &&
            waypoint.PickupTargetCount == null && string.IsNullOrEmpty(waypoint.SyncPointId) ? new JumpApproachWindow() : null;
        var fastMode = false;
        var fastModeColdTime = DateTime.MinValue;
        var prevNotTooFarPosition = position;
        Point2f? lastContinuousSample = additionalTimeInMs == 0 && (trustedPosition != null || positionMatched) &&
            Environment.TickCount64 - entrySampleTick <= 500 ? position : null;
        long lastContinuousSampleTick = entrySampleTick;
        bool relocalizeNextFrame = false;
        int num = 0, distanceTooFarRetryCount = 0, consecutiveRotationCountBeyondAngle = 0;
        var distanceCount = 0;
        int fallbackPositionFailures = 0;
        double closestFightDistance = double.PositiveInfinity;
        var flyDelay = waypoint.MoveMode == MoveModeEnum.Fly.Code;
        bool? hurryOnBool = null;
        bool? runToDash = false;
        double distanceHalf = 0;
        bool dushed = true;

        // 新版赶路状态（跨帧保持 RotationStableCount）
        var hurryOnState = new HurryOnState();

        string nextAvatarIndexStop = "";
        Avatar? avatar = null;
        if (_combatScenes is not null)
        {
            avatar = _combatScenes.SelectAvatar(_hurryOnAvatar);
            
            var mainAvatarIndex = _combatScenes.SelectAvatar(PartyConfig.MainAvatarIndex);
            if (mainAvatarIndex != null)
            {
                if (mainAvatarIndex.Name == _hurryOnAvatar)
                {
                    nextAvatarIndexStop = (mainAvatarIndex.Index % 4 + 1).ToString(); 
                }
                else
                {
                    nextAvatarIndexStop = mainAvatarIndex.Index.ToString(); 
                }
            }
            else
            {
                 nextAvatarIndexStop = _combatScenes.SelectAvatar(1).Name == _hurryOnAvatar ? "2" : "1";
            }
        }
        
        //测试节点信息
        // Logger.LogWarning("赶路测试log:当前节点:({x2}),动作:({t1}),类型({t2}))", waypoint.Type, waypoint.Action, waypoint.MoveMode);
        // Logger.LogWarning("赶路测试log:Next节点:({x2}),动作:({t1}),间隔距离({x3}),类型({t2}))", nextWaypoint?.Type?? "null", nextWaypoint?.MoveMode ,nextWaypoint?.Action, (int)Math.Round(nextDistance.Value));

        // 公版赶路选瓦雷莎时帧间隔上限强制 50ms（夜魂疾冲的 E 窗口检测依赖高频帧）；茶包版及其他角色保持 100ms
        var moveLoopDelayMs = PartyConfig.UseNewHurrySystem && _hurryOnAvatar == "瓦雷莎" && avatar != null ? 50 : 100;

        // 按下w，一直走；瓦雷莎正常交接保持已按下的 W，不重发导致疾冲退出的按键。
        if (!flyDelay && teapotState.CanResumeForward && (!keepForward || !ForwardKeyDown()))
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
        
        while (!ct.IsCancellationRequested)
        {
            if (!_mavuikaGroundAir.Landing && teapotState.CanResumeForward && !teapotState.OrdinaryFallback && !teapotState.ReviewingDuringNavigation &&
                trustedPosition == null && !InputHub.Foreground.IsKeyDown(GIActions.MoveForward.ToActionKey().ToVK()))
            {
                await SettleStoppedContinuousInputAsync(teapotState);
                ForgetVaresaDashAfterStop(teapotState, relay);
                if (!flyDelay) InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
            }
            // 可信定位恢复后才重新按 W，不能在下一次采样前恢复移动。
            if (trustedPosition == null) flyDelay = false;

            // 茶包版赶路后台任务已在后台去过七天神像（复苏界面）时，交回主流程按 RetryException 重跑本线路
            if (Volatile.Read(ref _pendingBackgroundRetry) != null)
            {
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                ThrowIfBackgroundRetryPending();
            }

            // 走路与定位恢复共用原有复苏/集体跳段消费点，回点后台不会竞争消费。
            await CheckMovementInterruptionAsync(isPoint);

            num++;

            // hoeing-return-fightpoint-moveto-stuck-sync-timeout-fix:
            // 仅回点 MoveTo 粗接近段(调用点显式传 returnMoveBudgetSeconds)启用"聚物同步预算"提前结束。
            // returnMoveBudgetSeconds==null 时 ShouldEndReturnMove 必返回 false → 整段短路,旧行为不变。
            // 与下方 240s 判定的本质区别:这里【不抛异常】,而是发 MoveForward KeyUp 后正常 return,
            // 像到点一样退出 MoveTo,让调用点继续走两段 MoveCloseTo + WaitAtFightPointAsync 兜底。
            if (PathExecutorReturnMoveDecisions.ShouldEndReturnMove(
                    returnMoveBudgetSeconds,
                    (DateTime.UtcNow - moveToStartTime).TotalSeconds))
            {
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                Logger.LogInformation(
                    "[联机] 回点 MoveTo 粗接近段达到聚物同步预算 {Budget}s，提前结束移动段并继续后续流程(不放弃整条路径)",
                    returnMoveBudgetSeconds);
                return;
            }

            if ((DateTime.UtcNow - moveToStartTime).TotalSeconds > 240)
            {
                if (isPoint && SoloTravelPoint) throw new TravelPointFailure("移动超时");
                Logger.LogWarning("执行超时，放弃此次追踪");
                if (teapotState.ControlsHurryInput) await teapotState.StopRelayActionAsync(ct);
                if (isPoint && await TryRecoverPathEnvironmentAsync(ct))
                    throw new RetryNoCountException("环境恢复后重试当前路线段，不消耗重试次数");
                throw new RetryException("路径点执行超时，放弃整条路径");
            }

            using var screen2 = keepForward && num == 1 && trustedPosition != null
                ? await CaptureContinuousForwardFrameAsync(trustedPosition, claimed: true)
                : teapotState.ContinuousGroundMovement ? CaptureToRectArea(StopUntrustedMovement) : CaptureToRectArea();
            long frameTick = ArrivalFrameTick(screen2);
            // 附身可以在同一路点内开始或结束。先收回赶路输入，再交给原路线移动。
            bool possessed = IsPossessed(screen2);
            if (possessed && !yellowBlood)
            {
                await teapotState.SuspendForPossessionAsync(ct);
                InvalidateTeapotTravel();
                waypoint.MoveMode = originalMove;
                runToDash = false;
                hurryOnBool = null;
                hurryOnState = new HurryOnState();
                _jumpFlySafetyPending = false;
                fastMode = false;
                approach?.Reset();
                lastContinuousSample = null;
                Logger.LogInformation("自动赶路：检测到附身，交回路线移动");
            }
            yellowBlood = possessed;
            if (teapotState.PendingGroundSwitch is { } switching && !Bv.IsInMainUi(screen2))
            {
                teapotState.PendingGroundSwitch = null;
                StopUntrustedMovement();
                if (Bv.IsInRevivePrompt(screen2)) await SwitchRelayAvatarAsync(switching, relay!, teapotState);
                else relay!.Record(switching.Name).ProbeAfter = DateTime.UtcNow.AddSeconds(3);
                continue;
            }
            if (teapotState.TravelStop.Walking && (!Bv.IsInMainUi(screen2) ||
                !teapotState.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _)))
                BrakeWalkingReview(teapotState.TravelStop);
            if (await SettleStoppedContinuousInputAsync(teapotState))
            {
                lastContinuousSample = null;
                await Delay(moveLoopDelayMs, ct);
                continue; // 真实截图恢复后的旧帧不用于重启刚取消的技能。
            }
            if (teapotState.LegacyVaresaStartupOwned && teapotState.SoloAction.IsCompleted)
            {
                await teapotState.StopRelayActionAsync(ct);
                continue; // 启动已完成，使用下一张新图确认疾冲或恢复普通冲刺，不沿用长 E 前的帧。
            }

            if ((teapotState.ControlsHurryInput || teapotState.ContinuousGroundMovement) && !Bv.IsInMainUi(screen2))
            {
                teapotState.TravelDistance.Invalidate();
                if (teapotState.ContinuousGroundMovement) StopUntrustedMovement();
                await teapotState.StopRelayActionAsync(ct);
            }
            EndJudgment(screen2);

            // hoeing-return-fightpoint-climb-detect-drop:
            // 仅回点路径（escapeClimbOnReturn==true）启用攀爬脱离；其它所有调用方默认 false 零感知。
            // 复用本帧 screen2（无副作用纯查询），检测到攀爬即发一次 Drop（取消攀爬键），
            // Delay(500) 冷却避免连发。不做卡死/扭动/跳跃/复苏/NormalAttack。
            bool escapedClimb = escapeClimbOnReturn && Bv.GetMotionStatus(screen2) == MotionStatus.Climb;
            if (escapedClimb)
            {
                Logger.LogInformation("[联机] 回点检测到攀爬，发送 Drop 脱离");
                InputHub.Foreground.SimulateAction(GIActions.Drop);
                if (num % 2 == 0)
                {
                    //向左走一下
                    InputHub.Foreground.SimulateAction(GIActions.MoveLeft, KeyType.KeyPress);
                }
                else
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveRight, KeyType.KeyPress);
                }
                if (trustedPosition != null)
                {
                    StopUntrustedMovement();
                    await Delay(100, ct);
                    continue; // 位移后下一帧重新定位。
                }
            }

             positionMatched = false;
             (position, additionalTimeInMs) = trustedPosition == null
                 ? await GetPositionAndTime(screen2, waypoint, isPoint, observePickupPosition,
                     recoveryAnchor: relocalizeNextFrame ? recoveryAnchor : default, observeMatch: observeMatch)
                 : await ReadTrustedMovementAsync(trustedPosition, screen2, waypoint, isPoint, observePickupPosition, observeMatch: observeMatch);
             if (trustedPosition != null)
             {
                 if (position == default) return; // 可选回点失败，不继续使用哨兵坐标。
                 if (!_mavuikaGroundAir.Landing && teapotState.CanResumeForward && !teapotState.ReviewingDuringNavigation && !InputHub.Foreground.IsKeyDown(GIActions.MoveForward.ToActionKey().ToVK()))
                 {
                     fastMode = false;
                     await SettleStoppedContinuousInputAsync(teapotState);
                     ForgetVaresaDashAfterStop(teapotState, relay);
                     double stopDistance = isPoint ? teapotState.StopDistance : closeDistance ?? (retryDis > 6 ? 15 : 4);
                     if (!flyDelay && Navigation.GetDistance(waypoint, position) >= stopDistance)
                     {
                         if (teapotState.StallPauseUntil != 0 && additionalTimeInMs == 0)
                         {
                             // 瓦雷莎短暂刹车已到期且本帧定位可信，恢复 W 后照常执行本轮转向，不另行站定等待。
                             teapotState.StallPauseUntil = 0;
                             if (teapotState.ContinuousGroundMovement && !teapotState.StallBlockedLastFrame)
                                 teapotState.StallSuppressSprint = false;
                             InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                         }
                         else
                         {
                             teapotState.StallPauseUntil = 0;
                             await WaitUntilRotatedTo(Navigation.GetTargetOrientation(waypoint, position), 5);
                             await CheckMovementInterruptionAsync(isPoint);
                             InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                             await Delay(moveLoopDelayMs, ct);
                             continue; // 转向后的旧截图不能继续用于视角/距离判定。
                         }
                     }
                 }
                 flyDelay = false;
                 if (additionalTimeInMs > 0)
                 {
                     // 恢复可能已换帧，绝不使用恢复前的 screen2 做后续赶路/视角判断。
                     await Delay(moveLoopDelayMs, ct);
                     continue;
                 }
             }
             relocalizeNextFrame = false;
             if (trustedPosition == null && additionalTimeInMs>0)
             {
                 if (!_mavuikaGroundAir.Landing && teapotState.CanResumeForward && !teapotState.ReviewingDuringNavigation && !InputHub.Foreground.IsKeyDown(GIActions.MoveForward.ToActionKey().ToVK()))
                 {
                     await SettleStoppedContinuousInputAsync(teapotState);
                     ForgetVaresaDashAfterStop(teapotState, relay);
                     if (!flyDelay)InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                 }

                 additionalTimeInMs = additionalTimeInMs + 1000;//当做起步补偿
             }
            var distance = Navigation.GetDistance(waypoint, position);
            Debug.WriteLine($"接近目标点中，距离为{distance}");

            // === 路径同步点抢报（fastsync-redesign-parameter-passing spec / OQ-7=a）===
            // fastSyncId == null（单机/未启用）→ ShouldFastReportInPathing 短路返回 false
            // fastSyncWaypoint 非 null → 用「到 sync waypoint 的距离」判断（覆盖非 sync waypoint 的"提前"抢报）
            // fastSyncWaypoint == null → 退化为「到当前 waypoint 的距离」（向后兼容）
            var __fastDist = fastSyncWaypoint != null
                ? Navigation.GetDistance(fastSyncWaypoint, position)
                : distance;
            if (FastSyncDecisions.ShouldFastReportInPathing(
                    __fastDist,
                    MultiplayerCoordinator?.EffectiveConfig.FastSyncPathingDistance ?? 10.0,
                    fastSyncId,
                    isMultiplayer: MultiplayerCoordinator != null,
                    isConnected: MultiplayerCoordinator?.IsConnected ?? false,
                    alreadyReported: fastReported,
                    fastSyncEnabled: MultiplayerCoordinator?.EffectiveConfig.FastSyncPointEnabled ?? false))
            {
                fastReported = true;
                var __progress = ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1);
                try
                {
                    // fire-and-forget：上报后立即返回，不阻塞 MoveTo 主流程；
                    // 后续严格 WaitForAllPlayers 路径会再上报一次走完整等待（服务端 idempotent）
                    await MultiplayerCoordinator!.FastReportAsync(fastSyncId!, __progress, ct);
                    Logger.LogInformation("[联机][FastSync] MoveTo 抢报命中 syncId={SyncId} dist={Dist:F2}", fastSyncId, __fastDist);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "[联机][FastSync] MoveTo 抢报异常，已忽略 syncId={SyncId}", fastSyncId);
                }
            }
            if (!isPoint)
            {
                if(retryDis > 6)
                {
                    if (distance < retryDis || distance > 150)
                    {
                        // Logger.LogError("111{t}",distance);
                        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                        return;
                    }

                    if(num==1)Logger.LogWarning("检测到离开战斗点 {retryDis}，尝试回到战斗节点",retryDis);
                    
                }
            }
            else
            {
                if (trustedPosition == null && distance > 500 && num > 2)
                {
                    // 检查是否为真实远距离（坐标稳定）还是误识别（坐标跳变）
                    var distToPrevCheck = prevNotTooFarPosition is not { X: 0, Y: 0 } && position is not { X: 0, Y: 0 }
                        ? Math.Sqrt(Math.Pow(position.X - prevNotTooFarPosition.X, 2) + Math.Pow(position.Y - prevNotTooFarPosition.Y, 2))
                        : double.MaxValue;
                    
                    if (distToPrevCheck <= 200 && position is not { X: 0, Y: 0 })
                    {
                        // 坐标稳定，角色确实离目标远，不停止移动，正常继续
                        prevNotTooFarPosition = position;
                    }
                    else
                    {
                        if (teapotState.TravelStop.Walking) BrakeWalkingReview(teapotState.TravelStop);
                        positionMatched = false; // 后续恢复会更换截图，不能授权当前旧画面的新技能动作。
                        teapotState.TravelDistance.Invalidate();
                        Logger.LogWarning("检测到离开目标点异常，停止移动，距离1：{distance}- {x} - {y}", distance,position.X, position.Y);
                        await Delay(1000, ct);
                        using var screen23 = CaptureToRectArea();
                        (position, additionalTimeInMs) = await GetPositionAndTime(screen23, waypoint, isPoint, observePickupPosition, recoveryAnchor);
                    distance = Navigation.GetDistance(waypoint, position);
                    if (position is not { X: 0, Y: 0 } && distance <= 500)
                    {
                        // GetPositionAndTime 仅保存真实匹配的历史锚点，不在外层刷新缓存年龄。
                        distance = Navigation.GetDistance(waypoint, position);
                        Logger.LogWarning("重新识别位置成功，距离2：{distance} - {x} - {y}", distance,position.X, position.Y);
                    }
                    else
                    {
                        distance = Navigation.GetDistance(waypoint, position);
                    }
                    
                    if(distance > 500)
                    {
                        Logger.LogWarning("重新识别位置异常，停止移动，距离3：{distance} - {x} - {y}", distance,position.X, position.Y);
                        using var screen233 = CaptureToRectArea();
                        (position, additionalTimeInMs) = await GetPositionAndTime(screen233, waypoint, isPoint, observePickupPosition, recoveryAnchor);
                        distance = Navigation.GetDistance(waypoint, position);
                        if (position is not { X: 0, Y: 0 } && distance <= 500)
                        {
                            // 历史锚点由实际匹配入口更新，外层不将缓存坐标重新标为新鲜。
                            distance = Navigation.GetDistance(waypoint, position);
                            Logger.LogWarning("重新识别位置成功，距离4：{distance} - {x} - {y}", distance,position.X, position.Y);
                        }
                        else
                        {
                            using var screen2334 = CaptureToRectArea();
                            (position, additionalTimeInMs) = await GetPositionAndTime(screen2334, waypoint, isPoint, observePickupPosition, recoveryAnchor);

                            if (position == default && recoveryAnchor == default)
                            {
                                if ((DateTime.UtcNow - _prePositionUpdateTime).TotalSeconds <= 5)
                                {
                                    position = prePosition;
                                }
                                else
                                {
                                    Logger.LogWarning("prePosition 已过时，触发全局匹配");
                                    Navigation.Reset();
                                    prePosition = default;
                                    _prePositionMapKey = string.Empty;
                                }
                            }
                            
                            distance = Navigation.GetDistance(waypoint, position);
                            if (position == default || distance > 500)
                            {
                                Logger.LogWarning("重新识别位置仍异常，距离={Distance:F0}，坐标=({X:F1},{Y:F1})",
                                    distance, position.X, position.Y);
                            }
                        }
                    }
                    // InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                    }
                }
            }

            // 只用当前截图实测位置授权茶包赶路；普通寻路的历史位置兜底不变。
            bool teapotTravel = teapotState.OrdinaryFallback ||
                !yellowBlood && isPoint && !PartyConfig.UseNewHurrySystem && (avatar != null || relay != null);
            bool freshPosition = additionalTimeInMs == 0 && positionMatched && TrustedMiniMapPosition.IsValid(position) &&
                double.IsFinite(distance) && Bv.IsInMainUi(screen2);
            if (teapotTravel) teapotState.TravelDistance.Publish(distance, frameTick, freshPosition,
                teapotState.GroundRoute, teapotState.MavuikaRoute);
            bool freshTravelDistance = teapotState.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _);

            // 方位点只代表方向。兼容的无动作方位点按实际下一移动点判断停车/技能接近。
            bool blendOrientation = continuousMovementTarget != null && nextWaypoint != null &&
                ContinuousTravelDecisions.PlainOrientation(nextWaypoint) &&
                ContinuousTravelDecisions.OrientationCompatible(new Point2f((float)waypoint.X, (float)waypoint.Y), nextWaypoint, continuousMovementTarget);
            var skillNext = blendOrientation ? continuousMovementTarget : nextWaypoint;
            var skillNextDistance = blendOrientation ? continuousNextDistance : nextDistance;
            if (guardGroundAir && !yellowBlood && !teapotState.StallCancelling && !teapotState.StallMovementPaused)
            {
                bool riding = (relay?.Record("玛薇卡").Mavuika ?? _teapotSoloMavuikaRide).Active || teapotState.MavuikaActivationObserved;
                if ((riding || teapotState.MwktiaoIn || _mavuikaGroundAir.Tracking) &&
                    CheckMavuikaGroundAir(teapotState, screen2, frameTick))
                {
                    // 在新的落地证据出现前，不让换人、接力和技能按键打断下落攻击。
                    if (_mavuikaGroundAir.LandingExpired(Environment.TickCount64))
                    {
                        _mavuikaGroundAir.Reset();
                        if (SoloTravelPoint) throw new TravelPointFailure("玛薇卡下落攻击后未确认落地");
                        throw new RetryException("玛薇卡下落攻击后未确认落地，重新核对路线");
                    }
                    stuckWindow.Suspend();
                    fastMode = false;
                    await Delay(moveLoopDelayMs, ct);
                    continue;
                }
            }
            if (teapotState.StallExit is { } exit)
            {
                await ConfirmStallExitAsync(teapotState, exit, screen2, frameTick, position, freshTravelDistance);
                stuckWindow.Suspend();
                fastMode = false;
                await Delay(moveLoopDelayMs, ct);
                continue; // 退出确认期间不重按 W、交接路点或启动其他赶路动作。
            }
            // 没有连续交接机会时也要记录停车前的最后一段位移，避免停车后回追已穿过的途经点。
            bool directFight = teapotState.DirectFight && (!yellowBlood && (!teapotState.TravelStopRequested ||
                teapotState.ApproachAction == TeapotApproachAction.Brake) || teapotState.OrdinaryFallback);
            var priorSample = frameTick - lastContinuousSampleTick is > 0 and <= 500 ? lastContinuousSample : null;
            bool fightReached = directFight && !teapotState.StallMovementPaused && !teapotState.StallCancelling &&
                (ForwardKeyDown() || teapotState.AwaitingApproachTurn && distance <= ContinuousGroundRoute.FightRadius) &&
                ContinuousGroundRoute.ReachedFight(waypoint, previousMovement, position, priorSample,
                    freshTravelDistance, ContinuousForwardFrameSafe(screen2));
            if (!fightReached && continuousMovementTarget == null && TryBrakeApproach(screen2, frameTick, freshPosition, null))
            {
                lastContinuousSample = null;
                stuckWindow.Suspend();
                fastMode = false;
                await Delay(moveLoopDelayMs, ct);
                continue;
            }
            if (!yellowBlood && isPoint && await HandleTeapotStoppingFrameAsync(teapotState, waypoint, skillNext, skillNextDistance,
                    originalMove, distance, freshTravelDistance, screen2, frameTick, position,
                    frameTick - lastContinuousSampleTick is > 0 and <= TeapotTravelDistance.MaxAgeMs ? lastContinuousSample : null,
                    lastContinuousSampleTick, groundHurry && teapotState.ApproachAction == TeapotApproachAction.None))
            {
                if (groundHurry)
                {
                    stuckWindow.Suspend();
                    if (teapotState.TravelStopReady)
                    {
                        teapotState.ConfirmTravelStopped();
                        if (teapotState.ApproachAction == TeapotApproachAction.Passed) break;
                    }
                }
                fastMode = false;
                // 边走边复核时，不把 E 的持键时间再叠加一次寻路等待。只缩短本次采样间隔，不改变退出重试时限。
                await Delay(teapotState.ExitPulsePending && teapotState.TravelStop.Walking ? 50 : moveLoopDelayMs, ct);
                continue; // 停车收尾中仍逐帧定位，禁止其余赶路/脱困输入抢占。
            }

            if (teapotState.OrdinaryFallback && (!freshTravelDistance || !ForwardKeyDown()))
            {
                if (!freshTravelDistance)
                {
                    BrakeTeapotTravel();
                    if (++fallbackPositionFailures > 8) throw new TravelPointFailure("普通移动时未能重新定位");
                    relocalizeNextFrame = true;
                }
                else if (teapotState.CanResumeForward && !IsPossessed(screen2))
                {
                    await WaitUntilRotatedTo(Navigation.GetTargetOrientation(waypoint, position), 5);
                    await CheckMovementInterruptionAsync(isPoint);
                    if (_consecutiveRotationTimeoutCount == 0)
                        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                }
                await Delay(moveLoopDelayMs, ct);
                continue;
            }
            fallbackPositionFailures = 0;
            if (teapotState.OrdinaryMoveOnly && teapotState.AwaitingApproachTurn)
            {
                // 只等实际按键释放，不等待技能图标。普通途经点已穿过才可结束。
                if (teapotState.HurryInputBusy) { await Delay(moveLoopDelayMs, ct); continue; }
                await teapotState.StopRelayActionAsync(ct);
                if (teapotState.ApproachAction == TeapotApproachAction.Passed) break;
            }
            if (teapotState.ReviewingDuringNavigation && !yellowBlood && !ForwardKeyDown() && freshTravelDistance &&
                distance >= teapotState.StopDistance && !teapotState.StallMovementPaused && ContinuousForwardFrameSafe(screen2))
            {
                var direction = CameraRotateService.TryRotateToApproach(_rotateTask, Navigation.GetTargetOrientation(waypoint, position), screen2);
                if (direction is float heading && Math.Abs(heading) < 30 && teapotState.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _))
                {
                    ct.ThrowIfCancellationRequested();
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                }
                await Delay(moveLoopDelayMs, ct);
                continue; // 重新起步后使用新画面，不在这一帧重复转向。
            }
            if (!fightReached && teapotState.AwaitingApproachTurn && (teapotState.TravelStopReady || teapotState.OrdinaryMoveOnly))
            {
                if (!freshPosition || !ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64) ||
                    frameTick <= teapotState.TravelStop.LastFrame || !ContinuousForwardFrameSafe(screen2))
                {
                    await Delay(moveLoopDelayMs, ct);
                    continue;
                }
                if (distance >= teapotState.StopDistance)
                {
                    await WaitUntilRotatedTo(Navigation.GetTargetOrientation(waypoint, position), 5);
                    await CheckMovementInterruptionAsync(isPoint);
                    if (_consecutiveRotationTimeoutCount != 0) continue;
                    teapotState.FinishApproachTurn();
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                    await Delay(moveLoopDelayMs, ct);
                    continue;
                }
                // 已在普通接近范围内，保持停车，让下方按原节点规则判断到达。
            }

            // 原单角色入口仍用旧赶路动作，但每帧先复用已取得的小地图坐标判断脱困。
            bool skipSoloHurryForStall = false;
            bool soloGroundTravel = false;
            bool? soloRiding = null;
            if (!fightReached && !yellowBlood && soloStallManaged && !teapotState.TravelStopRequested)
            {
                bool groundRoute = Bv.IsInMainUi(screen2) && !CannotUseHurryConfirm(screen2) && !SwimmingConfirm(screen2);
                soloGroundTravel = groundRoute && Bv.GetMotionStatus(screen2) == MotionStatus.Normal;
                var actualTravelAvatar = groundRoute && avatar != null && avatar.IsActive(screen2) ? avatar : null;
                if (actualTravelAvatar?.Name == "玛薇卡")
                    soloRiding = IsTeapotTravelActiveByFrame(actualTravelAvatar, screen2);
                var suppressedBefore = teapotState.StallSuppressSprint;
                skipSoloHurryForStall = await HandleTeapotStallAsync(_teapotSoloStall, teapotState, waypoint, originalMove,
                    position, distance, freshTravelDistance,
                    soloGroundTravel, groundRoute, actualTravelAvatar, screen2, frameTick, soloRiding);
                if (suppressedBefore != teapotState.StallSuppressSprint) fastMode = false;
            }

            // 实际刹车已经结束且没有四秒脱困阻塞时，不让上一帧的抑制标志误拦本帧连续交接。
            if (teapotState.ContinuousGroundMovement && teapotState.StallPauseUntil != 0 && !teapotState.StallMovementPaused &&
                !teapotState.StallCancelling && !teapotState.StallBlockedLastFrame)
            {
                teapotState.StallPauseUntil = 0;
                teapotState.StallSuppressSprint = false;
            }
            // 普通连续路点先判断提前到达/越点，再启动本帧的新技能或切人。
            long sampleTick = Environment.TickCount64;
            bool freshForHandoff = additionalTimeInMs == 0 && positionMatched &&
                ContinuousTravelDecisions.FreshArrivalFrame(frameTick, sampleTick);
            if (!fightReached && !yellowBlood && !teapotState.OrdinaryFallback && ObserveVaresaMovement(relay, teapotState, screen2, position, frameTick, freshForHandoff,
                    (TeapotRelayDecisions.GroundTravel(originalMove) || carryWalk) && (relay != null || soloGroundTravel)))
            {
                fastMode = false;
                fastModeColdTime = DateTime.MinValue;
            }
            if (!directFight) priorSample = sampleTick - lastContinuousSampleTick <= 500 ? lastContinuousSample : null;
            double? continuousArrivalRadius = null;
            // 退出复核完成后仍可交接普通 W；异常停车和未完成的退出不能越过本点。
            bool canHandoff = teapotState.PendingGroundSwitch == null && (!teapotState.TravelStopRequested ||
                teapotState.TravelStopReady && teapotState.ApproachAction == TeapotApproachAction.None && teapotState.CanResumeForward);
            if (!fightReached && canHandoff && !skipSoloHurryForStall && TryPrepareContinuousForwardHandoff(relay, teapotState, waypoint, nextWaypoint,
                    continuousMovementTarget, position, priorSample, screen2, allowContinuousForwardHandoff, freshForHandoff, yellowBlood,
                    fastMode && teapotState.SprintMouseLogo || incomingSprint && sampleTick - entrySampleTick <= 300 ||
                    (DateTime.UtcNow - fastModeColdTime).TotalMilliseconds is >= 0 and <= 1200,
                    lastContinuousSampleTick, frameTick, out continuousArrivalRadius))
            {
                if (relay != null) relay.ContinueAtNextPoint = teapotState.Bridges(continuousMovementTarget, relay.LastActive) ||
                        TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, continuousMovementTarget, Navigation.GetDistance(waypoint, new Point2f((float)continuousMovementTarget!.X, (float)continuousMovementTarget.Y)));
                break;
            }
            if (!fightReached && continuousMovementTarget != null && TryBrakeApproach(screen2, frameTick, freshPosition && !skipSoloHurryForStall, continuousArrivalRadius))
            {
                lastContinuousSample = null;
                stuckWindow.Suspend();
                fastMode = false;
                await Delay(moveLoopDelayMs, ct);
                continue;
            }
            fightReached &= !teapotState.StallMovementPaused && !teapotState.StallCancelling && freshForHandoff;
            lastContinuousSample = freshForHandoff ? position : null;
            lastContinuousSampleTick = sampleTick;
            double mavuikaBoostMinimum = PartyConfig.GetTeapotDistance("玛薇卡");
            if (!fightReached && !yellowBlood && relay == null && !PartyConfig.UseNewHurrySystem && avatar?.Name == "玛薇卡" &&
                (soloRiding ?? (avatar.IsActive(screen2) && IsTeapotTravelActiveByFrame(avatar, screen2))))
            {
                mavuikaBoostMinimum = Math.Max(10, GroundPlan(teapotState, waypoint, skillNext, skillNextDistance, avatar.Name).LocalExitDistance);
            }
            bool mavuikaExtraSprint = !fightReached && !yellowBlood && avatar?.Name == "玛薇卡" && (PartyConfig.UseNewHurrySystem ||
                !teapotState.TravelStopRequested && !teapotState.LegacyGroundApproaching && teapotState.TravelDistance.TryRead(Environment.TickCount64,
                    mavuikaBoostMinimum, out _, out _));
            if (relay == null && !skipSoloHurryForStall && runToDash == false && distance > 40 &&
                waypoint.MoveMode == MoveModeEnum.Run.Code && mavuikaExtraSprint)
            {
                runToDash = true;
                distanceHalf = distance / 2;
                waypoint.MoveMode = MoveModeEnum.Dash.Code;
            }
            else if (!skipSoloHurryForStall && runToDash == true && (distance < distanceHalf ||
                !PartyConfig.UseNewHurrySystem && freshTravelDistance && !mavuikaExtraSprint))
            {
                waypoint.MoveMode = MoveModeEnum.Run.Code;
                // 原 run 路线照常恢复，只有额外的一秒赶路脉冲需要最新启动资格。
                if (mavuikaExtraSprint && (PartyConfig.UseNewHurrySystem || !PathingGadgetDue))
                {
                    if (soloStallManaged)
                    {
                        if (teapotState.MovementAction.IsCompleted && teapotState.SoloAction.IsCompleted)
                        {
                            await teapotState.MovementAction;
                            teapotState.MovementAction = HoldMavuikaRunBoostAsync(teapotState.RelayToken(ct));
                            async Task HoldMavuikaRunBoostAsync(CancellationToken token)
                            {
                                long end = Environment.TickCount64 + 1000;
                                token.ThrowIfCancellationRequested();
                                if (!teapotState.TravelDistance.TryRead(Environment.TickCount64,
                                        mavuikaBoostMinimum, out _, out _)) return;
                                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyDown);
                                try
                                {
                                    while (Environment.TickCount64 < end && teapotState.TravelDistance.TryRead(Environment.TickCount64,
                                               mavuikaBoostMinimum, out _, out _))
                                        await Task.Delay(50, token); // 只读测距，窗口/暂停管理仍由主寻路处理。
                                }
                                finally { InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp); }
                            }
                        }
                    }
                    else Task.Run(async () =>
                    {
                        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyDown);
                        await Delay(1000, ct);
                        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                    }, ct);
                }
                runToDash = null;
            }
            
            hurryOnBool ??= (waypoint.MoveMode == MoveModeEnum.Run.Code ||
                               waypoint.MoveMode == MoveModeEnum.Dash.Code ||
                               ((waypoint.MoveMode == MoveModeEnum.Climb.Code || (waypoint.MoveMode == MoveModeEnum.Fly.Code && distance > 35) 
                                                                              || waypoint.MoveMode == MoveModeEnum.Jump.Code || (waypoint.MoveMode == MoveModeEnum.Climb.Code && distance < 20)) && avatar?.Name == "玛薇卡"));
            

            // 只在本点的普通地面移动中让出角色键，保留同一帧的到达、脱困和转向判断。
            bool pickupSwitch = approachPickup != null && !yellowBlood && freshForHandoff && !skipSoloHurryForStall &&
                !teapotState.HurryInputBusy && !teapotState.OwnsStallDetection && !teapotState.StallSuppressSprint &&
                !teapotState.HurryOnIn && teapotState.PendingGroundSwitch == null && !teapotState.AwaitingApproachTurn &&
                (!teapotState.TravelStopRequested || teapotState.TravelStopReady) &&
                !(PartyConfig.UseNewHurrySystem && avatar != null && (hurryOnState.FlyingState ||
                    hurryOnState.VaresaNightsoulSeen || hurryOnState.PendingApproach && avatar.IsActive(screen2))) &&
                TryPreSwitchKazuha(approachPickup, waypoint, position, screen2, frameTick);
            if (!pickupSwitch && !fightReached && !yellowBlood && relay != null && !teapotState.TravelStopRequested)
            {
                var sprintBefore = teapotState.SprintMouseLogo;
                var suppressedBefore = teapotState.StallSuppressSprint;
                if (await ExecuteTeapotRelayAsync(relay, teapotState, waypoint, skillNext, skillNextDistance, distance, position,
                    screen2, num, yellowBlood, originalMove,
                    freshTravelDistance, frameTick))
                {
                    fastMode = false;
                    continue; // 切人、启停技能和脱困后重新取画面与位置。
                }
                if (teapotState.SprintMouseLogo != sprintBefore || teapotState.StallSuppressSprint != suppressedBefore) fastMode = false;
                if (teapotState.SprintMouseLogo && !sprintBefore) fastModeColdTime = DateTime.MinValue;
            }

            if (teapotState.StallExit != null)
            {
                stuckWindow.Suspend();
                fastMode = false;
                await Delay(moveLoopDelayMs, ct);
                continue; // 制动后等待新帧，不能用按键前的画面执行其他动作。
            }

            bool legacySprintBefore = teapotState.SprintMouseLogo;
            if (!fightReached && (avatar != null || relay != null) && isPoint && !yellowBlood)
            {
                // 新赶路系统启用时跳过旧版赶路逻辑（公版赶路放在下方到达判断与视角旋转之后执行）
                bool skipOldHurry = PartyConfig.UseNewHurrySystem;
                if (!pickupSwitch && relay == null && !carryWalk && !teapotState.TravelStopRequested && !skipSoloHurryForStall && !PartyConfig.UseNewHurrySystem && avatar != null &&
                    !teapotState.StallMovementPaused &&
                    !(soloGroundTravel && !teapotState.LegacyApproachStopping && freshTravelDistance &&
                        KeepLegacyGroundSkill(teapotState, avatar, screen2, waypoint, skillNext, skillNextDistance, distance, originalMove, frameTick)))
                {
                    // 后台动作复用当前路点实时测距；返回 true 表示赶路靠近超时，应 break 主循环。
                    if (await ExecuteTeapotHurryOnAsync(waypoint, skillNext, skillNextDistance, distance, avatar, screen2, num, yellowBlood, skipOldHurry, hurryOnBool, nextAvatarIndexStop, teapotState, frameTick))
                    {
                        break;
                    }
                    if (teapotState.RefreshFrame)
                    {
                        teapotState.RefreshFrame = false;
                        continue; // 旧画面可能仍有复苏弹窗，不拿它发 Esc 或判断定位失败
                    }
                }

                //接近战斗点，确保行走位不是丝血
                if (waypoint?.Action == ActionEnum.Fight.Code && distance < 30 && _combatScenes?.GetAvatars().Count > 1)
                {
                    if (!ProtectTeapotFooting)
                    {
                        // 红血生存切人（低血量生存切人域 → SurvivalAvatarSwitchService）。
                        // 战斗点临近场景：健康色额外容忍蓝色、采样间隔 50ms（原两份拷贝的检测参数本就漂移，参数化保留）。
                        if (await SurvivalAvatarSwitchService.IsStillLowHpAsync(ct, SurvivalPixelScene.NearFight, sampleIntervalMs: 50))
                        {
                            if (distance < 10)
                            {
                                // 抬起w键
                                Logger.LogInformation("到达战斗点附近-2");
                                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                                return;
                            }

                            Logger.LogInformation("当前行走角色血量仍过低，尝试切换人-2");
                            if (teapotState.ControlsHurryInput) await teapotState.StopRelayActionAsync(ct);
                            await SurvivalAvatarSwitchService.SwitchAwayFromLowHpAsync(_combatScenes, PartyConfig,
                                index => SwitchAvatar(index));
                        }
                    }
                    // 只有持续没有接近才算卡地形，正常接近中不能累计旧帧次数提前结束。
                    if (freshTravelDistance && distance < closestFightDistance - 1)
                    {
                        closestFightDistance = distance;
                        distanceCount = 0;
                    }
                    if (distance < 15)
                    {
                        distanceCount = distanceCount+2;
                    }
                    else if (distance < 30)
                    {
                        distanceCount = distanceCount+1;
                    }
                    else if (waypoint?.MoveMode == MoveModeEnum.Dash.Code)
                    {
                        if (distance > 4 && distance < 30)distanceCount = distanceCount+1; 
                    }
                    
                    if (distanceCount > 25)
                    {
                        Logger.LogWarning("战斗节点靠近超时-1 {t}",distanceCount);
                        if (directFight)
                        {
                            if (!SoloTravelPoint) throw new RetryException("连续赶路未确认抵达战斗范围，重试路线");
                            if (teapotState.OrdinaryFallback) throw new TravelPointFailure("普通移动仍未抵达战斗范围");
                            await teapotState.StopRelayActionAsync(ct);
                            ct.ThrowIfCancellationRequested();
                            teapotState.BeginOrdinaryFallback();
                            BrakeTeapotTravel();
                            distanceCount = 0;
                            closestFightDistance = double.PositiveInfinity;
                            lastContinuousSample = null;
                            stuckWindow.Suspend();
                            fastMode = false;
                            Logger.LogWarning("连续赶路：战斗进场超时，改用普通移动继续接近当前战斗点");
                            continue;
                        }
                        distanceCount = 0;
                        break;
                    }
                                     
                }
            }
            
            if (relay == null && legacySprintBefore != teapotState.SprintMouseLogo)
            {
                if (!teapotState.SprintMouseLogo && !teapotState.RelayStartupActionOwned && teapotState.MovementAction.IsCompleted &&
                    InputHub.Foreground.IsKeyDown(GIActions.SprintMouse.ToActionKey().ToVK()))
                    InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                fastMode = false;
                if (teapotState.SprintMouseLogo) fastModeColdTime = DateTime.MinValue;
            }
            var stopThresholdNonPoint = closeDistance.HasValue ? closeDistance.Value : (retryDis > 6 ? 15 : 4);
            if (!(isPoint && !PartyConfig.UseNewHurrySystem && teapotState.StallMovementPaused) &&
                (fightReached || !directFight && distance < (!isPoint ? stopThresholdNonPoint : continuousArrivalRadius ?? teapotState.StopDistance)))
            {
                // 没有接住 W 时只保留本帧已确认的技能，不能凭路段类型或旧出战记录跳过停车。
                var priorRole = relay?.LastActive ?? avatar?.Name;
                bool bridgeAtArrival = teapotState.Bridges(skillNext, priorRole) && !teapotState.TravelStopRequested &&
                    !teapotState.HurryInputBusy && !yellowBlood && freshTravelDistance && ContinuousForwardFrameSafe(screen2) &&
                    ReadContinuousActiveSkill(relay, teapotState, screen2, frameTick) == priorRole &&
                    !ContinuousTravelDecisions.TurnTooSharp(ContinuousTravelDecisions.ActualTurnAngle(
                        previousMovement, waypoint, skillNext!, position, priorSample), priorRole) &&
                    teapotState.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _);
                // 连续交接已在前面处理。真正到点不应在等待取消后台输入时继续按 W 越过目标。
                if (fightReached) BrakeTeapotTravel();
                else if (teapotState.ControlsHurryInput && teapotState.HurryInputBusy)
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                teapotState.TravelDistance.Invalidate();
                if (relay != null)
                {
                    await teapotState.StopRelayActionAsync(ct, flightStopReason: "提前到点");
                    relay.ContinueAtNextPoint = !yellowBlood && !teapotState.TravelStopRequested &&
                        (bridgeAtArrival ||
                        TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, nextWaypoint, nextDistance))
                        && !RelayTurnTooSharp(waypoint, nextWaypoint, relay.LastActive);
                }
                else if (teapotState.ControlsHurryInput) await teapotState.StopRelayActionAsync(ct, flightStopReason: "提前到点");
                // 到点最后一道停车确认：即便接近帧失识而未进入停车状态，也不能带着空中/摩托残留结束。
                if (teapotState.ReviewingDuringNavigation)
                    Logger.LogDebug("自动赶路：已到点，结束技能复核，交回路线动作，剩余 {Distance:F1}", distance);
                if (fightReached)
                    Logger.LogDebug("连续赶路：进入战斗范围，路点 {Point}，余程 {Distance:F1}，收回赶路输入交给战斗", CurWaypoint.Item1 + 1, distance);
                if (!fightReached && !teapotState.WaitAtArrival && !yellowBlood && isPoint && ProtectTeapotFooting && teapotState.NeedsArrivalReview &&
                    originalMove != MoveModeEnum.Fly.Code && originalMove != MoveModeEnum.Jump.Code &&
                    !TeapotTravelStopDecisions.IsExplicitAirAction(waypoint) &&
                    ((!bridgeAtArrival &&
                      !TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, skillNext, skillNextDistance)) ||
                     RelayTurnTooSharp(waypoint, skillNext, relay?.LastActive ?? avatar?.Name) ||
                     TeapotTravelStopDecisions.RequiresFineFooting(waypoint, waypoint.CombatScript)))
                {
                    bool corrected = await EnsureTeapotFootingAsync(ct, allowSwitch: waypoint.Action != ActionEnum.CombatScript.Code);
                    teapotState.TravelStopReady = true;
                    if (corrected)
                    {
                        teapotState.TravelStopRequested = true;
                        teapotState.ConfirmTravelStopped();
                        stuckWindow.Suspend();
                        teapotState.HurryOnLogo = false;
                        teapotState.SuppressOrdinarySprint();
                        continue; // 落地/下车可能改变位置，用新定位重新完成本点，而不是直接进入动作。
                    }
                }
                if (!fightReached && !yellowBlood && !teapotState.OrdinaryFallback && teapotState.HurryOnIn)
                {
                    using (var bitmap2 = CaptureToRectArea())
                    {
                        var pos3 = bitmap2.SrcMat.At<Vec3b>(978, 1692);
                        var pos4 = bitmap2.SrcMat.At<Vec3b>(995, 1702);
                        var colorDifference2 = Math.Sqrt(
                            Math.Pow(pos3.Item0 - pos4.Item0, 2) + // 蓝通道差值的平方
                            Math.Pow(pos3.Item1 - pos4.Item1, 2) + // 绿通道差值的平方
                            Math.Pow(pos3.Item2 - pos4.Item2, 2)   // 红通道差值的平方
                        );
                
                        if (colorDifference2 < 15 && !IsPossessed(bitmap2))
                        {
                            Logger.LogWarning("到达路径点附近-9");
                            await SwitchAvatar(nextAvatarIndexStop); 
                        
                        } 
                    }
                   
                }
                // if(!isPoint)Logger.LogWarning("到达路径点附近tt-{t}",isPoint);
                Logger.LogDebug("到达路径点附近");
                break;
            }

            if (trustedPosition == null && distance > 500)
            {
                if (pathExecutorSuspend.CheckAndResetSuspendPoint() && HasNoPendingMovementRevival())
                {
                    throw new RetryNoCountException("可能暂停导致路径过远，重试一次此路线！");
                }
                else
                {
                    distanceTooFarRetryCount++;
                    
                    if (position is not { X: 0, Y: 0 })
                    {
                        // 坐标不是(0,0)但距离>500
                        var distToPrev = prevNotTooFarPosition is not { X: 0, Y: 0 } 
                            ? Math.Sqrt(Math.Pow(position.X - prevNotTooFarPosition.X, 2) + Math.Pow(position.Y - prevNotTooFarPosition.Y, 2))
                            : double.MaxValue;
                        
                        var isMisidentification = prevNotTooFarPosition is not { X: 0, Y: 0 } && distToPrev > 200;
                        
                        if (!isMisidentification)
                        {
                            distanceTooFarRetryCount++;
                            // 长路段起点本来就离目标远，仍允许用连续、无跳变的位置推进恢复锚点。
                            if (recoveryAnchor != default && Navigation.GetDistance(waypoint, recoveryAnchor) > 500
                                && recoveryAnchor.DistanceTo(position) <= 200)
                            {
                                recoveryAnchor = position;
                            }

                            if (distanceTooFarRetryCount > 3)
                            {
                                if (recoveryAnchor == default)
                                {
                                    Logger.LogWarning("距离持续过远，当前地图没有可用参考点，重新截图后匹配全图");
                                    Navigation.Reset();
                                }
                                else
                                {
                                    Logger.LogWarning("距离持续过远，重新截图后先在参考点 ({X:F1},{Y:F1}) 附近匹配，失败再匹配全图",
                                        recoveryAnchor.X, recoveryAnchor.Y);
                                    relocalizeNextFrame = true;
                                }
                                prevNotTooFarPosition = recoveryAnchor;
                                distanceTooFarRetryCount = 0;
                                await Delay(200, ct);
                                continue;
                            }
                            prevNotTooFarPosition = position;
                        }
                        else
                        {
                            // 坐标跳变了，可能是误识别
                            Logger.LogWarning($"距离异常，识别坐标({position.X},{position.Y})距目标={Math.Round(distance)}，疑似误识别(第{distanceTooFarRetryCount}次)");
                            position = prevNotTooFarPosition;
                            Navigation.SetPrevPosition(prevNotTooFarPosition.X, prevNotTooFarPosition.Y);
                            
                            if (distanceTooFarRetryCount > 20)
                            {
                                if (isPoint)
                                {
                                    if (SoloTravelPoint) throw new TravelPointFailure("持续定位异常");
                                    Logger.LogWarning($"连续{distanceTooFarRetryCount}次距离异常，放弃此路径点");
                                    if (isPoint && await TryRecoverPathEnvironmentAsync(ct))
                                        throw new RetryNoCountException("环境恢复后重试当前路线段，不消耗重试次数");
                                    throw new HandledException("目标距离持续过远，可能是坐标识别异常，放弃此路径！");
                                }
                                else
                                {
                                    return;
                                }
                            }
                            
                            // 每5次尝试一次ResolveAnomalies检查是否有界面遮挡
                            if (distanceTooFarRetryCount % 5 == 0)
                            {
                                await ResolveAnomalies(screen2);
                            }
                            await Delay(100, ct);
                            continue;
                        }
                    }
                    else
                    {
                        // 坐标是(0,0)，完全识别失败，主动恢复
                        if (distanceTooFarRetryCount > 8)
                        {
                            if (isPoint)
                            {
                                if (SoloTravelPoint) throw new TravelPointFailure("多次定位失败");
                                if (await TryRecoverPathEnvironmentAsync(ct))
                                    throw new RetryNoCountException("环境恢复后重试当前路线段，不消耗重试次数");
                                if (recoveryAnchor != default)
                                    throw new RetryException("参考点附近和全图多次匹配失败，重试当前路线段");
                                throw new HandledException("重试多次后，当前点位无法被识别，放弃此路径！");
                            }
                            else
                            {
                                return; 
                            }
                        }
                        
                        if (isPoint)
                        {
                            Logger.LogWarning($"坐标识别失败(0,0)，目标({waypoint.X},{waypoint.Y})，第{distanceTooFarRetryCount}次主动恢复");
                        }
                        await ResolveAnomalies(screen2);
                        if (recoveryAnchor != default)
                        {
                            relocalizeNextFrame = true;
                        }
                        else
                        {
                            Navigation.Reset();
                            if (prevNotTooFarPosition != default)
                            {
                                if (isPoint) Logger.LogInformation($"重置到上次正确识别的坐标 ({prevNotTooFarPosition.X},{prevNotTooFarPosition.Y})");
                                Navigation.SetPrevPosition(prevNotTooFarPosition.X, prevNotTooFarPosition.Y);
                            }
                        }
                        await Delay(500, ct);
                        continue;
                    }
                }
            } else
            {
                distanceTooFarRetryCount = 0; // 正常距离时重置计数器
                prevNotTooFarPosition = position;
                if (position != default)
                {
                    recoveryAnchor = position;
                }
            }

            // 只在新鲜、可行走的普通跳跃路点纠偏。技能启动、空中、攀爬和附身期间不接管按键。
            var jumpStep = jumpWindow?.Observe(distance, frameTick, freshTravelDistance && !yellowBlood &&
                !teapotState.HurryInputBusy && !teapotState.TravelStopRequested && !teapotState.OwnsStallDetection &&
                teapotState.PendingGroundSwitch == null && ForwardKeyDown() &&
                ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64),
                safeToMove: ContinuousForwardFrameSafe(screen2));
            if (jumpStep == JumpApproachWindow.Step.Sidestep)
            {
                ct.ThrowIfCancellationRequested();
                stuckWindow.Suspend();
                Logger.LogInformation("跳跃路点连续 3 秒未有效接近，短暂侧移后重新定位，剩余 {Distance:F1}", distance);
                await SimulateHoldActionAsync(GIActions.MoveLeft, 250, ct);
                await Delay(100, ct);
                continue;
            }

            if (jumpStep == JumpApproachWindow.Step.Recover)
            {
                ct.ThrowIfCancellationRequested();
                Logger.LogInformation("跳跃路点侧移后仍未有效接近，转入常规脱困，剩余 {Distance:F1}", distance);
            }
            // 只隔离普通卡死采样。定位、到达、视角、复苏和人工中断继续由原主循环处理。
            if (waypoint?.MoveMode != MoveModeEnum.Climb.Code && isGetOut &&
                (jumpStep == JumpApproachWindow.Step.Recover ||
                 stuckWindow.Observe(position, DateTime.UtcNow, additionalTimeInMs, groundHurry && teapotState.OwnsStallDetection)))
            {
                if (teapotState.ControlsHurryInput) await teapotState.StopRelayActionAsync(ct);
                // === 联机模式：路上复苏后卡住的统一处理 ===
                // 优先于原有随机脱困逻辑：复苏后残血玩家随机扭动 / 跳跃大概率走不动，
                // 直接传送神像回血 + 抛 RetryException 跳到下一段汇合更可靠
                // 设计参考 design.md §5 / bugfix.md 2.3
                // 注意：此处不修改 _inTrap 计数（不增不减），保持隐含语义；段入口段循环重置即可
                if (isPoint && _fightRevivalPoint != null) await RecoverFightRevivalAsync();
                if (_fightRevivalPoint == null && TryConsumeRevivalSignal())
                {
                    Logger.LogWarning("[联机] 路上检测到复苏 + 位置不变（疑似复苏后卡住），跳过随机脱困，前往七天神像回血");
                    await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true);
                    throw new RetryException("联机：路上复苏 + 卡住，神像回血后跳到下一段汇合");
                }

                if (_inTrap > 0 && isPoint && SoloTravelPoint)
                    throw new TravelPointFailure("本点脱困后仍无法接近");

                //停止吃药
                var autoEatCount = PathingConditionConfig.AutoEatCount;
                var recoverCount =  AutoFightTask.RecoverCount;
                PathingConditionConfig.AutoEatCount = 3;
                AutoFightTask.RecoverCount = 3;

                try
                {
                    if (_inTrap > 0)
                    {
                        if (isPoint && await TryRecoverPathEnvironmentAsync(ct))
                            throw new RetryNoCountException("环境恢复后重试当前路线段，不消耗重试次数");
                        throw new RetryException("此路线出现3次卡死，重试一次路线或放弃此路线！");
                    }

                    // === 传送后卡死保护（multiplayer-hoeing-post-teleport-stuck-protection）===
                    // 必须在 _faceToMark 向上节点试探之前短路。命中条件复用 _protection* 共享状态：
                    //   联机门控 + 首次卡死 + Active 保护窗口（段匹配）+ 共享机会未消费 + triggerType=stuck 20s 窗口内
                    // 命中后原子消费共享机会（TryConsume CAS），置 _skipSegmentStartSyncWaitOnStuckRetry=true
                    // （重跑跳过段起点同步等待），抛 PostTeleportStuckProtectionRetryException。
                    // 此分支不 _inTrap++、不置 _faceToMark、不进入随机脱困、不进入团队 tracker/广播/升级/跳段。
                    if (MultiplayerCoordinator != null
                        && _lastWaypoint is not null
                        && _inTrap == 0
                        && !_faceToMark
                        && _protectionSegmentId == CurWaypoints.Item1
                        && _protectionConsumed == 0)
                    {
                        var stuckNow = DateTime.UtcNow;
                        bool hit = BetterGenshinImpact.GameTask.AutoHoeing.Services.PostTeleportRevivalProtectionDecisions.IsEligible(
                            triggerType: "stuck",
                            isMultiplayerHoeing: true,
                            syncPointType: "teleport",
                            strictWaitCompleted: true,
                            completionTime: _protectionCompletedAtUtc,
                            triggerTime: stuckNow,
                            consumed: _protectionConsumed == 1);
                        if (hit && BetterGenshinImpact.GameTask.AutoHoeing.Services.PostTeleportRevivalProtectionDecisions.TryConsume(ref _protectionConsumed))
                        {
                            Logger.LogInformation("[联机] 传送后卡死保护命中，从当前段起点重跑，segmentId={Segment}, 原因: 传送后首次卡死",
                                CurWaypoints.Item1);
                            _skipSegmentStartSyncWaitOnStuckRetry = true;   // 重跑跳过段起点同步等待（Task 5 定义此字段）
                            throw new PostTeleportStuckProtectionRetryException(
                                "[联机] 传送后首次卡死，卡死保护命中，从当前段起点重跑");
                        }
                    }

                    ForgetVaresaDashAfterStop(teapotState, relay);
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                    InputHub.Foreground.SimulateAction(GIActions.Drop);
                    await Delay(1000, ct);
                    InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                    InputHub.Foreground.SimulateAction(GIActions.Jump);
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);

                    if (_lastWaypoint is not null && _inTrap == 0 && !_faceToMark)
                    {
                        _faceToMark = true;
                        Logger.LogWarning("尝试朝向上一个节点...");
                        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                        InputHub.Foreground.SimulateAction(GIActions.Drop);
                        await Delay(500, ct);
                        InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                        InputHub.Foreground.SimulateAction(GIActions.Jump);

                        await FaceTo(_lastWaypoint);
                        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                        await Delay(1500, ct);
                        await FaceTo(waypoint);
                        await Delay(500, ct);
                        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                        InputHub.Foreground.SimulateAction(GIActions.Drop);
                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                        Logger.LogInformation("尝试继续行走...");
                        if (isPoint && SoloTravelPoint) stuckWindow.Suspend();
                        continue;
                    }

                    _inTrap++;
                    Logger.LogWarning("疑似卡死，尝试随机脱离...");
                    //调用脱困代码，由TrapEscaper接管移动
                    await _trapEscaper.RotateAndMove();
                    await _trapEscaper.MoveTo(waypoint, trustedPosition);
                    if (trustedPosition == null)
                        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                    Logger.LogInformation("卡死脱离结束");
                    if (isPoint && SoloTravelPoint) stuckWindow.Suspend();
                }
                finally
                {
                    PathingConditionConfig.AutoEatCount = autoEatCount;
                    AutoFightTask.RecoverCount = recoverCount;
                }
                continue;
            }

            // 旋转视角
            targetOrientation = Navigation.GetTargetOrientation(waypoint, position);
            //执行旋转
            var diff = CameraRotateService.TryRotateToApproach(_rotateTask, targetOrientation, screen2);
            if (num > 20)
            {
                // diff == null 表示本轮未真实测量到角度（抢锁失败），不累加也不清零卡死计数，保持上一轮状态
                if (diff.HasValue && Math.Abs(diff.Value) > 5)
                {
                    consecutiveRotationCountBeyondAngle++;
                }
                else if (diff.HasValue)
                {
                    consecutiveRotationCountBeyondAngle = 0;
                }

                if (consecutiveRotationCountBeyondAngle > 10)
                {
                    // 必须站定重转时不让冰神的异步技能/冲刺继续争用输入。
                    if (teapotState.ControlsHurryInput) await teapotState.StopRelayActionAsync(ct);
                    // 松W键，站定好转向，转完重新按下W继续走
                    ForgetVaresaDashAfterStop(teapotState, relay);
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                    await WaitUntilRotatedTo(targetOrientation, 2);
                    if (!teapotState.StallMovementPaused) InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                }
            }

            // 公版/新版赶路逻辑（放在到达判断、脱困和视角旋转之后，与公版主循环顺序一致，避免 return true 跳过转向与到达检测）
            if (!pickupSwitch && PartyConfig.UseNewHurrySystem && avatar != null && isPoint && !yellowBlood)
            {
                var hurryOnResult = await TryHurryOnAsync(diff ?? 0, waypoint, distance, screen2, num, hurryOnState);
                if (hurryOnResult)
                {
                    // continue 会跳过底部 await Delay(...)，显式等待以展开状态机并按帧间隔节流
                    await Delay(moveLoopDelayMs, ct);
                    continue;
                }
            }

            // 接力启动动作独占 E/右键，主循环已经完成本轮定位、到达判断和转向，W 仍由主循环维持。
            // 跳过普通冲刺/其他按键，尤其避免在冰神最后一次 800ms 右键长按中途发 KeyUp。
            if (teapotState.RelayStartupActionOwned || teapotState.GroundStartupRole != null && teapotState.HurryInputBusy ||
                teapotState.StallSuppressSprint || teapotState.StallMovementPaused)
            {
                // 脱困期间只保留 W（瓦雷莎短暂松 W）和视角更新，不抢发 E/冲刺或其它动作。
                await Delay(moveLoopDelayMs, ct);
                continue;
            }

            // 切人后尚未确认摩托图标的本帧只维持前进和定位，不在上车 E 之前起跳。
            if (!yellowBlood && teapotState.HoldingMavuikaSpace(frameTick) &&
                (waypoint.MoveMode == MoveModeEnum.Jump.Code || waypoint.MoveMode == MoveModeEnum.Fly.Code))
            {
                await Delay(moveLoopDelayMs, ct);
                continue;
            }
            // 根据指定方式进行移动
            if (waypoint.MoveMode == MoveModeEnum.Fly.Code)
            {
                if (!yellowBlood && teapotState.BlockOrdinaryGlideJump(frameTick))
                {
                    await Delay(moveLoopDelayMs, ct);
                    continue;
                }
                var glideMotion = Bv.GetMotionStatus(screen2);
                bool useTeapotGlide = ProtectTeapotFooting && !yellowBlood;
                // 玛薇卡沿用原版滑翔判断，其余角色保留原有的静止防重复保护。
                bool mavuikaGlide = teapotState.MavuikaGlideReady || teapotState.MavuikaRouteHandled;
                if (useTeapotGlide && !mavuikaGlide
                    ? freshTravelDistance && teapotState.TryOrdinaryGlide(distance, frameTick, glideMotion == MotionStatus.Normal)
                    : glideMotion != MotionStatus.Fly && (!mavuikaGlide || freshTravelDistance && !teapotState.BlockOrdinaryGlideJump(frameTick)))
                {
                    if (mavuikaGlide && !yellowBlood)
                    {
                        if (!teapotState.TrySendGlideJump(frameTick, () => InputHub.Foreground.SimulateAction(GIActions.Jump)))
                            continue;
                    }
                    else InputHub.Foreground.SimulateAction(GIActions.Jump);
                    if (useTeapotGlide)
                        Logger.LogInformation("自动赶路：主循环普通滑翔按空格，路点 {Point}，动作 {Motion}，剩余 {Distance:F1}，帧龄 {Age}ms",
                            CurWaypoint.Item1 + 1, glideMotion, distance, Environment.TickCount64 - frameTick);
                    await Delay(200, ct);
                }

                await Delay(100, ct);
                continue;
            }

            if (waypoint.MoveMode == MoveModeEnum.Jump.Code)
            {
                // 上车按键组和随后的跳飞不能被普通跳跃打断。动作完成或失败后恢复路点原有跳跃。
                if (teapotState.MavuikaJumpBusy || !yellowBlood && teapotState.MavuikaJumpSettling(frameTick))
                {
                    await Delay(moveLoopDelayMs, ct);
                    continue;
                }
                if (ProtectTeapotFooting && !yellowBlood)
                {
                    var jumpMotion = Bv.GetMotionStatus(screen2);
                    if (!teapotState.CanSendRouteJump(jumpMotion, freshTravelDistance))
                    {
                        await Delay(moveLoopDelayMs, ct);
                        continue;
                    }
                    Logger.LogDebug("自动赶路：路线跳跃按空格，路点 {Point}，动作 {Motion}，剩余 {Distance:F1}",
                        CurWaypoint.Item1 + 1, jumpMotion, distance);
                }
                InputHub.Foreground.SimulateAction(GIActions.Jump);
                await Delay(200, ct);
                continue;
            }

            // 普通冲刺许可独立于技能启动/接近状态。fastMode 必须与真实已发出的冲刺键相符。
            var sprintRoute = !yellowBlood && !teapotState.TravelStopRequested ? teapotState.RouteFor(relay?.LastActive ?? avatar?.Name) : null;
            bool ordinarySprintAllowed = teapotState.SprintMouseLogo && !(sprintRoute is { Points: > 0, Turn: >= 45 } && distance <= 20);
            double sprintDistance = sprintRoute is { } route ? distance + route.Ahead : distance;
            // 摩托/滑轮尚未退出时，普通移动入口的右键也会成为特殊加速。失识禁止补发，
            // 需停靠的路段在接近距离内降速；有效定位下兼容的连续赶路以及退出后的普通冲刺保持原规则。
            var sprintRole = relay?.LastActive ?? avatar?.Name;
            if (ordinarySprintAllowed && teapotTravel && sprintRole is "玛薇卡" or "希诺宁" &&
                (!teapotState.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _) ||
                 !teapotState.TravelDistance.TryRead(Environment.TickCount64,
                    GroundPlan(teapotState, waypoint, skillNext, skillNextDistance, sprintRole).LocalExitDistance, out _, out _)) &&
                _combatScenes?.SelectAvatar(sprintRole) is { } sprintAvatar && sprintAvatar.IsActive(screen2) &&
                IsTeapotTravelActiveByFrame(sprintAvatar, screen2))
            {
                ordinarySprintAllowed = false;
                if (teapotState.MovementAction.IsCompleted && InputHub.Foreground.IsKeyDown(GIActions.SprintMouse.ToActionKey().ToVK()))
                    InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
            }
            if (Interlocked.Exchange(ref teapotState.LegacyXilonenSprintRequest, 0) != 0 && ordinarySprintAllowed &&
                !teapotState.LegacyGroundApproaching && avatar?.Name == "希诺宁" && avatar.IsActive(screen2) &&
                TryTravelDistance(teapotState, avatar.Name, "技能内冲刺", distance, teapotState.GroundRoute.HasValue
                    ? GroundPlan(teapotState, waypoint, skillNext, skillNextDistance, avatar.Name).LocalExitDistance
                    : PartyConfig.GetTeapotDistance(avatar.Name), out _, true))
            {
                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyDown);
                fastMode = true;
                fastModeColdTime = DateTime.UtcNow;
            }
            bool fightPoint = waypoint.Action == ActionEnum.Fight.Code || sprintRoute?.End == ContinuousGroundRoute.Boundary.Fight || ProtectTeapotFooting &&
                TeapotTravelStopDecisions.IsOrdinaryApproach(waypoint) && TeapotTravelStopDecisions.IsCombatApproachScript(waypoint) &&
                !TeapotTravelStopDecisions.IsWaitOnly(waypoint);
            void LogRestoredSprint()
            {
                if (PartyConfig.UseNewHurrySystem || !teapotState.OrdinarySprintAfterTravel || teapotState.OrdinarySprintResumeLogged) return;
                teapotState.OrdinarySprintResumeLogged = true;
                Logger.LogDebug("自动赶路：{Name} 恢复普通冲刺，移动 {Mode}，{PointType}，剩余距离 {Distance:F1}",
                    relay?.LastActive ?? avatar?.Name ?? "普通移动", waypoint.MoveMode, fightPoint ? "战斗节点" : "普通节点", distance);
            }
            if (waypoint.MoveMode == MoveModeEnum.Run.Code)
            {
                bool desiredSprint = TeapotRelayDecisions.ShouldOrdinarySprint(ordinarySprintAllowed, sprintDistance, fightPoint);
                // 旧玛薇卡等受控冲刺脉冲有独立所有权，不在它未结束时抢松右键。
                bool keyDown = PartyConfig.UseNewHurrySystem || !teapotState.MovementAction.IsCompleted
                    ? fastMode : InputHub.Foreground.IsKeyDown(GIActions.SprintMouse.ToActionKey().ToVK());
                if (teapotState.MovementAction.IsCompleted && TeapotRelayDecisions.NeedsRunSprintUpdate(desiredSprint, fastMode, keyDown))
                {
                    InputHub.Foreground.SimulateAction(GIActions.SprintMouse, desiredSprint ? KeyType.KeyDown : KeyType.KeyUp);
                    if (desiredSprint) LogRestoredSprint();
                    fastMode = desiredSprint;
                }
            }
            else if (waypoint.MoveMode == MoveModeEnum.Dash.Code)
            {
                if (TeapotRelayDecisions.ShouldOrdinarySprint(ordinarySprintAllowed, sprintDistance, fightPoint,
                        !teapotState.HurryOnLogo && !teapotState.OrdinarySprintAfterTravel))
                {
                    if (Math.Abs((fastModeColdTime - DateTime.UtcNow).TotalMilliseconds) > 1000) //冷却一会
                    {
                        fastModeColdTime = DateTime.UtcNow;
                        if (relay == null && !teapotState.HurryOnLogo && !teapotState.OrdinarySprintAfterTravel && dushed && teapotState.Mwktiao)
                        {
                            dushed = false;
                            if (soloStallManaged)
                            {
                                if (teapotState.MovementAction.IsCompleted)
                                {
                                    await teapotState.MovementAction;
                                    teapotState.MovementAction = HoldLegacyDashAsync(teapotState.RelayToken(ct));
                                    async Task HoldLegacyDashAsync(CancellationToken token)
                                    {
                                        try { await SimulateHoldActionAsync(GIActions.SprintMouse, 200, token); }
                                        finally { dushed = true; }
                                    }
                                }
                                else dushed = true;
                            }
                            else Task.Run(async () =>
                            {
                                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyDown);
                                await Delay(200, ct);
                                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                                dushed = true;
                            }, ct);
                        }
                        else
                        {
                            InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                            LogRestoredSprint();
                        }
                    }
                }
            }
            else if (waypoint.MoveMode != MoveModeEnum.Climb.Code) //否则自动短疾跑
            {
                // 使用 E 技能
                if (!yellowBlood && distance > 10 && !string.IsNullOrEmpty(PartyConfig.GuardianAvatarIndex) &&
                    double.TryParse(PartyConfig.GuardianElementalSkillSecondInterval, out var s))
                {
                    if (s < 1)
                    {
                        Logger.LogWarning("元素战技冷却时间设置太短，不执行！");
                        return;
                    }

                    var ms = s * 1000;
                    if ((DateTime.UtcNow - _elementalSkillLastUseTime).TotalMilliseconds > ms)
                    {
                        // 可能刚切过人在冷却时间内
                        if (num <= 5 && (!string.IsNullOrEmpty(PartyConfig.MainAvatarIndex) &&
                                         PartyConfig.GuardianAvatarIndex != PartyConfig.MainAvatarIndex))
                        {
                            await Delay(800, ct); // 总共1s
                        }

                        await UseElementalSkill();
                    }
                }

                // 自动疾跑
                if (ordinarySprintAllowed && distance > 20 && PartyConfig.AutoRunEnabled)
                {
                    // var dashTime = nextDistance > 90 ? 3500 : 2500;
                    if (Math.Abs((fastModeColdTime - DateTime.UtcNow).TotalMilliseconds) > 2500) //冷却时间2.5s，回复体力用
                    {
                        fastModeColdTime = DateTime.UtcNow;
                        InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                        LogRestoredSprint();
                    }
                }
            }

            // 使用小道具会释放全部按键，必须等待受控赶路输入收尾，单角色与接力同样处理。
            if ((!teapotState.ControlsHurryInput || !teapotState.HurryInputBusy) && PathingGadgetDue)
            {
                teapotState.TravelDistance.Invalidate();
                InputHub.ReleaseAll();
                InputHub.Foreground.SimulateAction(GIActions.QuickUseGadget);
                _useGadgetLastUseTime = DateTime.UtcNow;
            }

            await Delay(moveLoopDelayMs, ct);

        }
        
        if (!teapotState.KeepForwardOnDispose || ct.IsCancellationRequested)
        {
            ReleaseContinuousForwardHandoff();
            await DrainContinuousForwardCleanupAsync();
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            // 松 W 已明确终止瓦雷莎疾冲，即使下一帧还有夜魂条也需要重新确认施放。
            if (relay?.LastActive == "瓦雷莎") ResetVaresaTravel(relay.Record("瓦雷莎"));
        }
    }

    private async Task UseElementalSkill()
    {
        if (string.IsNullOrEmpty(PartyConfig.GuardianAvatarIndex))
        {
            return;
        }

        await Delay(200, ct);

        using var skillFrame = CaptureToRectArea();
        if (IsPossessed(skillFrame)) return;
        _elementalSkillLastUseTime = DateTime.UtcNow;
        // 切人
        Logger.LogInformation("切换盾、回血角色，使用元素战技");
        var avatar = await SwitchAvatar(PartyConfig.GuardianAvatarIndex, true);
        if (avatar == null)
        {
            return;
        }

        // 钟离往身后放柱子
        if (avatar.Name == "钟离")
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            await Delay(50, ct);
            InputHub.Foreground.SimulateAction(GIActions.MoveBackward);
            await Delay(200, ct);
        }

        avatar.UseSkill(PartyConfig.GuardianElementalSkillLongPress);

        // 钟离往身后放柱子 后继续走路
        if (avatar.Name == "钟离")
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
        }
    }

    /// <summary>
    /// 精确接近目标 waypoint。
    /// <paramref name="closeDistance"/> 默认 2.0：等价于原硬编码 `Navigation.GetDistance(...) < 2` 行为；
    /// 联机万叶聚物战后回点分支显式传 1.0，缩小停点误差让非万叶玩家落点覆盖万叶 HoldE 风场拾取半径。
    /// <paramref name="tailDelayMs"/> 默认 null：走原 `_hurryOnAvatar 空 ? 1000 : 300` 三元逻辑；
    /// 联机万叶聚物战后回点分支显式传 0，跳过到点后的硬编码 1s 停顿。
    /// 单机 / 联机其它调用点不传新参数即保持原行为，单机零回归。
    /// <summary>
    /// 精确接近目标 waypoint。
    /// <paramref name="closeDistance"/> 默认 2.0：等价于原硬编码 `Navigation.GetDistance(...) < 2` 行为；
    /// 联机万叶聚物战后回点分支显式传 1.0，缩小停点误差让非万叶玩家落点覆盖万叶 HoldE 风场拾取半径。
    /// <paramref name="tailDelayMs"/> 默认 null：走原 `_hurryOnAvatar 空 ? 1000 : 300` 三元逻辑；
    /// 联机万叶聚物战后回点分支显式传 0，跳过到点后的硬编码 1s 停顿。
    /// <paramref name="maxSteps"/> 默认 25：每步约 60ms + 20ms ≈ 80ms，整体上限约 2 秒（适合长距离最后定位）；
    /// 联机万叶聚物战后回点分支已经先用 MoveTo 粗接近至 < 4，故只需少量精接近步数即可，传 10（约 0.8 秒）即可。
    /// 单机 / 联机其它调用点不传新参数即保持原行为，单机零回归。
    /// </summary>
    public Task MoveCloseTo(WaypointForTrack waypoint, double closeDistance = 2.0, int? tailDelayMs = null, int maxSteps = 25,
        string? fastSyncId = null, WaypointForTrack? fastSyncWaypoint = null, bool escapeClimbOnReturn = false,
        bool guardJumpOnReturn = false)
        => MoveCloseToCore(null, waypoint, closeDistance, tailDelayMs, maxSteps, fastSyncId, fastSyncWaypoint,
            escapeClimbOnReturn, guardJumpOnReturn);

    private async Task<bool> MoveCloseToCore(Action<Point2f>? observePickupPosition, WaypointForTrack waypoint,
        double closeDistance = 2.0, int? tailDelayMs = null, int maxSteps = 25, string? fastSyncId = null,
        WaypointForTrack? fastSyncWaypoint = null, bool escapeClimbOnReturn = false, bool guardJumpOnReturn = false,
        PickupWaypointProgress? arrivalPickup = null, TrustedMiniMapPosition? trustedPosition = null)
    {
        bool isRouteMovement = trustedPosition == null && ReturnPositionScope == null;
        if (isRouteMovement && (waypoint.Action == ActionEnum.StopFlying.Code ||
            !TeapotTravelStopDecisions.IsExplicitAirAction(waypoint) && (!TeapotTravelStopDecisions.IsSpecialScript(waypoint.CombatScript) ||
                ContinuousTeapot && ContinuousGroundRoute.PreciseAction(waypoint))))
            await EnsureTeapotFootingAsync(InputHub.CurrentOperationToken ?? ct, allowSwitch: waypoint.Action != ActionEnum.CombatScript.Code);
        trustedPosition ??= ReturnPositionScope ?? GetRoutePositionScope(waypoint);
        Point2f position;
        int targetOrientation;
        bool fastReported = false;  // 抢报一次性短路 bool（fastsync-redesign-parameter-passing spec）
        Logger.LogDebug("精确接近目标点，位置({x2},{y2})", $"{waypoint.GameX:F1}", $"{waypoint.GameY:F1}");

        // 战斗结束后小地图可能短暂消失，等待派蒙头像出现（小地图可见的标志）。
        // 与 MoveTo 入口同款机制：避免循环每步 GetPosition 返回 (0,0) 触发 ResolveAnomalies +
        //   targetOrientation 跳动 → 视角剧烈抖动 → maxSteps 耗光超时（实测联机战后回点必现）。
        // 1500ms 超时不阻塞主流程，恢复失败仍然继续走（兜底逻辑沿用 prePosition / 全局匹配）。
        {
            using var checkScreen = CaptureToRectArea();
            if (!Bv.IsInMainUi(checkScreen))
            {
                var waitStart = DateTime.UtcNow;
                var recovered = false;
                while ((DateTime.UtcNow - waitStart).TotalMilliseconds < 2000)
                {
                    await Delay(100, ct);
                    using var retryScreen = CaptureToRectArea();
                    if (Bv.IsInMainUi(retryScreen))
                    {
                        recovered = true;
                        break;
                    }
                }
                if (!recovered)
                {
                    Logger.LogWarning("MoveCloseTo 等待主界面恢复超时(2000ms)，继续执行");
                }
            }
        }

        var stepsTaken = 0;
        bool arrived = false;
        while (!ct.IsCancellationRequested)
        {
            stepsTaken++;
            if (stepsTaken > maxSteps)
            {
                Logger.LogWarning("精确接近超时");
                break;
            }

            using var screen = CaptureToRectArea();

            EndJudgment(screen);

            // hoeing-return-fightpoint-climb-detect-drop:
            // 仅回点路径（escapeClimbOnReturn==true）启用攀爬脱离；其它所有调用方默认 false 零感知。
            // 复用本帧 screen（无副作用纯查询），检测到攀爬即发一次 Drop，Delay(500) 冷却避免连发。
            bool escapedClimb = escapeClimbOnReturn && Bv.GetMotionStatus(screen) == MotionStatus.Climb;
            if (escapedClimb)
            {
                Logger.LogInformation("[联机] 回点检测到攀爬，发送 Drop 脱离");
                InputHub.Foreground.SimulateAction(GIActions.Drop);
                await Delay(500, ct);
            }

            bool matched = false;
            if (trustedPosition == null)
                (position, _) = await GetPositionAndTime(screen, waypoint, observePickupPosition: observePickupPosition,
                    observeMatch: value => matched = value);
            else
            {
                // 攀爬脱离后用新截图，不拿动作前的画面计算朝向。
                using var fresh = escapedClimb ? CaptureToRectArea() : null;
                (position, _) = await ReadTrustedMovementAsync(trustedPosition, fresh ?? screen, waypoint,
                    isRouteMovement, observePickupPosition, observeMatch: value => matched = value);
                if (position == default) return false;
            }
            if (arrivalPickup != null && matched && !escapedClimb)
                TryPreSwitchKazuha(arrivalPickup, waypoint, position, screen, ArrivalFrameTick(screen));
            var distance = Navigation.GetDistance(waypoint, position);

            // 坐标跳变护栏（hoeing-kazuha-return-movecloseto-jump-guard spec，C2）：
            // 万叶回点近距离精接近时，战斗中偶尔小地图局部误匹配到远处位置。
            // 若不拦截，该错误 position 会被下方 GetTargetOrientation 用于计算朝向，
            // 导致角色朝错误方向越走越远。判定：识别坐标距战斗点(waypoint.X/Y,
            // 小地图图像坐标系)超过 AutoHoeingConfig.KazuhaReturnAbnormalCoordThreshold
            // 即视为异常远点，本小步不前向(continue)，交由下一帧重新识别。
            // 默认 guardJumpOnReturn=false 时整段短路，单机/通用/聚物路径逐字节不变。
            if (guardJumpOnReturn)
            {
                var __cfg = EffectiveHoeingConfig;
                var __jumpThreshold = __cfg.KazuhaReturnAbnormalCoordThreshold;
                // 复用起动层已 PBT 覆盖的纯函数：数值合法且距战斗点 ≤ 阈值 才算可信。
                if (!KazuhaCollectPositionGuardDecisions.IsRecognizedPositionTrustworthy(
                        position, waypoint.X, waypoint.Y, __jumpThreshold))
                {
                    TaskControl.Logger.LogDebug(
                        "[联机][万叶] MoveCloseTo 识别坐标距战斗点 {Dist:F1} > 阈值 {Thr:F1}，判异常远点，本小步跳过",
                        distance, __jumpThreshold);
                    continue;
                }
            }

            // === 路径同步点抢报（fastsync-redesign-parameter-passing spec / OQ-7=a）===
            // fastSyncId == null（单机/未启用）→ ShouldFastReportInPathing 短路返回 false
            // fastSyncWaypoint 非 null → 用「到 sync waypoint 的距离」判断
            var __fastDist = fastSyncWaypoint != null
                ? Navigation.GetDistance(fastSyncWaypoint, position)
                : distance;
            if (FastSyncDecisions.ShouldFastReportInPathing(
                    __fastDist,
                    MultiplayerCoordinator?.EffectiveConfig.FastSyncPathingDistance ?? 10.0,
                    fastSyncId,
                    isMultiplayer: MultiplayerCoordinator != null,
                    isConnected: MultiplayerCoordinator?.IsConnected ?? false,
                    alreadyReported: fastReported,
                    fastSyncEnabled: MultiplayerCoordinator?.EffectiveConfig.FastSyncPointEnabled ?? false))
            {
                fastReported = true;
                var __progress = ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1);
                try
                {
                    // fire-and-forget：上报后立即返回，不阻塞 MoveCloseTo 主流程
                    await MultiplayerCoordinator!.FastReportAsync(fastSyncId!, __progress, ct);
                    Logger.LogInformation("[联机][FastSync] MoveCloseTo 抢报命中 syncId={SyncId} dist={Dist:F2}", fastSyncId, __fastDist);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "[联机][FastSync] MoveCloseTo 抢报异常，已忽略 syncId={SyncId}", fastSyncId);
                }
            }

            if (MoveCloseToDecisions.ShouldStop(distance, closeDistance))
            {
                arrived = true;
                Logger.LogDebug("已到达路径点");
                break;
            }

            targetOrientation = Navigation.GetTargetOrientation(waypoint, position);
            // Logger.LogError("当前坐标1");
            await WaitUntilRotatedTo(targetOrientation, 2);
            // 小碎步接近
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
            Thread.Sleep(60);
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            // InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W).Sleep(60).KeyUp(User32.VK.VK_W);
            await Delay(20, ct);
        }

        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);

        // 到达目的地后停顿（默认行为：_hurryOnAvatar 空=1000ms / 非空=300ms；显式覆盖：tailDelayMs 非 null 时使用，0 即跳过）
        var tail = MoveCloseToDecisions.ComputeTailDelayMs(tailDelayMs, string.IsNullOrEmpty(_hurryOnAvatar));
        if (tail > 0)
        {
            if (arrivalPickup == null)
                await Delay(tail, ct);
            else
                await arrivalPickup.WaitForArrivalTailAsync(tail, ct, Delay);
        }
        return arrived;
    }

    private async Task BeforeMoveCloseToTarget(WaypointForTrack waypoint)
    {
        if (waypoint.MoveMode == MoveModeEnum.Fly.Code && waypoint.Action == ActionEnum.StopFlying.Code)
        {
            if (ProtectTeapotFooting && await TryLandMavuikaOnRouteAsync(waypoint, ct)) return;
            await ActionFactory.GetBeforeHandler(ActionEnum.StopFlying.Code).RunAsync(ct, waypoint);
        }
    }

    private async Task BeforeMoveToTarget(WaypointForTrack waypoint)
    {
        if (waypoint.Action == ActionEnum.UpDownGrabLeaf.Code)
        {
            InputHub.Foreground.Mouse.MiddleButtonClick();
            await Delay(300, ct);
            using var screen = CaptureToRectArea();
            var position = await GetPosition(screen, waypoint);
            var targetOrientation = Navigation.GetTargetOrientation(waypoint, position);
            // Logger.LogError("67858677");
            await WaitUntilRotatedTo(targetOrientation, 10);
            var handler = ActionFactory.GetBeforeHandler(waypoint.Action);
            await handler.RunAsync(ct, waypoint);
        }
        else if (waypoint.Action == ActionEnum.LogOutput.Code)
        {
            Logger.LogInformation(waypoint.LogInfo);
        }
    }

    internal bool CanUseWaypointPickup(Waypoint waypoint)
        => PartyConfig.EnablePickupTargetCount && PickupWaypointApproachWindow.IsPickupTarget(waypoint);

    private bool TryPreSwitchKazuha(PickupWaypointProgress pickup, WaypointForTrack waypoint, Point2f position,
        ImageRegion frame, long frameTick)
    {
        if (!CanUseWaypointPickup(waypoint) || !PickupWaypointApproachWindow.IsWithinStartDistance(waypoint, position, out var distance))
            return false;
        if (pickup.KazuhaSwitchIssued) return true;
        if (!pickup.CanPreSwitch || waypoint.Action != ActionEnum.CombatScript.Code ||
            !PickupCombatScriptExecutor.StartsWithKazuha(waypoint.CombatScript) ||
            _combatScenes?.SelectAvatar(AvatarSwitchIndexDecisions.KazuhaName) is not { } kazuha ||
            SkipRouteRequested || MultiplayerCoordinator?.IsAbortRequested == true ||
            !ContinuousForwardFrameSafe(frame) || Bv.IsInRevivePrompt(frame) || Bv.CurrentAvatarIsLowHp(frame) ||
            ReadStopAvatar(frame) is not { } active || IsTeapotTravelActiveByFrame(active, frame) ||
            !ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64))
            return false;

        ct.ThrowIfCancellationRequested();
        if (!pickup.TryPreSwitchKazuha(InputHub.Foreground, active.Index, kazuha.Index, _combatScenes.AvatarCount))
            return false;
        Logger.LogInformation("【拾取达标】距目标 {Distance:F2}，已发送万叶切换键（{Index}号位），继续寻路", distance, kazuha.Index);
        return true;
    }

    private Action<Point2f>? CreatePickupApproachObserver(PickupWaypointApproachWindow window,
        IReadOnlyList<WaypointForTrack> segment, int currentIndex, bool isLastSegment, string routeName, int segmentOffset)
    {
        if (PickupWaypointApproachWindow.SelectObservationIndex(segment, currentIndex) is not { } targetIndex)
            return null;

        var point = segment[targetIndex];
        var current = segment[currentIndex];
        if (!CanUseWaypointPickup(point) || point.PickupTargetCount is not { } target
            || !PickupWaypointApproachWindow.SharesPositionSpace(current, point))
            return null;

        var pointLabel = $"{routeName} · JSON 第 {segmentOffset + targetIndex + 1} 点";
        if (!window.HasObservationFor(targetIndex))
        {
            int? plannedResume = null;
            if (target.SkipNextWaypoints > 0)
            {
                plannedResume = PickupWaypointSkipDecisions.GetResumeIndex(segment, targetIndex,
                    target.SkipNextWaypoints, isLastSegment, out var skipReason);
                if (!plannedResume.HasValue)
                    Logger.LogWarning("【拾取达标】{Point} 后续跳点不启用：{Reason}；当前节点仍正常计数",
                        pointLabel, skipReason);
            }

            var progress = CombatScriptHandler.TryStartPickup(ct, point, pointLabel, double.PositiveInfinity,
                targetIndex != currentIndex, _combatScenes, counting: false);
            if (progress != null)
                window.Start(targetIndex, progress, plannedResume);
        }

        return position =>
        {
            if (ct.IsCancellationRequested || !CanUseWaypointPickup(point)
                || !PickupWaypointApproachWindow.IsWithinStartDistance(point, position, out var distance))
                return;

            if (window.ActivateForPoint(targetIndex))
                Logger.LogInformation("【拾取达标】{Point} 距目标 {Distance:F2}，开始计数", pointLabel, distance);
        };
    }

    private async Task<int?> AfterMoveToTarget(WaypointForTrack waypoint, Waypoint? nextWaypoint,
        PickupWaypointProgress? pickup = null, int? plannedPickupResume = null, string? pickupPointLabel = null,
        bool keepObservingAfterAction = false, PickupStopWindow? pickupStop = null)
    {
        int? pickupResumeIndex = null;
        if (waypoint.Action == ActionEnum.NahidaCollect.Code
            || waypoint.Action == ActionEnum.PickAround.Code
            || waypoint.Action == ActionEnum.Fight.Code
            || waypoint.Action == ActionEnum.HydroCollect.Code
            || waypoint.Action == ActionEnum.ElectroCollect.Code
            || waypoint.Action == ActionEnum.AnemoCollect.Code
            || waypoint.Action == ActionEnum.PyroCollect.Code
            || waypoint.Action == ActionEnum.CombatScript.Code
            || waypoint.Action == ActionEnum.Mining.Code
            || waypoint.Action == ActionEnum.LinneaMining.Code
            || waypoint.Action == ActionEnum.Fishing.Code
            || waypoint.Action == ActionEnum.ExitAndRelogin.Code
            || waypoint.Action == ActionEnum.EnterAndExitWonderland.Code
            || waypoint.Action == ActionEnum.SetTime.Code
            || waypoint.Action == ActionEnum.UseGadget.Code
            || waypoint.Action == ActionEnum.PickUpCollect.Code)
        {
            // 动作前再检查一次残留摩托；不改变明确要求飞行/跳跃/角色技能的策略，也不补做已达标动作。
            bool continuousGround = ContinuousTeapot && ProtectTeapotFooting && TeapotRelayDecisions.GroundTravel(waypoint.MoveMode);
            bool directFight = continuousGround && ContinuousGroundRoute.IsFight(waypoint) && !HasTravelSync(CurWaypoint.Item1);
            if (pickup?.ReachedToken.IsCancellationRequested != true && !directFight &&
                (TeapotTravelStopDecisions.RequiresFineFooting(waypoint, waypoint.CombatScript) ||
                 continuousGround && ContinuousGroundRoute.PreciseAction(waypoint)))
            {
                using var footingCancellation = pickup != null && InputHub.CurrentOperationToken == null
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, pickup.ReachedToken) : null;
                var token = footingCancellation?.Token ?? InputHub.CurrentOperationToken ?? ct;
                using var footingInput = footingCancellation != null ? InputHub.BeginOperation(token) : null;
                try
                {
                    bool corrected = await EnsureTeapotFootingAsync(token, allowSwitch: waypoint.Action != ActionEnum.CombatScript.Code);
                    if (corrected && waypoint.Type != WaypointType.Orientation.Code && waypoint.Type != WaypointType.ActionOnly.Code)
                    {
                        // 退出技能期间可能已经越过原采集点。用徒步精确重新接近实际目标，不把旧坐标当成功。
                        if (!await MoveCloseToCore(null, waypoint, closeDistance: IsTargetPoint(waypoint) ? 2.0 : 4.0, maxSteps: 40))
                        {
                            if (SoloTravelPoint) throw new TravelPointFailure("退出赶路后未能重新抵达采集节点");
                            throw new RetryException("退出赶路后未能重新抵达采集节点，重试路线");
                        }
                    }
                    else if (corrected && waypoint.Type == WaypointType.Orientation.Code)
                        await FaceTo(waypoint); // 方位点只有朝向要求，不误走到其坐标。
                    token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException error) when (pickup != null && pickup.IsOwnCancellation(error, token, ct))
                {
                    // 补救途中已拾够，交原拾取完成逻辑收尾；真实人工停止仍传播。
                }
            }
            var handler = ActionFactory.GetAfterHandler(waypoint.Action);
            if (pickup != null && CanUseWaypointPickup(waypoint) && handler is CombatScriptHandler combatScriptHandler)
            {
                if (await combatScriptHandler.RunWithPickupAsync(ct, waypoint, pickup, pickupPointLabel, keepObservingAfterAction, PartyConfig))
                    return plannedPickupResume;
            }
            else
            {
                try
                {
                    (InputHub.CurrentOperationToken ?? ct).ThrowIfCancellationRequested();
                    if (Collection != null && handler is CombatScriptHandler)
                    {
                        if (!await CombatScriptHandler.RunObservedAsync(InputHub.CurrentOperationToken ?? ct, waypoint, PartyConfig))
                            Collection.MarkIncomplete(CurWaypoint.Item1, "必要的简易策略未执行完成");
                    }
                    else if (pickupStop?.Observing == true && handler is CombatScriptHandler)
                    {
                        pickupStop.ActionStarting();
                        pickupStop.ActionFinished(await CombatScriptHandler.RunObservedAsync(
                            InputHub.CurrentOperationToken ?? ct, waypoint, PartyConfig));
                    }
                    else
                        await handler.RunAsync(InputHub.CurrentOperationToken ?? ct, waypoint, PartyConfig);
                    (InputHub.CurrentOperationToken ?? ct).ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException error) when (pickup != null
                    && pickup.IsOwnCancellation(error, InputHub.CurrentOperationToken ?? ct, ct)
                    && ActiveCooperativeFight?.IsInterrupted != true && CooperativeContext?.IsAborted != true
                    && MultiplayerCoordinator?.IsAbortRequested != true)
                {
                    // 输入作用域负责松键；达标是本节点的正常结束条件。
                }

                if (pickup?.ReachedToken.IsCancellationRequested == true)
                    pickupResumeIndex = plannedPickupResume;
            }
            
            //统计结束战斗的次数
            if (waypoint.Action == ActionEnum.Fight.Code)
            {
                if (ActiveCooperativeFight?.CheckStop() == true) return pickupResumeIndex;
                SuccessFight++;
            }

            if (pickup is { IsDisposed: false } && pickup.ReachedToken.IsCancellationRequested)
                return plannedPickupResume;

            if (PartyConfig.QuicklySkip && (_lastWaypoint?.Action == ActionEnum.Fight.Code || waypoint.Action == ActionEnum.Fight.Code || nextWaypoint?.Action == ActionEnum.Fight.Code))
            {
                if (nextWaypoint?.Type != WaypointType.Teleport.Code)
                {
                    return pickupResumeIndex;
                }
                
                await Delay(100, ct);
                return pickupResumeIndex;
            }

            if (waypoint.Action == ActionEnum.CombatScript.Code)
            {
                await WaitForNodeTail(PartyConfig.CombatScriptEndDelayMs > 0 ? PartyConfig.CombatScriptEndDelayMs : 1);
            }
            else
            {
                await WaitForNodeTail(895);
            }
        }

        return pickupResumeIndex;

        async Task WaitForNodeTail(int delay)
        {
            if (pickup == null || pickup.IsDisposed)
            {
                await Delay(delay, ct);
                return;
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, pickup.ReachedToken);
            using var inputs = InputHub.CurrentOperationToken == null ? InputHub.BeginOperation(stop.Token) : null;
            try
            {
                await Delay(delay, ct);
            }
            catch (OperationCanceledException error) when (
                pickup.IsOwnCancellation(error, InputHub.CurrentOperationToken ?? stop.Token, ct)
                && ActiveCooperativeFight?.IsInterrupted != true && CooperativeContext?.IsAborted != true
                && MultiplayerCoordinator?.IsAbortRequested != true)
            {
                pickupResumeIndex = plannedPickupResume;
            }
        }
    }

    private async Task<Avatar?> SwitchAvatar(string index, bool needSkill = false , PathingTask? pathingTask = null, bool? forceRefresh = false)
    {
        if (string.IsNullOrEmpty(index) && !(int.TryParse(index, out var idx) && _combatScenes?.GetAvatars().Count <= idx))
        {
            return null;
        }

        var avatar = _combatScenes?.SelectAvatar(int.Parse(index));
        if (avatar == null) return null;
        if (needSkill && !avatar.IsSkillReady())
        {
            Logger.LogInformation("角色{Name}技能未冷却，跳过。", avatar.Name);
            return null;
        }
        
        int previousEatCount = PathingConditionConfig.AutoEatCount;
        var success = avatar.TrySwitch(15);
        if (success)
        {
            await Delay(100, ct);
            return avatar;
        }

        using (var bitmap = CaptureToRectArea())
        {
            var confirmRectArea = bitmap.Find(AutoFightAssets.Get(bitmap).ConfirmRa);
            if (!confirmRectArea.IsEmpty())
            {
                bool revive = Bv.IsInRevivePrompt(bitmap);
                if (revive && !AutoFightTask.FightStatusFlag && AutoEatRecoveryDecisions.ShouldGoStatue(PathingConditionConfig.AutoEatCount))
                {
                    if (await RecoverFailedTravelReviveAsync(avatar, previousEatCount, false, bitmap)) return avatar;
                    return null;
                }
                InputHub.ReleaseAll();
                if (revive && PathingConditionConfig.AutoEatCount < AutoEatRecoveryDecisions.MaxRecoverAttempts)
                    PathingConditionConfig.AutoEatCount++;
                Logger.LogInformation("切人确认弹窗-s1，恢复计数 {Count}", PathingConditionConfig.AutoEatCount);
                confirmRectArea.Click();
                confirmRectArea.ClickTo(-100, 0);
                InputHub.Foreground.SimulateAction(GIActions.QuickUseGadget);
            }
            
            var pixelValue = bitmap.SrcMat.At<Vec3b>(1010,814);
            // var pixelValue2 = bitmap.DeriveCrop(_combatScenes.SelectAvatar(1).IndexRect).SrcMat.At<Vec3b>(1, 1);
            // var pixelValue22 = bitmap.DeriveCrop(_combatScenes.SelectAvatar(2).IndexRect).SrcMat.At<Vec3b>(1, 1);
            if (pathingTask is not null && forceRefresh == true && !(Math.Abs(pixelValue[0] - 50) <= 10 &&
                                                                    Math.Abs(pixelValue[1] - 204) <= 10 &&
                                                                    Math.Abs(pixelValue[2] - 255) <= 10))
            {
                // Logger.LogInformation("切换失败，尝试识别角色-1{t} {t2} {3}",pixelValue[0],pixelValue[1],pixelValue[2]);
                await ValidateGameWithTask(pathingTask,forceRefresh);
            }
        }
        
        if (!AutoFightTask.FightStatusFlag && AutoEatRecoveryDecisions.ShouldGoStatue(PathingConditionConfig.AutoEatCount))
        {
            using var recoveredFrame = CaptureToRectArea();
            bool targetConfirmed = Bv.IsInMainUi(recoveredFrame) && avatar.IsActive(recoveredFrame);
            if (await RecoverFailedTravelReviveAsync(avatar, previousEatCount, targetConfirmed, recoveredFrame)) return avatar;
        }
        Logger.LogInformation("尝试切换角色{Name}失败！ {t}", avatar.Name,forceRefresh);
        return null;
    }

    private async Task<Avatar?> SwitchAvatar2(string index, CancellationToken actionToken, bool needSkill = false, PathingTask? pathingTask = null, bool? forceRefresh = false)
    {
        actionToken.ThrowIfCancellationRequested();
        if (!int.TryParse(index, out var idx) || idx is < 1 or > 5)
        {
            return null;
        }

        var avatar = _combatScenes?.SelectAvatar(int.Parse(index));
        if (avatar == null) return null;
        if (needSkill && !avatar.IsSkillReady())
        {
            Logger.LogInformation("角色{Name}技能未冷却，跳过。", avatar.Name);
            return null;
        }
        
        var success = avatar.TrySwitch2(5, actionToken: actionToken);
        actionToken.ThrowIfCancellationRequested();
        if (success)
        {
            await Delay(100, actionToken);
            return avatar;
        }

        using (var bitmap = CaptureToRectArea())
        {
            actionToken.ThrowIfCancellationRequested();
            var confirmRectArea = bitmap.Find(AutoFightAssets.Get(bitmap).ConfirmRa);
            if (!confirmRectArea.IsEmpty())
            {
                actionToken.ThrowIfCancellationRequested();
                InputHub.ReleaseAll();
                if(PathingConditionConfig.AutoEatCount <2)PathingConditionConfig.AutoEatCount ++;
                Logger.LogInformation("死亡，点击确认-s2 {t}",PathingConditionConfig.AutoEatCount);
                confirmRectArea.Click();
                actionToken.ThrowIfCancellationRequested();
                confirmRectArea.ClickTo(-100, 0);
                actionToken.ThrowIfCancellationRequested();
                InputHub.Foreground.SimulateAction(GIActions.QuickUseGadget);
            }
            
            var pixelValue = bitmap.SrcMat.At<Vec3b>(1010,814);
            // var pixelValue2 = bitmap.DeriveCrop(_combatScenes.SelectAvatar(1).IndexRect).SrcMat.At<Vec3b>(1, 1);
            // var pixelValue22 = bitmap.DeriveCrop(_combatScenes.SelectAvatar(2).IndexRect).SrcMat.At<Vec3b>(1, 1);
            if (pathingTask is not null && forceRefresh == true && !(Math.Abs(pixelValue[0] - 50) <= 10 &&
                                                                    Math.Abs(pixelValue[1] - 204) <= 10 &&
                                                                    Math.Abs(pixelValue[2] - 255) <= 10))
            {
                // Logger.LogInformation("切换失败，尝试识别角色-1{t} {t2} {3}",pixelValue[0],pixelValue[1],pixelValue[2]);
                await ValidateGameWithTask(pathingTask,forceRefresh);
            }
        }
        
        Logger.LogInformation("尝试切换角色{Name}失败！ {t}", avatar.Name,forceRefresh);
        return null;
    }
    
    /// <summary>
    /// 根据时间在两个点之间插值。
    /// </summary>
    /// <param name="startPoint">起点坐标</param>
    /// <param name="endPoint">终点坐标</param>
    /// <param name="startTime">起始时间</param>
    /// <param name="midTime">中间时间</param>
    /// <param name="endTime">结束时间</param>
    /// <returns>中间点坐标</returns>
    public static Point2f InterpolatePointByTime(
        Point2f startPoint,
        Point2f endPoint,
        DateTime startTime,
        DateTime midTime,
        DateTime endTime)
    {
        // 计算时间差
        double totalMillis = (endTime - startTime).TotalMilliseconds;
        double midMillis = (midTime - startTime).TotalMilliseconds;

        // 防止除以0
        if (totalMillis == 0)
            return startPoint;

        // 计算比例
        float t = (float)(midMillis / totalMillis);
        if (t>1.0f)
        {
            t = 1.0f;
        }
        // 插值计算
        float x = startPoint.X + (endPoint.X - startPoint.X) * t;
        float y = startPoint.Y + (endPoint.Y - startPoint.Y) * t;

        return new Point2f(x, y);
    }
    
    private  Point2f prePosition;
    private  DateTime preTime;
    private DateTime _prePositionUpdateTime = DateTime.UtcNow;
    // 与 prePosition / _prePositionUpdateTime 配对：标识 prePosition 所属地图 + 匹配方式，避免跨地图兜底复用。
    // 详见 .kiro/specs/pathexecutor-teleport-fresh-position-fallback-fix/design.md §Glossary / Fix Implementation 改动 2。
    // 任何刷新 prePosition 的位置必须同步刷新此字段；任何失效 prePosition 的位置必须同步置 string.Empty。
    private string _prePositionMapKey = string.Empty;
    //自动构造点位的最大时间
    private int maxAutoPositionTime=10000; 
    private async Task WaitForCloseMap(int maxAttempts, int delayMs)
    {
        await Delay(delayMs, ct);
        for (var i = 0; i < maxAttempts; i++)
        {
            using var capture = CaptureToRectArea();
            if (Bv.IsInMainUi(capture))
            {
                return;
            }

            await Delay(delayMs, ct);
        }
        
    }

    private async Task<Point2f> GetPosition(ImageRegion imageRegion, WaypointForTrack waypoint, Action<Point2f>? observePickupPosition = null)
    {
        var scope = ReturnPositionScope ?? GetRoutePositionScope(waypoint);
        return scope == null
            ? (await GetPositionAndTime(imageRegion, waypoint, observePickupPosition: observePickupPosition)).point
            : (await ReadTrustedMovementAsync(scope, imageRegion, waypoint, ReturnPositionScope == null, observePickupPosition)).point;
    }
    //
    public bool GetPositionAndTimeSuspendFlag = false;
    private async Task<(Point2f point,int additionalTimeInMs)> GetPositionAndTime(ImageRegion imageRegion,
        WaypointForTrack waypoint, bool isPoint = true, Action<Point2f>? observePickupPosition = null,
        Point2f recoveryAnchor = default, Action<bool>? observeMatch = null)
    {
        Point2f MatchPosition(ImageRegion frame, out bool matched)
        {
            if (recoveryAnchor == default)
            {
                return Navigation.GetPosition(frame, waypoint.MapName, waypoint.MapMatchMethod, out matched);
            }

            bool anchorNearWaypoint = Navigation.GetDistance(waypoint, recoveryAnchor) <= 500;
            var result = Navigation.Relocalize(frame, waypoint.MapName, waypoint.MapMatchMethod, recoveryAnchor,
                candidate => anchorNearWaypoint
                    ? Navigation.GetDistance(waypoint, candidate) <= 500
                    : recoveryAnchor.DistanceTo(candidate) <= 200);
            matched = result != default;
            return result;
        }

        var position = MatchPosition(imageRegion, out bool originalMatched);
        bool matchedForHistory = originalMatched;
        if (!originalMatched)
        {
            observeMatch?.Invoke(false); // 先撤销旧采样的赶路权限，再进入恢复/兜底流程。
            ReleaseContinuousForwardHandoff();
            await DrainContinuousForwardCleanupAsync();
        }
        int time = 0;
        if (position == new Point2f())
        {
            ReleaseContinuousForwardHandoff();
            observePickupPosition?.Invoke(default); // 尾窗不能沿用定位丢失前的坐标。
            if (!Bv.IsInMainUi(imageRegion))
            {
                if (isPoint)
                {
                    Logger.LogDebug("小地图位置定位失败，且当前不是主界面，进入异常处理");
                    await ResolveAnomalies(imageRegion);
                    // 异常处理后重新截图并重试获取坐标
                    imageRegion = CaptureToRectArea();
                    position = MatchPosition(imageRegion, out matchedForHistory);
                    if (position == new Point2f())
                    {
                        Logger.LogDebug("异常处理后重试获取坐标仍然失败");
                    }
                    else
                    {
                        Logger.LogInformation("异常处理后重试获取坐标成功: ({x},{y})", position.X, position.Y);
                    }
                }
                else
                {
                    return (position,time);
                }
            }
        }

        var distance = Navigation.GetDistance(waypoint, position);
        // 观察只使用本次定位，不能拿下方用于脱困的历史坐标判断玩家已经接近目标。
        if (observePickupPosition != null && position != default)
            observePickupPosition(double.IsFinite(distance) && distance <= 500 ? position : default);
        //中途暂停过，地图未识别到
        if (position is {X:0,Y:0} && GetPositionAndTimeSuspendFlag && HasNoPendingMovementRevival())
        {
            GetPositionAndTimeSuspendFlag = false;
            throw new RetryNoCountException("可能暂停导致路径过远，重试一次此路线！");
        }
        if ((position == default && waypoint.Misidentification.Type.Contains("unrecognized")) ||
            (distance > 500 && waypoint.Misidentification.Type.Contains("pathTooFar")))
        {
            observeMatch?.Invoke(false);
            ReleaseContinuousForwardHandoff();
            await DrainContinuousForwardCleanupAsync();
            // 有锚点的重定位需要本帧实测结果，不能把旧坐标当作重新识别成功。
            if (recoveryAnchor == default && waypoint.Misidentification.HandlingMode == "previousDetectedPoint")
            {
                // 三元判定：prePosition 非空 + 5 秒新鲜 + mapKey 一致。
                // 详见 .kiro/specs/pathexecutor-teleport-fresh-position-fallback-fix/design.md §Fix Implementation 改动 4。
                var __mapKey = $"{waypoint.MapName}|{waypoint.MapMatchMethod}";
                var __ageMs = (DateTime.UtcNow - _prePositionUpdateTime).TotalMilliseconds;
                var __sameMapKey = _prePositionMapKey == __mapKey;
                var __fallbackUsable = PrePositionFallbackDecisions.IsFallbackUsable(prePosition == default, __ageMs, __sameMapKey);

                if (__fallbackUsable)
                {
                    position = prePosition;
                    if (isPoint)
                    {
                        imageRegion = CaptureToRectArea();
                        var retryPos = Navigation.GetPosition(imageRegion, waypoint.MapName, waypoint.MapMatchMethod, out bool retryMatched);

                        if (retryPos is not { X: 0, Y: 0 })
                        {
                            position = retryPos;
                            if (retryMatched && Navigation.GetDistance(waypoint, retryPos) <= 500)
                            {
                                prePosition = retryPos;
                                _prePositionUpdateTime = DateTime.UtcNow;
                                _prePositionMapKey = __mapKey;
                                Logger.LogInformation("未识别到具体路径，重试成功");
                            }
                        }
                        else
                        {
                            // 重试失败，保持使用 prePosition
                            Logger.LogDebug("重试失败，使用prePosition=({px},{py})", prePosition.X, prePosition.Y);
                        }
                    }
                }
                else if (prePosition != default)
                {
                    // prePosition 失效（5 秒过期 / mapKey 不一致），重置导航触发全局匹配
                    Logger.LogWarning("prePosition 失效（age={AgeMs:F0}ms / sameMapKey={SameMapKey}），触发全局匹配重新定位",
                        __ageMs, __sameMapKey);
                    Navigation.Reset();
                    prePosition = default;
                    _prePositionMapKey = string.Empty;
                }
            }else if (waypoint.Misidentification.HandlingMode == "mapRecognition"){
                //大地图识别坐标：先结束冰神异步输入，避免 E/右键延续到地图界面。
                StopContinuousMovementForRecovery();
                if (_relayActionPoint is { } hurryPoint && hurryPoint.ControlsHurryInput) await _relayActionPoint.StopRelayActionAsync(ct);
                DateTime start = DateTime.UtcNow;
                TpTask tpTask = new TpTask(ct);
                await tpTask.OpenBigMapUi(mapName: waypoint.MapName);
                try
                {
                    position =MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod).ConvertGenshinMapCoordinatesToImageCoordinates(tpTask.GetPositionFromBigMap(waypoint.MapName));
                }
                catch (Exception e)
                {
                    Logger.LogInformation(@$"地图中心点识别失败！");
                }
               
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                //Bv.IsInMainUi(imageRegion);
                await WaitForCloseMap(10,200);
                DateTime end = DateTime.UtcNow;
                time=(int)(end - start).TotalMilliseconds;
                Logger.LogInformation(@$"未识别到具体路径，打开地图计算中心点({position.X},{position.Y})");
            }
            
            /*if (prePosition!=default)
            {*/
                //position = InterpolatePointByTime(prePosition,new Point2f((float)waypoint.GameX,(float)waypoint.GameY),preTime,DateTime.Now,preTime.AddMilliseconds(maxAutoPositionTime));
                //Logger.LogInformation(@$"未识别到具体路径，预测其路径为（{position.X},{position.Y}）,开始结束点位为：（{prePosition.X},{prePosition.Y}）（{waypoint.GameX},{waypoint.GameY}）");
                //Point2f GetBigMapCenterPoint(string mapName)

               // Logger.LogInformation(@$"未识别到具体路径，打开地图计算中心点({position.X},{position.Y})");
                //position =prePosition;
           // }

        }
        else
        {
            if (matchedForHistory && position is not { X: 0, Y: 0 } && distance <= 500)
            {
                prePosition = position;
                _prePositionUpdateTime = DateTime.UtcNow;
                _prePositionMapKey = $"{waypoint.MapName}|{waypoint.MapMatchMethod}";
            }

            preTime = DateTime.UtcNow;
        }

        // 缓存兜底和其他恢复帧只服务原寻路，不能作为本帧连续疾冲交接的证据。
        observeMatch?.Invoke(originalMatched && double.IsFinite(distance) && time == 0 &&
            // 远距离实测值仍可用于稳定的长路段；触发错误坐标兜底时不授权原帧。
            !(distance > 500 && waypoint.Misidentification.Type.Contains("pathTooFar")));
        //Logger.LogDebug("识别到路径："+position.X+","+position.Y);
        return (position,time);
    }

    private async Task WaitUntilRotatedTo(int targetOrientation, int maxDiff)
    {
        // Logger.LogError("旋转视角2");
        if (await CameraRotateService.WaitUntilRotatedTo(_rotateTask, ct, targetOrientation, maxDiff))
        {
            // 旋转成功，重置连续超时计数
            _consecutiveRotationTimeoutCount = 0;
            return;
        }
        await ResolveAnomalies();
        if (await CameraRotateService.WaitUntilRotatedTo(_rotateTask, ct, targetOrientation, maxDiff))
        {
            // 第二次旋转成功，重置连续超时计数
            _consecutiveRotationTimeoutCount = 0;
            return;
        }

        // 两次旋转都超时，累加连续超时计数
        _consecutiveRotationTimeoutCount++;
        Logger.LogWarning("连续{Count}次视角转动超时，放弃当前路径点", _consecutiveRotationTimeoutCount);
        if (_consecutiveRotationTimeoutCount >= 20)
        {
            Logger.LogWarning("连续{Count}次视角转动超时，放弃当前路径点", _consecutiveRotationTimeoutCount);
            if (SoloTravelPoint) throw new TravelPointFailure("连续20次视角转动超时");
            throw new RetryException("连续20次视角转动超时，放弃当前路径点");
        }
    }

    /**
     * 处理各种异常场景
     * 需要保证耗时不能太高
     */
    public async Task ResolveAnomalies(ImageRegion? imageRegion = null)
    {
        ReleaseContinuousForwardHandoff();
        await DrainContinuousForwardCleanupAsync();
        StopContinuousMovementForRecovery();
        if (_relayActionPoint is { } hurryPoint && hurryPoint.ControlsHurryInput)
        {
            await _relayActionPoint.StopRelayActionAsync(ct);
            imageRegion = null; // 动作松开后重新截图，不能拿取消前的画面点击。
        }
        using var ownedImageRegion = imageRegion == null ? CaptureToRectArea() : null;
        imageRegion ??= ownedImageRegion!;

        // 一些异常界面处理
        var cookRa = imageRegion.Find(RecognitionAssets.Get("AutoSkip", "Cook", imageRegion));
        var closeRa = imageRegion.Find(RecognitionAssets.Get("AutoSkip", "PageCloseMain", imageRegion));
        var closeRa2 = imageRegion.Find(ElementAssets.Instance.PageCloseWhiteRo);
        var closeRa3 = imageRegion.Find(RecognitionAssets.Get("AutoSkip", "PageClose", imageRegion));
        var closeRa4 = imageRegion.Find(AutoFightAssets.Get(imageRegion).ConfirmRa);
        var closeRa5 = imageRegion.Find(ElementRecognition.Get("PartyBtnChooseView", imageRegion));
        var anyFound = cookRa.IsExist() || closeRa.IsExist() || closeRa2.IsExist() || closeRa3.IsExist() || closeRa4.IsExist() ||closeRa5.IsExist();
        if (anyFound)
        {
            // 排除大地图
            if (Bv.IsInBigMapUi(imageRegion))
            {
                return;
            }

            Logger.LogInformation("检测到其他界面，使用ESC关闭界面");
            InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
            await Delay(1000, ct); // 等待界面关闭
        }


        // 处理月卡
        await _blessingOfTheWelkinMoonTask.Start(ct);

        if (PartyConfig.AutoSkipEnabled)
        {
            // 判断是否进入剧情
            await AutoSkip();
        }
    }

    private async Task AutoSkip()
    {
        using var ra = CaptureToRectArea();
        var disabledUiButtonRa = ra.Find(RecognitionAssets.Get("AutoSkip", "DisabledUiButton", ra));
        if (disabledUiButtonRa.IsExist())
        {
            Logger.LogWarning("进入剧情，自动点击剧情直到结束");
            if (_autoSkipTrigger == null)
            {
                _autoSkipTrigger = new AutoSkipTrigger(new AutoSkipConfig
                {
                    Enabled = true,
                    QuicklySkipConversationsEnabled = true, // 快速点击过剧情
                    ClosePopupPagedEnabled = true,
                    ClickChatOption = "优先选择最后一个选项",
                });
                // 这个实例由路径追踪自己驱动，不经过调度器，需要手动进入启用状态
                _autoSkipTrigger.OnEnabled(null);
            }
            int noDisabledUiButtonTimes = 0;
            while (true)
            {
                using var captureContent = new CaptureContent(CaptureToRectArea());
                var currentCapture = captureContent.CaptureRectArea;
                disabledUiButtonRa = currentCapture.Find(RecognitionAssets.Get("AutoSkip", "DisabledUiButton", currentCapture));
                if (disabledUiButtonRa.IsExist())
                {
                    _autoSkipTrigger.OnCapture(captureContent);
                    noDisabledUiButtonTimes = 0;
                }
                else
                {
                    noDisabledUiButtonTimes++;
                    if (noDisabledUiButtonTimes > 10)
                    {
                        Logger.LogInformation("自动剧情结束");
                        break;
                    }
                }
                await Delay(210, ct);
            }
        }
    }

    private void EndJudgment(ImageRegion ra)
    {
        if (EndAction != null && EndAction(ra))
        {
            throw new HandledException("达成结束条件，结束地图追踪");
        }
    }
}

/// <summary>
/// MoveCloseTo 判停 + 尾部 Delay 数值化为纯函数，让 PBT-1 / PBT-2 可在不依赖 Navigation / Delay
/// 的前提下守住默认参数下与原硬编码 (`< 2` / `1000` / `300`) 行为完全等价。
/// 详见 design.md §6 PBT-1 / PBT-2。
/// </summary>
public static class MoveCloseToDecisions
{
    /// <summary>判定是否应停止靠近：传入当前距离与可选阈值，返回是否应该 break。</summary>
    public static bool ShouldStop(double distance, double closeDistance) => distance < closeDistance;

    /// <summary>
    /// 计算尾部 Delay 毫秒数：tailDelayMs 非 null 时直接使用（含 0、负数 —— 调用方负责自然数语义）；
    /// null 时走 _hurryOnAvatar 三元逻辑（empty=1000ms / non-empty=300ms）。
    /// </summary>
    public static int ComputeTailDelayMs(int? tailDelayMs, bool hurryOnAvatarEmpty)
    {
        var defaultTail = hurryOnAvatarEmpty ? 1000 : 300;
        return tailDelayMs ?? defaultTail;
    }
}
