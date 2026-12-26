using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

internal static partial class RoomExecutionSettings
{
    internal sealed record Personal(string Registration, string Uid, string Type, string? Group, string Revision,
        Dictionary<string, string> Values, string? LastOperation = null, string? TaskIdentity = null);
    private static readonly object PersonalGate = new();
    private static Field[] PersonalHoeing => HoeingFields.Where(f => f.Key is "multiplayerPartyName" or "multiplayerStartAvatarName"
        or "pickupMode" or "pickupDelay" or "findFInterval" or "rollingDelay" or "scrollCycle" or "useRouteRelatedMaterialsOnly"
        or "multiplayerUseFixedFightStrategy").Concat(GroupFields.Where(f => f.Key == "strategyName")).ToArray();
    private static Field[] PersonalPot => [.. PersonalHoeing, new("partyName", "单人队伍"),
        .. GroupFields.Where(f => f.Key is "autoEatEnabled" or "redBloodSwitchOnly" or "recoverTiming" or "recoverAvatarIndex"
            or "useGadgetIntervalMs" or "useNewHurrySystem" or "teapotHurryOnAvatar" or "newHurryOnAvatar" or "teapotRelayAvatar"
            or "travelMode" or "approachStopDistance" or "distance" or "switchToWalkEnabled" || f.Key.StartsWith("mwk", StringComparison.Ordinal)
            || f.Key.StartsWith("teapot", StringComparison.Ordinal) && f.Key.EndsWith("Distance", StringComparison.Ordinal))];
    private static Field[] PersonalFields(string type) => type switch
    {
        "hoeing" => PersonalHoeing, "chuansan" => PersonalPot.Where(f => f.Key != "partyName").ToArray(), "pot" => PersonalPot, "purchase" => PurchaseFields, _ => throw new InvalidDataException("房型无效")
    };

    private static string PersonalPath(string root, Personal target)
    {
        if (target.Registration is not { Length: 64 } || !target.Registration.All(char.IsAsciiHexDigit)
            || target.Uid is not { Length: > 0 and <= 20 } || !target.Uid.All(char.IsAsciiDigit)
            || (target.Type == "pot" ? target.Group != null : target.Type == "chuansan" && target.Group == null ? target.TaskIdentity != null : !Execution.GroupConfigWriteContract.IsValidGroupName(target.Group)))
            throw new InvalidDataException("个人配置身份无效");
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { target.Registration, target.Type, target.Uid, target.Group, target.TaskIdentity }))));
        return Path.Combine(root, "RoomExecution", id + ".json");
    }

    internal static Personal ReadPersonal(string root, string registration, string uid, string type, string? group, string? taskIdentity = null)
    {
        var initial = new Personal(registration, uid, type, group, "initial", [], TaskIdentity: taskIdentity);
        var path = PersonalPath(root, initial);
        lock (PersonalGate)
        {
            try
            {
                using var stream = File.OpenRead(path);
                var result = JsonSerializer.Deserialize<Personal>(stream);
                if (result == null || result.Registration != registration || result.Uid != uid || result.Type != type || result.Group != group || result.TaskIdentity != taskIdentity
                    || string.IsNullOrWhiteSpace(result.Revision) || result.Values == null) throw new InvalidDataException("房间个人设置无效");
                foreach (var (key, value) in result.Values)
                {
                    var field = PersonalFields(type).SingleOrDefault(x => x.Key == key) ?? throw new InvalidDataException("不支持的个人参数");
                    ParseValue(field, value, root);
                }
                return result;
            }
            catch (FileNotFoundException) { return initial; }
            catch (DirectoryNotFoundException) { return initial; }
        }
    }

    internal static Personal SavePersonal(string root, Personal target, JObject changes, string operation, Func<bool> current)
    {
        lock (PersonalGate)
        {
            var original = ReadPersonal(root, target.Registration, target.Uid, target.Type, target.Group, target.TaskIdentity);
            if (original.Revision != target.Revision || original.LastOperation == operation) throw new InvalidOperationException("configuration_changed");
            var values = new Dictionary<string, string>(original.Values);
            foreach (var change in changes.Properties())
            {
                var field = PersonalFields(target.Type).SingleOrDefault(f => f.Label == change.Name) ?? throw new InvalidDataException("不支持的个人参数");
                if (change.Value.Type == JTokenType.Null) { values.Remove(field.Key); continue; }
                if (change.Value.Type != JTokenType.String) throw new InvalidDataException("参数格式无效");
                var text = change.Value.ToString();
                ParseValue(field, text, root);
                values[field.Key] = text;
            }
            if (target.Type is "pot" or "chuansan")
            {
                var party = new PathingPartyConfig { TeapotHurryOnAvatar = values.GetValueOrDefault("teapotHurryOnAvatar") ?? "" };
                if (!party.TeapotHurryOnAvatarList.Contains(party.TeapotHurryOnAvatar)
                    || values.TryGetValue("newHurryOnAvatar", out var nextAvatar) && !party.NewHurryOnAvatarList.Contains(nextAvatar)
                    || values.TryGetValue("teapotRelayAvatar", out var relay) && !party.TeapotRelayAvatarList.Contains(relay))
                    throw new InvalidDataException("赶路与接力角色不匹配");
            }
            if (values.Count == original.Values.Count && values.All(x => original.Values.GetValueOrDefault(x.Key) == x.Value)) return original;
            var next = original with { Revision = Guid.NewGuid().ToString("N"), Values = values, LastOperation = operation };
            var path = PersonalPath(root, original);
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("个人设置目录不可用");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, next);
                    stream.Flush(true);
                }
                if (!current() || ReadPersonal(root, target.Registration, target.Uid, target.Type, target.Group, target.TaskIdentity).Revision != original.Revision)
                    throw new InvalidOperationException("configuration_changed");
                File.Move(temp, path, true);
                return ReadPersonal(root, target.Registration, target.Uid, target.Type, target.Group, target.TaskIdentity);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    private static string? TaskIdentity(string type, Execution.TaskConfigurationContract.Snapshot snapshot)
    {
        var group = ScriptGroup.FromJson(snapshot.Document.ToString());
        var tasks = group.Projects.Where(p => p.Type == "SoloTask" && Relevant(type, p.Name) && p.Status == "Enabled" && p.RunNum > 0).ToArray();
        return tasks.Length == 1 ? TaskIdentity(tasks[0]) : null;
    }

    internal static string? TaskIdentity(ScriptGroupProject project)
    {
        if (project.GroupInfo is not { } group) return null;
        if (!string.IsNullOrWhiteSpace(project.TaskCenterTaskId))
            return group.Projects.Count(p => p.TaskCenterTaskId == project.TaskCenterTaskId) == 1 ? "native:" + project.TaskCenterTaskId : null;
        // 旧任务无稳定 ID 时只允许唯一项，编辑原任务后要求重新核对本房覆盖。
        if (group.Projects.Count(p => p.Type == "SoloTask" && p.Name == project.Name) != 1) return null;
        return "legacy:" + Execution.TaskConfigurationContract.Revision(JsonSerializer.SerializeToUtf8Bytes(project, ConfigService.JsonOptions));
    }

    private static object? PersonalView(InstanceIpcEnvelope request, string type, string? group, string root, Execution.TaskConfigurationContract.Snapshot? snapshot)
    {
        var registration = InstanceIpcProtocol.GetStringOrNull(request.Data, "registration");
        var uid = InstanceIpcProtocol.GetStringOrNull(request.Data, "uid");
        if (registration == null || uid == null || group == null && type is not ("pot" or "chuansan")) return null;
        var identity = snapshot == null ? null : TaskIdentity(type, snapshot);
        if (group != null && identity == null) return null;
        var profile = ReadPersonal(root, registration, uid, type, group, identity);
        // 有绑定组时直接编辑原任务和组。仅保留已存在的旧值，供用户按项解除。
        var fields = PersonalFields(type).Where(f => group == null || profile.Values.ContainsKey(f.Key)).ToArray();
        var values = new JObject();
        foreach (var field in fields) values[field.Label] = profile.Values.TryGetValue(field.Key, out var value) ? new JValue(value) : JValue.CreateNull();
        var options = Options(fields, StrategyFiles(Path.Combine(root, "AutoFight")));
        if (type is "pot" or "chuansan")
        {
            var party = new PathingPartyConfig { TeapotHurryOnAvatar = profile.Values.GetValueOrDefault("teapotHurryOnAvatar") ?? "" };
            options["茶包赶路角色"] = party.TeapotHurryOnAvatarList.ToArray();
            options["新版赶路角色"] = party.NewHurryOnAvatarList.ToArray();
            options["接力角色"] = party.TeapotRelayAvatarList.ToArray();
        }
        return new { profile.Revision, profile.Registration, Values = values, Options = options };
    }

    internal static void ApplyPersonal(Personal profile, AutoHoeingConfig config, PathingPartyConfig? party = null)
    {
        foreach (var (key, value) in profile.Values)
        {
            var field = PersonalFields(profile.Type).Single(f => f.Key == key);
            if (GroupFields.Contains(field))
            {
                ApplyPartyValue(party, field, value);
                continue;
            }
            var prop = config.GetType().GetProperty(char.ToUpperInvariant(key[0]) + key[1..])!;
            prop.SetValue(config, ParseValue(field, value, "").ToObject(prop.PropertyType));
        }
    }

    internal static Dictionary<string, object?>? PurchasePersonal(string? registration, string uid, string group, Dictionary<string, object?>? settings, string? identity)
    {
        if (registration == null || identity == null || !OverridesEnabled) return settings;
        var personal = ReadPersonal(Global.UserRoot, registration, uid, "purchase", group, identity);
        if (personal.Values.Count == 0) return settings;
        var result = new Dictionary<string, object?>(settings ?? []);
        foreach (var (key, text) in personal.Values)
            result[key] = ((JValue)ParseValue(PurchaseFields.Single(f => f.Key == key), text, "")).Value;
        return result;
    }
}
