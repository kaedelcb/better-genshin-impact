using BgiCoordinatorServer.Gateway;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private readonly HostLaunchBroker? _hostLaunch;
    // 与成员变更共用 _batchGate。主动退房不登记重连资格。
    private readonly Dictionary<string, (string Scope, string Instance, DateTime At)> _holderDisconnects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, HashSet<string>>> _holderLaunchPresence = new(StringComparer.Ordinal);
    private sealed record HolderRoom(string Code, string Scope, bool Hoeing, string[] Members, string[] Holders,
        HolderLaunchSettings Settings, HashSet<string> Online, HashSet<string> Ready, bool Pot,
        Dictionary<string, string>? PurchaseInstances, string[] AutomaticHolders)
    {
        public string[] Candidates => Hoeing ? Members : Holders;
        public string[] Mains => Members.Except(Holders).ToArray();
    }

    // 调用方持有 _batchGate。旧团购请求不能被隐式解释成管理普通锄地成员。
    private HolderRoom? ReadHolderRoom(string code, string scope, ArtifactsGroupPurchaseSnapshot? eventBatch = null)
    {
        var reg = _controlRoomAuth.GetPurchaseRoom(code);
        // 传三不继承普通锄地或团购的自动唤醒规则。
        if (reg.RoomType == ControlRoomType.ChuanSan) return null;
        var settings = _hostLaunch!.ReadSettings(scope);
        var group = "CTRL_" + code;
        var members = reg.Uids;
        var connected = _roomManager.GetControlRoomPlayers(group)
            .Where(p => p.Online && !string.IsNullOrEmpty(p.ConnectionId)).ToList();
        var now = _roomManager.ControlUtcNow;
        var ready = connected.Where(p => RoomManager.HasLiveOnlineIntent(p, now))
            .Select(p => p.PlayerUid).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, string>? purchaseInstances = null;
        string[]? automaticHolders = null;
        string[] holders;
        var pot = reg.RoomType == ControlRoomType.Pot;
        if (pot)
        {
            holders = (ReadPotSettings(code)?.HolderUids ?? []).Intersect(reg.Uids).ToArray();
            // 旧房型的成员规则不参与罐子调度，也不据此自动启动整池。
            settings = settings with { HolderUids = null, Rules = null, DisabledRules = null, AutoReady = true };
        }
        else if (reg.Settings != null)
        {
            var purchase = GetPurchaseRuntime(group, readOnly: true);
            if (_purchaseReadErrors.ContainsKey(group)) return null;
            var snapshot = eventBatch ?? purchase?.State.Snapshot();
            // 角色调整只影响下一批。结批规则触发时也要用触发它的批次，不能唤起刚改成小号的主号。
            if (snapshot is { Started: true } && (!snapshot.Ended || eventBatch != null))
            {
                holders = snapshot.Holders.Select(h => h.Uid).Intersect(reg.Uids).ToArray();
                members = reg.Uids.Intersect(snapshot.Mains.Select(m => m.Uid).Concat(holders)).ToArray();
            }
            else if (!TryPurchaseRoles(reg.Uids, reg.Settings, out _, out holders)) return null;
            if (settings.HolderUids != null) settings = new(false, []);
            // 单独下线的小号仍可人工点选。主号再入房、任务事件和定时规则都不能替它撤销下线。
            var stopped = _hostLaunch!.ManuallyStoppedPurchaseHolders(scope);
            if (purchase != null) stopped.UnionWith(purchase.Recovery.WithdrawnHolders);
            automaticHolders = holders.Where(uid => !stopped.Contains(uid) && !_controlRoomAuth.IsBlocked(uid)).ToArray();

            // 保留连接事实以防重复拉起宿主。只有当前唯一执行端的控制回执和本人团购登记都有效，才算小号就绪。
            var unique = connected.GroupBy(p => p.PlayerUid).Where(g => g.Count() == 1).Select(g => g.Single())
                .Where(p => members.Contains(p.PlayerUid) && !string.IsNullOrWhiteSpace(p.ClientInstanceId)
                    && !_controlRoomAuth.IsBlocked(p.PlayerUid)
                    && (purchase == null || snapshot == null || PurchaseOwnerMatches(purchase, snapshot, p))).ToArray();
            purchaseInstances = unique.ToDictionary(p => p.PlayerUid, p => p.ClientInstanceId, StringComparer.Ordinal);
            ready.Clear();
            foreach (var player in unique)
            {
                var uid = player.PlayerUid;
                if (purchase == null || snapshot == null || HasPurchaseInstruction(purchase, uid, "ResetLocal")) continue;
                // 结批后重新登记待命只更新来源和代次，不回写上一批的历史结果。
                if (holders.Contains(uid))
                {
                    if (snapshot.Holders.Any(h => h.Uid == uid && (snapshot.Ended || h.Registered && !h.Withdrawn))
                        && CanCarryPurchaseHolder(group, purchase, uid, connected, now)) ready.Add(uid);
                }
                else if (!snapshot.Ended && IsPurchaseRegistered(snapshot, uid) && SamePurchaseSource(purchase, player)
                    && HasPurchaseReceipt(group, player, purchase.Generations.GetValueOrDefault(uid), now)) ready.Add(uid);
            }
        }
        else
        {
            holders = (settings.HolderUids ?? []).Intersect(reg.Uids).ToArray();
            if (settings.HolderUids == null) settings = new(false, [], []);
        }
        settings = settings with { Bindings = settings.Bindings.Where(b => holders.Contains(b.Uid)).ToArray() };
        return new(code, scope, !pot && reg.Settings == null, members, holders, settings,
            connected.Select(p => p.PlayerUid).ToHashSet(StringComparer.Ordinal), ready, pot, purchaseInstances, automaticHolders ?? holders);
    }

    private HashSet<string> Elsewhere(HolderRoom room) => _roomManager.GetAllControlRoomGroups()
        .Where(g => g != "CTRL_" + room.Code).SelectMany(_roomManager.GetControlRoomPlayers)
        .Where(p => p.Online && !string.IsNullOrEmpty(p.ConnectionId) && room.Holders.Contains(p.PlayerUid))
        .Select(p => p.PlayerUid).ToHashSet(StringComparer.Ordinal);

    // 在原停止与上线意图撤销的同一把锁内结清，不依赖已启动的小号先取到指令。
    private void CancelHolderRequestsOnStop(string group, IReadOnlyCollection<string>? targets)
    {
        if (_hostLaunch == null || !group.StartsWith("CTRL_", StringComparison.Ordinal)) return;
        try
        {
            if (_controlRoomAuth.GetHostLaunchScope(group[5..]) is { } scope && _hostLaunch.IsConfigured(scope))
                _hostLaunch.CancelForUserStop(scope, targets);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "小号请求撤销未确认，不阻断原停止指令"); }
    }

    private void ObserveHolderLaunch(string group)
    {
        if (_hostLaunch == null || !group.StartsWith("CTRL_", StringComparison.Ordinal)) return;
        try
        {
            lock (_batchGate)
                if (_controlRoomAuth.GetHostLaunchScope(group[5..]) is { } scope && _hostLaunch.IsConfigured(scope))
                    RefreshHolderLaunch(scope);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "小号管理观察失败，不影响原房间流程"); }
    }

    internal bool RefreshHolderLaunch(string scope)
    {
        var separator = scope.IndexOf(':');
        if (_hostLaunch == null || separator <= 0) return false;
        var code = scope[..separator];
        lock (_batchGate)
        {
            if (_controlRoomAuth.GetHostLaunchScope(code) != scope) return false;
            if (!_hostLaunch.IsConfigured(scope)) return true;
            if (IsChuanSanRoom("CTRL_" + code)) return true;
            if (ReadHolderRoom(code, scope) is { } room) ObserveHolders(room);
            // 无法确认在途名单时保留原请求，阻止本次设备轮询继续派发，下次读取时再核对。
            else if (_purchaseReadErrors.TryGetValue("CTRL_" + code, out var reason)) throw new IOException(reason);
            else _hostLaunch.Reconcile(scope, [], new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), false);
            return true;
        }
    }

    private void ObserveHolders(HolderRoom room, bool seed = true, bool force = false,
        IReadOnlySet<string>? newBindings = null)
    {
        var broker = _hostLaunch!;
        var demand = new HashSet<string>();
        var newlyNeeded = new HashSet<string>();
        var toStop = new HashSet<string>();
        var configured = room.Settings;
        if (room.Pot)
        {
            if (configured.Automatic && PotHolderDemand(room.Code) is { } uid && room.Holders.Contains(uid))
                demand.Add(uid);
            var outside = Elsewhere(room);
            // 只有调度产生新的唤醒需求才发一次。查看/同步房间不重试已失败的启动动作。
            const int potSlot = -1;
            var last = _holderLaunchPresence.GetValueOrDefault(room.Scope)?.GetValueOrDefault(potSlot);
            var wake = seed && demand.Count != 0 && !demand.Overlaps(room.Online) && !demand.Overlaps(outside)
                && (last == null || !last.SetEquals(demand) || newBindings?.Overlaps(demand) == true);
            broker.Observe(room.Scope, room.Holders, room.Online, demand.Count != 0, false);
            broker.Reconcile(room.Scope, room.Holders, room.Online, outside, demand, wake);
            if (wake)
                broker.Request(room.Scope, demand, room.Online, "start", true, false, followPresence: true, newCycle: true, elsewhere: outside);
            if (seed) _holderLaunchPresence[room.Scope] = demand.Count == 0 ? [] : new() { [potSlot] = demand };
            return;
        }
        var rules = configured.EffectiveRules() ?? [new HolderRule(room.Hoeing ? "ready" : "joined", "start")];
        var previous = _holderLaunchPresence.GetValueOrDefault(room.Scope);
        var active = new Dictionary<int, HashSet<string>>();
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (rule.When is not ("joined" or "ready") || rule.Operation == "start" && !configured.Automatic) continue;
            var members = rule.Members is { Count: > 0 } ? rule.Members.Intersect(room.Mains).ToArray() : room.Mains;
            var present = members.Intersect(rule.When == "ready" ? room.Ready : room.Online).ToHashSet();
            if (present.Count == 0 || present.Count < (rule.Count == 0 ? members.Length : rule.Count)) continue;
            active[i] = present;
            var targets = rule.Targets is { Count: > 0 } ? room.AutomaticHolders.Intersect(rule.Targets).ToArray() : room.AutomaticHolders;
            if (rule.Operation == "stop")
            {
                if (previous != null && (!previous.TryGetValue(i, out var prior) || !present.IsSubsetOf(prior)))
                    toStop.UnionWith(targets);
                continue;
            }
            demand.UnionWith(targets);
            var triggered = force || previous == null || !previous.TryGetValue(i, out var old) || !present.IsSubsetOf(old);
            foreach (var uid in targets)
            {
                if (!triggered && newBindings?.Contains(uid) != true) continue;
                // 已入房不代表有有效的锄地报名。已消费报名、正在执行的成员不能自动报名下一批。
                if (!room.Online.Contains(uid) || room.Hoeing && configured.AutoReady && !room.Ready.Contains(uid)
                    && !HasUnsettledControlRoomBatch("CTRL_" + room.Code, uid)) newlyNeeded.Add(uid);
            }
        }
        _holderLaunchPresence[room.Scope] = active;
        var elsewhere = room.Holders.Length == 0 ? new HashSet<string>() : Elsewhere(room);
        broker.Observe(room.Scope, room.Holders, room.Online, demand.Count > 0, false);
        var cycle = seed && previous is { Count: 0 } && active.Count != 0 && !HolderBatchActive(room);
        broker.Reconcile(room.Scope, room.Holders, room.Online, elsewhere, demand, cycle,
            purchaseReconnect: room.PurchaseInstances == null ? null : uid => HolderReconnectInstance(room, uid));
        if (seed && newlyNeeded.Count != 0)
            broker.Request(room.Scope, newlyNeeded, room.Online, "start", true, false, followPresence: true, elsewhere: elsewhere);
        if (seed && toStop.Count > 0)
            broker.Request(room.Scope, toStop, room.Online, "stop", true, false, elsewhere: elsewhere);
        if (seed && configured.Rules is { Count: > 0 })
            broker.Evaluate(room.Scope, room.AutomaticHolders, room.Mains, room.Online, elsewhere,
                holderInstance: uid => HolderReconnectInstance(room, uid));
    }

    private void ObserveHolderDisconnect(ControlRoomSession session, string connectionId)
    {
        if (_hostLaunch == null || session.Observer || string.IsNullOrEmpty(session.ClientInstanceId)
            || _roomManager.GetUidByConnectionId(session.Group, connectionId) != session.PlayerUid) return;
        try
        {
            if (_controlRoomAuth.GetHostLaunchScope(session.Group[5..]) is not { } scope
                || !_holderLaunchPresence.ContainsKey(scope)
                || !_hostLaunch.ReadSettings(scope).Bindings.Any(b => b.Uid == session.PlayerUid)) return;
            var now = _roomManager.ControlUtcNow;
            foreach (var entry in _holderDisconnects.Where(p => now - p.Value.At >= HostLaunchBroker.QueueLifetime).ToArray())
                _holderDisconnects.Remove(entry.Key);
            _holderDisconnects[session.PlayerUid] = (scope, session.ClientInstanceId, now);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "记录小号断线失败"); }
    }

    private void ObserveHolderConnection(string group, string uid)
    {
        // 进入别房即放弃原房的断线补发，不能等原房下一次定时核对。
        if (!_holderDisconnects.Remove(uid, out var lost)) return;
        try
        {
            if (lost.Scope != _controlRoomAuth.GetHostLaunchScope(group[5..]))
                _hostLaunch?.CancelReconnectStop(lost.Scope, uid);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "切房撤销小号断线下线请求未确认"); }
    }

    private string? HolderReconnectInstance(HolderRoom room, string uid)
    {
        var group = "CTRL_" + room.Code;
        if (!room.Online.Contains(uid))
            return _holderDisconnects.TryGetValue(uid, out var lost) && lost.Scope == room.Scope
                && _roomManager.ControlUtcNow - lost.At < HostLaunchBroker.QueueLifetime ? lost.Instance : null;
        var matches = _roomManager.GetControlRoomPlayers(group)
            .Where(p => p.Online && p.PlayerUid == uid && !string.IsNullOrEmpty(p.ConnectionId)).ToArray();
        return matches.Length == 1 ? matches[0].ClientInstanceId : null;
    }

    // 只告知当前正式成员需要监听哪些本机事件。批次、定时及其他成员的规则不用发往本机。
    private static HolderRule[]? TaskRulesFor(HolderRoom room, string uid)
    {
        if (room.PurchaseInstances != null && (!room.PurchaseInstances.ContainsKey(uid) || !room.Mains.Contains(uid))) return null;
        if (room.Settings.EffectiveRules() is not { Count: > 0 } rules || room.Settings.Bindings.Count == 0) return null;
        var matches = rules.Where(rule => rule.When is "taskStart" or "taskEnd" or "taskSuccess"
                && rule.TaskType is "group" or "dragon" or "workflow"
                && (rule.Operation != "start" || room.Settings.Automatic)
                && (rule.Members is { Count: > 0 } ? rule.Members.Contains(uid) : room.Mains.Contains(uid))
                && (rule.Targets is not { Count: > 0 } || room.Settings.Bindings.Any(b => rule.Targets.Contains(b.Uid))))
            .Select(r => new HolderRule(r.When, r.Operation, TaskType: r.TaskType, TaskName: r.TaskName)).Distinct().ToArray();
        return matches.Length == 0 ? null : matches;
    }

    private bool HolderBatchActive(HolderRoom room) => room.Hoeing
        ? _controlBatches.GetValueOrDefault("CTRL_" + room.Code) is { IsTerminal: false }
        : room.Pot ? PotRoomBusy("CTRL_" + room.Code) : PurchaseRoomBusy("CTRL_" + room.Code);

    internal HolderLaunchRoomReply ManageMemberHolderLaunch(string uid, string password, HolderLaunchRoomRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RoomCode)
            || request.Operation is not ("read" or "save") && !(request.Managed && request.Operation == "peek"))
            return new(Message: "档案仅支持查看和保存小号设置", Accepted: false);
        var member = _controlRoomAuth.ReadMemberRegistration(request.RoomCode, uid, password);
        lock (_batchGate)
        {
            if (!_controlRoomAuth.IsCurrentMember(member, uid))
                return new(Message: "未确认登记成员身份，请核对房号和入房密码", Accepted: false);
            return ManageHolderLaunch(null, request, uid);
        }
    }

    internal HolderLaunchRoomReply ManageHolderLaunch(GatewayHandlerContext ctx, HolderLaunchRoomRequest request) =>
        ManageHolderLaunch(ctx, request, null);

    private HolderLaunchRoomReply ManageHolderLaunch(GatewayHandlerContext? ctx, HolderLaunchRoomRequest request, string? memberUid)
    {
        static HolderLaunchRoomReply Reject(string reason) => new(Message: reason, Accepted: false, SupportsManagement: true);
        if (_hostLaunch is not { } broker) return Reject("服务端未启用小号管理");
        lock (_batchGate)
        {
            var code = request.RoomCode;
            if (string.IsNullOrWhiteSpace(code) || _controlRoomAuth.GetHostLaunchScope(code) is not { } scope) return Reject("未找到指定房间");
            var group = "CTRL_" + code;
            var executor = ctx == null ? null : _roomManager.GetControlRoomPlayers(group).FirstOrDefault(p => p.Online && p.ConnectionId == ctx.ConnectionId);
            var sender = ctx == null ? memberUid : executor?.PlayerUid ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId);
            if (sender == null || !ControlRoomAuth.IsMemberUid(sender) || !_controlRoomAuth.GetPurchaseRoom(code).Uids.Contains(sender))
                return Reject("请先连接此房间");
            if (request.Operation == "withdrawSelf" && request.Managed && executor != null)
            {
                if (IsPotRoom(group)) StopPotTargets(group, [sender]);
                if (broker.IsConfigured(scope)) broker.CancelForUserStop(scope, [sender]);
                return new(SupportsManagement: true);
            }
            if (request.Operation is "sync" or "peek" or "task" && !_hostLaunch.IsConfigured(scope))
                return new(SupportsManagement: true);
            if (_controlRoomAuth.ReadChuanSanRegistration(code) is { } reg)
            {
                var environments = reg.Members.Except(reg.Settings.MainUids).ToArray();
                var online = _roomManager.GetControlRoomPlayers(group).Where(p => p.Online).Select(p => p.PlayerUid).ToHashSet();
                var view = broker.View(scope, environments, online) with { IsChuanSan = true };
                if (request.Operation == "read") return view with { SupportsManagement = true };
                if (request.Operation == "pair" && ctx != null) return view with { PairCode = broker.MakePairCode(scope), SupportsManagement = true };
                if (request.Operation == "save" && request.Settings is { } changed && sender == reg.Owner && !ChuanSanBusy(group))
                {
                    var bindings = new HolderLaunchSettings(false, changed.Bindings, environments, false, changed.IntervalSeconds);
                    if (!broker.SetSettings(scope, bindings, environments)) return Reject("请核对小号环境与启动器动作");
                    return broker.View(scope, environments, online) with { IsChuanSan = true, SupportsManagement = true, Message = "已保存传三环境绑定" };
                }
                if (request.Operation is "sync" or "peek" or "task") return new(SupportsManagement: true);
                return Reject("传三只按本批需求启动小号，请在空闲时由创建者配置运行环境");
            }
            if (ReadHolderRoom(code, scope) is not { } room)
                return Reject(_purchaseReadErrors.GetValueOrDefault(group) ?? "请先设置团购房间的至少一个主号和至少三个占位小号");
            if (!request.Managed && room.Pot) return Reject("请更新助手后管理罐子房小号");
            if (!request.Managed && room.Hoeing) return Reject("请更新助手后管理锄地房小号");
            var purchaseInstance = executor == null ? null : room.PurchaseInstances?.GetValueOrDefault(sender);
            var currentExecutor = room.PurchaseInstances == null || purchaseInstance != null && purchaseInstance == executor?.ClientInstanceId;
            HolderLaunchRoomReply View() => broker.ManagedView(scope, room.Candidates, room.Online, room.Ready, room.Hoeing,
                room.Pot, room.PurchaseInstances) with { Settings = room.Settings, IsPot = room.Pot };
            switch (request.Operation)
            {
                case "peek" when ctx == null && request.Managed:
                case "sync" when executor != null && request.Managed:
                    var instruction = room.Holders.Contains(sender) && (ctx == null || currentExecutor)
                        ? broker.InstructionFor(scope, sender, ctx == null, purchaseInstance) : null;
                    // 异房只能查询启动请求。原房已经报名等人时，自动切房不能把这份报名当成人工撤回。
                    if (ctx == null && instruction is { Automatic: true } && _roomManager.GetAllControlRoomGroups()
                        .Any(g => g != group && _roomManager.HasLiveOnlineIntent(g, sender, _roomManager.ControlUtcNow)))
                        instruction = null;
                    // BatchCompleted 只说明整批结清。个人后续动作在小号确认前仍由团购持有。
                    if (instruction is { Operation: "stop", Automatic: true, WaitForIdle: true }
                        && (HolderBatchActive(room) || !room.Hoeing && GetPurchaseRuntime(group) is { } purchase
                            && HasPurchaseInstruction(purchase, sender, "CompletionAction")))
                    {
                        broker.Report(scope, sender, instruction.Id, "busy", waitingForRoom: true, purchaseInstance: purchaseInstance);
                        instruction = null;
                    }
                    return new(IsHoeing: room.Hoeing, Instruction: instruction, SupportsManagement: true,
                        TaskRules: ctx == null ? null : TaskRulesFor(room, sender), IsPot: room.Pot);
                case "report" when executor != null && request.Managed && room.Holders.Contains(sender):
                    if (!currentExecutor) return Reject("本机团购小号的唯一执行端尚未确认");
                    if (purchaseInstance != null && request.Result == "ready" && !room.Ready.Contains(sender))
                        return Reject("尚未确认本机当前的团购报名，等待重新同步");
                    return new(Accepted: broker.Report(scope, sender, request.RequestId, request.Result,
                        purchaseInstance: purchaseInstance), SupportsManagement: true);
                case "task" when executor != null && request.Managed && request.TaskEvent is
                    { Type: "group" or "dragon" or "workflow", Phase: "start" or "success" or "failed",
                        RunId.Length: > 0 and <= 128, Name.Length: > 0 and <= 256 } task:
                    if (room.PurchaseInstances != null && (!currentExecutor || !room.Mains.Contains(sender)))
                        return Reject("当前执行端不是本批可触发小号任务的主号");
                    if (room.Settings.Rules is { Count: > 0 })
                        broker.Evaluate(scope, room.AutomaticHolders, room.Mains, room.Online, Elsewhere(room),
                            task with { RunId = sender + "/" + task.RunId }, [sender]);
                    return new(SupportsManagement: true);
                case "read":
                    if (ctx != null && broker.IsConfigured(scope)) ObserveHolders(room);
                    return View();
                case "pair" when ctx != null:
                    return View() with { PairCode = broker.MakePairCode(scope) };
                case "save" when request.Settings is { } edited:
                    if (room.Pot) edited = edited with { Rules = null, DisabledRules = null, AutoStop = false };
                    var selected = room.Hoeing ? edited.HolderUids ?? [] : room.Holders;
                    if (selected.Count > room.Members.Length || selected.Distinct().Count() != selected.Count
                        || selected.Except(room.Members).Any()) return Reject("小号必须从本房间的登记成员中选择");
                    if (!request.Managed) edited = room.Settings with { Automatic = edited.Automatic, Bindings = edited.Bindings };
                    edited = edited with { HolderUids = room.Hoeing ? selected : null, IntervalSeconds = room.Hoeing ? edited.IntervalSeconds : 60 };
                    if (edited.StopMode is not ("offline" or "game" or "bgi" or "assistant" or "session")
                        || !ValidHolderRules(edited, selected, room.Members) || !broker.SetSettings(scope, edited, selected))
                        return Reject("小号、设备动作或自动化规则无效，请检查设置");
                    var added = edited.Bindings.Except(room.Settings.Bindings).Select(b => b.Uid).ToHashSet(StringComparer.Ordinal);
                    room = ReadHolderRoom(code, scope)!;
                    ObserveHolders(room, seed: ctx != null, force: ctx != null && !request.Managed, newBindings: added);
                    return View() with { Message = "小号管理设置已保存" };
                case "start" when ctx != null:
                case "stop" or "cancelStart" or "cancelStop" when ctx != null && request.Managed:
                    var bound = room.Settings.Bindings.Select(b => b.Uid).ToArray();
                    if (request.Uid != null && request.Uids != null || request.Uids is { Count: 0 or > 64 }) return Reject("无效的目标选择");
                    var targets = request.Uid != null ? new[] { request.Uid } : request.Uids?.Distinct().ToArray() ?? bound;
                    if (targets.Length == 0 || targets.Except(bound).Any()) return Reject("请选择本房间已绑定的小号");
                    ObserveHolders(room);
                    var other = Elsewhere(room);
                    if (request.Operation == "stop" && targets.All(other.Contains)) return Reject("目标正在其他房间，不执行原房间下线");
                    if (room.Pot && request.Operation is "cancelStart" or "stop") StopPotTargets(group, targets);
                    broker.Request(scope, targets, room.Online, request.Operation, false, request.Uid != null, elsewhere: other);
                    return View() with { Message = "已受理小号操作，请查看各小号状态" };
                default: return Reject("当前连接不支持此小号操作");
            }
        }
    }

    private static bool ValidHolderRules(HolderLaunchSettings settings, IReadOnlyList<string> holders, string[] members) =>
        settings.Rules == null || settings.Rules.Count <= 48
            && (settings.DisabledRules == null || settings.DisabledRules.Count <= settings.Rules.Count
                && settings.DisabledRules.All(i => i >= 0 && i < settings.Rules.Count))
            && settings.Rules.All(r => r != null
            && r.Operation is "start" or "stop" && r.When is "joined" or "ready" or "time" or "batch" or "absent" or "uptime" or "taskStart" or "taskSuccess" or "taskEnd"
            && (!r.When.StartsWith("task", StringComparison.Ordinal) || r.TaskType is "group" or "dragon" or "workflow" or "hoeing" or "purchase")
            && r.Count is >= 0 and <= 64 && r.Minutes is >= 0 and <= 525600 && r.Days is >= 1 and <= 127
            && (r.When != "time" || TimeOnly.TryParseExact(r.Time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _)) && r.TaskName is not { Length: > 256 }
            && (r.Members == null || r.Members.Count <= 64 && !r.Members.Except(members).Any())
            && (r.Targets == null || r.Targets.Count <= 64 && !r.Targets.Except(holders).Any()));
}
