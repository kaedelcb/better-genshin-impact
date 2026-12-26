using System.Collections.Immutable;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private sealed record PotRoster(string[] Uids, Dictionary<string, ControlRoomPlayer> Live, IReadOnlyDictionary<string, string> Names)
    {
        public Dictionary<string, string> Issues { get; } = new(StringComparer.Ordinal);
        public string Label(string uid) => Names.GetValueOrDefault(uid) ?? "尾号" + uid[^Math.Min(uid.Length, 4)..];
        public string? GameName(string uid) => Names.GetValueOrDefault(uid)?.Trim() is { Length: > 0 } name && name != uid ? name : null;
    }

    private static int PotStage(string? stage) => stage switch
    {
        "starting" => 1, "prepared" => 2, "running" => 3, "finished" => 4, "released" => 5, _ => 0
    };

    private static string PotResult(string? result) => result switch
    {
        "completed" => "已完成", "empty" => "空采提前结束", "partial" => "部分完成", "noRoutes" => "没有可用线路",
        "failed" => "执行失败", "cancelled" => "已取消", "rejected" => "未能启动", "invalid" => "派工无效",
        "unknown" => "采集结果待核对", _ => "结果待核对"
    };

    private string? ApplyPotReport(ref PotLedger ledger, ref PotRoomState room, string uid, string instance, PotReport report)
    {
        if (string.IsNullOrEmpty(report.RoundId)) return "缺少罐子轮次";
        if (room.Work is not { } work || work.Round.RoundId != report.RoundId)
            return room.Released.GetValueOrDefault(uid) == report.RoundId ? null : "该回执不属于当前罐子轮次";
        if (work.Executors.GetValueOrDefault(uid) != instance || !work.Reports.TryGetValue(uid, out var previous))
            return "当前执行端未获本轮派工";
        if (report.Stage == "rejected" && !work.Permitted) report = report with { Stage = "released", Result = "rejected" };
        var stage = PotStage(report.Stage);
        if (stage == 0 || report.Result is not (null or "" or "completed" or "empty" or "partial" or "noRoutes" or "failed" or "cancelled" or "rejected" or "invalid" or "unknown"))
            return "未知的罐子执行阶段或结果";
        if (previous.Stage == "released" || stage < PotStage(previous.Stage)) return null;
        if (!work.Permitted && (report.Stage == "running" || report.HarvestStarted == true)) return "本轮尚未获准开采";
        var invalidManifest = report.Stage == "prepared" && (string.IsNullOrWhiteSpace(report.Manifest) || report.Manifest.Length > 4096);
        if (invalidManifest) report = report with { Manifest = null };
        var result = stage < 4 ? null : previous.Stage == "finished" && previous.Result is "completed" or "empty"
            ? previous.Result : string.IsNullOrEmpty(report.Result) ? previous.Result : report.Result;
        var runner = !work.Round.HostStandby || uid != work.Round.HostUid;
        // 已观察到任意执行事实，就不能再由迟到或重启后的未开采回执退还额度。
        var started = runner && (previous.HarvestStarted == true || previous.Stage == "running"
            || report.HarvestStarted == true || report.Stage == "running" || result is "completed" or "empty" or "partial")
            ? true : report.HarvestStarted;
        if (report.CompletedRoutes is < 0 || report.PlannedRoutes is < 0 || report.CompletedRoutes > report.PlannedRoutes)
            return "罐子线路进度无效";
        report = report with { Result = result, HarvestStarted = started, Manifest = report.Stage == "prepared" ? report.Manifest : previous.Manifest,
            Reason = report.Reason is { Length: > 256 } detail ? detail[..256] : report.Reason };
        if (previous == report) return null;
        var conflict = invalidManifest || report.Stage == "prepared" && work.Reports.Values.Any(r => r.Manifest != null && r.Manifest != report.Manifest);
        // 旧执行端没有 ManualStop 字段：仅保留原有首个明确取消的兼容语义。新版必须区分环境失败、协同收尾与人工停止。
        var manual = report.ManualStop == true || report.ManualStop == null && result == "cancelled" && work.Cancel == null;
        var failed = stage >= 4 && (!work.Permitted || result is not ("completed" or "empty"));
        var firstFault = work.Cancel == null && (conflict || failed || manual);
        var reason = conflict ? "本轮线路清单缺失或不一致" : report.Reason ?? PotResult(result == "completed" ? null : result);
        if (manual) work = work with { ManualStops = work.ManualStops.Add(uid) };
        if (firstFault) work = work with { Cancel = reason + "，正在核对退队" };
        if (room.Batch is { } batch && batch.Id == work.BatchId && !batch.Excluded.ContainsKey(uid)
            && (!work.RequestedAt.TryGetValue(uid, out var original) || batch.RequestTime(uid) <= original))
        {
            // 旧轮的失败不取消本批，更不能撤回该成员后来明确发出的上线意图。
            if (manual || result == "invalid")
                room = room with { IntentVersion = room.IntentVersion + (manual ? 1 : 0),
                    Batch = batch with { Excluded = batch.Excluded.SetItem(uid, manual ? "已取消" : reason) } };
            else if (result == "noRoutes" && uid == work.Round.HostUid)
                room = room with { Batch = batch with { UnavailableWorlds = batch.UnavailableWorlds.SetItem(uid, reason) } };
            else if (firstFault && (!work.Permitted || started == false))
                room = room with { Batch = batch with { Retry = batch.Retry.SetItem(uid,
                    new PotRetry(_roomManager.ControlUtcNow.AddSeconds(10), reason)) } };
        }
        if (report.Stage == "released") room = room with { Released = room.Released.SetItem(uid, report.RoundId) };
        if (work.Permitted && runner)
        {
            if (!ledger.Uses(work.Day).TryGetValue(work.Round.HostUid, out var use) || use.RoundId != work.Round.RoundId)
                return "本轮原许可记录未能核对";
            if (started is { } observed) use = use with { Starts = use.Starts.SetItem(uid, observed) };
            else if (stage >= 4) use = use with { Starts = use.Starts.Remove(uid) };
            if (report.Stage == "released")
            {
                // 明确未开采者不占主号成功/参与额度；已开始或未知都保留一天的占用，避免重复采同一世界。
                use = use with { Results = started == false ? use.Results.Remove(uid) : use.Results.SetItem(uid, result ?? "unknown") };
            }
            ledger = ledger.Record(work, use);
        }
        work = work with { Reports = work.Reports.SetItem(uid, report) };
        var held = work.Executors.Keys.Any(work.Holds);
        if (!held && work.Permitted && ledger.Uses(work.Day).TryGetValue(work.Round.HostUid, out var finishedUse)
            && finishedUse.RoundId == work.Round.RoundId && finishedUse.Results.Count == 0)
            ledger = ledger.ReturnUnusedWorld(work);
        room = room with { Work = held ? work : null };
        return null;
    }

    private static int Remaining(PotBatch batch, PotRoomSettings settings, IReadOnlyDictionary<string, PotHarvest> uses, string uid)
    {
        var occupied = uses.Values.Where(entry => entry.Results.ContainsKey(uid)).ToArray();
        return Math.Min(settings.Limit - occupied.Count(entry => entry.BatchId == batch.Id), 6 - occupied.Length);
    }

    private string? AdvancePot(string scope, PotRoster roster, ref PotLedger ledger, ref PotRoomState room)
    {
        if (room.Batch is not { } batch) return null;
        var settings = room.Settings!;
        var day = PotDay;
        if (batch.Day != day && batch.End == null)
        {
            batch = batch with { End = "游戏日已刷新，未完成的采集请重新发起", Wake = null };
            room = room with { Batch = batch };
        }
        if (room.Work is { } work)
        {
            // 刷新点后只结清原许可，不把它当作新一天的采集授权。
            if (work.Cancel != null) return null;
            if (work.Day != day || work.BatchId != batch.Id || work.Executors.Keys.Any(_controlRoomAuth.IsBlocked))
            {
                room = room with { Work = CancelPotWork(work, "原轮授权已失效，正在核对退队") };
                return null;
            }
            if (work.Permitted) return null;
            var prepared = true;
            foreach (var (uid, instance) in work.Executors)
            {
                var present = roster.Live.TryGetValue(uid, out var player) && PotInstance(player) == instance && SupportsPot(player.ConnectionId);
                if (!work.Reports.ContainsKey(uid) && (!present || !PotTaskAvailable(player!)))
                {
                    // 尚未领取者已不具备开工条件。只撤销原派工，不在已冻结的名单上直接换人。
                    room = room with { Work = CancelPotWork(work, "人员或占用已变化，等待原轮结清") };
                    return null;
                }
                if (!present) return "等待原执行端重新连接：" + roster.Label(uid);
                prepared &= work.Reports.GetValueOrDefault(uid)?.Stage == "prepared";
            }
            if (!prepared) return null;
            var runners = work.Executors.Keys.Where(uid => !work.Round.HostStandby || uid != work.Round.HostUid).ToArray();
            var grants = ledger.Uses(day);
            if (grants.ContainsKey(work.Round.HostUid) || runners.Any(uid => Remaining(batch, settings, grants, uid) <= 0)
                || work.Reports.Values.Select(report => report.Manifest).Distinct().Count() != 1)
            {
                room = room with { Work = CancelPotWork(work, "世界、剩余额度或线路清单已变化，正在核对退队") };
                return null;
            }
            ledger = ledger.Record(work, new(batch.Id, work.Round.RoundId, runners.ToImmutableDictionary(uid => uid, _ => ""))
            {
                Starts = runners.Where(uid => work.Reports[uid].HarvestStarted == false).ToImmutableDictionary(uid => uid, _ => false)
            });
            room = room with { Work = work with { Permitted = true } };
            return null;
        }
        if (batch.End != null) return null;
        var uses = ledger.Uses(day);
        var needed = batch.Mains.Keys.Where(uid => !batch.Excluded.ContainsKey(uid))
            .ToDictionary(uid => uid, uid => Remaining(batch, settings, uses, uid));
        var pending = roster.Uids.Where(uid => needed.GetValueOrDefault(uid) > 0)
            .OrderByDescending(uid => needed[uid]).ThenBy(uid => batch.LastSeat.GetValueOrDefault(uid)).ToArray();
        var mains = pending.Where(uid => settings.MainWorlds && !uses.ContainsKey(uid) && !batch.UnavailableWorlds.ContainsKey(uid)).ToArray();
        var holders = settings.HolderUids.Where(uid => settings.HolderWorlds && !uses.ContainsKey(uid)
            && !batch.Excluded.ContainsKey(uid) && !batch.UnavailableWorlds.ContainsKey(uid)).ToArray();
        if (pending.Length == 0 || mains.Length + holders.Length == 0)
        {
            var end = pending.Length > 0 ? "今日可选世界已用完或不可用" : "本次采集已结束";
            room = room with { Batch = batch with { End = end, Wake = null } };
            return null;
        }
        if (_roomManager.ControlUtcNow < batch.MergeUntilUtc) return "正在合并上线报名";

        // 先选当前就绪的世界，能开一轮就不等凑满。只在无可用组合时才预留一个小号发起唤醒。
        var group = "CTRL_" + scope.Split(':')[0];
        var occupied = OtherPotOccupants(scope, group, ledger);
        foreach (var uid in pending.Concat(holders))
        {
            var issue = PotUnavailable(uid, batch, roster, occupied);
            if (issue != null) roster.Issues[uid] = issue;
        }
        var ready = pending.Where(uid => !roster.Issues.ContainsKey(uid)).ToArray();
        bool CanJoin(string host, string follower) => roster.GameName(host) is { } name && roster.GameName(follower) is { } other
            && name != other && PotInstance(roster.Live[host]) != PotInstance(roster.Live[follower]);
        // 真正的单主自采才不需要入队昵称。多人缺昵称、重名或在准备中不能退化为单人消耗世界。
        var solo = pending.Length == 1 && ready.Length == 1 && mains.Contains(ready[0])
            && (holders.Length == 0 || roster.GameName(ready[0]) != null);
        var firstMain = ready.FirstOrDefault(uid => mains.Contains(uid) && (solo || ready.Any(main => CanJoin(uid, main))));
        var firstHolder = holders.FirstOrDefault(uid => !roster.Issues.ContainsKey(uid) && ready.Any(main => CanJoin(uid, main)));
        var host = solo ? firstHolder ?? firstMain : firstMain ?? firstHolder;
        if (host != null)
        {
            var names = new Dictionary<string, string> { [host] = roster.GameName(host) ?? "单人" };
            var instances = new Dictionary<string, string> { [host] = PotInstance(roster.Live[host]) };
            if (roster.GameName(host) != null)
                foreach (var uid in ready)
                {
                    if (names.Count == 4) break;
                    if (uid == host || roster.GameName(uid) is not { } name || names.ContainsValue(name)
                        || instances.ContainsValue(PotInstance(roster.Live[uid]))) continue;
                    names.Add(uid, name);
                    instances.Add(uid, PotInstance(roster.Live[uid]));
                }
            var supportsRules = names.Keys.All(uid => _capabilityLookup?.Supports(roster.Live[uid].ConnectionId, RoomExecutionRules.Capability) == true);
            var rules = _controlRoomAuth.FreezeExecutionRules(scope.Split(':')[0], "pot", supportsRules);
            if (rules != null && !supportsRules)
                return "罐子房间已设置统一参数，请先更新不支持房间设置的成员助手";
            var round = new PotRound(Guid.NewGuid().ToString("N"), host, settings.HolderUids.Contains(host), names, day)
            {
                ExecutionRulesJson = rules == null ? null : System.Text.Json.JsonSerializer.Serialize(rules)
            };
            var seat = batch.LastSeat.Values.DefaultIfEmpty().Max() + 1;
            room = room with { Work = new(batch.Id, day, round, instances.ToImmutableDictionary())
                {
                    RequestedAt = instances.Keys.ToImmutableDictionary(uid => uid, batch.RequestTime),
                    Generations = instances.Keys.ToImmutableDictionary(uid => uid, uid => batch.Generations.GetValueOrDefault(uid))
                },
                Batch = batch with { Wake = null, LastSeat = batch.LastSeat.SetItems(names.Keys.Select(uid => KeyValuePair.Create(uid, seat))) } };
            return null;
        }
        string? wake = null;
        var failedStarts = batch.FailedStarts;
        var retry = batch.Retry;
        if (ready.Length > 0 && holders.Length > 0)
            wake = ChoosePotHolder(scope, group, holders, ready, roster, occupied, batch.Wake, ref failedStarts, ref retry);
        if (batch.Wake != wake || failedStarts != batch.FailedStarts || retry != batch.Retry)
            room = room with { Batch = batch with { Wake = wake, FailedStarts = failedStarts, Retry = retry } };
        if (wake != null) return "正在启动小号：" + roster.Label(wake);
        if (ready.Length == 0) return "等待主号：" + roster.Label(pending[0]) + "，" + roster.Issues[pending[0]];
        if (ready.FirstOrDefault(uid => roster.GameName(uid) == null) is { } unnamed) return "请补全主号的游戏昵称：" + roster.Label(unnamed);
        if (holders.Length == 0 && ready.Length > 1) return "请核对本轮主号的游戏昵称是否重名或占用同一执行端";
        return holders.Length == 0 ? "等待可用的主号世界" : "等待小号：" + roster.Label(holders[0]) + "，"
            + roster.Issues.GetValueOrDefault(holders[0], "请核对游戏昵称是否缺失或重名");
    }

    private static bool PotTaskAvailable(ControlRoomPlayer player) => !player.TaskRunning && !player.AutoHoeingRunning
        && (player.TaskStatusAvailable == true || player.BgiStatus == "stopped");

    private string? PotUnavailable(string uid, PotBatch batch, PotRoster roster, HashSet<string> occupied)
    {
        if (_controlRoomAuth.IsBlocked(uid) || occupied.Contains(uid)) return "暂不可用";
        if (!roster.Live.TryGetValue(uid, out var player)) return "尚未连接或存在重复连接";
        if (!SupportsPot(player.ConnectionId)) return "需要更新助手";
        if (batch.Mains.TryGetValue(uid, out var expected) && expected != PotInstance(player)) return "等待原执行端连接";
        if (occupied.Contains("\0" + PotInstance(player))) return "当前任务尚未结束";
        if (batch.Retry.GetValueOrDefault(uid) is { } retry && retry.AfterUtc > _roomManager.ControlUtcNow)
            return "等待自动重试：" + retry.Reason;
        if (!PotTaskAvailable(player)) return player.TaskRunning || player.AutoHoeingRunning ? "当前任务尚未结束" : "等待核对任务状态";
        return null;
    }

    private bool _potCheckedSavedPurchases;

    private HashSet<string> OtherPotOccupants(string scope, string group, PotLedger ledger)
    {
        var busy = new HashSet<string>(StringComparer.Ordinal);
        // 传三预启动和核号期间也占用环境，重启后不能仅凭在线状态判断空闲。
        foreach (var registration in _controlRoomAuth.ReadRegistrations())
        {
            if (registration.RoomType != ControlRoomType.ChuanSan || "CTRL_" + registration.RoomCode == group) continue;
            foreach (var seat in GetChuanSan(registration.RoomCode).Seats.Values)
            {
                busy.Add(seat.Environment);
                busy.Add("\0" + seat.Instance);
                if (seat.Uid != null) busy.Add(seat.Uid);
            }
        }
        foreach (var (key, room) in ledger.Rooms)
        {
            if (key == scope) continue;
            if (room.Batch?.Wake is { } holder) busy.Add(holder);
            if (room.Work is not { } work) continue;
            foreach (var (uid, instance) in work.Executors)
                if (work.Holds(uid)) { busy.Add(uid); busy.Add("\0" + instance); }
        }
        foreach (var batch in _controlBatches.Values.Where(b => !b.IsTerminal))
            busy.UnionWith(batch.ParticipantUids.Where(batch.HasUnsettledParticipant));
        // 重启后先读回尚未同步的团购占用。随后新的团购均在同一门内进入 _purchaseRooms，不反复枚举登记库。
        if (!_potCheckedSavedPurchases)
        {
            foreach (var registration in _controlRoomAuth.ReadRegistrations())
            {
                var other = "CTRL_" + registration.RoomCode;
                if (IsPurchaseRoom(other)) GetPurchaseRuntime(other);
            }
            _potCheckedSavedPurchases = true;
        }
        foreach (var purchase in _purchaseRooms.Values.Where(p => !p.State.IsTerminal))
        {
            var state = purchase.State.Snapshot();
            foreach (var round in state.ActiveRounds)
            {
                busy.Add(round.MainUid);
                busy.UnionWith(round.Holders.Where(h => !h.PhysicallyReleased).Select(h => h.Uid));
            }
            busy.UnionWith(state.Mains.Where(m => m.Registered && m.Participating && m.Phase != ArtifactsGroupPurchaseMainPhase.Settled).Select(m => m.Uid));
        }
        foreach (var other in _roomManager.GetAllControlRoomGroups().Where(g => g != group))
            foreach (var player in _roomManager.GetControlRoomPlayers(other).Where(p => p.Online))
                if (busy.Contains(player.PlayerUid) || player.TaskRunning || player.AutoHoeingRunning
                    || RoomManager.HasLiveOnlineIntent(player, _roomManager.ControlUtcNow))
                {
                    busy.Add(player.PlayerUid);
                    busy.Add("\0" + PotInstance(player));
                }
        return busy;
    }

    private PotRoomView PotView(PotRoomState room, PotRoster roster, string? waiting = null)
    {
        var settings = room.Settings!;
        var batch = room.Batch;
        var work = room.Work;
        var today = Pots.Uses(PotDay);
        var results = batch == null ? [] : Pots.Uses(batch.Day).Values.Where(entry => entry.BatchId == batch.Id).ToArray();
        var members = new List<PotMemberView>();
        var missing = new List<string>();
        foreach (var uid in roster.Uids)
        {
            var holder = settings.HolderUids.Contains(uid);
            var selected = batch?.Mains.ContainsKey(uid) == true;
            var used = today.Values.Count(entry => entry.Results.ContainsKey(uid) && entry.Starts.GetValueOrDefault(uid, true));
            var own = results.Where(entry => entry.Results.ContainsKey(uid)).Select(entry => entry.Results[uid]).ToArray();
            var completed = own.Count(result => result == "completed");
            var world = today.TryGetValue(uid, out var harvest) ? harvest.Results.Any(result => harvest.Starts.GetValueOrDefault(result.Key, true))
                ? "今日已用" : "已放行，等待开采确认" : work?.Round.HostUid == uid || batch?.Wake == uid ? "已预留"
                : !(holder ? settings.HolderWorlds : settings.MainWorlds) ? "未选中"
                : batch?.UnavailableWorlds.ContainsKey(uid) == true ? "今日无可用线路"
                : PotMemberBusy(uid) || batch?.Excluded.ContainsKey(uid) == true ? "暂不可用" : "今日可用";
            string status;
            if (work?.Holds(uid) == true)
            {
                var report = work.Reports.GetValueOrDefault(uid);
                status = work.Cancel != null ? "正在结清本轮并核对退队" : !roster.Live.ContainsKey(uid) ? "等待原作业重连"
                    : report?.Stage == "finished" ? PotResult(report.Result) + "，等待退队"
                    : report?.Stage == "running" ? holder ? "提供世界中，不跟跑" : "在" + roster.Label(work.Round.HostUid) + "的世界采集"
                    : report?.Stage == "starting" && report.Reason is { Length: > 0 } detail ? detail
                    : work.Permitted ? "已放行，等待本机开采确认"
                    : report?.Stage == "prepared" ? "已准备，等待全员放行" : report == null ? "等待领取本轮任务" : "正在准备入场";
                if (report?.CompletedRoutes is { } count && report.PlannedRoutes is { } planned && !holder)
                    status += $"，线路 {count}/{planned}";
            }
            else if (batch?.Excluded.GetValueOrDefault(uid) is { } issue) status = issue;
            else if (batch?.Wake == uid) status = "正在请求启动";
            else if (roster.Issues.TryGetValue(uid, out var unavailable)) status = unavailable;
            else if (batch is { End: null } && batch.Retry.GetValueOrDefault(uid) is { } retry && retry.AfterUtc > _roomManager.ControlUtcNow)
                status = "等待自动重试：" + retry.Reason;
            else if (holder) status = today.ContainsKey(uid) ? "已提供世界，不跟跑"
                : batch?.UnavailableWorlds.GetValueOrDefault(uid) ?? "仅提供世界，不跟跑";
            else if (!selected) status = "未报名";
            else if (own.FirstOrDefault(result => result != "completed") is { } abnormal) status = PotResult(abnormal);
            else if (completed == settings.Limit) status = "本次已完成";
            else if (used >= 6) status = "今日已达上限";
            else status = batch?.End ?? (roster.Live.ContainsKey(uid) ? "已报名，等待下一轮" : "已报名，等待重新连接");
            if (selected && completed < settings.Limit) missing.Add($"{roster.Label(uid)} {completed}/{settings.Limit}");
            members.Add(new(uid, holder, completed, used, world, status));
        }
        var summary = waiting ?? work?.Cancel ?? (work != null
            ? work.Reports.Values.Any(r => r.Stage is "finished" or "released") ? "等待本轮作业退出和退队"
                : $"{(work.Permitted ? "已放行" : "正在准备")}：{roster.Label(work.Round.HostUid)}的世界"
            : batch?.End ?? (batch == null ? "等待主号上线或一键罐子" : "已报名，等待可用世界"));
        if (batch?.End != null && work == null)
            summary = missing.Count == 0 ? "本次采集全部完成" : summary + "，未完成：" + string.Join("、", missing);
        return new(batch?.Id, room.Busy(), summary, members, room.IntentVersion);
    }

    internal IReadOnlyDictionary<string, PotRoomView> GetPotRoomViews()
    {
        lock (_batchGate)
        {
            var views = new Dictionary<string, PotRoomView>();
            foreach (var registration in _controlRoomAuth.ReadRegistrations().Where(r => r.RoomType == ControlRoomType.Pot))
            {
                var code = registration.RoomCode;
                var players = _roomManager.GetControlRoomPlayers("CTRL_" + code).Where(p => p.Online)
                    .GroupBy(p => p.PlayerUid).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
                try
                {
                    views[code] = CurrentPot(code) is { Settings: not null } room
                        ? PotView(room, new(registration.Members.Select(m => m.Uid).ToArray(), players, registration.GameNicknames ?? ImmutableDictionary<string, string>.Empty))
                        : new(null, false, PotNotConfigured, []);
                }
                catch (Exception e) when (IsPotStorageError(e)) { views[code] = new(null, true, PotStorageError, []); }
            }
            return views;
        }
    }

    private string? ChoosePotHolder(string scope, string group, string[] holders, string[] ready, PotRoster roster,
        HashSet<string> occupied, string? current, ref ImmutableHashSet<string> failedStarts,
        ref ImmutableDictionary<string, PotRetry> retry)
    {
        var connected = _roomManager.GetControlRoomPlayers(group).Where(p => p.Online).Select(p => p.PlayerUid).ToHashSet();
        var elsewhere = _roomManager.GetAllControlRoomGroups().Where(g => g != group).SelectMany(_roomManager.GetControlRoomPlayers)
            .Where(p => p.Online && p.ConnectionId.Length > 0).Select(p => p.PlayerUid).ToHashSet();
        var view = _hostLaunch?.IsConfigured(scope) == true ? _hostLaunch.ManagedView(scope, holders, connected, connected, hoeing: false) : null;
        foreach (var uid in holders.OrderByDescending(uid => uid == current))
        {
            if (connected.Contains(uid) || occupied.Contains(uid) || _controlRoomAuth.IsBlocked(uid)) continue;
            var row = view?.Rows?.FirstOrDefault(r => r.Uid == uid);
            var binding = view?.Settings?.Bindings.FirstOrDefault(b => b.Uid == uid);
            var device = view?.Devices?.FirstOrDefault(d => d.Id == binding?.DeviceId);
            // 确认启动失败可退避后按原批需求重试；未知派发不重复唤起，人工取消仍保持撤回。
            if (uid == current && row?.Status is "failed" or "expired")
                retry = retry.SetItem(uid, new PotRetry(_roomManager.ControlUtcNow.AddSeconds(30), "小号启动未成功"));
            else if (uid == current && row?.Status is "stale" or "missingAction" or "notOnline" or "cancelled")
                failedStarts = failedStarts.Add(uid);
            if (elsewhere.Contains(uid)) roster.Issues[uid] = "暂不可用";
            else if (roster.GameName(uid) is not { } name || !ready.Any(main => roster.GameName(main) is { } n && n != name))
                roster.Issues[uid] = "请核对游戏昵称是否缺失或重名";
            else if (binding == null) roster.Issues[uid] = "未绑定启动器，可自行连接";
            else if (view?.Settings?.Automatic != true) roster.Issues[uid] = "未授权自动启动，可自行连接";
            else if (device is not { Online: true, Paused: false }) roster.Issues[uid] = "启动器离线或已暂停";
            else if (failedStarts.Contains(uid) || row?.Status == "unknown") roster.Issues[uid] = "启动未确认，等待执行端连接";
            else if (retry.TryGetValue(uid, out var delayed) && delayed.AfterUtc > _roomManager.ControlUtcNow)
                roster.Issues[uid] = "小号暂未启动，等待自动重试";
            else return uid;
        }
        return null;
    }
}
