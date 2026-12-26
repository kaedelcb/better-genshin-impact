using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.Services;

public partial class SignalRClient
{
    internal event Action<GatewayEnvelope>? MemberSettingsReceived;

    internal async Task NotifyRoomSettingsChangedAsync()
    {
        if (_gateway is not { } gateway || !IsControlRoomReady || !gateway.ServerCapabilities.Contains(RoomExecutionRules.Capability)) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await gateway.InvokeCommandAsync("control.execution.changed", new { roomCode = CurrentRoomCode }, ct: timeout.Token);
    }

    internal async Task<RoomMemberSettingsReply> RequestMemberSettingsAsync(RoomMemberSettingsRequest request, CancellationToken token)
    {
        var gateway = _gateway;
        var context = DesktopControlContext;
        void Verify()
        {
            if (gateway == null || !ReferenceEquals(gateway, _gateway) || !IsControlRoomReady || context != DesktopControlContext
                || request.Room != CurrentRoomCode || !gateway.ServerCapabilities.Contains(RoomExecutionRules.Capability))
                throw new InvalidOperationException("请连接支持房间设置的目标房间");
        }
        Verify();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var proof = new { request };
        var pending = new TaskCompletionSource<RoomMemberSettingsReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(GatewayEnvelope env)
        {
            if (env.Name != "execution.member.result" || env.RoomCode != request.Room) return;
            var reply = env.DeserializePayload<RoomMemberSettingsReply>();
            if (reply?.Id == request.Id && reply.Room == request.Room && reply.Uid == request.Uid
                && reply.Instance == request.Instance && reply.Machine == request.Machine) pending.TrySetResult(reply);
        }
        MemberSettingsReceived += Receive;
        try
        {
            var accepted = await gateway!.InvokeCommandAsync("control.execution.member", proof, ct: timeout.Token);
            Verify();
            if (accepted.Payload?["success"]?.GetValue<bool>() != true)
                throw new InvalidOperationException(accepted.GetString("reason", "成员请求未受理"));
            var result = await pending.Task.WaitAsync(timeout.Token);
            Verify();
            return result;
        }
        finally { MemberSettingsReceived -= Receive; }
    }

    internal async Task ReplyMemberSettingsAsync(RoomMemberSettingsReply reply)
    {
        if (_gateway is not { } gateway || !IsControlRoomReady || CurrentRoomCode != reply.Room) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await gateway.InvokeCommandAsync("control.execution.reply", new { reply }, ct: timeout.Token);
    }
}
