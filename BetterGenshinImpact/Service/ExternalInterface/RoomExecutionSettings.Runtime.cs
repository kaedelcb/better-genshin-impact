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

    private static void ApplyPartyValue(PathingPartyConfig? party, Field field, string text)
    {
        if (party == null) throw new InvalidDataException("此任务没有可用的组级执行设置");
        party.RoomPartyValues ??= new();
        party.RoomPartyValues[field.Key] = text;
        if (field.Key == "strategyName") return;
        object target = FightField(field.Key) ? party.AutoFightConfig : party;
        var property = target.GetType().GetProperty(char.ToUpperInvariant(field.Key[0]) + field.Key[1..])!;
        property.SetValue(target, ParseValue(field, text, "").ToObject(property.PropertyType));
        if (field.Key == "recoverTiming") party.OnlyInTeleportRecover = party.RecoverTiming == RecoverTiming.OnlyTeleport;
    }

    internal static void ApplyHostPartyValues(PathingPartyConfig party, GameTask.AutoHoeing.Multiplayer.Models.RoomConfig host)
    {
        var timing = host.RoomRecoverTiming is >= 0 and <= 2 ? (RecoverTiming)host.RoomRecoverTiming.Value
            : RecoverTimingMigration.Migrate(host.OnlyInTeleportRecover);
        void Set(string key, string value) => ApplyPartyValue(party, GroupFields.Single(field => field.Key == key), value);
        Set("recoverTiming", Timing(timing));
        Set("quicklySkip", On(host.QuicklySkip));
        Set("combatScriptEndDelayMs", SyncExecParamsDecisions.ClampDelayMs(host.CombatScriptEndDelayMs).ToString());
        Set("pickDropsAfterFightEnabled", On(host.PickDropsAfterFightEnabled));
        Set("pickDropsAfterFightSeconds", SyncExecParamsDecisions.ClampSeconds(host.PickDropsAfterFightSeconds).ToString());
        Set("swimmingEnabled", On(host.SwimmingEnabled));
    }

    internal static void RestorePartyValues(PathingPartyConfig original, PathingPartyConfig resolved)
    {
        if (original.RoomPartyValues == null) return;
        foreach (var (key, value) in original.RoomPartyValues)
            ApplyPartyValue(resolved, GroupFields.Single(field => field.Key == key), value);
    }

    internal static void ApplyFightRules(PathingPartyConfig? party, GameTask.AutoFight.AutoFightParam task)
    {
        var values = party?.RoomPartyValues;
        if (values == null) return;
        if (values.ContainsKey("pickDropsAfterFightEnabled")) task.PickDropsAfterFightEnabled = party!.AutoFightConfig.PickDropsAfterFightEnabled;
        if (values.ContainsKey("pickDropsAfterFightSeconds")) task.PickDropsAfterFightSeconds = party!.AutoFightConfig.PickDropsAfterFightSeconds;
        if (values.ContainsKey("swimmingEnabled")) GameTask.AutoFight.AutoFightParam.SwimmingEnabled = party!.AutoFightConfig.SwimmingEnabled;
    }

    // 只在本轮已验证的任务副本上使用。不能从正在查看的房间或上次运行推断作用范围。
    internal static void ApplyRules(RoomExecutionRules rules, AutoHoeingConfig config, PathingPartyConfig? party)
    {
        if (rules.Validate() is { } error) throw new InvalidDataException(error);
        foreach (var (key, text) in rules.Values)
        {
            var field = HoeingFields.Concat(GroupFields).Single(f => f.Key == key);
            if (GroupFields.Contains(field))
            {
                ApplyPartyValue(party, field, text);
                continue;
            }
            var value = key == "selectedBuiltinRoute" ? new Newtonsoft.Json.Linq.JValue(text) : ParseValue(field, text, "");
            if (key == "selectedBuiltinRoute")
            {
                config.FixedDebugRoutePath = "";
                config.UseFixedDebugRoutes = true;
            }
            var name = char.ToUpperInvariant(key[0]) + key[1..];
            var property = config.GetType().GetProperty(name) ?? throw new InvalidDataException("当前版本缺少参数：" + field.Label);
            property.SetValue(config, value.ToObject(property.PropertyType));
        }
        if (config.KazuhaWaitSkillCdSeconds >= config.KazuhaSyncTimeoutSeconds && config.EnableKazuhaSync)
            throw new InvalidDataException("万叶技能等待必须小于聚物总超时");
    }
}
