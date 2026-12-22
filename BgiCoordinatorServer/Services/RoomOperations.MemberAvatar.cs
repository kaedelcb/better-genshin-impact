using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private readonly MemberAvatarStore? _memberAvatars;

    internal async Task<ControlRoomResult> SetMemberAvatarAsync(GatewayHandlerContext ctx, string roomCode,
        string uid, string id, byte[]? pixels, string? ring)
    {
        if (_memberAvatars is null) return new(false, "当前服务器未启用成员头像存储");
        if (!ControlRoomAuth.IsRoomCode(roomCode) || !ControlRoomAuth.IsMemberUid(uid)) return new(false, "成员或房间无效");
        var group = "CTRL_" + roomCode;
        var gate = ControlConnectionGate(ctx.ConnectionId);
        await gate.WaitAsync();
        try
        {
            lock (_batchGate)
            {
                if (!IsInControlRoomOrRemote(ctx, group)
                    || !_roomManager.GetControlRoomPlayers(group).Any(p => p.PlayerUid == uid))
                    return new(false, "当前连接或目标成员不在该房间，请重新选择");
                try { _memberAvatars.Set(uid, id, pixels, ring); }
                catch (ArgumentException ex) { return new(false, ex.Message); }
                catch (InvalidOperationException ex) { return new(false, ex.Message); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "保存成员头像失败");
                    return new(false, "服务器保存头像失败，请稍后重试");
                }
            }
            // 同 UID 切房、重连和多房间视图使用同一份资料；不修改执行端的任务状态。
            foreach (var affected in _roomManager.GetAllControlRoomGroups().Where(g =>
                         _roomManager.GetControlRoomPlayers(g).Any(p => p.PlayerUid == uid)))
                await BroadcastControlRoomPlayersAsync(affected, forceFull: false);
            return new(true);
        }
        finally { gate.Release(); }
    }
}
