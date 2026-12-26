using System.IO.Pipes;
using System.Reflection;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

// 由 FourExecutorsPersistAndRefreshThroughGateway 单独启动。每个进程维护一份真实 BGI 配置和订阅。
public class IsolatedSettingsPipeEndpoint
{
    public sealed class EndpointFactAttribute : FactAttribute
    {
        public EndpointFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("BGI_ISOLATED_SETTINGS_PIPE") == null) Skip = "仅由四端集成用例启动";
        }
    }

    [EndpointFact]
    public async Task ServeIsolatedSettingsPipe()
    {
        var id = Environment.GetEnvironmentVariable("BGI_ISOLATED_SETTINGS_PIPE");
        Assert.True(Guid.TryParseExact(id, "N", out _));
        using var life = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = life.Token;
        var root = Directory.CreateTempSubdirectory("bgi-settings-" + id + "-");
        var config = typeof(ConfigService).GetField("<Config>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = config.GetValue(null);
        var startup = Global.StartUpPath;
        try
        {
            Global.StartUpPath = root.FullName;
            Assert.StartsWith(root.FullName, Global.UserRoot);
            var fixture = new AllConfig();
            // 原配置列表查询也会枚举快捷键，不在测试宿主注册默认 F11。
            fixture.HotKeyConfig.BgiEnabledHotkey = "";
            config.SetValue(null, fixture);
            var grouped = Environment.GetEnvironmentVariable("BGI_ISOLATED_SETTINGS_GROUP") == "1";
            var handler = new Service.Instance.MessageHandlers.InstanceRequestHandler(null!, null!, null!, _ => { }, _ => { }, NullLogger.Instance);
            var started = new TaskCompletionSource<System.Windows.Application>(TaskCreationOptions.RunContinuationsAsynchronously);
            Thread? dispatcher = null;
            Core.Script.Group.ScriptGroup? liveGroup = null;
            if (grouped)
            {
                var dir = Directory.CreateDirectory(Path.Combine(Global.UserRoot, "ScriptGroup"));
                File.WriteAllText(Path.Combine(dir.FullName, "G.json"), """
                    {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","runNum":1,
                    "soloTaskSettingsObject":{"multiplayerEnabled":true,"multiplayerRole":"member","pickupDelay":50,"other":13}},
                    {"name":"其他任务","type":"SoloTask","status":"Disabled","soloTaskSettingsObject":{"pickupDelay":70}}]}
                    """);
                dispatcher = new Thread(() =>
                {
                    try
                    {
                        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                        app.Dispatcher.InvokeAsync(() => started.SetResult(app));
                        app.Run();
                    }
                    catch (Exception ex) { started.TrySetException(ex); }
                }) { IsBackground = true };
                dispatcher.SetApartmentState(ApartmentState.STA);
                dispatcher.Start();
                var ui = await started.Task.WaitAsync(ct);
                liveGroup = await ui.Dispatcher.InvokeAsync(() => Core.Script.Group.ScriptGroup.FromJson(
                    File.ReadAllText(Path.Combine(dir.FullName, "G.json"))));
                Assert.Equal("G", liveGroup.Name);
            }
            await using var pipe = new NamedPipeServerStream("room-settings-" + id, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(ct);
            await using var connection = new InstanceConnection(pipe, null!, NullLogger.Instance);
            var session = liveGroup == null ? ExternalInterfaceSession.GetOrCreate(connection) : new ExternalInterfaceSession(connection, [liveGroup]);
            var checkRunning = grouped;
            async Task Receive()
            {
                while (await InstanceIpcProtocol.ReadFrameAsync(pipe, ct) is { } frame)
                {
                    var request = InstanceIpcProtocol.ReadJson(frame);
                    Assert.Contains(request.Operation, new[] { "ext.hello", "ext.roomAction.peek", "ext.roomSettings.read", "ext.roomSettings.write", "ext.config.list" });
                    InstanceIpcEnvelope response;
                    if (checkRunning && request.Operation == "ext.roomSettings.write")
                    {
                        checkRunning = false;
                        var file = Path.Combine(Global.UserRoot, "ScriptGroup", "G.json");
                        var before = File.ReadAllBytes(file);
                        var originalGroup = liveGroup!.ToJson();
                        var runner = GameTask.RunnerContext.Instance;
                        var previous = runner.taskProgress;
                        var gate = GameTask.Common.TaskControl.TaskSemaphore;
                        Assert.True(await gate.WaitAsync(0, ct));
                        try
                        {
                            runner.taskProgress = new() { CurrentScriptGroupName = "G" };
                            response = await session.RouteAsync(handler, request, ct);
                            Assert.Equal("room_settings_rejected", response.ErrorCode);
                            Assert.Contains("此组正在运行", response.ErrorMessage);
                            Assert.Equal(before, File.ReadAllBytes(file));
                            Assert.Equal(originalGroup, liveGroup.ToJson());
                            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
                        }
                        finally
                        {
                            runner.taskProgress = previous;
                            gate.Release();
                        }
                    }
                    else response = await session.RouteAsync(handler, request, ct);
                    await connection.WriteJsonAsync(response, ct);
                }
            }
            var loop = Receive();
            typeof(InstanceConnection).GetField("_receiveTask", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(connection, loop);
            ExternalInterfaceEventHub.Instance.Subscribe(session.SessionId, connection, [ExternalInterfaceEventNames.RoomSettingsChanged]);
            try { await loop; }
            finally { ExternalInterfaceEventHub.Instance.RemoveSession(session.SessionId); }
            if (grouped)
            {
                var app = await started.Task;
                await app.Dispatcher.InvokeAsync(app.Shutdown);
                Assert.True(dispatcher!.Join(TimeSpan.FromSeconds(5)));
                Assert.False(Directory.Exists(Path.Combine(Global.UserRoot, "RoomExecution")));
                var group = Core.Script.Group.ScriptGroup.FromJson(File.ReadAllText(Path.Combine(Global.UserRoot, "ScriptGroup", "G.json")));
                var task = group.Projects[0].SoloTaskSettingsObject!;
                Assert.Equal("13", task["other"]!.ToString());
                Assert.Equal("70", group.Projects[1].SoloTaskSettingsObject!["pickupDelay"]!.ToString());
                Assert.Equal(Environment.GetEnvironmentVariable("BGI_ISOLATED_SETTINGS_EXPECTED"), task["pickupDelay"]!.ToString());
                Assert.Equal(task["pickupDelay"]!.ToString(), liveGroup!.Projects[0].SoloTaskSettingsObject!["pickupDelay"]!.ToString());
            }
            else Assert.Single(Directory.GetFiles(Path.Combine(Global.UserRoot, "RoomExecution"), "*.json"));
        }
        finally
        {
            life.Cancel();
            config.SetValue(null, original);
            Global.StartUpPath = startup;
            root.Delete(true);
        }
    }
}
