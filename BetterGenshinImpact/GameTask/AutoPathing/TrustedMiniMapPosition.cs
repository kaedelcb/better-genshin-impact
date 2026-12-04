using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 一次联机路线/回点的独立定位上下文。搜索种子不等于实测坐标；只有新帧通过校验才推进锚点。
/// </summary>
internal sealed class TrustedMiniMapPosition
{
    // 沿用普通寻路的连续位移判定范围；战斗回点另有自己的固定战斗点范围。
    private const double RouteRecoveryRange = 200;
    private const double ConfirmationRange = 10;
    private readonly string _mapName;
    private readonly string _matchMethod;
    private readonly Point2f _seed;
    private readonly double? _returnRadius;
    private readonly bool _allowDistantInitial;
    private bool _hasAccepted;
    private long? _lastFrameIdentity;
    private Point2f _anchor;
    private Point2f _pendingLocal;
    private Point2f _pendingGlobal;

    internal TrustedMiniMapPosition(WaypointForTrack waypoint, Point2f seed, double? returnRadius = null, bool allowDistantInitial = false)
        : this(waypoint.MapName, waypoint.MapMatchMethod, seed, returnRadius, allowDistantInitial) { }

    internal TrustedMiniMapPosition(string mapName, string matchMethod, Point2f seed, double? returnRadius = null, bool allowDistantInitial = false)
    {
        _mapName = mapName;
        _matchMethod = matchMethod;
        _seed = seed;
        _anchor = seed;
        _returnRadius = returnRadius;
        _allowDistantInitial = allowDistantInitial;
    }

    internal static TrustedMiniMapPosition ForReturn(WaypointForTrack waypoint, double radius)
        => new(waypoint, new Point2f((float)waypoint.X, (float)waypoint.Y), radius);

    internal bool Matches(WaypointForTrack waypoint) =>
        _mapName == waypoint.MapName && _matchMethod == waypoint.MapMatchMethod;

    internal bool MatchesReturnPoint(WaypointForTrack waypoint) => Matches(waypoint) &&
        _seed == new Point2f((float)waypoint.X, (float)waypoint.Y);

    internal Point2f Anchor => _anchor;

    internal Point2f Read(ImageRegion frame, Action? stopOnLoss = null, bool allowGlobal = true,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var position = Sample(Bv.IsInMainUi(frame), NavigationInstance.GlobalMatchJumpGuardThreshold,
            (anchor, accept) => Navigation.GetTrustedPosition(frame, _mapName, _matchMethod, anchor, accept, stopOnLoss, allowGlobal, token),
            frame.CaptureFrameIdentity);
        token.ThrowIfCancellationRequested();
        if (position == default) stopOnLoss?.Invoke();
        return position;
    }

    // 只用于尚未开始移动的回点测距。恢复中不碰移动键或操作界面。
    internal async Task<Point2f> ReadWithRetryAsync(Func<ImageRegion> capture, int retryCount,
        int budgetMs, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var frame = capture();
            var position = Read(frame, token: token);
            token.ThrowIfCancellationRequested();
            if (position != default) return position;
            if (attempt >= retryCount || elapsed.ElapsedMilliseconds >= budgetMs) return default;
            await Task.Delay(100, token);
            if (elapsed.ElapsedMilliseconds >= budgetMs) return default;
        }
    }

    // 将同帧局部/全图候选与下一帧确认分开：同一截图两次匹配不算两次独立确认。
    internal Point2f Sample(bool screenReady, double jumpThreshold,
        Func<Point2f, Func<Point2f, bool>, Point2f> match, long? frameIdentity = null)
    {
        if (!screenReady || !IsValid(_anchor))
        {
            _pendingLocal = _pendingGlobal = default;
            return default;
        }
        // WGC 可以多次返回同一原始帧；绝不能把它算作第二次确认。
        if (frameIdentity.HasValue && frameIdentity == _lastFrameIdentity) return default;
        _lastFrameIdentity = frameIdentity;

        Point2f nextLocal = default, nextGlobal = default;
        var radius = _returnRadius is double r && double.IsFinite(r) && r >= 0 ? r : (double?)null;
        var recoveryRange = radius.HasValue ? Math.Max(RouteRecoveryRange, 2 * radius.Value) : RouteRecoveryRange;
        bool Accept(Point2f candidate)
        {
            if (!IsValid(candidate) || (radius.HasValue && candidate.DistanceTo(_seed) > radius.Value)) return false;
            var jump = candidate.DistanceTo(_anchor);
            bool distantInitial = !_hasAccepted && _allowDistantInitial && !radius.HasValue;
            if (jump > recoveryRange && !distantInitial) return false;
            if (jump <= recoveryRange && (!(jumpThreshold > 0) || jump <= jumpThreshold)) return true;
            if ((IsValid(_pendingLocal) && candidate.DistanceTo(_pendingLocal) <= ConfirmationRange) ||
                (IsValid(_pendingGlobal) && candidate.DistanceTo(_pendingGlobal) <= ConfirmationRange)) return true;
            if (nextLocal == default) nextLocal = candidate;
            else if (nextLocal.DistanceTo(candidate) > ConfirmationRange) nextGlobal = candidate;
            return false;
        }

        var result = match(_anchor, Accept);
        if (result != default)
        {
            _anchor = result;
            _hasAccepted = true;
            _pendingLocal = _pendingGlobal = default;
        }
        else
        {
            _pendingLocal = nextLocal;
            _pendingGlobal = nextGlobal;
        }
        return result;
    }

    internal static bool IsValid(Point2f position) =>
        float.IsFinite(position.X) && float.IsFinite(position.Y) && position.X > 0 && position.Y > 0;
}
