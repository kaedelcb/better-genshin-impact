using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class QuickHoeingDialogWindowTests
{
    [Fact]
    public async Task ActualConfirmationDisplaysBoundActionsAndReturnsOnlyTheSelectedSwitch()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        Directory.CreateDirectory(AssistantDataDirectory.Root);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
            app.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var members = new QuickHoeingConfirmationMember[]
                    {
                        new("a", "成员甲", "联机锄地", new("resume", "group", "", 0)),
                        new("b", "成员乙", "联机锄地 → 拾取", new("stop", "group", "", 0)),
                        new("c", "成员丙", "联机锄地", new("runSpecified", "group", "绑定中的收尾任务", 0)),
                        new("d", "成员丁", string.Join(" → ", Enumerable.Repeat("很长的绑定任务名称", 12)),
                            new("switchRoom", "group", "乙房上线前准备", 3, "beginning", ConfigRevision: "task-revision",
                                TargetName: "乙房", TargetRoomCode: "ROOM-B", RunAfterSwitch: true, ActionRevision: "v1:" + new string('A', 64)))
                    };
                    foreach (var selected in new[] { false, true })
                    {
                        var dialog = Create(members, true);
                        Assert.False(dialog.UseCompletionActions);
                        Exception? failure = null;
                        dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                        {
                            try
                            {
                                dialog.CompletionOption.IsChecked = selected;
                                dialog.UpdateLayout();
                                var text = All<TextBlock>(dialog).Select(t => t.Text).ToArray();
                                foreach (var member in members)
                                    Assert.Contains("锄地后动作：" + member.CompletionAction!.Description, text);
                                Assert.True(dialog.ConfirmButton.IsVisible);
                                Assert.True(dialog.ConfirmButton.ActualHeight > 0);
                                var point = dialog.ConfirmButton.TransformToAncestor(dialog).Transform(new Point());
                                Assert.True(point.Y + dialog.ConfirmButton.ActualHeight <= dialog.ActualHeight);
                                Save(dialog, Path.Combine(AssistantDataDirectory.Root, selected ? "quick-hoeing-checked.png" : "quick-hoeing-default.png"));
                                dialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            catch (Exception error) { failure = error; dialog.Close(); }
                        }));
                        var dialogResult = dialog.ShowDialog();
                        if (failure != null) throw failure;
                        Assert.True(dialogResult);
                        Assert.True(dialog.Confirmed);
                        Assert.Equal(selected, dialog.UseCompletionActions);
                        if (selected)
                            Assert.Equal(members[3].CompletionAction, dialog.ConfirmedCompletionActions!["d"]);
                        else Assert.Null(dialog.ConfirmedCompletionActions);
                    }
                    AssertFourMemberConfirmationFits();
                    var unsupported = Create(members, false);
                    Assert.False(unsupported.CompletionOption.IsEnabled);
                    Assert.False(unsupported.UseCompletionActions);
                    unsupported.Close();
                    var missing = Create([new("old", "旧助手", "锄地", null)], true);
                    Assert.False(missing.CompletionOption.IsEnabled);
                    missing.Close();
                    AssertMemberDialogAppearanceAndResults(app);
                    AssertAvatarPickerAppearanceAndActions(app);
                    AssertQuickCommandBindingDialogs(app);
                    AssertQuickPurchaseDialogChoices();
                    done.TrySetResult();
                }
                catch (Exception error) { done.TrySetException(error); }
                finally { app.Shutdown(); }
            });
            app.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
    }

    private static QuickHoeingConfirmationWindow Create(IReadOnlyList<QuickHoeingConfirmationMember> members, bool capable)
        => new(members, capable) { ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };

    private static void AssertFourMemberConfirmationFits()
    {
        var members = Enumerable.Range(1, 4).Select(i => new QuickHoeingConfirmationMember(
            i.ToString(), $"成员{i}（10****000）", "联机罐子 → 联机传奇 → 联机精英",
            new CoordinatedCompletionAction("switchRoom", "group", "", 0,
                TargetName: "团购房间", TargetRoomCode: "ROOM-B", DirectOnline: true,
                ActionRevision: "v1:" + new string('A', 64)))).ToArray();
        foreach (var count in new[] { 2, 4 })
        {
            var dialog = Create(members.Take(count).ToArray(), true);
            Assert.True(dialog.CompletionOption.IsEnabled);
            Exception? failure = null;
            dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    foreach (var selected in new[] { false, true })
                    {
                        dialog.CompletionOption.IsChecked = selected;
                        dialog.UpdateLayout();
                        var scroll = All<ScrollViewer>(dialog).Single();
                        Assert.True(scroll.ScrollableHeight <= 0.5,
                            $"{count} 名成员、勾选={selected}，列表高度 {scroll.ExtentHeight}，可视高度 {scroll.ViewportHeight}");
                        var confirm = dialog.ConfirmButton.TransformToAncestor(dialog).Transform(new Point());
                        Assert.True(confirm.Y + dialog.ConfirmButton.ActualHeight <= dialog.ActualHeight);
                    }
                    if (count == 4)
                        Save(dialog, Path.Combine(AssistantDataDirectory.Root, "quick-hoeing-four-members.png"));
                    Assert.InRange(dialog.ActualHeight, dialog.MinHeight, dialog.MaxHeight + 1);
                    dialog.MinHeight = 0;
                    dialog.MaxHeight = 350;
                    dialog.UpdateLayout();
                    var limitedScroll = All<ScrollViewer>(dialog).Single();
                    if (count == 4) Assert.True(limitedScroll.ScrollableHeight > 0);
                    var limitedConfirm = dialog.ConfirmButton.TransformToAncestor(dialog).Transform(new Point());
                    Assert.True(limitedConfirm.Y + dialog.ConfirmButton.ActualHeight <= dialog.ActualHeight);
                }
                catch (Exception error) { failure = error; }
                finally { dialog.Close(); }
            }));
            dialog.ShowDialog();
            if (failure != null) throw failure;
        }
    }

    private static void AssertMemberDialogAppearanceAndResults(Application app)
    {
        var owner = new Window { Width = 1, Height = 1, Opacity = 0 };
        Prepare(owner);
        app.MainWindow = owner;
        owner.Show();
        try
        {
            var vm = new MainViewModel();
            object? Modal(Func<object?> show, string title, string file, Action<Window> interact)
            {
                Exception? failure = null;
                app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    var dialog = app.Windows.OfType<Window>().Single(w => w.Title == title && w.IsVisible);
                    try
                    {
                        dialog.UpdateLayout();
                        foreach (var button in All<Button>(dialog))
                        {
                            Assert.NotNull(button.Style);
                            Assert.NotNull(button.Template.FindName("Chrome", button));
                            var point = button.TransformToAncestor(dialog).Transform(new Point());
                            Assert.True(point.Y + button.ActualHeight <= dialog.ActualHeight + 1);
                        }
                        foreach (var check in All<CheckBox>(dialog).Where(c => c.IsVisible))
                        {
                            Assert.False(check.IsChecked);
                            Assert.NotNull(check.Template.FindName("Box", check));
                        }
                        Save(dialog, Path.Combine(AssistantDataDirectory.Root, file + ".png"));
                        interact(dialog);
                    }
                    catch (Exception error) { failure = error; dialog.Close(); }
                }));
                var result = show();
                if (failure != null) throw failure;
                return result;
            }
            object? Call(string method, params object?[] args) => typeof(MainViewModel)
                .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, args);
            static void Click(Window window, string content) => All<Button>(window).Single(b => Equals(b.Content, content))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var stop = ((bool, bool, bool))Modal(() => Call("ShowStopStartConfirmDialogCore", "确认全部停止",
                "停止当前执行、待执行任务和自动续跑？", true, true, false), "确认全部停止", "stop-themed", dialog =>
            {
                foreach (var check in All<CheckBox>(dialog)) check.IsChecked = true;
                Click(dialog, "确定");
            })!;
            Assert.Equal((true, true, true), stop);
            foreach (var count in new[] { 2, 4 })
            {
                var names = string.Join("\n", Enumerable.Range(1, count).Select(n => $"主号{n}"));
                var result = ((bool, bool, bool))Modal(() => Call("ShowStopStartConfirmDialogCore", "确认一键罐子",
                    names + "\n\n采集主号和小号世界，每位主号最多 6 个。小号只提供世界，不跟跑。", false, false, true),
                    "确认一键罐子", $"pot-confirm-{count}", dialog =>
                    {
                        Assert.True(dialog.ActualHeight >= dialog.MinHeight);
                        Assert.True(All<ScrollViewer>(dialog).Single().ScrollableHeight <= 0.5);
                        Click(dialog, "确定");
                    })!;
                Assert.Equal((true, false, false), result);
            }
            foreach (var reset in new[] { false, true })
            {
                var title = reset ? "重置状态" : "清除上线";
                var result = (System.Runtime.CompilerServices.ITuple)Modal(() => Call("ShowClearOnlineConfirmDialog", true,
                    reset, true, null, null, false), title, reset ? "reset-themed" : "clear-themed", dialog =>
                {
                    All<CheckBox>(dialog).Single().IsChecked = true;
                    Click(dialog, reset ? "取消" : "确定");
                })!;
                Assert.Equal(!reset, result[0]);
                Assert.Equal(true, result[1]);
            }
            foreach (var selected in new[] { false, true })
            {
                var result = (System.Runtime.CompilerServices.ITuple)Modal(() => Call("ShowClearOnlineConfirmDialog", true, true,
                    false, "测试重置后上线", null, true), "重置状态", "reset-online-themed", dialog =>
                {
                    var option = All<CheckBox>(dialog).Single(c => c.IsVisible && Equals(c.Content, "重置后上线"));
                    Assert.False(option.IsChecked);
                    option.IsChecked = selected;
                    Click(dialog, "确定");
                })!;
                Assert.Equal(true, result[0]);
                Assert.Equal(selected, result[3]);
            }
            foreach (var observer in new[] { false, true })
            foreach (var roomType in new[] { Mistletoe.Shared.ControlRoomType.Hoeing, Mistletoe.Shared.ControlRoomType.Pot })
            {
                var profile = new AssistantRoomProfile { Id = "fixture", RoomCode = "ROOM-A", RoomType = roomType, ServerUrl = "http://127.0.0.1:1" };
                var config = new AssistConfig { PlayerUid = "self", ObserverMode = observer,
                    RoomProfiles = [profile], ActiveRoomProfileId = profile.Id };
                profile.ApplyTo(config);
                typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, config);
                Modal(() =>
                {
                    ((Task)Call("ResetStateAsync", new object?[] { null })!).GetAwaiter().GetResult();
                    return null;
                }, "重置状态", $"reset-{roomType}-{observer}", dialog =>
                {
                    var check = All<CheckBox>(dialog).Single(c => c.IsVisible && Equals(c.Content, "重置后上线"));
                    var allMembers = All<CheckBox>(dialog).Single(c => c.IsVisible && c != check);
                    var firstBox = (Border)allMembers.Template.FindName("Box", allMembers);
                    var secondBox = (Border)check.Template.FindName("Box", check);
                    Assert.InRange(Math.Abs(firstBox.TranslatePoint(new Point(), dialog).X
                        - secondBox.TranslatePoint(new Point(), dialog).X), 0, 0.5);
                    Assert.Equal(allMembers.FontSize, check.FontSize);
                    Assert.Equal(allMembers.ActualHeight, check.ActualHeight, 1);
                    Assert.Null(allMembers.FocusVisualStyle);
                    Assert.Null(check.FocusVisualStyle);
                    allMembers.Focus();
                    dialog.UpdateLayout();
                    Assert.True(allMembers.IsKeyboardFocused);
                    Assert.Equal(new Thickness(2), firstBox.BorderThickness);
                    Save(dialog, Path.Combine(AssistantDataDirectory.Root, $"reset-aligned-{roomType}-{observer}.png"));
                    Assert.False(check.IsChecked);
                    check.IsChecked = true;
                    Assert.Contains(All<TextBlock>(dialog), t => t.Text.Contains("所选在线执行端自动上线"));
                    Click(dialog, "取消");
                });
            }
            foreach (var action in new[] { "确定", "清除定时", "取消" })
            {
                var result = ((string?, bool))Modal(() => Call("ShowScheduledOnlineTimeDialog", "19:00", true),
                    "定时上线", "scheduled-themed", dialog =>
                {
                    var lists = All<ListBox>(dialog).ToArray();
                    Assert.Equal(new[] { 19, 0 }, lists.Select(l => l.SelectedIndex));
                    foreach (var list in lists)
                    {
                        var bar = All<System.Windows.Controls.Primitives.ScrollBar>(list)
                            .Single(b => b.Orientation == Orientation.Vertical);
                        Assert.Equal(12, bar.Width);
                        Assert.NotNull(bar.Template.FindName("PART_Track", bar));
                    }
                    lists[0].SelectedIndex = 7;
                    lists[1].SelectedIndex = 42;
                    All<CheckBox>(dialog).Single().IsChecked = true;
                    Click(dialog, action);
                })!;
                Assert.Equal((action == "确定" ? "07:42" : action == "清除定时" ? "" : null, true), result);
            }
            foreach (var defaultYes in new[] { true, false })
            foreach (var yes in new[] { false, true })
            {
                var title = defaultYes ? "关闭游戏" : "结束本批离线等待";
                var message = defaultYes ? "确定要关闭该成员的游戏吗？"
                    : "确定结束本批对以上离线主号的等待吗？这些主号将记为本批未执行，已完成的结果保留，小号按原设置收尾。";
                var result = Modal(() => MemberDialogTheme.ShowYesNo(owner, message, title, defaultYes, width: defaultYes ? 360 : 460),
                    title, defaultYes ? "close-game-themed" : "purchase-final-wait-themed", dialog =>
                    {
                        var buttons = All<Button>(dialog).ToArray();
                        var work = MultiplayerHoeingAssistant.Helpers.DpiAwarenessController.GetLogicalWorkAreaRect(dialog, owner)!.Value;
                        Assert.InRange(dialog.Top, work.Top + (work.Height - dialog.ActualHeight) / 2 - 2,
                            work.Top + (work.Height - dialog.ActualHeight) / 2 + 2);
                        Assert.Equal(defaultYes ? "是(_Y)" : "否(_N)", ((AccessText)buttons.Single(b => b.IsDefault).Content).Text);
                        buttons.Single(b => ((AccessText)b.Content).Text == (yes ? "是(_Y)" : "否(_N)"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                Assert.Equal(yes ? MessageBoxResult.Yes : MessageBoxResult.No, result);
            }
        }
        finally { owner.Close(); }
    }

    private static void AssertAvatarPickerAppearanceAndActions(Application app)
    {
        var owner = new Window { Width = 1, Height = 1, Opacity = 0 };
        Prepare(owner);
        TaskCenter.FormalWpfTheme.Apply(owner);
        var resources = owner.Resources.MergedDictionaries[0];
        app.Resources.MergedDictionaries.Add(resources);
        owner.Show();
        try
        {
            var choice = BgiCoordinatorServer.Models.MemberAvatarCatalog.Choices.First();
            var member = new MemberViewModel { PlayerName = "小鲨鱼", AvatarPath = "pack://application:,,,/MultiplayerHoeingAssistant;component/Assets/Images/Kazuha.png" };
            member.ApplyAvatar(null, "", false);
            var path = Path.Combine(AssistantDataDirectory.Root, "avatar-picker.png");
            byte[]? saved = null;
            var picker = new MemberAvatarPickerWindow(owner, member, (id, pixels, ring) =>
            {
                Assert.Equal("custom", id);
                Assert.Equal("#6FD8CE", ring);
                saved = pixels;
                return Task.CompletedTask;
            }, _ => path);
            Prepare(picker);
            Exception? failure = null;
            picker.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    var search = All<TextBox>(picker).Single();
                    var list = All<ListBox>(picker).Single();
                    var save = All<Button>(picker).Single(b => b.IsDefault);
                    Assert.False(save.IsEnabled);
                    Assert.Same(picker.FindResource("CompositionInput"), search.Style);
                    Assert.NotNull(search.Template.FindName("Input", search));
                    Assert.Same(picker.FindResource("MemberDialogPrimaryButton"), save.Style);
                    var bar = All<System.Windows.Controls.Primitives.ScrollBar>(list).Single(b => b.IsVisible);
                    Assert.Same(picker.FindResource(typeof(System.Windows.Controls.Primitives.ScrollBar)), bar.Style);
                    search.Text = choice.EnglishName;
                    list.SelectedIndex = 0;
                    picker.UpdateLayout();
                    var item = Assert.IsType<ListBoxItem>(list.SelectedItem);
                    Assert.NotNull(item.Template.FindName("Row", item));
                    Assert.True(save.IsEnabled);
                    search.Clear();
                    picker.UpdateLayout();
                    Save(picker, path);
                    All<Button>(picker).Single(b => Equals(b.Content, "导入自定义图片")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    picker.Width = picker.MinWidth;
                    picker.Height = picker.MinHeight;
                    var rings = All<ComboBox>(picker).Single();
                    rings.SelectedIndex = 2;
                    picker.UpdateLayout();
                    Assert.Same(picker.FindResource("GoldComboBox"), rings.Style);
                    Assert.All(All<Slider>(picker), slider => Assert.True(slider.IsVisible));
                    Assert.True(list.ActualHeight >= ((ListBoxItem)list.Items[0]).ActualHeight);
                    Assert.True(save.TranslatePoint(new Point(0, save.ActualHeight), picker).Y <= picker.ActualHeight);
                    Save(picker, Path.Combine(AssistantDataDirectory.Root, "avatar-crop.png"));
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception error) { failure = error; picker.Close(); }
            }));
            var result = picker.ShowDialog();
            if (failure != null) throw failure;
            Assert.True(result);
            Assert.Equal(BgiCoordinatorServer.Models.MemberAvatarCatalog.PixelBytes, saved?.Length);
        }
        finally
        {
            owner.Close();
            app.Resources.MergedDictionaries.Remove(resources);
        }
    }

    private static void AssertQuickCommandBindingDialogs(Application app)
    {
        string[] keys = ["一键传奇", "一键次数盾", "一键精英", "一键小怪", "一键自定义"];
        var owner = new Window { Width = 1, Height = 1, Opacity = 0 };
        Prepare(owner);
        app.MainWindow = owner;
        owner.Show();
        var vm = new MainViewModel();
        var config = new AssistConfig
        {
            PlayerUid = "self", OnlineHoeingCompletionPolicy = "runSpecified",
            OnlineHoeingSpecifiedTaskType = "onedragon", OnlineHoeingSpecifiedTaskName = "绑定中的一条龙",
            QuickCommands = keys.ToDictionary(key => key, _ => "GROUP:本机快捷任务")
        };
        typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, config);
        var gateway = new MhaGatewayClient();
        typeof(MhaGatewayClient).GetProperty(nameof(MhaGatewayClient.ServerCapabilities))!.SetValue(gateway,
            new[] { GatewayProtocol.QuickCommandCompletionCapability, GatewayProtocol.CompletionChoiceCapability });
        var client = new SignalRClient();
        typeof(SignalRClient).GetField("_gateway", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, gateway);
        typeof(MainViewModel).GetField("_signalRClient", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, client);
        Assert.False(client.IsConnected);
        var actions = new CoordinatedCompletionAction[]
        {
            new("runSpecified", "onedragon", "绑定中的一条龙", 0),
            new("stop", "group", "", 0), new("resume", "group", "", 0),
            new("runSpecified", "group", string.Concat(Enumerable.Repeat("很长的绑定任务名称", 6)), 0)
        };
        for (var i = 0; i < actions.Length; i++)
        {
            vm.Members.Add(new MemberViewModel
            {
                PlayerUid = i == 0 ? "self" : $"member-{i}", PlayerName = $"成员{i + 1}",
                Online = true, IsSelected = true,
                QuickCommands = keys.ToDictionary(key => key, _ => "GROUP:成员快捷任务"),
                HoeingCompletionAction = i == 0 ? null : actions[i]
            });
        }
        foreach (var key in keys)
        {
            foreach (var count in new[] { 2, 4 })
            foreach (var selected in new[] { false, true })
            {
                var dialog = vm.CreateQuickCommandBindingWindow(key, vm.Members.Take(count).ToArray());
                Prepare(dialog);
                Assert.True(dialog.CompletionChoice.CompletionOption.IsEnabled);
                Assert.False(dialog.UseCompletionActions);
                Exception? failure = null;
                dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    try
                    {
                        dialog.CompletionChoice.CompletionOption.IsChecked = selected;
                        dialog.UpdateLayout();
                        var text = All<TextBlock>(dialog).Select(t => t.Text).ToArray();
                        foreach (var action in actions.Take(count)) Assert.Contains("锄地后动作：" + action.Description, text);
                        Assert.Contains("配置组 · 本机快捷任务", text);
                        Assert.Contains("配置组 · 成员快捷任务", text);
                        Assert.DoesNotContain(text, t => t.StartsWith("GROUP:") || t.StartsWith("ONEDRAGON:"));
                        var scroll = All<ScrollViewer>(dialog).Single();
                        var cards = All<Border>(scroll).Where(b => ReferenceEquals(b.Style, dialog.FindResource("MemberDialogCard"))).ToArray();
                        Assert.Equal(count, cards.Length);
                        Assert.Equal(count, All<Button>(scroll).Count(b => Equals(b.Content, "选择绑定")));
                        Assert.True(scroll.ScrollableHeight <= 0.5);
                        for (int i = 1; i < cards.Length; i++)
                            Assert.True(cards[i].TranslatePoint(new Point(), scroll).Y >= cards[i - 1].TranslatePoint(new Point(0, cards[i - 1].ActualHeight), scroll).Y);
                        Assert.InRange(dialog.ActualHeight, dialog.MinHeight, dialog.MaxHeight + 1);
                        // 即使只剩两名在线成员，也预留另外两张常规卡片的空间。
                        if (count == 2) Assert.True(scroll.ViewportHeight - scroll.ExtentHeight >= 2 * cards[0].ActualHeight);
                        Assert.True(dialog.ConfirmButton.IsVisible);
                        Assert.True(dialog.ConfirmButton.ActualHeight > 0);
                        var confirm = dialog.ConfirmButton.TransformToAncestor(dialog).Transform(new Point());
                        var option = dialog.CompletionChoice.TransformToAncestor(dialog).Transform(new Point());
                        Assert.True(confirm.Y + dialog.ConfirmButton.ActualHeight <= dialog.ActualHeight);
                        Assert.True(option.Y + dialog.CompletionChoice.ActualHeight <= confirm.Y);
                        if (key == keys[0] && selected)
                            Save(dialog, Path.Combine(AssistantDataDirectory.Root, $"quick-command-{count}-members.png"));
                        dialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    catch (Exception error) { failure = error; dialog.Close(); }
                }));
                var result = dialog.ShowDialog();
                if (failure != null) throw failure;
                Assert.True(result);
                Assert.Equal(selected, dialog.UseCompletionActions);
            }

            // Exercise the real modal entry: cancellation must return before its execution helper runs.
            var logCount = vm.CommandLogs.Count;
            Exception? cancelFailure = null;
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = app.Windows.OfType<QuickCommandBindingWindow>().Single();
                try
                {
                    Prepare(dialog);
                    dialog.CompletionChoice.CompletionOption.IsChecked = true;
                    All<Button>(dialog).Single(button => Equals(button.Content, "取消"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(dialog.DialogResult);
                }
                catch (Exception error) { cancelFailure = error; dialog.Close(); }
            }));
            var pending = (Task)typeof(MainViewModel).GetMethod("ShowQuickCommandBindForMembersDialog",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [key])!;
            pending.GetAwaiter().GetResult();
            if (cancelFailure != null) throw cancelFailure;
            Assert.Equal(logCount, vm.CommandLogs.Count);
        }

        // The actual confirmation must keep the action shown in the old dialog, even if a
        // member publishes another destination before the user clicks the confirm button.
        var member = vm.Members[3];
        var displayed = new CoordinatedCompletionAction("switchRoom", "group", "", 0,
            TargetName: "乙房", TargetRoomCode: "ROOM-B", ActionRevision: "v1:" + new string('A', 64));
        member.HoeingCompletionAction = displayed;
        var switchDialog = vm.CreateQuickCommandBindingWindow(keys[0], vm.Members.ToArray());
        Prepare(switchDialog);
        member.HoeingCompletionAction = displayed with
        {
            TargetName = "丙房", TargetRoomCode = "ROOM-C", ActionRevision = "v1:" + new string('B', 64)
        };
        Exception? switchFailure = null;
        switchDialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try
            {
                switchDialog.CompletionChoice.CompletionOption.IsChecked = true;
                switchDialog.UpdateLayout();
                var text = All<TextBlock>(switchDialog).Select(t => t.Text).ToArray();
                Assert.Contains(text, t => t.Contains(displayed.Description) && t.Contains("仅实际联机"));
                Assert.Contains(text, t => t.Contains("纯普通任务"));
                switchDialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch (Exception error) { switchFailure = error; switchDialog.Close(); }
        }));
        var switchResult = switchDialog.ShowDialog();
        if (switchFailure != null) throw switchFailure;
        Assert.True(switchResult);
        Assert.True(switchDialog.UseCompletionActions);
        Assert.Equal(displayed, switchDialog.ConfirmedCompletionActions![member.PlayerUid]);
        vm.ExecuteBoundQuickCommandAsync(keys[0], vm.Members.ToArray(), true,
            switchDialog.ConfirmedCompletionActions, switchDialog.ConfirmedTargetUids).GetAwaiter().GetResult();
        Assert.Contains(vm.CommandLogs, l => l.Contains("切房动作") && l.Contains("重新"));

        typeof(MhaGatewayClient).GetProperty(nameof(MhaGatewayClient.ServerCapabilities))!.SetValue(gateway, Array.Empty<string>());
        foreach (var key in keys)
        {
            var dialog = vm.CreateQuickCommandBindingWindow(key, vm.Members.ToArray());
            Assert.False(dialog.CompletionChoice.CompletionOption.IsEnabled);
            dialog.CompletionChoice.CompletionOption.IsChecked = true;
            Assert.False(dialog.UseCompletionActions);
            dialog.Close();
        }
        owner.Close();
    }

    private static void AssertQuickPurchaseDialogChoices()
    {
        QuickHoeingConfirmationMember[] members =
        [
            new("a", "主号甲", "团购组A", new("resume", "group", "", 0), "读取中…", "等待任务甲"),
            new("b", "主号乙", "团购组B", new("stop", "group", "", 0), "读取中…", "无（待命）"),
            new("c", "主号丙", "未绑定或尚未确认", null, "无法判定", "尚未上报"),
            new("d", "主号丁", "团购组D", new("resume", "group", "", 0), "今日未完成", "等待任务丁")
        ];
        foreach (var (waiting, completion) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            var dialog = new QuickHoeingConfirmationWindow(members, supportsCompletionChoice: true, isPurchase: true);
            Prepare(dialog);
            Assert.False(dialog.UseWaitingTasks);
            Assert.False(dialog.UseCompletionActions);
            Assert.True(dialog.WaitingOption!.IsEnabled);
            Assert.True(dialog.CompletionOption.IsEnabled); // 未知批发标记或未上报动作不拦截手工启动
            Exception? failure = null;
            dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    dialog.UpdatePurchaseMember(members[0] with { PurchaseBulkRoute = "收尾额外A" });
                    dialog.UpdatePurchaseMember(members[1] with { PurchaseBulkRoute = "收尾额外B" });
                    dialog.WaitingOption.IsChecked = waiting;
                    dialog.CompletionOption.IsChecked = completion;
                    dialog.UpdateLayout();
                    var text = All<TextBlock>(dialog).Select(t => t.Text).ToArray();
                    Assert.Contains("今日批发：收尾额外A", text);
                    Assert.Contains("今日批发：收尾额外B", text);
                    Assert.Contains("今日批发：无法判定", text);
                    Assert.Contains("绑定团购组：团购组A", text);
                    Assert.Contains("等待期间任务：等待任务甲", text);
                    Assert.Contains("完成后动作：恢复原任务", text);
                    Assert.Contains("完成后动作：团购后停止", text);
                    var scroll = All<ScrollViewer>(dialog).Single();
                    Assert.Equal(4, All<Border>(scroll).Count(b => ReferenceEquals(b.Style, dialog.FindResource("MemberDialogCard"))));
                    Assert.True(scroll.ScrollableHeight <= 0.5, $"团购主号列表内容 {scroll.ExtentHeight}，可视高度 {scroll.ViewportHeight}");
                    if (waiting && completion)
                        Save(dialog, Path.Combine(AssistantDataDirectory.Root, "quick-purchase-four-members.png"));
                    Assert.True(dialog.ConfirmButton.IsVisible && dialog.ConfirmButton.ActualHeight > 0);
                    var confirm = dialog.ConfirmButton.TransformToAncestor(dialog).Transform(new Point());
                    Assert.True(confirm.Y + dialog.ConfirmButton.ActualHeight <= dialog.ActualHeight);
                    dialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception error) { failure = error; dialog.Close(); }
            }));
            var result = dialog.ShowDialog();
            if (failure != null) throw failure;
            Assert.True(result);
            Assert.True(dialog.Confirmed);
            Assert.Equal(waiting, dialog.UseWaitingTasks);
            Assert.Equal(completion, dialog.UseCompletionActions);
        }

        var single = new QuickHoeingConfirmationWindow([members[0]], supportsCompletionChoice: true, isPurchase: true);
        Prepare(single);
        Exception? singleFailure = null;
        single.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try
            {
                single.UpdateLayout();
                Assert.True(single.ActualHeight >= single.MinHeight, $"单主号窗口高度 {single.ActualHeight}");
                var scroll = All<ScrollViewer>(single).Single();
                Assert.True(scroll.ScrollableHeight <= 0.5);
                var card = All<Border>(scroll).Single(b => ReferenceEquals(b.Style, single.FindResource("MemberDialogCard")));
                Assert.True(scroll.ViewportHeight - scroll.ExtentHeight >= 3 * card.ActualHeight);
                Save(single, Path.Combine(AssistantDataDirectory.Root, "quick-purchase-single-member.png"));
                single.MinHeight = 0;
                single.MaxHeight = 350;
                single.UpdatePurchaseMember(members[0] with { PurchaseWaitingTask = string.Concat(Enumerable.Repeat("等待任务", 150)) });
                single.UpdateLayout();
                Assert.True(scroll.ScrollableHeight > 0);
                var confirm = single.ConfirmButton.TransformToAncestor(single).Transform(new Point());
                Assert.True(confirm.Y + single.ConfirmButton.ActualHeight <= single.ActualHeight);
            }
            catch (Exception error) { singleFailure = error; }
            finally { single.Close(); }
        }));
        single.ShowDialog();
        if (singleFailure != null) throw singleFailure;
        Assert.False(single.Confirmed);
    }

    private static void Prepare(Window dialog)
    {
        dialog.ShowActivated = false;
        dialog.ShowInTaskbar = false;
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.Left = -20000;
        dialog.Top = -20000;
    }

    private static IEnumerable<T> All<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in All<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    private static void Save(FrameworkElement element, string path)
    {
        var image = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(element);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }
}
