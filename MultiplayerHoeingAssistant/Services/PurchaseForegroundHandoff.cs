using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MultiplayerHoeingAssistant.Services;

// 只有前台助手可以把激活权限交给本机已校验的 BGI。游戏窗口由 BGI 按绑定句柄激活，助手不枚举或选择游戏。
internal static class PurchaseForegroundHandoff
{
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    internal static bool IsForeground(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        return handle != 0 && handle == GetForegroundWindow();
    }

    internal static bool Grant(Window window, int processId, Action<string> log)
    {
        if (processId <= 0 || !IsForeground(window)) return false;
        var granted = AllowSetForegroundWindow((uint)processId);
        var error = granted ? 0 : Marshal.GetLastWin32Error();
        log($"[狗粮团购] 前台助手向绑定 BGI 交接激活权限，PID={processId}，授权={granted}，错误={error}");
        return granted;
    }

    internal static bool IsLocalGame(nint handle)
    {
        if (GetWindowThreadProcessId(handle, out var pid) == 0) return false;
        try
        {
            using var self = Process.GetCurrentProcess();
            using var target = Process.GetProcessById((int)pid);
            return target.SessionId == self.SessionId && StartupFlowRunner.IsPurchaseGameProcess(target.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    // 只决定是否收起助手，不以进程名判断任务能否发送游戏输入。不得占住团购同步循环等待 BGI。
    internal static async Task MinimizeOnceGameActiveAsync(Window window, Func<bool> current, Func<nint, bool> isGame,
        Action<string> log, CancellationToken ct)
    {
        var source = new WindowInteropHelper(window).Handle;
        for (var i = 0; i < 50; i++)
        {
            await Task.Delay(100, ct);
            if (!window.IsVisible || window.WindowState == WindowState.Minimized) return;
            var foreground = GetForegroundWindow();
            if (foreground == 0 || foreground == source) continue;
            if (!ct.IsCancellationRequested && current() && isGame(foreground) && foreground == GetForegroundWindow())
            {
                window.WindowState = WindowState.Minimized;
                log($"[狗粮团购] 前台已切到游戏窗口 {foreground}，已最小化助手主窗口");
            }
            return;
        }
    }
}
