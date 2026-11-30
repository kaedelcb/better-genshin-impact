using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Gateway;
using BetterGenshinImpact.GameTask.AutoHoeing.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.ViewModel.Pages.View;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

public sealed class HostWorldClientTests
{
    [Fact]
    public void ConfigurationPersistsTheSamePerPlayerOptionForBothRoles()
    {
        var settings = new Dictionary<string, object?>();
        var config = new AutoHoeingConfig();
        var vm = new MultiplayerHoeingSettingsViewModel(settings, config, ["1"], "1");
        Assert.False(vm.StandbyOnly);
        vm.StandbyOnly = true;
        vm.WriteMultiplayerSettings(settings);
        Assert.True(Assert.IsType<bool>(settings["standbyOnly"]));
        vm.RoleSelection = "成员（加入房间）";
        vm.StandbyOnly = false;
        vm.WriteMultiplayerSettings(settings);
        Assert.False(Assert.IsType<bool>(settings["standbyOnly"]));
        vm.StandbyOnly = true;
        vm.WriteMultiplayerSettings(settings);
        Assert.True(Assert.IsType<bool>(settings["standbyOnly"]));
    }

    [Theory]
    [InlineData(true, false, false, false, false, true)]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, true, false, false, false, true)]
    [InlineData(true, false, true, false, false, false)]
    [InlineData(true, false, false, true, false, false)]
    [InlineData(true, false, false, false, true, false)]
    public void NormalMultiplayerWorldsAllowStandbyWithoutAdmittingDebugOrWorkflowTasks(bool multiplayer, bool multiWorld, bool debug,
        bool soloDebug, bool workflow, bool accepted)
    {
        Assert.Equal(accepted, AutoHoeingTask.HostWorldModeAllowed(multiplayer, multiWorld, debug, soloDebug, workflow));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("member")]
    public void CoordinatedInvocationCanUseTheConfiguredStandbyRole(string role)
    {
        const System.Reflection.BindingFlags privateInstance = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic;
        using var scope = new CoordinatedHoeingScope(true, "batch", ["host", "guest"]);
        var task = new AutoHoeingTask(settings: new Dictionary<string, object?> { ["standbyOnly"] = true });
        typeof(AutoHoeingTask).GetField("_config", privateInstance)!.SetValue(task, new AutoHoeingConfig
        {
            PlayerUid = role == "host" ? "host" : "guest",
            MultiplayerRole = role,
            ExpectedPlayerCount = 2,
        });
        typeof(AutoHoeingTask).GetMethod("ApplySettingsOverride", privateInstance)!.Invoke(task, null);
        typeof(AutoHoeingTask).GetMethod("RequireStandbyConfiguration", privateInstance)!.Invoke(task, null);
        Assert.True(Assert.IsType<bool>(typeof(AutoHoeingTask).GetMethod("CanOfferStandby", privateInstance)!
            .Invoke(task, [role == "member"])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RoomRequestsKeepTheBatchIdentityAndNegotiateOnlyWithCompatibleServers(bool supportsBatchStandby)
    {
        const string batch = "test-batch";
        string[] roster = ["host", "guest"];
        using var scope = new CoordinatedHoeingScope(true, batch, roster);
        await using var client = new CoordinatorClient { _testIsConnectedOverride = true };
        var gateway = client.GetOrCreateGatewayForTest();
        string[] capabilities = supportsBatchStandby
            ? [GatewayProtocol.HostProvidesWorldCapability, GatewayProtocol.CoordinatedStandbyCapability]
            : [GatewayProtocol.HostProvidesWorldCapability];
        typeof(BgiGatewayClient).GetProperty(nameof(BgiGatewayClient.ServerCapabilities))!.SetValue(gateway, capabilities);
        var calls = new List<GatewayEnvelope>();
        gateway._testInvokeOverride = (_, request, _) =>
        {
            calls.Add(request);
            return Task.FromResult(Reply(request, new { success = true, roomCode = "code", negotiatesStandby = supportsBatchStandby,
                standbySessionId = supportsBatchStandby ? "instance" : null }));
        };

        if (!supportsBatchStandby)
        {
            await Assert.ThrowsAsync<HoeingStartupException>(() => client.CreateRoomAsync("host", null, "host", 2,
                negotiateStandby: true, standbyOnly: true));
            await Assert.ThrowsAsync<HoeingStartupException>(() => client.JoinRoomAsync("code", "guest", "guest",
                acceptsStandby: true, standbyOnly: true));
            Assert.Empty(calls);
        }

        Assert.Equal("code", await client.CreateRoomAsync("host", null, "host", 2,
            negotiateStandby: true, standbyOnly: supportsBatchStandby));
        Assert.True(await client.JoinRoomAsync("code", "guest", "guest", acceptsStandby: true));
        Assert.Collection(calls, create =>
        {
            Assert.Equal(GatewayProtocol.Names.RoomCreate, create.Name);
            Assert.Equal(batch, create.GetString("hoeingBatchId"));
            Assert.Equal(supportsBatchStandby, create.GetBool("negotiateStandby"));
            Assert.Equal(supportsBatchStandby, create.GetBool("standbyOnly"));
        }, join =>
        {
            Assert.Equal(GatewayProtocol.Names.RoomJoin, join.Name);
            Assert.Equal(batch, join.GetString("hoeingBatchId"));
            Assert.Equal(supportsBatchStandby, join.GetBool("acceptsStandby"));
            Assert.False(join.GetBool("standbyOnly"));
        });
    }

    [Fact]
    public async Task AStandbyRoomJoinReceiptMustNameItsInstance()
    {
        await using var client = new CoordinatorClient { _testIsConnectedOverride = true };
        var gateway = client.GetOrCreateGatewayForTest();
        gateway._testInvokeOverride = (_, request, _) => Task.FromResult(Reply(request, new { success = true, negotiatesStandby = true }));
        Assert.False(await client.JoinRoomAsync("code", "guest", "guest"));
    }

    [Fact]
    public async Task FrozenExecutorSetDoesNotHideThePhysicalHostOrAcceptADifferentRoster()
    {
        await using var client = new CoordinatorClient { _testIsConnectedOverride = true };
        await JoinHostWorld(client);
        var state = new HostWorldState("instance", "host", ["guest"], "running", ["route.json"], null, new string('a', 64), ["host"]);
        var gateway = client.GetOrCreateGatewayForTest();
        gateway._testInvokeOverride = (_, request, _) =>
        {
            Assert.Equal("code", request.RoomCode);
            Assert.Equal("instance", request.GetString("sessionId"));
            return Task.FromResult(Reply(request, new { state }));
        };
        client.HostPlayerUid = "host";
        client.CurrentRoomPlayerCount = 2;
        Assert.Equal("running", (await client.ReadOrUpdateHostWorldAsync(CancellationToken.None)).Phase);
        Assert.Equal("host", client.HostPlayerUid);
        Assert.Equal(2, client.CurrentRoomPlayerCount);
        Assert.Equal(1, client.FrozenRouteExecutorCount);
        Assert.False(client.IsRouteExecutor("host"));
        Assert.True(client.IsRouteExecutor("guest"));
        state = state with { ExecutorUids = ["guest", "late"] };
        await Assert.ThrowsAsync<MultiplayerSessionFailedException>(() => client.ReadOrUpdateHostWorldAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ClosedRoomNeedsRealTerminalReceiptAndCanReplayItAfterLostAcknowledgement()
    {
        await using var client = new CoordinatorClient { _testIsConnectedOverride = true };
        await JoinHostWorld(client);
        client.EndRoomSession("closed");
        var state = new HostWorldState("instance", "host", ["guest"], "running", ["route.json"], null, new string('a', 64), ["host"]);
        var gateway = client.GetOrCreateGatewayForTest();
        gateway._testInvokeOverride = (_, request, _) => Task.FromResult(Reply(request, new { state }));
        await Assert.ThrowsAsync<MultiplayerSessionFailedException>(() => client.ReadOrUpdateHostWorldAsync(CancellationToken.None));
        state = state with { Phase = "completed" };
        Assert.True((await client.ReadOrUpdateHostWorldAsync(CancellationToken.None, "finish")).IsSuccess);
    }

    [Fact]
    public async Task CancellingARequestWinsOverAReturnedSuccess()
    {
        await using var client = new CoordinatorClient { _testIsConnectedOverride = true };
        await JoinHostWorld(client);
        using var stop = new CancellationTokenSource();
        var gateway = client.GetOrCreateGatewayForTest();
        gateway._testInvokeOverride = (_, request, _) =>
        {
            stop.Cancel();
            return Task.FromResult(Reply(request, new { state = new HostWorldState("instance", "host", ["guest"], "noRoutes", [], null, StandbyUids: ["host"]) }));
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadOrUpdateHostWorldAsync(stop.Token));
    }

    [Fact]
    public void AnExplicitEmptyManifestIsDifferentFromAMissingManifestOrNoExecutor()
    {
        var state = new HostWorldState("instance", "host", ["guest"], "noRoutes", [], null, StandbyUids: ["host"]);
        state.RequireIdentity("instance", "host", true, "host", null, standbyOnly: true);
        Assert.Throws<MultiplayerSessionFailedException>(() => (state with { RouteNames = null })
            .RequireIdentity("instance", "host", true, "host", null, standbyOnly: true));
        Assert.Throws<MultiplayerSessionFailedException>(() => (state with { ExecutorUids = [] })
            .RequireIdentity("instance", "host", true, "host", null, standbyOnly: true));
    }

    [Fact]
    public void ALocalFallbackFileWithTheSameNameNeedsThePublishedContent()
    {
        var route = Path.Combine(AppContext.BaseDirectory, $"host-world-digest-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(route, "first route content");
            var original = AutoHoeingTask.ComputeHostWorldManifestDigest([route], CancellationToken.None);
            File.WriteAllText(route, "different route content");
            Assert.NotEqual(original, AutoHoeingTask.ComputeHostWorldManifestDigest([route], CancellationToken.None));
        }
        finally { File.Delete(route); }
    }

    [Fact]
    public void PersonalRoleMustMatchTheSameFrozenDecisionForOwnerAndGuest()
    {
        var state = new HostWorldState("instance", "host", ["host", "runner"], "ready", null, null, StandbyUids: ["idle"]);
        state.RequireIdentity("instance", "host", true, "host", null);
        state.RequireIdentity("instance", "runner", false, "host", null);
        state.RequireIdentity("instance", "idle", false, "host", null, standbyOnly: true);
        Assert.Throws<MultiplayerSessionFailedException>(() => state.RequireIdentity("instance", "idle", false, "host", null));
        Assert.Throws<MultiplayerSessionFailedException>(() => state.RequireIdentity("instance", "host", true, "host", null, standbyOnly: true));
        var regular = new HostWorldState("instance", "host", [], "regular", null, null);
        Assert.Throws<MultiplayerSessionFailedException>(() => regular.RequireIdentity("instance", "idle", false, "host", null, standbyOnly: true));
    }

    [Fact]
    public void RotationChangesTheWorldOwnerButNotPlayerChoices()
    {
        var first = new HostWorldState("one", "idle", ["runner"], "ready", null, null, StandbyUids: ["idle"]);
        var second = first with { SessionId = "two", HostUid = "runner" };
        Assert.True(AutoHoeingTask.HasSameStandbyRoles(first, second));
        Assert.False(AutoHoeingTask.HasSameStandbyRoles(first, second with { ExecutorUids = ["idle"], StandbyUids = ["runner"] }));
        Assert.False(AutoHoeingTask.HasSameStandbyRoles(first, second with { ExecutorUids = ["runner", "unexpected"] }));
        Assert.False(AutoHoeingTask.HasSameStandbyRoles(first, second with { Phase = "regular", ExecutorUids = [], StandbyUids = null }));
    }

    [Fact]
    public void ReceiptsUpdateOnlyTheOwnWorldCdAndDoNotExtendItOnReplay()
    {
        var data = Path.Combine(AppContext.BaseDirectory, $"standby-cd-{Guid.NewGuid():N}");
        try
        {
            var route = new RouteInfo { FileName = "finished.json", NormalMonsterCount = 1, PickupHistory = ["keep"] };
            var unconfirmed = new RouteInfo { FileName = "never-finished.json", EliteMonsterCount = 1 };
            var owner = new CdManager();
            var runner = new CdManager();
            owner.Load(data, "owner");
            runner.Load(data, "runner");
            // A previous expired record on the owner is kept as metadata, not replaced with guest pickup data.
            var completed = new DateTime(2026, 11, 24, 15, 30, 0, 345, DateTimeKind.Utc);
            var old = new CdRecord { FileName = route.FileName, Items = ["keep"], CdTime = completed.ToLocalTime().AddDays(-1) };
            Directory.CreateDirectory(Path.Combine(data, "records"));
            File.WriteAllText(Path.Combine(data, "records", "owner.json"), System.Text.Json.JsonSerializer.Serialize(new[] { old }));
            owner.Load(data, "owner");
            Assert.True(owner.ApplyVerifiedCompletion(route, 15, completed));
            owner.SaveOrThrow(atomic: true);
            owner.Load(data, "owner");
            Assert.False(owner.ApplyVerifiedCompletion(route, 15, completed));
            Assert.False(owner.ApplyVerifiedCompletion(route, 50, completed.AddDays(-1)));
            owner.InitializeRoute(route);
            Assert.Equal(new DateTime(2026, 11, 25, 3, 30, 0, DateTimeKind.Utc), route.CdTime.ToUniversalTime());
            Assert.Equal(new[] { 15d }, route.Records);
            Assert.Contains("keep", route.PickupHistory);
            Assert.False(owner.IsOnCooldownAt(unconfirmed, completed.ToLocalTime()));
            Assert.False(runner.IsOnCooldownAt(route, completed.ToLocalTime()));
        }
        finally { if (Directory.Exists(data)) Directory.Delete(data, recursive: true); }
    }

    private static async Task JoinHostWorld(CoordinatorClient client)
    {
        var gateway = client.GetOrCreateGatewayForTest();
        gateway._testInvokeOverride = (_, request, _) => Task.FromResult(Reply(request,
            new { success = true, negotiatesStandby = true, standbySessionId = "instance" }));
        Assert.True(await client.JoinRoomAsync("code", "guest", "guest"));
    }

    private static GatewayEnvelope Reply(GatewayEnvelope request, object payload) => new()
    {
        Type = GatewayProtocol.MessageTypes.Response,
        Name = request.Name,
        Payload = GatewayEnvelope.ToPayload(payload),
    };
}
