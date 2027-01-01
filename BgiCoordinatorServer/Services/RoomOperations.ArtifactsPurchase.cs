using BgiCoordinatorServer.Gateway;
using Mistletoe.Shared;
using System.Text.Json;
using ActionKind = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseActionKind;
using EventKind = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseEvent;
using MainPhase = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseMainPhase;
using HolderPhase = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseHolderPhase;

namespace BgiCoordinatorServer.Services;

// 仅团购使用的房间小台账；不进入锄地批次、线路或收益统计。
internal sealed record PurchaseSavedRoom(ArtifactsGroupPurchaseSnapshot State,
    Dictionary<string, List<PurchaseInstruction>> Instructions,
    Dictionary<string, PurchaseRoundView> Rounds,
    Dictionary<string, int> Generations,
    HashSet<string> ReleasedReports,
    Dictionary<string, List<string>> CompletedRoutes,
    Dictionary<string, List<string>> RunningRoutes, DateTime? BatchStartedAtUtc = null,
    Dictionary<string, PurchaseReport>? TerminalReports = null, DateTime? BatchEndedAtUtc = null,
    Dictionary<string, string>? CurrentRoundNames = null,
    Dictionary<string, string>? HolderStartInstructions = null,
    Dictionary<string, string>? MainStartInstructions = null,
    Dictionary<string, PurchaseResetOnline>? ResetOnline = null,
    Dictionary<string, string>? GenerationClients = null,
    Dictionary<string, Dictionary<string, string>>? RoundNames = null,
    PurchaseRecovery? Recovery = null);

// 上线序号只对产生它的执行端有意义。重置时的执行端可能已不同于原团购报名者。
internal sealed record PurchaseResetOnline(string ResetId, string ConnectionId, string ClientInstanceId,
    int PurchaseGeneration, int ControlGeneration, bool AwaitingOnline = true, string? PurchaseClientInstanceId = null,
    bool? LocalResetRequired = null);

public sealed partial class RoomOperations
{
    private sealed class PurchaseRoomRuntime(ArtifactsGroupPurchaseState state)
    {
        public ArtifactsGroupPurchaseState State = state;
        public Dictionary<string, List<PurchaseInstruction>> Instructions = new(StringComparer.Ordinal);
        public Dictionary<string, PurchaseRoundView> Rounds = new(StringComparer.Ordinal);
        public Dictionary<string, int> Generations = new(StringComparer.Ordinal);
        public Dictionary<string, string> GenerationClients = new(StringComparer.Ordinal);
        public PurchaseRecovery Recovery = new();
        public void RecordGeneration(BgiCoordinatorServer.Models.ControlRoomPlayer player, int generation)
        {
            Generations[player.PlayerUid] = generation;
            GenerationClients[player.PlayerUid] = player.ClientInstanceId;
            var source = PurchaseSource(player);
            Recovery.HighestUsed[source] = Math.Max(Recovery.HighestUsed.GetValueOrDefault(source), generation);
        }

        public HashSet<string> ReleasedReports = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> CompletedRoutes = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> RunningRoutes = new(StringComparer.Ordinal);
        public Dictionary<string, PurchaseReport> TerminalReports = new(StringComparer.Ordinal);
        public DateTime? BatchStartedAtUtc;
        public DateTime? BatchEndedAtUtc;
        public Dictionary<string, Dictionary<string, string>> RoundNames = new(StringComparer.Ordinal);
        public Dictionary<string, string> HolderStartInstructions = new(StringComparer.Ordinal);
        public Dictionary<string, string> MainStartInstructions = new(StringComparer.Ordinal);
        public Dictionary<string, PurchaseResetOnline> ResetOnline = new(StringComparer.Ordinal);
        public string? LastSaved;
        public bool SavePending;
        // 投影时刻仅用于在途观察。普通轮询不应触发台账写入，恢复时也不沿用旧时钟样本。
        public PurchaseSavedRoom Save() => new(State.Snapshot(), Instructions, Rounds.ToDictionary(pair => pair.Key,
            pair => pair.Value with { Snapshot = pair.Value.Snapshot with { ServerTimeUtc = null } }), Generations,
            ReleasedReports, CompletedRoutes, RunningRoutes, BatchStartedAtUtc, TerminalReports, BatchEndedAtUtc,
            null, HolderStartInstructions, MainStartInstructions, ResetOnline, GenerationClients, RoundNames, Recovery);
        public static PurchaseRoomRuntime Restore(PurchaseSavedRoom saved) => new(ArtifactsGroupPurchaseState.Restore(saved.State))
        {
            Instructions = saved.Instructions, Rounds = saved.Rounds, Generations = saved.Generations,
            ReleasedReports = saved.ReleasedReports, CompletedRoutes = saved.CompletedRoutes, RunningRoutes = saved.RunningRoutes,
            BatchStartedAtUtc = saved.BatchStartedAtUtc, TerminalReports = saved.TerminalReports ?? new(StringComparer.Ordinal),
            BatchEndedAtUtc = saved.BatchEndedAtUtc,
            RoundNames = saved.RoundNames ?? (saved.State.CurrentRound is { } old && saved.CurrentRoundNames is { } names
                ? new(StringComparer.Ordinal) { [old.RoundId] = names } : new(StringComparer.Ordinal)),
            HolderStartInstructions = saved.HolderStartInstructions ?? new(StringComparer.Ordinal),
            MainStartInstructions = saved.MainStartInstructions ?? new(StringComparer.Ordinal),
            GenerationClients = saved.GenerationClients ?? new(StringComparer.Ordinal),
            ResetOnline = saved.ResetOnline ?? new(StringComparer.Ordinal),
            Recovery = saved.Recovery ?? new()
        };
    }

    private readonly Dictionary<string, PurchaseRoomRuntime> _purchaseRooms = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions PurchaseJson = new(JsonSerializerDefaults.Web);

    internal bool IsPurchaseRoom(string group) => group.StartsWith("CTRL_", StringComparison.Ordinal)
        && _controlRoomAuth.GetPurchaseRoom(group[5..]).Settings is not null;

    internal bool PurchaseRoomBusy(string group)
    {
        lock (_batchGate)
        {
            if (!group.StartsWith("CTRL_", StringComparison.Ordinal)) return false;
            return GetPurchaseRuntime(group) is { State: { Started: true, IsTerminal: false } }
                || _purchaseReadErrors.ContainsKey(group);
        }
    }

    private readonly Dictionary<string, string> _purchaseReadErrors = new(StringComparer.Ordinal);

    private PurchaseRoomRuntime? GetPurchaseRuntime(string group, bool readOnly = false)
    {
        if (_purchaseRooms.TryGetValue(group, out var runtime)) return runtime;
        try
        {
            var saved = _controlRoomAuth.ReadPurchaseState(group[5..]);
            if (saved != null)
            {
                runtime = PurchaseRoomRuntime.Restore(saved);
                if (runtime.Recovery.VersionedExecutors.Count > 0) runtime.State.EnableAcceptedWorkRecovery();
                DiscardUnneededLegacyMainResets(runtime, saved.State);
                if (!readOnly) _purchaseRooms[group] = runtime;
            }
            _purchaseReadErrors.Remove(group);
            if (!readOnly && runtime != null) RestorePurchaseStops(group, runtime);
            return runtime;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            var reason = ex is IOException or UnauthorizedAccessException
                ? "团购记录暂时无法读取，正在重试" : "团购记录已损坏，已保留原件，等待恢复";
            if (_purchaseReadErrors.GetValueOrDefault(group) != reason)
                _logger.LogWarning(ex, "团购房间 {Room} {Reason}", group, reason);
            _purchaseReadErrors[group] = reason;
            return null;
        }
    }

    // 旧台账没有“是否需要物理复位”字段。仅撤销有充分空闲证据的旧离线主号指令，
    // 原连接、旧报名、派工或个人任务存在疑点时仍按原清理流程处理。
    private static void DiscardUnneededLegacyMainResets(PurchaseRoomRuntime runtime, ArtifactsGroupPurchaseSnapshot state)
    {
        foreach (var main in state.Mains.Where(m => !m.Participating && m.Reason == "manual_reset"))
        {
            var uid = main.Uid;
            if (runtime.ResetOnline.GetValueOrDefault(uid) is not { LocalResetRequired: null,
                    ConnectionId: "", ControlGeneration: 0, PurchaseGeneration: 0 } reset
                || HasPurchaseWork(state, uid) || runtime.Recovery.Owners.ContainsKey(uid)
                || state.PreviousMains.Any(m => m == null || m.Uid == uid && (m.Registered || m.Manual || m.WaitingActionRequested
                    || m.CompletionActionRequested || !string.IsNullOrEmpty(m.RoundId)))
                || runtime.Instructions.GetValueOrDefault(uid) is not { } pending
                || pending.Any(i => i.Kind is "StartRound" or "EndRound" or "CompletionAction" or "WaitingTask" or "ManualOnline")) continue;
            if (pending.RemoveAll(i => i.Kind == "ResetLocal" && i.Id == reset.ResetId && string.IsNullOrEmpty(i.ResetBatchId)) > 0)
                runtime.ResetOnline[uid] = reset with { LocalResetRequired = false };
        }
    }

    private bool PersistPurchaseRoom(string group, PurchaseRoomRuntime runtime)
    {
        try
        {
            var saved = runtime.Save();
            var json = JsonSerializer.Serialize(saved, PurchaseJson);
            if (json != runtime.LastSaved) _controlRoomAuth.SavePurchaseState(group[5..], saved);
            runtime.LastSaved = json;
            runtime.SavePending = false;
            // 必须等所有停止都已进入主台账，重启才可只凭原操作号去重。
            if (_pendingPurchaseStops.TryGetValue(group, out var stops) && stops.All(s => runtime.Recovery.Stops.Contains(s.Key)))
            {
                _pendingPurchaseStops.Remove(group);
                SavePendingPurchaseStops(group, null);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (!runtime.SavePending)
                _logger.LogWarning(ex, "团购房间 {Room} 记录保存失败，保留原报告并继续核对", group);
            runtime.SavePending = true;
            return false;
        }
    }

    private static ArtifactsGroupPurchaseWaitSettings PurchaseWaits(PurchaseRoomSettings settings) => new(
        settings.MainOnlineWaitSeconds, settings.FinalOnlineWaitSeconds,
        settings.HolderPreparationWaitSeconds, settings.GatheringRecoveryWaitSeconds);

    private static bool TryPurchaseRoles(string[] uids, PurchaseRoomSettings settings, out string[] mains, out string[] holders)
    {
        holders = uids.Where(uid => settings.HolderUids.Contains(uid, StringComparer.Ordinal)).ToArray();
        mains = uids.Where(uid => !settings.HolderUids.Contains(uid, StringComparer.Ordinal)).ToArray();
        return holders.Length >= 3 && settings.HolderUids.Count == holders.Length && mains.Length >= 1
            && uids.Distinct(StringComparer.Ordinal).Count() == uids.Length;
    }

    private static bool ValidPurchaseSettings(string[] uids, PurchaseRoomSettings settings) =>
        settings.HolderUids is { Count: >= 3 } && settings.MainOnlineWaitSeconds >= 0 && settings.FinalOnlineWaitSeconds >= 0
        && settings.HolderPreparationWaitSeconds >= 0 && settings.GatheringRecoveryWaitSeconds >= 0
        && TryPurchaseRoles(uids, settings, out _, out _);

    private PurchaseRoomRuntime NewPurchaseRuntime(string group, string[] uids, string[] mains, string[] holders,
        PurchaseRoomSettings settings, PurchaseRoomRuntime? previous = null, bool preserveBatchCompleted = true,
        bool purposeChanged = false, bool readOnly = false)
    {
        var runtime = new PurchaseRoomRuntime(new ArtifactsGroupPurchaseState(uids, mains, holders, PurchaseWaits(settings)));
        if (previous != null) runtime.Recovery = previous.Recovery.ForNextBatch(purposeChanged);
        if (runtime.Recovery.VersionedExecutors.Count > 0) runtime.State.EnableAcceptedWorkRecovery();
        if (previous != null && !purposeChanged)
        {
            runtime.State.CarryOverHolderResets(previous.State);
            runtime.Generations = new(previous.Generations, StringComparer.Ordinal);
            runtime.GenerationClients = new(previous.GenerationClients, StringComparer.Ordinal);
            runtime.ResetOnline = new(previous.ResetOnline, StringComparer.Ordinal);
            // 未确认的个人收尾、人工撤回和重置跨批保留。自动开批可以跳过旧批展示通知。
            foreach (var (uid, instructions) in previous.Instructions)
                runtime.Instructions[uid] = instructions.Where(i => i.Kind is "CompletionAction" or "StopPurchase" or "ResetLocal"
                    || preserveBatchCompleted && i.Kind == "BatchCompleted").ToList();
        }
        if (!readOnly)
        {
            _purchaseRooms[group] = runtime;
            RestorePurchaseStops(group, runtime);
        }
        return runtime;
    }

    // 设置是长期绑定，真实批次冻结自己的角色。空闲时使用当前设置；不能返回改绑前的历史视图。
    private PurchaseRoomRuntime? CurrentPurchaseRuntime(string group, string[] uids, PurchaseRoomSettings settings,
        bool purposeChanged = false, bool rolesEdited = false, bool readOnly = false)
    {
        var runtime = GetPurchaseRuntime(group, readOnly);
        if (_purchaseReadErrors.ContainsKey(group)) return null;
        if (runtime is { State: { Started: true, IsTerminal: false } }) return runtime;
        if (!TryPurchaseRoles(uids, settings, out var mains, out var holders)) return null;
        var snapshot = runtime?.State.Snapshot();
        if (!purposeChanged && !rolesEdited && snapshot != null
            && snapshot.Mains.Select(m => m.Uid).SequenceEqual(mains)
            && snapshot.Holders.Select(h => h.Uid).SequenceEqual(holders)) return runtime;
        runtime = NewPurchaseRuntime(group, uids, mains, holders, settings, runtime, purposeChanged: purposeChanged, readOnly: readOnly);
        if (!readOnly) PersistPurchaseRoom(group, runtime);
        return runtime;
    }

    private static bool PurchaseRolesEdited(PurchaseRoomSettings? previous, PurchaseRoomSettings current) =>
        previous != null && !previous.HolderUids.ToHashSet(StringComparer.Ordinal).SetEquals(current.HolderUids);

    private static bool HasPurchaseInstruction(PurchaseRoomRuntime runtime, string uid, string kind) =>
        runtime.Instructions.TryGetValue(uid, out var pending) && pending.Any(i => i.Kind == kind);

    private static bool HasCurrentPurchaseStop(PurchaseRoomRuntime runtime, string uid) =>
        runtime.Instructions.TryGetValue(uid, out var pending) && pending.Any(i => i.Kind == "StopPurchase"
            && (i.OnlineGeneration is not { } stopped || stopped >= runtime.Generations.GetValueOrDefault(uid)));

    private static bool IsPurchaseReleaseInstruction(PurchaseInstruction instruction) =>
        instruction is { Kind: "EndRound", Reason: "manual_stop", Context: not null };

    private static bool IsAfterPurchaseReset(PurchaseResetOnline reset, BgiCoordinatorServer.Models.ControlRoomPlayer player,
        int generation) => (generation != reset.PurchaseGeneration
                || player.ClientInstanceId != (reset.PurchaseClientInstanceId ?? reset.ClientInstanceId))
            && (player.ConnectionId == reset.ConnectionId ? generation > reset.ControlGeneration
                : player.ClientInstanceId != reset.ClientInstanceId || generation != reset.ControlGeneration);

    // 由现有已认证、已就绪的助手连接同步；不接受旁观端或自报 UID。
    internal PurchaseSyncReply SyncArtifactsPurchase(GatewayHandlerContext ctx, PurchaseSyncRequest request)
    {
        lock (_batchGate)
        {
            var group = _roomManager.GetControlRoomGroup(ctx.ConnectionId);
            if (group == null || group != "CTRL_" + request.RoomCode)
                return SyncPurchaseMonitor(ctx, request);
            var players = _roomManager.GetControlRoomPlayers(group);
            var player = players.SingleOrDefault(p => p.Online && p.ConnectionId == ctx.ConnectionId);
            if (player == null) return new(false, null, null, [], []);
            var uid = player.PlayerUid;
            var registration = _controlRoomAuth.GetPurchaseRoom(request.RoomCode);
            PurchaseSyncReply Ordinary(bool confirmed) => new(false, null, null, [], [],
                RoomPurposeConfirmed: confirmed, RoomType: registration.RoomType, RecoveryVersion: 1);
            if (!registration.Uids.Contains(uid, StringComparer.Ordinal) || _controlRoomAuth.IsBlocked(uid))
                return new(false, null, null, [], [], Registration: new(false, BlockedReason: "当前执行端已无房间权限"),
                    Persisted: false, RecoveryVersion: 1);
            if (registration.RoomType is ControlRoomType.Hoeing or ControlRoomType.Pot or ControlRoomType.ChuanSan) return Ordinary(true);
            if (players.Count(p => p.Online && p.PlayerUid == uid) > 1
                || registration.Settings != null && (request.Settings != null || request.BindingKnown && !request.Binding)
                    && GetPurchaseRuntime(group, readOnly: true) is { } existing
                    && (!PurchaseOwnerMatches(existing, existing.State.Snapshot(), player)
                        || request.RecoveryVersion == 0 && existing.Recovery.VersionedExecutors.Contains(PurchaseSource(player))))
                request = request with { Settings = null, BindingKnown = false, Binding = false };
            if (!request.Binding && registration.Settings == null) return Ordinary(registration.ExplicitlyDisabled);
            if (registration.RoomType == ControlRoomType.Auto && !request.Binding && request.BindingKnown
                && request.Settings == null && !request.RegistrationProbe && !PurchaseRoomBusy(group))
            {
                // 只有自动模式的实际绑定变化可以改变当前用途。
                _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, false, null);
                return Ordinary(true);
            }
            if (request.Settings is { } edit && !ValidPurchaseSettings(registration.Uids, edit))
                request = request with { Settings = null };
            var settings = request.Binding || request.Settings != null
                ? _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, true, request.Settings)
                : registration.Settings;
            if (settings == null) return Ordinary(registration.ExplicitlyDisabled);
            var runtime = CurrentPurchaseRuntime(group, registration.Uids, settings,
                purposeChanged: registration.Settings == null, rolesEdited: PurchaseRolesEdited(registration.Settings, settings));
            if (runtime == null)
                return new(true, settings, null, [], [], true, registration.RoomType,
                    new(false, BlockedReason: _purchaseReadErrors.GetValueOrDefault(group) ?? "请先确认主号和占位小号配置"),
                    !_purchaseReadErrors.ContainsKey(group), 1);
            return SyncPurchaseExecutor(group, player, players, request, registration.Uids, settings, registration.RoomType, runtime);
        }
    }

    internal PurchaseManualReply RequestManualArtifactsPurchase(GatewayHandlerContext ctx, PurchaseManualRequest request,
        IReadOnlyList<ConfirmedRoomExecutor>? confirmedExecutors = null)
    {
        lock (_batchGate)
        {
            var group = "CTRL_" + request.RoomCode;
            var players = _roomManager.GetControlRoomPlayers(group);
            var registration = _controlRoomAuth.GetPurchaseRoom(request.RoomCode);
            var sender = players.FirstOrDefault(p => p.Online && p.ConnectionId == ctx.ConnectionId)?.PlayerUid
                ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId);
            if (!ControlRoomAuth.IsMemberUid(sender) || !registration.Uids.Contains(sender, StringComparer.Ordinal)
                || _controlRoomAuth.IsBlocked(sender!))
                return new(false, "当前连接未在该房间就绪");
            if (registration.Settings is not { } settings) return new(false, "当前房间不是团购用途");
            if (request.EndFinalWait != null)
            {
                if (request.MainUids is not { Count: 0 } || request.RunWaitingTask || request.RunCompletionAction)
                    return new(false, "结束离线等待不能同时安排开轮");
                if (!_controlRoomSessions.TryGetValue(ctx.ConnectionId, out var session) || session.Group != group
                    || session.Stage != ControlRoomStage.Ready || session.PlayerUid != sender || _controlRoomAuth.IsBlocked(session.PlayerUid))
                    return new(false, "当前连接不能操作该房间");
                if (GetPurchaseRuntime(group) is not { } current) return new(false, "原团购批次已变化或记录暂不可读");
                return ScheduleManualPurchase(group, session.PlayerUid, request, registration.Uids, settings, players, current);
            }
            if (confirmedExecutors is { } confirmed && (request.MainUids is not { Count: > 0 and <= 64 } mains
                || string.IsNullOrWhiteSpace(request.OperationId) || request.ExpectedAttempts == null || confirmed.Count != mains.Count
                || confirmed.Any(t => t is null || !mains.Contains(t.Uid)) || confirmed.Select(t => t.Uid).Distinct().Count() != mains.Count))
                return new(false, "请重新确认团购主号的原执行端");
            var runtime = CurrentPurchaseRuntime(group, registration.Uids, settings);
            if (runtime == null) return new(false, _purchaseReadErrors.GetValueOrDefault(group)
                ?? "请先设置至少三个不同的占位小号，并保留至少一个主号");
            return ScheduleManualPurchase(group, sender!, request, registration.Uids, settings, players, runtime, confirmedExecutors);
        }
    }

    // 与进房、报名、停止和重置共用 _batchGate。此操作绝不建批，也不替离线成员发送停止。
    private PurchaseManualReply EndPurchaseFinalWait(string group, string sender, PurchaseFinalWait wait,
        List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        if (GetPurchaseRuntime(group) is not { } runtime || runtime.State.BatchId != wait.BatchId || runtime.State.IsTerminal)
            return new(false, "原团购批次已变化或结束");
        var snapshot = runtime.State.Snapshot();
        if (wait.MainUids is not { Count: > 0 } || !snapshot.PendingQueue.SequenceEqual(wait.MainUids, StringComparer.Ordinal)
            || snapshot.FinalOnlineDeadline != wait.WaitUntilUtc || snapshot.CurrentRound != null
            || runtime.Instructions.Values.Any(list => list.Any(IsPurchaseReleaseInstruction)))
            return new(false, "最终等待名单、截止时间或占位释放状态已变化，请重新核对");
        if (players.Any(p => p.Online && snapshot.PendingQueue.Contains(p.PlayerUid))
            || _controlRoomSessions.Values.Any(s => s.Group == group && !s.Observer && s.Stage == ControlRoomStage.Prepared
                && snapshot.PendingQueue.Contains(s.PlayerUid)))
            return new(false, "等待中的主号已连接或正在入房，已保留本批机会");

        var actions = runtime.State.EndFinalWait(wait.ConfirmationId, _roomManager.ControlUtcNow);
        if (actions.Count == 0) return new(false, "原离线等待已失效，请核对当前批次");
        foreach (var uid in snapshot.PendingQueue)
            runtime.Instructions.GetValueOrDefault(uid)?.RemoveAll(i => i.Kind is "ManualOnline" or "WaitingTask");
        LogPurchase(group, "", sender, $"人工结束本批离线等待 批次={snapshot.BatchId} 未执行={string.Join("、", snapshot.PendingQueue)}");
        ApplyPurchaseActions(group, runtime, actions, players);
        return new(true, "本批已结清，剩余离线主号记为未执行。小号收尾按原设置处理");
    }

    // 监控端沿现有已认证的房间监控连接读取用途和共享设置，只处理显式设置保存，
    // 不进入执行端报名、作业回报、指令消费或派工路径。
    private PurchaseSyncReply SyncPurchaseMonitor(GatewayHandlerContext ctx, PurchaseSyncRequest request)
    {
        var group = "CTRL_" + request.RoomCode;
        var uid = _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId);
        if (uid == null || !_roomManager.IsRemoteConnection(group, ctx.ConnectionId))
            return new(false, null, null, [], []);
        var registration = _controlRoomAuth.GetPurchaseRoom(request.RoomCode);
        if (!ControlRoomAuth.IsMemberUid(uid) || !registration.Uids.Contains(uid, StringComparer.Ordinal)
            || _controlRoomAuth.IsBlocked(uid)) return new(false, null, null, [], []);
        var players = _roomManager.GetControlRoomPlayers(group);
        // 监控读取只投影实际目录，不凭读取持久化房间用途或新台账。
        var settings = registration.Settings;
        if (settings == null && !registration.ExplicitlyDisabled && players.Any(HasActualPurchaseBinding))
            settings = new PurchaseRoomSettings([]);
        if (settings == null) return new(false, null, null, [], [], RoomPurposeConfirmed: registration.ExplicitlyDisabled,
            RoomType: registration.RoomType, RecoveryVersion: 1);
        var save = request.Settings != null && ValidPurchaseSettings(registration.Uids, request.Settings);
        if (save) settings = _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, true, request.Settings) ?? settings;
        var runtime = ApplyMonitorPurchaseSettings(group, registration.Uids, registration.Settings, settings, players, save);
        var error = _purchaseReadErrors.GetValueOrDefault(group);
        return new(true, settings, runtime == null ? null : PurchaseView(runtime, players), [], [], true,
            registration.RoomType, error == null ? null : new(false, BlockedReason: error), error == null ? null : false, 1);
    }

    private PurchaseRoomRuntime? ApplyMonitorPurchaseSettings(string group, string[] uids, PurchaseRoomSettings? previous,
        PurchaseRoomSettings settings, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players, bool edited)
    {
        var runtime = CurrentPurchaseRuntime(group, uids, settings,
            purposeChanged: previous == null, rolesEdited: PurchaseRolesEdited(previous, settings), readOnly: !edited);
        if (runtime != null && !runtime.State.IsTerminal && edited)
        {
            ApplyPurchaseActions(group, runtime, runtime.State.UpdateWaitSettings(PurchaseWaits(settings), _roomManager.ControlUtcNow), players);
            PersistPurchaseRoom(group, runtime);
        }
        return runtime;
    }

    private static bool HasActualPurchaseBinding(BgiCoordinatorServer.Models.ControlRoomPlayer player)
    {
        if (!player.Online) return false;
        var names = player.OnlineHoeingGroupNames;
        var types = player.OnlineHoeingGroupTypes;
        for (var i = 0; i < names.Count; i++)
        {
            if (types.Count > 0 && (i >= types.Count || types[i] != "group")) continue;
            if (!player.ConfigGroupTasksWithStatus.TryGetValue(names[i], out var tasks)) continue;
            foreach (var item in tasks)
            {
                var task = item is JsonElement element ? element : JsonSerializer.SerializeToElement(item, PurchaseJson);
                if (task.ValueKind == JsonValueKind.Object
                    && task.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.ValueEquals("狗粮团购")
                    && task.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("SoloTask"))
                    return true;
            }
        }
        return false;
    }

    // 与普通重置共用 _batchGate；断线目标保留原重置，重连后仅向唯一已认证执行端补发。
    private void ResetPurchaseTargets(string group, CoordinatedBatchResetResult reset, MemberCardResetGrant? webGrant = null)
    {
        var registration = _controlRoomAuth.GetPurchaseRoom(group[5..]);
        if (registration.Settings is not { } settings || CurrentPurchaseRuntime(group, registration.Uids, settings) is not { } runtime)
            return;
        var players = _roomManager.GetControlRoomPlayers(group);
        var state = runtime.State.Snapshot();
        var resetUids = reset.TargetUids.Distinct(StringComparer.Ordinal).Where(uid => runtime.ResetOnline.GetValueOrDefault(uid)?.ResetId != reset.ResetId
            && (state.Mains.Any(m => m.Uid == uid) || state.Holders.Any(h => h.Uid == uid))).ToArray();
        if (resetUids.Length == 0) return;
        var now = _roomManager.ControlUtcNow;
        foreach (var uid in resetUids)
        {
            var candidates = players.Where(p => p.PlayerUid == uid).ToArray();
            var online = candidates.Where(p => p.Online).ToArray();
            var player = online.Length == 1 ? online[0] : candidates.Length == 1 ? candidates[0] : null;
            // 占位小号恢复待命需要补办重置。离线主号只有原团购仍有执行责任时才需要本机复位。
            // 普通快捷批次另有物理清理授权，也不得因团购角色而遗漏。
            var localResetRequired = reset.OnlineAfterReset || online.Length > 0 || state.Holders.Any(h => h.Uid == uid)
                || HasPurchaseWork(state, uid)
                || state.Mains.Any(m => m.Uid == uid && m.Phase == MainPhase.Waiting
                    && (m.Registered || m.Manual || m.WaitingActionRequested))
                || HasPurchaseInstruction(runtime, uid, "CompletionAction")
                || HasPurchaseInstruction(runtime, uid, "ManualOnline")
                || HasPurchaseInstruction(runtime, uid, "ResetLocal")
                || !string.IsNullOrEmpty(reset.BatchId) && _controlBatches.GetValueOrDefault(group)?.HasUnsettledParticipant(uid) == true;
            runtime.Recovery.ManualReceipts.Remove(uid);
            runtime.Recovery.Completions.Remove(uid);
            runtime.Recovery.CompletionGenerations[uid] = 0;
            runtime.Recovery.WithdrawnHolders.Remove(uid);
            if (!HasPurchaseWork(state, uid)) runtime.Recovery.Owners.Remove(uid);
            runtime.ResetOnline[uid] = new(reset.ResetId, player?.ConnectionId ?? "", player?.ClientInstanceId ?? "",
                runtime.Generations.GetValueOrDefault(uid), player?.OnlineEventGeneration ?? 0,
                PurchaseClientInstanceId: runtime.GenerationClients.GetValueOrDefault(uid), LocalResetRequired: localResetRequired);
            if (!runtime.Instructions.TryGetValue(uid, out var pending)) runtime.Instructions[uid] = pending = [];
            pending.RemoveAll(i => i.Kind is "StopPurchase" or "CompletionAction" or "WaitingTask" or "ManualOnline"
                or "PrioritizeRound" or "BatchCompleted" or "ResetLocal");
            if (localResetRequired)
            {
                var confirmed = webGrant?.Executors.GetValueOrDefault(uid);
                pending.Add(new(reset.ResetId, "ResetLocal", "", RequestedAtUtc: now,
                    ResetBatchId: reset.BatchId, ResetGeneration: reset.Generation, OnlineAfterReset: reset.OnlineAfterReset)
                {
                    // 持久清理可随原执行端重连，但不能改派给相同 UID 的其他机器。
                    ConfirmedResetInstanceId = confirmed?.InstanceId,
                    ConfirmedResetMachineId = confirmed?.MachineId
                });
            }
        }
        _roomManager.DisarmOnlineEvents(group, resetUids);
        ApplyPurchaseActions(group, runtime, runtime.State.ResetMembers(resetUids, now), players);
        foreach (var uid in resetUids)
        {
            EnsurePurchaseReleaseInstruction(group, runtime, uid, players);
            runtime.Instructions.GetValueOrDefault(uid)?.RemoveAll(i => i.Kind == "StartRound"
                || i.Kind == "EndRound" && !IsPurchaseReleaseInstruction(i));
        }
        PersistPurchaseRoom(group, runtime);
    }

    private void EnsurePurchaseReleaseInstruction(string group, PurchaseRoomRuntime runtime, string uid,
        List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        var state = runtime.State.Snapshot();
        var round = state.OwnerOf(uid) ?? state.ActiveRounds.FirstOrDefault(r => r.MainUid == uid);
        var holding = round?.Holders.Any(p => p.Uid == uid && !p.PhysicallyReleased) == true;
        var main = state.Mains.FirstOrDefault(m => m.Uid == uid && m.Phase == MainPhase.Ending);
        var roundId = holding ? round!.RoundId : main?.RoundId;
        if (string.IsNullOrEmpty(roundId)) return;
        var pending = runtime.Instructions.GetValueOrDefault(uid);
        if (pending?.Any(i => i.RoundId == roundId && IsPurchaseReleaseInstruction(i)) == true) return;
        var start = pending?.Find(i => i.Kind == "StartRound" && i.RoundId == roundId);
        var startId = (holding ? runtime.HolderStartInstructions : runtime.MainStartInstructions).GetValueOrDefault(uid) ?? start?.Id;
        pending?.RemoveAll(i => i.RoundId == roundId && (i.Kind is "EndRound" or "StartRound" or "PrioritizeRound"));
        var names = runtime.RoundNames.GetValueOrDefault(roundId);
        var hostUid = holding ? round!.MainUid : uid;
        var context = start?.Context ?? new PurchaseContext(roundId, uid, hostUid, names
            ?? PurchaseRoundNames(group, new[] { hostUid }.Concat(round?.Holders.Select(h => h.Uid) ?? []), players));
        AddPurchaseInstruction(runtime, uid, "EndRound", roundId, context, reason: "manual_stop",
            supersededStartInstructionId: startId);
    }

    private void StopPurchaseTargets(string group, IEnumerable<string> targets, DateTime now)
    {
        var registration = _controlRoomAuth.GetPurchaseRoom(group[5..]);
        var requested = targets.ToHashSet(StringComparer.Ordinal);
        var all = requested.Contains("*");
        var stopped = registration.Uids.Where(uid => all || requested.Contains(uid)).ToArray();
        if (stopped.Length == 0 || registration.Settings is not { } settings) return;
        var runtime = GetPurchaseRuntime(group) ?? CurrentPurchaseRuntime(group, registration.Uids, settings);
        if (runtime == null) return;

        var players = _roomManager.GetControlRoomPlayers(group);
        var state = runtime.State.Snapshot();
        foreach (var uid in stopped)
        {
            var roundId = state.Mains.FirstOrDefault(m => m.Uid == uid && m.Phase != MainPhase.Settled)?.RoundId ?? "";
            if (state.OwnerOf(uid) is { } round)
                roundId = round.RoundId;
            runtime.Instructions.TryGetValue(uid, out var pending);
            // 未确认派工可能已送达。保留原轮上下文，执行端可核实占用或补报未启动。
            var original = pending?.FindLast(i => i.RoundId == roundId && (i.Kind is "StartRound" or "StopPurchase"));
            pending?.RemoveAll(i => i.Kind is "CompletionAction" or "WaitingTask" or "ManualOnline"
                or "StartRound" or "PrioritizeRound" or "StopPurchase");
            runtime.Recovery.ManualReceipts.Remove(uid);
            runtime.Recovery.Completions.Remove(uid);
            runtime.Recovery.CompletionGenerations[uid] = 0;
            if (state.Holders.Any(h => h.Uid == uid)) runtime.Recovery.WithdrawnHolders.Add(uid);
            var candidates = players.Where(p => p.PlayerUid == uid && p.Online).ToArray();
            var observed = candidates.FirstOrDefault(p => PurchaseOwnerMatches(runtime, state, p)
                && (candidates.Length == 1 || SamePurchaseSource(runtime, p)));
            var generation = runtime.Generations.GetValueOrDefault(uid);
            if (observed != null && observed.OnlineEventGeneration > 0
                && (!SamePurchaseSource(runtime, observed) || observed.OnlineEventGeneration > generation))
            {
                generation = observed.OnlineEventGeneration;
                runtime.RecordGeneration(observed, generation);
            }
            foreach (var instance in candidates.Where(p => p.OnlineEventGeneration > 0))
            {
                var source = PurchaseSource(instance);
                runtime.Recovery.HighestUsed[source] = Math.Max(runtime.Recovery.HighestUsed.GetValueOrDefault(source),
                    instance.OnlineEventGeneration);
            }
            var reset = runtime.ResetOnline.GetValueOrDefault(uid);
            AddPurchaseInstruction(runtime, uid, "StopPurchase", roundId, original?.Context, reason: "manual_stop",
                onlineGeneration: generation > 0 ? generation : null,
                supersededStartInstructionId: roundId.Length == 0 ? null : (runtime.HolderStartInstructions.GetValueOrDefault(uid)
                    ?? runtime.MainStartInstructions.GetValueOrDefault(uid)
                    ?? (original is { Kind: "StartRound" } ? original.Id : original?.SupersededStartInstructionId)),
                requestedAtUtc: now, supersededResetId: reset?.ResetId);
            if (reset != null) runtime.ResetOnline[uid] = reset with { AwaitingOnline = false };
            pending?.RemoveAll(i => i.Kind == "ResetLocal");
        }
        ApplyPurchaseActions(group, runtime, all ? runtime.State.Stop(now) : runtime.State.StopMembers(stopped, now), players);
        PersistPurchaseRoom(group, runtime);
    }

    private void WithdrawPurchaseMember(string group, string connectionId, int? generation = null, bool requireHolderRelease = false)
    {
        lock (_batchGate)
        {
            var room = GetPurchaseRuntime(group);
            if (room == null || room.State.IsTerminal && generation == null) return;
            var players = _roomManager.GetControlRoomPlayers(group);
            var player = players.FirstOrDefault(p => p.ConnectionId == connectionId);
            // 团购先于控制上线登记。旧控制代次的撤回可以成功，但不能取消已登记的更新团购意图。
            if (player == null || !PurchaseOwnerMatches(room, room.State.Snapshot(), player)
                || generation is { } stopped && (player.OnlineEventGeneration != stopped
                    || SamePurchaseSource(room, player) && room.Generations.GetValueOrDefault(player.PlayerUid) > stopped
                    || room.ResetOnline.GetValueOrDefault(player.PlayerUid) is { } reset && !IsAfterPurchaseReset(reset, player, stopped))) return;
            if (room.State.IsTerminal && generation is { } completing
                && room.Recovery.CompletionGenerations.GetValueOrDefault(player.PlayerUid) == completing) return;
            if (generation is { } cancelled && cancelled > 0)
            {
                var source = PurchaseSource(player);
                room.Recovery.HighestUsed[source] = Math.Max(room.Recovery.HighestUsed.GetValueOrDefault(source), cancelled);
            }
            if (generation is > 0 && room.State.Snapshot().Holders.Any(h => h.Uid == player.PlayerUid))
                room.Recovery.WithdrawnHolders.Add(player.PlayerUid);
            ApplyPurchaseActions(group, room, room.State.StopMember(player.PlayerUid, _roomManager.ControlUtcNow), players);
            if (requireHolderRelease) EnsurePurchaseReleaseInstruction(group, room, player.PlayerUid, players);
            PersistPurchaseRoom(group, room);
        }
    }

    // 调用方持有 _batchGate，观察时刻和整房执行端快照一起用于推进等待。
    private void UpdatePurchaseAvailability(string group, PurchaseRoomRuntime runtime, DateTime observedAtUtc)
    {
        var players = _roomManager.GetControlRoomPlayers(group);
        var online = AvailablePurchaseUids(runtime, players);
        ApplyPurchaseActions(group, runtime, runtime.State.SetAvailability(online, observedAtUtc), players);
        PersistPurchaseRoom(group, runtime);
    }

    private void ScanPurchaseWaits()
    {
        lock (_batchGate)
        {
            foreach (var (group, runtime) in _purchaseRooms.ToArray())
            {
                if (runtime.State.Started && !runtime.State.IsTerminal)
                    UpdatePurchaseAvailability(group, runtime, _roomManager.ControlUtcNow);
                else if (runtime.SavePending) PersistPurchaseRoom(group, runtime);
            }
        }
    }

    private static bool MatchesMainDispatch(PurchaseRoomRuntime runtime, string uid, PurchaseEvent evt, bool modern)
    {
        var state = runtime.State.Snapshot();
        if (!state.Mains.Any(m => m.Uid == uid && m.RoundId == evt.RoundId && m.Phase != MainPhase.Settled)) return false;
        if (evt.StartInstructionId is not { Length: > 0 }) return !modern && state.Holders.Count == 3;
        var id = runtime.MainStartInstructions.GetValueOrDefault(uid) ?? runtime.Instructions.GetValueOrDefault(uid)?
            .Find(i => i.RoundId == evt.RoundId && i.Kind == "StartRound")?.Id;
        return id == evt.StartInstructionId || id == null && !modern && state.Holders.Count == 3;
    }

    private void ApplyPurchaseEvent(string group, PurchaseRoomRuntime runtime, string uid, PurchaseEvent evt,
        DateTime now, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players, bool modern, bool exitProof)
    {
        var state = runtime.State.Snapshot();
        if (string.IsNullOrEmpty(evt.RoundId)) return;
        var isMain = state.Mains.Any(m => m.Uid == uid && m.RoundId == evt.RoundId);
        if (isMain && !MatchesMainDispatch(runtime, uid, evt, modern)) return;
        var pending = runtime.Instructions.GetValueOrDefault(uid);
        var release = pending?.Find(i => i.RoundId == evt.RoundId && IsPurchaseReleaseInstruction(i));
        var assigned = state.OwnerOf(uid);
        var needsHolderProof = !isMain && assigned is { MayHaveJoinedWorld: true }
            && (release != null || state.Mains.Any(m => m.RoundId == evt.RoundId && m.ResetAfterRelease)
                && assigned.Holders.Any(h => h.Uid == uid && h.WasPositioned));
        var key = evt.RoundId + ":" + uid;
        var visit = evt.Report?.Visit ?? 0;
        if (!isMain)
        {
            if (assigned?.RoundId != evt.RoundId) return;
            var current = runtime.HolderStartInstructions.GetValueOrDefault(uid);
            var exact = modern || needsHolderProof || state.Holders.Count > 3 || runtime.Recovery.Redispatched.Contains(key);
            if (exact && (string.IsNullOrEmpty(current) || evt.StartInstructionId != current)
                || current != null && evt.StartInstructionId is { Length: > 0 } supplied && supplied != current) return;
            var position = assigned.Holders.Single(h => h.Uid == uid);
            if (evt.Kind != "report" || exitProof) visit = position.Visit;
            else if (visit < position.Visit || visit > position.Visit && position.Visit != 0 && position.WasPositioned) return;
            else if (visit > position.Visit) runtime.ReleasedReports.Remove(key);
        }
        else if (release?.SupersededStartInstructionId is { } dispatched
            && evt.StartInstructionId is { Length: > 0 } observed && observed != dispatched) return;
        var report = evt.Report;
        EventKind? kind = null;
        var holderUid = report?.MemberUid ?? "";
        var seat = report?.Seat ?? 0;
        var reason = report?.Reason ?? evt.Reason ?? "";
        if (evt.Kind == "report" && report != null)
        {
            if (report.Phase == PurchasePhase.RouteStarted && report.Route != null
                && runtime.CompletedRoutes.GetValueOrDefault(key)?.Contains(report.Route) != true)
            {
                if (!runtime.RunningRoutes.TryGetValue(key, out var running)) runtime.RunningRoutes[key] = running = [];
                if (!running.Contains(report.Route)) running.Add(report.Route);
            }
            if (report.Phase == PurchasePhase.RouteCompleted && report.Route != null)
            {
                if (!runtime.CompletedRoutes.TryGetValue(key, out var complete)) runtime.CompletedRoutes[key] = complete = [];
                if (!complete.Contains(report.Route)) complete.Add(report.Route);
                runtime.RunningRoutes.GetValueOrDefault(key)?.Remove(report.Route);
            }
            if (report.Phase == PurchasePhase.Released && !isMain) runtime.ReleasedReports.Add(key);
            if (report.Phase is PurchasePhase.Completed or PurchasePhase.Partial or PurchasePhase.Failed or PurchasePhase.Cancelled)
                runtime.TerminalReports[key] = report;
            kind = report.Phase switch
            {
                PurchasePhase.HostReady when isMain => EventKind.HostReady,
                PurchasePhase.Joining or PurchasePhase.Releasing when !isMain && visit > 0 => EventKind.HolderRecovering,
                PurchasePhase.Positioning when !isMain => EventKind.HolderPositioning,
                PurchasePhase.Positioned when !isMain => EventKind.HolderPositioned,
                PurchasePhase.Recovering => isMain ? EventKind.HostRecovering : EventKind.HolderRecovering,
                PurchasePhase.Failed when !isMain => EventKind.HolderFailed,
                PurchasePhase.LeftWorld when !isMain => EventKind.HolderExitedWorld,
                PurchasePhase.Released when !isMain && runtime.Recovery.ExitedGroups.Contains(key) => EventKind.HolderReleased,
                // 先到的退队证明也必须归入本次 Visit。此时仍未核实作业退出，不能复用。
                PurchasePhase.Released when !isMain && visit > 0 => EventKind.HolderExitedWorld,
                PurchasePhase.Collecting when isMain && !string.IsNullOrEmpty(holderUid) => EventKind.HostReachedRegion,
                PurchasePhase.ReleaseRequested when isMain => string.IsNullOrEmpty(reason) ? EventKind.RegionHandoffComplete : EventKind.RegionInvalid,
                _ => null
            };
        }
        else if (evt.Kind is "groupCompleted" or "groupFailed" or "groupCancelled" or "groupNotStarted")
        {
            if (isMain)
            {
                var native = runtime.TerminalReports.GetValueOrDefault(key);
                // 旧单轮只上报到达原生节点和组终态。新版必须另有本派工的原生结果。
                var legacyCompletion = !modern && native == null && state.Holders.Count == 3
                    && state.Mains.Any(m => m.Uid == uid && m.Phase is MainPhase.Gathering or MainPhase.Collecting or MainPhase.Finishing);
                kind = evt.Kind switch
                {
                    "groupCancelled" => EventKind.HostCancelled,
                    "groupCompleted" when native?.Phase == PurchasePhase.Completed || legacyCompletion => EventKind.HostSucceeded,
                    _ when native?.Phase is PurchasePhase.Partial or PurchasePhase.Completed
                        || state.Mains.Any(m => m.Uid == uid && m.InvalidHolderUids.Count > 0) => EventKind.HostPartial,
                    _ => EventKind.HostFailed
                };
                if (string.IsNullOrEmpty(reason)) reason = native?.Reason ?? "";
                if (evt.Kind == "groupCompleted" && native == null && !legacyCompletion) reason = "配置组已结束，未收到本轮原生团购结果";
                if (evt.Kind == "groupFailed" && native?.Phase == PurchasePhase.Completed)
                    reason = "原生团购已完成，配置组未完成。" + reason;
            }
            else
            {
                // 两份证据可以乱序到达。已可能入世且需清理时，单独声称未启动不能替代原作业终态。
                var neverStarted = evt.Kind == "groupNotStarted" && !needsHolderProof
                    && assigned!.Holders.All(h => h.Uid != uid || !h.WasPositioned && h.Visit == 0);
                var native = runtime.TerminalReports.GetValueOrDefault(key);
                if (native?.Phase == PurchasePhase.Failed)
                {
                    runtime.Recovery.ExitedGroups.Add(key);
                    kind = EventKind.HolderFailed;
                }
                else
                {
                    if (evt.Kind != "groupNotStarted" || neverStarted) runtime.Recovery.ExitedGroups.Add(key);
                    kind = runtime.ReleasedReports.Contains(key) && runtime.Recovery.ExitedGroups.Contains(key)
                        || neverStarted || !modern && !needsHolderProof && assigned is { MayHaveJoinedWorld: false }
                        ? EventKind.HolderReleased : EventKind.HolderRecovering;
                }
            }
        }
        if (kind is { } actual)
        {
            ApplyPurchaseActions(group, runtime, runtime.State.ApplyRoundEvent(evt.RoundId, uid, actual, now, holderUid, seat, reason, visit,
                report?.ObservationId ?? 0, report?.Phase is PurchasePhase.Positioned or PurchasePhase.LeftWorld ? report.ObservedAfterUtc : null,
                actual == EventKind.HostReachedRegion ? report?.ObservedByUtc : null), players);
            if (release != null)
            {
                var remaining = runtime.State.Snapshot();
                var stillOwned = isMain ? remaining.Mains.Any(m => m.Uid == uid && m.RoundId == evt.RoundId && m.Phase != MainPhase.Settled)
                    : remaining.OwnerOf(uid) is { } active && active.RoundId == evt.RoundId
                        && active.Holders.Any(h => h.Uid == uid && !h.PhysicallyReleased);
                if (!stillOwned) pending!.Remove(release);
            }
        }
        if (!string.IsNullOrEmpty(reason)) LogPurchase(group, evt.RoundId, uid, reason);
    }

    private void ApplyPurchaseActions(string group, PurchaseRoomRuntime runtime,
        IReadOnlyList<ArtifactsGroupPurchaseAction> actions, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        foreach (var action in actions)
        {
            LogPurchase(group, action.RoundId, action.Uid, $"{action.Kind} 批次={action.BatchId}: {action.Reason}");
            if (action.Kind == ActionKind.BatchStarted)
            {
                runtime.BatchStartedAtUtc = _roomManager.ControlUtcNow;
                ObserveHolderPurchase(group, runtime.State.Snapshot(), false);
            }
            if (action.Kind is ActionKind.ManualOnline or ActionKind.RetryQueued)
            {
                BindPurchaseExecutor(runtime, action.Uid, players);
                runtime.Recovery.CompletionGenerations[action.Uid] = 0;
                // 原撤回仍在新手工上线之前交付，目标可先撤回旧代次再建立新的意图。
                if (action.Kind == ActionKind.ManualOnline && !HasPurchaseInstruction(runtime, action.Uid, "ManualOnline"))
                    AddPurchaseInstruction(runtime, action.Uid, "ManualOnline", "", requestedAtUtc: _roomManager.ControlUtcNow);
            }
            else if (action.Kind == ActionKind.PrioritizeRound)
            {
                if (!HasPurchaseInstruction(runtime, action.Uid, "PrioritizeRound"))
                    AddPurchaseInstruction(runtime, action.Uid, "PrioritizeRound", action.RoundId);
            }
            else if (action.Kind == ActionKind.StartRound)
            {
                var uids = new[] { action.MainUid }.Concat(action.HolderUids).ToArray();
                var names = runtime.RoundNames[action.RoundId] = PurchaseRoundNames(group, uids, players);
                var manual = runtime.State.Snapshot().Mains.Single(m => m.Uid == action.MainUid).Manual;
                // 开轮时固定主号模式。占位小号始终执行原站位流程。
                var shortRoutes = _controlRoomAuth.GetPurchaseRoom(group[5..]).Settings?.ShortRouteMode == true;
                foreach (var member in uids)
                {
                    BindPurchaseExecutor(runtime, member, players);
                    runtime.Recovery.CompletionGenerations[member] = 0;
                    if (runtime.Instructions.TryGetValue(member, out var pending))
                        pending.RemoveAll(i => i.Kind is "WaitingTask" or "StartRound");
                    AddPurchaseInstruction(runtime, member, "StartRound", action.RoundId,
                        new(action.RoundId, member, action.MainUid, names, shortRoutes && member == action.MainUid)
                        {
                            ExecutionRegistration = _controlRoomAuth.FreezeExecutionRules(group[5..], "purchase", true)?.Registration
                        },
                        manual: manual && member == action.MainUid, requestedAtUtc: _roomManager.ControlUtcNow);
                }
            }
            else if (action.Kind == ActionKind.RecoverHolder)
            {
                BindPurchaseExecutor(runtime, action.Uid, players);
                var key = action.RoundId + ":" + action.Uid;
                runtime.Recovery.Redispatched.Add(key);
                runtime.Recovery.ExitedGroups.Remove(key);
                runtime.ReleasedReports.Remove(key);
                runtime.TerminalReports.Remove(key);
                if (!runtime.RoundNames.TryGetValue(action.RoundId, out var names))
                {
                    var holders = runtime.State.Snapshot().ActiveRounds.Single(r => r.RoundId == action.RoundId).Holders;
                    names = runtime.RoundNames[action.RoundId] = PurchaseRoundNames(group,
                        new[] { action.MainUid }.Concat(holders.Select(h => h.Uid)), players);
                }
                AddPurchaseInstruction(runtime, action.Uid, "StartRound", action.RoundId, new(action.RoundId, action.Uid, action.MainUid, names),
                    requestedAtUtc: _roomManager.ControlUtcNow);
            }
            else if (action.Kind == ActionKind.StartWaitingTask)
                AddPurchaseInstruction(runtime, action.Uid, "WaitingTask", action.RoundId);
            // 连续全 B 等未开轮批次中，小号不能积累收尾，也不能在旧撤回仍有效时取得新的后动作。
            else if (action.Kind == ActionKind.CompletionAction && !HasPurchaseInstruction(runtime, action.Uid, "CompletionAction")
                && !HasCurrentPurchaseStop(runtime, action.Uid) && !runtime.Recovery.WithdrawnHolders.Contains(action.Uid))
            {
                var generation = runtime.Generations.GetValueOrDefault(action.Uid);
                runtime.Recovery.CompletionGenerations[action.Uid] = generation;
                if (runtime.Recovery.Owners.TryGetValue(action.Uid, out var owner))
                    runtime.Recovery.Completions[action.Uid] = owner;
                else if (runtime.GenerationClients.GetValueOrDefault(action.Uid) is { Length: > 0 } instance)
                    runtime.Recovery.Completions[action.Uid] = new(instance, "");
                AddPurchaseInstruction(runtime, action.Uid, "CompletionAction",
                    action.RoundId.Length == 0 ? action.BatchId : action.RoundId, reason: action.Reason,
                    runCompletionAction: action.RunCompletionAction, onlineGeneration: generation == 0 ? null : generation);
            }
            else if (action.Kind is ActionKind.EndRound or ActionKind.StopMain or ActionKind.StopHolder)
            {
                if (runtime.Instructions.TryGetValue(action.Uid, out var pending))
                    pending.RemoveAll(i => i.RoundId == action.RoundId && i.Kind == "PrioritizeRound");
                if (action.Kind != ActionKind.StopHolder && runtime.Rounds.TryGetValue(action.RoundId, out var ending))
                    runtime.Rounds[action.RoundId] = ending with { Snapshot = ending.Snapshot with { CollectionTimedOut = true } };
                AddPurchaseInstruction(runtime, action.Uid, "EndRound", action.RoundId, reason: action.Reason,
                    supersededStartInstructionId: action.Kind == ActionKind.StopHolder
                        ? runtime.HolderStartInstructions.GetValueOrDefault(action.Uid)
                        : runtime.MainStartInstructions.GetValueOrDefault(action.Uid));
            }
            else if (action.Kind == ActionKind.BatchCompleted)
            {
                var snapshot = runtime.State.Snapshot();
                foreach (var uid in snapshot.Mains.Where(m => m.Participating).Select(m => m.Uid).Concat(snapshot.Holders.Select(h => h.Uid)))
                    AddPurchaseInstruction(runtime, uid, "BatchCompleted", "", reason: action.Reason);
                runtime.BatchEndedAtUtc = _roomManager.ControlUtcNow;
                if (action.Reason != "manual_stop") ObserveHolderPurchase(group, snapshot, true);
                try { _controlRoomAuth.SavePurchaseHistory(new(group[5..], PurchaseView(runtime, players), runtime.BatchEndedAtUtc.Value), snapshot.PreviousMains); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                { _logger.LogWarning(ex, "团购房间 {Room} 历史保存失败，不影响任务结清", group); }
            }
        }
        var current = runtime.State.Snapshot();
        foreach (var main in current.Mains)
        {
            var ended = current.Ended || !main.Participating || main.Phase == MainPhase.Settled;
            if (runtime.Instructions.TryGetValue(main.Uid, out var pending))
                pending.RemoveAll(i => ended && i.Kind is ("ManualOnline" or "StartRound" or "PrioritizeRound")
                    || i.Kind == "WaitingTask" && (ended || main.Phase != MainPhase.Waiting || !main.Registered
                        || main.Manual && !main.RunWaitingTask));
            if (!ended || main.RetryAfterRelease != null || main.ResumeAfterRelease) continue;
            runtime.Recovery.Owners.Remove(main.Uid);
            runtime.Recovery.ManualReceipts.Remove(main.Uid);
        }
        foreach (var holder in current.Holders.Where(h => current.OwnerOf(h.Uid) == null))
        {
            runtime.Instructions.GetValueOrDefault(holder.Uid)?.RemoveAll(i => i.Kind == "StartRound");
            if (current.Ended || holder.Withdrawn || !holder.Registered) runtime.Recovery.Owners.Remove(holder.Uid);
        }
        RefreshPurchaseRound(runtime);
    }

    private Dictionary<string, string> PurchaseRoundNames(string group, IEnumerable<string> uids,
        List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        var configured = _controlRoomAuth.ReadGameNicknames(group[5..]);
        return uids.ToDictionary(uid => uid, uid => configured.GetValueOrDefault(uid)
            ?? players.FirstOrDefault(player => player.PlayerUid == uid)?.PlayerName ?? uid, StringComparer.Ordinal);
    }

    private static void AddPurchaseInstruction(PurchaseRoomRuntime runtime, string uid, string kind, string roundId,
        PurchaseContext? context = null, string? reason = null, bool? runCompletionAction = null, bool manual = false,
        int? onlineGeneration = null, string? supersededStartInstructionId = null, DateTimeOffset? requestedAtUtc = null,
        string? supersededResetId = null)
    {
        if (string.IsNullOrWhiteSpace(uid)) return;
        if (!runtime.Instructions.TryGetValue(uid, out var list)) runtime.Instructions[uid] = list = [];
        var instruction = new PurchaseInstruction(Guid.NewGuid().ToString("N"), kind, roundId, context, reason, runCompletionAction,
            manual, onlineGeneration, supersededStartInstructionId, requestedAtUtc, supersededResetId);
        if (kind == "StartRound" && context != null)
        {
            if (context.HostUid == uid) runtime.MainStartInstructions[uid] = instruction.Id;
            else
            {
                // 新占用已在房间锁内确认；原派工回执丢失时也不能重放旧轮启动。
                list.RemoveAll(i => i.Kind == "StartRound");
                runtime.HolderStartInstructions[uid] = instruction.Id;
            }
        }
        list.Add(instruction);
    }

    private void RefreshPurchaseRound(PurchaseRoomRuntime runtime)
    {
        var state = runtime.State.Snapshot();
        foreach (var round in state.ActiveRounds.Concat(runtime.State.ReleasedRounds.Values))
            ProjectRound(runtime, state, round, _roomManager.ControlUtcNow);
        runtime.State.ReleasedRounds.Clear();
    }

    private static void ProjectRound(PurchaseRoomRuntime runtime, ArtifactsGroupPurchaseSnapshot state,
        ArtifactsGroupPurchaseRoundSnapshot round, DateTime now)
    {
        var main = state.Mains.Concat(state.PreviousMains).First(m => m.RoundId == round.RoundId);
        var members = round.Holders.Select(h =>
        {
            return new PurchaseMember(h.Uid, h.Seat, h.Phase switch
            {
                HolderPhase.Positioned => PurchasePhase.Positioned,
                HolderPhase.Positioning => PurchasePhase.Positioning,
                HolderPhase.Recovering => PurchasePhase.Recovering,
                HolderPhase.Releasing => PurchasePhase.Releasing,
                HolderPhase.Released => PurchasePhase.Released,
                _ => PurchasePhase.Joining
            }, h.WasPositioned, h.Invalidated,
                h.Phase is HolderPhase.Releasing or HolderPhase.Released || state.Holders.Any(holder => holder.Uid == h.Uid && holder.Withdrawn),
                h.Phase == HolderPhase.Released, HandoffComplete: h.HandedOff, Visit: h.Visit,
                ObservationId: h.ObservationId, PositionedAtUtc: h.LastPositionedAtUtc,
                ExitPending: h.VisitExited && h.HandoffPendingSinceUtc != null);
        }).ToArray();
        var hostReady = main.Phase is MainPhase.Gathering or MainPhase.Collecting or MainPhase.Finishing;
        runtime.Rounds[round.RoundId] = new(round.RoundId, new(hostReady, members,
            main.Phase is MainPhase.Ending or MainPhase.Settled, ServerTimeUtc: now));
    }

    private void LogPurchase(string group, string round, string uid, string message)
    {
        using var scope = _logger.BeginScope(new RoomLogScopeSnapshot([group[5..]]));
        _logger.LogInformation("[狗粮团购] 房间 {Room} 轮次 {Round} 成员 {Uid} {Message}", group, round, uid, message);
    }

    private static PurchaseRoomView PurchaseView(PurchaseRoomRuntime runtime, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        var snapshot = runtime.State.Snapshot();
        string? TaskOf(string uid) => players.FirstOrDefault(p => p.PlayerUid == uid && p.Online && p.TaskStatusAvailable == true
            && p.TaskRunning && PurchaseOwnerMatches(runtime, snapshot, p))?.CurrentTaskName;
        var members = snapshot.Mains.Select(m => new PurchaseMemberView(m.Uid, "main", !snapshot.Started || !m.Participating ? "idle"
                : m.Phase == MainPhase.Settled ? m.Outcome.ToString() : m.Phase.ToString(), m.Participating ? m.Reason : null,
                m.Wholesale.ToString(), m.Participating && m.CompletionActionRequested, TaskOf(m.Uid),
                StartInstructionId: m.RoundId.Length == 0 ? null : runtime.MainStartInstructions.GetValueOrDefault(m.Uid),
                Participating: snapshot.Started && m.Participating, AttemptId: PurchaseAttempt(snapshot, m), Registered: m.Registered))
            .Concat(snapshot.Holders.Select(h =>
            {
                var position = snapshot.OwnerOf(h.Uid)?.Holders.First(p => p.Uid == h.Uid)
                    ?? snapshot.ActiveRounds.SelectMany(r => r.Holders).FirstOrDefault(p => p.Uid == h.Uid);
                var pending = !snapshot.Ended && snapshot.RetainAcceptedWork && h.PendingRegistrationGeneration > 0;
                var recovering = !snapshot.Ended && snapshot.RetainAcceptedWork && h.Registered && !h.Available;
                var status = position?.Phase.ToString() ?? (recovering || pending ? "recovering" : h.Registered ? "waiting" : "offline");
                return new PurchaseMemberView(h.Uid, "holder", status,
                    Reason: h.Withdrawn || runtime.Recovery.WithdrawnHolders.Contains(h.Uid) ? "manual_stop"
                        : pending ? "正在核对本次团购报名回执" : recovering ? "原报名仍有效，等待执行端或上线回执恢复" : null,
                    CompletionActionRequested: h.CompletionActionRequested, CurrentTask: TaskOf(h.Uid),
                    ReleaseConfirmed: position?.PhysicallyReleased == true,
                    StartInstructionId: position == null ? null : runtime.HolderStartInstructions.GetValueOrDefault(h.Uid),
                    Participating: h.Dispatched || h.CompletionActionRequested, Registered: h.Registered && !h.Withdrawn);
            })).ToArray();
        var recoveryDeadline = snapshot.ActiveRounds.SelectMany(r => r.Holders).Min(h => h.RecoveryDeadline);
        var releasing = snapshot.ActiveRounds.SelectMany(r => r.Holders).Where(h => h.Phase == HolderPhase.Releasing)
            .Select(h => h.Uid).ToArray();
        (DateTime? deadline, string? reason) = snapshot switch
        {
            _ when releasing.Length > 0 => ((DateTime?)null, "等待原轮释放：" + string.Join("、", releasing)),
            { HolderPreparationDeadline: { } waiting } => (waiting, "等待占位小号上线"),
            { HostPreparationDeadline: { } waiting } => (waiting, "等待本轮主号启动"),
            { MainOnlineDeadline: { } waiting } => (waiting, "等待当前主号上线"),
            { FinalOnlineDeadline: { } waiting } => (waiting, "最终等待主号 " + string.Join("、", snapshot.PendingQueue)),
            _ when recoveryDeadline != null => (recoveryDeadline, "集合恢复"),
            _ when snapshot.RetainAcceptedWork && !snapshot.Ended && snapshot.ActiveRounds.Any(r =>
                snapshot.Mains.Any(m => m.Uid == r.MainUid && m.Phase == MainPhase.Preparing) && !r.HostStarted)
                => ((DateTime?)null, "本轮已受理，等待执行环境就绪"),
            _ when snapshot.RetainAcceptedWork && !snapshot.Ended && (snapshot.SelectedMainUid.Length > 0
                || snapshot.ActiveRounds.Any(r => r.Holders.Any(h => h.Phase == HolderPhase.Recovering)))
                && snapshot.Holders.Any(h => h.PendingRegistrationGeneration > 0 || h.Registered && !h.Available)
                => ((DateTime?)null, "保留原团购请求，等待占位报名或执行端恢复"),
            _ => ((DateTime?)null, (string?)null)
        };
        var finalWait = snapshot is { Ended: false, CurrentRound: null, FinalOnlineDeadline: { } until, PendingQueue.Count: > 0 }
            ? new PurchaseFinalWait(snapshot.BatchId, until, snapshot.PendingQueue, runtime.State.FinalWaitConfirmationId) : null;
        return new(snapshot.BatchId, snapshot.CurrentRound?.MainUid, snapshot.Ended, members, deadline, reason,
            runtime.BatchStartedAtUtc, snapshot.CurrentRound?.RoundId, runtime.BatchEndedAtUtc, finalWait,
            snapshot.ActiveRounds.Select(r => new PurchaseActiveRound(r.RoundId, r.MainUid,
                r.Holders.Where(h => h.Phase != HolderPhase.Released).Select(h => h.Uid).ToArray())).ToArray())
        {
            PendingQueue = snapshot.Started && !snapshot.Ended ? snapshot.PendingQueue : []
        };
    }

    // 只为实时监控投影，绝不把下一批的登记结果覆写到已结批的历史成员上。
    private string? MonitorPurchaseReadiness(string group, PurchaseRoomRuntime room, PurchaseMemberView member,
        List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        var uid = member.Uid;
        if (HasPurchaseInstruction(room, uid, "ResetLocal")) return "resetPending";
        if (room.State.ResetReleasePending(uid) && room.ResetOnline.GetValueOrDefault(uid)?.AwaitingOnline == true)
            return "releasePending";
        if (HasCurrentPurchaseStop(room, uid)) return "withdrawn";
        var reset = room.ResetOnline.GetValueOrDefault(uid);
        if (reset?.AwaitingOnline == true) return member.Role == "holder" ? "awaitingOnline" : "idle";
        if (!room.State.IsTerminal) return null;
        if (HasPurchaseInstruction(room, uid, "CompletionAction")) return "completionPending";
        if (member.Role != "holder") return "idle";
        var connected = players.Where(p => p.Online && p.PlayerUid == uid).ToArray();
        if (connected.Length == 0) return "disconnected";
        if (connected.Length != 1) return "unknown";
        var player = connected[0];
        if (!RoomManager.HasLiveOnlineIntent(player, _roomManager.ControlUtcNow)
            || !_roomManager.HasOnlineReceipt(group, player.ConnectionId, player.OnlineEventGeneration)) return "withdrawn";
        return reset == null || IsAfterPurchaseReset(reset, player, player.OnlineEventGeneration)
            && room.Generations.GetValueOrDefault(uid) == player.OnlineEventGeneration
            && room.GenerationClients.GetValueOrDefault(uid) == player.ClientInstanceId ? "ready" : "awaitingOnline";
    }

    internal IReadOnlyDictionary<string, PurchaseRoomView> GetPurchaseRoomViews(
        Dictionary<(string Code, string Uid), string>? readiness = null)
    {
        lock (_batchGate)
        {
            var views = new Dictionary<string, PurchaseRoomView>(StringComparer.Ordinal);
            foreach (var registration in _controlRoomAuth.ReadRegistrations())
            {
                var code = registration.RoomCode;
                var purchase = _controlRoomAuth.GetPurchaseRoom(code);
                if (purchase.Settings is not { } settings) continue;
                var group = "CTRL_" + code;
                if (CurrentPurchaseRuntime(group, purchase.Uids, settings, readOnly: true) is not { } room) continue;
                var players = _roomManager.GetControlRoomPlayers(group);
                var view = views[code] = PurchaseView(room, players);
                if (readiness != null)
                    foreach (var member in view.Members)
                        if (MonitorPurchaseReadiness(group, room, member, players) is { } current)
                            readiness[(code, member.Uid)] = current;
            }
            return views;
        }
    }
}
