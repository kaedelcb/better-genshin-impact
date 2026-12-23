using System;
using BetterGenshinImpact.GameTask.AutoHoeing;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

public class RouteRemainingTimeTests
{
    [Theory]
    [InlineData(6875, 0, 50, 6875)] // CD 跳过后首条实际执行线路的预计用时为零
    [InlineData(6875, 1.7053025658242404e-13, 50, 6875)] // 旧累计方式产生的消减误差
    [InlineData(6875, double.Epsilon, 50, 6875)] // 预测结果为无穷大
    [InlineData(600, 120, 180, 900)] // 有效样本仍按实际执行速度预测
    [InlineData(600, 120, 60, 300)]
    [InlineData(0, 120, 180, 0)]
    [InlineData(-0.000000001, 120, 180, 0)] // 轮末剩余时间的微小负误差
    public void EstimateRemainingTime_UsesValidPredictionOrOriginalRemainingTime(
        double remaining, double consumed, double elapsed, double expected)
    {
        Assert.Equal(TimeSpan.FromSeconds(expected),
            AutoHoeingTask.EstimateRemainingTime(remaining, consumed, elapsed));
    }
}
