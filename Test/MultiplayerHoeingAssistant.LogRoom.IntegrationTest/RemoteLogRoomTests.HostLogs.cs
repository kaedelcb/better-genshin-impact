using System.IO;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using BgiCoordinatorServer.Services;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    private static async Task VerifyHostWindowAsync(string parent)
    {
        var root = Directory.CreateDirectory(Path.Combine(parent, "launcher-window")).FullName;
        var auth = new ControlRoomAuth(root);
        const string password = "launcher-test";
        var room = auth.Create(password, "owner", ["owner", "holder"]).RoomCode;
        var broker = new HostLaunchBroker(Path.Combine(root, "launch.json"));
        await using var app = CreateLogServer(root, auth, broker);
        await app.StartAsync();
        var url = app.Urls.Single();
        using (var setup = new HostLaunchAgent(Path.Combine(root, "settings.json")))
            await setup.PairAsync(url, broker.MakePairCode(auth.GetHostLaunchScope(room)!), "测试宿主", default);
        const string key = "NEXUSBGI_HOST_LAUNCHER_DATA_ROOT";
        var prior = Environment.GetEnvironmentVariable(key);
        HostLauncherWindow launcher;
        Environment.SetEnvironmentVariable(key, root);
        try { launcher = new HostLauncherWindow { ShowActivated = false, Left = -20000, Top = -20000 }; }
        finally { Environment.SetEnvironmentVariable(key, prior); }
        var main = new MainViewModel();
        var browser = new LogBrowserViewModel(new LogFileBrowser(() => root), main);
        var popup = new RemoteMemberLogsWindow(browser) { ShowActivated = false, Left = -20000, Top = -20000 };
        try
        {
            launcher.Show();
            launcher.UpdateLayout();
            var share = Find<CheckBox>(launcher, b => b.Content as string == "允许本房间共享启动器日志")!;
            Assert.False(share.IsChecked);
            ((IToggleProvider)new CheckBoxAutomationPeer(share).GetPattern(PatternInterface.Toggle)).Toggle();
            Assert.True(share.IsChecked);
            SetField(main, "_config", new MultiplayerHoeingAssistant.Models.AssistConfig { ServerUrl = url, PlayerUid = "owner", DisclaimerAccepted = true });
            Assert.True(await browser.ConnectAssistedLogRoomAsync(room, password), browser.RemoteStatus);
            popup.Show();
            await Until(() => broker.ListLogs(auth.GetHostLaunchScope(room)!, false).Devices.Single().Shared == true);
            await browser.RefreshBackupsAsync();
            popup.RemoteMemberBox.SelectedItem = browser.RemoteMembers.Single(m => m.Name.Contains("测试宿主"));
            Invoke(Find<Button>(popup, b => b.Content as string == "获取列表")!);
            await Until(() => browser.RemoteFiles.Count == 1);
            browser.SelectedRemoteFile = browser.RemoteFiles.Single();
            Invoke(Find<Button>(popup, b => b.Content as string == "下载")!);
            await Until(() => browser.RemoteStatus.StartsWith("已下载启动器日志"));
            Invoke(popup.DownloadRoomTodayLogsButton);
            await Until(() => !browser.IsRoomLogDownloadRunning && browser.LastRoomLogDownloadResult != null);
            Assert.Equal(1, browser.LastRoomLogDownloadResult!.LauncherFiles);
            using var archive = ZipFile.OpenRead(browser.RoomLogDownloadDirectory + ".zip");
            Assert.Contains(archive.Entries, e => e.FullName.StartsWith("小号启动器/") && e.Name.StartsWith("host_launcher."));
            Assert.Contains(archive.Entries, e => e.Name == "下载结果.txt");
        }
        finally { popup.Close(); browser.Dispose(); launcher.Close(); }
    }

    private sealed class LauncherClock : TimeProvider
    {
        public int Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddSeconds(Seconds);
    }

    [Fact]
    public async Task LauncherLog_PairingScope_LiveDownload_BackupAndRevocation()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Directory.CreateDirectory(Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N"))).FullName;
        var auth = new ControlRoomAuth(root);
        const string secret = "local-test-secret";
        var a = auth.Create(secret, "alice", ["alice", "bob"]).RoomCode;
        var b = auth.Create(secret, "alice", ["alice", "other"]).RoomCode;
        var clock = new LauncherClock();
        var broker = new HostLaunchBroker(Path.Combine(root, "broker.json"), clock);
        await using var app = CreateLogServer(root, auth, broker);
        await app.StartAsync();
        var url = app.Urls.Single();
        using var agent = new HostLaunchAgent(Path.Combine(root, "agent", "settings.json"));
        await agent.PairAsync(url, broker.MakePairCode(auth.GetHostLaunchScope(a)!), "Host A", default);
        await agent.PairAsync(url, broker.MakePairCode(auth.GetHostLaunchScope(b)!), "Host B", default);
        var pair = agent.Settings.Pairings.Single(p => p.RoomCode == a);
        var other = agent.Settings.Pairings.Single(p => p.RoomCode == b);
        await using var viewer = await RemoteLogRoomSession.ConnectAsync(url, a, secret, false, default);
        await using var outsider = await RemoteLogRoomSession.ConnectAsync(url, b, secret, false, default);
        var client = viewer.Client;
        await agent.PollAsync(pair, default);
        var initial = await client.ListHostLogsAsync(default);
        Assert.False(Assert.Single(initial.Devices).Shared);
        Assert.Empty(initial.Devices[0].Files);
        await Assert.ThrowsAsync<IOException>(() => client.DownloadHostLogAsync(pair.DeviceId, initial.Day, default));
        agent.SetLogSharing(pair.DeviceId, true);
        agent.SetRoomPaused(pair.DeviceId, true);
        await agent.PollAsync(pair, default);
        var list = await client.ListHostLogsAsync(default);
        Assert.True(Assert.Single(list.Devices).Shared);
        Assert.Equal(other.DeviceId, Assert.Single((await outsider.Client.ListHostLogsAsync(default)).Devices).Id);
        await Assert.ThrowsAsync<IOException>(() => outsider.Client.DownloadHostLogAsync(pair.DeviceId, list.Day, default));
        var file = Directory.EnumerateFiles(Path.Combine(root, "agent", "log"), $"host_launcher.{list.Day}.log", SearchOption.AllDirectories)
            .Single(path => File.ReadAllText(path).Contains("房间 " + a));
        var text = await File.ReadAllTextAsync(file);
        Assert.Contains("暂停接令", text);
        Assert.DoesNotContain(pair.Token, text);
        Assert.DoesNotContain("房间 " + b, text);
        var marker = Convert.ToBase64String(RandomNumberGenerator.GetBytes(255000));
        await File.AppendAllTextAsync(file, marker + "\n");
        var expected = await File.ReadAllBytesAsync(file);
        var live = client.DownloadHostLogAsync(pair.DeviceId, list.Day, default);
        await UntilAsync(async () => { await agent.PollAsync(pair, default); return live.IsCompleted; });
        var result = await live;
        Assert.False(result.Backup);
        Assert.Equal(expected, result.Data);
        Assert.False(Directory.Exists(Path.Combine(root, "launcher-logs")));
        Assert.True(auth.SetLogBackup(a, true).Success);
        await using var member = new SignalRClient();
        await member.ConnectAsync(url, a, secret, "alice", "Alice", ["alice", "bob"]);
        Assert.Equal(2, await member.NotifyBackupAsync(list.Day, default));
        await UntilAsync(async () => { await agent.PollAsync(pair, default); return File.ReadAllText(file).Contains("日志已备份"); });
        clock.Seconds = 20;
        var offline = await client.ListHostLogsAsync(default);
        Assert.True(Assert.Single(offline.Devices).Backup);
        var batch = await new RoomLogDownloadService(client).DownloadAsync(a, [], DateTime.Today, root, null, default, offline);
        Assert.Equal(1, batch.LauncherFiles);
        Assert.Contains("离线备份", Assert.Single(batch.LauncherMessages));
        Assert.Contains(marker, await File.ReadAllTextAsync(Directory.GetFiles(batch.OutputDirectory, "*.log", SearchOption.AllDirectories).Single()));
        Assert.True(auth.SetLogBackup(a, false).Success);
        await Assert.ThrowsAsync<IOException>(() => client.DownloadHostLogAsync(pair.DeviceId, list.Day, default));
        Assert.True(auth.SetLogBackup(a, true).Success);
        agent.SetLogSharing(pair.DeviceId, false);
        await agent.PollAsync(pair, default);
        clock.Seconds = 40;
        Assert.False(Assert.Single((await client.ListHostLogsAsync(default)).Devices).Backup);
        await agent.UnpairAsync(pair.DeviceId, default);
        Assert.Empty((await client.ListHostLogsAsync(default)).Devices);

        static async Task UntilAsync(Func<Task<bool>> check)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while (!await check()) await Task.Delay(100, timeout.Token);
        }
    }
}
