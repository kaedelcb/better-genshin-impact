using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.Runtime.Win32;

/// <summary>远程配置组冷启动：在已有前台的桌面 Shell 内发起普通打开请求，不连接输入队列。</summary>
internal static class RemoteGameForeground
{
    // ShellWindows.FindWindowSW(SWC_DESKTOP, SWFO_NEEDDISPATCH) -> 桌面的 ShellFolderView 自动化对象。
    private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private const int DesktopWindowClass = 8;
    private const int NeedDispatch = 1;
    private const uint PeekMessageNoRemove = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowMessage
    {
        public nint Window;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out WindowMessage message, nint window, uint minimum, uint maximum,
        uint remove);

    internal enum ShellLaunch { NotDispatched, Dispatched, OutcomeUnknown }

    internal static bool IsBoundWindow(IGameWindow window)
        => User32.GetWindowThreadProcessId(window.Handle, out var pid) != 0 && pid == (uint)window.ProcessId;

    internal static bool UseDirectLaunch(bool remoteColdStart, bool startWithCmd, Func<ShellLaunch> shellLaunch)
        => !remoteColdStart || startWithCmd || shellLaunch() == ShellLaunch.NotDispatched;

    // 必须从本会话的 STA 调用。COM 调用一旦开始，即使返回异常也不直接再启动一份游戏。
    internal static ShellLaunch StartFromForegroundShell(string path, string arguments, string directory,
        CancellationToken ct, ILogger logger)
    {
        ct.ThrowIfCancellationRequested();
        var foreground = User32.GetForegroundWindow();
        if (!TryGetIdleShell(foreground, out var shellPid)) return ShellLaunch.NotDispatched;

        object? windows = null, browser = null, view = null, shell = null;
        var dispatching = false;
        try
        {
            var type = Type.GetTypeFromCLSID(ShellWindowsClass, throwOnError: true)!;
            windows = Activator.CreateInstance(type);
            if (windows is null) return ShellLaunch.NotDispatched;
            object location = 0;
            object? root = null;
            int desktopHandle;
            browser = ((dynamic)windows).FindWindowSW(ref location, ref root, DesktopWindowClass,
                out desktopHandle, NeedDispatch);
            if (browser is null || User32.GetWindowThreadProcessId((nint)desktopHandle, out var desktopPid) == 0
                || desktopPid != shellPid) return ShellLaunch.NotDispatched;
            view = ((dynamic)browser).Document;
            if (view is null) return ShellLaunch.NotDispatched;
            shell = ((dynamic)view).Application;
            if (shell is null) return ShellLaunch.NotDispatched;

            // 解析 COM 对象期间，用户可能已切到别处，或停止了任务。
            if (User32.GetForegroundWindow() != foreground || !TryGetIdleShell(foreground, out var currentPid)
                || currentPid != shellPid) return ShellLaunch.NotDispatched;
            ct.ThrowIfCancellationRequested();
            dispatching = true;
            ((dynamic)shell).ShellExecute(path, arguments, directory, "open", (int)ShowWindowCommand.SW_SHOWNORMAL);
            logger.LogInformation("[远程冷启动焦点] 已通过本会话前台桌面启动原神，等待原神窗口");
            return ShellLaunch.Dispatched;
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException or InvalidCastException)
        {
            logger.LogWarning(ex, "[远程冷启动焦点] 桌面启动{State}", dispatching ? "结果未确认，不重复启动" : "入口不可用，沿用普通启动");
            return dispatching ? ShellLaunch.OutcomeUnknown : ShellLaunch.NotDispatched;
        }
        finally
        {
            // 仅释放此方法获取的 COM 引用，不强制释放其他调用方可能共享的 RCW。
            ReleaseComReference(shell);
            ReleaseComReference(view);
            ReleaseComReference(browser);
            ReleaseComReference(windows);
        }
    }

    internal static void Request(IGameWindow window, Action verifyOwnership, ILogger logger)
    {
        verifyOwnership();
        if (!IsBoundWindow(window)) return;
        var target = window.Handle;
        if (window.IsForeground && !window.IsMinimized) return;
        if (User32.IsHungAppWindow(target)) return;

        var previous = (nint)User32.GetForegroundWindow();
        var requested = TryActivateWindow(target, out var after, window.ProcessId);
        logger.LogDebug("[远程冷启动焦点] 窗口激活：目标={Target} 目标PID={TargetPid} 前台前={Before} 前台后={After} 返回={Requested} 已确认={Confirmed}",
            target, window.ProcessId, DescribeWindow(previous), DescribeWindow(after), requested, IsForegroundProcess(after, window.ProcessId));
    }

    /// <summary>
    /// 从当前调用线程发起目标窗口激活，并以最终前台所属进程作为成功条件。
    /// Windows 的 SetForegroundWindow 返回 true 只表示请求被接受，不能代表前台已经切换。
    /// </summary>
    internal static bool TryActivateWindow(nint target, out nint after, int expectedProcessId = 0)
    {
        after = (nint)User32.GetForegroundWindow();
        if (target == 0 || !User32.IsWindow(target)) return false;
        var targetThread = User32.GetWindowThreadProcessId(target, out var targetPid);
        if (targetThread == 0 || expectedProcessId > 0 && targetPid != (uint)expectedProcessId) return false;
        expectedProcessId = expectedProcessId > 0 ? expectedProcessId : (int)targetPid;
        // 最小化还原不依赖当前是否存在前台线程。还原后重新读取前台，避免使用旧输入队列。
        if (User32.IsIconic(target))
        {
            _ = User32.ShowWindow(target, ShowWindowCommand.SW_RESTORE);
            after = (nint)User32.GetForegroundWindow();
        }
        if (IsForegroundProcess(after, expectedProcessId)) return !User32.IsIconic(target);

        // 焦点恢复通常由后台任务线程触发。Windows 只允许前台线程或与前台线程
        // 共享输入队列的线程可靠地调用 SetForegroundWindow。之前错误地把
        // "前台线程" 和 "游戏线程" 互相绑定，实际调用激活的 BGI 线程仍不具备
        // 前台权限，导致 GameViewer 等任意前台程序占用焦点时长期切不回来。
        // 让当前线程接入当前前台线程，调用完成后立即解除，避免长期改变输入队列。
        var foregroundThread = User32.GetWindowThreadProcessId(after, out _);
        var currentThread = GetCurrentThreadId();
        if (currentThread == 0) return false;
        _ = PeekMessageW(out _, 0, 0, 0, PeekMessageNoRemove);
        // 前台暂为空时也可直接请求激活，随后以实际前台确认结果。
        var attached = foregroundThread != 0 && currentThread != foregroundThread
            && User32.AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            if (User32.GetForegroundWindow() != after) return false;
            if (User32.IsIconic(target)) User32.ShowWindow(target, ShowWindowCommand.SW_RESTORE);
            _ = User32.BringWindowToTop(target);
            _ = User32.SetForegroundWindow(target);
            after = (nint)User32.GetForegroundWindow();
            return !User32.IsIconic(target) && IsForegroundProcess(after, expectedProcessId);
        }
        finally
        {
            if (attached) _ = User32.AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    internal static bool IsForegroundProcess(nint foreground, int expectedProcessId)
    {
        if (foreground == 0 || expectedProcessId <= 0
            || User32.GetWindowThreadProcessId(foreground, out var foregroundPid) == 0) return false;
        return foregroundPid == (uint)expectedProcessId;
    }

    private static string DescribeWindow(nint handle)
    {
        if (handle == 0 || User32.GetWindowThreadProcessId(handle, out var pid) == 0) return $"{handle}(pid=0)";
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return $"{handle}(pid={pid},name={process.ProcessName})";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return $"{handle}(pid={pid},name=unknown)";
        }
    }

    private static bool TryGetIdleShell(HWND foreground, out uint shellPid)
    {
        shellPid = 0;
        var foregroundThread = User32.GetWindowThreadProcessId(foreground, out var foregroundPid);
        if (foregroundThread == 0 || User32.GetWindowThreadProcessId(User32.GetShellWindow(), out shellPid) == 0)
            return false;
        var className = new StringBuilder(128);
        if (User32.GetClassName(foreground, className, className.Capacity) == 0
            || !IsShellSurface(foregroundPid, shellPid, className.ToString()) || User32.IsHungAppWindow(foreground)) return false;
        var info = new User32.GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<User32.GUITHREADINFO>() };
        const User32.GUIThreadInfoFlags busy = User32.GUIThreadInfoFlags.GUI_INMENUMODE
            | User32.GUIThreadInfoFlags.GUI_INMOVESIZE | User32.GUIThreadInfoFlags.GUI_POPUPMENUMODE
            | User32.GUIThreadInfoFlags.GUI_SYSTEMMENUMODE;
        return User32.GetGUIThreadInfo(foregroundThread, ref info) && (info.flags & busy) == 0 && info.hwndCapture.IsNull;
    }

    internal static bool IsShellSurface(uint foregroundPid, uint shellPid, string className)
        => shellPid != 0 && foregroundPid == shellPid
            && className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    private static void ReleaseComReference(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) _ = Marshal.ReleaseComObject(value);
    }
}
