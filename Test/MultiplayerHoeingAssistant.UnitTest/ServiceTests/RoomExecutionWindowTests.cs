using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

[Collection("MultiRoomWpf")]
public sealed class RoomExecutionWindowTests
{
    private const string Pickup = "拾取延迟（毫秒）";
    private const string Timeout = "联机战斗超时（秒）";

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

    // WPF Application 只创建一次；各场景独立打开窗口，沿用助手正式资源，不启动助手进程。
    [Fact]
    public async Task LateReadCannotReplaceTheSelectedMembersSettings()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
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
                var profile = new AssistantRoomProfile { Id = "A", Name = "星落湖", RoomCode = room.RoomCode, RoomType = "hoeing", TeamUids = ["1", "2"] };
                var saves = 0;
                var host = new AssistantRoomProfilesWindow([profile], profile.Id, () => profile.Id, "https://example.test", "1",
                    (_, _, _) => { saves++; throw new InvalidOperationException(); }, _ => throw new InvalidOperationException())
                    { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Opacity = 0 };
                host.Show();
                try
                {
                    var cases = new WindowCases(host, profile, room);
                    cases.LateRead();
                    cases.EditAndRefresh();
                    cases.SwitchMemberAndGroup();
                    cases.UnboundAndReadOnly();
                    cases.CheckAllAndReconnect();
                    cases.CopyStrategy();
                    cases.HostSyncAndFirstSave();
                    cases.VerifyReceipt();
                    cases.SyncAndRouteSettings();
                    cases.NestedRoutesAndMemberTransfer();
                    cases.CaptureWhenRequested();
                    cases.SharedSettings();
                    Assert.Equal(0, saves);
                }
                finally { host.Close(); }
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static IEnumerable<T> Controls<T>(DependencyObject parent) where T : FrameworkElement
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<FrameworkElement>())
        {
            if (child.Visibility != Visibility.Visible) continue;
            if (child is T match) yield return match;
            foreach (var nested in Controls<T>(child)) yield return nested;
        }
    }

    private static T Field<T>(Window window, string name) where T : FrameworkElement =>
        Assert.Single(Controls<T>(window), item => AutomationProperties.GetName(item) == name);

    private static Button ButtonNamed(Window window, string name) => Assert.Single(Controls<Button>(window),
        button => AutomationProperties.GetName(button) == name || Equals(button.Content, name));

    private static void Click(Window window, string name)
    {
        var button = ButtonNamed(window, name);
        Assert.True(button.IsEnabled, name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Check(Window window, string name)
    {
        var check = Field<CheckBox>(window, name);
        Assert.True(check.IsEnabled, name);
        check.IsChecked = true;
        check.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
    }

    private static ComboBox Strategy(Window window) => Field<ComboBox>(window, "战斗策略");

    private static RoomExecutionSnapshot Result(string uid, string strategy, string group = "G", string role = "房主")
    {
        var task = new RoomExecutionTask("host-task", "锄地一条龙（联机）", 1, true, new()
        {
            ["角色"] = role, ["账户名称"] = "默认账户", ["玩家名称"] = uid == "1" ? "甲" : "乙", ["玩家 UID"] = uid,
            ["联机模式"] = "开启", ["仅组队"] = "关闭", ["联机队伍"] = "风与丘陵", ["联机起始角色"] = "枫原万叶",
            ["固定联机策略"] = "关闭", ["拾取方式"] = "模板匹配拾取狗粮和怪物材料", [Pickup] = "80", [Timeout] = "50",
            ["查找 F 间隔（毫秒）"] = "100", ["滚动延迟（毫秒）"] = "32", ["滚动周期（毫秒）"] = "1000"
        });
        var values = new RoomExecutionValues("hoeing", group, group == "G" ? "rev" : group + "-rev", [task],
            new()
            {
                ["地图追踪配置"] = "开启", ["组级战斗"] = "开启", ["战斗策略"] = strategy, ["技能 CD 调度"] = "",
                ["检测战斗结束"] = "开启", ["旋转寻敌"] = "开启", ["战斗中回点"] = "开启", ["自动吃药"] = "开启"
            },
            new() { ["传送"] = "快速拖动" }, ["策略甲", "策略乙"], false,
            GroupOptions: new()
            {
                ["地图追踪配置"] = ["开启", "关闭"], ["组级战斗"] = ["开启", "关闭"], ["战斗策略"] = ["策略甲", "策略乙"], ["技能 CD 调度"] = [],
                ["检测战斗结束"] = ["开启", "关闭"], ["旋转寻敌"] = ["开启", "关闭"], ["战斗中回点"] = ["开启", "关闭"], ["自动吃药"] = ["开启", "关闭"]
            },
            TaskOptions: new()
            {
                ["角色"] = ["房主", "成员"], ["账户名称"] = [], ["玩家名称"] = [], ["玩家 UID"] = [], ["仅组队"] = ["开启", "关闭"],
                ["联机队伍"] = [], ["联机起始角色"] = [], ["固定联机策略"] = ["开启", "关闭"],
                ["拾取方式"] = ["模板匹配拾取狗粮和怪物材料", "不拾取"], [Pickup] = [], [Timeout] = [],
                ["查找 F 间隔（毫秒）"] = [], ["滚动延迟（毫秒）"] = [], ["滚动周期（毫秒）"] = []
            },
            Personal: new("initial", "reg", new(), new()), GlobalOptions: new() { ["传送"] = ["快速拖动"] }, GlobalRevision: "global-rev");
        return new("ABC123", uid, "instance-" + uid, [group], [group], values, Session: "session", CanWrite: true,
            RoomRegistration: "reg", Epoch: new BgiEpoch { ProcessId = 1, StartTicksUtc = 2 });
    }

    private static RoomExecutionSnapshot WithStrategy(RoomExecutionSnapshot source, string strategy, string revision) => source with
    {
        Values = source.Values with { Revision = revision, GroupValues = new(source.Values.GroupValues) { ["战斗策略"] = strategy } }
    };

    private static RoomExecutionSnapshot WithoutGroup(RoomExecutionSnapshot source) => source with
    {
        CanWrite = false, Values = source.Values with { Group = null, Revision = null, Tasks = [], GroupValues = new(), Personal = null }
    };

    private sealed class WindowCases(AssistantRoomProfilesWindow host, AssistantRoomProfile profile, OwnedAssistantRoom room)
    {
        private void Exercise(Func<RoomExecutionQuery, CancellationToken, Task<RoomExecutionSnapshot>> read,
            Action<RoomExecutionSettingsWindow> use, Func<RoomExecutionChange, Task<RoomExecutionResult>>? save = null,
            OwnedAssistantRoom? target = null, Func<PotRoomSettings?, PurchaseRoomSettings?, Task<OwnedAssistantRoom>>? saveShared = null)
        {
            target ??= room;
            var window = new RoomExecutionSettingsWindow(host, profile, target, target.RoomType!, "1", read, () => true, save,
                readRules: _ => Task.FromResult<RoomExecutionRules?>(new(target.RoomCode, target.RoomType!, "reg", "r", new())), saveShared: saveShared)
                { ShowActivated = false, Opacity = 0 };
            try { window.Show(); window.UpdateLayout(); use(window); }
            finally { window.Close(); }
        }

        internal void LateRead()
        {
            var first = new TaskCompletionSource<RoomExecutionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writes = 0;
            Exercise((query, _) => query.Uid == "1" ? first.Task : Task.FromResult(Result("2", "策略乙", role: "成员")), window =>
            {
                Click(window, "2");
                Click(window, "战斗设置");
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                first.SetResult(Result("1", "策略甲"));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                Assert.Equal(0, writes);
            }, _ => { writes++; throw new InvalidOperationException("切换成员不能触发写入"); });
        }

        internal void EditAndRefresh()
        {
            var current = Result("1", "策略甲");
            RoomExecutionChange? applied = null;
            Exercise((_, _) => Task.FromResult(current), window =>
            {
                Click(window, "拾取与吃药");
                Assert.Equal("80", Field<TextBox>(window, Pickup).Text);
                Field<ComboBox>(window, "拾取方式").SelectedItem = "不拾取";
                Assert.DoesNotContain(Controls<TextBox>(window), t => AutomationProperties.GetName(t) == Pickup);
                Click(window, "取消");
                Assert.Equal("80", Field<TextBox>(window, Pickup).Text);
                Click(window, "战斗设置");
                Strategy(window).SelectedItem = "策略乙";
                Click(window, "基础设置");
                Click(window, "战斗设置");
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                Assert.Null(applied);
                window.RefreshAfterChange();
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                Click(window, "取消");
                Assert.Equal("策略甲", Strategy(window).SelectedItem);
                Assert.Null(applied);
                Strategy(window).SelectedItem = "策略乙";
                Click(window, "保存设置");
                Assert.NotNull(applied);
                Assert.Equal("rev", applied!.Revision);
                Assert.Equal("策略乙", applied.Changes["战斗策略"]);
                Assert.Equal("1", applied.Target.Uid);
                Assert.Equal("G", applied.Target.GroupName);
                Assert.Null(applied.TaskId);
                Assert.False(applied.Global);
                Assert.False(ButtonNamed(window, "保存设置").IsEnabled);
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                current = WithStrategy(current, "策略甲", "refreshed");
                window.RefreshAfterChange();
                Assert.Equal("策略甲", Strategy(window).SelectedItem);
            }, change =>
            {
                applied = change;
                current = WithStrategy(current, "策略乙", "next");
                return Task.FromResult(new RoomExecutionResult("ok", "已保存", current));
            });
        }

        internal void SwitchMemberAndGroup()
        {
            var g = Result("1", "策略甲") with { Groups = ["G", "H"], Bindings = ["G", "H"] };
            var h = Result("1", "策略乙", "H") with { Groups = g.Groups, Bindings = g.Bindings };
            var reads = new List<RoomExecutionQuery>();
            RoomExecutionChange? applied = null;
            Exercise((query, _) =>
            {
                reads.Add(query);
                return Task.FromResult(query.Uid == "2" ? Result("2", "策略乙", role: "成员") : query.GroupName switch
                {
                    "G" => g, "H" => h, _ => WithoutGroup(g)
                });
            }, window =>
            {
                ComboBox Group() => Field<ComboBox>(window, "绑定配置组");
                Assert.Equal(new[] { "G", "H" }, Group().Items.Cast<string>());
                Assert.Null(Group().SelectedItem);
                Group().SelectedItem = "G";
                Click(window, "战斗设置");
                Assert.Equal("策略甲", Strategy(window).SelectedItem);
                Strategy(window).SelectedItem = "策略乙";
                Click(window, "2");
                Click(window, "继续编辑");
                Assert.Equal("G", Group().SelectedItem);
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                Assert.DoesNotContain(reads, q => q.Uid == "2");
                Assert.Null(applied);
                Group().SelectedItem = "H";
                Click(window, "放弃并切换");
                Assert.Equal("H", Group().SelectedItem);
                Assert.Contains(reads, q => q.Uid == "1" && q.GroupName == "H");
                Assert.Null(applied);
                Click(window, "战斗设置");
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                Strategy(window).SelectedItem = "策略甲";
                Click(window, "2");
                Click(window, "保存并切换");
                Assert.NotNull(applied);
                Assert.Equal(new RoomExecutionQuery("ABC123", "hoeing", "1", "H"), applied!.Target);
                Assert.Equal("H-rev", applied.Revision);
                Assert.Equal("策略甲", applied.Changes["战斗策略"]);
                Click(window, "战斗设置");
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                Assert.DoesNotContain(Controls<Button>(window), b => Equals(b.Content, "联机同步") || AutomationProperties.GetName(b) == "联机同步");
            }, change =>
            {
                applied = change;
                h = WithStrategy(h, "策略甲", "H-next");
                return Task.FromResult(new RoomExecutionResult("ok", "已保存", h));
            });
        }

        internal void UnboundAndReadOnly()
        {
            var unbound = WithoutGroup(Result("1", "策略甲")) with { Groups = [], Bindings = [] };
            unbound = unbound with { Values = unbound.Values with { Defaults = new() { ["传送"] = "公版" } } };
            RoomExecutionChange? applied = null;
            Exercise((_, _) => Task.FromResult(unbound), window =>
            {
                Assert.Contains(Controls<TextBlock>(window), t => t.Text.Contains("未绑定"));
                Assert.False(ButtonNamed(window, "按项复制").IsEnabled);
                Assert.False(ButtonNamed(window, "保存设置").IsEnabled);
                Click(window, "传送与识别");
                Assert.Equal("公版", Field<ComboBox>(window, "传送").SelectedItem);
                Click(window, "切换为快速拖动");
                Click(window, "保存设置");
                Assert.Null(applied);
                Click(window, "返回编辑");
                Assert.Equal("快速拖动", Field<ComboBox>(window, "传送").SelectedItem);
                Assert.Null(applied);
                Click(window, "保存设置");
                Click(window, "确认保存");
                Assert.NotNull(applied);
                Assert.True(applied!.Global);
                Assert.Equal("global-rev", applied.Revision);
                Assert.Null(applied.Target.GroupName);
                Assert.Null(applied.TaskId);
                Assert.Equal("快速拖动", applied.Changes["传送"]);
            }, change =>
            {
                applied = change;
                unbound = unbound with { Values = unbound.Values with { GlobalRevision = "next", Defaults = new() { ["传送"] = "快速拖动" } } };
                return Task.FromResult(new RoomExecutionResult("ok", "已保存", unbound));
            });

            var current = Result("1", "策略甲");
            var old = current with { CanWrite = false, Values = current.Values with { GlobalOptions = null, GlobalRevision = null } };
            Exercise((_, _) => Task.FromResult(old), window =>
            {
                Click(window, "战斗设置");
                Assert.Equal("策略甲", Strategy(window).SelectedItem);
                Assert.False(Strategy(window).IsEnabled);
                Assert.False(ButtonNamed(window, "保存设置").IsEnabled);
                Assert.False(ButtonNamed(window, "按项复制").IsEnabled);
            }, _ => throw new InvalidOperationException("旧端只读不能触发写入"));
        }

        internal void CheckAllAndReconnect()
        {
            var online = false;
            int writes = 0;
            Exercise((query, _) => query.Uid == "1" ? Task.FromResult(Result("1", "策略甲"))
                : online ? Task.FromResult(Result("2", "策略乙", role: "成员"))
                : Task.FromException<RoomExecutionSnapshot>(new InvalidOperationException("成员离线")), window =>
            {
                Click(window, "全员检查");
                Assert.Contains(Controls<TextBlock>(window), t => t.Text.Contains("成员离线"));
                Click(window, "完成");
                Click(window, "2");
                Assert.False(ButtonNamed(window, "保存设置").IsEnabled);
                Assert.False(ButtonNamed(window, "按项复制").IsEnabled);
                online = true;
                Click(window, "重新读取");
                Click(window, "战斗设置");
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
                Assert.Equal(0, writes);
            }, _ => { writes++; throw new InvalidOperationException("检查和重新读取不能触发写入"); });
        }

        internal void CopyStrategy()
        {
            var source = Result("1", "策略甲");
            var target = Result("2", "策略乙", "H", "成员") with { Groups = ["H", "J"], Bindings = ["H", "J"] };
            RoomExecutionChange? applied = null;
            Exercise((query, _) => Task.FromResult(query.Uid == "1" ? source : query.GroupName == "H" ? target : WithoutGroup(target)), window =>
            {
                Click(window, "按项复制");
                Check(window, "2");
                var category = Field<CheckBox>(window, "通用战斗设置");
                Assert.False(category.IsChecked);
                Click(window, "通用战斗设置展开细选");
                Check(window, "战斗策略");
                Assert.Null(category.IsChecked);
                Click(window, "预览修改");
                Assert.Null(applied);
                Assert.False(ButtonNamed(window, "确认保存").IsEnabled);
                var destination = Field<ComboBox>(window, "乙的目标配置组");
                Assert.Null(destination.SelectedItem);
                destination.SelectedItem = "H";
                Assert.Null(applied);
                Click(window, "确认保存");
                Assert.NotNull(applied);
                Assert.Equal("2", applied!.Target.Uid);
                Assert.Equal("H", applied.Target.GroupName);
                Assert.Equal("H-rev", applied.Revision);
                Assert.Equal("策略甲", applied.Changes["战斗策略"]);
                Assert.Single(applied.Changes);
                Assert.Null(applied.TaskId);
                Assert.False(applied.Global);
                Click(window, "完成");
                Click(window, "战斗设置");
                Assert.Equal("策略甲", Strategy(window).SelectedItem);
            }, change =>
            {
                applied = change;
                target = WithStrategy(target, "策略甲", "after");
                return Task.FromResult(new RoomExecutionResult("ok", "已保存", target));
            });
        }

        internal void HostSyncAndFirstSave()
        {
            var bound = Result("1", "策略甲");
            RoomExecutionChange? applied = null;
            Exercise((_, _) => Task.FromResult(bound), window =>
            {
                Assert.DoesNotContain(Controls<Button>(window), b => Equals(b.Content, "本房个人设置") || AutomationProperties.GetName(b) == "本房个人设置");
                Assert.DoesNotContain(Controls<TextBlock>(window), t => t.Text == "本房个人设置");
                Click(window, "联机同步");
                var timeout = Field<TextBox>(window, Timeout);
                Assert.Equal("50", timeout.Text);
                timeout.Text = "45";
                Click(window, "保存设置");
                Assert.Equal("host-task", applied!.TaskId);
                Assert.Null(applied.Registration);
                Assert.Equal("45", applied.Changes[Timeout]);
                Assert.Single(applied.Changes);
            }, change =>
            {
                applied = change;
                var task = bound.Values.Tasks.Single();
                bound = bound with { Values = bound.Values with { Revision = "next", Tasks = [task with { Values = new(task.Values) { [Timeout] = "45" } }] } };
                return Task.FromResult(new RoomExecutionResult("ok", "已保存", bound));
            });

            var originalTask = bound.Values.Tasks.Single();
            var prefilled = originalTask with { NewTask = true, Missing = [Pickup, "玩家名称", "玩家 UID"], Values = new(originalTask.Values) { [Pickup] = "50" } };
            bound = bound with { Values = bound.Values with { Tasks = [prefilled] } };
            applied = null;
            Exercise((_, _) => Task.FromResult(bound), window =>
            {
                Assert.Contains(Controls<TextBlock>(window), t => t.Text.Contains("首次配置"));
                Assert.DoesNotContain(Controls<Button>(window), b => Equals(b.Content, "预览默认推荐"));
                Assert.Equal("甲", Field<TextBox>(window, "玩家名称").Text);
                Assert.Equal("1", Field<TextBox>(window, "玩家 UID").Text);
                Click(window, "拾取与吃药");
                Assert.Equal("50", Field<TextBox>(window, Pickup).Text);
                Assert.Null(applied);
                Click(window, "保存设置");
                Assert.Equal("host-task", applied!.TaskId);
                Assert.Null(applied.Registration);
                Assert.Equal("50", applied.Changes[Pickup]);
                Assert.Equal("甲", applied.Changes["玩家名称"]);
                Assert.Equal("1", applied.Changes["玩家 UID"]);
                Assert.DoesNotContain(Timeout, applied.Changes.Keys);
                Assert.Equal(3, applied.Changes.Count);
                Assert.False(ButtonNamed(window, "保存设置").IsEnabled);
            }, change =>
            {
                applied = change;
                bound = bound with { Values = bound.Values with { Revision = "saved", Tasks = [prefilled with { NewTask = false, Missing = null }] } };
                return Task.FromResult(new RoomExecutionResult("ok", "已保存", bound));
            });
        }

        internal void VerifyReceipt()
        {
            var initial = Result("1", "策略甲");
            RoomExecutionChange? applied = null;
            var status = "unknown";
            var writes = 0;
            var queries = new List<RoomExecutionQuery>();
            Exercise((query, _) =>
            {
                if (query.Receipt == null) return Task.FromResult(initial);
                queries.Add(query);
                var updated = WithStrategy(initial, "策略乙", "next");
                return Task.FromResult(updated with
                {
                    Session = "new-session", InstanceId = status == "wrong-instance" ? "not-original" : initial.InstanceId,
                    Values = updated.Values with
                    {
                        Receipt = status == "unsupported" ? null : status is "saved" or "wrong-instance"
                            ? new(query.Receipt.OperationId, "saved", "next") : new(query.Receipt.OperationId, status)
                    }
                });
            }, window =>
            {
                Click(window, "战斗设置");
                Strategy(window).SelectedItem = "策略乙";
                Click(window, "保存设置");
                foreach (var state in new[] { "unknown", "unsupported", "pending", "wrong-instance" })
                {
                    status = state;
                    Click(window, "核对原目标");
                    Assert.False(ButtonNamed(window, "确认保存").IsEnabled);
                    Assert.Equal(1, writes);
                }
                status = "saved";
                Click(window, "核对原目标");
                Assert.Equal(1, writes);
                Assert.Equal(5, queries.Count);
                foreach (var query in queries)
                {
                    Assert.Equal(applied!.Target, query with { Receipt = null });
                    var receipt = Assert.IsType<RoomExecutionReceiptQuery>(query.Receipt);
                    Assert.Equal(applied.OperationId, receipt.OperationId);
                    Assert.Equal("group", receipt.Scope);
                    Assert.Equal("rev", receipt.ExpectedConfigRevision);
                    Assert.Equal(initial.InstanceId, receipt.Instance);
                    Assert.Equal(initial.RoomRegistration, receipt.Registration);
                    Assert.Equal(initial.Epoch!.ProcessId, receipt.Epoch.ProcessId);
                    Assert.Equal(initial.Epoch.StartTicksUtc, receipt.Epoch.StartTicksUtc);
                }
                Assert.False(ButtonNamed(window, "保存设置").IsEnabled);
                Assert.Equal("策略乙", Strategy(window).SelectedItem);
            }, change =>
            {
                applied = change;
                writes++;
                return Task.FromResult(new RoomExecutionResult("unknown", "回执丢失"));
            });
        }

        internal void SharedSettings()
        {
            var potRoom = room with { RoomType = "pot", PotSettings = new(["2"], Limit: 3) };
            var pot = WithoutGroup(Result("1", "策略甲")) with { Groups = [], Bindings = [], CanWrite = true };
            pot = pot with { Values = pot.Values with { RoomType = "pot", Personal = new("initial", "reg", new() { [Pickup] = null }, new() { [Pickup] = [] }) } };
            Exercise((_, _) => Task.FromResult(pot), window =>
            {
                Click(window, "世界与上限");
                ComboBox Limit() => (ComboBox)Assert.Single(Controls<PotRoomEditor>(window)).FindName("Limit");
                Limit().SelectedItem = 2;
                Click(window, "拾取与吃药");
                Click(window, "世界与上限");
                Assert.Equal(2, Limit().SelectedItem);
                Assert.Equal(3, potRoom.PotSettings!.Limit);
                Click(window, "保存设置");
                Assert.Contains(Controls<TextBlock>(window), t => t.Text.Contains("3 → 2"));
                Click(window, "确认保存");
                Assert.Equal(2, potRoom.PotSettings!.Limit);
                Assert.Equal(2, Limit().SelectedItem);
                Assert.False(ButtonNamed(window, "保存设置").IsEnabled);
            }, target: potRoom, saveShared: (settings, _) => Task.FromResult(potRoom = potRoom with { PotSettings = settings }));

            Assert.Equal(Visibility.Visible, ((Button)host.FindName("ExecutionSettingsButton")).Visibility);
            ((ComboBox)host.FindName("RoomTypeBox")).SelectedValue = "chuansan";
            Assert.Equal(Visibility.Visible, ((Button)host.FindName("ExecutionSettingsButton")).Visibility);
            var plan = room with { RoomType = "chuansan", ChuanSanSettings = new(["1"], 1, 2, false, false, false, true) };
            host.ShowRemoteChuanSan(plan, "1");
            var original = (StackPanel)host.FindName("ChuanSanEditor");
            var parent = original.Parent;
            var current = Result("1", "策略甲");
            Exercise((_, _) => Task.FromResult(current with { Values = current.Values with { RoomType = "chuansan" } }), window =>
            {
                window.AttachChuanSan(original, () => plan.ChuanSanSettings! with { HolderWorlds = 5 },
                    settings => Task.FromResult(plan = plan with { ChuanSanSettings = settings }), () => { });
                Click(window, "传三设置");
                Assert.Contains(original, Controls<StackPanel>(window));
                Click(window, "预览传三设置");
                Assert.Contains(Controls<TextBlock>(window), t => t.Text.Contains("2 → 5"));
                Click(window, "确认保存");
                Assert.Equal(5, plan.ChuanSanSettings!.HolderWorlds);
            }, target: plan);
            Assert.Same(parent, original.Parent);
        }

        private static RoomExecutionSnapshot WithRoutes(RoomExecutionSnapshot source)
        {
            var task = source.Values.Tasks.Single();
            var values = new Dictionary<string, string>(task.Values)
            {
                ["快速抢报"] = "关闭", ["抢报距离（米）"] = "10", ["传送抢报延迟（毫秒）"] = "100",
                ["共享战斗结束"] = "开启", ["结束比例"] = "0.5", ["食物1周期"] = "60", ["食物1槽位"] = "1",
                ["食物1线路关键词"] = "遗迹", ["线路变体 · 湖畔短线"] = "A变体"
            };
            var options = new Dictionary<string, string[]>(source.Values.TaskOptions!)
            {
                ["快速抢报"] = ["开启", "关闭"], ["共享战斗结束"] = ["开启", "关闭"],
                ["执行线路"] = ["local/湖畔短线", "其他线路"], ["线路变体 · 湖畔短线"] = ["跟随默认", "A变体", "B变体"]
            };
            for (var i = 0; i < 360; i++)
            {
                var route = $"local/湖畔短线/{(i < 180 ? "A变体" : "B变体")}/F{i:D3}纳塔奥奇卡.json";
                values["线路角色 1 · " + route] = "";
                values["线路角色 2 · " + route] = "钟离";
            }
            return source with { Values = source.Values with { Tasks = [task with { Values = values }], TaskOptions = options } };
        }

        internal void SyncAndRouteSettings()
        {
            var source = WithRoutes(Result("1", "策略甲"));
            RoomExecutionChange? applied = null;
            Exercise((_, _) => Task.FromResult(source), window =>
            {
                Click(window, "联机同步");
                Assert.False(Field<TextBox>(window, "抢报距离（米）").IsEnabled);
                Assert.False(Field<TextBox>(window, "传送抢报延迟（毫秒）").IsEnabled);
                Assert.Equal("50", Field<TextBox>(window, "结束比例").Text);
                Check(window, "快速抢报");
                Assert.True(Field<TextBox>(window, "抢报距离（米）").IsEnabled);
                Assert.Equal("100", Field<TextBox>(window, "传送抢报延迟（毫秒）").Text);
                Field<TextBox>(window, "结束比例").Text = "75";
                Click(window, "战斗设置");
                Assert.DoesNotContain(Controls<TextBox>(window), t => AutomationProperties.GetName(t) == "技能 CD 调度");
                Click(window, "拾取与吃药");
                Assert.DoesNotContain(Controls<TextBlock>(window), t => t.Text.Contains("按周期吃食物"));
                Click(window, "按项复制");
                Click(window, "返回编辑");
                Click(window, "组队与线路");
                Click(window, "配置线路");
                var list = Field<ListBox>(window, "线路列表");
                Assert.Equal(360, list.Items.Count);
                Field<ComboBox>(window, "线路分组").SelectedItem = "A变体";
                Assert.Equal(180, list.Items.Count);
                Field<TextBox>(window, "搜索线路").Text = "F01";
                Assert.Equal(10, list.Items.Count);
                Click(window, "全选筛选结果");
                Field<TextBox>(window, "切换角色名称").Text = "枫原万叶";
                Click(window, "应用到所选线路");
                Field<ComboBox>(window, "线路变体 · 湖畔短线").SelectedItem = "B变体";
                Click(window, "完成");
                Assert.Null(applied);
                Click(window, "保存设置");
                Assert.NotNull(applied);
                Assert.Equal("0.75", applied!.Changes["结束比例"]);
                Assert.Equal("B变体", applied.Changes["线路变体 · 湖畔短线"]);
                Assert.Equal(10, applied.Changes.Keys.Count(k => k.StartsWith("线路角色 1 · local/湖畔短线/A变体/F01")));
                Assert.DoesNotContain(applied.Changes.Keys, k => k.Contains("食物") || k.StartsWith("线路角色 2") || k.Contains("/B变体/"));
                Assert.Equal(13, applied.Changes.Count);
            }, change =>
            {
                applied = change;
                return Task.FromResult(new RoomExecutionResult("ok", "已保存", source with { Values = source.Values with { Revision = "next" } }));
            });
        }

        internal void NestedRoutesAndMemberTransfer()
        {
            var source = Result("1", "策略甲");
            var task = source.Values.Tasks.Single();
            var routes = new[] { "山谷/A变体/东线.json", "山谷/B变体/东线.json", "全部线路/北线.json", "其他/西线.json" };
            foreach (var route in routes)
            {
                task.Values["线路角色 1 · local/湖畔短线/" + route] = "";
                task.Values["线路角色 2 · local/湖畔短线/" + route] = "钟离";
            }
            task.Values["线路变体 · 山谷"] = "跟随默认";
            source.Values.TaskOptions!["执行线路"] = ["local/湖畔短线"];
            source.Values.TaskOptions["线路变体 · 山谷"] = ["跟随默认", "A变体", "B变体"];
            RoomExecutionChange? applied = null;
            Exercise((_, _) => Task.FromResult(source), window =>
            {
                Click(window, "组队与线路");
                Click(window, "配置线路");
                var group = Field<ComboBox>(window, "线路分组");
                var list = Field<ListBox>(window, "线路列表");
                group.SelectedIndex = group.Items.Cast<string>().ToList().LastIndexOf("全部线路");
                Assert.Single(list.Items);
                Click(window, "全选筛选结果");
                Field<TextBox>(window, "切换角色名称").Text = "枫原万叶";
                Click(window, "应用到所选线路");
                Field<ComboBox>(window, "线路变体 · 山谷").SelectedItem = "B变体";
                Click(window, "完成");
                Click(window, "保存设置");
                Assert.NotNull(applied);
                Assert.Equal(2, applied!.Changes.Count);
                Assert.Equal("枫原万叶", applied.Changes["线路角色 1 · local/湖畔短线/全部线路/北线.json"]);
                Assert.Equal("B变体", applied.Changes["线路变体 · 山谷"]);
            }, change =>
            {
                applied = change;
                return Task.FromResult(new RoomExecutionResult("ok", "已保存", source with { Values = source.Values with { Revision = "next" } }));
            });
            var large = applied! with { Changes = Enumerable.Range(0, 500).ToDictionary(i => $"线路角色 1 · local/湖畔短线/A变体/F{i:D3}纳塔奥奇卡_a.json", _ => "枫原万叶") };
            var json = MainViewModel.SerializeMemberChange(large);
            Assert.InRange(json.Length, 1, 65536);
            var readback = System.Text.Json.JsonSerializer.Deserialize<RoomExecutionChange>(json)!;
            Assert.Equal(large.Changes, readback.Changes);
        }

        internal void CaptureWhenRequested()
        {
            var path = Environment.GetEnvironmentVariable("BGI_ROOM_UI_CAPTURE_DIR");
            if (string.IsNullOrWhiteSpace(path)) return;
            Assert.True(AssistantDataDirectory.IsExplicit && Path.IsPathFullyQualified(path), "截图必须使用显式隔离目录");
            var output = Directory.CreateDirectory(path);
            Assert.False(output.Attributes.HasFlag(FileAttributes.ReparsePoint));
            var captureRoom = room with { Members = [new("1", "听风"), new("2", "小满"), new("3", "青岚"), new("4", "南星")] };
            var source = WithRoutes(Result("1", "策略甲", "每日联机锄地"));
            var task = source.Values.Tasks.Single();
            source = source with { Values = source.Values with { Tasks = [task with { Values = new(task.Values) { ["玩家名称"] = "听风", [Pickup] = "50" } }] } };
            Exercise((query, _) => query.Uid switch
            {
                "1" => Task.FromResult(source),
                "2" => Task.FromResult(Result("2", "策略乙", role: "成员")),
                "3" => Task.FromResult(WithoutGroup(Result("3", "策略乙")) with { Groups = [], Bindings = [] }),
                _ => Task.FromException<RoomExecutionSnapshot>(new InvalidOperationException("成员离线"))
            }, window =>
            {
                void Capture(string name)
                {
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    var content = (FrameworkElement)window.Content;
                    var image = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight),
                        96, 96, PixelFormats.Pbgra32);
                    var drawing = new DrawingVisual();
                    using (var context = drawing.RenderOpen())
                    {
                        var rect = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
                        context.DrawRectangle(window.Background, null, rect);
                        context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = rect }, null, rect);
                    }
                    image.Render(drawing);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(image));
                    using var stream = File.Open(Path.Combine(output.FullName, name + ".png"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    png.Save(stream);
                }
                Click(window, "全员检查");
                Capture("room-check");
                Click(window, "完成");
                Click(window, "基础设置");
                Capture("room-basic");
                Click(window, "联机同步");
                Capture("room-sync");
                Click(window, "组队与线路");
                Click(window, "配置线路");
                Field<ComboBox>(window, "线路分组").SelectedItem = "A变体";
                Field<TextBox>(window, "搜索线路").Text = "F01";
                Click(window, "全选筛选结果");
                Field<TextBox>(window, "切换角色名称").Text = "枫原万叶";
                Capture("room-routes");
                Click(window, "完成");
                Click(window, "战斗设置");
                Capture("room-combat");
                Click(window, "拾取与吃药");
                Capture("room-pickup");
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                Capture("room-small");
            }, _ => throw new InvalidOperationException("截图不能触发写入"), target: captureRoom);
        }
    }
}
