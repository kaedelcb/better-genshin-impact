using System.Windows;
using Mistletoe.Shared;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using MultiplayerHoeingAssistant.Helpers;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

internal sealed record AssistantRoomDraft(string Name, string Note, string ServerUrl, string RoomCode, string Password,
    List<string> MemberUids, int ExpectedPlayers, Mistletoe.Shared.PurchaseRoomSettings? PurchaseSettings = null,
    TaskConflictPolicySettings? PurchaseWaitingTask = null, IReadOnlyDictionary<string, string>? GameNicknames = null,
    string? RoomType = null, string? MemberPurchaseServer = null, Mistletoe.Shared.PotRoomSettings? PotSettings = null,
    ChuanSanRoomSettings? ChuanSanSettings = null, string? ChuanSanRevision = null)
{
    internal static List<string> ParseMemberUids(string text) => text
        .Split([',', '，', ' ', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.Ordinal).ToList();

    internal static bool HasValidMemberUids(List<string> uids, string selfUid) =>
        uids.Count is >= 1 and <= 64 && uids.Contains(selfUid, StringComparer.Ordinal)
        && uids.All(uid => uid is { Length: >= 1 and <= 16 } && uid.All(char.IsAsciiDigit));
}

public partial class AssistantRoomProfilesWindow : Window
{
    private readonly string _activeId;
    private readonly Func<string> _localId;
    private readonly string _defaultServer;
    private readonly string _selfUid;
    private readonly Func<AssistantRoomProfile?, AssistantRoomDraft, bool, Task<(AssistantRoomProfile Profile, string? Notice)>> _save;
    private readonly Action<AssistantRoomProfile> _remove;
    private readonly Func<IReadOnlyCollection<string>?, string>? _exportRoomBook;
    private readonly Func<string, RoomBookMergeResult>? _mergeRoomBook;
    private readonly Func<string, CancellationToken, Task<ManagedAssistantRoomList>>? _listManagedRooms;
    private CancellationTokenSource? _managedQuery;
    private readonly Func<string, string, bool, Task>? _deleteManagedRoom;
    private readonly List<AssistantRoomProfile> _profiles;
    private sealed record ManagedRoomRow(string RoomCode, string Name, string Status, bool CanDelete,
        IReadOnlyList<OwnedAssistantRoomMember>? Members, bool ViaMembership)
    {
        public string MemberSummary => Members is { Count: > 0 } ? $"{Members.Count} 位登记成员" : "名单未记录";
    }
    private readonly Func<string, string, string, CancellationToken, Task<OwnedAssistantRoom>>? _readNicknames;
    private CancellationTokenSource? _nicknameQuery;
    private sealed record NicknameTarget(string Server, string RoomCode, string Password);
    private NicknameTarget? _loadedNicknameTarget;
    private NicknameTarget? _savedTarget;
    private OwnedAssistantRoom? _memberRoom;
    private string? _purchaseReadError;
    private readonly Func<AssistantRoomProfile, string, OwnedAssistantRoom?, HolderLaunchCard?>? _createLaunchCard;
    private sealed class NicknameRow(string uid)
    {
        public string Uid { get; } = uid;
        public string Nickname { get; set; } = "";
        public string LoadedNickname { get; set; } = "";
        public string ReportedName { get; set; } = "";
    }
    private List<NicknameRow> _nicknameRows = [];
    private sealed record EditorFields(string Name, string Note, string Server, string Code, string Password, string Members, object Expected, string Purchase, string Nicknames, string RoomType, string Pot, string ChuanSan);
    private string SelectedRoomType => RoomTypeBox.SelectedValue as string ?? Mistletoe.Shared.ControlRoomType.Auto;
    private bool _roomTypeTouched;
    private bool _remoteChuanSan;
    private readonly bool _monitorOnly;

    // 监控端只编辑目标执行端已确认的传三共享设置，不加载或保存监控端的房间凭据。
    internal void ShowRemoteChuanSan(OwnedAssistantRoom info, string target, HolderLaunchCard? launcher = null)
    {
        _remoteChuanSan = true;
        HolderLaunchHost.Content = launcher;
        _memberRoom = info;
        NewProfileButton.Visibility = ConnectionTab.Visibility = MembersTab.Visibility = OnlineTab.Visibility = Visibility.Collapsed;
        LoadChuanSanMembers(info.Members ?? [], info.ChuanSanSettings);
        UpdateRoomTypePanels(ProfilesList.SelectedItem as AssistantRoomProfile);
        EditorTabs.SelectedItem = ChuanSanTab;
        SaveProfileButton.Content = "保存传三设置";
        ChuanSanHint.Text = $"执行端：{target} · 房间 {info.RoomCode}。只保存设置，不启动游戏。";
        LoadChuanSanPool(info);
        _savedEditorFields = ReadEditorFields();
    }
    private bool _canEditPurchaseSettings;
    private bool _roomSidebarExpanded;
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(AssistantRoomProfilesWindow));
    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        private set => SetValue(IsCompactProperty, value);
    }
    private EditorFields? _savedEditorFields;
    private string _calculatedRoomCode = "";
    private bool _preserveRoomCode;
    private bool _filling;
    private bool _saving;
    private bool _restoringSelection;

    internal AssistantRoomProfilesWindow(IReadOnlyList<AssistantRoomProfile> profiles, string activeId, Func<string> localId, string server, string selfUid,
        Func<AssistantRoomProfile?, AssistantRoomDraft, bool, Task<(AssistantRoomProfile Profile, string? Notice)>> save, Action<AssistantRoomProfile> remove)
        : this(profiles, activeId, localId, server, selfUid, save, remove, null, null) { }

    internal AssistantRoomProfilesWindow(IReadOnlyList<AssistantRoomProfile> profiles, string activeId, Func<string> localId, string server, string selfUid,
        Func<AssistantRoomProfile?, AssistantRoomDraft, bool, Task<(AssistantRoomProfile Profile, string? Notice)>> save, Action<AssistantRoomProfile> remove,
        Func<IReadOnlyCollection<string>?, string>? exportRoomBook, Func<string, RoomBookMergeResult>? mergeRoomBook,
        Func<string, CancellationToken, Task<ManagedAssistantRoomList>>? listManagedRooms = null, Func<string, string, bool, Task>? deleteManagedRoom = null,
        Func<string, string, string, CancellationToken, Task<OwnedAssistantRoom>>? readNicknames = null,
        Func<AssistantRoomProfile, string, OwnedAssistantRoom?, HolderLaunchCard?>? createLaunchCard = null, bool monitorOnly = false)
    {
        _monitorOnly = monitorOnly;
        _activeId = activeId;
        _localId = localId;
        _defaultServer = server;
        _selfUid = selfUid;
        _save = save;
        _remove = remove;
        _exportRoomBook = exportRoomBook;
        _mergeRoomBook = mergeRoomBook;
        _listManagedRooms = listManagedRooms;
        _deleteManagedRoom = deleteManagedRoom;
        _readNicknames = readNicknames;
        _createLaunchCard = createLaunchCard;
        _profiles = profiles.ToList();
        UpdateLocalMarkers();
        DpiAwarenessController.Initialize(this);
        InitializeComponent();
        // 同一个侧栏移入 Popup 时仍读此窗口的连接状态，不依赖视觉树中的 Window 祖先。
        ProfileSidebar.SetBinding(DataContextProperty, new Binding(nameof(DataContext)) { Source = this });
        RoomSidebarPopup.CustomPopupPlacementCallback = PlaceExpandedRoomSidebar;
        RoomSidebarPopup.Closed += (_, _) => { if (!RoomSidebarPopup.IsOpen) SetRoomSidebarExpanded(false); };
        Deactivated += (_, _) => SetRoomSidebarExpanded(false);
        LocationChanged += (_, _) => SetRoomSidebarExpanded(false);
        SizeChanged += (_, _) =>
        {
            SetRoomSidebarExpanded(false);
            UpdateEditorWidth();
        };
        UpdateEditorWidth();
        ProfileEditorView.GotKeyboardFocus += CloseSidebarOverEditor;
        ProfileEditorView.PreviewMouseDown += CloseSidebarOverEditor;
        // 已统一时说明各房间的服务器地址暂不生效（醒目颜色），未统一时说明可以去 BGI 统一设置
        var unifiedServer = UnifiedRoomServer.Current();
        UnifiedServerHint.Text = UnifiedRoomServer.Hint(unifiedServer);
        if (unifiedServer is not null)
            UnifiedServerHint.Foreground = (System.Windows.Media.Brush)FindResource("RoomWarning");
        CopyRoomBookButton.Visibility = SelectRoomBookButton.Visibility = _exportRoomBook is null ? Visibility.Collapsed : Visibility.Visible;
        PasteRoomBookButton.Visibility = _mergeRoomBook is null ? Visibility.Collapsed : Visibility.Visible;
        RoomBookExpander.Visibility = _exportRoomBook is null && _mergeRoomBook is null ? Visibility.Collapsed : Visibility.Visible;
        ManageRoomsButton.Visibility = _listManagedRooms is null || _deleteManagedRoom is null ? Visibility.Collapsed : Visibility.Visible;
        ManagedUidText.Text = "本机 UID " + _selfUid;
        ExpectedCountBox.ItemsSource = new[] { 1, 2, 3, 4 };
        ChuanSanSize.ItemsSource = new[] { 1, 2, 3 };
        ChuanSanSize.SelectionChanged += (_, _) => RefreshChuanSanCount();
        ChuanSanWorlds.TextChanged += (_, _) => RefreshChuanSanCount();
        RoomTypeBox.IsEnabled = _readNicknames != null;
        RoomTypeBox.SelectionChanged += (_, _) =>
        {
            if (_filling) return;
            _roomTypeTouched = true;
            UpdateRoomTypePanels(ProfilesList.SelectedItem as AssistantRoomProfile);
            if (SelectedRoomType == ControlRoomType.ChuanSan) EditorTabs.SelectedItem = ChuanSanTab;
        };
        GameNicknamesPanel.Visibility = Visibility.Collapsed;
        MemberUidsBox.TextChanged += (_, _) =>
        {
            if (_filling) return;
            var uids = AssistantRoomDraft.ParseMemberUids(MemberUidsBox.Text);
            UpdateLegacyRoomCode(uids);
            UpdateNicknameRows(uids);
        };
        ServerBox.TextChanged += (_, _) => OnTargetEdited();
        RoomCodeBox.TextChanged += (_, _) => OnTargetEdited();
        RoomPasswordBox.PasswordChanged += (_, _) => OnTargetEdited();
        ProfilesList.ItemsSource = _profiles.ToList();
        ProfilesList.SelectedItem = _profiles.FirstOrDefault(p => p.Id == activeId) ?? _profiles.FirstOrDefault();
        if (ProfilesList.SelectedItem is null) Fill(null);
        Closing += (_, e) => { if (_saving || _switchingRoutes || !CanDiscardLaunchChanges()) e.Cancel = true; };
        Closed += (_, _) => { CancelManagedQuery(); _nicknameQuery?.Cancel(); _nicknameQuery = null; };
    }

    // 旧版曾移动订阅文件；仅给确有暂存的执行端保留恢复入口。全房开关不操作文件。
    private bool _switchingRoutes;

    private void ShortRoutesVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;
        var user = DataContext is ViewModels.MainViewModel { IsExecutorMode: true } vm
            ? ViewModels.MainViewModel.TryResolveBgiUserConfigRoot(vm.Config?.BgiPath) : null;
        RestoreLegacyRoutes.Visibility = user != null && System.IO.File.Exists(System.IO.Path.Combine(user, "BGI-PurchaseRouteTest", "original.sha256"))
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RestoreLegacyRoutesClick(object sender, RoutedEventArgs e)
    {
        if (_switchingRoutes || DataContext is not ViewModels.MainViewModel { IsExecutorMode: true } vm) return;
        _switchingRoutes = true;
        RestoreLegacyRoutes.IsEnabled = false;
        try
        {
            if (vm.HasActivePurchaseRound) throw new InvalidOperationException("本机团购正在进行，请在本轮结束后恢复。");
            var user = ViewModels.MainViewModel.TryResolveBgiUserConfigRoot(vm.Config?.BgiPath)
                ?? throw new InvalidOperationException("无法确认本机 BGI 数据目录，请检查助手中的 BGI 路径。");
            await Task.Run(() => new PurchaseRouteSwitch(user).SetEnabled(user, false));
            RestoreLegacyRoutes.Visibility = Visibility.Collapsed;
            ShowResult("已恢复本机旧版工具暂存的线路。");
        }
        catch (Exception ex) { ShowResult(ex.Message); }
        finally { _switchingRoutes = false; RestoreLegacyRoutes.IsEnabled = true; }
    }

    // 同一组输入控件换行显示，不重建选择、绑定或草稿。
    private void UpdateEditorWidth()
    {
        var compact = (ActualWidth > 0 ? ActualWidth : Width) < 694;
        if (IsCompact == compact) return;
        IsCompact = compact;
        SidebarColumn.Width = new GridLength(compact ? 166 : 184);
        ProfileEditorView.Margin = compact ? new Thickness(12, 8, 6, 6) : new Thickness(16, 12, 10, 8);
        NicknameColumnHeadings.ColumnDefinitions[0].Width = new GridLength(compact ? 0 : 128);
        UidHeading.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        NameHeading.Text = compact ? "上报名称 / 成员 UID" : "上报名称";
    }

    private static CustomPopupPlacement[] PlaceExpandedRoomSidebar(Size popupSize, Size targetSize, Point offset) =>
    [
        new(new Point(targetSize.Width - popupSize.Width, 0), PopupPrimaryAxis.Horizontal),
        new(new Point(0, 0), PopupPrimaryAxis.Horizontal)
    ];

    private void ToggleRoomSidebarClick(object sender, RoutedEventArgs e) => SetRoomSidebarExpanded(!_roomSidebarExpanded, focusToggle: true);

    private void SetRoomSidebarExpanded(bool expanded, bool focusToggle = false)
    {
        if (_roomSidebarExpanded == expanded) return;
        _roomSidebarExpanded = expanded;
        ProfilesList.Tag = expanded;
        ExpandRoomSidebarButton.Content = expanded ? "收起" : "展开";
        ExpandRoomSidebarButton.ToolTip = expanded ? "收起房间档案（Esc）" : "向左展开房间档案";
        if (expanded)
        {
            InlineRoomSidebarHost.Children.Remove(ProfileSidebar);
            ExpandedRoomSidebarHost.Children.Add(ProfileSidebar);
            RoomSidebarPopup.IsOpen = true;
        }
        else
        {
            RoomSidebarPopup.IsOpen = false;
            ExpandedRoomSidebarHost.Children.Remove(ProfileSidebar);
            InlineRoomSidebarHost.Children.Add(ProfileSidebar);
        }
        if (!focusToggle) return;
        ProfileSidebar.UpdateLayout();
        ExpandRoomSidebarButton.Focus();
    }

    private void CloseSidebarOverEditor(object sender, RoutedEventArgs e)
    {
        if (!RoomSidebarPopup.IsOpen || PresentationSource.FromVisual(RoomSidebarFlyout) is null) return;
        // 贴近屏幕左边时，展开区会临时覆盖编辑区的一部分。让已经获得焦点的表单重新露出来。
        var popupRight = RoomSidebarFlyout.PointToScreen(new Point(RoomSidebarFlyout.ActualWidth, 0)).X;
        var editorLeft = ProfileEditorView.PointToScreen(new Point()).X;
        if (popupRight > editorLeft) SetRoomSidebarExpanded(false);
    }

    private bool TryCloseExpandedRoomSidebar(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !_roomSidebarExpanded) return false;
        e.Handled = true;
        SetRoomSidebarExpanded(false, focusToggle: true);
        return true;
    }

    private void ExpandedSidebarPreviewKeyDown(object sender, KeyEventArgs e) => TryCloseExpandedRoomSidebar(e);

    private bool CanDiscardLaunchChanges() => HolderLaunchHost.Content is not HolderLaunchCard { HasPendingChanges: true }
        || MessageBox.Show(this, "小号管理有未保存的设置或待确认的操作，仍要离开当前档案吗？", "小号管理",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != ProfilesList || _restoringSelection) return;
        if (!_saving && e.RemovedItems.Count > 0 && !CanDiscardLaunchChanges())
        {
            _restoringSelection = true;
            try { ProfilesList.SelectedItem = e.RemovedItems[0]; }
            finally { _restoringSelection = false; }
            return;
        }
        Fill(ProfilesList.SelectedItem as AssistantRoomProfile);
    }

    private void NewProfileClick(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        if (ProfilesList.SelectedIndex < 0) Fill(null);
        else ProfilesList.SelectedIndex = -1;
        if (ProfilesList.SelectedIndex >= 0) return;
        FocusConnectionField(RoomNameBox);
    }

    private void FocusConnectionField(Control field)
    {
        EditorTabs.SelectedItem = ConnectionTab;
        EditorTabs.UpdateLayout();
        field.Focus();
    }

    private void SetEditorTabVisibility(TabItem tab, Visibility visibility)
    {
        if (visibility == Visibility.Collapsed && ReferenceEquals(EditorTabs.SelectedItem, tab))
            EditorTabs.SelectedItem = ConnectionTab;
        tab.Visibility = visibility;
    }

    private void Fill(AssistantRoomProfile? room)
    {
        var active = room is not null && room.Id == _activeId;
        var local = room is not null && room.Id == _localId();
        var localKnown = _profiles.Count(p => p.Id == _localId()) == 1 && !string.IsNullOrEmpty(_localId());
        ProtectedHint.Text = local ? "本机档案不可移除" : active ? "当前房间不可移除" : "";
        EditorHint.Text = room is null ? "建房按完整成员 UID 算出固定房号。原房仍在时，填原密码即可保存原房，不改共享设置。"
            : local ? "本机房间不可删除。服务器地址、房间凭据和成员可在设置页面中的「本机设置」中修改。"
            : active ? "当前房间不可删除，可在这里修改名称、备注或调整人数。"
            : room.NeedsRoomPassword ? "需填写密码。请使用本机玩家的正常入房密码和成员 UID（包含本机玩家），保存后才能连接。"
            : !localKnown ? "本机设置的房间无法确认，暂不能移除档案。"
            : string.IsNullOrWhiteSpace(room.RoomCode) ? "填写完整成员 UID 可自动填入旧房间号。"
            : "保存档案后，切到此房间时会连接这里的服务器。";
        _filling = true;
        RoomNameBox.Text = room?.Name ?? "";
        RoomNoteBox.Text = room?.Note ?? "";
        ServerBox.Text = room?.ServerUrl ?? _defaultServer;
        _calculatedRoomCode = "";
        _preserveRoomCode = RoomBookTransfer.UsesExactRoomCode(room);
        ServerBox.IsReadOnly = RoomCodeBox.IsReadOnly = MemberUidsBox.IsReadOnly = active || local;
        RoomCodeBox.MaxLength = _preserveRoomCode ? 128 : 6;
        RoomCodeBox.CharacterCasing = _preserveRoomCode ? CharacterCasing.Normal : CharacterCasing.Upper;
        RoomCodeBox.ToolTip = _preserveRoomCode ? "已保存的房间号区分大小写；修改成员不会重新计算房间号。"
            : "建房按完整成员 UID 计算固定号；保存已有房间也可以填写队友给的房号。";
        RoomCodeBox.Text = room?.RoomCode ?? "";
        RoomPasswordBox.Password = room?.Password ?? "";
        try
        {
            MemberUidsBox.Text = room is null ? _selfUid : string.Join(", ", room.TeamUids);
            RoomTypeBox.SelectedValue = Mistletoe.Shared.ControlRoomType.IsValid(room?.RoomType) ? room!.RoomType : Mistletoe.Shared.ControlRoomType.Auto;
        }
        finally { _filling = false; }
        _roomTypeTouched = false;
        var uids = AssistantRoomDraft.ParseMemberUids(MemberUidsBox.Text);
        if (room is null || string.IsNullOrWhiteSpace(room.RoomCode))
            UpdateLegacyRoomCode(uids);
        _nicknameQuery?.Cancel();
        _nicknameQuery = null;
        _loadedNicknameTarget = null;
        _savedTarget = room is null ? null : CurrentNicknameTarget();
        _memberRoom = null;
        ClearChuanSanPool();
        _purchaseReadError = null;
        HolderLaunchHost.Content = null;
        _nicknameRows = [];
        PotEditor.LoadMembers([], new([]));
        LoadChuanSanMembers([], null);
        UpdateNicknameRows(uids);
        ReadNicknamesButton.IsEnabled = RetryPurchaseButton.IsEnabled = true;
        NicknameStatus.Text = "";
        ExpectedCountBox.SelectedItem = Math.Clamp(room?.ExpectedHoeingPlayers ?? 4, 1, 4);
        UpdateRoomTypePanels(room);
        MemberUidsExpander.IsExpanded = room is null || GameNicknamesPanel.Visibility != Visibility.Visible;
        LoadPurchaseSettings(null, null);
        RoomPasswordBox.IsEnabled = !active && !local;
        SaveProfileButton.Content = room is null ? "保存已有房间" : "保存档案";
        CreateRoomButton.Visibility = room is null ? Visibility.Visible : Visibility.Collapsed;
        RemoveProfileButton.Visibility = room is not null && !active && !local && localKnown ? Visibility.Visible : Visibility.Collapsed;
        HoeingDetails.Visibility = room is null ? Visibility.Collapsed : Visibility.Visible;
        SetEditorTabVisibility(OnlineTab, HoeingDetails.Visibility);
        if (room is not null)
        {
            var bindings = room.OnlineHoeingGroupNames.Count == 0 ? "未绑定" : string.Join("、", room.OnlineHoeingGroupNames);
            var scheduled = string.IsNullOrWhiteSpace(room.ScheduledOnlineTime) ? "未设置" : room.ScheduledOnlineTime
                + (room.ScheduledOnlineRequiresConfirmation ? "（待确认）" : "");
            var shortcuts = room.QuickCommands.Count(pair => !string.IsNullOrWhiteSpace(pair.Value));
            HoeingSummary.Text = bindings;
            OnlineSchedule.Text = scheduled;
            CompletionAction.Text = DescribeCompletion(room);
            ShortcutCount.Text = $"已设置 {shortcuts} 项";
        }
        _savedEditorFields = ReadEditorFields();
        UpdateTransferButtons();
        ShowResult("");
        if (room != null && _readNicknames != null && CurrentNicknameTarget() != null)
            _ = ReadNicknamesAsync();
    }

    private void OnTargetEdited()
    {
        if (_filling || _savedTarget is null) return;
        if (CurrentNicknameTarget() == _savedTarget)
        {
            if (_purchaseReadError != null) _ = ReadNicknamesAsync();
            return;
        }
        _nicknameQuery?.Cancel();
        _nicknameQuery = null;
        ReadNicknamesButton.IsEnabled = RetryPurchaseButton.IsEnabled = true;
        _memberRoom = null;
        ClearChuanSanPool();
        LoadChuanSanMembers([], null);
        if (HolderLaunchHost.Content is not HolderLaunchCard { HasPendingChanges: true }) HolderLaunchHost.Content = null;
        LoadPurchaseSettings(null, null);
        _purchaseReadError = "连接信息已更改，请先保存档案或恢复原信息后重新读取。";
        UpdateRoomTypePanels(ProfilesList.SelectedItem as AssistantRoomProfile);
    }

    private void UpdateRoomTypePanels(AssistantRoomProfile? room)
    {
        var confirmed = _memberRoom?.SupportsPurchaseSettings == true;
        var purchase = SelectedRoomType == Mistletoe.Shared.ControlRoomType.Purchase
            || SelectedRoomType == Mistletoe.Shared.ControlRoomType.Auto
                && (confirmed ? _memberRoom!.PurchaseSettings != null : room?.IsPurchaseRoom == true);
        var pot = SelectedRoomType == Mistletoe.Shared.ControlRoomType.Pot;
        var chuanSan = SelectedRoomType == ControlRoomType.ChuanSan;
        SetEditorTabVisibility(ChuanSanTab, chuanSan ? Visibility.Visible : Visibility.Collapsed);
        ChuanSanPoolPanel.Visibility = _memberRoom?.ChuanSanSettings != null && (!_monitorOnly || _remoteChuanSan)
            ? Visibility.Visible : Visibility.Collapsed;
        ChuanSanEditor.IsEnabled = _remoteChuanSan || !_monitorOnly && (room == null || _memberRoom != null && CurrentNicknameTarget() == _savedTarget);
        ChuanSanHint.Text = ChuanSanEditor.IsEnabled ? "保存设置不会启动游戏。请在主界面使用一键传三。"
            : _monitorOnly ? "请先在启动中心连接执行端，再打开目标房间的传三设置。"
            : _purchaseReadError ?? "正在读取该房间的成员和传三设置…";
        SetEditorTabVisibility(PotTab, pot ? Visibility.Visible : Visibility.Collapsed);
        PotEditor.IsEnabled = room == null || _memberRoom != null && CurrentNicknameTarget() == _savedTarget;
        NicknameHelp.Text = pot || chuanSan ? "自动组队使用游戏昵称。可一键读取并预填，重名或不符时在这里修正。"
            : "房间成员共享，供团购放人使用。留空沿用上报名称。";
        var kind = chuanSan ? "传三" : pot ? "罐子" : purchase ? "团购" : SelectedRoomType == Mistletoe.Shared.ControlRoomType.Hoeing ? "锄地" : "自动";
        var role = room is null ? "新档案" : room.IsActiveRoom ? "当前房间" : room.IsLocalRoom ? "本机房间" : "正在编辑";
        EditorTitle.Text = $"{role} · {kind}";
        ExecutionSettingsButton.Visibility = room != null && (room.RoomType == null || ControlRoomType.IsValid(room.RoomType))
            && (_memberRoom?.RoomType == null || ControlRoomType.IsValid(_memberRoom.RoomType))
            ? Visibility.Visible : Visibility.Collapsed;
        RoomPurpose.Text = chuanSan ? "传三 · 传奇（4人）" : pot ? "罐子 · 至冬-盗罐者" : purchase ? "狗粮团购" : SelectedRoomType == Mistletoe.Shared.ControlRoomType.Hoeing ? "联机锄地" : "自动识别";
        WaitingTaskRow.Visibility = Visibility.Collapsed;
        if (purchase && room?.ArtifactsPurchaseWaitingTask is { Policy: TaskConflictPolicy.RunSpecified } waiting)
        {
            WaitingTask.Text = waiting.SpecifiedTaskName;
            WaitingTaskRow.Visibility = Visibility.Visible;
        }
        if (!purchase && !pot && !chuanSan) MemberUidsExpander.IsExpanded = true;
        ExpectedHoeingCountPanel.Visibility = purchase || pot || chuanSan ? Visibility.Collapsed : Visibility.Visible;
        GameNicknamesPanel.Visibility = (purchase || pot || chuanSan) && _readNicknames != null ? Visibility.Visible : Visibility.Collapsed;
        SetEditorTabVisibility(PurchaseTab, purchase ? Visibility.Visible : Visibility.Collapsed);
        var legacy = _memberRoom is { SupportsPurchaseSettings: false } && room?.IsActiveRoom == true && room.IsPurchaseRoom && HolderLaunchHost.Content != null;
        _canEditPurchaseSettings = purchase && (legacy || _memberRoom?.PurchaseSettings is not null);
        PurchaseMainWait.IsReadOnly = PurchaseFinalWait.IsReadOnly =
            PurchaseHolderWait.IsReadOnly = PurchaseGatheringWait.IsReadOnly = !_canEditPurchaseSettings;
        SetEditorTabVisibility(HolderLaunchTab, room != null && (_createLaunchCard != null || _remoteChuanSan && HolderLaunchHost.Content != null)
            ? Visibility.Visible : Visibility.Collapsed);
        var targetCurrent = _remoteChuanSan || _savedTarget != null && CurrentNicknameTarget() == _savedTarget;
        PurchasePool.IsEnabled = _canEditPurchaseSettings;
        SharedShortRoutes.IsEnabled = _canEditPurchaseSettings && _memberRoom?.PurchaseSettings?.ShortRouteMode != null;
        ShortRoutesUnsupported.Visibility = _canEditPurchaseSettings && !SharedShortRoutes.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        var typeChanged = _roomTypeTouched && _memberRoom != null && (purchase != (legacy || _memberRoom.PurchaseSettings != null)
            || pot != (_memberRoom.RoomType == Mistletoe.Shared.ControlRoomType.Pot)
            || chuanSan != (_memberRoom.RoomType == ControlRoomType.ChuanSan));
        var canManage = targetCurrent && _memberRoom != null && !typeChanged && HolderLaunchHost.Content != null;
        HolderLaunchHost.Visibility = canManage ? Visibility.Visible : Visibility.Collapsed;
        LaunchUnavailable.Visibility = canManage ? Visibility.Collapsed : Visibility.Visible;
        RetryLaunchButton.Visibility = targetCurrent && _purchaseReadError != null ? Visibility.Visible : Visibility.Collapsed;
        LaunchUnavailableText.Text = !targetCurrent ? "请先保存该房间的服务器地址、房间号和密码，或恢复原连接信息。"
            : typeChanged ? "房间类型已修改，请先保存档案或恢复原类型。"
            : _purchaseReadError ?? (_memberRoom is null && _readNicknames != null ? "正在读取此房间的成员…"
                : "此房间暂不可管理小号。请检查连接或更新协调服务器后重试。");
        PurchaseSettingsHint.Visibility = (pot && !PotEditor.IsEnabled || purchase && !_canEditPurchaseSettings) ? Visibility.Visible : Visibility.Collapsed;
        PurchaseSettingsStatus.Visibility = PurchaseSettingsHint.Visibility;
        RetryPurchaseButton.Visibility = purchase && _purchaseReadError != null && _savedTarget != null && CurrentNicknameTarget() == _savedTarget
            ? Visibility.Visible : Visibility.Collapsed;
        PurchaseSettingsHint.Text = PurchaseSettingsStatus.Text = pot ? _purchaseReadError ?? "正在读取罐子房间设置…" : room is null
            ? "保存团购房间后，可设置占位小号和等待时间。"
            : _readNicknames is null ? "请在联网模式下读取团购设置。"
            : _savedTarget is null ? "请先保存该房间的服务器地址、房间号和密码。"
            : _purchaseReadError ?? (_memberRoom is null ? "正在读取此房间的团购设置…"
                : !confirmed ? "当前服务器不支持免进房管理，请更新协调服务器。"
                : "请先保存团购房间类型，再编辑占位小号和等待时间。");
    }

    private void LoadPurchaseSettings(Mistletoe.Shared.PurchaseRoomSettings? settings, IReadOnlyList<string>? members)
    {
        PurchasePool.Children.Clear();
        foreach (var uid in members ?? [])
            PurchasePool.Children.Add(new CheckBox
            {
                Content = uid, Style = (Style)FindResource("RoomLaunchCheck"), Margin = new Thickness(0, 4, 16, 4),
                IsChecked = settings?.HolderUids.Contains(uid) == true
            });
        SharedShortRoutes.IsChecked = settings?.ShortRouteMode == true;
        PurchaseMainWait.Text = settings?.MainOnlineWaitSeconds.ToString() ?? "—";
        PurchaseFinalWait.Text = settings?.FinalOnlineWaitSeconds.ToString() ?? "—";
        PurchaseHolderWait.Text = settings?.HolderPreparationWaitSeconds.ToString() ?? "—";
        PurchaseGatheringWait.Text = settings?.GatheringRecoveryWaitSeconds.ToString() ?? "—";
    }

    private string DescribeCompletion(AssistantRoomProfile room)
    {
        if (room.OnlineHoeingCompletionPolicy != "switchRoom") return room.OnlineHoeingCompletionPolicy switch
        {
            "stop" => "停止", "runSpecified" => "执行 " + room.OnlineHoeingSpecifiedTaskName, _ => "恢复被打断的任务"
        };
        if (room.OnlineHoeingRoomSwitchCompletion is { RunAfterSwitch: true, DirectOnline: true })
            return "切换助手房间（切换后动作冲突，请重新选择）";
        if (room.OnlineHoeingRoomSwitchCompletion is not { } link || !link.IsValid || link.SourceProfileId != room.Id
            || !MatchesIdentity(room, link.SourceServerUrl, link.SourceRoomCode))
            return "切换助手房间（源房间身份待重新确认）";
        var targets = _profiles.Where(p => p.Id == link.TargetProfileId).ToArray();
        if (targets.Length != 1 || !MatchesIdentity(targets[0], link.TargetServerUrl, link.TargetRoomCode))
            return $"切换助手房间「{link.TargetName} · {link.TargetRoomCode}」（目标已失效，请重新选择）";
        var target = targets[0];
        var after = link.RunAfterSwitch
            ? "执行 " + (room.OnlineHoeingSpecifiedTaskType switch { "group" => "配置组", "onedragon" => "一条龙", "workflow" => "计划表", _ => "指定任务" })
                + "「" + room.OnlineHoeingSpecifiedTaskName + "」"
            : link.DirectOnline ? "直接上线" : "待命";
        if (link.RunAfterSwitch && (room.OnlineHoeingSpecifiedStartMode is not ("beginning" or "node")
            || string.IsNullOrWhiteSpace(room.OnlineHoeingSpecifiedConfigRevision))) after += "（任务待重新确认）";
        return $"切换到「{target.Name} · {target.RoomCode}」；切换成功后：{after}";

        bool MatchesIdentity(AssistantRoomProfile profile, string server, string roomCode)
            => profile.RoomCode == roomCode && RoomServerAddress.Same(
                string.IsNullOrWhiteSpace(profile.ServerUrl) ? _defaultServer : profile.ServerUrl, server);
    }

    private void UpdateLegacyRoomCode(List<string> memberUids)
    {
        if (RoomCodeBox.IsReadOnly || _preserveRoomCode) return;
        _calculatedRoomCode = AssistantRoomDraft.HasValidMemberUids(memberUids, _selfUid)
            ? AssistConfigManager.GenerateControlRoomCode(memberUids) : "";
        RoomCodeBox.Text = _calculatedRoomCode;
    }

    private string ReadPurchaseEditor() => !_canEditPurchaseSettings ? "" : PurchaseEditorValues();

    private IEnumerable<string> PurchaseHolderValues() => PurchasePool.Children.OfType<CheckBox>()
        .Where(box => box.IsChecked == true).Select(box => (string)box.Content);

    private string PurchaseEditorValues() => string.Join('|', new[]
    {
        string.Join(",", PurchaseHolderValues()),
        PurchaseMainWait.Text, PurchaseFinalWait.Text, PurchaseHolderWait.Text, PurchaseGatheringWait.Text,
        SharedShortRoutes.IsChecked == true ? "short" : "full"
    });

    private void UpdateNicknameRows(IReadOnlyList<string> uids)
    {
        MemberCount.Text = $"{uids.Count} 人 · " + (MemberUidsBox.IsReadOnly ? "只读" : "逗号分隔");
        var previous = _nicknameRows.ToDictionary(row => row.Uid, StringComparer.Ordinal);
        _nicknameRows = uids.Select(uid => previous.GetValueOrDefault(uid) ?? new NicknameRow(uid)).ToList();
        var members = _nicknameRows.Select(row => new OwnedAssistantRoomMember(row.Uid, row.Nickname)).ToArray();
        PotEditor.LoadMembers(members, null);
        if (_memberRoom == null && !_monitorOnly)
            LoadChuanSanMembers(members, ChuanSanMains.Children.Count == 0 ? null : ReadChuanSanSettings());
        NicknameRows.ItemsSource = _nicknameRows;
    }

    private NicknameTarget? CurrentNicknameTarget()
    {
        var code = _preserveRoomCode ? RoomCodeBox.Text.Trim() : RoomCodeBox.Text.Trim().ToUpperInvariant();
        return RoomBookTransfer.IsValidRoomCode(code) && !string.IsNullOrWhiteSpace(RoomPasswordBox.Password)
            && RoomServerAddress.TryNormalize(UnifiedRoomServer.Apply(ServerBox.Text), out var server)
            ? new(server, code, RoomPasswordBox.Password) : null;
    }

    private async void RetryPurchaseClick(object sender, RoutedEventArgs e)
    {
        if (_savedTarget != null && CurrentNicknameTarget() == _savedTarget) await ReadNicknamesAsync();
    }

    private void ApplyMemberPurchase(NicknameTarget target, OwnedAssistantRoom? info, string? failure = null)
    {
        if (target != _savedTarget || ProfilesList.SelectedItem is not AssistantRoomProfile profile || _memberRoom != null) return;
        _memberRoom = info;
        _purchaseReadError = failure;
        if (info?.Members is { } registered)
        {
            PotEditor.LoadMembers(registered.Select(m => m with { Name = info.GameNicknames?.GetValueOrDefault(m.Uid) ?? m.Name }),
                info.PotSettings ?? new([]));
            if (!_monitorOnly && info.ChuanSanSettings != null) LoadChuanSanPool(info);
            if (!_monitorOnly)
                LoadChuanSanMembers(registered.Select(m => m with { Name = info.GameNicknames?.GetValueOrDefault(m.Uid) ?? m.Name }),
                    info.ChuanSanSettings);
            if (_savedEditorFields is { } original) _savedEditorFields = original with { Pot = ReadPotEditor(), ChuanSan = ReadChuanSanEditor() };
        }
        var settings = info?.PurchaseSettings;
        if (info != null)
        {
            HolderLaunchHost.Content ??= _createLaunchCard?.Invoke(profile, target.Server, info);
            if (HolderLaunchHost.Content is HolderLaunchCard card)
                card.MemberUids = info.Members?.Select(m => m.Uid).ToArray() ?? profile.TeamUids.ToArray();
        }
        if (settings != null)
            LoadPurchaseSettings(settings, info!.Members?.Select(m => m.Uid).ToArray());
        else if (info is { SupportsPurchaseSettings: false } && profile.IsActiveRoom && profile.IsPurchaseRoom && HolderLaunchHost.Content != null)
            LoadPurchaseSettings(profile.ArtifactsPurchaseSettings ?? new Mistletoe.Shared.PurchaseRoomSettings([]), profile.TeamUids);
        UpdateRoomTypePanels(profile);
        if (_savedEditorFields is { } saved && (settings != null || _canEditPurchaseSettings))
            _savedEditorFields = saved with { Purchase = PurchaseEditorValues() };
    }

    private async void ReadNicknamesClick(object sender, RoutedEventArgs e) => await ReadNicknamesAsync(prefill: true);

    private async Task ReadNicknamesAsync(bool prefill = false)
    {
        if (_readNicknames == null || _nicknameQuery != null) return;
        if (CurrentNicknameTarget() is not { } target)
        {
            NicknameStatus.Text = "请先填写已有房间的服务器、房间号和密码。";
            return;
        }
        using var query = new CancellationTokenSource();
        _nicknameQuery = query;
        ReadNicknamesButton.IsEnabled = RetryPurchaseButton.IsEnabled = false;
        NicknameStatus.Text = "正在读取服务器成员昵称…";
        try
        {
            var room = await _readNicknames(target.Server, target.RoomCode, target.Password, query.Token);
            if (_nicknameQuery != query || CurrentNicknameTarget() != target) return;
            if (!_roomTypeTouched && Mistletoe.Shared.ControlRoomType.IsValid(room.RoomType))
            {
                var previousPurchase = ReadPurchaseEditor();
                _filling = true;
                try { RoomTypeBox.SelectedValue = room.RoomType; }
                finally { _filling = false; }
                UpdateRoomTypePanels(ProfilesList.SelectedItem as AssistantRoomProfile);
                if (_savedEditorFields is { } savedType)
                    _savedEditorFields = savedType with { RoomType = SelectedRoomType,
                        Purchase = previousPurchase == savedType.Purchase ? ReadPurchaseEditor() : savedType.Purchase };
            }
            ApplyMemberPurchase(target, room);
            var hadEdits = _nicknameRows.Any(row => row.Nickname != row.LoadedNickname);
            var suggestions = (room.Members ?? []).ToDictionary(member => member.Uid, member => member.Name, StringComparer.Ordinal);
            foreach (var row in _nicknameRows)
            {
                var configured = room.GameNicknames?.GetValueOrDefault(row.Uid) ?? "";
                var suggested = suggestions.GetValueOrDefault(row.Uid) ?? "";
                if (row.Nickname == row.LoadedNickname)
                    row.Nickname = prefill && configured.Length == 0 ? suggested : configured;
                row.LoadedNickname = configured;
                row.ReportedName = suggested;
            }
            _loadedNicknameTarget = target;
            NicknameRows.ItemsSource = null;
            NicknameRows.ItemsSource = _nicknameRows;
            if (!hadEdits && !prefill && _savedEditorFields is { } saved)
                _savedEditorFields = saved with { Nicknames = ReadNicknameEditor() };
            NicknameStatus.Text = prefill ? "已预填未设置的昵称，请核对游戏内名称后保存。" : "已读取共享昵称。可参考上报名称，也可点击按钮预填。";
        }
        catch (Exception ex)
        {
            if (_nicknameQuery == query && CurrentNicknameTarget() == target)
            {
                NicknameStatus.Text = "暂未读取昵称：" + ex.Message;
                ApplyMemberPurchase(target, null, "房间设置读取失败：" + ex.Message);
            }
        }
        finally
        {
            if (_nicknameQuery == query)
            {
                _nicknameQuery = null;
                ReadNicknamesButton.IsEnabled = RetryPurchaseButton.IsEnabled = true;
            }
        }
    }

    private string ReadNicknameEditor() => string.Join('\n', _nicknameRows.Select(row => row.Uid + ":" + row.Nickname));

    private string ReadPotEditor() => SelectedRoomType == Mistletoe.Shared.ControlRoomType.Pot
        ? System.Text.Json.JsonSerializer.Serialize(PotEditor.Settings) : "";

    private EditorFields ReadEditorFields() => new(RoomNameBox.Text, RoomNoteBox.Text, ServerBox.Text, RoomCodeBox.Text,
        RoomPasswordBox.Password, MemberUidsBox.Text, ExpectedCountBox.SelectedItem ?? 4, ReadPurchaseEditor(), ReadNicknameEditor(), SelectedRoomType, ReadPotEditor(), ReadChuanSanEditor());

    private ChuanSanRoomSettings ReadChuanSanSettings() => new(
        ChuanSanMains.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray(),
        ChuanSanSize.SelectedItem is int count ? count : 0, int.TryParse(ChuanSanWorlds.Text, out var worlds) ? worlds : 0,
        ChuanSanMainWorlds.IsChecked == true, ChuanSanFollow.IsChecked == true,
        ChuanSanPrepare.IsChecked == true, ChuanSanStop.IsChecked == true);

    private string ReadChuanSanEditor() => SelectedRoomType == ControlRoomType.ChuanSan
        ? System.Text.Json.JsonSerializer.Serialize(ReadChuanSanSettings()) + ":" + ChuanSanWorlds.Text : "";

    private void LoadChuanSanMembers(IEnumerable<OwnedAssistantRoomMember> members, ChuanSanRoomSettings? saved)
    {
        ChuanSanMains.Children.Clear();
        foreach (var member in members)
        {
            var row = new CheckBox
            {
                Tag = member.Uid, Margin = new Thickness(0, 5, 16, 5),
                Content = string.IsNullOrWhiteSpace(member.Name) ? member.Uid : $"{member.Name} · {member.Uid}",
                IsChecked = saved?.MainUids.Contains(member.Uid) ?? member.Uid == _selfUid
            };
            row.SetResourceReference(StyleProperty, "RoomLaunchCheck");
            row.SetResourceReference(ContentControl.ContentTemplateProperty, "RoomWrappingText");
            row.Checked += (_, _) => RefreshChuanSanCount();
            row.Unchecked += (_, _) => RefreshChuanSanCount();
            ChuanSanMains.Children.Add(row);
        }
        ChuanSanSize.ItemsSource = Enumerable.Range(1, Math.Clamp(4 - ChuanSanMains.Children.OfType<CheckBox>().Count(c => c.IsChecked == true), 1, 3));
        ChuanSanSize.SelectedItem = saved?.HoldersPerGroup ?? 1;
        ChuanSanWorlds.Text = (saved?.HolderWorlds ?? 30).ToString();
        ChuanSanMainWorlds.IsChecked = saved?.MainWorlds == true;
        ChuanSanFollow.IsChecked = saved?.HoldersFollow == true;
        ChuanSanPrepare.IsChecked = saved?.PrepareNext == true;
        ChuanSanStop.IsChecked = saved?.StopOnAllExp == true;
        RefreshChuanSanCount();
    }

    private void RefreshChuanSanCount()
    {
        var settings = ReadChuanSanSettings();
        var mains = settings.MainUids.Length;
        var allowed = Math.Clamp(4 - mains, 1, 3);
        if (ChuanSanSize.Items.Count != allowed)
        {
            ChuanSanSize.ItemsSource = Enumerable.Range(1, allowed);
            ChuanSanSize.SelectedItem = Math.Clamp(settings.HoldersPerGroup, 1, allowed);
            return;
        }
        var error = settings.Validate(ChuanSanMains.Children.OfType<CheckBox>().Select(c => (string)c.Tag).ToArray());
        ChuanSanSummary.SetResourceReference(TextBlock.ForegroundProperty, error != null ? "RoomWarning" : "RoomMuted");
        if (error != null) { ChuanSanSummary.Text = error; return; }
        var groups = settings.HolderWorlds / settings.HoldersPerGroup;
        var remainder = settings.HolderWorlds % settings.HoldersPerGroup;
        ChuanSanSummary.Text = $"{mains} 主 + {settings.HoldersPerGroup} 小 · 固定 {settings.PartySize} 人 · 计划 {groups} 整组"
            + (remainder == 0 ? "" : $"。剩余 {remainder} 个不足一组，不开锄。");
    }

    private bool HasUnsavedEditorChanges => _savedEditorFields != ReadEditorFields() || HolderLaunchHost.Content is HolderLaunchCard { HasPendingChanges: true };

    private void UpdateTransferButtons()
    {
        ActiveRoomName.Text = _profiles.FirstOrDefault(p => p.IsActiveRoom)?.Name ?? "";
        RoomBookCountText.Text = $"{_profiles.Count}/{RoomBookTransfer.MaxProfiles}";
        RoomBookCountText.ToolTip = $"已保存 {_profiles.Count} / {RoomBookTransfer.MaxProfiles} 个房间";
        var editing = !_saving && ManagedRooms.Visibility != Visibility.Visible;
        NewProfileButton.IsEnabled = editing && _profiles.Count < RoomBookTransfer.MaxProfiles;
        CopyRoomBookButton.IsEnabled = editing && _exportRoomBook is not null;
        SelectRoomBookButton.IsEnabled = CopyRoomBookButton.IsEnabled && _profiles.Count > 0;
        PasteRoomBookButton.IsEnabled = editing && _mergeRoomBook is not null;
        ManageRoomsButton.IsEnabled = !_saving;
    }

    private async void ManageRoomsClick(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        SetManagedView(open: true);
        ManagedServerBox.Text = ProfilesList.SelectedItem is AssistantRoomProfile profile && profile.Id == _activeId ? _defaultServer : ServerBox.Text;
        ManagedServerBox.Focus();
        await QueryManagedRoomsAsync();
    }

    private void BackToProfilesClick(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        CancelManagedQuery();
        SetManagedView(open: false);
        ManageRoomsButton.Focus();
    }

    private void SetManagedView(bool open)
    {
        if (open) SetRoomSidebarExpanded(false);
        ManagedRooms.Visibility = ManagedRoomActions.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ProfileSidebar.Visibility = ProfileEditorView.Visibility = ProfileActions.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        UpdateTransferButtons();
        ShowResult("");
    }

    private void ManagedServerChanged(object sender, TextChangedEventArgs e)
    {
        if (ManagedQueryState is null || DeleteManagedRoomButton is null) return;
        CancelManagedQuery();
        ShowManagedQueryState("查询房间", "使用本机已保存的房号和入房密码，验证你在这台服务器上的房间。");
        ShowResult("");
    }

    private void ManagedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateManagedDeleteButton();
        if (ManagedMembersPanel is null) return;
        var selected = ManagedRoomList.SelectedItem as ManagedRoomRow;
        ManagedMembersPanel.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        ManagedMembersHeading.Text = selected is null ? "" : $"房间 {selected.RoomCode} · 成员名单";
        ManagedMembersList.ItemsSource = selected?.Members?.Select(member => new OwnedAssistantRoomMember(member.Uid,
            string.IsNullOrWhiteSpace(member.Name) ? "昵称未记录" : member.Name)).ToArray();
        ManagedMembersEmpty.Visibility = selected?.Members is { Count: > 0 } ? Visibility.Collapsed : Visibility.Visible;
        ManagedMembersEmpty.Text = selected?.Members is null ? "当前服务器未提供成员名单。" : "服务器未登记这个房间的成员名单。";
    }

    private void UpdateManagedDeleteButton()
    {
        if (DeleteManagedRoomButton is null) return;
        var selected = ManagedRoomList.SelectedItem as ManagedRoomRow;
        DeleteManagedRoomButton.IsEnabled = !_saving && selected?.CanDelete == true;
        DeleteManagedRoomButton.ToolTip = selected is null ? "先选择一个空闲房间。"
            : selected.CanDelete ? "删除此房间的服务器登记。" : selected.Status + "，暂不可删除。";
    }

    private void CancelManagedQuery()
    {
        var query = _managedQuery;
        _managedQuery = null;
        query?.Cancel();
    }

    private void ShowManagedQueryState(string title, string detail, bool error = false)
    {
        ShowManagedRooms([]);
        ManagedQueryTitle.Text = title;
        ManagedQueryDetail.Text = detail;
        ManagedQueryTitle.Foreground = (System.Windows.Media.Brush)FindResource(error ? "RoomWarning" : "GoldText");
        ManagedQueryState.Visibility = Visibility.Visible;
        RefreshManagedRoomsButton.IsEnabled = _managedQuery is null;
    }

    private void ShowManagedRooms(ManagedRoomRow[] rows)
    {
        ManagedRoomList.ItemsSource = rows;
        var hasRooms = rows.Length > 0;
        ManagedRoomList.Visibility = ManagedRoomCount.Visibility = DeleteManagedRoomButton.Visibility = hasRooms ? Visibility.Visible : Visibility.Collapsed;
        ManagedQueryState.Visibility = Visibility.Collapsed;
        ManagedRoomCount.Text = $"服务器房间 · 共 {rows.Length} 个";
        UpdateManagedDeleteButton();
    }

    private void ShowNoManagedRooms(string notice = "") => ShowManagedQueryState("没有查到已验证的房间",
        (string.IsNullOrEmpty(notice) ? "" : notice + "\n") + "如果房间还没保存在本机，请返回房间档案，通过「保存已有房间」填写房号和入房密码，再回来查询。");

    private async void RefreshManagedRoomsClick(object sender, RoutedEventArgs e) => await QueryManagedRoomsAsync();

    private async void ManagedServerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await QueryManagedRoomsAsync();
    }

    private async Task QueryManagedRoomsAsync()
    {
        if (_saving || _managedQuery is not null || _listManagedRooms is null) return;
        ShowResult("");
        if (!RoomServerAddress.TryNormalize(ManagedServerBox.Text, out var server))
        {
            ShowManagedQueryState("服务器地址无效", "请输入有效的 HTTP 或 HTTPS 地址后重试。", error: true);
            ManagedServerBox.Focus();
            return;
        }
        using var query = new CancellationTokenSource();
        _managedQuery = query;
        ShowManagedQueryState("正在查询房间…", "可以修改地址或返回房间档案。");
        try
        {
            var result = await _listManagedRooms(server, query.Token);
            if (_managedQuery != query) return;
            if (result.Rooms.Count == 0) { ShowNoManagedRooms(result.Notice); return; }
            ShowManagedRooms(result.Rooms.Select(room =>
            {
                var profile = _profiles.FirstOrDefault(p => p.RoomCode == room.RoomCode
                    && RoomServerAddress.Same(p.Id == _activeId || string.IsNullOrWhiteSpace(p.ServerUrl) ? _defaultServer : p.ServerUrl, server));
                return new ManagedRoomRow(room.RoomCode, profile?.Name ?? "",
                    room.Busy ? "使用中" : "可删除", !room.Busy, room.Members, room.ViaMembership);
            }).ToArray());
            ShowResult(result.Notice);
        }
        catch (Exception ex)
        {
            if (_managedQuery == query)
                ShowManagedQueryState("查询失败", ex is OperationCanceledException ? "服务器响应超时，请重试。" : ex.Message, error: true);
        }
        finally
        {
            if (_managedQuery == query)
            {
                _managedQuery = null;
                RefreshManagedRoomsButton.IsEnabled = true;
            }
        }
    }

    private async void DeleteManagedRoomClick(object sender, RoutedEventArgs e)
    {
        if (_saving || _deleteManagedRoom is null || ManagedRoomList.SelectedItem is not ManagedRoomRow { CanDelete: true } room
            || !RoomServerAddress.TryNormalize(ManagedServerBox.Text, out var server)) return;
        if (MessageBox.Show(this, DescribeServerRoomDeletion(room.RoomCode, room.Name, server),
                "删除服务器房间", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _saving = true;
        ManagedRooms.IsEnabled = ManagedRoomActions.IsEnabled = false;
        ShowResult($"正在删除房间 {room.RoomCode}…", "RoomMuted");
        try
        {
            await _deleteManagedRoom(server, room.RoomCode, room.ViaMembership);
            var remaining = ManagedRoomList.Items.OfType<ManagedRoomRow>().Where(row => row.RoomCode != room.RoomCode).ToArray();
            if (remaining.Length == 0) ShowNoManagedRooms();
            else ShowManagedRooms(remaining);
            ShowResult($"服务器房间 {room.RoomCode} 已删除。本机档案和历史日志已保留。", "RoomSuccess");
        }
        catch (Exception ex) { ShowResult(ex.Message); }
        finally
        {
            _saving = false;
            ManagedRooms.IsEnabled = ManagedRoomActions.IsEnabled = true;
            UpdateManagedDeleteButton();
        }
    }

    internal static string DescribeServerRoomDeletion(string code, string name, string server) =>
        $"房间：{(string.IsNullOrWhiteSpace(name) ? code : $"{name}（{code}）")}\n服务器：{server}\n\n" +
        "这将永久删除服务器的房间登记。所有成员（包括你）都将无法再用这个房号加入。\n" +
        "本机房间档案和服务器历史日志不会删除。\n\n确定删除这个服务器房间吗？";

    private void CopyManagementIdClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(AssistantRoomOwnership.GetManagementId());
            ShowResult("已复制房主管理编号，可交给管理员绑定旧房。", "RoomSuccess");
        }
        catch (Exception ex) { ShowResult("复制房主管理编号失败：" + ex.Message); }
    }

    private void CopyRoomBookClick(object sender, RoutedEventArgs e) => CopyRoomBook(null);

    private void SelectRoomBookClick(object sender, RoutedEventArgs e)
    {
        if (!SelectRoomBookButton.IsEnabled) return;
        RoomBookSelectionList.ItemsSource = _profiles;
        UpdateRoomBookSelectionCount();
        ShowResult("");
        SetRoomBookSelectionView(open: true);
    }

    private void RoomBookSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRoomBookSelectionCount();

    private void UpdateRoomBookSelectionCount()
    {
        var count = RoomBookSelectionList.SelectedItems.Count;
        RoomBookSelectionCount.Text = $"已选 {count} 个房间";
        ConfirmRoomBookSelectionButton.IsEnabled = count > 0;
    }

    private void ConfirmRoomBookSelectionClick(object sender, RoutedEventArgs e)
    {
        var ids = RoomBookSelectionList.SelectedItems.Cast<AssistantRoomProfile>().Select(profile => profile.Id).ToArray();
        if (ids.Length > 0 && CopyRoomBook(ids)) SetRoomBookSelectionView(open: false);
    }

    private void CancelRoomBookSelectionClick(object sender, RoutedEventArgs e) => CancelRoomBookSelection();

    private void OpenLaunchSettingsClick(object sender, RoutedEventArgs e)
    {
        if (HolderLaunchHost is { Visibility: Visibility.Visible, Content: HolderLaunchCard card })
        {
            EditorTabs.SelectedItem = HolderLaunchTab;
            EditorTabs.UpdateLayout();
            card.NavigateSettings(true);
            card.SettingsButton.Focus();
        }
    }

    private void RoomWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || TryCloseExpandedRoomSidebar(e)) return;
        if (RoomBookSelection.IsVisible) CancelRoomBookSelection();
        else if (ManagedRooms.IsVisible) BackToProfilesClick(this, e);
        else if (HolderLaunchHost is { IsVisible: true, Content: HolderLaunchCard card }
            && Keyboard.FocusedElement is not ComboBox { IsDropDownOpen: true })
        {
            if (!card.DismissStopConfirmation())
            {
                if (card.SettingsVisibility != Visibility.Visible) return;
                card.NavigateSettings(false);
                card.SettingsButton.Focus();
            }
        }
        else return;
        e.Handled = true;
    }

    private void CancelRoomBookSelection()
    {
        SetRoomBookSelectionView(open: false);
        ShowResult("");
    }

    private void SetRoomBookSelectionView(bool open)
    {
        if (open) SetRoomSidebarExpanded(false);
        RoomBookSelection.Visibility = RoomBookSelectionActions.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ProfileSidebar.Visibility = ProfileEditorView.Visibility = ProfileActions.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        if (open) RoomBookSelectionList.Focus();
        else
        {
            RoomBookSelectionList.UnselectAll();
            RoomBookSelectionList.ItemsSource = null;
            SelectRoomBookButton.Focus();
        }
    }

    private bool CopyRoomBook(IReadOnlyCollection<string>? profileIds)
    {
        if (_saving || _exportRoomBook is null) return false;
        try
        {
            Clipboard.SetText(_exportRoomBook(profileIds));
            var count = profileIds is null ? "全部已保存的" : $"所选的 {profileIds.Count} 个";
            ShowResult($"已复制{count}房间资料（不含密码和任务设置）。" +
                (HasUnsavedEditorChanges ? "当前编辑尚未保存，未包含在复制内容中。" : "可到另一台助手或网页的房间管理中粘贴。"), "RoomSuccess");
            return true;
        }
        catch (Exception ex)
        {
            ShowResult("复制房间簿失败：" + ex.Message);
            return false;
        }
    }

    private void PasteRoomBookClick(object sender, RoutedEventArgs e)
    {
        if (_saving || _mergeRoomBook is null) return;
        if (HasUnsavedEditorChanges)
        {
            ShowResult("请先保存当前档案，或切换到另一个已保存档案后再粘贴房间簿。当前编辑仍保留。");
            return;
        }
        try
        {
            if (!Clipboard.ContainsText()) { ShowResult("剪贴板中没有房间簿文本，请先复制房间簿。"); return; }
            var selected = (ProfilesList.SelectedItem as AssistantRoomProfile)?.Id;
            var result = _mergeRoomBook(Clipboard.GetText());
            _profiles.Clear();
            _profiles.AddRange(result.Profiles);
            RefreshProfiles(_profiles.FirstOrDefault(p => p.Id == selected));
            ShowResult($"已合并 {result.ImportedCount} 个房间，跳过重复 {result.SkippedCount} 个。原档案不变。"
                + (result.ImportedCount > 0 ? "新档案需填写密码及本机入房资料；未切换或登录任何新房间。" : ""), "RoomSuccess");
        }
        catch (Exception ex) { ShowResult("房间簿未能合并：" + ex.Message); }
    }

    private async void SaveProfileClick(object sender, RoutedEventArgs e) => await SaveAsync(create: false);
    private async void CreateRoomClick(object sender, RoutedEventArgs e) => await SaveAsync(create: true);

    private async Task SaveAsync(bool create)
    {
        if (_saving || _poolBusy) return;
        if (_monitorOnly && !_remoteChuanSan && (SelectedRoomType == ControlRoomType.ChuanSan || _memberRoom?.RoomType == ControlRoomType.ChuanSan))
        {
            EditorTabs.SelectedItem = ChuanSanTab;
            ShowResult("请先连接执行端，再打开目标房间的传三设置。");
            return;
        }
        if (HolderLaunchHost is { Visibility: Visibility.Visible, Content: HolderLaunchCard { HasPendingChanges: true } card })
        {
            EditorTabs.SelectedItem = HolderLaunchTab;
            EditorTabs.UpdateLayout();
            card.NavigateSettings(true);
            card.SaveButton.BringIntoView();
            ShowResult("小号管理有未保存的设置或待确认的操作，请先在此页处理。");
            return;
        }
        if (HolderLaunchHost.Visibility != Visibility.Visible && !CanDiscardLaunchChanges()) return;
        if (!RoomServerAddress.TryNormalize(ServerBox.Text, out _))
        {
            ShowResult("服务器地址需要填写有效的 http:// 或 https:// 地址，不能带账号、查询参数或片段。");
            FocusConnectionField(ServerBox);
            return;
        }
        var memberUids = AssistantRoomDraft.ParseMemberUids(MemberUidsBox.Text);
        if (create && RoomCodeBox.Text.Trim() != _calculatedRoomCode && !string.IsNullOrWhiteSpace(RoomCodeBox.Text))
        {
            ShowResult("已填写现有房间号，请点「保存已有房间」。");
            FocusConnectionField(RoomCodeBox);
            return;
        }
        var selected = ProfilesList.SelectedItem as AssistantRoomProfile;
        ChuanSanRoomSettings? chuanSanSettings = null;
        if (SelectedRoomType == ControlRoomType.ChuanSan && (create || _roomTypeTouched || ReadChuanSanEditor() != _savedEditorFields?.ChuanSan))
        {
            if (!create && (selected == null || !ChuanSanEditor.IsEnabled || _memberRoom?.Members == null))
            {
                ShowResult("请先读取已保存房间的成员和传三设置。");
                return;
            }
            chuanSanSettings = ReadChuanSanSettings();
            if (chuanSanSettings.Validate(_memberRoom?.Members?.Select(m => m.Uid).ToArray() ?? memberUids.ToArray()) is { } issue)
            {
                EditorTabs.SelectedItem = ChuanSanTab;
                ShowResult(issue);
                return;
            }
        }
        Mistletoe.Shared.PotRoomSettings? potSettings = null;
        if (SelectedRoomType == Mistletoe.Shared.ControlRoomType.Pot && (create || _roomTypeTouched
            || ReadPotEditor() != _savedEditorFields?.Pot || _memberRoom?.PotSettings != null))
        {
            if (!PotEditor.IsEnabled || selected != null && _savedTarget != CurrentNicknameTarget())
            {
                ShowResult("请先读取当前房间的成员和罐子设置。");
                return;
            }
            potSettings = PotEditor.Settings;
            var roster = _memberRoom?.Members?.Select(m => m.Uid).ToList() ?? memberUids;
            if (PotRoomEditor.Validate(potSettings, roster) is { } error)
            {
                EditorTabs.SelectedItem = PotTab;
                ShowResult(error);
                return;
            }
        }
        Mistletoe.Shared.PurchaseRoomSettings? purchaseSettings = null;
        if (_canEditPurchaseSettings && ReadPurchaseEditor() != _savedEditorFields?.Purchase)
        {
            if (_savedTarget is null || CurrentNicknameTarget() != _savedTarget)
            {
                ShowResult("房间信息已变化，请重新读取团购设置。");
                return;
            }
            var holders = PurchaseHolderValues().ToList();
            if (holders.Count < 3 || holders.Count >= PurchasePool.Children.Count
                || holders.Distinct(StringComparer.Ordinal).Count() != holders.Count
                || _memberRoom is { SupportsPurchaseSettings: true } info
                    && holders.Any(uid => info.Members?.Any(member => member.Uid == uid) != true))
            {
                EditorTabs.SelectedItem = PurchaseTab;
                PurchaseScroll.ScrollToTop();
                ShowResult("请选择至少三个不同的占位小号，并保留至少一个主号。");
                return;
            }
            if (!int.TryParse(PurchaseMainWait.Text, out var mainWait) || mainWait < 0
                || !int.TryParse(PurchaseFinalWait.Text, out var finalWait) || finalWait < 0
                || !int.TryParse(PurchaseHolderWait.Text, out var holderWait) || holderWait < 0
                || !int.TryParse(PurchaseGatheringWait.Text, out var gatheringWait) || gatheringWait < 0)
            {
                EditorTabs.SelectedItem = PurchaseTab;
                PurchaseScroll.ScrollToTop();
                ShowResult("团购等待时间请填写非负整数（秒）。");
                EditorTabs.UpdateLayout();
                var invalid = new[] { PurchaseMainWait, PurchaseFinalWait, PurchaseHolderWait, PurchaseGatheringWait }
                    .First(box => !int.TryParse(box.Text, out var seconds) || seconds < 0);
                invalid.Focus();
                invalid.BringIntoView();
                return;
            }
            purchaseSettings = new(holders, mainWait, finalWait, holderWait, gatheringWait,
                SharedShortRoutes.IsEnabled ? SharedShortRoutes.IsChecked == true : null);
        }
        var nicknames = _nicknameRows.Where(row => GameNicknamesPanel.Visibility == Visibility.Visible
                && (create ? !string.IsNullOrWhiteSpace(row.Nickname) : row.Nickname.Trim() != row.LoadedNickname))
            .ToDictionary(row => row.Uid, row => row.Nickname.Trim(), StringComparer.Ordinal);
        if (nicknames.Count > 0 && !create && _loadedNicknameTarget is { } loaded && CurrentNicknameTarget() != loaded)
        {
            EditorTabs.SelectedItem = MembersTab;
            ShowResult("房间凭据已变化，请重新读取服务器昵称后保存。");
            return;
        }
        _nicknameQuery?.Cancel();
        _nicknameQuery = null;
        ReadNicknamesButton.IsEnabled = RetryPurchaseButton.IsEnabled = true;
        var draft = new AssistantRoomDraft(RoomNameBox.Text, RoomNoteBox.Text, ServerBox.Text, create ? "" : RoomCodeBox.Text, RoomPasswordBox.Password,
            memberUids, ExpectedCountBox.SelectedItem is int players ? players : 4, purchaseSettings,
            GameNicknames: nicknames.Count > 0 ? nicknames : null,
            RoomType: create || _roomTypeTouched || chuanSanSettings != null ? SelectedRoomType : null,
            ChuanSanSettings: chuanSanSettings, ChuanSanRevision: _memberRoom?.ChuanSanRevision,
            PotSettings: potSettings, MemberPurchaseServer: purchaseSettings != null && _memberRoom?.SupportsPurchaseSettings == true ? _savedTarget?.Server : null);
        _saving = true;
        try
        {
            NewProfileButton.IsEnabled = ProfilesList.IsEnabled = Editor.IsEnabled = SaveProfileButton.IsEnabled = CreateRoomButton.IsEnabled = RemoveProfileButton.IsEnabled = false;
            UpdateTransferButtons();
            ShowResult(create ? "正在向目标服务器建房…" : "正在保存档案…", "RoomMuted");
            var (saved, notice) = await _save(selected, draft, create);
            if (_remoteChuanSan) { _saving = false; Close(); return; }
            var index = _profiles.FindIndex(profile => profile.Id == saved.Id);
            if (index < 0) _profiles.Add(saved);
            else _profiles[index] = saved;
            RefreshProfiles(saved);
            ShowResult((potSettings != null || chuanSanSettings != null ? $"房间 {saved.RoomCode} 已保存。" : purchaseSettings == null ? $"房间 {saved.RoomCode} 的本机档案已保存。" : $"房间 {saved.RoomCode} 的档案和团购设置已保存。") + notice, string.IsNullOrEmpty(notice) ? "RoomSuccess" : "RoomWarning");
        }
        catch (Exception ex)
        {
            ShowResult(ex.Message);
            if (_memberRoom == null && _savedTarget != null && CurrentNicknameTarget() == _savedTarget && _readNicknames != null)
                _ = ReadNicknamesAsync();
        }
        finally
        {
            _saving = false;
            ProfilesList.IsEnabled = Editor.IsEnabled = SaveProfileButton.IsEnabled = CreateRoomButton.IsEnabled = RemoveProfileButton.IsEnabled = true;
            UpdateTransferButtons();
        }
    }

    private void RemoveProfileClick(object sender, RoutedEventArgs e)
    {
        if (_saving || ProfilesList.SelectedItem is not AssistantRoomProfile room || room.Id == _activeId
            || room.Id == _localId() || _profiles.Count(p => p.Id == _localId()) != 1) return;
        if (MessageBox.Show(this, "移除「" + room.Name + "」的本机档案？不删除服务器房间和历史记录。", "移除本机档案",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            _remove(room);
            _profiles.Remove(room);
            RefreshProfiles(_profiles.FirstOrDefault(p => p.Id == _activeId) ?? _profiles.FirstOrDefault());
            ShowResult("档案已移除。", "RoomSuccess");
        }
        catch (Exception ex) { ShowResult(ex.Message); }
    }

    private void UpdateLocalMarkers()
    {
        var localId = _localId();
        var unique = !string.IsNullOrEmpty(localId) && _profiles.Count(p => p.Id == localId) == 1;
        var activeUnique = !string.IsNullOrEmpty(_activeId) && _profiles.Count(p => p.Id == _activeId) == 1;
        foreach (var profile in _profiles)
        {
            profile.IsLocalRoom = unique && profile.Id == localId;
            profile.IsActiveRoom = activeUnique && profile.Id == _activeId;
        }
    }

    private void RefreshProfiles(AssistantRoomProfile? selected)
    {
        UpdateLocalMarkers();
        ProfilesList.ItemsSource = _profiles.ToList();
        ProfilesList.SelectedItem = selected;
        if (selected is null) Fill(null);
    }

    private void ShowResult(string text, string brush = "RoomWarning")
    {
        ResultText.Foreground = (System.Windows.Media.Brush)FindResource(brush);
        ResultText.Text = text;
        ResultScroll.ScrollToTop();
        ResultText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}
