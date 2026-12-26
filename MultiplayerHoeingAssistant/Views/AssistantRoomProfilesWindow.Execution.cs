using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class AssistantRoomProfilesWindow
{
    private RoomExecutionSettingsWindow? _executionWindow;

    private void OpenExecutionSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_executionWindow != null) { _executionWindow.Activate(); return; }
        if (_saving || _remoteChuanSan || DataContext is not MainViewModel vm || ProfilesList.SelectedItem is not AssistantRoomProfile profile)
            return;
        if (_savedEditorFields is not { } saved || _savedTarget is null || CurrentNicknameTarget() != _savedTarget
            || saved.RoomType != SelectedRoomType || saved.Members != MemberUidsBox.Text)
        {
            ShowResult("请先保存房间连接、类型和成员名单，或恢复原设置。备注可稍后保存。");
            return;
        }
        var room = _memberRoom;
        var type = room?.RoomType == ControlRoomType.Auto && room.PurchaseSettings != null ? ControlRoomType.Purchase : room?.RoomType;
        if (type is not (ControlRoomType.Hoeing or ControlRoomType.Purchase or ControlRoomType.Pot)
            || SelectedRoomType != ControlRoomType.Auto && SelectedRoomType != type)
        {
            ShowResult(_purchaseReadError ?? "请先确认房间类型及成员，自动识别未完成时请重新读取。");
            return;
        }
        if (room?.Members is not { Count: > 0 } || room.RoomCode != profile.RoomCode)
        {
            ShowResult("尚未确认房间成员，请重新读取。");
            return;
        }
        var context = _savedTarget;
        _executionWindow = new RoomExecutionSettingsWindow(this, profile, room, type, _selfUid,
            (query, token) => vm.ReadRoomExecutionAsync(profile, query, token),
            () => ReferenceEquals(ProfilesList.SelectedItem, profile) && ReferenceEquals(room, _memberRoom)
                && CurrentNicknameTarget() == context && SelectedRoomType == saved.RoomType,
            change => vm.SaveRoomExecutionAsync(profile, change),
            token => vm.ReadRoomRulesAsync(profile, token), edit => vm.SaveRoomRulesAsync(profile, edit),
            async (pot, purchase) =>
            {
                if (_savedEditorFields is not { } baseline || baseline.Pot != ReadPotEditor() || baseline.Purchase != ReadPurchaseEditor())
                    throw new InvalidOperationException("原房间页面有未保存的共享设置，请先处理原草稿");
                var updated = await vm.SaveSharedRoomExecutionAsync(profile, room, pot, purchase);
                return AcceptShared(updated);
            }, async token =>
            {
                var updated = await vm.ReadSharedRoomExecutionAsync(profile, token);
                token.ThrowIfCancellationRequested();
                return AcceptShared(updated);
            }, owner => vm.PrepareExecutionActionsAsync(profile.Id, owner));
        Services.OwnedAssistantRoom AcceptShared(Services.OwnedAssistantRoom updated)
        {
            if (!ReferenceEquals(ProfilesList.SelectedItem, profile) || CurrentNicknameTarget() != context || !ReferenceEquals(room, _memberRoom)
                || updated.RoomType != room.RoomType || updated.Members == null || !updated.Members.Select(m => m.Uid).SequenceEqual(room.Members!.Select(m => m.Uid)))
                throw new InvalidOperationException("房间或成员已变化，请重新打开");
            if (_savedEditorFields is not { } baseline || baseline.Pot != ReadPotEditor() || baseline.Purchase != ReadPurchaseEditor())
                throw new InvalidOperationException("原房间页面有未保存的共享设置，请先处理原草稿");
            _memberRoom = room = updated;
            if (updated.PotSettings != null) PotEditor.LoadMembers(updated.Members, updated.PotSettings);
            if (updated.PurchaseSettings != null) LoadPurchaseSettings(updated.PurchaseSettings, updated.Members.Select(m => m.Uid).ToArray());
            _savedEditorFields = baseline with { Pot = ReadPotEditor(), Purchase = ReadPurchaseEditor() };
            return updated;
        }
        var window = _executionWindow;
        vm.RoomSettingsChanged += window.RefreshAfterChange;
        try { window.ShowDialog(); }
        finally { vm.RoomSettingsChanged -= window.RefreshAfterChange; _executionWindow = null; }
    }
}
