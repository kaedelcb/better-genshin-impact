using BgiCoordinatorServer.Models;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services.Gateway;

using Timer = System.Threading.Timer;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>
/// 控制房间 SignalR 客户端（切片 9 已换芯：/hub 旧协议 → /gateway v3 信封，
/// 传输层委托 <see cref="MhaGatewayClient"/>，公开面零变化）。
/// 迁移依据：服务器 GatewayProtocol.LegacyMethodMap/LegacyEventMap（control.* 6 + log.* 7 + screenshot.* 3
/// 方法、13 事件全覆盖）；血泪语义（P1-F 断线自愈、断线门控不 throw、_clientInstanceId、
/// ControlRoomPlayersUpdated 全量/增量两态）逐条保留，见各方法注释。
/// 2026-09-06 新增第四条恢复机制：入房重试（StartRejoinRetry）——内置重连（Reconnecting 窗口内）
/// 与 P1-F 自愈（Closed 后）都以传输层状态为介入条件，重连成功后 hello/入房失败时两者都不会
/// 再介入（传输层已 Connected），业务层必须自己兜底重试入房，否则永久"徽章离线 + 零日志"。
/// </summary>
public partial class SignalRClient : IAsyncDisposable
{
    private MhaGatewayClient? _gateway;
    internal string[]? AdvertisedCapabilitiesForTest { get; set; }
    private string _roomCode = string.Empty;
    private string _playerUid = string.Empty;
    private string _playerName = string.Empty;
    private bool _isRemote;
    private string _clientInstanceId = "";

    // 持久的连接参数：供手动 RefreshAsync 重建连接使用
    private string _serverUrl = string.Empty;
    private string _password = string.Empty;
    private List<string> _teamUids = new();

    private bool _disposed;
    private readonly CancellationTokenSource _connectionLifetime = new();
    private readonly SemaphoreSlim _roomJoinGate = new(1, 1);
    private volatile bool _roomReady;
    private volatile bool _retired;
    internal bool IsControlRoomReady => _roomReady && !_retired && IsConnected;
    internal string CurrentRoomCode => _roomCode;
    internal string CurrentServerUrl => _serverUrl;
    private readonly string _desktopControlInstance = Guid.NewGuid().ToString("N");
    private long _desktopControlEpoch;
    internal virtual bool DesktopControlReady => !_disposed && IsControlRoomReady;
    internal virtual long DesktopControlEpoch => Interlocked.Read(ref _desktopControlEpoch);
    internal virtual string DesktopControlRoomCode => _roomCode;
    internal virtual string DesktopControlUid => _playerUid;
    internal string DesktopControlContext => $"{_desktopControlInstance}:{DesktopControlEpoch}:{DesktopControlRoomCode}";
    internal bool IsRetired => _retired;
    internal bool JoinAttempted { get; private set; }
    internal string ControlContext { get; set; } = "";
    internal Func<SignalRClient, Func<CancellationToken, Task>, CancellationToken, Task>? CoordinateRoomJoin { get; set; }
    // 全部旧上线入口（含切房直登）共享此接点，先同步真实团购用途，原房间继续走原上线协议。
    internal Func<SignalRClient, int, bool, CancellationToken, Task<bool>>? PrepareArtifactsPurchaseOnline { get; set; }
    internal Func<SignalRClient, Func<CancellationToken, Task<CoordinatedBatchSnapshot>>,
        CancellationToken, Task<CoordinatedBatchSnapshot>>? CoordinateBatchUpdate { get; set; }
    internal Func<TimeSpan?>? RemainingBatchRecoveryBudget { get; set; }
    internal event Action? ControlConnectionLost;
    internal event Action? DesktopControlContextChanged;

    private void InvalidateDesktopControlContext()
    {
        Interlocked.Increment(ref _desktopControlEpoch);
        DesktopControlContextChanged?.Invoke();
    }

    internal void RetireForReplacement()
    {
        _retired = true;
        _connectionLifetime.Cancel();
        EndRoomLogs();
        InvalidateControlRoom();
    }

    private CancellationTokenSource CreateRecoveryBudget(CancellationToken ct)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, _connectionLifetime.Token);
        var timeout = RemainingBatchRecoveryBudget?.Invoke() is { } left && left < TimeSpan.FromSeconds(20)
            ? left : TimeSpan.FromSeconds(20);
        if (timeout <= TimeSpan.Zero) budget.Cancel();
        else budget.CancelAfter(timeout);
        return budget;
    }

    private void InvalidateControlRoom()
    {
        _roomReady = false;
        InvalidateDesktopControlContext();
        ControlConnectionLost?.Invoke();
    }

    /// <summary>URL 归一化告警去重（按原始配置值）：10s 重试循环场景防告警刷屏。</summary>
    private string? _lastUrlWarned;

    /// <summary>服务端不支持 screenshot.report（首次 GatewayErrorException 后标记，停止重试；
    /// 新连接建立时重置，升级服务端后自动恢复）。volatile：Timer 线程读、调用线程写。</summary>
    private volatile bool _screenshotUnsupported;
    /// <summary>同 _screenshotUnsupported：服务端无 log.reportBatch 时停重试（房间实时日志汇聚）。</summary>
    private volatile bool _logUnsupported;
    /// <summary>同模式：服务端无 log.subscribe/log.unsubscribe 时停重试（日志按需订阅）。
    /// 观看端据此给远程来源项标注"（需新版服务端）"。</summary>
    private volatile bool _logSubscribeUnsupported;
    /// <summary>同模式：服务端无 log.requestFiles 等日志下载方法时停重试（远程日志下载）。
    /// 下载端 UI 据此标注"需新版服务端"。</summary>
    private volatile bool _logFileUnsupported;
    /// <summary>同模式：服务端无 screenshot.request 时停重试（截图按需取图·观看端）。
    /// 观看端据此提示"需新版服务端"。</summary>
    private volatile bool _screenshotRequestUnsupported;
    /// <summary>同模式：服务端无 control.reportCommandResult 时停重试（远端任务下发结果回执）。
    /// 旧服务端下目标机静默降级为"只回 ack 不回执"，与功能上线前行为一致。</summary>
    private volatile bool _commandResultUnsupported;

    // [P1-F 止血] 自愈定时器：仅在内置重连耗尽（Closed）后启动，每 30s 对同一连接 StartAsync。
    // 同一时刻只允许一条自愈定时器；_selfHealRunning 防止定时器回调重入（StartAsync 超 30s 时）。
    private Timer? _selfHealTimer;
    private int _selfHealRunning;

    // [入房重试] 传输层已 Connected 但 hello/入房失败时的业务层兜底定时器（每 10s 重试入房）。
    // 此场景下内置重连与自愈都不会再介入，没有它会永久卡在"徽章离线 + 状态上报被服务端静默丢弃"。
    private Timer? _rejoinTimer;
    private int _rejoinRunning;

    public event Action<ControlRoomPlayersUpdate>? OnPlayersUpdated;
    public event Action<RemoteCommand>? OnRemoteCommand;
    internal event Action<string, int, string[]?, string>? OnCommandDelivery;
    /// <summary>收到远端任务下发结果回执（发起方侧；服务端 control.remoteCommandResult 定向回投）。</summary>
    public event Action<RemoteCommandResult>? OnRemoteCommandResult;
    public event Action<string>? OnJoinRejected;
    public event Action<bool>? OnConnectionStateChanged;
    /// <summary>收到成员桌面截图帧（嘟嘟可 P5；广播帧或按需应答帧，均按 uid 认领）。</summary>
    public event Action<MemberScreenshotFrame>? OnMemberScreenshot;
    /// <summary>有成员请求我的一帧桌面截图（截图按需取图·被查看端）。参数：requesterUid, requestId。</summary>
    public event Action<string, string>? OnMemberScreenshotRequested;
    public event Action<DesktopControlRequest>? OnDesktopControlRequested;
    public event Action<DesktopControlResult>? OnDesktopControlResult;
    public event Action<DesktopControlPresenceRequest>? OnDesktopControlPresenceRequested;
    public event Action<DesktopControlPresenceResult>? OnDesktopControlPresenceResult;
    public event Action<string>? OnDesktopControlCancelled;
    /// <summary>收到成员实时日志批（房间日志汇聚；服务端纯转发，含自己的批需按 uid 自滤）。</summary>
    public event Action<MemberLogBatch>? OnMemberLogBatch;
    /// <summary>我的日志订阅数变化（观众驱动上报：0→停发，&gt;0→开始发）。服务端在订阅/退订/订阅者断线时推送。</summary>
    public event Action<int>? OnMemberLogSubscribersChanged;
    /// <summary>有成员请求我的日志文件列表（远程日志下载·被下载端）。参数：requesterUid, requestId。</summary>
    public event Action<string, string>? OnMemberLogFilesRequested;
    public event Action<string, string, System.Text.Json.Nodes.JsonObject, DateTimeOffset, string, string>? OnDodocoRequested;
    /// <summary>网页经服务端转发的槲寄生请求：requestId, request, deadline, requesterConnectionId, roomCode。</summary>
    public event Action<string, System.Text.Json.Nodes.JsonObject, DateTimeOffset, string, string>? OnMistletoeRequested;
    internal event Action<GatewayEnvelope>? OnRoomBgiUpdateRequested;
    /// <summary>收到成员日志文件列表应答（远程日志下载·下载端，按 RequestId 认领）。</summary>
    public event Action<MemberLogFileList>? OnMemberLogFileList;
    /// <summary>有成员请求下载我的某个日志文件（被下载端）。参数：requesterUid, requestId, fileName。</summary>
    public event Action<string, string, string>? OnMemberLogDownloadRequested;
    /// <summary>收到成员日志文件分块（下载端，按 RequestId 认领重组）。</summary>
    public event Action<MemberLogFileChunk>? OnMemberLogFileChunk;
    /// <summary>旧服务端不支持日志订阅（error 响应后置位，新连接重置）。观看端 UI 标注用。</summary>
    public bool LogSubscribeUnsupported => _logSubscribeUnsupported;
    /// <summary>旧服务端不支持远程日志下载（error 响应后置位，新连接重置）。下载端 UI 标注用。</summary>
    public bool LogFileUnsupported => _logFileUnsupported;
    /// <summary>旧服务端不支持截图按需取图（error 响应后置位，新连接重置）。观看端 UI 标注用。</summary>
    public bool ScreenshotRequestUnsupported => _screenshotRequestUnsupported;
    /// <summary>全员就绪确认完成事件（各助手据此启动中断流程）。带 generation 参数，用于幂等保护。</summary>
    public event Action<int>? OnAllReadyConfirmed;
    public event Action<CoordinatedBatchSnapshot>? OnHoeingBatchStart;
    public event Action<CoordinatedBatchSnapshot>? OnHoeingBatchState;
    public event Action? OnCoordinatedAuthorityReady;
    /// <summary>收到 AllReadyConfirm 事件（服务端要求确认就绪，确认阶段用）。</summary>
    public event Action<int>? OnAllReadyConfirmReceived;
    /// <summary>确认超时耗尽、服务端放弃本轮开锄（缺人不开锄）。参数：generation + 本轮参与者 uid 列表。
    /// 客户端据此复位本地"已上线"标记（否则 _isOnlineReady 永久残留吞掉后续上线意图）。</summary>
    public event Action<int, List<string>, string?>? OnAllReadyAbort;
    /// <summary>日志回调（供外部输出探针日志）</summary>
    public Action<string>? OnLog { get; set; }

    public bool IsConnected => _gateway?.IsConnected == true;
    internal bool SupportsMemberAvatars => _gateway?.ServerCapabilities.Contains(BgiCoordinatorServer.Models.MemberAvatarCatalog.Capability, StringComparer.Ordinal) == true;

    internal async Task SetMemberAvatarAsync(string roomCode, string uid, string id, byte[]? pixels, string? ring)
    {
        if (!IsControlRoomReady || _roomCode != roomCode || !SupportsMemberAvatars)
            throw new InvalidOperationException("当前房间连接未就绪，或协调服务器尚不支持头像同步");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_connectionLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var response = await _gateway!.InvokeCommandAsync(BgiCoordinatorServer.Models.MemberAvatarCatalog.SetOperation,
            new { roomCode, targetUid = uid, id, pixels, ring }, ct: timeout.Token);
        if (response.Payload?["success"]?.GetValue<bool>() != true)
            throw new InvalidOperationException(response.Get<string>("reason") ?? "服务器未确认头像保存");
    }

    public bool SupportsStateContinuation => _gateway?.ServerCapabilities.Contains("hoeing.stateContinuation.v1", StringComparer.Ordinal) == true;
    public bool SupportsCoordinatedStart => _gateway?.ServerCapabilities.Contains("hoeing.start.v2", StringComparer.Ordinal) == true;
    public bool SupportsLocalTaskFailure => _gateway?.ServerCapabilities.Contains(GatewayProtocol.LocalTaskFailureCapability, StringComparer.Ordinal) == true;
    internal bool SupportsPriorityRoomSwitch => _gateway?.ServerCapabilities.Contains(GatewayProtocol.PriorityRoomSwitchCapability, StringComparer.Ordinal) == true;
    public bool SupportsLocalFinish => _gateway?.ServerCapabilities.Contains(GatewayProtocol.LocalFinishCapability, StringComparer.Ordinal) == true;
    public bool SupportsQuickCommandCompletion => _gateway?.ServerCapabilities.Contains(GatewayProtocol.QuickCommandCompletionCapability, StringComparer.Ordinal) == true;
    public bool SupportsCompletionChoice => _gateway?.ServerCapabilities.Contains(GatewayProtocol.CompletionChoiceCapability, StringComparer.Ordinal) == true;

    internal sealed class RoomJoinRejectedException(string message) : InvalidOperationException(message);

    private volatile bool _awaitingRoomSwitchCommit;
    private readonly Queue<GatewayEnvelope> _preparedRoomCommands = new();

    internal void DispatchPreparedRoomCommands()
    {
        GatewayEnvelope[] commands;
        lock (_preparedRoomCommands)
        {
            commands = [.. _preparedRoomCommands];
            _preparedRoomCommands.Clear();
        }
        foreach (var command in commands) DispatchEvt(command);
    }
    private long _preparedRoomEpoch;
    internal ControlRoomPlayersUpdate? PreparedRoomSnapshot { get; private set; }

    internal void PrepareRoomSwitch() => _awaitingRoomSwitchCommit = true;

    internal void CompleteRoomSwitch()
    {
        if (!_awaitingRoomSwitchCommit || !_roomReady || !IsConnected || _preparedRoomEpoch != DesktopControlEpoch)
            throw new ControlChannelUnavailableException("目标房间会话已变化");
        _awaitingRoomSwitchCommit = false;
    }

    internal void ApplyRoomSnapshot(ControlRoomPlayersUpdate snapshot) => OnPlayersUpdated?.Invoke(snapshot);

    // 只有同一请求的否定证据才允许再写。查询超时、缺字段或连接变化都不能推断未受理。
    internal static async Task<T> ResolvePurchaseRoomWriteAsync<T>(Func<CancellationToken, Task<T>> write,
        Func<CancellationToken, Task<(bool? Applied, T Result)>> read, Action verify, CancellationToken ct,
        bool queryFirst = false)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            verify();
            using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
            call.CancelAfter(TimeSpan.FromSeconds(queryFirst ? 5 : 12));
            try
            {
                if (!queryFirst) return await write(call.Token);
                var observation = await read(call.Token);
                verify();
                if (observation.Applied == true) return observation.Result;
                if (observation.Applied == false) queryFirst = false;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (ex is TimeoutException or System.IO.IOException
                or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException or ObjectDisposedException
                or Microsoft.AspNetCore.SignalR.HubException or GatewayErrorException { Code: "internal_error" or "timeout" or "service_unavailable" }
                || ex is OperationCanceledException && call.IsCancellationRequested))
            {
                queryFirst = true;
            }
            await Task.Delay(750, ct);
        }
    }

    internal static bool? PurchaseSessionPresent(ControlRoomPlayersUpdate? snapshot, string? connectionId,
        string uid, string instance)
    {
        if (snapshot is not { Full: true, Players: { } players } || string.IsNullOrEmpty(connectionId)
            || string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(instance)) return null;
        var matches = players.Where(p => p.Online && (p.PlayerUid == uid || p.ConnectionId == connectionId)).Take(2).ToArray();
        if (matches.Length == 0) return false;
        return matches.Length == 1 && matches[0].PlayerUid == uid && matches[0].ConnectionId == connectionId
            && matches[0].ClientInstanceId == instance ? true : null;
    }

    internal async Task<bool> HasCurrentPurchaseSessionAsync(CancellationToken ct)
        => await ReadConfirmedRoomSnapshotAsync(_playerUid, _clientInstanceId, ct) is not null;

    // 仅认可本次连接的全量快照。按 UID 返回的 joined 不能区分另一个执行实例。
    internal async Task<ControlRoomPlayersUpdate?> ReadConfirmedRoomSnapshotAsync(string uid, string instance, CancellationToken ct)
    {
        var connection = _gateway?.ConnectionId;
        var context = DesktopControlContext;
        var snapshot = await ReadRoomSnapshotAsync(ct);
        return IsControlRoomReady && _gateway?.ConnectionId == connection && DesktopControlContext == context
            && _playerUid == uid && _clientInstanceId == instance
            && PurchaseSessionPresent(snapshot, connection, uid, instance) == true ? snapshot : null;
    }

    internal async Task<ControlRoomPlayersUpdate> ConfirmPurchaseRoomSwitchAsync(ControlStatus status, Action verify,
        CancellationToken ct)
    {
        var gateway = _gateway ?? throw new ControlChannelUnavailableException("目标房间没有连接");
        var connection = gateway.ConnectionId;
        void Check()
        {
            verify();
            if (!_awaitingRoomSwitchCommit || _preparedRoomEpoch != DesktopControlEpoch || !gateway.IsConnected
                || !ReferenceEquals(gateway, _gateway) || connection == null || connection != gateway.ConnectionId)
                throw new ControlChannelUnavailableException("目标房间连接已变化，原就绪结果待核对");
        }
        var snapshot = await ResolvePurchaseRoomWriteAsync<ControlRoomPlayersUpdate>(
            token => ConfirmRoomSwitchAsync(status, token), async token =>
            {
                // 此查询和 readyRoom 在服务端按连接串行。候选连接也能查询，必须见到本连接本人。
                var reply = await gateway.QueryAsync("control.roomSnapshot", new { roomCode = _roomCode }, ct: token);
                var full = reply.Payload?["success"]?.GetValue<bool>() == true ? reply.Get<ControlRoomPlayersUpdate>("playersUpdate") : null;
                return (PurchaseSessionPresent(full, connection, _playerUid, _clientInstanceId), full!);
            }, Check, ct);
        Check();
        _roomReady = true;
        return snapshot;
    }

    internal sealed record PurchaseRoomAccess(bool Joined, bool Busy, string? RoomInstanceId);

    internal static async Task<PurchaseRoomAccess> ReadPurchaseRoomAccessAsync(MhaGatewayClient gateway,
        string room, string password, string uid, CancellationToken ct)
    {
        var reply = await gateway.QueryAsync("control.roomAccess", new { roomCode = room, password, playerUid = uid }, ct: ct);
        if (reply.Payload?["success"]?.GetValue<bool>() == false)
            throw new RoomJoinRejectedException(reply.GetString("reason", "房间授权已变化"));
        if (reply.Payload?["success"]?.GetValue<bool>() != true || reply.Payload["joined"] == null || reply.Payload["busy"] == null)
            throw new ControlChannelUnavailableException("未确认原房间的成员和占用状态");
        return new(reply.Payload["joined"]!.GetValue<bool>(), reply.Payload["busy"]!.GetValue<bool>(),
            reply.Payload["roomInstanceId"]?.GetValue<string>());
    }

    internal Task<PurchaseRoomAccess> ReadPurchaseRoomAccessAsync(CancellationToken ct)
        => ReadPurchaseRoomAccessAsync(_gateway ?? throw new ControlChannelUnavailableException("房间没有连接"),
            _roomCode, _password, _playerUid, ct);

    internal async Task<(bool Success, bool Busy, string Reason, bool PurchaseCompletionStopped)> LeavePurchaseRoomAsync(
        int generation, Action verify, CancellationToken ct)
    {
        var gateway = _gateway ?? throw new ControlChannelUnavailableException("原房间没有连接");
        var connection = gateway.ConnectionId;
        var context = DesktopControlContext;
        void Check()
        {
            verify();
            if (!IsControlRoomReady || !ReferenceEquals(gateway, _gateway) || context != DesktopControlContext
                || connection == null || gateway.ConnectionId != connection)
                throw new ControlChannelUnavailableException("原房间连接已变化，离房结果待核对");
        }
        return await ResolvePurchaseRoomWriteAsync<(bool, bool, string, bool)>(
            token => LeaveControlRoomForSwitchAsync(false, token, generation), async token =>
            {
                var snapshot = await ReadRoomSnapshotAsync(token);
                if (PurchaseSessionPresent(snapshot, connection, _playerUid, _clientInstanceId) == true)
                    return (true, (false, true, "仍在原房间，重新核对本人的团购和停止状态", false));
                var access = await ReadPurchaseRoomAccessAsync(token);
                return (!access.Joined && !access.Busy ? true : null, (true, false, "", false));
            }, Check, ct);
    }

    internal async Task<bool?> ReadRoomChainReceiptAsync(string originalContext, int generation, CancellationToken ct)
    {
        if (_gateway is not { } gateway || !IsControlRoomReady || _awaitingRoomSwitchCommit
            || DesktopControlContext != originalContext) return null;
        var receipt = await gateway.QueryAsync(GatewayProtocol.Names.ControlOnlineReceipt,
            new { roomCode = _roomCode, generation }, ct: ct);
        return ReferenceEquals(gateway, _gateway) && IsControlRoomReady && DesktopControlContext == originalContext
            ? receipt.Payload?["accepted"]?.GetValue<bool>() : null;
    }

    internal async Task<(string? State, string? ServerEpoch)> ReadRecoverableOnlineStateAsync(int generation, CancellationToken ct)
    {
        if (_gateway is not { } gateway || !IsControlRoomReady || _awaitingRoomSwitchCommit) return default;
        var context = DesktopControlContext;
        var receipt = await gateway.QueryAsync(GatewayProtocol.Names.ControlOnlineReceipt,
            new { roomCode = _roomCode, generation }, ct: ct);
        return ReferenceEquals(gateway, _gateway) && IsControlRoomReady && DesktopControlContext == context
            ? (receipt.Payload?["recoverableState"]?.GetValue<string>(), receipt.Payload?["recoveryEpoch"]?.GetValue<string>()) : default;
    }

    internal virtual async Task<ControlRoomPlayersUpdate> ConfirmRoomSwitchAsync(ControlStatus status, CancellationToken ct)
    {
        var gateway = _gateway ?? throw new ControlChannelUnavailableException("目标房间没有连接");
        if (!_awaitingRoomSwitchCommit || !gateway.IsConnected || _preparedRoomEpoch != DesktopControlEpoch)
            throw new ControlChannelUnavailableException("目标房间会话未确认");
        status.RoomCode = _roomCode;
        var reply = await gateway.InvokeCommandAsync("control.readyRoom", new { status }, ct: ct);
        if (reply.Payload?["success"]?.GetValue<bool>() != true)
            throw new InvalidOperationException(reply.GetString("reason", "目标房间未确认就绪"));
        if (!gateway.IsConnected || _preparedRoomEpoch != DesktopControlEpoch)
            throw new ControlChannelUnavailableException("目标房间就绪回执所属会话已变化");
        var snapshot = reply.Get<ControlRoomPlayersUpdate>("playersUpdate") ?? PreparedRoomSnapshot;
        if (snapshot is not { Full: true }) throw new ControlChannelUnavailableException("目标房间成员快照未确认");
        _roomReady = true;
        return snapshot;
    }

    internal virtual async Task<(bool Success, bool Busy, string Reason, bool PurchaseCompletionStopped)> LeaveControlRoomForSwitchAsync(
        bool withdrawOnlineIntent, CancellationToken ct, int purchaseCompletionGeneration = 0)
    {
        var gateway = _gateway ?? throw new ControlChannelUnavailableException("原房间没有连接");
        if (!IsControlRoomReady) throw new ControlChannelUnavailableException("原房间连接状态未确认");
        // All explicit room switches release a confirmed clean member. Only the BGI caller may preempt local work.
        var reply = await gateway.InvokeCommandAsync("control.leaveRoom", new
        {
            roomCode = _roomCode, withdrawOnlineIntent, bgiPrioritySwitch = SupportsPriorityRoomSwitch, purchaseCompletionGeneration
        }, ct: ct);
        if (reply.Payload?["success"] is null) throw new ControlChannelUnavailableException("离房结果未确认");
        return (reply.Payload["success"]!.GetValue<bool>(), reply.Payload["busy"]?.GetValue<bool>() == true,
            reply.GetString("reason", "服务端拒绝离房"), reply.Payload["purchaseCompletionStopped"]?.GetValue<bool>() == true);
    }

    internal async Task<ControlRoomPlayersUpdate?> ReadRoomSnapshotAsync(CancellationToken ct)
    {
        var gateway = _gateway;
        if (gateway is null || !IsControlRoomReady) return null;
        var reply = await gateway.InvokeCommandAsync("control.roomSnapshot", new { roomCode = _roomCode }, ct: ct);
        return ReferenceEquals(gateway, _gateway) && !IsRetired && reply.Payload?["success"]?.GetValue<bool>() == true
            ? reply.Get<ControlRoomPlayersUpdate>("playersUpdate") : null;
    }

    public async Task ConnectAsync(string serverUrl, string roomCode, string password,
        string playerUid, string playerName, List<string> teamUids, bool isRemote = false, string clientInstanceId = "",
        bool bypassSystemProxy = false, CancellationToken cancellationToken = default,
        bool useUnifiedRoomServer = true)
    {
        _roomReady = false;
        InvalidateDesktopControlContext();
        _roomCode = roomCode;
        _playerUid = playerUid;
        _playerName = playerName;
        _isRemote = isRemote;
        _clientInstanceId = clientInstanceId ?? "";
        _serverUrl = serverUrl;
        _password = password;
        _teamUids = teamUids;
        _screenshotUnsupported = false; // 新连接重置（可能换上了支持截图汇聚的新服务端）
        _screenshotRequestUnsupported = false; // 同上：截图按需取图能力标记
        _logUnsupported = false;        // 同上：日志汇聚能力标记
        _logSubscribeUnsupported = false; // 同上：日志订阅能力标记
        _logFileUnsupported = false;    // 同上：远程日志下载能力标记
        _commandResultUnsupported = false; // 同上：远端任务回执能力标记
        _holderLaunchUnsupported = false;

        await EstablishAsync(serverUrl, roomCode, password, playerUid, playerName, teamUids, isRemote,
            bypassSystemProxy, cancellationToken, useUnifiedRoomServer);
    }

    /// <summary>
    /// 建立一条完整的网关连接：创建 MhaGatewayClient、注册事件分发与生命周期回调、
    /// StartAsync + session.hello、加入控制房间。
    /// 每次调用都会新建 gateway 实例，因此事件处理器必须在这里重新注册到最新实例上。
    /// </summary>
    private async Task EstablishAsync(string serverUrl, string roomCode, string password,
        string playerUid, string playerName, List<string> teamUids, bool isRemote, bool bypassSystemProxy,
        CancellationToken cancellationToken, bool useUnifiedRoomServer)
    {
        // URL 归一化（《通信方案》§4.8，切片 8 同款咽喉姿势）：配置只填基地址，SDK 内部拼 /gateway。
        // 旧配置带 /hub 尾巴的剥掉并告警一次（按原始配置值去重，防 10s 重试循环刷屏）。
        var baseUrl = MhaGatewayClient.NormalizeBaseUrl(serverUrl, out var stripped);
        if (stripped && !string.Equals(_lastUrlWarned, serverUrl, StringComparison.Ordinal))
        {
            _lastUrlWarned = serverUrl;
            OnLog?.Invoke("[连接] 配置的服务器地址带旧格式 /hub 尾巴，已自动归一化为基地址（新协议固定走 /gateway）");
        }

        var gateway = new MhaGatewayClient { AdvertisedCapabilitiesForTest = AdvertisedCapabilitiesForTest };

        gateway.EnvelopeReceived += env =>
        {
            if (_retired) return;
            if (_awaitingRoomSwitchCommit)
            {
                if (env.Name == GatewayProtocol.Events.ControlRemoteCommand)
                {
                    lock (_preparedRoomCommands)
                    {
                        if (_preparedRoomCommands.Count < 64) _preparedRoomCommands.Enqueue(env);
                    }
                }
                return;
            }
            // 桌面控制只消费当前传输连接的事件；旧实例的已排队回调不能转到新房间。
            if ((env.Name.StartsWith("desktop.control.", StringComparison.Ordinal)
                || env.Name is "bgi.update.requested" or "uu.launch.requested" or "uu.console.requested" or GatewayProtocol.Events.ScreenshotMember or GatewayProtocol.Events.ScreenshotRequested)
                && !ReferenceEquals(gateway, _gateway)) return;
            DispatchEvt(env);
        };

        // 重连中（SignalR 内置自动重连尝试期间）
        gateway.Reconnecting += error =>
        {
            if (!ReferenceEquals(gateway, _gateway)) return Task.CompletedTask;
            InvalidateControlRoom();
            if (_retired) return Task.CompletedTask;
            // 必须落 OnLog：此前只有 Debug.WriteLine，断线时 UI/文件零痕迹，
            // 出现"徽章离线但日志无任何提示"的不可排查状态
            OnLog?.Invoke(error != null
                ? $"[连接] SignalR 连接断开，正在自动重连: {error.Message}"
                : "[连接] SignalR 连接断开，正在自动重连...");
            OnConnectionStateChanged?.Invoke(false);
            return Task.CompletedTask;
        };

        // SignalR 内置自动重连成功
        gateway.Reconnected += async _ =>
        {
            if (_retired || _awaitingRoomSwitchCommit || !ReferenceEquals(gateway, _gateway)) return;
            try
            {
                OnLog?.Invoke("[连接] SignalR 已重连，重新加入控制房间");
                await ResumeAfterReconnectAsync(gateway, roomCode, password, playerUid, playerName, teamUids, isRemote);
                OnConnectionStateChanged?.Invoke(true);
            }
            catch (Exception ex)
            {
                // Reconnected 是 async void lambda，异常若不在此捕获会冒泡到全局
                // TaskScheduler.UnobservedTaskException → App.xaml.cs 弹"任务异常"框，非常粗暴。
                // 重连成功后 hello/入房偶发失败（如房间已被服务端回收）：此时传输层已 Connected，
                // 内置重连与 P1-F 自愈都不会再介入；若仅 Debug.WriteLine 吞掉（历史 bug），
                // 会永久卡在"徽章离线 + 零日志"，且状态上报在服务端按旧 ConnectionId 找不到人
                // 被静默丢弃。必须记日志、显式置离线，并启动入房重试兜底。
                OnLog?.Invoke($"[连接] SignalR 重连成功但重新加入控制房间失败: {ex.Message}（10 秒后重试入房）");
                OnConnectionStateChanged?.Invoke(false);
                StartRejoinRetry(gateway, roomCode, password, playerUid, playerName, teamUids, isRemote);
            }
        };

        // 连接断开。内置自动重连期间会走 Reconnecting/Reconnected，最终耗尽后才来到这里。
        // 注意：异常参数绝不能忽略——SignalR 在 ServerTimeout（30s 无心跳）等场景会把
        //   TimeoutException 传到这里，不"观察"会作为未观察任务异常冒泡到全局
        //   TaskScheduler.UnobservedTaskException → App 弹"未处理异常"框，非常粗暴。
        //   这里读取 exception.Message 记日志并转状态通知（IsConnected=false，徽章变"离线"）。
        // 血泪教训：自愈绝不能与内置重连并存——曾有过 ReconnectLoopAsync 自愈循环与内置重连并发，
        //   两者竞态：自愈循环在内置重连刚恢复后 Dispose 掉新连接、且重建失败时旧连接已被销毁
        //   → 彻底离线无法控制。因此自愈只允许在 Closed（内置重连 0s/2s/10s/30s 四次尝试耗尽）之后
        //   启动，且始终对同一连接 StartAsync，绝不 Dispose/重建连接。
        gateway.Closed += exception =>
        {
            // 旧传输实例释放后的 Closed 不能撤销当前连接的房间/桌面控制代次。
            if (!ReferenceEquals(gateway, _gateway)) return Task.CompletedTask;
            // 手动刷新/重建连接时 DisposeAsync 会先置 _disposed 再 Dispose 连接，
            // Dispose 触发的 Closed 不是真实断连：不打"自动重连已耗尽"误导日志、不转离线状态
            InvalidateControlRoom();
            if (_disposed || _retired || _awaitingRoomSwitchCommit) return Task.CompletedTask;
            OnLog?.Invoke(exception != null
                ? $"[连接] SignalR 连接已关闭: {exception.Message}（自动重连已耗尽，将每 30 秒尝试自愈）"
                : "[连接] SignalR 连接已关闭（自动重连已耗尽，将每 30 秒尝试自愈）");
            OnConnectionStateChanged?.Invoke(false);
            // [P1-F 止血] 内置重连已耗尽，启动低频自愈：每 30s 对同一连接 StartAsync，
            // 成功后停止自愈并重新入房。避免"网络抖动 >42s 或服务器重启后助手永久离线"。
            StartSelfHeal(gateway, roomCode, password, playerUid, playerName, teamUids, isRemote);
            return Task.CompletedTask;
        };

        try
        {
            // 连接 + session.hello 握手（DAP 时序：握手完成前服务端拒绝其它消息）
            await gateway.ConnectAsync(baseUrl, bypassSystemProxy, cancellationToken, useUnifiedRoomServer);
            await JoinWithAuthorityAsync(gateway, roomCode, password, playerUid, playerName, teamUids, isRemote,
                cancellationToken, hello: false);
        }
        catch
        {
            // 首连失败：释放半成品实例，异常原样冒泡给 MainViewModel（记日志 + 10s 重试定时器）
            await gateway.DisposeAsync();
            throw;
        }

        // 必须在 StartAsync + hello + JoinControlRoom 全部成功之后才把 _gateway 指向新实例。
        // 若提前赋值、StartAsync 又失败，_gateway 会指向"失败的新实例"，
        // 导致自愈循环里 closedGateway != _gateway 判断提前 return、放弃重连。
        var old = _gateway;
        _gateway = gateway;
        // A pending replacement cannot publish batch starts before MainViewModel adopts it.
        if (CoordinateRoomJoin is null && !_awaitingRoomSwitchCommit)
            await RestoreCoordinatedBatchAsync(gateway, cancellationToken);
        // 旧实例（上次失败/掉线残留）在新实例就位后释放，避免双连接并发收发
        if (old != null)
        {
            await old.DisposeAsync();
        }
    }

    /// <summary>加入控制房间（v3：control.joinRoom）。三处调用点：首连 EstablishAsync、
    /// 内置重连 Reconnected、P1-F 自愈成功后；每处调用前均已先完成 session.hello。
    /// clientInstanceId 语义保留（多实例/重连去重）。JoinRejected 走 evt 事件不走响应，与旧协议一致。</summary>
    private async Task JoinControlRoomAsync(MhaGatewayClient gateway, string roomCode, string password,
        string playerUid, string playerName, List<string> teamUids, bool isRemote,
        CancellationToken cancellationToken = default)
    {
        // joinRoom 的正常响应也可能伴随 JoinRejected；必须取得完整房间快照才算入房成功。
        var joined = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void ObserveJoin(GatewayEnvelope envelope)
        {
            if (envelope.Name == GatewayProtocol.Events.ControlJoinRejected)
                joined.TrySetResult(envelope.GetString("reason"));
            else if (envelope.Name == GatewayProtocol.Events.ControlPlayersUpdated
                && envelope.DeserializePayload<ControlRoomPlayersUpdate>() is { Full: true })
                joined.TrySetResult(null);
        }
        gateway.EnvelopeReceived += ObserveJoin;
        try
        {
            var response = await gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlJoinRoom, new
            {
                roomCode,
                password,
                playerUid,
                playerName,
                allowedUids = teamUids,
                isRemote,
                requireReady = _awaitingRoomSwitchCommit,
                clientInstanceId = _clientInstanceId,
                machineId = HostMachineIdentity.Current
            }, ct: cancellationToken);
            if (response.Payload?["success"]?.GetValue<bool>() == false)
                throw new RoomJoinRejectedException(response.GetString("reason", "服务端拒绝入房"));
            if (_awaitingRoomSwitchCommit)
            {
                if (response.Payload?["success"]?.GetValue<bool>() != true
                    || response.Get<ControlRoomPlayersUpdate>("playersUpdate") is not { Full: true } snapshot)
                    throw new ControlChannelUnavailableException("目标房间入房结果或全量成员未确认");
                PreparedRoomSnapshot = snapshot;
                _preparedRoomEpoch = DesktopControlEpoch;
                return;
            }
            if (response.Payload?["success"]?.GetValue<bool>() == true
                && response.Get<ControlRoomPlayersUpdate>("playersUpdate") is { Full: true } current)
            {
                ApplyRoomSnapshot(current);
                return;
            }
            if (await joined.Task.WaitAsync(cancellationToken) is { } rejection)
                throw new RoomJoinRejectedException("加入控制房间失败：" + rejection);
        }
        finally { gateway.EnvelopeReceived -= ObserveJoin; }
    }

    /// <summary>
    /// evt 信封 → 13 个 C# 事件分发（迁移自旧 13 个 connection.On 订阅，
    /// 映射依据 = 服务器 GatewayProtocol.LegacyEventMap + RoomOperations 广播点实读的 evt payload 形状）。
    /// 未知名静默忽略（与旧协议"未订阅的事件名天然忽略"等价）；解析异常就地捕获，绝不外抛回流 SignalR 管线。
    /// </summary>
    private void DispatchEvt(GatewayEnvelope env)
    {
        try
        {
            switch (env.Name)
            {
                case GatewayProtocol.Events.ControlPlayersUpdated:
                {
                    // payload 即 ControlRoomPlayersUpdate 本体（全量/增量两态，da5df45d 带宽优化）；
                    // 两态合并逻辑在 MainViewModel，原样保留不动
                    var update = env.DeserializePayload<ControlRoomPlayersUpdate>();
                    if (update != null) OnPlayersUpdated?.Invoke(update);
                    break;
                }
                case "control.remoteCommandAck":
                    OnCommandDelivery?.Invoke(env.GetString("commandId"), env.GetInt("deliveredTo", -1),
                        env.Get<string[]>("resetDeliveredUids"), env.GetString("message"));
                    break;
                case GatewayProtocol.Events.ControlRemoteCommand:
                {
                    var cmd = env.Get<RemoteCommand>("command");
                    if (cmd != null) OnRemoteCommand?.Invoke(cmd);
                    break;
                }
                case GatewayProtocol.Events.ControlRemoteCommandResult:
                {
                    // payload 即回执本体（服务端 evt-only 定向回投，无外层包裹）
                    var result = env.DeserializePayload<RemoteCommandResult>();
                    if (result != null) OnRemoteCommandResult?.Invoke(result);
                    break;
                }
                case GatewayProtocol.Events.ControlJoinRejected:
                    OnJoinRejected?.Invoke(env.GetString("reason"));
                    break;
                case GatewayProtocol.Events.ControlAllReady:
                {
                    var generation = env.GetInt("generation");
                    OnLog?.Invoke("[探针助手] SignalRClient 收到 AllReady 事件, generation=" + generation);
                    OnAllReadyConfirmed?.Invoke(generation);
                    break;
                }
                case GatewayProtocol.Events.ControlBatchStart:
                {
                    var batch = env.DeserializePayload<CoordinatedBatchSnapshot>();
                    if (batch != null) OnHoeingBatchStart?.Invoke(batch);
                    break;
                }
                case GatewayProtocol.Events.ControlBatchState:
                {
                    var batch = env.DeserializePayload<CoordinatedBatchSnapshot>();
                    if (batch != null) OnHoeingBatchState?.Invoke(batch);
                    break;
                }
                case GatewayProtocol.Events.ControlAllReadyConfirm:
                    OnAllReadyConfirmReceived?.Invoke(env.GetInt("generation"));
                    break;
                case GatewayProtocol.Events.ControlAllReadyAbort:
                    OnAllReadyAbort?.Invoke(env.GetInt("generation"),
                        env.Get<List<string>>("targetUids") ?? [], env.GetString("reason"));
                    break;
                case GatewayProtocol.Events.ScreenshotMember:
                {
                    // payload 即帧本体 {uid,jpegBase64,width,height,capturedAt}
                    var frame = env.DeserializePayload<MemberScreenshotFrame>();
                    if (frame != null) OnMemberScreenshot?.Invoke(frame);
                    break;
                }
                case GatewayProtocol.Events.ScreenshotRequested:
                    OnMemberScreenshotRequested?.Invoke(env.GetString("requesterUid"), env.GetString("requestId"));
                    break;
                case "desktop.control.requested":
                case "desktop.control.result":
                case "desktop.control.cancelled":
                case "desktop.control.presence.requested":
                case "desktop.control.presence.result":
                    DispatchDesktopControlEvent(env);
                    break;
                case GatewayProtocol.Events.LogBatch:
                {
                    // payload 即批本体 {uid,senderName,lines,infoOnly,serverTime}
                    var batch = env.DeserializePayload<MemberLogBatch>();
                    if (batch != null) OnMemberLogBatch?.Invoke(batch);
                    break;
                }
                case GatewayProtocol.Events.LogSubscribersChanged:
                    OnMemberLogSubscribersChanged?.Invoke(env.GetInt("count"));
                    break;
                case "dodoco.requested":
                    if (DateTimeOffset.TryParse(env.GetString("expiresAtUtc"), out var deadline))
                        OnDodocoRequested?.Invoke(env.GetString("requestId"), env.GetString("operation"),
                            env.Get<System.Text.Json.Nodes.JsonObject>("args") ?? new(), deadline, env.GetString("requesterConnectionId"), env.RoomCode ?? "");
                    break;
                case "uu.launch.requested":
                case "uu.console.requested":
                    if (!_isRemote && IsControlRoomReady && env.RoomCode == _roomCode)
                        ReceiveUuRequest(env);
                    break;
                case "execution.settings.changed":
                    if (IsControlRoomReady && env.GetString("roomCode") == _roomCode) MemberSettingsReceived?.Invoke(env);
                    break;
                case "execution.member.requested":
                case "execution.member.result":
                    if (IsControlRoomReady && env.RoomCode == _roomCode) MemberSettingsReceived?.Invoke(env);
                    break;
                case "bgi.update.requested":
                    if (!_isRemote && IsControlRoomReady && env.RoomCode == _roomCode)
                        OnRoomBgiUpdateRequested?.Invoke(env);
                    break;
                case "mistletoe.requested":
                    if (DateTimeOffset.TryParse(env.GetString("expiresAtUtc"), out var mistletoeDeadline)
                        && env.Get<System.Text.Json.Nodes.JsonObject>("request") is { } mistletoeRequest)
                        OnMistletoeRequested?.Invoke(env.GetString("requestId"), mistletoeRequest, mistletoeDeadline,
                            env.GetString("requesterConnectionId"), env.RoomCode ?? "");
                    break;
                case "log.backupRequested":
                    if (!_isRemote && !_retired && env.GetString("roomCode") == _roomCode)
                        BackupRequested?.Invoke(env.GetString("day"));
                    break;
                case GatewayProtocol.Events.LogFilesRequested:
                    OnMemberLogFilesRequested?.Invoke(env.GetString("requesterUid"), env.GetString("requestId"));
                    break;
                case GatewayProtocol.Events.LogFileList:
                {
                    // payload 即应答本体 {uid,requestId,files}
                    var list = env.DeserializePayload<MemberLogFileList>();
                    if (list != null) OnMemberLogFileList?.Invoke(list);
                    break;
                }
                case GatewayProtocol.Events.LogDownloadRequested:
                    OnMemberLogDownloadRequested?.Invoke(env.GetString("requesterUid"), env.GetString("requestId"), env.GetString("fileName"));
                    break;
                case GatewayProtocol.Events.LogFileChunk:
                {
                    // payload 即块本体 {uid,requestId,seq,totalChunks,chunkBase64,fileName,done}
                    var chunk = env.DeserializePayload<MemberLogFileChunk>();
                    if (chunk != null) OnMemberLogFileChunk?.Invoke(chunk);
                    break;
                }
                // default：未知名静默忽略（双发期服务器只向 v3 连接发 evt，无旧名混入）
            }
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"[探针助手] evt 事件分发失败（已吞掉）: {env.Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// [P1-F 止血] Closed（内置重连耗尽）后启动自愈定时器：每 30s 对同一连接调 StartAsync。
    /// 成功后停止定时器、重新 hello + 加入控制房间，全部成功才触发 OnConnectionStateChanged(true)；
    /// 入房失败转 StartRejoinRetry 兜底（否则徽章假在线、状态上报被服务端静默丢弃）。
    /// 严禁在内置重连进行期间启动（历史竞态教训，见 Closed 注册处注释）；Closed 即代表内置重连已耗尽，此刻启动安全。
    /// 所有异常在回调内捕获，不得冒泡到 TaskScheduler.UnobservedTaskException。
    /// </summary>
    private void StartSelfHeal(MhaGatewayClient closedGateway, string roomCode, string password,
        string playerUid, string playerName, List<string> teamUids, bool isRemote)
    {
        if (_disposed || _retired) return;
        // 同一时刻只允许一条自愈定时器（如对旧连接的残留），先停掉再建
        StopSelfHeal();
        _selfHealTimer = new Timer(async _ =>
        {
            if (Interlocked.CompareExchange(ref _selfHealRunning, 1, 0) != 0) return;
            try
            {
                if (_disposed || _retired) return;
                // 连接已被替换（如用户手动 RefreshAsync 重建了新连接）或已恢复，放弃自愈
                if (!ReferenceEquals(closedGateway, _gateway)
                    || closedGateway.IsConnected)
                {
                    StopSelfHeal();
                    return;
                }
                OnLog?.Invoke("[自愈] SignalR 内置重连已耗尽，尝试重新连接...");
                using var reconnectBudget = CreateRecoveryBudget(_connectionLifetime.Token);
                await closedGateway.ReconnectStartAsync(reconnectBudget.Token);
                // 重连成功：停止自愈，重新 hello + 加入控制房间，全部成功才恢复在线状态
                StopSelfHeal();
                try
                {
                    await ResumeAfterReconnectAsync(closedGateway, roomCode, password, playerUid, playerName, teamUids, isRemote);
                    OnLog?.Invoke("[自愈] SignalR 重连成功，已重新加入控制房间");
                    OnConnectionStateChanged?.Invoke(true);
                }
                catch (Exception ex)
                {
                    // 入房失败（如房间已被服务端回收）：传输层已恢复但业务层未入房，
                    // 显式置离线并启动入房重试兜底（否则徽章假在线、状态上报被服务端静默丢弃）
                    OnLog?.Invoke($"[自愈] SignalR 重连成功但加入房间失败: {ex.Message}（10 秒后重试入房）");
                    OnConnectionStateChanged?.Invoke(false);
                    StartRejoinRetry(closedGateway, roomCode, password, playerUid, playerName, teamUids, isRemote);
                }
            }
            catch (Exception ex)
            {
                // 重连失败（服务器仍不可达等），仅记日志，等下一个 30s 周期
                OnLog?.Invoke($"[自愈] SignalR 重连失败: {ex.Message}");
            }
            finally
            {
                _selfHealRunning = 0;
            }
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>停止并释放自愈定时器（幂等）。</summary>
    private void StopSelfHeal()
    {
        var timer = Interlocked.Exchange(ref _selfHealTimer, null);
        timer?.Dispose();
    }

    /// <summary>
    /// 重连/自愈成功后的业务恢复：重新 hello + 加入控制房间。
    /// v3 必需：重连后 connectionId 变更，服务端会话跟踪视为未握手，
    /// 不重新 hello 会被 handshake_required 拒绝（DAP 时序）。失败原样上抛，由调用方兜底。
    /// </summary>
    private async Task ResumeAfterReconnectAsync(MhaGatewayClient gateway, string roomCode, string password,
        string playerUid, string playerName, List<string> teamUids, bool isRemote)
    {
        using var budget = CreateRecoveryBudget(_connectionLifetime.Token);
        await JoinWithAuthorityAsync(gateway, roomCode, password, playerUid, playerName, teamUids, isRemote,
            budget.Token);
        if (_retired) return;
        await RestoreCoordinatedBatchAsync(gateway, budget.Token);
    }

    private async Task JoinWithAuthorityAsync(MhaGatewayClient gateway, string roomCode, string password,
        string playerUid, string playerName, List<string> teamUids, bool isRemote, CancellationToken ct,
        bool hello = true)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, _connectionLifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        async Task Join(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_retired) throw new ControlChannelUnavailableException("旧控制连接已撤销");
            _roomReady = false;
            InvalidateDesktopControlContext();
            if (hello) await gateway.HelloAsync(token);
            JoinAttempted = true; // Even an unknown response may already have replaced the old connection.
            await JoinControlRoomAsync(gateway, roomCode, password, playerUid, playerName, teamUids, isRemote, token);
            token.ThrowIfCancellationRequested();
            if (_retired || !gateway.IsConnected) throw new ControlChannelUnavailableException("入房期间连接已失效");
            _roomReady = !_awaitingRoomSwitchCommit;
        }
        if (CoordinateRoomJoin is { } coordinate)
            await coordinate(this, Join, budget.Token);
        else
        {
            await _roomJoinGate.WaitAsync(budget.Token);
            try { await Join(budget.Token); }
            finally { _roomJoinGate.Release(); }
        }
    }

    internal Task RestoreCoordinatedAuthorityAsync(CancellationToken ct = default)
        => _gateway is { } gateway && IsControlRoomReady
            ? RestoreCoordinatedBatchAsync(gateway, ct) : Task.CompletedTask;

    private async Task RestoreCoordinatedBatchAsync(MhaGatewayClient gateway, CancellationToken ct)
    {
        if (!gateway.ServerCapabilities.Contains("hoeing.start.v2", StringComparer.Ordinal)) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var response = await gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlBatchCurrent, new { }, ct: timeout.Token);
            var batch = response.DeserializePayload<CoordinatedBatchSnapshot>();
            if (batch != null)
            {
                OnHoeingBatchStart?.Invoke(batch);
                OnHoeingBatchState?.Invoke(batch);
            }
            OnCoordinatedAuthorityReady?.Invoke();
        }
        catch (Exception ex) { OnLog?.Invoke("[联机开始] 重连后批次状态补查未确认：" + ex.Message); }
    }

    /// <summary>
    /// [入房重试] 传输层已 Connected 但 hello/入房失败时的业务层兜底：每 10s 重试 hello + 入房，
    /// 成功后停止并恢复在线状态。连接被替换或传输层再次断开时立即放弃——
    /// 恢复职责交回内置重连（Reconnecting）/自愈（Closed），避免两路并发恢复。
    /// 所有异常在回调内捕获，不得冒泡到 TaskScheduler.UnobservedTaskException。
    /// </summary>
    private void StartRejoinRetry(MhaGatewayClient gateway, string roomCode, string password,
        string playerUid, string playerName, List<string> teamUids, bool isRemote)
    {
        if (_disposed || _retired) return;
        // 同一时刻只允许一条入房重试定时器，先停掉再建
        StopRejoinRetry();
        _rejoinTimer = new Timer(async _ =>
        {
            if (Interlocked.CompareExchange(ref _rejoinRunning, 1, 0) != 0) return;
            try
            {
                if (_disposed || _retired) return;
                // 连接已被替换（手动 RefreshAsync / 新一轮 EstablishAsync）：旧连接的入房重试无意义
                if (!ReferenceEquals(gateway, _gateway))
                {
                    StopRejoinRetry();
                    return;
                }
                // 传输层又断了：停止入房重试，恢复职责交回内置重连/自愈机制
                if (!gateway.IsConnected)
                {
                    StopRejoinRetry();
                    return;
                }
                await ResumeAfterReconnectAsync(gateway, roomCode, password, playerUid, playerName, teamUids, isRemote);
                StopRejoinRetry();
                OnLog?.Invoke("[连接] 重新加入控制房间成功，已恢复在线");
                OnConnectionStateChanged?.Invoke(true);
            }
            catch (Exception ex)
            {
                // 入房仍失败（房间仍不存在等），仅记日志，等下一个 10s 周期
                OnLog?.Invoke($"[连接] 重新加入控制房间失败: {ex.Message}（10 秒后重试）");
            }
            finally
            {
                _rejoinRunning = 0;
            }
        }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    /// <summary>停止并释放入房重试定时器（幂等）。</summary>
    private void StopRejoinRetry()
    {
        var timer = Interlocked.Exchange(ref _rejoinTimer, null);
        timer?.Dispose();
    }

    public Task<CoordinatedBatchSnapshot> UpdateCoordinatedBatchAsync(int generation, string token,
        string batchId, string layout, int index, int attempt, string result, CancellationToken ct,
        string stage = "", string reason = "")
        => CoordinateBatchUpdate is { } coordinate
            ? coordinate(this, t => UpdateCoordinatedBatchRawAsync(generation, token, batchId, layout,
                index, attempt, result, t, stage, reason), ct)
            : UpdateCoordinatedBatchRawAsync(generation, token, batchId, layout, index, attempt, result, ct, stage, reason);

    internal async Task<CoordinatedBatchSnapshot> UpdateCoordinatedBatchRawAsync(int generation, string token,
        string batchId, string layout, int index, int attempt, string result, CancellationToken ct,
        string stage = "", string reason = "", bool restartEligible = false, string? restartProof = null,
        string? restartEvidence = null)
    {
        if (!IsControlRoomReady) throw new ControlChannelUnavailableException("控制房间业务身份暂不可用");
        var response = await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.ControlBatchUpdate,
            new { generation, token, batchId, layout, index, attempt, result, stage, reason,
                restartEligible, restartProof, restartEvidence }, ct: ct);
        return response.DeserializePayload<CoordinatedBatchSnapshot>()
            ?? throw new InvalidOperationException("全队批次响应为空");
    }

    public async Task<CoordinatedBatchSnapshot> BeginCoordinatedBatchAsync(string requestId,
        IReadOnlyList<string> targetUids, DateTimeOffset expiresAtUtc, CancellationToken ct = default,
        bool useCompletionActions = false, string quickCommandKey = "",
        IReadOnlyDictionary<string, CoordinatedCompletionAction>? confirmedCompletionActions = null)
    {
        if (!SupportsCoordinatedStart) throw new InvalidOperationException("服务端不支持统一开锄，请更新配套服务端（未启动任务）");
        if (useCompletionActions && !SupportsCompletionChoice)
            throw new Gateway.GatewayErrorException("hoeing_completion_choice_capability_required", "服务端尚不支持一键锄地后动作选项，未发送任务");
        if (quickCommandKey.Length > 0 && !SupportsQuickCommandCompletion)
            throw new Gateway.GatewayErrorException("hoeing_quick_command_completion_capability_required", "服务端尚不支持快捷指令锄地后动作选项，未发送任务");
        var response = await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.ControlBatchBegin,
            new { requestId, targetUids, expiresAtUtc, useCompletionActions, quickCommandKey,
                confirmedCompletionActions = useCompletionActions ? confirmedCompletionActions : null }, ct: ct);
        return response.DeserializePayload<CoordinatedBatchSnapshot>()
            ?? throw new InvalidOperationException("服务端未返回联机批次身份");
    }

    public async Task<CoordinatedBatchSnapshot?> GetCurrentCoordinatedBatchAsync(CancellationToken ct = default)
    {
        if (!SupportsCoordinatedStart) return null;
        var response = await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.ControlBatchCurrent, new { }, ct: ct);
        return response.DeserializePayload<CoordinatedBatchSnapshot>();
    }

    public async Task<CoordinatedBatchSnapshot> CancelCoordinatedBeginAsync(
        string requestId, string batchId, int generation, CancellationToken ct = default)
    {
        if (!IsControlRoomReady) throw new ControlChannelUnavailableException("控制房间业务身份暂不可用");
        var response = await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.ControlBatchCancelBegin,
            new { requestId, batchId, generation }, ct: ct);
        return response.DeserializePayload<CoordinatedBatchSnapshot>()
            ?? throw new InvalidOperationException("原开始请求撤销响应为空");
    }

    public async Task<CoordinatedBatchResetResult> ResetCoordinatedBatchAsync(
        string resetId, IReadOnlyList<string> targetUids, int? expectedGeneration = null,
        string? expectedBatchId = null, CancellationToken ct = default, bool onlineAfterReset = false)
    {
        if (_gateway?.IsConnected != true) throw new InvalidOperationException("控制房间连接不可用");
        var response = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlBatchReset,
            new { resetId, targetUids, expectedGeneration, expectedBatchId, onlineAfterReset }, ct: ct);
        return response.DeserializePayload<CoordinatedBatchResetResult>()
            ?? throw new InvalidOperationException("重置状态响应为空");
    }

    public async Task SendRemoteCommandAsync(RemoteCommand command)
    {
        var memberSwitch = command.Params?.ContainsKey(TaskPolicySyncService.MemberRoomSwitchField) == true;
        if (_gateway == null || _retired || _awaitingRoomSwitchCommit || memberSwitch && !IsControlRoomReady
            || !string.IsNullOrEmpty(command.RoomCode) && command.RoomCode != _roomCode)
        {
            if (memberSwitch) throw new ControlChannelUnavailableException("成员切房通道不可用");
            if (command.Cmd == "reset_state") throw new ControlChannelUnavailableException("重置目标房间连接不可用");
            return;
        }
        command.RoomCode = _roomCode;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlSendCommand, new { command });
        }
        catch (Exception ex)
        {
            // 重置调用方会核对投递和执行结果，不能吞掉明确的发送失败。
            if (command.Cmd == "reset_state" || memberSwitch) throw;
            // 其余调用方多在 async void 事件处理器里，仅记日志。
            OnLog?.Invoke($"[探针助手] SendRemoteCommand({command.Cmd}) 调用失败: " + ex.Message);
        }
    }

    public async Task<CoordinatedBatchSnapshot> ConfirmCoordinatedResetCleanedAsync(
        string resetId, string batchId, CancellationToken ct = default)
    {
        if (!SupportsCoordinatedStart) throw new InvalidOperationException("服务端不支持统一批次清理确认");
        var response = await _gateway!.InvokeCommandAsync(GatewayProtocol.Names.ControlBatchResetCleaned,
            new { resetId, batchId }, ct: ct);
        return response.DeserializePayload<CoordinatedBatchSnapshot>()
            ?? throw new InvalidOperationException("服务端未确认批次重置清理");
    }

    /// <summary>远程中心要求发送错误可见；旧命令仍使用原有尽力发送语义。</summary>
    public async Task SendRemoteCenterCommandAsync(RemoteCommand command, CancellationToken cancellationToken = default)
    {
        if (command.Cmd is not (RemoteCenterProtocol.RequestCommand or RemoteCenterProtocol.ReplyCommand))
            throw new ArgumentException("不是远程中心命令", nameof(command));
        if (_gateway == null || !IsConnected || _retired || _awaitingRoomSwitchCommit
            || !string.IsNullOrEmpty(command.RoomCode) && command.RoomCode != _roomCode)
            throw new InvalidOperationException("控制房间未连接或命令所属房间已变化");
        cancellationToken.ThrowIfCancellationRequested();
        command.RoomCode = _roomCode;
        await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlSendCommand, new { command }, ct: cancellationToken);
    }

    /// <summary>
    /// 上报远端任务下发结果回执（目标机 → 服务端 → 发起方回投）。
    /// 服务端无此消息名（旧服务端）时首次 GatewayErrorException 后停重试（同 _screenshotUnsupported 模式），
    /// 静默降级为"只回 ack 不回执"；断线等异常仅记日志不 throw（调用方在 async void 事件处理器里）。
    /// </summary>
    public async Task ReportCommandResultAsync(RemoteCommandResult result)
    {
        if (_commandResultUnsupported) return;
        if (_gateway == null) return;
        result.RoomCode = _roomCode;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlReportCommandResult, new { result });
        }
        catch (GatewayErrorException ex)
        {
            _commandResultUnsupported = true;
            OnLog?.Invoke($"ReportCommandResult 被服务端拒绝（疑似旧服务端不支持回执转发），本次连接内停止上报: {ex.Message}");
        }
        catch (Exception ex)
        {
            // 回执是尽力而为通道：失败仅记日志，绝不影响命令执行主流程
            OnLog?.Invoke($"[探针助手] ReportCommandResult({result.Cmd}) 调用失败: " + ex.Message);
        }
    }

    public async Task ConfirmAllReadyAsync(int generation)
    {
        if (_gateway == null) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlConfirmAllReady, new { generation });
        }
        catch (Exception ex)
        {
            OnLog?.Invoke("[探针助手] ConfirmAllReady 调用失败: " + ex.Message);
        }
    }

    public async Task ReportControlStatusAsync(ControlStatus status)
    {
        if (_gateway == null) return;
        if (!_gateway.IsConnected)
        {
            return; // 连接未就绪时静默跳过，避免连接断开瞬间大量并发调用被取消产生"状态上报失败"日志风暴
        }
        try
        {
            status.RoomCode = _roomCode;
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlReportStatus, new { status });
        }
        catch (Exception ex)
        {
            // 连接断开时 InvokeAsync 会抛异常（TaskCanceledException / InvalidOperationException），
            // 仅记一条日志不再 throw；调用方 ReportStatusAsync 已有 catch 兜底，但门控+不 throw 可避免日志风暴。
            OnLog?.Invoke($"[房间状态] 本机向控制房间上报状态时未获确认；其他成员看到的状态可能尚未更新：{ex.Message}");
        }
    }

    internal bool SupportsChuanSan => _gateway?.ServerCapabilities.Contains(Mistletoe.Shared.ChuanSanPlan.Capability, StringComparer.Ordinal) == true;

    internal async Task<Mistletoe.Shared.ChuanSanReply?> SyncChuanSanAsync(Mistletoe.Shared.ChuanSanRequest request, CancellationToken ct)
    {
        if (!SupportsChuanSan || _gateway is not { IsConnected: true } gateway || !IsControlRoomReady || request.RoomCode != _roomCode)
            return null;
        var context = DesktopControlContext;
        var reply = await gateway.InvokeCommandAsync("control.chuansan.sync", new { request }, ct: ct);
        return ReferenceEquals(gateway, _gateway) && context == DesktopControlContext && IsControlRoomReady
            ? reply.DeserializePayload<Mistletoe.Shared.ChuanSanReply>() : null;
    }

    internal bool SupportsPot => _gateway?.ServerCapabilities.Contains("pot.v1", StringComparer.Ordinal) == true;

    internal async Task<Mistletoe.Shared.PotSyncReply?> SyncPotAsync(Mistletoe.Shared.PotSyncRequest request,
        CancellationToken ct)
    {
        if (!SupportsPot || _gateway is not { IsConnected: true } gateway || !IsControlRoomReady
            || _awaitingRoomSwitchCommit || request.RoomCode != _roomCode) return null;
        var context = DesktopControlContext;
        var reply = await gateway.InvokeCommandAsync("control.pot.sync", new { request }, ct: ct);
        return context == DesktopControlContext && request.RoomCode == _roomCode && IsControlRoomReady
            ? reply.DeserializePayload<Mistletoe.Shared.PotSyncReply>() : null;
    }

    private bool _artifactsPurchaseUnsupported;

    internal async Task<Mistletoe.Shared.PurchaseSyncReply?> SyncArtifactsPurchaseAsync(Mistletoe.Shared.PurchaseSyncRequest request,
        CancellationToken ct = default)
    {
        if (_artifactsPurchaseUnsupported || _gateway is not { IsConnected: true } gateway || !IsControlRoomReady || request.RoomCode != _roomCode)
            return null;
        try
        {
            var context = DesktopControlContext;
            var reply = await gateway.InvokeCommandAsync("control.artifactsPurchase.sync", new { request }, ct: ct);
            return ReferenceEquals(gateway, _gateway) && IsControlRoomReady && context == DesktopControlContext
                && request.RoomCode == _roomCode ? reply.DeserializePayload<Mistletoe.Shared.PurchaseSyncReply>() : null;
        }
        catch (GatewayErrorException ex) when (ex.Code == "unsupported_operation")
        {
            // 旧服务端上的普通锄地仍然照常；团购会由其原报名前置返回待重试。
            _artifactsPurchaseUnsupported = true;
            return null;
        }
    }

    private bool _holderLaunchUnsupported;

    internal async Task<Mistletoe.Shared.HolderLaunchRoomReply> ManageHolderLaunchAsync(Mistletoe.Shared.HolderLaunchRoomRequest request,
        CancellationToken ct)
    {
        if (_holderLaunchUnsupported) return new(Message: "当前服务器不支持小号启动；可继续手动打开小号助手。", Accepted: false);
        if (_gateway is not { IsConnected: true } gateway || !IsControlRoomReady || request.RoomCode != _roomCode)
            return new(Message: "请先连接目标房间。", Accepted: false);
        try
        {
            var reply = await gateway.InvokeCommandAsync("control.holderLaunch", new { request }, ct: ct);
            return reply.DeserializePayload<Mistletoe.Shared.HolderLaunchRoomReply>()
                ?? new(Message: "服务器未确认小号启动请求。", Accepted: false);
        }
        catch (GatewayErrorException ex) when (ex.Code == "unsupported_operation")
        {
            _holderLaunchUnsupported = true;
            return new(Message: "当前服务器不支持小号启动；可继续手动打开小号助手。", Accepted: false);
        }
    }

    internal async Task<Mistletoe.Shared.PurchaseManualReply?> RequestManualArtifactsPurchaseAsync(Mistletoe.Shared.PurchaseManualRequest request,
        CancellationToken ct = default)
    {
        if (_gateway is not { IsConnected: true } gateway || !IsControlRoomReady || request.RoomCode != _roomCode) return null;
        var reply = await gateway.InvokeCommandAsync("control.artifactsPurchase.manual", new { request }, ct: ct);
        return reply.DeserializePayload<Mistletoe.Shared.PurchaseManualReply>();
    }

    internal async Task<Mistletoe.Shared.PurchaseManualReply?> RequestConfirmedArtifactsPurchaseAsync(
        Mistletoe.Shared.PurchaseManualRequest request, IReadOnlyList<Mistletoe.Shared.ConfirmedRoomExecutor> targets, CancellationToken ct)
    {
        if (_gateway is not { IsConnected: true } gateway || !IsControlRoomReady || request.RoomCode != _roomCode) return null;
        var reply = await gateway.InvokeCommandAsync("control.artifactsPurchase.manualConfirmed", new { request, targets }, ct: ct);
        return reply.DeserializePayload<Mistletoe.Shared.PurchaseManualReply>();
    }

    /// <summary>上报上线事件（带 generation 代序号，供服务端状态机边沿检测）。
    /// 返回 false = 事件未送达服务端（网关未就绪/未连接/调用失败），调用方据此挂起待补报——
    /// 此前静默丢弃是"命令上线偶发不上线"的根因之一（失败后客户端已自认已上线，不再重试）。</summary>
    public async Task<bool> ReportOnlineEventAsync(int generation, bool isOnlineReady, Func<bool>? stillCurrent = null,
        Func<bool>? beforeWriting = null, long? intentTimestamp = null, CancellationToken ct = default)
    {
        var gateway = _gateway;
        var room = _roomCode;
        var connectionId = gateway?.ConnectionId;
        if (gateway == null || connectionId == null || stillCurrent?.Invoke() == false) return false;
        if (!gateway.IsConnected)
        {
            OnLog?.Invoke($"ReportOnlineEventAsync 跳过: 连接未就绪（State={_gateway.ConnectionState?.ToString() ?? "null"}）");
            return false;
        }
        try
        {
            if (PrepareArtifactsPurchaseOnline is { } prepare && !await prepare(this, generation, isOnlineReady, ct))
                return false;
            ct.ThrowIfCancellationRequested();
            // 预登记期间可能收到人工停止或切房；只在原请求和连接仍有效时发送。
            if (stillCurrent?.Invoke() == false || !ReferenceEquals(gateway, _gateway)
                || connectionId != gateway.ConnectionId || room != _roomCode || beforeWriting?.Invoke() == false) return false;
            if (stillCurrent?.Invoke() == false || !ReferenceEquals(gateway, _gateway)
                || connectionId != gateway.ConnectionId || room != _roomCode) return false;
            var age = intentTimestamp is > 0 && intentTimestamp <= System.Diagnostics.Stopwatch.GetTimestamp()
                ? (long?)System.Diagnostics.Stopwatch.GetElapsedTime(intentTimestamp.Value).TotalMilliseconds : null;
            var reply = await gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlReportOnlineEvent,
                new { roomCode = room, generation, isOnlineReady, expectedConnectionId = connectionId,
                    recoverableIntent = beforeWriting != null, intentAgeMilliseconds = age }, ct: ct);
            return reply.Payload?["success"]?.GetValue<bool>() ?? reply.Payload?["ack"]?.GetValue<bool>() == true;
        }
        catch (Exception ex)
        {
            // 连接断开时 InvokeAsync 会抛异常（TaskCanceledException / InvalidOperationException），
            // 此处仅记日志不再 throw，避免上游调用方（如 ReportStatusAsync）连锁打印大量"状态上报失败"日志形成风暴。
            // 断线状态已由 Closed 事件同步 IsConnected=false，调用方也可通过 IsConnected 自行判断。
            OnLog?.Invoke($"ReportOnlineEventAsync 调用失败: {ex.Message}");
            return false;
        }
    }

    internal async Task WithdrawRoomChainOnlineAsync(string originalContext, int generation, CancellationToken ct)
    {
        var gateway = _gateway;
        var connectionId = gateway?.ConnectionId;
        if (gateway is null || connectionId is null || !IsControlRoomReady || originalContext != DesktopControlContext) return;
        if (PrepareArtifactsPurchaseOnline is { } prepare)
            await prepare(this, generation, false, ct);
        var reply = await gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlReportOnlineEvent,
            new { roomCode = _roomCode, generation, isOnlineReady = false, expectedConnectionId = connectionId }, ct: ct);
        if (originalContext != DesktopControlContext || reply.Payload?["success"]?.GetValue<bool>() != true)
            throw new ControlChannelUnavailableException("未确认原房间本代上线撤回");
    }

    internal async Task<bool> ReportRoomChainOnlineAsync(int generation, CancellationToken ct, Action? beforeWriting = null,
        Func<CancellationToken, Task<bool>>? prepareDirect = null)
    {
        var gateway = _gateway;
        if (gateway is null || !IsControlRoomReady || _awaitingRoomSwitchCommit)
            throw new ControlChannelUnavailableException("目标房间尚未就绪");
        var epoch = DesktopControlEpoch;
        var room = _roomCode;
        var connectionId = gateway.ConnectionId ?? throw new ControlChannelUnavailableException("目标房间连接身份未知");
        void RequireOriginalConnection()
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(gateway, _gateway) || connectionId != gateway.ConnectionId || epoch != DesktopControlEpoch || _roomCode != room
                || !IsControlRoomReady || _awaitingRoomSwitchCommit)
                throw new ControlChannelUnavailableException("原目标房间连接已变化，不能核对上线登记");
        }

        using var send = CancellationTokenSource.CreateLinkedTokenSource(ct);
        send.CancelAfter(TimeSpan.FromSeconds(8));
        if (prepareDirect != null)
            await PrepareDirectOnlineWriteAsync(RequireOriginalConnection, prepareDirect, beforeWriting, ct, send.Token);
        try
        {
            if (prepareDirect == null && PrepareArtifactsPurchaseOnline is { } prepare && !await prepare(this, generation, true, send.Token))
                return false;
            RequireOriginalConnection();
            var reply = await gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlReportOnlineEvent,
                new { roomCode = room, generation, isOnlineReady = true, expectedConnectionId = connectionId }, ct: send.Token);
            RequireOriginalConnection();
            if (reply.Payload?["success"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<bool>(out var accepted))
            {
                if (!accepted) OnLog?.Invoke($"[联机上线] 服务端拒绝目标房间的上线登记（房间={room}，登记号={generation}）：{HoeingLogText.Reason(reply.Payload?["reason"]?.ToString(), diagnostic: true)}");
                return accepted;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (TimeoutException or OperationCanceledException
            or System.IO.IOException or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException
            or InvalidOperationException or Microsoft.AspNetCore.SignalR.HubException))
        {
            // The write may have succeeded. Never resend: the following query cannot create a new intent.
            OnLog?.Invoke($"[联机上线] 未取得可核实的目标房登记回执，未重发上线请求（房间={room}，登记号={generation}）：{ex.Message}");
        }
        RequireOriginalConnection();
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(4));
        var receipt = await gateway.QueryAsync(GatewayProtocol.Names.ControlOnlineReceipt,
            new { roomCode = room, generation }, ct: lookup.Token);
        RequireOriginalConnection();
        if (receipt.Payload?["accepted"] is System.Text.Json.Nodes.JsonValue proof && proof.TryGetValue<bool>(out var recorded) && recorded)
        {
            OnLog?.Invoke($"已按原连接核对房间 {room} 的上线登记（generation={generation}），未重复发送");
            return true;
        }
        throw new ControlChannelUnavailableException("未查到原连接本代上线登记回执，未重发上线命令");
    }

    internal static async Task PrepareDirectOnlineWriteAsync(Action requireOriginalConnection,
        Func<CancellationToken, Task<bool>> prepare, Action? beforeWriting, CancellationToken ct, CancellationToken sendToken)
    {
        try
        {
            requireOriginalConnection();
            if (!await prepare(sendToken))
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "目标房间暂未确认，尚未发送原上线");
            requireOriginalConnection();
            sendToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (TimeoutException
            or OperationCanceledException or System.IO.IOException or System.Net.Http.HttpRequestException))
        {
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, ex.Message);
        }
        // 预校验只读团购事实。这里才进入带原连接身份的第一个上线写入。
        beforeWriting?.Invoke();
    }

    /// <summary>清除指定成员的 OnlineHistory（已联机记录），由本人或房主调用。</summary>
    public async Task ClearOnlineHistoryAsync(string targetUid)
    {
        if (_gateway == null)
        {
            OnLog?.Invoke("[清除记录] 清除失败: SignalR 未连接（_connection == null）");
            return;
        }
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ControlClearOnlineHistory, new { targetUid });
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"[清除记录] ClearOnlineHistoryAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>上报本机桌面截图帧（旧版广播路径，保留兼容；新代码按需取图请用 ReportMemberScreenshotExAsync）。
    /// 未连接/未入房时静默跳过；服务端无此消息名时首次 GatewayErrorException 后停重试（不反复刷失败日志）。</summary>
    public async Task ReportMemberScreenshotAsync(string jpegBase64, int width, int height, DateTime capturedAt)
    {
        if (_screenshotUnsupported) return;
        if (_gateway == null) return;
        if (!_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ScreenshotReport,
                new { roomCode = _roomCode, uid = _playerUid, jpegBase64, width, height, capturedAt });
        }
        catch (GatewayErrorException ex)
        {
            // GatewayErrorException = 服务端明确拒绝（无此消息名/参数错误）——标记后不再重试，新连接时重置
            // （对齐旧协议 catch (HubException) 语义位置）
            _screenshotUnsupported = true;
            OnLog?.Invoke($"ReportMemberScreenshot 被服务端拒绝（疑似旧服务端不支持截图汇聚），本次连接内停止上报: {ex.Message}");
        }
        catch (Exception ex)
        {
            // 上报失败（断线等）仅记日志，截图汇聚是尽力而为的辅助通道
            OnLog?.Invoke($"ReportMemberScreenshotAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>请求目标成员的一帧桌面截图（截图按需取图·观看端）。未连接/未入房时静默跳过；
    /// 服务端无此消息名时首次 GatewayErrorException 后停重试（同 _screenshotUnsupported 模式）。</summary>
    public async Task RequestMemberScreenshotAsync(string targetUid, string requestId)
    {
        if (_screenshotRequestUnsupported) return;
        if (_gateway == null) return;
        if (!_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ScreenshotRequest,
                new { roomCode = _roomCode, targetUid, requestId });
        }
        catch (GatewayErrorException ex)
        {
            _screenshotRequestUnsupported = true;
            OnLog?.Invoke($"RequestMemberScreenshot 被服务端拒绝（疑似旧服务端不支持按需取图），本次连接内停止请求: {ex.Message}");
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"RequestMemberScreenshotAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>应答成员的截图请求，带 requestId 上报一帧（截图按需取图·被查看端），服务端按映射单播回请求方。
    /// 未连接/未入房时静默跳过；服务端无此消息名时首次 GatewayErrorException 后停重试（复用 _screenshotRequestUnsupported 标记）。</summary>
    public async Task ReportMemberScreenshotExAsync(string jpegBase64, int width, int height, DateTime capturedAt, string requestId,
        DesktopCaptureGeometry? geometry = null, bool controlAllowed = false)
    {
        if (_screenshotRequestUnsupported) return;
        if (_gateway == null) return;
        if (!_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.ScreenshotReportEx,
                new { roomCode = _roomCode, uid = _playerUid, jpegBase64, width, height, capturedAt, requestId, geometry, controlAllowed });
        }
        catch (GatewayErrorException ex)
        {
            _screenshotRequestUnsupported = true;
            OnLog?.Invoke($"ReportMemberScreenshotEx 被服务端拒绝（疑似旧服务端不支持按需取图），本次连接内停止应答: {ex.Message}");
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"ReportMemberScreenshotExAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>仅由当前连接的即时事件通道调用，不经过嘟嘟可的日志/文件请求队列。</summary>
    internal void DispatchDesktopControlEvent(GatewayEnvelope env)
    {
        if (!DesktopControlReady || env.Type != "event" || env.RoomCode != DesktopControlRoomCode) return;
        switch (env.Name)
        {
            case "desktop.control.requested":
                var request = env.DeserializePayload<DesktopControlRequest>();
                if (request != null && request.RoomCode == DesktopControlRoomCode
                    && request.Command != null && request.Command.TargetUid == DesktopControlUid)
                    OnDesktopControlRequested?.Invoke(request);
                break;
            case "desktop.control.result":
                var result = env.DeserializePayload<DesktopControlResult>();
                if (result != null) OnDesktopControlResult?.Invoke(result);
                break;
            case "desktop.control.presence.requested":
                var presence = env.DeserializePayload<DesktopControlPresenceRequest>();
                if (presence != null && presence.RoomCode == DesktopControlRoomCode && presence.TargetUid == DesktopControlUid)
                    OnDesktopControlPresenceRequested?.Invoke(presence);
                break;
            case "desktop.control.presence.result":
                var presenceResult = env.DeserializePayload<DesktopControlPresenceResult>();
                if (presenceResult != null) OnDesktopControlPresenceResult?.Invoke(presenceResult);
                break;
            case "desktop.control.cancelled":
                var requestId = env.GetString("requestId");
                if (Guid.TryParseExact(requestId, "N", out _)) OnDesktopControlCancelled?.Invoke(requestId);
                break;
        }
    }

    public virtual Task RequestDesktopControlPresenceAsync(DesktopControlPresenceRequest presence, CancellationToken cancellationToken = default)
        => SendDesktopControlAsync("desktop.control.presence", new { roomCode = DesktopControlRoomCode, presence }, cancellationToken);

    public virtual Task ReportDesktopControlPresenceAsync(DesktopControlPresenceResult result, CancellationToken cancellationToken = default)
        => SendDesktopControlAsync("desktop.control.presenceResult", new { roomCode = DesktopControlRoomCode, result }, cancellationToken);

    public virtual Task RequestDesktopControlAsync(DesktopControlCommand command, CancellationToken cancellationToken = default)
        => SendDesktopControlAsync("desktop.control.request", new { roomCode = DesktopControlRoomCode, command }, cancellationToken);

    public virtual Task ReportDesktopControlAsync(DesktopControlResult result, CancellationToken cancellationToken = default)
        => SendDesktopControlAsync("desktop.control.respond", new { roomCode = DesktopControlRoomCode, result }, cancellationToken);

    public virtual Task CancelDesktopControlAsync(string sessionId, string targetUid, string controlId, string? requestId = null, CancellationToken cancellationToken = default)
        => SendDesktopControlAsync("desktop.control.cancel", new { roomCode = DesktopControlRoomCode, sessionId, targetUid, controlId, requestId }, cancellationToken);

    private async Task SendDesktopControlAsync(string operation, object payload, CancellationToken cancellationToken)
    {
        var gateway = _gateway;
        var epoch = DesktopControlEpoch;
        var roomCode = DesktopControlRoomCode;
        if (gateway == null || !DesktopControlReady) throw new InvalidOperationException("控制房间尚未连接");
        await gateway.InvokeCommandAsync(operation, payload, roomCode, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(gateway, _gateway) || epoch != DesktopControlEpoch || roomCode != DesktopControlRoomCode)
            throw new InvalidOperationException("控制连接已变化，操作结果未确认");
        // 此处只有 accepted ACK；执行成功仅由 desktop.control.result 确认。
    }

    /// <summary>上报本机实时日志批（房间日志汇聚）。未连接/未入房时静默跳过；
    /// 服务端无此消息名时首次 GatewayErrorException 后停重试（同 _screenshotUnsupported 模式）。
    /// infoOnly：发送端开启了省流（仅 INF+），随批带给观看端做状态提示。</summary>
    public async Task ReportMemberLogBatchAsync(List<string> lines, bool infoOnly)
    {
        if (_logUnsupported) return;
        if (_gateway == null) return;
        if (!_gateway.IsConnected) return;
        if (lines.Count == 0) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.LogReportBatch,
                new { roomCode = _roomCode, uid = _playerUid, senderName = _playerName, lines, infoOnly });
        }
        catch (GatewayErrorException ex)
        {
            _logUnsupported = true;
            OnLog?.Invoke($"ReportMemberLogBatch 被服务端拒绝（疑似旧服务端不支持日志汇聚），本次连接内停止上报: {ex.Message}");
        }
        catch (Exception ex)
        {
            // 尽力而为通道：断线等失败仅记日志
            OnLog?.Invoke($"ReportMemberLogBatchAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>订阅某成员的实时日志流（观众驱动）。未连接静默跳过；服务端拒绝后停重试。</summary>
    public async Task SubscribeMemberLogAsync(string targetUid)
    {
        if (_logSubscribeUnsupported) return;
        if (_gateway == null || !_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.LogSubscribe,
                new { roomCode = _roomCode, targetUid });
        }
        catch (GatewayErrorException ex)
        {
            _logSubscribeUnsupported = true;
            OnLog?.Invoke($"SubscribeMemberLog 被服务端拒绝（疑似旧服务端不支持按需订阅），本次连接内停止尝试: {ex.Message}");
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"SubscribeMemberLogAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>退订某成员的实时日志流。未连接/服务端不支持时静默跳过（服务端断线清理兜底）。</summary>
    public async Task UnsubscribeMemberLogAsync(string targetUid)
    {
        if (_logSubscribeUnsupported) return;
        if (_gateway == null || !_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.LogUnsubscribe,
                new { roomCode = _roomCode, targetUid });
        }
        catch (GatewayErrorException)
        {
            _logSubscribeUnsupported = true; // 不需要再尝试退订
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"UnsubscribeMemberLogAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>请求目标成员的日志文件列表（远程日志下载·观众端）。requestId 由调用方生成（Guid.N），应答按它认领。
    /// 服务端无此消息名时首次 GatewayErrorException 后停重试（同 _screenshotUnsupported 模式）。</summary>
    public async Task RequestMemberLogFilesAsync(string targetUid, string requestId)
    {
        if (_logFileUnsupported) return;
        if (_gateway == null || !_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.LogRequestFiles,
                new { roomCode = _roomCode, targetUid, requestId });
        }
        catch (GatewayErrorException ex)
        {
            _logFileUnsupported = true;
            OnLog?.Invoke($"RequestMemberLogFiles 被服务端拒绝（疑似旧服务端不支持远程日志下载），本次连接内停止尝试: {ex.Message}");
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"RequestMemberLogFilesAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>应答日志文件列表（被下载端）。未连接静默跳过。</summary>
    public async Task ReportDodocoAsync(string requestId, string status, string? errorCode, string message, object? data)
    {
        if (_gateway?.IsConnected != true) throw new InvalidOperationException("控制房间未连接");
        await _gateway.InvokeCommandAsync("dodoco.respond", new { roomCode = _roomCode, requestId, status, errorCode, message, data });
    }

    /// <summary>回复网页的槲寄生请求；断线时抛出，由网页侧超时提示结果未确认。</summary>
    public async Task ReportMistletoeAsync(string requestId, object reply)
    {
        if (_gateway?.IsConnected != true) throw new InvalidOperationException("控制房间未连接");
        await _gateway.InvokeCommandAsync("mistletoe.respond", new { roomCode = _roomCode, requestId, reply });
    }

    public async Task ReportMemberLogFilesAsync(string requestId, List<MemberLogFileDescriptor> files)
    {
        if (_logFileUnsupported) return;
        if (_gateway == null || !_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.LogReportFiles,
                new { roomCode = _roomCode, uid = _playerUid, requestId, files });
        }
        catch (GatewayErrorException)
        {
            _logFileUnsupported = true;
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"ReportMemberLogFilesAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>请求下载目标成员的某个日志文件（观众端）。fileName 白名单由服务端与目标端双重校验。</summary>
    public async Task RequestMemberLogDownloadAsync(string targetUid, string requestId, string fileName)
    {
        if (_logFileUnsupported) return;
        if (_gateway == null || !_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.LogRequestDownload,
                new { roomCode = _roomCode, targetUid, requestId, fileName });
        }
        catch (GatewayErrorException ex)
        {
            _logFileUnsupported = true;
            OnLog?.Invoke($"RequestMemberLogDownload 被服务端拒绝（疑似旧服务端不支持远程日志下载），本次连接内停止尝试: {ex.Message}");
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"RequestMemberLogDownloadAsync 调用失败: {ex.Message}");
        }
    }

    /// <summary>分块上行日志文件（被下载端，gzip+base64）。未连接静默跳过（观众端超时兜底）。</summary>
    public async Task ReportMemberLogChunkAsync(string requestId, int seq, int totalChunks,
        string chunkBase64, string fileName, bool done)
    {
        if (_logFileUnsupported) return;
        if (_gateway == null || !_gateway.IsConnected) return;
        try
        {
            await _gateway.InvokeCommandAsync(GatewayProtocol.Names.LogReportChunk,
                new { roomCode = _roomCode, uid = _playerUid, requestId, seq, totalChunks, chunkBase64, fileName, done });
        }
        catch (GatewayErrorException)
        {
            _logFileUnsupported = true;
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"ReportMemberLogChunkAsync 调用失败: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        RetireForReplacement();
        // 连接对象 Dispose 时一并停掉自愈/入房重试定时器，避免对已释放连接 StartAsync/入房
        StopSelfHeal();
        StopRejoinRetry();
        var gateway = _gateway;
        _gateway = null;
        if (gateway != null)
        {
            await gateway.DisposeAsync();
        }
    }
}
