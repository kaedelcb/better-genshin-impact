using BgiCoordinatorServer.Gateway;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private sealed record MemberSettingsPending(string Caller, string Target, string Sender,
        RoomMemberSettingsRequest Request, DateTimeOffset Until);
    private readonly Dictionary<string, MemberSettingsPending> _memberSettings = new(StringComparer.Ordinal);

    private bool CurrentMemberSettings(MemberSettingsPending pending)
    {
        var r = pending.Request;
        var group = "CTRL_" + r.Room;
        return _controlRoomSessions.TryGetValue(pending.Caller, out var caller) && caller.Stage == ControlRoomStage.Ready
            && caller.Group == group && caller.PlayerUid == pending.Sender
            && _controlRoomSessions.TryGetValue(pending.Target, out var target) && target.Stage == ControlRoomStage.Ready
            && target.Group == group && !target.Observer && target.PlayerUid == r.Uid && target.ClientInstanceId == r.Instance
            && target.MachineId == r.Machine && _roomManager.GetConnectionIdByUid(group, r.Uid) == pending.Target
            && _controlRoomAuth.CanEditMemberSettings(r.Room, pending.Sender, r.Uid, r.Registration);
    }

    internal async Task<ControlRoomManagementResult> RequestMemberSettingsAsync(GatewayHandlerContext ctx, RoomMemberSettingsRequest? request)
    {
        if (request == null || !Guid.TryParseExact(request.Id, "N", out _) || request.Operation is not ("read" or "save")
            || request.Payload is not { Length: > 0 and <= 65536 } || string.IsNullOrEmpty(request.Instance) || string.IsNullOrEmpty(request.Machine)
            || !ControlRoomAuth.IsMemberUid(request.Uid) || string.IsNullOrEmpty(request.Room)) return new(false, "请求身份无效");
        MemberSettingsPending pending;
        lock (_batchGate)
        {
            if (!_controlRoomSessions.TryGetValue(ctx.ConnectionId, out var sender) || sender.Stage != ControlRoomStage.Ready
                || sender.Group != "CTRL_" + request.Room || !ControlRoomAuth.IsMemberUid(sender.PlayerUid))
                return new(false, "当前连接不是本房成员");
            var now = DateTimeOffset.UtcNow;
            foreach (var id in _memberSettings.Where(x => x.Value.Until < now).Select(x => x.Key).ToArray()) _memberSettings.Remove(id);
            var target = _roomManager.GetConnectionIdByUid("CTRL_" + request.Room, request.Uid);
            if (target == null) return new(false, "目标成员未连接");
            pending = new(ctx.ConnectionId, target, sender.PlayerUid, request, now.AddSeconds(45));
            if (!CurrentMemberSettings(pending) || _capabilityLookup?.Supports(target, RoomExecutionRules.Capability) != true)
                return new(false, "成员实例或授权已变化，或目标版本不支持");
            if (_memberSettings.Count >= 512 || !_memberSettings.TryAdd(request.Id, pending)) return new(false, "请求已存在或正在处理");
        }
        await _broadcaster.SendEventOnlyToConnectionAsync(pending.Target, "execution.member.requested",
            new { request, senderUid = pending.Sender, until = pending.Until }, request.Room);
        return new(true);
    }

    internal async Task<ControlRoomManagementResult> ReplyMemberSettingsAsync(GatewayHandlerContext ctx, RoomMemberSettingsReply? reply)
    {
        if (reply == null || !Guid.TryParseExact(reply.Id, "N", out _) || reply.Status is not ("ok" or "unknown" or "rejected")
            || reply.Payload?.Length > 512000 || reply.Message?.Length > 1024) return new(false, "回复无效");
        MemberSettingsPending pending;
        lock (_batchGate)
        {
            if (!_memberSettings.TryGetValue(reply.Id, out var found) || found.Target != ctx.ConnectionId || found.Until < DateTimeOffset.UtcNow
                || !CurrentMemberSettings(found) || found.Request.Room != reply.Room || found.Request.Uid != reply.Uid
                || found.Request.Instance != reply.Instance || found.Request.Machine != reply.Machine)
                return new(false, "目标连接或请求已失效");
            pending = found;
            _memberSettings.Remove(reply.Id);
        }
        await _broadcaster.SendEventOnlyToConnectionAsync(pending.Caller, "execution.member.result", reply, reply.Room);
        return new(true);
    }
}
