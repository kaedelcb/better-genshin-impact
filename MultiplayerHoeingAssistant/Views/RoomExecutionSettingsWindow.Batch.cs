using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private readonly Dictionary<string, string> _batchResults = [];
    private readonly HashSet<string> _batchTargets = [];
    private readonly HashSet<string> _batchFields = [];
    private string? _batchSource;

    private void RenderBatch()
    {
        var source = _snapshot;
        _content.Children.Add(Text("按项复制 · 先预览，不直接写入", "RoomSectionHeading"));
        if (source == null || !source.CanWrite || source.Session == null || source.Values.Group == null && source.Values.Personal == null)
        {
            _content.Children.Add(Text("请在顶部选择已连接的成员和已绑定的配置组。", "RoomHelperText"));
            return;
        }
        var group = source.Values.Group ?? "本房个人设置";
        var id = source.InstanceId + "\n" + group + "\n" + source.Values.Revision + "\n" + source.Values.Personal?.Revision;
        if (_batchSource != id)
        {
            _batchFields.Clear();
            _batchTargets.Clear();
            _batchResults.Clear();
            _batchSource = id;
        }
        var available = _room.Members!.Where(m => m.Uid != source.Uid && (!IsChuanHolder(m.Uid) || !IsHolder(m.Uid))).ToArray();
        var holders = _room.PurchaseSettings?.HolderUids ?? _room.PotSettings?.HolderUids ?? _room.Members!.Where(m => IsChuanHolder(m.Uid)).Select(m => m.Uid).ToList();
        var actions = new WrapPanel();
        _content.Children.Add(Text($"来源：{source.Uid} · {group}。只复制勾选的设置，按目标的实际绑定匹配。", "RoomHelperText"));
        _content.Children.Add(actions);
        void Select(string label, Func<string, bool> include)
        {
            var button = Button(label);
            button.Click += (_, _) => { _batchTargets.Clear(); _batchTargets.UnionWith(available.Select(m => m.Uid).Where(include)); Render(); };
            actions.Children.Add(button);
        }
        Select("全部其他成员", _ => true);
        if (_type != ControlRoomType.Hoeing)
        {
            Select("主号", uid => !holders.Contains(uid));
            Select("小号", holders.Contains);
        }
        Select("清空", _ => false);
        var members = new WrapPanel { Margin = new Thickness(0, 8, 0, 10) };
        _content.Children.Add(members);
        foreach (var member in available)
        {
            var check = new CheckBox { Content = member.Name + " · " + member.Uid, Foreground = Foreground,
                Margin = new Thickness(0, 4, 16, 4), IsChecked = _batchTargets.Contains(member.Uid) };
            check.Click += (_, _) => { if (check.IsChecked == true) _batchTargets.Add(member.Uid); else _batchTargets.Remove(member.Uid); };
            members.Children.Add(check);
        }
        var task = source.Values.Tasks.Where(t => t.Enabled).ToArray();
        var fields = new Dictionary<string, string>();
        void AddFields(string scope, Dictionary<string, string> values, Dictionary<string, string[]>? options)
        {
            if (options == null) return;
            foreach (var (name, value) in values)
            {
                if (!options.ContainsKey(name) || value == "未单独设置" || name.StartsWith("开锄换武器", StringComparison.Ordinal)
                    || name.StartsWith("线路角色", StringComparison.Ordinal) || name.StartsWith("线路变体", StringComparison.Ordinal)
                    || name is "角色" or "仅组队" or "联机模式" or "白名单顺序"
                    or "联机队伍" or "单人队伍" or "联机起始角色" or "主号先跑路线" or "至冬罐罐路线" or "普通额外路线"
                    or "指定房主名称" or "加入方式" or "调试模式（跳过线路一致性校验）" or "固定线路模式" or "执行线路"
                    or "战斗角色" or "主角色位置" or "盾辅位置" or "回血角色位置" or "战斗额外等待（秒）" or "重新加入或复苏额外等待（秒）" || name.Contains("执行效果待核实")) continue;
                fields[scope + name] = value;
            }
        }
        if (source.Values.Group == null && source.Values.Personal is { } personal)
            AddFields("本房 · ", personal.Values.Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value!), personal.Options);
        AddFields("组 · ", source.Values.GroupValues, source.Values.GroupOptions);
        if (task.Length == 1) AddFields("任务 · ", task[0].Values, source.Values.TaskOptions);
        else if (_type != ControlRoomType.Pot) _content.Children.Add(Text("没有唯一启用的独立任务，不能复制任务设置。", "RoomHelperText"));
        foreach (var (name, value) in fields)
        {
            if (_search.Text.Length > 0 && !name.Contains(_search.Text, StringComparison.OrdinalIgnoreCase)) continue;
            var check = new CheckBox { Content = name + "：" + value, Foreground = Foreground, IsChecked = _batchFields.Contains(name), Margin = new Thickness(0, 4, 0, 4) };
            check.Click += (_, _) => { if (check.IsChecked == true) _batchFields.Add(name); else _batchFields.Remove(name); };
            _content.Children.Add(check);
        }
        var stage = Button("核对成员并预览");
        stage.Click += async (_, _) => await PrepareBatchAsync(source, fields);
        _content.Children.Add(stage);
        foreach (var (member, reason) in _batchResults) _content.Children.Add(Text(member + " · " + reason, "RoomHelperText"));
    }

    private async Task PrepareBatchAsync(RoomExecutionSnapshot source, Dictionary<string, string> fields)
    {
        if (_saving || _batchTargets.Count == 0 || _batchFields.Count == 0) { _status.Text = "请选择成员和需要复制的项目"; return; }
        _saving = true;
        var root = (DockPanel)Content;
        root.IsEnabled = false;
        _batchResults.Clear();
        try
        {
            foreach (var uid in _batchTargets.ToArray())
            {
                if (!_current() || _closed) break;
                _status.Text = "核对成员 " + uid;
                try
                {
                    var target = await _read(new(_room.RoomCode, _type, uid), CancellationToken.None);
                    if (!_current() || target.Uid != uid || target.RoomCode != _room.RoomCode || target.Values.RoomType != _type
                        || !target.CanWrite || target.Session == null || (target.Values.Group == null || target.Values.Revision == null) && target.Values.Personal == null)
                        throw new InvalidOperationException("未确认唯一绑定，请单独选择配置组");
                    var task = target.Values.Tasks.Where(t => t.Enabled).ToArray();
                    foreach (var selected in _batchFields)
                    {
                        var group = selected.StartsWith("组 · ", StringComparison.Ordinal);
                        var personal = selected.StartsWith("本房 · ", StringComparison.Ordinal);
                        var field = selected[(group ? 4 : 5)..];
                        if (!group && !personal && task.Length != 1) { _batchResults[uid] = "独立任务不唯一，已跳过该项"; continue; }
                        if (personal && (target.Values.Personal == null || target.Values.Group != null)) { _batchResults[uid] = "请按目标实际绑定选择原任务，已跳过该项"; continue; }
                        var current = personal ? target.Values.Personal!.Values.ToDictionary(p => p.Key, p => p.Value ?? "继承")
                            : group ? target.Values.GroupValues : task[0].Values;
                        var options = personal ? target.Values.Personal!.Options : group ? target.Values.GroupOptions : target.Values.TaskOptions;
                        var value = fields[selected];
                        if (!current.ContainsKey(field) || options == null || !options.TryGetValue(field, out var choices)
                            || choices.Length != 0 && !choices.Contains(value))
                        { _batchResults[uid] = "未匹配 " + field + "，已跳过该项"; continue; }
                        if (current[field] == value) continue;
                        var key = new DraftKey(uid, target.InstanceId, target.Session, target.Values.Group, group || personal ? null : task[0].TaskId,
                            personal ? target.Values.Personal!.Registration : null);
                        if (!_drafts.TryGetValue(key, out var draft)) _drafts.Add(key, draft = new(target, []));
                        if (RevisionFor(key, draft.Source) != RevisionFor(key, target) || draft.Unconfirmed || draft.Changes.ContainsKey(field))
                        { _batchResults[uid] = "已有草稿或版本变化，保留原修改"; continue; }
                        draft.Changes[field] = value;
                    }
                    _batchResults.TryAdd(uid, "已核对");
                }
                catch (Exception ex) { _batchResults[uid] = ex is InvalidOperationException ? ex.Message : "读取失败，未修改"; }
            }
        }
        finally { _saving = false; root.IsEnabled = true; UpdatePreviewButton(); }
        _status.Text = "已核对 " + _batchResults.Count + " 人";
        if (HasChanges) PreviewChanges(false); else Render();
    }
}
