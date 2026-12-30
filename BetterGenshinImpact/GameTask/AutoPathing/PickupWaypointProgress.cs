using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using Mat = OpenCvSharp.Mat;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>一次到点动作的获得列表计数，帧由现有截图调度器提供。</summary>
internal sealed class PickupWaypointProgress : IDisposable
{
    private static readonly object Gate = new();
    private static PickupWaypointProgress? _active;

    private readonly PickupObtainedRowTracker _tracker = new();
    private readonly CancellationTokenSource _reached = new();
    private readonly int _target;
    private readonly CancellationToken _routeToken;
    private readonly ILogger? _logger;
    private readonly string? _pointLabel;
    private long _lastFrameTime;
    private long _lastDetectionLogTime;
    private bool _baselineLogged;
    private bool _baselineReady;
    private bool _monitoringEmpty;
    private string? _emptyCheckIssue;
    private bool _awaitingClearList;
    private bool _sawUncertainRow;
    private long _lastValidSample;
    private const int MaxSampleAgeMs = 350;

    // 观察用的达标令牌只用于结束额外等待，不传给移动或动作。
    internal void BeginEmptyCheck()
    {
        lock (Gate)
        {
            if (_monitoringEmpty) return;
            _monitoringEmpty = true;
            _sawUncertainRow = _tracker.HasPendingRows;
            if (!ActivateCounting() || !_baselineReady || !HasRecentSample() || _sawUncertainRow)
                _emptyCheckIssue = "靠近时获得列表未稳定";
        }
    }

    // 靠近、等队友期间已确认的获得始终保留。仅首次施放前允许用稳定空列表重建基线，
    // 施放后的断帧不能借补捡动作重新起算。
    internal void ConfirmCollectionBaseline()
    {
        lock (Gate)
        {
            if (!_monitoringEmpty || !_counting || _count > 0) return;
            if (!HasRecentSample())
                _emptyCheckIssue = "施放前缺少近期画面";
            else if (!_sawUncertainRow && _tracker.HasStableEmptyList)
                _emptyCheckIssue = null;
        }
    }

    private bool HasRecentSample() => _lastValidSample != 0
        && Stopwatch.GetElapsedTime(_lastValidSample).TotalMilliseconds <= MaxSampleAgeMs;

    internal bool? AcquisitionResult() => AcquisitionResult(out _);

    internal bool? AcquisitionResult(out string? reason)
    {
        lock (Gate)
        {
            reason = null;
            if (_count > 0) return true;
            reason = !_monitoringEmpty ? "未开始观察" : _emptyCheckIssue
                ?? (!HasRecentSample() ? "收尾时缺少近期画面" : _tracker.HasPendingRows || _awaitingClearList
                    ? "收尾时获得列表未稳定" : null);
            return reason == null ? false : null;
        }
    }
    private bool _departing;
    private long _departurePositionAt;
    private long _firstDeparturePositionAt;
    private bool _frameErrorReported;
    private bool _headerFallbackReported;
    private bool _missingHeaderReported;
    private int _count;
    private bool _counting;
    private long _countingStartedAt;
    private bool _disposed;
    private bool _targetCompleted;

    private PickupWaypointProgress(int target, CancellationToken routeToken, ILogger? logger, string? pointLabel, bool counting)
    {
        _target = target;
        _counting = counting;
        _routeToken = routeToken;
        _logger = logger;
        _pointLabel = pointLabel;
        ReachedToken = _reached.Token;
    }

    internal CancellationToken ReachedToken { get; }

    internal int Count => Volatile.Read(ref _count);

    internal bool IsDisposed => Volatile.Read(ref _disposed);

    internal bool TargetCompleted => Volatile.Read(ref _targetCompleted);

    internal void RecordReachedCompletion()
    {
        if (ReachedToken.IsCancellationRequested)
            Volatile.Write(ref _targetCompleted, true);
    }

    internal bool KazuhaSwitchIssued { get; private set; }

    internal bool CanPreSwitch => _counting && !_departing && !IsDisposed && !KazuhaSwitchIssued &&
        !_routeToken.IsCancellationRequested && !ReachedToken.IsCancellationRequested;

    internal bool TryPreSwitchKazuha(IInputChannel input, int activeIndex, int kazuhaIndex, int partySize)
    {
        if (activeIndex < 1 || activeIndex > partySize || kazuhaIndex < 1 || kazuhaIndex > partySize ||
            kazuhaIndex > 5 || activeIndex == kazuhaIndex || !CanPreSwitch)
            return false;

        // 仅由移动循环调用。角色键发出后立即返回，后续动作沿用原有出战确认。
        KazuhaSwitchIssued = true;
        input.SimulateAction(PathExecutor.SwitchMemberAction(kazuhaIndex));
        return true;
    }

    internal bool ActivateCounting()
    {
        lock (Gate)
        {
            if (_counting || _disposed || !ReferenceEquals(_active, this) || _routeToken.IsCancellationRequested)
                return false;

            _counting = true;
            _countingStartedAt = Stopwatch.GetTimestamp();
            return true;
        }
    }

    internal bool IsOwnCancellation(OperationCanceledException error, CancellationToken operationToken,
        CancellationToken routeToken)
        => !routeToken.IsCancellationRequested && ReachedToken.IsCancellationRequested
           && (error.CancellationToken == operationToken || error.CancellationToken == ReachedToken);

    internal async Task WaitForArrivalTailAsync(int milliseconds, CancellationToken routeToken,
        Func<int, CancellationToken, Task> delay)
    {
        routeToken.ThrowIfCancellationRequested();
        if (milliseconds <= 0)
            return;
        if (ReachedToken.IsCancellationRequested)
        {
            _logger?.LogDebug("【拾取达标】{Point} 已达标，跳过到点后 {Delay}ms 等待", _pointLabel, milliseconds);
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(routeToken, ReachedToken);
        // 仅尾等待使用节点取消；避免 TaskControl 将拾取达标当成整条任务的正常结束。
        using var operation = InputHub.BeginOperation(stop.Token);
        try
        {
            await delay(milliseconds, stop.Token);
            routeToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException error)
        {
            routeToken.ThrowIfCancellationRequested();
            if (!IsOwnCancellation(error, stop.Token, routeToken))
                throw;
            _logger?.LogDebug("【拾取达标】{Point} 达标，结束到点等待（原定 {Delay}ms）", _pointLabel, milliseconds);
        }
    }

    internal void LogPointCompleted(bool departing)
        => _logger?.LogInformation("【拾取达标】{Point} 计数 {Count}/{Target}：{Result}",
            _pointLabel, Count, _target, ReachedToken.IsCancellationRequested ? "达标，已完成动作收尾和松键"
                : departing ? "未达标，继续观察首个补捡路段" : "未达标，后续点照常执行");

    internal static PickupWaypointProgress? TryBegin(int target, CancellationToken routeToken = default,
        ILogger? logger = null, string? pointLabel = null, bool counting = true)
    {
        lock (Gate)
        {
            // 只有一个节点能使用当前游戏画面，避免把同一条提示算进两个节点。
            if (_active != null || target <= 0 || routeToken.IsCancellationRequested)
                return null;

            var progress = new PickupWaypointProgress(target, routeToken, logger, pointLabel, counting);
            Volatile.Write(ref _active, progress);
            return progress;
        }
    }

    internal static PickupWaypointProgress? Capture()
    {
        var active = Volatile.Read(ref _active);
        return active != null && !active._routeToken.IsCancellationRequested && !active.ReachedToken.IsCancellationRequested
            ? active : null;
    }

    internal bool BeginDeparture()
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_active, this) || _routeToken.IsCancellationRequested)
                return false;

            _departing = true;
            return true;
        }
    }

    internal bool ConfirmDeparturePosition()
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_active, this) || !_departing || _routeToken.IsCancellationRequested)
                return false;

            _departurePositionAt = Stopwatch.GetTimestamp();
            if (_firstDeparturePositionAt == 0)
                _firstDeparturePositionAt = _departurePositionAt;
            return true;
        }
    }

    private bool HasDeparturePosition() => _departurePositionAt != 0;

    internal (PickupRowObservation Observation, PickupObtainedRowDetectionStats Detection)? SampleRawFrame(Mat bitmap)
    {
        try
        {
            var observation = PickupObtainedRowDetector.Detect(bitmap, out var detection);
            return (observation, detection);
        }
        catch (Exception ex)
        {
            ReportFrameError(ex);
            return null;
        }
    }

    internal void AcceptSample(
        (PickupRowObservation Observation, PickupObtainedRowDetectionStats Detection)? sample,
        ImageRegion gameView, string? interruptionReason, long frameTime, double interval)
    {
        try
        {
            if (interruptionReason != null)
                Observe(PickupRowObservation.Interrupted, frameTime: frameTime, interruptionReason: interruptionReason);
            else if (sample is { } rawFrame)
                ObserveFrame(rawFrame.Observation, rawFrame.Detection, frameTime, interval, Bv.IsInMainUi(gameView));
        }
        catch (Exception ex)
        {
            ReportFrameError(ex);
        }
    }

    internal void ObserveFrame(PickupRowObservation observation, PickupObtainedRowDetectionStats detection,
        long frameTime, double interval, bool mainUiRecognized = true)
    {
        if (!ReferenceEquals(Capture(), this))
            return;

        try
        {
            // 截图或窗口长时间中断后先重新建立基线，期间出现的行不猜测归属。
            if (_lastFrameTime != 0 && Stopwatch.GetElapsedTime(_lastFrameTime, frameTime).TotalMilliseconds > Math.Max(300, interval * 3))
                Observe(PickupRowObservation.Interrupted, frameTime: frameTime, interruptionReason: "新截图间隔过长");
            _lastFrameTime = frameTime;
            Observe(observation, detection, frameTime, mainUiRecognized: mainUiRecognized);
        }
        catch (Exception ex)
        {
            ReportFrameError(ex);
        }
    }

    internal void ReportFrameError(Exception ex)
    {
        Observe(PickupRowObservation.Interrupted, interruptionReason: $"画面识别异常（{ex.GetType().Name}）");
        if (!_frameErrorReported)
        {
            _frameErrorReported = true;
            _logger?.LogWarning("【拾取达标】{Point} 获得列表检测异常，等待可用画面：{Reason}", _pointLabel, ex.Message);
        }
    }

    internal void Observe(PickupRowObservation observation, PickupObtainedRowDetectionStats detection = default,
        long frameTime = 0, bool mainUiRecognized = true, string? interruptionReason = null)
    {
        PickupRowUpdate update;
        bool establishedBaseline;
        bool counting;
        int count;
        lock (Gate)
        {
            if (!mainUiRecognized)
            {
                // 没识别出主界面时，仅允许空采观察等待恢复。新截图没有候选物品行，
                // 也必须等前后的可信画面共同确认空列表。
                observation = _monitoringEmpty && observation is { IsAvailable: true, Rows.Count: 0 }
                    ? default : PickupRowObservation.Interrupted;
                interruptionReason = "未识别游戏主界面且无法确认拾取区域为空";
            }

            if (!ReferenceEquals(_active, this) || _count >= _target || _routeToken.IsCancellationRequested
                || (_counting && frameTime != 0 && _countingStartedAt != 0 && frameTime < _countingStartedAt)
                || (_departing && !observation.InterruptsContinuity
                    && (!HasDeparturePosition() || (frameTime != 0 && frameTime < _firstDeparturePositionAt))))
                return;

            var sampleTime = frameTime == 0 ? Stopwatch.GetTimestamp() : frameTime;
            var available = observation.IsAvailable && !observation.InterruptsContinuity;
            if (_monitoringEmpty)
            {
                if (observation.InterruptsContinuity)
                    _emptyCheckIssue ??= interruptionReason ?? "采集画面中断";
                else if (_lastValidSample != 0 && Stopwatch.GetElapsedTime(_lastValidSample, sampleTime).TotalMilliseconds > MaxSampleAgeMs)
                    _emptyCheckIssue ??= !mainUiRecognized ? "游戏主界面持续未识别" : "获得列表连续不可用";
                if (!available)
                {
                    _sawUncertainRow |= _tracker.HasPendingRows;
                    if (!_awaitingClearList && !_tracker.HasStableEmptyList)
                        _emptyCheckIssue ??= "列表变化时画面不清晰";
                    _awaitingClearList = true;
                }
                else if (observation.Rows is { Count: > 0 } && (_emptyCheckIssue != null || _awaitingClearList))
                {
                    _sawUncertainRow = true;
                    _emptyCheckIssue ??= "画面恢复时有候选物品行";
                }
            }
            update = _tracker.Observe(observation);
            _baselineReady = update.BaselineReady;
            if (available) _lastValidSample = sampleTime;
            if (_tracker.HasStableEmptyList) _awaitingClearList = false;
            establishedBaseline = update.BaselineReady && !_baselineLogged;
            _baselineLogged |= establishedBaseline;
            if (_counting && update.AddedRows > 0)
            {
                _count += Math.Min(update.AddedRows, int.MaxValue - _count);
                if (_count >= _target)
                    _reached.Cancel();
            }
            count = _count;
            counting = _counting;
        }

        if (detection.RowComponents is { } rowComponents)
        {
            if (!_headerFallbackReported && detection.HeaderTop is { } top
                && detection.OriginalHeaderComponents < detection.HeaderThreshold)
            {
                _headerFallbackReported = true;
                _logger?.LogInformation("【拾取达标】{Point} 获得标题用 {Match} 找到（Y={Top}，原框 {Original} 块，命中框 {Header} 块，阈值 {Threshold}）",
                    _pointLabel, detection.HeaderMatch, top, detection.OriginalHeaderComponents,
                    detection.HeaderComponents, detection.HeaderThreshold);
            }
            else if (!_missingHeaderReported && detection.HeaderTop == null
                && Array.Exists(rowComponents, components => components >= detection.RowThreshold))
            {
                _missingHeaderReported = true;
                _logger?.LogInformation("【拾取达标】{Point} 检测到物品行候选，但获得标题未确认（原框 {Original} 块，最佳候选 {Header} 块，阈值 {Threshold}），暂不计数",
                    _pointLabel, detection.OriginalHeaderComponents, detection.HeaderComponents, detection.HeaderThreshold);
            }

            if (_logger?.IsEnabled(LogLevel.Debug) == true
                && (establishedBaseline || update.AddedRows > 0 || update.Cleared || _lastDetectionLogTime == 0
                    || Stopwatch.GetElapsedTime(_lastDetectionLogTime).TotalMilliseconds >= 500))
            {
                _lastDetectionLogTime = Stopwatch.GetTimestamp();
                _logger.LogDebug("【拾取达标】{Point} RGB 容错 R={RedMin}–{RedMax} G={GreenMin}–{GreenMax} B={BlueMin}–{BlueMax} 四连通块：标题原框 {Original}，命中或最佳候选 {Header}（至少 {HeaderThreshold}，方式 {Match}，标题框 Y={Top}），各行 [{RowComponents}]（至少 {RowThreshold}），有效行 {VisibleRows}",
                    _pointLabel, PickupObtainedRowDetector.TextRedMin, PickupObtainedRowDetector.TextRedMax,
                    PickupObtainedRowDetector.TextGreenMin, PickupObtainedRowDetector.TextGreenMax,
                    PickupObtainedRowDetector.TextBlueMin, PickupObtainedRowDetector.TextBlueMax,
                    detection.OriginalHeaderComponents, detection.HeaderComponents, detection.HeaderThreshold,
                    detection.HeaderMatch ?? "未命中", detection.HeaderTop, string.Join(", ", rowComponents),
                    detection.RowThreshold, observation.IsAvailable ? observation.Rows?.Count : null);
            }
        }

        if (establishedBaseline)
            _logger?.LogInformation("【拾取达标】{Point} 获得列表基线已就绪，已有 {Rows} 行不计，只计新增行",
                _pointLabel, observation.Rows?.Count ?? 0);
        if (update.Cleared)
            _logger?.LogInformation("【拾取达标】{Point} 获得列表已消失，本点累计保留 {Count}/{Target}",
                _pointLabel, count, _target);
        if (counting && update.AddedRows > 0)
            _logger?.LogInformation("【拾取达标】{Point} 获得列表新增 {Rows} 行，累计 {Count}/{Target}",
                _pointLabel, update.AddedRows, count, _target);
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            if (ReferenceEquals(_active, this))
                Volatile.Write(ref _active, null);
            _reached.Dispose();
        }
    }
}
