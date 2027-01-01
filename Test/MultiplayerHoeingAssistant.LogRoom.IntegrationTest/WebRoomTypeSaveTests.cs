using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Hubs;
using BgiCoordinatorServer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed class WebRoomTypeSaveTests
{
    [Theory]
    [InlineData("normal", "ok", "hoeing", "hoeing")]
    [InlineData("oldServer", "rejected", "auto", "auto")]
    [InlineData("localLocked", "unknown", "hoeing", "auto")]
    [InlineData("invalidReply", "unknown", "hoeing", "auto")]
    public async Task WebRoomTypeReceiptSeparatesServerWriteFromLocalSave(string scenario, string status, string serverType, string localType)
    {
        Assert.True(AssistantDataDirectory.IsExplicit, "必须使用隔离 NEXUSBGI_DATA_ROOT。");
        var root = Path.Combine(AssistantDataDirectory.Root, "room-type-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var registrationRoot = Path.Combine(root, "server");
        var registry = new ControlRoomAuth(registrationRoot);
        const string uid = "123456789", password = "fixture-only";
        var created = registry.Create(password, uid, [uid]);
        Assert.True(created.Success, created.Reason);
        var filter = new RoomTypeReplyFilter(scenario);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(_ => new RoomManager(50));
        builder.Services.AddSingleton<GatewaySessionTracker>();
        builder.Services.AddSingleton<GatewayBroadcaster>();
        builder.Services.AddSingleton<RoomPhaseObserver>();
        builder.Services.AddSingleton<RoomOperations>();
        builder.Services.AddSingleton<GatewayDispatcher>();
        builder.Services.AddSignalR(options => options.AddFilter(filter));
        await using var app = builder.Build();
        app.MapHub<GatewayHub>("/gateway");
        app.MapHub<CoordinatorHub>("/hub");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await app.StartAsync(budget.Token);

        var profile = new AssistantRoomProfile { Id = "fixture", Name = "测试档案", RoomCode = created.RoomCode,
            ServerUrl = app.Urls.Single(), TeamUids = [uid], ExpectedHoeingPlayers = 1, Password = password, RoomType = "auto" };
        var config = new AssistConfig { PlayerUid = uid, ClientInstanceId = Guid.NewGuid().ToString("N"), BypassSystemProxy = true,
            RoomProfiles = [profile], ActiveRoomProfileId = profile.Id, LocalRoomProfileId = profile.Id };
        profile.ApplyTo(config);
        var vm = new MainViewModel { RoomCode = profile.RoomCode };
        var manager = new AssistConfigManager();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var profilePath = Path.Combine(root, "assistant", "profile.json");
        typeof(AssistConfigManager).GetField("_configPath", flags)!.SetValue(manager, profilePath);
        typeof(MainViewModel).GetField("_config", flags)!.SetValue(vm, config);
        typeof(MainViewModel).GetField("_configManager", flags)!.SetValue(vm, manager);
        Assert.True(manager.TrySave(config));
        var originalConfig = manager.ReadRawJson();
        var method = typeof(MainViewModel).GetMethod("ExecuteMistletoeWebAsync", flags)!;
        async Task<JsonObject> Web(string operation, object? payload = null, string? revision = null)
        {
            var request = new JsonObject { ["operation"] = operation, ["targetInstanceId"] = config.ClientInstanceId,
                ["expectedMachineId"] = HostMachineIdentity.Current, ["requestId"] = Guid.NewGuid().ToString("N"),
                ["expectedRevision"] = revision, ["payload"] = JsonSerializer.SerializeToNode(payload) };
            var response = await (Task<object>)method.Invoke(vm, [request, "bridge", true, budget.Token])!;
            return JsonSerializer.SerializeToNode(response)!.AsObject();
        }

        var profiles = await Web("room.profiles.get");
        Assert.Equal("ok", profiles["status"]?.GetValue<string>());
        var settings = await Web("room.profiles.type", profile.Id);
        Assert.Equal("ok", settings["status"]?.GetValue<string>());
        var draft = new { profileId = profile.Id, name = profile.Name, note = profile.Note, serverUrl = profile.ServerUrl,
            roomCode = profile.RoomCode, memberUids = profile.TeamUids, expectedPlayers = profile.ExpectedHoeingPlayers,
            roomType = "hoeing", settingsRevision = settings["revision"]!.GetValue<string>() };
        JsonObject result;
        // A separate writer holding the real config write permit does not prevent the server from saving.
        using (var held = scenario == "localLocked" ? File.Open(Path.Combine(Path.GetDirectoryName(profilePath)!,
            ConfigFileWriteGate.LockFileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            result = await Web("room.profiles.save", draft, profiles["revision"]!.GetValue<string>());

        var message = result["message"]!.GetValue<string>();
        Assert.True(result["status"]?.GetValue<string>() == status, message);
        Assert.Equal(1, filter.Writes);
        Assert.Equal(serverType, new ControlRoomAuth(registrationRoot).ReadMemberRegistration(created.RoomCode, uid, password)!.RoomType);
        Assert.Equal(localType, config.RoomProfiles.Single().RoomType);
        if (localType == "auto") Assert.Equal(originalConfig, manager.ReadRawJson());
        if (scenario == "localLocked")
        {
            Assert.Contains("服务器已确认房型设置", message);
            Assert.Contains("本机档案未能保存", message);
            Assert.DoesNotContain("原设置保留", message);
        }
        var receipt = await Web("operation.get", result["operationId"]!.GetValue<string>());
        Assert.Equal(status, receipt["status"]?.GetValue<string>());
        Assert.Equal(1, filter.Writes);
    }

    private sealed class RoomTypeReplyFilter(string scenario) : IHubFilter
    {
        public int Writes;

        public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
        {
            if (context.HubMethodArguments.FirstOrDefault() is not GatewayEnvelope request
                || request.Name is not ("control.roomMemberType" or "control.roomMemberTypeChecked"))
                return await next(context);
            Interlocked.Increment(ref Writes);
            if (scenario == "oldServer" && request.Name == "control.roomMemberTypeChecked")
                return new GatewayEnvelope { Name = request.Name, RequestId = request.RequestId, Type = GatewayProtocol.MessageTypes.Response,
                    Payload = GatewayEnvelope.ToPayload(new { error = new { code = GatewayProtocol.ErrorCodes.UnsupportedOperation, message = "fixture: old operation set" } }) };
            var result = await next(context);
            if (scenario == "invalidReply" && result is GatewayEnvelope response)
                response.Payload!["success"] = "missing confirmation";
            return result;
        }
    }
}
