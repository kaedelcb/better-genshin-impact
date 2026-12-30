using System;
using System.Diagnostics;
using System.Windows;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.View;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Service;

/// <summary>管理当前桌面主实例的展示和退出联动。关闭设置后解除联动。</summary>
internal static class AssistantPresentation
{
    private static Process? _owner;
    private static string? _notice;
    private static volatile bool _hidden;
    internal static bool Hidden => _hidden;
    internal static bool Managed => _owner != null;
    internal static int? OwnerId => _owner?.Id;

    internal static void Initialize()
    {
        var options = CommandLineOptions.Instance;
        if (options.HasExplicitInstanceType || options.AssistantProcessId is not int pid) return;
        if (Attach(pid)) _hidden = true;
        else if (options.RestartFromProcessId is null)
            throw new InvalidOperationException("启动助手已退出或身份无法确认，取消后台启动。");
    }

    private static bool Attach(int pid)
    {
        if (_owner != null) return _owner.Id == pid && !_owner.HasExited;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            using var current = Process.GetCurrentProcess();
            if (process.SessionId != current.SessionId || process.HasExited
                || !process.ProcessName.Equals("MultiplayerHoeingAssistant", StringComparison.OrdinalIgnoreCase))
                return false;
            var owner = process;
            owner.Exited += (_, _) => Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(_owner, owner)) ExitWithAssistant();
            }));
            owner.EnableRaisingEvents = true;
            if (owner.HasExited) return false;
            _owner = owner;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
        finally
        {
            if (!ReferenceEquals(_owner, process)) process?.Dispose();
        }
    }

    internal static void BindStartupWindow(MainWindow window)
    {
        if (Hidden) window.PrepareHiddenStartup();
    }

    internal static object Apply(int pid, string action)
    {
        if (Application.Current.MainWindow is not MainWindow window)
            throw new InvalidOperationException("BGI 主窗口尚未就绪");
        if (action == "release")
        {
            if (_owner?.Id == pid) Release();
        }
        else
        {
            if (action is not ("hide" or "show" or "sync")) throw new ArgumentException("未知的 BGI 显示操作");
            var alreadyManaged = Managed;
            if (!Attach(pid)) throw new InvalidOperationException("无法确认当前助手进程，或 BGI 已由另一助手管理");
            if (action == "show") ShowForUser(window);
            else if (action == "hide" || !alreadyManaged) Hide(window);
        }
        return new { managed = Managed, hidden = Hidden, notice = _notice };
    }

    // IPC 断线、重连和切换通道都不代表退出。只跟随已核验的助手进程句柄。
    private static void ExitWithAssistant()
    {
        _owner?.Dispose();
        _owner = null;
        Application.Current.Shutdown();
    }

    private static void Release()
    {
        var wasHidden = _hidden;
        _owner?.Dispose();
        _owner = null;
        _hidden = false;
        if (Application.Current?.MainWindow is not MainWindow window) return;
        window.UpdateTray();
        if (wasHidden) window.ShowForUser();
        RefreshOverlays();
    }

    internal static void Hide(MainWindow window)
    {
        _hidden = true;
        window.UpdateTray();
        window.HideForAssistant();
        RefreshOverlays();
        Publish();
    }

    internal static void ShowForUser(MainWindow window)
    {
        _hidden = false;
        _notice = null;
        window.ShowForUser();
        RefreshOverlays();
        Publish();
    }

    private static void RefreshOverlays()
    {
        (App.GetService<Core.Mask.IMaskWindowHost>() as View.Mask.MaskWindowHost)?.RefreshPresentation();
        if (!Hidden) return;
        HtmlMaskWindow.HideAll();
        PictureInPictureService.Hide();
        GameTask.AutoCombo.AutoComboTreeWindowService.Instance.Hide();
    }

    internal static void Toast(string message, Action show)
    {
        if (Hidden) Notify(message);
        else show();
    }

    internal static void Notify(string message)
    {
        _notice = message;
        App.GetLogger<MainWindow>().LogWarning("[助手后台] {Message}", message);
        Publish();
    }

    private static void Publish()
    {
        if (Managed) ExternalInterfaceEventHub.Instance.Publish(ExternalInterfaceEventNames.AssistantPresentation,
            new { hidden = Hidden, notice = _notice });
    }
}
