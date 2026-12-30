using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum TravelAvailability { Unknown, Ready, Active, Cooling, Unavailable, CheckingCooldown, ShortCooldown, TrySkill, Reboard, CheckBoard }

internal static class TeapotRelayDecisions
{
    internal const string Anastasya = "安娜丝塔夏";
    internal const int AnastasyaStartupSprintHoldMs = 800;
    internal const double DefaultAnastasyaSprintIntervalSeconds = 2;
    internal static double NormalizeAnastasyaSprintInterval(double seconds) =>
        !double.IsFinite(seconds) || seconds <= 0 ? 0 : Math.Max(0.2, seconds);

    // 间隔从最后一次实际发送的冲刺（启动长按松开）开始，不补发错过的周期。
    internal static bool IsAnastasyaSprintDue(long? lastSprintTick, long nowTick, double intervalSeconds) =>
        intervalSeconds > 0 && double.IsFinite(intervalSeconds) &&
        lastSprintTick is { } last && nowTick >= last && (nowTick - last) / 1000d >= intervalSeconds;

    internal static bool Supported(string? name) => name is "玛薇卡" or "瓦雷莎" or "希诺宁" or Anastasya;

    internal static string[] Resolve(string primary, string? secondary, IEnumerable<string> team)
    {
        if (string.IsNullOrEmpty(primary)) return [];
        var present = team.Where(Supported).Distinct().ToArray();
        var second = Supported(secondary) && present.Contains(secondary) ? secondary : null;
        var first = primary == "自动" ? present.LastOrDefault(name => name != second) :
            present.Contains(primary) ? primary : null;
        return new[] { first, second }.OfType<string>().Distinct().ToArray();
    }

    // 自动模式先保留全部在队候选，实际启动时才按距离缩减为一个主角色及指定接力。
    internal static string[] ResolvePool(string primary, string? secondary, IEnumerable<string> team) =>
        primary == "自动" ? team.Where(Supported).Distinct().ToArray() : Resolve(primary, secondary, team);

    internal static string[] StartupCandidates(string primary, string? secondary,
        IEnumerable<string> candidates, double distance, Func<string, int> startupDistance, Func<string, bool> canStart,
        Func<string, double>? routeDistance = null)
    {
        var eligible = candidates.Where(name => (routeDistance?.Invoke(name) ?? distance) > startupDistance(name) && canStart(name)).ToArray();
        // 保持原自动角色顺序：从满足距离及路段条件的候选中选一个主角色，接力仍仅为指定角色。
        return Resolve(primary, secondary, eligible);
    }

    internal static bool WaitForGroundSwitch(long sentFrame, long frame, long now, bool confirmed) =>
        now - sentFrame < 600 && (frame <= sentFrame || !confirmed);

    internal const double ShortCooldownSeconds = 2;

    internal static bool AwaitingMavuikaStart(bool attempted, DateTime castAt, DateTime now) =>
        attempted && now >= castAt && now - castAt < TimeSpan.FromSeconds(2);

    internal static TravelAvailability ActiveCooldown(DateTime readyAt, DateTime now)
    {
        var remaining = (readyAt - now).TotalSeconds;
        return remaining <= 0 ? TravelAvailability.CheckingCooldown :
            remaining <= ShortCooldownSeconds ? TravelAvailability.ShortCooldown : TravelAvailability.Cooling;
    }

    // 后台推算（包含手动配置和兜底时间）仅用于选人；当前出战只等本次已确认的实际 CD。
    internal static DateTime ForegroundCooldownUntil(bool liveChecked, DateTime readyAt, DateTime cdObservedAt, DateTime lastSkillTime) =>
        liveChecked && cdObservedAt >= lastSkillTime ? readyAt : DateTime.MinValue;

    // 失败后施放前的正 CD 仍在倒计时可以使用；已到期时必须补采松键后的新图。
    internal static bool ShouldReprobeAfterTrial(bool beforeAttempt, double? seconds, DateTime capturedAt, DateTime now) =>
        beforeAttempt && (seconds is not > 0 || capturedAt.AddSeconds(seconds.Value) <= now);

    internal static bool CanTrialStartup(string name, bool startupIconConfirmed, bool attempted, DateTime cooldownUntil,
        DateTime retryAfter, DateTime now) => !attempted && cooldownUntil <= now && retryAfter <= now &&
            (name is not (Anastasya or "玛薇卡") || startupIconConfirmed);

    internal static double? ParseCooldown(string? text, double maximum)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim().Replace(',', '.');
        // CD 小数点漏识别："08" 对应 0.8，不应被当成 8 秒而误切人。
        if (text.Length == 2 && text[0] == '0' && char.IsAsciiDigit(text[1])) text = $"0.{text[1]}";
        return double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double cd) &&
               double.IsFinite(cd) && cd > 0 && cd <= maximum + 0.5 ? cd : null;
    }

    internal static TravelAvailability BackgroundCooldown(bool multipleCharges, DateTime now, DateTime readyAt,
        bool readyObserved, DateTime cdObservedAt, DateTime lastSkillTime, double? trustedCd, double fallbackCd,
        DateTime trackerObservedAt, DateTime trackerReadyAt)
    {
        // 单次战技 CD 不能替代剩余充能数量；只有场上确认无充能后的实际倒计时才适用于瓦雷莎。
        if (!multipleCharges && trackerObservedAt > cdObservedAt && trackerObservedAt >= lastSkillTime)
            return trackerReadyAt > now ? TravelAvailability.Cooling : TravelAvailability.Ready;
        if (!multipleCharges && (cdObservedAt == default || lastSkillTime > cdObservedAt))
        {
            if (trustedCd is > 0 || trustedCd == null && fallbackCd > 0)
                return TravelAvailability.Cooling;
            if (lastSkillTime > cdObservedAt)
                return trustedCd == 0 ? TravelAvailability.Ready : TravelAvailability.Unknown;
        }
        if (readyAt > now) return TravelAvailability.Cooling;
        return readyObserved || readyAt != default ? TravelAvailability.Ready : TravelAvailability.Unknown;
    }

    // 已在场且有技能时不切人。当前位等 CD 时允许已明确就绪的接力，未证实的机会不打断短等待。
    internal static string? Choose(string? active, IReadOnlyList<string> candidates, Func<string, TravelAvailability> availability,
        bool preferMavuikaCheck = false)
    {
        if (active != null && candidates.Contains(active))
        {
            var current = availability(active);
            if (current is TravelAvailability.Active or TravelAvailability.Reboard) return active;
            if (preferMavuikaCheck && active != "玛薇卡" && candidates[0] == "玛薇卡" &&
                availability("玛薇卡") == TravelAvailability.Reboard) return "玛薇卡";
            if (current is TravelAvailability.Ready or TravelAvailability.TrySkill) return active;
            if (current is TravelAvailability.CheckingCooldown or TravelAvailability.ShortCooldown)
                return candidates.FirstOrDefault(name => name != active && availability(name) is
                    TravelAvailability.Ready or TravelAvailability.Reboard or TravelAvailability.Active);
        }
        // 只在明确指定玛薇卡为主位且距离筛选通过时优先切回看图。每次施放仅有一次机会，不能直接按 E。
        if (preferMavuikaCheck && candidates.Count > 0 && candidates[0] == "玛薇卡" && active != "玛薇卡" &&
            availability("玛薇卡") == TravelAvailability.CheckBoard) return "玛薇卡";
        return candidates.FirstOrDefault(name => availability(name) is TravelAvailability.Ready or TravelAvailability.Active or TravelAvailability.Reboard)
            ?? (active != null && candidates.Contains(active) && availability(active) == TravelAvailability.Unknown ? active : null)
            ?? candidates.FirstOrDefault(name => availability(name) == TravelAvailability.Unknown)
            ?? candidates.FirstOrDefault(name => availability(name) == TravelAvailability.CheckBoard);
    }

    internal static bool GroundTravel(string? move) => move == MoveModeEnum.Run.Code || move == MoveModeEnum.Dash.Code;

    // 战斗和普通途经点可恢复路线的普通冲刺；精准靠近、采集/动作节点仍保留制动。
    internal static bool CanRestoreApproachSprint(string mode, Waypoint point, string? originalMove, bool ground, bool travelActive) =>
        mode == "连续赶路" && ground && !travelActive && ContinuousTravelDecisions.GroundMove(originalMove) &&
        (point.Action == ActionEnum.Fight.Code && (point.Type == WaypointType.Path.Code || point.Type == WaypointType.Target.Code) ||
         TeapotTravelStopDecisions.IsOrdinaryApproach(point));

    internal static bool ShouldOrdinarySprint(bool permitted, double distance, bool fight, bool slowApproach = false) =>
        permitted && distance > (fight ? 5 : slowApproach ? 35 : 20);

    internal static bool NeedsRunSprintUpdate(bool desired, bool recorded, bool keyDown) =>
        desired != recorded || desired != keyDown;

    internal static bool IsMavuikaRouteFlight(string? name, string? move, bool enabled) =>
        enabled && name == "玛薇卡" && move == MoveModeEnum.Fly.Code;

    internal static bool CanTravel(string name, string? move, bool mavuikaFly) => GroundTravel(move) ||
        name == "玛薇卡" && (move == MoveModeEnum.Climb.Code || move == MoveModeEnum.Jump.Code) ||
        IsMavuikaRouteFlight(name, move, mavuikaFly);

    // 飞行点的 stop_flying 是到点动作，不是进入本段时的停车指令。
    internal static bool ApproachingNonGround(string mode, Waypoint current, Waypoint? next, double? nextDistance,
        double distance, string name, int startupDistance, bool turnTooSharp, bool flyEnabled, bool starting) =>
        !IsMavuikaRouteFlight(name, current.MoveMode, flyEnabled) && (!starting || distance <= startupDistance) &&
        Approaching(mode, current, next, nextDistance, distance, name, startupDistance, turnTooSharp);

    // 慢走只延续已有状态，启动资格仍由 CanTravel 判断。涉及慢走时保留原来的短段限制。
    internal static bool CanContinue(string mode, Waypoint current, Waypoint? next, double? nextDistance) =>
        mode == "连续赶路" && ContinuousTravelDecisions.PlainPath(current) && string.IsNullOrEmpty(current.SyncPointId) &&
        ContinuousGroundRoute.CanEnter(next) && nextDistance is double length && double.IsFinite(length) && length >= 0 &&
        (GroundTravel(current.MoveMode) && GroundTravel(next!.MoveMode) || length >= 25 && ContinuousTravelDecisions.PlainPath(next));

    internal const int OrdinaryStopDistance = 20;
    internal static int OrdinaryExitDistance(Waypoint point) =>
        ContinuousGroundRoute.IsFight(point) || TeapotTravelStopDecisions.IsWaitOnly(point) ? 0 : OrdinaryStopDistance;

    internal static int ApproachDistance(string mode, string? avatar) =>
        avatar == Anastasya ? 25 : mode == "连续赶路" ? 40 : 30;

    // 玛薇卡/冰神的启动距离与制动独立；瓦雷莎和希诺宁仍使用原接近策略。
    internal static bool Approaching(string mode, Waypoint current, Waypoint? next, double? nextDistance,
        double distance, string? avatar, double startupDistance, bool turnTooSharp)
    {
        bool ordinary = mode == "连续赶路" && ContinuousTravelDecisions.GroundMove(current.MoveMode) &&
            TeapotTravelStopDecisions.IsOrdinaryApproach(current);
        double approach = ordinary ? OrdinaryExitDistance(current) : ApproachDistance(mode, avatar);
        if (!ordinary && avatar is not ("玛薇卡" or Anastasya)) approach = Math.Min(Math.Max(6, startupDistance), approach);
        return distance <= approach && (!CanContinue(mode, current, next, nextDistance) || turnTooSharp);
    }

    internal static double MavuikaMovementMinimum(bool riding, int startupDistance, double approachDistance, bool routeFlight = false) =>
        !riding ? startupDistance : routeFlight ? 10 : Math.Max(10, approachDistance);

    internal static bool SharpTurn(Waypoint? previous, Waypoint current, Waypoint? next, string? avatar)
    {
        if (previous == null || next == null) return false;
        // 比较前进方向而非从当前点指向前后两个点的内角：直线为 0°，掉头才是 180°。
        double ax = current.X - previous.X, ay = current.Y - previous.Y;
        double bx = next.X - current.X, by = next.Y - current.Y;
        double length = Math.Sqrt((ax * ax + ay * ay) * (bx * bx + by * by));
        if (length < 0.001) return false;
        double angle = Math.Acos(Math.Clamp((ax * bx + ay * by) / length, -1, 1)) * 180 / Math.PI;
        return angle >= (avatar == "玛薇卡" ? 60 : avatar == "瓦雷莎" ? 90 : 120);
    }
}

internal enum TeapotStallAction { None, Jump, ExitHurry }
internal enum TeapotStallExit { None, Dismount, Brake, LeaveSkill }

/// <summary>茶包版单角色与接力共用：2 秒跳跃，技能赶路仍卡住到 4 秒则退出，跳跃不重置四秒计时。</summary>
internal sealed class TeapotStallJump
{
    private (double X, double Y)? _anchor;
    private (double X, double Y)? _blockedAt;
    private TimeSpan _since;
    private TimeSpan _lastSample;
    private TimeSpan _lastJump;
    private TimeSpan _jumpGraceUntil;
    private TimeSpan _iceRetryAfter;
    internal (double X, double Y)? Anchor => _anchor;
    internal (double X, double Y)? BlockedAt => _blockedAt;

    // 跳跃和退出各计五秒。切人、跨点和离开障碍坐标都不能提前解除冰神保护。
    internal void MarkRecoveryIssued(TeapotStallAction action, string? role, TimeSpan now)
    {
        if (action == TeapotStallAction.Jump) _jumpGraceUntil = now.Add(TimeSpan.FromSeconds(2.5));
        if (role == TeapotRelayDecisions.Anastasya && action != TeapotStallAction.None)
            _iceRetryAfter = now.Add(TimeSpan.FromSeconds(5));
    }

    internal bool CanResumeTravel(string role, TimeSpan now) =>
        role != TeapotRelayDecisions.Anastasya || now >= _iceRetryAfter;

    internal bool InJumpGrace(TimeSpan now) => _anchor != null && now >= _since && now <= _jumpGraceUntil;

    internal static bool ValidPosition(double x, double y) => double.IsFinite(x) && double.IsFinite(y) && (x != 0 || y != 0);
    internal static bool Moved(double x, double y, double fromX, double fromY) => (x - fromX) * (x - fromX) + (y - fromY) * (y - fromY) >= 1;

    internal static TeapotStallExit ExitForRole(string? name) => name switch
    {
        "玛薇卡" => TeapotStallExit.Dismount,
        "瓦雷莎" => TeapotStallExit.Brake,
        "希诺宁" or TeapotRelayDecisions.Anastasya => TeapotStallExit.LeaveSkill,
        _ => TeapotStallExit.None
    };

    internal void BlockAt(double x, double y)
    {
        _blockedAt = (x, y);
        _anchor = null;
        _jumpGraceUntil = TimeSpan.MinValue;
    }

    internal bool IsBlocked(double x, double y, bool fresh)
    {
        if (_blockedAt is not { } blocked) return false;
        if (!fresh || !ValidPosition(x, y) || !Moved(x, y, blocked.X, blocked.Y)) return true;
        _blockedAt = null;
        return false;
    }

    internal void Reset()
    {
        // 定位恢复仅清空障碍采样。新路线会创建独立的接力状态。
        _anchor = _blockedAt = null;
        _jumpGraceUntil = TimeSpan.MinValue;
    }

    internal TeapotStallAction Observe(double x, double y, TimeSpan now, bool eligible, bool skillActive = false, bool allowJumpGrace = false)
    {
        bool valid = ValidPosition(x, y);
        bool preserve = allowJumpGrace && InJumpGrace(now);
        if (!eligible || !valid)
        {
            // 自己触发的跳跃可能短暂出现飞行/攀爬图标或定位漏检。保留起点与 4 秒时钟，
            // 但不能拿无效坐标当作未移动，也不能在空中执行退出。有效坐标若已移动则清掉旧窗口。
            if (preserve)
            {
                if (valid && _anchor is { } old && Moved(x, y, old.X, old.Y))
                {
                    _anchor = null;
                    _jumpGraceUntil = TimeSpan.MinValue;
                }
                else if (valid) _lastSample = now;
                return TeapotStallAction.None;
            }
            _anchor = null;
            _jumpGraceUntil = TimeSpan.MinValue;
            return TeapotStallAction.None;
        }
        if (_anchor is not { } anchor || Moved(x, y, anchor.X, anchor.Y) || now < _since ||
            !preserve && now - _lastSample > TimeSpan.FromSeconds(2))
        {
            _anchor = (x, y);
            _since = _lastSample = _lastJump = now;
            _jumpGraceUntil = TimeSpan.MinValue;
            return TeapotStallAction.None;
        }
        _lastSample = now;
        if (skillActive && now - _since >= TimeSpan.FromSeconds(4))
            return TeapotStallAction.ExitHurry;
        if (now - _lastJump >= TimeSpan.FromSeconds(2))
        {
            _lastJump = now;
            return TeapotStallAction.Jump;
        }
        return TeapotStallAction.None;
    }
}
