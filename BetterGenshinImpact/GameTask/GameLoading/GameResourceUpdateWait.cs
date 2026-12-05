using System;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.GameLoading;

internal enum GameResourceUpdateWaitStatus
{
    /// <summary>本轮尚未进入更新保护；不代表游戏已经就绪。</summary>
    NotUpdating,
    /// <summary>仍需保护，不能点击、恢复、重启或消耗普通等待预算。</summary>
    Waiting,
    /// <summary>连续两次肯定非更新帧；本帧不操作，调用方应重新等待并核对真实目标界面。</summary>
    Completed
}

internal sealed class GameResourceUpdateTimeoutException(string message) : TimeoutException(message)
{
}

/// <summary>每个等待入口单独创建，更新状态不跨任务或截图会话共享。</summary>
internal sealed class GameResourceUpdateWait(TimeProvider? timeProvider = null, ILogger? logger = null)
{
    internal static readonly TimeSpan HardLimit = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan NoProgressLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProgressWarningAfter = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ProgressLogInterval = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private TimeSpan _completedUpdateTime;
    private long? _startedAt;
    private int _nonUpdateFrames;
    private long? _lastNonUpdateFrameIdentity;
    private long? _progressAt;
    private long _lastProgressChangeAt;
    private long? _lastProgressLogAt;
    private bool _warnedNoProgress;
    private decimal? _knownPercent;
    private decimal? _knownDownloaded;
    private decimal? _knownTotal;
    private string? _failure;

    internal bool IsWaiting => _startedAt.HasValue;

    /// <summary>本次入口累计处于更新保护的时长，不包含两轮更新之间的普通等待。</summary>
    internal TimeSpan ElapsedUpdateTime => _completedUpdateTime + (_startedAt is { } start ? _clock.GetElapsedTime(start) : TimeSpan.Zero);

    /// <summary>本轮最近一次带可读进度的更新观察。短暂无进度读数时保留，仅用于状态显示。</summary>
    internal GameResourceUpdateObservation? LastProgress { get; private set; }

    /// <summary>
    /// 每次传入新的画面观察，无图或识别不明时传 Unknown。超时抛 GameResourceUpdateTimeoutException，
    /// 不允许降级到普通等待的恢复、重启分支。
    /// </summary>
    internal GameResourceUpdateWaitStatus Observe(GameResourceUpdateObservation observation, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_failure != null) throw new GameResourceUpdateTimeoutException(_failure);
        var now = _clock.GetTimestamp();
        if (!_startedAt.HasValue)
        {
            if (observation.State != GameResourceUpdateState.Updating) return GameResourceUpdateWaitStatus.NotUpdating;
            _startedAt = now;
            _lastProgressChangeAt = now;
            _lastProgressLogAt = null;
            _warnedNoProgress = false;
            LastProgress = null;
            logger?.LogInformation("检测到游戏资源更新，暂停常规登录或组队等待（最长60分钟，可随时停止）");
        }

        // 阶段变化、进度增长、短暂退出后再次下载或 OCR 不可读均不得刷新累计硬上限。
        var episodeElapsed = _clock.GetElapsedTime(_startedAt.Value, now);
        if (_completedUpdateTime + episodeElapsed >= HardLimit)
            Fail("等待游戏资源更新累计超过60分钟，已停止等待，未执行恢复或重启操作");

        if (observation.State == GameResourceUpdateState.NotUpdating)
        {
            ClearProgressWindow();
            // 缓存式截图后端如果仍返回同一原始帧，不能重复计为确认。
            if (!observation.FrameIdentity.HasValue || observation.FrameIdentity != _lastNonUpdateFrameIdentity)
            {
                _lastNonUpdateFrameIdentity = observation.FrameIdentity;
                if (++_nonUpdateFrames >= 2)
                {
                    _completedUpdateTime += episodeElapsed;
                    _startedAt = null;
                    _nonUpdateFrames = 0;
                    _lastNonUpdateFrameIdentity = null;
                    logger?.LogInformation("游戏资源更新画面已退出，重新等待游戏就绪");
                    return GameResourceUpdateWaitStatus.Completed;
                }
            }
            return GameResourceUpdateWaitStatus.Waiting;
        }

        _nonUpdateFrames = 0;
        _lastNonUpdateFrameIdentity = null;
        if (observation.State == GameResourceUpdateState.Updating)
            ObserveProgress(observation, now);
        else
            ClearProgressWindow(); // 未知不是退出更新的证据，也不是连续无进展的证据。
        if (!_warnedNoProgress && _clock.GetElapsedTime(_lastProgressChangeAt, now) >= ProgressWarningAfter)
        {
            _warnedNoProgress = true;
            logger?.LogWarning("游戏资源更新已3分钟未确认到可读进展，可能仍在处理或进度暂不可读，继续等待");
        }
        return GameResourceUpdateWaitStatus.Waiting;
    }

    private void ObserveProgress(GameResourceUpdateObservation observation, long now)
    {
        if (observation.ProgressPercent == null && observation.DownloadedBytes == null)
        {
            ClearProgressWindow();
            return;
        }
        LastProgress = observation;

        // 两种读数均可刷新进度窗口。总量变化、读数回退或指标无法比较时，
        // 可能进入了新的下载/处理阶段或 OCR 波动，需重新取得可比较的基线，而不是立即判定下载卡死。
        var totalChanged = _knownTotal.HasValue && observation.TotalBytes.HasValue && _knownTotal != observation.TotalBytes;
        int? percentChange = _knownPercent.HasValue && observation.ProgressPercent.HasValue
            ? observation.ProgressPercent.Value.CompareTo(_knownPercent.Value) : null;
        int? bytesChange = !totalChanged && _knownDownloaded.HasValue && observation.DownloadedBytes.HasValue
            ? observation.DownloadedBytes.Value.CompareTo(_knownDownloaded.Value) : null;
        var reset = !_progressAt.HasValue || totalChanged || (percentChange == null && bytesChange == null)
                    || percentChange is < 0 || bytesChange is < 0;
        if (reset) ClearProgressWindow();
        if (reset || percentChange is > 0 || bytesChange is > 0)
        {
            _progressAt = now;
            _lastProgressChangeAt = now;
            _warnedNoProgress = false;
        }

        // 单个指标暂时漏读时保留另一个指标的基线；两者均不可读时才丢弃可比较窗口。
        _knownPercent = observation.ProgressPercent ?? _knownPercent;
        _knownDownloaded = observation.DownloadedBytes ?? _knownDownloaded;
        _knownTotal = observation.TotalBytes ?? _knownTotal;
        if (_clock.GetElapsedTime(_progressAt!.Value, now) >= NoProgressLimit)
            Fail("游戏资源更新已连续10分钟无可读进展，已停止等待，未执行恢复或重启操作");
        LogProgress(observation, now);
    }

    private void LogProgress(GameResourceUpdateObservation observation, long now)
    {
        if (logger == null || (_lastProgressLogAt is { } previous && _clock.GetElapsedTime(previous, now) < ProgressLogInterval))
            return;
        _lastProgressLogAt = now;
        const decimal bytesPerMiB = 1024 * 1024;
        var percent = observation.ProgressPercent is { } p ? $"{p:0.##}%" : "百分比暂不可读";
        var transfer = observation.DownloadedBytes is { } d && observation.TotalBytes is { } t
            ? $"{d / bytesPerMiB:0.##} / {t / bytesPerMiB:0.##} MiB" : "容量暂不可读";
        logger.LogInformation("游戏资源更新进度：{Percent}，{Transfer}", percent, transfer);
    }

    private void ClearProgressWindow()
    {
        _progressAt = null;
        _knownPercent = null;
        _knownDownloaded = null;
        _knownTotal = null;
    }

    private void Fail(string message)
    {
        _failure = message;
        throw new GameResourceUpdateTimeoutException(message);
    }
}
