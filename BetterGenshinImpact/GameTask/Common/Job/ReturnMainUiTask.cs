using BetterGenshinImpact.Core.Input;
using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.BgiVision;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

public class ReturnMainUiTask
{
    public string Name => "返回主界面";
    internal Action? BeforeInput { get; init; }

    public Task Start(CancellationToken ct) => Start(ct, null);

    internal async Task Start(CancellationToken ct, Func<CancellationToken, Task<TimeSpan>>? waitForResourceUpdate)
    {
        if (waitForResourceUpdate != null) await waitForResourceUpdate(ct);
        using var initialCapture = CaptureToRectArea();
        if (Bv.IsInMainUi(initialCapture))
        {
            return;
        }

        for (var i = 0; i < 8; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (waitForResourceUpdate != null && await waitForResourceUpdate(ct) > TimeSpan.Zero)
            {
                using var updated = CaptureToRectArea();
                if (Bv.IsInMainUi(updated)) return;
            }
            BeforeInput?.Invoke();
            InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
            await Delay(900, ct);
            if (waitForResourceUpdate != null) await waitForResourceUpdate(ct);

            var region = CaptureToRectArea();

            try
            {
                var exitDoor = region.Find(ElementRecognition.Get("BtnExitDoor", region));
                if (exitDoor.IsExist())
                {
                    BeforeInput?.Invoke();
                    exitDoor.Click();
                    await Delay(5000, ct);
                    if (waitForResourceUpdate != null) await waitForResourceUpdate(ct);
                    region.Dispose();
                    region = CaptureToRectArea();
                }

                if (Bv.IsInMainUi(region))
                {
                    return;
                }
            }
            finally
            {
                region.Dispose();
            }
        }
        await Delay(500, ct);
        if (waitForResourceUpdate != null && await waitForResourceUpdate(ct) > TimeSpan.Zero) return;
        BeforeInput?.Invoke();
        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_RETURN);
        await Delay(500, ct);
        if (waitForResourceUpdate != null && await waitForResourceUpdate(ct) > TimeSpan.Zero) return;
        BeforeInput?.Invoke();
        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
    }
}
