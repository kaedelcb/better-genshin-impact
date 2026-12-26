using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Helpers;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow : Window
{
    private sealed record Member(string Uid, string Label);
    private readonly ComboBox _members = new() { DisplayMemberPath = nameof(Member.Label), MinWidth = 160, MaxWidth = 340 };
    private readonly ComboBox _groups = new() { MinWidth = 145, MaxWidth = 260 };
    private readonly ListBox _categories = new();
    private readonly StackPanel _content = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _search = new();
    private readonly ScrollViewer _scroll;
    private OwnedAssistantRoom _room;
    private readonly string _type;
    private readonly Func<RoomExecutionQuery, CancellationToken, Task<RoomExecutionSnapshot>> _read;
    private readonly Func<bool> _current;
    private CancellationTokenSource? _pending;
    private RoomExecutionSnapshot? _snapshot;
    private bool _updating;
    private bool _closed;
    private readonly string _self;
    private readonly Func<Window, Task<RoomOrchestrationEditorWindow>>? _openActions;
    private RoomOrchestrationEditorWindow? _actionsEditor;
    private FrameworkElement? _actionsPage;
    private int _editorRequest;

    private async Task RenderActionsAsync()
    {
        if (_actionsPage != null) { _content.Children.Add(_actionsPage); return; }
        if (_openActions == null || !_current()) return;
        var id = ++_editorRequest;
        _status.Text = "正在读取本房执行端任务编排…";
        try
        {
            var editor = await _openActions(this);
            if (_closed || id != _editorRequest || !_current() || _categories.SelectedItem as string != "执行端编排") { editor.Close(); return; }
            _actionsEditor = editor;
            _actionsPage = editor.AttachToExecutionWindow(this, saved =>
            {
                _actionsEditor = null;
                _actionsPage = null;
                editor.Close();
                _categories.SelectedItem = "成员检查";
                Reload(null);
                _status.Text = saved ? "执行端编排已保存" : "未保存编排草稿";
            });
            _actionsPage.Height = Math.Max(400, ActualHeight - 175);
            _content.Children.Add(_actionsPage);
        }
        catch (Exception ex) { if (!_closed && id == _editorRequest) _status.Text = ex.Message; }
    }

    internal RoomExecutionSettingsWindow(Window owner, AssistantRoomProfile profile, OwnedAssistantRoom room, string type, string self,
        Func<RoomExecutionQuery, CancellationToken, Task<RoomExecutionSnapshot>> read, Func<bool> current,
        Func<RoomExecutionChange, Task<RoomExecutionResult>>? save = null,
        Func<CancellationToken, Task<RoomExecutionRules?>>? readRules = null, Func<RoomExecutionRuleEdit, Task<RoomExecutionRuleReply>>? saveRules = null,
        Func<PotRoomSettings?, PurchaseRoomSettings?, Task<OwnedAssistantRoom>>? saveShared = null,
        Func<CancellationToken, Task<OwnedAssistantRoom>>? readShared = null,
        Func<Window, Task<RoomOrchestrationEditorWindow>>? openActions = null)
    {
        Owner = owner;
        _openActions = openActions;
        _self = self;
        _save = save;
        _readRules = readRules;
        _saveRules = saveRules;
        _saveShared = saveShared;
        _readShared = readShared;
        _room = room;
        _type = type;
        _read = read;
        _current = current;
        Title = "房间执行设置 · " + profile.Name;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = owner.Background;
        Foreground = owner.Foreground;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        Width = 790;
        Height = 620;
        MinWidth = 480;
        MinHeight = 350;
        DpiAwarenessController.Initialize(this);
        Loaded += (_, _) => Fit();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Fit);
        Closed += (_, _) => { _closed = true; _pending?.Cancel(); _actionsEditor?.Close(); };
        Closing += (_, e) => { if (_actionsEditor?.IsSubmitting == true) { e.Cancel = true; _status.Text = "正在核对任务编排保存结果"; } };
        Closing += (_, e) => { if (!_closing && (HasChanges || _saving)) { e.Cancel = true; PreviewChanges(true); } };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };

        var root = new DockPanel { Margin = new Thickness(16) };
        Content = root;
        var header = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var kind = type == ControlRoomType.ChuanSan ? "传三" : type == ControlRoomType.Pot ? "罐子" : type == ControlRoomType.Purchase ? "狗粮团购" : "联机锄地";
        header.Children.Add(Text($"{kind} · {room.RoomCode}", "RoomSectionHeading"));
        _members.Style = owner.TryFindResource("GoldComboBox") as Style;
        _groups.Style = _members.Style;
        _members.Margin = _groups.Margin = new Thickness(10, 0, 0, 4);
        header.Children.Add(_members);
        header.Children.Add(_groups);
        _groups.Visibility = Visibility.Collapsed;
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var close = Button("关闭");
        close.Click += (_, _) => Close();
        var refresh = Button("重新读取");
        refresh.Click += (_, _) => Reload(_groups.SelectedItem as string);
        _preview = Button("预览修改");
        _preview.Visibility = Visibility.Collapsed;
        _preview.Click += (_, _) => PreviewChanges(false);
        _undoButton = Button("预览撤回上次修改");
        _undoButton.Visibility = Visibility.Collapsed;
        _undoButton.Click += (_, _) => PreviewUndo();
        foreach (var button in new[] { close, refresh, _preview, _undoButton }) { DockPanel.SetDock(button, Dock.Right); footer.Children.Add(button); }
        _status.Style = StyleFor("RoomHelperText");
        footer.Children.Add(_status);
        var sidebar = new DockPanel { Width = 148, Margin = new Thickness(0, 0, 12, 0) };
        DockPanel.SetDock(sidebar, Dock.Left);
        root.Children.Add(sidebar);
        var label = new Label { Content = "搜索设置", Target = _search, Style = StyleFor("RoomFormLabel") };
        DockPanel.SetDock(label, Dock.Top);
        sidebar.Children.Add(label);
        _search.Style = owner.TryFindResource(typeof(TextBox)) as Style;
        DockPanel.SetDock(_search, Dock.Top);
        sidebar.Children.Add(_search);
        _categories.Background = (System.Windows.Media.Brush)owner.FindResource("RoomRail");
        _categories.Foreground = Foreground;
        _categories.BorderThickness = new Thickness(0);
        _categories.Margin = new Thickness(0, 10, 0, 0);
        _categories.ItemsSource = type == ControlRoomType.Pot ? new[] { "成员检查", "世界与上限", "BGI 设置", "策略资源" }
            : new[] { "成员检查", type == ControlRoomType.Purchase ? "团购共享" : "组队与轮换", "任务绑定", "独立任务", "配置组", "BGI 设置", "策略资源" };
        if (_type == ControlRoomType.ChuanSan)
            _categories.ItemsSource = _categories.ItemsSource.Cast<string>().Select(c => c == "组队与轮换" ? "传三设置" : c).ToArray();
        if (_type != ControlRoomType.Purchase)
        {
            _categories.ItemsSource = _categories.ItemsSource.Cast<string>().Append("本轮执行").ToArray();
            if (_readRules != null) _categories.ItemsSource = _categories.ItemsSource.Cast<string>()
                .Prepend(_type == ControlRoomType.Hoeing ? "房主同步" : "房间统一").ToArray();
        }
        if (_save != null)
        {
            var categories = _categories.ItemsSource.Cast<string>();
            if (type == ControlRoomType.Pot) categories = categories.Append("本房个人设置");
            _categories.ItemsSource = categories.Append("批量配置").ToArray();
        }
        if (_openActions != null) _categories.ItemsSource = _categories.ItemsSource.Cast<string>().Append("执行端编排").ToArray();
        sidebar.Children.Add(_categories);
        _scroll = new ScrollViewer { Content = _content, Style = StyleFor("RoomEditorSectionScroll"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(_scroll);
        _members.ItemsSource = room.Members!.Select(m => new Member(m.Uid, $"{room.GameNicknames?.GetValueOrDefault(m.Uid) ?? m.Name} · {m.Uid}")).ToArray();
        _categories.SelectedItem = "成员检查";
        _members.SelectedItem = _members.Items.Cast<Member>().FirstOrDefault(m => m.Uid == self);
        _categories.SelectionChanged += (_, _) => Render();
        _search.TextChanged += (_, _) => Render();
        _members.SelectionChanged += (_, _) => Reload(null);
        _groups.SelectionChanged += (_, _) => { if (!_updating && _groups.SelectedItem is string group) Reload(group); };
        Reload(null);
    }

    private void Fit()
    {
        var work = DpiAwarenessController.GetLogicalWorkAreaRect(this, Owner) ?? SystemParameters.WorkArea;
        MinWidth = Math.Min(480, work.Width - 24);
        MinHeight = Math.Min(350, work.Height - 24);
        MaxWidth = work.Width - 24;
        MaxHeight = work.Height - 24;
        DpiAwarenessController.PlaceWithinWorkArea(this, work, Height);
    }

    private Style StyleFor(string key) => (Style)Owner.FindResource(key);
    private TextBlock Text(string text, string style) => new() { Text = text, Style = StyleFor(style), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private Button Button(string text) => new() { Content = text, Style = StyleFor("RoomAction"), Margin = new Thickness(8, 0, 0, 0) };

    private bool _refreshPending;

    internal void RefreshAfterChange()
    {
        if (_closed || !_current()) return;
        if (_saving || _pending != null) { _refreshPending = true; return; }
        _refreshPending = false;
        if (HasChanges || _previewing)
        {
            _status.Text = "目标配置有变化，草稿已保留。请重新读取核对。";
            return;
        }
        Reload(_groups.SelectedItem as string);
    }

    private async void Reload(string? group)
    {
        _pending?.Cancel();
        _snapshot = null;
        if (group == null) { _groups.ItemsSource = null; _groups.Visibility = Visibility.Collapsed; }
        if (_members.SelectedItem is not Member member) { _status.Text = "请选择成员"; Render(); return; }
        using var query = new CancellationTokenSource();
        _pending = query;
        _status.Text = "正在读取目标执行端…";
        Render();
        if (_readRules != null) _ = RefreshRulesAsync();
        if (_readShared != null && _type is ControlRoomType.Pot or ControlRoomType.Purchase or ControlRoomType.ChuanSan && !SharedChanged)
            _ = RefreshSharedAsync(query.Token);
        try
        {
            var result = await _read(new(_room.RoomCode, _type, member.Uid, group), query.Token);
            if (_closed || query.IsCancellationRequested || _pending != query) return;
            if (!_current() || result.Uid != member.Uid || result.RoomCode != _room.RoomCode || result.Values.RoomType != _type)
                throw new InvalidOperationException("房间或目标已变化，请重新打开");
            _updating = true;
            try
            {
                _groups.ItemsSource = result.Groups;
                _groups.SelectedItem = result.Values.Group;
                _groups.Visibility = result.Groups.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            finally { _updating = false; }
            _snapshot = result;
            if (_save != null && _type != ControlRoomType.Pot)
            {
                var categories = _categories.ItemsSource.Cast<string>().ToList();
                var needsPersonal = result.Values.Personal is { } profile && (result.Values.Group == null || profile.Values.Count > 0);
                if (categories.Contains("本房个人设置") != needsPersonal)
                {
                    var selected = _categories.SelectedItem;
                    if (needsPersonal) categories.Insert(categories.IndexOf("批量配置"), "本房个人设置");
                    else categories.Remove("本房个人设置");
                    _categories.ItemsSource = categories;
                    _categories.SelectedItem = categories.Contains(selected as string ?? "") ? selected : "独立任务";
                }
            }
            var access = result.CanWrite ? "可编辑" : result.Values.GlobalRevision != null ? "可编辑全局设置" : "只读";
            _status.Text = $"{DateTime.Now:HH:mm:ss} 读取 · {access} · {(result.Values.Running == null ? "未确认本轮" : "已读取本轮值")}";
        }
        catch (Exception ex) when (!_closed && _pending == query && !query.IsCancellationRequested)
        {
            _status.Text = ex is InvalidOperationException ? ex.Message : "读取失败，请检查执行端连接和配置";
        }
        catch (Exception) when (_closed || query.IsCancellationRequested || _pending != query) { }
        finally { if (_pending == query) _pending = null; }
        if (!_closed && !query.IsCancellationRequested)
        {
            Render();
            if (_refreshPending) RefreshAfterChange();
        }
    }

    private void Render()
    {
        _previewing = false;
        _content.Children.Clear();
        _scroll.ScrollToTop();
        var category = _categories.SelectedItem as string;
        _editorRequest++;
        if (category == "执行端编排")
        {
            if (_members.SelectedItem is Member target && target.Uid == _self) _ = RenderActionsAsync();
            else _content.Children.Add(Text("此页使用当前连接的执行端档案，请先在顶部选择该执行端本人。", "RoomHelperText"));
            return;
        }
        var filter = _search.Text.Trim();
        var snapshot = _snapshot;
        var values = snapshot?.Values;
        void Row(string section, string name, string? value, string? field = null, string? taskId = null)
        {
            if (filter.Length == 0 ? section != category : !(section + name + value).Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            var title = Text(name, "RoomHelperText");
            var data = Text(string.IsNullOrEmpty(value) ? "留空" : value, "RoomHelperText");
            data.Foreground = Foreground;
            FrameworkElement editor = field != null && snapshot != null && (snapshot.CanWrite || section == "BGI 设置" && values?.GlobalRevision != null) && _save != null
                ? CreateEditor(snapshot, taskId, field, value ?? "", data, section == "本房个人设置", section == "BGI 设置") : data;
            Grid.SetColumn(editor, 1);
            row.Children.Add(title);
            row.Children.Add(editor);
            _content.Children.Add(new Border { Style = StyleFor("RoomCard"), Child = row, Margin = new Thickness(0, 0, 0, 6) });
        }
        if (category == "批量配置") { RenderBatch(); return; }
        if (category == "传三设置" && filter.Length == 0) { RenderChuanSan(); return; }
        if (_room.ChuanSanSettings is { } plan)
        {
            Row("传三设置", "固定路线", "传奇（4人）");
            Row("传三设置", "固定人数", plan.PartySize + " 人");
            Row("传三设置", "每组小号", plan.HoldersPerGroup.ToString());
            Row("传三设置", "小号世界数", plan.HolderWorlds.ToString());
            Row("传三设置", "小号跟跑", plan.HoldersFollow ? "开启" : "仅组队");
            Row("传三设置", "优先打主号世界", plan.MainWorlds ? "开启" : "关闭");
            Row("传三设置", "提前准备下一组小号", plan.PrepareNext ? "开启" : "关闭");
            Row("传三设置", "全部经验停止", plan.StopOnAllExp ? "开启" : "关闭");
        }
        if (_saveShared != null && filter.Length == 0 && category is "团购共享" or "世界与上限")
        {
            RenderShared();
            return;
        }
        if (_type == ControlRoomType.Hoeing && category == "房主同步" && filter.Length == 0)
        {
            var tasks = values?.Tasks.Where(t => t.Enabled).ToArray();
            if (tasks is [var host] && host.Values.GetValueOrDefault("角色") == "房主")
            {
                _content.Children.Add(Text("直接修改房主的 BGI 任务和配置组，开跑时按原流程同步。", "RoomHelperText"));
                foreach (var field in RoomExecutionRules.For(_type))
                {
                    if (field.Key is "fightExtraWaitSeconds" or "rejoinMaxWaitSeconds" || _rules?.Values.ContainsKey(field.Key) == true) continue;
                    if (host.Values.TryGetValue(field.Label, out var taskValue))
                        Row("房主同步", field.Label, taskValue, field.Label, host.TaskId);
                    else if (values!.GroupValues.TryGetValue(field.Label, out var groupValue))
                        Row("房主同步", field.Label, groupValue, field.Label);
                }
            }
            else _content.Children.Add(Text("请在顶部选择房主及其执行组。", "RoomHelperText"));
        }
        if (_readRules != null && _type != ControlRoomType.Purchase && (category is "房间统一" or "房主同步" || filter.Length > 0))
            RenderRules(filter);
        if (category == "成员检查" && filter.Length == 0) RenderChecks();
        foreach (var m in _room.Members!)
        {
            var role = _room.PotSettings?.HolderUids.Contains(m.Uid) == true ? "仅提供世界" : _room.PurchaseSettings?.HolderUids.Contains(m.Uid) == true ? "占位小号" : _type == ControlRoomType.Hoeing ? "成员" : "主号";
            if (IsChuanHolder(m.Uid)) role = _room.ChuanSanSettings!.HoldersFollow ? "跟跑环境" : "仅提供世界";
            var result = IsHolder(m.Uid) ? "无需跟跑配置" : snapshot?.Uid == m.Uid ? CheckMember(snapshot) : _checks.GetValueOrDefault(m.Uid) ?? "未核对";
            Row("成员检查", m.Name + " · " + m.Uid, role + " · " + result);
        }
        if (_room.PotSettings is { } pot)
        {
            Row("世界与上限", "采集主号世界", pot.MainWorlds ? "是" : "否");
            Row("世界与上限", "采集小号世界", pot.HolderWorlds ? "是" : "否");
            Row("世界与上限", "每位主号上限", pot.Limit + " 个世界");
            Row("世界与上限", "固定线路", "至冬-盗罐者");
        }
        if (_room.PurchaseSettings is { } purchase)
        {
            Row("团购共享", "主号未上线顺延", purchase.MainOnlineWaitSeconds + " 秒");
            Row("团购共享", "主号最终上线", purchase.FinalOnlineWaitSeconds + " 秒");
            Row("团购共享", "小号准备上线", purchase.HolderPreparationWaitSeconds + " 秒");
            Row("团购共享", "集合阶段小号恢复", purchase.GatheringRecoveryWaitSeconds + " 秒");
            Row("团购共享", "短线调试", purchase.ShortRouteMode is null ? "未确认" : purchase.ShortRouteMode == true ? "开启" : "关闭");
        }
        if (_type == ControlRoomType.Hoeing)
        {
            Row("组队与轮换", "登记成员", _room.Members!.Count + " 人");
            Row("组队与轮换", "传送同步", "按实际同步点和服务端指令等待");
            Row("组队与轮换", "落后追赶", "固定启用 · 在房间统一中设置追赶段数");
        }
        if (_type != ControlRoomType.Purchase)
        {
            if (values?.Running is { } running)
                foreach (var (key, value) in running) Row("本轮执行", key, value);
            else Row("本轮执行", "执行值", "尚未确认当前成员在此房间的运行设置");
            if (_rules != null) Row("本轮执行", "已保存房间版本", _rules.Revision);
        }
        if (values != null && snapshot != null)
        {
            Row("任务绑定", "已绑定配置组", snapshot.Bindings.Length == 0 ? "未绑定配置组" : string.Join("、", snapshot.Bindings));
            Row("任务绑定", "当前查看", values.Group ?? "请选择顶部配置组");
            if (category == "任务绑定" && filter.Length == 0 && _type != ControlRoomType.Pot && !IsChuanHolder(snapshot.Uid))
            {
                if (snapshot.Bindings.Length == 0) RenderBinding(snapshot);
                RenderSetup(snapshot);
            }
            foreach (var task in values.Tasks)
            {
                var title = $"第 {task.Index} 项 · {task.Name}";
                Row("任务绑定", title, task.Enabled ? "已启用" : "未启用");
                if (_type == ControlRoomType.Hoeing)
                {
                    Row("组队与轮换", title + " · 角色", task.Values.GetValueOrDefault("角色"));
                    Row("组队与轮换", title + " · 加入方式", task.Values.GetValueOrDefault("加入方式"));
                    Row("组队与轮换", title + " · 目标房主", task.Values.GetValueOrDefault("指定房主名称"));
                }
                foreach (var (key, value) in task.Values)
                {
                    var waitOnly = key is "战斗额外等待（秒）" or "重新加入或复苏额外等待（秒）";
                    Row("独立任务", title + "\n" + key + (waitOnly ? " · 仅房间统一设置启用额外计时" : ""), value, key, task.TaskId);
                }
            }
            foreach (var (key, value) in values.GroupValues) Row("配置组", key, value, key);
            if (values.Personal is { } personal)
            {
                if (category == "本房个人设置" && filter.Length == 0)
                    _content.Children.Add(Text(values.Group == null ? "此成员没有绑定组，以下设置只用于本房。" : "以下旧设置优先于 BGI 原配置。解除后直接使用原配置。", "RoomHelperText"));
                foreach (var (key, value) in personal.Values) Row("本房个人设置", key, value ?? "继承", key);
            }
            if (category == "BGI 设置" && filter.Length == 0 && values.GlobalOptions != null)
                _content.Children.Add(Text("BGI 全局默认 · 修改会影响该执行端其他房间及单机任务。", "RoomHelperText"));
            foreach (var (key, value) in values.Defaults) Row("BGI 设置", key, value, key);
            if (_type != ControlRoomType.Purchase) Row("策略资源", "固定联机策略", values.FixedStrategyAvailable ? "已找到" : "未找到");
            foreach (var strategy in values.Strategies) Row("策略资源", "战斗策略", strategy);
        }
        if (_content.Children.Count == 0)
            _content.Children.Add(Text(filter.Length > 0 ? "没有匹配的已读取设置" : values == null ? _status.Text : "暂无相关设置，请核对配置组和任务", "RoomHelperText"));
    }
}
