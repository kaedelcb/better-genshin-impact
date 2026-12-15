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
    Dictionary<string, Dictionary<string, string>>? RoundNames = null);

// 上线序号只对产生它的执行端有意义。重置时的执行端可能已不同于原团购报名者。
internal sealed record PurchaseResetOnline(string ResetId, string ConnectionId, string ClientInstanceId,
    int PurchaseGeneration, int ControlGeneration, bool AwaitingOnline = true, string? PurchaseClientInstanceId = null);

public sealed partial class RoomOperations
{
    private sealed class PurchaseRoomRuntime(ArtifactsGroupPurchaseState state)
    {
        public ArtifactsGroupPurchaseState State = state;
        public Dictionary<string, List<PurchaseInstruction>> Instructions = new(StringComparer.Ordinal);
        public Dictionary<string, PurchaseRoundView> Rounds = new(StringComparer.Ordinal);
        public Dictionary<string, int> Generations = new(StringComparer.Ordinal);
        public Dictionary<string, string> GenerationClients = new(StringComparer.Ordinal);
        public void RecordGeneration(BgiCoordinatorServer.Models.ControlRoomPlayer player, int generation)
        {
            Generations[player.PlayerUid] = generation;
            GenerationClients[player.PlayerUid] = player.ClientInstanceId;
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
        public PurchaseSavedRoom Save() => new(State.Snapshot(), Instructions, Rounds, Generations,
            ReleasedReports, CompletedRoutes, RunningRoutes, BatchStartedAtUtc, TerminalReports, BatchEndedAtUtc,
            null, HolderStartInstructions, MainStartInstructions, ResetOnline, GenerationClients, RoundNames);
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
            ResetOnline = saved.ResetOnline ?? new(StringComparer.Ordinal)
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
            return group.StartsWith("CTRL_", StringComparison.Ordinal) && GetPurchaseRuntime(group) is { } room
                && room.State.Started && !room.State.IsTerminal;
        }
    }

    private PurchaseRoomRuntime? GetPurchaseRuntime(string group)
    {
        if (_purchaseRooms.TryGetValue(group, out var runtime)) return runtime;
        try
        {
            var saved = _controlRoomAuth.ReadPurchaseState(group[5..]);
            if (saved != null) return _purchaseRooms[group] = PurchaseRoomRuntime.Restore(saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { _logger.LogWarning(ex, "团购房间 {Room} 恢复记录读取失败", group); }
        return null;
    }

    private void PersistPurchaseRoom(string group, PurchaseRoomRuntime runtime)
    {
        try
        {
            var saved = runtime.Save();
            var json = JsonSerializer.Serialize(saved, PurchaseJson);
            if (json == runtime.LastSaved) return;
            _controlRoomAuth.SavePurchaseState(group[5..], saved);
            runtime.LastSaved = json;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { _logger.LogWarning(ex, "团购房间 {Room} 记录保存失败，继续当前执行", group); }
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
        PurchaseRoomSettings settings, PurchaseRoomRuntime? previous = null, bool preserveBatchCompleted = true)
    {
        var runtime = new PurchaseRoomRuntime(new ArtifactsGroupPurchaseState(uids, mains, holders, PurchaseWaits(settings)));
        if (previous != null)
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
        _purchaseRooms[group] = runtime;
        return runtime;
    }

    // 设置是长期绑定，真实批次冻结自己的角色。空闲时使用当前设置；不能返回改绑前的历史视图。
    private PurchaseRoomRuntime? CurrentPurchaseRuntime(string group, string[] uids, PurchaseRoomSettings settings,
        bool purposeChanged = false, bool rolesEdited = false)
    {
        var runtime = GetPurchaseRuntime(group);
        if (runtime is { State: { Started: true, IsTerminal: false } }) return runtime;
        if (!TryPurchaseRoles(uids, settings, out var mains, out var holders)) return null;
        var snapshot = runtime?.State.Snapshot();
        if (!purposeChanged && !rolesEdited && snapshot != null
            && snapshot.Mains.Select(m => m.Uid).SequenceEqual(mains)
            && snapshot.Holders.Select(h => h.Uid).SequenceEqual(holders)) return runtime;
        runtime = NewPurchaseRuntime(group, uids, mains, holders, settings, purposeChanged ? null : runtime);
        PersistPurchaseRoom(group, runtime);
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
                RoomPurposeConfirmed: confirmed, RoomType: registration.RoomType);
            if (registration.RoomType is ControlRoomType.Hoeing or ControlRoomType.Pot) return Ordinary(true);
            if (!request.Binding && registration.Settings == null) return Ordinary(registration.ExplicitlyDisabled);
            if (registration.RoomType == ControlRoomType.Auto && !request.Binding && request.BindingKnown
                && request.Settings == null && !PurchaseRoomBusy(group))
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
            if (runtime == null) return new(true, settings, null, [], [], RoomPurposeConfirmed: true, RoomType: registration.RoomType);
            var now = _roomManager.ControlUtcNow;
            var waits = PurchaseWaits(settings);
            var acknowledged = request.Acknowledged ?? [];
            runtime.Instructions.TryGetValue(uid, out var pending);
            var stop = pending?.Find(i => i.Kind == "StopPurchase");
            // 确认收到停止通知不能替代原轮作业/退队事实。保留同一条清理通知供重连核对。
            var uniqueExecutor = players.Count(p => p.Online && p.PlayerUid == uid) == 1;
            pending?.RemoveAll(i => acknowledged.Contains(i.Id, StringComparer.Ordinal) && !IsPurchaseReleaseInstruction(i)
                && (i.Kind != "ResetLocal" || uniqueExecutor));
            var previousGeneration = runtime.Generations.GetValueOrDefault(uid);
            var resetMain = runtime.State.AwaitingRegistrationAfterReset(uid);
            var reset = runtime.ResetOnline.GetValueOrDefault(uid);
            var awaitingResetOnline = reset is { AwaitingOnline: true };
            // 上线回执可能来自重置前已发出的登记。先确认本机处理了这条重置，再接受新上线。
            var online = request.OnlineReady && request.OnlineGeneration > 0
                && pending?.Any(i => i.Kind == "ResetLocal") != true;
            bool HasCurrentOnlineReceipt() => player.OnlineEventGeneration == request.OnlineGeneration
                && RoomManager.HasLiveOnlineIntent(player, now)
                && _roomManager.HasOnlineReceipt(group, ctx.ConnectionId, request.OnlineGeneration);
            // 助手先同步团购，再正式登记上线。重置须核对真实新登记，不能用旧计划或旧执行端代序号推断。
            if (reset is { AwaitingOnline: true })
                online = online && !request.AutomaticHolderOnline && !runtime.State.ResetReleasePending(uid)
                    && HasCurrentOnlineReceipt() && IsAfterPurchaseReset(reset, player, request.OnlineGeneration)
                    && players.Count(p => p.Online && p.PlayerUid == uid) == 1;
            else if (reset != null && !IsAfterPurchaseReset(reset, player, request.OnlineGeneration))
                online = false;
            else if (resetMain || runtime.State.RequiresFreshOnlineAfterCancel(uid))
                online = online && request.OnlineGeneration > previousGeneration && HasCurrentOnlineReceipt();
            else if (request.OnlineGeneration < previousGeneration && (runtime.State.RejoinedAfterReset(uid)
                || reset != null && !HasCurrentOnlineReceipt()
                || player.OnlineEventGeneration >= previousGeneration && RoomManager.HasLiveOnlineIntent(player, now)))
                online = false; // 迟到的旧上线不能把代次改回去，否则紧随其后的旧撤回会取消新报名。
            if (stop != null && request.AutomaticHolderOnline)
            {
                // 拒绝迟到的自动报名，同时解除这代已上报的上线；新批不能从房间在线状态把它复活。
                if (player.OnlineEventGeneration == request.OnlineGeneration)
                    _roomManager.DisarmOnlineEvents(group, [uid]);
                online = false;
            }
            else if (stop?.OnlineGeneration is { } stoppedGeneration)
                online = online && request.OnlineGeneration > stoppedGeneration;
            else if (stop != null)
            {
                // 停止时没有可核对的代次。只有当前连接有实际受理的上线回执才覆盖这条撤回。
                online = online && HasCurrentOnlineReceipt();
                if (online) pending!.Remove(stop);
            }
            // 旧轮取消终态先结清，下次同步再登记新代次，以免在旧轮仍占用时提前消费新意图。
            if (runtime.State.IsEndingCancelledRound(uid)) online = false;
            if (runtime.State.IsTerminal && TryPurchaseRoles(registration.Uids, settings, out var mains, out var holders)
                && mains.Contains(uid, StringComparer.Ordinal) && online && (request.OnlineGeneration != previousGeneration || awaitingResetOnline))
            {
                // 一个新的明确自动上线请求建立新批，使用当前主号名单，沿用小号有效意图恢复路径。
                runtime = NewPurchaseRuntime(group, registration.Uids, mains, holders, settings, runtime, preserveBatchCompleted: false);
                // 仍在收尾的小号会在确认原指令后自动重新报名，不能提前使用旧上线状态占位。
                foreach (var holder in holders.Where(h => !PotMemberBusy(h) && !HasPurchaseInstruction(runtime, h, "CompletionAction")
                    && !HasCurrentPurchaseStop(runtime, h) && runtime.ResetOnline.GetValueOrDefault(h)?.AwaitingOnline != true
                    && players.Any(p => p.PlayerUid == h && p.Online && p.OnlineReady)))
                    ApplyPurchaseActions(group, runtime, runtime.State.Register(holder, ArtifactsGroupPurchaseWholesale.Unknown, now), players);
            }
            else if (online && reset is { AwaitingOnline: true } && runtime.State.IsTerminal
                && runtime.State.Snapshot().Holders.Any(h => h.Uid == uid))
            {
                // 小号可先恢复待命，已结束批次仍保留原终态。下一批只采用当前已登记的真实上线。
                runtime.RecordGeneration(player, request.OnlineGeneration);
                runtime.ResetOnline[uid] = reset with { AwaitingOnline = false };
            }
            var manualPending = HasPurchaseInstruction(runtime, uid, "ManualOnline");
            // 内存回执可以推进当前已确认的上线，但不能删除重启后还需要重放的原人工指令。
            var liveManualAck = online && manualPending && request.LiveManualOnlineAcknowledged is { Count: > 0 } liveAcks
                && HasCurrentOnlineReceipt() && runtime.Instructions.GetValueOrDefault(uid)?.Any(i => i.Kind == "ManualOnline"
                    && liveAcks.Contains(i.Id, StringComparer.Ordinal)) == true;
            var retryAfterRelease = runtime.State.Snapshot().Mains.Any(m => m.Uid == uid
                && m.RetryAfterRelease is { OnlineAfterCancel: null });
            // 旧上线意图的 false 回执不能撤销尚未被目标消费的新手工请求；用户实际停止仍走原撤回入口。
            var newerOnline = player.OnlineEventGeneration > previousGeneration && RoomManager.HasLiveOnlineIntent(player, now);
            if (!resetMain && !awaitingResetOnline && !request.OnlineReady && request.OnlineGeneration > 0
                && request.OnlineGeneration == previousGeneration && !manualPending && !retryAfterRelease && !newerOnline)
            {
                _roomManager.DisarmOnlineEvents(group, [uid]);
                var registered = runtime.State.Snapshot();
                if (!runtime.State.IsTerminal && (registered.Mains.Any(m => m.Uid == uid && m.Registered)
                    || registered.Holders.Any(h => h.Uid == uid && h.Registered)))
                    ApplyPurchaseActions(group, runtime, runtime.State.StopMember(uid, now), players);
            }
            if (!runtime.State.IsTerminal)
            {
                // 同一份同步附带的已派工事实，优先于这次同步触发的等待超时。
                foreach (var evt in request.Events ?? [])
                    if ((evt.Kind == "groupStarted" || evt is { Kind: "report", Report.Phase: PurchasePhase.HostReady })
                        && MatchesMainDispatch(runtime, uid, evt))
                        runtime.State.ConfirmHostStarted(evt.RoundId, uid);
                ApplyPurchaseActions(group, runtime, runtime.State.SetAvailability(players.Where(p => p.Online && !PotMemberBusy(p.PlayerUid)).Select(p => p.PlayerUid), now), players);
                if (runtime.State.Snapshot().Waits != waits)
                    ApplyPurchaseActions(group, runtime, runtime.State.UpdateWaitSettings(waits, now), players);
                var snapshot = runtime.State.Snapshot();
                var manualRegistration = snapshot.Mains.Any(m => m.Uid == uid && m.Participating && m.Manual
                    && m.Phase == MainPhase.Waiting && !m.Registered);
                var holderRegistration = snapshot.Holders.Any(h => h.Uid == uid && !h.Registered && !h.Withdrawn);
                // 手工通知必须经目标本机建立/沿用上线意图后才登记；新批的占位小号也不能拿未消费的旧结清动作冒充准备完成。
                if (online && !PotMemberBusy(uid) && !HasPurchaseInstruction(runtime, uid, "CompletionAction")
                    && (!manualRegistration || !manualPending || liveManualAck)
                    && (request.OnlineGeneration != previousGeneration || manualRegistration || holderRegistration || awaitingResetOnline))
                {
                    runtime.RecordGeneration(player, request.OnlineGeneration);
                    var wholesale = request.BulkRoute switch { "A" => ArtifactsGroupPurchaseWholesale.A, "B" => ArtifactsGroupPurchaseWholesale.B, _ => ArtifactsGroupPurchaseWholesale.Unknown };
                    ApplyPurchaseActions(group, runtime, runtime.State.Register(uid, wholesale, now, explicitUserRequest: true), players);
                    if (reset is { AwaitingOnline: true })
                    {
                        var registered = runtime.State.Snapshot();
                        if (registered.Mains.Any(m => m.Uid == uid && m.Registered)
                            || registered.Holders.Any(h => h.Uid == uid && h.Registered && !h.Withdrawn))
                            runtime.ResetOnline[uid] = reset with { AwaitingOnline = false };
                    }
                }
                foreach (var evt in request.Events ?? [])
                    ApplyPurchaseEvent(group, runtime, uid, evt, now, players);
                ApplyPurchaseActions(group, runtime, runtime.State.Tick(now), players);
            }
            RefreshPurchaseRound(runtime);
            PersistPurchaseRoom(group, runtime);
            return new(true, settings, PurchaseView(runtime, players),
                runtime.Instructions.GetValueOrDefault(uid)?.Where(i => i.Kind != "ResetLocal" || uniqueExecutor).ToArray() ?? [],
                runtime.Rounds.Values.Select(view => view with
                {
                    Snapshot = view.Snapshot with
                    {
                        CompletedRoutes = runtime.CompletedRoutes.GetValueOrDefault(view.RoundId + ":" + uid),
                        UnconfirmedRoutes = runtime.RunningRoutes.GetValueOrDefault(view.RoundId + ":" + uid)
                    }
                }).ToArray(), RoomPurposeConfirmed: true, RoomType: registration.RoomType);
        }
    }

    internal PurchaseManualReply RequestManualArtifactsPurchase(GatewayHandlerContext ctx, PurchaseManualRequest request)
    {
        lock (_batchGate)
        {
            var group = "CTRL_" + request.RoomCode;
            var players = _roomManager.GetControlRoomPlayers(group);
            var registration = _controlRoomAuth.GetPurchaseRoom(request.RoomCode);
            var sender = players.FirstOrDefault(p => p.Online && p.ConnectionId == ctx.ConnectionId)?.PlayerUid
                ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId);
            if (!ControlRoomAuth.IsMemberUid(sender) || !registration.Uids.Contains(sender, StringComparer.Ordinal))
                return new(false, "当前连接未在该房间就绪");
            if (registration.Settings is not { } settings) return new(false, "当前房间不是团购用途");
            if (request.EndFinalWait is { } wait)
            {
                if (request.MainUids is not { Count: 0 } || request.RunWaitingTask || request.RunCompletionAction)
                    return new(false, "结束离线等待不能同时安排开轮");
                if (!_controlRoomSessions.TryGetValue(ctx.ConnectionId, out var session) || session.Group != group
                    || session.Stage != ControlRoomStage.Ready || session.PlayerUid != sender || _controlRoomAuth.IsBlocked(session.PlayerUid))
                    return new(false, "当前连接不能操作该房间");
                return EndPurchaseFinalWait(group, session.PlayerUid, wait, players);
            }
            var runtime = CurrentPurchaseRuntime(group, registration.Uids, settings);
            if (runtime == null) return new(false, "请先设置至少三个不同的占位小号，并保留至少一个主号");
            var online = players.Where(p => p.Online && !PotMemberBusy(p.PlayerUid)).Select(p => p.PlayerUid).ToHashSet(StringComparer.Ordinal);
            var requested = (request.MainUids ?? []).ToHashSet(StringComparer.Ordinal);
            var targets = runtime.State.Snapshot().Mains.Select(m => m.Uid)
                .Where(uid => requested.Contains(uid) && online.Contains(uid)).ToArray();
            if (targets.Length == 0) return new(false, "未选中实际在线的主号");
            if (runtime.State.IsTerminal)
            {
                // 旧批真实结清后明确再次启动属于新批；不改旧历史。
                if (!TryPurchaseRoles(registration.Uids, settings, out var mains, out var holders))
                    return new(false, "请先设置至少三个不同的占位小号，并保留至少一个主号");
                runtime = NewPurchaseRuntime(group, registration.Uids, mains, holders, settings, runtime);
            }
            var actions = runtime.State.RequestManual(targets, request.RunWaitingTask, request.RunCompletionAction,
                _roomManager.ControlUtcNow, online);
            ApplyPurchaseActions(group, runtime, actions, players);
            PersistPurchaseRoom(group, runtime);
            var accepted = actions.Where(a => a.Kind is ActionKind.ManualOnline or ActionKind.RetryQueued or ActionKind.PrioritizeRound).ToArray();
            if (accepted.Length == 0) return new(false, "所选主号仍有本轮任务正在执行或收尾");
            var pending = accepted.Count(a => a.Kind == ActionKind.RetryQueued);
            return new(true, pending == 0 ? $"已安排 {accepted.Length} 个主号，等待实际派工"
                : $"已安排 {accepted.Length} 个主号，其中 {pending} 个等待原轮占位释放");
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
        PersistPurchaseRoom(group, runtime);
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
        if (!ControlRoomAuth.IsMemberUid(uid) || !registration.Uids.Contains(uid, StringComparer.Ordinal))
            return new(false, null, null, [], []);
        var players = _roomManager.GetControlRoomPlayers(group);
        // 首次发现可以沿用原成员目录；明确改为普通用途后，不用尚未刷新的旧目录把它重新改回。
        var settings = registration.Settings;
        if (settings == null && !registration.ExplicitlyDisabled && players.Any(HasActualPurchaseBinding))
            settings = _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, true, null);
        if (settings == null) return new(false, null, null, [], [], RoomPurposeConfirmed: registration.ExplicitlyDisabled,
            RoomType: registration.RoomType);
        if (request.Settings is { } edited && ValidPurchaseSettings(registration.Uids, edited))
            settings = _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, true, edited) ?? settings;
        var runtime = ApplyMonitorPurchaseSettings(group, registration.Uids, registration.Settings, settings, players, request.Settings != null);
        return new(true, settings, runtime == null ? null : PurchaseView(runtime, players), [], [], RoomPurposeConfirmed: true,
            RoomType: registration.RoomType);
    }

    private PurchaseRoomRuntime? ApplyMonitorPurchaseSettings(string group, string[] uids, PurchaseRoomSettings? previous,
        PurchaseRoomSettings settings, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players, bool edited)
    {
        var runtime = CurrentPurchaseRuntime(group, uids, settings,
            purposeChanged: previous == null, rolesEdited: PurchaseRolesEdited(previous, settings));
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
    private void ResetPurchaseTargets(string group, CoordinatedBatchResetResult reset)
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
            runtime.ResetOnline[uid] = new(reset.ResetId, player?.ConnectionId ?? "", player?.ClientInstanceId ?? "",
                runtime.Generations.GetValueOrDefault(uid), player?.OnlineEventGeneration ?? 0,
                PurchaseClientInstanceId: runtime.GenerationClients.GetValueOrDefault(uid));
            if (!runtime.Instructions.TryGetValue(uid, out var pending)) runtime.Instructions[uid] = pending = [];
            pending.RemoveAll(i => i.Kind is "StopPurchase" or "CompletionAction" or "WaitingTask" or "ManualOnline"
                or "PrioritizeRound" or "BatchCompleted" or "ResetLocal");
            pending.Add(new(reset.ResetId, "ResetLocal", "", RequestedAtUtc: now,
                ResetBatchId: reset.BatchId, ResetGeneration: reset.Generation));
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
        var main = state.Mains.FirstOrDefault(m => m.Uid == uid && m is { ResetAfterRelease: true, Phase: MainPhase.Ending });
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
            var observed = players.Where(p => p.PlayerUid == uid).MaxBy(p => p.OnlineEventGeneration);
            var generation = runtime.Generations.GetValueOrDefault(uid);
            if (observed != null && observed.OnlineEventGeneration > generation)
            {
                generation = observed.OnlineEventGeneration;
                runtime.RecordGeneration(observed, generation);
            }
            var reset = runtime.ResetOnline.GetValueOrDefault(uid);
            AddPurchaseInstruction(runtime, uid, "StopPurchase", roundId, original?.Context, reason: "manual_stop",
                onlineGeneration: generation > 0 ? generation : null,
                supersededStartInstructionId: roundId.Length == 0 ? null : (runtime.HolderStartInstructions.GetValueOrDefault(uid)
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
            if (room == null || room.State.IsTerminal) return;
            var players = _roomManager.GetControlRoomPlayers(group);
            var player = players.FirstOrDefault(p => p.ConnectionId == connectionId);
            // 团购先于控制上线登记。旧控制代次的撤回可以成功，但不能取消已登记的更新团购意图。
            if (player == null || generation is { } stopped && (player.OnlineEventGeneration != stopped
                || room.Generations.GetValueOrDefault(player.PlayerUid) > stopped
                || room.ResetOnline.GetValueOrDefault(player.PlayerUid) is { } reset && !IsAfterPurchaseReset(reset, player, stopped))) return;
            ApplyPurchaseActions(group, room, room.State.StopMember(player.PlayerUid, _roomManager.ControlUtcNow), players);
            if (requireHolderRelease) EnsurePurchaseReleaseInstruction(group, room, player.PlayerUid, players);
            PersistPurchaseRoom(group, room);
        }
    }

    // 调用方持有 _batchGate，观察时刻和整房执行端快照一起用于推进等待。
    private void UpdatePurchaseAvailability(string group, PurchaseRoomRuntime runtime, DateTime observedAtUtc)
    {
        var players = _roomManager.GetControlRoomPlayers(group);
        var online = players.Where(p => p.Online && !PotMemberBusy(p.PlayerUid)).Select(p => p.PlayerUid);
        ApplyPurchaseActions(group, runtime, runtime.State.SetAvailability(online, observedAtUtc), players);
        PersistPurchaseRoom(group, runtime);
    }

    private void ScanPurchaseWaits()
    {
        lock (_batchGate)
        {
            foreach (var (group, runtime) in _purchaseRooms.ToArray())
            {
                if (!runtime.State.Started || runtime.State.IsTerminal) continue;
                UpdatePurchaseAvailability(group, runtime, _roomManager.ControlUtcNow);
            }
        }
    }

    private static bool MatchesMainDispatch(PurchaseRoomRuntime runtime, string uid, PurchaseEvent evt) =>
        evt.StartInstructionId is not { Length: > 0 } || !runtime.MainStartInstructions.TryGetValue(uid, out var id)
        || id == evt.StartInstructionId;

    private void ApplyPurchaseEvent(string group, PurchaseRoomRuntime runtime, string uid, PurchaseEvent evt,
        DateTime now, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        var state = runtime.State.Snapshot();
        if (string.IsNullOrEmpty(evt.RoundId)) return;
        var isMain = state.Mains.Any(m => m.Uid == uid && m.RoundId == evt.RoundId);
        if (isMain && !MatchesMainDispatch(runtime, uid, evt)) return;
        var pending = runtime.Instructions.GetValueOrDefault(uid);
        var release = pending?.Find(i => i.RoundId == evt.RoundId && IsPurchaseReleaseInstruction(i));
        var assigned = state.OwnerOf(uid);
        var needsHolderProof = !isMain && assigned is { MayHaveJoinedWorld: true }
            && (release != null || state.Mains.Any(m => m.RoundId == evt.RoundId && m.ResetAfterRelease)
                && assigned.Holders.Any(h => h.Uid == uid && h.WasPositioned));
        if (!isMain)
        {
            if (assigned?.RoundId != evt.RoundId) return;
            // 同轮可重派，人工清理已可能入队的作业必须核对当前派工身份和实际退队。
            if (runtime.HolderStartInstructions.TryGetValue(uid, out var current)
                && (needsHolderProof || state.Holders.Count > 3 || evt.StartInstructionId is { Length: > 0 }) && current != evt.StartInstructionId) return;
        }
        else if (release?.SupersededStartInstructionId is { } dispatched
            && evt.StartInstructionId is { Length: > 0 } observed && observed != dispatched) return;
        var report = evt.Report;
        EventKind? kind = null;
        var holderUid = report?.MemberUid ?? "";
        var seat = report?.Seat ?? 0;
        var reason = report?.Reason ?? evt.Reason ?? "";
        var key = evt.RoundId + ":" + uid;
        if (evt.Kind == "report" && report != null)
        {
            if (report.Phase == PurchasePhase.RouteStarted && report.Route != null)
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
            if (!isMain && report.Phase == PurchasePhase.Positioning && seat is >= 2 and <= 4
                && runtime.Rounds.TryGetValue(evt.RoundId, out var roundView))
            {
                // 小号在走占位路线之前先确认实际席位；不能把席位已知当成到位。
                runtime.Rounds[evt.RoundId] = roundView with { Snapshot = roundView.Snapshot with
                {
                    Members = roundView.Snapshot.Members.Select(m => m.Uid == uid && !m.WasPositioned
                        ? m with { Seat = seat, Phase = PurchasePhase.Positioning } : m).ToArray()
                } };
            }
            if (report.Phase == PurchasePhase.Released && !isMain) runtime.ReleasedReports.Add(key);
            if (report.Phase is PurchasePhase.Completed or PurchasePhase.Partial or PurchasePhase.Failed or PurchasePhase.Cancelled)
                runtime.TerminalReports[key] = report;
            kind = report.Phase switch
            {
                PurchasePhase.HostReady when isMain => EventKind.HostReady,
                PurchasePhase.Positioning when !isMain => EventKind.HolderPositioning,
                PurchasePhase.Positioned when !isMain => EventKind.HolderPositioned,
                PurchasePhase.Recovering => isMain ? EventKind.HostRecovering : EventKind.HolderRecovering,
                PurchasePhase.LeftWorld when !isMain => EventKind.HolderExitedWorld,
                PurchasePhase.Collecting when isMain && !string.IsNullOrEmpty(holderUid) => EventKind.HostReachedRegion,
                PurchasePhase.ReleaseRequested when isMain => string.IsNullOrEmpty(reason) ? EventKind.RegionHandoffComplete : EventKind.RegionInvalid,
                _ => null
            };
        }
        else if (evt.Kind is "groupCompleted" or "groupFailed" or "groupCancelled" or "groupNotStarted")
        {
            if (isMain)
            {
                kind = evt.Kind switch { "groupCompleted" => EventKind.HostSucceeded, "groupCancelled" => EventKind.HostCancelled,
                    _ => runtime.TerminalReports.GetValueOrDefault(key)?.Phase == PurchasePhase.Partial
                        || state.Mains.Any(m => m.Uid == uid && m.InvalidHolderUids.Count > 0)
                        ? EventKind.HostPartial : EventKind.HostFailed };
                if (string.IsNullOrEmpty(reason)) reason = runtime.TerminalReports.GetValueOrDefault(key)?.Reason ?? "";
            }
            else if (runtime.ReleasedReports.Contains(key)
                || !needsHolderProof && (evt.Kind == "groupNotStarted" || assigned is { MayHaveJoinedWorld: false }))
                kind = EventKind.HolderReleased;
            else kind = EventKind.HolderRecovering; // 成功的配置组终态同样不能代替真实退队。
        }
        if (kind is { } actual)
        {
            ApplyPurchaseActions(group, runtime, runtime.State.ApplyRoundEvent(evt.RoundId, uid, actual, now, holderUid, seat, reason), players);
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
            if (action.Kind == ActionKind.ManualOnline)
            {
                // 原撤回仍在新手工上线之前交付，目标可先撤回旧代次再建立新的意图。
                if (!HasPurchaseInstruction(runtime, action.Uid, "ManualOnline"))
                    AddPurchaseInstruction(runtime, action.Uid, "ManualOnline", "");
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
                    if (runtime.Instructions.TryGetValue(member, out var pending))
                        pending.RemoveAll(i => i.Kind == "WaitingTask");
                    AddPurchaseInstruction(runtime, member, "StartRound", action.RoundId,
                        new(action.RoundId, member, action.MainUid, names, shortRoutes && member == action.MainUid),
                        manual: manual && member == action.MainUid);
                }
            }
            else if (action.Kind == ActionKind.RecoverHolder)
            {
                runtime.ReleasedReports.Remove(action.RoundId + ":" + action.Uid);
                runtime.TerminalReports.Remove(action.RoundId + ":" + action.Uid);
                if (!runtime.RoundNames.TryGetValue(action.RoundId, out var names))
                {
                    var holders = runtime.State.Snapshot().ActiveRounds.Single(r => r.RoundId == action.RoundId).Holders;
                    names = runtime.RoundNames[action.RoundId] = PurchaseRoundNames(group,
                        new[] { action.MainUid }.Concat(holders.Select(h => h.Uid)), players);
                }
                AddPurchaseInstruction(runtime, action.Uid, "StartRound", action.RoundId, new(action.RoundId, action.Uid, action.MainUid, names));
            }
            else if (action.Kind == ActionKind.StartWaitingTask)
                AddPurchaseInstruction(runtime, action.Uid, "WaitingTask", action.RoundId);
            // 连续全 B 等未开轮批次中，小号不能积累收尾，也不能在旧撤回仍有效时取得新的后动作。
            else if (action.Kind == ActionKind.CompletionAction && !HasPurchaseInstruction(runtime, action.Uid, "CompletionAction")
                && !HasCurrentPurchaseStop(runtime, action.Uid))
                AddPurchaseInstruction(runtime, action.Uid, "CompletionAction",
                    action.RoundId.Length == 0 ? action.BatchId : action.RoundId, reason: action.Reason,
                    runCompletionAction: action.RunCompletionAction);
            else if (action.Kind is ActionKind.EndRound or ActionKind.StopMain or ActionKind.StopHolder)
            {
                if (runtime.Instructions.TryGetValue(action.Uid, out var pending))
                    pending.RemoveAll(i => i.RoundId == action.RoundId && i.Kind == "PrioritizeRound");
                if (action.Kind != ActionKind.StopHolder && runtime.Rounds.TryGetValue(action.RoundId, out var ending))
                    runtime.Rounds[action.RoundId] = ending with { Snapshot = ending.Snapshot with { CollectionTimedOut = true } };
                AddPurchaseInstruction(runtime, action.Uid, "EndRound", action.RoundId, reason: action.Reason,
                    supersededStartInstructionId: action.Kind == ActionKind.StopHolder
                        ? runtime.HolderStartInstructions.GetValueOrDefault(action.Uid) : null);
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
        // 未派工手工项明确撤回/超时后不再通知上线；改勾选仅影响尚未送出的等待任务，不停止已在本机执行的工作。
        foreach (var main in runtime.State.Snapshot().Mains.Where(m => m.Manual))
            if (runtime.Instructions.TryGetValue(main.Uid, out var pending))
                pending.RemoveAll(i => i.Kind == "ManualOnline" && main.Phase == MainPhase.Settled
                    || i.Kind == "WaitingTask" && (!main.RunWaitingTask || main.Phase == MainPhase.Settled));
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

    private static void RefreshPurchaseRound(PurchaseRoomRuntime runtime)
    {
        var state = runtime.State.Snapshot();
        foreach (var round in state.ActiveRounds.Concat(runtime.State.ReleasedRounds.Values))
            ProjectRound(runtime, state, round);
        runtime.State.ReleasedRounds.Clear();
    }

    private static void ProjectRound(PurchaseRoomRuntime runtime, ArtifactsGroupPurchaseSnapshot state,
        ArtifactsGroupPurchaseRoundSnapshot round)
    {
        var main = state.Mains.Concat(state.PreviousMains).First(m => m.RoundId == round.RoundId);
        var oldMembers = runtime.Rounds.GetValueOrDefault(round.RoundId)?.Snapshot.Members;
        var members = round.Holders.Select(h =>
        {
            var old = oldMembers?.FirstOrDefault(m => m.Uid == h.Uid);
            return new PurchaseMember(h.Uid, h.Seat != 0 ? h.Seat : old?.Seat ?? 0, h.Phase switch
            {
                HolderPhase.Positioned => PurchasePhase.Positioned,
                HolderPhase.Positioning => PurchasePhase.Positioning,
                HolderPhase.Recovering => PurchasePhase.Recovering,
                HolderPhase.Releasing => PurchasePhase.Releasing,
                HolderPhase.Released => PurchasePhase.Released,
                _ => old?.Phase == PurchasePhase.Positioning ? PurchasePhase.Positioning : PurchasePhase.Joining
            }, h.WasPositioned, h.Invalidated,
                h.Phase is HolderPhase.Releasing or HolderPhase.Released || state.Holders.Any(holder => holder.Uid == h.Uid && holder.Withdrawn),
                h.Phase == HolderPhase.Released, HandoffComplete: h.HandedOff);
        }).ToArray();
        var hostReady = main.Phase is MainPhase.Gathering or MainPhase.Collecting or MainPhase.Finishing;
        runtime.Rounds[round.RoundId] = new(round.RoundId, new(hostReady, members, main.Phase == MainPhase.Ending));
    }

    private void LogPurchase(string group, string round, string uid, string message)
    {
        using var scope = _logger.BeginScope(new RoomLogScopeSnapshot([group[5..]]));
        _logger.LogInformation("[狗粮团购] 房间 {Room} 轮次 {Round} 成员 {Uid} {Message}", group, round, uid, message);
    }

    private static PurchaseRoomView PurchaseView(PurchaseRoomRuntime runtime, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        var snapshot = runtime.State.Snapshot();
        string? TaskOf(string uid) => players.FirstOrDefault(p => p.PlayerUid == uid && p.Online && p.TaskStatusAvailable == true && p.TaskRunning)?.CurrentTaskName;
        var members = snapshot.Mains.Select(m => new PurchaseMemberView(m.Uid, "main", !m.Participating ? "idle"
                : m.Phase == MainPhase.Settled ? m.Outcome.ToString() : m.Phase.ToString(), m.Participating ? m.Reason : null,
                m.Wholesale.ToString(), m.Participating && m.CompletionActionRequested, TaskOf(m.Uid)))
            .Concat(snapshot.Holders.Select(h =>
            {
                var position = snapshot.OwnerOf(h.Uid)?.Holders.First(p => p.Uid == h.Uid)
                    ?? snapshot.ActiveRounds.SelectMany(r => r.Holders).FirstOrDefault(p => p.Uid == h.Uid);
                return new PurchaseMemberView(h.Uid, "holder", position?.Phase.ToString() ?? (h.Registered ? "waiting" : "offline"),
                    CompletionActionRequested: h.CompletionActionRequested, CurrentTask: TaskOf(h.Uid),
                    ReleaseConfirmed: position?.PhysicallyReleased == true,
                    StartInstructionId: position == null ? null : runtime.HolderStartInstructions.GetValueOrDefault(h.Uid));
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
            _ => ((DateTime?)null, (string?)null)
        };
        var finalWait = snapshot is { Ended: false, CurrentRound: null, FinalOnlineDeadline: { } until, PendingQueue.Count: > 0 }
            ? new PurchaseFinalWait(snapshot.BatchId, until, snapshot.PendingQueue, runtime.State.FinalWaitConfirmationId) : null;
        return new(snapshot.BatchId, snapshot.CurrentRound?.MainUid, snapshot.Ended, members, deadline, reason,
            runtime.BatchStartedAtUtc, snapshot.CurrentRound?.RoundId, runtime.BatchEndedAtUtc, finalWait,
            snapshot.ActiveRounds.Select(r => new PurchaseActiveRound(r.RoundId, r.MainUid,
                r.Holders.Where(h => h.Phase != HolderPhase.Released).Select(h => h.Uid).ToArray())).ToArray());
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
                if (CurrentPurchaseRuntime(group, purchase.Uids, settings) is not { } room) continue;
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
