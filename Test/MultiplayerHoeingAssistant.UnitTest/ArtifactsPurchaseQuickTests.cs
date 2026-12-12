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
        Assert.Equal("狗粮团购 · 待同步", restarted.ArtifactsPurchaseSummary);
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
        Assert.True(MainViewModel.ShouldFinishPurchaseInstruction(occupied, purchaseWaiting: false));
        state.WaitingLaunch = Task.FromResult(MainViewModel.ShouldFinishPurchaseInstruction(occupied, purchaseWaiting: true));
        await (Task)advance.Invoke(vm, [state])!;
        Assert.Equal(instruction, state.Waiting);
        Assert.Empty(state.PendingAcks());

        state.WaitingLaunch = Task.FromResult(MainViewModel.ShouldFinishPurchaseInstruction(new() { Status = "success" }, true));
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
    [InlineData(true)]
    [InlineData(false)]
    public void CompletedHolderCanRearmNextBatchAfterAutomaticButNotManualOffline(bool automatic)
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
        int Poll(string batch) => (int)rearm.Invoke(vm, [state,
            new PurchaseSyncReply(true, Settings, new(batch, null, false, []), [], [])])!;
        Assert.Equal(0, Poll("first"));
        Assert.Equal(automatic, Poll("second") > 0);
        Assert.Equal(0, Poll("second"));
    }

    [Fact]
    public void ResetReconcilesMissingHolderReleaseOnlyForTheOriginalRoundAfterGameExit()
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
            [new("holder-1", "holder", "Releasing"), new("holder-2", "holder", "Releasing")], CurrentRoundId: "batch:1");
        var reply = new PurchaseSyncReply(true, Settings, view, [], []);
        var rearm = typeof(MainViewModel).GetMethod("TryAutoOnlinePurchaseHolder", flags)!;
        int Poll() => (int)rearm.Invoke(vm, [state, reply])!;
        var events = new List<PurchaseEvent>();
        Publish(vm, reply);
        Assert.False(vm.AppendResetHolderRelease(state, events, () => false)); // 重置还未成功。
        typeof(MainViewModel).GetMethod("QueuePurchaseHolderOnlineAfterReset", flags)!.Invoke(vm, [reset]);
        Assert.False(vm.AppendResetHolderRelease(state, events, () => true));
        Assert.False(vm.AppendResetHolderRelease(state, events, () => throw new InvalidOperationException()));
        Assert.Equal(0, Poll());
        Publish(vm, reply with { View = view with { CurrentRoundId = "batch:2" } });
        Assert.False(vm.AppendResetHolderRelease(state, events, () => false));
        Publish(vm, reply with { View = view with { Members = [new("holder-1", "holder", "Positioned"), view.Members[1]] } });
        Assert.False(vm.AppendResetHolderRelease(state, events, () => false));
        Assert.Empty(events);
        Publish(vm, reply);
        Assert.True(vm.AppendResetHolderRelease(state, events, () => false));
        Assert.All(events, e => Assert.Equal("batch:1", e.RoundId));
        Assert.Collection(events, e => Assert.Equal(PurchasePhase.Released, e.Report?.Phase), e => Assert.Equal("groupCancelled", e.Kind));
        Assert.Equal(0, Poll()); // 回执丢失，下一次仍能补报。
        Assert.True(vm.AppendResetHolderRelease(state, [], () => false));
        reply = reply with { View = view with { Members = [new("holder-1", "holder", "Released"), view.Members[1]] } };
        Publish(vm, reply);
        Assert.False(vm.AppendResetHolderRelease(state, [], () => false));
        Assert.True(Poll() > 0);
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
