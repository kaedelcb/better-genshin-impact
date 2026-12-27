using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.ViewModel.Pages.View;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

// 只投影执行参数。不能将原组、全局配置、脚本内容或本机绝对路径转发到房间。
internal static partial class RoomExecutionSettings
{
    internal static void NotifyChanged()
    {
        if (System.Windows.Application.Current is not App && !ExternalInterfaceEventHub.Instance.HasSubscribers) return;
        try { ExternalInterfaceEventHub.Instance.Publish(ExternalInterfaceEventNames.RoomSettingsChanged, new { }); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("执行设置更新通知未送达：" + ex.Message); }
    }

    private static bool IsEditor(JObject? data, string? type) => type == "hoeing"
        && data?["editor"] is { Type: JTokenType.Boolean } flag && flag.Value<bool>();

    internal static async Task<InstanceIpcEnvelope> ReadAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        var type = InstanceIpcProtocol.GetStringOrNull(request.Data, "roomType");
        var group = InstanceIpcProtocol.GetStringOrNull(request.Data, "groupName");
        if (type is not ("hoeing" or "purchase" or "pot" or "chuansan") || type == "pot" && group != null
            || request.Data?["editor"] is { Type: not (JTokenType.Boolean or JTokenType.Null) })
            return InstanceIpcEnvelope.Failure(request, "invalid_room_settings", "房间类型或配置组不适用");
        try
        {
            var global = ConfigService.Config ?? throw new InvalidOperationException();
            var snapshot = group == null ? null : await TaskConfigurationContract.Default.ReadAsync(group, false, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var editor = IsEditor(request.Data, type);
            var response = InstanceIpcEnvelope.Response(request, Project(type, group, snapshot, global, Global.UserRoot, editor));
            AppendGlobals(response.Data!, type, global, editor);
            if (request.Data?["receipt"] is JObject query)
                response.Data!["receipt"] = JObject.FromObject(JobRegistry.Instance.ReadRoomWriteReceipt(request.Data, query), InstanceIpcProtocol.Serializer);
            if (PersonalView(request, type, group, Global.UserRoot, snapshot) is { } personal)
            {
                var data = JObject.FromObject(personal, InstanceIpcProtocol.Serializer);
                if (data["values"] is JObject values)
                    foreach (var field in values.Properties().Where(p => p.Value.Type == JTokenType.String))
                        field.Value = ProjectText(field.Value.ToString());
                response.Data!["personal"] = data;
            }
            if (ExecutionScope.GetRoomSettingsView() is { } active && active["registration"] == InstanceIpcProtocol.GetStringOrNull(request.Data, "registration")
                && active["uid"] == InstanceIpcProtocol.GetStringOrNull(request.Data, "uid") && active["group"] == (group ?? ""))
            {
                active.Remove("registration");
                active.Remove("uid");
                active.Remove("group");
                if (active.TryGetValue("当前线路", out var selected)) active["当前线路"] = ProjectText(selected);
                response.Data!["running"] = JObject.FromObject(active);
            }
            return response;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or Newtonsoft.Json.JsonException or System.Text.Json.JsonException or FormatException or OverflowException)
        {
            return InstanceIpcEnvelope.Failure(request, "room_settings_read_failed", "目标配置或资源无法读取，请核对绑定和文件状态");
        }
    }

    internal static object Project(string type, string? group, TaskConfigurationContract.Snapshot? snapshot, AllConfig global, string userRoot, bool editor = false)
    {
        editor &= type == "hoeing";
        var fight = global.AutoFightConfig;
        var hoeing = global.AutoHoeingConfig;
        var pathing = global.PathingConditionConfig;
        var taskRows = new List<object>();
        var groupValues = new Dictionary<string, string>();
        var groupFields = editor ? EditorGroupFields : GroupFields;
        PathingPartyConfig? partyConfig = null;
        var routeOptions = type == "hoeing" && snapshot != null ? RouteOptions(userRoot, editor) : null;
        if (snapshot != null)
        {
            var raw = snapshot.Document.ToString(Newtonsoft.Json.Formatting.None);
            var config = ScriptGroup.FromJson(raw);
            var party = partyConfig = config.Config.PathingConfig;
            foreach (var field in groupFields)
            {
                object owner = GroupDetection(field) ? party.AutoFightConfig.FinishDetectConfig : GroupFight(field) ? party.AutoFightConfig : party;
                groupValues[field.Label] = ProjectText(GlobalValue(field, owner));
            }
            if (!editor) groupValues["赶路角色"] = ProjectText(party.HurryOnAvatar);
            foreach (var entry in snapshot.Tasks)
            {
                var project = config.Projects[entry.LegacyIndex!.Value - 1];
                if (project.Type != "SoloTask" || !Relevant(type, project.Name)) continue;
                var settings = project.SoloTaskSettingsObject;
                var enabled = entry.Enabled && project.RunNum > 0;
                if (editor)
                {
                    var vm = HoeingEditor(settings, hoeing);
                    var values = EditorValues(vm, settings, hoeing);
                    AppendRouteValues(settings, values, routeOptions!, hoeing);
                    var missing = EditorTaskFields.Where(f => settings?.ContainsKey(f.Key) != true).Select(f => f.Label).ToArray();
                    taskRows.Add(new { entry.TaskId, entry.Name, Index = entry.LegacyIndex, Enabled = enabled, Values = values,
                        Missing = missing, NewTask = settings is null or { Count: 0 }, RouteNotice = RouteNotice(vm) });
                    continue;
                }
                var legacy = type == "purchase" ? PurchaseValues(settings) : HoeingValues(settings);
                if (type == "chuansan") legacy = ChuanSanTaskFields.ToDictionary(f => f.Label, f => legacy[f.Label]);
                if (routeOptions != null) AppendRouteValues(settings, legacy, routeOptions);
                taskRows.Add(new { entry.TaskId, entry.Name, Index = entry.LegacyIndex, Enabled = enabled, Values = legacy });
            }
        }
        var strategies = Path.Combine(userRoot, "AutoFight");
        var files = StrategyFiles(strategies);
        var defaults = new Dictionary<string, string>
        {
            ["地图匹配"] = ProjectText(pathing.MapMatchingMethod), ["回血时机"] = Timing(pathing.RecoverTiming),
            ["自动吃药"] = On(pathing.AutoEatEnabled), ["传送"] = global.TpConfig.UseOfficialTeleport ? "公版" : "快速拖动",
            ["传送操作间隔（毫秒）"] = global.TpConfig.TeleportOperationDelayMilliseconds.ToString(),
            ["战斗策略"] = ProjectText(fight.StrategyName), ["战斗超时（秒）"] = fight.Timeout.ToString()
        };
        if (type != "purchase")
        {
            defaults["联机队伍"] = ProjectText(hoeing.MultiplayerPartyName);
            defaults["联机起始角色"] = ProjectText(hoeing.MultiplayerStartAvatarName);
            defaults["拾取方式"] = ProjectText(hoeing.PickupMode);
            defaults["拾取延迟（毫秒）"] = hoeing.PickupDelay.ToString();
            defaults["固定联机策略"] = On(hoeing.MultiplayerUseFixedFightStrategy);
        }
        if (type == "pot") defaults["单人队伍"] = ProjectText(hoeing.PartyName);
        if (type == "hoeing")
        {
            defaults["联机战斗超时（秒）"] = hoeing.FightTimeoutSeconds.ToString();
            defaults["集合点距离"] = hoeing.SyncPointMinDistance.ToString();
            defaults["万叶精接近步数"] = hoeing.KazuhaSecondApproachMaxSteps.ToString();
        }
        var groupOptions = Options(groupFields, files);
        if (!editor && partyConfig != null)
        {
            groupOptions["茶包赶路角色"] = partyConfig.TeapotHurryOnAvatarList.ToArray();
            groupOptions["新版赶路角色"] = partyConfig.NewHurryOnAvatarList.ToArray();
            groupOptions["接力角色"] = partyConfig.TeapotRelayAvatarList.ToArray();
        }
        var taskOptions = Options(editor ? EditorTaskFields : type == "purchase" ? PurchaseFields : type == "chuansan" ? ChuanSanTaskFields : HoeingFields, files);
        if (type == "hoeing" && !editor) taskOptions["执行线路"] = RouteChoices(userRoot);
        if (routeOptions != null) foreach (var (key, options) in routeOptions) taskOptions[key] = options;
        return new { RoomType = type, Group = group, Revision = snapshot?.Revision, Tasks = taskRows, GroupValues = groupValues,
            Defaults = defaults, Strategies = files, FixedStrategyAvailable = File.Exists(Path.Combine(strategies, "联机战斗策略.txt")),
            GroupOptions = groupOptions, TaskOptions = taskOptions };
    }

    private const string HiddenPath = "自定义路径 · 请在本机核对";
    private static bool LocalPath(string text) => Path.IsPathRooted(text.Trim())
        || Regex.IsMatch(text, @"(?:^|[^A-Za-z])(?:[A-Za-z]:[\\/]|file:/)|\\\\|(?:^|[\s,，;；：])[\\/]", RegexOptions.IgnoreCase);
    private static string ProjectText(string? text) => string.IsNullOrEmpty(text) ? "" : LocalPath(text) ? HiddenPath : text;

    private static MultiplayerHoeingSettingsViewModel HoeingEditor(Dictionary<string, object?>? settings, AutoHoeingConfig defaults)
    {
        var names = HoeingFields.Single(f => f.Key == "groupIndex").Choices!;
        var index = defaults.GroupIndex;
        var scalars = settings?.Where(p => p.Value is null or bool or string or int or long or double).ToDictionary(p => p.Key, p => p.Value);
        return new(scalars ?? [], defaults, names, names[index >= 1 && index <= names.Length ? index - 1 : 0]);
    }

    private static Dictionary<string, string> EditorValues(MultiplayerHoeingSettingsViewModel vm, Dictionary<string, object?>? settings, AutoHoeingConfig defaults)
    {
        var values = new Dictionary<string, string> { ["联机模式"] = On(vm.MultiplayerEnabled) };
        foreach (var field in EditorTaskFields)
        {
            // 原页面的房主/成员超时共用同一键，角色和仅组队也沿用原页面的旧键兼容逻辑。
            var value = field.Key switch
            {
                "multiplayerRole" => vm.IsHost ? "房主" : "成员",
                "partyTimeoutSeconds" => vm.IsHost ? vm.HostPartyTimeoutSeconds : vm.MemberPartyTimeoutSeconds,
                "partyTimeoutAction" => vm.PartyTimeoutAction is 0 or 1 ? field.Choices![vm.PartyTimeoutAction] : vm.PartyTimeoutAction.ToString(CultureInfo.InvariantCulture),
                "selectedBuiltinRoute" => settings?.GetValueOrDefault(field.Key) as string ?? defaults.SelectedBuiltinRoute,
                "coordinatorServerUrl" => ProjectAddress(vm.CoordinatorServerUrl),
                "routeDownloadUrl" => ProjectAddress(vm.RouteDownloadUrl),
                _ => GlobalValue(field, vm)
            };
            if (field.Decimal && double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out var number))
                value = number.ToString(CultureInfo.InvariantCulture);
            values[field.Label] = ProjectText(value);
        }
        return values;
    }

    private static string[] RouteChoices(string userRoot)
    {
        static IEnumerable<string> Folders(string root, string prefix) => Directory.Exists(root) && !File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)
            ? Directory.EnumerateDirectories(root).Where(path => !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                .Select(path => prefix + Path.GetFileName(path)) : [];
        return Folders(Path.Combine(userRoot, "AutoHoeingRoutes", "current", "builtin"), "")
            .Concat(Folders(Path.Combine(userRoot, "AutoHoeingLocalRoutes"), "local/")).Order(StringComparer.Ordinal).ToArray();
    }

    private static string?[] StrategyFiles(string strategies)
    {
        return Directory.Exists(strategies) && !File.GetAttributes(strategies).HasFlag(FileAttributes.ReparsePoint)
            ? Directory.EnumerateFiles(strategies, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 12
            }).Where(file => Path.GetExtension(file).ToLowerInvariant() is ".txt" or ".json")
            .Select(file => Path.ChangeExtension(Path.GetRelativePath(strategies, file), null)).OrderBy(name => name).ToArray() : [];
    }

    private static bool Relevant(string type, string name) => type == "purchase"
        ? name == AutoArtifactsGroupPurchasingTask.TaskName : name is "锄地一条龙（联机）" or "锄地一条龙";

    private static Dictionary<string, string> PurchaseValues(Dictionary<string, object?>? settings)
    {
        var task = ArtifactsGroupPurchasingSettings.Read(settings);
        return new()
        {
            ["联机队伍"] = ProjectText(task.PartyName), ["联机起始角色"] = ProjectText(task.StartAvatarName), ["主号先跑路线"] = ProjectText(task.P1EndingRoute),
            ["普通额外路线"] = On(task.RunExtra), ["至冬罐罐路线"] = On(task.RunExtraSnezhnaya),
            ["拾取匹配阈值"] = task.Pickup.MatchThreshold.ToString("F2", CultureInfo.InvariantCulture), ["空扫等待（毫秒）"] = task.Pickup.ScanDelayMs.ToString(),
            ["按 F 后等待（毫秒）"] = task.Pickup.InteractionDelayMs.ToString()
        };
    }

    private static Dictionary<string, string> HoeingValues(Dictionary<string, object?>? settings)
    {
        var result = new Dictionary<string, string>();
        foreach (var field in HoeingFields)
        {
            var value = settings?.GetValueOrDefault(field.Key);
            result[field.Label] = value switch
            {
                bool flag => On(flag), "host" when field.Key == "multiplayerRole" => "房主", "member" when field.Key == "multiplayerRole" => "成员",
                0 or 0L when field.Key == "partyTimeoutAction" => "结束任务", 1 or 1L when field.Key == "partyTimeoutAction" => "现有人数开始",
                "random" when field.Key == "memberJoinMode" => "随机加入", "byHostName" when field.Key == "memberJoinMode" => "指定房主",
                string text => ProjectText(text), int or long or double => Convert.ToString(value, CultureInfo.InvariantCulture)!, _ => "未单独设置"
            };
        }
        return result;
    }

    private static string On(bool value) => value ? "开启" : "关闭";
    private static string Timing(RecoverTiming value) => value switch
    {
        RecoverTiming.AnyWaypoint => "任何路径点", RecoverTiming.OnlyTeleport => "仅传送点", RecoverTiming.Never => "不回复", _ => "未知"
    };
}
