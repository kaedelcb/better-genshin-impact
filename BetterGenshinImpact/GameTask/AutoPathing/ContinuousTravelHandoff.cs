using System;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>地面连续移动与技能资格分开。距离均为 Navigation 的地图图像坐标单位。</summary>
internal static class ContinuousTravelDecisions
{
    internal static bool GroundMove(string? move) => move == MoveModeEnum.Walk.Code || TeapotRelayDecisions.GroundTravel(move);
    internal static bool PlainPath(Waypoint? point) => point is not null && point.Type == WaypointType.Path.Code &&
        string.IsNullOrEmpty(point.Action) && point.PickupTargetCount == null && GroundMove(point.MoveMode);
    // 只跨普通移动点。stop_flying 是飞行终点动作，允许接入飞行，但不跨过落地动作。
    internal static bool CanBridgeMavuika(Waypoint current, Waypoint? next, bool flyEnabled) =>
        next != null && current.Type == WaypointType.Path.Code && next.Type == WaypointType.Path.Code &&
        current.PickupTargetCount == null && next.PickupTargetCount == null &&
        string.IsNullOrEmpty(current.SyncPointId) && string.IsNullOrEmpty(next.SyncPointId) &&
        string.IsNullOrEmpty(current.Action) &&
        (TeapotRelayDecisions.GroundTravel(current.MoveMode) &&
            (next.MoveMode == MoveModeEnum.Jump.Code && string.IsNullOrEmpty(next.Action) ||
             flyEnabled && next.MoveMode == MoveModeEnum.Fly.Code && (string.IsNullOrEmpty(next.Action) || next.Action == ActionEnum.StopFlying.Code)) ||
         current.MoveMode == MoveModeEnum.Jump.Code && TeapotRelayDecisions.GroundTravel(next.MoveMode) && string.IsNullOrEmpty(next.Action));

    internal static bool WalkBetweenTravelPoints(Waypoint? previous, Waypoint? walk, Waypoint? next, string? role) =>
        PlainPath(previous) && PlainPath(walk) && PlainPath(next) && walk!.MoveMode == MoveModeEnum.Walk.Code &&
        TeapotRelayDecisions.GroundTravel(previous!.MoveMode) && TeapotRelayDecisions.GroundTravel(next!.MoveMode) &&
        string.IsNullOrEmpty(previous.SyncPointId) && string.IsNullOrEmpty(walk.SyncPointId) && string.IsNullOrEmpty(next.SyncPointId) &&
        !TurnTooSharp(TurnAngle(previous, walk, next), role);

    internal static bool PlainOrientation(Waypoint? point) => point is not null && point.Type == WaypointType.Orientation.Code &&
        string.IsNullOrEmpty(point.Action) && point.PickupTargetCount == null && string.IsNullOrEmpty(point.SyncPointId);

    internal static bool CanCarry(string mode, Waypoint current, Waypoint? next, Waypoint? movementTarget,
        bool forwardDown, bool safeBoundary, bool turnTooSharp) =>
        mode == "连续赶路" && PlainPath(current) && string.IsNullOrEmpty(current.SyncPointId) && ContinuousGroundRoute.CanEnter(movementTarget) &&
        (ReferenceEquals(next, movementTarget) || PlainOrientation(next)) && forwardDown && safeBoundary && !turnTooSharp;

    // 候选半径覆盖所有角色的配置以及普通冲刺半径，避免在识别实际赶路角色前漏判。
    internal static double MaxArrivalRadius(PathingPartyConfig config) =>
        Math.Max(6, Math.Max(Math.Max(config.TeapotMavuikaArrivalDistance, config.TeapotVaresaArrivalDistance),
            Math.Max(config.TeapotXilonenArrivalDistance, config.TeapotAnastasyaArrivalDistance)));

    // 沿用交接采样的 500ms 新鲜范围，真实等待之后的旧截图不得继续享受技能半径。
    internal static bool FreshArrivalFrame(long frameTick, long now) => now >= frameTick && now - frameTick <= 500;

    // 提前到达不采用调度器的 Active 宽限/缓存：当前出战和本帧实际赶路图标都必须成立。
    internal static string? ConfirmedTravelRole(string? avatar, bool activeAvatar, bool travelVisibleNow, bool varesaConsumed = false) =>
        activeAvatar && travelVisibleNow && TeapotRelayDecisions.Supported(avatar) && (avatar != "瓦雷莎" || varesaConsumed)
            ? avatar : null;

    internal static double RoleRadius(PathingPartyConfig config, string? activeSkill, bool sprinting) =>
        config.GetTeapotArrivalDistance(activeSkill) ?? (sprinting ? 6 : 4);

    internal static double TurnAngle(Waypoint? previous, Waypoint current, Waypoint next) => previous == null ? 0 :
        Angle(current.X - previous.X, current.Y - previous.Y, next.X - current.X, next.Y - current.Y);

    internal static bool TurnTooSharp(double angle, string? activeSkill) => angle >= (activeSkill == "玛薇卡" ? 60 : 90);

    // 起点或重合节点没有可用的线路入射方向时，仍以连续真实位移补足转角判断。
    internal static double ActualTurnAngle(Waypoint? previous, Waypoint current, Waypoint next, Point2f position, Point2f? lastFresh)
    {
        double planned = TurnAngle(previous, current, next);
        double bx = next.X - current.X, by = next.Y - current.Y;
        if (lastFresh is { } from && TrustedMiniMapPosition.IsValid(from))
        {
            double dx = position.X - from.X, dy = position.Y - from.Y;
            double d2 = dx * dx + dy * dy;
            if (d2 >= 4 && d2 <= 32 * 32) return Math.Max(planned, Angle(dx, dy, bx, by));
        }
        // 已有入射路段时，小地图不足两单位的抖动不应把普通直行误认成掉头。
        if (previous != null && Distance(previous.X, previous.Y, current.X, current.Y) > 0.01) return planned;
        return Math.Max(planned, Angle(current.X - position.X, current.Y - position.Y, bx, by));
    }

    internal static double ArrivalRadius(PathingPartyConfig config, string? activeSkill, bool sprinting, Waypoint? previous, Waypoint current, Waypoint next,
        double? actualAngle = null)
    {
        double radius = RoleRadius(config, activeSkill, sprinting);
        double angle = actualAngle ?? TurnAngle(previous, current, next);
        if (angle >= 60) radius = Math.Min(radius, 4);
        else if (angle >= 45) radius = Math.Min(radius, 6);
        // 到点半径不吞掉密集路段或切过拐角。同坐标的纯途经点可正常接续，不将零长度当成有效路段。
        LimitSegment(Distance(current.X, current.Y, next.X, next.Y));
        if (previous != null) LimitSegment(Distance(previous.X, previous.Y, current.X, current.Y));
        return radius;

        void LimitSegment(double length)
        {
            if (length > 0.01) radius = Math.Min(radius, Math.Max(0.5, length * 0.4));
        }
    }

    internal static bool Reached(Waypoint current, Waypoint? previous, Point2f position, Point2f? lastFresh, double radius)
    {
        if (!TrustedMiniMapPosition.IsValid(position) || !double.IsFinite(radius) || radius <= 0) return false;
        if (Distance(position.X, position.Y, current.X, current.Y) <= radius) return true;
        if (lastFresh is not { } from || !TrustedMiniMapPosition.IsValid(from)) return false;
        double dx = position.X - from.X, dy = position.Y - from.Y;
        double length2 = dx * dx + dy * dy;
        // 只使用相邻实际采样经过的线段，不把定位跳变或大范围远离路线当成通过。
        if (length2 <= 0.001 || length2 > 32 * 32) return false;
        double tx = current.X - from.X, ty = current.Y - from.Y;
        double t = (tx * dx + ty * dy) / length2;
        if (t <= 0 || t >= 1 || Distance(from.X + t * dx, from.Y + t * dy, current.X, current.Y) > radius) return false;
        if (previous != null)
        {
            double ax = current.X - previous.X, ay = current.Y - previous.Y;
            if (ax * ax + ay * ay > 0.001 && (dx * ax + dy * ay <= 0 || tx * ax + ty * ay < 0 ||
                (position.X - current.X) * ax + (position.Y - current.Y) * ay < 0)) return false;
        }
        return true;
    }

    internal static bool OrientationCompatible(Point2f position, Waypoint orientation, Waypoint target)
    {
        double ax = orientation.X - position.X, ay = orientation.Y - position.Y;
        double bx = target.X - position.X, by = target.Y - position.Y;
        return ax * ax + ay * ay > 1 && bx * bx + by * by > 1 && Angle(ax, ay, bx, by) <= 15;
    }

    private static double Distance(double x, double y, double x2, double y2) => Math.Sqrt((x - x2) * (x - x2) + (y - y2) * (y - y2));
    private static double Angle(double ax, double ay, double bx, double by)
    {
        double length = Math.Sqrt((ax * ax + ay * ay) * (bx * bx + by * by));
        return length < 0.001 ? 0 : Math.Acos(Math.Clamp((ax * bx + ay * by) / length, -1, 1)) * 180 / Math.PI;
    }
}

// WGC 可重复返回同一原始帧。重复读取不刷新视觉状态的观察时间，无帧身份的后端仍用当前截图时间。
internal sealed class ContinuousArrivalFrameClock
{
    private long? _identity;
    private long _observedAt;

    internal long Observe(long? identity, long tick)
    {
        if (identity.HasValue && identity == _identity) return _observedAt;
        _identity = identity;
        return _observedAt = tick;
    }
}

/// <summary>由寻路主循环独占；只允许紧邻普通路点或兼容的无动作方位点接手 W。</summary>
internal sealed class ContinuousTravelHandoff
{
    private Waypoint? _next;
    internal VaresaHurryState? LegacyVaresa { get; private set; }
    internal PathExecutor.TeapotHurryOnState? StartupOwner { get; private set; }
    internal string? ActiveAvatar { get; private set; }
    internal Point2f? PreviousSample { get; private set; }
    internal Point2f? LatestSample { get; private set; }
    internal long SampleTick { get; private set; }
    internal bool Sprinting { get; private set; }
    internal bool Pending => _next != null;
    internal bool Matches(Waypoint waypoint) => ReferenceEquals(_next, waypoint);

    internal void Arm(Waypoint next, VaresaHurryState? legacy = null, PathExecutor.TeapotHurryOnState? startup = null, string? avatar = null,
        Point2f? previousSample = null, Point2f? latestSample = null, long sampleTick = 0, bool sprinting = false)
    {
        _next = next;
        LegacyVaresa = legacy;
        StartupOwner = startup;
        ActiveAvatar = avatar;
        PreviousSample = previousSample;
        LatestSample = latestSample;
        SampleTick = sampleTick;
        Sprinting = sprinting;
    }

    internal Point2f? PriorSample(long now) => now >= SampleTick && now - SampleTick <= 500 ? PreviousSample ?? LatestSample : null;

    internal bool Retarget(Waypoint expected, Waypoint next)
    {
        if (!Matches(expected)) return false;
        _next = next;
        return true;
    }

    internal bool TryClaim(Waypoint waypoint, out VaresaHurryState? legacy, out PathExecutor.TeapotHurryOnState? startup)
    {
        legacy = null;
        startup = null;
        if (!Matches(waypoint)) return false;
        legacy = LegacyVaresa;
        startup = StartupOwner;
        Clear();
        return true;
    }

    internal bool Clear()
    {
        bool wasPending = Pending;
        _next = null;
        LegacyVaresa = null;
        StartupOwner = null;
        ActiveAvatar = null;
        PreviousSample = LatestSample = null;
        SampleTick = 0;
        Sprinting = false;
        return wasPending;
    }
}
