using System.IO;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private readonly SemaphoreSlim _resetRequestGate = new(1, 1);
    // 刷新房间会重建卡片；以房间和 UID 保留正在等待的复位，null UID 表示全房间。
    private readonly List<(string ProfileId, string? Uid)> _pendingCardResets = [];

    private IDisposable BeginCardReset(string profileId, string? uid)
    {
        var target = (profileId, uid);
        lock (_pendingCardResets) _pendingCardResets.Add(target);
        InvokeOnUiThread(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
        return new ActionDisposable(() =>
        {
            lock (_pendingCardResets) _pendingCardResets.Remove(target);
            InvokeOnUiThread(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
        });
    }

    private bool CanStartCardTask(object? parameter)
    {
        if (parameter is not MemberViewModel member) return false;
        var profileId = IsOtherRoomCard(member) ? member.SourceRoomProfileId : RoomViewConfig?.ActiveRoomProfileId ?? "";
        lock (_pendingCardResets)
            return !_pendingCardResets.Contains((profileId, null)) && !_pendingCardResets.Contains((profileId, member.PlayerUid));
    }

    private bool RejectStartDuringCardReset(MemberViewModel member)
    {
        if (CanStartCardTask(member)) return false;
        AddLog($"[状态重置] {member.PlayerName} 正在复位，请等待复位结果后再启动任务");
        return true;
    }

    private readonly Dictionary<string, Task<CommandResult>> _handledStateResets = new(StringComparer.Ordinal);
    private string? _lastCoordinatedAdmissionContext;
    private int _lastCoordinatedAdmissionGeneration;

    private sealed record CoordinatedResetRoom(string Server, string RoomCode, string Uid);
    private readonly Dictionary<CoordinatedResetRoom, int> _coordinatedRoomResetFences = new();
    private CoordinatedResetRoom? _resetFenceRoom;

    private CoordinatedResetRoom? GetConfiguredResetRoom()
        => _config is { PlayerUid.Length: > 0 } config && !string.IsNullOrWhiteSpace(RoomCode)
            && Services.RoomServerAddress.TryNormalize(config.ServerUrl, out var server)
            ? new(server, RoomCode, config.PlayerUid) : null;

    // A process-local generation only has meaning in its authoritative server/room. Preserve
    // the previous room's fence on return and when replacing the transport for the same room.
    private void PublishCoordinatedResetFenceRoom(Services.SignalRClient client)
    {
        lock (_batchGate)
        {
            var room = GetConfiguredResetRoom();
            if (room is null || client.ControlContext != CurrentControlContext()
                || client.CurrentRoomCode != room.RoomCode || !Services.RoomServerAddress.Same(client.CurrentServerUrl, room.Server)) return;
            if (_resetFenceRoom == room) return;
            if (_resetFenceRoom is { } previous) _coordinatedRoomResetFences[previous] = _resetFenceGeneration;
            _resetFenceRoom = room;
            _resetFenceGeneration = _coordinatedRoomResetFences.GetValueOrDefault(room);
        }
    }

    private int ReadCoordinatedResetFence()
    {
        lock (_batchGate)
        {
            var room = GetConfiguredResetRoom();
            // A local stop issued while disconnected still fences only its saved room. That
            // room's stored value is also read before the next connection is published.
            return room is null ? 0 : room == _resetFenceRoom ? _resetFenceGeneration
                : _coordinatedRoomResetFences.GetValueOrDefault(room);
        }
    }

    private void AdvanceCoordinatedResetFence(int generation, string? expectedContext = null)
    {
        lock (_batchGate)
        {
            if (expectedContext is not null && expectedContext != CurrentControlContext()) return;
            if (GetConfiguredResetRoom() is not { } room) return;
            if (_resetFenceRoom == room)
                _resetFenceGeneration = Math.Max(_resetFenceGeneration, generation);
            else
                _coordinatedRoomResetFences[room] = Math.Max(_coordinatedRoomResetFences.GetValueOrDefault(room), generation);
        }
    }

    // Server generations distinguish a lagging local batch from a real successor.
    // Batch-id inequality alone cannot tell these two cases apart.
    internal static bool ResetTargetsSuccessor(string? activeBatchId, int activeGeneration,
        string? resetBatchId, int resetGeneration, int lastAcceptedGeneration = 0)
    {
        if (resetGeneration > 0 && resetGeneration < lastAcceptedGeneration) return true;
        if (activeBatchId is null) return false;
        if (string.Equals(activeBatchId, resetBatchId, StringComparison.Ordinal))
            return resetGeneration > 0 && resetGeneration != activeGeneration;
        return resetGeneration <= 0 || resetGeneration <= activeGeneration;
    }

    // Caller holds _batchGate. Core checks again after acquiring the reset gate.
    private bool IsCoordinatedResetStale(string? batchId, int generation)
    {
        var active = _activeBatch;
        var latest = _lastCoordinatedAdmissionContext == CurrentControlContext()
            ? _lastCoordinatedAdmissionGeneration : 0;
        return active?.Start is not null
            ? ResetTargetsSuccessor(active.BatchId, active.Generation, batchId, generation, latest)
            : generation > 0 && Math.Max(active?.Generation ?? 0, latest) > generation;
    }

    // A reset receipt can be evicted or lost while the executor is rebuilding BGI.
    // Re-authorize cleanup only for the same old batch; never reset a successor.
    internal static async Task ConfirmManualResetCleanupAsync(string resetId, string batchId,
        string selfUid, Func<string, string, Task> confirm,
        Func<Task<Services.CoordinatedBatchSnapshot?>> current,
        Func<string, int, string, string, Task<Services.CoordinatedBatchResetResult>> authorize)
    {
        try { await confirm(resetId, batchId); return; }
        catch
        {
            var state = await current();
            if (state is null || state.BatchId != batchId) return;
            var repairId = "reset_cleanup_" + Guid.NewGuid().ToString("N");
            var repair = await authorize(repairId, state.Generation, batchId, selfUid);
            if (repair.Reason == "stale_reset")
            {
                state = await current();
                if (state is null || state.BatchId != batchId) return;
                throw new IOException("服务端原批次清理身份仍未确认");
            }
            if (!repair.Found) return;
            if (repair.BatchId != batchId)
                throw new IOException("服务端返回了不同的清理批次");
            await confirm(repairId, batchId);
        }
    }

    private async Task ConfirmManualResetReceiptAsync(ManualResetCleanupReceipt receipt)
    {
        var resetClient = _signalRClient ?? throw new IOException("控制房间连接不可用");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        void RequireResetAuthority()
        {
            if (!ReferenceEquals(resetClient, _signalRClient) || !resetClient.IsControlRoomReady
                || !resetClient.SupportsCoordinatedStart || resetClient.ControlContext != receipt.ControlContext
                || receipt.ControlContext != CurrentControlContext())
                throw new IOException("控制房间身份或连接已变化，原批次清理尚未确认");
        }
        await ConfirmManualResetCleanupAsync(receipt.ResetId, receipt.BatchId, _config!.PlayerUid,
            async (id, batchId) =>
            {
                RequireResetAuthority();
                await resetClient.ConfirmCoordinatedResetCleanedAsync(id, batchId, budget.Token);
                RequireResetAuthority();
            },
            async () =>
            {
                RequireResetAuthority();
                var current = await resetClient.GetCurrentCoordinatedBatchAsync(budget.Token);
                RequireResetAuthority();
                if (current?.BatchId == receipt.BatchId && receipt.Generation > 0 && current.Generation != receipt.Generation)
                    throw new IOException("服务端原批次代次不一致，未重新授权清理");
                if (HasPurchaseResetContext && current is { ParticipantUids.Count: > 0 }
                    && !current.ParticipantUids.Contains(_config!.PlayerUid, StringComparer.Ordinal)) return null;
                return current;
            },
            async (id, generation, batchId, uid) =>
            {
                RequireResetAuthority();
                if (HasPurchaseResetContext && GetPurchaseState(create: true) is { } purchase)
                {
                    // 原批仅重办服务端清理授权。本机已确认物理复位，补办编号不能再重建 BGI。
                    purchase.MarkHandled(id);
                    SavePurchaseState(purchase);
                }
                var repair = await resetClient.ResetCoordinatedBatchAsync(id, [uid], generation, batchId, budget.Token);
                RequireResetAuthority();
                return repair;
            });
    }

    // Called only while the local reset gate is held, after physical and room
    // cleanup are both confirmed. It cannot run a completion action.
    private void CompleteLocalManualReset(OnlineHoeingBatch? batch, string? expectedBatchId)
    {
        lock (_batchGate) { if (!ReferenceEquals(_activeBatch, batch)) return; }
        if (batch is not null)
        {
            batch.CleanupConfirmed = true;
            RecordRoomOrchestrationPhase(batch, "cancelled", "人工重置已完成", settled: true);
            batch.MarkSettled(waitForCallbacks: false);
            _intentLifecycle.FinishCoordinatedBatch(batch.BatchId, "人工重置已完成");
        }
        lock (_batchGate)
        {
            if (!ReferenceEquals(_activeBatch, batch)) return;
            if (batch is not null)
            {
                batch.PendingManualResetCleanup = null;
                _settledHoeingBatchIds.Add(batch.BatchId);
                _activeBatch = null;
            }
            _lastHoeingBatchId = expectedBatchId;
            _lastHoeingStartPhase = "cancelled";
            _lastHoeingStartMessage = "联机状态已重置，可重新开始";
        }
    }

    private async Task RetryManualResetReceiptAsync(OnlineHoeingBatch batch, ManualResetCleanupReceipt receipt)
    {
        // Only send the old room receipt, never use the revoked batch authority
        // or touch BGI/host gates. Serialize with new explicit resets.
        if (!await _localResetGate.WaitAsync(0)) return;
        try
        {
            lock (_batchGate)
                if (!ReferenceEquals(_activeBatch, batch) || !ReferenceEquals(batch.PendingManualResetCleanup, receipt)
                    || !batch.LocalExecutionReleased) return;
            await ConfirmManualResetReceiptAsync(receipt);
            CompleteLocalManualReset(batch, receipt.BatchId);
            AddLog("[状态重置] 服务端原批次清理已补报确认，可以重新开始");
        }
        catch (Exception ex) { AddLog("[状态重置] 原批次复位清理仍待补报：" + ex.Message); }
        finally { _localResetGate.Release(); }
    }

    private bool HasPurchaseResetContext => _isArtifactsPurchaseRoom || CurrentPurchaseGroup != null
        || _config?.ActiveRoomProfile?.RoomType == Mistletoe.Shared.ControlRoomType.Purchase
        || _purchaseState is { IsPurchaseRoom: true } state && state.Identity == PurchaseIdentity();

    private (ArtifactsPurchaseLocalState State, PurchaseResetRecovery Recovery)? BeginLocalPurchaseReset(
        string? resetId, string? batchId, int generation, bool needsServerReset, long? requestedAt)
    {
        if (!HasPurchaseResetContext || GetPurchaseState(create: true) is not { } state) return null;
        var recovery = new PurchaseResetRecovery(resetId ?? "reset_" + Guid.NewGuid().ToString("N"), batchId, generation,
            requestedAt ?? System.Diagnostics.Stopwatch.GetTimestamp(), needsServerReset,
            OriginalEpoch: GetBoundTaskCenterClient()?.ServerEpoch ?? state.Round?.Epoch ?? state.Epoch);
        lock (_purchaseOnlineGate)
        {
            _purchaseOnlineCancellationVersion++;
            state.RearmHolderAfterReset = false;
            state.ResetWithdrawnGeneration = state.LastGeneration;
            state.LastPurchaseResetId = recovery.Id;
            state.LastPurchaseResetTimestamp = recovery.IntentTimestamp;
            if (state.ResetRecovery is { } older && older.Id != recovery.Id) state.MarkHandled(older.Id);
            state.ResetRecovery = recovery;
            if (state.Round is { } round) round.StopRequested = true;
            ArmManualPurchaseHolderRelease(state, recovery.Id, recovery.IntentTimestamp);
            RevokePurchaseState(state);
        }
        EnsurePurchaseTimer();
        return (state, recovery);
    }

    private bool IsCurrentPurchaseReset(ArtifactsPurchaseLocalState state, PurchaseResetRecovery recovery)
        => ReferenceEquals(state, _purchaseState) && state.Identity == PurchaseIdentity() && state.ResetRecovery?.Id == recovery.Id;

    private bool RecordPurchaseBgiRebuilt(ArtifactsPurchaseLocalState state, PurchaseResetRecovery recovery)
    {
        lock (_purchaseOnlineGate)
        {
            if (!IsCurrentPurchaseReset(state, recovery)) return false;
            state.ResetRecovery = state.ResetRecovery! with { BgiRebuilt = true };
            SavePurchaseState(state);
            return true;
        }
    }

    private bool CompleteLocalPurchaseReset(ArtifactsPurchaseLocalState state, PurchaseResetRecovery recovery, int baseline)
    {
        lock (_purchaseOnlineGate)
        {
            if (!IsCurrentPurchaseReset(state, recovery)) return false;
            if (state.Round is { } round)
            {
                // 物理重建证明旧作业退出，游戏是否已经退队仍单独核对。
                round.EverSubmitted |= round.Submitted || round.NeedsStopObservation;
                round.Submitted = round.NeedsStopObservation = false;
                round.StopRequested = true;
                round.TerminalKind = "groupCancelled";
                round.TerminalReason = "人工重置已确认旧 BGI 作业退出";
            }
            state.Ticket = state.ManagedRunId = state.ResumeJobId = state.SuspendedRawData = null;
            state.Epoch = null;
            state.StopVersion = null;
            state.TakeoverReady = state.TakeoverPrepared = state.TakeoverReleased = false;
            state.SendGateClosed = state.GateAttached = state.ReleaseStoppedTakeover = false;
            ArmManualPurchaseHolderRelease(state, recovery.Id, recovery.IntentTimestamp);
            state.ResetBgiGeneration = baseline;
            _intentLifecycle.SealBaselineAfterManualClear(baseline);
            _intentLifecycle.NotePurchaseMainReset(state.LastGeneration);
            QueuePurchaseHolderOnlineAfterReset((state, _purchaseOnlineCancellationVersion));
            var current = state.ResetRecovery!;
            state.ResetRecovery = current.NeedsServerReset || RoomSwitchBlocksRoomOperations
                ? current with { BgiRebuilt = true, ExecutionReady = true } : null;
            state.MarkHandled(recovery.Id);
            SavePurchaseState(state);
            return true;
        }
    }

    private void RecordPurchaseRoomResetConfirmed(string resetId)
    {
        lock (_purchaseOnlineGate)
        {
            if (_purchaseState is not { ResetRecovery: { } recovery } state || recovery.Id != resetId
                || !IsCurrentPurchaseReset(state, recovery)) return;
            state.ResetRecovery = recovery.ExecutionReady && !RoomSwitchBlocksRoomOperations
                ? null : recovery with { NeedsServerReset = false };
            if (recovery.ExecutionReady) state.MarkHandled(resetId);
            SavePurchaseState(state);
        }
    }

    private async Task ResumePendingPurchaseResetAsync(ArtifactsPurchaseLocalState state)
    {
        if (!await _purchaseResetResumeGate.WaitAsync(0)) return;
        try
        {
            if (_disposing || _localResetGate.CurrentCount == 0 || state.ResetRecovery is not { } recovery
                || !IsCurrentPurchaseReset(state, recovery)) return;
            if (!recovery.ExecutionReady)
            {
                if (_commandExecutor == null) return;
                if (GetBoundTaskCenterClient() is { ServerEpoch: { } epoch } peer)
                {
                    using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var fence = await peer.ReadStateContinuationStopFenceAsync(epoch, probe.Token);
                    if (fence?.PurchaseStopTimestamp is { } stopped && stopped >= recovery.IntentTimestamp)
                    {
                        lock (_purchaseOnlineGate)
                            if (IsCurrentPurchaseReset(state, recovery)) CancelArtifactsPurchaseIntent();
                        return;
                    }
                    if (!recovery.BgiRebuilt && fence != null && recovery.OriginalEpoch is { } original
                        && !CoordinatedBatchLoop.SameEpoch(epoch, original) && CommandExecutor.ProbeOriginalBgiProcess(original) == false)
                    {
                        if (!RecordPurchaseBgiRebuilt(state, recovery)) return;
                        recovery = recovery with { BgiRebuilt = true };
                    }
                }
                await ResetLocalExecutionStateCoreAsync(recovery.Id, recovery.BatchId, recovery.Generation,
                    pendingPurchaseReset: recovery);
                return;
            }
            // 本机已隔离旧作业。先按现有入口核对原切房，再续办当前档案的重置。
            if (_unconfirmedRoomSwitch is { } change)
            {
                if (!await RecheckAssistantRoomSwitchAsync(change.RequestId, () => IsCurrentPurchaseReset(state, recovery),
                        keepLocalPurchaseReset: true) || !IsCurrentPurchaseReset(state, recovery)) return;
                _intentLifecycle.SealBaselineAfterManualClear(state.ResetBgiGeneration ?? 0);
                _intentLifecycle.NotePurchaseMainReset(state.LastGeneration);
            }
            if (RoomSwitchBlocksRoomOperations) return;
            if (!recovery.NeedsServerReset)
            {
                RecordPurchaseRoomResetConfirmed(recovery.Id);
                return;
            }
            if (_signalRClient is not { } client || !PurchaseClientCurrent(client)
                || _config?.PlayerUid is not { Length: > 0 } uid) return;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var batch = await client.GetCurrentCoordinatedBatchAsync(budget.Token);
            if (!IsCurrentPurchaseReset(state, recovery) || !PurchaseClientCurrent(client)) return;
            // 补报只针对原目标；普通联机若已有更新的批次，不能拿旧重置去终止它。
            if (batch != null && batch.BatchId != recovery.BatchId && batch.Generation > recovery.Generation)
            {
                RecordPurchaseRoomResetConfirmed(recovery.Id);
                return;
            }
            var serverId = recovery.ServerRetryId ?? recovery.Id;
            var result = await client.ResetCoordinatedBatchAsync(serverId, [uid], batch?.Generation, batch?.BatchId, budget.Token);
            if (!PurchaseClientCurrent(client)) return;
            if (result.Reason == "stale_reset")
            {
                // 拒绝已经按原编号去重。新授权仍是同一次人工重置，重发原编号只会重复读到拒绝。
                lock (_purchaseOnlineGate)
                {
                    if (!IsCurrentPurchaseReset(state, recovery)) return;
                    var retryId = "reset_reconcile_" + Guid.NewGuid().ToString("N");
                    state.ResetRecovery = state.ResetRecovery! with { ServerRetryId = retryId };
                    state.LastPurchaseResetId = retryId;
                    // 本机已经复位，服务端这个补办编号不应再触发一次 BGI 重建。
                    state.MarkHandled(retryId);
                    SavePurchaseState(state);
                }
                return;
            }
            RecordPurchaseRoomResetConfirmed(recovery.Id);
        }
        catch (Exception ex) { ObservePurchaseError("状态重置尚待恢复，将继续补办：" + ex.Message); }
        finally { _purchaseResetResumeGate.Release(); }
    }

    internal static bool IsPurchaseStopOlderThanReset(ArtifactsPurchaseLocalState state, string? supersededResetId, long? stoppedAt)
        => state.LastPurchaseResetTimestamp is { } resetAt && stoppedAt is { } stopAt && stopAt < resetAt
            && state.LastPurchaseResetId != supersededResetId;

    internal static bool StopsCurrentPurchaseReset(ArtifactsPurchaseLocalState state, string? resetId, int generation)
        => resetId != null && resetId == state.LastPurchaseResetId
            && (state.ResetRecovery != null || state.RearmHolderAfterReset || state.ResetBgiGeneration.HasValue
                || state.HolderResetOnlineGeneration == generation);

    private static long? PurchaseResetTimestamp(DateTimeOffset? requestedAt)
    {
        if (requestedAt == null) return null;
        var elapsed = Math.Max(0, (DateTimeOffset.UtcNow - requestedAt.Value).TotalSeconds);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var requested = now - elapsed * System.Diagnostics.Stopwatch.Frequency;
        return (long)Math.Max(1, requested);
    }

    private static int ReadPurchaseResetBaseline(string? rawData)
    {
        if (string.IsNullOrEmpty(rawData)) return 0;
        try
        {
            using var data = System.Text.Json.JsonDocument.Parse(rawData);
            return data.RootElement.TryGetProperty("onlineGeneration", out var generation)
                && generation.ValueKind == System.Text.Json.JsonValueKind.Number
                && generation.TryGetInt32(out var baseline) ? baseline : 0;
        }
        catch (System.Text.Json.JsonException) { return 0; }
    }

    // A retransmitted reset joins its original operation, including while it is still running.
    // It must never restart BGI a second time after the user has started a new task.
    private Task<CommandResult> ResetLocalExecutionStateAsync(string? resetId = null, string? expectedBatchId = null,
        int expectedGeneration = 0) => RequestLocalExecutionResetAsync(resetId, expectedBatchId, expectedGeneration);

    private Task<CommandResult> RequestLocalExecutionResetAsync(string? resetId, string? expectedBatchId,
        int expectedGeneration, bool explicitPurchaseReset = false, bool needsPurchaseServerReset = false, long? requestedAt = null)
    {
        if (string.IsNullOrWhiteSpace(resetId))
            return ResetLocalExecutionStateCoreAsync(resetId, expectedBatchId, expectedGeneration,
                explicitPurchaseReset, needsPurchaseServerReset, requestedAt);
        if (HasPurchaseResetContext && GetPurchaseState(create: true) is { } state && state.IsHandled(resetId))
            return Task.FromResult(new CommandResult { Status = "success", Message = "原团购重置已恢复执行环境" });
        TaskCompletionSource<CommandResult> completion;
        lock (_resetAckGate)
        {
            if (_handledStateResets.TryGetValue(resetId, out var existing)) return existing;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _handledStateResets[resetId] = completion.Task;
            if (_handledStateResets.Count > 256)
            {
                var finished = _handledStateResets.FirstOrDefault(item => item.Value.IsCompleted);
                if (finished.Key is not null) _handledStateResets.Remove(finished.Key);
            }
        }
        _ = CompleteAsync();
        return completion.Task;

        async Task CompleteAsync()
        {
            try { completion.TrySetResult(await ResetLocalExecutionStateCoreAsync(resetId, expectedBatchId, expectedGeneration,
                explicitPurchaseReset, needsPurchaseServerReset, requestedAt)); }
            catch (Exception ex)
            {
                completion.TrySetResult(new() { ErrorCode = "reset_unconfirmed", Message = "状态重置未完成：" + ex.Message });
            }
        }
    }
}
