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

    internal enum FlightCue { Unknown, Motorcycle, Gliding, Missing, Mounted }

    // 已确认上车且当前仍有下车箭头时，地面起跳不依赖飞行中的白点。收尾仍须完整飞行证据。
    internal static bool CanTakeOff(FlightCue cue) => cue is FlightCue.Motorcycle or FlightCue.Mounted;

    // 通用飞行模板也会搜索第二个空格键位。只有摩托箭头和该键位同时出现，才允许主动收尾。
    internal static FlightCue ClassifyFlightCue(bool riding, bool spaceKey, byte blue, byte green, byte red)
    {
        if (riding && blue >= 250 && green >= 250 && red >= 250) return FlightCue.Motorcycle;
        if (spaceKey) return riding ? FlightCue.Unknown : FlightCue.Gliding;
        return riding ? FlightCue.Mounted : FlightCue.Missing;
    }

    internal enum FlightAction { Continue, HandOff, FinishJump }

    // 双跳后的提示尚在刷新，短距离分档也不能在起飞宽限期内交回普通空格。
    internal static int FlightControlDuration(int plannedMs, int firstCheckMs) => Math.Max(plannedMs, firstCheckMs);

    // 缺失提示不是普通滑翔证据。只有连续确认滑翔才提前交接，计时到期仍须新鲜摩托提示才能补跳。
    internal sealed class FlightMonitor(long? takeoffFrame)
    {
        private long? _lastFrame = takeoffFrame;
        private int _gliding;
        internal bool FlightConfirmed { get; private set; }
        internal FlightAction Observe(FlightCue cue, long? frame, bool expired)
        {
            if (frame.HasValue && frame == _lastFrame) return expired ? FlightAction.HandOff : FlightAction.Continue;
            _lastFrame = frame;
            if (cue == FlightCue.Motorcycle) FlightConfirmed = true;
            if (expired) return cue == FlightCue.Motorcycle ? FlightAction.FinishJump : FlightAction.HandOff;
            _gliding = cue == FlightCue.Gliding ? _gliding + 1 : 0;
            return _gliding >= 3 ? FlightAction.HandOff : FlightAction.Continue;
        }
    }

    // 两次按下间隔仍为 150ms，给游戏留出至少一帧的按下和松开时间。取消时也要释放已按下的键。
    internal const int TakeoffHoldMs = 70;
    internal const int TakeoffIntervalMs = 150;
    internal static async Task RunRouteTakeoffAsync(Action<int> down, Action up, Func<int, CancellationToken, Task> delay, CancellationToken ct)
    {
        for (int i = 0; i < 2; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i != 0) await delay(TakeoffIntervalMs - TakeoffHoldMs, ct);
            ct.ThrowIfCancellationRequested();
            try
            {
                down(i + 1);
                await delay(TakeoffHoldMs, ct);
            }
            finally { up(); }
        }
        ct.ThrowIfCancellationRequested();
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
