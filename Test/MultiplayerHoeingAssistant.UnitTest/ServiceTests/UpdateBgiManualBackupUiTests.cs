using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

// 实际显示正式 WPF 窗口，验证卡片尺寸约束和 XAML 点击入口，不以服务单测替代 UI 证据。
[Collection("RegisterBankWpf")]
public sealed class UpdateBgiManualBackupUiTests
{
    [Fact]
    public async Task ManualBackup_PreservesCardSize_AndWorksWithoutUpdateSelectionOrToggle() => await OnSta(async () =>
    {
        Assert.True(AssistantDataDirectory.IsExplicit, "必须以 NEXUSBGI_DATA_ROOT 隔离真实用户数据。");
        var root = Path.Combine(AssistantDataDirectory.Root, "manual-backup-ui-" + Guid.NewGuid().ToString("N"));
        foreach (var directory in new[] { "User", "Tools", "log" })
            Directory.CreateDirectory(Path.Combine(root, directory));
        File.WriteAllText(Path.Combine(root, "User", "config.json"), "ISOLATED-USER-DATA");
        var vm = new MainViewModel();
        var config = new AssistConfig
        {
            BgiPath = Path.Combine(root, "BetterGI.exe"), BgiPackageDir = Path.Combine(root, "packages"),
            BgiUpdateSourceId = BgiUpdateSources.LocalId, BgiPickedPackages = [],
            BgiUpdateBackupDirs = ["User", "Tools", "log"], BgiUpdateBackupBeforeUpdate = false
        };
        typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, config);
        var window = new UpdateBgiWindow(vm) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var button = (Button)window.FindName("ManualBackupButton");
            var checkbox = (CheckBox)window.FindName("BackupCheckBox");
            var row = (Grid)checkbox.Parent;
            var panel = (StackPanel)row.Parent;
            var card = (Border)panel.Parent;
            var index = panel.Children.IndexOf(row);
            foreach (var width in new[] { 950d, 520d })
            {
                window.Width = width;
                await Layout(window);
                var size = new Size(card.ActualWidth, card.ActualHeight);
                Assert.True(button.IsVisible);
                Assert.True(button.IsEnabled);
                var bounds = button.TransformToAncestor(card).TransformBounds(new Rect(button.RenderSize));
                Assert.InRange(bounds.Right, 0, card.ActualWidth);
                Assert.InRange(bounds.Bottom, 0, card.ActualHeight);
                var label = (TextBlock)window.FindName("ManualBackupButtonText");
                Assert.True(label.ActualWidth >= label.DesiredSize.Width);
                Capture(card, $"manual-backup-card-{width}");

                // 在同一正式窗口还原原复选框行，直接比较卡片宽高，避免字体/DPI 假设。
                row.Children.Remove(checkbox);
                panel.Children.Remove(row);
                checkbox.Margin = new Thickness(0, 6, 0, 0);
                panel.Children.Insert(index, checkbox);
                await Layout(window);
                Assert.Equal(size.Width, card.ActualWidth, 2);
                Assert.Equal(size.Height, card.ActualHeight, 2);
                panel.Children.Remove(checkbox);
                checkbox.Margin = new Thickness(0);
                row.Children.Insert(0, checkbox);
                panel.Children.Insert(index, row);
            }
            await Layout(window);
            Assert.False(checkbox.IsChecked);
            Assert.Null(((ListBox)window.FindName("PackageList")).SelectedItem);
            int dialogs = 0;
            var observed = new ConcurrentDictionary<string, byte>();
            var uiThread = GetCurrentThreadId();
            using var stopClosing = new CancellationTokenSource();
            // 原生模态框不依赖 WPF DispatcherTimer；从工作线程只枚举本测试 STA 的窗口。
            var closer = Task.Run(async () =>
            {
                while (!stopClosing.IsCancellationRequested)
                {
                    EnumThreadWindows(uiThread, (handle, _) =>
                    {
                        var title = new StringBuilder(256);
                        GetWindowText(handle, title, title.Capacity);
                        observed.TryAdd(title.ToString(), 0);
                        if (title.ToString() == "手动备份")
                        {
                            Interlocked.Increment(ref dialogs);
                            PostMessage(handle, 0x0010, 0, 0); // WM_CLOSE：只有“确定”的结果框。
                        }
                        return true;
                    }, 0);
                    await Task.Delay(50);
                }
            });
            try
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(button.IsEnabled);
                Assert.False(((Button)window.FindName("UpdateButton")).IsEnabled);
                Assert.False(((Button)window.FindName("AddBackupButton")).IsEnabled);
                Assert.Equal("备份中…", ((TextBlock)window.FindName("ManualBackupButtonText")).Text);
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!button.IsEnabled && DateTime.UtcNow < deadline) await Task.Delay(50);
                Assert.True(button.IsEnabled, $"结果框关闭次数={dialogs}；窗口={string.Join(" | ", observed.Keys)}；状态={((TextBlock)window.FindName("StatusText")).Text}");
                Assert.True(dialogs > 0);
                Assert.Equal("立即备份", ((TextBlock)window.FindName("ManualBackupButtonText")).Text);
                Assert.Equal("手动备份完成。", ((TextBlock)window.FindName("StatusText")).Text);
                var backup = Assert.Single(Directory.GetDirectories(Path.Combine(root, "_update_backup")));
                Assert.DoesNotContain(".incomplete", backup);
                Assert.Equal("ISOLATED-USER-DATA", File.ReadAllText(Path.Combine(backup, "User", "config.json")));
                Assert.False(File.Exists(Path.Combine(root, "BetterGI.exe")));
                Assert.False(checkbox.IsChecked);
            }
            finally
            {
                stopClosing.Cancel();
                await closer;
            }
        }
        finally
        {
            window.Close();
            Directory.Delete(root, recursive: true);
        }
    });

    [Fact]
    public async Task RoomUpdate_ObserverSelectsExecutorAndCanSwitchBetweenAllAndLocal() => await OnSta(async () =>
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var vm = new MainViewModel();
        var config = new AssistConfig { ObserverMode = true, ServerUrl = "http://127.0.0.1:1", PlayerUid = "10001",
            ClientInstanceId = "monitor", BgiUpdateSourceId = BgiUpdateSources.CoordinatorId };
        typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, config);
        var clicked = new MemberViewModel { IsSelf = true, PlayerName = "执行端 A", PlayerUid = "10001", Online = true,
            ClientInstanceId = "executor", MachineId = "a", BgiVersion = "0.68.0" };
        vm.Members.Add(clicked);
        vm.Members.Add(new MemberViewModel { PlayerName = "执行端 B", PlayerUid = "10002" });
        // 旁观卡只存在于汇总视图。放入 Members 会被登录房间的集合变更处理标记为本房成员。
        vm.DisplayedMembers.Add(new MemberViewModel { PlayerName = "其他房间", PlayerUid = "10003", IsActiveRoomMember = false, IsReadOnlyView = true });
        var window = new UpdateBgiWindow(vm, clicked) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var targets = (ComboBox)window.FindName("TargetBox");
            var results = (ItemsControl)window.FindName("RoomResults");
            var source = (ComboBox)window.FindName("SourceBox");
            var local = (Border)window.FindName("LocationCard");
            Assert.Equal(4, targets.Items.Count);
            Assert.Equal(1, targets.SelectedIndex);
            Assert.Single(results.Items.Cast<object>());
            Assert.DoesNotContain(source.Items.Cast<BgiUpdateSource>(), s => s.Kind == BgiUpdateSourceKind.Local);
            targets.SelectedIndex = 3;
            Assert.Equal(2, results.Items.Count);
            Assert.Equal("更新全员", ((Button)window.FindName("UpdateButton")).Content);
            foreach (var width in new[] { 950d, 520d })
            {
                window.Width = width;
                await Layout(window);
                Assert.True(results.IsVisible && results.ActualWidth > 0 && !local.IsVisible);
                Assert.True(targets.ActualWidth > 200);
            }
            targets.SelectedIndex = 0;
            await Layout(window);
            Assert.True(local.IsVisible && !results.IsVisible);
            Assert.Contains(source.Items.Cast<BgiUpdateSource>(), s => s.Kind == BgiUpdateSourceKind.Local);
            Assert.Equal("更新", ((Button)window.FindName("UpdateButton")).Content);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RoomSelection_PersistsByUidAndRoom_AndLocalOptOutWins() => OnSta(async () =>
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var manager = new AssistConfigManager();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var path = Path.Combine(AssistantDataDirectory.Root, "room-choice-" + Guid.NewGuid().ToString("N") + ".json");
        typeof(AssistConfigManager).GetField("_configPath", flags)!.SetValue(manager, path);
        File.WriteAllText(path, """{"playerUid":"10001","clientInstanceId":"this","serverUrl":"http://127.0.0.1:1","bgiUpdateSourceId":"coordinator"}""");
        Assert.True(manager.Load().AllowRoomBgiUpdates);
        var self = new MemberViewModel { PlayerName = "开发机", PlayerUid = "10001", IsSelf = true,
            ClientInstanceId = "this", MachineId = HostMachineIdentity.Current, Online = true };
        var other = new MemberViewModel { PlayerName = "成员", PlayerUid = "10002", ClientInstanceId = "second", MachineId = "b", Online = true };
        async Task<UpdateBgiWindow> Open(string room, bool reverse = false)
        {
            var vm = new MainViewModel { RoomCode = room };
            typeof(MainViewModel).GetField("_config", flags)!.SetValue(vm, manager.Load());
            typeof(MainViewModel).GetField("_configManager", flags)!.SetValue(vm, manager);
            vm.Members.Add(reverse ? other : self);
            vm.Members.Add(reverse ? self : other);
            var window = new UpdateBgiWindow(vm, other) { ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            var box = (ComboBox)window.FindName("TargetBox");
            box.SelectedIndex = box.Items.Count - 1;
            await Layout(window);
            return window;
        }
        void Click(CheckBox box) => typeof(CheckBox).GetMethod("OnClick", flags)!.Invoke(box, null);
        static CheckBox CheckAt(UpdateBgiWindow window, int index)
        {
            var items = (ItemsControl)window.FindName("RoomResults");
            var row = (ContentPresenter)items.ItemContainerGenerator.ContainerFromIndex(index);
            return (CheckBox)VisualTreeHelper.GetChild(VisualTreeHelper.GetChild(row, 0), 0);
        }
        var current = await Open("AAAAAA");
        try
        {
            Assert.Equal(2, current.SelectedTargets().Length);
            Assert.True(CheckAt(current, 0).IsChecked);
            Click(CheckAt(current, 0));
            Assert.Equal("10002", Assert.Single(current.SelectedTargets()).Uid);
            Assert.Equal("更新所选", ((Button)current.FindName("UpdateButton")).Content);
            Assert.Single(manager.Load().BgiUpdateUncheckedMembers);
        }
        finally { current.Close(); }
        self.PlayerName = "已改名";
        current = await Open("AAAAAA", reverse: true);
        try
        {
            Assert.False(CheckAt(current, 1).IsChecked);
            Assert.Equal("10002", Assert.Single(current.SelectedTargets()).Uid);
            Click(CheckAt(current, 0));
            Assert.Empty(current.SelectedTargets());
            Assert.False(((Button)current.FindName("RoomCheckButton")).IsEnabled);
        }
        finally { current.Close(); }
        current = await Open("BBBBBB");
        try
        {
            Assert.Equal(2, current.SelectedTargets().Length);
            var permission = (CheckBox)current.FindName("AllowRoomUpdates");
            Assert.True(permission.IsChecked);
            Click(permission);
            await Layout(current);
            Assert.False(manager.Load().AllowRoomBgiUpdates);
            Assert.False(CheckAt(current, 0).IsEnabled);
            var toggle = (Button)current.FindName("RoomSelectionButton");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(current.SelectedTargets());
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("10002", Assert.Single(current.SelectedTargets()).Uid);
        }
        finally { current.Close(); }
        current = await Open("AAAAAA");
        try
        {
            Assert.False(((CheckBox)current.FindName("AllowRoomUpdates")).IsChecked);
            Assert.Empty(current.SelectedTargets());
        }
        finally { current.Close(); }
    });

    private static async Task Layout(Window window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static void Capture(FrameworkElement visual, string name)
    {
        var folder = Environment.GetEnvironmentVariable("BGI_COMPOSITION_UI_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)visual.ActualWidth * 2, (int)visual.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var bounds = new Rect(0, 0, visual.ActualWidth, visual.ActualHeight);
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(36, 32, 63)), null, bounds);
            context.DrawRectangle(new VisualBrush(visual) { Stretch = Stretch.Fill }, null, bounds);
        }
        bitmap.Render(drawing);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder, name + ".png"));
        png.Save(output);
    }

    private static async Task OnSta(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(thread.Join(TimeSpan.FromSeconds(3)));
    }

    private delegate bool WindowCallback(nint window, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, WindowCallback callback, nint parameter);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
