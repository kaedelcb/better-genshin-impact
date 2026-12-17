using System.Diagnostics;
using System.IO;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

public sealed partial class TaskCenterHost
{
    internal const string PurchaseWorkflowPrefix = "purchase-workflow/";
    private const string RoomOrchestrationHandoffStep = "room-orchestration";
    private const string RoomOrchestrationRoomIdentityKey = "roomOrchestrationRoomIdentity";
    private const string RoomOrchestrationExitedPreparationKey = "roomOrchestrationExitedBeforeRegistration"; // 已存在的旧进程证明
    private const string RoomOrchestrationDeferredPreparationKey = "roomOrchestrationDeferredBeforeRegistration";
    private readonly SemaphoreSlim _roomOrchestrationWorkflowGate = new(1, 1);

    // Explicit new intent notification; automatic admission, online handoff and recovery never issue it.
    internal Action<string>? RoomOrchestrationNewIntent { get; set; }

    private sealed class RoomOrchestrationRegistration(string runId, RoomOrchestrationLaunch launch,
        Func<CancellationToken, Task> verify) : IPurchaseAdmissionContext
    {
        public Func<ArbitrationFacts>? PurchaseWaitingFacts { get; init; }
        private int _launchState; // 0 = prepared, 1 = entered driver registration, 2 = revoked before registration
        internal string RunId { get; } = runId;
        internal RoomOrchestrationLaunch Launch { get; } = launch;
        internal Func<CancellationToken, Task> Verify { get; } = verify;
        internal bool TryBeginLaunch() => Interlocked.CompareExchange(ref _launchState, 1, 0) == 0;
        internal bool RevokeBeforeLaunch() => Interlocked.CompareExchange(ref _launchState, 2, 0) == 0;
        internal bool DriverRegistered { get; set; }
    }

    internal static bool IsRoomOrchestrationWorkflowRun(WorkflowRunRecord run)
        => run.Handoffs.Any(h => h.StepId == RoomOrchestrationHandoffStep);

    private static string? ReadRoomOrchestrationRoomIdentity(WorkflowRunRecord run, string intentId)
    {
        var bindings = run.Handoffs.Where(h => h.StepId == RoomOrchestrationHandoffStep && h.IntentKey == intentId).ToArray();
        if (bindings.Length != 1) return null;
        if (run.ExtensionData?.TryGetValue(RoomOrchestrationRoomIdentityKey, out var registeredRoom) == true
            && registeredRoom.ValueKind == JsonValueKind.String) return registeredRoom.GetString();
        return bindings[0].ExtensionData is { } fields && fields.TryGetValue(RoomOrchestrationRoomIdentityKey, out var room)
            && room.ValueKind == JsonValueKind.String ? room.GetString() : null;
    }

    // 旧版把连接身份用作计划表的房间依赖。只替换已登记运行的依赖，保留原移交、授权和游标。
    internal async Task<bool> TryMigratePurchaseWorkflowRoomAsync(WorkflowRunRecord original, string originalRoom,
        string room, Func<bool> isCurrent, CancellationToken ct)
    {
        if (!_admissionWired || _shutdown || CapabilityBlockReason() != null || original.StopAuthority is not { } authority
            || !authority.IntentId.StartsWith("room-orch-purchase-", StringComparison.Ordinal)
            || room != PurchaseWorkflowPrefix + authority.IntentId || string.IsNullOrWhiteSpace(originalRoom)
            || !IsRegisteredPurchaseWorkflow(original) || !isCurrent()) return false;
        var control = Interlocked.Read(ref _controlRevision);
        using var scope = EnterExecutionAuthorityScope();
        await RecoverExpiredPurchaseOwnerAsync(ct).ConfigureAwait(false);
        await EnsureRecoveredAsync().ConfigureAwait(false);
        if (_runs.Load(original.RunId) is not { } run || run.StopAuthority != authority
            || run.WorkflowId != original.WorkflowId || run.WorkflowRevision != original.WorkflowRevision
            || run.WireRunId != original.WireRunId || !isCurrent()) return false;
        var key = CommandExecutor.RoomOrchestrationTaskKey(authority.IntentId);
        var registrations = TryReadAdmissionSources(includeRetired: true)?.Where(op => op.WireSubmitKey == key
            && ClosedPurchaseRejection(op) == null).Take(2).ToArray();
        if (registrations is not [{ RequestState: OperationRequestState.Accepted } registration]
            || !MatchesPurchaseRegistration(registration, run) || _runs.IsStartupSourceRevoked(authority, run.RunId)) return false;

        await CreateRunner(_clientAccessor()).ValidateInheritedStopAuthorityAsync(authority, ct).ConfigureAwait(false);
        if (!isCurrent()) return false;
        lock (_gate)
        {
            if (_shutdown || _manualResetActive != 0 || control != Interlocked.Read(ref _controlRevision)
                || CurrentBgiEpoch() != authority.Epoch
                || _reservedWorkflows.Contains(run.WorkflowId) || _drives.ContainsKey(run.WorkflowId)
                || run.IsTerminal || run.StopRequested || run.State == WorkflowRunState.Paused || IsExecutionUnavailable(run)
                || run.OnlineHoeingHandoff != null || run.OnlineHoeingGateParked || TaskFlowRuntime.HasPendingRoomSwitch(run)) return false;
            var saved = ReadRoomOrchestrationRoomIdentity(run, authority.IntentId);
            if (saved == room) return true; // 上次写完运行记录后中断，助手尚未补存。
            return saved == originalRoom && _runs.UpdateMergingIf(run.RunId, latest =>
            {
                if (latest.RecordRevision != run.RecordRevision || latest.StopRequested || latest.IsTerminal
                    || latest.StopAuthority != authority || ReadRoomOrchestrationRoomIdentity(latest, authority.IntentId) != originalRoom) return false;
                (latest.ExtensionData ??= new())[RoomOrchestrationRoomIdentityKey] = JsonSerializer.SerializeToElement(room);
                return true;
            }, out _);
        }
    }

    private WorkflowRunRecord? FindRoomOrchestrationWorkflowRun(string intentId, string? runId = null)
    {
        var all = _runs.ListWithIntegrity();
        if (all.UnknownFiles.Count != 0) throw new IOException("运行台账不完整，不能推断编排意图尚未登记");
        var matches = all.Records.Where(r => (string.IsNullOrWhiteSpace(runId)
                ? !IsUnregisteredRetiredRoomOrchestrationPreparation(r) : r.RunId == runId)
            && r.Handoffs.Any(h => h.StepId == RoomOrchestrationHandoffStep && h.IntentKey == intentId)).Take(2).ToArray();
        if (matches.Length > 1) throw new IOException("同一编排意图存在多个运行，原责任待核对");
        return matches.SingleOrDefault();
    }

    private static bool IsUnregisteredRetiredRoomOrchestrationPreparation(WorkflowRunRecord run)
        => run is { State: WorkflowRunState.Cancelled, StopRequested: false }
            && run.ExtensionData is { } fields
            && (fields.GetValueOrDefault(RoomOrchestrationExitedPreparationKey).ValueKind == JsonValueKind.True
                || fields.GetValueOrDefault(RoomOrchestrationDeferredPreparationKey).ValueKind == JsonValueKind.True);

    private static bool IsUnregisteredRoomOrchestrationRun(WorkflowRunRecord run)
        => run.CurrentSubmission is null && run.SubmissionHistory.Count == 0 && run.NodeOutcomes.Count == 0
            && !RunStore.HasUnresolvedTerminalResponsibility(run);

    private void RequireRoomOrchestrationAuthority(RoomOrchestrationLaunch launch, CancellationToken ct, bool checkRoom = true)
    {
        ct.ThrowIfCancellationRequested();
        TaskCenterDriveAuthority.VerifyCurrent();
        if (_shutdown || _manualResetActive != 0)
            throw new BgiStateContinuationStoppedException("原停止授权已变化，撤销编排后继");
        if (CurrentBgiEpoch() != WorkflowStopAuthority.Epoch(launch.Epoch))
        {
            if (launch.IsPurchase)
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "原 BGI 执行通道暂未就绪，等待重新核对");
            throw new BgiStateContinuationStoppedException("原执行进程已变化，撤销编排后继");
        }
        if (_onlineSendGate.IsClosed || CapabilityBlockReason() is not null
            || (checkRoom && FlowRuntime.IsRoomIdentityCurrent?.Invoke(launch.CurrentRoomIdentity) != true))
        {
            if (launch.IsPurchase)
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "目标房间执行准入暂未就绪，等待重新核对");
            throw new BgiStateContinuationStoppedException("原房间授权或目标房间执行准入已变化，撤销编排后继");
        }
    }

    // Use the ordinary FlowRegistration admission path rather than manual StartWorkflow or the old batch's
    // RunSpecified continuation path. A pre-created record is NOT itself a receipt of admission.
    internal async Task<CommandResult> StartRoomOrchestrationWorkflowAsync(RoomOrchestrationLaunch launch,
        Func<CancellationToken, Task> verify, CancellationToken ct)
    {
        var invalid = CommandExecutor.ValidateRoomOrchestrationLaunch(launch);
        if (invalid is not null || launch.Policy.SpecifiedTaskType != "workflow")
            return new() { ErrorCode = "invalid_request", Message = invalid ?? "编排计划表目标、修订或原授权不完整" };
        launch = launch with { Policy = launch.Policy.PostSwitchTask() };
        try { await _roomOrchestrationWorkflowGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new() { ErrorCode = "start_cancelled", Message = "编排已撤销，未登记计划表" }; }
        WorkflowRunRecord? run = null;
        RoomOrchestrationRegistration? registration = null;
        AdmissionRequest? request = null;
        try
        {
            using var authorityScope = EnterExecutionAuthorityScope();
            using var configuration = TryBeginConfigurationOperation();
            if (configuration is null || !_admissionWired)
                return new() { ErrorCode = "state_unavailable", Message = "计划表统一准入尚未开放" };
            RequireRoomOrchestrationAuthority(launch, ct, checkRoom: !launch.IsPurchase);
            await verify(ct).ConfigureAwait(false);
            if (launch.IsPurchase) await RecoverExpiredPurchaseOwnerAsync(ct).ConfigureAwait(false);
            await EnsureRecoveredAsync().ConfigureAwait(false);
            RequireRoomOrchestrationAuthority(launch, ct);
            var policy = launch.Policy;
            var key = CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId);
            if (launch.IsPurchase && !await ReconcilePreviousPurchaseSendAsync(key, ct).ConfigureAwait(false))
                return new() { ErrorCode = "state_unavailable", Message = "团购原发送待核对，切房后计划表尚未登记" };
            var authority = new WorkflowStopAuthorityRecord(WorkflowStopAuthority.Epoch(launch.Epoch)!,
                launch.StopVersion, launch.IntentId, launch.IntentTimestamp, Stopwatch.Frequency);
            string? priorRequest = null;
            var existing = FindRoomOrchestrationWorkflowRun(launch.IntentId);
            if (existing is not null)
            {
                if (launch.IsPurchase && existing.WorkflowId == policy.SpecifiedWorkflowId && existing.StopAuthority == authority
                    && IsRegisteredPurchaseWorkflow(existing) && !existing.StopRequested && !IsExecutionUnavailable(existing)
                    && ReadRoomOrchestrationRoomIdentity(existing, launch.IntentId) == launch.CurrentRoomIdentity)
                {
                    var room = launch.CurrentRoomIdentity;
                    var status = await ContinuePurchaseWorkflowAsync(launch.IntentId, () => launch.CurrentRoomIdentity == room,
                        ct, existing.RunId, room).ConfigureAwait(false);
                    return RoomOrchestrationWorkflowUnknown(launch, existing, "沿原运行核对，状态=" + (status?.Status ?? "未知"));
                }
                if (!launch.IsPurchase || launch.IsUnwritten?.Invoke() != true || existing.StopRequested
                    || existing.State is not (WorkflowRunState.Planned or WorkflowRunState.Interrupted)
                    || IsExecutionUnavailable(existing) || !IsUnregisteredRoomOrchestrationRun(existing)
                    || existing.WorkflowId != policy.SpecifiedWorkflowId
                    || existing.StopAuthority is not { } original || original.IntentId != launch.IntentId
                    || original.IntentTimestamp != authority.IntentTimestamp || ReadRoomOrchestrationRoomIdentity(existing, launch.IntentId) is null)
                    return RoomOrchestrationWorkflowUnknown(launch, existing, "只核对已有运行");

                var read = _admissionStore!.Read();
                if (!IsCompleteAdmissionRead(read)) throw new IOException("原计划表准入记录暂不可读");
                // 重启恢复能明确结清从未签发许可的申请。复用预建运行，已登记、已发送或结果未知的一律只观察。
                var operations = TerminalAdmissionOperations(read.File?.Handoff).Where(op => op.RunBinding == existing.RunId
                    && !(op.OperationType == OperationType.FlowRegistration && op.WireSubmitKey == key && op.TargetEpoch == original.Epoch
                        && WasAbandonedBeforePurchaseSend(op))).Take(2).ToArray();
                if (operations.Length > 1 || existing.AdmissionMappings is { Count: > 0 }
                    || operations.SingleOrDefault() is { } prior && (!CanContinuePurchaseAdmission(prior)
                        || prior.OperationType != OperationType.FlowRegistration || prior.WireSubmitKey != key || prior.TargetEpoch != original.Epoch))
                    return RoomOrchestrationWorkflowUnknown(launch, existing, "原登记已有发送许可，只按原身份核对");

                if (original != authority)
                {
                    if (!HasExitedRoomOrchestrationEpoch(original.Epoch, launch))
                        return RoomOrchestrationWorkflowUnknown(launch, existing, "原预建运行的停止授权不匹配");
                    if (operations.Length == 1 && await _admission!.RevokeRoomOrchestrationUnacceptedAsync(operations[0].RequestIdentity, key)
                        .ConfigureAwait(false) is not { Kind: AdmissionResultKind.TerminalRejected })
                        return RoomOrchestrationWorkflowUnknown(launch, existing, "原预建运行的准入尚未结清");
                    if (!CancelUnregisteredRoomOrchestrationRun(existing.RunId, "原进程退出，未登记驱动", deferredPreparation: true))
                        return RoomOrchestrationWorkflowUnknown(launch, existing, "原预建运行尚未结清");
                    existing = null;
                }
                else priorRequest = operations.SingleOrDefault()?.RequestIdentity;
            }

            BgiJobListSnapshot? purchaseJobs = null;
            ArbitrationFacts ReadPurchaseFacts() => ReadArbitrationFacts(authority.Epoch, purchaseJobs);
            async Task<ArbitrationFacts> RefreshPurchaseFacts(CancellationToken token)
            {
                if (run is { } pending && _runs.Load(pending.RunId)?.StopRequested == true)
                    throw new BgiStateContinuationStoppedException("原计划表预建运行已停止");
                if (RoomOrchestrationExecutorExited(launch))
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "原计划表执行进程已退出，等待新停止授权");
                var facts = ReadPurchaseFacts();
                if ((facts.ExecutionOccupied || facts.ExecutionFactsUnknown) && _clientAccessor() is { } client)
                {
                    try
                    {
                        await client.RefreshStatusSnapshotAsync("purchase-room-workflow", token).ConfigureAwait(false);
                        purchaseJobs = await client.QueryJobListAsync(token).ConfigureAwait(false);
                    }
                    catch (Exception) when (!token.IsCancellationRequested) { return facts; }
                    facts = ReadPurchaseFacts();
                }
                return facts;
            }
            var purchaseContext = launch.IsPurchase ? new PurchaseWorkflowContext(ReadPurchaseFacts, RefreshPurchaseFacts) : null;
            if (purchaseContext is not null && await purchaseContext.Refresh(ct).ConfigureAwait(false)
                is { ExecutionOccupied: true } or { ExecutionFactsUnknown: true })
                return new() { ErrorCode = "execution_occupied", Message = "团购切房后计划表等待空闲，尚未登记驱动" };
            WorkflowSnapshot snapshot;
            try { snapshot = _workflows.LoadSnapshot(policy.SpecifiedWorkflowId); }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or InvalidOperationException)
            { return new() { ErrorCode = "specified_task_missing", Message = ex.Message }; }
            if (snapshot.Document.Activation?.Status == "candidate-ready")
                return new() { ErrorCode = "specified_task_missing", Message = "候选计划表尚未激活" };
            // 仅上面已核实尚未登记的预建运行可撤回。改版后用同一意图重新准备，不能改写旧运行的版本。
            if (existing is not null && existing.WorkflowRevision != snapshot.Revision)
            {
                if (priorRequest is not null && await _admission!.RevokeRoomOrchestrationUnacceptedAsync(priorRequest, key)
                    .ConfigureAwait(false) is not { Kind: AdmissionResultKind.TerminalRejected })
                    return RoomOrchestrationWorkflowUnknown(launch, existing, "原预建运行的准入尚未结清");
                if (!CancelUnregisteredRoomOrchestrationRun(existing.RunId, "计划表已更新，重新核对起点", deferredPreparation: true))
                    return RoomOrchestrationWorkflowUnknown(launch, existing, "原预建运行尚未结清");
                existing = null;
                priorRequest = null;
            }
            var cursor = ResolveCompletionWorkflowCursor(policy, snapshot);
            var runner = CreateRunner(_clientAccessor());
            try { await runner.ValidateInheritedStopAuthorityAsync(authority, ct).ConfigureAwait(false); }
            catch (OperationCanceledException ex) when (launch.IsPurchase && !ct.IsCancellationRequested
                && ex.CancellationToken.IsCancellationRequested && ex is not BgiStateContinuationStoppedException)
            { return new() { ErrorCode = "state_unavailable", Message = "计划表登记前核对停止授权超时，尚未提交" }; }
            try { runner.PreflightStartable(snapshot, cursor.NodeId); }
            catch (InvalidOperationException ex) when (launch.IsPurchase)
            { return new() { ErrorCode = "workflow_preflight_failed", Message = ex.Message }; }

            await verify(ct).ConfigureAwait(false);
            lock (_gate)
            {
                RequireRoomOrchestrationAuthority(launch, ct);
                if (_reservedWorkflows.Contains(policy.SpecifiedWorkflowId) || _drives.ContainsKey(policy.SpecifiedWorkflowId)
                    || _runs.List().Any(r => r.WorkflowId == policy.SpecifiedWorkflowId && r.RunId != existing?.RunId
                        && ActiveStates.Contains(r.State) && !IsExecutionUnavailable(r)) || HasBlockingUnknownRun(policy.SpecifiedWorkflowId))
                    return new() { ErrorCode = "execution_occupied", Message = "目标计划已有活动运行，未登记编排后继" };
                if (ValidateManagedFlowSnapshot(policy.SpecifiedWorkflowId, snapshot.Revision) is { } changed)
                    return new() { ErrorCode = "configuration_revision_mismatch", Message = changed };
                var room = launch.CurrentRoomIdentity;
                if (existing is not null)
                {
                    if (!_runs.UpdateMergingIf(existing.RunId, latest =>
                        {
                            if (latest.StopRequested || IsExecutionUnavailable(latest) || !IsUnregisteredRoomOrchestrationRun(latest)
                                || latest.State is not (WorkflowRunState.Interrupted or WorkflowRunState.Planned)
                                || latest.StopAuthority != authority || latest.ExplicitEntryNodeId != cursor.NodeId) return false;
                            latest.State = WorkflowRunState.Planned;
                            return true;
                        }, out run) || run is null)
                        return RoomOrchestrationWorkflowUnknown(launch, existing, "原预建运行状态已变化");
                }
                else
                {
                    run = _runs.CreateRun(policy.SpecifiedWorkflowId, snapshot.Revision,
                        note: "切房后继准入预备：" + launch.IntentId,
                        handoff: new HandoffIdentity
                        {
                            IntentKey = launch.IntentId, ExecutionId = launch.IntentId, StepId = RoomOrchestrationHandoffStep,
                            Mode = StartupHandoffModes.Start, ExtensionData = new()
                            {
                                [TaskFlowRuntime.RoomDependencyKey] = JsonSerializer.SerializeToElement(true),
                                [RoomOrchestrationRoomIdentityKey] = JsonSerializer.SerializeToElement(room),
                            },
                        },
                        stopAuthority: authority, initialCursor: cursor);
                }
                FlowRuntime.BindRoomDependency(run.RunId, room);
            }
            var prepared = run;
            registration = new(prepared.RunId, launch, verify) { PurchaseWaitingFacts = purchaseContext?.PurchaseWaitingFacts };
            request = new AdmissionRequest
            {
                Namespace = "system", Kind = priorRequest is null ? AdmissionKind.Create : AdmissionKind.ContinueUse,
                RequestIdentity = priorRequest ?? "", SourceDetail = "system:room-orchestration:workflow",
                RunBinding = prepared.RunId, WireSubmitKey = key, OperationType = OperationType.FlowRegistration,
                CallerToken = ct, ProcessLocalContext = registration,
                Candidate = new ArbitrationCandidate
                {
                    Scope = "bgi:local:" + authority.Epoch, Namespace = "system", WorkflowId = prepared.WorkflowId,
                    TriggerOccurrenceId = "system:" + key, ResourceRef = "flow:" + prepared.WorkflowId,
                    Intent = "start", Tier = ArbitrationTier.Plan, Priority = policy.SpecifiedTaskPriority,
                },
            };
            var result = purchaseContext == null ? await _admission!.SubmitAsync(request).ConfigureAwait(false)
                : await SubmitPurchaseWorkflowAsync(request, purchaseContext, ct).ConfigureAwait(false);
            var submission = result;
            result = await RevokeUnacceptedRoomOrchestrationAdmissionAsync(result, key).ConfigureAwait(false);
            if (result.Kind == AdmissionResultKind.Accepted)
            {
                if (!registration.DriverRegistered) return RoomOrchestrationWorkflowUnknown(launch, prepared, result.Detail);
                return new() { Status = "success", JobId = prepared.RunId,
                    TargetProcessId = launch.Epoch.ProcessId, TargetStartTicksUtc = launch.Epoch.StartTicksUtc.ToString(),
                    ResponsibilityState = ResponsibilityState.Pending, Message = "编排计划表已受理，运行结果另行核对" };
            }

            if (launch.IsPurchase && (result.Kind is AdmissionResultKind.NeedReconcile or AdmissionResultKind.Reconciling
                || result.ResponsibilityState == ResponsibilityState.Pending))
                return RoomOrchestrationWorkflowUnknown(launch, prepared, result.ReasonCode + " " + result.Detail);
            var retry = launch.IsPurchase && launch.IsUnwritten?.Invoke() == true
                && (result.Kind == AdmissionResultKind.TerminalRejected || IsUnsentPurchaseRetry(result) && string.IsNullOrEmpty(result.RequestIdentity))
                && (_shutdown || !ct.IsCancellationRequested && (result.ReasonCode == RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor
                    || IsUnsentPurchaseRetry(submission) || CanRetryPurchaseRegistration(submission)
                    || submission is { Kind: AdmissionResultKind.RetryableRejected, ReasonCode: "task_running" }));
            // 仅未登记且本次准入已结清时释放预建运行，保留原拒绝原因，避免被撤销回执覆盖。
            if (registration.RevokeBeforeLaunch() && CancelUnregisteredRoomOrchestrationRun(prepared.RunId, submission.Detail, retry))
                return new() { ErrorCode = retry ? RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor
                    : string.IsNullOrWhiteSpace(result.ReasonCode) ? "start_cancelled" : result.ReasonCode,
                    Message = retry ? $"计划表尚未登记（{submission.ReasonCode}）：{submission.Detail}" : "编排计划表未受理：" + result.Detail };
            return RoomOrchestrationWorkflowUnknown(launch, prepared, result.Detail);
        }
        catch (Exception ex)
        {
            if (run is not null)
            {
                if (registration is not null && !registration.RevokeBeforeLaunch())
                    return RoomOrchestrationWorkflowUnknown(launch, run, ex.Message);
                var requestId = request?.RequestIdentity;
                var revoked = !string.IsNullOrEmpty(requestId) && await RevokeUnacceptedRoomOrchestrationAdmissionAsync(
                    AdmissionResult.Of(AdmissionResultKind.NeedReconcile, "start_cancelled", ex.Message, requestId),
                    CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId)).ConfigureAwait(false)
                    is { Kind: AdmissionResultKind.TerminalRejected };
                if (!string.IsNullOrEmpty(requestId) && !revoked)
                    return RoomOrchestrationWorkflowUnknown(launch, run, ex.Message);
                var deferred = launch.IsPurchase && launch.IsUnwritten?.Invoke() == true
                    && (_shutdown || !ct.IsCancellationRequested && ex is (BgiNotSentException or StartupSourceUnavailableException
                        or IOException or TimeoutException or ObjectDisposedException or TaskCanceledException));
                if (CancelUnregisteredRoomOrchestrationRun(run.RunId, ex.Message, deferred))
                    return new() { ErrorCode = deferred ? RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor : "start_cancelled",
                        Message = "编排计划表未受理：" + ex.Message };
                return RoomOrchestrationWorkflowUnknown(launch, run, ex.Message);
            }
            return new() { ErrorCode = ex is CommandExecutor.CompletionStartException e ? e.Code
                : ex is OperationCanceledException or StartupSourceStoppedException ? "start_cancelled" : "state_unavailable", Message = ex.Message };
        }
        finally { _roomOrchestrationWorkflowGate.Release(); }
    }

    private static CommandResult RoomOrchestrationWorkflowUnknown(RoomOrchestrationLaunch launch, WorkflowRunRecord run, string detail)
    {
        var epoch = WorkflowStopAuthority.TryEpoch(run.StopAuthority?.Epoch, out var original) ? original : launch.Epoch;
        return new() { ErrorCode = "result_unknown", JobId = run.RunId, TargetProcessId = epoch.ProcessId,
            TargetStartTicksUtc = epoch.StartTicksUtc.ToString(), ResponsibilityState = ResponsibilityState.Pending,
            Message = "编排计划表受理结果待核对，禁止重发：" + detail };
    }

    private bool RoomOrchestrationExecutorExited(RoomOrchestrationLaunch launch)
    {
        var current = CurrentBgiEpoch();
        return !string.IsNullOrEmpty(current) && current != WorkflowStopAuthority.Epoch(launch.Epoch)
            && CommandExecutor.ProbeOriginalBgiProcess(launch.Epoch) == false;
    }

    private bool CancelUnregisteredRoomOrchestrationRun(string runId, string reason, bool deferredPreparation = false)
    {
        try
        {
            lock (_gate)
            {
                if (_drives.Values.Any(entry => entry.RunId == runId)) return false;
                var cancelled = _runs.UpdateMergingIf(runId, latest =>
                {
                    if (!IsRoomOrchestrationWorkflowRun(latest) || !IsUnregisteredRoomOrchestrationRun(latest)
                        || latest.State is not (WorkflowRunState.Planned or WorkflowRunState.Interrupted or WorkflowRunState.Cancelled)
                        || deferredPreparation && latest.StopRequested) return false;
                    if (deferredPreparation)
                        (latest.ExtensionData ??= new())[RoomOrchestrationDeferredPreparationKey] = JsonSerializer.SerializeToElement(true);
                    else latest.StopRequested = true;
                    latest.State = WorkflowRunState.Cancelled;
                    latest.OnlineHoeingGateParked = false;
                    latest.Note += "；编排未获准，本次已撤销：" + reason;
                    return true;
                }, out _);
                if (cancelled) FlowRuntime.ForgetRoomDependency(runId);
                return cancelled;
            }
        }
        catch (Exception ex) { TryLog("[任务编排] 未受理运行清理尚未确认：" + ex.Message); return false; }
    }

    private async Task<AdmissionResult> RevokeUnacceptedRoomOrchestrationAdmissionAsync(AdmissionResult result, string key)
    {
        if (result.Kind == AdmissionResultKind.Accepted || _admission is null) return result;
        try
        {
            var revoked = await _admission.RevokeRoomOrchestrationUnacceptedAsync(result.RequestIdentity, key).ConfigureAwait(false);
            if (revoked is { Kind: AdmissionResultKind.TerminalRejected }) return revoked;
        }
        catch (Exception ex) { TryLog("[任务编排] 原未获准操作撤销未确认：" + ex.Message); }
        return result;
    }

    // Final registration owns the original admission. A same-room refresh can rerun its checks
    // while the record is still prepared. An existing driver is only observed by its original identity.
    private async Task<SendOutcome> DispatchRoomOrchestrationRegistrationAsync(SubmissionDispatch dispatch, WorkflowRunRecord run)
    {
        if (dispatch.ProcessLocalContext is not RoomOrchestrationRegistration context || context.RunId != run.RunId)
            return new SendOutcome.Rejected("start_cancelled", false, "host:room-orchestration-no-original-context");
        var launch = context.Launch;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(dispatch.CallerToken, _shutdownCts.Token);
        var ct = lifetime.Token;
        WorkflowRunner runner;
        using var registrationBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (launch.IsPurchase) registrationBudget.CancelAfter(TimeSpan.FromSeconds(10));
        var began = Stopwatch.GetTimestamp();
        while (true)
        {
            var check = registrationBudget;
            try
            {
                if (launch.IsPurchase && _runs.Load(run.RunId)?.StopRequested == true)
                    return new SendOutcome.Rejected("start_cancelled", false, "host:prepared_run_manually_stopped");
                RequireRoomOrchestrationAuthority(launch, check.Token, checkRoom: !launch.IsPurchase);
                await context.Verify(check.Token).ConfigureAwait(false);
                var client = _clientAccessor();
                if (launch.IsPurchase && client is null && _runnerFactory is null)
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待当前 BGI 通道重新确认计划表授权");
                runner = CreateRunner(client);
                await runner.ValidateInheritedStopAuthorityAsync(run.StopAuthority, check.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    RequireRoomOrchestrationAuthority(launch, check.Token);
                    if (launch.IsPurchase && !ReferenceEquals(client, _clientAccessor()))
                        throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待当前 BGI 通道重新确认计划表授权");
                    var latest = _runs.Load(run.RunId);
                    if (latest is not { State: WorkflowRunState.Planned, StopRequested: false }
                        || IsExecutionUnavailable(latest) || !IsUnregisteredRoomOrchestrationRun(latest)
                        || latest.StopAuthority != run.StopAuthority || latest.StopAuthority?.IntentId != launch.IntentId
                        || latest.StopAuthority?.Version != launch.StopVersion || latest.StopAuthority?.Epoch != WorkflowStopAuthority.Epoch(launch.Epoch)
                        || ReadRoomOrchestrationRoomIdentity(latest, launch.IntentId) is not { } preparedRoom
                        || ValidateManagedFlowSnapshot(run.WorkflowId, run.WorkflowRevision) is not null)
                        return new SendOutcome.Rejected("start_cancelled", false, "host:room-orchestration-registration-revoked");
                    var room = launch.CurrentRoomIdentity;
                    if (preparedRoom != room)
                    {
                        if (!launch.IsPurchase || !_runs.UpdateMergingIf(run.RunId, current =>
                            {
                                if (current.StopRequested || current.State != WorkflowRunState.Planned) return false;
                                (current.ExtensionData ??= new())[RoomOrchestrationRoomIdentityKey] = JsonSerializer.SerializeToElement(room);
                                return true;
                            }, out _))
                            return new SendOutcome.Rejected("start_cancelled", false, "host:room-orchestration-room-rebind");
                    }
                    FlowRuntime.BindRoomDependency(run.RunId, room);
                }
                check.Token.ThrowIfCancellationRequested();
                launch.BeforeWriting?.Invoke();
                ct.ThrowIfCancellationRequested();
                if (!context.TryBeginLaunch())
                    return new SendOutcome.Rejected("start_cancelled", false, "host:room-orchestration-registration-revoked");
                break;
            }
            catch (Exception ex) when (launch.IsPurchase && !ct.IsCancellationRequested &&
                (ex is StartupSourceUnavailableException or IOException or TimeoutException or ObjectDisposedException or TaskCanceledException
                    || ex is BgiNotSentException { EvidenceCode: BgiNotSentException.ChannelNotReady or BgiNotSentException.PipeNotConnected }
                    || ex is OperationCanceledException cancelled and not BgiStateContinuationStoppedException
                        && (check.IsCancellationRequested || cancelled.CancellationToken.IsCancellationRequested)))
            {
                // Give a healthy round of verification its normal I/O budget, but don't keep
                // a known-unavailable channel inside shared admission for a full reconnect cycle.
                if (!RoomOrchestrationExecutorExited(launch) && Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(1))
                {
                    try { await Task.Delay(200, check.Token).ConfigureAwait(false); continue; }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    catch (OperationCanceledException) { return new SendOutcome.Rejected("start_cancelled", false, "host:caller_cancelled"); }
                }
                return new SendOutcome.Rejected(RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor, false,
                    "host:room-orchestration-before-registration", ex.Message);
            }
            catch (Exception ex) { return new SendOutcome.Rejected("start_cancelled", false, "host:room-orchestration-final-verify", ex.Message); }
        }
        var registration = LaunchDrive(run.WorkflowId, runner, drive => runner.StartExistingRunAsync(run.RunId, drive.Token),
            $"已受理启动（流程 {run.WorkflowId}）", run.RunId);
        if (registration.Status == HostActionStatus.Unavailable) return new SendOutcome.Unknown("host:orphaned_mid_launch");
        context.DriverRegistered = true;
        return new SendOutcome.Accepted("host:drive_registered", run.RunId);
    }

    // Pure observation: no recovery scan, new drive, new permission, or resume. Empty runId is used after an ambiguous registration reply.
    internal Task<BgiTaskQueueStatus?> QueryRoomOrchestrationWorkflowAsync(string runId, string intentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var run = FindRoomOrchestrationWorkflowRun(intentId, runId);
            if (run is null) return Task.FromResult<BgiTaskQueueStatus?>(null);
            var room = ReadRoomOrchestrationRoomIdentity(run, intentId);
            if (room is null || run.StopAuthority is not { } authority || authority.IntentId != intentId) return Task.FromResult<BgiTaskQueueStatus?>(null);
            var observed = CompletionWorkflowStatus(run, intentId);
            bool liveDrive;
            lock (_gate) liveDrive = _drives.TryGetValue(run.WorkflowId, out var drive) && drive.RunId == run.RunId;
            var stopped = run.StopRequested || IsExecutionUnavailable(run);
            var status = observed.Status;
            if (!observed.ExecutionExitConfirmed)
            {
                // 预建运行本身不证明驱动已登记。重启后还必须区分停止请求、登记回执和实际运行。
                var registration = TryReadAdmissionSources(includeRetired: true)?.SingleOrDefault(op =>
                    op.RunBinding == run.RunId && op.OperationType == OperationType.FlowRegistration
                    && op.WireSubmitKey == CommandExecutor.RoomOrchestrationTaskKey(intentId) && !WasAbandonedBeforePurchaseSend(op));
                if (stopped || !FlowRuntime.HasBoundRoomIdentity(run.RunId, room)
                    || status == "queued" && !liveDrive && registration?.RequestState is not (OperationRequestState.Accepted or OperationRequestState.TerminalCompleted)
                    || status is ("running" or "completing") && !liveDrive)
                    status = "result_unknown";
            }
            var failure = status == "failed" ? run.NodeOutcomes.FirstOrDefault(n => n.Result is "failed" or "rejected" && n.RetryNextAttempt == null) : null;
            return Task.FromResult<BgiTaskQueueStatus?>(new()
            {
                TaskHandle = run.RunId, IdempotencyKey = intentId, Epoch = observed.Epoch, WorkflowRunId = run.WireRunId,
                RoomIdentity = room, StopVersion = authority.Version, StopRequested = stopped, Status = status,
                ExecutionExitConfirmed = observed.ExecutionExitConfirmed, Cancelled = observed.Cancelled,
                ErrorCode = observed.ErrorCode ?? (failure == null ? null : "workflow_node_" + failure.Result),
                ErrorMessage = failure == null ? observed.ErrorMessage : $"节点 {failure.NodeId} {failure.Reason}。{observed.ErrorMessage}",
            });
        }
        catch { return Task.FromResult<BgiTaskQueueStatus?>(null); }
    }
}
