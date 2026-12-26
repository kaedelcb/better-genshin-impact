using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class HolderLaunchCard : UserControl
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private const int PollIntervalMilliseconds = 5000;

    private readonly Func<bool> _connected;
    public Button SettingsToggle => SettingsButton;
    internal bool HasPendingChanges => DirtyStatus.Visibility == Visibility.Visible || _pendingFeedback != null;
    private readonly string _roomCode;
    private readonly string _serverUrl;
    private readonly Func<HolderLaunchRoomRequest, CancellationToken, Task<HolderLaunchRoomReply>> _invoke;
    private readonly Func<string, string> _displayName;
    private readonly DispatcherTimer _pollTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<string, HolderEditor> _editors = new(StringComparer.Ordinal);
    private HolderEditor[] _rows = [];
    private CancellationTokenSource? _request;
    private long _pollAfter;
    private TextBlock? _pendingFeedback;
    private bool _hasCurrentView;
    private bool _isHoeing, _isPot, _isChuanSan, _supportsManagement, _applying, _editingRules;
    private HolderLaunchSettings? _savedSettings;
    private IReadOnlyList<HolderRule>? _rules;
    private IReadOnlyList<int> _disabledRules = [];
    private IReadOnlyList<HolderRule>? ActiveRules => _disabledRules.Count == 0 ? _rules
        : _rules?.Where((_, index) => !_disabledRules.Contains(index)).ToArray();
    private string[]? _stopTargets;
    private DateTimeOffset? _codeExpires;
    internal IReadOnlyList<string> MemberUids { get; set; } = [];
    private bool StopEnabled => AutomaticStop.IsChecked == true;
    private bool HasStopRules => ActiveRules?.Any(rule => rule.Operation == "stop") == true;
    private bool RuleDraftChanged(HolderLaunchSettings saved) => !_disabledRules.SequenceEqual(saved.DisabledRules ?? [])
        || StopEnabled != (saved.EffectiveRules()?.Any(rule => rule.Operation == "stop") == true)
        || !HolderRuleWindow.SameRules(_rules, saved.Rules);
    private bool OptionsDirty => _savedSettings is { } saved &&
        (AutomaticLaunch.IsChecked != saved.Automatic || _supportsManagement &&
            (StopModeBox.SelectedValue as string != saved.StopMode || WaitForIdle.IsChecked != saved.WaitForIdle
             || RuleDraftChanged(saved)
             || _isHoeing && (AutoReady.IsChecked != saved.AutoReady || IntervalSeconds.Text != saved.IntervalSeconds.ToString())));
    public static readonly DependencyProperty SettingsVisibilityProperty = DependencyProperty.Register(
        nameof(SettingsVisibility), typeof(Visibility), typeof(HolderLaunchCard), new PropertyMetadata(Visibility.Collapsed));
    public Visibility SettingsVisibility
    {
        get => (Visibility)GetValue(SettingsVisibilityProperty);
        private set => SetValue(SettingsVisibilityProperty, value);
    }

    private void ShowSettings(bool open)
    {
        SettingsVisibility = SettingsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Content = open ? "收起设置" : "管理设置";
        SaveButton.SetResourceReference(StyleProperty, open ? "RoomMainAction" : "RoomAction");
    }

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        NavigateSettings(SettingsVisibility != Visibility.Visible);
    }

    internal void NavigateSettings(bool open)
    {
        if (!SettingsButton.IsEnabled) return;
        ShowSettings(open);
        UpdateControls();
        UpdateLayout();
        SettingsButton.BringIntoView();
    }

    public HolderLaunchCard(string roomCode, string serverUrl,
        Func<HolderLaunchRoomRequest, CancellationToken, Task<HolderLaunchRoomReply>> invoke,
        Func<string, string> displayName, Func<bool>? connected = null)
    {
        _connected = connected ?? (() => true);
        _roomCode = roomCode;
        _serverUrl = serverUrl.Trim();
        _invoke = invoke;
        _displayName = displayName;
        InitializeComponent();
        CopyServerButton.IsEnabled = _serverUrl.Length > 0;

        Loaded += (_, _) => UpdatePolling();
        Unloaded += (_, _) => StopPolling();
        IsVisibleChanged += (_, _) => UpdatePolling();
        _pollTimer.Tick += PollTick;
    }

    private void UpdatePolling()
    {
        if (!IsLoaded || !IsVisible)
        {
            StopPolling();
            return;
        }
        if (_pollTimer.IsEnabled) return;
        _pollTimer.Start();
        if (_request is not null) return;
        _hasCurrentView = false;
        UpdateControls();
        SetMessage(ReadStatus, "正在读取小号设置…");
        _ = ExchangeAsync("read");
    }

    private void StopPolling()
    {
        _pollTimer.Stop();
        _hasCurrentView = false;
        DismissStopConfirmation(focus: false);
        // Tab changes stop polling. An explicit operation keeps its window-close cancellation.
        if (_pendingFeedback is not null) return;
        var request = _request;
        _request = null;
        request?.Cancel();
        UpdateControls();
    }

    private void PollTick(object? sender, EventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var row in _rows) row.RefreshStatus(now);
        if (_codeExpires <= now)
        {
            DisplayPairCode(null);
            SetMessage(PairStatus, "配对码已过期，需要配对时请重新生成。");
        }
        if (_request is null && Environment.TickCount64 >= _pollAfter)
            _ = ExchangeAsync("read");
    }

    private async Task ExchangeAsync(string operation, bool foreground = false, HolderLaunchSettings? settings = null,
        string? uid = null, IReadOnlyList<string>? uids = null)
    {
        var owner = Window.GetWindow(this);
        if (!IsLoaded || !IsVisible || owner is { WindowState: WindowState.Minimized } || _pendingFeedback is not null || _editingRules
            || (!foreground && _request is not null) || (operation != "read" && !_hasCurrentView)) return;
        if (operation is not ("read" or "save") && !_connected())
        {
            SetMessage(ActionStatus, "连接已变化，请先连接此房间再操作。");
            UpdateControls();
            return;
        }
        if (foreground) DismissStopConfirmation(focus: false);

        // An explicit action can supersede a background read. A late read never replaces its result.
        var previous = _request;
        using var request = new CancellationTokenSource(RequestTimeout);
        _request = request;
        var feedback = foreground ? (operation == "pair" ? PairStatus : ActionStatus) : null;
        _pendingFeedback = feedback;
        previous?.Cancel();
        if (operation == "pair") DisplayPairCode(null);
        if (feedback is not null)
            SetMessage(feedback, operation switch
            {
                "read" => "正在刷新小号状态…",
                "pair" => "正在生成配对码…",
                "save" => "正在保存小号设置…",
                "start" => "正在提交启动请求…",
                "stop" => "正在提交下线请求…",
                "cancelStart" => "正在取消启动…",
                "cancelStop" => "正在取消下线…",
                _ => null
            });
        UpdateControls();

        void CancelOnClose(object? sender, EventArgs e)
        {
            if (!ReferenceEquals(_request, request)) return;
            _request = null;
            _pendingFeedback = null;
            _pollTimer.Stop();
            request.Cancel();
        }

        if (owner is not null) owner.Closed += CancelOnClose;
        try
        {
            var reply = await _invoke(new HolderLaunchRoomRequest(_roomCode, operation, settings, uid, uids), request.Token)
                .WaitAsync(request.Token);
            if (ReferenceEquals(_request, request)) ApplyReply(operation, reply);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_request, request))
                ReportUnavailable(request.IsCancellationRequested
                    ? "小号管理请求超时，结果待确认。请刷新。"
                    : "小号管理请求取消，结果待确认。请刷新。");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_request, request))
                ReportUnavailable($"小号管理请求未确认。{ex.GetBaseException().Message}");
        }
        finally
        {
            if (owner is not null) owner.Closed -= CancelOnClose;
            if (ReferenceEquals(_request, request))
            {
                _request = null;
                _pendingFeedback = null;
                _pollAfter = Environment.TickCount64 + PollIntervalMilliseconds;
                UpdateControls();
            }
        }
    }

    private void ApplyReply(string operation, HolderLaunchRoomReply reply)
    {
        if (!reply.Accepted)
        {
            var message = reply.Message ?? "服务端拒绝了小号管理请求。";
            if (operation == "read") ReportUnavailable(message);
            else if (_pendingFeedback is { } target) SetMessage(target, message);
            return;
        }
        if (reply is not { Settings: { } settings, Devices: { } devices, Rows: { } rows })
        {
            ReportUnavailable("服务端返回的小号状态不完整。请刷新确认。");
            return;
        }

        var confirmedSave = operation == "save";
        if (_savedSettings != null && (_isHoeing != reply.IsHoeing || _isPot != reply.IsPot || _supportsManagement != reply.SupportsManagement)
            && (OptionsDirty || _rows.Any(row => row.IsDirty)))
        {
            ReportUnavailable("房间类型或管理功能已变化。原草稿已保留，请核对后重新打开该档案。");
            return;
        }
        if (_stopTargets != null && (_savedSettings?.StopMode != settings.StopMode || _savedSettings?.WaitForIdle != settings.WaitForIdle))
        {
            DismissStopConfirmation(focus: false);
            SetMessage(ActionStatus, "下线设置已更改，请重新确认。");
        }
        var previous = confirmedSave ? null : _savedSettings;
        _isHoeing = reply.IsHoeing;
        _isPot = reply.IsPot;
        _isChuanSan = reply.IsChuanSan;
        _supportsManagement = reply.SupportsManagement;
        _applying = true;
        try
        {
            if (confirmedSave && (_supportsManagement || settings.Bindings.Count != 0)) ShowSettings(false);
            if (previous == null || AutomaticLaunch.IsChecked == previous.Automatic) AutomaticLaunch.IsChecked = settings.Automatic;
            if (previous == null || AutoReady.IsChecked == previous.AutoReady) AutoReady.IsChecked = settings.AutoReady;
            if (previous == null || IntervalSeconds.Text == previous.IntervalSeconds.ToString()) IntervalSeconds.Text = settings.IntervalSeconds.ToString();
            if (previous == null || StopModeBox.SelectedValue as string == previous.StopMode) StopModeBox.SelectedValue = settings.StopMode;
            if (previous == null || WaitForIdle.IsChecked == previous.WaitForIdle) WaitForIdle.IsChecked = settings.WaitForIdle;
            if (previous == null || !RuleDraftChanged(previous))
            {
                _rules = settings.Rules;
                _disabledRules = settings.DisabledRules ?? [];
                AutomaticStop.IsChecked = settings.AutoStop != false && HasStopRules;
            }
            _savedSettings = settings;
        }
        finally { _applying = false; }
        var holderIds = (_isHoeing ? settings.HolderUids ?? settings.Bindings.Select(b => b.Uid).ToArray() : rows.Select(r => r.Uid))
            .ToHashSet(StringComparer.Ordinal);
        var boundIds = settings.Bindings.Where(b => holderIds.Contains(b.Uid)).Select(b => b.DeviceId).ToHashSet();
        var hosts = devices.Where(d => boundIds.Contains(d.Id)).ToArray();
        var ready = hosts.Count(d => d.Online && !d.Paused);
        var paused = hosts.Count(d => d.Online && d.Paused);
        var summary = settings.Automatic ? "自动启动已开启" : "自动启动已关闭";
        if (_supportsManagement)
        {
            summary = $"{holderIds.Count} 个小号  ·  " + (settings.Automatic ? "自动启动开" : "自动启动关");
            summary += settings.EffectiveRules()?.Any(rule => rule.Operation == "stop") == true ? "  ·  自动下线开" : "  ·  自动下线关";
        }
        summary += boundIds.Count == 0 ? "  ·  尚未绑定启动器" : $"  ·  {ready}/{boundIds.Count} 台可接令";
        if (paused > 0) summary += $"  ·  {paused} 台已暂停";
        SetMessage(SummaryText, _isChuanSan ? $"{holderIds.Count} 个运行环境 · {ready}/{boundIds.Count} 台启动器可接令" : summary);

        var nextRows = new List<HolderEditor>(rows.Count);
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows)
        {
            if (!_editors.TryGetValue(row.Uid, out var editor))
                _editors[row.Uid] = editor = new HolderEditor(row.Uid, this);
            editor.ApplySnapshot(row, _displayName(row.Uid), settings.Bindings.FirstOrDefault(b => b.Uid == row.Uid),
                devices, holderIds.Contains(row.Uid), confirmedSave, now);
            nextRows.Add(editor);
        }
        if (!_rows.SequenceEqual(nextRows))
            HolderRows.ItemsSource = _rows = nextRows.ToArray();

        _hasCurrentView = true;
        SetMessage(ReadStatus, null);
        if (_pendingFeedback is not { } feedback) return;

        if (operation == "pair")
        {
            DisplayPairCode(reply.PairCode);
            SetMessage(feedback, PairCodeBox.Visibility == Visibility.Visible
                ? "配对码可使用一次，请在 10 分钟内完成配对。"
                : "服务端未返回配对码，请重试。");
            return;
        }

        SetMessage(feedback, reply.Message ?? (operation switch
        {
            "read" => "小号状态已刷新。",
            "save" => "小号设置已保存。",
            "start" => "已提交启动请求。请查看各小号的启动状态。",
            "stop" => "已提交下线请求。请查看各小号的下线状态。",
            "cancelStart" => "已提交取消启动请求，请核对小号状态。",
            "cancelStop" => "已提交取消下线请求，请核对小号状态。",
            _ => null
        }));
    }

    private void DisplayPairCode(string? code)
    {
        _codeExpires = string.IsNullOrWhiteSpace(code) ? null : DateTimeOffset.UtcNow.AddMinutes(10);
        PairCodeBox.Text = code ?? "";
        PairCodeBox.Visibility = CopyPairButton.Visibility = string.IsNullOrWhiteSpace(code)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ReportUnavailable(string message)
    {
        _hasCurrentView = false;
        if (_pendingFeedback is { } feedback)
        {
            SetMessage(ReadStatus, "小号状态待刷新。");
            SetMessage(feedback, message);
        }
        else SetMessage(ReadStatus, message);
    }

    private string StopModeLabel => StopModeBox.Items.OfType<ComboBoxItem>()
        .FirstOrDefault(item => item.Tag as string == _savedSettings?.StopMode)?.Content as string ?? "下线方式待确认";
    private bool StopModeChanged => StopModeBox.SelectedValue as string != _savedSettings?.StopMode;

    internal string? LocalUid { get; init; }
    internal Func<HolderLaunchBinding, bool>? HasLocalGrant { get; init; }
    internal Action<Window, HolderLaunchBinding>? ToggleLocalGrant { get; init; }

    private HolderLaunchBinding? OwnBinding => _savedSettings?.Bindings.FirstOrDefault(b => b.Uid == LocalUid);

    private void LocalSessionClick(object sender, RoutedEventArgs e)
    {
        if (_connected() && OwnBinding is { } binding && Window.GetWindow(this) is { } owner)
            ToggleLocalGrant?.Invoke(owner, binding);
        UpdateControls();
    }

    private void UpdateControls()
    {
        var connected = _connected();
        LocalSessionButton.Visibility = Visibility.Collapsed;
        if (connected && _supportsManagement && OwnBinding is { } local && HasLocalGrant != null)
        {
            var granted = HasLocalGrant(local);
            if (granted || StopModeBox.SelectedValue as string == "session")
            {
                LocalSessionButton.Visibility = Visibility.Visible;
                LocalSessionButton.Content = granted ? "撤销本机专用用户注销授权" : "允许本机专用用户正常注销…";
            }
        }
        StartAllButton.Visibility = PairButton.Visibility = PairHint.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        StopAllButton.Visibility = CancelStartAllButton.Visibility = CancelStopAllButton.Visibility =
            connected && _supportsManagement ? Visibility.Visible : Visibility.Collapsed;
        AutomaticStop.Visibility = RulesButton.Visibility = ManagementPanel.Visibility = _supportsManagement ? Visibility.Visible : Visibility.Collapsed;
        HoeingOptions.Visibility = _isHoeing ? Visibility.Visible : Visibility.Collapsed;
        var interval = _isHoeing ? _savedSettings?.IntervalSeconds ?? 60 : 60;
        LaunchHint.Text = connected
            ? $"自动和批量启动同机间隔 {interval} 秒，单号启动可跳过间隔。" + (_supportsManagement ? $"手动下线不等待空闲，将{StopModeLabel}。" : "")
            : "可直接修改小号设置。配对和手动操作需要连接此房间。";
        if (_isHoeing && !_rows.Any(row => row.IsHolder)) LaunchHint.Text = "在「管理设置」勾选要管理的小号。" + LaunchHint.Text;
        RosterHint.Text = _isHoeing ? "勾选登记成员作为小号。可先保存名单，绑定动作后才能启动或下线。"
            : "占位小号名单随「团购共享」中的档案设置更新。同机启动间隔为 60 秒。";
        var rules = ActiveRules;
        RuleHint.Text = rules == null
            ? _isHoeing ? "默认在任一主号报名后启动小号。" : "默认在任一主号进入房间后启动小号。"
            : $"启动规则 {rules.Count(rule => rule.Operation == "start")} 条  ·  下线规则 {rules.Count(rule => rule.Operation == "stop")} 条。";
        if (_disabledRules.Count > 0) RuleHint.Text += $"已停用 {_disabledRules.Count} 条，保存后仍可重新启用。";
        if (HasStopRules && !StopEnabled) RuleHint.Text += "自动下线已暂停，保存后保留下线规则。";
        if (_isPot)
        {
            RosterHint.Text = "小号名单随「罐子设置」保存。每轮只唤醒本次提供世界的小号。";
            RuleHint.Text = "开启自动启动并绑定设备动作后，按罐子调度需要启动，不使用锄地或团购规则。";
            AutomaticStop.Visibility = RulesButton.Visibility = Visibility.Collapsed;
        }
        if (_isChuanSan)
        {
            RosterHint.Text = "非主号成员是可轮用的运行环境。每个环境绑定一个启动动作。";
            RuleHint.Text = "传三按当前组和预备组的需求自动启动，不使用其他房间的启动或下线规则。";
            LaunchHint.Text = "已运行的环境直接换号；配对需要先连接本房间。";
            StartAllButton.Visibility = StopAllButton.Visibility = CancelStartAllButton.Visibility = CancelStopAllButton.Visibility = Visibility.Collapsed;
            AutomaticLaunch.Visibility = AutomaticStop.Visibility = RulesButton.Visibility = ManagementPanel.Visibility = Visibility.Collapsed;
        }
        else AutomaticLaunch.Visibility = Visibility.Visible;
        var requestInProgress = _pendingFeedback is not null;
        var editable = _hasCurrentView && !requestInProgress;
        var dirtyBindings = _rows.Any(row => row.IsDirty);
        var dirty = dirtyBindings || OptionsDirty;
        SettingsButton.IsEnabled = !requestInProgress;
        SaveButton.Visibility = SettingsVisibility == Visibility.Visible || dirty ? Visibility.Visible : Visibility.Collapsed;
        AutomaticLaunch.IsEnabled = AutomaticStop.IsEnabled = RulesButton.IsEnabled = ManagementPanel.IsEnabled = HolderRows.IsEnabled = editable;
        PairButton.IsEnabled = connected && editable;
        RefreshButton.IsEnabled = !requestInProgress;
        SaveButton.IsEnabled = editable && dirty;
        StartAllButton.IsEnabled = connected && editable && !dirtyBindings && _rows.Any(row => row.CanStartInBulk);
        var manageable = connected && editable && _supportsManagement;
        StopAllButton.IsEnabled = manageable && !dirtyBindings && _rows.Any(row => row.CanStop);
        CancelStartAllButton.IsEnabled = manageable && _rows.Any(row => row.CanCancelStart);
        CancelStopAllButton.IsEnabled = manageable && _rows.Any(row => row.CanCancelStop);
        DirtyStatus.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        if (_stopTargets != null && (!StopAllButton.IsEnabled || !_stopTargets.SequenceEqual(Targets("stop"))))
        {
            DismissStopConfirmation(focus: false);
            SetMessage(ActionStatus, "可下线的小号或设置已变化，请重新确认。");
        }
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_applying || _savedSettings == null) return;
        if (sender == StopModeBox)
            foreach (var row in _rows) row.RefreshStopMode();
        UpdateControls();
    }

    private void AutomaticClick(object sender, RoutedEventArgs e) => UpdateControls();

    private void AutomaticStopClick(object sender, RoutedEventArgs e)
    {
        if (StopEnabled && !HasStopRules)
        {
            AutomaticStop.IsChecked = false;
            EditRules(addStop: true);
        }
        UpdateControls();
    }

    private void EditRulesClick(object sender, RoutedEventArgs e) => EditRules(addStop: false);

    private void EditRules(bool addStop)
    {
        if (!_supportsManagement || !RulesButton.IsEnabled || Window.GetWindow(this) is not { } owner) return;
        DismissStopConfirmation(focus: false);
        var holders = _rows.Where(row => row.IsHolder).ToDictionary(row => row.Uid, row => row.Title);
        var members = (_isHoeing ? _rows.Select(row => row.Uid) : MemberUids).Except(holders.Keys)
            .ToDictionary(uid => uid, _displayName);
        // Keep the editor's roster and draft together while the modal dispatcher is running.
        _editingRules = true;
        var reading = _request;
        _request = null;
        reading?.Cancel();
        try
        {
            var editor = new HolderRuleWindow(owner, _isHoeing, _rules, _disabledRules, members, holders, addStop);
            if (editor.ShowDialog() != true) return;
            var enableStop = !HasStopRules || StopEnabled;
            _rules = editor.Result;
            _disabledRules = editor.Disabled;
            AutomaticStop.IsChecked = enableStop && HasStopRules;
            UpdateControls();
        }
        finally { _editingRules = false; }
    }
    private async void RefreshClick(object sender, RoutedEventArgs e) => await ExchangeAsync("read", foreground: true);
    private async void PairClick(object sender, RoutedEventArgs e) => await ExchangeAsync("pair", foreground: true);

    private async void StartAllClick(object sender, RoutedEventArgs e)
    {
        if (StartAllButton.IsEnabled)
            await ExchangeAsync("start", foreground: true, uids: _supportsManagement ? Targets("start") : null);
    }

    private async void StartHolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: HolderEditor { CanStart: true } row })
            await ExchangeAsync("start", foreground: true, uid: row.Uid);
    }

    private async void ManageHolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string operation, DataContext: HolderEditor row } && row.CanManage(operation))
            await ExchangeAsync(operation, foreground: true, uid: row.Uid);
    }

    private string[] Targets(string operation) => _rows.Where(row => row.CanManage(operation)).Select(row => row.Uid).ToArray();

    private async void ManageAllClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true, Tag: string operation } || !_connected() || !_supportsManagement) return;
        var targets = Targets(operation);
        if (targets.Length == 0) return;
        if (operation != "stop")
        {
            await ExchangeAsync(operation, foreground: true, uids: targets);
            return;
        }
        _stopTargets = targets;
        var names = targets.Select(uid => _editors[uid].Title == uid ? uid : $"{_editors[uid].Title}（{uid}）");
        StopTargetsText.Text = $"房间 {_roomCode} 的以下 {targets.Length} 个小号将{StopModeLabel}。手动下线不会等待任务空闲。\n" + string.Join("、", names);
        StopConfirmation.Visibility = Visibility.Visible;
        BackFromStopButton.Focus();
        StopConfirmation.BringIntoView();
    }

    internal bool DismissStopConfirmation(bool focus = true)
    {
        if (_stopTargets == null) return false;
        _stopTargets = null;
        StopConfirmation.Visibility = Visibility.Collapsed;
        if (focus) StopAllButton.Focus();
        return true;
    }

    private void BackFromStopClick(object sender, RoutedEventArgs e) => DismissStopConfirmation();

    private async void ConfirmStopClick(object sender, RoutedEventArgs e)
    {
        if (_stopTargets is not { Length: > 0 } targets) return;
        DismissStopConfirmation();
        if (!StopAllButton.IsEnabled || !targets.SequenceEqual(Targets("stop")))
        {
            SetMessage(ActionStatus, "可下线的小号已变化，请重新确认。");
            return;
        }
        await ExchangeAsync("stop", foreground: true, uids: targets);
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (!SaveButton.IsEnabled || _savedSettings is not { } saved) return;
        var interval = 60;
        if (_isHoeing && (!int.TryParse(IntervalSeconds.Text, out interval) || interval is < 0 or > 3600))
        {
            NavigateSettings(true);
            SetMessage(RuleHint, "同机启动间隔请填写 0 到 3600 之间的整数秒数。");
            IntervalSeconds.Focus();
            IntervalSeconds.SelectAll();
            return;
        }
        if (_rows.FirstOrDefault(row => row.IsHolder && row.NeedsAction) is { } incomplete)
        {
            SetMessage(ActionStatus, $"请为 {incomplete.Title} 选择启动动作，或将宿主设备设为「不绑定」。");
            return;
        }
        var holders = _rows.Where(row => row.IsHolder).ToArray();
        var bindings = holders.Select(row => row.DraftBinding).OfType<HolderLaunchBinding>().ToArray();
        var settings = saved with { Automatic = AutomaticLaunch.IsChecked == true, Bindings = bindings };
        if (_supportsManagement)
        {
            var uids = holders.Select(row => row.Uid).ToArray();
            var rules = _rules;
            if (rules?.Any(rule => rule.Targets?.Except(uids).Any() == true || rule.Members?.Intersect(uids).Any() == true) == true)
            {
                NavigateSettings(true);
                SetMessage(RuleHint, "名单已变化，请在规则中重新选择触发成员或目标小号。");
                RulesButton.Focus();
                return;
            }
            if (StopModeBox.SelectedValue is not string mode)
            {
                NavigateSettings(true);
                SetMessage(RuleHint, "请选择下线方式。");
                StopModeBox.Focus();
                return;
            }
            settings = settings with { HolderUids = _isHoeing ? uids : saved.HolderUids, AutoReady = !_isHoeing || AutoReady.IsChecked == true,
                IntervalSeconds = interval, StopMode = mode, WaitForIdle = WaitForIdle.IsChecked == true, Rules = rules,
                DisabledRules = _disabledRules, AutoStop = StopEnabled };
        }
        await ExchangeAsync("save", foreground: true, settings: settings);
    }

    private void CopyServerClick(object sender, RoutedEventArgs e) => Copy(_serverUrl, "服务器地址已复制。");
    private void CopyPairClick(object sender, RoutedEventArgs e) => Copy(PairCodeBox.Text, "配对码已复制。");

    private void Copy(string value, string message)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            Clipboard.SetText(value);
            SetMessage(PairStatus, message);
        }
        catch (ExternalException)
        {
            SetMessage(PairStatus, "剪贴板暂不可用，请重试。");
        }
    }

    private void OpenLauncherClick(object sender, RoutedEventArgs e)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, HostLaunchAgent.Executable);
        if (!File.Exists(executable))
        {
            SetMessage(LauncherStatus, $"助手目录中缺少 {HostLaunchAgent.Executable}，请使用完整助手包。");
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(executable) { WorkingDirectory = AppContext.BaseDirectory });
            SetMessage(LauncherStatus, null);
        }
        catch (Win32Exception ex)
        {
            SetMessage(LauncherStatus, $"无法启动小号管理器。{ex.Message}");
        }
    }

    private void HelpClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } owner) new HolderLaunchHelpWindow(owner).ShowDialog();
    }

    private static void SetMessage(TextBlock block, string? message)
    {
        var text = message ?? "";
        if (block.Text == text) return;
        block.Text = text;
        block.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (block.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private sealed record Choice(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed class HolderEditor(string uid, HolderLaunchCard owner) : ViewModelBase
    {
        private IReadOnlyList<HolderLaunchDevice> _devices = [];
        private IReadOnlyList<Choice> _deviceChoices = [], _actionChoices = [];
        private HolderLaunchBinding? _saved;
        private HolderLaunchRow? _reported;
        private string _title = uid, _deviceId = "", _actionId = "", _statusText = "";
        private bool _updatingChoices, _isHolder, _savedHolder;

        public string Uid { get; } = uid;
        public string Title => _title;
        public string StatusText => _statusText;
        public bool SupportsManagement => owner._supportsManagement;
        public bool IsSelectable => SupportsManagement && owner._isHoeing;
        public string SelectDescription => $"将 {Title}（{Uid}）设为小号";
        public string StopDescription => $"{Title} · {owner.StopModeLabel}，手动下线不等待空闲";
        public bool IsHolder
        {
            get => _isHolder;
            set
            {
                if (!IsSelectable || !SetProperty(ref _isHolder, value)) return;
                OnPropertyChanged(nameof(CanStart));
                OnPropertyChanged(nameof(CanStop));
                RefreshStatus(DateTimeOffset.UtcNow);
                owner.UpdateControls();
            }
        }
        public IReadOnlyList<Choice> DeviceChoices => _deviceChoices;
        public IReadOnlyList<Choice> ActionChoices => _actionChoices;
        public bool HasDevice => _deviceId.Length > 0;
        public bool NeedsAction => HasDevice && _actionId.Length == 0;
        private bool BindingChanged => _deviceId != (_saved?.DeviceId ?? "") || _actionId != (_saved?.ActionId ?? "");
        public bool IsDirty => IsHolder != _savedHolder || IsHolder && BindingChanged;
        private HolderLaunchDevice? BoundDevice => _devices.FirstOrDefault(d => d.Id == _saved?.DeviceId);
        private bool CanReceive => BoundDevice is { Online: true, Paused: false };
        public bool IsOnline => _reported?.Status == "online";
        public bool NeedsAttention => _reported?.Status is "notOnline" or "missingAction" or "failed" or "unknown" or "expired" or "stale"
            || _saved is not null && !IsOnline && !CanReceive;
        public string HostLabel => _saved is null ? "未绑定" : BoundDevice is { } d ? DeviceLabel(d) : "启动器离线";
        private bool BoundHolder => _savedHolder && _saved != null;
        public bool CanStart => !owner._isChuanSan && BoundHolder && !IsDirty && _reported is { Status: not ("online" or "unbound" or "dispatching" or "closing") };
        public bool CanStartInBulk => CanStart && _reported?.Status is not ("started" or "unknown" or "waitingIdle" or "stopping" or "closeQueued");
        public bool CanStop => !owner._isChuanSan && SupportsManagement && BoundHolder && !IsDirty && !owner.StopModeChanged && _reported?.Status is
            "online" or "queued" or "dispatching" or "started" or "notOnline" or "unknown" or "failed" or "closeSent";
        public bool CanCancelStart => !owner._isChuanSan && SupportsManagement && BoundHolder && _reported?.Status is "queued" or "dispatching" or "started";
        public bool CanCancelStop => !owner._isChuanSan && SupportsManagement && BoundHolder && _reported?.Status is "waitingIdle" or "stopping" or "closeQueued" or "closing";
        public bool CanManage(string operation) => operation switch
        {
            "start" => CanStartInBulk,
            "stop" => CanStop,
            "cancelStart" => CanCancelStart,
            "cancelStop" => CanCancelStop,
            _ => false
        };

        public void RefreshStopMode()
        {
            OnPropertyChanged(nameof(StopDescription));
            OnPropertyChanged(nameof(CanStop));
        }
        public string StartLabel => _reported?.Status switch
        {
            "online" => "已上线",
            "dispatching" => "派发中",
            "started" or "unknown" or "notOnline" => "重新启动",
            "queued" when CanReceive => "立即启动",
            "queued" => "优先启动",
            "failed" or "expired" or "missingAction" => "重试",
            _ when _saved is not null && !CanReceive => "排队启动",
            _ => "启动"
        };
        public string StartDescription => $"{Title} · {StartLabel}" + (_reported?.Status switch
        {
            "started" or "unknown" => "。程序可能已运行，点击会重新发起。",
            "queued" when !CanReceive => "。等待启动器恢复接令后优先执行。",
            "queued" => "。跳过本机的启动间隔。",
            _ => ""
        });
        public HolderLaunchBinding? DraftBinding => HasDevice && !NeedsAction ? new(Uid, _deviceId, _actionId) : null;

        public Choice? SelectedDevice
        {
            get => _deviceChoices.FirstOrDefault(choice => choice.Id == _deviceId);
            set
            {
                if (_updatingChoices || value is null || value.Id == _deviceId) return;
                _deviceId = value.Id;
                _actionId = _saved is { } saved && saved.DeviceId == _deviceId ? saved.ActionId : "";
                RefreshChoices();
                RefreshStatus(DateTimeOffset.UtcNow);
                OnPropertyChanged(nameof(CanStop));
                owner.UpdateControls();
            }
        }

        public Choice? SelectedAction
        {
            get => _actionChoices.FirstOrDefault(choice => choice.Id == _actionId);
            set
            {
                if (_updatingChoices || value is null || value.Id == _actionId) return;
                _actionId = value.Id;
                OnPropertyChanged(nameof(SelectedAction));
                OnPropertyChanged(nameof(CanStart));
                RefreshStatus(DateTimeOffset.UtcNow);
                OnPropertyChanged(nameof(CanStop));
                owner.UpdateControls();
            }
        }

        public void ApplySnapshot(HolderLaunchRow reported, string title, HolderLaunchBinding? saved,
            IReadOnlyList<HolderLaunchDevice> devices, bool isHolder, bool confirmedSave, DateTimeOffset now)
        {
            if (!BindingChanged || confirmedSave)
            {
                _deviceId = saved?.DeviceId ?? "";
                _actionId = saved?.ActionId ?? "";
            }
            if (_isHolder == _savedHolder || confirmedSave) SetProperty(ref _isHolder, isHolder, nameof(IsHolder));
            _savedHolder = isHolder;
            _saved = saved;
            _reported = reported;
            _devices = devices;
            SetProperty(ref _title, string.IsNullOrWhiteSpace(title) ? Uid : title, nameof(Title));
            OnPropertyChanged(nameof(SupportsManagement));
            OnPropertyChanged(nameof(IsSelectable));
            OnPropertyChanged(nameof(SelectDescription));
            OnPropertyChanged(nameof(CanCancelStart));
            OnPropertyChanged(nameof(CanCancelStop));
            RefreshStopMode();
            OnPropertyChanged(nameof(HostLabel));
            OnPropertyChanged(nameof(IsOnline));
            OnPropertyChanged(nameof(NeedsAttention));
            OnPropertyChanged(nameof(StartLabel));
            OnPropertyChanged(nameof(StartDescription));
            RefreshChoices();
            RefreshStatus(now);
        }

        private void RefreshChoices()
        {
            var devices = _devices.Select(d => new Choice(d.Id, DeviceLabel(d))).Prepend(new Choice("", "不绑定")).ToList();
            if (HasDevice && !devices.Any(choice => choice.Id == _deviceId))
                devices.Add(new Choice(_deviceId, $"已绑定设备 {ShortId(_deviceId)} · 离线"));

            var catalog = _devices.FirstOrDefault(d => d.Id == _deviceId)?.Actions
                .Where(action => string.IsNullOrEmpty(action.Uid) || action.Uid == Uid).ToList() ?? [];
            var actions = catalog.Select(a => new Choice(a.Id,
                ChoiceName(a.Name, a.Id, catalog.Count(choice => choice.Name == a.Name) > 1)))
                .Prepend(new Choice("", catalog.Count == 0 && HasDevice ? "暂未收到动作" : "请选择动作")).ToList();
            // A device may be offline or may not have reported its catalog since a server restart.
            if (_actionId.Length > 0 && !actions.Any(choice => choice.Id == _actionId))
                actions.Add(new Choice(_actionId, $"已绑定动作 {ShortId(_actionId)} · 暂不可用"));

            _updatingChoices = true;
            try
            {
                if (!_deviceChoices.SequenceEqual(devices)) SetProperty(ref _deviceChoices, devices, nameof(DeviceChoices));
                if (!_actionChoices.SequenceEqual(actions)) SetProperty(ref _actionChoices, actions, nameof(ActionChoices));
                OnPropertyChanged(nameof(SelectedDevice));
                OnPropertyChanged(nameof(SelectedAction));
                OnPropertyChanged(nameof(HasDevice));
                OnPropertyChanged(nameof(CanStart));
            }
            finally { _updatingChoices = false; }
        }

        private string DeviceLabel(HolderLaunchDevice device)
        {
            var name = ChoiceName(device.Name, device.Id, _devices.Count(d => d.Name == device.Name) > 1);
            var state = !device.Online ? "离线" : device.Paused ? "已暂停" : "在线";
            return $"{name} · {state}";
        }

        private static string ChoiceName(string name, string id, bool duplicate) => duplicate ? $"{name}（{ShortId(id)}）" : name;
        private static string ShortId(string id) => id[..Math.Min(id.Length, 8)];

        public void RefreshStatus(DateTimeOffset now)
        {
            var status = !string.IsNullOrWhiteSpace(_reported?.Detail) ? _reported.Detail : _reported?.Status switch
            {
                _ when !IsHolder => "登记成员",
                "online" when IsSelectable && owner._savedSettings?.AutoReady == true && _reported.Ready => "小号已上线并报名",
                "online" => "小号已上线",
                "unbound" => "未绑定启动动作",
                "offline" when BoundDevice?.Paused == true => "启动器已暂停接令",
                "offline" => "小号离线，等待启动",
                "deviceOffline" => "启动器离线",
                "queued" when BoundDevice?.Paused == true => "已排队，等待启动器恢复接令",
                "queued" when !CanReceive => "已排队，等待启动器重新连接",
                "queued" when _reported?.EarliestStart is { } earliest && earliest > now
                    => $"已排队 · 最早 {Math.Ceiling((earliest - now).TotalSeconds):0} 秒后可启动",
                "queued" => "已排队，等待宿主领取",
                "dispatching" => "已派发，等待启动器回执",
                "started" => "宿主已启动程序，等待小号上线",
                "notOnline" => "宿主已启动程序，小号仍未上线",
                "missingAction" => "启动器找不到所选动作",
                "failed" => "操作失败，请检查设备和动作设置",
                "expired" => "请求已过期",
                "unknown" => "回执超时，结果未知",
                "waitingIdle" => "等待任务空闲后下线",
                "stopping" => "正在下线，等待助手回执",
                "closeQueued" => "关闭请求已排队",
                "closing" => "正在关闭，等待启动器回执",
                "closeSent" => "已发送关闭请求，结果待确认",
                "closed" => "已确认关闭",
                "stopped" => "已下线",
                "cancelled" => "请求已取消",
                "stale" => "原请求已失效",
                _ => "小号状态未知"
            };
            if (IsHolder != _savedHolder) status += " · 名单未保存";
            else if (IsDirty) status += " · 绑定未保存";
            SetProperty(ref _statusText, status, nameof(StatusText));
        }
    }
}
