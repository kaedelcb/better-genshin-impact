using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class QuickStartTests
{
    private static readonly QuickStartSettings Quick = new() { Enabled = true, WorkflowId = "wf-quick-test" };
    private static readonly DateTimeOffset Opened = new(2026, 12, 16, 7, 30, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData("08:00", "10:00", 7, 59, false)]
    [InlineData("08:00", "10:00", 8, 0, true)]
    [InlineData("08:00", "10:00", 9, 59, true)]
    [InlineData("08:00", "10:00", 10, 0, false)]
    [InlineData("22:00", "02:00", 23, 30, true)]
    [InlineData("22:00", "02:00", 0, 30, true)]
    [InlineData("22:00", "02:00", 2, 0, false)]
    public void WindowOnlyFiltersLaunch(string start, string end, int hour, int minute, bool allowed)
    {
        var time = new DateTimeOffset(2026, 12, 16, hour, minute, 31, Opened.Offset);
        var settings = Quick with { LimitWindow = true, Start = start, End = end, RepeatDaily = true };
        Assert.Equal(allowed ? time.DateTime : (DateTime?)null, settings.FirstDue(time));
        Assert.Null(settings.NextDue(time.DateTime, time.DateTime));
    }

    [Fact]
    public void ClockIgnoresWindowAndOnlyRepeatsWhenRequested()
    {
        var at = Opened.Date.AddHours(8);
        var clock = Quick with { Scheduled = true, LimitWindow = true, Start = "11:00" };
        Assert.Equal(at, clock.FirstDue(Opened));
        Assert.Equal(at, clock.FirstDue(Opened.AddMinutes(30).AddSeconds(40)));
        Assert.Equal(at.AddDays(1), clock.FirstDue(Opened.AddMinutes(31)));
        Assert.Null(clock.NextDue(at, at));
        var daily = clock with { RepeatDaily = true };
        Assert.Equal(at.AddDays(1), daily.NextDue(at, at));
        Assert.Equal(at.AddDays(3), daily.NextDue(at, at.AddDays(2).AddHours(1)));
    }

    [Fact]
    public void DefaultAndInvalidSettingsNeverStart()
    {
        Assert.Equal(AssistantFirstPage.Home, new AssistConfig().FirstPage);
        Assert.Null(new AssistConfig().QuickStart.FirstDue(Opened));
        Assert.Equal(Opened.DateTime, Quick.FirstDue(Opened));
        Assert.Null((Quick with { WorkflowId = "" }).FirstDue(Opened));
        Assert.Null((Quick with { LimitWindow = true, End = "08:00" }).FirstDue(Opened));
        Assert.Null((Quick with { Scheduled = true, TriggerTime = "25:00" }).FirstDue(Opened));
    }

    [Fact]
    public async Task RealWindowKeepsHeaderHeightPersistsChoicesAndCancelsPendingStart()
    {
        Assert.True(AssistantDataDirectory.IsExplicit, "需要隔离 NEXUSBGI_DATA_ROOT");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var manager = new AssistConfigManager();
                var config = new AssistConfig { StandaloneMode = true, DisclaimerAccepted = true, FirstPage = AssistantFirstPage.StartupCenter };
                var main = new MainViewModel();
                void Set(string name, object value) => typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, value);
                Set("_config", config);
                Set("_configManager", manager);
                new WorkflowStore(WorkflowStore.DefaultFlowsDir()).Save(new WorkflowDocument
                {
                    WorkflowId = Quick.WorkflowId, Name = "隔离测试计划", Activation = new() { Status = "active" },
                    Nodes = [new() { NodeId = "end", Kind = "control.end" }]
                }, null);
                window = new MainWindow(main) { Width = 980, Height = 720, ShowActivated = false, ShowInTaskbar = false, Left = -16000, Top = -16000 };
                var shell = window.Mistletoe;
                shell.PrepareFirstPage(config, Opened, false);
                Assert.Equal(AppPage.Mistletoe, main.CurrentPage);
                Assert.Equal(0, shell.SelectedTabIndex);
                window.Show();
                window.UpdateLayout();
                var page = Find<MistletoePage>(window)!;
                var header = (Grid)page.FindName("MistletoeHeader");
                var height = header.ActualHeight;
                Assert.True(height > 0);
                shell.SelectedTabIndex = 1;
                shell.TaskCenter.RefreshCommand.Execute(null);
                window.UpdateLayout();
                var entry = Find<QuickStartControl>(page)!;
                Assert.True(entry.IsVisible);
                Assert.Equal(height, header.ActualHeight);
                T Control<T>(string name) => Assert.IsType<T>(entry.FindName(name));
                void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var toggle = Control<CheckBox>("Switch");
                Click(toggle);
                var popup = Control<Popup>("Editor");
                Assert.True(popup.IsOpen);
                Assert.False(main.QuickStart.Enabled);
                var plans = Control<ComboBox>("Plans");
                plans.SelectedValue = Quick.WorkflowId;
                Assert.NotNull(plans.SelectedItem);
                plans.UpdateLayout();
                Assert.Equal("隔离测试计划", Find<TextBlock>(plans)?.Text);
                Assert.False(Control<TimeOfDayPicker>("AtTime").ShowSeconds);
                var limit = Control<CheckBox>("Limited");
                limit.IsChecked = true;
                Click(limit);
                Assert.Equal(Visibility.Visible, Control<StackPanel>("WindowTimes").Visibility);
                Control<TimeOfDayPicker>("UntilTime").Value = "08:00";
                Click(Control<Button>("Save"));
                Assert.True(popup.IsOpen);
                Assert.False(config.QuickStart.Enabled);
                Control<TimeOfDayPicker>("UntilTime").Value = "10:00";
                Control<RadioButton>("Scheduled").IsChecked = true;
                Assert.Equal(Visibility.Collapsed, Control<StackPanel>("ImmediateOptions").Visibility);
                var now = DateTimeOffset.Now;
                Control<TimeOfDayPicker>("AtTime").Value = now.AddHours(1).ToString("HH:mm");
                Click(Control<Button>("Save"));
                Assert.False(popup.IsOpen);
                Assert.True(manager.Load().QuickStart.Scheduled);
                Assert.Equal(Quick.WorkflowId, manager.Load().QuickStart.WorkflowId);
                window.UpdateLayout();
                Assert.Equal(height, header.ActualHeight);
                Assert.True(toggle.IsChecked);
                shell.SelectedTabIndex = 0;
                shell.PrepareFirstPage(manager.Load(), now, false);
                Assert.Equal(1, shell.SelectedTabIndex);
                shell.OnAppInitialized();
                Assert.True(shell.HasPendingQuickStart, shell.QuickStartHint);
                Assert.Contains("等待", shell.QuickStartHint);
                main.CurrentPage = AppPage.Settings;
                window.UpdateLayout();
                var settingsPage = Find<SettingsPage>(window)!;
                var hideBgi = (CheckBox)settingsPage.FindName("HideBgiBox");
                ((Expander)settingsPage.FindName("StartupPolicyCard")).IsExpanded = true;
                window.UpdateLayout();
                Assert.True(hideBgi.IsVisible);
                Assert.False(hideBgi.IsChecked);
                hideBgi.IsChecked = true;
                Assert.True(manager.Load().HideBgi);
                hideBgi.IsChecked = false;
                Assert.False(manager.Load().HideBgi);
                var card = (Expander)settingsPage.FindName("FirstPageCard");
                var choices = (ListBox)settingsPage.FindName("FirstPageChoices");
                var oldHeight = ((FrameworkElement)card.Parent).ActualHeight;
                card.IsExpanded = true;
                window.UpdateLayout();
                Assert.True(choices.IsVisible);
                Assert.Equal(3, choices.Items.Count);
                Assert.Equal(oldHeight, ((FrameworkElement)card.Parent).ActualHeight);
                Assert.Equal(AssistantFirstPage.StartupCenter, choices.SelectedValue);
                choices.SelectedIndex = 0;
                Assert.Equal(AssistantFirstPage.Home, manager.Load().FirstPage);
                Assert.True(shell.HasPendingQuickStart);
                main.CurrentPage = AppPage.Mistletoe;
                Click(toggle);
                Assert.False(shell.HasPendingQuickStart);
                Assert.False(manager.Load().QuickStart.Enabled);
                shell.OnAppInitialized();
                Assert.False(shell.HasPendingQuickStart);
                VerifyRemoteQuickStart(window, config, manager);
                VerifyTaskCenterLaunch(Quick with { LimitWindow = true }, Opened, false);
                VerifyTaskCenterLaunch(Quick with { LimitWindow = true }, Opened.AddHours(1), true);
                VerifyTaskCenterLaunch(Quick, Opened, false, explicitPlan: true);
                VerifyTaskCenterLaunch(Quick with { WorkflowId = "missing" }, Opened, false);
                var due = DateTimeOffset.Now.AddMinutes(-1);
                VerifyTaskCenterLaunch(Quick with { Scheduled = true, TriggerTime = due.ToString("HH:mm") }, due.AddMinutes(-10), true);
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
            finally { window?.Mistletoe.PrepareForApplicationExit(); window?.Close(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(35));
    }

    private static void VerifyRemoteQuickStart(MainWindow executor, AssistConfig config, AssistConfigManager manager)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        config.PlayerUid = "quick-test";
        config.ClientInstanceId = "quick-executor";
        config.ControlRoomPassword = Guid.NewGuid().ToString("N");
        executor.ViewModel.RoomCode = "quick-room";
        var local = new AssistConfig { ObserverMode = true, StandaloneMode = true, PlayerUid = config.PlayerUid,
            ControlRoomPassword = config.ControlRoomPassword, QuickStart = Quick with { WorkflowId = "monitor-only" } };
        var monitor = new MainViewModel { RoomCode = executor.ViewModel.RoomCode, CurrentPage = AppPage.Mistletoe };
        typeof(MainViewModel).GetField("_config", flags)!.SetValue(monitor, local);
        var target = new RemoteCenterTarget { PlayerUid = config.PlayerUid, ClientInstanceId = config.ClientInstanceId,
            PlayerName = "隔离执行端", ForceLocal = true, Online = true };
        monitor.RemoteCenterTargets.Add(target);
        // 同一测试进程内只替代端点发现，连接、读写和回执都走正式中心通道。
        typeof(MainViewModel).GetMethod("StartLocalCenterChannel", flags)!.Invoke(executor.ViewModel, null);
        using var channel = Assert.IsType<LocalConfigEditChannel>(typeof(MainViewModel).GetField("_localCenterChannel", flags)!.GetValue(executor.ViewModel));
        var endpoints = (System.Collections.Concurrent.ConcurrentDictionary<string, LocalConfigEditChannel.Endpoint>)
            typeof(MainViewModel).GetField("_localCenterEndpoints", flags)!.GetValue(monitor)!;
        endpoints[monitor.GetRemoteCenterScopeKey(target)] = channel.Address with { ServerUrl = config.ServerUrl };
        var window = new MainWindow(monitor) { Width = 1360, Height = 780, ShowActivated = false, ShowInTaskbar = false, Left = -16000, Top = -16000 };
        void PumpUntil(Func<bool> ready)
        {
            var limit = DateTime.UtcNow.AddSeconds(5);
            while (!ready() && DateTime.UtcNow < limit)
            {
                var frame = new DispatcherFrame();
                window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                Thread.Sleep(10);
            }
            window.UpdateLayout();
            Assert.True(ready(), window.ActiveMistletoe.QuickStartHint);
        }
        try
        {
            window.Show();
            window.UpdateLayout();
            var page = Find<MistletoePage>(window)!;
            var entry = Find<QuickStartControl>(page)!;
            Assert.False(entry.IsVisible);
            var connect = window.ShowRemoteMistletoeAsync(target);
            PumpUntil(() => connect.IsCompleted);
            Assert.Null(connect.GetAwaiter().GetResult());
            var remote = window.ActiveMistletoe;
            var remoteHide = (CheckBox)page.FindName("RemoteHideBgiBox");
            Assert.True(remoteHide.IsEnabled);
            Assert.False(remoteHide.IsChecked);
            remoteHide.IsChecked = true;
            PumpUntil(() => remote.CanEditRemoteHideBgi && remote.RemoteHideBgi);
            Assert.True(manager.Load().HideBgi);
            Assert.False(local.HideBgi);
            var staleHide = monitor.RequestRemoteCenterAsync(target, "startup.hideBgi.save", false, "0");
            PumpUntil(() => staleHide.IsCompleted);
            Assert.Equal("rejected", staleHide.GetAwaiter().GetResult().Status);
            Assert.True(manager.Load().HideBgi);
            remoteHide.IsChecked = false;
            PumpUntil(() => remote.CanEditRemoteHideBgi && !remote.RemoteHideBgi);
            Assert.False(manager.Load().HideBgi);
            remote.SelectedTabIndex = 1;
            PumpUntil(() => entry.IsVisible && remote.TaskCenter.BasicFlows.Any(f => f.WorkflowId == Quick.WorkflowId));
            Assert.Equal(config.QuickStart, remote.QuickStart);
            var toggle = (CheckBox)entry.FindName("Switch");
            Assert.False(toggle.IsChecked);
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var popup = (Popup)entry.FindName("Editor");
            var plans = (ComboBox)entry.FindName("Plans");
            Assert.True(popup.IsOpen);
            plans.UpdateLayout();
            Assert.Equal("隔离测试计划", Find<TextBlock>(plans)?.Text);
            ((RadioButton)entry.FindName("Immediate")).IsChecked = true;
            ((CheckBox)entry.FindName("Limited")).IsChecked = false;
            ((Button)entry.FindName("Save")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(() => !popup.IsOpen && toggle.IsChecked == true);
            Assert.Equal(Quick.WorkflowId, manager.Load().QuickStart.WorkflowId);
            Assert.True(manager.Load().QuickStart.Enabled);
            Assert.False(manager.Load().QuickStart.Scheduled);
            Assert.Equal("monitor-only", monitor.QuickStart.WorkflowId);
            var saved = config.QuickStart;
            var stale = monitor.RequestRemoteCenterAsync(target, "startup.quickStart.save", saved with { Enabled = false }, "outdated");
            PumpUntil(() => stale.IsCompleted);
            Assert.Equal("rejected", stale.GetAwaiter().GetResult().Status);
            var missing = remote.SaveQuickStartAsync(saved, saved with { WorkflowId = "missing" });
            PumpUntil(() => missing.IsCompleted);
            Assert.Contains("不可用", missing.GetAwaiter().GetResult());
            Assert.Equal(saved, manager.Load().QuickStart);
            var reload = window.ReloadRemoteMistletoeAsync();
            PumpUntil(() => reload.IsCompleted);
            Assert.Null(reload.GetAwaiter().GetResult());
            window.ActiveMistletoe.SelectedTabIndex = 1;
            PumpUntil(() => entry.IsVisible && toggle.IsChecked == true);
            Assert.Equal(config.QuickStart, window.ActiveMistletoe.QuickStart);
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(() => toggle.IsChecked == false);
            Assert.False(manager.Load().QuickStart.Enabled);
            Assert.True(monitor.QuickStart.Enabled);
            Assert.True(executor.ViewModel.SaveStartupPreferences(config.FirstPage, saved));
            PumpUntil(() => toggle.IsChecked == true);
            Assert.Equal(saved, window.ActiveMistletoe.QuickStart);
            Assert.True(executor.ViewModel.SaveStartupPreferences(config.FirstPage, saved with { Enabled = false }));
            var disconnect = window.ShowLocalMistletoeAsync();
            PumpUntil(() => disconnect.IsCompleted);
            Assert.Null(disconnect.GetAwaiter().GetResult());
            Assert.False(entry.IsVisible);
        }
        finally { window.ActiveMistletoe.PrepareForApplicationExit(); window.Mistletoe.PrepareForApplicationExit(); window.Close(); }
    }

    // 只替换 BGI 边界。助手的初始化、目标选择、受理、实际节点提交都走正式入口。
    private static void VerifyTaskCenterLaunch(QuickStartSettings settings, DateTimeOffset openedAt, bool shouldExecute, bool explicitPlan = false)
    {
        var dir = Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N"));
        var port = new LocalPort();
        var host = new TaskCenterHost(Path.Combine(dir, "flows"), Path.Combine(dir, "runs"), Path.Combine(dir, "catalog.json"),
            () => null, null, (_, store, runs) => new WorkflowRunner(store, runs, port, port, port), () => (true, null), () => true);
        var manualOverride = false;
        host.RoomOrchestrationNewIntent = _ => manualOverride = true;
        foreach (var id in new[] { "other", Quick.WorkflowId })
            host.Workflows.Save(new WorkflowDocument
            {
                Name = "同名计划", WorkflowId = id, Activation = new() { Status = "active" },
                Nodes = [new() { NodeId = "n-1", Kind = "resource.oneDragonConfig", Ref = new() { Config = "测试", Revision = "r1" } }]
            }, null);
        var config = new AssistConfig { QuickStart = settings, StandaloneMode = true };
        var main = new MainViewModel();
        typeof(MainViewModel).GetField("_taskCenterHost", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, host);
        typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, config);
        var vm = new MistletoeViewModel(main);
        try
        {
            vm.PrepareFirstPage(config, openedAt, explicitPlan);
            Assert.Equal(AppPage.Mistletoe, main.CurrentPage);
            Assert.Equal(1, vm.SelectedTabIndex);
            vm.OnAppInitialized();
            vm.OnAppInitialized();
            var until = DateTime.UtcNow.AddSeconds(5);
            while ((vm.HasPendingQuickStart || (shouldExecute && port.Submitted.IsEmpty)) && DateTime.UtcNow < until)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                Thread.Sleep(10);
            }
            Assert.False(vm.HasPendingQuickStart, vm.QuickStartHint);
            Assert.False(manualOverride);
            if (shouldExecute)
            {
                Assert.True(!port.Submitted.IsEmpty, vm.QuickStartHint);
                Assert.Equal(settings.WorkflowId, Assert.Single(port.Submitted));
                Assert.Contains("快速启动受理", Assert.Single(host.Runs.List()).Note);
            }
            else Assert.Empty(port.Submitted);
        }
        finally { vm.PrepareForApplicationExit(); _ = host.ShutdownAsync(); }
    }

    private sealed class LocalPort : IWorkflowExecutionBoundary, IWorkflowPrerequisiteAdapter, IWorkflowTerminalExecutor
    {
        public bool SingleNativeSupported => true;
        public System.Collections.Concurrent.ConcurrentQueue<string> Submitted { get; } = new();
        public Task<WorkflowStopAuthorityRecord?> AcquireStopAuthorityAsync(string id, long stamp, CancellationToken ct)
            => Task.FromResult<WorkflowStopAuthorityRecord?>(new("42:99", 1, id, stamp, System.Diagnostics.Stopwatch.Frequency));
        public Task<BoundarySubmitResult> SubmitAsync(WorkflowSubmitRequest request, CancellationToken ct)
        {
            TaskCenter.TerminalReleaseFixtureFacts.FreezeBody(request);
            Submitted.Enqueue(request.Run.WorkflowId);
            return Task.FromResult(BoundarySubmitResult.AcceptedWith("test-job"));
        }
        public Task<BoundaryTerminalResult> AwaitTerminalAsync(string id, CancellationToken ct)
            => Task.FromResult(BoundaryTerminalResult.Observed("succeeded"));
        public Task<PrerequisiteResult> ExecuteAsync(WorkflowStrategy strategy, WorkflowRunRecord run, WorkflowNodeOccurrence occurrence, CancellationToken ct)
            => Task.FromResult(PrerequisiteResult.ProceedInstance);
        public Task<TerminalExecutionResult> ExecuteAsync(WorkflowTerminalAction action, WorkflowRunRecord run, CancellationToken ct)
            => Task.FromResult(TerminalExecutionResult.Executed(null));
    }

    private static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Find<T>(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }
}
