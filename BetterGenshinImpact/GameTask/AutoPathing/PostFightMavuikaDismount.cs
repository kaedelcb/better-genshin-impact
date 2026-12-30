using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;
using Official = BetterGenshinImpact.GameTask.AutoFightOfficial.Model;

namespace BetterGenshinImpact.GameTask.AutoPathing;

// 战后只负责玛薇卡下车。切人、移动和聚物由调用方在检查结束后继续。
internal static class PostFightMavuikaDismount
{
    internal enum Result { OtherRole, Ground, Dismounted, Unconfirmed }

    internal static Task<bool> TrySwitchToKazuhaAsync(Avatar kazuha, int attempts, CancellationToken ct) =>
        SwitchAfterCheckAsync(CheckAsync(kazuha.CombatScenes, ct), () => kazuha.TrySwitch(attempts), ct);

    internal static Task<bool> TrySwitchToKazuhaAsync(Official.Avatar kazuha, int attempts, CancellationToken ct) =>
        SwitchAfterCheckAsync(CheckAsync(kazuha.CombatScenes, ct), () => kazuha.TrySwitch(attempts), ct);

    internal static async Task<bool> SwitchAfterCheckAsync(Task check, Func<bool> trySwitch, CancellationToken ct)
    {
        await check;
        ct.ThrowIfCancellationRequested();
        InputHub.ThrowIfOperationCancelled();
        return trySwitch();
    }

    internal static Task<Result> CheckAsync(CombatScenes? scenes, CancellationToken ct, bool forNonKazuhaReturn = false)
    {
        ct.ThrowIfCancellationRequested();
        var mavuika = scenes?.SelectAvatar("玛薇卡");
        if (mavuika == null) return Task.FromResult(Result.OtherRole);
        var context = new AvatarActiveCheckContext();
        return CheckAsync(mavuika.Index, scenes!.AvatarCount, frame => scenes.GetActiveAvatarIndex(frame, context), ct, forNonKazuhaReturn);
    }

    internal static Task<Result> CheckAsync(Official.CombatScenes scenes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var mavuika = scenes.SelectAvatar("玛薇卡");
        if (mavuika == null) return Task.FromResult(Result.OtherRole);
        var context = new Official.AvatarActiveCheckContext();
        return CheckAsync(mavuika.Index, scenes.AvatarCount, frame => scenes.GetActiveAvatarIndex(frame, context), ct);
    }

    private static async Task<Result> CheckAsync(int index, int count, Func<ImageRegion, int> readActive,
        CancellationToken ct, bool forNonKazuhaReturn = false)
    {
        var clock = new ContinuousArrivalFrameClock();
        try
        {
            var result = await VerifyAsync(state =>
            {
                using var frame = CaptureToRectArea();
                long tick = clock.Observe(frame.CaptureFrameIdentity, Environment.TickCount64);
                if (!Bv.IsInMainUi(frame)) return (TeapotFooting.Unknown, tick);
                // 单角色队伍的编号识别会直接返回 1，需额外看到出战标志。
                if (count == 1 && !PartyAvatarSideIndexHelper.HasActiveAvatarArrow(frame))
                    return (TeapotFooting.Unknown, tick);
                int active = readActive(frame);
                if (active < 1 || active > count) return (TeapotFooting.Unknown, tick);
                if (active != index) return (TeapotFooting.OtherRole, tick);
                if (Bv.GetMotionStatus(frame) != MotionStatus.Normal || PathExecutor.SwimmingConfirm(frame))
                    return (TeapotFooting.Unknown, tick);
                var icon = PathExecutor.ReadTeapotMavuikaIcon(frame);
                bool cooldown = AutoFightSkill.CountSkillWhiteBlocks(frame, skills: false) > 2;
                return (state.ClassifyMavuika(icon, cooldown), tick);
            }, () => Environment.TickCount64, () => Delay(100, ct), () =>
            {
                InputHub.ThrowIfOperationCancelled();
                InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                Logger.LogInformation("战后拾取：确认玛薇卡下车箭头，已按 E，等待复核");
            }, ct, forNonKazuhaReturn);
            if (result == Result.Dismounted) Logger.LogInformation("战后拾取：已确认玛薇卡下车");
            if (result == Result.Unconfirmed) Logger.LogWarning("战后拾取：玛薇卡下车状态未确认，继续拾取");
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (NormalEndException) { throw; }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            Logger.LogWarning(ex, "战后拾取：玛薇卡状态识别异常，继续拾取");
            return Result.Unconfirmed;
        }
    }

    internal static async Task<Result> VerifyAsync(Func<TeapotTravelStopState, (TeapotFooting Footing, long Tick)> observe,
        Func<long> clock, Func<Task> delay, Action pressE, CancellationToken ct, bool forNonKazuhaReturn = false)
    {
        var state = new TeapotTravelStopState();
        // 非万叶成员只需回点，给战后图标短暂恢复的时间。切人和扫描拾取保留完整复核。
        long deadline = clock() + (forNonKazuhaReturn ? 500 : 3000);
        int maxPresses = forNonKazuhaReturn ? 1 : 2;
        int presses = 0;
        while (clock() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var (footing, tick) = observe(state);
            long now = clock();
            ct.ThrowIfCancellationRequested();
            if (now >= deadline) break;
            if (!ContinuousTravelDecisions.FreshArrivalFrame(tick, now)) footing = TeapotFooting.Unknown;
            if (footing == TeapotFooting.OtherRole) return Result.OtherRole;
            var step = state.Observe(footing, tick, now, allowSwitch: false, role: "玛薇卡");
            if (step == TeapotTravelStopStep.Ready)
                return presses > 0 ? Result.Dismounted : Result.Ground;
            if (step == TeapotTravelStopStep.Dismount && presses < maxPresses)
            {
                pressE();
                presses++;
                // 从实际发出 E 起复核一个下车动画窗口，超时交给回点流程。
                if (forNonKazuhaReturn)
                    deadline = clock() + TeapotMavuikaRideState.DismountAnimationMs;
            }
            await delay();
        }
        ct.ThrowIfCancellationRequested();
        return Result.Unconfirmed;
    }
}
