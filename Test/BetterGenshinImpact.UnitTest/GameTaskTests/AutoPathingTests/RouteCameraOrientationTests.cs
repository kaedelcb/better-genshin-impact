using System.Reflection;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.Service;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

[Collection("GlobalConfigService")]
public class RouteCameraOrientationTests : IDisposable
{
    private static readonly PropertyInfo ConfigProperty = typeof(ConfigService).GetProperty(nameof(ConfigService.Config))!;
    private readonly AllConfig? _previousConfig = ConfigService.Config;
    private readonly AllConfig _config = new();

    public RouteCameraOrientationTests() => ConfigProperty.SetValue(null, _config);

    public void Dispose() => ConfigProperty.SetValue(null, _previousConfig);

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void RouteJsonSelectsAlgorithmIndependentlyOfGlobalSetting(int? setting, bool expected)
    {
        _config.PathingConditionConfig.UseNewCameraOrientation = !expected;
        string property = setting.HasValue ? $",\"use_new_camera_orientation\":{setting.Value}" : "";
        var task = PathingTask.BuildFromJson("{\"info\":{\"map_match_method\":\"SIFT\"" + property + "},\"positions\":[]}");

        Assert.Equal(setting ?? 0, task.Info.UseNewCameraOrientation);
        Assert.Equal("SIFT", task.Info.MapMatchMethod);
        Assert.Equal(!expected, CameraOrientationCalculator.UseNewAlgorithm);
        using (CameraOrientationCalculator.BeginRoute(task.Info.UseNewCameraOrientation))
        {
            Assert.Equal(expected, CameraOrientationCalculator.UseNewAlgorithm);
        }
        Assert.Equal(!expected, CameraOrientationCalculator.UseNewAlgorithm);

        string snapshot = JsonSerializer.Serialize(task, PathRecorder.JsonOptions);
        if (setting.GetValueOrDefault() == 0)
            Assert.DoesNotContain("use_new_camera_orientation", snapshot);
        Assert.Equal(setting ?? 0, PathingTask.BuildFromJson(snapshot).Info.UseNewCameraOrientation);
    }

    [Fact]
    public async Task RouteSelectionSurvivesAwaitAndRestoresParentAfterCancellation()
    {
        _config.PathingConditionConfig.UseNewCameraOrientation = false;

        async Task RunCancelledRoute()
        {
            using var scope = CameraOrientationCalculator.BeginRoute(1);
            await Task.Yield();
            Assert.True(CameraOrientationCalculator.UseNewAlgorithm);
            using (CameraOrientationCalculator.BeginRoute(0))
            {
                await Task.Yield();
                Assert.False(CameraOrientationCalculator.UseNewAlgorithm);
            }
            Assert.True(CameraOrientationCalculator.UseNewAlgorithm);
            throw new OperationCanceledException();
        }

        await Assert.ThrowsAsync<OperationCanceledException>(RunCancelledRoute);
        Assert.False(CameraOrientationCalculator.UseNewAlgorithm);
        using var nextRoute = CameraOrientationCalculator.BeginRoute(0);
        Assert.False(CameraOrientationCalculator.UseNewAlgorithm);
    }
}
