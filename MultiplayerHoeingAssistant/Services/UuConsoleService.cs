using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MultiplayerHoeingAssistant.Services;

// 仅管理已安装的 UU 服务。由 UU 自己重新选取桌面，不接收路径、账号、会话号或命令。
internal static class UuConsoleService
{
    internal sealed record Desktop(uint Console, long Logon, int[] Servers)
    {
        internal bool Available => Console is > 0 and < int.MaxValue && Logon > 0;
        internal bool OnConsole => Available && Servers.Length > 0 && Servers.All(id => id == Console);
    }

    private static string InstallRoot()
    {
        using var setup = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Netease\GameViewerSetup");
        if (setup?.GetValue("instDir") is not string root || !Path.IsPathFullyQualified(root) || root.StartsWith(@"\\"))
            throw new Win32Exception(1060);
        return root;
    }

    internal static Desktop Inspect()
    {
        var console = WTSGetActiveConsoleSessionId();
        if (console is 0 or >= int.MaxValue || string.IsNullOrWhiteSpace(WindowsSessionIdentity.GetUserName((int)console)))
            return new(console, 0, []);
        var logon = WindowsSessionIdentity.GetLogonTime((int)console);
        var processes = Process.GetProcessesByName("GameViewerServer");
        try
        {
            var server = Path.Combine(InstallRoot(), "bin", "GameViewerServer.exe");
            var sessions = new List<int>();
            foreach (var process in processes)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, server, StringComparison.OrdinalIgnoreCase))
                        sessions.Add(process.SessionId);
                    else throw new InvalidOperationException("无法核实 UU 被控进程的安装位置");
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            return new(console, logon, sessions.ToArray());
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static async Task<string> RestoreAsync(Func<bool> allowed, CancellationToken ct)
    {
        if (!await UuRemoteClient.StartupGate.WaitAsync(0, ct)) return "busy";
        try
        {
            return await RestoreCoreAsync(Inspect, RestartInstalledServiceAsync, allowed, ct);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5) { return "access_denied"; }
        catch (Win32Exception) { return "service_error"; }
        catch (TimeoutException) { return "service_error"; }
        finally { UuRemoteClient.StartupGate.Release(); }
    }

    internal static async Task<string> RestoreCoreAsync(Func<Desktop> inspect, Func<Func<bool>, Task> restart,
        Func<bool> allowed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!allowed()) return "not_allowed";
        var before = inspect();
        if (!before.Available) return "no_console";
        if (before.OnConsole) return "already_console";
        bool SameDesktop(Desktop now) => now.Console == before.Console && now.Logon == before.Logon;
        bool CanRestart() => !ct.IsCancellationRequested && allowed() && SameDesktop(inspect());
        if (!CanRestart()) return "expired";
        await restart(CanRestart);
        // 服务 Running 不代表桌面已绑定；等待旧进程退出且连续两次只见控制台会话。
        var stable = false;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(400, ct);
            if (!allowed()) return "not_allowed";
            var now = inspect();
            if (!SameDesktop(now)) return "target_changed";
            if (now.OnConsole && stable) return "restored";
            stable = now.OnConsole;
            if (i == 19 && now.Servers.Length != 0) return "wrong_session";
        }
        return "unconfirmed";
    }

    private const uint Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private static async Task RestartInstalledServiceAsync(Func<bool> stillAllowed)
    {
        const string service = "GameViewerService";
        var root = InstallRoot();
        using var registration = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\GameViewerService");
        if (registration?.GetValue("ImagePath") is not string image
            || !image.TrimStart().StartsWith('"' + Path.Combine(root, "GameViewerService.exe") + '"', StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Path.Combine(root, "bin", "GameViewerServer.exe"))) throw new Win32Exception(1060);

        using var manager = OpenSCManager(null, null, 1);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        // 在请求正常停止前一次性取得查询、启动和停止权限，避免只有停止权限却无法恢复。
        using var handle = OpenService(manager, service, 0x04 | 0x10 | 0x20);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        uint State() => QueryServiceStatus(handle, out var status) ? status.State : throw new Win32Exception(Marshal.GetLastWin32Error());
        async Task WaitUntil(uint expected, uint pending)
        {
            // 停止已受理就继续等到可以恢复，不能因为请求端的等待窗口结束而把服务留在停止状态。
            for (var i = 0; ; i++)
            {
                var state = State();
                if (state == expected || (pending == StopPending && state is Running or StartPending)) return;
                if (state != pending || i >= (pending == StopPending ? 90 : 35)) throw new TimeoutException();
                await Task.Delay(i < 35 ? 200 : 1000);
            }
        }
        var initial = State();
        if (initial == StartPending) { await WaitUntil(Running, StartPending); return; }
        if (initial is not (Running or Stopped) || !stillAllowed()) throw new OperationCanceledException();
        if (initial == Running)
        {
            if (!ControlService(handle, 1, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            // 已经请求停止时，即使请求方断开或取消，仍须恢复原本运行的服务。
            await WaitUntil(Stopped, StopPending);
        }
        if (!StartService(handle, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != 1056)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        await WaitUntil(Running, StartPending);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { internal uint Type, State, Accepted, Error, ServiceError, Checkpoint, WaitHint; }
    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(ServiceHandle service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartService(ServiceHandle service, int count, IntPtr args);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr handle);
}
