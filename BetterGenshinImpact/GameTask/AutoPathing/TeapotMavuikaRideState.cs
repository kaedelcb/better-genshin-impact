using System;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum TeapotMavuikaIcon { Unknown, Boardable, Riding }

/// <summary>玛薇卡摩托证据：失识不等于下车，只有稳定的上车/续技能图标或实际 CD 才结束接力保护。</summary>
internal sealed class TeapotMavuikaRideState
{
    private const long ConfirmationMs = 500;
    private long _lastFrame = long.MinValue;
    private long _missingSince;
    private int _missingFrames;
    private long _boardableSince;
    private int _boardableFrames;
    private DateTime _firstCooldownAt;
    private double _firstCooldown;

    internal bool Active { get; private set; }
    internal bool Missing => Active && _missingFrames > 0;
    internal bool CanProbeCooldown => Active && _missingFrames >= 3 && _lastFrame - _missingSince >= ConfirmationMs;

    internal static TeapotMavuikaIcon Classify(bool motorcycleTemplate, int icon) =>
        motorcycleTemplate || icon == 3 ? TeapotMavuikaIcon.Riding :
        icon is 1 or 2 ? TeapotMavuikaIcon.Boardable : TeapotMavuikaIcon.Unknown;

    // 每一次按 E 都要求新的上车证据和实时距离；一旦在车上或失识，立即结束补按。
    internal static async Task RunBoardSequenceAsync(Func<TeapotMavuikaIcon> observe, Func<int, bool> tryBoard, Func<int, Task> delay)
    {
        int[] intervals = [200, 300, 100];
        for (int press = 0; press < intervals.Length; press++)
        {
            if (observe() != TeapotMavuikaIcon.Boardable || !tryBoard(press + 1)) return;
            await delay(intervals[press]);
        }
    }

    internal void Reset()
    {
        Active = false;
        _lastFrame = long.MinValue;
        _missingFrames = _boardableFrames = 0;
        _firstCooldownAt = default;
    }

    internal bool Observe(TeapotMavuikaIcon icon, long frameTick)
    {
        if (frameTick <= _lastFrame) return Active;
        _lastFrame = frameTick;
        if (icon == TeapotMavuikaIcon.Riding)
        {
            Active = true;
            _missingFrames = _boardableFrames = 0;
            _firstCooldownAt = default;
        }
        else if (Active)
        {
            if (_missingFrames++ == 0) _missingSince = frameTick;
            if (icon == TeapotMavuikaIcon.Boardable)
            {
                if (_boardableFrames++ == 0) _boardableSince = frameTick;
                if (_boardableFrames >= 3 && frameTick - _boardableSince >= ConfirmationMs) Active = false;
            }
            else _boardableFrames = 0;
        }
        return Active;
    }

    internal bool ConfirmCooldown(TeapotMavuikaIcon icon, double? seconds, DateTime capturedAt)
    {
        if (!CanProbeCooldown || icon != TeapotMavuikaIcon.Unknown || seconds is not > 0 || !double.IsFinite(seconds.Value)) return false;
        // 两次独立、相容的实际 CD 读数才允许从失识晋升为结束；孤立数字可能是图标误识。
        if (_firstCooldownAt != default && capturedAt <= _firstCooldownAt) return false;
        if (_firstCooldownAt != default && seconds.Value <= _firstCooldown + 0.5 &&
            Math.Abs(seconds.Value - Math.Max(0, _firstCooldown - (capturedAt - _firstCooldownAt).TotalSeconds)) <= 1.5)
        {
            Active = false;
            return true;
        }
        _firstCooldownAt = capturedAt;
        _firstCooldown = seconds.Value;
        return false;
    }
}
