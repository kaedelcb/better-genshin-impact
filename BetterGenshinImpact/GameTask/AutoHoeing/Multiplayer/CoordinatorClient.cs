#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Gateway;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun;
using BetterGenshinImpact.Shared.CooperativeRerun;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;

/// <summary>
/// SignalR 客户端：负责与服务端通信。
/// 简化版：移除旧协调机制（MemberStatus、RouteSkipped、WaitPointReport、AbortAndRealign、RouteEnforceSync），
/// 保留基础连接、心跳、进度查询、异常通知等新机制所需功能。
///
/// 切片 8（BGI 侧 v3 迁移）：通信全部改走新协议（/gateway + evt 信封），由
/// <see cref="BgiGatewayClient"/> 承载传输（session.hello 握手、Dispatch/Query 两入口、evt 单订阅分发）。
/// 本类公开面（23 个事件 / 全部方法签名 / 属性 / 断线自愈语义）与迁移前逐字等价，
/// 变化只在"线上消息形状"：65 个旧 Hub 方法 → 网关消息名（映射表见 GatewayProtocol 与服务器
/// GatewayProtocol.LegacyMethodMap/LegacyEventMap）。
/// </summary>
public partial class CoordinatorClient : IAsyncDisposable
{
    private readonly ILogger<CoordinatorClient> _logger = App.GetLogger<CoordinatorClient>();
    private BgiGatewayClient? _gateway;
    private Timer? _heartbeatTimer;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _roomLock = new();
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private RoomSession? _roomSession;
    private long _roomEpoch;
    private int _heartbeatRunning;
    private bool _taskStopped;
    private bool _taskLifetimeBound;
    private CancellationTokenRegistration _taskCancellation;

    // 每次显式建房/入房建立新上下文；后台重连只能恢复冻结的原房间身份。
    private sealed class RoomSession(long epoch, string roomCode, string name, string? uid, string? batchId)
    {
        public long Epoch { get; } = epoch;
        public string RoomCode { get; } = roomCode;
        public string Name { get; } = name;
        public string? Uid { get; } = uid;
        public string? BatchId { get; } = batchId;
        public string? StandbySessionId { get; init; }
        public bool IsRoomOwner { get; init; }
        public bool StandbyOnly { get; init; }
        public HostWorldState? FrozenHostWorld { get; set; }
        public CancellationTokenSource End { get; } = new();
        public TaskCompletionSource<bool> Ready { get; set; } = NewReady();
        public bool Ended { get; set; }
        public long RecoveryStarted { get; set; }
        public long TransportGeneration { get; set; }
        public string? TransportId { get; set; }
    }
    private static TaskCompletionSource<bool> NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public event Action<string>? SessionFailed;

    private RoomSession BeginRoomSession(string code, string name, string? uid, string? batchId,
        string? standbySessionId = null, bool isRoomOwner = false, bool standbyOnly = false)
    {
        EndRoomSession("room-replaced");
        lock (_roomLock)
        {
            _lifetimeCts.Token.ThrowIfCancellationRequested();
            if (_taskStopped) throw new MultiplayerSessionFailedException("本次联机任务的房间准入已撤销");
            var session = new RoomSession(++_roomEpoch, code, name, uid, batchId)
            {
                StandbySessionId = standbySessionId, IsRoomOwner = isRoomOwner, StandbyOnly = standbyOnly,
            };
            _roomSession = session;
            _worldStateMonitor?.NotifyHeartbeatSuccess(); // 新房间不继承旧房间的心跳失败。
            _currentRoomCode = code;
            _playerName = name;
            _playerUid = uid;
            _isInRoom = false;
            _selfClosingRoom = false;
            return session;
        }
    }

    private bool IsCurrent(RoomSession session)
    {
        lock (_roomLock) return ReferenceEquals(_roomSession, session) && !session.Ended && !_taskStopped && !_lifetimeCts.IsCancellationRequested;
    }

    private string? CurrentTransportId => _testConnectionIdOverride ?? _gateway?.ConnectionId;

    private bool IsCurrentTransport(RoomSession session, long generation)
    {
        lock (_roomLock) return IsCurrent(session) && session.TransportGeneration == generation
            && session.TransportId == CurrentTransportId;
    }

    private void MarkRoomReady(RoomSession session, long? expectedTransportGeneration = null)
    {
        lock (_roomLock)
        {
            if (!IsCurrent(session) || expectedTransportGeneration.HasValue
                && !IsCurrentTransport(session, expectedTransportGeneration.Value)) return;
            session.TransportId = CurrentTransportId;
            _isInRoom = true;
            _isReconnecting = false;
            session.RecoveryStarted = 0;
            session.Ready.TrySetResult(true);
        }
        if (expectedTransportGeneration.HasValue)
            _logger.LogInformation("[联机] 重连成功，服务器已确认本机重新加入原房间 {Room}，可以继续同步", session.RoomCode);
    }

    internal void BindTaskLifetime(CancellationToken taskToken)
    {
        lock (_roomLock)
        {
            if (_taskLifetimeBound) return;
            _taskLifetimeBound = true;
        }
        _taskCancellation = taskToken.Register(() =>
        {
            lock (_roomLock) _taskStopped = true;
            _worldPlanStopCts.Cancel();
            EndRoomSession("task-cancelled");
        });
    }

    internal bool TryRevokeRoomAdmission(long? expectedEpoch)
    {
        lock (_roomLock)
        {
            if (_roomSession?.Epoch != expectedEpoch) return false;
            _taskStopped = true;
            return true;
        }
    }

    private void DetachRoomForExplicitChange()
    {
        RoomSession? old;
        lock (_roomLock) old = _roomSession;
        EndRoomSession("explicit-room-change", expectedEpoch: old?.Epoch);
        lock (_roomLock)
            if (ReferenceEquals(_roomSession, old)) _roomSession = null;
    }

    internal void EndRoomSession(string reason, bool notifyFailure = false, long? expectedEpoch = null,
        long? expectedTransportGeneration = null)
    {
        RoomSession? session;
        lock (_roomLock)
        {
            session = _roomSession;
            if (session == null || session.Ended || expectedEpoch.HasValue && session.Epoch != expectedEpoch
                || expectedTransportGeneration.HasValue && (!IsCurrentTransport(session, expectedTransportGeneration.Value)
                    || _isInRoom && !_isReconnecting)) return;
            session.Ended = true;
            _worldStateMonitor?.NotifyHeartbeatSuccess();
            _isInRoom = false;
            _isReconnecting = false;
            session.Ready.TrySetResult(false);
        }
        try { session.End.Cancel(); }
        catch (AggregateException ex) { _logger.LogWarning(ex, "[联机] 房间退出取消回调异常"); }
        if (notifyFailure)
        {
            SessionFailed?.Invoke(reason);
            _logger.LogError("[联机] 原房间 {Room} 未能恢复，本场联机停止。原因：{Reason}", session.RoomCode, reason);
        }
    }

    /// <summary>只准入原房间 Hello + Join 已确认的业务；从不创建新房间或重放路线。</summary>
    public async Task WaitForBusinessReadyAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var budget = CreateRpcBudget(ct, TimeSpan.FromSeconds(120), includeRoom: false);
        while (true)
        {
            RoomSession? session;
            Task<bool>? ready;
            lock (_roomLock)
            {
                session = _roomSession;
                // 保留既有无真实连接测试种子；生产路径必须有显式房间上下文。
                if (session == null && _testIsConnectedOverride == true && _roomEpoch == 0 && !_taskStopped) return;
                if (session == null || session.Ended || _taskStopped)
                    throw new MultiplayerSessionFailedException("原联机房间已结束");
                if (IsConnected && _isInRoom && !_isReconnecting && session.Ready.Task.IsCompletedSuccessfully
                    && session.TransportId == CurrentTransportId)
                    return;
                if ((!IsConnected || session.TransportId != CurrentTransportId) && !_isReconnecting)
                {
                    session.TransportGeneration++;
                    session.TransportId = CurrentTransportId;
                    _isReconnecting = true;
                    _isInRoom = false;
                    session.RecoveryStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    session.Ready = NewReady();
                }
                ready = session.Ready.Task;
            }
            if (!await ready.WaitAsync(RecoveryRemaining(session), budget.Token))
                throw new MultiplayerSessionFailedException("原联机房间恢复未确认");
            ct.ThrowIfCancellationRequested();
        }
    }

    private TimeSpan RecoveryRemaining(RoomSession session)
    {
        var total = _testRoomRecoveryBudget ?? TimeSpan.FromSeconds(120);
        var remaining = session.RecoveryStarted == 0 ? total
            : total - System.Diagnostics.Stopwatch.GetElapsedTime(session.RecoveryStarted);
        if (remaining <= TimeSpan.Zero) throw new TimeoutException("原房间恢复总预算已耗尽");
        return remaining;
    }

    internal long? CurrentRoomEpoch { get { lock (_roomLock) return _roomSession?.Epoch; } }

    private CancellationTokenSource CreateRpcBudget(CancellationToken ct, TimeSpan? timeout = null, bool includeRoom = true)
    {
        CancellationToken roomToken;
        lock (_roomLock) roomToken = includeRoom ? _roomSession?.End.Token ?? CancellationToken.None : CancellationToken.None;
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token, roomToken);
        budget.CancelAfter(timeout ?? _testAuxiliaryBudget ?? TimeSpan.FromSeconds(10));
        return budget;
    }

    // === 测试种子（[InternalsVisibleTo("BetterGenshinImpact.UnitTest")]）===
    // 抽出 NotifyKazuhaCollectStartedAsync 内的发送动作，让 PBT 可注入 fake 代理断言
    // "客户端 IsValid 守卫不让 NaN/Inf/(0,0) 进入 SignalR 序列化路径"。
    // 仅作用于 NotifyKazuhaCollectStartedAsync；其他 Notify*Async 仍直接调网关原语不变。
    // 详见 spec kazuha-collect-point-nan-signalr-serialization-fix。
    //
    // 切片 8 说明：种子签名保持旧线形（Hub 方法名 + 逐参数组）不变，默认实现负责把
    // ("NotifyKazuhaCollectStarted", [syncKey, collectX, collectY]) 翻译成 v3 信封
    // kazuha.notifyCollectStarted 再经网关发出——历史教训沿用：SignalR 扩展方法没有
    // (string, object?[], CancellationToken) 重载，逐参展开必须走正确的多参入口。
    internal Func<string, object?[], Task> _invokeHubAsync;

    // 测试种子：单元测试可强制 IsConnected==true，绕开真实的网关连接。
    // 仅在测试中赋值；生产路径下保持 null → IsConnected fallback 到网关连接状态。
    internal bool? _testIsConnectedOverride;
    internal TimeSpan? _testStrictWaitBudget;
    internal Mistletoe.Shared.RoomExecutionRules? SyncWaitRules { get; set; }
    internal TimeSpan? _testAuxiliaryBudget;
    internal TimeSpan? _testRoomRecoveryBudget;
    internal string? _testConnectionIdOverride;
    internal int? _testWaitRetryIntervalMs;

    // 保存房间信息用于重连
    private string? _currentRoomCode;
    private string? _playerName;
    private string? _playerUid;

    // === 路线进度信息（BUG 1：保留用于线路协调检查）===
    private int _currentRouteIndex = -1;
    private DateTime _routeStartTime;
    private double _routeEstimatedSeconds;

    // === SignalR 断线重连 ===
    private volatile bool _isReconnecting;
    private volatile bool _isInRoom;

    private WorldStateMonitor? _worldStateMonitor;

    // === 玩家名称缓存（用于日志显示）===
    private readonly ConcurrentDictionary<string, string> _playerNameCache = new();

    public event Action<List<PlayerInfo>>? PlayerListUpdated;
    public event Action<string>? AllArrived;
    /// <summary>专用同步门禁失败（例如轮末七天神像确认失败），不等同于房间级协同中止。</summary>
    public event Action<string, string>? SyncBarrierFailedReceived;
    public event Action<string>? AllFightDone;
    public event Action<List<string>>? RouteDiffReceived;
    public event Action? RouteVerificationPassed;
    public event Action? OnDegraded;
    public event Action<string>? RoomClosed;
    public event Action? RouteVerificationAllDone;

    /// <summary>服务端判定全员达经验上限后广播（multiplayer-hoeing-exp-cap-stop）。无参。
    /// 旧客户端不订阅 → 广播静默丢弃，行为退化为不提前终止。</summary>
    public event Action? AllReachedExpCap;

    public event Action<string>? KazuhaPlayerUpdated;
    public event Action? AllWorldJoined;
    public event Action<bool>? HostReadyChanged;
    public event Action<List<string>>? HostRouteListReady;
    public event Action<string, int, bool>? PlayerAnomalyNotifyReceived; // playerUid, routeIndex, passedSyncPoint
    public event Action<string, int, int>? PlayerAnomalyNotifyFightPointReceived; // playerUid, routeIndex, fightPointId
    public event Action<string>? PlayerAnomalyRecoveredReceived; // playerUid
    public event Action<int>? StartRouteReceived; // targetRouteIndex

    // === 成员状态广播接收（guard-multiplayer-peerdrop-visual-blind 方案A）===
    // 服务端 HeartbeatMonitor 掉线删除时广播 MemberStatusChanged(uid,"Offline",long.MaxValue)。
    // 载荷：playerUid, status, targetProgress。仅当 status=="Offline" 时表示真掉线（服务端已过宽限期+心跳判死）。
    // 服务端异常上报 hub 方法不回环广播本事件，故收到 Offline 只来自真实掉线删除。
    public event Action<string, string, long>? MemberStatusChangedReceived;

    // === 版本一致性校验事件（hoeing-multiplayer-version-compatibility-check）===
    /// <summary>
    /// 服务端版本校验判定加入者与房间基准版本不兼容、硬阻断加入时触发。
    /// 载荷为 Check_Result（双方版本号、是否通配、统一版本引导文案）。
    /// JoinRoomAsync 仍返回 false，本事件仅作旁路提示，不改返回语义（U4.1）。
    /// </summary>
    public event Action<Models.VersionCheckResult>? VersionCheckRejected;

    // === 集体卡死跳段事件（multiplayer-mutual-wait-collective-skip spec）===
    /// <summary>
    /// 服务端集体卡死监测触发后，请求落后玩家跳到 targetProgress 对应段。
    /// 载荷：targetProgress (long)。
    /// 旧客户端不订阅此事件 → 服务端广播被静默丢弃，行为退化到 60s 超时（preservation §3.9）。
    /// </summary>
    public event Action<long>? RequestSkipToProgressReceived;

    /// <summary>
    /// 集体跳段请求（collective-skip-applied-ack）：带 skipId 的新形态。
    /// 与 <see cref="RequestSkipToProgressReceived"/> 同时触发（后者只带 targetProgress），
    /// 保证旧订阅方行为不变；新流程（幂等去重 + Applied 回报）只订阅本事件。
    /// </summary>
    public event Action<Models.CollectiveSkipRequest>? CollectiveSkipRequested;

    /// <summary>
    /// 集体跳段 Applied 汇总（collective-skip-applied-ack）：服务端确认全部必要成员
    /// 都已回报 Applied（或失败）后广播。仅用于清理本地活动跳段状态；
    /// 最终汇合仍由既有同步点（AllArrived 路径）完成，本事件不驱动跳转。
    /// </summary>
    public event Action<Models.CollectiveSkipRequest>? CollectiveSkipAppliedAllReceived;

    // === 路线边界锚点事件（route-anchor）===
    /// <summary>
    /// 锚点已放行（服务端授权进入下一条路线）。载荷为权威快照的字段子集；
    /// 事件只负责"尽快查询"，不作为唯一正确性来源（方案正文第 7 章）。
    /// </summary>
    public event Action<Models.RouteAnchorSnapshotDto>? RouteAnchorReleasedReceived;

    /// <summary>锚点已停止（无法确认全员安全收口，整队停止）。</summary>
    public event Action<Models.RouteAnchorSnapshotDto>? RouteAnchorStoppedReceived;

    /// <summary>锚点状态已变化（仅作查询提示，不带业务数据）。</summary>
    public event Action? RouteAnchorChangedReceived;

    /// <summary>
    /// 收到定向 Pull 命令（route-anchor）：需要把本机拉回当前路线边界。
    /// 处理器只负责登记与校验，真正的执行（取消当前路线子任务/跳转）由调用方在安全点完成。
    /// </summary>
    public event Action<Models.RouteAnchorPullCommand>? RouteAnchorPullReceived;

    /// <summary>
    /// 服务端连续触发协同跳段达上限后的降级广播。载荷：reason (string)。
    /// 触发后客户端走 OnConsecutiveSyncTimeoutExceeded 等价路径协调停止（OQ-5 A）。
    /// </summary>
    public event Action<string>? CollectiveSkipDegradedReceived;

    // === 协同中止广播（hoeing-multiplayer-coordinated-abort-restart）===
    /// <summary>
    /// 任一端真异常中止上报服务器后，服务器广播全房间。载荷：reason, reporterUid。
    /// 旧客户端不订阅 → 广播静默丢弃，行为退化为本地守护判定（同现状）。
    /// </summary>
    public event Action<string?, string?>? CoordinatedAbortReceived;

    // === 万叶聚物同步事件 ===
    /// <summary>
    /// 万叶玩家发起聚物动作时触发，载荷为：
    ///   - playerUid: 发起者 PlayerUid
    ///   - syncKey: 当前周期 syncKey
    ///   - collectX/Y: 聚物点小地图坐标，无效时为 NaN
    ///     （multiplayer-kazuha-collect-point-broadcast）。
    /// </summary>
    public event Action<string, string, double, double>? KazuhaCollectStarted;

    // === 路线变体一致性校验事件（route-variant-sync-by-logical-id spec / R6 / R8）===
    /// <summary>服务端按 LogicalRouteId 分组比对全部通过时触发（无参）。</summary>
    public event Action? RouteVariantConsistencyPassed;
    /// <summary>
    /// 服务端校验失败时触发。载荷：logicalRouteId（空字符串表示 30s 超时）+ playerItems（connId → 该玩家上报的 schema）。
    /// </summary>
    public event Action<string, Dictionary<string, Models.RouteVariantSchemaItem>>? RouteVariantConsistencyFailed;

    public List<PlayerInfo> CurrentPlayerList { get; set; } = new();
    public int CurrentRoomPlayerCount { get; set; }
    public string HostPlayerUid { get; set; } = string.Empty;
    public bool IsHost => _playerUid == HostPlayerUid;
    public bool IsConnected => _testIsConnectedOverride ?? (_gateway?.IsConnected ?? false);
    public bool IsInRoom => _isInRoom;
    public bool IsReconnecting => _isReconnecting;

    /// <summary>
    /// 当前玩家 UID（公开属性）
    /// </summary>
    public string PlayerUid => _playerUid ?? "";

    /// <summary>
    /// 当前玩家 UID（别名，用于兼容 TeamManager 等调用方）
    /// </summary>
    public string MyPlayerUid => _playerUid ?? "";

    /// <summary>
    /// 当前路线索引
    /// </summary>
    public int CurrentRouteIndex => _currentRouteIndex;
    public CooperativeRerunSession? CooperativeSession { get; internal set; }
    public bool SupportsCooperativeRerun => _gateway?.SupportsCapability(RerunProtocol.Capability) == true;

    internal bool SupportsCoordinatedStandby => _gateway?.SupportsCapability(GatewayProtocol.CoordinatedStandbyCapability) == true;

    /// <summary>
    /// 服务端是否宣告支持路线边界锚点（route-anchor）。
    /// 客户端据此决定本会话是否激活锚点：服务端不支持时保持原有行为（不发送任何锚点协议）。
    /// </summary>
    public bool SupportsRouteAnchor
        => _gateway?.SupportsCapability(BetterGenshinImpact.Shared.RouteAnchor.RouteAnchorProtocol.Capability) == true;

    public async Task<RerunSnapshot> SendCooperativeRerunAsync(RerunRequest request, CancellationToken ct)
    {
        if (!IsConnected || !IsInRoom || IsReconnecting || _gateway == null)
            throw new InvalidOperationException("Cooperative rerun transport is not joined.");
        if (!SupportsCooperativeRerun)
            throw new NotSupportedException("Server does not support hoeing.rerun.v1.");
        var response = request.Operation == RerunProtocol.Poll
            ? await _gateway.QueryAsync(RerunProtocol.State, request, null, ct)
            : await _gateway.InvokeCommandAsync(RerunProtocol.Update, request, null, ct);
        var snapshot = response.DeserializePayload<RerunSnapshot>();
        if (snapshot == null || string.IsNullOrEmpty(snapshot.SessionId))
            throw new InvalidOperationException("Missing cooperative rerun snapshot.");
        return snapshot;
    }
    public WorldStateMonitor? WorldStateMonitor
    {
        get => _worldStateMonitor;
        set => _worldStateMonitor = value;
    }

    public CoordinatorClient()
    {
        // 默认实现：把旧线形 (Hub 方法名, args) 翻译成 v3 信封，经网关联机发出。
        // 当前仅 NotifyKazuhaCollectStarted 一路使用本种子（见字段注释）。
        _invokeHubAsync = (method, args) =>
        {
            if (method == "NotifyKazuhaCollectStarted")
            {
                return _gateway!.InvokeCommandAsync(GatewayProtocol.Names.KazuhaNotifyCollectStarted, new
                {
                    syncKey = (string)args[0]!,
                    collectX = (double)args[1]!,
                    collectY = (double)args[2]!,
                });
            }
            throw new NotSupportedException($"_invokeHubAsync 不支持的方法: {method}");
        };
    }

    /// <summary>
    /// 测试种子：单测需要在没有真实连接的情况下驱动发送路径时，先取网关实例再注入
    /// BgiGatewayClient._testSendOverride/_testInvokeOverride（沿用既有测试种子模式）。
    /// </summary>
    internal BgiGatewayClient GetOrCreateGatewayForTest() => _gateway ??= new BgiGatewayClient();

    public async Task<bool> ConnectAsync(string serverUrl, CancellationToken ct)
    {
        BindTaskLifetime(ct);
        var maskedUrl = MaskServerUrl(serverUrl);
        try
        {
            _gateway = new BgiGatewayClient();
            _gateway.EnvelopeReceived += DispatchEvt;
            _gateway.Reconnected += OnReconnected;
            _gateway.Reconnecting += OnReconnecting;
            _gateway.Closed += OnConnectionClosed;

            // URL 归一化（旧配置带 /hub 剥掉并告警）与 session.hello 握手在 SDK 内完成
            var connected = await _gateway.ConnectAsync(serverUrl, ct);
            if (!connected)
            {
                return false;
            }
            _logger.LogInformation("[联机] BGI 已与协调服务器 {Url} 建立连接", maskedUrl);

            // 启动心跳定时器，每 5 秒发送一次
            _heartbeatTimer = new Timer(async _ =>
            {
                if (Interlocked.Exchange(ref _heartbeatRunning, 1) != 0) return;
                try { await SendHeartbeatAsync(); }
                catch { /* 心跳单次失败不启动第二套重连 */ }
                finally { Volatile.Write(ref _heartbeatRunning, 0); }
            }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));

            return true;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                _logger.LogInformation("[联机] 本机已取消连接协调服务器 {Url}", maskedUrl);
            else
                _logger.LogError(ex, "[联机] 连接协调服务器 {Url} 时出错，请检查服务器地址和网络连接（{ErrorType}）", maskedUrl, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// evt 信封分发（切片 8）：服务器广播的单一 evt 回调按 Name 路由到各事件处理器，
    /// 处理逻辑（含"过滤自己"守卫与日志文案）与迁移前的逐事件 On 订阅逐字等价。
    /// payload 键缺失/畸形时不应用（对齐旧 On&lt;T&gt; 反序列化失败不触发的语义）。
    /// 未知事件名忽略（前向兼容：服务器可能发来本客户端未订阅的锄地房间事件）。
    /// internal：供单测直驱分发逻辑（映射表机器化核对），生产路径仅由 BgiGatewayClient evt 回调调用。
    /// </summary>
    internal void DispatchEvt(GatewayEnvelope env) => DispatchRoomEvent(env, replaying: false);

    private void DispatchRoomEvent(GatewayEnvelope env, bool replaying)
    {
        try
        {
            if (!AcceptRoomEvent(env, replaying)) return;
            switch (env.Name)
            {
                case GatewayProtocol.Events.RoomPlayerListChanged:
                {
                    var list = env.Get<List<PlayerInfo>>("players");
                    if (list == null) break;
                    CurrentRoomPlayerCount = list.Count;
                    // 同步回填全局进度载体：桌宠"已联机"人数显示用（掉线/中途进出实时刷新）
                    AutoHoeingProgress.RoomPlayerCount = list.Count;
                    if (list.Count > 0)
                        HostPlayerUid = list[0].PlayerUid;
                    CurrentPlayerList = new List<PlayerInfo>(list);
                    UpdatePlayerNameCache(list);
                    PlayerListUpdated?.Invoke(list);
                    break;
                }

                case GatewayProtocol.Events.SyncAllArrived:
                    AllArrived?.Invoke(env.GetString("syncPointId"));
                    break;

                case GatewayProtocol.Events.SyncBarrierFailed:
                {
                    var syncPointId = env.GetString("syncPointId");
                    var reason = env.GetString("reason");
                    _logger.LogWarning("[联机] 收到同步门禁失败: {SyncId}, 原因={Reason}", syncPointId, reason);
                    SyncBarrierFailedReceived?.Invoke(syncPointId, reason);
                    break;
                }

                case GatewayProtocol.Events.FightAllDone:
                    AllFightDone?.Invoke(env.GetString("syncPointId"));
                    break;

                case GatewayProtocol.Events.RouteDiffReceived:
                {
                    var diff = env.Get<List<string>>("diffFiles");
                    if (diff == null) break;
                    RouteDiffReceived?.Invoke(diff);
                    break;
                }

                case GatewayProtocol.Events.RouteVerificationPassed:
                    RouteVerificationPassed?.Invoke();
                    break;

                // === 路线变体一致性校验（route-variant-sync-by-logical-id spec）===
                case GatewayProtocol.Events.RouteVariantConsistencyPassed:
                    RouteVariantConsistencyPassed?.Invoke();
                    break;

                case GatewayProtocol.Events.RouteVariantConsistencyFailed:
                {
                    var logicalId = env.GetString("logicalId");
                    var playerItems = env.Get<Dictionary<string, Models.RouteVariantSchemaItem>>("playerItems");
                    if (playerItems == null) break;
                    RouteVariantConsistencyFailed?.Invoke(logicalId, playerItems);
                    break;
                }

                case GatewayProtocol.Events.RoomClosed:
                    lock (_roomLock)
                    {
                        if (env.RoomCode != null && _roomSession != null && env.RoomCode != _roomSession.RoomCode) break;
                    }
                    if (!_selfClosingRoom) EndRoomSession(env.GetString("reason"));
                    RoomClosed?.Invoke(env.GetString("reason"));
                    break;

                // === 版本一致性校验：服务端硬阻断回传 Check_Result（version-compatibility-check 改动 12）===
                case GatewayProtocol.Events.RoomVersionCheckRejected:
                {
                    var result = env.DeserializePayload<Models.VersionCheckResult>();
                    if (result == null) break;
                    _logger.LogWarning("[联机][版本校验] 加入被阻断：member={Member} baseline={Baseline} hint={Hint}",
                        result.MemberVersion, result.BaselineVersion, result.Hint);
                    VersionCheckRejected?.Invoke(result);
                    break;
                }

                case GatewayProtocol.Events.RouteVerificationAllDone:
                    RouteVerificationAllDone?.Invoke();
                    break;

                // === 基于经验判断停止锄地：全员达上限广播（multiplayer-hoeing-exp-cap-stop）===
                case GatewayProtocol.Events.ExpAllCapReached:
                    AllReachedExpCap?.Invoke();
                    break;

                case GatewayProtocol.Events.KazuhaPlayerUpdated:
                    KazuhaPlayerUpdated?.Invoke(env.GetString("playerUid"));
                    break;

                // === 万叶聚物同步事件 ===
                case GatewayProtocol.Events.KazuhaCollectStarted:
                    KazuhaCollectStarted?.Invoke(
                        env.GetString("playerUid"),
                        env.GetString("syncKey"),
                        env.GetDouble("collectX"),
                        env.GetDouble("collectY"));
                    break;

                case GatewayProtocol.Events.WorldAllJoined:
                    AllWorldJoined?.Invoke();
                    break;

                case GatewayProtocol.Events.RoomHostReadyChanged:
                    HostReadyChanged?.Invoke(env.GetBool("ready"));
                    break;

                case GatewayProtocol.Events.RoomHostRouteListReady:
                {
                    var routeNames = env.Get<List<string>>("routeNames");
                    if (routeNames == null) break;
                    HostRouteListReady?.Invoke(routeNames);
                    break;
                }

                // === 新机制：异常通知 ===
                case GatewayProtocol.Events.AnomalyPlayerNotified:
                {
                    var playerUid = env.GetString("playerUid");
                    var routeIndex = env.GetInt("routeIndex");
                    var passedSyncPoint = env.GetBool("passedSyncPoint");
                    if (playerUid == _playerUid) break; // 过滤自己
                    _logger.LogInformation("[联机] 收到异常通知: 玩家={PlayerUid}, 路线={RouteIndex}, 已过同步点={Passed}",
                        playerUid, routeIndex, passedSyncPoint);
                    PlayerAnomalyNotifyReceived?.Invoke(playerUid, routeIndex, passedSyncPoint);
                    break;
                }

                // === 新机制：带战斗点异常通知（hoeing-route-retry-round-end-refactor v3）===
                case GatewayProtocol.Events.AnomalyFightPointNotified:
                {
                    var playerUid = env.GetString("playerUid");
                    var routeIndex = env.GetInt("routeIndex");
                    var fightPointId = env.GetInt("fightPointId");
                    if (playerUid == _playerUid) break; // 过滤自己
                    _logger.LogInformation("[联机] 收到异常通知(带战斗点): 玩家={PlayerUid}, 路线={RouteIndex}, 战斗点={FightPointId}",
                        playerUid, routeIndex, fightPointId);
                    PlayerAnomalyNotifyFightPointReceived?.Invoke(playerUid, routeIndex, fightPointId);
                    break;
                }

                // === 新机制：异常恢复通知 ===
                // （服务器两旧事件名 PlayerAnomalyRecovered/AbnormalPlayerRecovered 映射到同一 evt 名，天然兼容）
                case GatewayProtocol.Events.AnomalyPlayerRecovered:
                {
                    var playerUid = env.GetString("playerUid");
                    if (playerUid == _playerUid) break;
                    _logger.LogInformation("[联机] 收到恢复通知: 玩家={PlayerUid}", playerUid);
                    PlayerAnomalyRecoveredReceived?.Invoke(playerUid);
                    break;
                }

                // === 成员状态广播接收（guard-multiplayer-peerdrop-visual-blind 方案A）===
                case GatewayProtocol.Events.RoomMemberStatusChanged:
                {
                    var playerUid = env.GetString("playerUid");
                    var status = env.GetString("status");
                    var targetProgress = env.GetLong("targetProgress");
                    if (playerUid == _playerUid) break; // 过滤自己上报的回环
                    _logger.LogInformation("[联机] 服务器更新了队员 {PlayerUid} 的状态：{Status}", playerUid, DescribeMemberStatus(status));
                    MemberStatusChangedReceived?.Invoke(playerUid, status, targetProgress);
                    break;
                }

                // === 新机制：开始路线指令 ===
                case GatewayProtocol.Events.RoomStartRoute:
                {
                    var targetRouteIndex = env.GetInt("routeIndex");
                    _logger.LogInformation("[联机] 收到开始路线指令: 目标路线={TargetRoute}", targetRouteIndex);
                    StartRouteReceived?.Invoke(targetRouteIndex);
                    break;
                }

                // === 集体卡死跳段事件（multiplayer-mutual-wait-collective-skip §8.5）===
                case GatewayProtocol.Events.SyncRequestSkipToProgress:
                {
                    // 换世界后旧房间的迟到广播不能打断新房间的战斗。
                    long? fightRoomEpoch = null;
                    if (!string.IsNullOrEmpty(env.RoomCode))
                    {
                        lock (_roomLock)
                        {
                            if (_roomSession is not { Ended: false } room || env.RoomCode != room.RoomCode) break;
                            fightRoomEpoch = room.Epoch;
                        }
                    }
                    var target = env.GetLong("targetProgress", -1);
                    // collective-skip-applied-ack：新服务端带 skipId；旧服务端缺省空串（退化为旧行为）
                    var skipId = env.GetString("skipId");
                    _logger.LogInformation("[联机] 服务器请求全队跳到进度 {Target}，指令 {SkipId}", target, skipId);
                    // 旧事件先发（订阅方行为逐字不变），再发带 skipId 的新事件
                    RequestSkipToProgressReceived?.Invoke(target);
                    CollectiveSkipRequested?.Invoke(new Models.CollectiveSkipRequest
                    {
                        FightRoomEpoch = fightRoomEpoch,
                        SkipId = skipId,
                        TargetProgress = target,
                    });
                    break;
                }

                case GatewayProtocol.Events.SyncCollectiveSkipAppliedAll:
                {                    var skipId = env.GetString("skipId");
                    var target = env.GetLong("targetProgress", -1);
                    _logger.LogInformation("[联机] 服务器已收到所需队员对跳段指令 {SkipId} 的执行回报，目标进度 {Target}", skipId, target);
                    CollectiveSkipAppliedAllReceived?.Invoke(new Models.CollectiveSkipRequest
                    {
                        SkipId = skipId,
                        TargetProgress = target,
                    });
                    break;
                }

                case GatewayProtocol.Events.SyncCollectiveSkipDegraded:
                {
                    var reason = env.GetString("reason");
                    _logger.LogError("[联机] 服务器报告全队跳段无法继续。原因：{Reason}", reason);
                    CollectiveSkipDegradedReceived?.Invoke(reason);
                    break;
                }

                // === 协同中止广播（hoeing-multiplayer-coordinated-abort-restart）===
                case GatewayProtocol.Events.SyncCoordinatedAborted:
                {
                    var reason = env.GetString("reason");
                    var reporterUid = env.GetString("reporterUid");
                    _logger.LogWarning("[联机] 收到全队中止通知。原因：{Reason}，上报成员 {ReporterUid}", reason, reporterUid);
                    CoordinatedAbortReceived?.Invoke(reason, reporterUid);
                    break;
                }

                // === 路线边界锚点事件（route-anchor）===
                // 事件只触发"尽快查询权威快照"，本地不据此直接放行（避免单帧依赖）。
                case GatewayProtocol.Events.SyncRouteAnchorReleased:
                {
                    var snapshot = BuildRouteAnchorSnapshotFromEvent(env);
                    _logger.LogInformation("[联机][锚点] 收到路线边界放行通知 {AnchorId}，路线索引 {Boundary} → {Next}",
                        snapshot.AnchorId, snapshot.CompletedRouteIndex, snapshot.NextRouteIndex);
                    RouteAnchorReleasedReceived?.Invoke(snapshot);
                    break;
                }

                case GatewayProtocol.Events.SyncRouteAnchorStopped:
                {
                    var snapshot = BuildRouteAnchorSnapshotFromEvent(env);
                    _logger.LogError("[联机][锚点] 收到路线边界停止通知 {AnchorId}", snapshot.AnchorId);
                    RouteAnchorStoppedReceived?.Invoke(snapshot);
                    break;
                }

                case GatewayProtocol.Events.SyncRouteAnchorPull:
                {
                    var pull = new Models.RouteAnchorPullCommand
                    {
                        AnchorId = env.GetString("anchorId"),
                        SessionId = env.GetString("sessionId"),
                        WorldEpoch = env.GetInt("worldEpoch"),
                        PlanId = env.GetString("planId"),
                        CommandId = env.GetString("commandId"),
                        TargetRouteIndex = env.GetInt("targetRouteIndex", -1),
                        Attempt = env.GetInt("attempt"),
                    };
                    _logger.LogWarning("[联机][锚点] 收到追赶指令 {CommandId}，目标路线索引 {Target}，第 {Attempt} 次",
                        pull.CommandId, pull.TargetRouteIndex, pull.Attempt);
                    RouteAnchorPullReceived?.Invoke(pull);
                    break;
                }

                case GatewayProtocol.Events.SyncRouteAnchorChanged:
                {
                    _logger.LogDebug("[联机] 收到 RouteAnchorChanged（提示查询权威快照）: anchorId={AnchorId}", env.GetString("anchorId"));
                    RouteAnchorChangedReceived?.Invoke();
                    break;
                }

                default:
                    _logger.LogDebug("[联机] 收到未知 evt 事件（忽略）: {Name}", env.Name);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 处理服务器通知 {Name} 时出错，本机将继续接收后续通知。原因：{Reason}", env.Name, ex.Message);
        }
    }

    /// <summary>
    /// 由锚点事件载荷构造部分快照（仅身份与边界字段）。
    /// 完整状态一律以 <see cref="QueryRouteAnchorStateAsync"/> 的权威快照为准。
    /// </summary>
    private static Models.RouteAnchorSnapshotDto BuildRouteAnchorSnapshotFromEvent(GatewayEnvelope env)
        => new()
        {
            HasAnchor = true,
            AnchorId = env.GetString("anchorId"),
            SessionId = env.GetString("sessionId"),
            WorldEpoch = env.GetInt("worldEpoch"),
            PlanId = env.GetString("planId"),
            CompletedRouteIndex = env.GetInt("completedRouteIndex"),
            NextRouteIndex = env.GetInt("nextRouteIndex"),
            Phase = env.Name == GatewayProtocol.Events.SyncRouteAnchorReleased ? "Released" : "Stopped",
            Released = env.Name == GatewayProtocol.Events.SyncRouteAnchorReleased,
            Stopped = env.Name == GatewayProtocol.Events.SyncRouteAnchorStopped,
        };

    /// <summary>恢复只能使用掉线时冻结的房间上下文，不能借用后继任务的 AsyncLocal 身份。</summary>
    private bool IsTransportFailure(Exception ex) =>
        ex is WebSocketException or IOException or HttpRequestException or OperationCanceledException
        || ex.GetType() == typeof(InvalidOperationException) && !IsConnected;

    private async Task RestoreRoomAsync(RoomSession session, CancellationToken ct, long? expectedTransportGeneration = null,
        bool confirmGameWorld = false)
    {
        long generation;
        lock (_roomLock) generation = expectedTransportGeneration ?? session.TransportGeneration;
        var helloConfirmed = false;
        var waitingForOldConnection = false;
        var transportFailureLogged = false;
        var waitingForGameWorld = false;
        while (IsCurrentTransport(session, generation))
        {
            ct.ThrowIfCancellationRequested();
            GatewayEnvelope response;
            try
            {
                if (!helloConfirmed)
                {
                    using var hello = CreateRpcBudget(ct);
                    await _gateway!.HelloAsync(hello.Token);
                    hello.Token.ThrowIfCancellationRequested();
                    if (!IsCurrentTransport(session, generation)) return;
                    helloConfirmed = true;
                }
                // 保留服务端断线占位，直到游戏画面也确认恢复了联机队伍。
                if (confirmGameWorld && _worldStateMonitor is { } monitor && !monitor.CanRestoreRegularWorld(session.IsRoomOwner))
                {
                    if (!waitingForGameWorld)
                    {
                        waitingForGameWorld = true;
                        _logger.LogInformation("[联机] 已重新连接服务器，正在等待游戏画面确认联机队伍，再加入原房间 {Room}", session.RoomCode);
                    }
                    await Task.Delay(_testWaitRetryIntervalMs ?? 1000, ct);
                    continue;
                }
                if (!IsCurrentTransport(session, generation)) return;
                // 单次 RPC 有独立上限，占位重试始终消耗调用方的同一份恢复总预算。
                using var join = CreateRpcBudget(ct);
                response = await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.RoomJoin, new
                {
                    roomCode = session.RoomCode, playerName = session.Name, playerUid = session.Uid ?? "",
                    hoeingBatchId = session.BatchId, standbySessionId = session.StandbySessionId,
                    acceptsStandby = session.StandbySessionId != null, standbyOnly = session.StandbyOnly,
                    reportedVersion = BetterGenshinImpact.Core.Config.Global.Version ?? "",
                }, session.RoomCode, join.Token);
                join.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && (IsTransportFailure(ex) || ex is GatewayErrorException { Code: "handshake_required" }))
            {
                // SignalR 会先终止在途 RPC，稍后才投递 Reconnecting；传输失败不能抢先结束原房间。
                helloConfirmed = false;
                if (!transportFailureLogged)
                {
                    transportFailureLogged = true;
                    _logger.LogInformation(ex, "[联机] 恢复房间 {Room} 时通信再次中断，将在原等待时限内重试", session.RoomCode);
                }
                await Task.Delay(_testWaitRetryIntervalMs ?? 500, ct);
                continue;
            }
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentTransport(session, generation)) return;
            if (response.GetBool("success"))
            {
                if (ReadHostWorldBinding(response) != session.StandbySessionId)
                    throw new MultiplayerSessionFailedException("原联机房间恢复回执与借世界绑定不一致");
                MarkRoomReady(session, generation);
                return;
            }

            // room.join 的业务拒绝是字符串 error，并非网关的 error:{code,message}。
            var error = response.GetString("error");
            if (error is not ("world_plan_duplicate_participant" or "hoeing_start_duplicate_participant" or "host_world_reconnect_pending"))
            {
                _logger.LogWarning("[联机] 原房间 {Room} 未接受本机的重新加入请求。原因：{Reason}", session.RoomCode, DescribeRoomJoinFailure(error));
                throw new MultiplayerSessionFailedException($"原联机房间拒绝恢复加入: {error}");
            }
            if (!waitingForOldConnection)
            {
                waitingForOldConnection = true;
                _logger.LogInformation("[联机] 原房间 {Room} 仍保留本机之前的连接，将在恢复时限内自动重试（{Error}）", session.RoomCode, error);
            }
            await Task.Delay(_testWaitRetryIntervalMs ?? 500, ct);
        }
    }

    internal async Task OnReconnected(string? newConnectionId)
    {
        // SignalR 事件异步投递：迟到的旧连接回调不能接管当前传输。
        if (CurrentTransportId is { } currentId && currentId != newConnectionId
            || _testIsConnectedOverride == null && !IsConnected) return;
        if (IsWorldPlanTransferring)
        {
            await RecoverWorldPlanTransportAsync(false);
            return;
        }
        RoomSession? session;
        long generation;
        lock (_roomLock)
        {
            session = _roomSession;
            if (session != null && IsCurrent(session) && session.TransportId != CurrentTransportId)
            {
                session.TransportGeneration++;
                session.TransportId = CurrentTransportId;
                if (!_isReconnecting)
                {
                    session.RecoveryStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    session.Ready = NewReady();
                }
                _isReconnecting = true;
                _isInRoom = false;
            }
            generation = session?.TransportGeneration ?? 0;
        }
        if (session == null || !IsCurrentTransport(session, generation)) return;
        try
        {
            using var budget = CreateRpcBudget(session.End.Token, RecoveryRemaining(session));
            await _recoveryGate.WaitAsync(budget.Token);
            try
            {
                // 再次断线会取代旧传输回调；它既不能放行新连接，也不能结束仍可恢复的房间。
                lock (_roomLock)
                    if (!IsCurrentTransport(session, generation) || IsConnected && _isInRoom && !_isReconnecting) return;
                await RestoreRoomAsync(session, budget.Token, generation, confirmGameWorld: true);
            }
            finally { _recoveryGate.Release(); }
        }
        catch (Exception ex)
        {
            EndRoomSession($"联机恢复失败: {ex.Message}", true, session.Epoch, generation);
        }
    }

    internal Task OnReconnecting(Exception? error)
    {
        lock (_roomLock)
        {
            if (_roomSession is { Ended: false } session)
            {
                if (IsConnected && CurrentTransportId is { } connectedId && session.TransportId == connectedId)
                    return Task.CompletedTask; // 当前连接已被成功/在途恢复采用，忽略晚到的断线事件。
                session.TransportGeneration++;
                session.TransportId = CurrentTransportId;
                if (!_isReconnecting)
                {
                    session.RecoveryStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    session.Ready = NewReady();
                }
                _isReconnecting = true;
                _isInRoom = false;
            }
        }
        _logger.LogWarning(error, "[联机] BGI 与协调服务器的连接已断开，新路点和动作暂停，等待恢复原房间");
        _worldStateMonitor?.NotifyHeartbeatSuccess();
        return Task.CompletedTask;
    }

    private async Task OnConnectionClosed(Exception? ex)
    {
        if (IsConnected) return; // Closed 回调可能晚于后继连接恢复。
        await OnReconnecting(ex);
        if (IsWorldPlanTransferring)
        {
            await RecoverWorldPlanTransportAsync(true);
            return;
        }
        RoomSession? session;
        long generation;
        lock (_roomLock)
        {
            session = _roomSession;
            generation = session?.TransportGeneration ?? 0;
        }
        if (session == null || !IsCurrentTransport(session, generation)) return;
        try
        {
            using var budget = CreateRpcBudget(session.End.Token, RecoveryRemaining(session));
            await _recoveryGate.WaitAsync(budget.Token);
            try
            {
                var delays = new[] { 0, 2000, 5000, 10000, 30000, 0, 2000, 5000, 10000 };
                foreach (var delay in delays)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (!IsCurrentTransport(session, generation)) return;
                    if (delay > 0) await Task.Delay(delay, budget.Token);
                    if (!IsCurrentTransport(session, generation)) return;
                    try
                    {
                        using var start = CreateRpcBudget(budget.Token);
                        await _gateway!.ReconnectStartAsync(start.Token);
                        lock (_roomLock)
                        {
                            if (!IsCurrent(session) || session.TransportGeneration != generation) return;
                            // 主动 Start 不投递 Reconnected；由这个入口采用新连接身份后继续 Hello/Join。
                            session.TransportId = CurrentTransportId;
                        }
                        await RestoreRoomAsync(session, budget.Token, generation, confirmGameWorld: true);
                        return;
                    }
                    catch (MultiplayerSessionFailedException) { throw; }
                    catch (Exception retryEx) when (!budget.IsCancellationRequested)
                    { _logger.LogWarning(retryEx, "[联机] 本次未能恢复原房间 {Room}。原因：{Reason}", session.RoomCode, retryEx.Message); }
                }
                throw new MultiplayerSessionFailedException("原房间重连次数已耗尽");
            }
            finally { _recoveryGate.Release(); }
        }
        catch (Exception failure)
        {
            EndRoomSession($"联机恢复失败: {failure.Message}", true, session.Epoch, generation);
        }
    }

    private string MaskServerUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        try
        {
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
    /// 更新玩家名称缓存
    /// </summary>
    private void UpdatePlayerNameCache(List<PlayerInfo> players)
    {
        foreach (var player in players)
        {
            if (!string.IsNullOrEmpty(player.PlayerUid) && !string.IsNullOrEmpty(player.PlayerName))
                _playerNameCache[player.PlayerUid] = player.PlayerName;
        }
    }

    /// <summary>
    /// 获取玩家显示名称
    /// </summary>
    public string GetPlayerDisplayName(string playerUid)
    {
        if (string.IsNullOrEmpty(playerUid)) return "未知玩家";

        if (_playerNameCache.TryGetValue(playerUid, out var name) && !string.IsNullOrEmpty(name))
            return name;

        var player = CurrentPlayerList.FirstOrDefault(p => p.PlayerUid == playerUid);
        if (player != null && !string.IsNullOrEmpty(player.PlayerName))
        {
            _playerNameCache[playerUid] = player.PlayerName;
            return player.PlayerName;
        }

        if (playerUid.Length > 6)
            return $"{playerUid[..3]}***{playerUid[^3..]}";
        return playerUid;
    }

    public async Task<List<RoomSummary>> GetOnlineRoomsAsync()
    {
        if (_gateway == null) return new List<RoomSummary>();
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomListOnline, null);
            return resp.Get<List<RoomSummary>>("rooms") ?? new List<RoomSummary>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[联机] 本次查询可加入的房间列表失败，当前房间数未知。原因：{Reason}", ex.Message);
            return new List<RoomSummary>();
        }
    }

    private static string DescribeMemberStatus(string status) => status switch
    {
        nameof(MemberStatus.Normal) => "正常",
        nameof(MemberStatus.Fighting) => "战斗中",
        nameof(MemberStatus.Rejoining) => "重新加入中",
        nameof(MemberStatus.Reviving) => "复苏中",
        nameof(MemberStatus.Offline) => "离线",
        "" => "未提供状态",
        _ => status
    };

    private static string DescribeRoomJoinFailure(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "未取得有效的入房确认";
        var explanation = reason switch
        {
            "version_incompatible" => "本机 BGI 版本与房间不一致，请让全队使用相同版本",
            "room_protocol_mismatch" => "本机与房间使用的联机协议不同，请核对全队 BGI 版本",
            "hoeing_required_version_mismatch" => "服务器未确认本机使用了指定的 BGI 版本",
            "hoeing_required_version_unconfigured" => "服务器指定的锄地客户端版本配置无效",
            "hoeing_route_package_uninitialized" => "服务器还没有可用于当前版本的线路包",
            "hoeing_route_package_unavailable" => "房间指定的线路包不可用",
            "hoeing_start_identity_mismatch" => "本机的锄地批次与房间不一致",
            "hoeing_start_capability_required" => "本机 BGI 未声明支持本房间的固定成员组队方式",
            "world_plan_not_participant" or "hoeing_start_not_participant" => "本机 UID 不在本场开队名单内",
            "world_plan_duplicate_participant" or "hoeing_start_duplicate_participant" or "host_world_reconnect_pending"
                => "服务器仍保留同一 UID 的连接",
            "player_standby_room_unsupported" or "host_world_capability_required" => "本机与房间未能协商“仅组队，不跟跑”模式",
            "player_standby_peer_unsupported" => "队内有成员未启用或不支持待机协作",
            "player_standby_identity_mismatch" => "本机的身份或待机选择与房间原记录不一致",
            "host_world_session_mismatch" => "原借世界房间已更换或有效期已结束",
            "host_world_other_room" => "本机仍属于另一间借世界房间",
            "host_world_uid_required" or "host_world_uid_mismatch" => "本机 UID 无效或与原房间的成员记录不符",
            _ => null
        };
        return explanation == null ? reason : $"{explanation}（{reason}）";
    }

    public async Task<bool> JoinRoomAsync(string roomCode, string playerName, string? playerUid = null,
        CancellationToken ct = default, bool acceptsStandby = false, bool standbyOnly = false)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null) return false;
        var batchId = BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.Current?.BatchId;
        acceptsStandby &= batchId == null || SupportsCoordinatedStandby;
        if (standbyOnly && (!acceptsStandby || !_gateway.SupportsCapability(GatewayProtocol.HostProvidesWorldCapability)))
            throw new HoeingStartupException("仅组队，不跟跑", "本机任务或协调服务器不支持独立待机");
        // 旧恢复先收到撤销，再等待同一窄门；后台回调不得阻塞正常轮换的取消。
        DetachRoomForExplicitChange();
        using var budget = CreateRpcBudget(ct, includeRoom: false);
        await _recoveryGate.WaitAsync(budget.Token);
        try
        {
            lock (_roomLock)
                if (_taskStopped) throw new MultiplayerSessionFailedException("本次联机房间准入已撤销");
            DetachRoomForExplicitChange();
            BeginExplicitRoomEvents(roomCode);
            var resp = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomJoin, new
            {
                roomCode, playerName, playerUid = playerUid ?? "", hoeingBatchId = batchId,
                acceptsStandby, standbyOnly, reportedVersion = BetterGenshinImpact.Core.Config.Global.Version ?? "",
            }, roomCode, budget.Token);
            ct.ThrowIfCancellationRequested();
            budget.Token.ThrowIfCancellationRequested();
            var result = resp.GetBool("success");
            if (result)
            {
                var standbySessionId = ReadHostWorldBinding(resp);
                if (standbyOnly && standbySessionId == null)
                    throw new HoeingStartupException("仅组队，不跟跑", "未收到独立待机房间回执，不会按跟跑身份入世界");
                var session = BeginRoomSession(roomCode, playerName, playerUid, batchId, standbySessionId, standbyOnly: standbyOnly);
                ct.ThrowIfCancellationRequested();
                MarkRoomReady(session);
                CompleteExplicitRoomEvents();
                result = IsCurrent(session);
            }
            if (result)
                _logger.LogInformation("[联机] 服务器房间 {RoomCode} 已确认玩家 {PlayerName} 加入", roomCode, playerName);
            else
                _logger.LogWarning("[联机] 玩家 {PlayerName} 未能加入服务器房间 {RoomCode}。原因：{Reason}",
                    playerName, roomCode, DescribeRoomJoinFailure(resp.GetString("error")));
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[联机] 玩家 {PlayerName} 申请加入服务器房间 {RoomCode} 时出错。原因：{Reason}", playerName, roomCode, ex.Message);
            return false;
        }
        finally { ClearExplicitRoomEvents(); _recoveryGate.Release(); }
    }

    public async Task LeaveRoomAsync()
    {
        if (_gateway == null) return;
        var epoch = CurrentRoomEpoch;
        EndRoomSession("LeaveRoomAsync", expectedEpoch: epoch);
        using var budget = CreateRpcBudget(CancellationToken.None, includeRoom: false);
        await _recoveryGate.WaitAsync(budget.Token);
        try
        {
            RoomSession? leaving;
            lock (_roomLock)
            {
                leaving = _roomSession;
                if (leaving?.Epoch != epoch) return;
            }
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomLeave, null, leaving?.RoomCode, budget.Token);
            _logger.LogInformation("[联机] 服务器已应答本机离房请求，房间 {Room}", leaving?.RoomCode);
        }
        catch (Exception ex) { _logger.LogError(ex, "[联机] 本机退出服务器房间的请求未获确认。原因：{Reason}", ex.Message); }
        finally { _recoveryGate.Release(); }
    }

    public async Task CloseRoomAsync(long? expectedEpoch = null)
    {
        if (_gateway == null) return;
        var epoch = expectedEpoch ?? CurrentRoomEpoch;
        EndRoomSession("CloseRoomAsync", expectedEpoch: epoch);
        using var budget = CreateRpcBudget(CancellationToken.None, includeRoom: false);
        await _recoveryGate.WaitAsync(budget.Token);
        try
        {
            RoomSession? closing;
            lock (_roomLock)
            {
                closing = _roomSession;
                if (closing?.Epoch != epoch) return;
                _selfClosingRoom = true;
            }
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomClose, null, closing?.RoomCode, budget.Token);
            // 新房间只能在释放同一门后显式建立；旧 Close 不会作用于后继房间。
        }
        catch (Exception ex) { _logger.LogError(ex, "[联机] 关闭服务器房间的请求未获确认。原因：{Reason}", ex.Message); }
        finally { _recoveryGate.Release(); }
    }

    /// <summary>本地是否正在主动关闭房间（CloseRoomAsync 已发起，等待广播回环）</summary>
    private volatile bool _selfClosingRoom;

    /// <summary>
    /// 上报协同中止（hoeing-multiplayer-coordinated-abort-restart）：任一端真异常中止时通知服务器广播全房间。
    /// 旧服务器无此命令会返回 error，catch 降级仅记日志，不影响本地停止。
    /// </summary>
    public async Task ReportCoordinatedAbortAsync(string? reason, long? expectedEpoch = null)
    {
        if (_gateway == null) return;
        var epoch = expectedEpoch ?? CurrentRoomEpoch;
        using var budget = CreateRpcBudget(CancellationToken.None, includeRoom: false);
        await _recoveryGate.WaitAsync(budget.Token);
        try
        {
            RoomSession? reporting;
            lock (_roomLock)
            {
                reporting = _roomSession;
                if (reporting?.Epoch != epoch) return;
            }
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.SyncReportCoordinatedAbort,
                new { reason, reporterUid = reporting?.Uid ?? _playerUid }, reporting?.RoomCode, budget.Token);
        }
        catch (Exception ex)
        { _logger.LogWarning(ex, "[联机] 全队中止通知未获服务器确认。中止原因：{Reason}。通信错误：{Error}", reason, ex.Message); }
        finally { _recoveryGate.Release(); }
    }

    /// <summary>
    /// 检查并消费"自触发关闭"标志位。供 RoomClosed 订阅方使用：
    /// 若本次 RoomClosed 是本地主动关房导致的回环广播，应跳过取消逻辑。
    /// </summary>
    public bool ConsumeSelfClosingRoomFlag()
    {
        if (!_selfClosingRoom) return false;
        _selfClosingRoom = false;
        return true;
    }

    public async Task ResetWorldJoinedAsync()
    {
        if (_gateway == null) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.WorldResetJoined, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[多世界] 本轮入队记录的重置请求失败，全员就绪状态尚未确认。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 多轮世界重置：新轮次开始时调用
    /// </summary>
    public async Task ResetForNewWorldRoundAsync(int newRound)
    {
        if (_gateway == null) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.WorldResetForNewRound, new { newRound });
            _logger.LogInformation("[多世界] 服务器已应答第 {Round} 轮等待点重置请求", newRound);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[多世界] 第 {Round} 轮的等待点重置请求失败。原因：{Reason}", newRound, ex.Message);
        }
    }

    // 延迟执行的心跳退出也必须归属同一有效房间；确认后封住新房间准入，避免检查与取消之间换房。
    internal bool TryConfirmHeartbeatExit(long expectedEpoch)
    {
        lock (_roomLock)
        {
            if (_roomSession is not { } session || session.Epoch != expectedEpoch || !IsCurrent(session))
                return false;
            _taskStopped = true;
            return true;
        }
    }

    public async Task SendHeartbeatAsync()
    {
        RoomSession session;
        BgiGatewayClient gateway;
        lock (_roomLock)
        {
            if (_gateway == null || _roomSession == null || !IsCurrent(_roomSession)
                || !IsConnected || !_isInRoom || _isReconnecting) return;
            session = _roomSession;
            gateway = _gateway;
        }
        try
        {
            // 绑定发送时的房间，不能在换房后重新读取新房间令牌。
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, session.End.Token);
            budget.CancelAfter(_testAuxiliaryBudget ?? TimeSpan.FromSeconds(10));
            if (_currentRouteIndex >= 0)
            {
                await gateway.InvokeCommandAsync(GatewayProtocol.Names.SessionHeartbeat, new
                {
                    routeIndex = _currentRouteIndex,
                    routeStartTime = _routeStartTime,
                    routeEstimatedSeconds = _routeEstimatedSeconds,
                }, session.RoomCode, budget.Token);
            }
            else
            {
                await gateway.InvokeCommandAsync(GatewayProtocol.Names.SessionHeartbeat, null, session.RoomCode, budget.Token);
            }
            lock (_roomLock)
            {
                if (IsCurrent(session)) _worldStateMonitor?.NotifyHeartbeatSuccess();
            }
        }
        catch (Exception ex)
        {
            lock (_roomLock)
            {
                // 主动关房/换房/停止及旧请求迟到是生命周期结束，不是网络故障。
                // 有效房间的 RPC 超时（同样可能抛取消异常）仍按真实失败累计。
                if (!IsCurrent(session)) return;
                _logger.LogWarning(ex, "[联机] 房间 {Room} 本次心跳未获确认。原因：{Reason}", session.RoomCode, ex.Message);
                _worldStateMonitor?.NotifyHeartbeatFailure(session.Epoch);
            }
        }
    }

    /// <summary>
    /// 查询指定成员的路线进度（BUG 1：保留用于线路协调检查）
    /// </summary>
    public async Task<MemberProgress?> GetMemberProgressAsync(string playerUid)
    {
        if (_gateway == null || !IsConnected) return null;
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetState,
                new { section = GatewayProtocol.StateSections.MemberProgress, playerUid });
            return resp.Get<MemberProgress>("value");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 查询队员 {Uid} 的路线进度失败。原因：{Reason}", playerUid, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 更新当前路线进度（供 TeamManager 调用）
    /// </summary>
    public void UpdateRouteProgress(int routeIndex, DateTime startTime, double estimatedSeconds)
    {
        _currentRouteIndex = routeIndex;
        _routeStartTime = startTime;
        _routeEstimatedSeconds = estimatedSeconds;
    }

    /// <summary>
    /// 查询所有成员的路线进度（用于线路同步检查）
    /// </summary>
    public async Task<Dictionary<string, int>?> QueryRouteProgressAsync(CancellationToken ct)
    {
        if (_gateway == null || !IsConnected) return null;
        try
        {
            // 服务器只有按成员查询（room.getState section=memberProgress），需要遍历所有玩家查询
            var result = new Dictionary<string, int>();
            foreach (var player in CurrentPlayerList)
            {
                try
                {
                    var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetState,
                        new { section = GatewayProtocol.StateSections.MemberProgress, playerUid = player.PlayerUid }, null, ct);
                    var progress = resp.Get<MemberProgress>("value");
                    if (progress != null)
                    {
                        result[player.PlayerUid] = progress.RouteIndex;
                    }
                }
                catch
                {
                    // 忽略单个玩家的查询失败
                }
            }
            return result.Count > 0 ? result : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 查询队伍路线进度失败。原因：{Reason}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 上报路线完成进度
    /// 注意：服务端目前未实现 ReportRouteProgress Hub 方法，此调用会失败。
    /// 当前的"进度值同步"机制（WaitForAllPlayers + MemberStatusChanged 重评估）
    /// 已完整覆盖路线同步功能，故此处改为 no-op，避免日志噪声。
    /// </summary>
    public Task ReportRouteProgressAsync(int completedRouteIndex)
    {
        // No-op: 旧机制已被进度值同步替代，保留方法签名兼容现有调用方。
        _logger.LogDebug("[联机] ReportRouteProgressAsync 调用（已 no-op）: completedRouteIndex={Index}", completedRouteIndex);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 创建房间
    /// </summary>
    public async Task<string?> CreateRoomAsync(string playerName, List<string>? whitelist, string playerUid, int expectedPlayerCount,
        CancellationToken ct = default, IReadOnlyList<string>? worldPlanParticipantUids = null,
        bool negotiateStandby = false, bool standbyOnly = false)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null) return null;
        var scope = BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.Current;
        var batchId = scope?.BatchId;
        negotiateStandby &= _gateway.SupportsCapability(GatewayProtocol.HostProvidesWorldCapability)
            && (batchId == null || SupportsCoordinatedStandby);
        if (standbyOnly && !negotiateStandby)
            throw new HoeingStartupException("仅组队，不跟跑", "当前协调服务器不支持独立待机；不会用普通房间代替");
        var participants = scope?.ExpectedParticipantUids;
        DetachRoomForExplicitChange();
        using var budget = CreateRpcBudget(ct, includeRoom: false);
        await _recoveryGate.WaitAsync(budget.Token);
        try
        {
            lock (_roomLock)
                if (_taskStopped) throw new MultiplayerSessionFailedException("本次联机房间准入已撤销");
            DetachRoomForExplicitChange();
            BeginExplicitRoomEvents(null);
            var resp = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomCreate, new
            {
                playerName, whitelist = whitelist ?? new List<string>(), playerUid, expectedPlayerCount,
                hoeingBatchId = batchId, expectedParticipantUids = participants, worldPlanParticipantUids, negotiateStandby, standbyOnly,
                reportedVersion = BetterGenshinImpact.Core.Config.Global.Version ?? "",
            }, null, budget.Token);
            ct.ThrowIfCancellationRequested();
            budget.Token.ThrowIfCancellationRequested();
            var result = resp.GetString("roomCode");
            if (string.IsNullOrEmpty(result)) return null;
            var standbySessionId = ReadHostWorldBinding(resp);
            if (negotiateStandby != (standbySessionId != null))
                throw new MultiplayerSessionFailedException("创建房间回执未确认独立待机协商");
            var session = BeginRoomSession(result, playerName, playerUid, batchId, standbySessionId, isRoomOwner: true, standbyOnly: standbyOnly);
            ct.ThrowIfCancellationRequested();
            MarkRoomReady(session);
            CompleteExplicitRoomEvents();
            return IsCurrent(session) ? result : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        { _logger.LogError(ex, "[联机] 房主创建 {Expected} 人房间时出错，未取得有效房间码。原因：{Reason}", expectedPlayerCount, ex.Message); return null; }
        finally { ClearExplicitRoomEvents(); _recoveryGate.Release(); }
    }

    /// <summary>
    /// 客户端识别到本地联机队伍含万叶后，向服务端声明候选身份（kazuha-player-auto-detection）。
    /// 服务端按 SignalR 调用到达顺序追加到 KazuhaCandidates；第一个声明者会被立即选为当前 Kazuha
    /// 并触发 KazuhaPlayerUpdated(playerUid) 广播。
    /// 失败静默忽略（捕获 + LogWarning），不阻塞主任务。
    /// </summary>
    public async Task DeclareKazuhaCapabilityAsync()
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.KazuhaDeclareCapability, null);
            _logger.LogInformation("[联机][聚物] 已声明万叶候选身份");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机][聚物] 本机的万叶候选身份未获确认。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 上报战斗参与者（按 syncKey 分组）。multiplayer-shared-fight-end-quorum-sync spec。
    /// 失败静默忽略，不阻塞战斗。旧服务端无此 Hub 方法 → HubException 被吞，行为退化。
    /// </summary>
    public async Task NotifyFightParticipantAsync(string syncKey, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.FightReportParticipant, new { syncKey }, null, ct);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][结束配额] 战斗点 {Key} 的参战登记未获确认。原因：{Reason}", syncKey, ex.Message);
        }
    }

    /// <summary>
    /// 上报本地战斗完成投票（复用现有 Hub 方法 ReportFightDone(syncKey)）。
    /// multiplayer-shared-fight-end-quorum-sync spec。失败静默忽略。
    /// </summary>
    public async Task<bool> NotifyFightDoneAsync(string syncKey, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return false;
        try
        {
            // 注意 payload 键名是 syncPointId（与服务器网关路由对齐），值为本局 syncKey
            var response = await _gateway.InvokeCommandAsync(
                GatewayProtocol.Names.FightReportDone, new { syncPointId = syncKey }, null, ct);
            return response.GetBool("terminal");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][结束配额] 战斗点 {Key} 的战斗结束投票未获确认。原因：{Reason}", syncKey, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 查询服务端权威战斗终态。用于补偿一次性 AllFightDone 广播丢失，查询可安全重复。
    /// </summary>
    public async Task<bool> QueryFightDoneStatusAsync(string syncKey, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return false;
        try
        {
            var response = await _gateway.QueryAsync(
                GatewayProtocol.Names.FightGetStatus, new { syncKey }, null, ct);
            return response.GetBool("terminal");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[联机][结束配额] 查询战斗终态失败，稍后重试 syncKey={Key}", syncKey);
            return false;
        }
    }

    /// <summary>
    /// 上报本机达经验上限（multiplayer-hoeing-exp-cap-stop）。
    /// 失败静默忽略，旧服务端无此 Hub 方法 → HubException 被吞，行为退化为不提前终止。
    /// </summary>
    public async Task NotifyExpCapReachedAsync(CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ExpReportFightResult,
                new { kind = GatewayProtocol.ExpKinds.CapReached }, null, ct);
            _logger.LogInformation("[联机][经验上限] 已上报本机达经验上限");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][经验上限] 未确认服务器收到本机已达上限的通知。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 撤回本机达经验上限（又见经验，multiplayer-hoeing-exp-cap-stop）。失败静默忽略。
    /// </summary>
    public async Task NotifyExpCapClearedAsync(CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ExpReportFightResult,
                new { kind = GatewayProtocol.ExpKinds.CapCleared }, null, ct);
            _logger.LogInformation("[联机][经验上限] 已撤回本机达经验上限");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][经验上限] 本机再次获得经验，撤回上限上报时未获确认。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 上报团队 arming（本机吃到经验，或连续 6 场无经验兜底触发，multiplayer-hoeing-exp-cap-stop R7）。
    /// 服务端据此置 ExpCapArmed=true——广播 AllReachedExpCap 的必要条件之一。
    /// 失败静默忽略，旧服务端无此 Hub 方法 → HubException 被吞，行为退化为不提前终止（不误停、不卡死）。
    /// </summary>
    public async Task NotifyExpArmedAsync(CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ExpReportFightResult,
                new { kind = GatewayProtocol.ExpKinds.Armed }, null, ct);
            _logger.LogInformation("[联机][经验上限] 已通知服务器可以开始判断全队是否达到经验上限");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][经验上限] 启用全队经验上限判断的通知未获确认。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 上报"连续2场无经验"预警信号（exp-cap-prefinal-stop-by-two-noexp）。
    /// 失败静默忽略，旧服务端无此 Hub 方法 → HubException 被吞，行为退化为不提前终止。
    /// </summary>
    public async Task NotifyTwoConsecutiveNoExpAsync(CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ExpReportFightResult,
                new { kind = GatewayProtocol.ExpKinds.TwoNoExp }, null, ct);
            _logger.LogInformation("[联机][经验上限] 已上报连续2场无经验预警");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][经验上限] 连续两场无经验的预警上报未获确认。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 撤回"连续2场无经验"预警信号（又见经验，exp-cap-prefinal-stop-by-two-noexp）。
    /// 失败静默忽略。
    /// </summary>
    public async Task NotifyTwoConsecutiveNoExpClearedAsync(CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ExpReportFightResult,
                new { kind = GatewayProtocol.ExpKinds.TwoNoExpCleared }, null, ct);
            _logger.LogInformation("[联机][经验上限] 已撤回连续2场无经验预警");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][经验上限] 撤回连续两场无经验预警时未获确认。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 万叶玩家广播"开始执行聚物动作"。
    /// multiplayer-kazuha-collect-point-broadcast: 加 syncKey + 聚物点 (collectX, collectY) 三参。
    /// 调用方在朝向 / 位置识别失败时传 (NaN, NaN)，由 **客户端 + 服务端 + 其他客户端订阅** 三层 IsValid 守卫过滤。
    /// 服务端会向房间所有客户端转发 KazuhaCollectStarted 事件（始终 4 参广播）。
    /// </summary>
    public async Task NotifyKazuhaCollectStartedAsync(string syncKey, double collectX, double collectY)
    {
        // 注：单 IsConnected 守卫即可——网关不存在或未连接时 IsConnected 均为 false → 守卫触发。
        // 与其他 Notify*Async 方法的 (_gateway == null || !IsConnected) 写法功能等价；
        // 这里写成单条便于测试可控（_testIsConnectedOverride=true 时绕过网关真实状态）。
        if (!IsConnected) return;

        // 客户端 IsValid 守卫：拦截 NaN / ±Infinity / (0,0)，避免 System.Text.Json 在序列化
        // 线上消息时抛 ArgumentException 损坏 SignalR 管线
        // （详见 spec kazuha-collect-point-nan-signalr-serialization-fix）。
        // 与服务端 NotifyKazuhaCollectStarted 内的 IsValid + KazuhaCollectSyncCoordinator
        // 构造函数订阅的 IsValid 一起构成 defense-in-depth 三层过滤。
        if (!KazuhaCollectPointDecisions.IsValid(collectX, collectY))
        {
            _logger.LogDebug("[联机][聚物] NotifyKazuhaCollectStartedAsync 短路：坐标无效 syncKey={Key} ({X},{Y})",
                syncKey, collectX, collectY);
            return;
        }

        try
        {
            await _invokeHubAsync("NotifyKazuhaCollectStarted", new object?[] { syncKey, collectX, collectY });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机][聚物] 同步点 {Key} 的聚物开始通知未获确认。原因：{Reason}", syncKey, ex.Message);
        }
    }

    /// <summary>
    /// 上传房间配置
    /// </summary>
    public async Task SetRoomConfigAsync(Models.RoomConfig config, CancellationToken ct = default)
    {
        if (NegotiatesPlayerStandby)
        {
            using var budget = CreateRpcBudget(ct);
            await WaitForBusinessReadyAsync(budget.Token);
            var response = await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.RoomSetConfig, new { config },
                _currentRoomCode, budget.Token);
            if (!response.GetBool("ack")) throw new HoeingStartupException("借世界房间", "未确认房主配置上传");
            return;
        }
        if (_gateway == null || !IsConnected)
            throw new InvalidOperationException("房间配置上传时协调连接不可用");
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomSetConfig, new { config });
            _logger.LogInformation("[联机] 上传房间配置成功");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 房主上传本场配置失败。原因：{Reason}", ex.Message);
            throw;
        }
    }

    /// <summary>
    /// 获取房间配置
    /// </summary>
    public async Task<Models.RoomConfig?> GetRoomConfigAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null || !IsConnected) return null;
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetConfig, null, null, ct);
            ct.ThrowIfCancellationRequested();
            return resp.Get<Models.RoomConfig>("config");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 未能从服务器获取房主配置。原因：{Reason}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 上报房主就绪
    /// </summary>
    public async Task ReportHostReadyAsync(CancellationToken ct = default)
    {
        if (NegotiatesPlayerStandby)
        {
            using var budget = CreateRpcBudget(ct);
            await WaitForBusinessReadyAsync(budget.Token);
            await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.RoomReportHostReady, null,
                _currentRoomCode, budget.Token);
            return;
        }
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomReportHostReady, null);
            _logger.LogInformation("[联机] 上报房主就绪");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 房主就绪通知未获确认，成员可能仍在等待。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 上报本玩家所有计划路线的变体 schema 摘要（route-variant-sync-by-logical-id spec / R6 / R8）。
    /// 服务端返回错误时抛异常，调用方（MultiplayerCoordinator.VerifyRouteVariantSchemaAsync）
    /// 按 R8.6 / R8.7 分流。不静默 catch，让 caller 决定 fallback / 显式报错。
    /// v3 下"服务端不识别该方法"表现为 unsupported_operation 错误包，此处翻译回
    /// HubException（message 含 "does not exist"），保证调用方的
    /// catch (HubException) when (IsMethodNotFoundException) 过滤器逐字等价命中。
    /// </summary>
    public async Task ReportRouteVariantSchemaAsync(
        List<Models.RouteVariantSchemaItem> items, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected)
            throw new InvalidOperationException("CoordinatorClient 未连接");

        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RouteReportVariantSchema, new { items }, null, ct);
        }
        catch (GatewayErrorException ex) when (ex.Code == GatewayProtocol.ErrorCodes.UnsupportedOperation)
        {
            throw new HubException(
                $"Method 'ReportRouteVariantSchema' does not exist (gateway: {ex.Message})", ex);
        }
        _logger.LogInformation("[变体校验] 已上报 {Count} 条 schema（含非空 LogicalRouteId {NonEmpty} 条）",
            items?.Count ?? 0, items?.Count(i => !string.IsNullOrEmpty(i.LogicalRouteId)) ?? 0);
    }

    internal async Task MarkFrozenRoomStartedAsync(CancellationToken ct, bool requireWorldPlanRoster = true,
        bool requireRoundOrderStartup = false)
    {
        await WaitForBusinessReadyAsync(ct);
        RoomSession session;
        lock (_roomLock)
            session = _roomSession ?? throw new MultiplayerSessionFailedException("开锄房间不存在");
        for (var attempt = 0; ; attempt++)
        {
            using var budget = CreateRpcBudget(ct);
            try
            {
                var result = await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.RoomMarkStarted,
                    new { requireWorldPlanRoster, requireRoundOrderStartup }, session.RoomCode, budget.Token);
                if (!result.GetBool("ack") || !IsCurrent(session))
                    throw new MultiplayerSessionFailedException("联机开锄房间锁定失败");
                ct.ThrowIfCancellationRequested();
                return;
            }
            catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested && IsCurrent(session)
                && ex is System.IO.IOException or TimeoutException or OperationCanceledException)
            {
                // The room may already be started. Retry the same room once; never create or switch rooms.
                await WaitForBusinessReadyAsync(ct);
                if (!IsCurrent(session)) throw new MultiplayerSessionFailedException("开锄确认已失去原房间");
            }
        }
    }

    /// <summary>
    /// 房主调用此方法把房间标记为已开锄（spec lock-room-after-start §4.1）。
    /// 服务端从此 JoinRoom 拒绝非重连新玩家、GetOnlineRooms 也不再返回此房间。
    /// 旧服务端无此 Hub 方法 → 抛 HubException 被静默吞掉，不影响主任务（bugfix §3.9）。
    /// </summary>
    public async Task MarkRoomStartedAsync(IReadOnlySet<string>? completedHostUids = null)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            if (completedHostUids != null && completedHostUids.Count > 0)
            {
                await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomMarkStarted,
                    new { completedHostUids = completedHostUids.ToList() });
                _logger.LogInformation("[联机] 服务器已应答开锄锁房请求，本次一并上报了 {N} 位已完成的房主",
                    completedHostUids.Count);
            }
            else
            {
                await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomMarkStarted, null);
                _logger.LogInformation("[联机] 服务器已应答开锄锁房请求");
            }
        }
        catch (Exception ex)
        {
            // 上报失败静默降级：等价上报空集合 → 服务端生成全量序列（现状），不影响主任务。
            // 与 ReportHostReadyAsync / DeclareKazuhaCapabilityAsync 静默兜底模式一致。
            _logger.LogWarning(ex, "[联机] 未能确认服务器已锁定开锄房间，本机继续当前任务。原因：{Reason}", ex.Message);
        }
    }

    private async Task RestoreMissingWorldReportMemberAsync(RoomSession session, CancellationToken ct)
    {
        await _recoveryGate.WaitAsync(ct);
        try
        {
            long generation;
            lock (_roomLock)
            {
                if (!IsCurrent(session)) throw new MultiplayerSessionFailedException("进入世界上报的原房间已结束");
                if (_isReconnecting || AmIInRoomRoster()) return;
                generation = session.TransportGeneration;
                if (!IsCurrentTransport(session, generation)) return;
                _isInRoom = false;
                _isReconnecting = true;
                session.Ready = NewReady();
                if (session.RecoveryStarted == 0)
                    session.RecoveryStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            // 传输仍在线也可能被应用心跳清退；沿原身份重新登记，不把 ACK 当作全员就绪。
            await RestoreRoomAsync(session, ct, generation);
        }
        finally { _recoveryGate.Release(); }
    }

    /// <summary>
    /// 上报已加入世界
    /// </summary>
    public async Task ReportWorldJoinedAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var gateway = _gateway ?? throw new InvalidOperationException("进入世界上报时协调连接不可用");
        RoomSession session;
        lock (_roomLock)
            session = _roomSession is { Ended: false } current && IsCurrent(current)
                ? current : throw new MultiplayerSessionFailedException("进入世界上报的原房间已结束");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token, session.End.Token);
        operation.CancelAfter(RecoveryRemaining(session));
        var token = operation.Token;
        var retryLogged = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await WaitForBusinessReadyAsync(token);
            token.ThrowIfCancellationRequested();
            if (!AmIInRoomRoster())
                await RestoreMissingWorldReportMemberAsync(session, token);
            token.ThrowIfCancellationRequested();
            long generation;
            lock (_roomLock)
            {
                if (!IsCurrent(session)) throw new MultiplayerSessionFailedException("进入世界上报的原房间已变更");
                if (_isReconnecting || !_isInRoom || !IsCurrentTransport(session, session.TransportGeneration)) continue;
                generation = session.TransportGeneration;
            }
            try
            {
                using var rpc = CreateRpcBudget(token, includeRoom: false);
                await gateway.InvokeCommandAsync(GatewayProtocol.Names.WorldReportJoined, null, session.RoomCode, rpc.Token);
                rpc.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (!token.IsCancellationRequested
                && (IsTransportFailure(ex)
                    || ex is GatewayErrorException { Code: "handshake_required" } && !IsCurrentTransport(session, generation)))
            {
                // 上报是集合式幂等操作；新连接取代发送连接时重新等待握手，其他业务拒绝仍传播。
                if (!retryLogged)
                {
                    retryLogged = true;
                    _logger.LogInformation(ex, "[联机] 进入世界上报遇到通信中断，在原等待预算内重试");
                }
                await Task.Delay(_testWaitRetryIntervalMs ?? 500, token);
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(session)) throw new MultiplayerSessionFailedException("进入世界上报的原房间已变更");
            if (!IsCurrentTransport(session, generation)) continue;
            _logger.LogInformation("[联机] 上报已加入世界");
            return;
        }
    }

    /// <summary>
    /// 纯本地查询：判断自己是否在房间花名册（CurrentPlayerList 镜像）中。
    /// 优先按 PlayerUid 匹配，回退 PlayerName。无网络调用。
    /// 用于加入世界前后确认自身在房，规避"物理在世界但花名册已掉"导致被误踢。
    /// </summary>
    public bool AmIInRoomRoster()
    {
        var list = CurrentPlayerList;
        if (list == null || list.Count == 0) return false;
        if (!string.IsNullOrEmpty(_playerUid) && list.Any(p => p.PlayerUid == _playerUid))
            return true;
        if (!string.IsNullOrEmpty(_playerName) && list.Any(p => p.PlayerName == _playerName))
            return true;
        return false;
    }

    /// <summary>
    /// 确保自己仍在房间：本地标志与花名册都认为在房则直接返回 true；
    /// 否则用保存的房间码重新 JoinRoom（服务端对同名/同 UID 重连幂等，可安全反复调用），
    /// 成功后补发一次心跳。网络异常静默返回 false，由调用方决定是否继续。
    /// </summary>
    public async Task<bool> EnsureInRoomAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null || !IsConnected) return false;
        RoomSession? session;
        lock (_roomLock) session = _roomSession;
        if (session == null || !IsCurrent(session)) return false;
        if (_isInRoom && AmIInRoomRoster()) return true;
        try
        {
            using var budget = CreateRpcBudget(ct);
            await _recoveryGate.WaitAsync(budget.Token);
            try
            {
                if (!IsCurrent(session)) return false;
                await RestoreRoomAsync(session, budget.Token);
                return IsCurrent(session) && _isInRoom;
            }
            finally { _recoveryGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        { _logger.LogWarning(ex, "[联机] 房间登记未确认"); return false; }
    }

    /// <summary>
    /// 首线准入必须来自服务端同批次、固定成员全部进入世界的原子快照。
    /// </summary>
    public async Task VerifyHoeingStartupAsync(string? batchId, IReadOnlyCollection<string> participants, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null || !IsConnected)
            throw new Services.HoeingStartupException("固定成员就绪", "协调连接不可用");
        var response = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetState,
            new { section = "hoeingStartupReady", batchId, participantUids = participants }, null, ct);
        var snapshot = response.Get<HoeingStartupReadySnapshot>("value");
        Services.HoeingStartupBoundary.RequireParticipants(batchId, participants, snapshot?.BatchId,
            snapshot?.ParticipantUids ?? new(), snapshot?.WorldJoinedUids ?? new(), snapshot?.Ready == true, ct);
    }

    private sealed class HoeingStartupReadySnapshot
    {
        public string? BatchId { get; set; }
        public List<string> ParticipantUids { get; set; } = new();
        public List<string> WorldJoinedUids { get; set; } = new();
        public bool Ready { get; set; }
    }

    public async Task<bool> IsHostReadyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null || !IsConnected) return false;
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetState,
                new { section = GatewayProtocol.StateSections.HostReady }, null, ct);
            ct.ThrowIfCancellationRequested();
            return resp.GetBool("value");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 本次查询未取得房主就绪状态。原因：{Reason}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 重置成员路线进度缓存
    /// </summary>
    public void ResetMemberProgressCache()
    {
        _currentRouteIndex = -1;
        _logger.LogDebug("[联机] 成员路线进度缓存已重置");
    }

    /// <summary>
    /// 获取指定玩家的路线索引
    /// </summary>
    public int? GetPeerRouteIndex(string playerUid)
    {
        return null; // 简化实现，无缓存
    }

    /// <summary>
    /// 上传房主路线列表
    /// </summary>
    public async Task SetHostRouteListAsync(List<string> routeNames)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RoomSetHostRouteList, new { routeNames });
            _logger.LogInformation("[联机] 上传房主路线列表: {Count} 条", routeNames.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 房主上传路线清单失败，成员可能仍在等待。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 获取房主路线列表
    /// </summary>
    public async Task<List<string>> GetHostRouteListAsync()
    {
        if (_gateway == null || !IsConnected) return new List<string>();
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetState,
                new { section = GatewayProtocol.StateSections.HostRouteList });
            return resp.Get<List<string>>("value") ?? new List<string>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 下载房主路线列表失败，本次未取得清单。原因：{Reason}", ex.Message);
            return new List<string>();
        }
    }

    /// <summary>
    /// 查询房主是否已上传过路线列表（含上传空列表的情况）。
    /// multiplayer-host-empty-route-member-wait-timeout-fix：成员收到空列表时据此区分
    /// "房主从未上传"（false → 继续等待）与"房主上传了空列表（CD全过滤）"（true → 优雅跳过本轮）。
    /// 连接异常时返回 false（安全降级：成员落回原 90s 等待路径，不会误跳过）。
    /// </summary>
    public async Task<bool> IsHostRouteListUploadedAsync()
    {
        if (_gateway == null || !IsConnected) return false;
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetState,
                new { section = GatewayProtocol.StateSections.HostRouteListUploaded });
            return resp.GetBool("value");
        }
        catch (Exception ex)
        {
            // 查询失败 → 降级为 false（保守，宁可多等不可误跳）
            _logger.LogWarning(ex, "[联机] 尚未确认房主是否已上传路线清单。原因：{Reason}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 原子获取房主路线列表状态 (Uploaded, RouteNames)，取代 GetHostRouteList + IsHostRouteListUploaded
    /// 两次独立查询，消除 TOCTOU 竞态（multiplayer-member-skip-round-stuck-roundend-sync-fix）。
    /// 查询失败 → 降级返回 (false, 空)，调用方落回"继续等待房主推送"保守路径（宁等勿误判为空）。
    /// </summary>
    public async Task<(bool Uploaded, List<string> RouteNames)> GetHostRouteListStatusAsync()
    {
        if (_gateway == null || !IsConnected) return (false, new List<string>());
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetState,
                new { section = GatewayProtocol.StateSections.HostRouteListStatus });
            var s = resp.Get<HostRouteListStatusDto>("value");
            return (s?.Uploaded ?? false, s?.RouteNames ?? new List<string>());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 未能查询房主路线清单，成员将等待房主发布。原因：{Reason}", ex.Message);
            return (false, new List<string>());
        }
    }

    /// <summary>
    /// 查询服务端权威轮换序列（UID 列表，第 i 项 = 第 i 轮房主 UID）。
    /// 由首任房主 MarkRoomStarted 时生成，整场只生成一次，保证各客户端轮换序列完全一致。
    /// 查询失败 → 返回 null，由调用方降级本地 CurrentPlayerList 快照。
    /// multiplayer-server-authoritative-round-order。
    /// </summary>
    public async Task<List<string>?> GetRoundHostOrderAsync()
    {
        if (_gateway == null || !IsConnected) return null;
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RoomGetRoundHostOrder, null);
            return resp.Get<List<string>>("order");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[多世界] 本次查询未取得服务器的房主轮换顺序。原因：{Reason}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 上报成员进度（跳过后广播）
    /// </summary>
    public async Task SendMemberProgressAsync(int routeIndex)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.AnomalyReportMemberProgress,
                new { playerUid = PlayerUid ?? "", routeIndex });
            _logger.LogDebug("[联机] 发送成员进度: 路线 {Index}", routeIndex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 本机的路线进度未获确认，路线索引 {Index}。原因：{Reason}", routeIndex, ex.Message);
        }
    }

    /// <summary>
    /// 上报路线哈希列表（用于路线一致性验证）
    /// </summary>
    public async Task ReportRouteListAsync(List<Models.RouteHash> hashes, CancellationToken ct = default)
    {
        if (IsHostWorldOnlyRoom)
        {
            using var budget = CreateRpcBudget(ct);
            await WaitForBusinessReadyAsync(budget.Token);
            await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.RouteReportList, new { routes = hashes },
                _currentRoomCode, budget.Token);
            return;
        }
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RouteReportList, new { routes = hashes });
            _logger.LogInformation("[联机] 上报路线列表: {Count} 条", hashes.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[路线验证] 未确认服务器收到本机的路线校验清单。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 重新加入当前房间。
    /// 切片 8 修复（owner 已确认）：旧实现调用的 "RejoinRoom" Hub 方法在服务端从未存在
    /// （CoordinatorHub 无此方法、网关 LegacyMethodMap 未收录），调用必抛 HubException →
    /// 静默返回 false，本方法自上线起从未成功过。现按 owner 决策映射到 room.join——
    /// 服务端对同名/同 UID 重连幂等（与 Reconnected 回调 / EnsureInRoomAsync 同一路径），死路就此打通。
    /// </summary>
    public Task<bool> RejoinCurrentRoomAsync() => EnsureInRoomAsync(_lifetimeCts.Token);

    /// <summary>
    /// 上报到达同步点
    /// </summary>
    public async Task ReportArrivalAsync(string syncPointId, int expectedCount = 0)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            if (expectedCount > 0)
                await _gateway.InvokeCommandAsync(GatewayProtocol.Names.SyncReportArrival, new { syncPointId, expectedCount });
            else
                await _gateway.InvokeCommandAsync(GatewayProtocol.Names.SyncReportArrival, new { syncPointId });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 集合点 {SyncId} 的到达上报未获确认。原因：{Reason}", syncPointId, ex.Message);
        }
    }

    /// <summary>
    /// 报告专用同步门禁失败。服务端会把失败状态持久到当前世界轮次，
    /// 并通知所有成员只取消本次门禁，不触发协同中止或守护重开。
    /// </summary>
    public async Task ReportBarrierFailureAsync(string syncPointId, string reason)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(
                GatewayProtocol.Names.SyncReportBarrierFailure,
                new { syncPointId, reason });
        }
        catch (Exception ex)
        {
            // 旧服务端不认识该新增命令时，调用方仍会按本地失败/超时安全取消。
            _logger.LogWarning(ex, "[联机] 集合点 {SyncId} 的失败通知未获确认。集合失败原因：{Reason}。通信错误：{Error}", syncPointId, reason, ex.Message);
        }
    }

    /// <summary>
    /// 上报异常通知（新机制）
    /// </summary>
    public async Task ReportAnomalyAsync(string playerUid, int routeIndex, bool passedSyncPoint)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.AnomalyNotify,
                new { playerUid, routeIndex, passedSyncPoint });
            _logger.LogInformation("[联机] 发送异常通知: 玩家={PlayerUid}, 路线={RouteIndex}, 已过同步点={Passed}",
                playerUid, routeIndex, passedSyncPoint);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 路线索引 {Index} 的成员异常通知未获确认。原因：{Reason}", routeIndex, ex.Message);
        }
    }

    /// <summary>
    /// <summary>
    /// 上报"复苏者附带战斗点"的异常通知（hoeing-route-retry-round-end-refactor v3）。
    /// 调用服务端 PlayerAnomalyNotifyFightPoint（纯透传），供其他成员做战斗点级跳过。
    /// </summary>
    public async Task ReportAnomalyWithFightPointAsync(string playerUid, int routeIndex, int fightPointId)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.AnomalyNotifyFightPoint,
                new { playerUid, routeIndex, fightPointId });
            _logger.LogInformation("[联机] 发送异常通知(带战斗点): 玩家={PlayerUid}, 路线={RouteIndex}, 战斗点={FightPointId}",
                playerUid, routeIndex, fightPointId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 路线索引 {Index}、战斗点 {Point} 的复苏通知未获确认。原因：{Reason}", routeIndex, fightPointId, ex.Message);
        }
    }

    /// 上报异常恢复通知（新机制）
    /// </summary>
    public async Task ReportRecoveredAsync(string playerUid)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.AnomalyRecovered, new { playerUid });
            _logger.LogInformation("[联机] 发送恢复通知: 玩家={PlayerUid}", playerUid);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 成员恢复通知未获确认，其他成员可能仍在等待。原因：{Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 上报成员状态（Normal/Fighting/Rejoining/Reviving/Offline）
    /// targetProgress：异常恢复后将到达的同步点进度值（仅 Reviving/Rejoining 时有意义，其他时候传 -1）
    /// </summary>
    public async Task ReportMemberStatusAsync(MemberStatus status, long targetProgress = -1, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null || !IsConnected) return;
        try
        {
            using var budget = CreateRpcBudget(ct);
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.AnomalyMemberStatusChanged,
                new { playerUid = PlayerUid ?? "", status = status.ToString(), targetProgress }, null, budget.Token);
            _logger.LogDebug("[联机] 上报成员状态: {Status}, 目标进度={Target}", status, targetProgress);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 向服务器上报本机状态“{Status}”失败。原因：{Reason}", DescribeMemberStatus(status.ToString()), ex.Message);
        }
    }

    /// <summary>
    /// 上报路线跳过
    /// </summary>
    public async Task ReportRouteSkippedAsync(int routeIndex)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.AnomalyRouteSkipped,
                new { playerUid = PlayerUid ?? "", routeIndex });
            _logger.LogInformation("[联机] 上报路线跳过: {Index}", routeIndex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 本机上报跳过路线索引 {Index} 时未获确认。原因：{Reason}", routeIndex, ex.Message);
        }
    }

    /// <summary>
    /// 上报等待点到达
    /// </summary>
    public async Task ReportWaitPointAsync(string syncPointId)
    {
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.AnomalyWaitPointReached,
                new { playerUid = PlayerUid ?? "", syncPointId });
            _logger.LogDebug("[联机] 上报等待点: {SyncPointId}", syncPointId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 等待点 {Point} 的到达通知未获确认。原因：{Reason}", syncPointId, ex.Message);
        }
    }

    /// <summary>
    /// 上报战斗状态
    /// </summary>
    public async Task ReportFightingStatusAsync(bool isFighting, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null || !IsConnected) return;
        try
        {
            using var budget = CreateRpcBudget(ct);
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.AnomalyFightingStatusChanged,
                new { playerUid = PlayerUid ?? "", isFighting }, null, budget.Token);
            _logger.LogDebug("[联机] 上报战斗状态: {IsFighting}", isFighting);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 本机{State}的通知未获确认。原因：{Reason}", isFighting ? "进入战斗" : "结束战斗", ex.Message);
        }
    }

    /// <summary>
    /// 抢报专用：仅向服务端 fire-and-forget 发送 sync.waitForAllPlayers，**不订阅 AllArrived 不等待**，
    /// 立即返回让调用方继续走（fastsync-redesign-parameter-passing spec）。
    ///
    /// 服务端网关路由会执行 RecordArrival + 全量评估 + 必要时广播 AllArrived 给
    /// 已经在等的对方——抢报方自己不阻塞，由后续的严格 WaitForAllPlayers 路径再次上报
    /// 走完整等待逻辑（idempotent）。
    /// </summary>
    public async Task FireAndForgetArrivalAsync(string syncId, long syncProgress = -1, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_gateway == null || !IsConnected) return;
        try
        {
            using var budget = CreateRpcBudget(ct);
            await _gateway.SendCommandFireAndForgetAsync(GatewayProtocol.Names.SyncWaitForAllPlayers,
                new { syncId, syncProgress }, null, budget.Token);
            _logger.LogDebug("[联机] 抢报到达（fire-and-forget）: {SyncId}, 进度={Progress}", syncId, syncProgress);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 抢报到达失败（已忽略）: {SyncId}", syncId);
        }
    }

    /// <summary>
    /// 集体跳段执行确认（collective-skip-applied-ack）：按 skipId 回报本地是否已执行跳段。
    /// 服务端据此确认全部必要成员都已跳段，而不是只广播一次就假定所有人都跳了。
    /// skipId 为空（旧服务端无 skipId）时不发送——行为退化为旧协议。
    /// 失败只记日志不抛（与其它上报方法同纪律）。
    /// </summary>
    public async Task ReportCollectiveSkipAppliedAsync(string skipId, long actualProgress, bool success, string reason)
    {
        if (string.IsNullOrEmpty(skipId)) return;
        if (_gateway == null || !IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.SyncReportCollectiveSkipApplied,
                new { skipId, actualProgress, success, reason });
            _logger.LogInformation(
                "[联机] 上报集体跳段 Applied: skipId={SkipId}, success={Success}, actualProgress={Progress}, reason={Reason}",
                skipId, success, actualProgress, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 上报集体跳段 Applied 失败（已忽略）: skipId={SkipId}", skipId);
        }
    }

    // === 路线边界锚点协议（route-anchor）===
    // 与普通同步点协议完全独立；服务端在无客户端调用时不创建锚点。

    /// <summary>
    /// 加入/创建路线边界锚点：声明"我已处理完 route N，到达边界 N"。
    /// sessionId/worldEpoch 由服务端权威生成（此处仅回带已知值，服务端会忽略并覆盖）。
    /// 返回服务端权威快照；失败返回 null。
    /// </summary>
    /// <summary>
    /// 最近一次锚点调用被服务端拒绝时的错误码（如 rerun_in_progress）。
    /// 用于区分"重跑窗口内推进权归重跑"与"真实失败"——前者不应让客户端停止本轮。
    /// </summary>
    public string LastRouteAnchorErrorCode { get; private set; } = "";

    public async Task<Models.RouteAnchorSnapshotDto?> RouteAnchorEnrollAsync(
        string planId, int completedRouteIndex, int nextRouteIndex,
        string sessionId = "", int worldEpoch = 0, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return null;
        try
        {
            var resp = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RouteAnchorEnroll,
                new { sessionId, worldEpoch, planId, completedRouteIndex, nextRouteIndex }, null, ct);
            LastRouteAnchorErrorCode = "";   // 成功即清空，避免上一次的错误码"粘住"
            var snapshot = resp.Get<Models.RouteAnchorSnapshotDto>("anchor");
            _logger.LogInformation("[联机][锚点] 收到路线边界 {Boundary} → {Next} 的登记响应，服务器状态：{Phase}", completedRouteIndex, nextRouteIndex, snapshot?.Phase ?? "未提供");
            return snapshot;
        }
        catch (GatewayErrorException gex)
        {
            // 服务端拒绝：原因在 message 的 route_anchor:<reason> 里（AnchorError 统一格式）
            LastRouteAnchorErrorCode = ExtractAnchorErrorReason(gex.Message);
            _logger.LogWarning("[联机][锚点] 服务器拒绝登记路线边界 {Boundary} → {Next}。原因：{Reason}", completedRouteIndex, nextRouteIndex, LastRouteAnchorErrorCode);
            return null;
        }
        catch (Exception ex)
        {
            LastRouteAnchorErrorCode = "";
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][锚点] 未能登记路线边界 {Boundary} → {Next}。原因：{Reason}", completedRouteIndex, nextRouteIndex, ex.Message);
            return null;
        }
    }

    /// <summary>提交边界结果（completed / skipped / recovered / rerun-completed）。</summary>
    public async Task<Models.RouteAnchorSnapshotDto?> RouteAnchorReportAsync(
        string anchorId, string sessionId, int worldEpoch, string planId,
        int completedRouteIndex, string outcome, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return null;
        try
        {
            var resp = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RouteAnchorReport,
                new { anchorId, sessionId, worldEpoch, planId, completedRouteIndex, outcome }, null, ct);
            return resp.Get<Models.RouteAnchorSnapshotDto>("anchor");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][锚点] 未能上报路线索引 {Index} 的处理结果，锚点 {AnchorId}。原因：{Reason}", completedRouteIndex, anchorId, ex.Message);
            return null;
        }
    }

    /// <summary>声明"已到达边界且可以继续"（Ready）。</summary>
    public async Task<Models.RouteAnchorSnapshotDto?> RouteAnchorArriveAsync(
        string anchorId, string sessionId, int worldEpoch, string planId, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return null;
        try
        {
            var resp = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RouteAnchorArrived,
                new { anchorId, sessionId, worldEpoch, planId }, null, ct);
            return resp.Get<Models.RouteAnchorSnapshotDto>("anchor");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][锚点] 未能确认本机到达锚点 {AnchorId}。原因：{Reason}", anchorId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 回报 Pull 执行结果（sync.routeAnchorPullApplied）。
    /// 成败同形，用 success 区分；commandId 必须回带服务端下发的原值（重发保持同一 ID）。
    /// </summary>
    public async Task<bool> RouteAnchorPullAckAsync(
        string anchorId, string commandId, bool success, string reason, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return false;
        try
        {
            var resp = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RouteAnchorPullAck,
                new { anchorId, commandId, success, reason }, null, ct);
            var failed = resp.TryGetError(out var code, out _);
            if (failed) _logger.LogWarning("[联机][锚点] Pull 确认被服务端拒绝：{Code}", code);
            return !failed;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][锚点] 追赶指令 {CommandId} 的执行回报发送失败。原因：{Reason}", commandId, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 取消当前锚点（sync.routeAnchorCancel）：成员主动停止/任务取消时调用，
    /// 让服务端广播 Stopped 使全员立即停止等待，而不是各自等本地超时。
    /// 返回服务端权威快照；失败返回 null。
    /// </summary>
    public async Task<Models.RouteAnchorSnapshotDto?> RouteAnchorCancelAsync(
        string anchorId, string reason, CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return null;
        try
        {
            var resp = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.RouteAnchorCancel,
                new { anchorId, reason }, null, ct);
            return resp.Get<Models.RouteAnchorSnapshotDto>("anchor");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                _logger.LogWarning(ex, "[联机][锚点] 结束锚点 {AnchorId} 的请求未获确认。原因：{Reason}", anchorId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 从服务端错误消息里提取锚点拒绝原因（格式由服务端 <c>AnchorError</c> 统一为
    /// <c>route_anchor:&lt;reason&gt;</c>）。非该格式一律返回空串——**绝不猜测**，
    /// 因为"是否让位于重跑"取决于这个值，猜错会导致该停止时继续跑。
    /// </summary>
    internal static string ExtractAnchorErrorReason(string? errorMessage)
    {
        const string prefix = "route_anchor:";
        if (string.IsNullOrEmpty(errorMessage)) return "";
        var idx = errorMessage.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0) return "";
        var reason = errorMessage[(idx + prefix.Length)..].Trim();
        // 只取到首个空白/换行（错误消息可能被拼接其它内容）
        var cut = reason.IndexOfAny([' ', '\n', '\r', ']']);
        return cut >= 0 ? reason[..cut] : reason;
    }

    /// <summary>查询权威锚点快照（事实来源：事件只是提示）。失败返回 null。</summary>
    public async Task<Models.RouteAnchorSnapshotDto?> QueryRouteAnchorStateAsync(CancellationToken ct = default)
    {
        if (_gateway == null || !IsConnected) return null;
        try
        {
            var resp = await _gateway.QueryAsync(GatewayProtocol.Names.RouteAnchorStateQuery, null, null, ct);
            return resp.Get<Models.RouteAnchorSnapshotDto>("anchor");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[联机][锚点] 查询状态失败（将按未知处理）");
            return null;
        }
    }

    /// <summary>
    /// 等待所有玩家到达指定同步点
    /// syncProgress：当前同步点的全局进度值（用于服务端判定异常玩家是否会经过此点）
    /// 返回 true 仅表示与当前 syncId 匹配的 AllArrived 已被消费（严格等待完成）；
    /// 未连接/未匹配返回 false；取消、超时、房间关闭和其它异常仍按原有语义抛出，
    /// 由调用方（MultiplayerCoordinator.WaitForAllPlayers）终止未确认的联机会话。
    /// 进程内 API 变化，不影响 subscribe-before-action / 匹配逻辑 / SignalR 协议。
    /// </summary>
    internal static readonly TimeSpan StrictSyncBudget = TimeSpan.FromSeconds(120);

    internal async Task RequestPositionRendezvousAsync(int routeIndex, string syncId, int round, CancellationToken ct)
    {
        await WaitForBusinessReadyAsync(ct);
        if (_gateway == null) return;
        await _gateway.SendCommandFireAndForgetAsync(GatewayProtocol.Names.AnomalyReportWaitPoint,
            new { routeId = $"{CollectiveSkipRequest.PositionRendezvousPrefix}{routeIndex}", syncPointId = syncId, worldRound = round }, null, ct);
    }

    public Task<bool> WaitForAllPlayersAsync(string syncId, CancellationToken ct, long syncProgress = -1, bool wasFastReported = false)
        => WaitForAllPlayersAsync(syncId, ct, syncProgress, wasFastReported, null, null);

    internal async Task<bool> WaitForAllPlayersAsync(string syncId, CancellationToken ct, long syncProgress,
        bool wasFastReported, Func<bool>? shouldRedirect, TimeSpan? remainingBudget)
    {
        ct.ThrowIfCancellationRequested();
        var waitBudget = remainingBudget ?? _testStrictWaitBudget ?? StrictSyncBudget;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var rules = remainingBudget == null ? SyncWaitRules : null;
        var checkBlockers = rules != null && (rules.Values.ContainsKey("fightExtraWaitSeconds") || rules.Values.ContainsKey("rejoinMaxWaitSeconds"));
        using var linkedCts = CreateRpcBudget(ct, waitBudget);
        void CheckRendezvousRedirect()
        {
            ct.ThrowIfCancellationRequested();
            if (shouldRedirect?.Invoke() == true) throw new PositionRendezvousRedirectException();
        }
        CheckRendezvousRedirect();
        if (_gateway == null) return false;

        // 使用与 SyncBarrier 相同的模式：先订阅事件，再发送动作，本地等待
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnArrived(string id)
        {
            if (id == syncId)
            {
                tcs.TrySetResult(true);
            }
        }
        void OnRoomClosed(string reason)
        {
            tcs.TrySetCanceled();
        }

        AllArrived += OnArrived;
        RoomClosed += OnRoomClosed;

        async Task SendArrivalAsync()
        {
            while (true)
            {
                linkedCts.Token.ThrowIfCancellationRequested();
                await WaitForBusinessReadyAsync(linkedCts.Token);
                try
                {
                    await _gateway.SendCommandFireAndForgetAsync(GatewayProtocol.Names.SyncWaitForAllPlayers,
                        new { syncId, syncProgress }, null, linkedCts.Token);
                    return;
                }
                catch (Exception) when (!linkedCts.IsCancellationRequested && (_isReconnecting || !IsConnected))
                {
                    // 仅传输重连可等待原房间恢复；仍使用同一份总预算，不制造本地放行。
                }
            }
        }

        try
        {
            // 连接恢复、首次发送、重试和事件等待共用入口创建的 120 秒总预算。
            await WaitForBusinessReadyAsync(linkedCts.Token);
            await SendArrivalAsync();
            _logger.LogDebug("[联机] 请求等待所有玩家: {SyncId}, 进度={Progress}", syncId, syncProgress);

            // 本地等待 AllArrived 事件（受 CT 控制，可被用户取消）

            // fastsync-claim-short-circuit-premature-release-fix（OQ-4=a / 方案 B）：
            // 短探测窗口区分"全员已到 / 服务端补发命中 → 立即放行"与"全员未到 → 进入等待"。
            // 200ms 内收到 AllArrived（含服务端定向补发）即视为立即放行。
            // wasFastReported 仅决定日志文案前缀，不影响放行逻辑。
            const int replayProbeMs = 200;
            var probe = await Task.WhenAny(tcs.Task, Task.Delay(replayProbeMs, linkedCts.Token));
            if (probe == tcs.Task && tcs.Task.IsCompletedSuccessfully)
            {
                linkedCts.Token.ThrowIfCancellationRequested();
                CheckRendezvousRedirect();
                await WaitForBusinessReadyAsync(linkedCts.Token);
                CheckRendezvousRedirect();
                if (wasFastReported)
                    _logger.LogInformation("[联机][FastSync] 提前上报后已收到同步点 {SyncId} 的放行通知，本机继续", syncId);
                else
                    _logger.LogInformation("[联机] 已收到同步点 {SyncId} 的放行通知，本机继续", syncId);
                return true; // 匹配 AllArrived 已被消费（服务端补发 / 全员已到）
            }

            if (wasFastReported)
                _logger.LogInformation("[联机][FastSync] 本机已提前上报到达，正在等待集合点 {SyncId} 的全员到达确认", syncId);
            else
                _logger.LogInformation("[联机] 本机正在等待集合点 {SyncId} 的全员到达确认", syncId);

            // 在等待 AllArrived 期间，每 5 秒重试一次上报到达，弥补网络波动导致的上报丢失或错过广播
            // 注意：重试循环必须正确响应 linkedCts 超时取消，否则 Task.Delay(cancelledToken) 会
            // 被 Task.WhenAny 吃掉异常，导致循环无法被 catch (OperationCanceledException) 捕获，
            // 进入无限重试（日志中同一毫秒出现大量重复"等待中，重试上报到达"即为该症状）。
            var retryIntervalMs = _testWaitRetryIntervalMs ?? 5000;
            while (true)
            {
                // 每次循环迭代前检查超时/取消，确保 linkedCts 取消后立即退出而不是继续重试
                linkedCts.Token.ThrowIfCancellationRequested();

                var remaining = waitBudget - System.Diagnostics.Stopwatch.GetElapsedTime(started);
                if (checkBlockers && remaining <= TimeSpan.FromSeconds(2))
                {
                    checkBlockers = false;
                    CheckRendezvousRedirect();
                    using var query = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
                    var blockers = ReadExtraSyncWaitAsync(rules!, syncId, syncProgress, query.Token);
                    if (await Task.WhenAny(tcs.Task, blockers) == tcs.Task)
                    {
                        query.Cancel();
                        break;
                    }
                    var extra = await blockers;
                    linkedCts.Token.ThrowIfCancellationRequested();
                    CheckRendezvousRedirect();
                    if (extra > 0 && !tcs.Task.IsCompleted)
                    {
                        waitBudget += TimeSpan.FromSeconds(extra);
                        var left = waitBudget - System.Diagnostics.Stopwatch.GetElapsedTime(started);
                        if (left > TimeSpan.Zero) linkedCts.CancelAfter(left);
                        _logger.LogInformation("[联机] 集合点 {SyncId} 仍有战斗或恢复中的成员，额外等待 {Seconds} 秒", syncId, extra);
                    }
                }
                var delay = checkBlockers ? Math.Min(retryIntervalMs, Math.Max(1, (int)(remaining.TotalMilliseconds - 2000))) : retryIntervalMs;
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(delay, linkedCts.Token));
                if (completed == tcs.Task)
                {
                    // 收到 AllArrived（tcs.Task 完成）→ 退出循环
                    break;
                }
                // 5 秒到了还没收到 AllArrived → 重试上报
                linkedCts.Token.ThrowIfCancellationRequested();
                CheckRendezvousRedirect();
                await WaitForBusinessReadyAsync(linkedCts.Token);
                _logger.LogDebug("[联机] 等待中，重试上报到达: {SyncId}", syncId);
                await SendArrivalAsync();
            }

            // A completed TCS can also represent RoomClosed cancellation.
            var arrived = await tcs.Task;
            linkedCts.Token.ThrowIfCancellationRequested();
            await WaitForBusinessReadyAsync(linkedCts.Token);
            CheckRendezvousRedirect();
            _logger.LogInformation("[联机] 已收到同步点 {SyncId} 的放行通知，本机继续", syncId);
            return arrived;
        }
        catch (PositionRendezvousRedirectException) { throw; }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested || _lifetimeCts.IsCancellationRequested)
                _logger.LogInformation("[联机] 已取消集合点 {SyncId} 的等待", syncId);
            else if (tcs.Task.IsCanceled)
                _logger.LogWarning("[联机] 房间已关闭，集合点 {SyncId} 未取得全员到达确认", syncId);
            else
                _logger.LogWarning("[联机] 集合点 {SyncId} 的等待已中断，未取得全员到达确认（含重连在内的等待上限 {Seconds} 秒）",
                    syncId, waitBudget.TotalSeconds);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[联机] 集合点 {SyncId} 未取得全员到达确认。原因：{Reason}", syncId, ex.Message);
            throw;
        }
        finally
        {
            AllArrived -= OnArrived;
            RoomClosed -= OnRoomClosed;
        }
    }

    private async Task<int> ReadExtraSyncWaitAsync(Mistletoe.Shared.RoomExecutionRules rules, string syncId, long syncProgress, CancellationToken ct)
    {
        if (_gateway == null || !IsConnected || !_gateway.SupportsCapability(Mistletoe.Shared.RoomExecutionRules.SyncWaitCapability)) return 0;
        using var query = CancellationTokenSource.CreateLinkedTokenSource(ct);
        query.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var reply = await _gateway.QueryAsync("sync.waitBlockers", new { syncId, syncProgress, revision = rules.Revision }, null, query.Token);
            int Seconds(string key) => rules.Values.TryGetValue(key, out var text)
                && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
                && value is > 0 and <= 86400 ? (int)value : 0;
            return Math.Max(reply.GetBool("fighting") ? Seconds("fightExtraWaitSeconds") : 0,
                reply.GetBool("recovering") ? Seconds("rejoinMaxWaitSeconds") : 0);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "[联机] 未确认集合点阻塞状态，保留原等待预算");
            return 0;
        }
    }

    public async Task DisconnectAsync()
    {
        EndRoomSession("disconnect");
        _lifetimeCts.Cancel();
        if (_gateway == null) return;
        try
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            _isInRoom = false;
            _gateway.Closed -= OnConnectionClosed;
            await _gateway.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            _logger.LogInformation("CoordinatorClient 已断开连接");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DisconnectAsync 时发生异常");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _taskCancellation.Dispose();
        EndRoomSession("dispose");
        _lifetimeCts.Cancel();
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        if (_gateway != null)
        {
            _gateway.Closed -= OnConnectionClosed;
            _gateway.Reconnecting -= OnReconnecting;
            _gateway.Reconnected -= OnReconnected;
            // 超时向上报告清理失败，保留实例引用；不把超时写成已经断开。
            await _gateway.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            _gateway = null;
        }
    }
}
