using System.Text.Json;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;
using ActionKind = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseActionKind;
using MainPhase = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseMainPhase;

namespace BgiCoordinatorServer.Services;

// 作为原房间台账的可选字段保存。跨批保留人工裁决和各来源已用号，派工和退出证据仅属本批。
internal sealed record PurchaseManualDecision(string Request, PurchaseManualReply Reply);
internal sealed record PurchaseManualReceipt(string InstructionId, string Source, int Generation);
internal sealed record PurchaseExecutor(string InstanceId, string ConnectionId)
{
    public bool Matches(ControlRoomPlayer player) => InstanceId.Length > 0
        ? player.ClientInstanceId == InstanceId : player.ConnectionId == ConnectionId;
}

internal sealed class PurchaseRecovery
{
    public Dictionary<string, PurchaseManualDecision> Decisions { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> Stops { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> HighestUsed { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> ExcludedGeneration { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, PurchaseManualReceipt> ManualReceipts { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, PurchaseExecutor> Owners { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, PurchaseExecutor> Completions { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> CompletionGenerations { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> VersionedExecutors { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> ExitedGroups { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> Redispatched { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> WithdrawnHolders { get; init; } = new(StringComparer.Ordinal);

    public PurchaseRecovery ForNextBatch(bool purposeChanged) => new()
    {
        Decisions = Decisions, Stops = Stops, HighestUsed = HighestUsed, ExcludedGeneration = ExcludedGeneration,
        VersionedExecutors = VersionedExecutors,
        Completions = purposeChanged ? new(StringComparer.Ordinal) : Completions,
        CompletionGenerations = purposeChanged ? new(StringComparer.Ordinal) : CompletionGenerations,
        WithdrawnHolders = purposeChanged ? new(StringComparer.Ordinal) : WithdrawnHolders
    };
}

internal sealed record PendingPurchaseStop(string Key, string[] Targets, DateTime RequestedAt);

public sealed partial class RoomOperations
{
    private readonly Dictionary<string, HashSet<string>> _retiredPurchaseOperations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PendingPurchaseStop>> _pendingPurchaseStops = new(StringComparer.Ordinal);

    private readonly HashSet<string> _retiredPurchaseLoaded = new(StringComparer.Ordinal);

    private HashSet<string> RetiredOperations(string group)
    {
        if (!_retiredPurchaseOperations.TryGetValue(group, out var retired))
            _retiredPurchaseOperations[group] = retired = new(StringComparer.Ordinal);
        return retired;
    }

    private bool IsRetiredPurchaseOperation(string group, string key, bool stop = false)
    {
        var retired = RetiredOperations(group);
        if (!_retiredPurchaseLoaded.Contains(group))
        {
            try
            {
                retired.UnionWith(_controlRoomAuth.RetiredPurchaseOperations(group[5..]));
                _retiredPurchaseLoaded.Add(group);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "团购房间 {Room} 暂时无法核对已注销房间的操作号", group);
                if (!stop) return true;
            }
        }
        return retired.Contains(key);
    }

    private void RetirePurchaseRoom(string group)
    {
        // 重建不读取旧台账。重启后的旧操作号在首次人工操作时单独核对。
        var retired = RetiredOperations(group);
        if (_purchaseRooms.Remove(group, out var previous))
        {
            retired.UnionWith(previous.Recovery.Decisions.Keys);
            retired.UnionWith(previous.Recovery.Stops);
        }
        if (_pendingPurchaseStops.Remove(group, out var stops)) retired.UnionWith(stops.Select(stop => stop.Key));
        _retiredPurchaseLoaded.Remove(group);
        _purchaseReadErrors.Remove(group);
    }

    // 在任何撤回、托管取消或远程投递之前做一次裁决。相同命令换目标也不能重定向。
    private bool AcceptPurchaseStop(string group, string connectionId, RemoteCommand command)
    {
        if (!IsPurchaseRoom(group)) return true;
        var sender = _roomManager.GetUidByConnectionId(group, connectionId)
            ?? _roomManager.GetRemoteUidByConnectionId(group, connectionId);
        if (sender == null || _controlRoomAuth.IsBlocked(sender)) return false;
        var commandId = string.IsNullOrWhiteSpace(command.CommandId) ? Guid.NewGuid().ToString("N") : command.CommandId;
        var key = sender + "\0stop\0" + commandId;
        if (IsRetiredPurchaseOperation(group, key, stop: true)) return false;
        var registration = _controlRoomAuth.GetPurchaseRoom(group[5..]);
        var runtime = GetPurchaseRuntime(group) ?? CurrentPurchaseRuntime(group, registration.Uids, registration.Settings!);
        if (runtime != null) return runtime.Recovery.Stops.Add(key);
        // 暂不可读时仍把停止投给在线成员。恢复原台账后，先核对和撤销原目标再允许派工。
        if (!_pendingPurchaseStops.TryGetValue(group, out var stops))
            _pendingPurchaseStops[group] = stops = [.. _controlRoomAuth.ReadPurchaseStops(group[5..])];
        if (stops.Any(stop => stop.Key == key)) return false;
        stops.Add(new(key, command.Target.ToArray(), _roomManager.ControlUtcNow));
        SavePendingPurchaseStops(group, [.. stops]);
        return true;
    }

    private void SavePendingPurchaseStops(string group, PendingPurchaseStop[]? stops)
    {
        try { _controlRoomAuth.SavePurchaseStops(group[5..], stops); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "团购房间 {Room} 停止记录暂未写入登记，仍按内存中的停止执行", group);
        }
    }

    private void RestorePurchaseStops(string group, PurchaseRoomRuntime room)
    {
        var stops = _pendingPurchaseStops.GetValueOrDefault(group) ?? [.. _controlRoomAuth.ReadPurchaseStops(group[5..])];
        if (stops.Count == 0) return;
        _pendingPurchaseStops[group] = stops;
        foreach (var stop in stops)
            if (room.Recovery.Stops.Add(stop.Key)) StopPurchaseTargets(group, stop.Targets, stop.RequestedAt);
    }

    private static string PurchaseSource(ControlRoomPlayer player) => player.PlayerUid + "\0" +
        (player.ClientInstanceId.Length > 0 ? "i:" + player.ClientInstanceId : "c:" + player.ConnectionId);

    private static bool SamePurchaseSource(PurchaseRoomRuntime room, ControlRoomPlayer player) =>
        room.GenerationClients.GetValueOrDefault(player.PlayerUid) == player.ClientInstanceId
        && (player.ClientInstanceId.Length > 0 || room.Recovery.HighestUsed.ContainsKey(PurchaseSource(player)));

    private static bool HasPurchaseWork(ArtifactsGroupPurchaseSnapshot state, string uid) => state.OwnerOf(uid) != null
        || state.Mains.Any(m => m.Uid == uid && m.RoundId.Length > 0 && m.Phase != MainPhase.Settled);

    private static bool PurchaseOwnerMatches(PurchaseRoomRuntime room, ArtifactsGroupPurchaseSnapshot state,
        ControlRoomPlayer player)
    {
        var uid = player.PlayerUid;
        if (room.Recovery.Owners.TryGetValue(uid, out var owner)) return owner.Matches(player);
        // 旧单轮未保存派工实例时优先采用原登记来源，不能由重连来的另一台机器认领。
        return !HasPurchaseWork(state, uid) || !room.GenerationClients.ContainsKey(uid) || SamePurchaseSource(room, player);
    }

    private bool HasPurchaseReceiptForHolder(PurchaseRoomRuntime room, ControlRoomPlayer member) =>
        SamePurchaseSource(room, member) && member.OnlineEventGeneration == room.Generations.GetValueOrDefault(member.PlayerUid)
        && RoomManager.HasLiveOnlineIntent(member, _roomManager.ControlUtcNow);

    private HashSet<string> AvailablePurchaseUids(PurchaseRoomRuntime room, List<ControlRoomPlayer> players)
    {
        var state = room.State.Snapshot();
        var available = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidates in players.Where(p => p.Online).GroupBy(p => p.PlayerUid, StringComparer.Ordinal))
        {
            var uid = candidates.Key;
            if (PotMemberBusy(uid) || _controlRoomAuth.IsBlocked(uid)) continue;
            var candidatesForWork = candidates.Where(p => PurchaseOwnerMatches(room, state, p)).Take(2).ToArray();
            if (candidatesForWork.Length != 1 || candidates.Skip(1).Any() && !HasPurchaseWork(state, uid)) continue;
            var member = candidatesForWork[0];
            if (state.Holders.FirstOrDefault(h => h.Uid == uid) is { Registered: false, PendingRegistrationGeneration: > 0 } pending
                && pending.PendingRegistrationSource != PurchaseSource(member)) continue;
            if (state.OwnerOf(uid) == null && state.Holders.Any(h => h.Uid == uid && h.Registered)
                && (room.Recovery.VersionedExecutors.Contains(PurchaseSource(member))
                    || SamePurchaseSource(room, member) && member.OnlineEventGeneration > 0
                        && member.OnlineEventGeneration == room.Generations.GetValueOrDefault(uid))
                && !HasPurchaseReceiptForHolder(room, member)) continue;
            available.Add(uid);
        }
        return available;
    }

    private static void BindPurchaseExecutor(PurchaseRoomRuntime runtime, string uid, List<ControlRoomPlayer> players)
    {
        if (runtime.Recovery.Owners.ContainsKey(uid)) return;
        var online = players.Where(p => p.PlayerUid == uid && p.Online).Take(2).ToArray();
        if (online.Length == 1)
            runtime.Recovery.Owners[uid] = new(online[0].ClientInstanceId, online[0].ConnectionId);
    }

    // 从已持久化的尝试序列生成。结清后切换确认值，避免把迟到的候场修改解释成明确补跑。
    private static string PurchaseAttempt(ArtifactsGroupPurchaseSnapshot snapshot, ArtifactsGroupPurchaseMainSnapshot main)
    {
        if (!snapshot.Started || !main.Participating && main.RetryAfterRelease == null) return "";
        var index = snapshot.PreviousMains.Count(m => m.Uid == main.Uid) + 1;
        if (main.RetryAfterRelease != null) index++;
        var status = main.RetryAfterRelease != null ? "" : main.Phase switch
        {
            MainPhase.Settled => ":settled",
            MainPhase.Ending => ":ending",
            _ => ""
        };
        return $"{snapshot.BatchId}:{main.Uid}:{index}{status}";
    }

    private static string ManualSignature(PurchaseManualRequest request) => JsonSerializer.Serialize(new
    {
        Targets = (request.MainUids ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
        request.RunWaitingTask, request.RunCompletionAction, request.EndFinalWait,
        Expected = request.ExpectedAttempts?.OrderBy(item => item.Key, StringComparer.Ordinal)
    }, PurchaseJson);

    private static bool SameConfirmedRoomExecutor(ConfirmedRoomExecutor target, ControlRoomPlayer player) =>
        target.Uid == player.PlayerUid && target.InstanceId is { Length: > 0 } && target.InstanceId == player.ClientInstanceId
        && target.MachineId is { Length: > 0 } && target.MachineId == player.MachineId && target.ConnectionId == player.ConnectionId;

    private PurchaseManualReply ScheduleManualPurchase(string group, string sender, PurchaseManualRequest request,
        string[] uids, PurchaseRoomSettings settings, List<ControlRoomPlayer> players, PurchaseRoomRuntime room,
        IReadOnlyList<ConfirmedRoomExecutor>? confirmedExecutors = null)
    {
        var signature = ManualSignature(request);
        if (confirmedExecutors != null)
            signature += JsonSerializer.Serialize(confirmedExecutors.OrderBy(t => t.Uid, StringComparer.Ordinal), PurchaseJson);
        var operation = string.IsNullOrWhiteSpace(request.OperationId) ? null : sender + "\0" + request.OperationId;
        if (operation != null && room.Recovery.Decisions.TryGetValue(operation, out var original))
        {
            if (original.Request != signature) return new(false, "原操作的目标或选项不一致，未重新安排");
            if (room.SavePending) PersistPurchaseRoom(group, room);
            return original.Reply;
        }
        if (operation != null && IsRetiredPurchaseOperation(group, operation))
            return new(false, "原房间已重建，旧操作已失效");

        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        PurchaseManualReply Complete(bool accepted, string reason)
        {
            var reply = new PurchaseManualReply(accepted, reason, results);
            if (operation != null) room.Recovery.Decisions[operation] = new(signature, reply);
            return PersistPurchaseRoom(group, room) ? reply : reply with { Reason = reason + "，记录暂未保存，正在重试" };
        }

        if (request.EndFinalWait is { } wait)
        {
            var result = EndPurchaseFinalWait(group, sender, wait, players);
            return Complete(result.Accepted, result.Reason ?? "");
        }
        var snapshot = room.State.Snapshot();
        var requested = (request.MainUids ?? []).Where(uid => !string.IsNullOrWhiteSpace(uid)).ToHashSet(StringComparer.Ordinal);
        var targets = new List<string>();
        var running = 0;
        foreach (var uid in requested)
        {
            var main = snapshot.Mains.FirstOrDefault(m => m.Uid == uid);
            var online = players.Where(p => p.Online && p.PlayerUid == uid).Take(2).ToArray();
            if (main == null || !uids.Contains(uid, StringComparer.Ordinal) || _controlRoomAuth.IsBlocked(uid))
                results[uid] = "不是当前可操作的主号";
            else if (online.Length == 0) results[uid] = "目标不在线，未安排";
            else if (online.Length != 1) results[uid] = "有多个在线执行端，未安排";
            else if (confirmedExecutors != null && !SameConfirmedRoomExecutor(confirmedExecutors.Single(t => t.Uid == uid), online[0]))
                results[uid] = "原主号实例、机器或连接已变化，未安排";
            else if (!PurchaseOwnerMatches(room, snapshot, online[0])) results[uid] = "正在核对原执行端的任务，未改派";
            else if (PotMemberBusy(uid)) results[uid] = "正在执行罐子任务，未安排";
            else if (request.ExpectedAttempts != null && (!request.ExpectedAttempts.TryGetValue(uid, out var expected)
                || expected != PurchaseAttempt(snapshot, main))) results[uid] = "原待办已变化或已结束，未修改";
            else if (main.Phase is MainPhase.Gathering or MainPhase.Collecting or MainPhase.Finishing
                || main.Phase == MainPhase.Preparing && snapshot.ActiveRounds.Any(r => r.MainUid == uid && r.HostStarted))
            {
                results[uid] = "已在执行本轮，不重复启动";
                running++;
            }
            else targets.Add(uid);
        }

        if (targets.Count == 0)
            return Complete(running != 0, running != 0 ? "所选主号已在执行" : results.Values.FirstOrDefault() ?? "未选中实际在线的主号");
        if (room.State.IsTerminal)
        {
            if (!TryPurchaseRoles(uids, settings, out var mains, out var holders))
                return Complete(false, "请先设置至少三个不同的占位小号，并保留至少一个主号");
            room = NewPurchaseRuntime(group, uids, mains, holders, settings, room);
        }
        // 新的人为确认取代旧的未领取通知；同一操作重投已在函数入口返回首次裁决。
        if (operation != null)
            foreach (var uid in targets)
                if (room.Instructions.GetValueOrDefault(uid)?.RemoveAll(i => i.Kind == "ManualOnline") > 0)
                    room.Recovery.ManualReceipts.Remove(uid);
        var actions = room.State.RequestManual(targets, request.RunWaitingTask, request.RunCompletionAction,
            _roomManager.ControlUtcNow, AvailablePurchaseUids(room, players));
        ApplyPurchaseActions(group, room, actions, players);
        var current = room.State.Snapshot();
        var acceptedCount = 0;
        var pendingCount = 0;
        foreach (var uid in targets)
        {
            var action = actions.FirstOrDefault(a => a.Uid == uid
                && a.Kind is ActionKind.ManualOnline or ActionKind.RetryQueued or ActionKind.PrioritizeRound);
            if (action == null)
            {
                results[uid] = "原轮仍在执行或收尾，未另行安排";
                continue;
            }
            acceptedCount++;
            if (request.ExpectedAttempts != null)
            {
                // 新版确认窗口针对已看到的原尝试补跑，未发出的旧后继让位。已领取的旧后继还会在离房前核验。
                room.Instructions.GetValueOrDefault(uid)?.RemoveAll(i => i.Kind == "CompletionAction");
                room.Recovery.Completions.Remove(uid);
                room.Recovery.CompletionGenerations[uid] = 0;
            }
            if (action.Kind == ActionKind.RetryQueued) pendingCount++;
            var main = current.Mains.Single(m => m.Uid == uid);
            results[uid] = action.Kind switch
            {
                ActionKind.RetryQueued => "等待原轮占位释放或作业退出",
                ActionKind.PrioritizeRound => "本轮正在准备，不重复启动",
                _ when main.Registered => "已登记排队",
                _ => "已受理，等待执行端正式登记"
            };
        }
        var reason = pendingCount > 0 ? $"已安排 {acceptedCount} 个主号，其中 {pendingCount} 个等待原轮占位释放"
            : acceptedCount > 0 ? $"已安排 {acceptedCount} 个主号，等待实际派工" : results.Values.First();
        return Complete(acceptedCount + running > 0, reason);
    }
}
