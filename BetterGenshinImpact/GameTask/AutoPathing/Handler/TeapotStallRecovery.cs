using System;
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
    private TeapotMavuikaIcon ReadTeapotMavuikaIcon(ImageRegion frame)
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
        bool groundTravel, bool groundRoute, Avatar? active, ImageRegion frame, bool? skillActive = null, Action? onExit = null)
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

        var sample = freshPosition ? position : default;
        // 四秒窗口等待的是坐标恢复，不依赖特效/图标暂时是否命中。退出指令仍必须确认实际赶路状态。
        var action = stall.Observe(sample.X, sample.Y, now, eligible, active != null, groundRoute && moving);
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
        if (action == TeapotStallAction.ExitHurry && active == null)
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
        if (action == TeapotStallAction.Jump)
        {
            InputHub.Foreground.SimulateAction(GIActions.Jump);
            stall.MarkJumpIssued(now);
            point.StallSuppressSprint = true;
            Logger.LogInformation("自动赶路：2 秒坐标变化不足 1，尝试跳跃脱困（保留四秒计时）");
            return true;
        }

        // 已到四秒但当前帧未确认特殊态：先禁止再次放技能/冲刺，保留退出请求等待可靠画面。
        // 例如跳跃时图标漏检不能重置成下一次两秒检查；若技能本来已结束，普通 W 即可脱困。
        // 单角色普通帧只做坐标计时，真正需要退出时才复用该帧识别技能状态。
        bool confirmedState = skillActive ?? (active?.Name == "瓦雷莎" && point.StallManaged
            ? point.LegacyVaresa.Observe(ReadTeapotVaresaCharges(frame), VaresaBarVisible(frame), Environment.TickCount64)
            : IsTeapotTravelActiveByFrame(active!, frame));
        if (active?.Name == "玛薇卡")
        {
            var ride = point.RelayManaged ? _teapotRelay?.Record(active.Name).Mavuika : _teapotSoloMavuikaRide;
            if (ride?.AwaitingBoardConfirmation(Environment.TickCount64) == true) confirmedState = false;
        }
        if (!confirmedState)
        {
            if (!blocked)
            {
                stall.BlockAt(position.X, position.Y);
                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                Logger.LogInformation("自动赶路：{Name} 4 秒坐标变化不足 1，当前赶路状态未确认，暂停技能赶路并复核", active!.Name);
            }
            point.StallBlockedLastFrame = true;
            point.StallSuppressSprint = true;
            point.PendingStallAction = TeapotStallAction.ExitHurry;
            point.PendingStallPosition = stall.BlockedAt is { } blockedAt ? new Point2f((float)blockedAt.X, (float)blockedAt.Y) : position;
            point.PendingStallAvatar = active?.Name;
            return true;
        }

        // Direct visual state, not a cached cooldown or skill flag, is required for every role's exit.
        var exit = TeapotStallJump.ExitForRole(active?.Name);
        if (exit == TeapotStallExit.None) return point.StallSuppressSprint;
        stall.BlockAt(position.X, position.Y);
        point.StallBlockedLastFrame = true;
        point.ResetRelayMotion();
        point.SprintMouseLogo = false;
        point.StallSuppressSprint = true;
        waypoint.MoveMode = originalMove;
        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        if (exit == TeapotStallExit.Brake)
        {
            // Varesa's existing approach behavior releases W briefly to stop the dash. Resume based on time,
            // not a 300ms await in the navigation loop. Do not start another skill at the obstacle.
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            point.StallPauseUntil = tick + 300;
            point.LegacyVaresa.Reset();
        }
        else
            InputHub.Foreground.SimulateAction(GIActions.ElementalSkill); // ground-only dismount/leave special state.
        onExit?.Invoke();
        Logger.LogInformation("自动赶路：{Name} 4 秒坐标变化不足 1，{Action}，普通移动脱困", active!.Name,
            exit == TeapotStallExit.Brake ? "停止疾冲" : exit == TeapotStallExit.Dismount ? "尝试下摩托" : "点按 E 退出赶路");
        return true;
    }
}
