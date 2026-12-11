using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using Mistletoe.Shared;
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
    private bool? _savedAutomatic;
    private DateTimeOffset? _codeExpires;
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
        SettingsButton.Content = open ? "返回团购共享" : "启动设置";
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
        SetMessage(ReadStatus, "正在读取小号启动设置…");
        _ = ExchangeAsync("read");
    }

    private void StopPolling()
    {
        _pollTimer.Stop();
        _hasCurrentView = false;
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

    private async Task ExchangeAsync(string operation, bool foreground = false, HolderLaunchSettings? settings = null, string? uid = null)
    {
        var owner = Window.GetWindow(this);
        if (!IsLoaded || !IsVisible || owner is { WindowState: WindowState.Minimized } || _pendingFeedback is not null
            || (!foreground && _request is not null) || (operation != "read" && !_hasCurrentView)) return;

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
                "read" => "正在刷新启动状态…",
                "pair" => "正在生成配对码…",
                "save" => "正在保存启动设置…",
                "start" => "正在提交启动请求…",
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
            var reply = await _invoke(new HolderLaunchRoomRequest(_roomCode, operation, settings, uid), request.Token)
                .WaitAsync(request.Token);
            if (ReferenceEquals(_request, request)) ApplyReply(operation, reply);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_request, request))
                ReportUnavailable(request.IsCancellationRequested
                    ? "小号启动请求超时，结果待确认。请刷新。"
                    : "小号启动请求取消，结果待确认。请刷新。");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_request, request))
                ReportUnavailable($"小号启动请求未确认。{ex.GetBaseException().Message}");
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
            var message = reply.Message ?? "服务端拒绝了小号启动请求。";
            if (operation == "read") ReportUnavailable(message);
            else if (_pendingFeedback is { } target) SetMessage(target, message);
            return;
        }
        if (reply is not { Settings: { } settings, Devices: { } devices, Rows: { } rows })
        {
            ReportUnavailable("服务端返回的启动状态不完整。请刷新确认。");
            return;
        }

        var confirmedSave = operation == "save";
        if (confirmedSave && settings.Bindings.Count != 0) ShowSettings(false);
        if (confirmedSave || _savedAutomatic is null || AutomaticLaunch.IsChecked == _savedAutomatic)
            AutomaticLaunch.IsChecked = settings.Automatic;
        _savedAutomatic = settings.Automatic;
        var boundIds = settings.Bindings.Where(b => rows.Any(r => r.Uid == b.Uid)).Select(b => b.DeviceId).ToHashSet();
        var hosts = devices.Where(d => boundIds.Contains(d.Id)).ToArray();
        var ready = hosts.Count(d => d.Online && !d.Paused);
        var paused = hosts.Count(d => d.Online && d.Paused);
        var summary = settings.Automatic ? "自动启动已开启" : "自动启动已关闭";
        summary += boundIds.Count == 0 ? "  ·  尚未绑定启动器" : $"  ·  {ready}/{boundIds.Count} 台可接令";
        if (paused > 0) summary += $"  ·  {paused} 台已暂停";
        SetMessage(SummaryText, summary);

        var nextRows = new List<HolderEditor>(rows.Count);
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows)
        {
            if (!_editors.TryGetValue(row.Uid, out var editor))
                _editors[row.Uid] = editor = new HolderEditor(row.Uid, UpdateControls);
            editor.ApplySnapshot(row, _displayName(row.Uid), settings.Bindings.FirstOrDefault(b => b.Uid == row.Uid),
                devices, confirmedSave, now);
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
            "read" => "启动状态已刷新。",
            "save" => "小号启动设置已保存。",
            "start" => "已提交启动请求。请查看各小号的启动状态。",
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
            SetMessage(ReadStatus, "启动状态待刷新。");
            SetMessage(feedback, message);
        }
        else SetMessage(ReadStatus, message);
    }

    private void UpdateControls()
    {
        var connected = _connected();
        StartAllButton.Visibility = PairButton.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        LaunchHint.Text = connected ? "自动启动和「启动全部」同机间隔 1 分钟。单独启动可跳过间隔。"
            : "可直接修改启动设置。生成配对码和手动启动需要连接此房间。";
        var requestInProgress = _pendingFeedback is not null;
        var editable = _hasCurrentView && !requestInProgress;
        var dirtyBindings = _rows.Any(row => row.IsDirty);
        var dirty = dirtyBindings || _savedAutomatic is { } automatic && AutomaticLaunch.IsChecked != automatic;
        SettingsButton.IsEnabled = !requestInProgress;
        SaveButton.Visibility = SettingsVisibility == Visibility.Visible || dirty ? Visibility.Visible : Visibility.Collapsed;
        PairHint.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        AutomaticLaunch.IsEnabled = HolderRows.IsEnabled = editable;
        PairButton.IsEnabled = connected && editable;
        RefreshButton.IsEnabled = !requestInProgress;
        SaveButton.IsEnabled = editable && dirty;
        StartAllButton.IsEnabled = connected && editable && !dirtyBindings && _rows.Any(row => row.CanStartInBulk);
        DirtyStatus.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AutomaticClick(object sender, RoutedEventArgs e) => UpdateControls();
    private async void RefreshClick(object sender, RoutedEventArgs e) => await ExchangeAsync("read", foreground: true);
    private async void PairClick(object sender, RoutedEventArgs e) => await ExchangeAsync("pair", foreground: true);

    private async void StartAllClick(object sender, RoutedEventArgs e)
    {
        if (StartAllButton.IsEnabled) await ExchangeAsync("start", foreground: true);
    }

    private async void StartHolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: HolderEditor { CanStart: true } row })
            await ExchangeAsync("start", foreground: true, uid: row.Uid);
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (_rows.FirstOrDefault(row => row.NeedsAction) is { } incomplete)
        {
            SetMessage(ActionStatus, $"请为 {incomplete.Title} 选择启动动作，或将宿主设备设为「不绑定」。");
            return;
        }
        var bindings = _rows.Select(row => row.DraftBinding).OfType<HolderLaunchBinding>().ToArray();
        await ExchangeAsync("save", foreground: true,
            settings: new HolderLaunchSettings(AutomaticLaunch.IsChecked == true, bindings));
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

    private sealed class HolderEditor(string uid, Action edited) : ViewModelBase
    {
        private IReadOnlyList<HolderLaunchDevice> _devices = [];
        private IReadOnlyList<Choice> _deviceChoices = [], _actionChoices = [];
        private HolderLaunchBinding? _saved;
        private HolderLaunchRow? _reported;
        private string _title = uid, _deviceId = "", _actionId = "", _statusText = "";
        private bool _updatingChoices;

        public string Uid { get; } = uid;
        public string Title => _title;
        public string StatusText => _statusText;
        public IReadOnlyList<Choice> DeviceChoices => _deviceChoices;
        public IReadOnlyList<Choice> ActionChoices => _actionChoices;
        public bool HasDevice => _deviceId.Length > 0;
        public bool NeedsAction => HasDevice && _actionId.Length == 0;
        public bool IsDirty => _deviceId != (_saved?.DeviceId ?? "") || _actionId != (_saved?.ActionId ?? "");
        private HolderLaunchDevice? BoundDevice => _devices.FirstOrDefault(d => d.Id == _saved?.DeviceId);
        private bool CanReceive => BoundDevice is { Online: true, Paused: false };
        public bool IsOnline => _reported?.Status == "online";
        public bool NeedsAttention => _reported?.Status is "notOnline" or "missingAction" or "failed" or "unknown" or "expired"
            || _saved is not null && !IsOnline && !CanReceive;
        public string HostLabel => _saved is null ? "未绑定" : BoundDevice is { } d ? DeviceLabel(d) : "启动器离线";
        public bool CanStart => _saved is not null && !IsDirty && _reported is { Status: not ("online" or "unbound" or "dispatching") };
        public bool CanStartInBulk => CanStart && _reported?.Status is not ("started" or "unknown");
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
            "queued" => "。跳过本机的一分钟间隔。",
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
                edited();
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
                edited();
            }
        }

        public void ApplySnapshot(HolderLaunchRow reported, string title, HolderLaunchBinding? saved,
            IReadOnlyList<HolderLaunchDevice> devices, bool confirmedSave, DateTimeOffset now)
        {
            if (!IsDirty || confirmedSave)
            {
                _deviceId = saved?.DeviceId ?? "";
                _actionId = saved?.ActionId ?? "";
            }
            _saved = saved;
            _reported = reported;
            _devices = devices;
            SetProperty(ref _title, string.IsNullOrWhiteSpace(title) ? Uid : title, nameof(Title));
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

            var catalog = _devices.FirstOrDefault(d => d.Id == _deviceId)?.Actions ?? [];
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
            var status = _reported?.Status switch
            {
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
                "failed" => "启动失败",
                "expired" => "启动请求已过期",
                "unknown" => "回执超时，启动结果未知",
                _ => "启动状态未知"
            };
            SetProperty(ref _statusText, IsDirty ? $"{status} · 绑定未保存" : status, nameof(StatusText));
        }
    }
}
