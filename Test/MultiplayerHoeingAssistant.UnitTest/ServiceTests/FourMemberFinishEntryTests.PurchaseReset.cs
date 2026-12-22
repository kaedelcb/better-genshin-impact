using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PurchaseResetDialogSelectsOnlyTheConfirmedRole(bool observer)
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync("purchase-reset-scope-" + observer);
            var room = new RecoveryRoom(server.Url, "100000076", "100000077");
            await using var owner = new SignalRClient();
            var ownerUid = observer ? room.Holders[0] : room.Other;
            await room.JoinAsync(owner, ownerUid);
            await room.ConfigureAsync(owner);
            var arranged = observer ? room.Other : room.Main;
            await using (var prior = new SignalRClient())
            {
                await room.JoinAsync(prior, arranged);
                var accepted = await owner.RequestManualArtifactsPurchaseAsync(new(room.Code, [arranged]));
                Assert.True(accepted?.Accepted, accepted?.Reason + "\n" + server.Output);
                Assert.Contains((await room.ReadAsync(prior)).Instructions, i => i.Kind == "ManualOnline");
            }
            await room.WaitForDisconnectAsync(owner, arranged);
            await using var onlineTarget = new SignalRClient();
            var onlineUid = observer ? room.Main : room.Holders[1];
            await room.JoinAsync(onlineTarget, onlineUid);
            var delivered = new TaskCompletionSource<RemoteCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
            onlineTarget.OnRemoteCommand += command =>
            {
                if (command.Cmd == "reset_state") delivered.TrySetResult(command);
            };
            var vm = room.CreateAssistant(observer);
            var app = Application.Current;
            var previous = app.MainWindow;
            var window = new Window { Width = 150, Height = 100, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
            app.MainWindow = window;
            window.Show();
            Window? dialog = null;
            try
            {
                var client = await ConnectProductionClientAsync(vm);
                if (observer) await (Task)Call(vm, "RefreshPurchaseMonitorRoomAsync", client, true)!;
                else Call(vm, "PublishPurchaseRoom", await room.ReadAsync(client));
                await (Task)Call(vm, "RefreshAssistantRoomSnapshotAsync", client)!;
                var card = vm.Members.Single(m => m.PlayerUid == ownerUid);
                var execution = app.Dispatcher.InvokeAsync<Task>(() => (Task)Call(vm, "ResetStateAsync", card)!).Task.Unwrap();
                await WaitAsync(() => (dialog = app.Windows.Cast<Window>().FirstOrDefault(w => w.Title == "重置状态")) != null || execution.IsCompleted,
                    () => vm.CommandLogsText + server.Output);
                Assert.NotNull(dialog);
                var group = ((Grid)dialog.Content).Children.OfType<StackPanel>().Single(p => p.Children.OfType<RadioButton>().Any());
                var choices = group.Children.OfType<RadioButton>().ToArray();
                Assert.Equal(4, choices.Length);
                Assert.True(choices[0].IsChecked);
                Assert.Contains("4 人", choices[1].Content.ToString());
                Assert.Contains("3 人", choices[2].Content.ToString());
                Assert.Contains("7 人", choices[3].Content.ToString());
                choices[observer ? 1 : 2].IsChecked = true;
                var buttons = ((Grid)dialog.Content).Children.OfType<StackPanel>().SelectMany(p => p.Children.OfType<Button>());
                buttons.Single(b => Equals(b.Content, "确定")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var command = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(onlineUid, Assert.Single(command.Target));
                Assert.Contains((await room.ReadAsync(onlineTarget)).Instructions, i => i.Kind == "ResetLocal" && i.Id == command.CommandId);
                await room.SyncAsync(onlineTarget, new(room.Code, true, false, 0, Acknowledged: [command.CommandId], RecoveryVersion: 1));
                await onlineTarget.SendRemoteCommandAsync(new RemoteCommand
                {
                    RoomCode = room.Code, Cmd = "ack", SenderUid = onlineUid, Target = [command.SenderUid], CommandId = command.CommandId,
                    Params = new() { ["status"] = "success", ["message"] = "隔离模拟本机复位完成" }
                });
                await execution.WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Contains("在线远端已复位", vm.CommandLogsText);
                Assert.DoesNotContain((await room.ReadAsync(owner)).Instructions, i => i.Kind == "ResetLocal");
                await using var peer = new SignalRClient();
                if (observer)
                {
                    await room.JoinAsync(peer, arranged);
                    Assert.Contains((await room.ReadAsync(peer)).Instructions, i => i.Kind == "ResetLocal");
                    Assert.Null(Call(vm, "GetPurchaseState", false));
                    await (Task)Call(vm, "GoStandaloneAsync", "隔离测试断开监控连接")!;
                    Assert.False(vm.IsConnected);
                    await (Task)Call(vm, "ResetStateAsync", card)!;
                    Assert.Contains("监控端未连接目标团购房", vm.CommandLogsText);
                    Assert.Null(Call(vm, "GetPurchaseState", false));
                }
                else
                {
                    await room.JoinAsync(peer, room.Holders[0]);
                    Assert.Contains((await room.ReadAsync(peer)).Instructions, i => i.Kind == "ResetLocal");
                    var own = await room.ReadAsync(client);
                    Assert.Contains(own.Instructions, i => i.Kind == "ManualOnline");
                    Assert.DoesNotContain(own.Instructions, i => i.Kind == "ResetLocal");
                    Assert.DoesNotContain("本机复位结果", vm.CommandLogsText);
                    Assert.Null(((ArtifactsPurchaseLocalState?)Call(vm, "GetPurchaseState", false))?.ResetRecovery);
                }
            }
            finally
            {
                if (dialog?.IsVisible == true) dialog.Close();
                await DisposeRecoveryAssistantAsync(vm);
                app.MainWindow = previous;
                window.Close();
            }
        });

    [Theory]
    [InlineData(4, 1, 1)]
    [InlineData(5, 2, 1)]
    [InlineData(6, 1, 2)]
    [InlineData(7, 4, 2)]
    [InlineData(8, 2, 5)]
    [InlineData(16, 4, 4)]
    public Task PurchaseRoomEditorReadsAndSavesVariableRoles(int total, int initialMains, int savedMains)
        => RunInIsolatedApplicationAsync(() =>
        {
            var app = System.Windows.Application.Current;
            var oldResources = app.Resources;
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "MultiplayerHoeingAssistant", "App.xaml"))) root = root.Parent;
            var source = System.Xml.Linq.XDocument.Load(Path.Combine(root!.FullName, "MultiplayerHoeingAssistant", "App.xaml"));
            System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = new System.Xml.Linq.XElement(ns + "ResourceDictionary",
                new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
                source.Root!.Element(ns + "Application.Resources")!.Elements());
            var uids = Enumerable.Range(1, total).Select(i => (100000000 + i).ToString()).ToList();
            var room = new AssistantRoomProfile { Id = "pool", Name = "并行团购", RoomCode = "BUY001", ServerUrl = "https://rooms.example.test",
                Password = "fixture", RoomType = "purchase", TeamUids = uids };
            Views.AssistantRoomDraft? saved = null;
            Views.AssistantRoomProfilesWindow? dialog = null;
            try
            {
                app.Resources = (System.Windows.ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
                dialog = new([room], room.Id, () => room.Id, room.ServerUrl, uids[0],
                    (selected, draft, _) => { saved = draft; return Task.FromResult((selected!, (string?)null)); },
                    _ => throw new InvalidOperationException(), null, null,
                    readNicknames: (_, code, _, _) => Task.FromResult(new OwnedAssistantRoom(code, false,
                        uids.Select(u => new OwnedAssistantRoomMember(u, u)).ToArray(), RoomType: "purchase",
                        SupportsPurchaseSettings: true, PurchaseSettings: new(uids.Skip(initialMains).ToList()))))
                    { ShowActivated = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
                dialog.Show();
                ((TabItem)dialog.FindName("PurchaseTab")).IsSelected = true;
                dialog.UpdateLayout();
                var pool = (System.Windows.Controls.WrapPanel)dialog.FindName("PurchasePool");
                var boxes = pool.Children.OfType<System.Windows.Controls.CheckBox>().ToArray();
                Assert.Equal(total, boxes.Length);
                static IEnumerable<TextBlock> Labels(DependencyObject node)
                {
                    if (node is TextBlock text) yield return text;
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                        foreach (var child in Labels(VisualTreeHelper.GetChild(node, i))) yield return child;
                }
                var ink = (SolidColorBrush)dialog.FindResource("RoomInk");
                foreach (var box in boxes)
                {
                    var label = Assert.Single(Labels(box));
                    Assert.Equal(box.Content, label.Text);
                    Assert.Equal(ink.Color, Assert.IsType<SolidColorBrush>(label.Foreground).Color);
                }
                Assert.Equal(uids.Skip(initialMains), boxes.Where(c => c.IsChecked == true).Select(c => (string)c.Content));
                var save = (System.Windows.Controls.Button)dialog.FindName("SaveProfileButton");
                void Save() => save.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                foreach (var box in boxes) box.IsChecked = true;
                Save();
                Assert.Null(saved);
                foreach (var box in boxes.Skip(2)) box.IsChecked = false;
                Save();
                Assert.Null(saved);
                foreach (var (box, i) in boxes.Select((box, i) => (box, i))) box.IsChecked = i < total - savedMains;
                Save();
                Assert.Equal(uids.Take(total - savedMains), saved!.PurchaseSettings!.HolderUids);
            }
            finally { dialog?.Close(); app.Resources = oldResources; }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task PartialPurchaseKeepsRouteReasonOnCardAndCountsItInHeader(bool observer, bool connected)
        => RunInIsolatedApplicationAsync(() =>
        {
            List<string> uids = ["100000001", "100000002", "100000003", "100000004"];
            var room = new AssistantRoomProfile { Id = "buy", RoomCode = Guid.NewGuid().ToString("N"), TeamUids = uids };
            var config = new AssistConfig { ObserverMode = observer, TeamUids = uids, RoomProfiles = [room],
                ActiveRoomProfileId = room.Id, ViewedRoomProfileId = room.Id, ServerUrl = "https://rooms.example.test" };
            var vm = new MainViewModel { RoomCode = room.RoomCode, IsConnected = connected };
            Set(vm, "_config", config);
            foreach (var uid in uids) vm.Members.Add(new MemberViewModel { PlayerUid = uid });
            var window = new Views.MainWindow(vm) { ShowActivated = false, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
            try
            {
                window.Show();
                var cards = (ItemsControl)window.FindName("DisplayedMembersControl");
                var counts = (TextBlock)window.FindName("PurchaseHeaderCounts");
                void Sync(string uid, string state, string? reason)
                {
                    var view = new PurchaseRoomView("batch", null, true, [new(uid, "main", state, reason)]);
                    Call(vm, "PublishPurchaseRoom", new PurchaseSyncReply(true, new(uids.Skip(1).ToList()), view, [], []));
                    window.UpdateLayout();
                }
                static IEnumerable<TextBlock> Labels(DependencyObject node)
                {
                    if (node is TextBlock label) yield return label;
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                        foreach (var child in Labels(VisualTreeHelper.GetChild(node, i))) yield return child;
                }
                const string expected = "踏鞴砂① 第1段：低血量回神像，回血后未重跑本段";
                Sync(uids[0], "Partial", "踏鞴砂/前执行/305【收尾】稻妻-踏鞴砂①-10.json：第 1 段：回血完成后重试路线-1");
                Assert.Contains(Labels(cards), t => t.IsVisible && t.Text == "部分完成 · " + expected);
                Assert.True(counts.IsVisible);
                Assert.Equal("异常 1", counts.Text);
                Assert.DoesNotContain(expected, vm.ArtifactsPurchaseSummary);
                Sync(uids[1], "Succeeded", null);
                Assert.DoesNotContain(Labels(cards), t => t.Text.Contains(expected));
                Assert.Empty(counts.Text);
                Assert.Equal("已完成", vm.Members.Single(m => m.PlayerUid == uids[1]).ArtifactsPurchaseStatus);
            }
            finally { window.Close(); vm.Shutdown(); }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task PurchaseDebugIndicatorFollowsRoomWithoutMovingCards(bool observer, bool connected)
        => RunInIsolatedApplicationAsync(() =>
        {
            List<string> uids = ["100000001", "100000002", "100000003", "100000004"];
            var room = new AssistantRoomProfile { Id = "buy", RoomCode = Guid.NewGuid().ToString("N"), TeamUids = uids };
            var other = new AssistantRoomProfile { Id = "other", RoomCode = "OTHER" };
            var config = new AssistConfig { ObserverMode = observer, ServerUrl = "https://rooms.example.test", TeamUids = uids,
                RoomProfiles = [room, other], ActiveRoomProfileId = room.Id, ViewedRoomProfileId = room.Id };
            var vm = new MainViewModel { RoomCode = room.RoomCode, IsConnected = connected };
            Set(vm, "_config", config);
            foreach (var uid in uids) vm.Members.Add(new MemberViewModel { PlayerUid = uid });
            var window = new Views.MainWindow(vm) { ShowActivated = false, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
            try
            {
                window.Show();
                var badge = (StackPanel)window.FindName("PurchaseDebugIndicator");
                var cards = (ItemsControl)window.FindName("DisplayedMembersControl");
                var list = (ScrollViewer)cards.Parent;
                void Sync(bool? enabled)
                {
                    Call(vm, "PublishPurchaseRoom", new PurchaseSyncReply(true, new(uids.Skip(1).ToList(), ShortRouteMode: enabled), null, [], []));
                    window.UpdateLayout();
                }
                Sync(false);
                Assert.False(badge.IsVisible);
                Assert.Equal(4, cards.Items.Count);
                var size = list.RenderSize;
                Sync(true);
                Assert.True(badge.IsVisible);
                Assert.Equal(size, list.RenderSize);
                config.ViewedRoomProfileId = other.Id;
                vm.RebuildDisplayedMembers();
                Assert.False(badge.IsVisible);
                config.ViewedRoomProfileId = AssistConfig.AllRoomsViewId;
                vm.RebuildDisplayedMembers();
                Assert.True(badge.IsVisible);
                Sync(false);
                Assert.False(badge.IsVisible);
                Sync(true);
                Sync(null);
                Assert.False(badge.IsVisible);
            }
            finally { window.Close(); vm.Shutdown(); }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, true, true, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(false, true, true, true, false)]
    [InlineData(false, true, true, true, true)]
    [InlineData(false, true, false, true, false)]
    [InlineData(false, true, true, false, false)]
    public Task RoomResetRegistersOnlyAfterSuccessfulReset(bool potRoom, bool remote, bool onlineAfterReset, bool resetSucceeds, bool clearDuringReset)
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync(potRoom ? "pot-reset-online" : "hoeing-reset-online");
            var roomType = potRoom ? ControlRoomType.Pot : ControlRoomType.Hoeing;
            const string uid = "100000031", holder = "100000032", password = "pot-reset-fixture";
            List<string> roster = [uid, holder];
            string code;
            await using (var gateway = new MultiplayerHoeingAssistant.Services.Gateway.MhaGatewayClient())
            {
                await gateway.ConnectAsync(server.Url, true, useUnifiedRoomServer: false);
                var created = await gateway.InvokeCommandAsync("control.createRoom", new
                {
                    password, playerUid = uid, allowedUids = roster, roomType,
                    gameNicknames = new Dictionary<string, string> { [uid] = "主号", [holder] = "小号" }
                });
                Assert.True(created.Payload?["success"]?.GetValue<bool>() == true);
                code = created.Payload!["roomCode"]!.GetValue<string>();
            }
            if (potRoom)
                await AssistantRoomOwnership.SavePotSettingsAsync(server.Url, uid, code, password, true,
                    new PotRoomSettings([holder], false, true), () => { });
            var room = new AssistantRoomProfile
            {
                Id = Guid.NewGuid().ToString("N"), Name = potRoom ? "罐子" : "锄地", ServerUrl = server.Url,
                RoomCode = code, TeamUids = roster, Password = password, RoomType = roomType, ExpectedHoeingPlayers = 2
            };
            var config = new AssistConfig
            {
                ServerUrl = server.Url, PlayerUid = uid, PlayerName = "主号", BgiPath = Environment.ProcessPath!,
                ClientInstanceId = Guid.NewGuid().ToString("N"), BypassSystemProxy = true, DisclaimerAccepted = true,
                RoomProfiles = [room], ActiveRoomProfileId = room.Id
            };
            room.ApplyTo(config);
            await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true };
            var oldExt = BgiExternalClient.PipeNameOverrideForTest;
            var oldIpc = IpcClient.PipeNameOverrideForTest;
            pipe.Start();
            BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = pipe.PipeName;
            using var ext = new BgiExternalClient();
            var vm = new MainViewModel();
            var root = Path.Combine(AssistantDataDirectory.Root, config.ClientInstanceId);
            var host = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
                () => ext, null, null, () => (true, null), admissionWired: true, admissionSeams: new() { Occupied = false });
            var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowReset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Assert.Equal(BgiExternalLinkState.Ready, await ext.StartAsync());
                await ext.SubscribeAsync([]);
                var epoch = ext.ServerEpoch!;
                var executor = new CommandExecutor(null!, config.BgiPath, () => ext)
                {
                    ResetProcessOverrideForTest = async () =>
                    {
                        resetEntered.TrySetResult();
                        await allowReset.Task;
                        return resetSucceeds;
                    },
                    ResetReadyTimeoutForTest = TimeSpan.FromSeconds(2),
                    ResetStatusQueryOverrideForTest = _ => Task.FromResult<IpcResponse?>(new()
                    {
                        Success = true, Data = JsonSerializer.Serialize(new
                        {
                            executionIdle = true, running = false, slotOccupied = false, takeoverActive = false,
                            hasSuspendedTaskContext = false, queueDepth = 0, currentTaskHandle = (string?)null,
                            onlineGeneration = 0, bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc }
                        })
                    })
                };
                executor.SeedTakeoverStateForTest("old-ticket", new() { ProcessId = epoch.ProcessId, StartTicksUtc = epoch.StartTicksUtc - 1 });
                Set(vm, "_config", config);
                Set(vm, "_configManager", new AssistConfigManager());
                Set(vm, "_reportStatusRunning", 1);
                Set(vm, "_externalClient", ext);
                Set(vm, "_taskCenterHost", host);
                Set(vm, "_commandExecutor", executor);
                vm.RoomCode = code;
                var local = await ConnectProductionClientAsync(vm);
                StopFixtureTimers(vm);
                await using var monitor = new SignalRClient();
                await monitor.ConnectAsync(server.Url, code, password, uid, "监控", roster, isRemote: true,
                    clientInstanceId: Guid.NewGuid().ToString("N"), bypassSystemProxy: true);
                var resetId = "reset_" + Guid.NewGuid().ToString("N");
                var grant = await (remote ? monitor : local).ResetCoordinatedBatchAsync(resetId, [uid], onlineAfterReset: onlineAfterReset);
                Assert.Equal(onlineAfterReset, grant.OnlineAfterReset);
                Task<CommandResult>? localResult = null;
                var ack = new TaskCompletionSource<RemoteCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (remote)
                {
                    monitor.OnRemoteCommand += command =>
                    {
                        if (command.Cmd == "ack" && command.CommandId == resetId) ack.TrySetResult(command);
                    };
                    await monitor.SendRemoteCommandAsync(new RemoteCommand
                    {
                        Cmd = "reset_state", CommandId = resetId, Target = [uid], SenderUid = uid,
                        Params = new() { ["resetId"] = resetId, ["generation"] = grant.Generation }
                    });
                }
                else localResult = (Task<CommandResult>)Call(vm, "RequestLocalExecutionResetAsync",
                    resetId, "", grant.Generation, false, false, Stopwatch.GetTimestamp(), false, onlineAfterReset)!;
                await resetEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                async Task<bool> IsRegistered() => potRoom
                    ? (await monitor.SyncPotAsync(new(code), deadline.Token))!.View!.Active
                    : (await monitor.ReadRoomSnapshotAsync(deadline.Token))!.Players!.Single(p => p.PlayerUid == uid).OnlineReady;
                Assert.False(await IsRegistered());
                if (clearDuringReset) await (Task)Call(vm, "ClearLocalOnline", false)!;
                allowReset.TrySetResult();
                var status = remote ? (await ack.Task.WaitAsync(deadline.Token)).Params!["status"].ToString()
                    : (await localResult!.WaitAsync(deadline.Token)).Status;
                Assert.Equal(resetSucceeds, status == "success");
                if (onlineAfterReset && resetSucceeds && !clearDuringReset)
                {
                    while (!await IsRegistered()) await Task.Delay(100, deadline.Token);
                }
                else
                {
                    Assert.False(await IsRegistered());
                    Assert.False(vm.CommandLogsText.Contains("状态重置完成，正在重新上线"));
                }
            }
            finally
            {
                allowReset.TrySetResult();
                Set(vm, "_disposing", true);
                StopFixtureTimers(vm);
                try
                {
                    await host.ShutdownAsync();
                    if (CurrentClient(vm) is { } client) await client.DisposeAsync();
                }
                finally { BgiExternalClient.PipeNameOverrideForTest = oldExt; IpcClient.PipeNameOverrideForTest = oldIpc; }
            }
        });

    // 真实协调服务、生产登录与重置轮询。只有 BGI 进程重建和状态读取走隔离管道替身。
    [Theory]
    [InlineData(false, false, false, "solo", false)]
    [InlineData(true, false, false, "solo", false)]
    [InlineData(false, true, false, "multi", false)]
    [InlineData(false, true, true, "multi", false)]
    [InlineData(false, false, false, "retry", false)]
    [InlineData(false, true, true, "unknown", false)]
    [InlineData(false, false, false, "stop", false)]
    [InlineData(false, false, false, "no-game", false)]
    [InlineData(false, true, true, "multi", true)]
    [InlineData(true, false, true, "retry", true)]
    [InlineData(false, false, true, "stop", true)]
    public Task PurchaseResetConfirmsSoloThroughTheRealRoom(bool delayedReadiness, bool liveMonitor, bool main, string world, bool onlineAfterReset)
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync("purchase-reset-" + delayedReadiness);
            List<string> roster = ["100000031", "100000032", "100000033", "100000034", "100000035", "100000036", "100000037"];
            var uid = main ? roster[2] : roster[4];
            var room = new AssistantRoomProfile
            {
                Id = Guid.NewGuid().ToString("N"), Name = "团购复位", ServerUrl = server.Url,
                RoomCode = AssistConfig.GenerateLegacyRoomCode(roster), TeamUids = roster,
                Password = "purchase-reset-fixture", ArtifactsPurchaseGroup = "团购配置组",
                OnlineHoeingGroupNames = ["团购配置组"], OnlineHoeingGroupTypes = ["group"]
            };
            var config = new AssistConfig
            {
                ServerUrl = server.Url, PlayerUid = uid, PlayerName = "占位复位", BgiPath = Environment.ProcessPath!,
                ClientInstanceId = Guid.NewGuid().ToString("N"), BypassSystemProxy = true, DisclaimerAccepted = true,
                RoomProfiles = [room], ActiveRoomProfileId = room.Id
            };
            room.ApplyTo(config);
            await using var owner = new SignalRClient();
            await owner.ConnectAsync(server.Url, room.RoomCode, room.Password, roster[0], "房主", roster,
                clientInstanceId: Guid.NewGuid().ToString("N"), bypassSystemProxy: true);
            var settings = new PurchaseRoomSettings(roster.Skip(4).ToList());
            var first = await owner.SyncArtifactsPurchaseAsync(new(room.RoomCode, true, false, 0, Settings: settings));
            Assert.True(first?.IsPurchaseRoom, server.Output);
            var resetId = "reset_" + Guid.NewGuid().ToString("N");
            await using var monitor = new SignalRClient();
            if (!liveMonitor) await owner.ResetCoordinatedBatchAsync(resetId, [uid], onlineAfterReset: onlineAfterReset); // 小号离线，从同步收到重置。
            else await Assert.ThrowsAsync<InvalidOperationException>(() => monitor.ResetCoordinatedBatchAsync(resetId, [uid]));

            await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true };
            var previousExt = BgiExternalClient.PipeNameOverrideForTest;
            var previousIpc = IpcClient.PipeNameOverrideForTest;
            pipe.Start();
            BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = pipe.PipeName;
            using var ext = new BgiExternalClient();
            var vm = new MainViewModel();
            var root = Path.Combine(AssistantDataDirectory.Root, config.ClientInstanceId);
            var host = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
                () => ext, null, null, () => (true, null), admissionWired: true, admissionSeams: new() { Occupied = false });
            try
            {
                Assert.Equal(BgiExternalLinkState.Ready, await ext.StartAsync());
                await ext.SubscribeAsync([]);
                var epoch = ext.ServerEpoch!;
                var restarts = 0;
                var ready = !delayedReadiness;
                var solo = world == "solo";
                // 无游戏分支仍采用真实进程探测；如实际有游戏，管道替身继续模拟退队，绝不操作真实游戏。
                var absent = world == "no-game" && !StartupFlowRunner.IsGameRunning(strict: true, includeCloud: true);
                var allowRelease = world is not ("retry" or "stop");
                var stopped = false;
                pipe.BodyForTest = (op, _) => op switch
                {
                    "ext.artifactsGroupPurchasing.solo" => (true, null, null, new
                    {
                        solo = (world is "unknown" or "no-game") && !Volatile.Read(ref solo) ? (bool?)null : Volatile.Read(ref solo),
                        liveGameWindow = world != "no-game", verifiedRelease = true
                    }),
                    "ext.artifactsGroupPurchasing.releaseAfterManualAction" => Volatile.Read(ref allowRelease)
                        ? (true, null, null, new { solo = Volatile.Read(ref solo) || SetSolo() })
                        : world == "retry" ? (true, null, null, new { solo = false })
                        : (false, "holder_release_pending", "隔离模拟尚未退队", null),
                    "ext.execution.manualStopFence" when Volatile.Read(ref stopped) => (true, null, null, new
                    {
                        bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                        stopVersion = 1L, monotonicFrequency = Stopwatch.Frequency, lastManualStopTimestamp = Stopwatch.GetTimestamp()
                    }),
                    _ => null
                };
                bool SetSolo() { Volatile.Write(ref solo, true); return true; }
                var executor = new CommandExecutor(null!, config.BgiPath, () => ext)
                {
                    ResetProcessOverrideForTest = () => Task.FromResult(Interlocked.Increment(ref restarts) == 1),
                    ResetReadyTimeoutForTest = TimeSpan.FromMilliseconds(120),
                    ResetStatusQueryOverrideForTest = _ => Task.FromResult<IpcResponse?>(Volatile.Read(ref ready) ? new()
                    {
                        Success = true, Data = JsonSerializer.Serialize(new
                        {
                            executionIdle = true, running = false, slotOccupied = false, takeoverActive = false,
                            hasSuspendedTaskContext = false, queueDepth = 0, currentTaskHandle = (string?)null,
                            onlineGeneration = 0, bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc }
                        })
                    } : null)
                };
                executor.SeedTakeoverStateForTest("old-ticket", new() { ProcessId = epoch.ProcessId, StartTicksUtc = epoch.StartTicksUtc - 1 });
                Set(vm, "_config", config);
                Set(vm, "_configManager", new AssistConfigManager());
                Set(vm, "_reportStatusRunning", 1);
                Set(vm, "_externalClient", ext);
                Set(vm, "_taskCenterHost", host);
                Set(vm, "_commandExecutor", executor);
                vm.RoomCode = room.RoomCode;
                var state = new ArtifactsPurchaseLocalState
                {
                    Identity = (string)Call(vm, "PurchaseIdentity")!, OnlineGeneration = 0, LastGeneration = 17,
                    Revoked = true, IsPurchaseRoom = true, Ticket = "old-ticket", SendGateClosed = true
                };
                if (liveMonitor)
                {
                    // 清除上线后重开助手，旧系统的计时值远大于本次启动的读数。
                    state.LastPurchaseResetId = "prior-boot";
                    state.LastPurchaseResetTimestamp = long.MaxValue;
                    Assert.True(state.Save());
                    state = ArtifactsPurchaseLocalState.Load(state.Identity);
                    Assert.True(state.Revoked);
                }
                Set(vm, "_purchaseState", state);
                var client = await ConnectProductionClientAsync(vm);
                Task Poll() => (Task)Call(vm, "PollArtifactsPurchaseRoomAsync", client, null!)!;
                string Diagnostics() => vm.CommandLogsText + "\n" + server.Output;
                if (liveMonitor)
                {
                    await monitor.ConnectAsync(server.Url, room.RoomCode, room.Password, roster[1], "监控", roster,
                        isRemote: true, clientInstanceId: Guid.NewGuid().ToString("N"), bypassSystemProxy: true);
                    var ack = new TaskCompletionSource<RemoteCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
                    monitor.OnRemoteCommand += command =>
                    {
                        if (command.Cmd == "ack" && command.CommandId == resetId) ack.TrySetResult(command);
                    };
                    Assert.Equal(0, restarts);
                    var grant = await monitor.ResetCoordinatedBatchAsync(resetId, [uid], onlineAfterReset: onlineAfterReset);
                    Assert.Equal(onlineAfterReset, grant.OnlineAfterReset);
                    await monitor.SendRemoteCommandAsync(new RemoteCommand
                    {
                        Cmd = "reset_state", CommandId = resetId, Target = [uid], SenderUid = roster[1],
                        Params = new() { ["resetId"] = resetId, ["generation"] = grant.Generation, ["batchId"] = grant.BatchId ?? "" }
                    });
                    var receipt = await ack.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.Equal(uid, receipt.SenderUid);
                    Assert.True(receipt.Params!["status"].ToString() == "success", receipt.Params["message"] + "\n" + Diagnostics());
                }
                await Poll();
                if (delayedReadiness)
                {
                    await WaitAsync(() => state.ResetRecovery?.BgiRebuilt == true, Diagnostics);
                    Assert.False(state.RearmHolderAfterReset);
                    Assert.False(state.IsHandled(resetId));
                    Volatile.Write(ref ready, true);
                }
                if (world is "retry" or "stop")
                {
                    await WaitAsync(() => state.ResetRecovery?.WorldCleanupBaseline != null
                        && pipe.CountOf("ext.artifactsGroupPurchasing.releaseAfterManualAction") > 0, Diagnostics);
                    Assert.False(state.IsHandled(resetId));
                    Assert.False(state.RearmHolderAfterReset);
                    Assert.Null(state.CompletedPurchaseResetId);
                    Assert.NotNull(ArtifactsPurchaseLocalState.Load(state.Identity).ResetRecovery?.WorldCleanupBaseline);
                    await WaitAsync(() => vm.CommandLogsText.Contains("游戏退队待确认"), Diagnostics);
                    if (world == "stop")
                    {
                        Volatile.Write(ref stopped, true);
                        await WaitAsync(() => state.IsHandled(resetId) && state.ResetRecovery == null, Diagnostics);
                        Assert.Null(state.CompletedPurchaseResetId);
                        Assert.False(state.RearmHolderAfterReset);
                        Assert.True(state.Revoked);
                        Assert.False(Volatile.Read(ref solo));
                        Assert.Equal(1, restarts);
                        return;
                    }
                    Volatile.Write(ref allowRelease, true);
                }
                var expectOnline = !main || onlineAfterReset;
                await WaitAsync(() => state.IsHandled(resetId) && (!expectOnline || state.OnlineGeneration > 17), Diagnostics);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (true)
                {
                    await Poll();
                    var snapshot = await owner.ReadRoomSnapshotAsync(deadline.Token);
                    var purchase = await owner.SyncArtifactsPurchaseAsync(new(room.RoomCode, true, false, 0), deadline.Token);
                    var online = snapshot?.Players?.SingleOrDefault(p => p.PlayerUid == uid)?.OnlineReady;
                    var member = purchase?.View?.Members.SingleOrDefault(m => m.Uid == uid);
                    if (!expectOnline ? online == false && member?.Registered == false : online == true && member?.Registered == true) break;
                    await Task.Delay(100, deadline.Token);
                }
                Assert.Equal(!absent, Volatile.Read(ref solo));
                Assert.Contains(absent ? "游戏未运行，无需退队" : "已确认回到单人世界", vm.CommandLogsText);
                var releases = pipe.Received.Where(m => m.Operation == "ext.artifactsGroupPurchasing.releaseAfterManualAction").ToArray();
                if (world == "solo" || absent) Assert.Empty(releases);
                else
                {
                    Assert.NotEmpty(releases);
                    if (world == "retry") Assert.True(releases.Length >= 2);
                    foreach (var release in releases)
                    {
                        var payload = release.Data!.Value;
                        Assert.Equal(uid, payload.GetProperty("uid").GetString());
                        Assert.Equal(epoch.ProcessId, payload.GetProperty("bgiEpoch").GetProperty("processId").GetInt32());
                        Assert.Equal(epoch.StartTicksUtc, payload.GetProperty("bgiEpoch").GetProperty("startTicksUtc").GetInt64());
                        Assert.Equal(0L, payload.GetProperty("expectedStopVersion").GetInt64());
                    }
                }
                var before = state.OnlineGeneration;
                var duplicate = await (Task<CommandResult>)Call(vm, "ResetLocalExecutionStateAsync", resetId, "", 0)!;
                Assert.Equal("success", duplicate.Status);
                Assert.Equal(1, restarts);
                Assert.Null(state.Ticket);
                Assert.False(state.SendGateClosed);
                Assert.Equal(!expectOnline, state.Revoked);
                Assert.Equal(before, state.OnlineGeneration);
                if (main) Assert.False(state.RearmHolderAfterReset);
                if (liveMonitor)
                {
                    // 同一助手上补发三份旧请求，分别检查三类更新操作以及实际诊断日志。
                    var old = state.LastPurchaseResetTimestamp!.Value - 1;
                    async Task CheckRejected(string id, string reason)
                    {
                        var result = await (Task<CommandResult>)Call(vm, "RequestLocalExecutionResetAsync",
                            id, null!, 0, false, false, old, false, false)!;
                        Assert.Equal("reset_superseded", result.ErrorCode);
                        Assert.Contains(reason, result.Message);
                        Assert.Contains($"{id} 已让位给{reason}，本机计时值：请求={old}", vm.CommandLogsText);
                        Assert.Equal(1, restarts);
                        Assert.Equal(before, state.OnlineGeneration);
                    }
                    await CheckRejected("stale-reset", "其他重置");
                    state.LastManualStartTimestamp = Stopwatch.GetTimestamp();
                    await CheckRejected("stale-start", "人工启动");
                    pipe.BodyForTest = (op, _) => op == "ext.execution.manualStopFence" ? (true, null, null, new
                    {
                        bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                        stopVersion = 1, lastManualStopTimestamp = Stopwatch.GetTimestamp(), monotonicFrequency = Stopwatch.Frequency
                    }) : null;
                    await CheckRejected("stale-stop", "人工停止");
                }
                Assert.Equal(0, pipe.CountOf("ext.task.start"));
            }
            finally
            {
                Set(vm, "_disposing", true);
                StopFixtureTimers(vm);
                (typeof(MainViewModel).GetField("_purchaseTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm) as IDisposable)?.Dispose();
                try
                {
                    await host.ShutdownAsync();
                    if (CurrentClient(vm) is { } client) await client.DisposeAsync();
                }
                finally
                {
                    IpcClient.PipeNameOverrideForTest = previousIpc;
                    BgiExternalClient.PipeNameOverrideForTest = previousExt;
                }
            }
        });
}
