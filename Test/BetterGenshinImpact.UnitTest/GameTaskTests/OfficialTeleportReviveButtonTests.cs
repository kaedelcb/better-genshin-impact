using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class OfficialTeleportReviveButtonTests
{
    [Theory]
    [InlineData("复苏", "复苏", true)]
    [InlineData("复 苏", "复苏", true)]
    [InlineData("A 复苏", "复苏", true)]
    [InlineData("复苏完成", "复苏", false)]
    [InlineData("将在最近拜访过的传送锚点或神像处复苏", "复苏", false)]
    [InlineData("已倒下", "复苏", false)]
    [InlineData("", "复苏", false)]
    [InlineData("Revive", "Revive", true)]
    [InlineData("A Revive", "Revive", true)]
    [InlineData("Revive at the nearest waypoint", "Revive", false)]
    [InlineData("复 蘇", "復蘇", false)]
    [InlineData("復 蘇", "復蘇", true)]
    [InlineData("复苏", " ", false)]
    public void MatchesOnlyLocalizedReviveButton(string text, string label, bool expected)
    {
        Assert.Equal(expected, Bv.IsReviveButtonText(text, label));
    }

    [Fact]
    public void CancelledReviveDoesNotEnterRecognition()
    {
        var ct = new CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() => Bv.ClickIfInReviveModal(null!, ct));
    }

    [Fact]
    public async Task CancelledWelkinRecoveryDoesNotEnterRecognition()
    {
        var ct = new CancellationToken(canceled: true);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new BlessingOfTheWelkinMoonTask().Start(ct, ignoreTimeWindow: true));
    }
}
