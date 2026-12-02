using System;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Assets;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

// 每次切换独占一个预算。确认消失不等于成功；只有主界面上的目标出战位才放行。
internal sealed class SoloMavuikaSwitch(int remainingMedicine)
{
    internal enum Frame { Active, Other, Revive, Unknown }
    internal enum Step { Ready, Switch, Confirm, Wait, Walk, Statue }
    private int _switches, _unknownFrames, _confirmations;

    internal Step Observe(Frame frame, bool canSwitch)
    {
        switch (frame)
        {
            case Frame.Active: return Step.Ready;
            case Frame.Revive:
                return _confirmations++ < remainingMedicine ? Step.Confirm : Step.Statue;
            case Frame.Other:
                return canSwitch && _switches++ < 3 ? Step.Switch : Step.Walk;
            default:
                return ++_unknownFrames <= 3 ? Step.Wait : Step.Walk;
        }
    }
}

public partial class PathExecutor
{
    private bool IsSoloMavuikaHurry(Avatar? avatar)
    {
        if (avatar?.Name != "玛薇卡" || PartyConfig.UseNewHurrySystem || MultiplayerCoordinator != null || CooperativeContext != null)
            return false;
        if (avatar.CombatScenes.CurrentMultiGameStatus is { } mode) return !mode.IsInMultiGame;
        // 强制配队不带游戏人数；不要把未确认的联机世界当成单机。
        using var frame = CaptureToRectArea();
        return Bv.IsInMainUi(frame) && !PartyAvatarSideIndexHelper.DetectedMultiGameStatus(frame).IsInMultiGame;
    }

    // 不走公共 TrySwitch：它会先消费确认按钮/按 Esc，调用方就无法复核复苏结果。
    private async Task<bool> EnsureSoloHurryAvatarAsync(Avatar target, TeapotHurryOnState state, bool canSwitch)
    {
        var budget = PartyConfig.AutoEatEnabled && !PathingConditionConfig.RecoverSuppressed
            ? Math.Clamp(AutoEatRecoveryDecisions.MaxRecoverAttempts - PathingConditionConfig.AutoEatCount,
                0, AutoEatRecoveryDecisions.MaxRecoverAttempts) : 0;
        var attempt = new SoloMavuikaSwitch(budget);
        var context = new AvatarActiveCheckContext();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = CaptureToRectArea();
            using var confirm = frame.Find(AutoFightAssets.Get(frame).ConfirmRa);
            var observation = SoloMavuikaSwitch.Frame.Unknown;
            if (confirm.IsExist())
            {
                if (Bv.IsInRevivePrompt(frame)) observation = SoloMavuikaSwitch.Frame.Revive;
            }
            else if (Bv.IsInMainUi(frame))
            {
                var active = target.CombatScenes.GetActiveAvatarIndex(frame, context);
                if (active == target.Index) observation = SoloMavuikaSwitch.Frame.Active;
                else if (active > 0) observation = SoloMavuikaSwitch.Frame.Other;
            }
            switch (attempt.Observe(observation, canSwitch))
            {
                case SoloMavuikaSwitch.Step.Ready:
                    return true;
                case SoloMavuikaSwitch.Step.Switch:
                    state.RefreshFrame = true;
                    InputHub.Foreground.SimulateAction(target.Index switch
                    {
                        1 => GIActions.SwitchMember1, 2 => GIActions.SwitchMember2,
                        3 => GIActions.SwitchMember3, 4 => GIActions.SwitchMember4,
                        _ => throw new InvalidOperationException("无效的队伍角色索引")
                    });
                    await Delay(400, ct);
                    break;
                case SoloMavuikaSwitch.Step.Confirm:
                    state.RefreshFrame = true;
                    InputHub.ReleaseAll();
                    Logger.LogInformation("单机玛薇卡赶路：确认复苏弹窗，尝试用药后重新识别");
                    confirm.Click();
                    await Delay(800, ct);
                    break;
                case SoloMavuikaSwitch.Step.Statue:
                    InputHub.ReleaseAll();
                    Logger.LogWarning("单机玛薇卡赶路：已确认复苏且无剩余用药机会，前往七天神像");
                    Avatar.TpForRecover(ct, new RetryException("单机赶路复苏未完成，神像恢复后重试路线"));
                    return false;
                case SoloMavuikaSwitch.Step.Walk:
                    state.SkipSoloHurry = true;
                    state.HurryOnLogo = true;
                    state.HurryOnIn = false;
                    state.MwktiaoIn = false;
                    state.RefreshFrame = true;
                    Logger.LogInformation("单机玛薇卡赶路：未确认{Target}出战，本路点改为普通移动", target.Name);
                    return false;
                default:
                    await Delay(300, ct);
                    break;
            }
        }
    }
}
