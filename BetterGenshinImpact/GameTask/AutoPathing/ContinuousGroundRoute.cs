using System;
using System.Collections.Generic;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>只描述当前点之后可连续移动的路程，不改变执行顺序、到达判定或真实测距。</summary>
internal static class ContinuousGroundRoute
{
    internal enum Boundary { End, Turn, Movement, Action, Precision, Fight, Wait, Sync }
    internal readonly record struct Span(double Ahead, int Points, Boundary End, double Turn);

    internal static bool IsFight(Waypoint point) => point.Action == ActionEnum.Fight.Code &&
        (point.Type == WaypointType.Path.Code || point.Type == WaypointType.Target.Code) &&
        TeapotRelayDecisions.GroundTravel(point.MoveMode) && !Protected(point);

    private static bool Protected(Waypoint point) => point.PickupTargetCount != null || !string.IsNullOrEmpty(point.SyncPointId);

    // 允许驶向动作点，不代表允许越过它。动作仍在原节点执行，混合脚本优先保留交互保护。
    internal static bool CanEnter(Waypoint? point) => point != null && !Protected(point) &&
        (ContinuousTravelDecisions.PlainPath(point) || TeapotRelayDecisions.GroundTravel(point.MoveMode) &&
            (IsFight(point) || PathExecutor.IsTargetPoint(point, continuous: true) || point.Type == WaypointType.Path.Code &&
                (point.Action == ActionEnum.CombatScript.Code || TeapotTravelStopDecisions.RequiresFineFooting(point))));

    internal static bool PreciseAction(WaypointForTrack point) =>
        ContinuousTravelDecisions.GroundMove(point.MoveMode) && !TeapotTravelStopDecisions.IsExplicitAirAction(point) &&
        (PathExecutor.IsTargetPoint(point, continuous: true) || point.Action == ActionEnum.CombatScript.Code &&
            point.CombatScript != null && !TeapotTravelStopDecisions.IsCombatApproachScript(point) &&
            TeapotTravelStopDecisions.HasPrecisionInput(point.CombatScript));

    internal static Boundary? StopAt(Waypoint point)
    {
        if (Protected(point)) return Boundary.Sync;
        if (IsFight(point)) return Boundary.Fight;
        if (PathExecutor.IsTargetPoint(point, continuous: true)) return Boundary.Precision;
        if (ContinuousTravelDecisions.PlainPath(point)) return null;
        if (TeapotTravelStopDecisions.IsWaitOnly(point)) return Boundary.Wait;
        if (TeapotTravelStopDecisions.IsOrdinaryApproach(point)) return Boundary.Action;
        return Boundary.Precision;
    }

    // 只放宽已到达战斗范围的判定，不用它提前结束技能；只允许相邻有效采样越过范围。
    internal const double FightRadius = 10;
    internal static bool ReachedFight(Waypoint point, Waypoint? previous, Point2f position, Point2f? lastFresh,
        bool fresh, bool safe) => fresh && safe && IsFight(point) &&
        ContinuousTravelDecisions.Reached(point, previous, position, lastFresh, FightRadius);

    internal static bool SameSpace(WaypointForTrack a, WaypointForTrack b) =>
        a.MapName == b.MapName && a.MapMatchMethod == b.MapMatchMethod;

    // 按路点计算一次。重合点不累加里程，也不能掩盖前一个有效方向；方位点不计入路程。
    internal static Span LookAhead(IReadOnlyList<WaypointForTrack> points, int index, string? role, Func<int, bool> hasSync)
    {
        var current = points[index];
        WaypointForTrack? previous = null;
        for (int i = index - 1; i >= 0; i--)
        {
            var prior = points[i];
            if (!SameSpace(current, prior) || prior.Type == WaypointType.ActionOnly.Code) break;
            if (prior.Type == WaypointType.Orientation.Code || prior.X == current.X && prior.Y == current.Y) continue;
            previous = prior;
            break;
        }
        double ahead = 0, firstTurn = 0;
        int count = 0;
        Span Finish(Boundary end) => new(ahead, count, end, firstTurn);
        while (true)
        {
            if (hasSync(index)) return Finish(Boundary.Sync);
            if (StopAt(current) is { } stop) return Finish(stop);
            if (++index >= points.Count) return Finish(Boundary.End);
            var next = points[index];
            if (!SameSpace(current, next) || hasSync(index) || Protected(next)) return Finish(Boundary.Sync);
            if (ContinuousTravelDecisions.PlainOrientation(next))
            {
                var direction = next;
                if (++index >= points.Count) return Finish(Boundary.Movement);
                next = points[index];
                if (!SameSpace(current, next) || hasSync(index) || Protected(next) ||
                    !ContinuousTravelDecisions.OrientationCompatible(new Point2f((float)current.X, (float)current.Y), direction, next))
                    return Finish(Boundary.Movement);
            }
            if (!CanEnter(next)) return Finish(Boundary.Movement);
            if (next.MoveMode == MoveModeEnum.Walk.Code && !ContinuousTravelDecisions.WalkBetweenTravelPoints(
                    current, next, index + 1 < points.Count && !hasSync(index + 1) && SameSpace(current, points[index + 1])
                        ? points[index + 1] : null, role)) return Finish(Boundary.Movement);
            double length = Navigation.GetDistance(current, new Point2f((float)next.X, (float)next.Y));
            if (!double.IsFinite(length)) return Finish(Boundary.Movement);
            if (length > 0.01)
            {
                double turn = ContinuousTravelDecisions.TurnAngle(previous, current, next);
                if (count == 0) firstTurn = turn;
                if (ContinuousTravelDecisions.TurnTooSharp(turn, role)) return Finish(Boundary.Turn);
                previous = current;
                ahead += length;
            }
            current = next;
            count++;
        }
    }
}
