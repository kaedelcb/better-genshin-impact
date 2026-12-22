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
        if (!point.ContinuousGroundMovement || (!point.StallCancelling && !point.RelayStartupActionOwned && !point.HurryInputBusy) || ForwardKeyDown()) return false;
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
        if (point.LegacyVaresa.HasAttemptOrConfirmed)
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
        if (_continuousForwardHandoff.StartupOwner != null || _continuousForwardHandoff.LegacyVaresa != null)
            return expected != null && _combatScenes?.SelectAvatar(expected) is { } avatar && avatar.IsActive(frame);
        return true;
    }

    private static bool SamePositionSpace(WaypointForTrack a, WaypointForTrack b) =>
        a.MapName == b.MapName && a.MapMatchMethod == b.MapMatchMethod;

    // 方位点的坐标不是移动目标。只有无动作方位点后仍有普通地面路段时，才允许预看实际下一移动点。
    private WaypointForTrack? ContinuousMovementTarget(IReadOnlyList<WaypointForTrack> points, int index)
    {
        if (!ContinuousTeapot || index + 1 >= points.Count) return null;
        var current = points[index];
        var next = points[index + 1];
        if (!SamePositionSpace(current, next)) return null;
        if (ContinuousTravelDecisions.PlainPath(next)) return next;
        if (!ContinuousTravelDecisions.PlainOrientation(next) || index + 2 >= points.Count ||
            MultiplayerCoordinator != null && _wpIdxToSyncIdCache?.TryGetValue(index + 1, out var sync) == true && sync != null) return null;
        var target = points[index + 2];
        return ContinuousTravelDecisions.PlainPath(target) && SamePositionSpace(current, target) ? target : null;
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

    // 每次提前到达都复核本帧真实出战和赶路态，不使用接力 Active、冷却记录或启动宽限作为速度证据。
    private string? ReadContinuousActiveSkill(TeapotRelayState? relay, TeapotHurryOnState point, ImageRegion frame, long frameTick)
    {
        string? name = relay?.LastActive ?? (point.StallManaged ? _hurryOnAvatar : null);
        if (!TeapotRelayDecisions.Supported(name) || _combatScenes?.SelectAvatar(name!) is not { } avatar || !avatar.IsActive(frame)) return null;
        if (name == "瓦雷莎")
        {
            // 背景动作仍在写确认状态时，不用它为旧画面增加提前到达距离。
            if (relay != null && point.RelayStartupActionOwned && !point.SoloAction.IsCompletedSuccessfully) return null;
            bool bar = VaresaBarVisible(frame);
            var state = relay != null ? relay.Record(name).Varesa : point.LegacyVaresa;
            // 先复核旧单角色迟到的充能消耗，再判断半径；不以切人后的夜魂条直接推断疾冲。
            if (relay == null && state.HasAttemptOrConfirmed)
                state.Observe(state.DashConfirmed ? default : ReadTeapotVaresaCharges(frame), bar, frameTick);
            return ContinuousTravelDecisions.ConfirmedTravelRole(name, true, bar, state.ConfirmedForFrame(bar, frameTick));
        }
        // 玛薇卡当前摩托/下车图标、希诺宁当前滑轮标志、安娜丝塔夏当前长 E 赶路图标。
        return ContinuousTravelDecisions.ConfirmedTravelRole(name, true, IsTeapotTravelActiveByFrame(avatar, frame));
    }

    private bool TryPrepareContinuousForwardHandoff(TeapotRelayState? relay, TeapotHurryOnState point,
        WaypointForTrack waypoint, Waypoint? next, WaypointForTrack? movementTarget, Point2f position,
        Point2f? lastFresh, ImageRegion frame, bool allowBoundary, bool fresh, bool yellowBlood, bool sprinting, long priorSampleTick,
        long frameTick, out double? arrivalRadius)
    {
        arrivalRadius = null;
        if (!allowBoundary || !fresh || yellowBlood || !ContinuousTeapot || movementTarget == null || next is not WaypointForTrack track ||
            point.StallCancelling || point.StallSuppressSprint || point.StallMovementPaused || point.HurryOnIn ||
            point.IsFlyingIn || point.MwktiaoIn || ct.IsCancellationRequested ||
            !ContinuousTravelDecisions.PlainPath(waypoint) || !SamePositionSpace(waypoint, track) || !SamePositionSpace(waypoint, movementTarget)) return false;
        var previous = PreviousMovementWaypoint();
        // 绝大多数帧离节点还远，无须额外检查角色图标、运动状态或按键。
        if (!ContinuousTravelDecisions.Reached(waypoint, previous, position, lastFresh, ContinuousTravelDecisions.MaxArrivalRadius) ||
            !ForwardKeyDown() || !ContinuousForwardFrameSafe(frame)) return false;
        if (ContinuousTravelDecisions.PlainOrientation(track) &&
            !ContinuousTravelDecisions.OrientationCompatible(position, track, movementTarget)) return false;
        var observedSkill = ReadContinuousActiveSkill(relay, point, frame, frameTick);
        // 定位/网络等真实等待耗时过长时，旧画面只供保守的移动安全判断，不授予技能加大的半径。
        var skill = ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64) ? observedSkill : null;
        var angle = ContinuousTravelDecisions.ActualTurnAngle(previous, waypoint, movementTarget, position, lastFresh);
        sprinting |= InputHub.Foreground.IsKeyDown(GIActions.SprintMouse.ToActionKey().ToVK());
        bool compatibleSkill = TeapotRelayDecisions.GroundTravel(waypoint.MoveMode) && TeapotRelayDecisions.GroundTravel(movementTarget.MoveMode);
        // walk 不主动放 E/冲刺，也不能强行把路线作者的慢行要求改成高速疾冲。
        if (!compatibleSkill && (observedSkill != null || point.LegacyVaresa.HasAttemptOrConfirmed || point.RelayStartupActionOwned)) return false;
        if (!ContinuousTravelDecisions.CanCarry(PartyConfig.TravelMode, waypoint, track, movementTarget, true, true,
                ContinuousTravelDecisions.TurnTooSharp(angle, observedSkill))) return false;
        bool transferStartup = point.CanTransferStartup && compatibleSkill && !point.RelayApproaching && relay?.LastActive is { } ownerName &&
            _combatScenes?.SelectAvatar(ownerName) is { } ownerAvatar && ownerAvatar.IsActive(frame);
        // 只允许可迁移启动动作跨点；旧玛薇卡跳飞/移动脉冲须收回，不把旧路点的决策带入新路点。
        if (point.HurryInputBusy && !transferStartup && (!point.RelayManaged && !point.StallManaged || !compatibleSkill)) return false;
        arrivalRadius = ContinuousTravelDecisions.ArrivalRadius(skill, sprinting, previous, waypoint, movementTarget, angle);
        if (!ContinuousTravelDecisions.Reached(waypoint, previous, position, lastFresh, arrivalRadius.Value)) return false;

        // 即使首次施放的充能消耗尚未刷新，只要身份、W 和技能路段仍连续，就保留这份待确认记录。
        var legacy = relay == null && compatibleSkill && point.LegacyVaresa.HasAttemptOrConfirmed &&
            _combatScenes?.SelectAvatar("瓦雷莎") is { } varesa && varesa.IsActive(frame) ? point.LegacyVaresa : null;
        _continuousForwardHandoff.Arm(track, legacy, transferStartup ? point : null,
            transferStartup ? relay!.LastActive : legacy != null ? "瓦雷莎" : null,
            lastFresh, position, lastFresh.HasValue ? priorSampleTick : frameTick,
            sprinting && observedSkill == null && !point.RelayStartupActionOwned); // 不把旧技能冲刺当作下一点的普通冲刺证据。
        point.KeepForwardOnDispose = true;
        point.KeepStartupOnDispose = transferStartup;
        if (!transferStartup && point.HurryInputBusy) point.RequestHurryStop();
        Logger.LogDebug("自动赶路：{Name} 连续途经点交接，保持 W，到达半径 {Radius:F1}", skill ?? "普通移动", arrivalRadius.Value);
        return true;
    }

    private bool CanClaimContinuousForwardAtEntry(WaypointForTrack waypoint, bool isPoint, bool moveBeforeMainAvatarConfirmation)
    {
        if (!_continuousForwardHandoff.Pending) return false;
        if (isPoint && !moveBeforeMainAvatarConfirmation && !ct.IsCancellationRequested && ContinuousTeapot &&
            ContinuousTravelDecisions.PlainPath(waypoint) && _continuousForwardHandoff.Matches(waypoint) && ForwardKeyDown()) return true;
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
            next is WaypointForTrack track && ContinuousTravelDecisions.PlainPath(track) && SamePositionSpace(waypoint, track) && ForwardKeyDown())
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
        WaypointForTrack waypoint, Waypoint? next, double? nextDistance, double distance)
    {
        if (ContinuousTeapot && point.StallManaged && avatar.Name == "玛薇卡" && next?.MoveMode == MoveModeEnum.Walk.Code &&
            distance <= Math.Min(Math.Max(6, PartyConfig.Distance), 40) && avatar.IsActive(frame))
        {
            if (point.HurryInputBusy)
            {
                point.RequestHurryStop();
                point.StallCancelling = point.StallSuppressSprint = true;
                return true;
            }
            if (!point.SoloAction.IsCompletedSuccessfully || !point.MovementAction.IsCompletedSuccessfully) return false;
            if (IsMavuikaOnMotorcycleByTemplate(frame))
            {
                if ((DateTime.UtcNow - point.LastElementalSkillTime).TotalMilliseconds >= 500)
                {
                    InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                    point.LastElementalSkillTime = DateTime.UtcNow;
                }
                point.HurryOnLogo = point.TrackingLogo = point.SprintMouseLogo = false;
                return true;
            }
        }
        if (ContinuousTeapot && point.StallManaged && avatar.Name == "希诺宁" && point.SoloAction.IsCompletedSuccessfully &&
            point.MovementAction.IsCompletedSuccessfully && avatar.IsActive(frame) && IsTeapotTravelActiveByFrame(avatar, frame))
        {
            if (TeapotRelayDecisions.Approaching(PartyConfig.TravelMode, waypoint, next, nextDistance, distance,
                    PartyConfig.Distance, RelayTurnTooSharp(waypoint, next, avatar.Name)))
            {
                // 已确认滑轮态，真实精确靠近或步行需求优先退出，不重复 OCR/长等待。
                if (point.TrackingLogo) InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                point.HurryOnLogo = point.TrackingLogo = point.SprintMouseLogo = false;
            }
            else point.HurryOnLogo = point.SprintMouseLogo = true;
            return true;
        }
        return KeepLegacyVaresaDash(point, avatar, frame, waypoint, next, nextDistance, distance);
    }

    private bool KeepLegacyVaresaDash(TeapotHurryOnState point, Avatar avatar, ImageRegion frame,
        WaypointForTrack waypoint, Waypoint? next, double? nextDistance, double distance)
    {
        if (avatar.Name != "瓦雷莎" || !ContinuousTeapot || !point.StallManaged ||
            !point.LegacyVaresa.HasAttemptOrConfirmed || !point.SoloAction.IsCompletedSuccessfully || !point.MovementAction.IsCompletedSuccessfully) return false;
        if (!ForwardKeyDown() || !avatar.IsActive(frame))
        {
            point.LegacyVaresa.Reset();
            point.LegacyVaresaMissingFrames = 0;
            return false;
        }
        var charges = point.LegacyVaresa.DashConfirmed ? default : ReadTeapotVaresaCharges(frame);
        bool active = point.LegacyVaresa.Observe(charges, VaresaBarVisible(frame), Environment.TickCount64);
        if (active) point.LegacyVaresaMissingFrames = 0;
        else if (point.LegacyVaresa.DashConfirmed && ++point.LegacyVaresaMissingFrames < 3) active = true;
        else if (point.LegacyVaresa.DashConfirmed) point.LegacyVaresa.Reset();
        if (!active) return false;
        if (TeapotRelayDecisions.Approaching(PartyConfig.TravelMode, waypoint, next, nextDistance, distance,
                PartyConfig.Distance, RelayTurnTooSharp(waypoint, next, avatar.Name)))
        {
            // 实际需要减速才松 W；按时间恢复，不在寻路帧等待 300ms 或 OCR。
            point.HurryOnLogo = point.TrackingLogo = point.SprintMouseLogo = false;
            point.LegacyVaresa.Reset();
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            point.StallPauseUntil = Environment.TickCount64 + 300;
            return true;
        }
        point.HurryOnLogo = true;
        point.SprintMouseLogo = false;
        waypoint.MoveMode = MoveModeEnum.Run.Code;
        return true;
    }
}
