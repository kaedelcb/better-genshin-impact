using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;
using MultiplayerHoeingAssistant;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;

internal static class LocalBrowserHeaderLayout
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string windowName);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [STAThread]
    private static int Main(string[] args)
    {
    if (!AssistantDataDirectory.IsExplicit) throw new InvalidOperationException("必须使用隔离 NEXUSBGI_DATA_ROOT");
    // Do not call App.Run(): the production App.OnStartup owns the real single-instance event.
    var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
    try
    {
        // 使用正式资源，但不调用 App.OnStartup；ShowDialog 的消息泵也不会启动第二个助手。
        var source = XDocument.Load(System.IO.Path.Combine(Environment.CurrentDirectory, "MultiplayerHoeingAssistant", "App.xaml"));
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = new XElement(ns + "ResourceDictionary",
            new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
            source.Root!.Element(ns + "Application.Resources")!.Elements());
        application.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString());
        if (args is ["--holder-launcher-layout"])
        {
            AssertStandaloneHolderLauncher();
            return 0;
        }
        var vm = new MainViewModel();
        var currentRoom = new AssistantRoomProfile { Id = "current", Name = "默认房间", RoomCode = "WWWWWW",
            ServerUrl = "https://rooms-a.example.test", TeamUids = ["111111111"], Password = "fixture" };
        var targetRoom = new AssistantRoomProfile { Id = "target", Name = "周末联机超长房间名称", RoomCode = "B98765",
            Note = "阿明、阿华、阿乐、很长的备注用于验证完整房间号不会被挤压",
            ServerUrl = "https://rooms-b.example.test", ExpectedHoeingPlayers = 3, TeamUids = ["111111111", "222222222", "333333333"],
            Password = "fixture", ScheduledOnlineTime = "20:00", OnlineHoeingGroupNames = ["周末路线"] };
        typeof(MainViewModel).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, new AssistConfig { StandaloneMode = true, ObserverMode = true, DisclaimerAccepted = true,
                PlayerUid = "111111111", ServerUrl = currentRoom.ServerUrl,
                ActiveRoomProfileId = currentRoom.Id, LocalRoomProfileId = currentRoom.Id, RoomProfiles = [currentRoom, targetRoom] });
        vm.RoomCode = currentRoom.RoomCode;
        var window = new MainWindow(vm) { Height = 820, Width = 980, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        window.Show();
        if (args is ["--fixed-local-room"])
        {
            typeof(MainViewModel).GetField("_configManager", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(vm, new AssistConfigManager());
            AssertFixedLocalRoom(application, vm);
            return 0;
        }
        if (args is ["--owned-room-panel"])
        {
            AssertOwnedRoomsPanel(application, window, currentRoom, targetRoom);
            return 0;
        }
        if (args is ["--room-nicknames"])
        {
            AssertRoomNicknameEditor(window, currentRoom, targetRoom);
            return 0;
        }
        if (args is ["--room-book-selection"])
        {
            AssertRoomBookSelection(window, currentRoom, targetRoom);
            return 0;
        }
        if (args is ["--selected-purchase-room"])
        {
            AssertSelectedPurchaseRoom(window);
            return 0;
        }
        if (args is ["--room-profiles-layout"])
        {
            AssertRoomProfilesEditor(application, vm, currentRoom, targetRoom);
            AssertRoomEditorTabs(window);
            AssertSelectedPurchaseRoom(window);
            AssertConnectedLaunchControls(window);
            AssertManagedHoeingControls(window);
            return 0;
        }
        if (args is ["--room-sidebar-flyout"])
        {
            AssertExpandedRoomSidebar(window);
            return 0;
        }
        // 本机网页入口已移到设置页，顶栏只保留设置与退出。
        if (window.FindName("HeaderLocalWebButton") != null) throw new InvalidOperationException("顶栏不应再出现本机网页按钮");
        var notifyRooms = typeof(MainViewModel).GetMethod("NotifyRoomProfiles", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var headerName = (TextBlock)window.FindName("HeaderRoomNameText");
        var headerCode = (TextBlock)window.FindName("HeaderRoomCodeText");
        var headerArrow = (System.Windows.Shapes.Path)window.FindName("HeaderRoomArrow");
        currentRoom.Name = "测试😀房间名称";
        notifyRooms.Invoke(vm, null);
        window.UpdateLayout();
        if (headerName.Text != "测试😀房" || headerCode.Text != "WWWWWW")
            throw new InvalidOperationException("顶栏应同时显示档案名称前四个完整字符和完整房间号");
        var automationName = System.Windows.Automation.AutomationProperties.GetName((Button)window.FindName("HeaderRoomButton"));
        if (!automationName.Contains("测试😀房间名称") || !automationName.Contains("WWWWWW"))
            throw new InvalidOperationException("房间按钮的无障碍名称应包含完整档案名称和房间号");
        currentRoom.Name = "默认房间";
        notifyRooms.Invoke(vm, null);
        foreach (var width in new[] { 980d, 1180d, 1440d })
        {
            window.Width = width;
            window.UpdateLayout();
            var settings = (Button)window.FindName("HeaderSettingsButton");
            var viewing = (Button)window.FindName("HeaderViewingRoomButton");
            var viewingText = (TextBlock)window.FindName("HeaderViewingRoomText");
            var exit = (FrameworkElement)window.FindName("HeaderExitButton");
            var room = (FrameworkElement)window.FindName("HeaderRoomButton");
            var refresh = (FrameworkElement)window.FindName("HeaderRefreshButton");
            var star = (FrameworkElement)window.FindName("StarBadge");
            var starHost = (FrameworkElement)window.FindName("HeaderStarHost");
            static Rect Bounds(FrameworkElement e, Visual root)
                => e.TransformToAncestor(root).TransformBounds(new Rect(new Point(), e.RenderSize));
            var s = Bounds(settings, window); var v = Bounds(viewing, window); var x = Bounds(exit, window);
            var r = Bounds(room, window); var f = Bounds(refresh, window); var h = Bounds(starHost, window); var t = Bounds(star, window);
            var label = Bounds((FrameworkElement)window.FindName("HeaderRoomLabel"), window);
            Console.WriteLine($"width={width} viewing={v} settings={s} exit={x} room={r} label={label} refresh={f} starHost={h} star={t}");
            if (!Equals(settings.Content, "⚙") || s.Width > 40)
                throw new InvalidOperationException("设置按钮应精简为紧凑齿轮图标");
            if (!viewing.IsVisible || viewingText.Text != "所有房间")
                throw new InvalidOperationException("顶栏应默认显示正在查看「所有房间」标签");
            if (Math.Abs(v.Left-r.Left)>1 || Math.Abs(s.Right-r.Right)>1 || Math.Abs(x.Right-f.Right)>1 ||
                v.Right>s.Left || s.Right>x.Left || x.Right>window.ActualWidth ||
                (star.IsVisible && (t.Left<h.Left || t.Right>h.Right)))
                throw new InvalidOperationException($"头部控件在 {width} 宽度出现遮挡或错位");
            if (label.Left < r.Left + 4 || label.Right > r.Right - 4 || label.Top < r.Top || label.Bottom > r.Bottom)
                throw new InvalidOperationException($"房间信息在 {width} 宽度未完整留在虚线框内");
            var nameBounds = Bounds(headerName, window); var codeBounds = Bounds(headerCode, window); var arrowBounds = Bounds(headerArrow, window);
            if (headerName.Text != "默认房间" || headerCode.Text != "WWWWWW" || headerCode.TextTrimming != TextTrimming.None
                || nameBounds.Left < r.Left + 4 || nameBounds.Right + 2 > codeBounds.Left
                || codeBounds.Right + 2 > arrowBounds.Left || arrowBounds.Right > r.Right - 4)
                throw new InvalidOperationException($"房间名称、完整房间号和箭头在 {width} 宽度发生挤压或越界");
        }
        AssertAssistantRoomPopup(window, currentRoom, targetRoom);
        AssertRoomProfilesEditor(application, vm, currentRoom, targetRoom);
        AssertOwnedRoomsPanel(application, window, currentRoom, targetRoom);
        AssertLegacyRoomNumber(application, vm);
        AssertAssistantRoomPopupAfterProfileChanges(window, currentRoom, expectedCount: 3);
        AssertFixedLocalRoom(application, vm);
        vm.OpenSettingsCommand.Execute(null); window.UpdateLayout();
        var page = FindChild<SettingsPage>(window) ?? throw new InvalidOperationException("未找到设置页");
        // 网页设置现为可折叠卡片，验收入口前先从真实设置页展开。
        if (page.FindName("WebSettingsExpander") is Expander webSettings) webSettings.IsExpanded = true;
        window.UpdateLayout();
        var open = (Button?)page.FindName("OpenLocalWebButton") ?? throw new InvalidOperationException("设置页缺少本机网页入口");
        if (!open.IsVisible || open.ActualWidth < 40) throw new InvalidOperationException("设置页本机网页按钮不可见");
        var hint = (TextBlock?)page.FindName("LocalWebExecutionHint") ?? throw new InvalidOperationException("缺少执行端说明");
        if (!hint.IsVisible || hint.ActualHeight < 15 || !hint.Text.Contains("请先运行执行端助手")
            || hint.Foreground.ToString() != page.FindResource("GoldText").ToString())
            throw new InvalidOperationException("执行端运行前提必须以黄色文字可见显示");
        Console.WriteLine($"settings local web button={open.ActualWidth}x{open.ActualHeight}");
        // 真实选择窗口必须先明确选择，再返回对应实例；关闭窗口不默认选择。
        var handoff = typeof(MainWindow).GetField("_localBrowserHandoff", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
        var endpoint = handoff.GetType().GetProperty("Address", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(handoff);
        var targetType = handoff.GetType().GetNestedType("Target", BindingFlags.NonPublic)!;
        var targets = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(targetType))!;
        foreach (var id in new[] { "executor-one", "executor-two" })
            targets.Add(Activator.CreateInstance(targetType, endpoint, "test-uid", id, "test-room", id, 1));
        var choose = typeof(MainWindow).GetMethod("ChooseBrowserExecutor", BindingFlags.NonPublic | BindingFlags.Instance)!;
        application.Dispatcher.BeginInvoke(new Action(() =>
        {
            var dialog = application.Windows.OfType<Window>().Single(w => w.Title == "选择本机网页的执行端");
            var choices = FindChild<ListBox>(dialog)!; var button = FindChild<Button>(dialog)!;
            if (choices.SelectedItem is not null || button.IsEnabled || choices.Items.Count != 2)
                throw new InvalidOperationException("多个执行端不能默认选中或直接打开");
            choices.SelectedIndex = 1;
            if (!button.IsEnabled) throw new InvalidOperationException("选择目标后打开按钮未启用");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (!ReferenceEquals(choose.Invoke(window, [targets]), targets[1]))
            throw new InvalidOperationException("选择窗口返回了错误执行端");
        application.Dispatcher.BeginInvoke(new Action(() =>
            application.Windows.OfType<Window>().Single(w => w.Title == "选择本机网页的执行端").Close()),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (choose.Invoke(window, [targets]) is not null) throw new InvalidOperationException("取消选择不应返回执行端");
        Console.WriteLine("PASS: yellow executor hint; multiple-executor dialog requires explicit selection and supports cancellation.");
        if (Environment.GetEnvironmentVariable("LAYOUT_SNAPSHOT") is { Length: > 0 } shot)
        {
            open.BringIntoView(); window.UpdateLayout();
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bmp.Render(window);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var file = System.IO.File.Create(shot); png.Save(file);
        }
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    finally { application.Shutdown(); }
    return 0;
    }

    private static void AssertRoomBookSelection(Window owner, AssistantRoomProfile current, AssistantRoomProfile target)
    {
        var third = new AssistantRoomProfile { Id = "third", Name = "第三个档案", RoomCode = "ROOM03", ServerUrl = target.ServerUrl };
        List<string[]?> requests = [];
        var dialog = new AssistantRoomProfilesWindow([current, target, third], current.Id, () => current.Id,
            current.ServerUrl, "111111111", (_, _, _) => throw new InvalidOperationException("复制不应保存档案"), _ => { },
            ids =>
            {
                requests.Add(ids?.ToArray());
                throw new InvalidOperationException("测试到达导出入口");
            }, null)
        { Owner = owner, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            dialog.Show();
            var editor = (TextBox)dialog.FindName("RoomNameBox");
            var list = (ListBox)dialog.FindName("RoomBookSelectionList");
            var count = (TextBlock)dialog.FindName("RoomBookSelectionCount");
            var confirm = (Button)dialog.FindName("ConfirmRoomBookSelectionButton");
            void Click(string name) => ((Button)dialog.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var roomBook = (Expander)dialog.FindName("RoomBookExpander");
            var select = (Button)dialog.FindName("SelectRoomBookButton");
            dialog.UpdateLayout();
            if (!roomBook.IsVisible || select.IsVisible) throw new InvalidOperationException("房间簿操作应默认折叠");
            roomBook.IsExpanded = true;
            dialog.UpdateLayout();
            if (!select.IsVisible) throw new InvalidOperationException("展开房间簿后应可访问多选复制");
            editor.Text = "未保存的编辑";
            Click("SelectRoomBookButton");
            if (list.Items.Count != 3 || list.SelectedItems.Count != 0 || confirm.IsEnabled || editor.IsVisible)
                throw new InvalidOperationException("多选初始状态须显示全部已保存房间，且没有默认勾选");
            list.SelectedItems.Add(current);
            list.SelectedItems.Add(third);
            dialog.UpdateLayout();
            var selectedRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(current);
            if (count.Text != "已选 2 个房间" || !confirm.IsEnabled || FindChild<System.Windows.Shapes.Path>(selectedRow)?.Visibility != Visibility.Visible)
                throw new InvalidOperationException("房间勾选状态、计数及复制按钮应同步");
            CaptureRoomPanel(dialog, "room-profile-book.png", 1);
            Click("ConfirmRoomBookSelectionButton");
            if (requests.Count != 1 || requests[0] is not { } selected || !selected.SequenceEqual(new[] { current.Id, third.Id }) || !list.IsVisible)
                throw new InvalidOperationException("多选须仅传递勾选档案，导出失败后保留选择");
            Click("CancelRoomBookSelectionButton");
            if (requests.Count != 1 || !editor.IsVisible || editor.Text != "未保存的编辑")
                throw new InvalidOperationException("取消选择须回到原编辑并保留草稿");
            Click("SelectRoomBookButton");
            if (list.SelectedItems.Count != 0 || confirm.IsEnabled)
                throw new InvalidOperationException("重新打开多选须重新勾选");
            Click("CancelRoomBookSelectionButton");
            Click("CopyRoomBookButton");
            if (requests.Count != 2 || requests[1] is not null)
                throw new InvalidOperationException("复制全部须走不限制选择的导出入口");
            Console.WriteLine("PASS: room book actions use independent multi-selection, reflect checked rows, and preserve the editor draft.");
        }
        finally { dialog.Close(); }
    }

    private static void AssertRoomNicknameEditor(Window owner, AssistantRoomProfile current, AssistantRoomProfile target)
    {
        AssistantRoomDraft? saved = null;
        bool created = false;
        var dialog = new AssistantRoomProfilesWindow([current, target], current.Id, () => current.Id, current.ServerUrl, "111111111",
            (selected, draft, create) =>
            {
                saved = draft;
                created = create;
                return Task.FromResult<(AssistantRoomProfile, string?)>((selected ?? new AssistantRoomProfile
                {
                    Id = "new", Name = draft.Name, RoomCode = AssistConfigManager.GenerateControlRoomCode(draft.MemberUids),
                    TeamUids = draft.MemberUids, Password = draft.Password, ServerUrl = draft.ServerUrl
                }, null));
            }, _ => { }, null, null, readNicknames: (_, code, _, _) => Task.FromResult(new OwnedAssistantRoom(code, false,
                [new("111111111", "机器备注"), new("222222222", "上报成员")], GameNicknames: new Dictionary<string, string> { ["111111111"] = "房间昵称" },
                RoomType: code == target.RoomCode ? "purchase" : "auto")))
        { Owner = owner, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            dialog.Show();
            var profiles = (ListBox)dialog.FindName("ProfilesList");
            var nicknamePanel = (FrameworkElement)dialog.FindName("GameNicknamesPanel");
            var purchaseTab = (TabItem)dialog.FindName("PurchaseTab");
            if (nicknamePanel.Visibility != Visibility.Collapsed || purchaseTab.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("普通自动房间不应显示团购页和昵称白名单");
            profiles.SelectedItem = target;
            var rows = (ItemsControl)dialog.FindName("NicknameRows");
            var roomType = (ComboBox)dialog.FindName("RoomTypeBox");
            if (roomType.Items.Count != 3 || roomType.SelectedValue as string != "purchase"
                || nicknamePanel.Visibility != Visibility.Visible || purchaseTab.Visibility != Visibility.Visible)
                throw new InvalidOperationException("读取已有团购房间类型后应显示团购页和游戏昵称白名单");
            var tabs = (TabControl)dialog.FindName("EditorTabs");
            TextBox Row(int index)
            {
                tabs.SelectedItem = dialog.FindName("MembersTab");
                dialog.UpdateLayout();
                var presenter = (ContentPresenter)rows.ItemContainerGenerator.ContainerFromIndex(index);
                presenter.ApplyTemplate();
                return (TextBox)((Grid)VisualTreeHelper.GetChild(presenter, 0)).Children[1];
            }
            static void Click(AssistantRoomProfilesWindow room, string name) => ((Button)room.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (rows.Items.Count != 3 || Row(0).Text != "房间昵称" || Row(1).Text != "")
                throw new InvalidOperationException("房间应预读显式昵称并显示每个 UID 的独立输入框");
            Click(dialog, "ReadNicknamesButton");
            if (Row(1).Text != "上报成员") throw new InvalidOperationException("应预填未配置成员的上报名称");
            var name = Row(1);
            name.SetCurrentValue(TextBox.TextProperty, "游戏成员");
            name.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            tabs.SelectedItem = dialog.FindName("ConnectionTab");
            Click(dialog, "SaveProfileButton");
            if (saved?.GameNicknames is not { Count: 1 } names || names.GetValueOrDefault("222222222") != "游戏成员" || created || saved.RoomType != null)
                throw new InvalidOperationException("保存已有房间应只发送修改的昵称，不覆盖原房间类型");
            name = Row(1);
            name.SetCurrentValue(TextBox.TextProperty, "不应保存的昵称");
            name.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            roomType.SelectedValue = "hoeing";
            if (nicknamePanel.Visibility != Visibility.Collapsed) throw new InvalidOperationException("手动锄地房间不应显示团购昵称白名单");
            Click(dialog, "SaveProfileButton");
            if (created || saved?.RoomType != "hoeing" || saved.GameNicknames != null)
                throw new InvalidOperationException("锄地房间只保存类型，不应提交隐藏的团购昵称");
            current.ArtifactsPurchaseGroup = "已识别团购";
            profiles.SelectedItem = current;
            if (roomType.SelectedValue as string != "auto" || nicknamePanel.Visibility != Visibility.Visible || purchaseTab.Visibility != Visibility.Visible)
                throw new InvalidOperationException("自动识别为团购的房间应显示团购页和白名单");
            Click(dialog, "NewProfileButton");
            if (roomType.SelectedValue as string != "auto" || nicknamePanel.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("新房间默认自动且未识别团购时应隐藏白名单");
            roomType.SelectedValue = "purchase";
            if (nicknamePanel.Visibility != Visibility.Visible) throw new InvalidOperationException("手动建团购房应显示白名单");
            if (dialog.FindName("PurchaseSettingsHint") is not TextBlock { Visibility: Visibility.Visible } hint
                || !hint.Text.Contains("等待时间") || hint.Text.Contains("切入"))
                throw new InvalidOperationException("新团购房未显示等待时间设置入口");
            ((TextBox)dialog.FindName("RoomNameBox")).Text = "新团购房";
            ((TextBox)dialog.FindName("MemberUidsBox")).Text = "111111111,222222222";
            ((PasswordBox)dialog.FindName("RoomPasswordBox")).Password = "fixture";
            name = Row(1);
            name.SetCurrentValue(TextBox.TextProperty, "新昵称");
            name.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            Click(dialog, "CreateRoomButton");
            if (!created || saved?.GameNicknames?.GetValueOrDefault("222222222") != "新昵称" || saved.RoomType != "purchase")
                throw new InvalidOperationException("建房应同时携带游戏昵称和房间类型");
            Console.WriteLine("PASS: nickname whitelist only in manual/auto purchase rooms, hidden in ordinary/hoeing rooms, existing save and creation.");
        }
        finally { dialog.Close(); }
    }

    private static void AssertRoomEditorTabs(Window owner)
    {
        var uids = Enumerable.Range(1, 7).Select(i => $"11111111{i}").ToList();
        uids[6] = "1234567890123456";
        string[] reported = ["AriaWind、晨光小队", "远山来信与港口灯塔", "长昵称也应该在最窄的窗口完整显示全部字符而不是截断内容", "MoonlightWithoutSpaces_2026_混排名", "小云", "", "云间车站"];
        // 未上报昵称的成员仍在服务器登记名单中，也可以是固定占位小号。
        var roster = uids.Zip(reported).Select(pair => new OwnedAssistantRoomMember(pair.First, pair.Second)).ToArray();
        var purchase = new AssistantRoomProfile { Id = "purchase", Name = "周末团购", RoomCode = "BUY001",
            ServerUrl = "https://rooms.example.test", RoomType = "purchase", TeamUids = uids, Password = "fixture",
            ArtifactsPurchaseSettings = new(uids.Skip(4).ToList(), 60, 120, 45, 90) };
        var normal = new AssistantRoomProfile { Id = "normal", Name = "常用锄地队", RoomCode = "TEAM01",
            ServerUrl = purchase.ServerUrl, RoomType = "hoeing", TeamUids = [uids[0]], Password = "fixture" };
        var preview = new AssistantRoomProfile { Id = "preview", Name = "另一团购房", RoomCode = "BUY002",
            ServerUrl = purchase.ServerUrl, RoomType = "purchase", TeamUids = uids, Password = "fixture",
            ArtifactsPurchaseSettings = new(uids.Take(3).ToList(), 180, 3600, 3600, 1200) };
        var unread = new AssistantRoomProfile { Id = "unread", Name = "未读取的团购房", RoomCode = "BUY003",
            ServerUrl = purchase.ServerUrl, RoomType = "purchase", TeamUids = uids, Password = "fixture" };
        AssistantRoomDraft? draft = null;
        var dialog = new AssistantRoomProfilesWindow([normal, purchase, preview, unread], purchase.Id, () => normal.Id, purchase.ServerUrl, uids[0],
            (selected, edit, create) => { draft = edit; return Task.FromResult((selected!, (string?)null)); },
            _ => throw new InvalidOperationException("验证不应移除档案"), _ => throw new InvalidOperationException("验证不应复制房间簿"),
            _ => throw new InvalidOperationException("验证不应合并房间簿"),
            (_, _) => throw new InvalidOperationException("打开档案或查看共享设置不应发起房主查询"),
            (_, _, _) => throw new InvalidOperationException("验证不应删除服务器房间"),
            readNicknames: (_, code, _, _) => Task.FromResult(new OwnedAssistantRoom(code, false, code == "BUY001" ? roster : [],
                GameNicknames: code == "BUY001" ? new Dictionary<string, string> { [uids[0]] = "晨光队友", [uids[1]] = "远山来信", [uids[6]] = "云间车站" } : null,
                RoomType: code == "TEAM01" ? "hoeing" : "purchase", SupportsPurchaseSettings: code == "BUY001",
                PurchaseSettings: code == "BUY001" ? purchase.ArtifactsPurchaseSettings : null)))
        { Owner = owner, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            dialog.Show();
            T Get<T>(string name) where T : FrameworkElement => (T)dialog.FindName(name);
            void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var tabs = Get<TabControl>("EditorTabs");
            var connection = Get<TabItem>("ConnectionTab"); var members = Get<TabItem>("MembersTab");
            var share = Get<TabItem>("PurchaseTab"); var online = Get<TabItem>("OnlineTab");
            var note = Get<TextBox>("RoomNoteBox"); var wait = Get<TextBox>("PurchaseGatheringWait");
            var status = Get<TextBlock>("ResultText"); var save = Get<Button>("SaveProfileButton");
            var sharePanel = Get<Border>("PurchaseSettingsPanel");
            var shareStatus = Get<TextBlock>("PurchaseSettingsStatus");
            var holders = Enumerable.Range(1, 3).Select(i => Get<ComboBox>($"PurchaseHolder{i}")).ToArray();
            var book = Get<Expander>("RoomBookExpander"); var manage = Get<Button>("ManageRoomsButton");
            Rect Bounds(FrameworkElement element) => element.TransformToAncestor(dialog).TransformBounds(new Rect(element.RenderSize));
            void AssertSidebarAlignment()
            {
                dialog.UpdateLayout();
                var header = (ToggleButton)book.Template.FindName("RoomBookHeader", book);
                var manageLabel = FindChild<TextBlock>(manage)!;
                var bookLabel = FindChild<TextBlock>(header)!;
                var manageFace = (Border)manage.Template.FindName("Face", manage);
                var bookFace = (Border)header.Template.FindName("BookFace", header);
                if (!manage.IsVisible || !header.IsVisible || manageLabel.Text != "我的房间" || bookLabel.Text != "房间簿"
                    || Math.Abs(Bounds(manageLabel).Left - Bounds(bookLabel).Left) > 1
                    || Math.Abs(Bounds(manage).Height - Bounds(header).Height) > 1
                    || manageFace.Padding != bookFace.Padding || !Equals(manageFace.Background, bookFace.Background))
                    throw new InvalidOperationException("同窗侧栏入口的文字基线、行高和表现应一致");
            }
            if (tabs.SelectedItem != connection || !note.IsVisible || !share.IsVisible || !online.IsVisible)
                throw new InvalidOperationException("当前团购房应显示四个分区并从档案与连接打开");
            AssertSidebarAlignment();
            book.IsExpanded = true;
            AssertSidebarAlignment();
            CaptureRoomPanel(dialog, "room-profile-sidebar-expanded.png", 1);
            book.IsExpanded = false;
            note.Text = "未保存备注";
            tabs.SelectedItem = members;
            var rows = Get<ItemsControl>("NicknameRows");
            var headings = Get<Grid>("NicknameColumnHeadings");
            var scroll = (ScrollViewer)members.Content;
            var narrowReportWidth = 0.0;
            foreach (var (width, height) in new[] { (570d, 490d), (700d, 654d), (920d, 700d) })
            {
                dialog.Width = width;
                dialog.Height = height;
                dialog.UpdateLayout();
                scroll.ScrollToTop();
                dialog.UpdateLayout();
                if (Get<Expander>("MemberUidsExpander").IsExpanded || !headings.IsVisible)
                    throw new InvalidOperationException("已保存的团购房优先展示昵称表，不应由原始成员列表挤占空间");
                for (var i = 0; i < reported.Length; i++)
                {
                    var presenter = (ContentPresenter)rows.ItemContainerGenerator.ContainerFromIndex(i);
                    var grid = (Grid)VisualTreeHelper.GetChild(presenter, 0);
                    var uid = grid.Children.OfType<TextBlock>().Single(block => Grid.GetColumn(block) == 0);
                    var report = grid.Children.OfType<TextBlock>().Single(block => Grid.GetColumn(block) == 1);
                    var editor = grid.Children.OfType<TextBox>().Single();
                    if (uid.Text != uids[i] || report.Text != reported[i] || editor.IsReadOnly || !editor.IsEnabled
                        || report.FontWeight != FontWeights.Normal || editor.FontWeight != FontWeights.Normal
                        || editor.ActualWidth < 100 || editor.ActualWidth > 174 || report.ActualWidth < editor.ActualWidth
                        || headings.ColumnDefinitions.Zip(grid.ColumnDefinitions).Any(pair => Math.Abs(pair.First.ActualWidth - pair.Second.ActualWidth) > 1))
                        throw new InvalidOperationException($"{width} DIP：昵称表第 {i + 1} 行的字段、编辑宽度或列对齐异常");
                    if (width >= 700 && (Grid.GetRow(uid) != 0 || Bounds(uid).Right > Bounds(report).Left))
                        throw new InvalidOperationException("标准和宽窗应恢复独立 UID 列");
                    foreach (var cell in new[] { uid, report })
                    {
                        var probe = new TextBlock { Text = cell.Text, FontFamily = cell.FontFamily, FontSize = cell.FontSize,
                            FontWeight = cell.FontWeight, TextWrapping = TextWrapping.Wrap };
                        TextOptions.SetTextFormattingMode(probe, TextOptions.GetTextFormattingMode(cell));
                        probe.Measure(new Size(cell.ActualWidth, double.PositiveInfinity));
                        if (cell.TextTrimming != TextTrimming.None || cell.TextWrapping != TextWrapping.Wrap
                            || cell.ActualHeight + 1 < probe.DesiredSize.Height)
                            throw new InvalidOperationException($"{width} DIP：昵称表第 {i + 1} 行不能完整显示文本");
                    }
                    if (i == 2 && width == 570)
                    {
                        if (Grid.GetRow(uid) != 1 || Bounds(uid).Top < Bounds(report).Bottom - 1 || Bounds(report).Right > Bounds(editor).Left)
                            throw new InvalidOperationException("窄窗的 UID 应位于上报名称下方，且不能与白名单编辑框重叠");
                        narrowReportWidth = report.ActualWidth;
                        if (report.ActualHeight < report.FontSize * 2) throw new InvalidOperationException("窄窗口长上报名称须换行");
                    }
                    if (i == 2 && width == 920 && report.ActualWidth <= narrowReportWidth + 80)
                        throw new InvalidOperationException("窗口变宽应优先增加上报名称可用宽度");
                }
                CaptureRoomPanel(dialog, $"room-profile-nicknames-{width:0}.png", 1);
            }
            dialog.Width = 700;
            dialog.Height = 654;
            tabs.SelectedItem = online;
            dialog.UpdateLayout();
            var summary = Get<TextBlock>("HoeingSummary");
            if (summary.FontWeight != FontWeights.Normal || summary.Foreground is not SolidColorBrush summaryBrush
                || summaryBrush.Color != Color.FromRgb(244, 242, 250))
                throw new InvalidOperationException("选中页签的金色及半粗字重不应传给正文");
            CaptureRoomPanel(dialog, "room-profile-online.png", 1);
            tabs.SelectedItem = share;
            dialog.UpdateLayout();
            if (wait.IsReadOnly || !sharePanel.IsVisible || shareStatus.IsVisible || holders.Any(box => !box.IsVisible || !box.IsEnabled)
                || holders.Max(box => box.ActualWidth) - holders.Min(box => box.ActualWidth) > 1
                || holders.Any(box => Math.Abs(box.ActualHeight - wait.ActualHeight) > 1)
                || !ReferenceEquals(share.FocusVisualStyle, dialog.FindResource("RoomTabFocusVisual")))
                throw new InvalidOperationException("当前团购房须可编辑；占位控件等宽，输入行高一致，页签保留独立焦点样式");
            void AssertHolderTextFits()
            {
                foreach (var box in holders)
                {
                    var original = box.SelectedItem;
                    box.SelectedItem = uids[6];
                    dialog.UpdateLayout();
                    var site = (ContentPresenter)box.Template.FindName("ContentSite", box);
                    var text = FindChild<TextBlock>(site) ?? throw new InvalidOperationException("缺少占位号文本");
                    var probe = new TextBlock { Text = uids[6], FontFamily = text.FontFamily, FontWeight = text.FontWeight, FontSize = text.FontSize };
                    TextOptions.SetTextFormattingMode(probe, TextOptions.GetTextFormattingMode(text));
                    probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    if (text.Text != uids[6] || site.ActualWidth + 1 < probe.DesiredSize.Width || Bounds(site).Right > Bounds(box).Right - 12)
                        throw new InvalidOperationException($"{dialog.Width} DIP：{box.Name} 的长 UID 被截断，文字宽 {probe.DesiredSize.Width}，可用 {site.ActualWidth}");
                    box.SelectedItem = original;
                }
                dialog.UpdateLayout();
            }
            AssertHolderTextFits();
            CaptureRoomPanel(dialog, "room-profile-purchase.png", 1);
            dialog.Width = dialog.MinWidth;
            dialog.Height = dialog.MinHeight;
            dialog.UpdateLayout();
            AssertHolderTextFits();
            if (Bounds(holders[1]).Top < Bounds(holders[0]).Bottom || Bounds(holders[2]).Top < Bounds(holders[1]).Bottom)
                throw new InvalidOperationException("最小窗应将占位号改为三行，不得重叠");
            wait.Text = "1200";
            wait.BringIntoView();
            dialog.UpdateLayout();
            var firstDigit = wait.GetRectFromCharacterIndex(0);
            var lastDigit = wait.GetRectFromCharacterIndex(3, true);
            if (firstDigit.IsEmpty || firstDigit.Left < 0 || lastDigit.IsEmpty || lastDigit.Right > wait.ActualWidth - 19)
                throw new InvalidOperationException("窄窗四位数等待时间不能被裁切或与秒字重叠");
            var waitBounds = wait.TransformToAncestor(dialog).TransformBounds(new Rect(wait.RenderSize));
            var saveBounds = save.TransformToAncestor(dialog).TransformBounds(new Rect(save.RenderSize));
            if (!wait.IsVisible || waitBounds.Width <= 0 || waitBounds.Bottom > saveBounds.Top || saveBounds.Right > dialog.ActualWidth)
                throw new InvalidOperationException("最小窗口的最后一个等待时间与保存按钮不得重叠");
            CaptureRoomPanel(dialog, "room-profile-purchase-min.png", 1);
            wait.Text = "-1";
            tabs.SelectedItem = members;
            Click("SaveProfileButton");
            if (draft is not null || tabs.SelectedItem != share || !status.Text.Contains("非负整数"))
                throw new InvalidOperationException("从其他分区保存时，等待时间错误应回到团购分区且不得调用保存");
            wait.Text = "91";
            tabs.SelectedItem = members;
            dialog.UpdateLayout();
            CaptureRoomPanel(dialog, "room-profile-members-min.png", 1);
            Click("SaveProfileButton");
            if (draft?.Note != "未保存备注" || draft.PurchaseSettings?.GatheringRecoveryWaitSeconds != 91
                || !draft.PurchaseSettings.HolderUids.SequenceEqual(uids.Skip(4)))
                throw new InvalidOperationException("保存须同时读取其他分区原有的草稿字段");
            dialog.Width = 700;
            dialog.Height = 654;
            tabs.SelectedItem = share;
            var profiles = Get<ListBox>("ProfilesList");
            void AssertReadOnly(string expectedWait, string expectedHolder, string expectedStatus)
            {
                dialog.UpdateLayout();
                var holderValue = ((Grid)holders[0].Parent).Children.OfType<Border>().Single();
                if (tabs.SelectedItem != share || !share.IsVisible || !sharePanel.IsVisible || !wait.IsReadOnly
                    || wait.Text != expectedWait || !shareStatus.IsVisible || !shareStatus.Text.Contains(expectedStatus)
                    || holders.Any(box => box.IsVisible || box.IsEnabled) || !holderValue.IsVisible
                    || ((TextBlock)holderValue.Child).Text != expectedHolder)
                    throw new InvalidOperationException("团购房只读时应展示本档案的设置或空值，不得沿用上一房间的设置");
            }
            profiles.SelectedItem = preview;
            AssertReadOnly("—", "—", "请更新协调服务器");
            CaptureRoomPanel(dialog, "room-profile-purchase-preview.png", 1);
            // 即使控件值被程序改写，只读预览也不能把共享参数发给保存回调。
            draft = null;
            wait.Text = "999";
            Click("SaveProfileButton");
            if (draft is null || draft.PurchaseSettings is not null)
                throw new InvalidOperationException("保存非当前房间档案不能提交团购共享参数");
            profiles.SelectedItem = unread;
            AssertReadOnly("—", "—", "请更新协调服务器");
            void AssertPurchaseHidden()
            {
                dialog.UpdateLayout();
                if (tabs.SelectedItem != connection || share.Visibility != Visibility.Collapsed || sharePanel.IsVisible
                    || Get<TextBlock>("PurchaseSettingsHint").IsVisible)
                    throw new InvalidOperationException("离开团购房时应回到档案与连接并隐藏团购页及提示");
            }
            profiles.SelectedItem = normal;
            AssertPurchaseHidden();
            CaptureRoomPanel(dialog, "room-profile-purchase-normal.png", 1);
            profiles.SelectedItem = purchase;
            tabs.SelectedItem = share;
            wait.Text = "999";
            Get<ComboBox>("RoomTypeBox").SelectedValue = "hoeing";
            AssertPurchaseHidden();
            draft = null;
            Click("SaveProfileButton");
            if (draft?.RoomType != "hoeing" || draft.PurchaseSettings is not null)
                throw new InvalidOperationException("改为锄地房时不得提交已隐藏的等待时间");
            tabs.SelectedItem = online;
            Click("NewProfileButton");
            AssertPurchaseHidden();
            if (online.Visibility != Visibility.Collapsed || !Get<Button>("CreateRoomButton").IsVisible)
                throw new InvalidOperationException("添加房间应打开档案与连接并保留建房入口");
            Get<ComboBox>("RoomTypeBox").SelectedValue = "purchase";
            tabs.SelectedItem = share;
            AssertReadOnly("—", "—", "保存团购房间后");
            Get<TextBox>("ServerBox").Text = "invalid";
            tabs.SelectedItem = members;
            Click("SaveProfileButton");
            if (tabs.SelectedItem != connection || !status.Text.Contains("服务器地址"))
                throw new InvalidOperationException("从成员分区保存时，连接参数错误应回到档案与连接");
            Console.WriteLine("PASS: grouped sidebar alignment; purchase tab follows the selected room type; hidden purchase edits are excluded from save; nickname layout and cross-tab validation remain intact.");
        }
        finally { dialog.Close(); }
    }

    private static void AssertSelectedPurchaseRoom(Window owner)
    {
        const string server = "https://b.example.test";
        var uids = Enumerable.Range(1, 7).Select(i => $"11111111{i}").ToList();
        uids[6] = "1234567890123456";
        var a = new AssistantRoomProfile { Id = "a", Name = "锄地队", RoomCode = "TEAM01", RoomType = "hoeing",
            ServerUrl = "https://a.example.test", Password = "fixture-a", TeamUids = [uids[0]] };
        var b = new AssistantRoomProfile { Id = "b", Name = "周末团购", RoomCode = "BUY002", RoomType = "auto",
            ServerUrl = server, Password = "fixture-b", TeamUids = uids };
        var c = new AssistantRoomProfile { Id = "c", Name = "另一团购房", RoomCode = "BUY003", RoomType = "purchase",
            ServerUrl = server, Password = "fixture-c", TeamUids = uids };
        var late = new TaskCompletionSource<OwnedAssistantRoom>();
        var retry = false;
        var settings = new Mistletoe.Shared.PurchaseRoomSettings(uids.Skip(4).ToList(), 31, 62, 93, 124, ShortRouteMode: false);
        var roster = uids.Select((id, i) => new OwnedAssistantRoomMember(id, $"队友 {i + 1}")).ToArray();
        var launch = new Mistletoe.Shared.HolderLaunchSettings(false, []);
        var calls = new List<string>();
        AssistantRoomDraft? draft = null;
        var dialog = new AssistantRoomProfilesWindow([a, b, c], a.Id, () => a.Id, a.ServerUrl, uids[0],
            (selected, edit, _) =>
            {
                if (selected != b || edit.RoomCode != b.RoomCode || edit.Password != b.Password) throw new InvalidOperationException("保存目标错误");
                draft = edit;
                settings = edit.PurchaseSettings ?? settings;
                return Task.FromResult((b, (string?)null));
            }, _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(),
            readNicknames: (url, code, pass, _) => code == c.RoomCode ? (retry ? Task.FromException<OwnedAssistantRoom>(new InvalidOperationException("未确认登记成员身份")) : late.Task)
                : code == a.RoomCode ? Task.FromResult(new OwnedAssistantRoom(code, false, RoomType: "hoeing", SupportsPurchaseSettings: true))
                : code == b.RoomCode && RoomServerAddress.Same(url, server) && pass == b.Password
                    ? Task.FromResult(new OwnedAssistantRoom(code, false, roster, RoomType: "auto", SupportsPurchaseSettings: true, PurchaseSettings: settings))
                    : throw new InvalidOperationException("查询目标错误"),
            createLaunchCard: (profile, url, info) => new HolderLaunchCard(profile.RoomCode, url, (request, _) =>
            {
                calls.Add(request.Operation);
                if (profile != b || request.RoomCode != b.RoomCode || !RoomServerAddress.Same(url, server)) throw new InvalidOperationException("启动卡目标错误");
                if (request.Settings != null) launch = request.Settings;
                return Task.FromResult(new Mistletoe.Shared.HolderLaunchRoomReply(launch, [new("device", "书房电脑", true, [new("app", "占位助手")])],
                    settings.HolderUids.Select(uid => new Mistletoe.Shared.HolderLaunchRow(uid, "unbound")).ToArray()));
            }, id => info!.Members!.Single(m => m.Uid == id).Name, () => false))
        { Owner = owner, DataContext = new { IsConnected = true }, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            dialog.Show();
            T Get<T>(string name) where T : FrameworkElement => (T)dialog.FindName(name);
            void Layout() { dialog.UpdateLayout(); dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); dialog.UpdateLayout(); }
            var list = Get<ListBox>("ProfilesList");
            var tab = Get<TabItem>("PurchaseTab");
            var wait = Get<TextBox>("PurchaseMainWait");
            list.SelectedItem = c;
            list.SelectedItem = b;
            Get<TabControl>("EditorTabs").SelectedItem = tab;
            Layout();
            if (!a.IsActiveRoom || b.IsActiveRoom || !tab.IsVisible || wait.IsReadOnly || wait.Text != "31"
                || Get<TextBox>("PurchaseFinalWait").Text != "62" || Get<TextBox>("PurchaseHolderWait").Text != "93"
                || Get<TextBox>("PurchaseGatheringWait").Text != "124" || !Get<WrapPanel>("PurchasePool").Children.OfType<CheckBox>()
                    .Where(box => box.IsChecked == true).Select(box => (string)box.Content).SequenceEqual(settings.HolderUids))
                throw new InvalidOperationException("未切入的自动团购档案必须读取自己的占位及四项等待时间");
            var card = (HolderLaunchCard)Get<ContentControl>("HolderLaunchHost").Content;
            var launchTab = Get<TabItem>("HolderLaunchTab");
            var settingsButton = (Button)card.FindName("SettingsButton");
            var launchHint = Get<TextBlock>("LaunchSaveHint");
            var panel = Get<Border>("PurchaseSettingsPanel");
            if (!panel.IsVisible || !launchTab.IsVisible || card.IsVisible || launchHint.IsVisible || calls.Count != 0)
                throw new InvalidOperationException("团购共享应只显示占位和等待设置，小号管理独立显示并按需读取");
            var shortRoutes = Get<CheckBox>("SharedShortRoutes");
            if (!shortRoutes.IsEnabled || shortRoutes.IsChecked != false)
                throw new InvalidOperationException("未安装本机团购包也应能编辑房间短线开关");
            shortRoutes.IsChecked = true;
            CaptureRoomPanel(dialog, "room-selected-purchase.png", 1);
            wait.Text = "47";
            late.SetResult(new OwnedAssistantRoom(c.RoomCode, false, RoomType: "hoeing", SupportsPurchaseSettings: true));
            Layout();
            if (!tab.IsVisible || wait.Text != "47" || list.SelectedItem != b) throw new InvalidOperationException("迟到回执覆盖了当前草稿");
            launchTab.IsSelected = true;
            Layout();
            if (!card.IsVisible || !settingsButton.IsVisible || !calls.SequenceEqual(["read"])
                || ((ItemsControl)card.FindName("HolderRows")).Items.Count != 3 || ((Button)card.FindName("PairButton")).IsVisible
                || ((Button)card.FindName("StartAllButton")).IsVisible || Get<Button>("SaveProfileButton").IsDefault)
                throw new InvalidOperationException("未连接档案须可读小号信息且不提供配对、手动操作，回车不能误存档案");
            void ToggleSettings()
            {
                settingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Layout();
            }
            ToggleSettings();
            var automatic = (CheckBox)card.FindName("AutomaticLaunch");
            if (panel.IsVisible || !automatic.IsVisible || !launchHint.IsVisible || !calls.SequenceEqual(["read"]))
                throw new InvalidOperationException("启动设置应单独显示，且不得切换房间或重新读取");
            automatic.IsChecked = true;
            automatic.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var saveLaunch = (Button)card.FindName("SaveButton");
            var launchRows = (ItemsControl)card.FindName("HolderRows");
            var firstRow = (ContentPresenter)launchRows.ItemContainerGenerator.ContainerFromIndex(0);
            var device = (ComboBox)firstRow.ContentTemplate.FindName("DeviceBox", firstRow);
            var action = (ComboBox)firstRow.ContentTemplate.FindName("ActionBox", firstRow);
            device.IsDropDownOpen = true;
            Layout();
            if (device.ItemContainerGenerator.ContainerFromIndex(1) is not ComboBoxItem { IsVisible: true })
                throw new InvalidOperationException("设备列表未能展开");
            device.SelectedIndex = 1;
            device.IsDropDownOpen = false;
            Layout();
            action.SelectedIndex = 1;
            Layout();
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog)!, Environment.TickCount, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            dialog.RaiseEvent(escape);
            Layout();
            if (!escape.Handled || !saveLaunch.IsVisible || !launchTab.IsSelected || !launchHint.IsVisible || automatic.IsVisible || !saveLaunch.IsEnabled)
                throw new InvalidOperationException("Esc 应收起设置并保留独立保存入口");
            tab.IsSelected = true;
            Layout();
            if (!panel.IsVisible || card.IsVisible || launchHint.IsVisible || wait.Text != "47" || !card.HasPendingChanges)
                throw new InvalidOperationException("返回团购共享必须保留小号草稿及原等待值");
            dialog.Width = 570;
            dialog.Height = 490;
            Get<ScrollViewer>("PurchaseScroll").ScrollToTop();
            Layout();
            var shortcut = Get<Button>("CompactLaunchButton");
            if (!shortcut.IsVisible || !shortcut.IsEnabled) throw new InvalidOperationException("窄窗必须提供可用的启动设置快捷入口");
            var purchaseScroll = Get<ScrollViewer>("PurchaseScroll");
            var lastWait = Get<TextBox>("PurchaseGatheringWait");
            var waitBottom = lastWait.TranslatePoint(new Point(0, lastWait.ActualHeight), purchaseScroll).Y;
            if (purchaseScroll.VerticalOffset != 0 || waitBottom > purchaseScroll.ViewportHeight)
                throw new InvalidOperationException($"窄窗初始可视区应完整显示四项等待时间：{waitBottom}/{purchaseScroll.ViewportHeight}");
            CaptureRoomPanel(dialog, "room-selected-purchase-min.png", 1);
            shortcut.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.Width = 700;
            dialog.Height = 654;
            Layout();
            if (!launchTab.IsSelected || automatic.IsChecked != true || !saveLaunch.IsVisible || device.SelectedIndex != 1 || action.SelectedIndex != 1
                || !calls.SequenceEqual(["read", "read"]))
                throw new InvalidOperationException("跨页返回应重新核对当前房间状态并保留小号编辑");
            saveLaunch.BringIntoView();
            Layout();
            CaptureRoomPanel(dialog, "room-selected-launch.png", 1);
            dialog.Width = 570;
            dialog.Height = 490;
            Layout();
            saveLaunch.BringIntoView();
            Layout();
            var launchBottom = saveLaunch.TranslatePoint(new Point(0, saveLaunch.ActualHeight), dialog).Y;
            if (launchBottom > Get<Button>("SaveProfileButton").TranslatePoint(new Point(), dialog).Y || !launchHint.IsVisible)
                throw new InvalidOperationException("窄窗启动保存按钮不能被底栏遮住，保存范围提示须可见");
            CaptureRoomPanel(dialog, "room-selected-launch-min.png", 1);
            Get<Button>("SaveProfileButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (draft != null || !saveLaunch.IsEnabled) throw new InvalidOperationException("档案保存不得丢弃启动配置草稿");
            saveLaunch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            if (!launch.Automatic || !calls.SequenceEqual(["read", "read", "save"]) || !launchTab.IsSelected || panel.IsVisible
                || automatic.IsVisible || card.HasPendingChanges || launch.Rules != null
                || launch.Bindings.Single() != new Mistletoe.Shared.HolderLaunchBinding(uids[4], "device", "app"))
                throw new InvalidOperationException("小号保存应锁定所选房间，保留旧默认规则并收起设置");
            wait.Text = "-1";
            ToggleSettings();
            Get<Button>("SaveProfileButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            if (!panel.IsVisible || draft != null || !Get<TextBlock>("ResultText").Text.Contains("非负整数"))
                throw new InvalidOperationException("在启动设置页保存档案时，应返回有错误的等待时间且不提交");
            wait.Text = "47";
            Get<Button>("SaveProfileButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (draft?.PurchaseSettings?.MainOnlineWaitSeconds != 47 || draft.PurchaseSettings.ShortRouteMode != true || !RoomServerAddress.Same(draft.MemberPurchaseServer!, server)
                || !a.IsActiveRoom || b.IsActiveRoom || a.ArtifactsPurchaseSettings != null)
                throw new InvalidOperationException("团购设置保存未锁定 B 房或修改了 A 房");
            Get<PasswordBox>("RoomPasswordBox").Password = "changed";
            Layout();
            if (!wait.IsReadOnly || Get<ContentControl>("HolderLaunchHost").Content != null)
                throw new InvalidOperationException("编辑凭据后不应沿用旧房间的共享设置");
            retry = true;
            list.SelectedItem = c;
            Get<TabControl>("EditorTabs").SelectedItem = tab;
            Layout();
            if (!wait.IsReadOnly || wait.Text != "—" || !Get<TextBlock>("PurchaseSettingsStatus").Text.Contains("未确认登记成员身份")
                || !Get<Button>("RetryPurchaseButton").IsVisible || Get<ContentControl>("HolderLaunchHost").Content != null)
                throw new InvalidOperationException("查询失败应允许重试且不得显示上一房间的值");
            Console.WriteLine("PASS: selected unvisited B while A stays active, actual waits, holder launch read/save, stale response, credential change and rejected read.");
        }
        finally
        {
            // 断言失败时也不让测试草稿弹出阻塞式确认框。
            ((ContentControl)dialog.FindName("HolderLaunchHost")).Content = null;
            dialog.Close();
        }
    }

    private static void AssertConnectedLaunchControls(Window owner)
    {
        var uids = Enumerable.Range(1, 7).Select(i => $"11111111{i}").ToList();
        var room = new AssistantRoomProfile { Id = "connected", Name = "周末团购", RoomType = "purchase", RoomCode = "BUY001",
            Password = "fixture", ServerUrl = "https://room.example.test", TeamUids = uids };
        var holders = uids.Skip(4).ToList();
        var calls = new List<Mistletoe.Shared.HolderLaunchRoomRequest>();
        var dialog = new AssistantRoomProfilesWindow([room], room.Id, () => room.Id, room.ServerUrl, uids[0],
            (_, _, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), null, null,
            readNicknames: (_, _, _, _) => Task.FromResult(new OwnedAssistantRoom(room.RoomCode, false,
                uids.Select(id => new OwnedAssistantRoomMember(id, id)).ToArray(), RoomType: "purchase", SupportsPurchaseSettings: true,
                PurchaseSettings: new(holders))),
            createLaunchCard: (_, _, _) => new HolderLaunchCard(room.RoomCode, room.ServerUrl, (request, _) =>
            {
                calls.Add(request);
                return Task.FromResult(new Mistletoe.Shared.HolderLaunchRoomReply(
                    new(true, holders.Select(id => new Mistletoe.Shared.HolderLaunchBinding(id, "pc", "app")).ToArray()),
                    [new("pc", "书房电脑", true, [new("app", "占位助手")])],
                    [new(holders[0], "started"), new(holders[1], "online"), new(holders[2], "offline")]));
            }, id => "队友 " + id[^1]))
        { Owner = owner, DataContext = new { IsConnected = true }, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            dialog.Show();
            ((TabItem)dialog.FindName("HolderLaunchTab")).IsSelected = true;
            dialog.UpdateLayout();
            dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            dialog.UpdateLayout();
            var card = (HolderLaunchCard)((ContentControl)dialog.FindName("HolderLaunchHost")).Content;
            var rows = (ItemsControl)card.FindName("HolderRows");
            Button Single(int i) => FindChild<Button>(rows.ItemContainerGenerator.ContainerFromIndex(i))!;
            var all = (Button)card.FindName("StartAllButton");
            if (!all.IsVisible || !all.IsEnabled || !Single(0).IsVisible || !Single(0).IsEnabled || Single(1).IsEnabled
                || !Equals(Single(0).Content, "重新启动") || !Single(2).IsEnabled)
                throw new InvalidOperationException("已连接房间收起时须保留单号、重启、已上线保护和启动全部");
            all.BringIntoView();
            CaptureRoomPanel(dialog, "room-connected-launch.png", 1);
            Single(0).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (calls.Count != 3 || calls[0].Operation != "read" || calls[1].Operation != "start" || calls[1].Uid != holders[0]
                || calls[2].Operation != "start" || calls[2].Uid != null) throw new InvalidOperationException("单号与批量启动目标混淆");
            ((Button)card.FindName("SettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.UpdateLayout();
            if (!((Button)card.FindName("PairButton")).IsVisible || !Single(0).IsVisible
                || ((Button)card.FindName("RulesButton")).IsVisible || ((Button)card.FindName("StopAllButton")).IsVisible)
                throw new InvalidOperationException("旧服务器应保留配对和启动，并隐藏不支持的管理操作");
            Console.WriteLine("PASS: connected holder card keeps distinct single, bulk, online and pairing controls (simulated requests only).");
        }
        finally { dialog.Close(); }
    }

    private static void AssertStandaloneHolderLauncher()
    {
        var root = Environment.GetEnvironmentVariable("NEXUSBGI_HOST_LAUNCHER_DATA_ROOT");
        if (!System.IO.Path.IsPathFullyQualified(root ?? "") || System.IO.Directory.Exists(root))
            throw new InvalidOperationException("启动器测试需要新的隔离目录");
        var dialog = new HostLauncherWindow { ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        T Get<T>(string id) where T : FrameworkElement => (T)dialog.FindName(id);
        void Press(string id)
        {
            Get<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.UpdateLayout();
        }
        dialog.Show();
        try
        {
            if (Get<CheckBox>("AutoRunBox").IsEnabled || !Get<Border>("PairPanel").IsVisible)
                throw new InvalidOperationException("首次运行应显示配对，隔离模式不应启用自动启动设置");
            Get<TextBlock>("DeviceName").Text = Get<TextBox>("NameBox").Text = "书房电脑";
            CaptureRoomPanel(dialog, "launcher-first.png", 1);
            var pause = Get<CheckBox>("PauseBox");
            pause.IsChecked = true;
            if (pause.Content as string != "解除总暂停") throw new InvalidOperationException("暂停失败");
            pause.IsChecked = false;
            var directory = System.IO.Directory.CreateDirectory(root!);
            foreach (var item in new[] { ("E", 0, 0, "fixture.exe"), ("F", 1, 3, "fixture.rdp"), ("G", 2, 2, "fixture.bat") })
            {
                Press("NewButton");
                var path = System.IO.Path.Combine(directory.FullName, item.Item4);
                using (System.IO.File.Open(path, System.IO.FileMode.CreateNew)) { }
                Get<TextBox>("ActionName").Text = "站位小号 " + item.Item1;
                Get<ComboBox>("ActionType").SelectedIndex = item.Item2;
                Get<TextBox>("ActionPath").Text = path;
                Get<ComboBox>("CloseType").SelectedIndex = item.Item3;
                Get<TextBox>("ActionUid").Text = "11000000" + (item.Item2 + 1);
                if (item.Item3 == 2) Get<TextBox>("ClosePath").Text = path;
                if (item.Item3 == 3) CaptureRoomPanel(dialog, "launcher-session.png", 1);
                Press("SaveButton");
                if (Get<Border>("EditorPanel").IsVisible) throw new InvalidOperationException(Get<TextBlock>("EditStatus").Text);
            }
            if (Get<ItemsControl>("ActionList").Items.Count != 3) throw new InvalidOperationException("动作列表异常");
            Press("PairToggle");
            Get<ScrollViewer>("BodyScroll").ScrollToTop();
            CaptureRoomPanel(dialog, "launcher-managed.png", 1);
            dialog.Width = dialog.MinWidth; dialog.Height = dialog.MinHeight; Press("NewButton");
            Get<ComboBox>("CloseType").SelectedIndex = 1;
            dialog.UpdateLayout(); Get<Button>("SaveButton").BringIntoView(); dialog.UpdateLayout();
            var scroll = Get<ScrollViewer>("BodyScroll");
            if (scroll.ScrollableHeight <= 0) throw new InvalidOperationException("小窗口应可滚动到关闭动作和保存按钮");
            Press("CancelButton");
            Console.WriteLine("PASS: isolated launcher setup, pause/resume, EXE/RDP/BAT, custom close and own-user selection, narrow editor. No program invoked.");
        }
        finally { dialog.Close(); }
    }

    private static void AssertManagedHoeingControls(Window owner)
    {
        var uids = Enumerable.Range(1, 6).Select(i => $"22222222{i}").ToList();
        var room = new AssistantRoomProfile { Id = "farm", Name = "锄地队", RoomType = "hoeing", RoomCode = "FARM01",
            Password = "fixture", ServerUrl = "https://room.example.test", TeamUids = uids };
        var bound = uids.Skip(1).Take(4).ToArray();
        var settings = new Mistletoe.Shared.HolderLaunchSettings(false,
            bound.Select(id => new Mistletoe.Shared.HolderLaunchBinding(id, "pc", id)).ToArray(), bound);
        var actions = bound.Select(id => new Mistletoe.Shared.HostLaunchActionInfo(id, "动作 " + id[^1], Uid: id)).ToArray();
        var calls = new List<Mistletoe.Shared.HolderLaunchRoomRequest>();
        var connected = false;
        var dialog = new AssistantRoomProfilesWindow([room], room.Id, () => room.Id, room.ServerUrl, uids[0],
            (_, _, _) => throw new InvalidOperationException("小号编辑不可提交档案"), _ => throw new InvalidOperationException(), null, null,
            readNicknames: (_, _, _, _) => Task.FromResult(new OwnedAssistantRoom(room.RoomCode, false,
                uids.Select(id => new OwnedAssistantRoomMember(id, id)).ToArray(), RoomType: "hoeing", SupportsPurchaseSettings: true)),
            createLaunchCard: (_, _, _) => new HolderLaunchCard(room.RoomCode, room.ServerUrl, (request, _) =>
            {
                calls.Add(request);
                if (request.Settings != null) settings = request.Settings;
                return Task.FromResult(new Mistletoe.Shared.HolderLaunchRoomReply(settings,
                    [new("pc", "书房电脑", true, actions, SupportsManagement: true)],
                    [new(uids[0], "online"), new(uids[1], "queued"), new(uids[2], "waitingIdle", Detail: "正在收尾"),
                     new(uids[3], "online", Ready: true), new(uids[4], "offline"), new(uids[5], "unbound")],
                    IsHoeing: true, SupportsManagement: true));
            }, id => "队友 " + id[^1], () => connected))
        { Owner = owner, Width = 570, Height = 490, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            dialog.Show();
            var tab = (TabItem)dialog.FindName("HolderLaunchTab");
            tab.IsSelected = true;
            void Layout() { dialog.UpdateLayout(); dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); dialog.UpdateLayout(); }
            Layout();
            var card = (HolderLaunchCard)((ContentControl)dialog.FindName("HolderLaunchHost")).Content;
            T Get<T>(string name) where T : FrameworkElement => (T)card.FindName(name);
            var rows = Get<ItemsControl>("HolderRows");
            T Row<T>(int index, string name) where T : FrameworkElement
            {
                var row = (ContentPresenter)rows.ItemContainerGenerator.ContainerFromIndex(index);
                return (T)row.ContentTemplate.FindName(name, row);
            }
            static void Click(Button button)
            {
                if (!button.IsVisible || !button.IsEnabled) throw new InvalidOperationException($"操作不可用 {button.Name}");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            void Press(string name) { Click(Get<Button>(name)); Layout(); }
            if (!tab.IsVisible || ((TabItem)dialog.FindName("PurchaseTab")).IsVisible || !card.IsVisible || rows.Items.Count != uids.Count
                || Get<Button>("StartAllButton").IsVisible || Row<Border>(0, "HolderRow").IsVisible || Row<TextBlock>(2, "RowStatus").Text != "正在收尾")
                throw new InvalidOperationException("锄地页须读取全部登记成员，概览仅展示小号并优先显示详情");
            Press("SettingsButton");
            if (!Row<CheckBox>(0, "HolderCheck").IsVisible || !Row<CheckBox>(5, "HolderCheck").IsEnabled
                || Get<CheckBox>("AutoReady").IsChecked != true || Get<CheckBox>("AutomaticStop").IsChecked != false
                || Get<CheckBox>("WaitForIdle").IsChecked != true || !Get<TextBlock>("RuleHint").Text.Contains("报名"))
                throw new InvalidOperationException("锄地默认报名，自动下线默认关闭，未绑定成员可选");
            Row<CheckBox>(5, "HolderCheck").SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            var interval = Get<TextBox>("IntervalSeconds");
            interval.Text = "3601";
            Press("SaveButton");
            if (calls.Any(c => c.Operation == "save") || !Get<TextBlock>("RuleHint").Text.Contains("3600"))
                throw new InvalidOperationException("超过同机启动间隔上限不得提交");
            interval.Text = "0";
            Get<ComboBox>("StopModeBox").SelectedValue = "game";
            Get<CheckBox>("AutoReady").IsChecked = false;
            Press("RefreshButton");
            if (!card.HasPendingChanges || interval.Text != "0" || Row<CheckBox>(5, "HolderCheck").IsChecked != true
                || Get<CheckBox>("AutoReady").IsChecked != false || Get<ComboBox>("StopModeBox").SelectedValue as string != "game")
                throw new InvalidOperationException("刷新不得覆盖小号名单、间隔、下线方式或报名草稿");

            EditHolderRules(dialog, Get<Button>("RulesButton"), cancel: true);
            if (Get<CheckBox>("AutomaticStop").IsChecked != false || !Get<TextBlock>("RuleHint").Text.Contains("报名"))
                throw new InvalidOperationException("取消规则编辑不应改变默认触发和下线状态");
            EditHolderRules(dialog, Get<Button>("RulesButton"), cancel: false);
            Press("RefreshButton");
            if (Get<CheckBox>("AutomaticStop").IsChecked != true || Get<CheckBox>("AutomaticLaunch").IsChecked != false
                || !Get<TextBlock>("RuleHint").Text.Contains("已停用 1 条"))
                throw new InvalidOperationException("自动下线须能独立开启并保留逐条停用的规则草稿");
            Press("SaveButton");
            if (settings.HolderUids == null || !settings.HolderUids.SequenceEqual(uids.Skip(1)) || settings.Bindings.Count != 4
                || settings.AutoReady || settings.IntervalSeconds != 0 || settings.StopMode != "game" || settings.Automatic
                || settings.Rules?.Count != 10 || settings.DisabledRules?.Single() != 9
                || settings.EffectiveRules() is not { Count: 9 } rules || rules[0] is not { When: "ready", Count: 0 }
                || rules[0].Members?.Single() != uids[0] || rules[0].Targets?.Single() != uids[1]
                || rules[1] is not { When: "time", Time: "08:30", Days: 65, Operation: "stop" }
                || rules[2] is not { When: "taskSuccess", TaskType: "dragon", TaskName: "每日" }
                || rules[3] is not { When: "batch", Minutes: 15 } || rules[4].When != "absent" || rules[5].When != "uptime"
                || rules[6].When != "taskStart" || rules[7].When != "taskEnd" || rules[8].When != "joined" || card.HasPendingChanges)
                throw new InvalidOperationException("锄地保存须区分名单和动作绑定，保留成员、目标、定时、延时及任务规则");
            Press("SettingsButton");
            Get<CheckBox>("AutomaticStop").IsChecked = false;
            Get<CheckBox>("AutomaticLaunch").IsChecked = true;
            interval.Text = "3600";
            Press("SaveButton");
            if (!settings.Automatic || settings.IntervalSeconds != 3600 || settings.EffectiveRules() is not { Count: 8 } activeRules || activeRules.Any(r => r.Operation == "stop")
                || settings.Rules?.Count != 10 || settings.AutoStop != false || settings.DisabledRules?.Single() != 9)
                throw new InvalidOperationException("关闭自动下线不得影响启动规则，间隔上限应可保存");

            connected = true;
            Press("RefreshButton");
            CaptureRoomPanel(dialog, "room-managed-hoeing-min.png", 1);
            dialog.Width = 920; dialog.Height = 780; Layout();
            CaptureRoomPanel(dialog, "room-managed-hoeing.png", 1);
            dialog.Width = 570; dialog.Height = 490; Layout();
            if (!Get<Button>("StopAllButton").IsVisible || Row<Button>(5, "StopOne").IsEnabled || Row<Button>(5, "StartOne").IsEnabled)
                throw new InvalidOperationException("连接后仅已绑定小号可以执行操作");
            void Expect(string operation, string? uid, params string[] targets)
            {
                var sent = calls[^1];
                if (sent.Operation != operation || sent.RoomCode != room.RoomCode || sent.Uid != uid || !(sent.Uids ?? []).SequenceEqual(targets))
                    throw new InvalidOperationException($"{operation} 的单号或批量目标有误");
            }
            Click(Row<Button>(1, "CancelStartOne"));
            Expect("cancelStart", uids[1]);
            Click(Row<Button>(2, "CancelStopOne"));
            Expect("cancelStop", uids[2]);
            Click(Row<Button>(3, "StopOne"));
            Expect("stop", uids[3]);
            Press("CancelStartAllButton");
            Expect("cancelStart", null, uids[1]);
            Press("CancelStopAllButton");
            Expect("cancelStop", null, uids[2]);
            Press("StartAllButton");
            Expect("start", null, uids[1], uids[4]);
            var stops = calls.Count(c => c.Operation == "stop");
            Press("StopAllButton");
            var prompt = Get<TextBlock>("StopTargetsText");
            if (!prompt.IsVisible || !prompt.Text.Contains(uids[1]) || !prompt.Text.Contains(uids[3]) || !prompt.Text.Contains("关闭游戏")
                || prompt.Text.Contains(uids[0]) || prompt.Text.Contains(uids[2]) || prompt.Text.Contains(uids[4]) || prompt.Text.Contains(uids[5]))
                throw new InvalidOperationException("批量下线须准确列出实际目标和方式");
            Press("BackFromStopButton");
            if (calls.Count(c => c.Operation == "stop") != stops || prompt.IsVisible)
                throw new InvalidOperationException("返回不得发送批量下线指令");
            Press("StopAllButton");
            Press("ConfirmStopButton");
            Expect("stop", null, uids[1], uids[3]);
            Console.WriteLine("PASS: hoeing holder roster, rule drafts, offline edits and connected management targets (simulated requests only).");
        }
        finally
        {
            ((ContentControl)dialog.FindName("HolderLaunchHost")).Content = null;
            dialog.Close();
        }
    }

    private static void EditHolderRules(Window dialog, Button button, bool cancel)
    {
        Exception? failure = null;
        var opened = false;
        var inspect = dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var editor = dialog.OwnedWindows.OfType<HolderRuleWindow>().SingleOrDefault();
            if (editor == null) return;
            opened = true;
            try
            {
                if (cancel) CaptureRoomPanel(editor, "room-holder-rules.png", 1);
                editor.Width = editor.MinWidth;
                editor.Height = editor.MinHeight;
                editor.UpdateLayout();
                var list = (ItemsControl)editor.FindName("RuleList");
                T Field<T>(int index, string name) where T : FrameworkElement
                {
                    var row = (ContentPresenter)list.ItemContainerGenerator.ContainerFromIndex(index);
                    return (T)row.ContentTemplate.FindName(name, row);
                }
                void Press(string name)
                {
                    ((Button)editor.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (editor.IsVisible) editor.UpdateLayout();
                }
                void SelectFirst(string name)
                {
                    var expander = FindChild<Expander>(Field<ContentControl>(0, name))!;
                    expander.IsExpanded = true;
                    editor.UpdateLayout();
                    FindChild<CheckBox>(expander)!.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                }
                if (list.Items.Count != 1 || Field<ComboBox>(0, "WhenBox").SelectedValue as string != "ready")
                    throw new InvalidOperationException("锄地空规则的编辑起点应为主号报名");
                Field<TextBox>(0, "CountBox").Text = "0";
                SelectFirst("MemberSelection");
                SelectFirst("TargetSelection");
                Press("AddRuleButton");
                Field<Button>(1, "RemoveRuleButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (list.Items.Count != 1) throw new InvalidOperationException("删除一条规则不应改变其他规则");
                foreach (var trigger in new[] { "time", "taskSuccess", "batch", "absent", "uptime", "taskStart", "taskEnd", "joined" })
                {
                    Press("AddRuleButton");
                    Field<ComboBox>(list.Items.Count - 1, "WhenBox").SelectedValue = trigger;
                }
                Press("AddRuleButton");
                Field<CheckBox>(9, "RuleEnabled").SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                Field<ComboBox>(1, "OperationBox").SelectedValue = "stop";
                Field<TextBox>(1, "TimeBox").Text = "25:00";
                Press("ApplyRulesButton");
                if (!editor.IsVisible || !((TextBlock)editor.FindName("RuleError")).IsVisible)
                    throw new InvalidOperationException("非法时间须在原草稿中提示");
                if (cancel)
                {
                    if (!((Button)editor.FindName("CancelRulesButton")).IsCancel) throw new InvalidOperationException("编辑器必须支持 Esc 取消");
                    editor.DialogResult = false;
                    return;
                }
                Field<TextBox>(1, "TimeBox").Text = "08:30";
                var weekdays = Field<ItemsControl>(1, "Weekdays");
                for (var day = 1; day < 6; day++)
                    FindChild<CheckBox>(weekdays.ItemContainerGenerator.ContainerFromIndex(day))!.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                Field<ComboBox>(2, "TaskTypeBox").SelectedValue = "dragon";
                Field<TextBox>(2, "TaskNameBox").Text = "每日";
                Field<TextBox>(3, "MinutesBox").Text = "15";
                editor.UpdateLayout();
                var scroll = (ScrollViewer)editor.FindName("RuleScroll");
                var apply = (Button)editor.FindName("ApplyRulesButton");
                if (scroll.ScrollableHeight <= 0 || scroll.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled
                    || scroll.TranslatePoint(new Point(0, scroll.ActualHeight), editor).Y > apply.TranslatePoint(new Point(), editor).Y
                    || apply.TranslatePoint(new Point(apply.ActualWidth, 0), editor).X > editor.ActualWidth)
                    throw new InvalidOperationException("规则编辑器最小窗口应可纵向滚动且操作栏始终可用");
                Press("ApplyRulesButton");
                if (editor.IsVisible) throw new InvalidOperationException("有效规则未能应用到草稿");
            }
            catch (Exception ex) { failure = ex; }
            finally { if (editor.IsVisible) editor.Close(); }
        }));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!opened)
        {
            inspect.Abort();
            throw new InvalidOperationException("规则窗口未打开");
        }
        if (failure != null) throw new InvalidOperationException("小号规则编辑失败", failure);
    }

    private static void AssertExpandedRoomSidebar(Window owner)
    {
        const string server = "https://room.example.test";
        var active = new AssistantRoomProfile { Id = "active", Name = "常用锄地队", RoomCode = "TEAM01", ServerUrl = server, TeamUids = ["111111111"] };
        var other = new AssistantRoomProfile { Id = "other", Name = "周末团购", RoomCode = "BUY001", ServerUrl = server, RoomType = "purchase" };
        var third = new AssistantRoomProfile { Id = "third", Name = "未读取的团购房", RoomCode = "IMPORTED-Room-12048", ServerUrl = server, RoomType = "purchase" };
        var managedQueries = 0;
        var workArea = SystemParameters.WorkArea;
        var dialog = new AssistantRoomProfilesWindow([active, other, third], active.Id, () => active.Id, server, "111111111",
            (_, _, _) => throw new InvalidOperationException("侧栏展开或选中档案不应保存"),
            _ => throw new InvalidOperationException("侧栏展开不应移除档案"),
            _ => throw new InvalidOperationException("验证不应访问真实剪贴板"), null,
            (_, _) => { managedQueries++; return Task.FromResult(new ManagedAssistantRoomList([])); }, (_, _, _) => throw new InvalidOperationException("验证不应删除房间"))
        {
            Owner = owner, DataContext = new { IsConnected = true },
            WindowStartupLocation = WindowStartupLocation.Manual, Left = workArea.Left + 176, Top = workArea.Top + 8,
            Width = Math.Min(700, workArea.Width - 180), Height = Math.Min(654, workArea.Height - 16)
        };
        Exception? sidebarFailure = null;
        dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try { CheckSidebar(); }
            catch (Exception ex) { sidebarFailure = ex; }
            finally { dialog.Close(); }
        }));
        dialog.ShowDialog();
        if (sidebarFailure is not null) throw sidebarFailure;

        void CheckSidebar()
        {
            T Get<T>(string name) where T : FrameworkElement => (T)dialog.FindName(name);
            void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void Layout()
            {
                dialog.UpdateLayout();
                dialog.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                dialog.UpdateLayout();
            }
            static Rect ScreenBounds(FrameworkElement view) => new(view.PointToScreen(new Point()), view.PointToScreen(new Point(view.ActualWidth, view.ActualHeight)));
            var inline = Get<Grid>("InlineRoomSidebarHost"); var expanded = Get<Grid>("ExpandedRoomSidebarHost");
            var popup = Get<Popup>("RoomSidebarPopup"); var flyout = Get<Border>("RoomSidebarFlyout");
            var sidebar = Get<DockPanel>("ProfileSidebar"); var editor = Get<Grid>("ProfileEditorView");
            var list = Get<ListBox>("ProfilesList"); var note = Get<TextBox>("RoomNoteBox"); var toggle = Get<Button>("ExpandRoomSidebarButton");
            var collapseCount = 0;
            void AssertCollapsed()
            {
                Layout();
                if (popup.IsOpen || !inline.Children.Contains(sidebar) || expanded.Children.Count != 0 || !Equals(toggle.Content, "展开"))
                    throw new InvalidOperationException("收起后必须回到同一个内嵌侧栏");
                collapseCount++;
            }
            void AssertEditorStays(Rect before)
            {
                if (ScreenBounds(editor) != before) throw new InvalidOperationException("展开区不得移动或缩窄右侧表单");
            }
            AssertCollapsed();
            note.Text = "未保存备注";
            var roomBook = Get<Expander>("RoomBookExpander");
            var editorBefore = ScreenBounds(editor);
            var railBefore = ScreenBounds(inline);
            var originalItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(active);
            var oldRowHeight = originalItem.ActualHeight;
            var oldMarker = RoomMarker(list, active);
            var keyboardActive = dialog.IsActive;
            TextBlock CodeCell()
            {
                var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(third);
                var presenter = FindChild<ContentPresenter>(item)!;
                return (TextBlock)presenter.ContentTemplate.FindName("RoomRowCode", presenter);
            }
            var inlineCode = CodeCell();
            var fullCode = new TextBlock { Text = inlineCode.Text, FontFamily = inlineCode.FontFamily,
                FontSize = inlineCode.FontSize, FontWeight = inlineCode.FontWeight };
            TextOptions.SetTextFormattingMode(fullCode, TextOptions.GetTextFormattingMode(inlineCode));
            fullCode.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var minCodeWidth = Math.Min(inlineCode.ActualWidth, fullCode.DesiredSize.Width);
            void AssertFitsPrimaryWorkArea(Rect popupRect)
            {
                var dpi = VisualTreeHelper.GetDpi(dialog);
                var dialogOrigin = dialog.PointToScreen(new Point());
                var left = dialogOrigin.X + (workArea.Left - dialog.Left) * dpi.DpiScaleX;
                var top = dialogOrigin.Y + (workArea.Top - dialog.Top) * dpi.DpiScaleY;
                if (popupRect.Left < left - 4 || popupRect.Top < top - 4
                    || popupRect.Right > left + workArea.Width * dpi.DpiScaleX + 4
                    || popupRect.Bottom > top + workArea.Height * dpi.DpiScaleY + 4)
                    throw new InvalidOperationException($"侧栏不得超出当前主屏工作区：{popupRect}");
            }
            if (oldMarker.Text != "已连接" || !Equals(oldMarker.ToolTip, "已连接房间 · 不可删除") || oldRowHeight > 62)
                throw new InvalidOperationException("默认房间行必须紧凑，连接和不可删除信息均须保留");
            CaptureRoomPanel(dialog, "room-sidebar-inline.png", 1);
            Click("ExpandRoomSidebarButton");
            Layout();
            if (!popup.IsOpen || !expanded.Children.Contains(sidebar) || !Equals(toggle.Content, "收起") || !ReferenceEquals(list.SelectedItem, active))
                throw new InvalidOperationException($"展开须复用原列表且不能改变选中档案。打开={popup.IsOpen}，侧栏={expanded.Children.Contains(sidebar)}，按钮={toggle.Content}，选中原档案={ReferenceEquals(list.SelectedItem, active)}，激活={keyboardActive}→{dialog.IsActive}");
            var opened = ScreenBounds(flyout);
            if (opened.Left >= railBefore.Left - 70 || Math.Abs(opened.Right - railBefore.Right) > 4 || Math.Abs(opened.Top - railBefore.Top) > 4)
                throw new InvalidOperationException($"有空间应优先向左加宽：inline={railBefore}, flyout={opened}");
            AssertEditorStays(editorBefore);
            AssertFitsPrimaryWorkArea(opened);
            if (CodeCell().ActualWidth + 1 < minCodeWidth) throw new InvalidOperationException("展开后不应截断原本能完整显示的房号");
            if (keyboardActive && (!dialog.IsActive || !toggle.IsKeyboardFocused))
                throw new InvalidOperationException("激活的模态窗口展开后应保持激活，且键盘焦点位于展开按钮");
            var compactItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(active);
            var compactMarker = RoomMarker(list, active);
            if (note.Text != "未保存备注" || compactItem.ActualHeight > oldRowHeight + 1 || compactMarker.Text != "已连接"
                || !Equals(compactMarker.ToolTip, "已连接房间 · 不可删除"))
                throw new InvalidOperationException("展开应维持两行密度、保留连接状态和原编辑内容");
            CaptureRoomSidebarFlyout(dialog, flyout, "room-sidebar-left-expanded.png");

            var keySource = PresentationSource.FromVisual(toggle) ?? throw new InvalidOperationException("展开按钮未连接 WPF 渲染源");
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, keySource, Environment.TickCount, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            toggle.RaiseEvent(escape);
            AssertCollapsed();
            if (!escape.Handled || note.Text != "未保存备注" || !dialog.IsVisible || !ReferenceEquals(list.SelectedItem, active)
                || keyboardActive && !toggle.IsKeyboardFocused)
                throw new InvalidOperationException("Esc 应先收起，不关闭窗口或丢失草稿");

            Click("ExpandRoomSidebarButton");
            Layout();
            list.SelectedItem = other;
            Layout();
            if (!popup.IsOpen || !ReferenceEquals(list.SelectedItem, other) || !active.IsActiveRoom || other.IsActiveRoom
                || Get<TextBlock>("ActiveRoomName").Text != active.Name || !Get<TextBlock>("EditorTitle").Text.Contains("正在编辑"))
                throw new InvalidOperationException("展开时可选其他档案但不能改变实际当前房间");
            note.Text = "另一间房的未保存备注";
            roomBook.IsExpanded = true;
            Layout();
            Click("SelectRoomBookButton");
            AssertCollapsed();
            if (!Get<Grid>("RoomBookSelection").IsVisible) throw new InvalidOperationException("展开时仍可进入复制所选房间");
            Click("CancelRoomBookSelectionButton");
            if (!roomBook.IsExpanded || !note.IsVisible || note.Text != "另一间房的未保存备注")
                throw new InvalidOperationException("返回编辑时应保留房间簿状态和草稿");
            Click("ExpandRoomSidebarButton");
            Layout();
            Click("ManageRoomsButton");
            AssertCollapsed();
            if (managedQueries != 1 || !Get<Grid>("ManagedRooms").IsVisible)
                throw new InvalidOperationException("只有点击我的房间才查询，且应先收起侧栏");
            var backKey = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog)!, Environment.TickCount, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            dialog.RaiseEvent(backKey);
            if (!backKey.Handled || Get<Grid>("ManagedRooms").IsVisible || !note.IsVisible)
                throw new InvalidOperationException("我的房间按 Esc 应回到原编辑页");
            if (note.Text != "另一间房的未保存备注") throw new InvalidOperationException("我的房间返回后不得重置编辑");
            roomBook.IsExpanded = false;

            dialog.Left = workArea.Left + 1;
            dialog.Top = workArea.Bottom - dialog.Height - 4;
            Layout();
            editorBefore = ScreenBounds(editor);
            railBefore = ScreenBounds(inline);
            Click("ExpandRoomSidebarButton");
            Layout();
            opened = ScreenBounds(flyout);
            if (!popup.IsOpen || opened.Left < ScreenBounds(dialog).Left - 4 || opened.Right <= railBefore.Right + 20)
                throw new InvalidOperationException($"贴屏时应改为窗内浮出：inline={railBefore}, flyout={opened}");
            AssertEditorStays(editorBefore);
            AssertFitsPrimaryWorkArea(opened);
            CaptureRoomSidebarFlyout(dialog, flyout, "room-sidebar-edge-fallback.png");
            editor.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent });
            AssertCollapsed();
            Click("ExpandRoomSidebarButton");
            Layout();
            note.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, toggle, note)
                { RoutedEvent = Keyboard.GotKeyboardFocusEvent });
            AssertCollapsed();
            if (note.Text != "另一间房的未保存备注" || !ReferenceEquals(list.SelectedItem, other))
                throw new InvalidOperationException("回到表单焦点或贴边展开不得丢失草稿和选择");
            Click("ExpandRoomSidebarButton");
            Layout();
            dialog.Left += 20;
            AssertCollapsed();
            if (collapseCount < 7) throw new InvalidOperationException("缺少展开区退出路径的验证");
            Console.WriteLine("PASS: modal left flyout and screen-edge fallback; editor bounds, draft, selected and connected room preserved; Escape, managed/copy navigation and window move return the same sidebar.");
            Console.WriteLine(keyboardActive ? "PASS: modal activation and keyboard focus survive expand and Escape." : "LIMITATION: desktop did not activate the test window; routed Escape was checked without foreground focus.");
        }
    }

    private static void CaptureRoomSidebarFlyout(Window dialog, FrameworkElement flyout, string fileName)
    {
        if (Environment.GetEnvironmentVariable("ROOM_PANEL_SNAPSHOT_DIR") is not { Length: > 0 } directory) return;
        var content = (FrameworkElement)dialog.Content;
        var screenOffset = flyout.PointToScreen(new Point()) - content.PointToScreen(new Point());
        var dpi = VisualTreeHelper.GetDpi(content);
        var flyoutOffset = new Point(screenOffset.X / dpi.DpiScaleX, screenOffset.Y / dpi.DpiScaleY);
        var left = Math.Min(0, flyoutOffset.X); var top = Math.Min(0, flyoutOffset.Y);
        var width = Math.Max(content.ActualWidth, flyoutOffset.X + flyout.ActualWidth) - left;
        var height = Math.Max(content.ActualHeight, flyoutOffset.Y + flyout.ActualHeight) - top;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var dialogBounds = new Rect(new Point(-left, -top), content.RenderSize);
            drawing.DrawRectangle(dialog.Background, null, dialogBounds);
            drawing.DrawRectangle(new VisualBrush(content), null, dialogBounds);
            drawing.DrawRectangle(new VisualBrush(flyout), null, new Rect(new Point(flyoutOffset.X - left, flyoutOffset.Y - top), flyout.RenderSize));
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create(System.IO.Path.Combine(directory, fileName));
        png.Save(file);
    }

    private static void AssertOwnedRoomsPanel(Application application, Window owner, AssistantRoomProfile current, AssistantRoomProfile target)
    {
        var pending = new TaskCompletionSource<ManagedAssistantRoomList>();
        var queryCount = 0;
        var deleteCount = 0;
        CancellationToken pendingToken = default;
        var dialog = new AssistantRoomProfilesWindow([current, target], current.Id, () => current.Id, current.ServerUrl, "111111111",
            (_, _, _) => throw new InvalidOperationException("查询不应保存档案"), _ => throw new InvalidOperationException("查询不应移除档案"),
            null, null, (server, ct) =>
            {
                if (server == "https://empty.example.test") return Task.FromResult(new ManagedAssistantRoomList([]));
                if (server == "https://unavailable.example.test") throw new InvalidOperationException("测试服务器不可达，请重试。");
                if (server != current.ServerUrl) throw new InvalidOperationException("查询服务器与当前编辑不一致");
                if (++queryCount == 1) return Task.FromResult(new ManagedAssistantRoomList([
                    new(current.RoomCode, true), new("QARM42", false, [new("111111111", "测试成员"), new("222222222", "")], ViaMembership: true), new("QB4R44", true)]));
                pendingToken = ct;
                return pending.Task;
            }, (server, code, member) =>
            {
                if (server != current.ServerUrl || code != "QARM42" || !member)
                    throw new InvalidOperationException("删除必须使用所选房间的成员凭据");
                deleteCount++;
                return Task.CompletedTask;
            }) { Owner = owner };
        Exception? failure = null;
        application.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try
            {
                var count = (TextBlock)dialog.FindName("RoomBookCountText");
                var name = (TextBox)dialog.FindName("RoomNameBox");
                var manage = (Button)dialog.FindName("ManageRoomsButton");
                var back = (Button)dialog.FindName("BackToProfilesButton");
                var query = (Button)dialog.FindName("RefreshManagedRoomsButton");
                var server = (TextBox)dialog.FindName("ManagedServerBox");
                var list = (ListBox)dialog.FindName("ManagedRoomList");
                var sidebar = (DockPanel)dialog.FindName("ProfileSidebar");
                var profiles = (ListBox)dialog.FindName("ProfilesList");
                var delete = (Button)dialog.FindName("DeleteManagedRoomButton");
                var title = (TextBlock)dialog.FindName("ManagedQueryTitle");
                var detail = (TextBlock)dialog.FindName("ManagedQueryDetail");
                var queryState = (Border)dialog.FindName("ManagedQueryState");
                var footerStatus = (TextBlock)dialog.FindName("ResultText");
                static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (count.Text != "2/15" || !Equals(count.ToolTip, "已保存 2 / 15 个房间")) throw new InvalidOperationException("档案窗口应显示 15 个上限");
                name.Text = "未保存编辑";
                profiles.IsEnabled = false;
                profiles.ApplyTemplate();
                if (profiles.Template.FindName("ListSurface", profiles) is not Border { Background: SolidColorBrush surface } || surface.Color.A != 0)
                    throw new InvalidOperationException("禁用档案列表时背景应保持透明");
                profiles.IsEnabled = true;
                Click(manage);
                if (sidebar.IsVisible || !back.IsVisible || !list.IsVisible || list.Items.Count != 3 || delete.IsEnabled)
                    throw new InvalidOperationException("应使用完整面板显示服务器房间，等待选择后才允许删除");
                list.SelectedIndex = 0;
                if (delete.IsEnabled) throw new InvalidOperationException("本机或当前房间不可删除");
                list.SelectedIndex = 1;
                if (!delete.IsEnabled) throw new InvalidOperationException("空闲登记应可删除");
                var members = (ItemsControl)dialog.FindName("ManagedMembersList");
                dialog.UpdateLayout();
                var roster = members.Items.OfType<OwnedAssistantRoomMember>().ToArray();
                if (!members.IsVisible || roster.Length != 2 || roster[0] != new OwnedAssistantRoomMember("111111111", "测试成员")
                    || roster[1] != new OwnedAssistantRoomMember("222222222", "昵称未记录"))
                    throw new InvalidOperationException($"选中登记应显示成员 UID、昵称和未知状态；Visible={members.IsVisible}, Items={roster.Length}, Selected={list.SelectedIndex}");
                CaptureRoomPanel(dialog, "room-panel-members.png", 1);
                list.SelectedIndex = 2;
                if (delete.IsEnabled) throw new InvalidOperationException("使用中的房间不可删除");
                CaptureRoomPanel(dialog, "room-panel-results.png", 1);
                CaptureRoomPanel(dialog, "room-panel-results-250.png", 2.5);
                list.SelectedIndex = 1;
                var warning = AssistantRoomProfilesWindow.DescribeServerRoomDeletion("QARM42", "示例房间", current.ServerUrl);
                if (!new[] { "QARM42", current.ServerUrl, "所有成员", "无法再用", "本机房间档案", "历史日志不会删除" }.All(warning.Contains))
                    throw new InvalidOperationException("确认文字缺少房号、服务器、影响或保留范围");
                AnswerServerDeletion(dialog, delete, confirm: false);
                if (deleteCount != 0 || list.Items.Count != 3) throw new InvalidOperationException("取消不得发出删除");
                AnswerServerDeletion(dialog, delete, confirm: true);
                if (deleteCount != 1 || list.Items.Count != 2 || !footerStatus.Text.Contains("已删除") || count.Text != "2/15" || !Equals(count.ToolTip, "已保存 2 / 15 个房间"))
                    throw new InvalidOperationException("确认后只删除服务器登记，保持本机档案不变");

                Click(query);
                if (query.IsEnabled || !back.IsEnabled || !server.IsEnabled || !title.Text.Contains("正在查询") || list.IsVisible)
                    throw new InvalidOperationException("等待查询时应显示状态并允许修改地址或返回");
                server.Text = "https://empty.example.test";
                if (!pendingToken.IsCancellationRequested || list.Items.Count != 0 || delete.IsVisible)
                    throw new InvalidOperationException("改服务器时应取消查询并清空旧结果");
                Click(query);
                pending.SetResult(new ManagedAssistantRoomList([new("OLD001", false)]));
                application.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                if (!queryState.IsVisible || !title.Text.Contains("没有查到") || !detail.Text.Contains("保存已有房间") || list.IsVisible || delete.IsVisible || footerStatus.IsVisible)
                    throw new InvalidOperationException("空结果应给出补齐本机凭据的说明，迟到的查询响应不得覆盖新结果");
                CaptureRoomPanel(dialog, "room-panel-empty.png", 1);
                dialog.Width = dialog.MinWidth;
                dialog.Height = dialog.MinHeight;
                dialog.UpdateLayout();
                if (query.ActualWidth < 86 || back.ActualWidth <= 0 || queryState.ActualHeight <= 0
                    || queryState.TransformToAncestor(dialog).TransformBounds(new Rect(queryState.RenderSize)).Bottom > dialog.ActualHeight)
                    throw new InvalidOperationException("最小窗口应容纳查询、返回和提示卡片");
                CaptureRoomPanel(dialog, "room-panel-compact-250.png", 2.5);
                server.Text = "https://unavailable.example.test";
                Click(query);
                if (title.Text != "查询失败" || !detail.Text.Contains("重试") || !query.IsEnabled || footerStatus.IsVisible)
                    throw new InvalidOperationException("失败应在查询区说明原因并允许重试");
                server.Text = "invalid";
                Click(query);
                if (title.Text != "服务器地址无效" || !query.IsEnabled)
                    throw new InvalidOperationException("地址无效应显示可修正的提示");
                pending = new();
                server.Text = current.ServerUrl;
                Click(query);
                Click(back);
                if (!pendingToken.IsCancellationRequested || !name.IsVisible || name.Text != "未保存编辑" || !sidebar.IsVisible)
                    throw new InvalidOperationException("返回档案应取消查询并保留未保存的编辑内容");
                pending.SetCanceled(pendingToken);
            }
            catch (Exception ex) { failure = ex; }
            finally { dialog.Close(); }
        }));
        dialog.ShowDialog();
        if (failure is not null) throw failure;
        Console.WriteLine("PASS: owned room panel covers populated, empty, loading and error states, protects rooms, and preserves drafts.");
    }

    private static void AnswerServerDeletion(Window dialog, Button button, bool confirm)
    {
        var answered = false;
        var timer = new DispatcherTimer(DispatcherPriority.Normal, dialog.Dispatcher) { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            var popup = FindWindow("#32770", "删除服务器房间");
            if (popup == IntPtr.Zero) return;
            GetWindowThreadProcessId(popup, out var pid);
            if (pid != Environment.ProcessId) return;
            answered = PostMessage(popup, 0x0111, (IntPtr)(confirm ? 6 : 7), IntPtr.Zero); // WM_COMMAND: IDYES or IDNO
            timer.Stop();
        };
        timer.Start();
        try { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
        finally { timer.Stop(); }
        if (!answered) throw new InvalidOperationException("删除前必须弹出确认窗口");
    }

    private static void CaptureRoomPanel(Window dialog, string fileName, double scale)
    {
        if (Environment.GetEnvironmentVariable("ROOM_PANEL_SNAPSHOT_DIR") is not { Length: > 0 } directory) return;
        dialog.UpdateLayout();
        var content = (FrameworkElement)dialog.Content;
        var surface = new DrawingVisual();
        using (var drawing = surface.RenderOpen())
        {
            var bounds = new Rect(content.RenderSize);
            drawing.DrawRectangle(dialog.Background, null, bounds);
            // 限定到窗口客户区，避免滚动区外的子元素撑大画刷边界、压扁整张截图。
            drawing.DrawRectangle(new VisualBrush(content) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds }, null, bounds);
        }
        var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth * scale),
            (int)Math.Ceiling(content.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        image.Render(surface);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
        System.IO.Directory.CreateDirectory(directory);
        using var output = System.IO.File.Create(System.IO.Path.Combine(directory, fileName));
        png.Save(output);
    }

    private static void AssertRoomProfilesEditor(Application application, MainViewModel vm, AssistantRoomProfile current, AssistantRoomProfile target)
    {
        var manager = new AssistConfigManager();
        typeof(MainViewModel).GetField("_configManager", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, manager);
        Exception? failure = null;
        var checkedEditor = false;
        application.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = application.Windows.OfType<AssistantRoomProfilesWindow>().SingleOrDefault();
            try
            {
                if (dialog is null) throw new InvalidOperationException("缺少房间档案窗口");
                var profiles = (ListBox)dialog.FindName("ProfilesList");
                var server = (TextBox)dialog.FindName("ServerBox");
                var count = (ComboBox)dialog.FindName("ExpectedCountBox");
                var currentMarker = RoomMarker(profiles, current);
                var otherMarker = RoomMarker(profiles, target);
                if (!current.IsLocalRoom || !current.IsActiveRoom || currentMarker.Visibility != Visibility.Visible
                    || currentMarker.Text != "当前" || !Equals(currentMarker.ToolTip, "当前房间 · 不可删除") || otherMarker.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("未连接时应标识当前房间，并保留本机房间标识");
                vm.IsConnected = true;
                if (currentMarker.Text != "已连接" || !Equals(currentMarker.ToolTip, "已连接房间 · 不可删除"))
                    throw new InvalidOperationException("连接后当前房间标识应即时更新");
                vm.IsConnected = false;
                if (currentMarker.Text != "当前" || !Equals(currentMarker.ToolTip, "当前房间 · 不可删除"))
                    throw new InvalidOperationException("断开后不能继续显示连接中");
                if (server.Text != current.ServerUrl || !server.IsReadOnly || !count.IsEnabled)
                    throw new InvalidOperationException("当前档案需显示服务器并允许修改人数");
                var remove = (Button)dialog.FindName("RemoveProfileButton");
                if (remove.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("本机设置对应的当前房间不能移除");
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!vm.Config!.RoomProfiles.Any(room => room.Id == current.Id))
                    throw new InvalidOperationException("当前房间不应被移除");
                profiles.SelectedItem = target;
                if (server.IsReadOnly || server.Text != target.ServerUrl || !Equals(count.SelectedItem, target.ExpectedHoeingPlayers))
                    throw new InvalidOperationException("切换编辑对象后，未加载该房间的地址和开锄人数");
                var details = (TextBlock)dialog.FindName("HoeingSummary");
                if (!details.Text.Contains("周末路线") || !((TextBlock)dialog.FindName("OnlineSchedule")).Text.Contains("20:00"))
                    throw new InvalidOperationException("缺少档案自身的联机设置信息");
                var note = (TextBox)dialog.FindName("RoomNoteBox");
                if (note.Text != target.Note) throw new InvalidOperationException("应显示房间自己的备注");
                note.Text = "阿明、阿华、阿乐";
                if (Environment.GetEnvironmentVariable("ROOM_PROFILES_SNAPSHOT") is { Length: > 0 } shot)
                {
                    dialog.UpdateLayout();
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth),
                        (int)Math.Ceiling(dialog.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(dialog);
                    var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var output = System.IO.File.Create(shot);
                    png.Save(output);
                }
                count.SelectedItem = 2;
                ((Button)dialog.FindName("SaveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var saved = manager.Load();
                if (saved.ActiveRoomProfileId != current.Id || saved.ExpectedHoeingPlayers != current.ExpectedHoeingPlayers
                    || saved.RoomProfiles.Single(room => room.Id == target.Id).ExpectedHoeingPlayers != 2
                    || saved.RoomProfiles.Single(room => room.Id == target.Id).Note != "阿明、阿华、阿乐"
                    || saved.RoomProfiles.Single(room => room.Id == current.Id).Note != "")
                    throw new InvalidOperationException("保存人数和备注须保留其他房间的设置");
                if (!dialog.IsVisible || ((AssistantRoomProfile)profiles.SelectedItem).ExpectedHoeingPlayers != 2)
                    throw new InvalidOperationException("保存后窗口应保持打开并选中更新后的档案");
                count.SelectedItem = 3;
                note.Text = "周末队友";
                ((Button)dialog.FindName("SaveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var savedAgain = manager.Load().RoomProfiles.Single(room => room.Id == target.Id);
                if (!dialog.IsVisible || savedAgain.ExpectedHoeingPlayers != 3 || savedAgain.Note != "周末队友")
                    throw new InvalidOperationException("同一窗口中应能再次保存档案备注");
                checkedEditor = true;
            }
            catch (Exception ex) { failure = ex; }
            finally { if (dialog is { IsVisible: true }) dialog.Close(); }
        }));
        vm.OpenAssistantRoomsCommand.Execute(null);
        if (failure is not null) throw failure;
        if (!checkedEditor) throw new InvalidOperationException("没有运行档案窗口验证");
        Console.WriteLine("PASS: the real profile editor shows separate addresses, editable player counts, and profile settings.");
    }

    private static void AssertLegacyRoomNumber(Application application, MainViewModel vm)
    {
        var config = vm.Config!;
        var legacy = new AssistantRoomProfile { Id = "legacy-draft", Name = "旧房间示例", ServerUrl = "https://legacy.example.test",
            Password = "fixture", TeamUids = ["111111111", "222222222"] };
        config.RoomProfiles.Add(legacy);
        var expected = AssistConfigManager.GenerateControlRoomCode(legacy.TeamUids);
        Exception? failure = null;
        var persisted = false;
        application.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = application.Windows.OfType<AssistantRoomProfilesWindow>().SingleOrDefault();
            try
            {
                if (dialog is null) throw new InvalidOperationException("缺少房间档案窗口");
                var code = (TextBox)dialog.FindName("RoomCodeBox");
                var uids = (TextBox)dialog.FindName("MemberUidsBox");
                var profiles = (ListBox)dialog.FindName("ProfilesList");
                ((Button)dialog.FindName("NewProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var note = (TextBox)dialog.FindName("RoomNoteBox");
                if (note.Text.Length != 0) throw new InvalidOperationException("新增房间的备注应为空");
                uids.Text = "222222222，111111111, 222222222";
                if (code.Text != expected) throw new InvalidOperationException("添加档案时应按成员 UID 自动计算旧房间号");
                ((TextBox)dialog.FindName("RoomNameBox")).Text = "新房间示例";
                ((PasswordBox)dialog.FindName("RoomPasswordBox")).Password = "fixture";
                ((Button)dialog.FindName("CreateRoomButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var status = (TextBlock)dialog.FindName("ResultText");
                if (!status.Text.Contains("联网模式")) throw new InvalidOperationException("自动号码不应阻挡建新房流程");
                note.Text = "新增房间队友";
                ((Button)dialog.FindName("SaveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var added = new AssistConfigManager().Load().RoomProfiles.Single(room => room.Name == "新房间示例");
                if (added.Note != "新增房间队友" || !dialog.IsVisible)
                    throw new InvalidOperationException("新增房间时应保存备注并保留窗口");
                profiles.SelectedItem = config.RoomProfiles.Single(room => room.Id == "target");
                if (code.Text != "B98765") throw new InvalidOperationException("加载已有档案时应保留服务器房间号");
                uids.Text = "111111111, 222222222";
                if (code.Text != expected) throw new InvalidOperationException("修改已有档案的成员名单应重新计算房间号");
                profiles.SelectedItem = legacy;
                if (code.Text != expected) throw new InvalidOperationException("加载空房间号的档案时未自动填号");
                uids.Text = "222222222";
                if (code.Text.Length != 0) throw new InvalidOperationException("名单缺少本机 UID 时应清除自动号码");
                uids.Text = "111111111, 333333333";
                var updated = AssistConfigManager.GenerateControlRoomCode(["111111111", "333333333"]);
                if (code.Text != updated || updated == expected) throw new InvalidOperationException("名单变化后未重新计算房间号");
                note.Text = "旧房间队友";
                ((Button)dialog.FindName("SaveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var saved = new AssistConfigManager().Load();
                persisted = saved.RoomProfiles.Single(room => room.Id == legacy.Id).RoomCode == updated
                    && saved.RoomProfiles.Single(room => room.Id == legacy.Id).Note == "旧房间队友"
                    && saved.ActiveRoomProfileId == config.ActiveRoomProfileId;
                if (!dialog.IsVisible) throw new InvalidOperationException("保存后窗口不应关闭");
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                timer.Tick += (_, _) =>
                {
                    var confirmation = FindWindow("#32770", "移除本机档案");
                    if (confirmation == IntPtr.Zero) return;
                    GetWindowThreadProcessId(confirmation, out var processId);
                    if (processId != (uint)Environment.ProcessId) return;
                    timer.Stop();
                    PostMessage(confirmation, 0x0111, (IntPtr)6, IntPtr.Zero); // WM_COMMAND, IDYES
                };
                timer.Start();
                try { ((Button)dialog.FindName("RemoveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
                finally { timer.Stop(); }
                if (!dialog.IsVisible || config.RoomProfiles.Any(room => room.Id == legacy.Id)
                    || ((AssistantRoomProfile)profiles.SelectedItem).Id != config.ActiveRoomProfileId)
                    throw new InvalidOperationException("移除后窗口应保持打开并选中当前房间");
                if (((Button)dialog.FindName("RemoveProfileButton")).Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("移除后当前房间仍须受到保护");
            }
            catch (Exception ex) { failure = ex; }
            finally { if (dialog is { IsVisible: true }) dialog.Close(); }
        }));
        vm.OpenAssistantRoomsCommand.Execute(null);
        if (failure is not null) throw failure;
        if (!persisted) throw new InvalidOperationException("应保存自动计算的旧号码并保留当前房间");
        Console.WriteLine("PASS: UID edits recalculate room numbers; saving and removing keep the editor open.");
    }

    private static void AssertFixedLocalRoom(Application application, MainViewModel vm)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var configField = typeof(MainViewModel).GetField("_config", flags)!;
        var legacyConfig = new AssistConfig { PlayerUid = "111111111", TeamUids = ["111111111"], ControlRoomPassword = "fixture" };
        if (!legacyConfig.EnsureRoomProfiles() || legacyConfig.LocalRoomProfileId != legacyConfig.ActiveRoomProfileId)
            throw new InvalidOperationException("原始旧格式迁移时应保留本机房间身份");
        var unresolved = new AssistConfig { ActiveRoomProfileId = "missing", RoomProfiles = [new AssistantRoomProfile { Id = "other" }] };
        var ensureLocal = typeof(AssistConfig).GetMethod("EnsureLocalRoomProfile", flags)!;
        if ((bool)ensureLocal.Invoke(unresolved, null)! || unresolved.LocalRoomProfileId.Length != 0)
            throw new InvalidOperationException("原设置没有可唯一确定的当前房间时不得猜测本机房间");
        var original = vm.Config!;
        var home = new AssistantRoomProfile { Id = "home", Name = "本机测试房间", RoomCode = AssistConfigManager.GenerateControlRoomCode(["111111111", "222222222"]),
            ServerUrl = "https://home.example.test", Password = "home-password", TeamUids = ["111111111", "222222222"] };
        var other = new AssistantRoomProfile { Id = "other", Name = "当前测试房间", RoomCode = "OTHER1",
            ServerUrl = "https://other.example.test", Password = "other-password", TeamUids = ["111111111", "333333333"] };
        var config = new AssistConfig { PlayerUid = "111111111", PlayerName = "测试", StandaloneMode = true,
            RoomProfiles = [home, other], ActiveRoomProfileId = other.Id, LocalRoomProfileId = home.Id };
        other.ApplyTo(config);
        configField.SetValue(vm, config);
        try
        {
            Exception? failure = null;
            application.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = application.Windows.OfType<AssistantRoomProfilesWindow>().Single();
                try
                {
                    var profiles = (ListBox)dialog.FindName("ProfilesList");
                    var activeMarker = RoomMarker(profiles, other);
                    var localMarker = RoomMarker(profiles, home);
                    vm.IsConnected = true;
                    if (!other.IsActiveRoom || other.IsLocalRoom || activeMarker.Visibility != Visibility.Visible
                        || activeMarker.Text != "已连接" || !Equals(activeMarker.ToolTip, "已连接房间 · 不可删除") || localMarker.Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("当前连接与本机房间不同时应分别标识");
                    var activeRemove = (Button)dialog.FindName("RemoveProfileButton");
                    if (activeRemove.Visibility != Visibility.Collapsed) throw new InvalidOperationException("当前连接房间不可删除");
                    activeRemove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!config.RoomProfiles.Contains(other)) throw new InvalidOperationException("当前连接房间不应被移除");
                    ((TextBox)dialog.FindName("RoomNoteBox")).Text = "当前房间成员";
                    ((Button)dialog.FindName("SaveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    other = (AssistantRoomProfile)profiles.SelectedItem;
                    if (other.Note != "当前房间成员") throw new InvalidOperationException("当前房间备注应可保存");
                    vm.IsConnected = false;
                    profiles.SelectedItem = home;
                    var hint = ((TextBlock)dialog.FindName("EditorHint")).Text;
                    if (!home.IsLocalRoom || !hint.Contains("不可删除") || !hint.Contains("设置页面中的「本机设置」"))
                        throw new InvalidOperationException("本机房间应说明不可删除，并标明在设置页面中的本机设置修改");
                    var remove = (Button)dialog.FindName("RemoveProfileButton");
                    if (remove.Visibility != Visibility.Collapsed) throw new InvalidOperationException("本机房间不应显示移除按钮");
                    remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!config.RoomProfiles.Contains(home)) throw new InvalidOperationException("切房后本机房间被移除");
                    ((TextBox)dialog.FindName("RoomNoteBox")).Text = "本机房间成员";
                    ((Button)dialog.FindName("SaveProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    home = (AssistantRoomProfile)profiles.SelectedItem;
                    var saved = new AssistConfigManager().Load();
                    if (saved.RoomProfiles.Single(room => room.Id == home.Id).Note != "本机房间成员"
                        || saved.RoomProfiles.Single(room => room.Id == other.Id).Note != "当前房间成员")
                        throw new InvalidOperationException("本机与当前房间的备注应分别保存");
                }
                catch (Exception ex) { failure = ex; }
                finally { dialog.Close(); }
            }));
            vm.OpenAssistantRoomsCommand.Execute(null);
            if (failure is not null) throw failure;

            // 旧版“本机设置”编辑的是当前房间；首次加载须自动固定该房间。
            config.LocalRoomProfileId = "";
            config.ActiveRoomProfileId = home.Id;
            home.ApplyTo(config);
            var legacyJson = System.Text.Json.JsonSerializer.SerializeToNode(config)!.AsObject();
            legacyJson.Remove("localRoomProfileId");
            System.IO.File.WriteAllText(System.IO.Path.Combine(AssistantDataDirectory.Root, "assistant-config.json"), legacyJson.ToJsonString());
            var manager = new AssistConfigManager();
            config = manager.Load();
            if (config.LocalRoomProfileId != home.Id || manager.Load().LocalRoomProfileId != home.Id)
                throw new InvalidOperationException("旧配置应自动固定并保存原本机设置中的房间");
            home = config.LocalRoomProfile!;
            other = config.RoomProfiles.Single(room => room.Id == other.Id);
            other.ApplyTo(config);
            config.ActiveRoomProfileId = other.Id;
            if (!manager.TrySave(config)) throw new InvalidOperationException("切房后未能保存隔离配置");
            config = manager.Load();
            home = config.LocalRoomProfile!;
            other = config.ActiveRoomProfile!;
            configField.SetValue(vm, config);
            application.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = application.Windows.OfType<AssistantRoomProfilesWindow>().Single();
                try
                {
                    var profiles = (ListBox)dialog.FindName("ProfilesList");
                    profiles.SelectedItem = home;
                    if (dialog.FindName("SetLocalProfileButton") is not null || !home.IsLocalRoom
                        || ((Button)dialog.FindName("RemoveProfileButton")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("自动接续的本机房间应保持标识和保护，不能显示手动指定按钮");
                }
                catch (Exception ex) { failure = ex; }
                finally { dialog.Close(); }
            }));
            vm.OpenAssistantRoomsCommand.Execute(null);
            if (failure is not null) throw failure;

            const string newServer = "https://new-home.example.test";
            var expectedHomeCode = AssistConfigManager.GenerateControlRoomCode(["111111111", "444444444"]);
            application.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var settings = application.Windows.OfType<SettingsWindow>().Single();
                try
                {
                    if (((PasswordBox)settings.FindName("PasswordBox")).Password != home.Password)
                        throw new InvalidOperationException("本机设置应始终显示本机房间");
                    var address = (TextBox)settings.FindName("ServerUrlBox");
                    if (address.IsReadOnly || address.Text != home.ServerUrl)
                        throw new InvalidOperationException("本机设置应允许编辑本机房间的服务器地址");
                    var save = (Button)settings.FindName("SaveButton");
                    address.Text = "ftp://invalid.example.test";
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!settings.IsVisible || string.IsNullOrEmpty(((TextBlock)settings.FindName("ErrorText")).Text))
                        throw new InvalidOperationException("无效地址应提示错误并保留编辑窗口");
                    address.Text = newServer + "/hub/";
                    ((TextBox)settings.FindName("TeamUidsBox")).Text = "111111111, 444444444";
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception ex) { failure = ex; }
                finally { if (settings.IsVisible) settings.Close(); }
            }));
            vm.RoomCode = config.EffectiveRoomCode;
            vm.OpenRoomSettingsCommand.Execute(null);
            if (failure is not null) throw failure;
            var savedSettings = manager.Load();
            if (savedSettings.LocalRoomProfileId != home.Id || savedSettings.LocalRoomProfile?.RoomCode != expectedHomeCode
                || savedSettings.LocalRoomProfile.ServerUrl != newServer || savedSettings.ActiveRoomProfileId != other.Id
                || savedSettings.ServerUrl != other.ServerUrl || savedSettings.EffectiveRoomCode != other.RoomCode
                || savedSettings.ControlRoomPassword != other.Password || savedSettings.LocalRoomProfile.Note != "本机房间成员"
                || savedSettings.ActiveRoomProfile?.Note != "当前房间成员")
                throw new InvalidOperationException("保存后应保留房间身份和备注，并只更新本机房间的地址和成员");
            var connectedConfig = System.Text.Json.JsonSerializer.Deserialize<AssistConfig>(System.Text.Json.JsonSerializer.Serialize(config))!;
            connectedConfig.ActiveRoomProfileId = home.Id;
            connectedConfig.LocalRoomProfile!.ApplyTo(connectedConfig);
            var connectedSettings = (SettingsWindow)Activator.CreateInstance(typeof(SettingsWindow), flags, null, [connectedConfig], null)!;
            try
            {
                ((TextBox)connectedSettings.FindName("ServerUrlBox")).Text = newServer;
                var build = typeof(SettingsWindow).GetMethod("BuildConfig", flags)!;
                var addressOnly = (AssistConfig?)build.Invoke(connectedSettings, null);
                if (addressOnly?.ServerUrl != newServer || addressOnly.LocalRoomProfile?.ServerUrl != newServer
                    || addressOnly.EffectiveRoomCode != home.RoomCode)
                    throw new InvalidOperationException("单独改地址应同步活动连接地址，并保留原房间号");
                ((TextBox)connectedSettings.FindName("TeamUidsBox")).Text = "111111111, 444444444";
                var updated = (AssistConfig?)build.Invoke(connectedSettings, null)
                    ?? throw new InvalidOperationException("连接本机房间时应允许修改成员 UID");
                var expectedCode = AssistConfigManager.GenerateControlRoomCode(["111111111", "444444444"]);
                if (updated.EffectiveRoomCode != expectedCode || updated.LocalRoomProfile?.RoomCode != expectedCode
                    || updated.ServerUrl != newServer || updated.LocalRoomProfile.ServerUrl != newServer
                    || !updated.TeamUids.Contains("444444444"))
                    throw new InvalidOperationException("保存本机设置后当前房间和本机档案应同步更新");
            }
            finally { connectedSettings.Close(); }
            configField.SetValue(vm, savedSettings);
            application.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = application.Windows.OfType<AssistantRoomProfilesWindow>().Single();
                try
                {
                    var profiles = (ListBox)dialog.FindName("ProfilesList");
                    profiles.SelectedItem = savedSettings!.LocalRoomProfile;
                    if (((TextBox)dialog.FindName("ServerBox")).Text != newServer)
                        throw new InvalidOperationException("重新打开房间管理后应显示本机设置保存的新服务器地址");
                    var code = ((TextBox)dialog.FindName("RoomCodeBox")).Text;
                    if (code != AssistConfigManager.GenerateControlRoomCode(["111111111", "444444444"]))
                        throw new InvalidOperationException("重新打开房间管理后应显示本机设置更新的房间号");
                }
                catch (Exception ex) { failure = ex; }
                finally { dialog.Close(); }
            }));
            vm.OpenAssistantRoomsCommand.Execute(null);
            if (failure is not null) throw failure;
            Console.WriteLine("PASS: fixed local room stays protected after switching; local settings update its saved room code.");
        }
        finally { configField.SetValue(vm, original); }
    }

    private static void AssertAssistantRoomPopup(MainWindow window, AssistantRoomProfile current, AssistantRoomProfile target)
    {
        var trigger = (Button)window.FindName("HeaderRoomButton");
        var popup = (Popup)window.FindName("AssistantRoomPopup");
        var list = (ListBox)window.FindName("AssistantRoomSelector");
        var confirm = (Button)window.FindName("ConfirmAssistantRoomSwitchButton");
        if (popup.IsOpen || list.IsVisible || popup.PlacementTarget != trigger)
            throw new InvalidOperationException("房间列表不得常驻成员区，须锚定到右上角房间号");
        trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        if (!popup.IsOpen || !list.IsVisible || list.Items.Count != 2 || list.SelectedItem != current)
            throw new InvalidOperationException("点击房间号应打开面板并选中当前档案");
        list.UpdateLayout();
        var item = list.ItemContainerGenerator.ContainerFromItem(target) as ListBoxItem
            ?? throw new InvalidOperationException("房间下拉列表项未生成");
        var presenter = FindChild<ContentPresenter>(item) ?? throw new InvalidOperationException("房间列表内容未生成");
        var template = presenter.ContentTemplate ?? throw new InvalidOperationException("房间列表模板未生成");
        var name = (TextBlock)template.FindName("RoomChoiceName", presenter);
        var note = (TextBlock)template.FindName("RoomChoiceNote", presenter);
        var code = (TextBlock)template.FindName("RoomChoiceCode", presenter);
        static Rect RowBounds(FrameworkElement element, Visual root) => new(element.TransformToAncestor(root).Transform(new Point()), element.RenderSize);
        var nameBounds = RowBounds(name, item); var noteBounds = RowBounds(note, item); var codeBounds = RowBounds(code, item);
        if (note.Text != target.Note || note.ActualWidth <= 0 || name.MaxWidth != 110
            || name.TextTrimming != TextTrimming.CharacterEllipsis || note.TextTrimming != TextTrimming.CharacterEllipsis
            || noteBounds.Left < nameBounds.Right + 7 || codeBounds.Left < noteBounds.Right + 9
            || codeBounds.Right > item.ActualWidth || ((FrameworkElement)popup.Child).Width != 330)
            throw new InvalidOperationException("房间名称、备注和房间号应保持间距、截断长文本且不改变菜单宽度");
        list.SelectedItem = target;
        list.UpdateLayout();
        var currentItem = list.ItemContainerGenerator.ContainerFromItem(current) as ListBoxItem
            ?? throw new InvalidOperationException("当前登录房间列表项未生成");
        var goldText = window.FindResource("GoldText").ToString();
        var whiteText = window.FindResource("White").ToString();
        if (currentItem.Foreground.ToString() != goldText || item.Foreground.ToString() != whiteText)
            throw new InvalidOperationException("点其他未登录房间时，当前登录房间必须保持金黄色，未登录房间必须保持白色");
        if (confirm.CommandParameter != target || confirm.Command == null || !confirm.IsEnabled
            || window.ViewModel.ActiveRoomProfile != current)
            throw new InvalidOperationException("选择候选房间只更新切换参数，不得直接替换当前档案");
        if (window.ViewModel.ViewedRoomProfileId != target.Id)
            throw new InvalidOperationException("点未登录房间应同步切换到该房间的只读查看视图");
        var allRoomsBtn = (Button)window.FindName("AllRoomsViewButton");
        allRoomsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!window.ViewModel.IsViewingAllRooms)
            throw new InvalidOperationException("点击「所有房间」入口应切回所有房间汇总视图");
        if (Environment.GetEnvironmentVariable("ROOM_POPUP_SNAPSHOT") is { Length: > 0 } shot)
        {
            var panel = (FrameworkElement)popup.Child;
            panel.UpdateLayout();
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)Math.Ceiling(panel.ActualWidth + panel.Margin.Left + panel.Margin.Right),
                (int)Math.Ceiling(panel.ActualHeight + panel.Margin.Top + panel.Margin.Bottom), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(panel);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var output = System.IO.File.Create(shot);
            png.Save(output);
        }
        var source = PresentationSource.FromVisual(list) ?? throw new InvalidOperationException("面板未连接到 WPF 渲染源");
        list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        if (popup.IsOpen) throw new InvalidOperationException("Esc 应关闭房间面板");
        trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        if (!popup.IsOpen || list.SelectedItem != current)
            throw new InvalidOperationException("重开面板不得恢复未确认的候选房间");
        popup.IsOpen = false;
        Console.WriteLine("PASS: header room popup opens, binds the chosen room, closes with Escape and resets selection.");
    }

    private static void AssertAssistantRoomPopupAfterProfileChanges(MainWindow window, AssistantRoomProfile current, int expectedCount)
    {
        var trigger = (Button)window.FindName("HeaderRoomButton");
        var popup = (Popup)window.FindName("AssistantRoomPopup");
        var list = (ListBox)window.FindName("AssistantRoomSelector");
        var confirm = (Button)window.FindName("ConfirmAssistantRoomSwitchButton");
        trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        if (!popup.IsOpen || !list.IsVisible || list.Items.Count != expectedCount
            || list.SelectedItem is not AssistantRoomProfile selected || selected.Id != current.Id)
            throw new InvalidOperationException($"增删改档案后重开房间面板异常：count={list.Items.Count} expected={expectedCount}");
        var added = list.Items.OfType<AssistantRoomProfile>().Last();
        list.SelectedItem = added;
        if (!ReferenceEquals(confirm.CommandParameter, added) || !confirm.IsEnabled)
            throw new InvalidOperationException("增删改档案后选择新房间时，切换按钮未正确绑定目标");
        popup.IsOpen = false;
        Console.WriteLine("PASS: header room popup reopens cleanly after adding/editing room profiles.");
    }

    private static TextBlock RoomMarker(ListBox profiles, AssistantRoomProfile room)
    {
        profiles.UpdateLayout();
        var item = profiles.ItemContainerGenerator.ContainerFromItem(room) as ListBoxItem
            ?? throw new InvalidOperationException("房间列表项未生成");
        var presenter = FindChild<ContentPresenter>(item)
            ?? throw new InvalidOperationException("房间列表内容未生成");
        return presenter.ContentTemplate?.FindName("CurrentRoomMarker", presenter) as TextBlock
            ?? throw new InvalidOperationException("缺少当前房间标识");
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindChild<T>(child) is T nested) return nested;
        }
        return null;
    }
}
