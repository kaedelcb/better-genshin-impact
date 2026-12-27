using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.ViewModels;
using Item = MultiplayerHoeingAssistant.Views.RoomExecutionFields.Item;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private Item[] FieldsFor(RoomExecutionSnapshot source)
    {
        var values = source.Values;
        var task = TaskOf(source);
        bool personal = values.Group == null && values.Personal != null;
        var items = _type == ControlRoomType.Purchase ? RoomExecutionFields.Purchase : RoomExecutionFields.All;
        return items.Where(i => i.Global ? values.Defaults.ContainsKey(i.Key) : personal ? values.Personal!.Values.ContainsKey(i.Key)
            : task != null && (i.Group ? values.GroupValues.ContainsKey(i.Key) : task.Values.ContainsKey(i.Key))).ToArray();
    }

    private DraftKey KeyFor(RoomExecutionSnapshot source, Item item)
    {
        var values = source.Values;
        var personal = !item.Global && values.Group == null ? values.Personal?.Registration : null;
        return new(source.Uid, source.InstanceId, source.Session ?? "", values.Group,
            item.Global || item.Group || personal != null ? null : TaskOf(source)?.TaskId, personal, item.Global);
    }

    private static string? SavedValue(RoomExecutionSnapshot source, Item item)
    {
        var v = source.Values;
        if (item.Global) return v.Defaults.GetValueOrDefault(item.Key);
        if (v.Group == null) return v.Personal?.Values.GetValueOrDefault(item.Key);
        if (item.Group) return v.GroupValues.GetValueOrDefault(item.Key);
        return v.Tasks.FirstOrDefault(t => t.Enabled)?.Values.GetValueOrDefault(item.Key);
    }

    private string? CurrentValue(string field)
    {
        if (_snapshot is not { } source) return null;
        var item = FieldsFor(source).FirstOrDefault(i => i.Key == field);
        if (item == null) return null;
        var key = KeyFor(source, item);
        return _drafts.GetValueOrDefault(key)?.Changes.GetValueOrDefault(field) ?? SavedValue(source, item);
    }

    private static string Display(string field, string? value)
    {
        if (field == "结束比例" && decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio))
            return (ratio * 100).ToString("0.##", CultureInfo.InvariantCulture);
        if (field == "战斗盾奶位" && string.IsNullOrEmpty(value)) return "不指定";
        if (field == "传送") return value == "公版" ? "公版传送" : "茶包版快速拖动";
        return value ?? "继承";
    }

    private void Track(RoomExecutionSnapshot source, Item item, string value)
    {
        var key = KeyFor(source, item);
        if (!_drafts.TryGetValue(key, out var draft)) _drafts[key] = draft = new(source, []);
        if ((SavedValue(source, item) ?? "继承") == value) draft.Changes.Remove(item.Key);
        else draft.Changes[item.Key] = value;
        if (draft.Changes.Count == 0) _drafts.Remove(key);
        UpdatePreviewButton();
    }

    private static string[] Options(RoomExecutionSnapshot source, Item item)
    {
        var values = source.Values;
        var options = item.Global ? values.GlobalOptions : values.Group == null ? values.Personal?.Options : item.Group ? values.GroupOptions : values.TaskOptions;
        return options?.GetValueOrDefault(item.Key) ?? [];
    }

    private bool CanEdit(RoomExecutionSnapshot source, Item item) => _save != null && source.Session != null
        && (item.Global ? source.Values.GlobalRevision != null : source.CanWrite && (source.Values.Group == null || TaskOf(source) != null));

    private void RenderEnvironment()
    {
        if (_snapshot is not { Values: { Group: null, Personal: { } personal } } source || IsHolder(source.Uid))
        {
            _content.Children.Add(Hint("当前成员无需跟跑配置。"));
            return;
        }
        _content.Children.Add(Hint("本房个人设置 · 不修改其他房间。下方可恢复继承，未设置时沿用 BGI 原配置。"));
        var current = personal.Values.ToDictionary(x => x.Key, x => x.Value ?? "继承");
        foreach (var item in FieldsFor(source).Where(i => !i.Global))
            current[item.Key] = _drafts.GetValueOrDefault(KeyFor(source, item))?.Changes.GetValueOrDefault(item.Key) ?? current[item.Key];
        foreach (var (name, value) in personal.Values)
        {
            var item = RoomExecutionFields.All.FirstOrDefault(i => i.Key == name)
                ?? new Item(name, name, name == "单人队伍" ? "单人采集时使用的队伍。" : "仅在对应角色或模式下使用。", _page, "本房个人设置");
            var key = KeyFor(source, item);
            var text = _drafts.GetValueOrDefault(key)?.Changes.GetValueOrDefault(name) ?? value ?? "继承";
            current[name] = text;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var restore = ActionButton("恢复继承", () => { Track(source, item, "继承"); Render(true); });
            restore.VerticalAlignment = VerticalAlignment.Top;
            restore.IsEnabled = text != "继承" && CanEdit(source, item);
            DockPanel.SetDock(restore, Dock.Right);
            row.Children.Add(restore);
            var field = MakeField(source, item, current, []);
            field.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) =>
                restore.IsEnabled = CanEdit(source, item) && (_drafts.GetValueOrDefault(key)?.Changes.GetValueOrDefault(name) ?? value ?? "继承") != "继承"));
            row.Children.Add(field);
            _content.Children.Add(Card(row));
        }
    }

    private void RenderSettings(RoomExecutionSnapshot source)
    {
        var values = source.Values;
        var fields = FieldsFor(source);
        var current = fields.ToDictionary(i => i.Key, i => _drafts.GetValueOrDefault(KeyFor(source, i))?.Changes.GetValueOrDefault(i.Key) ?? SavedValue(source, i) ?? "继承");
        if (_page == RoomExecutionFields.PurchaseTask)
        {
            var intro = Hint((values.Group == null ? "独立任务 · 请选择包含「狗粮团购」的绑定配置组。"
                : "独立任务 · 保存到当前成员绑定的配置组，下次执行生效。") +
                ((_purchaseDraft ?? _room.PurchaseSettings)?.ShortRouteMode == true ? " 短线调试已开启，额外路线将跳过。" : ""));
            intro.Margin = new Thickness(0, 0, 0, 12);
            _content.Children.Add(intro);
            if (TaskOf(source) != null && fields.Length != RoomExecutionFields.Purchase.Length)
            {
                var missing = RoomExecutionFields.Purchase.Except(fields).Select(i => i.Label);
                _content.Children.Add(Hint("执行端未返回以下参数，请核对 BGI 版本并重新读取。" + string.Join("、", missing)));
            }
        }
        foreach (var (message, page) in Issues(source, current))
        {
            if (_page is not ("基础设置" or RoomExecutionFields.PurchaseTask) && page != null && page != _page) continue;
            var note = new DockPanel();
            if (page == "传送与识别" && values.GlobalRevision != null && _save != null)
            {
                var fix = ActionButton("切换为快速拖动", () => { Track(source, fields.First(i => i.Key == "传送"), "快速拖动"); _page = page; Render(); });
                DockPanel.SetDock(fix, Dock.Right);
                note.Children.Add(fix);
            }
            else if (page != null && page != _page && Pages().Contains(page))
            {
                var jump = ActionButton("去设置", () => Go(page));
                DockPanel.SetDock(jump, Dock.Right);
                note.Children.Add(jump);
            }
            var label = Hint(message);
            label.Foreground = ColorFor("RoomWarning");
            note.Children.Add(label);
            _content.Children.Add(new Border { Style = StyleFor("RoomCard"), Background = new SolidColorBrush(Color.FromRgb(48, 43, 66)), Margin = new Thickness(0, 0, 0, 12), Child = note });
        }
        if (IsEnvironment && values.Group == null && !IsHolder(source.Uid) && _page == "基础设置")
        {
            if (values.Personal?.Values.Count > 0)
                _content.Children.Add(Hint("使用本房个人设置，未设置的参数沿用 BGI 原配置。可在「本房个人设置」逐项恢复继承。"));
            else _content.Children.Add(Hint("未读取到本房个人设置，请核对房间登记和执行端版本。"));
        }
        if (_page == "基础设置" && TaskOf(source)?.NewTask == true)
            _content.Children.Add(Hint("首次配置 · 已按房间登记和目标 BGI 默认值预填。确认后点击保存设置。"));
        if (_type == ControlRoomType.Pot && values.Group != null)
            _content.Children.Add(Hint("此处修改绑定的原锄地组。罐子派工沿用本房个人设置，不使用此组。"));
        if (_page is "服务器" or "传送与识别")
            _content.Children.Add(Hint("BGI 全局设置也会影响此执行端的其他房间和单机任务，保存前会单独确认。"));
        if (_page == "组队与线路" && TaskOf(source) is { } routeTask) RenderRoutes(source, routeTask);
        if (_page == "战斗设置" && current.ContainsKey("组级战斗"))
        {
            fields = fields.Select(i => i.Key is "地图追踪配置" or "组级战斗" ? i with { Page = _page, Card = "战斗策略" } : i).ToArray();
            fields = fields.OrderBy(i => i.Key is "地图追踪配置" or "组级战斗" ? 0 : 1).ToArray();
        }
        var shown = fields.Where(i => i.Page == _page && (!i.Host || IsHost) && VisibleField(i.Key, current)).ToArray();
        foreach (var card in shown.GroupBy(i => i.Card))
        {
            var body = new StackPanel();
            var title = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
            if (_type != ControlRoomType.Purchase)
            {
                var scope = Hint(card.First().Global ? "此执行端全局" : IsEnvironment && values.Group == null ? "本房个人设置"
                    : card.Key == "任务服务器" ? "当前任务" : card.First().Host ? "房主设置 · 同步全队"
                    : card.Key == "配置组开关" ? "当前绑定组" : "仅当前成员");
                DockPanel.SetDock(scope, Dock.Right);
                title.Children.Add(scope);
            }
            title.Children.Add(CardTitle(card.Key));
            body.Children.Add(title);
            if (_type == ControlRoomType.Purchase)
            {
                title.Margin = new Thickness(0, 0, 0, 9);
                var grid = new UniformGrid { Columns = card.Count(), Margin = new Thickness(-10, 0, -10, 0) };
                grid.SizeChanged += (_, args) => grid.Columns = args.NewSize.Width < 210 * grid.Children.Count ? 1 : grid.Children.Count;
                foreach (var item in card)
                {
                    var field = MakeField(source, item, current, []);
                    field.Margin = new Thickness(10, 0, 10, 10);
                    grid.Children.Add(field);
                }
                body.Children.Add(grid);
            }
            else AddRows(body, card.Where(i => i.Feature == null), shown, source, current);
            if (card.Key == "角色专属设置") body.Children.Add(Hint("阿蕾奇诺契空放 Q 的技能冷却阈值取自 BGI 全局设置，当前组无法单独修改。"));
            if (card.Key == "战斗判断") body.Children.Add(Hint("担任聚物万叶时，原有专用回点和寻敌规则优先。"));
            var section = Card(body);
            if (_type == ControlRoomType.Purchase) section.Padding = new Thickness(20, 12, 20, 2);
            _content.Children.Add(section);
        }
        if (_content.Children.Count == 0) _content.Children.Add(Hint("当前成员没有此类设置。"));
    }

    private static bool VisibleField(string key, Dictionary<string, string> values)
    {
        var reason = RoomExecutionFields.DisabledReason(key, values);
        return reason == null || key is not ("查找 F 间隔（毫秒）" or "拾取延迟（毫秒）" or "滚动延迟（毫秒）" or "滚动周期（毫秒）"
            or "鼠标移动间隔（毫秒）" or "传送整体识别延时" or "聚物后停留（秒）" or "聚物总超时（秒）" or "技能等待（秒）" or "万叶精接近步数");
    }

    private FrameworkElement CardTitle(string name)
    {
        var header = new DockPanel();
        header.Children.Add(new Border { Width = 3, Height = 16, Background = ColorFor("Accent"), CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 10, 0) });
        var label = Text(name, "RoomSectionHeading");
        label.FontSize = 16;
        header.Children.Add(label);
        return header;
    }

    private Border Card(FrameworkElement body) => new() { Style = (Style)FindResource("MemberDialogCard"), Background = ColorFor("Panel"),
        Padding = new Thickness(20, 16, 20, 4), CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 14), Child = body };

    private void AddRows(StackPanel panel, IEnumerable<Item> items, Item[] all, RoomExecutionSnapshot source, Dictionary<string, string> current)
    {
        UniformGrid? pair = null;
        foreach (var item in items)
        {
            var children = all.Where(i => i.Feature == item.Key).ToArray();
            bool toggle = Options(source, item).Contains("开启");
            bool wide = children.Length != 0 || item.Key is "仅组队" or "白名单顺序" or "拾取方式" or "传送" or "固定联机策略" or "地图匹配" or "助手房间服务器" or "自动吃药" or "快速抢报" or "共享战斗结束" or "万叶聚物" or "战斗策略" or "组队超时动作" or "调试模式（跳过线路一致性校验）" or "线路下载地址" or "联机服务器地址";
            if (pair != null && toggle != (bool)pair.Tag) pair = null;
            var field = MakeField(source, item, current, children);
            field.Margin = new Thickness(0, 0, 0, 14);
            if (wide) { pair = null; panel.Children.Add(field); }
            else if (pair == null)
            {
                pair = new UniformGrid { Tag = toggle, Columns = 2, Margin = new Thickness(-10, 0, -10, 0) };
                pair.SizeChanged += (sender, args) => ((UniformGrid)sender).Columns = args.NewSize.Width < 490 ? 1 : 2;
                field.Margin = new Thickness(10, 0, 10, 14);
                pair.Children.Add(field);
                panel.Children.Add(pair);
            }
            else
            {
                field.Margin = new Thickness(10, 0, 10, 14);
                pair.Children.Add(field);
                pair = null;
            }
        }
    }

    private FrameworkElement MakeField(RoomExecutionSnapshot source, Item item, Dictionary<string, string> current, Item[] children)
    {
        var key = item.Key;
        string value = current[key];
        string[] choices = Options(source, item);
        string? reason = RoomExecutionFields.DisabledReason(key, current);
        if (key == "执行线路") reason = TaskOf(source)?.RouteNotice ?? (choices.Length == 0 ? "目标端没有可用线路。" : null);
        if (key == "战斗策略" && !source.Values.FixedStrategyAvailable) reason = null;
        if (value == "继承" && source.Values.Group == null && !item.Global)
            reason = null;
        bool enabled = CanEdit(source, item) && reason == null;
        var panel = new StackPanel();
        var title = new TextBlock { Text = item.Label, TextWrapping = TextWrapping.Wrap, Foreground = ColorFor("RoomLabelInk") };
        var hint = Hint(item.Hint + (value is "继承" or "未单独设置" ? " 当前继承原配置。" : ""));
        if (reason != null) title.ToolTip = reason;
        var header = new DockPanel();
        var caption = new StackPanel();
        bool toggle = choices.Contains("开启") && choices.Contains("关闭");
        void Choose(string value)
        {
            if (_snapshot != source || _updating) return;
            if (key == "角色" && value == "成员" && _drafts.Values.Any(draft => RoomExecutionFields.All.Any(i => i.Host && draft.Changes.ContainsKey(i.Key))))
            {
                _status.Text = "请先保存或取消房主专属修改，再切换角色。";
                return;
            }
            Track(source, item, value);
            if (key == "快速连续检查模式" && current.ContainsKey("派蒙检查模式"))
                Track(source, RoomExecutionFields.All.Single(i => i.Key == "派蒙检查模式"), value);
            Render(true);
        }
        if (toggle && (children.Length != 0 || value is not ("继承" or "未单独设置")))
        {
            var box = Named(new CheckBox { IsChecked = value == "开启", IsEnabled = enabled, Style = (Style)Resources["RoomSwitch"], FocusVisualStyle = StyleFor("RoomFocusVisual") }, key);
            if (reason != null) { box.ToolTip = reason; ToolTipService.SetShowOnDisabled(box, true); }
            box.Click += (_, _) => Choose(box.IsChecked == true ? "开启" : "关闭");
            if (_type == ControlRoomType.Purchase)
            {
                panel.Children.Add(title);
                box.HorizontalAlignment = HorizontalAlignment.Left;
                box.Margin = new Thickness(0, 12, 0, 12);
                panel.Children.Add(box);
                panel.Children.Add(hint);
                return panel;
            }
            DockPanel.SetDock(box, Dock.Right);
            header.Children.Add(box);
            bool inline = key is "快速抢报" or "共享战斗结束";
            if (key == "共享战斗结束" && children.Length == 1)
            {
                var ratio = MakeField(source, children[0], current, []);
                ratio.Width = 224;
                ratio.Margin = new Thickness(16, 0, 20, 0);
                DockPanel.SetDock(ratio, Dock.Right);
                header.Children.Add(ratio);
                box.VerticalAlignment = VerticalAlignment.Top;
                box.Margin = new Thickness(0, 8, 0, 0);
                children = [];
            }
            if (children.Length != 0 && !inline)
            {
                var detail = ActionButton(_details.Contains(key) ? "收起" : "详情", () => { if (!_details.Add(key)) _details.Remove(key); Render(true); });
                Named(detail, item.Label + "详情");
                detail.Margin = new Thickness(8, 0, 12, 0);
                DockPanel.SetDock(detail, Dock.Right);
                header.Children.Add(detail);
            }
            caption.Children.Add(title);
            caption.Children.Add(hint);
            header.Children.Add(caption);
            panel.Children.Add(header);
            if ((inline || _details.Contains(key)) && children.Length > 0)
            {
                var inner = new StackPanel();
                AddRows(inner, children, [], source, current);
                panel.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(29, 28, 52)), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(14, 12, 14, 0), Child = inner });
            }
            return panel;
        }
        panel.Children.Add(title);
        FrameworkElement editor;
        if (key == "白名单顺序") editor = Whitelist(source, item, value);
        else if (key == "角色")
        {
            var roles = new Grid();
            roles.ColumnDefinitions.Add(new()); roles.ColumnDefinitions.Add(new());
            foreach (var role in new[] { "房主", "成员" })
            {
                var button = ActionButton(role, () => Choose(role));
                button.Style = StyleFor("RoomSidebarAction");
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.Margin = new Thickness(0);
                if (value == role) { button.Background = new SolidColorBrush(Color.FromRgb(77, 64, 71)); button.Foreground = ColorFor("Accent"); button.BorderBrush = ColorFor("Accent"); }
                Grid.SetColumn(button, role == "房主" ? 0 : 1);
                roles.Children.Add(button);
            }
            editor = new Border { Background = ColorFor("RoomInputSurface"), CornerRadius = new CornerRadius(7), Padding = new Thickness(3), Child = roles };
        }
        else if (choices.Length > 0 || key == "执行线路")
        {
            var options = choices.Contains(value) ? choices : new[] { value }.Concat(choices).ToArray();
            var combo = Named(new ComboBox { Style = _groups.Style, ItemContainerStyle = _groups.ItemContainerStyle, ItemsSource = options, SelectedItem = value, Height = 36, ToolTip = value }, key);
            combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is string v && choices.Contains(v)) Choose(v); };
            editor = combo;
        }
        else
        {
            var box = Named(new TextBox { Text = value is "继承" or "未单独设置" ? "" : Display(key, value), Height = 36 }, key);
            box.TextChanged += (_, _) =>
            {
                if (_snapshot != source) return;
                var input = box.Text;
                if (key == "结束比例" && decimal.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
                    input = (percent / 100).ToString(CultureInfo.InvariantCulture);
                Track(source, item, input);
            };
            editor = box;
        }
        editor.IsEnabled = enabled;
        if (reason != null)
        {
            editor.ToolTip = reason;
            ToolTipService.SetShowOnDisabled(editor, true);
            if (key is not ("抢报距离（米）" or "传送抢报延迟（毫秒）" or "结束比例")) hint.Text += " " + reason;
        }
        editor.Margin = new Thickness(0, 6, 0, 5);
        panel.Children.Add(editor);
        panel.Children.Add(hint);
        return panel;
    }

    private FrameworkElement Whitelist(RoomExecutionSnapshot source, Item item, string value)
    {
        var selected = value.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var names = _room.Members!.Select(m => NameOf(m.Uid)).ToArray();
        var list = new StackPanel();
        if (names.Any(n => string.IsNullOrWhiteSpace(n) || n.Contains(',') || n.Contains('，')) || names.Distinct().Count() != names.Length)
        {
            list.Children.Add(Hint("成员昵称缺失、重复或包含逗号，请在房间管理核对后再编辑。"));
            list.Children.Add(Hint(value));
            return list;
        }
        void SaveOrder() { Track(source, item, string.Join("，", selected)); Render(true); }
        foreach (var name in selected.Concat(names.Except(selected)).ToArray())
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var pos = selected.IndexOf(name);
            foreach (var delta in new[] { 1, -1 })
            {
                var move = Named(ActionButton(delta < 0 ? "↑" : "↓", () => { (selected[pos], selected[pos + delta]) = (selected[pos + delta], selected[pos]); SaveOrder(); }), (delta < 0 ? "上移" : "下移") + name);
                move.IsEnabled = pos >= 0 && pos + delta >= 0 && pos + delta < selected.Count;
                DockPanel.SetDock(move, Dock.Right);
                row.Children.Add(move);
            }
            var check = new CheckBox { Style = (Style)FindResource(typeof(CheckBox)), Content = (pos < 0 ? "—" : $"第 {pos + 1} 位") + "    " + name + (names.Contains(name) ? "" : " · 原名单"), IsChecked = pos >= 0 };
            check.Click += (_, _) => { if (check.IsChecked == true) selected.Add(name); else selected.Remove(name); SaveOrder(); };
            row.Children.Add(check);
            list.Children.Add(row);
        }
        return list;
    }

}
