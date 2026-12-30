using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

// 短跳跃点本身就会反复按空格。用到目标的净进展识别贴墙抖动，不靠重复起跳脱困。
internal sealed class JumpApproachWindow
{
    internal enum Step { Continue, Sidestep, Recover }
    private long? _since;
    private long _lastTick;
    private double _anchorDistance;
    private bool _sidestepped;

    internal Step Observe(double distance, long tick, bool eligible, bool safeToMove)
    {
        if (!eligible || !double.IsFinite(distance) || distance is <= 10 or > 60)
        {
            _since = null;
            return Step.Continue;
        }
        if (_since.HasValue && tick <= _lastTick) return Step.Continue;
        if (!_since.HasValue || tick - _lastTick > 1000 || distance <= _anchorDistance - 3)
        {
            _since = tick;
            _anchorDistance = distance;
            _sidestepped = false;
        }
        _lastTick = tick;
        // 短暂腾空仍可观察路程，只有恢复到安全地面帧才允许纠偏。
        if (!safeToMove || tick - _since.Value < 3000) return Step.Continue;
        if (!_sidestepped)
        {
            _sidestepped = true;
            _since = tick;
            _anchorDistance = distance;
            return Step.Sidestep;
        }
        _since = null;
        return Step.Recover;
    }
}

// 每次 MoveTo 独立计时。沿用原规则：第九次采样起，比较当前点和倒数第八点。
internal sealed class OrdinaryStuckWindow(DateTime started)
{
    private readonly List<Point2f> _positions = new();
    private DateTime _lastSample = started;
    private bool _suspended;

    internal void Suspend()
    {
        _positions.Clear();
        _suspended = true;
    }

    internal bool Observe(Point2f position, DateTime now, int additionalTimeInMs, bool suspended)
    {
        if (suspended)
        {
            Suspend();
            return false;
        }
        if (_suspended)
        {
            _lastSample = now; // 从恢复移动的首帧重新计时，不计入制动、复核和重新转向的时间。
            _suspended = false;
            return false;
        }
        if ((now - _lastSample).TotalMilliseconds <= 1000 + additionalTimeInMs) return false;
        _lastSample = now;
        _positions.Add(position);
        if (_positions.Count <= 8) return false;
        var delta = _positions[^1] - _positions[^8];
        return Math.Abs(delta.X) + Math.Abs(delta.Y) < 3;
    }
}

public partial class PathExecutor
{
    private readonly TeapotStallJump _teapotSoloStall = new();
    private readonly TeapotMavuikaRideState _teapotSoloMavuikaRide = new();

    private static VaresaCharges ReadTeapotVaresaCharges(ImageRegion frame)
    {
        double scale = TaskContext.Instance().SystemInfo.AssetScale;
        return new VaresaCharges(ReadDot(TeapotVaresaVision.FirstRightMargin), ReadDot(TeapotVaresaVision.SecondRightMargin));

        VaresaChargeDot ReadDot(int rightMargin)
        {
            int half = TeapotVaresaVision.DotSize / 2;
            int cx = frame.Width - (int)Math.Round(rightMargin * scale);
            int cy = frame.Height - (int)Math.Round(TeapotVaresaVision.BottomMargin * scale);
            int radius = (int)Math.Ceiling(half * scale);
            if (cx - radius < 0 || cy - radius < 0 || cx + radius >= frame.Width || cy + radius >= frame.Height)
                return VaresaChargeDot.Unknown;
            Span<byte> rgb = stackalloc byte[TeapotVaresaVision.DotSize * TeapotVaresaVision.DotSize * 3];
            for (int dy = -half; dy <= half; dy++)
            for (int dx = -half; dx <= half; dx++)
            {
                var pixel = frame.SrcMat.At<Vec3b>(cy + (int)Math.Round(dy * scale), cx + (int)Math.Round(dx * scale));
                int i = ((dy + half) * TeapotVaresaVision.DotSize + dx + half) * 3;
                rgb[i] = pixel.Item2;
                rgb[i + 1] = pixel.Item1;
                rgb[i + 2] = pixel.Item0;
            }
            return TeapotVaresaVision.ClassifyDot(rgb);
        }
    }

    private static bool VaresaBarVisible(ImageRegion frame)
    {
        var scale = TaskContext.Instance().SystemInfo.AssetScale;
        // 与原判据同一区域 (791..861, 420..660 @1080p)，茶包专用，不改变公版的计数方法。
        int w = Math.Max(20, (int)Math.Round(70 * scale));
        int h = Math.Max(45, (int)Math.Round(240 * scale));
        int x = (int)Math.Round(frame.Width / 2d - 169 * scale);
        int y = (int)Math.Round(frame.Height / 2d - 120 * scale);
        if (x < 0 || y < 0 || x + w > frame.Width || y + h > frame.Height) return false;
        Span<int> rows = stackalloc int[h];
        for (int row = 0; row < h; row++)
        {
            int count = 0;
            for (int col = 0; col < w; col++)
            {
                var c = frame.SrcMat.At<Vec3b>(y + row, x + col);
                int b = c.Item0, g = c.Item1, r = c.Item2;
                if (r >= 160 && g >= 80 && g <= 225 && b >= 95 && b <= 245 && r - g > 30 && b - g > -10) count++;
            }
            rows[row] = count;
        }
        return TeapotVaresaVision.HasNightsoulShape(rows, scale);
    }

    private static BetterGenshinImpact.Core.Recognition.RecognitionObject? _teapotMavuikaDismountArrow;
    private static BetterGenshinImpact.Core.Recognition.RecognitionObject? _teapotMavuikaSkillStar;
    internal static TeapotMavuikaIcon ReadTeapotMavuikaIcon(ImageRegion frame)
    {
        // 茶包赶路实际下车图标为箭头。白/金星形技能图标不能证明在车上（真实RDP样本已复现）。
        _teapotMavuikaDismountArrow ??= new BetterGenshinImpact.Core.Recognition.RecognitionObject
        {
            Name = "TeapotMavuikaDismountArrow",
            RecognitionType = BetterGenshinImpact.Core.Recognition.RecognitionTypes.TemplateMatch,
            TemplateImageMat = GameTaskManager.LoadAssetImage("AutoFight", "mwk.png"),
            RegionOfInterest = new Rect(1682, 972, 35, 42),
            TemplateMatchMode = TemplateMatchModes.SqDiffNormed,
            UseMask = true,
            Threshold = 0.975,
        }.InitTemplate();
        using var arrow = frame.Find(_teapotMavuikaDismountArrow);
        if (arrow.IsExist()) return TeapotMavuikaIcon.Riding;
        _teapotMavuikaSkillStar ??= new BetterGenshinImpact.Core.Recognition.RecognitionObject
        {
            Name = "TeapotMavuikaSkillStar",
            RecognitionType = BetterGenshinImpact.Core.Recognition.RecognitionTypes.TemplateMatch,
            TemplateImageMat = GameTaskManager.LoadAssetImage("AutoFight", "mwkbai.png"),
            RegionOfInterest = new Rect(1662, 953, 76, 74),
            TemplateMatchMode = TemplateMatchModes.SqDiffNormed,
            UseMask = true,
            Use3Channels = true,
            Threshold = 0.98,
        }.InitTemplate();
        using var star = frame.Find(_teapotMavuikaSkillStar);
        return TeapotMavuikaRideState.Classify(false, star.IsExist() ? 4 : GetMavikaESkillIconState(frame), star.IsExist());
    }

    // The same already captured frame is used by both single-character and relay travel. No OCR/capture here.
    private bool IsTeapotTravelActiveByFrame(Avatar avatar, ImageRegion frame) => avatar.Name switch
    {
        "玛薇卡" => ReadTeapotMavuikaIcon(frame) == TeapotMavuikaIcon.Riding,
        "瓦雷莎" => false, // 切人就能出现夜魂条；只有 VaresaHurryState 确认本次长 E 消耗才算疾冲。
        "希诺宁" => frame.Width > 1584 && frame.Height > 1028 &&
                    frame.SrcMat.At<Vec3b>(1028, 1584) is var pixel && pixel.Item0 >= 250 && pixel.Item1 >= 250 && pixel.Item2 >= 250,
        TeapotRelayDecisions.Anastasya => ReadAnastasyaIcon(frame) == AnastasyaHurryIcon.State.TravelIcon,
        _ => false
    };

    // true means skip this frame's *skill* actions, not the navigation loop. No waits for cooldown, input delays
    // or unfinished tasks. If we need to relinquish a previous input owner, request cancellation and retry next frame.
    private async Task<bool> HandleTeapotStallAsync(TeapotStallJump stall, TeapotHurryOnState point,
        WaypointForTrack waypoint, string originalMove, Point2f position, double distance, bool freshPosition,
        bool groundTravel, bool groundRoute, Avatar? active, ImageRegion frame, long frameTick, bool? skillActive = null)
    {
        long tick = Environment.TickCount64;
        var now = TimeSpan.FromMilliseconds(tick);
        bool moving = distance > 6 && InputHub.Foreground.IsKeyDown(GIActions.MoveForward.ToActionKey().ToVK());
        bool eligible = freshPosition && groundTravel && moving;
        bool blocked = stall.IsBlocked(position.X, position.Y, freshPosition);
        if (point.StallBlockedLastFrame && !blocked) point.SprintMouseLogo = true;
        point.StallBlockedLastFrame = blocked;
        // 禁用加速技能不等于禁用路线指定的飞行/跳跃/攀爬动作。
        point.StallSuppressSprint = blocked && TeapotRelayDecisions.GroundTravel(originalMove) || point.StallMovementPaused;

        // 停车已确认但尚未走出障碍时，只保留普通移动，不能重新启动 2/4 秒窗口。
        if (blocked && !point.StallCancelling) return true;

        bool? observed = null;
        if (groundRoute && active != null && ContinuousTravelDecisions.FreshArrivalFrame(frameTick, tick))
        {
            var record = point.RelayManaged ? _teapotRelay?.Record(active.Name) : null;
            var ride = record?.Mavuika ?? _teapotSoloMavuikaRide;
            observed = active.Name switch
            {
                "玛薇卡" => ride.AwaitingBoardConfirmation(tick) || ride.Active ||
                    (skillActive ?? IsTeapotTravelActiveByFrame(active, frame)),
                "瓦雷莎" => point.RelayStartupActionOwned || (record?.Varesa ?? point.LegacyVaresa).DashConfirmed ||
                    (record?.Varesa ?? point.LegacyVaresa).AwaitingStart(tick),
                _ => record?.Active == true || (skillActive ?? IsTeapotTravelActiveByFrame(active, frame))
            };
        }
        else if (groundTravel && active == null && point.SkillTravelActive &&
                 ContinuousTravelDecisions.FreshArrivalFrame(frameTick, tick) && ReadStopAvatar(frame) != null)
            observed = false; // 已核实是其他行走角色，出战位失识则保持未知。
        // 跳跃时滑轮等图标可能连续消失；不能比坐标检测更早认定赶路已经结束。
        point.ObserveSkillTravel(observed, frameTick, groundTravel && !stall.InJumpGrace(now));
        var sample = freshPosition ? position : default;
        bool traveling = point.SkillTravelActive || point.SkillStarting;
        var action = stall.Observe(sample.X, sample.Y, now, eligible && traveling, active != null, groundRoute && moving && traveling);
        if (point.StallCancelling)
        {
            // Keep processing coordinates and turning while the old action unwinds. Do not start another input owner.
            if (point.HurryInputBusy)
            {
                point.StallSuppressSprint = true;
                return true;
            }
            await point.StopRelayActionAsync(ct); // already completed, only observes exceptions/releases the token.
            point.StallCancelling = false;
            point.StallSuppressSprint = true;
            return true; // next frame revalidates current role and special icon after the action released its keys.
        }

        if (point.PendingStallAction != TeapotStallAction.None)
        {
            if (!eligible || active?.Name != point.PendingStallAvatar ||
                TeapotStallJump.Moved(position.X, position.Y, point.PendingStallPosition.X, point.PendingStallPosition.Y))
                point.PendingStallAction = TeapotStallAction.None;
            else if (action != TeapotStallAction.ExitHurry)
                action = point.PendingStallAction;
        }

        if (action == TeapotStallAction.None) return blocked || point.StallSuppressSprint;
        if (action == TeapotStallAction.ExitHurry && (active == null || TeapotStallJump.ExitForRole(active.Name) == TeapotStallExit.None))
        {
            point.PendingStallAction = TeapotStallAction.None;
            return point.StallSuppressSprint;
        }
        if (point.HurryInputBusy)
        {
            point.PendingStallAction = action;
            point.PendingStallPosition = stall.Anchor is { } anchor ? new Point2f((float)anchor.X, (float)anchor.Y) : position;
            point.PendingStallAvatar = active?.Name;
            point.StallCancelling = true;
            point.StallSuppressSprint = true;
            point.RequestHurryStop();
            return true;
        }
        point.PendingStallAction = TeapotStallAction.None;
        await point.StopRelayActionAsync(ct); // all input tasks are completed; observe failures before any new input.
        ct.ThrowIfCancellationRequested();
        stall.MarkRecoveryIssued(action, active?.Name, now);
        if (action == TeapotStallAction.Jump)
        {
            InputHub.Foreground.SimulateAction(GIActions.Jump);
            point.StallSuppressSprint = true;
            Logger.LogInformation("自动赶路：2 秒坐标变化不足 1，尝试跳跃脱困（保留四秒计时）");
            return true;
        }

        // 先收回输入，下一张新画面交给与到点停车相同的角色判据。不能以按过 E 代替退出确认。
        point.BeginStallExit(position);
        waypoint.MoveMode = originalMove;
        BrakeTeapotTravel();
        Logger.LogInformation("自动赶路：{Name} 4 秒坐标变化不足 1，开始退出赶路并复核", active!.Name);
        return true;
    }

    private async Task ConfirmStallExitAsync(TeapotHurryOnState point, TeapotTravelStopState exit,
        ImageRegion frame, long frameTick, Point2f position, bool freshPosition)
    {
        ct.ThrowIfCancellationRequested();
        var avatar = ReadStopAvatar(frame);
        var relay = point.RelayManaged ? _teapotRelay : null;
        if (avatar?.Name == "玛薇卡" && (relay?.Record(avatar.Name).Mavuika ?? _teapotSoloMavuikaRide)
            .AwaitingBoardConfirmation(Environment.TickCount64)) avatar = null;
        // 途中不自动换人；只在新画面仍确认特殊态时重试退出。超时沿用停车失败处理。
        if (!await AdvanceTeapotStopAsync(exit, avatar, frame, frameTick, ct, allowSwitch: false, point: point)) return;
        var obstacle = freshPosition ? position : point.PendingStallPosition;
        (relay?.Stall ?? _teapotSoloStall).BlockAt(obstacle.X, obstacle.Y);
        point.StallBlockedLastFrame = true;
        point.ConfirmTravelStopped();
        Logger.LogInformation("自动赶路：已确认退出赶路，恢复普通寻路并重新开始卡死检测");
    }
}
