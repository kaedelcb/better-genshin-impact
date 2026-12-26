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
    private string? _templateRole;
    private bool _previewing;

    private void PreviewTemplate(ViewModels.RoomExecutionSnapshot source, string role)
    {
        if (HasChanges || _rules == null || _saving || !_current() || _snapshot != source) { _status.Text = "请先处理当前草稿或重新读取"; return; }
        var task = source.Values.Tasks.SingleOrDefault(t => t.Enabled);
        foreach (var field in RoomExecutionRules.RecommendedFields(_type))
        {
            var value = task?.Values.GetValueOrDefault(field.Label) ?? source.Values.Personal?.Values.GetValueOrDefault(field.Label);
            if (value is not (null or "未单独设置")) _ruleChanges[field.Key] = value;
        }
        if (_ruleChanges.Count == 0) { _status.Text = "请先保存拾取设置，再选作推荐"; return; }
        _draftRules = _rules;
        _templateRole = role;
        UpdatePreviewButton();
        PreviewChanges(false);
    }
    private bool _ruleUnconfirmed;
    private string? _ruleNotice;
    private RoomExecutionRules? _rules;
    private RoomExecutionRules? _draftRules;
    private int _ruleRead;

    private async Task RefreshRulesAsync()
    {
        var id = ++_ruleRead;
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
        if (!_previewing && (_categories.SelectedItem as string is "房间统一" or "房主同步" || _search.Text.Length != 0)) Render();
    }

    private void ClearRuleChanges()
    {
        _ruleChanges.Clear();
        _templateRole = null;
        _draftRules = null;
        _ruleUnconfirmed = false;
        _ruleNotice = null;
    }

    private void RenderRules(string filter)
    {
        if (_templateRole != null) { _content.Children.Add(Text("有待确认的推荐配置，请先处理预览中的修改。", "RoomHelperText")); return; }
        if (_rules == null) { _content.Children.Add(Text(_ruleNotice ?? "正在读取房间规则…", "RoomHelperText")); return; }
        var hostSync = _type == ControlRoomType.Hoeing;
        _content.Children.Add(Text(hostSync ? "集合额外等待 · 仅房管可设置 · 下一批生效" : "房间统一 · 仅房主管理者可保存 · 下一批生效", "RoomSectionHeading"));
        if (_ruleNotice != null) _content.Children.Add(Text(_ruleNotice, "RoomHelperText"));
        foreach (var field in RoomExecutionRules.For(_type))
        {
            if (filter.Length != 0 && !field.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            var original = _rules.Values.GetValueOrDefault(field.Key);
            var value = _ruleChanges.GetValueOrDefault(field.Key, original);
            if (hostSync && field.Key is not ("fightExtraWaitSeconds" or "rejoinMaxWaitSeconds"))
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
                _content.Children.Add(clearOld);
                continue;
            }
            var row = new DockPanel();
            var label = Text(field.Label, "RoomHelperText");
            label.Width = 155;
            row.Children.Add(label);
            var clear = Button("恢复继承");
            DockPanel.SetDock(clear, Dock.Right);
            row.Children.Add(clear);
            void Track(string? next)
            {
                if (next == original) _ruleChanges.Remove(field.Key); else _ruleChanges[field.Key] = next;
                _draftRules = _ruleChanges.Count == 0 ? null : _draftRules ?? _rules;
                UpdatePreviewButton();
            }
            clear.Click += (_, _) => { Track(null); Render(); };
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
                var pick = new ComboBox { Style = _members.Style, ItemsSource = names.Except(selected).ToArray() };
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
                var choice = new ComboBox { Style = _members.Style, ItemsSource = choices.Prepend("继承房主配置"), SelectedItem = value ?? "继承房主配置" };
                choice.SelectionChanged += (_, _) => { if (choice.SelectedItem is string selected) Track(selected == "继承房主配置" ? null : selected); };
                row.Children.Add(choice);
            }
            else
            {
                var input = new TextBox { Style = _search.Style, Text = value ?? "", ToolTip = value ?? "继承房主配置" };
                input.TextChanged += (_, _) => Track(input.Text);
                row.Children.Add(input);
            }
            row.IsEnabled = !_ruleUnconfirmed && _saveRules != null;
            _content.Children.Add(new Border { Style = StyleFor("RoomCard"), Child = row, Margin = new Thickness(0, 5, 0, 0) });
        }
    }

    private void PreviewRules()
    {
        if (_templateRole != null)
        {
            _content.Children.Add(Text($"{_templateRole}推荐 · {_room.RoomCode} · 仅保存推荐值，成员须另行确认应用", "RoomSectionHeading"));
            var previous = _draftRules!.Templates?.GetValueOrDefault(_templateRole);
            foreach (var field in RoomExecutionRules.RecommendedFields(_type))
            {
                var before = previous?.GetValueOrDefault(field.Key);
                var after = _ruleChanges.GetValueOrDefault(field.Key);
                if (before != after) _content.Children.Add(Text($"{field.Label}：{before ?? "未推荐"} → {after ?? "未推荐"}", "RoomHelperText"));
            }
            if (_ruleNotice != null) _content.Children.Add(Text(_ruleNotice, "RoomHelperText"));
            return;
        }
        _content.Children.Add(Text($"全房规则 · {_room.RoomCode} · {_room.Members!.Count} 人 · 下一批生效", "RoomSectionHeading"));
        foreach (var (key, value) in _ruleChanges)
        {
            var name = RoomExecutionRules.For(_type).Single(x => x.Key == key).Label;
            var original = _draftRules!.Values.GetValueOrDefault(key);
            _content.Children.Add(Text($"{name}：{original ?? "继承"} → {value ?? "继承"}", "RoomHelperText"));
        }
        if (_ruleNotice != null) _content.Children.Add(Text(_ruleNotice, "RoomHelperText"));
    }

    private async Task<bool> ApplyRulesAsync()
    {
        if (_draftRules == null || _saveRules == null || _ruleUnconfirmed) return false;
        var edit = new RoomExecutionRuleEdit(_draftRules.Registration, _draftRules.Revision, _type, new(_ruleChanges), Guid.NewGuid().ToString("N"), _templateRole);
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
