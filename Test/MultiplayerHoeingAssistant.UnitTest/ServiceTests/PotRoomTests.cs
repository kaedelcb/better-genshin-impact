using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class PotRoomTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 6)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(5, 1)]
    [InlineData(3, 0)]
    public void NoFixedQuartetOrHolderPoolSize(int mains, int holders)
    {
        var ids = Enumerable.Range(1, mains + holders).Select(i => i.ToString()).ToList();
        var settings = new PotRoomSettings(ids.Skip(mains).ToList(), true, holders != 0);
        Assert.Null(PotRoomEditor.Validate(settings, ids));
        Assert.NotNull(PotRoomEditor.Validate(settings with { MainWorlds = false, HolderWorlds = false }, ids));
        Assert.NotNull(PotRoomEditor.Validate(settings with { HolderUids = ids }, ids));
        Assert.NotNull(PotRoomEditor.Validate(settings with { HolderUids = ["unknown"] }, ids));
        Assert.NotNull(PotRoomEditor.Validate(settings with { Limit = 7 }, ids));
        Assert.NotNull(PotRoomEditor.Validate(new([], false, true), ids));
    }

    [Fact]
    public void ExplicitPotDoesNotUseOldPurchaseBindingsOrShowHolderQuota()
    {
        var profile = new AssistantRoomProfile { RoomType = "pot", ArtifactsPurchaseGroup = "旧绑定" };
        Assert.False(profile.IsPurchaseRoom);
        profile.RoomType = "auto";
        Assert.True(profile.IsPurchaseRoom);
        var member = new PotMemberView("1", true, 0, 0, "今日已用", "等待退队");
        Assert.DoesNotContain("0/6", MainViewModel.FormatPotMember(member, 2));
        Assert.Contains("仅组队", MainViewModel.FormatPotMember(member, 2));
        var main = MainViewModel.FormatPotMember(member with { Holder = false, UsedToday = 5, Completed = 1 }, 2);
        Assert.Contains("1/2", main);
        Assert.Contains("5/6", main);
    }

    [Fact]
    public void ChuanSanResetReceiptIsScopedToOriginalInstanceAndLatestSuccessfulReset()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var identity = "chuansan:" + Guid.NewGuid().ToString("N");
        Assert.False(PotRoundWork.HasChuanSanReset(identity, "first"));
        PotRoundWork.SaveChuanSanReset(identity, "first");
        Assert.True(PotRoundWork.HasChuanSanReset(identity, "first"));
        Assert.False(PotRoundWork.HasChuanSanReset(identity + ":other", "first"));
        Assert.False(PotRoundWork.HasChuanSanReset(identity, "second"));
        PotRoundWork.SaveChuanSanReset(identity, "second");
        Assert.False(PotRoundWork.HasChuanSanReset(identity, "first"));
        Assert.True(PotRoundWork.HasChuanSanReset(identity, "second"));
    }

    [Fact]
    public void ReleaseRecordSurvivesReloadAndCannotBeAdoptedByNextRound()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var identity = Guid.NewGuid().ToString("N");
        var work = PotRoundWork.Load(identity, "123", "round1");
        work.Reject("未启动");
        Assert.Equal(work.Report, PotRoundWork.Load(identity, "123", "round1").Report);
        var next = PotRoundWork.Load(identity, "123", "round2");
        Assert.Null(next.Report);
        Assert.NotEqual(work.Key, next.Key);
        next.Epoch = new() { ProcessId = 3, StartTicksUtc = 42 };
        Assert.Throws<InvalidOperationException>(() => next.Reject("不能伪造释放"));
    }

    [Fact]
    public void SavedPotRegistrationKeepsOriginalGenerationUntilReceiptOrStop()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var identity = Guid.NewGuid().ToString("N");
        var stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        PotRoundWork.RememberOnlineIntent(identity, 17, stamp);
        Assert.Equal((17, stamp), PotRoundWork.PendingOnlineIntent(identity));
        PotRoundWork.ConfirmOnlineIntent(identity, 16); // 旧轮回执不能撤回新报名。
        Assert.Equal((17, stamp), PotRoundWork.PendingOnlineIntent(identity));
        PotRoundWork.ConfirmOnlineIntent(identity, 17);
        PotRoundWork.RememberOnlineIntent(identity, 17, System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.Null(PotRoundWork.PendingOnlineIntent(identity));
        PotRoundWork.RememberOnlineIntent(identity, 18, System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.Equal(18, PotRoundWork.PendingOnlineIntent(identity)!.Value.Generation);
        PotRoundWork.RememberLocalStop(identity);
        Assert.Null(PotRoundWork.PendingOnlineIntent(identity));
    }

    [Fact]
    public void UnknownCrossProcessStopHistoryIsNotARevocationOrANewAuthorization()
    {
        var fence = new ManualStopFence("1:1", 0, null, System.Diagnostics.Stopwatch.Frequency)
        { PreviousStopHistoryKnown = false };
        Assert.Null(PotRoundWork.IntentSurvives(20, 5, false, fence));
        Assert.True(PotRoundWork.IntentSurvives(20, 0, true, fence));
        Assert.False(PotRoundWork.IntentSurvives(20, 1, true, fence));
        Assert.True(PotRoundWork.IntentSurvives(20, null, false, fence with
            { PreviousStopHistoryKnown = true, PreviousPurchaseStopTimestamp = 10 }));
        Assert.False(PotRoundWork.IntentSurvives(20, null, false, fence with
            { PreviousStopHistoryKnown = true, PreviousPurchaseStopTimestamp = 30 }));
    }

    [Fact]
    public async Task LocalStopBeforeFirstDispatchPersistsAndDoesNotCancelLaterExplicitRequest()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var identity = Guid.NewGuid().ToString("N");
        const string uid = "123";
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);
        PotRoundWork.RememberLocalStop(identity);
        var old = PotRoundWork.Load(identity, uid, "old");
        var request = new PotAssignment(new("old", uid, false, new() { [uid] = "主号" }), RequestedAtUtc: before);
        var now = DateTimeOffset.UtcNow;
        old.BindRequest(request, now, now);
        Assert.True(old.ManualCancel);
        Assert.True(PotRoundWork.Load(identity, uid, "old").ManualCancel);
        await Task.Delay(20);
        now = DateTimeOffset.UtcNow;
        var latest = PotRoundWork.Load(identity, uid, "new");
        latest.BindRequest(request with { Round = request.Round with { RoundId = "new" }, RequestedAtUtc = now }, now, now);
        Assert.False(latest.Cancel);
        Assert.False(latest.ManualCancel);
    }

    private static IEnumerable<TextBlock> VisualLabels(DependencyObject root)
    {
        if (root is TextBlock label) yield return label;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in VisualLabels(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    [Fact]
    public async Task RoomEditorUsesRemoteRosterAndSavesOnlyChosenWorlds()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // 只加载正式 WPF 资源，不能 Run，避免启动真实助手和单实例通道。
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                static string ResourcesPath([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
                    System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(source)!, "../../../MultiplayerHoeingAssistant/App.xaml"));
                var xaml = System.Xml.Linq.XDocument.Load(ResourcesPath());
                var ns = xaml.Root!.Name.Namespace;
                var resources = new System.Xml.Linq.XElement(ns + "ResourceDictionary",
                    new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
                    xaml.Root.Element(ns + "Application.Resources")!.Elements());
                app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
                var uids = new List<string> { "100000001", "100000002", "100000003" };
                var room = new AssistantRoomProfile { Id = "pot", Name = "采集", RoomType = "pot", RoomCode = "POT001",
                    Password = "fixture", ServerUrl = "https://example.test", TeamUids = uids };
                AssistantRoomDraft? saved = null;
                var dialog = new AssistantRoomProfilesWindow([room], room.Id, () => room.Id, room.ServerUrl, uids[0],
                    (_, draft, _) => { saved = draft; return Task.FromResult<(AssistantRoomProfile, string?)>((room, null)); },
                    _ => throw new InvalidOperationException(), null, null,
                    readNicknames: (_, _, _, _) => Task.FromResult(new OwnedAssistantRoom(room.RoomCode, false,
                        uids.Select(id => new OwnedAssistantRoomMember(id, "成员" + id[^1])).ToArray(), RoomType: "pot",
                        SupportsPurchaseSettings: true, PotSettings: new([uids[2]], false, true, 2))))
                { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
                try
                {
                    dialog.Show();
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var tab = (TabItem)dialog.FindName("PotTab");
                    Assert.Equal(Visibility.Visible, tab.Visibility);
                    tab.IsSelected = true;
                    dialog.UpdateLayout();
                    var editor = (PotRoomEditor)dialog.FindName("PotEditor");
                    Assert.True(editor.IsEnabled);
                    Assert.Equal(2, editor.Settings.Limit);
                    Assert.False(editor.Settings.MainWorlds);
                    Assert.Equal(uids[2], Assert.Single(editor.Settings.HolderUids));
                    var rows = ((WrapPanel)editor.FindName("Pool")).Children.OfType<CheckBox>().ToArray();
                    Assert.Equal(3, rows.Length);
                    Assert.Contains("成员2", rows[1].Content.ToString());

                    // 同时检查已选和未选的文字，覆盖固定选项和按名单动态生成的复选框。
                    var ink = (SolidColorBrush)dialog.FindResource("RoomInk");
                    foreach (var check in rows.Append(editor.MainWorlds).Append(editor.HolderWorlds))
                    {
                        var label = Assert.Single(VisualLabels(check));
                        Assert.Equal(check.Content, label.Text);
                        Assert.Equal(ink.Color, Assert.IsType<SolidColorBrush>(label.Foreground).Color);
                    }

                    rows[1].IsChecked = true;
                    var save = (Button)dialog.FindName("SaveProfileButton");
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.NotNull(saved?.PotSettings);
                    Assert.Equal(uids.Skip(1), saved!.PotSettings!.HolderUids);
                    Assert.False(saved.PotSettings.MainWorlds);
                    Assert.True(saved.PotSettings.HolderWorlds);
                    Assert.Null(saved.PurchaseSettings);
                    ((ComboBox)dialog.FindName("RoomTypeBox")).SelectedValue = "hoeing";
                    Assert.Equal(Visibility.Collapsed, tab.Visibility);
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)dialog.FindName("ExpectedHoeingCountPanel")).Visibility);
                }
                finally { dialog.Close(); }
                VerifyChuanSanEditor(uids);
                done.SetResult();
            }
            catch (Exception e) { done.TrySetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void VerifyChuanSanEditor(List<string> uids)
    {
        var first = new AssistantRoomProfile { Id = "first", Name = "传三甲", RoomCode = "AAA001", Password = "fixture",
            ServerUrl = "https://example.test", TeamUids = uids, RoomType = ControlRoomType.ChuanSan, ArtifactsPurchaseGroup = "旧绑定" };
        Assert.False(first.IsPurchaseRoom);
        var second = new AssistantRoomProfile { Id = "second", Name = "传三乙", RoomCode = "BBB001", Password = "fixture",
            ServerUrl = first.ServerUrl, TeamUids = uids, RoomType = ControlRoomType.ChuanSan };
        var a = new ChuanSanRoomSettings([uids[0], uids[1]], 2, 5, true, false, true, false);
        var other = new ChuanSanRoomSettings([uids[2]], 3, 30, false, true, false, true);
        OwnedAssistantRoom Info(string code) => new(code, false, uids.Select(uid => new OwnedAssistantRoomMember(uid, "成员" + uid[^1])).ToArray(),
            RoomType: ControlRoomType.ChuanSan, ChuanSanSettings: code == first.RoomCode ? a : other, ChuanSanRevision: code);
        AssistantRoomDraft? saved = null;
        var delay = new TaskCompletionSource<OwnedAssistantRoom>(TaskCreationOptions.RunContinuationsAsynchronously);
        AssistantRoomProfilesWindow Open(bool monitor = false) => new([first, second], first.Id, () => first.Id, first.ServerUrl, uids[0],
            (profile, draft, _) => { saved = draft; return Task.FromResult<(AssistantRoomProfile, string?)>((profile!, null)); },
            _ => throw new InvalidOperationException(), null, null,
            readNicknames: (_, code, _, _) => code == first.RoomCode ? delay.Task : Task.FromResult(Info(code)), monitorOnly: monitor)
        { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        void Check(AssistantRoomProfilesWindow dialog, int size, string worlds)
        {
            var tab = (TabItem)dialog.FindName("ChuanSanTab");
            Assert.Equal(Visibility.Visible, tab.Visibility);
            tab.IsSelected = true;
            dialog.UpdateLayout();
            Assert.Equal(size, ((ComboBox)dialog.FindName("ChuanSanSize")).SelectedItem);
            Assert.Equal(worlds, ((TextBox)dialog.FindName("ChuanSanWorlds")).Text);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)dialog.FindName("ExpectedHoeingCountPanel")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((TabItem)dialog.FindName("PotTab")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((TabItem)dialog.FindName("PurchaseTab")).Visibility);
        }
        var local = Open();
        try
        {
            local.Show();
            var list = (ListBox)local.FindName("ProfilesList");
            list.SelectedItem = second;
            delay.SetResult(Info(first.RoomCode));
            local.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Check(local, 3, "30");
            Assert.True(((CheckBox)local.FindName("ChuanSanFollow")).IsChecked);
            list.SelectedItem = first;
            local.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Check(local, 2, "5");
            Assert.Contains("不足一组", ((TextBlock)local.FindName("ChuanSanSummary")).Text);
            ((CheckBox)local.FindName("ChuanSanFollow")).IsChecked = true;
            ((Button)local.FindName("SaveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(saved?.ChuanSanSettings?.HoldersFollow);
            Assert.Equal(first.RoomCode, saved!.ChuanSanRevision);
            Assert.Equal(a.MainUids, saved.ChuanSanSettings!.MainUids);
            Assert.Null(saved.PotSettings);
            Assert.Null(saved.PurchaseSettings);
        }
        finally { local.Close(); }
        var monitor = Open(monitor: true);
        try
        {
            monitor.Show();
            Assert.False(((FrameworkElement)monitor.FindName("ChuanSanEditor")).IsEnabled);
            Assert.Contains("连接执行端", ((TextBlock)monitor.FindName("ChuanSanHint")).Text);
        }
        finally { monitor.Close(); }
        var remote = new AssistantRoomProfilesWindow([second], second.Id, () => second.Id, second.ServerUrl, uids[0],
            (_, draft, _) => { saved = draft; return Task.FromResult<(AssistantRoomProfile, string?)>((second, null)); }, _ => { })
            { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            var launcher = new HolderLaunchCard(second.RoomCode, second.ServerUrl,
                (_, _) => Task.FromResult(new HolderLaunchRoomReply(IsChuanSan: true)), uid => uid);
            remote.PoolExchange = (request, _) =>
            {
                Assert.Equal(second.RoomCode, request.RoomCode);
                Assert.Empty(request.Password);
                return Task.FromResult(new ChuanSanPoolReply(true, Revision: "pool", Accounts: []));
            };
            remote.ShowRemoteChuanSan(Info(second.RoomCode), "执行端乙", launcher);
            remote.Show();
            Check(remote, 3, "30");
            Assert.Equal(Visibility.Visible, ((TabItem)remote.FindName("HolderLaunchTab")).Visibility);
            Assert.True(launcher.IsEnabled);
            Assert.Equal(Visibility.Visible, launcher.Visibility);
            Assert.Equal("pool", Assert.Single(AssistantRoomProfilesWindow.ParseChuanSanImport("A----test\tpool", null)).Nickname);
            Assert.Throws<InvalidOperationException>(() => AssistantRoomProfilesWindow.ParseChuanSanImport("A----test\nA----other", null));
            ((TextBox)remote.FindName("ChuanSanWorlds")).Text = "31";
            ((Button)remote.FindName("SaveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(31, saved!.ChuanSanSettings!.HolderWorlds);
            Assert.Equal(second.RoomCode, saved.ChuanSanRevision);
        }
        finally { if (remote.IsVisible) remote.Close(); }
    }
}
