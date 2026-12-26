using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoHoeing;
using Mistletoe.Shared;

namespace BetterGenshinImpact.Service.ExternalInterface;

internal static partial class RoomExecutionSettings
{
    // 仅停用新增设置，不触碰旧配置、已启动任务或现有任务控制命令。
    internal static bool WritesEnabled => Environment.GetEnvironmentVariable("BGI_ROOM_SETTINGS_MODE") is not ("readonly" or "legacy");
    internal static bool OverridesEnabled => Environment.GetEnvironmentVariable("BGI_ROOM_SETTINGS_MODE") != "legacy";

    internal static bool TryReadRules(string json, string type, out RoomExecutionRules? rules)
    {
        rules = null;
        if (json.Length > 32768) return false;
        try
        {
            rules = JsonSerializer.Deserialize<RoomExecutionRules>(json);
            return rules != null && (OverridesEnabled || rules.Values is { Count: 0 }) && rules.RoomType == type && !string.IsNullOrWhiteSpace(rules.RoomCode)
                && !string.IsNullOrWhiteSpace(rules.Registration) && !string.IsNullOrWhiteSpace(rules.Revision) && rules.Validate() == null;
        }
        catch (JsonException) { return false; }
    }

    internal static RoomExecutionRules? ReadRules(string? json, string type)
    {
        if (json == null) return null;
        if (!TryReadRules(json, type, out var rules)) throw new InvalidDataException("房间设置无效");
        return OverridesEnabled ? rules : null;
    }

    internal static void ApplyFightRules(RoomExecutionRules rules, GameTask.AutoFight.AutoFightParam task)
    {
        if (rules.Values.TryGetValue("pickDropsAfterFightEnabled", out var enabled)) task.PickDropsAfterFightEnabled = enabled == "开启";
        if (rules.Values.TryGetValue("pickDropsAfterFightSeconds", out var seconds))
            task.PickDropsAfterFightSeconds = (int)double.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture);
        if (rules.Values.TryGetValue("swimmingEnabled", out var swimming)) GameTask.AutoFight.AutoFightParam.SwimmingEnabled = swimming == "开启";
    }

    // 只在本轮已验证的任务副本上使用。不能从正在查看的房间或上次运行推断作用范围。
    internal static void ApplyRules(RoomExecutionRules rules, AutoHoeingConfig config, PathingPartyConfig? party)
    {
        if (rules.Validate() is { } error) throw new InvalidDataException(error);
        foreach (var (key, text) in rules.Values)
        {
            var field = HoeingFields.Concat(GroupFields).Single(f => f.Key == key);
            var value = key == "selectedBuiltinRoute" ? new Newtonsoft.Json.Linq.JValue(text) : ParseValue(field, text, "");
            if (key == "selectedBuiltinRoute")
            {
                config.FixedDebugRoutePath = "";
                config.UseFixedDebugRoutes = true;
            }
            var name = char.ToUpperInvariant(key[0]) + key[1..];
            object target = config;
            if (GroupFields.Contains(field))
            {
                if (party == null) throw new InvalidDataException("此任务没有可用的组级执行设置");
                target = key is "pickDropsAfterFightEnabled" or "pickDropsAfterFightSeconds" or "swimmingEnabled" ? party.AutoFightConfig : party;
            }
            var property = target.GetType().GetProperty(name) ?? throw new InvalidDataException("当前版本缺少参数：" + field.Label);
            property.SetValue(target, value.ToObject(property.PropertyType));
            if (key == "recoverTiming") party!.OnlyInTeleportRecover = party.RecoverTiming == RecoverTiming.OnlyTeleport;
        }
        if (config.KazuhaWaitSkillCdSeconds >= config.KazuhaSyncTimeoutSeconds && config.EnableKazuhaSync)
            throw new InvalidDataException("万叶技能等待必须小于聚物总超时");
    }
}
