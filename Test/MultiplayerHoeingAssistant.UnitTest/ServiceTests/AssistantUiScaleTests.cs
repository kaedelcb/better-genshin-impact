using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class AssistantUiScaleTests
{
    [Fact]
    public void NewOrInvalidPreferencesFollowWindows()
    {
        using var data = new TestData();
        Assert.Equal(new AssistantUiScalePreference(false, 100), data.Store.Load());
        Assert.False(File.Exists(data.FilePath));

        File.WriteAllText(data.FilePath, "{\"Enabled\":true,\"Percent\":999}");
        Assert.Equal(new AssistantUiScalePreference(false, 100), data.Store.Load());
        File.WriteAllText(data.FilePath, "{");
        Assert.Equal(new AssistantUiScalePreference(false, 100), data.Store.Load());
        Assert.Equal("{", File.ReadAllText(data.FilePath));
    }

    [Theory]
    [InlineData(125, 1, 1920, 1040, 1.25)]
    [InlineData(125, 2.5, 1536, 824, .5)]
    [InlineData(250, 2.5, 1536, 824, 1)]
    [InlineData(250, 1, 1920, 1040, .95 * 1040 / 720)]
    [InlineData(250, 1, 1024, 900, .95 * 1024 / 980)]
    public void AbsoluteScaleRespectsBothWorkAreaDimensions(int percent, double dpi, double workWidth, double workHeight,
        double expected)
    {
        Assert.Equal(expected, AssistantUiScale.CalculateLayoutScale(percent, dpi,
            new Size(980, 720), new Size(workWidth, workHeight)), precision: 8);
    }

    [Fact]
    public void SwitchingBetweenOversizedPresetsUpdatesTheRequestEvenWhenTheLayoutCannotGrow()
    {
        var minimum = new Size(980, 720);
        var workArea = new Size(1920, 1040);
        var at225 = AssistantUiScale.CalculateLayoutScale(225, 1, minimum, workArea) * 100;
        var at250 = AssistantUiScale.CalculateLayoutScale(250, 1, minimum, workArea) * 100;
        Assert.Equal(at225, at250);

        var first = AssistantUiScale.DescribeScale(true, 225, at225);
        var second = AssistantUiScale.DescribeScale(true, 250, at250);
        Assert.Equal(first.Summary, second.Summary);
        Assert.Contains($"{at225:0.#}%", second.Summary);
        Assert.Contains("225%", first.LimitNotice);
        Assert.Contains("250%", second.LimitNotice);
        Assert.Equal(("自定义 125%", null), AssistantUiScale.DescribeScale(true, 125, 125));
        Assert.Equal(("跟随 Windows", null), AssistantUiScale.DescribeScale(false, 250, 100));
    }

    // Exercise a real WPF layout: scale must visibly resize controls, not just save the preference.
    [Fact]
    public async Task LayoutUpdatesImmediatelyAndTheLastChoiceSurvivesTurningItOff()
    {
        using var data = new TestData();
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            try
            {
                var probe = new Border { Width = 100, Height = 40 };
                var root = new Grid();
                root.Children.Add(probe);
                var window = new Window { Content = root, Width = 420, Height = 330, MinWidth = 300, MinHeight = 200 };
                var controller = new AssistantUiScale(window, root, data.Store);
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    var dpi = VisualTreeHelper.GetDpi(window).DpiScaleX;
                    double ProbeWidth() => probe.TransformToAncestor(window).TransformBounds(new Rect(probe.RenderSize)).Width;
                    Assert.False(controller.Enabled);
                    Assert.Equal(100, ProbeWidth(), precision: 2);

                    controller.Enabled = true;
                    controller.Percent = 125;
                    window.UpdateLayout();
                    Assert.Equal(125, ProbeWidth() * dpi, precision: 2);
                    Assert.Equal(new AssistantUiScalePreference(true, 125), data.Store.Load());

                    controller.Enabled = false;
                    window.UpdateLayout();
                    Assert.Equal(100, ProbeWidth(), precision: 2);
                    Assert.Equal(new AssistantUiScalePreference(false, 125), data.Store.Load());

                    controller.Enabled = true;
                    window.UpdateLayout();
                    Assert.Equal(125, ProbeWidth() * dpi, precision: 2);
                }
                finally { window.Close(); }
                result.SetResult();
            }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class TestData : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("assistant-ui-scale-").FullName;
        public string FilePath => Path.Combine(_directory, "assistant-ui-scale.json");
        public AssistantUiScaleStore Store => new(_directory);
        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
