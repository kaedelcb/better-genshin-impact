using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>
/// [切片7] BGI 侧任务协调器（进程级单例）：ext.task.start 的队列式编排
/// （Actor Mailbox 语义——忙时不拒收、串行派发；背压=有界队列满返回 queue_full，不阻塞调用方）。
/// 只服务协商了 capability task.queue 的 ext 通道；v2 task.start / 手动 UI / 触发器路径零改动（货冻结）。
/// 红线：等锁只读轮询 TaskSemaphore.CurrentCount（绝不 WaitAsync 抢占）；
/// 执行段走 InstanceRequestHandler.ExecuteTaskStartCoreAsync（内部 Dispatcher.InvokeAsync，与 v2 同一事实源）；
/// 事件发布只读 + fire-and-forget（ExternalInterfaceEventHub.Publish，零订阅者零扇出）；
/// pump 为 fire-and-forget 后台任务，所有异常就地观测落日志。
/// </summary>
internal sealed class BgiTaskCoordinator : IDisposable
{
    /// <summary>有界队列容量（Reactive Streams 背压：满则 queue_full，不静默丢弃、不阻塞）。</summary>
    public const int QueueCapacity = 8;

    private static readonly TimeSpan DefaultSlotPollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DefaultSlotWaitTimeout = TimeSpan.FromSeconds(15);

    /// <summary>进程级单例（懒创建：单机不连助手时连对象都不建，零感知）。</summary>
    private static readonly Lazy<BgiTaskCoordinator> SharedInstance = new(() => new BgiTaskCoordinator());

    public static BgiTaskCoordinator Instance => SharedInstance.Value;

    /// <summary>单例是否已创建（App.OnExit 据此决定是否 Dispose，不为关机而创建实例）。</summary>
    public static bool IsCreated => SharedInstance.IsValueCreated;

    public enum SubmitStatus
    {
        /// <summary>已入队，立即返回 taskHandle。</summary>
        Queued,

        /// <summary>同 generation+name 命中在队/在跑项，采用既有 taskHandle（不发 task.queued）。</summary>
        Adopted,

        /// <summary>同 generation+name 最近一次已执行完成（沿用 _lastExecutedTask 语义）。</summary>
        AlreadyExecuted,

        /// <summary>队列已满（背压，调用方显式处理）。</summary>
        QueueFull,

        /// <summary>协调器已销毁（进程退出中）。</summary>
        Unavailable,

        /// <summary>相同发送键已绑定不同请求内容；旧任务保持原样。</summary>
        IdempotencyConflict,

        /// <summary>带发送键的请求缺少可信请求指纹；未入队。</summary>
        InvalidSubmission,
        PurchaseWithdrawn,
        PurchaseStopped,
        StopVersionChanged,
        PurchaseTicketLost,
    }

    public enum CancelOutcome
    {
        /// <summary>在队项：已移除并取消（task.queueCancelled 已发布）。</summary>
        CancelledQueued,

        /// <summary>在跑且句柄匹配：调用方应走等价 task.stop 的全局取消。</summary>
        StopRequestedRunning,
        StopRequestedPurchase,

        GameRecoveryPending,

        /// <summary>句柄不存在（不在队也不在跑）。</summary>
        NotFound,
    }

    /// <summary>
    /// 一次任务提交。Executor = 执行段委托（内部自行 Dispatcher.InvokeAsync），返回 true = 执行中被取消。
    /// [A2.4] Executor 首参 = taskHandle（与 JobRegistry jobId 同一 Guid 别名），执行段据此让漏斗认领既有作业。
    /// </summary>
    public sealed record TaskSubmission(
        int Generation,
        string? GroupName,
        string? ConfigName,
        int StartFromIndex,
        Func<Guid, CancellationToken, Task<bool>> Executor)
    {
        /// <summary>幂等去重名（groupName ?? configName），与 v2 taskName 语义一致。</summary>
        public string? Name => GroupName ?? ConfigName;

        /// <summary>[A6] 抢占式下发（联机锄地批次/按键抢占）：等槽窗口缩短为 3s（让位点通常即刻腾槽），
        /// 未果则转入执行段的主动抢占（有界退出契约）。默认 false = 旧 15s 等槽语义不变。</summary>
        public bool Preempt { get; init; }
        public string? TakeoverTicket { get; init; }
        public string? IdempotencyKey { get; init; }
        /// <summary>可信入口按完整 ext 请求计算的规范化指纹；与发送键共同确定一次提交。</summary>
        public string? PayloadFingerprint { get; init; }
        /// <summary>Actual operation paired with the server-computed request fingerprint at admission.</summary>
        public string? RequestOperation { get; init; }
        public JobExecutionIdentity? Identity { get; init; }
        /// <summary>非配置组作业由可信提交入口指定真实类型及名称；缺省保持任务启动旧映射。</summary>
        public JobKind? RegistryKind { get; init; }
        public JobSource? RegistrySource { get; init; }
        public long? ExpectedStopVersion { get; init; }
        public string? RegistryName { get; init; }
        /// <summary>前置／收尾入口显式启用作业结果投影；普通 Task&lt;bool&gt; 执行体保持旧合同。</summary>
        public bool ProjectRegistryOutcome { get; init; }
        /// <summary>Set by the trusted task.start route, never inferred from a name or a generic exception.</summary>
        public bool CoordinatedHoeing { get; init; }
        internal string? PurchaseAssignment { get; init; }
        internal bool IsPurchase => PurchaseAssignment != null
            || IdempotencyKey is { } key && IsPurchaseActionWithdrawalKey(key);
        /// <summary>本次动作及真实结果保留到调用方确认；未确认不能按缓存期限遗忘。</summary>
        public bool RetainUntilAcknowledged { get; init; }
        public Action<Guid>? OnCancelledBeforeStart { get; init; }
    }

    private static string TaskDisplayName(TaskSubmission submission) => submission.Name ?? submission.RegistryName ?? "未命名任务";

    private static string DescribeExecutionError(Exception error) => error.GetBaseException().Message switch
    {
        "no_work" => "当前配置或选定起点没有可执行的项目（no_work）",
        "task_busy" => "其他任务仍占用执行位置（task_busy）",
        "takeover_conflict" => "接管请求与当前批次的执行权不符（takeover_conflict）",
        "stale_ticket" => "原接管请求已撤销或过期（stale_ticket）",
        var detail => detail
    };

    public readonly record struct SubmitResult(SubmitStatus Status, Guid TaskHandle, int QueuePosition);

    /// <summary>
    /// [终态可拉取 2026-09-09] 队列项生命周期查询结果。Status 取值：
    /// pending（在队等派发）/ running（在跑）/ completed（执行完，Cancelled 区分 F11）/
    /// failed（ErrorCode+Message）/ queueCancelled（排队期被取消）/ not_found（句柄未知——
    /// 对调用方意味着 BGI 已重启、任务随进程终止，或句柄从未存在）。
    /// </summary>
    public readonly record struct QueueItemStatusResult(
        string Status, bool Cancelled, string? ErrorCode, string? Message,
        CoordinatedHoeingEvidence? HoeingEvidence = null,
        Guid TaskHandle = default, string? IdempotencyKey = null, bool ExecutionExitConfirmed = false);

    /// <summary>[终态可拉取] 终态登记表条目。</summary>
    private sealed record TerminalRecord(string Status, bool Cancelled, string? ErrorCode, string? Message);

    private sealed class PendingTask
    {
        public required Guid TaskHandle { get; init; }
        public required TaskSubmission Submission { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public bool OwnedCancellationRequested { get; set; }
        public volatile bool EnvironmentShutdownRequested;
        public DateTime EnqueuedAtUtc { get; init; } = DateTime.UtcNow;
        public TerminalRecord? Outcome { get; set; }
        public bool ExecutionExitConfirmed { get; set; }

        /// <summary>终态事件（queueCancelled/failed）只发一次：取消路径与 pump 谁先观察到取消谁发。</summary>
        private int _terminalEventPublished;

        /// <summary>CTS 只 Dispose 一次（出队/取消/退出路径都可能触发）。</summary>
        private int _ctsDisposed;
        private int _cancelBeforeStartNotified;

        public bool TryNotifyCancellation() => Interlocked.Exchange(ref _cancelBeforeStartNotified, 1) == 0;

        public bool TryMarkTerminalEventPublished()
            => Interlocked.CompareExchange(ref _terminalEventPublished, 1, 0) == 0;

        public void DisposeCtsOnce()
        {
            if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
            {
                Cts.Dispose();
            }
        }
    }

    private readonly Channel<PendingTask> _channel = Channel.CreateBounded<PendingTask>(
        // 逻辑容量仍由 _pending 限为 8，通知也要能容纳已核准的接管者。
        new BoundedChannelOptions(QueueCapacity + 1)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

    /// <summary>在队项登记（句柄路由取消 + queueDepth 的权威来源）。项开始执行时移出。</summary>
    private readonly ConcurrentDictionary<Guid, PendingTask> _pending = new();

    private readonly Func<bool> _isSlotFree;
    private readonly Action<string, object?> _publish;
    private readonly ILogger _logger;
    private readonly TimeSpan _slotPollInterval;
    private readonly TimeSpan _slotWaitTimeout;
    private readonly CancellationTokenSource _disposeCts = new();

    /// <summary>提交/取消/派发转换的串行化锁（粒度极小，绝不跨 await 持有）。</summary>
    private readonly object _submitLock = new();
    private readonly object _pumpLock = new();

    private PendingTask? _current;
    private string? _purchaseTicket;
    private Task? _pumpTask;
    // Only the single pump touches deferred notifications. Pending remains the capacity authority.
    private readonly Queue<PendingTask> _deferredNotifications = new();
    private bool _disposed;

    /// <summary>最近一次执行完成的 task.start 代序号+名（从 InstanceRequestHandler._lastExecutedTask 迁入，单一事实源）。</summary>
    private (int Generation, string? Name) _lastExecutedTask = (0, null);

    /// <summary>[终态可拉取] 终态登记表容量（有界防泄漏；32 远超一个批次的组数，够安全网轮询窗口使用）。</summary>
    private const int TerminalRegistryCapacity = 32;

    /// <summary>
    /// [终态可拉取] 队列项结果观察表（含非终态 result_unknown）：事件推送只是快速路径，
    /// 单帧事件丢失时助手端按 taskHandle 拉取本表校准（实机确诊：completed 帧丢失会让批次循环永久挂起）。
    /// 每项终态唯一（取消/执行路径互斥），覆盖写安全。
    /// </summary>
    private readonly ConcurrentDictionary<Guid, TerminalRecord> _terminals = new();
    /// <summary>Native outcome evidence uses the same handle and retention as its queue result.</summary>
    private readonly ConcurrentDictionary<Guid, CoordinatedHoeingEvidence> _hoeingEvidence = new();
    /// <summary>结果未明的编号必须持续可查询，不能被终态历史 FIFO 淘汰。</summary>
    private readonly ConcurrentDictionary<Guid, TerminalRecord> _unresolved = new();
    /// <summary>同键未决请求采用原句柄，阻止进程内再次执行；由 _submitLock 串行。</summary>
    private readonly Dictionary<string, (Guid Handle, string Fingerprint)> _unresolvedByKey = new();

    /// <summary>终态登记顺序（容量淘汰用），与 _terminals 写入一起由 _terminalsLock 串行。</summary>
    private readonly Queue<Guid> _terminalOrder = new();
    private readonly object _terminalsLock = new();
    // 原队列项拥有执行事实；这里仅延长同一对象的生命，不以 JobRegistry 写入成功为准入条件。
    private readonly Dictionary<string, PendingTask> _retainedByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, PendingTask> _retainedByHandle = new();
    private sealed record SettledTask(Guid Handle, string Key, string Fingerprint, TerminalRecord Outcome);
    private readonly Dictionary<string, SettledTask> _settledByKey = new(StringComparer.Ordinal);
    private readonly HashSet<string> _withdrawnPurchaseKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, SettledTask> _settledByHandle = new();
    private readonly Action<Guid, TaskSubmission>? _registerQueued;

    public bool IsRetained(Guid handle)
    {
        lock (_submitLock) return _retainedByHandle.ContainsKey(handle);
    }

    /// <summary>
    /// 测试友好构造：槽位判定/事件发布/等锁节奏全部可注入。
    /// 生产默认：只读轮询 TaskControl.TaskSemaphore.CurrentCount（绝不 WaitAsync），事件走 EventHub。
    /// </summary>
    internal BgiTaskCoordinator(
        Func<bool>? isSlotFree = null,
        Action<string, object?>? publish = null,
        ILogger? logger = null,
        TimeSpan? slotPollInterval = null,
        TimeSpan? slotWaitTimeout = null,
        Action<Guid, TaskSubmission>? registerQueued = null)
    {
        _isSlotFree = isSlotFree ?? (static () => !ExecutionScope.HasActive && GameTask.Common.TaskControl.TaskSemaphore.CurrentCount != 0);
        _publish = publish ?? ((name, payload) => ExternalInterfaceEventHub.Instance.Publish(name, payload));
        _slotPollInterval = slotPollInterval ?? DefaultSlotPollInterval;
        _slotWaitTimeout = slotWaitTimeout ?? DefaultSlotWaitTimeout;
        _registerQueued = registerQueued;
        if (logger is not null)
        {
            _logger = logger;
        }
        else
        {
            try
            {
                _logger = App.GetService<ILogger<BgiTaskCoordinator>>() ?? (Microsoft.Extensions.Logging.ILogger)NullLogger.Instance;
            }
            catch
            {
                _logger = NullLogger.Instance;
            }
        }
    }

    /// <summary>在队任务数（task.status.queueDepth）。</summary>
    public int QueueDepth => _pending.Count;

    /// <summary>在跑任务的句柄（协调器派发时登记；手动任务为 null）。</summary>
    public Guid? CurrentTaskHandle
    {
        get
        {
            lock (_submitLock)
            {
                return _current?.TaskHandle;
            }
        }
    }

    /// <summary>最近一次执行完成的 task.start 代序号+名（v2 handler 幂等检查改查这里，行为等价）。</summary>
    public (int Generation, string? Name) LastExecutedTask
    {
        get
        {
            lock (_submitLock)
            {
                return _lastExecutedTask;
            }
        }
    }

    /// <summary>登记最近一次执行（v2 handler 在"无损拒绝检查之后"调用，切片1修复语义不得回退；pump 在派发点调用）。</summary>
    public void RegisterExecuted(int generation, string? name)
    {
        lock (_submitLock)
        {
            _lastExecutedTask = (generation, name);
        }
    }

    /// <summary>[终态可拉取] 登记队列项终态（每个终态发布点调用，与事件发布同源同事）。</summary>
    private void RecordTerminal(Guid taskHandle, string status, bool cancelled = false, string? errorCode = null, string? message = null)
    {
        if (cancelled && errorCode == null
            && _hoeingEvidence.TryGetValue(taskHandle, out var evidence) && evidence.RecoveringGame)
            errorCode = "game_recovery_cancelled";
        RecordQueueObservation(taskHandle, status, cancelled, errorCode, message);

        // [A2.4] 终态同源进统一注册表（幂等仲裁：执行过的项漏斗已先写终态，此处 TryMark 返回 false 自然无操作；
        // 漏斗不可达的路径——排队取消/等槽超时/Executor 抛异常——由本点兜底，保证注册表不留 Running 僵尸）。
        var (state, code) = status switch
        {
            "completed" => cancelled ? (JobState.Cancelled, JobErrorCodes.CancelledUser) : (JobState.Succeeded, null),
            "failed" => (JobState.Failed, errorCode ?? JobErrorCodes.TaskStartFailed),
            _ => (JobState.Cancelled, JobErrorCodes.CancelledUser), // queueCancelled
        };
        TryRegistryTerminal(taskHandle, state, code, message, cancelled);
    }

    private void RecordQueueObservation(Guid taskHandle, string status, bool cancelled = false,
        string? errorCode = null, string? message = null)
    {
        lock (_submitLock)
        {
            var outcome = new TerminalRecord(status, cancelled, errorCode, message);
            _terminals[taskHandle] = outcome;
            if (_retainedByHandle.TryGetValue(taskHandle, out var retained))
            {
                retained.Outcome = outcome;
                if (_current?.TaskHandle != taskHandle)
                {
                    retained.ExecutionExitConfirmed = true;
                    if (status == "queueCancelled" && retained.TryNotifyCancellation())
                    {
                        try { retained.Submission.OnCancelledBeforeStart?.Invoke(taskHandle); }
                        catch (Exception exception)
                        {
                            _logger.LogWarning(exception, "[task.queue] 任务已在启动前取消，清理原任务的恢复记录时出错（taskHandle={Handle:N}）。原因：{Reason}",
                                taskHandle, exception.GetBaseException().Message);
                        }
                    }
                }
                return;
            }
            lock (_terminalsLock)
            {
                _terminalOrder.Enqueue(taskHandle);
                while (_terminalOrder.Count > TerminalRegistryCapacity)
                {
                    var expired = _terminalOrder.Dequeue();
                    _terminals.TryRemove(expired, out _);
                    _hoeingEvidence.TryRemove(expired, out _);
                }
            }
        }

    }

    /// <summary>Only an existing job can publish evidence; stale callbacks cannot resurrect old handles.</summary>
    internal bool RecordHoeingEvidence(Guid taskHandle, CoordinatedHoeingEvidence evidence)
    {
        CoordinatedHoeingEvidence? previous;
        lock (_submitLock)
        {
            if (_disposed || !(_current?.TaskHandle == taskHandle || _pending.ContainsKey(taskHandle)
                    || _terminals.ContainsKey(taskHandle) || _unresolved.ContainsKey(taskHandle))) return false;
            if (evidence.Revision < 0 || evidence.Started < 0 || evidence.Completed < 0
                || evidence.Failed < 0 || evidence.Cancelled < 0 || evidence.Active < 0
                || (long)evidence.Completed + evidence.Failed + evidence.Cancelled + evidence.Active > evidence.Started
                || !evidence.Sealed && evidence.JobResult != null) return false;
            if (_hoeingEvidence.TryGetValue(taskHandle, out previous)
                && (previous.Sealed || evidence.Revision <= previous.Revision
                    || evidence.Started < previous.Started || evidence.Completed < previous.Completed
                    || evidence.Failed < previous.Failed || evidence.Cancelled < previous.Cancelled)) return false;
            _hoeingEvidence[taskHandle] = evidence;
        }
        if (!evidence.Sealed && evidence.Started > (previous?.Started ?? 0))
        {
            _logger.LogInformation("[联机锄地] BGI 已记录本项第 {Started} 个内置锄地任务启动（taskHandle={Handle:N}）。",
                evidence.Started, taskHandle);
        }
        return true;
    }

    /// <summary>Only callers with exact never-started proof may supply a zero-native terminal snapshot.</summary>
    private void RecordNeverStartedHoeingEvidence(PendingTask item, GameTask.TaskRunResult result)
    {
        if (!item.Submission.CoordinatedHoeing) return;
        lock (_submitLock)
        {
            // A real scope (including an unknown sealed result) always owns its own evidence.
            // The item may already have left _pending, so this path cannot use the live-handle API.
            if (_hoeingEvidence.ContainsKey(item.TaskHandle)) return;
            _hoeingEvidence[item.TaskHandle] = new(0, 0, 0, 0, 0, true, result, 1);
        }
    }

    /// <summary>
    /// [终态可拉取] 按句柄查询队列项生命周期（ext.task.queueStatus 的唯一事实源）。
    /// 终态优先于在跑/在队判定：completed 发布与 _current 清理之间存在微秒级窗口，
    /// 此时两项同时命中，终态是权威答案。
    /// </summary>
    public QueueItemStatusResult QueryItemStatus(Guid taskHandle)
    {
        lock (_submitLock)
        {
            _hoeingEvidence.TryGetValue(taskHandle, out var evidence);
            if (_settledByHandle.TryGetValue(taskHandle, out var settled))
                return new(settled.Outcome.Status, settled.Outcome.Cancelled, settled.Outcome.ErrorCode,
                    settled.Outcome.Message, TaskHandle: settled.Handle, IdempotencyKey: settled.Key, ExecutionExitConfirmed: true);
            if (_retainedByHandle.TryGetValue(taskHandle, out var retained))
            {
                var outcome = retained.Outcome;
                if (outcome is { Status: "completed" or "failed" or "queueCancelled" }
                    && !retained.ExecutionExitConfirmed && _current?.TaskHandle != taskHandle && _isSlotFree()
                    && ExecutionScope.GetActiveSnapshot()?.JobId != taskHandle)
                    retained.ExecutionExitConfirmed = true;
                var status = outcome?.Status ?? (_current?.TaskHandle == taskHandle ? "running" : "pending");
                return new(status, outcome?.Cancelled ?? false, outcome?.ErrorCode, outcome?.Message,
                    evidence, taskHandle, retained.Submission.IdempotencyKey, retained.ExecutionExitConfirmed);
            }
            // 与 _current 清理及未决登记共用锁；同一查询不能先漏看未决、后漏看当前。
            if (_unresolved.TryGetValue(taskHandle, out var unresolved))
                return new QueueItemStatusResult(unresolved.Status, unresolved.Cancelled, unresolved.ErrorCode, unresolved.Message, evidence);
            if (_terminals.TryGetValue(taskHandle, out var terminal))
                return new QueueItemStatusResult(terminal.Status, terminal.Cancelled, terminal.ErrorCode, terminal.Message, evidence);
            if (_current is { } current && current.TaskHandle == taskHandle)
            {
                return new QueueItemStatusResult("running", false, null, null, evidence);
            }
            if (_pending.ContainsKey(taskHandle))
                return new QueueItemStatusResult("pending", false, null, null, evidence);
        }

        return new QueueItemStatusResult("not_found", false, null, null);
    }

    public QueueItemStatusResult QueryItemStatus(string idempotencyKey)
    {
        lock (_submitLock)
        {
            if (_retainedByKey.TryGetValue(idempotencyKey, out var item)) return QueryItemStatus(item.TaskHandle);
            if (_settledByKey.TryGetValue(idempotencyKey, out var settled)) return QueryItemStatus(settled.Handle);
            var active = _current?.Submission.IdempotencyKey == idempotencyKey ? _current
                : _pending.Values.FirstOrDefault(p => p.Submission.IdempotencyKey == idempotencyKey);
            return active == null
                ? new QueueItemStatusResult("not_found", false, null, null) { IdempotencyKey = idempotencyKey }
                : QueryItemStatus(active.TaskHandle) with { TaskHandle = active.TaskHandle, IdempotencyKey = idempotencyKey };
        }
    }

    internal sealed record RetainedJobSnapshot(Guid Handle, TaskSubmission Submission,
        QueueItemStatusResult Status, DateTime EnqueuedAtUtc);

    internal RetainedJobSnapshot? QueryRetainedJob(Guid handle)
    {
        lock (_submitLock)
            return _retainedByHandle.TryGetValue(handle, out var item)
                ? new(handle, item.Submission, QueryItemStatus(handle), item.EnqueuedAtUtc) : null;
    }

    internal bool TryReplayRetainedStart(string key, string fingerprint, out SubmitResult result)
    {
        lock (_submitLock)
        {
            if (_retainedByKey.TryGetValue(key, out var item))
            {
                if (!_disposed && _pending.ContainsKey(item.TaskHandle)) EnsurePumpStartedNoLock();
                result = new(item.Submission.PayloadFingerprint == fingerprint ? SubmitStatus.Adopted
                    : SubmitStatus.IdempotencyConflict, item.TaskHandle, 0);
                return true;
            }
            if (_settledByKey.TryGetValue(key, out var settled))
            {
                result = new(settled.Fingerprint == fingerprint ? SubmitStatus.Adopted
                    : SubmitStatus.IdempotencyConflict, settled.Handle, 0);
                return true;
            }
            result = default;
            return false;
        }
    }

    public bool Acknowledge(string key, Guid handle)
    {
        lock (_submitLock)
        {
            if (_settledByKey.TryGetValue(key, out var existing)) return existing.Handle == handle;
            if (!_retainedByKey.TryGetValue(key, out var item) || item.TaskHandle != handle
                || !item.ExecutionExitConfirmed || item.Outcome is not { Status: "completed" or "failed" or "queueCancelled" } outcome)
                return false;
            var settled = new SettledTask(handle, key, item.Submission.PayloadFingerprint!, outcome);
            _settledByKey[key] = settled;
            _settledByHandle[handle] = settled;
            _retainedByKey.Remove(key);
            _retainedByHandle.Remove(handle);
            _terminals.TryRemove(handle, out _);
            _hoeingEvidence.TryRemove(handle, out _);
            _unresolved.TryRemove(handle, out _);
            _unresolvedByKey.Remove(key);
            JobRegistry.Instance.ReleaseRetainedJob(handle);
            return true;
        }
    }

    internal static bool IsPurchaseActionWithdrawalKey(string key)
    {
        const string action = "purchase-action/";
        const string successor = "room-orchestration/room-orch-purchase-";
        return key.StartsWith(action, StringComparison.Ordinal) && Guid.TryParseExact(key.AsSpan(action.Length), "N", out _)
            || key.StartsWith(successor, StringComparison.Ordinal) && Guid.TryParseExact(key.AsSpan(successor.Length), "N", out _);
    }

    /// <summary>在同一入队锁内确认并撤回尚未入队的原团购派工。</summary>
    internal bool WithdrawUnacceptedPurchase(string key)
    {
        if (!key.StartsWith("purchase/", StringComparison.Ordinal) && !IsPurchaseActionWithdrawalKey(key)) return false;
        lock (_submitLock)
        {
            if (_disposed || _unresolvedByKey.ContainsKey(key) || QueryItemStatus(key).Status != "not_found") return false;
            // 与入队共锁：确认还未受理的旧派工，并拒绝它随后才到达的启动帧。
            _withdrawnPurchaseKeys.Add(key);
            return true;
        }
    }

    public SubmitResult Submit(TaskSubmission submission)
    {
        PendingTask? adopted = null;
        var name = submission.Name;

        lock (_submitLock)
        {
            if (_disposed)
            {
                return new SubmitResult(SubmitStatus.Unavailable, Guid.Empty, 0);
            }

            if (submission.IdempotencyKey is { } withdrawnKey && _withdrawnPurchaseKeys.Contains(withdrawnKey))
                return new SubmitResult(SubmitStatus.PurchaseWithdrawn, Guid.Empty, 0);

            if (submission.IdempotencyKey is { } key && string.IsNullOrWhiteSpace(submission.PayloadFingerprint))
                return new SubmitResult(SubmitStatus.InvalidSubmission, Guid.Empty, 0);

            if (submission.RetainUntilAcknowledged && string.IsNullOrWhiteSpace(submission.IdempotencyKey))
                return new SubmitResult(SubmitStatus.InvalidSubmission, Guid.Empty, 0);
            if (submission.IdempotencyKey is { } retainedKey
                && TryReplayRetainedStart(retainedKey, submission.PayloadFingerprint!, out var retainedResult))
                return retainedResult;

            // 未决发送键跨入口共享：普通 task.start 不能绕过前置／收尾的 Unknown 占用。
            if (submission.IdempotencyKey is { } pendingKey
                && _unresolvedByKey.TryGetValue(pendingKey, out var unresolved))
                return string.Equals(unresolved.Fingerprint, submission.PayloadFingerprint, StringComparison.Ordinal)
                    ? new SubmitResult(SubmitStatus.Adopted, unresolved.Handle, 0)
                    : new SubmitResult(SubmitStatus.IdempotencyConflict, Guid.Empty, 0);

            if (submission.ProjectRegistryOutcome)
            {
                if (string.IsNullOrWhiteSpace(submission.IdempotencyKey))
                    return new SubmitResult(SubmitStatus.InvalidSubmission, Guid.Empty, 0);
            }

            if (submission.Generation > 0 || submission.IdempotencyKey != null)
            {
                if (_current is { } current
                    && SameSubmission(current.Submission, submission))
                {
                    adopted = current;
                }
                else
                {
                    adopted = _pending.Values.FirstOrDefault(
                        p => SameSubmission(p.Submission, submission));
                }

                if (adopted is not null)
                {
                    if (submission.IdempotencyKey is not null
                        && !string.Equals(adopted.Submission.PayloadFingerprint, submission.PayloadFingerprint, StringComparison.Ordinal))
                        return new SubmitResult(SubmitStatus.IdempotencyConflict, Guid.Empty, 0);
                    _logger.LogInformation(
                        "[task.queue] {Name} 已在队列中或正在执行。BGI 返回原任务编号，本次不会重复启动（taskHandle={Handle:N}，generation={Gen}）。",
                        TaskDisplayName(submission), adopted.TaskHandle, submission.Generation);
                    return new SubmitResult(SubmitStatus.Adopted, adopted.TaskHandle, 0);
                }

                if (submission.IdempotencyKey == null && submission.Generation == _lastExecutedTask.Generation
                    && name == _lastExecutedTask.Name)
                {
                    _logger.LogInformation(
                        "[task.queue] {Name} 已执行过，跳过重复执行（generation={Gen}）。",
                        TaskDisplayName(submission), submission.Generation);
                    return new SubmitResult(SubmitStatus.AlreadyExecuted, Guid.Empty, 0);
                }
            }

            if (submission.ProjectRegistryOutcome && _unresolvedByKey.Count >= QueueCapacity)
                return new SubmitResult(SubmitStatus.QueueFull, Guid.Empty, 0);

            var purchaseResume = submission.RegistrySource == JobSource.Resume
                && submission.TakeoverTicket != null && submission.TakeoverTicket == _purchaseTicket;
            if (submission.ExpectedStopVersion is { } stopVersion && stopVersion != ExecutionScope.StopVersionNow)
                return new SubmitResult(submission.IsPurchase || purchaseResume ? SubmitStatus.PurchaseStopped
                    : SubmitStatus.StopVersionChanged, Guid.Empty, 0);
            var purchaseOwner = (submission.PurchaseAssignment != null || purchaseResume)
                && submission.RetainUntilAcknowledged && submission.ExpectedStopVersion != null
                && submission.TakeoverTicket is { Length: > 0 } ticket && PreemptionGate.Authorize(ticket);
            if (submission.PurchaseAssignment != null && !purchaseOwner)
                return new SubmitResult(SubmitStatus.PurchaseTicketLost, Guid.Empty, 0);
            if (purchaseOwner && _pending.Count >= QueueCapacity)
            {
                // 旧票据撤回后立即接管时，原派工可能还在八个普通任务之后，不能永久占着预留位置。
                foreach (var previous in _pending.Values.Where(task => task.Submission.PurchaseAssignment != null
                             && task.Submission.TakeoverTicket != submission.TakeoverTicket).ToArray())
                    RemoveRevokedPurchase(previous);
            }

            var item = new PendingTask
            {
                TaskHandle = Guid.NewGuid(),
                Submission = submission,
                Cts = new CancellationTokenSource(),
            };

            // 背压语义门 = 在队登记数（pump 出队后等槽位的项仍算在队，只信 Channel 占用会把
            // "等槽位中的项"误判为已消化——实测姿势见 BgiTaskCoordinatorTests.Backpressure）。
            // One reserved entry lets the takeover owner pass a full ordinary queue.
            // It does not create a second dispatcher or bypass the physical execution slot.
            if (_pending.Count >= QueueCapacity + (submission.CoordinatedHoeing || purchaseOwner ? 1 : 0)
                || !_channel.Writer.TryWrite(item))
            {
                item.DisposeCtsOnce();
                _logger.LogWarning("[task.queue] BGI 队列已满，{Name} 本次未入队、未启动。可等队列腾出位置后再提交（queue_full）。", TaskDisplayName(submission));
                // 团购按原键重试。未入队时没有可确认的句柄，不留下冒充已受理的保留作业。
                if (!submission.IsPurchase && !purchaseResume)
                {
                    if (JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(item.TaskHandle);
                    TryRegistrySubmitQueued(item);
                    TryRegistryTerminal(item.TaskHandle, JobState.Rejected, JobErrorCodes.QueueFull, "队列已满", false);
                }
                return new SubmitResult(SubmitStatus.QueueFull, Guid.Empty, 0);
            }

            if (submission.PurchaseAssignment != null) _purchaseTicket = submission.TakeoverTicket;
            _pending[item.TaskHandle] = item;
            if (submission.RetainUntilAcknowledged)
            {
                _retainedByKey[submission.IdempotencyKey!] = item;
                _retainedByHandle[item.TaskHandle] = item;
            }
            TryRegistrySubmitQueued(item); // [A2.4] 入队即建 Queued 作业（jobId==taskHandle 别名）
            EnsurePumpStartedNoLock();
            var position = _pending.Count;

            _logger.LogInformation(
                "[task.queue] 入队 taskHandle={Handle} name={Name} generation={Gen} queuePosition={Pos}；BGI 已接收请求，等待实际执行。",
                item.TaskHandle, name, submission.Generation, position);

            // 锁外发布会引入乱序风险极小（事件仅通知语义），但保持锁内发布使 queuePosition 与事件顺序一致；
            // Publish 本身只读 + fire-and-forget，不在锁内做 I/O 等待，无死锁风险。
            PublishSafe(ExternalInterfaceEventNames.TaskQueued, new
            {
                taskHandle = item.TaskHandle.ToString("N"),
                groupName = submission.GroupName,
                configName = submission.ConfigName,
                generation = submission.Generation,
                queuePosition = position,
            });

            return new SubmitResult(SubmitStatus.Queued, item.TaskHandle, position);
        }
    }

    /// <summary>按句柄取消：在队 → 移除+事件；在跑且匹配 → 由调用方走等价 task.stop；否则 task_not_found。</summary>
    public CancelOutcome CancelByHandle(Guid taskHandle, bool ownedOnly = false, bool forTeamRetry = false)
    {
        PendingTask? queued = null;
        lock (_submitLock)
        {
            if (_pending.TryGetValue(taskHandle, out queued))
            {
                _pending.TryRemove(taskHandle, out _);
                queued.Cts.Cancel();
            }
            else if (_current is { } current && current.TaskHandle == taskHandle)
            {
                if (current.Submission.IsPurchase)
                {
                    // 精确句柄撤回不能再转为一次全局 ManualCancel，旧作业退出后可能已有新根。
                    current.OwnedCancellationRequested = true;
                    current.Cts.Cancel();
                    return CancelOutcome.StopRequestedPurchase;
                }
                if (ownedOnly)
                {
                    // The old native attempt is already unwinding. Let only this member finish
                    // restoring its game before reporting a terminal result for the team retry.
                    if (forTeamRetry && !current.Cts.IsCancellationRequested
                        && _hoeingEvidence.TryGetValue(taskHandle, out var evidence)
                        && evidence is { RecoveringGame: true, Sealed: false })
                        return CancelOutcome.GameRecoveryPending;
                    current.OwnedCancellationRequested = true;
                    current.Cts.Cancel();
                }
                return CancelOutcome.StopRequestedRunning;
            }
            else
            {
                return CancelOutcome.NotFound;
            }
        }

        if (queued.TryMarkTerminalEventPublished())
        {
            RecordNeverStartedHoeingEvidence(queued, GameTask.TaskRunResult.Cancelled);
            RecordTerminal(taskHandle, "queueCancelled");
            PublishSafe(ExternalInterfaceEventNames.TaskQueueCancelled, new { taskHandle = taskHandle.ToString("N") });
        }

        queued.DisposeCtsOnce();
        if (JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(queued.TaskHandle);
        _logger.LogInformation("[task.queue] {Name} 在排队期间已取消，本次未启动（taskHandle={Handle:N}）。", TaskDisplayName(queued.Submission), taskHandle);
        return CancelOutcome.CancelledQueued;
    }

    private PendingTask? PurchasePauseTarget()
    {
        lock (_submitLock)
        {
            var target = _current ?? (ExecutionScope.HasActive ? null : _pending.Values.FirstOrDefault(item =>
                item.Submission.PurchaseAssignment != null && PreemptionGate.Authorize(item.Submission.TakeoverTicket)));
            return target?.Submission.PurchaseAssignment != null ? target : null;
        }
    }

    internal Guid? PurchasePauseHandle => PurchasePauseTarget()?.TaskHandle;

    internal bool TryTogglePurchasePause(Guid? expectedHandle = null)
    {
        var target = PurchasePauseTarget();
        if (target?.Submission.PurchaseAssignment == null || expectedHandle != null && expectedHandle != target.TaskHandle) return false;
        // 捕获句柄后不再选取目标。读盘期间发生换轮也不能将迟到的继续套给新作业。
        var progress = PurchaseGroupProgress.Open(target.Submission.PurchaseAssignment);
        bool Current() => !target.Cts.IsCancellationRequested && target.Outcome == null
            && PreemptionGate.Authorize(target.Submission.TakeoverTicket) && ReferenceEquals(target, PurchasePauseTarget());
        if (target.Submission.ExpectedStopVersion is not { } version || !Current()) return expectedHandle == null;
        var temporary = !progress.Paused && GameTask.RunnerContext.Instance.IsSuspend;
        if (progress.TogglePause(version, Current, temporary))
        {
            if (!progress.ManualPauseRequested && Current()) GameTask.RunnerContext.Instance.IsSuspend = false;
            return true;
        }
        if (version == ExecutionScope.StopVersionNow && Current())
        {
            const string message = "团购暂停状态未能保存，本机仍暂停，重启后的状态尚未确认";
            _logger.LogWarning("[狗粮团购] {Reason}", message);
            if (expectedHandle != null) throw new System.IO.IOException(message);
        }
        // 本机热键返回值仅表示已消费，不能再切换一次普通任务的暂停开关。
        return expectedHandle == null;
    }

    // 热键停止不经过 ext.task.stop。只取该停止之前的团购句柄，迟到的清理不能碰新任务。
    internal void CancelPurchasesBefore(long version)
    {
        Guid[] handles;
        lock (_submitLock)
        {
            handles = _pending.Values.Append(_current).OfType<PendingTask>()
                .Where(item => item.Submission.ExpectedStopVersion < version && (item.Submission.IsPurchase
                    || item.Submission.RegistrySource == JobSource.Resume && item.Submission.TakeoverTicket != null
                        && item.Submission.TakeoverTicket == _purchaseTicket))
                .Select(item => item.TaskHandle).ToArray();
        }
        foreach (var handle in handles) CancelByHandle(handle, ownedOnly: true);
    }

    private void RemoveRevokedPurchase(PendingTask item)
    {
        lock (_submitLock)
        {
            if (PurchaseStopped(item))
            {
                CancelByHandle(item.TaskHandle, ownedOnly: true);
                return;
            }
            if (PreemptionGate.Authorize(item.Submission.TakeoverTicket) || !_pending.TryRemove(item.TaskHandle, out _)) return;
            var publish = item.TryMarkTerminalEventPublished();
            item.Cts.Cancel();
            if (publish)
            {
                const string message = "原团购接管已撤销，未执行";
                RecordTerminal(item.TaskHandle, "failed", errorCode: "takeover_conflict", message: message);
                PublishSafe(ExternalInterfaceEventNames.TaskFailed, new
                {
                    taskHandle = item.TaskHandle.ToString("N"), errorCode = "takeover_conflict", message
                });
            }
            item.DisposeCtsOnce();
            if (JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(item.TaskHandle);
        }
    }

    private static bool PurchaseStopped(PendingTask item) => item.Submission.IsPurchase
        && item.Submission.ExpectedStopVersion is { } version && version != ExecutionScope.StopVersionNow;

    private bool RecordPurchaseShutdown(PendingTask item)
    {
        if (!item.EnvironmentShutdownRequested || item.OwnedCancellationRequested || PurchaseStopped(item)) return false;
        if (item.TryMarkTerminalEventPublished())
        {
            const string reason = "BGI 正在正常退出，原团购执行环境失效，保留未完成任务待恢复";
            RecordTerminal(item.TaskHandle, "failed", errorCode: PurchaseEnvironmentLostException.Code, message: reason);
            PublishSafe(ExternalInterfaceEventNames.TaskFailed, new
            { taskHandle = item.TaskHandle.ToString("N"), errorCode = PurchaseEnvironmentLostException.Code, message = reason });
        }
        return true;
    }

    /// <summary>用户全停止同时取消已派发但尚未建立执行根的在途项。</summary>
    public int StopAll()
    {
        lock (_submitLock)
        {
            if (_current is { } current)
            {
                if (current.Submission.IsPurchase) current.OwnedCancellationRequested = true;
                current.Cts.Cancel();
            }
            return ClearQueue();
        }
    }

    /// <summary>清空在队项（ext.task.stop clearQueue=true）：逐项取消 + task.queueCancelled。返回清退数量。</summary>
    public int ClearQueue()
    {
        List<PendingTask> items;
        lock (_submitLock)
        {
            items = _pending.Values.ToList();
            _pending.Clear();
            foreach (var item in items)
            {
                item.Cts.Cancel();
            }
        }

        foreach (var item in items)
        {
            if (item.TryMarkTerminalEventPublished())
            {
                RecordNeverStartedHoeingEvidence(item, GameTask.TaskRunResult.Cancelled);
                RecordTerminal(item.TaskHandle, "queueCancelled");
                PublishSafe(ExternalInterfaceEventNames.TaskQueueCancelled, new { taskHandle = item.TaskHandle.ToString("N") });
            }

            item.DisposeCtsOnce();
            if (JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(item.TaskHandle);
        }

        if (items.Count > 0)
        {
            _logger.LogInformation("[task.queue] BGI 已取消队列中等待执行的 {Count} 项任务。", items.Count);
        }

        return items.Count;
    }

    // ===== pump（后台线程，串行派发）=====

    private void EnsurePumpStartedNoLock()
    {
        lock (_pumpLock)
        {
            if (_pumpTask is not null)
            {
                return;
            }

            // fire-and-forget：PumpLoopAsync 内部全量 try/catch 落日志，绝不逃逸未观测异常
            _pumpTask = Task.Run(PumpLoopAsync, CancellationToken.None);
        }
    }

    private async Task PumpLoopAsync()
    {
        var pumpToken = _disposeCts.Token;
        try
        {
            while (true)
            {
                while (_deferredNotifications.TryDequeue(out var item) || _channel.Reader.TryRead(out item))
                    await DispatchItemAsync(item, pumpToken).ConfigureAwait(false);
                if (!await _channel.Reader.WaitToReadAsync(pumpToken).ConfigureAwait(false)) break;
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose 停止，正常退出
        }
        catch (Exception exception)
        {
            // pump 意外死亡（理论不可达：执行段有逐项 try/catch；此处为最后防线）。
            // 必须置空 _pumpTask，否则 EnsurePumpStartedNoLock 永不重启、队列静默瘫痪。
            // 不原地重启（防崩溃循环），下一次 Submit 时自动拉起并 drain 残留通道项。
            _logger.LogError(exception, "[task.queue] BGI 调度队列时发生异常，等待中的任务暂停派发。下一次提交任务时会重新启动调度。原因：{Reason}", exception.GetBaseException().Message);
            lock (_pumpLock)
            {
                _pumpTask = null;
            }
        }
    }

    private bool ConsumePriorityNotification(PendingTask? priority)
    {
        var found = false;
        var deferredCount = _deferredNotifications.Count;
        for (var i = 0; i < deferredCount; i++)
        {
            var queued = _deferredNotifications.Dequeue();
            if (ReferenceEquals(queued, priority)) found = true;
            else if (_pending.ContainsKey(queued.TaskHandle)) _deferredNotifications.Enqueue(queued);
        }
        if (found) return true;
        while (_channel.Reader.TryRead(out var queued))
        {
            if (ReferenceEquals(queued, priority)) return true;
            if (_pending.ContainsKey(queued.TaskHandle)) _deferredNotifications.Enqueue(queued);
        }
        return false;
    }

    private async Task DispatchItemAsync(PendingTask item, CancellationToken pumpToken)
    {
        while (true)
        {
            PendingTask? priority = null;
            lock (_submitLock)
            {
                // A priority item may have consumed its original channel notification later.
                if (!_pending.ContainsKey(item.TaskHandle)) return;
                if (PurchaseStopped(item))
                {
                    CancelByHandle(item.TaskHandle, ownedOnly: true);
                    return;
                }
                if (item.Submission.PurchaseAssignment != null && !PreemptionGate.Authorize(item.Submission.TakeoverTicket))
                {
                    RemoveRevokedPurchase(item);
                    return;
                }
                if (PreemptionGate.IsArmed && !PreemptionGate.Authorize(item.Submission.TakeoverTicket))
                {
                    priority = _pending.Values.FirstOrDefault(candidate => candidate != item
                        && PreemptionGate.Authorize(candidate.Submission.TakeoverTicket));
                    // 撤掉的待办仍可能占用通道通知。门内等待时由唯一读者清走失效通知，保留普通项顺序。
                    if (priority != null || _channel.Reader.Count >= QueueCapacity)
                        if (!ConsumePriorityNotification(priority)) priority = null;
                }
            }
            if (priority is not null)
                await DispatchItemAsync(priority, pumpToken).ConfigureAwait(false);
            else if (await DispatchItemOnceAsync(item, pumpToken).ConfigureAwait(false)) return;
            await Task.Delay(_slotPollInterval, pumpToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> DispatchItemOnceAsync(PendingTask item, CancellationToken pumpToken)
    {
        // 取消路径已处理的项：静默跳过（queueCancelled 由取消路径发布，CTS 已 Dispose）
        if (item.Cts.IsCancellationRequested)
        {
            if (!RecordPurchaseShutdown(item) && item.TryMarkTerminalEventPublished())
            {
                RecordNeverStartedHoeingEvidence(item, GameTask.TaskRunResult.Cancelled);
                RecordTerminal(item.TaskHandle, "queueCancelled");
                PublishSafe(ExternalInterfaceEventNames.TaskQueueCancelled, new { taskHandle = item.TaskHandle.ToString("N") });
            }

            item.DisposeCtsOnce();
            if (JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(item.TaskHandle);
            return true;
        }

        // Queued ordinary work remains queued while the takeover owner executes.
        if (PreemptionGate.IsArmed && !PreemptionGate.Authorize(item.Submission.TakeoverTicket)) return false;

        // 1. 等槽位空（只读轮询 CurrentCount，绝不 WaitAsync 抢占；15s 兜底防旧任务卡死）
        // [A6] preempt 项：3s 短窗（租约门让位点通常即刻腾槽），未果不判死，转入执行段主动抢占
        var slotFree = await WaitSlotFreeAsync(item, pumpToken).ConfigureAwait(false);
        if (PurchaseStopped(item))
        {
            CancelByHandle(item.TaskHandle, ownedOnly: true);
            return true;
        }
        if (PreemptionGate.IsArmed && !PreemptionGate.Authorize(item.Submission.TakeoverTicket)) return false;
        if (item.Submission.PurchaseAssignment != null && !PreemptionGate.Authorize(item.Submission.TakeoverTicket))
        {
            RemoveRevokedPurchase(item);
            return true;
        }
        if (!slotFree && item.Submission.Preempt && !item.Cts.IsCancellationRequested)
        {
            _logger.LogInformation("[task.queue] {Name} 等待原任务让位后仍未取得执行位置，BGI 将在启动前再次核对能否接管（taskHandle={Handle:N}）。",
                TaskDisplayName(item.Submission), item.TaskHandle);
        }
        else if (!slotFree)
        {
            // A terminal item must leave the capacity/ownership index before CTS disposal.
            // Serialize with CancelByHandle/ClearQueue so they cannot cancel a disposed CTS.
            lock (_submitLock) _pending.TryRemove(item.TaskHandle, out _);
            if (item.Cts.IsCancellationRequested)
            {
                if (!RecordPurchaseShutdown(item) && item.TryMarkTerminalEventPublished())
                {
                    RecordNeverStartedHoeingEvidence(item, GameTask.TaskRunResult.Cancelled);
                    RecordTerminal(item.TaskHandle, "queueCancelled");
                    PublishSafe(ExternalInterfaceEventNames.TaskQueueCancelled, new { taskHandle = item.TaskHandle.ToString("N") });
                }
            }
            else if (item.TryMarkTerminalEventPublished())
            {
                RecordNeverStartedHoeingEvidence(item, GameTask.TaskRunResult.Failed);
                RecordTerminal(item.TaskHandle, "failed", errorCode: "task_busy", message: "等待任务槽位释放超时（15s），旧任务可能卡死");
                _logger.LogWarning("[task.queue] {Name} 未启动，BGI 在等待期限内未确认原任务释放执行位置（task_busy，taskHandle={Handle:N}）。",
                    TaskDisplayName(item.Submission), item.TaskHandle);
                PublishSafe(ExternalInterfaceEventNames.TaskFailed, new
                {
                    taskHandle = item.TaskHandle.ToString("N"),
                    errorCode = "task_busy",
                    message = "等待任务槽位释放超时（15s），旧任务可能卡死",
                });
            }

            item.DisposeCtsOnce();
            if (JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(item.TaskHandle);
            return true;
        }

        // 2. 进入执行转换（与取消路径在 _submitLock 下串行，消除"取消与执行"竞态窗口）
        lock (_submitLock)
        {
            if (_disposed || item.Cts.IsCancellationRequested)
            {
                // 下一行 return 前由锁外统一处理终态
            }
            else
            {
                _pending.TryRemove(item.TaskHandle, out _);
                _current = item;
            }
        }

        if (_current != item)
        {
            if (!RecordPurchaseShutdown(item) && item.TryMarkTerminalEventPublished())
            {
                RecordNeverStartedHoeingEvidence(item, GameTask.TaskRunResult.Cancelled);
                RecordTerminal(item.TaskHandle, "queueCancelled");
                PublishSafe(ExternalInterfaceEventNames.TaskQueueCancelled, new { taskHandle = item.TaskHandle.ToString("N") });
            }

            item.DisposeCtsOnce();
            if (JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(item.TaskHandle);
            return true;
        }

        var startedAt = DateTime.UtcNow;
        var executorWasInvoked = false;
        var retryUnstarted = false;
        var typedNeverStarted = false;
        try
        {
            if (item.Submission.IsPurchase && (item.Cts.IsCancellationRequested || PurchaseStopped(item)))
                throw new ExecutionNotStartedException(item.TaskHandle, "本轮团购在派发前已停止");
            PublishSafe(ExternalInterfaceEventNames.TaskStarted, new
            {
                taskHandle = item.TaskHandle.ToString("N"),
                groupName = item.Submission.GroupName,
                configName = item.Submission.ConfigName,
            });

            // [A2.4] 派发点即推进 Running：执行段内部还要 Cancel 旧任务+等槽释放（最长 15s），
            // 期间若仍显示 Queued 是假象。漏斗拿锁后的重复 TryMarkRunning 为幂等无操作。
            TryRegistryRunning(item.TaskHandle);

            if (item.Submission.IsPurchase && (item.Cts.IsCancellationRequested || PurchaseStopped(item)))
                throw new ExecutionNotStartedException(item.TaskHandle, "本轮团购在启动前已停止");
            executorWasInvoked = true;
            if (JobRegistry.IsCreated) JobRegistry.Instance.RecordExecutorEntered(item.TaskHandle);
            var cancelled = await item.Submission.Executor(item.TaskHandle, item.Cts.Token).ConfigureAwait(false);
            if (item.Submission.IsPurchase && (item.Cts.IsCancellationRequested || PurchaseStopped(item))) cancelled = true;
            if (cancelled && RecordPurchaseShutdown(item)) return true;
            if (item.Submission.ProjectRegistryOutcome)
            {
                PublishProjectedRegistryOutcome(item, cancelled, startedAt);
                return true;
            }
            if (!cancelled && item.Submission.Generation > 0)
                RegisterExecuted(item.Submission.Generation, item.Submission.Name);
            var durationMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds;
            // 终态登记先于事件发布：事件是快速路径可能丢失，登记表是安全网轮询的权威来源
            RecordTerminal(item.TaskHandle, "completed", cancelled: cancelled);
            PublishSafe(ExternalInterfaceEventNames.TaskCompleted, new
            {
                taskHandle = item.TaskHandle.ToString("N"),
                groupName = item.Submission.GroupName,
                cancelled,
                durationMs,
            });
        }
        catch (Exception exception)
        {
            if (item.Cts.IsCancellationRequested && RecordPurchaseShutdown(item)) return true;
            if ((item.Submission.RetainUntilAcknowledged || item.Submission.IsPurchase) && exception is ExecutionNotStartedException stoppedBeforeStart
                && stoppedBeforeStart.JobId == item.TaskHandle
                && (item.Cts.IsCancellationRequested || item.Submission.ExpectedStopVersion is { } fence && fence != ExecutionScope.StopVersionNow))
            {
                typedNeverStarted = true;
                if (item.TryNotifyCancellation())
                {
                    try { item.Submission.OnCancelledBeforeStart?.Invoke(item.TaskHandle); }
                    catch (Exception cleanupError)
                    {
                        _logger.LogWarning(cleanupError, "[task.queue] 任务已在启动前停止，清理原任务的恢复记录时出错（taskHandle={Handle:N}）。原因：{Reason}",
                            item.TaskHandle, cleanupError.GetBaseException().Message);
                    }
                }
                RecordNeverStartedHoeingEvidence(item, GameTask.TaskRunResult.Cancelled);
                RecordTerminal(item.TaskHandle, "queueCancelled");
                _logger.LogInformation("[task.queue] {Name} 在启动前已取消，原因：{Reason}（taskHandle={Handle:N}）。",
                    TaskDisplayName(item.Submission), stoppedBeforeStart.Message, item.TaskHandle);
                PublishSafe(ExternalInterfaceEventNames.TaskQueueCancelled, new { taskHandle = item.TaskHandle.ToString("N") });
                return true;
            }
            if (item.Submission.RetainUntilAcknowledged && !item.Cts.IsCancellationRequested
                && exception is ExecutionNotStartedException notStarted && notStarted.JobId == item.TaskHandle
                && notStarted.Message.StartsWith("task_busy", StringComparison.Ordinal))
            {
                // 空槽检查与建根之间又被占用；明确尚未开始，原项继续等，不另建任务。
                retryUnstarted = true;
                lock (_submitLock)
                {
                    if (_hoeingEvidence.TryGetValue(item.TaskHandle, out var noWork) && noWork.Started == 0)
                        _hoeingEvidence.TryRemove(item.TaskHandle, out _);
                }
                return false;
            }
            typedNeverStarted = exception is ExecutionNotStartedException noExecution
                && noExecution.JobId == item.TaskHandle;
            if (typedNeverStarted)
            {
                var refusal = (ExecutionNotStartedException)exception;
                JobRegistry.Instance.TryMarkTerminal(item.TaskHandle, JobState.Rejected,
                    refusal.ReasonCode, exception.Message, false);
                RecordNeverStartedHoeingEvidence(item, GameTask.TaskRunResult.Failed);
                RecordTerminal(item.TaskHandle, "failed", errorCode: refusal.ReasonCode, message: exception.Message);
                _logger.LogWarning("[task.queue] BGI 在启动前拒绝了 {Name}，本次任务未执行。原因：{Reason}（错误码 {Code}，taskHandle={Handle:N}）。",
                    TaskDisplayName(item.Submission), DescribeExecutionError(refusal), refusal.ReasonCode, item.TaskHandle);
                return true;
            }
            if (item.Submission.IsPurchase && (item.Cts.IsCancellationRequested || PurchaseStopped(item)))
            {
                RecordTerminal(item.TaskHandle, "completed", cancelled: true);
                PublishSafe(ExternalInterfaceEventNames.TaskCompleted, new
                {
                    taskHandle = item.TaskHandle.ToString("N"), groupName = item.Submission.GroupName,
                    cancelled = true, durationMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
                });
                return true;
            }
            if (exception is OperationCanceledException && item.Submission.CoordinatedHoeing
                && _hoeingEvidence.TryGetValue(item.TaskHandle, out var cancelledEvidence)
                && cancelledEvidence.Sealed && cancelledEvidence.Active == 0
                && cancelledEvidence.JobResult == GameTask.TaskRunResult.Cancelled)
            {
                // A real dispatcher scope confirmed cancellation. Keep the existing completed+cancelled
                // wire vocabulary; do not turn a user cancellation into a retryable group failure.
                if (item.TryMarkTerminalEventPublished())
                {
                    RecordTerminal(item.TaskHandle, "completed", cancelled: true);
                    _logger.LogInformation("[联机锄地] BGI 已确认 {Name} 已取消，本项已无正在执行的锄地任务{Recovery:l}（taskHandle={Handle:N}）。",
                        TaskDisplayName(item.Submission), cancelledEvidence.RecoveringGame ? "，取消前曾进入游戏恢复流程" : "", item.TaskHandle);
                    PublishSafe(ExternalInterfaceEventNames.TaskCompleted, new
                    {
                        taskHandle = item.TaskHandle.ToString("N"),
                        groupName = item.Submission.GroupName,
                        cancelled = true,
                        durationMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
                    });
                }
                return true;
            }
            if (item.Submission.ProjectRegistryOutcome)
            {
                // 前置／收尾可能已产生副作用；逃逸异常本身不证明动作未发生。
                _logger.LogError(exception, "[task.queue] 执行 {Name} 时出现异常，BGI 无法确认动作是否已生效。原因：{Reason}（result_unknown，taskHandle={Handle:N}）。",
                    TaskDisplayName(item.Submission), exception.GetBaseException().Message, item.TaskHandle);
                JobRegistry.Instance.TryMarkUnknown(item.TaskHandle, "result_unknown", exception.GetBaseException().Message);
                RecordUnknown(item, "result_unknown", exception.GetBaseException().Message);
                return true;
            }
            if (item.TryMarkTerminalEventPublished())
            {
                // [A6] 抢占超界是可重试瞬态（reconcile 按 ADR-2026-09-16 分类重试），错误码独立于通用失败
                var errorCode = item.OwnedCancellationRequested ? "task_cancelled" : exception switch
                {
                    PurchaseEnvironmentLostException when item.Submission.PurchaseAssignment != null => PurchaseEnvironmentLostException.Code,
                    AccountMismatchException when item.Submission.PurchaseAssignment != null => JobErrorCodes.AccountMismatch,
                    PrerequisiteFailedException error when item.Submission.PurchaseAssignment != null => error.Code,
                    PreemptTimeoutException => "preempt_timeout",
                    HoeingIncompleteException => "hoeing_incomplete",
                    _ => "task_start_failed"
                };
                RecordTerminal(item.TaskHandle, "failed", errorCode: errorCode, message: exception.GetBaseException().Message);
                _logger.LogError(exception, "[task.queue] {Name} {Outcome:l}。原因：{Reason}（错误码 {Code}，taskHandle={Handle:N}）。",
                    TaskDisplayName(item.Submission), errorCode == "task_cancelled" ? "执行期间收到取消请求" : "执行失败",
                    DescribeExecutionError(exception), errorCode, item.TaskHandle);
                PublishSafe(ExternalInterfaceEventNames.TaskFailed, new
                {
                    taskHandle = item.TaskHandle.ToString("N"),
                    errorCode,
                    message = exception.GetBaseException().Message,
                });
            }
        }
        finally
        {
            lock (_submitLock)
            {
                if (ReferenceEquals(_current, item))
                {
                    item.ExecutionExitConfirmed = !retryUnstarted && _isSlotFree()
                        && ExecutionScope.GetActiveSnapshot()?.JobId != item.TaskHandle;
                    _current = null;
                    if (retryUnstarted) _pending[item.TaskHandle] = item;
                }
            }

            if (!retryUnstarted) item.DisposeCtsOnce();
            if (!retryUnstarted && JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(item.TaskHandle);
            if (!retryUnstarted && executorWasInvoked && JobRegistry.IsCreated)
            {
                var registry = JobRegistry.Instance;
                registry.RecordExecutorCleanupCompleted(item.TaskHandle);
                if (typedNeverStarted) registry.TryConfirmNeverStarted(item.TaskHandle, typedBeforeRootRejection: true);
                else registry.TryConfirmExecutionExited(item.TaskHandle, _isSlotFree(), ExecutionScope.HasActive);
            }
        }
        return true;
    }

    private void RecordUnknown(PendingTask item, string errorCode, string? message)
    {
        // 在 _current 清理前登记同键未决身份，Submit 不会跨过这一转换重发。
        lock (_submitLock)
        {
            var unknown = new TerminalRecord("result_unknown", false, errorCode, message);
            _unresolved[item.TaskHandle] = unknown;
            if (item.Submission.RetainUntilAcknowledged) item.Outcome = unknown;
            if (item.Submission.IdempotencyKey is { } key && item.Submission.PayloadFingerprint is { } fingerprint)
                _unresolvedByKey[key] = (item.TaskHandle, fingerprint);
        }
    }

    private void PublishProjectedRegistryOutcome(PendingTask item, bool cancelled, DateTime startedAt)
    {
        var snapshot = JobRegistry.Instance.QueryOutcomeSnapshot(item.TaskHandle);
        var expectedKind = item.Submission.RegistryKind;
        var valid = expectedKind is JobKind.Prerequisite or JobKind.Terminal
            && snapshot?.JobId == item.TaskHandle && snapshot.Kind == expectedKind;
        if (valid && snapshot is not null)
        {
            var definiteFailure = snapshot.State == JobState.Rejected && !string.IsNullOrWhiteSpace(snapshot.ErrorCode)
                || snapshot.State == JobState.Failed && snapshot.ErrorCode is
                    JobErrorCodes.TaskBusy or JobErrorCodes.AccountMismatch or
                    JobErrorCodes.PrerequisiteFailed or JobErrorCodes.TerminalConflict;
            if (definiteFailure)
            {
                RecordTerminal(item.TaskHandle, "failed", errorCode: snapshot.ErrorCode, message: snapshot.ErrorMessage);
                PublishSafe(ExternalInterfaceEventNames.TaskFailed, new
                {
                    taskHandle = item.TaskHandle.ToString("N"),
                    errorCode = snapshot.ErrorCode,
                    message = snapshot.ErrorMessage,
                });
                return;
            }
            if (snapshot.State == JobState.Succeeded && expectedKind == JobKind.Prerequisite && !cancelled)
            {
                RecordTerminal(item.TaskHandle, "completed");
                PublishSafe(ExternalInterfaceEventNames.TaskCompleted, new
                {
                    taskHandle = item.TaskHandle.ToString("N"),
                    groupName = item.Submission.GroupName,
                    cancelled = false,
                    durationMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
                });
                return;
            }
        }

        // 注册表缺失、类型不符或效果不明时只暴露非终态观察，不发布终态事件。
        if (snapshot is { State: JobState.Queued or JobState.Running or JobState.Cancelling })
            JobRegistry.Instance.TryMarkUnknown(item.TaskHandle, snapshot.ErrorCode ?? "result_unknown", snapshot.ErrorMessage);
        RecordUnknown(item, snapshot?.ErrorCode ?? "result_unknown", snapshot?.ErrorMessage);
    }

    /// <summary>等槽位空：只读轮询 + 项级取消可打断 + 兜底超时。返回 false = 超时或被取消。
    /// [A6] preempt 项超时窗口缩短为 3s——租约门让位点通常即刻腾槽；未果由执行段主动抢占。</summary>
    private async Task<bool> WaitSlotFreeAsync(PendingTask item, CancellationToken pumpToken)
    {
        var timeout = item.Submission.Preempt ? TimeSpan.FromSeconds(3) : _slotWaitTimeout;
        var deadline = DateTime.UtcNow + timeout;
        while (item.Submission.RetainUntilAcknowledged || DateTime.UtcNow < deadline)
        {
            if (_isSlotFree())
            {
                return true;
            }

            if (item.Cts.IsCancellationRequested || PurchaseStopped(item)
                || item.Submission.PurchaseAssignment != null && !PreemptionGate.Authorize(item.Submission.TakeoverTicket))
            {
                return false;
            }

            try
            {
                await Task.Delay(_slotPollInterval, pumpToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false; // 协调器 Dispose
            }
        }

        return _isSlotFree();
    }

    /// <summary>事件发布只读 + fire-and-forget；发布异常绝不泄漏进 pump/调用方（红线：异常观测落日志）。</summary>
    private void PublishSafe(string eventName, object? payload)
    {
        try
        {
            _publish(eventName, payload);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "[task.queue] BGI 未能发布任务事件 {Event}，助手可能需要按任务编号查询状态。原因：{Reason}", eventName, exception.GetBaseException().Message);
        }
    }

    /// <summary>
    /// [A2.4] 入队即在统一注册表建 Queued 作业：jobId == taskHandle（同一 Guid 双名），
    /// 执行段凭句柄认领，ext 事件里的 taskHandle 可直接查注册表。
    /// 观察性故障不影响队列语义：登记失败仅留痕，项照常入队（漏斗认领失败会退化新建）。
    /// </summary>
    private static bool SameSubmission(TaskSubmission a, TaskSubmission b) =>
        b.IdempotencyKey != null ? a.IdempotencyKey == b.IdempotencyKey :
            a.IdempotencyKey == null && a.Generation == b.Generation && a.GroupName == b.GroupName && a.ConfigName == b.ConfigName;

    private void TryRegistrySubmitQueued(PendingTask item)
    {
        try
        {
            if (_registerQueued != null)
            {
                _registerQueued(item.TaskHandle, item.Submission);
                return;
            }
            var kind = item.Submission.RegistryKind
                ?? (!string.IsNullOrEmpty(item.Submission.GroupName) ? JobKind.Group : JobKind.OneDragon);
            JobRegistry.Instance.Submit(kind, item.Submission.RegistryName ?? item.Submission.Name ?? "未知", item.Submission.RegistrySource ?? JobSource.Ext,
                item.Submission.Generation > 0 ? item.Submission.Generation : null,
                idempotencyKey: item.Submission.IdempotencyKey,
                jobId: item.TaskHandle, identity: item.Submission.Identity,
                requestFingerprint: item.Submission.PayloadFingerprint, requestOperation: item.Submission.RequestOperation,
                retainUntilAcknowledged: item.Submission.RetainUntilAcknowledged);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "[task.queue] BGI 记录 {Name} 的排队状态时出错，队列仍会按原流程处理。原因：{Reason}（taskHandle={Handle:N}）。",
                TaskDisplayName(item.Submission), exception.GetBaseException().Message, item.TaskHandle);
        }
    }

    /// <summary>[A2.4] 注册表终态推进的容错留痕包装（幂等：已终态返回 false，先写者赢）。</summary>
    private void TryRegistryTerminal(Guid taskHandle, JobState state, string? errorCode, string? message, bool wasCancelled)
    {
        try
        {
            JobRegistry.Instance.TryMarkTerminal(taskHandle, state, errorCode, message, wasCancelled);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "[task.queue] BGI 更新任务最终状态时出错，助手查询时可能仍显示旧状态。原因：{Reason}（taskHandle={Handle:N}，应登记状态 {State}）。",
                exception.GetBaseException().Message, taskHandle, state);
        }
    }

    /// <summary>[A2.4] 注册表 Running 推进的容错留痕包装（幂等：Running→Running 允许重复，终态后返回 false）。</summary>
    private void TryRegistryRunning(Guid taskHandle)
    {
        try
        {
            JobRegistry.Instance.TryMarkRunning(taskHandle);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "[task.queue] BGI 已派发任务，但记录启动状态时出错，助手可能仍显示排队。原因：{Reason}（taskHandle={Handle:N}）。",
                exception.GetBaseException().Message, taskHandle);
        }
    }

    /// <summary>进程退出前调用（App.OnExit）：停 pump、在队项 CTS 全部 Cancel+Dispose（防句柄泄漏）。</summary>
    public void Dispose()
    {
        PendingTask? current;
        lock (_submitLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            current = _current;
            // 进程正常退出也会取消令牌，但不等于用户撤销团购请求。记录实际原因，仍须等待原作业退出。
            foreach (var item in _pending.Values.Append(current).OfType<PendingTask>())
                if (item.Submission.PurchaseAssignment != null && !item.Cts.IsCancellationRequested
                    && !item.OwnedCancellationRequested && !PurchaseStopped(item))
                    item.EnvironmentShutdownRequested = true;
        }

        _channel.Writer.TryComplete();
        _disposeCts.Cancel();

        // 在跑项已从 _pending 移走，关停必须单独通知其执行委托。
        // CTS 可能恰在执行 finally 中释放，取消在锁外并容忍该竞态。
        try
        {
            current?.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 执行已退出。
        }

        List<PendingTask> remaining;
        lock (_submitLock)
        {
            remaining = _pending.Values.ToList();
            _pending.Clear();
        }

        foreach (var item in remaining)
        {
            try
            {
                item.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 并发取消路径已处理
            }

            item.DisposeCtsOnce();
            if (JobRegistry.IsCreated) JobRegistry.Instance.TryConfirmNeverStarted(item.TaskHandle);
        }

        try
        {
            _pumpTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // 关机路径吞异常
        }

        _disposeCts.Dispose();
    }
}
