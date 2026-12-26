using System.IO;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private readonly SemaphoreSlim _resetRequestGate = new(1, 1);
    private long _localResetVersion;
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
    private readonly Dictionary<string, string> _pendingPurchaseResets = new(StringComparer.Ordinal);
    // 单独记录真正的人工撤回，较早重置开始执行也会更新轮询版本，不能据此丢弃较晚重置。
    private int _purchaseWithdrawalVersion;

    // 操作发起端还未取得服务端授权时，重试仅对原目标有效。更新的人工指令可按成员撤回。
    private void SupersedeRemotePurchaseResets(IEnumerable<string> targets)
    {
        var withdrawn = targets.ToHashSet(StringComparer.Ordinal);
        lock (_pendingPurchaseResets)
        {
            foreach (var uid in withdrawn)
            {
                if (uid == "*") { _pendingPurchaseResets.Clear(); break; }
                _pendingPurchaseResets.Remove(uid);
            }
        }
        lock (_purchaseOnlineGate)
        {
            if (_purchaseState is not { ResetRecovery: { ResetAll: true, NeedsServerReset: true } pending } state
                || state.Identity != PurchaseIdentity()) return;
            var remaining = pending.RemainingTargets ?? _config?.TeamUids.ToArray() ?? [];
            var kept = remaining.Where(uid => !withdrawn.Contains("*") && !withdrawn.Contains(uid)).ToArray();
            if (remaining.Length == kept.Length) return;
            state.ResetRecovery = pending with { RemainingTargets = kept };
            SavePurchaseState(state);
        }
    }

    private IDisposable TrackPurchaseReset(string resetId, IReadOnlyList<string> targets)
    {
        var members = (targets.Contains("*") ? _config?.TeamUids ?? [] : targets).Distinct(StringComparer.Ordinal).ToArray();
        SupersedeRemotePurchaseResets(members);
        lock (_pendingPurchaseResets)
            foreach (var uid in members) _pendingPurchaseResets[uid] = resetId;
        return new ActionDisposable(() =>
        {
            lock (_pendingPurchaseResets)
                foreach (var uid in members)
                    if (_pendingPurchaseResets.GetValueOrDefault(uid) == resetId) _pendingPurchaseResets.Remove(uid);
        });
    }

    private string[] CurrentPurchaseResetTargets(string resetId)
    {
        lock (_pendingPurchaseResets)
            return _pendingPurchaseResets.Where(pair => pair.Value == resetId).Select(pair => pair.Key).ToArray();
    }

    private async Task RetryRemotePurchaseResetAsync(string resetId, string batchId, int generation, Func<bool> inOriginalRoom, bool onlineAfterReset)
    {
        var requestId = resetId;
        while (inOriginalRoom() && CurrentPurchaseResetTargets(resetId).Length != 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (!inOriginalRoom() || !HasPurchaseResetContext) return;
            if (_signalRClient is not { } client || !PurchaseRoomConnectionCurrent(client)) continue;
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var batch = await client.GetCurrentCoordinatedBatchAsync(budget.Token);
                if (!inOriginalRoom() || !PurchaseRoomConnectionCurrent(client)) continue;
                var current = CurrentPurchaseResetTargets(resetId);
                if (current.Length == 0) return;
                if (batch is { CleanupComplete: false } && batch.BatchId != batchId && batch.Generation > generation)
                {
                    current = current.Except(batch.ParticipantUids, StringComparer.Ordinal).ToArray();
                    if (current.Length == 0) return;
                }
                var receipt = await client.ResetCoordinatedBatchAsync(requestId, current, batch?.Generation, batch?.BatchId, budget.Token, onlineAfterReset);
                if (receipt.Reason == "stale_reset") { requestId = "reset_" + Guid.NewGuid().ToString("N"); continue; }
                AddLog("[状态重置] 服务端已受理补办请求，等待各目标成员同步并执行复位");
                return;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
                or InvalidOperationException or System.Net.Http.HttpRequestException)
            { ObservePurchaseError("原房间成员重置仍待补办：" + ex.Message); }
        }
    }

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
            var repairId = $"reset_cleanup_{Guid.NewGuid():N}_{resetId}";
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
                if (HasPurchaseResetContext && (current is { CleanupComplete: true }
                    || current is { ParticipantUids.Count: > 0 }
                        && !current.ParticipantUids.Contains(_config!.PlayerUid, StringComparer.Ordinal))) return null;
                return current;
            },
            async (id, generation, batchId, uid) =>
            {
                RequireResetAuthority();
                // 补办原普通批次的清理授权，不重复执行或确认团购重置。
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

    private bool HasPurchaseResetContext => !IsChuanSanRoom && !IsPotRoom && (_isArtifactsPurchaseRoom || CurrentPurchaseGroup != null
        || _config?.ActiveRoomProfile?.RoomType == Mistletoe.Shared.ControlRoomType.Purchase
        || _purchaseState is { IsPurchaseRoom: true } state && state.Identity == PurchaseIdentity());

    internal sealed record PurchaseResetChoice(string Scope, string Label, string Tip, string[] Targets);

    internal PurchaseResetChoice[] CapturePurchaseResetChoices(string uid)
    {
        var view = _purchaseView;
        var roster = (view is { Members.Count: > 0 } ? view.Members.Select(m => m.Uid)
            : _config?.TeamUids ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var settings = CurrentPurchaseSettings;
        var holderUids = view is { Ended: false, BatchId.Length: > 0 }
            ? view.Members.Where(m => m.Role == "holder").Select(m => m.Uid).ToArray() : settings?.HolderUids.ToArray();
        if (holderUids is not { Length: >= 3 } || holderUids.Length >= roster.Length
            || holderUids.Any(u => !roster.Contains(u, StringComparer.Ordinal))) holderUids = null;
        var holders = holderUids == null ? [] : roster.Where(u => holderUids.Contains(u, StringComparer.Ordinal)).ToArray();
        var mains = holderUids == null ? [] : roster.Except(holders, StringComparer.Ordinal).ToArray();
        const string mainTip = "清除主号旧报名，在线主号复位并确认回到单人世界后等待新的上线；离线主号仅在原任务未结清时补办清理。";
        const string holderTip = "占位小号复位后确认旧任务退出并回到单人世界，再自动上线待命；离线小号恢复连接后补办。";
        const string allTip = "清除所选成员旧团购状态，复位并确认回到单人世界。主号等待重新上线，离线主号仅补办未结清任务；占位小号恢复待命。";
        var memberName = Members.FirstOrDefault(m => m.PlayerUid == uid)?.PlayerName;
        return
        [
            new("member", string.IsNullOrWhiteSpace(memberName) ? "仅重置当前成员" : $"仅重置当前成员（{memberName}）",
                holderUids == null ? allTip : holders.Contains(uid) ? holderTip : mainTip, [uid]),
            new("mains", $"重置全部主号（{mains.Length} 人）", mainTip, mains),
            new("holders", $"重置全部占位小号（{holders.Length} 人）", holderTip, holders),
            new("all", $"重置全房成员（{roster.Length} 人）", allTip, roster)
        ];
    }

    private (ArtifactsPurchaseLocalState State, PurchaseResetRecovery Recovery)? BeginLocalPurchaseReset(
        string? resetId, string? batchId, int generation, bool needsServerReset, long? requestedAt, bool resetAll, bool onlineAfterReset)
    {
        if (!HasPurchaseResetContext || GetPurchaseState(create: true) is not { } state) return null;
        var recovery = new PurchaseResetRecovery(resetId ?? "reset_" + Guid.NewGuid().ToString("N"), batchId, generation,
            requestedAt ?? System.Diagnostics.Stopwatch.GetTimestamp(), needsServerReset,
            OriginalEpoch: GetBoundTaskCenterClient()?.ServerEpoch ?? state.Round?.Epoch ?? state.Epoch, ResetAll: resetAll,
            RemainingTargets: resetAll ? CurrentPurchaseResetTargets(resetId ?? "") : null, OnlineAfterReset: onlineAfterReset);
        lock (_purchaseOnlineGate)
        {
            _purchaseOnlineCancellationVersion++;
            state.RearmHolderAfterReset = false;
            state.RearmMainAfterReset = false;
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

    // 旧执行环境已经清空；持久化这一边界，后续退队失败只补办游戏清理，不再停止或重建 BGI。
    private bool RecordPurchaseExecutionIsolated(ArtifactsPurchaseLocalState state, PurchaseResetRecovery recovery, int baseline)
    {
        lock (_purchaseOnlineGate)
        {
            if (!IsCurrentPurchaseReset(state, recovery)) return false;
            if (state.Round is { } round)
            {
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
            state.ResetBgiGeneration = baseline;
            _intentLifecycle.SealBaselineAfterManualClear(baseline);
            _intentLifecycle.NotePurchaseMainReset(state.LastGeneration);
            state.ResetRecovery = state.ResetRecovery! with { BgiRebuilt = true, WorldCleanupBaseline = baseline };
            SavePurchaseState(state);
            return true;
        }
    }

    private bool CompleteLocalPurchaseReset(ArtifactsPurchaseLocalState state, PurchaseResetRecovery recovery, int baseline)
    {
        lock (_purchaseOnlineGate)
        {
            if (!IsCurrentPurchaseReset(state, recovery)) return false;
            if (state.ResetRecovery!.WorldCleanupBaseline == null && !RecordPurchaseExecutionIsolated(state, recovery, baseline)) return false;
            ArmManualPurchaseHolderRelease(state, recovery.Id, recovery.IntentTimestamp);
            QueuePurchaseHolderOnlineAfterReset((state, _purchaseOnlineCancellationVersion));
            var current = state.ResetRecovery!;
            state.ResetRecovery = current.NeedsServerReset || RoomSwitchBlocksRoomOperations
                ? current with { BgiRebuilt = true, ExecutionReady = true } : null;
            state.CompletedPurchaseResetId = recovery.Id;
            state.MarkHandled(recovery.Id);
            SavePurchaseState(state);
            return true;
        }
    }

    // 主号和小号走同一退队入口，不依赖原轮次或角色。仅对仍获授权的本机重置执行。
    private async Task<CommandResult> CompletePurchaseResetWorldAsync(ArtifactsPurchaseLocalState state,
        PurchaseResetRecovery recovery, int baseline)
    {
        bool Current() => !_disposing && IsCurrentPurchaseReset(state, recovery);
        CommandResult Pending(string reason) => new()
        {
            ErrorCode = "purchase_world_reset_pending", ResponsibilityState = ResponsibilityState.Pending,
            Message = "旧执行已清空，游戏退队待确认，将继续核对：" + reason
        };
        if (!Current()) return SupersededPurchaseReset();
        if (GetBoundTaskCenterClient() is not { ServerEpoch: { } epoch } ext
            || _config?.PlayerUid is not { Length: > 0 } uid) return Pending("BGI 执行通道尚未就绪");
        bool SamePeer() => ReferenceEquals(ext, GetBoundTaskCenterClient()) && CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch);
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(36));
            async Task<CommandResult?> CheckFenceAsync(long? expectedVersion = null)
            {
                var fence = await ext.ReadStateContinuationStopFenceAsync(epoch, budget.Token);
                if (!Current()) return SupersededPurchaseReset();
                if (fence == null || !SamePeer()) return Pending("停止状态或 BGI 进程身份尚未确认");
                if (!PurchaseIntentSurvivesStop(recovery.IntentTimestamp, expectedVersion, fence))
                {
                    lock (_purchaseOnlineGate)
                        if (Current()) CancelArtifactsPurchaseIntent();
                    return SupersededPurchaseReset();
                }
                return null;
            }
            var initialFence = await ext.ReadStateContinuationStopFenceAsync(epoch, budget.Token);
            if (!Current()) return SupersededPurchaseReset();
            if (initialFence == null || !SamePeer()) return Pending("停止状态或 BGI 进程身份尚未确认");
            if (!PurchaseIntentSurvivesStop(recovery.IntentTimestamp, null, initialFence))
            {
                lock (_purchaseOnlineGate)
                    if (Current()) CancelArtifactsPurchaseIntent();
                return SupersededPurchaseReset();
            }
            var probe = await ext.SendCommandAsync("ext.artifactsGroupPurchasing.solo", null, TimeSpan.FromSeconds(3), budget.Token);
            if (!Current()) return SupersededPurchaseReset();
            if (!SamePeer() || probe is not { Success: true, Data.Length: > 0 }) return Pending("游戏状态暂不可读");
            using var evidence = System.Text.Json.JsonDocument.Parse(probe.Data);
            var hud = evidence.RootElement;
            if (!hud.TryGetProperty("solo", out var solo) || solo.ValueKind is not (System.Text.Json.JsonValueKind.True
                    or System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.Null)
                || !hud.TryGetProperty("liveGameWindow", out var live)
                || live.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                return Pending("游戏状态回执缺少有效证据");
            var noGame = solo.ValueKind == System.Text.Json.JsonValueKind.Null && !live.GetBoolean()
                && !StartupFlowRunner.IsGameRunning(strict: true, includeCloud: true);
            if (solo.ValueKind != System.Text.Json.JsonValueKind.True && !noGame)
            {
                // 旧接口会建立独占执行根、复验 UID 和停止版本，并在实际退队后复验稳定单人 HUD。
                // 不携带占位轮次上下文：人工重置明确要求当前账号退出多人，不限原主号世界。
                if (await CheckFenceAsync(initialFence.Version) is { } rejected) return rejected;
                var result = await ext.SendCommandAsync("ext.artifactsGroupPurchasing.releaseAfterManualAction", new
                {
                    uid, bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                    expectedStopVersion = initialFence.Version
                }, TimeSpan.FromSeconds(28), budget.Token);
                if (!Current()) return SupersededPurchaseReset();
                if (!SamePeer() || result is not { Success: true, Data.Length: > 0 })
                    return Pending(result.ErrorMessage ?? result.ErrorCode ?? "尚未确认已返回单人世界");
                using var released = System.Text.Json.JsonDocument.Parse(result.Data);
                if (!released.RootElement.TryGetProperty("solo", out var confirmed) || confirmed.ValueKind != System.Text.Json.JsonValueKind.True)
                    return Pending("退队回执未确认单人世界");
            }
            if (await CheckFenceAsync(initialFence.Version) is { } stopped) return stopped;
            if (!CompleteLocalPurchaseReset(state, recovery, baseline)) return SupersededPurchaseReset();
            var message = noGame ? "本机旧任务已清空，游戏未运行，无需退队" : "本机旧任务已清空，已确认回到单人世界";
            return new() { Status = "success", ErrorCode = "global_reset_complete", Message = message };
        }
        catch (Exception ex) { return Current() ? Pending(ex.Message) : SupersededPurchaseReset(); }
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
                if (recovery.WorldCleanupBaseline is { } baseline)
                {
                    if (!await _localResetGate.WaitAsync(0)) return;
                    Interlocked.Increment(ref _ordinaryStopInProgress);
                    try
                    {
                        using var authority = TaskCenterDriveAuthority.EnterHostMaintenance();
                        var worldResult = await CompletePurchaseResetWorldAsync(state, recovery, baseline);
                        if (worldResult.Status == "success") AddLog("[状态重置] " + worldResult.Message);
                        else if (worldResult.ErrorCode != "reset_superseded") ObservePurchaseError(worldResult.Message);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _ordinaryStopInProgress);
                        _localResetGate.Release();
                    }
                    return;
                }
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
            // 读取房间期间可能发生更新的单人停止；发送前必须重新取未撤回目标。
            var targets = state.ResetRecovery!.Targets(uid);
            if (batch is { CleanupComplete: false } && batch.BatchId != recovery.BatchId && batch.Generation > recovery.Generation)
                targets = targets.Where(target => target != "*" && !batch.ParticipantUids.Contains(target, StringComparer.Ordinal)).ToArray();
            if (targets.Count == 0)
            {
                RecordPurchaseRoomResetConfirmed(recovery.Id);
                return;
            }
            var serverId = recovery.ServerRetryId ?? recovery.Id;
            var result = await client.ResetCoordinatedBatchAsync(serverId, targets, batch?.Generation, batch?.BatchId, budget.Token, recovery.OnlineAfterReset);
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
                    state.CompletedPurchaseResetId = retryId;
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
            && (state.ResetRecovery != null || state.RearmAfterReset || state.ResetBgiGeneration.HasValue
                || state.HolderResetOnlineGeneration == generation);

    private async Task<CommandResult> ReceivePurchaseResetAsync(SignalRClient client, ArtifactsPurchaseLocalState state,
        string resetId, string? batchId, int generation, DateTimeOffset requestedAt)
    {
        // 实时通知只有服务端发出时间。用同一房间的只读探测核对原指令和服务端当前时间，
        // 避免把两台机器的时差算成传输延迟。同步先接手时仍复用同一笔复位。
        bool Known() => state.IsHandled(resetId) || state.ResetRecovery?.Id == resetId;
        var onlineAfterReset = false;
        if (!Known())
        {
            var version = Volatile.Read(ref _purchaseWithdrawalVersion);
            var sentAt = DateTimeOffset.UtcNow;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Mistletoe.Shared.PurchaseSyncReply? reply = null;
            try
            {
                reply = await client.SyncArtifactsPurchaseAsync(new(RoomCode, false, false, 0,
                    RecoveryVersion: 1, RegistrationProbe: true), budget.Token);
            }
            catch (Exception ex) { AddLog($"[状态重置] 核对远程重置 {resetId} 暂未成功：{ex.Message}"); }
            if (!PurchaseClientCurrent(client) || state.Identity != PurchaseIdentity() || !ReferenceEquals(state, _purchaseState))
                return SupersededPurchaseReset();
            if (!Known())
            {
                if (version != Volatile.Read(ref _purchaseWithdrawalVersion)) return SupersededPurchaseReset();
                if (reply?.Instructions.FirstOrDefault(i => i.Kind == "ResetLocal" && i.Id == resetId) is not { } reset)
                {
                    EnsurePurchaseTimer();
                    return new() { ErrorCode = "reset_unconfirmed", Message = "尚未核实当前房间的重置授权，将继续同步核对" };
                }
                var localReset = ArtifactsPurchaseLocalState.LocalManualTime(reset, reply.ServerTimeUtc, sentAt);
                if (SupersedeEarlierDirectOnlineReset(state, reply, localReset)) return SupersededPurchaseReset();
                requestedAt = localReset.RequestedAtUtc ?? requestedAt;
                onlineAfterReset = reset.OnlineAfterReset;
            }
        }
        return await RequestLocalExecutionResetAsync(resetId, batchId, generation, requestedAt: PurchaseResetTimestamp(requestedAt),
            onlineAfterReset: onlineAfterReset);
    }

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

    private static CommandResult SupersededPurchaseReset() => new()
    {
        Status = "cancelled", ErrorCode = "reset_superseded", Message = "原团购重置已被更新的人工操作取代"
    };

    private Task<CommandResult> RequestLocalExecutionResetAsync(string? resetId, string? expectedBatchId,
        int expectedGeneration, bool explicitPurchaseReset = false, bool needsPurchaseServerReset = false,
        long? requestedAt = null, bool resetAll = false, bool onlineAfterReset = false)
    {
        if (string.IsNullOrWhiteSpace(resetId))
            return ResetLocalExecutionStateCoreAsync(resetId, expectedBatchId, expectedGeneration,
                explicitPurchaseReset, needsPurchaseServerReset, requestedAt, resetAll: resetAll, onlineAfterReset: onlineAfterReset);
        if (HasPurchaseResetContext && GetPurchaseState(create: true) is { } state)
        {
            if (state.IsHandled(resetId))
                return Task.FromResult(state.CompletedPurchaseResetId == resetId
                    ? new CommandResult { Status = "success", Message = "原团购重置已恢复执行环境" }
                    : SupersededPurchaseReset());
            // 助手重启可能早于房间重发。原重置由定时器按已保存进度补办，不能把同号当成全新的物理重置。
            if (state.ResetRecovery?.Id == resetId)
            {
                lock (_resetAckGate)
                    if (_handledStateResets.TryGetValue(resetId, out var active) && !active.IsCompleted) return active;
                if (!needsPurchaseServerReset) RecordPurchaseRoomResetConfirmed(resetId);
                EnsurePurchaseTimer();
                return Task.FromResult(new CommandResult { ErrorCode = "reset_in_progress",
                    Message = "原团购重置正在恢复，将继续核对执行环境", ResponsibilityState = ResponsibilityState.Pending });
            }
        }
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
                explicitPurchaseReset, needsPurchaseServerReset, requestedAt, resetAll: resetAll, onlineAfterReset: onlineAfterReset)); }
            catch (Exception ex)
            {
                completion.TrySetResult(new() { ErrorCode = "reset_unconfirmed", Message = "状态重置未完成：" + ex.Message });
            }
        }
    }
}
