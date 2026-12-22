using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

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

    [Theory]
    [InlineData(1920, 1080, 0.911, 0.5, false)] // 单人
    [InlineData(1600, 900, 0.911, 0.5, false)]
    [InlineData(2560, 1440, 0.944, 0.5, true)] // 联机、四通道截图
    [InlineData(1920, 1080, 0.924, 0.61, false)] // 秘境右侧复苏按钮
    [InlineData(2560, 1080, 0.944, 0.5, false)] // 宽屏
    public void PaleReviveButtonEdgesAllowRecognition(int width, int height, double centerY, double centerX, bool bgra)
    {
        // 复苏画面样本中的按钮为浅色长条，可能因弹窗而变暗。
        using var frame = new Mat(height, width, bgra ? MatType.CV_8UC4 : MatType.CV_8UC3,
            new Scalar(50, 45, 90, 255));
        int buttonWidth = (int)(height * 0.27);
        int buttonHeight = (int)(height * 0.046);
        var button = new Rect((int)(width * centerX) - buttonWidth / 2,
            (int)(height * centerY) - buttonHeight / 2, buttonWidth, buttonHeight);
        Cv2.Rectangle(frame, button, new Scalar(139, 150, 160, 255), -1);
        // 深色本地化文字与按键图标位于按钮内部。
        Cv2.Rectangle(frame, new Rect(button.X + buttonWidth / 3, button.Y + buttonHeight / 3,
            buttonWidth / 3, buttonHeight / 3), new Scalar(50, 55, 60, 255), -1);
        Assert.True(Bv.HasReviveButtonBackground(frame));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    public void OrdinaryHudSkipsReviveRecognition(int background)
    {
        using var region = new ImageRegion(new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(background)), 0, 0);
        var frame = region.SrcMat;
        // 模拟血条和等级/血量的零散文字。
        Cv2.Rectangle(frame, new Rect(810, 1005, 300, 10), new Scalar(30, 210, 155), -1);
        for (int x = 900; x < 1020; x += 16)
            Cv2.Rectangle(frame, new Rect(x, 1000, 7, 20), Scalar.All(230), -1);
        Assert.False(Bv.HasReviveButtonBackground(region.SrcMat));
        // 无需初始化 OCR 服务；若门控失效，实际识别入口会尝试访问该服务。
        Assert.False(Bv.IsInReviveModal(region));
        Assert.False(Bv.ClickIfInReviveModal(region));
    }

    [Fact]
    public void SingleBrightTerrainBoundaryDoesNotTriggerReviveOcr()
    {
        using var region = new ImageRegion(new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(40)), 0, 0);
        Cv2.Rectangle(region.SrcMat, new Rect(0, 994, 1920, 86), new Scalar(215, 225, 235), -1);
        Assert.False(Bv.IsInReviveModal(region));
    }

    [Fact]
    public void ReviveGateSupportsNonContinuousCapture()
    {
        using var backing = new Mat(1100, 1940, MatType.CV_8UC3, Scalar.All(20));
        using var frame = new Mat(backing, new Rect(10, 10, 1920, 1080));
        Cv2.Rectangle(frame, new Rect(815, 996, 290, 48), new Scalar(200, 212, 224), -1);
        Assert.True(Bv.HasReviveButtonBackground(frame));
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
            new BlessingOfTheWelkinMoonTask().Start(ct));
    }
}
