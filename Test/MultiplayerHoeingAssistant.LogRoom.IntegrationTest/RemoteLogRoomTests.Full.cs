using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BgiCoordinatorServer.Services;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    [Fact]
    public async Task FullMemberLogs_ActualShareService_EnforcesScopeAndReportsPartialOrUnsupported()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Directory.CreateDirectory(Path.Combine(AssistantDataDirectory.Root, "full-logs-" + Guid.NewGuid().ToString("N"))).FullName;
        var auth = new ControlRoomAuth(root);
        const string password = "full-log-test";
        var room = auth.Create(password, "viewer", ["viewer", "target", "refused", "old", "missing", "big", "backupTarget"]).RoomCode;
        var day = new DateTime(2024, 11, 7);
        var today = DateTime.Today;
        var code = RandomNumberGenerator.GetInt32(100000, 999999);
        var assistantDayFile = Path.Combine(LogFileBrowser.AssistantLogDir, $"assistant_runtime.{day:yyyy-MM-dd}.s{code}.log");
        var assistantOtherFile = Path.Combine(LogFileBrowser.AssistantLogDir, $"assistant_runtime.{day.AddDays(1):yyyy-MM-dd}.s{code}.log");
        Directory.CreateDirectory(LogFileBrowser.AssistantLogDir);
        var assistantBytes = Encoding.UTF8.GetBytes($"[10:00:00.000] [INF] {code} 入房前与其他房间助手日志\n");
        await File.WriteAllBytesAsync(assistantDayFile, assistantBytes);
        await File.WriteAllBytesAsync(assistantOtherFile, Encoding.UTF8.GetBytes("other day\n"));

        static string MakeDir(string parent, string name) => Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
        var dirTarget = MakeDir(root, "target/log");
        var dirRefused = MakeDir(root, "refused/log");
        var dirMissing = MakeDir(root, "missing/log");
        var dirBackup = MakeDir(root, "backup/log");
        var dirBig = MakeDir(root, "big/log");
        var fullBgi = Path.Combine(dirTarget, $"better-genshin-impact{day:yyyyMMdd}.log");
        var otherBgi = Path.Combine(dirTarget, $"better-genshin-impact{day.AddDays(1):yyyyMMdd}.log");
        var fullBgiBytes = Encoding.UTF8.GetBytes($"[09:00:00.000] [INF] {code} 入房前未连接期间和其他房间内容\n" + new string('甲', 50000));
        await File.WriteAllBytesAsync(fullBgi, fullBgiBytes);
        await File.WriteAllTextAsync(otherBgi, "other day\n");
        var backupDay = today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var backupFile = Path.Combine(dirBackup, $"better-genshin-impact{backupDay}.log");
        await File.WriteAllTextAsync(backupFile, "before room\n");

        await using var app = CreateLogServer(root, auth);
        await app.StartAsync();
        var url = app.Urls.Single();
        Assert.True(auth.SetLogBackup(room, true).Success);
        await using var viewer = new SignalRClient();
        await using var target = new SignalRClient();
        await using var refused = new SignalRClient();
        await using var old = new SignalRClient();
        await using var missing = new SignalRClient();
        await using var big = new SignalRClient();
        var backupTarget = new SignalRClient();
        await viewer.ConnectAsync(url, room, password, "viewer", "监控端", ["viewer", "target", "refused", "old", "missing", "big", "backupTarget"], isRemote: true);
        await target.ConnectAsync(url, room, password, "target", "完整成员", ["viewer", "target", "refused", "old", "missing", "big", "backupTarget"]);
        await refused.ConnectAsync(url, room, password, "refused", "关闭共享", ["viewer", "target", "refused", "old", "missing", "big", "backupTarget"]);
        await old.ConnectAsync(url, room, password, "old", "旧版成员", ["viewer", "target", "refused", "old", "missing", "big", "backupTarget"]);
        await missing.ConnectAsync(url, room, password, "missing", "无日志成员", ["viewer", "target", "refused", "old", "missing", "big", "backupTarget"]);
        await big.ConnectAsync(url, room, password, "big", "大文件成员", ["viewer", "target", "refused", "old", "missing", "big", "backupTarget"]);
        // 入房登记在已有日志之后：本房间分段拿不到旧内容，完整请求仍必须取得磁盘原文件。
        target.BeginRoomLogs(Path.Combine(root, "target/BetterGI.exe"));
        refused.BeginRoomLogs(Path.Combine(root, "refused/BetterGI.exe"));
        missing.BeginRoomLogs(Path.Combine(root, "missing/BetterGI.exe"));

        var settingsTarget = new DodocoSettingsService(MakeDir(root, "settings-target"));
        var settingsRefused = new DodocoSettingsService(MakeDir(root, "settings-refused"));
        settingsRefused.Update(s => s.ShareLogFiles = false);
        var settingsMissing = new DodocoSettingsService(MakeDir(root, "settings-missing"));
        var settingsBig = new DodocoSettingsService(MakeDir(root, "settings-big"));
        using var shareTarget = new MemberLogShareService(settingsTarget, () => target, () => dirTarget, true);
        using var shareRefused = new MemberLogShareService(settingsRefused, () => refused, () => dirRefused, true);
        using var shareMissing = new MemberLogShareService(settingsMissing, () => missing, () => dirMissing, true);
        using var shareBig = new MemberLogShareService(settingsBig, () => big, () => dirBig, true);
        shareTarget.EnsureHooked();
        shareRefused.EnsureHooked();
        shareMissing.EnsureHooked();
        shareBig.EnsureHooked();

        var oldDownloadRequests = 0;
        var oldListDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.OnMemberLogFilesRequested += (requesterUid, requestId) =>
        {
            _ = old.ReportMemberLogFilesAsync(requestId, [new MemberLogFileDescriptor
            {
                Name = $"better-genshin-impact{day:yyyyMMdd}.log", Size = 10, LastWrite = day
            }]).ContinueWith(_ => oldListDone.TrySetResult());
        };
        old.OnMemberLogDownloadRequested += (requesterUid, requestId, file) =>
        {
            Interlocked.Increment(ref oldDownloadRequests);
            _ = old.ReportMemberLogChunkAsync(requestId, 0, 0, "", file, true);
        };

        try
        {
            // 先打开真实成员执行端做一次正常完整下载，确认跨房间内容、日期范围和按成员结果。
            var output = MakeDir(root, "output-core");
            var members = new[]
            {
                new RoomLogMember("target", "完整成员", true),
                new RoomLogMember("refused", "关闭共享", true),
                new RoomLogMember("old", "旧版成员", true)
            };
            var service = new RoomLogDownloadService(viewer);
            var result = await service.DownloadFullDayAsync(room, members, day, output, null, default);
            Assert.False(result.Cancelled);
            var good = result.Members.Single(m => m.Uid == "target");
            Assert.True(good.Complete, good.Message);
            Assert.Equal(1, good.BgiFiles);
            Assert.Equal(1, good.AssistantFiles);
            var savedBgi = Directory.GetFiles(result.OutputDirectory, Path.GetFileName(fullBgi), SearchOption.AllDirectories).Single();
            var savedAssistant = Directory.GetFiles(result.OutputDirectory, Path.GetFileName(assistantDayFile), SearchOption.AllDirectories).Single();
            Assert.Equal(fullBgiBytes, await File.ReadAllBytesAsync(savedBgi));
            Assert.Equal(assistantBytes, await File.ReadAllBytesAsync(savedAssistant));
            Assert.DoesNotContain(Directory.GetFiles(result.OutputDirectory, "*.log", SearchOption.AllDirectories),
                p => Path.GetFileName(p) is var n && (n == Path.GetFileName(otherBgi) || n == Path.GetFileName(assistantOtherFile)));

            var refusedResult = result.Members.Single(m => m.Uid == "refused");
            Assert.False(refusedResult.Complete);
            Assert.Equal(0, refusedResult.BgiFiles + refusedResult.AssistantFiles);
            Assert.Contains("未开启共享", refusedResult.Message);
            var oldResult = result.Members.Single(m => m.Uid == "old");
            Assert.False(oldResult.Complete);
            Assert.Equal(0, oldResult.BgiFiles + oldResult.AssistantFiles);
            Assert.Contains("版本不支持", oldResult.Message);
            Assert.Equal(0, Volatile.Read(ref oldDownloadRequests));
            await oldListDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var missingDay = new DateTime(2001, 2, 3);
            var missingResult = Assert.Single((await service.DownloadFullDayAsync(room,
                [new RoomLogMember("missing", "无日志成员", true)], missingDay, MakeDir(root, "output-missing"), null, default)).Members);
            Assert.False(missingResult.Complete);
            Assert.Contains("没有可分享", missingResult.Message);
            var manifest = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "下载结果.txt"));
            Assert.Contains("旧版成员", manifest);
            Assert.Contains("不完整", manifest);

            // 完整日志白名单不能供普通本房间请求复用；普通编号仍回忙标记，不能越权读到完整原文件。
            var busy = new TaskCompletionSource<MemberLogFileChunk>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Chunk(MemberLogFileChunk chunk)
            {
                if (chunk.Uid == "target" && chunk.Done && chunk.TotalChunks == 0) busy.TrySetResult(chunk);
            }
            viewer.OnMemberLogFileChunk += Chunk;
            try
            {
                var normalRequest = Guid.NewGuid().ToString("N");
                await viewer.RequestMemberLogDownloadAsync("target", normalRequest, Path.GetFileName(fullBgi));
                var marker = await busy.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(Path.GetFileName(fullBgi), marker.FileName);
            }
            finally { viewer.OnMemberLogFileChunk -= Chunk; }

            // 离线成员仅有本房间手动备份时必须保存已下载文件但标记不完整，不能当作全天成功。
            await backupTarget.ConnectAsync(url, room, password, "backupTarget", "离线成员", ["viewer", "target", "refused", "old", "missing", "big", "backupTarget"]);
            backupTarget.BeginRoomLogs(Path.Combine(root, "backup/BetterGI.exe"));
            await File.AppendAllTextAsync(backupFile, "room backup only\n");
            var upload = await backupTarget.UploadBackupAsync(today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            Assert.Contains("备份", upload);
            await backupTarget.DisposeAsync();
            BackupMember? savedBackup = null;
            for (var attempt = 0; attempt < 20 && savedBackup == null; attempt++)
            {
                var list = await viewer.ListBackupsAsync(default);
                savedBackup = list.Members.FirstOrDefault(m => m.Uid == "backupTarget" && !string.IsNullOrEmpty(m.Version));
                if (savedBackup == null) await Task.Delay(100);
            }
            Assert.NotNull(savedBackup);
            var backupOutput = MakeDir(root, "output-offline");
            var backupResult = await new RoomLogDownloadService(viewer).DownloadFullDayAsync(room,
                [new RoomLogMember("backupTarget", "离线成员", false) { Backup = savedBackup }], today, backupOutput, null, default);
            var offline = Assert.Single(backupResult.Members);
            Assert.True(offline.Partial);
            Assert.False(offline.Complete);
            Assert.True(offline.BgiFiles > 0);
            Assert.Contains("不完整", offline.Message);
            var backupManifest = await File.ReadAllTextAsync(Path.Combine(backupResult.OutputDirectory, "下载结果.txt"));
            Assert.Contains("不完整", backupManifest);
            var backupSaved = Directory.GetFiles(backupResult.OutputDirectory, "*.log", SearchOption.AllDirectories).Single();
            var backupText = await File.ReadAllTextAsync(backupSaved);
            Assert.DoesNotContain("before room", backupText);

            // 取消正在传输的完整日志：保留真实终态并清理半成品。
            big.BeginRoomLogs(Path.Combine(root, "big/BetterGI.exe"));
            var bigFile = Path.Combine(dirBig, "better-genshin-impact20220202.log");
            var random = new byte[650000];
            RandomNumberGenerator.Fill(random);
            await File.WriteAllTextAsync(bigFile, Convert.ToBase64String(random));
            var cancelDay = new DateTime(2022, 2, 2);
            using var cancel = new CancellationTokenSource();
            void CancelChunk(MemberLogFileChunk chunk)
            {
                if (chunk.Uid == "big" && chunk.FileName == Path.GetFileName(bigFile) && chunk.TotalChunks > 0)
                    cancel.Cancel();
            }
            viewer.OnMemberLogFileChunk += CancelChunk;
            try
            {
                var cancelled = await new RoomLogDownloadService(viewer, TimeSpan.FromSeconds(10)).DownloadFullDayAsync(room,
                    [new RoomLogMember("big", "大文件成员", true)], cancelDay, MakeDir(root, "output-cancel"), null, cancel.Token);
                Assert.True(cancelled.Cancelled);
                var bigResult = Assert.Single(cancelled.Members);
                Assert.False(bigResult.Complete);
                Assert.Contains("取消", bigResult.Message);
                Assert.Empty(Directory.GetFiles(cancelled.OutputDirectory, "*.part", SearchOption.AllDirectories));
            }
            finally { viewer.OnMemberLogFileChunk -= CancelChunk; }
        }
        finally
        {
            try { File.Delete(assistantDayFile); } catch (IOException) { }
            try { File.Delete(assistantOtherFile); } catch (IOException) { }
        }
    }

    private static async Task<T> WaitDialogAsync<T>(Action show) where T : Window
    {
        var result = new TaskCompletionSource<T>();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<T>().FirstOrDefault(w => w.IsVisible);
            if (dialog != null) { timer.Stop(); result.TrySetResult(dialog); }
        };
        timer.Start();
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(show);
        try { return await result.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { timer.Stop(); }
    }

    [Fact]
    public async Task FullMemberLogs_WindowEntry_PickerSelectionCancelAndSwitchedTarget()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Dispatcher.BeginInvoke(async () =>
            {
                try { await VerifyFullMemberLogsWindowAsync(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { app.Shutdown(); }
            });
            app.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(100));
    }

    private static async Task VerifyFullMemberLogsWindowAsync()
    {
        var root = Directory.CreateDirectory(Path.Combine(AssistantDataDirectory.Root, "full-window-" + Guid.NewGuid().ToString("N"))).FullName;
        const string password = "full-window-test";
        var auth = new ControlRoomAuth(root);
        var room = auth.Create(password, "viewer", ["viewer", "target"]).RoomCode;
        var day = new DateTime(2024, 12, 8);
        var code = RandomNumberGenerator.GetInt32(100000, 999999);
        var assistantFile = Path.Combine(LogFileBrowser.AssistantLogDir, $"assistant_runtime.{day:yyyy-MM-dd}.s{code}.log");
        Directory.CreateDirectory(LogFileBrowser.AssistantLogDir);
        var assistantBytes = Encoding.UTF8.GetBytes($"[11:00:00.000] [INF] {code} 窗口完整助手日志\n");
        await File.WriteAllBytesAsync(assistantFile, assistantBytes);
        var dirTarget = Directory.CreateDirectory(Path.Combine(root, "target/log")).FullName;
        var bgiFile = Path.Combine(dirTarget, $"better-genshin-impact{day:yyyyMMdd}.log");
        var bgiBytes = Encoding.UTF8.GetBytes($"[10:30:00.000] [INF] {code} 入房前、换房后与未连接期间完整日志\n" + new string('乙', 30000));
        await File.WriteAllBytesAsync(bgiFile, bgiBytes);
        await using var app = CreateLogServer(root, auth);
        await app.StartAsync();
        var url = app.Urls.Single();
        await using var viewer = new SignalRClient();
        await using var target = new SignalRClient();
        await viewer.ConnectAsync(url, room, password, "viewer", "监控端", ["viewer", "target"], isRemote: true);
        await target.ConnectAsync(url, room, password, "target", "目标成员", ["viewer", "target"]);
        target.BeginRoomLogs(Path.Combine(root, "target/BetterGI.exe"));
        var settings = new DodocoSettingsService(Directory.CreateDirectory(Path.Combine(root, "settings")).FullName);
        using var sharing = new MemberLogShareService(settings, () => target, () => dirTarget, true);
        sharing.EnsureHooked();
        var config = new AssistConfig
        {
            ServerUrl = url, PlayerUid = "viewer", PlayerName = "监控端", ControlRoomPassword = password,
            TeamUids = ["viewer", "target"], DisclaimerAccepted = true, ObserverMode = true,
            BgiPath = Path.Combine(root, "target", "BetterGI.exe")
        };
        var main = new MainViewModel();
        SetField(main, "_config", config);
        SetField(main, "_signalRClient", viewer);
        main.RoomCode = room;
        main.Members.Add(new MemberViewModel { PlayerUid = "target", PlayerName = "目标成员", Online = true });
        var browser = new LogBrowserViewModel(new LogFileBrowser(() => dirTarget), main);
        var popup = new RemoteMemberLogsWindow(browser) { ShowActivated = false, Left = -20000, Top = -20000 };
        try
        {
            popup.Show();
            await Until(() => popup.IsVisible && browser.CanUseSingleRemoteLogs);
            var button = (Button)popup.FindName("DownloadFullMemberLogsButton");
            Assert.True(button.IsEnabled);
            Assert.NotNull(button.ToolTip);
            Assert.Contains("其他房间", button.ToolTip.ToString());

            var picker = await OpenDialogAsync<MemberLogPackPickerWindow>(button);
            var choices = Assert.IsAssignableFrom<IEnumerable<MemberLogPackChoice>>(picker.MembersList.ItemsSource).ToArray();
            var choice = Assert.Single(choices);
            Assert.True(choice.Selected, "成员选择窗口必须默认全选");
            Assert.Equal(DateTime.Today, picker.PackDatePicker.SelectedDate!.Value.Date);
            Invoke((Button)picker.FindName("UnselectAllMembersButton"));
            await Until(() => choices.All(item => !item.Selected));
            Invoke((Button)picker.FindName("SelectAllMembersButton"));
            await Until(() => choices.All(item => item.Selected));
            choice.Selected = false;
            Assert.False(choice.Selected);
            choice.Selected = true;
            picker.PackDatePicker.SelectedDate = day;
            var previous = browser.LastRoomLogDownloadResult;
            Invoke((Button)picker.FindName("PackMembersAcceptButton"));
            await Until(() => !picker.IsVisible);
            await Until(() => !browser.IsRoomLogDownloadRunning && browser.LastRoomLogDownloadResult != null
                && !ReferenceEquals(previous, browser.LastRoomLogDownloadResult));
            var result = browser.LastRoomLogDownloadResult!;
            Assert.False(result.Cancelled);
            var member = Assert.Single(result.Members);
            Assert.True(member.Complete, member.Message);
            Assert.Contains(day.ToString("yyyy-MM-dd"), Path.GetFileName(result.OutputDirectory));
            var zip = result.OutputDirectory + ".zip";
            Assert.True(File.Exists(zip));
            using (var archive = ZipFile.OpenRead(zip))
            {
                var bgiEntry = archive.Entries.Single(e => e.Name == Path.GetFileName(bgiFile));
                using var reader = new StreamReader(bgiEntry.Open());
                Assert.Equal(bgiBytes, Encoding.UTF8.GetBytes(await reader.ReadToEndAsync()));
                Assert.Contains(archive.Entries, e => e.Name == Path.GetFileName(assistantFile));
                Assert.Contains(archive.Entries, e => e.Name == "下载结果.txt");
            }
            Assert.Contains("完整取得所选日期 BGI 和助手日志 1/1 人", browser.RoomLogDownloadStatus);

            // 关闭选择窗口取消：不启动新下载，不覆盖上次结果。
            var keep = browser.LastRoomLogDownloadResult;
            var cancelPicker = await OpenDialogAsync<MemberLogPackPickerWindow>(button);
            Invoke(Find<Button>(cancelPicker, b => b.Content as string == "取消")!);
            await Until(() => !cancelPicker.IsVisible);
            await Task.Delay(150);
            Assert.False(browser.IsRoomLogDownloadRunning);
            Assert.Same(keep, browser.LastRoomLogDownloadResult);

            // 切换房间后旧快照不能再下载目标成员。
            var snapshot = browser.BuildFullLogSnapshot();
            Assert.NotNull(snapshot);
            main.RoomCode = "switched-room";
            await browser.DownloadFullMemberLogsAsync(snapshot!, snapshot!.Members, day);
            Assert.Contains("房间或连接已切换", browser.RoomLogDownloadStatus);
            Assert.Same(keep, browser.LastRoomLogDownloadResult);
        }
        finally
        {
            popup.Close();
            browser.Dispose();
            try { File.Delete(assistantFile); } catch (IOException) { }
        }
    }
}
