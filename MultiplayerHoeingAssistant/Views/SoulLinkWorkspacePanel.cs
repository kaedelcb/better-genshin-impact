using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

public sealed class SoulLinkWorkspacePanel : UserControl
{
    private readonly CheckBox _enabled = new() { Content = "启用 SoulLink 桌面工作区" };
    private readonly TextBlock _path = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Grid _area = new() { MinHeight = 180 };
    private readonly WrapPanel _controls = new();
    private readonly Button _open, _browse, _exit;
    private SoulLinkWorkspacePreference _preference = new();
    private SoulLinkWorkspaceClient? _client;
    private CancellationTokenSource? _opening;
    private Window? _owner;
    private WorkspaceFullscreen? _fullscreen;
    private WorkspaceCommand? _lastLayout;
    private bool _loading, _layoutQueued, _layoutActive;

    public SoulLinkWorkspacePanel()
    {
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var setup = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock { Text = "SoulLink 多用户工作区", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 8) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "GoldText");
        setup.Children.Add(title);
        _enabled.SetResourceReference(ForegroundProperty, "GoldText");
        _path.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        setup.Children.Add(_enabled);
        setup.Children.Add(_path);
        var launch = new WrapPanel();
        _browse = Button("选择 SoulLink", PickExecutableAsync);
        _open = Button("打开工作区", OpenWorkspaceAsync);
        launch.Children.Add(_browse);
        launch.Children.Add(_open);
        setup.Children.Add(launch);
        _controls.Children.Add(Button("远程桌面", () => SelectPageAsync("console")));
        _controls.Children.Add(Button("RDP 设置", () => SelectPageAsync("rdp-settings")));
        _controls.Children.Add(Button("账号与会话", () => SelectPageAsync("remote")));
        _controls.Children.Add(Button("快捷动作", () => SelectPageAsync("launch")));
        _controls.Children.Add(Button("全屏 / 退出全屏", ToggleSizeAsync));
        _controls.Children.Add(Button("显示 SoulLink", () => DetachAsync("show")));
        _controls.Children.Add(Button("显示托盘图标", () => SendAsync(new("tray"))));
        _exit = Button("退出 SoulLink", ConfirmExitAsync);
        _controls.Children.Add(_exit);
        _controls.Children.Add(Button("关闭工作区", () => DetachAsync("release")));
        setup.Children.Add(_controls);
        setup.Children.Add(_status);
        layout.Children.Add(setup);
        Grid.SetRow(_area, 1);
        layout.Children.Add(_area);
        Content = layout;
        AutomationProperties.SetName(_area, "SoulLink 原窗口承载区域");
        RefreshOptions();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) LeaveFullscreen();
            QueueLayout();
        };
        IsEnabledChanged += (_, _) => QueueLayout();
        _area.LayoutUpdated += (_, _) =>
        {
            if (_client != null && !_layoutActive && !_layoutQueued && CreateFrame("layout") != _lastLayout) QueueLayout();
        };
        _enabled.Checked += OptionsChanged;
        _enabled.Unchecked += OptionsChanged;
    }

    private Button Button(string label, Func<Task> run)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 5, 6, 4), Padding = new Thickness(8, 3, 8, 3) };
        button.Click += async (_, _) =>
        {
            try { await run(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ArgumentException or OperationCanceledException or System.Text.Json.JsonException)
            { _status.Text = ex is OperationCanceledException ? "操作已取消或 SoulLink 尚未就绪。" : ex.Message; }
        };
        return button;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _preference = SoulLinkWorkspacePreferences.Read();
        _loading = true;
        _enabled.IsChecked = _preference.Enabled;
        _loading = false;
        RefreshOptions();
    }

    private async void OnUnloaded(object sender, RoutedEventArgs e)
    {
        await DetachAsync("release");
    }

    private async void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var next = _preference with { Enabled = _enabled.IsChecked == true };
        try
        {
            SoulLinkWorkspacePreferences.Save(next);
            _preference = next;
            if (!_preference.Enabled) await DetachAsync("release");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _loading = true;
            _enabled.IsChecked = _preference.Enabled;
            _loading = false;
            _status.Text = "无法保存本机 SoulLink 设置。";
        }
        RefreshOptions();
    }

    private void RefreshOptions()
    {
        _path.Text = string.IsNullOrWhiteSpace(_preference.Executable) ? "尚未选择 SoulLink 程序；此功能不会自动安装。" : _preference.Executable;
        _browse.IsEnabled = _preference.Enabled && _client == null && _opening == null;
        _open.IsEnabled = _browse.IsEnabled && !string.IsNullOrWhiteSpace(_preference.Executable);
        _controls.Visibility = _client == null ? Visibility.Collapsed : Visibility.Visible;
        _exit.IsEnabled = _client?.CanExit == true;
        if (!_preference.Enabled) _status.Text = "未启用，不会启动 SoulLink；不影响助手原功能。";
    }

    private Task PickExecutableAsync()
    {
        if (!_preference.Enabled) return Task.CompletedTask;
        var dialog = new OpenFileDialog { Filter = "SoulLink 程序 (*.exe)|*.exe", Title = "选择本机已有的 SoulLink", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return Task.CompletedTask;
        var next = _preference with { Executable = dialog.FileName };
        SoulLinkWorkspacePreferences.Save(next);
        _preference = next;
        RefreshOptions();
        return Task.CompletedTask;
    }

    private async Task OpenWorkspaceAsync()
    {
        if (!_preference.Enabled || _client != null || _opening != null || !IsVisible ||
            Window.GetWindow(this) is not { } window) return;
        using var opening = new CancellationTokenSource();
        _opening = opening;
        BindWindow(window);
        RefreshOptions();
        _area.UpdateLayout();
        var frame = CreateFrame("attach");
        if (frame is not { Visible: true })
        {
            _opening = null;
            BindWindow(null);
            RefreshOptions();
            _status.Text = "请先展开助手窗口，再打开 SoulLink 工作区。";
            return;
        }
        _status.Text = "正在附着已选择的 SoulLink…";
        try
        {
            var client = await SoulLinkWorkspaceClient.OpenAsync(_preference.Executable, frame, opening.Token);
            if (!IsVisible || !_preference.Enabled || !IsEnabled)
            {
                try { await client.SendAsync(new("release"), CancellationToken.None); }
                finally { client.Dispose(); }
                return;
            }
            _client = client;
            _lastLayout = null;
            _status.Text = "正在使用 SoulLink 原界面；接令插件的设置仍由 SoulLink 管理。";
        }
        finally
        {
            _opening = null;
            if (_client == null) BindWindow(null);
            RefreshOptions();
        }
        QueueLayout();
    }

    private void BindWindow(Window? window)
    {
        if (_owner == window) return;
        LeaveFullscreen();
        if (_owner != null)
        {
            _owner.LocationChanged -= WindowEvent;
            _owner.SizeChanged -= WindowSizeChanged;
            _owner.StateChanged -= WindowEvent;
            _owner.Activated -= WindowEvent;
            _owner.Deactivated -= WindowEvent;
        }
        _owner = window;
        if (window == null) return;
        window.LocationChanged += WindowEvent;
        window.SizeChanged += WindowSizeChanged;
        window.StateChanged += WindowEvent;
        window.Activated += WindowEvent;
        window.Deactivated += WindowEvent;
    }

    private void WindowEvent(object? sender, EventArgs e) => QueueLayout(force: true);
    private void WindowSizeChanged(object sender, SizeChangedEventArgs e) => QueueLayout();

    private WorkspaceCommand? CreateFrame(string command)
    {
        if (_owner == null) return null;
        var handle = new WindowInteropHelper(_owner).Handle;
        if (handle == IntPtr.Zero) return null;
        if (!IsVisible || !IsEnabled || !_owner.IsVisible || _owner.WindowState == WindowState.Minimized ||
            _area.ActualWidth < 160 || _area.ActualHeight < 120 || PresentationSource.FromVisual(_area) == null)
            return new(command, handle.ToInt64(), Visible: false);
        try
        {
            var leftTop = _area.PointToScreen(new Point());
            var rightBottom = _area.PointToScreen(new Point(_area.ActualWidth, _area.ActualHeight));
            int x = (int)Math.Ceiling(leftTop.X), y = (int)Math.Ceiling(leftTop.Y);
            int width = (int)Math.Floor(rightBottom.X) - x, height = (int)Math.Floor(rightBottom.Y) - y;
            return new(command, handle.ToInt64(), x, y, width, height);
        }
        catch (InvalidOperationException) { return new(command, handle.ToInt64(), Visible: false); }
    }

    private void QueueLayout(bool force = false)
    {
        if (force) _lastLayout = null;
        if (_client == null || _layoutQueued) return;
        _layoutQueued = true;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            _layoutQueued = false;
            if (_layoutActive || _client == null || CreateFrame("layout") is not { } frame || frame == _lastLayout) return;
            _layoutActive = true;
            _lastLayout = frame;
            try { await SendAsync(frame); }
            finally
            {
                _layoutActive = false;
                if (_client != null && CreateFrame("layout") != _lastLayout) QueueLayout();
            }
        }, DispatcherPriority.Background);
    }

    private Task SelectPageAsync(string page) => SendAsync(new("page", Page: page));

    private async Task SendAsync(WorkspaceCommand request)
    {
        if (_client is not { } client) return;
        try
        {
            var result = await client.SendAsync(request, CancellationToken.None);
            if (!result.Ok && request.Command == "layout" && result.Message.Contains("窗口已变更", StringComparison.Ordinal))
            {
                DropClient();
                _status.Text = result.Message;
            }
            else if (!result.Ok || request.Command != "layout") _status.Text = result.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException)
        {
            if (ReferenceEquals(_client, client))
            {
                DropClient();
                _status.Text = "SoulLink 工作区已离线；未停止 SoulLink 或远程桌面。";
            }
        }
    }

    private async Task DetachAsync(string command)
    {
        _opening?.Cancel();
        if (_client is not { } client) return;
        _client = null;
        try
        {
            var result = await client.SendAsync(new(command), CancellationToken.None);
            _status.Text = result.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException)
        { _status.Text = "已释放本机工作区。"; }
        finally { client.Dispose(); BindWindow(null); RefreshOptions(); }
    }

    private void DropClient()
    {
        _client?.Dispose();
        _client = null;
        BindWindow(null);
        RefreshOptions();
    }

    private Task ToggleSizeAsync()
    {
        if (_fullscreen != null) LeaveFullscreen();
        else if (_client != null && _owner is { } owner && CreateFrame("layout") is { Visible: true })
            _fullscreen = new WorkspaceFullscreen(owner);
        QueueLayout(force: true);
        return Task.CompletedTask;
    }

    private void LeaveFullscreen()
    {
        var fullscreen = _fullscreen;
        _fullscreen = null;
        fullscreen?.Dispose();
    }

    private async Task ConfirmExitAsync()
    {
        if (_client?.CanExit != true || _owner == null) return;
        if (MessageBox.Show(_owner, "退出此次由助手启动的 SoulLink？这会停止 SoulLink 和小号插件接令，并断开其远程画面；不会主动注销 Windows 用户。",
            "退出 SoulLink", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await DetachAsync("exit");
    }
}
