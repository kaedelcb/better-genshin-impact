using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum TeapotMavuikaIcon { Unknown, Boardable, Riding, SkillReady, Cooldown }
internal enum MavuikaBoardOutcome { Confirmed, DistanceInsufficient, Unconfirmed }
internal readonly record struct MavuikaBoardResult(int Presses, MavuikaBoardOutcome Outcome, bool SkillPressSent);

// 仅用于接力选人，不能授权按 E。切人会清理骑行状态，但不应抹掉刚看到的上车图标。
internal sealed class TeapotMavuikaBoardAccess
{
    private DateTime _boardableAt;
    private DateTime _checkedCast;
    private DateTime _ridingAt;
    internal void Observe(TeapotMavuikaIcon icon, DateTime now)
    {
        _boardableAt = icon == TeapotMavuikaIcon.Boardable ? now : default;
        if (icon != TeapotMavuikaIcon.Riding) _ridingAt = default;
    }

    // 实际骑行后切走，允许一次新的核实。不能把骑行箭头当成可上车图标。
    internal void RememberRide(DateTime observedAt) => _ridingAt = observedAt;

    internal void ConsumeForSwitch(DateTime lastSkillTime)
    {
        _boardableAt = _ridingAt = default;
        _checkedCast = lastSkillTime;
    }

    internal TravelAvailability Background(TravelAvailability skill, DateTime now, DateTime lastSkillTime)
    {
        // 只保留短时选人线索，不把战技持续时间当作必然可上车的窗口。
        if (_boardableAt != default && _boardableAt >= lastSkillTime && now >= _boardableAt &&
            now - _boardableAt <= TimeSpan.FromMilliseconds(TeapotMavuikaRideState.BoardConfirmationMs))
            return TravelAvailability.Reboard;
        if (_ridingAt != default && _ridingAt >= lastSkillTime && now >= _ridingAt &&
            now - _ridingAt <= TimeSpan.FromMilliseconds(TeapotMavuikaRideState.BoardConfirmationMs))
            return TravelAvailability.CheckBoard;
        // 估算到期但没有可信读数时仍是 Unknown，只给一次切回看图机会，不把估算归零当成就绪。
        if (skill is TravelAvailability.Cooling or TravelAvailability.Unknown && lastSkillTime != default && lastSkillTime <= now && lastSkillTime > _checkedCast)
            return TravelAvailability.CheckBoard;
        return skill;
    }
}

/// <summary>玛薇卡摩托证据：失识不等于下车，只有稳定的上车/续技能图标或实际 CD 才结束接力保护。</summary>
internal sealed class TeapotMavuikaRideState
{
    internal const long ConfirmationMs = 500;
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

    // 切人动画和刚下车时可能短暂匹配下车箭头。只有本轮按过 E 或已确认骑行才直接采信。
    private long? _arrowSince;
    private long _lastIconTick = long.MinValue;
    private int _arrowFrames;
    internal bool PendingArrow => _arrowSince.HasValue && !Active;
    private long _lastDismount = long.MinValue;
    internal void MarkDismount(long tick) => _lastDismount = tick;
    internal const int DismountAnimationMs = 1200;
    internal bool DismountSettling(long tick) => _lastDismount != long.MinValue && tick - _lastDismount < DismountAnimationMs;

    internal TeapotMavuikaIcon FilterTravelIcon(TeapotMavuikaIcon icon, long tick)
    {
        if (tick < _lastIconTick) return TeapotMavuikaIcon.Unknown;
        if (icon != TeapotMavuikaIcon.Riding || Active || AwaitingBoardConfirmation(tick))
        {
            _arrowSince = null;
            _lastIconTick = tick;
            return icon;
        }
        if (!_arrowSince.HasValue || tick - _lastIconTick > TeapotTravelDistance.MaxAgeMs)
        {
            _arrowSince = tick;
            _arrowFrames = 1;
        }
        else if (tick > _lastIconTick) _arrowFrames++;
        _lastIconTick = tick;
        return _arrowFrames >= 3 && tick - _arrowSince.Value >= ConfirmationMs
            ? TeapotMavuikaIcon.Riding : TeapotMavuikaIcon.Unknown;
    }

    internal bool Active { get; private set; }
    private bool _climbDropSent;

    // 跨点共用同一轮骑乘记录，短暂失识或重复确认不恢复 X 额度。
    internal bool ClimbDropSent => _climbDropSent;
    internal bool CanDropFromClimb => _rideSeen && !_climbDropSent;
    private bool _rideSeen;
    internal bool TryDropFromClimb(bool flightConfirmed)
    {
        if (_climbDropSent || !_rideSeen && !flightConfirmed) return false;
        _climbDropSent = true;
        return true;
    }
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

    // 战技倒计时只限制再次施放。刚按过 E 时仍须等待上下车过渡结束，不能凭残留图标补按。
    internal static bool NeedsSkillCooldownCheck(TeapotMavuikaIcon icon, bool awaitingConfirmation) =>
        awaitingConfirmation || icon is not (TeapotMavuikaIcon.Boardable or TeapotMavuikaIcon.Riding);

    internal static bool CanStart(TeapotMavuikaIcon icon) => icon is TeapotMavuikaIcon.SkillReady or TeapotMavuikaIcon.Boardable;

    internal const int BoardBurstMs = 850;
    internal const int BoardPressIntervalMs = 150;
    internal const int BoardStartupMs = 3000;
    internal const int FirstBoardReviewMs = 1600;

    // 固定时间按键组和观察阶段分离。组内不读图，不受瞬时图标变化影响；组后确认或补下一组。
    // 850ms 短于实际观察到的约1秒上/下车过渡CD；整体3秒有界，首次E被吃仍有足够补按机会。
    internal static async Task<MavuikaBoardResult> RunBoardSequenceAsync(TeapotMavuikaIcon initialIcon,
        Func<int, bool> tryPress, Func<Task<TeapotMavuikaIcon>> observe, Func<int, Task> delay, Func<long> clock)
    {
        if (initialIcon == TeapotMavuikaIcon.Riding) return new(0, MavuikaBoardOutcome.Confirmed, false);
        if (!CanStart(initialIcon)) return new(0, MavuikaBoardOutcome.Unconfirmed, false);
        int presses = 0;
        bool skillPressed = false;
        long start = clock();
        long deadline = start + BoardStartupMs;
        long retryAfter = start + FirstBoardReviewMs;
        var icon = initialIcon;
        while (true)
        {
            // 只有完整的固定窗口以及组后确认时间均仍有余量时才开始新组。
            if (CanStart(icon) && clock() + BoardBurstMs + 100 <= deadline)
            {
                long burstEnd = clock() + BoardBurstMs;
                skillPressed |= icon == TeapotMavuikaIcon.SkillReady;
                while (clock() < burstEnd)
                {
                    if (!tryPress(presses + 1)) return new(presses, MavuikaBoardOutcome.DistanceInsufficient, presses > 0 && skillPressed);
                    presses++;
                    await delay((int)Math.Max(1, Math.Min(BoardPressIntervalMs, burstEnd - clock())));
                }
                // 松键/游戏显示有延迟，固定窗口结束后先等新画面，不在边界立即重按。
                await delay(100);
            }
            // CD或失识期间只复核；连续两个独立的可开启/上车画面才允许新一整组。
            int readyFrames = 0;
            TeapotMavuikaIcon prior = TeapotMavuikaIcon.Unknown;
            do
            {
                icon = await observe();
                if (icon == TeapotMavuikaIcon.Riding) return new(presses, MavuikaBoardOutcome.Confirmed, presses > 0 && skillPressed);
                if (clock() >= deadline) return new(presses, MavuikaBoardOutcome.Unconfirmed, presses > 0 && skillPressed);
                readyFrames = CanStart(icon) ? icon == prior ? readyFrames + 1 : 1 : 0;
                prior = icon;
                // 首组结束时上车动画可能仍显示旧图标。等过已观测到的约 1.5 秒过渡，再决定是否补一组。
                if (readyFrames >= 2 && clock() >= retryAfter && clock() + BoardBurstMs + 100 <= deadline) break;
                await delay(100);
            } while (true);
        }
    }

    internal void Reset(bool keepDismount = false)
    {
        Active = _rideSeen = _climbDropSent = false;
        Volatile.Write(ref _boardProtectionUntil, long.MinValue);
        _lastFrame = _lastIconTick = long.MinValue;
        if (!keepDismount) _lastDismount = long.MinValue;
        _arrowSince = null;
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
            if (!Active) _climbDropSent = false;
            Active = _rideSeen = true;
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
