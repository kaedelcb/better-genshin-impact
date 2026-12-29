using System.Windows;
using System.Windows.Controls;
using MultiplayerHoeingAssistant.ViewModels;
using Item = MultiplayerHoeingAssistant.Views.RoomExecutionFields.Item;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private readonly Dictionary<string, string> _batchResults = [];
    private readonly HashSet<string> _batchTargets = [];
    private readonly HashSet<string> _batchFields = [];
    private readonly Dictionary<string, string> _batchGroups = [];

    private void StartCopy()
    {
        if (_snapshot is not { } source || !_current() || _saving) return;
        if (HasChanges || NewTask)
        {
            Prompt("先保存当前成员的设置", Hint("按项复制使用已保存的值。保存后再选择要复制的参数和成员。"),
                ActionButton("返回编辑", Dismiss), ActionButton("保存后复制", () => { Dismiss(); Save(StartCopy); }, true));
            return;
        }
        _batchTargets.Clear(); _batchFields.Clear(); _batchGroups.Clear(); _batchResults.Clear();
        CopySelection(source);
    }

    private void CopySelection(RoomExecutionSnapshot source)
    {
        var panel = new StackPanel();
        panel.Children.Add(Hint($"来源　{NameOf(source.Uid)} · {source.Values.Group ?? "本房个人设置"}"));
        panel.Children.Add(Text("选择目标成员", "RoomSectionHeading"));
        var targets = new WrapPanel { Margin = new Thickness(0, 10, 0, 18) };
        foreach (var member in _room.Members!.Where(m => m.Uid != source.Uid && !IsHolder(m.Uid)))
        {
            var target = Named(new CheckBox { Content = NameOf(member.Uid), ContentTemplate = WrappingText,
                Style = StyleFor("RoomLaunchCheck"), IsChecked = _batchTargets.Contains(member.Uid), Margin = new Thickness(0, 4, 16, 4) }, member.Uid);
            target.Click += (_, _) => { if (target.IsChecked == true) _batchTargets.Add(member.Uid); else _batchTargets.Remove(member.Uid); };
            targets.Children.Add(target);
        }
        panel.Children.Add(targets);
        panel.Children.Add(Text("选择复制内容", "RoomSectionHeading"));
        panel.Children.Add(Hint("只复制勾选的参数。身份、队伍、线路安排、房主同步项和全局值保持原样。"));
        var fields = FieldsFor(source).Where(i => i.Copy != null && !i.Global && !i.Host && SavedValue(source, i) is not (null or "未单独设置")).ToArray();
        foreach (var category in fields.GroupBy(i => i.Copy!))
        {
            var group = new StackPanel();
            var line = new DockPanel { Margin = new Thickness(0, 7, 0, 7) };
            var list = new WrapPanel { Visibility = Visibility.Collapsed };
            var expand = Named(Button("展开细选"), category.Key + "展开细选");
            expand.Click += (_, _) =>
            {
                var open = list.Visibility != Visibility.Visible;
                list.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                expand.Content = open ? "收起细选" : "展开细选";
                Named(expand, category.Key + expand.Content);
            };
            DockPanel.SetDock(expand, Dock.Right);
            line.Children.Add(expand);
            var family = Named(new CheckBox { Content = category.Key + " · " + category.Count() + " 项", Style = StyleFor("RoomLaunchCheck") }, category.Key);
            line.Children.Add(family);
            group.Children.Add(line);
            group.Children.Add(list);
            void Sync()
            {
                int selected = category.Count(i => _batchFields.Contains(i.Key));
                family.IsChecked = selected == 0 ? false : selected == category.Count() ? true : null;
                family.Content = selected == 0 ? $"{category.Key} · {category.Count()} 项" : $"{category.Key} · 已选 {selected}/{category.Count()} 项";
            }
            foreach (var item in category)
            {
                var value = Display(item.Key, SavedValue(source, item));
                var child = Named(new CheckBox { Style = StyleFor("RoomLaunchCheck"), Content = Hint(item.Label + " · " + value), Width = 300,
                    Margin = new Thickness(10, 5, 0, 5), IsChecked = _batchFields.Contains(item.Key) }, item.Key);
                child.Click += (_, _) => { if (child.IsChecked == true) _batchFields.Add(item.Key); else _batchFields.Remove(item.Key); Sync(); };
                list.Children.Add(child);
            }
            family.Click += (_, _) =>
            {
                foreach (var child in list.Children.OfType<CheckBox>()) child.IsChecked = family.IsChecked == true;
                foreach (var item in category) if (family.IsChecked == true) _batchFields.Add(item.Key); else _batchFields.Remove(item.Key);
                Sync();
            };
            Sync();
            panel.Children.Add(Card(group));
        }
        var notice = Warning("");
        panel.Children.Add(notice);
        Prompt("按项复制", panel, ActionButton("取消", Dismiss), ActionButton("预览修改", () =>
        {
            if (_batchFields.Count == 0 || _batchTargets.Count == 0) { notice.Text = "请先选择成员和需要复制的参数。"; notice.BringIntoView(); return; }
            _ = PrepareCopyAsync(source, fields);
        }, true));
    }

    private async Task PrepareCopyAsync(RoomExecutionSnapshot source, Item[] fields)
    {
        if (_saving || _snapshot != source || !_current()) return;
        _saving = true;
        _overlay.IsEnabled = false;
        _batchResults.Clear();
        _drafts.Clear();
        var list = new StackPanel();
        try
        {
            foreach (var uid in _batchTargets)
            {
                if (_closed || !_current()) return;
                var panel = new StackPanel();
                panel.Children.Add(Text(NameOf(uid) + " · " + uid, "RoomSectionHeading"));
                list.Children.Add(Card(panel));
                try
                {
                    var target = await _read(new(_room.RoomCode, _type, uid, _batchGroups.GetValueOrDefault(uid)), CancellationToken.None);
                    if (!_current() || target.Uid != uid || target.RoomCode != _room.RoomCode || target.Values.RoomType != _type)
                        throw new InvalidOperationException("成员或房间已变化");
                    var matches = target.Groups.Where(target.Bindings.Contains).Distinct().ToArray();
                    if (matches.Length > 1 && source.Values.Group != null)
                    {
                        var group = Named(new ComboBox { Style = _groups.Style, ItemContainerStyle = _groups.ItemContainerStyle, ItemsSource = matches, SelectedItem = target.Values.Group }, NameOf(uid) + "的目标配置组");
                        group.SelectionChanged += (_, _) =>
                        {
                            if (group.SelectedItem is not string selected) return;
                            _batchGroups[uid] = selected;
                            _ = PrepareCopyAsync(source, fields);
                        };
                        panel.Children.Add(group);
                    }
                    if (target.Values.Group == null && source.Values.Group != null && target.Groups.Length > 1)
                        throw new InvalidOperationException("请选择目标组，未选将跳过");
                    if (!target.CanWrite || target.Session == null || (source.Values.Group == null) != (target.Values.Group == null)
                        || target.Values.Group != null && (!target.Bindings.Contains(target.Values.Group) || TaskOf(target) == null))
                        throw new InvalidOperationException("未确认可编辑的绑定组或对应任务");
                    if (TaskOf(target)?.NewTask == true) throw new InvalidOperationException("请先单独完成首次配置");
                    if (target.Values.Group != null && target.Values.Personal?.Values.Count > 0) throw new InvalidOperationException("请先核对旧个人设置");
                    if (target.Values.Group != null) panel.Children.Add(Hint("目标组：" + target.Values.Group));
                    if (target.RelatedRooms is { Length: > 0 }) panel.Children.Add(Hint("同时影响：" + string.Join("、", target.RelatedRooms)));
                    var valid = FieldsFor(target).Select(i => i.Key).ToHashSet();
                    var strategy = fields.FirstOrDefault(i => i.Key == "战斗策略");
                    bool missingStrategy = strategy != null && _batchFields.Contains(strategy.Key) && !Options(target, strategy).Contains(SavedValue(source, strategy));
                    var skipped = new List<string>();
                    int changed = 0;
                    foreach (var item in fields.Where(i => _batchFields.Contains(i.Key)))
                    {
                        var value = SavedValue(source, item)!;
                        var choices = Options(target, item);
                        if (!valid.Contains(item.Key) || choices.Length != 0 && !choices.Contains(value) || missingStrategy && item.Key is "战斗策略" or "固定联机策略"
                            || target.Values.Group != null && target.Values.Personal?.Values.ContainsKey(item.Key) == true)
                        { skipped.Add(item.Label); continue; }
                        var original = SavedValue(target, item);
                        if (value == original) continue;
                        var key = KeyFor(target, item);
                        if (!_drafts.TryGetValue(key, out var draft)) _drafts[key] = draft = new(target, []);
                        draft.Changes[item.Key] = value;
                        panel.Children.Add(Hint($"{item.Label}：{Display(item.Key, original)} → {Display(item.Key, value)}"));
                        changed++;
                    }
                    if (skipped.Count > 0) _batchResults[uid] = NameOf(uid) + " · 未匹配或有旧设置，跳过：" + string.Join("、", skipped);
                    if (changed == 0) panel.Children.Add(Hint("其余参数无变化"));
                }
                catch (Exception ex) { _batchResults[uid] = NameOf(uid) + " · " + (ex is InvalidOperationException ? ex.Message : "读取失败") + "，跳过"; }
                if (_batchResults.TryGetValue(uid, out var reason)) panel.Children.Add(Warning(reason));
            }
            var confirm = ActionButton("确认保存", () => { Dismiss(keepCopy: true); _ = ApplyChangesAsync(null); }, true);
            confirm.IsEnabled = _drafts.Count > 0;
            _copying = true;
            Prompt("复制预览", list, ActionButton("上一步", () => { _drafts.Clear(); _copying = false; CopySelection(source); }), confirm);
        }
        finally { _saving = false; _overlay.IsEnabled = true; }
    }
}
