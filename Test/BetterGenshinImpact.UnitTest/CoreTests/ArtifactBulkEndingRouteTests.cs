using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.Service.OneDragon;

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

    [Theory]
    [InlineData(null, "101", "2026/12/11", "AAA-Artifacts-Bulk-Supply", null)]
    [InlineData("101", null, "2026/12/11", "AAA-Artifacts-Bulk-Supply", null)]
    [InlineData("", "", "2026/12/11", "AAA-Artifacts-Bulk-Supply", null)]
    [InlineData("101", "102", "2026/12/11", "AAA-Artifacts-Bulk-Supply", null)]
    [InlineData("101", "101", "2026/12/10", "AAA-Artifacts-Bulk-Supply", null)]
    [InlineData("101", "101", "2026/12/11", "ordinary", null)]
    [InlineData("101", "101", "2026/12/11", null, null)]
    [InlineData("101", "101", "2026/12/11", "AAA-Artifacts-Bulk-Supply", "B")]
    public void OnlyMatchingUidDayAndOriginalSourceCanSkip(string? actual, string? expected, string date, string? source, string? route)
        => Assert.Equal(route, ArtifactBulkEndingRoute.TrustedRoute(new(date, "B", actual, source), expected, "2026/12/11"));

    [Fact]
    public void BothSummariesAndEarlierCacheAreCheckedBeforeAcceptingB()
    {
        const string day = "2026/12/11";
        const string uid = "101";
        var earlier = ArtifactBulkEndingRoute.Decide(day, uid, "B", "B", true, null);
        Assert.Equal("B", ArtifactBulkEndingRoute.TrustedRoute(earlier, uid, day));
        var conflict = ArtifactBulkEndingRoute.Decide(day, uid, "A", null, false, earlier);
        Assert.Null(ArtifactBulkEndingRoute.TrustedRoute(conflict, uid, day));
        Assert.Null(ArtifactBulkEndingRoute.TrustedRoute(ArtifactBulkEndingRoute.Decide(day, uid, "B", "B", true, conflict), uid, day));
        Assert.Null(ArtifactBulkEndingRoute.TrustedRoute(ArtifactBulkEndingRoute.Decide(day, uid, "B", "A", true, null), uid, day));
        Assert.Null(ArtifactBulkEndingRoute.Parse("日期:2026/12/11，运行收尾路线收尾额外B\n日期:2026/12/11，运行收尾路线收尾额外A", day));
        Assert.Null(ArtifactBulkEndingRoute.TrustedRoute(ArtifactBulkEndingRoute.Decide(day, "102", null, "B", false, earlier), "102", day));
        Assert.Equal("B", ArtifactBulkEndingRoute.TrustedRoute(ArtifactBulkEndingRoute.Decide(day, uid, null, "B", true, null), uid, day));
    }

    [Theory]
    [InlineData(" 171234645 ", "171234645")]
    [InlineData("UID:171234645", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyCopiedNumericUidCanOwnTheBulkResult(string? copied, string? uid)
    {
        var actual = OneDragonAccountCapability.CurrentUidResult(copied).ActualUid;
        Assert.Equal(uid, actual);
        var result = ArtifactBulkEndingRoute.Decide("2026/12/25", actual, "B", "B", true, null);
        Assert.Equal(uid == null ? null : "B", ArtifactBulkEndingRoute.TrustedRoute(result, "171234645", "2026/12/25"));
        Assert.Null(ArtifactBulkEndingRoute.TrustedRoute(result, "171234646", "2026/12/25"));
    }

    [Fact]
    public void GameDayChangesAtShanghaiFourAM()
    {
        Assert.Equal("2026/12/10", ArtifactBulkEndingRoute.GameDay(new DateTimeOffset(2026, 12, 11, 3, 59, 59, TimeSpan.FromHours(8))));
        Assert.Equal("2026/12/11", ArtifactBulkEndingRoute.GameDay(new DateTimeOffset(2026, 12, 10, 20, 0, 0, TimeSpan.Zero)));
    }
}
