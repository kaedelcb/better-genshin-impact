using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private readonly Dictionary<string, string> _checks = [];
    private bool IsHolder(string uid) => _room.PotSettings?.HolderUids.Contains(uid) == true || _room.PurchaseSettings?.HolderUids.Contains(uid) == true
        || IsChuanHolder(uid) && !_room.ChuanSanSettings!.HoldersFollow;

    private string CheckMember(RoomExecutionSnapshot source)
    {
        var values = source.Values;
        if (IsHolder(source.Uid)) return "无需跟跑配置";
        if (_type != ControlRoomType.Pot && !IsChuanHolder(source.Uid))
        {
            if (source.Bindings.Length == 0) return "未绑定 · 在任务绑定中选择配置组或一键完善";
            if (values.Group == null || !source.Bindings.Contains(values.Group)) return "请选择实际绑定的组";
            var enabled = values.Tasks.Where(t => t.Enabled).ToArray();
            if (enabled.Length != 1) return $"{values.Group} · 启用任务 {enabled.Length} 项，请核对任务绑定";
            if (enabled[0].Values.GetValueOrDefault("仅组队") == "开启") return "仅组队 · 无需跟跑策略";
            if (_type == ControlRoomType.Hoeing && enabled[0].Values.GetValueOrDefault("联机模式") == "关闭") return "请在独立任务中启用联机模式";
        }
        string? Effective(string name) => values.Personal?.Values.GetValueOrDefault(name)
            ?? values.Tasks.FirstOrDefault(t => t.Enabled)?.Values.GetValueOrDefault(name) ?? values.Defaults.GetValueOrDefault(name);
        var fixedStrategy = Effective("固定联机策略");
        if (fixedStrategy == "未单独设置") fixedStrategy = values.Defaults.GetValueOrDefault("固定联机策略");
        if (fixedStrategy == "开启" && !values.FixedStrategyAvailable) return "缺少联机战斗策略 · 查看策略资源";
        var strategy = fixedStrategy == "开启" ? "固定联机策略" : values.Personal?.Values.GetValueOrDefault("战斗策略")
            ?? (values.GroupValues.GetValueOrDefault("组级战斗") == "开启" && values.GroupValues.GetValueOrDefault("地图追踪配置") == "开启"
                ? values.GroupValues.GetValueOrDefault("战斗策略") : null) ?? values.Defaults.GetValueOrDefault("战斗策略");
        if (fixedStrategy != "开启" && strategy is not (null or "" or "根据队伍自动选择") && !values.Strategies.Contains(strategy))
            return "策略未匹配 · " + strategy;
        var sourceName = values.Group ?? (_type == ControlRoomType.ChuanSan ? "跟跑环境" : "罐子");
        var oldValues = values.Group != null && values.Personal?.Values.Count > 0 ? " · 有旧设置，优先于原配置" : "";
        return $"已读取 · {sourceName} · {strategy}{oldValues}";
    }

    private void RenderChecks()
    {
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        _content.Children.Add(actions);
        var check = Button("全员检查");
        check.Click += async (_, _) => await CheckAllAsync();
        actions.Children.Add(check);
        if (_snapshot is not { } source || IsHolder(source.Uid) || _save == null) return;
        if (_type != ControlRoomType.Pot && !IsChuanHolder(source.Uid) && (source.Bindings.Length == 0 || source.Values.Tasks.Length == 0))
        {
            var setup = Button("一键完善");
            setup.Click += (_, _) => _categories.SelectedItem = "任务绑定";
            actions.Children.Add(setup);
        }
        if (!source.CanWrite || source.Session == null) return;
        var enabled = source.Values.Tasks.Where(t => t.Enabled).ToArray();
        if (source.Values.Group != null && (enabled.Length != 1 || enabled[0].Values.GetValueOrDefault("仅组队") == "开启")) return;
        var task = source.Values.Group == null ? null : enabled[0];
        var personal = source.Values.Personal;
        if (task == null && personal == null) return;
        if (task != null && personal?.Values.Count > 0)
        {
            _content.Children.Add(Text("存在旧设置，请先到本房个人设置核对，再应用推荐。", "RoomHelperText"));
            return;
        }
        var role = _type == ControlRoomType.Hoeing ? enabled[0].Values.GetValueOrDefault("角色") : "主号";
        var fields = RoomExecutionRules.RecommendedFields(_type);
        var template = role == null ? null : _rules?.Templates?.GetValueOrDefault(role);
        if (!IsChuanHolder(source.Uid) && _rules != null && _saveRules != null && role is "房主" or "成员" or "主号")
        {
            var saveTemplate = Button("保存为" + role + "推荐");
            saveTemplate.Click += (_, _) => PreviewTemplate(source, role);
            actions.Children.Add(saveTemplate);
        }
        var recommend = Button(template == null ? "预览默认推荐" : "预览" + role + "推荐");
        actions.Children.Add(recommend);
        recommend.Click += (_, _) =>
        {
            if (HasChanges || _saving || _snapshot != source || !_current()) { _status.Text = "请先处理当前草稿或重新读取"; return; }
            var changes = new Dictionary<string, string>();
            var recommendations = _type == ControlRoomType.Purchase
                ? new Dictionary<string, string> { ["拾取匹配阈值"] = "0.90", ["空扫等待（毫秒）"] = "50", ["按 F 后等待（毫秒）"] = "100" }
                : new Dictionary<string, string> { ["拾取延迟（毫秒）"] = "50", ["查找 F 间隔（毫秒）"] = "100", ["滚动延迟（毫秒）"] = "32", ["滚动周期（毫秒）"] = "1000" };
            if (template != null) recommendations = fields.Where(f => template.ContainsKey(f.Key)).ToDictionary(f => f.Label, f => template[f.Key]);
            foreach (var (field, value) in recommendations)
            {
                if (task != null && !task.Values.ContainsKey(field) || task == null && !personal!.Values.ContainsKey(field)) continue;
                var old = task == null ? personal!.Values[field] : task.Values[field];
                if (old != value) changes[field] = value;
            }
            if (changes.Count == 0) { _status.Text = "当前设置已符合推荐值"; return; }
            _drafts.Add(new(source.Uid, source.InstanceId, source.Session, source.Values.Group, task?.TaskId,
                task == null ? personal!.Registration : null), new(source, changes));
            UpdatePreviewButton();
            PreviewChanges(false);
        };
    }

    private async Task CheckAllAsync()
    {
        if (_saving || !_current()) return;
        var root = (DockPanel)Content;
        root.IsEnabled = false;
        _saving = true;
        _checks.Clear();
        try
        {
            foreach (var member in _room.Members!)
            {
                if (_closed || !_current()) break;
                if (IsHolder(member.Uid)) continue;
                _status.Text = "正在核对 " + member.Uid;
                try
                {
                    var result = await _read(new(_room.RoomCode, _type, member.Uid), CancellationToken.None);
                    if (!_current() || result.RoomCode != _room.RoomCode || result.Uid != member.Uid || result.Values.RoomType != _type) break;
                    _checks[member.Uid] = CheckMember(result);
                }
                catch (Exception ex) { _checks[member.Uid] = "待核对 · " + (ex is InvalidOperationException ? ex.Message : "等待连接"); }
            }
            _status.Text = $"已核对 {_checks.Count} 个跟跑账号 · {DateTime.Now:HH:mm:ss}";
        }
        finally { _saving = false; root.IsEnabled = true; }
        if (!_closed) Render();
    }
}
