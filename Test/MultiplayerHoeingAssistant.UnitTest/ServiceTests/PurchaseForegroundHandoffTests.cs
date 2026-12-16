using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

// 单独 testhost；只在本测试自己的 WPF 窗口间交接，不向桌面发送键鼠。
[Collection("TaskCenterPipeTransport")]
public class PurchaseForegroundHandoffTests
{
    [Fact]
    public async Task ActiveAssistantGrantsOnlyBoundProcessAndMinimizesAfterTargetTakesForeground()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
                app.Dispatcher.InvokeAsync(async () =>
                {
                    try { await VerifyAsync(app); done.TrySetResult(); }
                    catch (Exception e) { done.TrySetException(e); }
                    finally { app.Shutdown(); }
                });
                app.Run();
            }
            catch (Exception e) { done.TrySetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(25));
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
    }

    private static async Task VerifyAsync(Application app)
    {
        var previous = BgiExternalClient.PipeNameOverrideForTest;
        await using var pipe = new BgiInstancePipeDouble();
        BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
        pipe.Start();
        using var client = new BgiExternalClient();
        var vm = new MainViewModel();
        var window = new Views.MainWindow(vm) { ShowActivated = true, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        var target = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 50, Height = 50,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        app.MainWindow = window;
        try
        {
            Assert.Equal(BgiExternalLinkState.Ready, await client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            var epoch = client.ServerEpoch!;
            var config = new AssistConfig { BgiPath = Environment.ProcessPath!, ClientInstanceId = Guid.NewGuid().ToString("N"),
                PlayerUid = "main", ActiveRoomProfileId = "local", RoomProfiles = [new() { Id = "local", RoomCode = "room" }] };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            void Set(string name, object value) => typeof(MainViewModel).GetField(name, flags)!.SetValue(vm, value);
            Set("_config", config);
            Set("_externalClient", client);
            vm.RoomCode = "room";
            var round = new ArtifactsPurchaseLocalRound
            {
                Context = new PurchaseContext("batch:1", "main", "main", new Dictionary<string, string>()),
                Group = "group", Epoch = new BgiEpoch { ProcessId = epoch.ProcessId, StartTicksUtc = epoch.StartTicksUtc - 1 }
            };
            var state = new ArtifactsPurchaseLocalState { Round = round,
                Identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])! };
            Set("_purchaseState", state);
            target.Show();
            window.Show();
            window.Activate();
            await Task.Delay(120);
            Assert.True(PurchaseForegroundHandoff.IsForeground(window), "当前 Windows 桌面未授予隔离助手测试窗口前台");
            await vm.MinimizeForPurchaseRoundAsync(round, default);
            Assert.DoesNotContain("交接激活权限", vm.CommandLogsText);
            round.Epoch = epoch;
            await vm.MinimizeForPurchaseRoundAsync(round, default);
            Assert.Contains($"PID={epoch.ProcessId}，授权=True", vm.CommandLogsText);
            Assert.Equal(WindowState.Normal, window.WindowState);
            var handle = new WindowInteropHelper(target).Handle;
            Assert.False(PurchaseForegroundHandoff.IsLocalGame(handle));
            var stale = PurchaseForegroundHandoff.MinimizeOnceGameActiveAsync(window, () => false, h => h == handle,
                _ => throw new Exception("切换目标后不得收起窗口"), default);
            Assert.True(target.Activate());
            await stale;
            Assert.Equal(WindowState.Normal, window.WindowState);
            Assert.False(PurchaseForegroundHandoff.Grant(window, epoch.ProcessId, _ => { }));
            await PurchaseForegroundHandoff.MinimizeOnceGameActiveAsync(window, () => true, h => h == handle, _ => { }, default);
            Assert.Equal(WindowState.Minimized, window.WindowState);
            Assert.True(PurchaseForegroundHandoff.IsForeground(target));
        }
        finally
        {
            BgiExternalClient.PipeNameOverrideForTest = previous;
            target.Close();
            window.Close();
            vm.Shutdown();
        }
    }
}
