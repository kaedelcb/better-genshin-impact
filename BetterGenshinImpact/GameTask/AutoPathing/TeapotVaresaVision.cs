using System;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum VaresaChargeDot { Unknown, Ready, Depleted }

internal readonly record struct VaresaCharges(VaresaChargeDot First, VaresaChargeDot Second)
{
    internal int ReadyCount => (First == VaresaChargeDot.Ready ? 1 : 0) + (Second == VaresaChargeDot.Ready ? 1 : 0);
    internal bool BothKnown => First != VaresaChargeDot.Unknown && Second != VaresaChargeDot.Unknown;
    internal bool AllDepleted => First == VaresaChargeDot.Depleted && Second == VaresaChargeDot.Depleted;

    internal bool ConsumedSince(VaresaCharges before) =>
        (before.First == VaresaChargeDot.Ready && First == VaresaChargeDot.Depleted) ||
        (before.Second == VaresaChargeDot.Ready && Second == VaresaChargeDot.Depleted);
}

/// <summary>瓦雷莎 E 上两个独立菱形点。1920×1080 高清样本中心约 (1691,953)/(1706,953)。</summary>
internal static class TeapotVaresaVision
{
    internal const int DotSize = 13;
    internal const int FirstRightMargin = 229;
    internal const int SecondRightMargin = 214;
    internal const int BottomMargin = 127;

    // 实测用户无夜魂条高清图仍有 191 个粉色像素，但只有 24 行连续命中；正常疾冲条有 44～100 行。
    // 只看总数会把护盾、背景和人物颜色误当夜魂条。沿原 ROI 统计连续行，不需要额外图像处理。
    internal static bool HasNightsoulShape(ReadOnlySpan<int> rowPixels, double scale)
    {
        int minPixels = Math.Max(1, (int)Math.Round(2 * scale));
        int minRun = Math.Max(8, (int)Math.Round(30 * scale));
        int minTotal = Math.Max(10, (int)Math.Round(100 * scale * scale));
        int run = 0, longest = 0, total = 0;
        foreach (int pixels in rowPixels)
        {
            total += pixels;
            run = pixels >= minPixels ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return total >= minTotal && longest >= minRun;
    }

    // RGB samples in a single 13×13 patch. Compare the diamond interior with its surround; do not count
    // a gray/blue background as an exhausted/available dot. No OCR; the result may be Unknown.
    internal static VaresaChargeDot ClassifyDot(ReadOnlySpan<byte> rgb)
    {
        if (rgb.Length != DotSize * DotSize * 3) return VaresaChargeDot.Unknown;
        int cyan = 0, gray = 0, rimCyan = 0, insideN = 0, rimN = 0;
        double insideLuma = 0, rimLuma = 0;
        int center = DotSize / 2;
        for (int y = 0; y < DotSize; y++)
        for (int x = 0; x < DotSize; x++)
        {
            int distance = Math.Abs(x - center) + Math.Abs(y - center);
            int index = (y * DotSize + x) * 3;
            int r = rgb[index], g = rgb[index + 1], b = rgb[index + 2];
            bool isCyan = r <= 45 && g >= 175 && b >= 210 && g - r >= 100 && b >= g - 12;
            double luma = (r + g + b) / 3d;
            if (distance <= 4)
            {
                insideN++;
                insideLuma += luma;
                if (isCyan) cyan++;
                if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 48 && luma is >= 98 and <= 205)
                    gray++;
            }
            else if (distance is >= 6 and <= 9)
            {
                rimN++;
                rimLuma += luma;
                if (isCyan) rimCyan++;
            }
        }
        if (cyan >= insideN * 0.48 && rimCyan <= rimN * 0.25) return VaresaChargeDot.Ready;
        if (gray >= insideN * 0.60 && Math.Abs(insideLuma / insideN - rimLuma / rimN) >= 10)
            return VaresaChargeDot.Depleted;
        return VaresaChargeDot.Unknown;
    }
}

/// <summary>
/// 夜魂条可能在切人/战斗后已出现；只有本次赶路长 E 的可确认消耗才能建立疾冲状态。
/// 首帧漏检可延后复核，未知不等同于零充能。状态的写入由同一动作的所有权保护。
/// </summary>
internal sealed class VaresaHurryState
{
    private bool _attempted;
    private VaresaCharges _before;
    private long _confirmedAt;
    internal bool DashConfirmed { get; private set; }
    internal bool HasAttemptOrConfirmed => _attempted || DashConfirmed;
    // 提前到达不能享受启动/漏检宽限，也不能把后台的新确认套到施放前的旧截图。
    internal bool ConfirmedForFrame(bool barVisible, long frameTick) => DashConfirmed && barVisible && frameTick >= _confirmedAt;

    internal void BeginAttempt(VaresaCharges before)
    {
        _before = before;
        _attempted = true;
        _confirmedAt = 0;
        DashConfirmed = false;
    }

    internal bool CanRetry(VaresaCharges current) => _attempted && !DashConfirmed && _before.BothKnown &&
        current.BothKnown && current.ReadyCount > 0 && !current.ConsumedSince(_before);

    internal bool Observe(VaresaCharges current, bool barVisible, long tick)
    {
        // 只承认实际长 E 后明确的亮→灰，不从 Unknown 或条的出现推断成功。
        if (_attempted && !DashConfirmed && current.ConsumedSince(_before))
        {
            _confirmedAt = tick;
            _attempted = false;
            DashConfirmed = true;
        }
        // 消耗已经确认，允许启动动画/UI 短暂未刷新（不再重复放 E）；之后须确实有夜魂条形状才维持疾冲。
        return DashConfirmed && (barVisible || tick >= _confirmedAt && tick - _confirmedAt <= 800);
    }

    internal void Reset()
    {
        _attempted = DashConfirmed = false;
        _confirmedAt = 0;
        _before = default;
    }
}
