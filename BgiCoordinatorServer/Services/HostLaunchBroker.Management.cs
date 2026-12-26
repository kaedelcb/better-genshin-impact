using System.Text.Json;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class HostLaunchBroker
{
    // 设备任务有短期派发编号。成员请求跨重试保持不变，旧房迟到回执不能改变新房状态。
    private sealed class MemberRun
    {
        public required HolderLaunchBinding Binding { get; init; }
        public required HolderInstruction Instruction { get; set; }
        public required DateTimeOffset Changed { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public string Status { get; set; } = "queued";
        public string? Lease { get; set; }
        // 已实际进过房的这次启动，不再处于“等待首次上线”的防重窗口。
        public string? ConnectedLease { get; set; }
        // 团购首次向唯一执行端交付后允许同实例换连接，不把原请求交给同 UID 的另一台助手。
        public string? PurchaseInstance { get; set; }
        public bool Suppressed { get; set; }
        public bool FollowPresence { get; set; }
        public bool Bypass { get; set; }
        public bool AwaitDeparture { get; set; }
        public string? Detail { get; set; }
    }

    private sealed class Activity
    {
        public Dictionary<string, MemberRun> Runs { get; init; } = [];
        public Dictionary<string, DateTimeOffset> Events { get; init; } = [];
        public List<DueAction> Delayed { get; init; } = [];
    }

    private Dictionary<string, Activity>? _activities;
    private string ActivityFile => path + ".activity";
    private Activity State(string scope)
    {
        _activities ??= File.Exists(ActivityFile)
            ? JsonSerializer.Deserialize<Dictionary<string, Activity>>(File.ReadAllText(ActivityFile)) ?? throw new IOException("小号状态文件为空")
            : new();
        if (!_activities.TryGetValue(scope, out var state)) _activities.Add(scope, state = new());
        return state;
    }

    private void SaveActivity()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ActivityFile)!);
        var temp = ActivityFile + ".writing";
        File.WriteAllText(temp, JsonSerializer.Serialize(_activities));
        File.Move(temp, ActivityFile, true);
    }

    private static bool Current(MemberRun run, HolderLaunchSettings settings) => settings.Bindings.Contains(run.Binding);
    private static bool Pending(MemberRun run) => run.Status is "queued" or "dispatching" or "started" or "waitingIdle" or "stopping" or "closeQueued" or "closing";
    private static bool SameEnvironment(MemberRun a, HolderLaunchBinding b) => a.Binding.Uid == b.Uid && a.Binding.ActionId == b.ActionId;

    private void Supersede(string scope, MemberRun run, string status = "cancelled")
    {
        _work.Remove((scope, PurchaseCaller, run.Binding.Uid));
        run.Status = status;
        run.AwaitDeparture = false;
        run.Detail = null;
        run.Changed = _clock.GetUtcNow();
    }

    // 传三仅在启动器明确失败或队列过期时再试。设备已经自行重试过、回执未知或人工撤回均不重发。
    internal bool CanRetryChuanSanWake(string scope, string uid)
    {
        lock (_gate)
        {
            if (!_work.TryGetValue((scope, PurchaseCaller, uid), out var work)) return false;
            Refresh(work, _clock.GetUtcNow());
            return work.Status is "failed" or "expired" && work.Attempts < 2 && work.RetryAllowed
                && State(scope).Runs.GetValueOrDefault(uid) is { Suppressed: false, Instruction.Operation: "start" };
        }
    }

    internal HashSet<string> ManuallyStoppedPurchaseHolders(string scope)
    {
        lock (_gate) return State(scope).Runs.Values
            .Where(run => run.Instruction is { Operation: "stop", Automatic: false } && run.Status is not ("cancelled" or "stale"))
            .Select(run => run.Binding.Uid).ToHashSet(StringComparer.Ordinal);
    }

    internal void CancelReconnectStop(string scope, string uid)
    {
        lock (_gate)
            if (State(scope).Delayed.RemoveAll(d => d.Uid == uid && d.ReconnectInstance != null) != 0)
            {
                TraceHolder(scope, $"取消补发 UID={uid}，小号已切房");
                SaveActivity();
            }
    }

    // 普通全停止不是小号下线。撤销原请求（包括尚未首轮同步的报名和延迟动作），不生成关闭指令。
    internal void CancelForUserStop(string scope, IReadOnlyCollection<string>? targets)
    {
        lock (_gate)
        {
            var state = State(scope);
            bool Affected(string uid) => targets == null || targets.Contains(uid);
            var changed = state.Delayed.RemoveAll(d => Affected(d.Uid)) != 0;
            foreach (var run in state.Runs.Values)
            {
                var purchaseStart = run.PurchaseInstance != null && run.Instruction.Operation == "start"
                    && run.Status is "online" or "offline";
                if (!Affected(run.Binding.Uid) || run.Status == "closing"
                    || !Pending(run) && run.Status != "unknown" && !purchaseStart) continue;
                // 已经交给设备的动作只能结账，不能重试；保留回执以便其它小号沿用实际启动间隔。
                var key = (scope, PurchaseCaller, run.Binding.Uid);
                var sent = _work.GetValueOrDefault(key);
                Supersede(scope, run);
                if (sent is { Status: "dispatching" })
                {
                    sent.RetryAllowed = false;
                    _work[key] = sent;
                }
                run.Suppressed = true;
                changed = true;
            }
            if (changed) SaveActivity();
        }
    }

    // A room can request work only for its own bindings. The independent launcher never receives a program or password.
    internal void Request(string scope, IReadOnlyCollection<string> targets, IReadOnlySet<string> online,
        string operation, bool automatic, bool single, bool followPresence = false, bool newCycle = false,
        IReadOnlySet<string>? elsewhere = null)
    {
        lock (_gate)
        {
            var settings = ReadSettings(scope);
            var state = State(scope);
            var now = _clock.GetUtcNow();
            var changed = false;
            foreach (var binding in settings.Bindings.Where(b => targets.Contains(b.Uid)))
            {
                var uid = binding.Uid;
                var run = state.Runs.GetValueOrDefault(uid);
                if (run?.Binding != binding) run = null;
                if (operation is "cancelStart" or "cancelStop")
                {
                    if (operation == "cancelStop")
                        changed |= state.Delayed.RemoveAll(d => d.Uid == uid && d.ReconnectInstance != null) != 0;
                    if (run != null && Pending(run) && run.Instruction.Operation == (operation == "cancelStart" ? "start" : "stop"))
                    {
                        Supersede(scope, run);
                        run.Suppressed = operation == "cancelStart";
                        changed = true;
                    }
                    continue;
                }
                if (automatic && run?.Suppressed == true && !newCycle)
                { TraceHolder(scope, $"跳过自动 {operation} UID={uid}，原请求状态={run.Status}，已抑制"); continue; }
                if (automatic && operation == "start" && _activities!.Any(p => p.Key != scope
                    && p.Value.Runs.TryGetValue(uid, out var prior) && SameEnvironment(prior, binding)
                    && !prior.Instruction.Automatic && (Pending(prior) || prior.Suppressed && prior.Status != "stale" && !newCycle)))
                { TraceHolder(scope, $"跳过自动启动 UID={uid}，其他房间的人工指令仍有效"); continue; }
                if (automatic && run is { Instruction.Automatic: false } && Pending(run)
                    && !(operation == "stop" && online.Contains(uid) && run.Instruction.Operation == "start"))
                { TraceHolder(scope, $"跳过自动 {operation} UID={uid}，人工请求尚未完成"); continue; }
                var activeHere = online.Contains(uid);
                var activeElsewhere = elsewhere?.Contains(uid) == true;
                if (operation == "start")
                {
                    // 已连接但未报名的锄地成员只领报名指令，不经过宿主启动队列。
                    if (automatic && activeHere && run?.Instruction.Operation != "stop"
                        && !(followPresence && settings.HolderUids != null && settings.AutoReady))
                    { TraceHolder(scope, $"跳过自动启动 UID={uid}，已连接本房间"); continue; }
                    if (automatic && run?.Status is "waitingIdle" or "stopping" or "closeQueued" or "closing")
                    { TraceHolder(scope, $"跳过自动启动 UID={uid}，下线未结清，状态={run.Status}"); continue; }
                    var bypass = !automatic && single;
                    var key = (scope, PurchaseCaller, uid);
                    if (run is { Instruction.Operation: "start" } && !run.Suppressed)
                    {
                        if (run.Status == "dispatching" || run.Status == "unknown" && !bypass
                            || run.Status == "started" && !bypass && now - run.Changed < TimeSpan.FromMinutes(3)) continue;
                        if (run.Status == "queued" && _work.ContainsKey(key))
                        {
                            if (automatic) continue;
                            Enqueue(scope, PurchaseCaller, [ToTarget(binding)], true, Pacing(settings) with { Bypass = bypass });
                            run.Instruction = run.Instruction with { Automatic = false };
                            run.Bypass |= bypass;
                            run.Changed = now;
                            changed = true;
                            continue;
                        }
                    }
                    if (run != null) Supersede(scope, run);
                    foreach (var (oldScope, old) in _activities!)
                    {
                        if (oldScope == scope || !old.Runs.TryGetValue(uid, out var other) || !SameEnvironment(other, binding)) continue;
                        Supersede(oldScope, other, "stale");
                        other.Suppressed = true;
                        other.Lease = null;
                        other.StartedAt = null;
                    }
                    var instruction = new HolderInstruction(Secret(), "start", uid, RoomCode(scope), settings.StopMode,
                        automatic, false, settings.AutoReady);
                    // 已在另一房间运行的小号由该助手读取待切房请求，避免重复启动本机多用户。
                    state.Runs[uid] = new MemberRun { Binding = binding, Instruction = instruction, Changed = now,
                        StartedAt = activeHere || activeElsewhere ? (automatic ? run?.StartedAt ?? now : now) : null,
                        Status = activeHere || activeElsewhere ? "started" : "queued", Lease = activeHere ? run?.Lease : null,
                        ConnectedLease = run?.ConnectedLease, FollowPresence = followPresence, Bypass = bypass };
                    TraceHolder(scope, $"生成启动请求 UID={uid} 请求={instruction.Id} 自动={automatic} 状态={state.Runs[uid].Status}");
                    if (!activeHere && !activeElsewhere)
                        Enqueue(scope, PurchaseCaller, [ToTarget(binding)], !followPresence, Pacing(settings) with { Bypass = bypass });
                    changed = true;
                }
                else if (operation == "stop")
                {
                    if (activeElsewhere || run?.Status == "stale" && !activeHere)
                    { TraceHolder(scope, $"跳过下线 UID={uid}，已切房或原请求失效"); continue; }
                    if (run is { Instruction.Operation: "stop" } && (Pending(run) && !(run.Instruction.Automatic && !automatic && run.Status is "waitingIdle" or "stopping")
                        || !activeHere && run.Status is "stopped" or "closed"))
                    { TraceHolder(scope, $"跳过重复下线 UID={uid}，原请求状态={run.Status}"); continue; }
                    if (automatic && !activeHere && run?.Status is not ("queued" or "started" or "dispatching"))
                    { TraceHolder(scope, $"跳过自动下线 UID={uid}，未连接本房间"); continue; }
                    var queuedOnly = run?.Status == "queued" && !activeHere;
                    var alreadyOffline = !activeHere && run?.Status is not ("started" or "dispatching" or "unknown");
                    if (run != null) Supersede(scope, run);
                    var mode = settings.StopMode;
                    var device = DeviceState(binding.DeviceId);
                    var action = device.Actions.FirstOrDefault(a => a.Id == binding.ActionId && a.Uid == uid);
                    var session = mode == "session" && !queuedOnly;
                    var custom = session && action?.CloseKind == "custom" && device.SupportsManagement && run?.Lease != null;
                    var stop = new MemberRun { Binding = binding, Changed = now, Lease = run?.Lease,
                        StartedAt = run?.StartedAt, Suppressed = true, Status = "stopping",
                        Instruction = new(Secret(), "stop", uid, RoomCode(scope), mode, automatic, automatic && settings.WaitForIdle,
                            false, custom ? run!.Lease : null, binding) };
                    if (queuedOnly || alreadyOffline && mode == "offline") stop.Status = "stopped";
                    else if (session && !custom && !(action?.CloseKind == "session" && device.SupportsManagement))
                    {
                        stop.Status = "failed";
                        stop.Detail = "未确认本次启动归属或本机关闭授权，请检查小号启动器的关闭设置";
                    }
                    else if (!activeHere && custom && !automatic) stop.Status = "closeQueued";
                    state.Runs[uid] = stop;
                    TraceHolder(scope, $"生成下线请求 UID={uid} 请求={stop.Instruction.Id} 方式={mode} 自动={automatic} 状态={stop.Status} {stop.Detail}");
                    changed = true;
                }
            }
            if (changed) SaveActivity();
        }
    }

    internal HolderInstruction? InstructionFor(string scope, string uid, bool peek, string? purchaseInstance = null)
    {
        lock (_gate)
        {
            var run = State(scope).Runs.GetValueOrDefault(uid);
            if (run == null || !Current(run, ReadSettings(scope))
                || run.PurchaseInstance != null && run.PurchaseInstance != purchaseInstance) return null;
            var start = run.Instruction.Operation == "start" && run.Status is "dispatching" or "started" or "unknown"
                && _clock.GetUtcNow() - run.Changed < QueueLifetime;
            if (!start && (peek || run.Status is not ("waitingIdle" or "stopping"))) return null;
            if (!peek && purchaseInstance != null && run.PurchaseInstance == null)
            {
                run.PurchaseInstance = purchaseInstance;
                SaveActivity();
            }
            return run.Instruction;
        }
    }

    internal bool Report(string scope, string uid, string? id, string? result, bool waitingForRoom = false,
        string? purchaseInstance = null)
    {
        lock (_gate)
        {
            var run = State(scope).Runs.GetValueOrDefault(uid);
            if (run == null || id != run.Instruction.Id || !Current(run, ReadSettings(scope))
                || run.PurchaseInstance != purchaseInstance) return false;
            if (run.Status is "closed" or "stopped" or "closeQueued" or "closing" or "closeSent" or "online")
                return result == (run.Status == "online" ? "ready" : run.Status == "closeSent" ? "closeSent" : "stopped");
            if (InstructionFor(scope, uid, false, purchaseInstance) is not { } instruction) return false;
            var next = result switch
            {
                "ready" when instruction.Operation == "start" => "online",
                "busy" when instruction.Operation == "stop" => "waitingIdle",
                "stopped" when instruction.Operation == "stop" => instruction.LeaseId != null ? "closeQueued" : "stopped",
                "closeSent" when instruction is { Operation: "stop", Mode: "session", LeaseId: null } => "closeSent",
                "stale" => "stale", "failed" => "failed", _ => null
            };
            if (next == null) return false;
            if (run.Status == next) return true;
            // 宿主关闭要等小号的实际控制连接退出，收到助手“已收尾”并不代表助手已退出。
            run.AwaitDeparture = next == "closeQueued" || next == "stopped" && instruction.Mode == "assistant";
            TraceHolder(scope, $"{(waitingForRoom ? "等待房间批次或收尾动作" : "助手回执")} UID={uid} 请求={id} 结果={result} 状态={next}");
            run.Status = next;
            run.Changed = _clock.GetUtcNow();
            if (next == "online") run.StartedAt ??= run.Changed;
            SaveActivity();
            return true;
        }
    }
}
