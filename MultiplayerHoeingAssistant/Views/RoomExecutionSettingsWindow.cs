using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Helpers;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow : Window
{
    private readonly Func<RoomExecutionQuery, CancellationToken, Task<RoomExecutionSnapshot>> _read;
    private readonly Func<bool> _current;
    private readonly string _type;
    private OwnedAssistantRoom _room;
    private RoomExecutionSnapshot? _snapshot;
    private CancellationTokenSource? _pending;
    private readonly ComboBox _groups = new() { MinWidth = 150, MaxWidth = 245 };
    private readonly Dictionary<string, string?> _lastGroup = [];
    private readonly Dictionary<string, string> _checks = [];
    private readonly HashSet<string> _details = [];
    private readonly Button _saveButton;
    private readonly Button _cancel;
    private readonly Button _copy;
    private string _selected;
    private string _page = "基础设置";
    private string _memberStatus = "";
    private bool _closed;
    private bool _closing;
    private bool _refreshPending;
    private bool _updating;
    private bool _saving;
    private bool _previewing;
    private bool IsPrompt => _overlay.Visibility == Visibility.Visible;
    private bool IsEnvironment => _type == ControlRoomType.Pot || IsChuanHolder(_selected);
    private bool IsHost => (_type == ControlRoomType.Hoeing || _type == ControlRoomType.Pot && _snapshot?.Values.Group != null)
        && CurrentValue("角色") == "房主";
    private RoomExecutionTask? TaskOf(RoomExecutionSnapshot? source) => source?.Values.Tasks.Where(t => t.Enabled).Take(2).ToArray() is [var task] ? task : null;
    private string NameOf(string uid) => _room.GameNicknames?.GetValueOrDefault(uid) is { Length: > 0 } nick ? nick : _room.Members!.First(m => m.Uid == uid).Name;
    private readonly Window _styleSource;
    private Style StyleFor(string key) => (Style)_styleSource.FindResource(key);
    private DataTemplate WrappingText => (DataTemplate)FindResource("RoomWrappingText");
    private Brush ColorFor(string key) => (Brush)(TryFindResource(key) ?? _styleSource.FindResource(key));
    private TextBlock Text(string text, string style) => new() { Text = text, Style = StyleFor(style), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private TextBlock Hint(string message) => new() { Text = message, FontSize = 12, LineHeight = 19, TextWrapping = TextWrapping.Wrap, Foreground = ColorFor("Hint") };
    private TextBlock Warning(string message)
    {
        var text = Hint(message);
        text.Foreground = ColorFor("RoomWarning");
        return text;
    }
    private Button Button(string text) => new() { Content = text, Style = (Style)FindResource(typeof(Button)), MinHeight = 32, Padding = new Thickness(12, 5, 12, 5), FontSize = 13, Margin = new Thickness(8, 0, 0, 0) };
    private Button ActionButton(string title, Action action, bool primary = false)
    {
        var button = Button(title);
        if (primary) button.Style = (Style)FindResource("MemberDialogPrimaryButton");
        button.Click += (_, _) => action();
        return button;
    }
    private static T Named<T>(T control, string name) where T : FrameworkElement
    {
        AutomationProperties.SetName(control, name);
        return control;
    }

    internal RoomExecutionSettingsWindow(Window owner, AssistantRoomProfile profile, OwnedAssistantRoom room, string type, string self,
        Func<RoomExecutionQuery, CancellationToken, Task<RoomExecutionSnapshot>> read, Func<bool> current,
        Func<RoomExecutionChange, Task<RoomExecutionResult>>? save = null,
        Func<CancellationToken, Task<RoomExecutionRules?>>? readRules = null, Func<RoomExecutionRuleEdit, Task<RoomExecutionRuleReply>>? saveRules = null,
        Func<PotRoomSettings?, PurchaseRoomSettings?, Task<OwnedAssistantRoom>>? saveShared = null,
        Func<CancellationToken, Task<OwnedAssistantRoom>>? readShared = null, Window? styleSource = null)
    {
        InitializeComponent();
        MemberDialogTheme.Apply(this);
        Owner = owner;
        // 从成员卡片直达时，主窗口负责定位，房间档案仍提供原有样式和共享控件。
        _styleSource = styleSource ?? owner;
        foreach (var key in new object[] { "RoomCard", "RoomSectionHeading", "RoomFormLabel", "RoomHelperText",
                     "RoomWarning", "RoomMuted", "RoomLaunchCheck", "RoomWrappingText", "GoldComboBox", typeof(TextBox) })
            Resources[key] = _styleSource.FindResource(key);
        FontFamily = _styleSource.FontFamily;
        _room = room;
        _type = type;
        _read = read;
        _current = current;
        _save = save;
        _readRules = readRules;
        _saveRules = saveRules;
        _saveShared = saveShared;
        _readShared = readShared;
        var members = room.Members ?? throw new InvalidOperationException("尚未确认房间成员");
        _selected = members.FirstOrDefault(m => m.Uid == self)?.Uid ?? members.First().Uid;
        Title = "房间执行设置 · " + profile.Name;
        var kind = type switch { ControlRoomType.Pot => "罐子", ControlRoomType.Purchase => "狗粮团购", ControlRoomType.ChuanSan => "传三", _ => "联机锄地" };
        _heading.Text = $"{kind} · {profile.Name}  # {room.RoomCode}";
        _heading.ToolTip = _heading.Text;
        _memberCount.Text = $"房间成员  {members.Count}";
        _groups.Style = StyleFor("GoldComboBox");
        _groups.ItemContainerStyle = (Style)FindResource("GoldComboItem");
        Named(_groups, "绑定配置组");
        _groups.SelectionChanged += (_, _) =>
        {
            if (_updating || _groups.SelectedItem is not string selected) return;
            _updating = true;
            _groups.SelectedItem = _snapshot?.Values.Group ?? (IsEnvironment ? "本房个人设置" : null);
            _updating = false;
            ChangeTarget(_selected, selected == "本房个人设置" ? null : selected);
        };
        _scroll.Style = _memberScroll.Style = StyleFor("GoldScrollViewer");
        _titleActions.Children.Add(ActionButton("重新读取", () => Guard(() => Reload(_snapshot?.Values.Group))));
        _titleActions.Children.Add(ActionButton("关闭", Close));
        var scan = ActionButton("全员检查", () => _ = CheckAllAsync());
        scan.FontSize = 12;
        scan.Padding = new Thickness(6, 2, 6, 2);
        _checkButtons.Children.Add(scan);
        _actions.Children.Add(_copy = ActionButton("按项复制", StartCopy));
        _actions.Children.Add(_cancel = ActionButton("取消", Discard));
        _actions.Children.Add(_saveButton = ActionButton("保存设置", () => Save(), true));
        DpiAwarenessController.Initialize(this);
        Loaded += (_, _) => Fit();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Fit);
        SizeChanged += (_, _) => ResizeLayout();
        Closed += (_, _) => { _closed = true; _pending?.Cancel(); };
        Closing += (_, e) =>
        {
            if (_closing) return;
            if (_saving) { e.Cancel = true; return; }
            if (IsPrompt) { e.Cancel = true; Dismiss(); return; }
            if (HasChanges)
            {
                e.Cancel = true;
                if (_drafts.Values.Any(d => d.Unconfirmed) || _copying)
                    Prompt("尚有待核对的操作", Hint("关闭会丢弃未处理的草稿，不会撤回已经发出的操作。"),
                        ActionButton("继续核对", Dismiss), ActionButton("仍然关闭", FinishClose));
                else Guard(FinishClose);
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _groups.IsDropDownOpen || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
            e.Handled = true;
            if (IsPrompt) Dismiss(); else Close();
        };
        Reload(null);
    }

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.Button) DragMove();
    }

    private void Fit()
    {
        var work = DpiAwarenessController.GetLogicalWorkAreaRect(this, Owner) ?? SystemParameters.WorkArea;
        MinWidth = Math.Min(600, work.Width - 24);
        MinHeight = Math.Min(450, work.Height - 24);
        MaxWidth = work.Width - 24;
        MaxHeight = work.Height - 24;
        DpiAwarenessController.PlaceWithinWorkArea(this, work, Height);
    }

    private void ResizeLayout()
    {
        if (ActualWidth <= 0) return;
        var narrow = ActualWidth < 840;
        _railWidth.Width = new GridLength(narrow ? 0 : Math.Clamp(ActualWidth * .22, 210, 276));
        Grid.SetColumn(_rail, 0);
        Grid.SetColumnSpan(_rail, narrow ? 2 : 1);
        Grid.SetRowSpan(_rail, narrow ? 1 : 2);
        Grid.SetColumn(_main, narrow ? 0 : 1);
        Grid.SetColumnSpan(_main, narrow ? 2 : 1);
        _people.Orientation = narrow ? Orientation.Horizontal : Orientation.Vertical;
        _memberScroll.HorizontalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _memberScroll.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        DockPanel.SetDock(_railHeader, narrow ? Dock.Right : Dock.Top);
        _railHeader.VerticalAlignment = VerticalAlignment.Center;
        _railHeader.Margin = narrow ? new Thickness(4, 0, 4, 6) : new Thickness(4, 0, 4, 12);
        _memberCount.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        var listHeight = ActualHeight - 130;
        var compact = _people.Children.Count * 72 > listHeight;
        _landscape.Visibility = narrow || listHeight - _people.Children.Count * (compact ? 60 : 72) < _railWidth.Width.Value * .8
            ? Visibility.Collapsed : Visibility.Visible;
        _binding.MaxWidth = Math.Min(360, (ActualWidth - _railWidth.Width.Value) * .54);
        _groups.MaxWidth = Math.Max(150, _binding.MaxWidth - 90);
        foreach (var tab in _tabs.Children.OfType<Button>())
        {
            tab.Margin = new Thickness(0, 0, narrow ? 14 : 20, 0);
            tab.Padding = new Thickness(0, narrow || ActualHeight < 580 ? 5 : 9, 0, narrow || ActualHeight < 580 ? 6 : 10);
        }
        _prompt.MaxWidth = Math.Max(250, ActualWidth - 60);
        _prompt.MaxHeight = Math.Max(280, ActualHeight - 48);
        _railPanel.Margin = narrow ? new Thickness(10, 6, 10, 0) : new Thickness(12, 14, 12, 0);
        _identity.Margin = narrow ? new Thickness(14, 8, 14, 4) : new Thickness(22, 18, 22, 9);
        _footer.Padding = narrow ? new Thickness(10, 7, 10, 7) : new Thickness(20, 13, 20, 13);
        _scroll.Padding = narrow ? new Thickness(14, 10, 14, 8) : new Thickness(22, 18, 22, 10);
        // 为头像和一行检查状态留出空间，右侧固定全员检查入口。
        var stripWidth = Math.Max(150, ActualWidth - 112);
        var visibleMembers = Math.Clamp((int)(stripWidth / 150), 1, 5);
        foreach (var child in _people.Children.OfType<Button>())
        {
            child.Width = narrow ? Math.Floor(stripWidth / visibleMembers) - 4 : double.NaN;
            child.Padding = narrow ? new Thickness(7, 4, 7, 4) : compact ? new Thickness(10, 6, 8, 6) : new Thickness(10, 12, 8, 12);
        }
    }

    private void RenderRoster()
    {
        _people.Children.Clear();
        foreach (var member in _room.Members!)
        {
            var uid = member.Uid;
            bool selected = uid == _selected;
            var text = IsHolder(uid) ? "无需跟跑配置" : _checks.GetValueOrDefault(uid) ?? "未检查";
            var color = text == "已检查" ? "RoomSuccess" : text is "未检查" or "正在读取" or "无需跟跑配置" ? "Hint" : "RoomWarning";
            var item = Named(ActionButton(NameOf(uid), () => { if (uid != _selected) ChangeTarget(uid, _lastGroup.GetValueOrDefault(uid)); }), uid);
            item.Style = StyleFor("RoomSidebarAction");
            item.Margin = new Thickness(0, 0, 4, 7);
            if (selected) item.Loaded += (_, _) => item.BringIntoView();
            item.ToolTip = $"{NameOf(uid)} · UID {uid} · {text}";
            var row = new DockPanel();
            var avatar = new Grid { Width = 39, Height = 39, Margin = new Thickness(0, 0, 10, 0) };
            var tint = new[] { "#BC805F", "#508FAF", "#917ACA", "#4B9285" }[_room.Members.ToList().IndexOf(member) % 4];
            avatar.Children.Add(new System.Windows.Shapes.Ellipse { Fill = (Brush)new BrushConverter().ConvertFromString(tint)! });
            avatar.Children.Add(new TextBlock { Text = "✦", FontSize = 22, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
            row.Children.Add(avatar);
            var caption = new StackPanel();
            caption.Children.Add(new TextBlock { Text = NameOf(uid), FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var state = Hint(text);
            state.TextWrapping = TextWrapping.NoWrap;
            state.TextTrimming = TextTrimming.CharacterEllipsis;
            state.Foreground = ColorFor(color);
            caption.Children.Add(state);
            row.Children.Add(caption);
            item.Content = row;
            if (selected)
            {
                item.Background = new SolidColorBrush(Color.FromRgb(66, 56, 69));
                item.BorderBrush = new SolidColorBrush(Color.FromRgb(149, 122, 86));
                item.Foreground = ColorFor("Accent");
            }
            _people.Children.Add(item);
        }
        ResizeLayout();
    }

    private void ChangeTarget(string uid, string? group)
    {
        Guard(() =>
        {
            _selected = uid;
            _details.Clear();
            _page = "基础设置";
            Reload(group);
        });
    }

    internal void RefreshAfterChange()
    {
        if (_closed || !_current()) return;
        if (_pending != null || _saving || IsPrompt || HasChanges || _previewing) { _refreshPending = true; return; }
        _refreshPending = false;
        Reload(_snapshot?.Values.Group);
    }

    private async void Reload(string? group)
    {
        _pending?.Cancel();
        _snapshot = null;
        var uid = _selected;
        if (!_current())
        {
            _pending = null;
            _checks[uid] = "未读取";
            _status.Text = _memberStatus = "房间或执行端已变化，请重新打开设置。";
            Render();
            return;
        }
        _checks[uid] = "正在读取";
        _status.Text = _memberStatus = "正在读取目标执行端…";
        using var query = new CancellationTokenSource();
        _pending = query;
        Render();
        if (_readRules != null && _type != ControlRoomType.Purchase) _ = RefreshRulesAsync();
        if (_readShared != null && _type != ControlRoomType.Hoeing && !SharedChanged) _ = RefreshSharedAsync(query.Token);
        try
        {
            var result = await _read(new(_room.RoomCode, _type, uid, group), query.Token);
            if (_closed || query.IsCancellationRequested || _pending != query) return;
            if (!_current() || result.Uid != uid || result.RoomCode != _room.RoomCode || result.Values.RoomType != _type
                || group != null && result.Values.Group != group || result.Values.Group is { } actual && !result.Bindings.Contains(actual))
                throw new InvalidOperationException("房间或目标已变化，请重新打开");
            _snapshot = result;
            _lastGroup[uid] = result.Values.Group;
            _checks[uid] = CheckMember(result);
            _status.Text = _memberStatus = result.CanWrite || _type != ControlRoomType.Purchase && result.Values.GlobalRevision != null
                ? "暂无修改" : "只读 · 请核对连接和版本";
        }
        catch (Exception ex) when (!_closed && _pending == query && !query.IsCancellationRequested)
        {
            _status.Text = _memberStatus = ex is InvalidOperationException ? ex.Message : "读取失败，请检查执行端连接和配置";
            _checks[uid] = _status.Text.Contains("离线") ? "离线" : "未读取";
        }
        catch (Exception) when (_closed || query.IsCancellationRequested || _pending != query) { }
        finally { if (_pending == query) _pending = null; }
        if (!_closed && !query.IsCancellationRequested)
        {
            Render();
            if (_refreshPending) RefreshAfterChange();
        }
    }

    private IEnumerable<string> Pages()
    {
        IEnumerable<string> pages;
        if (_type == ControlRoomType.Purchase) pages = [RoomExecutionFields.PurchaseTask, "团购共享"];
        else
        {
            var fields = _snapshot == null ? null : FieldsFor(_snapshot);
            pages = RoomExecutionFields.Pages.Where(page => page == "基础设置" || (page != "联机同步" || IsHost)
                && (fields == null || fields.Any(i => i.Page == page && (!i.Host || IsHost))
                    || page == "组队与线路" && HasRouteSettings(_snapshot!)));
            if (_type == ControlRoomType.Pot) pages = pages.Append("世界与上限");
            if (IsEnvironment && !IsHolder(_selected) && _snapshot?.Values is { Group: null, Personal.Values.Count: > 0 })
                pages = pages.Append("本房个人设置");
            if (_type == ControlRoomType.ChuanSan) pages = pages.Append("传三设置");
            if (_readRules != null && _type != ControlRoomType.Hoeing && RoomExecutionRules.For(_type).Any())
                pages = pages.Append("房间统一");
        }
        if ((_type == ControlRoomType.Hoeing && _rules?.Values.Count > 0) || _snapshot?.Values is { Group: not null, Personal.Values.Count: > 0 })
            pages = pages.Append("旧设置");
        return pages;
    }

    private void Render(bool keepPosition = false)
    {
        if (_closed || _previewing) return;
        _content.Children.Clear();
        _name.ToolTip = _name.Text = NameOf(_selected);
        _uid.Text = "UID " + _selected;
        _role.Text = _type == ControlRoomType.Purchase ? (IsHolder(_selected) ? "占位小号" : "主号")
            : IsEnvironment && _snapshot?.Values.Group == null ? (_type == ControlRoomType.Pot ? "罐子" : "跟跑环境") : CurrentValue("角色") ?? "";
        _binding.Children.Clear();
        _updating = true;
        var groups = _snapshot?.Groups.Where(_snapshot.Bindings.Contains).Distinct().ToArray() ?? [];
        if (IsEnvironment && _type == ControlRoomType.Pot) groups = ["本房个人设置", .. groups];
        if (groups.Length > 1)
        {
            _binding.Children.Add(GroupLabel());
            _groups.ItemsSource = groups;
            _groups.ToolTip = _snapshot?.Values.Group ?? "请选择绑定配置组";
            _groups.SelectedItem = _snapshot?.Values.Group ?? (IsEnvironment ? "本房个人设置" : null);
            _binding.Children.Add(_groups);
        }
        else
        {
            var label = _snapshot == null ? "未读取" : IsEnvironment ? "本房个人设置" : _snapshot.Values.Group ?? "未绑定";
            if (!IsEnvironment) _binding.Children.Add(GroupLabel());
            _binding.Children.Add(new Border { Style = StyleFor("RoomCard"), Padding = new Thickness(12, 7, 12, 7), MaxWidth = 200,
                Child = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = label } });
        }
        TextBlock GroupLabel()
        {
            var label = Hint("绑定配置组  ");
            label.VerticalAlignment = VerticalAlignment.Center;
            return label;
        }
        _updating = false;
        var pages = Pages().ToArray();
        if (!pages.Contains(_page)) _page = pages[0];
        _tabs.Children.Clear();
        _tabs.IsEnabled = _people.IsEnabled = _groups.IsEnabled = !_previewing;
        foreach (var page in pages)
        {
            var button = ActionButton(page, () => Go(page));
            button.Style = (Style)Resources["TabButton"];
            button.Tag = _page == page ? "Selected" : null;
            button.ClearValue(MinHeightProperty);
            button.ClearValue(FontSizeProperty);
            _tabs.Children.Add(button);
        }
        RenderRoster();
        if (!keepPosition) _scroll.ScrollToTop();
        if (_page is "团购共享" or "世界与上限") RenderShared();
        else if (_page == "传三设置") RenderChuanSan();
        else if (_page == "房间统一") RenderRules("");
        else if (_page == "旧设置") RenderOldSettings();
        else if (_page == "本房个人设置") RenderEnvironment();
        else if (_snapshot is { } source) RenderSettings(source);
        else
        {
            var message = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            message.Children.Add(CardTitle(_type == ControlRoomType.Purchase ? "狗粮团购 · 独立任务" : "成员执行设置"));
            var notice = Hint(_memberStatus);
            notice.Margin = new Thickness(0, 10, 0, 4);
            if (_pending == null) notice.Foreground = ColorFor("RoomWarning");
            message.Children.Add(notice);
            if (_type == ControlRoomType.Purchase)
                message.Children.Add(Hint("读取成员绑定的「狗粮团购」后，可设置队伍、起始角色、路线和拾取参数。全房名单和等待时间在「团购共享」中设置。"));
            _content.Children.Add(Card(message));
        }
        UpdatePreviewButton();
    }

    private void Go(string page)
    {
        if (_page == page || _previewing) return;
        if (_page == "传三设置" && _readChuan != null) StageChuan();
        _page = page;
        Render();
    }

}
