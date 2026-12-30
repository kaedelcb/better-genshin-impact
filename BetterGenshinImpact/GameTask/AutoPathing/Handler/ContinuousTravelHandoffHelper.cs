using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

public partial class PathExecutor
{
    private readonly ContinuousTravelHandoff _continuousForwardHandoff = new();
    private readonly ContinuousArrivalFrameClock _continuousArrivalFrameClock = new();
    private Task _continuousForwardCleanup = Task.CompletedTask;
    private long ArrivalFrameTick(ImageRegion frame) => _continuousArrivalFrameClock.Observe(frame.CaptureFrameIdentity, Environment.TickCount64);

    private bool ContinuousTeapot => !PartyConfig.UseNewHurrySystem && PartyConfig.TravelMode == "连续赶路";
    private static bool ForwardKeyDown() => InputHub.Foreground.IsKeyDown(GIActions.MoveForward.ToActionKey().ToVK());

    // 同步入口先撤销前进、请求取消；真正的等待和动作边界再等待旧输入所有者收尾。
    private void ReleaseContinuousForwardHandoff()
    {
        if (!_continuousForwardHandoff.Pending) return;
        var owner = _continuousForwardHandoff.StartupOwner;
        _continuousForwardHandoff.Clear();
        var relay = _teapotRelay;
        relay?.CdProbe.Invalidate();
        if (owner != null)
        {
            owner.KeepForwardOnDispose = owner.KeepStartupOnDispose = false;
            if (ReferenceEquals(_relayActionPoint, owner)) _relayActionPoint = null;
            owner.RequestHurryStop();
            _continuousForwardCleanup = FinishAbandonedStartupAsync(_continuousForwardCleanup, owner, relay);
        }
        else if (relay?.LastActive == "瓦雷莎") ResetVaresaTravel(relay.Record("瓦雷莎"));
        InputHub.ReleaseRouteInput(() => InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp));
    }

    private static async Task FinishAbandonedStartupAsync(Task previous, TeapotHurryOnState owner, TeapotRelayState? relay)
    {
        try { await previous; }
        finally
        {
            try { await owner.DisposeAsync(); }
            finally { if (relay?.LastActive == "瓦雷莎") ResetVaresaTravel(relay.Record("瓦雷莎")); }
        }
    }

    private async Task DrainContinuousForwardCleanupAsync()
    {
        var cleanup = _continuousForwardCleanup;
        _continuousForwardCleanup = Task.CompletedTask;
        await cleanup;
    }

    private async Task<bool> SettleStoppedContinuousInputAsync(TeapotHurryOnState point)
    {
        if ((!point.ContinuousGroundMovement && !point.LegacyVaresaStartupOwned) ||
            (!point.StallCancelling && !point.RelayStartupActionOwned && !point.HurryInputBusy) || ForwardKeyDown()) return false;
        point.RequestHurryStop();
        await point.StopRelayActionAsync(ct);
        point.StallCancelling = false;
        point.StallSuppressSprint = point.StallMovementPaused;
        ForgetVaresaDashAfterStop(point, _teapotRelay);
        return true;
    }

    // W 已松开就不能继续继承瓦雷莎疾冲，即使夜魂条仍在；正在确认施放的后台任务仍由原所有权收尾。
    private static void ForgetVaresaDashAfterStop(TeapotHurryOnState point, TeapotRelayState? relay)
    {
        if (point.LegacyVaresa.HasAttemptOrConfirmed && !point.LegacyVaresaStartupOwned)
        {
            point.LegacyVaresa.Reset();
            point.LegacyVaresaMissingFrames = 0;
        }
        if (relay?.LastActive == "瓦雷莎" && !point.RelayStartupActionOwned && point.SoloAction.IsCompletedSuccessfully &&
            relay.Record("瓦雷莎").Varesa.HasAttemptOrConfirmed)
            ResetVaresaTravel(relay.Record("瓦雷莎"));
    }

    private void StopContinuousMovementForRecovery()
    {
        if (_relayActionPoint is not { MovementEnded: false } point || !ContinuousTeapot) return;
        if (point.ContinuousGroundMovement || point.LegacyVaresa.HasAttemptOrConfirmed ||
            _teapotRelay?.LastActive == "瓦雷莎" && _teapotRelay.Record("瓦雷莎").Varesa.HasAttemptOrConfirmed)
            StopUntrustedMovement();
    }

    private async Task<ImageRegion> CaptureContinuousForwardFrameAsync(TrustedMiniMapPosition scope, bool claimed)
    {
        Action stop = claimed ? StopUntrustedMovement : ReleaseContinuousForwardHandoff;
        for (int retry = 0; ; retry++)
        {
            var frame = CaptureToRectArea(stop);
            if (!ForwardKeyDown() || !scope.IsRepeatedFrame(frame.CaptureFrameIdentity) || retry >= 2)
            {
                if (scope.IsRepeatedFrame(frame.CaptureFrameIdentity)) stop();
                return frame;
            }
            frame.Dispose();
            await Task.Delay(50, ct); // 只在 WGC 重复帧时等新帧，同时保持 W。
        }
    }

    private bool ContinuousForwardFrameSafe(ImageRegion frame) => Bv.IsInMainUi(frame) &&
        Bv.GetMotionStatus(frame) == MotionStatus.Normal && !SwimmingConfirm(frame) && !CannotUseHurryConfirm(frame);

    private bool ContinuousEntryFrameSafe(ImageRegion frame)
    {
        if (!ContinuousForwardFrameSafe(frame)) return false;
        var expected = _continuousForwardHandoff.ActiveAvatar;
        if (expected == "玛薇卡" && _continuousForwardHandoff.StartupOwner == null)
            return _combatScenes?.SelectAvatar(expected) is { } rider && rider.IsActive(frame) &&
                ReadTeapotMavuikaIcon(frame) == TeapotMavuikaIcon.Riding;
        if (_continuousForwardHandoff.StartupOwner != null || _continuousForwardHandoff.LegacyVaresa != null)
            return expected != null && _combatScenes?.SelectAvatar(expected) is { } avatar && avatar.IsActive(frame);
        return true;
    }

    private static bool SamePositionSpace(WaypointForTrack a, WaypointForTrack b) => ContinuousGroundRoute.SameSpace(a, b);

    private bool HasTravelSync(int index) => MultiplayerCoordinator != null &&
        _wpIdxToSyncIdCache?.TryGetValue(index, out var sync) == true && sync != null;

    private void PrepareGroundRoute(TeapotHurryOnState point, WaypointForTrack current, bool allowHandoff)
    {
        var points = CurWaypoints.Item2;
        int index = CurWaypoint.Item1;
        if (points == null || index < 0 || index >= points.Count || !ReferenceEquals(points[index], current)) return;
        if (!allowHandoff)
        {
            point.GroundRoute = point.MavuikaRoute = new(0, 0, ContinuousGroundRoute.Boundary.Sync, 0);
            return;
        }
        point.GroundRoute = ContinuousGroundRoute.LookAhead(points, index, null, HasTravelSync);
        point.MavuikaRoute = ContinuousGroundRoute.LookAhead(points, index, "玛薇卡", HasTravelSync);
    }

    // 方位点的坐标不是移动目标。只预看兼容方位后的实际移动点。
    private WaypointForTrack? ContinuousMovementTarget(IReadOnlyList<WaypointForTrack> points, int index)
    {
        if (!ContinuousTeapot || index + 1 >= points.Count) return null;
        var current = points[index];
        var next = points[index + 1];
        if (!SamePositionSpace(current, next) || HasTravelSync(index + 1)) return null;
        if (ContinuousGroundRoute.CanEnter(next)) return next;
        if (!ContinuousTravelDecisions.PlainOrientation(next) || index + 2 >= points.Count || HasTravelSync(index + 2)) return null;
        var target = points[index + 2];
        return ContinuousGroundRoute.CanEnter(target) && SamePositionSpace(current, target) ? target : null;
    }

    private Waypoint? PreviousMovementWaypoint()
    {
        var points = CurWaypoints.Item2;
        if (points == null) return null;
        for (int i = Math.Min(CurWaypoint.Item1 - 1, points.Count - 1); i >= 0; i--)
        {
            var point = points[i];
            if (point.Type != WaypointType.Orientation.Code && point.Type != WaypointType.ActionOnly.Code) return point;
        }
        return null;
    }

    // 真实疾冲可能已结束但夜魂条仍在。只在已确认 E 消耗、实际拥有当前出战角色且 W 连续的地面路段，
    // 复用主循环的新鲜坐标连续观察速度。后台启动所有者尚未收尾时不竞争修改其确认状态。
    private bool ObserveVaresaMovement(TeapotRelayState? relay, TeapotHurryOnState point, ImageRegion frame,
        Point2f position, long frameTick, bool fresh, bool groundTravel)
    {
        if ((!point.StallManaged && relay == null) || point.RelayStartupActionOwned || !point.SoloAction.IsCompletedSuccessfully) return false;
        if ((relay?.LastActive ?? _hurryOnAvatar) != "瓦雷莎") return false;
        var record = relay?.Record("瓦雷莎");
        var state = record?.Varesa ?? point.LegacyVaresa;
        if (!state.DashConfirmed) return false;
        bool reliable = fresh && !point.StallSuppressSprint && !point.StallCancelling && !point.StallMovementPaused &&
            ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64) && ForwardKeyDown() &&
            _combatScenes?.SelectAvatar("瓦雷莎") is { } varesa && varesa.IsActive(frame) && groundTravel && ContinuousForwardFrameSafe(frame);
        if (!state.ObserveMovement(position.X, position.Y, frameTick, reliable)) return false;
        Logger.LogInformation("自动赶路：瓦雷莎 同向位移连续降速（{Speed:F1}/{Reference:F1}），短暂松 W 确认退出并恢复普通移动",
            state.CurrentSpeed, state.ReferenceSpeed);
        // 降速是证据而非绝对图标判定；先实际松 W 确保疾冲终止，300ms 后恢复正常路线冲刺。
        // 不在寻路帧 await 刹车，主循环按现有时间边界继续定位/转向。
        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        point.SuppressOrdinarySprint();
        point.StallPauseUntil = Environment.TickCount64 + 300;
        point.StallSuppressSprint = true;
        if (record != null)
        {
            ResetVaresaTravel(record);
            ResetLiveCd(record);
            record.ProbeAfter = DateTime.MinValue;
        }
        else
        {
            state.Reset();
            point.LegacyVaresaMissingFrames = 0;
            // 接近时是否允许冲刺由下方旧单角色接近规则决定；不要绕过精确节点保护。
            point.SprintMouseLogo = false;
        }
        return true;
    }

    // 每次提前到达都复核本帧真实出战和赶路态，不使用接力 Active、冷却记录或启动宽限作为速度证据。
    private string? ReadContinuousActiveSkill(TeapotRelayState? relay, TeapotHurryOnState point, ImageRegion frame, long frameTick)
    {
        string? name = relay?.LastActive ?? (point.StallManaged || point.ManagedMavuika ? _hurryOnAvatar : null);
        if (!TeapotRelayDecisions.Supported(name) || _combatScenes?.SelectAvatar(name!) is not { } avatar || !avatar.IsActive(frame)) return null;
        if (name == "瓦雷莎")
        {
            // 背景动作仍在写确认状态时，不用它为旧画面增加提前到达距离。
            if (point.RelayStartupActionOwned && !point.SoloAction.IsCompletedSuccessfully) return null;
            bool bar = VaresaBarVisible(frame);
            var state = relay != null ? relay.Record(name).Varesa : point.LegacyVaresa;
            // 先复核旧单角色迟到的充能消耗，再判断半径；不以切人后的夜魂条直接推断疾冲。
            if (relay == null && state.HasAttemptOrConfirmed)
            {
                bool wasConfirmed = state.DashConfirmed;
                state.Observe(state.DashConfirmed ? default : ReadTeapotVaresaCharges(frame), bar, frameTick);
                if (!wasConfirmed && state.DashConfirmed) avatar.LastSkillTime = DateTime.UtcNow;
            }
            return ContinuousTravelDecisions.ConfirmedTravelRole(name, true, bar, state.ConfirmedForFrame(bar, frameTick));
        }
        // 交接发生在接力调度前，不能用切人后的第一帧箭头扩大到达半径。
        if (name == "玛薇卡" && !(relay?.Record(name).Mavuika ?? _teapotSoloMavuikaRide).Active) return null;
        return ContinuousTravelDecisions.ConfirmedTravelRole(name, true, IsTeapotTravelActiveByFrame(avatar, frame));
    }

    private bool TryPrepareContinuousForwardHandoff(TeapotRelayState? relay, TeapotHurryOnState point,
        WaypointForTrack waypoint, Waypoint? next, WaypointForTrack? movementTarget, Point2f position,
        Point2f? lastFresh, ImageRegion frame, bool allowBoundary, bool fresh, bool yellowBlood, bool sprinting, long priorSampleTick,
        long frameTick, out double? arrivalRadius)
    {
        arrivalRadius = null;
        bool airBridge = point.MavuikaBridgeTarget != null && ReferenceEquals(point.MavuikaBridgeTarget, movementTarget);
        if (!allowBoundary || !fresh || yellowBlood || !ContinuousTeapot || movementTarget == null || next is not WaypointForTrack track ||
            point.StallCancelling || point.StallSuppressSprint || point.StallMovementPaused || point.HurryOnIn ||
            point.IsFlyingIn || point.MwktiaoIn || ct.IsCancellationRequested ||
            (!airBridge && !ContinuousTravelDecisions.PlainPath(waypoint)) || !SamePositionSpace(waypoint, track) || !SamePositionSpace(waypoint, movementTarget)) return false;
        var previous = PreviousMovementWaypoint();
        // 绝大多数帧离节点还远，无须额外检查角色图标、运动状态或按键。
        if (!ContinuousTravelDecisions.Reached(waypoint, previous, position, lastFresh, ContinuousTravelDecisions.MaxArrivalRadius(PartyConfig)) ||
            !ForwardKeyDown() || !ContinuousForwardFrameSafe(frame)) return false;
        if (ContinuousTravelDecisions.PlainOrientation(track) &&
            !ContinuousTravelDecisions.OrientationCompatible(position, track, movementTarget)) return false;
        var observedSkill = ReadContinuousActiveSkill(relay, point, frame, frameTick);
        // 定位/网络等真实等待耗时过长时，旧画面只供保守的移动安全判断，不授予技能加大的半径。
        var skill = ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64) ? observedSkill : null;
        var angle = ContinuousTravelDecisions.ActualTurnAngle(previous, waypoint, movementTarget, position, lastFresh);
        sprinting |= InputHub.Foreground.IsKeyDown(GIActions.SprintMouse.ToActionKey().ToVK());
        string? ownerName = point.GroundStartupRole ?? relay?.LastActive ?? (point.LegacyVaresaStartupOwned ? "瓦雷莎" : null);
        string? travelRole = skill ?? (point.HurryInputBusy || point.SkillTravelActive ? ownerName ?? _hurryOnAvatar : null);
        bool compatibleSkill = TeapotRelayDecisions.GroundTravel(waypoint.MoveMode) && TeapotRelayDecisions.GroundTravel(movementTarget.MoveMode);
        if (!airBridge && point.RouteFor(travelRole) is { Points: 0 } && !point.Bridges(movementTarget, travelRole)) return false;
        // 慢走可继承已确认的技能，不能跨点继续待执行的启动动作或未确认的疾冲。
        if (airBridge && (skill != "玛薇卡" || point.HurryInputBusy || point.TravelStopRequested ||
                ContinuousTravelDecisions.TurnTooSharp(angle, skill))) return false;
        bool carrySkill = compatibleSkill || point.Bridges(movementTarget, skill) || TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, movementTarget,
            Navigation.GetDistance(waypoint, new Point2f((float)movementTarget.X, (float)movementTarget.Y)));
        bool varesaMayStillTravel = relay?.LastActive == "瓦雷莎" && relay.Record("瓦雷莎").Varesa.DashConfirmed ||
            point.LegacyVaresa.DashConfirmed || point.LegacyVaresa.AwaitingStart(Environment.TickCount64);
        if (!compatibleSkill && (point.RelayStartupActionOwned && !point.Bridges(movementTarget, ownerName) ||
            varesaMayStillTravel && skill != "瓦雷莎" && !point.RelayStartupActionOwned ||
            observedSkill != null && (!carrySkill || skill == null))) return false;
        if (!airBridge && !ContinuousTravelDecisions.CanCarry(PartyConfig.TravelMode, waypoint, track, movementTarget, true, true,
                ContinuousTravelDecisions.TurnTooSharp(angle, travelRole))) return false;
        bool transferStartup = point.CanTransferStartup && (compatibleSkill || point.Bridges(movementTarget, ownerName)) && !point.RelayApproaching && ownerName != null &&
            _combatScenes?.SelectAvatar(ownerName) is { } ownerAvatar && ownerAvatar.IsActive(frame);
        if ((point.LegacyVaresaStartupOwned || point.GroundStartupRole != null) && !transferStartup) return false; // 无法继承施放证据时收回输入。
        // 只允许可迁移启动动作跨点；旧玛薇卡跳飞/移动脉冲须收回，不把旧路点的决策带入新路点。
        if (point.HurryInputBusy && !transferStartup && (!point.RelayManaged && !point.StallManaged || !compatibleSkill)) return false;
        arrivalRadius = ContinuousTravelDecisions.ArrivalRadius(PartyConfig, skill, sprinting, previous, waypoint, movementTarget, angle);
        if (!ContinuousTravelDecisions.Reached(waypoint, previous, position, lastFresh, arrivalRadius.Value)) return false;

        // 即使首次施放的充能消耗尚未刷新，只要身份、W 和技能路段仍连续，就保留这份待确认记录。
        var legacy = relay == null && (compatibleSkill || carrySkill && skill == "瓦雷莎") && point.LegacyVaresa.HasAttemptOrConfirmed &&
            _combatScenes?.SelectAvatar("瓦雷莎") is { } varesa && varesa.IsActive(frame) ? point.LegacyVaresa : null;
        _continuousForwardHandoff.Arm(track, legacy, transferStartup ? point : null,
            airBridge || skill == "玛薇卡" && point.Bridges(movementTarget, skill) ? "玛薇卡" :
            transferStartup ? ownerName : legacy != null ? "瓦雷莎" : null,
            lastFresh, position, lastFresh.HasValue ? priorSampleTick : frameTick,
            sprinting && observedSkill == null && !point.RelayStartupActionOwned); // 不把旧技能冲刺当作下一点的普通冲刺证据。
        point.KeepForwardOnDispose = true;
        point.KeepStartupOnDispose = transferStartup;
        point.TravelDistance.Invalidate(); // 旧路点已到达，允许迁移的动作也必须等待新路点测距。
        if (!transferStartup && point.HurryInputBusy) point.RequestHurryStop();
        var route = point.RouteFor(travelRole);
        Logger.LogDebug("自动赶路：{Name} 连续途经点交接，保持 W，到达半径 {Radius:F1}，路点 {Point}，转角 {Angle:F1}，后续路程 {Ahead:F1}",
            skill ?? "普通移动", arrivalRadius.Value, CurWaypoint.Item1 + 1, angle, route?.Ahead);
        return true;
    }

    private bool CanClaimContinuousForwardAtEntry(WaypointForTrack waypoint, bool isPoint, bool moveBeforeMainAvatarConfirmation)
    {
        if (!_continuousForwardHandoff.Pending) return false;
        if (isPoint && !moveBeforeMainAvatarConfirmation && !ct.IsCancellationRequested && ContinuousTeapot &&
            (ContinuousGroundRoute.CanEnter(waypoint) || _continuousForwardHandoff.ActiveAvatar == "玛薇卡" &&
                (waypoint.MoveMode == MoveModeEnum.Jump.Code || waypoint.MoveMode == MoveModeEnum.Fly.Code && _MwkFly)) &&
            _continuousForwardHandoff.Matches(waypoint) && ForwardKeyDown()) return true;
        ReleaseContinuousForwardHandoff();
        return false;
    }

    private async Task<bool> TryPassContinuousOrientationAsync(WaypointForTrack waypoint, Waypoint? next, bool safeBoundary)
    {
        if (!_continuousForwardHandoff.Matches(waypoint)) return false;
        if (ct.IsCancellationRequested)
        {
            ReleaseContinuousForwardHandoff();
            await DrainContinuousForwardCleanupAsync();
            ct.ThrowIfCancellationRequested();
        }
        if (safeBoundary && ContinuousTeapot && ContinuousTravelDecisions.PlainOrientation(waypoint) &&
            next is WaypointForTrack track && ContinuousGroundRoute.CanEnter(track) && !HasTravelSync(CurWaypoint.Item1 + 1) &&
            SamePositionSpace(waypoint, track) && ForwardKeyDown())
        {
            var scope = GetRoutePositionScope(waypoint);
            using var frame = scope != null ? await CaptureContinuousForwardFrameAsync(scope, claimed: false) : CaptureToRectArea(ReleaseContinuousForwardHandoff);
            long frameTick = ArrivalFrameTick(frame);
            if (_continuousForwardHandoff.Pending && ContinuousEntryFrameSafe(frame))
            {
                bool matched = false;
                var (position, elapsed) = scope == null
                    ? await GetPositionAndTime(frame, waypoint, observeMatch: value => matched = value)
                    : await ReadTrustedMovementAsync(scope, frame, waypoint, true, null);
                if (_continuousForwardHandoff.Pending && ForwardKeyDown() && elapsed == 0 && (scope != null || matched) &&
                    TrustedMiniMapPosition.IsValid(position) && ContinuousTravelDecisions.OrientationCompatible(position, waypoint, track))
                {
                    ct.ThrowIfCancellationRequested();
                    float limit = _relayActionPoint is { } prior && ReadContinuousActiveSkill(_teapotRelay, prior, frame, frameTick) == "玛薇卡" ? 60 : 90;
                    var diff = CameraRotateService.TryRotateToApproach(_rotateTask, Navigation.GetTargetOrientation(waypoint, position), frame, limit);
                    if (diff.HasValue && Math.Abs(diff.Value) < limit && _continuousForwardHandoff.Retarget(waypoint, track))
                    {
                        Logger.LogDebug("自动赶路：无动作方位点连续转向，保持 W");
                        return true;
                    }
                }
            }
        }
        ReleaseContinuousForwardHandoff();
        await DrainContinuousForwardCleanupAsync();
        return false;
    }

    private bool KeepLegacyGroundSkill(TeapotHurryOnState point, Avatar avatar, ImageRegion frame,
        WaypointForTrack waypoint, Waypoint? next, double? nextDistance, double distance, string originalMove, long frameTick)
    {
        if (ContinuousTeapot && point.StallManaged && avatar.Name == "玛薇卡" && next?.MoveMode == MoveModeEnum.Walk.Code &&
            (!point.Bridges(next, avatar.Name) && !TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, next, nextDistance) || RelayTurnTooSharp(waypoint, next, avatar.Name)) &&
            GroundPlan(point, waypoint, next, nextDistance, avatar.Name).NeedsExit(distance, point.StartingTravel) && avatar.IsActive(frame))
        {
            if (point.HurryInputBusy)
            {
                point.RequestHurryStop();
                point.StallCancelling = point.StallSuppressSprint = true;
                return true;
            }
            if (!point.SoloAction.IsCompletedSuccessfully || !point.MovementAction.IsCompletedSuccessfully) return false;
            if (_teapotSoloMavuikaRide.AwaitingBoardConfirmation(Environment.TickCount64))
            {
                point.SuppressOrdinarySprint();
                return true; // 先等上车确认，不在过渡 CD 中按 E 退出。
            }
            if (_teapotSoloMavuikaRide.FilterTravelIcon(ReadTeapotMavuikaIcon(frame), frameTick) == TeapotMavuikaIcon.Riding)
            {
                if ((DateTime.UtcNow - point.LastElementalSkillTime).TotalMilliseconds >= 500 &&
                    !_teapotSoloMavuikaRide.DismountSettling(frameTick))
                {
                    Logger.LogInformation("自动赶路：玛薇卡 后续步行路段，剩余距离 {Distance:F1}，主动按 E 退出赶路", distance);
                    InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                    _teapotSoloMavuikaRide.MarkDismount(Environment.TickCount64);
                    point.LastElementalSkillTime = DateTime.UtcNow;
                }
                point.HurryOnLogo = point.TrackingLogo = false;
                point.SuppressOrdinarySprint();
                return true;
            }
        }
        if (ContinuousTeapot && point.StallManaged && avatar.Name == "希诺宁" && point.SoloAction.IsCompletedSuccessfully &&
            point.MovementAction.IsCompletedSuccessfully && avatar.IsActive(frame) && IsTeapotTravelActiveByFrame(avatar, frame))
        {
            if (GroundPlan(point, waypoint, next, nextDistance, avatar.Name).NeedsExit(distance))
            {
                // 已确认滑轮态，真实精确靠近或步行需求优先退出，不重复 OCR/长等待。
                if (point.TrackingLogo) InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                point.HurryOnLogo = point.TrackingLogo = false;
                point.SuppressOrdinarySprint();
            }
            else point.HurryOnLogo = point.SprintMouseLogo = true;
            return true;
        }
        if (ContinuousTeapot && point.StallManaged && (avatar.Name is "玛薇卡" or "希诺宁") &&
            (!point.SprintMouseLogo || !point.HurryOnLogo && !point.OrdinarySprintAfterTravel) && !point.HurryInputBusy &&
            (!avatar.IsActive(frame) || !IsTeapotTravelActiveByFrame(avatar, frame)) &&
            TeapotRelayDecisions.CanRestoreApproachSprint(PartyConfig.TravelMode, waypoint, originalMove, true, false))
            point.RestoreOrdinarySprint();
        return KeepLegacyVaresaDash(point, avatar, frame, waypoint, next, nextDistance, distance, originalMove, frameTick);
    }

    private bool KeepLegacyVaresaDash(TeapotHurryOnState point, Avatar avatar, ImageRegion frame,
        WaypointForTrack waypoint, Waypoint? next, double? nextDistance, double distance, string originalMove, long frameTick)
    {
        if (avatar.Name != "瓦雷莎" || PartyConfig.UseNewHurrySystem || !point.StallManaged ||
            !point.SoloAction.IsCompletedSuccessfully || !point.MovementAction.IsCompletedSuccessfully) return false;
        bool approaching = GroundPlan(point, waypoint, next, nextDistance, avatar.Name).NeedsExit(distance);
        void RestoreNormalMovement()
        {
            waypoint.MoveMode = originalMove;
            if (!approaching || TeapotRelayDecisions.CanRestoreApproachSprint(PartyConfig.TravelMode, waypoint, originalMove, true, false))
            {
                if (!point.SprintMouseLogo || approaching && !point.OrdinarySprintAfterTravel) point.RestoreOrdinarySprint();
            }
            else point.SuppressOrdinarySprint();
            if (approaching) point.HurryOnLogo = point.TrackingLogo = false;
        }
        if (!ForwardKeyDown() || !avatar.IsActive(frame))
        {
            point.LegacyVaresa.Reset();
            point.LegacyVaresaMissingFrames = 0;
            RestoreNormalMovement();
            return approaching;
        }
        if (!point.LegacyVaresa.HasAttemptOrConfirmed)
        {
            RestoreNormalMovement();
            return approaching;
        }
        long now = Environment.TickCount64;
        if (!ContinuousTravelDecisions.FreshArrivalFrame(frameTick, now))
        {
            if (point.LegacyVaresa.DashConfirmed || point.LegacyVaresa.AwaitingStart(now))
            {
                point.SuppressOrdinarySprint();
                return true;
            }
            RestoreNormalMovement();
            return approaching;
        }
        var charges = point.LegacyVaresa.DashConfirmed ? default : ReadTeapotVaresaCharges(frame);
        bool wasConfirmed = point.LegacyVaresa.DashConfirmed;
        bool active = point.LegacyVaresa.Observe(charges, VaresaBarVisible(frame), frameTick);
        if (!wasConfirmed && point.LegacyVaresa.DashConfirmed) avatar.LastSkillTime = DateTime.UtcNow;
        if (active) point.LegacyVaresaMissingFrames = 0;
        else if (point.LegacyVaresa.DashConfirmed && ++point.LegacyVaresaMissingFrames < 3) active = true;
        else if (point.LegacyVaresa.DashConfirmed) point.LegacyVaresa.Reset();
        if (!active)
        {
            if (point.LegacyVaresa.AwaitingStart(now))
            {
                point.SuppressOrdinarySprint();
                return true; // 仅启动确认宽限不抢右键，不阻塞定位与旋转。
            }
            RestoreNormalMovement();
            return approaching;
        }
        if (approaching)
        {
            // 实际需要减速才松 W；按时间恢复，不在寻路帧等待 300ms 或 OCR。
            point.HurryOnLogo = point.TrackingLogo = false;
            point.SuppressOrdinarySprint();
            point.LegacyVaresa.Reset();
            waypoint.MoveMode = originalMove;
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            point.StallPauseUntil = now + 300;
            return true;
        }
        point.HurryOnLogo = true;
        point.SuppressOrdinarySprint();
        // 不再把原 dash 改写为 run；通用右键许可已经能单独禁止疾冲中的冲刺。
        waypoint.MoveMode = originalMove;
        return true;
    }
}
