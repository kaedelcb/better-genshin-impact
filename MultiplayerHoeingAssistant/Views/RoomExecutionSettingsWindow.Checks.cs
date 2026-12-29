using System.Windows.Controls;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private bool IsHolder(string uid) => _room.PotSettings?.HolderUids.Contains(uid) == true || _room.PurchaseSettings?.HolderUids.Contains(uid) == true
        || IsChuanHolder(uid) && !_room.ChuanSanSettings!.HoldersFollow;

    private IEnumerable<(string Message, string? Page)> Issues(RoomExecutionSnapshot source, Dictionary<string, string>? current = null)
    {
        var values = source.Values;
        var task = TaskOf(source);
        bool environment = _type == ControlRoomType.Pot || IsChuanHolder(source.Uid);
        string? Value(string key) => current?.GetValueOrDefault(key) ?? values.Personal?.Values.GetValueOrDefault(key)
            ?? task?.Values.GetValueOrDefault(key) ?? values.GroupValues.GetValueOrDefault(key) ?? values.Defaults.GetValueOrDefault(key);
        if (IsHolder(source.Uid)) { yield return ("仅提供世界或占位，无需跟跑配置。", null); yield break; }
        if (!environment || values.Group != null)
        {
            string name = _type == ControlRoomType.Purchase ? "狗粮团购" : "锄地一条龙";
            if (source.Bindings.Length == 0) yield return ($"未绑定配置组，请先在房间管理绑定含「{name}」的配置组。", null);
            else if (source.Groups.Length == 0) yield return ($"绑定的配置组中未找到「{name}」，请核对任务或重新绑定。", null);
            else if (values.Group == null && !environment) yield return ("有多个匹配组，请在右上角选择绑定配置组。", null);
            else if (values.Group != null && task == null)
                yield return (values.Tasks.Any(t => t.Enabled) ? $"此组有多个已启用的「{name}」，请前往 BGI 核对。" : $"请先在 BGI 启用「{name}」。", null);
        }
        if (values.Group != null && values.Personal?.Values.Count > 0) yield return ("旧个人设置优先于原配置，可在旧设置中按项解除。", "旧设置");
        if (_type == ControlRoomType.Purchase) yield break;
        if (Value("传送") == "公版") yield return ("正在使用公版传送，请切换为茶包版快速拖动。", "传送与识别");
        if (values.Group != null && task == null) yield break;
        if (task == null && values.Personal == null) yield break;
        if (_type == ControlRoomType.Hoeing && task != null)
        {
            var name = Value("玩家名称");
            var uid = Value("玩家 UID");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(uid)) yield return ("请补齐玩家名称和 UID。", "基础设置");
            else if (uid != source.Uid || _room.GameNicknames?.GetValueOrDefault(source.Uid) is { Length: > 0 } expected && expected != name)
                yield return ("玩家名称或 UID 与房间登记不符，请核对。", "基础设置");
            if (Value("角色") == "房主" && task.RouteNotice == null && Value("执行线路") is { Length: > 0 } route
                && values.TaskOptions?.GetValueOrDefault("执行线路") is { } available && !available.Contains(route))
                yield return ("房主执行端缺少所选线路，请核对线路资源。", "组队与线路");
            if (Value("锄地任务服务器") is { Length: > 0 } || Value("线路下载服务器") is { Length: > 0 })
                yield return ("统一服务器地址已覆盖对应任务地址。", "服务器");
        }
        if (Value("仅组队") == "开启") yield break;
        bool groupFight = Value("组级战斗") == "开启" && Value("地图追踪配置") == "开启";
        if (task != null && !groupFight) yield return ("组内战斗配置未生效，当前采用 BGI 全局战斗设置。", "战斗设置");
        var strategy = values.Personal?.Values.GetValueOrDefault("战斗策略") ?? (groupFight ? Value("战斗策略") : values.Defaults.GetValueOrDefault("战斗策略"));
        bool fixedFight = Value("固定联机策略") == "开启";
        if (fixedFight && source.Values.FixedStrategyAvailable) yield break;
        if (fixedFight) yield return ($"缺少固定联机策略，将按原规则回退到{(groupFight ? "本组" : "全局")}策略「{strategy ?? "待核对"}」。", "战斗设置");
        if (strategy is not (null or "" or "根据队伍自动选择" or "自动连招（实验）") && !values.Strategies.Contains(strategy))
            yield return ("未找到战斗策略「" + strategy + "」。", "战斗设置");
    }

    private string CheckMember(RoomExecutionSnapshot source)
    {
        if (IsHolder(source.Uid)) return "无需跟跑配置";
        int count = Issues(source).Count();
        return count == 0 ? "已检查" : $"需核对 {count} 项";
    }

    private async Task CheckAllAsync()
    {
        if (_saving || !_current()) return;
        _saving = true;
        _body.IsEnabled = false;
        var results = new List<RoomExecutionSnapshot>();
        var list = new StackPanel();
        try
        {
            foreach (var member in _room.Members!)
            {
                if (_closed || !_current()) return;
                var uid = member.Uid;
                _status.Text = "正在检查 " + NameOf(uid);
                var item = new StackPanel();
                var memberButton = ActionButton(NameOf(uid) + " · " + uid, () => { Dismiss(); ChangeTarget(uid, _lastGroup.GetValueOrDefault(uid)); });
                memberButton.ContentTemplate = WrappingText;
                memberButton.Margin = new(0, 0, 0, 6);
                item.Children.Add(memberButton);
                try
                {
                    if (IsHolder(uid)) { _checks[uid] = "无需跟跑配置"; item.Children.Add(Hint("无需跟跑配置")); continue; }
                    var result = await _read(new(_room.RoomCode, _type, uid, _lastGroup.GetValueOrDefault(uid)), CancellationToken.None);
                    if (!_current() || result.RoomCode != _room.RoomCode || result.Uid != uid || result.Values.RoomType != _type) return;
                    results.Add(result);
                    _checks[uid] = CheckMember(result);
                    foreach (var issue in Issues(result)) item.Children.Add(Warning(issue.Message));
                    if (item.Children.Count == 1) item.Children.Add(Hint("已检查，未发现需核对项"));
                }
                catch (Exception ex)
                {
                    _checks[uid] = ex.Message.Contains("离线") ? "离线" : "未读取";
                    item.Children.Add(Warning(ex is InvalidOperationException ? ex.Message : "未读取，请检查连接"));
                }
                finally { list.Children.Add(Card(item)); }
            }
            if (_type == ControlRoomType.Hoeing)
            {
                if (results.Count != _room.Members.Count || results.Any(s => TaskOf(s)?.Values.GetValueOrDefault("角色") is not ("房主" or "成员")))
                    list.Children.Add(Warning("有成员尚未确认配置，暂不判断全房角色和人数。"));
                else
                {
                    var tasks = results.Select(s => TaskOf(s)!).ToArray();
                    var hosts = tasks.Where(t => t.Values["角色"] == "房主").ToArray();
                    if (hosts.Length != 1) list.Children.Add(Warning(hosts.Length == 0 ? "未设置房主。" : "有多位成员设置为房主，请核对。"));
                    else if (int.TryParse(hosts[0].Values.GetValueOrDefault("期望人数"), out var count) && count != tasks.Length)
                        list.Children.Add(Warning($"房主期望 {count} 人，登记 {tasks.Length} 人。请核对本批参与名单。"));
                    if (tasks.All(t => t.Values.GetValueOrDefault("仅组队") == "开启")) list.Children.Add(Warning("所有成员均为仅组队，请核对跟跑安排。"));
                }
            }
            RenderRoster();
            _status.Text = "全员检查完成 · " + _checks.Count(x => x.Value == "已检查") + " 人未发现问题";
            Prompt("全员检查", list, ActionButton("完成", Dismiss, true));
        }
        finally { _saving = false; _body.IsEnabled = !IsPrompt; UpdatePreviewButton(); }
    }
}
