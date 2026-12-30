using System;
using System.Threading;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>一个移动路点的实时测距。主寻路发布整份不可变采样，后台动作只读，不重新定位或延长旧帧寿命。</summary>
internal sealed class TeapotTravelDistance
{
    // 茶包寻路正常每轮等待 100ms；超过三个等待周期的采样不再授权新的加速动作。
    internal const int MaxAgeMs = 300;
    private const double MaxClosingSpeed = 60;
    private const double MavuikaExitSeconds = 2.1;
    internal const double MaxExitDistance = 6 + MaxClosingSpeed * MavuikaExitSeconds;
    internal sealed record Sample(double Distance, long FrameTick, bool Matched, double ClosingSpeed,
        ContinuousGroundRoute.Span? GroundRoute = null, ContinuousGroundRoute.Span? MavuikaRoute = null);
    private Sample? _latest;

    internal void Publish(double distance, long frameTick, bool matched, ContinuousGroundRoute.Span? groundRoute = null,
        ContinuousGroundRoute.Span? mavuikaRoute = null)
    {
        var prior = Volatile.Read(ref _latest);
        double speed = 0;
        if (matched && prior is { Matched: true } && double.IsFinite(distance) && double.IsFinite(prior.Distance))
        {
            long elapsed = frameTick - prior.FrameTick;
            double progress = prior.Distance - distance;
            if (elapsed == 0) return; // 同一帧不更新速度或距离。
            if (elapsed is > 0 and <= MaxAgeMs && progress is >= 0 and <= 32)
                speed = Math.Min(MaxClosingSpeed, progress * 1000 / elapsed);
        }
        Volatile.Write(ref _latest, new Sample(distance, frameTick, matched, speed, groundRoute, mavuikaRoute));
    }

    // 冰神长 E 跨点时只读新路点发布的制动计划，不能用上个点的余程或启动距离决定补按。
    internal bool TryReadIceSprint(long now, out string reason)
    {
        if (!TryRead(now, -1, out var sample, out reason)) return false;
        if (sample!.GroundRoute is not { } route ||
            !PlanGround(route, TeapotRelayDecisions.Anastasya, 0, sample.ClosingSpeed).NeedsExit(sample.Distance)) return true;
        reason = "已进入制动区";
        return false;
    }

    internal void Invalidate() => Volatile.Write(ref _latest, null);

    internal readonly record struct GroundPlan(double ExitDistance, int StartDistance, bool Ordinary = false, bool DynamicJumpExit = false)
    {
        internal ContinuousGroundRoute.Span? Span { get; init; }
        internal double Ahead => Span?.Ahead ?? 0;
        internal double Remaining(double currentDistance) => currentDistance + Ahead;
        internal double LocalExitDistance => Math.Max(0, ExitDistance - Ahead);
        internal bool StartConflictsWithExit(double remaining) => Ordinary && NeedsExit(remaining);
        internal bool NeedsExit(double remaining, bool starting = false) =>
            ExitDistance > 0 && Remaining(remaining) <= ExitDistance &&
            (Span.HasValue || !starting || !Ordinary || remaining <= StartDistance);

        // 启动预算只用于新施放、接力及首次上车，不能据此取消已在进行的技能。
        internal double StartMinimum(string role, double closingSpeed)
        {
            if (!Span.HasValue) return StartDistance;
            double seconds = role switch
            {
                TeapotRelayDecisions.Anastasya => 2.25, // 600+400+150+150+800+150 ms
                "玛薇卡" => 0.85, // 首组上车
                "瓦雷莎" => 0.6,
                _ => 0.7
            };
            double speed = Math.Max(closingSpeed, role == "玛薇卡" ? 40 : 25);
            return Math.Max(StartDistance, ExitDistance + speed * (seconds + 0.25));
        }
    }

    internal bool TryStart(long now, GroundPlan plan, string role, out double remaining)
    {
        remaining = double.NaN;
        if (!TryRead(now, -1, out var sample, out _)) return false;
        if (plan.Span is { } route)
        {
            var updated = role == "玛薇卡" ? sample!.MavuikaRoute : sample!.GroundRoute;
            plan = PlanGround(updated ?? route, role, plan.StartDistance, sample.ClosingSpeed);
        }
        remaining = plan.Remaining(sample!.Distance);
        return remaining > plan.StartMinimum(role, sample.ClosingSpeed);
    }

    internal GroundPlan PlanGround(ContinuousGroundRoute.Span span, string role, int startupDistance, double? speed = null)
    {
        if (span.End == ContinuousGroundRoute.Boundary.Precision || span.End == ContinuousGroundRoute.Boundary.Sync)
            return PlanGround("连续赶路", role, startupDistance, true, speed) with { Span = span };
        double exit = span.End is ContinuousGroundRoute.Boundary.Fight or ContinuousGroundRoute.Boundary.Wait
            ? 0 : TeapotRelayDecisions.OrdinaryStopDistance;
        return new(exit, startupDistance, Ordinary: true, DynamicJumpExit: role == "玛薇卡" && exit > 0) { Span = span };
    }

    internal GroundPlan PlanGround(string mode, string role, int startupDistance, bool mustExit, double? closingSpeed = null)
    {
        if (!mustExit) return new(0, startupDistance);
        double speed = closingSpeed ?? Volatile.Read(ref _latest)?.ClosingSpeed ?? 0;
        double minimum = TeapotRelayDecisions.ApproachDistance(mode, role);
        if (role is not ("玛薇卡" or TeapotRelayDecisions.Anastasya)) minimum = Math.Min(minimum, Math.Max(6, startupDistance));
        double exitSeconds = role switch
        {
            "玛薇卡" => MavuikaExitSeconds,
            "瓦雷莎" => 0.4,
            _ => 0.7
        };
        speed = Math.Max(speed, role == "玛薇卡" ? 40 : 25);
        double exit = Math.Max(minimum, 6 + speed * exitSeconds);
        return new(exit, startupDistance);
    }

    internal GroundPlan PlanGround(string mode, Waypoint current, Waypoint? next, double? nextDistance,
        string role, int startupDistance, bool sharpTurn, bool bridge = false)
    {
        if (mode == "连续赶路" && TeapotRelayDecisions.GroundTravel(current.MoveMode) &&
            ContinuousGroundRoute.StopAt(current) is { } stop)
            return PlanGround(new(0, 0, stop, 0), role, startupDistance);
        bool mustExit = sharpTurn || !bridge && !TeapotRelayDecisions.CanContinue(mode, current, next, nextDistance);

        bool ordinary = mode == "连续赶路" && ContinuousTravelDecisions.GroundMove(current.MoveMode) &&
            TeapotTravelStopDecisions.IsOrdinaryApproach(current);
        if (!mustExit || !ordinary) return PlanGround(mode, role, startupDistance, mustExit);
        // 连续赶路普通段只按本点类型决定退出距离，不叠加角色速度、下车动画或切人余量。
        return new(TeapotRelayDecisions.OrdinaryExitDistance(current), startupDistance, Ordinary: true, DynamicJumpExit: role == "玛薇卡");
    }

    // 退出与启动距离独立；连续兼容路点不因进入固定半径而强制下车。
    internal static bool LegacyApproach(string mode, double distance, bool nextHasAction, string avatar, bool continuousApproach) =>
        mode == "精准靠近" && distance < (nextHasAction || avatar == "瓦雷莎" ? 30 : 25) ||
        mode == "连续赶路" && distance <= TeapotRelayDecisions.OrdinaryStopDistance && continuousApproach;

    // 上车前的授权不等于起跳时仍有足够行程。只在必须停车的地面段为完整跳飞留出余量，
    // 不重新套用上车门槛。起步慢速或单帧零位移不能低估骑行速度。
    internal bool CanStartGroundJump(long now, double exitDistance, out double remaining, bool dynamicExit = false)
    {
        bool fresh = TryRead(now, -1, out var sample, out _);
        remaining = sample?.Distance ?? double.NaN;
        if (!fresh) return false;
        double speed = Math.Max(40, sample!.ClosingSpeed);
        // 上车前的慢速不能代表跳飞后的停车区。普通急转点按骑行速度预留首组跳飞和一帧复核。
        if (dynamicExit) exitDistance = Math.Max(exitDistance, 6 + speed);
        return remaining > exitDistance + speed * (MwkFlyJumpDecisions.JumpDurationSeconds + (dynamicExit ? 0.2 : 0));
    }

    // 已经授权并发出第一跳，后续只检查真实停止/制动，不重新检查启动距离和临时旧帧。
    internal bool CanContinueStartedJump(long now, double approachDistance, bool movementEnded) =>
        !movementEnded && (!TryRead(now, -1, out var sample, out _) || sample!.Distance > Math.Max(6, approachDistance));

    internal bool TryRead(long now, double minimum, out Sample? sample, out string reason)
    {
        sample = Volatile.Read(ref _latest);
        if (sample == null || !sample.Matched || !double.IsFinite(sample.Distance) || sample.Distance < 0)
            reason = "无有效本帧定位";
        else if (now < sample.FrameTick || now - sample.FrameTick > MaxAgeMs)
            reason = "定位帧过期";
        else if (sample.Distance <= minimum)
            reason = "剩余距离不足";
        else
        {
            reason = string.Empty;
            return true;
        }
        return false;
    }
}
