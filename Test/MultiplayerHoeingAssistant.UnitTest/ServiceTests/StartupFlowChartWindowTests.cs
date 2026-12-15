using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class StartupFlowChartWindowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BranchExitsConnectFromTheirCardsToTheNextWait(bool nested)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var shorterBranch = new StartupStep { Kind = StartupStepKinds.Wait, Name = "分支等待" };
                var fireTail = new StartupStep { Kind = StartupStepKinds.Wait, Name = "触发链尾" };
                var timer = new StartupStep
                {
                    Kind = StartupStepKinds.TimerTrigger, Name = "定时节点",
                    FireSteps = [new() { Kind = StartupStepKinds.Wait }, fireTail],
                };
                var next = new StartupStep { Kind = StartupStepKinds.Wait, Name = "汇合后等待", WaitSeconds = 120 };
                var jump = new StartupStep { Kind = StartupStepKinds.JumpTo, Name = "跳转终点", JumpTargetId = timer.Id };
                var condition = new StartupStep { Kind = StartupStepKinds.Weekday, NodeType = "condition" };
                if (nested)
                {
                    condition.TrueSteps = [new StartupStep
                    {
                        Kind = StartupStepKinds.Weekday, NodeType = "condition",
                        TrueSteps = [shorterBranch], FalseSteps = [timer],
                    }];
                    condition.FalseSteps = [jump];
                }
                else
                {
                    condition.TrueSteps = [shorterBranch];
                    condition.FalseSteps = [timer];
                }

                var vm = new MistletoeViewModel(new MainViewModel(), remoteTarget: new RemoteCenterTarget(),
                    remoteSnapshot: new RemoteStartupSnapshot { Schemes = [], Config = new StartupFlowConfig { Steps = [condition, next] } });
                Window? window = null;
                try
                {
                    window = FlowChartWindow.Show(vm.RootChain, _ => { }, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<object>());
                    window.UpdateLayout();
                    var chart = Assert.IsType<Canvas>(window.FindName("ChartCanvas"));
                    var elements = Descendants(chart).ToArray();
                    Point CardEdge(StartupStep step, bool bottom)
                    {
                        var label = Assert.Single(elements.OfType<TextBlock>(), t => t.Text == step.Name);
                        DependencyObject card = label;
                        while (VisualTreeHelper.GetParent(card) is not Canvas)
                            card = VisualTreeHelper.GetParent(card);
                        var border = Assert.IsType<Border>(card);
                        return border.TranslatePoint(new Point(border.ActualWidth / 2, bottom ? border.ActualHeight : 0), chart);
                    }

                    var solidLines = elements.OfType<Polyline>().Where(line => line.StrokeDashArray.Count == 0)
                        .Select(line => line.Points.Select(p => line.TranslatePoint(p, chart)).ToArray()).ToArray();
                    var arrival = CardEdge(next, bottom: false);
                    var incoming = Assert.Single(solidLines, line => line[^1] == arrival);
                    var merge = incoming[0];
                    foreach (var step in new[] { shorterBranch, timer })
                        Assert.Contains(solidLines, line => line[0] == CardEdge(step, bottom: true) && line[^1] == merge);
                    Assert.DoesNotContain(solidLines, line => line[0] == CardEdge(fireTail, bottom: true));
                    if (nested)
                        Assert.DoesNotContain(solidLines, line => line[0] == CardEdge(jump, bottom: true));
                }
                finally
                {
                    window?.Close();
                    vm.StopRemoteRefresh();
                }
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
