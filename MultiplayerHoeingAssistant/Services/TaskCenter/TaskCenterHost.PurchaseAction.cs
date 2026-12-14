using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

public sealed partial class TaskCenterHost
{
    private readonly SemaphoreSlim _purchaseActionReconcileGate = new(1, 1);

    // 等待任务撤下、切房或助手重启后，原发送责任仍在仲裁记录中。只核对已进入对账的那一笔，
    // 不处理正在写入的请求，也不因重试入口变了就给原等待任务再发一次。
    private async Task<bool> ReconcilePreviousPurchaseSendAsync(string? incomingKey, CancellationToken ct)
    {
        var read = _admissionStore?.Read();
        if (read?.File?.Handoff?.Submission is not { } submission || !IsCompleteAdmissionRead(read)) return true;
        var old = AllAdmissionOperations(read.File.Handoff).SingleOrDefault(op => op.SubmissionIdentity == submission.SubmissionIdentity
            && op.LastSendSeq == submission.SendSeq && op.OperationType == OperationType.ExternalStart
            && op.RequestState == OperationRequestState.Reconciling && op.WireSubmitKey != incomingKey
            && op.WireSubmitKey?.StartsWith("purchase-action/", StringComparison.Ordinal) == true);
        if (old?.WireSubmitKey is not { } key) return true;
        await ReconcilePurchaseActionAsync(key, ct).ConfigureAwait(false);
        var after = _admissionStore!.Read();
        return IsCompleteAdmissionRead(after) && after.File?.Handoff?.Submission?.SubmissionIdentity != submission.SubmissionIdentity;
    }

    // 回执丢失时只查原申请。只有结清该次发送的明确拒绝才能回到启动入口。
    internal async Task<PurchaseLaunchResult> ReconcilePurchaseActionAsync(string key, CancellationToken ct)
    {
        if (!_admissionWired || CurrentArbitrationFacts().F11Active) return PurchaseLaunchResult.Unconfirmed;
        using var scope = EnterExecutionAuthorityScope();
        await EnsureAdmissionFacadeAsync(_shutdownCts.Token).ConfigureAwait(false);
        await _purchaseActionReconcileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var read = _admissionStore!.Read();
            if (!IsCompleteAdmissionRead(read)) return PurchaseLaunchResult.Unconfirmed;
            var result = await InspectPurchaseActionAsync(read, key, CurrentBgiEpoch(), ct).ConfigureAwait(false);
            if (result is { Kind: AdmissionResultKind.ExecutionFailed or AdmissionResultKind.Cancelled })
                TryLog($"[团购] 已核对原任务 {key} 终态：{result.Kind} {result.ExecutionErrorCode}");
            return result switch
            {
                { Kind: AdmissionResultKind.Accepted or AdmissionResultKind.ExecutionFailed or AdmissionResultKind.Cancelled }
                    => PurchaseLaunchResult.Accepted,
                { Kind: AdmissionResultKind.RetryableRejected, ResponsibilityState: ResponsibilityState.Settled }
                    => PurchaseLaunchResult.Retry,
                _ => PurchaseLaunchResult.Unconfirmed,
            };
        }
        finally { _purchaseActionReconcileGate.Release(); }
    }

    // null 只表示本次可以继续走正常准入。不能用重启后的空队列覆盖已受理、已终局或发送未决的事实。
    private async Task<AdmissionResult?> InspectPurchaseActionAsync(LeaseReadResult read, string key, string epoch, CancellationToken ct)
    {
        static AdmissionResult Unknown() => AdmissionResult.Of(AdmissionResultKind.NeedReconcile,
            "result_unknown", "团购原发送尚未核实，不重复启动");
        static AdmissionResult Unavailable() => AdmissionResult.Of(AdmissionResultKind.RetryableRejected,
            "state_unavailable", "团购原请求暂不可核对，未发送");
        static bool ValidHandle(string? handle) => Guid.TryParse(handle, out var id) && id != Guid.Empty;
        var handoff = read.File!.Handoff;
        var attempts = TerminalAdmissionOperations(handoff).Where(op => op.WireSubmitKey == key).ToArray();
        if (attempts.Any(op => op.ConflictPending || op.MergedInto != null || op.OperationType != OperationType.ExternalStart))
            return Unknown();
        var unresolved = attempts.Where(op => op.RequestState is OperationRequestState.Granted or OperationRequestState.Sending
            or OperationRequestState.Reconciling or OperationRequestState.Accepted or OperationRequestState.TerminalCompleted
            || op.AcceptanceClaim != null || op.PendingTerminal != null || op.ExecutionResult != null).ToArray();
        if (unresolved.Length > 1) return Unknown();
        var original = unresolved.SingleOrDefault();
        var submission = handoff?.Submission;
        if (original != null)
        {
            if (original.LastSendSeq <= 0 || string.IsNullOrEmpty(original.RequestIdentity)
                || original.SubmissionIdentity != $"sub:{original.RequestIdentity}:{original.LastSendSeq}"
                || original.Candidate?.Scope != "bgi:local:" + original.TargetEpoch) return Unknown();
            if (original.RequestState == OperationRequestState.TerminalCompleted)
            {
                // 终局可能已归档，不再出现在当前进程的活动操作中。保留原执行结果，不能一律报成功。
                if (original.ExecutionResult is not { } terminal || terminal.SubmissionIdentity != original.SubmissionIdentity
                    || terminal.SendSeq != original.LastSendSeq || !ValidHandle(terminal.JobId)) return Unknown();
                return new AdmissionResult
                {
                    Kind = terminal.Kind switch
                    {
                        ExecutionResultKind.Succeeded => AdmissionResultKind.Accepted,
                        ExecutionResultKind.Failed => AdmissionResultKind.ExecutionFailed,
                        ExecutionResultKind.Cancelled => AdmissionResultKind.Cancelled,
                        _ => AdmissionResultKind.NeedReconcile,
                    },
                    RequestIdentity = original.RequestIdentity, SubmissionIdentity = original.SubmissionIdentity,
                    SendSeq = original.LastSendSeq, JobId = terminal.JobId, ResponsibilityState = ResponsibilityState.Settled,
                    ExecutionDisposition = terminal.Kind == ExecutionResultKind.Cancelled ? ExecutionDisposition.Cancelled
                        : terminal.Kind == ExecutionResultKind.Failed ? ExecutionDisposition.ExecutionFailed : ExecutionDisposition.None,
                    RawTerminal = terminal.RawTerminal, ExecutionErrorCode = terminal.ExecutionErrorCode, EvidenceSource = terminal.EvidenceSource,
                    ReasonCode = "already_terminal", Detail = "团购原任务已终结，不重复启动",
                };
            }
            if (original.RequestState == OperationRequestState.Accepted)
            {
                var prior = await _admission!.SettleCompletionAsync(original.RequestIdentity, original.SubmissionIdentity,
                    original.LastSendSeq, null).ConfigureAwait(false);
                return ValidHandle(prior.JobId) && (original.AcceptanceClaim?.JobId == null || original.AcceptanceClaim.JobId == prior.JobId)
                    ? prior : Unknown();
            }
            if (original.TargetEpoch != epoch || original.ExecutionResult != null || original.PendingTerminal != null
                || submission == null || submission.SubmissionIdentity != original.SubmissionIdentity
                || submission.SendSeq != original.LastSendSeq || submission.TargetEpoch != epoch
                || submission.CandidateId != original.CandidateId) return Unknown();
        }

        if (_clientAccessor() is not { } client || WorkflowStopAuthority.Epoch(client.ServerEpoch) != epoch)
            return original == null ? Unavailable() : Unknown();
        string? jobId = null;
        ExternalStartCompletion? completion = null;
        var source = "ext:task.queueStatus";
        try
        {
            if (client.HasCapability(BgiExternalClient.StateContinuationCapability))
            {
                var status = await client.QueryTaskQueueStatusByKeyAsync(key, ct).ConfigureAwait(false);
                if (status is { Status: "not_found" } && original == null && (status.IdempotencyKey == null || status.IdempotencyKey == key)
                    && (status.Epoch == null || WorkflowStopAuthority.Epoch(status.Epoch) == epoch)
                    && WorkflowStopAuthority.Epoch(client.ServerEpoch) == epoch) return null;
                if (status is { Status: "pending" or "running" or "completed" or "failed" or "queueCancelled" }
                    && status.IdempotencyKey == key && WorkflowStopAuthority.Epoch(status.Epoch) == epoch && ValidHandle(status.TaskHandle))
                {
                    jobId = status.TaskHandle;
                    if (status.ExecutionExitConfirmed)
                        completion = PurchaseCompletion(status.Status, status.Cancelled, status.ErrorCode, source, jobId!);
                }
                else if (status?.Status != "not_found") return original == null ? Unavailable() : Unknown();
            }
            if (jobId == null)
            {
                // 普通队列在结束后不按键保留句柄；注册表也含未能入队的 rejected/queue_full，不能只看 JobId。
                source = "ext:job.list";
                var snapshot = await client.QueryJobListAsync(ct).ConfigureAwait(false);
                if (snapshot == null || WorkflowStopAuthority.Epoch(snapshot.Epoch) != epoch
                    || WorkflowStopAuthority.Epoch(client.ServerEpoch) != epoch) return original == null ? Unavailable() : Unknown();
                var jobs = snapshot.Jobs.Where(job => job.IdempotencyKey == key).ToArray();
                if (jobs.Any(job => !ValidHandle(job.JobId) || WorkflowStopAuthority.Epoch(job.Epoch) != epoch
                    || job.RequestOperation != "ext.task.start" || job.ParentJobId != null)) return Unknown();
                var accepted = jobs.Where(job => job is not { State: "rejected", ErrorCode: "queue_full" }).ToArray();
                if (accepted.Length == 0)
                {
                    if (original == null) return null;
                    // 旧轮次的队满不能替后一次丢回执的发送结案。只认本次许可之后唯一的新拒绝。
                    var previous = attempts.Count(op => op.TargetEpoch == epoch && op.LastResult is
                        { Outcome: OperationOutcome.Rejected, ReasonCode: "queue_full" });
                    if (original.AcceptanceClaim != null || original.ObservationJobId != null || original.TakeoverRef != null
                        || jobs.Length <= previous || jobs.Count(job => job.StartedAtUtc == null
                            && job.EnqueuedAtUtc?.ToUniversalTime() >= submission!.RecordedAtUtc.UtcDateTime) != 1)
                        return Unknown();
                    return await _admission!.SettleReconciledAsync(original.RequestIdentity,
                        new ReconcileSettlement.NotAccepted(original.SubmissionIdentity, original.LastSendSeq,
                            "queue_full", true, source)).ConfigureAwait(false);
                }
                if (accepted is not [var hit]) return Unknown();
                if (hit.State == "rejected")
                {
                    // 已入队后配置变化等导致建根失败，不能误当作 queue_full 重发。
                    if (hit.ExecutionExitDisposition != "never_started" || !hit.ExecutionExitConfirmed
                        || string.IsNullOrWhiteSpace(hit.ErrorCode))
                        return Unknown();
                }
                else if (hit.State is not ("queued" or "running" or "cancelling" or "succeeded" or "failed" or "cancelled"))
                    return Unknown();
                jobId = hit.JobId;
                if (hit.ExecutionExitConfirmed && hit.ExecutionExitDisposition is "execution_exited" or "never_started")
                    completion = PurchaseCompletion(hit.State, hit.WasCancelled, hit.ErrorCode, source, jobId!);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            TryLog("[团购] 原任务暂不可核对：" + ex.Message);
            return original == null ? Unavailable() : Unknown();
        }
        if (original == null || WorkflowStopAuthority.Epoch(client.ServerEpoch) != epoch
            || original.AcceptanceClaim?.JobId is { } claimed && claimed != jobId
            || original.ObservationJobId is { } observed && observed != jobId) return Unknown();
        var result = await _admission!.SettleReconciledAsync(original.RequestIdentity,
            new ReconcileSettlement.Accepted(original.SubmissionIdentity, original.LastSendSeq,
                original.AcceptanceClaim?.EvidenceSource ?? source, null, jobId)).ConfigureAwait(false);
        if (result.Kind != AdmissionResultKind.Accepted || result.JobId != jobId) return Unknown();
        if (completion != null)
            return await _admission.SettleCompletionAsync(original.RequestIdentity, original.SubmissionIdentity,
                original.LastSendSeq, completion, acceptanceJobId: jobId, expectedOwnerLeaseId: read.File.Lease?.LeaseId,
                expectedOwnerEpoch: read.File.Lease?.OwnerEpoch).ConfigureAwait(false);
        _ = ObserveRecoveredPurchaseActionAsync(client, original, jobId!, read.File.Lease!);
        return result;
    }

    private static ExternalStartCompletion? PurchaseCompletion(string state, bool cancelled, string? error, string source, string handle)
        => state switch
        {
            "queueCancelled" or "cancelled" or "completed" when cancelled || state != "completed"
                => ExternalStartCompletion.CancelledWith(state, source, DateTimeOffset.UtcNow, handle),
            "completed" or "succeeded" => ExternalStartCompletion.SucceededWith(state, source, DateTimeOffset.UtcNow, handle),
            "failed" or "rejected" => ExternalStartCompletion.ExecutionFailedWith(state, error ?? "unknown", source, DateTimeOffset.UtcNow, handle),
            _ => null,
        };

    private async Task ObserveRecoveredPurchaseActionAsync(BgiExternalClient client, OperationRecord original, string jobId, LeaseSegment lease)
    {
        try
        {
            var observation = await CommandExecutor.ObserveQueueTerminalAsync(client, client.CreateTaskTerminalWaiter(),
                jobId, "团购原任务", _shutdownCts.Token).ConfigureAwait(false);
            if (WorkflowStopAuthority.Epoch(client.ServerEpoch) != original.TargetEpoch) return;
            await _admission!.SettleCompletionAsync(original.RequestIdentity, original.SubmissionIdentity, original.LastSendSeq,
                CommandExecutor.MapQueueObservationToCompletion(observation), acceptanceJobId: jobId,
                expectedOwnerLeaseId: lease.LeaseId, expectedOwnerEpoch: lease.OwnerEpoch).ConfigureAwait(false);
        }
        catch (Exception ex) { TryLog("[团购] 原任务终态待核对：" + ex.Message); }
    }
}
