using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.ViewModel.Pages.View;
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

    private static string? RouteNotice(MultiplayerHoeingSettingsViewModel vm)
    {
        if (!string.IsNullOrWhiteSpace(vm.FixedDebugRoutePath)) return "已使用自定义线路目录，请在 BGI 中修改，助手不会覆盖原目录。";
        return vm.IsBuiltinOnlineMode ? null : "当前为单机调试线路，请在 BGI 中切换为固定内置联机线路后再选择。";
    }

    private static Dictionary<string, string[]> RouteOptions(string root, bool editor = false)
    {
        var options = new Dictionary<string, string[]>();
        if (!editor) foreach (var field in WeaponRows()) options[field.Label] = field.Choices;
        var folders = RouteChoices(root);
        var availableFolders = new List<string>();
        var variants = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var name in folders)
        {
            var dir = name.StartsWith("local/", StringComparison.Ordinal) ? Path.Combine(root, "AutoHoeingLocalRoutes", name[6..])
                : Path.Combine(root, "AutoHoeingRoutes", "current", "builtin", name);
            var files = Directory.EnumerateFiles(dir, "*.json", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 12
            }).Take(1001).ToArray();
            if (files.Length > 0) availableFolders.Add(name);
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
        if (editor) options["执行线路"] = availableFolders.ToArray();
        return options;
    }

    private static void AppendRouteValues(Dictionary<string, object?>? settings, Dictionary<string, string> values,
        Dictionary<string, string[]> options, AutoHoeingConfig? defaults = null)
    {
        if (defaults == null)
        {
            var weapons = JArray.FromObject(PreSwitchWeaponDecisions.SerializeRows(PreSwitchWeaponDecisions.ParseRows(settings?.GetValueOrDefault("preSwitchWeaponRows"))));
            foreach (var row in WeaponRows())
            {
                var value = weapons[row.Row]![row.Key]!;
                values[row.Label] = value.Type == JTokenType.Boolean ? On(value.Value<bool>()) : ProjectText(value.ToString());
            }
        }
        var roles = PerRouteSwitchRolesDecisions.ParseRoutes(settings?.GetValueOrDefault("perRouteSwitchRoles"));
        var variants = settings?.GetValueOrDefault("variantPreferences");
        var map = variants == null || variants is System.Text.Json.JsonElement { ValueKind: not System.Text.Json.JsonValueKind.Object }
            ? new JObject() : JObject.Parse(System.Text.Json.JsonSerializer.Serialize(variants));
        foreach (var name in options.Keys)
        {
            if (name.StartsWith("线路角色 ", StringComparison.Ordinal))
            {
                var entry = roles.GetValueOrDefault(name[(name.IndexOf('·') + 2)..]);
                values[name] = ProjectText(name.StartsWith("线路角色 1", StringComparison.Ordinal) ? entry?.Position1 : entry?.Position2);
            }
            if (name.StartsWith("线路变体 · ", StringComparison.Ordinal))
            {
                var top = name[7..];
                var value = map[top] is { Type: JTokenType.String } saved ? saved.ToString() : null;
                if (string.IsNullOrEmpty(value)) value = defaults?.VariantPreferences?.GetValueOrDefault(top);
                values[name] = string.IsNullOrEmpty(value) ? "跟随默认" : ProjectText(value);
            }
        }
    }

    private static bool PatchRouteValue(JObject target, string label, string text, Dictionary<string, string[]> options)
    {
        if (!options.TryGetValue(label, out var choices) || choices.Length > 0 && !choices.Contains(text) || text.Length > 128
            || text.Any(char.IsControl) || LocalPath(text) || text == HiddenPath)
            throw new InvalidDataException("目标线路或换装选项已改变");
        var field = WeaponRows().FirstOrDefault(f => f.Label == label);
        if (field.Key != null)
        {
            var stored = TaskConfigurationContract.Property(target, "preSwitchWeaponRows");
            if (stored is { Type: not (JTokenType.Array or JTokenType.Null) }) throw new InvalidDataException("换装行结构无效");
            var rows = stored as JArray ?? new JArray();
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
            var name = label[7..];
            if (text == "跟随默认") return TaskConfigurationContract.Property(target, "variantPreferences") is JObject existing && existing.Remove(name);
            return Put(Child(target, "variantPreferences"), name, text);
        }
        var id = label[(label.IndexOf('·') + 2)..];
        var rawRoles = TaskConfigurationContract.Property(target, "perRouteSwitchRoles");
        if (rawRoles is { Type: not (JTokenType.Array or JTokenType.Null) }) throw new InvalidDataException("线路角色结构无效");
        var list = rawRoles as JArray ?? new JArray();
        var selected = list.OfType<JObject>().SingleOrDefault(item => item["routeId"]?.ToString() == id);
        if (selected == null)
        {
            if (text.Length == 0) return false;
            selected = new JObject { ["routeId"] = id, ["position1"] = "", ["position2"] = "" };
            list.Add(selected);
        }
        var key = label.StartsWith("线路角色 1", StringComparison.Ordinal) ? "position1" : "position2";
        if (!Put(selected, key, text)) return false;
        if (string.IsNullOrWhiteSpace(selected["position1"]?.ToString()) && string.IsNullOrWhiteSpace(selected["position2"]?.ToString())
            && selected.Properties().All(p => p.Name is "routeId" or "position1" or "position2")) list.Remove(selected);
        Put(target, "perRouteSwitchRoles", list);
        return true;
    }
}
