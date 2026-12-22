using System;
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
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

public partial class PathExecutor
{
    private readonly VaresaForwardHandoff _varesaForwardHandoff = new();

    private static bool ForwardKeyDown() => InputHub.Foreground.IsKeyDown(GIActions.MoveForward.ToActionKey().ToVK());

    private void ReleaseVaresaForwardHandoff()
    {
        if (!_varesaForwardHandoff.Clear()) return;
        if (_teapotRelay?.LastActive == "瓦雷莎") ResetVaresaTravel(_teapotRelay.Record("瓦雷莎"));
        InputHub.ReleaseRouteInput(() => InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp));
    }

    // W 已松开就不能继续继承疾冲，即使夜魂条仍在；正在确认施放的后台任务仍由原所有权收尾。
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

    private void StopVaresaForRecovery()
    {
        if (PartyConfig.TravelMode != "连续赶路" || _relayActionPoint is not { } point) return;
        if (point.LegacyVaresa.HasAttemptOrConfirmed ||
            _teapotRelay?.LastActive == "瓦雷莎" && _teapotRelay.Record("瓦雷莎").Varesa.HasAttemptOrConfirmed)
            StopUntrustedMovement();
    }

    // WGC 可能立即返回上一张已定位的截图。只在这种情况下按原寻路帧间隔等一张新图，W 保持按下；
    // 两次 50ms 后仍无新图则按原可信定位失败流程松键，绝不把重复帧当成一次有效确认。
    private async Task<ImageRegion> CaptureVaresaForwardFrameAsync(TrustedMiniMapPosition scope, bool claimed)
    {
        Action stop = claimed ? StopUntrustedMovement : ReleaseVaresaForwardHandoff;
        var frame = CaptureToRectArea(stop);
        for (int retry = 0; retry < 2 && ForwardKeyDown() && scope.IsRepeatedFrame(frame.CaptureFrameIdentity); retry++)
        {
            frame.Dispose();
            await Task.Delay(50, ct);
            frame = CaptureToRectArea(stop);
        }
        if (scope.IsRepeatedFrame(frame.CaptureFrameIdentity)) stop();
        return frame;
    }

    // At handoff and the next entry, use only an already captured game frame, the actual active avatar,
    // and a real night-soul bar. No OCR, separate capture, or speculative state from the previous fight.
    private bool VaresaForwardFrameSafe(ImageRegion frame) => Bv.IsInMainUi(frame) &&
        _combatScenes?.SelectAvatar("瓦雷莎") is { } varesa && varesa.IsActive(frame) &&
        Bv.GetMotionStatus(frame) == MotionStatus.Normal && !SwimmingConfirm(frame) && !CannotUseHurryConfirm(frame) &&
        VaresaBarVisible(frame);

    private bool TryPrepareVaresaForwardHandoff(TeapotRelayState? relay, TeapotHurryOnState point,
        WaypointForTrack waypoint, Waypoint? next, double? nextDistance, ImageRegion frame,
        bool allowBoundary, bool fresh, bool yellowBlood)
    {
        // All safety conditions are checked before touching the lease; non-Varesa and normal nodes retain old cleanup.
        if (!allowBoundary || !fresh || yellowBlood || point.HurryInputBusy || point.RelayStartupActionOwned ||
            point.StallCancelling || point.StallSuppressSprint || point.StallMovementPaused || point.RelayApproaching ||
            point.HurryOnIn || point.SkipSoloHurry || ct.IsCancellationRequested ||
            PartyConfig.UseNewHurrySystem || !ForwardKeyDown() || next is not WaypointForTrack track ||
            track.MapName != waypoint.MapName || track.MapMatchMethod != waypoint.MapMatchMethod) return false;

        string? name = relay?.LastActive ?? (point.StallManaged ? _hurryOnAvatar : null);
        if (name != "瓦雷莎") return false;
        bool confirmed = relay != null ? relay.Record(name).Active && relay.Record(name).Varesa.DashConfirmed : point.LegacyVaresa.DashConfirmed;
        if (!VaresaForwardHandoff.CanCarry(PartyConfig.TravelMode, waypoint, next, nextDistance, name,
                confirmed, true, true, RelayTurnTooSharp(waypoint, next, name)) || !VaresaForwardFrameSafe(frame)) return false;

        _varesaForwardHandoff.Arm(track, relay == null ? point.LegacyVaresa : null);
        point.KeepForwardOnDispose = true;
        Logger.LogDebug("自动赶路：瓦雷莎 连续途经点交接，保持 W，不重新释放技能");
        return true;
    }

    private bool CanClaimVaresaForwardAtEntry(WaypointForTrack waypoint, bool isPoint, bool moveBeforeMainAvatarConfirmation)
    {
        if (!_varesaForwardHandoff.Pending) return false;
        if (isPoint && !moveBeforeMainAvatarConfirmation && !ct.IsCancellationRequested && !PartyConfig.UseNewHurrySystem &&
            PartyConfig.TravelMode == "连续赶路" && TeapotRelayDecisions.GroundTravel(waypoint.MoveMode) &&
            _varesaForwardHandoff.Matches(waypoint) && ForwardKeyDown()) return true;
        ReleaseVaresaForwardHandoff();
        return false;
    }

    // Continuity for the old single-character engine only. Do not launch another E while the same confirmed
    // dash is still running. The precise-approach branch remains responsible for slowing/ending the skill.
    private bool KeepLegacyVaresaDash(TeapotHurryOnState point, Avatar avatar, ImageRegion frame,
        WaypointForTrack waypoint, Waypoint? next, double? nextDistance, double distance)
    {
        if (avatar.Name != "瓦雷莎" || PartyConfig.TravelMode != "连续赶路" || !point.StallManaged ||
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
            point.HurryOnLogo = false;
            return false; // retain old approach/brake behavior.
        }
        point.HurryOnLogo = true;
        point.SprintMouseLogo = false;
        waypoint.MoveMode = MoveModeEnum.Run.Code;
        // Only a true route boundary/fresh sample decides handoff; normal running does not need to wait for the next E.
        return true;
    }
}
