using System.IO;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using Timer = System.Threading.Timer;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private readonly SemaphoreSlim _purchaseGate = new(1, 1);
    private readonly SemaphoreSlim _purchaseHolderReleaseGate = new(1, 1);
    private readonly SemaphoreSlim _purchaseResetResumeGate = new(1, 1);
    private readonly object _purchaseOnlineGate = new();
    private int _purchaseOnlineCancellationVersion;
    private ArtifactsPurchaseLocalState? _purchaseState;
    private Timer? _purchaseTimer;
    private string? _purchaseLastError;
    private PurchaseRoomView? _purchaseView;
    private bool _isArtifactsPurchaseRoom;
    private string? _purchaseBindingKnown;
    private string? PurchaseBindingRevision() => PurchaseIdentity() is { } identity && _config is { } config
        ? identity + "\n" + OnlineHoeingBindingRevision(config.OnlineHoeingGroupNames ?? [], config.OnlineHoeingGroupTypes ?? []) : null;
    public bool IsArtifactsPurchaseRoom => _isArtifactsPurchaseRoom;
    public string ArtifactsPurchaseSummary => !_isArtifactsPurchaseRoom ? ""
        : CurrentPurchaseSettings?.HolderUids.Count is not >= 3 ? "请在管理房间设置至少 3 个占位小号和 1 个主号"
        : ArtifactsPurchaseBinding.Describe(_purchaseView, uid => Members.FirstOrDefault(member => member.PlayerUid == uid)?.PlayerName);
    public string ArtifactsPurchaseCounts => ArtifactsPurchaseBinding.DescribeCounts(_purchaseView);
    public string ArtifactsPurchaseHeaderToolTip => _purchaseView switch
    {
        { WaitReason.Length: > 0, WaitUntilUtc: { } until } view => $"{ArtifactsPurchaseSummary} · {view.WaitReason}，截止 {until.ToLocalTime():MM-dd HH:mm:ss}",
        { WaitReason.Length: > 0 } view => $"{ArtifactsPurchaseSummary} · {view.WaitReason}",
        _ => ArtifactsPurchaseSummary
    };
    private PurchaseRoomSettings? CurrentPurchaseSettings => EffectivePurchaseSettings(
        _config?.ActiveRoomProfile?.ArtifactsPurchaseSettings, _purchaseView);

    // 配置可供下批编辑；当前批的快捷主号、自动上线和退队仍用实际角色。
    private static PurchaseRoomSettings? EffectivePurchaseSettings(PurchaseRoomSettings? settings, PurchaseRoomView? view)
    {
        if (settings == null || view is not { Ended: false, BatchId.Length: > 0 }) return settings;
        var holders = view.Members.Where(m => m.Role == "holder").Select(m => m.Uid).ToList();
        return holders.Count >= 3 ? settings with { HolderUids = holders } : settings;
    }

    private string? PurchaseIdentity() => _config is { ActiveRoomProfile: { } profile, ObserverMode: false } config
        && !IsStandaloneMode ? JsonSerializer.Serialize(new { profile.Id, config.ServerUrl, RoomCode, config.PlayerUid, config.ClientInstanceId }) : null;

    private string? ActualPurchaseGroup => _config?.ActiveRoomProfile?.ArtifactsPurchaseGroup is { } group
        && _config.OnlineHoeingGroupNames?.Contains(group, StringComparer.Ordinal) == true ? group : null;
    private string? CurrentPurchaseGroup => IsChuanSanRoom || IsPotRoom || _config?.ActiveRoomProfile?.RoomType == ControlRoomType.Hoeing ? null : ActualPurchaseGroup;

    private bool PurchaseRoomConnectionCurrent(SignalRClient client) => !_disposing && !IsStandaloneMode
        && !RoomSwitchBlocksRoomOperations && ReferenceEquals(client, _signalRClient) && client.IsControlRoomReady
        && client.CurrentRoomCode == RoomCode;

    private bool PurchaseClientCurrent(SignalRClient client) => IsExecutorMode && PurchaseRoomConnectionCurrent(client);

    private void ObservePurchaseError(string message)
    {
        if (_purchaseLastError == message) return;
        _purchaseLastError = message;
        AddLog("[狗粮团购] " + message);
    }

    private bool SavePurchaseState(ArtifactsPurchaseLocalState state)
    {
        try
        {
            if (state.Save()) return true;
            ObservePurchaseError("本机团购记录暂未保存，将继续执行并补写");
        }
        catch (Exception ex) { ObservePurchaseError("本机记录暂未保存：" + ex.Message); }
        return false;
    }

    private ArtifactsPurchaseLocalState? GetPurchaseState(bool create)
    {
        var identity = PurchaseIdentity();
        if (identity is null) return null;
        var previous = _purchaseState;
        if (previous != null && previous.Identity == identity && (!previous.ReadFailed
            || previous.OnlineGeneration > 0 || previous.Round != null || previous.ResetRecovery != null))
        {
            RestoreArmed(previous);
            return previous;
        }
        if (!create) return null;
        ArtifactsPurchaseLocalState state;
        try { state = ArtifactsPurchaseLocalState.Load(identity); }
        catch (Exception ex)
        {
            ObservePurchaseError("读取原轮次记录失败：" + ex.Message);
            state = previous is { ReadFailed: true } && previous.Identity == identity
                ? previous : new() { Identity = identity, ReadFailed = true };
        }
        _purchaseState = state;
        if (!state.ReadFailed && previous is { ReadFailed: true } && previous.Identity == identity)
        {
            state.LastRawGeneration = Math.Max(state.LastRawGeneration, previous.LastRawGeneration);
            if (previous is { Revoked: true, LastLocalStopUtc: { } stopped })
            {
                // 读取暂时失败期间的真实人工停止覆盖读回的旧请求，不能让恢复磁盘重新启动已撤回作业。
                state.RememberLocalStop(stopped);
                state.RearmHolderAfterReset = state.RearmMainAfterReset = false;
                if (state.ResetRecovery is { } reset) state.MarkHandled(reset.Id);
                state.ResetRecovery = null;
                state.HolderReleaseIntentId = null;
                state.HolderReleaseIntentTimestamp = null;
                state.MarkActionStops(null);
                RevokePurchaseState(state);
            }
        }
        _intentLifecycle.RestorePurchaseBaseline(state.LastRawGeneration, state.LastGeneration);
        if (state.ResetRecovery != null) EnsurePurchaseTimer();
        if (state.Revoked && state.ResetBgiGeneration is { } baseline && !_intentLifecycle.IsOnlineReady)
        {
            _intentLifecycle.SealBaselineAfterManualClear(baseline);
            _intentLifecycle.NotePurchaseMainReset(state.LastGeneration);
        }
        RestoreArmed(state);
        return state;

        void RestoreArmed(ArtifactsPurchaseLocalState saved)
        {
            if (saved is not { Revoked: false, ReadFailed: false, OnlineGeneration: > 0 }
                || saved.ResetRecovery != null || _intentLifecycle.IsOnlineReady || saved.Identity != PurchaseIdentity()) return;
            var restored = saved.OnlineGeneration.Value;
            // 助手重启、监控模式返回执行端都沿原请求接回，不把未确认切房预登记变成普通上线。
            RoomOrchestrationExecutionRecord? direct;
            lock (_roomOrchestrationExecutionGate)
                direct = _roomOrchestrationExecutions.Values.FirstOrDefault(r => r.Target.DirectOnline && r.OnlineGeneration == restored
                    && IsRoomOrchestrationTarget(r, _config, RoomCode));
            if (direct?.OnlineRevoked == true) RevokePurchaseState(saved);
            else if (direct is { OnlineConfirmed: false }) saved.PendingDirectIntent = direct.IntentId;
            else _intentLifecycle.RestoreArtifactsPurchaseIntent(restored, monotonicTimestamp: saved.OnlineIntentTimestamp);
        }
    }

    private void UpdateActualPurchaseBinding(IReadOnlyDictionary<string, List<object>> tasks)
    {
        if (IsChuanSanRoom || IsPotRoom || _config?.ActiveRoomProfile is not { } profile) return;
        var names = _config.OnlineHoeingGroupNames ?? [];
        var types = _config.OnlineHoeingGroupTypes ?? [];
        var (found, known) = ArtifactsPurchaseBinding.ResolveGroup(names, types, tasks);
        if (known)
        {
            profile.ArtifactsPurchaseGroup = found;
            _purchaseBindingKnown = PurchaseBindingRevision();
        }
        else _purchaseBindingKnown = null; // 不把缺少实际任务类型的旧缓存作为普通锄地的确认。
    }

    private async Task RefreshActualPurchaseBindingAsync()
    {
        // 已保存的实际身份在 BGI 暂时不可达时沿用；重新取得 config.list 后立即按实际节点更新。
        try
        {
            var response = await SendBgiIpcPreferredAsync("config.list", null);
            if (response is { Success: true, Data: { Length: > 0 } data })
                UpdateActualPurchaseBinding(ParseConfigListData(JsonSerializer.Deserialize<JsonElement>(data)).ConfigGroupTasksWithStatus);
        }
        catch (Exception ex) { if (CurrentPurchaseGroup is not null) ObservePurchaseError("绑定目录稍后重新读取：" + ex.Message); }
    }

    private Task<bool> PrepareArtifactsPurchaseOnlineAsync(SignalRClient client, int generation, bool online, CancellationToken ct)
        => PrepareArtifactsPurchaseOnlineCoreAsync(client, generation, online, preregister: true, ct);

    private async Task<bool> PrepareArtifactsPurchaseOnlineCoreAsync(SignalRClient client, int generation, bool online,
        bool preregister, CancellationToken ct)
    {
        if (!PurchaseClientCurrent(client)) return true; // 普通旧连接回撤由原入口校验身份。
        await _purchaseGate.WaitAsync(ct);
        try
        {
            if (!PurchaseClientCurrent(client)) return CurrentPurchaseGroup == null && !_isArtifactsPurchaseRoom;
            var onlineIntentVersion = Volatile.Read(ref _purchaseOnlineCancellationVersion);
            if (online) await RefreshActualPurchaseBindingAsync();
            var binding = ActualPurchaseGroup != null;
            var state = GetPurchaseState(CurrentPurchaseGroup != null || _isArtifactsPurchaseRoom
                || _config?.ActiveRoomProfile?.RoomType == ControlRoomType.Purchase);
            if (state != null)
            {
                lock (_purchaseOnlineGate)
                {
                    if (online && (onlineIntentVersion != _purchaseOnlineCancellationVersion || state.Identity != PurchaseIdentity()
                        || state.ReadFailed || state.ResetRecovery != null || _intentLifecycle.ArmedOnlineGeneration != generation
                        || Volatile.Read(ref _ordinaryStopInProgress) != 0)) return false;
                    if (online)
                    {
                        if (generation != state.LastGeneration)
                        {
                            state.ResetRegistrationRecovery();
                            state.RegistrationPending = true;
                            state.BulkRoute = null;
                            state.BulkRouteChecked = false;
                            state.Policy = null;
                            state.OnlineIntentTimestamp = _intentLifecycle.ReadArmedIntentTimestamp(generation);
                        }
                        state.LastGeneration = generation;
                        state.ResetBgiGeneration = null;
                        state.PendingDirectIntent = preregister ? null : GetRoomOrchestrationOnlineOrigin(generation)?.IntentId;
                        state.OnlineGeneration = generation;
                        if (state.Lifetime.IsCancellationRequested) state.Lifetime = new CancellationTokenSource();
                        state.Revoked = false;
                        state.CompletedBatchId = null;
                    }
                    else if ((state.OnlineGeneration == generation || state.LastGeneration == generation)
                        && !(state is { OnlineGeneration: 0, CompletedBatchId: not null, Revoked: false }))
                        RevokePurchaseState(state);
                    SavePurchaseState(state);
                }
            }
            if (online && state != null)
            {
                await ObservePurchaseRegistrationStopAsync(state, onlineIntentVersion, ct);
                if (state.Revoked || _intentLifecycle.ArmedOnlineGeneration != generation) return false;
            }
            // 先识别房间用途再发原上线事件。团购 RPC 未确认时只保留原报名待补报；普通房不受新增通道影响。
            var reply = await ExchangePurchaseAsync(client, state, preregister && online && _intentLifecycle.ArmedOnlineGeneration == generation,
                preregister ? generation : 0, settings: null, deliverRoundReports: false, ct);
            if (reply?.RoomType == ControlRoomType.ChuanSan) return !online;
            if (reply?.RoomType is ControlRoomType.Hoeing or ControlRoomType.Pot) return true;
            if (online && reply is { IsPurchaseRoom: true } && (state ?? GetPurchaseState(create: true)) is { } current)
            {
                if (onlineIntentVersion != Volatile.Read(ref _purchaseOnlineCancellationVersion)) return false;
                ApplyPurchaseStopInstructions(current, reply.Instructions, ref onlineIntentVersion);
                if (ObserveAuthorizedPurchaseReset(current, reply, onlineIntentVersion) || current.Revoked
                    || _intentLifecycle.ArmedOnlineGeneration != generation) return false;
            }
            return binding || _config?.ActiveRoomProfile?.RoomType == ControlRoomType.Purchase
                ? reply?.IsPurchaseRoom == true : reply != null || state?.IsPurchaseRoom != true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (CurrentPurchaseGroup != null || _isArtifactsPurchaseRoom) ObservePurchaseError("上线登记同步待恢复：" + ex.Message);
            return CurrentPurchaseGroup == null && !_isArtifactsPurchaseRoom;
        }
        finally { _purchaseGate.Release(); }
    }

    private void EnsurePurchaseTimer()
    {
        if (_purchaseTimer != null) return;
        var timer = new Timer(_ =>
        {
            if (_disposing) return;
            if (_purchaseState is { ResetRecovery: not null } state && state.Identity == PurchaseIdentity())
                ObserveOnlineTask(ResumePendingPurchaseResetAsync(state), "继续团购状态重置");
            if (_signalRClient is { } client && (_isArtifactsPurchaseRoom || CurrentPurchaseGroup != null))
                ObserveOnlineTask(PollArtifactsPurchaseRoomAsync(client), "团购状态同步");
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        if (Interlocked.CompareExchange(ref _purchaseTimer, timer, null) != null) timer.Dispose();
    }

    // 监控端只记忆房间用途和共享设置，轮次及执行授权仍来自实时同步。
    private sealed record PurchaseMonitorMemory(bool IsPurchaseRoom, PurchaseRoomSettings? Settings, string? RoomType = null);
    private string? _purchaseMonitorMemoryPath;
    private PurchaseMonitorMemory? _purchaseMonitorMemory;
    private string? _purchaseMonitorSavedJson;
    private bool _purchaseMonitorRestored;

    private void RestorePurchaseMonitorMemory()
    {
        if (!IsObserverMode || IsChuanSanRoom)
        {
            if (_purchaseMonitorRestored) ApplyPurchaseRoom(false, null, null);
            ClearPurchaseMonitorMemory();
            return;
        }
        if (_config?.ActiveRoomProfile is not { } profile || string.IsNullOrEmpty(RoomCode)
            || profile.RoomCode != RoomCode || !RoomServerAddress.TryNormalize(_config.ServerUrl, out var server)) return;
        var identity = server + "\n" + RoomCode;
        var path = Path.Combine(AssistantDataDirectory.Root, "artifacts-purchase-monitor-"
            + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity))) + ".json");
        if (_purchaseMonitorMemoryPath == path)
        {
            if (_purchaseMonitorMemory is { IsPurchaseRoom: true } remembered && profile.ArtifactsPurchaseSettings == null)
                ApplyPurchaseRoom(true, remembered.Settings, _purchaseView);
            return;
        }
        ClearPurchaseMonitorMemory();
        _purchaseMonitorMemoryPath = path;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<PurchaseMonitorMemory>(File.ReadAllText(path)) is { } memory)
            {
                _purchaseMonitorMemory = memory;
                _purchaseMonitorSavedJson = JsonSerializer.Serialize(memory);
                _purchaseMonitorRestored = true;
                ApplyPurchaseRoom(memory.IsPurchaseRoom, memory.Settings, null);
            }
        }
        catch (Exception ex) { ObservePurchaseError("监控房间用途记忆暂不可读：" + ex.Message); }
    }

    private void ClearPurchaseMonitorMemory()
    {
        _purchaseMonitorMemoryPath = null;
        _purchaseMonitorMemory = null;
        _purchaseMonitorSavedJson = null;
        _purchaseMonitorRestored = false;
    }

    private void PublishPurchaseRoom(PurchaseSyncReply reply)
    {
        if (reply.RoomType == ControlRoomType.ChuanSan)
        {
            if (_config?.ActiveRoomProfile is { } room && room.RoomType != reply.RoomType)
            {
                room.RoomType = reply.RoomType;
                InvokeOnUiThread(() => OnPropertyChanged(nameof(IsChuanSanRoom)));
            }
            if (_isArtifactsPurchaseRoom) ApplyPurchaseRoom(false, null, null);
            return;
        }
        if (reply.RoomType == ControlRoomType.Pot)
        {
            var wasChuanSan = IsChuanSanRoom;
            if (_config?.ActiveRoomProfile is { } pot) pot.RoomType = ControlRoomType.Pot;
            if (wasChuanSan) InvokeOnUiThread(() => OnPropertyChanged(nameof(IsChuanSanRoom)));
            if (_isArtifactsPurchaseRoom) ApplyPurchaseRoom(false, null, null);
            return;
        }
        var previousType = _config?.ActiveRoomProfile?.RoomType;
        if (_config?.ActiveRoomProfile is { } active && ControlRoomType.IsValid(reply.RoomType))
        {
            active.RoomType = reply.RoomType;
            if (previousType == ControlRoomType.ChuanSan) InvokeOnUiThread(() => OnPropertyChanged(nameof(IsChuanSanRoom)));
        }
        if (IsObserverMode)
        {
            RestorePurchaseMonitorMemory();
            // 旧服务端或尚未识别用途的房间也会返回 false；只有明确确认才覆盖记忆。
            var returnedToAuto = reply.RoomType == ControlRoomType.Auto
                && (previousType == ControlRoomType.Purchase || _purchaseMonitorMemory?.RoomType == ControlRoomType.Purchase);
            if (!reply.IsPurchaseRoom && !reply.RoomPurposeConfirmed && !returnedToAuto)
            {
                if (_isArtifactsPurchaseRoom) ApplyPurchaseRoom(true, CurrentPurchaseSettings, null);
                return;
            }
            _purchaseMonitorRestored = false;
            if (!reply.IsPurchaseRoom && _config?.ActiveRoomProfile is { } profile)
                profile.ArtifactsPurchaseGroup = null;
            _purchaseMonitorMemory = new(reply.IsPurchaseRoom, reply.IsPurchaseRoom ? reply.Settings ?? CurrentPurchaseSettings : null, reply.RoomType);
            ApplyPurchaseRoom(reply.IsPurchaseRoom, _purchaseMonitorMemory.Settings, reply.View);
            if (_purchaseMonitorMemoryPath is { } path)
            {
                var json = JsonSerializer.Serialize(_purchaseMonitorMemory);
                if (json != _purchaseMonitorSavedJson)
                {
                    if (LocalPeerSyncService.WriteFileAtomic(path, json)) _purchaseMonitorSavedJson = json;
                    else ObservePurchaseError("监控房间用途记忆暂未保存，稍后同步时补写");
                }
            }
            return;
        }
        ApplyPurchaseRoom(reply.IsPurchaseRoom, reply.Settings, reply.View);
    }

    private void ApplyPurchaseRoom(bool purchase, PurchaseRoomSettings? settings, PurchaseRoomView? view)
    {
        var changed = _isArtifactsPurchaseRoom != purchase || purchase;
        _isArtifactsPurchaseRoom = purchase;
        _purchaseView = purchase ? view : null;
        if (_config?.ActiveRoomProfile is { } profile)
            if (profile.RoomType != ControlRoomType.Pot) profile.ArtifactsPurchaseSettings = purchase ? settings : null;
        if (purchase) EnsurePurchaseTimer();
        if (!changed) return;
        InvokeOnUiThread(() =>
        {
            RefreshPurchaseMembers();
            OnPropertyChanged(nameof(IsArtifactsPurchaseRoom));
            OnPropertyChanged(nameof(ArtifactsPurchaseSummary));
        });
    }

    private async Task<bool> PublishPurchaseMonitorReplyAsync(SignalRClient client, string context, PurchaseSyncReply reply)
    {
        bool Apply()
        {
            if (!IsObserverMode || !PurchaseRoomConnectionCurrent(client) || CurrentControlContext() != context) return false;
            PublishPurchaseRoom(reply);
            return true;
        }
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) return Apply();
        return await dispatcher.InvokeAsync(Apply);
    }

    private async Task RefreshPurchaseMonitorRoomAsync(SignalRClient client, bool waitForCurrent = false)
    {
        if (!IsObserverMode || !PurchaseRoomConnectionCurrent(client)) return;
        if (waitForCurrent) await _purchaseGate.WaitAsync();
        else if (!await _purchaseGate.WaitAsync(0)) return;
        try
        {
            if (!IsObserverMode || !PurchaseRoomConnectionCurrent(client)) return;
            var context = CurrentControlContext();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var reply = await client.SyncArtifactsPurchaseAsync(new(RoomCode, false, false, 0), budget.Token);
            if (reply != null) await PublishPurchaseMonitorReplyAsync(client, context, reply);
        }
        catch (Exception ex) { ObservePurchaseError("监控团购房间状态暂不可读：" + ex.Message); }
        finally { _purchaseGate.Release(); }
    }

    private bool IsConfirmedPurchaseOnline(RoomOrchestrationExecutionRecord record)
        => record is { Target.DirectOnline: true, OnlineConfirmed: true, OnlineRevoked: false, SwitchState: "switched" }
            && _purchaseState is { IsPurchaseRoom: true, Revoked: false, OnlineGeneration: > 0 } state
            && state.OnlineGeneration == record.OnlineGeneration && state.Identity == PurchaseIdentity()
            && _intentLifecycle.ArmedOnlineGeneration == record.OnlineGeneration
            && GetRoomOrchestrationOnlineOrigin(record.OnlineGeneration)?.IntentId == record.IntentId
            && IsRoomOrchestrationTarget(record, _config, RoomCode);

    internal static bool? MatchPurchaseRegistration(string? batchId, PurchaseSyncReply? reply, bool hasCompletion)
    {
        if (reply == null || !reply.IsPurchaseRoom && !reply.RoomPurposeConfirmed) return null;
        if (!reply.IsPurchaseRoom) return false;
        if (reply.View == null) return null;
        // 人工补跑可能已经建了新批，服务器仍会保留上一批尚未消费的个人完成指令。
        return reply.View.BatchId == batchId || hasCompletion || reply.Instructions.Any(i => i.Kind == "CompletionAction"
            && i.RoundId.Split(':')[0] == batchId);
    }

    private async Task<bool> ReconnectPurchaseOnlineAsync(SignalRClient client, int generation, CancellationToken ct)
    {
        if (GetRoomOrchestrationOnlineOrigin(generation) is not { } origin
            || ReadRoomOrchestrationExecution(origin.IntentId) is not { Target.DirectOnline: true, OnlineConfirmed: true } record
            || record.TargetIdentity == client.DesktopControlContext) return true;
        if (!IsConfirmedPurchaseOnline(record) || origin.ControlContext != CurrentControlContext()
            || client.DesktopControlUid != record.Source.PlayerUid || GetAssistantRoomIdentity() is not { } target) return false;

        // 代次 0 只取当前房间事实，不报名、不撤回。旧批的普通上线不能拿来创建新批。
        var batch = _purchaseState?.RegisteredBatchId ?? _purchaseState?.Round?.Context.RoundId.Split(':')[0] ?? _purchaseView?.BatchId;
        var reply = await client.SyncArtifactsPurchaseAsync(new(RoomCode, false, false, 0, RecoveryVersion: 1, RegistrationProbe: true), ct);
        if (!PurchaseClientCurrent(client) || target != GetAssistantRoomIdentity() || !IsConfirmedPurchaseOnline(record)) return false;
        var matches = MatchPurchaseRegistration(batch, reply, _purchaseState?.Completion != null);
        if (matches == null) return false;
        if (!matches.Value)
        {
            RevokeRoomOrchestrationOnline("原团购房间或批次已变化", onlyId: record.IntentId);
            return false;
        }
        if (await VerifyRoomOrchestrationOnlineFenceAsync(record, ct) == null
            || !PurchaseClientCurrent(client) || target != GetAssistantRoomIdentity() || !IsConfirmedPurchaseOnline(record)) return false;
        UpdateRoomOrchestrationExecution(record.IntentId, old => old.OnlineRevoked ? old : old with { TargetIdentity = target });
        return _intentLifecycle.ArmedOnlineGeneration == generation;
    }

    private async Task RecoverPendingDirectPurchaseAsync(SignalRClient client, ArtifactsPurchaseLocalState state,
        PurchaseSyncReply reply, CancellationToken ct)
    {
        // 旧版在正式上线前即可派工。新版先拿原连接回执，不能借别的派工补签未知回执。
        if (state.PendingDirectIntent is not { } id || state.OnlineGeneration is not > 0 || state.Revoked
            || ReadRoomOrchestrationExecution(id) is not { OnlineRevoked: false, DirectOnlineSendAttempted: null } record
            || !IsRoomOrchestrationTarget(record, _config, RoomCode) || client.DesktopControlUid != record.Source.PlayerUid
            || reply.View?.Members.FirstOrDefault(m => m.Uid == record.Source.PlayerUid) is not { } member
            || member.State is "idle" or "Cancelled"
            || !reply.Instructions.Any(i => !state.IsHandled(i.Id) && (i.Kind is "WaitingTask" or "CompletionAction"
                || i.Kind == "StartRound" && i.Context?.LocalUid == record.Source.PlayerUid))) return;
        if (await VerifyRoomOrchestrationOnlineFenceAsync(record, ct) == null || !PurchaseClientCurrent(client)
            || state.PendingDirectIntent != id || state.Revoked || _intentLifecycle.IsOnlineReady) return;
        UpdateRoomOrchestrationExecution(id, old => old.OnlineRevoked ? old : old with
        {
            OnlineConfirmed = true, TargetIdentity = client.DesktopControlContext, PostState = "completed",
            Message = "已从原团购派工确认报名"
        });
        if (ReadRoomOrchestrationExecution(id)?.OnlineRevoked != false) return;
        state.PendingDirectIntent = null;
        _intentLifecycle.RestoreArtifactsPurchaseIntent(record.OnlineGeneration, new(id, record.OnlineGeneration, CurrentControlContext()));
    }

    private async Task PollArtifactsPurchaseRoomAsync(SignalRClient client, IReadOnlyDictionary<string, List<object>>? tasks = null)
    {
        // 监控端只同步房间用途、共享配置和展示状态；不能进入本机报名或任务执行分支。
        if (IsObserverMode) { await RefreshPurchaseMonitorRoomAsync(client); return; }
        if (!PurchaseClientCurrent(client) || !await _purchaseGate.WaitAsync(0)) return;
        int reportOnline = 0;
        try
        {
            using var maintenance = TaskCenterDriveAuthority.EnterHostMaintenance();
            if (!PurchaseClientCurrent(client)) return;
            if (tasks != null) UpdateActualPurchaseBinding(tasks);
            var state = GetPurchaseState(CurrentPurchaseGroup != null || _isArtifactsPurchaseRoom
                || _config?.ActiveRoomProfile?.RoomType == ControlRoomType.Purchase);
            if (state?.ReadFailed == true)
            {
                // 旧本机台账暂不可读时只读取房间事实。不能把空临时对象登记成新请求，下一拍继续打开原台账。
                using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var current = await client.SyncArtifactsPurchaseAsync(new(RoomCode, ActualPurchaseGroup != null,
                    false, 0, RecoveryVersion: 1, RegistrationProbe: true), probe.Token);
                if (current != null && PurchaseClientCurrent(client)) PublishPurchaseRoom(current);
                return;
            }
            if (state?.ResetRecovery is { ExecutionReady: false, WorldCleanupBaseline: null } && _localResetGate.CurrentCount == 0) return;
            var ready = _intentLifecycle.ArmedOnlineGeneration;
            var pendingDirect = ready is { } pending && IsUnconfirmedPurchaseDirectOnlineGeneration(pending);
            if (pendingDirect) ready = null;
            if (state is { Revoked: false } && ready is { } armed && state.LastGeneration != armed)
            {
                WithdrawPurchaseWaiting(state, "上线代次已更新");
                state.ResetRegistrationRecovery();
                state.OnlineGeneration = state.LastGeneration = armed;
                state.RegistrationPending = true;
                state.OnlineIntentTimestamp = _intentLifecycle.ReadArmedIntentTimestamp(armed);
                state.BulkRouteChecked = false;
                state.BulkRoute = null;
                state.Policy = null;
                SavePurchaseState(state);
            }
            var onlineIntentVersion = Volatile.Read(ref _purchaseOnlineCancellationVersion);
            if (state is { OnlineGeneration: > 0, Revoked: true }) state.OnlineGeneration = 0;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var onlineConfirmed = !pendingDirect;
            if (ready is { } generationToCheck)
            {
                using var onlineBudget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                onlineBudget.CancelAfter(TimeSpan.FromSeconds(2));
                try { onlineConfirmed = await ReconnectPurchaseOnlineAsync(client, generationToCheck, onlineBudget.Token); }
                catch (Exception ex) when (!budget.IsCancellationRequested)
                {
                    onlineConfirmed = false;
                    ObservePurchaseError("上线回执暂不可核对，继续同步原轮事实：" + ex.Message);
                }
            }
            if (state is { ManualWorkPending: true, Revoked: false })
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                probe.CancelAfter(TimeSpan.FromSeconds(2));
                try { await ReconcilePurchaseSideWorkAsync(state, probe.Token); }
                catch (Exception ex) when (!budget.IsCancellationRequested)
                { ObservePurchaseError("正在核对人工任务，保留团购资格：" + ex.Message); }
            }
            if (state != null) await ObservePurchaseRegistrationStopAsync(state, onlineIntentVersion, budget.Token);
            // 上线确认暂不可用时仍接收撤回和同步实际终态。代次 0 不改变服务端报名。
            // 本机仍有原正代次但临时未获得当前 Armed 时，也不能发送 false+原代次撤销服务器的正式报名。
            var syncingGeneration = !onlineConfirmed || ready == null && state is { OnlineGeneration: > 0, Revoked: false }
                ? 0 : ready ?? state?.LastGeneration ?? 0;
            var reply = await ExchangePurchaseAsync(client, state, onlineConfirmed && ready.HasValue && state?.Revoked != true,
                syncingGeneration, null, deliverRoundReports: true, budget.Token);
            if (reply == null || !PurchaseClientCurrent(client)) return;
            if (onlineIntentVersion != Volatile.Read(ref _purchaseOnlineCancellationVersion)) return;
            if (!reply.IsPurchaseRoom) return;
            state ??= GetPurchaseState(create: true)!;
            state.IsPurchaseRoom = true;
            ApplyPurchaseStopInstructions(state, reply.Instructions, ref onlineIntentVersion);
            if (ObserveAuthorizedPurchaseReset(state, reply, onlineIntentVersion)) return;
            if (state.ResetRecovery is { ExecutionReady: false }) return;
            if (state.RearmHolderAfterReset && state.LastPurchaseResetId is { } resetId
                && state.LastPurchaseResetTimestamp is { } issuedAt && _config?.PlayerUid is { } uid
                && EffectivePurchaseSettings(reply.Settings, reply.View) is { } resetSettings)
            {
                // 复位命令可早于首份房间快照。角色到达后，主号保持撤回，小号按原请求恢复待命。
                lock (_purchaseOnlineGate)
                {
                    if (state.RearmHolderAfterReset && state.LastPurchaseResetId == resetId)
                    {
                        if (!resetSettings.HolderUids.Contains(uid, StringComparer.Ordinal))
                        {
                            state.RearmHolderAfterReset = false;
                            state.HolderReleaseIntentId = null;
                            state.HolderReleaseIntentTimestamp = null;
                            SavePurchaseState(state);
                        }
                        else if (state.HolderReleaseIntentId == null)
                            ArmManualPurchaseHolderRelease(state, resetId, issuedAt);
                    }
                }
            }
            if (state.PendingActionStops() is { Length: > 0 } pendingStops)
                ObserveOnlineTask(FinishStoppedPurchaseActionsAsync(state, pendingStops), "团购原等待和后继撤回");
            if (ready == null && !state.Revoked && state.PendingDirectIntent != null && !reply.Instructions.Any(i => i.Kind == "ManualOnline"))
                await RecoverPendingDirectPurchaseAsync(client, state, reply, budget.Token);
            foreach (var instruction in reply.Instructions)
            {
                if (instruction.Kind == "ManualOnline" && state.IsObsoleteManual(instruction))
                {
                    // 即使本机曾领取指令，正式登记前发生的实际停止也撤销这份原安排，
                    // 不能仅补一个已领取回执让服务端永远停在“等待登记”。
                    state.DeclinedManualId = instruction.Id;
                    if (!state.IsHandled(instruction.Id)) AddLog("[狗粮团购] 本机已停止，正在按原指令撤销停止前的安排");
                    state.MarkHandled(instruction.Id);
                    continue;
                }
                if (state.IsHandled(instruction.Id) || instruction.Kind == "BatchCompleted")
                    state.MarkHandled(instruction.Id);
                else if (instruction.Kind == "ManualOnline")
                {
                    // 已发送的原作业先对账；未发送的自动收尾让位给本次人工安排。
                    if (RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0
                        || state.Round != null
                        || onlineIntentVersion != Volatile.Read(ref _purchaseOnlineCancellationVersion)) continue;
                    if ((state.Ticket != null || state.SendGateClosed) && !await ReleasePurchaseTakeoverAsync(state, resume: false)) continue;
                    int generation;
                    lock (_purchaseOnlineGate)
                    {
                        if (onlineIntentVersion != _purchaseOnlineCancellationVersion || !PurchaseClientCurrent(client)
                            || RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0) continue;
                        foreach (var old in reply.Instructions.Where(i => i.Kind == "CompletionAction"))
                            state.MarkHandled(old.Id);
                        if (state.Completion is { } completion) state.MarkHandled(completion.Id);
                        state.Completion = null;
                        state.CompletionLaunch = null;
                        if (state.CompletionCancellation is { } cancelledCompletion)
                        {
                            state.CompletionCancellation = null;
                            ObserveOnlineTask(cancelledCompletion.CancelAsync(), "撤销旧团购收尾的未发送任务");
                        }
                        generation = state.AcceptManualOnline(instruction, _intentLifecycle);
                    }
                    if (generation > 0)
                    {
                        if (state.Waiting is { } waiting && !reply.Instructions.Any(i => i.Id == waiting.Id))
                            WithdrawPurchaseWaiting(state, "本次人工安排已撤回旧等待", acknowledge: false);
                        CancelRoomOrchestrationPending("收到更新的人工团购请求", revokeBatch: false);
                        reportOnline = generation;
                        AddLog("[狗粮团购] 已受理人工团购上线请求，等待本房间派工");
                    }
                }
                else if (state.Revoked)
                {
                    // 撤回先于未受理的派工；未启动的本机作业不存在占位执行占用。
                    if (instruction.Kind == "StartRound" && instruction.Context is { } cancelled
                        && cancelled.LocalUid == _config?.PlayerUid)
                    {
                        if (state.Round is { } previous && previous.InstructionId != instruction.Id) continue;
                        state.Round ??= new() { Context = cancelled, Group = CurrentPurchaseGroup ?? "", InstructionId = instruction.Id,
                            StopRequested = true, NeedsStopObservation = true };
                    }
                    if (instruction.Kind == "StopPurchase" || instruction.Kind == "EndRound" && instruction.Reason == "manual_stop") continue;
                    state.MarkHandled(instruction.Id);
                }
            }
            SavePurchaseState(state);
            if (state.Round is { StopRequested: true })
            {
                await FinishRevokedPurchaseAsync(state, budget.Token);
                return;
            }
            if (state.ReleaseStoppedTakeover)
            {
                if (!await ReleasePurchaseTakeoverAsync(state, resume: false,
                    preserveStopVersion: !state.Revoked && state.Round is { RecoveryAttempt: > 0, TerminalKind: null })) return;
                state.ReleaseStoppedTakeover = false;
                SavePurchaseState(state);
            }
            if (onlineConfirmed && ready is { } currentGeneration && reportOnline == 0)
            {
                reportOnline = await ReconcilePurchaseStandbyAsync(state, reply, currentGeneration, onlineIntentVersion);
                if (reportOnline > 0) return;
            }
            var holderGeneration = await CanRearmHolderAfterPurchaseResetAsync(state, budget.Token)
                ? TryAutoOnlinePurchaseHolder(state, reply) : 0;
            if (holderGeneration > 0) reportOnline = holderGeneration;
            // 首次/切房直接上线回执尚未提交完成时不在这条回调里抢占原任务。
            if (!onlineConfirmed || ready is null || state.LastGeneration != ready.Value || state.Revoked)
            {
                if (state.Revoked) await FinishRevokedPurchaseAsync(state, budget.Token);
                else if (state.OnlineGeneration == 0 && state.CompletionWorkflow != null)
                    await ObservePurchaseWorkflowAsync(state, budget.Token);
                return;
            }
            if (_intentLifecycle.GetRoomChainOrigin(ready.Value)?.RegistrationInFlight == true) return;
            if (GetRoomOrchestrationOnlineOrigin(ready.Value) is { } origin
                && ReadRoomOrchestrationExecution(origin.IntentId)?.OnlineConfirmed != true) return;
            if (state.ManualWorkPending && state.Round == null)
            {
                // 在本机开始普通任务和服务端预留席位之间可能差一拍。只结清本人尚未领取的那次派工。
                foreach (var end in reply.Instructions.Where(i => i is { Kind: "EndRound", Reason: "manual_work_priority" }))
                {
                    var start = reply.Instructions.FirstOrDefault(i => i.Kind == "StartRound" && i.RoundId == end.RoundId);
                    if (start?.Context is not { } context || context.HostUid != _config?.PlayerUid
                        || context.LocalUid != context.HostUid || state.IsHandled(start.Id) || state.ReadFailed) continue;
                    state.Round = new() { Context = context, Group = CurrentPurchaseGroup ?? "", InstructionId = start.Id,
                        TerminalKind = "groupNotStarted", EndRequested = true, TerminalReason = "人工任务优先，保留原候场资格" };
                    state.MarkHandled(start.Id);
                    state.MarkHandled(end.Id);
                    SavePurchaseState(state);
                    break;
                }
                return;
            }
            await RestorePurchaseLocalOwnershipAsync(state);
            if (CurrentPurchaseGroup == null && reply.Instructions.Any(i => i.Kind == "StartRound" && !state.IsHandled(i.Id)))
            {
                await RefreshActualPurchaseBindingAsync();
                if (!PurchaseClientCurrent(client) || state.Identity != PurchaseIdentity() || state.Revoked
                    || onlineIntentVersion != Volatile.Read(ref _purchaseOnlineCancellationVersion)) return;
            }
            AcceptPurchaseInstructions(state, reply);
            if (state.Round != null) await AdvancePurchaseRoundAsync(state);
            else if (state.Completion != null) await ApplyPurchaseCompletionAsync(client, state);
            else if (state.Waiting != null) await StartPurchaseWaitingAsync(state);
            else if (state.WaitingWorkflow != null) await ObservePurchaseWorkflowAsync(state, budget.Token);
        }
        catch (Exception ex) { ObservePurchaseError("同步或执行暂未确认，将继续核对：" + ex.Message); }
        finally
        {
            _purchaseGate.Release();
            if (reportOnline > 0) ObserveOnlineTask(ReportOnlineEventTrackedAsync(reportOnline,
                GetRoomOrchestrationOnlineOrigin(reportOnline)?.IntentId), "团购本机上线");
        }
    }

    private bool ObserveAuthorizedPurchaseReset(ArtifactsPurchaseLocalState state, PurchaseSyncReply reply, int onlineIntentVersion)
    {
        // 重连补报也要先处理原重置，不能让重启前保存的上线意图抢先覆盖它。
        if (reply.Instructions.LastOrDefault(i => i.Kind == "ResetLocal" && !state.IsHandled(i.Id)) is not { } reset)
            return false;
        if (state.ResetRecovery?.Id == reset.Id) RecordPurchaseRoomResetConfirmed(reset.Id);
        else if (onlineIntentVersion == Volatile.Read(ref _purchaseOnlineCancellationVersion))
        {
            if (SupersedeEarlierDirectOnlineReset(state, reply, reset)) return false;
            ObserveOnlineTask(RequestLocalExecutionResetAsync(reset.Id, reset.ResetBatchId, reset.ResetGeneration ?? 0,
                requestedAt: PurchaseResetTimestamp(reset.RequestedAtUtc), onlineAfterReset: reset.OnlineAfterReset), "补办房间已受理的团购重置");
        }
        return true;
    }

    private bool SupersedeEarlierDirectOnlineReset(ArtifactsPurchaseLocalState state, PurchaseSyncReply reply, PurchaseInstruction reset)
    {
        // 只确认当前主号的旧独立重置。接管已实际释放但清理尚未写完时，沿用轮询的收尾入口，不能重启 BGI。
        if (state.ResetRecovery != null || state.ReadFailed || state.Round != null || state.Identity != PurchaseIdentity()
            || !string.IsNullOrEmpty(reset.ResetBatchId) || reset.ResetGeneration is not > 0
            || reply.ServerTimeUtc == null || PurchaseResetTimestamp(reset.RequestedAtUtc) is not { } resetAt
            || reply.View?.Members.Any(m => m.Uid == _config?.PlayerUid && m.Role == "main") != true) return false;
        // 两个入口都已把请求时间换算到本机。比较同一时钟上的时点，避免把回包及处理耗时只算给锄地。
        if (NewerManualHoeingDirectOnline(reset.ResetGeneration.Value, resetAt, out var reason) is not { } batchId)
        {
            if (reason != null) AddLog($"[狗粮团购] 重置 {reset.Id}（代次={reset.ResetGeneration}）未跳过，{reason}");
            return false;
        }

        if (state.Ticket != null || state.SendGateClosed)
        {
            // 只有明确释放或确认原 BGI 进程已退出，才能交给原接管清理流程。进程未知仍保留原保护。
            if (!state.TakeoverReleased && (state.Epoch == null || CommandExecutor.ProbeOriginalBgiProcess(state.Epoch) != false))
                return false;
            state.ReleaseStoppedTakeover = true;
        }
        state.MarkHandled(reset.Id);
        SavePurchaseState(state);
        AddLog($"[狗粮团购] 旧重置 {reset.Id}（代次={reset.ResetGeneration}）早于一键锄地批次 {batchId}，继续切房直接上线，待清理接管={state.ReleaseStoppedTakeover}");
        return true;
    }

    private async Task<bool> CanRearmHolderAfterPurchaseResetAsync(ArtifactsPurchaseLocalState state, CancellationToken ct)
    {
        if (!state.RearmAfterReset) return true;
        var intentTimestamp = state.RearmMainAfterReset ? state.LastPurchaseResetTimestamp : state.HolderReleaseIntentTimestamp;
        if (intentTimestamp is not { } requestedAt) return !state.RearmMainAfterReset;
        if (GetBoundTaskCenterClient() is not { ServerEpoch: { } epoch } ext) return false;
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(2));
        var fence = await ext.ReadStateContinuationStopFenceAsync(epoch, probe.Token);
        if (fence == null || !CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch)) return false;
        lock (_purchaseOnlineGate)
        {
            if (!state.RearmAfterReset || state.Identity != PurchaseIdentity()
                || (state.RearmMainAfterReset ? state.LastPurchaseResetTimestamp : state.HolderReleaseIntentTimestamp) != requestedAt) return false;
            if (PurchaseIntentSurvivesStop(requestedAt, null, fence)) return true;
            CancelArtifactsPurchaseIntentAt(PurchaseObservedStopUtc(fence));
            return false;
        }
    }

    private int TryAutoOnlinePurchaseHolder(ArtifactsPurchaseLocalState state, PurchaseSyncReply reply)
    {
        if (EffectivePurchaseSettings(reply.Settings, reply.View) is not { } settings || state.ResetRecovery != null
            || state.ReadFailed || reply.Instructions.Any(i => i.Kind is "StopPurchase" or "ResetLocal" && !state.IsHandled(i.Id))) return 0;
        bool afterReset;
        bool holder;
        int version;
        lock (_purchaseOnlineGate)
        {
            holder = settings.HolderUids.Contains(_config!.PlayerUid, StringComparer.Ordinal);
            afterReset = holder ? state.RearmAfterReset : state.RearmMainAfterReset;
            if (!holder && !afterReset) return 0;
            version = _purchaseOnlineCancellationVersion;
        }

        // 重置撤回的旧轮仍走正常结清。只有本机清理结束后才能建立新一代上线意图。
        var resetReady = afterReset && state.Revoked && state.Round == null && state.Ticket == null && !state.SendGateClosed;
        // 旧版可能已消费作业终态，却没能上报退队。等服务端确认原轮释放后再重新登记。
        if (afterReset && !resetReady || resetReady && holder && PendingHolderRelease(state, reply.View) != null) return 0;
        // 正常收尾已消费旧代次。结批后即可待命，不要求先有主号开新批，也不能重进未结束的原批。
        var settled = holder && !state.Revoked && state.OnlineGeneration == 0 && state.CompletedBatchId is { Length: > 0 } completed
            && reply.View is { BatchId: { Length: > 0 } batchId } view && (view.Ended || completed != batchId);
        if (!afterReset && holder && (reply.Persisted == false || state.Round != null || state.Ticket != null
            || state.SendGateClosed || state.ReleaseStoppedTakeover || state.Completion != null || state.CompletionWorkflow != null
            || state.PendingDirectIntent != null || state.ManualWorkPending || PendingHolderRelease(state, reply.View) != null
            || reply.Instructions.Any(i => i.Kind is "StartRound" or "EndRound" or "CompletionAction" or "ManualOnline" && !state.IsHandled(i.Id)))) return 0;
        if (HasPendingPurchaseRoomSuccessor()) return 0; // 自动占位不能撤回已确认切房的原后继；人工上线仍走自己的入口。
        if ((!resetReady && state.OnlineGeneration != null && !settled) || CurrentPurchaseGroup == null
            || state.Identity != PurchaseIdentity() || _intentLifecycle.IsOnlineReady
            || RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0) return 0;

        var generation = _intentLifecycle.RaiseLocalIntent("command", null, null, onlyIfIdle: true);
        if (generation <= 0) return 0;
        bool accepted;
        lock (_purchaseOnlineGate)
        {
            accepted = version == _purchaseOnlineCancellationVersion && state.Identity == PurchaseIdentity()
                && _intentLifecycle.ArmedOnlineGeneration == generation && !RoomSwitchHasPendingRequest
                && Volatile.Read(ref _ordinaryStopInProgress) == 0;
            if (accepted)
            {
                state.RearmHolderAfterReset = false;
                state.RearmMainAfterReset = false;
                state.ResetBgiGeneration = null;
                state.ResetWithdrawnGeneration = null;
                state.HolderReleaseRoundId = null;
                state.HolderReleaseStartInstructionId = null;
                state.ResetRegistrationRecovery();
                state.OnlineGeneration = state.LastGeneration = generation;
                state.RegistrationPending = true;
                // 排队延迟不能把原重置补签成比途中 F11 更新的人工授权。
                state.OnlineIntentTimestamp = (afterReset ? state.LastPurchaseResetTimestamp ?? state.HolderReleaseIntentTimestamp : null)
                    ?? _intentLifecycle.ReadArmedIntentTimestamp(generation);
                state.HolderReleaseIntentId = null;
                state.HolderReleaseIntentTimestamp = null;
                state.AutomaticHolderGeneration = afterReset ? null : generation;
                state.HolderResetOnlineGeneration = afterReset ? generation : null;
                state.CompletedBatchId = null;
                if (state.Lifetime.IsCancellationRequested) state.Lifetime = new CancellationTokenSource();
                state.Revoked = false;
                _intentLifecycle.NoteReportPending(generation);
            }
        }
        if (!accepted)
        {
            _intentLifecycle.RevokeArmedIntent(generation, "小号上线前收到新的停止或切房请求");
            return 0;
        }
        SavePurchaseState(state);
        AddLog(afterReset ? "[狗粮团购] 状态重置完成，正在重新登记上线" : "[狗粮团购] 本机为占位小号，已自动上线待命");
        return generation;
    }

    private void ArmManualPurchaseHolderRelease(ArtifactsPurchaseLocalState state, string id, long timestamp,
        CancellationToken? switchToken = null)
    {
        if (_config?.PlayerUid is not { } uid || state.Round is { IsHolder: false }
            || state.Round == null && CurrentPurchaseSettings?.HolderUids.Contains(uid, StringComparer.Ordinal) != true) return;
        state.HolderReleaseIntentId = id;
        state.HolderReleaseIntentTimestamp = timestamp;
        state.HolderReleaseOnlyWhileSwitching = switchToken.HasValue;
        state.HolderReleaseSwitchToken = switchToken;
        if (state.Round is { } round)
        {
            state.HolderReleaseRoundId = round.Context.RoundId;
            state.HolderReleaseStartInstructionId = round.InstructionId;
        }
        else if (_purchaseView is { Ended: false } view && view.RoundFor(uid) is { Length: > 0 } roundId
            && view.Members.FirstOrDefault(m => m.Uid == uid && m.Role == "holder" && !m.ReleaseConfirmed) is { } member)
        {
            state.HolderReleaseRoundId = roundId;
            state.HolderReleaseStartInstructionId = member.StartInstructionId;
        }
        SavePurchaseState(state);
    }

    private void FinishPurchaseHolderSwitchRelease(CancellationToken switchToken)
    {
        lock (_purchaseOnlineGate)
        {
            if (_purchaseState is not { HolderReleaseOnlyWhileSwitching: true } state
                || state.HolderReleaseSwitchToken != switchToken) return;
            state.HolderReleaseIntentId = null;
            state.HolderReleaseIntentTimestamp = null;
            state.HolderReleaseSwitchToken = null;
            state.HolderReleaseOnlyWhileSwitching = false;
            SavePurchaseState(state);
        }
    }

    private async Task CompleteManualPurchaseHolderReleaseAsync(ArtifactsPurchaseLocalState state, BgiExternalClient ext)
    {
        if (!await _purchaseHolderReleaseGate.WaitAsync(0)) return;
        try
        {
            var intent = state.HolderReleaseIntentId;
            var switchToken = state.HolderReleaseSwitchToken;
            var release = PendingHolderRelease(state, _purchaseView);
            var cleanup = !state.Revoked && intent == null ? state.ExitedHolderContext : null;
            bool Current() => ReferenceEquals(_purchaseState, state) && state.Round == null
                && state.ResetRecovery is not { ExecutionReady: false } // 重置期间由统一退队入口处理，不重复发送小号退队。
                && (cleanup == null ? state.Revoked && intent != null : !state.Revoked && !state.ManualWorkPending
                    && cleanup.RoundId == release?.RoundId && cleanup.LocalUid == _config?.PlayerUid
                    && _intentLifecycle.ArmedOnlineGeneration == state.OnlineGeneration && state.OnlineGeneration > 0
                    && _purchaseView?.Members.Any(m => m.Uid == cleanup.LocalUid && m.State == "Releasing") == true)
                && state.HolderReleaseIntentId == intent && PendingHolderRelease(state, _purchaseView) == release
                && (!state.HolderReleaseOnlyWhileSwitching || switchToken is { IsCancellationRequested: false } && RoomSwitchHasPendingRequest)
                && Volatile.Read(ref _ordinaryStopInProgress) == 0 && ReferenceEquals(ext, GetBoundTaskCenterClient());
            if (release == null || !Current() || (cleanup == null ? state.HolderReleaseIntentTimestamp : state.OnlineIntentTimestamp) is not { } requestedAt
                || release.Value.StartInstructionId is { Length: > 0 } exact && state.HolderReleaseStartInstructionId != exact
                || ext.ServerEpoch is not { } epoch || _config?.PlayerUid is not { Length: > 0 } uid) return;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(switchToken ?? CancellationToken.None,
                cleanup == null ? CancellationToken.None : state.Lifetime.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(30));
            if (cleanup != null)
            {
                if (_commandExecutor == null) return;
                var boundary = await _commandExecutor.CaptureExecutionBoundarySnapshotAsync();
                if (!boundary.Known || boundary.SlotOccupied || boundary.Active != null || boundary.ProcessId != epoch.ProcessId
                    || boundary.StartTicksUtc != epoch.StartTicksUtc || !Current()) return;
            }
            var fence = await ext.ReadStateContinuationStopFenceAsync(epoch, budget.Token);
            if (fence == null || !Current() || !CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch)) return;
            if (cleanup != null && PurchaseStopHistoryPending(state, fence)) return;
            if (cleanup == null ? fence.PurchaseStopTimestamp >= requestedAt : !PurchaseRegistrationSurvivesStop(state, fence, standby: false))
            {
                lock (_purchaseOnlineGate)
                    if (Current()) CancelArtifactsPurchaseIntentAt(PurchaseObservedStopUtc(fence));
                return;
            }
            var result = await ext.SendCommandAsync("ext.artifactsGroupPurchasing.releaseAfterManualAction", new
            {
                uid, bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                expectedStopVersion = fence.Version, recoveryContext = cleanup
            }, TimeSpan.FromSeconds(28), budget.Token);
            if (!Current()) return;
            // 退队命令之后仍由原同步观察稳定单人 HUD，再用原轮、原派工编号补报。
            if (result is not { Success: true })
                ObservePurchaseError("占位退队待恢复：" + (result.ErrorMessage ?? result.ErrorCode));
        }
        catch (Exception ex) { ObservePurchaseError("占位退队待恢复：" + ex.Message); }
        finally { _purchaseHolderReleaseGate.Release(); }
    }

    private (string RoundId, string? StartInstructionId)? PendingHolderRelease(ArtifactsPurchaseLocalState state, PurchaseRoomView? view)
    {
        lock (_purchaseOnlineGate)
        {
            if (view is not { Ended: false } || _config?.PlayerUid is not { Length: > 0 } uid
                || view.RoundFor(uid) is not { Length: > 0 } id
                || id != state.HolderReleaseRoundId || state.Identity != PurchaseIdentity()
                || state.Round is { } round && (!round.IsHolder || round.Context.LocalUid != uid || round.Context.RoundId != id)) return null;
            var member = view.Members.FirstOrDefault(m => m.Uid == uid && m.Role == "holder" && !m.ReleaseConfirmed
                && (m.State == "Releasing" || m.State == "Recovering" && (state.Revoked || state.Round == null)
                    || m.State == "Positioning" && state.Round == null));
            return member == null ? null : (id, member.StartInstructionId);
        }
    }

    internal bool AppendResetHolderRelease(ArtifactsPurchaseLocalState state, List<PurchaseEvent> events,
        Func<bool> gameRunning, bool soloConfirmed = false)
    {
        if (PendingHolderRelease(state, _purchaseView) is not { } pending) return false;
        var instructionId = state.HolderReleaseStartInstructionId;
        if (pending.StartInstructionId != null && pending.StartInstructionId != instructionId) return false;
        // 重置或作业终态只证明旧执行已退出，游戏仍可能在队内。不能凭空闲或断线确认退队。
        try
        {
            if (!soloConfirmed && gameRunning())
            {
                ObservePurchaseError("原轮作业已退出，正在等候游戏确认小号退队");
                return false;
            }
        }
        catch (Exception ex)
        {
            ObservePurchaseError("重置后暂不能确认游戏已退出，将继续核对：" + ex.Message);
            return false;
        }
        if (PendingHolderRelease(state, _purchaseView) is not { } current || current != pending
            || state.HolderReleaseStartInstructionId != instructionId) return false;
        events.Add(new(pending.RoundId, "report", new(PurchasePhase.Released, Reason: soloConfirmed
            ? "已确认原轮占位作业退出，游戏已回到单人世界" : "已确认原轮占位作业和本机会话游戏均已退出"),
            StartInstructionId: instructionId));
        events.Add(new(pending.RoundId, "groupCancelled", Reason: "原轮占位作业已结清", StartInstructionId: instructionId));
        return true;
    }

    private async Task<PurchaseSyncReply?> ExchangePurchaseAsync(SignalRClient client, ArtifactsPurchaseLocalState? state,
        bool online, int generation, PurchaseRoomSettings? settings, bool deliverRoundReports, CancellationToken ct)
    {
        // 仍上报实际绑定，避免别处改回自动后，本机旧的手动类型缓存屏蔽识别证据。
        var binding = ActualPurchaseGroup != null;
        var events = new List<PurchaseEvent>();
        var round = state?.Round;
        var sequence = round?.AcknowledgedSequence ?? 0;
        var terminalSent = false;
        string? recoverEnvironment = null;
        var stillInParty = false;
        var ext = CurrentPurchaseGroup != null || round != null || state?.HolderReleaseRoundId != null
            ? GetBoundTaskCenterClient() : null;
        if (CurrentPurchaseGroup != null && online && state != null && !state.BulkRouteChecked && state.Round == null
            && state.Completion == null && state.NextBulkCheckUtc <= DateTime.UtcNow
            && CurrentPurchaseSettings?.HolderUids.Contains(_config!.PlayerUid) != true)
        {
            state.NextBulkCheckUtc = DateTime.UtcNow.AddSeconds(10);
            if (ext != null)
            {
                try
                {
                    var result = await ext.SendCommandAsync("ext.artifactsGroupPurchasing.bulkRoute", new { uid = _config!.PlayerUid }, TimeSpan.FromSeconds(3), ct);
                    if (result is { Success: true, Data: { Length: > 0 } data })
                    {
                        using var doc = JsonDocument.Parse(data);
                        if (doc.RootElement.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.String && route.GetString() is "A" or "B")
                            state.BulkRoute = route.GetString();
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { ObservePurchaseError("批发收尾暂无法读取：" + ex.Message); }
            }
            state.BulkRouteChecked = state.BulkRoute != null;
            if (!state.BulkRouteChecked) ObservePurchaseError("批发收尾路线未知，默认参加团购");
            SavePurchaseState(state);
        }
        if (deliverRoundReports && state != null && round == null && PendingHolderRelease(state, _purchaseView) is { } pendingRelease)
        {
            var liveBoundWindow = false;
            bool GameRunning() => liveBoundWindow || StartupFlowRunner.IsGameRunning(strict: true, includeCloud: true);
            var soloConfirmed = false;
            try
            {
                if (ext is { ServerEpoch: { } soloEpoch })
                {
                    var result = await ext.SendCommandAsync("ext.artifactsGroupPurchasing.solo", null, TimeSpan.FromSeconds(2), ct);
                    if (result is { Success: true, Data.Length: > 0 } && CoordinatedBatchLoop.SameEpoch(soloEpoch, ext.ServerEpoch)
                        && PendingHolderRelease(state, _purchaseView) == pendingRelease)
                    {
                        using var evidence = JsonDocument.Parse(result.Data);
                        soloConfirmed = evidence.RootElement.TryGetProperty("solo", out var solo) && solo.ValueKind == JsonValueKind.True;
                        stillInParty = solo.ValueKind == JsonValueKind.False && evidence.RootElement.TryGetProperty("verifiedRelease", out var verified)
                            && verified.ValueKind == JsonValueKind.True;
                        liveBoundWindow = evidence.RootElement.TryGetProperty("liveGameWindow", out var live) && live.ValueKind == JsonValueKind.True;
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { ObservePurchaseError("游戏退队状态暂不可读，将继续核对：" + ex.Message); }
            if (!AppendResetHolderRelease(state, events, GameRunning, soloConfirmed)
                && state.HolderReleaseIntentId != null && ext != null)
                ObserveOnlineTask(CompleteManualPurchaseHolderReleaseAsync(state, ext), "手动操作后的占位退队");
        }
        else if (deliverRoundReports && state != null && round != null)
        {
            var reportsRead = !round.Submitted;
            var knownNeverStarted = round.HasProvenNeverStarted;
            // 人工让位已按原键确认未执行。再次解释 queueCancelled 会把保留候场误判成用户撤回。
            if (!round.YieldBeforeStart && round.Epoch != null && ext != null && CoordinatedBatchLoop.SameEpoch(round.Epoch, ext.ServerEpoch))
            {
                using var localBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                localBudget.CancelAfter(TimeSpan.FromSeconds(2));
                var localToken = localBudget.Token;
                BgiTaskQueueStatus? terminal = null;
                if (round.JobId != null || round.Submitted)
                {
                    try
                    {
                        terminal = round.JobId != null
                            ? await ext.QueryTaskQueueStatusAsync(round.JobId, localToken)
                            : await ext.QueryTaskQueueStatusByKeyAsync(round.Key, localToken);
                        if (terminal is { Status: not (null or "not_found"), TaskHandle.Length: > 0 })
                            round.JobId ??= terminal.TaskHandle;
                        if (terminal?.Status == "running") round.ConfigStarted = true;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    { ObservePurchaseError("本机作业终态暂不可读，继续原轮同步：" + ex.Message); }
                }
                using var reportBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reportBudget.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    // 作业退出证明先于报告读取，避免漏掉退出前最后一条退队或路线结果。
                    var publishSnapshot = round.SnapshotAtUtc > round.AppliedSnapshotAtUtc
                        && DateTime.UtcNow - round.SnapshotAtUtc <= TimeSpan.FromSeconds(20);
                    var result = await ext.SendCommandAsync("ext.artifactsGroupPurchasing.exchange", new
                    {
                        roundId = round.Context.RoundId, idempotencyKey = round.Key,
                        snapshot = publishSnapshot ? round.Snapshot : null, acknowledged = round.AcknowledgedSequence
                    }, TimeSpan.FromSeconds(2), reportBudget.Token);
                    if (result is { Success: true, Data: { Length: > 0 } data })
                    {
                        var exchange = JsonSerializer.Deserialize<ArtifactsPurchaseExchange>(data, GatewayJson.Options);
                        reportsRead = exchange != null;
                        if (publishSnapshot && exchange?.Active == true) round.AppliedSnapshotAtUtc = round.SnapshotAtUtc;
                        foreach (var report in (exchange?.Reports ?? []).Where(r => r.Sequence > round.AcknowledgedSequence).OrderBy(r => r.Sequence))
                        {
                            events.Add(new(round.Context.RoundId, "report", report.Report, StartInstructionId: round.InstructionId));
                            round.NativeStarted = true;
                            if (report.Report.Phase is PurchasePhase.Completed or PurchasePhase.Partial or PurchasePhase.Failed or PurchasePhase.Cancelled)
                            {
                                round.NativeTerminal = report.Report.Phase;
                                round.TerminalReason = report.Report.Reason;
                            }
                            sequence = Math.Max(sequence, report.Sequence);
                        }
                    }
                    if (!state.Revoked && round.CanRecoverEnvironment(terminal))
                    {
                        // 只在原作业确定退出、原进度可交换时恢复。报告未读到则保留原键等待，
                        // 不把暂时的队列/执行环境异常直接结清为整轮失败。
                        if (reportsRead)
                        {
                            recoverEnvironment = terminal!.ErrorCode;
                            events.RemoveAll(e => e.Report?.Phase is PurchasePhase.Cancelled or PurchasePhase.Failed);
                            events.Add(new(round.Context.RoundId, "report", new(PurchasePhase.Recovering,
                                Reason: "原作业执行环境暂不可用，正在核实同轮未完成进度（" + recoverEnvironment + "）"),
                                StartInstructionId: round.InstructionId));
                        }
                    }
                    else if (ArtifactsPurchaseBinding.GroupTerminalKind(terminal) is { } kind)
                    {
                        // 取消替换进程的排队项不能证明上一进程没有进入房主世界。
                        knownNeverStarted |= round.QueueCancellationProvesNoExecution(terminal);
                        round.TerminalKind = VerifiedPurchaseGroupOutcome(kind, round.IsHolder, round.NativeTerminal);
                        round.TerminalReason = kind == "groupCompleted" && !round.IsHolder && round.NativeTerminal == null
                            ? "配置组已退出，但未取得本轮原生团购完成证据；请核对组内起点和执行条件"
                            : ArtifactsPurchaseBinding.TerminalReason(round.TerminalKind,
                                round.NativeTerminal, round.TerminalReason, terminal!.ErrorMessage);
                        if (kind == "groupCancelled" && !round.StopRequested) RevokePurchaseState(state);
                        if (kind == "groupCancelled" && round.StopRequested && round.EndRequested && !state.Revoked)
                        {
                            round.TerminalKind = "groupFailed";
                            round.TerminalReason ??= "主号准备等待结束，已撤回尚未启动的配置组";
                        }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { ObservePurchaseError("本机作业状态暂不可读，继续原轮同步：" + ex.Message); }
            }
            if (!round.IsHolder && (round.ConfigStarted || round.NativeStarted))
                events.Insert(0, new(round.Context.RoundId, "groupStarted", StartInstructionId: round.InstructionId));
            if (!round.NeedsStopObservation && round.TerminalKind != null && (reportsRead || round.Epoch != null
                    && CommandExecutor.ProbeOriginalBgiProcess(round.Epoch) == false))
            {
                if (round.IsHolder)
                {
                    if (knownNeverStarted)
                        events.Add(new(round.Context.RoundId, "report", new(PurchasePhase.Released,
                            Reason: "本机未进入本轮占位任务，已确认没有本轮占位执行占用"), StartInstructionId: round.InstructionId));
                    if (round.EverSubmitted && !knownNeverStarted)
                    {
                        // 即使配置组在进入原生团购节点前终结，作业退出也不能证明已退队。保留原轮身份继续补查。
                        state.HolderReleaseRoundId = round.Context.RoundId;
                        state.HolderReleaseStartInstructionId = round.InstructionId;
                        state.ExitedHolderContext = round.Context;
                        SavePurchaseState(state);
                    }
                }
                events.Add(new(round.Context.RoundId, round.TerminalKind, Reason: round.TerminalReason, StartInstructionId: round.InstructionId));
                terminalSent = true;
            }
        }
        if (state?.Revoked == true) online = false;
        if (state?.PendingDirectIntent != null && !online && !state.Revoked) generation = 0;
        if (!PurchaseClientCurrent(client)) return null;
        var fallbackWithdrawalConfirmed = false;
        if (state is { Revoked: true, UnconfirmedRegistrationFallback: > 0 } withdrawing
            && withdrawing.UnconfirmedRegistrationFallback is { } replaced && replaced != generation
            && withdrawing.MatchesReplacedRegistration(replaced) && withdrawing.ResetRecovery == null)
        {
            // 用户可能在控制房换号之前明确撤回。旧正式报名与尚未确认的新号均按原身份撤回，
            // 服务端只处理本执行端当前登记，迟到旧号不会影响更新的报名。
            var withdrawal = await client.SyncArtifactsPurchaseAsync(new(RoomCode, binding, false, replaced, RecoveryVersion: 1), ct);
            if (!PurchaseClientCurrent(client) || !withdrawing.Revoked || state.LastGeneration != generation) return null;
            fallbackWithdrawalConfirmed = withdrawal is { IsPurchaseRoom: true, Persisted: not false };
        }
        var registrationProbe = online && !deliverRoundReports && settings == null;
        var declinedManual = registrationProbe ? null : state?.DeclinedManualId;
        if (declinedManual != null)
            events.Add(new("", "declineManual", StartInstructionId: declinedManual));
        var acknowledged = registrationProbe ? null : state?.PendingAcks();
        string[]? liveManualOnline = null;
        // 派工请求留在服务端，直到本机可恢复同一轮。内存回执能推进上线，但不能删除重启时用来续办的原指令。
        if (state != null && acknowledged is { Length: > 0 } && !SavePurchaseState(state))
        {
            if (online && generation > 0) liveManualOnline = state.LiveManualOnlineAcks(generation);
            acknowledged = state.CompletedResetAcks(acknowledged);
        }
        var sentAt = DateTimeOffset.UtcNow;
        var reply = await client.SyncArtifactsPurchaseAsync(new(RoomCode, binding, online, generation,
            state?.BulkRoute, settings, events, acknowledged,
            BindingKnown: binding || _purchaseBindingKnown != null && _purchaseBindingKnown == PurchaseBindingRevision(),
            AutomaticHolderOnline: generation > 0 && state?.AutomaticHolderGeneration == generation,
            LiveManualOnlineAcknowledged: liveManualOnline, RecoveryVersion: 1,
            DeferForManualWork: state is { Revoked: false } && (state.ManualWorkPending || round?.YieldBeforeStart == true),
            RegistrationProbe: registrationProbe,
            ReplacedRegistrationGenerations: state?.RenewalGeneration == generation && generation > 0
                ? state.ReplacedRegistrationGenerations.ToArray() : null,
            RenewedConfirmedRegistration: state?.RenewalGeneration == generation && generation > 0
                && state.RenewalOfConfirmedRegistration), ct);
        if (reply == null || !PurchaseClientCurrent(client)) return null;
        if (reply.ServerTimeUtc is { } serverTime && reply.Instructions.Any(i => i.Kind is "ManualOnline" or "ResetLocal" or "StopPurchase" or "StartRound"))
        {
            // 重置和它所取代的停止用同一时间基准。同步换算参考时刻，保持切房判断使用的指令年龄不变。
            reply = reply with { ServerTimeUtc = sentAt, Instructions = reply.Instructions.Select(i =>
                ArtifactsPurchaseLocalState.LocalManualTime(i, serverTime, sentAt)).ToArray() };
        }
        PublishPurchaseRoom(reply);
        if (!reply.IsPurchaseRoom && (!binding || reply.RoomType == ControlRoomType.Hoeing)
            && state is { Round: null, Ticket: null, SendGateClosed: false })
        {
            // 已按实际普通绑定切回原用途，不能将这次普通上线保存成未来团购报名。
            state.OnlineGeneration = null;
            state.CompletedBatchId = null;
            state.Policy = null;
            SavePurchaseState(state);
            if (ReferenceEquals(_purchaseState, state)) _purchaseState = null;
            return reply;
        }
        if (state != null)
        {
            state.IsPurchaseRoom = reply.IsPurchaseRoom;
            if (stillInParty && online && round == null && ext != null && state.ExitedHolderContext != null
                && state.HolderReleaseIntentId == null && !state.Revoked && !reply.Instructions.Any(i =>
                    i.Kind is "StopPurchase" or "ResetLocal" or "StartRound" or "ManualOnline"))
                ObserveOnlineTask(CompleteManualPurchaseHolderReleaseAsync(state, ext), "原轮已退出作业的占位小号核实退队");
            if (reply.Persisted == false)
                ObservePurchaseError("房间进度暂未落盘，保留原作业结果待补传");
            else
            {
                if (fallbackWithdrawalConfirmed && state.Revoked && state.LastGeneration == generation)
                    state.UnconfirmedRegistrationFallback = null;
                if (declinedManual != null && state.DeclinedManualId == declinedManual
                    && reply.RecoveryVersion >= 1 && reply.Instructions.All(i => i.Id != declinedManual)) state.DeclinedManualId = null;
                if (acknowledged is { Length: > 0 })
                    state.AcksDelivered(acknowledged.Where(id => !reply.Instructions.Any(i => i.Id == id && i.Kind == "ManualOnline")));
            }
            if (round != null)
            {
                // 只在服务端确实保存后清掉唯一的报告；临时故障仍把最新快照送进游戏。
                if (reply.Persisted != false) round.AcknowledgedSequence = sequence;
                var snapshot = reply.Rounds.FirstOrDefault(r => r.RoundId == round.Context.RoundId)?.Snapshot;
                if (snapshot != null)
                {
                    round.Snapshot = snapshot;
                    round.SnapshotAtUtc = DateTime.UtcNow;
                }
                if (recoverEnvironment != null && reply.Persisted != false && state.Round == round && !state.Revoked
                    && !round.StopRequested && !round.EndRequested && round.Epoch is { } oldEpoch
                    && ext != null && snapshot != null && round.JobId is { } oldJob
                    && !reply.Instructions.Any(i => i.Kind is "StopPurchase" or "EndRound" or "ResetLocal" && !state.IsHandled(i.Id)))
                {
                    var oldKey = round.Key;
                    round.BeginEnvironmentRecovery();
                    if (recoverEnvironment is "task_busy" or "takeover_conflict" or "preempt_timeout")
                        state.ReleaseStoppedTakeover = true; // 原票已不适用，按原轮重新核对执行位置。
                    if (SavePurchaseState(state))
                        ObserveOnlineTask(ext.AcknowledgeTaskResultAsync(oldKey, oldJob, oldEpoch), "团购环境恢复前原作业结清");
                    AddLog($"[狗粮团购] 原作业暂不可继续（{recoverEnvironment}），接续原轮 {round.Context.RoundId} 未完成步骤");
                }
                if (terminalSent && reply.Persisted != false)
                {
                    if (round.TerminalKind == "groupFailed" && round.NativeTerminal == PurchasePhase.Partial)
                    {
                        var detail = ArtifactsPurchaseBinding.ReasonText("partial", round.TerminalReason);
                        AddLog($"[狗粮团购] 本轮部分完成：{(detail.Length == 0 ? "未收到具体原因" : detail)}（轮次={round.Context.RoundId}，配置组「{round.Group}」）。此结果仅指本轮团购，不代表切房或后续任务失败。");
                    }
                    // 准备超时也会停止当前派工，但后继仍可能要求恢复被挂起的原计划。
                    state.ReleaseStoppedTakeover |= round.StopRequested && (!round.EndRequested || state.Revoked);
                    state.Round = null;
                    // 先保存已结清原派工，再允许 BGI 回收唯一的终态及最后报告。助手若在两次写入之间退出，
                    // 仍有原 BGI 结果可对账，不会回到一个永久查无结果的旧作业。
                    if (SavePurchaseState(state) && ext != null && round.Epoch != null && round.JobId is { } job)
                    {
                        try
                        {
                            await ext.SendCommandAsync("ext.artifactsGroupPurchasing.exchange", new
                            { roundId = round.Context.RoundId, idempotencyKey = round.Key, snapshot = round.Snapshot, acknowledged = sequence },
                                TimeSpan.FromSeconds(2), ct);
                        }
                        catch (Exception ex) { ObservePurchaseError("原游戏报告确认待补：" + ex.Message); }
                        ObserveOnlineTask(ext.AcknowledgeTaskResultAsync(round.Key, job, round.Epoch), "团购作业终态已同步后的回收");
                    }
                }
            }
            SavePurchaseState(state);
        }
        return reply;
    }

    internal static string VerifiedPurchaseGroupOutcome(string kind, bool isHolder, PurchasePhase? native) =>
        kind == "groupCompleted" && (native is PurchasePhase.Partial or PurchasePhase.Failed or PurchasePhase.Cancelled
            || !isHolder && native != PurchasePhase.Completed) ? "groupFailed" : kind;

    internal void ApplyPurchaseStopInstructions(ArtifactsPurchaseLocalState state, IReadOnlyList<PurchaseInstruction> instructions,
        ref int onlineIntentVersion)
    {
        for (var index = 0; index < instructions.Count; index++)
        {
            var stop = instructions[index];
            if (stop.Kind != "StopPurchase" && (stop.Kind != "EndRound" || stop.Reason != "manual_stop")) continue;
            PurchaseInstruction? original = null;
            bool IsRoundStart(PurchaseInstruction instruction) => instruction.Kind == "StartRound" && instruction.RoundId == stop.RoundId;
            if (stop.Kind == "EndRound" && stop.Context == null)
            {
                if (stop.SupersededStartInstructionId is { } exact)
                    original = instructions.LastOrDefault(i => IsRoundStart(i) && i.Id == exact);
                else
                {
                    // 旧服务端没有派工编号时，用派发顺序：旧停止不能消费它之后的新派工。
                    var newer = instructions.Skip(index + 1).LastOrDefault(IsRoundStart);
                    if (newer != null && (state.Round == null || state.Round.InstructionId == newer.Id))
                    { state.MarkHandled(stop.Id); continue; }
                    original = instructions.Take(index).LastOrDefault(IsRoundStart);
                }
            }
            ApplyPurchaseStopInstruction(state, original == null ? stop : stop with
            { Context = original.Context, SupersededStartInstructionId = original.Id }, ref onlineIntentVersion);
        }
    }

    private void ApplyPurchaseStopInstruction(ArtifactsPurchaseLocalState state, PurchaseInstruction stop,
        ref int onlineIntentVersion)
    {
        if (state.IsHandled(stop.Id)) { state.MarkHandled(stop.Id); return; }
        string? stoppedCompletion = null;
        lock (_purchaseOnlineGate)
        {
            if (stop.Kind == "StopPurchase" && IsPurchaseStopOlderThanReset(state, stop.SupersededResetId,
                    PurchaseResetTimestamp(stop.RequestedAtUtc)))
            {
                state.MarkHandled(stop.Id);
                return;
            }
            if (state.Round is { } round && round.Context.RoundId == stop.RoundId
                && (stop.SupersededStartInstructionId == null || stop.SupersededStartInstructionId == round.InstructionId))
                round.StopRequested = true;
            else if (stop.Context is { } context && context.LocalUid == _config?.PlayerUid && context.RoundId == stop.RoundId)
            {
                var isHolder = context.LocalUid != context.HostUid;
                var original = stop.SupersededStartInstructionId;
                if (!isHolder || original != null)
                {
                    // 没收到已确认的派工，但仍得先核对原 BGI 是否受理过，而不是让服务端等一条已撤回派工。
                    if (state.Round != null) return; // 旧执行尚未结清，不能确认另一次派工的停止。
                    state.Round = new() { Context = context, Group = CurrentPurchaseGroup ?? "", InstructionId = original ?? "",
                        StopRequested = true, NeedsStopObservation = true };
                    if (original != null) state.MarkHandled(original);
                }
            }
            // 旧版 EndRound 只能撤回它明确指向的作业。新版 StopPurchase 同时撤回当时的上线/等待/收尾。
            var latestGeneration = Math.Max(state.LastGeneration, _intentLifecycle.ArmedOnlineGeneration ?? 0);
            var stopsExactReset = StopsCurrentPurchaseReset(state, stop.SupersededResetId, latestGeneration);
            var automatic = state.AutomaticHolderGeneration == latestGeneration;
            // 精确同代或同一续号的身份优先，不能因网络往返导致的时间估算偏差吞掉真实停止。
            var sameRenewedIntent = state.LastGeneration == latestGeneration && stop.OnlineGeneration is { } oldGeneration
                && state.MatchesReplacedRegistration(oldGeneration);
            var exactIntent = stop.OnlineGeneration == latestGeneration || sameRenewedIntent;
            var olderThanIntent = !exactIntent && !automatic && !stopsExactReset && stop.RequestedAtUtc is { } issued
                && PurchaseResetTimestamp(issued) < state.OnlineIntentTimestamp;
            if (stop.Kind == "StopPurchase" && (stop.OnlineGeneration != null || onlineIntentVersion == _purchaseOnlineCancellationVersion))
                stoppedCompletion = state.MarkActionStops(sameRenewedIntent ? latestGeneration : stop.OnlineGeneration);
            var supersededByLegacyReset = stop.RequestedAtUtc == null && !stopsExactReset
                && state.ResetWithdrawnGeneration is { } withdrawn
                && stop.OnlineGeneration is { } stoppedGeneration && stoppedGeneration <= withdrawn
                && (state.ResetRecovery != null || state.RearmAfterReset || state.ResetBgiGeneration.HasValue);
            if (stop.Kind == "StopPurchase" && !supersededByLegacyReset && !olderThanIntent
                && (stopsExactReset || onlineIntentVersion == _purchaseOnlineCancellationVersion)
                && (stopsExactReset || stop.OnlineGeneration is not { } generation || latestGeneration <= generation
                    || automatic || sameRenewedIntent))
            {
                state.RememberLocalStop(stop.RequestedAtUtc ?? DateTimeOffset.UtcNow);
                onlineIntentVersion = ++_purchaseOnlineCancellationVersion;
                _purchaseWithdrawalVersion++;
                state.RearmHolderAfterReset = false;
                state.RearmMainAfterReset = false;
                if (state.ResetRecovery is { } reset) state.MarkHandled(reset.Id);
                state.ResetRecovery = null;
                state.HolderResetOnlineGeneration = null;
                state.HolderReleaseIntentId = null;
                state.HolderReleaseIntentTimestamp = null;
                RevokePurchaseState(state);
                // 实时全停止处理普通任务；持久的团购通知只撤回原指令身份。
            }
        }
        // The room can remove StopPurchase as soon as it receives this ACK. Cancel the exact
        // local automatic leave first, even when older job stops still own the background gate.
        if (stoppedCompletion is null || RevokeStoppedPurchaseCompletion(stoppedCompletion))
            state.MarkHandled(stop.Id);
    }

    private bool RevokeStoppedPurchaseCompletion(string actionId)
    {
        var id = RoomOrchestrationIntentPrefix + "purchase-" + actionId;
        lock (_roomOrchestrationExecutionGate)
        {
            if (!_roomOrchestrationExecutions.TryGetValue(id, out var record) || !record.IsArtifactsPurchase) return true;
            if (_pendingRoomOrchestration is { } pending && pending.Id == id && !pending.Lifetime.IsCancellationRequested)
            {
                pending.CancellationReason = "收到原团购停止";
                ObserveOnlineTask(pending.Lifetime.CancelAsync(), "撤销原切房后继");
            }
            // A previous write might have failed even though the in-memory intent is revoked.
            if (record.OnlineRevoked) return SaveRoomOrchestrationExecutionLocked(purchase: true);
            return UpdateRoomOrchestrationExecution(id, old => old with
            { OnlineRevoked = true, PostState = old.SubmitAttempted ? old.PostState : "cancelled" });
        }
    }

    private void WithdrawPurchaseWaiting(ArtifactsPurchaseLocalState state, string reason, bool acknowledge = true)
    {
        if (state.Waiting is not { } waiting) return;
        state.Waiting = null;
        state.WaitingLaunch = null;
        state.WaitingBindingAttempted = null;
        var cancellation = state.WaitingCancellation;
        state.WaitingCancellation = null;
        if (acknowledge) state.MarkHandled(waiting.Id);
        if (cancellation != null) ObserveOnlineTask(cancellation.CancelAsync(), "撤销未发送的团购等待任务");
        AddLog($"[狗粮团购] 等待派工 {waiting.Id} 不再申请启动，{reason}");
    }

    private void AcceptPurchaseInstructions(ArtifactsPurchaseLocalState state, PurchaseSyncReply reply)
    {
        // 人工再次指定待执行主号时可关闭等待任务。仅停止继续派发已撤回的等待请求，正在运行的普通任务保持运行。
        if (state.Waiting is { } waiting && !reply.Instructions.Any(i => i.Id == waiting.Id))
            WithdrawPurchaseWaiting(state, "原派工已撤回", acknowledge: false);
        var startInReply = reply.Instructions.Any(i => i.Kind == "StartRound" && !state.IsHandled(i.Id));
        var completionInReply = reply.Instructions.Any(i => i.Kind == "CompletionAction" && !state.IsHandled(i.Id));
        foreach (var instruction in reply.Instructions)
        {
            if (state.IsHandled(instruction.Id)) { state.MarkHandled(instruction.Id); continue; }
            switch (instruction.Kind)
            {
                case "StartRound" when instruction.Context is { } context && context.LocalUid == _config?.PlayerUid:
                    if (state.Round is { } assigned && (assigned.Context.RoundId != instruction.RoundId
                        || assigned.InstructionId != instruction.Id)) continue;
                    if (!ArtifactsPurchaseBinding.MatchesDispatch(reply, instruction))
                    {
                        ObservePurchaseError("当前房间回执无法确认本人的团购轮次与派工，等待同步后重新核对");
                        continue;
                    }
                    WithdrawPurchaseWaiting(state, "本机已收到开轮指令");
                    if (CurrentPurchaseGroup is not { } group)
                    {
                        var expired = reply.Instructions.Any(i => i.Kind == "EndRound" && i.RoundId == context.RoundId
                            && i.Reason is "host_preparation_timeout" or "holders_preparation_timeout");
                        var missing = _purchaseBindingKnown != null && _purchaseBindingKnown == PurchaseBindingRevision();
                        if (state.Round == null && !state.ReadFailed && (missing || expired && reply.View?.RoundFor(context.LocalUid) == context.RoundId))
                        {
                            // 本机从未发送就已确认缺项或准备到期。不能让服务端同时等一条启动和一条结束。
                            state.Round = new() { Context = context, Group = "", InstructionId = instruction.Id,
                                TerminalKind = "groupNotStarted", EndRequested = expired,
                                TerminalReason = missing ? "当前绑定中没有原生狗粮团购任务" : "主号准备已结束，当前配置组未启动" };
                            state.MarkHandled(instruction.Id);
                            AddLog("[狗粮团购] " + state.Round.TerminalReason);
                        }
                        else ObservePurchaseError("本机团购绑定暂不可读，重新取得配置目录后继续");
                        continue;
                    }
                    state.Policy ??= SnapshotOnlineHoeingPolicy();
                    state.Round ??= new() { Context = context, Group = group, InstructionId = instruction.Id,
                        DispatchTimestamp = reply.ServerTimeUtc.HasValue ? PurchaseResetTimestamp(instruction.RequestedAtUtc) : null,
                        ManualTakeover = instruction.Manual,
                        Snapshot = reply.Rounds.FirstOrDefault(r => r.RoundId == context.RoundId)?.Snapshot ?? new(false, []),
                        SnapshotAtUtc = DateTime.UtcNow };
                    state.MarkHandled(instruction.Id); // 已保存本机本轮执行请求，实际终态另报
                    AddLog("[狗粮团购] 本轮任务已受理，主号 " + context.HostUid);
                    break;
                case "PrioritizeRound":
                    if (state.Round is { IsHolder: false, EndRequested: false } current && current.Context.RoundId == instruction.RoundId)
                        current.ManualTakeover = true;
                    else if (state.Round == null && reply.View?.RoundFor(_config!.PlayerUid) == instruction.RoundId) continue;
                    state.MarkHandled(instruction.Id);
                    break;
                case "EndRound":
                    if (instruction.Reason == "manual_stop") break; // 只有停止预处理可确认它。
                    if (state.Round is { } ending && ending.Context.RoundId == instruction.RoundId
                        && (instruction.SupersededStartInstructionId == null || instruction.SupersededStartInstructionId == ending.InstructionId))
                    {
                        ending.EndRequested = true;
                        if (instruction.Reason is "host_preparation_timeout" or "holders_preparation_timeout"
                            && !ending.ConfigStarted && !ending.NativeStarted)
                            ending.StopRequested = true;
                    }
                    else if (reply.Instructions.Any(start => start.Kind == "StartRound" && start.RoundId == instruction.RoundId
                        && !state.IsHandled(start.Id))) continue;
                    state.MarkHandled(instruction.Id);
                    break;
                case "WaitingTask":
                    if (!startInReply && !completionInReply && state.Round == null && state.Completion == null
                        && reply.View?.Ended != true && reply.View?.Members.FirstOrDefault(m => m.Uid == _config?.PlayerUid)
                            is not ({ Participating: false } or { State: "Cancelled" or "NotExecuted" or "Succeeded" or "SkippedWholesaleB" or "Failed" or "Partial" }))
                    {
                        if (state.Waiting?.Id != instruction.Id)
                        {
                            WithdrawPurchaseWaiting(state, "已有更新的等待派工");
                            AddLog($"[狗粮团购] 收到等待派工 {instruction.Id}，轮次={instruction.RoundId}");
                        }
                        state.Waiting = instruction;
                    }
                    else state.MarkHandled(instruction.Id);
                    break;
                case "CompletionAction":
                    if (instruction.OnlineGeneration is > 0 && instruction.OnlineGeneration != state.LastGeneration
                        && state.OnlineGeneration == state.LastGeneration && state.RegistrationPending
                        && state.Completion?.Id != instruction.Id)
                    {
                        // 新上线先于上批未领取的个人后继。仅确认旧指令让位，不能用新代次执行旧切房。
                        state.MarkHandled(instruction.Id);
                        AddLog("[狗粮团购] 上一批尚未启动的收尾已让位，继续本次报名");
                        break;
                    }
                    WithdrawPurchaseWaiting(state, "已收到个人收尾指令");
                    state.Policy ??= SnapshotOnlineHoeingPolicy();
                    state.Completion = instruction;
                    break;
                case "BatchCompleted":
                    // 批次展示事件不再次启动个人后动作，占位小号由 CompletionAction 单独触发。
                    state.MarkHandled(instruction.Id);
                    break;
            }
        }
        SavePurchaseState(state);
    }

    private async Task RestorePurchaseLocalOwnershipAsync(ArtifactsPurchaseLocalState state)
    {
        if (!state.SendGateClosed || state.GateAttached || state.Ticket is not { } ticket || state.Epoch is not { } epoch
            || !CoordinatedBatchLoop.SameEpoch(epoch, GetBoundTaskCenterClient()?.ServerEpoch) || _commandExecutor is not { } executor) return;
        if (!state.TakeoverReleased) executor.RestoreCoordinatedTakeover(ticket, epoch);
        var host = TaskCenterHost;
        await host.CloseOnlineHoeingSendAsync(state.Lifetime.Token, priority: true);
        if (state.ManagedRunId is { } runId)
        {
            try
            {
                if (await host.RestoreArtifactsPurchasePlanAsync(state.TakeoverGeneration, runId, ticket, epoch,
                        state.Policy ?? SnapshotOnlineHoeingPolicy(), state.SuspendedRawData) == null)
                    ObservePurchaseError("原计划交接记录暂未恢复，将沿原作业继续团购");
            }
            catch (Exception ex) { ObservePurchaseError("原计划交接暂未恢复：" + ex.Message); }
        }
        state.GateAttached = true;
    }

    internal bool HasActivePurchaseRound => _purchaseState is { Revoked: false, Round.TerminalKind: null } state
        && state.Identity == PurchaseIdentity();

    internal async Task MinimizeForPurchaseRoundAsync(ArtifactsPurchaseLocalRound round, CancellationToken ct)
    {
        // 仅在本轮首次提交前让出窗口。回执核对或补发时，保留用户手动还原的窗口。
        if (round.EverSubmitted || System.Windows.Application.Current is not { } app) return;
        await app.Dispatcher.InvokeAsync(() =>
        {
            bool Current() => IsExecutorMode && !_disposing && !ct.IsCancellationRequested
                && ReferenceEquals(_purchaseState?.Round, round) && HasActivePurchaseRound
                && !round.EndRequested && !round.StopRequested && !RoomSwitchHasPendingRequest
                && Volatile.Read(ref _ordinaryStopInProgress) == 0;
            if (!Current() || app.MainWindow is not Views.MainWindow { IsVisible: true } window
                || !ReferenceEquals(window.ViewModel, this) || window.WindowState == System.Windows.WindowState.Minimized) return;
            if (PurchaseForegroundHandoff.IsForeground(window))
            {
                // 先授权再派工，不能先把前台让给桌面。只认本轮绑定的进程和本机窗口。
                if (round.Epoch is not { } epoch || !CoordinatedBatchLoop.SameEpoch(epoch, GetBoundTaskCenterClient()?.ServerEpoch)) return;
                PurchaseForegroundHandoff.Grant(window, epoch.ProcessId, AddLog);
                ObserveOnlineTask(PurchaseForegroundHandoff.MinimizeOnceGameActiveAsync(window,
                    () => Current() && ReferenceEquals(app.MainWindow, window)
                        && CoordinatedBatchLoop.SameEpoch(epoch, GetBoundTaskCenterClient()?.ServerEpoch),
                    PurchaseForegroundHandoff.IsLocalGame, AddLog, ct), "团购窗口交接");
                return;
            }
            window.WindowState = System.Windows.WindowState.Minimized;
            AddLog("[狗粮团购] 本轮启动前已最小化助手主窗口");
        }, System.Windows.Threading.DispatcherPriority.Normal, ct);
    }

    private async Task AdvancePurchaseRoundAsync(ArtifactsPurchaseLocalState state)
    {
        if (state.Round is not { TerminalKind: null } round || state.Revoked || state.Identity != PurchaseIdentity()) return;
        if (round.StopRequested || round.JobId != null && CoordinatedBatchLoop.SameEpoch(round.Epoch, GetBoundTaskCenterClient()?.ServerEpoch)) return;
        if (round.PausedBeforeStart && !round.EndRequested && !round.ShouldReleaseBeforeStart) return;
        if (round.ShouldReleaseBeforeStart || round is { IsHolder: true, RecoveryAttempt: > 0, Submitted: false }
            && round.Snapshot.Members.Any(m => m.Uid == round.Context.LocalUid && (m.ReleaseRequested || m.Released || m.RegionInvalid)))
        {
            // 从未启动与中断后尚未补发不同：后者仍需原轮真实退队证据。
            round.TerminalKind = round.HasProvenNeverStarted ? "groupNotStarted" : "groupFailed";
            round.TerminalReason = round.HasProvenNeverStarted ? "原轮已要求释放，本机未启动本轮占位"
                : "游戏中断后原轮已要求释放，继续核实退队";
            SavePurchaseState(state);
            return;
        }
        if (round.EndRequested && !round.Submitted && !round.EverSubmitted)
        {
            round.TerminalKind = "groupFailed";
            round.TerminalReason = "集合等待结束，本机配置组尚未启动";
            SavePurchaseState(state);
            return;
        }
        // 进程短暂失联不等于任务结束；原进程真实退出后按服务端原路线进度接续。
        if ((round.Epoch ?? state.Epoch) is { } previous && CommandExecutor.ProbeOriginalBgiProcess(previous) == false)
        {
            if (state.Ticket != null && _commandExecutor is { } old)
                await old.AbandonExitedCoordinatedOwnershipAsync(state.Ticket, previous, CancellationToken.None);
            if (state.ManagedRunId is { } oldRun && state.SendGateClosed)
            {
                try { await TaskCenterHost.SettleFailedOnlineHoeingAsync(state.TakeoverGeneration, oldRun, true,
                    "原BGI进程已退出，团购继续剩余阶段", state.Ticket, state.SuspendedRawData); }
                catch (Exception ex) { ObservePurchaseError("原计划记录待核对：" + ex.Message); }
            }
            state.Ticket = null;
            state.Epoch = null;
            state.ManagedRunId = null;
            state.TakeoverReady = state.TakeoverPrepared = false;
            state.StopVersion = null;
            round.PreviousProcessMayHaveStarted |= round.Submitted || round.EverSubmitted || round.ConfigStarted || round.NativeStarted;
            round.Epoch = null;
            round.JobId = null;
            round.Submitted = false;
            round.AcknowledgedSequence = 0;
            round.NativeTerminal = null;
            if (round.EndRequested)
            {
                round.TerminalKind = "groupFailed";
                round.TerminalReason = "原 BGI 已退出，已结束的轮次不再启动旧配置组";
            }
            SavePurchaseState(state);
            if (round.TerminalKind != null) return;
        }
        using var coldStart = new PurchaseColdStartGate(round, static () => StartupFlowRunner.IsGameRunning(strict: true, includeCloud: true));
        bool CanStart()
        {
            if (_disposing || state.Revoked || state.ManualWorkPending || round.TerminalKind != null || round.StopRequested
                || state.Lifetime.IsCancellationRequested || state.Identity != PurchaseIdentity()
                || RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0) return false;
            if (!round.IsHolder) return true;
            if (coldStart.TryEnter()) return true;
            ObservePurchaseError("等待同机其他占位小号启动游戏（间隔 60 秒），下次同步继续检查");
            return false;
        }

        // 未轮到时退出本次同步，不占用同步锁等倒计时。已提交的作业优先按原键核对。
        if (!round.Submitted && !CanStart()) return;
        if (await EnsureTaskCenterExecutionReadyAsync(state.Lifetime.Token) is { } unavailable)
        { ObservePurchaseError(unavailable); return; }
        if (_disposing || state.Revoked || state.Identity != PurchaseIdentity() || Volatile.Read(ref _ordinaryStopInProgress) != 0) return;
        var ext = GetBoundTaskCenterClient();
        if (ext?.ServerEpoch is not { } epoch || _commandExecutor is not { } executor) return;
        if (round.Epoch != null && !CoordinatedBatchLoop.SameEpoch(round.Epoch, epoch)) return;
        if (!state.TakeoverReady)
        {
            if (!state.TakeoverPrepared && !state.Revoked)
            {
                await FinishWaitingBeforePurchaseAsync(state, finishing: false, resume: true, state.Lifetime.Token);
                if (state.Revoked || state.Round != round || state.Identity != PurchaseIdentity()) return;
            }
            if (!await TakeOverForPurchaseAsync(state, executor, ext, epoch)) return;
        }
        else if (state.Ticket != null && state.Epoch != null && CoordinatedBatchLoop.SameEpoch(state.Epoch, epoch))
            executor.RestoreCoordinatedTakeover(state.Ticket, epoch);
        else return;
        if (state.Revoked || state.Identity != PurchaseIdentity() || Volatile.Read(ref _ordinaryStopInProgress) != 0) return;
        if (state.StopVersion != null && !await ObservePurchaseTakeoverFenceAsync(state, ext, epoch)) return;
        round.Epoch ??= epoch;
        if (round.Submitted)
        {
            var original = await ext.QueryTaskQueueStatusByKeyAsync(round.Key);
            if (original is null) return;
            if (original.Status != "not_found") { round.JobId = original.TaskHandle; SavePurchaseState(state); return; }
            if (round.EndRequested && !round.NativeStarted)
            {
                if (!await ext.WithdrawUnacceptedPurchaseAsync(round.Key, epoch, state.Lifetime.Token)) return;
                round.Submitted = false;
                round.TerminalKind = "groupFailed";
                round.TerminalReason = "本轮集合已结束，原进程已撤回尚未入队的启动";
                SavePurchaseState(state);
                return;
            }
        }
        // 原请求确认未入队后的补发、准备期间游戏退出，也要经过同一检查。
        if (!CanStart()) return;
        await MinimizeForPurchaseRoundAsync(round, state.Lifetime.Token);
        if (_disposing || state.Revoked || state.Identity != PurchaseIdentity() || RoomSwitchHasPendingRequest
            || Volatile.Read(ref _ordinaryStopInProgress) != 0) return;
        var previouslySubmitted = round.Submitted;
        var previouslyEverSubmitted = round.EverSubmitted;
        try
        {
            var result = await ext.SubmitTaskStartAsync(round.Group, null, 0, 0,
                cancellationToken: state.Lifetime.Token,
                idempotencyKey: round.Key, bgiEpoch: new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                retainUntilAcknowledged: true, expectedStopVersion: state.StopVersion, artifactsGroupPurchasing: round.Context,
                beforeWriteToken: state.Lifetime.Token, onWriting: () =>
                {
                    round.Submitted = round.EverSubmitted = true;
                    SavePurchaseState(state);
                });
            if (!result.ServerRejectedBeforeAcceptance && result.ErrorCode is not ("manual_stop_fence" or "manual_stop_cooldown"))
                ObserveOnlineTask(coldStart.HoldForLaunchAsync(state.Lifetime.Token), "团购小号游戏启动间隔");
            if (result.Success && result.TaskHandle is { Length: > 0 } handle) round.JobId = handle;
            else
            {
                if (result.ServerRejectedBeforeAcceptance)
                {
                    round.Submitted = previouslySubmitted;
                    round.EverSubmitted = previouslyEverSubmitted;
                }
                if (result.ErrorCode is "manual_stop_fence" or "reset_superseded")
                    await ObservePurchaseTakeoverFenceAsync(state, ext, epoch);
                else if (result.ErrorCode == "purchase_withdrawn" && result.ServerRejectedBeforeAcceptance)
                    RevokePurchaseState(state);
                else if (result.ErrorCode == "manual_stop_cooldown") ObservePurchaseError("BGI 手动停止冷却中，保留本轮派工继续核对");
                else if (result.ServerRejectedBeforeAcceptance && !previouslySubmitted
                    && ArtifactsPurchaseLocalState.ClassifyRejection(result.ErrorCode) == PurchaseLaunchResult.Retry)
                    ObservePurchaseError("当前团购尚未入队，保留本轮重试：" + (result.ErrorMessage ?? result.ErrorCode));
                else if (result.ServerRejectedBeforeAcceptance && !previouslySubmitted)
                {
                    round.TerminalKind = "groupFailed";
                    round.TerminalReason = result.ErrorMessage ?? result.ErrorCode;
                }
                else ObservePurchaseError("原作业请求等待受理核对：" + (result.ErrorMessage ?? result.ErrorCode));
            }
        }
        catch (BgiStateContinuationStoppedException) { await ObservePurchaseTakeoverFenceAsync(state, ext, epoch); }
        catch (BgiNotSentException ex)
        {
            round.Submitted = previouslySubmitted;
            round.EverSubmitted = previouslyEverSubmitted;
            ObservePurchaseError("本次发送未写入，将核对原请求：" + ex.Message);
        }
        catch (Exception)
        {
            // 回执丢失时游戏仍可能启动，原键核对照常进行。
            ObserveOnlineTask(coldStart.HoldForLaunchAsync(state.Lifetime.Token), "团购小号游戏启动间隔");
            throw;
        }
        SavePurchaseState(state);
    }

    private async Task<bool> TakeOverForPurchaseAsync(ArtifactsPurchaseLocalState state, CommandExecutor executor, BgiExternalClient ext, BgiEpoch epoch)
    {
        if (!PurchaseTakeoverEpochCurrent(state.Epoch, epoch, ext.ServerEpoch)) return false;
        if (executor.TakeoverTicketSnapshot is { } existing && existing != state.Ticket
            && !await executor.ConfirmTakeoverRevokedAndClearAsync(existing, epoch, ownedExecutionExited: false, state.Lifetime.Token))
        {
            if (!await ObservePurchaseTakeoverFenceAsync(state, ext, epoch)) return false;
            state.Epoch = epoch;
            SavePurchaseState(state);
            ObservePurchaseError("本轮尚未启动，正在等待原任务释放执行权");
            var mayStop = state.Round is { ManualTakeover: true, EndRequested: false } && !state.Revoked;
            await executor.YieldFixedKeyTaskForPurchaseAsync(existing, epoch, state.Lifetime.Token, allowStop: mayStop);
            return false;
        }
        if (state.Ticket != null && state.Epoch != null && CoordinatedBatchLoop.SameEpoch(state.Epoch, epoch))
            executor.RestoreCoordinatedTakeover(state.Ticket, epoch);
        var host = TaskCenterHost;
        if (!state.GateAttached)
        {
            if (!state.SendGateClosed) await host.RecoverOnlineHandoffsBeforeStartAsync();
            await host.CloseOnlineHoeingSendAsync(state.Lifetime.Token, priority: true);
            state.SendGateClosed = state.GateAttached = true;
            SavePurchaseState(state);
        }
        if (state.Revoked) return false;
        var boundary = await executor.CaptureExecutionBoundarySnapshotAsync();
        if (!boundary.Known || boundary.SlotOccupied && boundary.Active == null || boundary.AutoHoeingMultiplayer == true
            || boundary.ProcessId != epoch.ProcessId || boundary.StartTicksUtc != epoch.StartTicksUtc
            || !PurchaseTakeoverEpochCurrent(state.Epoch, epoch, ext.ServerEpoch)) return false;
        if (!state.TakeoverPrepared)
        {
            state.TakeoverGeneration = state.LastGeneration;
            if (!await ObservePurchaseTakeoverFenceAsync(state, ext, epoch)) return false;
            state.Epoch = epoch;
            // 与原联机接管一样，计划节点由任务中心保存游标并在原结束入口恢复。
            var prepared = host.PrepareArtifactsPurchase(state.TakeoverGeneration, boundary,
                state.Policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "workflow" } completion ? completion.SpecifiedWorkflowId : null,
                boundary.PlanCheckpointPhase);
            if (!prepared.Ready) { ObservePurchaseError(prepared.Reason ?? "等待原计划让位"); return false; }
            state.ManagedRunId = prepared.ManagedRunId;
            state.TakeoverPrepared = true;
            SavePurchaseState(state);
        }
        var expectedRound = state.Round;
        var result = await executor.ExecuteSuspendAsync("狗粮团购", boundary, retainUntilAcknowledged: true,
            expectedStopVersion: state.StopVersion, beforePurchaseSuspend: ticket =>
            {
                if (expectedRound == null || state.Round != expectedRound || state.Revoked || state.ManualWorkPending
                    || state.Identity != PurchaseIdentity() || state.Lifetime.IsCancellationRequested
                    || expectedRound.StopRequested || !CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch)) return false;
                // BGI 收到请求后就可能长期保留接管。必须在第一次发送前记下原票，而不是等响应。
                state.Ticket = ticket;
                SavePurchaseState(state);
                return true;
            });
        if (!PurchaseTakeoverEpochCurrent(state.Epoch, epoch, ext.ServerEpoch)
            || result.ErrorCode == "stale_epoch" || CommandExecutor.ProbeOriginalBgiProcess(epoch) == false) return false;
        state.Ticket = executor.TakeoverTicketSnapshot;
        if (result.RawData != null) state.SuspendedRawData = result.RawData;
        SavePurchaseState(state);
        if (PurchaseTakeoverNeedsStopRecheck(result.ErrorCode))
        {
            await ObservePurchaseTakeoverFenceAsync(state, ext, epoch);
            return false;
        }
        if (result.ErrorCode == "manual_stop_cooldown")
        {
            // 冷却拒绝的新票据没有接管副作用，不持任务中心发送门等冷却；下次仍核对原停止版本。
            if (state.Ticket == null) await ReleasePurchaseTakeoverAsync(state, resume: false, preserveStopVersion: true);
            ObservePurchaseError("BGI 手动停止冷却中，保留本轮派工和原停止版本");
            return false;
        }
        if (result.Status != "success")
        {
            if (state.Ticket == null && result.ErrorCode is ("not_current" or "execution_identity_unavailable"))
            {
                host.RefreshUnacceptedOnlineHoeingPreparation(state.TakeoverGeneration);
                state.TakeoverPrepared = false;
            }
            ObservePurchaseError(result.Message ?? "原任务让位未确认");
            return false;
        }
        if (!await executor.WaitTaskSlotSettledAsync("[狗粮团购]", AddLog, boundary.Active)) return false;
        if (state.ManagedRunId != null && !host.ConfirmOnlineHoeingSuspend(state.TakeoverGeneration, state.Ticket, result.RawData))
            ObservePurchaseError("原计划接管记录尚未确认，沿原票据继续核对");
        state.TakeoverReady = state.Ticket != null;
        SavePurchaseState(state);
        return !state.Revoked && state.TakeoverReady;
    }

    internal static bool PurchaseTakeoverEpochCurrent(BgiEpoch? recorded, BgiEpoch expected, BgiEpoch? actual)
        => (recorded == null || CoordinatedBatchLoop.SameEpoch(recorded, expected))
            && CoordinatedBatchLoop.SameEpoch(expected, actual);

    internal static bool PurchaseIntentSurvivesStop(long? intentTimestamp, long? recordedStop, ManualStopFence fence)
        => (recordedStop == null || recordedStop == fence.Version)
            && (fence.PurchaseStopTimestamp is not { } stopped
                || (intentTimestamp is { } intended ? intended > stopped : recordedStop.HasValue || fence.Version == 0));

    internal static bool PurchaseStopHistoryPending(ArtifactsPurchaseLocalState state, ManualStopFence fence)
        => (WorkflowStopAuthority.Epoch(state.Epoch ?? state.Round?.Epoch) != fence.Epoch || state.StopVersion == null)
            && fence.LastManualStopTimestamp == null
            && (!fence.PreviousStopHistoryKnown
                || state.OnlineIntentTimestamp == null && state.Round?.DispatchTimestamp == null && fence.PreviousPurchaseStopTimestamp != null);

    internal static bool PurchaseRegistrationSurvivesStop(ArtifactsPurchaseLocalState state, ManualStopFence fence, bool standby = true)
    {
        if (state.Revoked) return false;
        // StopVersion 只属于取得它的 BGI 进程；其他进程的版本数字不是一次新的人工停止。
        var recorded = WorkflowStopAuthority.Epoch(state.Epoch ?? state.Round?.Epoch) == fence.Epoch ? state.StopVersion : null;
        if (recorded != null) return recorded == fence.Version;
        if (fence.PurchaseStopTimestamp is { } prior && prior == state.NonMatchingBgiStopTimestamp) return true;
        if (state.AutomaticHolderGeneration == state.LastGeneration && state.LastGeneration > 0
            && state.Completion == null && state.Waiting == null)
        {
            // 固定小号自动待命并没有占用 BGI。它等待的是服务端以后实际分派的轮次，
            // 停止此之前运行的其他脚本不是对尚不存在的占位派工的撤回。
            // 助手/服务端明确撤回待命仍按 StopPurchase / Revoked 处理。
            if (standby && state.Round == null && state.Ticket == null && !state.SendGateClosed) return true;
            if (state.Round is { IsHolder: true } holder && holder.DispatchTimestamp is { } dispatched)
                return PurchaseIntentSurvivesStop(dispatched, recorded, fence);
            // 旧服务端未提供实际派工时刻时，不能证明历史停止发生在派工之前；保留原停止判定。
        }
        return PurchaseIntentSurvivesStop(state.OnlineIntentTimestamp, recorded, fence);
    }

    private static DateTimeOffset? PurchaseObservedStopUtc(ManualStopFence fence)
        => fence.PurchaseStopTimestamp is { } stopped && stopped > 0 && stopped <= System.Diagnostics.Stopwatch.GetTimestamp()
            ? DateTimeOffset.UtcNow - System.Diagnostics.Stopwatch.GetElapsedTime(stopped) : null;

    private void RevokeForPurchaseStop(ArtifactsPurchaseLocalState state, ManualStopFence fence)
    {
        if (PurchaseObservedStopUtc(fence) is { } stopped) state.RememberLocalStop(stopped);
        RevokePurchaseState(state);
        ObservePurchaseError("BGI 已停止当前团购请求，等待新的明确上线");
    }

    private async Task<bool> ObservePurchaseTakeoverFenceAsync(ArtifactsPurchaseLocalState state, BgiExternalClient ext, BgiEpoch epoch)
    {
        var fence = await ext.ReadStateContinuationStopFenceAsync(epoch, state.Lifetime.Token);
        if (fence == null || state.Revoked || state.Identity != PurchaseIdentity()
            || !PurchaseTakeoverEpochCurrent(state.Epoch, epoch, ext.ServerEpoch)) return false;
        if (PurchaseStopHistoryPending(state, fence))
        {
            ObservePurchaseError("原停止历史暂不可读，保留团购派工等待核对");
            return false;
        }
        if (!PurchaseRegistrationSurvivesStop(state, fence))
        {
            RevokeForPurchaseStop(state, fence);
            return false;
        }
        if (state.AutomaticHolderGeneration == state.LastGeneration && state.Round is { IsHolder: true }
            && fence.PurchaseStopTimestamp is { } prior && !PurchaseIntentSurvivesStop(state.OnlineIntentTimestamp, null, fence))
            state.NonMatchingBgiStopTimestamp = prior;
        state.StopVersion = fence.Version;
        return true;
    }

    internal static bool PurchaseTakeoverNeedsStopRecheck(string? errorCode)
        => errorCode is "manual_stop_fence" or "reset_superseded"; // 必须另行核对当前 epoch 的停止事实。

    private async Task StartPurchaseWaitingAsync(ArtifactsPurchaseLocalState state)
    {
        if (state.Waiting is not { } instruction || state.Revoked || _commandExecutor is not { } executor) return;
        if (state.WaitingLaunch is { } launch)
        {
            if (!launch.IsCompleted) return;
            if ((!launch.IsCompletedSuccessfully || launch.Result == PurchaseLaunchResult.Unconfirmed)
                && await ReadPurchaseActionAuthorityAsync(state, instruction) == null) return;
            var result = await ResolvePurchaseLaunchAsync(launch, instruction.Id, state.Lifetime.Token);
            if (result == PurchaseLaunchResult.Unconfirmed || state.Revoked || state.Waiting != instruction
                || state.WaitingLaunch != launch) return;
            state.WaitingLaunch = null;
            state.WaitingCancellation?.Dispose();
            state.WaitingCancellation = null;
            if (result == PurchaseLaunchResult.Revoked) { RevokePurchaseState(state); return; }
            if (result == PurchaseLaunchResult.Failed) return; // 绑定更新前不重复申请，也不提前确认这次派工。
            state.WaitingBindingAttempted = null;
            if (result == PurchaseLaunchResult.Retry) return;
            state.Waiting = null;
            state.MarkHandled(instruction.Id);
            SavePurchaseState(state);
            return;
        }
        // 旧配置用 null 表示未绑定。保留派工，轮到主号前仍可同步到新保存的等待配置。
        if (_config?.ActiveRoomProfile?.ArtifactsPurchaseWaitingTask is not { } policy)
        { ObservePurchaseError($"等待派工 {instruction.Id} 尚未绑定任务，保存绑定后继续"); return; }
        if (policy.Policy != TaskConflictPolicy.RunSpecified)
        { WithdrawPurchaseWaiting(state, "等待任务已关闭"); SavePurchaseState(state); return; }
        var binding = JsonSerializer.Serialize(policy);
        var peer = GetBoundTaskCenterClient();
        if (binding == state.WaitingBindingAttempted && (peer == null || CoordinatedBatchLoop.SameEpoch(state.Epoch, peer.ServerEpoch))) return;
        if (peer == null)
        {
            // 冷启动可能等待数分钟。不能占住同步门，也不能在等待结束后沿用数分钟前的轮候资格。
            var preparation = CancellationTokenSource.CreateLinkedTokenSource(state.Lifetime.Token);
            state.WaitingCancellation = preparation;
            state.WaitingLaunch = PrepareWaitingAsync(preparation.Token);
            ObserveOnlineTask(state.WaitingLaunch, "准备团购等待任务");
            return;
        }
        if (await ReadPurchaseActionAuthorityAsync(state, instruction) is not { } authority) return;
        var boundary = await executor.CaptureExecutionBoundarySnapshotAsync();
        if (state.Revoked || state.Waiting != instruction || state.Identity != PurchaseIdentity()
            || binding != JsonSerializer.Serialize(_config?.ActiveRoomProfile?.ArtifactsPurchaseWaitingTask)) return;
        if (!boundary.Known || authority.Epoch != $"{boundary.ProcessId}:{boundary.StartTicksUtc}")
        { ObservePurchaseError($"等待派工 {instruction.Id} 执行槽暂不可核对（state_unavailable）"); return; }
        // 计划表等待期间可以释放物理执行槽，真正占用仍由统一准入复核。
        if (boundary.SlotOccupied || boundary.Active != null)
        { ObservePurchaseError($"等待派工 {instruction.Id} 本机任务仍在执行（execution_occupied），空闲后再核对"); return; }
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(state.Lifetime.Token);
        state.WaitingCancellation = lifetime;
        state.WaitingBindingAttempted = binding;
        state.LastWaitingActionId = instruction.Id;
        state.WaitingWorkflow = policy.SpecifiedTaskType == "workflow" ? instruction.Id : null;
        state.LastWaitingActionGeneration = state.LastGeneration;
        SavePurchaseState(state);
        state.WaitingLaunch = StartPurchaseSpecifiedAsync(policy.PostSwitchTask(), authority, lifetime.Token, waiting: true);
        ObserveOnlineTask(state.WaitingLaunch, "启动团购等待任务");

        async Task<PurchaseLaunchResult> PrepareWaitingAsync(CancellationToken token)
        {
            string? unavailable;
            try { unavailable = await EnsureTaskCenterExecutionReadyAsync(token); }
            catch (Exception ex) when (!token.IsCancellationRequested) { unavailable = ex.Message; }
            if (unavailable != null) ObservePurchaseError($"等待派工 {instruction.Id} 环境暂不可用（state_unavailable）{unavailable}");
            return PurchaseLaunchResult.Retry;
        }
    }

    private async Task<WorkflowStopAuthorityRecord?> ReadPurchaseActionAuthorityAsync(
        ArtifactsPurchaseLocalState state, PurchaseInstruction instruction)
    {
        var intended = state.OnlineIntentTimestamp;
        bool Current() => !state.Revoked && state.Identity == PurchaseIdentity() && state.OnlineIntentTimestamp == intended
            && (state.Waiting == instruction || state.Completion == instruction);
        if (!Current() || GetBoundTaskCenterClient() is not { ServerEpoch: { } live } peer) return null;
        var replaced = state.Epoch != null && !CoordinatedBatchLoop.SameEpoch(state.Epoch, live);
        if (replaced && CommandExecutor.ProbeOriginalBgiProcess(state.Epoch!) != false) return null;
        var fence = await peer.ReadStateContinuationStopFenceAsync(live, state.Lifetime.Token);
        if (fence == null || !Current() || !CoordinatedBatchLoop.SameEpoch(live, peer.ServerEpoch)) return null;
        var recorded = replaced ? null : state.StopVersion;
        if (PurchaseStopHistoryPending(state, fence)) return null;
        if (!PurchaseRegistrationSurvivesStop(state, fence, standby: false)
            || intended == null && recorded == null && fence.PurchaseStopTimestamp != null
                && state.NonMatchingBgiStopTimestamp != fence.PurchaseStopTimestamp)
        {
            RevokeForPurchaseStop(state, fence);
            ObservePurchaseError("团购等待或收尾已被 BGI 人工停止撤回，等待新的上线请求");
            return null;
        }
        // 旧票据仍按原进程结清。换进程只刷新围栏，未决发送必须沿原身份核对。
        if (replaced && (!await ReleasePurchaseTakeoverAsync(state, resume: false) || !Current())) return null;
        state.Epoch = live;
        state.StopVersion = fence.Version;
        SavePurchaseState(state);
        // 旧记录缺少单调时间时只沿已确认的停止版本接续，不能用“现在”覆盖后续停止证据。
        return new(fence.Epoch, fence.Version, instruction.Id, intended ?? 1L, fence.Frequency);
    }

    private async Task<PurchaseLaunchResult> ResolvePurchaseLaunchAsync(Task<PurchaseLaunchResult> launch,
        string instructionId, CancellationToken ct)
    {
        if (launch.IsCompletedSuccessfully && launch.Result != PurchaseLaunchResult.Unconfirmed) return launch.Result;
        // 只查原准入，不因回执丢失再触发一次启动。按键命中的作业也可能是入队前拒绝。
        if (GetBoundTaskCenterClient() == null) return PurchaseLaunchResult.Unconfirmed;
        return await TaskCenterHost.ReconcilePurchaseActionAsync("purchase-action/" + instructionId, ct);
    }

    private async Task<PurchaseLaunchResult> StartPurchaseSpecifiedAsync(TaskConflictPolicySettings policy,
        WorkflowStopAuthorityRecord authority, CancellationToken ct, bool waiting = false)
    {
        ct.ThrowIfCancellationRequested();
        var action = $"{(waiting ? "等待任务" : "个人收尾")} {authority.IntentId} {policy.SpecifiedTaskType}「{policy.SpecifiedTaskName}」";
        TaskCenterHost host;
        try
        {
            if (await EnsureTaskCenterExecutionReadyAsync(ct) is { } unavailable)
            { ObservePurchaseError($"{action} 环境未就绪（state_unavailable）{unavailable}"); return PurchaseLaunchResult.Retry; }
            host = TaskCenterHost;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { ObservePurchaseError($"{action} 准备失败，未发送（state_unavailable）{ex.Message}"); return PurchaseLaunchResult.Retry; }
        ct.ThrowIfCancellationRequested();
        if (waiting && host.NeedsPriorPurchaseBindingCheck("purchase-action/" + authority.IntentId,
                policy.SpecifiedTaskType == "workflow" ? policy.SpecifiedWorkflowId : null))
        {
            ObservePurchaseError($"{action} 正在核对原绑定的启动结果，不重复提交");
            return PurchaseLaunchResult.Unconfirmed;
        }
        if (policy.SpecifiedTaskType == "workflow")
        {
            var result = await host.StartPurchaseWorkflowAsync(policy, authority, ct);
            if (result.Ok) AddLog($"[狗粮团购] {action} 计划表已受理，{result.Message}");
            else ObservePurchaseError($"{action} {(result.PurchaseRetry ? "保留原请求核对" : waiting ? "未受理，更新等待绑定后再核对" : "未受理")}，{result.Message}");
            return result.Ok ? PurchaseLaunchResult.Accepted
                : result.PurchaseRetry ? PurchaseLaunchResult.Retry : PurchaseLaunchResult.Failed;
        }
        if (_commandExecutor is not { } executor || WorkflowStopAuthority.Epoch(GetBoundTaskCenterClient()?.ServerEpoch) != authority.Epoch)
        { ObservePurchaseError($"{action} 执行端已变化，未发送（stale_epoch）"); return PurchaseLaunchResult.Retry; }
        var accepted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 直接收尾与等待任务都在空闲时申请，不能留下需人工确认的抢占请求。
        var execution = executor.StartSpecifiedTaskViaAdmissionAsync(policy, host.AdmitPurchaseWaitingStartAsync,
            cancellationToken: ct, executionAccepted: (receipt, _) => { accepted.TrySetResult(receipt.JobId); return Task.CompletedTask; },
            purchaseAuthority: authority, purchaseWaiting: waiting);
        if (await Task.WhenAny(accepted.Task, execution) == accepted.Task)
        {
            AddLog($"[狗粮团购] {action} 已受理，作业={await accepted.Task}，等待执行结果");
            ObserveOnlineTask(ObserveResultAsync(), "团购指定任务终态观察");
            return PurchaseLaunchResult.Accepted;
        }
        return await ObserveResultAsync();

        async Task<PurchaseLaunchResult> ObserveResultAsync()
        {
            var result = await execution;
            var launch = ClassifyPurchaseLaunch(result);
            var stage = launch switch
            {
                PurchaseLaunchResult.Accepted when result.ExecutionDisposition == ExecutionDisposition.Cancelled => "执行已取消",
                PurchaseLaunchResult.Accepted when result.ExecutionDisposition == ExecutionDisposition.ExecutionFailed => "执行失败",
                PurchaseLaunchResult.Accepted when result.RawTerminal != null && result.ResponsibilityState == ResponsibilityState.Settled => "执行已结束",
                PurchaseLaunchResult.Accepted => "已受理",
                PurchaseLaunchResult.Revoked => "原请求已撤销",
                PurchaseLaunchResult.Retry => "未受理，保留原请求重试",
                PurchaseLaunchResult.Unconfirmed => "结果待核对，不重复提交",
                _ => waiting ? "未受理，更新等待绑定后再核对" : "未受理"
            };
            var details = $"{action} {stage}，作业={result.JobId ?? "无"}，错误码={result.ErrorCode ?? "无"}，执行错误码={result.ExecutionErrorCode ?? "无"}，终态={result.RawTerminal ?? "未确认"}，来源={result.EvidenceSource ?? "未提供"}";
            if (launch == PurchaseLaunchResult.Accepted) AddLog("[狗粮团购] " + details);
            else ObservePurchaseError(details + "。" + result.Message);
            return launch;
        }
    }

    internal static PurchaseLaunchResult ClassifyPurchaseLaunch(CommandResult result) => result switch
    {
        { Status: "success" } => PurchaseLaunchResult.Accepted,
        { IsTerminal: true, JobId.Length: > 0, ExecutionDisposition: ExecutionDisposition.Cancelled or ExecutionDisposition.ExecutionFailed }
            => PurchaseLaunchResult.Accepted, // 执行失败或取消仍证明已交接；入队前拒绝不在此列。
        { ResponsibilityState: ResponsibilityState.Pending } or { JobId.Length: > 0 }
            or { ExecutionDisposition: not ExecutionDisposition.None } => PurchaseLaunchResult.Unconfirmed,
        _ => ArtifactsPurchaseLocalState.ClassifyRejection(result.ErrorCode)
    };

    private async Task<bool> ReleasePurchaseTakeoverAsync(ArtifactsPurchaseLocalState state, bool resume, bool preserveStopVersion = false)
    {
        if (_commandExecutor is not { } executor) return state.Ticket == null && !state.SendGateClosed;
        TaskCenterHost? host = state.SendGateClosed ? TaskCenterHost : null;
        var ticket = state.Ticket;
        if (ticket != null)
        {
            var runId = state.ManagedRunId;
            var original = runId == null ? null : host?.Runs.Load(runId);
            if (original?.StopRequested == true) resume = false;
            if (resume && TaskCenterHost.IsUnsafePurchaseCheckpoint(original?.OnlineHoeingHandoff?.CheckpointPhase))
            {
                // 旧版本可能已经在不可恢复的节点边界挂起；不重放已执行的项目，也不永久持有发送门。
                ObservePurchaseError($"原计划 {runId} 的恢复点 {original!.OnlineHoeingHandoff!.CheckpointPhase} 不可安全继续，结清占用并保留未完成记录");
                resume = false;
            }
            if (!state.TakeoverReleased)
            {
                if (state.Epoch is { } exited && CommandExecutor.ProbeOriginalBgiProcess(exited) == false)
                {
                    if (!await executor.AbandonExitedCoordinatedOwnershipAsync(ticket, exited, CancellationToken.None)) return false;
                    resume = false;
                    state.TakeoverReleased = true;
                    ObservePurchaseError("原 BGI 已退出，旧恢复现场不可直接恢复，继续当前房间结清");
                }
                else
                {
                    if (state.Epoch != null && CoordinatedBatchLoop.SameEpoch(state.Epoch, GetBoundTaskCenterClient()?.ServerEpoch))
                        executor.RestoreCoordinatedTakeover(ticket, state.Epoch);
                    CommandResult result;
                    if (resume && runId != null && host != null && original?.OnlineHoeingHandoff?.Phase != "gap")
                    {
                        var continuation = await host.PreparePlanResumeAsync(runId, ticket);
                        if (continuation is null) return false;
                        result = await executor.ExecutePlanResumeAsync(ticket, continuation, AddLog, state.Lifetime.Token);
                        if (result.Status != "success" || result.JobId == null) return false;
                        state.ResumeJobId = result.JobId;
                    }
                    else
                    {
                        result = await executor.ApplyPolicyTeardownAsync(new() { Policy = resume && runId == null ? TaskConflictPolicy.Resume : TaskConflictPolicy.Stop },
                            "狗粮团购", userCancelled: state.Revoked, AddLog, ticket, cancellationToken: state.Lifetime.Token);
                        if (result.Status != "success")
                        {
                            if (state.Epoch == null || !await executor.ConfirmTakeoverRevokedAndClearAsync(ticket, state.Epoch,
                                    ownedExecutionExited: true, CancellationToken.None)) return false;
                            resume = false;
                        }
                    }
                    state.TakeoverReleased = true;
                }
                // 已受理恢复或实际释放后的原编号要先保存，迟到台账不能再次发送恢复任务。
                SavePurchaseState(state);
            }
            if (runId != null && host != null)
            {
                if (resume)
                {
                    if (state.ResumeJobId is { } job)
                    {
                        if (original?.OnlineHoeingHandoff?.ResumeJobId != job && !host.AcceptPlanResumeJob(runId, ticket, job)) return false;
                    }
                    else if (!await host.FinishOnlineGapAfterReleaseAsync(runId, ticket)) return false;
                }
                else
                {
                    try
                    {
                        if (!await host.SettleFailedOnlineHoeingAsync(state.TakeoverGeneration, runId,
                            true, "团购结清原任务", ticket, state.SuspendedRawData))
                            ObservePurchaseError("原计划的停止记录待核对，当前团购实际执行权已释放");
                    }
                    catch (Exception ex) { ObservePurchaseError("原计划记录待核对：" + ex.Message); }
                }
            }
            state.Ticket = null;
            state.ManagedRunId = null;
            state.ResumeJobId = null;
            state.TakeoverReleased = false;
        }
        if (ticket == null && state.ManagedRunId != null && host != null && state.TakeoverPrepared)
        {
            host.RefreshUnacceptedOnlineHoeingPreparation(state.TakeoverGeneration);
            state.ManagedRunId = null;
        }
        if (host != null)
        {
            await host.OpenOnlineHoeingSendAsync(priorityRecovery: true);
            state.SendGateClosed = state.GateAttached = false;
        }
        state.TakeoverReady = state.TakeoverPrepared = false;
        // 释放接管后，仍待启动的收尾沿用本轮停止版本，期间发生人工停止就撤销原动作。
        if (!preserveStopVersion && state.Completion == null) state.StopVersion = null;
        SavePurchaseState(state);
        return true;
    }

    private async Task ApplyPurchaseCompletionAsync(SignalRClient client, ArtifactsPurchaseLocalState state)
    {
        if (state.Completion is not { } instruction || state.Revoked || state.Identity != PurchaseIdentity()) return;
        var policy = ArtifactsPurchaseLocalState.CompletionPolicy(instruction, state.Policy ?? SnapshotOnlineHoeingPolicy());
        var starting = policy.RoomSwitch != null || policy.Policy == TaskConflictPolicy.RunSpecified && state.CompletionLaunch == null;
        WorkflowStopAuthorityRecord? authority = null;
        if (starting || state.StopVersion != null && (state.Epoch != null || GetBoundTaskCenterClient() != null))
        {
            if (starting && GetBoundTaskCenterClient() == null && await EnsureTaskCenterExecutionReadyAsync(state.Lifetime.Token) is { } unavailable)
            { ObservePurchaseError("团购收尾执行环境未就绪：" + unavailable); return; }
            authority = await ReadPurchaseActionAuthorityAsync(state, instruction);
            if (authority == null) return;
        }
        var resume = policy.Policy == TaskConflictPolicy.Resume && policy.RoomSwitch == null;
        if (state.Ticket == null && state.LastWaitingActionId != null && state.CompletionLaunch == null)
            await FinishWaitingBeforePurchaseAsync(state, finishing: true, resume, state.Lifetime.Token);
        if (!await ReleasePurchaseTakeoverAsync(state, resume)) return;
        if (state.Revoked || state.Completion != instruction || state.Identity != PurchaseIdentity()) return;
        if (policy.RoomSwitch != null && _commandExecutor is { } executor)
        {
            var boundary = await executor.CaptureExecutionBoundarySnapshotAsync();
            // 批发B可能从仍运行的上线前置配置组发来。切房后动作仍走原入口，不打断该前置流程。
            if (!boundary.Known || boundary.SlotOccupied || boundary.Active != null || state.Revoked
                || state.Completion != instruction || state.Identity != PurchaseIdentity()) return;
        }
        var launchFailed = false;
        if (policy.Policy == TaskConflictPolicy.RunSpecified && policy.RoomSwitch == null)
        {
            if (state.CompletionLaunch is not { } launch)
            {
                if (authority == null) return;
                state.LastCompletionActionId = instruction.Id;
                state.LastCompletionActionGeneration = state.LastGeneration;
                SavePurchaseState(state);
                var lifetime = CancellationTokenSource.CreateLinkedTokenSource(state.Lifetime.Token);
                state.CompletionCancellation = lifetime;
                state.CompletionLaunch = StartPurchaseSpecifiedAsync(policy, authority, lifetime.Token);
                ObserveOnlineTask(state.CompletionLaunch, "团购完成后指定任务");
                return;
            }
            if (!launch.IsCompleted) return;
            var result = await ResolvePurchaseLaunchAsync(launch, instruction.Id, state.Lifetime.Token);
            if (result == PurchaseLaunchResult.Unconfirmed || state.Revoked || state.Completion != instruction
                || state.CompletionLaunch != launch) return;
            if (result == PurchaseLaunchResult.Revoked) { RevokePurchaseState(state); return; }
            state.CompletionLaunch = null;
            state.CompletionCancellation?.Dispose();
            state.CompletionCancellation = null;
            if (result == PurchaseLaunchResult.Retry) return;
            launchFailed = result == PurchaseLaunchResult.Failed;
        }
        var generation = state.LastGeneration;
        RoomOrchestrationIntent? switchIntent = null;
        if (policy.RoomSwitch != null)
        {
            if (authority == null || state.Epoch is not { } epoch || WorkflowStopAuthority.Epoch(GetBoundTaskCenterClient()?.ServerEpoch) != authority.Epoch) return;
            state.LastCompletionActionId = instruction.Id;
            state.LastCompletionActionGeneration = generation;
            switchIntent = ReservePurchaseRoomCompletionSwitch(instruction, generation, policy, epoch, authority);
            if (switchIntent == null && ReadRoomOrchestrationExecution(RoomOrchestrationIntentPrefix + "purchase-" + instruction.Id) == null)
            { ObservePurchaseError("完成后切房接续暂未受理，将继续核对"); return; }
        }
        state.OnlineGeneration = 0;
        state.RegistrationPending = false;
        state.CompletionWorkflow = !launchFailed && policy is { Policy: TaskConflictPolicy.RunSpecified, RoomSwitch: null, SpecifiedTaskType: "workflow" }
            ? instruction.Id : null;
        state.WaitingWorkflow = null;
        // 结清指令属于实际旧批次，不由当前房间视图或后来编辑的角色决定。
        state.CompletedBatchId = string.IsNullOrEmpty(instruction.RoundId)
            ? _purchaseView?.BatchId : instruction.RoundId.Split(':')[0];
        _intentLifecycle.RevokeArmedIntent(generation, "团购个人任务已结清");
        state.MarkHandled(instruction.Id);
        state.Completion = null;
        state.Policy = null;
        state.Epoch = null;
        state.StopVersion = null;
        SavePurchaseState(state);
        AddLog(policy.RoomSwitch != null
            ? $"[狗粮团购] 个人轮次已结束，{(switchIntent == null ? "沿用原切房记录" : "已登记切房请求")}，意图={RoomOrchestrationIntentPrefix}purchase-{instruction.Id}，原房={policy.RoomSwitch.SourceRoomCode}，目标房={policy.RoomSwitch.TargetRoomCode}"
            : launchFailed ? $"[狗粮团购] 个人轮次已结束，指定任务「{policy.SpecifiedTaskName}」未受理，指令={instruction.Id}"
            : policy.Policy == TaskConflictPolicy.RunSpecified ? $"[狗粮团购] 个人轮次已结束，指定任务已交接，指令={instruction.Id}"
            : "[狗粮团购] 个人房间任务已结清，完成后动作已按原入口处理：" + policy.PolicyDisplayName);
        if (switchIntent != null)
        {
            // 切房之前尽力确认原房间个人回执；失败不阻断人工可执行的后动作。
            var onlineIntentVersion = Volatile.Read(ref _purchaseOnlineCancellationVersion);
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var last = await ExchangePurchaseAsync(client, state, false, generation, null, false, budget.Token);
                var resetPending = false;
                if (last is { IsPurchaseRoom: true } && PurchaseClientCurrent(client))
                {
                    ApplyPurchaseStopInstructions(state, last.Instructions, ref onlineIntentVersion);
                    resetPending = ObserveAuthorizedPurchaseReset(state, last, onlineIntentVersion);
                }
                if (resetPending || state.PendingActionStops().Contains(instruction.Id, StringComparer.Ordinal))
                {
                    switchIntent.CancellationReason = "原房间已有人工停止或重置，撤销本次团购后继";
                    await switchIntent.Lifetime.CancelAsync();
                    // 交给原编排行为收敛取消，并释放同一预约，不启动切房或后继。
                    ObserveOnlineTask(Task.Run(() => ExecuteRoomOrchestrationAsync(switchIntent)), "结清切房前收到的原团购停止");
                    SavePurchaseState(state);
                    return;
                }
            }
            catch (Exception ex) { ObservePurchaseError("原房间回执待补：" + ex.Message); }
            ObserveOnlineTask(Task.Run(() => ExecuteRoomOrchestrationAsync(switchIntent)), "团购个人完成后切房");
        }
    }

    private RoomOrchestrationIntent? ReservePurchaseRoomCompletionSwitch(PurchaseInstruction instruction, int generation,
        TaskConflictPolicySettings policy, BgiEpoch epoch, WorkflowStopAuthorityRecord authority)
    {
        if (_config is not { } config || GetRoomOrchestrationKey(config.ActiveRoomProfile) is not { } source
            || _commandExecutor is not { } owner || GetAssistantRoomIdentity() is not { } identity) return null;
        var record = new RoomOrchestrationExecutionRecord(source, instruction.RoundId, generation,
            RoomOrchestrationIntentPrefix + "purchase-" + instruction.Id, policy, epoch, authority.Version,
            authority.IntentTimestamp, DateTime.UtcNow.Ticks, CurrentControlContext(), identity)
            { IsArtifactsPurchase = true, PurchaseExcludedStopTimestamp = _purchaseState is { } current
                && current.LastGeneration == generation && current.Identity == PurchaseIdentity() ? current.NonMatchingBgiStopTimestamp : null };
        return ReserveRoomOrchestrationCompletion(config, owner, record);
    }

    private void RevokePurchaseState(ArtifactsPurchaseLocalState state)
    {
        state.Revoked = true;
        state.RegistrationPending = false;
        state.WaitingWorkflow = state.CompletionWorkflow = null;
        state.ClearManualWork();
        state.PendingDirectIntent = null;
        state.OnlineGeneration = 0;
        state.CompletedBatchId = null;
        ObserveOnlineTask(state.Lifetime.CancelAsync(), "撤销团购本机启动");
        WithdrawPurchaseWaiting(state, "原上线请求已撤销");
        if (state.Completion is { } completion) state.MarkHandled(completion.Id);
        state.Completion = null;
        state.CompletionLaunch = null;
        state.CompletionCancellation = null;
        _intentLifecycle.RevokeArmedIntent(state.LastGeneration, "团购上线意图已撤回");
        SavePurchaseState(state);
    }

    private async Task FlushPurchaseHolderReleaseBeforeLeavingAsync(SignalRClient client, CancellationToken ct)
    {
        if (_purchaseState is not { } state || state.Identity != PurchaseIdentity() || !PurchaseClientCurrent(client)
            || state.Round == null && PendingHolderRelease(state, _purchaseView) == null) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        var taken = false;
        try
        {
            taken = await _purchaseGate.WaitAsync(TimeSpan.FromSeconds(1), budget.Token);
            if (!taken || !PurchaseClientCurrent(client)) return;
            // 主号也必须给原房间补交组终态；小号组退出后下一拍才可能具备真实退队证据。
            var hadRound = state.Round?.IsHolder == true;
            await ExchangePurchaseAsync(client, state, false, state.LastGeneration, null, true, budget.Token);
            if (hadRound && state.Round == null && PendingHolderRelease(state, _purchaseView) != null && PurchaseClientCurrent(client))
                await ExchangePurchaseAsync(client, state, false, state.LastGeneration, null, true, budget.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ObservePurchaseError("切房前原占位释放尚未同步确认：" + ex.Message);
        }
        finally { if (taken) _purchaseGate.Release(); }
    }

    private bool HasPurchaseExecutionResponsibility() => _purchaseState is { } state && state.Identity == PurchaseIdentity()
        && (state.Round is { TerminalKind: null } || state.Ticket != null || state.SendGateClosed);

    private async Task CancelPurchaseForNewManualWorkAsync(bool includeWaiting = false, CancellationToken? releaseHolderForSwitch = null)
    {
        var requestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var state = GetPurchaseState(CurrentPurchaseGroup != null || _isArtifactsPurchaseRoom);
        if (state == null || state.Identity != PurchaseIdentity() || !includeWaiting && !HasPurchaseExecutionResponsibility() && state.Completion == null) return;
        // 等候中的旧报名也应让位。没有实际占用时无需等待同步即可执行新命令。
        var (_, version) = CancelArtifactsPurchaseIntent();
        if (releaseHolderForSwitch is { IsCancellationRequested: false } switchToken)
        {
            lock (_purchaseOnlineGate)
                if (version == _purchaseOnlineCancellationVersion)
                    ArmManualPurchaseHolderRelease(state, Guid.NewGuid().ToString("N"), requestedAt, switchToken);
        }
        if (state.Round == null && state.Ticket == null && !state.SendGateClosed) return;
        await _purchaseGate.WaitAsync();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var round = state.Round;
            if (round is { TerminalKind: null })
            {
                if (round.NeedsStopObservation)
                    await FinishRevokedPurchaseAsync(state, budget.Token);
                else if (!round.Submitted || round.Epoch != null && CommandExecutor.ProbeOriginalBgiProcess(round.Epoch) == false)
                { round.Submitted = false; round.TerminalKind = "groupCancelled"; }
                else if (round.Epoch != null && GetBoundTaskCenterClient() is { } peer && CoordinatedBatchLoop.SameEpoch(round.Epoch, peer.ServerEpoch))
                {
                    if (round.JobId == null)
                        round.JobId = (await peer.QueryTaskQueueStatusByKeyAsync(round.Key, budget.Token))?.TaskHandle;
                    if (round.JobId is { } job)
                    {
                        await peer.CancelOwnedTaskAsync(job, round.Epoch, budget.Token);
                        while (!budget.IsCancellationRequested)
                        {
                            if (ArtifactsPurchaseBinding.GroupTerminalKind(await peer.QueryTaskQueueStatusAsync(job, budget.Token)) is { } terminal)
                            { round.TerminalKind = terminal; break; }
                            await Task.Delay(250, budget.Token);
                        }
                    }
                }
                SavePurchaseState(state);
            }
            if (round is null || round.TerminalKind != null) await ReleasePurchaseTakeoverAsync(state, resume: false);
        }
        catch (Exception ex) { ObservePurchaseError("旧团购作业撤回状态待核对：" + ex.Message); }
        finally { _purchaseGate.Release(); }
    }

    private (ArtifactsPurchaseLocalState? State, int Version) CancelArtifactsPurchaseIntent(bool fromReset = false)
        => CancelArtifactsPurchaseIntentAt(DateTimeOffset.UtcNow, fromReset);

    private (ArtifactsPurchaseLocalState? State, int Version) CancelArtifactsPurchaseIntentAt(DateTimeOffset? actualStopTime, bool fromReset = false)
    {
        var state = GetPurchaseState(CurrentPurchaseGroup != null || _isArtifactsPurchaseRoom);
        int version;
        lock (_purchaseOnlineGate)
        {
            if (!fromReset)
            {
                if (state != null)
                {
                    if (actualStopTime is { } stopped) state.RememberLocalStop(stopped);
                    state.RearmHolderAfterReset = false;
                    state.RearmMainAfterReset = false;
                    if (state.ResetRecovery is { } reset) state.MarkHandled(reset.Id);
                    state.ResetRecovery = null;
                    state.ResetWithdrawnGeneration = null;
                    state.HolderResetOnlineGeneration = null;
                    state.HolderReleaseIntentId = null;
                    state.HolderReleaseIntentTimestamp = null;
                }
                _purchaseOnlineCancellationVersion++;
                _purchaseWithdrawalVersion++;
            }
            version = _purchaseOnlineCancellationVersion;
        }
        if (state == null || state.Identity != PurchaseIdentity()) return (null, version);
        if (fromReset && state.Round is { } round) round.StopRequested = true;
        RevokePurchaseState(state);
        if (_signalRClient is { } client) ObserveOnlineTask(PollArtifactsPurchaseRoomAsync(client), "团购人工撤回");
        return (state, version);
    }

    private void QueuePurchaseHolderOnlineAfterReset((ArtifactsPurchaseLocalState? State, int Version) reset)
    {
        lock (_purchaseOnlineGate)
        {
            // 重置期间收到的新停止或清除上线优先，换房后也不能沿用旧房的复位请求。
            if (reset.Version == _purchaseOnlineCancellationVersion && reset.State is { } state
                && ReferenceEquals(_purchaseState, state) && state.Identity == PurchaseIdentity())
            {
                state.RearmMainAfterReset = state.ResetRecovery?.OnlineAfterReset == true;
                if (CurrentPurchaseMainUids().Contains(_config!.PlayerUid, StringComparer.Ordinal))
                {
                    // 勾选重置后上线时，主号在原清理结清后重新登记；未勾选则保留原待命行为。
                    state.ResetBgiGeneration ??= _intentLifecycle.CurrentOnlineGeneration ?? 0;
                    _intentLifecycle.NotePurchaseMainReset(state.LastGeneration);
                    SavePurchaseState(state);
                    return;
                }
                state.HolderReleaseRoundId ??= state.Round?.Context.RoundId ?? _purchaseView?.RoundFor(_config!.PlayerUid);
                state.HolderReleaseStartInstructionId ??= state.Round?.InstructionId
                    ?? _purchaseView?.Members.FirstOrDefault(m => m.Uid == _config!.PlayerUid)?.StartInstructionId;
                state.RearmHolderAfterReset = true;
                SavePurchaseState(state);
            }
        }
    }

    private bool CancelledPurchasePostNeedsAdmissionDrain()
    {
        lock (_roomOrchestrationExecutionGate)
            return _pendingRoomOrchestration is { Lifetime.IsCancellationRequested: true } pending
                && _roomOrchestrationExecutions.GetValueOrDefault(pending.Id) is
                    { IsArtifactsPurchase: true, Target.DirectOnline: false, SubmitAttempted: false };
    }

    private readonly SemaphoreSlim _purchaseActionStopGate = new(1, 1);

    private async Task FinishStoppedPurchaseActionsAsync(ArtifactsPurchaseLocalState state, string[] ids)
    {
        if (!await _purchaseActionStopGate.WaitAsync(0)) return;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            foreach (var id in ids)
            {
                var switchId = RoomOrchestrationIntentPrefix + "purchase-" + id;
                var switchRevocationSaved = RevokeStoppedPurchaseCompletion(id);
                var nativeStopConfirmed = false;
                try
                {
                    if (state.Identity != PurchaseIdentity()) return;
                    if (GetBoundTaskCenterClient() is { ServerEpoch: { } epoch } ext
                        && await ext.QueryJobListAsync(budget.Token) is { } jobs && CoordinatedBatchLoop.SameEpoch(epoch, jobs.Epoch))
                    {
                        var key = "purchase-action/" + id;
                        var switchedKey = CommandExecutor.RoomOrchestrationTaskKey(switchId);
                        var active = jobs.Jobs.Where(j => (j.IdempotencyKey == key || j.IdempotencyKey == switchedKey)
                            && (!BgiJobTerminalPolling.IsTerminal(j.State) || !j.ExecutionExitConfirmed)).ToArray();
                        foreach (var job in active)
                            if (job.JobId is { Length: > 0 } handle)
                                await ext.CancelOwnedTaskAsync(handle, epoch, budget.Token);
                        if (active.Length == 0)
                        {
                            // 空快照不排除旧帧正在受理。原 BGI 要么证明作业已退出，要么在入队锁内撤回精确旧键。
                            async Task<bool> StoppedOrWithdrawn(string submitKey) => jobs.Jobs.Any(j => j.IdempotencyKey == submitKey
                                    && BgiJobTerminalPolling.IsTerminal(j.State) && j.ExecutionExitConfirmed)
                                || await ext.WithdrawUnacceptedPurchaseAsync(submitKey, epoch, budget.Token);
                            var direct = await StoppedOrWithdrawn(key);
                            var switched = await StoppedOrWithdrawn(switchedKey);
                            nativeStopConfirmed = direct && switched;
                        }
                    }
                }
                catch (Exception ex) { ObservePurchaseError("原团购 BGI 作业停止状态待核对：" + ex.Message); }

                // 两条撤回路径相互独立；任务中心记录失效不能阻止上面的实际 BGI 停止。
                try
                {
                    if (ReadRoomOrchestrationExecution(switchId)?.RunId is { } runId
                        && TaskCenterHost.ListActiveRuns().Any(run => run.RunId == runId))
                    {
                        var result = await TaskCenterHost.RequestRunActionAsync(runId, WorkflowRunAction.Stop);
                        if (!result.Ok) throw new InvalidOperationException(result.Message);
                    }
                    await TaskCenterHost.StopPurchaseWorkflowForUserAsync(id);
                    if (nativeStopConfirmed && switchRevocationSaved)
                    {
                        state.MarkActionStopped(id);
                        SavePurchaseState(state);
                    }
                }
                catch (Exception ex) { ObservePurchaseError("原团购计划表停止状态待核对：" + ex.Message); }
            }
        }
        catch (Exception ex) { ObservePurchaseError("原团购后继停止状态待核对：" + ex.Message); }
        finally { _purchaseActionStopGate.Release(); }
    }

    private async Task FinishRevokedPurchaseAsync(ArtifactsPurchaseLocalState state, CancellationToken ct)
    {
        if (state.Round is { TerminalKind: null } round)
        {
            var ext = GetBoundTaskCenterClient();
            if (round.NeedsStopObservation)
            {
                if (ext?.ServerEpoch is { } epoch)
                {
                    var jobs = await ext.QueryJobListAsync(ct);
                    if (jobs is null || !CoordinatedBatchLoop.SameEpoch(jobs.Epoch, epoch)
                        || !CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch)) return;
                    var prefix = "purchase/" + round.Context.RoundId + "/" + round.Context.LocalUid + "/";
                    var dispatch = prefix + round.InstructionId + "/";
                    var key = dispatch + epoch.StartTicksUtc;
                    var known = jobs.Jobs.Where(j => j.IdempotencyKey is { } observed
                        && observed.StartsWith(round.InstructionId.Length == 0 ? prefix : dispatch, StringComparison.Ordinal)).ToArray();
                    var matching = known.Where(j => !BgiJobTerminalPolling.IsTerminal(j.State) || !j.ExecutionExitConfirmed).ToArray();
                    if (matching.Length > 1) return;
                    if (matching.Length == 1 && matching[0].JobId is { Length: > 0 } job)
                    {
                        await ext.CancelOwnedTaskAsync(job, epoch, ct);
                        return; // 原执行退出后再报告撤回终态。
                    }
                    if (matching.Length == 1) return;
                    if (known.Length == 0 && round.InstructionId.Length != 0)
                    {
                        // 已回收的作业可能只剩原键终态，不在 job.list 中；先用原键终态结清，再尝试撤回尚未入队者。
                        var retained = await ext.QueryTaskQueueStatusByKeyAsync(key, ct);
                        if (!CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch)) return;
                        if (ArtifactsPurchaseBinding.GroupTerminalKind(retained) == null)
                        {
                            if (retained is { Status: not (null or "not_found"), TaskHandle.Length: > 0 })
                                await ext.CancelOwnedTaskAsync(retained.TaskHandle, epoch, ct);
                            if (retained is not { Status: "not_found" } || !await ext.WithdrawUnacceptedPurchaseAsync(key, epoch, ct)) return;
                        }
                    }
                }
                else if (!BgiProcessMonitor.TryGetCurrentSessionBgiProcessesStrict(out var processes, out _)) return;
                else
                {
                    foreach (var process in processes) process.Dispose();
                    if (processes.Length != 0) return;
                }
                round.NeedsStopObservation = false;
                round.TerminalKind = "groupCancelled";
                round.TerminalReason = "派工已撤回，原执行已无占用";
                if (round.IsHolder)
                {
                    round.EverSubmitted = true; // 未观察到作业不等于确认退出游戏世界。
                    state.HolderReleaseRoundId = round.Context.RoundId;
                    state.HolderReleaseStartInstructionId = round.InstructionId;
                }
            }
            else if (!round.Submitted)
            {
                round.TerminalKind = round.EndRequested && !state.Revoked ? "groupFailed" : "groupCancelled";
                round.TerminalReason = round.TerminalKind == "groupFailed" ? "本轮准备结束，配置组未启动" : "已人工撤回";
            }
            else if (round.Epoch != null && CommandExecutor.ProbeOriginalBgiProcess(round.Epoch) == false)
            { round.Submitted = false; round.TerminalKind = "groupCancelled"; round.TerminalReason = "已撤回且原 BGI 已退出"; }
            else if (round.Epoch != null && ext != null && CoordinatedBatchLoop.SameEpoch(round.Epoch, ext.ServerEpoch))
            {
                if (round.JobId == null)
                {
                    var status = await ext.QueryTaskQueueStatusByKeyAsync(round.Key, ct);
                    if (status is { Status: not (null or "not_found"), TaskHandle.Length: > 0 }) round.JobId = status.TaskHandle;
                    else if (status is { Status: "not_found" } && !round.ConfigStarted && !round.NativeStarted
                        && await ext.WithdrawUnacceptedPurchaseAsync(round.Key, round.Epoch, ct))
                    {
                        round.Submitted = false;
                        round.TerminalKind = round.EndRequested && !state.Revoked ? "groupFailed" : "groupCancelled";
                        round.TerminalReason = "原 BGI 确认派工未入队，并已撤回原键";
                    }
                }
                if (round.JobId is { } job)
                    await ext.CancelOwnedTaskAsync(job, round.Epoch, ct);
            }
            SavePurchaseState(state);
            return;
        }
        if (state.Round == null) await ReleasePurchaseTakeoverAsync(state, resume: false);
    }

    private void ResetPurchaseRoomAfterDeparture()
    {
        if (_purchaseState is { } state)
        {
            state.ResetBgiGeneration = null;
            state.ResetRecovery = null;
            state.RearmMainAfterReset = false;
            state.RearmHolderAfterReset = false;
            state.ResetWithdrawnGeneration = null;
            state.LastPurchaseResetId = null;
            state.LastPurchaseResetTimestamp = null;
            state.HolderReleaseIntentId = null;
            state.HolderReleaseIntentTimestamp = null;
            state.OnlineGeneration = null; // 真正离开后再进入属于新的小号入房动作，不是通信重连。
            SavePurchaseState(state);
        }
        _purchaseState = null;
        ClearPurchaseMonitorMemory();
        _isArtifactsPurchaseRoom = false;
        _purchaseView = null;
        InvokeOnUiThread(() =>
        {
            RefreshPurchaseMembers();
            OnPropertyChanged(nameof(IsArtifactsPurchaseRoom));
            OnPropertyChanged(nameof(ArtifactsPurchaseSummary));
        });
    }

    private async Task SavePurchaseRoomSettingsAsync(PurchaseRoomSettings settings)
    {
        if (_signalRClient is not { } client || !PurchaseRoomConnectionCurrent(client)) throw new IOException("请先连接该团购房间再保存共享角色和等待设置。");
        await _purchaseGate.WaitAsync();
        try
        {
            if (IsObserverMode)
            {
                var context = CurrentControlContext();
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var monitorReply = await client.SyncArtifactsPurchaseAsync(new(RoomCode, false, false, 0, Settings: settings), budget.Token);
                if (monitorReply?.IsPurchaseRoom != true || monitorReply.Settings == null
                    || !settings.HolderUids.ToHashSet(StringComparer.Ordinal).SetEquals(monitorReply.Settings.HolderUids)
                    || !await PublishPurchaseMonitorReplyAsync(client, context, monitorReply))
                    throw new IOException("服务端未确认团购房间设置保存。");
                return;
            }
            var state = GetPurchaseState(create: true);
            var ready = _intentLifecycle.ArmedOnlineGeneration;
            var reply = await ExchangePurchaseAsync(client, state, ready.HasValue && state?.Revoked != true,
                ready ?? state?.LastGeneration ?? 0, settings, deliverRoundReports: false, CancellationToken.None);
            if (reply?.IsPurchaseRoom != true || reply.Settings == null
                || !settings.HolderUids.ToHashSet(StringComparer.Ordinal).SetEquals(reply.Settings.HolderUids))
                throw new IOException("服务端未确认团购房间设置保存。");
        }
        finally { _purchaseGate.Release(); }
    }
}
