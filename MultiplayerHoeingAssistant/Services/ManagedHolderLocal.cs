using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace MultiplayerHoeingAssistant.Services;

internal static class ManagedHolderLocal
{
    internal sealed record Login(string Account, string Sid, int SessionId, long LogonTime);
    internal readonly record struct ProcessKey(int Id, long Started);

    // 不接受来自房间的账号、会话号、程序或参数。授权和执行时都核对当前登录人。
    internal static Login? CurrentLogin()
    {
        if (AssistantDataDirectory.IsExplicit || !Environment.UserInteractive
            || !string.Equals(Path.GetFileName(Environment.ProcessPath), "MultiplayerHoeingAssistant.exe", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            using var process = Process.GetCurrentProcess();
            var session = process.SessionId;
            if (session <= 0) return null;
            using var user = WindowsIdentity.GetCurrent();
            var account = WindowsSessionIdentity.GetUserName(session);
            if (user.User is not { } sid || string.IsNullOrWhiteSpace(account) || account.EndsWith('\\')
                || !sid.Equals(new NTAccount(account).Translate(typeof(SecurityIdentifier)))) return null;
            // 启动器所在 Windows 用户要保持常驻，同一用户不能同时作为自动注销对象。
            if (Mutex.TryOpenExisting($@"Global\NexusBGI_HostLauncher_{sid.Value}", out var launcher))
            {
                launcher.Dispose();
                return null;
            }
            return new(account, sid.Value, session, WindowsSessionIdentity.GetLogonTime(session));
        }
        catch { return null; }
    }

    // EWX_LOGOFF = 0。只请求当前交互用户正常退出，应用可以取消，返回值不能证明已经退出。
    internal static bool RequestOwnLogoff(Login authorized) => CurrentLogin() is { } local && local == authorized && ExitWindowsEx(0, 0);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ExitWindowsEx(uint flags, uint reason);

    // null 仅指严格枚举确认本会话没有目标。身份不明或多实例都不能据此推进下线。
    internal static ProcessKey? Bgi(string configuredPath)
    {
        if (!BgiProcessMonitor.TryGetCurrentSessionBgiProcessesStrict(out var processes, out _))
            throw new InvalidOperationException("无法核对本机会话的 BGI 进程");
        try
        {
            if (processes.Length == 0) return null;
            if (processes.Length != 1 || string.IsNullOrWhiteSpace(configuredPath)
                || !BgiProcessMonitor.IsConfirmedCurrentSessionBgiProcess(processes[0], configuredPath))
                throw new InvalidOperationException("无法确认唯一的本机 BGI 执行目标");
            return new(processes[0].Id, processes[0].StartTime.ToUniversalTime().Ticks);
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static ProcessKey? Game()
    {
        using var current = Process.GetCurrentProcess();
        var session = current.SessionId;
        ProcessKey? game = null;
        foreach (var name in new[] { "YuanShen", "GenshinImpact" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    if (process.SessionId != session || process.HasExited) continue;
                    if (game is not null) throw new InvalidOperationException("本机会话有多个游戏进程");
                    game = new(process.Id, process.StartTime.ToUniversalTime().Ticks);
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return game;
    }
}
