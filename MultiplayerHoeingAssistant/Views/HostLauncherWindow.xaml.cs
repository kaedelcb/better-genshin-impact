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
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class HostLauncherWindow : Window
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "NexusBGI.HostLauncher";
    private readonly HostLaunchAgent _agent = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ObservableCollection<ActionRow> _rows = [];
    private readonly ObservableCollection<RoomRow> _rooms = [];
    private bool IsIsolated => _agent.IsIsolated;
    private ActionRow? _editing;
    private readonly string[] _draftPaths = ["", "", ""];
    private readonly string[] _closePaths = ["", "", "", ""];
    private TaskbarIcon? _tray;
    private System.Drawing.Icon? _trayImage;
    private bool _exiting;

    private enum LaunchMethod { Exe, Rdp, Bat }
    private enum CloseMethod { None, Exe, Bat, Session }
    private LaunchMethod Method => (LaunchMethod)ActionType.SelectedIndex;
    private CloseMethod ClosingMethod => (CloseMethod)CloseType.SelectedIndex;

    private static string RoomTitle(LocalHostPair pair) => $"{pair} · {pair.DeviceId[..Math.Min(6, pair.DeviceId.Length)]}";

    private sealed class Grant(LocalHostPair pair, bool allowed)
    {
        public string DeviceId { get; } = pair.DeviceId;
        public string Title { get; } = $"{RoomTitle(pair)} · {pair.Server}";
        public bool Allowed { get; set; } = allowed;
    }

    private sealed class RoomRow(LocalHostPair pair) : ViewModelBase
    {
        private string _network = "正在连接…";
        private string _error = "";
        private bool _busy;
        internal LocalHostPair Pair { get; private set; } = pair;
        public string Title => RoomTitle(Pair);
        public string Server => Pair.Server;
        public bool ShareLogs => Pair.ShareLogs;
        public string PauseText => Pair.Paused ? "恢复" : "暂停";
        public string PauseLabel => $"{PauseText} {Title}";
        public string Status => _busy ? "正在解除配对…" : Pair.Paused ? $"已暂停 · {_network}" : _network;
        public bool CanManage => !_busy;
        public string Error { get => _error; set => SetProperty(ref _error, value); }

        internal void Update(LocalHostPair current, string? network = null, bool? busy = null)
        {
            var status = Status;
            var changed = Pair.RoomCode != current.RoomCode || Pair.Paused != current.Paused || Pair.ShareLogs != current.ShareLogs;
            Pair = current;
            if (network is not null) _network = network;
            if (busy is not null && _busy != busy.Value)
            {
                _busy = busy.Value;
                OnPropertyChanged(nameof(CanManage));
            }
            if (changed)
            {
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(ShareLogs));
                OnPropertyChanged(nameof(PauseText));
                OnPropertyChanged(nameof(PauseLabel));
            }
            if (status != Status) OnPropertyChanged(nameof(Status));
        }
    }

    private sealed class ActionRow(LocalHostAction action, LocalHostRun? run, bool isolated) : ViewModelBase
    {
        internal LocalHostAction Action { get; } = action;
        internal LocalHostRun? Run { get; private set; } = run;
        public string Name => Action.Name;
        public string Method => Action.Batch ? "BAT" : RdpFile(Action) is null ? "EXE" : "RDP";
        public string CloseDescription => Action.CloseKind is null ? "未启用关闭"
            : $"{(Action.CloseKind == "session" ? "专用用户自行退出" : Action.CloseCommand?.Batch == true ? "关闭 BAT" : "关闭 EXE")} · UID {Action.Uid} · 已授权 {Action.AllowedDeviceIds?.Count ?? 0} 个配对";
        public Visibility TestCloseVisibility => Action.CloseKind == "custom" ? Visibility.Visible : Visibility.Collapsed;
        public bool CanTestClose => Action.CloseKind == "custom" && !isolated;
        public string TestCloseHint => isolated ? "隔离运行时禁用试关闭" : "确认后执行本机登记的关闭动作";
        public Visibility RunVisibility => Run is null ? Visibility.Collapsed : Visibility.Visible;
        public string RunDescription
        {
            get
            {
                if (Run is not { } current) return "";
                var state = current.State switch
                {
                    LocalHostRunState.Started => "已发起启动",
                    LocalHostRunState.CloseSent => "已发出关闭动作，退出待确认",
                    LocalHostRunState.Closing => "关闭结果未知，请核实",
                    _ => "启动结果未知，请核实"
                };
                return $"{current.RoomCode ?? "旧配对"} · {current.StartedAt.ToLocalTime():MM-dd HH:mm} · {state}";
            }
        }
        public override string ToString() => Name;
        private string _lastResult = run is null ? "暂无运行记录" : "已恢复本机执行记录";
        public string LastResult { get => _lastResult; set => SetProperty(ref _lastResult, value); }
        internal void UpdateRun(LocalHostRun? current)
        {
            Run = current;
            OnPropertyChanged(nameof(RunDescription));
            OnPropertyChanged(nameof(RunVisibility));
        }
    }

    public HostLauncherWindow()
    {
        InitializeComponent();
        MemberDialogTheme.Apply(this);
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
        var settings = _agent.Settings;
        ServerBox.Text = settings.Server;
        NameBox.Text = settings.Name;
        RoomList.ItemsSource = _rooms;
        RefreshRooms();
        SetPairPanel(_rooms.Count == 0);
        foreach (var action in settings.Actions) _rows.Add(new(action, settings.Runs.GetValueOrDefault(action.Id), IsIsolated));
        ActionList.ItemsSource = _rows;
        UpdateEmptyState();
        LoadRunAtLogin();
        if (_agent.LoadError is { } error)
        {
            LoadStatus.Text = error;
            PairButton.IsEnabled = NewButton.IsEnabled = PauseBox.IsEnabled = false;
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

    private void RefreshRooms()
    {
        var settings = _agent.Settings;
        foreach (var row in _rooms.Where(r => !settings.Pairings.Any(p => p.DeviceId == r.Pair.DeviceId)).ToArray())
            _rooms.Remove(row);
        foreach (var pair in settings.Pairings)
        {
            var room = _rooms.FirstOrDefault(r => r.Pair.DeviceId == pair.DeviceId);
            if (room is null) _rooms.Add(new(pair));
            else room.Update(pair);
        }
        DeviceName.Text = _rooms.Count == 0 ? settings.Name : $"已配对房间 · {_rooms.Count}";
        PauseBox.IsChecked = settings.Paused;
        PauseBox.Content = settings.Paused ? "解除总暂停" : "暂停全部";
        var paused = settings.Pairings.Count(p => p.Paused);
        Announce(ConnectionStatus, settings.Paused ? "所有房间已暂停接令" : _rooms.Count == 0 ? "尚未配对"
            : paused == 0 ? "各房间独立接令" : $"已单独暂停 {paused} 个配对");
    }

    private void UpdateConnectionStatus(string deviceId, string text) => Dispatcher.BeginInvoke(() =>
    {
        if (_agent.Settings.Pairings.FirstOrDefault(p => p.DeviceId == deviceId) is { } pair)
            _rooms.FirstOrDefault(r => r.Pair.DeviceId == deviceId)?.Update(pair, text);
    });

    private void UpdateActionResult(string id, string result) => Dispatcher.BeginInvoke(() =>
    {
        Announce(LastAction, result);
        if (_rows.FirstOrDefault(item => item.Action.Id == id) is not { } row) return;
        row.LastResult = result;
        row.UpdateRun(_agent.Settings.Runs.GetValueOrDefault(id));
    });

    private void ShareLogsChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: RoomRow row } box || !row.CanManage
            || !box.IsLoaded || box.IsChecked == row.ShareLogs) return;
        row.Error = "";
        try { _agent.SetLogSharing(row.Pair.DeviceId, box.IsChecked == true); }
        catch (Exception ex) when (IsLocalError(ex)) { row.Error = "日志共享设置未保存，" + ex.Message; }
        RefreshRooms();
        box.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
    }

    private void RoomPauseClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RoomRow row } || !row.CanManage) return;
        row.Error = "";
        try { _agent.SetRoomPaused(row.Pair.DeviceId, !row.Pair.Paused); }
        catch (Exception ex) when (IsLocalError(ex)) { row.Error = "未能保存暂停设置，" + ex.Message; }
        RefreshRooms();
    }

    private async void UnpairClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RoomRow row } || !row.CanManage) return;
        if (MessageBox.Show(this, $"解除「{row.Title}」的配对？\n{row.Server}\n将停止该配对接令并撤销关闭权限，保留本机动作和已发起的程序。",
            "解除房间配对", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        var id = row.Pair.DeviceId;
        row.Error = "";
        row.Update(row.Pair, busy: true);
        ActionList.IsEnabled = NewButton.IsEnabled = false;
        try { await _agent.UnpairAsync(id, _lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (OperationCanceledException) { row.Error = "服务器回应超时，尚未确认解除。"; }
        catch (Exception ex) when (ex is HttpRequestException or FormatException || IsLocalError(ex)) { row.Error = ex.Message; }
        if (_lifetime.IsCancellationRequested) return;
        row.Update(row.Pair, busy: false);
        RefreshRooms();
        ActionList.IsEnabled = NewButton.IsEnabled = PairButton.IsEnabled && _rooms.All(r => r.CanManage);
        if (_rooms.Contains(row)) return;
        var settings = _agent.Settings;
        for (var i = 0; i < _rows.Count; i++)
        {
            var item = _rows[i];
            var action = settings.Actions.First(a => a.Id == item.Action.Id);
            if (!ReferenceEquals(item.Action, action))
                _rows[i] = new(action, settings.Runs.GetValueOrDefault(action.Id), IsIsolated) { LastResult = item.LastResult };
            else item.UpdateRun(settings.Runs.GetValueOrDefault(action.Id));
        }
        if (row.Error.Length > 0) Announce(LoadStatus, "配对已解除，本机配置写入失败。" + row.Error);
        else Announce(LastAction, $"已解除「{row.Title}」的配对。");
        if (_rooms.Count == 0) SetPairPanel(true);
        PairToggle.Focus();
    }

    private void SetPairPanel(bool expanded)
    {
        PairPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        PairToggle.Content = expanded ? "收起配对" : "添加房间";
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
        ActionList.IsEnabled = NewButton.IsEnabled = false;
        PairStatus.SetResourceReference(TextBlock.ForegroundProperty, "GoldText");
        Announce(PairStatus, "正在配对…");
        PairStatus.BringIntoView();
        try
        {
            await _agent.PairAsync(ServerBox.Text, CodeBox.Text, NameBox.Text, _lifetime.Token);
            var settings = _agent.Settings;
            NameBox.Text = settings.Name;
            ServerBox.Text = settings.Server;
            CodeBox.Clear();
            PairStatus.Text = "";
            RefreshRooms();
            SetPairPanel(false);
            Announce(LastAction, $"已添加配对「{settings.Pairings[^1]}」。");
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
            ActionList.IsEnabled = NewButton.IsEnabled = _rooms.All(r => r.CanManage);
            if (PairPanel.Visibility != Visibility.Visible) PairToggle.Focus();
            else PairStatus.BringIntoView();
        }
    }

    private void UpdateEmptyState() => EmptyActions.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private async void TestClick(object sender, RoutedEventArgs e) => await TestAsync(sender, close: false);
    private async void TestCloseClick(object sender, RoutedEventArgs e) => await TestAsync(sender, close: true);

    private async Task TestAsync(object sender, bool close)
    {
        if (sender is not Button { DataContext: ActionRow row } button || !ListPanel.IsEnabled || ListPanel.Visibility != Visibility.Visible) return;
        var current = row.Run;
        if (close)
        {
            if (!row.CanTestClose || row.Action.CloseCommand is not { } command) return;
            if (MessageBox.Show(this, $"现在执行「{row.Name}」的关闭动作？\n游戏 UID {row.Action.Uid}\n{command.Path}\n可能退出正在使用的小号，请先保存操作。",
                "试关闭", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        }
        else if (current is not null && MessageBox.Show(this, $"「{row.Name}」已有启动记录。再次试启动会撤销原关闭权限，请先确认原程序已退出。",
            "再次试启动", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        ListPanel.IsEnabled = false;
        row.LastResult = close ? "正在试关闭…" : "正在试启动…";
        try
        {
            await Task.Run(() => _agent.TestAction(row.Action.Id, close, current), _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsLocalError(ex) || ex is Win32Exception)
        {
            UpdateActionResult(row.Action.Id, (close ? "试关闭失败，" : "试启动失败，") + ex.Message);
        }
        finally
        {
            ListPanel.IsEnabled = true;
            if (!_lifetime.IsCancellationRequested) button.Focus();
        }
    }

    private void ConfirmExitedClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ActionRow row } || row.Run is not { } current) return;
        if (MessageBox.Show(this, $"已确认「{row.Name}」的小号程序退出？\n{row.RunDescription}\n将清除本机启动记录并允许再次启动。此操作不会关闭程序。",
            "确认小号已退出", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        try { _agent.ConfirmExited(row.Action.Id, current); }
        catch (Exception ex) when (IsLocalError(ex)) { UpdateActionResult(row.Action.Id, ex.Message); }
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
        var close = action?.CloseKind switch
        {
            "custom" => action.CloseCommand?.Batch == true ? CloseMethod.Bat : CloseMethod.Exe,
            "session" => CloseMethod.Session,
            _ => CloseMethod.None
        };
        CloseType.SelectedIndex = -1;
        Array.Fill(_closePaths, "");
        _closePaths[(int)close] = action?.CloseCommand?.Path ?? "";
        CloseArgs.Text = action?.CloseCommand?.Arguments ?? "";
        CloseType.SelectedIndex = (int)close;
        ActionUid.Text = action?.Uid ?? "";
        var grants = _agent.Settings.Pairings.Where(p => p.RoomCode is not null)
            .Select(p => new Grant(p, action?.AllowedDeviceIds?.Contains(p.DeviceId) == true)).ToArray();
        GrantList.ItemsSource = grants;
        NoKnownRooms.Visibility = grants.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SetPairPanel(false);
        PairToggle.IsEnabled = false;
        ListPanel.Visibility = Visibility.Collapsed;
        EditorPanel.Visibility = Visibility.Visible;
        ActionName.Focus();
        BodyScroll.ScrollToTop();
    }

    private void CloseTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CloseType.SelectedIndex < 0) return;
        if (e.RemovedItems.Count > 0) _closePaths[CloseType.Items.IndexOf(e.RemovedItems[0])] = ClosePath.Text;
        ClosePath.Text = _closePaths[CloseType.SelectedIndex];
        CloseConfig.Visibility = ClosingMethod == CloseMethod.None ? Visibility.Collapsed : Visibility.Visible;
        CloseCommandPanel.Visibility = ClosingMethod is CloseMethod.Exe or CloseMethod.Bat ? Visibility.Visible : Visibility.Collapsed;
        CloseArgumentsPanel.Visibility = ClosingMethod == CloseMethod.Exe ? Visibility.Visible : Visibility.Collapsed;
        ClosePathLabel.Content = ClosingMethod == CloseMethod.Bat ? "关闭脚本 (.bat)" : "关闭程序 (.exe)";
        CloseHint.Text = ClosingMethod == CloseMethod.Session
            ? "仅用于专用 Windows 用户。请由该用户在自己的小号助手里自愿开启正常退出。宿主只登记此选项，不操作其他用户的会话。"
            : "只执行你在这里登记的本机动作。发出关闭动作后，仍需确认小号实际退出。";
        EditStatus.Text = "";
    }

    private void BrowseCloseClick(object sender, RoutedEventArgs e)
    {
        if (ClosingMethod is not (CloseMethod.Exe or CloseMethod.Bat)) return;
        var filter = ClosingMethod == CloseMethod.Bat ? "批处理脚本 (*.bat)|*.bat" : "可执行程序 (*.exe)|*.exe";
        var picker = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        ClosePath.Text = picker.FileName;
        EditStatus.Text = "";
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
        var closeKind = ClosingMethod switch
        {
            CloseMethod.Exe or CloseMethod.Bat => "custom",
            CloseMethod.Session => "session",
            _ => null
        };
        var command = closeKind == "custom" ? new LocalHostCommand(ClosePath.Text.Trim().Trim('"'),
            ClosingMethod == CloseMethod.Exe ? CloseArgs.Text : "", ClosingMethod == CloseMethod.Bat) : null;
        var ids = closeKind is null ? null : GrantList.Items.Cast<Grant>().Where(g => g.Allowed).Select(g => g.DeviceId).ToArray();
        var action = new LocalHostAction(original?.Id ?? Guid.NewGuid().ToString("N"), name, path, args, Method == LaunchMethod.Bat,
            closeKind, closeKind is null ? null : ActionUid.Text.Trim(), ids, command);
        try { _agent.SaveAction(action); }
        catch (Exception ex) when (IsLocalError(ex))
        {
            Announce(EditStatus, ex.Message);
            EditStatus.BringIntoView();
            return;
        }
        var saved = new ActionRow(action, _agent.Settings.Runs.GetValueOrDefault(action.Id), IsIsolated);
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
        EditStatus.Text = "";
        PairToggle.IsEnabled = true;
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
        if (_agent.Paused == (PauseBox.IsChecked == true)) return;
        try { _agent.Paused = PauseBox.IsChecked == true; }
        catch (Exception ex) when (IsLocalError(ex)) { Announce(LoadStatus, "未能保存全局暂停设置，" + ex.Message); }
        RefreshRooms();
    }

    private void LoadRunAtLogin()
    {
        if (IsIsolated)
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
        if (IsIsolated) return;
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
