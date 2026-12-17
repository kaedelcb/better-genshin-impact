using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class HostLaunchBroker
{
    internal void Reconcile(string scope, IReadOnlyCollection<string> holders, IReadOnlySet<string> online,
        IReadOnlySet<string> elsewhere, IReadOnlySet<string> demand, bool resumeCycle,
        Func<string, string?>? purchaseReconnect = null)
    {
        lock (_gate)
        {
            var settings = ReadSettings(scope);
            var state = State(scope);
            var now = _clock.GetUtcNow();
            var changed = false;
            foreach (var (uid, run) in state.Runs.ToArray())
            {
                var key = (scope, PurchaseCaller, uid);
                var here = online.Contains(uid);
                if (!holders.Contains(uid) || !Current(run, settings))
                {
                    state.Runs.Remove(uid);
                    _work.Remove(key);
                    changed = true;
                    continue;
                }
                if (resumeCycle && run.Suppressed && !Pending(run)) { run.Suppressed = false; changed = true; }
                if (run.Instruction.Operation == "stop")
                {
                    var priorStatus = run.Status;
                    if (elsewhere.Contains(uid) && (Pending(run) || run.AwaitDeparture))
                    { Supersede(scope, run, "stale"); run.AwaitDeparture = false; changed = true; }
                    else if (run.AwaitDeparture && !here)
                    { run.AwaitDeparture = false; changed = true; }
                    else if (run.AwaitDeparture && now - run.Changed >= QueueLifetime)
                    { run.AwaitDeparture = false; run.Status = "unknown"; changed = true; }
                    else if (run.Status == "closing" && now - run.Changed >= DeliveryWindow)
                    { run.Status = "unknown"; changed = true; }
                    else if (run.Status is "stopping" or "closeQueued" && now - run.Changed >= QueueLifetime)
                    { run.Status = "expired"; changed = true; }
                    if (priorStatus != run.Status) TraceHolder(scope, $"下线跟踪 UID={uid} 请求={run.Instruction.Id} {priorStatus} → {run.Status}");
                    continue;
                }
                if (here && run.Lease != null && run.ConnectedLease != run.Lease)
                {
                    run.ConnectedLease = run.Lease;
                    changed = true;
                }
                // 团购助手已进房、尚未确认报名时断网。只保留原请求给原实例，沿用原期限，不重发宿主启动。
                if (!here && run.Status == "started" && now - run.Changed < QueueLifetime && !elsewhere.Contains(uid)
                    && purchaseReconnect?.Invoke(uid) is { Length: > 0 } lost
                    && (run.PurchaseInstance == null || run.PurchaseInstance == lost))
                {
                    if (run.PurchaseInstance == null) { run.PurchaseInstance = lost; changed = true; }
                    continue;
                }
                // 连接过再掉线不是仍在等首次上线；仅允许下次入场补启，不在离房瞬间重开。
                if (!here && (run.Status == "online" || run.Status is "started" or "connected"
                    && run.Lease != null && run.ConnectedLease == run.Lease))
                {
                    run.Status = elsewhere.Contains(uid) ? "stale" : "offline";
                    changed = true;
                }
                if (!Pending(run) && run.Status != "unknown") continue;
                if (here && run.Status is "queued" or "dispatching" or "unknown")
                {
                    run.Status = "started";
                    run.Changed = now;
                    run.StartedAt ??= now;
                    changed = true;
                }
                if (run.Status == "queued" && !here)
                {
                    if (run.FollowPresence && run.Instruction.Automatic && !demand.Contains(uid))
                    { Supersede(scope, run); changed = true; continue; }
                    if (!_work.ContainsKey(key))
                    {
                        if (now - run.Changed >= QueueLifetime && !run.FollowPresence)
                        { run.Status = "expired"; changed = true; continue; }
                        if (elsewhere.Contains(uid)) { run.Status = "started"; run.Changed = now; changed = true; continue; }
                        Enqueue(scope, PurchaseCaller, [ToTarget(run.Binding)], !run.FollowPresence,
                            Pacing(settings) with { Bypass = run.Bypass });
                        if (_work.TryGetValue(key, out var restored)) restored.Expires = run.Changed + QueueLifetime;
                    }
                }
                if (run.Status == "dispatching" && now - run.Changed >= DeliveryWindow)
                { run.Status = "unknown"; changed = true; }
                if (run.Status == "started" && here && !run.Instruction.AutoReady)
                { run.Status = "connected"; changed = true; }
                if (run.Status == "started" && now - run.Changed >= QueueLifetime)
                { run.Status = "notOnline"; run.Detail = here ? "助手已连接，未确认报名" : "尚未确认连接目标房间"; changed = true; }
                if (_work.TryGetValue(key, out var job) && job.Status == "expired" && !here && run.Status == "queued")
                { run.Status = "expired"; changed = true; }
            }
            if (changed) SaveActivity();
        }
    }

    // 在返回设备之前保存归属。服务重启时只恢复尚未派发的请求，不重放结果未知的动作。
    private void TrackDeviceWork(string scope, Work work)
    {
        if (!State(scope).Runs.TryGetValue(work.Target.Key, out var run) || run.Instruction.Operation != "start"
            || ToTarget(run.Binding) != work.Target || !Pending(run) && run.Status != "unknown") return;
        var now = _clock.GetUtcNow();
        if (work.Status == "dispatching") run.Lease = work.Id;
        if (work.Status == "started") run.StartedAt ??= now;
        run.Status = work.Status;
        run.Changed = now;
        SaveActivity();
    }

    // 旧版设备把任何作业都理解为启动，只给声明了新能力的设备返回关闭请求。
    private HostLaunchJob? ProcessClose(Device device, DeviceRuntime runtime, HostLaunchPoll poll, bool canDispatch)
    {
        if (!poll.SupportsManagement) return null;
        var room = State(device.Scope);
        foreach (var run in room.Runs.Values.Where(r => r.Binding.DeviceId == device.Id && r.Instruction.Operation == "stop"))
        {
            var i = run.Instruction;
            if (poll.Receipt is { } receipt && receipt.RequestId == i.Id && run.Status is "closing" or "unknown")
            {
                run.Status = receipt.Deferred ? "closeQueued" : receipt.Result switch
                {
                    "closed" when receipt.Started => "closed", "stale" => "stale",
                    "closeSent" when receipt.Started => "closeSent", _ => "failed"
                };
                TraceHolder(device.Scope, $"启动器关闭回执 UID={i.Uid} 请求={i.Id} 状态={run.Status}");
                run.Detail = run.Status == "closeSent" ? "宿主已发出关闭动作，实际关闭待确认" : null;
                run.Changed = _clock.GetUtcNow();
                SaveActivity();
            }
        }
        if (!canDispatch || room.Runs.Values.Any(r => r.Binding.DeviceId == device.Id && r.Status == "closing")) return null;
        foreach (var run in room.Runs.Values.Where(r => r.Binding.DeviceId == device.Id && r.Status == "closeQueued" && !r.AwaitDeparture))
        {
            var i = run.Instruction;
            if (i.LeaseId == null || !Current(run, ReadSettings(device.Scope)) || !runtime.Actions.Any(a =>
                a.Id == run.Binding.ActionId && a.Uid == i.Uid && a.CloseKind == "custom"))
            { run.Status = "stale"; SaveActivity(); continue; }
            run.Status = "closing";
            run.Changed = _clock.GetUtcNow();
            SaveActivity();
            TraceHolder(device.Scope, $"派发关闭 UID={i.Uid} 请求={i.Id}");
            return new(i.Id, run.Binding.ActionId, Operation: "close", Uid: i.Uid, RoomCode: i.RoomCode, LeaseId: i.LeaseId);
        }
        return null;
    }

    internal HolderLaunchRoomReply ManagedView(string scope, IReadOnlyList<string> candidates,
        IReadOnlySet<string> online, IReadOnlySet<string> ready, bool hoeing, bool pot = false,
        IReadOnlyDictionary<string, string>? purchaseInstances = null)
    {
        lock (_gate)
        {
            var view = View(scope, candidates, online);
            var state = State(scope);
            var rows = view.Rows!.Select(row =>
            {
                var here = online.Contains(row.Uid);
                var registered = here && ready.Contains(row.Uid);
                if (!state.Runs.TryGetValue(row.Uid, out var run) || !Current(run, view.Settings!))
                    return row with { Ready = registered };
                var stop = run.Instruction.Operation == "stop";
                var status = stop || run.Status is "stale" or "failed" or "cancelled" or "expired" or "notOnline" ? run.Status : row.Status;
                if (!stop && !here && run.Status is "unknown" or "started" or "notOnline" && row.Status is "offline" or "deviceOffline")
                    status = run.Status;
                if (!stop && !here && run.Status == "started" && _clock.GetUtcNow() - run.Changed >= TimeSpan.FromMinutes(3))
                    status = "notOnline";
                if (stop && run.AwaitDeparture && here) status = "stopping";
                else if (stop && here && status is "stopped" or "closed" && ready.Contains(row.Uid)) status = "online";
                // 团购每次读取都看当前成员登记，历史 ready 只用于核对原请求的回执。
                if (here && purchaseInstances != null && run.PurchaseInstance is { } owner
                    && purchaseInstances.TryGetValue(row.Uid, out var current) && current != owner)
                    return row with { Status = "stale", Detail = "执行端已变化，原小号请求不再适用", RequestId = run.Instruction.Id };
                var purchase = !hoeing && !pot;
                var detail = run.Detail;
                if (detail == null && !stop && here && !registered)
                {
                    if (purchase && status == "online") detail = purchaseInstances?.ContainsKey(row.Uid) == false
                        ? "等待确认当前小号的唯一执行端" : "助手已连接，等待团购报名";
                    else if (!purchase && run.Status != "online" && run.Instruction.AutoReady)
                        detail = hoeing ? "助手已连接，等待锄地报名" : "助手已连接，等待团购报名";
                }
                return row with { Status = status, Detail = detail, RequestId = run.Instruction.Id,
                    Ready = registered || !purchase && here && !stop && run.Status == "online" };
            }).ToArray();
            return view with { Rows = rows, SupportsManagement = true, IsHoeing = hoeing };
        }
    }
}
