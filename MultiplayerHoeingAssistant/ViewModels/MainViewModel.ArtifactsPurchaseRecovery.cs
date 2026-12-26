using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    // 暂停不是改派。先固定点击的派工，发送时再固定 BGI 句柄，禁止迟到的开关影响下一轮。
    private async Task<CommandResult> TogglePurchasePauseAsync(RemoteCommand command)
    {
        var target = command.Params?.GetValueOrDefault("purchasePauseInstruction")?.ToString();
        var before = _purchaseState?.Round;
        var version = Volatile.Read(ref _purchaseOnlineCancellationVersion);
        await _purchaseGate.WaitAsync();
        try
        {
            var state = _purchaseState;
            var round = state?.Round;
            if (_commandExecutor is not { } executor || !IsArtifactsPurchaseRoom || before != round
                || version != Volatile.Read(ref _purchaseOnlineCancellationVersion) || RoomSwitchHasPendingRequest
                || target != null && target != (round?.InstructionId ?? "") || command.ExpiresAtUtc <= DateTimeOffset.UtcNow
                || round != null && (state!.Identity != PurchaseIdentity() || state.Revoked || round.StopRequested
                    || round.EndRequested || round.TerminalKind != null))
                return new() { ErrorCode = "not_current", Message = "原团购任务已变化，未操作其他任务" };
            if (round != null)
            {
                if (!string.IsNullOrEmpty(command.CommandId) && round.AppliedPauseCommands.Contains(command.CommandId))
                    return new() { Status = "success", Message = "已处理本次暂停或继续，未重复操作" };
                if (!round.Submitted)
                {
                    round.PausedBeforeStart = !round.PausedBeforeStart;
                    if (!string.IsNullOrEmpty(command.CommandId)) round.AppliedPauseCommands.Add(command.CommandId);
                    SavePurchaseState(state!);
                    return new() { Status = "success", Message = round.PausedBeforeStart ? "已暂停当前团购启动" : "已恢复当前团购启动" };
                }
                if (round.JobId == null || !CoordinatedBatchLoop.SameEpoch(round.Epoch, GetBoundTaskCenterClient()?.ServerEpoch))
                    return new() { ErrorCode = "state_unavailable", Message = "正在核对原团购作业，未向其他任务发送暂停" };
            }
            command.Params!["expectedPurchaseJob"] = round?.JobId ?? "";
            var result = await executor.ExecuteAsync(command);
            if (round != null && result.Status == "success")
            {
                if (!string.IsNullOrEmpty(command.CommandId)) round.AppliedPauseCommands.Add(command.CommandId);
                SavePurchaseState(state!);
            }
            return result;
        }
        finally { _purchaseGate.Release(); }
    }

    private static bool MissingPurchaseHolder(PurchaseRoomView? view, string uid) =>
        view is { Ended: false, BatchId.Length: > 0 } && view.RoundFor(uid) == null
        && view.Members.Any(m => m is { Role: "main", Registered: true, State: "Waiting" })
        && view.Members.Any(m => m.Uid == uid && m is { Role: "holder", Registered: false, State: "offline" or "recovering" }
            && m.Reason != "manual_stop");

    // 主号候场时由缺席小号的现有同步接手。只有原进程已退出、旧轮已释放，才清理本机残留的接管。
    private async Task<int> ReconcilePurchaseStandbyAsync(ArtifactsPurchaseLocalState state, PurchaseSyncReply reply,
        int generation, int version)
    {
        if (reply.Registration is not { Registered: false } registration
            || registration.BlockedReason is not (null or "等待当前执行端的控制房上线回执" or "上线编号与本执行端的历史登记冲突，等待重新登记")
            || _config?.PlayerUid is not { } uid || !MissingPurchaseHolder(reply.View, uid))
            return ReconcilePurchaseRegistration(state, reply, generation, version);
        var batch = reply.View!.BatchId!;
        if (CurrentPurchaseGroup == null || HasPendingPurchaseRoomSuccessor()
            || reply.Instructions.Any(i => !state.IsHandled(i.Id) && i.Kind is "StopPurchase" or "ResetLocal" or "StartRound" or "EndRound" or "CompletionAction")
            || state.Round != null || state.ManualWorkPending || state.Completion != null || state.Waiting != null
            || state.ResetRecovery != null || state.PendingDirectIntent != null || state.ReadFailed || state.Revoked
            || state.Identity != PurchaseIdentity() || state.OnlineGeneration != generation || state.LastGeneration != generation
            || _intentLifecycle.ArmedOnlineGeneration != generation || version != Volatile.Read(ref _purchaseOnlineCancellationVersion)
            || RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0 || _disposing) return 0;

        if (state.Ticket != null || state.SendGateClosed)
        {
            if (state.HolderRecoveryBatchId == batch || state.Epoch is not { } old || CommandExecutor.ProbeOriginalBgiProcess(old) != false)
            {
                ObservePurchaseError($"占位小号 {uid} 尚有旧接管，等待确认原执行环境已释放");
                return 0;
            }
            // 仅复位已退出的旧进程所持票据和发送门，不重启新进程或撤销其他任务。
            state.HolderRecoveryBatchId = batch;
            if (!SavePurchaseState(state) || !await ReleasePurchaseTakeoverAsync(state, resume: false))
            {
                ObservePurchaseError($"占位小号 {uid} 旧执行状态复位未确认，等待核对原接管");
                return 0;
            }
            AddLog($"[狗粮团购] 占位小号 {uid} 已清理退出进程的旧接管，继续核对本批登记");
        }
        return ReconcilePurchaseRegistration(state, reply, generation, version);
    }

    // 正式报名与控制房上线是两个事实。服务端返回同源冲突下限后，在原请求内只换登记号。
    private int ReconcilePurchaseRegistration(ArtifactsPurchaseLocalState state, PurchaseSyncReply reply,
        int generation, int version)
    {
        if (reply.Registration is not { } registration || generation <= 0) return 0;
        int next;
        string? orchestration;
        lock (_purchaseOnlineGate)
        {
            if (version != _purchaseOnlineCancellationVersion || state.Revoked || state.LastGeneration != generation
                || state.OnlineGeneration != generation || state.Identity != PurchaseIdentity()
                || _intentLifecycle.ArmedOnlineGeneration != generation || state.ResetRecovery != null
                || _disposing || RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0) return 0;
            if (registration.Registered)
            {
                // 正式报名和控制房上线回执是两个独立事实。看到这两个回执才能确认本次登记完成。
                if (_intentLifecycle.IsReportConfirmed(generation) && (state.RegistrationPending
                    || reply.View?.BatchId is { Length: > 0 } batch && batch != state.RegisteredBatchId))
                {
                    var pendingRegistration = state.RegistrationPending;
                    state.RegistrationPending = false;
                    state.UnconfirmedRegistrationFallback = null;
                    if (reply.View?.BatchId is { Length: > 0 } registeredBatch) state.RegisteredBatchId = registeredBatch;
                    SavePurchaseState(state);
                    if (pendingRegistration) AddLog("[狗粮团购] 已确认本人正式登记，按当前轮候安排执行");
                }
                return 0;
            }
            if (!string.IsNullOrWhiteSpace(registration.BlockedReason)) ObservePurchaseError(registration.BlockedReason);
            if (registration.BlockedReason == "原上线续号已被人工停止，等待新的明确上线" && state.RenewalGeneration == generation)
            {
                // 服务端确认的是整个原续号授权，包含本机未曾收到的历史登记下限。
                RevokePurchaseState(state);
                return 0;
            }
            if (reply.Instructions.Any(i => i.Kind is "StopPurchase" or "ResetLocal" or "StartRound" or "CompletionAction"
                && !state.IsHandled(i.Id))) return 0;
            var member = reply.View?.Members.FirstOrDefault(m => m.Uid == _config?.PlayerUid);
            // 结批视图保留历史撤回。当前停止以指令和本次登记的明确拒绝为准，不能让旧批否决补报。
            var endedHolder = reply.View is { Ended: true } && member?.Role == "holder";
            if (registration.BlockedReason == "已人工下线，等待新的明确上线"
                    && (endedHolder || state.AutomaticHolderGeneration == generation)
                || !state.RegistrationPending && !endedHolder && member is { Role: "holder", Reason: "manual_stop", Registered: false })
            {
                // 这是服务器已确认撤回，不是需要修补的报名编号；不得用换号重新授权。
                RevokePurchaseState(state);
                return 0;
            }
            // 已确认并结清的主号或明确未选中的主号不是登记冲突。小号仍可保有跨轮次的待命。
            if (member is { Role: "main" } && (member.Participating == false && member.State != "idle"
                || !state.RegistrationPending && (reply.View!.Ended || member.Registered != true
                    || member.State is not ("Waiting" or "Deferred")
                    || state.RegisteredBatchId != null && state.RegisteredBatchId != reply.View.BatchId))) return 0;
            if (!state.RegistrationPending && member == null) return 0; // 服务器原记录暂不可读，不猜测新的报名。
            if (registration.GenerationFloor == 0 && (registration.BlockedReason == "等待当前执行端的控制房上线回执"
                || registration.BlockedReason == null && !state.RegistrationPending && member != null && MissingPurchaseHolder(reply.View, member.Uid)))
            {
                // 短连接重建或新批缺员时优先补报原编号，只有服务器明确撞号才换号。
                if (state.NextRegistrationReportUtc > DateTime.UtcNow) return 0;
                state.NextRegistrationReportUtc = DateTime.UtcNow.AddSeconds(10);
                _intentLifecycle.NoteReportPending(generation);
                if (!state.RegistrationPending) state.UnconfirmedRegistrationFallback = generation;
                state.RegistrationPending = true;
                SavePurchaseState(state);
                return generation;
            }
            orchestration = GetRoomOrchestrationOnlineOrigin(generation)?.IntentId;
            next = state.RenewRegistration(_intentLifecycle, generation, registration);
            if (next == 0) return 0;
            if (_workflowOnlineOrigin is { } flow && flow.Generation == generation)
                _workflowOnlineOrigin = flow with { Generation = next };
            SavePurchaseState(state);
        }
        if (orchestration != null)
            UpdateRoomOrchestrationExecution(orchestration, old => old.OnlineGeneration == generation && !old.OnlineRevoked
                ? old with { OnlineGeneration = next } : old);
        AddLog($"[狗粮团购] 上线编号与原记录冲突，已沿用本次请求重新登记（{generation} → {next}）");
        return next;
    }

    // 在线候场不应在真正被停止之后继续换号。只有已读到本轮有效的停止才撤回；通道暂不可用仍继续同步。
    private async Task ObservePurchaseRegistrationStopAsync(ArtifactsPurchaseLocalState state, int onlineIntentVersion, CancellationToken ct)
    {
        if (!state.IsPurchaseRoom && !_isArtifactsPurchaseRoom && _config?.ActiveRoomProfile?.RoomType != ControlRoomType.Purchase
            || state.Revoked || state.OnlineGeneration is not > 0 || state.ManualWorkPending
            || state.ResetRecovery != null || GetBoundTaskCenterClient() is not { ServerEpoch: { } epoch } peer) return;
        var generation = state.OnlineGeneration;
        var original = state.Epoch ?? state.Round?.Epoch;
        if (original != null && !CoordinatedBatchLoop.SameEpoch(original, epoch)
            && CommandExecutor.ProbeOriginalBgiProcess(original) != false) return;
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var fence = await peer.ReadStateContinuationStopFenceAsync(epoch, probe.Token);
            if (fence == null || !CoordinatedBatchLoop.SameEpoch(epoch, peer.ServerEpoch)) return;
            lock (_purchaseOnlineGate)
            {
                if (onlineIntentVersion != _purchaseOnlineCancellationVersion || state.Revoked
                    || state.OnlineGeneration != generation || state.Identity != PurchaseIdentity()) return;
                if (PurchaseStopHistoryPending(state, fence)) return;
                if (!PurchaseRegistrationSurvivesStop(state, fence)) RevokeForPurchaseStop(state, fence);
                // 未派工的自动待命暂不记为已核准执行，原派工到达时再核对实际签发时刻。
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { ObservePurchaseError("当前 BGI 停止状态暂不可读，保留原团购请求：" + ex.Message); }
    }

    // 已经交给计划表的动作，重连时按原指令查到该次运行，不能根据当前绑定再次新建计划。
    private async Task ObservePurchaseWorkflowAsync(ArtifactsPurchaseLocalState state, CancellationToken ct)
    {
        var waiting = state.OnlineGeneration > 0;
        var id = waiting ? state.WaitingWorkflow : state.CompletionWorkflow;
        if (id == null || state.Revoked || state.ManualWorkPending || state.Round != null || state.Completion != null) return;
        bool Current() => !state.Revoked && !state.ManualWorkPending && state.Round == null
            && !RoomSwitchHasPendingRequest && state.Identity == PurchaseIdentity() && state.Completion == null
            && (waiting ? state.WaitingWorkflow == id && state.OnlineGeneration > 0 && _purchaseView is { Ended: false }
                && _purchaseView.Members.Any(m => m.Uid == _config?.PlayerUid && m.State is "Waiting" or "Deferred")
                : state.CompletionWorkflow == id && state.OnlineGeneration == 0 && state.CompletedBatchId != null);
        if (!Current()) return;
        var status = await TaskCenterHost.ContinuePurchaseWorkflowAsync(id, Current, ct);
        if (!Current() || ArtifactsPurchaseBinding.GroupTerminalKind(status) is not { } outcome) return;
        if (waiting) state.WaitingWorkflow = null;
        else state.CompletionWorkflow = null;
        SavePurchaseState(state);
        AddLog($"[狗粮团购] {(waiting ? "等待" : "个人收尾")}计划表{(outcome == "groupCompleted" ? "执行完成" : outcome == "groupCancelled" ? "已取消" : "执行失败")}，运行={status!.WorkflowRunId ?? status.TaskHandle} {status.ErrorMessage}");
    }

    private async Task FinishWaitingBeforePurchaseAsync(ArtifactsPurchaseLocalState state, bool finishing,
        bool resume, CancellationToken ct)
    {
        if (state.LastWaitingActionId is not { } id || state.LastWaitingActionGeneration != state.LastGeneration) return;
        if (finishing && !resume)
        {
            // 业务结清（包括缺员超时）也不能让原等待继续占着切房、指定后继所需的位置。
            state.MarkWaitingStop(id);
            await FinishStoppedPurchaseActionsAsync(state, [id]);
            return;
        }
        if (GetBoundTaskCenterClient() is not { ServerEpoch: { } epoch } peer) return;
        // 已经运行的等待由原接管/恢复逻辑处理。这里只撤排队项，绝不按名字取消别的任务。
        var key = "purchase-action/" + id;
        var status = await peer.QueryTaskQueueStatusByKeyAsync(key, ct);
        if (status is { Status: "pending", TaskHandle: { Length: > 0 } handle } && status.IdempotencyKey == key
            && state.LastWaitingActionId == id && CoordinatedBatchLoop.SameEpoch(epoch, peer.ServerEpoch))
            await peer.CancelOwnedTaskAsync(handle, epoch, ct);
    }

    private async Task YieldPurchaseForManualWorkflowAsync(long timestamp)
    {
        if (!IsExecutorMode || !IsArtifactsPurchaseRoom && CurrentPurchaseGroup == null) return;
        var issued = DateTimeOffset.UtcNow;
        TaskCenterHost.TryGetPendingManualWorkflow(timestamp, out var runId);
        var resumedAction = runId == null ? null : TaskCenterHost.Runs.Load(runId)?.StopAuthority?.IntentId;
        var state = await BeginPurchaseSideWorkAsync(issued, resumedAction);
        if (state == null)
        {
            await CancelPurchaseForNewManualWorkAsync(includeWaiting: true);
            return;
        }
        try
        {
            state.ManualWorkflowTimestamp = timestamp;
            state.ManualWorkflowRunId = runId;
            if (state.PendingActionStops() is { Length: > 0 } stops)
                await FinishStoppedPurchaseActionsAsync(state, stops);
        }
        finally { EndPurchaseSideWork(state, issued, null); }
    }

    // 发出过启动请求时，只有原进程证实撤出了排队项或封住了原键，才可以保留候场。
    private async Task<ArtifactsPurchaseLocalState?> BeginPurchaseSideWorkAsync(DateTimeOffset issuedAt, string? resumedAction = null)
    {
        var state = _purchaseState;
        if (state is not { Revoked: false, OnlineGeneration: > 0 } || state.Identity != PurchaseIdentity()
            || state.Round is not { IsHolder: false, ConfigStarted: false, NativeStarted: false,
            PreviousProcessMayHaveStarted: false, StopRequested: false, EndRequested: false,
            NeedsStopObservation: false, TerminalKind: null } round)
            return BeginPurchaseSideWork(issuedAt, resumedAction);
        var version = Volatile.Read(ref _purchaseOnlineCancellationVersion);
        bool Current() => version == Volatile.Read(ref _purchaseOnlineCancellationVersion) && state == _purchaseState
            && state.Round == round && state.Identity == PurchaseIdentity() && !state.Revoked && !round.StopRequested
            && !round.EndRequested && !RoomSwitchHasPendingRequest;
        await _purchaseGate.WaitAsync();
        try
        {
            if (!Current()) throw new OperationCanceledException("原团购派工已变化");
            if (round.ConfigStarted || round.NativeStarted || round.TerminalKind != null || round.PreviousProcessMayHaveStarted
                || round.NeedsStopObservation) return null;
            if (round.Submitted)
            {
                if (round.Epoch is not { } epoch || GetBoundTaskCenterClient() is not { } peer
                    || !CoordinatedBatchLoop.SameEpoch(epoch, peer.ServerEpoch)) return null;
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(state.Lifetime.Token);
                budget.CancelAfter(TimeSpan.FromSeconds(5));
                var key = round.Key;
                var status = await peer.QueryTaskQueueStatusByKeyAsync(key, budget.Token);
                if (!Current()) throw new OperationCanceledException("原团购派工已变化");
                if (status?.IdempotencyKey != key || !CoordinatedBatchLoop.SameEpoch(epoch, status.Epoch)) return null;
                if (status.Status == "not_found" && round.JobId == null)
                {
                    if (!await peer.WithdrawUnacceptedPurchaseAsync(key, epoch, budget.Token)) return null;
                }
                else
                {
                    if (status.Status != "pending" || status.TaskHandle is not { Length: > 0 } handle
                        || round.JobId != null && round.JobId != handle) return null;
                    round.JobId = handle;
                    await peer.CancelOwnedTaskAsync(handle, epoch, budget.Token);
                    status = await peer.QueryTaskQueueStatusByKeyAsync(key, budget.Token);
                    if (status?.TaskHandle != handle || status.IdempotencyKey != key
                        || !CoordinatedBatchLoop.SameEpoch(epoch, status.Epoch) || !round.QueueCancellationProvesNoExecution(status)) return null;
                }
                round.Submitted = false;
                round.YieldBeforeStart = true;
                round.TerminalKind = "groupNotStarted";
                SavePurchaseState(state);
            }
            if (!round.HasProvenNeverStarted && !round.YieldBeforeStart) return null;
            if ((state.Ticket != null || state.SendGateClosed) && !await ReleasePurchaseTakeoverAsync(state, resume: false)) return null;
            if (!Current()) throw new OperationCanceledException("原团购派工已变化");
            return BeginPurchaseSideWork(issuedAt, resumedAction);
        }
        catch (Exception ex) when (Current())
        {
            ObservePurchaseError("排队撤回未确认，按原派工核对退出：" + ex.Message);
            return null;
        }
        finally { _purchaseGate.Release(); }
    }

    // 候场是报名，不是占用。先允许新人工工作，再按真实作业和本机执行槽决定何时可接棒。
    private ArtifactsPurchaseLocalState? BeginPurchaseSideWork(DateTimeOffset issuedAt, string? resumedAction = null)
    {
        lock (_purchaseOnlineGate)
        {
            if (_purchaseState is not { Revoked: false, OnlineGeneration: > 0, Completion: null,
                    Ticket: null, SendGateClosed: false } state || state.Identity != PurchaseIdentity()
                || !IsArtifactsPurchaseRoom || _config == null
                || CurrentPurchaseSettings?.HolderUids.Contains(_config.PlayerUid) != false) return null;
            if (state.Round is { } reserved)
            {
                if (reserved.IsHolder || (!reserved.HasProvenNeverStarted && !reserved.YieldBeforeStart)
                    || reserved.StopRequested || reserved.EndRequested) return null;
                reserved.YieldBeforeStart = true;
                reserved.TerminalKind = "groupNotStarted";
                reserved.TerminalReason = "新人工任务优先，撤销尚未执行的预留并保留轮候";
            }
            state.ClearManualWork();
            state.LastManualStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            state.ManualWorkUtc = issuedAt;
            Interlocked.Increment(ref state.ManualWorkInFlight);
            WithdrawPurchaseWaiting(state, "最新人工任务优先，保留团购轮候");
            if (state.LastWaitingActionId is { } waiting && state.LastWaitingActionGeneration == state.LastGeneration
                && resumedAction != waiting) state.MarkWaitingStop(waiting);
            SavePurchaseState(state);
            return state;
        }
    }

    private void EndPurchaseSideWork(ArtifactsPurchaseLocalState state, DateTimeOffset issuedAt, CommandResult? result)
    {
        lock (_purchaseOnlineGate)
        {
            Interlocked.Decrement(ref state.ManualWorkInFlight);
            if (state.Identity != PurchaseIdentity() || state.ManualWorkUtc != issuedAt) return;
            if (result is { IsTerminal: true } or { Status: "failed", ResponsibilityState: not ResponsibilityState.Pending, JobId: null })
                state.ClearManualWork();
            else
            {
                state.ManualWorkJob = result?.JobId;
                state.ManualWorkEpoch = GetBoundTaskCenterClient()?.ServerEpoch;
            }
            SavePurchaseState(state);
        }
        if (_signalRClient is { } client) ObserveOnlineTask(PollArtifactsPurchaseRoomAsync(client), "人工任务结束后接续团购轮候");
    }

    private async Task ReconcilePurchaseSideWorkAsync(ArtifactsPurchaseLocalState state, CancellationToken ct)
    {
        if (state.ManualWorkUtc is not { } issued || Volatile.Read(ref state.ManualWorkInFlight) != 0
            || _commandExecutor is not { } executor || GetBoundTaskCenterClient() is not { ServerEpoch: { } epoch } peer) return;
        if (state.ManualWorkflowTimestamp is { } stamp)
        {
            // 计划表的节点间隙也可能没有 BGI 执行根，不能凭这个间隙接管较新的人工计划。
            if (TaskCenterHost.TryGetPendingManualWorkflow(stamp, out _)) return;
            var run = TaskCenterHost.ListActiveRuns().FirstOrDefault(r => state.ManualWorkflowRunId != null
                ? r.RunId == state.ManualWorkflowRunId : r.StopAuthority?.IntentTimestamp == stamp);
            if (run != null)
            {
                if (state.ManualWorkflowRunId == null && state.ManualWorkUtc == issued)
                {
                    state.ManualWorkflowRunId = run.RunId;
                    SavePurchaseState(state);
                }
                return;
            }
        }
        if (state.ManualWorkEpoch is { } previous && !CoordinatedBatchLoop.SameEpoch(previous, epoch))
        {
            if (CommandExecutor.ProbeOriginalBgiProcess(previous) != false) return;
        }
        else if (state.ManualWorkJob is { Length: > 0 } job)
        {
            var status = await peer.QueryTaskQueueStatusAsync(job, ct);
            if (ArtifactsPurchaseBinding.GroupTerminalKind(status) == null)
            {
                // 队列终态的短缓存可能已过期；只能用原进程中同一作业的退出证明接续。
                if (status?.Status != "not_found") return;
                var (_, registered) = await peer.QueryJobStatusAsync(job, ct);
                if (registered is not { ExecutionExitConfirmed: true } || !BgiJobTerminalPolling.IsTerminal(registered.State)
                    || !Guid.TryParse(job, out var handle) || !Guid.TryParse(registered.JobId, out var recorded)
                    || handle != recorded || !CoordinatedBatchLoop.SameEpoch(epoch, registered.Epoch)) return;
            }
        }
        var boundary = await executor.CaptureExecutionBoundarySnapshotAsync();
        if (!boundary.Known || boundary.Active != null || boundary.SlotOccupied || boundary.ProcessId != epoch.ProcessId
            || boundary.StartTicksUtc != epoch.StartTicksUtc || !CoordinatedBatchLoop.SameEpoch(epoch, peer.ServerEpoch)) return;
        lock (_purchaseOnlineGate)
        {
            if (state.ManualWorkUtc != issued || state.Identity != PurchaseIdentity() || state.Revoked) return;
            state.ClearManualWork();
            SavePurchaseState(state);
        }
        AddLog("[狗粮团购] 人工任务已让出执行位置，继续原轮候");
    }
}
