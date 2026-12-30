using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    // A normal stop owns this admission interval until its IPC result returns.
    // Otherwise a stop observed while idle could catch a newly admitted batch.
    private int _ordinaryStopInProgress;

    internal event Action? StopAllAutomationRequested;
    private readonly Dictionary<string, Task<CommandResult>> _handledAllStops = new(StringComparer.Ordinal);

    private static bool IsAllStop(RemoteCommand command) => command.Cmd == "stop"
        && command.Params?.GetValueOrDefault("stopScope")?.ToString() == "all";

    private async Task ExecuteUserStopAsync(List<string>? targets, bool broadcastAll = false, bool closeBgi = false)
    {
        CancelPendingCoordinatedBegin();
        var self = _config?.PlayerUid ?? "";
        var selected = (targets ?? []).Where(t => !string.IsNullOrEmpty(t)).Distinct().ToList();
        SupersedeRemotePurchaseResets(broadcastAll ? ["*"] : selected.Count == 0 ? [self] : selected);
        var stop = new RemoteCommand
        {
            Cmd = "stop", Sender = _config?.PlayerName ?? "", SenderUid = self,
            CommandId = "stop_" + Guid.NewGuid().ToString("N"),
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(2),
            Params = new() { ["stopScope"] = "all" }
        };
        if (closeBgi) stop.Params["closeBgi"] = "true";
        // Start locally before the first network await. The broadcast echo shares this command ID.
        var hadOrdinaryPending = _intentLifecycle.ReadOrdinaryPending() is { Closed: false };
        var local = IsExecutorMode && (broadcastAll || selected.Count == 0 || selected.Contains("*") || selected.Contains(self))
            ? StopLocalAsync() : Task.CompletedTask;
        try
        {
            var remote = IsObserverMode ? selected : selected.Where(t => t != self).ToList();
            // 本机先停；再以同一命令号撤销服务端尚未被本机轮询领取的指令。回声沿同一停止去重。
            if ((IsPotRoom || IsArtifactsPurchaseRoom || CurrentPurchaseGroup != null || hadOrdinaryPending) && IsExecutorMode
                && (selected.Count == 0 || selected.Contains(self)) && !remote.Contains(self))
                remote.Add(self);
            if (broadcastAll) remote = ["*"];
            if (remote.Count > 0)
            {
                stop.Target = remote;
                if (_signalRClient is { IsConnected: true } client)
                {
                    await client.SendRemoteCommandAsync(stop);
                    AddLog($"[联机停止] 已请求向目标成员发送全部停止，是否执行以成员回执为准；离线成员无法实时接收（命令={stop.CommandId}）");
                }
                else AddLog("控制连接不可用，远端停止未发送");
            }
        }
        catch (Exception ex) { AddLog($"[联机停止] 未能确认远端收到停止请求；请核对目标成员的停止结果（命令={stop.CommandId}）：{ex.Message}"); }
        finally { await local; }

        async Task StopLocalAsync()
        {
            // 本机先封住首轮同步前的旧请求；小号托管与团购报名分别撤销。
            if ((IsArtifactsPurchaseRoom || CurrentPurchaseGroup != null) && GetPurchaseState(true) is { } current)
                current.LastLocalStopUtc = DateTimeOffset.UtcNow;
            if (!broadcastAll && !selected.Contains("*") && _signalRClient is { IsControlRoomReady: true } client)
                ObserveOnlineTask(WithdrawOwnHolderRequestAsync(client), "本机停止撤销小号请求");
            var result = await ExecuteCommandWithHoeingStopAsync(stop);
            AddLog($"[联机停止] 本机停止结果：{result.Message}（命令={stop.CommandId}，状态={(result.ResponsibilityState == ResponsibilityState.Pending ? "待确认" : result.Status)}{(string.IsNullOrEmpty(result.ErrorCode) ? "" : "，原因码=" + result.ErrorCode)}）");
        }
    }

    private Task<CommandResult> ExecuteAllStopAsync(RemoteCommand command)
    {
        if (command.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return Task.FromResult(new CommandResult { ErrorCode = "request_expired", Message = "停止命令已过期，未执行" });
        TaskCompletionSource<CommandResult> completion;
        lock (_batchGate)
        {
            // The server echo may add an authoritative generation after the local stop has started.
            if (int.TryParse(command.Params?.GetValueOrDefault("hoeingStopGeneration")?.ToString(), out var generation))
                AdvanceCoordinatedResetFence(generation);
            if (!string.IsNullOrEmpty(command.CommandId)
                && _handledAllStops.TryGetValue(command.CommandId, out var existing)) return existing;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!string.IsNullOrEmpty(command.CommandId)) _handledAllStops[command.CommandId] = completion.Task;
            if (_handledAllStops.Count > 256)
            {
                var finished = _handledAllStops.FirstOrDefault(p => p.Value.IsCompleted);
                if (finished.Key is not null) _handledAllStops.Remove(finished.Key);
            }
        }
        _ = CompleteAsync();
        return completion.Task;

        async Task CompleteAsync()
        {
            try { completion.TrySetResult(await ExecuteAllStopCoreAsync(command)); }
            catch (Exception ex)
            {
                completion.TrySetResult(new() { ErrorCode = "stop_unconfirmed", Message = "全停止尚未确认：" + ex.Message,
                    ResponsibilityState = ResponsibilityState.Pending });
            }
        }
    }

    private async Task<CommandResult> ExecuteAllStopCoreAsync(RemoteCommand command)
    {
        if (!IsExecutorMode)
            return new() { ErrorCode = "observer_mode", Message = "遥控端不执行本机任务，停止需发送给对应执行端" };
        if (command.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return new() { ErrorCode = "request_expired", Message = "停止命令已过期，未执行" };
        if (IsPotRoom && _potWork is { RequestedAtUtc: { } newPotRequest } work && work.Identity == PotIdentity
            && DateTimeOffset.TryParse(command.Params?.GetValueOrDefault("potStopRequestedAtUtc")?.ToString(), out var potStop)
            && newPotRequest > potStop)
            return new() { ErrorCode = "pot_stop_target_changed", Message = "原罐子停止已被更新的任务请求取代" };
        var supersededResetId = command.Params?.GetValueOrDefault("supersededPurchaseResetId")?.ToString();
        var stoppedAt = DateTimeOffset.TryParse(command.Params?.GetValueOrDefault("purchaseStopRequestedAtUtc")?.ToString(),
            out var requestedStop) ? PurchaseResetTimestamp(requestedStop) : null;
        if (stoppedAt.HasValue && _purchaseState is { } purchase && purchase.Identity == PurchaseIdentity()
            && IsPurchaseStopOlderThanReset(purchase, supersededResetId, stoppedAt))
            return new() { ErrorCode = "purchase_stop_target_changed", Message = "旧团购停止已被更新的人工重置取代" };
        if (int.TryParse(command.Params?.GetValueOrDefault("purchaseStopGeneration")?.ToString(), out var purchaseGeneration)
            && _intentLifecycle.ArmedOnlineGeneration is { } latestPurchase && latestPurchase > purchaseGeneration
            && _purchaseState?.AutomaticHolderGeneration != latestPurchase
            && !(_purchaseState is { } renewed && renewed.Identity == PurchaseIdentity()
                && renewed.LastGeneration == latestPurchase && renewed.MatchesReplacedRegistration(purchaseGeneration))
            && (_purchaseState is not { } pendingReset || pendingReset.Identity != PurchaseIdentity()
                || !StopsCurrentPurchaseReset(pendingReset, supersededResetId, latestPurchase)))
            return new() { ErrorCode = "purchase_stop_target_changed", Message = "原团购停止已被更新的上线指令替代" };
        // A user Stop cannot depend on the lifetime of the driver being stopped.
        using var requestAuthority = TaskCenterDriveAuthority.EnterHostMaintenance();
        CancelWaitingAssistantRoomSwitch();
        CancelPendingCoordinatedBegin();
        OnlineHoeingBatch? batch;
        lock (_batchGate)
        {
            Interlocked.Increment(ref _ordinaryStopInProgress);
            batch = _activeBatch;
            var stopGeneration = batch?.Generation ?? 0;
            if (int.TryParse(command.Params?.GetValueOrDefault("hoeingStopGeneration")?.ToString(), out var remoteGeneration))
                stopGeneration = Math.Max(stopGeneration, remoteGeneration);
            AdvanceCoordinatedResetFence(stopGeneration);
        }
        try
        {
            if (IsChuanSanRoom) CancelLocalChuanSan();
            if (IsPotRoom) CancelLocalPot();
            CancelRoomOrchestrationPending("本机全停止", revokeOnline: true);
            CancelArtifactsPurchaseIntent();
            _intentLifecycle.OnManualCleared();
            _intentLifecycle.SealBaselineAfterManualClear(int.MaxValue);
            _resumeTimeoutTimer?.Dispose();
            _resumeTimeoutTimer = null;
            // Native cancellation must not wait on arbitration/store or network cleanup.
            var executionStop = GetStopExecutor().ExecuteAsync(command);
            var automationErrors = new List<string>();
            var cancelBatch = batch is null ? Task.CompletedTask : Task.Run(() => batch.Cancel());
            try { StopAllAutomationRequested?.Invoke(); }
            catch (Exception ex) { automationErrors.Add("自动流程撤销失败：" + ex.Message); }
            TaskCenterHost? host;
            lock (_taskCenterHostGate) host = _taskCenterHost;
            if (host is not null)
            {
                try { automationErrors.AddRange(await host.StopAllRunsForUserAsync()); }
                catch (Exception ex) { automationErrors.Add(ex.Message); }
            }
            var result = await executionStop;
            if (await Task.WhenAny(cancelBatch, Task.Delay(2000)) != cancelBatch)
                automationErrors.Add("联机批次取消回调尚未退出");
            else
            {
                try { await cancelBatch; }
                catch (Exception ex) { automationErrors.Add(ex.Message); }
            }
            if (automationErrors.Count > 0)
                return new() { ErrorCode = "automation_stop_pending", Message = result.Message + "；自动流程停止仍待确认："
                    + string.Join("；", automationErrors), ResponsibilityState = ResponsibilityState.Pending };
            ObserveOnlineTask(ReportStatusAsync(), "全停止状态上报");
            return result;
        }
        finally { Interlocked.Decrement(ref _ordinaryStopInProgress); }
    }

    private CommandExecutor GetStopExecutor()
    {
        lock (_batchGate)
        {
            if (_commandExecutor is { } executor) return executor;
            // Stopping remains available when normal initialization could not bind an executor.
            var path = string.IsNullOrWhiteSpace(_config?.BgiPath)
                ? System.IO.Path.Combine(ResolveConfiguredBgiDirectory(), "BetterGI.exe") : _config.BgiPath;
            _processMonitor ??= new BgiProcessMonitor(path, AddLog, BgiPackageUpdateService.TryLaunchWhileNotInstalling) { HideBgiOnLaunch = () => IsExecutorMode && HideBgi };
            return _commandExecutor ??= new CommandExecutor(_processMonitor, path, () => _externalClient, AddLog);
        }
    }

    private Dictionary<string, object> FreezeStopTargets(IEnumerable<string> targetUids,
        Dictionary<string, object>? parameters = null)
    {
        var result = parameters is null ? new Dictionary<string, object>() : new(parameters);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var uid in targetUids.Distinct(StringComparer.Ordinal))
        {
            if (uid == _config?.PlayerUid && IsExecutorMode)
            {
                lock (_batchGate)
                    expected[uid] = _activeBatch is { Start: not null } current ? current.BatchId : "";
            }
            else
            {
                var member = Members.FirstOrDefault(m => m.PlayerUid == uid);
                // Last completed results retain their ID for display, not execution authority.
                expected[uid] = member?.HoeingStartPhase is "registering" or "preparing" or "takeover" or "running"
                    or "stopping" or "aborted" or "cleaning" or "cleanup" or "cleanupPending"
                    ? member.HoeingBatchId ?? "" : "";
            }
        }
        result["hoeingBatchIds"] = expected;
        return result;
    }

    private async Task<CommandResult> ExecuteCommandWithHoeingStopAsync(RemoteCommand command)
    {
        if (!TryEnterConfigTransferOperation(command.Cmd, out var transferOperation))
        {
            return ConfigTransferRejectedResult();
        }
        using var configTransferOperation = transferOperation;
        if (command.Cmd is ("start_group" or "start_oneclick" or "start_bgi" or "hotkey_execute")
            && _localResetGate.CurrentCount == 0)
            return new CommandResult { ErrorCode = "reset_in_progress", Message = "正在完成状态重置，恢复完成后可重新启动联机" };
        if (command.Cmd is ("start_group" or "start_oneclick" or "start_bgi" or "hotkey_execute")
            && Volatile.Read(ref _ordinaryStopInProgress) > 0)
            return new CommandResult { ErrorCode = "stop_in_progress", Message = "正在完成停止，本次启动未发送" };
        if (IsAllStop(command)) return await ExecuteAllStopAsync(command);
        if (command.Cmd == "hotkey_execute" && command.Params?.GetValueOrDefault("hotkeyConfigName")?.ToString() == "SuspendHotkey"
            && (IsArtifactsPurchaseRoom || command.Params.ContainsKey("purchasePauseInstruction")))
            return await TogglePurchasePauseAsync(command);
        if (command.Cmd is ("start_group" or "start_oneclick" or "start_bgi" or "hotkey_execute"))
        {
            var executor = _commandExecutor;
            if (executor is null) return new CommandResult { Message = "本机执行器不可用" };
            var stopVersion = executor.CaptureStopVersion();
            var startVersion = executor.BeginManualStart();
            if (IsChuanSanRoom && command.Cmd is "start_group" or "start_oneclick" or "hotkey_execute") CancelLocalChuanSan();
            NoteRoomOrchestrationNewIntent("有更新的本机任务指令");
            var workAt = DateTimeOffset.UtcNow;
            ArtifactsPurchaseLocalState? sideWork = null;
            if (command.Cmd is "start_group" or "start_oneclick" or "hotkey_execute")
            {
                try { sideWork = await BeginPurchaseSideWorkAsync(workAt); }
                catch (OperationCanceledException)
                { return new() { ErrorCode = "not_current", Message = "核对期间原团购派工或停止状态已变化，未操作新任务" }; }
            }
            CommandResult? result = null;
            try
            {
                if (sideWork == null)
                    await CancelPurchaseForNewManualWorkAsync(includeWaiting: command.Cmd != "start_bgi");
                else
                {
                    if (_signalRClient is { } connection)
                        ObserveOnlineTask(PollArtifactsPurchaseRoomAsync(connection), "保留轮候并优先执行人工任务");
                    if (sideWork.PendingActionStops() is { Length: > 0 } stops)
                        await FinishStoppedPurchaseActionsAsync(sideWork, stops);
                }
                if (_taskCenterHost is { } host) await host.DrainCancelledPurchasePostAdmissionAsync();
                return result = await executor.ExecuteAsync(command, stopVersion, startVersion);
            }
            finally
            {
                if (sideWork != null) EndPurchaseSideWork(sideWork, workAt, result);
            }
        }
        if (command.Cmd != "stop")
            return _commandExecutor is not null
                ? await _commandExecutor.ExecuteAsync(command)
                : new CommandResult { Message = "本机执行器不可用" };

        object? value = null;
        var hasExactTarget = command.Params?.TryGetValue("hoeingBatchId", out value) == true;
        var expectedBatchId = hasExactTarget ? value?.ToString() ?? "" : "";
        lock (_batchGate)
        {
            if (_activeBatch is { Start: not null } active)
            {
                if (!hasExactTarget || !string.Equals(active.BatchId, expectedBatchId, StringComparison.Ordinal))
                    return new CommandResult
                    {
                        ErrorCode = "hoeing_stop_target_changed",
                        Message = "停止目标已变化，未影响当前联机批次"
                    };
                active.Cancel();
                return new CommandResult
                {
                    Status = "success",
                    Message = "已请求停止指定联机批次，正在确认任务退出并清理",
                    ResponsibilityState = ResponsibilityState.Pending
                };
            }
            if (!string.IsNullOrEmpty(expectedBatchId))
                return new CommandResult
                {
                    ErrorCode = "hoeing_stop_target_changed",
                    Message = "指定联机批次已退出，未停止其他任务"
                };
            _activeBatch?.Cancel(); // Retain legacy local sequence cancellation for its own target.
            Interlocked.Increment(ref _ordinaryStopInProgress);
        }
        try
        {
            if (IsChuanSanRoom) CancelLocalChuanSan();
            if (IsPotRoom) CancelLocalPot();
            CancelRoomOrchestrationPending("本机停止", revokeOnline: true);
            CancelArtifactsPurchaseIntent();
            _intentLifecycle.WithdrawOrdinaryPending();
            return _commandExecutor is not null
                ? await _commandExecutor.ExecuteAsync(command)
                : new CommandResult { Message = "本机执行器不可用" };
        }
        finally { Interlocked.Decrement(ref _ordinaryStopInProgress); }
    }

    private RemoteCommand FreezeLocalStop(RemoteCommand command)
    {
        if (command.Cmd != "stop") return command;
        command.Params = command.Params is null ? new() : new(command.Params);
        lock (_batchGate)
            command.Params["hoeingBatchId"] = _activeBatch is { Start: not null } current ? current.BatchId : "";
        return command;
    }
}
