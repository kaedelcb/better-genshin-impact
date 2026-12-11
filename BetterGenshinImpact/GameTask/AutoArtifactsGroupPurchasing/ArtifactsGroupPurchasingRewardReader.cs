using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using OpenCvSharp;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

internal readonly record struct ArtifactsGroupPurchasingRewards(long? ArtifactExperience, long? Mora);

/// <summary>读取团购包约定的背包数值和分解预览，不执行分解。</summary>
internal sealed class ArtifactsGroupPurchasingRewardReader(string recognitionPath)
{
    internal async Task<ArtifactsGroupPurchasingRewards> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using (var screen = CaptureToRectArea())
        {
            if (!Bv.IsInMainUi(screen)) return default;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            InputHub.Foreground.SimulateAction(GIActions.OpenInventory);
            await Delay(1000, ct);

            long? mora = null;
            if (await SelectInventoryTabAsync("养成道具", ct))
            {
                using var screen = CaptureToRectArea();
                using var icon = Cv2.ImRead(Path.Combine(recognitionPath, "mora.png"), ImreadModes.Color);
                if (!icon.Empty())
                {
                    var template = RecognitionObject.TemplateMatch(icon, 0, 930, 750, 150);
                    using var gray = template.TemplateImageGreyMat;
                    template.Threshold = 0.9;
                    using var found = screen.Find(template);
                    if (found.IsExist())
                        mora = await ReadStableNumberAsync(found.X + found.Width, found.Y - 4, 260, 40, ct);
                }
            }

            long? experience = null;
            if (await SelectInventoryTabAsync("圣遗物", ct)
                && await ClickTemplateAsync("decompose.png", ct)
                && await ClickTemplateAsync("quickChoose.png", ct)
                && await ClickTemplateAsync("confirm.png", ct)) // 图样是「确认选择」，只进入分解预览。
            {
                experience = await ReadStableNumberAsync(1469, 899, 180, 37, ct);
            }
            return new(experience, mora);
        }
        finally
        {
            // 分解预览只用取消键退出，避免通用回主界面的确认键兜底。
            for (var attempt = 0; attempt < 5 && !ct.IsCancellationRequested; attempt++)
            {
                using var screen = CaptureToRectArea();
                if (Bv.IsInMainUi(screen)) break;
                ct.ThrowIfCancellationRequested();
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                await Delay(450, ct);
            }
        }
    }

    private async Task<bool> SelectInventoryTabAsync(string name, CancellationToken ct)
    {
        for (var variant = 1; variant <= 3; variant++)
        {
            if (await ClickTemplateAsync(Path.Combine("背包界面", $"{name}{variant}.png"), ct)) return true;
        }
        return false;
    }

    private async Task<bool> ClickTemplateAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var image = Cv2.ImRead(Path.Combine(recognitionPath, relativePath), ImreadModes.Color);
        if (image.Empty()) return false;
        var template = RecognitionObject.TemplateMatch(image);
        using var gray = template.TemplateImageGreyMat;
        template.Threshold = 0.9;
        using var screen = CaptureToRectArea();
        using var found = screen.Find(template);
        if (!found.IsExist()) return false;
        ct.ThrowIfCancellationRequested();
        found.Click();
        await Delay(600, ct);
        return true;
    }

    private static async Task<long?> ReadStableNumberAsync(int x, int y, int width, int height, CancellationToken ct)
    {
        var first = ReadNumber(x, y, width, height);
        if (first is null) return null;
        await Delay(200, ct);
        return first == ReadNumber(x, y, width, height) ? first : null;
    }

    private static long? ReadNumber(int x, int y, int width, int height)
    {
        using var screen = CaptureToRectArea();
        if (x < 0 || y < 0 || x + width > screen.Width || y + height > screen.Height) return null;
        using var digits = screen.DeriveCrop(x, y, width, height);
        var text = OcrFactory.Paddle.OcrWithoutDetector(digits.SrcMat);
        var number = string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c is not (',' or '，')));
        return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var result) ? result : null;
    }
}
