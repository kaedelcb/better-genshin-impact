using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MultiplayerHoeingAssistant.Helpers;

internal static class MemoryLog
{
    private const int MiB = 1024 * 1024;
    private static int _sampling;

    // 只读物理内存字段，其余字段保留原生 MEMORYSTATUSEX 的布局。
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    internal static void Sample()
    {
        if (Interlocked.Exchange(ref _sampling, 1) != 0) return;
        try { RuntimeLog.WriteLine(Capture()); }
        catch (Exception ex) when (!RuntimeLog.IsCritical(ex))
        {
            RuntimeLog.WriteLine($"[MEM] 采样失败={ex.GetType().Name}");
        }
        finally { Volatile.Write(ref _sampling, 0); }
    }

    internal static string Capture()
    {
        using var self = Process.GetCurrentProcess();
        var session = self.SessionId;
        var line = new StringBuilder($"[MEM] Session={session} MiB");
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref status))
            line.Append($" 整机总计={status.TotalPhys / MiB} 可用={status.AvailPhys / MiB} 使用率={status.Load}%");
        else
            line.Append($" 整机读取失败={Marshal.GetLastWin32Error()}");

        AppendProcess(line, "助手", self, session);
        // 每个会话的助手各记自己的进程，避免同机多开时重复统计其他小号。
        foreach (var name in new[] { "BetterGI", "YuanShen", "GenshinImpact" })
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process) AppendProcess(line, name, process, session);
                }
            }
            catch (Exception ex) when (!RuntimeLog.IsCritical(ex))
            {
                line.Append($" {name}枚举失败={ex.GetType().Name}");
            }
        }
        return line.ToString();
    }

    private static void AppendProcess(StringBuilder line, string name, Process process, int session)
    {
        try
        {
            if (process.SessionId != session) return;
            line.Append($" | {name} PID={process.Id} WS={process.WorkingSet64 / MiB} Private={process.PrivateMemorySize64 / MiB}");
        }
        catch (Exception ex) when (!RuntimeLog.IsCritical(ex))
        {
            line.Append($" | {name} PID={process.Id} 读取失败={ex.GetType().Name}");
        }
    }
}
