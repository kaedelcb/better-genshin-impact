using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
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

    internal static async Task<InstanceIpcEnvelope> ReadAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        var type = InstanceIpcProtocol.GetStringOrNull(request.Data, "roomType");
        var group = InstanceIpcProtocol.GetStringOrNull(request.Data, "groupName");
        if (type is not ("hoeing" or "purchase" or "pot" or "chuansan") || type == "pot" && group != null)
            return InstanceIpcEnvelope.Failure(request, "invalid_room_settings", "房间类型或配置组不适用");
        try
        {
            var global = ConfigService.Config ?? throw new InvalidOperationException();
            var snapshot = group == null ? null : await TaskConfigurationContract.Default.ReadAsync(group, false, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var response = InstanceIpcEnvelope.Response(request, Project(type, group, snapshot, global, Global.UserRoot));
            AppendGlobals(response.Data!, type, global);
            if (request.Data?["receipt"] is JObject query)
                response.Data!["receipt"] = JObject.FromObject(JobRegistry.Instance.ReadRoomWriteReceipt(request.Data, query), InstanceIpcProtocol.Serializer);
            if (PersonalView(request, type, group, Global.UserRoot, snapshot) is { } personal)
                response.Data!["personal"] = JObject.FromObject(personal, InstanceIpcProtocol.Serializer);
            if (ExecutionScope.GetRoomSettingsView() is { } active && active["registration"] == InstanceIpcProtocol.GetStringOrNull(request.Data, "registration")
                && active["uid"] == InstanceIpcProtocol.GetStringOrNull(request.Data, "uid") && active["group"] == (group ?? ""))
            {
                active.Remove("registration");
                active.Remove("uid");
                active.Remove("group");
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

    internal static object Project(string type, string? group, TaskConfigurationContract.Snapshot? snapshot, AllConfig global, string userRoot)
    {
        var fight = global.AutoFightConfig;
        var hoeing = global.AutoHoeingConfig;
        var pathing = global.PathingConditionConfig;
        var taskRows = new List<object>();
        var groupValues = new Dictionary<string, string>();
        PathingPartyConfig? partyConfig = null;
        var routeOptions = type == "hoeing" && snapshot != null ? RouteOptions(userRoot) : null;
        if (snapshot != null)
        {
            var raw = snapshot.Document.ToString(Newtonsoft.Json.Formatting.None);
            var config = ScriptGroup.FromJson(raw);
            var party = partyConfig = config.Config.PathingConfig;
            groupValues = new()
            {
                ["地图追踪配置"] = On(party.Enabled), ["组级战斗"] = On(party.AutoFightEnabled),
                ["战斗策略"] = party.AutoFightConfig.StrategyName, ["自动吃药"] = On(party.AutoEatEnabled),
                ["回血时机"] = Timing(party.RecoverTiming), ["赶路角色"] = party.HurryOnAvatar,
                ["赶路模式"] = party.TravelMode, ["删除战后等待"] = On(party.QuicklySkip),
                ["简易等待（毫秒）"] = party.CombatScriptEndDelayMs.ToString(),
                ["战后光柱拾取"] = On(party.AutoFightConfig.PickDropsAfterFightEnabled),
                ["光柱拾取（秒）"] = party.AutoFightConfig.PickDropsAfterFightSeconds.ToString(),
                ["游泳检测"] = On(party.AutoFightConfig.SwimmingEnabled)
            };
            foreach (var field in GroupFields.Where(f => !groupValues.ContainsKey(f.Label)))
            {
                object owner = DetectionField(field.Key) ? party.AutoFightConfig.FinishDetectConfig : FightField(field.Key) ? party.AutoFightConfig : party;
                groupValues[field.Label] = GlobalValue(field, owner);
            }
            foreach (var entry in snapshot.Tasks)
            {
                var project = config.Projects[entry.LegacyIndex!.Value - 1];
                if (project.Type != "SoloTask" || !Relevant(type, project.Name)) continue;
                var values = type == "purchase" ? PurchaseValues(project.SoloTaskSettingsObject) : HoeingValues(project.SoloTaskSettingsObject);
                if (type == "chuansan") values = ChuanSanTaskFields.ToDictionary(f => f.Label, f => values[f.Label]);
                if (routeOptions != null) AppendRouteValues(project.SoloTaskSettingsObject, values, routeOptions);
                taskRows.Add(new { entry.TaskId, entry.Name, Index = entry.LegacyIndex, Enabled = entry.Enabled && project.RunNum > 0, Values = values });
            }
        }
        var strategies = Path.Combine(userRoot, "AutoFight");
        var files = StrategyFiles(strategies);
        var defaults = new Dictionary<string, string>
        {
            ["地图匹配"] = pathing.MapMatchingMethod, ["回血时机"] = Timing(pathing.RecoverTiming),
            ["自动吃药"] = On(pathing.AutoEatEnabled), ["传送"] = global.TpConfig.UseOfficialTeleport ? "公版" : "快速拖动",
            ["传送操作间隔（毫秒）"] = global.TpConfig.TeleportOperationDelayMilliseconds.ToString(),
            ["战斗策略"] = fight.StrategyName, ["战斗超时（秒）"] = fight.Timeout.ToString()
        };
        if (type != "purchase")
        {
            defaults["联机队伍"] = hoeing.MultiplayerPartyName;
            defaults["联机起始角色"] = hoeing.MultiplayerStartAvatarName;
            defaults["拾取方式"] = hoeing.PickupMode;
            defaults["拾取延迟（毫秒）"] = hoeing.PickupDelay.ToString();
            defaults["固定联机策略"] = On(hoeing.MultiplayerUseFixedFightStrategy);
        }
        if (type == "pot") defaults["单人队伍"] = hoeing.PartyName;
        if (type == "hoeing")
        {
            defaults["联机战斗超时（秒）"] = hoeing.FightTimeoutSeconds.ToString();
            defaults["集合点距离"] = hoeing.SyncPointMinDistance.ToString();
            defaults["万叶精接近步数"] = hoeing.KazuhaSecondApproachMaxSteps.ToString();
        }
        var groupOptions = Options(GroupFields, files);
        if (partyConfig != null)
        {
            groupOptions["茶包赶路角色"] = partyConfig.TeapotHurryOnAvatarList.ToArray();
            groupOptions["新版赶路角色"] = partyConfig.NewHurryOnAvatarList.ToArray();
            groupOptions["接力角色"] = partyConfig.TeapotRelayAvatarList.ToArray();
        }
        var taskOptions = Options(type == "purchase" ? PurchaseFields : type == "chuansan" ? ChuanSanTaskFields : HoeingFields, files);
        if (type == "hoeing") taskOptions["执行线路"] = RouteChoices(userRoot);
        if (routeOptions != null) foreach (var (key, options) in routeOptions) taskOptions[key] = options;
        return new { RoomType = type, Group = group, Revision = snapshot?.Revision, Tasks = taskRows, GroupValues = groupValues,
            Defaults = defaults, Strategies = files, FixedStrategyAvailable = File.Exists(Path.Combine(strategies, "联机战斗策略.txt")),
            GroupOptions = groupOptions, TaskOptions = taskOptions };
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
            ["联机队伍"] = task.PartyName, ["联机起始角色"] = task.StartAvatarName, ["主号先跑路线"] = task.P1EndingRoute,
            ["普通额外路线"] = On(task.RunExtra), ["至冬罐罐路线"] = On(task.RunExtraSnezhnaya),
            ["拾取匹配阈值"] = task.Pickup.MatchThreshold.ToString("F2"), ["空扫等待（毫秒）"] = task.Pickup.ScanDelayMs.ToString(),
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
                string text => text, int or long or double => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!, _ => "未单独设置"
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
