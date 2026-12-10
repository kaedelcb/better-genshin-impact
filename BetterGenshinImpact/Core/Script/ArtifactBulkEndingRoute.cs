using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Service.Execution;

namespace BetterGenshinImpact.Core.Script;

/// <summary>只观察原 AAA 狗粮批发的当日收尾结果，不修改第三方脚本或其记录。</summary>
internal static class ArtifactBulkEndingRoute
{
    private const string BulkFolder = "AAA-Artifacts-Bulk-Supply";
    private static readonly Regex ResultRegex = new(
        @"日期\s*[:：]\s*(?<date>\d{4}/\d{1,2}/\d{1,2})\s*，\s*运行收尾路线收尾额外(?<route>[AB])(?:，狗粮经验-?\d+，摩拉-?\d+)?(?:\s|$)",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly object Sync = new();
    private static ScriptGroupProject? _project;
    private static string? _observedRoute;
    private static string? _observedDate;

    internal sealed record Result(string Date, string Route, string? Uid);

    internal static string GameDay(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8))
        .AddHours(-4).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);

    internal static string? Parse(string? text, string gameDay)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var match = ResultRegex.Match(text);
        if (!match.Success || !DateOnly.TryParseExact(match.Groups["date"].Value, "yyyy/M/d",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || day.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture) != gameDay) return null;
        return match.Groups["route"].Value;
    }

    private static bool IsBulk(ScriptGroupProject? project) => project?.Type == "Javascript"
        && string.Equals(project.FolderName, BulkFolder, StringComparison.OrdinalIgnoreCase);

    internal static void Begin(ScriptGroupProject project)
    {
        if (!IsBulk(project)) return;
        lock (Sync)
        {
            _project = project;
            _observedRoute = null;
            _observedDate = null;
        }
    }

    internal static void Observe(ScriptGroupProject? project, string message)
    {
        if (!IsBulk(project)) return;
        try
        {
            var day = GameDay(DateTimeOffset.UtcNow);
            var route = Parse(message, day);
            if (route == null) return;
            lock (Sync)
            {
                if (!ReferenceEquals(project, _project)) return;
                _observedRoute = route;
                _observedDate = day;
            }
        }
        catch (Exception) { /* 观察记录不影响脚本和通知。 */ }
    }

    internal static void Complete(ScriptGroupProject project)
    {
        if (!IsBulk(project)) return;
        try
        {
            var day = GameDay(DateTimeOffset.UtcNow);
            string? route;
            lock (Sync)
            {
                route = ReferenceEquals(project, _project) && _observedDate == day ? _observedRoute : null;
                _project = null;
                _observedRoute = null;
                _observedDate = null;
            }
            // 未开启通知时，复用该脚本自己的已完成收益记录，不读取激活阶段提前写入的上次路线字段。
            route ??= ReadOriginalRecord(project, day);
            if (route == null) return;
            var result = new Result(day, route, ExecutionScope.Current?.ExpectedUid);
            var path = ResultPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(result));
        }
        catch (Exception) { /* 记录不可用时团购默认参加，不改变原批发结果。 */ }
    }

    private static string? ReadOriginalRecord(ScriptGroupProject project, string day)
    {
        var account = "默认账户";
        if (project.JsScriptSettingsObject is IDictionary<string, object?> settings
            && settings.TryGetValue("accountName", out var name) && !string.IsNullOrWhiteSpace(name?.ToString()))
            account = name!.ToString()!;
        var path = Path.Combine(Global.UserRoot, "JsScript", BulkFolder, "records", account + ".txt");
        if (!File.Exists(path)) return null;
        string? result = null;
        foreach (var line in File.ReadLines(path))
        {
            // 只使用包含当天收益的完整记录。
            if (!line.Contains("，狗粮经验", StringComparison.Ordinal)) continue;
            var route = Parse(line, day);
            if (route == null) continue;
            if (result != null && result != route) return null;
            result = route;
        }
        return result;
    }

    private static string ResultPath => Path.Combine(Global.UserRoot, "ArtifactsGroupPurchasing", "bulk-ending-route.json");

    internal static string? ReadToday(string? expectedUid)
    {
        try
        {
            if (!File.Exists(ResultPath)) return null;
            var result = JsonSerializer.Deserialize<Result>(File.ReadAllText(ResultPath));
            if (result == null || result.Date != GameDay(DateTimeOffset.UtcNow)
                || result.Route is not ("A" or "B")) return null;
            // 用户使用独立的本机 User；已知 UID 时再核对，无法判断默认参加。
            if (!string.IsNullOrEmpty(result.Uid) && !string.IsNullOrEmpty(expectedUid)
                && result.Uid != expectedUid) return null;
            return result.Route;
        }
        catch (Exception) { return null; }
    }
}
