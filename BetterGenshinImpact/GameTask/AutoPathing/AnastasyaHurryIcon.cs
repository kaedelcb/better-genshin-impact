using System;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>安娜丝塔夏中间 E 图标的两种形状。来源为用户提供的 1920×1080 普通态、长 E 赶路态截图，
/// 只保留 E 图标 58×58 裁区二值形状，不保存游戏画面或 UID。通过局部归一化相关性抵消半透明底色及亮度变化。</summary>
internal static class AnastasyaHurryIcon
{
    internal enum State { Unknown, ReadyIcon, TravelIcon }
    internal const int Size = 29;
    internal const int CropSize1080 = 58;
    internal const int RightMargin1080 = 192;
    internal const int BottomMargin1080 = 61;

    private static readonly uint[] Ready =
    [
        0x00000000u, 0x00000000u, 0x00004000u, 0x00014000u, 0x0000E000u, 0x0001C000u,
        0x0000C000u, 0x0000C000u, 0x0000E000u, 0x0000E000u, 0x0002E808u, 0x00035008u,
        0x06004008u, 0x06075C08u, 0x071FFF3Cu, 0x0F02481Eu, 0x1F00E01Eu, 0x0E03F80Eu,
        0x0E01F00Au, 0x0600E008u, 0x02004008u, 0x01004028u, 0x01E041E0u, 0x01FC47E0u,
        0x007C0780u, 0x000C0E00u, 0x00040C00u, 0x00000800u, 0x00000000u
    ];
    private static readonly uint[] Travel =
    [
        0x00000000u, 0x00004000u, 0x00004000u, 0x0002F800u, 0x0061F040u, 0x0023F870u,
        0x0003F818u, 0x0307FC30u, 0x0783F0C0u, 0x00C2F000u, 0x0003F000u, 0x0001F004u,
        0x0007FE03u, 0x0F07FF83u, 0x010FFC03u, 0x0E0DF807u, 0x0419F006u, 0x0411F018u,
        0x0C03F870u, 0x1803F878u, 0x1C07FC18u, 0x0F8FFC0Cu, 0x000FEE00u, 0x001EEF00u,
        0x003EDF80u, 0x007EDFC0u, 0x0004C800u, 0x0000C000u, 0x00008000u
    ];

    internal static State Classify(ReadOnlySpan<byte> gray)
    {
        if (gray.Length != Size * Size) return State.Unknown;
        double ready = Correlation(gray, Ready, 0, 0), travel = Correlation(gray, Travel, 0, 0);
        // 分辨率缩放/截图对齐误差：原图左右偏移 2px 时普通态分数会降到 0.59，
        // 因此低分时允许在 29×29 归一化图上搜索 ±1 格，而不降低可信阈值。
        if (Math.Max(ready, travel) < 0.84 || Math.Abs(ready - travel) < 0.25)
        {
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                ready = Math.Max(ready, Correlation(gray, Ready, dx, dy));
                travel = Math.Max(travel, Correlation(gray, Travel, dx, dy));
            }
        }
        // 原始两张样本：普通态 0.908/0.419，赶路态 0.380/0.935；过渡帧/重叠 CD 数字留为未知。
        if (ready >= 0.65 && ready - travel >= 0.15) return State.ReadyIcon;
        if (travel >= 0.65 && travel - ready >= 0.15) return State.TravelIcon;
        return State.Unknown;
    }

    private static double Correlation(ReadOnlySpan<byte> values, uint[] mask, int dx, int dy)
    {
        double total = 0, squares = 0, foreground = 0;
        int count = 0, n = 0;
        for (int y = Math.Max(0, -dy); y < Math.Min(Size, Size - dy); y++)
        for (int x = Math.Max(0, -dx); x < Math.Min(Size, Size - dx); x++)
        {
            var v = values[(y + dy) * Size + x + dx];
            n++;
            total += v;
            squares += v * v;
            if ((mask[y] & (1u << x)) == 0) continue;
            count++;
            foreground += v;
        }
        var variance = squares - total * total / n;
        var maskVariance = count - (double)count * count / n;
        // 近乎纯色/低对比区域不是可信图标；归一化而不使用固定颜色阈值。
        return variance < n * 16 || maskVariance <= 0 ? 0 :
            (foreground - total * count / n) / Math.Sqrt(variance * maskVariance);
    }
}
