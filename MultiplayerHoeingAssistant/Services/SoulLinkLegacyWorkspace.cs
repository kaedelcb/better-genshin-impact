using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>Hosts the selected 7.3.1 top-level window using its existing Show/UiPage command. Never reparents its RDP controls.</summary>
internal sealed class SoulLinkLegacyWorkspace : IDisposable
{
    private readonly string _exe;
    private readonly (int ProcessId, int SessionId, long StartTicksUtc) _identity;
    private readonly nint _window, _owner, _originalOwner;
    private readonly Placement _previous;
    private readonly bool _wasVisible;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _visibility;
    private WorkspaceCommand _frame;
    private bool _hiddenByAssistant, _disposed;

    private SoulLinkLegacyWorkspace(string exe, (int ProcessId, int SessionId, long StartTicksUtc) identity,
        nint hwnd, nint owner, Placement previous, bool wasVisible, WorkspaceCommand frame)
    {
        (_exe, _identity, _window, _owner, _previous, _wasVisible, _frame) = (exe, identity, hwnd, owner, previous, wasVisible, frame);
        _originalOwner = GetWindow(hwnd, 4);
        _dispatcher = Dispatcher.CurrentDispatcher;
        _visibility = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
        _visibility.Tick += (_, _) => { if (!UpdateFrame()) Restore(false); };
        if (System.Windows.Application.Current is { } app) app.Exit += OnAssistantExit;
    }

    internal static async Task<SoulLinkLegacyWorkspace> OpenAsync(string exe, WorkspaceCommand frame, CancellationToken ct)
    {
        var owner = (nint)frame.Owner;
        if (!IsOwnedBy(owner, Environment.ProcessId)) throw new InvalidOperationException("无法核实助手工作区窗口。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(23));
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName(exe), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(deadline.Token);
            var identity = VerifyPeer(pipe, exe);
            var window = FindMainWindow(identity.ProcessId);
            bool visible = window != 0 && IsWindowVisible(window);
            var previous = new Placement { Length = Marshal.SizeOf<Placement>() };
            bool saved = window != 0 && GetWindowPlacement(window, ref previous);
            if (window == 0 || !visible || IsIconic(window))
            {
                await ShowAsync(pipe, null, deadline.Token);
                while ((window = FindMainWindow(identity.ProcessId)) == 0)
                    await Task.Delay(75, deadline.Token);
                // The original tray startup may report WPF Normal while its HWND is still minimized.
                // Restore only the verified 7.3.1 window, without changing its process or configuration.
                if (IsWindowEnabled(window) && (IsIconic(window) || !IsWindowVisible(window))) ShowWindow(window, 4);
                if (IsIconic(window) || !IsWindowVisible(window))
                    throw new InvalidOperationException("SoulLink 尚未还原主窗口，请先处理原窗口的提示。");
            }
            if (!IsOwnedBy(window, identity.ProcessId) || !HasStandaloneOwner(window, identity.ProcessId) || !IsWindowEnabled(window))
                throw new InvalidOperationException("SoulLink 正在显示对话框或窗口已被其他程序承载，请先交回独立窗口。");
            if (!saved && !GetWindowPlacement(window, ref previous)) throw new Win32Exception(Marshal.GetLastWin32Error());
            ct.ThrowIfCancellationRequested();
            var workspace = new SoulLinkLegacyWorkspace(exe, identity, window, owner, previous, visible || !saved, frame);
            try
            {
                SetOwner(window, owner);
                if (!workspace.UpdateFrame()) throw new InvalidOperationException("无法将 SoulLink 放入当前工作区。");
                workspace._visibility.Start();
                return workspace;
            }
            catch { workspace.Dispose(); throw; }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidOperationException("未等到 SoulLink 7.3.1 原窗口，请检查程序是否已启动，或是否有弹窗等待处理。"); }
    }

    internal Task<WorkspaceReply> SendAsync(WorkspaceCommand command, CancellationToken ct) =>
        _dispatcher.InvokeAsync(() => SendOnUiAsync(command, ct), DispatcherPriority.Normal, ct).Task.Unwrap();

    private async Task<WorkspaceReply> SendOnUiAsync(WorkspaceCommand command, CancellationToken ct)
    {
        if (_disposed || !OwnsWindow()) return new(false, "SoulLink 窗口已变更，请重新打开工作区。");
        switch (command.Command)
        {
            case "layout":
                if (_owner != (nint)command.Owner) return new(false, "助手窗口已变更。");
                _frame = command;
                return UpdateFrame() ? new(true, "") : new(false, "SoulLink 窗口已变更，请重新打开工作区。");
            case "page" when command.Page is "console" or "rdp-settings" or "remote" or "launch":
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    using var pipe = new NamedPipeClientStream(".", PipeName(_exe), PipeDirection.InOut,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
                    await pipe.ConnectAsync(deadline.Token);
                    if (VerifyPeer(pipe, _exe) != _identity || _disposed || !OwnsWindow())
                        return new(false, "SoulLink 窗口已变更，请重新打开工作区。");
                    await ShowAsync(pipe, command.Page, deadline.Token);
                }
                return UpdateFrame() ? new(true, "") : new(false, "SoulLink 窗口已变更，请重新打开工作区。");
            case "tray": return new(true, "请使用 SoulLink 原有托盘图标。");
            case "show":
            case "release":
                Restore(command.Command == "show");
                return new(true, command.Command == "show" ? "已交还 SoulLink 独立窗口。" : "已释放工作区。");
            default: return new(false, "请通过 SoulLink 原窗口或托盘执行此操作。");
        }
    }

    private bool UpdateFrame()
    {
        if (!OwnsWindow() || !IsOwnedBy(_owner, Environment.ProcessId)) return false;
        var dpi = SetThreadDpiAwarenessContext((nint)(-4));
        try { return UpdateFrameInPhysicalPixels(); }
        finally { if (dpi != 0) SetThreadDpiAwarenessContext(dpi); }
    }

    private bool UpdateFrameInPhysicalPixels()
    {
        var foreground = GetForegroundWindow();
        bool mayShow = _frame.Visible && IsWindowVisible(_owner) && !IsIconic(_owner) &&
            (foreground == _owner || IsOwnedBy(foreground, _identity.ProcessId));
        if (!mayShow || !ContainsFrame())
        {
            if (IsWindowVisible(_window)) { ShowWindow(_window, 0); _hiddenByAssistant = true; }
            return true;
        }
        // Don't interfere with an owned SoulLink dialog or reopen a window the user closed to tray.
        if (!IsWindowEnabled(_window) || (!IsWindowVisible(_window) && !_hiddenByAssistant)) return true;
        if (_hiddenByAssistant)
        {
            ShowWindow(_window, 4); // SW_SHOWNOACTIVATE
            _hiddenByAssistant = false;
        }
        if (IsIconic(_window)) ShowWindow(_window, 4);
        if (IsIconic(_window)) return false;
        bool Fits() => GetWindowRect(_window, out var rect) && rect.L == _frame.X && rect.T == _frame.Y &&
            rect.R - rect.L == _frame.Width && rect.B - rect.T == _frame.Height;
        // The 7.3.1 standalone window handles WM_GETMINMAXINFO for interactive resizing.
        // Apply the verified workspace rectangle without WM_WINDOWPOSCHANGING clamping it back to desktop dimensions.
        const uint positionHostedWindow = 0x0400 | 0x0010 | 0x0004; // NOSENDCHANGING | NOACTIVATE | NOZORDER
        return Fits() || SetWindowPos(_window, 0, _frame.X, _frame.Y, _frame.Width, _frame.Height, positionHostedWindow) && Fits();
    }

    private bool ContainsFrame() => _frame.Width >= 160 && _frame.Height >= 120 && GetWindowRect(_owner, out var r) &&
        _frame.X >= r.L && _frame.Y >= r.T && (long)_frame.X + _frame.Width <= r.R && (long)_frame.Y + _frame.Height <= r.B;

    private bool OwnsWindow() => IsOwnedBy(_window, _identity.ProcessId) && GetWindow(_window, 4) == _owner;

    private void OnAssistantExit(object sender, System.Windows.ExitEventArgs args) => Restore(false);

    private void Restore(bool show)
    {
        if (_disposed) return;
        _disposed = true;
        _visibility.Stop();
        if (System.Windows.Application.Current is { } app) app.Exit -= OnAssistantExit;
        if (!OwnsWindow()) return;
        SetOwner(_window, IsOwnedBy(_originalOwner, _identity.ProcessId) ? _originalOwner : 0);
        var placement = _previous;
        if (show) placement.Show = 4;
        SetWindowPlacement(_window, ref placement);
        if (show) { ShowWindow(_window, 4); SetForegroundWindow(_window); }
        else if (!_wasVisible) ShowWindow(_window, 0);
    }

    public void Dispose()
    {
        if (_dispatcher.HasShutdownFinished) return;
        if (_dispatcher.CheckAccess()) Restore(false);
        else _ = _dispatcher.InvokeAsync(() => Restore(false));
    }

    private static string PipeName(string exe)
    {
        var identity = string.Concat(Path.GetFileNameWithoutExtension(exe).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'));
        return (identity.Length == 0 ? "SoulLink" : identity) + ".IPC.v1";
    }

    private static (int ProcessId, int SessionId, long StartTicksUtc) VerifyPeer(NamedPipeClientStream pipe, string exe)
    {
        var identity = WindowsSessionIdentity.GetPipeServerIdentity(pipe);
        using var self = Process.GetCurrentProcess();
        using var peer = Process.GetProcessById(identity.ProcessId);
        if (identity.SessionId != self.SessionId || peer.HasExited || peer.StartTime.ToUniversalTime().Ticks != identity.StartTicksUtc ||
            !string.Equals(peer.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("本机 SoulLink 命令通道不是所选安装或不在同一 Windows 会话。");
        return identity;
    }

    private static async Task ShowAsync(NamedPipeClientStream pipe, string? page, CancellationToken ct)
    {
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { Show = true, UiPage = page }).AsMemory(), ct);
        using var reply = JsonDocument.Parse(await reader.ReadLineAsync(ct) ?? throw new IOException("SoulLink 未确认窗口操作。"));
        if (!reply.RootElement.TryGetProperty("Ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new IOException("SoulLink 未确认窗口操作。");
    }

    private static nint FindMainWindow(int pid)
    {
        var candidates = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsOwnedBy(hwnd, pid) || !HasStandaloneOwner(hwnd, pid)) return true;
            var title = new StringBuilder(128);
            GetWindowText(hwnd, title, title.Capacity);
            if (title.ToString() is "SoulLink · 跨会话执行器" or "SoulLink · 挂机验证版" or "SoulLink - DEV (do not use)") candidates.Add(hwnd);
            return true;
        }, 0);
        if (candidates.Count > 1) throw new InvalidOperationException("无法唯一核实 SoulLink 主窗口。");
        return candidates.Count == 1 ? candidates[0] : 0;
    }

    private static bool HasStandaloneOwner(nint hwnd, int pid)
    {
        var owner = GetWindow(hwnd, 4);
        // WPF may use an invisible window in its own process for ShowInTaskbar=false.
        return owner == 0 || IsOwnedBy(owner, pid) && !IsWindowVisible(owner);
    }

    private static bool IsOwnedBy(nint hwnd, int pid) => hwnd != 0 && GetWindowThreadProcessId(hwnd, out var process) != 0 && process == (uint)pid;

    private static void SetOwner(nint hwnd, nint owner)
    {
        SetWindowLongPtr(hwnd, -8, owner); // GWLP_HWNDPARENT sets ownership for a top-level window, not parentage.
        if (GetWindow(hwnd, 4) != owner) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法设置 SoulLink 窗口归属。");
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct Placement { public int Length, Flags, Show, MinX, MinY, MaxX, MaxY; public Rect Bounds; }
    private delegate bool WindowVisitor(nint hwnd, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor callback, nint state);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int size);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect bounds);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref Placement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(nint hwnd, ref Placement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
}
