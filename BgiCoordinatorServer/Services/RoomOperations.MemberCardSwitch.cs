using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private const string MemberCardSwitchField = "memberRoomSwitchV1";
    private const string MemberCardSwitchResult = "control.memberSwitch.result";

    public sealed record MemberCardSwitchRoom(string SourceProfileId, string SourceServerUrl, string SourceRoomCode,
        string TargetProfileId, string TargetServerUrl, string TargetRoomCode, string TargetName,
        bool RunAfterSwitch = false, bool DirectOnline = false);
    public sealed record MemberCardSwitchRequest(string RequestId, string RoomCode, string TargetUid, string TargetInstanceId,
        string TargetMachineId, string TargetConnectionId, MemberCardSwitchRoom? Room = null, bool Online = false);
    private sealed record MemberCardSwitchReply(string Status, string Message, MemberCardSwitchRoom[]? Choices = null);
    private sealed record MemberCardSwitchPending(string Group, string RequesterConnection, string RequesterUid,
        MemberCardSwitchRequest Request, DateTimeOffset Expires);

    // Keyed by a fresh server-only command ID known to the addressed PC, not by the browser's request ID.
    // The PC may leave before reporting the terminal result, so its authenticated original-room relay can
    // return this ID, but it cannot manufacture a pending request or redirect the reply to other connections.
    private readonly Dictionary<string, MemberCardSwitchPending> _memberCardSwitchPending = new(StringComparer.Ordinal);

    private static object MemberCardError(string code, string message) => new { error = new { code, message } };
    private static bool MemberCardText(string? value, int max = 128) => !string.IsNullOrWhiteSpace(value) && value.Length <= max;
    private static bool MemberCardServer(string? url) => MemberCardText(url, 1024)
        && Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
        && address.Host.Length > 0 && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0;

    private static bool ValidMemberCardSwitchRoom(MemberCardSwitchRoom? room, string roomCode, string? sourceProfileId = null) =>
        room is not null && MemberCardText(room.SourceProfileId, 1024) && MemberCardText(room.TargetProfileId, 1024)
        && (sourceProfileId is null || room.SourceProfileId == sourceProfileId)
        && room.SourceProfileId != room.TargetProfileId && room.SourceRoomCode == roomCode
        && MemberCardText(room.TargetRoomCode) && ControlRoomAuth.IsRoomCode(room.TargetRoomCode) && room.TargetName is { Length: <= 1024 }
        && MemberCardServer(room.SourceServerUrl) && MemberCardServer(room.TargetServerUrl)
        && !room.RunAfterSwitch && !room.DirectOnline;

    private ControlRoomSession? MemberCardSession(string group, string connectionId) =>
        _controlRoomSessions.TryGetValue(connectionId, out var session) && session.Stage == ControlRoomStage.Ready
        && session.Group == group && !_controlRoomAuth.IsBlocked(session.PlayerUid) ? session : null;

    private bool MemberCardExecutorMatches(string group, string uid, string instanceId, string machineId, string connectionId,
        bool uniqueUid = false)
    {
        var executor = MemberCardSession(group, connectionId);
        if (executor is not { Observer: false } || executor.PlayerUid != uid
            || executor.ClientInstanceId != instanceId || executor.MachineId != machineId) return false;
        var matches = _roomManager.GetControlRoomPlayers(group).Where(p => p.Online && p.PlayerUid == uid
            && (uniqueUid || p.ClientInstanceId == instanceId)).Take(2).ToArray();
        return matches is [var match] && match.ConnectionId == connectionId && match.ClientInstanceId == instanceId
            && match.MachineId == machineId;
    }

    public async Task<object> RequestMemberCardSwitchAsync(GatewayHandlerContext ctx, MemberCardSwitchRequest? request)
    {
        if (request is null || !MemberCardText(request.RequestId) || !MemberCardText(request.RoomCode)
            || !ControlRoomAuth.IsMemberUid(request.TargetUid) || !MemberCardText(request.TargetInstanceId)
            || !MemberCardText(request.TargetMachineId) || !MemberCardText(request.TargetConnectionId)
            || (request.Room is null ? request.Online : !ValidMemberCardSwitchRoom(request.Room, request.RoomCode)))
            return MemberCardError("member_switch_invalid", "切房请求的成员或目标档案无效，未发送");

        var group = "CTRL_" + request.RoomCode;
        var gate = ControlConnectionGate(request.TargetConnectionId);
        await gate.WaitAsync();
        try
        {
            Task send;
            lock (_batchGate)
            {
                var caller = MemberCardSession(group, ctx.ConnectionId);
                if (caller is null || !IsInControlRoomOrRemote(ctx, group))
                    return MemberCardError("member_switch_no_room", "原房间连接未确认，未发送");
                if (!MemberCardExecutorMatches(group, request.TargetUid, request.TargetInstanceId, request.TargetMachineId,
                        request.TargetConnectionId))
                    return MemberCardError("member_switch_target_changed", "原执行端的连接、机器或实例已变化，未发送");

                var now = _roomManager.ControlUtcNow;
                foreach (var expired in _memberCardSwitchPending.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
                    _memberCardSwitchPending.Remove(expired);
                if (_memberCardSwitchPending.Count >= 512 || _memberCardSwitchPending.Values.Any(p =>
                    (p.RequesterConnection == ctx.ConnectionId && p.Request.RequestId == request.RequestId)
                    || (request.Room is not null && p.Request.Room is not null && p.Group == group
                        && p.Request.TargetInstanceId == request.TargetInstanceId && p.Request.TargetMachineId == request.TargetMachineId)))
                    return MemberCardError("member_switch_busy", "此执行端已有切房请求等待确认，或房间操作过多，本次未发送");

                var commandId = Guid.NewGuid().ToString("N");
                var pending = new MemberCardSwitchPending(group, ctx.ConnectionId, caller.PlayerUid, request,
                    now.AddSeconds(request.Room is null ? 15 : 115));
                _memberCardSwitchPending.Add(commandId, pending);
                // Same instance-bound member control as desktop, not the signed owner-profile API. Construct
                // the immutable address and sender from current membership; there is no arbitrary command route.
                var command = new RemoteCommand
                {
                    Cmd = "task_policy.pull", CommandId = commandId, RoomCode = request.RoomCode,
                    Sender = caller.PlayerName, SenderUid = caller.PlayerUid, Target = [request.TargetUid],
                    TargetInstanceId = request.TargetInstanceId, Timestamp = now.ToString("O"), ExpiresAtUtc = now.AddSeconds(15),
                    Params = new()
                    {
                        [MemberCardSwitchField] = JsonSerializer.Serialize(new { request.Room, request.Online }),
                        ["memberBindingSettingsOnly"] = "true", ["memberBindingVersion"] = "1",
                        ["memberBindingMachineId"] = request.TargetMachineId,
                    }
                };
                if (request.Room is { } room) command.Params["memberBindingProfileId"] = room.SourceProfileId;
                send = SendCommandInRoomAsync(group, request.TargetConnectionId, command);
            }
            try { await send; }
            catch (Exception ex)
            {
                // A transport error after starting delivery does not prove that the PC did not execute.
                _logger.LogWarning(ex, "成员切房投递未确认：房间={Room}，成员={Uid}", request.RoomCode, request.TargetUid);
                return new { accepted = false, pending = true };
            }
            return new { accepted = true };
        }
        finally { gate.Release(); }
    }

    private async Task<bool> TryForwardMemberCardSwitchReplyAsync(GatewayHandlerContext ctx, RemoteCommand command)
    {
        if (command.Cmd != "task_policy.data") return false;
        MemberCardSwitchPending pending;
        MemberCardSwitchReply result;
        lock (_batchGate)
        {
            if (!_memberCardSwitchPending.TryGetValue(command.CommandId, out var found)) return false;
            pending = found;
            var request = pending.Request;
            var reporter = MemberCardSession(pending.Group, ctx.ConnectionId);
            if (pending.Expires <= _roomManager.ControlUtcNow || reporter is null || reporter.PlayerUid != request.TargetUid
                || command.RoomCode != request.RoomCode || command.SenderUid != request.TargetUid
                || command.Target is not [var recipient] || recipient != pending.RequesterUid
                || MemberCardSession(pending.Group, pending.RequesterConnection)?.PlayerUid != pending.RequesterUid)
                return true; // A reserved command ID is never forwarded through the ordinary UID reply route.
            var isOriginal = ctx.ConnectionId == request.TargetConnectionId
                && MemberCardExecutorMatches(pending.Group, request.TargetUid, request.TargetInstanceId,
                    request.TargetMachineId, request.TargetConnectionId);
            if (!isOriginal && (request.Room is null || !reporter.Observer || reporter.MachineId != request.TargetMachineId)) return true;

            string? Field(string key) => command.Params?.GetValueOrDefault(key)?.ToString();
            var json = Field(MemberCardSwitchField);
            var profile = Field("memberBindingProfileId");
            if (json is null && isOriginal && request.Room is null)
                result = new("rejected", "执行端未支持读取成员切房目录，请更新助手");
            else
            {
                if (command.TargetInstanceId != request.TargetInstanceId || Field("memberBindingVersion") != "1"
                    || Field("memberBindingMachineId") != request.TargetMachineId || !MemberCardText(profile, 1024)
                    || (request.Room is not null && profile != request.Room.SourceProfileId)) return true;
                MemberCardSwitchReply? parsed = null;
                try { if (json is { Length: > 0 and <= 262144 }) parsed = JsonSerializer.Deserialize<MemberCardSwitchReply>(json); }
                catch (JsonException) { /* A malformed terminal reply is not reported as a completion. */ }
                result = parsed is { Status: "ok" or "partial" or "unknown" or "rejected", Message: not null }
                    && (request.Room is not null || parsed.Status != "ok"
                        || parsed.Choices is { Length: <= 512 } choices
                        && choices.All(room => ValidMemberCardSwitchRoom(room, request.RoomCode, profile))
                        && choices.DistinctBy(room => room.TargetProfileId).Count() == choices.Length)
                    ? parsed : new("unknown", "执行端回执无法核对，请查看执行端当前房间及上线状态");
            }
            _memberCardSwitchPending.Remove(command.CommandId);
        }

        var original = pending.Request;
        await _broadcaster.SendEventOnlyToConnectionAsync(pending.RequesterConnection, MemberCardSwitchResult, new
        {
            original.RequestId, original.RoomCode, original.TargetUid, original.TargetInstanceId, original.TargetMachineId,
            original.TargetConnectionId, result.Status, result.Message,
            Choices = original.Room is null && result.Status == "ok" ? result.Choices : null,
        }, original.RoomCode);
        return true;
    }
}
