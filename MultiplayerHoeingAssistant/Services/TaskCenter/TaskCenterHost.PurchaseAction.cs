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

    // 重启后本机不再持有 WaitingLaunch。新绑定若改走另一条启动路径，不能绕开已受理或在途的原申请。
    internal bool NeedsPriorPurchaseBindingCheck(string key, string? workflowId) =>
        TryReadAdmissionSources(includeRetired: true)?.Any(op => op.WireSubmitKey == key
            && (ClosedPurchaseRejection(op) is { } rejection
                ? ArtifactsPurchaseLocalState.ClassifyRejection(rejection.ReasonCode) == PurchaseLaunchResult.Revoked
                : !CanContinuePurchaseAdmission(op)
                    && (op.OperationType == OperationType.FlowRegistration ? op.Candidate?.WorkflowId != workflowId : workflowId != null))) == true;

    // 回执丢失时只查原申请。只有结清该次发送的明确拒绝才能回到启动入口。
    internal async Task<PurchaseLaunchResult> ReconcilePurchaseActionAsync(string key, CancellationToken ct)
    {
        if (!_admissionWired || CurrentArbitrationFacts().F11Active) return PurchaseLaunchResult.Unconfirmed;
        using var scope = EnterExecutionAuthorityScope();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        await RecoverExpiredPurchaseOwnerAsync(lifetime.Token).ConfigureAwait(false);
        await EnsureAdmissionFacadeAsync(lifetime.Token).ConfigureAwait(false);
        await _purchaseActionReconcileGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            var read = _admissionStore!.Read();
            if (!IsCompleteAdmissionRead(read)) return PurchaseLaunchResult.Unconfirmed;
            var attempts = TerminalAdmissionOperations(read.File!.Handoff).Where(op => op.WireSubmitKey == key).ToArray();
            if (attempts.Any(op => op.OperationType == OperationType.FlowRegistration && ClosedPurchaseRejection(op) == null))
            {
                var prior = attempts.Where(op => ClosedPurchaseRejection(op) == null).ToArray();
                if (prior is not [{ OperationType: OperationType.FlowRegistration, ConflictPending: false, MergedInto: null,
                        RequestState: OperationRequestState.Accepted or OperationRequestState.TerminalCompleted, RunBinding: { Length: > 0 } runId }]
                    || _runs.Load(runId) is not { StopAuthority: { } authority } run || "purchase-action/" + authority.IntentId != key)
                    return PurchaseLaunchResult.Unconfirmed;
                TryLog($"[团购] 已核对原计划表登记 {key}，运行={runId}，状态={run.State}，不重复启动");
                return run.StopRequested ? PurchaseLaunchResult.Revoked : PurchaseLaunchResult.Accepted;
            }
            var result = await InspectPurchaseActionAsync(read, key, CurrentBgiEpoch(), lifetime.Token).ConfigureAwait(false);
            if (result == null)
            {
                // 本机在仲裁已写入拒绝后丢失返回值。空队列本身不能证明未受理，必须核对原键下所有尝试。
                if (attempts.Length == 0) return PurchaseLaunchResult.Unconfirmed;
                var latest = attempts.MaxBy(op => op.UpdatedRevision)!;
                if (CanContinuePurchaseAdmission(latest)) return PurchaseLaunchResult.Retry;
                var rejected = ClosedPurchaseRejection(latest)!;
                TryLog($"[团购] 已核对 {key} 未受理，错误码={rejected.ReasonCode}，来源={rejected.EvidenceSource}，请求={latest.RequestIdentity}，发送序号={latest.LastSendSeq}");
                return ArtifactsPurchaseLocalState.ClassifyRejection(rejected.ReasonCode);
            }
            if (result.Kind is AdmissionResultKind.Accepted or AdmissionResultKind.ExecutionFailed or AdmissionResultKind.Cancelled
                || result is { Kind: AdmissionResultKind.RetryableRejected, ResponsibilityState: ResponsibilityState.Settled })
                LogPurchaseReconciliation(key, result);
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

    private void LogPurchaseReconciliation(string? key, AdmissionResult result)
        => TryLog($"[团购] 原请求核对 {key}，准入={result.Kind}，原因码={result.ReasonCode}，作业={result.JobId ?? "无"}，"
            + $"终态={result.RawTerminal ?? "未确认"}，执行错误码={result.ExecutionErrorCode ?? "无"}，来源={result.EvidenceSource}，发送序号={result.SendSeq}");

    private static OperationResult? ClosedPurchaseRejection(OperationRecord op)
    {
        if (op.RequestState is not (OperationRequestState.TerminalRejected or OperationRequestState.RetryableRejected or OperationRequestState.NotSelected)
            || op.OperationType is not (OperationType.ExternalStart or OperationType.FlowRegistration)
            || op.ConflictPending || op.MergedInto != null || op.AcceptanceClaim != null || op.PendingTerminal != null
            || op.ExecutionResult != null || op.ObservationJobId != null || op.TakeoverRef != null
            || string.IsNullOrWhiteSpace(op.RequestIdentity) || op.Candidate?.Scope != "bgi:local:" + op.TargetEpoch) return null;
        if (op.LastSendSeq == 0)
            return op.SubmissionIdentity == "" && op.LastResult == null
                && op.LastPrecheckResult is { Outcome: OperationOutcome.Rejected, AnsweredSendSeq: 0 } precheck ? precheck : null;
        return op.LastSendSeq > 0 && op.SubmissionIdentity == $"sub:{op.RequestIdentity}:{op.LastSendSeq}"
            && op.LastResult is { Outcome: OperationOutcome.Rejected } rejected && rejected.AnsweredSendSeq == op.LastSendSeq
            ? rejected : null;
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
        if (attempts.Any(op => op.ConflictPending || op.MergedInto != null || op.RequestState == OperationRequestState.InRound
            || op.OperationType != OperationType.ExternalStart && ClosedPurchaseRejection(op) == null))
            return Unknown();
        var unresolved = attempts.Where(op => op.RequestState is OperationRequestState.Granted or OperationRequestState.Sending
            or OperationRequestState.Reconciling or OperationRequestState.Accepted or OperationRequestState.TerminalCompleted
            || op.AcceptanceClaim != null || op.PendingTerminal != null || op.ExecutionResult != null).ToArray();
        if (unresolved.Length > 1) return Unknown();
        var original = unresolved.SingleOrDefault();
        var submission = handoff?.Submission;
        if (original == null && attempts.Any(op => !CanContinuePurchaseAdmission(op)
            && (ClosedPurchaseRejection(op) == null || submission?.SubmissionIdentity == op.SubmissionIdentity))) return Unknown();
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
            var result = await _admission!.SettleCompletionAsync(original.RequestIdentity, original.SubmissionIdentity, original.LastSendSeq,
                CommandExecutor.MapQueueObservationToCompletion(observation), acceptanceJobId: jobId,
                expectedOwnerLeaseId: lease.LeaseId, expectedOwnerEpoch: lease.OwnerEpoch).ConfigureAwait(false);
            LogPurchaseReconciliation(original.WireSubmitKey, result);
        }
        catch (Exception ex) { TryLog("[团购] 原任务终态待核对：" + ex.Message); }
    }
}
