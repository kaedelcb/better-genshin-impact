using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.ViewModel.Pages;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

internal static partial class RoomExecutionSettings
{
    private sealed record Field(string Key, string Label, string[]? Choices = null, double? Min = null, double? Max = null,
        bool Decimal = false, bool Flag = false);
    private static readonly string[] Switch = ["开启", "关闭"];
    private static readonly Field[] HoeingFields =
    [
        new("multiplayerEnabled", "联机模式", Flag: true), new("multiplayerRole", "角色", ["房主", "成员"]),
        new("standbyOnly", "仅组队", Flag: true), new("multiplayerPartyName", "联机队伍"),
        new("multiplayerStartAvatarName", "联机起始角色"), new("multiplayerUseFixedFightStrategy", "固定联机策略", Flag: true),
        new("fightTimeoutSeconds", "联机战斗超时（秒）", Min: 1, Max: 86400), new("syncPointMinDistance", "集合点距离", Min: 0, Decimal: true),
        new("fightExtraWaitSeconds", "战斗额外等待（秒）", Min: 0, Max: 86400),
        new("rejoinMaxWaitSeconds", "重新加入或复苏额外等待（秒）", Min: 0, Max: 86400),
        new("groupIndex", "路径组", ["路径组一", "路径组二", "路径组三", "路径组四", "路径组五", "路径组六", "路径组七", "路径组八", "路径组九", "路径组十"]),
        new("priorityTags", "优先标签"), new("excludeTags", "排除标签"), new("targetMonsters", "目标怪物"),
        new("targetEliteNum", "目标精英数量", Min: 0), new("targetMonsterNum", "目标小怪数量", Min: 0),
        new("disableSelfOptimization", "关闭自优化", Flag: true), new("efficiencyIndex", "效率系数", Min: 0, Decimal: true),
        new("curiosityFactor", "好奇系数", Min: 0, Max: 1, Decimal: true), new("ignoreRate", "小怪与精英忽略比例", Min: 0),
        new("kazuhaReturnZeroCoordStableRetryCount", "零坐标稳定重试次数", Min: 0),
        .. Enumerable.Range(1, 10).Select(i => new Field($"tagsForGroup{i}", $"路径组{i}标签")),
        new("kazuhaSecondApproachMaxSteps", "万叶精接近步数", Min: 1, Max: 30), new("pickupDelay", "拾取延迟（毫秒）", Min: 0),
        new("partyTimeoutSeconds", "组队超时（秒）", Min: 1, Max: 86400), new("multiWorldEnabled", "多世界", Flag: true),
        new("multiWorldCount", "轮数", Min: 1, Max: 4), new("enableKazuhaSync", "万叶聚物", Flag: true),
        new("enablePickupStop", "拾取停止", Flag: true), new("enableExpCapStop", "经验停止", Flag: true), new("autoUpdateRoutes", "自动更新线路", Flag: true),
        new("partyTimeoutAction", "组队超时动作", ["结束任务", "现有人数开始"]),
        new("startRouteIndex", "起始线路", Min: 0), new("routeFilterKeywords", "线路过滤关键词"), new("routeRetryModeKeywords", "线路重试关键词"),
        new("kazuhaSyncWaitSeconds", "聚物后停留（秒）", Min: 0, Max: 30), new("kazuhaSyncTimeoutSeconds", "聚物总超时（秒）", Min: 5, Max: 120),
        new("kazuhaWaitSkillCdSeconds", "技能等待（秒）", Min: 3, Max: 10), new("fastSyncPointEnabled", "快速抢报", Flag: true),
        new("fastSyncPathingDistance", "抢报距离（米）", Min: 5, Max: 30, Decimal: true), new("fastSyncTeleportLoadingDelayMs", "传送抢报延迟（毫秒）", Min: 0, Max: 3000),
        new("sharedFightEndQuorumEnabled", "共享战斗结束", Flag: true), new("sharedFightEndQuorumRatio", "结束比例", Min: 0, Max: 1, Decimal: true),
        new("enableMutualWaitCollectiveSkip", "集体互等跳过", Flag: true), new("mutualWaitMinWaitersRatio", "互等比例", Min: .01, Max: 1, Decimal: true),
        new("mutualWaitStableSeconds", "互等稳定（秒）", Min: 5), new("maxConsecutiveCollectiveSkips", "连续集体跳过上限", Min: 1),
        new("enableRouteAnchor", "线路边界同步", Flag: true), new("lagSegmentThreshold", "落后追赶段数", Min: 1, Max: 3),
        new("expCapDetectAllExp", "检测全部经验", Flag: true), new("hoeingGuardMode", "锄地守护", Flag: true),
        new("guardUnexecutedRouteThreshold", "未执行线路阈值", Min: 1), new("roomWhitelist", "白名单顺序"),
        new("findFInterval", "查找 F 间隔（毫秒）", Min: 1), new("rollingDelay", "滚动延迟（毫秒）", Min: 0), new("scrollCycle", "滚动周期（毫秒）", Min: 1),
        new("pickupMode", "拾取方式", ["模板匹配拾取狗粮和怪物材料", "模板匹配仅拾取狗粮", "BGI原版拾取", "不拾取"]),
        new("useRouteRelatedMaterialsOnly", "仅线路相关材料", Flag: true),
        new("debugMode", "调试模式（跳过线路一致性校验）", Flag: true), new("useFixedDebugRoutes", "固定线路模式", Flag: true),
        new("selectedBuiltinRoute", "执行线路"), new("memberJoinMode", "加入方式", ["随机加入", "指定房主"]),
        new("targetHostName", "指定房主名称"), new("kazuhaReturnAbnormalCoordThreshold", "回点异常坐标阈值", Min: 0, Decimal: true),
        new("kazuhaReturnReseedRetryCount", "回点重识别次数", Min: 0), new("kazuhaReturnPreDistanceZeroRetryTimeoutMs", "零坐标重试窗口（毫秒）", Min: 0),
        .. Enumerable.Range(1, 4).SelectMany(i => new Field[] { new($"medicineFoodSlot{i}", $"食物{i}槽位", Min: 1, Max: 4),
            new($"medicineFoodPeriod{i}", $"食物{i}周期", Min: 0), new($"medicineFoodRouteKeywords{i}", $"食物{i}线路关键词") })
    ];
    private static Field[] ChuanSanTaskFields => HoeingFields.Where(f => PersonalHoeing.Contains(f)
        || Mistletoe.Shared.RoomExecutionRules.For("chuansan").Any(r => r.Key == f.Key)
        || f.Key.StartsWith("medicineFood", StringComparison.Ordinal) || f.Key.StartsWith("kazuhaReturn", StringComparison.Ordinal)).ToArray();
    private static readonly Field[] PurchaseFields =
    [
        new("partyName", "联机队伍"), new("startAvatarName", "联机起始角色"), new("p1EndingRoute", "主号先跑路线", ArtifactsGroupPurchasingSettings.P1Routes),
        new("runExtra", "普通额外路线", Flag: true), new("runExtraSnezhnaya", "至冬罐罐路线", Flag: true),
        .. ArtifactsGroupPurchasingPickupSettings.Options.Select(x => new Field(x.Name, x.Label, Min: x.Minimum, Max: x.Maximum, Decimal: x.Decimals > 0))
    ];
    private static readonly Field[] GroupFields =
    [
        new("enabled", "地图追踪配置", Flag: true), new("autoFightEnabled", "组级战斗", Flag: true), new("strategyName", "战斗策略"),
        new("autoEatEnabled", "自动吃药", Flag: true), new("recoverTiming", "回血时机", ["任何路径点", "仅传送点", "不回复"]),
        new("travelMode", "赶路模式", ["精准靠近", "连续赶路"]), new("quicklySkip", "删除战后等待", Flag: true),
        new("combatScriptEndDelayMs", "简易等待（毫秒）", Min: 0), new("pickDropsAfterFightEnabled", "战后光柱拾取", Flag: true),
        new("pickDropsAfterFightSeconds", "光柱拾取（秒）", Min: 0), new("swimmingEnabled", "游泳检测", Flag: true),
        new("mainAvatarIndex", "主角色位置", ["", "1", "2", "3", "4"]), new("guardianAvatarIndex", "盾辅位置", ["", "1", "2", "3", "4"]),
        new("recoverAvatarIndex", "回血角色位置", ["", "1", "2", "3", "4"]), new("guardianElementalSkillLongPress", "长按开盾", Flag: true),
        new("guardianElementalSkillSecondInterval", "开盾间隔（秒）"), new("useGadgetIntervalMs", "小道具间隔（毫秒）", Min: 0),
        new("redBloodSwitchOnly", "红血仅切角色", Flag: true), new("useNewHurrySystem", "新版赶路", Flag: true),
        new("teapotHurryOnAvatar", "茶包赶路角色"), new("newHurryOnAvatar", "新版赶路角色"), new("teapotRelayAvatar", "接力角色"),
        new("approachStopDistance", "停止赶路距离", Min: 0, Decimal: true), new("mwkFlyJumpDistance", "玛薇卡挑飞距离", Min: 0),
        new("distance", "新版赶路触发距离（米）", Min: 0, Max: 10000), new("switchToWalkEnabled", "接近时切步行", Flag: true),
        new("mwkFlyEnabled", "玛薇卡飞行", Flag: true), new("mwkJumpFlyDistance", "玛薇卡跳飞距离（米）", Min: 1),
        new("mwkJumpFlyIntervalSeconds", "玛薇卡跳飞间隔（秒）", Min: 0, Decimal: true), new("mwkDisableSprintEnabled", "骑行禁用冲刺", Flag: true),
        new("mwkJumpFlySprintCount", "跳飞前额外冲刺次数", Min: 0),
        .. new[] { ("Mavuika", "玛薇卡"), ("Varesa", "瓦雷莎"), ("Xilonen", "希诺宁"), ("Anastasya", "安娜丝塔夏") }
            .SelectMany(x => new Field[] { new($"teapot{x.Item1}Distance", $"{x.Item2}赶路触发距离（米）", Min: 0),
                new($"teapot{x.Item1}ArrivalDistance", $"{x.Item2}到点距离（米）", Min: 1) }),
        new("mwkJumpFlyEnabled", "玛薇卡跳飞", Flag: true), new("autoPickEnabled", "自动拾取", Flag: true),
        new("fightFinishDetectEnabled", "检测战斗结束", Flag: true), new("actionSchedulerByCd", "技能 CD 调度"),
        new("autoCombatEq", "自动战斗技能", Flag: true), new("teamNames", "战斗角色"),
        new("countryName", "策略国家", ["自动", "挪德卡莱", "纳塔", "枫丹", "须弥", "稻妻", "璃月", "蒙德", "精英", "小怪"]),
        new("onlyPickEliteDropsMode", "精英掉落规则", ["Closed", "AllowAutoPickupForNonElite", "DisableAutoPickupForNonElite"]),
        new("fastCheckEnabled", "快速检查战斗结束", Flag: true), new("fastCheckParams", "快速检查参数"),
        new("rotateFindEnemyEnabled", "旋转寻敌", Flag: true), new("returnToFightPointEnabled", "战斗中回点", Flag: true),
        new("fightWaitNotEndTime", "开战后暂不判定结束（毫秒）", Min: 0), new("fastCheckDelay", "快速检查延时（秒）", Min: 0, Decimal: true),
        new("returnToFightPointIntervalMs", "回点间隔（毫秒）", Min: 0), new("returnToFightPointTriggerDistance", "回点触发距离（米）", Min: .01, Max: 150, Decimal: true),
        new("returnToFightPointStopDistance", "回点停止距离（米）", Min: 0, Max: 150, Decimal: true),
        new("returnToFightPointTimeTriggerEnabled", "定时回点", Flag: true), new("returnToFightPointTimeTriggerSeconds", "定时回点间隔（秒）", Min: 1),
        new("rotaryFactor", "旋转寻敌系数", Min: 1), new("goDistance", "索敌距离", Min: 0)
    ];

    private static bool FightField(string key) => key is "strategyName" or "pickDropsAfterFightEnabled" or "pickDropsAfterFightSeconds"
        or "swimmingEnabled" or "fightFinishDetectEnabled" or "actionSchedulerByCd" or "autoCombatEq" or "teamNames" or "onlyPickEliteDropsMode" or "countryName";
    private static bool DetectionField(string key) => key is "fastCheckEnabled" or "fastCheckParams" or "rotateFindEnemyEnabled"
        or "fightWaitNotEndTime" or "fastCheckDelay" or "rotaryFactor" or "goDistance" || key.StartsWith("returnToFightPoint", StringComparison.Ordinal);

    private static Dictionary<string, string[]> Options(IEnumerable<Field> fields, string?[] strategies) => fields.ToDictionary(f => f.Label,
        f => f.Key == "strategyName" ? new[] { "根据队伍自动选择" }.Concat(strategies.OfType<string>()).Distinct().ToArray()
            : f.Flag ? Switch : f.Choices ?? []);

    private static JToken ParseValue(Field field, string text, string userRoot)
    {
        if (text.Length > 1024 || text.Any(char.IsControl)) throw new InvalidDataException("参数格式无效");
        if (field.Flag) return text switch { "开启" => true, "关闭" => false, _ => throw new InvalidDataException("开关值无效") };
        if (field.Choices != null)
        {
            var index = Array.IndexOf(field.Choices, text);
            if (index < 0) throw new InvalidDataException("选项无效");
            if (field.Key == "multiplayerRole") return index == 0 ? "host" : "member";
            if (field.Key == "memberJoinMode") return index == 0 ? "random" : "byHostName";
            if (field.Key == "countryName") return new JArray(text);
            if (field.Key == "mode") return index;
            if (field.Key is "recoverTiming" or "partyTimeoutAction") return index;
        }
        if (field.Key == "selectedBuiltinRoute" && !RouteChoices(userRoot).Contains(text))
            throw new InvalidDataException("目标执行端没有此线路");
        if (field.Key == "guardianElementalSkillSecondInterval" && text.Length > 0 &&
            (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var interval) || !double.IsFinite(interval) || interval < 0))
            throw new InvalidDataException("开盾间隔无效");
        if (field.Key == "strategyName" && text != "根据队伍自动选择")
        {
            var root = Path.Combine(userRoot, "AutoFight");
            if (Path.IsPathRooted(text) || text.Split('/', '\\').Any(part => part is "" or "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                || !StrategyFiles(root).Contains(text, StringComparer.Ordinal))
                throw new InvalidDataException("目标执行端没有此策略");
        }
        if (field.Min is { } min)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)
                || value < min || value > (field.Max ?? int.MaxValue) || !field.Decimal && value != Math.Truncate(value))
                throw new InvalidDataException(field.Label + "超出允许范围");
            if (field.Key == "pickupMatchThreshold" && Math.Round(value, 2) != value) throw new InvalidDataException("拾取阈值最多两位小数");
            return field.Decimal ? new JValue(value) : new JValue((int)value);
        }
        return text;
    }

    internal static bool AddNativeTask(TaskConfigurationContract.Snapshot snapshot, string type, string? uid, string? nickname, JObject changes)
    {
        var group = ScriptGroup.FromJson(snapshot.Document.ToString());
        if (group.Projects.Any(p => p.Type == "SoloTask" && Relevant(type, p.Name)))
            throw new InvalidOperationException("已有相应任务，请核对启用状态和顺序");
        var project = ScriptGroupProject.BuildSoloTaskProject(type == "purchase" ? AutoArtifactsGroupPurchasingTask.TaskName : "锄地一条龙（联机）");
        project.Index = group.Projects.Count + 1;
        project.TaskCenterTaskId = Guid.NewGuid().ToString("N");
        project.SoloTaskSettingsObject = new();
        if (type is "hoeing" or "chuansan")
        {
            if (uid is not { Length: > 0 and <= 20 } || !uid.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(nickname)
                || nickname.Length > 64 || nickname.Any(char.IsControl) || changes.Count != 1 || changes["角色"]?.ToString() is not ("房主" or "成员"))
                throw new InvalidDataException("请核对成员身份、游戏昵称和角色");
            project.SoloTaskSettingsObject["playerUid"] = uid;
            project.SoloTaskSettingsObject["playerName"] = nickname;
            project.SoloTaskSettingsObject["multiplayerEnabled"] = true;
            project.SoloTaskSettingsObject["multiplayerRole"] = changes["角色"]!.ToString() == "房主" ? "host" : "member";
            project.SoloTaskSettingsObject["memberJoinMode"] = "random";
        }
        else if (type != "purchase" || changes.Count != 0) throw new InvalidDataException("任务类型或设置无效");
        group.AddProject(project);
        var serialized = JObject.Parse(group.ToJson());
        var projects = (JArray)TaskConfigurationContract.Property(snapshot.Document, "projects")!;
        projects.Add(((JArray)TaskConfigurationContract.Property(serialized, "projects")!).Last!);
        return true;
    }

    internal static bool Patch(TaskConfigurationContract.Snapshot snapshot, string type, string? taskId, JObject changes, string userRoot)
    {
        if (type is not ("hoeing" or "purchase" or "chuansan") || changes.Count is < 1 or > 64) throw new InvalidDataException("设置范围无效");
        var fields = taskId == null ? GroupFields : type == "purchase" ? PurchaseFields : type == "chuansan" ? ChuanSanTaskFields : HoeingFields;
        var root = snapshot.Document;
        var target = taskId == null ? Child(Child(root, "config"), "pathingConfig") : TaskSettings(snapshot, type, taskId);
        var changed = false;
        Dictionary<string, string[]>? routeOptions = null;
        foreach (var property in changes.Properties())
        {
            if (property.Value.Type != JTokenType.String) throw new InvalidDataException("参数类型无效");
            var field = fields.SingleOrDefault(f => f.Label == property.Name);
            if (field == null && type == "hoeing" && taskId != null)
            {
                changed |= PatchRouteValue(target, property.Name, property.Value.ToString(), routeOptions ??= RouteOptions(userRoot));
                continue;
            }
            if (field == null) throw new InvalidDataException("不支持的设置项");
            var value = ParseValue(field, property.Value.Value<string>()!, userRoot);
            var node = taskId == null && FightField(field.Key) ? Child(target, "autoFightConfig") : target;
            if (taskId == null && DetectionField(field.Key)) node = Child(Child(target, "autoFightConfig"), "finishDetectConfig");
            if (field.Key == "selectedBuiltinRoute") changed |= Put(target, "fixedDebugRoutePath", "");
            if (field.Key is "teapotHurryOnAvatar" or "newHurryOnAvatar" or "teapotRelayAvatar")
            {
                var party = System.Text.Json.JsonSerializer.Deserialize<PathingPartyConfig>(target.ToString(), ConfigService.JsonOptions)!;
                var allowed = field.Key == "teapotHurryOnAvatar" ? party.TeapotHurryOnAvatarList : field.Key == "newHurryOnAvatar" ? party.NewHurryOnAvatarList : party.TeapotRelayAvatarList;
                if (!allowed.Contains(value.ToString())) throw new InvalidDataException("赶路角色与当前系统不匹配");
            }
            changed |= Put(node, field.Key, value);
            if (field.Key == "recoverTiming") changed |= Put(node, "onlyInTeleportRecover", value.Value<int>() == (int)RecoverTiming.OnlyTeleport);
        }
        return changed;
    }

    private static JObject TaskSettings(TaskConfigurationContract.Snapshot snapshot, string type, string id)
    {
        var entry = snapshot.Tasks.SingleOrDefault(t => t.TaskId == id) ?? throw new InvalidDataException("任务已改变");
        var project = (JObject)((JArray)TaskConfigurationContract.Property(snapshot.Document, "projects")!)[entry.LegacyIndex!.Value - 1];
        if (TaskConfigurationContract.Property(project, "type")?.ToString() != "SoloTask" || !Relevant(type, entry.Name))
            throw new InvalidDataException("任务与房间类型不符");
        return Child(project, "soloTaskSettingsObject");
    }

    private static JObject Child(JObject node, string key)
    {
        var value = TaskConfigurationContract.Property(node, key);
        if (value is JObject obj) return obj;
        if (value != null && value.Type != JTokenType.Null) throw new InvalidDataException("配置结构无效");
        var result = new JObject();
        Put(node, key, result);
        return result;
    }

    private static bool Put(JObject node, string key, JToken value)
    {
        var prop = node.Properties().SingleOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
        if (JToken.DeepEquals(prop?.Value, value)) return false;
        node[prop?.Name ?? key] = value;
        return true;
    }

    internal static async Task<InstanceIpcEnvelope> WriteAsync(InstanceIpcEnvelope request, Func<bool> current,
        IReadOnlyList<ScriptGroup>? isolatedGroups = null)
    {
        var data = request.Data;
        var group = InstanceIpcProtocol.GetStringOrNull(data, "groupName");
        var type = InstanceIpcProtocol.GetStringOrNull(data, "roomType");
        var revision = InstanceIpcProtocol.GetStringOrNull(data, "expectedConfigRevision");
        var taskId = InstanceIpcProtocol.GetStringOrNull(data, "taskId");
        if (data?["scope"]?.ToString() == "global")
        {
            if (type == null || revision == null || data["changes"] is not JObject globalChanges || taskId != null
                || data["expiresAtUtc"] == null || data["bgiEpoch"] is not JObject || data["idempotencyKey"]?.Type != JTokenType.String)
                return InstanceIpcEnvelope.Failure(request, "invalid_room_settings", "全局设置身份不完整");
            return await WriteGlobalsAsync(request, type, revision, globalChanges, current).ConfigureAwait(false);
        }
        if (data?["scope"]?.ToString() == "personal")
        {
            var registration = InstanceIpcProtocol.GetStringOrNull(data, "registration");
            var uid = InstanceIpcProtocol.GetStringOrNull(data, "uid");
            var operation = InstanceIpcProtocol.GetStringOrNull(data, "idempotencyKey");
            if (type is not ("hoeing" or "pot" or "purchase" or "chuansan") || registration == null || uid == null || revision == null
                || !Guid.TryParseExact(operation, "N", out _) || data["changes"] is not JObject personalChanges || personalChanges.Count is < 1 or > 64
                || data["bgiEpoch"] is not JObject || data["expiresAtUtc"] == null || taskId != null)
                return InstanceIpcEnvelope.Failure(request, "invalid_room_settings", "个人设置身份不完整");
            try
            {
                string? identity = null;
                if (type != "pot" && (type != "chuansan" || group != null))
                {
                    if (group == null) throw new InvalidDataException("未选择配置组");
                    if (personalChanges.Properties().Any(p => p.Value.Type != JTokenType.Null))
                        throw new InvalidDataException("已有绑定组，请直接修改原任务或配置组");
                    var snapshot = await TaskConfigurationContract.Default.ReadAsync(group, false).ConfigureAwait(false);
                    if (snapshot.Revision != InstanceIpcProtocol.GetStringOrNull(data, "groupRevision") || (identity = TaskIdentity(type, snapshot)) == null)
                        throw new InvalidOperationException("configuration_changed");
                }
                var saved = SavePersonal(Global.UserRoot, new(registration, uid, type, group, revision, [], TaskIdentity: identity), personalChanges, operation!,
                    () => current() && ExecutionRequestContract.Validate(request) == null && PreemptionGate.Authorize(null));
                NotifyChanged();
                var readback = await ReadAsync(request, default).ConfigureAwait(false);
                if (readback.Success != true || readback.Data?["personal"]?["revision"]?.ToString() != saved.Revision)
                    return InstanceIpcEnvelope.Failure(request, "room_settings_unconfirmed", "未能核对个人设置保存结果");
                return InstanceIpcEnvelope.Response(request, new { revision = saved.Revision, values = readback.Data });
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                return InstanceIpcEnvelope.Failure(request, ex.Message == "configuration_changed" ? "configuration_changed" : "room_settings_rejected",
                    ex is InvalidDataException ? ex.Message : "个人配置已改变或暂不可保存，请核对目标");
            }
        }
        var add = data?["scope"]?.ToString() == "addNative";
        if (!GroupConfigWriteContract.IsValidGroupName(group) || type is not ("hoeing" or "purchase" or "chuansan") || revision == null
            || add && taskId != null || !add && revision == "new"
            || data?["changes"] is not JObject changes || !add && data["scope"]?.ToString() != "group" || data["idempotencyKey"]?.Type != JTokenType.String
            || data["expiresAtUtc"] == null || data["bgiEpoch"] is not JObject || data["taskId"] is { Type: not (JTokenType.Null or JTokenType.String) }
            || data["taskId"]?.Type == JTokenType.String && taskId == null)
            return InstanceIpcEnvelope.Failure(request, "invalid_room_settings", "请核对保存范围、目标和版本");
        var written = false;
        try
        {
            var dispatcher = Application.Current.Dispatcher;
            var store = TaskConfigurationContract.Default;
            var next = await store.PatchRoomGroupAsync(group!, revision, snapshot => add
                ? AddNativeTask(snapshot, type, InstanceIpcProtocol.GetStringOrNull(data, "uid"), InstanceIpcProtocol.GetStringOrNull(data, "nickname"), changes)
                : Patch(snapshot, type, taskId, changes, Global.UserRoot),
                action => dispatcher.InvokeAsync(action).Task, (before, after, publish) =>
                {
                    if (!current() || ExecutionRequestContract.Validate(request) != null || !PreemptionGate.Authorize(null))
                        throw new InvalidOperationException("执行端或接管状态已变化");
                    if (RemoteEditSession.State != "idle" || Application.Current.Windows.OfType<Window>().Any(w => w.IsVisible && w != Application.Current.MainWindow))
                        throw new InvalidOperationException("BGI 正在编辑，请先完成本机操作");
                    if (isolatedGroups != null && Application.Current is App)
                        throw new InvalidOperationException("正式应用必须使用原配置组服务");
                    if (GameTask.Common.TaskControl.TaskSemaphore.CurrentCount == 0
                        && GameTask.RunnerContext.Instance.taskProgress?.CurrentScriptGroupName == group)
                        throw new InvalidOperationException("此组正在运行，请在本轮结束后保存");
                    var original = ScriptGroup.FromJson(before.Document.ToString());
                    var edited = ScriptGroup.FromJson(after.Document.ToString());
                    var view = isolatedGroups == null ? App.GetService<ScriptControlViewModel>() : null;
                    var loaded = (isolatedGroups ?? view?.ScriptGroups)?.Where(g => g.Name == group).ToArray() ?? [];
                    if (original.Name != group || revision == "new" && loaded.Length != 0 || loaded.Length > 1 || loaded.Any(g => !JToken.DeepEquals(JObject.Parse(g.ToJson()), JObject.Parse(original.ToJson()))))
                        throw new InvalidOperationException("BGI 组内有未保存修改或组名不一致，请重新读取");
                    publish();
                    written = true;
                    if (add) view?.RefreshAddedRoomTask(edited);
                    else if (loaded.SingleOrDefault() is { } live)
                    {
                        if (taskId == null) live.Config.PathingConfig = edited.Config.PathingConfig;
                        else
                        {
                            var index = before.Tasks.Single(t => t.TaskId == taskId).LegacyIndex!.Value - 1;
                            live.Projects[index].SoloTaskSettingsObject = edited.Projects[index].SoloTaskSettingsObject;
                        }
                    }
                    if (isolatedGroups == null) App.GetService<OneDragonFlowViewModel>()?.ReadScriptGroup();
                }).ConfigureAwait(false);
            if (written) NotifyChanged();
            var result = Project(type, group, next, ConfigService.Config!, Global.UserRoot);
            return InstanceIpcEnvelope.Response(request, new { revision = next.Revision, changed = next.Revision != revision, values = result });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return written ? InstanceIpcEnvelope.Failure(request, "room_settings_unconfirmed", "已写入但未完成回读，请核对原目标")
                : InstanceIpcEnvelope.Failure(request, ex.Message == "configuration_changed" ? "configuration_changed" : "room_settings_rejected",
                    ex is InvalidOperationException or InvalidDataException ? ex.Message : "配置未保存，请核对目标和文件状态");
        }
    }
}
