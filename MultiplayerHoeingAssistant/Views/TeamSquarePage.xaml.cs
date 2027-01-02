using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MultiplayerHoeingAssistant.Helpers;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class TeamSquarePage : UserControl
{
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(20);
    private readonly DispatcherTimer _navigationTimeout = new() { Interval = LoadTimeout };
    private Window? _owner;
    private WebView2? _browser;
    private CoreWebView2? _core;
    private TeamSquareSite? _site;
    private string? _developmentFolder;
    private bool _active, _closed, _hasPage, _failed, _certificateRejected;
    private ulong? _navigationId;

    public TeamSquarePage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_owner is null && Window.GetWindow(this) is { } owner)
            {
                _owner = owner;
                owner.StateChanged += Owner_StateChanged;
                owner.Closed += Owner_Closed;
            }
            if (DataContext is MainViewModel vm) TeamSquareUrlBox.Text = vm.TeamSquareUrl;
            UpdateActivity();
        };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel vm && !TeamSquareUrlBox.IsKeyboardFocusWithin)
                TeamSquareUrlBox.Text = vm.TeamSquareUrl;
        };
        IsVisibleChanged += (_, _) => UpdateActivity();
        Unloaded += (_, _) => ReleasePage();
        _navigationTimeout.Tick += (_, _) => Fail("打开组队广场超时。请检查网络后重试，或在浏览器打开。");
    }

    private bool CanBrowse => _active && !_failed;

    private void Owner_StateChanged(object? sender, EventArgs e) => UpdateActivity();

    private void Owner_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        ReleasePage();
    }

    private void ReleasePage()
    {
        if (_owner is { } owner)
        {
            owner.StateChanged -= Owner_StateChanged;
            owner.Closed -= Owner_Closed;
            _owner = null;
        }
        _active = false;
        _failed = false;
        ReleaseBrowser();
    }

    private void UpdateActivity()
    {
        var active = !_closed && IsLoaded && IsVisible && _owner?.WindowState != WindowState.Minimized;
        if (_active == active) return;
        _active = active;
        if (active)
        {
            if (!_failed) OpenOrResume();
            return;
        }

        // 去往其他页面、缩小窗口或隐藏到托盘时，先停止新的网络请求，再隐藏 HWND。
        if (_browser is not { } browser) return;
        browser.Visibility = Visibility.Hidden;
        if (_core is not { } core) return;
        if (_navigationTimeout.IsEnabled)
        {
            StopWatchingNavigation();
            _hasPage = false;
            try { core.Stop(); }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        }
        _ = SuspendWhenHiddenAsync(core);
    }

    private async Task SuspendWhenHiddenAsync(CoreWebView2 core)
    {
        // 等待 WPF 同步控制器的 IsVisible；挂起是尽力而为，网络白名单另行检查页面活动状态。
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
            if (_active || !ReferenceEquals(_core, core)) return;
            await core.TrySuspendAsync();
            if (CanBrowse && _hasPage && ReferenceEquals(_core, core) && core.IsSuspended) core.Resume();
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
    }

    private void OpenOrResume()
    {
        if (_browser is null)
        {
            _ = InitializeBrowserAsync();
            return;
        }
        if (_core is null) return; // 已有一次初始化，不重复创建。

        if (_hasPage)
        {
            _browser.Visibility = Visibility.Visible;
            return;
        }

        ShowStatus("正在打开组队广场…");
        _browser.Visibility = Visibility.Visible;
        _certificateRejected = false;
        _navigationTimeout.Start();
        try { _core.Navigate(_site!.LandingPage.AbsoluteUri); }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            Fail("未能打开组队广场。请重试，或在浏览器打开。");
        }
    }

    private async Task InitializeBrowserAsync()
    {
        WebView2? browser = null;
        try
        {
            var site = TeamSquareSite.FromEnvironment((DataContext as MainViewModel)?.TeamSquareUrl);
            _site = site;
            OpenBrowserButton.IsEnabled = site is not null;
            if (site is null)
            {
                Fail("尚未配置可用的组队广场地址。请联系站点管理员。", canRetry: false);
                return;
            }

            ShowStatus("正在打开组队广场…");
            var dataFolder = GetUserDataFolder(site);
            if (dataFolder is null)
            {
                Fail("无法为组队广场使用独立的浏览器资料目录。请在浏览器打开。", canRetry: false);
                return;
            }

            browser = new WebView2 { Visibility = Visibility.Hidden, AllowExternalDrop = false };
            _browser = browser;
            if (TryFindResource("Card") is SolidColorBrush card)
                browser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, card.Color.R, card.Color.G, card.Color.B);
            AutomationProperties.SetName(browser, "组队广场网页");
            BrowserHost.Children.Add(browser);

            using var deadline = new CancellationTokenSource(LoadTimeout);
            var options = new CoreWebView2EnvironmentOptions
            {
                AllowSingleSignOnUsingOSPrimaryAccount = false,
                AreBrowserExtensionsEnabled = false
            };
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: dataFolder, options: options)
                .WaitAsync(deadline.Token);
            if (!ReferenceEquals(_browser, browser)) return;
            // WebView2 可能按系统策略覆盖默认目录。在创建控制器/访问网站前验明最终目录。
            if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(environment.UserDataFolder))
                .Equals(dataFolder, StringComparison.OrdinalIgnoreCase))
            {
                Fail("浏览器资料目录受系统策略覆盖。请在浏览器打开。", canRetry: false);
                return;
            }

            await browser.EnsureCoreWebView2Async(environment).WaitAsync(deadline.Token);
            if (!ReferenceEquals(_browser, browser)) return;
            var core = browser.CoreWebView2;
            ConfigureBrowser(core, environment, site);
            _core = core;
            if (CanBrowse) OpenOrResume();
            else _ = SuspendWhenHiddenAsync(core);
        }
        catch (Exception ex)
        {
            if (_closed || !ReferenceEquals(_browser, browser)) return;
            Fail(ex switch
            {
                WebView2RuntimeNotFoundException => "此电脑缺少 WebView2 运行时。你仍可在浏览器打开组队广场。",
                OperationCanceledException => "内嵌浏览器启动超时。请重试，或在浏览器打开。",
                IOException or UnauthorizedAccessException => "无法访问组队广场的独立浏览器资料目录。请重试，或在浏览器打开。",
                _ => "未能启动内嵌浏览器。请重试，或在浏览器打开。"
            });
        }
    }

    private string? GetUserDataFolder(TeamSquareSite site)
    {
        // 不接受可重定向资料目录或改变 TLS / 调试设置的 WebView2 进程覆盖项。
        string[] overrides = ["WEBVIEW2_USER_DATA_FOLDER", "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
            "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", "WEBVIEW2_WAIT_FOR_SCRIPT_DEBUGGER", "WEBVIEW2_PIPE_FOR_SCRIPT_DEBUGGER"];
        if (overrides.Any(name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))) return null;

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local) || local.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var root = Path.GetFullPath(Path.Combine(local, "NexusBGI", "TeamSquare"));
        if (site.IsDevelopment && !Services.AssistantDataDirectory.IsExplicit) return null;
        var folder = site.IsDevelopment
            ? (_developmentFolder ??= Path.Combine(Services.AssistantDataDirectory.Root, "TeamSquareDevelopment", Guid.NewGuid().ToString("N")))
            : Path.Combine(root, "WebView2");
        for (DirectoryInfo? item = new(folder); item is not null; item = item.Parent)
            if (item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        return folder;
    }

    private void ConfigureBrowser(CoreWebView2 core, CoreWebView2Environment environment, TeamSquareSite site)
    {
        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        core.Profile.IsPasswordAutosaveEnabled = false;
        core.Profile.IsGeneralAutofillEnabled = false;

        core.NavigationStarting += (_, e) => NavigationStarting(core, e);
        core.NavigationCompleted += (_, e) => NavigationCompleted(core, e);
        core.SourceChanged += (_, e) =>
        {
            // 同文档 pushState 不一定触发 NavigationStarting。
            if (e.IsNewDocument || !ReferenceEquals(_core, core) || _failed) return;
            if (!site.AllowsPage(core.Source)) Fail("已阻止打开组队广场以外的页面。可重试返回招募大厅。");
            else if (_hasPage) ShowStatus(null);
        };
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (CanBrowse && _hasPage && e.IsUserInitiated && ReferenceEquals(_core, core))
                ShowStatus("内嵌广场不会打开新窗口。可以在默认浏览器打开招募大厅。");
        };
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
        core.PermissionRequested += (_, e) =>
        {
            e.SavesInProfile = false;
            e.State = CoreWebView2PermissionState.Deny;
        };
        core.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        core.ClientCertificateRequested += (_, e) => e.Cancel = true;
        core.ServerCertificateErrorDetected += (_, e) =>
        {
            e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            if (CanBrowse && ReferenceEquals(_core, core) && site.AllowsPage(e.RequestUri)) _certificateRejected = true;
        };
        core.ProcessFailed += (_, e) =>
        {
            if (ReferenceEquals(_core, core) && !_failed && e.ProcessFailedKind is
                CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited or
                CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                Fail("内嵌浏览器已停止响应。请重试，或在浏览器打开。");
        };
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) =>
        {
            // 同域不等于同权限：只留广场页面、前台 API 和所需静态资源，不放行房间/管理接口。
            if (CanBrowse && ReferenceEquals(_core, core) && e.RequestedSourceKind == CoreWebView2WebResourceRequestSourceKinds.Document &&
                IsAllowedRequest(site, e)) return;
            e.Response = environment.CreateWebResourceResponse(Stream.Null, 403, "Forbidden", "Cache-Control: no-store");
        };
    }

    private static bool IsAllowedRequest(TeamSquareSite site, CoreWebView2WebResourceRequestedEventArgs e) => e.ResourceContext switch
    {
        CoreWebView2WebResourceContext.Document => e.Request.Method is "GET" or "HEAD" && site.AllowsPage(e.Request.Uri),
        CoreWebView2WebResourceContext.XmlHttpRequest or CoreWebView2WebResourceContext.Fetch => site.AllowsApi(e.Request.Uri),
        CoreWebView2WebResourceContext.Script or CoreWebView2WebResourceContext.Stylesheet or CoreWebView2WebResourceContext.Image =>
            site.AllowsAsset(e.Request.Uri),
        _ => false
    };

    private void NavigationStarting(CoreWebView2 core, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!CanBrowse || !ReferenceEquals(core, _core))
        {
            e.Cancel = true;
            return;
        }
        if (!_site!.AllowsPage(e.Uri))
        {
            e.Cancel = true;
            const string blocked = "已阻止打开组队广场以外的页面。";
            if (!_hasPage || _navigationId == e.NavigationId) Fail(blocked + "可重试返回招募大厅。");
            else ShowStatus(blocked);
            return;
        }
        if (_navigationId == e.NavigationId) return; // 同一次重定向不延长超时。
        _navigationId = e.NavigationId;
        _certificateRejected = false;
        _navigationTimeout.Stop();
        _navigationTimeout.Start();
    }

    private void NavigationCompleted(CoreWebView2 core, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!CanBrowse || !ReferenceEquals(core, _core) || _navigationId != e.NavigationId) return;
        StopWatchingNavigation();
        var error = e.IsSuccess ? CoreWebView2WebErrorStatus.Unknown : e.WebErrorStatus;
        if (_certificateRejected || error is CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or
            CoreWebView2WebErrorStatus.CertificateExpired or CoreWebView2WebErrorStatus.CertificateIsInvalid or
            CoreWebView2WebErrorStatus.CertificateRevoked or CoreWebView2WebErrorStatus.ClientCertificateContainsErrors)
        {
            Fail("无法验证组队广场的 HTTPS 证书，连接已停止。请联系站点管理员。");
            return;
        }
        if (e.HttpStatusCode is 404 or 503)
        {
            Fail("组队广场暂未开放或站点暂不可用。请稍后重试，或在浏览器打开。");
            return;
        }
        if (_hasPage && error == CoreWebView2WebErrorStatus.OperationCanceled) return;
        if (!e.IsSuccess || e.HttpStatusCode >= 400)
        {
            Fail(error switch
            {
                CoreWebView2WebErrorStatus.Timeout => "打开组队广场超时。请检查网络后重试，或在浏览器打开。",
                CoreWebView2WebErrorStatus.Disconnected or CoreWebView2WebErrorStatus.CannotConnect or
                    CoreWebView2WebErrorStatus.HostNameNotResolved or CoreWebView2WebErrorStatus.ServerUnreachable =>
                    "无法连接组队广场。请检查网络后重试，或在浏览器打开。",
                _ => "组队广场加载失败。请重试，或在浏览器打开。"
            });
            return;
        }

        if (!_site!.AllowsPage(core.Source))
        {
            Fail("已阻止打开组队广场以外的页面。可重试返回招募大厅。");
            return;
        }
        _hasPage = true;
        _browser!.Visibility = Visibility.Visible;
        ShowStatus(null);
    }

    private void StopWatchingNavigation()
    {
        _navigationId = null;
        _navigationTimeout.Stop();
    }

    private void Fail(string message, bool canRetry = true)
    {
        _failed = true;
        StopWatchingNavigation();
        if (_browser is { } browser)
        {
            browser.Visibility = Visibility.Hidden;
            // 从 WebView2 回调中退出后再释放 HWND，免得中断正在完成的 COM 事件。
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_failed && ReferenceEquals(_browser, browser)) ReleaseBrowser();
            });
        }
        ShowStatus(message, canRetry && _site is not null);
    }

    private void ReleaseBrowser()
    {
        StopWatchingNavigation();
        _hasPage = false;
        _core = null;
        if (_browser is not { } browser) return;
        _browser = null;
        BrowserHost.Children.Remove(browser);
        browser.Dispose();
    }

    private void ShowStatus(string? message, bool canRetry = false)
    {
        StatusText.Text = message ?? "";
        StatusPanel.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        RetryButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        if (message is not null && StatusText.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(StatusText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void SaveTeamSquareUrl_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            TeamSquareUrlError.Text = "设置尚未加载，请稍后重试。";
            TeamSquareUrlError.Visibility = Visibility.Visible;
            return;
        }
        if (!vm.TrySaveTeamSquareUrl(TeamSquareUrlBox.Text, out var normalized, out var error))
        {
            TeamSquareUrlError.Text = error;
            TeamSquareUrlError.Visibility = Visibility.Visible;
            return;
        }
        TeamSquareUrlBox.Text = normalized;
        TeamSquareUrlError.Text = "";
        TeamSquareUrlError.Visibility = Visibility.Collapsed;
        var site = TeamSquareSite.FromEnvironment(normalized);
        _site = site;
        OpenBrowserButton.IsEnabled = site is not null;
        if (site is null)
        {
            Fail("广场地址无效，请检查后重试。", canRetry: false);
            return;
        }
        ReleaseBrowser();
        _failed = false;
        ShowStatus("正在打开组队广场…");
        OpenOrResume();
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || !_failed) return;
        if (RetryButton.IsKeyboardFocusWithin) OpenBrowserButton.Focus();
        ReleaseBrowser();
        _failed = false;
        OpenOrResume();
    }

    private void OpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || _site is not { } site) return;
        try
        {
            // 只打开独立的公开大厅，不传递当前 URL、Cookie、账号或房间参数。
            using var process = Process.Start(new ProcessStartInfo(site.LandingPage.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            const string message = "无法打开默认浏览器。请检查 Windows 的默认浏览器设置。";
            if (!_failed) ShowStatus(message);
            else if (!StatusText.Text.EndsWith(message, StringComparison.Ordinal))
                ShowStatus($"{StatusText.Text}\n{message}", RetryButton.Visibility == Visibility.Visible);
        }
    }
}
