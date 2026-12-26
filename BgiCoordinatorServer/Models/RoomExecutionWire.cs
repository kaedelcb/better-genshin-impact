using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Mistletoe.Shared;

// 与游戏房 HostConfig 分离。这里只保存明确选择的公共参数，未设置的值沿用首任房主的原配置。
public sealed record RoomExecutionRules(string RoomCode, string RoomType, string Registration, string Revision,
    Dictionary<string, string> Values, string? LastOperation = null)
{
    public Dictionary<string, Dictionary<string, string>>? Templates { get; init; }
    public static IReadOnlyList<Rule> RecommendedFields(string type) => type == "purchase"
        ? [new("pickupMatchThreshold", "拾取匹配阈值", .5, 1, Decimal: true), new("pickupScanDelayMs", "空扫等待（毫秒）", 16, 1000),
            new("pickupInteractionDelayMs", "按 F 后等待（毫秒）", 60, 2000)]
        : [new("pickupDelay", "拾取延迟（毫秒）"), new("findFInterval", "查找 F 间隔（毫秒）", 1),
            new("rollingDelay", "滚动延迟（毫秒）"), new("scrollCycle", "滚动周期（毫秒）", 1)];

    public const string Capability = "room.execution.v1";
    public const string Read = "control.execution.read";
    public const string Save = "control.execution.save";
    public const string OwnerAction = "execution";

    public sealed record Rule(string Key, string Label, double Min = 0, double Max = int.MaxValue, bool Decimal = false,
        bool Toggle = false, bool Pot = false, string[]? Choices = null);
    public static IReadOnlyList<Rule> Fields { get; } =
    [
        new("partyTimeoutSeconds", "组队超时（秒）", 1, 86400, Pot: true), new("partyTimeoutAction", "组队超时动作", Choices: ["结束任务", "现有人数开始"]),
        new("multiWorldEnabled", "多世界", Toggle: true), new("multiWorldCount", "轮数", 1, 4),
        new("startRouteIndex", "起始线路"), new("autoUpdateRoutes", "自动更新线路", Toggle: true),
        new("useFixedDebugRoutes", "固定线路模式", Toggle: true), new("selectedBuiltinRoute", "执行线路"),
        new("debugMode", "调试模式（跳过线路一致性校验）", Toggle: true),
        new("routeFilterKeywords", "线路过滤关键词"), new("routeRetryModeKeywords", "线路重试关键词"), new("roomWhitelist", "白名单顺序"),
        new("syncPointMinDistance", "集合点距离", Decimal: true, Pot: true), new("fightTimeoutSeconds", "联机战斗超时（秒）", 1, 86400),
        new("fightExtraWaitSeconds", "战斗额外等待（秒）", 0, 86400),
        new("rejoinMaxWaitSeconds", "重新加入或复苏额外等待（秒）", 0, 86400),
        new("enableKazuhaSync", "万叶聚物", Toggle: true), new("kazuhaSyncWaitSeconds", "聚物后停留（秒）", 0, 30),
        new("kazuhaSyncTimeoutSeconds", "聚物总超时（秒）", 5, 120), new("kazuhaWaitSkillCdSeconds", "技能等待（秒）", 3, 10),
        new("kazuhaSecondApproachMaxSteps", "万叶精接近步数", 1, 30), new("fastSyncPointEnabled", "快速抢报", Toggle: true, Pot: true),
        new("fastSyncPathingDistance", "抢报距离（米）", 5, 30, Decimal: true, Pot: true), new("fastSyncTeleportLoadingDelayMs", "传送抢报延迟（毫秒）", 0, 3000, Pot: true),
        new("sharedFightEndQuorumEnabled", "共享战斗结束", Toggle: true), new("sharedFightEndQuorumRatio", "结束比例", 0, 1, Decimal: true),
        new("enableMutualWaitCollectiveSkip", "集体互等跳过", Toggle: true, Pot: true), new("mutualWaitMinWaitersRatio", "互等比例", .01, 1, Decimal: true, Pot: true),
        new("mutualWaitStableSeconds", "互等稳定（秒）", 5, Pot: true), new("maxConsecutiveCollectiveSkips", "连续集体跳过上限", 1, Pot: true),
        new("enableRouteAnchor", "线路边界同步", Toggle: true), new("lagSegmentThreshold", "落后追赶段数", 1, 3, Pot: true),
        new("enableExpCapStop", "经验停止", Toggle: true), new("expCapDetectAllExp", "检测全部经验", Toggle: true),
        new("enablePickupStop", "拾取停止", Toggle: true), new("hoeingGuardMode", "锄地守护", Toggle: true),
        new("guardUnexecutedRouteThreshold", "未执行线路阈值", 1), new("pickDropsAfterFightEnabled", "战后光柱拾取", Toggle: true),
        new("pickDropsAfterFightSeconds", "光柱拾取（秒）"), new("swimmingEnabled", "游泳检测", Toggle: true),
        new("quicklySkip", "删除战后等待", Toggle: true), new("combatScriptEndDelayMs", "简易等待（毫秒）"),
        new("recoverTiming", "回血时机", Choices: ["任何路径点", "仅传送点", "不回复"])
    ];

    public const string ChuanSanCapability = "chuansan.execution.v1";
    public const string SyncWaitCapability = "hoeing.syncWaitBlockers.v1";
    // 派工固定世界、成员、线路、组队动作及经验停止；只允许改跟跑参数。
    public static IEnumerable<Rule> For(string type) => Fields.Where(f => type == "hoeing" || type == "pot" && f.Pot
        || type == "chuansan" && (f.Pot || f.Key is "fightTimeoutSeconds" or "enableKazuhaSync" or "kazuhaSyncWaitSeconds"
            or "kazuhaSyncTimeoutSeconds" or "kazuhaWaitSkillCdSeconds" or "kazuhaSecondApproachMaxSteps" or "sharedFightEndQuorumEnabled"
            or "sharedFightEndQuorumRatio" or "enableRouteAnchor" or "pickDropsAfterFightEnabled" or "pickDropsAfterFightSeconds"
            or "swimmingEnabled" or "quicklySkip" or "combatScriptEndDelayMs" or "recoverTiming"));

    public string? Validate()
    {
        if (RoomType is not ("hoeing" or "pot" or "purchase" or "chuansan") || Values == null || Values.Count > Fields.Count) return "房间类型或规则无效";
        if (Templates != null)
        {
            foreach (var (role, template) in Templates)
            {
                if ((RoomType == "hoeing" ? role is not ("房主" or "成员") : role != "主号") || template is not { Count: > 0 }) return "推荐配置角色无效";
                foreach (var (key, text) in template)
                {
                    var field = RecommendedFields(RoomType).FirstOrDefault(f => f.Key == key);
                    if (field == null || text == null || text.Length > 32 || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                        || !double.IsFinite(value) || value < field.Min || value > field.Max || Math.Round(value, field.Decimal ? 2 : 0) != value)
                        return "推荐配置参数无效";
                }
            }
        }
        foreach (var (key, text) in Values)
        {
            var field = For(RoomType).FirstOrDefault(f => f.Key == key);
            if (field == null || text == null || text.Length > 1024 || text.Any(char.IsControl)) return "此房间不支持该参数";
            if (field.Toggle)
            {
                if (text is not ("开启" or "关闭")) return field.Label + "开关无效";
            }
            else if (field.Choices != null)
            {
                if (!field.Choices.Contains(text)) return field.Label + "选项无效";
            }
            else if (key == "selectedBuiltinRoute")
            {
                var name = text.StartsWith("local/", StringComparison.Ordinal) ? text[6..] : text;
                if (name is "" or "." or ".." || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
                    return "线路名称无效";
            }
            else if (key is not ("routeFilterKeywords" or "routeRetryModeKeywords" or "roomWhitelist"))
            {
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)
                    || number < field.Min || number > field.Max || !field.Decimal && Math.Truncate(number) != number)
                    return field.Label + "超出范围";
            }
        }
        return null;
    }
}

public sealed record RoomExecutionRuleEdit(string Registration, string Revision, string RoomType,
    Dictionary<string, string?> Changes, string OperationId, string? TemplateRole = null);
public sealed record RoomExecutionRuleReply(bool Success, string? Reason = null, RoomExecutionRules? Rules = null);

public sealed record RoomMemberSettingsRequest(string Id, string Room, string Uid, string Instance, string Machine,
    string Registration, string Operation, string Payload);
public sealed record RoomMemberSettingsReply(string Id, string Room, string Uid, string Instance, string Machine,
    string Status, string? Payload = null, string? Message = null);
