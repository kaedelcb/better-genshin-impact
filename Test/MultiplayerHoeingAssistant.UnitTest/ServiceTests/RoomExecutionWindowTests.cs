using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

[Collection("MultiRoomWpf")]
public sealed class RoomExecutionWindowTests
{
    [Fact]
    public void OlderBgiCanRunWithNoRulesButNeverSilentlyDropsRequiredOverrides()
    {
        using var client = new BgiExternalClient();
        Assert.True(client.CanUseRoomExecutionRules(null));
        Assert.True(client.CanUseRoomExecutionRules("""{"Values":{},"RoomType":"hoeing"}"""));
        Assert.False(client.CanUseRoomExecutionRules("""{"Values":{"fightTimeoutSeconds":"30"},"RoomType":"hoeing"}"""));
        Assert.False(client.CanUseRoomExecutionRules("broken"));
        Assert.True(client.CanUseRoomExecutionRules("""{"Values":{},"RoomType":"chuansan"}"""));
        Assert.False(client.CanUseRoomExecutionRules("""{"Values":{"fightTimeoutSeconds":"30"},"RoomType":"chuansan"}"""));
    }

    [Fact]
    public async Task LateReadCannotReplaceTheSelectedMembersSettings()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                static string Source([System.Runtime.CompilerServices.CallerFilePath] string source = "") => source;
                var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Source())!, "../../../MultiplayerHoeingAssistant/App.xaml"));
                var xaml = System.Xml.Linq.XDocument.Load(path);
                var ns = xaml.Root!.Name.Namespace;
                var resources = new System.Xml.Linq.XElement(ns + "ResourceDictionary",
                    new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
                    xaml.Root.Element(ns + "Application.Resources")!.Elements());
                app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
                var members = new[] { new OwnedAssistantRoomMember("1", "甲"), new OwnedAssistantRoomMember("2", "乙") };
                var room = new OwnedAssistantRoom("ABC123", false, members, RoomType: "hoeing");
                var profile = new AssistantRoomProfile { Id = "A", RoomCode = room.RoomCode, RoomType = "hoeing", TeamUids = ["1", "2"] };
                var first = new TaskCompletionSource<RoomExecutionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                var saves = 0;
                var host = new AssistantRoomProfilesWindow([profile], profile.Id, () => profile.Id, "https://example.test", "1",
                    (_, _, _) => { saves++; throw new InvalidOperationException(); }, _ => throw new InvalidOperationException())
                    { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
                host.Show();
                var window = new RoomExecutionSettingsWindow(host, profile, room, "hoeing", "1",
                    (query, _) => query.Uid == "1" ? first.Task : Task.FromResult(Result("2", "策略乙")), () => true);
                try
                {
                    var root = (DockPanel)window.Content;
                    var header = root.Children.OfType<WrapPanel>().Single();
                    header.Children.OfType<ComboBox>().First().SelectedIndex = 1;
                    var side = root.Children.OfType<DockPanel>().Single(p => p.Children.OfType<ListBox>().Any());
                    side.Children.OfType<ListBox>().Single().SelectedItem = "BGI 设置";
                    var panel = (StackPanel)root.Children.OfType<ScrollViewer>().Single().Content;
                    string Display() => ((Grid)panel.Children.OfType<Border>().Single().Child).Children.OfType<TextBlock>().Last().Text;
                    Assert.Equal("策略乙", Display());
                    first.SetResult(Result("1", "策略甲"));
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal("策略乙", Display());
                    Assert.Equal(0, saves);
                    var current = Result("1", "策略甲") with
                    {
                        Groups = ["G"], Bindings = ["G"], Session = "session", CanWrite = true,
                        Values = new("hoeing", "G", "rev", [], new() { ["战斗策略"] = "策略甲" }, new(), [], false,
                            new() { ["战斗策略"] = ["策略甲", "策略乙"] })
                    };
                    RoomExecutionChange? applied = null;
                    var editor = new RoomExecutionSettingsWindow(host, profile, room, "hoeing", "1",
                        (_, _) => Task.FromResult(current), () => true, change =>
                        {
                            applied = change;
                            return Task.FromResult(new RoomExecutionResult("ok", "已保存", current with
                            {
                                Values = current.Values with { Revision = "next", GroupValues = new() { ["战斗策略"] = "策略乙" } }
                            }));
                        });
                    try
                    {
                        var layout = (DockPanel)editor.Content;
                        var categories = layout.Children.OfType<DockPanel>().SelectMany(x => x.Children.OfType<ListBox>()).Single();
                        categories.SelectedItem = "配置组";
                        var content = (StackPanel)layout.Children.OfType<ScrollViewer>().Single().Content;
                        ComboBox Choice() => ((Grid)content.Children.OfType<Border>().Single().Child).Children.OfType<ComboBox>().Single();
                        Choice().SelectedItem = "策略乙";
                        categories.SelectedItem = "成员检查";
                        categories.SelectedItem = "配置组";
                        Assert.Equal("策略乙", Choice().SelectedItem);
                        Assert.Null(applied);
                        var preview = layout.Children.OfType<DockPanel>().SelectMany(x => x.Children.OfType<Button>()).Single(b => b.Content.ToString()!.StartsWith("预览修改"));
                        preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var save = content.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Single(b => b.Content.ToString() == "确认保存");
                        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.NotNull(applied);
                        Assert.Equal("rev", applied!.Revision);
                        Assert.Equal("策略乙", applied.Changes["战斗策略"]);
                        Assert.Equal("1", applied.Target.Uid);
                        Assert.Equal(Visibility.Collapsed, preview.Visibility);
                    }
                    finally { editor.Close(); }
                    var batch = new RoomExecutionSettingsWindow(host, profile, room, "hoeing", "1",
                        (query, _) => Task.FromResult(query.Uid == "1" ? current : current with
                        {
                            Uid = "2", InstanceId = "instance-2", Groups = ["H"], Bindings = ["H"],
                            Values = current.Values with { Group = "H", Revision = "H-rev", GroupValues = new() { ["战斗策略"] = "策略乙" } }
                        }), () => true, change =>
                        {
                            applied = change;
                            return Task.FromResult(new RoomExecutionResult("ok", "已保存", current with
                            {
                                Uid = "2", InstanceId = "instance-2", Values = current.Values with { Group = "H", Revision = "after" }
                            }));
                        });
                    try
                    {
                        applied = null;
                        var grid = (DockPanel)batch.Content;
                        grid.Children.OfType<DockPanel>().SelectMany(x => x.Children.OfType<ListBox>()).Single().SelectedItem = "批量配置";
                        var page = (StackPanel)grid.Children.OfType<ScrollViewer>().Single().Content;
                        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Click(page.Children.OfType<WrapPanel>().First().Children.OfType<Button>().First());
                        var check = page.Children.OfType<CheckBox>().Single();
                        check.IsChecked = true;
                        check.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                        Click(page.Children.OfType<Button>().Single());
                        Assert.Null(applied);
                        var apply = page.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Single(b => b.Content.ToString() == "确认保存");
                        Click(apply);
                        Assert.NotNull(applied);
                        Assert.Equal("2", applied!.Target.Uid);
                        Assert.Equal("H", applied.Target.GroupName);
                        Assert.Equal("H-rev", applied.Revision);
                        Assert.Equal("策略甲", applied.Changes["战斗策略"]);
                    }
                    finally { batch.Close(); }
                    var hostTask = new RoomExecutionTask("host-task", "锄地一条龙（联机）", 1, true,
                        new() { ["角色"] = "房主", ["联机战斗超时（秒）"] = "50", ["拾取延迟（毫秒）"] = "80" });
                    var bound = current with { Values = current.Values with
                    {
                        Tasks = [hostTask], TaskOptions = new() { ["联机战斗超时（秒）"] = [], ["拾取延迟（毫秒）"] = [] },
                        Personal = new("initial", "reg", new(), new())
                    } };
                    var direct = new RoomExecutionSettingsWindow(host, profile, room, "hoeing", "1",
                        (_, _) => Task.FromResult(bound), () => true, change =>
                        {
                            applied = change;
                            return Task.FromResult(new RoomExecutionResult("ok", "已保存", bound with { Values = bound.Values with { Revision = "next" } }));
                        }, readRules: _ => Task.FromResult<Mistletoe.Shared.RoomExecutionRules?>(new("ABC123", "hoeing", "reg", "r", new())));
                    try
                    {
                        applied = null;
                        var layout = (DockPanel)direct.Content;
                        var categories = layout.Children.OfType<DockPanel>().SelectMany(x => x.Children.OfType<ListBox>()).Single();
                        Assert.DoesNotContain("本房个人设置", categories.Items.Cast<string>());
                        categories.SelectedItem = "房主同步";
                        var page = (StackPanel)layout.Children.OfType<ScrollViewer>().Single().Content;
                        var timeoutInput = page.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
                            .SelectMany(g => g.Children.OfType<TextBox>()).Single(t => t.Text == "50");
                        timeoutInput.Text = "45";
                        var preview = layout.Children.OfType<DockPanel>().SelectMany(x => x.Children.OfType<Button>()).Single(b => b.Content.ToString()!.StartsWith("预览修改"));
                        preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        void Save() => page.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Save();
                        Assert.Equal("host-task", applied!.TaskId);
                        Assert.Null(applied.Registration);
                        Assert.Equal("45", applied.Changes["联机战斗超时（秒）"]);
                        categories.SelectedItem = "成员检查";
                        page.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Single(b => b.Content.ToString() == "预览默认推荐")
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Save();
                        Assert.Equal("host-task", applied.TaskId);
                        Assert.Null(applied.Registration);
                        Assert.Equal("50", applied.Changes["拾取延迟（毫秒）"]);
                    }
                    finally { direct.Close(); }
                    var initial = current with { RoomRegistration = "reg", Epoch = new BgiEpoch { ProcessId = 1, StartTicksUtc = 2 } };
                    var status = "unknown";
                    int writes = 0;
                    var verify = new RoomExecutionSettingsWindow(host, profile, room, "hoeing", "1", (query, _) =>
                    {
                        if (query.Receipt == null) return Task.FromResult(initial);
                        Assert.Equal(applied!.OperationId, query.Receipt.OperationId);
                        Assert.Equal("group", query.Receipt.Scope);
                        Assert.Equal("rev", query.Receipt.ExpectedConfigRevision);
                        return Task.FromResult(initial with { Session = "new-session", Values = initial.Values with
                        {
                            GroupValues = new() { ["战斗策略"] = "策略乙" }, Revision = "next",
                            Receipt = status == "unsupported" ? null : new(query.Receipt.OperationId, status, status == "saved" ? "next" : null)
                        } });
                    }, () => true, change =>
                    {
                        applied = change;
                        writes++;
                        return Task.FromResult(new RoomExecutionResult("unknown", "回执丢失"));
                    });
                    try
                    {
                        var layout = (DockPanel)verify.Content;
                        layout.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<ListBox>()).Single().SelectedItem = "配置组";
                        var page = (StackPanel)layout.Children.OfType<ScrollViewer>().Single().Content;
                        ((Grid)page.Children.OfType<Border>().Single().Child).Children.OfType<ComboBox>().Single().SelectedItem = "策略乙";
                        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Click(layout.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<Button>()).Single(b => b.Content.ToString()!.StartsWith("预览修改")));
                        Click(page.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().First());
                        void Check() => Click(page.Children.OfType<Border>().Select(b => b.Child).OfType<StackPanel>().SelectMany(p => p.Children.OfType<Button>()).Single());
                        Check();
                        Assert.False(page.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().First().IsEnabled);
                        foreach (var state in new[] { "unsupported", "pending" })
                        {
                            status = state;
                            Check();
                            Assert.False(page.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().First().IsEnabled);
                        }
                        status = "saved";
                        Check();
                        Assert.Equal(1, writes);
                        Assert.Equal("策略乙", ((Grid)page.Children.OfType<Border>().Single().Child).Children.OfType<ComboBox>().Single().SelectedItem);
                    }
                    finally { verify.Close(); }
                    var potRoom = room with { RoomType = "pot", PotSettings = new(["2"], Limit: 3) };
                    var potWindow = new RoomExecutionSettingsWindow(host, profile, potRoom, "pot", "1",
                        (_, _) => Task.FromResult(Result("1", "") with { Values = current.Values with { RoomType = "pot" } }),
                        () => true, saveShared: (pot, _) => Task.FromResult(potRoom = potRoom with { PotSettings = pot }));
                    try
                    {
                        var layout = (DockPanel)potWindow.Content;
                        var categories = layout.Children.OfType<DockPanel>().SelectMany(x => x.Children.OfType<ListBox>()).Single();
                        categories.SelectedItem = "世界与上限";
                        var page = (StackPanel)layout.Children.OfType<ScrollViewer>().Single().Content;
                        ComboBox Limit() => (ComboBox)page.Children.OfType<PotRoomEditor>().Single().FindName("Limit");
                        Limit().SelectedItem = 2;
                        categories.SelectedItem = "成员检查";
                        categories.SelectedItem = "世界与上限";
                        Assert.Equal(2, Limit().SelectedItem);
                        Assert.Equal(3, potRoom.PotSettings!.Limit);
                        var preview = layout.Children.OfType<DockPanel>().SelectMany(x => x.Children.OfType<Button>()).Single(b => b.Content.ToString()!.StartsWith("预览修改"));
                        preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Contains(page.Children.OfType<TextBlock>(), t => t.Text.Contains("3 → 2"));
                        page.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal(2, potRoom.PotSettings!.Limit);
                        Assert.Equal(2, Limit().SelectedItem);
                        Assert.Equal(Visibility.Collapsed, preview.Visibility);
                    }
                    finally { potWindow.Close(); }
                    Assert.Equal(Visibility.Visible, ((Button)host.FindName("ExecutionSettingsButton")).Visibility);
                    ((ComboBox)host.FindName("RoomTypeBox")).SelectedValue = "chuansan";
                    Assert.Equal(Visibility.Visible, ((Button)host.FindName("ExecutionSettingsButton")).Visibility);
                    var plan = room with { RoomType = "chuansan", ChuanSanSettings = new(["1"], 1, 2, false, false, false, true) };
                    var chuan = new RoomExecutionSettingsWindow(host, profile, plan, "chuansan", "1",
                        (_, _) => Task.FromResult(current with { Values = current.Values with { RoomType = "chuansan" } }), () => true);
                    var original = (StackPanel)host.FindName("ChuanSanEditor");
                    var parent = original.Parent;
                    try
                    {
                        chuan.AttachChuanSan(original, () => plan.ChuanSanSettings! with { HolderWorlds = 5 },
                            settings => Task.FromResult(plan = plan with { ChuanSanSettings = settings }), () => { });
                        var layout = (DockPanel)chuan.Content;
                        var categories = layout.Children.OfType<DockPanel>().SelectMany(x => x.Children.OfType<ListBox>()).Single();
                        var page = (StackPanel)layout.Children.OfType<ScrollViewer>().Single().Content;
                        categories.SelectedItem = "传三设置";
                        Assert.Contains(original, page.Children.OfType<StackPanel>());
                        page.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Contains(page.Children.OfType<TextBlock>(), t => t.Text.Contains("2 → 5"));
                        page.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal(5, plan.ChuanSanSettings!.HolderWorlds);
                    }
                    finally { chuan.Close(); }
                    Assert.Same(parent, original.Parent);
                }
                finally { window.Close(); host.Close(); }
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static RoomExecutionSnapshot Result(string uid, string strategy) => new("ABC123", uid, "instance-" + uid,
        [], [], new("hoeing", null, null, [], new(), new() { ["战斗策略"] = strategy }, [], false));
}
