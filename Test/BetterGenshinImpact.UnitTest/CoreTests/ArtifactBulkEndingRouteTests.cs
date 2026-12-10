using BetterGenshinImpact.Core.Script;

namespace BetterGenshinImpact.UnitTest.CoreTests;

public class ArtifactBulkEndingRouteTests
{
    [Theory]
    [InlineData("通知发送成功：日期:2026/12/11，运行收尾路线收尾额外B，狗粮经验1000，摩拉500", "B")]
    [InlineData("日期:2026/12/11，运行收尾路线收尾额外A，狗粮经验1000，摩拉500", "A")]
    [InlineData("日期:2026/12/10，运行收尾路线收尾额外B，狗粮经验1000，摩拉500", null)]
    [InlineData("今日运行B号线", null)]
    [InlineData("上次运行收尾路线: 收尾额外B", null)]
    public void OnlyCurrentDayEndingSummaryCounts(string message, string? expected)
        => Assert.Equal(expected, ArtifactBulkEndingRoute.Parse(message, "2026/12/11"));

    [Fact]
    public void GameDayChangesAtShanghaiFourAM()
    {
        Assert.Equal("2026/12/10", ArtifactBulkEndingRoute.GameDay(new DateTimeOffset(2026, 12, 11, 3, 59, 59, TimeSpan.FromHours(8))));
        Assert.Equal("2026/12/11", ArtifactBulkEndingRoute.GameDay(new DateTimeOffset(2026, 12, 10, 20, 0, 0, TimeSpan.Zero)));
    }
}
