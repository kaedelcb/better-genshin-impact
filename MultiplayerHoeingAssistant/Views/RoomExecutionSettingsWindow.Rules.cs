using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private readonly Func<CancellationToken, Task<RoomExecutionRules?>>? _readRules;
    private readonly Func<RoomExecutionRuleEdit, Task<RoomExecutionRuleReply>>? _saveRules;
    private readonly Dictionary<string, string?> _ruleChanges = [];
    private bool HasChanges => _drafts.Count > 0 || _ruleChanges.Count > 0 || SharedChanged;
    private bool _ruleUnconfirmed;
    private string? _ruleNotice;
    private RoomExecutionRules? _rules;
    private RoomExecutionRules? _draftRules;
    private int _ruleRead;

    private async Task RefreshRulesAsync()
    {
        var id = ++_ruleRead;
        var hadOldRules = _rules?.Values.Count > 0;
        try
        {
            var rules = await _readRules!(CancellationToken.None);
            if (_closed || id != _ruleRead || !_current() || _saving) return;
            if (rules != null && (rules.RoomType != _type || rules.RoomCode != _room.RoomCode))
                throw new InvalidOperationException("房型已变化，请重新打开");
            _rules = rules;
            _ruleNotice = rules == null ? "当前服务器不支持房间统一设置" : null;
            if (_draftRules != null && _draftRules.Revision != rules?.Revision)
            {
                _ruleUnconfirmed = true;
                _ruleNotice = "房间已被修改，请核对当前值和草稿后重新设置";
            }
        }
        catch (Exception ex)
        {
            if (_closed || id != _ruleRead || _saving) return;
            _rules = null;
            _ruleNotice = ex is InvalidOperationException ? ex.Message : "房间规则读取失败，请重新读取";
        }
        if (!_previewing && (_page is "房间统一" or "旧设置" || _type == ControlRoomType.Hoeing && hadOldRules != (_rules?.Values.Count > 0)))
            Render(true);
    }

    private void ClearRuleChanges()
    {
        _ruleChanges.Clear();
        _draftRules = null;
        _ruleUnconfirmed = false;
        _ruleNotice = null;
    }

    private void AddOldSettingAction(Button button)
    {
        button.ContentTemplate = WrappingText;
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.Margin = new Thickness(0, 6, 0, 0);
        _content.Children.Add(button);
    }

    private void RenderOldSettings()
    {
        if (_snapshot is { Values: { Group: not null, Personal: { } personal } } source)
        {
            _content.Children.Add(Hint("这些旧个人设置优先于原配置，解除后恢复原值。请先单独保存解除操作。"));
            var key = new DraftKey(source.Uid, source.InstanceId, source.Session ?? "", source.Values.Group, null, personal.Registration);
            foreach (var (field, value) in personal.Values)
            {
                var clearing = _drafts.GetValueOrDefault(key)?.Changes.ContainsKey(field) == true;
                var button = ActionButton(field + " · " + value + (clearing ? " · 撤销解除" : " · 恢复原配置"), () =>
                {
                    if (!_drafts.TryGetValue(key, out var draft)) _drafts[key] = draft = new(source, []);
                    if (clearing) draft.Changes.Remove(field); else draft.Changes[field] = "继承";
                    if (draft.Changes.Count == 0) _drafts.Remove(key);
                    Render();
                });
                button.IsEnabled = source.CanWrite && _save != null;
                AddOldSettingAction(button);
            }
        }
        if (_type == ControlRoomType.Hoeing && _rules?.Values.Count > 0) RenderRules("");
    }

    private void RenderRules(string filter)
    {
        if (_rules == null) { _content.Children.Add(_ruleNotice == null ? Text("正在读取房间规则…", "RoomHelperText") : Warning(_ruleNotice)); return; }
        var hostSync = _type == ControlRoomType.Hoeing;
        _content.Children.Add(Text(hostSync ? "旧房间规则 · 仅房管可解除 · 下一批生效" : "房间统一 · 仅房主管理者可保存 · 下一批生效", "RoomSectionHeading"));
        if (_ruleNotice != null) _content.Children.Add(Warning(_ruleNotice));
        foreach (var field in RoomExecutionRules.For(_type))
        {
            if (filter.Length != 0 && !field.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            var original = _rules.Values.GetValueOrDefault(field.Key);
            var value = _ruleChanges.GetValueOrDefault(field.Key, original);
            if (hostSync)
            {
                if (original == null) continue;
                var clearOld = Button(value == null ? $"{field.Label} · 已选恢复房主配置 · 撤销" : $"{field.Label} · 旧房间值 {original} · 恢复房主配置");
                clearOld.IsEnabled = _saveRules != null && !_ruleUnconfirmed;
                clearOld.Click += (_, _) =>
                {
                    if (value == null) _ruleChanges.Remove(field.Key); else _ruleChanges[field.Key] = null;
                    _draftRules = _ruleChanges.Count == 0 ? null : _draftRules ?? _rules;
                    UpdatePreviewButton();
                    Render();
                };
                AddOldSettingAction(clearOld);
                continue;
            }
            var row = new DockPanel { MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
            var label = Text(field.Label, "RoomHelperText");
            label.Width = 168;
            row.Children.Add(label);
            var clear = Button("恢复继承");
            clear.IsEnabled = value != null;
            DockPanel.SetDock(clear, Dock.Right);
            row.Children.Add(clear);
            void Track(string? next)
            {
                clear.IsEnabled = next != null;
                if (next == original) _ruleChanges.Remove(field.Key); else _ruleChanges[field.Key] = next;
                _draftRules = _ruleChanges.Count == 0 ? null : _draftRules ?? _rules;
                UpdatePreviewButton();
            }
            clear.Click += (_, _) => { Track(null); Render(true); };
            var choices = field.Key == "selectedBuiltinRoute" ? _snapshot?.Values.TaskOptions?.GetValueOrDefault(field.Label) ?? []
                : field.Toggle ? new[] { "开启", "关闭" } : field.Choices;
            if (field.Key == "roomWhitelist")
            {
                var list = new StackPanel();
                row.Children.Add(list);
                var names = _room.Members!.Select(m => _room.GameNicknames?.GetValueOrDefault(m.Uid) ?? m.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToArray();
                var selected = (value ?? "").Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                list.Children.Add(Text(value == null ? "继承房主名单" : selected.Count == 0 ? "名单为空" : string.Join(" → ", selected), "RoomHelperText"));
                var pick = new ComboBox { Style = _groups.Style, ItemsSource = names.Except(selected).ToArray() };
                list.Children.Add(pick);
                var add = Button("加入末尾");
                add.Click += (_, _) =>
                {
                    if (pick.SelectedItem is not string name) return;
                    selected.Add(name);
                    Track(string.Join("，", selected));
                    Render();
                };
                list.Children.Add(add);
                for (var index = 0; index < selected.Count; index++)
                {
                    var i = index;
                    var line = new WrapPanel();
                    var up = Button("上移");
                    up.IsEnabled = i > 0;
                    up.Click += (_, _) => { (selected[i], selected[i - 1]) = (selected[i - 1], selected[i]); Track(string.Join("，", selected)); Render(); };
                    var remove = Button("移除");
                    remove.Click += (_, _) => { selected.RemoveAt(i); Track(string.Join("，", selected)); Render(); };
                    line.Children.Add(Text(selected[i], "RoomHelperText"));
                    line.Children.Add(up);
                    line.Children.Add(remove);
                    list.Children.Add(line);
                }
            }
            else if (choices != null)
            {
                var choice = Named(new ComboBox { Style = _groups.Style, ItemContainerStyle = _groups.ItemContainerStyle, Width = 172, ItemsSource = choices.Prepend("继承房主配置"), SelectedItem = value ?? "继承房主配置" }, field.Label);
                choice.SelectionChanged += (_, _) => { if (choice.SelectedItem is string selected) Track(selected == "继承房主配置" ? null : selected); };
                row.Children.Add(choice);
            }
            else
            {
                var input = Named(new TextBox { Width = 172, Text = value ?? "", ToolTip = "留空可恢复继承" }, field.Label);
                input.TextChanged += (_, _) => Track(string.IsNullOrWhiteSpace(input.Text) ? null : input.Text);
                var editor = new Grid();
                editor.Children.Add(input);
                var inherited = Hint("继承房主配置");
                inherited.Margin = new Thickness(10, 0, 0, 0);
                inherited.VerticalAlignment = VerticalAlignment.Center;
                inherited.IsHitTestVisible = false;
                inherited.Visibility = value == null ? Visibility.Visible : Visibility.Collapsed;
                input.TextChanged += (_, _) => inherited.Visibility = string.IsNullOrWhiteSpace(input.Text) ? Visibility.Visible : Visibility.Collapsed;
                editor.Children.Add(inherited);
                row.Children.Add(editor);
            }
            row.IsEnabled = !_ruleUnconfirmed && _saveRules != null;
            _content.Children.Add(new Border { Style = StyleFor("RoomCard"), Child = row, Margin = new Thickness(0, 5, 0, 0) });
        }
    }

    private void PreviewRules()
    {
        _content.Children.Add(Text($"全房规则 · {_room.RoomCode} · {_room.Members!.Count} 人 · 下一批生效", "RoomSectionHeading"));
        foreach (var (key, value) in _ruleChanges)
        {
            var name = RoomExecutionRules.For(_type).Single(x => x.Key == key).Label;
            var original = _draftRules!.Values.GetValueOrDefault(key);
            _content.Children.Add(Text($"{name}：{original ?? "继承"} → {value ?? "继承"}", "RoomHelperText"));
        }
        if (_ruleNotice != null) _content.Children.Add(Warning(_ruleNotice));
    }

    private async Task<bool> ApplyRulesAsync()
    {
        if (_draftRules == null || _saveRules == null || _ruleUnconfirmed) return false;
        var edit = new RoomExecutionRuleEdit(_draftRules.Registration, _draftRules.Revision, _type, new(_ruleChanges), Guid.NewGuid().ToString("N"));
        try
        {
            var saved = await _saveRules(edit);
            if (!saved.Success || saved.Rules == null)
            {
                _ruleNotice = saved.Reason ?? "未保存";
                _ruleUnconfirmed = saved.Rules?.Revision is { } revision && revision != _draftRules.Revision;
                return false;
            }
            _rules = saved.Rules;
            ClearRuleChanges();
            return true;
        }
        catch (Exception)
        {
            _ruleNotice = "保存结果待核对，请重新读取原房间";
            _ruleUnconfirmed = true;
            return false;
        }
    }
}
