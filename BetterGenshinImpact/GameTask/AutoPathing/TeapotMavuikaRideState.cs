using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum TeapotMavuikaIcon { Unknown, Boardable, Riding, SkillReady, Cooldown }
internal enum MavuikaBoardInput { Wait, Stop, Sent }
internal enum MavuikaBoardOutcome { Confirmed, DistanceInsufficient, Unconfirmed }
internal readonly record struct MavuikaBoardResult(int Presses, MavuikaBoardOutcome Outcome, bool BoardPressSent);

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

    internal static TeapotMavuikaIcon Classify(bool motorcycleTemplate, int icon) =>
        motorcycleTemplate || icon == 3 ? TeapotMavuikaIcon.Riding : icon switch
        {
            1 => TeapotMavuikaIcon.SkillReady,
            2 => TeapotMavuikaIcon.Boardable,
            _ => TeapotMavuikaIcon.Unknown
        };

    internal static bool CanStart(TeapotMavuikaIcon icon) => icon is TeapotMavuikaIcon.SkillReady or TeapotMavuikaIcon.Boardable;

    // 战技开启和上车分别最多发送一次 E。上车 E 发出后，只观察，不再补按。
    // CD、短暂失识和旧测距等待新证据；到达真正的接近距离或取消则停止新输入。
    internal static async Task<MavuikaBoardResult> RunBoardSequenceAsync(Func<Task<TeapotMavuikaIcon>> observe,
        Func<int, TeapotMavuikaIcon, MavuikaBoardInput> tryBoard, Func<int, Task> delay, Func<long> clock)
    {
        long deadline = clock() + 3000;
        long lastPress = 0;
        int presses = 0, stableFrames = 0;
        bool skillPressed = false, boardPressed = false;
        TeapotMavuikaIcon previous = TeapotMavuikaIcon.Unknown;
        while (clock() <= deadline)
        {
            var icon = await observe();
            long now = clock();
            if (icon == TeapotMavuikaIcon.Riding) return new(presses, MavuikaBoardOutcome.Confirmed, boardPressed);
            if (now >= deadline) break;
            if (!CanStart(icon)) stableFrames = 0;
            else stableFrames = icon == previous ? stableFrames + 1 : 1;
            previous = icon;

            bool canPress = !boardPressed && stableFrames >= 2 && CanStart(icon) &&
                (presses == 0 || skillPressed && icon == TeapotMavuikaIcon.Boardable && now - lastPress >= 200);
            if (canPress)
            {
                var result = tryBoard(presses + 1, icon);
                if (result == MavuikaBoardInput.Stop) return new(presses, MavuikaBoardOutcome.DistanceInsufficient, boardPressed);
                if (result == MavuikaBoardInput.Sent)
                {
                    presses++;
                    skillPressed |= icon == TeapotMavuikaIcon.SkillReady;
                    boardPressed = icon == TeapotMavuikaIcon.Boardable;
                    lastPress = clock();
                    // 上车动画/CD 不得被固定的第一阶段截止时间截断。
                    if (boardPressed) deadline = lastPress + BoardConfirmationMs;
                    stableFrames = 0;
                    await delay(boardPressed ? 300 : 200);
                    continue;
                }
            }
            await delay(50);
        }
        return new(presses, MavuikaBoardOutcome.Unconfirmed, boardPressed);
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
