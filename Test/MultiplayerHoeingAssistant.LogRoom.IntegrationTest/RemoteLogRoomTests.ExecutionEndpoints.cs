using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using MultiplayerHoeingAssistant.Views;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed partial class RemoteLogRoomTests
{
    // 单独运行：WPF Application 只创建一次，BGI 的四个静态配置根分别放在四个独占进程。
    public sealed class ExecutionEndpointsFactAttribute : FactAttribute
    {
        public ExecutionEndpointsFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("BGI_RUN_ISOLATED_SETTINGS") != "1") Skip = "需同一隔离构建的 BGI 和助手测试产物";
        }
    }

    [ExecutionEndpointsFact]
    public async Task FourExecutorsPersistAndRefreshThroughGateway()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Dispatcher.BeginInvoke(async () =>
            {
                try { await ExerciseExecutionEndpointsAsync(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { app.Shutdown(); }
            });
            app.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(130));
    }

    private static async Task ExerciseExecutionEndpointsAsync()
    {
        var root = Directory.CreateDirectory(Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N")));
        var host = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../BetterGenshinImpact.UnitTest/debug/BetterGenshinImpact.UnitTest.dll"));
        Assert.True(File.Exists(host), host);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await using var server = CreateLogServer(root.FullName, new BgiCoordinatorServer.Services.ControlRoomAuth(root.FullName), trackCapabilities: true);
        await server.StartAsync(ct);
        var url = server.Urls.Single();
        const string password = "fixture-only";
        List<string> members = ["100000001", "100000002", "100000003", "100000004"];
        await using var seed = new MhaGatewayClient();
        await seed.ConnectAsync(url, true, ct, useUnifiedRoomServer: false);
        var created = await seed.InvokeCommandAsync("control.createRoom", new { playerUid = members[0], password, roomType = "pot", allowedUids = members }, ct: ct);
        Assert.True(created.Payload!["created"]!.GetValue<bool>());
        var code = created.GetString("roomCode");
        var clients = new List<SignalRClient>();
        var pipes = new List<BgiExternalClient>();
        var workers = new List<Process>();
        var vms = new List<MainViewModel>();
        var profiles = new List<AssistantRoomProfile>();
        var previousRoot = UnifiedRoomServer.UserRootOverrideForTest;
        UnifiedRoomServer.UserRootOverrideForTest = () => root.FullName;
        try
        {
            foreach (var uid in members)
            {
                var id = Guid.NewGuid().ToString("N");
                var dir = root.CreateSubdirectory(uid).FullName;
                var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir };
                start.ArgumentList.Add("vstest");
                start.ArgumentList.Add(host);
                start.ArgumentList.Add("--Tests:ServeIsolatedSettingsPipe");
                start.Environment["BGI_ISOLATED_SETTINGS_PIPE"] = id;
                start.Environment["NEXUSBGI_DATA_ROOT"] = dir;
                start.Environment["TEMP"] = start.Environment["TMP"] = dir;
                workers.Add(Process.Start(start)!);
                var pipe = new BgiExternalClient(dir);
                SetField(pipe, "_pipeName", "room-settings-" + id);
                pipes.Add(pipe);
                var profile = new AssistantRoomProfile { Id = uid, Name = uid, RoomCode = code, ServerUrl = url, Password = password,
                    RoomType = "pot", TeamUids = members.ToList() };
                profiles.Add(profile);
                var config = new AssistConfig { PlayerUid = uid, PlayerName = uid, ClientInstanceId = uid, BypassSystemProxy = true,
                    RoomProfiles = [profile], ActiveRoomProfileId = uid, LocalRoomProfileId = uid };
                profile.ApplyTo(config);
                var vm = new MainViewModel { RoomCode = code };
                vms.Add(vm);
                var signal = new SignalRClient();
                clients.Add(signal);
                SetField(vm, "_config", config);
                SetField(vm, "_configManager", new AssistConfigManager());
                SetField(vm, "_signalRClient", signal);
                SetField(vm, "_externalClient", pipe);
                foreach (var other in members) vm.Members.Add(new MemberViewModel { PlayerUid = other, PlayerName = other, Online = true,
                    IsSelf = uid == other, MachineId = HostMachineIdentity.Current, ClientInstanceId = other });
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                typeof(MainViewModel).GetMethod("WireRoomExecutionSettings", flags)!.Invoke(vm, [signal]);
                pipe.EventReceived += typeof(MainViewModel).GetMethod("OnBgiExternalEvent", flags)!.CreateDelegate<Action<BgiExternalEvent>>(vm);
                await signal.ConnectAsync(url, code, password, uid, uid, members, clientInstanceId: uid,
                    bypassSystemProxy: true, cancellationToken: ct, useUnifiedRoomServer: false);
            }
            await Task.WhenAll(pipes.Select(async (pipe, i) =>
            {
                await pipe.StartAsync(ct);
                while (pipe.State != BgiExternalLinkState.Ready && !workers[i].HasExited) await Task.Delay(50, ct);
                Assert.Equal(BgiExternalLinkState.Ready, pipe.State);
                vms[i].Config!.BgiPath = BgiProcessBinding.ReadProcessIdentity(pipe.ServerEpoch!.ProcessId).ImagePath;
                Assert.True((await pipe.SendCommandAsync("ext.roomAction.peek", cancellationToken: ct)).Success);
            }));
            Assert.Equal(4, pipes.Select(p => p.ServerEpoch!.ProcessId).Distinct().Count());
            static string ResourcePath([System.Runtime.CompilerServices.CallerFilePath] string file = "") =>
                Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "../../MultiplayerHoeingAssistant/App.xaml"));
            var xaml = System.Xml.Linq.XDocument.Load(ResourcePath());
            var ns = xaml.Root!.Name.Namespace;
            var resources = new System.Xml.Linq.XElement(ns + "ResourceDictionary",
                new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
                xaml.Root.Element(ns + "Application.Resources")!.Elements());
            Application.Current.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
            var owner = new AssistantRoomProfilesWindow(profiles.Take(1).ToArray(), profiles[0].Id, () => profiles[0].Id, url, members[0],
                (_, _, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException())
                { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
            owner.Show();
            var room = await AssistantRoomOwnership.ReadMemberRoomAsync(url, members[0], code, password, true, ct);
            var last = new string?[4];
            foreach (var direction in new[] { 1, -1 })
            {
                var samples = new List<double>();
                for (var n = 0; n < 30; n++)
                {
                    var source = n % 4;
                    var target = (source + direction + 4) % 4;
                    var vm = vms[source];
                    var profile = profiles[source];
                    var query = new RoomExecutionQuery(code, "pot", members[target]);
                    var before = await vm.ReadRoomExecutionAsync(profile, query, ct);
                    var personal = before.Values.Personal!;
                    const string label = "拾取延迟（毫秒）";
                    Assert.Equal(last[target], personal.Values[label]);
                    var value = (n + (direction == 1 ? 100 : 200)).ToString();
                    var refreshed = new TaskCompletionSource<RoomExecutionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var reads = 0;
                    async Task<RoomExecutionSnapshot> Read(RoomExecutionQuery request, CancellationToken cancel)
                    {
                        Assert.Equal(query, request);
                        if (++reads == 1) return before;
                        var updated = await vm.ReadRoomExecutionAsync(profile, request, cancel);
                        refreshed.TrySetResult(updated);
                        return updated;
                    }
                    var window = new RoomExecutionSettingsWindow(owner, profile, room, "pot", members[target], Read, () => true,
                        change => vm.SaveRoomExecutionAsync(profile, change))
                        { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
                    window.Opacity = 0;
                    window.Show();
                    var layout = (DockPanel)window.Content;
                    layout.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<ListBox>()).Single().SelectedItem = "本房个人设置";
                    var panel = (StackPanel)layout.Children.OfType<ScrollViewer>().Single().Content;
                    string Displayed() => panel.Children.OfType<Border>().Select(b => (Grid)b.Child)
                        .Single(g => g.Children.OfType<TextBlock>().First().Text == label)
                        .Children.OfType<DockPanel>().Single().Children.OfType<TextBox>().Single().Text;
                    Assert.Equal(last[target] ?? "", Displayed());
                    vm.RoomSettingsChanged += window.RefreshAfterChange;
                    try
                    {
                        var clock = Stopwatch.StartNew();
                        var saved = await vm.SaveRoomExecutionAsync(profile, new(query, before.InstanceId, before.Session!, personal.Revision, null,
                            new() { [label] = value }, Guid.NewGuid().ToString("N"), [], personal.Registration));
                        Assert.True(saved.Status == "ok", saved.Message);
                        var visible = await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        Assert.Equal(value, Displayed());
                        Assert.Equal(value, visible.Values.Personal!.Values[label]);
                        Assert.Equal(saved.Snapshot!.Values.Personal!.Revision, visible.Values.Personal.Revision);
                        samples.Add(clock.Elapsed.TotalMilliseconds);
                        last[target] = value;
                    }
                    finally { vm.RoomSettingsChanged -= window.RefreshAfterChange; window.Close(); }
                }
                samples.Sort();
                Console.WriteLine($"direction={direction} saved=30 failed=0 unknown=0 P95={samples[28]:F2}ms max={samples[^1]:F2}ms");
                Assert.InRange(samples[28], 0, 2000);
            }
            for (var i = 0; i < 4; i++)
            {
                var final = await vms[i].ReadRoomExecutionAsync(profiles[i], new(code, "pot", members[i]), ct);
                Assert.Equal(last[i], final.Values.Personal!.Values["拾取延迟（毫秒）"]);
            }
            owner.Close();
            foreach (var pipe in pipes) pipe.Dispose();
            foreach (var worker in workers) { await worker.WaitForExitAsync(ct); Assert.Equal(0, worker.ExitCode); }
        }
        finally
        {
            UnifiedRoomServer.UserRootOverrideForTest = previousRoot;
            foreach (var pipe in pipes) pipe.Dispose();
            foreach (var client in clients) await client.DisposeAsync();
            foreach (var worker in workers)
            {
                if (!worker.HasExited) await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
                worker.Dispose();
            }
            await server.StopAsync(CancellationToken.None);
        }
    }
}
