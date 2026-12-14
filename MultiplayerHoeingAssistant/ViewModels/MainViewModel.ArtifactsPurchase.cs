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
        : CurrentPurchaseSettings?.HolderUids.Count != 3 ? "狗粮团购 · 请在管理房间中设置三个占位小号"
        : ArtifactsPurchaseBinding.Describe(_purchaseView);
    private PurchaseRoomSettings? CurrentPurchaseSettings => _config?.ActiveRoomProfile?.ArtifactsPurchaseSettings;

    private string? PurchaseIdentity() => _config is { ActiveRoomProfile: { } profile, ObserverMode: false } config
        && !IsStandaloneMode ? JsonSerializer.Serialize(new { profile.Id, config.ServerUrl, RoomCode, config.PlayerUid, config.ClientInstanceId }) : null;

    private string? ActualPurchaseGroup => _config?.ActiveRoomProfile?.ArtifactsPurchaseGroup is { } group
        && _config.OnlineHoeingGroupNames?.Contains(group, StringComparer.Ordinal) == true ? group : null;
    private string? CurrentPurchaseGroup => _config?.ActiveRoomProfile?.RoomType == ControlRoomType.Hoeing ? null : ActualPurchaseGroup;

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
        if (_purchaseState is { } previous && previous.Identity == identity) return previous;
        if (!create) return null;
        ArtifactsPurchaseLocalState state;
        try { state = ArtifactsPurchaseLocalState.Load(identity); }
        catch (Exception ex)
        {
            ObservePurchaseError("读取原轮次记录失败：" + ex.Message);
            state = new() { Identity = identity };
        }
        _purchaseState = state;
        if (state.Revoked && state.ResetBgiGeneration is { } baseline && !_intentLifecycle.IsOnlineReady)
        {
            _intentLifecycle.SealBaselineAfterManualClear(baseline);
            _intentLifecycle.NotePurchaseMainReset(state.LastGeneration);
        }
        if (state.OnlineGeneration is int restored && restored > 0 && !_intentLifecycle.IsOnlineReady)
        {
            // 切房直接上线的预登记不能在助手重启后变成一条普通上线指令。
            RoomOrchestrationExecutionRecord? direct;
            lock (_roomOrchestrationExecutionGate)
                direct = _roomOrchestrationExecutions.Values.FirstOrDefault(r => r.Target.DirectOnline && r.OnlineGeneration == restored
                    && IsRoomOrchestrationTarget(r, _config, RoomCode));
            if (direct?.OnlineRevoked == true) RevokePurchaseState(state);
            else if (direct is { OnlineConfirmed: false }) state.PendingDirectIntent = direct.IntentId;
            else _intentLifecycle.RestoreArtifactsPurchaseIntent(restored);
        }
        return state;
    }

    private void UpdateActualPurchaseBinding(IReadOnlyDictionary<string, List<object>> tasks)
    {
        if (_config?.ActiveRoomProfile is not { } profile) return;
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

    private async Task<bool> PrepareArtifactsPurchaseOnlineAsync(SignalRClient client, int generation, bool online, CancellationToken ct)
    {
        if (!PurchaseClientCurrent(client)) return true; // 普通旧连接回撤由原入口校验身份。
        await _purchaseGate.WaitAsync(ct);
        try
        {
            if (!PurchaseClientCurrent(client)) return CurrentPurchaseGroup == null && !_isArtifactsPurchaseRoom;
            if (online) await RefreshActualPurchaseBindingAsync();
            var binding = ActualPurchaseGroup != null;
            var state = GetPurchaseState(CurrentPurchaseGroup != null || _isArtifactsPurchaseRoom
                || _config?.ActiveRoomProfile?.RoomType == ControlRoomType.Purchase);
            if (state != null && online && _intentLifecycle.ArmedOnlineGeneration != generation) return false;
            if (state != null)
            {
                if (online && _intentLifecycle.ArmedOnlineGeneration == generation)
                {
                    if (generation != state.LastGeneration)
                    {
                        state.BulkRoute = null;
                        state.BulkRouteChecked = false;
                        state.Policy = null;
                    }
                    state.LastGeneration = generation;
                    state.ResetBgiGeneration = null;
                    state.PendingDirectIntent = null;
                    state.OnlineGeneration = generation;
                    if (state.Lifetime.IsCancellationRequested) state.Lifetime = new CancellationTokenSource();
                    state.Revoked = false;
                    state.CompletedBatchId = null;
                }
                else if (!online && (state.OnlineGeneration == generation || state.LastGeneration == generation))
                    RevokePurchaseState(state);
                SavePurchaseState(state);
            }
            // 先识别房间用途再发原上线事件。团购 RPC 未确认时只保留原报名待补报；普通房不受新增通道影响。
            var reply = await ExchangePurchaseAsync(client, state, online && _intentLifecycle.ArmedOnlineGeneration == generation,
                generation, settings: null, deliverRoundReports: false, ct);
            if (reply?.RoomType == ControlRoomType.Hoeing) return true;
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
            if (!_disposing && _signalRClient is { } client && (_isArtifactsPurchaseRoom || CurrentPurchaseGroup != null))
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
        if (!IsObserverMode)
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
        var previousType = _config?.ActiveRoomProfile?.RoomType;
        if (_config?.ActiveRoomProfile is { } active && ControlRoomType.IsValid(reply.RoomType))
            active.RoomType = reply.RoomType;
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
            profile.ArtifactsPurchaseSettings = purchase ? settings : null;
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
        var batch = _purchaseView?.BatchId;
        var reply = await client.SyncArtifactsPurchaseAsync(new(RoomCode, false, false, 0), ct);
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
        // 上线回执前重启，只接回服务器已为本人派发的任务。单纯的 Waiting 展示不能证明已报名。
        if (state.PendingDirectIntent is not { } id || state.OnlineGeneration is not > 0 || state.Revoked
            || ReadRoomOrchestrationExecution(id) is not { OnlineRevoked: false } record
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
            if (state is { Revoked: false } && _intentLifecycle.ArmedOnlineGeneration is { } armed && state.LastGeneration != armed)
            {
                state.OnlineGeneration = state.LastGeneration = armed;
                state.BulkRouteChecked = false;
                state.BulkRoute = null;
                state.Policy = null;
                SavePurchaseState(state);
            }
            var ready = _intentLifecycle.ArmedOnlineGeneration;
            var onlineIntentVersion = Volatile.Read(ref _purchaseOnlineCancellationVersion);
            if (state is { OnlineGeneration: > 0, Revoked: true }) state.OnlineGeneration = 0;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (ready is { } generationToCheck && !await ReconnectPurchaseOnlineAsync(client, generationToCheck, budget.Token)) return;
            var reply = await ExchangePurchaseAsync(client, state, ready.HasValue && state?.Revoked != true,
                ready ?? state?.LastGeneration ?? 0, null, deliverRoundReports: true, budget.Token);
            if (reply == null || !PurchaseClientCurrent(client)) return;
            if (!reply.IsPurchaseRoom) return;
            state ??= GetPurchaseState(create: true)!;
            state.IsPurchaseRoom = true;
            if (ready == null && state.PendingDirectIntent != null && !reply.Instructions.Any(i => i.Kind == "ManualOnline"))
                await RecoverPendingDirectPurchaseAsync(client, state, reply, budget.Token);
            foreach (var instruction in reply.Instructions)
            {
                if (state.IsHandled(instruction.Id) || instruction.Kind == "BatchCompleted")
                    state.MarkHandled(instruction.Id);
                else if (instruction.Kind == "ManualOnline")
                {
                    // 已发送的原作业先对账；未发送的自动收尾让位给本次人工安排。
                    if (RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0
                        || state.Round != null || state.CompletionLaunch != null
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
                        generation = state.AcceptManualOnline(instruction, _intentLifecycle);
                    }
                    if (generation > 0)
                    {
                        CancelRoomOrchestrationPending("收到更新的人工团购请求", revokeBatch: false);
                        reportOnline = generation;
                        AddLog("[狗粮团购] 已受理人工团购上线请求，等待本房间派工");
                    }
                }
                else if (state.Revoked)
                {
                    // 撤回先于未受理的派工；未启动的本机作业不存在占位执行占用。
                    if (instruction.Kind == "StartRound" && state.Round == null && instruction.Context is { } cancelled
                        && cancelled.LocalUid == _config?.PlayerUid)
                        state.Round = new() { Context = cancelled, Group = CurrentPurchaseGroup ?? "", InstructionId = instruction.Id,
                            TerminalKind = "groupCancelled", TerminalReason = "人工撤回，未启动本轮配置组" };
                    state.MarkHandled(instruction.Id);
                }
            }
            SavePurchaseState(state);
            var holderGeneration = TryAutoOnlinePurchaseHolder(state, reply);
            if (holderGeneration > 0) reportOnline = holderGeneration;
            // 首次/切房直接上线回执尚未提交完成时不在这条回调里抢占原任务。
            if (ready is null || state.LastGeneration != ready.Value || state.Revoked)
            {
                if (state.Revoked) await FinishRevokedPurchaseAsync(state);
                return;
            }
            if (_intentLifecycle.GetRoomChainOrigin(ready.Value)?.RegistrationInFlight == true) return;
            if (GetRoomOrchestrationOnlineOrigin(ready.Value) is { } origin
                && ReadRoomOrchestrationExecution(origin.IntentId)?.OnlineConfirmed != true) return;
            await RestorePurchaseLocalOwnershipAsync(state);
            AcceptPurchaseInstructions(state, reply);
            if (state.Round != null) await AdvancePurchaseRoundAsync(state);
            else if (state.Completion != null) await ApplyPurchaseCompletionAsync(client, state);
            else if (state.Waiting != null) await StartPurchaseWaitingAsync(state);
        }
        catch (Exception ex) { ObservePurchaseError("同步或执行暂未确认，将继续核对：" + ex.Message); }
        finally
        {
            _purchaseGate.Release();
            if (reportOnline > 0) ObserveOnlineTask(ReportOnlineEventTrackedAsync(reportOnline,
                GetRoomOrchestrationOnlineOrigin(reportOnline)?.IntentId), "团购本机上线");
        }
    }

    private int TryAutoOnlinePurchaseHolder(ArtifactsPurchaseLocalState state, PurchaseSyncReply reply)
    {
        if (reply.Settings is not { } settings) return 0;
        bool afterReset;
        int version;
        lock (_purchaseOnlineGate)
        {
            afterReset = state.RearmHolderAfterReset;
            if (!settings.HolderUids.Contains(_config!.PlayerUid, StringComparer.Ordinal)) return 0;
            version = _purchaseOnlineCancellationVersion;
        }

        // 重置撤回的旧轮仍走正常结清。只有本机清理结束后才能建立新一代上线意图。
        var resetReady = afterReset && state.Revoked && state.Round == null && state.Ticket == null && !state.SendGateClosed;
        // 旧版可能已消费作业终态，却没能上报退队。等服务端确认原轮释放后再重新登记。
        if (resetReady && PendingHolderRelease(state, reply.View) != null) return 0;
        var nextBatch = !state.Revoked && state.CompletedBatchId != null
            && reply.View is { Ended: false, BatchId: { Length: > 0 } batchId } && state.CompletedBatchId != batchId;
        if ((!resetReady && state.OnlineGeneration != null && !nextBatch) || CurrentPurchaseGroup == null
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
                state.HolderReleaseRoundId = null;
                state.HolderReleaseStartInstructionId = null;
                state.OnlineGeneration = state.LastGeneration = generation;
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
        AddLog(afterReset ? "[狗粮团购] 状态重置完成，正在重新登记占位小号上线" : "[狗粮团购] 本机为占位小号，已自动上线待命");
        return generation;
    }

    private (string RoundId, string? StartInstructionId)? PendingHolderRelease(ArtifactsPurchaseLocalState state, PurchaseRoomView? view)
    {
        lock (_purchaseOnlineGate)
        {
            if (view is not { Ended: false, CurrentRoundId: { Length: > 0 } id }
                || id != state.HolderReleaseRoundId || state.Identity != PurchaseIdentity()
                || _config?.PlayerUid is not { Length: > 0 } uid
                || state.Round is { } round && (!round.IsHolder || round.Context.LocalUid != uid || round.Context.RoundId != id)) return null;
            var member = view.Members.FirstOrDefault(m => m.Uid == uid && m.Role == "holder" && !m.ReleaseConfirmed
                && (m.State == "Releasing" || state.Revoked && m.State == "Recovering"));
            return member == null ? null : (id, member.StartInstructionId);
        }
    }

    internal bool AppendResetHolderRelease(ArtifactsPurchaseLocalState state, List<PurchaseEvent> events, Func<bool> gameRunning)
    {
        if (PendingHolderRelease(state, _purchaseView) is not { } pending) return false;
        var instructionId = state.HolderReleaseStartInstructionId;
        if (pending.StartInstructionId != null && pending.StartInstructionId != instructionId) return false;
        // 重置或作业终态只证明旧执行已退出，游戏仍可能在队内。不能凭空闲或断线确认退队。
        try
        {
            if (gameRunning())
            {
                ObservePurchaseError("原轮作业已退出，仍在等待小号退队；确认游戏关闭后会自动补报");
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
        events.Add(new(pending.RoundId, "report", new(PurchasePhase.Released, Reason: "已确认原轮占位作业和本机会话游戏均已退出"),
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
        var ext = CurrentPurchaseGroup != null || round != null ? GetBoundTaskCenterClient() : null;
        if (CurrentPurchaseGroup != null && online && state != null && !state.BulkRouteChecked
            && _config?.ActiveRoomProfile?.ArtifactsPurchaseSettings?.HolderUids.Contains(_config.PlayerUid) != true)
        {
            state.BulkRouteChecked = true;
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
            if (state.BulkRoute == null) AddLog("[狗粮团购] 批发收尾路线未知，默认参加团购");
            SavePurchaseState(state);
        }
        if (deliverRoundReports && state != null && AppendResetHolderRelease(state, events,
                static () => StartupFlowRunner.IsGameRunning(strict: true)))
        {
            terminalSent = true;
        }
        else if (deliverRoundReports && state != null && round != null)
        {
            var reportsRead = !round.Submitted;
            if (round.Epoch != null && ext != null && CoordinatedBatchLoop.SameEpoch(round.Epoch, ext.ServerEpoch))
            {
                using var localBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                localBudget.CancelAfter(TimeSpan.FromSeconds(4));
                var localToken = localBudget.Token;
                try
                {
                var publishSnapshot = round.SnapshotAtUtc > round.AppliedSnapshotAtUtc
                    && DateTime.UtcNow - round.SnapshotAtUtc <= TimeSpan.FromSeconds(20);
                var result = await ext.SendCommandAsync("ext.artifactsGroupPurchasing.exchange", new
                {
                    roundId = round.Context.RoundId, idempotencyKey = round.Key,
                    snapshot = publishSnapshot ? round.Snapshot : null, acknowledged = round.AcknowledgedSequence
                }, TimeSpan.FromSeconds(3), localToken);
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
                if (round.JobId != null || round.Submitted)
                {
                    var terminal = round.JobId != null
                        ? await ext.QueryTaskQueueStatusAsync(round.JobId, localToken)
                        : await ext.QueryTaskQueueStatusByKeyAsync(round.Key, localToken);
                    if (terminal != null && terminal.Status != "not_found" && terminal.TaskHandle is { Length: > 0 } handle)
                        round.JobId = handle;
                    if (ArtifactsPurchaseBinding.GroupTerminalKind(terminal) is { } kind)
                    {
                        round.TerminalKind = kind == "groupCompleted" && round.NativeTerminal is (PurchasePhase.Partial or PurchasePhase.Failed)
                            ? "groupFailed" : kind;
                        round.TerminalReason = terminal!.ErrorMessage ?? round.TerminalReason;
                        if (kind == "groupCancelled") RevokePurchaseState(state);
                    }
                }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { ObservePurchaseError("本机作业状态暂不可读，继续原轮同步：" + ex.Message); }
            }
            if (round.TerminalKind != null && reportsRead)
            {
                if (round.IsHolder)
                {
                    if (!round.EverSubmitted || !round.NativeStarted && round.JobId != null && round.Epoch != null
                        && CoordinatedBatchLoop.SameEpoch(round.Epoch, ext?.ServerEpoch))
                        events.Add(new(round.Context.RoundId, "report", new(PurchasePhase.Released,
                            Reason: "本机未进入本轮占位任务，已确认没有本轮占位执行占用"), StartInstructionId: round.InstructionId));
                    if (state.Revoked)
                    {
                        // 已撤回的旧轮即使遇到助手重启，也可在确认游戏退出后补报。
                        state.HolderReleaseRoundId = round.Context.RoundId;
                        state.HolderReleaseStartInstructionId = round.InstructionId;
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
        var acknowledged = state?.PendingAcks();
        // 派工请求留在服务端，直到本机可恢复同一轮。上线回执和执行结果仍继续交换。
        if (state?.Round is { InstructionId.Length: > 0 } pending && acknowledged?.Contains(pending.InstructionId) == true
            && !SavePurchaseState(state))
            acknowledged = acknowledged.Where(id => id != pending.InstructionId).ToArray();
        var reply = await client.SyncArtifactsPurchaseAsync(new(RoomCode, binding, online, generation,
            state?.BulkRoute, settings, events, acknowledged,
            BindingKnown: binding || _purchaseBindingKnown != null && _purchaseBindingKnown == PurchaseBindingRevision()), ct);
        if (reply == null || !PurchaseClientCurrent(client)) return null;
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
            if (acknowledged is { Length: > 0 }) state.AcksDelivered(acknowledged);
            if (round != null)
            {
                round.AcknowledgedSequence = sequence; // 只有服务端成功应答才消费本地 BGI 报告
                var snapshot = reply.Rounds.FirstOrDefault(r => r.RoundId == round.Context.RoundId)?.Snapshot;
                if (snapshot != null)
                {
                    round.Snapshot = snapshot;
                    round.SnapshotAtUtc = DateTime.UtcNow;
                }
                if (terminalSent)
                {
                    if (ext != null && round.Epoch != null && round.JobId is { } job)
                    {
                        // 最后一批已确认报告也从原通道消费，避免同轮局部恢复时读到前一个作业的旧序号。
                        try
                        {
                            await ext.SendCommandAsync("ext.artifactsGroupPurchasing.exchange", new
                            { roundId = round.Context.RoundId, idempotencyKey = round.Key, snapshot = round.Snapshot, acknowledged = sequence },
                                TimeSpan.FromSeconds(2), ct);
                        }
                        catch (Exception ex) { ObservePurchaseError("原游戏报告确认待补：" + ex.Message); }
                        ObserveOnlineTask(ext.AcknowledgeTaskResultAsync(round.Key, job, round.Epoch), "团购作业终态已同步后的回收");
                    }
                    state.Round = null;
                }
            }
            SavePurchaseState(state);
        }
        return reply;
    }

    private void AcceptPurchaseInstructions(ArtifactsPurchaseLocalState state, PurchaseSyncReply reply)
    {
        // 人工再次指定待执行主号时可关闭等待任务。仅停止继续派发已撤回的等待请求，正在运行的普通任务保持运行。
        if (state.Waiting is { } waiting && !reply.Instructions.Any(i => i.Id == waiting.Id))
        {
            state.WaitingCancellation?.Cancel();
            state.Waiting = null;
            state.WaitingLaunch = null;
        }
        var startInReply = reply.Instructions.Any(i => i.Kind == "StartRound" && !state.IsHandled(i.Id));
        var completionInReply = reply.Instructions.Any(i => i.Kind == "CompletionAction" && !state.IsHandled(i.Id));
        foreach (var instruction in reply.Instructions)
        {
            if (state.IsHandled(instruction.Id)) { state.MarkHandled(instruction.Id); continue; }
            switch (instruction.Kind)
            {
                case "StartRound" when instruction.Context is { } context && context.LocalUid == _config?.PlayerUid:
                    if (state.Round is not null && state.Round.Context.RoundId != instruction.RoundId) continue;
                    if (CurrentPurchaseGroup is not { } group) { ObservePurchaseError("本机团购绑定暂不可读，重新取得配置目录后继续"); continue; }
                    state.WaitingCancellation?.Cancel();
                    if (state.Waiting is { } abandonedWait) state.MarkHandled(abandonedWait.Id);
                    state.Waiting = null;
                    state.WaitingLaunch = null;
                    state.Policy ??= SnapshotOnlineHoeingPolicy();
                    state.Round ??= new() { Context = context, Group = group, InstructionId = instruction.Id,
                        ManualTakeover = instruction.Manual,
                        Snapshot = reply.Rounds.FirstOrDefault(r => r.RoundId == context.RoundId)?.Snapshot ?? new(false, []),
                        SnapshotAtUtc = DateTime.UtcNow };
                    state.MarkHandled(instruction.Id); // 已保存本机本轮执行请求，实际终态另报
                    AddLog("[狗粮团购] 本轮任务已受理，主号 " + context.HostUid);
                    break;
                case "PrioritizeRound":
                    if (state.Round is { IsHolder: false, EndRequested: false } current && current.Context.RoundId == instruction.RoundId)
                        current.ManualTakeover = true;
                    else if (state.Round == null && reply.View?.CurrentRoundId == instruction.RoundId) continue;
                    state.MarkHandled(instruction.Id);
                    break;
                case "EndRound":
                    if (state.Round?.Context.RoundId == instruction.RoundId) state.Round.EndRequested = true;
                    state.MarkHandled(instruction.Id);
                    break;
                case "WaitingTask":
                    if (!startInReply && !completionInReply && state.Round == null && state.Completion == null)
                        state.Waiting = instruction;
                    else state.MarkHandled(instruction.Id);
                    break;
                case "CompletionAction":
                    state.WaitingCancellation?.Cancel();
                    if (state.Waiting is { } completedWait) state.MarkHandled(completedWait.Id);
                    state.Waiting = null;
                    state.WaitingLaunch = null;
                    state.Policy ??= SnapshotOnlineHoeingPolicy();
                    state.Completion = instruction;
                    break;
                case "BatchCompleted":
                    // 批次展示事件不再次启动个人后动作，三名小号由 CompletionAction 单独触发。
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
            if (!ReferenceEquals(_purchaseState?.Round, round) || !HasActivePurchaseRound
                || app.MainWindow is not Views.MainWindow { IsVisible: true } window
                || !ReferenceEquals(window.ViewModel, this) || window.WindowState == System.Windows.WindowState.Minimized) return;
            window.WindowState = System.Windows.WindowState.Minimized;
            AddLog("[狗粮团购] 本轮启动前已最小化助手主窗口");
        }, System.Windows.Threading.DispatcherPriority.Normal, ct);
    }

    private async Task AdvancePurchaseRoundAsync(ArtifactsPurchaseLocalState state)
    {
        if (state.Round is not { TerminalKind: null } round || state.Revoked || state.Identity != PurchaseIdentity()) return;
        if (round.JobId != null && CoordinatedBatchLoop.SameEpoch(round.Epoch, GetBoundTaskCenterClient()?.ServerEpoch)) return;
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
            round.Epoch = null;
            round.JobId = null;
            round.Submitted = false;
            round.AcknowledgedSequence = 0;
            round.NativeTerminal = null;
            SavePurchaseState(state);
        }
        using var coldStart = new PurchaseColdStartGate(round, static () => StartupFlowRunner.IsGameRunning(strict: true));
        bool CanStart()
        {
            if (!round.IsHolder) return true;
            if (_disposing || state.Revoked || state.Lifetime.IsCancellationRequested || state.Identity != PurchaseIdentity()
                || RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0) return false;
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
            if (!await TakeOverForPurchaseAsync(state, executor, ext, epoch)) return;
        }
        else if (state.Ticket != null && state.Epoch != null && CoordinatedBatchLoop.SameEpoch(state.Epoch, epoch))
            executor.RestoreCoordinatedTakeover(state.Ticket, epoch);
        else return;
        if (state.Revoked || state.Identity != PurchaseIdentity() || Volatile.Read(ref _ordinaryStopInProgress) != 0) return;
        if (state.StopVersion is { } stop)
        {
            var observed = await ext.ReadStateContinuationStopVersionAsync(epoch, state.Lifetime.Token);
            if (observed == null) return;
            if (observed != stop) { RevokePurchaseState(state); return; }
        }
        round.Epoch ??= epoch;
        if (round.Submitted)
        {
            var original = await ext.QueryTaskQueueStatusByKeyAsync(round.Key);
            if (original is null) return;
            if (original.Status != "not_found") { round.JobId = original.TaskHandle; SavePurchaseState(state); return; }
            if (round.EndRequested && !round.NativeStarted)
            {
                round.Submitted = round.EverSubmitted = false;
                round.TerminalKind = "groupFailed";
                round.TerminalReason = "本轮集合已结束，原作业未入队";
                SavePurchaseState(state);
                return;
            }
        }
        // 原请求确认未入队后的补发、准备期间游戏退出，也要经过同一检查。
        if (!CanStart()) return;
        await MinimizeForPurchaseRoundAsync(round, state.Lifetime.Token);
        if (_disposing || state.Revoked || state.Identity != PurchaseIdentity() || RoomSwitchHasPendingRequest
            || Volatile.Read(ref _ordinaryStopInProgress) != 0) return;
        round.Submitted = round.EverSubmitted = true;
        SavePurchaseState(state);
        try
        {
            var result = await ext.SubmitTaskStartAsync(round.Group, null, 0, 0,
                cancellationToken: state.Lifetime.Token,
                idempotencyKey: round.Key, bgiEpoch: new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                retainUntilAcknowledged: true, expectedStopVersion: state.StopVersion, artifactsGroupPurchasing: round.Context);
            if (!result.ServerRejectedBeforeAcceptance && result.ErrorCode is not ("manual_stop_fence" or "manual_stop_cooldown"))
                ObserveOnlineTask(coldStart.HoldForLaunchAsync(state.Lifetime.Token), "团购小号游戏启动间隔");
            if (result.Success && result.TaskHandle is { Length: > 0 } handle) round.JobId = handle;
            else if (result.ErrorCode is "manual_stop_fence" or "manual_stop_cooldown") RevokePurchaseState(state);
            else if (result.ServerRejectedBeforeAcceptance && result.ErrorCode is not ("queue_full" or "queue_unavailable" or "task_busy"))
            {
                round.Submitted = false;
                if (!round.NativeStarted) round.EverSubmitted = false;
                round.TerminalKind = "groupFailed";
                round.TerminalReason = result.ErrorMessage ?? result.ErrorCode;
            }
            else ObservePurchaseError("原作业请求等待受理核对：" + (result.ErrorMessage ?? result.ErrorCode));
        }
        catch (BgiStateContinuationStoppedException) { RevokePurchaseState(state); }
        catch (Exception ex) when (ex is not BgiNotSentException)
        {
            // 回执丢失时游戏仍可能启动，原键核对照常进行。
            ObserveOnlineTask(coldStart.HoldForLaunchAsync(state.Lifetime.Token), "团购小号游戏启动间隔");
            throw;
        }
        SavePurchaseState(state);
    }

    private async Task<bool> TakeOverForPurchaseAsync(ArtifactsPurchaseLocalState state, CommandExecutor executor, BgiExternalClient ext, BgiEpoch epoch)
    {
        if (executor.TakeoverTicketSnapshot is { } existing && existing != state.Ticket
            && !await executor.ConfirmTakeoverRevokedAndClearAsync(existing, epoch, ownedExecutionExited: false, state.Lifetime.Token))
        {
            var stop = await ext.ReadStateContinuationStopVersionAsync(epoch, state.Lifetime.Token);
            if (stop == null || state.Revoked) return false;
            if (state.StopVersion is { } beforeWait && beforeWait != stop)
            {
                RevokePurchaseState(state);
                return false;
            }
            state.Epoch = epoch;
            state.StopVersion = stop;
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
        if (!boundary.Known || boundary.SlotOccupied && boundary.Active == null || boundary.AutoHoeingMultiplayer == true) return false;
        if (!state.TakeoverPrepared)
        {
            state.TakeoverGeneration = state.LastGeneration;
            state.Epoch = epoch;
            var stop = await ext.ReadStateContinuationStopVersionAsync(epoch, state.Lifetime.Token);
            if (stop == null || state.Revoked) return false;
            if (state.StopVersion is { } beforeWait && beforeWait != stop)
            {
                RevokePurchaseState(state);
                return false;
            }
            state.StopVersion = stop;
            // 与原联机接管一样，计划节点由任务中心保存游标并在原结束入口恢复。
            var prepared = host.PreparePriorityOnlineHoeing(state.TakeoverGeneration, boundary,
                state.Policy is { Policy: TaskConflictPolicy.RunSpecified, SpecifiedTaskType: "workflow" } completion ? completion.SpecifiedWorkflowId : null);
            if (!prepared.Ready) { ObservePurchaseError(prepared.Reason ?? "等待原计划让位"); return false; }
            state.ManagedRunId = prepared.ManagedRunId;
            state.TakeoverPrepared = true;
            SavePurchaseState(state);
        }
        var result = await executor.ExecuteSuspendAsync("狗粮团购", boundary, retainUntilAcknowledged: true,
            expectedStopVersion: state.StopVersion);
        state.Ticket = executor.TakeoverTicketSnapshot;
        if (result.RawData != null) state.SuspendedRawData = result.RawData;
        SavePurchaseState(state);
        if (result.ErrorCode is "manual_stop_fence" or "manual_stop_cooldown" or "reset_superseded" or "reset_in_progress")
        { RevokePurchaseState(state); return false; }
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

    private async Task StartPurchaseWaitingAsync(ArtifactsPurchaseLocalState state)
    {
        if (state.Waiting is not { } instruction || state.Revoked || _commandExecutor is not { } executor) return;
        if (state.WaitingLaunch is { } launch)
        {
            if (!launch.IsCompleted) return;
            var result = await ResolvePurchaseLaunchAsync(launch, instruction.Id, state.Lifetime.Token);
            if (result == PurchaseLaunchResult.Unconfirmed || state.Revoked || state.Waiting != instruction) return;
            state.WaitingLaunch = null;
            state.WaitingCancellation?.Dispose();
            state.WaitingCancellation = null;
            if (result == PurchaseLaunchResult.Retry) return;
            state.Waiting = null;
            state.MarkHandled(instruction.Id);
            SavePurchaseState(state);
            return;
        }
        if (_config?.ActiveRoomProfile?.ArtifactsPurchaseWaitingTask is not { Policy: TaskConflictPolicy.RunSpecified } policy)
        { state.MarkHandled(instruction.Id); state.Waiting = null; SavePurchaseState(state); return; }
        if (await EnsureTaskCenterExecutionReadyAsync(state.Lifetime.Token) is { } unavailable)
        { ObservePurchaseError("等待期间任务环境暂不可用：" + unavailable); return; }
        if (state.Revoked) return;
        var boundary = await executor.CaptureExecutionBoundarySnapshotAsync();
        if (!boundary.Known) return;
        // 本机已有普通任务就让它继续，不能为了开一个等待任务而打断用户。
        var host = TaskCenterHost;
        if (boundary.SlotOccupied || host.ListActiveRuns().Any(run => host.IsDriving(run.WorkflowId)))
        { ObservePurchaseError("本机任务仍在执行，保留团购等待指令，空闲后再核对"); return; }
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(state.Lifetime.Token);
        state.WaitingCancellation = lifetime;
        state.WaitingLaunch = StartPurchaseSpecifiedAsync(policy, instruction.Id, lifetime.Token);
        ObserveOnlineTask(state.WaitingLaunch, "启动团购等待任务");
    }

    private async Task<PurchaseLaunchResult> ResolvePurchaseLaunchAsync(Task<PurchaseLaunchResult> launch,
        string instructionId, CancellationToken ct)
    {
        if (launch.IsCompletedSuccessfully && launch.Result != PurchaseLaunchResult.Unconfirmed) return launch.Result;
        // 已发送但回执丢失或启动异常，只查原请求。普通队列在任务结束后可能已不按键保留句柄。
        if (GetBoundTaskCenterClient() is not { } ext) return PurchaseLaunchResult.Unconfirmed;
        var key = "purchase-action/" + instructionId;
        var original = await ext.QueryTaskQueueStatusByKeyAsync(key, ct);
        if (original is { Status: not (null or "not_found"), TaskHandle.Length: > 0 }) return PurchaseLaunchResult.Accepted;
        var snapshot = await ext.QueryJobListAsync(ct);
        return snapshot?.Jobs.Any(job => job.IdempotencyKey == key && !string.IsNullOrEmpty(job.JobId)) == true
            ? PurchaseLaunchResult.Accepted : PurchaseLaunchResult.Unconfirmed;
    }

    private async Task<PurchaseLaunchResult> StartPurchaseSpecifiedAsync(TaskConflictPolicySettings policy, string instructionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TaskCenterHost host;
        try
        {
            if (await EnsureTaskCenterExecutionReadyAsync(ct) is { } unavailable)
            { ObservePurchaseError("指定任务执行环境未就绪：" + unavailable); return PurchaseLaunchResult.Retry; }
            host = TaskCenterHost;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { ObservePurchaseError("指定任务准备失败，未发送：" + ex.Message); return PurchaseLaunchResult.Retry; }
        ct.ThrowIfCancellationRequested();
        if (policy.SpecifiedTaskType == "workflow")
        {
            var result = await host.StartWorkflowAsync(policy.SpecifiedWorkflowId,
                policy.SpecifiedStartMode == "node" ? policy.SpecifiedStartTaskId : null,
                string.IsNullOrWhiteSpace(policy.SpecifiedConfigRevision) ? null : policy.SpecifiedConfigRevision,
                purchaseIntentId: instructionId, purchaseCancellation: ct);
            if (!result.Ok) ObservePurchaseError("计划表未受理：" + result.Message);
            return result.Ok ? PurchaseLaunchResult.Accepted
                : result.PurchaseRetry ? PurchaseLaunchResult.Retry : PurchaseLaunchResult.Failed;
        }
        if (_commandExecutor is not { } executor || GetBoundTaskCenterClient() is not { } ext) return PurchaseLaunchResult.Retry;
        var key = "purchase-action/" + instructionId;
        try
        {
            var original = await ext.QueryTaskQueueStatusByKeyAsync(key, ct);
            if (original?.Status != "not_found") return original is { Status: not null, TaskHandle.Length: > 0 }
                ? PurchaseLaunchResult.Accepted : PurchaseLaunchResult.Retry;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { ObservePurchaseError("指定任务原请求暂不可核对：" + ex.Message); return PurchaseLaunchResult.Retry; }
        var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 直接收尾与等待任务都在空闲时申请，不能留下需人工确认的抢占请求。
        var execution = executor.StartSpecifiedTaskViaAdmissionAsync(policy, host.AdmitPurchaseWaitingStartAsync,
            cancellationToken: ct, executionAccepted: (_, _) => { accepted.TrySetResult(true); return Task.CompletedTask; },
            purchaseActionKey: key);
        if (await Task.WhenAny(accepted.Task, execution) == accepted.Task)
        {
            // 已实际受理即完成本机后动作/等待派工确认；后继任务仍由原 TaskCenter 观察，不占用团购循环。
            ObserveOnlineTask(execution, "团购指定任务终态观察");
            return PurchaseLaunchResult.Accepted;
        }
        var resultTask = await execution;
        if (resultTask.Status != "success") ObservePurchaseError("指定任务未确认受理：" + resultTask.Message);
        return ClassifyPurchaseLaunch(resultTask);
    }

    internal static PurchaseLaunchResult ClassifyPurchaseLaunch(CommandResult result) => result switch
    {
        { Status: "success" } => PurchaseLaunchResult.Accepted,
        { ErrorCode: "execution_occupied" or "facade_init_failed" or "config_transfer_in_progress" or "bgi_epoch_unknown"
            or "task_queue_unavailable" or "state_unavailable" or "numbered_channel_required" or "task_busy"
            or "queue_full" or "queue_unavailable" } => PurchaseLaunchResult.Retry,
        { ErrorCode: null or "result_unknown" } => PurchaseLaunchResult.Unconfirmed,
        _ => PurchaseLaunchResult.Failed
    };

    private async Task<bool> ReleasePurchaseTakeoverAsync(ArtifactsPurchaseLocalState state, bool resume)
    {
        if (_commandExecutor is not { } executor) return state.Ticket == null && !state.SendGateClosed;
        TaskCenterHost? host = state.SendGateClosed ? TaskCenterHost : null;
        var ticket = state.Ticket;
        if (ticket != null)
        {
            var runId = state.ManagedRunId;
            var original = runId == null ? null : host?.Runs.Load(runId);
            if (original?.StopRequested == true) resume = false;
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
        if (state.Completion == null) state.StopVersion = null;
        SavePurchaseState(state);
        return true;
    }

    private async Task ApplyPurchaseCompletionAsync(SignalRClient client, ArtifactsPurchaseLocalState state)
    {
        if (state.Completion is not { } instruction || state.Revoked || state.Identity != PurchaseIdentity()) return;
        var policy = ArtifactsPurchaseLocalState.CompletionPolicy(instruction, state.Policy ?? SnapshotOnlineHoeingPolicy());
        var peer = GetBoundTaskCenterClient();
        var epoch = state.Epoch ?? peer?.ServerEpoch;
        if (state.StopVersion is { } fence && epoch != null)
        {
            if (peer?.ServerEpoch is not { } live) return;
            var replaced = !CoordinatedBatchLoop.SameEpoch(epoch, live);
            if (replaced && CommandExecutor.ProbeOriginalBgiProcess(epoch) != false) return;
            var current = await peer.ReadStateContinuationStopVersionAsync(live, state.Lifetime.Token);
            if (current == null || state.Revoked || state.Completion != instruction || state.Identity != PurchaseIdentity()) return;
            if (current != (replaced ? 0 : fence)) { RevokePurchaseState(state); return; }
            if (replaced)
            {
                // 原票据仍按原进程释放。未决发送继续核对，不因换进程重新派发。
                if (!await ReleasePurchaseTakeoverAsync(state, resume: false) || state.Revoked
                    || state.Completion != instruction || state.Identity != PurchaseIdentity()) return;
                state.Epoch = epoch = live;
                state.StopVersion = current;
                SavePurchaseState(state);
            }
        }
        var stopVersion = state.StopVersion;
        if (!await ReleasePurchaseTakeoverAsync(state, policy.Policy == TaskConflictPolicy.Resume && policy.RoomSwitch == null)) return;
        if (state.Revoked || state.Identity != PurchaseIdentity()) return;
        if (policy.RoomSwitch != null && _commandExecutor is { } executor)
        {
            var boundary = await executor.CaptureExecutionBoundarySnapshotAsync();
            // 批发B可能从仍运行的上线前置配置组发来。切房后动作仍走原入口，不打断该前置流程。
            if (!boundary.Known || boundary.SlotOccupied || boundary.Active != null) return;
            epoch ??= GetBoundTaskCenterClient()?.ServerEpoch;
            if (epoch == null || GetBoundTaskCenterClient() is not { } ext) return;
            stopVersion ??= await ext.ReadStateContinuationStopVersionAsync(epoch);
            if (stopVersion == null) return;
        }
        var launchFailed = false;
        if (policy.Policy == TaskConflictPolicy.RunSpecified && policy.RoomSwitch == null)
        {
            if (state.CompletionLaunch is not { } launch)
            {
                state.CompletionLaunch = StartPurchaseSpecifiedAsync(policy, instruction.Id, state.Lifetime.Token);
                ObserveOnlineTask(state.CompletionLaunch, "团购完成后指定任务");
                return;
            }
            if (!launch.IsCompleted) return;
            var result = await ResolvePurchaseLaunchAsync(launch, instruction.Id, state.Lifetime.Token);
            if (result == PurchaseLaunchResult.Unconfirmed || state.Revoked || state.Completion != instruction) return;
            state.CompletionLaunch = null;
            if (result == PurchaseLaunchResult.Retry) return;
            launchFailed = result == PurchaseLaunchResult.Failed;
        }
        var generation = state.LastGeneration;
        RoomOrchestrationIntent? switchIntent = null;
        if (policy.RoomSwitch != null && epoch != null && stopVersion != null)
        {
            switchIntent = ReservePurchaseRoomCompletionSwitch(instruction, generation, policy, epoch, stopVersion.Value);
            if (switchIntent == null && ReadRoomOrchestrationExecution(RoomOrchestrationIntentPrefix + "purchase-" + instruction.Id) == null)
            { ObservePurchaseError("完成后切房接续暂未受理，将继续核对"); return; }
        }
        state.OnlineGeneration = 0;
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
        AddLog(launchFailed ? $"[狗粮团购] 个人轮次已结束，完成后指定任务「{policy.SpecifiedTaskName}」未受理"
            : "[狗粮团购] 个人房间任务已结清，完成后动作已按原入口处理：" + policy.PolicyDisplayName);
        if (switchIntent != null)
        {
            // 切房之前尽力确认原房间个人回执；失败不阻断人工可执行的后动作。
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                await ExchangePurchaseAsync(client, state, false, generation, null, false, budget.Token);
            }
            catch (Exception ex) { ObservePurchaseError("原房间回执待补：" + ex.Message); }
            ObserveOnlineTask(Task.Run(() => ExecuteRoomOrchestrationAsync(switchIntent)), "团购个人完成后切房");
        }
    }

    private RoomOrchestrationIntent? ReservePurchaseRoomCompletionSwitch(PurchaseInstruction instruction, int generation,
        TaskConflictPolicySettings policy, BgiEpoch epoch, long stopVersion)
    {
        if (_config is not { } config || GetRoomOrchestrationKey(config.ActiveRoomProfile) is not { } source
            || _commandExecutor is not { } owner || GetAssistantRoomIdentity() is not { } identity) return null;
        var record = new RoomOrchestrationExecutionRecord(source, instruction.RoundId, generation,
            RoomOrchestrationIntentPrefix + "purchase-" + instruction.Id, policy, epoch, stopVersion,
            System.Diagnostics.Stopwatch.GetTimestamp(), DateTime.UtcNow.Ticks, CurrentControlContext(), identity)
            { IsArtifactsPurchase = true };
        return ReserveRoomOrchestrationCompletion(config, owner, record);
    }

    private void RevokePurchaseState(ArtifactsPurchaseLocalState state)
    {
        state.Revoked = true;
        state.PendingDirectIntent = null;
        state.OnlineGeneration = 0;
        state.CompletedBatchId = null;
        ObserveOnlineTask(state.Lifetime.CancelAsync(), "撤销团购本机启动");
        if (state.Waiting is { } waiting) state.MarkHandled(waiting.Id);
        if (state.Completion is { } completion) state.MarkHandled(completion.Id);
        state.Waiting = null;
        state.WaitingLaunch = null;
        state.Completion = null;
        state.CompletionLaunch = null;
        _intentLifecycle.RevokeArmedIntent(state.LastGeneration, "团购上线意图已撤回");
        SavePurchaseState(state);
    }

    private bool HasPurchaseExecutionResponsibility() => _purchaseState is { } state && state.Identity == PurchaseIdentity()
        && (state.Round is { TerminalKind: null } || state.Ticket != null || state.SendGateClosed);

    private async Task CancelPurchaseForNewManualWorkAsync(bool includeWaiting = false)
    {
        var state = GetPurchaseState(CurrentPurchaseGroup != null || _isArtifactsPurchaseRoom);
        if (state == null || state.Identity != PurchaseIdentity() || !includeWaiting && !HasPurchaseExecutionResponsibility() && state.Completion == null) return;
        // 等候中的旧报名也应让位。没有实际占用时无需等待同步即可执行新命令。
        CancelArtifactsPurchaseIntent();
        if (state.Round == null && state.Ticket == null && !state.SendGateClosed) return;
        await _purchaseGate.WaitAsync();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var round = state.Round;
            if (round is { TerminalKind: null })
            {
                if (!round.Submitted || round.Epoch != null && CommandExecutor.ProbeOriginalBgiProcess(round.Epoch) == false)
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
    {
        var state = GetPurchaseState(CurrentPurchaseGroup != null || _isArtifactsPurchaseRoom);
        int version;
        lock (_purchaseOnlineGate)
        {
            if (!fromReset)
            {
                if (state != null) state.RearmHolderAfterReset = false;
                _purchaseOnlineCancellationVersion++;
            }
            version = _purchaseOnlineCancellationVersion;
        }
        if (state == null || state.Identity != PurchaseIdentity()) return (null, version);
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
                if (CurrentPurchaseMainUids().Contains(_config!.PlayerUid, StringComparer.Ordinal))
                {
                    // 主号保持待命，只有下一次真实上线才报名。占位小号仍按原逻辑自动恢复。
                    state.ResetBgiGeneration = _intentLifecycle.CurrentOnlineGeneration ?? 0;
                    _intentLifecycle.NotePurchaseMainReset(state.LastGeneration);
                    SavePurchaseState(state);
                    return;
                }
                state.HolderReleaseRoundId = state.Round?.Context.RoundId ?? _purchaseView?.CurrentRoundId;
                state.HolderReleaseStartInstructionId = state.Round?.InstructionId
                    ?? _purchaseView?.Members.FirstOrDefault(m => m.Uid == _config!.PlayerUid)?.StartInstructionId;
                state.RearmHolderAfterReset = true;
                SavePurchaseState(state);
            }
        }
    }

    private async Task FinishRevokedPurchaseAsync(ArtifactsPurchaseLocalState state)
    {
        if (state.Round is { TerminalKind: null } round)
        {
            var ext = GetBoundTaskCenterClient();
            if (!round.Submitted)
            { round.TerminalKind = "groupCancelled"; round.TerminalReason = "已人工撤回"; }
            else if (round.JobId != null && round.Epoch != null && CoordinatedBatchLoop.SameEpoch(round.Epoch, ext?.ServerEpoch))
                await ext!.CancelOwnedTaskAsync(round.JobId, round.Epoch, CancellationToken.None);
            else if (round.Epoch != null && CommandExecutor.ProbeOriginalBgiProcess(round.Epoch) == false)
            { round.Submitted = false; round.TerminalKind = "groupCancelled"; round.TerminalReason = "已撤回且原 BGI 已退出"; }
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
                    || !await PublishPurchaseMonitorReplyAsync(client, context, monitorReply))
                    throw new IOException("服务端未确认团购房间设置保存。");
                return;
            }
            var state = GetPurchaseState(create: true);
            var ready = _intentLifecycle.ArmedOnlineGeneration;
            var reply = await ExchangePurchaseAsync(client, state, ready.HasValue && state?.Revoked != true,
                ready ?? state?.LastGeneration ?? 0, settings, deliverRoundReports: false, CancellationToken.None);
            if (reply?.IsPurchaseRoom != true || reply.Settings == null) throw new IOException("服务端未确认团购房间设置保存。");
        }
        finally { _purchaseGate.Release(); }
    }
}
