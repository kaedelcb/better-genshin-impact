using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>
/// BGI 管道和助手单例按 Windows 会话隔离。运行库和仲裁必须同时隔离，计划定义仍由用户共享。
/// 目录归属只在首次升级时确定，不能随其它会话退出、心跳过期、重置或启动次序改变。
/// </summary>
internal static class TaskCenterExecutionScope
{
    internal static string Bind(string dataRoot, int sessionId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sessionId);
        var sessions = Path.Combine(dataRoot, "taskcenter-sessions");
        Directory.CreateDirectory(sessions);
        if ((File.GetAttributes(sessions) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("任务中心会话目录不能指向其他执行目录。");
        var marker = Path.Combine(sessions, "primary-session");
        int primary = RunStore.WithContentionRetry(() =>
        {
            try
            {
                if (!int.TryParse(File.ReadAllText(marker), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    throw new InvalidDataException("无法确认任务中心原运行目录的会话归属，请保留原记录。");
                return id;
            }
            catch (FileNotFoundException)
            {
                // 同用户另一会话还在运行旧版时，保留它的运行和未决任务。并发首次启动只允许
                // 一个实例发布归属，另一方读回胜者。此标记不授予仲裁写权限。
                var owner = LiveLegacyOwner(dataRoot) ?? sessionId;
                var temp = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, owner.ToString(CultureInfo.InvariantCulture));
                    File.Move(temp, marker, overwrite: false);
                    return owner;
                }
                finally { File.Delete(temp); }
            }
        });
        if (primary == sessionId) return dataRoot;
        var separate = Path.Combine(sessions, "Session" + sessionId.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(separate);
        if ((File.GetAttributes(separate) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("任务中心会话目录不能指向其他执行目录。");
        return separate;
    }

    private static int? LiveLegacyOwner(string dataRoot)
    {
        var lease = new ArbitrationLeaseStore(Path.Combine(dataRoot, "arbitration")).Read().File?.Lease;
        if (lease == null || !lease.OwnerEpoch.StartsWith("pid:", StringComparison.Ordinal)
            || !int.TryParse(lease.OwnerEpoch.AsSpan(4), out var pid) || pid <= 0) return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            // PID 已复用时不能让新进程继承旧任务。无法证实时沿用原仲裁校验，不强抢租约。
            return !process.HasExited && process.StartTime.ToUniversalTime() <= lease.AcquiredAtUtc.UtcDateTime
                ? process.SessionId : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }
}
