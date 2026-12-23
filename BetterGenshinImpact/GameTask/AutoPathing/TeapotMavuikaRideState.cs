using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum TeapotMavuikaIcon { Unknown, Boardable, Riding, SkillReady, Cooldown }
internal enum MavuikaBoardOutcome { Confirmed, DistanceInsufficient, Unconfirmed }
internal readonly record struct MavuikaBoardResult(int Presses, MavuikaBoardOutcome Outcome, bool SkillPressSent);

/// <summary>玛薇卡摩托证据：失识不等于下车，只有稳定的上车/续技能图标或实际 CD 才结束接力保护。</summary>
internal sealed class TeapotMavuikaRideState
{
    private const long ConfirmationMs = 500;
    internal const int BoardConfirmationMs = 2000;
    private long _boardProtectionUntil = long.MinValue;
    private long _lastFrame = long.MinValue;
    private long _missingSince;
    private int _missingFrames;
    private long _boardableSince;
    private int _boardableFrames;
    private long _firstCooldownFrame;
    private long _lastCooldownFrame = long.MinValue;
    private int _cooldownFrames;

    internal bool Active { get; private set; }
    internal bool Missing => Active && _missingFrames > 0;
    internal bool CanProbeCooldown => Active && _missingFrames >= 3 && _lastFrame - _missingSince >= ConfirmationMs;

    // 跨路点保存实际发出的上车 E，后台动作取消不撤销已发生的动作保护。
    internal bool AwaitingBoardConfirmation(long tick) => tick < Volatile.Read(ref _boardProtectionUntil);
    internal void MarkBoardPressed(long tick) => Volatile.Write(ref _boardProtectionUntil, tick + BoardConfirmationMs);
    internal void ConfirmBoarded() => Volatile.Write(ref _boardProtectionUntil, long.MinValue);

    internal static TeapotMavuikaIcon Classify(bool dismountArrow, int icon, bool skillStar = false) =>
        dismountArrow ? TeapotMavuikaIcon.Riding : skillStar ? TeapotMavuikaIcon.SkillReady : icon switch
        {
            1 => TeapotMavuikaIcon.SkillReady,
            2 => TeapotMavuikaIcon.Boardable,
            _ => TeapotMavuikaIcon.Unknown
        };

    internal static bool CanStart(TeapotMavuikaIcon icon) => icon is TeapotMavuikaIcon.SkillReady or TeapotMavuikaIcon.Boardable;

    // 恢复原来整组 E 的固定节奏。首次发键前确认可用，序列中不再根据瞬时图标/启动距离中断。
    // 只有真实取消、路点失效等由调用方收回的动作取消可以截断；第3次E后等待实际下车箭头。
    internal static async Task<MavuikaBoardResult> RunBoardSequenceAsync(TeapotMavuikaIcon initialIcon,
        Func<int, bool> tryPress, Func<Task<TeapotMavuikaIcon>> observe, Func<int, Task> delay, Func<long> clock)
    {
        if (initialIcon == TeapotMavuikaIcon.Riding) return new(0, MavuikaBoardOutcome.Confirmed, false);
        if (!CanStart(initialIcon)) return new(0, MavuikaBoardOutcome.Unconfirmed, false);
        int presses = 0;
        int[] intervals = [200, 300, 100];
        for (int press = 1; press <= intervals.Length; press++)
        {
            if (!tryPress(press)) return new(presses, MavuikaBoardOutcome.DistanceInsufficient, presses > 0 && initialIcon == TeapotMavuikaIcon.SkillReady);
            presses++;
            await delay(intervals[press - 1]);
        }
        long deadline = clock() + BoardConfirmationMs;
        while (clock() <= deadline)
        {
            if (await observe() == TeapotMavuikaIcon.Riding)
                return new(presses, MavuikaBoardOutcome.Confirmed, initialIcon == TeapotMavuikaIcon.SkillReady);
            if (clock() >= deadline) break;
            await delay(50);
        }
        return new(presses, MavuikaBoardOutcome.Unconfirmed, initialIcon == TeapotMavuikaIcon.SkillReady);
    }

    internal void Reset()
    {
        Active = false;
        Volatile.Write(ref _boardProtectionUntil, long.MinValue);
        _lastFrame = long.MinValue;
        _missingFrames = _boardableFrames = 0;
        _cooldownFrames = 0;
        _lastCooldownFrame = long.MinValue;
    }

    internal bool Observe(TeapotMavuikaIcon icon, long frameTick)
    {
        if (frameTick <= _lastFrame) return Active;
        _lastFrame = frameTick;
        if (icon == TeapotMavuikaIcon.Riding)
        {
            ConfirmBoarded();
            Active = true;
            _missingFrames = _boardableFrames = 0;
            _cooldownFrames = 0;
            _lastCooldownFrame = long.MinValue;
        }
        else if (Active)
        {
            if (_missingFrames++ == 0) _missingSince = frameTick;
            if (CanStart(icon))
            {
                if (_boardableFrames++ == 0) _boardableSince = frameTick;
                if (_boardableFrames >= 3 && frameTick - _boardableSince >= ConfirmationMs) Active = false;
            }
            else _boardableFrames = 0;
        }
        return Active;
    }

    internal bool ConfirmCooldown(bool whiteBlocks, long frameTick)
    {
        if (!CanProbeCooldown || frameTick <= _lastCooldownFrame) return false;
        _lastCooldownFrame = frameTick;
        if (!whiteBlocks)
        {
            _cooldownFrames = 0;
            return false;
        }
        if (_cooldownFrames++ == 0) _firstCooldownFrame = frameTick;
        // 失识后仍需多张独立图上的 CD 白块持续存在；无需 OCR 数字也不因单帧误识提前换人。
        if (_cooldownFrames < 3 || frameTick - _firstCooldownFrame < ConfirmationMs) return false;
        Active = false;
        return true;
    }
}
