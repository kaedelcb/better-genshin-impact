using System.IO;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

public sealed partial class TaskCenterHost
{
    private readonly SemaphoreSlim _roomOrchestrationDirectAdmissionGate = new(1, 1);
    private readonly SemaphoreSlim _roomOrchestrationReconcileGate = new(1, 1);
    // 只接受本次提交的入队前拒绝。未确认或已有作业编号的响应不能解除发送标记。
    private static bool IsPurchaseQueueRefusal(string? code, string? evidence)
        => evidence == "ext:room-orchestration:before_acceptance"
            && code is RoomOrchestrationLaunch.PurchaseSuccessorQueueFull or "queue_unavailable" or "task_busy"
                or "takeover_conflict" or "service_unavailable";

    internal static bool CanRetryPurchaseQueueRefusal(CommandResult result)
        => result is { JobId: null or "", ResponsibilityState: ResponsibilityState.Settled, IsTerminal: false,
                ExecutionDisposition: ExecutionDisposition.None, Status: "failed" }
            && IsPurchaseQueueRefusal(result.ErrorCode, result.EvidenceSource);

    private static bool WasAbandonedBeforePurchaseSend(OperationRecord op) => op is
        { RequestState: OperationRequestState.TerminalRejected, LastSendSeq: 0, SubmissionIdentity: "", LastResult: null,
          AcceptanceClaim: null, ConflictPending: false, MergedInto: null, PendingTerminal: null, ExecutionResult: null,
          PreemptConfirmPending: false, SendUncertainty: null, LastPrecheckResult: { Outcome: OperationOutcome.Rejected,
              ReasonCode: "abandoned_before_send", EvidenceSource: "restart_recovery", AnsweredSendSeq: 0 } };

    private static bool IsUnacceptedPurchaseSuccessorAttempt(OperationRecord op) => op.RequestState == OperationRequestState.TerminalRejected
        && (op.LastResult?.ReasonCode == RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor
            || op.SendUncertainty == null && op.LastResult is { Outcome: OperationOutcome.Rejected, Retryable: false } result
                && IsPurchaseQueueRefusal(result.ReasonCode, result.EvidenceSource)
            || op.LastSendSeq == 0 && op.LastPrecheckResult?.ReasonCode == "start_cancelled" || WasAbandonedBeforePurchaseSend(op))
        && op.AcceptanceClaim == null && !op.ConflictPending && op.PendingTerminal is null && op.ExecutionResult is null;

    internal bool HasBoundPurchaseSuccessorQueueFull(string intentId, BgiEpoch epoch)
        => BoundPurchaseQueueRefusal(intentId, epoch) == RoomOrchestrationLaunch.PurchaseSuccessorQueueFull;

    internal string? BoundPurchaseQueueRefusal(string intentId, BgiEpoch epoch)
        => _admissionWired ? ClosedPurchaseQueueRefusal(intentId, epoch, _runsDirPath, _arbitrationDir) : null;

    // The assistant can die after CloseSubmission publishes the rejection but before it
    // clears its write marker. The stable wire key can have several attempts: an older
    // queue_full is not evidence if any of the original attempts still has responsibility.
    internal static string? ClosedPurchaseQueueRefusal(string intentId, BgiEpoch epoch, string? runsDir = null,
        string? arbitrationDir = null)
    {
        if (!intentId.StartsWith("room-orch-purchase-", StringComparison.Ordinal)
            || WorkflowStopAuthority.Epoch(epoch) is not { } epochKey) return null;
        var key = CommandExecutor.RoomOrchestrationTaskKey(intentId);
        runsDir ??= RunStore.DefaultRunsDir();
        var root = Directory.GetParent(runsDir)?.FullName ?? runsDir;
        try
        {
            var store = new ArbitrationLeaseStore(arbitrationDir ?? Path.Combine(root, "arbitration"));
            var read = store.Read();
            if (!IsCompleteAdmissionRead(read) || read.File?.Handoff is not { } handoff
                || handoff.RetiredUnknownOperations?.Any(item => item.Operation.WireSubmitKey == key) != false) return null;
            var attempts = AllAdmissionOperations(handoff).Where(op => op.WireSubmitKey == key).ToArray();
            var refusal = attempts.Where(op => op.TargetEpoch == epochKey && op.LastResult is { } result
                && IsPurchaseQueueRefusal(result.ReasonCode, result.EvidenceSource)).MaxBy(op => op.UpdatedAtUtc);
            if (refusal is null || !attempts.All(ClosedWithoutAcceptance)) return null;
            var ledger = new ExternalStartLedger(root).Read();
            if (!ledger.Valid || ledger.File?.Entries.Any(entry => attempts.Any(op => entry.SubmissionIdentity == op.SubmissionIdentity)) == true)
                return null;
            // Acceptance and operation data are published separately. Do not combine a ledger
            // read with a stale lease snapshot if another send/claim appeared in between.
            var current = store.Read();
            return IsCompleteAdmissionRead(current) && current.File!.Revision == read.File.Revision ? refusal.LastResult!.ReasonCode : null;

            bool ClosedWithoutAcceptance(OperationRecord op)
            {
                if (!IsUnacceptedPurchaseSuccessorAttempt(op) || op.OperationType != OperationType.ExternalStart
                    || op.Candidate?.Namespace != "system" || op.Candidate.TriggerOccurrenceId != "system:" + key
                    || op.Candidate.Scope != "bgi:local:" + op.TargetEpoch || op.MergedInto is not null
                    || op.TakeoverRef is not null and not "" || op.ObservationJobId is not null and not ""
                    || op.ConflictEvidence is not { Count: 0 } || string.IsNullOrWhiteSpace(op.RequestIdentity)) return false;
                if (op.LastSendSeq == 0) return WasAbandonedBeforePurchaseSend(op)
                    || op.SubmissionIdentity == "" && op.LastResult is null && op.LastPrecheckResult?.ReasonCode == "start_cancelled";
                if (op.LastSendSeq != 1 || op.SubmissionIdentity != $"sub:{op.RequestIdentity}:1" || op.PreemptConfirmPending
                    || handoff.Submission?.SubmissionIdentity == op.SubmissionIdentity || handoff.Pending?.SubmissionIdentity == op.SubmissionIdentity
                    || handoff.RetiredUnknownSubmissions?.Any(item => item.Submission.SubmissionIdentity == op.SubmissionIdentity) != false
                    || op.LastResult is not { Outcome: OperationOutcome.Rejected, AnsweredSendSeq: 1, Retryable: false } result) return false;
                return result.ReasonCode == RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor
                    || op.SendUncertainty is null && IsPurchaseQueueRefusal(result.ReasonCode, result.EvidenceSource);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null; // A missing/unreadable observation is not a refusal.
        }
    }

    private static bool HasExitedRoomOrchestrationEpoch(string epoch, RoomOrchestrationLaunch launch)
        => epoch != WorkflowStopAuthority.Epoch(launch.Epoch) && WorkflowStopAuthority.TryEpoch(epoch, out var previous)
            && CommandExecutor.ProbeOriginalBgiProcess(previous) == false;

    private async Task<AdmissionResult?> CloseUnwrittenPurchaseSuccessorAsync(RoomOrchestrationLaunch launch, OperationRecord op,
        bool revokeQueued = false)
    {
        if (launch.BeforeWriting == null || launch.IsUnwritten?.Invoke() != true
            || op.WireSubmitKey != CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId)
            || op.OperationType != OperationType.ExternalStart || op.ConflictPending || op.MergedInto != null
            || op.AcceptanceClaim != null || op.ExecutionResult != null || op.PendingTerminal != null
            || op.TargetEpoch != WorkflowStopAuthority.Epoch(launch.Epoch) && !HasExitedRoomOrchestrationEpoch(op.TargetEpoch, launch)) return null;
        if (CanContinuePurchaseAdmission(op) && (revokeQueued || op.TargetEpoch != WorkflowStopAuthority.Epoch(launch.Epoch)))
        {
            return await _admission!.RevokeRoomOrchestrationUnacceptedAsync(op.RequestIdentity,
                CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId)).ConfigureAwait(false);
        }
        if (op.RequestState is not (OperationRequestState.Granted or OperationRequestState.Sending or OperationRequestState.Reconciling)
            || string.IsNullOrEmpty(op.SubmissionIdentity)) return null;
        // Proven no-write closes only the original admission and send round.
        return await _admission!.SettleReconciledAsync(op.RequestIdentity,
            new ReconcileSettlement.NotAccepted(op.SubmissionIdentity, op.LastSendSeq, RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor,
                false, "host:purchase-successor-before-wire")).ConfigureAwait(false);
    }

    internal async Task<ExternalStartAdmissionOutcome> AdmitRoomOrchestrationStartAsync(ExternalStartAdmissionRequest request, CancellationToken ct)
    {
        if (request.RoomOrchestration is not { } launch || CommandExecutor.ValidateRoomOrchestrationLaunch(launch) is not null
            || request.Namespace != "system" || request.WireSubmitKey != CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId)
            || !string.IsNullOrEmpty(request.RequestIdentity) || !_admissionWired)
            return new(ExternalStartAdmissionStatus.Rejected, "invalid_request", "编排后继准入身份不完整，未发送");
        using var sendLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        try { await _roomOrchestrationDirectAdmissionGate.WaitAsync(sendLifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ExternalStartAdmissionStatus.Rejected, "start_cancelled", "编排后继已撤销，未发送"); }
        try
        {
            using var authorityScope = EnterExecutionAuthorityScope();
            AdmissionResult result;
            try { RequireRoomOrchestrationAuthority(launch, sendLifetime.Token); }
            catch (BgiNotSentException ex) { return new(ExternalStartAdmissionStatus.Rejected, "state_unavailable", ex.Message); }
            catch (Exception ex) { return new(ExternalStartAdmissionStatus.Rejected, "start_cancelled", ex.Message); }
            result = await SubmitExternalStartViaAdmissionCoreAsync(request, sendLifetime.Token, purchaseWaiting: launch.IsPurchase).ConfigureAwait(false);
            if (launch.IsPurchase && IsUnsentPurchaseRetry(result) && !sendLifetime.IsCancellationRequested)
                return ProjectExternalStartOutcome(request, result);
            if (launch.IsPurchase && launch.IsUnwritten?.Invoke() == true && _admissionStore?.Read() is { } read
                && IsCompleteAdmissionRead(read) && AllAdmissionOperations(read.File?.Handoff).SingleOrDefault(op =>
                    op.RequestIdentity == result.RequestIdentity && op.WireSubmitKey == request.WireSubmitKey) is { } original
                && await CloseUnwrittenPurchaseSuccessorAsync(launch, original, revokeQueued: sendLifetime.IsCancellationRequested)
                    .ConfigureAwait(false) is { Kind: AdmissionResultKind.TerminalRejected } closed)
                result = closed;
            result = await RevokeUnacceptedRoomOrchestrationAdmissionAsync(result, request.WireSubmitKey!).ConfigureAwait(false);
            if (result is { Kind: AdmissionResultKind.TerminalRejected, ReasonCode: RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor }
                && sendLifetime.IsCancellationRequested)
                result.ReasonCode = "start_cancelled";
            var receipt = ProjectExternalStartOutcome(request, result);
            // Observe independently of the UI and the original switch intention. The runtime may also
            // supply the same retained observation while persisting its view; both use the same settlement gate.
            if (result.Kind is (AdmissionResultKind.Accepted or AdmissionResultKind.Reconciling or AdmissionResultKind.NeedReconcile)
                && !string.IsNullOrEmpty(result.SubmissionIdentity))
                _ = ObserveDetachedRoomOrchestrationStartAsync(launch);
            return receipt;
        }
        finally { _roomOrchestrationDirectAdmissionGate.Release(); }
    }

    private async Task ObserveDetachedRoomOrchestrationStartAsync(RoomOrchestrationLaunch launch)
    {
        var ct = _shutdownCts.Token;
        var deadline = DateTime.UtcNow.AddHours(24);
        var epoch = WorkflowStopAuthority.Epoch(launch.Epoch);
        var key = CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId);
        try
        {
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                try
                {
                    var ext = _clientAccessor();
                    var current = WorkflowStopAuthority.Epoch(ext?.ServerEpoch);
                    if (current is not null && current != epoch) return; // replacement is not evidence of the original terminal
                    if (ext is { State: BgiExternalLinkState.Ready } && current == epoch
                        && await ext.QueryTaskQueueStatusByKeyAsync(key, ct).ConfigureAwait(false) is { } status
                        && await ReconcileRoomOrchestrationTaskAsync(launch.IntentId, launch.Epoch, status, ct).ConfigureAwait(false)
                        && RoomOrchestrationTerminal(status)) return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { TryLog("[任务编排] 原后继任务观察暂不可用：" + ex.Message); }
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static bool RoomOrchestrationTerminal(BgiTaskQueueStatus status)
        => status.ExecutionExitConfirmed && status.Status is ("completed" or "failed" or "queueCancelled");

    // The retained key and original epoch select the original admission; never replay, retry or
    // generate a second operation. Return true for a settled terminal only after ledger closure.
    internal async Task<bool> ReconcileRoomOrchestrationTaskAsync(string intentId, BgiEpoch epoch,
        BgiTaskQueueStatus status, CancellationToken ct)
    {
        var epochKey = WorkflowStopAuthority.Epoch(epoch);
        var key = CommandExecutor.RoomOrchestrationTaskKey(intentId);
        if (!_admissionWired || string.IsNullOrWhiteSpace(intentId) || status.IdempotencyKey != key
            || WorkflowStopAuthority.Epoch(status.Epoch) != epochKey
            || !Guid.TryParse(status.TaskHandle, out var job) || job == Guid.Empty
            || status.Status is not ("pending" or "running" or "completed" or "failed" or "queueCancelled")) return false;
        await _roomOrchestrationReconcileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var authorityScope = EnterExecutionAuthorityScope();
            await EnsureAdmissionFacadeAsync(_shutdownCts.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var read = _admissionStore!.Read();
            if (!IsCompleteAdmissionRead(read) || read.File?.Lease is not { } lease) return false;
            OperationRecord? ReadOperation(LeaseHandoffSegment? handoff) => AllAdmissionOperations(handoff)
                .SingleOrDefault(op => op.WireSubmitKey == key && op.TargetEpoch == epochKey && op.OperationType == OperationType.ExternalStart
                    && !IsUnacceptedPurchaseSuccessorAttempt(op));
            var op = ReadOperation(read.File.Handoff);
            if (op is null || op.ConflictPending || op.MergedInto is not null || op.LastSendSeq != 1
                || string.IsNullOrWhiteSpace(op.SubmissionIdentity)
                || op.AcceptanceClaim?.JobId is { } claimed && claimed != status.TaskHandle) return false;
            if (op.RequestState is OperationRequestState.Reconciling or OperationRequestState.Sending or OperationRequestState.Granted
                && op.PendingTerminal is null)
            {
                var accepted = await _admission!.SettleReconciledAsync(op.RequestIdentity,
                    new ReconcileSettlement.Accepted(op.SubmissionIdentity, op.LastSendSeq,
                        op.AcceptanceClaim?.EvidenceSource ?? "ext:room-orchestration-retained-key", null, status.TaskHandle)).ConfigureAwait(false);
                if (accepted.Kind != AdmissionResultKind.Accepted) return false;
                read = _admissionStore.Read();
                if (!IsCompleteAdmissionRead(read) || read.File?.Lease is not { } currentLease
                    || currentLease.LeaseId != lease.LeaseId || currentLease.OwnerEpoch != lease.OwnerEpoch) return false;
                op = ReadOperation(read.File.Handoff);
            }
            if (op is null || op.ConflictPending || op.RequestState is not (OperationRequestState.Accepted or OperationRequestState.Reconciling or OperationRequestState.TerminalCompleted)) return false;

            var root = _admissionRoot;
            if (string.IsNullOrWhiteSpace(root)) return false;
            var readLedger = new ExternalStartLedger(root).Read();
            if (!readLedger.Valid) return false;
            var entry = readLedger.File?.Entries.SingleOrDefault(e => e.SubmissionIdentity == op.SubmissionIdentity && e.SendSeq == op.LastSendSeq);
            if (entry?.JobId != status.TaskHandle || entry.TargetBgiEpoch != epochKey) return false;
            if (!RoomOrchestrationTerminal(status)) return op.RequestState == OperationRequestState.Accepted;

            // A replay of the same terminal uses its first persisted observation timestamp and source.
            // Do not manufacture a new semantic terminal or overwrite conflicting evidence.
            var kind = status.Cancelled || status.Status == "queueCancelled" ? ExecutionResultKind.Cancelled
                : status.Status == "failed" ? ExecutionResultKind.Failed : ExecutionResultKind.Succeeded;
            var error = kind == ExecutionResultKind.Failed ? status.ErrorCode ?? "unknown" : null;
            var prior = op.ExecutionResult;
            if (prior is not null && (prior.Kind != kind || prior.RawTerminal != status.Status || prior.JobId != status.TaskHandle
                || prior.ExecutionErrorCode != error)) return false;
            var source = prior?.EvidenceSource ?? "ext:room-orchestration-retained-result";
            var at = prior?.ObservedAtUtc ?? DateTimeOffset.UtcNow;
            if (op.RequestState == OperationRequestState.TerminalCompleted)
                return prior is not null && entry.State == LedgerEntryState.Terminal && read.File.Handoff?.Submission?.SubmissionIdentity != op.SubmissionIdentity;
            var completion = kind switch
            {
                ExecutionResultKind.Cancelled => ExternalStartCompletion.CancelledWith(status.Status!, source, at, status.TaskHandle),
                ExecutionResultKind.Failed => ExternalStartCompletion.ExecutionFailedWith(status.Status!, error!, source, at, status.TaskHandle),
                _ => ExternalStartCompletion.SucceededWith(status.Status!, source, at, status.TaskHandle),
            };
            var result = await _admission!.SettleCompletionAsync(op.RequestIdentity, op.SubmissionIdentity, op.LastSendSeq, completion,
                acceptanceJobId: status.TaskHandle, expectedOwnerLeaseId: lease.LeaseId, expectedOwnerEpoch: lease.OwnerEpoch).ConfigureAwait(false);
            return result.ResponsibilityState == ResponsibilityState.Settled && result.JobId == status.TaskHandle
                && result.Kind is (AdmissionResultKind.Accepted or AdmissionResultKind.Cancelled or AdmissionResultKind.ExecutionFailed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { TryLog("[任务编排] 后继原发送结算待核对：" + ex.Message); return false; }
        finally { _roomOrchestrationReconcileGate.Release(); }
    }
}
