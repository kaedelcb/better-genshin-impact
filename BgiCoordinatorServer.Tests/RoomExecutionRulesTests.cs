using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class RoomExecutionRulesTests
{
    [Fact]
    public void RulesRequireOwnerAndRevisionAndStayBoundToTheRegistration()
    {
        var root = Directory.CreateTempSubdirectory("room-rules-");
        try
        {
            var auth = new ControlRoomAuth(root.FullName);
            const string uid = "100000001";
            const string guest = "100000002";
            const string password = "fixture";
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var owner = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            var created = auth.Create(password, uid, [uid, guest], owner, roomType: "hoeing");
            Assert.True(created.Success);
            var code = created.RoomCode!;
            Assert.False(auth.ReadExecutionSettings(code, guest, "wrong").Success);
            var initial = auth.ReadExecutionSettings(code, guest, password).Rules!;
            Assert.Empty(initial.Values);
            Assert.Null(auth.FreezeExecutionRules(code, "hoeing"));
            var edit = new RoomExecutionRuleEdit(initial.Registration, initial.Revision, "hoeing",
                new() { ["fightTimeoutSeconds"] = "30", ["recoverTiming"] = "不回复" }, Guid.NewGuid().ToString("N"));
            Assert.False(auth.SaveExecutionSettings(code, guest, owner, edit).Success);
            Assert.False(auth.SaveExecutionSettings(code, uid, "invalid", edit).Success);
            Assert.False(auth.SaveExecutionSettings(code, uid, owner, edit with { Changes = new() { ["fightTimeoutSeconds"] = "0" } }).Success);
            var result = auth.SaveExecutionSettings(code, uid, owner, edit);
            Assert.True(result.Success);
            Assert.False(auth.SaveExecutionSettings(code, uid, owner, edit).Success);
            var template = edit with { Revision = result.Rules!.Revision, OperationId = Guid.NewGuid().ToString("N"),
                TemplateRole = "成员", Changes = new() { ["pickupDelay"] = "70" } };
            Assert.False(auth.SaveExecutionSettings(code, uid, owner, template with { Changes = new() { ["playerUid"] = guest } }).Success);
            Assert.True(auth.SaveExecutionSettings(code, uid, owner, template).Success);
            var frozen = auth.FreezeExecutionRules(code, "hoeing")!;
            Assert.Null(frozen.Templates);
            Assert.False(frozen.Values.ContainsKey("pickupDelay"));
            var restored = new ControlRoomAuth(root.FullName);
            Assert.Equal(frozen.Revision, restored.ReadExecutionSettings(code, guest, password).Rules!.Revision);
            var clear = edit with { Revision = frozen.Revision, Changes = new() { ["fightTimeoutSeconds"] = null }, OperationId = Guid.NewGuid().ToString("N") };
            Assert.True(restored.SaveExecutionSettings(code, uid, owner, clear).Success);
            Assert.Equal("30", frozen.Values["fightTimeoutSeconds"]);
            Assert.False(restored.FreezeExecutionRules(code, "hoeing")!.Values.ContainsKey("fightTimeoutSeconds"));
            Assert.True(restored.Delete(code, () => false, uid, owner).Success);
            Assert.True(restored.Create(password, uid, [uid, guest], owner, roomType: "hoeing").Success);
            Assert.Empty(restored.ReadExecutionSettings(code, uid, password).Rules!.Values);
            Assert.False(restored.SaveExecutionSettings(code, uid, owner, edit).Success);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ExistingRoomMemberCanEditWithoutOwnerCredentialsAndOnlyTheTargetCanReply()
    {
        var auth = new ControlRoomAuth();
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        const string a = "100000001", b = "100000002", c = "100000003";
        var code = auth.Create("fixture", a, [a, b, c], roomType: "hoeing").RoomCode!;
        async Task<BgiCoordinatorServer.Gateway.GatewayHandlerContext> Join(string uid)
        {
            var ctx = BgiCoordinatorServer.Gateway.GatewayHandlerContext.V3(Guid.NewGuid().ToString("N"));
            Assert.True((await h.Ops.JoinControlRoomAsync(ctx, code, "fixture", uid, uid, clientInstanceId: "app-" + uid, machineId: "machine-" + uid)).Success);
            return ctx;
        }
        var sender = await Join(b);
        var target = await Join(c);
        var registration = auth.ReadExecutionSettings(code, b, "fixture").Rules!.Registration;
        var request = new RoomMemberSettingsRequest(Guid.NewGuid().ToString("N"), code, c, "app-" + c, "machine-" + c, registration, "read", "{}");
        Assert.False((await h.Ops.RequestMemberSettingsAsync(BgiCoordinatorServer.Gateway.GatewayHandlerContext.V3("outsider"), request)).Success);
        Assert.False((await h.Ops.RequestMemberSettingsAsync(sender, request with { Instance = "old" })).Success);
        Assert.False((await h.Ops.RequestMemberSettingsAsync(sender, request with { Registration = "old" })).Success);
        Assert.True((await h.Ops.RequestMemberSettingsAsync(sender, request)).Success);
        Assert.False((await h.Ops.RequestMemberSettingsAsync(sender, request)).Success);
        var reply = new RoomMemberSettingsReply(request.Id, code, c, request.Instance, request.Machine, "ok", "{}");
        Assert.False((await h.Ops.ReplyMemberSettingsAsync(sender, reply)).Success);
        Assert.True((await h.Ops.ReplyMemberSettingsAsync(target, reply)).Success);
        Assert.False((await h.Ops.ReplyMemberSettingsAsync(target, reply)).Success);
        auth.SetBlockedUid(b, true);
        Assert.False((await h.Ops.RequestMemberSettingsAsync(sender, request with { Id = Guid.NewGuid().ToString("N") })).Success);
    }

    [Fact]
    public void SharedRoomChangesRejectStaleEditorsAndAcceptEarlierClients()
    {
        var auth = new ControlRoomAuth();
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        const string uid = "100000001", password = "fixture";
        string[] roster = [uid, "100000002", "100000003", "100000004"];
        var code = auth.Create(password, uid, roster, roomType: ControlRoomType.Purchase).RoomCode!;
        var initial = new PurchaseRoomSettings(roster[1..].ToList());
        Assert.True(h.Ops.SaveMemberPurchaseSettings(code, uid, password, initial).Success);
        var updated = initial with { MainOnlineWaitSeconds = 23, ShortRouteMode = true };
        Assert.True(h.Ops.SaveMemberPurchaseSettings(code, roster[1], password, updated, initial with { ShortRouteMode = false }).Success);
        Assert.False(h.Ops.SaveMemberPurchaseSettings(code, uid, password, initial, initial).Success);
        Assert.Equal(updated, auth.GetPurchaseRoom(code).Settings);
        // 旧载荷缺少短线字段，改等待时间时不能清掉新版已保存的短线选择。
        var legacy = initial with { MainOnlineWaitSeconds = 45, ShortRouteMode = null };
        Assert.True(h.Ops.SaveMemberPurchaseSettings(code, roster[1], password, legacy).Success);
        Assert.Equal(legacy with { ShortRouteMode = true }, auth.GetPurchaseRoom(code).Settings);
        var potCode = auth.Create(password, uid, roster[..3], roomType: ControlRoomType.Pot).RoomCode!;
        var pot = new PotRoomSettings([roster[1]], Limit: 3);
        var request = new PotSettingsRequest(potCode, uid, password, pot);
        Assert.True(h.Ops.ManagePotSettings(request).Accepted);
        var changed = request with { Settings = pot with { Limit = 2 }, ExpectedSettings = pot };
        Assert.True(h.Ops.ManagePotSettings(changed).Accepted);
        Assert.False(h.Ops.ManagePotSettings(changed with { Settings = pot }).Accepted);
        Assert.Equal(2, h.Ops.ManagePotSettings(request with { Settings = null }).Settings!.Limit);
    }

    [Theory]
    [InlineData("chuansan", "multiWorldEnabled", "关闭")]
    [InlineData("chuansan", "enablePickupStop", "开启")]
    [InlineData("chuansan", "selectedBuiltinRoute", "其他")]
    [InlineData("chuansan", "roomWhitelist", "其他")]
    [InlineData("chuansan", "expCapDetectAllExp", "关闭")]
    [InlineData("chuansan", "partyTimeoutAction", "现有人数开始")]
    [InlineData("pot", "multiWorldEnabled", "开启")]
    [InlineData("pot", "enablePickupStop", "关闭")]
    [InlineData("pot", "startRouteIndex", "1")]
    [InlineData("hoeing", "fastSyncPathingDistance", "31")]
    [InlineData("hoeing", "recoverTiming", "未知")]
    [InlineData("purchase", "fightTimeoutSeconds", "30")]
    public void UnsupportedOrInvalidSharedValuesNeverBecomeRules(string type, string key, string value)
        => Assert.NotNull(new RoomExecutionRules("ABCDEF", type, "id", "version", new() { [key] = value }).Validate());
}
