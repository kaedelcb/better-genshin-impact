using System;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 玛薇卡挑飞相关的纯判定/钳制逻辑。无副作用、无外部依赖，便于属性测试（PBT）。
/// </summary>
public static class MwkFlyJumpDecisions
{
    /// <summary>
    /// 将挑飞距离阈值钳制到合法范围：负数归 0，其余原样返回（无上限）。
    /// </summary>
    public static int Clamp(int distance) => distance < 0 ? 0 : distance;

    /// <summary>
    /// 判定是否应触发玛薇卡挑飞动作。
    /// threshold==0 时恒不触发（等效关闭挑飞，R1.4）；
    /// threshold>0 时需同时满足 distance>threshold 且当前非飞行状态（R1.5/R1.9）。
    /// </summary>
    /// <param name="threshold">挑飞触发距离阈值（已钳制的 >=0 值）</param>
    /// <param name="distance">当前与目标点的距离</param>
    /// <param name="isFlying">当前是否处于飞行状态（Bv.GetMotionStatus == MotionStatus.Fly）</param>
    public static bool ShouldTriggerMwkFlyJump(int threshold, double distance, bool isFlying)
    {
        if (threshold <= 0) return false;
        return distance > threshold && !isFlying;
    }

    // 原茶包计划飞行距离-时间表。与普通跳飞启动距离独立，沿用原分档。
    internal static int RouteFlightTime(double distance) => distance switch
    {
        > 220 => 5900,
        > 200 => 5000,
        > 180 => 4500,
        > 160 => 4000,
        > 140 => 3500,
        > 115 => 2400,
        > 100 => 2100,
        > 80 => 900,
        > 70 => 500,
        > 60 => 270,
        > 55 => 80,
        > 50 => 10,
        _ => 0
    };

    // 每次按键前由调用方重新检查最新距离和取消状态；保留原四次输入及等待间隔。
    internal static async Task RunJumpSequenceAsync(Func<int, bool> tryJump, Func<int, Task> delay)
    {
        int[] intervals = [150, 100, 10, 150];
        for (int i = 0; i < intervals.Length; i++)
        {
            if (!tryJump(i + 1)) return;
            await delay(intervals[i]);
        }
    }
}
