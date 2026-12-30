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

    internal static bool IsWhitePoint(byte blue, byte green, byte red) => blue >= 250 && green >= 250 && red >= 250;

    // 通用飞行模板也会搜索第二个空格键位。只有摩托箭头和该键位同时出现，才允许主动收尾。
    internal static FlightCue ClassifyFlightCue(bool riding, bool spaceKey, byte blue, byte green, byte red)
    {
        if (riding && spaceKey && IsWhitePoint(blue, green, red)) return FlightCue.Motorcycle;
        if (spaceKey) return riding ? FlightCue.Unknown : FlightCue.Gliding;
        return riding ? FlightCue.Mounted : FlightCue.Missing;
    }

    internal enum FlightAction { Continue, HandOff, FinishJump }

    // 计时是摩托赶路的控制上限，不是到点证据。远处交回滑翔时不主动收翼。
    internal static bool CanFinishAtTimeout(double remaining) => double.IsFinite(remaining) && remaining >= 0 && remaining <= 40;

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

    // 按下和松开各留出采样时间，150ms 指两次按下的间隔。两跳之间不识图。
    private const int TakeoffHoldMs = 70;
    private const int TakeoffIntervalMs = 150;
    internal static async Task RunRouteTakeoffAsync(Action<int> down, Action<int> up,
        Func<int, CancellationToken, Task> delay, CancellationToken ct)
    {
        for (int press = 1; press <= 2; press++)
        {
            ct.ThrowIfCancellationRequested();
            if (press == 2) await delay(TakeoffIntervalMs - TakeoffHoldMs, ct);
            ct.ThrowIfCancellationRequested();
            down(press);
            try { await delay(TakeoffHoldMs, ct); }
            finally { up(press); }
        }
        ct.ThrowIfCancellationRequested();
    }

    // 只允许从已经见过的空中状态转为稳定地面后补救一次。骑乘、漏识和重复帧不算落地。
    internal sealed class LandingEvidence
    {
        private bool _airborne;
        private bool _used;
        private long _last = long.MinValue;
        private long? _groundSince;
        internal bool Observe(long tick, bool airborne, bool grounded)
        {
            if (_used || tick <= _last) return false;
            if (_last != long.MinValue && tick - _last > TeapotTravelDistance.MaxAgeMs) _groundSince = null;
            _last = tick;
            if (airborne) _airborne = true;
            if (!grounded || airborne || !_airborne)
            {
                _groundSince = null;
                return false;
            }
            _groundSince ??= tick;
            return _used = tick - _groundSince.Value >= 200;
        }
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
