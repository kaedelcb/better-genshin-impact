using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.Runtime.Win32;

/// <summary>一次远程启动阶段内，收起挡住前台的 Windows 开始菜单或搜索，不关闭进程、不改系统设置。</summary>
internal sealed class RemoteStartOverlayRecovery(bool duringTask = false)
{
    private string LogPrefix => duringTask ? "[运行中焦点] " : "[远程冷启动焦点] ";
    private static readonly User32.VK[] HeldKeys =
        [User32.VK.VK_LWIN, User32.VK.VK_RWIN, User32.VK.VK_MENU, User32.VK.VK_CONTROL,
            User32.VK.VK_SHIFT, User32.VK.VK_ESCAPE];
    private static readonly int CurrentSessionId = GetCurrentSessionId();
    private readonly DismissalBudget _budget = new();
    private bool _handoffPending;
    private bool _loggedHandoffRequest;

    /// <summary>先处理系统界面，再独立确认或请求目标原神窗口的前台；不依赖当前游戏截图。</summary>
    internal bool PrepareGameForeground(IGameWindow window, Action verifyOwnership, ILogger logger)
        => PrepareGameForegroundCore(window, verifyOwnership, logger, onlyAfterOverlay: false) == true;

    // null 表示未检测到系统界面、也没有待完成的交接，运行中沿用原有普通失焦行为。
    internal bool? RecoverDuringTask(IGameWindow window, Action verifyOwnership, ILogger logger)
        => PrepareGameForegroundCore(window, verifyOwnership, logger, onlyAfterOverlay: true);

    internal bool HasPendingHandoff => _handoffPending;

    private bool? PrepareGameForegroundCore(IGameWindow window, Action verifyOwnership, ILogger logger, bool onlyAfterOverlay)
    {
        var overlayPresent = TryRecover(verifyOwnership, logger, window.Handle);
        if (overlayPresent) _handoffPending = true;
        if (onlyAfterOverlay && !_handoffPending) return null;

        return CheckGameForeground(overlayPresent, _budget.CanTryActivationDespiteOverlay(Environment.TickCount64),
            verifyOwnership, () =>
            {
                if (!window.IsForeground) return false;
                if (_handoffPending)
                    logger.LogInformation(LogPrefix + " 前台交接完成：实际前台已为原神窗口 {Target}", window.Handle);
                _handoffPending = false;
                _loggedHandoffRequest = false;
                _budget.ObserveForeground(window.Handle, window.Handle);
                return true;
            }, () =>
            {
                if (_handoffPending && !_loggedHandoffRequest)
                {
                    _loggedHandoffRequest = true;
                    logger.LogInformation(LogPrefix + " {State}，请求切回原神窗口 {Target}，当前前台 {Foreground}",
                        overlayPresent ? "系统界面仍在前台且 Esc 尝试已结束" : "系统界面已离开前台",
                        window.Handle, (nint)User32.GetForegroundWindow());
                }
                RemoteGameForeground.Request(window, verifyOwnership, logger);
            });
    }

    internal static bool CheckGameForeground(bool overlayPresent, bool allowActivationDespiteOverlay,
        Action verifyOwnership, Func<bool> isGameForeground, Action requestGameForeground)
    {
        verifyOwnership();
        if (isGameForeground()) return true;
        if (!overlayPresent || allowActivationDespiteOverlay)
        {
            verifyOwnership();
            requestGameForeground();
        }
        // 请求激活不等于已经切换；下一轮确认前台后才能使用新画面或发游戏输入。
        return false;
    }

    /// <summary>true 表示观察到系统界面挡住前台；调用方在新一轮确认窗口后才做游戏输入。</summary>
    internal bool TryRecover(Action verifyOwnership, ILogger logger, nint verifiedGameWindow = 0)
    {
        verifyOwnership();
        var foreground = (nint)User32.GetForegroundWindow();
        _budget.ObserveForeground(foreground, verifiedGameWindow);
        if (verifiedGameWindow != 0 && foreground == verifiedGameWindow) return false;
        if (!TryIdentify(foreground, out var pid, out var image)) return false;

        if (!_budget.CanAttempt(foreground, Environment.TickCount64)) return true;
        var sent = DismissIfStillForeground(foreground, () => (nint)User32.GetForegroundWindow(),
            () => HeldModifiersOrEscape() || !TryIdentify(foreground, out var currentPid, out _) || currentPid != pid,
            verifyOwnership, () =>
            {
                _budget.RecordAttempt(foreground, Environment.TickCount64);
                return SendEscape();
            });
        if (sent is { } count)
        {
            logger.LogInformation(LogPrefix + " 收起 Windows 开始菜单/搜索：进程={Process} 窗口={Window} Esc 入队={Count}/2",
                image, foreground, count);
        }
        return true;
    }

    internal async Task RecoverBeforeLaunchAsync(CancellationToken ct, ILogger logger)
    {
        // 第一轮立即尝试收起；仅给 Win 松键和 Shell 处理 Esc 留一点时间，不延长总体启动等待。
        for (var poll = 0; poll < 10; poll++)
        {
            if (!TryRecover(ct.ThrowIfCancellationRequested, logger)) return;
            await Task.Delay(100, ct);
        }
    }

    internal sealed class DismissalBudget
    {
        private int _attempts;
        private long _lastAttemptAt;
        private nint _lastDismissed;

        internal void ObserveForeground(nint foreground, nint verifiedGameWindow)
        {
            // 确认回到本次绑定的原神才结束本轮失焦；桌面、未知窗口或另一程序不刷新预算。
            if (verifiedGameWindow == 0 || foreground != verifiedGameWindow) return;
            _attempts = 0;
            _lastDismissed = 0;
        }

        // 一次 Esc 可能只关闭搜索建议；同一轮失焦最多补一次，不连发。
        internal bool CanAttempt(nint overlay, long now)
            => _attempts < 2 && (overlay != _lastDismissed || now - _lastAttemptAt >= 400);

        // 给第二次 Esc 留出处理时间；之后只允许请求窗口激活，不再发 Esc。
        internal bool CanTryActivationDespiteOverlay(long now)
            => _attempts >= 2 && now - _lastAttemptAt >= 400;

        internal void RecordAttempt(nint overlay, long now)
        {
            _attempts++;
            _lastDismissed = overlay;
            _lastAttemptAt = now;
        }
    }

    internal static uint? DismissIfStillForeground(nint overlay, Func<nint> foreground, Func<bool> cannotSend,
        Action verifyOwnership, Func<uint> sendEscape)
    {
        verifyOwnership();
        if (overlay == 0 || foreground() != overlay || cannotSend()) return null;
        verifyOwnership();
        return foreground() == overlay ? sendEscape() : null;
    }

    private static bool HeldModifiersOrEscape()
    {
        foreach (var key in HeldKeys)
            if ((User32.GetAsyncKeyState((int)key) & 0x8000) != 0) return true;
        return false;
    }

    private static uint SendEscape()
    {
        var down = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_KEYBOARD,
            ki = new User32.KEYBDINPUT { wVk = (ushort)User32.VK.VK_ESCAPE }
        };
        var up = down;
        up.ki = new User32.KEYBDINPUT
        {
            wVk = (ushort)User32.VK.VK_ESCAPE,
            dwFlags = User32.KEYEVENTF.KEYEVENTF_KEYUP
        };
        var size = Marshal.SizeOf<User32.INPUT>();
        // 一次性提交完整的按下/抬起，不走脚本输入通道的多次重试。
        var sent = User32.SendInput(2, new[] { down, up }, size);
        if (sent == 1) _ = User32.SendInput(1, new[] { up }, size);
        return sent;
    }

    private static int GetCurrentSessionId()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }

    private static bool TryIdentify(nint hwnd, out uint pid, out string image)
    {
        image = string.Empty;
        if (User32.GetWindowThreadProcessId(hwnd, out pid) == 0 || pid == 0) return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            if (process.SessionId != CurrentSessionId || process.HasExited) return false;
            var name = process.ProcessName;
            if (!IsOverlayProcessName(name)) return false;
            image = name;
            return IsSystemOverlayImage(process.MainModule?.FileName, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsOverlayProcessName(string name)
        => string.Equals(name, "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "SearchHost", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "SearchApp", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSystemOverlayImage(string? path, string windowsDirectory)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(windowsDirectory)) return false;
        var package = Path.GetDirectoryName(path);
        if (package is null || !string.Equals(Path.GetDirectoryName(package), Path.Combine(windowsDirectory, "SystemApps"),
                StringComparison.OrdinalIgnoreCase)) return false;
        var packageName = Path.GetFileName(package);
        var exe = Path.GetFileName(path);
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        return (string.Equals(exe, "StartMenuExperienceHost.exe", ignoreCase)
                && string.Equals(packageName, "Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy", ignoreCase))
            || (string.Equals(exe, "SearchHost.exe", ignoreCase)
                && (string.Equals(packageName, "MicrosoftWindows.Client.CBS_cw5n1h2txyewy", ignoreCase)
                    || string.Equals(packageName, "MicrosoftWindows.Client.Core_cw5n1h2txyewy", ignoreCase)))
            || (string.Equals(exe, "SearchApp.exe", ignoreCase)
                && string.Equals(packageName, "Microsoft.Windows.Search_cw5n1h2txyewy", ignoreCase));
    }
}
