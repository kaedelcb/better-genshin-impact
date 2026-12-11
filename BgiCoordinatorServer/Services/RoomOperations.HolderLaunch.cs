using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private readonly HostLaunchBroker? _hostLaunch;
    private readonly Dictionary<string, (string Scope, HashSet<string> Mains)> _holderLaunchPresence = new(StringComparer.Ordinal);

    private void ObserveHolderLaunch(string group)
    {
        if (_hostLaunch is not { } launcher || !group.StartsWith("CTRL_", StringComparison.Ordinal)) return;
        try
        {
            var room = group[5..];
            // Recheck after taking the admission lock. Publication snapshots may have been superseded by a new join.
            lock (_batchGate)
            {
                if (_controlRoomAuth.GetHostLaunchScope(room) is not { } scope || !launcher.IsConfigured(scope)) return;
                UpdateHolderLaunchPresence(launcher, room, scope, _roomManager.GetControlRoomPlayers(group));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "小号启动配置读取失败，不影响原房间流程");
        }
    }

    internal bool RefreshHolderLaunch(string scope)
    {
        var separator = scope.IndexOf(':');
        if (_hostLaunch is not { } launcher || separator <= 0) return false;
        var room = scope[..separator];
        lock (_batchGate)
        {
            if (_controlRoomAuth.GetHostLaunchScope(room) != scope) return false;
            if (launcher.IsConfigured(scope))
                UpdateHolderLaunchPresence(launcher, room, scope, _roomManager.GetControlRoomPlayers("CTRL_" + room));
            return true;
        }
    }

    private void UpdateHolderLaunchPresence(HostLaunchBroker launcher, string room, string scope, IReadOnlyList<ControlRoomPlayer> players,
        bool force = false, bool? automaticBeforeMemberEdit = null)
    {
        var reg = _controlRoomAuth.GetPurchaseRoom(room);
        var online = players.Where(p => p.Online && !string.IsNullOrEmpty(p.ConnectionId)).Select(p => p.PlayerUid).ToHashSet(StringComparer.Ordinal);
        var holders = Array.Empty<string>();
        var present = new HashSet<string>(StringComparer.Ordinal);
        if (reg.Settings is { } settings && TryPurchaseRoles(reg.Uids, settings, out var mains, out var selected))
        {
            holders = selected;
            if (launcher.ReadSettings(scope).Automatic) present.UnionWith(mains.Where(online.Contains));
        }
        // 只认新入房的正式主号。广播、设备轮询和其他主号离开均不重复触发。
        var hasMain = present.Count != 0;
        var entered = hasMain && (!_holderLaunchPresence.TryGetValue(room, out var previous)
            || previous.Scope != scope || !present.IsSubsetOf(previous.Mains));
        // 免进房保存不派发任务。刚启用时不补发，原本已启用时把尚未处理的入场留给正常广播。
        if (!hasMain) _holderLaunchPresence.Remove(room);
        else if (automaticBeforeMemberEdit != true) _holderLaunchPresence[room] = (scope, present);
        launcher.Observe(scope, holders, online, hasMain, automaticBeforeMemberEdit is null && (entered || force));
    }

    internal HolderLaunchRoomReply ManageMemberHolderLaunch(string uid, string password, HolderLaunchRoomRequest? request)
    {
        if (request is not { Operation: "read" or "save" } || string.IsNullOrWhiteSpace(request.RoomCode))
            return new(Message: "档案仅支持查看和保存启动设置", Accepted: false);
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
        if (_hostLaunch is not { } launcher) return new(Message: "服务端未启用小号启动", Accepted: false);
        lock (_batchGate)
        {
            var room = request.RoomCode;
            if (string.IsNullOrWhiteSpace(room)) return new(Message: "未指定团购房间", Accepted: false);
            var group = "CTRL_" + room;
            var players = _roomManager.GetControlRoomPlayers(group);
            var reg = _controlRoomAuth.GetPurchaseRoom(room);
            var sender = ctx is null ? memberUid : players.FirstOrDefault(p => p.Online && p.ConnectionId == ctx.ConnectionId)?.PlayerUid
                ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId);
            if (!ControlRoomAuth.IsMemberUid(sender) || !reg.Uids.Contains(sender, StringComparer.Ordinal))
                return new(Message: "请先连接此团购房间", Accepted: false);
            if (_controlRoomAuth.GetHostLaunchScope(room) is not { } scope || reg.Settings is not { } settings
                || !TryPurchaseRoles(reg.Uids, settings, out _, out var holders))
                return new(Message: "请先保存团购房间的三个占位小号", Accepted: false);
            var online = players.Where(p => p.Online && !string.IsNullOrEmpty(p.ConnectionId)).Select(p => p.PlayerUid).ToHashSet(StringComparer.Ordinal);
            switch (request.Operation)
            {
                case "read":
                    if (ctx is not null) UpdateHolderLaunchPresence(launcher, room, scope, players);
                    return launcher.View(scope, holders, online);
                case "pair":
                    return launcher.View(scope, holders, online) with { PairCode = launcher.MakePairCode(scope) };
                case "save" when request.Settings is { } edited:
                    bool? wasAutomatic = ctx is null ? launcher.ReadSettings(scope).Automatic : null;
                    if (!launcher.SetSettings(scope, edited, holders))
                        return new(Message: "启动动作绑定无效，或同一动作绑定了多个小号", Accepted: false);
                    UpdateHolderLaunchPresence(launcher, room, scope, players, force: true, automaticBeforeMemberEdit: wasAutomatic);
                    return launcher.View(scope, holders, online) with { Message = "小号启动设置已保存" };
                case "start" when request.Uid is null || holders.Contains(request.Uid):
                    UpdateHolderLaunchPresence(launcher, room, scope, players);
                    launcher.StartHolders(scope, holders, online, request.Uid);
                    return launcher.View(scope, holders, online);
                default:
                    return new(Message: "未识别的小号启动操作", Accepted: false);
            }
        }
    }
}
