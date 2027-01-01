using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.ViewModel.Pages;
using BetterGenshinImpact.ViewModel.Pages.View;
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

    // 编辑器只编辑原任务和原组。旧字段表仍供旧版、个人覆盖、执行规则及全局投影使用。
    private static readonly Field[] EditorTaskFields =
    [
        new("accountName", "账户名称"), new("playerName", "玩家名称"), new("playerUid", "玩家 UID"),
        new("expectedPlayerCount", "期望人数", ["2", "3", "4"], Min: 2, Max: 4),
        new("coordinatorServerUrl", "联机服务器地址"), new("routeDownloadUrl", "线路下载地址"),
        .. HoeingFields.Where(f => f.Key is "multiplayerRole" or "standbyOnly" or "multiplayerPartyName" or "multiplayerStartAvatarName"
            or "multiplayerUseFixedFightStrategy" or "partyTimeoutSeconds" or "partyTimeoutAction" or "multiWorldEnabled" or "multiWorldCount"
            or "roomWhitelist" or "hoeingGuardMode" or "guardUnexecutedRouteThreshold" or "selectedBuiltinRoute" or "startRouteIndex"
            or "routeFilterKeywords" or "routeRetryModeKeywords" or "autoUpdateRoutes" or "lagSegmentThreshold" or "debugMode"
            or "syncPointMinDistance" or "fightTimeoutSeconds" or "fastSyncPointEnabled" or "fastSyncPathingDistance" or "fastSyncTeleportLoadingDelayMs"
            or "sharedFightEndQuorumEnabled" or "sharedFightEndQuorumRatio" or "enableKazuhaSync" or "kazuhaSyncWaitSeconds"
            or "kazuhaSyncTimeoutSeconds" or "kazuhaWaitSkillCdSeconds" or "kazuhaSecondApproachMaxSteps" or "enableExpCapStop"
            or "expCapDetectAllExp" or "enablePickupStop" or "kazuhaReturnAbnormalCoordThreshold" or "kazuhaReturnReseedRetryCount"
            or "kazuhaReturnPreDistanceZeroRetryTimeoutMs" or "pickupMode" or "findFInterval" or "pickupDelay" or "rollingDelay" or "scrollCycle"
            || f.Key.StartsWith("medicineFood", StringComparison.Ordinal)).Select(f => f.Key switch
        {
            "findFInterval" => f with { Min = 10, Max = 200 }, "pickupDelay" => f with { Min = 16, Max = 500 },
            "rollingDelay" => f with { Min = 16, Max = 200 }, "scrollCycle" => f with { Min = 500, Max = 3000 },
            "guardUnexecutedRouteThreshold" => f with { Max = 1000 }, "lagSegmentThreshold" => f with { Choices = ["1", "2", "3"] },
            "multiWorldCount" => f with { Choices = ["1", "2", "3", "4"] },
            _ when f.Key.StartsWith("medicineFoodSlot", StringComparison.Ordinal) => f with { Choices = ["1", "2", "3", "4"] },
            _ when f.Min != null && f.Max == null => f with { Max = 999999 },
            _ => f
        })
    ];

    private static readonly Field[] EditorFightFields =
    [
        new("guardianAvatar", "战斗盾奶位", ["", "1", "2", "3", "4"]), new("guardianAvatarHold", "长按 E 技能", Flag: true),
        new("guardianCombatSkip", "禁用盾奶位战斗策略", Flag: true), new("burstEnabled", "自动释放 Q", Flag: true),
        new("useEqList", "Q 释放的序号顺序"), new("useSkillList", "自动 Q 过程中的技能设置"),
        new("takeMedicineEnabled", "战斗中自动吃药", Flag: true), new("checkInterval", "检测间隔（毫秒）", Min: 0, Max: 999999),
        new("medicineInterval", "吃药间隔（毫秒）", Min: 0, Max: 999999), new("recoverMaxCount", "单次吃药上限", Min: 0, Max: 999999),
        new("endBloodCheackEnabled", "战后检测吃药回血", Flag: true), new("qRecoverAvatar", "战后仅通过技能回血", Flag: true),
        new("mavuikaMotorcycleCheckEnabled", "玛薇卡摩托状态检测", Flag: true), new("arlecchinoBurstLowHpGateEnabled", "阿蕾奇诺红血才放 Q", Flag: true),
        new("arlecchinoAutoEnabled", "阿蕾奇诺普攻自动 EQ", Flag: true), new("qiKong", "生命之契判断阈值", Min: 0, Max: 220),
        new("emilieTxtSkillOnceEnabled", "艾梅莉埃文本策略仅放一次 E", Flag: true),
        new("chascaBulletThreshold", "恰斯卡弹槽识别阈值", Min: 0, Max: 1, Decimal: true), new("chascaSequenceSlotCount", "恰斯卡序列槽数量", Min: 1, Max: 5)
    ];

    private static readonly Field[] EditorDetectionFields =
    [
        new("checkBeforeBurst", "旋转寻敌的 Q 前检测", Flag: true), new("isFirstCheck", "尝试面敌", Flag: true),
        new("rotationMode", "不等待旋转结束", Flag: true), new("endModel", "快速连续检查模式", Flag: true),
        new("checkEndDelay", "检查战斗结束的延时（秒）"), new("beforeDetectDelay", "默认检查延时（秒）"),
        new("paimonEndModel", "派蒙检查模式", Flag: true), new("doubleEndEnbled", "派蒙模式二次检查", Flag: true),
        new("doubleEndDelay", "二次检查间隔（毫秒）", Min: 0, Max: 999999)
    ];

    private static readonly Field[] EditorGroupFields =
    [
        .. GroupFields.Where(f => f.Key is "enabled" or "autoFightEnabled" or "strategyName" or "autoEatEnabled" or "quicklySkip"
            or "combatScriptEndDelayMs" or "pickDropsAfterFightEnabled" or "pickDropsAfterFightSeconds" or "swimmingEnabled"
            or "fightFinishDetectEnabled" or "actionSchedulerByCd" or "autoCombatEq" || DetectionField(f.Key)).Select(f => f.Key switch
        {
            "rotaryFactor" => f with { Max = 13 }, "returnToFightPointIntervalMs" => f with { Min = 1, Max = 999999 },
            "returnToFightPointTimeTriggerSeconds" => f with { Max = 600 },
            _ when f.Min != null && f.Max == null => f with { Max = 999999 },
            _ => f
        }),
        .. EditorFightFields, .. EditorDetectionFields
    ];

    private static bool FightField(string key) => key is "strategyName" or "pickDropsAfterFightEnabled" or "pickDropsAfterFightSeconds"
        or "swimmingEnabled" or "fightFinishDetectEnabled" or "actionSchedulerByCd" or "autoCombatEq" or "teamNames" or "onlyPickEliteDropsMode" or "countryName";
    private static bool DetectionField(string key) => key is "fastCheckEnabled" or "fastCheckParams" or "rotateFindEnemyEnabled"
        or "fightWaitNotEndTime" or "fastCheckDelay" or "rotaryFactor" or "goDistance" || key.StartsWith("returnToFightPoint", StringComparison.Ordinal);

    // 仅原组读写识别新增子项。旧全局枚举和执行期覆盖仍使用原有字段判断。
    private static bool GroupFight(Field field) => FightField(field.Key) || EditorFightFields.Contains(field);
    private static bool GroupDetection(Field field) => DetectionField(field.Key) || EditorDetectionFields.Contains(field);

    private static Dictionary<string, string[]> Options(IEnumerable<Field> fields, string?[] strategies) => fields.ToDictionary(f => f.Label,
        f => f.Key == "strategyName" ? new[] { "根据队伍自动选择" }.Concat(strategies.OfType<string>()).Distinct().ToArray()
            : f.Flag ? Switch : f.Choices ?? []);

    private static JToken ParseValue(Field field, string text, string userRoot, string[]? routes = null)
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
        if (field.Key == "selectedBuiltinRoute" && !(routes ?? RouteChoices(userRoot)).Contains(text))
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

    private static JToken ParseEditorValue(Field field, string text, string root, Dictionary<string, string[]>? routeOptions)
    {
        if (text.Length > 256 || LocalPath(text) || text == HiddenPath) throw new InvalidDataException(field.Label + "格式无效");
        if (field.Key == "accountName" && text.Length > 0 && (!GroupConfigWriteContract.IsValidGroupName(text)
            || text.Trim() != text || text.EndsWith('.') || text.Length > 250
            || Regex.IsMatch(text, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("账户名称不能包含路径或非法文件名");
        if (field.Key == "playerName" && (string.IsNullOrWhiteSpace(text) || text.Length > 64))
            throw new InvalidDataException("请填写有效的玩家名称");
        if (field.Key == "playerUid" && (text.Length is < 1 or > 20 || !text.All(char.IsAsciiDigit)))
            throw new InvalidDataException("玩家 UID 应为 1～20 位数字");
        if (field.Key is "coordinatorServerUrl" or "routeDownloadUrl" && text.Length > 0 && !SafeServer(text))
            throw new InvalidDataException("请填写不含凭据、参数或路径的服务器地址，或留空恢复默认");
        if (field.Key is "useEqList" or "useSkillList") ValidateSkillList(field, text);
        if (field.Key is "beforeDetectDelay" or "checkEndDelay") ValidateDetectionDelay(field, text);
        if (field.Key == "fastCheckParams" && text.Split(';').Any(part => double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && (!double.IsFinite(seconds) || Math.Abs(seconds) > 999999)))
            throw new InvalidDataException("快速检查参数中的秒数超出允许范围");
        return ParseValue(field, text, root, routeOptions?.GetValueOrDefault("执行线路"));
    }

    private static void ValidateSkillList(Field field, string text)
    {
        // 与茶包战斗的队伍序号和 H/F/A/C 标记一致，拒绝会导致重复出招或重复填入普攻时长的配置。
        var slots = new HashSet<char>();
        foreach (var part in text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pattern = field.Key == "useEqList" ? @"^[1-4]C?$" : @"^[1-4](?:H|F|A(?:\([0-9]{1,6}\))?)*$";
            if (!Regex.IsMatch(part, pattern) || !slots.Add(part[0]) || part.Count(c => c == 'H') > 1
                || part.Count(c => c == 'F') > 1 || part.Count(c => c == 'A') > 1)
                throw new InvalidDataException(field.Label + "请核对队伍序号和技能标记");
        }
    }

    private static void ValidateDetectionDelay(Field field, string text)
    {
        // 两项都是字符串；结束延时允许“默认秒数;角色,秒数;”形式，不能把角色单独延时转成数值覆盖。
        static bool Valid(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && double.IsFinite(seconds) && seconds is >= 0 and <= 999999;
        if (field.Key == "beforeDetectDelay" ? !Valid(text) : text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(part =>
            {
                var values = part.Split(',');
                return values.Length > 2 || values.Length == 2 && string.IsNullOrWhiteSpace(values[0]) || !Valid(values[^1]);
            })) throw new InvalidDataException(field.Label + "格式或范围无效");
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

    internal static bool Patch(TaskConfigurationContract.Snapshot snapshot, string type, string? taskId, JObject changes, string userRoot, bool editor = false)
    {
        if (type is not ("hoeing" or "purchase" or "chuansan") || changes.Count == 0) throw new InvalidDataException("设置范围无效");
        editor &= type == "hoeing";
        // 同一任务的大批量线路改动仍一次校验、一次落盘。其他参数和旧接口保留 64 项限制。
        if (changes.Count > 64 && (!editor || taskId == null || changes.Count > 2048 || changes.Properties().Count(p =>
            !p.Name.StartsWith("线路角色 1 · ", StringComparison.Ordinal) && !p.Name.StartsWith("线路角色 2 · ", StringComparison.Ordinal)
            && !p.Name.StartsWith("线路变体 · ", StringComparison.Ordinal)) > 64))
            throw new InvalidDataException("设置范围无效，请减少本次选择的线路或参数");
        var fields = taskId == null ? (editor ? EditorGroupFields : GroupFields)
            : editor ? EditorTaskFields : type == "purchase" ? PurchaseFields : type == "chuansan" ? ChuanSanTaskFields : HoeingFields;
        var parent = taskId == null ? snapshot.Document : TaskProject(snapshot, type, taskId);
        var key = taskId == null ? "config" : "soloTaskSettingsObject";
        // 先在目标副本校验全部修改；失败时不把前几项、空对象或新任务默认值留在原文档中。
        var container = TaskConfigurationContract.Property(parent, key) switch
        {
            JObject obj => (JObject)obj.DeepClone(),
            null or { Type: JTokenType.Null } => new JObject(),
            _ => throw new InvalidDataException("配置结构无效")
        };
        var target = taskId == null ? Child(container, "pathingConfig") : container;
        var newTask = taskId != null && target.Count == 0;
        var defaults = editor ? ConfigService.Config?.AutoHoeingConfig ?? new AutoHoeingConfig() : null;
        var current = editor ? ActiveEditor(snapshot, taskId, defaults!) : null;
        var changed = false;
        Dictionary<string, string[]>? routeOptions = null;
        foreach (var property in changes.Properties())
        {
            if (property.Value.Type != JTokenType.String) throw new InvalidDataException("参数类型无效");
            var text = property.Value.ToString();
            var field = fields.SingleOrDefault(f => f.Label == property.Name);
            if (field == null && type == "hoeing" && taskId != null && (property.Name.StartsWith("线路角色 ", StringComparison.Ordinal)
                || property.Name.StartsWith("线路变体 · ", StringComparison.Ordinal) || !editor && property.Name.StartsWith("开锄换武器 ", StringComparison.Ordinal)))
            {
                changed |= PatchRouteValue(target, property.Name, text, routeOptions ??= RouteOptions(userRoot, editor));
                continue;
            }
            if (field == null) throw new InvalidDataException("不支持的设置项");
            if (editor && field.Key == "selectedBuiltinRoute")
            {
                if (RouteNotice(current!) is { } notice) throw new InvalidDataException(notice);
                routeOptions ??= RouteOptions(userRoot, true);
            }
            var value = editor ? ParseEditorValue(field, text, userRoot, routeOptions) : ParseValue(field, text, userRoot);
            if (current != null && TaskConfigurationContract.Property(target, field.Key) == null
                && (field.Key == "coordinatorServerUrl" && text == current.CoordinatorServerUrl
                    || field.Key == "routeDownloadUrl" && text.Length == 0)) continue;
            var node = taskId == null && GroupFight(field) ? Child(target, "autoFightConfig") : target;
            if (taskId == null && GroupDetection(field)) node = Child(Child(target, "autoFightConfig"), "finishDetectConfig");
            if (editor && TaskConfigurationContract.Property(node, field.Key) is JObject or JArray)
                throw new InvalidDataException(field.Label + "原有结构不受支持，请在 BGI 中核对");
            if (field.Key is "teapotHurryOnAvatar" or "newHurryOnAvatar" or "teapotRelayAvatar")
            {
                var party = System.Text.Json.JsonSerializer.Deserialize<PathingPartyConfig>(target.ToString(), ConfigService.JsonOptions)!;
                var allowed = field.Key == "teapotHurryOnAvatar" ? party.TeapotHurryOnAvatarList : field.Key == "newHurryOnAvatar" ? party.NewHurryOnAvatarList : party.TeapotRelayAvatarList;
                if (!allowed.Contains(value.ToString())) throw new InvalidDataException("赶路角色与当前系统不匹配");
            }
            changed |= Put(node, field.Key, value);
            if (field.Key == "recoverTiming") changed |= Put(node, "onlyInTeleportRecover", value.Value<int>() == (int)RecoverTiming.OnlyTeleport);
        }
        if (editor && taskId != null && changed)
        {
            // 仅补缺失的联机开关。原任务的加入方式、指定房主和手工目录均不随其他编辑改写。
            if (newTask && TaskConfigurationContract.Property(target, "multiplayerEnabled") == null) Put(target, "multiplayerEnabled", true);
            if (newTask) Put(target, "memberJoinMode", "byHostName");
            current = TaskEditor(target, defaults!);
            ValidateTaskCombination(current, target, changes);
        }
        if (editor && !current!.IsHost && fields.Any(f => changes[f.Label] != null && HostOnly(f.Key, taskId == null)))
            throw new InvalidDataException("仅房主可修改此设置，请核对当前角色");
        return changed && Put(parent, key, container);
    }

    private static JObject TaskProject(TaskConfigurationContract.Snapshot snapshot, string type, string id)
    {
        var entry = snapshot.Tasks.SingleOrDefault(t => t.TaskId == id) ?? throw new InvalidDataException("任务已改变");
        var project = (JObject)((JArray)TaskConfigurationContract.Property(snapshot.Document, "projects")!)[entry.LegacyIndex!.Value - 1];
        if (TaskConfigurationContract.Property(project, "type")?.ToString() != "SoloTask" || !Relevant(type, entry.Name))
            throw new InvalidDataException("任务与房间类型不符");
        return project;
    }

    private static MultiplayerHoeingSettingsViewModel TaskEditor(JObject target, AutoHoeingConfig defaults)
        => HoeingEditor(target.Properties().ToDictionary(p => p.Name, p => (p.Value as JValue)?.Value), defaults);

    private static MultiplayerHoeingSettingsViewModel ActiveEditor(TaskConfigurationContract.Snapshot snapshot, string? taskId, AutoHoeingConfig defaults)
    {
        var group = ScriptGroup.FromJson(snapshot.Document.ToString(Newtonsoft.Json.Formatting.None));
        var active = snapshot.Tasks.Where(t => t.Enabled && Relevant("hoeing", t.Name))
            .Where(t => group.Projects[t.LegacyIndex!.Value - 1] is { Type: "SoloTask", RunNum: > 0 }).ToArray();
        if (active.Length != 1 || taskId != null && taskId != active[0].TaskId)
            throw new InvalidDataException("请核对配置组内唯一启用的锄地一条龙任务");
        return HoeingEditor(group.Projects[active[0].LegacyIndex!.Value - 1].SoloTaskSettingsObject, defaults);
    }

    private static bool HostOnly(string key, bool group) => group
        ? key is "quicklySkip" or "combatScriptEndDelayMs" or "pickDropsAfterFightEnabled" or "pickDropsAfterFightSeconds" or "swimmingEnabled"
        : key is not ("accountName" or "playerName" or "playerUid" or "coordinatorServerUrl" or "multiplayerRole" or "standbyOnly"
            or "multiplayerPartyName" or "multiplayerStartAvatarName" or "multiplayerUseFixedFightStrategy" or "kazuhaReturnAbnormalCoordThreshold"
            or "kazuhaReturnReseedRetryCount" or "kazuhaReturnPreDistanceZeroRetryTimeoutMs" or "pickupMode" or "findFInterval"
            or "pickupDelay" or "rollingDelay" or "scrollCycle") && !key.StartsWith("medicineFood", StringComparison.Ordinal);

    private static void ValidateTaskCombination(MultiplayerHoeingSettingsViewModel vm, JObject target, JObject changes)
    {
        if (vm.IsHost && vm.EnableKazuhaSync && (changes["万叶聚物"] != null || changes["聚物总超时（秒）"] != null || changes["技能等待（秒）"] != null)
            && (!int.TryParse(vm.KazuhaSyncTimeoutSeconds, out var timeout) || !int.TryParse(vm.KazuhaWaitSkillCdSeconds, out var wait) || timeout <= wait))
            throw new InvalidDataException("聚物总超时应大于技能等待上限");
        // 配置组执行时单人调试缺键即关闭，不以全局值阻断无关任务。
        var soloDebug = TaskConfigurationContract.Property(target, "soloDebugMode") != null && vm.SoloDebugMode;
        if (vm.StandbyOnly && (changes["仅组队"] != null || changes["角色"] != null || changes["调试模式（跳过线路一致性校验）"] != null)
            && (!vm.MultiplayerEnabled || soloDebug || vm.IsHost && vm.DebugMode))
            throw new InvalidDataException("仅组队需要联机模式，不能同时使用单人调试或房主跳过线路校验");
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
        if (data?["editor"] is { Type: not (JTokenType.Boolean or JTokenType.Null) })
            return InstanceIpcEnvelope.Failure(request, "invalid_room_settings", "设置入口标记无效");
        var editor = IsEditor(data, type);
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
        var groupChanges = data?["groupChanges"] as JObject;
        if (data?["groupChanges"] is { Type: not JTokenType.Null } && (!editor || taskId == null || groupChanges == null))
            return InstanceIpcEnvelope.Failure(request, "invalid_room_settings", "组合保存只适用于联机锄地任务和原配置组");
        if (!GroupConfigWriteContract.IsValidGroupName(group) || type is not ("hoeing" or "purchase" or "chuansan") || revision == null
            || add && (editor || taskId != null) || !add && revision == "new"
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
                : Patch(snapshot, type, taskId, changes, Global.UserRoot, editor)
                    | (groupChanges != null && Patch(snapshot, type, null, groupChanges, Global.UserRoot, editor)),
                action => dispatcher.InvokeAsync(action).Task, (before, after, publish) =>
                {
                    if (!current() || ExecutionRequestContract.Validate(request) != null || !PreemptionGate.Authorize(null))
                        throw new InvalidOperationException("执行端或接管状态已变化");
                    if (RemoteEditSession.State != "idle" || Application.Current.Windows.OfType<Window>().Any(w => w.IsVisible && w != Application.Current.MainWindow && w is not (BetterGenshinImpact.View.MaskWindow or BetterGenshinImpact.View.HtmlMaskWindow)))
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
                        if (taskId == null || groupChanges != null) live.Config.PathingConfig = edited.Config.PathingConfig;
                        if (taskId != null)
                        {
                            var index = before.Tasks.Single(t => t.TaskId == taskId).LegacyIndex!.Value - 1;
                            live.Projects[index].SoloTaskSettingsObject = edited.Projects[index].SoloTaskSettingsObject;
                        }
                    }
                    if (isolatedGroups == null) App.GetService<OneDragonFlowViewModel>()?.ReadScriptGroup();
                }).ConfigureAwait(false);
            if (written) NotifyChanged();
            var result = Project(type, group, next, ConfigService.Config!, Global.UserRoot, editor);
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
