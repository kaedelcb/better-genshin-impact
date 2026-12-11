using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Win32;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

public partial class HostLauncherWindow : Window
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "NexusBGI.HostLauncher";
    private readonly HostLaunchAgent _agent = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ObservableCollection<ActionRow> _rows = [];
    private readonly bool _isolated = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEXUSBGI_HOST_LAUNCHER_DATA_ROOT"));
    private ActionRow? _editing;
    private readonly string[] _draftPaths = ["", "", ""];
    private TaskbarIcon? _tray;
    private System.Drawing.Icon? _trayImage;
    private bool _exiting;

    private enum LaunchMethod { Exe, Rdp, Bat }
    private LaunchMethod Method => (LaunchMethod)ActionType.SelectedIndex;

    private sealed class ActionRow(LocalHostAction action) : INotifyPropertyChanged
    {
        internal LocalHostAction Action { get; } = action;
        public string Name => Action.Name;
        public string Method => Action.Batch ? "BAT" : RdpFile(Action) is null ? "EXE" : "RDP";
        public override string ToString() => Name;

        private string _lastResult = "暂无运行记录";
        public string LastResult
        {
            get => _lastResult;
            set
            {
                _lastResult = value;
                PropertyChanged?.Invoke(this, new(nameof(LastResult)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public HostLauncherWindow()
    {
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        var settings = _agent.Settings;
        ServerBox.Text = settings.Server;
        DeviceName.Text = NameBox.Text = settings.Name;
        SetPairPanel(string.IsNullOrEmpty(settings.DeviceId));
        if (!string.IsNullOrEmpty(settings.DeviceId)) ConnectionStatus.Text = "正在连接协调服务器…";
        foreach (var action in settings.Actions) _rows.Add(new(action));
        ActionList.ItemsSource = _rows;
        UpdateEmptyState();
        LoadRunAtLogin();
        if (_agent.LoadError is { } error)
        {
            LoadStatus.Text = error;
            PairButton.IsEnabled = NewButton.IsEnabled = false;
        }
        _agent.StatusChanged += UpdateConnectionStatus;
        _agent.ActionCompleted += UpdateActionResult;
        _agent.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (Application.Current is not { } app || Environment.ProcessPath is not { } exe
            || !string.Equals(Path.GetFileName(exe), HostLaunchAgent.Executable, StringComparison.OrdinalIgnoreCase)) return;
        app.SessionEnding += SessionEnding;
        try
        {
            _trayImage = System.Drawing.Icon.ExtractAssociatedIcon(exe);
            if (_trayImage is null) return;
            var show = new MenuItem { Header = "显示小号启动器" };
            show.Click += RestoreWindow;
            var exit = new MenuItem { Header = "退出" };
            exit.Click += ExitClick;
            _tray = new TaskbarIcon();
            _tray.Icon = _trayImage;
            _tray.ToolTipText = Title;
            _tray.ContextMenu = new ContextMenu { Items = { show, exit } };
            _tray.TrayMouseDoubleClick += RestoreWindow;
            _tray.Visibility = Visibility.Visible;
            if (CanHideToTray) CloseButton.ToolTip = "关闭到托盘，双击图标还原";
        }
        catch (Exception)
        {
            // 没有可用的系统托盘时保留正常的窗口关闭路径。
            DisposeTray();
        }
    }

    private bool CanHideToTray => _tray is { IsDisposed: false, IsTaskbarIconCreated: true, Icon: not null, Visibility: Visibility.Visible };

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void SessionEnding(object sender, SessionEndingCancelEventArgs e) => _exiting = true;

    private void RestoreWindow(object sender, RoutedEventArgs e)
    {
        if (_lifetime.IsCancellationRequested || Dispatcher.HasShutdownStarted) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitClick(object sender, RoutedEventArgs e)
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _exiting || !IsVisible || Dispatcher.HasShutdownStarted || !CanHideToTray) return;
        e.Cancel = true;
        Hide();
    }

    private void DisposeTray()
    {
        _tray?.Dispose();
        _tray = null;
        _trayImage?.Dispose();
        _trayImage = null;
    }

    protected override void OnClosed(EventArgs e)
    {
        _exiting = true;
        if (Application.Current is { } app) app.SessionEnding -= SessionEnding;
        _agent.StatusChanged -= UpdateConnectionStatus;
        _agent.ActionCompleted -= UpdateActionResult;
        _lifetime.Cancel();
        _agent.Dispose();
        _lifetime.Dispose();
        DisposeTray();
        base.OnClosed(e);
    }

    private static void Announce(TextBlock target, string text)
    {
        if (target.Text == text) return;
        target.Text = text;
        UIElementAutomationPeer.FromElement(target)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void UpdateConnectionStatus(string text) => Dispatcher.BeginInvoke(() => Announce(ConnectionStatus, text));
    private void UpdateActionResult(string id, string result) => Dispatcher.BeginInvoke(() =>
    {
        Announce(LastAction, result);
        if (_rows.FirstOrDefault(item => item.Action.Id == id) is { } row) row.LastResult = result;
    });

    private void SetPairPanel(bool expanded)
    {
        PairPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        PairToggle.Content = expanded ? "收起配对" : string.IsNullOrEmpty(_agent.Settings.DeviceId) ? "设备配对" : "重新配对";
    }

    private void TogglePairClick(object sender, RoutedEventArgs e)
    {
        SetPairPanel(PairPanel.Visibility != Visibility.Visible);
        if (PairPanel.Visibility != Visibility.Visible) return;
        BodyScroll.ScrollToTop();
        (string.IsNullOrWhiteSpace(ServerBox.Text) ? ServerBox : CodeBox).Focus();
    }

    private async void PairClick(object sender, RoutedEventArgs e)
    {
        if (!PairButton.IsEnabled) return;
        PairButton.IsEnabled = PairToggle.IsEnabled = PairFields.IsEnabled = CodeBox.IsEnabled = false;
        PairStatus.SetResourceReference(TextBlock.ForegroundProperty, "GoldText");
        Announce(PairStatus, "正在配对…");
        PairStatus.BringIntoView();
        try
        {
            await _agent.PairAsync(ServerBox.Text, CodeBox.Text, NameBox.Text, _lifetime.Token);
            var settings = _agent.Settings;
            DeviceName.Text = NameBox.Text = settings.Name;
            ServerBox.Text = settings.Server;
            CodeBox.Clear();
            PairStatus.Text = "";
            SetPairPanel(false);
            Announce(ConnectionStatus, _agent.Paused ? "配对成功，已暂停接令" : "配对成功，正在连接协调服务器…");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) { Announce(PairStatus, "配对未确认，请核对服务器地址，必要时重新生成配对码。"); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException || IsLocalError(ex))
        {
            Announce(PairStatus, "配对未完成，" + ex.Message);
        }
        finally
        {
            PairStatus.ClearValue(TextBlock.ForegroundProperty);
            PairButton.IsEnabled = PairToggle.IsEnabled = PairFields.IsEnabled = CodeBox.IsEnabled = true;
        }
    }

    private void UpdateEmptyState() => EmptyActions.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private async void TestClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ActionRow row } || !ListPanel.IsEnabled || ListPanel.Visibility != Visibility.Visible) return;
        ListPanel.IsEnabled = false;
        row.LastResult = "正在试启动…";
        try
        {
            await Task.Run(() => _agent.TestAction(row.Action.Id), _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsLocalError(ex) || ex is Win32Exception)
        {
            UpdateActionResult(row.Action.Id, "试启动失败，请检查文件路径和权限。");
        }
        finally { ListPanel.IsEnabled = true; }
    }

    // 旧配置只在参数是单个带引号的 .rdp 文件时按远程桌面编辑，带其他开关的命令保留为 EXE。
    private static string? RdpFile(LocalHostAction? action)
    {
        if (action is not { Batch: false } || !string.Equals(Path.GetFileName(action.Path), "mstsc.exe", StringComparison.OrdinalIgnoreCase)) return null;
        var args = action.Arguments?.Trim();
        if (args is not { Length: > 2 } || args[0] != '"' || args[^1] != '"') return null;
        var file = args[1..^1];
        return !file.Contains('"') && Path.IsPathFullyQualified(file) && file.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase) ? file : null;
    }

    private void NewClick(object sender, RoutedEventArgs e) => BeginEdit(null);
    private void EditClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ActionRow row }) BeginEdit(row);
    }

    private void BeginEdit(ActionRow? row)
    {
        if (EditorPanel.Visibility == Visibility.Visible) return;
        _editing = row;
        var action = row?.Action;
        var rdp = RdpFile(action);
        var method = action?.Batch == true ? LaunchMethod.Bat : rdp is null ? LaunchMethod.Exe : LaunchMethod.Rdp;
        EditorTitle.Text = row is null ? "新增动作" : $"编辑「{row.Name}」";
        RemoveButton.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        ActionName.Text = action?.Name ?? "";
        ActionArgs.Text = method == LaunchMethod.Exe ? action?.Arguments ?? "" : "";
        ActionType.SelectedIndex = -1;
        Array.Fill(_draftPaths, "");
        _draftPaths[(int)method] = rdp ?? action?.Path ?? "";
        ActionType.SelectedIndex = (int)method;
        ListPanel.Visibility = Visibility.Collapsed;
        EditorPanel.Visibility = Visibility.Visible;
        ActionName.Focus();
        EditorPanel.BringIntoView();
    }

    private void TypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ActionType.SelectedIndex < 0) return;
        if (e.RemovedItems.Count > 0) _draftPaths[ActionType.Items.IndexOf(e.RemovedItems[0])] = ActionPath.Text;
        ActionPath.Text = _draftPaths[ActionType.SelectedIndex];
        ArgumentsPanel.Visibility = Method == LaunchMethod.Exe ? Visibility.Visible : Visibility.Collapsed;
        PathLabel.Content = Method switch
        {
            LaunchMethod.Rdp => "远程桌面文件 (.rdp)",
            LaunchMethod.Bat => "批处理文件 (.bat)",
            _ => "程序路径 (.exe)"
        };
        EditStatus.Text = "";
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var filter = Method switch
        {
            LaunchMethod.Rdp => "远程桌面配置 (*.rdp)|*.rdp",
            LaunchMethod.Bat => "批处理脚本 (*.bat)|*.bat",
            _ => "可执行程序 (*.exe)|*.exe"
        };
        var picker = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        ActionPath.Text = picker.FileName;
        if (Method == LaunchMethod.Rdp && string.IsNullOrWhiteSpace(ActionName.Text))
            ActionName.Text = Path.GetFileNameWithoutExtension(picker.FileName);
        EditStatus.Text = "";
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (EditorPanel.Visibility != Visibility.Visible) return;
        var name = ActionName.Text.Trim();
        if (name.Length is < 1 or > 64)
        {
            Announce(EditStatus, "请填写 1 至 64 个字符的动作名称。");
            ActionName.Focus();
            return;
        }
        var original = _editing?.Action;
        var path = ActionPath.Text.Trim().Trim('"');
        var args = Method == LaunchMethod.Exe ? ActionArgs.Text : "";
        if (Method == LaunchMethod.Rdp)
        {
            if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            {
                Announce(EditStatus, "请选择本机已有的 .rdp 文件。");
                ActionPath.Focus();
                return;
            }
            var oldRdp = RdpFile(original);
            args = oldRdp == path ? original!.Arguments : $"\"{path}\"";
            path = oldRdp is not null ? original!.Path : Path.Combine(Environment.SystemDirectory, "mstsc.exe");
            if (!File.Exists(path))
            {
                Announce(EditStatus, "未找到 Windows 远程桌面客户端，请检查 mstsc.exe。");
                return;
            }
        }
        var action = new LocalHostAction(original?.Id ?? Guid.NewGuid().ToString("N"), name, path, args, Method == LaunchMethod.Bat);
        try { _agent.SaveAction(action); }
        catch (Exception ex) when (IsLocalError(ex)) { Announce(EditStatus, ex.Message); return; }
        var saved = new ActionRow(action);
        if (_editing is null) _rows.Add(saved);
        else
        {
            saved.LastResult = _editing.LastResult;
            _rows[_rows.IndexOf(_editing)] = saved;
        }
        ShowList(saved);
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (_editing is not { } row) return;
        if (MessageBox.Show(this, $"移除「{row.Name}」？已经绑定这个动作的房间需要重新选择。", "移除本机动作",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        try { _agent.RemoveAction(row.Action.Id); }
        catch (Exception ex) when (IsLocalError(ex)) { Announce(EditStatus, ex.Message); return; }
        _rows.Remove(row);
        ShowList(null);
    }

    private void CancelClick(object sender, RoutedEventArgs e) => ShowList(_editing);

    private void ShowList(ActionRow? focusRow)
    {
        _editing = null;
        EditorPanel.Visibility = Visibility.Collapsed;
        ListPanel.Visibility = Visibility.Visible;
        UpdateEmptyState();
        Dispatcher.InvokeAsync(() =>
        {
            if (!ListPanel.IsVisible) return;
            if (focusRow is not null && ActionList.ItemContainerGenerator.ContainerFromItem(focusRow) is FrameworkElement item)
            {
                item.BringIntoView();
                item.MoveFocus(new TraversalRequest(FocusNavigationDirection.Last));
            }
            else NewButton.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void PauseChanged(object sender, RoutedEventArgs e)
    {
        var paused = PauseBox.IsChecked == true;
        _agent.Paused = paused;
        PauseBox.Content = paused ? "恢复接令" : "暂停接令";
        Announce(ConnectionStatus, paused ? "已暂停接令" : string.IsNullOrEmpty(_agent.Settings.DeviceId) ? "尚未配对" : "正在连接协调服务器…");
    }

    private void LoadRunAtLogin()
    {
        if (_isolated)
        {
            AutoRunBox.IsEnabled = false;
            AutoRunBox.ToolTip = "隔离运行时不更改 Windows 登录启动设置";
            ToolTipService.SetShowOnDisabled(AutoRunBox, true);
            return;
        }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            AutoRunBox.IsChecked = key?.GetValue(RunValue) is string;
        }
        catch (Exception ex) when (IsLocalError(ex))
        {
            AutoRunBox.IsEnabled = false;
            Announce(AutoRunStatus, "无法读取当前用户的登录启动设置。");
        }
    }

    private void AutoRunClick(object sender, RoutedEventArgs e)
    {
        if (_isolated) return;
        var requested = AutoRunBox.IsChecked == true;
        try
        {
            var exe = Path.Combine(AppContext.BaseDirectory, HostLaunchAgent.Executable);
            if (requested && !File.Exists(exe)) throw new IOException("助手目录中缺少小号启动器.exe，请使用完整助手包。");
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (requested) key.SetValue(RunValue, $"\"{exe}\"", RegistryValueKind.String);
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
            AutoRunStatus.Text = "";
        }
        catch (Exception ex) when (IsLocalError(ex)) { Announce(AutoRunStatus, ex.Message); }
        LoadRunAtLogin();
    }

    private static bool IsLocalError(Exception ex) => ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or SecurityException;
}
