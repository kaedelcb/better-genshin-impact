using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class AssistantRoomProfilesWindow
{
    private RoomExecutionSettingsWindow? _executionWindow;
    internal Func<ChuanSanRoomSettings, string, Task<Services.OwnedAssistantRoom>>? SaveRemoteChuanSan { get; set; }
    internal Func<CancellationToken, Task<RoomExecutionRules?>>? ReadRemoteRules { get; set; }
    internal Func<CancellationToken, Task<Services.OwnedAssistantRoom>>? ReadRemoteChuanSan { get; set; }
    internal Func<RoomExecutionRuleEdit, Task<RoomExecutionRuleReply>>? SaveRemoteRules { get; set; }

    private void OpenExecutionSettingsClick(object sender, RoutedEventArgs e) => ShowExecutionSettings(this, _selfUid);

    // 直达入口只准备当前房间的控件，不显示档案窗口，也不触发档案页的后台读取。
    internal void LoadMemberExecutionRoom(AssistantRoomProfile profile, Services.OwnedAssistantRoom room)
    {
        ProfilesList.SelectedItem = profile;
        if (_savedTarget is not { } target || CurrentNicknameTarget() != target)
            throw new InvalidOperationException("请先在房间管理中核对房间连接信息。");
        if (ControlRoomType.IsValid(room.RoomType))
        {
            _filling = true;
            try { RoomTypeBox.SelectedValue = room.RoomType; }
            finally { _filling = false; }
            _savedEditorFields = ReadEditorFields();
        }
        ApplyMemberPurchase(target, room);
    }

    internal void ShowExecutionSettings(Window owner, string initialUid, Func<bool>? memberCurrent = null)
    {
        if (_executionWindow != null) { _executionWindow.Activate(); return; }
        if (_saving || DataContext is not MainViewModel vm || ProfilesList.SelectedItem is not AssistantRoomProfile profile)
            return;
        void Error(string message)
        {
            if (memberCurrent == null) ShowResult(message);
            else AutoCloseNoticeWindow.ShowNotice(owner, "房间执行设置", message);
        }
        if (memberCurrent?.Invoke() == false)
        {
            Error("成员或房间已变化，请重新打开设置。");
            return;
        }
        if (_savedEditorFields is not { } saved || !_remoteChuanSan && (_savedTarget is null || CurrentNicknameTarget() != _savedTarget)
            || saved.RoomType != SelectedRoomType || saved.Members != MemberUidsBox.Text)
        {
            Error("请先保存房间连接、类型和成员名单，或恢复原设置。备注可稍后保存。");
            return;
        }
        var room = _memberRoom;
        var type = room?.RoomType == ControlRoomType.Auto && room.PurchaseSettings != null ? ControlRoomType.Purchase : room?.RoomType;
        if (type is not (ControlRoomType.Hoeing or ControlRoomType.Purchase or ControlRoomType.Pot or ControlRoomType.ChuanSan)
            || SelectedRoomType != ControlRoomType.Auto && SelectedRoomType != type)
        {
            Error(_purchaseReadError ?? "请先确认房间类型及成员，自动识别未完成时请重新读取。");
            return;
        }
        if (room?.Members is not { Count: > 0 } || room.RoomCode != profile.RoomCode
            || memberCurrent != null && !room.Members.Any(m => m.Uid == initialUid))
        {
            Error("尚未确认房间成员，请重新读取。");
            return;
        }
        var context = _savedTarget;
        bool Current() => ReferenceEquals(ProfilesList.SelectedItem, profile) && ReferenceEquals(room, _memberRoom)
            && (_remoteChuanSan || CurrentNicknameTarget() == context) && SelectedRoomType == saved.RoomType
            && memberCurrent?.Invoke() != false;
        _executionWindow = new RoomExecutionSettingsWindow(owner, profile, room, type, initialUid,
            (query, token) => vm.ReadRoomExecutionAsync(profile, query, token), Current,
            change => vm.SaveRoomExecutionAsync(profile, change),
            _remoteChuanSan ? ReadRemoteRules : token => vm.ReadRoomRulesAsync(profile, token),
            _remoteChuanSan ? SaveRemoteRules : edit => vm.SaveRoomRulesAsync(profile, edit),
            async (pot, purchase) =>
            {
                if (_savedEditorFields is not { } baseline || baseline.Pot != ReadPotEditor() || baseline.Purchase != ReadPurchaseEditor())
                    throw new InvalidOperationException("原房间页面有未保存的共享设置，请先处理原草稿");
                var updated = await vm.SaveSharedRoomExecutionAsync(profile, room, pot, purchase);
                return AcceptShared(updated);
            }, async token =>
            {
                var updated = _remoteChuanSan ? await ReadRemoteChuanSan!(token) : await vm.ReadSharedRoomExecutionAsync(profile, token);
                token.ThrowIfCancellationRequested();
                return AcceptShared(updated);
            }, styleSource: this);
        var window = _executionWindow;
        if (type == ControlRoomType.ChuanSan && room.ChuanSanSettings != null)
        {
            window.AttachChuanSan(ChuanSanEditor, ReadChuanSanSettings, async settings =>
            {
                if (room.ChuanSanRevision is not { } revision || !_remoteChuanSan && CurrentNicknameTarget() != context)
                    throw new InvalidOperationException("传三房间已变化，请重新读取");
                var updated = _remoteChuanSan ? await SaveRemoteChuanSan!(settings, revision)
                    : await vm.SaveChuanSanExecutionAsync(profile, settings, revision);
                if (updated.ChuanSanSettings is not { } confirmed || updated.RoomCode != room.RoomCode || updated.ChuanSanRevision == null
                    || !confirmed.MainUids.SequenceEqual(settings.MainUids) || confirmed != (settings with { MainUids = confirmed.MainUids }))
                    throw new InvalidOperationException("传三设置未确认，请重新读取");
                _memberRoom = room = updated;
                _savedEditorFields = _savedEditorFields! with { ChuanSan = ReadChuanSanEditor() };
                return updated;
            }, () => LoadChuanSanMembers(room.Members!, room.ChuanSanSettings));
        }
        Services.OwnedAssistantRoom AcceptShared(Services.OwnedAssistantRoom updated)
        {
            if (!Current() || updated.RoomCode != room.RoomCode || updated.RoomType != room.RoomType || updated.Members == null
                || !updated.Members.Select(m => m.Uid).SequenceEqual(room.Members!.Select(m => m.Uid)))
                throw new InvalidOperationException("房间或成员已变化，请重新打开");
            if (_savedEditorFields is not { } baseline || baseline.Pot != ReadPotEditor() || baseline.Purchase != ReadPurchaseEditor())
                throw new InvalidOperationException("原房间页面有未保存的共享设置，请先处理原草稿");
            if (updated.ChuanSanSettings != null)
            {
                if (baseline.ChuanSan != ReadChuanSanEditor()) throw new InvalidOperationException("传三草稿已保留，请核对后再保存");
                if (updated.ChuanSanRevision != room.ChuanSanRevision)
                {
                    LoadChuanSanMembers(updated.Members, updated.ChuanSanSettings);
                    baseline = baseline with { ChuanSan = ReadChuanSanEditor() };
                }
            }
            _memberRoom = room = updated;
            if (updated.PotSettings != null) PotEditor.LoadMembers(updated.Members, updated.PotSettings);
            if (updated.PurchaseSettings != null) LoadPurchaseSettings(updated.PurchaseSettings, updated.Members.Select(m => m.Uid).ToArray());
            _savedEditorFields = baseline with { Pot = ReadPotEditor(), Purchase = ReadPurchaseEditor() };
            return updated;
        }
        vm.RoomSettingsChanged += window.RefreshAfterChange;
        try { window.ShowDialog(); }
        finally { vm.RoomSettingsChanged -= window.RefreshAfterChange; _executionWindow = null; }
    }
}
