using System;
using System.Threading;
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
    /// 地面跳飞也受“飞行赶路”开关控制。距离设为 0 时单独关闭跳飞。
    /// </summary>
    public static bool ShouldTriggerMwkFlyJump(bool flyEnabled, int threshold, double distance, bool isFlying) =>
        flyEnabled && threshold > 0 && distance > threshold && !isFlying;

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

    // 茶包原版（33dcf5b47）：普通滑翔先起跳，摩托飞行只看右下角白点，不依赖通用空格图标。
    internal static bool IsWhitePoint(byte blue, byte green, byte red) => blue == 255 && green == 255 && red == 255;

    internal static string DescentTime(string? original)
    {
        if (!int.TryParse(original, out int ms)) return "1000";
        double extra = ms switch
        {
            > 10000 => 0.07,
            > 8000 => 0.08,
            > 7000 => 0.10,
            > 6000 => 0.11,
            > 5000 => 0.12,
            > 4000 => 0.13,
            > 3000 => 0.14,
            > 2000 => 0.15,
            > 1000 => 0.18,
            _ => 0.2
        };
        return (ms + ms * extra).ToString();
    }

    // 0/10/80ms 档短于一次按键的画面刷新期，不在普通滑翔后追加接管和收尾。
    internal const int JumpSettlingMs = 150;
    internal static bool CanTakeOver(int plannedMs, double remaining) =>
        plannedMs >= JumpSettlingMs && RouteFlightTime(remaining) >= JumpSettlingMs;

    internal static async Task<bool> RunRouteFlightAsync(int plannedMs, int firstCheckMs, int intervalMs,
        Func<bool?> readWhitePoint, Func<bool> tryTakeoff, Action finish, Func<int, CancellationToken, Task> delay,
        Func<long> clock, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await delay(480, ct);
        ct.ThrowIfCancellationRequested();
        if (readWhitePoint() != true) return false;
        ct.ThrowIfCancellationRequested();
        if (!tryTakeoff()) return false;
        long started = clock();
        int nextCheck = firstCheckMs;
        bool missing = false;
        while (true)
        {
            long elapsed = clock() - started;
            if (elapsed >= plannedMs) break;
            int due = Math.Min(nextCheck, plannedMs);
            if (elapsed < due) await delay((int)(due - elapsed), ct);
            ct.ThrowIfCancellationRequested();
            if (clock() - started >= plannedMs && !missing) break;
            // 首次丢失只复核，连续丢失或到期仍未恢复时直接交回滑翔，不再按空格。
            var white = readWhitePoint();
            ct.ThrowIfCancellationRequested();
            if (white == false && missing) return true;
            if (white.HasValue) missing = !white.Value;
            nextCheck = (int)(clock() - started) + intervalMs;
        }
        ct.ThrowIfCancellationRequested();
        if (!missing) finish();
        return true;
    }

    private static readonly int[] JumpIntervals = [150, 100, 10, 150];
    internal static readonly double JumpDurationSeconds = System.Linq.Enumerable.Sum(JumpIntervals) / 1000d;

    // 每次按键前由调用方重新检查最新距离和取消状态；保留原四次输入及等待间隔。
    internal static async Task RunJumpSequenceAsync(Func<int, bool> tryJump, Func<int, Task> delay)
    {
        for (int i = 0; i < JumpIntervals.Length; i++)
        {
            if (!tryJump(i + 1)) return;
            await delay(JumpIntervals[i]);
        }
    }
}
