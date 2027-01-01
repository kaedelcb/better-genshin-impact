using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Helpers;
using System.IO;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private void ObserveOnlineTask(Task task, string operation)
    {
        _ = task.ContinueWith(completed =>
        {
            try
            {
                var error = completed.Exception;
                RuntimeLog.WriteLine($"[联机任务异常] {operation}: {error}");
                AddLog($"[联机任务异常] {operation}未确认：{error?.GetBaseException().Message}");
            }
            catch { /* 最后一道观察边界不得再次产生无人观察的任务异常。 */ }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ConfirmAllReadyAndStartAsync(int generation)
    {
        await OnAllReadyConfirmedInternal(generation);
    }

    /// <summary>[P1b] 策略收尾恰好一次守卫：已完成收尾的最高批次 generation（单调不减，代序号比对）。
    /// 新一轮 AllReady 不重置——重置会让旧轮次的 10s 恢复定时器在新一轮里重跑收尾。</summary>
    private int _teardownDoneGeneration;
    private readonly HashSet<string> _settledHoeingBatchIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _coordinatedTeardownTasks = new(StringComparer.Ordinal);
    private string? _lastHoeingBatchId;
    private string? _lastHoeingStartPhase;
    private string? _lastHoeingStartMessage;
    private readonly Dictionary<string, long> _receivedCoordinatedIntents = new(StringComparer.Ordinal);

    /// <summary>互斥锁：防止两轮 AllReady 并发执行 OnAllReadyConfirmedInternal（patterns §31）。</summary>
    private int _isAllReadyProcessing;

    /// <summary>
    /// [P1b] 策略收尾恰好一次守卫：批次正常末尾 / 批次内 F11 取消分支 / 10s 恢复定时器三个入口互斥，
    /// 同一轮上线锄地（按批次 generation 代序号比对）只执行一次——恢复定时器由 autoHoeingRunning
    /// 边沿触发，与批次末尾收尾可能同时命中，RunSpecified 策略双执行会重复启动指定任务（实机事故）。
    /// 守卫单调不减、新一轮 AllReady 不重置（重置会让旧轮次迟到的恢复定时器在新一轮里重跑收尾）；
    /// generation ≤ 0 的异常批次不进门，保持原行为直接执行。
    /// </summary>
    private async Task ApplyPolicyTeardownOnceAsync(OnlineHoeingBatch batch, string executedDesc, bool userCancelled, string? expectedTicket = null)
    {
        // Per-item falling edges must not consume the whole-batch once guard.
        if (batch.Start != null && !batch.LocalCompletionReady && !batch.CoordinatedSucceeded && !userCancelled) return;
        if (batch.Start == null)
        {
            await ApplyPolicyTeardownCoreAsync(batch, executedDesc, userCancelled, expectedTicket);
            return;
        }
        lock (_batchGate) { if (!ReferenceEquals(_activeBatch, batch)) return; }
        TaskCompletionSource completion;
        var leader = false;
        lock (_teardownGate)
        {
            if (!_coordinatedTeardownTasks.TryGetValue(batch.BatchId, out completion!))
            {
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _coordinatedTeardownTasks[batch.BatchId] = completion;
                leader = true;
                if (_coordinatedTeardownTasks.Count > 256)
                {
                    var retired = _coordinatedTeardownTasks.FirstOrDefault(p => p.Key != batch.BatchId && p.Value.Task.IsCompleted);
                    if (retired.Key != null) _coordinatedTeardownTasks.Remove(retired.Key);
                }
            }
        }
        if (leader)
        {
            try
            {
                await ApplyPolicyTeardownCoreAsync(batch, executedDesc, userCancelled, expectedTicket ?? batch.TakeoverTicket);
                completion.TrySetResult();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
        await completion.Task; // 其他收尾触发者必须等同一操作真正完成，不能仅见“已进入”就认定完成。
    }

    private async Task ApplyPolicyTeardownCoreAsync(OnlineHoeingBatch batch, string executedDesc, bool userCancelled, string? expectedTicket = null)
    {
        if (batch.Start is not null)
        {
            await ApplyCoordinatedPolicyTeardownAsync(batch, executedDesc, expectedTicket);
            return;
        }
        // Online batches are finalized only by the all-member authority, never by a per-task falling edge.
        if (!batch.CoordinatedSucceeded && !userCancelled) return;
        lock (_teardownGate)
        {
            if (batch.Start is null)
            {
                if (batch.Generation > 0 && _teardownDoneGeneration >= batch.Generation) return;
                if (batch.Generation > _teardownDoneGeneration) _teardownDoneGeneration = batch.Generation;
            }
        }
        if (_commandExecutor != null)
        {
            TaskCenterHost? host;
            lock (_taskCenterHostGate) host = _taskCenterHost;
            var managedRunId = host?.OnlineHoeingManagedRun(batch.Generation);
            var policy = batch.Policy ?? SnapshotOnlineHoeingPolicy();
            async Task ApplyPolicyAsync()
            {
                var result = await _commandExecutor.ApplyPolicyTeardownAsync(policy, executedDesc,
                    userCancelled, AddLog, expectedTicket,
                    specifiedStartAdmission: batch.Start != null && host != null ? host.AdmitExternalStartAsync : null,
                    beforeSpecifiedStart: batch.Start == null ? null : async () =>
                    {
                        if (host?.CanOpenOnlineSendAfterBatch != true)
                            throw new InvalidOperationException("原计划接管责任未结清，未启动完成后指定任务");
                        await host.OpenOnlineHoeingSendAsync();
                    });
                if (result.Status != "success")
                    throw new InvalidOperationException("锄地收尾未完成：" + result.Message);
            }
            if (host is not null && managedRunId is not null)
            {
                var planAlreadyStopped = host.Runs.Load(managedRunId)?.StopRequested == true;
                var originalTicket = host.Runs.Load(managedRunId)?.OnlineHoeingHandoff?.Ticket;
                if (userCancelled || planAlreadyStopped || policy.Policy != TaskConflictPolicy.Resume)
                {
                    if (!planAlreadyStopped)
                    {
                        var stop = await host.RequestRunActionAsync(managedRunId, WorkflowRunAction.Stop);
                        if (!stop.Ok)
                        {
                            host.FailPlanResume(managedRunId, "计划表停止登记失败：" + stop.Message);
                            throw new InvalidOperationException("计划表停止未确认：" + stop.Message);
                        }
                    }
                    var stopped = false;
                    for (var check = 0; check < 50; check++)
                    {
                        var state = host.Runs.Load(managedRunId);
                        if (state?.State == WorkflowRunState.Cancelled && state.StopRequested
                            && state.OnlineHoeingHandoff?.ResumeJobId is null)
                        {
                            stopped = true;
                            break;
                        }
                        await Task.Delay(100);
                    }
                    if (!stopped)
                    {
                        host.FailPlanResume(managedRunId, "计划表停止终态未确认，不启动完成后指定任务");
                        throw new InvalidOperationException("计划表停止终态未确认，保留恢复现场待核对");
                    }
                    if (!host.FinalizeStoppedOnlineHandoff(managedRunId))
                    {
                        throw new InvalidOperationException("已停止但接管责任未能结清，保留恢复现场待核对");
                    }
                    if (planAlreadyStopped && !userCancelled && policy.Policy == TaskConflictPolicy.Resume)
                    {
                        var cleared = await _commandExecutor.ExecuteResumeAsync(cancel: true,
                            expectedTicket: expectedTicket ?? originalTicket);
                        if (cleared.Status != "success")
                            throw new InvalidOperationException("手动停止后的接管票据未确认释放：" + cleared.Message);
                    }
                    else
                        await ApplyPolicyAsync();
                }
                else
                {
                    var ticket = host.Runs.Load(managedRunId)?.OnlineHoeingHandoff?.Ticket;
                    if (string.IsNullOrWhiteSpace(ticket))
                    {
                        host.FailPlanResume(managedRunId, "计划恢复缺少已确认的联机接管票据");
                    }
                    else if (host.Runs.Load(managedRunId)?.OnlineHoeingHandoff?.Phase == "gap")
                    {
                        var release = await _commandExecutor.ExecuteResumeAsync(cancel: true, expectedTicket: ticket);
                        if (release.Status != "success"
                            || !await host.FinishOnlineGapAfterReleaseAsync(managedRunId, ticket))
                            host.FailPlanResume(managedRunId, "任务间隙的执行权释放或计划后继恢复未确认");
                        else AddLog("[任务中心] 锄地前处于任务间隙，已按原计划位置继续后续任务");
                    }
                    else
                    {
                        var continuation = await host.PreparePlanResumeAsync(managedRunId, ticket);
                        if (continuation is null)
                            host.FailPlanResume(managedRunId, "原节点让位终态未确认，不能启动计划续跑作业");
                        else
                        {
                            var resumed = await _commandExecutor.ExecutePlanResumeAsync(ticket, continuation, AddLog);
                            if (resumed.Status != "success" || string.IsNullOrWhiteSpace(resumed.JobId)
                                || !host.AcceptPlanResumeJob(managedRunId, ticket, resumed.JobId))
                            {
                                if (resumed.Status == "success" && resumed.JobId is { } unexpectedJob
                                    && _externalClient is { } ext)
                                {
                                    try
                                    {
                                        using var cancelBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                        await ext.CancelOwnedTaskAsync(unexpectedJob, cancelBudget.Token);
                                    }
                                    catch (Exception ex) { AddLog("[任务中心] 迟到恢复作业取消未确认：" + ex.Message); }
                                }
                                host.FailPlanResume(managedRunId, "BGI 恢复作业身份或受理回执未确认：" + resumed.Message);
                            }
                            else AddLog("[任务中心] 已受理原节点恢复；确认其完成后才会继续计划表后续任务");
                        }
                    }
                }
            }
            else
                await ApplyPolicyAsync();
            if (batch.Start != null && host?.CanOpenOnlineSendAfterBatch == false)
                throw new InvalidOperationException("原计划接管或恢复责任仍未确认");
            // 记录实际执行时间：10s 恢复定时器的无批次键直接路径据此跳过 30s 内的迟到边沿
            lock (_teardownGate) { _lastTeardownUtc = DateTime.UtcNow; }
        }
    }

    private async Task ApplyCoordinatedPolicyTeardownAsync(OnlineHoeingBatch batch, string description, string? ticket)
    {
        if (batch.StateContinuationEnabled || batch.Policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "workflow" })
        {
            await ApplyStateContinuationPolicyTeardownAsync(batch, description, ticket);
            return;
        }
        var executor = _commandExecutor ?? throw new InvalidOperationException("本批收尾执行器不可用");
        TaskCenterHost? host;
        lock (_taskCenterHostGate) host = _taskCenterHost;
        var runId = host?.OnlineHoeingManagedRun(batch.Generation);
        var token = batch.Cts.Token;
        var policy = batch.Policy ?? SnapshotOnlineHoeingPolicy();
        batch.ConfigurePolicyCancellation(execution => execution.WorkflowRunId is not null
            ? host?.CancelCompletionWorkflowAsync(execution) ?? Task.FromResult(false)
            : executor.CancelHoeingPolicyExecutionAsync(execution));
        batch.ConfigurePolicyCleanup(async () =>
        {
            await FinishCancelledCoordinatedPolicyAsync(batch, executor, host, runId);
            batch.LocalCleanupConfirmed = true;
            if (batch.RunTask is { } running)
                ObserveOnlineTask(running.ContinueWith(_ => RetryCoordinatedCleanupAsync(batch),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap(),
                    "停止后的批次清理回执");
            return true;
        });
        async Task Accepted(CommandResult result, bool registered)
        {
            if (result.JobId is null || result.TargetProcessId is not { } pid
                || !long.TryParse(result.TargetStartTicksUtc, out var ticks))
            {
                batch.PolicySendUnknown = true;
                return;
            }
            CommandExecutor.ExecutionIdentity? root = null;
            if (!registered)
            {
                var current = await executor.CaptureExecutionIdentityAsync();
                if (current is { } identity && identity.ProcessId == pid && identity.StartTicksUtc == ticks
                    && Guid.TryParse(result.JobId, out var job) && identity.JobId == job) root = identity;
            }
            batch.RecordPolicyExecution(new HoeingPolicyExecution(result.JobId,
                new BgiEpoch { ProcessId = pid, StartTicksUtc = ticks }, registered, root));
        }
        async Task OpenForSpecified()
        {
            token.ThrowIfCancellationRequested();
            if (host?.CanOpenOnlineSendAfterBatch != true)
                throw new InvalidOperationException("原计划接管责任未结清，未启动完成后指定任务");
            await host.OpenOnlineHoeingSendAsync();
            token.ThrowIfCancellationRequested();
        }
        try
        {
        CommandResult? result = null;
        if (runId is null)
        {
            result = await executor.ApplyPolicyTeardownAsync(policy, description, batch.IsCancellationRequested,
                AddLog, ticket, host is null ? null : host.AdmitExternalStartAsync,
                host is null ? null : OpenForSpecified, token, Accepted);
            if (result.Status == "success") batch.PolicyTicketReleased = true;
        }
        else if (batch.IsCancellationRequested || policy.Policy != TaskConflictPolicy.Resume)
        {
            var release = await executor.ExecuteResumeAsync(cancel: true, expectedTicket: ticket);
            if (release.Status != "success") throw new InvalidOperationException("原上下文释放未确认：" + release.Message);
            batch.PolicyTicketReleased = true;
            if (!await host!.SettleFailedOnlineHoeingAsync(batch.Generation, runId, true, "本批结束后停止原计划"))
                throw new InvalidOperationException("原计划停止责任尚未结清");
            if (!batch.IsCancellationRequested && policy.Policy == TaskConflictPolicy.RunSpecified)
                result = await executor.StartSpecifiedAfterReleasedAsync(policy, host.AdmitExternalStartAsync,
                    OpenForSpecified, token, Accepted);
        }
        else
        {
            var handoff = host!.Runs.Load(runId)?.OnlineHoeingHandoff;
            if (handoff?.Ticket is not { } planTicket)
                throw new InvalidOperationException("原计划恢复票据缺失");
            if (handoff.Phase == "gap")
            {
                var release = await executor.ExecuteResumeAsync(cancel: true, expectedTicket: planTicket);
                if (release.Status != "success") throw new InvalidOperationException("原计划空隙执行权释放未确认");
                batch.PolicyTicketReleased = true;
                token.ThrowIfCancellationRequested();
                if (!await host.FinishOnlineGapAfterReleaseAsync(runId, planTicket))
                    throw new InvalidOperationException("原计划空隙接续未确认");
            }
            else
            {
                var continuation = await host.PreparePlanResumeAsync(runId, planTicket, token);
                token.ThrowIfCancellationRequested();
                if (continuation is null) throw new InvalidOperationException("原计划让位终态未确认");
                result = await executor.ExecutePlanResumeAsync(planTicket, continuation, AddLog, token);
                if (result.Status == "success" && result.JobId is not null)
                {
                    batch.PolicyTicketReleased = true;
                    await Accepted(result, true);
                    if (!batch.IsCancellationRequested && !host.AcceptPlanResumeJob(runId, planTicket, result.JobId))
                        throw new InvalidOperationException("恢复作业已受理但原计划关联未确认");
                }
            }
        }
        if (result is { Status: "failed", JobId: null, ErrorCode: null or "result_unknown" }
            && batch.PolicyExecution is null) batch.PolicySendUnknown = true;
        if (batch.IsCancellationRequested)
            return;
        // 完成动作的明确取消不撤销已完成的联机结果；只有原仲裁面已结清责任才结束收尾。
        var specifiedCancellationSettled = policy.Policy == TaskConflictPolicy.RunSpecified
            && result is { IsTerminal: true, ExecutionDisposition: ExecutionDisposition.Cancelled,
                ResponsibilityState: ResponsibilityState.Settled };
        if (specifiedCancellationSettled)
        {
            batch.PolicyTicketReleased = true; // RunSpecified 在提交后续前已确认释放原接管票据。
            batch.CompletionActionWarning = "完成后指定任务已取消";
            AddLog("[任务冲突策略] " + batch.CompletionActionWarning);
        }
        if (result is { Status: not "success" } && !specifiedCancellationSettled)
            throw new InvalidOperationException("本批收尾未完成：" + result.Message);
        if (host?.CanOpenOnlineSendAfterBatch == false) throw new InvalidOperationException("原计划接管责任尚未确认");
        }
        finally { batch.MarkPolicyPhaseFinished(); }
    }

    private async Task FinishCancelledCoordinatedPolicyAsync(OnlineHoeingBatch batch, CommandExecutor executor,
        TaskCenterHost? host, string? runId)
    {
        var physical = true;
        var workflow = batch.Policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "workflow" };
        if (batch.StateContinuationEnabled && !workflow && batch.ExecutionEpoch is { } epoch
            && (batch.PolicySendUnknown || batch.PolicyExecution is { } execution && CoordinatedBatchLoop.SameEpoch(epoch, execution.Epoch))
            && CommandExecutor.ProbeOriginalBgiProcess(epoch) == false)
        {
            // Process exit proves physical release. Keep the original request and its unknown result as recorded.
            physical = await executor.AbandonExitedCoordinatedOwnershipAsync(batch.TakeoverTicket, epoch, CancellationToken.None);
            batch.PolicyTicketReleased = physical;
            if (batch.PolicyTerminalResult is null) batch.CompletionActionWarning ??= "原 BGI 已确认退出，绑定后续的执行结果未取回";
        }
        else
        {
            await ConfirmCancelledPolicyExitAsync(batch, executor, host, workflow);
            if (executor.TakeoverTicketSnapshot is { } held)
            {
                if (held != batch.TakeoverTicket) physical = false;
                else
                {
                    var release = await executor.ExecuteResumeAsync(cancel: true, expectedTicket: held);
                    batch.PolicyTicketReleased = release.Status == "success";
                    physical = batch.PolicyTicketReleased;
                }
            }
            else physical = batch.PolicyTicketReleased || batch.CleanupConfirmed || !batch.TakenOver;
        }
        if (runId is not null)
        {
            if (physical)
                physical = await host!.SettleCancelledOnlinePolicyAsync(batch.Generation, runId);
            else host!.FailPlanResume(runId, "本批停止后的后继任务或票据退出未确认", batch.Generation);
        }
        if (!physical) throw new InvalidOperationException("本批停止后的精确作业或接管责任尚未清理");
        if (batch.StateContinuationEnabled && host is not null)
        {
            if (!host.CanOpenOnlineSendAfterBatch) throw new IOException("本批停止后的原计划责任尚未结清");
            await host.OpenOnlineHoeingSendAsync(priorityRecovery: batch.PriorityRecoveryEnabled);
        }
        batch.Outcome = "cancelled";
        batch.CleanupConfirmed = true;
    }

    private Task OnAllReadyConfirmedInternal(int generation)
    {
        NotifyBatchLoud("联机锄地未启动", "服务端仍使用旧开锄协议，请更新配套服务端；当前任务保持执行。");
        return Task.CompletedTask;
    }

    private sealed class HoeingStartPreparation
    {
        public CommandExecutor? Executor;
        public TaskCenterHost? Host;
        public bool SendGateClosed;
        public OnlineHoeingPreparation? Plan;
    }

    internal TaskConflictPolicySettings SnapshotBatchCompletionPolicy(CoordinatedBatchSnapshot start)
        => start.Source == "manual" && !start.UseCompletionActions
            ? new TaskConflictPolicySettings() : SnapshotOnlineHoeingPolicy();

    // 切房上线要先核对 BGI 才能登记，不能等到全队登记后的准备阶段才补启动。
    private async Task TryStartBgiForRoomRegistrationAsync(CoordinatedBatchSnapshot start, int generation,
        OnlineIntentLifecycle.RoomChainOrigin origin)
    {
        if (origin.Registration is not { AllowBgiRestart: true } registration || origin.RegistrationInFlight
            || _signalRClient is not { IsControlRoomReady: true } client || _commandExecutor is not { } executor
            || _processMonitor is not { } monitor || _externalClient?.State == BgiExternalLinkState.Ready
            || start.Phase != "registering" || start.Source != "online"
            || CommandExecutor.ProbeOriginalBgiProcess(origin.Epoch) != false
            || executor.ProbeCurrentSessionBgiPresence() != false) return;

        // 延迟到达的开始通知可能已被手动停止、重置或新批次取代。
        CoordinatedBatchSnapshot? current;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            current = await client.GetCurrentCoordinatedBatchAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
            or InvalidOperationException or Services.Gateway.GatewayErrorException or System.Text.Json.JsonException)
        {
            AddLog($"[切房上线] 暂无法确认当前开锄批次，等待重试（批次={start.BatchId}）：{ex.Message}");
            return;
        }
        if (current is not { Phase: "registering", Source: "online", CleanupComplete: false }
            || current.BatchId != start.BatchId || current.Generation != start.Generation
            || !current.IntentGenerations.TryGetValue(registration.Uid, out var intent) || intent != generation
            || !current.Members.Any(m => m.Uid == registration.Uid && m.Stage == "pending")) return;

        bool CanStart()
        {
            if (executor.ProbeCurrentSessionBgiPresence() != false) return false;
            lock (_batchGate)
                return !_disposing && IsExecutorMode && ReferenceEquals(client, _signalRClient)
                    && ReferenceEquals(executor, _commandExecutor) && ReferenceEquals(monitor, _processMonitor)
                    && _externalClient?.State != BgiExternalLinkState.Ready && GetAssistantRoomIdentity() is not null
                    && registration.ControlContext == CurrentControlContext() && registration.Uid == _config?.PlayerUid
                    && string.Equals(registration.BgiPath, _config?.BgiPath, StringComparison.OrdinalIgnoreCase)
                    && ReferenceEquals(origin, _intentLifecycle.GetRoomChainOrigin(generation))
                    && _intentLifecycle.ArmedOnlineGeneration == generation && !_bgiRoomSwitchPreempting
                    && Volatile.Read(ref _ordinaryStopInProgress) == 0 && Volatile.Read(ref _resetRoomRefreshRunning) == 0
                    && _localResetGate.CurrentCount != 0 && _activeBatch is null
                    && start.Generation > ReadCoordinatedResetFence() && !_settledHoeingBatchIds.Contains(start.BatchId);
        }

        if (!_bgiEnsureGate.Wait(0)) return;
        try
        {
            if (monitor.TryStartForOnlineRegistration(registration.BgiPath, CanStart) is { } started)
                AddLog($"[切房上线] 原 BGI 已退出，{(started ? "已请求启动 BGI，等待连接后继续登记" : "启动 BGI 失败，保留登记等待重试")}（批次={start.BatchId}，上线代次={generation}）");
        }
        finally { _bgiEnsureGate.Release(); }
    }

    private async Task OnCoordinatedBatchStartAsync(CoordinatedBatchSnapshot start)
    {
        // The validated server start is a new admission, not a child of the
        // driver that happened to create the SignalR receive loop.
        using var requestAuthority = TaskCenterDriveAuthority.EnterHostMaintenance();
        if (!TryEnterConfigTransferOperation("coordinated_start", out var transferOperation))
        {
            AddLog(ConfigTransferBlockedMessage); return;
        }
        using var configTransferOperation = transferOperation;
        var uid = _config?.PlayerUid;
        if (string.IsNullOrWhiteSpace(uid) || !start.ParticipantUids.Contains(uid, StringComparer.Ordinal)) return;
        if (!IsExecutorMode || start.Protocol != "hoeing.start.v2") return;
        var controlContext = CurrentControlContext();
        OnlineHoeingBatch? previous;
        long firstReceipt;
        lock (_batchGate)
        {
            if (_activeBatch is { IsAlive: true } existing && existing.BatchId == start.BatchId
                || _settledHoeingBatchIds.Contains(start.BatchId)) return;
            previous = _activeBatch;
            if (!_receivedCoordinatedIntents.TryGetValue(start.BatchId, out firstReceipt))
            {
                firstReceipt = System.Diagnostics.Stopwatch.GetTimestamp();
                _receivedCoordinatedIntents[start.BatchId] = firstReceipt;
                if (_receivedCoordinatedIntents.Count > 256)
                    _receivedCoordinatedIntents.Remove(_receivedCoordinatedIntents.First().Key);
            }
        }
        // A start notification can be delayed across a reconnect. Recover only the current
        // server batch, not an old registration with freshly sampled stop authority.
        if (start.PriorityRecovery)
        {
            if (_signalRClient is not { IsControlRoomReady: true } client) return;
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var current = await client.GetCurrentCoordinatedBatchAsync(budget.Token);
                if (!ReferenceEquals(client, _signalRClient) || !client.IsControlRoomReady
                    || current is null || current.BatchId != start.BatchId || current.Generation != start.Generation
                    || current.Members.Any(m => m.Uid == uid && m.Stage == "cleaned")) return;
                start = current;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
                or Services.Gateway.GatewayErrorException or InvalidOperationException or System.Text.Json.JsonException)
            {
                AddLog("[联机恢复] 原批次状态暂未取回，等待当前连接补查：" + ex.Message);
                return;
            }
        }
        // A new server batch can arrive before the cleaned RPC from the old
        // one has returned locally. Finish that exact receipt first, not a new
        // preparation_failed report for an already admissible successor.
        if (previous is { IsAlive: true } && previous.BatchId != start.BatchId
            && previous.Generation < start.Generation && previous.ControlContext == controlContext
            && (previous.LocalExecutionReleased || previous.LocalCleanupConfirmed))
            await RetryCoordinatedCleanupAsync(previous);
        if (controlContext != CurrentControlContext()) return;
        // The room may release an offline member's *wait* so peers remain usable. That
        // is not evidence the offline member finished its bound completion. It can still
        // reconcile the original checkpoint if this exact batch remains the current one.
        var releasedLocalWait = start.PriorityRecovery && start.Phase == "completed"
            && start.Members.Any(m => m.Uid == uid && m.Stage != "cleaned" && m.Result is "succeeded" or "local_tasks_failed");
        bool newRoomAdmission;
        lock (_batchGate)
        {
            newRoomAdmission = start.Generation > ReadCoordinatedResetFence() && !_settledHoeingBatchIds.Contains(start.BatchId)
                && (!start.CleanupComplete || releasedLocalWait) && _activeBatch is not { IsAlive: true };
            if (newRoomAdmission && start.Phase == "registering" && start.Members.Any(m => m.Uid == uid && m.Stage == "pending"))
            {
                // The online report can form its own target batch before the server sends its reply.
                var origin = start.Source == "online" && start.IntentGenerations.TryGetValue(uid, out var generation)
                    ? GetRoomOrchestrationOnlineOrigin(generation)?.IntentId : null;
                CancelRoomOrchestrationPending("新的联机批次正在受理", revokeOnline: false, revokeBatch: false,
                    acceptedDirectOnlineIntent: origin);
            }
        }
        // Replayed start events of an already active batch never cancel that batch's suspended tasks.
        // A genuine new admission waits only for the bounded successor handoff, not the full run.
        if (newRoomAdmission)
        {
            if (!await _roomOrchestrationSubmitGate.WaitAsync(TimeSpan.FromSeconds(50)))
            {
                if (controlContext == CurrentControlContext())
                {
                    if (start.StateContinuation || start.PriorityRecovery)
                        AddLog("[联机恢复] 原独立后继受理状态暂未确认，保留本批登记等待");
                    else await RejectCoordinatedStartAsync(start, uid, "原独立后继受理状态暂未确认，本次接管未执行");
                }
                return;
            }
            _roomOrchestrationSubmitGate.Release();
        }
        if (newRoomAdmission && controlContext != CurrentControlContext()) return;
        if (newRoomAdmission && !RoomSwitchBlocksRoomOperations)
        using (var queuedSuccessorBudget = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            bool successorReady;
            try { successorReady = await ResolveQueuedRoomOrchestrationBeforeBatchAsync(queuedSuccessorBudget.Token); }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
            { successorReady = false; }
            if (!successorReady)
            {
                if (controlContext == CurrentControlContext())
                {
                    if (start.StateContinuation || start.PriorityRecovery)
                        AddLog("[联机恢复] 旧编排后继仍在排队或身份待核对，保留本批登记等待");
                    else await RejectCoordinatedStartAsync(start, uid, "旧编排后继仍在排队或身份待核对，未开始新的联机接管");
                }
                return;
            }
        }
        // resetCleaned can reach the server just before the local finally releases this gate.
        // Queue that start at the boundary instead of aborting the whole team as preparation_failed.
        if (!await _localResetGate.WaitAsync(TimeSpan.FromSeconds(90)))
        {
            if (start.StateContinuation || start.PriorityRecovery)
                AddLog("[联机恢复] 本机状态重置仍未完成，保留本批登记等待核对新停止指令");
            else await RejectCoordinatedStartAsync(start, uid, "本机状态重置仍未完成，未开始另一批次");
            return;
        }
        _localResetGate.Release();
        if (controlContext != CurrentControlContext()) return;
        var recoveryStore = new CoordinatedRecoveryStore(System.IO.Path.Combine(AssistantDataDirectory.Root,
            "coordinated-recovery", AssistantInstanceScope.CurrentSuffix), ControlSettingsIdentity(_config, RoomCode),
            message =>
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher is { HasShutdownStarted: false }) dispatcher.BeginInvoke(() => AddLog(message));
            });
        var recovered = start.PriorityRecovery ? recoveryStore.Load(start, uid) : null;
        if (start.PriorityRecovery
            && _externalClient is { State: BgiExternalLinkState.Ready } recoveryPeer
            && recoveryPeer.HasCapability("task.coordinatedRecoverySnapshot.v1"))
        {
            try
            {
                var response = await recoveryPeer.SendCommandAsync(BgiExternalClient.ExternalOperations.TaskStatus,
                    new { recoveryBatchId = start.BatchId, recoveryControlIdentity = ControlSettingsIdentity(_config, RoomCode) },
                    TimeSpan.FromSeconds(5));
                if (response is { Success: true, Data: not null }
                    && recoveryStore.ReadSurvivingPeer(response.Data, start, uid) is { } remote
                    && (recovered is null || remote.Revision > recovered.Revision)) recovered = remote;
            }
            catch (Exception ex) { AddLog("[联机恢复] 原 BGI 快照暂不可读，保留原安排：" + ex.Message); }
        }
        if (recovered is null && start.Source == "online" && start.Phase == "registering"
            && start.Members.Any(m => m.Uid == uid && m.Stage == "pending")
            && !await PrepareOrdinaryPendingForBatchAsync(start, uid)) return;
        OnlineHoeingBatch? batch = null;
        string? rejected = null;
        var recoveryPending = false;
        // A successor's online report can race a later F11 or cancellation after the server
        // formed a batch. Recheck only that exact new-origin generation before initial admission;
        // already-owned/recovered batches keep their original lifecycle and stop path.
        bool verifyRoomOrchestrationOnline;
        lock (_batchGate) verifyRoomOrchestrationOnline = _activeBatch is null && recovered is null
            && start.Source != "manual" && controlContext == CurrentControlContext()
            && start.Generation > ReadCoordinatedResetFence() && !start.CleanupComplete;
        OnlineIntentLifecycle.RoomChainOrigin? incomingRoomChain = null;
        BgiEpoch? continuedEpoch = null;
        long? continuedStopVersion = null;
        var freshRoomChain = false;
        OnlineIntentLifecycle.OrchestrationOrigin? incomingOrigin = null;
        RoomOrchestrationExecutionRecord? incomingAuthority = null;
        if (verifyRoomOrchestrationOnline && start.IntentGenerations.TryGetValue(uid, out var onlineGeneration))
        {
            // A lost registration reply does not grant fresh authority after F11 or a BGI/room change.
            incomingRoomChain = _intentLifecycle.GetRoomChainOrigin(onlineGeneration);
            if (incomingRoomChain is { } fence && !await VerifyRoomChainOnlineFenceAsync(onlineGeneration, fence))
            {
                var continuation = await CheckRoomOnlineContinuationAsync(onlineGeneration, fence);
                if (continuation.Pending)
                {
                    await TryStartBgiForRoomRegistrationAsync(start, onlineGeneration, fence);
                    return; // 启动不等于就绪。重连或重播时仍须核验新进程身份和停止版本。
                }
                continuedEpoch = continuation.Epoch;
                continuedStopVersion = continuation.StopVersion;
                freshRoomChain = continuation.Fresh;
                if (continuedEpoch is null && !freshRoomChain)
                {
                    // A replay may have admitted this batch while this callback awaited IPC.
                    lock (_batchGate)
                        if (_activeBatch is { IsAlive: true } || _settledHoeingBatchIds.Contains(start.BatchId)) return;
                    if (controlContext == CurrentControlContext())
                    {
                        _intentLifecycle.RevokeArmedIntent(onlineGeneration, "原切房上线停止授权已变化", expectedRoomChain: fence);
                        await RejectCoordinatedStartAsync(start, uid, "原切房上线的连接或停止授权已变化");
                    }
                    return;
                }
            }
            incomingOrigin = GetRoomOrchestrationOnlineOrigin(onlineGeneration);
            if (incomingOrigin is not null)
            {
                var verified = await VerifyRoomOrchestrationOnlineReportAsync(onlineGeneration, incomingOrigin.IntentId);
                incomingAuthority = ReadRoomOrchestrationExecution(incomingOrigin.IntentId);
                if (!verified || incomingAuthority is not { OnlineRevoked: false } || incomingAuthority.OnlineGeneration != onlineGeneration
                    || GetRoomOrchestrationOnlineOrigin(onlineGeneration) != incomingOrigin)
                {
                    if (controlContext == CurrentControlContext())
                        await RejectCoordinatedStartAsync(start, uid, "编排上线的原房间或停止授权已撤销，未接管本机任务");
                    return;
                }
            }
        }
        lock (_batchGate)
        {
            if (controlContext != CurrentControlContext() || RoomSwitchBlocksRoomOperations || start.Generation <= ReadCoordinatedResetFence()
                || _settledHoeingBatchIds.Contains(start.BatchId) || start.CleanupComplete && !releasedLocalWait) return;
            if (_activeBatch is { IsAlive: true } active)
            {
                if (active.BatchId == start.BatchId) return;
                // The server can admit the manual successor before our old registration loop unwinds.
                // Keep the new registration pending for the existing status-report replay.
                if (start.Source == "manual" && start.QuickCommandKey.Length == 0
                    && active.Start?.Source == "online" && active.Generation < start.Generation
                    && active.ControlContext == controlContext && !active.Prepared && !active.TakenOver) return;
                if (start.PriorityRecovery) return; // 当前成员仍有执行/清理责任，保留同一服务端请求等回执。
                rejected = "本机已有联机批次正在准备、执行或清理，未中断现有任务";
            }
            else if (incomingRoomChain?.TailStopGeneration is { } tailStop && tailStop != Volatile.Read(ref _tailSwitchStopGeneration))
                rejected = "用户已取消末步切房上线，未开始本批";
            else if (_bgiRoomSwitchPreempting && recovered is null)
                rejected = "BGI 正在切换房间，未在旧房间开始新批次";
            else if (_localResetGate.CurrentCount == 0 || _ordinaryStopInProgress > 0)
            {
                if (start.StateContinuation || start.PriorityRecovery) return;
                rejected = "本机停止或状态重置请求尚未完成，未开始另一批次";
            }
            else if (recovered is null && (start.Phase != "registering"
                || start.Members.Any(m => m.Uid == uid && m.Stage != "pending")
                || start.PriorityRecovery && recoveryStore.HasCheckpoint(start.BatchId)))
            {
                // 重启后没有原成员token，不能把旧作业冒认为新执行；显式重置按resetId结清。
                recoveryPending = true;
            }
            else
            {
                try
                {
                    var frozen = recovered?.Policy ?? SnapshotBatchCompletionPolicy(start);
                    if (!(start.Source == "manual" && !start.UseCompletionActions)
                        && !start.MatchesRoomSwitchCompletion(uid, frozen))
                        throw new InvalidOperationException("完成后切房动作与本批确认内容不一致，请重新确认后开始");
                    if (recovered is null && frozen.RoomSwitch is not null
                        && (_config is not { } localConfig || CompletionPolicyFields.ValidateRoomSwitch(
                            localConfig, localConfig.ActiveRoomProfileId, frozen) is not null))
                        throw new InvalidOperationException("完成后切房的源、目标或指定任务已失效，请重新选择并确认");
                    var candidate = recovered is null
                        ? new OnlineHoeingBatch(start, uid, frozen)
                        : OnlineHoeingBatch.Restore(recovered);
                    if (recovered is null)
                    {
                        var ordinary = start.Source == "online" && start.IntentGenerations.TryGetValue(uid, out var online)
                            ? _intentLifecycle.ReadOrdinaryPending(online)?.Origin : null;
                        var originalIntent = incomingAuthority?.OnlineIntentTimestamp ?? incomingAuthority?.IntentTimestamp
                            ?? ordinary?.IntentTimestamp
                            ?? (start.Source == "manual"
                                ? _lastCoordinatedBeginIntent is { } requested && requested.RequestId == start.RequestId
                                    ? requested.Timestamp : (long?)null
                                : start.IntentGenerations.TryGetValue(uid, out var armed)
                                    ? _intentLifecycle.ReadArmedIntentTimestamp(armed) : null);
                        candidate.FreezeCompletionIntentTimestamp(originalIntent ?? (ordinary is null ? firstReceipt : 0),
                            incomingAuthority?.PurchaseClockOriginUtc ?? ordinary?.ClockOriginUtc);
                        // 切房接续由下方统一冻结已核验的进程和停止版本，不能先冻结旧进程的版本。
                        if (incomingRoomChain is null && ordinary?.Epoch is { } originalEpoch && ordinary.StopVersion is { } originalStop)
                        {
                            candidate.ExecutionEpoch = originalEpoch;
                            candidate.StateContinuationStopVersion = originalStop;
                        }
                    }
                    if (recovered is null && incomingAuthority is not null)
                        candidate.FreezeIncomingRoomOrchestrationAuthority(incomingAuthority.IntentId, incomingAuthority.Epoch, incomingAuthority.StopVersion);
                    // 原登记核对不上时不冻结旧进程身份/停止版本，准备阶段按当前 BGI 重新读取（同手动开锄）。
                    if (recovered is null && incomingRoomChain is not null && !freshRoomChain)
                    {
                        candidate.ExecutionEpoch = continuedEpoch ?? incomingRoomChain.Epoch;
                        candidate.StateContinuationStopVersion = continuedStopVersion ?? incomingRoomChain.StopVersion;
                    }
                    candidate.FreezeControlContext(CurrentControlContext());
                    candidate.PersistRecovery = () =>
                    {
                        TaskCenterHost? snapshotHost;
                        lock (_taskCenterHostGate) snapshotHost = _taskCenterHost;
                        snapshotHost?.CapturePriorityPlanRecovery(candidate);
                        try
                        {
                            if (_externalClient is { } peer)
                                peer.CoordinatedRecoveryCheckpointJson = recoveryStore.CaptureForPeer(candidate);
                        }
                        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("[联机恢复] 辅助快照待补：" + ex.Message); }
                        recoveryStore.Save(candidate);
                    };
                    batch = candidate;
                    _activeBatch = batch; // 从这里起Preparing也是busy，而不是等待RunTask出现。
                    _lastCoordinatedAdmissionGeneration = _lastCoordinatedAdmissionContext == controlContext
                        ? Math.Max(_lastCoordinatedAdmissionGeneration, start.Generation) : start.Generation;
                    _lastCoordinatedAdmissionContext = controlContext;
                }
                catch (Exception ex) { rejected = ex.Message; }
            }
        }
        if (recoveryPending)
        {
            AddLog("[联机恢复] 原批次身份暂不可读，等待原 BGI 或记录恢复后自动接回；不会另起一份任务。");
            return;
        }
        if (rejected != null)
        {
            await RejectCoordinatedStartAsync(start, uid, rejected);
            return;
        }
        if (batch == null) return;
        try
        {
            if (!batch.RestoredFromRecovery)
                CancelRoomOrchestrationPending("新的联机批次已受理", revokeOnline: false, revokeBatch: false);
            RegisterRoomOrchestrationBatch(batch);
        }
        catch (Exception ex) when (!batch.RestoredFromRecovery)
        {
            RejectUnstartedCoordinatedBatch(batch, ex);
            batch.RunTask = Task.CompletedTask;
            await RetryCoordinatedCleanupAsync(batch);
            return;
        }
        var expectedIntent = start.IntentGenerations.TryGetValue(uid, out var ownIntent) ? (int?)ownIntent : null;
        // Handoff from the persistent armed intent to the accepted batch. Save this
        // exact token/epoch/intent before the lifecycle consumes the former record.
        if (!batch.RestoredFromRecovery) batch.PersistRecovery?.Invoke();
        if (!batch.RestoredFromRecovery && batch.IsCancellationRequested
            || !_intentLifecycle.TryBeginCoordinatedBatch(incomingRoomChain, start.BatchId,
                start.Generation, start.Source == "manual", expectedIntent, resuming: batch.RestoredFromRecovery,
                expectedOrchestrationIntentId: incomingOrigin?.IntentId, expectedOrchestrationContext: incomingOrigin?.ControlContext))
        {
            batch.Cancel(); // The saved handoff is not authorized after its original online intent is withdrawn.
            if (batch.RestoredFromRecovery)
            {
                // Restored work may have an original accepted job/ticket; clean only
                // that exact responsibility instead of using a never-started rejection.
                batch.RunTask = RunAcceptedHoeingBatchAsync(batch);
                ObserveOnlineTask(batch.RunTask, "原联机请求撤回后的清理");
                return;
            }
            // 尚未进行任何业务发送。保留原 token 的失败/清理回执补报责任，
            // 不能因为服务端拒绝回执丢失而把本地记录提前标成已结清。
            RejectUnstartedCoordinatedBatch(batch, new InvalidOperationException("本机上线意图已改变或已取消，本次开始未接受"));
            batch.Outcome = "cancelled";
            batch.RunTask = Task.CompletedTask;
            await RetryCoordinatedCleanupAsync(batch);
            return;
        }
        bool cancelRecoveredForSwitch;
        lock (_batchGate) cancelRecoveredForSwitch = _bgiRoomSwitchPreempting && batch.RestoredFromRecovery;
        if (cancelRecoveredForSwitch) batch.Cancel();
        else if (!batch.IsCancellationRequested) batch.RecoveryStopSignal?.AllowRelaunch();
        batch.RunTask = RunAcceptedHoeingBatchAsync(batch);
        ObserveOnlineTask(batch.RunTask, "统一联机批次");
        if (batch.RejectedBeforeExecution)
            await RetryCoordinatedCleanupAsync(batch);
    }

    private void OnCoordinatedBatchState(CoordinatedBatchSnapshot state)
    {
        OnlineHoeingBatch? batch;
        var uid = _config?.PlayerUid;
        var supersededIntent = state is { Phase: "aborted", Source: "online", CleanupComplete: true, Reason: "manual_start_superseded" }
            && uid is not null ? state.IntentGenerations.GetValueOrDefault(uid) : 0;
        lock (_batchGate)
        {
            batch = _activeBatch;
            if (supersededIntent > 0)
            {
                // The terminal event can precede completion of the old start callback.
                _settledHoeingBatchIds.Add(state.BatchId);
                if (_settledHoeingBatchIds.Count > 256) _settledHoeingBatchIds.Remove(_settledHoeingBatchIds.First());
            }
        }
        if (supersededIntent > 0)
            _intentLifecycle.RevokeArmedIntent(supersededIntent, state.Reason);
        if (batch?.BatchId != state.BatchId || batch.Generation != state.Generation
            || batch.ControlContext != CurrentControlContext()) return;
        batch.ObserveRoomCompletionAuthority(state);
        if (batch.LocalExecutionReleased && _localResetGate.CurrentCount > 0)
        {
            ObserveOnlineTask(RetryCoordinatedCleanupAsync(batch), "已释放批次清理回执补报");
            return;
        }
        if (supersededIntent > 0 || batch.StateContinuationEnabled && state.Phase == "aborted" && OnlineHoeingBatch.IsExplicitStopReason(state.Reason))
        {
            if (supersededIntent > 0) batch.FailureReason = state.Reason;
            if (state.Reason == "manual_reset")
                ObserveOnlineTask(batch.CancelForManualResetAsync(), "服务端人工重置取消");
            else batch.Cancel();
            return;
        }
        if (batch.RunTask?.IsCompleted == true && _localResetGate.CurrentCount > 0)
        {
            ObserveOnlineTask(RetryCoordinatedCleanupAsync(batch), "联机清理回执补报");
            return;
        }
        if (state.Phase == "aborted" && !batch.IsCancellationRequested && !batch.StateContinuationEnabled
            && (batch.LocalTasksFailed || batch.CurrentBindingSucceeded && !batch.LocalCompletionReady
                && state.Reason.StartsWith("local_tasks_failed:", StringComparison.Ordinal)))
        {
            batch.TeamFailureReason = state.Reason;
            if (!batch.LocalTasksFailed)
            {
                batch.PendingBindingsSkipped = true;
                batch.Outcome = "partial_completed";
                batch.Message = "当前绑定已完成；因成员普通任务失败，后续绑定未启动";
            }
            UpdateHoeingBatchStatus(batch, "cleaning", batch.LocalTasksFailed
                ? "联机锄地已完成，本机普通任务失败；仅清理本端，不中断队友" : batch.Message);
            return; // The loop consumes the authoritative result; this notification does not cancel completed local work.
        }
        if (state.Phase == "aborted" && batch.PreserveLocalSuccess(state.Reason))
        {
            batch.TeamFailureReason = state.Reason;
            UpdateHoeingBatchStatus(batch, batch.LocalExecutionReleased ? "localCompleted" : "cleaning",
                batch.LocalExecutionReleased ? "本端已完成；队友异常不影响本机当前任务" : "本端已完成，正在结清本机收尾；队友异常不撤销本端结果");
            return;
        }
        if (state.Phase == "aborted")
        {
            batch.FailureReason = state.Reason;
            batch.Outcome = state.Reason.Contains("cancel", StringComparison.Ordinal) || state.Reason is "manual_reset" or "user_stop_all"
                ? "cancelled" : state.Reason.Contains("unknown", StringComparison.Ordinal) ? "unknown" : "failed";
            UpdateHoeingBatchStatus(batch, "stopping", "全队批次已中止：" + state.Reason);
            batch.Cancel(userInitiated: false);
        }
    }

    private async Task RejectCoordinatedStartAsync(CoordinatedBatchSnapshot start, string uid, string reason)
    {
        AddLog($"[联机开始] 本机未接受本次开锄：{HoeingLogText.Reason(reason)}（批次={start.BatchId}，阶段={HoeingLogText.Phase(start.Phase)}）");
        if (_signalRClient == null || !start.Bindings.TryGetValue(uid, out var items)) return;
        var token = Guid.NewGuid().ToString("N");
        var layout = string.Join(",", items.Select(i => i.Type));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var state = await _signalRClient.UpdateCoordinatedBatchAsync(start.Generation, token, start.BatchId,
                layout, 0, 0, "preparation_failed", timeout.Token, "registered", reason);
            if (state.Phase == "aborted")
                await _signalRClient.UpdateCoordinatedBatchAsync(start.Generation, token, start.BatchId,
                    layout, state.Index, state.Attempt, "", timeout.Token, "cleaned");
        }
        catch (Exception ex) { AddLog($"[联机开始] 本机已拒绝开锄；向服务器报告拒绝或清理结果时未获确认。批次={start.BatchId}：{ex.Message}"); }
    }

    private void UpdateHoeingBatchStatus(OnlineHoeingBatch batch, string phase, string message)
    {
        RecordRoomOrchestrationPhase(batch, phase, message);
        if (!batch.IsAlive || batch.Phase == phase && batch.Message == message) return;
        batch.Phase = phase;
        batch.Message = message;
        AddLog($"[联机开始] {HoeingLogText.Phase(phase)}：{HoeingLogText.Message(message, diagnostic: true)}（批次={batch.BatchId}）");
        ObserveOnlineTask(ReportStatusAsync(), "联机批次状态上报");
    }

    internal bool HasRecoverableCoordinatedBatch
    {
        get
        {
            lock (_batchGate) return _activeBatch is { IsAlive: true, PriorityRecoveryEnabled: true,
                ExplicitStopRequested: false, IsCancellationRequested: false } current
                && current.RecoveryStopSignal?.IsStopped != true;
        }
    }

    internal void PreserveCoordinatedIntentOnAssistantExit()
    {
        OnlineHoeingBatch? batch;
        lock (_batchGate) batch = _activeBatch;
        batch?.RecoveryStopSignal?.SuppressRelaunch();
        batch?.PersistRecovery?.Invoke();
    }

    private async Task RunAcceptedHoeingBatchAsync(OnlineHoeingBatch batch)
    {
        // Bind the exact generation before the first preparation or business send.
        // An exception here must not leave an empty accepted batch owning BGI.
        IDisposable? executionAuthority = null;
        try
        {
            if (IsExecutorMode)
            {
                executionAuthority = TaskCenterHost.EnterExecutionAuthorityScope();
            }
            // Capture first, then recheck the exact admission. If reset began
            // before capture, a retired batch cannot use the successor scope;
            // if it begins afterwards, the captured generation is revoked.
            lock (_batchGate)
            {
                if (!ReferenceEquals(_activeBatch, batch) || !batch.IsAlive)
                {
                    executionAuthority?.Dispose();
                    return;
                }
                if (_localResetGate.CurrentCount == 0 || batch.Generation <= ReadCoordinatedResetFence())
                    throw new RunRecordConflictException("本批受理期间已发生状态重置，未开始准备");
                batch.DriveAuthority = TaskCenterDriveAuthority.Current;
            }
            batch.PersistRecovery?.Invoke();
            UpdateHoeingBatchStatus(batch, "preparing", batch.RestoredFromRecovery
                ? "已接回原联机批次，正在核对原任务" : "正在准备联机锄地");
        }
        catch (Exception ex)
        {
            executionAuthority?.Dispose();
            // A restored batch may already own a submitted job; it cannot use
            // the no-send proof available for a brand-new admission.
            if (batch.RestoredFromRecovery) throw;
            RejectUnstartedCoordinatedBatch(batch, ex);
            return;
        }
        // Keep the captured authority through all child work and finalization.
        using (executionAuthority)
            await RunAcceptedHoeingBatchCoreAsync(batch);
    }

    private void RejectUnstartedCoordinatedBatch(OnlineHoeingBatch batch, Exception error)
    {
        lock (_batchGate)
        {
            if (!ReferenceEquals(_activeBatch, batch) || !batch.IsAlive) return;
            batch.RejectedBeforeExecution = true;
            batch.EndControlExecution();
            batch.Outcome = "failed";
            batch.FailureReason = error.Message;
            batch.Message = "本批准备前失败，未发送任务：" + error.Message;
            batch.Phase = "failed";
            batch.CleanupConfirmed = true;
            batch.LocalCleanupConfirmed = true;
        }
        try
        {
            batch.RecoveryStopSignal?.Stop();
            batch.PersistRecovery?.Invoke();
        }
        catch (Exception ex) { AddLog("[联机开始] 未发送的失败批次记录待补：" + ex.Message); }
        AddLog("[联机开始] " + batch.Message);
    }

    private async Task RunAcceptedHoeingBatchCoreAsync(OnlineHoeingBatch batch)
    {
        var preparation = new HoeingStartPreparation();
        if (_commandExecutor is { } recoveryExecutor && batch.PriorityRecoveryEnabled)
            recoveryExecutor.CoordinatedTakeoverAllocated = (ticket, epoch) =>
            {
                batch.TakeoverTicket = ticket;
                batch.CompletionRecoveryReservationAcquired = false;
                if (batch.NativeResumeRetryPending || batch.ProcessRecoveryPreviousEpoch is not null)
                    batch.PolicyTicketReleased = false;
                batch.ExecutionEpoch ??= epoch;
                batch.PersistRecovery?.Invoke();
            };
        try
        {
            if (batch.RestoredFromRecovery && batch.LocalExecutionReleased)
            {
                // 已确认的本机完成动作不因重启再受理，服务端清理回执独立补报。
                batch.CleanupConfirmed = true;
                batch.LocalCleanupConfirmed = true;
                batch.Message = "本端已结束，核对原批次的全队终态及清理回执";
                return;
            }
            if (batch.RestoredFromRecovery)
            {
                preparation.Executor = _commandExecutor;
                preparation.Host = IsExecutorMode ? TaskCenterHost : null;
                if (batch.LocalCompletionReady || batch.PolicyStartAttempted || batch.PolicySendUnknown || batch.PolicyExecution is not null)
                {
                    // A stopped checkpoint can leave the loop before its completion worker is ever entered.
                    ConfigureStateContinuationStop(batch, preparation.Executor, preparation.Host,
                        () => batch.ManagedRunId ?? preparation.Host?.OnlineHoeingManagedRun(batch.Generation));
                }
                else if (preparation.Executor is { } restoredExecutor)
                    batch.ConfigurePolicyCancellation(execution => execution.WorkflowRunId is not null
                        ? preparation.Host?.CancelCompletionWorkflowAsync(execution) ?? Task.FromResult(false)
                        : restoredExecutor.CancelHoeingPolicyExecutionAsync(execution));
                if (preparation.Host is not null && !batch.LocalExecutionReleased)
                {
                    await preparation.Host.CloseOnlineHoeingSendAsync(priority: true);
                    preparation.SendGateClosed = true;
                }
                if (batch.IsCancellationRequested && batch.LocalCompletionReady && batch.HasPolicyCleanup && !batch.LocalExecutionReleased)
                {
                    preparation.Executor?.RestoreCoordinatedTakeover(batch);
                    batch.Message = "原批次已停止，按原身份核对绑定后续退出";
                    return; // The finally block reconciles this stop before it can report cleaned.
                }
            }
            await RunCoordinatedBatchAsync(batch,
                ct => PrepareCoordinatedStartAsync(batch, preparation, ct),
                ct => TakeOverForCoordinatedStartAsync(batch, preparation, ct));
            if (batch.LocalCompletionReady && !batch.IsCancellationRequested)
            {
                batch.Outcome = batch.CompletionOutcome;
                batch.CleanupConfirmed |= batch.LocalExecutionReleased;
                batch.Message = batch.CompletionActionWarning is { } warning
                    ? "本端联机锄地已完成；" + warning
                    : batch.LocalExecutionReleased
                    ? batch.CoordinatedSucceeded ? "联机锄地和后续任务全部完成。" : "本端联机锄地已完成，队友结果单独记录"
                    : "本端联机锄地已完成，本机收尾仍待确认：" + batch.FailureReason;
            }
            else
            {
                if (preparation.Plan?.ManagedRunId is { } failedRun)
                    batch.CleanupConfirmed = await preparation.Host!.SettleFailedOnlineHoeingAsync(
                        batch.Generation, failedRun, batch.CleanupConfirmed,
                        "联机批次未完整完成：" + batch.FailureReason);
                batch.Message = batch.Outcome switch
                {
                    "cancelled" => "联机锄地已取消，正在确认清理",
                    "failed" => batch.LocalTasksFailed
                        ? "联机锄地已完成，本机普通任务失败：" + batch.FailureReason
                        : "联机锄地失败：" + batch.FailureReason,
                    "partial_completed" => "当前绑定已完成；因成员普通任务失败，后续绑定未启动",
                    _ => "联机锄地结果未确认：" + batch.FailureReason,
                };
            }
        }
        catch (Exception ex)
        {
            batch.CleanupConfirmed = batch.LocalExecutionReleased;
            batch.Outcome = batch.IsCancellationRequested ? "cancelled" : batch.LocalCompletionReady ? batch.CompletionOutcome : "failed";
            batch.FailureReason ??= ex.Message;
            if (batch.IsCancellationRequested && batch.HasPolicyCleanup)
                batch.CleanupConfirmed = await batch.WaitCancelledPolicyCleanupAsync();
            else if (!batch.LocalCompletionReady && preparation.Plan?.ManagedRunId is { } failedRun)
                preparation.Host!.FailPlanResume(failedRun, "全队锄地未完整完成：" + ex.Message);
            batch.Message = batch.LocalCompletionReady && !batch.IsCancellationRequested
                ? "本端锄地已完成，收尾仍待确认：" + ex.Message
                : batch.IsCancellationRequested ? "联机锄地已中止：" + ex.Message : "联机锄地失败：" + ex.Message;
            AddLog($"[联机开始] {HoeingLogText.Message(batch.Message, diagnostic: true)}（批次={batch.BatchId}）");
        }
        finally
        {
            if (batch.IsAlive)
            {
                if (batch.RestoredFromRecovery && batch.IsCancellationRequested && batch.PolicyExecution is not null)
                    batch.CleanupConfirmed &= await batch.WaitPolicyCancellationAsync();
                if (batch.IsCancellationRequested && batch.HasPolicyCleanup)
                    batch.CleanupConfirmed = await batch.WaitCancelledPolicyCleanupAsync();
                if (!batch.LocalExecutionReleased && preparation.SendGateClosed && preparation.Host?.CanOpenOnlineSendAfterBatch != true)
                    batch.CleanupConfirmed = false;
                if (!batch.LocalExecutionReleased && preparation.SendGateClosed && preparation.Host?.CanOpenOnlineSendAfterBatch == true
                    && !(batch.StateContinuationEnabled && batch.IsCancellationRequested && batch.HasPolicyCleanup))
                {
                    try { await preparation.Host.OpenOnlineHoeingSendAsync(); }
                    catch (Exception ex) { batch.CleanupConfirmed = false; AddLog("[联机开始] 原计划发送闸门尚未恢复：" + ex.Message); }
                }
                batch.LocalCleanupConfirmed |= batch.CleanupConfirmed;
                if (batch.LocalCleanupConfirmed && !batch.LocalCompletionReady && (batch.LocalTasksFailed || batch.PendingBindingsSkipped))
                    UpdateHoeingBatchStatus(batch, batch.LocalTasksFailed ? "failed" : "partialCompleted",
                        batch.Message + "；本端清理已完成，可手动执行，等待队友收口");
                if (batch.LocalCleanupConfirmed && _localResetGate.CurrentCount > 0)
                    await RetryCoordinatedCleanupAsync(batch);
                else UpdateHoeingBatchStatus(batch, "cleanupPending", batch.LocalCompletionReady
                    ? "本端锄地已完成，旧收尾待核对；不会重跑锄地或完成动作"
                    : "联机批次清理尚未确认，请核对状态；不会启动另一批次");
                ObserveOnlineTask(ReportStatusAsync(), "联机批次终态上报");
            }
        }
    }

    // A waiting peer or an undelivered cleaned ACK is not ownership of this endpoint's execution slot.
    internal bool HasLocalCoordinatedExecutionResponsibility
    {
        get
        {
            lock (_batchGate) return _activeBatch is
                { IsAlive: true, LocalExecutionReleased: false, LocalCleanupConfirmed: false };
        }
    }

    private bool HasReleasedLocalCoordinatedBatch
    {
        get
        {
            lock (_batchGate) return _activeBatch is { IsAlive: true } batch
                && (batch.LocalExecutionReleased || batch.LocalCleanupConfirmed);
        }
    }

    private async Task<bool> AbandonExitedCoordinatedBatchOwnershipAsync(OnlineHoeingBatch batch,
        CommandExecutor executor, string? ticket, BgiEpoch epoch, CancellationToken ct)
    {
        if (!await executor.AbandonExitedCoordinatedOwnershipAsync(ticket, epoch, ct)) return false;
        TaskCenterHost? host;
        lock (_taskCenterHostGate) host = _taskCenterHost;
        if (host is not null)
        {
            await host.RecoverOnlineHandoffsBeforeStartAsync();
            if (!host.CanOpenOnlineSendAfterBatch) return false;
            await host.OpenOnlineHoeingSendAsync();
        }
        batch.PolicyTicketReleased = true;
        return true;
    }

    private async Task FinalizeLocalCoordinatedBatchAsync(OnlineHoeingBatch batch, CommandExecutor executor,
        BgiEpoch epoch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_batchGate)
            if (!ReferenceEquals(_activeBatch, batch) || !ReferenceEquals(_commandExecutor, executor)
                || batch.Generation <= ReadCoordinatedResetFence() || _localResetGate.CurrentCount == 0)
                throw new OperationCanceledException("本批收尾权限已被本机停止或重置撤销");
        if (!batch.LocalCompletionReady || batch.PriorityRecoveryEnabled && !batch.CoordinatedSucceeded)
            throw new InvalidOperationException("全队锄地尚未完成，不提前执行绑定后续");
        // The baseline describes the end of our owned execution, before Stop opens the old send gate.
        // A newer ordinary job must win even if it finishes before the team's cleanup receipt arrives.
        batch.RecordRoomReleaseBoundary();
        if (batch.StateContinuationEnabled || batch.Policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "workflow" })
        {
            await ApplyPolicyTeardownOnceAsync(batch, "联机锄地", false, batch.TakeoverTicket);
            ct.ThrowIfCancellationRequested();
            batch.CleanupConfirmed = true;
            batch.LocalCleanupConfirmed = true;
            batch.MarkLocalExecutionReleased();
            UpdateHoeingBatchStatus(batch, "localCompleted", "本端锄地与绑定完成动作已结束，等待队友收口");
            return;
        }
        if (CommandExecutor.ProbeOriginalBgiProcess(epoch) == false)
        {
            if (!await AbandonExitedCoordinatedBatchOwnershipAsync(batch, executor, batch.TakeoverTicket, epoch, ct))
                throw new InvalidOperationException("原 BGI 已退出，旧接管责任仍待确认");
            if (batch.Policy?.Policy is TaskConflictPolicy.Resume or TaskConflictPolicy.RunSpecified)
                batch.CompletionActionWarning = "原 BGI 已退出，未执行绑定完成动作；未向新进程重放";
        }
        else
        {
            var boundary = await executor.CaptureExecutionBoundarySnapshotAsync();
            if (!boundary.Known || boundary.ProcessId != epoch.ProcessId || boundary.StartTicksUtc != epoch.StartTicksUtc)
                throw new IOException("本机收尾的原 BGI 身份暂未确认；未向后继进程重放完成动作");
            if (boundary.SlotOccupied)
                throw new InvalidOperationException("本机已有新的执行，旧批次只补清理，不抢占当前任务");
            ct.ThrowIfCancellationRequested();
            await ApplyPolicyTeardownOnceAsync(batch, "联机锄地", false, batch.TakeoverTicket);
            ct.ThrowIfCancellationRequested();
            TaskCenterHost? host;
            lock (_taskCenterHostGate) host = _taskCenterHost;
            if (host is not null)
            {
                if (!host.CanOpenOnlineSendAfterBatch)
                    throw new InvalidOperationException("本机原计划接管责任仍待结清");
                await host.OpenOnlineHoeingSendAsync();
            }
        }
        ct.ThrowIfCancellationRequested();
        batch.CleanupConfirmed = true;
        batch.LocalCleanupConfirmed = true;
        batch.MarkLocalExecutionReleased();
        UpdateHoeingBatchStatus(batch, "localCompleted", batch.CompletionActionWarning is { } warning
            ? "本端锄地已完成并释放，可手动执行；" + warning
            : "本端任务和收尾已完成，可手动执行；等待队友结束");
    }

    // Recovery may release an old responsibility, but never reruns Resume/RunSpecified policy.
    private async Task<bool> ReconcileLocalCoordinatedCleanupAsync(OnlineHoeingBatch batch, CancellationToken ct)
    {
        if (batch.LocalExecutionReleased || batch.LocalCleanupConfirmed) return true;
        // An unfinished completion action is still owned by its single worker, not generic cleanup.
        if (batch.StateContinuationEnabled && batch.LocalCompletionReady && !batch.ExplicitStopRequested)
            return false;
        if (batch.RunTask?.IsCompleted != true || batch.LocalFinalizationTask?.IsCompleted == false) return false;
        // 旧模式下普通任务失败后本端独立退出。服务端已签收当前作业的失败，且原执行已结清时，
        // 允许重连后的执行器按原票据补释放。不能让上一项的失败覆盖当前作业的未决状态。
        var releaseAcceptedFailure = !batch.StateContinuationEnabled && batch.LocalTasksFailureAccepted
            && batch.LocalTaskFailureReport is { } report
            && batch.RecoveryProgress is { ItemState: BatchItemState.TerminalConfirmed, Result: "local_tasks_failed" } progress
            && progress.Index == report.Index && progress.Attempt == report.Attempt && progress.JobId == report.JobId
            && report.RequestKey == CoordinatedBatchLoop.RequestKey(batch.BatchId, batch.SelfUid, progress.Index, progress.Attempt)
            && CoordinatedBatchLoop.SameEpoch(report.Epoch, progress.ItemEpoch)
            && CoordinatedBatchLoop.SameEpoch(report.Epoch, batch.ExecutionEpoch);
        if (!releaseAcceptedFailure && !batch.LocalCompletionReady && batch.PolicyExecution is null
            && batch.ReconcileControlCleanup is { } reconcile)
        {
            // The loop owns the original submission. Its negative observation
            // cannot be overridden by a previous binding's failure/result.
            if (!await reconcile(ct)) return false;
            TaskCenterHost? cleanupHost;
            lock (_taskCenterHostGate) cleanupHost = _taskCenterHost;
            if (cleanupHost is not null)
            {
                var run = cleanupHost.OnlineHoeingManagedRun(batch.Generation);
                if (run is not null && !await cleanupHost.SettleFailedOnlineHoeingAsync(
                    batch.Generation, run, true, "原批次中止后的本机清理已确认")) return false;
                if (!cleanupHost.CanOpenOnlineSendAfterBatch) return false;
                await cleanupHost.OpenOnlineHoeingSendAsync();
            }
            batch.LocalCleanupConfirmed = true;
            return true;
        }
        var executor = _commandExecutor;
        var epoch = batch.ExecutionEpoch;
        if (executor is null || epoch is null) return false;
        var oldProcessExited = CommandExecutor.ProbeOriginalBgiProcess(epoch) == false;
        if (oldProcessExited)
        {
            if (!await AbandonExitedCoordinatedBatchOwnershipAsync(batch, executor, batch.TakeoverTicket, epoch, ct)) return false;
            if (batch.LocalCompletionReady && (batch.Policy?.Policy is TaskConflictPolicy.Resume or TaskConflictPolicy.RunSpecified))
                batch.CompletionActionWarning ??= "原 BGI 已退出，绑定完成动作结果未确认；未向新进程重放";
        }
        else
        {
            if ((!batch.LocalCompletionReady && !batch.LocalTasksFailed && !batch.PendingBindingsSkipped)
                || batch.PolicySendUnknown) return false;
            if (batch.PolicyExecution is { } policyExecution)
            {
                // A known policy successor is observed by its own identity; cleanup never stops it.
                if (policyExecution.WorkflowRunId is { } successorRun)
                {
                    TaskCenterHost? successorHost;
                    lock (_taskCenterHostGate) successorHost = _taskCenterHost;
                    var saved = successorHost?.Runs.Load(successorRun);
                    if (saved is null || !TaskCenterHost.CompletionWorkflowStatus(saved, batch.PolicyRequestKey).ExecutionExitConfirmed)
                        return false;
                }
                else
                {
                    if (!policyExecution.RegisteredJob || _externalClient is not { State: BgiExternalLinkState.Ready } ext
                        || !CoordinatedBatchLoop.SameEpoch(policyExecution.Epoch, ext.ServerEpoch)) return false;
                    var (_, job) = await ext.QueryJobStatusAsync(policyExecution.JobId, ct);
                    if (job is null || !Guid.TryParse(job.JobId, out var observedJob)
                        || !Guid.TryParse(policyExecution.JobId, out var expectedJob) || observedJob != expectedJob
                        || !CoordinatedBatchLoop.SameEpoch(job.Epoch, policyExecution.Epoch) || !job.ExecutionExitConfirmed
                        || !BgiJobTerminalPolling.IsTerminal(job.State)) return false;
                }
            }
            if (batch.TakeoverTicket is { } oldTicket && executor.TakeoverTicketSnapshot == oldTicket)
            {
                var release = await executor.ExecuteResumeAsync(cancel: true, expectedTicket: batch.TakeoverTicket).WaitAsync(ct);
                if (release.Status != "success") return false;
            }
            else if (!batch.PolicyTicketReleased
                && !await executor.ConfirmTakeoverRevokedAsync(epoch, true, ct)) return false;
            batch.PolicyTicketReleased = true;
            TaskCenterHost? host;
            lock (_taskCenterHostGate) host = _taskCenterHost;
            if (host is not null)
            {
                var runId = host.OnlineHoeingManagedRun(batch.Generation);
                if (runId is not null && !host.CanOpenOnlineSendAfterBatch
                    && !await host.SettleFailedOnlineHoeingAsync(batch.Generation, runId, true,
                        "本端已完成，完成动作未确认；仅释放旧责任，不重发完成动作")) return false;
                if (!host.CanOpenOnlineSendAfterBatch) return false;
                await host.OpenOnlineHoeingSendAsync();
            }
        }
        batch.CleanupConfirmed = true;
        batch.LocalCleanupConfirmed = true;
        if (batch.LocalCompletionReady) batch.MarkLocalExecutionReleased();
        return true;
    }

    private readonly SemaphoreSlim _coordinatedCleanupAckGate = new(1, 1);

    private Task RetryFinishedCoordinatedCleanupAsync()
    {
        if (_disposing || _localResetGate.CurrentCount == 0 || _coordinatedCleanupAckGate.CurrentCount == 0)
            return Task.CompletedTask;
        OnlineHoeingBatch? batch;
        lock (_batchGate) batch = _activeBatch;
        return batch is { IsAlive: true }
            && (batch.RunTask?.IsCompleted == true || batch.PendingManualResetCleanup is not null)
            ? RetryCoordinatedCleanupAsync(batch) : Task.CompletedTask;
    }

    private async Task RetryCoordinatedCleanupAsync(OnlineHoeingBatch batch)
    {
        if (_localResetGate.CurrentCount == 0 || TaskCenterDriveAuthority.Current?.IsRevoked == true) return;
        if (batch.LocalExecutionReleased && batch.PendingManualResetCleanup is { } receipt)
        {
            await RetryManualResetReceiptAsync(batch, receipt);
            return;
        }
        TaskCenterHost? cleanupHost;
        lock (_taskCenterHostGate) cleanupHost = _taskCenterHost;
        // Cleanup belongs to the batch, not the ambient generation of a
        // long-lived transport callback. A revoked old worker cannot borrow
        // the successor's authority (even if it is still unwinding).
        if (TaskCenterDriveAuthority.Current?.IsRevoked == true || batch.DriveAuthority?.IsRevoked == true) return;
        using var executionAuthority = batch.DriveAuthority?.Enter() ?? cleanupHost?.EnterExecutionAuthorityScope();
        await _coordinatedCleanupAckGate.WaitAsync();
        try
        {
            if (_localResetGate.CurrentCount == 0 || TaskCenterDriveAuthority.Current?.IsRevoked == true) return;
            lock (_batchGate) { if (!ReferenceEquals(_activeBatch, batch)) return; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!batch.LocalExecutionReleased && batch.IsCancellationRequested && batch.HasPolicyCleanup
                && !await batch.WaitCancelledPolicyCleanupAsync().WaitAsync(timeout.Token)) return;
            if (!await ReconcileLocalCoordinatedCleanupAsync(batch, timeout.Token)) return;
            var authority = _signalRClient;
            if (authority is not { IsConnected: true, SupportsCoordinatedStart: true })
                throw new IOException("控制房间暂不可用，保留旧批次清理回执");
            var state = await authority.GetCurrentCoordinatedBatchAsync(timeout.Token);
            if (!ReferenceEquals(authority, _signalRClient) || !authority.IsConnected || !authority.SupportsCoordinatedStart
                || authority.ControlContext != batch.ControlContext || batch.ControlContext != CurrentControlContext())
                throw new IOException("控制房间查询期间已断线或更换，保留旧批次清理回执");
            var roomCleanedObserved = false;
            if (state?.BatchId == batch.BatchId && state.Generation == batch.Generation)
            {
                // No preparation/business command ever ran for this admission.
                // Retry the original rejection with its own token if its first
                // report was lost; do not manufacture a cleanup for a successor.
                if (batch.RejectedBeforeExecution && state.Phase is not ("completed" or "aborted"))
                {
                    TaskCenterDriveAuthority.VerifyCurrent();
                    var reason = batch.FailureReason ?? "本机准备前失败，未发送任务";
                    state = await authority.UpdateCoordinatedBatchAsync(batch.Generation, batch.Token, batch.BatchId,
                        string.Join(",", batch.Bindings.Select(i => i.Type)), state.Index, state.Attempt,
                        "preparation_failed", timeout.Token, "registered", reason.Length > 512 ? reason[..512] : reason);
                    if (!ReferenceEquals(authority, _signalRClient) || !authority.IsControlRoomReady
                        || authority.ControlContext != batch.ControlContext || batch.ControlContext != CurrentControlContext()
                        || state.BatchId != batch.BatchId || state.Generation != batch.Generation)
                        throw new IOException("准备失败回执未确认属于原控制房间及批次");
                }
                batch.ObserveRoomCompletionAuthority(state);
                if (batch.LocalTasksFailed)
                {
                    batch.ObserveLocalTasksFailureAccepted(state);
                    if (batch.PendingLocalTaskFailureReport(state) is { } report)
                    {
                        if (!authority.SupportsLocalTaskFailure)
                            throw new IOException("服务端普通任务失败隔离能力尚未确认，保留原回执");
                        state = await authority.UpdateCoordinatedBatchAsync(batch.Generation, batch.Token, batch.BatchId,
                            string.Join(",", batch.Bindings.Select(i => i.Type)), report.Index, report.Attempt,
                            "local_tasks_failed", timeout.Token, "takeoverConfirmed", report.Reason);
                        if (!ReferenceEquals(authority, _signalRClient) || !authority.IsConnected
                            || state.BatchId != batch.BatchId)
                            throw new IOException("失败回执补报期间控制房间已变化，保留原身份");
                        batch.ObserveLocalTasksFailureAccepted(state);
                    }
                }
                var cleanupStage = "cleaned";
                if (state.Phase is not ("completed" or "aborted"))
                {
                    lock (_batchGate)
                    {
                        if (!_bgiRoomSwitchPreempting || !ReferenceEquals(_activeBatch, batch)
                            || !batch.ExplicitStopRequested || !batch.LocalCleanupConfirmed) return;
                    }
                    cleanupStage = "roomSwitchCleaned";
                }
                var cleaned = state.Members.Any(m => m.Uid == batch.SelfUid && m.Stage == "cleaned")
                    ? state : await authority.UpdateCoordinatedBatchAsync(batch.Generation, batch.Token, batch.BatchId,
                        string.Join(",", batch.Bindings.Select(i => i.Type)), state.Index, state.Attempt, "", timeout.Token, cleanupStage);
                if (!ReferenceEquals(authority, _signalRClient) || !authority.IsControlRoomReady
                    || authority.ControlContext != batch.ControlContext || batch.ControlContext != CurrentControlContext()
                    || cleaned.BatchId != batch.BatchId || cleaned.Generation != batch.Generation)
                    throw new IOException("清理回执未确认属于原控制房间及批次");
                batch.ObserveRoomCompletionAuthority(cleaned);
                roomCleanedObserved = cleaned.Members.Any(m => m.Uid == batch.SelfUid && m.Stage == "cleaned");
                if ((batch.RejectedBeforeExecution || batch.Policy?.RoomSwitch is not null || cleanupStage == "roomSwitchCleaned")
                    && !roomCleanedObserved) return;
            }
            // 查无旧批次只能结清责任，绝不能产生新的切房授权。
            if (_localResetGate.CurrentCount == 0 || TaskCenterDriveAuthority.Current?.IsRevoked == true) return;
            batch.CleanupConfirmed = true;
            CompleteCoordinatedCleanup(batch, roomCleanedObserved);
        }
        catch (Exception ex)
        {
            if (batch.RejectedBeforeExecution)
                UpdateHoeingBatchStatus(batch, "failed", "本批准备前失败，未发送任务：" + batch.FailureReason + "；服务端回执待补报");
            else if (batch.LocalExecutionReleased || batch.LocalCleanupConfirmed)
                UpdateHoeingBatchStatus(batch, batch.LocalTasksFailed ? "failed" : batch.PendingBindingsSkipped ? "partialCompleted" : "localCompleted",
                    batch.LocalTasksFailed ? batch.Message + "；本端已清理，服务端回执待补报"
                    : batch.PendingBindingsSkipped ? "当前绑定已完成；后续绑定未启动，本端已清理，服务端回执待补报"
                    : "本端已结束，可手动执行；服务端清理回执待补报");
            AddLog("[联机开始] 清理回执仍待确认：" + ex.Message);
        }
        finally { _coordinatedCleanupAckGate.Release(); }
    }

    private void CompleteCoordinatedCleanup(OnlineHoeingBatch batch, bool roomCleanedObserved = false)
    {
        RoomOrchestrationIntent? roomIntent = null;
        lock (_batchGate)
        {
            if (!ReferenceEquals(_activeBatch, batch)
                || !batch.LocalExecutionReleased && batch.IsCancellationRequested && batch.HasPolicyCleanup && !batch.CancelledPolicyCleanupConfirmed) return;
        }
        _intentLifecycle.FinishCoordinatedBatch(batch.BatchId, batch.Message);
        lock (_batchGate)
        {
            if (!ReferenceEquals(_activeBatch, batch)
                || !batch.LocalExecutionReleased && batch.IsCancellationRequested && batch.HasPolicyCleanup && !batch.CancelledPolicyCleanupConfirmed) return;
            if (roomCleanedObserved && _localResetGate.CurrentCount > 0
                && batch.Generation > ReadCoordinatedResetFence() && Volatile.Read(ref _ordinaryStopInProgress) == 0)
                roomIntent = TryReserveRoomOrchestration(batch);
            // A configured completion switch owns this member's destination; never launch a second switch.
            batch.MarkSettled(waitForCallbacks: !batch.LocalExecutionReleased, allowTailSwitch: roomCleanedObserved
                && batch.Policy?.RoomSwitch is null && batch.Generation > ReadCoordinatedResetFence()
                && _localResetGate.CurrentCount > 0 && Volatile.Read(ref _ordinaryStopInProgress) == 0);
            _lastHoeingBatchId = batch.BatchId;
            _lastHoeingStartPhase = batch.LocalCompletionReady ? "completed" : batch.Outcome;
            _lastHoeingStartMessage = batch.Outcome switch
            {
                "succeeded" or "completed_with_errors" => batch.CompletionActionWarning is { } warning
                    ? "本端联机锄地已完成；" + warning
                    : batch.LocalFinalizationTask?.IsFaulted == true
                    ? "本端联机锄地已完成；完成动作未确认，未重发：" + batch.FailureReason
                    : batch.CoordinatedSucceeded ? "联机锄地和后续任务全部完成。" : "本端联机锄地已完成",
                "cancelled" => "联机锄地已取消，清理已确认",
                "partial_completed" => "当前绑定已完成；因成员普通任务失败，后续绑定未启动",
                "failed" => batch.RejectedBeforeExecution ? "本批准备前失败，未发送任务：" + batch.FailureReason : batch.Message,
                _ => "联机锄地执行结果未确认，已完成本端清理",
            };
            _settledHoeingBatchIds.Add(batch.BatchId);
            if (_settledHoeingBatchIds.Count > 256) _settledHoeingBatchIds.Remove(_settledHoeingBatchIds.First());
            _activeBatch = null;
        }
        RecordRoomOrchestrationPhase(batch, batch.IsCancellationRequested ? "cancelled"
            : batch.LocalTasksFailed ? "failed" : batch.LocalSucceeded && batch.Outcome is "succeeded" ? "completed" : batch.Outcome,
            batch.Message, settled: true);
        if (roomIntent is not null)
            ObserveOnlineTask(Task.Run(() => ExecuteRoomOrchestrationAsync(roomIntent)), "完成后独立切房");
        AddLog($"[联机开始] {HoeingLogText.Message(batch.Message, diagnostic: true)}；本端清理已确认（批次={batch.BatchId}）");
        ObserveOnlineTask(ReportStatusAsync(), "联机清理完成状态");
    }

    /// <summary>单机锄地可按原流程让位；实际联机和无法确认模式的锄地均保留。</summary>
    internal static void EnsureHoeingAllowsCoordinatedStart(CommandExecutor.ExecutionBoundarySnapshot boundary)
    {
        if (boundary.AutoHoeingMultiplayer == true)
            throw new InvalidOperationException("BGI 已在执行联机锄地，普通开始不会打断它");
        if (boundary.AutoHoeingRunning && boundary.AutoHoeingMultiplayer is null)
            throw new InvalidOperationException("BGI 正在锄地，但单机/联机模式未确认，保留当前任务");
    }

    private async Task PrepareCoordinatedStartAsync(OnlineHoeingBatch batch, HoeingStartPreparation context, CancellationToken ct)
    {
        batch.ObserveRecoveryStopSignal();
        if (batch.ExplicitStopRequested) throw new BgiStateContinuationStoppedException("原联机请求已停止，未开始准备");
        RequireCoordinatedControlContext(batch, ct);
        if (_signalRClient?.SupportsLocalFinish != true || !_signalRClient.SupportsLocalTaskFailure)
            throw new InvalidOperationException("服务端缺少本端独立收尾或普通任务失败隔离能力，未中断当前任务");
        var names = batch.Bindings.Select(i => i.Name).ToArray();
        var types = batch.Bindings.Select(i => i.Type).ToArray();
        if (batch.Start?.QuickCommandKey is { Length: > 0 } quickKey)
        {
            var local = ParseQuickCommandBinding(_config?.QuickCommands?.GetValueOrDefault(quickKey));
            if (local == null || batch.Bindings.Count != 1 || batch.Bindings[0] != local)
                throw new CoordinatedPermanentFailureException("快捷指令绑定已改变或不合法，请重新开始以使用最新绑定");
        }
        else
        {
            var local = OnlineHoeingBindingValidator.Validate(_config?.OnlineHoeingGroupNames, _config?.OnlineHoeingGroupTypes);
            if (!local.IsValid || !local.Names.SequenceEqual(names) || !local.Types.SequenceEqual(types))
                throw new CoordinatedPermanentFailureException("绑定已改变或不合法，请重新开始以使用最新绑定");
        }
        var inheritedRoomStart = batch.IncomingRoomOrchestrationIntentId is not null && !batch.TakenOver;
        if (inheritedRoomStart && !batch.PriorityRecoveryEnabled)
        {
            var inheritedPeer = GetBoundTaskCenterClient();
            var inheritedEpoch = inheritedPeer?.ServerEpoch;
            if (inheritedEpoch is null)
            {
                if (batch.ExecutionEpoch is { } original && CommandExecutor.ProbeOriginalBgiProcess(original) == false)
                {
                    batch.Cancel();
                    throw new BgiStateContinuationStoppedException("编排上线的原 BGI 已退出，未重新取得启动授权");
                }
                throw new IOException("编排上线原通道暂不可用，等待同一进程停止围栏");
            }
            if (!CoordinatedBatchLoop.SameEpoch(batch.ExecutionEpoch, inheritedEpoch)
                || !inheritedPeer!.HasCapability(BgiExternalClient.StateContinuationCapability)
                || _signalRClient?.SupportsStateContinuation != true)
            {
                batch.Cancel();
                throw new BgiStateContinuationStoppedException("编排上线的原 BGI 身份或停止能力已改变");
            }
            var inheritedStop = await inheritedPeer.ReadStateContinuationStopVersionAsync(inheritedEpoch, ct);
            if (inheritedStop is null || !ReferenceEquals(inheritedPeer, GetBoundTaskCenterClient()))
                throw new IOException("编排上线的原停止围栏暂不可读，保留同一准备请求");
            if (!batch.MatchesIncomingRoomOrchestrationFence(inheritedEpoch, inheritedStop))
            {
                batch.Cancel();
                throw new BgiStateContinuationStoppedException("编排上线在登记期间的原停止授权已变化，未启动本批");
            }
        }
        // An admitted priority batch can recover the original room's pending work.
        // On a replacement, the durable original timestamp must still precede no newer stop.
        var ready = inheritedRoomStart && !batch.PriorityRecoveryEnabled ? null : await EnsureTaskCenterExecutionReadyAsync(ct);
        if (ready != null) throw new IOException(ready);
        ct.ThrowIfCancellationRequested();
        var ext = GetBoundTaskCenterClient() ?? throw new InvalidOperationException("BGI 通道身份未确认");
        if (ext.HasCapability(BgiExternalClient.StateContinuationCapability) && _signalRClient?.SupportsStateContinuation == true)
        {
            batch.StateContinuationEnabled = true;
            if (!batch.PriorityRecoveryEnabled && batch.StateContinuationStopVersion is null)
            {
                var originalEpoch = ext.ServerEpoch ?? throw new IOException("原 BGI 身份暂不可读");
                batch.StateContinuationStopVersion = await ext.ReadStateContinuationStopVersionAsync(originalEpoch, ct)
                    ?? throw new IOException("原 BGI 停止状态暂不可读，保留同一准备请求");
            }
        }
        if (!batch.PriorityRecoveryEnabled && (batch.Policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "workflow" }
                || batch.Policy?.RoomSwitch is not null)
            && batch.StateContinuationStopVersion is null)
        {
            var originalEpoch = ext.ServerEpoch ?? throw new IOException("完成动作缺少原 BGI 身份");
            batch.StateContinuationStopVersion = await ext.ReadStateContinuationStopVersionAsync(originalEpoch, ct)
                ?? throw new IOException("完成动作缺少原批次停止基线，未接管当前执行");
            if (batch.Policy?.RoomSwitch is not null) batch.ExecutionEpoch ??= originalEpoch;
        }
        if (batch.PriorityRecoveryEnabled)
        {
            var currentEpoch = ext.ServerEpoch ?? throw new IOException("原 BGI 身份暂不可读");
            var previous = batch.ExecutionEpoch;
            var version = await ext.EnsureCoordinatedRecoveryStopAsync(batch, ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(ext, GetBoundTaskCenterClient()) || !CoordinatedBatchLoop.SameEpoch(currentEpoch, ext.ServerEpoch))
                throw new IOException("准备期间执行通道已变化，保留原批次");
            if (previous is { } retired && !CoordinatedBatchLoop.SameEpoch(retired, currentEpoch))
            {
                var executor = _commandExecutor ?? throw new IOException("恢复执行器暂不可用");
                if (executor.TakeoverTicketSnapshot is { } held && held != batch.TakeoverTicket
                    || !await executor.AbandonExitedCoordinatedOwnershipAsync(batch.TakeoverTicket, retired, ct))
                    throw new IOException("原接管责任或当前执行器暂未确认");
                batch.RebindExitedProcess(retired, currentEpoch, version);
                batch.PersistRecovery?.Invoke();
            }
        }
        foreach (var capability in new[] { "task.queue", "hoeing.batchOutcome.v1", "hoeing.coordinatedStart.v1", "execution.targetedSuspend.v1", "config.applied", "hoeing.finishEvidence.v1" })
            if (!ext.HasCapability(capability)) throw new InvalidOperationException("BGI 缺少统一开锄能力 " + capability + "，未中断原任务");
        var cfg = await ext.SendCommandAsync("ext.config.list", null, TimeSpan.FromSeconds(10), ct);
        if (!cfg.Success || string.IsNullOrWhiteSpace(cfg.Data)) throw new InvalidOperationException("无法读取 BGI 任务资源");
        var catalog = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(cfg.Data);
        if (names.Length == 0 || types.Contains("group") && (!catalog.TryGetProperty("configGroups", out var groups)
                || groups.ValueKind != System.Text.Json.JsonValueKind.Array)
            || types.Contains("onedragon") && (!catalog.TryGetProperty("oneClickConfigs", out var dragons)
                || dragons.ValueKind != System.Text.Json.JsonValueKind.Array))
            throw new IOException("BGI 任务目录暂未完整返回，保留本批准备");
        var available = ParseConfigListData(catalog);
        var validation = OnlineHoeingBindingValidator.Validate(names, types, available.ConfigGroups, available.OneClickConfigs, true);
        if (!validation.IsValid) throw new CoordinatedPermanentFailureException(string.Join("；", validation.Errors));
        var configEpoch = ext.ServerEpoch ?? throw new IOException("配置读取前 BGI 身份未确认");
        foreach (var binding in batch.Bindings)
            await CheckCoordinatedConfigurationAsync(batch, ext, configEpoch, binding.Name, binding.Type == "onedragon", ct);
        context.Executor = _commandExecutor ?? throw new InvalidOperationException("本机执行器未配置");
        context.Host = IsExecutorMode ? TaskCenterHost : null;
        if (context.Host != null)
        {
            try { await context.Host.RecoverOnlineHandoffsBeforeStartAsync(); }
            catch (Exception ex) when (batch.PriorityRecoveryEnabled && ex is not OperationCanceledException)
            { AddLog("[联机优先] 旧记录稍后处理，不阻止当前 BGI 准备：" + ex.Message); }
        }
        ct.ThrowIfCancellationRequested();
        var boundary = await context.Executor.CaptureExecutionBoundarySnapshotAsync();
        if (!boundary.Known || boundary.SlotOccupied && boundary.Active is null)
            throw new InvalidOperationException("BGI 执行身份未确认，保留原任务");
        EnsureHoeingAllowsCoordinatedStart(boundary);
        if (!batch.PriorityRecoveryEnabled && context.Executor.TakeoverTicketSnapshot != null)
            throw new InvalidOperationException("原接管尚未结清，保留当前执行");
    }

    private async Task CheckCoordinatedConfigurationAsync(OnlineHoeingBatch batch, BgiExternalClient ext,
        BgiEpoch epoch, string name, bool dragon, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var described = await ext.SendCommandAsync("ext.config.describe",
            new { groupName = dragon ? null : name, configName = dragon ? name : null }, TimeSpan.FromSeconds(10), ct);
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(ext, GetBoundTaskCenterClient()) || !CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch))
            throw new IOException("读取配置时 BGI 通道已变化：" + name);
        if (!described.Success || string.IsNullOrWhiteSpace(described.Data))
        {
            if (described.ErrorCode is "configuration_not_found" or "file_not_found"
                || described is { ErrorCode: "configuration_failed", ErrorMessage: "configuration_not_found" })
                throw new CoordinatedPermanentFailureException("原任务配置不存在：" + name);
            throw new IOException("暂时无法核对任务配置：" + name + "；" + described.ErrorMessage);
        }
        using var json = System.Text.Json.JsonDocument.Parse(described.Data);
        var document = json.RootElement;
        if (!CommandExecutor.TryParseEpoch(described.Data, out var pid, out var ticks)
            || pid != epoch.ProcessId || ticks != epoch.StartTicksUtc
            || !document.TryGetProperty("configRevision", out var revision)
            || revision.ValueKind != System.Text.Json.JsonValueKind.String || string.IsNullOrWhiteSpace(revision.GetString()))
            throw new IOException("配置与 BGI 身份未确认：" + name);
        if (!document.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != System.Text.Json.JsonValueKind.Array
            || tasks.EnumerateArray().Any(t => t.ValueKind != System.Text.Json.JsonValueKind.Object
                || !t.TryGetProperty("enabled", out var flag) || flag.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)))
            throw new IOException("任务描述暂未完整返回：" + name);
        if (!tasks.EnumerateArray().Any(t => t.GetProperty("enabled").GetBoolean()))
            throw new CoordinatedPermanentFailureException("没有启用的任务：" + name);
        if (!batch.TryBindConfiguration(name, dragon, revision.GetString()!, document, out var refreshed))
            throw new CoordinatedPermanentFailureException("配置已变化，无法确认启用任务、顺序和起点与原请求一致：" + name);
        if (refreshed) AddLog($"[全队批次] 「{name}」配置版本已更新，已核对原启用任务、顺序和起点，继续本批任务");
        if (!dragon && batch.PriorityRecoveryEnabled && batch.Start?.QuickCommandKey == "")
            batch.Restart.CheckGroup(name, tasks);
    }

    private async Task TakeOverForCoordinatedStartAsync(OnlineHoeingBatch batch, HoeingStartPreparation context, CancellationToken ct)
    {
        if (!batch.StateContinuationEnabled)
        {
            await TakeOverForLegacyCoordinatedStartAsync(batch, context, ct);
            return;
        }
        var executor = context.Executor ?? throw new InvalidOperationException("执行器未准备");
        if (batch.PriorityRecoveryEnabled)
        {
            var recoveryPeer = GetBoundTaskCenterClient() ?? throw new IOException("等待原 BGI 接管通道恢复");
            if (!CoordinatedBatchLoop.SameEpoch(recoveryPeer.ServerEpoch, batch.ExecutionEpoch))
                throw new IOException("原接管进程正在恢复，等待同一批次的新进程准备");
            await recoveryPeer.EnsureCoordinatedRecoveryStopAsync(batch, ct);
        }
        void RequireOriginalContext()
        {
            batch.ObserveRecoveryStopSignal();
            if (batch.ExplicitStopRequested) throw new BgiStateContinuationStoppedException("原联机请求已停止，未继续接管");
            RequireCoordinatedControlContext(batch, ct);
            if (!ReferenceEquals(executor, _commandExecutor) || batch.ControlContext != CurrentControlContext())
                throw new ControlContextRevokedException("原接管上下文已撤销，未向新实例发送", ct);
            if (batch.PriorityRecoveryEnabled && batch.ExecutionEpoch is { } epoch
                && CommandExecutor.ProbeOriginalBgiProcess(epoch) == false)
                throw new IOException("原接管进程已退出，保留本批等待新的执行进程");
        }
        while (!context.SendGateClosed && context.Host is not null)
        {
            RequireOriginalContext();
            try
            {
                using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
                call.CancelAfter(TimeSpan.FromSeconds(15));
                await context.Host.CloseOnlineHoeingSendAsync(call.Token, priority: batch.PriorityRecoveryEnabled);
                context.SendGateClosed = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException or OperationCanceledException)
            { UpdateHoeingBatchStatus(batch, "takeover", "原计划发送门暂未确认，继续同一次接管"); }
            if (!context.SendGateClosed) await Task.Delay(1000, ct);
        }
        async Task<CommandExecutor.ExecutionBoundarySnapshot> CaptureAndPrepare()
        {
            while (true)
            {
                RequireOriginalContext();
                var current = await executor.CaptureExecutionBoundarySnapshotAsync();
                if (current.Known)
                {
                    if (batch.ExecutionEpoch is { } epoch && (current.ProcessId != epoch.ProcessId || current.StartTicksUtc != epoch.StartTicksUtc))
                    {
                        if (batch.PriorityRecoveryEnabled) throw new IOException("原 BGI 进程正在恢复，未向其他任务发送接管");
                        throw new ControlContextRevokedException("原 BGI 已变化，未向后继进程重放接管", ct);
                    }
                    if (batch.ProcessRecoveryPreviousEpoch is not null)
                    {
                        // The retired root has already exited. The replacement is allowed to
                        // run the remaining batch, not to suspend a newer ordinary user task.
                        if (!current.SlotOccupied && current.Active is null)
                        {
                            context.Plan = null;
                            return current;
                        }
                        UpdateHoeingBatchStatus(batch, "takeover", "新 BGI 仍有任务执行，保留原联机批次等待空闲");
                        await Task.Delay(1000, ct);
                        continue;
                    }
                    EnsureHoeingAllowsCoordinatedStart(current);
                    if (context.Host is null) return current;
                    try
                    {
                        context.Plan = batch.PriorityRecoveryEnabled
                            ? context.Host.PreparePriorityOnlineHoeing(batch.Generation, current,
                                batch.Policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "workflow" } policy
                                    ? policy.SpecifiedWorkflowId : null)
                            : context.Host.PrepareOnlineHoeing(batch.Generation, current, stateContinuation: true);
                        if (context.Plan.Ready)
                        {
                            batch.ManagedRunId ??= context.Plan.ManagedRunId;
                            batch.PersistRecovery?.Invoke();
                            return current;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { AddLog("[联机接管] 原计划暂未登记，保留同一请求：" + ex.Message); }
                }
                UpdateHoeingBatchStatus(batch, "takeover", "原任务接管条件尚未齐备，继续等待");
                await Task.Delay(1000, ct);
            }
        }
        var boundary = await CaptureAndPrepare();
        CommandResult result;
        while (true)
        {
            RequireOriginalContext();
            try { result = await executor.ExecuteSuspendAsync("联机批次 " + batch.BatchId, boundary,
                retainUntilAcknowledged: true, expectedStopVersion: batch.StateContinuationStopVersion,
                recoveryStopSignal: batch.RecoveryStopSignal?.Name); }
            finally { batch.TakeoverTicket = executor.TakeoverTicketSnapshot; }
            // The replacement's idle receipt owns only its reservation. Do not overwrite
            // the original interrupted task's resume snapshot with that empty receipt.
            if (result.RawData is not null && batch.ProcessRecoveryPreviousEpoch is null)
                batch.SuspendedRawData = result.RawData;
            if (result.Status == "success") break;
            if ((result.ErrorCode is "not_current" or "execution_identity_unavailable")
                && executor.TakeoverTicketSnapshot is null
                && (context.Host is null || context.Host.RefreshUnacceptedOnlineHoeingPreparation(batch.Generation)))
            {
                context.Plan = null;
                boundary = await CaptureAndPrepare();
                continue;
            }
            if (result.ErrorCode is "manual_stop_fence" or "manual_stop_version_conflict" or "reset_superseded")
            {
                AddLog($"[联机接管] 接管被拒绝（{result.ErrorCode}）：{result.Message}");
                batch.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            // Cooling down from an *earlier* stop only delays this newer intent. Recheck
            // the frozen fence after the wait; never capture a fresh stop version here.
            if (result.ErrorCode == "manual_stop_cooldown" && batch.PriorityRecoveryEnabled
                && GetBoundTaskCenterClient() is { } cooldownPeer)
            {
                if (!CoordinatedBatchLoop.SameEpoch(cooldownPeer.ServerEpoch, batch.ExecutionEpoch))
                    throw new IOException("停止冷却期间 BGI 已变化，保留本批恢复");
                await cooldownPeer.EnsureCoordinatedRecoveryStopAsync(batch, ct);
            }
            if (result.ErrorCode == "stale_epoch" && batch.PriorityRecoveryEnabled)
                throw new IOException("接管期间 BGI 进程已改变，保留原任务等待核对");
            if (result.ErrorCode is "stale_epoch" or "cross_session")
                throw new ControlContextRevokedException("原 BGI 身份已改变，未重放接管", ct);
            UpdateHoeingBatchStatus(batch, "takeover", "原 BGI 尚未确认让位，继续原票据接管：" + result.Message);
            await Task.Delay(1000, ct);
        }
        while (!await executor.WaitTaskSlotSettledAsync("[联机开始]", AddLog, boundary.Active))
        {
            RequireOriginalContext();
            UpdateHoeingBatchStatus(batch, "takeover", "原任务尚未退出或槽位仍忙，继续等待原任务让位");
            await Task.Delay(1000, ct);
        }
        RequireOriginalContext();
        if (context.Plan?.ManagedRunId is not null)
        {
            try
            {
                if (!context.Host!.ConfirmOnlineHoeingSuspend(batch.Generation, batch.TakeoverTicket, batch.SuspendedRawData))
                    AddLog("[联机接管] BGI 已确认让位，原恢复信息保留在本批，助手关联稍后补齐");
            }
            catch (Exception ex) when (batch.PriorityRecoveryEnabled && ex is not OperationCanceledException
                || ex is IOException or UnauthorizedAccessException)
            { AddLog("[联机接管] BGI 已确认让位，助手记录稍后补写：" + ex.Message); }
        }
    }

    private async Task TakeOverForLegacyCoordinatedStartAsync(OnlineHoeingBatch batch, HoeingStartPreparation context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var executor = context.Executor ?? throw new InvalidOperationException("执行器未准备");
        if (!ReferenceEquals(executor, _commandExecutor)) throw new InvalidOperationException("本机执行器已改变，未接管");
        if (context.Host != null)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(15));
            await context.Host.CloseOnlineHoeingSendAsync(budget.Token);
            context.SendGateClosed = true;
        }
        ct.ThrowIfCancellationRequested();
        var boundary = await executor.CaptureExecutionBoundarySnapshotAsync();
        if (!boundary.Known)
            throw new InvalidOperationException("BGI 状态未知，未中断现有任务");
        EnsureHoeingAllowsCoordinatedStart(boundary);
        if (context.Host != null)
        {
            context.Plan = context.Host.PrepareOnlineHoeing(batch.Generation, boundary);
            if (!context.Plan.Ready) throw new InvalidOperationException(context.Plan.Reason ?? "原计划不能接管");
        }
        ct.ThrowIfCancellationRequested();
        CommandResult result;
        try { result = await executor.ExecuteSuspendAsync("联机批次 " + batch.BatchId, boundary); }
        finally { batch.TakeoverTicket = executor.TakeoverTicketSnapshot; }
        if (result.Status != "success") throw new InvalidOperationException(result.Message ?? "原任务接管未完成");
        ct.ThrowIfCancellationRequested();
        if (context.Plan?.ManagedRunId is not null
            && !context.Host!.ConfirmOnlineHoeingSuspend(batch.Generation, batch.TakeoverTicket, result.RawData))
            throw new InvalidOperationException("原计划与挂起回执身份不一致");
        if (!await executor.WaitTaskSlotSettledAsync("[联机开始]", AddLog, boundary.Active))
            throw new InvalidOperationException("原执行根退出尚未确认");
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>[A6] 抢占链响亮告警收口（ADR-2026-09-16）：用户可见日志 + 托盘气泡。
    /// 批次侧任一段最终失败（settle 中止 / 重试预算耗尽 / F11 冷却跳过）都必须用户可见，
    /// 不允许"每组一行执行失败然后无人知晓"。</summary>
    private void NotifyBatchLoud(string title, string message)
    {
        AddLog($"[告警] {message}");
        try
        {
            (System.Windows.Application.Current as App)?.ShowTrayBalloon(title, message);
        }
        catch
        {
            // 托盘不可用时静默（日志已保底）
        }
    }
}
