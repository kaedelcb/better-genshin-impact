using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Interface;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

internal static partial class RoomExecutionSettings
{
    private static readonly Field[] TeleportFields =
    [
        new("useOfficialTeleport", "传送", ["快速拖动", "公版"]), new("mapZoomEnabled", "地图缩放", Flag: true),
        new("mapDragUseRelativeMove", "相对拖动", Flag: true), new("teleportOperationDelayMilliseconds", "传送操作间隔（毫秒）", Min: 2, Max: 100),
        new("isReviveInNearestStatueOfTheSeven", "就近回血", Flag: true), new("hpRestoreDuration", "回血等待（秒）", Min: 0, Decimal: true)
    ];
    private static readonly Field[] PathingFields =
    [
        new("mapMatchingMethod", "地图匹配", ["TemplateMatch", "SIFT"]),
        new("autoEatEnabled", "自动吃药", Flag: true), new("redBloodSwitchOnly", "红血仅切角色", Flag: true),
        new("recoverTiming", "回血时机", ["任何路径点", "仅传送点", "不回复"]), new("useGadgetIntervalMs", "小道具间隔（毫秒）", Min: 0)
    ];
    private static readonly Field[] FightFields = [new("strategyName", "战斗策略"), new("timeout", "战斗超时（秒）", Min: 1, Max: 86400)];

    private static readonly Field[] RecoveryFields =
    [
        new("maxConsecutiveSkips", "连续跳过路线退出上限", Min: 1), new("maxConsecutiveTimeouts", "连续同步超时退出上限", Min: 1),
        new("maxRouteLag", "允许落后路线数", Min: 0), new("rapidRevivalWindowSeconds", "短时复苏窗口（秒）", Min: 10, Max: 300),
        new("rapidRevivalThreshold", "短时复苏次数", Min: 2, Max: 10), new("routeRevivalCap", "单线复苏上限", Min: 2, Max: 10)
    ];

    private static IEnumerable<(Field Field, object Owner)> GlobalFields(AllConfig config, string type)
    {
        foreach (var field in TeleportFields) yield return (field, config.TpConfig);
        if (type != "purchase")
        {
            yield return (new("mode", "自动拾取名单模式", ["黑名单", "白名单"]), config.AutoPickConfig);
            yield return (new("blacklistModePickEnabled", "黑名单模式启用拾取规则", Flag: true), config.AutoPickConfig);
            yield return (new("whitelistModeDoNotPickEnabled", "白名单模式启用不拾取规则", Flag: true), config.AutoPickConfig);
            yield return (new("interactionDelay", "本体交互后等待（毫秒）", Min: 0), config.AutoPickConfig);
            yield return (new("repeatFInterval", "本体连点 F 间隔（毫秒）", Min: 0), config.AutoPickConfig);
            yield return (new("confirmInterval", "本体二次识别间隔（毫秒）", Min: 0), config.AutoPickConfig);
            yield return (new("mojangMatchThreshold", "本体模板匹配阈值", Min: 0, Max: 1, Decimal: true), config.AutoPickConfig);
        }
        yield return (new("uidCoverEnabled", "遮盖游戏 UID", Flag: true), config.MaskWindowConfig);
        yield return (new("coopInputUidCoverEnabled", "遮盖联机输入 UID", Flag: true), config.MaskWindowConfig);
        yield return (new("paimonMenuUidCoverEnabled", "遮盖派蒙菜单 UID", Flag: true), config.MaskWindowConfig);
        yield return (new("screenshotUidCoverEnabled", "遮盖截图 UID", Flag: true), config.CommonConfig);
        if (type != "purchase")
        {
            yield return (new("memberNameTemplateMatchThreshold", "成员昵称匹配阈值", Min: .6, Max: .9, Decimal: true), config.AutoHoeingConfig);
            yield return (new("restartGameWhenNotReadyInMultiplayer", "联机未就绪时重启", Flag: true), config.GenshinStartConfig);
            yield return (new("multiplayerRestartGameAfterSeconds", "未就绪重启等待（秒）", Min: 30, Max: 86400), config.GenshinStartConfig);
        }
        yield return (new("assistantRoomServerUrl", "助手房间服务器"), config.OnlineServerConfig);
        yield return (new("hoeingTaskServerUrl", "锄地任务服务器"), config.OnlineServerConfig);
        yield return (new("routeDownloadServerUrl", "线路下载服务器"), config.OnlineServerConfig);
        foreach (var field in PathingFields) yield return (field, config.PathingConditionConfig);
        foreach (var field in FightFields) yield return (field, config.AutoFightConfig);
        if (type != "purchase")
        {
            foreach (var field in PersonalFields(type).Except(GroupFields)) yield return (field, config.AutoHoeingConfig);
            foreach (var field in RecoveryFields) yield return (field, config.AutoHoeingConfig);
        }
        foreach (var field in GroupFields.Where(f => (FightField(f.Key) || DetectionField(f.Key)) && f.Key != "strategyName"))
            yield return (field, DetectionField(field.Key) ? config.AutoFightConfig.FinishDetectConfig : config.AutoFightConfig);
    }

    private static string GlobalValue(Field field, object owner)
    {
        var value = owner.GetType().GetProperty(char.ToUpperInvariant(field.Key[0]) + field.Key[1..])!.GetValue(owner);
        if (field.Key == "useOfficialTeleport") return (bool)value! ? "公版" : "快速拖动";
        if (value is bool enabled) return On(enabled);
        if (value is RecoverTiming timing) return Timing(timing);
        if (value is GameTask.AutoPick.AutoPickMode mode) return mode == GameTask.AutoPick.AutoPickMode.Whitelist ? "白名单" : "黑名单";
        if (value is string[] list) return string.Join("、", list);
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    private static bool SafeServer(string address) => GameTask.AutoHoeing.CoordinatorServerAddress.IsConfigured(address)
        && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && uri.AbsolutePath == "/" && !GameTask.AutoHoeing.CoordinatorServerAddress.IsRetiredOfficialAddress(address);

    private static void AppendGlobals(JObject response, string type, AllConfig config)
    {
        var fields = GlobalFields(config, type).ToArray();
        var values = fields.ToDictionary(x => x.Field.Label, x => GlobalValue(x.Field, x.Owner));
        foreach (var (field, owner) in fields.Where(x => x.Owner == config.OnlineServerConfig))
        {
            var address = GlobalValue(field, owner);
            if (address.Length > 0 && !SafeServer(address)) values[field.Label] = "自定义地址 · 请在本机核对";
        }
        if (type != "purchase")
        {
            values["跳过等待快捷键"] = config.HotKeyConfig.SkipPartyWaitHotkey;
            values["昵称模板目录"] = string.IsNullOrWhiteSpace(config.AutoHoeingConfig.MemberNameTemplateMatchDir) ? "默认目录" : "已配置本机目录";
            values["锄地地址来源"] = GameTask.AutoHoeing.OnlineServerConfig.IsSet(config.OnlineServerConfig.HoeingTaskServerUrl) ? "统一设置覆盖任务地址" : "使用任务配置或默认地址";
            values["线路下载地址来源"] = GameTask.AutoHoeing.OnlineServerConfig.IsSet(config.OnlineServerConfig.RouteDownloadServerUrl) ? "统一设置覆盖任务地址" : "使用任务配置或默认地址";
        }
        var options = Options(fields.Select(x => x.Field), StrategyFiles(Path.Combine(Global.UserRoot, "AutoFight")));
        response["defaults"] = JObject.FromObject(values);
        response["globalOptions"] = JObject.FromObject(options);
        response["globalRevision"] = GlobalRevision(config, type);
    }

    private static string GlobalRevision(AllConfig config, string type)
    {
        var version = System.Windows.Application.Current is App ? App.GetService<IConfigService>() as ConfigService : null;
        var values = GlobalFields(config, type).Select(x => GlobalValue(x.Field, x.Owner)).ToArray();
        return TaskConfigurationContract.Revision(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { version = version?.RoomSettingsRevision, values }));
    }

    private static async Task<InstanceIpcEnvelope> WriteGlobalsAsync(InstanceIpcEnvelope request, string type, string revision, JObject changes, Func<bool> current)
    {
        var config = ConfigService.Config!;
        var service = App.GetService<IConfigService>() as ConfigService;
        if (service == null || changes.Count is < 1 or > 64 || type is not ("hoeing" or "pot" or "purchase" or "chuansan"))
            return InstanceIpcEnvelope.Failure(request, "room_settings_rejected", "全局设置暂不可用");
        var changed = false;
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!current() || ExecutionRequestContract.Validate(request) != null || !PreemptionGate.Authorize(null)
                    || !service.RoomSettingsPersisted || GlobalRevision(config, type) != revision || !ReferenceEquals(config, ConfigService.Config))
                    throw new InvalidOperationException("全局设置已变化，请重新读取");
                var fields = GlobalFields(config, type).ToArray();
                var edits = new List<(object Owner, System.Reflection.PropertyInfo Property, object? Old, object? New)>();
                foreach (var item in changes.Properties())
                {
                    var (field, owner) = fields.SingleOrDefault(x => x.Field.Label == item.Name);
                    if (field == null || item.Value.Type != JTokenType.String) throw new InvalidDataException("不支持的全局设置");
                    var text = item.Value.ToString();
                    if (owner == config.OnlineServerConfig && text.Length > 0 && !SafeServer(text))
                        throw new InvalidDataException("请填写不含凭据、参数或路径的服务器地址，或留空恢复默认");
                    var property = owner.GetType().GetProperty(char.ToUpperInvariant(field.Key[0]) + field.Key[1..])!;
                    var value = field.Key == "useOfficialTeleport" ? text switch { "公版" => true, "快速拖动" => false, _ => throw new InvalidDataException("传送方式无效") }
                        : ParseValue(field, text, Global.UserRoot).ToObject(property.PropertyType);
                    var old = property.GetValue(owner);
                    if (!Equals(old, value)) edits.Add((owner, property, old, value));
                }
                if (edits.Count == 0) return;
                changed = true;
                foreach (var edit in edits) edit.Property.SetValue(edit.Owner, edit.New);
                service.Save();
                if (!service.RoomSettingsPersisted)
                {
                    foreach (var edit in edits) if (Equals(edit.Property.GetValue(edit.Owner), edit.New)) edit.Property.SetValue(edit.Owner, edit.Old);
                    throw new IOException("全局设置未能确认保存");
                }
            });
            var read = await ReadAsync(request, default).ConfigureAwait(false);
            if (read.Success != true) throw new IOException("无法读取保存后的设置");
            return InstanceIpcEnvelope.Response(request, new { revision = read.Data!["globalRevision"], values = read.Data });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, changed ? "room_settings_unconfirmed" : "room_settings_rejected",
                changed ? "全局设置结果待核对" : ex is InvalidDataException or InvalidOperationException ? ex.Message : "全局设置未保存");
        }
    }
}
