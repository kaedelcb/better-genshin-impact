using System.IO;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    internal sealed class CompletionContinuationPorts
    {
        internal required Action RequireAuthority { get; init; }
        internal required Func<CancellationToken, Task<bool>> Prepare { get; init; }
        internal required Func<CancellationToken, Task<CommandResult>> Start { get; init; }
        internal required Func<CancellationToken, Task<BgiTaskQueueStatus?>> Query { get; init; }
        internal required Func<CancellationToken, Task<bool>> Reconcile { get; init; }
        internal required Func<BgiTaskQueueStatus, CancellationToken, Task<bool>> Acknowledge { get; init; }
        internal Func<CancellationToken, Task> Delay { get; init; } = ct => Task.Delay(1000, ct);
        internal Action<string>? Waiting { get; init; }
        internal bool RetainedResult { get; init; }
        internal bool CanRetryNativeResume { get; init; }
        internal Func<CancellationToken, Task<bool>>? EnsureExecutor { get; init; }
        internal Func<CancellationToken, Task<bool>>? ConfirmRetryReservationReleased { get; init; }
        internal Func<string?>? ExpectedRequestKey { get; init; }
        internal bool RegisteredJob { get; init; } = true;
        internal bool WorkflowRun { get; init; }
    }

    // The same worker is used by the actual UI path and deterministic transport fixtures.
    internal static async Task RunCompletionContinuationAsync(OnlineHoeingBatch batch,
        CompletionContinuationPorts io, CancellationToken ct)
    {
        bool SameJob(string? a, string? b) => io.WorkflowRun
            ? !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.Ordinal)
            : Guid.TryParse(a, out var left) && Guid.TryParse(b, out var right) && left == right;
        bool ValidHandle(string? handle) => io.WorkflowRun ? !string.IsNullOrWhiteSpace(handle)
            : Guid.TryParse(handle, out var job) && job != Guid.Empty;
        string? ExpectedKey() => io.ExpectedRequestKey?.Invoke()
            ?? (io.RetainedResult ? batch.PolicyRequestKey : null);
        var noExecutionNeeded = false;
        try
        {
        while (true)
        {
            batch.ObserveRecoveryStopSignal();
            ct.ThrowIfCancellationRequested();
            batch.PersistRecovery?.Invoke();
            io.RequireAuthority();
            try
            {
                if (io.EnsureExecutor is { } ensure && !await ensure(ct).ConfigureAwait(false))
                {
                    io.Waiting?.Invoke("原执行进程与恢复条件尚未确认，保留同一安排等待");
                    await io.Delay(ct).ConfigureAwait(false);
                    continue;
                }
                batch.ObserveRecoveryStopSignal();
                ct.ThrowIfCancellationRequested();
                var recordsReady = false;
                if (batch.PolicyExecution is not null || batch.PolicyTicketReleased || batch.PolicyRejectedBeforeStart)
                {
                    try { recordsReady = await io.Reconcile(ct).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not ControlContextRevokedException
                        && !ct.IsCancellationRequested)
                    { io.Waiting?.Invoke("完成动作继续执行，原计划记录待补：" + ex.Message); }
                }

                if (recordsReady && batch.PolicyRejectedBeforeStart && batch.PolicyExecution is null)
                {
                    batch.MarkLocalExecutionReleased();
                    return;
                }
                if (batch.PolicyTerminalResult is { } terminal)
                {
                    if (batch.PriorityRecoveryEnabled && terminal.Status is "failed" or "queueCancelled"
                        && (batch.Policy?.Policy == TaskConflictPolicy.RunSpecified || io.CanRetryNativeResume)
                        && io.ConfirmRetryReservationReleased is { } confirmReleased
                        && !await confirmReleased(ct).ConfigureAwait(false))
                    {
                        io.Waiting?.Invoke("原恢复任务已退出，接管释放事实暂未取回，保留原票据继续核对");
                        await io.Delay(ct).ConfigureAwait(false);
                        continue;
                    }
                    if (batch.RetryFailedCompletion(io.CanRetryNativeResume))
                    {
                        // Only a confirmed exit can allocate the next attempt. Save the failed
                        // receipt first; auxiliary acknowledgement/old-plan records cannot veto retry.
                        batch.PersistRecovery?.Invoke();
                        try { await io.Acknowledge(terminal, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        { io.Waiting?.Invoke("前次失败已保留，结果确认待补：" + ex.Message); }
                        io.Waiting?.Invoke("绑定后续执行失败，原执行已退出，继续同一安排的下一次尝试");
                        await io.Delay(ct).ConfigureAwait(false);
                        continue;
                    }
                    if (recordsReady) batch.MarkLocalExecutionReleased();
                    // Save the actual result before acknowledging. An acknowledgement failure never restarts it.
                    if (recordsReady && !batch.PolicyResultAcknowledged)
                    {
                        batch.PolicyResultAcknowledged = ExpectedKey() is null
                            || await io.Acknowledge(terminal, ct).ConfigureAwait(false);
                        if (!batch.PolicyResultAcknowledged)
                            io.Waiting?.Invoke("完成动作已经结束，结果确认待补");
                    }
                    if (recordsReady && batch.PolicyResultAcknowledged) return;
                }
                else if (batch.PolicyExecution is { } known)
                {
                    var observed = await io.Query(ct).ConfigureAwait(false);
                    if (observed is not null && SameJob(observed.TaskHandle, known.JobId)
                        && CoordinatedBatchLoop.SameEpoch(observed.Epoch, known.Epoch)
                        && (ExpectedKey() is not { } expected || observed.IdempotencyKey == expected)
                        && observed.ExecutionExitConfirmed
                        && observed.Status is "completed" or "failed" or "queueCancelled")
                    {
                        batch.PolicyTerminalResult = observed;
                        batch.PolicySendUnknown = false;
                        if (observed.Status != "completed" || observed.Cancelled)
                            batch.CompletionActionWarning = "绑定完成动作"
                                + (observed.Cancelled || observed.Status == "queueCancelled" ? "已取消" : "执行失败")
                                + "：" + (observed.ErrorMessage ?? observed.ErrorCode ?? observed.Status);
                        continue;
                    }
                    io.Waiting?.Invoke(io.WorkflowRun
                        ? observed?.Status is null or "result_unknown" ? "计划表原执行事实待核对，保留原运行"
                            : "计划表完成动作尚未结束，等待整段运行终态"
                        : "联机锄地已完成，后续任务执行中");
                }
                else if (noExecutionNeeded)
                {
                    if (recordsReady) return;
                }
                else
                {
                    if (ExpectedKey() is { } requestKey && (batch.PolicyStartAttempted || batch.RestoredFromRecovery))
                    {
                        var original = await io.Query(ct).ConfigureAwait(false);
                        if (original is null || string.IsNullOrWhiteSpace(original.Status) || original.IdempotencyKey != requestKey
                            || !CoordinatedBatchLoop.SameEpoch(original.Epoch, batch.ExecutionEpoch))
                            throw new IOException("原完成动作的请求键、进程或队列状态暂未确认");
                        if (original.Status != "not_found")
                        {
                            if (!ValidHandle(original.TaskHandle))
                                throw new IOException("原完成动作的作业编号尚未确认");
                            batch.RecordPolicyExecution(new HoeingPolicyExecution(original.TaskHandle!,
                                original.Epoch!, io.RegisteredJob, WorkflowRunId: io.WorkflowRun ? original.TaskHandle : null));
                            continue;
                        }
                        // The same retained key is authoritatively absent; an older lost
                        // send no longer prevents recovery from a new pre-acceptance rejection.
                        batch.PolicySendUnknown = false;
                    }
                    if (!await io.Prepare(ct).ConfigureAwait(false))
                        io.Waiting?.Invoke("等待原 BGI 具备执行绑定完成动作的条件");
                    else
                    {
                        ct.ThrowIfCancellationRequested();
                        io.RequireAuthority();
                        var result = await io.Start(ct).ConfigureAwait(false);
                        // Retain a late accepted receipt before checking stop, so exact cancellation can find it.
                        if (result.JobId is { } job && ValidHandle(job) && result.TargetProcessId is { } pid
                            && long.TryParse(result.TargetStartTicksUtc, out var ticks))
                        {
                            var epoch = new BgiEpoch { ProcessId = pid, StartTicksUtc = ticks };
                            if (!CoordinatedBatchLoop.SameEpoch(epoch, batch.ExecutionEpoch))
                                throw new ControlContextRevokedException("完成动作回执来自其他 BGI，禁止重放", ct);
                            batch.RecordPolicyExecution(new HoeingPolicyExecution(job, epoch, io.RegisteredJob,
                                WorkflowRunId: io.WorkflowRun ? job : null));
                        }
                        ct.ThrowIfCancellationRequested();
                        io.RequireAuthority();
                        if (result.ErrorCode is "manual_stop_fence" or "manual_stop_version_conflict"
                            or "reset_superseded" or "start_cancelled")
                        {
                            batch.Cancel();
                            ct.ThrowIfCancellationRequested();
                        }
                        if (result.ErrorCode is "stale_ticket" or "stale_context" or "already_revoked"
                            or "reset_superseded" or "start_cancelled" or "manual_stop_fence"
                            or "manual_stop_version_conflict" or "completion_not_authorized"
                            || !batch.PriorityRecoveryEnabled && result.ErrorCode is "stale_epoch" or "takeover_conflict")
                            throw new ControlContextRevokedException("绑定完成动作的原执行权限已撤销：" + result.Message, ct);
                        if (batch.PolicyExecution is null)
                        {
                            if (!batch.PolicySendUnknown && result.Status == "success" && (ExpectedKey() is null || result.ErrorCode == "no_context"))
                                noExecutionNeeded = true;
                            else if (!batch.PolicySendUnknown && result.ErrorCode is ("specified_task_missing" or "invalid_request"
                                or "idempotency_conflict" or "configuration_revision_mismatch" or "config_revision_mismatch"
                                or "configuration_changed" or "configuration_not_found" or "invalid_configuration_name"
                                or "invalid_recovery_snapshot" or "task_disabled"))
                            {
                                // BGI has rejected this action before execution. Keep the error, but
                                // finish this worker so an unavailable configuration cannot lock the batch.
                                batch.CompletionActionWarning = "绑定完成动作未启动：" + result.Message;
                                batch.PolicySendUnknown = false;
                                batch.PolicyRejectedBeforeStart = true;
                                noExecutionNeeded = true;
                            }
                            else
                            {
                                io.Waiting?.Invoke("绑定完成动作尚未确认，保留原请求：" + result.Message);
                            }
                        }
                    }
                }
            }
            catch (BgiStateContinuationStoppedException)
            {
                batch.Cancel();
                ct.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception ex) when (ex is not ControlContextRevokedException
                && !ct.IsCancellationRequested)
            { io.Waiting?.Invoke("绑定完成动作待接续：" + ex.Message); }
            await io.Delay(ct).ConfigureAwait(false);
        }
        }
        finally { batch.MarkPolicyPhaseFinished(); }
    }

    private static async Task ConfirmCancelledPolicyExitAsync(OnlineHoeingBatch batch, CommandExecutor executor,
        TaskCenterHost? host, bool workflow)
    {
        if (batch.PolicyExecution is null && workflow)
        {
            if (host is not null) host.RecoverCancelledCompletionWorkflow(batch);
            else if (batch.PolicyStartAttempted || batch.PolicySendUnknown || batch.RestoredFromRecovery)
                throw new IOException("等待原计划表宿主核对待停止的绑定后续");
        }
        else if (batch.StateContinuationEnabled && batch.PolicySendUnknown && batch.PolicyExecution is null
            && batch.CompletionRequestKey is { } key)
            await executor.RecoverCancelledPolicyExecutionAsync(batch, key).ConfigureAwait(false);
        if (!await batch.WaitPolicyCancellationAsync().ConfigureAwait(false) || batch.PolicySendUnknown)
            throw new IOException("本批绑定后续的原作业退出尚未确认，保留接管与清理责任");
        if (batch.StateContinuationEnabled && !batch.PolicyResultAcknowledged
            && batch.Policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "group" or "onedragon" }
            && batch.PolicyExecution is { RegisteredJob: true, WorkflowRunId: null } stopped)
            await executor.AcknowledgeCancelledCompletionAsync(batch, stopped).ConfigureAwait(false);
    }

    private void ConfigureStateContinuationStop(OnlineHoeingBatch batch, CommandExecutor? executor,
        TaskCenterHost? host, Func<string?> originalRun)
    {
        if (batch.HasPolicyCleanup) return;
        batch.ConfigurePolicyCancellation(execution => execution.WorkflowRunId is not null
            ? host?.CancelCompletionWorkflowAsync(execution) ?? Task.FromResult(false)
            : (executor ?? _commandExecutor)?.CancelHoeingPolicyExecutionAsync(execution, batch.CompletionRequestKey) ?? Task.FromResult(false));
        batch.ConfigurePolicyCleanup(async () =>
        {
            if ((executor ?? _commandExecutor) is not { } owner) return false;
            await FinishCancelledCoordinatedPolicyAsync(batch, owner, host, originalRun()).ConfigureAwait(false);
            batch.LocalCleanupConfirmed = true;
            return true;
        });
    }

    private async Task ApplyStateContinuationPolicyTeardownAsync(OnlineHoeingBatch batch,
        string description, string? ticket)
    {
        var executor = _commandExecutor ?? throw new IOException("本批完成动作执行器暂不可用");
        TaskCenterHost? host;
        lock (_taskCenterHostGate) host = _taskCenterHost;
        var runId = host?.OnlineHoeingManagedRun(batch.Generation) ?? batch.ManagedRunId;
        var policy = batch.Policy ?? throw new InvalidOperationException("本批完成策略未冻结");
        var workflowSuccessor = policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "workflow" };
        var nativeResume = policy.Policy == TaskConflictPolicy.Resume && runId is null && batch.ManagedRunId is null
            && CommandExecutor.TryReadNativeResumeSnapshot(batch.SuspendedRawData, out _);
        var epoch = batch.ExecutionEpoch ?? throw new IOException("原 BGI 进程尚未确认");
        var ct = batch.Cts.Token;
        var gapResume = policy.Policy == TaskConflictPolicy.Resume && runId is null
            && batch.ManagedRunId is null && batch.OriginalResumeWasIdle;
        var stoppedPlan = runId is null;
        var associatedResume = runId is null;

        string? CompletionRequestKey() => gapResume ? null : batch.CompletionRequestKey;

        void RequireAuthority()
        {
            ct.ThrowIfCancellationRequested();
            RequireCoordinatedControlContext(batch, ct, terminalReport: true);
            lock (_batchGate)
                if (!ReferenceEquals(_commandExecutor, executor) || !ReferenceEquals(_activeBatch, batch)
                    || batch.Generation <= ReadCoordinatedResetFence() || _localResetGate.CurrentCount == 0
                    || batch.ExplicitStopRequested || !batch.LocalCompletionReady)
                    throw new ControlContextRevokedException("本批绑定完成动作已被停止或替换", ct);
            if (!batch.PriorityRecoveryEnabled && _externalClient?.ServerEpoch is { } current
                && !CoordinatedBatchLoop.SameEpoch(current, epoch))
                throw new ControlContextRevokedException("原 BGI 已变化，禁止向新进程重放完成动作", ct);
        }

        BgiExternalClient External()
        {
            RequireAuthority();
            return _externalClient is { State: BgiExternalLinkState.Ready } ext
                && CoordinatedBatchLoop.SameEpoch(ext.ServerEpoch, epoch) ? ext
                : throw new IOException("等待连接原 BGI");
        }

        void Waiting(string message)
        {
            // Retain local observations during an outage; the control loop publishes after contact resumes.
            if (batch.RecordCompletionPendingMessage(message))
                AddLog("[绑定完成动作] " + message);
        }

        async Task<bool> Reconcile(CancellationToken token)
        {
            RequireAuthority();
            if (batch.PriorityRecoveryEnabled)
                await executor.ReconcileCompletionTicketAsync(batch, token).ConfigureAwait(false);
            if (batch.PolicyRejectedBeforeStart && batch.PolicyExecution is null && !batch.PolicySendUnknown && !batch.PolicyTicketReleased)
            {
                // Native resume can definitively reject a changed configuration while
                // still holding the original reservation. Release only that exact ticket.
                if (batch.TakeoverTicket is not { } rejectedTicket) return false;
                if (executor.TakeoverTicketSnapshot == rejectedTicket)
                {
                    if ((await executor.ExecuteResumeAsync(cancel: true, expectedTicket: rejectedTicket,
                            cancellationToken: token).ConfigureAwait(false)).Status != "success") return false;
                }
                else if (executor.TakeoverTicketSnapshot is not null
                    || !await executor.ConfirmTakeoverRevokedAsync(epoch, true, token).ConfigureAwait(false)) return false;
                batch.PolicyTicketReleased = true;
                batch.PersistRecovery?.Invoke();
            }
            if (host is null) return true;
            if (batch.PriorityRecoveryEnabled && policy.Policy == TaskConflictPolicy.Resume
                && runId is not null && batch.PolicyRejectedBeforeStart && batch.PolicyTicketReleased)
            {
                await host.OpenOnlineHoeingSendAsync(priorityRecovery: batch.PriorityRecoveryEnabled).ConfigureAwait(false);
                return true;
            }
            if (runId is not null && policy.Policy != TaskConflictPolicy.Resume && !stoppedPlan)
                stoppedPlan = workflowSuccessor && batch.PolicyTicketReleased
                    ? await host.SettleOriginalBeforeCompletionWorkflowAsync(batch, runId, ticket, token).ConfigureAwait(false)
                    : await host.SettleFailedOnlineHoeingAsync(batch.Generation, runId,
                        batch.PolicyTicketReleased, "锄地结束，按绑定策略结束原计划而不恢复",
                        ticket, batch.SuspendedRawData).ConfigureAwait(false);
            RequireAuthority();
            if (runId is not null && policy.Policy == TaskConflictPolicy.Resume && !associatedResume)
            {
                if (gapResume)
                    associatedResume = await host.FinishOnlineGapAfterReleaseAsync(runId, ticket!).ConfigureAwait(false);
                else if (batch.PolicyExecution is { } accepted)
                {
                    var saved = host.Runs.Load(runId);
                    var resumeKey = CompletionRequestKey();
                    static bool SameResume(string? observed, string expected) => Guid.TryParse(observed, out var value)
                        && Guid.TryParse(expected, out var job) && value == job;
                    associatedResume = saved?.OnlineHoeingHandoff is { } linked
                            && SameResume(linked.ResumeJobId, accepted.JobId)
                        || saved?.CurrentSubmission is { } current && current.Key == resumeKey && SameResume(current.JobId, accepted.JobId)
                        || saved?.SubmissionHistory.Any(history => history.Key == resumeKey && SameResume(history.JobId, accepted.JobId)) == true;
                    if (!associatedResume) associatedResume = host.AcceptPlanResumeJob(runId, ticket!, accepted.JobId);
                }
            }
            if (!(policy.Policy == TaskConflictPolicy.Resume ? associatedResume : stoppedPlan)) return false;
            var priorManagedExecution = batch.PolicyExecution;
            var priorManagedKey = CompletionRequestKey();
            var priorManagedWasRetained = batch.PolicyRequestIdentity is null;
            var managedResultReady = !batch.PriorityRecoveryEnabled || runId is null
                || policy.Policy != TaskConflictPolicy.Resume || gapResume
                || host.ObserveManagedCompletionRetry(batch, runId);
            if (priorManagedWasRetained && priorManagedExecution is { } retired && priorManagedKey is not null
                && batch.PolicyExecution?.JobId != retired.JobId)
            {
                // The original Runner has saved the failed resume and accepted its retry.
                // Release only the original retained receipt, never a later ordinary node result.
                try
                {
                    if (CommandExecutor.ProbeOriginalBgiProcess(retired.Epoch) != false)
                        await External().AcknowledgeTaskResultAsync(priorManagedKey, retired.JobId, retired.Epoch, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                { Waiting("原恢复尝试已保存，结果确认待补：" + ex.Message); }
            }
            if (runId is not null && policy.Policy == TaskConflictPolicy.Resume && !gapResume
                && batch.PolicyTerminalResult is not null)
            {
                // The plan runner is a second consumer of this same terminal. Do not unpin its
                // BGI result until that runner has saved it and can advance the original plan.
                var saved = host.Runs.Load(runId);
                var resumeKey = CompletionRequestKey();
                var handedOff = saved?.OnlineHoeingHandoff;
                var planSavedTerminal = handedOff is { Phase: "terminal", ResumeTerminal: not null }
                    || saved?.CurrentSubmission is { ExecutionExitConfirmed: true } current
                        && current.Key == resumeKey && current.ObservedTerminal is "completed" or "succeeded" or "failed" or "cancelled" or "queueCancelled" or "rejected"
                    || saved?.NodeOutcomes.Any(outcome => outcome.SubmissionKey == resumeKey) == true;
                if (!planSavedTerminal) return false;
            }
            if (!host.CanOpenOnlineSendAfterBatch
                && !(batch.PriorityRecoveryEnabled && runId is not null
                    && host.CanOpenRetainedPrioritySend(batch.Generation, runId))) return false;
            // Keep the original plan's send gate closed until the successor is actually accepted.
            if (policy.Policy != TaskConflictPolicy.RunSpecified || batch.PolicyExecution is not null
                || batch.PolicyRejectedBeforeStart)
                await host.OpenOnlineHoeingSendAsync(priorityRecovery: batch.PriorityRecoveryEnabled).ConfigureAwait(false);
            return managedResultReady;
        }

        async Task<bool> ReconcileWithPriority(CancellationToken token)
        {
            try { if (await Reconcile(token).ConfigureAwait(false)) return true; }
            catch (Exception ex) when (batch.PriorityRecoveryEnabled && !token.IsCancellationRequested
                && ex is not ControlContextRevokedException)
            { Waiting("原计划记录待补：" + ex.Message); }
            // A specified successor/stop has no original runner consuming its result. Once
            // its physical work is over, an unrelated old ledger cannot retain the send gate.
            if (batch.PriorityRecoveryEnabled && (policy.Policy != TaskConflictPolicy.Resume || nativeResume)
                && (batch.PolicyTerminalResult is { ExecutionExitConfirmed: true, Status: "completed", Cancelled: false }
                    || batch.PolicyRejectedBeforeStart && batch.PolicyTicketReleased
                    || policy.Policy == TaskConflictPolicy.Stop && batch.PolicyTicketReleased))
            {
                RequireAuthority();
                if (host is not null) await host.OpenOnlineHoeingSendAsync(priorityRecovery: batch.PriorityRecoveryEnabled).ConfigureAwait(false);
                return true;
            }
            return false;
        }

        async Task<bool> EnsureExecutor(CancellationToken token)
        {
            try
            {
                if (workflowSuccessor && (batch.PolicyExecution is not null || batch.PolicyStartAttempted))
                    return host is not null; // A run is recovered by its Host, never queried/replayed as a BGI job.
                if (batch.PriorityRecoveryEnabled && policy.Policy == TaskConflictPolicy.Resume
                    && runId is not null && host is not null && batch.ManagedPlanSnapshot is null && host.Runs.Load(runId) is null
                    && await RejectExitedUnrecoverablePlan("原计划记录与安排快照均已丢失，保留失败，不构造其他任务", token).ConfigureAwait(false))
                    return true;
                if (batch.RestoredFromRecovery && !nativeResume)
                {
                    if (host is null && batch.ManagedRunId is not null)
                        throw new IOException("原计划执行宿主暂不可用，保留原恢复安排");
                    if (host is not null)
                    {
                        var restored = await host.RestorePriorityPlanAsync(batch).ConfigureAwait(false);
                        if (restored is not null && runId != restored)
                        {
                            runId = restored;
                            batch.ManagedRunId ??= restored;
                            nativeResume = false;
                            stoppedPlan = false;
                            associatedResume = false;
                            batch.PersistRecovery?.Invoke();
                        }
                        if (runId is null && batch.ManagedRunId is not null) return false;
                    }
                }
                if (policy.Policy == TaskConflictPolicy.Resume && runId is null
                    && CommandExecutor.HasManagedResumeSnapshot(batch.SuspendedRawData))
                {
                    Waiting("恢复任务属于原计划，等待原计划关联恢复；尚未完成计划收尾");
                    return false;
                }
                return await EnsureCompletionExecutorAsync(batch, executor, () => _externalClient,
                    EnsureTaskCenterExecutionReadyAsync, CompletionRequestKey, nativeResume, RequireAuthority, token,
                    policy.Policy == TaskConflictPolicy.Resume && !nativeResume && host is not null
                        ? async (previous, replacement, budget) =>
                        {
                            runId ??= batch.ManagedRunId;
                            var continued = await host.ContinuePriorityPlanOnReplacementAsync(batch, previous, replacement, budget).ConfigureAwait(false);
                            if (continued) { associatedResume = true; stoppedPlan = false; }
                            return continued;
                        } : null).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException or WorkflowRevisionConflictException)
            {
                if (await RejectExitedUnrecoverablePlan(ex.Message, token).ConfigureAwait(false)) return true;
                throw;
            }
            finally { epoch = batch.ExecutionEpoch ?? epoch; ticket = batch.TakeoverTicket; }
        }

        async Task<bool> RejectExitedUnrecoverablePlan(string reason, CancellationToken token)
        {
            var original = batch.ProcessRecoveryPreviousEpoch ?? batch.ExecutionEpoch;
            if (original is null || CommandExecutor.ProbeOriginalBgiProcess(original) != false) return false;
            if (!await executor.AbandonExitedCoordinatedOwnershipAsync(batch.TakeoverTicket, original, token).ConfigureAwait(false)) return false;
            if (!batch.RejectUnrecoverableManagedPlanAfterExit(reason)) return false;
            batch.PersistRecovery?.Invoke();
            Waiting(batch.CompletionActionWarning!);
            return true;
        }

        async Task<bool> Prepare(CancellationToken token)
        {
            if (runId is not null && policy.Policy == TaskConflictPolicy.Resume
                && host?.HasPriorityProcessContinuation(batch, runId) == true)
                return false; // Only the original Runner may accept and publish the new attempt.
            if ((policy.Policy == TaskConflictPolicy.Stop || gapResume && runId is null) && batch.PolicyTicketReleased
                && CommandExecutor.ProbeOriginalBgiProcess(epoch) == false) return true;
            var current = External();
            if (batch.NativeResumeRetryPending && !batch.PolicyStartAttempted)
            {
                if (!nativeResume || !current.HasCapability("task.nativeResumeRetry.v1"))
                    throw new IOException("等待支持原任务快照重跑的 BGI，不跳过该恢复任务");
                await current.EnsureCoordinatedRecoveryStopAsync(batch, token).ConfigureAwait(false);
                var idle = await executor.CaptureExecutionBoundarySnapshotAsync().WaitAsync(token).ConfigureAwait(false);
                if (!idle.Known || idle.SlotOccupied || idle.Active is not null) return false;
                if (idle.ProcessId != epoch.ProcessId || idle.StartTicksUtc != epoch.StartTicksUtc)
                {
                    if (batch.PriorityRecoveryEnabled) throw new IOException("原生重跑的 BGI 身份已改变，等待恢复");
                    throw new ControlContextRevokedException("原生重跑的 BGI 身份已改变", token);
                }
                if (executor.TakeoverTicketSnapshot is { } held && held != batch.TakeoverTicket) return false;
                var acquired = await executor.ExecuteSuspendAsync("原生恢复任务重试", idle,
                    retainUntilAcknowledged: true, expectedStopVersion: batch.StateContinuationStopVersion,
                    recoveryStopSignal: batch.RecoveryStopSignal?.Name).ConfigureAwait(false);
                ticket = batch.TakeoverTicket = executor.TakeoverTicketSnapshot;
                if (ticket is not null) batch.PolicyTicketReleased = false;
                batch.PersistRecovery?.Invoke();
                if (acquired.ErrorCode is "manual_stop_fence" or "manual_stop_version_conflict")
                    throw new BgiStateContinuationStoppedException("原生重跑前已被明确停止");
                return acquired.Status == "success";
            }
            // A lost resume reply may already have started the original job. The same ticket
            // retrieves that receipt; requiring an empty slot here would deadlock on our own job.
            if (policy.Policy == TaskConflictPolicy.Resume && batch.PolicyStartAttempted)
                return true;
            var boundary = await executor.CaptureExecutionBoundarySnapshotAsync().WaitAsync(token).ConfigureAwait(false);
            if (!boundary.Known) return false;
            if (boundary.ProcessId != epoch.ProcessId || boundary.StartTicksUtc != epoch.StartTicksUtc)
            {
                if (batch.PriorityRecoveryEnabled) throw new IOException("完成动作的原 BGI 身份已变化，等待恢复");
                throw new ControlContextRevokedException("完成动作的原 BGI 身份已变化", token);
            }
            if (boundary.SlotOccupied) return false;
            RequireAuthority();
            if (!batch.PolicyTicketReleased && executor.TakeoverTicketSnapshot != ticket)
                throw new ControlContextRevokedException("原接管票据已撤销，禁止启动绑定完成动作", token);
            if (policy.Policy == TaskConflictPolicy.Resume && runId is null && !nativeResume
                && CommandExecutor.HasManagedResumeSnapshot(batch.SuspendedRawData))
                throw new IOException("恢复任务属于原计划，但计划关联尚未确认；保留票据，不按独立任务恢复或完成");
            if (policy.Policy == TaskConflictPolicy.Resume && runId is not null)
            {
                if (batch.SuspendedRawData is { } raw)
                    host!.ConfirmOnlineHoeingSuspend(batch.Generation, ticket, raw);
                var handoff = host!.Runs.Load(runId)?.OnlineHoeingHandoff;
                if (handoff is null || handoff.Ticket != ticket) return false;
                gapResume = handoff.Phase == "gap";
                if (!gapResume && batch.PlanResumeContinuation is null)
                {
                    batch.PlanResumeContinuation = await host.PreparePlanResumeAsync(runId, ticket!, token).ConfigureAwait(false);
                    if (batch.PlanResumeContinuation is null) return false;
                }
            }
            if (policy.Policy != TaskConflictPolicy.Resume || gapResume)
            {
                if (!batch.PolicyTicketReleased)
                {
                    var released = await executor.ExecuteResumeAsync(cancel: true, expectedTicket: ticket,
                        cancellationToken: token).ConfigureAwait(false);
                    if (released.ErrorCode is "already_revoked" or "stale_ticket" or "stale_context" or "stale_epoch")
                        throw new ControlContextRevokedException("原接管已撤销：" + released.Message, token);
                    if (released.Status != "success") return false;
                    batch.PolicyTicketReleased = true;
                }
                try { await Reconcile(token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not ControlContextRevokedException && !token.IsCancellationRequested)
                { Waiting("原计划停止记录待补，绑定完成动作继续：" + ex.Message); }
                // 重进同一计划必须等待原运行及其准入责任真正结清，不能仅凭 BGI 空闲启动。
                if (workflowSuccessor && runId is not null && !stoppedPlan
                    && (host?.Runs.Load(runId) is not { } originalPlan
                        || originalPlan.WorkflowId == policy.SpecifiedWorkflowId))
                {
                    Waiting("原计划停止或准入责任尚未结清，绑定计划表未启动");
                    return false;
                }
            }
            return true;
        }

        async Task<CommandResult> Start(CancellationToken token)
        {
            RequireAuthority();
            if (workflowSuccessor)
                return host is null ? new CommandResult { ErrorCode = "state_unavailable", Message = "等待原计划表执行宿主" }
                    : await host.StartCompletionWorkflowAsync(batch, token).ConfigureAwait(false);
            if (policy.Policy == TaskConflictPolicy.RunSpecified)
                return await executor.StartRetainedCompletionActionAsync(batch, token).ConfigureAwait(false);
            if (policy.Policy == TaskConflictPolicy.Stop || gapResume)
                return new CommandResult { Status = "success", Message = "原上下文已释放" };
            CommandResult result;
            if (batch.NativeResumeRetryPending)
            {
                if (!nativeResume || !CommandExecutor.TryReadNativeResumeSnapshot(batch.SuspendedRawData, out var originalSnapshot))
                    return new CommandResult { ErrorCode = "native_resume_identity_missing", Message = "原任务及设置快照丢失，未猜测执行" };
                result = await executor.ExecuteResumeAsync(expectedTicket: batch.TakeoverTicket,
                    cancellationToken: token, recoverySnapshot: originalSnapshot,
                    expectedStopVersion: batch.StateContinuationStopVersion,
                    recoveryStopSignal: batch.RecoveryStopSignal?.Name, completionBatch: batch).ConfigureAwait(false);
            }
            else
            {
                result = runId is not null
                    ? await executor.ExecutePlanResumeAsync(ticket!, batch.PlanResumeContinuation!, AddLog, token, batch).ConfigureAwait(false)
                    : await executor.ExecuteResumeAsync(expectedTicket: ticket, cancellationToken: token, completionBatch: batch).ConfigureAwait(false);
            }
            if (result.Status == "success") batch.PolicyTicketReleased = true;
            return result;
        }

        async Task<BgiTaskQueueStatus?> Query(CancellationToken token)
        {
            if (workflowSuccessor)
            {
                RequireAuthority();
                return host is null ? null : await host.QueryCompletionWorkflowAsync(batch, token).ConfigureAwait(false);
            }
            var ext = External();
            if (CompletionRequestKey() is { } key)
            {
                var original = await ext.QueryTaskQueueStatusByKeyAsync(key, token).ConfigureAwait(false);
                if (original is null || original.Status != "not_found" || batch.PolicyExecution is null)
                    return original;
            }
            if (batch.PolicyExecution is not { } execution) return null;
            var queued = await ext.QueryTaskQueueStatusAsync(execution.JobId, token).ConfigureAwait(false);
            if (queued is not null && queued.Status != "not_found") return queued;
            var (_, job) = await ext.QueryJobStatusAsync(execution.JobId, token).ConfigureAwait(false);
            return job is null ? null : new BgiTaskQueueStatus
            {
                TaskHandle = job.JobId, Epoch = job.Epoch, IdempotencyKey = job.IdempotencyKey,
                ExecutionExitConfirmed = job.ExecutionExitConfirmed, Cancelled = job.WasCancelled || job.State == "cancelled",
                Status = job.State switch { "succeeded" => "completed", "failed" or "rejected" => "failed",
                    "cancelled" => "queueCancelled", _ => job.State },
                ErrorCode = job.ErrorCode, ErrorMessage = job.ErrorMessage,
            };
        }

        ConfigureStateContinuationStop(batch, executor, host, () => runId);
        try
        {
            await RunCompletionContinuationAsync(batch, new CompletionContinuationPorts
            {
                RequireAuthority = RequireAuthority, Prepare = Prepare, Start = Start, Query = Query,
                Reconcile = ReconcileWithPriority, Waiting = Waiting, EnsureExecutor = EnsureExecutor,
                ExpectedRequestKey = CompletionRequestKey,
                RegisteredJob = !workflowSuccessor, WorkflowRun = workflowSuccessor, CanRetryNativeResume = nativeResume,
                ConfirmRetryReservationReleased = async token =>
                {
                    await executor.ReconcileCompletionTicketAsync(batch, token).ConfigureAwait(false);
                    return executor.TakeoverTicketSnapshot is null;
                },
                Acknowledge = (result, token) => workflowSuccessor ? Task.FromResult(true) // RunStore owns the full run result.
                    : runId is not null && batch.PolicyRequestIdentity is not null
                    ? Task.FromResult(true) // The original Runner owns its ordinary retried job's result.
                    : result.Epoch is { } original
                    && CommandExecutor.ProbeOriginalBgiProcess(original) == false ? Task.FromResult(true)
                    : External().AcknowledgeTaskResultAsync(result.IdempotencyKey!, result.TaskHandle!, result.Epoch!, token),
            }, ct).ConfigureAwait(false);
            AddLog("[绑定完成动作] " + description + "后的绑定动作已收口"
                + (batch.CompletionActionWarning is { } warning ? "：" + warning : ""));
        }
        finally
        {
            // This worker has exited even on a definite rejection or revoked authority.
            // Cancellation cleanup must never wait for a phase that can no longer complete.
            batch.MarkPolicyPhaseFinished();
        }
    }
}
