using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MultiplayerHoeingAssistant.ViewModels;
using Item = MultiplayerHoeingAssistant.Views.RoomExecutionFields.Item;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private const string Position1 = "线路角色 1 · ";
    private const string Position2 = "线路角色 2 · ";
    private const string Variant = "线路变体 · ";
    private sealed record RouteRow(string Id, string Name, string First, string Second);

    private bool HasRouteSettings(RoomExecutionSnapshot source) => TaskOf(source) is { } task &&
        (source.Values.TaskOptions?.GetValueOrDefault("执行线路")?.Length > 0 || task.Values.Keys.Any(k =>
            k.StartsWith(Position1, StringComparison.Ordinal) || k.StartsWith(Variant, StringComparison.Ordinal)));

    private void RenderRoutes(RoomExecutionSnapshot source, RoomExecutionTask task)
    {
        var folders = source.Values.TaskOptions?.GetValueOrDefault("执行线路") ?? [];
        var ids = task.Values.Keys.Where(k => k.StartsWith(Position1, StringComparison.Ordinal))
            .Select(k => k[Position1.Length..]).Where(id => task.Values.ContainsKey(Position2 + id)).ToArray();
        var variants = task.Values.Keys.Where(k => k.StartsWith(Variant, StringComparison.Ordinal)).ToArray();
        if (ids.Length == 0 && variants.Length == 0 && folders.Length == 0) return;
        var panel = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var launch = ActionButton("配置线路", () => OpenRoutes(source, task, folders, ids, variants));
        DockPanel.SetDock(launch, Dock.Right);
        panel.Children.Add(launch);
        var title = new StackPanel();
        title.Children.Add(CardTitle("按线路切换角色与变体"));
        title.Children.Add(Hint($"{ids.Length} 条线路 · {variants.Length} 组变体 · 只修改当前成员"));
        panel.Children.Add(title);
        _content.Children.Add(Card(panel));
    }

    private void OpenRoutes(RoomExecutionSnapshot source, RoomExecutionTask task, string[] folders, string[] ids, string[] variants)
    {
        if (_snapshot != source || !_current()) return;
        var panel = new StackPanel();
        var options = source.Values.TaskOptions ?? [];
        var canEdit = source.CanWrite && source.Session != null && _save != null;
        var key = new DraftKey(source.Uid, source.InstanceId, source.Session ?? "", source.Values.Group, task.TaskId);
        string Value(string field) => _drafts.GetValueOrDefault(key)?.Changes.GetValueOrDefault(field) ?? task.Values[field];
        var selectedFolder = CurrentValue("执行线路");
        var rootNames = folders.Length > 0 ? folders : ids.Select(id => id.Split('/')[0]).Distinct().ToArray();
        var root = Named(new ComboBox { Style = _groups.Style, ItemContainerStyle = _groups.ItemContainerStyle,
            ItemsSource = rootNames, SelectedItem = rootNames.Contains(selectedFolder) ? selectedFolder : rootNames.FirstOrDefault(), Height = 36 }, "线路目录");
        var sub = Named(new ComboBox { Style = _groups.Style, ItemContainerStyle = _groups.ItemContainerStyle, Height = 36 }, "线路分组");
        var query = Named(new TextBox { Height = 36 }, "搜索线路");
        var list = Named(new ListBox { SelectionMode = SelectionMode.Multiple, Background = new SolidColorBrush(Color.FromRgb(27, 25, 48)),
            BorderBrush = ColorFor("Divider"), Foreground = Foreground, ItemTemplate = (DataTemplate)Resources["RouteRow"],
            Height = Math.Clamp(ActualHeight - 545, 80, 320) }, "线路列表");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetCanContentScroll(list, true);
        var variantPanel = new StackPanel();
        var feedback = Hint("");
        var count = Hint("");
        var apply = Button("应用到所选线路");
        apply.Style = (Style)FindResource("MemberDialogPrimaryButton");
        var role = Named(new TextBox { Height = 36, MaxLength = 128 }, "切换角色名称");
        var slot = Named(new ComboBox { Style = _groups.Style, ItemContainerStyle = _groups.ItemContainerStyle, Height = 36,
            ItemsSource = new[] { "1 号位", "2 号位" }, SelectedIndex = 0 }, "切换号位");
        var clear = Button("取消切换");
        var selectAll = ActionButton("全选筛选结果", list.SelectAll);
        var selectNone = ActionButton("取消全选", list.UnselectAll);
        var roleNames = ids.SelectMany(id => new[] { Value(Position1 + id), Value(Position2 + id) })
            .Append(CurrentValue("联机起始角色") ?? "").Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Order().ToArray();
        var known = Named(new ComboBox { Style = _groups.Style, ItemContainerStyle = _groups.ItemContainerStyle, Height = 36,
            ItemsSource = roleNames, ToolTip = "从此成员已设置的角色中选择" }, "已用角色");
        known.SelectionChanged += (_, _) => { if (known.SelectedItem is string name) role.Text = name; };
        var filters = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        void Column(Grid grid, FrameworkElement element, int position, string label, double width = 0)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
            var stack = new StackPanel { Margin = new Thickness(position == 0 ? 0 : 10, 0, 0, 0) };
            stack.Children.Add(new TextBlock { Text = label, Foreground = ColorFor("Hint"), FontSize = 13, Margin = new Thickness(0, 0, 0, 5) });
            stack.Children.Add(element);
            Grid.SetColumn(stack, position);
            grid.Children.Add(stack);
        }
        Column(filters, root, 0, "线路目录");
        Column(filters, sub, 1, "分组 / 变体");
        Column(filters, query, 2, "搜索线路");
        panel.Children.Add(filters);
        panel.Children.Add(variantPanel);
        var actions = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
        DockPanel.SetDock(selectNone, Dock.Right); DockPanel.SetDock(selectAll, Dock.Right);
        actions.Children.Add(selectNone); actions.Children.Add(selectAll); actions.Children.Add(count);
        panel.Children.Add(actions);
        var labels = new Grid { Margin = new Thickness(10, 0, 12, 5) };
        labels.ColumnDefinitions.Add(new()); labels.ColumnDefinitions.Add(new() { Width = new GridLength(100) }); labels.ColumnDefinitions.Add(new() { Width = new GridLength(100) });
        foreach (var title in new[] { "线路名称", "1 号位", "2 号位" })
        {
            var name = Hint(title);
            Grid.SetColumn(name, labels.Children.Count);
            labels.Children.Add(name);
        }
        panel.Children.Add(labels);
        panel.Children.Add(list);
        var roles = new Grid { Margin = new Thickness(0, 12, 0, 8) };
        Column(roles, slot, 0, "修改号位", 104);
        Column(roles, role, 1, "角色名称");
        if (roleNames.Length > 0) Column(roles, known, 2, "已用角色");
        panel.Children.Add(roles);
        var commands = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(apply, Dock.Right); DockPanel.SetDock(clear, Dock.Right);
        commands.Children.Add(apply); commands.Children.Add(clear); commands.Children.Add(feedback);
        panel.Children.Add(commands);
        string[] currentIds = [];
        void ShowRows()
        {
            var category = sub.SelectedIndex > 0 ? sub.SelectedItem as string : null;
            var term = query.Text.Trim();
            var folder = (string?)root.SelectedItem ?? "";
            var rows = currentIds.Where(id => (category == null || id.StartsWith(category + "/", StringComparison.Ordinal))
                && id.Contains(term, StringComparison.OrdinalIgnoreCase)).Select(id =>
            {
                var routeId = folder + "/" + id;
                var display = category == null ? id : id[(category.Length + 1)..];
                return new RouteRow(routeId, display.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? display[..^5] : display,
                    Value(Position1 + routeId) is { Length: > 0 } first ? first : "—", Value(Position2 + routeId) is { Length: > 0 } second ? second : "—");
            }).ToArray();
            list.ItemsSource = rows;
            selectAll.IsEnabled = rows.Length != 0;
            feedback.Text = rows.Length != 0 ? "点击多选，或全选筛选结果。" : currentIds.Length == 0 ? "此目录没有可编辑的线路。" : "没有匹配的线路。";
            UpdateSelection();
        }
        void UpdateSelection()
        {
            count.Text = $"{list.Items.Count} 条线路 · 已选 {list.SelectedItems.Count} 条";
            clear.IsEnabled = canEdit && list.SelectedItems.Count > 0;
            apply.IsEnabled = clear.IsEnabled && !string.IsNullOrWhiteSpace(role.Text);
            selectNone.IsEnabled = list.SelectedItems.Count > 0;
        }
        void SetRole(string name)
        {
            if (!canEdit || _snapshot != source || !_current()) return;
            var rows = list.SelectedItems.Cast<RouteRow>().ToArray();
            var prefix = slot.SelectedIndex == 0 ? Position1 : Position2;
            var changes = rows.Select(row => prefix + row.Id).Where(field => Value(field) != name).ToArray();
            if (changes.Length == 0) { feedback.Text = "所选线路已是该设置。"; return; }
            foreach (var field in changes)
                Track(source, new Item(field, field, "", _page, "线路偏好"), name);
            ShowRows();
            var selected = rows.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var row in list.Items.Cast<RouteRow>().Where(r => selected.Contains(r.Id))) list.SelectedItems.Add(row);
            feedback.Text = $"已调整 {changes.Length} 条 · {slot.SelectedItem} · 待保存";
        }
        void LoadFolder()
        {
            var folder = root.SelectedItem as string ?? "";
            currentIds = ids.Where(id => id.StartsWith(folder + "/", StringComparison.Ordinal)).Select(id => id[(folder.Length + 1)..]).ToArray();
            var subfolders = currentIds.Where(id => id.Contains('/')).Select(id => id[..id.LastIndexOf('/')]).Distinct().Order().ToArray();
            sub.ItemsSource = new[] { "全部线路" }.Concat(subfolders).ToArray();
            sub.SelectedIndex = 0;
            sub.IsEnabled = subfolders.Length > 0;
            variantPanel.Children.Clear();
            var folderName = folder[(folder.LastIndexOf('/') + 1)..];
            var parents = subfolders.Select(path => (folderName + "/" + path).Split('/'))
                .Where(parts => parts[^1] is "A变体" or "B变体" or "C变体" or "D变体")
                .Select(parts => Variant + parts[^2]).ToHashSet(StringComparer.Ordinal);
            foreach (var field in variants.Where(k => parents.Contains(k) && options.ContainsKey(k)))
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                var variant = Named(new ComboBox { Style = _groups.Style, ItemContainerStyle = _groups.ItemContainerStyle,
                    ItemsSource = options[field], SelectedItem = Value(field), Width = 160, IsEnabled = canEdit }, field);
                variant.SelectionChanged += (_, _) =>
                {
                    if (_snapshot != source || variant.SelectedItem is not string choice) return;
                    Track(source, new Item(field, field, "", _page, "线路偏好"), choice);
                };
                DockPanel.SetDock(variant, Dock.Right);
                row.Children.Add(variant);
                row.Children.Add(Hint(field[Variant.Length..] + " · 整组变体偏好，跟随默认时沿用 BGI 设置。"));
                variantPanel.Children.Add(row);
            }
            ShowRows();
        }
        root.SelectionChanged += (_, _) => LoadFolder();
        sub.SelectionChanged += (_, _) => ShowRows();
        query.TextChanged += (_, _) => ShowRows();
        list.SelectionChanged += (_, _) => UpdateSelection();
        role.TextChanged += (_, _) => UpdateSelection();
        apply.Click += (_, _) => SetRole(role.Text.Trim());
        clear.Click += (_, _) => SetRole("");
        LoadFolder();
        Prompt("线路角色与变体 · " + NameOf(source.Uid), panel, ActionButton("完成", Dismiss));
        _prompt.Width = 780;
        _promptTitle.Foreground = ColorFor("Accent");
    }
}
