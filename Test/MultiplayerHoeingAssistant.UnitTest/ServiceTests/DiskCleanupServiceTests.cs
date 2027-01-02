using System.IO;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class DiskCleanupServiceTests
{
    private static readonly DateTime Now = new(2027, 1, 2, 12, 0, 0);

    [Fact]
    public void ScanDoesNotDeleteAndCleanLogsKeepsData()
    {
        using var root = new TempRoot();
        var assistant = root.Dir("assistant");
        var log = Path.Combine(assistant, "log");
        var oldRuntime = Touch(log, "assistant_runtime.2026-12-01.s1.log", "old");
        var oldRuntime2 = Touch(log, "assistant_runtime.2026-12-02.s2.log", "old2");
        var todayRuntime = Touch(log, "assistant_runtime.2027-01-02.s1.log", "today");
        var hang = Touch(log, "hang_20261230_112650.dmp", "dump");
        var screenshot = Touch(log, "avatar_side_classify_error.png", "png");
        var stats = Touch(log, "dodoco_stats.2026-12-30.jsonl", "{}");
        var exceptions = Touch(log, "dodoco_exceptions.2026-12-30.jsonl", "{}");
        var imported = Touch(Path.Combine(log, "imported"), "member.log", "imported");
        var dpiLog = Touch(assistant, "dpi_debug.log", "dpi");
        var debugLog = Touch(assistant, "debug.log", "debug");
        var config = Touch(assistant, "assistant-config.json", "{}");
        var shared = Touch(Path.Combine(assistant, "shared"), "watch_rules.json", "{}");
        var license = Touch(Path.Combine(assistant, "licenses"), "LICENSE", "license");

        var oldIncidentDir = Path.Combine(log, "incidents", "2026-12-30", "20261230_100000_规则");
        var oldIncidentFrame = Touch(oldIncidentDir, "frame.jpg", "jpg");
        Directory.SetLastWriteTime(oldIncidentDir, Now.AddHours(-2));
        var recentIncidentDir = Path.Combine(log, "incidents", "2027-01-02", "20270102_115500_规则");
        var recentIncidentFrame = Touch(recentIncidentDir, "frame.jpg", "jpg");
        Directory.SetLastWriteTime(recentIncidentDir, Now);

        var remoteFile = Touch(Path.Combine(log, "remote_downloads", "服务器-x", "房间-y", "成员-01"), "better-genshin-impact20261201.log", "remote");
        var remoteZip = Touch(Path.Combine(log, "remote_downloads", "服务器-x"), "完整日志-2026-12-21.zip", "zip");

        var service = new DiskCleanupService(assistant, () => null, () => Now);
        var plan = service.Scan();
        Assert.Equal(8, plan.Logs.FileCount); // 2 旧运行日志 + dmp + png + dpi + 1 旧事件目录里的 1 个文件 + 2 个远程下载文件
        Assert.Equal(0, plan.Updates.FileCount);
        Assert.All(new[] { oldRuntime, oldRuntime2, hang, screenshot, dpiLog, oldIncidentFrame, remoteFile, remoteZip },
            path => Assert.True(File.Exists(path)));
        Assert.Equal(
            new FileInfo(oldRuntime).Length + new FileInfo(oldRuntime2).Length + new FileInfo(hang).Length
            + new FileInfo(screenshot).Length + new FileInfo(dpiLog).Length + new FileInfo(oldIncidentFrame).Length
            + new FileInfo(remoteFile).Length + new FileInfo(remoteZip).Length,
            plan.Logs.Bytes);

        var result = service.CleanLogs();
        Assert.Equal(8, result.DeletedFiles);
        Assert.Equal(0, result.SkippedFiles);
        Assert.Equal(plan.Logs.Bytes, result.FreedBytes);

        Assert.False(File.Exists(oldRuntime));
        Assert.False(File.Exists(oldRuntime2));
        Assert.False(File.Exists(hang));
        Assert.False(File.Exists(screenshot));
        Assert.False(File.Exists(dpiLog));
        Assert.False(Directory.Exists(oldIncidentDir));
        Assert.False(Directory.Exists(Path.Combine(log, "incidents", "2026-12-30")));
        Assert.False(File.Exists(remoteFile));
        Assert.False(File.Exists(remoteZip));

        // 非日志数据、正在写的日志和正在采集的事件都保留。
        Assert.True(File.Exists(todayRuntime));
        Assert.True(File.Exists(stats));
        Assert.True(File.Exists(exceptions));
        Assert.True(File.Exists(imported));
        Assert.True(File.Exists(debugLog));
        Assert.True(File.Exists(config));
        Assert.True(File.Exists(shared));
        Assert.True(File.Exists(license));
        Assert.True(File.Exists(recentIncidentFrame));
        Assert.True(Directory.Exists(Path.Combine(log, "remote_downloads")));

        Assert.False(service.Scan().HasWork);
    }

    [Fact]
    public void CleanUpdatesRemovesOldFilesRollbackAndExpiredBackups()
    {
        using var root = new TempRoot();
        var assistant = root.Dir("assistant");
        var bgi = root.Dir("bgi");
        var assistantOld = Touch(assistant, "MultiplayerHoeingAssistant.dll.old-20261113161054380", "old");
        var assistantDll = Touch(assistant, "MultiplayerHoeingAssistant.dll", "dll");
        var rollbackDll = Touch(Path.Combine(assistant, ".rollback-6262083c1"), "MultiplayerHoeingAssistant.dll", "rollback");
        var shortSuffix = Touch(assistant, "something.old-123", "keep");
        var bgiOld = Touch(bgi, "BetterGI.exe.old-20261111000317186", "old");
        var bgiExe = Touch(bgi, "BetterGI.exe", "exe");

        var expiredBackup = Path.Combine(bgi, "_update_backup", "20261220-120000-000");
        Touch(expiredBackup, "BetterGI.exe", "backup");
        Directory.SetCreationTime(expiredBackup, new DateTime(2026, 12, 20, 12, 0, 0));
        Directory.SetLastWriteTime(expiredBackup, new DateTime(2026, 12, 20, 12, 0, 0));
        var recentBackup = Path.Combine(bgi, "_update_backup", "20261231-120000-000");
        Touch(recentBackup, "BetterGI.exe", "backup");
        Directory.SetCreationTime(recentBackup, new DateTime(2026, 12, 31, 12, 0, 0));
        Directory.SetLastWriteTime(recentBackup, new DateTime(2026, 12, 31, 12, 0, 0));
        var manualBackup = Touch(Path.Combine(bgi, "_update_backup", "manual-20261220-120000-000-abc.incomplete"), "BetterGI.exe", "backup");

        var service = new DiskCleanupService(assistant, () => Path.Combine(bgi, "BetterGI.exe"), () => Now);
        var plan = service.Scan();
        Assert.Equal(4, plan.Updates.FileCount);
        Assert.Equal(
            new FileInfo(assistantOld).Length + new FileInfo(rollbackDll).Length + new FileInfo(bgiOld).Length
            + new FileInfo(Path.Combine(expiredBackup, "BetterGI.exe")).Length,
            plan.Updates.Bytes);

        var result = service.CleanUpdates();
        Assert.Equal(4, result.DeletedFiles);
        Assert.Equal(plan.Updates.Bytes, result.FreedBytes);
        Assert.False(File.Exists(assistantOld));
        Assert.False(Directory.Exists(Path.Combine(assistant, ".rollback-6262083c1")));
        Assert.False(File.Exists(bgiOld));
        Assert.False(Directory.Exists(expiredBackup));

        Assert.True(File.Exists(assistantDll));
        Assert.True(File.Exists(shortSuffix));
        Assert.True(File.Exists(bgiExe));
        Assert.True(File.Exists(Path.Combine(recentBackup, "BetterGI.exe")));
        Assert.True(File.Exists(manualBackup));
        Assert.False(service.Scan().HasWork);
    }

    [Fact]
    public void CleanAllSkipsLockedFileAndReportsIt()
    {
        using var root = new TempRoot();
        var assistant = root.Dir("assistant");
        var locked = Touch(assistant, "MultiplayerHoeingAssistant.dll.old-20261113161054380", "old");
        var oldLog = Touch(Path.Combine(assistant, "log"), "assistant_runtime.2026-12-01.s1.log", "log");
        var oldLogLength = new FileInfo(oldLog).Length;
        var service = new DiskCleanupService(assistant, () => null, () => Now);

        CleanupResult result;
        using (var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            result = service.CleanAll();

        Assert.Equal(1, result.DeletedFiles);
        Assert.Equal(1, result.SkippedFiles);
        Assert.Equal(oldLogLength, result.FreedBytes);
        Assert.Contains(result.Notes, note => note.Contains("已跳过 1 个"));
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(oldLog));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(2048, "2 KB")]
    [InlineData(5_368_709_120, "5 GB")]
    [InlineData(3_650_722_201, "3.4 GB")]
    public void FormatBytesUsesBinaryUnits(long bytes, string expected)
        => Assert.Equal(expected, DiskCleanupService.FormatBytes(bytes));

    private static string Touch(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private sealed class TempRoot : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "bgi-cleanup-test-" + Guid.NewGuid().ToString("N"));

        public TempRoot() => Directory.CreateDirectory(_path);

        public string Dir(string name)
        {
            var path = Path.Combine(_path, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(_path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
