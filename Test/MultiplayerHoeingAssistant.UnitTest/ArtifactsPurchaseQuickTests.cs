using System.Reflection;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest;

[Collection("MultiRoomWpf")]
public sealed class ArtifactsPurchaseQuickTests
{
    private static readonly string[] RoomUids = ["main-b", "holder-2", "main-a", "main-d", "holder-1", "main-c", "holder-3"];
    private static readonly PurchaseRoomSettings Settings = new(["holder-1", "holder-2", "holder-3"]);

    private static (MainViewModel Vm, AssistConfig Config) Fixture()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var room = new AssistantRoomProfile { Id = "purchase", RoomCode = "ROOM-A", TeamUids = [.. RoomUids] };
        var config = new AssistConfig
        {
            PlayerUid = RoomUids[0], ClientInstanceId = "executor-instance", TeamUids = [.. RoomUids],
            RoomProfiles = [room], ActiveRoomProfileId = room.Id
        };
        var vm = new MainViewModel();
        typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, config);
        return (vm, config);
    }

    private static void Publish(MainViewModel vm, PurchaseSyncReply reply)
    {
        typeof(MainViewModel).GetMethod("PublishPurchaseRoom", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [reply]);
        // No live server or BGI required for the UI snapshot test.
        (typeof(MainViewModel).GetField("_purchaseTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm) as Timer)?.Dispose();
    }

    [Fact]
    public void ExpandedRosterUsesActualGroupInsteadOfFirstRoundForRelease()
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
        config.OnlineHoeingGroupNames = ["团购配置组"];
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        var pool = new PurchaseRoomSettings([.. Settings.HolderUids, "holder-4", "holder-5", "holder-6"]);
        string[] roster = [.. RoomUids, "holder-4", "holder-5", "holder-6"];
        Assert.Equal(new[] { "main-b", "main-a", "main-d", "main-c" }, ArtifactsPurchaseBinding.MainUids(roster, pool));
        var view = new PurchaseRoomView("batch", "main-b", false,
            [new("holder-1", "holder", "Releasing", StartInstructionId: "second")], CurrentRoundId: "batch:1",
            ActiveRounds: [new("batch:1", "main-b", ["holder-4", "holder-5", "holder-6"]),
                new("batch:2", "main-a", ["holder-1", "holder-2", "holder-3"])]);
        Assert.Null(view.RoundFor("main-d"));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!;
        var state = new ArtifactsPurchaseLocalState { Identity = identity, HolderReleaseRoundId = "batch:2",
            HolderReleaseStartInstructionId = "second", Revoked = true };
        typeof(MainViewModel).GetField("_purchaseState", flags)!.SetValue(vm, state);
        Publish(vm, new(true, pool, view, [], []));
        var events = new List<PurchaseEvent>();
        Assert.True(vm.AppendResetHolderRelease(state, events, () => false));
        Assert.All(events, e => Assert.Equal("batch:2", e.RoundId));
    }

    [Fact]
    public void PurchaseCardsPutMainsFirstWithoutChangingMemberOrderOrSelection()
    {
        var (vm, config) = Fixture();
        config.ViewedRoomProfileId = config.ActiveRoomProfileId;
        var holder = new MemberViewModel { PlayerUid = "holder-2", Online = true, IsSelected = true };
        var main = new MemberViewModel { PlayerUid = "main-b", Online = false };
        var secondHolder = new MemberViewModel { PlayerUid = "holder-1" };
        vm.Members.Add(holder);
        vm.Members.Add(main);
        vm.Members.Add(secondHolder);
        Publish(vm, new(true, null, null, [], []));
        Assert.Empty(holder.ArtifactsPurchaseRoleText);
        Assert.Equal("等待配置占位小号", holder.ArtifactsPurchaseStatus);

        // 先到成员、后到共享设置，随后再有主号加入。
        Publish(vm, new(true, Settings, null, [], []));
        Assert.Equal([main, holder, secondHolder], vm.DisplayedMembers);
        var lateMain = new MemberViewModel { PlayerUid = "main-a", Online = true };
        vm.Members.Add(lateMain);
        Assert.Equal([main, lateMain, holder, secondHolder], vm.DisplayedMembers);
        Assert.Equal([holder, main, secondHolder, lateMain], vm.Members);
        Assert.True(holder.IsSelected);

        // 轮次内角色优先于共享设置，角色变化无需等待成员列表再次刷新。
        var round = new PurchaseRoomView("batch", null, false, [new("holder-2", "main", "waiting"), new("main-b", "holder", "waiting")]);
        Publish(vm, new(true, Settings, round, [], []));
        Assert.Equal([holder, lateMain, main, secondHolder], vm.DisplayedMembers);
        Assert.Equal("主号", holder.ArtifactsPurchaseRoleText);
        Assert.Equal("占位小号", main.ArtifactsPurchaseRoleText);
        Assert.Equal("等待", main.ArtifactsPurchaseStatus);
        Publish(vm, new(false, null, null, [], []));
        Assert.Equal(vm.Members.ToArray(), vm.DisplayedMembers);
        Assert.All(vm.Members, member => Assert.Empty(member.ArtifactsPurchaseRoleText));
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 6)]
    [InlineData(3, 4)]
    [InlineData(5, 3)]
    [InlineData(61, 3)]
    public void ShortcutsAndOneClickIncludeEveryConfiguredMain(int mainCount, int holderCount)
    {
        var (vm, config) = Fixture();
        var mains = Enumerable.Range(1, mainCount).Select(i => $"main-{i}").ToArray();
        var settings = new PurchaseRoomSettings(Enumerable.Range(1, holderCount).Select(i => $"holder-{i}").ToList());
        config.PlayerUid = mains[0];
        config.TeamUids = [.. mains, .. settings.HolderUids];
        config.ActiveRoomProfile!.TeamUids = [.. config.TeamUids];
        foreach (var uid in config.TeamUids)
            vm.Members.Add(new() { PlayerUid = uid, Online = true, IsSelected = true });
        Publish(vm, new(true, settings, null, [], []));
        Assert.Equal(mains, vm.PurchaseMainShortcuts.Select(m => m.Uid));
        Assert.Equal(mains, vm.GetManualPurchaseTargets().Select(m => m.PlayerUid));
        Assert.Equal(mains[^1], Assert.Single(vm.GetManualPurchaseTargets(mains[^1])).PlayerUid);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void OneClickUsesOnlyCheckedOnlineMainsInConfiguredOrderAndSingleButtonIgnoresSelection(int count)
    {
        var (vm, _) = Fixture();
        var mainUids = ArtifactsPurchaseBinding.MainUids(RoomUids, Settings);
        var selected = mainUids.Take(count).ToArray();
        foreach (var uid in RoomUids.Reverse())
            vm.Members.Add(new() { PlayerUid = uid, Online = true, IsSelected = selected.Contains(uid) || Settings.HolderUids.Contains(uid), PlayerName = uid + "昵称" });
        Publish(vm, new(true, Settings, null, [], []));
        Assert.Equal(new[] { "main-b", "main-a", "main-d", "main-c" }, mainUids);
        Assert.Equal(selected, vm.GetManualPurchaseTargets().Select(m => m.PlayerUid));
        Assert.Equal(mainUids, vm.PurchaseMainShortcuts.Select(m => m.Uid));
        Assert.All(vm.PurchaseMainShortcuts, m => Assert.Equal(m.Uid + "昵称", m.Name));
        Assert.Equal("main-c", Assert.Single(vm.GetManualPurchaseTargets("main-c")).PlayerUid);
        Assert.Empty(vm.GetManualPurchaseTargets("holder-1"));
        vm.Members.Single(m => m.PlayerUid == "main-b").Online = false;
        vm.RebuildDisplayedMembers();
        Assert.False(vm.PurchaseMainShortcuts.Single(m => m.Uid == "main-b").Online);
        Assert.Empty(vm.GetManualPurchaseTargets("main-b"));
        Assert.DoesNotContain(vm.GetManualPurchaseTargets(), m => m.PlayerUid == "main-b");
    }

    [Fact]
    public void PurposeAndRolesAreDisplayedWithoutADispatchedRoundAndClearOnOrdinaryBinding()
    {
        var (vm, config) = Fixture();
        var main = new MemberViewModel { PlayerUid = "main-b", Online = true, PlayerName = "主号昵称" };
        vm.Members.Add(main);
        Publish(vm, new(true, Settings, null, [], []));
        Assert.True(vm.IsArtifactsPurchaseRoom);
        Assert.True(main.IsArtifactsPurchaseMember);
        Assert.Equal("主号", main.ArtifactsPurchaseRoleText);
        Assert.Equal("待同步", main.ArtifactsPurchaseStatus);
        Assert.Equal("main-c", vm.PurchaseMainShortcuts.Single(m => m.Uid == "main-c").Name); // 尚未上报昵称/完全离线
        var holder = new MemberViewModel { PlayerUid = "holder-1" };
        vm.Members.Add(holder); // 后到成员不能等下一次轮次才能显示团购
        Assert.True(holder.IsArtifactsPurchaseMember);
        Assert.Equal("占位小号", holder.ArtifactsPurchaseRoleText);
        Assert.Equal("待同步", holder.ArtifactsPurchaseStatus);
        var otherRoom = new MemberViewModel { PlayerUid = main.PlayerUid, IsActiveRoomMember = false };
        vm.DisplayedMembers.Add(otherRoom);

        var changedSettings = new PurchaseRoomSettings(["main-c", "holder-2", "holder-3"]);
        Publish(vm, new(true, changedSettings, null, [], []));
        Assert.False(otherRoom.IsArtifactsPurchaseMember);
        Assert.Empty(otherRoom.ArtifactsPurchaseStatus);
        Assert.Equal("主号", holder.ArtifactsPurchaseRoleText);
        Assert.Contains(vm.PurchaseMainShortcuts, m => m.Uid == "holder-1");
        var oldRound = new PurchaseRoomView("old-batch", null, true, [new("main-b", "main", "completed")]);
        Publish(vm, new(false, null, oldRound, [], []));
        Assert.False(vm.IsArtifactsPurchaseRoom);
        Assert.False(main.IsArtifactsPurchaseMember);
        Assert.Empty(main.ArtifactsPurchaseStatus);
        Assert.Empty(vm.PurchaseMainShortcuts);
        Assert.Empty(vm.GetManualPurchaseTargets());
        Publish(vm, new(true, changedSettings, null, [], []));
        Assert.Equal(changedSettings, config.ActiveRoomProfile!.ArtifactsPurchaseSettings);
        Assert.DoesNotContain("完成", main.ArtifactsPurchaseStatus);
    }

    [Fact]
    public void MonitorRestoresRoomPurposeAcrossRestartAndUnknownRepliesUntilExplicitOrdinaryConfirmation()
    {
        var roomCode = Guid.NewGuid().ToString("N");
        const string server = "https://purchase-memory.example.test";
        (MainViewModel Vm, AssistConfig Config) Monitor(string room, string address = server)
        {
            var (vm, config) = Fixture();
            config.ObserverMode = true;
            config.ServerUrl = address;
            config.ActiveRoomProfile!.RoomCode = room;
            config.ActiveRoomProfile.ServerUrl = address;
            vm.RoomCode = room;
            vm.Members.Add(new() { PlayerUid = "main-b", PlayerName = "主号", Online = false });
            typeof(MainViewModel).GetMethod("NotifyRoomProfilesCore", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [false]);
            (typeof(MainViewModel).GetField("_purchaseTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm) as Timer)?.Dispose();
            return (vm, config);
        }

        var (first, _) = Monitor(roomCode);
        Assert.False(first.IsArtifactsPurchaseRoom);
        Publish(first, new(true, Settings, new("old-batch", "main-b", true, []), [], []));
        var (restarted, config) = Monitor(roomCode);
        Assert.True(restarted.IsArtifactsPurchaseRoom);
        Assert.True(Assert.Single(restarted.Members).IsArtifactsPurchaseMember);
        Assert.Equal("待同步", restarted.ArtifactsPurchaseSummary);
        Assert.Equal(4, restarted.PurchaseMainShortcuts.Count);
        Assert.All(restarted.PurchaseMainShortcuts, m => Assert.False(m.Online));
        Assert.Empty(restarted.GetManualPurchaseTargets());
        Publish(restarted, new(false, null, null, [], [])); // 未识别或旧服务端的布尔回执
        Assert.True(restarted.IsArtifactsPurchaseRoom);
        Assert.Equal(Settings.HolderUids, config.ActiveRoomProfile!.ArtifactsPurchaseSettings!.HolderUids);
        Assert.False(Monitor(roomCode + "-other").Vm.IsArtifactsPurchaseRoom);
        Assert.False(Monitor(roomCode, "https://another.example.test").Vm.IsArtifactsPurchaseRoom);
        var original = config.ActiveRoomProfile;
        var other = new AssistantRoomProfile { Id = "other", RoomCode = roomCode + "-other", ServerUrl = server };
        config.RoomProfiles.Add(other);
        void SwitchTo(AssistantRoomProfile target)
        {
            typeof(MainViewModel).GetMethod("ResetPurchaseRoomAfterDeparture", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(restarted, null);
            config.ActiveRoomProfileId = target.Id;
            restarted.RoomCode = target.RoomCode;
            typeof(MainViewModel).GetMethod("NotifyRoomProfilesCore", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(restarted, [false]);
        }
        SwitchTo(other);
        Assert.False(restarted.IsArtifactsPurchaseRoom);
        SwitchTo(original!);
        Assert.True(restarted.IsArtifactsPurchaseRoom);

        // 缓存恢复仅用于监控端，切回执行模式仍由本机绑定和实时同步确认。
        var (executor, executorConfig) = Monitor(roomCode);
        executorConfig.ObserverMode = false;
        typeof(MainViewModel).GetMethod("NotifyModeBindings", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(executor, null);
        Assert.False(executor.IsArtifactsPurchaseRoom);
        Assert.Null(executorConfig.ActiveRoomProfile!.ArtifactsPurchaseSettings);

        var changed = Settings with { HolderUids = ["main-c", "holder-2", "holder-3"] };
        Publish(restarted, new(true, changed, null, [], [], RoomPurposeConfirmed: true));
        Assert.Contains(restarted.PurchaseMainShortcuts, m => m.Uid == "holder-1");
        Publish(restarted, new(false, null, null, [], [], RoomPurposeConfirmed: true));
        Assert.False(restarted.IsArtifactsPurchaseRoom);
        Assert.False(Assert.Single(restarted.Members).IsArtifactsPurchaseMember);
        Assert.Empty(restarted.PurchaseMainShortcuts);
        Assert.False(Monitor(roomCode).Vm.IsArtifactsPurchaseRoom);
    }

    [Fact]
    public void PurchaseQueueUsesSnapshotOrderAndNeverNumbersLegacyWaitingMembers()
    {
        var (vm, _) = Fixture();
        vm.Members.Add(new() { PlayerUid = "main-a", PlayerName = "同名" });
        vm.Members.Add(new() { PlayerUid = "main-d", PlayerName = "同名" });
        var view = new PurchaseRoomView("batch", "main-b", false,
            [new("main-b", "main", "Collecting"), new("main-a", "main", "Waiting"),
             new("main-c", "main", "Waiting", Participating: false), new("main-d", "main", "Deferred"),
             new("holder-1", "holder", "Waiting")]);
        void Show(PurchaseRoomView snapshot) => Publish(vm, new(true, Settings, snapshot, [], []));
        Show(view);
        Assert.Equal("等待名单：同名（main-a）、同名（main-d）", vm.PurchaseQueueText);
        Show(view with { PendingQueue = ["main-d", "main-a"] });
        Assert.Equal("排队：1. 同名（main-d） → 2. 同名（main-a）", vm.PurchaseQueueText);
        Show(view with { PendingQueue = [] });
        Assert.Empty(vm.PurchaseQueueText);
        Show(view with { PendingQueue = ["main-a"], Ended = true });
        Assert.Empty(vm.PurchaseQueueText);
    }

    [Fact]
    public async Task PurchaseHeaderStaysOnTitleRowAndCardUsesReportedRoute()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                var (vm, config) = Fixture();
                config.ViewedRoomProfileId = config.ActiveRoomProfileId;
                vm.CurrentPage = AppPage.Home;
                var main = new MemberViewModel
                {
                    PlayerUid = "main-b", PlayerName = "采集主号", Online = true, BgiStatus = "running",
                    TaskRunning = true, TaskStatusAvailable = true, CurrentTaskName = "狗粮团购",
                    CurrentTaskGroupName = "联机狗粮团购", CurrentRouteDisplay = "第 3/12 条线路 · 枫丹西线"
                };
                vm.Members.Add(main);
                var window = new Views.MainWindow(vm)
                {
                    ShowActivated = false, ShowInTaskbar = false, Width = 1200, Height = 850,
                    WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, Top = -20000
                };
                try
                {
                    window.Pet.Shutdown();
                    window.Show();
                    window.UpdateLayout();
                    var header = Assert.IsType<System.Windows.Controls.DockPanel>(window.FindName("PurchaseHeader"));
                    var titleRow = Assert.IsType<System.Windows.Controls.Grid>(window.FindName("QuickCommandsHeader"));
                    Assert.False(header.IsVisible);
                    var initialHeight = titleRow.ActualHeight;
                    Assert.True(initialHeight > 0);

                    var view = new PurchaseRoomView("batch", main.PlayerUid, false,
                    [new(main.PlayerUid, "main", "Collecting"), new("main-a", "main", "Waiting"),
                        new("main-c", "main", "Partial", "测试错误"), new("holder-1", "holder", "Positioned")]);
                    Publish(vm, new(true, Settings, view, [], []));
                    window.UpdateLayout();
                    var summary = Assert.IsType<System.Windows.Controls.TextBlock>(window.FindName("PurchaseHeaderSummary"));
                    var counts = Assert.IsType<System.Windows.Controls.TextBlock>(window.FindName("PurchaseHeaderCounts"));
                    Assert.True(header.IsVisible);
                    Assert.Equal(initialHeight, titleRow.ActualHeight);
                    Assert.Equal("采集主号 · 采集", summary.Text);
                    Assert.Equal("采集 1 · 等待 1 · 已占位 1 · 异常 1", counts.Text);
                    var queue = Assert.IsType<System.Windows.Controls.TextBlock>(window.FindName("PurchaseQueue"));
                    Assert.True(queue.IsVisible);
                    Assert.Equal("等待名单：main-a", queue.Text);
                    view = view with { PendingQueue = ["main-a"] };
                    Publish(vm, new(true, Settings, view, [], []));
                    window.UpdateLayout();
                    Assert.Equal("排队：1. main-a", queue.Text);
                    var queueHeight = queue.ActualHeight;
                    Assert.True(queueHeight > 0);

                    main.PlayerName = string.Concat(Enumerable.Repeat("成员昵称", 20));
                    Publish(vm, new(true, Settings, view, [], []));
                    window.Width = window.MinWidth;
                    window.UpdateLayout();
                    Assert.Equal(initialHeight, titleRow.ActualHeight);
                    Assert.Equal(System.Windows.TextTrimming.CharacterEllipsis, summary.TextTrimming);
                    Assert.True(counts.ActualWidth > 0);
                    var longName = string.Concat(Enumerable.Repeat("候场昵称", 30));
                    vm.Members.Add(new() { PlayerUid = "main-a", PlayerName = longName });
                    window.UpdateLayout();
                    Assert.Equal("排队：1. " + longName, queue.Text);
                    Assert.True(queue.ActualHeight > queueHeight);
                    var shortcuts = (System.Windows.Controls.ItemsControl)window.FindName("PurchaseMainShortcutsControl");
                    Assert.True(shortcuts.IsVisible && shortcuts.ActualHeight > 0);
                    Assert.True(shortcuts.TranslatePoint(new(), window).Y + shortcuts.ActualHeight <= window.ActualHeight);

                    var items = Assert.IsType<System.Windows.Controls.ItemsControl>(window.FindName("DisplayedMembersControl"));
                    var card = Assert.IsType<System.Windows.Controls.ContentPresenter>(items.ItemContainerGenerator.ContainerFromItem(main));
                    var badge = Assert.IsType<System.Windows.Controls.TextBlock>(card.ContentTemplate.FindName("MemberTaskBadge", card));
                    Assert.Equal(main.CurrentRouteDisplay, badge.Text);
                    main.CurrentRouteDisplay = null;
                    Assert.Equal("暂无线路", badge.Text);
                    main.CurrentScriptRouteName = "璃月北线";
                    Assert.Equal("璃月北线", badge.Text);
                    main.TaskStatusAvailable = false;
                    Assert.Equal("线路待确认", badge.Text);
                    main.Online = false;
                    Assert.Equal("离线", badge.Text);

                    Publish(vm, new(false, null, null, [], []));
                    Assert.False(header.IsVisible);

                    config.ObserverMode = true;
                    config.ServerUrl = "https://purchase-status.example.test";
                    config.ClientInstanceId = Guid.NewGuid().ToString("N");
                    vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
                    vm.Members.Clear();
                    Publish(vm, new(true, Settings, null, [], [], RoomPurposeConfirmed: true, RoomType: ControlRoomType.Purchase));
                    window.UpdateLayout();
                    Assert.Equal("待同步", summary.Text);
                    Assert.False(queue.IsVisible);
                    Assert.Empty(items.Items);

                    // 模拟当前连接接收的真实成员快照，不调用线上服务。
                    var client = new SignalRClient();
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    client.ControlContext = (string)typeof(MainViewModel).GetMethod("CurrentControlContext", flags)!.Invoke(vm, null)!;
                    typeof(SignalRClient).GetField("_roomCode", flags)!.SetValue(client, vm.RoomCode);
                    typeof(SignalRClient).GetField("_serverUrl", flags)!.SetValue(client, config.ServerUrl);
                    typeof(MainViewModel).GetField("_signalRClient", flags)!.SetValue(vm, client);
                    typeof(MainViewModel).GetMethod("WireSignalRClient", flags)!.Invoke(vm, [client]);
                    vm.IsConnected = true;
                    Publish(vm, new(true, Settings, view, [], [], RoomPurposeConfirmed: true, RoomType: ControlRoomType.Purchase));
                    ControlRoomPlayer Packet(string? route) => new()
                    {
                        PlayerUid = main.PlayerUid, PlayerName = "目标执行端", Online = true, BgiStatus = "running",
                        TaskRunning = true, TaskStatusAvailable = true, CurrentTaskName = "狗粮团购", CurrentRouteDisplay = route
                    };
                    client.ApplyRoomSnapshot(new() { Full = true, Revision = 1, Players = [Packet("远端南线")] });
                    window.UpdateLayout();
                    var remote = Assert.Single(vm.Members);
                    var remoteCard = Assert.IsType<System.Windows.Controls.ContentPresenter>(items.ItemContainerGenerator.ContainerFromItem(remote));
                    var remoteBadge = Assert.IsType<System.Windows.Controls.TextBlock>(remoteCard.ContentTemplate.FindName("MemberTaskBadge", remoteCard));
                    Assert.Equal("远端南线", remoteBadge.Text);
                    Assert.Equal("排队：1. main-a", queue.Text);
                    var waiting = new ControlRoomPlayer { PlayerUid = "main-a", PlayerName = "远端候场" };
                    client.ApplyRoomSnapshot(new() { Full = false, Revision = 2, Changed = [waiting] });
                    window.UpdateLayout();
                    Assert.Equal("排队：1. 远端候场", queue.Text);
                    vm.MarkPurchaseViewDisconnected();
                    window.UpdateLayout();
                    Assert.False(queue.IsVisible);
                    client.ApplyRoomSnapshot(new() { Full = false, Revision = 3, Changed = [Packet(null)] });
                    Assert.Equal("暂无线路", remoteBadge.Text);
                    var previousRoom = vm.RoomCode;
                    config.ActiveRoomProfile.RoomCode = "ROOM-B";
                    vm.RoomCode = "ROOM-B";
                    client.ApplyRoomSnapshot(new() { Full = false, Revision = 4, Changed = [Packet("旧房间线路")] });
                    Assert.Equal("暂无线路", remoteBadge.Text);
                    Assert.NotEqual(previousRoom, vm.RoomCode);
                }
                finally { window.Close(); vm.Shutdown(); app.Shutdown(); }
                done.TrySetResult();
            }
            catch (Exception error) { done.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task LocalRoundMinimizesVisibleAssistantOnceAndKeepsManualRestore()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                var (vm, config) = Fixture();
                config.ServerUrl = "https://purchase-window.example.test";
                config.ClientInstanceId = Guid.NewGuid().ToString("N");
                config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
                config.OnlineHoeingGroupNames = ["团购配置组"];
                vm.RoomCode = config.ActiveRoomProfile.RoomCode;
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var state = (ArtifactsPurchaseLocalState)typeof(MainViewModel).GetMethod("GetPurchaseState", flags)!.Invoke(vm, [true])!;
                var window = new Views.MainWindow(vm) { ShowActivated = false, ShowInTaskbar = false,
                    WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
                app.Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        window.Show();
                        Assert.False(vm.HasActivePurchaseRound);
                        var instruction = new PurchaseInstruction("start", "StartRound", "round",
                            new("round", config.PlayerUid, config.PlayerUid, new Dictionary<string, string>()));
                        typeof(MainViewModel).GetMethod("AcceptPurchaseInstructions", flags)!.Invoke(vm,
                            [state, new PurchaseSyncReply(true, Settings, null, [instruction], [])]);
                        var round = Assert.IsType<ArtifactsPurchaseLocalRound>(state.Round);
                        Assert.True(vm.HasActivePurchaseRound);
                        Assert.Equal(System.Windows.WindowState.Normal, window.WindowState);
                        Task Prepare() => Task.Run(() => vm.MinimizeForPurchaseRoundAsync(round, state.Lifetime.Token));
                        await Prepare();
                        Assert.Equal(System.Windows.WindowState.Minimized, window.WindowState);
                        window.WindowState = System.Windows.WindowState.Normal;
                        round.EverSubmitted = true;
                        await Prepare();
                        Assert.Equal(System.Windows.WindowState.Normal, window.WindowState);
                        round.EverSubmitted = false;
                        window.Hide();
                        await Prepare();
                        Assert.False(window.IsVisible);
                        Assert.Equal(System.Windows.WindowState.Normal, window.WindowState);
                        state.Revoked = true;
                        Assert.False(vm.HasActivePurchaseRound);

                        state.Revoked = false;
                        window.Show();
                        config.ObserverMode = true;
                        foreach (var connected in new[] { false, true })
                        {
                            vm.IsConnected = connected;
                            await Prepare();
                            Assert.Equal(System.Windows.WindowState.Normal, window.WindowState);
                        }
                        config.ObserverMode = false;
                        vm.IsConnected = false;
                    }
                    catch (Exception e) { done.TrySetException(e); }
                    finally { window.Close(); vm.Shutdown(); app.Shutdown(); }
                });
                app.Run();
                done.TrySetResult();
            }
            catch (Exception e) { done.TrySetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ManualOnlineCanAckItsCurrentGenerationWithoutAckingAnUnsavedRound()
    {
        var state = new ArtifactsPurchaseLocalState();
        var intents = new OnlineIntentLifecycle(_ => { });
        var generation = state.AcceptManualOnline(new("manual", "ManualOnline", ""), intents);
        Assert.True(generation > 0);
        state.MarkHandled("start");
        Assert.Equal("manual", Assert.Single(state.LiveManualOnlineAcks(generation)));
        Assert.Empty(state.LiveManualOnlineAcks(generation + 1));
        state.AcksDelivered(["manual"]);
        Assert.Empty(state.LiveManualOnlineAcks(generation));
        Assert.Equal("start", Assert.Single(state.PendingAcks()));
    }

    [Fact]
    public void PreparationDeadlineWaitsForTheMatchingRoundWhenBindingIsUnknown()
    {
        var (vm, config) = Fixture();
        var state = new ArtifactsPurchaseLocalState { Identity = Guid.NewGuid().ToString("N") };
        var context = new PurchaseContext("batch:1", config.PlayerUid, config.PlayerUid, new Dictionary<string, string>());
        PurchaseInstruction[] instructions = [new("start", "StartRound", context.RoundId, context),
            new("end", "EndRound", context.RoundId, Reason: "host_preparation_timeout")];
        var sync = typeof(MainViewModel).GetMethod("AcceptPurchaseInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var reply = new PurchaseSyncReply(true, Settings, null, instructions, []);
        sync.Invoke(vm, [state, reply]);
        Assert.Null(state.Round);
        Assert.Empty(state.PendingAcks());
        state.Round = new() { Context = context, Group = "团购", InstructionId = "start" };
        sync.Invoke(vm, [state, reply]);
        Assert.True(state.Round!.StopRequested);
        Assert.True(state.IsHandled("end"));
    }

    [Fact]
    public async Task AnEndedRoundDoesNotRestartWhenItsOriginalBgiHasExited()
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var round = new ArtifactsPurchaseLocalRound
        {
            Context = new("batch:1", config.PlayerUid, config.PlayerUid, new Dictionary<string, string>()),
            Group = "团购", Epoch = new() { ProcessId = int.MaxValue, StartTicksUtc = 1 },
            Submitted = true, EverSubmitted = true, EndRequested = true,
        };
        var state = new ArtifactsPurchaseLocalState { Round = round,
            Identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])! };
        var advance = typeof(MainViewModel).GetMethod("AdvancePurchaseRoundAsync", flags)!;
        await (Task)advance.Invoke(vm, [state])!;
        Assert.Equal("groupFailed", round.TerminalKind);
        Assert.False(round.Submitted);
        Assert.True(round.EverSubmitted);
    }

    [Fact]
    public async Task WaitingTaskKeepsOccupiedInstructionUntilAcceptedOrWithdrawn()
    {
        var (vm, _) = Fixture();
        typeof(MainViewModel).GetField("_commandExecutor", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new CommandExecutor(null!, "unused"));
        var instruction = new PurchaseInstruction("waiting-1", "WaitingTask", "");
        var state = new ArtifactsPurchaseLocalState { Identity = Guid.NewGuid().ToString("N"), Waiting = instruction };
        var sync = typeof(MainViewModel).GetMethod("AcceptPurchaseInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var advance = typeof(MainViewModel).GetMethod("StartPurchaseWaitingAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var occupied = new CommandResult { Status = "failed", ErrorCode = "execution_occupied" };
        Assert.Equal(PurchaseLaunchResult.Retry, MainViewModel.ClassifyPurchaseLaunch(occupied));
        state.WaitingLaunch = Task.FromResult(MainViewModel.ClassifyPurchaseLaunch(occupied));
        await (Task)advance.Invoke(vm, [state])!;
        Assert.Equal(instruction, state.Waiting);
        Assert.Empty(state.PendingAcks());

        state.WaitingLaunch = Task.FromResult(MainViewModel.ClassifyPurchaseLaunch(new() { Status = "success" }));
        await (Task)advance.Invoke(vm, [state])!;
        sync.Invoke(vm, [state, new PurchaseSyncReply(true, Settings, null, [instruction], [])]);
        Assert.Null(state.Waiting);
        Assert.Equal(instruction.Id, Assert.Single(state.PendingAcks()));

        using var cancellation = new CancellationTokenSource();
        state.WaitingCancellation = cancellation;
        state.Waiting = instruction with { Id = "withdrawn" };
        sync.Invoke(vm, [state, new PurchaseSyncReply(true, Settings, null, [], [])]);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Null(state.Waiting);
        Assert.False(state.IsHandled("withdrawn"));
    }

    [Theory]
    [InlineData("execution_occupied")]
    [InlineData("facade_init_failed")]
    [InlineData("state_unavailable")]
    [InlineData("result_unknown")]
    [InlineData("fault")]
    public async Task DirectCompletionKeepsOriginalUntilAcceptedOrStopped(string code)
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var intent = (OnlineIntentLifecycle)typeof(MainViewModel).GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        intent.RestoreArtifactsPurchaseIntent(42);
        var instruction = new PurchaseInstruction("finish", "CompletionAction", "batch:2");
        var policy = new TaskConflictPolicySettings { Policy = TaskConflictPolicy.RunSpecified,
            SpecifiedTaskType = "onedragon", SpecifiedTaskName = "收尾" };
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            OnlineGeneration = 42, LastGeneration = 42, StopVersion = 7, Completion = instruction, Policy = policy
        };
        typeof(MainViewModel).GetField("_purchaseState", flags)!.SetValue(vm, state);
        typeof(MainViewModel).GetField("_commandExecutor", flags)!.SetValue(vm, new CommandExecutor(null!, "unused"));
        var apply = typeof(MainViewModel).GetMethod("ApplyPurchaseCompletionAsync", flags)!;
        await using var client = new SignalRClient();
        Task Poll() => (Task)apply.Invoke(vm, [client, state])!;
        var attempt = state.CompletionLaunch = code == "fault"
            ? Task.FromException<PurchaseLaunchResult>(new IOException("回执中断"))
            : Task.FromResult(MainViewModel.ClassifyPurchaseLaunch(new() { ErrorCode = code }));
        await Poll();
        Assert.Equal(42, intent.ArmedOnlineGeneration);
        Assert.Equal(7, state.StopVersion);
        Assert.Same(instruction, state.Completion);
        Assert.Same(policy, state.Policy);
        Assert.Empty(state.PendingAcks());
        if (code is "result_unknown" or "fault")
        {
            Assert.Same(attempt, state.CompletionLaunch); // 仅查询，不再次发起启动。
            if (attempt.IsFaulted) _ = attempt.Exception;
            typeof(MainViewModel).GetMethod("RevokePurchaseState", flags)!.Invoke(vm, [state]);
            await Poll();
            Assert.True(state.Revoked);
            Assert.Null(state.CompletionLaunch);
            Assert.Null(state.CompletedBatchId);
            return;
        }
        Assert.Null(state.CompletionLaunch);
        state.CompletionLaunch = Task.FromResult(PurchaseLaunchResult.Accepted);
        await Poll();
        await Poll();
        Assert.Null(intent.ArmedOnlineGeneration);
        Assert.Null(state.Completion);
        Assert.Null(state.StopVersion);
        Assert.Equal("batch", state.CompletedBatchId);
        Assert.Equal(instruction.Id, Assert.Single(state.PendingAcks()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, "replacement")]
    [InlineData(true, "replacement")]
    [InlineData(false, "lateUnknown")]
    [InlineData(true, "lateUnknown")]
    [InlineData(true, "workflow")]
    [InlineData(true, "workflow_init")]
    public async Task DirectCompletionUsesIdleAdmissionAndHonorsStopWhileWaiting(bool stop, string scenario = "occupied")
    {
        var (vm, config) = Fixture();
        config.BgiPath = Environment.ProcessPath!;
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        var root = Path.Combine(AssistantDataDirectory.Root, config.ClientInstanceId);
        await using var pipe = new ServiceTests.TaskCenter.BgiInstancePipeDouble { StateContinuationForTest = true, QueueStatus = "not_found" };
        var previous = BgiExternalClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
        using var ext = new BgiExternalClient();
        var facts = new TaskCenterAdmissionSeams { Occupied = scenario != "lateUnknown", Barriers = new() };
        if (scenario == "lateUnknown")
            facts.Barriers.AfterRoundSnapshot = () => { facts.FactsUnknown = true; return Task.CompletedTask; };
        var host = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
            () => ext, log: null, runnerFactory: null, readinessOverride: () => (true, null), localExecutionCapability: () => true,
            admissionWired: true, admissionSeams: facts);
        try
        {
            pipe.Start();
            Assert.Equal(BgiExternalLinkState.Ready, await ext.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            await ext.SubscribeAsync([]);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(MainViewModel);
            type.GetField("_externalClient", flags)!.SetValue(vm, ext);
            type.GetField("_taskCenterHost", flags)!.SetValue(vm, host);
            type.GetField("_commandExecutor", flags)!.SetValue(vm, new CommandExecutor(null!, config.BgiPath, () => ext));
            var intent = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(vm)!;
            intent.RestoreArtifactsPurchaseIntent(42);
            var state = new ArtifactsPurchaseLocalState
            {
                Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
                OnlineGeneration = 42, LastGeneration = 42, StopVersion = 0, Epoch = ext.ServerEpoch,
                Completion = new("finish", "CompletionAction", "batch:2"),
                Policy = new() { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "onedragon", SpecifiedTaskName = "收尾" }
            };
            if (scenario.StartsWith("workflow", StringComparison.Ordinal))
            {
                var plan = new WorkflowDocument { Name = "团购收尾计划", Activation = new() { Status = "active" },
                    Nodes = [new() { NodeId = "after", Kind = "resource.oneDragonConfig", Ref = new() { Config = "收尾", Revision = "a" } }] };
                var revision = host.SaveFlow(plan, null);
                state.Policy.SpecifiedTaskType = "workflow";
                state.Policy.SpecifiedTaskName = plan.Name;
                state.Policy.SpecifiedWorkflowId = plan.WorkflowId!;
                state.Policy.SpecifiedStartMode = "beginning";
                state.Policy.SpecifiedConfigRevision = revision;
                Assert.Null(CompletionTargetCatalogService.ValidateShape(state.Policy));
                if (scenario == "workflow_init")
                {
                    facts.Occupied = false;
                    Directory.CreateDirectory(Path.Combine(root, "arbitration"));
                    File.WriteAllText(Path.Combine(root, "arbitration", "arbitration-lease.json"), "{invalid");
                }
            }
            type.GetField("_purchaseState", flags)!.SetValue(vm, state);
            var apply = type.GetMethod("ApplyPurchaseCompletionAsync", flags)!;
            await using var client = new SignalRClient();
            Task Poll() => (Task)apply.Invoke(vm, [client, state])!;
            await Poll();
            Assert.Equal(PurchaseLaunchResult.Retry, await state.CompletionLaunch!.WaitAsync(TimeSpan.FromSeconds(8)));
            await Poll();
            Assert.Empty(state.PendingAcks());
            Assert.Equal(0, pipe.CountOf("ext.task.start"));
            facts.Barriers.AfterRoundSnapshot = null;
            facts.FactsUnknown = facts.Occupied = false;
            if (scenario == "replacement")
            {
                // 当前进程复用旧 PID，但启动时间不同，能确认旧进程已经退出。
                state.Epoch = new() { ProcessId = ext.ServerEpoch!.ProcessId, StartTicksUtc = ext.ServerEpoch.StartTicksUtc - 1 };
            }
            var job = Guid.NewGuid().ToString("N");
            pipe.BodyForTest = (op, _) => op switch
            {
                "ext.execution.manualStopFence" when stop => (true, null, null, new { bgiEpoch = new
                    { processId = ext.ServerEpoch!.ProcessId, startTicksUtc = ext.ServerEpoch.StartTicksUtc }, stopVersion = 1L,
                    monotonicFrequency = System.Diagnostics.Stopwatch.Frequency, lastManualStopTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() }),
                "ext.task.start" => (true, null, null, new { status = "queued", taskHandle = job, queuePosition = 1 }),
                _ => null
            };
            await Poll();
            if (stop) Assert.True(state.Revoked);
            else
            {
                Assert.NotNull(state.CompletionLaunch);
                Assert.Equal(PurchaseLaunchResult.Accepted, await state.CompletionLaunch.WaitAsync(TimeSpan.FromSeconds(8)));
                await pipe.PushEventAsync("task.completed", job);
                await Poll();
                Assert.Equal("finish", Assert.Single(state.PendingAcks()));
            }
            await Poll();
            Assert.Equal(stop ? 0 : 1, pipe.CountOf("ext.task.start"));
        }
        finally
        {
            BgiExternalClient.PipeNameOverrideForTest = previous;
            await host.ShutdownAsync();
        }
    }

    [Fact]
    public void PurchaseRoomReservationCanRetryWhenInitialSaveFailedBeforeSwitch()
    {
        var (vm, config) = Fixture();
        config.ServerUrl = "https://purchase-reservation.example.test";
        config.RoomProfiles.Add(new AssistantRoomProfile { Id = "home", RoomCode = "ROOM-B" });
        var key = new RoomOrchestrationRoomKey(config.ActiveRoomProfileId, config.ServerUrl, config.EffectiveRoomCode, config.PlayerUid);
        var policy = new TaskConflictPolicySettings { Policy = TaskConflictPolicy.Stop,
            RoomSwitch = Assert.Single(RoomSwitchCompletion.Choices(config, config.ActiveRoomProfileId)) };
        var type = typeof(MainViewModel);
        var id = "room-orch-purchase-" + Guid.NewGuid().ToString("N");
        var recordType = type.GetNestedType("RoomOrchestrationExecutionRecord", BindingFlags.NonPublic)!;
        var record = Activator.CreateInstance(recordType, key, "batch:2", 1, id, policy,
            new BgiEpoch { ProcessId = 9, StartTicksUtc = 900 }, 0L, 1L, 1L, "source", "old")!;
        recordType.GetProperty("IsArtifactsPurchase")!.SetValue(record, true);
        var reserve = type.GetMethod("ReserveRoomOrchestrationCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var owner = new CommandExecutor(null!, "unused");
        var path = (string)type.GetField("RoomOrchestrationExecutionPath", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        Assert.StartsWith(AssistantDataDirectory.Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(reserve.Invoke(vm, [config, owner, record]));
        var read = type.GetMethod("ReadRoomOrchestrationExecution", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(read.Invoke(vm, [id]));
        Assert.NotNull(reserve.Invoke(vm, [config, owner, record]));
        Assert.Null(reserve.Invoke(vm, [config, owner, record]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void RestartPreservesOnlyACommittedPurchaseCutoverForItsUnsentSuccessor(bool targetProfileSaved, bool directOnline)
    {
        var (vm, config) = Fixture();
        config.ServerUrl = "https://purchase-cutover.example.test";
        config.RoomProfiles.Add(new AssistantRoomProfile { Id = "home", RoomCode = "ROOM-B" });
        var target = Assert.Single(RoomSwitchCompletion.Choices(config, config.ActiveRoomProfileId)) with
        { RunAfterSwitch = !directOnline, DirectOnline = directOnline };
        var policy = new TaskConflictPolicySettings
        {
            Policy = TaskConflictPolicy.Stop, RoomSwitch = target, SpecifiedTaskType = "onedragon",
            SpecifiedTaskName = "锄地后续", SpecifiedStartMode = "beginning", SpecifiedConfigRevision = "r1",
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var source = new RoomOrchestrationRoomKey(config.ActiveRoomProfileId, config.ServerUrl, config.EffectiveRoomCode, config.PlayerUid);
        var id = "room-orch-purchase-" + Guid.NewGuid().ToString("N");
        var recordType = type.GetNestedType("RoomOrchestrationExecutionRecord", BindingFlags.NonPublic)!;
        var record = Activator.CreateInstance(recordType, source, "batch:2", 1, id, policy,
            new BgiEpoch { ProcessId = 9, StartTicksUtc = 900 }, 0L, 1L, 1L, "source", "old")!;
        recordType.GetProperty("IsArtifactsPurchase")!.SetValue(record, true);
        var intent = type.GetMethod("ReserveRoomOrchestrationCompletion", flags)!
            .Invoke(vm, [config, new CommandExecutor(null!, "unused"), record]);
        Assert.NotNull(intent);
        type.GetMethod("PrepareRoomOrchestrationCutover", flags)!.Invoke(vm, [intent, "target-connection"]);
        if (targetProfileSaved) config.ActiveRoomProfileId = target.TargetProfileId;
        var restarted = new MainViewModel { RoomCode = targetProfileSaved ? target.TargetRoomCode : source.RoomCode };
        type.GetField("_config", flags)!.SetValue(restarted, config);
        type.GetMethod("LoadRoomOrchestrationExecution", flags)!.Invoke(restarted, []);
        var loaded = type.GetMethod("ReadRoomOrchestrationExecution", flags)!.Invoke(restarted, [id]);
        Assert.NotNull(loaded);
        Assert.Equal(targetProfileSaved ? "switched" : "unknown", recordType.GetProperty("SwitchState")!.GetValue(loaded));
        Assert.Equal(targetProfileSaved ? "pending" : "unknown", recordType.GetProperty("PostState")!.GetValue(loaded));
        Assert.Equal(false, recordType.GetProperty("SubmitAttempted")!.GetValue(loaded));
        if (targetProfileSaved && directOnline)
        {
            var canResume = type.GetMethod("CanResumeUnsentPurchasePost", BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.Equal(true, canResume.Invoke(null, [loaded]));
            recordType.GetProperty("OnlineGeneration")!.SetValue(loaded, 17);
            Assert.Equal(false, canResume.Invoke(null, [loaded]));
        }
    }

    [Theory]
    [InlineData("waiting", true, true)]
    [InlineData("switching", true, false)]
    [InlineData("waiting", false, false)]
    public void RestartOnlyRecoversPurchaseSwitchKnownNotToHaveLeftTheOriginalRoom(string stage, bool sourceMatches, bool recover)
    {
        var (vm, config) = Fixture();
        config.ServerUrl = "https://purchase-source-recovery.example.test";
        config.RoomProfiles.Add(new AssistantRoomProfile { Id = "home", RoomCode = "ROOM-B" });
        vm.RoomCode = config.EffectiveRoomCode;
        var policy = new TaskConflictPolicySettings
        {
            Policy = TaskConflictPolicy.Stop,
            RoomSwitch = Assert.Single(RoomSwitchCompletion.Choices(config, config.ActiveRoomProfileId)) with { RunAfterSwitch = true },
            SpecifiedTaskType = "onedragon", SpecifiedTaskName = "后续一条龙", SpecifiedStartMode = "beginning", SpecifiedConfigRevision = "r1",
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var recordType = type.GetNestedType("RoomOrchestrationExecutionRecord", BindingFlags.NonPublic)!;
        var source = new RoomOrchestrationRoomKey(config.ActiveRoomProfileId, config.ServerUrl, vm.RoomCode, config.PlayerUid);
        var id = "room-orch-purchase-" + Guid.NewGuid().ToString("N");
        var record = Activator.CreateInstance(recordType, source, "batch:2", 1, id, policy,
            new BgiEpoch { ProcessId = 9, StartTicksUtc = 900 }, 0L, 1L, DateTime.UtcNow.Ticks, "old-context", "old-connection")!;
        recordType.GetProperty("IsArtifactsPurchase")!.SetValue(record, true);
        recordType.GetProperty("SwitchState")!.SetValue(record, stage);
        Assert.NotNull(type.GetMethod("ReserveRoomOrchestrationCompletion", flags)!.Invoke(vm, [config, new CommandExecutor(null!, "unused"), record]));
        MainViewModel Restart()
        {
            var next = new MainViewModel { RoomCode = sourceMatches ? source.RoomCode : "OTHER" };
            type.GetField("_config", flags)!.SetValue(next, config);
            type.GetMethod("LoadRoomOrchestrationExecution", flags)!.Invoke(next, []);
            return next;
        }
        var restarted = Restart();
        var read = type.GetMethod("ReadRoomOrchestrationExecution", flags)!;
        var loaded = read.Invoke(restarted, [id]);
        Assert.NotNull(loaded);
        Assert.Equal(recover ? "waiting" : "unknown", recordType.GetProperty("SwitchState")!.GetValue(loaded));
        var canResume = type.GetMethod("CanResumeUnstartedPurchaseSwitch", flags)!;
        Assert.Equal(recover, canResume.Invoke(restarted, [loaded]));
        var canRetry = type.GetMethod("CanRetryUnstartedPurchaseSwitch", flags)!;
        var notLeft = new FlowRoomSwitchResult(false, false, "原房已重连，未请求离房");
        Assert.Equal(recover, canRetry.Invoke(restarted, [loaded, notLeft, "new-connection"]));
        Assert.Equal(false, canRetry.Invoke(restarted, [loaded, notLeft, "old-connection"]));
        Assert.Equal(recover, canRetry.Invoke(restarted, [loaded, notLeft with { RetryableSourceUnavailable = true }, "old-connection"]));
        Assert.Equal(false, canRetry.Invoke(restarted, [loaded, notLeft with { Unknown = true, RetryableSourceUnavailable = true }, "new-connection"]));
        if (!recover) return;
        // A manual command arriving before the recovery callback must publish and persist its cancellation.
        var store = (RoomOrchestrationStateStore)type.GetField("_roomOrchestrationState", flags)!.GetValue(restarted)!;
        Assert.Equal("waiting", store.GetTransition(source)?.SwitchState);
        type.GetMethod("NoteRoomOrchestrationNewIntent", flags)!.Invoke(restarted, ["人工新启动"]);
        Assert.Equal("cancelled", store.GetTransition(source)?.SwitchState);
        restarted = Restart();
        loaded = read.Invoke(restarted, [id]);
        Assert.Equal("cancelled", recordType.GetProperty("SwitchState")!.GetValue(loaded));
        Assert.Equal(false, canResume.Invoke(restarted, [loaded]));
    }

    [Fact]
    public void ReconnectRequiresOriginalBatchOrItsPendingCompletionAndWaitsForUnknownRoom()
    {
        var reply = new PurchaseSyncReply(true, Settings, new("batch", "main-a", false, []), [], []);
        Assert.True(MainViewModel.MatchPurchaseRegistration("batch", reply, false));
        Assert.Null(MainViewModel.MatchPurchaseRegistration("batch", null, false));
        Assert.Null(MainViewModel.MatchPurchaseRegistration("batch", reply with { View = null }, false));
        Assert.False(MainViewModel.MatchPurchaseRegistration("other", reply, false));
        Assert.True(MainViewModel.MatchPurchaseRegistration("other", reply, true));
        reply = reply with { Instructions = [new("finish", "CompletionAction", "other:2")] };
        Assert.True(MainViewModel.MatchPurchaseRegistration("other", reply, false));
        Assert.False(MainViewModel.MatchPurchaseRegistration("unrelated", reply, false));
        Assert.False(MainViewModel.MatchPurchaseRegistration("batch", reply with { IsPurchaseRoom = false, RoomPurposeConfirmed = true }, false));
    }

    [Theory]
    [InlineData("refresh", true)]
    [InlineData("ordinary", false)]
    [InlineData("changedMember", false)]
    [InlineData("unconfirmed", false)]
    [InlineData("unconfirmedRestart", false)]
    [InlineData("stop", false)]
    public async Task ConfirmedPurchaseKeepsRegistrationDuringConnectionReplacement(string scenario, bool keep)
    {
        var (vm, config) = Fixture();
        config.ServerUrl = "https://purchase-refresh.example.test";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var id = "room-orch-" + Guid.NewGuid().ToString("N");
        var intent = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        var context = (string)type.GetMethod("CurrentControlContext", flags)!.Invoke(vm, [])!;
        var generation = intent.RaiseLocalIntent("command", id, context);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!, IsPurchaseRoom = scenario != "ordinary",
            OnlineGeneration = generation, LastGeneration = generation, Waiting = new("waiting", "WaitingTask", "")
        };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        var policy = new TaskConflictPolicySettings { RoomSwitch = new("source", config.ServerUrl, "ROOM-B",
            config.ActiveRoomProfileId, config.ServerUrl, vm.RoomCode, DirectOnline: true) };
        var recordType = type.GetNestedType("RoomOrchestrationExecutionRecord", BindingFlags.NonPublic)!;
        var source = new RoomOrchestrationRoomKey("source", config.ServerUrl, "ROOM-B", config.PlayerUid);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var epoch = new BgiEpoch { ProcessId = process.Id, StartTicksUtc = process.StartTime.ToUniversalTime().Ticks };
        var record = Activator.CreateInstance(recordType, source, "hoeing", 1, id, policy, epoch, 0L, 1L, 1L, "source", "old")!;
        recordType.GetProperty("SwitchState")!.SetValue(record, "switched");
        recordType.GetProperty("TargetIdentity")!.SetValue(record, "previous-connection");
        recordType.GetProperty("OnlineGeneration")!.SetValue(record, generation);
        recordType.GetProperty("OnlineConfirmed")!.SetValue(record, !scenario.StartsWith("unconfirmed", StringComparison.Ordinal));
        ((System.Collections.IDictionary)type.GetField("_roomOrchestrationExecutions", flags)!.GetValue(vm)!).Add(id, record);
        if (scenario == "unconfirmedRestart")
        {
            Assert.True(state.Save());
            var reopened = new MainViewModel();
            type.GetField("_config", flags)!.SetValue(reopened, config);
            reopened.RoomCode = vm.RoomCode;
            ((System.Collections.IDictionary)type.GetField("_roomOrchestrationExecutions", flags)!.GetValue(reopened)!).Add(id, record);
            var waiting = (ArtifactsPurchaseLocalState)type.GetMethod("GetPurchaseState", flags)!.Invoke(reopened, [true])!;
            var restored = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(reopened)!;
            Assert.False(restored.TryGetReReportGen(out _));
            Assert.Null(restored.ArmedOnlineGeneration);
            Assert.False(waiting.Revoked); // 未确认也不等于用户撤回。
            Assert.Empty(waiting.PendingAcks());
            return;
        }
        if (scenario == "changedMember") config.PlayerUid = "main-a";
        if (scenario == "stop") type.GetField("_ordinaryStopInProgress", flags)!.SetValue(vm, 1);
        var verify = type.GetMethod("VerifyRoomOrchestrationOnlineReportAsync", flags)!;
        Assert.False(await (Task<bool>)verify.Invoke(vm, [generation, id, CancellationToken.None])!);
        Assert.Equal(keep ? generation : (int?)null, intent.ArmedOnlineGeneration);
        Assert.Empty(state.PendingAcks());
        if (keep) Assert.Equal(id, intent.CurrentOrchestrationOrigin?.IntentId);
    }

    [Fact]
    public void NewManualOnlineCanRearmARevokedMainAndDoesNotRepeatTheSameInstruction()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var intent = new OnlineIntentLifecycle(_ => { });
        intent.RestoreArtifactsPurchaseIntent(20);
        intent.RevokeArmedIntent(20, "旧轮已撤回");
        var state = new ArtifactsPurchaseLocalState { LastGeneration = 20, OnlineGeneration = 0, Revoked = true, BulkRoute = "B", BulkRouteChecked = true };
        state.Lifetime.Cancel();
        var instruction = new PurchaseInstruction("manual-1", "ManualOnline", "");
        var generation = state.AcceptManualOnline(instruction, intent);
        Assert.True(generation > 20);
        Assert.Equal(generation, intent.ArmedOnlineGeneration);
        Assert.Equal(generation, state.OnlineGeneration);
        Assert.False(state.Revoked);
        Assert.False(state.Lifetime.IsCancellationRequested);
        Assert.False(state.BulkRouteChecked);
        Assert.Null(state.BulkRoute);
        Assert.Contains(instruction.Id, state.PendingAcks());
        Assert.Equal(0, state.AcceptManualOnline(instruction, intent));
        // 尚未执行时再次指定，由服务端改队列选项；本端沿已武装上线意图，不新起代次。
        Assert.Equal(generation, state.AcceptManualOnline(instruction with { Id = "manual-update" }, intent));
        var oldCompletion = new PurchaseInstruction("complete-old", "CompletionAction", "old", RunCompletionAction: false);
        state.Completion = oldCompletion;
        Assert.Equal(0, state.AcceptManualOnline(instruction with { Id = "manual-next" }, intent));
        Assert.False(state.IsHandled("manual-next"));
        state.Completion = null;
        intent.RevokeArmedIntent(generation, "旧轮已结束");
        Assert.True(state.AcceptManualOnline(instruction with { Id = "manual-next" }, intent) > generation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public void ResetMainStaysIdleAndOnlyFreshBgiEdgeCanReplaceCollidingDirectGeneration(bool leaveRoom, bool restart = false)
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ServerUrl = "https://purchase-main-reset.example.test";
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        Publish(vm, new(true, Settings, new("batch", "main-a", false, [new(config.PlayerUid, "main", "idle")]), [], []));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var intent = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        intent.RestoreArtifactsPurchaseIntent(37);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            OnlineGeneration = 37, LastGeneration = 37, IsPurchaseRoom = true
        };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        var cancel = type.GetMethod("CancelArtifactsPurchaseIntent", flags)!;
        var reset = cancel.Invoke(vm, [false]);
        intent.OnResetCleared();
        cancel.Invoke(vm, [true]);
        intent.OnResetCleared();
        intent.SealBaselineAfterManualClear(36);
        type.GetMethod("QueuePurchaseHolderOnlineAfterReset", flags)!.Invoke(vm, [reset]);
        Assert.True(state.Revoked);
        Assert.Null(intent.ArmedOnlineGeneration);
        Assert.False(intent.TryGetReReportGen(out _));
        if (restart)
        {
            var resumed = new MainViewModel();
            type.GetField("_config", flags)!.SetValue(resumed, config);
            resumed.RoomCode = vm.RoomCode;
            state = (ArtifactsPurchaseLocalState)type.GetMethod("GetPurchaseState", flags)!.Invoke(resumed, [true])!;
            Assert.True(state.Revoked);
            intent = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(resumed)!;
            Assert.Null(intent.ArmedOnlineGeneration);
        }
        Assert.Equal(OnlineEdgeResult.NoEdge, intent.ApplyEdge(36, DateTime.UtcNow, out _));
        if (leaveRoom) intent.ChangeAssistantRoom();
        Assert.Equal(OnlineEdgeResult.Accepted, intent.ApplyEdge(37, DateTime.UtcNow, out var fresh));
        if (leaveRoom) Assert.Equal(37, fresh);
        else Assert.True(fresh > 37);
        Assert.Equal(fresh, intent.ArmedOnlineGeneration);
        Assert.Equal(OnlineEdgeResult.NoEdge, intent.ApplyEdge(37, DateTime.UtcNow, out _));
        Assert.Equal(fresh, intent.ArmedOnlineGeneration);
    }

    [Theory]
    [InlineData("holder-1", false, false, true)]
    [InlineData("main-b", false, false, false)]
    [InlineData("holder-1", true, false, false)]
    [InlineData("holder-1", false, true, false)]
    public void ResetRearmsOnlyHoldersWithoutALaterWithdrawal(string uid, bool clearDuringReset, bool clearAfterReset, bool shouldRearm)
    {
        var (vm, config) = Fixture();
        config.PlayerUid = uid;
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ServerUrl = "https://purchase-reset.example.test";
        config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
        config.OnlineHoeingGroupNames = ["团购配置组"];
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!;
        var intent = (OnlineIntentLifecycle)typeof(MainViewModel).GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        var originalGeneration = intent.RaiseLocalIntent("command", null, null, onlyIfIdle: true);
        var state = new ArtifactsPurchaseLocalState { Identity = identity, OnlineGeneration = originalGeneration, LastGeneration = originalGeneration };
        typeof(MainViewModel).GetField("_purchaseState", flags)!.SetValue(vm, state);
        var cancel = typeof(MainViewModel).GetMethod("CancelArtifactsPurchaseIntent", flags)!;
        var reset = cancel.Invoke(vm, [false]);
        var rearm = typeof(MainViewModel).GetMethod("TryAutoOnlinePurchaseHolder", flags)!;
        var reply = new PurchaseSyncReply(true, Settings, null, [], []);
        int Poll() => (int)rearm.Invoke(vm, [state, reply])!;
        Assert.Equal(0, Poll()); // 尚未确认复位成功。

        if (clearDuringReset) cancel.Invoke(vm, [false]);
        cancel.Invoke(vm, [true]); // 重置流程最后再次清除旧上线状态。
        typeof(MainViewModel).GetMethod("QueuePurchaseHolderOnlineAfterReset", flags)!.Invoke(vm, [reset]);
        if (clearAfterReset) cancel.Invoke(vm, [false]);
        state.Ticket = "old-takeover";
        Assert.Equal(0, Poll());
        state.Ticket = null;

        var generation = Poll();
        if (shouldRearm)
        {
            Assert.True(generation > originalGeneration);
            Assert.Equal(generation, intent.ArmedOnlineGeneration);
            Assert.False(state.Revoked);
        }
        else
        {
            Assert.Equal(0, generation);
            Assert.Null(intent.ArmedOnlineGeneration);
            Assert.True(state.Revoked);
        }
        Assert.Equal(0, Poll());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CompletedHolderRearmsOnceAfterSettlementButNotManualOffline(bool automatic, bool sameBatch)
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ServerUrl = "https://purchase-completion.example.test";
        config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
        config.OnlineHoeingGroupNames = ["团购配置组"];
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!;
        var state = new ArtifactsPurchaseLocalState { Identity = identity, OnlineGeneration = 0, CompletedBatchId = "first" };
        typeof(MainViewModel).GetField("_purchaseState", flags)!.SetValue(vm, state);
        Assert.Equal(automatic, vm.PurchaseAlreadySettledForHolder(automatic));
        if (!automatic) typeof(MainViewModel).GetMethod("CancelArtifactsPurchaseIntent", flags)!.Invoke(vm, [false]);
        var rearm = typeof(MainViewModel).GetMethod("TryAutoOnlinePurchaseHolder", flags)!;
        var view = new PurchaseRoomView("first", null, false, [new("holder-1", "holder", "offline")]);
        int Poll(PurchaseSyncReply reply) => (int)rearm.Invoke(vm, [state, reply])!;
        var current = new PurchaseSyncReply(true, Settings, view, [], []);
        Assert.Equal(0, Poll(current));
        var next = current with { View = view with { BatchId = sameBatch ? "first" : "second", Ended = sameBatch } };
        Assert.Equal(0, Poll(next with { Persisted = false }));
        Assert.Equal(0, Poll(next with { Instructions = [new("finish", "CompletionAction", "first")] }));
        state.CompletionWorkflow = "post";
        Assert.Equal(0, Poll(next));
        state.CompletionWorkflow = null;
        state.Ticket = "old";
        Assert.Equal(0, Poll(next));
        state.Ticket = null;
        Assert.Equal(automatic, Poll(next) > 0);
        Assert.Equal(0, Poll(next));
        Assert.Equal(automatic, state.RegistrationPending);
        Assert.Equal(automatic, state.AutomaticHolderGeneration > 0);
    }

    [Fact]
    public void PurchaseRenewalChangesOnlyTheCollidingRegistrationAndKeepsTheOriginalStopOrder()
    {
        var intent = new OnlineIntentLifecycle(_ => { });
        const long original = 123456;
        intent.RestoreArtifactsPurchaseIntent(45, monotonicTimestamp: original);
        var state = new ArtifactsPurchaseLocalState { OnlineGeneration = 45, LastGeneration = 45, RegistrationPending = true };
        var request = new PurchaseInstruction("new-request", "ManualOnline", "");
        Assert.Equal(45, state.AcceptManualOnline(request, intent));
        var source = state.OnlineIntentTimestamp;
        var next = state.RenewRegistration(intent, 45, new(false, 45));
        Assert.True(next > 45);
        Assert.Equal(next, intent.ArmedOnlineGeneration);
        Assert.Equal(original, intent.ReadArmedIntentTimestamp(next));
        Assert.Equal(source, state.OnlineIntentTimestamp);
        Assert.Equal("new-request", Assert.Single(state.LiveManualOnlineAcks(next)));
        Assert.Empty(state.LiveManualOnlineAcks(45));
        Assert.Equal(0, state.RenewRegistration(intent, 45, new(false, 45)));
        Assert.Equal(0, state.RenewRegistration(intent, next, new(true, next)));
        Assert.False(intent.RevokeArmedIntent(45, "迟到的旧撤回"));
        Assert.True(intent.RevokeArmedIntent(next, "人工停止"));
        Assert.Equal(0, state.RenewRegistration(intent, next, new(false, next)));
        Assert.Null(intent.ArmedOnlineGeneration);
    }

    [Fact]
    public async Task MissingHolderUsesOriginalIntentAndIgnoresOnlyHistoricalWithdrawal()
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ServerUrl = "https://purchase-standby.example.test";
        config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
        config.OnlineHoeingGroupNames = ["团购配置组"];
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var intents = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        var generation = intents.RaiseLocalIntent("command");
        intents.NoteReportDelivered(generation);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            OnlineGeneration = generation, LastGeneration = generation, HolderResetOnlineGeneration = generation,
            OnlineIntentTimestamp = intents.ReadArmedIntentTimestamp(generation), IsPurchaseRoom = true
        };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        var reconcile = type.GetMethod("ReconcilePurchaseStandbyAsync", flags)!;
        Task<int> Poll(PurchaseSyncReply reply) => (Task<int>)reconcile.Invoke(vm, [state, reply, generation, 0])!;
        var holder = new PurchaseMemberView(config.PlayerUid, "holder", "offline", Registered: false);
        var old = new PurchaseSyncReply(true, Settings, new("old", null, true, [holder with { Reason = "manual_stop" }]), [], [],
            Registration: new(true), RecoveryVersion: 1);
        Assert.Equal(0, await Poll(old));
        Assert.False(state.Revoked);
        var missing = old with { View = new("new", null, false, [holder, new("main-a", "main", "Waiting", Registered: true)]),
            Registration = new(false) };
        Assert.Equal(0, await Poll(missing with { View = missing.View! with { CurrentRoundId = "old:1" } }));
        Assert.Equal(0, await Poll(missing with { Instructions = [new("reset", "ResetLocal", "")] }));
        Assert.Equal(0, await Poll(missing with { View = missing.View! with { Members = [holder] } }));
        state.Ticket = "old-ticket";
        Assert.Equal(0, await Poll(missing));
        Assert.Null(state.HolderRecoveryBatchId); // 原进程未知不能清理。
        type.GetField("_commandExecutor", flags)!.SetValue(vm, new CommandExecutor(null!, "unused"));
        state.Epoch = new() { ProcessId = int.MaxValue, StartTicksUtc = 1 };
        Assert.Equal(generation, await Poll(missing));
        Assert.Null(state.Ticket);
        Assert.Equal("new", ArtifactsPurchaseLocalState.Load(state.Identity).HolderRecoveryBatchId);
        state.Ticket = "second-ticket";
        Assert.Equal(0, await Poll(missing));
        Assert.Equal("second-ticket", state.Ticket); // 同一批没有第二次复位授权。
        state.Ticket = null;
        Assert.Equal(0, await Poll(missing));
        Assert.True(state.RegistrationPending);
        Assert.Equal(generation, intents.ArmedOnlineGeneration);
        Assert.Equal(0, await Poll(old with { Registration = new(false, BlockedReason: "已人工下线，等待新的明确上线") }));
        Assert.True(state.Revoked);
        Assert.Equal(0, await Poll(missing));
        Assert.Null(intents.ArmedOnlineGeneration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmedHolderRenewsOnlyItsRegistrationAndAnOriginalStopStillWins(bool newerIntent)
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ServerUrl = "https://purchase-registration-recovery.example.test";
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!;
        var intents = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        var generation = intents.RaiseLocalIntent("command");
        var stamp = intents.ReadArmedIntentTimestamp(generation);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = identity, OnlineGeneration = generation, LastGeneration = generation,
            AutomaticHolderGeneration = generation, OnlineIntentTimestamp = stamp,
            LastWaitingActionId = "original-wait", LastWaitingActionGeneration = generation,
            RegistrationPending = false, IsPurchaseRoom = true
        };
        intents.NoteReportDelivered(generation);
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        var member = new PurchaseMemberView(config.PlayerUid, "holder", "waiting", Registered: true);
        var conflict = new PurchaseSyncReply(true, Settings, new("batch", null, false, [member]), [], [],
            Registration: new(false, generation + 10, "上线编号与本执行端的历史登记冲突，等待重新登记"), RecoveryVersion: 1);
        var reconcile = type.GetMethod("ReconcilePurchaseRegistration", flags)!;
        int Poll(PurchaseSyncReply reply, int gen) => (int)reconcile.Invoke(vm, [state, reply, gen, 0])!;
        Assert.Equal(0, Poll(conflict with { Registration = new(false, generation, "等待执行端确认重置") }, generation));
        var next = Poll(conflict, generation);
        Assert.True(next > generation);
        Assert.True(state.RegistrationPending);
        Assert.Equal(stamp, state.OnlineIntentTimestamp);
        Assert.Equal(stamp, intents.ReadArmedIntentTimestamp(next));
        Assert.Equal(next, state.AutomaticHolderGeneration);
        Assert.Equal(next, state.LastWaitingActionGeneration);
        Assert.Equal(generation, state.UnconfirmedRegistrationFallback);
        Assert.False(state.MatchesReplacedRegistration(generation + 10)); // 历史编号下限不等于当前授权。
        Assert.Equal(0, Poll(conflict, generation));
        // 原换号期间的停止不因代次增加而失效，但不能撤销刚发起、尚未同步至本地记录的新上线。
        var latest = newerIntent ? intents.RaiseLocalIntent("command") : next;
        var version = 0;
        vm.ApplyPurchaseStopInstructions(state, [new("stop-original", "StopPurchase", "", OnlineGeneration: generation)], ref version);
        if (newerIntent)
        {
            Assert.False(state.Revoked);
            Assert.Equal(latest, intents.ArmedOnlineGeneration);
            return;
        }
        Assert.True(state.Revoked);
        Assert.Equal(0, state.OnlineGeneration);
        Assert.Contains("original-wait", state.PendingActionStops());
        Assert.Equal(0, Poll(conflict, next));
    }

    [Fact]
    public void PurchaseRegistrationWaitsForOnlineReceiptAfterReset()
    {
        var (vm, config) = Fixture();
        config.ServerUrl = "https://purchase-reset.example.test";
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!;
        var intents = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        var generation = intents.RaiseLocalIntent("command");
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = identity,
            OnlineGeneration = generation,
            LastGeneration = generation,
            RegistrationPending = true,
            IsPurchaseRoom = true
        };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        var reply = new PurchaseSyncReply(true, Settings, null, [], [], Registration: new(true), RecoveryVersion: 1);
        var reconcile = type.GetMethod("ReconcilePurchaseRegistration", flags)!;

        reconcile.Invoke(vm, [state, reply, generation, 0]);
        Assert.True(state.RegistrationPending);

        intents.NoteReportDelivered(generation);
        reconcile.Invoke(vm, [state, reply, generation, 0]);
        Assert.False(state.RegistrationPending);
    }

    [Fact]
    public void PurchaseFreshEdgeAfterSwitchIsNotAnOldRegistrationOrAnOldReplay()
    {
        var intent = new OnlineIntentLifecycle(_ => { });
        intent.RestorePurchaseBaseline(44, 45);
        intent.ChangeAssistantRoom();
        Assert.Equal(OnlineEdgeResult.NoEdge, intent.ApplyEdge(44, DateTime.UtcNow, out _, null, null, purchase: true));
        Assert.Equal(OnlineEdgeResult.Accepted, intent.ApplyEdge(45, DateTime.UtcNow, out var registration, null, null, purchase: true));
        Assert.True(registration > 45);
        Assert.Equal(45, intent.CurrentOnlineGeneration);
        Assert.True(intent.RevokeArmedIntent(registration, "已取消"));
        Assert.Equal(OnlineEdgeResult.NoEdge, intent.ApplyEdge(45, DateTime.UtcNow, out _, null, null, purchase: true));
        Assert.Null(intent.ArmedOnlineGeneration);
    }

    [Theory]
    [InlineData(null, "groupFailed")]
    [InlineData(PurchasePhase.Partial, "groupFailed")]
    [InlineData(PurchasePhase.Failed, "groupFailed")]
    [InlineData(PurchasePhase.Cancelled, "groupFailed")]
    [InlineData(PurchasePhase.Completed, "groupCompleted")]
    public void PurchaseGroupCannotSubstituteForNativeEvidence(PurchasePhase? phase, string expected)
    {
        Assert.Equal(expected, MainViewModel.VerifiedPurchaseGroupOutcome("groupCompleted", false, phase));
        Assert.Equal("groupCancelled", MainViewModel.VerifiedPurchaseGroupOutcome("groupCancelled", false, phase));
    }

    [Theory]
    [InlineData("purchase_environment_lost")]
    [InlineData("task_busy")]
    [InlineData("takeover_conflict")]
    [InlineData("preempt_timeout")]
    public void PurchaseEnvironmentRecoveryUsesANewSubmissionOnlyForConfirmedRecoverableExit(string code)
    {
        var round = new ArtifactsPurchaseLocalRound
        {
            Context = new("round:1", "main", "main", new Dictionary<string, string>()), Group = "团购",
            InstructionId = "dispatch", Epoch = new() { ProcessId = 125, StartTicksUtc = 12345 },
            Submitted = true, EverSubmitted = true, JobId = "old", ConfigStarted = true, AcknowledgedSequence = 7
        };
        var original = round.Key;
        Assert.False(round.CanRecoverEnvironment(new() { Status = "failed", ErrorCode = code }));
        Assert.False(round.CanRecoverEnvironment(new() { Status = "completed", Cancelled = true, ExecutionExitConfirmed = true }));
        Assert.False(round.CanRecoverEnvironment(new() { Status = "failed", ErrorCode = "account_mismatch", ExecutionExitConfirmed = true }));
        var lost = new BgiTaskQueueStatus { Status = "failed", ErrorCode = code, ExecutionExitConfirmed = true };
        Assert.True(round.CanRecoverEnvironment(lost));
        round.BeginEnvironmentRecovery();
        Assert.NotEqual(original, round.Key);
        Assert.StartsWith("purchase/round:1/main/dispatch/", round.Key);
        Assert.EndsWith("/12345", round.Key);
        Assert.False(round.HasProvenNeverStarted);
        Assert.False(round.Submitted);
        Assert.Null(round.JobId);
        Assert.Equal(0, round.AcknowledgedSequence);
        round.StopRequested = true;
        Assert.False(round.CanRecoverEnvironment(lost));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PurchaseSideWorkNeverWithdrawsWaitingMainAndExplicitStopStillWins(bool succeeded)
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        Publish(vm, new(true, Settings, new("batch", null, false, [new(config.PlayerUid, "main", "Waiting")]), [], []));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var intent = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        var generation = intent.RaiseLocalIntent("command");
        var state = new ArtifactsPurchaseLocalState { OnlineGeneration = generation, LastGeneration = generation,
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!, Waiting = new("wait", "WaitingTask", "") };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        var now = DateTimeOffset.UtcNow;
        Assert.Same(state, type.GetMethod("BeginPurchaseSideWork", flags)!.Invoke(vm, [now, null]));
        Assert.True(state.ManualWorkPending);
        Assert.True(state.IsHandled("wait"));
        Assert.Null(state.Waiting);
        Assert.Equal(generation, intent.ArmedOnlineGeneration);
        type.GetMethod("EndPurchaseSideWork", flags)!.Invoke(vm, [state, now,
            new CommandResult { Status = succeeded ? "success" : "failed", IsTerminal = succeeded }]);
        Assert.False(state.ManualWorkPending);
        Assert.False(state.Revoked);
        Assert.Equal(generation, intent.ArmedOnlineGeneration);
        type.GetMethod("CancelArtifactsPurchaseIntent", flags)!.Invoke(vm, [false]);
        Assert.True(state.Revoked);
        Assert.Null(intent.ArmedOnlineGeneration);
    }

    [Theory]
    [InlineData("queueCancelled", true)]
    [InlineData("running", false)]
    [InlineData("unknown", false)]
    public async Task PurchaseQueuedHandoffNeedsOriginalQueueExit(string afterCancel, bool keepWaiting)
    {
        var (vm, config) = Fixture();
        config.BgiPath = Environment.ProcessPath!;
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        Publish(vm, new(true, Settings, new("batch", config.PlayerUid, false, []), [], []));
        await using var pipe = new ServiceTests.TaskCenter.BgiInstancePipeDouble { StateContinuationForTest = true };
        var previous = BgiExternalClient.PipeNameOverrideForTest;
        try
        {
            BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
            using var ext = new BgiExternalClient();
            pipe.Start();
            Assert.Equal(BgiExternalLinkState.Ready, await ext.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            await ext.SubscribeAsync([]);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(MainViewModel);
            type.GetField("_externalClient", flags)!.SetValue(vm, ext);
            var round = new ArtifactsPurchaseLocalRound
            {
                Context = new("batch:1", config.PlayerUid, config.PlayerUid, new Dictionary<string, string>()),
                InstructionId = "dispatch", Group = "团购", Epoch = ext.ServerEpoch, Submitted = true, EverSubmitted = true
            };
            var state = new ArtifactsPurchaseLocalState { Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
                OnlineGeneration = 42, LastGeneration = 42, Round = round };
            type.GetField("_purchaseState", flags)!.SetValue(vm, state);
            var handle = Guid.NewGuid().ToString("N");
            var cancelled = false;
            pipe.BodyForTest = (op, data) =>
            {
                if (op == "ext.task.cancel" && data?.GetProperty("taskHandle").GetString() == handle)
                {
                    cancelled = true;
                    return (true, null, null, new { status = "cancel_requested" });
                }
                if (op != "ext.task.queueStatus") return null;
                return (true, null, null, new { taskHandle = handle, idempotencyKey = round.Key,
                    bgiEpoch = new { processId = round.Epoch!.ProcessId, startTicksUtc = round.Epoch.StartTicksUtc },
                    status = cancelled ? afterCancel : "pending", executionExitConfirmed = cancelled && afterCancel == "queueCancelled" });
            };
            var work = await (Task<ArtifactsPurchaseLocalState?>)type.GetMethod("BeginPurchaseSideWorkAsync", flags)!
                .Invoke(vm, [DateTimeOffset.UtcNow, null])!;
            Assert.True(cancelled);
            Assert.Equal(keepWaiting, work == state);
            Assert.Equal(keepWaiting, round.YieldBeforeStart);
            Assert.Equal(keepWaiting ? "groupNotStarted" : null, round.TerminalKind);
            Assert.Equal(42, state.OnlineGeneration);
            Assert.Equal(1, pipe.CountOf("ext.task.cancel"));
        }
        finally { BgiExternalClient.PipeNameOverrideForTest = previous; }
    }

    [Theory]
    [InlineData(-20)]
    [InlineData(20)]
    public void ManualOrderUsesServerAgeDespiteDifferentClocks(int offsetMinutes)
    {
        var sent = DateTimeOffset.UtcNow;
        var server = sent.AddMinutes(offsetMinutes);
        var state = new ArtifactsPurchaseLocalState { LastLocalStopUtc = sent.AddSeconds(-5) };
        PurchaseInstruction Offer(int age) => ArtifactsPurchaseLocalState.LocalManualTime(
            new("op", "ManualOnline", "", RequestedAtUtc: server.AddSeconds(-age)), server, sent);
        Assert.True(state.IsObsoleteManual(Offer(8)));
        Assert.False(state.IsObsoleteManual(Offer(2)));
    }

    [Fact]
    public async Task PurchasePauseIsNotANewManualTaskAndCannotToggleANewerDispatch()
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        Publish(vm, new(true, Settings, new("batch", config.PlayerUid, false, []), [], []));
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            OnlineGeneration = 8, LastGeneration = 8,
            Round = new() { Context = new("batch:1", config.PlayerUid, config.PlayerUid, new Dictionary<string,string>()),
                Group = "团购", InstructionId = "job-a" }
        };
        type.GetField("_commandExecutor", flags)!.SetValue(vm, new CommandExecutor(null!, "unused"));
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        Task<CommandResult> Pause(string operation, string target) => (Task<CommandResult>)type.GetMethod("ExecuteCommandWithHoeingStopAsync", flags)!
            .Invoke(vm, [new RemoteCommand { Cmd = "hotkey_execute", CommandId = operation,
                Params = new() { ["hotkeyConfigName"] = "SuspendHotkey", ["purchasePauseInstruction"] = target } }])!;
        Assert.Equal("success", (await Pause("p", "job-a")).Status);
        Assert.True(state.Round.PausedBeforeStart);
        Assert.Equal("success", (await Pause("p", "job-a")).Status);
        Assert.True(state.Round.PausedBeforeStart);
        Assert.Equal("not_current", (await Pause("q", "other-job")).ErrorCode);
        Assert.True(state.Round.PausedBeforeStart);
        Assert.Equal("success", (await Pause("continue", "job-a")).Status);
        Assert.False(state.Round.PausedBeforeStart);
        Assert.Equal("success", (await Pause("p", "job-a")).Status);
        Assert.False(state.Round.PausedBeforeStart);
        Assert.False(state.Revoked);
        Assert.Equal(8, state.OnlineGeneration);
    }

    [Fact]
    public void OldPurchaseCompletionDoesNotConsumeNewRegistrationAndResumedWaitingIsNotStopped()
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            LastGeneration = 46, OnlineGeneration = 46, RegistrationPending = true,
            LastWaitingActionId = "original-workflow", LastWaitingActionGeneration = 46
        };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        var old = new PurchaseInstruction("old", "CompletionAction", "old-batch:3", OnlineGeneration: 44);
        var reply = new PurchaseSyncReply(true, Settings, new("new-batch", null, false, []), [old], []);
        Publish(vm, reply);
        type.GetMethod("AcceptPurchaseInstructions", flags)!.Invoke(vm, [state, reply]);
        Assert.True(state.IsHandled(old.Id));
        Assert.Null(state.Completion);
        Assert.Equal(46, state.OnlineGeneration);
        Assert.True(state.RegistrationPending);
        Assert.Same(state, type.GetMethod("BeginPurchaseSideWork", flags)!.Invoke(vm, [DateTimeOffset.UtcNow, "original-workflow"]));
        Assert.Empty(state.PendingActionStops());
    }

    [Fact]
    public async Task ExplicitPurchaseWithdrawalCancelsAnEarlierPurchaseThatHasNotBeenDispatched()
    {
        var (vm, config) = Fixture();
        config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
        config.OnlineHoeingGroupNames = ["团购配置组"];
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var intent = (OnlineIntentLifecycle)type.GetField("_intentLifecycle", flags)!.GetValue(vm)!;
        var generation = intent.RaiseLocalIntent("command", null, null, onlyIfIdle: true);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            LastGeneration = generation, OnlineGeneration = generation, Waiting = new("old", "WaitingTask", ""),
        };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);

        await (Task)type.GetMethod("CancelPurchaseForNewManualWorkAsync", flags)!.Invoke(vm, [true, null])!;

        Assert.True(state.Revoked);
        Assert.Null(state.Waiting);
        Assert.Null(intent.ArmedOnlineGeneration);
    }

    [Theory]
    [InlineData(false, "Releasing", null)]
    [InlineData(true, "Recovering", "start-original")]
    [InlineData(true, "Positioning", "start-original")]
    public void ResetReconcilesMissingHolderReleaseOnlyForTheOriginalRoundAfterGameExit(bool restart, string holderPhase, string? instructionId)
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
        config.OnlineHoeingGroupNames = ["团购配置组"];
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!;
        var state = new ArtifactsPurchaseLocalState { Identity = identity }; // 旧助手已清掉本机轮次。
        typeof(MainViewModel).GetField("_purchaseState", flags)!.SetValue(vm, state);
        var cancel = typeof(MainViewModel).GetMethod("CancelArtifactsPurchaseIntent", flags)!;
        var reset = cancel.Invoke(vm, [false]);
        var view = new PurchaseRoomView("batch", "main-a", false,
            [new("holder-1", "holder", holderPhase, StartInstructionId: instructionId), new("holder-2", "holder", "Releasing")],
            CurrentRoundId: "batch:1");
        var reply = new PurchaseSyncReply(true, Settings, view, [], []);
        var rearm = typeof(MainViewModel).GetMethod("TryAutoOnlinePurchaseHolder", flags)!;
        int Poll() => (int)rearm.Invoke(vm, [state, reply])!;
        var events = new List<PurchaseEvent>();
        Publish(vm, reply);
        Assert.False(vm.AppendResetHolderRelease(state, events, () => false)); // 重置还未成功。
        typeof(MainViewModel).GetMethod("QueuePurchaseHolderOnlineAfterReset", flags)!.Invoke(vm, [reset]);
        if (restart)
        {
            var restarted = new MainViewModel();
            typeof(MainViewModel).GetField("_config", flags)!.SetValue(restarted, config);
            restarted.RoomCode = vm.RoomCode;
            state = (ArtifactsPurchaseLocalState)typeof(MainViewModel).GetMethod("GetPurchaseState", flags)!.Invoke(restarted, [true])!;
            vm = restarted;
            Publish(vm, reply);
        }
        Assert.False(vm.AppendResetHolderRelease(state, events, () => true));
        Assert.False(vm.AppendResetHolderRelease(state, events, () => throw new InvalidOperationException()));
        Assert.Equal(0, Poll());
        Publish(vm, reply with { View = view with { CurrentRoundId = "batch:2" } });
        Assert.False(vm.AppendResetHolderRelease(state, events, () => false));
        Publish(vm, reply with { View = view with { Members = [new("holder-1", "holder", "Positioned"), view.Members[1]] } });
        Assert.False(vm.AppendResetHolderRelease(state, events, () => false));
        Publish(vm, reply with { View = view with { Members = [view.Members[0] with { StartInstructionId = "start-replacement" }, view.Members[1]] } });
        Assert.False(vm.AppendResetHolderRelease(state, events, () => false));
        Assert.Empty(events);
        Publish(vm, reply);
        Assert.True(vm.AppendResetHolderRelease(state, events, () => true, soloConfirmed: true));
        Assert.All(events, e =>
        {
            Assert.Equal("batch:1", e.RoundId);
            Assert.Equal(instructionId, e.StartInstructionId);
        });
        Assert.Collection(events, e => Assert.Equal(PurchasePhase.Released, e.Report?.Phase), e => Assert.Equal("groupCancelled", e.Kind));
        Assert.Equal(0, Poll()); // 回执丢失，下一次仍能补报。
        Assert.True(vm.AppendResetHolderRelease(state, [], () => false));
        reply = reply with { View = view with { Members = [new("holder-1", "holder", holderPhase, ReleaseConfirmed: true), view.Members[1]] } };
        Publish(vm, reply);
        Assert.False(vm.AppendResetHolderRelease(state, [], () => false));
        Assert.True(Poll() > 0);
    }

    [Fact]
    public void SameRoundReplacementIsNotAcknowledgedWhileTheOldAttemptIsStillLocal()
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        var context = new PurchaseContext("round", config.PlayerUid, "main-a", new Dictionary<string, string>());
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = Guid.NewGuid().ToString("N"),
            Round = new() { Context = context, Group = "purchase", InstructionId = "old-start" }
        };
        var next = new PurchaseInstruction("new-start", "StartRound", context.RoundId, context);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainViewModel).GetMethod("AcceptPurchaseInstructions", flags)!.Invoke(vm,
            [state, new PurchaseSyncReply(true, Settings, null, [next], [])]);
        Assert.False(state.IsHandled(next.Id));
        var stop = new PurchaseInstruction("stop", "StopPurchase", context.RoundId, context, SupersededStartInstructionId: next.Id);
        var version = 0;
        vm.ApplyPurchaseStopInstructions(state, [stop], ref version);
        Assert.False(state.IsHandled(stop.Id));
        Assert.False(state.Round!.StopRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ManualEndRoundInTheSameReplyOnlyStopsAnEarlierDispatch(bool startFirst)
    {
        var (vm, config) = Fixture();
        var context = new PurchaseContext("round", config.PlayerUid, config.PlayerUid, new Dictionary<string, string>());
        var start = new PurchaseInstruction("start", "StartRound", context.RoundId, context);
        var stop = new PurchaseInstruction("stop", "EndRound", context.RoundId, Reason: "manual_stop");
        var state = new ArtifactsPurchaseLocalState { Identity = Guid.NewGuid().ToString("N") };
        var version = 0;
        vm.ApplyPurchaseStopInstructions(state, startFirst ? [start, stop] : [stop, start], ref version);
        Assert.True(state.IsHandled(stop.Id));
        Assert.Equal(startFirst, state.IsHandled(start.Id));
        if (startFirst)
        {
            var cancelled = Assert.IsType<ArtifactsPurchaseLocalRound>(state.Round);
            Assert.Equal(start.Id, cancelled.InstructionId);
            Assert.True(cancelled.StopRequested);
            Assert.True(cancelled.NeedsStopObservation);
            Assert.False(cancelled.Submitted);
            Assert.False(cancelled.HasProvenNeverStarted); // The rebuilt record has default send flags, not absence evidence.
        }
        else Assert.Null(state.Round);
    }

    [Fact]
    public void StopAcknowledgementDoesNotWaitForTheOldActionCleanupGateToCancelItsOwnCutover()
    {
        var (vm, config) = Fixture();
        config.ServerUrl = "https://purchase-stop-gate.example.test";
        config.RoomProfiles.Add(new AssistantRoomProfile { Id = "home", RoomCode = "ROOM-B" });
        vm.RoomCode = config.EffectiveRoomCode;
        var policy = new TaskConflictPolicySettings
        {
            Policy = TaskConflictPolicy.Stop,
            RoomSwitch = Assert.Single(RoomSwitchCompletion.Choices(config, config.ActiveRoomProfileId)) with { RunAfterSwitch = true },
            SpecifiedTaskType = "onedragon", SpecifiedTaskName = "后继", SpecifiedStartMode = "beginning", SpecifiedConfigRevision = "r1"
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var recordType = type.GetNestedType("RoomOrchestrationExecutionRecord", BindingFlags.NonPublic)!;
        var source = new RoomOrchestrationRoomKey(config.ActiveRoomProfileId, config.ServerUrl, vm.RoomCode, config.PlayerUid);
        var actionId = Guid.NewGuid().ToString("N");
        var id = "room-orch-purchase-" + actionId;
        var record = Activator.CreateInstance(recordType, source, "batch:1", 12, id, policy,
            new BgiEpoch { ProcessId = 9, StartTicksUtc = 900 }, 0L, 1L, DateTime.UtcNow.Ticks, "context", "connection")!;
        recordType.GetProperty("IsArtifactsPurchase")!.SetValue(record, true);
        var intent = type.GetMethod("ReserveRoomOrchestrationCompletion", flags)!
            .Invoke(vm, [config, new CommandExecutor(null!, "unused"), record]);
        Assert.NotNull(intent);
        var lifetime = (CancellationTokenSource)intent.GetType().GetProperty("Lifetime", flags)!.GetValue(intent)!;
        var state = new ArtifactsPurchaseLocalState { Identity = Guid.NewGuid().ToString("N"), OnlineGeneration = 12,
            LastGeneration = 12, LastCompletionActionId = actionId, LastCompletionActionGeneration = 12 };
        var gate = (SemaphoreSlim)type.GetField("_purchaseActionStopGate", flags)!.GetValue(vm)!;
        Assert.True(gate.Wait(0));
        try
        {
            var version = 0;
            vm.ApplyPurchaseStopInstructions(state, [new("stop", "StopPurchase", "", OnlineGeneration: 12)], ref version);
            Assert.True(lifetime.IsCancellationRequested);
            Assert.True(state.IsHandled("stop"));
            Assert.Contains(actionId, state.PendingActionStops());
            var revoked = type.GetMethod("ReadRoomOrchestrationExecution", flags)!.Invoke(vm, [id]);
            Assert.Equal(true, recordType.GetProperty("OnlineRevoked")!.GetValue(revoked));
        }
        finally { gate.Release(); }
    }

    [Theory]
    [InlineData(11, "old-start", true, false)]
    [InlineData(12, "old-start", true, true)]
    [InlineData(11, "superseded-start", false, false)]
    public void DelayedStopCancelsTheExactRoundAndOnlyRevokesItsOnlineGeneration(int stoppedGeneration,
        string stoppedAttempt, bool stopsRound, bool revoked)
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        var state = new ArtifactsPurchaseLocalState
        {
            LastGeneration = 12, OnlineGeneration = 12,
            Round = new() { Context = new("old-round", config.PlayerUid, config.PlayerUid, new Dictionary<string, string>()),
                Group = "purchase", InstructionId = "old-start" },
            Waiting = new("wait", "WaitingTask", "")
        };
        object[] args = [state, new PurchaseInstruction("stop", "StopPurchase", "old-round", Reason: "manual_stop",
            OnlineGeneration: stoppedGeneration, SupersededStartInstructionId: stoppedAttempt), 0];
        typeof(MainViewModel).GetMethod("ApplyPurchaseStopInstruction", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, args);
        Assert.Equal(stopsRound, state.Round.StopRequested);
        Assert.Equal(revoked, state.Revoked);
        Assert.Equal(revoked ? 0 : 12, state.OnlineGeneration);
        Assert.Equal(revoked, state.Waiting == null);
        Assert.True(state.IsHandled("stop"));
    }

    [Theory]
    [InlineData("manual_stop_cooldown", false)]
    [InlineData("manual_stop_fence", true)]
    [InlineData("reset_in_progress", false)]
    [InlineData("takeover_busy", false)]
    public void PurchaseTakeoverOnlyRechecksStopForRelevantFailureCodes(string code, bool recheck)
        => Assert.Equal(recheck, MainViewModel.PurchaseTakeoverNeedsStopRecheck(code));

    [Theory]
    [InlineData(99L, null, false)]
    [InlineData(100L, null, false)]
    [InlineData(101L, null, true)]
    [InlineData(101L, 2L, false)]
    [InlineData(null, 3L, true)]
    public void PurchaseFirstTakeoverComparesTheOriginalIntentWithF11(long? intent, long? recordedStop, bool survives)
        => Assert.Equal(survives, MainViewModel.PurchaseIntentSurvivesStop(intent, recordedStop,
            new ManualStopFence("25:200", 3, 100, System.Diagnostics.Stopwatch.Frequency)));

    [Theory]
    [InlineData(true, 150L, 100L, true)] // 自动待命后的其他脚本停止，早于实际团购派工。
    [InlineData(true, 150L, 160L, false)] // 已签发原轮后真实停止仍然撤回。
    [InlineData(false, 150L, 100L, false)] // 人工明确上线不能采用排队后的派工时刻覆盖停止。
    [InlineData(true, null, 100L, false)] // 旧端无派工时刻，不能据未启动猜测历史停止无效。
    public void PurchaseAutomaticHolderChecksActualDispatchAgainstOldBgiHistory(bool automatic, long? dispatched, long stopped, bool survives)
    {
        var state = new ArtifactsPurchaseLocalState
        {
            OnlineGeneration = 13, LastGeneration = 13, AutomaticHolderGeneration = automatic ? 13 : null,
            OnlineIntentTimestamp = 50,
            Round = new() { Context = new("round:1", "holder-1", "main", new Dictionary<string, string>()),
                Group = "purchase", InstructionId = "dispatch", DispatchTimestamp = dispatched }
        };
        var fence = new ManualStopFence("26:210", 0, null, System.Diagnostics.Stopwatch.Frequency)
            { PreviousPurchaseStopTimestamp = stopped };
        Assert.Equal(survives, MainViewModel.PurchaseRegistrationSurvivesStop(state, fence));
        // 有实际签发时间时，停止需属于这一轮；旧端缺时间时，不能忽略当前进程的停止。
        Assert.Equal(automatic && dispatched > stopped, MainViewModel.PurchaseRegistrationSurvivesStop(state,
            new ManualStopFence("26:210", 1, stopped, System.Diagnostics.Stopwatch.Frequency)));
        Assert.Equal(50L, state.OnlineIntentTimestamp);
        state.Revoked = true;
        Assert.False(MainViewModel.PurchaseRegistrationSurvivesStop(state, fence));
    }

    [Fact]
    public void PurchaseRestoredRecordClearsTimestampsFromADifferentSystemClock()
    {
        var identity = "clock-fixture-" + Guid.NewGuid().ToString("N");
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = identity, LastGeneration = 13, OnlineGeneration = 13,
            OnlineIntentTimestamp = 50, NonMatchingBgiStopTimestamp = 100, OperationClockOriginUtcTicks = 1,
            Round = new() { Context = new("round:1", "holder-1", "main", new Dictionary<string, string>()),
                Group = "purchase", InstructionId = "dispatch", DispatchTimestamp = 150 }
        };
        Assert.True(state.Save());
        var restored = ArtifactsPurchaseLocalState.Load(identity);
        Assert.Equal(13, restored.OnlineGeneration);
        Assert.Null(restored.OnlineIntentTimestamp);
        Assert.Null(restored.NonMatchingBgiStopTimestamp);
        Assert.Null(restored.Round!.DispatchTimestamp);
    }

    [Fact]
    public void PurchaseStopVersionOnlyBelongsToItsOriginalEpochAndDoesNotIgnoreANewerStop()
    {
        var state = new ArtifactsPurchaseLocalState
        {
            OnlineGeneration = 13, LastGeneration = 13, OnlineIntentTimestamp = 110,
            StopVersion = 7, Epoch = new() { ProcessId = 25, StartTicksUtc = 200 }
        };
        var restarted = new ManualStopFence("26:210", 0, null, System.Diagnostics.Stopwatch.Frequency)
            { PreviousPurchaseStopTimestamp = 102 };
        Assert.True(MainViewModel.PurchaseRegistrationSurvivesStop(state, restarted));
        Assert.True(MainViewModel.PurchaseStopHistoryPending(state,
            restarted with { PreviousPurchaseStopTimestamp = null, PreviousStopHistoryKnown = false }));
        Assert.False(MainViewModel.PurchaseStopHistoryPending(state, restarted));
        Assert.False(state.Revoked);
        Assert.False(MainViewModel.PurchaseRegistrationSurvivesStop(state,
            restarted with { PreviousPurchaseStopTimestamp = 111 }));
        var live = new ManualStopFence("25:200", 8, 111, System.Diagnostics.Stopwatch.Frequency);
        Assert.False(MainViewModel.PurchaseRegistrationSurvivesStop(state, live));
    }

    [Fact]
    public void PurchaseTakeoverDefersWhenTheExecutionBoundaryChangesProcess()
    {
        var first = new BgiEpoch { ProcessId = 25, StartTicksUtc = 200 };
        var replacement = new BgiEpoch { ProcessId = 26, StartTicksUtc = 210 };
        Assert.True(MainViewModel.PurchaseTakeoverEpochCurrent(first, first, first));
        Assert.False(MainViewModel.PurchaseTakeoverEpochCurrent(first, first, replacement));
        Assert.False(MainViewModel.PurchaseTakeoverEpochCurrent(first, replacement, replacement));
        Assert.True(MainViewModel.PurchaseTakeoverEpochCurrent(null, replacement, replacement));
        var restarted = new ManualStopFence("26:210", 0, null, System.Diagnostics.Stopwatch.Frequency)
            { PreviousPurchaseStopTimestamp = 102 };
        Assert.False(MainViewModel.PurchaseIntentSurvivesStop(101, null, restarted));
        Assert.True(MainViewModel.PurchaseIntentSurvivesStop(103, null, restarted));
    }

    [Fact]
    public void PurchaseResetAndStopUseInstructionOrderEvenAtTheSameOnlineGeneration()
    {
        var (vm, _) = Fixture();
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var state = new ArtifactsPurchaseLocalState
        {
            LastGeneration = 17, ResetWithdrawnGeneration = 17, LastPurchaseResetId = "reset-17",
            LastPurchaseResetTimestamp = now, ResetRecovery = new("reset-17", null, 0, now, false),
            RearmHolderAfterReset = true
        };
        var version = 0;
        var stale = new PurchaseInstruction("old-stop", "StopPurchase", "", OnlineGeneration: 17,
            RequestedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-2), SupersededResetId: "previous-reset");
        vm.ApplyPurchaseStopInstructions(state, [stale], ref version);
        Assert.Equal("reset-17", state.ResetRecovery?.Id);
        Assert.True(state.IsHandled(stale.Id));

        var latest = stale with { Id = "current-stop", SupersededResetId = "reset-17" };
        vm.ApplyPurchaseStopInstructions(state, [latest], ref version);
        Assert.Null(state.ResetRecovery);
        Assert.False(state.RearmHolderAfterReset);
        Assert.True(state.IsHandled(latest.Id));
    }

    [Fact]
    public void ServerPurchaseResetIsRecognizedBeforeTheFirstRoomSnapshot()
    {
        var (vm, config) = Fixture();
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var mode = type.GetProperty("HasPurchaseResetContext", flags)!;
        Assert.False((bool)mode.GetValue(vm)!);
        var state = (ArtifactsPurchaseLocalState)type.GetMethod("GetPurchaseState", flags)!.Invoke(vm, [true])!;
        state.IsPurchaseRoom = true; // 已受理的服务端团购重置先于房间快照到达。
        Assert.True((bool)mode.GetValue(vm)!);
        vm.RoomCode = "OTHER";
        Assert.False((bool)mode.GetValue(vm)!);
    }

    [Fact]
    public void PurchaseResetKeepsRecoveryAcrossBgiRebuildAndLostRoomReceipt()
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
        config.OnlineHoeingGroupNames = ["团购配置组"];
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        var reply = new PurchaseSyncReply(true, Settings, new("batch", "main-a", false, [new("holder-1", "holder", "idle")]), [], []);
        Publish(vm, reply);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!;
        var state = new ArtifactsPurchaseLocalState { Identity = identity, OnlineGeneration = 7, LastGeneration = 7 };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        var selected = new[] { "holder-1", "holder-2", "holder-3" };
        using var tracking = (IDisposable)type.GetMethod("TrackPurchaseReset", flags)!.Invoke(vm, ["reset-7", selected])!;
        type.GetMethod("BeginLocalPurchaseReset", flags)!.Invoke(vm, ["reset-7", null, 0, true, 200L, true, false]);
        var recovery = Assert.IsType<PurchaseResetRecovery>(state.ResetRecovery);
        Assert.True(state.Revoked);
        Assert.False(state.RearmHolderAfterReset);
        Assert.True((bool)type.GetMethod("RecordPurchaseBgiRebuilt", flags)!.Invoke(vm, [state, recovery])!);
        var durable = ArtifactsPurchaseLocalState.Load(identity);
        Assert.True(durable.ResetRecovery!.BgiRebuilt);
        Assert.False(durable.ResetRecovery.ExecutionReady);
        Assert.Equal(selected.Order(), durable.ResetRecovery.Targets(config.PlayerUid).Order());
        type.GetMethod("SupersedeRemotePurchaseResets", flags)!.Invoke(vm, [new[] { "holder-2" }]);
        var remaining = ArtifactsPurchaseLocalState.Load(identity).ResetRecovery!.Targets(config.PlayerUid);
        Assert.DoesNotContain("holder-2", remaining);
        Assert.Contains("holder-1", remaining);
        Assert.Contains("holder-3", remaining);
        Assert.Equal(config.PlayerUid, Assert.Single((durable.ResetRecovery with { ResetAll = false }).Targets(config.PlayerUid)));

        Assert.True((bool)type.GetMethod("CompleteLocalPurchaseReset", flags)!.Invoke(vm, [state, recovery, 0])!);
        Assert.True(state.RearmHolderAfterReset);
        Assert.True(state.ResetRecovery!.ExecutionReady);
        var tryRearm = type.GetMethod("TryAutoOnlinePurchaseHolder", flags)!;
        Assert.Equal(0, tryRearm.Invoke(vm, [state, reply]));
        state.ResetRecovery = null; // 同一重置补到原房回执后继续，而不是重新执行物理复位。
        object[] stopArgs = [state, new PurchaseInstruction("old-stop", "StopPurchase", "", OnlineGeneration: 7), 1];
        type.GetMethod("ApplyPurchaseStopInstruction", flags)!.Invoke(vm, stopArgs);
        Assert.True(state.RearmHolderAfterReset);
        Assert.True((int)tryRearm.Invoke(vm, [state, reply])! > 7);
        Assert.Equal(200L, state.OnlineIntentTimestamp);
        Assert.False(MainViewModel.PurchaseIntentSurvivesStop(state.OnlineIntentTimestamp, null,
            new ManualStopFence("25:200", 1, 201, System.Diagnostics.Stopwatch.Frequency)));
    }

    [Fact]
    public async Task PurchaseResetWhileHolderWaitsForColdStartSettlesOnlyTheNeverSentAttempt()
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var round = new ArtifactsPurchaseLocalRound
        {
            Context = new("round", config.PlayerUid, "main-a", new Dictionary<string, string>()), Group = "团购",
            Snapshot = new(false, [new("holder-2", 2, PurchasePhase.Releasing, ReleaseRequested: true)])
        };
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!, Round = round
        };
        Assert.False(round.ShouldReleaseBeforeStart);
        round.Snapshot = new(false, [new(config.PlayerUid, 2, PurchasePhase.Releasing, ReleaseRequested: true)]);
        round.NeedsStopObservation = true;
        Assert.False(round.ShouldReleaseBeforeStart);
        round.NeedsStopObservation = false;
        await (Task)type.GetMethod("AdvancePurchaseRoundAsync", flags)!.Invoke(vm, [state])!;
        Assert.Equal("groupNotStarted", round.TerminalKind);
        Assert.False(state.SendGateClosed);
        Assert.False(round.EverSubmitted);
        Assert.Null(state.Ticket);
    }

    [Fact]
    public void QueueCancellationAfterProcessReplacementCannotReleaseThePreviousHoldersWorld()
    {
        var round = new ArtifactsPurchaseLocalRound
        {
            Context = new("round", "holder-1", "main-a", new Dictionary<string, string>()), Group = "团购",
            Submitted = true, EverSubmitted = true
        };
        var cancelled = new BgiTaskQueueStatus { Status = "queueCancelled", ExecutionExitConfirmed = true };
        Assert.True(round.QueueCancellationProvesNoExecution(cancelled));
        round.PreviousProcessMayHaveStarted = true;
        Assert.False(round.QueueCancellationProvesNoExecution(cancelled));
        var prior = new ArtifactsPurchaseLocalState { Round = round, Identity = Guid.NewGuid().ToString("N") };
        Assert.True(prior.Save());
        Assert.False(ArtifactsPurchaseLocalState.Load(prior.Identity).Round!.QueueCancellationProvesNoExecution(cancelled));
        round.PreviousProcessMayHaveStarted = false;
        round.Snapshot = new(false, [new("holder-1", 2, PurchasePhase.Positioned, WasPositioned: true)]);
        Assert.False(round.QueueCancellationProvesNoExecution(cancelled));
    }

    [Fact]
    public void TwoPurchaseCardsResetIndependentlyAndANewerStopOnlyCancelsItsOwnRetry()
    {
        var (vm, _) = Fixture();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        IDisposable Track(string id, string uid) => (IDisposable)type.GetMethod("TrackPurchaseReset", flags)!
            .Invoke(vm, [id, new[] { uid }])!;
        string[] Targets(string id) => (string[])type.GetMethod("CurrentPurchaseResetTargets", flags)!.Invoke(vm, [id])!;
        using var first = Track("holder-reset", "holder-1");
        using var second = Track("main-reset", "main-b");
        Assert.Equal("holder-1", Assert.Single(Targets("holder-reset")));
        Assert.Equal("main-b", Assert.Single(Targets("main-reset")));
        using var replacement = Track("holder-again", "holder-1");
        first.Dispose();
        Assert.Equal("holder-1", Assert.Single(Targets("holder-again")));
        type.GetMethod("SupersedeRemotePurchaseResets", flags)!.Invoke(vm, [new[] { "main-b" }]);
        Assert.Empty(Targets("main-reset"));
        Assert.Equal("holder-1", Assert.Single(Targets("holder-again")));
    }

    [Fact]
    public void HolderReloadDiscardsImpossibleResetClockWithoutLosingWithdrawalOrReceipts()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = Guid.NewGuid().ToString("N"), OnlineGeneration = 0, LastGeneration = 17,
            LastPurchaseResetId = "previous", LastPurchaseResetTimestamp = long.MaxValue,
            LastManualStartTimestamp = long.MaxValue
        };
        state.MarkHandled("previous");
        Assert.True(state.Save());
        var loaded = ArtifactsPurchaseLocalState.Load(state.Identity);
        Assert.Null(loaded.LastPurchaseResetTimestamp);
        Assert.Null(loaded.LastManualStartTimestamp);
        Assert.True(loaded.IsHandled("previous"));
        Assert.True(loaded.Revoked);
        Assert.Equal(17, loaded.LastGeneration);

        // 旧系统读数也可能恰好落在本次运行时长内，不能只检查未来值。
        state.OperationClockOriginUtcTicks -= TimeSpan.FromDays(1).Ticks;
        state.LastPurchaseResetTimestamp = state.LastManualStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.True(state.Save());
        loaded = ArtifactsPurchaseLocalState.Load(state.Identity);
        Assert.Null(loaded.LastPurchaseResetTimestamp);
        Assert.Null(loaded.LastManualStartTimestamp);
    }

    [Theory]
    [InlineData(-20, "人工启动")]
    [InlineData(20, "其他重置")]
    public async Task OlderRemoteResetStillYieldsAfterAssistantRestart(int offsetMinutes, string reason)
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ActiveRoomProfile!.RoomType = ControlRoomType.Purchase;
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var state = (ArtifactsPurchaseLocalState)type.GetMethod("GetPurchaseState", flags)!.Invoke(vm, [true])!;
        var sent = DateTimeOffset.UtcNow;
        var server = sent.AddMinutes(offsetMinutes);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (reason == "人工启动") state.LastManualStartTimestamp = now;
        else { state.LastPurchaseResetId = "latest"; state.LastPurchaseResetTimestamp = now; }
        Assert.True(state.Save());
        var loaded = ArtifactsPurchaseLocalState.Load(state.Identity);
        type.GetField("_purchaseState", flags)!.SetValue(vm, loaded);
        var old = ArtifactsPurchaseLocalState.LocalManualTime(new("old", "ResetLocal", "",
            RequestedAtUtc: server.AddSeconds(-10)), server, sent);
        Assert.Equal(sent.AddSeconds(-10), old.RequestedAtUtc);
        var stamp = type.GetMethod("PurchaseResetTimestamp", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [old.RequestedAtUtc]);
        var result = await (Task<CommandResult>)type.GetMethod("RequestLocalExecutionResetAsync", flags)!
            .Invoke(vm, [old.Id, null, 0, false, false, stamp, false, false])!;
        Assert.Equal("reset_superseded", result.ErrorCode);
        Assert.True(loaded.IsHandled(old.Id));
        Assert.Null(loaded.ResetRecovery);
        Assert.Contains(reason, result.Message);
    }

    [Fact]
    public async Task NewestQueuedHolderResetSurvivesEarlierResetTakingTheGate()
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        config.ActiveRoomProfile!.ArtifactsPurchaseGroup = "团购配置组";
        config.OnlineHoeingGroupNames = ["团购配置组"];
        vm.RoomCode = config.ActiveRoomProfile.RoomCode;
        var reply = new PurchaseSyncReply(true, Settings, null, [], []);
        Publish(vm, reply);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var state = (ArtifactsPurchaseLocalState)type.GetMethod("GetPurchaseState", flags)!.Invoke(vm, [true])!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pipe = new ServiceTests.TaskCenter.BgiInstancePipeDouble { StateContinuationForTest = true };
        pipe.BodyForTest = (op, _) => op == "ext.artifactsGroupPurchasing.solo"
            ? (true, null, null, new { solo = true, liveGameWindow = true, verifiedRelease = true }) : null;
        pipe.Start();
        var previous = BgiExternalClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
        using var ext = new BgiExternalClient();
        BgiExternalClient.PipeNameOverrideForTest = previous;
        Assert.Equal(BgiExternalLinkState.Ready, await ext.StartAsync());
        config.BgiPath = Environment.ProcessPath!;
        type.GetField("_externalClient", flags)!.SetValue(vm, ext);
        var epoch = ext.ServerEpoch!;
        var previousIpc = IpcClient.PipeNameOverrideForTest;
        IpcClient.PipeNameOverrideForTest = pipe.PipeName;
        // 此夹具只替换物理重建，不把同一个管道纪元冒充被终止的旧 BGI；VM 仍走真实退队 IPC。
        var executor = new CommandExecutor(null!, config.BgiPath)
        {
            ResetProcessOverrideForTest = async () => { entered.TrySetResult(); await allow.Task; return true; },
            ResetStatusQueryOverrideForTest = _ => Task.FromResult<IpcResponse?>(new() { Success = true,
                Data = JsonSerializer.Serialize(new { executionIdle = true, running = false, slotOccupied = false,
                    takeoverActive = false, hasSuspendedTaskContext = false, queueDepth = 0, currentTaskHandle = (string?)null,
                    bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc } }) }),
            ResetReadyTimeoutForTest = TimeSpan.FromSeconds(1)
        };
        type.GetField("_commandExecutor", flags)!.SetValue(vm, executor);
        Task<CommandResult> Reset(string id, long stamp) => (Task<CommandResult>)type.GetMethod("RequestLocalExecutionResetAsync", flags)!
            .Invoke(vm, [id, null, 0, true, false, stamp, false, false])!;
        try
        {
            var a = Reset("first", 100);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var b = Reset("second", 200);
            var c = Reset("latest", 300);
            allow.TrySetResult();
            await Task.WhenAll(a, b, c).WaitAsync(TimeSpan.FromSeconds(20));
            var latest = await c;
            Assert.True(latest.Status == "success", latest.ErrorCode + ": " + latest.Message);
            Assert.Equal("latest", state.CompletedPurchaseResetId);
            Assert.True(state.RearmHolderAfterReset);
            Assert.True(state.IsHandled("latest"));
            Assert.True((int)type.GetMethod("TryAutoOnlinePurchaseHolder", flags)!.Invoke(vm, [state, reply])! > 0);
            Assert.Equal(300L, state.OnlineIntentTimestamp);
        }
        finally
        {
            allow.TrySetResult();
            (type.GetField("_purchaseTimer", flags)!.GetValue(vm) as IDisposable)?.Dispose();
            try { await vm.TaskCenterHost.ShutdownAsync(); }
            finally { IpcClient.PipeNameOverrideForTest = previousIpc; }
        }
    }

    [Fact]
    public async Task PurchaseResetDuplicateAfterRestartDoesNotRebuildOrClaimCancelledWorkSucceeded()
    {
        var (vm, config) = Fixture();
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        config.ActiveRoomProfile.RoomType = ControlRoomType.Purchase;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var state = (ArtifactsPurchaseLocalState)type.GetMethod("GetPurchaseState", flags)!.Invoke(vm, [true])!;
        var id = Guid.NewGuid().ToString("N");
        state.ResetRecovery = new(id, null, 0, 100, false, BgiRebuilt: true);
        Task<CommandResult> Redeliver() => (Task<CommandResult>)type.GetMethod("ResetLocalExecutionStateAsync", flags)!
            .Invoke(vm, [id, null, 0])!;
        try
        {
            Assert.Equal("reset_in_progress", (await Redeliver()).ErrorCode);
            Assert.True(state.ResetRecovery!.BgiRebuilt);
            state.ResetRecovery = null;
            state.MarkHandled(id);
            Assert.Equal("cancelled", (await Redeliver()).Status);
            state.MarkHandled("unsaved-start");
            Assert.Empty(state.CompletedResetAcks(state.PendingAcks()));
            state.CompletedPurchaseResetId = id;
            Assert.Equal(id, Assert.Single(state.CompletedResetAcks(state.PendingAcks())));
            Assert.Equal("success", (await Redeliver()).Status);
        }
        finally { (type.GetField("_purchaseTimer", flags)!.GetValue(vm) as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void CancellingHolderSwitchDoesNotCancelANewerResetRelease()
    {
        var (vm, config) = Fixture();
        config.PlayerUid = "holder-1";
        vm.RoomCode = config.ActiveRoomProfile!.RoomCode;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)type.GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            Round = new() { Context = new("round", "holder-1", "main-a", new Dictionary<string, string>()), Group = "group" }
        };
        type.GetField("_purchaseState", flags)!.SetValue(vm, state);
        using var switching = new CancellationTokenSource();
        var arm = type.GetMethod("ArmManualPurchaseHolderRelease", flags)!;
        var finish = type.GetMethod("FinishPurchaseHolderSwitchRelease", flags)!;
        arm.Invoke(vm, [state, "switch", 100L, switching.Token]);
        Assert.True(state.HolderReleaseOnlyWhileSwitching);
        finish.Invoke(vm, [switching.Token]);
        Assert.Null(state.HolderReleaseIntentId);

        arm.Invoke(vm, [state, "switch", 100L, switching.Token]);
        arm.Invoke(vm, [state, "reset", 101L, null]);
        finish.Invoke(vm, [switching.Token]);
        Assert.Equal("reset", state.HolderReleaseIntentId);
    }

    [Fact]
    public async Task ReleasingUnacceptedPurchasePreparationPreservesTheOriginalStopVersionWhileWaiting()
    {
        var (vm, _) = Fixture();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainViewModel).GetField("_commandExecutor", flags)!.SetValue(vm, new CommandExecutor(null!, "unused"));
        var state = new ArtifactsPurchaseLocalState { Identity = Guid.NewGuid().ToString("N"),
            StopVersion = 6, TakeoverPrepared = true };
        var release = typeof(MainViewModel).GetMethod("ReleasePurchaseTakeoverAsync", flags)!;
        Assert.True(await (Task<bool>)release.Invoke(vm, [state, false, true])!);
        Assert.False(state.TakeoverPrepared);
        Assert.Equal(6L, state.StopVersion);
        Assert.False(state.Revoked);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void CompletionChoiceUsesOriginalBindingOrStopWithoutMutatingIt(bool? runCompletion)
    {
        var saved = new TaskConflictPolicySettings { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "group", SpecifiedTaskName = "原完成后任务" };
        var instruction = new PurchaseInstruction("complete", "CompletionAction", "round", RunCompletionAction: runCompletion);
        var chosen = ArtifactsPurchaseLocalState.CompletionPolicy(instruction, saved);
        if (runCompletion == false)
        {
            Assert.Equal(TaskConflictPolicy.Stop, chosen.Policy);
            Assert.Null(chosen.RoomSwitch);
            Assert.Empty(chosen.SpecifiedTaskName);
        }
        else Assert.Same(saved, chosen);
        Assert.Equal(TaskConflictPolicy.RunSpecified, saved.Policy);
        Assert.Equal("原完成后任务", saved.SpecifiedTaskName);
    }

    [Theory]
    [InlineData("holder-1", "old-batch")]
    [InlineData("main-b", "old-batch:2")]
    public async Task FinishingAnOlderBatchDoesNotMarkTheNewBatchCompleted(string uid, string roundId)
    {
        var (vm, config) = Fixture();
        config.PlayerUid = uid;
        config.ClientInstanceId = Guid.NewGuid().ToString("N");
        Publish(vm, new(true, Settings, new("new-batch", "main-a", false, []), [], []));
        var identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [])!;
        var intent = (OnlineIntentLifecycle)typeof(MainViewModel).GetField("_intentLifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
        intent.RestoreArtifactsPurchaseIntent(42);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = identity, OnlineGeneration = 42, LastGeneration = 42,
            // RunCompletionAction=false 无须执行端的原完成动作或 BGI；沿原结清退出即可。
            Completion = new("old-completion", "CompletionAction", roundId, RunCompletionAction: false),
            Policy = new() { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskName = "不应自动启动" }
        };
        var apply = typeof(MainViewModel).GetMethod("ApplyPurchaseCompletionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)apply.Invoke(vm, [new SignalRClient(), state])!;
        Assert.Null(state.Completion);
        Assert.Equal(0, state.OnlineGeneration);
        Assert.Equal("old-batch", state.CompletedBatchId);
        Assert.Null(intent.ArmedOnlineGeneration);
        Assert.Contains("old-completion", state.PendingAcks());
    }

    [Fact]
    public async Task ManualConfirmationPullIsDirectedAndOptionalAndUnknownTodayRouteDoesNotChangeBinding()
    {
        var (vm, config) = Fixture();
        var profile = config.ActiveRoomProfile!;
        profile.ArtifactsPurchaseGroup = "本房原团购组";
        config.OnlineHoeingGroupNames = [profile.ArtifactsPurchaseGroup];
        config.OnlineHoeingGroupTypes = ["group"];
        config.OnlineHoeingCompletionPolicy = "resume";
        profile.ArtifactsPurchaseWaitingTask = new() { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskName = "原等待任务" };
        var original = JsonSerializer.Serialize(config);
        var target = MemberBindingTarget.ForExecutor(config) with { ProfileId = "" };
        var requests = new List<RemoteCommand>();
        TaskPolicySyncService sync = null!;
        sync = new(async request =>
        {
            requests.Add(request);
            var reply = await vm.HandleTaskPolicyPullAsync(request);
            Assert.NotNull(reply);
            Assert.True(sync.TryComplete(request.CommandId, reply));
            return true;
        }, () => "controller", () => "监控端");
        var normal = Assert.IsType<Dictionary<string, string>>(await sync.PullMemberAsync(target.Uid, target));
        Assert.False(normal.ContainsKey(TaskPolicySyncService.PurchaseBulkRouteField));
        Assert.False(requests[0].Params!.ContainsKey(TaskPolicySyncService.ReadPurchaseBulkRouteField));
        var result = Assert.IsType<Dictionary<string, string>>(await sync.PullMemberAsync(target.Uid, target, readPurchaseBulkRoute: true));
        Assert.Equal("true", requests[1].Params![TaskPolicySyncService.ReadPurchaseBulkRouteField]);
        Assert.Equal(target.Uid, Assert.Single(requests[1].Target!));
        Assert.False(requests[1].Params!.ContainsKey("ensureBgiReady"));
        Assert.Equal("无法判定", ArtifactsPurchaseBinding.BulkRouteText(result[TaskPolicySyncService.PurchaseBulkRouteField]));
        Assert.Equal("收尾额外A", ArtifactsPurchaseBinding.BulkRouteText("A"));
        Assert.Equal("收尾额外B", ArtifactsPurchaseBinding.BulkRouteText("B"));
        Assert.Equal(profile.ArtifactsPurchaseGroup, result["artifactsPurchaseGroup"]);
        Assert.Equal("恢复原任务", result[TaskPolicySyncService.PurchaseCompletionDescriptionField]);
        Assert.Equal("原等待任务", JsonSerializer.Deserialize<TaskConflictPolicySettings>(result[TaskPolicySyncService.PurchaseWaitingTaskField])!.SpecifiedTaskName);
        Assert.Equal(original, JsonSerializer.Serialize(config));
    }
}
