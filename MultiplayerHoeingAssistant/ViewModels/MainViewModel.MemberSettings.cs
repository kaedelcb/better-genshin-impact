using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private void OnMemberSettings(object? parameter)
    {
        if (parameter is MemberViewModel { CanOperateCard: true } member && Application.Current.MainWindow is MainWindow owner)
            ShowMemberSettings(owner, member, ReadSharedRoomExecutionAsync);
    }

    internal void ShowMemberSettings(MainWindow owner, MemberViewModel member,
        Func<Models.AssistantRoomProfile, CancellationToken, Task<OwnedAssistantRoom>> readRoom)
    {
        if (!DisplayedMembers.Contains(member) || _config is not { } config) return;
        // 所有房间视图会按 UID 去重，不能用 UID 或当前登录房间反推卡片来源。
        var uid = member.PlayerUid;
        var profileId = member.SourceRoomProfileId;
        var active = member.IsActiveRoomMember;
        var context = CurrentControlContext();
        var profile = config.FindRoomProfile(profileId);
        var code = profile?.RoomCode ?? "";
        var password = profile?.Password ?? "";
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var target = IsObserverMode ? owner.ActiveMistletoe.RemoteTarget : null;
        var instance = target?.ClientInstanceId;
        var machine = target?.MachineId;
        bool CardCurrent() => !_disposing && ReferenceEquals(config, _config) && CurrentControlContext() == context
            && DisplayedMembers.Contains(member) && member.PlayerUid == uid && member.SourceRoomProfileId == profileId
            && member.IsActiveRoomMember == active;
        bool Connected() => target is { Online: true } && owner.ActiveMistletoe.RemoteTarget == target
            && target.PlayerUid == config.PlayerUid && target.ClientInstanceId == instance && target.MachineId == machine
            && (target.ForceLocal || RemoteCenterTargets.Contains(target));
        bool RoomCurrent() => CardCurrent() && !RoomSwitchBlocksRoomOperations && !RoomSwitchHasPendingRequest && CanEditConfiguration
            && !IsStandaloneMode && profile != null && MatchesSavedPurchaseRoom(config, profile, server, code, password)
            && (active ? ReferenceEquals(profile, config.ActiveRoomProfile) && code == RoomCode
                && RoomServerAddress.Same(server, UnifiedRoomServer.Apply(config.ServerUrl)) : profile.Id != config.ActiveRoomProfileId)
            && (!IsObserverMode || active && Connected());

        var unavailable = IsStandaloneMode ? "单机模式下没有联机房间。"
            : IsObserverMode && (!active || !Connected()) ? "请先在启动中心连接此房间的执行端。"
            : profile == null || string.IsNullOrWhiteSpace(password) ? "请先在房间管理中核对所属房间和密码。"
            : !RoomCurrent() ? "房间或连接已变化，请重新打开设置。" : null;
        var dialog = new MemberSettingsWindow(owner, member.PlayerName, profile?.Name ?? member.RoomLabel,
            member.CanRemoteEdit, unavailable, PrepareRoomAsync);
        if (dialog.ShowDialog() != true) return;
        if (dialog.RoomEditor is { } editor)
        {
            try { editor.ShowExecutionSettings(owner, uid, RoomCurrent); }
            finally { editor.Close(); }
        }
        else if (CardCurrent() && member.CanRemoteEdit)
            OnRemoteConfigEdit(member);
        else
            AutoCloseNoticeWindow.ShowNotice(owner, "远程编辑配置组", "成员或房间已变化，请重新打开设置。");

        async Task<AssistantRoomProfilesWindow> PrepareRoomAsync(CancellationToken token)
        {
            if (!RoomCurrent() || profile == null) throw new InvalidOperationException("房间或连接已变化，请重新打开设置。");
            var room = target != null && IsChuanSanRoom ? null : await readRoom(profile, token);
            token.ThrowIfCancellationRequested();
            if (!RoomCurrent()) throw new InvalidOperationException("房间或连接已变化，请重新打开设置。");
            if (target != null && (room == null || room.RoomType == ControlRoomType.ChuanSan))
                return await PrepareRemoteChuanSanAsync(owner, target, token)
                    ?? throw new InvalidOperationException("目标执行端的房间类型已变化，请重新连接。");
            if (room == null || room.RoomCode != code || room.Members?.Any(m => m.Uid == uid) != true)
                throw new InvalidOperationException("房间或成员已变化，请刷新成员列表后重试。");
            var window = CreateRoomProfilesWindow(config, forMember: true);
            window.LoadMemberExecutionRoom(profile, room);
            return window;
        }
    }
}
