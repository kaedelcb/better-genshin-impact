using System;
using System.Windows;
using System.Windows.Interop;
using Vanara.PInvoke;

namespace BetterGenshinImpact.View;

/// <summary>保留首次 Show 的页面加载和热键注册，但在窗口首次呈现前遮蔽整个原生窗口。</summary>
internal sealed class HiddenWindowStartup
{
    private readonly Window _window;
    private bool _cloaked;

    internal HiddenWindowStartup(Window window)
    {
        _window = window;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        // 无桌面合成的环境仍保留原先的透明降级路径。
        window.Opacity = 0;
        window.IsHitTestVisible = false;
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            Cloak();
        else
            window.SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs args)
    {
        _window.SourceInitialized -= OnSourceInitialized;
        Cloak();
    }

    private void Cloak()
    {
        var handle = new WindowInteropHelper(_window).Handle;
        _cloaked = DwmApi.DwmSetWindowAttribute(handle, DwmApi.DWMWINDOWATTRIBUTE.DWMWA_CLOAK, true).Succeeded;
    }

    // 正常收起时必须先 Hide 再解除遮蔽；用户提前点「显示 BGI」时则立即恢复。
    internal void Restore()
    {
        _window.SourceInitialized -= OnSourceInitialized;
        _window.Opacity = 1;
        _window.IsHitTestVisible = true;
        _window.ShowActivated = true;
        _window.ShowInTaskbar = true;
        if (_cloaked)
        {
            var handle = new WindowInteropHelper(_window).Handle;
            DwmApi.DwmSetWindowAttribute(handle, DwmApi.DWMWINDOWATTRIBUTE.DWMWA_CLOAK, false).ThrowIfFailed();
            _cloaked = false;
        }
    }
}
