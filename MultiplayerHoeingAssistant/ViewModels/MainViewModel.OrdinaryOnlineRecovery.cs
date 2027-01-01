using System.Diagnostics;
using System.IO;
using System.Text.Json;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private readonly SemaphoreSlim _ordinaryOnlineReportGate = new(1, 1);
    private string? _ordinaryOnlineIssue;
    private sealed record OrdinaryRoomBinding(string Target, string InstanceId, string Connection);
    private volatile OrdinaryRoomBinding? _ordinaryRoomBinding;

    private async Task CacheOrdinaryRoomBindingAsync(SignalRClient client)
    {
        if (HasPurchaseResetContext || OrdinaryOnlineTarget() is not { } target || !ReferenceEquals(client, _signalRClient)
            || !client.IsControlRoomReady) return;
        var connection = client.DesktopControlContext;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var access = await client.ReadPurchaseRoomAccessAsync(budget.Token);
            if (access is { Joined: true, RoomInstanceId.Length: > 0 } && ReferenceEquals(client, _signalRClient)
                && client.IsControlRoomReady && client.DesktopControlContext == connection && OrdinaryOnlineTarget() == target)
                _ordinaryRoomBinding = new(target, access.RoomInstanceId, connection);
        }
        catch (Exception) { /* Optional identity cache; the original send path will query and verify again. */ }
    }

    private string? OrdinaryOnlineTarget()
    {
        if (_config is not { ObserverMode: false, PlayerUid.Length: > 0, ClientInstanceId.Length: > 0 } config
            || IsStandaloneMode || string.IsNullOrEmpty(RoomCode)
            || !RoomServerAddress.TryNormalize(config.ServerUrl, out var server)) return null;
        return JsonSerializer.Serialize(new { Server = server, RoomCode, config.PlayerUid, config.ClientInstanceId, MachineId = HostMachineIdentity.Current });
    }

    private void LoadOrdinaryOnlineRecord()
    {
        _intentLifecycle.LoadOrdinaryPending(new(Path.Combine(AssistantDataDirectory.ExecutionRoot, "ordinary-online-intent.json")),
            OrdinaryOnlineTarget(), ResolveConfiguredBgiDirectory());
        // Room purpose can first be learned during purchase preparation. If its
        // own durable state already exists, it is authoritative after a crash
        // before the provisional ordinary record was closed.
        if (_intentLifecycle.ReadOrdinaryPending() is { } pending && HasPurchaseResetContext
            && _purchaseState is { ReadFailed: false } purchase && purchase.Identity == PurchaseIdentity()
            && purchase.LastGeneration >= pending.Generation)
        {
            if (!purchase.Revoked && purchase.OnlineGeneration == pending.Generation)
                _intentLifecycle.TransferOrdinaryToPurchase(pending);
            else _intentLifecycle.WithdrawOrdinaryPending(pending);
        }
    }

    private OrdinaryOnlineOrigin? CaptureOrdinaryOnlineOrigin(bool local, DateTime? requestedAtUtc = null,
        long? timestamp = null, BgiEpoch? epoch = null, long? stopVersion = null, string? workflowRunId = null)
    {
        if (HasPurchaseResetContext || OrdinaryOnlineTarget() is not { } target) return null;
        var now = Stopwatch.GetTimestamp();
        var utc = DateTimeOffset.UtcNow;
        return new(target, ResolveConfiguredBgiDirectory(), IsPotRoom,
            local ? utc : requestedAtUtc is { } issued ? new DateTimeOffset(issued.ToUniversalTime()) : null,
            local ? now : timestamp, OrdinaryPendingOnlineIntent.ClockOrigin(now, utc.UtcDateTime.Ticks),
            local ? GetBoundTaskCenterClient()?.ServerEpoch : epoch, stopVersion, workflowRunId)
        {
            RoomInstanceId = _ordinaryRoomBinding is { } binding && binding.Target == target
                && (_signalRClient is not { IsControlRoomReady: true } client || client.DesktopControlContext == binding.Connection)
                ? binding.InstanceId : null
        };
    }

    private bool OrdinaryTargetMatches(OrdinaryPendingOnlineIntent pending)
        => pending.Origin.Target == OrdinaryOnlineTarget()
            && string.Equals(pending.Origin.BgiDirectory, ResolveConfiguredBgiDirectory(), StringComparison.OrdinalIgnoreCase)
            && (pending.Origin.RoomSwitchBgiPath is not { } path
                || string.Equals(path, _config?.BgiPath, StringComparison.OrdinalIgnoreCase));

    private bool OrdinaryOnlineMayProceed(OrdinaryPendingOnlineIntent pending)
        => !_disposing && CanEditConfiguration && !RoomSwitchBlocksRoomOperations && !RoomSwitchHasPendingRequest
            && Volatile.Read(ref _ordinaryStopInProgress) == 0 && _localResetGate.CurrentCount > 0
            && OrdinaryTargetMatches(pending) && _intentLifecycle.IsOrdinaryPendingCurrent(pending);

    private void ObserveOrdinaryIssue(string issue)
    {
        if (_ordinaryOnlineIssue == issue) return;
        _ordinaryOnlineIssue = issue;
        AddLog("[联机恢复] " + issue);
    }

    private async Task<OrdinaryOnlineStopDecision> VerifyOrdinaryStopAsync(OrdinaryPendingOnlineIntent pending,
        bool allowFirstLiveRegistration, CancellationToken ct)
    {
        if (!OrdinaryOnlineMayProceed(pending)) return OrdinaryOnlineStopDecision.Unknown;
        // 切房候场与开批都使用原登记的停止核验，等待队友时不提前拉起 BGI。
        if (_intentLifecycle.GetRoomChainOrigin(pending.Generation) is { OrdinarySwitch: not null, Registration: not null } chain)
        {
            var check = await CheckRoomOnlineContinuationAsync(pending.Generation, chain);
            if (!OrdinaryOnlineMayProceed(pending) || check.Pending || check.Fresh) return OrdinaryOnlineStopDecision.Unknown;
            return check.Epoch is null ? OrdinaryOnlineStopDecision.Stopped : OrdinaryOnlineStopDecision.Current;
        }
        if (pending.Origin.WorkflowRunId is { } flow)
        {
            var authorized = TaskCenterHost.ReadFlowRoomDependency(flow);
            if (authorized != true) return authorized == false ? OrdinaryOnlineStopDecision.Stopped : OrdinaryOnlineStopDecision.Unknown;
        }
        if (GetBoundTaskCenterClient() is not { ServerEpoch: { } epoch } peer
            || !peer.HasCapability(WorkflowStopAuthority.Capability))
        {
            if (allowFirstLiveRegistration && !_intentLifecycle.IsOrdinaryRestored(pending)
                && pending.Phase == OrdinaryOnlinePhase.WaitingDispatch && pending.Origin.StopVersion == null
                && (pending.Origin.Epoch == null || pending.Origin.IntentTimestamp == null)) return OrdinaryOnlineStopDecision.Current;
            // 双进程退出后的待派发请求不能等一个尚不存在的派工启动 BGI。只恢复执行通道以核对原停止记录，
            // 不发送游戏任务，也不改签原请求时间和停止版本。
            if (GetBoundTaskCenterClient() == null && OrdinaryOnlineMayProceed(pending)
                && (pending.Origin.Epoch == null || CommandExecutor.ProbeOriginalBgiProcess(pending.Origin.Epoch) == false))
            {
                using var maintenance = TaskCenterDriveAuthority.EnterHostMaintenance();
                await EnsureTaskCenterExecutionReadyCoreAsync(ct, requireLaunchPermission: () =>
                {
                    if (!OrdinaryOnlineMayProceed(pending)) throw new OperationCanceledException(ct);
                });
            }
            return OrdinaryOnlineStopDecision.Unknown; // 下一次同步在恢复后的通道读取原停止事实。
        }
        var fence = await peer.ReadStateContinuationStopFenceAsync(epoch, ct);
        if (fence is null || !OrdinaryOnlineMayProceed(pending) || !ReferenceEquals(peer, GetBoundTaskCenterClient())
            || WorkflowStopAuthority.Epoch(epoch) != WorkflowStopAuthority.Epoch(peer.ServerEpoch))
            return OrdinaryOnlineStopDecision.Unknown;
        return pending.CompareStop(epoch, fence, Stopwatch.GetTimestamp(), DateTime.UtcNow.Ticks,
            CommandExecutor.ProbeOriginalBgiProcess);
    }

    private async Task WithdrawOrdinaryAsync(OrdinaryPendingOnlineIntent pending, SignalRClient client, string connection,
        string reason)
    {
        if (!_intentLifecycle.WithdrawOrdinaryPending(pending, onlyWhileWaiting: true)) return;
        ObserveOrdinaryIssue(reason);
        if (pending.DispatchConnection != null && ReferenceEquals(client, _signalRClient) && client.IsControlRoomReady
            && client.DesktopControlContext == connection && OrdinaryTargetMatches(pending)
            && await client.ReportOnlineEventAsync(pending.Generation, false))
            _intentLifecycle.NoteOrdinaryWithdrawalConfirmed(pending);
    }

    // Called by the existing batch admission after its own checkpoint lookup.
    // A missing local checkpoint may recover this exact, still-registering
    // batch; it cannot turn a pending ordinary edge into a second batch.
    private async Task<bool> PrepareOrdinaryPendingForBatchAsync(CoordinatedBatchSnapshot start, string uid)
    {
        if (start.Source != "online" || !start.IntentGenerations.TryGetValue(uid, out var generation)
            || _intentLifecycle.ReadOrdinaryPending(generation) is not { } pending) return true;
        if (pending.Origin.Pot || pending.Phase == OrdinaryOnlinePhase.WaitingDispatch
            || pending.BatchId != null && pending.BatchId != start.BatchId) return false;
        if (_signalRClient is not { IsControlRoomReady: true } client || !OrdinaryOnlineMayProceed(pending)) return false;
        var connection = client.DesktopControlContext;
        if (!_intentLifecycle.IsOrdinaryRestored(pending) && _intentLifecycle.IsCurrentIntent(generation)
            && pending.DispatchConnection == connection)
        {
            // This is the normal, already-armed first admission, not a new
            // authorization after process loss. The batch uses the original
            // time/epoch/stop version and its existing BGI cold-start check.
            return true;
        }
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var access = await client.ReadPurchaseRoomAccessAsync(budget.Token);
            if (!ReferenceEquals(client, _signalRClient) || connection != client.DesktopControlContext
                || !OrdinaryOnlineMayProceed(pending)) return false;
            if (!access.Joined || pending.RoomInstanceId != null && pending.RoomInstanceId != access.RoomInstanceId
                || pending.DispatchConnection != connection && pending.RoomInstanceId == null) return false;
            if (pending.DispatchConnection != connection && pending.BatchId == null)
            {
                // control.batch.current is room-wide (it is also readable by
                // observers). A coincident UID/generation from another executor
                // is not our receipt. Require this instance's stable consumption.
                var receipt = await client.ReadRecoverableOnlineStateAsync(generation, budget.Token);
                if (receipt.State != "consumed" || pending.DispatchServerEpoch == null
                    || pending.DispatchServerEpoch != receipt.ServerEpoch) return false;
            }
            var stop = await VerifyOrdinaryStopAsync(pending, allowFirstLiveRegistration: false, budget.Token);
            if (stop == OrdinaryOnlineStopDecision.Stopped)
            {
                await WithdrawOrdinaryAsync(pending, client, connection, "原上线早于人工停止或原流程已撤回，不接管新任务");
                return true; // Existing admission rejects the now-revoked intent and settles the original batch.
            }
            if (stop != OrdinaryOnlineStopDecision.Current)
            {
                ObserveOrdinaryIssue("原批次待登记的停止事实暂未确认，保留原请求");
                return false;
            }
            if (!OrdinaryOnlineMayProceed(pending) || !ReferenceEquals(client, _signalRClient)
                || connection != client.DesktopControlContext
                || _intentLifecycle.BindOrdinaryBatch(pending, start.BatchId) is not { } bound
                || !_intentLifecycle.RestoreOrdinaryIntent(bound, start.BatchId)) return false;
            RestoreOrdinaryWorkflowOrigin(bound);
            return true;
        }
        catch (Exception ex)
        {
            ObserveOrdinaryIssue("原批次待登记事实暂不可核对：" + ex.Message);
            return false;
        }
    }

    // The existing pot-round journal takes over once the durable server receipt
    // identifies this generation. Preserve original time before clearing Armed;
    // a restart may not have re-armed the pending intent at all.
    private void NoteOrdinaryPotConsumed(string identity, int generation)
    {
        if (identity != PotIdentity || generation <= 0 || !IsExecutorMode) return;
        var pending = _intentLifecycle.ReadOrdinaryPending(generation);
        if (pending != null && (!OrdinaryTargetMatches(pending) || pending.Phase == OrdinaryOnlinePhase.WaitingDispatch)) return;
        var timestamp = pending?.Origin.IntentTimestamp ?? _intentLifecycle.ReadArmedIntentTimestamp(generation);
        if (timestamp is > 0 && timestamp <= Stopwatch.GetTimestamp()
            && (pending is null || pending.Origin.ClockOriginUtc is { } clock
                && Math.Abs((double)clock - OrdinaryPendingOnlineIntent.ClockOrigin(Stopwatch.GetTimestamp(), DateTime.UtcNow.Ticks))
                    <= TimeSpan.FromSeconds(5).Ticks))
            PotRoundWork.RememberOnlineIntent(identity, generation, timestamp.Value, pending: false);
        else PotRoundWork.ConfirmOnlineIntent(identity, generation);
        _intentLifecycle.NotePotRegistrationConsumed(generation);
    }

    private void RestoreOrdinaryWorkflowOrigin(OrdinaryPendingOnlineIntent pending)
    {
        if (_intentLifecycle.ArmedOnlineGeneration == pending.Generation)
            _workflowOnlineOrigin = pending.Origin.WorkflowRunId is { } run
                ? new(pending.Generation, run, CurrentControlContext()) : null;
    }

    private async Task ResumeOrdinaryOnlineAsync()
    {
        _intentLifecycle.FlushOrdinaryRecord();
        if (_intentLifecycle.ReadOrdinaryPending() is { } pending)
        {
            lock (_batchGate)
                if (pending.BatchId != null && _activeBatch is { IsAlive: true } active && active.BatchId == pending.BatchId) return;
            await ReportOrdinaryOnlineAsync(pending);
        }
        else if (_intentLifecycle.ReadOrdinaryWithdrawal() is { } withdrawn)
            await ReconcileOrdinaryWithdrawalAsync(withdrawn);
    }

    private static async Task<(string? State, string? Epoch)> ReadOrdinaryPotReceiptAsync(SignalRClient client,
        string room, int generation, bool legacyReceipt, CancellationToken ct)
    {
        var receipt = await client.ReadRecoverableOnlineStateAsync(generation, ct);
        if (receipt.State is "not_seen" or "consumed" or "superseded" or "withdrawn") return receipt;
        if (!legacyReceipt) return default;
        // Old servers can positively confirm the latest consumed generation,
        // but absence there never proves an earlier executor receipt was absent.
        var sync = await client.SyncPotAsync(new(room), ct);
        if (sync?.Accepted != true) return default;
        if (sync.ConsumedGeneration == generation) return ("consumed", null);
        if (sync.ConsumedGeneration > generation) return ("superseded", null);
        return default;
    }

    // A local stop is durable even if there was no control connection at that
    // instant. Retract only this original generation when its room reconnects;
    // never arm or replace the stopped request to obtain a receipt.
    private async Task ReconcileOrdinaryWithdrawalAsync(OrdinaryPendingOnlineIntent pending)
    {
        if (!await _ordinaryOnlineReportGate.WaitAsync(0)) return;
        try
        {
            if (_disposing || HasPurchaseResetContext || pending.Origin.Pot != IsPotRoom
                || !OrdinaryTargetMatches(pending) || _signalRClient is not { IsControlRoomReady: true } client) return;
            using var roomEffect = TryEnterAssistantRoomEffect();
            if (roomEffect is null) return;
            var connection = client.DesktopControlContext;
            bool Current() => !_disposing && !RoomSwitchBlocksRoomOperations && ReferenceEquals(client, _signalRClient)
                && client.IsControlRoomReady && client.DesktopControlContext == connection && OrdinaryTargetMatches(pending)
                && client.ControlContext == CurrentControlContext() && client.CurrentRoomCode == RoomCode
                && client.DesktopControlUid == _config?.PlayerUid && !HasPurchaseResetContext && pending.Origin.Pot == IsPotRoom
                && _intentLifecycle.ReadOrdinaryWithdrawal()?.Id == pending.Id;
            if (pending.RoomInstanceId == null && pending.DispatchConnection != connection) return;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var access = await client.ReadPurchaseRoomAccessAsync(budget.Token);
            if (!Current() || !access.Joined || pending.RoomInstanceId != null && pending.RoomInstanceId != access.RoomInstanceId) return;
            if (pending.Origin.Pot)
            {
                var receipt = await ReadOrdinaryPotReceiptAsync(client, RoomCode, pending.Generation, legacyReceipt: true, budget.Token);
                if (!Current()) return;
                if (receipt.State is "superseded" or "withdrawn" || pending.HasOriginalServerReplayProof(receipt.State, receipt.Epoch))
                {
                    _intentLifecycle.NoteOrdinaryWithdrawalConfirmed(pending);
                    return;
                }
                if (receipt.State != "consumed" && connection != pending.DispatchConnection) return;
            }
            else
            {
                var receipt = await client.ReadRecoverableOnlineStateAsync(pending.Generation, budget.Token);
                if (!Current()) return;
                if (receipt.State is "withdrawn" or "superseded" or "consumed" or "not_seen")
                {
                    _intentLifecycle.NoteOrdinaryWithdrawalConfirmed(pending);
                    return;
                }
                if (receipt.State != "pending" && pending.DispatchConnection != connection) return;
            }
            if (Current() && await client.ReportOnlineEventAsync(pending.Generation, false, Current) && Current())
                _intentLifecycle.NoteOrdinaryWithdrawalConfirmed(pending);
        }
        catch (Exception ex) { ObserveOrdinaryIssue("原上线已在本机撤回，服务端撤回待核对：" + ex.Message); }
        finally { _ordinaryOnlineReportGate.Release(); }
    }

    private async Task<bool> ReportOrdinaryOnlineAsync(OrdinaryPendingOnlineIntent pending, Func<bool>? resetStillCurrent = null)
    {
        if (!await _ordinaryOnlineReportGate.WaitAsync(0)) return false;
        try
        {
            if (!_disposing && !OrdinaryTargetMatches(pending))
            {
                _intentLifecycle.WithdrawOrdinaryPending(pending, onlyWhileWaiting: true);
                return false;
            }
            if (!OrdinaryOnlineMayProceed(pending) || resetStillCurrent?.Invoke() == false
                || _signalRClient is not { IsControlRoomReady: true } client) return false;
            using var roomEffect = TryEnterAssistantRoomEffect();
            if (roomEffect is null) return false;
            var connection = client.DesktopControlContext;
            var context = CurrentControlContext();
            var potStopVersion = Volatile.Read(ref _potStopVersion);
            bool transferredToPurchase = false;
            bool ConnectionCurrent() => !_disposing && !RoomSwitchBlocksRoomOperations && !RoomSwitchHasPendingRequest
                && ReferenceEquals(client, _signalRClient) && client.IsControlRoomReady
                && connection == client.DesktopControlContext && client.ControlContext == context && context == CurrentControlContext()
                && client.CurrentRoomCode == RoomCode && client.DesktopControlUid == _config?.PlayerUid
                && OrdinaryTargetMatches(pending);
            bool Current() => ConnectionCurrent() && resetStillCurrent?.Invoke() != false
                && potStopVersion == Volatile.Read(ref _potStopVersion) && Volatile.Read(ref _ordinaryStopInProgress) == 0
                && _localResetGate.CurrentCount > 0 && (transferredToPurchase || OrdinaryOnlineMayProceed(pending));
            if (!Current()) return false;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = budget.Token;
            var access = await client.ReadPurchaseRoomAccessAsync(ct);
            if (!Current() || !access.Joined) return false;
            if (pending.Origin.RoomSwitchBgiPath != null && string.IsNullOrWhiteSpace(access.RoomInstanceId))
            {
                ObserveOrdinaryIssue("原切房上线的房间实例暂不可核对，保留原请求");
                return false;
            }
            if (pending.RoomInstanceId != null && access.RoomInstanceId != pending.RoomInstanceId)
            {
                // The same number can name a replacement registration. It cannot
                // receive this old request or its withdrawal.
                if (_intentLifecycle.WithdrawOrdinaryPending(pending, onlyWhileWaiting: true))
                    ObserveOrdinaryIssue("原控制房间已被替换，未恢复旧上线请求");
                return false;
            }
            if (pending.DispatchConnection != null && pending.RoomInstanceId == null && pending.DispatchConnection != connection)
            {
                ObserveOrdinaryIssue("原房间实例未确认，保留待核对的上线结果");
                return false;
            }
            if (pending.DispatchConnection != null && (HasPurchaseResetContext || pending.Origin.Pot != IsPotRoom))
            {
                ObserveOrdinaryIssue("原上线已进入登记流程，等待确认原房间用途，不将旧编号用于其他业务");
                return false;
            }

            // A current matching batch is stronger than a lost registration ACK.
            // Do not re-report the edge; hand it to the existing batch replay path.
            async Task<bool> ReplayOriginalBatchAsync()
            {
                var batch = await client.GetCurrentCoordinatedBatchAsync(ct);
                if (!Current()) return false;
                if (batch is not { Source: "online" } || _config?.PlayerUid is not { } uid
                    || batch.IntentGenerations.GetValueOrDefault(uid) != pending.Generation
                    || pending.BatchId != null && pending.BatchId != batch.BatchId) return false;
                if (batch.CleanupComplete || batch.Members.Any(m => m.Uid == uid && m.Stage == "cleaned"))
                    _intentLifecycle.NoteOrdinaryBatchTerminal(batch.BatchId, pending.Generation, serverConfirmedConsumption: true);
                else
                    ObserveOnlineTask(OnCoordinatedBatchStartAsync(batch), "接续原上线已受理的联机批次");
                return true;
            }
            if (pending.BatchId != null && !pending.Origin.Pot && client.SupportsCoordinatedStart)
            {
                if (await ReplayOriginalBatchAsync()) return true;
                if (!Current()) return false;
                ObserveOrdinaryIssue("原上线已形成批次，等待原批次记录恢复；不重新开锄");
                return false;
            }

            var stop = await VerifyOrdinaryStopAsync(pending, allowFirstLiveRegistration: true, ct);
            if (!Current()) return false;
            if (stop == OrdinaryOnlineStopDecision.Stopped)
            {
                await WithdrawOrdinaryAsync(pending, client, connection, "原上线请求已被更新的停止或流程撤销");
                return false;
            }
            if (stop != OrdinaryOnlineStopDecision.Current)
            {
                ObserveOrdinaryIssue("原上线请求的 BGI 停止事实暂未确认，等待原执行端恢复");
                return false;
            }

            var pot = pending.Origin.Pot || IsPotRoom;
            string? serverEpoch = null;
            bool stableReplay = false;
            if (pot)
            {
                if (!IsPotRoom || !client.SupportsPot) return false;
                var receipt = await ReadOrdinaryPotReceiptAsync(client, RoomCode, pending.Generation,
                    legacyReceipt: pending.DispatchConnection != null, ct);
                if (!Current()) return false;
                serverEpoch = receipt.Epoch;
                if (pending.Phase == OrdinaryOnlinePhase.WaitingDispatch && receipt.State is ("consumed" or "superseded" or "withdrawn"))
                {
                    ObserveOrdinaryIssue("尚未派发的罐子编号与服务端历史报名冲突，未借用旧批次");
                    return false;
                }
                if (receipt.State == "consumed")
                {
                    NoteOrdinaryPotConsumed(PotIdentity, pending.Generation);
                    return true;
                }
                if (receipt.State is "superseded" or "withdrawn")
                {
                    _intentLifecycle.WithdrawOrdinaryPending(pending);
                    _intentLifecycle.NoteOrdinaryWithdrawalConfirmed(pending);
                    return false;
                }
                stableReplay = pending.HasOriginalServerReplayProof(receipt.State, receipt.Epoch);
            }
            else
            {
                // Ordinary hoeing recovery-state lookup preserves the old legacy
                // first submission, but a missing receipt on a different server
                // process/unsupported server never proves the old write was absent.
                string? serverState = null;
                try { (serverState, serverEpoch) = await client.ReadRecoverableOnlineStateAsync(pending.Generation, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { ObserveOrdinaryIssue("服务端上线收据暂不可读：" + ex.Message); }
                if (!Current()) return false;
                if (serverState is not ("pending" or "consumed" or "withdrawn" or "superseded" or "not_seen")) serverEpoch = null;
                if (pending.Phase == OrdinaryOnlinePhase.WaitingDispatch && serverState is ("pending" or "consumed" or "withdrawn" or "superseded"))
                {
                    ObserveOrdinaryIssue("尚未派发的本机编号与服务端历史登记冲突，未借用旧批次或生成另一编号");
                    return false;
                }
                if (pending.Origin.RoomSwitchBgiPath != null && pending.Phase == OrdinaryOnlinePhase.WaitingDispatch
                    && (serverState != "not_seen" || string.IsNullOrWhiteSpace(serverEpoch)))
                {
                    ObserveOrdinaryIssue("切房首报前未核实原服务端收据，保留原编号等待重试");
                    return false;
                }
                if (serverState is "withdrawn" or "superseded")
                {
                    if (_intentLifecycle.WithdrawOrdinaryPending(pending, onlyWhileWaiting: true))
                        _intentLifecycle.NoteOrdinaryWithdrawalConfirmed(pending);
                    return false;
                }
                if (serverState == "consumed")
                {
                    if (pending.DispatchServerEpoch != null && pending.DispatchServerEpoch != serverEpoch) return false;
                    // The server consumed the exact stable registration. Check
                    // whether its batch is still current before closing the edge.
                    if (client.SupportsCoordinatedStart && await ReplayOriginalBatchAsync()) return true;
                    if (!Current()) return false;
                    _intentLifecycle.NoteOrdinaryBatchTerminal(null, pending.Generation, serverConfirmedConsumption: true);
                    ObserveOrdinaryIssue("服务端已消费原上线编号，不重新开锄");
                    return true;
                }
                stableReplay = pending.HasOriginalServerReplayProof(serverState, serverEpoch);
                if (pending.Origin.RoomSwitchBgiPath != null && pending.DispatchConnection != null)
                {
                    // 旧回执只能证明曾经登记。换连接或漏收过期通知后，只有原服务端仍认这份待办、
                    // 且本执行端在原房间没有有效报名或未结批次，才能补报原号。
                    if (!stableReplay || serverState != "pending" && pending.Phase == OrdinaryOnlinePhase.Registered)
                    {
                        ObserveOrdinaryIssue("原切房上线登记暂未确认，等待原房间回执");
                        return false;
                    }
                    if (access.Busy)
                    {
                        // 正常等人时不重复记账，否则每轮心跳都会重置命令防抖时间。
                        if (serverState != "pending") return false;
                        if (_intentLifecycle.IsReportConfirmed(pending.Generation)) return true;
                        if (!_intentLifecycle.RestoreOrdinaryIntent(pending)) return false;
                        _intentLifecycle.NoteReportDelivered(pending.Generation);
                        return true;
                    }
                    if (_config is not { } config) return false;
                    var snapshot = await client.ReadConfirmedRoomSnapshotAsync(config.PlayerUid, config.ClientInstanceId, ct);
                    if (!Current() || snapshot?.Players?.SingleOrDefault(p => p.Online && p.PlayerUid == config.PlayerUid)
                        is not { OnlineReady: false }) return false;
                }
                else if (pending.Phase == OrdinaryOnlinePhase.Registered && pending.DispatchConnection == connection
                    && !_intentLifecycle.IsOrdinaryRestored(pending) && _intentLifecycle.PendingOnlineReportGen == 0)
                    return true;
            }
            if (!pending.CanSendOn(connection, stableReplay))
            {
                ObserveOrdinaryIssue("原上线可能已送达旧连接，暂未确认原服务端受理或消费结果，不重开任务");
                return false;
            }
            if (!Current() || !_intentLifecycle.RestoreOrdinaryIntent(pending)) return false;
            RestoreOrdinaryWorkflowOrigin(pending);
            var generation = pending.Generation;
            bool StillReporting() => Current() && _intentLifecycle.ArmedOnlineGeneration == generation;
            // SignalR performs its usual purchase-purpose preparation first, then
            // calls this immediately before the first control-room online write.
            bool BeforeWriting()
            {
                if (!StillReporting()) return false;
                if (HasPurchaseResetContext)
                {
                    lock (_purchaseOnlineGate)
                    {
                        if (_purchaseState is not { Revoked: false } purchase || purchase.Identity != PurchaseIdentity()
                            || purchase.OnlineGeneration != generation || !SavePurchaseState(purchase)
                            || !_intentLifecycle.TransferOrdinaryToPurchase(pending)) return false;
                        transferredToPurchase = true;
                        return true;
                    }
                }
                return _intentLifecycle.TryMarkOrdinaryDispatch(pending, connection, access.RoomInstanceId,
                    serverEpoch, stableReplay, IsPotRoom);
            }
            var ok = await client.ReportOnlineEventAsync(generation, true, StillReporting, BeforeWriting,
                intentTimestamp: pending.Origin.IntentTimestamp, ct: ct);
            if (!ConnectionCurrent()) return false;
            if (ok && !transferredToPurchase && _intentLifecycle.OrdinaryDispatchWasWithdrawn(pending))
            {
                if (await client.ReportOnlineEventAsync(generation, false))
                    _intentLifecycle.NoteOrdinaryWithdrawalConfirmed(pending);
                return false;
            }
            if (ok && IsPotRoom && potStopVersion == Volatile.Read(ref _potStopVersion)
                && resetStillCurrent?.Invoke() != false)
            {
                NoteOrdinaryPotConsumed(PotIdentity, generation);
                return true;
            }
            if (!_intentLifecycle.IsCurrentIntent(generation) || resetStillCurrent?.Invoke() == false)
            {
                if (ok && (potStopVersion != Volatile.Read(ref _potStopVersion) || !IsPotRoom))
                    await client.ReportOnlineEventAsync(generation, false);
                return false;
            }
            if (ok)
            {
                _intentLifecycle.NoteReportDelivered(generation);
                _ordinaryOnlineIssue = null;
            }
            else
            {
                _intentLifecycle.NoteReportPending(generation);
                ObserveOrdinaryIssue($"原上线登记尚未确认，保留同一请求（登记号={generation}）");
            }
            return ok;
        }
        catch (Exception ex)
        {
            if (!_disposing) ObserveOrdinaryIssue("原上线登记或收据暂不可核对：" + ex.Message);
            return false;
        }
        finally { _ordinaryOnlineReportGate.Release(); }
    }
}
