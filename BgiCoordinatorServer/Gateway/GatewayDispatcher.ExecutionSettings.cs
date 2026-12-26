using Mistletoe.Shared;

namespace BgiCoordinatorServer.Gateway;

public sealed partial class GatewayDispatcher
{
    private void RegisterRoomExecutionSettings()
    {
        _commands["control.execution.member"] = async (env, ctx) => await _ops.RequestMemberSettingsAsync(ctx,
            Get<RoomMemberSettingsRequest>(env, "request"));
        _commands["control.execution.reply"] = async (env, ctx) => await _ops.ReplyMemberSettingsAsync(ctx, Get<RoomMemberSettingsReply>(env, "reply"));
        _queries[RoomExecutionRules.Read] = (env, _) => Task.FromResult<object?>(_ops.ReadExecutionSettings(
            GetString(env, "roomCode"), GetString(env, "playerUid"), GetString(env, "password")));
        _commands["control.execution.changed"] = async (env, ctx) => await _ops.NotifyMemberSettingsChangedAsync(ctx, GetString(env, "roomCode"));
        _commands[RoomExecutionRules.Save] = async (env, ctx) => await _ops.SaveExecutionSettingsAsync(ctx,
            GetString(env, "roomCode"), GetString(env, "playerUid"), GetString(env, "ownerPublicKey"),
            GetString(env, "challenge"), GetString(env, "signature"), Get<RoomExecutionRuleEdit>(env, "edit"));
    }
}
