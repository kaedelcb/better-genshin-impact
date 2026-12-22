using System.Windows;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    internal void OpenMemberAvatarPicker(MemberViewModel member, Window owner)
    {
        var config = _config;
        var uid = member.PlayerUid;
        var profile = member.SourceRoomProfileId;
        var client = member.IsActiveRoomMember ? _signalRClient : null;
        var spectator = member.IsActiveRoomMember ? null : _roomSpectators.GetValueOrDefault(profile);
        var room = client?.CurrentRoomCode ?? spectator?.RoomCode;
        var context = client?.DesktopControlContext;
        bool Current() => !_disposing && config is not null && ReferenceEquals(config, _config)
            && !IsStandaloneMode && !RoomSwitchBlocksRoomOperations && DisplayedMembers.Contains(member)
            && member.PlayerUid == uid && member.SourceRoomProfileId == profile
            && (client is not null
                ? member.IsActiveRoomMember && ReferenceEquals(client, _signalRClient) && client.IsControlRoomReady
                    && context == client.DesktopControlContext && room == RoomCode && profile == config.ActiveRoomProfileId
                : !member.IsActiveRoomMember && spectator is not null && spectator.IsConnected
                    && ReferenceEquals(_roomSpectators.GetValueOrDefault(profile), spectator));
        if (!Current() || room is null)
        {
            MessageBox.Show(owner, "房间尚未连接或成员来源已变化，请连接后重试。", "更换头像", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!(client?.SupportsMemberAvatars ?? spectator?.SupportsMemberAvatars ?? false))
        {
            MessageBox.Show(owner, "当前协调服务器尚不支持头像同步。", "更换头像", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var picker = new MemberAvatarPickerWindow(owner, member, async (id, pixels, ring) =>
        {
            using var effect = client is null ? null : TryEnterAssistantRoomEffect();
            if (!Current() || client is not null && effect is null)
                throw new InvalidOperationException("原房间或成员已变化，请重新打开头像窗口");
            if (client is not null) await client.SetMemberAvatarAsync(room, uid, id, pixels, ring);
            else await spectator!.SetMemberAvatarAsync(uid, id, pixels, ring);
        });
        picker.ShowDialog();
    }
}
