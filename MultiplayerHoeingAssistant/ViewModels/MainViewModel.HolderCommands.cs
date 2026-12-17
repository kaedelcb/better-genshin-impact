using System.IO;
using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    // 启动多个团购小号时要在同一份房间快照中核实所有目标。停止等终态仍按各自的回执结清。
    internal sealed class ManagedHolderWait(string operation, string[] targets, HolderLaunchRoomReply initial)
    {
        internal bool PurchaseStart { get; } = operation == "start" && !initial.IsHoeing && !initial.IsPot;
        private readonly Dictionary<string, string?> _ids = (initial.Rows ?? []).Where(r => targets.Contains(r.Uid))
            .ToDictionary(r => r.Uid, r => r.RequestId);
        internal HashSet<string> Pending { get; } = targets.ToHashSet();
        internal Dictionary<string, string> Failed { get; } = new();

        internal void Observe(HolderLaunchRoomReply? reply)
        {
            if (PurchaseStart) Pending.UnionWith(targets.Except(Failed.Keys));
            if (reply == null) return; // 断线期间没有可用的当前快照。
            foreach (var target in Pending.ToArray())
            {
                var row = reply.Rows?.FirstOrDefault(r => r.Uid == target);
                if (row == null || !_ids.TryGetValue(target, out var id) || row.RequestId != id
                    || PurchaseStart && (string.IsNullOrEmpty(id) || reply.IsHoeing || reply.IsPot))
                    Failed[target] = $"{target}（原小号请求或目标已变化）";
                else if (row.Status is "failed" or "stale" or "cancelled" or "expired" or "missingAction" or "unbound" or "closeSent" or "notOnline"
                    || !PurchaseStart && row.Status == "unknown")
                    Failed[target] = $"{target}（{row.Detail ?? row.Status}）";
                else if (operation == "start" ? row.Status != "online" || !row.Ready && !(reply.IsHoeing && reply.Settings?.AutoReady == false)
                    : row.Status is not ("stopped" or "closed")) continue;
                Pending.Remove(target);
            }
        }
    }

    // 配置组和工作流共用同一条控制通道。管理异房时用本机档案的正式成员旁观连接，
    // 不能冒用另一条 web_logviewer 连接，也不能切走正在执行任务的主号。
    internal async Task<(bool Success, string Message)> RequestManagedHoldersAsync(string room, string operation,
        string[] uids, int waitSeconds, CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            return await dispatcher.InvokeAsync(() => RequestManagedHoldersAsync(room, operation, uids, waitSeconds, ct)).Task.Unwrap();
        if (_disposing || IsStandaloneMode || _config is not { } config)
            return (false, "小号管理需要已配置的联机助手");
        if (operation is not ("start" or "stop" or "cancelStart" or "cancelStop") || waitSeconds < -1
            || uids is null || uids.Any(string.IsNullOrWhiteSpace)) return (false, "小号管理参数无效");
        room = room.Trim();
        var matches = config.RoomProfiles.Where(p => room.Length == 0 ? p == config.ActiveRoomProfile
            : p.Id == room || p.RoomCode == room || string.Equals(p.Name, room, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return (false, matches.Length == 0 ? "未找到目标房间档案" : "房间档案名称重复，请改用房号");
        var profile = matches[0];
        var code = profile.RoomCode;
        var password = profile.Password;
        var uid = config.PlayerUid;
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var active = profile == config.ActiveRoomProfile;
        SignalRClient? temporary = null;
        try
        {
            var client = active ? _signalRClient : temporary = new SignalRClient();
            if (client == null) return (false, "目标房间尚未连接");
            if (temporary != null)
            {
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connect.CancelAfter(TimeSpan.FromSeconds(15));
                await temporary.ConnectAsync(server, code, password, uid, config.PlayerName, [.. profile.TeamUids],
                    isRemote: true, bypassSystemProxy: config.BypassSystemProxy, cancellationToken: connect.Token);
            }
            string[]? targets = null;
            bool SameTarget() => !_disposing && !client.IsRetired && _config == config && config.PlayerUid == uid
                && MatchesSavedPurchaseRoom(config, profile, server, code, password)
                && (!active || ReferenceEquals(client, _signalRClient) && profile == config.ActiveRoomProfile
                    && RoomCode == code && !RoomSwitchBlocksRoomOperations)
                && client.DesktopControlUid == uid && client.CurrentRoomCode == code
                && RoomServerAddress.Same(UnifiedRoomServer.Apply(client.CurrentServerUrl), server);
            async Task<HolderLaunchRoomReply> Send(string op)
            {
                ct.ThrowIfCancellationRequested();
                var context = client.DesktopControlContext;
                if (!SameTarget() || !client.IsControlRoomReady)
                    throw new IOException("目标档案或房间连接已改变，本次操作未确认");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                var single = op != "read" && uids.Length == 1;
                var result = await client.ManageHolderLaunchAsync(new(code, op, Uid: single ? uids[0] : null,
                    Uids: single || op == "read" ? null : targets, Managed: true), timeout.Token);
                ct.ThrowIfCancellationRequested();
                if (!SameTarget() || !client.IsControlRoomReady || context != client.DesktopControlContext)
                    throw new IOException("原房间连接已变化，小号回执待确认");
                return result;
            }
            // 旧服务器会忽略新增的 Uids，并把它当作全部。先查询能力再发任何变更。
            var current = await Send("read");
            if (!current.Accepted || !current.SupportsManagement) return (false, current.Message ?? "目标服务器尚不支持小号管理任务");
            var requested = uids.Length == 0 ? current.Settings?.Bindings.Select(b => b.Uid).ToArray() ?? [] : uids.Distinct().ToArray();
            if (requested.Length == 0) return (false, "没有已绑定的小号");
            if (waitSeconds != 0 && requested.Contains(uid) && operation == "stop")
                return (false, "不能等待自身退出，请使用发出请求后继续");
            targets = requested; // 固定查询时的全部名单，防止新增绑定被意外包含。
            var reply = await Send(operation);
            if (!reply.Accepted) return (false, reply.Message ?? "小号请求未受理");
            if (waitSeconds == 0 || operation is "cancelStart" or "cancelStop") return (true, reply.Message ?? "小号请求已受理");
            var wait = new ManagedHolderWait(operation, requested, reply);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var disconnected = false;
            wait.Observe(reply);
            while (true)
            {
                if (wait.Pending.Count == 0) return wait.Failed.Count == 0 ? (true, "全部目标已完成")
                    : (false, "未确认完成：" + string.Join("、", wait.Failed.Values));
                if (waitSeconds > 0 && started.Elapsed.TotalSeconds >= waitSeconds)
                {
                    var message = "等待到时，继续后续任务。尚未确认：" + string.Join("、", wait.Failed.Values.Concat(wait.Pending));
                    AddLog("[小号管理] " + message);
                    return (true, message);
                }
                await Task.Delay(waitSeconds > 0 ? 1000 : 2000, ct);
                try
                {
                    reply = await Send("read");
                    if (!reply.Accepted) return (false, reply.Message ?? "未能取得小号状态");
                    disconnected = false;
                    wait.Observe(reply);
                }
                catch (Exception ex) when (wait.PurchaseStart && !ct.IsCancellationRequested && SameTarget()
                    && (!client.IsControlRoomReady || ex is IOException or OperationCanceledException or TimeoutException))
                {
                    // 只重查同房间的原请求，不重新下发启动，不延长本次等待截止时间。
                    wait.Observe(null);
                    if (!disconnected) AddLog("[小号管理] 暂未取得团购小号状态，恢复连接后继续核对原请求。");
                    disconnected = true;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { return (false, "小号操作未确认：" + e.Message); }
        finally { if (temporary != null) await temporary.DisposeAsync(); }
    }
}
