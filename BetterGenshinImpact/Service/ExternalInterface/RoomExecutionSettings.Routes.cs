using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.Service.Execution;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

internal static partial class RoomExecutionSettings
{
    private static (string Key, string Label, string[] Choices)[] WeaponFields =>
    [
        ("enabled", "启用", Switch), ("Character", "角色", []), ("Weapon", "武器", []),
        ("Element", "元素", ["物", "火", "水", "草", "雷", "风", "冰", "岩"]), ("quickMode", "快速模式", Switch),
        ("gridPosition", "格子行列", []), ("pageScrollCount", "最大滑页次数", [])
    ];

    private static IEnumerable<(string Label, string Key, int Row, string[] Choices)> WeaponRows()
    {
        for (var i = 0; i < PreSwitchWeaponDecisions.RowCount; i++)
            foreach (var field in WeaponFields) yield return ($"开锄换武器 {i + 1} · {field.Label}", field.Key, i, field.Choices);
    }

    private static Dictionary<string, string[]> RouteOptions(string root)
    {
        var options = new Dictionary<string, string[]>();
        foreach (var field in WeaponRows()) options[field.Label] = field.Choices;
        var folders = RouteChoices(root);
        var variants = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var name in folders)
        {
            var dir = name.StartsWith("local/", StringComparison.Ordinal) ? Path.Combine(root, "AutoHoeingLocalRoutes", name[6..])
                : Path.Combine(root, "AutoHoeingRoutes", "current", "builtin", name);
            var files = Directory.EnumerateFiles(dir, "*.json", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 12
            }).Take(1001).ToArray();
            if (files.Length > 1000) continue;
            foreach (var file in files)
            {
                var id = name + "/" + Path.GetRelativePath(dir, file).Replace('\\', '/');
                options["线路角色 1 · " + id] = [];
                options["线路角色 2 · " + id] = [];
                if (RouteVariantNaming.TryGetVariantFolder(file) is not { } variant || RouteVariantNaming.TryGetTopFolderName(file) is not { } top
                    || string.IsNullOrEmpty(RouteVariantNaming.StripBaseName(Path.GetFileName(file), variant))) continue;
                if (!variants.TryGetValue(top, out var available)) variants[top] = available = new(StringComparer.Ordinal);
                available.Add(variant);
            }
        }
        foreach (var (name, available) in variants)
            options["线路变体 · " + name] = ["跟随默认", .. RouteVariantNaming.VariantFolders.Where(available.Contains)];
        return options;
    }

    private static void AppendRouteValues(Dictionary<string, object?>? settings, Dictionary<string, string> values, Dictionary<string, string[]> options)
    {
        var weapons = JArray.FromObject(PreSwitchWeaponDecisions.SerializeRows(PreSwitchWeaponDecisions.ParseRows(settings?.GetValueOrDefault("preSwitchWeaponRows"))));
        foreach (var row in WeaponRows())
        {
            var value = weapons[row.Row]![row.Key]!;
            values[row.Label] = value.Type == JTokenType.Boolean ? On(value.Value<bool>()) : value.ToString();
        }
        var roles = PerRouteSwitchRolesDecisions.ParseRoutes(settings?.GetValueOrDefault("perRouteSwitchRoles"));
        var variants = settings?.GetValueOrDefault("variantPreferences");
        var map = variants == null ? new JObject() : JObject.Parse(System.Text.Json.JsonSerializer.Serialize(variants));
        foreach (var name in options.Keys)
        {
            if (name.StartsWith("线路角色 ", StringComparison.Ordinal))
            {
                var entry = roles.GetValueOrDefault(name[(name.IndexOf('·') + 2)..]);
                values[name] = (name.StartsWith("线路角色 1", StringComparison.Ordinal) ? entry?.Position1 : entry?.Position2) ?? "";
            }
            if (name.StartsWith("线路变体 · ", StringComparison.Ordinal)) values[name] = map[name[7..]]?.ToString() ?? "跟随默认";
        }
    }

    private static bool PatchRouteValue(JObject target, string label, string text, Dictionary<string, string[]> options)
    {
        if (!options.TryGetValue(label, out var choices) || choices.Length > 0 && !choices.Contains(text) || text.Length > 128 || text.Any(char.IsControl))
            throw new InvalidDataException("目标线路或换装选项已改变");
        var field = WeaponRows().FirstOrDefault(f => f.Label == label);
        if (field.Key != null)
        {
            var rows = TaskConfigurationContract.Property(target, "preSwitchWeaponRows") as JArray ?? new JArray();
            var defaults = JArray.FromObject(PreSwitchWeaponDecisions.SerializeRows([]));
            while (rows.Count < PreSwitchWeaponDecisions.RowCount) rows.Add(defaults[rows.Count]!.DeepClone());
            if (rows[field.Row] is not JObject row) throw new InvalidDataException("换装行结构无效");
            if (field.Key == "pageScrollCount" && (!int.TryParse(text, out var count) || count < 0)) throw new InvalidDataException("滑页次数无效");
            if (field.Key == "gridPosition" && text.Length > 0 && !text.All(char.IsAsciiDigit)) throw new InvalidDataException("格子行列无效");
            JToken next = field.Key is "enabled" or "quickMode" ? new JValue(text == "开启") : new JValue(text);
            var changed = Put(row, field.Key, next);
            return Put(target, "preSwitchWeaponRows", rows) || changed;
        }
        if (label.StartsWith("线路变体 · ", StringComparison.Ordinal))
        {
            var variants = Child(target, "variantPreferences");
            var name = label[7..];
            return text == "跟随默认" ? variants.Remove(name) : Put(variants, name, text);
        }
        var id = label[(label.IndexOf('·') + 2)..];
        var list = TaskConfigurationContract.Property(target, "perRouteSwitchRoles") as JArray ?? new JArray();
        var selected = list.OfType<JObject>().SingleOrDefault(item => item["routeId"]?.ToString() == id);
        if (selected == null)
        {
            if (text.Length == 0) return false;
            selected = new JObject { ["routeId"] = id, ["position1"] = "", ["position2"] = "" };
            list.Add(selected);
        }
        var key = label.StartsWith("线路角色 1", StringComparison.Ordinal) ? "position1" : "position2";
        if (!Put(selected, key, text)) return false;
        if (string.IsNullOrWhiteSpace(selected["position1"]?.ToString()) && string.IsNullOrWhiteSpace(selected["position2"]?.ToString())) list.Remove(selected);
        Put(target, "perRouteSwitchRoles", list);
        return true;
    }
}
