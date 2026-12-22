using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    // 走成员卡的实际命令和模态窗口，不从任务编排入口构造面板；BGI 离线也能只改完成动作。
    [Fact]
    public Task MemberBindingDialogSavesAndReopensDirectOnline() => RunInIsolatedApplicationAsync(async () =>
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        const string server = "http://127.0.0.1:1";
        var a = new AssistantRoomProfile { Id = "a", Name = "甲", RoomCode = "ROOM-A", ServerUrl = server,
            OnlineHoeingGroupNames = ["联机锄地", "联机传奇", "联机精英"], OnlineHoeingGroupTypes = ["group", "group", "group"] };
        var b = new AssistantRoomProfile { Id = "b", Name = "乙", RoomCode = "ROOM-B", ServerUrl = server };
        var config = new AssistConfig { PlayerUid = "100000031", ClientInstanceId = "local-instance", RoomProfiles = [a, b],
            ActiveRoomProfileId = a.Id, LocalRoomProfileId = a.Id };
        a.ApplyTo(config);
        var manager = new AssistConfigManager();
        var path = Path.Combine(AssistantDataDirectory.Root, $"binding-ui-{Guid.NewGuid():N}.json");
        typeof(AssistConfigManager).GetField("_configPath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(manager, path);
        Assert.True(manager.TrySave(config));
        var vm = new MainViewModel { RoomCode = a.RoomCode };
        Set(vm, "_config", config);
        Set(vm, "_configManager", manager);
        Set(vm, "_reportStatusRunning", 1);
        var previousPipe = IpcClient.PipeNameOverrideForTest;
        IpcClient.PipeNameOverrideForTest = "absent-binding-test-" + Guid.NewGuid().ToString("N");
        var owner = new Window { Width = 150, Height = 100, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        var app = Application.Current;
        var previousOwner = app.MainWindow;
        app.MainWindow = owner;
        owner.Show();
        try
        {
            for (var pass = 0; pass < 2; pass++)
            {
                var card = new MemberViewModel { PlayerUid = config.PlayerUid, ClientInstanceId = config.ClientInstanceId,
                    MachineId = HostMachineIdentity.Current };
                _ = app.Dispatcher.BeginInvoke(new Action(() => vm.BindHoeingGroupCommand.Execute(card)));
                Window? dialog = null;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (dialog == null)
                {
                    await Task.Delay(25, timeout.Token);
                    dialog = app.Windows.OfType<Window>().SingleOrDefault(w => w.Title == "绑定联机锄地配置组" && w.IsVisible);
                }
                try
                {
                    var combos = Descendants(dialog).OfType<ComboBox>().ToArray();
                    var policy = combos.Single(c => c.Items.Contains("执行动作"));
                    var action = combos.Single(c => c.Items.Contains("切换助手房间"));
                    var room = combos.Single(c => AutomationProperties.GetName(c) == "目标助手房间");
                    var after = combos.Single(c => AutomationProperties.GetName(c) == "切换成功后执行动作");
                    if (pass == 0)
                    {
                        var arrows = Descendants(dialog).OfType<Button>().Where(b => Equals(b.Content, "↑") || Equals(b.Content, "↓")).ToArray();
                        Assert.Equal(6, arrows.Length);
                        Assert.Equal(new[] { false, true, true, true, true, false }, arrows.Select(b => b.IsEnabled));
                        foreach (var arrow in arrows)
                        {
                            var chrome = Assert.IsType<Border>(arrow.Template.FindName("Chrome", arrow));
                            Assert.Equal(arrow.IsEnabled ? 1 : 0.4, chrome.Opacity);
                            Assert.Equal(Brushes.Transparent, chrome.Background);
                        }
                        var selected = Descendants(dialog).OfType<ListBox>().Single(list => list.Items.Count == 3);
                        string[] RowNames() => selected.Items.Cast<ListBoxItem>()
                            .Select(item => ((Grid)item.Content).Children.OfType<TextBlock>().Single().Text).ToArray();
                        var original = RowNames();
                        arrows[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal(new[] { original[1], original[0], original[2] }, RowNames());
                        dialog.UpdateLayout();
                        Descendants(dialog).OfType<Button>().First(b => Equals(b.Content, "↓"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal(original, RowNames());
                        policy.SelectedItem = "执行动作";
                        action.SelectedItem = "切换助手房间";
                        Assert.Single(room.Items.Cast<object>());
                        room.SelectedIndex = 0;
                        after.SelectedItem = "直接上线";
                        Descendants(dialog).OfType<Button>().Single(c => Equals(c.Content, "保存"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var saved = JsonSerializer.Deserialize<AssistConfig>(manager.ReadRawJson())!;
                        Assert.Equal("switchRoom", saved.OnlineHoeingCompletionPolicy);
                        Assert.Equal("b", saved.OnlineHoeingRoomSwitchCompletion?.TargetProfileId);
                        Assert.True(saved.OnlineHoeingRoomSwitchCompletion?.DirectOnline);
                        Assert.Equal(a.OnlineHoeingGroupNames, saved.OnlineHoeingGroupNames);
                    }
                    else
                    {
                        Assert.Equal("切换助手房间", action.SelectedItem);
                        Assert.Equal("直接上线", after.SelectedItem);
                        Assert.Equal(0, room.SelectedIndex);
                    }
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }
        }
        finally
        {
            app.MainWindow = previousOwner;
            owner.Close();
            IpcClient.PipeNameOverrideForTest = previousPipe;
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
