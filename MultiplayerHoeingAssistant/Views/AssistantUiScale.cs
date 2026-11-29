using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Helpers;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public sealed class AssistantUiScale : ViewModelBase
{
    private const double WorkAreaRatio = 0.95;
    private readonly Window _window;
    private readonly FrameworkElement _content;
    private readonly AssistantUiScaleStore _store;
    private readonly Size _designMinimum;
    private Size _baseSize;
    private Size _lastSize;
    private Size _lastWorkArea = Size.Empty;
    private double _layoutScale = 1;
    private bool _customWindowSized;
    private bool _ready;
    private bool _refreshQueued;
    private string _summary;
    private string? _limitNotice;
    private string? _saveError;
    private AssistantUiScalePreference _preference;

    internal AssistantUiScale(Window window, FrameworkElement content, AssistantUiScaleStore store)
    {
        _window = window;
        _content = content;
        _store = store;
        _preference = store.Load();
        _summary = DescribeScale(Enabled, Percent, Percent).Summary;
        _designMinimum = new Size(window.MinWidth, window.MinHeight);
        _baseSize = new Size(window.Width, window.Height);
        _window.SourceInitialized += (_, _) =>
        {
            _lastSize = new Size(window.Width, window.Height);
            _ready = true;
            if (Enabled) Refresh();
        };
        _window.DpiChanged += (_, _) => QueueRefresh();
        _window.LocationChanged += (_, _) => QueueRefresh();
        _window.StateChanged += (_, _) => QueueRefresh();
        _window.Closed += (_, _) => _ready = false;
    }

    public bool Enabled
    {
        get => _preference.Enabled;
        set => Change(_preference with { Enabled = value });
    }

    public int Percent
    {
        get => _preference.Percent;
        set
        {
            if (AssistantUiScalePreference.Choices.Contains(value)) Change(_preference with { Percent = value });
        }
    }

    public IReadOnlyList<ScaleChoice> PercentChoices { get; } = AssistantUiScalePreference.Choices
        .Select(percent => new ScaleChoice(percent)).ToArray();

    public sealed record ScaleChoice(int Percent)
    {
        public override string ToString() => $"{Percent}%";
    }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public string? LimitNotice { get => _limitNotice; private set => SetProperty(ref _limitNotice, value); }
    public string? SaveError { get => _saveError; private set => SetProperty(ref _saveError, value); }

    private void Change(AssistantUiScalePreference preference)
    {
        if (_preference == preference) return;
        var previous = _preference;
        _preference = preference;
        try
        {
            _store.Save(preference);
            SaveError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveError = "缩放未能保存，仅本次有效。请检查本机配置目录的写入权限后重试。";
        }
        if (previous.Enabled != preference.Enabled) OnPropertyChanged(nameof(Enabled));
        if (previous.Percent != preference.Percent) OnPropertyChanged(nameof(Percent));
        Refresh();
    }

    private void QueueRefresh()
    {
        if (!_ready || _refreshQueued || (!Enabled && !_customWindowSized)) return;
        _refreshQueued = true;
        _ = _window.Dispatcher.InvokeAsync(() =>
        {
            _refreshQueued = false;
            Refresh();
        }, DispatcherPriority.Loaded);
    }

    // Windows 仍负责 WPF 的 DPI；此变换只补足（或抵消）主窗口内容的缩放差值。
    internal static double CalculateLayoutScale(int percent, double dpiScale, Size minimum, Size workArea)
        => Math.Min(percent / 100.0 / dpiScale,
            WorkAreaRatio * Math.Min(workArea.Width / minimum.Width, workArea.Height / minimum.Height));

    internal static (string Summary, string? LimitNotice) DescribeScale(bool enabled, int requested, double actual)
    {
        if (!enabled) return ("跟随 Windows", null);
        if (actual >= requested - 0.1) return ($"自定义 {requested}%", null);
        return ($"上限约 {actual:0.#}%", $"所选 {requested}% 超出当前屏幕可用空间，实际显示约 {actual:0.#}%。更高档位不会继续放大。");
    }

    private void Refresh()
    {
        if (!_ready || (!Enabled && !_customWindowSized)) return;
        if (DpiAwarenessController.GetLogicalWorkAreaRect(_window) is not { Width: > 0, Height: > 0 } work) return;
        var hwnd = new WindowInteropHelper(_window).Handle;
        var dpiScale = HwndSource.FromHwnd(hwnd)?.CompositionTarget?.TransformToDevice.M11
            ?? VisualTreeHelper.GetDpi(_window).DpiScaleX;
        var scale = Enabled ? CalculateLayoutScale(Percent, dpiScale, _designMinimum, work.Size) : 1;
        // 两个档位可能得到相同的布局比例；仍须先更新所选档位的提示，再跳过重复布局。
        var feedback = DescribeScale(Enabled, Percent, scale * dpiScale * 100);
        Summary = feedback.Summary;
        LimitNotice = feedback.LimitNotice;
        if (Enabled == _customWindowSized && work.Size == _lastWorkArea && Math.Abs(scale - _layoutScale) < 0.0001)
            return;

        // 保留用户调整过的窗口大小。如果上次只是被工作区压小，则不把它记成用户偏好。
        if (!double.IsNaN(_window.Width) && Math.Abs(_window.Width - _lastSize.Width) > 1)
            _baseSize.Width = _window.Width / _layoutScale;
        if (!double.IsNaN(_window.Height) && Math.Abs(_window.Height - _lastSize.Height) > 1)
            _baseSize.Height = _window.Height / _layoutScale;
        _layoutScale = scale;
        _lastWorkArea = work.Size;
        _customWindowSized = Enabled;
        _content.LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale, scale);

        var maxWidth = work.Width * WorkAreaRatio;
        var maxHeight = work.Height * WorkAreaRatio;
        _window.MinWidth = Math.Min(_designMinimum.Width * scale, maxWidth);
        _window.MinHeight = Math.Min(_designMinimum.Height * scale, maxHeight);
        var width = Math.Clamp(_baseSize.Width * scale, _window.MinWidth, maxWidth);
        var height = Math.Clamp(_baseSize.Height * scale, _window.MinHeight, maxHeight);
        _window.Width = width;
        _window.Height = height;
        _lastSize = new Size(_window.Width, _window.Height);
        if (_window.WindowState != WindowState.Normal) return;
        if (double.IsFinite(_window.Left)) _window.Left = Math.Clamp(_window.Left, work.Left, work.Right - width);
        if (double.IsFinite(_window.Top)) _window.Top = Math.Clamp(_window.Top, work.Top, work.Bottom - height);
    }
}
