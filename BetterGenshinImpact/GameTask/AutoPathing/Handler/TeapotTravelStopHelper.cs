using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

public partial class PathExecutor
{
    private bool ProtectTeapotFooting => !PartyConfig.UseNewHurrySystem && !string.IsNullOrEmpty(PartyConfig.TeapotHurryOnAvatar) && _combatScenes != null;

    private readonly GroundSpaceGuard _groundSpace = new();

    // 第二键位的亮点只用于快速筛选。希诺宁等技能图标也可能覆盖同一个像素。
    internal static bool? ReadGroundSpace(ImageRegion frame, Mat? template = null)
    {
        if (frame.Width < 1638 || frame.Height < 1056) return null;
        if (!GroundSpaceGuard.HasAirIndicator(frame.SrcMat.At<Vec3b>(1028, 1584))) return false;
        template ??= ElementRecognition.Get("SpaceKey", frame).TemplateImageGreyMat;
        if (template == null || template.Width != 60 || template.Height != 23) return null;
        // 只匹配第二键位的字形，避开远程画面中按键边缘和背景的变化。
        using var roi = new Mat(frame.SrcMat, new Rect(1562, 1024, 76, 32));
        using var gray = new Mat();
        Cv2.CvtColor(roi, gray, ColorConversionCodes.BGR2GRAY);
        using var text = new Mat(template, new Rect(4, 3, 52, 17));
        using var result = new Mat();
        Cv2.MatchTemplate(gray, text, result, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(result, out _, out double score, out _, out _);
        return score >= 0.8;
    }

    private bool CheckGroundSpace(TeapotHurryOnState? point, ImageRegion frame, long tick)
    {
        if (!ContinuousTravelDecisions.FreshArrivalFrame(tick, Environment.TickCount64)) return _groundSpace.Landing;
        bool? white = Bv.IsInMainUi(frame) && !IsPossessed(frame) && !SwimmingConfirm(frame) ? ReadGroundSpace(frame) : null;
        bool wasLanding = _groundSpace.Landing;
        bool pause = ApplyGroundAirFrame(_groundSpace, point, white, tick, Environment.TickCount64, ct);
        if (pause && !wasLanding)
            Logger.LogInformation("寻路：非 FLY 特殊 Space 持续亮 2 秒，已发送下落攻击，等待白点消失");
        if (pause && _groundSpace.LandingExpired(Environment.TickCount64))
        {
            _groundSpace.Reset();
            if (SoloTravelPoint) throw new TravelPointFailure("下落攻击后特殊空格未消失");
            throw new RetryException("下落攻击后特殊空格未消失，重新核对路线");
        }
        return pause;
    }

    // X 与白点计时独立。FLY 接管后，即使摩托图标丢失也保留本轮赶路证据。
    private bool CheckTravelClimb(TeapotHurryOnState point, TeapotMavuikaRideState ride,
        ImageRegion frame, long tick, string originalMove)
    {
        if (originalMove == MoveModeEnum.Climb.Code || ride.ClimbDropSent || (!ride.CanDropFromClimb && !point.MavuikaRouteHandled) ||
            !ContinuousTravelDecisions.FreshArrivalFrame(tick, Environment.TickCount64) ||
            ReadStopAvatar(frame)?.Name != "玛薇卡" || SwimmingConfirm(frame)) return false;
        if (!TryDropMavuikaClimb(ride, originalMove, Bv.GetMotionStatus(frame), tick, Environment.TickCount64, ct,
                point.MavuikaRouteHandled)) return false;
        point.RequestHurryStop();
        point.TravelDistance.Invalidate();
        Logger.LogInformation("自动赶路：玛薇卡检测到攀爬，本轮首次按 X 脱离");
        return true;
    }

    internal static bool TryDropMavuikaClimb(TeapotMavuikaRideState ride, string move, MotionStatus motion,
        long frameTick, long now, CancellationToken token, bool flightConfirmed = false)
    {
        token.ThrowIfCancellationRequested();
        if (move == MoveModeEnum.Climb.Code || motion != MotionStatus.Climb ||
            !ContinuousTravelDecisions.FreshArrivalFrame(frameTick, now) || !ride.TryDropFromClimb(flightConfirmed)) return false;
        InputHub.Foreground.SimulateAction(GIActions.Drop);
        return true;
    }

    internal static bool ApplyGroundAirFrame(GroundSpaceGuard guard, TeapotHurryOnState? point,
        bool? white, long frameTick, long now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool plunge = guard.Observe(white, frameTick, now);
        if (point != null && white == false && !point.HurryInputBusy && !point.MavuikaJumpSettling(frameTick) &&
            ContinuousTravelDecisions.FreshArrivalFrame(frameTick, now)) point.MwktiaoIn = false;
        if (plunge)
        {
            point?.RequestHurryStop();
            point?.TravelDistance.Invalidate();
            BrakeTeapotTravel();
            InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
        }
        return guard.Landing;
    }

    internal static void BrakeApproach(TeapotHurryOnState point, TeapotApproachAction action, double radius, bool skillConfirmed)
    {
        point.BeginApproachStop(action, Math.Min(4, radius), skillConfirmed);
        BrakeTeapotTravel();
    }

    private static void BrakeTeapotTravel()
    {
        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
    }

    private static void BrakeWalkingReview(TeapotTravelStopState state)
    {
        state.StopWalking();
        BrakeTeapotTravel();
    }

    internal static async Task ApplyStopInputAsync(TeapotTravelStopState state, TeapotFooting footing, TeapotTravelStopStep step,
        CancellationToken token, Func<int, CancellationToken, Task> delay)
    {
        if (state.Walking && !state.CanMoveDuringReview(footing, step)) BrakeWalkingReview(state);
        if (step == TeapotTravelStopStep.Dismount)
        {
            if (!state.Walking && !state.NavigationOwnsForward) BrakeTeapotTravel();
            if (state.Role == "玛薇卡") await PressMavuikaExitAsync(token, delay);
            else InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
        }
    }

    private static async Task PressMavuikaExitAsync(CancellationToken token, Func<int, CancellationToken, Task> delay)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyDown);
            await delay(70, token);
        }
        finally { InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyUp); }
    }

    private Avatar? ReadStopAvatar(ImageRegion frame)
    {
        if (_combatScenes == null || !Bv.IsInMainUi(frame)) return null;
        int index = _combatScenes.GetActiveAvatarIndex(frame, new AvatarActiveCheckContext());
        return index > 0 && index <= _combatScenes.AvatarCount ? _combatScenes.SelectAvatar(index) : null;
    }

    private async Task<TeapotFooting> ReadTeapotFootingAsync(Avatar? avatar, TeapotTravelStopState state, ImageRegion frame, CancellationToken token)
    {
        if (avatar == null) return TeapotFooting.Unknown;
        // 地面保护生效时，停车复核只等待白点消失，不另发普攻或提前下车。
        bool groundSpace = avatar.Name == "玛薇卡" && _relayActionPoint?.UseGroundAirGuard == true;
        if (groundSpace && ReadGroundSpace(frame) != false) return TeapotFooting.Transition;
        var motion = groundSpace ? MotionStatus.Normal : Bv.GetMotionStatus(frame);
        if (!TeapotRelayDecisions.Supported(avatar.Name))
            return motion == MotionStatus.Normal && !SwimmingConfirm(frame) ? TeapotFooting.OtherRole : TeapotFooting.Unknown;
        if (motion == MotionStatus.Fly) return TeapotFooting.Airborne; // 不依赖技能图标，实际空中必须先落地。
        if (motion != MotionStatus.Normal || SwimmingConfirm(frame)) return TeapotFooting.Unknown;
        switch (avatar.Name)
        {
            case "玛薇卡":
                var ride = _teapotRelay?.Record(avatar.Name).Mavuika ?? _teapotSoloMavuikaRide;
                var icon = ride.FilterTravelIcon(ReadTeapotMavuikaIcon(frame), ArrivalFrameTick(frame));
                // 下车期间的残留箭头可能还在连续帧过滤中，按同一次动画处理，不能再发退出 E。
                if ((icon == TeapotMavuikaIcon.Riding || ride.PendingArrow) && ride.DismountSettling(Environment.TickCount64))
                    return TeapotFooting.Transition;
                if (ride.PendingArrow && icon == TeapotMavuikaIcon.Unknown) return TeapotFooting.Unknown;
                bool cd = await AutoFightSkill.ReadActiveAvatarSkillAsync(Logger, avatar, false, 1, token, frame);
                return state.ClassifyMavuika(icon, cd);
            case "瓦雷莎":
                // 夜魂条残留不是疾冲证据。沿用原松W制动300ms后才恢复移动，绝不发E开启新的疾冲。
                return state.IsBraking(avatar.Name) && !ForwardKeyDown() &&
                       !InputHub.Foreground.IsKeyDown(GIActions.SprintMouse.ToActionKey().ToVK())
                    ? TeapotFooting.Braking : TeapotFooting.BrakeRequired;
            case "希诺宁":
                return IsTeapotTravelActiveByFrame(avatar, frame) ? TeapotFooting.ActiveSkill : TeapotFooting.Ground;
            case TeapotRelayDecisions.Anastasya:
                var ice = ReadAnastasyaIcon(frame);
                if (ice == AnastasyaHurryIcon.State.TravelIcon) return TeapotFooting.ActiveSkill;
                if (ice == AnastasyaHurryIcon.State.ReadyIcon || await AutoFightSkill.ReadActiveAvatarSkillAsync(Logger, avatar, false, 1, token, frame))
                    return TeapotFooting.Ground;
                return TeapotFooting.GroundUncertain;
            default:
                return TeapotFooting.Unknown;
        }
    }

    private void ForgetStoppedTeapotTravel(string? name, TeapotHurryOnState? point)
    {
        if (name == "玛薇卡") _teapotSoloMavuikaRide.Reset(keepDismount: true);
        if (name == "瓦雷莎" && (point ?? _relayActionPoint) is { } priorPoint)
        {
            priorPoint.LegacyVaresa.Reset();
            priorPoint.LegacyVaresaMissingFrames = 0;
        }
        if (name == null || _teapotRelay is not { } relay) return;
        var record = relay.Record(name);
        if (name == "玛薇卡")
        {
            record.Mavuika.Reset(keepDismount: true);
            relay.BoardAccess.Observe(TeapotMavuikaIcon.Unknown, DateTime.UtcNow);
        }
        if (name == "瓦雷莎") record.Varesa.Reset();
        record.Active = record.ReadyObserved = record.TrialAttempted = record.SprintStarted = false;
        record.LastAnastasyaSprintTick = null;
        ResetLiveCd(record);
        relay.CdProbe.Invalidate();
    }

    // 一次检查只进行一个动作。接近时主循环逐帧调用，精细操作入口则等待相同状态机完成。
    internal async Task<bool> AdvanceTeapotStopAsync(TeapotTravelStopState state, Avatar? avatar, ImageRegion frame,
        long frameTick, CancellationToken token, bool allowSwitch, TeapotHurryOnState? point = null, TeapotFooting? observed = null,
        Action? resumeWalking = null)
    {
        token.ThrowIfCancellationRequested();
        // 精细操作复核期间也可能进入附身，此时直接结束赶路复核，不发送落地、下车或换人输入。
        if (IsPossessed(frame)) return true;
        var footing = observed ?? await ReadTeapotFootingAsync(avatar, state, frame, token);
        long now = Environment.TickCount64;
        if (!ContinuousTravelDecisions.FreshArrivalFrame(frameTick, now))
        {
            footing = TeapotFooting.Unknown;
            avatar = null;
        }
        token.ThrowIfCancellationRequested();
        string? name = avatar is { } && TeapotRelayDecisions.Supported(avatar.Name) ? avatar.Name : null;
        string? previous = state.Role;
        if (name != null && previous != null && previous != name) ForgetStoppedTeapotTravel(previous, point);
        var step = state.Observe(footing, frameTick, now, allowSwitch, name);
        if (step == TeapotTravelStopStep.Wait && state.CanResumeWalkingReview && state.CanMoveDuringReview(footing, step))
            resumeWalking?.Invoke();
        if (step == TeapotTravelStopStep.Dismount)
            Logger.LogInformation("自动赶路：{Name} 仍处于技能赶路，尝试按 E 退出并复核", name);
        if (step == TeapotTravelStopStep.Dismount && name == "玛薇卡")
            (_teapotRelay?.Record(name).Mavuika ?? _teapotSoloMavuikaRide).MarkDismount(now);
        if (step == TeapotTravelStopStep.Dismount && name == "玛薇卡" && point != null &&
            point.TryStartExitPulse(keyToken => ApplyStopInputAsync(state, footing, step, keyToken, Task.Delay), token))
            return false;
        await ApplyStopInputAsync(state, footing, step, token, Delay);
        switch (step)
        {
            case TeapotTravelStopStep.Ready:
                ForgetStoppedTeapotTravel(name ?? previous, point);
                if (name == "玛薇卡" && footing == TeapotFooting.Boardable)
                    _teapotRelay?.BoardAccess.Observe(TeapotMavuikaIcon.Boardable, DateTime.UtcNow);
                return true;
            case TeapotTravelStopStep.Land:
                if (!state.NavigationOwnsForward) BrakeTeapotTravel();
                Logger.LogInformation("自动赶路：{Name} 残留空中状态，尝试下落攻击", name);
                InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                break;
            case TeapotTravelStopStep.Brake:
                BrakeTeapotTravel();
                Logger.LogDebug("自动赶路：瓦雷莎 松 W 制动，等待地面状态确认");
                break;
            case TeapotTravelStopStep.Switch:
                BrakeTeapotTravel();
                if (avatar == null) break;
                // 仅普通行走/采集边界允许换人；优先非赶路角色与行走位，下一帧再确认新出战正常移动。
                int.TryParse(PartyConfig.MainAvatarIndex, out var preferred);
                var candidates = avatar.CombatScenes.GetAvatars().Where(a => a.Index != avatar.Index)
                    .OrderBy(a => TeapotRelayDecisions.Supported(a.Name)).ThenByDescending(a => a.Index == preferred);
                foreach (var candidate in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (candidate.TrySwitch(3, needLog: false))
                    {
                        await Delay(100, token);
                        Logger.LogInformation("自动赶路：{Name} 退出未确认，尝试以 {Target} 徒步继续", name, candidate.Name);
                        ForgetStoppedTeapotTravel(name, point);
                        break;
                    }
                }
                break;
            case TeapotTravelStopStep.Failed:
                if (state.NavigationOwnsForward && point != null)
                {
                    Logger.LogWarning("自动赶路：{Name} 退出未确认，结束本次技能复核，保留普通导航", previous);
                    state.ReviewExpired = true;
                    return false;
                }
                BrakeTeapotTravel();
                if (SoloTravelPoint)
                {
                    if (point != null && (point.DirectFight || ContinuousTravelDecisions.PlainPath(CurWaypoint.Item2)))
                    {
                        point.BeginOrdinaryFallback();
                        return false;
                    }
                    throw new TravelPointFailure("赶路角色落地或技能退出未确认");
                }
                throw new RetryException("赶路角色落地/技能退出未确认，恢复后重试路线");
        }
        return false;
    }

    private TeapotTravelDistance.GroundPlan GroundPlan(TeapotHurryOnState point, Waypoint waypoint,
        Waypoint? next, double? nextDistance, string role)
    {
        int start = PartyConfig.GetTeapotDistance(role);
        var span = point.RouteFor(role);
        if (span.HasValue && !(role == "玛薇卡" && next != null && ReferenceEquals(next, point.MavuikaBridgeTarget)))
            return point.TravelDistance.PlanGround(span.Value, role, start);
        return point.TravelDistance.PlanGround(PartyConfig.TravelMode, waypoint, next, nextDistance, role, start,
            RelayTurnTooSharp(waypoint, next, role), point.Bridges(next, role));
    }

    // 接近时收回技能任务。只允许已在前进的普通地面路段边走边复核。
    private async Task<bool> HandleTeapotStoppingFrameAsync(TeapotHurryOnState point, WaypointForTrack waypoint,
        Waypoint? next, double? nextDistance, string originalMove, double distance, bool fresh, ImageRegion frame, long frameTick,
        Point2f position, Point2f? previousPosition, long previousTick, bool allowWalking)
    {
        if (!ProtectTeapotFooting || point.TravelStopReady || point.OrdinaryFallback ||
            point.OrdinaryMoveOnly && point.ApproachAction != TeapotApproachAction.None) return false;
        // 已交接的慢走按下一段规划退出距离，独立慢行仍立即收回残留技能。
        bool groundTravel = TeapotRelayDecisions.GroundTravel(originalMove) || point.CarryWalk;
        if (!point.TravelStopRequested && (!fresh || distance > TeapotTravelDistance.MaxExitDistance &&
            (originalMove != MoveModeEnum.Walk.Code || point.CarryWalk) ||
            TeapotTravelStopDecisions.IsExplicitAirAction(waypoint) || originalMove == MoveModeEnum.Fly.Code || originalMove == MoveModeEnum.Jump.Code)) return false;
        var avatar = ReadStopAvatar(frame);
        // 普通途经点只需继续移动。先收回技能输入，不把游泳或技能失识当成地面或停车成功。
        TeapotFooting? observed = null;
        if (allowWalking && groundTravel && ContinuousTravelDecisions.PlainPath(waypoint) &&
            string.IsNullOrEmpty(waypoint.SyncPointId) && !point.StallMovementPaused && !point.StallCancelling)
        {
            bool reliable = fresh && Bv.IsInMainUi(frame) && !IsPossessed(frame) &&
                point.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _);
            bool swimming = reliable && SwimmingConfirm(frame);
            bool uncertain = false;
            if (reliable && !swimming && point.TravelStopRequested && Bv.GetMotionStatus(frame) == MotionStatus.Normal)
            {
                observed = await ReadTeapotFootingAsync(avatar, point.TravelStop, frame, ct);
                uncertain = observed is TeapotFooting.GroundUncertain or TeapotFooting.Unknown;
            }
            bool repeated = point.TravelStop.IsRepeatedOrdinaryFrame(frameTick, avatar?.Name);
            bool confirmed = point.TravelStop.ObserveOrdinaryMovement(waypoint, avatar?.Name,
                swimming, uncertain, frameTick, point.OrdinaryMoveOnly);
            if (swimming || !point.ReviewingDuringNavigation && (confirmed || point.OrdinaryMoveOnly && (!reliable || uncertain)))
            {
                if (!point.ExitPulsePending) point.RequestHurryStop();
                if (repeated && point.OrdinaryMoveOnly && reliable && ForwardKeyDown()) return false;
                if (!confirmed || point.HurryInputBusy)
                {
                    BrakeWalkingReview(point.TravelStop);
                    return true;
                }
                await point.StopRelayActionAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (!point.OrdinaryMoveOnly)
                {
                    point.ResumeOrdinaryMovement();
                    InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                    Logger.LogInformation("自动赶路：{Reason}，停止技能复核，继续向普通途经点移动，剩余 {Distance:F1}",
                        swimming ? "确认游泳" : "技能图标未确认，已核实普通移动", distance);
                }
                if (distance < point.StopDistance && ForwardKeyDown()) BrakeTeapotTravel();
                if (distance >= point.StopDistance && !ForwardKeyDown())
                {
                    var angle = CameraRotateService.TryRotateToApproach(_rotateTask,
                        Navigation.GetTargetOrientation(waypoint, position), frame);
                    if (angle is not float diff || !float.IsFinite(diff) || Math.Abs(diff) >= 30 ||
                        !point.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _)) return true;
                    ct.ThrowIfCancellationRequested();
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                }
                return false;
            }
            if (point.OrdinaryMoveOnly) point.EndOrdinaryMovement();
        }
        bool entering = !point.TravelStopRequested;
        if (entering)
        {
            if (avatar == null || !TeapotRelayDecisions.Supported(avatar.Name)) return false;
            var plan = groundTravel ? GroundPlan(point, waypoint, next, nextDistance, avatar.Name) : default;
            bool needsExit = groundTravel
                ? point.NeedsGroundExit(plan, avatar.Name, distance, point.StartingTravel)
                : TeapotTravelStopDecisions.NeedsStop(PartyConfig.TravelMode, waypoint, next, nextDistance, distance,
                    RelayTurnTooSharp(waypoint, next, avatar.Name), TeapotTravelStopDecisions.RequiresFineFooting(waypoint, waypoint.CombatScript),
                    avatar.Name, PartyConfig.GetTeapotDistance(avatar.Name));
            if (!needsExit) return false;
            observed ??= await ReadTeapotFootingAsync(avatar, point.TravelStop, frame, ct);
            var record = _teapotRelay?.Record(avatar.Name);
            bool hasTravel = record?.Active == true || point.HurryInputBusy ||
                avatar.Name == "玛薇卡" && (_teapotSoloMavuikaRide.Active || point.MwktiaoIn) ||
                avatar.Name == "瓦雷莎" && (record?.Varesa.HasAttemptOrConfirmed == true || point.LegacyVaresa.HasAttemptOrConfirmed);
            // 单纯出战的瓦雷莎没有疾冲记录时，不在每个路点重复松 W。
            if (observed is not (TeapotFooting.Airborne or TeapotFooting.ActiveSkill) && !hasTravel) return false;
            point.PendingGroundSwitch = null;
            point.TravelStopRequested = true;
            point.TravelStop.NavigationOwnsForward = allowWalking &&
                TeapotTravelStopState.CanReviewDuringNavigation(waypoint, originalMove, avatar.Name);
            point.HurryOnLogo = false;
            point.SuppressOrdinarySprint();
            if (plan.Span is { } span)
                Logger.LogDebug("连续赶路：{Name} 准备退出，原因 {Reason}，本点余程 {Distance:F1}，到边界 {Total:F1}，制动距离 {Exit:F1}",
                    avatar.Name, span.End, distance, plan.Remaining(distance), plan.ExitDistance);
            Logger.LogDebug("自动赶路：{Name} 进入停车确认区，剩余距离 {Distance:F1}，模式 {Mode}，当前 {Current}/{Action}/{Move}，下一点 {Next}/{NextAction}/{NextMove}，间距 {Gap:F1}，急转 {Sharp}",
                avatar.Name, distance, PartyConfig.TravelMode, waypoint.Type, waypoint.Action, originalMove,
                next?.Type, next?.Action, next?.MoveMode, nextDistance, RelayTurnTooSharp(waypoint, next, avatar.Name));
        }
        var state = point.TravelStop;
        // 复核中的 E 属于当前停车动作，不能被下一帧当成旧赶路动作撤销。
        if (!point.ExitPulsePending) point.RequestHurryStop();
        if (point.ReviewingDuringNavigation)
        {
            // 不在这里接管 W、转向或到点。即使技能仍在收尾，也让主循环走完本帧。
            if (entering)
            {
                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                Logger.LogDebug("自动赶路：{Name} 退出复核与寻路并行，剩余 {Distance:F1}", avatar!.Name, distance);
            }
            if (!fresh || point.HurryInputBusy || state.ReviewExpired) return false;
            await point.StopRelayActionAsync(ct);
            if (await AdvanceTeapotStopAsync(state, avatar, frame, frameTick, ct, allowSwitch: false, point: point, observed: observed))
            {
                point.TravelStopReady = true;
                point.ConfirmTravelStopped();
                point.MwktiaoIn = false;
                if (TeapotRelayDecisions.CanRestoreApproachSprint(PartyConfig.TravelMode, waypoint, originalMove, true, false))
                    point.RestoreOrdinarySprint();
                Logger.LogInformation("自动赶路：{Name} 停车状态已确认，继续定位", state.Role ?? avatar?.Name);
            }
            return false;
        }
        bool CanWalk(out float? angle)
        {
            bool eligible = allowWalking && fresh && !point.StallMovementPaused && !point.StallCancelling &&
                !point.IsFlyingIn && !point.MavuikaRouteFlightBusy &&
                avatar?.Name is "玛薇卡" or "希诺宁" or TeapotRelayDecisions.Anastasya && ContinuousForwardFrameSafe(frame);
            angle = eligible ? CameraRotateService.TryRotateToApproach(_rotateTask,
                Navigation.GetTargetOrientation(waypoint, position), frame, TeapotTravelStopState.SteeringLimit(distance)) : null;
            if (!eligible || !point.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _)) return false;
            return !entering && !state.Walking
                ? state.TryResumeWalkingReview(waypoint, originalMove, position, distance, frameTick, angle)
                : state.CanKeepWalking(entering, avatar?.Name, waypoint, originalMove, position, distance, frameTick, angle, previousPosition, previousTick);
        }
        void ResumeWalking()
        {
            if (avatar?.Name != "玛薇卡" || !CanWalk(out _)) return;
            ct.ThrowIfCancellationRequested();
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
            Logger.LogDebug("自动赶路：玛薇卡 下车复核中恢复 W，剩余距离 {Distance:F1}", distance);
        }
        if (entering || state.Walking)
        {
            float? angle = null;
            if (!ForwardKeyDown() || !CanWalk(out angle))
            {
                if (state.Walking)
                    Logger.LogDebug("自动赶路：{Name} 复核中松 W，剩余距离 {Distance:F1}，方向偏差 {Angle:F1}，定位有效 {Fresh}",
                        state.Role, distance, angle, fresh);
                BrakeWalkingReview(state);
            }
            else if (entering)
            {
                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                Logger.LogDebug("自动赶路：{Name} 保持 W 边走边复核，剩余距离 {Distance:F1}", avatar!.Name, distance);
            }
        }
        else if (ForwardKeyDown() || InputHub.Foreground.IsKeyDown(GIActions.SprintMouse.ToActionKey().ToVK()))
            BrakeTeapotTravel();
        if (point.HurryInputBusy) return true;
        await point.StopRelayActionAsync(ct);
        if (!await AdvanceTeapotStopAsync(state, avatar, frame, frameTick, ct,
                allowSwitch: waypoint.Action != ActionEnum.CombatScript.Code, point: point, observed: observed,
                resumeWalking: ResumeWalking)) return true;
        bool walking = state.Walking;
        state.StopWalking();
        point.TravelStopReady = true;
        point.MwktiaoIn = false;
        if (point.ApproachAction != TeapotApproachAction.None) point.SuppressOrdinarySprint();
        else if (TeapotRelayDecisions.CanRestoreApproachSprint(PartyConfig.TravelMode, waypoint, originalMove, true, false))
            point.RestoreOrdinarySprint();
        Logger.LogInformation("自动赶路：{Name} 停车状态已确认，继续定位", state.Role ?? avatar?.Name ?? "普通行走");
        // 复核完成的独立帧已包含当前位置，近点直接交给到点判断；仍需前进则先核对朝向。
        if (!allowWalking || !fresh || !point.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _)) return true;
        bool safe = walking || ContinuousForwardFrameSafe(frame) && avatar?.Name == state.Role;
        if (safe && !walking && distance >= point.StopDistance)
        {
            // 这里只读朝向，实际转向仍由主循环负责，避免同一帧重复转动。
            float? diff = CameraRotateService.TryRotateToApproach(_rotateTask, Navigation.GetTargetOrientation(waypoint, position), frame, 0);
            safe = diff is float angle && Math.Abs(angle) < 15 && point.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _);
        }
        return !ContinueAfterGroundReview(point, walking, distance, safe);
    }

    internal static bool ContinueAfterGroundReview(TeapotHurryOnState point, bool walking, double distance, bool safeFrame)
    {
        if (!point.TravelStopReady || !point.CanResumeForward || !safeFrame) return false;
        if (!walking && (point.TravelStop.Role == null || point.ApproachAction != TeapotApproachAction.None ||
            point.TravelStop.NeedsReposition && point.TravelStop.Role == "瓦雷莎")) return false;
        point.ConfirmTravelStopped();
        if (!walking && distance >= point.StopDistance && !ForwardKeyDown())
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
        return true;
    }

    private async Task<bool> TryLandMavuikaOnRouteAsync(WaypointForTrack waypoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using (var initial = CaptureToRectArea())
        {
            if (IsPossessed(initial)) return true;
            if (ReadStopAvatar(initial)?.Name != "玛薇卡") return false;
        }
        // 原路线明确要求的收翼和开翼只执行一次，画面短暂失识时仅复核，不重放该动作。
        if (await Handler.StopFlyingHandler.PrepareDescentAsync(token, waypoint))
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                using var ready = CaptureToRectArea();
                if (IsPossessed(ready)) return true;
                if (ReadStopAvatar(ready)?.Name == "玛薇卡") break;
                if (attempt >= 4)
                {
                    if (SoloTravelPoint) throw new TravelPointFailure("下落攻击前未确认玛薇卡出战");
                    throw new RetryException("下落攻击前未确认玛薇卡出战，重新核对路线");
                }
                await Delay(100, token);
            }
        }
        token.ThrowIfCancellationRequested();
        InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
        var state = TeapotTravelStopState.AfterMavuikaPlunge(Environment.TickCount64);
        Logger.LogInformation("动作：下落攻击，等待玛薇卡落地确认");
        while (true)
        {
            await Delay(100, token);
            using var frame = CaptureToRectArea();
            if (IsPossessed(frame)) return true;
            long tick = ArrivalFrameTick(frame);
            var footing = TeapotFooting.Unknown;
            var role = ReadStopAvatar(frame)?.Name;
            if (role == "玛薇卡" && !SwimmingConfirm(frame))
                footing = Bv.GetMotionStatus(frame) switch
                {
                    MotionStatus.Fly => TeapotFooting.Airborne,
                    MotionStatus.Normal => TeapotFooting.Ground,
                    _ => TeapotFooting.Unknown
                };
            token.ThrowIfCancellationRequested();
            switch (state.Observe(footing, tick, Environment.TickCount64, false, role))
            {
                case TeapotTravelStopStep.Land:
                    Logger.LogInformation("动作：玛薇卡持续在空中，补一次下落攻击");
                    InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                    break;
                case TeapotTravelStopStep.Ready:
                    Logger.LogInformation("动作：下落攻击 结束，玛薇卡落地已确认");
                    return true;
                case TeapotTravelStopStep.Failed:
                    return await RecoverRouteLandingAsync(waypoint, token);
            }
        }
    }

    private async Task<bool> RecoverRouteLandingAsync(WaypointForTrack waypoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Logger.LogWarning("动作：下落攻击后未确认落地，原地复核出战角色、地面状态和位置");
        BrakeTeapotTravel();
        // 路点仅作搜索锚点，不作为已到达的证据。联机沿用当前路线定位，禁止用缓存或传送坐标兜底。
        var scope = GetRoutePositionScope(waypoint) ?? new TrustedMiniMapPosition(waypoint, new Point2f((float)waypoint.X, (float)waypoint.Y));
        var recovery = new TeapotLandingRecovery(Environment.TickCount64);
        while (true)
        {
            await Delay(100, token);
            await CheckMovementInterruptionAsync(isPoint: true);
            token.ThrowIfCancellationRequested();
            using var frame = CaptureToRectArea();
            long tick = ArrivalFrameTick(frame);
            var role = ReadStopAvatar(frame)?.Name;
            var footing = TeapotFooting.Unknown;
            Point2f position = default;
            if (role != null && !IsPossessed(frame) && !SwimmingConfirm(frame))
            {
                footing = Bv.GetMotionStatus(frame) switch
                {
                    MotionStatus.Fly => TeapotFooting.Airborne,
                    MotionStatus.Normal => TeapotFooting.Ground,
                    _ => TeapotFooting.Unknown
                };
                if (footing == TeapotFooting.Ground)
                    position = scope.Read(frame, allowGlobal: false, token: token);
            }
            token.ThrowIfCancellationRequested();
            switch (recovery.Observe(role, footing, position, tick, Environment.TickCount64))
            {
                case TeapotTravelStopStep.Land:
                    Logger.LogInformation("动作：原地复核确认 {Role} 仍在空中，尝试下落攻击", role);
                    InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                    break;
                case TeapotTravelStopStep.Ready:
                    prePosition = position;
                    _prePositionUpdateTime = DateTime.UtcNow;
                    _prePositionMapKey = $"{waypoint.MapName}|{waypoint.MapMatchMethod}";
                    Logger.LogInformation("动作：原地复核确认 {Role} 已落地，位置 ({X:F1},{Y:F1})，继续当前路线", role, position.X, position.Y);
                    return true;
                case TeapotTravelStopStep.Failed:
                    var reason = $"原地复核仍未确认落地，出战 {role ?? "未知"}，状态 {footing}，定位有效 {TrustedMiniMapPosition.IsValid(position)}";
                    if (SoloTravelPoint) throw new TravelPointFailure(reason);
                    throw new RetryException($"{reason}，重试路线");
            }
        }
    }

    // 精确接近和精细动作边界共用；即使上一点报告结束，也不直接信任旧缓存。
    private async Task<bool> EnsureTeapotFootingAsync(CancellationToken token, bool allowSwitch)
    {
        if (!ProtectTeapotFooting) return false;
        ReleaseContinuousForwardHandoff();
        await DrainContinuousForwardCleanupAsync();
        var state = new TeapotTravelStopState();
        using var initial = CaptureToRectArea();
        if (IsPossessed(initial)) return false;
        long initialTick = ArrivalFrameTick(initial);
        var avatar = ReadStopAvatar(initial);
        var initialState = await ReadTeapotFootingAsync(avatar, state, initial, token);
        if (initialState == TeapotFooting.OtherRole) return false;
        bool recoveryNeeded = initialState is not (TeapotFooting.Ground or TeapotFooting.Boardable or TeapotFooting.BrakeRequired) ||
            initialState == TeapotFooting.BrakeRequired && (ForwardKeyDown() || _teapotRelay?.Record("瓦雷莎").Varesa.DashConfirmed == true ||
                _relayActionPoint?.LegacyVaresa.DashConfirmed == true);
        BrakeTeapotTravel();
        if (await AdvanceTeapotStopAsync(state, avatar, initial, initialTick, token, allowSwitch, observed: initialState)) return false;
        while (true)
        {
            await Delay(100, token);
            using var frame = CaptureToRectArea();
            if (await AdvanceTeapotStopAsync(state, ReadStopAvatar(frame), frame, ArrivalFrameTick(frame), token, allowSwitch))
                return recoveryNeeded || state.NeedsReposition;
        }
    }
}
