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
    internal sealed record Sample(double Distance, long FrameTick, bool Matched, double ClosingSpeed);
    private Sample? _latest;

    internal void Publish(double distance, long frameTick, bool matched)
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
        Volatile.Write(ref _latest, new Sample(distance, frameTick, matched, speed));
    }

    internal void Invalidate() => Volatile.Write(ref _latest, null);

    // 每帧用同一份定位规划启停。兼容直线只看原启动门槛，必须退出的路段预留启动、移动和确认的行程。
    internal readonly record struct GroundPlan(double ExitDistance, double StartDistance, double JumpDistance)
    {
        internal bool NeedsExit(double remaining) => ExitDistance > 0 && remaining <= ExitDistance;

        // 仅普通地面路段可缩短启动余量。其他边界保留完整保护。
        internal double? ReboardDistance { get; init; }
        internal double MavuikaMinimum(bool reboard) => reboard ? ReboardDistance ?? StartDistance : StartDistance;
        internal double MavuikaFirstPressMinimum(TeapotMavuikaIcon icon) =>
            TeapotMavuikaRideState.CanStart(icon) ? MavuikaMinimum(icon == TeapotMavuikaIcon.Boardable) : double.PositiveInfinity;

        internal double BoardReviewMinimum(double speed, bool reboard)
        {
            double minimum = MavuikaMinimum(reboard);
            if (!ReboardDistance.HasValue) return minimum;
            double exit = Math.Max(ExitDistance, 6 + speed);
            return Math.Max(minimum, exit + speed * TeapotMavuikaRideState.FirstBoardReviewMs / 1000d);
        }
    }

    internal GroundPlan PlanGround(string mode, string role, int startupDistance, bool mustExit)
    {
        if (!mustExit) return new(0, startupDistance, startupDistance);
        double speed = Volatile.Read(ref _latest)?.ClosingSpeed ?? 0;
        double minimum = TeapotRelayDecisions.ApproachDistance(mode, role);
        if (role is not ("玛薇卡" or TeapotRelayDecisions.Anastasya)) minimum = Math.Min(minimum, Math.Max(6, startupDistance));
        // 玛薇卡的首次退出可能要重试一次，冰神/希诺宁需要技能切换，瓦雷莎只需松键制动。
        double exitSeconds = role switch
        {
            "玛薇卡" => MavuikaExitSeconds,
            "瓦雷莎" => 0.4,
            _ => 0.7
        };
        double startSeconds = role switch
        {
            "玛薇卡" => 1.0,
            TeapotRelayDecisions.Anastasya => 1.0,
            "瓦雷莎" => 0.7,
            _ => 0.4
        };
        // 新上车/疾冲的速度可能显著高于步行，按实际赶路速度的下限预留，而不是拿起步时的慢速外推。
        speed = Math.Max(speed, role == "玛薇卡" ? 40 : 25);
        double exit = Math.Max(minimum, 6 + speed * exitSeconds);
        double start = Math.Max(startupDistance, exit + speed * startSeconds);
        return new(exit, start, Math.Max(start, exit + speed * 0.5));
    }

    internal GroundPlan PlanGround(string mode, Waypoint current, Waypoint? next, double? nextDistance,
        string role, int startupDistance, bool sharpTurn)
    {
        bool mustExit = !TeapotRelayDecisions.CanContinue(mode, current, next, nextDistance) || sharpTurn;
        // 普通途经点和战斗点可以边走边确认下车。只为首次刹车留距离，重试由停车状态机原地处理。
        // 精准靠近、脚本、采集和同步点仍需完整的退出余量，不能沿用普通路段的短制动。
        if (mustExit && role == "玛薇卡" && mode == "连续赶路" && current.Type == WaypointType.Path.Code &&
            string.IsNullOrEmpty(current.SyncPointId) && current.PickupTargetCount == null &&
            TeapotRelayDecisions.GroundTravel(current.MoveMode) &&
            (string.IsNullOrEmpty(current.Action) || current.Action == ActionEnum.Fight.Code))
        {
            bool fight = current.Action == ActionEnum.Fight.Code;
            double speed = Volatile.Read(ref _latest)?.ClosingSpeed ?? 0;
            double exit = Math.Max(fight ? 55 : 40, 6 + speed); // 一秒实际接近速度，最高 66
            double start = Math.Max(startupDistance, exit + (fight ? 25 : 20));
            // 已有战技只需切换到骑行，仍给上车动画预留行程，不缩短停车区。
            return new(exit, start, start) { ReboardDistance = Math.Max(startupDistance, exit + 15) };
        }
        return PlanGround(mode, role, startupDistance, mustExit);
    }

    // jump 路点不走地面规划。切人时会先松 W，只需为上车确认另留一段行程，已有摩托不受此门槛限制。
    internal static double StartupMinimum(string mode, string role, string? move, int configured) =>
        role == "玛薇卡" && move == MoveModeEnum.Jump.Code
            ? Math.Max(configured, TeapotRelayDecisions.ApproachDistance(mode, role) + 25)
            : configured;

    // 在选人前预留切换行程，避免选中不能切出的角色后才返回，漏掉同帧可用的接力角色。
    internal static double RelayStartMinimum(double start, bool ground, bool switching) =>
        ground && switching ? start + 25 : start;

    // 退出与启动距离独立；连续兼容路点不因进入固定半径而强制下车。
    internal static bool LegacyApproach(string mode, double distance, bool nextHasAction, string avatar, bool continuousApproach) =>
        mode == "精准靠近" && distance < (nextHasAction || avatar == "瓦雷莎" ? 30 : 25) ||
        mode == "连续赶路" && distance < 40 && continuousApproach;

    // 首按前按实际接近速度预留首组 E 和图标刷新时间。只在必须停车时加这一道检查，
    // 不把完整的 3 秒重试窗口当成每段都要走满的时间。
    internal bool CanStartGroundBoard(long now, GroundPlan plan, TeapotMavuikaIcon icon, out double minimum)
    {
        minimum = plan.MavuikaFirstPressMinimum(icon);
        if (!TryRead(now, minimum, out var sample, out _)) return false;
        minimum = plan.BoardReviewMinimum(sample!.ClosingSpeed, icon == TeapotMavuikaIcon.Boardable);
        return sample.Distance > minimum;
    }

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
