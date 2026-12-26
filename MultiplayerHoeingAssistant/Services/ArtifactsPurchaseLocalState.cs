using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

// 仅用于本机派工交接。Accepted 表示已有执行入口接手，任务终态仍由原入口观察。
internal enum PurchaseLaunchResult { Retry, Unconfirmed, Accepted, Failed, Revoked }

internal sealed record PurchaseResetRecovery(string Id, string? BatchId, int Generation, long IntentTimestamp,
    bool NeedsServerReset, bool BgiRebuilt = false, bool ExecutionReady = false, BgiEpoch? OriginalEpoch = null,
    string? ServerRetryId = null, bool ResetAll = false, string[]? RemainingTargets = null,
    int? WorldCleanupBaseline = null, bool OnlineAfterReset = false)
{
    internal IReadOnlyList<string> Targets(string uid) => ResetAll ? RemainingTargets ?? ["*"] : [uid];
}

// 团购需要保留原上线代次、当前轮请求键和本机已处理回执。不是新任务中心：
// 配置组由原 BGI 作业登记观察，计划由原 TaskCenter 接管和恢复。
internal sealed class ArtifactsPurchaseLocalState
{
    public int? OnlineGeneration { get; set; } // null=尚未自动上线；0=已人工撤回/本批已结清
    public int LastGeneration { get; set; }
    public int LastRawGeneration { get; set; }
    public bool RegistrationPending { get; set; }
    public DateTimeOffset? LastLocalStopUtc { get; set; }
    // 指令尚未领取时本机已明确停止。必须按原指令补交撤销，而不是把迟到通知当作普通受理。
    public string? DeclinedManualId { get; set; }
    public DateTimeOffset? ManualWorkUtc { get; set; }
    public long? ManualWorkflowTimestamp { get; set; }
    public string? ManualWorkflowRunId { get; set; }
    public long? LastManualStartTimestamp { get; set; }
    // 只用于判断本机启动、重置记录能否与当前 Stopwatch 读数比较。不要用作任务身份。
    public long? OperationClockOriginUtcTicks { get; set; }
    public string? ManualWorkJob { get; set; }
    public BgiEpoch? ManualWorkEpoch { get; set; }
    [JsonIgnore] internal int ManualWorkInFlight;
    [JsonIgnore] internal bool ReadFailed;
    [JsonIgnore] internal DateTime NextBulkCheckUtc;
    [JsonIgnore] internal DateTime NextRegistrationReportUtc;

    internal bool ManualWorkPending => ManualWorkUtc != null;

    internal void ClearManualWork()
    {
        ManualWorkUtc = null;
        ManualWorkflowTimestamp = null;
        ManualWorkflowRunId = null;
        ManualWorkEpoch = null;
        ManualWorkJob = null;
    }

    internal void MarkWaitingStop(string id)
    {
        lock (_ackGate) StoppedActionIds.Add(id);
    }

    // 用同一次回复中指令的年龄换算成本机时间。与本机操作重叠的在途请求优先保留本机操作。
    internal static PurchaseInstruction LocalManualTime(PurchaseInstruction instruction, DateTimeOffset? serverTime,
        DateTimeOffset sentAt)
    {
        if (instruction.Kind is not ("ManualOnline" or "ResetLocal" or "StopPurchase" or "StartRound")
            || instruction.RequestedAtUtc is not { } issued || serverTime is not { } now)
            return instruction;
        var age = now > issued ? now - issued : TimeSpan.Zero;
        return instruction with { RequestedAtUtc = age < sentAt - DateTimeOffset.MinValue ? sentAt - age : DateTimeOffset.MinValue };
    }

    internal bool IsObsoleteManual(PurchaseInstruction instruction) => LastLocalStopUtc is { } stopped
        && instruction.RequestedAtUtc is { } issued && issued <= stopped;

    internal void RememberLocalStop(DateTimeOffset stopped)
    {
        if (LastLocalStopUtc == null || LastLocalStopUtc < stopped) LastLocalStopUtc = stopped;
    }

    // 换登记号不是新的上线授权。保留被替换的确切编号，以便迟到的本次撤回仍能撤回原请求。
    public int RenewalGeneration { get; set; }
    public bool RenewalOfConfirmedRegistration { get; set; }
    public HashSet<int> ReplacedRegistrationGenerations { get; set; } = [];
    public int? UnconfirmedRegistrationFallback { get; set; }
    public string? RegisteredBatchId { get; set; }
    internal bool MatchesReplacedRegistration(int generation) => RenewalGeneration == LastGeneration
        && ReplacedRegistrationGenerations.Contains(generation);

    internal void ResetRegistrationRecovery()
    {
        RenewalGeneration = 0;
        RenewalOfConfirmedRegistration = false;
        ReplacedRegistrationGenerations.Clear();
        UnconfirmedRegistrationFallback = null;
        RegisteredBatchId = null;
        NextRegistrationReportUtc = default;
        NonMatchingBgiStopTimestamp = null;
        if (Round == null && Ticket == null && !SendGateClosed) StopVersion = null;
    }

    internal int RenewRegistration(OnlineIntentLifecycle intents, int expected, PurchaseRegistration? registration)
    {
        lock (_ackGate)
        {
            // RegistrationPending 只是回执状态，不是请求存活状态：已正式报名的占位小号
            // 重连或控制房租约过期后也可能发生编号冲突。
            if (registration is not { Registered: false, GenerationFloor: > 0 }
                || registration.BlockedReason is { Length: > 0 } reason && reason != "上线编号与本执行端的历史登记冲突，等待重新登记"
                || ReadFailed || Revoked || OnlineGeneration != expected || LastGeneration != expected || Round != null
                || Ticket != null || SendGateClosed || Completion != null || ResetRecovery != null
                || PendingDirectIntent != null || Lifetime.IsCancellationRequested) return 0;
            int next = intents.RenewPurchaseRegistration(expected, registration.GenerationFloor);
            if (next == 0) return 0;
            if (RenewalGeneration != expected)
            {
                ReplacedRegistrationGenerations.Clear();
                if (UnconfirmedRegistrationFallback != expected) UnconfirmedRegistrationFallback = null;
            }
            if (!RegistrationPending)
            {
                UnconfirmedRegistrationFallback = expected;
                RenewalOfConfirmedRegistration = true;
            }
            else if (UnconfirmedRegistrationFallback == expected) RenewalOfConfirmedRegistration = true;
            ReplacedRegistrationGenerations.Add(expected);
            // 下限可能来自另一份已结束的历史授权，不得把它作为本次请求的精确停止别名。
            RenewalGeneration = next;
            foreach (var id in _liveManualOnlineAcks.Keys.ToArray())
                if (_liveManualOnlineAcks[id] == expected) _liveManualOnlineAcks[id] = next;
            if (AutomaticHolderGeneration == expected) AutomaticHolderGeneration = next;
            if (HolderResetOnlineGeneration == expected) HolderResetOnlineGeneration = next;
            if (LastWaitingActionGeneration == expected) LastWaitingActionGeneration = next;
            OnlineGeneration = LastGeneration = next;
            RegistrationPending = true;
            return next;
        }
    }
    public long? OnlineIntentTimestamp { get; set; }
    // 确认不属于本次自动占位的那一条 BGI 停止；后续收尾/重启仍使用原上线时间，
    // 只排除同一条已经核对过的历史记录，不排除更新停止。
    public long? NonMatchingBgiStopTimestamp { get; set; }
    public PurchaseResetRecovery? ResetRecovery { get; set; }
    public int? ResetWithdrawnGeneration { get; set; }
    public string? LastPurchaseResetId { get; set; }
    public string? CompletedPurchaseResetId { get; set; }
    public long? LastPurchaseResetTimestamp { get; set; }
    public string? HolderReleaseIntentId { get; set; }
    public long? HolderReleaseIntentTimestamp { get; set; }
    public bool HolderReleaseOnlyWhileSwitching { get; set; }
    [JsonIgnore] internal CancellationToken? HolderReleaseSwitchToken { get; set; }
    public int? AutomaticHolderGeneration { get; set; }
    public int? HolderResetOnlineGeneration { get; set; }
    // 每批只清理一次已确认退出的旧占位执行现场。断线重试继续沿用原登记号。
    public string? HolderRecoveryBatchId { get; set; }
    // 只在主号重置成功后到下一次报名之间保留 BGI 原始基线。LastGeneration 是助手登记号。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ResetBgiGeneration { get; set; }
    public string? HolderReleaseRoundId { get; set; }
    public PurchaseContext? ExitedHolderContext { get; set; }
    public string? HolderReleaseStartInstructionId { get; set; }
    public bool RearmHolderAfterReset { get; set; }
    public bool RearmMainAfterReset { get; set; }
    [JsonIgnore] internal bool RearmAfterReset => RearmHolderAfterReset || RearmMainAfterReset;
    public string? BulkRoute { get; set; }
    public bool BulkRouteChecked { get; set; }
    public string? CompletedBatchId { get; set; }
    public HashSet<string> Handled { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> PendingAcknowledgements { get; set; } = new(StringComparer.Ordinal);
    private readonly object _ackGate = new();
    private readonly Dictionary<string, int> _liveManualOnlineAcks = new(StringComparer.Ordinal);
    internal bool IsHandled(string id) { lock (_ackGate) return Handled.Contains(id); }
    internal string[] PendingAcks() { lock (_ackGate) return PendingAcknowledgements.ToArray(); }
    // 物理重置完成后，磁盘写入失败不能让服务端一直扣住本机重新报名。
    // 只确认已完成的原重置。未保存的派工、后继和其他通知仍由原恢复流程核对。
    internal string[] CompletedResetAcks(IEnumerable<string> pending)
    {
        lock (_ackGate)
            return pending.Where(id => id == CompletedPurchaseResetId && Handled.Contains(id)).ToArray();
    }
    internal string[] LiveManualOnlineAcks(int generation)
    {
        lock (_ackGate)
            return PendingAcknowledgements.Where(id => _liveManualOnlineAcks.GetValueOrDefault(id) == generation).ToArray();
    }
    internal void AcksDelivered(IEnumerable<string> ids)
    {
        lock (_ackGate)
            foreach (var id in ids) { PendingAcknowledgements.Remove(id); _liveManualOnlineAcks.Remove(id); }
    }
    internal void MarkHandled(string id)
    {
        lock (_ackGate)
        {
            Handled.Add(id);
            PendingAcknowledgements.Add(id);
        }
    }
    public ArtifactsPurchaseLocalRound? Round { get; set; }
    public PurchaseInstruction? Waiting { get; set; }
    public PurchaseInstruction? Completion { get; set; }
    public string? LastWaitingActionId { get; set; }
    public int LastWaitingActionGeneration { get; set; }
    public string? LastCompletionActionId { get; set; }
    public string? WaitingWorkflow { get; set; }
    public string? CompletionWorkflow { get; set; }
    public int LastCompletionActionGeneration { get; set; }
    public HashSet<string> StoppedActionIds { get; set; } = new(StringComparer.Ordinal);
    public bool ReleaseStoppedTakeover { get; set; }

    internal string[] PendingActionStops() { lock (_ackGate) return StoppedActionIds.ToArray(); }
    internal string? MarkActionStops(int? generation)
    {
        lock (_ackGate)
        {
            if (LastWaitingActionId is { } wait && (generation == null || LastWaitingActionGeneration <= generation.Value))
                StoppedActionIds.Add(wait);
            if (LastCompletionActionId is { } completion && (generation == null || LastCompletionActionGeneration <= generation.Value))
            {
                StoppedActionIds.Add(completion);
                return completion;
            }
            return null;
        }
    }
    internal void MarkActionStopped(string id)
    {
        lock (_ackGate)
        {
            StoppedActionIds.Remove(id);
            if (LastWaitingActionId == id) LastWaitingActionId = null;
            if (LastCompletionActionId == id) LastCompletionActionId = null;
        }
    }
    public string? Ticket { get; set; }
    public BgiEpoch? Epoch { get; set; }
    public int TakeoverGeneration { get; set; }
    public long? StopVersion { get; set; }
    public string? ManagedRunId { get; set; }
    public string? SuspendedRawData { get; set; }
    public string? ResumeJobId { get; set; }
    public bool SendGateClosed { get; set; }
    public bool TakeoverPrepared { get; set; }
    public bool TakeoverReady { get; set; }
    public bool TakeoverReleased { get; set; }
    public TaskConflictPolicySettings? Policy { get; set; }

    // 新的人工上线指令允许解除旧撤回；仍保持现有已上线代次，不重复启动原轮次。
    internal int AcceptManualOnline(PurchaseInstruction instruction, OnlineIntentLifecycle intents)
    {
        if (IsHandled(instruction.Id) || IsObsoleteManual(instruction) || Round != null || Completion != null || Ticket != null || SendGateClosed) return 0;
        var generation = intents.ArmedOnlineGeneration ?? intents.RaiseLocalIntent("command", null, null, onlyIfIdle: true);
        if (generation <= 0) return 0;
        if (LastGeneration != generation || Revoked)
        {
            ResetRegistrationRecovery();
            BulkRoute = null;
            BulkRouteChecked = false;
            Policy = null;
            WaitingLaunch = null;
            CompletionLaunch = null;
        }
        LastGeneration = generation;
        RegistrationPending = true;
        if (instruction.RequestedAtUtc is { } issued && ManualWorkUtc <= issued) ClearManualWork();
        // 使用原指令被接受的时刻，而不是几小时后领取/补报的时刻。正在候场的更新人工确认
        // 可以明确更新授权，但迟到的确认不覆盖已存在的较新本机上线。
        var requested = instruction.RequestedAtUtc is { } requestedAt
            ? (long)Math.Max(1, Stopwatch.GetTimestamp()
                - Math.Max(0, (DateTimeOffset.UtcNow - requestedAt).TotalSeconds) * Stopwatch.Frequency)
            : (long?)null;
        OnlineIntentTimestamp = Math.Max(requested ?? intents.ReadArmedIntentTimestamp(generation) ?? 1,
            OnlineGeneration == generation && !Revoked ? OnlineIntentTimestamp ?? 1 : 1);
        LastManualStartTimestamp = Math.Max(LastManualStartTimestamp ?? 1, OnlineIntentTimestamp.Value);
        NonMatchingBgiStopTimestamp = null;
        StopVersion = null;
        AutomaticHolderGeneration = null;
        HolderResetOnlineGeneration = null;
        RearmMainAfterReset = false;
        RearmHolderAfterReset = false;
        ResetBgiGeneration = null;
        PendingDirectIntent = null;
        OnlineGeneration = generation;
        CompletedBatchId = null;
        if (Lifetime.IsCancellationRequested) Lifetime = new CancellationTokenSource();
        Revoked = false;
        intents.NoteReportPending(generation);
        lock (_ackGate)
        {
            MarkHandled(instruction.Id);
            _liveManualOnlineAcks[instruction.Id] = generation;
        }
        return generation;
    }

    internal static TaskConflictPolicySettings CompletionPolicy(PurchaseInstruction instruction, TaskConflictPolicySettings binding)
        => instruction.RunCompletionAction == false ? new() { Policy = TaskConflictPolicy.Stop } : binding;

    // 仅用于已证实未受理的请求。再次申请前仍须校验原上线意图、停止版本、房间和占用。
    internal static PurchaseLaunchResult ClassifyRejection(string? code) => code switch
    {
        "manual_stop_fence" or "purchase_withdrawn" or "reset_superseded" => PurchaseLaunchResult.Revoked,
        "execution_occupied" or "facade_init_failed" or "config_transfer_in_progress" or "bgi_epoch_unknown"
            or "f11_active" or "reset_in_progress"
            or "task_queue_unavailable" or "state_unavailable" or "numbered_channel_required" or "task_busy"
            or "manual_stop_cooldown" or "stale_epoch" or "takeover_conflict" or "service_unavailable"
            or "submission_conflict" or "pending_conflict" or "ticket_suppressed" or "ticket_conflict"
            or "not_selected" or "not_due" or "window_closed" or "prerequisite_not_ready" or "lease_not_valid"
            or "eligibility_lost" or "abandoned_before_send"
            or "queue_full" or "queue_unavailable" or "config_unavailable" => PurchaseLaunchResult.Retry,
        _ when BgiNotSentException.IsKnownEvidenceCode(code) => PurchaseLaunchResult.Retry,
        null or "" or "result_unknown" => PurchaseLaunchResult.Unconfirmed,
        _ => PurchaseLaunchResult.Failed
    };

    [JsonIgnore] internal string Identity { get; set; } = "";
    [JsonIgnore] internal bool IsPurchaseRoom { get; set; }
    [JsonIgnore] internal string? PendingDirectIntent { get; set; }
    [JsonIgnore] internal volatile bool Revoked;
    [JsonIgnore] internal CancellationTokenSource Lifetime { get; set; } = new();
    [JsonIgnore] internal bool GateAttached { get; set; }
    [JsonIgnore] internal Task<PurchaseLaunchResult>? CompletionLaunch { get; set; }
    [JsonIgnore] internal CancellationTokenSource? CompletionCancellation { get; set; }
    [JsonIgnore] internal Task<PurchaseLaunchResult>? WaitingLaunch { get; set; }
    [JsonIgnore] internal CancellationTokenSource? WaitingCancellation { get; set; }
    // 确定拒绝后只暂停同一派工的同一绑定。可恢复的未受理会清除此标记，未决发送仍由原准入核对。
    [JsonIgnore] internal string? WaitingBindingAttempted { get; set; }

    private static string StatePath(string identity) => Path.Combine(AssistantDataDirectory.ExecutionRoot,
        "artifacts-purchase-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))[..32] + ".json");

    internal static ArtifactsPurchaseLocalState Load(string identity)
    {
        var path = StatePath(identity);
        ArtifactsPurchaseLocalState state;
        try
        {
            state = JsonSerializer.Deserialize<ArtifactsPurchaseLocalState>(File.ReadAllText(path))
                ?? throw new JsonException("团购记录为空");
        }
        catch (FileNotFoundException) { state = new(); }
        catch (DirectoryNotFoundException) { state = new(); }
        state.Identity = identity;
        if (state.LastPurchaseResetTimestamp != null || state.LastManualStartTimestamp != null || state.OnlineIntentTimestamp != null
            || state.Round?.DispatchTimestamp != null || state.NonMatchingBgiStopTimestamp != null)
        {
            var now = Stopwatch.GetTimestamp();
            var origin = DateTime.UtcNow.Ticks - Stopwatch.GetElapsedTime(0, now).Ticks;
            // 旧记录没有时钟基准。文件早于本次开机，或读数在未来时，不能据此拒绝新重置。
            var tolerance = TimeSpan.FromSeconds(5).Ticks;
            var differentClock = state.OperationClockOriginUtcTicks is { } saved
                ? Math.Abs((double)saved - origin) > tolerance
                : File.GetLastWriteTimeUtc(path).Ticks < origin - tolerance;
            if (differentClock || state.LastPurchaseResetTimestamp > now) state.LastPurchaseResetTimestamp = null;
            if (differentClock || state.LastManualStartTimestamp > now) state.LastManualStartTimestamp = null;
            if (differentClock || state.OnlineIntentTimestamp > now) state.OnlineIntentTimestamp = null;
            if (differentClock || state.NonMatchingBgiStopTimestamp > now) state.NonMatchingBgiStopTimestamp = null;
            if (state.Round is { } round && (differentClock || round.DispatchTimestamp > now)) round.DispatchTimestamp = null;
            state.OperationClockOriginUtcTicks = origin;
        }
        state.Revoked = state.OnlineGeneration == 0 && state.CompletedBatchId == null;
        return state;
    }

    private string? _lastSaved;

    // 本机记录保存失败不阻断能继续的游戏执行；同一进程仍保留事实，下一轮同步补写。
    internal bool Save()
    {
        lock (_ackGate)
        {
            if (ReadFailed) return false; // 读取失败不能拿临时空对象覆盖原有未决作业。
            if (LastPurchaseResetTimestamp == null && LastManualStartTimestamp == null && OnlineIntentTimestamp == null
                && Round?.DispatchTimestamp == null && NonMatchingBgiStopTimestamp == null)
                OperationClockOriginUtcTicks = null;
            else OperationClockOriginUtcTicks ??= DateTime.UtcNow.Ticks - Stopwatch.GetElapsedTime(0).Ticks;
            var json = JsonSerializer.Serialize(this);
            if (json == _lastSaved) return true;
            if (!LocalPeerSyncService.WriteFileAtomic(StatePath(Identity), json)) return false;
            _lastSaved = json;
            return true;
        }
    }
}

internal sealed class ArtifactsPurchaseLocalRound
{
    public required PurchaseContext Context { get; init; }
    public required string Group { get; init; }
    public string InstructionId { get; init; } = "";
    // 原派工签发时刻，仅用于判断自动待命小号是否已进入被停止的本轮执行范围。
    // 不替换原报名时间或生成新的人工授权。
    public long? DispatchTimestamp { get; set; }
    public int RecoveryAttempt { get; set; }
    public string Key => "purchase/" + Context.RoundId + "/" + Context.LocalUid + "/" + InstructionId
        + (RecoveryAttempt == 0 ? "" : "/resume-" + RecoveryAttempt) + "/" + Epoch?.StartTicksUtc;

    internal bool CanRecoverEnvironment(BgiTaskQueueStatus? terminal) => !StopRequested && !EndRequested
        && !NeedsStopObservation && !ShouldReleaseBeforeStart && terminal is
            { ErrorCode: "purchase_environment_lost" or "task_busy" or "takeover_conflict" or "preempt_timeout"
                or "account_preparation_not_started" or "queue_unavailable", Status: "failed", ExecutionExitConfirmed: true }
        && (!IsHolder || !Snapshot.Members.Any(m => m.Uid == Context.LocalUid
            && (m.ReleaseRequested || m.Released || m.RegionInvalid)));

    internal void BeginEnvironmentRecovery()
    {
        RecoveryAttempt++;
        PreviousProcessMayHaveStarted = true;
        JobId = null;
        Submitted = false;
        AcknowledgedSequence = 0;
        AppliedSnapshotAtUtc = default;
        NativeTerminal = null;
        TerminalKind = TerminalReason = null;
    }
    public BgiEpoch? Epoch { get; set; }
    public string? JobId { get; set; }
    public bool Submitted { get; set; }
    public bool EverSubmitted { get; set; }
    public bool NativeStarted { get; set; }
    public bool ConfigStarted { get; set; }
    public bool EndRequested { get; set; }
    public bool StopRequested { get; set; }
    public bool NeedsStopObservation { get; set; }
    public bool YieldBeforeStart { get; set; }
    public bool PausedBeforeStart { get; set; }
    // 开关命令可能在继续之后再次送达，按本次派工保存已生效的操作号。
    public HashSet<string> AppliedPauseCommands { get; set; } = [];
    public bool PreviousProcessMayHaveStarted { get; set; }
    [JsonIgnore] internal bool HasProvenNeverStarted => !NeedsStopObservation && !Submitted && !EverSubmitted
        && !PreviousProcessMayHaveStarted && !ConfigStarted && !NativeStarted;

    internal bool QueueCancellationProvesNoExecution(BgiTaskQueueStatus? status) =>
        status is { Status: "queueCancelled", ExecutionExitConfirmed: true } && !PreviousProcessMayHaveStarted
        && !ConfigStarted && !NativeStarted && !NeedsStopObservation
        && !Snapshot.Members.Any(m => m.Uid == Context.LocalUid && m.WasPositioned);

    [JsonIgnore] internal bool ShouldReleaseBeforeStart => IsHolder && HasProvenNeverStarted
        && (Snapshot.CollectionTimedOut || Snapshot.Members.Any(m => m.Uid == Context.LocalUid
            && (m.ReleaseRequested || m.Released || m.RegionInvalid)));
    public bool ManualTakeover { get; set; }
    public long AcknowledgedSequence { get; set; }
    public PurchaseSnapshot Snapshot { get; set; } = new(false, []);
    [JsonIgnore] public DateTime SnapshotAtUtc { get; set; }
    [JsonIgnore] internal DateTime AppliedSnapshotAtUtc { get; set; }
    public PurchasePhase? NativeTerminal { get; set; }
    public string? TerminalKind { get; set; }
    public string? TerminalReason { get; set; }
    [JsonIgnore] public bool IsHolder => Context.LocalUid != Context.HostUid;
}

internal sealed record ArtifactsPurchaseSequencedReport(long Sequence, PurchaseReport Report);
internal sealed record ArtifactsPurchaseExchange(bool Active, IReadOnlyList<ArtifactsPurchaseSequencedReport>? Reports);
