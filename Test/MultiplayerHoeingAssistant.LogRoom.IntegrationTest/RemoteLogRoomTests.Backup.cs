using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using BgiCoordinatorServer.Services;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using System.Windows.Controls;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    private static async Task VerifyBackupWindowAsync(string parent)
    {
        var root = Path.Combine(parent, "backup-window");
        var logs = Directory.CreateDirectory(Path.Combine(root, "log")).FullName;
        var file = Path.Combine(logs, $"better-genshin-impact{DateTime.Today:yyyyMMdd}.log");
        var auth = new ControlRoomAuth(root);
        const string password = "window-test";
        var a = auth.Create(password, "self", ["self", "first"]).RoomCode;
        var b = auth.Create(password, "self", ["self", "second"]).RoomCode;
        await using var app = CreateLogServer(root, auth);
        await app.StartAsync();
        var url = app.Urls.Single();
        var main = new MainViewModel();
        var config = new AssistConfig { ServerUrl = url, ControlRoomPassword = password, PlayerUid = "self", DisclaimerAccepted = true };
        SetField(main, "_config", config);
        var browser = new LogBrowserViewModel(new LogFileBrowser(() => logs), main);
        foreach (var (room, other) in new[] { (a, "first"), (b, "second") })
        {
            Assert.True(auth.SetLogBackup(room, true).Success);
            await using var client = new SignalRClient();
            await client.ConnectAsync(url, room, password, "self", "Self", ["self", other]);
            main.RoomCode = room;
            SetField(main, "_signalRClient", client);
            client.BeginRoomLogs(Path.Combine(root, "BetterGI.exe"));
            await File.AppendAllTextAsync(file, room + "\n");
            browser.EnsureSignalRHooked();
            var popup = new RemoteMemberLogsWindow(browser) { ShowActivated = false, Left = -20000, Top = -20000 };
            popup.Show();
            await Until(() => popup.BackupTodayButton.IsVisible);
            Assert.True(popup.NotifyBackupButton.IsVisible);
            browser.RemoteStatus = "";
            Invoke(popup.BackupTodayButton);
            await Until(() => browser.RemoteStatus.StartsWith("本房间已备份"));
            popup.Close();
            if (room == a)
            {
                await using var monitor = new SignalRClient();
                await monitor.ConnectAsync(url, room, password, "self", "监控端", ["self", other], isRemote: true);
                var permissions = await monitor.ListBackupsAsync(default);
                Assert.True(permissions.CanNotifyMembers);
                Assert.False(permissions.CanUpload);

                using var sharing = new MemberLogShareService(new DodocoSettingsService(), () => client, () => logs, true);
                var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                sharing.BackupStatus += result => done.TrySetResult(result);
                sharing.EnsureHooked();
                var monitorVm = LogEndpointVm(monitor, url, "self", "监控端", root, observerMode: true);
                monitorVm.RoomCode = room;
                var monitorBrowser = new LogBrowserViewModel(new LogFileBrowser(() => logs), monitorVm);
                var monitorPopup = new RemoteMemberLogsWindow(monitorBrowser) { ShowActivated = false, Left = -20000, Top = -20000 };
                try
                {
                    monitorPopup.Show();
                    await Until(() => monitorPopup.NotifyBackupButton.IsVisible);
                    Assert.False(monitorPopup.BackupTodayButton.IsVisible);
                    Invoke(monitorPopup.NotifyBackupButton);
                    await Until(() => monitorBrowser.RoomLogDownloadStatus.Contains("已向 1 个"));
                    Assert.NotEqual("等待本机备份结果", monitorBrowser.RemoteStatus);
                    Assert.Contains("已备份", await done.Task.WaitAsync(TimeSpan.FromSeconds(15)));
                }
                finally { monitorPopup.Close(); monitorBrowser.Dispose(); }
            }
            config.RoomProfiles.Add(new AssistantRoomProfile { ServerUrl = url, RoomCode = room, Password = password, Name = room });
        }
        Assert.True(await browser.ConnectAssistedLogRoomAsync(a, password), browser.RemoteStatus);
        var viewer = new RemoteMemberLogsWindow(browser) { ShowActivated = false, Left = -20000, Top = -20000 };
        viewer.Show();
        await Until(() => browser.RemoteMembers.Any(m => m.Uid == "self" && m.Offline));
        Assert.False(viewer.BackupTodayButton.IsVisible);
        Assert.False(viewer.NotifyBackupButton.IsVisible);
        browser.SelectedRemoteMember = browser.RemoteMembers.Single(m => m.Uid == "self");
        Assert.Equal("下载备份", browser.FetchLabel);
        browser.FetchRemoteFilesCommand.Execute(null);
        await Until(() => !browser.IsRoomLogDownloadRunning);
        Assert.Equal(1, Assert.Single(browser.LastRoomLogDownloadResult!.Members).BgiFiles);
        var picker = await OpenDialogAsync<LogRoomPickerWindow>(viewer.PackLogRoomsButton);
        var choices = Assert.IsType<LogBrowserViewModel.LogRoomChoice[]>(picker.DataContext);
        foreach (var room in choices) room.Selected = room.Server == url && (room.Code == a || room.Code == b);
        Assert.Equal(2, choices.Count(r => r.Selected));
        Invoke(Find<Button>(picker, button => button.IsDefault)!);
        await Until(() => !picker.IsVisible && !browser.IsRoomLogDownloadRunning);
        Assert.Contains("已打包", browser.RoomLogDownloadStatus);
        using var package = ZipFile.OpenRead(Directory.GetFiles(browser.RoomLogDownloadDirectory, "多房间-*.zip").Single());
        foreach (var code in new[] { a, b })
        {
            var entry = package.Entries.Single(e => e.FullName.Contains("房间-" + code + "-") && e.Name == Path.GetFileName(file));
            using var reader = new StreamReader(entry.Open());
            Assert.Equal(code + "\n", reader.ReadToEnd());
        }
        viewer.Close();
        browser.Dispose();
    }

    [Fact]
    public async Task ManualBackup_RequiresRoomGrant_AndOnlyServesThatRoomsSegmentsWhenOffline()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N"));
        var logs = Directory.CreateDirectory(Path.Combine(root, "log")).FullName;
        var file = Path.Combine(logs, $"better-genshin-impact{DateTime.Today:yyyyMMdd}.log");
        var exe = Path.Combine(root, "BetterGI.exe");
        var auth = new ControlRoomAuth(root);
        const string secret = "isolated-room";
        var a = auth.Create(secret, "alice", ["alice", "bob"]).RoomCode;
        var b = auth.Create(secret, "alice", ["alice", "other"]).RoomCode;
        await using var app = CreateLogServer(root, auth);
        await app.StartAsync();
        var url = app.Urls.Single();
        await File.WriteAllTextAsync(file, "unassigned\n");
        await using (var first = new SignalRClient())
        {
            await first.ConnectAsync(url, a, secret, "alice", "Alice", ["alice", "bob"]);
            first.BeginRoomLogs(exe);
            await File.AppendAllTextAsync(file, "first-A\n");
            await Assert.ThrowsAsync<IOException>(() => first.ListBackupsAsync(default));
            await Assert.ThrowsAsync<IOException>(() => first.UploadBackupAsync(DateTime.Today.ToString("yyyy-MM-dd")));
        }
        Assert.True(auth.SetLogBackup(a, true).Success);
        Assert.True(new ControlRoomAuth(root).LogBackupAllowed(a));
        Assert.False(auth.LogBackupAllowed(b));
        await using (var second = new SignalRClient())
        {
            await second.ConnectAsync(url, b, secret, "alice", "Alice", ["alice", "other"]);
            second.BeginRoomLogs(exe);
            await File.AppendAllTextAsync(file, "only-B\n");
        }
        var suffix = Convert.ToBase64String(RandomNumberGenerator.GetBytes(280000));
        await using (var target = new SignalRClient())
        await using (var sender = new SignalRClient())
        {
            await target.ConnectAsync(url, a, secret, "alice", "Alice", ["alice", "bob"]);
            await sender.ConnectAsync(url, a, secret, "bob", "Bob", ["alice", "bob"]);
            target.BeginRoomLogs(exe);
            await File.AppendAllTextAsync(file, suffix);
            using var sharing = new MemberLogShareService(new DodocoSettingsService(), () => target, () => logs, true);
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            sharing.BackupStatus += result => done.TrySetResult(result);
            sharing.EnsureHooked();
            var initial = await sender.ListBackupsAsync(default);
            Assert.All(initial.Members, m => Assert.Empty(m.Version));
            Assert.Equal(2, await sender.NotifyBackupAsync(initial.Day, default));
            Assert.Contains("已备份", await done.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            await Assert.ThrowsAsync<IOException>(() => sender.NotifyBackupAsync(initial.Day, default));
        }
        await using var viewer = await RemoteLogRoomSession.ConnectAsync(url, a, secret, false, default);
        var list = await viewer.Client.ListBackupsAsync(default);
        Assert.False(list.CanUpload);
        Assert.False(list.CanNotifyMembers);
        var denied = await Assert.ThrowsAsync<IOException>(() => viewer.Client.NotifyBackupAsync(list.Day, default));
        Assert.Contains("仅本房间登记的成员", denied.Message);
        var saved = list.Members.Single(m => m.Uid == "alice");
        Assert.NotEmpty(saved.Version);
        var result = await new RoomLogDownloadService(viewer.Client).DownloadAsync(a,
            [new RoomLogMember("alice", "Alice", false) { Backup = saved }, new RoomLogMember("bob", "Bob", false)],
            DateTime.Today, root, null, default);
        Assert.Equal(1, result.Members[0].BgiFiles);
        Assert.Contains("未备份", result.Members[1].Message);
        var downloaded = Directory.GetFiles(result.OutputDirectory, Path.GetFileName(file), SearchOption.AllDirectories).Single();
        Assert.Equal("first-A\n" + suffix, await File.ReadAllTextAsync(downloaded));
        Assert.True(auth.SetLogBackup(b, true).Success);
        await using var other = await RemoteLogRoomSession.ConnectAsync(url, b, secret, false, default);
        await Assert.ThrowsAsync<IOException>(() => other.Client.GetBackupAsync(list.Day, saved, default));
        Assert.True(auth.SetLogBackup(a, false).Success);
        await Assert.ThrowsAsync<IOException>(() => viewer.Client.GetBackupAsync(list.Day, saved, default));
    }
}
