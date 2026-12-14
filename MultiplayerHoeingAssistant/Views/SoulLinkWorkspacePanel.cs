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
    private readonly CheckBox _enabled = new() { Content = "启用 SoulLink 工作区（随助手启动）" };
    private readonly TextBlock _path = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly Grid _area = new() { MinHeight = 180 };
    private readonly Border _card = new();
    private readonly ThirdPartyIntegrationCard _setup;
    private readonly TextBlock _legacyExitHint = new() { Text = "7.3.1 使用原托盘。请从托盘正常退出 SoulLink。",
        Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    private readonly WrapPanel _controls = new();
    private readonly WrapPanel _moreActions = new() { Visibility = Visibility.Collapsed };
    private readonly Dictionary<string, Button> _pages = new();
    private readonly Button _more;
    private readonly Button _open, _browse, _cancel, _exit, _fullscreenButton;
    private string? _selectedPage;
    private SoulLinkWorkspacePreference _preference = new();
    private SoulLinkWorkspaceClient? _client;
    private CancellationTokenSource? _opening;
    private Window? _owner;
    private WorkspaceFullscreen? _fullscreen;
    private WorkspaceCommand? _lastLayout;
    private bool _loading, _layoutQueued, _layoutActive, _detaching;

    public SoulLinkWorkspacePanel()
    {
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _card.SetResourceReference(StyleProperty, "QuestCard");
        _card.Padding = new Thickness(16, 12, 16, 12);
        _card.Margin = new Thickness(0, 0, 0, 12);
        var header = new StackPanel();
        _card.Child = header;
        var settings = new StackPanel();
        _enabled.SetResourceReference(StyleProperty, "GuildCheckBox");
        _enabled.Margin = new Thickness(0, 2, 0, 12);
        settings.Children.Add(_enabled);
        var pathLabel = new TextBlock { Text = "本机程序", Margin = new Thickness(0, 0, 0, 5) };
        pathLabel.SetResourceReference(TextBlock.ForegroundProperty, "GoldText");
        settings.Children.Add(pathLabel);
        _path.SetResourceReference(TextBlock.ForegroundProperty, "White");
        _path.Margin = new Thickness(0, 0, 0, 8);
        settings.Children.Add(_path);
        _browse = Button("选择 SoulLink…", PickExecutableAsync);
        _browse.HorizontalAlignment = HorizontalAlignment.Left;
        settings.Children.Add(_browse);
        var startupHint = new TextBlock { Text = "启用并选好程序后，助手启动时会启动或复用 SoulLink。模块和任务按 SoulLink 原设置运行。",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 5, 0, 0) };
        startupHint.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        settings.Children.Add(startupHint);
        _open = Button("打开工作区", OpenOrConfigureAsync, "BtnGold");
        _cancel = Button("取消打开", () => { _opening?.Cancel(); return Task.CompletedTask; });
        _setup = new ThirdPartyIntegrationCard("SoulLink 多用户工作区", "在助手中打开 SoulLink 的远程桌面、会话管理和快捷动作。",
            _open, _cancel, settings);
        header.Children.Add(_setup);

        // Keep the native desktop at the top of the content area. Only the setup view needs a card.
        var connected = new TextBlock { Text = "SoulLink", FontSize = 13, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 5), ToolTip = "已接入本机 SoulLink" };
        connected.SetResourceReference(TextBlock.ForegroundProperty, "GoldText");
        _controls.Children.Add(connected);
        foreach (var (page, label) in new[] { ("console", "远程桌面"), ("rdp-settings", "RDP 设置"),
                     ("remote", "账号与会话"), ("launch", "快捷动作") })
        {
            var button = Button(label, () => SelectPageAsync(page));
            _pages.Add(page, button);
            _controls.Children.Add(button);
        }
        _fullscreenButton = Button("全屏", ToggleSizeAsync);
        _fullscreenButton.Margin = new Thickness(8, 0, 5, 5);
        _controls.Children.Add(_fullscreenButton);
        var show = Button("独立显示", () => DetachAsync("show"));
        show.ToolTip = "将当前画面交还给 SoulLink 独立窗口";
        _controls.Children.Add(show);
        _controls.Children.Add(Button("关闭工作区", () => DetachAsync("release")));
        _more = Button("更多 ▾", () =>
        {
            SetMoreVisible(_moreActions.Visibility != Visibility.Visible);
            return Task.CompletedTask;
        });
        _controls.Children.Add(_more);
        _moreActions.Children.Add(Button("显示托盘图标", () => SendAsync(new("tray"))));
        _exit = Button("退出 SoulLink", ConfirmExitAsync, "BtnDanger");
        _moreActions.Children.Add(_exit);
        _legacyExitHint.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        _legacyExitHint.Margin = new Thickness(2, 4, 6, 5);
        _moreActions.Children.Add(_legacyExitHint);
        header.Children.Add(_controls);
        header.Children.Add(_moreActions);
        _notice.Margin = new Thickness(0, 6, 0, 0);
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        header.Children.Add(_notice);
        layout.Children.Add(_card);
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

    private Button Button(string label, Func<Task> run, string style = "BtnGhost")
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 5, 5), Padding = new Thickness(8, 4, 8, 4), MinHeight = 27 };
        button.SetResourceReference(StyleProperty, style);
        ToolTipService.SetShowOnDisabled(button, true);
        // The shared button templates intentionally keep the same shape in all states.
        button.IsEnabledChanged += (_, _) =>
        {
            button.Opacity = button.IsEnabled ? 1 : 0.45;
            button.Cursor = button.IsEnabled ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        };
        button.Click += async (_, _) => await RunWithFeedbackAsync(run);
        return button;
    }

    internal Task OpenFromShortcutAsync() => RunWithFeedbackAsync(OpenOrConfigureAsync);

    private Task OpenOrConfigureAsync()
    {
        if (!_preference.Enabled || string.IsNullOrWhiteSpace(_preference.Executable))
        {
            _setup.SetExpanded(true);
            if (!_preference.Enabled) _enabled.Focus();
            else _browse.Focus();
            return Task.CompletedTask;
        }
        return OpenWorkspaceAsync();
    }

    private async Task RunWithFeedbackAsync(Func<Task> run)
    {
        try { await run(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ArgumentException or OperationCanceledException or System.Text.Json.JsonException)
        {
            if (ex is OperationCanceledException)
                ShowNotice("已取消打开工作区。");
            else
                ShowNotice(ex.Message, error: true);
        }
    }

    private void SetMoreVisible(bool visible)
    {
        _moreActions.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _more.Content = visible ? "收起 ▴" : "更多 ▾";
    }

    private void ShowNotice(string? text, bool error = false)
    {
        _notice.Text = text ?? "";
        _notice.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        _notice.SetResourceReference(TextBlock.ForegroundProperty, error ? "Pyro" : "White");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _preference = SoulLinkWorkspacePreferences.Read();
        _loading = true;
        _enabled.IsChecked = _preference.Enabled;
        _loading = false;
        ShowNotice(null);
        RefreshOptions();
    }

    private async void OnUnloaded(object sender, RoutedEventArgs e)
    {
        await DetachAsync("release");
    }

    private async void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ShowNotice(null);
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
            ShowNotice("无法保存本机 SoulLink 设置。", error: true);
        }
        RefreshOptions();
    }

    private void RefreshOptions()
    {
        bool hasPath = !string.IsNullOrWhiteSpace(_preference.Executable);
        bool attached = _client != null;
        bool opening = _opening != null;
        _card.MaxWidth = attached ? double.PositiveInfinity : 720;
        _card.HorizontalAlignment = HorizontalAlignment.Stretch;
        _card.Padding = attached ? new Thickness(10, 7, 4, 2) : new Thickness(16, 12, 16, 12);
        _card.Margin = new Thickness(0, 0, 0, attached ? 6 : 12);
        if (!attached) SetMoreVisible(false);
        _setup.Visibility = attached ? Visibility.Collapsed : Visibility.Visible;
        _controls.Visibility = attached ? Visibility.Visible : Visibility.Collapsed;
        _path.Text = hasPath ? _preference.Executable : "请选择本机的 SoulLink 7.3.1 或兼容版本。";
        _path.ToolTip = hasPath ? _preference.Executable : null;
        _browse.IsEnabled = !attached && !opening && !_detaching;
        _open.IsEnabled = _browse.IsEnabled;
        _open.Content = opening ? "正在打开…" : !_preference.Enabled || !hasPath ? "开始配置" : "打开工作区";
        _setup.SetPrimaryAvailableInSettings(_preference.Enabled && hasPath);
        _cancel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        bool usesNativeTray = _client?.UsesNativeTray == true;
        _legacyExitHint.Visibility = usesNativeTray ? Visibility.Visible : Visibility.Collapsed;
        _exit.Visibility = usesNativeTray ? Visibility.Collapsed : Visibility.Visible;
        _exit.IsEnabled = _client?.CanExit == true;
        _exit.ToolTip = _exit.IsEnabled ? "退出由本助手启动的 SoulLink" : "请从 SoulLink 原窗口或托盘退出";
        _setup.SetStatus(opening ? "正在等待 SoulLink 主窗口…"
            : !_preference.Enabled ? "未启用"
            : !hasPath ? "已启用 · 未选择程序"
            : "已启用 · 随助手启动");
        if (!attached) SetSelectedPage(null);
    }

    private Task PickExecutableAsync()
    {
        if (!_preference.Enabled) return Task.CompletedTask;
        var dialog = new OpenFileDialog { Filter = "SoulLink 程序 (*.exe)|*.exe", Title = "选择本机已有的 SoulLink", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return Task.CompletedTask;
        var next = _preference with { Executable = SoulLinkWorkspaceClient.ValidateExecutable(dialog.FileName) };
        SoulLinkWorkspacePreferences.Save(next);
        _preference = next;
        ShowNotice(null);
        RefreshOptions();
        return Task.CompletedTask;
    }

    private async Task OpenWorkspaceAsync()
    {
        if (!_preference.Enabled || string.IsNullOrWhiteSpace(_preference.Executable) ||
            _client != null || _opening != null || _detaching || !IsVisible || !IsEnabled ||
            Window.GetWindow(this) is not { } window) return;
        using var opening = new CancellationTokenSource();
        _opening = opening;
        ShowNotice(null);
        BindWindow(window);
        RefreshOptions();
        _area.UpdateLayout();
        var frame = CreateFrame("attach");
        if (frame is not { Visible: true })
        {
            _opening = null;
            BindWindow(null);
            RefreshOptions();
            ShowNotice("请先展开助手窗口，再打开 SoulLink 工作区。", error: true);
            return;
        }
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

    private async Task SelectPageAsync(string page)
    {
        if (_client is { } client && await SendAsync(new("page", Page: page)) && ReferenceEquals(_client, client))
            SetSelectedPage(page);
    }

    private void SetSelectedPage(string? page)
    {
        if (_selectedPage == page) return;
        _selectedPage = page;
        foreach (var entry in _pages)
        {
            bool selected = entry.Key == page;
            entry.Value.SetResourceReference(StyleProperty, selected ? "BtnGold" : "BtnGhost");
            AutomationProperties.SetItemStatus(entry.Value, selected ? "当前页面" : "");
        }
    }

    private async Task<bool> SendAsync(WorkspaceCommand request)
    {
        if (_client is not { } client) return false;
        try
        {
            var result = await client.SendAsync(request, CancellationToken.None);
            if (!ReferenceEquals(_client, client)) return false;
            if (!result.Ok && request.Command == "layout" && result.Message.Contains("窗口已变更", StringComparison.Ordinal))
                DropClient();
            if (!result.Ok || request.Command != "layout") ShowNotice(result.Message, error: !result.Ok);
            return result.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException)
        {
            if (ReferenceEquals(_client, client))
            {
                DropClient();
                ShowNotice("SoulLink 工作区已离线；未停止 SoulLink 或远程桌面。", error: true);
            }
            return false;
        }
    }

    private async Task DetachAsync(string command)
    {
        _opening?.Cancel();
        if (_client is not { } client) return;
        _client = null;
        // The header shortcut must not attach a second time while this lease is being released.
        _detaching = true;
        ShowNotice("正在交还 SoulLink 工作区…");
        SetMoreVisible(false);
        _controls.IsEnabled = false;
        try
        {
            var result = await client.SendAsync(new(command), CancellationToken.None);
            ShowNotice(result.Message, error: !result.Ok);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException)
        { ShowNotice("已断开本机工作区连接；未强制停止 SoulLink。"); }
        finally
        {
            client.Dispose();
            BindWindow(null);
            _detaching = false;
            _controls.IsEnabled = true;
            RefreshOptions();
        }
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
        {
            _fullscreen = new WorkspaceFullscreen(owner);
            _fullscreenButton.Content = "退出全屏";
        }
        QueueLayout(force: true);
        return Task.CompletedTask;
    }

    private void LeaveFullscreen()
    {
        var fullscreen = _fullscreen;
        _fullscreen = null;
        fullscreen?.Dispose();
        _fullscreenButton.Content = "全屏";
    }

    private async Task ConfirmExitAsync()
    {
        if (_client?.CanExit != true || _owner == null) return;
        if (MessageBox.Show(_owner, "退出此次由助手启动的 SoulLink？这会停止 SoulLink 和小号插件接令，并断开其远程画面；不会主动注销 Windows 用户。",
            "退出 SoulLink", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await DetachAsync("exit");
    }
}
