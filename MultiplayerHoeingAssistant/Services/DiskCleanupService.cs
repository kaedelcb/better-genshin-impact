using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>
/// 设置页“清理与存储”的磁盘清理：只按白名单删除助手日志（含已下载的远程日志）和更新遗留文件。
/// 设置、锄地统计、异常记录、外部导入日志、监控规则和程序本体都不在清理范围内。
/// </summary>
public sealed class DiskCleanupService
{
    /// <summary>更新时被改名腾位的旧文件：xxx.old-20261110232621892。</summary>
    private static readonly Regex OldFileSuffix = new(@"\.old-\d{17}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>助手运行日志：assistant_runtime.yyyy-MM-dd.s{会话}.log。</summary>
    private static readonly Regex RuntimeLogName = new(@"^assistant_runtime\.(\d{4}-\d{2}-\d{2})\.s\d+\.log$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex IncidentDateDirName = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string LogDirName = "log";
    private const string RemoteDownloadsDirName = "remote_downloads";
    private const string IncidentsDirName = "incidents";
    private const string HangDumpPattern = "hang_*.dmp";
    private const string RuntimeLogPattern = "assistant_runtime.*.log";
    private const string DebugScreenshotName = "avatar_side_classify_error.png";
    private const string DpiDebugLogName = "dpi_debug.log";
    private const string RollbackDirPrefix = ".rollback-";
    private const int UpdateBackupRetentionDays = 10; // 与 BgiPackageUpdateService 的过期备份保留期一致
    /// <summary>事件快照目录在这个时间内仍有写入，视为正在采集，不清理。</summary>
    private static readonly TimeSpan IncidentCaptureQuietPeriod = TimeSpan.FromMinutes(5);

    private readonly string _assistantDir;
    private readonly string _logDir;
    private readonly Func<string?> _bgiExePathProvider;
    private readonly Func<DateTime> _now;

    /// <param name="assistantDir">助手 exe 所在目录（日志与更新文件都在这里）。</param>
    /// <param name="bgiExePathProvider">BGI 的 BetterGI.exe 路径提供者；用于清理 BGI 目录的更新遗留文件，可为空。</param>
    /// <param name="now">当前时间提供者（测试用）。</param>
    public DiskCleanupService(string assistantDir, Func<string?> bgiExePathProvider, Func<DateTime>? now = null)
    {
        _assistantDir = Path.GetFullPath(assistantDir);
        _logDir = Path.Combine(_assistantDir, LogDirName);
        _bgiExePathProvider = bgiExePathProvider;
        _now = now ?? (() => DateTime.Now);
    }

    /// <summary>统计当前可清理的空间，不删除任何文件。</summary>
    public CleanupPlan Scan() => new(ScanLogs(), ScanUpdates());

    /// <summary>清理助手日志：运行日志、卡死转储、事件快照、已下载的远程日志和调试输出。</summary>
    public CleanupResult CleanLogs() => Execute(includeLogs: true, includeUpdates: false);

    /// <summary>清理更新遗留文件：.old 文件、旧版回滚备份和过期更新备份。</summary>
    public CleanupResult CleanUpdates() => Execute(includeLogs: false, includeUpdates: true);

    /// <summary>一键清理：同时清理助手日志和更新遗留文件。</summary>
    public CleanupResult CleanAll() => Execute(includeLogs: true, includeUpdates: true);

    /// <summary>把字节数格式化成界面用的短文本（1024 进制，保留一位小数）。</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var unit = -1;
        do { value /= 1024; unit++; } while (value >= 1024 && unit < units.Length - 1);
        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
    }

    // ---------- 统计 ----------

    private CleanupCategoryPlan ScanLogs()
    {
        long bytes = 0;
        var files = 0;
        foreach (var entry in EnumerateLogEntries())
        {
            bytes += entry.Bytes;
            files += entry.FileCount;
        }
        return new CleanupCategoryPlan("助手日志", bytes, files);
    }

    private CleanupCategoryPlan ScanUpdates()
    {
        long bytes = 0;
        var files = 0;
        foreach (var entry in EnumerateUpdateEntries())
        {
            bytes += entry.Bytes;
            files += entry.FileCount;
        }
        return new CleanupCategoryPlan("更新文件", bytes, files);
    }

    // ---------- 清理 ----------

    private CleanupResult Execute(bool includeLogs, bool includeUpdates)
    {
        var deleted = 0;
        var skipped = 0;
        long freed = 0;
        var skippedNames = new List<string>();

        if (includeLogs)
        {
            DeleteEntries(EnumerateLogEntries(), ref freed, ref deleted, ref skipped, skippedNames);
            RemoveEmptyIncidentDateDirs();
        }
        if (includeUpdates)
        {
            DeleteEntries(EnumerateUpdateEntries(), ref freed, ref deleted, ref skipped, skippedNames);
        }

        var notes = new List<string>();
        if (skipped > 0)
        {
            var sample = skippedNames.Take(3).ToArray();
            notes.Add($"已跳过 {skipped} 个正在使用或无法删除的文件" + (sample.Length > 0 ? "：" + string.Join("、", sample) + (skipped > sample.Length ? " 等" : "") : ""));
        }
        return new CleanupResult(freed, deleted, skipped, notes);
    }

    private static void DeleteEntries(List<CleanupEntry> entries, ref long freed, ref int deleted, ref int skipped, List<string> skippedNames)
    {
        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
            {
                var (bytes, count, skippedCount) = DeleteDirectory(entry.Path);
                freed += bytes;
                deleted += count;
                skipped += skippedCount;
                if (skippedCount > 0) skippedNames.Add(Path.GetFileName(entry.Path));
                continue;
            }
            try
            {
                var length = new FileInfo(entry.Path).Length;
                File.Delete(entry.Path);
                freed += length;
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++;
                skippedNames.Add(Path.GetFileName(entry.Path));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 已被其他操作删除，不计入结果。
            }
        }
    }

    // ---------- 日志类候选 ----------

    private List<CleanupEntry> EnumerateLogEntries()
    {
        var entries = new List<CleanupEntry>();
        if (!Directory.Exists(_logDir)) return entries;
        var today = _now().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // 运行日志：保留今天的（可能还有其他 Windows 会话正在写入），更早的都可清理。
        foreach (var file in SafeEnumerateFiles(_logDir, RuntimeLogPattern))
        {
            var match = RuntimeLogName.Match(Path.GetFileName(file));
            if (!match.Success || match.Groups[1].Value == today) continue;
            if (IsReparsePoint(file)) continue;
            entries.Add(FileEntry(file));
        }
        foreach (var file in SafeEnumerateFiles(_logDir, HangDumpPattern))
        {
            if (IsReparsePoint(file)) continue;
            entries.Add(FileEntry(file));
        }
        var screenshot = Path.Combine(_logDir, DebugScreenshotName);
        if (File.Exists(screenshot) && !IsReparsePoint(screenshot)) entries.Add(FileEntry(screenshot));
        var dpiLog = Path.Combine(_assistantDir, DpiDebugLogName);
        if (File.Exists(dpiLog) && !IsReparsePoint(dpiLog)) entries.Add(FileEntry(dpiLog));

        // 已下载的远程日志：remote_downloads 下的全部内容（成员日志、房间日志、压缩包）。
        var downloads = Path.Combine(_logDir, RemoteDownloadsDirName);
        if (Directory.Exists(downloads) && !IsReparsePoint(downloads))
            entries.AddRange(EnumerateDirectoryChildren(downloads));

        // 事件快照：只清理已结束（超过采集静默期）的事件目录，避免打断正在保存的快照。
        var incidents = Path.Combine(_logDir, IncidentsDirName);
        if (Directory.Exists(incidents) && !IsReparsePoint(incidents))
        {
            var cutoff = _now() - IncidentCaptureQuietPeriod;
            foreach (var child in SafeEnumerateDirectories(incidents))
            {
                if (IsReparsePoint(child.FullName)) continue;
                if (IncidentDateDirName.IsMatch(child.Name))
                {
                    foreach (var incident in SafeEnumerateDirectories(child.FullName))
                    {
                        if (IsReparsePoint(incident.FullName)) continue;
                        if (incident.LastWriteTime <= cutoff) entries.Add(DirectoryEntry(incident.FullName));
                    }
                }
                else if (child.LastWriteTime <= cutoff)
                {
                    entries.Add(DirectoryEntry(child.FullName));
                }
            }
        }
        return entries;
    }

    /// <summary>清掉事件快照下已经清空的日期目录，避免留下空壳。</summary>
    private void RemoveEmptyIncidentDateDirs()
    {
        var incidents = Path.Combine(_logDir, IncidentsDirName);
        if (!Directory.Exists(incidents) || IsReparsePoint(incidents)) return;
        foreach (var child in SafeEnumerateDirectories(incidents))
        {
            if (IsReparsePoint(child.FullName) || !IncidentDateDirName.IsMatch(child.Name)) continue;
            try
            {
                if (!child.EnumerateFileSystemInfos().Any()) child.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---------- 更新文件类候选 ----------

    private List<CleanupEntry> EnumerateUpdateEntries()
    {
        var entries = new List<CleanupEntry>();
        if (!Directory.Exists(_assistantDir)) return entries;

        // 助手目录：被改名腾位的 .old 文件 + 旧版回滚备份目录。
        foreach (var file in SafeEnumerateFiles(_assistantDir, "*"))
        {
            if (!OldFileSuffix.IsMatch(Path.GetFileName(file)) || IsReparsePoint(file)) continue;
            entries.Add(FileEntry(file));
        }
        foreach (var dir in SafeEnumerateDirectories(_assistantDir))
        {
            if (!dir.Name.StartsWith(RollbackDirPrefix, StringComparison.Ordinal) || IsReparsePoint(dir.FullName)) continue;
            entries.Add(DirectoryEntry(dir.FullName));
        }

        // BGI 目录：更新时留下的 .old 文件和超过保留期的 _update_backup 备份。
        if (BgiDirectory() is { } bgiDir)
        {
            foreach (var file in SafeEnumerateFiles(bgiDir, "*"))
            {
                if (!OldFileSuffix.IsMatch(Path.GetFileName(file)) || IsReparsePoint(file)) continue;
                entries.Add(FileEntry(file));
            }
            try
            {
                var cutoff = _now().AddDays(-UpdateBackupRetentionDays);
                foreach (var backup in BgiPackageUpdateService.FindExpiredBackups(bgiDir, cutoff))
                    entries.Add(DirectoryEntry(backup.FullName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return entries;
    }

    private string? BgiDirectory()
    {
        string? path;
        try { path = _bgiExePathProvider(); }
        catch { return null; }
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            return string.Equals(dir, _assistantDir, StringComparison.OrdinalIgnoreCase) ? null : dir;
        }
        catch { return null; }
    }

    // ---------- 文件系统辅助 ----------

    private sealed record CleanupEntry(string Path, bool IsDirectory, long Bytes, int FileCount);

    private static CleanupEntry FileEntry(string path)
    {
        long length = 0;
        try { length = new FileInfo(path).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new CleanupEntry(path, false, length, 1);
    }

    private static CleanupEntry DirectoryEntry(string path)
    {
        var (bytes, files) = MeasureDirectory(path);
        return new CleanupEntry(path, true, bytes, files);
    }

    private static List<CleanupEntry> EnumerateDirectoryChildren(string directory)
    {
        var entries = new List<CleanupEntry>();
        try
        {
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                entries.Add(item is DirectoryInfo dir
                    ? DirectoryEntry(dir.FullName)
                    : new CleanupEntry(item.FullName, false, item is FileInfo file ? file.Length : 0, 1));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return entries;
    }

    private static (long Bytes, int Files) MeasureDirectory(string path)
    {
        long bytes = 0;
        var files = 0;
        var dir = new DirectoryInfo(path);
        try
        {
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return default;
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (item is DirectoryInfo sub)
                {
                    var (b, f) = MeasureDirectory(sub.FullName);
                    bytes += b;
                    files += f;
                }
                else if (item is FileInfo file)
                {
                    bytes += file.Length;
                    files++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (bytes, files);
    }

    private static (long Bytes, int DeletedFiles, int SkippedFiles) DeleteDirectory(string path)
    {
        long bytes = 0;
        var deleted = 0;
        var skipped = 0;
        var dir = new DirectoryInfo(path);
        try
        {
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return default;
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                if (item is DirectoryInfo sub)
                {
                    var (b, d, s) = DeleteDirectory(sub.FullName);
                    bytes += b;
                    deleted += d;
                    skipped += s;
                }
                else if (item is FileInfo file)
                {
                    try
                    {
                        var length = file.Length;
                        file.Delete();
                        bytes += length;
                        deleted++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                }
            }
            if (!dir.EnumerateFileSystemInfos().Any()) dir.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        catch (Exception ex) when (ex is DirectoryNotFoundException) { }
        return (bytes, deleted, skipped);
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string directory, string pattern)
    {
        try { return Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<DirectoryInfo> SafeEnumerateDirectories(string directory)
    {
        try { return new DirectoryInfo(directory).EnumerateDirectories().ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}

/// <summary>一类可清理文件的统计（不删除）。</summary>
public sealed record CleanupCategoryPlan(string Title, long Bytes, int FileCount)
{
    public bool HasWork => FileCount > 0 || Bytes > 0;
}

/// <summary>清理前统计结果。</summary>
public sealed record CleanupPlan(CleanupCategoryPlan Logs, CleanupCategoryPlan Updates)
{
    public long TotalBytes => Logs.Bytes + Updates.Bytes;
    public int TotalFileCount => Logs.FileCount + Updates.FileCount;
    public bool HasWork => Logs.HasWork || Updates.HasWork;
}

/// <summary>一次清理的执行结果。</summary>
public sealed record CleanupResult(long FreedBytes, int DeletedFiles, int SkippedFiles, IReadOnlyList<string> Notes);
