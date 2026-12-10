using System.Reflection;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoTrackPathTests;

public class OfficialMapDragTests
{
    private static readonly MethodInfo PickStart = typeof(TpTaskOfficial)
        .GetMethod("TryPickSafeMapDragStart", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Theory]
    [InlineData(1795, -300, 1774)] // 起点在分层按钮栏内
    [InlineData(1495, 300, 1474)]  // 终点在分层按钮栏内
    [InlineData(960, 300, 960)]    // 正常拖动不改变起点
    public void PicksSafeStartWithoutShorteningDrag(double preferredX, double deltaX, double expectedX)
    {
        foreach (double scale in new[] { 1d, 0.75d })
        {
            double minX = 115 * scale;
            double maxX = 1805 * scale;
            double minY = 115 * scale;
            double maxY = 965 * scale;
            double delta = deltaX * scale;
            var panel = new Rect2d(1780 * scale, 250 * scale, 140 * scale, 570 * scale);
            object[] args =
            [
                preferredX * scale, 500 * scale,
                Math.Max(minX, minX - delta), Math.Min(maxX, maxX - delta), minY, maxY,
                delta, 0d, minX, maxX, minY, maxY,
                360 * scale, 400 * scale, panel, Math.Max(4d, 6d * scale), 0d, 0d
            ];

            Assert.True((bool)PickStart.Invoke(null, args)!);
            double x = (double)args[^2];
            double y = (double)args[^1];
            Assert.Equal(expectedX * scale, x, 6);
            Assert.Equal(500 * scale, y, 6);
            Assert.False(panel.Contains(x, y));
            Assert.False(panel.Contains(x + delta, y));
        }
    }

    [Fact]
    public void ReturnsFalseWhenNoSafeStartExists()
    {
        object[] args =
        [
            1795d, 500d, 1795d, 1795d, 500d, 500d,
            0d, 0d, 115d, 1805d, 115d, 965d,
            360d, 400d, new Rect2d(1780, 250, 140, 570), 6d, 0d, 0d
        ];

        Assert.False((bool)PickStart.Invoke(null, args)!);
    }
}
