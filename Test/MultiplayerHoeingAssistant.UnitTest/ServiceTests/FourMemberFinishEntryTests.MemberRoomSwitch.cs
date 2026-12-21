using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public Task MemberRoomSwitchUsesTheCardRoomAndReportsAfterDeparture(bool fromSpectatorRoom, bool all, bool localEntry)
        => RunInIsolatedApplicationAsync(async () =>
        {
            const string uid = "100000031", peerUid = "100000032", outsiderUid = "100000034", monitorUid = "100000035";
            await using var server = await IsolatedCoordinator.StartAsync("member-card-switch");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            var ct = timeout.Token;
            AssistantRoomProfile Room(string id, string label, params string[] roster) => new()
            {
                Id = id, Name = label, ServerUrl = server.Url, Password = "fixture-password",
                RoomCode = AssistConfig.GenerateLegacyRoomCode([.. roster]), TeamUids = [.. roster],
                OnlineHoeingGroupNames = ["目标锄地"], OnlineHoeingGroupTypes = ["group"], ExpectedHoeingPlayers = roster.Length
            };
            var source = Room("source-executor", "原房间", uid, peerUid, monitorUid);
            var target = Room("target-executor", "执行端的目标房间", uid, peerUid);
            var outside = Room("outside", "其他房间", outsiderUid, monitorUid);
            var config = new AssistConfig { PlayerUid = uid, PlayerName = "执行成员", ClientInstanceId = "execution-1",
                BypassSystemProxy = true, RoomProfiles = [source, target], ActiveRoomProfileId = source.Id, LocalRoomProfileId = source.Id };
            source.ApplyTo(config);
            var manager = new AssistConfigManager();
            var path = Path.Combine(AssistantDataDirectory.Root, $"member-switch-{Guid.NewGuid():N}.json");
            typeof(AssistConfigManager).GetField("_configPath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(manager, path);
            Assert.True(manager.TrySave(config));
            var executor = new MainViewModel { RoomCode = source.RoomCode };
            Set(executor, "_config", config);
            Set(executor, "_configManager", manager);
            Set(executor, "_reportStatusRunning", 1);
            var monitorSource = Room("monitor-source", "监控端原房间", uid, peerUid, monitorUid);
            var monitorActive = fromSpectatorRoom ? outside : monitorSource;
            var monitorConfig = new AssistConfig { ObserverMode = true, BypassSystemProxy = true, PlayerUid = monitorUid, PlayerName = "监控端",
                ClientInstanceId = "monitor-1", RoomProfiles = [monitorSource, outside], ActiveRoomProfileId = monitorActive.Id,
                LocalRoomProfileId = monitorActive.Id, ViewedRoomProfileId = AssistConfig.AllRoomsViewId };
            monitorActive.ApplyTo(monitorConfig);
            var monitor = new MainViewModel { RoomCode = monitorActive.RoomCode };
            Set(monitor, "_config", monitorConfig);
            // A factory keeps production spectator sessions enabled without sharing the executor's configuration store.
            monitor.RoomSpectatorFactory = (profile, url, proxy) => new RoomSpectatorSession(profile.Id, url, profile.RoomCode, profile.Password, proxy);
            Set(monitor, "_reportStatusRunning", 1);

            await using var peer = new SignalRClient();
            await using var other = new SignalRClient();
            await using var targetProbe = new SignalRClient();
            var peerSubmissions = new List<MemberRoomSwitchRequest>();
            var outsiderReceived = false;
            other.OnRemoteCommand += cmd => outsiderReceived |= cmd.Params?.ContainsKey(TaskPolicySyncService.MemberRoomSwitchField) == true;
            var peerChoices = new RoomSwitchCompletion("peer-source", server.Url, source.RoomCode,
                "peer-target", server.Url, target.RoomCode, "同一房间不同名称");
            string? peerMachine = null;
            peer.OnRemoteCommand += async cmd =>
            {
                if (TaskPolicySyncService.GetStringParam(cmd.Params, TaskPolicySyncService.MemberRoomSwitchField) is not { } payload) return;
                var request = JsonSerializer.Deserialize<MemberRoomSwitchRequest>(payload)!;
                if (request.Room is not null)
                {
                    lock (peerSubmissions) peerSubmissions.Add(request);
                }
                var result = request.Room is null ? new MemberRoomSwitchReply("ok", "", [peerChoices]) : new("ok", "隔离同房成员已确认");
                var reply = new RemoteCommand { Cmd = "task_policy.data", SenderUid = peerUid, RoomCode = source.RoomCode,
                    Target = [cmd.SenderUid], CommandId = cmd.CommandId, Params = new()
                    {
                        ["ok"] = "true", [TaskPolicySyncService.MemberRoomSwitchField] = JsonSerializer.Serialize(result)
                    } };
                new MemberBindingTarget(peerUid, "peer-1", peerMachine!, source.RoomCode, "peer-source").StampReply(reply);
                await peer.SendRemoteCommandAsync(reply);
            };
            var owner = new Window { Width = 240, Height = 160, Left = -20000, Top = -20000, ShowInTaskbar = false };
            owner.Resources["Card"] = Brushes.MidnightBlue;
            owner.Resources["White"] = Brushes.White;
            owner.Resources["Dim"] = Brushes.LightGray;
            owner.Resources["BtnGold"] = new Style(typeof(Button));
            owner.Resources["BtnGhost"] = new Style(typeof(Button));
            var app = Application.Current;
            var previousOwner = app.MainWindow;
            app.MainWindow = owner;
            owner.Show();
            Window? dialog = null;
            try
            {
                await ConnectProductionClientAsync(executor);
                await peer.ConnectAsync(server.Url, source.RoomCode, source.Password, peerUid, "同房成员", source.TeamUids,
                    clientInstanceId: "peer-1", bypassSystemProxy: true, cancellationToken: ct);
                await other.ConnectAsync(server.Url, outside.RoomCode, outside.Password, outsiderUid, "其他房间的成员", outside.TeamUids,
                    clientInstanceId: "outside-1", bypassSystemProxy: true, cancellationToken: ct);
                // 预建目标并观察实际上线登记。测试不启动游戏或 BGI。
                await targetProbe.ConnectAsync(server.Url, target.RoomCode, target.Password, peerUid, "目标观察", target.TeamUids,
                    clientInstanceId: "target-observer", isRemote: true, bypassSystemProxy: true, cancellationToken: ct);
                Call(executor, "NotifyRoomProfiles");
                await WaitAsync(() => executor.DisplayedMembers.Any(p => p.PlayerUid == uid && p.Online && !string.IsNullOrEmpty(p.MachineId)),
                    () => server.Output);
                Assert.False(monitor.MemberRoomSwitchCommand.CanExecute(executor.DisplayedMembers.Single(p => p.PlayerUid == uid)));
                await ConnectProductionClientAsync(monitor);
                Call(monitor, "NotifyRoomProfiles");
                var requester = localEntry ? executor : monitor;
                await WaitAsync(() => monitor.DisplayedMembers.Any(p => p.PlayerUid == outsiderUid && p.Online)
                    && requester.DisplayedMembers.Any(p => p.PlayerUid == peerUid && p.Online && !string.IsNullOrEmpty(p.MachineId))
                    && requester.DisplayedMembers.Any(p => p.PlayerUid == uid && p.Online && !string.IsNullOrEmpty(p.MachineId)), () => server.Output);
                peerMachine = requester.DisplayedMembers.Single(p => p.PlayerUid == peerUid).MachineId;
                var card = requester.DisplayedMembers.Single(p => p.PlayerUid == uid);
                Assert.Equal(!fromSpectatorRoom, card.IsActiveRoomMember);
                Assert.True(requester.MemberRoomSwitchCommand.CanExecute(card));
                requester.MemberRoomSwitchCommand.Execute(card);
                dialog = app.Windows.Cast<Window>().Single(w => w.Title == "切换房间");
                var rooms = Descendants(dialog).OfType<ComboBox>().Single();
                await WaitAsync(() => rooms.IsEnabled, () => string.Join('\n', Descendants(dialog).OfType<TextBlock>().Select(t => t.Text)) + server.Output);
                Assert.Single(rooms.Items.Cast<object>());
                Assert.Contains("执行端的目标房间", rooms.Items[0].ToString());
                var boxes = Descendants(dialog).OfType<CheckBox>().ToArray();
                Assert.All(boxes, box => Assert.False(box.IsChecked));
                Assert.Equal(source.Id, config.ActiveRoomProfileId);
                var confirm = Descendants(dialog).OfType<Button>().Single(b => Equals(b.Content, "确认"));
                Assert.False(confirm.IsEnabled);
                rooms.SelectedIndex = 0;
                boxes.Single(box => Equals(box.Content, "切换后上线")).IsChecked = all;
                boxes.Single(box => Equals(box.Content, "同步给所有成员")).IsChecked = all;
                Assert.True(confirm.IsEnabled);
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var expected = all ? "已确认上线登记" : "已切换到「执行端的目标房间」";
                await WaitAsync(() => Descendants(dialog).OfType<TextBlock>().Any(t => t.Text.Contains(expected)
                    && (!all || t.Text.Contains("隔离同房成员已确认"))),
                    () => string.Join('\n', Descendants(dialog).OfType<TextBlock>().Select(t => t.Text)) + "\n" + server.Output);
                Assert.Equal(target.RoomCode, executor.RoomCode);
                Assert.Equal(target.Id, JsonSerializer.Deserialize<AssistConfig>(manager.ReadRawJson())!.ActiveRoomProfileId);
                Assert.Equal(monitorActive.RoomCode, monitor.RoomCode);
                var targetMembers = await targetProbe.ReadRoomSnapshotAsync(ct);
                Assert.Equal(all, Assert.Single(targetMembers!.Players!.Where(p => p.PlayerUid == uid)).OnlineReady);
                Assert.False(outsiderReceived);
                lock (peerSubmissions)
                {
                    if (all)
                    {
                        var submission = Assert.Single(peerSubmissions);
                        Assert.Equal(peerChoices, submission.Room);
                        Assert.True(submission.Online);
                    }
                    else Assert.Empty(peerSubmissions);
                }
            }
            finally
            {
                dialog?.Close();
                app.MainWindow = previousOwner;
                owner.Close();
                StopFixtureTimers(monitor);
                StopFixtureTimers(executor);
                monitor.StopAllRoomSpectators();
                executor.StopAllRoomSpectators();
                if (CurrentClient(monitor) is { } monitorConnection) await monitorConnection.DisposeAsync();
                if (CurrentClient(executor) is { } executorConnection) await executorConnection.DisposeAsync();
                if (File.Exists(path)) File.Delete(path);
            }

            static IEnumerable<DependencyObject> Descendants(DependencyObject root)
            {
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                {
                    var child = VisualTreeHelper.GetChild(root, i);
                    yield return child;
                    foreach (var nested in Descendants(child)) yield return nested;
                }
            }
        });
}
