using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    private static JsonNode UuReady(bool loggedIn) => new JsonObject
    {
        ["serviceStatus"] = "running", ["networkStatus"] = "connected", ["isLoggedIn"] = loggedIn
    };

    [Fact]
    public async Task UuLaunch_GatewayRequiresPermissionAndExactTarget()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Directory.CreateDirectory(Path.Combine(AssistantDataDirectory.Root, "uu-server")).FullName;
        await using var server = CreateLogServer(root);
        await server.StartAsync();
        var url = server.Urls.Single();
        var room = "uu-" + Guid.NewGuid().ToString("N")[..10];
        await using var sender = new SignalRClient();
        await using var target = new SignalRClient();
        await sender.ConnectAsync(url, room, "test-only", "sender", "甲", [], clientInstanceId: "first");
        await target.ConnectAsync(url, room, "test-only", "target", "乙", [], clientInstanceId: "second");
        var launched = 0;
        var checkedStatus = 0;
        target.CanReceiveUuLaunch = () => true;
        target.CreateUuClient = () => new UuRemoteClient((args, code, _) =>
        {
            Assert.Equal(new[] { "status" }, args);
            Assert.Null(code);
            checkedStatus++;
            return Task.FromResult(launched == 0 ? null : UuReady(false));
        }, () => launched++);
        Task<string> Request(string instance = "second") => sender.RequestUuLaunchAsync("target", instance,
            HostMachineIdentity.Current, CancellationToken.None);
        var store = new UuShortcutStore(url, room, "target");
        Assert.Equal("not_allowed", await Request());
        Assert.Equal(0, checkedStatus);
        var grant = new UuShortcut("sender", "甲", "", "", true);
        store.Save(grant, null);
        Assert.Null(new UuShortcutStore(url, room + "2", "target").Find("sender"));
        Assert.Equal("target_changed", await Request("wrong"));
        Assert.Equal(0, launched);
        Assert.Equal("ready", await Request());
        Assert.Equal("ready", await Request());
        Assert.Equal(1, launched);
        store.Save(grant with { AllowLaunch = false }, grant);
        Assert.Equal("not_allowed", await Request());
        Assert.Equal(3, checkedStatus);
        await server.StopAsync();
    }

    [Fact]
    public async Task UuConsole_NoConsoleRevocationOrSessionChangeNeverReportsSuccess()
    {
        var attempts = 0;
        Task Restart(Func<bool> check)
        {
            Assert.True(check());
            attempts++;
            return Task.CompletedTask;
        }
        var desktop = new UuConsoleService.Desktop(1, 123, [2]);
        Assert.Equal("no_console", await UuConsoleService.RestoreCoreAsync(
            () => new(uint.MaxValue, 0, []), Restart, () => true, default));
        var checks = 0;
        Assert.Equal("expired", await UuConsoleService.RestoreCoreAsync(() => desktop, Restart, () => ++checks == 1, default));
        Assert.Equal(0, attempts);
        Assert.Equal("target_changed", await UuConsoleService.RestoreCoreAsync(
            () => attempts == 0 ? desktop : new(1, 124, [1]), Restart, () => true, default));
        Assert.Equal(1, attempts);
        Assert.False(new UuConsoleService.Desktop(1, 123, [1, 2]).OnConsole);
        Assert.False(new UuConsoleService.Desktop(1, 123, []).OnConsole);
    }

    [Fact]
    public async Task UuConsole_ServiceRestartAloneCannotConfirmSwitch()
    {
        Assert.Equal("wrong_session", await UuConsoleService.RestoreCoreAsync(
            () => new(1, 123, [2]), _ => Task.CompletedTask, () => true, default));
    }

    [Fact]
    public async Task UuLaunch_RevocationBeforeLaunchAndLoginCheck()
    {
        var launched = false;
        var fake = new UuRemoteClient((_, _, _) => Task.FromResult<JsonNode?>(null), () => launched = true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => fake.EnsureReadyAsync(false, () => false, default));
        Assert.False(launched);
        fake = new UuRemoteClient((_, _, _) => Task.FromResult<JsonNode?>(UuReady(false)), () => launched = true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fake.EnsureReadyAsync(true, () => true, default));
        Assert.False(launched);
    }

    [Fact]
    public async Task UuShortcut_SubmittedDoesNotMeanConnectedAndUnknownDoesNotResubmit()
    {
        var starts = 0;
        var client = new UuRemoteClient((args, code, _) =>
        {
            if (args[1] == "start") starts++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }, () => throw new InvalidOperationException());
        var entry = new UuShortcut("peer", "乙", "123456789", "A1TESTSECRET", false);
        var outcome = await client.ConnectAsync(entry, default);
        Assert.Contains("已发起", outcome);
        Assert.DoesNotContain("已连接", outcome);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task UuShortcut_DesktopButtonsSaveAndConnectOfflineWithoutExposingCode()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Dispatcher.BeginInvoke(async () =>
            {
                try { await CheckUuDialog(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { app.Shutdown(); }
            });
            app.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    private static async Task CheckUuDialog()
    {
        await using var server = CreateLogServer(Directory.CreateDirectory(Path.Combine(AssistantDataDirectory.Root, "uu-ui")).FullName);
        await server.StartAsync();
        var url = server.Urls.Single();
        await using var own = new SignalRClient();
        await using var peer = new SignalRClient();
        var vm = new MainViewModel();
        SetField(vm, "_config", new AssistConfig { ServerUrl = url, PlayerUid = "own", PlayerName = "本人",
            TeamUids = ["own", "peer"], DisclaimerAccepted = true, BgiPath = Path.Combine(AssistantDataDirectory.Root, "BetterGI.exe") });
        vm.RoomCode = "test-ui";
        vm.Members.Add(new MemberViewModel { PlayerUid = "own", IsSelf = true });
        vm.Members.Add(new MemberViewModel { PlayerUid = "peer", PlayerName = "队友", Online = false });
        var window = new MainWindow(vm) { Width = 1100, Height = 760, ShowActivated = false, Left = -20000, Top = -20000 };
        try
        {
            var monitor = window.Dodoco.Monitor;
            monitor.SelectedMonitor = monitor.MonitorOptions.Single(x => x.Key == "peer");
            var calls = new List<(string[] Args, string? Code)>();
            monitor.LocalUu = () => new UuRemoteClient((args, code, _) =>
            {
                calls.Add((args, code));
                return Task.FromResult<JsonNode?>(args[0] == "status" ? UuReady(true) : args[1] == "start" ? new JsonObject() :
                    JsonNode.Parse("""{"items":[{"assistId":"123456789","status":"connected"}]}"""));
            }, () => throw new InvalidOperationException());
            vm.CurrentPage = AppPage.Dodoco;
            window.Show();
            window.UpdateLayout();
            var page = Find<DodocoPage>(window)!;
            var tab = (Button)page.FindName("DesktopMonitorTab");
            Assert.Empty(Application.Current.Windows.OfType<UuMonitorPermissionWindow>());
            var refused = await OpenDialogAsync<UuMonitorPermissionWindow>(tab);
            Assert.Null(monitor.SessionId);
            Assert.Equal(0, window.Dodoco.SelectedTabIndex);
            Invoke(refused.Decline);
            await Until(() => !refused.IsVisible);
            Assert.False(window.Dodoco.AllowUuConsoleRequests);
            Assert.Null(monitor.SessionId);
            var closed = await OpenDialogAsync<UuMonitorPermissionWindow>(tab);
            closed.Close();
            Assert.Null(monitor.SessionId);
            var allow = await OpenDialogAsync<UuMonitorPermissionWindow>(tab);
            Invoke(allow.Accept);
            await Until(() => window.Dodoco.SelectedTabIndex == 4 && monitor.SessionId != null);
            var toggle = (CheckBox)page.FindName("AllowUuConsoleToggle");
            Assert.True(toggle.IsChecked);
            Assert.True(new UuShortcutStore(url, vm.RoomCode, "own").AllowsConsoleRequests);
            Assert.False(new UuShortcutStore(url, vm.RoomCode, "peer").AllowsConsoleRequests);
            Assert.False(new UuShortcutStore(url, "other", "own").AllowsConsoleRequests);
            Assert.Null(monitor.UuContext!.Store.Find("peer"));
            toggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
            await Until(() => window.Dodoco.SelectedTabIndex == 0 && monitor.SessionId == null);
            Assert.False(window.Dodoco.AllowUuConsoleRequests);
            var retry = await OpenDialogAsync<UuMonitorPermissionWindow>(tab);
            Invoke(retry.Accept);
            await Until(() => monitor.SessionId != null);
            window.Dodoco.SelectedTabIndex = 0;
            Invoke(tab);
            await Until(() => monitor.SessionId != null);
            Assert.Empty(Application.Current.Windows.OfType<UuMonitorPermissionWindow>());
            var connect = (Button)page.FindName("UuConnectButton");
            Assert.True(connect.IsVisible);
            var dialog = await OpenDialogAsync<UuShortcutWindow>(connect);
            Assert.Equal("peer", Assert.IsType<UuMember>(dialog.Peer.SelectedItem).Uid);
            Assert.False(dialog.AllowLaunch.IsChecked);
            Invoke(dialog.SaveConnect);
            await Until(() => dialog.Error.Text.Contains("控制号"));
            dialog.AssistId.Text = "123 456 789";
            dialog.Code.Password = "A1TESTSECRET";
            dialog.AllowLaunch.IsChecked = true;
            Invoke(dialog.Save);
            await Until(() => !dialog.IsVisible);
            Assert.Empty(calls);
            var store = monitor.UuContext!.Store;
            Assert.True(store.Find("peer")!.AllowLaunch);
            foreach (var file in Directory.GetFiles(Path.Combine(AssistantDataDirectory.Root, "UuShortcuts"), "*.dat"))
                Assert.DoesNotContain("A1TESTSECRET", Encoding.UTF8.GetString(File.ReadAllBytes(file)));
            Invoke(connect);
            await Until(() => monitor.UuStatus.Contains("UU 已连接"));
            Assert.Contains("仅尝试直连", monitor.UuStatus);
            var start = Assert.Single(calls.Where(x => x.Args.Contains("start")));
            Assert.Equal(new[] { "assist", "start", "123456789", "--code-stdin" }, start.Args);
            Assert.Equal("A1TESTSECRET", start.Code);
            Assert.DoesNotContain(start.Code, UuRemoteClient.CliStartInfo("uu.exe", start.Args).ArgumentList);
            var edit = await OpenDialogAsync<UuShortcutWindow>((Button)page.FindName("UuSettingsButton"));
            Assert.Empty(edit.Code.Password);
            Assert.True(edit.AllowLaunch.IsChecked);
            edit.AllowLaunch.IsChecked = false;
            Invoke(edit.Save);
            await Until(() => !edit.IsVisible);
            Assert.False(store.Find("peer")!.AllowLaunch);
            Assert.True(store.Find("peer")!.Bound);
            var wait = (Button)page.FindName("UuSettingsButton");
            monitor.LocalUu = () => new UuRemoteClient(async (_, _, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            }, () => throw new InvalidOperationException());
            Invoke(connect);
            await Until(() => !connect.IsEnabled && wait.Content?.ToString() == "取消等待");
            Invoke(wait);
            await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("已停止等待"));
            Assert.Single(calls.Where(x => x.Args.Contains("start")));

            await own.ConnectAsync(url, vm.RoomCode, "test-only", "own", "本人", [], clientInstanceId: "controller");
            await peer.ConnectAsync(url, vm.RoomCode, "test-only", "peer", "队友", [], clientInstanceId: "executor");
            SetField(vm, "_signalRClient", own);
            var member = vm.Members.Single(m => m.PlayerUid == "peer");
            member.ClientInstanceId = "executor";
            member.MachineId = HostMachineIdentity.Current;
            member.Online = true;
            new UuShortcutStore(url, vm.RoomCode, "peer").Save(new("own", "本人", "", "", true), null);
            var launched = false;
            var ready = false;
            peer.CanReceiveUuLaunch = () => true;
            peer.CreateUuClient = () => new UuRemoteClient((_, _, _) =>
            {
                ready = launched;
                return Task.FromResult(ready ? UuReady(false) : null);
            }, () => launched = true);
            var sentAfterReady = false;
            monitor.LocalUu = () => new UuRemoteClient((args, _, _) =>
            {
                if (args.Contains("start")) sentAfterReady = ready;
                return Task.FromResult<JsonNode?>(args[0] == "status" ? UuReady(true) : new JsonObject());
            }, () => throw new InvalidOperationException());
            Invoke(connect);
            await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("已发起协助"));
            Assert.True(sentAfterReady);
            Assert.DoesNotContain("仅尝试直连", monitor.UuStatus);

            // 启动授权不能隐式允许切换。只模拟 UU 的进程变化，不触碰测试机的实际服务。
            var consoleButton = (Button)page.FindName("UuConsoleButton");
            Assert.True(consoleButton.IsVisible);
            var restarts = 0;
            peer.RestoreUuConsole = (allowed, ct) => UuConsoleService.RestoreCoreAsync(
                () => new(1, 123, [restarts == 0 ? 2 : 1]), check =>
                {
                    Assert.True(check());
                    restarts++;
                    return Task.CompletedTask;
                }, allowed, ct);
            Invoke(consoleButton);
            await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("对方未开启"));
            Assert.Equal(0, restarts);
            var targetStore = new UuShortcutStore(url, vm.RoomCode, "peer");
            Assert.True(targetStore.SetConsoleRequests(true));
            Assert.Equal("target_changed", await own.RequestUuConsoleAsync("peer", "stale", HostMachineIdentity.Current, default));
            Assert.Equal(0, restarts);
            Invoke(consoleButton);
            await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("已核实"));
            Assert.Equal(1, restarts);
            Invoke(consoleButton);
            await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("无需切换"));
            Assert.Equal(1, restarts);
            Assert.True(targetStore.SetConsoleRequests(false));
            Invoke(consoleButton);
            await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("对方未开启"));
            Assert.Equal(1, restarts);
        }
        finally { window.Hide(); await server.StopAsync(); }
    }
}
