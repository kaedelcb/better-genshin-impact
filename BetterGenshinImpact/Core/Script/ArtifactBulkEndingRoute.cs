using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Service.Execution;

namespace BetterGenshinImpact.Core.Script;

/// <summary>只观察原 AAA 狗粮批发的当日收尾结果，不修改第三方脚本或其记录。</summary>
internal static class ArtifactBulkEndingRoute
{
    internal const string BulkFolder = "AAA-Artifacts-Bulk-Supply";
    private const string Conflict = "conflict";
    private static readonly Regex ResultRegex = new(
        @"日期\s*[:：]\s*(?<date>\d{4}/\d{1,2}/\d{1,2})\s*，\s*运行收尾路线收尾额外(?<route>[AB])(?:，狗粮经验-?\d+，摩拉-?\d+)?(?:\s|$)",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly object Sync = new();
    private static ScriptGroupProject? _project;
    private static string? _observedRoute;
    private static string? _observedDate;
    private static string? _observedUid;
    private static int? _initialCount;
    private static Result? _pending;

    internal sealed record Result(string Date, string? Route, string? Uid, string? Source = null);

    internal static string GameDay(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8))
        .AddHours(-4).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);

    internal static string? Parse(string? text, string gameDay)
        => ReadSummary(text, gameDay) is { } route && route != Conflict ? route : null;

    private static string? ReadSummary(string? text, string gameDay)
    {
        if (string.IsNullOrEmpty(text)) return null;
        string? route = null;
        foreach (Match match in ResultRegex.Matches(text))
        {
            if (DateOnly.TryParseExact(match.Groups["date"].Value, "yyyy/M/d", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day) && day.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture) == gameDay)
                route = Merge(route, match.Groups["route"].Value);
        }
        return route;
    }

    private static string? Merge(string? first, string? second)
        => first == null ? second : second == null || first == second ? first : Conflict;

    internal static bool IsBulk(ScriptGroupProject? project) => project?.Type == "Javascript"
        && string.Equals(project.FolderName, BulkFolder, StringComparison.OrdinalIgnoreCase);

    internal static void Begin(ScriptGroupProject project, string? uid)
    {
        if (!IsBulk(project)) return;
        lock (Sync)
        {
            _project = project;
            _observedUid = !string.IsNullOrWhiteSpace(uid) && uid.All(char.IsAsciiDigit) ? uid : null;
            _observedRoute = null;
            _observedDate = GameDay(DateTimeOffset.UtcNow);
            _initialCount = null;
            try { _initialCount = ReadOriginalRecord(project, _observedDate).Count; }
            catch (Exception ex) { Trace.WriteLine("[狗粮团购] 批发原记录暂不可读：" + ex.Message); }
        }
    }

    internal static void Observe(ScriptGroupProject? project, string message)
    {
        if (!IsBulk(project)) return;
        try
        {
            var day = GameDay(DateTimeOffset.UtcNow);
            var route = ReadSummary(message, day);
            if (route == null) return;
            lock (Sync)
            {
                if (!ReferenceEquals(project, _project)) return;
                if (_observedDate != day) { _initialCount = null; _observedRoute = null; }
                _observedRoute = Merge(_observedRoute, route);
                _observedDate = day;
            }
        }
        catch (Exception ex) { Trace.WriteLine("[狗粮团购] 未能识别批发收尾：" + ex.Message); }
    }

    internal static void EndObservation(ScriptGroupProject project)
    {
        if (!IsBulk(project)) return;
        lock (Sync)
        {
            if (!ReferenceEquals(project, _project)) return;
            _project = null;
            // 脚本中止没有新的完成依据。已观察到冲突时也不能让旧 B 重新生效。
            if (_observedRoute != null)
                _pending = new Result(GameDay(DateTimeOffset.UtcNow), null, _observedUid, BulkFolder);
            _observedUid = null;
        }
    }

    internal static void Complete(ScriptGroupProject project)
    {
        if (!IsBulk(project)) return;
        lock (Sync)
        {
            if (!ReferenceEquals(project, _project)) return;
            _project = null;
            var day = GameDay(DateTimeOffset.UtcNow);
            var uid = _observedUid;
            _observedUid = null;
            var previous = _pending;
            // 即使读取或落盘中断，也不能在本进程继续采信旧 B。
            _pending = new Result(day, null, uid, BulkFolder);
            try
            {
                var observed = _observedDate == day ? _observedRoute : null;
                var record = ReadOriginalRecord(project, day);
                previous ??= ReadCache();
                _pending = Decide(day, uid, observed, record.Route,
                    _observedDate == day && _initialCount < record.Count, previous);
                SavePending();
            }
            catch (Exception ex) { Trace.WriteLine("[狗粮团购] 批发收尾暂不可核对，默认参加：" + ex.Message); }
        }
    }

    internal static Result Decide(string day, string? uid, string? observed, string? original, bool added, Result? previous)
    {
        // 共享的默认账户文件可能属于另一 UID，仅以本次新增的完整记录作通知缺失时的依据。
        var route = observed != null || added ? Merge(observed, original) : null;
        if (original == Conflict) route = Conflict;
        if (previous is { Source: BulkFolder } && previous.Date == day && previous.Uid == uid)
            route = route == null && previous.Route != Conflict ? null : Merge(previous.Route, route);
        return new Result(day, route, uid, BulkFolder);
    }

    private static (string? Route, int Count) ReadOriginalRecord(ScriptGroupProject project, string day)
    {
        var account = "默认账户";
        if (project.JsScriptSettingsObject is IDictionary<string, object?> settings
            && settings.TryGetValue("accountName", out var name) && !string.IsNullOrWhiteSpace(name?.ToString()))
            account = name!.ToString()!;
        if (Path.GetFileName(account) != account) return default;
        var path = Path.Combine(Global.UserRoot, "JsScript", BulkFolder, "records", account + ".txt");
        string? result = null;
        var count = 0;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (!line.Contains("，狗粮经验", StringComparison.Ordinal) || ReadSummary(line, day) is not { } route) continue;
                result = Merge(result, route);
                count++;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return default; }
        return (result, count);
    }

    private static string ResultPath => Path.Combine(Global.UserRoot, "ArtifactsGroupPurchasing", "bulk-ending-route.json");

    private static Result? ReadCache()
    {
        try { return JsonSerializer.Deserialize<Result>(File.ReadAllText(ResultPath)); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static void SavePending()
    {
        if (_pending == null) return;
        var path = ResultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_pending));
            File.Move(temp, path, overwrite: true);
            _pending = null;
        }
        finally { File.Delete(temp); }
    }

    internal static string? TrustedRoute(Result? result, string? expectedUid, string day)
        => result is { Source: BulkFolder, Route: "A" or "B" } && result.Date == day
            && !string.IsNullOrWhiteSpace(expectedUid) && expectedUid.All(char.IsAsciiDigit) && result.Uid == expectedUid
                ? result.Route : null;

    internal static string? ReadToday(string? expectedUid)
    {
        lock (Sync)
        {
            try
            {
                if (_project != null) return null;
                var day = GameDay(DateTimeOffset.UtcNow);
                var cached = ReadCache();
                if (_pending?.Date != day) _pending = null;
                if (_pending == null) return TrustedRoute(cached, expectedUid, day);
                _pending = Decide(day, _pending.Uid, _pending.Route, null, false, cached);
                var route = TrustedRoute(_pending, expectedUid, day);
                try { SavePending(); }
                catch (Exception ex) { Trace.WriteLine("[狗粮团购] 批发收尾待补写：" + ex.Message); }
                return route;
            }
            catch (Exception) { return null; }
        }
    }
}
