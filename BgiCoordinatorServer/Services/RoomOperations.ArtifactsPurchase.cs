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
    Dictionary<string, PurchaseReport>? TerminalReports = null, DateTime? BatchEndedAtUtc = null);

public sealed partial class RoomOperations
{
    private sealed class PurchaseRoomRuntime(ArtifactsGroupPurchaseState state)
    {
        public ArtifactsGroupPurchaseState State = state;
        public Dictionary<string, List<PurchaseInstruction>> Instructions = new(StringComparer.Ordinal);
        public Dictionary<string, PurchaseRoundView> Rounds = new(StringComparer.Ordinal);
        public Dictionary<string, int> Generations = new(StringComparer.Ordinal);
        public HashSet<string> ReleasedReports = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> CompletedRoutes = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> RunningRoutes = new(StringComparer.Ordinal);
        public Dictionary<string, PurchaseReport> TerminalReports = new(StringComparer.Ordinal);
        public DateTime? BatchStartedAtUtc;
        public DateTime? BatchEndedAtUtc;
        public string? LastSaved;
        public PurchaseSavedRoom Save() => new(State.Snapshot(), Instructions, Rounds, Generations,
            ReleasedReports, CompletedRoutes, RunningRoutes, BatchStartedAtUtc, TerminalReports, BatchEndedAtUtc);
        public static PurchaseRoomRuntime Restore(PurchaseSavedRoom saved) => new(ArtifactsGroupPurchaseState.Restore(saved.State))
        {
            Instructions = saved.Instructions, Rounds = saved.Rounds, Generations = saved.Generations,
            ReleasedReports = saved.ReleasedReports, CompletedRoutes = saved.CompletedRoutes, RunningRoutes = saved.RunningRoutes,
            BatchStartedAtUtc = saved.BatchStartedAtUtc, TerminalReports = saved.TerminalReports ?? new(StringComparer.Ordinal),
            BatchEndedAtUtc = saved.BatchEndedAtUtc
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
            if (!request.Binding && registration.Settings == null) return new(false, null, null, [], []);
            if (!request.Binding && request.BindingKnown && request.Settings == null && !PurchaseRoomBusy(group))
            {
                // 实际绑定改回普通任务时自动恢复原房间用途，历史批次仍独立保存。
                _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, false, null);
                return new(false, null, null, [], []);
            }
            // 房间正常绑定由用户保证；仅在实际绑定识别/明确设置时更新共享用途。
            var settings = request.Binding || request.Settings != null
                ? _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, true, request.Settings)
                : registration.Settings;
            if (settings == null) return new(false, null, null, [], []);
            var holders = settings.HolderUids;
            var mains = registration.Uids.Where(u => !holders.Contains(u, StringComparer.Ordinal)).ToArray();
            if (holders.Count != 3 || mains.Length != 4) return new(true, settings, null, [], []);
            var now = _roomManager.ControlUtcNow;
            var waits = new ArtifactsGroupPurchaseWaitSettings(settings.MainOnlineWaitSeconds, settings.FinalOnlineWaitSeconds,
                settings.HolderPreparationWaitSeconds, settings.GatheringRecoveryWaitSeconds);
            var runtime = GetPurchaseRuntime(group);
            if (runtime == null)
                _purchaseRooms[group] = runtime = new(new ArtifactsGroupPurchaseState(registration.Uids, mains, holders, waits));
            var acknowledged = request.Acknowledged ?? [];
            if (runtime.Instructions.TryGetValue(uid, out var pending))
                pending.RemoveAll(i => acknowledged.Contains(i.Id, StringComparer.Ordinal));
            var previousGeneration = runtime.Generations.GetValueOrDefault(uid);
            if (runtime.State.IsTerminal && mains.Contains(uid, StringComparer.Ordinal) && request.OnlineReady
                && request.OnlineGeneration > 0 && request.OnlineGeneration != previousGeneration)
            {
                // 一个新的明确主号上线请求建立新批；保留小号和完成动作的实际状态，不因心跳复活旧批。
                var old = runtime;
                _purchaseRooms[group] = runtime = new(new ArtifactsGroupPurchaseState(registration.Uids, mains, holders, waits))
                { Generations = new(old.Generations, StringComparer.Ordinal) };
                foreach (var holder in holders.Where(h => players.Any(p => p.PlayerUid == h && p.Online && p.OnlineReady)))
                    ApplyPurchaseActions(group, runtime, runtime.State.Register(holder, ArtifactsGroupPurchaseWholesale.Unknown, now), players);
            }
            // 团购个人结清/明确撤回后释放现有上线意图，不能让原切房入口继续等全房。
            if (!request.OnlineReady && request.OnlineGeneration > 0 && request.OnlineGeneration == previousGeneration)
            {
                _roomManager.DisarmOnlineEvents(group, [uid]);
                if (!runtime.State.IsTerminal)
                    ApplyPurchaseActions(group, runtime, runtime.State.StopMember(uid, now), players);
            }
            if (!runtime.State.IsTerminal)
            {
                ApplyPurchaseActions(group, runtime, runtime.State.SetAvailability(players.Where(p => p.Online).Select(p => p.PlayerUid), now), players);
                if (request.Settings != null)
                    ApplyPurchaseActions(group, runtime, runtime.State.UpdateWaitSettings(waits, now), players);
                if (request.OnlineReady && request.OnlineGeneration > 0 && request.OnlineGeneration != previousGeneration)
                {
                    runtime.Generations[uid] = request.OnlineGeneration;
                    var wholesale = request.BulkRoute switch { "A" => ArtifactsGroupPurchaseWholesale.A, "B" => ArtifactsGroupPurchaseWholesale.B, _ => ArtifactsGroupPurchaseWholesale.Unknown };
                    ApplyPurchaseActions(group, runtime, runtime.State.Register(uid, wholesale, now, explicitUserRequest: true), players);
                }
                foreach (var evt in request.Events ?? [])
                    ApplyPurchaseEvent(group, runtime, uid, evt, now, players);
                ApplyPurchaseActions(group, runtime, runtime.State.Tick(now), players);
            }
            RefreshPurchaseRound(runtime);
            PersistPurchaseRoom(group, runtime);
            return new(true, settings, PurchaseView(runtime, players),
                runtime.Instructions.GetValueOrDefault(uid)?.ToArray() ?? [], runtime.Rounds.Values.Select(view => view with
                {
                    Snapshot = view.Snapshot with
                    {
                        CompletedRoutes = runtime.CompletedRoutes.GetValueOrDefault(view.RoundId + ":" + uid),
                        UnconfirmedRoutes = runtime.RunningRoutes.GetValueOrDefault(view.RoundId + ":" + uid)
                    }
                }).ToArray());
        }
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
        // 绑定目录已随原成员状态上报时即可确认用途，不等待执行端稍后的团购同步。
        var settings = registration.Settings;
        if (settings == null && players.Any(HasActualPurchaseBinding))
            settings = _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, true, null);
        if (settings == null) return new(false, null, null, [], []);
        var runtime = GetPurchaseRuntime(group);
        if (request.Settings is { } edited)
        {
            settings = _controlRoomAuth.UpdatePurchaseRoom(request.RoomCode, true, edited) ?? settings;
            if (runtime != null && !runtime.State.IsTerminal)
            {
                var waits = new ArtifactsGroupPurchaseWaitSettings(settings.MainOnlineWaitSeconds, settings.FinalOnlineWaitSeconds,
                    settings.HolderPreparationWaitSeconds, settings.GatheringRecoveryWaitSeconds);
                ApplyPurchaseActions(group, runtime, runtime.State.UpdateWaitSettings(waits, _roomManager.ControlUtcNow), players);
                PersistPurchaseRoom(group, runtime);
            }
        }
        return new(true, settings, runtime == null ? null : PurchaseView(runtime, players), [], []);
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

    private void StopPurchaseTargets(string group, IEnumerable<string> targets)
    {
        if (GetPurchaseRuntime(group) is not { } runtime || runtime.State.IsTerminal) return;
        var players = _roomManager.GetControlRoomPlayers(group);
        var now = _roomManager.ControlUtcNow;
        var requested = targets.ToArray();
        if (requested.Contains("*")) ApplyPurchaseActions(group, runtime, runtime.State.Stop(now), players);
        else foreach (var uid in requested) ApplyPurchaseActions(group, runtime, runtime.State.StopMember(uid, now), players);
        PersistPurchaseRoom(group, runtime);
    }

    private void WithdrawPurchaseMember(string group, string connectionId)
    {
        lock (_batchGate)
        {
            var room = GetPurchaseRuntime(group);
            if (room == null || room.State.IsTerminal) return;
            var players = _roomManager.GetControlRoomPlayers(group);
            var player = players.FirstOrDefault(p => p.ConnectionId == connectionId);
            if (player == null) return;
            ApplyPurchaseActions(group, room, room.State.StopMember(player.PlayerUid, _roomManager.ControlUtcNow), players);
            PersistPurchaseRoom(group, room);
        }
    }

    private void ScanPurchaseWaits()
    {
        lock (_batchGate)
        {
            foreach (var (group, runtime) in _purchaseRooms.ToArray())
            {
                if (!runtime.State.Started || runtime.State.IsTerminal) continue;
                var players = _roomManager.GetControlRoomPlayers(group);
                var now = _roomManager.ControlUtcNow;
                ApplyPurchaseActions(group, runtime, runtime.State.SetAvailability(players.Where(p => p.Online).Select(p => p.PlayerUid), now), players);
                PersistPurchaseRoom(group, runtime);
            }
        }
    }

    private void ApplyPurchaseEvent(string group, PurchaseRoomRuntime runtime, string uid, PurchaseEvent evt,
        DateTime now, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        var state = runtime.State.Snapshot();
        var isMain = state.Mains.Any(m => m.Uid == uid && m.RoundId == evt.RoundId);
        if (!isMain && (state.CurrentRound?.RoundId != evt.RoundId || !state.Holders.Any(h => h.Uid == uid))) return;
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
                    Members = roundView.Snapshot.Members.Select(m => m.Uid == uid ? m with { Seat = seat, Phase = PurchasePhase.Positioning } : m).ToArray()
                } };
            }
            if (report.Phase == PurchasePhase.Released && !isMain) runtime.ReleasedReports.Add(key);
            if (report.Phase is PurchasePhase.Completed or PurchasePhase.Partial or PurchasePhase.Failed or PurchasePhase.Cancelled)
                runtime.TerminalReports[key] = report;
            kind = report.Phase switch
            {
                PurchasePhase.HostReady when isMain => EventKind.HostReady,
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
            if (isMain) kind = evt.Kind switch { "groupCompleted" => EventKind.HostSucceeded, "groupCancelled" => EventKind.HostCancelled,
                _ => runtime.TerminalReports.GetValueOrDefault(key)?.Phase == PurchasePhase.Partial
                    || state.Mains.Any(m => m.Uid == uid && m.InvalidHolderUids.Count > 0)
                    ? EventKind.HostPartial : EventKind.HostFailed };
            if (isMain && string.IsNullOrEmpty(reason)) reason = runtime.TerminalReports.GetValueOrDefault(key)?.Reason ?? "";
            else if (runtime.ReleasedReports.Contains(key) || evt.Kind == "groupNotStarted") kind = EventKind.HolderReleased;
            else if (evt.Kind != "groupCompleted") kind = EventKind.HolderRecovering;
        }
        if (kind is { } actual)
            ApplyPurchaseActions(group, runtime, runtime.State.ApplyRoundEvent(evt.RoundId, uid, actual, now, holderUid, seat, reason), players);
        if (!string.IsNullOrEmpty(reason)) LogPurchase(group, evt.RoundId, uid, reason);
    }

    private void ApplyPurchaseActions(string group, PurchaseRoomRuntime runtime,
        IReadOnlyList<ArtifactsGroupPurchaseAction> actions, List<BgiCoordinatorServer.Models.ControlRoomPlayer> players)
    {
        foreach (var action in actions)
        {
            LogPurchase(group, action.RoundId, action.Uid, $"{action.Kind} 批次={action.BatchId}: {action.Reason}");
            if (action.Kind == ActionKind.BatchStarted) runtime.BatchStartedAtUtc = _roomManager.ControlUtcNow;
            if (action.Kind == ActionKind.StartRound)
            {
                var uids = new[] { action.MainUid }.Concat(action.HolderUids).ToArray();
                var names = uids.ToDictionary(u => u, u => players.FirstOrDefault(p => p.PlayerUid == u)?.PlayerName ?? u);
                foreach (var member in uids)
                    AddPurchaseInstruction(runtime, member, "StartRound", action.RoundId, new(action.RoundId, member, action.MainUid, names));
            }
            else if (action.Kind == ActionKind.RecoverHolder)
            {
                runtime.ReleasedReports.Remove(action.RoundId + ":" + action.Uid);
                runtime.TerminalReports.Remove(action.RoundId + ":" + action.Uid);
                var holders = runtime.State.Snapshot().CurrentRound?.Holders.Select(h => h.Uid) ?? [];
                var names = new[] { action.MainUid }.Concat(holders).ToDictionary(u => u, u => players.FirstOrDefault(p => p.PlayerUid == u)?.PlayerName ?? u);
                AddPurchaseInstruction(runtime, action.Uid, "StartRound", action.RoundId, new(action.RoundId, action.Uid, action.MainUid, names));
            }
            else if (action.Kind == ActionKind.StartWaitingTask)
                AddPurchaseInstruction(runtime, action.Uid, "WaitingTask", action.RoundId);
            else if (action.Kind == ActionKind.CompletionAction)
                AddPurchaseInstruction(runtime, action.Uid, "CompletionAction", action.RoundId, reason: action.Reason);
            else if (action.Kind is ActionKind.EndRound or ActionKind.StopMain or ActionKind.StopHolder)
            {
                if (runtime.Rounds.TryGetValue(action.RoundId, out var current))
                    runtime.Rounds[action.RoundId] = current with { Snapshot = current.Snapshot with { CollectionTimedOut = true } };
                AddPurchaseInstruction(runtime, action.Uid, "EndRound", action.RoundId, reason: action.Reason);
            }
            else if (action.Kind == ActionKind.BatchCompleted)
            {
                foreach (var uid in runtime.State.Snapshot().Mains.Select(m => m.Uid).Concat(runtime.State.Snapshot().Holders.Select(h => h.Uid)))
                    AddPurchaseInstruction(runtime, uid, "BatchCompleted", "", reason: action.Reason);
                runtime.BatchEndedAtUtc = _roomManager.ControlUtcNow;
                try { _controlRoomAuth.SavePurchaseHistory(new(group[5..], PurchaseView(runtime, players), runtime.BatchEndedAtUtc.Value)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                { _logger.LogWarning(ex, "团购房间 {Room} 历史保存失败，不影响任务结清", group); }
            }
        }
        RefreshPurchaseRound(runtime);
    }

    private static void AddPurchaseInstruction(PurchaseRoomRuntime runtime, string uid, string kind, string roundId,
        PurchaseContext? context = null, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(uid)) return;
        if (!runtime.Instructions.TryGetValue(uid, out var list)) runtime.Instructions[uid] = list = [];
        list.Add(new(Guid.NewGuid().ToString("N"), kind, roundId, context, reason));
    }

    private static void RefreshPurchaseRound(PurchaseRoomRuntime runtime)
    {
        var state = runtime.State.Snapshot();
        var round = state.CurrentRound;
        foreach (var (id, view) in runtime.Rounds.ToArray())
        {
            if (id == round?.RoundId) continue;
            // 轮次模型只在真实三小号占用释放后才交棒；旧主号仍可继续收尾。
            var owner = state.Mains.FirstOrDefault(m => m.RoundId == id);
            runtime.Rounds[id] = view with { Snapshot = view.Snapshot with { Members = view.Snapshot.Members.Select(h => h with
            {
                Released = true, ReleaseRequested = true,
                RegionInvalid = h.RegionInvalid || owner?.InvalidHolderUids.Contains(h.Uid) == true
            }).ToArray() } };
        }
        if (round == null) return;
        var main = state.Mains.Single(m => m.Uid == round.MainUid);
        var oldMembers = runtime.Rounds.GetValueOrDefault(round.RoundId)?.Snapshot.Members;
        var members = round.Holders.Select(h =>
        {
            var old = oldMembers?.FirstOrDefault(m => m.Uid == h.Uid);
            return new PurchaseMember(h.Uid, h.Seat != 0 ? h.Seat : old?.Seat ?? 0, h.Phase switch
            {
                HolderPhase.Positioned => PurchasePhase.Positioned,
                HolderPhase.Recovering => PurchasePhase.Recovering,
                HolderPhase.Releasing => PurchasePhase.Releasing,
                HolderPhase.Released => PurchasePhase.Released,
                _ => old?.Phase == PurchasePhase.Positioning ? PurchasePhase.Positioning : PurchasePhase.Joining
            }, h.WasPositioned, h.Invalidated, h.Phase is HolderPhase.Releasing or HolderPhase.Released, h.Phase == HolderPhase.Released);
        }).ToArray();
        var timedOut = main.Phase == MainPhase.Ending || runtime.Rounds.GetValueOrDefault(round.RoundId)?.Snapshot.CollectionTimedOut == true;
        runtime.Rounds[round.RoundId] = new(round.RoundId, new(main.Phase is not MainPhase.Preparing, members, timedOut));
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
        var members = snapshot.Mains.Select(m => new PurchaseMemberView(m.Uid, "main", m.Phase == MainPhase.Settled ? m.Outcome.ToString() : m.Phase.ToString(), m.Reason,
                m.Wholesale.ToString(), m.CompletionActionRequested, TaskOf(m.Uid)))
            .Concat(snapshot.Holders.Select(h => new PurchaseMemberView(h.Uid, "holder", snapshot.CurrentRound?.Holders.FirstOrDefault(p => p.Uid == h.Uid)?.Phase.ToString() ?? (h.Withdrawn ? "offline" : h.Registered ? "waiting" : "offline"),
                CompletionActionRequested: h.CompletionActionRequested, CurrentTask: TaskOf(h.Uid)))).ToArray();
        var deadline = snapshot.HolderPreparationDeadline ?? snapshot.MainOnlineDeadline ?? snapshot.FinalOnlineDeadline
            ?? snapshot.CurrentRound?.Holders.Where(h => h.RecoveryDeadline.HasValue).Select(h => h.RecoveryDeadline).Min();
        var reason = snapshot.HolderPreparationDeadline.HasValue ? "等待占位小号上线" : snapshot.MainOnlineDeadline.HasValue ? "等待当前主号上线"
            : snapshot.FinalOnlineDeadline.HasValue ? "最后等待未上线主号" : deadline.HasValue ? "集合恢复" : null;
        return new(snapshot.BatchId, snapshot.CurrentRound?.MainUid, snapshot.Ended, members, deadline, reason,
            runtime.BatchStartedAtUtc, snapshot.CurrentRound?.RoundId, runtime.BatchEndedAtUtc);
    }

    internal IReadOnlyDictionary<string, PurchaseRoomView> GetPurchaseRoomViews()
    {
        lock (_batchGate)
        {
            var views = new Dictionary<string, PurchaseRoomView>(StringComparer.Ordinal);
            foreach (var registration in _controlRoomAuth.ReadRegistrations())
            {
                var code = registration.RoomCode;
                if (_controlRoomAuth.GetPurchaseRoom(code).Settings is null) continue;
                if (GetPurchaseRuntime("CTRL_" + code) is { } room) views[code] = PurchaseView(room, _roomManager.GetControlRoomPlayers("CTRL_" + code));
            }
            return views;
        }
    }
}
