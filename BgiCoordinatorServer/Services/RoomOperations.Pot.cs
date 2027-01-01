using System.Collections.Immutable;
using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private const string PotStorageError = "罐子记录无法读写，已暂停派工和开采，请核对服务端存储后重试";
    private const string PotNotConfigured = "罐子房间尚未配置，请在管理房间保存罐子设置";
    private PotLedger? _potLedger;
    private bool _potStopPending;
    private PotLedger Pots => _potLedger ??= _controlRoomAuth.ReadPotLedger();
    private DateOnly PotDay => DateOnly.FromDateTime(_roomManager.ControlUtcNow.AddHours(8 - 4));
    private static bool IsPotStorageError(Exception e) => e is IOException or UnauthorizedAccessException or JsonException;
    private static string PotInstance(ControlRoomPlayer player) => string.IsNullOrWhiteSpace(player.ClientInstanceId)
        ? "connection:" + player.ConnectionId : "instance:" + player.ClientInstanceId;
    private bool SupportsPot(string connection) => _capabilityLookup?.Supports(connection, GatewayProtocol.PotCapability) == true;

    internal bool IsPotRoom(string group) => group.StartsWith("CTRL_", StringComparison.Ordinal)
        && _controlRoomAuth.GetPurchaseRoom(group[5..]).RoomType == ControlRoomType.Pot;

    private PotRoomState? CurrentPot(string code) => _controlRoomAuth.GetHostLaunchScope(code) is { } scope
        ? Pots.Rooms.GetValueOrDefault(scope) : null;

    internal PotRoomSettings? ReadPotSettings(string code)
    {
        lock (_batchGate)
            return IsPotRoom("CTRL_" + code) ? CopyPotSettings(CurrentPot(code)?.Settings) : null;
    }

    private static PotRoomSettings CopyPotSettings(PotRoomSettings? settings) =>
        settings == null ? new([]) : settings with { HolderUids = [.. settings.HolderUids] };

    internal bool PotRoomBusy(string group)
    {
        lock (_batchGate)
        {
            if (!IsPotRoom(group)) return false;
            try { return CurrentPot(group[5..])?.Busy() == true; }
            catch (Exception e) when (IsPotStorageError(e)) { return true; }
        }
    }

    internal bool PotMemberBusy(string uid)
    {
        lock (_batchGate)
        {
            try { return Pots.Rooms.Values.Any(room => room.Holds(uid)); }
            catch (Exception e) when (IsPotStorageError(e))
            {
                // 未确认罐子占用不能解释为空闲，也不应阻断其他房间的无关成员。
                return _controlRoomAuth.ReadRegistrations().Any(r => r.RoomType == ControlRoomType.Pot && r.Members.Any(m => m.Uid == uid));
            }
        }
    }

    internal string? PotHolderDemand(string code)
    {
        lock (_batchGate)
            return IsPotRoom("CTRL_" + code) && CurrentPot(code)?.Batch is { End: null } batch && batch.Day == PotDay
                ? batch.Wake : null;
    }

    private bool PotIntentBusy(string group, string uid) => IsPotRoom(group) && CurrentPot(group[5..]) is { } room
        && (room.Holds(uid) || room.Batch is { End: null } batch && batch.Day == PotDay && batch.Mains.ContainsKey(uid)
            && !batch.Excluded.ContainsKey(uid) && Remaining(batch, room.Settings!, Pots.Uses(batch.Day), uid) > 0);

    // 在 _batchGate 内单点提交不可变快照。只有写入成功后才允许响应中出现派工或许可。
    private void CommitPot(string scope, PotRoomState room, PotLedger ledger, bool stopping = false)
    {
        var previous = Pots.Rooms.GetValueOrDefault(scope);
        var unchanged = ledger == Pots && room == previous;
        if (!_potStopPending && unchanged) return;
        var next = ledger with { Rooms = ledger.Rooms.SetItem(scope, room) };
        try
        {
            _controlRoomAuth.SavePotLedger(next);
            _potStopPending = false;
        }
        catch (Exception e) when ((stopping || unchanged && room.Work?.Cancel != null) && IsPotStorageError(e))
        {
            // 停止不能因为磁盘故障在本进程中反弹；下一次同步先重试落盘，再考虑任何新许可。
            _logger.LogError(e, "罐子停止已生效，等待补存记录");
            _potStopPending = true;
        }
        _potLedger = next;
        if (previous?.Batch?.Wake != room.Batch?.Wake) ObserveHolderLaunch("CTRL_" + scope.Split(':')[0]);
        if (previous?.Work != room.Work || previous?.Batch != room.Batch)
            _logger.LogInformation("罐子批次 {Batch} 轮次 {Round} 已放行 {Permit} 状态 {Status}", room.Batch?.Id,
                room.Work?.Round.RoundId ?? previous?.Work?.Round.RoundId, room.Work?.Permitted,
                room.Work?.Cancel ?? room.Batch?.End ?? (room.Work == null ? "等待派工" : "核对执行"));
    }

    internal PotSettingsReply ManagePotSettings(PotSettingsRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RoomCode) || string.IsNullOrEmpty(request.Password))
            return new(false, "缺少房号或密码");
        var code = request.RoomCode;
        var member = _controlRoomAuth.ReadMemberRegistration(code, request.PlayerUid, request.Password);
        lock (_batchGate)
        {
            if (!_controlRoomAuth.IsCurrentMember(member, request.PlayerUid) || _controlRoomAuth.GetHostLaunchScope(code) is not { } scope)
                return new(false, "未确认登记成员身份，请核对房号和入房密码");
            var registration = _controlRoomAuth.GetPurchaseRoom(code);
            if (registration.RoomType != ControlRoomType.Pot) return new(false, "该房间当前不是罐子房间，请重新读取档案");
            try
            {
                var room = Pots.Rooms.GetValueOrDefault(scope) ?? new();
                if (request.Settings is not { } settings) return new(true, Settings: CopyPotSettings(room.Settings));
                if (request.ExpectedSettings is { } expected)
                {
                    var current = CopyPotSettings(room.Settings);
                    if (expected.HolderUids == null || !current.HolderUids.SequenceEqual(expected.HolderUids)
                        || current != (expected with { HolderUids = current.HolderUids }))
                        return new(false, "罐子设置已变化，请重新读取");
                }
                if (!settings.MainWorlds && !settings.HolderWorlds) return new(false, "请至少选择一种世界");
                if (settings.Limit is < 1 or > 6) return new(false, "每位主号本次最多采集 1 到 6 个世界");
                if (settings.HolderUids is not { } holders || holders.Count > registration.Uids.Length
                    || holders.Distinct().Count() != holders.Count || holders.Except(registration.Uids).Any()
                    || registration.Uids.Any(uid => !ControlRoomAuth.IsMemberUid(uid)))
                    return new(false, "小号必须从本房间的登记成员中选择，不能重复");
                if (holders.Count == registration.Uids.Length) return new(false, "请至少保留一位主号");
                if (!settings.MainWorlds && holders.Count == 0) return new(false, "只采小号世界时，请至少选择一个小号");
                settings = settings with { HolderUids = registration.Uids.Where(holders.Contains).ToList() };
                if (room.Settings is { } old && old.HolderUids.SequenceEqual(settings.HolderUids)
                    && old == (settings with { HolderUids = old.HolderUids })) return new(true, Settings: CopyPotSettings(old));
                if (room.Busy()) return new(false, "罐子任务仍在等待、执行或收尾，请先停止再修改");
                CommitPot(scope, room with { Settings = settings, Batch = null, IntentVersion = room.IntentVersion + 1,
                    SettingsChangedAtUtc = _roomManager.ControlUtcNow }, Pots);
                return new(true, Settings: CopyPotSettings(settings));
            }
            catch (Exception e) when (IsPotStorageError(e))
            {
                _logger.LogError(e, "罐子房间设置读写失败");
                return new(false, PotStorageError);
            }
        }
    }

    private PotBatch NewPotBatch(ImmutableDictionary<string, string> mains, bool automatic, DateTimeOffset? requestedAt = null)
    {
        var now = _roomManager.ControlUtcNow;
        var original = requestedAt ?? new DateTimeOffset(now);
        return new(Guid.NewGuid().ToString("N"), PotDay, now.AddSeconds(automatic ? 1 : 0), mains)
        {
            CreatedAtUtc = original,
            RequestedAt = mains.Keys.ToImmutableDictionary(uid => uid, _ => original)
        };
    }

    // 只在原上线入口确认了当前连接的真实回执后登记。轮询、阅读档案和成员连接本身都不会开批。
    private ControlRoomResult RegisterPotIntent(string group, string connection, int generation, long intentAgeMilliseconds = -1)
    {
        var code = group[5..];
        if (!SupportsPot(connection)) return new(false, "请更新助手后使用罐子房间");
        var live = _roomManager.GetControlRoomPlayers(group);
        var player = live.SingleOrDefault(p => p.Online && p.ConnectionId == connection);
        if (player == null || live.Count(p => p.Online && p.PlayerUid == player.PlayerUid) != 1
            || _controlRoomAuth.GetHostLaunchScope(code) is not { } scope || _controlRoomAuth.IsBlocked(player.PlayerUid))
            return new(false, "当前成员未就绪或存在重复连接");
        var uid = player.PlayerUid;
        var instance = PotInstance(player);
        try
        {
            if (Pots.Rooms.GetValueOrDefault(scope) is not { Settings: { } settings } room) return new(false, PotNotConfigured);
            var receipt = room.ReceiptFor(uid, instance);
            var same = receipt?.Generation == generation;
            if (receipt?.Generation > generation)
                return new(false, "该上线意图已经被更新的请求取代");
            var accepted = _roomManager.AcceptOnlineEvent(group, connection, generation, true, _roomManager.ControlUtcNow,
                intentAgeMilliseconds: intentAgeMilliseconds);
            if (!accepted.Accepted) return new(false, "上线代序号无效或不属于本连接的当前意图");
            if (!_roomManager.HasOnlineReceipt(group, connection, generation)) return new(false, "未确认上线回执");
            if (!same)
            {
                // 原连接的回执可能已受理而罐子记录尚未落盘。必须等待原登记保存成功，不能把旧边沿当新任务。
                if (player.OnlineEventGeneration != generation || player.OnlineEventTime == default
                    || player.OnlineEventConsumed && player.ExpiredOnlineEventGeneration != generation
                    || room.LastStopAt.GetValueOrDefault(uid) >= new DateTimeOffset(player.OnlineEventTime))
                    return new(false, "原上线意图已撤回或变化");
                var requestedAt = new DateTimeOffset(player.OnlineEventTime);
                if (DateOnly.FromDateTime(requestedAt.UtcDateTime.AddHours(4)) != PotDay)
                    return new(false, "原罐子请求所属游戏日已结束");
                var batch = room.Batch;
                if (batch?.Day != PotDay || batch.End != null) batch = null;
                if (!settings.HolderUids.Contains(uid))
                {
                    batch ??= NewPotBatch(ImmutableDictionary<string, string>.Empty, automatic: true, requestedAt);
                    batch = batch with { Mains = batch.Mains.SetItem(uid, instance), Excluded = batch.Excluded.Remove(uid),
                        Retry = batch.Retry.Remove(uid), RequestedAt = batch.RequestedAt.SetItem(uid, requestedAt),
                        Generations = batch.Generations.SetItem(uid, generation) };
                }
                else if (batch != null) batch = batch with { Excluded = batch.Excluded.Remove(uid), Retry = batch.Retry.Remove(uid),
                    RequestedAt = batch.RequestedAt.SetItem(uid, requestedAt), Generations = batch.Generations.SetItem(uid, generation) };
                CommitPot(scope, room.RecordReceipt(uid, new(instance, generation, batch?.Id)) with
                { Batch = batch ?? room.Batch, IntentVersion = room.IntentVersion + 1 }, Pots);
            }
            if (player.OnlineEventGeneration == generation) _roomManager.DisarmOnlineEvents(group, [uid]);
            return new(true);
        }
        catch (Exception e) when (IsPotStorageError(e))
        {
            _logger.LogError(e, "罐子上线登记无法保存");
            return new(false, PotStorageError);
        }
    }

    private ControlRoomResult WithdrawPotIntent(string group, string connection, int generation)
    {
        if (!HasPotReceipt(group, connection, generation)) return new(false, "该上线意图已经变化");
        var player = _roomManager.GetControlRoomPlayers(group).Single(p => p.Online && p.ConnectionId == connection);
        var uid = player.PlayerUid;
        var room = CurrentPot(group[5..])!;
        if (room.Batch is { } batch && room.Receipts.GetValueOrDefault(uid) is { } current
            && current.Generation == generation && current.Instance == PotInstance(player) && current.BatchId == batch.Id)
            StopPotTargets(group, [uid]);
        return new(true);
    }

    private bool HasPotReceipt(string group, string connection, int generation)
    {
        var player = _roomManager.GetControlRoomPlayers(group).SingleOrDefault(p => p.Online && p.ConnectionId == connection);
        return player != null && CurrentPot(group[5..])?.ReceiptFor(player.PlayerUid, PotInstance(player)) is { } receipt
            && receipt.Generation == generation;
    }

    private string? ReadPotRecoverableOnlineState(string group, string connection, int generation)
    {
        var player = _roomManager.GetControlRoomPlayers(group).SingleOrDefault(p => p.Online && p.ConnectionId == connection);
        if (player == null || !SupportsPot(connection) || CurrentPot(group[5..]) is not { } room) return null;
        var receipt = room.ReceiptFor(player.PlayerUid, PotInstance(player));
        if (receipt?.Generation == generation) return "consumed";
        if (receipt?.Generation > generation) return "superseded";
        return "not_seen";
    }

    private bool StopPotExecutor(string group, string connection, string commandId)
    {
        if (!IsPotRoom(group)) return true;
        var player = _roomManager.GetControlRoomPlayers(group).SingleOrDefault(p => p.Online && p.ConnectionId == connection);
        if (player == null) return false;
        var current = CurrentPot(group[5..]);
        var instance = current?.Work?.Executors.GetValueOrDefault(player.PlayerUid) ?? current?.Batch?.Mains.GetValueOrDefault(player.PlayerUid);
        if (instance != null && instance != PotInstance(player)) return true; // 只停止目标实例，不动另一执行端的派工。
        return StopPotTargets(group, [player.PlayerUid], commandId.Length == 0 ? null : commandId + "\0" + player.PlayerUid);
    }

    // 指令撤销与报名、预留和放行共锁。未向任何人派发的预留可直接撤销，否则保留原轮直到实际释放。
    internal bool StopPotTargets(string group, IEnumerable<string> targets, string? commandId = null, string? preserveResetId = null)
    {
        lock (_batchGate)
        {
            if (!IsPotRoom(group) || _controlRoomAuth.GetHostLaunchScope(group[5..]) is not { } scope) return true;
            var room = Pots.Rooms.GetValueOrDefault(scope);
            if (room == null) return true;
            if (!string.IsNullOrEmpty(commandId))
            {
                if (room.Stops.Contains(commandId)) return false;
                room = room with { Stops = room.Stops.Add(commandId) };
            }
            var stopped = targets.ToHashSet(StringComparer.Ordinal);
            var all = stopped.Contains("*");
            var stoppedUids = _controlRoomAuth.GetPurchaseRoom(group[5..]).Uids.Where(uid => all || stopped.Contains(uid)).ToArray();
            room = room with { IntentVersion = room.IntentVersion + 1,
                LastStopAt = room.LastStopAt.SetItems(stoppedUids.Select(uid =>
                    KeyValuePair.Create(uid, new DateTimeOffset(_roomManager.ControlUtcNow)))) };
            // 更新的停止、清除或启动撤回尚未投递的旧复位资格，防止旧请求重新上线。
            var prefix = group + "\0";
            foreach (var (key, executors) in _resetCleanupExecutors)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || key == prefix + preserveResetId) continue;
                if (all) executors.Clear();
                else foreach (var uid in stopped) executors.Remove(uid);
            }
            if (room.Batch is { End: null } batch)
            {
                var excluded = batch.Excluded;
                foreach (var uid in _controlRoomAuth.GetPurchaseRoom(group[5..]).Uids.Where(uid => all || stopped.Contains(uid)))
                    excluded = excluded.SetItem(uid, "已停止");
                var end = batch.Mains.Keys.All(excluded.ContainsKey) ? "已取消" : null;
                room = room with { Batch = batch with { Excluded = excluded, End = end,
                    Wake = end != null || batch.Wake != null && excluded.ContainsKey(batch.Wake) ? null : batch.Wake } };
            }
            if (room.Work is { } work && (all || stopped.Any(work.Holds)))
                room = room with { Work = CancelPotWork(work with
                    { ManualStops = work.ManualStops.Union(work.Executors.Keys.Where(uid => all || stopped.Contains(uid))) },
                    "已收到人工停止，正在核对退队") };
            CommitPot(scope, room, Pots, stopping: true);
            return true;
        }
    }

    private static PotDispatch? CancelPotWork(PotDispatch work, string reason) =>
        work.Reports.Values.Any(report => report.Stage != "released") ? work with { Cancel = work.Cancel ?? reason } : null;

    internal PotSyncReply SyncPot(GatewayHandlerContext ctx, PotSyncRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RoomCode) || request.Operation is not ("sync" or "manual" or "manualConfirmed")
            || (request.Operation == "manualConfirmed") != (request.ConfirmedExecutors != null))
            return new(false, "缺少房号或罐子操作无效");
        var code = request.RoomCode;
        var group = "CTRL_" + code;
        lock (_batchGate)
        {
            var players = _roomManager.GetControlRoomPlayers(group).Where(p => p.Online && p.ConnectionId.Length != 0).ToArray();
            var player = players.SingleOrDefault(p => p.ConnectionId == ctx.ConnectionId);
            var sender = player?.PlayerUid ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId);
            if (sender == null && request is { Operation: "sync", Report: null }
                && _controlRoomSessions.GetValueOrDefault(ctx.ConnectionId) is { Stage: ControlRoomStage.Prepared } joining
                && joining.Group == group) sender = joining.PlayerUid; // 已经密码验证，只读预览。
            if (sender == null || !_controlRoomAuth.CanUpdateMemberBgi(code, sender, sender)
                || _controlRoomAuth.GetHostLaunchScope(code) is not { } scope) return new(false, "当前连接未在该房间就绪");
            var registration = _controlRoomAuth.GetPurchaseRoom(code);
            if (registration.RoomType != ControlRoomType.Pot)
                return request is { Operation: "sync", Report: null } ? new(true) : new(false, "当前不是罐子房间");
            if (!SupportsPot(ctx.ConnectionId)) return new(false, "请更新助手后使用罐子房间");
            if (request.Report != null && (player == null || request.Operation != "sync" || players.Count(p => p.PlayerUid == sender) != 1))
                return new(false, "请由本轮唯一执行端提交作业回执");
            try
            {
                var ledger = Pots;
                var room = ledger.Rooms.GetValueOrDefault(scope) ?? new();
                if (room.Settings is not { } settings)
                    return new(request is { Operation: "sync", Report: null }, PotNotConfigured, new([]),
                        new(null, false, PotNotConfigured, registration.Uids.Select(uid => new PotMemberView(uid, false, 0, 0, "未配置", "未配置")).ToList()));
                var live = players.GroupBy(p => p.PlayerUid).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
                if (request.Operation is "manual" or "manualConfirmed")
                {
                    if (string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 128
                        || request.MainUids is not { Count: > 0 and <= 64 } mains || mains.Distinct().Count() != mains.Count
                        || mains.Except(registration.Uids).Any() || mains.Intersect(settings.HolderUids).Any())
                        return new(false, "请选择本房间已登记的主号，并使用有效的请求编号");
                    var key = sender + "\0" + request.RequestId;
                    var selected = registration.Uids.Where(mains.Contains).ToArray();
                    if (room.Requests.TryGetValue(key, out var previous))
                    {
                        if (!previous.SequenceEqual(selected)) return new(false, "请求编号对应的主号已变化，请重新确认");
                    }
                    else
                    {
                        var requestedAt = request.RequestedAtUtc ?? new DateTimeOffset(_roomManager.ControlUtcNow);
                        if (request.ExpectedIntentVersion is { } expected && expected != room.IntentVersion
                            && (request.RequestedAtUtc == null || room.SettingsChangedAtUtc >= requestedAt
                                || selected.Any(uid => room.LastStopAt.GetValueOrDefault(uid) >= requestedAt)
                                || room.Batch is { } newer && newer.Mains.Keys.Any(uid => newer.RequestTime(uid) >= requestedAt)))
                            return new(false, "原罐子请求期间已有更新的启动、停止或设置，未覆盖当前任务");
                        if (requestedAt > _roomManager.ControlUtcNow || DateOnly.FromDateTime(requestedAt.UtcDateTime.AddHours(4)) != PotDay
                            || request.ExpectedIntentVersion != room.IntentVersion && selected.Any(uid => room.LastStopAt.GetValueOrDefault(uid) > requestedAt))
                            return new(false, "原罐子请求早于本日或已有更新的停止操作");
                        if (selected.Any(uid => !live.ContainsKey(uid) || _controlRoomAuth.IsBlocked(uid)))
                            return new(false, "所选主号离线或连接不唯一，请重新确认");
                        if (request.ConfirmedExecutors is { } confirmed && (confirmed.Count != selected.Length
                            || confirmed.Any(t => t is null || !selected.Contains(t.Uid) || !SameConfirmedRoomExecutor(t, live[t.Uid]))
                            || confirmed.Select(t => t.Uid).Distinct(StringComparer.Ordinal).Count() != selected.Length))
                            return new(false, "原主号实例、机器或连接已变化，请重新确认罐子任务");
                        if (selected.Any(uid => !SupportsPot(live[uid].ConnectionId))) return new(false, "请先更新所选主号的助手");
                        var next = NewPotBatch(selected.ToImmutableDictionary(uid => uid, uid => PotInstance(live[uid])), automatic: false, requestedAt: requestedAt);
                        room = room with { Batch = next, IntentVersion = room.IntentVersion + 1, Requests = room.Requests.Add(key, selected),
                            Work = room.Work == null ? null : CancelPotWork(room.Work, "已收到新任务，正在结清上一轮") };
                    }
                }
                else if (request.Report is { } report && ApplyPotReport(ref ledger, ref room, sender, PotInstance(player!), report) is { } error)
                    return new(false, error);

                var names = _controlRoomAuth.ReadGameNicknames(code);
                var roster = new PotRoster(registration.Uids, live, names);
                var waiting = AdvancePot(scope, roster, ref ledger, ref room);
                PotAssignment? assignment = null;
                if (player != null && live.ContainsKey(sender) && room.Work is { } work && work.Holds(sender)
                    && work.Executors[sender] == PotInstance(player) && (request.Report == null || request.Report.RoundId == work.Round.RoundId))
                {
                    if (!work.Reports.ContainsKey(sender))
                    {
                        work = work with { Reports = work.Reports.Add(sender, new(work.Round.RoundId, "assigned")) };
                        room = room with { Work = work };
                    }
                    var requestedAt = work.RequestedAt.TryGetValue(sender, out var requested) ? requested
                        : room.Batch?.Id == work.BatchId ? room.Batch.RequestTime(sender) : (DateTimeOffset?)null;
                    assignment = new(work.Round with { MemberNames = new(work.Round.MemberNames) },
                        work.Permitted && work.Cancel == null, work.Cancel != null,
                        RequestedAtUtc: requestedAt, OnlineGeneration: work.Generations.GetValueOrDefault(sender),
                        WasPermitted: work.Permitted, StopRequested: work.ManualStops.Contains(sender));
                }
                CommitPot(scope, room, ledger);
                var consumed = player != null ? room.ReceiptFor(sender, PotInstance(player))?.Generation ?? 0 : 0;
                return new(true, Settings: CopyPotSettings(settings), View: PotView(room, roster, waiting),
                    Assignment: assignment, ConsumedGeneration: consumed, ServerTimeUtc: _roomManager.ControlUtcNow,
                    LastStopAtUtc: player != null && room.LastStopAt.TryGetValue(sender, out var halted) ? halted : null);
            }
            catch (Exception e) when (IsPotStorageError(e))
            {
                _logger.LogError(e, "罐子同步失败，未签发新许可");
                return new(false, PotStorageError);
            }
        }
    }
}
