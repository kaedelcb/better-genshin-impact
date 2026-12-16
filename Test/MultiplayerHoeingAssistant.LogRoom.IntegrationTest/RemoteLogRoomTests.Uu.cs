using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

    private static void SaveLegacyUu(string server, string room, string owner, UuShortcut entry)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        Assert.True(RoomServerAddress.TryNormalize(server, out var address));
        var scope = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { address, room, owner }));
        var folder = Directory.CreateDirectory(Path.Combine(AssistantDataDirectory.Root, "UuShortcuts"));
        File.WriteAllBytes(Path.Combine(folder.FullName, Convert.ToHexString(scope) + ".dat"),
            ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(new[] { entry }), scope, DataProtectionScope.CurrentUser));
    }

    [Fact]
    public void UuShortcut_BrokenLegacyFileDoesNotBlockOtherRoomsOrGrantPermission()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        Assert.True(RoomServerAddress.TryNormalize("https://uu.example.test", out var server));
        var owner = Guid.NewGuid().ToString("N");
        var entry = new UuShortcut("peer", "队友", "123456789", "FIRST", true);
        SaveLegacyUu(server, "a", owner, entry);
        var scope = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { server, "b", owner }));
        var path = Path.Combine(AssistantDataDirectory.Root, "UuShortcuts", Convert.ToHexString(scope) + ".dat");
        File.WriteAllBytes(path, [1, 2, 3]);
        var rooms = new Dictionary<string, string> { ["a"] = "甲", ["b"] = "乙" };
        Assert.Equal(entry with { AllowLaunch = false }, new UuShortcutStore(server, "c", owner, rooms).Find("peer"));
        Assert.Throws<CryptographicException>(() => new UuShortcutStore(server, "b", owner, rooms).Find("peer"));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void UuShortcut_SharedCredentialsKeepRoomPermissionsAndUnbindOverridesLegacy()
    {
        const string server = "https://uu.example.test";
        var owner = Guid.NewGuid().ToString("N");
        var entry = new UuShortcut("peer", "队友", "123456789", "FIRST", true);
        SaveLegacyUu(server, "a", owner, entry);
        SaveLegacyUu(server, "b", owner, entry with { Name = "别名", AllowLaunch = false });
        var rooms = new Dictionary<string, string> { ["a"] = "甲", ["b"] = "乙" };
        var a = new UuShortcutStore(server, "a", owner, rooms);
        var c = new UuShortcutStore(server + "/", "c", owner, rooms);
        Assert.Equal(entry, a.Find("peer"));
        var previous = c.Find("peer")!;
        Assert.Equal(entry with { AllowLaunch = false }, previous);
        Assert.Empty(c.Read([]));
        Assert.Equal(previous, Assert.Single(c.Read(["peer"])));
        var changed = previous with { Code = "NEW" };
        c.Save(changed, previous);
        Assert.Equal(changed with { AllowLaunch = true }, a.Find("peer"));
        Assert.Throws<InvalidOperationException>(() => a.Save(entry, entry));
        Assert.Null(new UuShortcutStore(server, "a", "other", rooms).Find("peer"));
        Assert.Null(new UuShortcutStore(server + "/other", "a", owner, rooms).Find("peer"));
        Assert.Null(c.Find("namesake"));
        c.Save(changed with { AssistId = "", Code = "" }, changed);
        Assert.Null(new UuShortcutStore(server, "b", owner, rooms).Find("peer"));
        var grant = a.Find("peer")!;
        Assert.False(grant.Bound);
        Assert.True(grant.AllowLaunch);
        a.Save(grant with { AllowLaunch = false }, grant);
        Assert.Null(new UuShortcutStore(server, "a", owner, rooms).Find("peer"));
    }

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
            Assert.Null(monitor.SessionId);
            Invoke(tab);
            await Until(() => window.Dodoco.SelectedTabIndex == 4 && monitor.SessionId != null);
            Assert.Null(page.FindName("AllowUuConsoleToggle"));
            Assert.Null(monitor.UuContext!.Store.Find("peer"));
            var session = monitor.SessionId;
            window.Dodoco.SelectedTabIndex = 0;
            Invoke(tab);
            await Until(() => monitor.SessionId != null && monitor.SessionId != session);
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

            await CheckUuRoomSwitch(vm, monitor, connect, wait, url);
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

            // 切回主用户固定允许，无需任何本机开关。只模拟 UU 的进程变化，不触碰测试机的实际服务。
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
            await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("已核实"));
            Assert.Equal(1, restarts);
            Invoke(consoleButton);
            await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("无需切换"));
            Assert.Equal(1, restarts);
            Assert.Equal("target_changed", await own.RequestUuConsoleAsync("peer", "stale", HostMachineIdentity.Current, default));
            Assert.Equal(1, restarts);

            await using var observer = new SignalRClient();
            await observer.ConnectAsync(url, vm.RoomCode, "test-only", "own", "监控端", [], isRemote: true, clientInstanceId: "monitor");
            SetField(vm, "_signalRClient", observer);
            SetObserverRole(vm, true);
            var connectedEdit = await OpenDialogAsync<UuShortcutWindow>(wait);
            Assert.False(connectedEdit.Permission.IsVisible);
            Assert.Equal("987654321", connectedEdit.AssistId.Text);
            connectedEdit.Code.Password = "OBSERVER";
            Invoke(connectedEdit.Save);
            await Until(() => !connectedEdit.IsVisible);
            Assert.Equal("OBSERVER", store.Find("peer")!.Code);
            Assert.False(new UuShortcutStore(url, vm.RoomCode, "peer").Find("own")!.Bound);
        }
        finally { window.Hide(); await server.StopAsync(); }
    }

    private static async Task CheckUuRoomSwitch(MainViewModel vm, ScreenshotViewModel monitor, Button connect, Button settings, string url)
    {
        var original = vm.RoomCode;
        vm.RoomCode = "second-room";
        SetObserverRole(vm, true);
        var edit = await OpenDialogAsync<UuShortcutWindow>(settings);
        Assert.False(edit.Permission.IsVisible);
        Assert.Equal("123456789", edit.AssistId.Text);
        Assert.Empty(edit.Code.Password);
        edit.Code.Password = "CHANGED";
        Invoke(edit.Save);
        await Until(() => !edit.IsVisible);
        vm.RoomCode = original;
        var starts = new List<string?>();
        monitor.LocalUu = () => new UuRemoteClient((args, code, _) =>
        {
            if (args.Contains("start")) starts.Add(code);
            return Task.FromResult<JsonNode?>(args[0] == "status" ? UuReady(true) : new JsonObject());
        }, () => throw new InvalidOperationException());
        Invoke(connect);
        await Until(() => monitor.UuAvailable && monitor.UuStatus.Contains("已发起协助"));
        Assert.Equal("CHANGED", Assert.Single(starts));
        edit = await OpenDialogAsync<UuShortcutWindow>(settings);
        edit.AssistId.Text = "987654321";
        Invoke(edit.Save);
        await Until(() => edit.Error.Text.Contains("验证码"));
        edit.Code.Password = "REPLACED";
        Invoke(edit.Save);
        await Until(() => !edit.IsVisible);
        Assert.Equal("REPLACED", new UuShortcutStore(url, "second-room", "own").Find("peer")!.Code);

        SetObserverRole(vm, false);
        vm.Config!.RoomProfiles = [new() { RoomCode = "legacy-a", Name = "甲" }, new() { RoomCode = "legacy-b", Name = "乙" }];
        var other = new UuShortcut("other", "队友", "555666777", "FIRST", true);
        SaveLegacyUu(url, "legacy-a", "own", other);
        SaveLegacyUu(url, "legacy-b", "own", other with { Code = "SECOND" });
        vm.Members.Add(new MemberViewModel { PlayerUid = "other", PlayerName = "队友" });
        edit = await OpenDialogAsync<UuShortcutWindow>(settings);
        edit.Peer.SelectedItem = edit.Peer.Items.Cast<UuMember>().Single(x => x.Uid == "other");
        Assert.True(edit.Conflict.IsVisible);
        Assert.Empty(edit.AssistId.Text);
        Assert.False(edit.AllowLaunch.IsChecked);
        Assert.Equal(2, edit.SavedRoom.Items.Count);
        edit.SavedRoom.SelectedIndex = 1;
        Assert.Equal(other.AssistId, edit.AssistId.Text);
        Assert.Empty(edit.Code.Password);
        Invoke(edit.Save);
        await Until(() => !edit.IsVisible);
        Assert.Equal("SECOND", monitor.UuContext!.Store.Find("other")!.Code);
        Assert.False(monitor.UuContext!.Store.Find("other")!.AllowLaunch);
        Assert.Equal("REPLACED", monitor.UuContext!.Store.Find("peer")!.Code);
        vm.Config.RoomProfiles = [];
        monitor.SelectedMonitor = monitor.MonitorOptions.Single(x => x.Key == "peer");
    }
}
