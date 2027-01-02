using System.IO;
using System.Windows;
using System.Windows.Controls;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

/// <summary>
/// 助手设置页面（用户控件）。放在 MainWindow 右侧内容区使用。
/// 通过 DataContext 继承 MainWindow 的 MainViewModel。
/// </summary>
public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
        LegalVersionText.Text = NexusBGI.Legal.OpenSourceInfo.VersionDescription;
        LegalSourceButton.Content = NexusBGI.Legal.OpenSourceInfo.HasRevision ? "对应版本源码" : "源码仓库";
        // 奥黛塔设置区每次进入都强制收起（不记忆展开状态，用户要求）
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) PetSettingsExpander.IsExpanded = false;
            if (e.NewValue is true) RefreshWebBrowsers();
            if (e.NewValue is true) _ = RefreshCleanupPlanAsync();
        };
        _codeTimer.Tick += (_, _) => RefreshWebCode();
    }

    private void OpenLegalDocumentClick(object sender, RoutedEventArgs e)
        => LegalDocumentWindow.ShowNotices(Window.GetWindow(this), (sender as FrameworkElement)?.Tag as string ?? "LICENSE");

    private void OpenSourceClick(object sender, RoutedEventArgs e)
        => LegalDocumentWindow.OpenSource(Window.GetWindow(this));

    private void OpenRiskInformationClick(object sender, RoutedEventArgs e)
        => DisclaimerWindow.ShowRiskInformation(Window.GetWindow(this));

    private void OpenLocalWebClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.OpenLocalBrowser();
    }

    // ---------- 网页授权 ----------
    private readonly System.Windows.Threading.DispatcherTimer _codeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset _codeExpires;

    private ViewModels.MainViewModel? Vm => DataContext as ViewModels.MainViewModel;

    private void CreateWebCodeClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var (code, expires) = vm.WebOwners.CreateCode();
        _codeExpires = expires;
        WebCodeText.Text = code[..4] + " " + code[4..];
        WebCodePanel.Visibility = Visibility.Visible;
        WebCodeCopyStatus.Visibility = Visibility.Collapsed;
        WebCodeHint.Visibility = Visibility.Visible;
        CreateWebCodeButton.Content = "重新生成";
        _codeTimer.Start();
        RefreshWebCode();
    }

    private void CopyWebCodeClick(object sender, RoutedEventArgs e)
    {
        RefreshWebCode();
        if (WebCodePanel.Visibility != Visibility.Visible) return;
        try
        {
            Clipboard.SetText(WebCodeText.Text.Replace(" ", ""));
            WebCodeCopyStatus.Text = "授权码已复制到剪贴板。";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            WebCodeCopyStatus.Text = "复制失败：剪贴板不可用，请稍后重试。";
        }
        WebCodeCopyStatus.Visibility = Visibility.Visible;
    }

    private void RefreshWebCode()
    {
        var pending = Vm?.WebOwners.PendingCodeExpires;
        var left = _codeExpires - DateTimeOffset.UtcNow;
        if (pending is null || left <= TimeSpan.Zero)
        {
            _codeTimer.Stop();
            WebCodePanel.Visibility = Visibility.Collapsed;
            WebCodeCopyStatus.Visibility = Visibility.Collapsed;
            WebCodeHint.Text = pending is null && left > TimeSpan.Zero ? "授权码已使用或已作废。" : "授权码已过期。";
            CreateWebCodeButton.Content = "生成授权码";
            RefreshWebBrowsers();
            return;
        }
        WebCodeHint.Text = $"在网页「槲寄生」里点「授权此浏览器」并输入上面的数字；剩余 {(int)left.TotalMinutes}:{left.Seconds:00}";
    }

    private void RefreshWebBrowsers()
    {
        if (Vm is not { } vm) return;
        try
        {
            var rows = vm.WebOwners.List().OrderByDescending(b => b.LastUsedAt).Select(b => new
            {
                b.Id,
                Line = $"{b.Label} · 授权于 {b.CreatedAt.ToLocalTime():MM-dd HH:mm} · 最近使用 {b.LastUsedAt.ToLocalTime():MM-dd HH:mm}"
            }).ToArray();
            WebBrowserList.ItemsSource = rows;
            WebBrowserEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            WebBrowserList.ItemsSource = null;
            WebBrowserEmpty.Text = "授权记录无法读取：" + ex.Message;
            WebBrowserEmpty.Visibility = Visibility.Visible;
        }
    }

    private void RevokeWebBrowserClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || (sender as FrameworkElement)?.Tag is not string id) return;
        try { vm.WebOwners.Revoke(id); vm.AddLog("[网页授权] 已撤销一个网页浏览器的授权"); }
        catch (Exception ex) { vm.AddLog("[网页授权] 撤销失败：" + ex.Message); }
        RefreshWebBrowsers();
    }

    // ---------- 清理与存储 ----------
    private bool _cleanupBusy;
    private enum CleanupMode { Logs, Updates, All }

    private DiskCleanupService? CreateCleanupService()
        => Vm is { } vm
            ? new DiskCleanupService(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, () => vm.Config?.BgiPath)
            : null;

    private bool IsRemoteLogDownloadActive()
        => Window.GetWindow(this) is MainWindow { Dodoco: { } dodoco } && dodoco.Browser.IsDownloadActive;

    private async Task RefreshCleanupPlanAsync()
    {
        if (_cleanupBusy || CreateCleanupService() is not { } service) return;
        CleanupSummaryText.Text = "正在统计…";
        CleanupLogsSizeText.Text = "正在统计…";
        CleanupUpdatesSizeText.Text = "正在统计…";
        CleanupPlan plan;
        try { plan = await Task.Run(service.Scan); }
        catch (Exception ex)
        {
            CleanupSummaryText.Text = "统计失败";
            CleanupLogsSizeText.Text = CleanupUpdatesSizeText.Text = "";
            CleanupStatusText.Text = "统计可清理空间失败：" + ex.Message;
            return;
        }
        if (_cleanupBusy) return;
        ApplyCleanupPlan(plan);
    }

    private void ApplyCleanupPlan(CleanupPlan plan)
    {
        CleanupSummaryText.Text = plan.HasWork ? $"可清理 {DiskCleanupService.FormatBytes(plan.TotalBytes)}" : "没有可清理的文件";
        CleanupLogsSizeText.Text = FormatCategory(plan.Logs);
        CleanupUpdatesSizeText.Text = FormatCategory(plan.Updates);
        CleanupLogsButton.IsEnabled = !_cleanupBusy && plan.Logs.HasWork;
        CleanupUpdatesButton.IsEnabled = !_cleanupBusy && plan.Updates.HasWork;
        CleanupAllButton.IsEnabled = !_cleanupBusy && plan.HasWork;

        static string FormatCategory(CleanupCategoryPlan category)
            => category.HasWork
                ? $"当前可清理 {DiskCleanupService.FormatBytes(category.Bytes)}（{category.FileCount} 个文件）"
                : "当前没有可清理的文件";
    }

    private void SetCleanupButtonsEnabled(bool enabled)
    {
        CleanupLogsButton.IsEnabled = enabled;
        CleanupUpdatesButton.IsEnabled = enabled;
        CleanupAllButton.IsEnabled = enabled;
    }

    private async void CleanupLogsClick(object sender, RoutedEventArgs e) => await RunCleanupAsync(CleanupMode.Logs);
    private async void CleanupUpdatesClick(object sender, RoutedEventArgs e) => await RunCleanupAsync(CleanupMode.Updates);
    private async void CleanupAllClick(object sender, RoutedEventArgs e) => await RunCleanupAsync(CleanupMode.All);

    private async Task RunCleanupAsync(CleanupMode mode)
    {
        if (_cleanupBusy || CreateCleanupService() is not { } service) return;
        if (mode is not CleanupMode.Updates && IsRemoteLogDownloadActive())
        {
            CleanupStatusText.Text = "正在下载远程日志，请等待下载结束后再清理。";
            return;
        }
        _cleanupBusy = true;
        SetCleanupButtonsEnabled(false);
        try
        {
            var plan = await Task.Run(service.Scan);
            ApplyCleanupPlan(plan);
            var hasWork = mode switch
            {
                CleanupMode.Logs => plan.Logs.HasWork,
                CleanupMode.Updates => plan.Updates.HasWork,
                _ => plan.HasWork
            };
            if (!hasWork)
            {
                CleanupStatusText.Text = "没有可清理的文件。";
                return;
            }
            if (!MemberDialogTheme.ShowConfirm(Window.GetWindow(this), "确认清理", BuildCleanupConfirmMessage(mode, plan), "清理"))
            {
                CleanupStatusText.Text = "已取消清理。";
                return;
            }
            CleanupStatusText.Text = "正在清理…";
            var result = await Task.Run(() => mode switch
            {
                CleanupMode.Logs => service.CleanLogs(),
                CleanupMode.Updates => service.CleanUpdates(),
                _ => service.CleanAll()
            });
            var summary = FormatCleanupResult(result);
            CleanupStatusText.Text = summary;
            Vm?.AddLog("[清理] " + summary.Replace("\n", "；"));
        }
        catch (Exception ex)
        {
            CleanupStatusText.Text = "清理失败：" + ex.Message;
        }
        finally
        {
            _cleanupBusy = false;
            SetCleanupButtonsEnabled(false);
        }
        await RefreshCleanupPlanAsync();
    }

    private static string BuildCleanupConfirmMessage(CleanupMode mode, CleanupPlan plan)
    {
        var lines = new List<string> { "将删除以下文件，删除后无法恢复：" };
        if ((mode is CleanupMode.Logs or CleanupMode.All) && plan.Logs.HasWork)
            lines.Add($"· 助手日志：{DiskCleanupService.FormatBytes(plan.Logs.Bytes)}（{plan.Logs.FileCount} 个文件）");
        if ((mode is CleanupMode.Updates or CleanupMode.All) && plan.Updates.HasWork)
            lines.Add($"· 更新文件：{DiskCleanupService.FormatBytes(plan.Updates.Bytes)}（{plan.Updates.FileCount} 个文件）");
        lines.Add("");
        lines.Add(mode == CleanupMode.Updates
            ? "设置、运行日志和其他数据不会被删除；正在使用的文件会自动跳过。"
            : "设置、锄地统计、异常记录、外部导入日志和监控规则不会被删除。");
        return string.Join("\n", lines);
    }

    private static string FormatCleanupResult(CleanupResult result)
    {
        var text = result.DeletedFiles == 0
            ? "没有删除任何文件。"
            : $"清理完成：释放 {DiskCleanupService.FormatBytes(result.FreedBytes)}，删除 {result.DeletedFiles} 个文件。";
        foreach (var note in result.Notes) text += "\n" + note;
        return text;
    }
}
