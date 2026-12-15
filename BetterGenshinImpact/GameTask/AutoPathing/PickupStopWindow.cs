using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;

namespace BetterGenshinImpact.GameTask.AutoPathing;

// 一次采集包含施放技能和相邻的补捡等待。生命周期限定在同一段的一次执行内。
internal sealed class PickupStopWindow(MultiplayerCoordinator coordinator) : IDisposable
{
    private static readonly Regex KazuhaSkill = new(
        @"(?:^|;)\s*(?:枫原)?万叶\s+(?:[^;]*,\s*)?(?:(?:keydown|keypress)\(\s*e\s*\)|e\(\s*hold\s*\))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Tail = new(@"^\s*wait\(\s*\d+(?:\.\d+)?\s*\)\s*;?\s*$", RegexOptions.IgnoreCase);
    private PickupWaypointProgress? _progress;
    private string _point = "";
    private string _previous = "";
    private int _owner = -1;
    private int _last = -1;
    private long _actionEnd;
    private long _tailEnd;
    private string? _incompleteReason;
    private int _actions;

    private static bool IsScript(Waypoint point) => point.Type == WaypointType.Target.Code
        && point.Action == ActionEnum.CombatScript.Code;

    internal static bool IsCollection(Waypoint point) => IsScript(point) && KazuhaSkill.IsMatch(point.ActionParams ?? "");
    internal static bool IsTail(Waypoint? point) => point != null && IsScript(point) && Tail.IsMatch(point.ActionParams ?? "");

    internal void Approach(int index, Waypoint point, Waypoint? next, int route, int offset, string routeName,
        bool usePickupTargets, CancellationToken ct)
    {
        if (!IsCollection(point)) return;
        Dispose();
        _previous = coordinator.PreviousEmptyPickup;
        coordinator.PreviousEmptyPickup = "";
        _point = $"{route}:{routeName}:{offset + index + 1}";
        _owner = index;
        _last = IsTail(next) ? index + 1 : index;
        _actions = 0;
        _actionEnd = _tailEnd = 0;
        // 已标注拾取达标的节点保留原观察器的所有权，无法独立观察时不作空采判定。
        _incompleteReason = "拾取观察器已占用";
        if (usePickupTargets && (point.PickupTargetCount.HasValue || next?.PickupTargetCount != null)) return;
        _progress = PickupWaypointProgress.TryBegin(1, ct, counting: false);
        if (_progress != null) _incompleteReason = null;
    }

    internal bool Observing => _progress != null;

    internal void ObserveApproach(Waypoint target, OpenCvSharp.Point2f position)
    {
        if (_progress != null && PickupWaypointApproachWindow.IsWithinStartDistance(target, position, out _))
            _progress.BeginEmptyCheck();
    }

    internal void Arrive(int index, bool arrived)
    {
        if (_progress == null) return;
        if (!arrived) _incompleteReason ??= "未确认到达目标";
        if (index == _owner) _progress.BeginEmptyCheck();
    }

    internal void ActionStarting()
    {
        if (_actions == 0) _progress?.ConfirmCollectionBaseline();
    }

    internal void ActionFinished(bool success)
    {
        if (!success) _incompleteReason ??= "采集脚本执行失败";
        if (_actions++ == 0) _actionEnd = Stopwatch.GetTimestamp();
        else _tailEnd = Stopwatch.GetTimestamp();
    }

    // 补捡集合可能耗尽施放后的 4 秒，给迟到的获得提示保留独立的识别时间。
    internal static int RemainingWaitMs(double sinceActionMs, bool obtained, double? sinceTailMs = null)
    {
        if (obtained) return 0;
        var remaining = Math.Max(4000 - sinceActionMs, sinceTailMs is { } tail ? 2000 - tail : 0);
        return (int)Math.Ceiling(Math.Max(0, remaining));
    }

    internal async Task<bool> FinishAsync(int index, CancellationToken ct)
    {
        if (_owner < 0 || index != _last) return false;
        var progress = _progress;
        bool? result = null;
        var reason = _incompleteReason;
        if (_actions != _last - _owner + 1) reason ??= "采集动作未执行完整";
        if (progress != null && reason == null)
        {
            var remaining = RemainingWaitMs(Stopwatch.GetElapsedTime(_actionEnd).TotalMilliseconds, progress.Count > 0,
                _tailEnd == 0 ? null : Stopwatch.GetElapsedTime(_tailEnd).TotalMilliseconds);
            if (remaining > 0)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, progress.ReachedToken);
                try { await Task.Delay(remaining, wait.Token); }
                catch (OperationCanceledException) when (progress.ReachedToken.IsCancellationRequested) { }
            }
            ct.ThrowIfCancellationRequested();
            result = progress.AcquisitionResult(out reason);
        }
        Dispose();
        return await coordinator.ReportPickupAsync(_point, _previous, result, reason, ct);
    }

    public void Dispose()
    {
        _progress?.Dispose();
        _progress = null;
        _owner = _last = -1;
    }
}
