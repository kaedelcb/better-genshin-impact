using System.Text.Json;
using System.Text.Json.Nodes;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Moq;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class MemberCardOperationsTests
{
    private const string Password = "member-card-fixture";
    private const string SwitchResult = "control.memberSwitch.result";
    private static GatewayHandlerContext Connection(string id) => GatewayHandlerContext.V3(id);

    private static async Task<GatewayEnvelope> Call(GatewayTestHarness h, GatewayHandlerContext connection, string name, object payload) =>
        await h.Dispatcher.DispatchAsync(connection, new GatewayEnvelope
        {
            Name = name, Type = GatewayProtocol.MessageTypes.Command,
            RequestId = Guid.NewGuid().ToString("N"), Payload = GatewayEnvelope.ToPayload(payload),
        });

    private static async Task Join(GatewayTestHarness h, GatewayHandlerContext connection, string room, string uid,
        bool observer = false, string instance = "", string machine = "", string? name = null)
    {
        await h.Dispatcher.DispatchAsync(connection, GatewayTestHarness.HelloEnvelope());
        Assert.True((await h.Ops.JoinControlRoomAsync(connection, room, Password, uid, name ?? uid, isRemote: observer,
            clientInstanceId: instance, machineId: machine)).Success);
    }

    private static GatewayEnvelope[] Events(GatewayTestHarness h, string name) => h.GatewayClientProxy.Invocations
        .Where(call => call.Arguments[0] as string == GatewayProtocol.Callbacks.Event)
        .Select(call => ((object?[])call.Arguments[1])[0]).OfType<GatewayEnvelope>().Where(env => env.Name == name).ToArray();

    private static RemoteCommand Outgoing(GatewayTestHarness h) =>
        Assert.Single(Events(h, GatewayProtocol.LegacyEventMap["RemoteCommand"])).Payload!["command"]!.Deserialize<RemoteCommand>(GatewayJson.Options)!;

    private static RemoteCommand SwitchReply(RemoteCommand request, string status, string message, object[]? choices = null) => new()
    {
        Cmd = "task_policy.data", RoomCode = request.RoomCode, CommandId = request.CommandId,
        Target = [request.SenderUid], TargetInstanceId = request.TargetInstanceId, SenderUid = request.Target[0],
        Params = new()
        {
            ["ok"] = status == "ok" ? "true" : "false", ["memberBindingVersion"] = "1",
            ["memberBindingMachineId"] = "machine", ["memberBindingProfileId"] = "source-local-profile",
            ["memberRoomSwitchV1"] = JsonSerializer.Serialize(new { Status = status, Message = message, Choices = choices }),
        },
    };

    [Fact]
    public async Task BrowserSwitchUsesDesktopMemberWireAndRelaysOnlyTheOriginalReceiptAfterDeparture()
    {
        var h = new GatewayTestHarness();
        var pc = Connection("pc"); var other = Connection("other"); var browser = Connection("browser");
        var created = h.Ops.CreateControlRoom(pc, Password, "10001", ["10001", "10002"]);
        Assert.True(created.Success);
        var room = created.RoomCode;
        await Join(h, pc, room, "10001", instance: "instance", machine: "machine");
        await Join(h, other, room, "10002", instance: "other-instance", machine: "other-machine");
        await Join(h, browser, room, "web_browser", name: "10001");
        var pull = new RoomOperations.MemberCardSwitchRequest("browser-catalog", room, "10001", "instance", "machine", pc.ConnectionId);
        h.GatewayClientProxy.Invocations.Clear(); h.GatewayHub.Invocations.Clear();
        var receipt = await Call(h, browser, "control.memberSwitch.request", new { request = pull });
        Assert.True(receipt.Payload!["accepted"]!.GetValue<bool>());
        var read = Outgoing(h);
        h.GatewayHub.Verify(hub => hub.Clients.Client(pc.ConnectionId), Times.Once);
        Assert.Equal("task_policy.pull", read.Cmd);
        Assert.Equal("web_browser", read.SenderUid);
        Assert.True(Guid.TryParseExact(read.CommandId, "N", out _));
        Assert.Equal("machine", read.Params!["memberBindingMachineId"].ToString());
        Assert.False(read.Params!.ContainsKey("memberBindingProfileId"));
        Assert.Empty(Events(h, SwitchResult));

        var choice = new RoomOperations.MemberCardSwitchRoom("source-local-profile", "https://old.invalid", room,
            "destination-local-profile", "https://new.invalid", "DEST01", "目标房");
        await h.Ops.SendRemoteCommandAsync(pc, SwitchReply(read, "ok", "", [choice]));
        var catalog = Assert.Single(Events(h, SwitchResult)).Payload!;
        Assert.Equal(pull.RequestId, catalog["requestId"]!.GetValue<string>());
        Assert.Equal(choice.TargetProfileId, catalog["choices"]![0]!["targetProfileId"]!.GetValue<string>());

        h.GatewayClientProxy.Invocations.Clear(); h.GatewayHub.Invocations.Clear();
        var request = pull with { RequestId = "browser-switch", Room = choice, Online = true };
        Assert.Null(GatewayTestHarness.ErrorCode(await Call(h, browser, "control.memberSwitch.request", new { request })));
        var write = Outgoing(h);
        Assert.Equal(choice.SourceProfileId, write.Params!["memberBindingProfileId"].ToString());
        using var payload = JsonDocument.Parse(write.Params!["memberRoomSwitchV1"].ToString()!);
        Assert.True(payload.RootElement.GetProperty("Online").GetBoolean());
        Assert.Equal(choice.TargetProfileId, payload.RootElement.GetProperty("Room").GetProperty("TargetProfileId").GetString());
        await h.Ops.SendRemoteCommandAsync(other, SwitchReply(write, "ok", "不属于此连接"));
        Assert.Empty(Events(h, SwitchResult));

        await h.Ops.LeaveControlRoomAsync(pc, room);
        var reconnected = Connection("reconnected-executor");
        await Join(h, reconnected, room, "10001", instance: "instance", machine: "machine");
        await h.Ops.SendRemoteCommandAsync(reconnected, SwitchReply(write, "ok", "新连接不是原回执路线"));
        Assert.Empty(Events(h, SwitchResult));
        Assert.Empty(Events(h, GatewayProtocol.LegacyEventMap["RemoteCommand"]).Where(e =>
            e.Payload?["command"]?["cmd"]?.GetValue<string>() == "task_policy.data"));
        var relay = Connection("original-room-reply");
        await Join(h, relay, room, "10001", observer: true, machine: "machine");
        var recipients = Mock.Get(h.GatewayHub.Object.Clients);
        h.GatewayClientProxy.Invocations.Clear(); recipients.Invocations.Clear();
        var result = SwitchReply(write, "partial", "已切房；上线未完成");
        await h.Ops.SendRemoteCommandAsync(relay, result);
        var sent = Assert.Single(Events(h, SwitchResult));
        Assert.Equal(room, sent.RoomCode);
        Assert.Equal(request.RequestId, sent.Payload!["requestId"]!.GetValue<string>());
        Assert.Equal(pc.ConnectionId, sent.Payload["targetConnectionId"]!.GetValue<string>());
        Assert.Equal("partial", sent.Payload["status"]!.GetValue<string>());
        Assert.Empty(Events(h, GatewayProtocol.LegacyEventMap["RemoteCommand"]));
        recipients.Verify(clients => clients.Client(browser.ConnectionId), Times.Once);
        recipients.Verify(clients => clients.Client(It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task BrowserSwitchCatalogIsNotReturnedFromAnotherConnectionWithTheSameExecutorIdentity()
    {
        var h = new GatewayTestHarness();
        var pc = Connection("original"); var browser = Connection("browser");
        var created = h.Ops.CreateControlRoom(pc, Password, "10001", ["10001"]);
        Assert.True(created.Success);
        var room = created.RoomCode;
        await Join(h, pc, room, "10001", instance: "instance", machine: "machine");
        await Join(h, browser, room, "web_browser", name: "10001");
        var request = new RoomOperations.MemberCardSwitchRequest("catalog", room, "10001", "instance", "machine", pc.ConnectionId);
        Assert.Null(GatewayTestHarness.ErrorCode(await Call(h, browser, "control.memberSwitch.request", new { request })));
        var read = Outgoing(h);

        await h.Ops.HandleDisconnectAsync(pc, null);
        var reconnected = Connection("reconnected"); var relay = Connection("relay");
        await Join(h, reconnected, room, "10001", instance: "instance", machine: "machine");
        await Join(h, relay, room, "10001", observer: true, machine: "machine");
        h.GatewayClientProxy.Invocations.Clear();
        foreach (var reporter in new[] { reconnected, relay })
            await h.Ops.SendRemoteCommandAsync(reporter, SwitchReply(read, "ok", "", []));
        Assert.Empty(Events(h, SwitchResult));
        Assert.Empty(Events(h, GatewayProtocol.LegacyEventMap["RemoteCommand"]));

        request = request with { RequestId = "new-catalog", TargetConnectionId = reconnected.ConnectionId };
        Assert.Null(GatewayTestHarness.ErrorCode(await Call(h, browser, "control.memberSwitch.request", new { request })));
        await h.Ops.SendRemoteCommandAsync(reconnected, SwitchReply(Outgoing(h), "ok", "", []));
        Assert.Equal(request.RequestId, Assert.Single(Events(h, SwitchResult)).Payload!["requestId"]!.GetValue<string>());
    }

    [Fact]
    public async Task PurchaseResetOptionsUseActualRolesAndRejectChangesBeforeAuthorizing()
    {
        var h = new GatewayTestHarness();
        string[] uids = ["10001", "10002", "10003", "10004", "10005"];
        var pc = Connection("pc"); var monitor = Connection("monitor"); var web = Connection("web"); var secondary = Connection("secondary");
        var created = h.Ops.CreateControlRoom(pc, Password, uids[0], uids, roomType: ControlRoomType.Purchase);
        Assert.True(created.Success);
        var room = created.RoomCode;
        await Join(h, pc, room, uids[0], instance: "instance", machine: "machine");
        await Join(h, monitor, room, uids[0], observer: true);
        await Join(h, web, room, "web_main", name: uids[0]);
        await Join(h, secondary, room, "web_logviewer_secondary", observer: true);
        h.Ops.SyncArtifactsPurchase(monitor, new(room, false, false, 0, Settings: new(uids[1..4].ToList())));
        var target = new RoomOperations.MemberCardResetAddress(room, uids[0], "instance", "machine", pc.ConnectionId);
        async Task<JsonArray> Options(GatewayHandlerContext conn)
        {
            var response = await Call(h, conn, "control.memberReset.options", new { target });
            Assert.Null(GatewayTestHarness.ErrorCode(response));
            Assert.True(response.Payload!["purchase"]!.GetValue<bool>());
            return response.Payload!["choices"]!.AsArray();
        }
        static JsonNode Scope(JsonArray options, string scope) => Assert.Single(options, row => row!["scope"]!.GetValue<string>() == scope)!;
        static string[] Uids(JsonNode group) => group["targets"]!.AsArray().Select(row => row!["uid"]!.GetValue<string>()).ToArray();
        var options = await Options(web);
        Assert.Equal(new[] { uids[0], uids[4] }, Uids(Scope(options, "mains")));
        Assert.Equal(uids[1..4], Uids(Scope(options, "holders")));
        Assert.Equal("member", Assert.Single(await Options(secondary))!["scope"]!.GetValue<string>());
        // Insecure HTTP can use the web request-ID fallback rather than crypto.randomUUID().
        var request = new RoomOperations.MemberCardResetRequest(target, "reset_webfixture123", "mains",
            Scope(options, "mains")["revision"]!.GetValue<string>(), OnlineAfterReset: true);

        h.Ops.SyncArtifactsPurchase(monitor, new(room, false, false, 0, Settings: new(uids[2..].ToList())));
        Assert.Equal("member_reset_scope_changed", GatewayTestHarness.ErrorCode(
            await Call(h, web, "control.memberReset.apply", new { request })));
        options = await Options(web);
        request = request with { Revision = Scope(options, "mains")["revision"]!.GetValue<string>() };
        var applied = await Call(h, web, "control.memberReset.apply", new { request });
        Assert.Null(GatewayTestHarness.ErrorCode(applied));
        var grant = applied.Payload!.Deserialize<CoordinatedBatchResetResult>(GatewayJson.Options)!;
        Assert.Equal(request.ResetId, grant.ResetId);
        Assert.True(grant.OnlineAfterReset);
        Assert.Equal(new[] { uids[0], uids[1] }, grant.TargetUids);
        Assert.Equal("member_reset_scope_changed", GatewayTestHarness.ErrorCode(
            await Call(h, secondary, "control.memberReset.apply", new { request })));
    }

    private static async Task<RoomOperations.MemberCardResetRequest> ConfirmResetChoice(GatewayTestHarness h,
        GatewayHandlerContext browser, RoomOperations.MemberCardResetAddress target, string scope, string resetId)
    {
        var options = await Call(h, browser, "control.memberReset.options", new { target });
        Assert.Null(GatewayTestHarness.ErrorCode(options));
        var choice = Assert.Single(options.Payload!["choices"]!.AsArray(), row => row?["scope"]?.GetValue<string>() == scope)!;
        Assert.True(choice["available"]!.GetValue<bool>());
        return new(target, resetId, scope, choice["revision"]!.GetValue<string>());
    }

    private static async Task<CoordinatedBatchResetResult> ApplyResetChoice(GatewayTestHarness h, GatewayHandlerContext browser,
        RoomOperations.MemberCardResetRequest request)
    {
        var result = await Call(h, browser, "control.memberReset.apply", new { request });
        Assert.Null(GatewayTestHarness.ErrorCode(result));
        var reset = result.Payload!.Deserialize<CoordinatedBatchResetResult>(GatewayJson.Options)!;
        Assert.Equal(request.ResetId, reset.ResetId);
        Assert.NotEqual("stale_reset", reset.Reason);
        return reset;
    }

    private static RemoteCommand ResetCommand(string room, CoordinatedBatchResetResult reset, params string[] targets) => new()
    {
        Cmd = "reset_state", RoomCode = room, CommandId = reset.ResetId, Target = targets.ToList(),
        Params = new() { ["resetId"] = reset.ResetId, ["generation"] = reset.Generation, ["batchId"] = reset.BatchId },
    };

    [Theory]
    [InlineData("connection")]
    [InlineData("machine")]
    [InlineData("instance")]
    public async Task BrowserResetDispatchSkipsOnlyTheExecutorThatChangedAfterAuthorization(string changed)
    {
        var h = new GatewayTestHarness();
        var pc = Connection("pc"); var peer = Connection("peer"); var browser = Connection("browser");
        var created = h.Ops.CreateControlRoom(pc, Password, "10001", ["10001", "10002"]);
        Assert.True(created.Success);
        var room = created.RoomCode;
        await Join(h, pc, room, "10001", instance: "instance", machine: "machine");
        await Join(h, peer, room, "10002", instance: "peer-instance", machine: "peer-machine");
        await Join(h, browser, room, "web_browser", name: "10001");
        var address = new RoomOperations.MemberCardResetAddress(room, "10001", "instance", "machine", pc.ConnectionId);
        var request = await ConfirmResetChoice(h, browser, address, "all", "reset_frozenroster");
        var reset = await ApplyResetChoice(h, browser, request);
        Assert.Equal(new[] { "10001", "10002" }, reset.TargetUids);
        var replacement = changed == "connection" ? Connection("replacement") : pc;
        if (changed == "connection") await h.Ops.HandleDisconnectAsync(pc, null);
        await Join(h, replacement, room, "10001", instance: changed == "instance" ? "new-instance" : "instance",
            machine: changed == "machine" ? "new-machine" : "machine");

        h.GatewayClientProxy.Invocations.Clear();
        var recipients = Mock.Get(h.GatewayHub.Object.Clients);
        recipients.Invocations.Clear();
        await h.Ops.SendRemoteCommandAsync(browser, ResetCommand(room, reset, "10001", "10002"));
        var sent = Outgoing(h);
        Assert.Equal("10002", Assert.Single(sent.Target));
        Assert.Equal("peer-instance", sent.TargetInstanceId);
        Assert.Equal("web_browser", sent.SenderUid);
        recipients.Verify(clients => clients.Client(peer.ConnectionId), Times.Once);
        recipients.Verify(clients => clients.Client(replacement.ConnectionId), Times.Never);
        var ack = Assert.Single(Events(h, GatewayProtocol.LegacyEventMap["RemoteCommandAck"])).Payload!;
        Assert.Equal("10002", Assert.Single(ack["resetDeliveredUids"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task BrowserResetGrantCannotBeReboundOrDispatchedFromAnotherBrowserConnection()
    {
        var h = new GatewayTestHarness();
        var pc = Connection("pc"); var browser = Connection("browser"); var otherBrowser = Connection("second-browser");
        var created = h.Ops.CreateControlRoom(pc, Password, "10001", ["10001"]);
        Assert.True(created.Success);
        var room = created.RoomCode;
        await Join(h, pc, room, "10001", instance: "instance", machine: "machine");
        await Join(h, browser, room, "web_browser", name: "10001");
        await Join(h, otherBrowser, room, "web_browser", name: "10001");
        var address = new RoomOperations.MemberCardResetAddress(room, "10001", "instance", "machine", pc.ConnectionId);
        var request = await ConfirmResetChoice(h, browser, address, "member", "reset_originalweb");
        var reset = await ApplyResetChoice(h, browser, request);
        Assert.Equal(reset.Generation, (await ApplyResetChoice(h, browser, request)).Generation);
        Assert.Equal("member_reset_id_conflict", GatewayTestHarness.ErrorCode(
            await Call(h, otherBrowser, "control.memberReset.apply", new { request })));

        h.GatewayClientProxy.Invocations.Clear();
        var command = ResetCommand(room, reset, "10001");
        command.TargetInstanceId = "instance";
        await h.Ops.SendRemoteCommandAsync(otherBrowser, command);
        Assert.Empty(Events(h, GatewayProtocol.LegacyEventMap["RemoteCommand"]));
        command.TargetInstanceId = "another-instance";
        await h.Ops.SendRemoteCommandAsync(browser, command);
        Assert.Empty(Events(h, GatewayProtocol.LegacyEventMap["RemoteCommand"]));
        command.TargetInstanceId = "instance";
        await h.Ops.SendRemoteCommandAsync(browser, command);
        Assert.Equal(reset.ResetId, Outgoing(h).CommandId);
    }

    [Fact]
    public async Task DesktopResetStillReachesItsOriginalInstanceAfterReconnection()
    {
        var h = new GatewayTestHarness();
        var pc = Connection("pc"); var monitor = Connection("monitor"); var browser = Connection("browser");
        var created = h.Ops.CreateControlRoom(pc, Password, "10001", ["10001"]);
        Assert.True(created.Success);
        var room = created.RoomCode;
        await Join(h, pc, room, "10001", instance: "instance", machine: "machine");
        await Join(h, monitor, room, "10001", observer: true);
        await Join(h, browser, room, "web_browser", name: "10001");
        var address = new RoomOperations.MemberCardResetAddress(room, "10001", "instance", "machine", pc.ConnectionId);
        var request = await ConfirmResetChoice(h, browser, address, "member", "reset_desktoprequest");
        var reset = await h.Ops.ResetCoordinatedBatchAsync(monitor, request.ResetId, ["10001"]);
        Assert.Equal("member_reset_id_conflict", GatewayTestHarness.ErrorCode(
            await Call(h, browser, "control.memberReset.apply", new { request })));
        await h.Ops.HandleDisconnectAsync(pc, null);
        var reconnected = Connection("reconnected");
        await Join(h, reconnected, room, "10001", instance: "instance", machine: "machine");
        h.GatewayClientProxy.Invocations.Clear();
        var recipients = Mock.Get(h.GatewayHub.Object.Clients);
        recipients.Invocations.Clear();
        await h.Ops.SendRemoteCommandAsync(monitor, ResetCommand(room, reset, "10001"));
        Assert.Equal(reset.ResetId, Outgoing(h).CommandId);
        recipients.Verify(clients => clients.Client(reconnected.ConnectionId), Times.Once);
        recipients.Verify(clients => clients.Client(pc.ConnectionId), Times.Never);
    }
}
