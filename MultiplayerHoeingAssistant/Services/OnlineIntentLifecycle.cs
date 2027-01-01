using System.IO;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>[P1] 上线意图状态：Idle 未上线 / Armed 已布防待全员就绪 / Executing AllReady 批次执行中。</summary>
public enum OnlineIntentState
{
    Idle,
    Armed,
    Executing,
}

/// <summary>[P1] 边沿上线意图处理结果（ApplyEdge 返回值）。</summary>
public enum OnlineEdgeResult
{
    /// <summary>无边沿（gen ≤ 本会话高水位，含 BGI 重启归零期间的快照）。</summary>
    NoEdge,
    /// <summary>边沿存在但判定为历史残留/非新鲜触发，只同步基线不上线。</summary>
    BaselineSyncedOnly,
    /// <summary>60s 防抖窗内的重复边沿，只同步基线不上报。</summary>
    Debounced,
    /// <summary>意图被接受（已置 Armed），调用方应上报 generation。</summary>
    Accepted,
}

/// <summary>
/// [P1] 上线意图生命周期状态机：收编原散落在 MainViewModel 的 9 个状态字段
/// （_isOnlineReady/_onlineMode/_localOnlineGeneration/_genLock/_lastOnlineGeneration/
/// _lastProcessedAllReadyGeneration/_lastReportedOnlineGen/_lastOnlineEventReportedAtUtc/
/// _pendingOnlineReportGen/_onlineBaselineInitialized/_manuallyClearedOnline + generation 持久化）
/// 的全部读写。全部方法内部加锁（_gate）；状态跃迁经注入的日志回调打日志。
/// 事故背景：字段散落 12 处直接赋值点，异常路径漏改导致残留状态劫持后续行为（幻影上线循环、幻影开锄）。
/// 注意：网络 IO（SignalR 上报）不进状态机，由 MainViewModel 依据返回值/事件自行发起。
/// 日志回调（AddLog 内部走 Dispatcher.Invoke）一律在锁外触发，避免持锁等 UI 线程造成死锁。
/// </summary>
public sealed class OnlineIntentLifecycle
{
    /// <summary>Only the currently armed/executing orchestration intent, never a historical generation lookup.</summary>
    internal sealed record OrchestrationOrigin(string IntentId, int Generation, string ControlContext);
    internal sealed record ConfirmedRoomRegistration(string Uid, string BgiPath, string ControlContext, bool AllowBgiRestart);
    internal sealed record RoomChainOrigin(string RoomIdentity, BgiEpoch Epoch, long StopVersion,
        Func<CancellationToken, Task> Verify, CancellationToken Lifetime)
    {
        internal long? TailStopGeneration { get; init; }
        internal (DateTime ReceivedAt, long Timestamp)? OrdinarySwitch { get; init; }
        // A confirmed registration outlives transient transport sessions, not explicit cancellation.
        internal volatile ConfirmedRoomRegistration? Registration;
        internal ConfirmedRoomRegistration? PendingRegistration;
        internal volatile bool RegistrationInFlight;
    }
    private RoomChainOrigin? _roomChainOrigin;
    internal RoomChainOrigin? GetRoomChainOrigin(int generation)
    {
        lock (_gate) return _armedIntentGeneration == generation ? _roomChainOrigin : null;
    }
    private OrchestrationOrigin? _orchestrationOrigin;
    internal OrchestrationOrigin? CurrentOrchestrationOrigin
    {
        get { lock (_gate) return _orchestrationOrigin; }
    }
    private readonly object _gate = new();
    private readonly Action<string> _log;
    private OrdinaryPendingOnlineStore? _ordinaryStore;
    private OrdinaryPendingOnlineIntent? _ordinaryPending;
    private readonly HashSet<string> _withdrawnOrdinaryIds = new(StringComparer.Ordinal);
    private bool _ordinarySaved;
    private bool _ordinaryReadFailed;
    private bool _ordinaryRestored;

    internal bool IsOrdinaryRestored(OrdinaryPendingOnlineIntent expected)
    {
        lock (_gate) return _ordinaryRestored && _ordinaryPending?.Id == expected.Id;
    }

    internal void FlushOrdinaryRecord()
    {
        lock (_gate) PersistOrdinaryLocked();
    }

    // Initialize only after the current desktop execution directory, room, UID and
    // client instance are known; merely reading a record never arms or reports it.
    internal void LoadOrdinaryPending(OrdinaryPendingOnlineStore store, string? target, string bgiDirectory)
    {
        lock (_gate)
        {
            _ordinaryStore = store;
            try
            {
                var saved = _ordinaryPending = store.Load();
                _ordinaryReadFailed = false;
                _ordinarySaved = true;
                _ordinaryRestored = saved is { Closed: false };
                if (saved == null) return;
                _localOnlineGeneration = Math.Max(_localOnlineGeneration, saved.Generation);
                if (string.Equals(saved.Origin.BgiDirectory, bgiDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    _highestSeenOnlineGeneration = Math.Max(_highestSeenOnlineGeneration, saved.RawHighWater);
                    if (saved.RawHighWater is > 0 and < int.MaxValue && _lastOnlineGeneration < saved.RawHighWater)
                        _lastOnlineGeneration = saved.RawHighWater;
                }
                if (!saved.Closed && (target != saved.Origin.Target
                    || !string.Equals(saved.Origin.BgiDirectory, bgiDirectory, StringComparison.OrdinalIgnoreCase)))
                    CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            {
                _ordinaryReadFailed = true;
                LogOrdinaryStorageError("原普通上线记录暂不可读，未恢复", ex);
            }
        }
    }

    internal OrdinaryPendingOnlineIntent? ReadOrdinaryPending(int? generation = null)
    {
        lock (_gate) return _ordinaryPending is { Closed: false } pending
            && (generation is null || generation == pending.Generation) ? pending : null;
    }

    internal bool RestoreOrdinaryIntent(OrdinaryPendingOnlineIntent expected, string? acceptedBatchId = null)
    {
        string? transition = null;
        lock (_gate)
        {
            if (_ordinaryPending != expected || expected.Closed || _activeCoordinatedBatchId is not null
                || expected.BatchId != acceptedBatchId) return false;
            if (_state == OnlineIntentState.Armed) return _armedIntentGeneration == expected.Generation;
            if (_state != OnlineIntentState.Idle || !PersistOrdinaryLocked()) return false;
            _armedIntentGeneration = expected.Generation;
            _armedIntentTimestamp = expected.Origin.IntentTimestamp;
            _roomChainOrigin = null;
            _orchestrationOrigin = null;
            _lastProcessedAllReadyGeneration = 0;
            _pendingOnlineReportGen = acceptedBatchId is null ? expected.Generation : 0;
            _onlineMode = expected.Mode;
            transition = TransitionLocked(OnlineIntentState.Armed, $"接续原普通上线 generation={expected.Generation}");
        }
        if (transition != null) _log(transition);
        return true;
    }

    internal bool TryMarkOrdinaryDispatch(OrdinaryPendingOnlineIntent expected, string connection,
        string? roomInstanceId, string? serverEpoch, bool stableReceiptReplay, bool pot)
    {
        lock (_gate)
        {
            if (_state != OnlineIntentState.Armed || _armedIntentGeneration != expected.Generation
                || _ordinaryPending is not { } pending || pending.Id != expected.Id
                || !pending.CanSendOn(connection, stableReceiptReplay)
                || pending.RoomInstanceId != null && pending.RoomInstanceId != roomInstanceId) return false;
            if (pending.Origin.RoomSwitchBgiPath != null && (string.IsNullOrWhiteSpace(roomInstanceId)
                || string.IsNullOrWhiteSpace(serverEpoch) || pending.DispatchServerEpoch != null && serverEpoch != pending.DispatchServerEpoch))
                return false;
            if (pending.DispatchConnection != connection || pending.Phase == OrdinaryOnlinePhase.WaitingDispatch
                || pending.DispatchServerEpoch == null && serverEpoch != null || pending.RoomInstanceId == null && roomInstanceId != null)
            {
                var wasSaved = _ordinarySaved;
                SetOrdinaryLocked(pending with { Phase = OrdinaryOnlinePhase.DispatchPossible,
                    DispatchConnection = connection, DispatchServerEpoch = serverEpoch,
                    RoomInstanceId = roomInstanceId, Origin = pending.Origin with { Pot = pot } });
                if (PersistOrdinaryLocked()) return true;
                // The caller cannot send after this failure. Keep the prior known
                // write boundary rather than fabricating a possibly-sent record.
                _ordinaryPending = pending;
                _ordinarySaved = wasSaved;
                return false;
            }
            return PersistOrdinaryLocked();
        }
    }

    internal OrdinaryPendingOnlineIntent? BindOrdinaryBatch(OrdinaryPendingOnlineIntent expected, string batchId)
    {
        lock (_gate)
        {
            if (_ordinaryPending is not { Closed: false } pending || pending.Id != expected.Id
                || pending.Phase == OrdinaryOnlinePhase.WaitingDispatch
                || pending.BatchId != null && pending.BatchId != batchId) return null;
            if (pending.Phase != OrdinaryOnlinePhase.BatchAccepted)
                SetOrdinaryLocked(pending with { Phase = OrdinaryOnlinePhase.BatchAccepted, BatchId = batchId });
            return PersistOrdinaryLocked() ? _ordinaryPending : null;
        }
    }

    internal bool IsOrdinaryPendingCurrent(OrdinaryPendingOnlineIntent expected)
    {
        lock (_gate) return _ordinaryPending is { Closed: false } pending && pending.Id == expected.Id;
    }

    internal OrdinaryPendingOnlineIntent? ReadOrdinaryWithdrawal()
    {
        lock (_gate) return _ordinaryPending is { Phase: OrdinaryOnlinePhase.Withdrawn, DispatchConnection: not null,
            WithdrawalConfirmed: false } pending ? pending : null;
    }

    internal void NoteOrdinaryWithdrawalConfirmed(OrdinaryPendingOnlineIntent expected)
    {
        lock (_gate)
        {
            if (_ordinaryPending is not { Phase: OrdinaryOnlinePhase.Withdrawn } pending || pending.Id != expected.Id) return;
            SetOrdinaryLocked(pending with { WithdrawalConfirmed = true });
            PersistOrdinaryLocked();
        }
    }

    internal bool OrdinaryDispatchWasWithdrawn(OrdinaryPendingOnlineIntent expected)
    {
        lock (_gate) return _withdrawnOrdinaryIds.Contains(expected.Id)
            || _ordinaryPending is { Phase: OrdinaryOnlinePhase.Withdrawn } pending && pending.Id == expected.Id;
    }

    internal bool WithdrawOrdinaryPending(OrdinaryPendingOnlineIntent? expected = null, bool onlyWhileWaiting = false)
    {
        string? transition = null;
        lock (_gate)
        {
            if (_ordinaryPending is not { Closed: false } pending || expected != null && pending.Id != expected.Id) return false;
            // 心跳发出后原请求可能已交给批次。只允许人工停止或批次自身处理已受理的工作。
            if (onlyWhileWaiting && !pending.CanReport) return false;
            CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
            if (_state == OnlineIntentState.Armed && _armedIntentGeneration == pending.Generation)
            {
                transition = TransitionLocked(OnlineIntentState.Idle, "原普通上线已撤回");
                _pendingOnlineReportGen = 0;
            }
        }
        if (transition != null) _log(transition);
        return true;
    }

    // When the original ordinary/auto room is discovered to have purchase purpose,
    // its existing durable registration must take over; never leave a second replay.
    internal bool TransferOrdinaryToPurchase(OrdinaryPendingOnlineIntent expected)
    {
        lock (_gate)
        {
            if (_ordinaryPending is not { Closed: false } pending || pending.Id != expected.Id) return false;
            CloseOrdinaryLocked(OrdinaryOnlinePhase.Consumed);
            return PersistOrdinaryLocked();
        }
    }

    internal bool NotePotRegistrationConsumed(int generation)
    {
        string? transition = null;
        lock (_gate)
        {
            if (_ordinaryPending is { Closed: false } pending && pending.Generation == generation)
            {
                if (pending.Phase == OrdinaryOnlinePhase.WaitingDispatch) return false;
                CloseOrdinaryLocked(OrdinaryOnlinePhase.Consumed);
            }
            if (generation <= 0 || _state != OnlineIntentState.Armed || _armedIntentGeneration != generation) return false;
            transition = TransitionLocked(OnlineIntentState.Idle, "罐子报名已由服务器接收");
            _pendingOnlineReportGen = 0;
            _armedIntentGeneration = 0;
        }
        if (transition != null) _log(transition);
        return true;
    }

    internal void NoteOrdinaryBatchTerminal(string? batchId, int generation, bool serverConfirmedConsumption = false)
    {
        string? transition = null;
        lock (_gate)
        {
            if (_ordinaryPending is not { Closed: false } pending || pending.Generation != generation
                || pending.Phase == OrdinaryOnlinePhase.WaitingDispatch
                || pending.BatchId != null && pending.BatchId != batchId
                || pending.BatchId == null && !serverConfirmedConsumption) return;
            CloseOrdinaryLocked(OrdinaryOnlinePhase.Consumed);
            if (_state == OnlineIntentState.Armed && _armedIntentGeneration == generation)
            {
                transition = TransitionLocked(OnlineIntentState.Idle, "服务器已消费原普通上线编号，不再登记");
                _pendingOnlineReportGen = 0;
            }
        }
        if (transition != null) _log(transition);
    }

    private void AcceptOrdinaryLocked(OrdinaryOnlineOrigin? origin, int generation, int rawGeneration, string mode)
    {
        if (origin == null || _ordinaryStore == null)
        {
            CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
            return;
        }
        _ordinaryRestored = false;
        if (_ordinaryPending is { Closed: false } previous) _withdrawnOrdinaryIds.Add(previous.Id);
        SetOrdinaryLocked(new(Guid.NewGuid().ToString("N"), origin, generation, rawGeneration, _highestSeenOnlineGeneration, mode)
        { RoomInstanceId = origin.RoomInstanceId });
        _pendingOnlineReportGen = generation;
        PersistOrdinaryLocked();
    }

    private void SetOrdinaryLocked(OrdinaryPendingOnlineIntent pending)
    {
        _ordinaryPending = pending;
        _ordinarySaved = false;
    }

    private void CloseOrdinaryLocked(OrdinaryOnlinePhase phase)
    {
        if (_ordinaryPending is { Closed: false } pending)
        {
            if (phase == OrdinaryOnlinePhase.Withdrawn) _withdrawnOrdinaryIds.Add(pending.Id);
            SetOrdinaryLocked(pending with { Phase = phase });
        }
        PersistOrdinaryLocked();
    }

    private bool PersistOrdinaryLocked()
    {
        if (_ordinarySaved || _ordinaryPending is null || _ordinaryStore is null) return !_ordinaryReadFailed;
        if (_ordinaryReadFailed) return false; // Do not overwrite an unreadable previous execution record.
        try
        {
            _ordinaryStore.Save(_ordinaryPending);
            return _ordinarySaved = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            LogOrdinaryStorageError("普通上线记录暂未保存，将保留原请求", ex);
            return false;
        }
    }

    private void LogOrdinaryStorageError(string message, Exception ex)
        => System.Threading.ThreadPool.QueueUserWorkItem(_ => _log("[联机恢复] " + message + "：" + ex.Message));

    private OnlineIntentState _state = OnlineIntentState.Idle;
    private string _onlineMode = "none";

    /// <summary>本地定时上线自增 generation（驱动服务端 AllReady 判定，代替 BGI 的 onlineGeneration）。
    /// 持久化到 NexusBGI/assistant-online-generation.txt，重启后不复位（S3，复刻 BGI 侧 NotifyOnlineTask 模式：
    /// 服务端按 generation 边沿检测，丢弃 ≤ 历史值的事件，重启归零会被永久丢弃）。</summary>
    private int _localOnlineGeneration;

    // 边沿检测：记录上次处理过的 BGI 上线事件代序号与 AllReady 代序号，用于幂等保护
    private int _lastOnlineGeneration;
    // 本会话已见过的最高 BGI generation。BGI 重启/状态快照短暂回到 0 时，
    // 不能把已完成的旧 generation 降级成“新边沿”，否则同一轮会再次收到 AllReady。
    private int _highestSeenOnlineGeneration;
    private int _resetPurchaseGeneration;
    private int _lastProcessedAllReadyGeneration;
    private int _armedIntentGeneration;
    private long? _armedIntentTimestamp;
    private string? _activeCoordinatedBatchId;

    /// <summary>[B157] 最近一次成功送达服务端的上线事件 generation（0=本会话未成功上报过）。重连补报与 AllReadyAbort 判定用。</summary>
    private int _lastReportedOnlineGen;
    /// <summary>[B157] 最近一次上线事件成功送达时间（UTC）。命令路径 60s 防抖用：挡住任务流重跑风暴，
    /// 但不像旧 _isOnlineReady 守卫那样永久闩锁（永久闩锁是"偶发执行了不上线"的根因）。</summary>
    private DateTime _lastOnlineEventReportedAtUtc = DateTime.MinValue;
    /// <summary>[B157] 上报失败/通道未就绪时挂起的待补报 generation（0=无挂起）。由 10s 轮询与重连钩子补报。</summary>
    private int _pendingOnlineReportGen;
    /// <summary>[B157] 本会话是否已读过 onlineGeneration 字段。老 BGI 无 onlineTriggeredAt 时，
    /// 仅首见边沿做拦截（兼容语义），否则 BGI 持久化的历史 gen 会在助手启动/通道重建时幻影触发上线。</summary>
    private bool _onlineBaselineInitialized;
    /// <summary>[B157] 边沿新鲜度窗：触发时间距现在超过此时长 = 历史残留，只同步基线不自动上线。</summary>
    private static readonly TimeSpan OnlineEdgeFreshnessWindow = TimeSpan.FromMinutes(2);
    /// <summary>[B157] 命令上线重复边沿防抖窗：上线事件成功送达后此时长内的新边沿视为任务流重跑风暴，只同步基线不上报。</summary>
    private static readonly TimeSpan OnlineReportDebounce = TimeSpan.FromSeconds(60);
    /// <summary>用户手动清除上线后置 true，抑制定时自动上线。手动设定定时上线时清除。不持久化：
    /// 本会话内手动清除上线（ClearLocalOnline）后仍抑制到重新设定为止（语义不变）。</summary>
    private bool _manuallyClearedOnline = true;

    /// <summary>本地 generation 持久化文件路径（与 assistant-config.json 同目录，%APPDATA%/NexusBGI）。</summary>
    private static string LocalGenerationFilePath => Path.Combine(
        AssistantDataDirectory.Root, "assistant-online-generation.txt");
    private readonly string _localGenerationFilePath;

    /// <param name="log">日志回调（MainViewModel.AddLog）。构造时即恢复持久化的本地 generation。</param>
    public OnlineIntentLifecycle(Action<string> log) : this(log, LocalGenerationFilePath) { }

    internal OnlineIntentLifecycle(Action<string> log, string localGenerationFilePath)
    {
        _log = log;
        _localGenerationFilePath = localGenerationFilePath;
        // S3：generation 持久化恢复——服务端按代序号边沿检测（丢弃 ≤ 历史值），重启归零会导致上线事件被永久丢弃。
        _localOnlineGeneration = LoadPersistedLocalGeneration();
    }

    // ================= 只读快照（全部加锁） =================

    /// <summary>当前状态（Idle/Armed/Executing）。</summary>
    public OnlineIntentState State
    {
        get { lock (_gate) { return _state; } }
    }

    /// <summary>是否已上线（原 _isOnlineReady：Armed 或 Executing 均为 true）。</summary>
    public bool IsOnlineReady
    {
        get { lock (_gate) { return _state != OnlineIntentState.Idle; } }
    }

    /// <summary>上线模式（none/command/scheduled，原 _onlineMode）。</summary>
    public string OnlineMode
    {
        get { lock (_gate) { return _onlineMode; } }
    }

    /// <summary>手动清除上线抑制标志（原 _manuallyClearedOnline）。</summary>
    public bool ManuallyClearedOnline
    {
        get { lock (_gate) { return _manuallyClearedOnline; } }
    }

    /// <summary>最近已处理的 AllReady 代序号（原 _lastProcessedAllReadyGeneration，确认回执路径二次守卫用）。</summary>
    public int LastProcessedAllReadyGeneration
    {
        get { lock (_gate) { return _lastProcessedAllReadyGeneration; } }
    }

    /// <summary>挂起的待补报 generation（原 _pendingOnlineReportGen，10s 轮询是否触发补报的判定用）。</summary>
    public int PendingOnlineReportGen
    {
        get { lock (_gate) { return _pendingOnlineReportGen; } }
    }

    /// <summary>[冷却倒计时] 60s 防抖窗剩余时间（供 UI 倒计时显示）：以 _lastOnlineEventReportedAtUtc 为基准，
    /// 窗口外/本会话从未成功上报（DateTime.MinValue 基准）返回 TimeSpan.Zero。加锁读取，与防抖判定同源。</summary>
    public TimeSpan GetDebounceRemaining()
    {
        lock (_gate)
        {
            var remaining = OnlineReportDebounce - (DateTime.UtcNow - _lastOnlineEventReportedAtUtc);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>最近一次联机上线代序号（onlineGeneration 边沿检测的最近已处理值，原 _lastOnlineGeneration 读点）。
    /// 嘟嘟可批次统计用做批次键；0/int.MaxValue 为"未知"兜底值，返回 null，调用方应视为拿不到。</summary>
    public int? CurrentOnlineGeneration
    {
        get { lock (_gate) { return _lastOnlineGeneration is > 0 and < int.MaxValue ? _lastOnlineGeneration : null; } }
    }

    // ================= 1. 边沿上线意图（原 ApplyOnlineGenerationEdge） =================

    /// <summary>
    /// [P0-B/切片4/P1] onlineGeneration 边沿检测（事件帧/快照/v2 轮询共用）：BGI 重启归零期间保持本会话高水位，再比较触发。
    /// [P1] 新鲜度新语义：triggeredAtUtc 有值时每条边沿都必须过 2 分钟新鲜度窗（不再仅首见校验），
    /// 陈旧则只同步基线不上线；triggeredAtUtc 无值（老 BGI）保持兼容——仅首见边沿拦截，后续边沿接受。
    /// 保留双来源对齐（BGI gen 冲高时本地计数器向上对齐并写盘）、重复代序号幂等与 60s 防抖。
    /// 返回 Accepted 时 genToReport 为应上报的 generation（SignalR 调用留在调用方）。
    /// </summary>
    public OnlineEdgeResult ApplyEdge(int gen, DateTime? triggeredAtUtc, out int genToReport)
        => ApplyEdge(gen, triggeredAtUtc, out genToReport, null, null);

    internal OnlineEdgeResult ApplyEdge(int gen, DateTime? triggeredAtUtc, out int genToReport,
        string? orchestrationIntentId, string? orchestrationContext, long? monotonicTimestamp = null,
        bool purchase = false, OrdinaryOnlineOrigin? ordinary = null)
    {
        string? pendingLog = null;
        string? transitionLog = null;
        OnlineEdgeResult result;
        lock (_gate)
        {
            genToReport = 0;
            // 首见判定在锁内完成（原由调用方读取 _onlineBaselineInitialized 后传入，现收编）
            var firstSight = !_onlineBaselineInitialized;
            _onlineBaselineInitialized = true;

            // 0 只是“尚未触发/进程重启中的快照”，不能降低本会话的 generation 高水位。
            // 旧实现会在这里把 _lastOnlineGeneration 降到 0，随后同一个持久化 generation
            // 再次出现时被当作新边沿，服务端于是重放已消费的批次。
            if (gen <= 0 || gen <= _highestSeenOnlineGeneration)
            {
                if (gen > 0 && gen == _highestSeenOnlineGeneration && _state == OnlineIntentState.Idle)
                {
                    pendingLog = _ordinaryPending is { Closed: false } original && gen <= original.RawHighWater
                        ? $"原普通上线标记已保存（raw={gen}），等待同一请求核对，不生成新编号"
                        : $"忽略已完成的重复上线标记（generation={gen}），等待新的 generation";
                }
                result = OnlineEdgeResult.NoEdge;
            }
            else
            {
                var registrationHighWater = _localOnlineGeneration;
                _highestSeenOnlineGeneration = gen;
                _lastOnlineGeneration = gen;
                // [双来源对齐] BGI 计数器与助手本地计数器（定时上线用）共用服务端同一槽位，
                // 服务端只收 gen>历史值。BGI 侧冲高后（标记任务重跑），本地定时路径的更小 gen
                // 会被服务端当旧事件静默丢弃 → 永不开锄。这里把本地计数器向上对齐并写盘，
                // 保证后续定时上报严格大于服务端槽位。
                if (gen > _localOnlineGeneration)
                {
                    _localOnlineGeneration = gen;
                    PersistLocalGenerationLocked(gen);
                }

                // [P1] 新鲜度校验：有触发时间戳时每条边沿都必须过新鲜窗；无时间戳（老 BGI）仅首见拦截。
                bool stale;
                if (triggeredAtUtc.HasValue)
                {
                    stale = (DateTime.UtcNow - triggeredAtUtc.Value) >= OnlineEdgeFreshnessWindow;
                }
                else
                {
                    stale = firstSight;
                }

                if (stale)
                {
                    pendingLog = triggeredAtUtc.HasValue
                        ? $"检测到历史上线标记（generation={gen}，触发于 {triggeredAtUtc.Value:yyyy-MM-dd HH:mm:ss}Z），非新鲜触发，仅同步基线不上线"
                        : $"检测到历史上线标记（generation={gen}），非本次会话的新鲜触发，仅同步基线不自动上线";
                    result = OnlineEdgeResult.BaselineSyncedOnly;
                }
                // [B157] 60s 防抖（替代旧 _isOnlineReady 永久守卫）：上线事件刚成功送达且本地仍处"已上线"，
                // 短时间内的新边沿视为任务流重跑风暴（游戏反复关停重拉标记任务），只同步基线。
                // 上报失败不会布防（_lastOnlineEventReportedAtUtc 只在送达后更新），用户重跑即刻重试。
                else if (_activeCoordinatedBatchId is not null || _state != OnlineIntentState.Idle
                    && (DateTime.UtcNow - _lastOnlineEventReportedAtUtc) < OnlineReportDebounce)
                {
                    pendingLog = $"检测到上线标记重复执行（generation={gen}），60 秒内已上报，跳过重复上报";
                    result = OnlineEdgeResult.Debounced;
                }
                else
                {
                    // 意图被接受：置 Armed（命令模式）并清零 AllReady 执行守卫的旧轮次残留，
                    // 避免历史高 gen 压住本轮（守卫只应防同一轮重复执行，不应跨轮压制新轮）
                    // 原始边沿只去重，不与助手快捷/切房登记共用序号。已结批或切过房也可能撞号。
                    var raw = gen;
                    if ((gen <= _resetPurchaseGeneration || (purchase || ordinary != null) && gen <= registrationHighWater)
                        && _localOnlineGeneration < int.MaxValue - 1)
                    {
                        gen = ++_localOnlineGeneration;
                        PersistLocalGenerationLocked(gen);
                    }
                    transitionLog = TransitionLocked(OnlineIntentState.Armed, $"边沿上线意图 generation={gen}");
                    _roomChainOrigin = null;
                    _armedIntentGeneration = gen;
                    _armedIntentTimestamp = monotonicTimestamp;
                    _orchestrationOrigin = orchestrationIntentId is { Length: > 0 } && orchestrationContext is { Length: > 0 }
                        ? new(orchestrationIntentId, gen, orchestrationContext) : null;
                    _onlineMode = "command";
                    _lastProcessedAllReadyGeneration = 0;
                    AcceptOrdinaryLocked(ordinary, gen, raw, "command");
                    genToReport = gen;
                    result = OnlineEdgeResult.Accepted;
                }
                if (result != OnlineEdgeResult.Accepted && ordinary != null && _ordinaryPending is { } previous
                    && previous.Origin.Target == ordinary.Target && previous.RawHighWater < _highestSeenOnlineGeneration)
                {
                    SetOrdinaryLocked(previous with { RawHighWater = _highestSeenOnlineGeneration });
                    PersistOrdinaryLocked();
                }
            }
        }
        if (pendingLog != null) _log(pendingLog);
        if (transitionLog != null) _log(transitionLog);
        return result;
    }

    // ================= 2. 定时/手动上线意图（原 MarkOnlineAsync 状态部分） =================

    /// <summary>
    /// [P1] 本地上线意图（定时/手动）：gen 自增+写盘+清零 AllReady 执行守卫+置 Armed，返回新 gen。
    /// 连接就绪判定依赖 SignalRClient，留在 MainViewModel——未就绪时不调用本方法（不增 gen、不置 Armed）。
    /// </summary>
    public int RaiseLocalIntent(string mode) => RaiseLocalIntent(mode, null, null);

    internal int RaiseLocalIntent(string mode, string? orchestrationIntentId, string? orchestrationContext, bool onlyIfIdle = false,
        RoomChainOrigin? roomChain = null, OrdinaryOnlineOrigin? ordinary = null)
    {
        string? transitionLog;
        int gen;
        lock (_gate)
        {
            if (onlyIfIdle && (_state != OnlineIntentState.Idle || _activeCoordinatedBatchId is not null)) return 0;
            if (_activeCoordinatedBatchId is not null) return _localOnlineGeneration;
            gen = ++_localOnlineGeneration;
            _roomChainOrigin = roomChain;
            _armedIntentGeneration = gen;
            _armedIntentTimestamp = ordinary?.IntentTimestamp ?? System.Diagnostics.Stopwatch.GetTimestamp();
            _orchestrationOrigin = orchestrationIntentId is { Length: > 0 } && orchestrationContext is { Length: > 0 }
                ? new(orchestrationIntentId, gen, orchestrationContext) : null;
            // S3：自增后立即写盘，保证重启后单调递增。写盘失败仅记日志，不影响本次上线事件。
            PersistLocalGenerationLocked(gen);
            // 新一轮上线意图：清掉 AllReady 执行守卫的旧轮次残留
            // （守卫只应防同一轮重复执行；历史高 gen 不应跨轮压制本轮）
            _lastProcessedAllReadyGeneration = 0;
            transitionLog = TransitionLocked(OnlineIntentState.Armed, $"本地上线意图（{mode}）generation={gen}");
            _onlineMode = mode;
            AcceptOrdinaryLocked(ordinary, gen, 0, mode);
        }
        if (transitionLog != null) _log(transitionLog);
        return gen;
    }

    public bool TryBeginCoordinatedBatch(string batchId, int generation, bool manual, int? intentGeneration, bool resuming = false,
        string? expectedOrchestrationIntentId = null, string? expectedOrchestrationContext = null)
        => TryBeginCoordinatedBatch(null, batchId, generation, manual, intentGeneration, resuming, expectedOrchestrationIntentId, expectedOrchestrationContext);

    internal bool TryBeginCoordinatedBatch(RoomChainOrigin? roomChain, string batchId, int generation, bool manual,
        int? intentGeneration, bool resuming, string? expectedOrchestrationIntentId, string? expectedOrchestrationContext)
    {
        string? log;
        lock (_gate)
        {
            if (_activeCoordinatedBatchId is not null) return _activeCoordinatedBatchId == batchId;
            if (!manual && _ordinaryPending is { Phase: OrdinaryOnlinePhase.Withdrawn } withdrawn
                && withdrawn.Generation == intentGeneration && (withdrawn.BatchId == null || withdrawn.BatchId == batchId)) return false;
            if (!manual && !resuming && (_state != OnlineIntentState.Armed || intentGeneration != _armedIntentGeneration
                || !ReferenceEquals(roomChain, _roomChainOrigin) || _orchestrationOrigin?.IntentId != expectedOrchestrationIntentId
                || _orchestrationOrigin?.ControlContext != expectedOrchestrationContext)) return false;
            if (!manual && !resuming && _ordinaryPending is { Closed: false } ordinary && ordinary.Generation == intentGeneration
                && (ordinary.Phase == OrdinaryOnlinePhase.WaitingDispatch
                    || ordinary.BatchId != null && ordinary.BatchId != batchId)) return false;
            _activeCoordinatedBatchId = batchId;
            if (_ordinaryPending is { Closed: false } pending)
            {
                if (!manual && intentGeneration == pending.Generation && pending.Phase != OrdinaryOnlinePhase.WaitingDispatch
                    && (pending.BatchId == null || pending.BatchId == batchId))
                {
                    SetOrdinaryLocked(pending with { BatchId = batchId, Phase = OrdinaryOnlinePhase.BatchAccepted });
                    PersistOrdinaryLocked();
                }
                else if (manual) CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
            }
            if (manual || resuming) { _orchestrationOrigin = null; _roomChainOrigin = null; }
            _pendingOnlineReportGen = 0;
            log = TransitionLocked(OnlineIntentState.Executing, $"联机批次已受理 {batchId}（{(manual ? "一键" : "上线")}）");
        }
        if (log != null) _log(log);
        return true;
    }

    public void FinishCoordinatedBatch(string batchId, string reason)
    {
        string? log;
        lock (_gate)
        {
            if (_activeCoordinatedBatchId != batchId) return;
            _activeCoordinatedBatchId = null;
            if (_ordinaryPending?.BatchId == batchId) CloseOrdinaryLocked(OrdinaryOnlinePhase.Consumed);
            log = TransitionLocked(OnlineIntentState.Idle, reason);
        }
        if (log != null) _log(log);
    }

    // ================= 3. AllReady 守卫与批次收尾 =================

    /// <summary>
    /// [P1] AllReady 幂等守卫（原 _lastProcessedAllReadyGeneration 判定）：同一 generation 只处理一次；
    /// 通过后状态 Armed → Executing。返回 false = 重复/过期轮次，调用方直接 return。
    /// </summary>
    public bool TryBeginAllReady(int generation)
    {
        string? transitionLog = null;
        lock (_gate)
        {
            // AllReady 只允许由当前这轮新鲜上线意图驱动。状态重置后状态为 Idle，
            // 迟到的确认即使 generation 较高也不能重新启动旧批次。
            if (_state != OnlineIntentState.Armed
                || generation <= _lastProcessedAllReadyGeneration)
            {
                return false;
            }
            _lastProcessedAllReadyGeneration = generation;
            if (_ordinaryPending?.Generation == _armedIntentGeneration) CloseOrdinaryLocked(OrdinaryOnlinePhase.Consumed);
            transitionLog = TransitionLocked(OnlineIntentState.Executing, $"AllReady 确认 generation={generation}");
        }
        if (transitionLog != null) _log(transitionLog);
        return true;
    }

    /// <summary>[P1b] 批次完成/异常/未能启动的统一复位出口：Executing → Idle（复位已上线标记与模式）。
    /// 按 generation 校验归属：被新一轮顶替的旧批次迟到退出时（_lastProcessedAllReadyGeneration 已被新轮冲高）
    /// 不复位新轮状态——否则新批次执行中会被旧批次的收尾误回 Idle（幻影下线）。</summary>
    public void OnBatchFinished(int generation, string reason)
    {
        string? transitionLog = null;
        lock (_gate)
        {
            if (_lastProcessedAllReadyGeneration == generation)
            {
                transitionLog = TransitionLocked(OnlineIntentState.Idle, reason);
            }
        }
        if (transitionLog != null) _log(transitionLog);
    }

    // ================= 4. 其余事件收口 =================

    /// <summary>
    /// [B157/P1] 服务端确认超时放弃本轮（OnAllReadyAbort，原 4013-4016）：仅当本地处于已上线才复位。
    /// 返回 true = 发生了复位（调用方据此记日志+上报状态）；false = 本端本就不在上线状态，无需处理。
    /// </summary>
    public bool OnAllReadyAborted()
    {
        string? transitionLog = null;
        bool changed = false;
        lock (_gate)
        {
            if (_state != OnlineIntentState.Idle)
            {
                if (_ordinaryPending?.Generation == _armedIntentGeneration) CloseOrdinaryLocked(OrdinaryOnlinePhase.Consumed);
                transitionLog = TransitionLocked(OnlineIntentState.Idle, "服务端放弃本轮 AllReady");
                _pendingOnlineReportGen = 0;
                changed = true;
            }
        }
        if (transitionLog != null) _log(transitionLog);
        return changed;
    }

    /// <summary>
    /// [P1] 手动清除上线（原 ClearLocalOnline 状态部分，2326-2329）：立即复位为 Idle、
    /// 清挂起补报（不再补报已撤销的上线意图）、置手动清除抑制（抑制定时自动上线）。
    /// 基线封口是异步 IPC 后的第二步，见 SealBaselineAfterManualClear。
    /// </summary>
    public void OnManualCleared()
    {
        ClearCurrentOnline("手动清除上线", suppressScheduledOnline: true);
    }

    /// <summary>重置执行状态时只清除当前上线意图，保留此前的定时上线抑制决定。</summary>
    public void OnResetCleared()
    {
        ClearCurrentOnline("状态重置", suppressScheduledOnline: false);
    }

    internal void NotePurchaseMainReset(int previousGeneration)
    {
        lock (_gate)
        {
            if (_state != OnlineIntentState.Idle || previousGeneration <= 0) return;
            // 物理重置读到的 BGI 基线只用于识别旧快照，不是一次新的报名。
            if (_lastOnlineGeneration is > 0 and < int.MaxValue)
                _highestSeenOnlineGeneration = Math.Max(_highestSeenOnlineGeneration, _lastOnlineGeneration);
            _localOnlineGeneration = Math.Max(_localOnlineGeneration, previousGeneration);
            _resetPurchaseGeneration = previousGeneration;
        }
    }

    /// <summary>服务端因超时自动清除了当前武装中的上线意图：仅当本地仍处于同一 generation 的 Armed 状态时同步归零。</summary>
    public bool OnServerOnlineExpired(int expiredGeneration)
        => RevokeArmedIntent(expiredGeneration, $"服务端上线意图超时过期 generation={expiredGeneration}");

    /// <summary>仅撤销指定的尚未开批上线意图，不影响其他独立意图或已成立的批次。</summary>
    internal bool RevokeArmedIntent(int generation, string reason, string? expectedOrchestrationId = null, RoomChainOrigin? expectedRoomChain = null)
    {
        string? transitionLog = null;
        bool changed = false;
        lock (_gate)
        {
            if (generation > 0
                && _state == OnlineIntentState.Armed
                && _armedIntentGeneration == generation
                && (expectedRoomChain is null || ReferenceEquals(expectedRoomChain, _roomChainOrigin))
                && (expectedOrchestrationId is null || _orchestrationOrigin?.IntentId == expectedOrchestrationId))
            {
                if (_ordinaryPending?.Generation == generation) CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
                transitionLog = TransitionLocked(OnlineIntentState.Idle, reason);
                _pendingOnlineReportGen = 0;
                _armedIntentGeneration = 0;
                changed = true;
            }
        }
        if (transitionLog != null) _log(transitionLog);
        return changed;
    }

    // 团购跨进程恢复只恢复自己已保存的、未撤回的上线代次；保活仍使用原上报路径。
    internal void RestoreArtifactsPurchaseIntent(int generation, OrchestrationOrigin? confirmedDirect = null, long? monotonicTimestamp = null)
    {
        string? transition = null;
        lock (_gate)
        {
            if (generation <= 0 || _state != OnlineIntentState.Idle || _activeCoordinatedBatchId is not null) return;
            CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
            _armedIntentGeneration = generation;
            _armedIntentTimestamp = monotonicTimestamp;
            _localOnlineGeneration = Math.Max(_localOnlineGeneration, generation);
            _orchestrationOrigin = confirmedDirect;
            _pendingOnlineReportGen = confirmedDirect == null ? generation : 0;
            _onlineMode = "command";
            transition = TransitionLocked(OnlineIntentState.Armed, $"接续团购上线 generation={generation}");
        }
        if (transition != null) _log(transition);
    }

    // 仅修正仍有效的团购登记。原触发时间、停止顺序、BGI 边沿和编排身份不得重新生成。
    internal int RenewPurchaseRegistration(int expected, int floor)
    {
        lock (_gate)
        {
            if (expected <= 0 || floor < expected || _state != OnlineIntentState.Armed
                || _armedIntentGeneration != expected || _activeCoordinatedBatchId != null
                || _roomChainOrigin?.RegistrationInFlight == true) return 0;
            var used = Math.Max(floor, Math.Max(_localOnlineGeneration, _lastReportedOnlineGen));
            if (used >= int.MaxValue - 1) return 0;
            _armedIntentGeneration = _pendingOnlineReportGen = _localOnlineGeneration = used + 1;
            if (_orchestrationOrigin != null)
                _orchestrationOrigin = _orchestrationOrigin with { Generation = _armedIntentGeneration };
            PersistLocalGenerationLocked(_armedIntentGeneration);
            return _armedIntentGeneration;
        }
    }

    internal void RestorePurchaseBaseline(int raw, int registration)
    {
        lock (_gate)
        {
            if (raw is > 0 and < int.MaxValue)
                _highestSeenOnlineGeneration = Math.Max(_highestSeenOnlineGeneration, raw);
            if (registration is > 0 and < int.MaxValue)
                _localOnlineGeneration = Math.Max(_localOnlineGeneration, registration);
        }
    }

    internal long? ReadArmedIntentTimestamp(int generation)
    {
        lock (_gate) return _state == OnlineIntentState.Armed && _armedIntentGeneration == generation
            ? _armedIntentTimestamp : null;
    }

    internal bool IsCurrentIntent(int generation)
    {
        lock (_gate) return _state != OnlineIntentState.Idle && _armedIntentGeneration == generation;
    }

    internal bool IsReportConfirmed(int generation)
    {
        lock (_gate) return _state == OnlineIntentState.Armed && _armedIntentGeneration == generation
            && _lastReportedOnlineGen == generation && _pendingOnlineReportGen == 0;
    }

    internal int? ArmedOnlineGeneration
    {
        get { lock (_gate) return _state == OnlineIntentState.Armed && _armedIntentGeneration > 0 ? _armedIntentGeneration : null; }
    }

    internal void ChangeAssistantRoom(bool? suppressScheduledOnline = null)
    {
        string? transitionLog;
        lock (_gate)
        {
            CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
            transitionLog = TransitionLocked(OnlineIntentState.Idle, "切换控制房间");
            _pendingOnlineReportGen = 0;
            _lastReportedOnlineGen = 0;
            _armedIntentGeneration = 0;
            _activeCoordinatedBatchId = null;
            _lastOnlineEventReportedAtUtc = DateTime.MinValue;
            if (suppressScheduledOnline is { } suppress) _manuallyClearedOnline = suppress;
        }
        if (transitionLog != null) _log(transitionLog);
    }

    private void ClearCurrentOnline(string reason, bool suppressScheduledOnline)
    {
        string? transitionLog;
        lock (_gate)
        {
            CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
            transitionLog = TransitionLocked(OnlineIntentState.Idle, reason);
            _pendingOnlineReportGen = 0;
            if (suppressScheduledOnline)
                _manuallyClearedOnline = true;
        }
        if (transitionLog != null) _log(transitionLog);
    }

    /// <summary>
    /// [P1] 手动清除后的基线封口（原 2330-2368）：把边沿基线提升到 BGI 当前 onlineGeneration，
    /// 使 ReportStatusAsync 的边沿探测（gen > 基线）不再触发重复上线；真正的命令上线（BGI 新执行
    /// "联机锄地上线"，generation 递增）仍能触发（新值 > 当前值）。读取失败由调用方传 int.MaxValue 兜底
    /// （保证本会话内不再被旧 generation 触发；新的持久化 generation 仍可递增解除封口）。
    /// </summary>
    public void SealBaselineAfterManualClear(int bgiOnlineGeneration)
    {
        lock (_gate)
        {
            _lastOnlineGeneration = bgiOnlineGeneration;
            if (bgiOnlineGeneration is > 0 and < int.MaxValue && _ordinaryPending is { } pending)
            {
                _highestSeenOnlineGeneration = Math.Max(_highestSeenOnlineGeneration, bgiOnlineGeneration);
                if (pending.RawHighWater < _highestSeenOnlineGeneration)
                {
                    SetOrdinaryLocked(pending with { RawHighWater = _highestSeenOnlineGeneration });
                    PersistOrdinaryLocked();
                }
            }
        }
    }

    /// <summary>
    /// [P1] 切换到遥控器模式（原 ApplyModeRuntime 4721-4725）：复位上线状态与挂起补报，
    /// 基线封口 int.MaxValue，避免切回执行模式后 onlineGeneration 边沿检测自动触发上线。
    /// </summary>
    public void OnModeSwitched()
    {
        string? transitionLog;
        lock (_gate)
        {
            CloseOrdinaryLocked(OrdinaryOnlinePhase.Withdrawn);
            transitionLog = TransitionLocked(OnlineIntentState.Idle, "切换到遥控器模式");
            _pendingOnlineReportGen = 0;
            _lastOnlineGeneration = int.MaxValue;
        }
        if (transitionLog != null) _log(transitionLog);
    }

    /// <summary>[P1] 配置了定时上线时间（启动时已有配置 / 用户手动设定或清除）：解除手动清除抑制（原 _manuallyClearedOnline=false 置位点）。</summary>
    public void NoteScheduledOnlineConfigured()
    {
        lock (_gate)
        {
            _manuallyClearedOnline = false;
        }
    }

    /// <summary>[P1] 清除了自己的联机记录（ClearOnlineHistory 自清）：解除手动清除抑制，允许重新上线。</summary>
    public void NoteOnlineHistoryCleared()
    {
        lock (_gate)
        {
            _manuallyClearedOnline = false;
        }
    }

    // ================= 5. 上报跟踪与补报（原 ReportOnlineEventTrackedAsync/ReReportOnlineIntentIfNeededAsync 记账部分） =================

    /// <summary>[B157] 上线事件已送达服务端：记录送达 gen/时间（60s 防抖与重连补报基准），清掉 ≤ gen 的挂起。</summary>
    public void NoteReportDelivered(int gen)
    {
        lock (_gate)
        {
            if (_state == OnlineIntentState.Idle || _armedIntentGeneration != gen || gen <= 0) return;
            _lastReportedOnlineGen = gen;
            _lastOnlineEventReportedAtUtc = DateTime.UtcNow;
            _pendingOnlineReportGen = 0;
            if (_ordinaryPending is { Phase: OrdinaryOnlinePhase.DispatchPossible or OrdinaryOnlinePhase.Registered } pending && pending.Generation == gen)
            {
                _ordinaryRestored = false;
                // 初次回执丢失时，由原请求的后续核对确认同一份切房登记。
                if (_roomChainOrigin is { PendingRegistration: { } original } chain)
                    chain.Registration = original;
                if (pending.Phase != OrdinaryOnlinePhase.Registered)
                    SetOrdinaryLocked(pending with { Phase = OrdinaryOnlinePhase.Registered });
                PersistOrdinaryLocked();
            }
        }
    }

    /// <summary>[B157] 上线事件未送达（无客户端/未连接/调用失败）：挂起待补报，由 10s 轮询与重连钩子自动补报。</summary>
    public void NoteReportPending(int gen)
    {
        lock (_gate)
        {
            // 旧请求的迟到失败不能在人工撤回或新登记后重新挂起旧上线。
            if (_state == OnlineIntentState.Armed && _armedIntentGeneration == gen && gen > 0)
                _pendingOnlineReportGen = gen;
        }
    }

    /// <summary>重连只补报仍待执行且已明确进入上报流程的当前上线意图，不重放已消费或已撤回的旧编号。</summary>
    public bool TryGetReReportGen(out int gen)
    {
        lock (_gate)
        {
            gen = _state == OnlineIntentState.Armed && _armedIntentGeneration > 0
                && (_pendingOnlineReportGen == _armedIntentGeneration || _lastReportedOnlineGen == _armedIntentGeneration)
                ? _armedIntentGeneration : 0;
            return gen > 0;
        }
    }

    /// <summary>补报送达只结清对应编号，迟到确认不能清除新请求的挂起状态。</summary>
    public void NoteReReportDelivered(int gen)
    {
        NoteReportDelivered(gen);
    }

    // ================= 内部 =================

    /// <summary>锁内状态跃迁：Idle 时顺带复位模式为 none；返回待打日志（锁外触发）。</summary>
    private string? TransitionLocked(OnlineIntentState next, string reason)
    {
        _resetPurchaseGeneration = 0;
        if (next == OnlineIntentState.Idle) { _orchestrationOrigin = null; _roomChainOrigin = null; }
        if (_state == next) return null;
        var message = $"[上线意图] {HoeingLogText.Intent(_state)} → {HoeingLogText.Intent(next)}（{HoeingLogText.Message(reason, diagnostic: true)}）";
        _state = next;
        if (next == OnlineIntentState.Idle)
        {
            _onlineMode = "none";
        }
        return message;
    }

    /// <summary>启动时读取持久化 generation。文件不存在/解析失败则从 0 开始（单机/未联机用户无感知）。</summary>
    private int LoadPersistedLocalGeneration()
    {
        try
        {
            var path = _localGenerationFilePath;
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var saved) && saved >= 0)
            {
                return saved;
            }
        }
        catch (Exception ex)
        {
            _log($"[定时上线] 读取 assistant-online-generation.txt 失败，generation 从 0 开始: {ex.Message}");
        }
        return 0;
    }

    /// <summary>自增/对齐后写盘（锁内调用）。失败仅记日志，不影响本次上线事件。</summary>
    private void PersistLocalGenerationLocked(int generation)
    {
        string? errorLog = null;
        try
        {
            File.WriteAllText(_localGenerationFilePath, generation.ToString());
        }
        catch (Exception ex)
        {
            errorLog = $"[定时上线] 写入 assistant-online-generation.txt 失败，本次 generation 未持久化: {ex.Message}";
        }
        // 写盘失败的日志在锁外发（回调会 Dispatcher.Invoke，持锁等 UI 线程有死锁风险）
        if (errorLog != null)
        {
            var captured = errorLog;
            System.Threading.ThreadPool.QueueUserWorkItem(_ => _log(captured));
        }
    }
}
