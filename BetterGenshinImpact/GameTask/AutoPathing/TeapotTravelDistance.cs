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

    internal readonly record struct GroundPlan(double ExitDistance, int StartDistance, bool Ordinary = false, bool DynamicJumpExit = false)
    {
        // 普通路段按配置启动，确认技能后恢复原停车距离。精细节点始终保留完整制动区。
        // 已在本帧必须退出的区间，不先切人/上车再撤销。只使用原停车区，不另加切人距离。
        internal bool StartConflictsWithExit(double remaining) => Ordinary && NeedsExit(remaining);
        internal bool NeedsExit(double remaining, bool starting = false) =>
            ExitDistance > 0 && remaining <= ExitDistance && (!starting || !Ordinary || remaining <= StartDistance);
    }

    internal GroundPlan PlanGround(string mode, string role, int startupDistance, bool mustExit)
    {
        if (!mustExit) return new(0, startupDistance);
        double speed = Volatile.Read(ref _latest)?.ClosingSpeed ?? 0;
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
        bool mustExit = sharpTurn || !bridge && !TeapotRelayDecisions.CanContinue(mode, current, next, nextDistance);

        bool ordinary = mode == "连续赶路" && current.Type == WaypointType.Path.Code &&
            string.IsNullOrEmpty(current.SyncPointId) && current.PickupTargetCount == null &&
            TeapotRelayDecisions.GroundTravel(current.MoveMode) &&
            (string.IsNullOrEmpty(current.Action) || current.Action == ActionEnum.Fight.Code || TeapotTravelStopDecisions.IsWaitOnly(current));
        if (!mustExit || !ordinary) return PlanGround(mode, role, startupDistance, mustExit);
        if (role != "玛薇卡") return PlanGround(mode, role, startupDistance, true) with { Ordinary = true };
        double speed = Volatile.Read(ref _latest)?.ClosingSpeed ?? 0;
        // 战斗点尽量在到达制动区前完成下车动画。只改变已经在骑行时的退出时机。
        double exit = current.Action == ActionEnum.Fight.Code
            ? Math.Max(55, TeapotTravelStopState.BrakeRadius + speed * TeapotMavuikaRideState.DismountAnimationMs / 1000d)
            : Math.Max(40, 6 + speed);
        return new(exit, startupDistance, Ordinary: true, DynamicJumpExit: true);
    }

    // 退出与启动距离独立；连续兼容路点不因进入固定半径而强制下车。
    internal static bool LegacyApproach(string mode, double distance, bool nextHasAction, string avatar, bool continuousApproach) =>
        mode == "精准靠近" && distance < (nextHasAction || avatar == "瓦雷莎" ? 30 : 25) ||
        mode == "连续赶路" && distance < 40 && continuousApproach;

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
