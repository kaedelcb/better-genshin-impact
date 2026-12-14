using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MultiplayerHoeingAssistant.Views;

/// <summary>Temporary, opt-in fullscreen for the assistant-owned workspace, not either RDP desktop.</summary>
internal sealed class WorkspaceFullscreen : IDisposable
{
    private readonly Window _window;
    private readonly IntPtr _handle;
    private readonly WindowStyle _style;
    private readonly ResizeMode _resize;
    private Placement _prior;
    private bool _restored;

    internal WorkspaceFullscreen(Window window)
    {
        window.Dispatcher.VerifyAccess();
        _window = window;
        _handle = new WindowInteropHelper(window).Handle;
        _style = window.WindowStyle;
        _resize = window.ResizeMode;
        _prior = new Placement { Length = Marshal.SizeOf<Placement>() };
        var screen = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(_handle, 2);
        if (_handle == IntPtr.Zero || monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref screen) || !GetWindowPlacement(_handle, ref _prior))
            throw new InvalidOperationException("无法读取助手当前所在屏幕和窗口的位置。");
        try
        {
            window.WindowState = WindowState.Normal;
            window.WindowStyle = WindowStyle.None;
            window.ResizeMode = ResizeMode.NoResize;
            var target = screen.Bounds;
            if (!SetWindowPos(_handle, IntPtr.Zero, target.Left, target.Top, target.Right - target.Left, target.Bottom - target.Top, 0x0034))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法进入工作区全屏。");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_restored) return;
        _restored = true;
        if (new WindowInteropHelper(_window).Handle != _handle) return;
        _window.WindowStyle = _style;
        _window.ResizeMode = _resize;
        SetWindowPlacement(_handle, ref _prior);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Bounds, WorkArea; public int Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct Placement
    {
        public int Length, Flags, ShowCommand, MinX, MinY, MaxX, MaxY;
        public Rect Normal;
    }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowPlacement(IntPtr hwnd, ref Placement value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPlacement(IntPtr hwnd, ref Placement value);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
