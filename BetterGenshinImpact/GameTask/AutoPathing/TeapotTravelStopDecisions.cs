using System;
using System.Linq;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum TeapotFooting { Unknown, OtherRole, Airborne, ActiveSkill, BrakeRequired, Ground, Transition, GroundUncertain, ExitCooldown, Braking, Boardable }
internal enum TeapotTravelStopStep { Wait, Land, Dismount, Brake, Switch, Ready, Failed }

// 地面赶路跨点保留计时。主动跳飞和普通骑行的启动、兜底条件独立。
internal sealed class MavuikaGroundAirGuard
{
    internal static bool Applies(Waypoint current, Waypoint? next, bool bridge) =>
        TeapotRelayDecisions.GroundTravel(current.MoveMode) && !bridge &&
        !TeapotTravelStopDecisions.IsExplicitAirAction(current) && next?.MoveMode != MoveModeEnum.Fly.Code;

    // 第二键位白点可独立确认空中提示。普通空格模板作为补充，攀爬不参与。
    internal static bool HasAirIndicator(Vec3b pixel) =>
        pixel.Item0 >= 250 && pixel.Item1 >= 250 && pixel.Item2 >= 250;

    // 只有本帧的下车箭头能授权跳飞兜底。缓存的骑乘记录只用于启用检测。
    internal static TeapotFooting ClassifyWithoutAirHint(TeapotMavuikaIcon icon) => icon switch
    {
        TeapotMavuikaIcon.Riding => TeapotFooting.ActiveSkill,
        TeapotMavuikaIcon.SkillReady or TeapotMavuikaIcon.Boardable => TeapotFooting.Ground,
        _ => TeapotFooting.GroundUncertain
    };

    private long? _takeoff, _groundSince, _landingSince;
    private long _lastFrame = long.MinValue;
    private long _lastJump;
    private bool _jumpPending;
    internal bool Tracking => _takeoff.HasValue;
    internal bool Landing => _landingSince.HasValue;
    internal bool LandingExpired(long now) => _landingSince is long started && now - started >= 3000;

    internal void Reset()
    {
        ConfirmGround();
        _lastFrame = long.MinValue;
        _lastJump = 0;
    }

    internal void ConfirmGround()
    {
        _takeoff = _groundSince = _landingSince = null;
        _jumpPending = false;
    }

    internal void MarkLanding(long tick)
    {
        if (Tracking) _landingSince ??= tick;
    }

    internal bool Observe(TeapotFooting footing, bool travelActive, long tick, long now, long jumpTick = 0)
    {
        if (tick <= _lastFrame || !ContinuousTravelDecisions.FreshArrivalFrame(tick, now)) return false;
        if (_groundSince.HasValue && tick - _lastFrame > 500) _groundSince = null;
        _lastFrame = tick;
        if (footing == TeapotFooting.OtherRole)
        {
            ConfirmGround();
            _lastJump = Math.Max(_lastJump, jumpTick); // 已切人，旧按键不能在切回后重新授权。
            return false;
        }
        if (jumpTick > _lastJump && jumpTick <= tick)
        {
            _lastJump = jumpTick;
            _jumpPending = true;
            _takeoff ??= jumpTick;
            _groundSince = null;
        }
        // 只有明确的地面证据才能提前结束。已按普攻后，连续稳定的骑行画面可恢复前进。
        if (Tracking && (footing == TeapotFooting.Ground || Landing && footing == TeapotFooting.ActiveSkill))
        {
            if (!Landing && _jumpPending && tick - _lastJump < 600) return false;
            _groundSince ??= tick;
            if (tick - _groundSince.Value >= 300) ConfirmGround();
            return false;
        }
        _groundSince = null;
        if (Landing) return false;
        bool airborne = footing == TeapotFooting.Airborne;
        if (airborne && travelActive) _takeoff ??= tick;
        // 主动跳飞到时允许当前帧下车箭头兜底。普通骑行只有空中提示才能授权普攻。
        bool ridingAfterJump = _jumpPending && footing == TeapotFooting.ActiveSkill;
        if (_takeoff is not long start || now - start < 3000 || (!airborne && !ridingAfterJump)) return false;
        _landingSince = now;
        return true;
    }
}

internal enum TeapotApproachAction { None, Passed, Brake }

// 每个地面路点独立观察。只有真实穿过普通途经点可以结束本点，其余异常只要求制动。
internal sealed class TeapotApproachGuard
{
    private long _since;
    private double _best, _travelled, _angle, _maxAngle;
    private int _awayFrames;
    private Point2f? _last;
    private long _lastTick;

    internal void Reset() => _last = null;

    internal TeapotApproachAction Observe(Waypoint target, Waypoint? previous, Point2f position, long tick,
        bool eligible, double radius, bool allowPass)
    {
        double distance = Navigation.GetDistance(target, position);
        if (!eligible || !TrustedMiniMapPosition.IsValid(position) || !double.IsFinite(distance) || distance > 40)
        {
            _last = null;
            return TeapotApproachAction.None;
        }
        if (_last.HasValue && tick <= _lastTick) return TeapotApproachAction.None;
        var prior = _last;
        long gap = tick - _lastTick;
        _last = position;
        _lastTick = tick;
        if (prior is not { } from || gap > 500 ||
            (position.X - from.X) * (position.X - from.X) + (position.Y - from.Y) * (position.Y - from.Y) > 32 * 32)
        {
            Restart(distance, tick);
            return TeapotApproachAction.None;
        }

        if (distance < radius) return TeapotApproachAction.None; // 留给正常到达流程。
        if (distance > radius && ContinuousTravelDecisions.Reached(target, previous, position, from, radius))
            return allowPass && ContinuousTravelDecisions.PlainPath(target) && string.IsNullOrEmpty(target.SyncPointId)
                ? TeapotApproachAction.Passed : TeapotApproachAction.Brake;

        double before = Navigation.GetDistance(target, from);
        if (distance < _best - 1 || _best > 20)
        {
            Restart(distance, tick);
            return TeapotApproachAction.None;
        }
        _awayFrames = distance > before + 0.5 ? _awayFrames + 1 : 0;
        if (_awayFrames >= 2 && distance >= _best + 3) return TeapotApproachAction.Brake;

        // 有位移却不靠近，且绕目标持续同向旋转。带符号角度避免左右抖动积成一圈。
        double ax = from.X - target.X, ay = from.Y - target.Y;
        double bx = position.X - target.X, by = position.Y - target.Y;
        double step = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        if (step >= 2) _travelled += step;
        _angle += Math.Atan2(ax * by - ay * bx, ax * bx + ay * by);
        // 高速左右回追时转角可能相消。小幅定位抖动不累计为有效路程。
        _maxAngle = Math.Max(_maxAngle, Math.Abs(_angle));
        bool circling = tick - _since >= 600 && Math.Abs(_angle) >= Math.PI / 2;
        bool oscillating = tick - _since >= 1500 && _travelled >= 24 && _maxAngle >= Math.PI / 4;
        return circling || oscillating ? TeapotApproachAction.Brake : TeapotApproachAction.None;
    }

    private void Restart(double distance, long tick)
    {
        _since = tick;
        _best = distance;
        _awayFrames = 0;
        _travelled = _angle = _maxAngle = 0;
    }
}

// 路线下落确认超时后，只在原地复核，不重放路线的收翼/开翼动作。
internal sealed class TeapotLandingRecovery(long startedAt)
{
    private const int ReviewMs = 3000;
    private long _lastFrame = startedAt;
    private long? _since;
    private string? _role;
    private TeapotFooting _footing;
    private Point2f _position;
    private bool _attackSent;

    internal TeapotTravelStopStep Observe(string? role, TeapotFooting footing, Point2f position, long frameTick, long now)
    {
        if (now - startedAt >= ReviewMs) return TeapotTravelStopStep.Failed;
        if (frameTick <= _lastFrame) return TeapotTravelStopStep.Wait;
        long gap = frameTick - _lastFrame;
        _lastFrame = frameTick;
        if (string.IsNullOrEmpty(role) || !ContinuousTravelDecisions.FreshArrivalFrame(frameTick, now) ||
            footing is not (TeapotFooting.Ground or TeapotFooting.Airborne) ||
            footing == TeapotFooting.Ground && !TrustedMiniMapPosition.IsValid(position))
        {
            _since = null;
            return TeapotTravelStopStep.Wait;
        }
        if (!_since.HasValue || gap > 500 || _role != role || _footing != footing ||
            footing == TeapotFooting.Ground && _position.DistanceTo(position) > 10)
        {
            _since = frameTick;
            _role = role;
            _footing = footing;
            _position = position;
            return TeapotTravelStopStep.Wait;
        }
        if (footing == TeapotFooting.Ground && frameTick - _since.Value >= 200)
            return TeapotTravelStopStep.Ready;
        if (footing == TeapotFooting.Airborne && !_attackSent && frameTick - _since.Value >= 500)
        {
            _attackSent = true;
            _since = null;
            return TeapotTravelStopStep.Land;
        }
        return TeapotTravelStopStep.Wait;
    }
}

// 单一停止动作的有界确认，不以失识或已发送按键代替落地/下车结果。
internal sealed class TeapotTravelStopState
{
    private const int TimeoutMs = 12000;
    private long? _startedAt;
    private long _lastFrame = long.MinValue;
    internal long LastFrame => _lastFrame;
    private long? _ordinaryFrame;
    private string? _ordinaryRole;
    internal bool IsRepeatedOrdinaryFrame(long frameTick, string? role) => _ordinaryFrame == frameTick && _ordinaryRole == role;
    // 仅恢复普通移动，不确认落地。游泳可直接复核；图标失识沿用原换人等待窗口。
    internal bool ObserveOrdinaryMovement(Waypoint waypoint, string? role, bool swimming, bool uncertain, long frameTick, bool continuing)
    {
        bool eligible = ContinuousTravelDecisions.PlainPath(waypoint) && string.IsNullOrEmpty(waypoint.SyncPointId) &&
            (swimming || uncertain && (continuing || _startedAt is long start && frameTick - start >= 3000));
        if (!eligible)
        {
            _ordinaryFrame = null;
            return false;
        }
        if (_ordinaryFrame is long last && frameTick <= last) return false;
        bool confirmed = _ordinaryRole == role && _ordinaryFrame is long prior && frameTick - prior <= TeapotTravelDistance.MaxAgeMs;
        _ordinaryFrame = frameTick;
        _ordinaryRole = role;
        return confirmed;
    }
    private long? _lastLand, _lastDismount, _lastBrake;
    private bool _routeLanding;
    private long? _airborneSince;
    private bool _routeLandingRetried;

    // 路线已经发出下落攻击。沿用停车的落地证据和超时，不把动画第一帧当作已落地。
    internal static TeapotTravelStopState AfterMavuikaPlunge(long sentAt) => new()
    {
        _routeLanding = true, Role = "玛薇卡", _startedAt = sentAt, _lastLand = sentAt, _lastFrame = sentAt,
        HasActed = true, NeedsReposition = true
    };
    private int _dismountAttempts, _groundFrames, _brakeAttempts;
    private long _groundSince;
    private long? _uncertainGroundSince, _groundAfterLandSince;
    private bool _switchAttempted;
    internal bool HasActed { get; private set; }
    internal bool NeedsReposition { get; private set; }
    internal string? Role { get; private set; }
    internal bool BrakeConfirmed(string name, long now) => Role == name && _lastBrake is long start && now - start >= 300;
    internal bool IsBraking(string name) => Role == name && _lastBrake.HasValue;
    internal bool CanConfirmExitCooldown => Role == "玛薇卡" && _lastDismount.HasValue;
    internal TeapotFooting ClassifyMavuika(TeapotMavuikaIcon icon, bool cooldown)
    {
        // 上车图标是已离车的直接证据，不因战技仍在冷却而丢弃。仍需独立地面帧复核。
        if (icon == TeapotMavuikaIcon.Boardable) return TeapotFooting.Boardable;
        if (cooldown) return icon != TeapotMavuikaIcon.Riding && CanConfirmExitCooldown
            ? TeapotFooting.ExitCooldown : TeapotFooting.Transition;
        return icon switch
        {
            TeapotMavuikaIcon.Riding => TeapotFooting.ActiveSkill,
            TeapotMavuikaIcon.SkillReady => TeapotFooting.Ground,
            _ => TeapotFooting.GroundUncertain
        };
    }

    private TeapotFooting _groundEvidence;

    // 仅限进入复核时已在前进的玛薇卡，短暂失识后可用新帧重新核对前进条件。
    private bool _mavuikaWalkingReview;
    private string? _walkingRole;
    private Point2f _walkingPosition;
    private long _walkingTick;
    internal bool Walking => _walkingRole != null;
    // 普通导航持有 W，停车复核只持有技能输入。两者不能共用制动和到点条件。
    internal bool NavigationOwnsForward { get; set; }
    internal bool ReviewExpired { get; set; }
    internal static bool CanReviewDuringNavigation(Waypoint point, string originalMove, string? role) =>
        role is "玛薇卡" or TeapotRelayDecisions.Anastasya or "希诺宁" &&
        TeapotRelayDecisions.GroundTravel(originalMove) && TeapotTravelStopDecisions.IsOrdinaryApproach(point);
    // 下车动画与定位帧的有效期独立。只有实际按过退出 E，且本帧仍能确认地面和角色时才允许前进。
    internal bool CanWalkThroughExitIconGap { get; private set; }
    internal bool CanResumeWalkingReview => !Walking && _mavuikaWalkingReview && CanConfirmExitCooldown && _lastLand == null && !_switchAttempted;

    internal bool TryResumeWalkingReview(Waypoint waypoint, string originalMove, Point2f position, double distance, long frameTick, float? angle)
    {
        if (!CanResumeWalkingReview || frameTick <= _walkingTick || frameTick != LastFrame) return false;
        if (distance <= BrakeRadius || !double.IsFinite(distance) || distance > Navigation.GetDistance(waypoint, _walkingPosition) + 0.5 ||
            ContinuousTravelDecisions.Reached(waypoint, null, position, _walkingPosition, 6))
        {
            _mavuikaWalkingReview = false;
            return false;
        }
        // 复核期间使用自己的坐标采样。失败或旧定位过期时只更新起点，同一帧不能再次授权。
        if (frameTick - _walkingTick <= TeapotTravelDistance.MaxAgeMs &&
            CanKeepWalking(true, Role, waypoint, originalMove, position, distance, frameTick, angle, _walkingPosition, _walkingTick))
            return true;
        _walkingTick = frameTick;
        _walkingPosition = position;
        return false;
    }

    internal bool CanMoveDuringReview(TeapotFooting footing, TeapotTravelStopStep step) =>
        step == TeapotTravelStopStep.Wait && footing == TeapotFooting.GroundUncertain && CanWalkThroughExitIconGap ||
        step is TeapotTravelStopStep.Wait or TeapotTravelStopStep.Dismount or TeapotTravelStopStep.Ready &&
        footing is TeapotFooting.ActiveSkill or TeapotFooting.Transition or TeapotFooting.Ground or TeapotFooting.Boardable or TeapotFooting.ExitCooldown;
    internal const double BrakeRadius = 12;
    internal static float SteeringLimit(double distance) => distance > 25 ? 30 : 15;
    internal void StopWalking() => _walkingRole = null;

    internal bool CanKeepWalking(bool entering, string? role, Waypoint waypoint, string originalMove,
        Point2f position, double distance, long frameTick, float? angle, Point2f? previousPosition = null, long previousTick = 0)
    {
        if (entering)
        {
            if (role is not ("玛薇卡" or "希诺宁" or TeapotRelayDecisions.Anastasya) || !TeapotRelayDecisions.GroundTravel(originalMove) ||
                waypoint.Type != WaypointType.Path.Code || !string.IsNullOrEmpty(waypoint.SyncPointId) ||
                waypoint.PickupTargetCount != null ||
                !string.IsNullOrEmpty(waypoint.Action) && waypoint.Action != ActionEnum.Fight.Code &&
                !(waypoint is WaypointForTrack { CombatScript: { } script } && waypoint.Action == ActionEnum.CombatScript.Code &&
                  !TeapotTravelStopDecisions.RequiresFineFooting(waypoint, script))) return false;
        }
        else if (!Walking || role != _walkingRole || frameTick <= _walkingTick || frameTick - _walkingTick > TeapotTravelDistance.MaxAgeMs)
            return false;

        if (angle is not float diff || !float.IsFinite(diff) || Math.Abs(diff) >= SteeringLimit(distance) || !double.IsFinite(distance) || distance <= BrakeRadius)
            return false;
        var prior = entering ? previousPosition : _walkingPosition;
        if (prior is { } from)
        {
            // 按真实采样间隔折算制动行程，不能把一帧耗时较长的位移当成两个完整步长。
            double step = position.DistanceTo(from);
            long elapsed = frameTick - (entering ? previousTick : _walkingTick);
            double brakeDistance = 6 + step * 250 / Math.Max(100, elapsed);
            if (step > 32 || distance > Navigation.GetDistance(waypoint, from) + 0.5 || distance <= brakeDistance ||
                ContinuousTravelDecisions.Reached(waypoint, null, position, from, 6)) return false;
        }
        _walkingRole = role;
        _mavuikaWalkingReview = role == "玛薇卡";
        _walkingPosition = position;
        _walkingTick = frameTick;
        return true;
    }

    internal TeapotTravelStopStep Observe(TeapotFooting footing, long frameTick, long now, bool allowSwitch, string? role = null)
    {
        _startedAt ??= now;
        CanWalkThroughExitIconGap = false;
        if (frameTick <= _lastFrame)
            return now - _startedAt.Value >= TimeoutMs ? TeapotTravelStopStep.Failed : TeapotTravelStopStep.Wait;
        long gap = frameTick - _lastFrame;
        _lastFrame = frameTick;
        if (_routeLanding)
        {
            if (now - _startedAt.Value >= TimeoutMs) return TeapotTravelStopStep.Failed;
            if (gap > 500)
            {
                _airborneSince = _groundAfterLandSince = null;
                _groundFrames = 0;
            }
            if (role != Role || !ContinuousTravelDecisions.FreshArrivalFrame(frameTick, now) ||
                footing is not (TeapotFooting.Airborne or TeapotFooting.Ground))
            {
                _airborneSince = _groundAfterLandSince = null;
                _groundFrames = 0;
                return TeapotTravelStopStep.Wait;
            }
            // 此阶段只看空地状态，技能退出仍由下一路点决定。一次漏识不能触发反复下落攻击。
            if (footing == TeapotFooting.Airborne)
            {
                _airborneSince ??= frameTick;
                if (_routeLandingRetried || frameTick - _airborneSince.Value < 500 || now - _startedAt.Value < 1200)
                {
                    _groundAfterLandSince = null;
                    _groundFrames = 0;
                    return TeapotTravelStopStep.Wait;
                }
                _routeLandingRetried = true;
            }
            else _airborneSince = null;
        }
        if (role != null && role != Role)
        {
            Role = role;
            _lastLand = _lastDismount = _lastBrake = _uncertainGroundSince = _groundAfterLandSince = null;
            _dismountAttempts = _groundFrames = _brakeAttempts = 0;
        }
        if (footing == TeapotFooting.OtherRole) return TeapotTravelStopStep.Ready;
        if (_lastLand is long landed)
        {
            // 下落攻击动画中空格提示可能先消失；没有稳定地面证据前绝不按退出E或切人。
            if (footing is TeapotFooting.Airborne or TeapotFooting.Unknown) _groundAfterLandSince = null;
            else
            {
                _groundAfterLandSince ??= frameTick;
                if (now - _startedAt.Value >= TimeoutMs) return TeapotTravelStopStep.Failed;
                if (now - landed < 500 || frameTick - _groundAfterLandSince.Value < 200) return TeapotTravelStopStep.Wait;
            }
        }
        // 退出后的冷却必须连续出现且没有下车箭头。瓦雷莎在松键的 300ms 内同步采样地面状态。
        if (footing == TeapotFooting.ExitCooldown && !CanConfirmExitCooldown) footing = TeapotFooting.Transition;
        if (footing == TeapotFooting.Braking && !IsBraking("瓦雷莎")) footing = TeapotFooting.BrakeRequired;
        // 可上车与战技就绪共用地面确认，但只有最后一帧明确可上车才保留接力线索。
        if (footing == TeapotFooting.Boardable) footing = TeapotFooting.Ground;
        if (footing is TeapotFooting.Ground or TeapotFooting.ExitCooldown or TeapotFooting.Braking)
        {
            if (_groundEvidence != footing || _groundFrames == 0)
            {
                _groundEvidence = footing;
                _groundFrames = 0;
                _groundSince = frameTick;
            }
            _groundFrames++;
            long stableMs = frameTick - _groundSince;
            if (footing == TeapotFooting.ExitCooldown && _groundFrames >= 3 && stableMs >= TeapotMavuikaRideState.ConfirmationMs)
                return TeapotTravelStopStep.Ready;
            if (footing == TeapotFooting.Braking && _groundFrames >= 2 && stableMs >= 100 && BrakeConfirmed("瓦雷莎", now))
                return TeapotTravelStopStep.Ready;
            if (footing == TeapotFooting.Ground && _groundFrames >= 2 && stableMs >= 200) return TeapotTravelStopStep.Ready;
        }
        else _groundFrames = 0;
        if (now - _startedAt.Value >= TimeoutMs) return TeapotTravelStopStep.Failed;
        if (footing == TeapotFooting.GroundUncertain || footing == TeapotFooting.Transition)
            _uncertainGroundSince ??= now;
        else _uncertainGroundSince = null;
        CanWalkThroughExitIconGap = footing == TeapotFooting.GroundUncertain && role == "玛薇卡" &&
            CanConfirmExitCooldown && _lastDismount is long sent && now - sent < TeapotMavuikaRideState.DismountAnimationMs;
        // 确认地面身份但技能长期无法识别，不盲按E；允许换人时使用普通行走位补救。
        if (_uncertainGroundSince is long uncertain && now - uncertain >= 3000 && allowSwitch && !_switchAttempted)
        {
            _switchAttempted = true;
            HasActed = NeedsReposition = true;
            return TeapotTravelStopStep.Switch;
        }
        switch (footing)
        {
            case TeapotFooting.Airborne when !_lastLand.HasValue || now - _lastLand.Value >= 800:
                _lastLand = now;
                HasActed = NeedsReposition = true;
                return TeapotTravelStopStep.Land;
            case TeapotFooting.ActiveSkill when !_lastDismount.HasValue || now - _lastDismount.Value >= TeapotMavuikaRideState.DismountAnimationMs:
                if ((Role == "玛薇卡" || NavigationOwnsForward) && _dismountAttempts >= 2 && (!allowSwitch || _switchAttempted))
                    return TeapotTravelStopStep.Wait;
                if (_dismountAttempts >= 2 && allowSwitch && !_switchAttempted)
                {
                    _switchAttempted = true;
                    HasActed = NeedsReposition = true;
                    return TeapotTravelStopStep.Switch;
                }
                _lastDismount = now;
                _dismountAttempts++;
                HasActed = NeedsReposition = true;
                return TeapotTravelStopStep.Dismount;
            case TeapotFooting.BrakeRequired when !_lastBrake.HasValue || now - _lastBrake.Value >= 300:
                if (_brakeAttempts >= 2 && allowSwitch && !_switchAttempted)
                {
                    _switchAttempted = true;
                    HasActed = NeedsReposition = true;
                    return TeapotTravelStopStep.Switch;
                }
                _lastBrake = now;
                _brakeAttempts++;
                HasActed = true;
                return TeapotTravelStopStep.Brake;
            default:
                return TeapotTravelStopStep.Wait;
        }
    }
}

internal static class TeapotTravelStopDecisions
{
    internal static bool IsExplicitAirAction(Waypoint waypoint) => waypoint.MoveMode == MoveModeEnum.Fly.Code ||
        waypoint.MoveMode == MoveModeEnum.Jump.Code || waypoint.Action == ActionEnum.StopFlying.Code ||
        waypoint.Action == ActionEnum.UpDownGrabLeaf.Code;

    // 不改变脚本明确指定的玛薇卡技能、跳跃、下落攻击等移动动作。按已解析命令判断，而非猜测文案。
    internal static bool IsSpecialScript(CombatScript? script)
    {
        if (script == null) return false;
        return script.CombatCommands.Any(c => c.Method == Method.Jump || c.Method == Method.Dash ||
            c.Method == Method.Attack || c.Method == Method.Charge ||
            c.Method == Method.Skill || c.Method == Method.Burst ||
            (c.Method == Method.KeyDown || c.Method == Method.KeyUp || c.Method == Method.KeyPress) &&
            c.Args?.Any(a => a.Equals("E", StringComparison.OrdinalIgnoreCase) || a.Equals("Q", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("SPACE", StringComparison.OrdinalIgnoreCase) || a.Equals("VK_SPACE", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("VK_E", StringComparison.OrdinalIgnoreCase) || a.Equals("VK_Q", StringComparison.OrdinalIgnoreCase)) == true);
    }

    // 只认已解析的完整命令集合。混合采集、按键或移动脚本仍走精细操作路径。
    internal static bool IsOrdinaryApproach(Waypoint point) => point.Type == WaypointType.Path.Code &&
        string.IsNullOrEmpty(point.SyncPointId) && point.PickupTargetCount == null &&
        (string.IsNullOrEmpty(point.Action) || point.Action == ActionEnum.Fight.Code || IsCombatApproachScript(point));

    internal static bool IsCombatApproachScript(Waypoint point) => point.Action == ActionEnum.CombatScript.Code &&
        point is WaypointForTrack { CombatScript.CombatCommands: { Count: > 0 } commands } &&
        commands.All(command => command.Method == Method.Wait || command.Method == Method.Attack || command.Method == Method.Skill);

    internal static bool IsWaitOnly(Waypoint point) => IsCombatApproachScript(point) &&
        ((WaypointForTrack)point).CombatScript!.CombatCommands.All(command => command.Method == Method.Wait);

    internal static bool HasPrecisionInput(CombatScript script) => script.CombatCommands.Any(c =>
        c.Method == Method.Walk || c.Method == Method.W || c.Method == Method.A || c.Method == Method.S ||
        c.Method == Method.D || c.Method == Method.Click || c.Method == Method.Scroll ||
        (c.Method == Method.KeyDown || c.Method == Method.KeyUp || c.Method == Method.KeyPress) &&
        (c.Args == null || c.Args.Any(a => !a.Equals("E", StringComparison.OrdinalIgnoreCase) &&
            !a.Equals("Q", StringComparison.OrdinalIgnoreCase) && !a.Equals("SPACE", StringComparison.OrdinalIgnoreCase) &&
            !a.Equals("VK_E", StringComparison.OrdinalIgnoreCase) && !a.Equals("VK_Q", StringComparison.OrdinalIgnoreCase) &&
            !a.Equals("VK_SPACE", StringComparison.OrdinalIgnoreCase))));

    internal static bool RequiresFineFooting(Waypoint waypoint, CombatScript? script = null)
    {
        if (IsExplicitAirAction(waypoint)) return false;
        if (waypoint.Action == ActionEnum.CombatScript.Code && IsSpecialScript(script)) return false;
        if (waypoint.Type == WaypointType.Target.Code || waypoint.PickupTargetCount is { Count: > 0 }) return true;
        string? action = waypoint.Action;
        if (action == ActionEnum.CombatScript.Code)
            return script?.CombatCommands.Any(c => c.Method == Method.Walk || c.Method == Method.W || c.Method == Method.A ||
                c.Method == Method.S || c.Method == Method.D || c.Method == Method.KeyDown || c.Method == Method.KeyUp ||
                c.Method == Method.KeyPress || c.Method == Method.Click || c.Method == Method.Scroll) == true;
        return action == ActionEnum.PickAround.Code || action == ActionEnum.PickUpCollect.Code || action == ActionEnum.NahidaCollect.Code ||
            action == ActionEnum.HydroCollect.Code || action == ActionEnum.ElectroCollect.Code || action == ActionEnum.AnemoCollect.Code ||
            action == ActionEnum.PyroCollect.Code || action == ActionEnum.Mining.Code || action == ActionEnum.LinneaMining.Code ||
            action == ActionEnum.Fishing.Code || action == ActionEnum.UseGadget.Code;
    }

    // 接近只有必须收回技能的路段才检查；保留各角色原接近策略和兼容连续点的W交接。
    internal static bool NeedsStop(string mode, Waypoint current, Waypoint? next, double? nextDistance,
        double distance, bool sharpTurn, bool fineFooting, string avatar = "玛薇卡", int startupDistance = 45) => !IsExplicitAirAction(current) &&
        (current.MoveMode == MoveModeEnum.Walk.Code || fineFooting && distance <= TeapotRelayDecisions.ApproachDistance(mode, avatar) ||
         TeapotRelayDecisions.Approaching(mode, current, next, nextDistance, distance, avatar, startupDistance, sharpTurn));
}
