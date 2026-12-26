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
            config.SetValue(null, new AllConfig());
            await using var pipe = new NamedPipeServerStream("room-settings-" + id, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(ct);
            await using var connection = new InstanceConnection(pipe, null!, NullLogger.Instance);
            var session = ExternalInterfaceSession.GetOrCreate(connection);
            async Task Receive()
            {
                while (await InstanceIpcProtocol.ReadFrameAsync(pipe, ct) is { } frame)
                {
                    var request = InstanceIpcProtocol.ReadJson(frame);
                    Assert.Contains(request.Operation, new[] { "ext.hello", "ext.roomAction.peek", "ext.roomSettings.read", "ext.roomSettings.write" });
                    var response = await session.RouteAsync(null!, request, ct);
                    await connection.WriteJsonAsync(response, ct);
                }
            }
            var loop = Receive();
            typeof(InstanceConnection).GetField("_receiveTask", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(connection, loop);
            ExternalInterfaceEventHub.Instance.Subscribe(session.SessionId, connection, [ExternalInterfaceEventNames.RoomSettingsChanged]);
            try { await loop; }
            finally { ExternalInterfaceEventHub.Instance.RemoveSession(session.SessionId); }
            var files = Directory.GetFiles(Path.Combine(Global.UserRoot, "RoomExecution"), "*.json");
            Assert.Single(files);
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
