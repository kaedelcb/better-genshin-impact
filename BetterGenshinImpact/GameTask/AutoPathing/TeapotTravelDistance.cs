using System;
using System.Threading;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>一个移动路点的实时测距。主寻路发布整份不可变采样，后台动作只读，不重新定位或延长旧帧寿命。</summary>
internal sealed class TeapotTravelDistance
{
    // 茶包寻路正常每轮等待 100ms；超过三个等待周期的采样不再授权新的加速动作。
    internal const int MaxAgeMs = 300;
    internal sealed record Sample(double Distance, long FrameTick, bool Matched);
    private Sample? _latest;

    internal void Publish(double distance, long frameTick, bool matched) =>
        Volatile.Write(ref _latest, new Sample(distance, frameTick, matched));

    internal void Invalidate() => Volatile.Write(ref _latest, null);

    // 退出与启动距离独立；连续兼容路点不因进入固定半径而强制下车。
    internal static bool LegacyApproach(string mode, double distance, bool nextHasAction, string avatar, bool continuousApproach) =>
        mode == "精准靠近" && distance < (nextHasAction || avatar == "瓦雷莎" ? 30 : 25) ||
        mode == "连续赶路" && distance < 40 && continuousApproach;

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
