using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BgiCoordinatorServer.Hubs;
using BgiCoordinatorServer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed class MemberAvatarSyncTests
{
    [Fact]
    public async Task PcPickerAndMonitorSynchronizeThroughRealGateway()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var root = Path.Combine(AssistantDataDirectory.Root, "avatars-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_ => new RoomManager(50));
        builder.Services.AddSingleton<BgiCoordinatorServer.Gateway.GatewaySessionTracker>();
        builder.Services.AddSingleton<BgiCoordinatorServer.Gateway.GatewayBroadcaster>();
        builder.Services.AddSingleton<RoomPhaseObserver>();
        builder.Services.AddSingleton<IClientCapabilityLookup, GatewayCapabilityLookup>();
        builder.Services.AddSingleton(sp => new MemberAvatarStore(root, sp.GetRequiredService<ILogger<MemberAvatarStore>>()));
        builder.Services.AddSingleton<RoomOperations>();
        builder.Services.AddSingleton<BgiCoordinatorServer.Gateway.GatewayDispatcher>();
        builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 10 * 1024 * 1024);
        await using var app = builder.Build();
        app.MapHub<GatewayHub>("/gateway"); app.MapHub<CoordinatorHub>("/hub");
        app.MapGet("/api/member-avatars/{id}.png", (string id, MemberAvatarStore store) => store.GetImage(id) is { } png
            ? Results.File(png, "image/png") : Results.NotFound());
        await app.StartAsync();
        var server = app.Urls.Single();
        var team = new List<string> { "800000001", "800000002" };
        var room = AssistConfigManager.GenerateControlRoomCode(team);
        await using var executor = new SignalRClient();
        await using var monitor = new SignalRClient();
        await executor.ConnectAsync(server, room, "test-pw", team[0], "执行端", team, bypassSystemProxy: true, useUnifiedRoomServer: false);
        await monitor.ConnectAsync(server, room, "test-pw", team[0], "监控端", team, isRemote: true, bypassSystemProxy: true, useUnifiedRoomServer: false);
        Assert.True(executor.SupportsMemberAvatars); Assert.True(monitor.SupportsMemberAvatars);
        await RunPickerAsync(executor, false, "10000002");
        Assert.Equal("10000002", (await monitor.ReadRoomSnapshotAsync(default))!.Players!.Single(p => p.PlayerUid == team[0]).Avatar!.Id);
        await RunPickerAsync(monitor, true, "10000003");
        Assert.Equal("10000003", (await executor.ReadRoomSnapshotAsync(default))!.Players!.Single(p => p.PlayerUid == team[0]).Avatar!.Id);
        var pixels = new byte[128 * 128 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 200; pixels[i + 3] = 255; }
        await monitor.SetMemberAvatarAsync(room, team[0], "custom", pixels, "#D9A84E");
        var custom = (await executor.ReadRoomSnapshotAsync(default))!.Players!.Single(p => p.PlayerUid == team[0]).Avatar!;
        var image = await MemberAvatarPictures.LoadCustomAsync(server, custom.Id, true);
        Assert.Equal(128, image.PixelWidth);
        await monitor.SetMemberAvatarAsync(room, team[0], "", null, null);
        Assert.Null((await executor.ReadRoomSnapshotAsync(default))!.Players!.Single(p => p.PlayerUid == team[0]).Avatar);

        async Task RunPickerAsync(SignalRClient client, bool observer, string id)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                Window? owner = null;
                try
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                    owner = new Window { Width = 100, Height = 100, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
                    owner.Resources["White"] = Brushes.White; owner.Resources["Dim"] = Brushes.LightGray;
                    owner.Resources["BtnGold"] = new Style(typeof(Button)); owner.Resources["BtnGhost"] = new Style(typeof(Button));
                    owner.Show();
                    var config = new AssistConfig { ServerUrl = server, PlayerUid = team[0], ObserverMode = observer };
                    var vm = new MainViewModel { RoomCode = room };
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    typeof(MainViewModel).GetField("_config", flags)!.SetValue(vm, config);
                    typeof(MainViewModel).GetField("_signalRClient", flags)!.SetValue(vm, client);
                    var member = new MemberViewModel { PlayerUid = team[0], PlayerName = "执行端", Online = true,
                        AvatarPath = "pack://application:,,,/MultiplayerHoeingAssistant;component/Assets/Images/Ayaka.png" };
                    vm.Members.Add(member);
                    // 实际选择窗口由成员卡片的 VM 路由打开；用控件操作而非直接调用保存回调。
                    Exception? failure = null;
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                    timer.Tick += (_, _) =>
                    {
                        var picker = Owned(owner).OfType<MemberAvatarPickerWindow>().SingleOrDefault();
                        if (picker is null) return;
                        timer.Stop();
                        try
                        {
                            var nodes = Descendants(picker).ToArray();
                            var search = nodes.OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "搜索角色名称");
                            search.Text = id == "10000002" ? "神里绫华" : "琴";
                            var list = nodes.OfType<ListBox>().Single();
                            var choice = list.Items.Cast<ListBoxItem>().First(i => i.Tag?.GetType().GetProperty("Id")?.GetValue(i.Tag)?.ToString() == id);
                            list.SelectedItem = choice;
                            var button = nodes.OfType<Button>().Single(b => Equals(b.Content, "保存"));
                            Assert.True(button.IsEnabled); button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                        catch (Exception ex) { failure = ex; picker.Close(); }
                    };
                    timer.Start();
                    try { vm.OpenMemberAvatarPicker(member, owner); }
                    finally { timer.Stop(); }
                    if (failure is not null) throw failure;
                    done.TrySetResult();
                }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { owner?.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA); thread.Start();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(25));
        }
    }

    private static IEnumerable<Window> Owned(Window window) => window.OwnedWindows.Cast<Window>();
    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var value in Descendants(child)) yield return value;
    }
}
