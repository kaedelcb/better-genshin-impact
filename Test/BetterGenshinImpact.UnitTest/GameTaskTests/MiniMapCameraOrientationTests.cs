using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class MiniMapCameraOrientationTests
{
    [Theory]
    [InlineData(false, 160, 170, false)]
    [InlineData(true, 160, 170, true)]
    [InlineData(true, 212, 212, false)]
    public void NormalizesNonstandardInputOnlyForNewAlgorithm(bool useNew, int width, int height, bool expectedResize)
    {
        using var miniMap = new Mat(height, width, MatType.CV_8UC3, new Scalar(50, 80, 100));
        using var normalized = MiniMapPreprocessor.NormalizeForNewAlgorithm(miniMap, useNew);

        if (expectedResize)
        {
            Assert.NotNull(normalized);
            Assert.Equal(new Size(212, 212), normalized.Size());
        }
        else
        {
            Assert.Null(normalized);
        }
    }

    [Fact]
    public void NewScoreIsConsistentForStridedInputAndRejectsFullyMaskedInput()
    {
        const int size = MiniMapPreprocessorUtils.Size;
        using var canvas = new Mat(size + 4, size + 4, MatType.CV_8UC3, new Scalar(20, 55, 92));
        using var sample = new Mat(canvas, new Rect(2, 2, size, size));
        Cv2.Ellipse(sample, new Point(size / 2, size / 2), new Size(70, 70), 0, 10, 100,
            new Scalar(108, 135, 157), -1);
        using var copy = sample.Clone();
        using var mask = new Mat(size, size, MatType.CV_8UC1, Scalar.Black);
        using var calculator = new CameraOrientationCalculator();

        var result = calculator.PredictRotation(sample, mask, useNew: true);
        Assert.InRange(result.Item2, 0f, 1f);
        Assert.Equal(result, calculator.PredictRotation(copy, mask, useNew: true));
        mask.SetTo(Scalar.White);
        Assert.Equal(0f, calculator.PredictRotation(sample, mask, useNew: true).Item2);
    }
}
