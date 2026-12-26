using BgiCoordinatorServer.Gateway;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    internal RoomExecutionRuleReply ReadExecutionSettings(string code, string uid, string password)
        => _controlRoomAuth.ReadExecutionSettings(code, uid, password);

    internal async Task<RoomExecutionRuleReply> SaveExecutionSettingsAsync(GatewayHandlerContext ctx, string code, string uid, string key,
        string challenge, string signature, RoomExecutionRuleEdit? edit)
    {
        var owner = VerifyRoomOwner(ctx, RoomExecutionRules.OwnerAction, uid, code, key, challenge, signature);
        if (owner == null) return new(false, "房主管理身份未确认或已过期");
        var result = _controlRoomAuth.SaveExecutionSettings(code, uid, owner, edit);
        if (result.Success) await NotifyExecutionChangedAsync(code, null);
        return result;
    }

    internal async Task<ControlRoomManagementResult> NotifyMemberSettingsChangedAsync(GatewayHandlerContext ctx, string code)
    {
        string uid;
        lock (_batchGate)
        {
            if (!_controlRoomSessions.TryGetValue(ctx.ConnectionId, out var session) || session.Observer
                || session.Stage != ControlRoomStage.Ready || session.Group != "CTRL_" + code
                || _roomManager.GetConnectionIdByUid(session.Group, session.PlayerUid) != ctx.ConnectionId)
                return new(false, "成员连接已变化");
            uid = session.PlayerUid;
        }
        await NotifyExecutionChangedAsync(code, uid);
        return new(true);
    }

    internal async Task NotifyExecutionChangedAsync(string code, string? uid)
    {
        try
        {
            var message = new { roomCode = code, uid };
            // 新事件没有旧协议映射，不能走 BroadcastGroupAsync，否则 v3 订阅者收不到变更。
            await _broadcaster.BroadcastGroupEventOnlyAsync("CTRL_" + code, "execution.settings.changed", message, code);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "房间设置通知失败，保留已保存结果"); }
    }
}
