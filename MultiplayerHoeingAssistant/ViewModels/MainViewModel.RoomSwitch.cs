using System.IO;
using System.Text.Json;
using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Views;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private sealed record RoomSwitchRecord(string RequestId, string ServerUrl, string Uid,
        string OriginalProfileId, string TargetProfileId, string OriginalRoom, string TargetRoom,
        bool ReadyAttempted = false, string? TargetServerUrl = null, string? OrchestrationIntentId = null);

    private readonly SemaphoreSlim _assistantRoomSwitchGate = new(1, 1);
    private CancellationTokenSource? _assistantRoomSwitchCancellation;
    private RoomSwitchRecord? _unconfirmedRoomSwitch;
    private bool _roomSwitchRecordUnreadable;
    private volatile bool _changingAssistantRoom;
    private readonly object _assistantRoomEffectsGate = new();
    private int _assistantRoomEffects;

    private sealed class AssistantRoomEffect(MainViewModel owner) : IDisposable
    {
        public void Dispose() { lock (owner._assistantRoomEffectsGate) owner._assistantRoomEffects--; }
    }

    private IDisposable? TryEnterAssistantRoomEffect()
    {
        lock (_assistantRoomEffectsGate)
        {
            if (RoomSwitchBlocksRoomOperations) return null;
            _assistantRoomEffects++;
            return new AssistantRoomEffect(this);
        }
    }

    private bool TryBlockAssistantRoomEffects()
    {
        lock (_assistantRoomEffectsGate)
        {
            if (_assistantRoomEffects != 0) return false;
            _changingAssistantRoom = true;
            return true;
        }
    }
    private sealed record RoomChoicesSnapshot(List<AssistantRoomProfile>? Source, long Version, AssistantRoomProfile[] Items);
    private RoomChoicesSnapshot _roomSwitchChoices = new(null, -1, []);
    private long _roomSwitchChoicesVersion;
    private SignalRClient? _roomPreviewClient;
    private long _roomSwitchCommittedAtUtc;
    private string _roomSwitchStatus = "";
    private const string MissingRoomPasswordMessage = "目标房间需填写密码，请在「管理房间」中填写房间密码和本机成员 UID 后再切换。";
    private static string RoomSwitchRecordPath => Path.Combine(AssistantDataDirectory.ExecutionRoot, "room-switch-pending.json");

    // 每次房间列表变化都发布新的不可变快照数组，避免 WPF ListBox 绑定到原地增删的 List<T> 后发生 ItemContainerGenerator 计数错位。
    public IReadOnlyList<AssistantRoomProfile> RoomSwitchChoices
    {
        get
        {
            var source = _config?.RoomProfiles;
            var version = Volatile.Read(ref _roomSwitchChoicesVersion);
            var current = Volatile.Read(ref _roomSwitchChoices);
            if (ReferenceEquals(current.Source, source) && current.Version == version)
                return current.Items;
            AssistantRoomProfile[] items = source is { Count: > 0 } ? [.. source] : [];
            var activeId = _config?.ActiveRoomProfileId;
            foreach (var item in items)
            {
                if (item is not null)
                    item.IsActiveRoom = !string.IsNullOrEmpty(activeId) && string.Equals(item.Id, activeId, StringComparison.Ordinal);
            }
            Volatile.Write(ref _roomSwitchChoices, new(source, version, items));
            return items;
        }
    }
    public AssistantRoomProfile? ActiveRoomProfile => _config?.ActiveRoomProfile;
    public string HeaderRoomName
    {
        get
        {
            var name = ActiveRoomProfile?.Name;
            if (string.IsNullOrWhiteSpace(name)) return "未选择";
            var characters = System.Globalization.StringInfo.ParseCombiningCharacters(name);
            return characters.Length <= 4 ? name : name[..characters[4]];
        }
    }
    public string RoomSwitchStatus => _roomSwitchStatus;
    internal event Action? AssistantRoomChanged;
    public bool CanUseAssistantRoomMemberActions => !RoomSwitchBlocksRoomOperations;
    private bool RoomSwitchBlocksRoomOperations => _changingAssistantRoom || _unconfirmedRoomSwitch is not null || _roomSwitchRecordUnreadable;
    private bool RoomSwitchHasPendingRequest => _assistantRoomSwitchGate.CurrentCount == 0;

    public RelayCommand SwitchAssistantRoomCommand => new(async value =>
    {
        if (value is not AssistantRoomProfile profile) return;
        var result = await SwitchAssistantRoomForFlowAsync(profile.Id, null, CancellationToken.None);
        if (!result.Success && !result.Unknown) SetRoomSwitchStatus(result.Message);
    });
    public RelayCommand CancelAssistantRoomSwitchCommand => new(_ => CancelWaitingAssistantRoomSwitch(),
        _ => RoomSwitchHasPendingRequest && (!RoomSwitchBlocksRoomOperations || IsPreparingPurchaseTarget()));
    public RelayCommand RecheckAssistantRoomSwitchCommand => new(async _ => await RecheckAssistantRoomSwitchAsync(waitForRelease: true),
        _ => !RoomSwitchHasPendingRequest && _unconfirmedRoomSwitch is not null);
    public RelayCommand OpenAssistantRoomsCommand => new(async _ => await EditAssistantRoomsAsync());
    public RelayCommand StopLocalDuringAssistantRoomSwitchCommand => new(async _ =>
    {
        if (!IsExecutorMode || _config is not { PlayerUid.Length: > 0 } config) return;
        if (MessageBox.Show("停止本机当前任务及待执行流程？不会向其他成员发送停止命令。", "停止本机",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await ExecuteUserStopAsync([config.PlayerUid]);
    }, _ => IsExecutorMode && RoomSwitchBlocksRoomOperations);

    internal void CancelWaitingAssistantRoomSwitch()
    {
        lock (_batchGate) Interlocked.Increment(ref _tailSwitchStopGeneration);
        if (_disposing)
        {
            // 关闭助手只结束当前线程。人工停止、换房和重置仍由各自入口持久撤销原意图。
            lock (_roomOrchestrationExecutionGate)
                if (_pendingRoomOrchestration is { Lifetime.IsCancellationRequested: false } pending)
                {
                    pending.SuspendForShutdown = _roomOrchestrationExecutions.GetValueOrDefault(pending.Id)?.IsArtifactsPurchase == true;
                    ObserveOnlineTask(pending.Lifetime.CancelAsync(), "停止本次助手的编排等待");
                }
        }
        else CancelRoomOrchestrationPending("用户取消待切换房间", revokeOnline: false);
        try { Volatile.Read(ref _assistantRoomSwitchCancellation)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void SetRoomSwitchStatus(string value)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.Invoke(() =>
        {
            _roomSwitchStatus = value;
            OnPropertyChanged(nameof(RoomSwitchStatus));
            OnPropertyChanged(nameof(CanUseAssistantRoomMemberActions));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        });
    }

    private void NotifyRoomProfiles() => NotifyRoomProfilesCore(reconcileSessions: true);

    private void NotifyRoomProfilesCore(bool reconcileSessions)
    {
        if (_config?.RoomProfiles is { Count: > 0 } rooms)
        {
            var activeId = _config.ActiveRoomProfileId;
            foreach (var room in rooms)
            {
                if (room is not null)
                    room.IsActiveRoom = !string.IsNullOrEmpty(activeId) && string.Equals(room.Id, activeId, StringComparison.Ordinal);
            }
        }
        RestorePurchaseMonitorMemory();
        Interlocked.Increment(ref _roomSwitchChoicesVersion);
        OnPropertyChanged(nameof(RoomSwitchChoices));
        OnPropertyChanged(nameof(ActiveRoomProfile));
        OnPropertyChanged(nameof(IsChuanSanRoom));
        OnPropertyChanged(nameof(HeaderRoomName));
        OnPropertyChanged(nameof(Config));
        NotifyRoomViewProperties();
        if (reconcileSessions) SyncRoomViewSessions();
        RebuildDisplayedMembers();
    }

    private void LoadAssistantRoomSwitchRecord()
    {
        try
        {
            if (!File.Exists(RoomSwitchRecordPath)) return;
            _unconfirmedRoomSwitch = JsonSerializer.Deserialize<RoomSwitchRecord>(File.ReadAllText(RoomSwitchRecordPath))
                ?? throw new InvalidDataException("切房记录为空");
            SetRoomSwitchStatus($"切换结果待核对：{_unconfirmedRoomSwitch.OriginalRoom} → {_unconfirmedRoomSwitch.TargetRoom}");
            AddLog($"[切房上线] 上次切房保留了待核对记录（切房请求ID={_unconfirmedRoomSwitch.RequestId}，原房间={_unconfirmedRoomSwitch.OriginalRoom}，目标房间={_unconfirmedRoomSwitch.TargetRoom}）。可在房间面板点「重新检查」核对结果");
        }
        catch (Exception ex)
        {
            _roomSwitchRecordUnreadable = true;
            SetRoomSwitchStatus("切房记录读取失败，已暂停自动房间操作：" + ex.Message);
            AddLog($"[切房上线] 无法读取待核对的切房记录 room-switch-pending.json，已暂停自动房间操作。{ex.GetType().Name}：{ex.Message}");
        }
    }

    private void RecordAssistantRoomSwitch(RoomSwitchRecord record)
    {
        if (!LocalPeerSyncService.WriteFileAtomic(RoomSwitchRecordPath, JsonSerializer.Serialize(record)))
            throw new IOException(record.ReadyAttempted ? "无法保存切房记录，未提交目标就绪" : "无法保存切房记录，未提交离房");
        _unconfirmedRoomSwitch = record;
    }

    private void ClearAssistantRoomSwitchRecord()
    {
        File.Delete(RoomSwitchRecordPath);
        _unconfirmedRoomSwitch = null;
    }

    private void ClearConfirmedPurchaseRoomSwitchRecord(string confirmed = "目标房间已确认")
    {
        try { ClearAssistantRoomSwitchRecord(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unconfirmedRoomSwitch = null;
            ObservePurchaseError(confirmed + "，旧切房记录暂未清除：" + ex.Message);
        }
    }

    private bool IsPreparingPurchaseTarget()
        => _unconfirmedRoomSwitch is { OrchestrationIntentId: { } id }
            && ReadRoomOrchestrationExecution(id) is { } record && (CanResumeDepartedPurchaseSwitch(record) || CanRecheckPurchaseSwitch(record));

    private async Task RestoreRoomAfterCancelledPurchaseDepartureAsync(string requestId, string intentId)
    {
        // 重启后首次心跳前也可能先收到人工指令。正在切换时由原切换线程释放候选连接。
        if (_disposing) return;
        // 撤销可能正好发生在接续线程取得切房锁、尚未取得连接锁时。等它退出后再按原编号核对，
        // 不能因锁忙丢弃此次清理，也不能清掉后来的切房请求。
        await _assistantRoomSwitchGate.WaitAsync();
        try
        {
            if (_disposing || _unconfirmedRoomSwitch is not { ReadyAttempted: false } pending
                || pending.RequestId != requestId || pending.OrchestrationIntentId != intentId) return;
            ClearConfirmedPurchaseRoomSwitchRecord("已撤销尚未提交就绪的团购切房");
            if (_signalRClient == null && !IsStandaloneMode && !_disposing) await ConnectSignalRAsync();
        }
        finally { _assistantRoomSwitchGate.Release(); }
    }

    private string? GetAssistantRoomIdentity()
    {
        var current = _signalRClient;
        return !RoomSwitchBlocksRoomOperations && current is { IsControlRoomReady: true }
            && current.CurrentRoomCode == RoomCode && RoomServerAddress.Same(current.CurrentServerUrl, _config?.ServerUrl)
            ? current.DesktopControlContext : null;
    }

    internal bool IsAssistantRoomIdentityCurrent(string identity)
        => identity == GetAssistantRoomIdentity() || identity?.StartsWith(PurchaseWorkflowPrefix, StringComparison.Ordinal) == true
            && IsPurchaseWorkflowRoomCurrent(identity);

    // Protected by _batchGate. Keep old-room cleanup callbacks enabled while blocking new starts.
    private bool _bgiRoomSwitchPreempting;

    private void PreemptBatchForBgiRoomSwitch()
    {
        OnlineHoeingBatch? batch;
        lock (_batchGate)
        {
            _bgiRoomSwitchPreempting = true;
            if (_pendingCoordinatedBegin is { IsCancellationRequested: false } pending)
            {
                _beginCancelledByBgiRoomSwitch = pending;
                ObserveOnlineTask(pending.CancelAsync(), "切房撤销本机旧房间的开始请求");
            }
            batch = _activeBatch;
        }
        if (batch is { IsAlive: true })
        {
            batch.Cancel();
            AddLog($"[切房上线] BGI 切房已请求停止旧房间批次及绑定后续动作，等待本机清理确认后继续切房（批次ID={batch.BatchId}，批次代次={batch.Generation}）");
        }
    }

    private bool AssistantRoomHasBatch()
    {
        lock (_batchGate)
            if (_activeBatch is { IsAlive: true } || _pendingCoordinatedBegin is not null) return true;
        if (HasPurchaseExecutionResponsibility()) return true;
        if (_commandExecutor?.TakeoverTicketSnapshot is not null) return true;
        TaskCenterHost? host;
        lock (_taskCenterHostGate) host = _taskCenterHost;
        return host?.HasUnsettledOnlineHoeingHandoff == true;
    }

    private void ClearDepartedRoomOnlineIntent(RoomOrchestrationRoomKey? sourceKey, bool keepLocalPurchaseReset = false)
    {
        // A later reconnection to the same profile must not replay the departed session's intent.
        _intentLifecycle.ChangeAssistantRoom();
        if (!keepLocalPurchaseReset) ResetPurchaseRoomAfterDeparture();
        _workflowOnlineOrigin = null;
        if (sourceKey is not null) RevokeRoomOrchestrationOnline("已离开原房间", departed: sourceKey);
    }

    internal async Task<FlowRoomSwitchResult> ExecuteFlowRoomActionAsync(FlowRoomAction action,
        Func<CancellationToken, Task> verifySource, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsExecutorMode || _config is not { StandaloneMode: false })
            return new(false, false, "请在已加入房间的联机执行端运行房间动作");
        if (action.Error is { } error) return new(false, false, error);
        var profileId = action.ProfileId;
        if (!string.IsNullOrWhiteSpace(action.Name))
        {
            var matches = RoomSwitchChoices.Where(p => string.Equals(p.Name, action.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].Id))
                return new(false, false, $"执行端找不到唯一的房间档案「{action.Name}」");
            profileId = matches[0].Id;
        }

        var identity = action.ExpectedIdentity ?? GetAssistantRoomIdentity();
        if (action.HasTarget)
        {
            var switched = await SwitchAssistantRoomCoreAsync(profileId!, verifySource, action.ExpectedIdentity, ct);
            if (!action.Online || !switched.Success || switched.Unknown) return switched;
            identity = switched.Identity;
        }
        if (identity is null || !IsAssistantRoomIdentityCurrent(identity))
            return new(false, false, "目标房间未就绪或连接已变化，未提交上线");
        if (!await _assistantRoomSwitchGate.WaitAsync(0, ct)) return new(false, false, "另一项房间操作正在进行，未提交上线");
        try
        {
            await verifySource(ct);
            ct.ThrowIfCancellationRequested();
            if (!IsExecutorMode || _signalRClient is not { SupportsCoordinatedStart: true } client || !IsAssistantRoomIdentityCurrent(identity))
                return new(false, false, "目标房间已变化或不支持联机锄地，未提交上线");
            if (AssistantRoomHasBatch()) return new(false, false, "已有联机批次正在执行或清理，未提交上线");
            if (!TryEnterConfigTransferOperation("online", out var transfer)) return new(false, false, ConfigTransferBlockedMessage);
            using var configTransfer = transfer;
            var room = client.CurrentRoomCode;
            var generation = _intentLifecycle.RaiseLocalIntent("command", null, null, onlyIfIdle: true);
            if (generation <= 0)
            {
                if (_intentLifecycle.ArmedOnlineGeneration is { } armed && _intentLifecycle.IsReportConfirmed(armed))
                    return new(true, false, $"房间 {room} 已确认上线，无需重复登记", identity);
                return new(false, true, $"房间 {room} 已有上线请求，登记结果待核对");
            }
            try
            {
                // 只在原连接上登记。回执丢失由同一入口查询原代次，不重发。
                if (!await client.ReportRoomChainOnlineAsync(generation, ct))
                {
                    _intentLifecycle.RevokeArmedIntent(generation, "房间未受理流程上线");
                    return new(false, false, $"房间 {room} 未受理上线登记");
                }
                await verifySource(ct);
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(client, _signalRClient) || !IsAssistantRoomIdentityCurrent(identity)
                    || !_intentLifecycle.IsCurrentIntent(generation))
                    throw new InvalidOperationException("原房间或本次上线意图已变化");
                _intentLifecycle.NoteReportDelivered(generation);
                ObserveOnlineTask(ReportStatusAsync(), "流程上线状态上报");
                AddLog($"[流程上线] 房间 {room} 已确认登记（登记号={generation}），开锄结果见联机批次记录");
                return new(true, false, $"房间 {room} 已确认上线登记", identity);
            }
            catch (Exception ex)
            {
                if (_intentLifecycle.RevokeArmedIntent(generation, "流程上线发生中断") && IsAssistantRoomIdentityCurrent(identity))
                {
                    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    try { await client.WithdrawRoomChainOnlineAsync(identity, generation, budget.Token); }
                    catch (Exception withdraw) { return new(false, true, "原房间上线撤回待核对：" + withdraw.Message); }
                    return new(false, false, "已撤回本次上线登记：" + ex.Message);
                }
                return new(false, true, "上线登记结果待核对：" + ex.Message);
            }
        }
        finally { _assistantRoomSwitchGate.Release(); }
    }

    internal Task<FlowRoomSwitchResult> SwitchAssistantRoomForFlowAsync(string profileId,
        Func<CancellationToken, Task>? verifySource, CancellationToken ct)
        => SwitchAssistantRoomCoreAsync(profileId, verifySource, null, ct);

    private static string? GetRoomSwitchCredentialError(AssistConfig config, AssistantRoomProfile target)
    {
        if (target.NeedsRoomPassword) return MissingRoomPasswordMessage;
        if (target.PreserveRoomCode && (string.IsNullOrWhiteSpace(config.PlayerName)
            || !AssistantRoomDraft.HasValidMemberUids(target.TeamUids ?? [], config.PlayerUid)))
            return "目标房间的本机玩家名称或成员 UID 未配置，请在本机设置和「管理房间」中核对后再切换。";
        return null;
    }

    private async Task<FlowRoomSwitchResult> SwitchAssistantRoomCoreAsync(string profileId,
        Func<CancellationToken, Task>? verifySource, string? expectedSourceRoom, CancellationToken ct,
        bool waitForOnlineRound = false, RoomOrchestrationIntent? orchestration = null,
        string? requestIdentity = null, Func<bool>? stillAuthorized = null, bool preemptSourceBatch = false,
        bool restoreTargetBatchInBackground = true)
    {
        if (ct.IsCancellationRequested || stillAuthorized?.Invoke() == false)
            return new(false, false, "切房已取消或原授权已变化，未提交");
        // A metadata-only room must not supersede a pending valid switch or revoke the
        // current completion action before its own credentials have been configured.
        var recoveringDeparture = orchestration == null && IsPreparingPurchaseTarget();
        if ((!RoomSwitchBlocksRoomOperations || recoveringDeparture) && _config is { StandaloneMode: false } current
            && current.ActiveRoomProfileId != profileId
            && current.RoomProfiles.Find(p => p is not null && p.Id == profileId) is { } requested
            && GetRoomSwitchCredentialError(current, requested) is { } preflightError)
            return new(false, false, preflightError);
        var replaced = orchestration is null && CancelRoomOrchestrationPending("有更新的手动或流程切房请求", revokeOnline: false);
        // 已离房后撤销还需恢复当前档案连接，给原有的 20 秒连接预算留足时间。
        if (replaced ? !await _assistantRoomSwitchGate.WaitAsync(TimeSpan.FromSeconds(recoveringDeparture ? 25 : 5), ct)
            : !_assistantRoomSwitchGate.Wait(0)) return new(false, false, "切换忙");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _assistantRoomSwitchCancellation = cancel;
        var token = cancel.Token;
        SignalRClient? candidate = null;
        var submittedLeave = false;
        var confirmedLeave = false;
        var readyAttempted = false;
        string? committedPurchaseIdentity = null;
        var connectionGate = false;
        var reconnectActiveRoom = false;
        CancellationToken waitToken = default;
        string? leaveWaitReason = null;
        var logContext = $"目标档案ID={profileId}";
        try
        {
            if (_disposing || _config is not { StandaloneMode: false } config || _configManager is null)
                return new(false, false, "单机模式或配置未就绪，未切换房间");
            var purchaseSwitch = orchestration != null && ReadRoomOrchestrationExecution(orchestration.Id) is { IsArtifactsPurchase: true } purchaseRecord
                ? purchaseRecord : null;
            var departed = purchaseSwitch is not null && CanResumeDepartedPurchaseSwitch(purchaseSwitch)
                && _signalRClient is null && !_changingAssistantRoom ? _unconfirmedRoomSwitch : null;
            // 已持久化且与本请求匹配的离房回执，早于下方任何可以取消的等待。
            if (departed != null) submittedLeave = confirmedLeave = true;
            if (RoomSwitchBlocksRoomOperations && departed is null) return new(false, true, "切换结果待核对");
            if (!TryEnterConfigTransferOperation("room_switch", out var transfer))
                return new(false, false, ConfigTransferBlockedMessage) { RetryableSourceUnavailable = purchaseSwitch != null };
            using var transferOperation = transfer;
            config.EnsureLocalRoomProfile();
            var source = config.ActiveRoomProfile;
            var sourceKey = GetRoomOrchestrationKey(source);
            if (config.RoomProfiles.SingleOrDefault(p => p.Id == profileId) is not { } target)
                return new(false, false, "找不到目标房间档案");
            if (source?.Id != target.Id && GetRoomSwitchCredentialError(config, target) is { } credentialError)
                return new(false, false, credentialError);
            if (!RoomServerAddress.TryNormalize(config.GetRoomServerUrl(target), out var targetServer))
                return new(false, false, "目标档案的服务器地址无效，请在管理房间中核对");
            var old = _signalRClient;
            var identity = GetAssistantRoomIdentity();
            var firstRoom = source is null && old is null && string.IsNullOrEmpty(RoomCode);
            if (departed is null && ((!firstRoom && (old is null || identity is null || source is null))
                || expectedSourceRoom is not null && !IsAssistantRoomIdentityCurrent(expectedSourceRoom)))
                return new(false, false, "原房间连接已变化，未切换");
            if (source?.Id != target.Id) verifySource ??= await CaptureManualRoomSwitchStopGuardAsync(token);
            if (stillAuthorized is not null)
            {
                var originalGuard = verifySource;
                verifySource = async guardToken =>
                {
                    guardToken.ThrowIfCancellationRequested();
                    if (!stillAuthorized()) throw new OperationCanceledException("原网页授权或执行端已变化", guardToken);
                    if (originalGuard is not null) await originalGuard(guardToken);
                    if (!stillAuthorized()) throw new OperationCanceledException("原网页授权或执行端已变化", guardToken);
                };
            }
            if (departed is null && verifySource is not null) await verifySource(token);
            token.ThrowIfCancellationRequested();
            if (source?.Id == target.Id)
            {
                // 同房确认沿用团购接续身份，后续节点和重连仍按原计划核验。
                if (expectedSourceRoom is not null && !IsAssistantRoomIdentityCurrent(expectedSourceRoom))
                    return new(false, false, "原房间连接已变化，未切换");
                return new(true, false, "已在目标房间", expectedSourceRoom ?? identity);
            }
            if (orchestration is null && IsPotRoom && !waitForOnlineRound) CancelLocalPot();
            if (orchestration is null) await CancelPurchaseForNewManualWorkAsync(includeWaiting: true, releaseHolderForSwitch: token);
            if (preemptSourceBatch && old is { SupportsPriorityRoomSwitch: false })
            {
                if (AssistantRoomHasBatch()) return new(false, false, "原房间服务器不支持优先切房，请更新协调服务器；未停止旧任务");
                preemptSourceBatch = false; // Idle legacy room: retain the old bounded leave, never send the new cleanup stage.
            }

            // BGI tasks preempt the source batch. Completion orchestration can wait for its round.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            waitToken = wait.Token;
            if (!preemptSourceBatch)
                wait.CancelAfter(waitForOnlineRound ? TimeSpan.FromHours(6) : TimeSpan.FromSeconds(45));
            var comparedTarget = (target.RoomCode, target.Password, Uids: string.Join('\n', target.TeamUids));
            var record = departed ?? new RoomSwitchRecord(purchaseSwitch?.PurchaseSwitchRequestId ?? requestIdentity ?? Guid.NewGuid().ToString("N"), config.ServerUrl, config.PlayerUid,
                source?.Id ?? "", target.Id, source?.RoomCode ?? "", target.RoomCode, TargetServerUrl: targetServer,
                OrchestrationIntentId: orchestration?.Id);
            logContext = $"切房请求ID={record.RequestId}，原房间={source?.RoomCode ?? "无"}，目标房间={target.RoomCode}";
            SetRoomSwitchStatus("等待切换到「" + target.Name + "」");
            if (departed != null)
            {
                await _connectionAttemptGate.WaitAsync(token);
                connectionGate = true;
                RequireRoomOrchestrationIntent(orchestration!, token);
                if (_signalRClient != null || departed != _unconfirmedRoomSwitch || profileId != departed.TargetProfileId
                    || !CanResumeDepartedPurchaseSwitch(purchaseSwitch!) || !TryBlockAssistantRoomEffects())
                    return new(false, true, "原团购离房记录或目标档案已变化，未继续切房");
            }
            Task? retryCleanup = null;
            while (!confirmedLeave)
            {
                wait.Token.ThrowIfCancellationRequested();
                if (verifySource is not null) await verifySource(wait.Token);
                if (identity != GetAssistantRoomIdentity() || !ReferenceEquals(config, _config) || config.StandaloneMode
                    || !config.RoomProfiles.Contains(target) || !RoomServerAddress.Same(targetServer, config.GetRoomServerUrl(target))
                    || comparedTarget != (target.RoomCode, target.Password, string.Join('\n', target.TeamUids)))
                    return new(false, false, "房间连接或档案已变化，未切换");
                if (GetRoomSwitchCredentialError(config, target) is { } changedCredentialError)
                    return new(false, false, changedCredentialError);
                if (preemptSourceBatch)
                {
                    if (!_bgiRoomSwitchPreempting) PreemptBatchForBgiRoomSwitch();
                    OnlineHoeingBatch? pendingCleanup;
                    lock (_batchGate) pendingCleanup = _activeBatch;
                    if (pendingCleanup is { Start: not null, ExplicitStopRequested: true, RunTask.IsCompleted: true }
                        && retryCleanup?.IsCompleted != false)
                    {
                        retryCleanup = RetryCoordinatedCleanupAsync(pendingCleanup);
                        ObserveOnlineTask(retryCleanup, "切房等待旧批次清理");
                    }
                }
                if (AssistantRoomHasBatch() || Volatile.Read(ref _ordinaryStopInProgress) != 0
                    || _localResetGate.CurrentCount == 0 || Volatile.Read(ref _refreshRunning) != 0
                    || !_pendingCenterReplies.IsEmpty || _pendingCommandResults.Count != 0)
                {
                    const string localCleanup = "本机联机批次或房间操作尚未结清";
                    if (preemptSourceBatch && leaveWaitReason != localCleanup)
                        SetRoomSwitchStatus($"正在切换到「{target.Name}」：等待旧房间确认清理，确认后自动继续");
                    leaveWaitReason = localCleanup;
                    await Task.Delay(750, wait.Token);
                    continue;
                }
                if (!await _connectionAttemptGate.WaitAsync(TimeSpan.FromMilliseconds(750), wait.Token))
                    continue; // Recheck the original room and BGI stop fence while a connection attempt owns the gate.
                connectionGate = true;
                if (identity != GetAssistantRoomIdentity() || AssistantRoomHasBatch())
                {
                    _connectionAttemptGate.Release();
                    connectionGate = false;
                    if (identity != GetAssistantRoomIdentity()) return new(false, false, "原房间连接已变化");
                    continue;
                }
                if (orchestration is null && old is not null)
                    await FlushPurchaseHolderReleaseBeforeLeavingAsync(old, wait.Token);
                if (purchaseSwitch != null && old != null)
                {
                    // 持有切房锁期间普通团购轮询会让行，必须在离房前主动读出最新的补跑和停止。
                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(wait.Token);
                    probe.CancelAfter(TimeSpan.FromSeconds(8));
                    await CheckPurchaseDepartureAsync(old, purchaseSwitch, orchestration!, probe.Token);
                    if (identity != GetAssistantRoomIdentity() || !ReferenceEquals(old, _signalRClient))
                        throw new ControlChannelUnavailableException("原团购房间连接已变化");
                }
                if (verifySource is not null) await verifySource(wait.Token);
                wait.Token.ThrowIfCancellationRequested();
                if (!TryBlockAssistantRoomEffects())
                {
                    _connectionAttemptGate.Release();
                    connectionGate = false;
                    await Task.Delay(250, wait.Token);
                    continue;
                }
                if (orchestration is not null && !UpdateRoomOrchestrationExecution(orchestration.Id, current =>
                    {
                        if (purchaseSwitch != null) RequireRoomOrchestrationIntent(orchestration, wait.Token);
                        return current with { SwitchState = "switching", Message = "正在确认原房间的离房结果" };
                    }, requireDurable: purchaseSwitch != null))
                    throw new IOException("编排接续记录未保存，未提交离房");
                RecordAssistantRoomSwitch(record);
                // An explicit BGI switch also withdraws the source room's waiting online intent.
                var withdrawOnlineIntent = !waitForOnlineRound && orchestration is null;
                submittedLeave = true;
                using var leaveBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
                leaveBudget.CancelAfter(TimeSpan.FromSeconds(12));
                var purchaseCompletionGeneration = purchaseSwitch?.Generation ?? 0;
                var leave = old is null ? (Success: true, Busy: false, Reason: "", PurchaseCompletionStopped: false)
                    : purchaseSwitch != null
                        ? await old.LeavePurchaseRoomAsync(purchaseCompletionGeneration,
                            () => RequireRoomOrchestrationIntent(orchestration!, wait.Token), wait.Token)
                        : await old.LeaveControlRoomForSwitchAsync(withdrawOnlineIntent, leaveBudget.Token, purchaseCompletionGeneration);
                if (leave.PurchaseCompletionStopped && orchestration is not null)
                {
                    submittedLeave = false; // 服务端在同一把锁内确认未离房，不进入未知切房恢复。
                    ClearConfirmedPurchaseRoomSwitchRecord("原房间已确认未离房");
                    orchestration.CancellationReason = leave.Reason;
                    await orchestration.Lifetime.CancelAsync();
                    return new(false, false, leave.Reason);
                }
                if (leave.Success)
                {
                    confirmedLeave = true;
                    if (purchaseSwitch != null)
                        UpdateRoomOrchestrationExecution(purchaseSwitch.IntentId, current => current.OnlineRevoked ? current
                            : current with { ConfirmedLeaveRequestId = record.RequestId, Message = "原房间已确认离房，正在准备目标房间" });
                    ClearDepartedRoomOnlineIntent(sourceKey);
                    break;
                }
                if (!leave.Busy) throw new ControlChannelUnavailableException(leave.Reason);
                ClearAssistantRoomSwitchRecord();
                submittedLeave = false;
                _changingAssistantRoom = false;
                _connectionAttemptGate.Release();
                connectionGate = false;
                leaveWaitReason = leave.Reason;
                SetRoomSwitchStatus("等待切换到「" + target.Name + "」：" + leaveWaitReason);
                if (orchestration is not null)
                    UpdateRoomOrchestrationExecution(orchestration.Id, old => old with
                    { SwitchState = "waiting", Message = leave.Reason });
                await Task.Delay(750, wait.Token);
            }

            StopSignalRRecovery();
            _retryTimer?.Dispose();
            _retryTimer = null;
            if (old is not null)
            {
                _controlAuthority.Revoke(old);
                old.RetireForReplacement();
                _signalRClient = null;
                try { await old.DisposeAsync(); }
                catch (Exception ex) when (purchaseSwitch != null)
                { AddLog($"[切房上线] 原房间已确认离房，原连接清理异常（{logContext}）。{ex.Message}"); }
            }
            Application.Current.Dispatcher.Invoke(() =>
            {
                IsConnected = false;
                Members.Clear();
                ResetRoomMemberRevision();
                MemberOnlineChanged?.Invoke();
            });
            SetRoomSwitchStatus("正在进入「" + target.Name + "」");
            token.ThrowIfCancellationRequested();
            using var joinBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (purchaseSwitch is null) joinBudget.CancelAfter(TimeSpan.FromSeconds(20));
            ControlStatus? targetStatus = null;
            while (true)
            {
                // requireReady 只准备只读连接。原房间已确认离开，临时失联只重建候选连接，绝不重发离房或就绪。
                using var preparation = purchaseSwitch == null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
                preparation?.CancelAfter(TimeSpan.FromSeconds(20));
                var prepareToken = preparation?.Token ?? joinBudget.Token;
                try
                {
                    if (purchaseSwitch != null)
                    {
                        if (ReadRoomOrchestrationExecution(purchaseSwitch.IntentId) is not { } switchProgress
                            || !CanResumeDepartedPurchaseSwitch(switchProgress) || !ReferenceEquals(_config, config)
                            || !config.RoomProfiles.Contains(target) || comparedTarget != (target.RoomCode, target.Password, string.Join('\n', target.TeamUids)))
                            throw new OperationCanceledException("原团购离房或目标房间身份已改变", token);
                        await VerifyRoomOrchestrationStartAsync(orchestration!, afterSwitch: false, prepareToken, allowExecutorRebind: true);
                    }
                    candidate = CreateWiredSignalRClient();
                    candidate.PrepareRoomSwitch();
                    candidate.CoordinateRoomJoin = null;
                    await candidate.ConnectAsync(targetServer, target.RoomCode, target.Password, config.PlayerUid,
                        config.PlayerName, [.. target.TeamUids], config.ObserverMode, config.ClientInstanceId,
                        config.BypassSystemProxy, prepareToken);
                    _roomPreviewClient = candidate;
                    candidate.ApplyRoomSnapshot(candidate.PreparedRoomSnapshot!);
                    if (verifySource is not null) await verifySource(prepareToken);
                    if (purchaseSwitch != null)
                    {
                        RequireRoomOrchestrationIntent(orchestration!, prepareToken);
                        if (!candidate.IsConnected || candidate.DesktopControlUid != record.Uid)
                            throw new ControlChannelUnavailableException("目标房间候选连接已失效");
                        var access = await candidate.ReadPurchaseRoomAccessAsync(prepareToken);
                        var latest = ReadRoomOrchestrationExecution(purchaseSwitch.IntentId);
                        if (latest == null || !CanResumeDepartedPurchaseSwitch(latest))
                            throw new OperationCanceledException("核对期间原切房已被取代", token);
                        RequireSamePurchaseRoomInstance(latest.TargetRoomInstanceId, access);
                        if (!access.Joined) throw new ControlChannelUnavailableException("目标房间尚未确认候选成员");
                        if (access.RoomInstanceId != null && !UpdateRoomOrchestrationExecution(purchaseSwitch.IntentId,
                            current => current with { TargetRoomInstanceId = access.RoomInstanceId }, requireDurable: true))
                            throw new IOException("目标房间实例暂未保存，尚未提交就绪");
                        targetStatus = BuildTargetRoomStatus(config, target);
                    }
                    lock (_roomOrchestrationExecutionGate)
                    {
                        if (purchaseSwitch != null) RequireRoomOrchestrationIntent(orchestration!, prepareToken);
                        RecordAssistantRoomSwitch(record with { ReadyAttempted = true });
                        readyAttempted = true;
                    }
                    break;
                }
                catch (Exception ex) when (purchaseSwitch != null && !readyAttempted && !token.IsCancellationRequested
                    && (IsTemporaryPurchasePreparationFailure(ex, prepareToken)
                        || candidate is { IsConnected: false, PreparedRoomSnapshot: null }
                            && ex is InvalidOperationException and not SignalRClient.RoomJoinRejectedException))
                {
                    _roomPreviewClient = null;
                    if (candidate != null)
                    {
                        try { await candidate.DisposeAsync(); }
                        catch (Exception cleanup) { AddLog($"[切房上线] 未就绪的候选连接清理异常（{logContext}）。{cleanup.Message}"); }
                    }
                    candidate = null;
                    var detail = "已离开原房间，等待目标房间就绪：" + ex.Message;
                    UpdateRoomOrchestrationExecution(purchaseSwitch.IntentId, current => current.OnlineRevoked ? current
                        : current with { Message = detail }, reasonCode: PurchaseFailureCode(ex, "target_prepare_unavailable"));
                    SetRoomSwitchStatus(detail);
                    await Task.Delay(1500, token);
                }
            }
            var ready = purchaseSwitch == null
                ? await candidate.ConfirmRoomSwitchAsync(BuildTargetRoomStatus(config, target), joinBudget.Token)
                : await candidate.ConfirmPurchaseRoomSwitchAsync(targetStatus!, () =>
                {
                    RequireRoomOrchestrationIntent(orchestration!, token);
                    if (!ReferenceEquals(_config, config) || !PurchaseBindingMatches(purchaseSwitch, config)
                        || _unconfirmedRoomSwitch?.RequestId != record.RequestId)
                        throw new OperationCanceledException("原目标房间或切换授权已改变", token);
                }, token);
            if (purchaseSwitch != null) joinBudget.CancelAfter(TimeSpan.FromSeconds(20));
            // 目标已确认，团购的本机执行条件在后继发送前重新核对。短暂的 BGI 断连不能抹掉切房结果。
            if (purchaseSwitch == null && verifySource is not null) await verifySource(joinBudget.Token);
            joinBudget.Token.ThrowIfCancellationRequested();
            var originalId = config.ActiveRoomProfileId;
            var oldSuppression = _intentLifecycle.ManuallyClearedOnline;
            var newSuppression = _roomScheduleSuppressed.TryGetValue(target.Id, out var suppressed)
                ? suppressed : !App.LaunchIntent.AllowsAutomaticStartup || string.IsNullOrEmpty(target.ScheduledOnlineTime);
            Application.Current.Dispatcher.Invoke(() =>
            {
                joinBudget.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_config, config) || config.StandaloneMode || _disposing)
                    throw new OperationCanceledException("设置或运行模式已变化");
                if (purchaseSwitch != null)
                {
                    RequireRoomOrchestrationIntent(orchestration!, joinBudget.Token);
                    if (!PurchaseBindingMatches(purchaseSwitch, config)) throw new OperationCanceledException("目标房间授权已改变");
                }
                if (orchestration is not null)
                    PrepareRoomOrchestrationCutover(orchestration, candidate.DesktopControlContext);
                var previous = source ?? new AssistantRoomProfile();
                previous.Capture(config);
                var previousTargetFireDate = target.ScheduledOnlineLastFireDate;
                var now = DateTime.Now;
                if (source is not null && TimeSpan.TryParse(target.ScheduledOnlineTime, out var schedule)
                    && now >= now.Date.Add(schedule) && target.ScheduledOnlineLastFireDate?.Date != now.Date)
                    target.ScheduledOnlineLastFireDate = now.Date; // A room that was inactive at its scheduled time does not catch up on switch.
                target.ApplyTo(config);
                config.ServerUrl = targetServer;
                var originalLocalId = config.LocalRoomProfileId;
                config.ActiveRoomProfileId = target.Id;
                config.EnsureLocalRoomProfile();
                if (!_configManager.TrySave(config))
                {
                    target.ScheduledOnlineLastFireDate = previousTargetFireDate;
                    previous.ApplyTo(config);
                    config.ActiveRoomProfileId = originalId;
                    config.LocalRoomProfileId = originalLocalId;
                    if (purchaseSwitch != null)
                        UpdateRoomOrchestrationExecution(purchaseSwitch.IntentId, current => current with
                            { CommittedAtUtc = 0, TargetIdentity = null, CutoverIdentity = null });
                    throw new IOException("目标档案未写入，切换结果待核对");
                }
                if (source is not null) _roomScheduleSuppressed[source.Id] = oldSuppression;
                _roomCode = target.RoomCode;
                if (purchaseSwitch != null)
                {
                    committedPurchaseIdentity = candidate.DesktopControlContext;
                    ConfirmRoomOrchestrationCutover(orchestration!);
                    ClearConfirmedPurchaseRoomSwitchRecord();
                }
                Interlocked.Increment(ref _controlContextVersion);
                candidate.ControlContext = CurrentControlContext();
                candidate.CoordinateRoomJoin = CoordinateControlRoomJoinAsync;
                PublishCoordinatedResetFenceRoom(candidate);
                _intentLifecycle.ChangeAssistantRoom(newSuppression);
                Volatile.Write(ref _roomSwitchCommittedAtUtc, DateTime.UtcNow.Ticks);
                _lastScheduledFireDate = config.ScheduledOnlineLastFireDate?.Date ?? DateTime.MinValue;
                lock (_batchGate)
                {
                    _lastHoeingBatchId = null;
                    _lastHoeingStartPhase = null;
                    _lastHoeingStartMessage = null;
                }
                _lastLoggedProgress = "";
                _signalRClient = candidate;
                candidate.ApplyRoomSnapshot(ready);
                candidate.CompleteRoomSwitch();
                candidate.BeginRoomLogs(config.BgiPath);
                _controlAuthority.Publish(candidate, candidate.ControlContext);
                if (purchaseSwitch == null)
                {
                    if (orchestration != null) ConfirmRoomOrchestrationCutover(orchestration);
                    ClearAssistantRoomSwitchRecord();
                }
                IsConnected = true;
                OnPropertyChanged(nameof(RoomCode));
                NotifyRoomProfiles();
                OnPropertyChanged(nameof(IsStandaloneMode));
                OnPropertyChanged(nameof(ConfigurationTransferStatusMessage));
                try { AssistantRoomChanged?.Invoke(); }
                catch (Exception observerError) { AddLog($"[切房上线] 房间已切换，界面刷新失败（{logContext}）。{observerError.GetType().Name}：{observerError.Message}"); }
                RefreshCompleted?.Invoke();
            });
            _roomPreviewClient = null;
            lock (_batchGate) _bgiRoomSwitchPreempting = false;
            _changingAssistantRoom = false;
            var committed = candidate;
            candidate = null;
            SetRoomSwitchStatus("已切换到「" + target.Name + "」");
            committed.DispatchPreparedRoomCommands();
            // The automatic second stage must not race the target's batch-current restore.
            // Existing manual and independent BGI switches retain their asynchronous behavior.
            if (orchestration is not null)
            {
                try { await committed.RestoreCoordinatedAuthorityAsync(token); }
                catch (Exception ex)
                {
                    // The target room is already confirmed and the local profile committed. A
                    // cancelled/failed successor eligibility read cannot turn a real switch into
                    // an unknown leave/join transaction or authorize a rollback to the old room.
                    if (ReadRoomOrchestrationExecution(orchestration.Id) is { IsArtifactsPurchase: true } purchase)
                    {
                        // 切房事实已确认。后继发送前会再次核对目标房间和实际占用，已撤销时保留人工原因。
                        if (CanResumeUnsentPurchasePost(purchase) && IsRoomOrchestrationTarget(purchase, _config, RoomCode))
                            UpdateRoomOrchestrationExecution(orchestration.Id, current => !CanResumeUnsentPurchasePost(current) ? current
                                : current with { Message = "切房已确认，等待目标房间批次恢复：" + ex.Message },
                                reasonCode: PurchaseFailureCode(ex, "target_batch_unavailable"));
                    }
                    else
                    {
                        AddLog($"[切房上线] 已切换房间，目标批次待核对，未推进自动后继（{logContext}，编排ID={orchestration.Id}）。{ex.GetType().Name}：{ex.Message}");
                        CancelRoomOrchestrationPending("目标房间批次核对未确认，未推进自动后继", revokeOnline: false, revokeBatch: false);
                        UpdateRoomOrchestrationExecution(orchestration.Id, old => old with
                        {
                            SwitchState = "switched", PostState = old.Target.HasPostAction ? "cancelled" : "none",
                            Message = "房间已确认切换；目标批次尚未核对，未自动启动后继"
                        });
                    }
                }
            }
            else if (restoreTargetBatchInBackground) ObserveOnlineTask(committed.RestoreCoordinatedAuthorityAsync(), "核对目标房间联机批次");
            ObserveOnlineTask(ReportStatusAsync(), "切房后状态上报");
            return new(true, false, RoomSwitchStatus, committed.DesktopControlContext);
        }
        catch (Exception ex) when (committedPurchaseIdentity != null)
        {
            // 就绪回执和档案提交均已成功。连接或界面刷新异常只恢复当前目标房间。
            if (_unconfirmedRoomSwitch?.OrchestrationIntentId == orchestration!.Id) ClearConfirmedPurchaseRoomSwitchRecord();
            reconnectActiveRoom = candidate != null || _signalRClient == null;
            var detail = "切房已确认，目标房间连接或状态刷新待恢复：" + ex.Message;
            UpdateRoomOrchestrationExecution(orchestration.Id, current => current.OnlineRevoked ? current
                : current with { SwitchState = "switched", Message = detail }, reasonCode: PurchaseFailureCode(ex, "target_refresh_failed"));
            SetRoomSwitchStatus(detail);
            return new(true, false, detail, committedPurchaseIdentity);
        }
        catch (Exception ex) when (confirmedLeave && !readyAttempted)
        {
            if (orchestration?.SuspendForShutdown == true && ReadRoomOrchestrationExecution(orchestration.Id) is { } suspended
                && CanResumeDepartedPurchaseSwitch(suspended))
                return new(false, false, "已确认离房，保留原请求供重启后准备目标房间");
            // The target is still read-only, even if its preparation reply was lost.
            try
            {
                if (candidate is not null)
                {
                    await candidate.DisposeAsync();
                    candidate = null;
                }
                ClearAssistantRoomSwitchRecord();
                reconnectActiveRoom = !string.IsNullOrEmpty(RoomCode);
            }
            catch (Exception cleanupError)
            {
                SetRoomSwitchStatus("切换结果待核对：" + cleanupError.Message);
                AddLog($"[切房上线] 目标入房准备中断，清理目标连接或待核对记录时又遇到异常（{logContext}）。入房异常={ex.GetType().Name}，清理异常={cleanupError.GetType().Name}：{cleanupError.Message}");
                return new(false, true, RoomSwitchStatus);
            }
            var prefix = reconnectActiveRoom ? "目标入房未完成，尝试恢复原服务器的房间：" : "目标入房未完成：";
            SetRoomSwitchStatus(prefix + ex.Message);
            AddLog($"[切房上线] {prefix}{ex.Message}（尚未向目标房间提交就绪确认，{logContext}，异常类型={ex.GetType().Name}）");
            return new(false, false, RoomSwitchStatus);
        }
        catch (Exception ex)
        {
            var unknown = submittedLeave || _unconfirmedRoomSwitch is not null;
            if (!unknown && orchestration != null && ex is IOException && !token.IsCancellationRequested)
                UpdateRoomOrchestrationExecution(orchestration.Id, current => current is
                    { IsArtifactsPurchase: true, SwitchState: "switching", OnlineRevoked: false, ConfirmedLeaveRequestId: null }
                        ? current with { SwitchState = "waiting", Message = ex.Message } : current, reasonCode: "switch_record_unavailable");
            var message = unknown ? "切换结果待核对：" + ex.Message : ex switch
            {
                OperationCanceledException when token.IsCancellationRequested => "切房已取消",
                OperationCanceledException when waitToken.IsCancellationRequested =>
                    "切房等待超时：" + (leaveWaitReason ?? "本机房间操作尚未结束"),
                OperationCanceledException => "切房已取消：" + ex.Message,
                _ => "切房失败：" + ex.Message,
            };
            // A lost leave reply is not authority to disconnect a possibly still active source.
            // Keep its transport available for the existing stop and batch cleanup paths.
            SetRoomSwitchStatus(message);
            var stage = readyAttempted ? "确认目标房间就绪及保存本机房间档案"
                : submittedLeave ? "核对原房间的离房结果" : "等待切房条件或核对原房间";
            AddLog($"[切房上线] {message}（步骤={stage}，{logContext}，异常类型={ex.GetType().Name}）");
            return new(false, unknown, message)
            {
                RetryableSourceUnavailable = !unknown && !confirmedLeave && !token.IsCancellationRequested
                    && (ex is BgiNotSentException or IOException or TimeoutException or ObjectDisposedException
                        || orchestration != null && ex is TaskCanceledException && !waitToken.IsCancellationRequested)
            };
        }
        finally
        {
            lock (_batchGate) _bgiRoomSwitchPreempting = false;
            FinishPurchaseHolderSwitchRelease(token);
            _roomPreviewClient = null;
            if (candidate is not null)
            {
                if (ReferenceEquals(candidate, _signalRClient))
                {
                    _controlAuthority.Revoke(candidate);
                    _signalRClient = null;
                }
                try { await candidate.DisposeAsync(); }
                catch (Exception ex) { AddLog($"[切房上线] 目标房间连接清理失败，连接是否释放待核对（{logContext}）。{ex.GetType().Name}：{ex.Message}"); }
            }
            if (_unconfirmedRoomSwitch is not null && _signalRClient is null)
                Application.Current?.Dispatcher.Invoke(() => { IsConnected = false; Members.Clear(); ResetRoomMemberRevision(); });
            _changingAssistantRoom = false;
            if (connectionGate) _connectionAttemptGate.Release();
            try { if (reconnectActiveRoom && !IsStandaloneMode && !_disposing) await ConnectSignalRAsync(); }
            finally
            {
                _assistantRoomSwitchCancellation = null;
                _assistantRoomSwitchGate.Release();
                if (!_disposing && Application.Current?.Dispatcher is { HasShutdownStarted: false } ui)
                    _ = ui.BeginInvoke(new Action(() =>
                    {
                        OnPropertyChanged(nameof(CanUseAssistantRoomMemberActions));
                        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
                    }));
            }
        }
    }

    private static void RequireSamePurchaseRoomInstance(string? expected, SignalRClient.PurchaseRoomAccess access)
    {
        if (expected == null) return;
        if (string.IsNullOrEmpty(access.RoomInstanceId)) throw new ControlChannelUnavailableException("房间实例暂未确认");
        if (expected != access.RoomInstanceId) throw new SignalRClient.RoomJoinRejectedException("原房间已被重建，已取消旧团购接续");
    }

    private async Task CheckPurchaseDepartureAsync(SignalRClient client, RoomOrchestrationExecutionRecord record,
        RoomOrchestrationIntent intent, CancellationToken ct)
    {
        var access = await client.ReadPurchaseRoomAccessAsync(ct);
        RequireSamePurchaseRoomInstance(record.SourceRoomInstanceId, access);
        if (!access.Joined) throw new ControlChannelUnavailableException("原房间成员状态待核对");
        if (access.RoomInstanceId != null && !UpdateRoomOrchestrationExecution(record.IntentId,
            old => old with { SourceRoomInstanceId = access.RoomInstanceId }, requireDurable: true))
            throw new IOException("原房间实例未能保存，尚未离房");
        var facts = await client.SyncArtifactsPurchaseAsync(new(RoomCode, false, false, 0,
            RegistrationProbe: true, RecoveryVersion: 1), ct);
        if (facts == null || facts.View == null && (facts.IsPurchaseRoom || facts.Persisted == false))
            throw new ControlChannelUnavailableException(facts?.Registration?.BlockedReason ?? "正在核对团购补跑和停止指令");
        if (PurchaseDepartureSuperseded(facts, record.Source.PlayerUid, record.BatchId, record.Generation,
            id => _purchaseState?.IsHandled(id) == true))
        {
            intent.CancellationReason = "已有新的团购请求、停止或重置，未执行旧轮切房";
            await intent.Lifetime.CancelAsync();
            throw new OperationCanceledException(intent.CancellationReason, ct);
        }
    }

    internal static bool PurchaseDepartureSuperseded(PurchaseSyncReply reply, string uid, string roundId, int generation,
        Func<string, bool> handled)
    {
        if (reply.Instructions.Any(i => !handled(i.Id) && (i.Kind is "ManualOnline" or "ResetLocal"
            || i.Kind == "StopPurchase" && (i.OnlineGeneration == null || i.OnlineGeneration >= generation)
            || i.Kind == "StartRound" && i.Context?.LocalUid == uid && i.RoundId != roundId))) return true;
        var view = reply.View;
        return view is { Ended: false } && view.Members.Any(m => m.Uid == uid && m.Role == "main" && m.Registered == true
            && (m.State is "Waiting" or "Deferred" || view.ActiveRounds?.Any(round => round.MainUid == uid && round.RoundId != roundId) == true));
    }

    private static bool IsTemporaryPurchasePreparationFailure(Exception error, CancellationToken budget)
        => error is IOException or TimeoutException or ObjectDisposedException or System.Net.Http.HttpRequestException
            or System.Net.WebSockets.WebSocketException or TaskCanceledException
            or BgiNotSentException { EvidenceCode: BgiNotSentException.ChannelNotReady or BgiNotSentException.PipeNotConnected }
            or GatewayErrorException { Code: "internal_error" or "service_unavailable" or "timeout" }
            or SignalRClient.RoomJoinRejectedException { Message: "加入控制房间失败，无法确认连接状态" }
            || error is OperationCanceledException and not BgiStateContinuationStoppedException && budget.IsCancellationRequested;

    private ControlStatus BuildTargetRoomStatus(AssistConfig config, AssistantRoomProfile profile)
    {
        var local = LatestLocalStatus;
        var completionConfig = new AssistConfig
        {
            RoomProfiles = config.RoomProfiles.ToList(), ActiveRoomProfileId = profile.Id,
            ServerUrl = config.GetRoomServerUrl(profile), PlayerUid = config.PlayerUid
        };
        profile.ApplyTo(completionConfig);
        return new ControlStatus
        {
            PlayerUid = config.PlayerUid, PlayerName = config.PlayerName, RoomCode = profile.RoomCode,
            BgiStatus = local?.BgiStatus ?? "unknown",
            BgiVersion = BgiVersionResolver.Resolve(_externalClient?.BgiVersion, config.BgiPath) ?? "",
            ConfigGroups = local?.ConfigGroups.ToList() ?? [], OneClickConfigs = local?.OneClickConfigs.ToList() ?? [],
            ScheduledOnlineTime = profile.ScheduledOnlineTime, ExpectedHoeingPlayers = profile.ExpectedHoeingPlayers,
            OnlineHoeingGroupNames = [.. profile.OnlineHoeingGroupNames], OnlineHoeingGroupTypes = [.. profile.OnlineHoeingGroupTypes],
            QuickCommands = new(profile.QuickCommands),
            HoeingCompletionAction = CoordinatedCompletionAction.FromSettings(CompletionPolicyFields.Snapshot(completionConfig), completionConfig),
            TaskStatusAvailable = local?.HasFreshTaskStatus(DateTimeOffset.UtcNow) == true,
            TaskRunning = local?.TaskRunning == true, CurrentTaskName = local?.CurrentTaskName,
        };
    }

    private readonly Dictionary<string, bool> _roomScheduleSuppressed = new(StringComparer.Ordinal);

    private async Task<bool> RecheckAssistantRoomSwitchAsync(string? expectedRequestId = null, Func<bool>? stillAuthorized = null,
        bool keepLocalPurchaseReset = false, bool waitForRelease = false)
    {
        if (!await _assistantRoomSwitchGate.WaitAsync(0)) return false;
        var confirmed = false;
        var logRequestId = expectedRequestId;
        try
        {
            if (_disposing || _unconfirmedRoomSwitch is not { } record || _config is not { StandaloneMode: false } config
                || expectedRequestId is not null && record.RequestId != expectedRequestId
                || stillAuthorized?.Invoke() == false) return false;
            logRequestId = record.RequestId;
            // In-flight records from the old shared-address version have no TargetServerUrl.
            var targetServer = record.TargetServerUrl ?? record.ServerUrl;
            if (record.Uid != config.PlayerUid || AssistantRoomHasBatch()
                || !((config.ActiveRoomProfileId == record.OriginalProfileId && RoomServerAddress.Same(config.ServerUrl, record.ServerUrl))
                    || (config.ActiveRoomProfileId == record.TargetProfileId && RoomServerAddress.Same(config.ServerUrl, targetServer))))
            {
                SetRoomSwitchStatus("切换结果待核对：原执行身份已变化或联机尚未收尾");
                AddLog($"[切房上线] 重新检查未通过，原切房记录继续保留。本次未能同时核对玩家身份、房间档案与服务器，以及本机联机任务的清理状态（切房请求ID={record.RequestId}）");
                return false;
            }
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var retainedSource = _signalRClient;
            var retainedIdentity = retainedSource?.DesktopControlContext;
            ControlRoomPlayersUpdate? retainedSourceSnapshot = null;
            void RequireCurrentRequest()
            {
                if (_disposing || stillAuthorized?.Invoke() == false || !ReferenceEquals(config, _config)
                    || _unconfirmedRoomSwitch != record || !ReferenceEquals(_signalRClient, retainedSource)
                    || config.PlayerUid != record.Uid || config.StandaloneMode || AssistantRoomHasBatch())
                    throw new InvalidOperationException("原切房记录、网页授权或执行端已变化");
            }
            if (waitForRelease) SetRoomSwitchStatus($"正在核对切房结果：{record.OriginalRoom} → {record.TargetRoom}");
            // 手动检查时只重读占用状态。每次重新核对两房，不能沿用上次的原房间释放证据。
            for (var attempt = 1; ; attempt++)
            {
                RequireCurrentRequest();
                retainedSourceSnapshot = null;
                var waitingForTarget = false;
                foreach (var (id, code, address, isTarget) in new[]
                    { (record.OriginalProfileId, record.OriginalRoom, record.ServerUrl, false),
                      (record.TargetProfileId, record.TargetRoom, targetServer, true) })
                {
                    if (string.IsNullOrEmpty(code) || isTarget && !record.ReadyAttempted) continue;
                    var profile = config.RoomProfiles.SingleOrDefault(p => p.Id == id && p.RoomCode == code
                        && RoomServerAddress.Same(config.GetRoomServerUrl(p), address));
                    if (profile is null || !RoomServerAddress.TryNormalize(address, out var server))
                        throw new InvalidOperationException("待核对的服务器或档案已变化");
                    RequireCurrentRequest();
                    await using var probe = new MhaGatewayClient();
                    await probe.ConnectAsync(server, config.BypassSystemProxy, budget.Token);
                    RequireCurrentRequest();
                    var reply = await probe.InvokeCommandAsync("control.roomAccess", new { roomCode = code, password = profile.Password, playerUid = config.PlayerUid }, ct: budget.Token);
                    RequireCurrentRequest();
                    if (reply.Payload?["success"]?.GetValue<bool>() != true || reply.Payload?["busy"]?.GetValue<bool>() != false
                        || reply.Payload?["joined"] is null)
                        throw new InvalidOperationException("房间 " + profile.Name + "（" + server + "）未确认释放批次责任");
                    if (!reply.Payload["joined"]!.GetValue<bool>()) continue;
                    if (isTarget)
                    {
                        if (!waitForRelease || attempt == 3)
                            throw new InvalidOperationException($"目标房间「{profile.Name}」仍有同 UID 的未退出会话。请核对其他执行端是否仍在该房间，确认退出后重新检查");
                        waitingForTarget = true;
                        SetRoomSwitchStatus($"目标房间「{profile.Name}」仍有未退出会话，正在重新核对（{attempt}/3）");
                        break;
                    }
                    if (retainedSource?.CurrentRoomCode != code || !RoomServerAddress.Same(retainedSource.CurrentServerUrl, server)
                        || await retainedSource.ReadConfirmedRoomSnapshotAsync(record.Uid, config.ClientInstanceId, budget.Token) is not { } snapshot)
                        throw new InvalidOperationException($"原房间「{profile.Name}」仍有未退出会话，无法确认是本机原连接");
                    retainedSourceSnapshot = snapshot;
                }
                if (!waitingForTarget) break;
                await Task.Delay(TimeSpan.FromSeconds(2), budget.Token);
            }
            if (IsBgiRunning && (LatestLocalStatus?.HasFreshTaskStatus(DateTimeOffset.UtcNow) != true
                || LatestLocalStatus is { TaskRunning: true } or { AutoHoeingRunning: true }))
                throw new InvalidOperationException("本机 BGI 尚未确认空闲；可使用原有停止入口后重新检查");
            RequireCurrentRequest();
            if (retainedSourceSnapshot is not null && (retainedSource is not { IsControlRoomReady: true }
                || retainedSource.DesktopControlContext != retainedIdentity))
                throw new InvalidOperationException("原房间连接在核对中改变");
            if (retainedSourceSnapshot is null && config.ActiveRoomProfileId == record.OriginalProfileId)
                ClearDepartedRoomOnlineIntent(GetRoomOrchestrationKey(config.ActiveRoomProfile), keepLocalPurchaseReset);
            ClearAssistantRoomSwitchRecord();
            confirmed = true;
            SetRoomSwitchStatus("已确认原请求终止，未恢复自动流程");
            AddLog($"[切房上线] 重新检查已确认原请求终止，未恢复自动流程（切房请求ID={record.RequestId}，原房间={record.OriginalRoom}，目标房间={record.TargetRoom}）");
            if (retainedSourceSnapshot is { } full)
                retainedSource!.ApplyRoomSnapshot(full);
            else
            {
                if (retainedSource is not null)
                {
                    retainedSource.RetireForReplacement();
                    _controlAuthority.Revoke(retainedSource);
                    _signalRClient = null;
                    await retainedSource.DisposeAsync();
                }
                await ConnectSignalRAsync();
            }
        }
        catch (Exception ex)
        {
            SetRoomSwitchStatus((confirmed ? "原请求已终止，恢复连接时中断：" : "切换结果待核对：") + ex.Message);
            var result = confirmed ? "原切房请求已确认终止，随后恢复房间连接或刷新状态时中断" : "原切房请求的结果仍待核对";
            AddLog($"[切房上线] {result}（切房请求ID={logRequestId ?? "未取得"}）。{ex.GetType().Name}：{ex.Message}");
        }
        finally
        {
            _assistantRoomSwitchGate.Release();
            if (!_disposing && Application.Current?.Dispatcher is { HasShutdownStarted: false } ui)
                _ = ui.BeginInvoke(new Action(System.Windows.Input.CommandManager.InvalidateRequerySuggested));
        }
        return confirmed;
    }

    private long _appliedRoomMemberRevision;
    private string? _roomMemberEpoch;
    private int _requestingFullRoomSnapshot;
    private void ResetRoomMemberRevision()
    {
        _appliedRoomMemberRevision = 0;
        _roomMemberEpoch = null;
    }

    private bool AcceptAssistantRoomMembers(SignalRClient client, ControlRoomPlayersUpdate update)
    {
        if (_disposing || client.IsRetired) return false;
        var preview = ReferenceEquals(client, _roomPreviewClient);
        if (!preview && (client.ControlContext != CurrentControlContext() || client.CurrentRoomCode != RoomCode
            || !RoomServerAddress.Same(client.CurrentServerUrl, _config?.ServerUrl))) return false;
        if (!preview && !ReferenceEquals(client, _signalRClient) && !ReferenceEquals(client, _pendingControlClient)) return false;
        if (!preview && RoomSwitchBlocksRoomOperations) return false;
        var epoch = client.DesktopControlContext;
        if (_roomMemberEpoch != epoch)
        {
            _roomMemberEpoch = epoch;
            _appliedRoomMemberRevision = 0;
        }
        if (update.Revision <= 0) return true;
        if (update.Revision <= _appliedRoomMemberRevision) return false;
        if (!update.Full && update.BaseRevision is { } baseline && baseline != _appliedRoomMemberRevision)
        {
            if (Interlocked.CompareExchange(ref _requestingFullRoomSnapshot, 1, 0) == 0)
                ObserveOnlineTask(RefreshAssistantRoomSnapshotAsync(client), "补取房间成员全量");
            return false;
        }
        _appliedRoomMemberRevision = update.Revision;
        return true;
    }

    private async Task RefreshAssistantRoomSnapshotAsync(SignalRClient client)
    {
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var full = await client.ReadRoomSnapshotAsync(budget.Token);
            if (full is { Full: true }) client.ApplyRoomSnapshot(full);
        }
        finally { Interlocked.Exchange(ref _requestingFullRoomSnapshot, 0); }
    }

    private readonly SemaphoreSlim _roomProfileEditGate = new(1, 1);

    // Both the desktop editor and the owner Web editor use these validation, persistence and
    // rollback paths. The Web editor supplies an optimistic revision, the desktop editor an
    // actual selected profile object. Neither can overwrite a removed/replaced profile.
    private sealed class RoomProfileEditRejectedException(string message, string? webMessage = null) : InvalidOperationException(message)
    {
        public string WebMessage { get; } = webMessage ?? message;
    }

    private sealed class RoomProfileCreateIncompleteException(string roomCode, Exception inner)
        : IOException($"服务器已确认房间 {roomCode}。{(inner is RoomProfileEditRejectedException ? inner.Message : "本机档案未能保存。")}请重试保存原房间。", inner)
    {
        public string RoomCode { get; } = roomCode;
    }

    private sealed class RoomProfileTypeSaveIncompleteException(bool profileSaved, Exception inner)
        : IOException(profileSaved
            ? "服务器已确认房型设置，本机档案已写入，但未能核对最新状态；请重新读取，不会自动重发。"
            : "服务器已确认房型设置，但本机档案未能保存；请重新读取房间和本机档案，不会自动重发。", inner)
    {
    }

    private static string EffectiveLocalRoomProfileId(AssistConfig config)
        => string.IsNullOrEmpty(config.LocalRoomProfileId) ? config.ActiveRoomProfile?.Id ?? "" : config.LocalRoomProfileId;

    private void VerifyAssistantRoomProfileEditable(AssistConfig config, string? expectedRevision = null)
    {
        if (_disposing || RoomSwitchHasPendingRequest || RoomSwitchBlocksRoomOperations || !CanEditConfiguration
            || !ReferenceEquals(config, _config) || _configManager is null)
            throw new RoomProfileEditRejectedException("房间或本机设置已变化，请重新打开房间管理");
        if (expectedRevision is not null && expectedRevision != RoomProfilesWebRevision(config))
            throw new RoomProfileEditRejectedException("房间档案已变化，请重新读取后修改");
    }

    private sealed record ChuanSanEdit(string ProfileId, ChuanSanRoomSettings Settings);
    private sealed record ChuanSanPoolEdit(string ProfileId, ChuanSanPoolRequest Request);
    private sealed record ChuanSanLaunchEdit(string ProfileId, HolderLaunchRoomRequest Request);
    private sealed record ChuanSanView(string ProfileId, string Name, OwnedAssistantRoom Room);

    // 只允许同 UID 的受控实例读写自己当前房间。凭据留在执行端，不接受调用者传入地址、房号或密码。
    internal async Task<RemoteCenterReply> ExecuteChuanSanSettingsAsync(RemoteCenterRequest request)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect == null || !IsExecutorMode || _config is not { ActiveRoomProfile: { } profile } config
            || request.TargetInstanceId != config.ClientInstanceId || request.ExpectedMachineId != HostMachineIdentity.Current
            || IsStandaloneMode || !CanEditConfiguration)
            return RemoteCenterReply.Rejected("请重新连接目标执行端并核对当前房间。");
        var context = CurrentControlContext();
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var uid = config.PlayerUid;
        var code = profile.RoomCode;
        var password = profile.Password;
        void VerifyTarget()
        {
            VerifyAssistantRoomProfileEditable(config);
            if (!IsExecutorMode || CurrentControlContext() != context || !ReferenceEquals(profile, config.ActiveRoomProfile)
                || !MatchesSavedPurchaseRoom(config, profile, server, code, password))
                throw new InvalidOperationException("执行端房间已变化，请重新读取。");
        }
        VerifyTarget();
        if (request.Operation is "room.chuansan.rules" or "room.chuansan.rules.save")
        {
            if (!IsChuanSanRoom) return RemoteCenterReply.Rejected("房型已变化");
            if (request.Operation == "room.chuansan.rules.save")
            {
                var edit = JsonSerializer.Deserialize<RoomExecutionRuleEdit>(request.PayloadJson ?? "null");
                if (edit?.RoomType != ControlRoomType.ChuanSan || edit.Revision != request.ExpectedRevision)
                    return RemoteCenterReply.Rejected("传三设置版本不匹配");
                var result = await SaveRoomRulesAsync(profile, edit);
                VerifyTarget();
                return RemoteCenterReply.Ok(result);
            }
            var rules = await ReadRoomRulesAsync(profile, CancellationToken.None);
            VerifyTarget();
            return RemoteCenterReply.Ok(rules);
        }
        if (request.Operation == "room.chuansan.launch")
        {
            var edit = JsonSerializer.Deserialize<ChuanSanLaunchEdit>(request.PayloadJson ?? "null");
            if (edit?.ProfileId != profile.Id || edit.Request?.RoomCode != code || !IsChuanSanRoom
                || edit.Request.Operation is not ("read" or "save" or "pair")
                || _signalRClient is not { IsControlRoomReady: true, SupportsChuanSan: true } client || client.CurrentRoomCode != code)
                return RemoteCenterReply.Rejected("请核对传三房间和启动器操作");
            var launch = await client.ManageHolderLaunchAsync(edit.Request with { Managed = true }, CancellationToken.None);
            VerifyTarget();
            if (client != _signalRClient || !launch.IsChuanSan && launch.Accepted)
                return RemoteCenterReply.Rejected("执行端房间已变化，请重新读取");
            return RemoteCenterReply.Ok(launch);
        }
        if (request.Operation == "room.chuansan.pool")
        {
            var edit = JsonSerializer.Deserialize<ChuanSanPoolEdit>(request.PayloadJson ?? "null");
            if (edit?.ProfileId != profile.Id || edit.Request?.RoomCode != code)
                return RemoteCenterReply.Rejected("账号池目标已变化");
            var pool = await AssistantRoomOwnership.ManageChuanSanPoolAsync(server, config.BypassSystemProxy,
                edit.Request with { PlayerUid = uid, Password = password }, VerifyTarget, CancellationToken.None);
            return RemoteCenterReply.Ok(pool);
        }
        if (request.Operation == "room.chuansan.save")
        {
            var edit = JsonSerializer.Deserialize<ChuanSanEdit>(request.PayloadJson ?? "null");
            if (edit?.ProfileId != profile.Id || edit.Settings == null || string.IsNullOrEmpty(request.ExpectedRevision))
                return RemoteCenterReply.Rejected("目标房间或传三设置版本已变化，请重新读取。");
            await AssistantRoomOwnership.SaveRoomTypeAsync(server, uid, code, password, config.BypassSystemProxy,
                ControlRoomType.ChuanSan, edit.Settings, VerifyTarget, request.ExpectedRevision);
            VerifyTarget();
            return RemoteCenterReply.Ok();
        }
        var info = await AssistantRoomOwnership.ReadMemberRoomAsync(server, uid, code, password, config.BypassSystemProxy, CancellationToken.None);
        VerifyTarget();
        if (info.RoomType != ControlRoomType.ChuanSan) return RemoteCenterReply.Ok();
        return RemoteCenterReply.Ok(new ChuanSanView(profile.Id, profile.Name, info));
    }

    private async Task<bool> TryEditRemoteChuanSanAsync(MainWindow owner, RemoteCenterTarget target)
    {
        try
        {
            var window = await PrepareRemoteChuanSanAsync(owner, target, CancellationToken.None);
            if (window == null) return false;
            window.ShowDialog();
        }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "传三设置"); }
        return true;
    }

    private async Task<AssistantRoomProfilesWindow?> PrepareRemoteChuanSanAsync(MainWindow owner, RemoteCenterTarget target, CancellationToken token)
    {
        var context = CurrentControlContext();
        var machine = target.ForceLocal && string.IsNullOrEmpty(target.MachineId) ? HostMachineIdentity.Current : target.MachineId;
        var instance = target.ClientInstanceId;
        var uid = target.PlayerUid;
        void VerifyTarget()
        {
            if (!IsObserverMode || CurrentControlContext() != context || owner.ActiveMistletoe.RemoteTarget != target
                || target.PlayerUid != uid || target.ClientInstanceId != instance || !target.Online
                || !target.ForceLocal && (target.MachineId != machine || !RemoteCenterTargets.Contains(target)))
                throw new InvalidOperationException("执行端已变化，请重新连接后读取传三设置。");
        }
        VerifyTarget();
        var reply = await RequestRemoteCenterAsync(target, "room.chuansan.get", cancellationToken: token, expectedMachineId: machine);
        token.ThrowIfCancellationRequested();
        VerifyTarget();
        if (reply.Status != "ok") throw new InvalidOperationException(reply.Message);
        if (reply.PayloadJson == null) return null;
        var view = JsonSerializer.Deserialize<ChuanSanView>(reply.PayloadJson);
        if (view?.Room is not { RoomType: ControlRoomType.ChuanSan, ChuanSanSettings: not null } room
            || room.RoomCode != RoomCode || room.Members == null || room.ChuanSanRevision == null)
            throw new InvalidOperationException("目标端未返回完整的传三设置，请重新读取。");
        var profile = new AssistantRoomProfile { Id = view.ProfileId, Name = view.Name, RoomCode = room.RoomCode,
            RoomType = room.RoomType, ServerUrl = _config!.ServerUrl, TeamUids = room.Members.Select(m => m.Uid).ToList() };
        var window = new AssistantRoomProfilesWindow([profile], profile.Id, () => profile.Id, profile.ServerUrl, uid,
            async (_, draft, _) =>
            {
                VerifyTarget();
                if (draft.ChuanSanSettings is { } settings)
                {
                    var saved = await RequestRemoteCenterAsync(target, "room.chuansan.save", new ChuanSanEdit(profile.Id, settings),
                        draft.ChuanSanRevision, expectedMachineId: machine);
                    VerifyTarget();
                    if (saved.Status != "ok") throw new InvalidOperationException(saved.Message);
                }
                return (profile, null);
            }, _ => { }) { Owner = owner, DataContext = this };
        async Task<string> RequestSettings(string operation, object? data, string? version, CancellationToken ct)
        {
            VerifyTarget();
            var result = await RequestRemoteCenterAsync(target, operation, data, version, cancellationToken: ct, expectedMachineId: machine);
            VerifyTarget();
            if (result.Status != "ok") throw new InvalidOperationException(result.Message);
            return result.PayloadJson ?? "null";
        }
        window.ReadRemoteRules = async ct => JsonSerializer.Deserialize<RoomExecutionRules>(await RequestSettings("room.chuansan.rules", null, null, ct));
        window.SaveRemoteRules = async edit => JsonSerializer.Deserialize<RoomExecutionRuleReply>(await RequestSettings("room.chuansan.rules.save", edit, edit.Revision, CancellationToken.None))
            ?? throw new InvalidOperationException("未确认传三规则保存结果");
        window.ReadRemoteChuanSan = async ct =>
        {
            var updated = JsonSerializer.Deserialize<ChuanSanView>(await RequestSettings("room.chuansan.get", null, null, ct));
            if (updated?.ProfileId != profile.Id || updated.Room.RoomCode != room.RoomCode || updated.Room.ChuanSanSettings == null)
                throw new InvalidOperationException("目标房间已变化");
            return updated.Room;
        };
        window.SaveRemoteChuanSan = async (settings, revision) =>
        {
            await RequestSettings("room.chuansan.save", new ChuanSanEdit(profile.Id, settings), revision, CancellationToken.None);
            return await window.ReadRemoteChuanSan(CancellationToken.None);
        };
        window.PoolExchange = async (request, ct) =>
        {
            VerifyTarget();
            var result = await RequestRemoteCenterAsync(target, "room.chuansan.pool", new ChuanSanPoolEdit(profile.Id, request),
                cancellationToken: ct, expectedMachineId: machine);
            VerifyTarget();
            return result.Status == "ok" && result.PayloadJson != null
                ? JsonSerializer.Deserialize<ChuanSanPoolReply>(result.PayloadJson)! : new(false, result.Message);
        };
        var launcher = new HolderLaunchCard(room.RoomCode, profile.ServerUrl, async (request, ct) =>
        {
            VerifyTarget();
            var result = await RequestRemoteCenterAsync(target, "room.chuansan.launch", new ChuanSanLaunchEdit(profile.Id, request),
                cancellationToken: ct, expectedMachineId: machine);
            VerifyTarget();
            return result.Status == "ok" && result.PayloadJson != null
                ? JsonSerializer.Deserialize<HolderLaunchRoomReply>(result.PayloadJson)! : new(Message: result.Message, Accepted: false);
        }, id => room.Members.FirstOrDefault(m => m.Uid == id)?.Name ?? id);
        window.ShowRemoteChuanSan(room, target.Label, launcher);
        return window;
    }

    private async Task EditAssistantRoomsAsync()
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null || RoomSwitchHasPendingRequest || !CanEditConfiguration
            || _config is not { } config || _configManager is null) return;
        if (IsObserverMode && IsChuanSanRoom && Application.Current.MainWindow is MainWindow owner
            && owner.ActiveMistletoe.RemoteTarget is { } target && await TryEditRemoteChuanSanAsync(owner, target)) return;
        config.FillLegacyRoomServerUrls();
        config.EnsureLocalRoomProfile();
        if (IsObserverMode && _signalRClient is { } client)
            await RefreshPurchaseMonitorRoomAsync(client, waitForCurrent: true);
        if (!ReferenceEquals(config, _config)) return;
        CreateRoomProfilesWindow(config).ShowDialog();
    }

    private AssistantRoomProfilesWindow CreateRoomProfilesWindow(AssistConfig config, bool forMember = false)
    {
        var window = new AssistantRoomProfilesWindow(config.RoomProfiles.ToList(), config.ActiveRoomProfileId, () => config.LocalRoomProfileId,
            config.ServerUrl, config.PlayerUid,
            (selected, draft, create) => SaveAssistantRoomProfileAsync(config, selected, draft, create),
            selected => RemoveAssistantRoomProfile(config, selected),
            profileIds => ExportAssistantRoomBook(config, profileIds), text => MergeAssistantRoomBook(config, text),
            config.StandaloneMode ? null : (server, ct) =>
            {
                VerifyAssistantRoomProfileEditable(config);
                return AssistantRoomOwnership.ListAsync(server, config.PlayerUid, config.BypassSystemProxy,
                    SavedCredentialsForServer(config, server), ct);
            },
            (server, code, viaMembership) =>
            {
                VerifyAssistantRoomProfileEditable(config);
                var password = viaMembership ? SavedCredentialsForServer(config, server).FirstOrDefault(credential => credential.RoomCode == code)?.Password
                    ?? throw new RoomProfileEditRejectedException("此房间的本机凭据已变化，请重新查询") : null;
                return AssistantRoomOwnership.DeleteAsync(server, config.PlayerUid, code, config.BypassSystemProxy, password);
            }, config.StandaloneMode || forMember ? null : (server, code, password, ct) =>
            {
                VerifyAssistantRoomProfileEditable(config);
                return AssistantRoomOwnership.ReadMemberRoomAsync(server, config.PlayerUid, code, password, config.BypassSystemProxy, ct);
            }, config.StandaloneMode || forMember ? null : (profile, server, info) =>
            {
                var code = profile.RoomCode;
                var password = profile.Password;
                var uid = config.PlayerUid;
                bool Connected() => ReferenceEquals(config.ActiveRoomProfile, profile) && _signalRClient is { } client
                    && PurchaseRoomConnectionCurrent(client) && client.CurrentRoomCode == code
                    && RoomServerAddress.Same(UnifiedRoomServer.Apply(client.CurrentServerUrl), server);
                var memberAccess = info?.SupportsPurchaseSettings == true;
                if (!memberAccess && !Connected()) return null;
                void VerifyTarget()
                {
                    VerifyAssistantRoomProfileEditable(config);
                    if (uid != config.PlayerUid || !MatchesSavedPurchaseRoom(config, profile, server, code, password))
                        throw new RoomProfileEditRejectedException("房间档案已变化，请重新读取后修改");
                }
                return new HolderLaunchCard(code, server, (request, ct) =>
                {
                    VerifyTarget();
                    request = request with { Managed = true };
                    if (memberAccess && (request.Operation == "read" || request.Operation == "save" && !Connected()))
                        return AssistantRoomOwnership.MemberHolderLaunchAsync(server, uid, password, config.BypassSystemProxy, request, VerifyTarget, ct);
                    return Connected() && _signalRClient is { } authority
                        ? authority.ManageHolderLaunchAsync(request, ct)
                        : Task.FromResult(new HolderLaunchRoomReply(Message: "请先连接目标房间。", Accepted: false));
                }, id => info?.Members?.FirstOrDefault(m => m.Uid == id)?.Name ?? id, Connected)
                {
                    LocalUid = config.ObserverMode ? null : uid,
                    HasLocalGrant = SessionAuthorized,
                    ToggleLocalGrant = ToggleHolderSession
                };
            }, monitorOnly: IsObserverMode)
        { Owner = Application.Current.MainWindow, DataContext = this };
        window.PoolExchange = (request, ct) =>
        {
            var server = UnifiedRoomServer.Apply(config.RoomProfiles.Single(p => p.RoomCode == request.RoomCode && p.Password == request.Password).ServerUrl);
            void VerifyTarget()
            {
                VerifyAssistantRoomProfileEditable(config);
                if (config.PlayerUid != request.PlayerUid || !config.RoomProfiles.Any(p => MatchesSavedPurchaseRoom(config, p, server, request.RoomCode, request.Password)))
                    throw new RoomProfileEditRejectedException("原房间已变化，请重新读取");
            }
            VerifyTarget();
            return AssistantRoomOwnership.ManageChuanSanPoolAsync(server, config.BypassSystemProxy, request, VerifyTarget, ct);
        };
        return window;
    }

    private static bool MatchesSavedPurchaseRoom(AssistConfig config, AssistantRoomProfile profile, string server, string code, string password) =>
        !config.StandaloneMode && config.RoomProfiles.Contains(profile) && config.RoomProfiles.Count(p => p.Id == profile.Id) == 1
        && profile.RoomCode == code && profile.Password == password && !string.IsNullOrWhiteSpace(password)
        && RoomServerAddress.Same(UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile)), server);

    internal static AssistantRoomCredential[] SavedCredentialsForServer(AssistConfig config, string server)
    {
        // Only saved credentials for the exact normalized server; never reuse passwords from a draft or another server.
        return config.RoomProfiles.Where(profile => profile is not null && RoomBookTransfer.IsValidRoomCode(profile.RoomCode)
                && RoomServerAddress.Same(profile.Id == config.ActiveRoomProfileId ? config.ServerUrl : config.GetRoomServerUrl(profile), server))
            .OrderByDescending(profile => profile.Id == config.ActiveRoomProfileId)
            .Select(profile => new AssistantRoomCredential(profile.RoomCode,
                profile.Id == config.ActiveRoomProfileId ? config.ControlRoomPassword : profile.Password))
            .Where(credential => !string.IsNullOrWhiteSpace(credential.Password))
            .DistinctBy(credential => credential.RoomCode, StringComparer.Ordinal)
            .Take(RoomBookTransfer.MaxRoomBookEntries).ToArray();
    }

    private string ExportAssistantRoomBook(AssistConfig config, IReadOnlyCollection<string>? profileIds)
    {
        if (!_roomProfileEditGate.Wait(0)) throw new RoomProfileEditRejectedException("另一个房间档案正在保存，请稍后重新读取");
        try
        {
            VerifyAssistantRoomProfileEditable(config);
            if (!TryEnterConfigTransferOperation("room_profile_edit", out var operation))
                throw new RoomProfileEditRejectedException(ConfigTransferBlockedMessage);
            using var transfer = operation;
            using var writing = _configManager!.AcquireWriteGate();
            return RoomBookTransfer.Export(config, profileIds);
        }
        finally { _roomProfileEditGate.Release(); }
    }

    private RoomBookMergeResult MergeAssistantRoomBook(AssistConfig config, string text)
    {
        if (!_roomProfileEditGate.Wait(0)) throw new RoomProfileEditRejectedException("另一个房间档案正在保存，请稍后重新读取");
        try
        {
            VerifyAssistantRoomProfileEditable(config);
            if (!TryEnterConfigTransferOperation("room_profile_edit", out var lease))
                throw new RoomProfileEditRejectedException(ConfigTransferBlockedMessage);
            using var transfer = lease;
            RoomBookMergeResult result;
            lock (_batchGate)
            {
                VerifyAssistantRoomProfileEditable(config);
                result = _configManager!.MergeRoomBook(config, text);
            }
            if (result.ImportedCount > 0)
            {
                // Persistence is already confirmed, so a view observer's failure cannot turn
                // the merge into a misleading failure receipt or cause a duplicate import.
                try { NotifyRoomProfilesCore(reconcileSessions: false); }
                catch (Exception ex) { AddLog("房间簿已保存，界面刷新失败：" + ex.Message); }
            }
            return result;
        }
        finally { _roomProfileEditGate.Release(); }
    }

    private (string Label, string Server, string Code, bool Active, int Index) ValidateAssistantRoomDraft(
        AssistConfig config, AssistantRoomProfile? selected, AssistantRoomDraft draft, bool create, bool confirmedCreation = false)
    {
        var label = draft.Name.Trim();
        if (label.Length is 0 or > 64 || config.RoomProfiles.Any(p => p != selected
            && string.Equals(p.Name, label, StringComparison.OrdinalIgnoreCase)))
            throw new RoomProfileEditRejectedException("档案名称必须填写，并且不能与本机其他房间重名");
        if (!RoomServerAddress.TryNormalize(draft.ServerUrl, out var server))
            throw new RoomProfileEditRejectedException("服务器地址必须是有效的 http 或 https 基地址");
        if (draft.ExpectedPlayers is < 1 or > 4)
            throw new RoomProfileEditRejectedException("预期开锄人数必须是 1–4 人");
        var exactCode = RoomBookTransfer.UsesExactRoomCode(selected);
        var code = exactCode ? draft.RoomCode.Trim() : draft.RoomCode.Trim().ToUpperInvariant();
        var uids = draft.MemberUids;
        var active = selected is not null && selected.Id == config.ActiveRoomProfileId;
        var index = selected is null ? -1 : config.RoomProfiles.IndexOf(selected);
        if (selected is not null && index < 0)
            throw new RoomProfileEditRejectedException("该档案已被移除或更新");
        if (create)
        {
            if (code.Length != 0 || config.StandaloneMode)
                throw new RoomProfileEditRejectedException("请在联网模式按完整成员 UID 建房");
            if (selected is null && config.RoomProfiles.Count >= RoomBookTransfer.MaxProfiles)
                throw new RoomProfileEditRejectedException($"本机最多保存 {RoomBookTransfer.MaxProfiles} 个房间档案");
            if (!AssistantRoomDraft.HasValidMemberUids(uids, config.PlayerUid))
                throw new RoomProfileEditRejectedException("请填写有效的成员 UID，并将本机玩家的 UID 加入名单");
            if (string.IsNullOrWhiteSpace(draft.Password) || draft.Password.Length > 128)
                throw new RoomProfileEditRejectedException("请填写房间密码，最多 128 个字符");
            return (label, server, code, active, index);
        }
        if (selected is not null && selected.Id == EffectiveLocalRoomProfileId(config)
            && (selected.RoomCode != code || !RoomServerAddress.Same(config.GetRoomServerUrl(selected), server)
                || !confirmedCreation && draft.Password != selected.Password || !uids.SequenceEqual(selected.TeamUids, StringComparer.Ordinal)))
            throw new RoomProfileEditRejectedException("本机房间凭据和成员请在本机设置中修改");
        if (active)
        {
            if (selected!.RoomCode != code || !RoomServerAddress.Same(config.ServerUrl, server)
                || !confirmedCreation && draft.Password != config.ControlRoomPassword || !uids.SequenceEqual(config.TeamUids, StringComparer.Ordinal))
                throw new RoomProfileEditRejectedException("不能在这里改变正在使用的服务器或入房凭据，可添加另一个房间档案后切换");
            if (draft.ExpectedPlayers != config.ExpectedHoeingPlayers && (AssistantRoomHasBatch() || _intentLifecycle.IsOnlineReady))
                throw new RoomProfileEditRejectedException("当前房间正在等待开锄或执行任务，请等本轮结束再修改开锄人数");
        }
        else
        {
            if (selected is null && config.RoomProfiles.Count >= RoomBookTransfer.MaxProfiles)
                throw new RoomProfileEditRejectedException($"本机最多保存 {RoomBookTransfer.MaxProfiles} 个房间档案");
            if (!AssistantRoomDraft.HasValidMemberUids(uids, config.PlayerUid))
                throw new RoomProfileEditRejectedException("请填写有效的成员 UID，并将本机玩家的 UID 加入名单");
            if (string.IsNullOrWhiteSpace(draft.Password) || draft.Password.Length > 128)
                throw new RoomProfileEditRejectedException("请填写房间密码，最多 128 个字符");
            if (exactCode ? !RoomBookTransfer.IsValidRoomCode(code) : code.Length != 6 || code.Any(c => !char.IsAsciiLetterOrDigit(c)))
                throw new RoomProfileEditRejectedException(exactCode ? "房间号须为 1–128 位字母、数字、下划线或短横线" : "请输入服务器上的 6 位房间号");
            if (config.RoomProfiles.Any(p => p != selected && p.RoomCode == code && RoomServerAddress.Same(config.GetRoomServerUrl(p), server)))
                throw new RoomProfileEditRejectedException("此服务器上的这个房间已保存，请编辑已有档案");
        }
        return (label, server, code, active, index);
    }

    private async Task<(AssistantRoomProfile Profile, string? Notice)> SaveAssistantRoomProfileAsync(AssistConfig config, AssistantRoomProfile? selected,
        AssistantRoomDraft draft, bool create, string? expectedRevision = null, Func<bool>? stillAuthorized = null, string? expectedRoomType = null)
    {
        AssistantRoomProfile? FindSavedRoom(string code) => config.RoomProfiles.FirstOrDefault(p => p.RoomCode == code
            && RoomServerAddress.Same(config.GetRoomServerUrl(p), draft.ServerUrl));
        void VerifyEditable()
        {
            if (stillAuthorized?.Invoke() == false)
                throw new RoomProfileEditRejectedException("原网页授权或执行端已变化，本次未保存");
            VerifyAssistantRoomProfileEditable(config, expectedRevision);
        }
        if (!_roomProfileEditGate.Wait(0)) throw new RoomProfileEditRejectedException("另一个房间档案正在保存，请稍后重新读取");
        string? createdRoomCode = null;
        bool memberPurchaseSaved = false;
        bool potSettingsSaved = false;
        var roomTypeSaved = false;
        var profileSaved = false;
        string? notice = null;
        try
        {
            VerifyEditable();
            if (!TryEnterConfigTransferOperation("room_profile_edit", out var lease))
                throw new RoomProfileEditRejectedException(ConfigTransferBlockedMessage);
            using var transfer = lease;
            if (create && selected is not null)
                throw new RoomProfileEditRejectedException("请从「添加房间」发起建房");
            var existing = create ? FindSavedRoom(AssistConfigManager.GenerateControlRoomCode(draft.MemberUids)) : null;
            var validated = ValidateAssistantRoomDraft(config, existing ?? selected, draft, create);
            if (draft.RoomType != null && (!ControlRoomType.IsValid(draft.RoomType) || config.StandaloneMode))
                throw new RoomProfileEditRejectedException("房间类型无效，联网模式才能设置共享类型");
            if (!create && stillAuthorized != null && draft.RoomType != null && !ControlRoomType.IsValid(expectedRoomType))
                throw new RoomProfileEditRejectedException("未确认原房间类型，请重新读取房间后再保存。");
            if (draft.GameNicknames is { } nicknames && (config.StandaloneMode || nicknames.Any(pair =>
                    !draft.MemberUids.Contains(pair.Key, StringComparer.Ordinal) || pair.Value is not { Length: <= 128 } || pair.Value.Any(char.IsControl))))
                throw new RoomProfileEditRejectedException("请核对房间成员 UID 和游戏昵称，联网模式才能保存共享昵称。");
            if (draft.PurchaseWaitingTask is { } waiting)
            {
                if (selected?.IsPurchaseRoom != true)
                    throw new RoomProfileEditRejectedException("只有团购房间可以设置等待期间任务");
                if (waiting.RoomSwitch != null || waiting.Policy is not (TaskConflictPolicy.Stop or TaskConflictPolicy.RunSpecified))
                    throw new RoomProfileEditRejectedException("等待期间请选择无任务、配置组、一条龙或计划表");
                if (waiting.Policy == TaskConflictPolicy.RunSpecified && CompletionTargetCatalogService.ValidateShape(waiting) is { } error)
                    throw new RoomProfileEditRejectedException(error);
            }
            if (draft.RoomType == ControlRoomType.ChuanSan || draft.ChuanSanSettings != null)
            {
                if (IsObserverMode) throw new RoomProfileEditRejectedException("请先连接执行端，在目标房间修改传三设置。");
                if (draft.RoomType != ControlRoomType.ChuanSan || draft.ChuanSanSettings == null
                    || draft.PotSettings != null || draft.PurchaseSettings != null || draft.PurchaseWaitingTask != null)
                    throw new RoomProfileEditRejectedException("请核对传三房间类型和设置。");
                if (draft.ChuanSanSettings.Validate(draft.MemberUids) is { } issue)
                    throw new RoomProfileEditRejectedException(issue);
            }
            if (draft.PotSettings != null && (config.StandaloneMode || draft.RoomType is not (null or ControlRoomType.Pot)
                || draft.PurchaseSettings != null || draft.PurchaseWaitingTask != null))
                throw new RoomProfileEditRejectedException("罐子设置只能保存到联网的罐子房间");
            if (draft.PurchaseSettings is { } purchaseSettings)
            {
                if (draft.MemberPurchaseServer is null && (!validated.Active || selected?.IsPurchaseRoom != true))
                    throw new RoomProfileEditRejectedException("请先切到团购房间再保存共享设置");
                if (purchaseSettings.HolderUids is not { Count: >= 3 }
                    || purchaseSettings.HolderUids.Distinct(StringComparer.Ordinal).Count() != purchaseSettings.HolderUids.Count
                    || draft.MemberPurchaseServer is null && draft.MemberUids.Count <= purchaseSettings.HolderUids.Count
                    // 免进房编辑使用本次查询的服务器登记名单，写入时由服务器重新核对。
                    || draft.MemberPurchaseServer is null && purchaseSettings.HolderUids.Any(uid => !draft.MemberUids.Contains(uid))
                    || new[] { purchaseSettings.MainOnlineWaitSeconds, purchaseSettings.FinalOnlineWaitSeconds,
                        purchaseSettings.HolderPreparationWaitSeconds, purchaseSettings.GatheringRecoveryWaitSeconds }.Any(v => v < 0))
                    throw new RoomProfileEditRejectedException("请核对至少一个主号、至少三个不同的占位小号和四项等待秒数");
                if (draft.MemberPurchaseServer is { } target)
                {
                    var uid = config.PlayerUid;
                    void VerifyTarget()
                    {
                        VerifyEditable();
                        if (create || selected == null || uid != config.PlayerUid || draft.RoomType == ControlRoomType.Hoeing
                            || !RoomServerAddress.Same(UnifiedRoomServer.Apply(validated.Server), target)
                            || !MatchesSavedPurchaseRoom(config, selected, target, validated.Code, draft.Password))
                            throw new RoomProfileEditRejectedException("团购档案已变化，请先保存档案再重新读取共享设置");
                    }
                    VerifyTarget();
                    await AssistantRoomOwnership.SaveMemberPurchaseAsync(target, uid, validated.Code, draft.Password,
                        config.BypassSystemProxy, purchaseSettings, VerifyTarget);
                    memberPurchaseSaved = true;
                    VerifyTarget();
                }
                else await SavePurchaseRoomSettingsAsync(purchaseSettings);
                VerifyEditable();
            }
            if (create)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                await using var gateway = new MhaGatewayClient();
                await gateway.ConnectAsync(UnifiedRoomServer.Apply(validated.Server), config.BypassSystemProxy, timeout.Token);
                VerifyEditable();
                // Recheck the same form after connecting, before sending the server write.
                ValidateAssistantRoomDraft(config, existing, draft, create: true);
                if (draft.RoomType == ControlRoomType.ChuanSan) AssistantRoomOwnership.RequireChuanSanCapability(gateway);
                var reply = await gateway.InvokeCommandAsync("control.createRoom", new
                {
                    password = draft.Password, playerUid = config.PlayerUid, allowedUids = draft.MemberUids,
                    ownerPublicKey = AssistantRoomOwnership.GetManagementId(), gameNicknames = draft.GameNicknames,
                    roomType = draft.RoomType ?? ControlRoomType.Auto, chuanSanSettings = draft.ChuanSanSettings
                }, ct: timeout.Token);
                if (reply.Payload?["success"]?.GetValue<bool>() == false)
                    throw new RoomProfileEditRejectedException(reply.GetString("reason", "服务器拒绝建房"), "服务器拒绝建房，请核对服务器及建房条件");
                if (reply.Payload?["success"]?.GetValue<bool>() != true)
                    throw new IOException("服务器未确认建房结果，请核对后再操作");
                var code = reply.GetString("roomCode");
                if (code.Length != 6 || code.Any(c => !char.IsAsciiLetterOrDigit(c)))
                    throw new IOException("服务器确认建房，但未返回有效房间号，请核对后再操作");
                createdRoomCode = code;
                selected = FindSavedRoom(code);
                var actualType = reply.GetString("roomType");
                if (draft.ChuanSanSettings != null && (actualType != ControlRoomType.ChuanSan || reply.Payload?["created"]?.GetValue<bool>() != true))
                {
                    notice = "该名单已存在，未覆盖服务器设置。请打开已有档案核对。";
                    draft = draft with { ChuanSanSettings = null };
                }
                if (draft.PotSettings != null && (actualType != ControlRoomType.Pot || reply.Payload?["created"]?.GetValue<bool>() != true))
                {
                    notice = "该名单已存在，未覆盖服务器设置。请打开已有档案核对。";
                    draft = draft with { PotSettings = null };
                }
                if (draft.RoomType is ControlRoomType.Hoeing or ControlRoomType.Purchase or ControlRoomType.Pot or ControlRoomType.ChuanSan && actualType != draft.RoomType)
                    notice = "未应用表单中的房间类型，以服务器为准。";
                if (draft.GameNicknames is { Count: > 0 } && reply.Payload?["nicknamesSaved"]?.ToJsonString() != "true")
                    notice += "未应用表单中的游戏昵称，以服务器为准。";
                draft = draft with { RoomCode = code, RoomType = ControlRoomType.IsValid(actualType) ? actualType : null };
                if (selected is not null)
                {
                    // Refresh confirmed credentials without replacing the user's existing local bindings.
                    draft = draft with { Name = selected.Name, Note = selected.Note, MemberUids = selected.TeamUids,
                        ExpectedPlayers = selected.ExpectedHoeingPlayers };
                }
            }
            else if (draft.GameNicknames is { Count: > 0 } edits)
            {
                await AssistantRoomOwnership.SaveGameNicknamesAsync(validated.Server, config.PlayerUid, validated.Code,
                    draft.Password, config.BypassSystemProxy, edits);
                VerifyEditable();
            }

            if (!create && draft.RoomType is { } roomType)
            {
                var server = UnifiedRoomServer.Apply(validated.Server);
                var uid = config.PlayerUid;
                void VerifyRoomTypeTarget()
                {
                    VerifyEditable();
                    if (uid != config.PlayerUid || selected == null || !MatchesSavedPurchaseRoom(config, selected, server, validated.Code, draft.Password))
                        throw new RoomProfileEditRejectedException("房间已变化，请重新读取档案。");
                }
                try
                {
                    await AssistantRoomOwnership.SaveRoomTypeAsync(server, uid, validated.Code,
                        draft.Password, config.BypassSystemProxy, roomType, draft.ChuanSanSettings,
                        draft.ChuanSanSettings != null || stillAuthorized != null ? VerifyRoomTypeTarget : null,
                        draft.ChuanSanRevision, expectedRoomType);
                }
                catch (InvalidOperationException ex) when (stillAuthorized != null && ex is not RoomProfileEditRejectedException)
                {
                    throw new RoomProfileEditRejectedException(ex.Message,
                        "服务器未允许修改房型，请核对原房型、任务状态和协调服务器版本后重新读取。");
                }
                roomTypeSaved = true;
                VerifyEditable();
            }

            if (draft.PotSettings is { } potSettings)
            {
                var server = UnifiedRoomServer.Apply(validated.Server);
                var targetCode = createdRoomCode ?? validated.Code;
                var uid = config.PlayerUid;
                void VerifyPotTarget()
                {
                    VerifyEditable();
                    if (config.PlayerUid != uid || !RoomServerAddress.Same(UnifiedRoomServer.Apply(validated.Server), server)
                        || !create && selected != null && !MatchesSavedPurchaseRoom(config, selected, server, targetCode, draft.Password))
                        throw new RoomProfileEditRejectedException("罐子房间已变化，请重新读取档案");
                }
                await AssistantRoomOwnership.SavePotSettingsAsync(server, uid, targetCode, draft.Password,
                    config.BypassSystemProxy, potSettings, VerifyPotTarget);
                potSettingsSaved = true;
                VerifyEditable();
            }
            AssistantRoomProfile profile;
            bool reconnectWithSavedPassword;
            lock (_batchGate)
            {
                // Revalidate after async creation and commit active expected-player changes under
                // the same gate used for batch admission. Clone the latest profile, not an old draft.
                VerifyEditable();
                var (label, server, code, active, index) = ValidateAssistantRoomDraft(config, selected, draft, create: false, confirmedCreation: create);
                profile = selected is null ? new AssistantRoomProfile { Id = Guid.NewGuid().ToString("N") }
                    : JsonSerializer.Deserialize<AssistantRoomProfile>(JsonSerializer.Serialize(selected))!;
                profile.ArtifactsPurchaseSettings = draft.PurchaseSettings ?? selected?.ArtifactsPurchaseSettings;
                if (draft.PurchaseWaitingTask != null) profile.ArtifactsPurchaseWaitingTask = draft.PurchaseWaitingTask;
                if (selected is not null && (!RoomServerAddress.Same(config.GetRoomServerUrl(selected), server) || selected.RoomCode != code))
                {
                    profile.ScheduledOnlineLastFireDate = null;
                    profile.ScheduledOnlineRequiresConfirmation = !string.IsNullOrEmpty(profile.ScheduledOnlineTime);
                }
                if (draft.RoomType != null) profile.RoomType = draft.RoomType;
                else if (create) profile.RoomType = ControlRoomType.Auto;
                else if (selected is not null && (!RoomServerAddress.Same(config.GetRoomServerUrl(selected), server) || selected.RoomCode != code))
                    profile.RoomType = null;
                profile.Name = label;
                profile.Note = draft.Note;
                profile.ServerUrl = active ? config.ServerUrl : server;
                profile.RoomCode = code;
                profile.Password = draft.Password;
                profile.TeamUids = [.. draft.MemberUids];
                profile.ExpectedHoeingPlayers = draft.ExpectedPlayers;
                var previousCount = config.ExpectedHoeingPlayers;
                var previousPassword = config.ControlRoomPassword;
                reconnectWithSavedPassword = active && create && previousPassword != draft.Password;
                var previousLocalId = config.LocalRoomProfileId;
                var firstRoom = selected is null && config.RoomProfiles.Count == 0 && string.IsNullOrEmpty(previousLocalId);
                if (index >= 0) config.RoomProfiles[index] = profile;
                else config.RoomProfiles.Add(profile);
                if (firstRoom) config.LocalRoomProfileId = profile.Id;
                if (active)
                {
                    config.ExpectedHoeingPlayers = draft.ExpectedPlayers;
                    if (create) config.ControlRoomPassword = draft.Password;
                }
                if (!_configManager!.TrySave(config))
                {
                    if (selected is not null) config.RoomProfiles[index] = selected;
                    else config.RoomProfiles.Remove(profile);
                    config.LocalRoomProfileId = previousLocalId;
                    config.ExpectedHoeingPlayers = previousCount;
                    config.ControlRoomPassword = previousPassword;
                    throw new RoomProfileEditRejectedException("档案未能保存，原设置保留");
                }
                profileSaved = true;
            }
            // A UI notification failure after persistence must not be reported as an unsaved
            // server room. The operation receipt is unknown if its final snapshot cannot be read.
            createdRoomCode = null;
            NotifyRoomProfiles();
            if (reconnectWithSavedPassword)
                ObserveOnlineTask(RefreshAsync(), "使用已确认的房间密码重新连接");
            else if (profile.Id == config.ActiveRoomProfileId)
            {
                if (draft.RoomType != null || potSettingsSaved)
                {
                    if (_signalRClient is { SupportsPot: true } potClient) await PollPotAsync(potClient);
                    if (_signalRClient is { } client) await PollArtifactsPurchaseRoomAsync(client);
                }
                ObserveOnlineTask(ReportStatusAsync(), "更新当前房间人数");
            }
            return (profile, notice);
        }
        catch (Exception ex) when (roomTypeSaved)
        { throw new RoomProfileTypeSaveIncompleteException(profileSaved, ex); }
        catch (Exception ex) when (potSettingsSaved)
        { throw new IOException("罐子设置已保存，其他档案修改未完全确认，请重新读取。" + ex.Message, ex); }
        catch (Exception ex) when (memberPurchaseSaved)
        { throw new IOException("团购设置已保存，其他档案修改未完全确认，请重新读取。" + ex.Message, ex); }
        catch (Exception ex) when (createdRoomCode is not null)
        { throw new RoomProfileCreateIncompleteException(createdRoomCode, ex); }
        finally { _roomProfileEditGate.Release(); }
    }

    private void RemoveAssistantRoomProfile(AssistConfig config, AssistantRoomProfile selected, string? expectedRevision = null)
    {
        if (!_roomProfileEditGate.Wait(0)) throw new RoomProfileEditRejectedException("另一个房间档案正在保存，请稍后重新读取");
        try
        {
            VerifyAssistantRoomProfileEditable(config, expectedRevision);
            var localId = EffectiveLocalRoomProfileId(config);
            if (string.IsNullOrEmpty(localId) || config.RoomProfiles.Count(p => p.Id == localId) != 1)
                throw new RoomProfileEditRejectedException("本机设置的房间无法确认，暂不能移除档案");
            if (selected.Id == localId) throw new RoomProfileEditRejectedException("本机房间不能删除");
            if (selected.Id == config.ActiveRoomProfileId) throw new RoomProfileEditRejectedException("请先切到另一个房间，再移除此档案");
            if (!TryEnterConfigTransferOperation("room_profile_edit", out var lease))
                throw new RoomProfileEditRejectedException(ConfigTransferBlockedMessage);
            using var transfer = lease;
            var index = config.RoomProfiles.IndexOf(selected);
            if (index < 0) throw new RoomProfileEditRejectedException("该档案已被移除或更新");
            var previousViewedId = config.ViewedRoomProfileId;
            if (string.Equals(config.ViewedRoomProfileId, selected.Id, StringComparison.Ordinal))
                config.ViewedRoomProfileId = AssistConfig.AllRoomsViewId;
            config.RoomProfiles.RemoveAt(index);
            if (!_configManager!.TrySave(config))
            {
                config.RoomProfiles.Insert(index, selected);
                config.ViewedRoomProfileId = previousViewedId;
                throw new RoomProfileEditRejectedException("档案未能移除，原设置保留");
            }
            NotifyRoomProfiles();
        }
        finally { _roomProfileEditGate.Release(); }
    }
}
