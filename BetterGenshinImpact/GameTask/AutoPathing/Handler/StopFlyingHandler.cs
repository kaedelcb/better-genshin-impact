using BetterGenshinImpact.Core.Input;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing.Handler;

public class StopFlyingHandler : IActionHandler
{
    internal static async Task<bool> PrepareDescentAsync(CancellationToken ct, WaypointForTrack? waypointForTrack)
    {
        // 如果有参数，先自由落体，然后恢复飞行
        if (waypointForTrack != null
            && !string.IsNullOrEmpty(waypointForTrack.ActionParams)
            && int.TryParse(waypointForTrack.ActionParams, out var stopFlyingWaitTime))
        {
            ct.ThrowIfCancellationRequested();
            InputHub.Foreground.SimulateAction(GIActions.Jump);
            Logger.LogDebug("动作：路线指定收翼按空格，等待 {Delay}ms", stopFlyingWaitTime);
            await Delay(stopFlyingWaitTime, ct);
            ct.ThrowIfCancellationRequested();
            InputHub.Foreground.SimulateAction(GIActions.Jump);
            Logger.LogDebug("动作：路线指定恢复飞行按空格");
            await Delay(300, ct);
            return true;
        }
        return false;
    }

    public async Task RunAsync(CancellationToken ct, WaypointForTrack? waypointForTrack = null, object? config = null)
    {
        await PrepareDescentAsync(ct, waypointForTrack);
        // 下落攻击接近目的地
        Logger.LogInformation("动作：下落攻击");
        InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
        int i;
        for (i = 0; i < 50; i++)
        {
            using var screen = CaptureToRectArea();
            var isFlying = Bv.GetMotionStatus(screen) == MotionStatus.Fly;
            if (isFlying)
            {
                await Delay(300, ct);
                if(i <= 2)InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
            }
            else
            {
                break;
            }
        }

        if (i == 50)
        {
            Logger.LogWarning("动作：下落攻击 超时结束");
            InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
        }
        else
        {
            Logger.LogInformation("动作：下落攻击 结束");
        }
    }
}