using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class StartupBgiLaunchUiTests
{
    [Fact]
    public async Task ProductionNodeEditorSelectsTargetsAndKeepsManualArguments()
    {
        Assert.True(AssistantDataDirectory.IsExplicit, "必须使用隔离助手数据根");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            MistletoeViewModel? shell = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var store = new StartupFlowStore();
                store.SaveConfirmed(new StartupFlowConfig { Steps = [new StartupStep
                {
                    Id = "startup-picker-ui", Kind = StartupStepKinds.StartBgi, Arguments = "start --example"
                }] });
                var main = new MainViewModel();
                typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(main, new AssistConfig { RoomProfiles = [new AssistantRoomProfile { Id = "B", Name = "乙房" }] });
                window = new MainWindow(main) { Width = 1200, Height = 820, ShowActivated = false, Left = -16000, Top = -16000 };
                main.CurrentPage = AppPage.Mistletoe;
                window.Show();
                shell = window.Mistletoe;
                shell.SelectedTabIndex = 0;
                var step = Assert.Single(shell.RootChain.Steps);
                shell.ToggleSelectCommand.Execute(step);
                window.UpdateLayout();
                var modes = Find<ComboBox>(window, x => AutomationProperties.GetName(x) == "BGI 启动方式" && x.IsVisible);
                Assert.NotNull(modes);
                Assert.Equal("arguments", modes!.SelectedValue);
                Assert.Equal(5, modes.Items.Count);
                var manual = Find<TextBox>(window, x => AutomationProperties.GetName(x) == "BGI 自定义启动参数");
                Assert.True(manual!.IsVisible);
                Assert.Equal("start --example", manual.Text);

                modes.SelectedValue = "group";
                PumpUntil(() => !step.IsBgiCatalogBusy);
                var catalog = new CompletionTargetCatalog([new("wf-ui", "计划 A", "r1", [])], null,
                    ConfigGroups: ["同名任务", "配置组 B"], OneClickConfigs: ["同名任务", "一条龙 B"]);
                step.ApplyBgiLaunchCatalog(catalog);
                window.UpdateLayout();
                var targets = Find<ComboBox>(window, x => AutomationProperties.GetName(x) == "配置组" && x.IsVisible);
                Assert.NotNull(targets);
                Assert.Null(targets!.SelectedItem);
                Assert.False(manual.IsVisible);
                var restart = Find<CheckBox>(window, x => Equals(x.Content, "启动前先关闭 BGI") && ReferenceEquals(x.DataContext, step));
                Assert.NotNull(restart);
                Assert.True(restart!.IsChecked);
                Assert.False(restart.IsEnabled);
                targets.SelectedItem = targets.Items.Cast<StartupBgiLaunchTargetChoice>().First(x => x.Display == "同名任务");
                Assert.Equal("同名任务", step.Model.TaskName);
                modes.SelectedValue = "onedragon";
                PumpUntil(() => !step.IsBgiCatalogBusy);
                step.ApplyBgiLaunchCatalog(catalog);
                Assert.Null(step.SelectedBgiLaunchTarget); // 相同名称的另一类任务必须明确重新选择。
                modes.SelectedValue = "workflow";
                PumpUntil(() => !step.IsBgiCatalogBusy);
                step.ApplyBgiLaunchCatalog(catalog);
                step.SelectedBgiLaunchTarget = step.BgiLaunchTargets.Single();
                Assert.Equal("wf-ui", step.Model.TaskCenterFlowId);
                Assert.False(step.KillBeforeStart);
                modes.SelectedValue = "arguments";
                Assert.Equal("start --example", step.Model.Arguments);
                Assert.False(step.KillBeforeStart);
                shell.SaveNow();
                var persisted = Assert.Single(store.LoadChecked().Config.Steps);
                Assert.Equal("arguments", persisted.BgiLaunchMode);
                Assert.Equal("start --example", persisted.Arguments);
                foreach (var kind in new[] { StartupStepKinds.SwitchAssistantRoom, StartupStepKinds.NotifyOnline })
                {
                    Assert.Contains(shell.RootChain.ActionKinds, k => k.Key == kind);
                    shell.RootChain.AddStepCommand.Execute(kind);
                    window.UpdateLayout();
                    var room = Find<ComboBox>(window, c => c.IsVisible && AutomationProperties.GetName(c) == "目标房间");
                    Assert.NotNull(room);
                    room!.SelectedValue = "B";
                    Assert.Equal("B", shell.RootChain.Steps.Last().Model.RoomProfileId);
                    if (kind == StartupStepKinds.NotifyOnline)
                    {
                        room.SelectedValue = "";
                        Assert.Null(shell.RootChain.Steps.Last().Model.RoomProfileId);
                    }
                }
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
            finally
            {
                shell?.PrepareForApplicationExit();
                shell?.TaskCenter.StopAutoRefresh();
                if (shell is not null)
                    ((DispatcherTimer)typeof(MistletoeViewModel).GetField("_bgiStatusRefresh", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!).Stop();
                window?.Close();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static T? Find<T>(DependencyObject root, Func<T, bool> predicate) where T : DependencyObject
    {
        if (root is T found && predicate(found)) return found;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Find(VisualTreeHelper.GetChild(root, i), predicate) is { } child) return child;
        return null;
    }

    private static void PumpUntil(Func<bool> predicate)
    {
        var end = DateTime.UtcNow.AddSeconds(4);
        while (!predicate() && DateTime.UtcNow < end)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
        Assert.True(predicate());
    }
}
