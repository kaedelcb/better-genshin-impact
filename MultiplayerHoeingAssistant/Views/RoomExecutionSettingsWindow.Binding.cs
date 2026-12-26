using System.Windows;
using System.Windows.Controls;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private void RenderSetup(RoomExecutionSnapshot source)
    {
        if (_save == null || source.Session == null || source.BindingRevision == null) return;
        var group = source.Values.Group;
        if (source.Values.Tasks.Length > 0)
        {
            if (source.Values.Tasks.Length != 1 || !source.Values.Tasks[0].Enabled)
                _content.Children.Add(Text("已有重复或停用任务，请核对下方位置及状态。", "RoomHelperText"));
            return;
        }
        if (group != null && source.Bindings.Length > 0 && !source.Bindings.Contains(group) || group == null && source.Bindings.Length != 0) return;
        var name = group ?? "联机-" + _room.RoomCode;
        if (group == null && source.Groups.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            _content.Children.Add(Text("已有同名组，请从顶部选择并核对任务。", "RoomHelperText"));
            return;
        }
        var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _content.Children.Add(panel);
        panel.Children.Add(Text("一键完善", "RoomSectionHeading"));
        var role = new ComboBox { Style = _members.Style, ItemsSource = new[] { "房主", "成员" } };
        if (_type == "hoeing") panel.Children.Add(role);
        var preview = Button("预览添加任务");
        preview.IsEnabled = _type != "hoeing";
        role.SelectionChanged += (_, _) => preview.IsEnabled = role.SelectedItem != null;
        panel.Children.Add(preview);
        preview.Click += (_, _) =>
        {
            if (_saving || HasChanges || !_current() || _snapshot != source) return;
            var changes = new Dictionary<string, string>();
            if (role.SelectedItem is string selected) changes["角色"] = selected;
            if (_type == "chuansan") changes["角色"] = "成员";
            var task = _type == "chuansan" ? "锄地一条龙（联机） · 按传三派工轮换房主" : _type == "purchase" ? "狗粮团购" : "锄地一条龙（联机） · " + role.SelectedItem;
            _content.Children.Clear();
            _content.Children.Add(Text($"{source.Uid} · {name}", "RoomSectionHeading"));
            _content.Children.Add(Text((group == null ? "新建配置组" : "在现有组末尾添加") + " · " + task + " · 启用", "RoomHelperText"));
            if (source.Bindings.Length == 0) _content.Children.Add(Text("保存后绑定当前房间。", "RoomHelperText"));
            if (source.RelatedRooms is { Length: > 0 }) _content.Children.Add(Text("同时影响：" + string.Join("、", source.RelatedRooms), "RoomHelperText"));
            var confirm = Button("确认添加");
            var back = Button("返回");
            back.Click += (_, _) => Render();
            _content.Children.Add(confirm);
            _content.Children.Add(back);
            confirm.Click += async (_, _) =>
            {
                if (_saving || HasChanges || !_current() || _snapshot != source) return;
                _saving = true;
                var root = (DockPanel)Content;
                root.IsEnabled = false;
                try
                {
                    var change = new RoomExecutionChange(new(_room.RoomCode, _type, source.Uid, group), source.InstanceId, source.Session,
                        group == null ? source.BindingRevision : source.Values.Revision!, null, changes, Guid.NewGuid().ToString("N"),
                        source.RelatedRooms ?? [], AddNativeTask: true, CreateGroup: group == null ? name : null);
                    var result = await _save(change);
                    if (_closed || !_current()) return;
                    if (result.Status == "ok" && result.Snapshot?.Bindings.Contains(name) == true) Reload(name);
                    else { _status.Text = result.Message; confirm.IsEnabled = result.Status == "rejected"; }
                }
                catch (Exception) { _status.Text = "添加或绑定结果待核对，请重新读取"; confirm.IsEnabled = false; }
                finally { _saving = false; root.IsEnabled = true; }
            };
        };
    }

    private void RenderBinding(RoomExecutionSnapshot source)
    {
        if (_save == null || source.Session == null || source.BindingRevision == null) return;
        if (source.AvailableGroups is not { Length: > 0 } items)
        {
            _content.Children.Add(Text("该成员没有包含相应独立任务的配置组。", "RoomHelperText"));
            return;
        }
        var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 12) };
        panel.Children.Add(Text("选择已有配置组 · 仅绑定此房，不启动任务", "RoomSectionHeading"));
        var group = new ComboBox { Style = _members.Style, ItemsSource = items, SelectedIndex = items.Length == 1 ? 0 : -1 };
        panel.Children.Add(group);
        var confirm = Button("确认绑定此组");
        confirm.IsEnabled = group.SelectedItem != null;
        group.SelectionChanged += (_, _) => confirm.IsEnabled = group.SelectedItem != null;
        confirm.Click += async (_, _) =>
        {
            if (_saving || HasChanges || !_current() || _snapshot != source || group.SelectedItem is not string name) return;
            _saving = true;
            var root = (DockPanel)Content;
            root.IsEnabled = false;
            try
            {
                var change = new RoomExecutionChange(new(_room.RoomCode, _type, source.Uid), source.InstanceId, source.Session,
                    source.BindingRevision, null, new(), Guid.NewGuid().ToString("N"), [], BindGroup: name);
                var result = await _save(change);
                if (_closed || !_current()) return;
                if (result.Status == "ok" && result.Snapshot?.Bindings.Contains(name) == true) Reload(name);
                else { _status.Text = result.Message; confirm.IsEnabled = result.Status == "rejected"; }
            }
            catch (Exception) { _status.Text = "绑定结果待核对，请重新读取"; confirm.IsEnabled = false; }
            finally { _saving = false; root.IsEnabled = true; }
        };
        panel.Children.Add(confirm);
        _content.Children.Add(panel);
    }
}
