using System.Text.Json;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record HoeingPolicyExecution(string JobId, BgiEpoch Epoch, bool RegisteredJob,
    CommandExecutor.ExecutionIdentity? NativeRoot = null, string? WorkflowRunId = null);
internal sealed record LocalTaskFailureReport(int Index, int Attempt, string JobId, string RequestKey,
    BgiEpoch Epoch, string Reason);
internal sealed record ManualResetCleanupReceipt(string ResetId, string BatchId, int Generation, string ControlContext);

/// <summary>
/// [P1b] AllReady 批次句柄：收编原 OnAllReadyConfirmedInternal 的 fire-and-forget Task.Run 批次，
/// 使其"有主可寻"——记录 generation、取消令牌（并入原共享 bool _isAllReadySequenceCancelled 的语义：
/// 外部"用户手动停止"与批次内 F11 取消统一走 CTS）、后台任务引用与存活状态。
/// v2 从准备、执行到最终清理始终占用 busy；普通新请求不会取消或取代旧批次。
/// CTS 不 Dispose：批次任务退出路径仍可能读令牌，Dispose 后访问会抛 ObjectDisposedException，批次量少直接放弃回收。
/// </summary>
public sealed class OnlineHoeingBatch
{
    private long _recoveryRevision;
    internal Mistletoe.Shared.CoordinatedStopSignal? RecoveryStopSignal { get; private set; }
    private string? _savedStopSignalName;
    internal bool RecoveryStopSignalMissing => RecoveryStopSignal is null && _savedStopSignalName is not null;
    // The named stop event is a fast inter-process notification, not the durable
    // authority. If both holders exited, use the *original* intent and the current
    // BGI's persisted stop history, never the replacement's initial version alone.
    internal long ConfirmRecoveryStopFence(BgiEpoch epoch, ManualStopFence fence,
        Func<BgiEpoch, bool?> originalProcessAlive)
    {
        lock (_policyGate)
        {
            if (ExplicitStopRequested || IsCancellationRequested || !IsAlive || RecoveryStopSignal?.IsStopped == true)
                throw new BgiStateContinuationStoppedException("原联机请求已经停止，不能重建停止事实");
            if (fence.Epoch != WorkflowStopAuthority.Epoch(epoch) || fence.Version < 0)
                throw new System.IO.IOException("当前进程与停止事实尚未对齐");
            var sameEpoch = ViewModels.CoordinatedBatchLoop.SameEpoch(epoch, ExecutionEpoch);
            if (sameEpoch && _stateContinuationStopVersion is { } original)
            {
                // This version is meaningful only within this exact BGI epoch.
                if (original < fence.Version)
                    throw new BgiStateContinuationStoppedException("原 BGI 停止版本已变化，不恢复原联机请求");
                if (original > fence.Version)
                    throw new System.IO.IOException("同一 BGI 的停止版本不应倒退，等待原停止事实");
            }
            else
            {
                if (ExecutionEpoch is { } previous && !sameEpoch && originalProcessAlive(previous) != false)
                    throw new System.IO.IOException("原 BGI 尚未确认退出，不重建停止授权");
                if (HasComparableCompletionIntent())
                {
                    if (fence.LastManualStopTimestamp >= CompletionIntentTimestamp
                        || fence.PreviousPurchaseStopTimestamp >= CompletionIntentTimestamp)
                        throw new BgiStateContinuationStoppedException("BGI 已收到本轮联机意图之后的停止操作");
                    if (!fence.PreviousStopHistoryKnown)
                        throw new System.IO.IOException("BGI 旧停止记录尚不可核对，保留原联机请求");
                }
                else if (!TakenOver || RecoveryStopSignal is null || !fence.PreviousStopHistoryKnown
                    || fence.Version != 0 || fence.PreviousPurchaseStopTimestamp is not null)
                {
                    // Legacy snapshots without a comparable time can still recover from a
                    // surviving signal and a clean replacement, but not from missing facts.
                    throw new System.IO.IOException("原联机请求时间或停止事实不完整，保留原请求等待核对");
                }
            }
            if (ExecutionEpoch is null || sameEpoch && _stateContinuationStopVersion is null)
            {
                ExecutionEpoch = epoch;
                _stateContinuationStopVersion = fence.Version;
            }
            _savedStopSignalName = null;
            RecoveryStopSignal ??= Mistletoe.Shared.CoordinatedStopSignal.Create();
            return fence.Version;
        }
    }

    private static long CurrentClockOriginUtc() => DateTime.UtcNow.Ticks - System.Diagnostics.Stopwatch.GetElapsedTime(0).Ticks;
    private bool HasComparableCompletionIntent()
    {
        if (CompletionIntentTimestamp <= 0 || CompletionIntentTimestamp > System.Diagnostics.Stopwatch.GetTimestamp()) return false;
        var nowOrigin = CurrentClockOriginUtc();
        // Older checkpoints contain only the monotonic intent time. The original BGI's
        // start time still establishes that it belonged to the current system boot.
        return CompletionIntentClockOriginUtc is { } origin
            ? Math.Abs((double)origin - nowOrigin) <= TimeSpan.FromSeconds(5).Ticks
            : ExecutionEpoch is { } original && original.StartTicksUtc >= nowOrigin - TimeSpan.FromSeconds(5).Ticks;
    }
    internal void EnsureRecoveryStopSignal()
    {
        lock (_policyGate)
        {
            if (RecoveryStopSignalMissing)
                throw new System.IO.IOException("原停止事实已丢失，未取得同一原进程停止围栏前不能创建新授权");
            RecoveryStopSignal ??= Mistletoe.Shared.CoordinatedStopSignal.Create();
        }
        PersistRecovery?.Invoke();
    }
    internal void ObserveRecoveryStopSignal()
    {
        if (RecoveryStopSignal?.IsStopped == true) Cancel();
    }
    internal BgiEpoch? ProcessRecoveryPreviousEpoch { get; private set; }
    internal bool CompletionRecoveryReservationAcquired { get; set; }
    internal BgiEpoch? ManagedCompletionRecoveryEpoch { get; set; }
    internal void RebindExitedProcess(BgiEpoch previous, BgiEpoch replacement, long replacementStopVersion)
    {
        lock (_policyGate)
        {
            if (!PriorityRecoveryEnabled || ExplicitStopRequested || IsCancellationRequested
                || RecoveryStopSignal is null || RecoveryStopSignal.IsStopped || replacementStopVersion < 0
                || !ViewModels.CoordinatedBatchLoop.SameEpoch(ExecutionEpoch, previous)
                || ViewModels.CoordinatedBatchLoop.SameEpoch(previous, replacement))
                throw new InvalidOperationException("原批次停止事实不明或已撤销，不能向新进程恢复");
            ProcessRecoveryPreviousEpoch = previous;
            CompletionRecoveryReservationAcquired = false;
            ExecutionEpoch = replacement;
            _stateContinuationStopVersion = replacementStopVersion;
            TakeoverTicket = null;
            Prepared = false;
            // TakenOver still describes the old exited owner until the current recovery completes.
        }
    }
    internal bool BeginCompletionProcessRecovery(BgiEpoch previous, BgiEpoch replacement,
        string? previousRequestKey, bool nativeResume, Func<BgiEpoch, bool?> originalProcessAlive, bool managedResume = false,
        long replacementStopVersion = 0)
    {
        lock (_policyGate)
        {
            if (!PriorityRecoveryEnabled || !LocalCompletionReady || ExplicitStopRequested || IsCancellationRequested
                || RecoveryStopSignal is null || RecoveryStopSignal.IsStopped || replacementStopVersion < 0
                || !ViewModels.CoordinatedBatchLoop.SameEpoch(ExecutionEpoch, previous)
                || ViewModels.CoordinatedBatchLoop.SameEpoch(previous, replacement)
                || originalProcessAlive(previous) != false
                || _policyExecution is { } held && !ViewModels.CoordinatedBatchLoop.SameEpoch(held.Epoch, previous)
                || _policyTerminalResult?.Epoch is { } resultEpoch && !ViewModels.CoordinatedBatchLoop.SameEpoch(resultEpoch, previous)
                || !(Policy?.Policy == TaskConflictPolicy.RunSpecified
                    || managedResume && ManagedRunId is not null && Policy?.Policy == TaskConflictPolicy.Resume
                    || nativeResume && Policy?.Policy == TaskConflictPolicy.Resume
                        && CommandExecutor.TryReadNativeResumeSnapshot(_suspendedRawData, out _))
                || _policyTerminalResult is { Status: "completed", Cancelled: false }) return false;
            if (_policyStartAttempted || _policyExecution is not null || _policyTerminalResult is not null)
                _failedPolicyAttempts.Add(_policyTerminalResult ?? new BgiTaskQueueStatus
                {
                    TaskHandle = _policyExecution?.JobId, IdempotencyKey = previousRequestKey, Epoch = previous,
                    Status = "failed", ExecutionExitConfirmed = true, ErrorCode = "executor_exited_result_unknown",
                    ErrorMessage = "原执行进程已确认退出，未取得完成结果；保留原尝试并重跑已知任务。",
                });
            _policyAttempt++;
            _policyExecution = null;
            _policyTerminalResult = null;
            _policyRequestIdentity = null;
            _policyStartAttempted = false;
            _policyResultAcknowledged = false;
            _policyCancellation = null;
            PolicySendUnknown = false;
            PolicyTicketReleased = true; // The exited process cannot retain a live reservation.
            NativeResumeRetryPending = nativeResume;
            RebindExitedProcess(previous, replacement, replacementStopVersion);
            return true;
        }
    }

    internal bool RejectUnrecoverableManagedPlanAfterExit(string reason)
    {
        lock (_policyGate)
        {
            if (!PriorityRecoveryEnabled || ManagedRunId is null || Policy?.Policy != TaskConflictPolicy.Resume
                || ExplicitStopRequested || IsCancellationRequested || RecoveryStopSignal is not { IsStopped: false }
                || (ProcessRecoveryPreviousEpoch ?? ExecutionEpoch) is not { } exited
                || ProcessRecoveryPreviousEpoch is not null && (!CompletionRecoveryReservationAcquired || !PolicyTicketReleased)
                || CommandExecutor.ProbeOriginalBgiProcess(exited) != false)
                return false;
            if (_policyTerminalResult is not { Status: "completed", Cancelled: false })
            {
                if (_policyStartAttempted || _policyExecution is not null || _policyTerminalResult is not null)
                    _failedPolicyAttempts.Add(_policyTerminalResult ?? new BgiTaskQueueStatus
                    {
                        TaskHandle = _policyExecution?.JobId, Epoch = exited, Status = "failed", ExecutionExitConfirmed = true,
                        ErrorCode = "original_plan_lost_result_unknown", ErrorMessage = reason,
                    });
                _policyExecution = null;
                _policyTerminalResult = null;
            }
            PolicyRejectedBeforeStart = true;
            PolicyTicketReleased = true;
            _policyResultAcknowledged = true;
            PolicySendUnknown = false;
            CompletionActionWarning = "原计划无法接续：" + reason;
            return true;
        }
    }

    internal void CompleteProcessRecovery()
    {
        lock (_policyGate)
        {
            Prepared = true;
            TakenOver = true;
            ProcessRecoveryPreviousEpoch = null;
            CompletionRecoveryReservationAcquired = false;
        }
    }
    internal CoordinatedRecoveryProgress? RecoveryProgress { get; set; }
    // 当前助手进程独有，不写入 CoordinatedRecoverySnapshot。
    internal readonly HoeingRestartConfirmation Restart = new();

    // Only actual, identity-matched BGI success receipts contribute to the new room action.
    // Index advancement and cached UI state are not evidence of local successful execution.
    private readonly Dictionary<int, RoomOrchestrationBindingEvidence> _roomBindingSuccess = new();
    private long _roomAuthorityRevision = -1;
    private bool _roomTeamSucceeded;
    private bool _roomCleaned;
    private bool _roomSwitchRevoked;
    private bool _roomSwitchClaimed;
    private long _roomReleaseBoundaryUtc;

    // Process-local mailbox receipt: never restore a deferred action into a new BGI session.
    private sealed record TailSwitch(int Index, Guid Job, string Key, BgiEpoch Epoch, TaskCompletionSource<bool> Release);
    private TailSwitch? _tailSwitch;
    private bool NeedsRoomCompletionEvidence => Policy?.RoomSwitch is not null || Volatile.Read(ref _tailSwitch) is not null;

    internal Task<bool>? ReserveTailSwitch(string key, string? job, BgiEpoch? epoch)
    {
        lock (_policyGate)
        {
            var progress = RecoveryProgress;
            if (!IsAlive || IsCancellationRequested || ExplicitStopRequested || !TakenOver || progress is null
                || progress.Index < 0 || progress.Index >= Bindings.Count || Bindings[progress.Index].Type != "group"
                || key != ViewModels.CoordinatedBatchLoop.RequestKey(BatchId, SelfUid, progress.Index, progress.Attempt)
                || !ViewModels.CoordinatedBatchLoop.SameEpoch(epoch, progress.ItemEpoch ?? ExecutionEpoch)
                || !Guid.TryParse(job, out var handle) || progress.JobId is not null &&
                    (!Guid.TryParse(progress.JobId, out var running) || running != handle)) return null;
            // A retry or a later binding supersedes the earlier request. Only one continuation can win.
            _tailSwitch?.Release.TrySetResult(false);
            _tailSwitch = new(progress.Index, handle, key, epoch!, new(TaskCreationOptions.RunContinuationsAsynchronously));
            return _tailSwitch.Release.Task;
        }
    }

    internal void RecordRoomBindingSuccess(int index, int attempt, string jobId, string requestKey,
        BgiEpoch epoch, BgiTaskQueueStatus terminal)
    {
        if (!NeedsRoomCompletionEvidence || index < 0 || index >= Bindings.Count || attempt < 0
            || !Guid.TryParse(jobId, out var expectedJob) || !Guid.TryParse(terminal.TaskHandle, out var actualJob)
            || expectedJob != actualJob || requestKey != terminal.IdempotencyKey
            || requestKey != ViewModels.CoordinatedBatchLoop.RequestKey(BatchId, SelfUid, index, attempt)
            || !ViewModels.CoordinatedBatchLoop.SameEpoch(epoch, terminal.Epoch)
            || terminal is not { Status: "completed", Cancelled: false, ExecutionExitConfirmed: true }
            || terminal.HoeingEvidence is not { } evidence || !evidence.MatchesTerminal(terminal)
            || evidence.Started != evidence.Completed || evidence.Failed != 0 || evidence.Cancelled != 0) return;
        lock (_policyGate)
        {
            if (IsCancellationRequested || _roomSwitchRevoked) return;
            _roomBindingSuccess[index] = new(index, attempt, jobId, requestKey, epoch, evidence.Completed);
        }
    }

    internal void ResetRoomBindingEvidence(int index)
    {
        lock (_policyGate) _roomBindingSuccess.Remove(index);
    }

    internal void ObserveRoomCompletionAuthority(CoordinatedBatchSnapshot state)
    {
        if (!NeedsRoomCompletionEvidence || Start is null || state.Protocol != "hoeing.start.v2"
            || state.BatchId != BatchId || state.Generation != Generation
            || !new HashSet<string>(Start.ParticipantUids, StringComparer.Ordinal).SetEquals(state.ParticipantUids)
            || !state.Bindings.TryGetValue(SelfUid, out var bindings) || !Bindings.SequenceEqual(bindings)) return;
        lock (_policyGate)
        {
            if (state.Revision < _roomAuthorityRevision) return;
            _roomAuthorityRevision = state.Revision;
            _roomTeamSucceeded = state.Phase == "completed" && state.Index == Bindings.Count
                && state.Reason is "" or "shared_recovery"
                && state.Members.Count == Start.ParticipantUids.Count
                && new HashSet<string>(state.Members.Select(m => m.Uid), StringComparer.Ordinal).SetEquals(Start.ParticipantUids)
                && state.Members.All(m => m.Result == "succeeded" || m.HoeingFinished);
            _roomCleaned = _roomTeamSucceeded && state.Members.Any(m => m.Uid == SelfUid && m.Stage == "cleaned");
            if (state.Phase == "aborted") _roomSwitchRevoked = true;
        }
    }

    internal bool RoomTeamSucceeded { get { lock (_policyGate) return _roomTeamSucceeded; } }
    internal long RoomReleaseBoundaryUtc { get { lock (_policyGate) return _roomReleaseBoundaryUtc; } }
    internal bool RoomSwitchRevoked { get { lock (_policyGate) return _roomSwitchRevoked; } }

    internal void RecordRoomReleaseBoundary()
    {
        if (Policy?.RoomSwitch is null) return;
        lock (_policyGate)
            if (_roomReleaseBoundaryUtc == 0) _roomReleaseBoundaryUtc = DateTime.UtcNow.Ticks;
        PersistRecovery?.Invoke();
    }

    internal void RevokeRoomCompletion()
    {
        if (!NeedsRoomCompletionEvidence) return;
        lock (_policyGate) _roomSwitchRevoked = true;
        PersistRecovery?.Invoke();
    }

    // Called exactly once at the authoritative cleaned boundary, before retiring the batch.
    // A separate durable intent must be saved before dispatch; MarkSettled destroys the old recovery signal.
    internal bool TryClaimRoomCompletion()
    {
        lock (_policyGate)
        {
            if (Policy is not { Policy: TaskConflictPolicy.Stop, RoomSwitch.IsValid: true }
                || _roomSwitchClaimed || _roomSwitchRevoked || !IsAlive || IsCancellationRequested || ExplicitStopRequested
                || RecoveryStopSignal?.IsStopped == true || !TakenOver || !LocalSucceeded || LocalTasksFailed || PendingBindingsSkipped
                || !LocalExecutionReleased || !LocalCleanupConfirmed || !PolicyTicketReleased || PolicySendUnknown || PolicyRejectedBeforeStart
                || !_roomTeamSucceeded || !_roomCleaned || ExecutionEpoch is null || StateContinuationStopVersion is null
                || !ViewModels.CoordinatedBatchLoop.SameEpoch(ExecutionEpoch, LocalSuccessEpoch)
                || _roomReleaseBoundaryUtc <= 0 || _roomBindingSuccess.Count != Bindings.Count
                || !_roomBindingSuccess.Values.Any(e => e.NativeCompleted > 0)) return false;
            _roomSwitchClaimed = true;
            return true;
        }
    }

    internal bool RestoredFromRecovery { get; private set; }
    internal int RecoveryOwnerPid { get; private set; }
    internal long RecoveryOwnerStartTicks { get; private set; }
    internal PriorityPlanRecoverySnapshot? ManagedPlanSnapshot { get; set; }
    internal Action? PersistRecovery { get; set; }

    internal CoordinatedRecoverySnapshot CaptureRecovery()
    {
        lock (_policyGate) return new()
        {
            Revision = ++_recoveryRevision,
            Start = Start!, SelfUid = SelfUid, Token = Token, Policy = Policy!, Progress = RecoveryProgress,
            Epoch = ExecutionEpoch, StopVersion = _stateContinuationStopVersion, Ticket = TakeoverTicket,
            IncomingRoomOrchestrationIntentId = IncomingRoomOrchestrationIntentId,
            RecoveryStopSignalName = RecoveryStopSignal?.Name ?? _savedStopSignalName, ProcessRecoveryPreviousEpoch = ProcessRecoveryPreviousEpoch,
            SuspendReceipt = _suspendedRawData, SuspendReceiptEpoch = SuspendReceiptEpoch, ConfigRevisions = new(_configRevisions),
            ConfigTaskIdentities = new(_configTaskIdentities),
            Prepared = Prepared, TakenOver = TakenOver, Stopped = ExplicitStopRequested || RejectedBeforeExecution || RecoveryStopSignal?.IsStopped == true,
            Settled = Volatile.Read(ref _settled) != 0, LocalSucceeded = LocalCompletionReady,
            LocalSuccessEpoch = LocalSuccessEpoch,
            LocalTasksFailed = LocalTasksFailed, CoordinatedSucceeded = CoordinatedSucceeded,
            LocalReleased = LocalExecutionReleased, PolicyStartAttempted = _policyStartAttempted,
            PolicySendUnknown = _policySendUnknown,
            NativeResumeRetryPending = NativeResumeRetryPending, ManagedRunId = ManagedRunId,
            CompletionIntentTimestamp = CompletionIntentTimestamp,
            CompletionIntentClockOriginUtc = CompletionIntentClockOriginUtc,
            ManagedPlanSnapshot = ManagedPlanSnapshot,
            CompletionRecoveryReservationAcquired = CompletionRecoveryReservationAcquired,
            ManagedCompletionRecoveryEpoch = ManagedCompletionRecoveryEpoch,
            PolicyAttempt = _policyAttempt, FailedPolicyAttempts = _failedPolicyAttempts.ToArray(),
            PolicyRequestIdentity = _policyRequestIdentity,
            PolicyPayload = _policySubmitPayload is null ? null : new(_policySubmitPayload),
            PlanContinuation = _planResumeContinuation is null ? null : new(_planResumeContinuation),
            PolicyExecution = _policyExecution, PolicyTerminal = _policyTerminalResult,
            PolicyAcknowledged = _policyResultAcknowledged, PolicyTicketReleased = PolicyTicketReleased,
            PolicyRejected = PolicyRejectedBeforeStart,
            RoomBindingSuccess = _roomBindingSuccess.Values.ToArray(), RoomAuthorityRevision = _roomAuthorityRevision,
            RoomTeamSucceeded = _roomTeamSucceeded, RoomCleaned = _roomCleaned,
            RoomSwitchRevoked = _roomSwitchRevoked, RoomSwitchClaimed = _roomSwitchClaimed,
            RoomReleaseBoundaryUtc = _roomReleaseBoundaryUtc
        };
    }

    internal static OnlineHoeingBatch Restore(CoordinatedRecoverySnapshot saved)
    {
        var batch = new OnlineHoeingBatch(saved.Start, saved.SelfUid, saved.Policy)
        {
            _recoveryRevision = saved.Revision, _policyAttempt = saved.PolicyAttempt,
            NativeResumeRetryPending = saved.NativeResumeRetryPending, ManagedRunId = saved.ManagedRunId,
            CompletionIntentTimestamp = saved.CompletionIntentTimestamp,
            CompletionIntentClockOriginUtc = saved.CompletionIntentClockOriginUtc,
            ManagedPlanSnapshot = saved.ManagedPlanSnapshot,
            RecoveryOwnerPid = saved.OwnerPid, RecoveryOwnerStartTicks = saved.OwnerStartTicks,
            CompletionRecoveryReservationAcquired = saved.CompletionRecoveryReservationAcquired,
            ManagedCompletionRecoveryEpoch = saved.ManagedCompletionRecoveryEpoch,
            Token = saved.Token, RestoredFromRecovery = true, RecoveryProgress = saved.Progress,
            ExecutionEpoch = saved.Epoch, ProcessRecoveryPreviousEpoch = saved.ProcessRecoveryPreviousEpoch,
            StateContinuationEnabled = true,
            StateContinuationStopVersion = saved.StopVersion, TakeoverTicket = saved.Ticket,
            IncomingRoomOrchestrationIntentId = saved.IncomingRoomOrchestrationIntentId,
            SuspendedRawData = saved.SuspendReceipt, SuspendReceiptEpoch = saved.SuspendReceiptEpoch
                ?? (saved.SuspendReceipt is null ? null : saved.ProcessRecoveryPreviousEpoch ?? saved.Epoch),
            Prepared = saved.Prepared, TakenOver = saved.TakenOver,
            CoordinatedSucceeded = saved.CoordinatedSucceeded,
            PolicyStartAttempted = saved.PolicyStartAttempted, PolicyRequestIdentity = saved.PolicyRequestIdentity,
            PolicySendUnknown = saved.PolicySendUnknown ?? (saved.PolicyStartAttempted && saved.PolicyExecution is null
                && !saved.PolicyRejected && !saved.LocalReleased),
            PolicySubmitPayload = CoordinatedRecoveryStore.Materialize(saved.PolicyPayload),
            PlanResumeContinuation = CoordinatedRecoveryStore.Materialize(saved.PlanContinuation),
            PolicyTicketReleased = saved.PolicyTicketReleased, PolicyRejectedBeforeStart = saved.PolicyRejected,
            PolicyResultAcknowledged = saved.PolicyAcknowledged
        };
        if (saved.Policy.RoomSwitch is not null)
        {
            foreach (var evidence in saved.RoomBindingSuccess ?? [])
                if (evidence.Index >= 0 && evidence.Index < batch.Bindings.Count && evidence.Attempt >= 0
                    && evidence.NativeCompleted >= 0 && evidence.Epoch is { ProcessId: > 0, StartTicksUtc: > 0 }
                    && Guid.TryParse(evidence.JobId, out _) && evidence.RequestKey == ViewModels.CoordinatedBatchLoop.RequestKey(
                        batch.BatchId, batch.SelfUid, evidence.Index, evidence.Attempt))
                    batch._roomBindingSuccess[evidence.Index] = evidence;
            batch._roomAuthorityRevision = saved.RoomAuthorityRevision;
            batch._roomTeamSucceeded = saved.RoomTeamSucceeded;
            batch._roomCleaned = saved.RoomCleaned;
            batch._roomSwitchRevoked = saved.RoomSwitchRevoked;
            batch._roomSwitchClaimed = saved.RoomSwitchClaimed;
            batch._roomReleaseBoundaryUtc = saved.RoomReleaseBoundaryUtc;
        }
        batch._savedStopSignalName = saved.RecoveryStopSignalName;
        batch.RecoveryStopSignal = Mistletoe.Shared.CoordinatedStopSignal.Open(saved.RecoveryStopSignalName);
        batch._failedPolicyAttempts.AddRange(saved.FailedPolicyAttempts);
        if (saved.LocalTasksFailed) Volatile.Write(ref batch._localTasksFailed, 1);
        foreach (var revision in saved.ConfigRevisions) batch._configRevisions.Add(revision.Key, revision.Value);
        foreach (var identity in saved.ConfigTaskIdentities) batch._configTaskIdentities.Add(identity.Key, identity.Value);
        if (saved.LocalSucceeded && (saved.LocalSuccessEpoch ?? saved.Progress?.ItemEpoch ?? saved.Epoch) is { } epoch)
        {
            if (saved.LocalTasksFailed) batch.MarkLocalFinishedWithTaskErrors(epoch);
            else batch.MarkLocalSuccess(epoch);
        }
        if (saved.PolicyExecution is { } execution) batch.RecordPolicyExecution(execution);
        if (saved.PolicyTerminal is { } terminal) batch.PolicyTerminalResult = terminal;
        if (saved.LocalReleased)
        {
            batch.MarkLocalExecutionReleased();
            // Physical local release is recoverable. Server cleanup is independently re-queried.
            if (saved.Policy.RoomSwitch is not null) batch.LocalCleanupConfirmed = true;
        }
        if (saved.Stopped || batch.RecoveryStopSignal?.IsStopped == true) batch.Cancel();
        return batch;
    }

    private int _settled;
    private int _stateContinuationEnabled;
    private int _explicitStopRequested;
    internal bool StateContinuationEnabled
    {
        get => Volatile.Read(ref _stateContinuationEnabled) != 0;
        set => Volatile.Write(ref _stateContinuationEnabled, value ? 1 : 0);
    }
    internal static bool IsExplicitStopReason(string reason) => reason is "manual_reset" or "user_stop_all" or "begin_cancelled" or "manual_start_superseded";
    internal bool ExplicitStopRequested => Volatile.Read(ref _explicitStopRequested) != 0;
    private long? _stateContinuationStopVersion;
    internal string? IncomingRoomOrchestrationIntentId { get; private set; }

    internal void FreezeIncomingRoomOrchestrationAuthority(string intentId, BgiEpoch epoch, long stopVersion)
    {
        if (string.IsNullOrWhiteSpace(intentId) || stopVersion < 0 || epoch.ProcessId <= 0 || epoch.StartTicksUtc <= 0)
            throw new InvalidOperationException("编排上线的原停止授权不完整");
        lock (_policyGate)
        {
            if (IncomingRoomOrchestrationIntentId is not null && IncomingRoomOrchestrationIntentId != intentId
                || ExecutionEpoch is not null && !ViewModels.CoordinatedBatchLoop.SameEpoch(ExecutionEpoch, epoch)
                || _stateContinuationStopVersion is { } previous && previous != stopVersion)
                throw new InvalidOperationException("编排上线的停止授权已冻结");
            IncomingRoomOrchestrationIntentId = intentId;
            ExecutionEpoch = epoch;
            StateContinuationStopVersion = stopVersion;
        }
    }

    internal bool MatchesIncomingRoomOrchestrationFence(BgiEpoch? epoch, long? stopVersion)
        => IncomingRoomOrchestrationIntentId is null || ViewModels.CoordinatedBatchLoop.SameEpoch(ExecutionEpoch, epoch)
            && StateContinuationStopVersion is { } frozen && stopVersion == frozen;

    internal long? StateContinuationStopVersion
    {
        get { lock (_policyGate) return _stateContinuationStopVersion; }
        set
        {
            lock (_policyGate)
            {
                if (value is < 0) throw new ArgumentOutOfRangeException(nameof(value));
                if (_stateContinuationStopVersion is { } frozen && value != frozen)
                    throw new InvalidOperationException("本批停止围栏已经冻结，不能替换或清除");
                _stateContinuationStopVersion = value;
            }
        }
    }
    private string? _suspendedRawData;
    internal BgiEpoch? SuspendReceiptEpoch { get; private set; }
    internal string? SuspendedRawData
    {
        get { lock (_policyGate) return _suspendedRawData; }
        set
        {
            lock (_policyGate)
            {
                _suspendedRawData = value;
                if (value is not null) SuspendReceiptEpoch ??= ExecutionEpoch;
            }
        }
    }
    internal bool OriginalResumeWasIdle
    {
        get
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(SuspendedRawData ?? "{}");
                var root = doc.RootElement;
                return root.TryGetProperty("liveTask", out var live) && live.ValueKind == System.Text.Json.JsonValueKind.False
                    && root.TryGetProperty("quiesceConfirmed", out var exited) && exited.ValueKind == System.Text.Json.JsonValueKind.True
                    && root.TryGetProperty("status", out var status) && status.GetString() == "no_task";
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return false; }
        }
    }
    private int _policyAttempt;
    private readonly List<BgiTaskQueueStatus> _failedPolicyAttempts = [];
    internal IReadOnlyList<BgiTaskQueueStatus> FailedPolicyAttempts
    { get { lock (_policyGate) return _failedPolicyAttempts.ToArray(); } }
    internal string PolicyRequestKey => "post-hoeing/" + BatchId + "/" + SelfUid
        + (_policyAttempt == 0 ? "" : "/attempt/" + _policyAttempt);

    internal string? CompletionRequestKey
    {
        get
        {
            lock (_policyGate)
            {
                if (Policy?.Policy == TaskConflictPolicy.RunSpecified) return PolicyRequestKey;
                if (Policy?.Policy != TaskConflictPolicy.Resume) return null;
                var resumeKey = TakeoverTicket is { } ticket ? "resume/" + ticket : null;
                return NativeResumeRetryPending ? resumeKey : _policyRequestIdentity
                    ?? (_planResumeContinuation?.GetValueOrDefault("idempotencyKey") as string) ?? resumeKey;
            }
        }
    }

    internal bool NativeResumeRetryPending { get; set; }
    // Captured with the batch, never minted when its automatic successor starts.
    internal long CompletionIntentTimestamp { get; private set; } = System.Diagnostics.Stopwatch.GetTimestamp();
    internal long? CompletionIntentClockOriginUtc { get; private set; } = CurrentClockOriginUtc();
    internal void FreezeCompletionIntentTimestamp(long timestamp, long? clockOriginUtc = null)
    {
        if (timestamp < 0 || timestamp > System.Diagnostics.Stopwatch.GetTimestamp())
            throw new InvalidOperationException("原联机请求时间不完整");
        lock (_policyGate)
        {
            if (RestoredFromRecovery || Prepared || TakenOver || RecoveryStopSignal is not null)
                throw new InvalidOperationException("原联机请求时间已冻结");
            CompletionIntentTimestamp = timestamp;
            CompletionIntentClockOriginUtc = clockOriginUtc ?? CurrentClockOriginUtc();
        }
    }
    internal string? ManagedRunId { get; set; }
    internal static bool IsPermanentCompletionFailure(string? code) => code is "configuration_changed" or "configuration_not_found"
        or "invalid_configuration_name" or "configuration_revision_mismatch" or "config_revision_mismatch" or "task_disabled" or "invalid_request";

    internal bool RetryFailedCompletion(bool allowNativeResume = false)
    {
        lock (_policyGate)
        {
            if (!PriorityRecoveryEnabled || IsCancellationRequested || ExplicitStopRequested
                || !(Policy?.Policy == TaskConflictPolicy.RunSpecified
                    || allowNativeResume && Policy?.Policy == TaskConflictPolicy.Resume)
                || _policyTerminalResult is not { ExecutionExitConfirmed: true, Status: "failed", Cancelled: false } failed
                || IsPermanentCompletionFailure(failed.ErrorCode)
                || _policyExecution is not { } execution
                || !Guid.TryParse(failed.TaskHandle, out var failedJob) || !Guid.TryParse(execution.JobId, out var runningJob)
                || failedJob != runningJob || !ViewModels.CoordinatedBatchLoop.SameEpoch(failed.Epoch, execution.Epoch))
                return false;
            _failedPolicyAttempts.Add(failed);
            if (Policy?.Policy == TaskConflictPolicy.Resume)
            {
                NativeResumeRetryPending = true;
                TakeoverTicket = null; // The prior resume released it; a new attempt obtains its own idle reservation.
                PolicyTicketReleased = true;
            }
            _policyAttempt++;
            _policyExecution = null;
            _policyTerminalResult = null;
            _policyRequestIdentity = null;
            _policyStartAttempted = false;
            _policyResultAcknowledged = false;
            _policyCancellation = null;
            PolicySendUnknown = false;
            return true;
        }
    }
    internal bool AdoptManagedCompletionRetry(string runId, string requestKey, HoeingPolicyExecution execution)
    {
        lock (_policyGate)
        {
            if (ManagedRunId != runId || Policy?.Policy != TaskConflictPolicy.Resume || !PriorityRecoveryEnabled
                || IsCancellationRequested || ExplicitStopRequested || string.IsNullOrWhiteSpace(requestKey)
                || _policyTerminalResult is not { Status: "failed", ExecutionExitConfirmed: true } previous
                || _policyExecution is not { } old || old.JobId == execution.JobId) return false;
            _failedPolicyAttempts.Add(previous);
            _policyAttempt++;
            _policyExecution = execution;
            _policyRequestIdentity = requestKey;
            _policyTerminalResult = null;
            _policyStartAttempted = true; // The original Runner already accepted this attempt; never send it here.
            _policyResultAcknowledged = false;
            PolicySendUnknown = false;
            return true;
        }
    }

    private string? _policyRequestIdentity;
    internal string? PolicyRequestIdentity
    {
        get { lock (_policyGate) return _policyRequestIdentity; }
        set
        {
            lock (_policyGate)
            {
                if (!string.IsNullOrEmpty(_policyRequestIdentity) && _policyRequestIdentity != value)
                    throw new InvalidOperationException("完成动作请求身份已经冻结，不能替换");
                _policyRequestIdentity = value;
            }
        }
    }
    private IReadOnlyDictionary<string, object?>? _policySubmitPayload;
    internal IReadOnlyDictionary<string, object?>? PolicySubmitPayload
    {
        get { lock (_policyGate) return _policySubmitPayload; }
        set { lock (_policyGate) _policySubmitPayload ??= value is null ? null : new Dictionary<string, object?>(value); }
    }
    private bool _policyStartAttempted;
    internal bool PolicyStartAttempted
    {
        get { lock (_policyGate) return _policyStartAttempted; }
        set { lock (_policyGate) _policyStartAttempted |= value; }
    }
    internal void MarkPolicyStartSending()
    {
        lock (_policyGate)
        {
            if (ExplicitStopRequested || IsCancellationRequested)
                throw new OperationCanceledException("本批已停止，未发送绑定后续", Cts.Token);
            _policyStartAttempted = true;
            _policySendUnknown = true;
        }
        PersistRecovery?.Invoke();
    }

    private BgiTaskQueueStatus? _policyTerminalResult;
    internal BgiTaskQueueStatus? PolicyTerminalResult
    {
        get { lock (_policyGate) return _policyTerminalResult; }
        set
        {
            lock (_policyGate)
            {
                if (value is null) return;
                if (value.Status is not ("completed" or "failed" or "queueCancelled") || !value.ExecutionExitConfirmed)
                    throw new InvalidOperationException("完成动作尚未确认真实退出，不能保存为终态");
                if (_policyTerminalResult is { } previous && (previous.TaskHandle != value.TaskHandle
                    && !(Guid.TryParse(previous.TaskHandle, out var a) && Guid.TryParse(value.TaskHandle, out var b) && a == b)))
                    throw new InvalidOperationException("完成动作终态对应不同任务，保留原结果");
                _policyTerminalResult ??= value;
            }
        }
    }
    private bool _policyResultAcknowledged;
    internal bool PolicyResultAcknowledged
    {
        get { lock (_policyGate) return _policyResultAcknowledged; }
        set { lock (_policyGate) _policyResultAcknowledged |= value; }
    }
    private IReadOnlyDictionary<string, object?>? _planResumeContinuation;
    internal IReadOnlyDictionary<string, object?>? PlanResumeContinuation
    {
        get { lock (_policyGate) return _planResumeContinuation; }
        set { lock (_policyGate) _planResumeContinuation ??= value is null ? null : new Dictionary<string, object?>(value); }
    }
    internal string ControlContext { get; private set; } = "";
    internal CoordinatedControlAuthority.Grant? ControlGrant { get; set; }
    private TimeProvider _controlClock = TimeProvider.System;
    private long _lastControlContact;
    private bool _hasControlContact;
    private int _controlExecutionEnded;
    private int _controlItemSubmitted;
    internal void SetControlItemSubmitted(bool submitted) =>
        Volatile.Write(ref _controlItemSubmitted, submitted ? 1 : 0);
    internal bool ControlExecutionEnded => Volatile.Read(ref _controlExecutionEnded) != 0;
    internal void EndControlExecution() => Interlocked.Exchange(ref _controlExecutionEnded, 1);
    private string _lastControlPhase = "";
    private TimeSpan _runningContactTimeout = TimeSpan.FromSeconds(90);

    internal void FreezeControlContext(string context)
    {
        if (ControlContext.Length != 0 && ControlContext != context)
            throw new InvalidOperationException("批次控制房间身份不能替换");
        ControlContext = context;
    }

    internal void RecordControlContact(CoordinatedBatchSnapshot state, TimeProvider clock, TimeSpan runningTimeout)
    {
        lock (_policyGate)
        {
            _controlClock = clock;
            _lastControlContact = clock.GetTimestamp();
            _hasControlContact = true;
            _lastControlPhase = state.Phase;
            _runningContactTimeout = runningTimeout;
        }
    }

    internal TimeSpan? RemainingRunningControlBudget
    {
        get
        {
            lock (_policyGate)
                return !StateContinuationEnabled && _hasControlContact && TakenOver && _lastControlPhase == "running"
                    && Volatile.Read(ref _controlItemSubmitted) != 0
                    && !ControlExecutionEnded && !IsCancellationRequested && !LocalExecutionReleased && !LocalCleanupConfirmed
                    && Volatile.Read(ref _settled) == 0
                    ? _runningContactTimeout - _controlClock.GetElapsedTime(_lastControlContact) : null;
        }
    }

    internal void RequireRunningControlBudget()
    {
        if (RemainingRunningControlBudget is { } remaining && remaining <= TimeSpan.Zero)
            throw new TimeoutException("原批次控制连接核对已超过运行阶段总预算");
    }

    private int _localSucceeded;
    private int _localExecutionReleased;
    private int _localTasksFailed;
    private int _currentBindingSucceeded;
    internal bool LocalTasksFailed => Volatile.Read(ref _localTasksFailed) != 0;
    internal bool CurrentBindingSucceeded => Volatile.Read(ref _currentBindingSucceeded) != 0;
    internal bool PendingBindingsSkipped { get; set; }
    internal bool LocalTasksFailureAccepted { get; private set; }
    private LocalTaskFailureReport? _localTaskFailureReport;
    internal LocalTaskFailureReport? LocalTaskFailureReport { get { lock (_policyGate) return _localTaskFailureReport; } }

    internal bool ObserveLocalTasksFailureAccepted(CoordinatedBatchSnapshot state)
    {
        lock (_policyGate)
        {
            if (_localTaskFailureReport is not { } report || state.BatchId != BatchId || state.Generation != Generation
                || state.Index != report.Index || state.Attempt != report.Attempt
                || !state.Members.Any(member => member.Uid == SelfUid && member.Result == "local_tasks_failed")) return false;
            LocalTasksFailureAccepted = true;
            return true;
        }
    }

    internal LocalTaskFailureReport? PendingLocalTaskFailureReport(CoordinatedBatchSnapshot state)
    {
        lock (_policyGate) return !IsCancellationRequested && !LocalTasksFailureAccepted
            && state.BatchId == BatchId && state.Generation == Generation && (state.Phase is "running" or "stopping")
            && _localTaskFailureReport is { } report && state.Index == report.Index && state.Attempt == report.Attempt
                ? report : null;
    }

    internal void MarkCurrentBindingStarted()
    {
        lock (_policyGate)
        {
            Volatile.Write(ref _currentBindingSucceeded, 0);
            if (StateContinuationEnabled) { _localTaskFailureReport = null; LocalTasksFailureAccepted = false; }
        }
    }
    internal void MarkCurrentBindingSucceeded() => Volatile.Write(ref _currentBindingSucceeded, 1);
    // The authenticated server may retain an already accepted member report after
    // the helper's last disk write was lost. Preserve its error without inventing a job ID.
    internal void RestoreReportedLocalTaskError(string reason)
    {
        lock (_policyGate)
        {
            Volatile.Write(ref _localTasksFailed, 1);
            FailureReason ??= string.IsNullOrWhiteSpace(reason) ? "服务端已记录本机普通任务失败" : reason;
            CompletionActionWarning ??= "锄地已完成，普通任务有错误，仍按设定执行后续：" + FailureReason;
        }
    }

    internal void RecordLocalTasksFailure(BgiEpoch epoch, string reason, int index, int attempt, string jobId, string requestKey)
    {
        lock (_policyGate)
        {
            if (IsCancellationRequested) return;
            var report = new LocalTaskFailureReport(index, attempt, jobId, requestKey, epoch, reason);
            if (_localTaskFailureReport is { } previous && (previous.Index != index || previous.Attempt != attempt
                || previous.JobId != jobId || previous.RequestKey != requestKey
                || previous.Epoch.ProcessId != epoch.ProcessId || previous.Epoch.StartTicksUtc != epoch.StartTicksUtc))
                throw new InvalidOperationException("普通任务失败回执身份冲突，禁止替换原上报对象");
            _localTaskFailureReport ??= report;
            ExecutionEpoch ??= epoch;
            Volatile.Write(ref _localTasksFailed, 1);
            Outcome = "failed";
            FailureReason ??= reason;
        }
    }
    private Task? _localFinalization;
    private int _localFinishedWithErrors;
    internal bool PriorityRecoveryEnabled => Start?.PriorityRecovery == true;

    // A member's local success is provisional until the joint item has completed for everyone.
    internal void RetryUnfinishedJointItem()
    {
        lock (_policyGate)
        {
            if (!PriorityRecoveryEnabled || _localFinalization is not null || LocalExecutionReleased
                || PolicyExecution is not null || IsCancellationRequested)
                throw new InvalidOperationException("本端后续已经起步或批次已停止，不能重跑共同项");
            Volatile.Write(ref _localSucceeded, 0);
            Volatile.Write(ref _localFinishedWithErrors, 0);
            LocalSuccessEpoch = null;
        }
    }

    internal bool LocalSucceeded => Volatile.Read(ref _localSucceeded) != 0;
    internal bool LocalCompletionReady => LocalSucceeded || Volatile.Read(ref _localFinishedWithErrors) != 0;
    internal string CompletionOutcome => LocalTasksFailed ? "completed_with_errors" : "succeeded";

    internal void MarkLocalFinishedWithTaskErrors(BgiEpoch epoch)
    {
        lock (_policyGate)
        {
            if (IsCancellationRequested) return;
            LocalSuccessEpoch ??= epoch;
            Volatile.Write(ref _localFinishedWithErrors, 1);
            Outcome = "completed_with_errors";
            CompletionActionWarning ??= "锄地已完成，普通任务有错误，仍按设定执行后续：" + FailureReason;
        }
    }
    internal void ConfirmManualResetExecutionReleased()
    {
        // This is physical exit and revocation evidence, not a successful task result.
        Volatile.Write(ref _localExecutionReleased, 1);
        CleanupConfirmed = true;
        LocalCleanupConfirmed = true;
        PolicyTicketReleased = true;
        PersistRecovery?.Invoke();
    }

    internal bool LocalExecutionReleased => Volatile.Read(ref _localExecutionReleased) != 0;
    internal BgiEpoch? ExecutionEpoch { get; set; }
    internal BgiEpoch? LocalSuccessEpoch { get; private set; }
    internal string? TeamFailureReason { get; set; }
    internal Task? LocalFinalizationTask { get { lock (_policyGate) return _localFinalization; } }

    // A final binding has completed as a whole. Native-body progress alone cannot enter this state.
    internal void MarkLocalSuccess(BgiEpoch epoch)
    {
        lock (_policyGate)
        {
            if (IsCancellationRequested) return;
            LocalSuccessEpoch ??= epoch;
            Volatile.Write(ref _localSucceeded, 1);
            Outcome = "succeeded";
        }
    }

    internal Task BeginLocalFinalization(Func<Task> finalize)
    {
        lock (_policyGate)
            return _localFinalization ??= Task.Run(finalize, CancellationToken.None);
    }

    internal void MarkLocalExecutionReleased()
    {
        lock (_policyGate)
        {
            if (!IsCancellationRequested) Volatile.Write(ref _localExecutionReleased, 1);
        }
    }

    // A team reason cannot revoke another endpoint's completed result. An explicit local stop cancels Cts first.
    internal bool PreserveLocalSuccess(string reason) => LocalCompletionReady && !IsCancellationRequested;
    private readonly Dictionary<string, string> _configRevisions = new(StringComparer.Ordinal);
    private readonly object _policyGate = new();
    private HoeingPolicyExecution? _policyExecution;
    private Func<HoeingPolicyExecution, Task<bool>>? _cancelPolicy;
    private Task<bool>? _policyCancellation;
    private CancellationTokenRegistration _policyCancellationRegistration;
    private readonly TaskCompletionSource _policyPhaseFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<bool>? _policyCleanup;
    private Func<Task<bool>>? _cleanupPolicy;
    internal bool HasPolicyCleanup { get; private set; }
    internal bool CancelledPolicyCleanupConfirmed => _policyCleanup is { IsCompletedSuccessfully: true } task && task.Result;
    private bool _policySendUnknown;
    internal bool PolicySendUnknown
    {
        get { lock (_policyGate) return _policySendUnknown; }
        set { lock (_policyGate) _policySendUnknown = value; }
    }
    internal bool PolicyTicketReleased { get; set; }
    internal bool PolicyRejectedBeforeStart { get; set; }
    internal HoeingPolicyExecution? PolicyExecution { get { lock (_policyGate) return _policyExecution; } }

    internal void ConfigurePolicyCancellation(Func<HoeingPolicyExecution, Task<bool>> cancel)
    {
        lock (_policyGate) _cancelPolicy = cancel;
        _policyCancellationRegistration = Cts.Token.Register(RequestPolicyCancellation);
    }

    internal void RecordPolicyExecution(HoeingPolicyExecution execution)
    {
        lock (_policyGate)
        {
            if (_policyExecution is { } previous && (previous.JobId != execution.JobId
                || previous.Epoch.ProcessId != execution.Epoch.ProcessId
                || previous.Epoch.StartTicksUtc != execution.Epoch.StartTicksUtc
                || previous.WorkflowRunId != execution.WorkflowRunId))
                throw new InvalidOperationException("同批收尾出现不同后继身份，保留责任待核对");
            _policyExecution = execution;
            _policySendUnknown = false;
        }
        if (IsCancellationRequested) RequestPolicyCancellation();
    }

    private void RequestPolicyCancellation()
    {
        lock (_policyGate)
        {
            if (StateContinuationEnabled && !ExplicitStopRequested) return;
            if (_policyExecution is null || _cancelPolicy is null) return;
            if (_policyCancellation is not null && (!_policyCancellation.IsCompleted
                || _policyCancellation.IsCompletedSuccessfully && _policyCancellation.Result)) return;
            var execution = _policyExecution;
            var cancel = _cancelPolicy;
            _policyCancellation = Task.Run(async () =>
            {
                try { return await cancel(execution).ConfigureAwait(false); }
                catch { return false; }
            });
        }
    }

    internal Task<bool> WaitPolicyCancellationAsync()
    {
        if (IsCancellationRequested) RequestPolicyCancellation();
        lock (_policyGate) return _policyCancellation
            ?? Task.FromResult(!_policySendUnknown && (!IsCancellationRequested || _policyExecution is null));
    }

    internal void ConfigurePolicyCleanup(Func<Task<bool>> cleanup)
    {
        lock (_policyGate) { HasPolicyCleanup = true; _cleanupPolicy = cleanup; }
        Cts.Token.Register(RequestPolicyCleanup);
    }
    private void RequestPolicyCleanup()
    {
        lock (_policyGate)
        {
            if (!IsCancellationRequested || _cleanupPolicy is null) return;
            if (_policyCleanup is not null && (!_policyCleanup.IsCompleted
                || _policyCleanup.IsCompletedSuccessfully && _policyCleanup.Result)) return;
            var cleanup = _cleanupPolicy;
            _policyCleanup = Task.Run(async () =>
            {
                await _policyPhaseFinished.Task.ConfigureAwait(false);
                try { return await cleanup().ConfigureAwait(false); }
                catch { return false; }
            });
        }
    }
    internal void MarkPolicyPhaseFinished() => _policyPhaseFinished.TrySetResult();
    internal async Task<bool> WaitCancelledPolicyCleanupAsync()
    {
        if (RestoredFromRecovery && IsCancellationRequested)
        {
            // The old sender is gone. Join any replacement finalizer before allowing lookup or cleanup.
            if (LocalFinalizationTask is { } worker)
            {
                try { await worker.ConfigureAwait(false); }
                catch (Exception) { /* Its outcome is reconciled against the original request below. */ }
            }
            MarkPolicyPhaseFinished();
        }
        RequestPolicyCleanup();
        Task<bool>? cleanup;
        lock (_policyGate) cleanup = _policyCleanup;
        return cleanup is not null && await cleanup.ConfigureAwait(false);
    }
    public OnlineHoeingBatch(int generation)
    {
        Generation = generation;
    }

    public OnlineHoeingBatch(CoordinatedBatchSnapshot start, string selfUid, TaskConflictPolicySettings policy)
        : this(start.Generation)
    {
        if (start.Protocol != "hoeing.start.v2" || string.IsNullOrWhiteSpace(start.BatchId)
            || !start.ParticipantUids.Contains(selfUid, StringComparer.Ordinal)
            || !start.Bindings.TryGetValue(selfUid, out var bindings))
            throw new InvalidOperationException("批次身份、成员或绑定快照无效");
        Start = start with
        {
            ParticipantUids = start.ParticipantUids.ToArray(),
            Bindings = start.Bindings.ToDictionary(p => p.Key,
                p => (IReadOnlyList<CoordinatedHoeingBinding>)p.Value.ToArray(), StringComparer.Ordinal),
            IntentGenerations = start.IntentGenerations.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            Members = start.Members.ToArray(),
        };
        SelfUid = selfUid;
        Bindings = bindings.ToArray();
        Policy = new TaskConflictPolicySettings
        {
            Policy = policy.Policy, SpecifiedTaskType = policy.SpecifiedTaskType,
            SpecifiedTaskName = policy.SpecifiedTaskName, SpecifiedTaskPriority = policy.SpecifiedTaskPriority,
            SpecifiedStartMode = policy.SpecifiedStartMode, SpecifiedStartTaskId = policy.SpecifiedStartTaskId,
            SpecifiedStartTaskName = policy.SpecifiedStartTaskName, SpecifiedConfigRevision = policy.SpecifiedConfigRevision,
            SpecifiedWorkflowId = policy.SpecifiedWorkflowId, RoomSwitch = policy.RoomSwitch,
        };
    }

    public CoordinatedBatchSnapshot? Start { get; }
    public string SelfUid { get; } = "";
    public string BatchId => Start?.BatchId ?? "legacy:" + Generation;
    public string Token { get; private set; } = Guid.NewGuid().ToString("N");
    public IReadOnlyList<CoordinatedHoeingBinding> Bindings { get; } = [];
    public TaskConflictPolicySettings? Policy { get; }
    public IReadOnlyDictionary<string, string> ConfigRevisions => _configRevisions;
    public static string ConfigurationKey(string name, bool oneDragon) => (oneDragon ? "onedragon:" : "group:") + name;
    private readonly Dictionary<string, string> _configTaskIdentities = new(StringComparer.Ordinal);

    // 配置组和一条龙都按执行端描述的启用顺序核对。旧快照缺少身份时，只有原修订能补齐身份。
    private static string? TaskIdentity(JsonElement description)
    {
        var enabled = new List<(string Id, string Name, string Schema)>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in description.GetProperty("tasks").EnumerateArray())
        {
            if (task.ValueKind != JsonValueKind.Object || !task.TryGetProperty("enabled", out var flag)
                || !task.TryGetProperty("taskId", out var id) || id.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(id.GetString())) return null;
            var taskId = id.GetString()!;
            // 派生 ID 的末段只是同类任务的出现次序，不能证明重排后仍是同一个任务。
            var end = taskId.StartsWith("project:", StringComparison.Ordinal) ? taskId.IndexOf(':', "project:".Length) : -1;
            if (!ids.Add(end > 0 ? taskId[..end] : taskId)) return null;
            if (flag.ValueKind == JsonValueKind.False) continue;
            if (flag.ValueKind != JsonValueKind.True || !task.TryGetProperty("name", out var name)
                || !task.TryGetProperty("schema", out var schema) || name.ValueKind != JsonValueKind.String
                || schema.ValueKind != JsonValueKind.String) return null;
            enabled.Add((taskId, name.GetString()!, schema.GetString()!));
        }
        if (enabled.Count == 0) return null;
        description.TryGetProperty("startTaskId", out var start);
        if (start.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)) return null;
        var startId = start.ValueKind == JsonValueKind.String ? start.GetString() : null;
        return JsonSerializer.Serialize(new { startId, tasks = enabled.Select(t => new { t.Id, t.Name, t.Schema }) });
    }

    internal bool TryBindConfiguration(string name, bool oneDragon, string revision, JsonElement description, out bool refreshed)
    {
        var key = ConfigurationKey(name, oneDragon);
        var identity = TaskIdentity(description);
        lock (_policyGate)
        {
            refreshed = _configRevisions.TryGetValue(key, out var frozen) && frozen != revision;
            if (string.IsNullOrWhiteSpace(revision) || refreshed && (identity == null
                || !_configTaskIdentities.TryGetValue(key, out var original) || identity != original)) return false;
            if (identity != null) _configTaskIdentities.TryAdd(key, identity);
            _configRevisions[key] = revision;
            return true;
        }
    }

    public void FreezeConfigurationRevision(string name, bool oneDragon, string revision)
    {
        if (string.IsNullOrWhiteSpace(revision)) throw new InvalidOperationException("配置修订缺失");
        var key = ConfigurationKey(name, oneDragon);
        lock (_policyGate)
        {
            if (_configRevisions.TryGetValue(key, out var frozen) && frozen != revision)
                throw new InvalidOperationException("本批配置修订已冻结，不能在执行中替换");
            _configRevisions[key] = revision;
        }
    }
    public string Phase { get; set; } = "preparing";
    public string Message { get; set; } = "正在准备联机锄地";
    public string Outcome { get; set; } = "unknown";
    public string? FailureReason { get; set; }
    internal string? CompletionActionWarning { get; set; }
    private string? _completionPendingMessage;
    internal string? CompletionPendingMessage => Volatile.Read(ref _completionPendingMessage);
    internal bool RecordCompletionPendingMessage(string message) =>
        Interlocked.Exchange(ref _completionPendingMessage, message) != message;
    public string? TakeoverTicket { get; set; }
    public bool CleanupConfirmed { get; set; }
    public bool LocalCleanupConfirmed { get; set; }
    // Process-local authority of this exact batch, never the authority of a
    // reconnect/heartbeat callback or a successor after manual reset.
    internal TaskCenterDriveAuthority? DriveAuthority { get; set; }
    internal bool RejectedBeforeExecution { get; set; }
    // The BGI/host reset is already confirmed. Only this room receipt remains;
    // it does not carry any authority to run tasks or reopen a successor gate.
    internal ManualResetCleanupReceipt? PendingManualResetCleanup { get; set; }
    internal Func<CancellationToken, Task<bool>>? ReconcileControlCleanup { get; set; }
    public bool Prepared { get; set; }
    public bool TakenOver { get; set; }
    public void MarkSettled(bool waitForCallbacks = true, bool allowTailSwitch = false)
    {
        lock (_policyGate)
        {
            Interlocked.Exchange(ref _settled, 1);
            if (_tailSwitch is { } tail)
                tail.Release.TrySetResult(allowTailSwitch && !_roomSwitchRevoked && _roomTeamSucceeded && _roomCleaned
                    && !IsCancellationRequested && !ExplicitStopRequested && LocalSucceeded && !LocalTasksFailed
                    && LocalCleanupConfirmed && !PolicySendUnknown && !PolicyRejectedBeforeStart && CompletionActionWarning is null
                    && RecoveryStopSignal?.IsStopped != true
                    && _roomBindingSuccess.TryGetValue(tail.Index, out var evidence) && evidence.RequestKey == tail.Key
                    && Guid.TryParse(evidence.JobId, out var job) && job == tail.Job
                    && ViewModels.CoordinatedBatchLoop.SameEpoch(tail.Epoch, evidence.Epoch));
        }
        RecoveryStopSignal?.Stop();
        PersistRecovery?.Invoke();
        if (waitForCallbacks) _policyCancellationRegistration.Dispose();
        else _policyCancellationRegistration.Unregister();
        RecoveryStopSignal?.Dispose();
        RecoveryStopSignal = null;
    }

    /// <summary>本轮 AllReady 的代序号（服务端广播值，兼做策略收尾恰好一次守卫的批次键）。</summary>
    public int Generation { get; }
    public bool CoordinatedSucceeded { get; set; }

    /// <summary>批次取消令牌源（原 _isAllReadySequenceCancelled 的承载者）。</summary>
    public CancellationTokenSource Cts { get; } = new();

    /// <summary>批次后台任务（Task.Run 发起后由 MainViewModel 同步回填，回填前视为未启动）。</summary>
    public Task? RunTask { get; set; }

    /// <summary>批次是否仍存活（后台任务已发起且未完结）。</summary>
    public bool IsAlive => Start is not null ? Volatile.Read(ref _settled) == 0 : RunTask is { IsCompleted: false };

    /// <summary>批次是否已被请求取消。</summary>
    public bool IsCancellationRequested => Cts.IsCancellationRequested;

    // CancelAsync publishes cancellation before scheduling callbacks. A stuck callback
    // cannot keep manual reset waiting while holding the batch's policy lock.
    internal Task CancelForManualResetAsync()
    {
        lock (_policyGate)
        {
            if (Volatile.Read(ref _settled) != 0) return Task.CompletedTask;
            Volatile.Write(ref _explicitStopRequested, 1);
            RecoveryStopSignal?.Stop();
            Outcome = "cancelled";
        }
        var cancellation = Cts.CancelAsync();
        PersistRecovery?.Invoke(); // Do not wait for stop callbacks before saving the stop.
        return cancellation;
    }

    /// <summary>请求取消批次（幂等；批次循环在下一次迭代检查点退出）。</summary>
    public void Cancel(bool userInitiated = true)
    {
        lock (_policyGate)
        {
            if (Volatile.Read(ref _settled) != 0 || !userInitiated && (StateContinuationEnabled || LocalExecutionReleased)) return;
            if (userInitiated)
            {
                Volatile.Write(ref _explicitStopRequested, 1);
                RecoveryStopSignal?.Stop();
                Outcome = "cancelled";
            }
        }
        // Publish the durable stop before callbacks, which may block indefinitely.
        // The stopped fast signal/ExplicitStopRequested already exclude a new send.
        try { if (userInitiated && PriorityRecoveryEnabled) PersistRecovery?.Invoke(); }
        finally
        {
            // User callbacks may block. They must not retain the policy lock required
            // to persist or retire this batch during a subsequent manual reset.
            try { Cts.Cancel(); }
            catch (ObjectDisposedException)
            {
                // 防御：理论上不 Dispose 不会命中，保留兜底
            }
        }
        if (userInitiated && !PriorityRecoveryEnabled) PersistRecovery?.Invoke();
    }
}
