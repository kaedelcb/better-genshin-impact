using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record OwnedAssistantRoomMember(string Uid, string Name);
internal sealed record OwnedAssistantRoom(string RoomCode, bool Busy, IReadOnlyList<OwnedAssistantRoomMember>? Members = null,
    bool ViaMembership = false, IReadOnlyDictionary<string, string>? GameNicknames = null, string? RoomType = null,
    bool SupportsPurchaseSettings = false, PurchaseRoomSettings? PurchaseSettings = null, PotRoomSettings? PotSettings = null,
    ChuanSanRoomSettings? ChuanSanSettings = null, string? ChuanSanRevision = null);
internal sealed record ManagedAssistantRoomList(IReadOnlyList<OwnedAssistantRoom> Rooms, string Notice = "");
internal sealed record AssistantRoomCredential(string RoomCode, string Password);

internal static partial class AssistantRoomOwnership
{
    internal static string GetManagementId()
    {
        using var key = OpenKey();
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    internal static async Task<ManagedAssistantRoomList> ListAsync(string server, string uid, bool bypassProxy,
        IReadOnlyList<AssistantRoomCredential> credentials, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token);
        var rooms = new Dictionary<string, OwnedAssistantRoom>(StringComparer.Ordinal);
        var unverified = 0;
        var membershipSupported = true;
        foreach (var credential in credentials)
        {
            GatewayEnvelope reply;
            try
            {
                reply = await gateway.QueryAsync("control.roomMemberGet", new { playerUid = uid, roomCode = credential.RoomCode, password = credential.Password }, ct: timeout.Token);
            }
            catch (GatewayErrorException ex) when (ex.Code == "unsupported_operation")
            { membershipSupported = false; break; }
            if (reply.Payload?["success"]?.GetValue<bool>() == false) { unverified++; continue; }
            RequireSuccess(reply);
            var room = ReadRoom(reply.Payload?["room"], viaMembership: true);
            if (room.RoomCode != credential.RoomCode) throw new IOException("服务器返回了不同的房间，请刷新后核对。");
            rooms.Add(room.RoomCode, room);
        }

        string? ownerNotice = null;
        try
        {
            var result = await RequestOwnerAsync(gateway, uid, "list", "", timeout.Token);
            if (result.Payload?["rooms"] is not JsonArray owned) throw new IOException("服务器未返回有效房间列表");
            foreach (var room in owned.Select(node => ReadRoom(node))) rooms.TryAdd(room.RoomCode, room);
        }
        catch (Exception ex) when (rooms.Count > 0 && ex is IOException or CryptographicException or UnauthorizedAccessException)
        { ownerNotice = "本机房主管理凭证未能读取或验证，已显示按成员身份查到的房间。"; }

        var notice = !membershipSupported ? "服务器尚未更新成员查询功能，目前只显示可通过房主管理凭证查询的房间。"
            : unverified > 0 ? $"有 {unverified} 个本机档案未通过登记成员或密码验证，或房间已注销。" : "";
        return new(rooms.Values.OrderBy(room => room.RoomCode, StringComparer.Ordinal).ToArray(),
            string.Join("\n", new[] { notice, ownerNotice }.Where(text => !string.IsNullOrEmpty(text))));
    }

    private static OwnedAssistantRoom ReadRoom(JsonNode? room, bool viaMembership = false)
    {
        var code = room?["roomCode"]?.GetValue<string>() ?? "";
        if (!RoomBookTransfer.IsValidRoomCode(code) || room?["busy"]?.GetValue<bool>() is not bool busy)
            throw new IOException("服务器返回的房间登记不完整");
        var members = (room?["members"] as JsonArray)?.Select(member => new OwnedAssistantRoomMember(
            member?["uid"]?.GetValue<string>() ?? "", member?["name"]?.GetValue<string>() ?? "")).ToArray();
        var nicknames = (room?["gameNicknames"] as JsonObject)?.ToDictionary(pair => pair.Key,
            pair => pair.Value?.GetValue<string>() ?? "", StringComparer.Ordinal);
        var type = room?["roomType"]?.GetValue<string>();
        return new(code, busy, members, viaMembership, nicknames, Mistletoe.Shared.ControlRoomType.IsValid(type) ? type : null);
    }

    internal static async Task<OwnedAssistantRoom> ReadMemberRoomAsync(string server, string uid, string code,
        string password, bool bypassProxy, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        // 调用方已解析统一地址，读取和后续保存必须指向同一台服务器。
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token, useUnifiedRoomServer: false);
        var reply = await gateway.QueryAsync("control.roomMemberGet", new { playerUid = uid, roomCode = code, password }, ct: timeout.Token);
        RequireSuccess(reply);
        var room = ReadRoom(reply.Payload?["room"], viaMembership: true);
        if (room.RoomCode != code) throw new IOException("服务器返回了不同的房间，请刷新后核对。");
        if (room.GameNicknames == null) throw new InvalidOperationException("此服务器尚未支持房间游戏昵称设置。");
        var supported = reply.Payload?["supportsPurchaseSettings"]?.GetValue<bool>() == true;
        var settings = supported ? reply.Payload?["room"]?["purchaseSettings"]?.Deserialize<PurchaseRoomSettings>(GatewayJson.Options) : null;
        var pot = room.RoomType == ControlRoomType.Pot
            ? await ExchangePotSettingsAsync(gateway, new(code, uid, password), timeout.Token) : null;
        ChuanSanRoomSettings? chuanSan = null;
        string? revision = null;
        if (room.RoomType == ControlRoomType.ChuanSan)
        {
            RequireChuanSanCapability(gateway);
            chuanSan = reply.Payload?["room"]?["chuanSanSettings"]?.Deserialize<ChuanSanRoomSettings>(GatewayJson.Options);
            revision = reply.Payload?["room"]?["chuanSanRevision"]?.GetValue<string>();
            if (string.IsNullOrEmpty(revision) || chuanSan == null || chuanSan.Validate(room.Members?.Select(m => m.Uid).ToArray() ?? []) != null)
                throw new IOException("服务器未返回完整的传三设置，请重新读取。");
        }
        return room with { SupportsPurchaseSettings = supported, PurchaseSettings = settings, PotSettings = pot, ChuanSanSettings = chuanSan, ChuanSanRevision = revision };
    }

    private static async Task<PotRoomSettings> ExchangePotSettingsAsync(MhaGatewayClient gateway,
        PotSettingsRequest request, CancellationToken ct)
    {
        if (!gateway.ServerCapabilities.Contains("pot.v1", StringComparer.Ordinal))
            throw new InvalidOperationException("请更新协调服务器后再设置罐子房间。");
        var response = await gateway.InvokeCommandAsync("control.pot.settings", new { request }, ct: ct);
        var result = response.DeserializePayload<PotSettingsReply>();
        return result is { Accepted: true, Settings: { } settings } ? settings
            : throw new InvalidOperationException(result?.Reason ?? "服务器未确认罐子设置，请刷新后核对。");
    }

    internal static async Task SavePotSettingsAsync(string server, string uid, string code, string password,
        bool bypassProxy, PotRoomSettings settings, Action verifyTarget, PotRoomSettings? expectedSettings = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token, useUnifiedRoomServer: false);
        verifyTarget();
        if (expectedSettings != null && !gateway.ServerCapabilities.Contains(RoomExecutionRules.Capability))
            throw new InvalidOperationException("此服务器不支持共享设置版本校验");
        await ExchangePotSettingsAsync(gateway, new(code, uid, password, settings) { ExpectedSettings = expectedSettings }, timeout.Token);
    }

    internal static async Task SaveMemberPurchaseAsync(string server, string uid, string code, string password,
        bool bypassProxy, PurchaseRoomSettings settings, Action verifyTarget, PurchaseRoomSettings? expectedSettings = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token, useUnifiedRoomServer: false);
        verifyTarget();
        try
        {
            if (expectedSettings != null && !gateway.ServerCapabilities.Contains(RoomExecutionRules.Capability))
                throw new InvalidOperationException("此服务器不支持共享设置版本校验");
            var reply = await gateway.InvokeCommandAsync("control.roomMemberPurchase",
                new { playerUid = uid, roomCode = code, password, settings, expectedSettings }, ct: timeout.Token);
            RequireSuccess(reply);
        }
        catch (GatewayErrorException ex) when (ex.Code == "unsupported_operation")
        { throw new InvalidOperationException("请更新协调服务器后再保存团购设置。", ex); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.Http.HttpRequestException)
        { throw new IOException("团购设置保存结果待确认，请重新读取档案。", ex); }
    }

    internal static async Task<HolderLaunchRoomReply> MemberHolderLaunchAsync(string server, string uid, string password,
        bool bypassProxy, HolderLaunchRoomRequest request, Action verifyTarget, CancellationToken ct)
    {
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, ct, useUnifiedRoomServer: false);
        ct.ThrowIfCancellationRequested();
        verifyTarget();
        try
        {
            var reply = await gateway.InvokeCommandAsync("control.roomMemberHolderLaunch", new { playerUid = uid, password, request }, ct: ct);
            return reply.DeserializePayload<HolderLaunchRoomReply>() ?? new(Message: "服务器未确认小号启动设置。", Accepted: false);
        }
        catch (GatewayErrorException ex) when (ex.Code == "unsupported_operation")
        { return new(Message: "请更新协调服务器后再管理小号启动设置。", Accepted: false); }
    }

    internal static async Task SaveGameNicknamesAsync(string server, string uid, string code, string password,
        bool bypassProxy, IReadOnlyDictionary<string, string> edits, Action? verifyBeforeWrite = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token);
        try
        {
            verifyBeforeWrite?.Invoke();
            var reply = await gateway.InvokeCommandAsync("control.roomMemberNicknames",
                new { playerUid = uid, roomCode = code, password, gameNicknames = edits }, ct: timeout.Token);
            RequireSuccess(reply);
        }
        catch (GatewayErrorException ex) when (ex.Code == "unsupported_operation")
        { throw new InvalidOperationException("此服务器尚未支持房间游戏昵称设置。", ex); }
    }

    internal static async Task<ChuanSanPoolReply> ManageChuanSanPoolAsync(string server, bool bypassProxy,
        ChuanSanPoolRequest request, Action verifyTarget, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token, useUnifiedRoomServer: false);
        if (!gateway.ServerCapabilities.Contains(ChuanSanPlan.Capability, StringComparer.Ordinal))
            throw new InvalidOperationException("当前服务器不支持传三账号池");
        verifyTarget();
        var reply = await gateway.InvokeCommandAsync("control.chuansan.pool", new { request }, ct: timeout.Token);
        verifyTarget();
        return reply.DeserializePayload<ChuanSanPoolReply>() ?? throw new IOException("账号池结果未确认，请重新读取");
    }

    internal static void RequireChuanSanCapability(MhaGatewayClient gateway)
    {
        if (!gateway.ServerCapabilities.Contains(ChuanSanRoomSettings.Capability, StringComparer.Ordinal))
            throw new InvalidOperationException("此服务器不支持传三房间设置，未提交修改。");
    }

    internal static async Task SaveRoomTypeAsync(string server, string uid, string code, string password, bool bypassProxy, string roomType,
        ChuanSanRoomSettings? chuanSanSettings = null, Action? verifyTarget = null, string? expectedChuanSanRevision = null,
        string? expectedRoomType = null)
    {
        var checkedWrite = expectedRoomType != null;
        var mayHaveChanged = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await using var gateway = new MhaGatewayClient();
            // The Web caller has already resolved the server used for its read/revision check.
            await gateway.ConnectAsync(server, bypassProxy, timeout.Token, useUnifiedRoomServer: !checkedWrite);
            if (roomType == ControlRoomType.ChuanSan) RequireChuanSanCapability(gateway);
            verifyTarget?.Invoke();
            if (!checkedWrite)
            {
                var legacyReply = await gateway.InvokeCommandAsync("control.roomMemberType",
                    new { playerUid = uid, roomCode = code, password, roomType, chuanSanSettings, expectedChuanSanRevision }, ct: timeout.Token);
                RequireSuccess(legacyReply);
                return;
            }

            // Do not retry via the legacy operation: an old server must reject this checked write.
            mayHaveChanged = true;
            var reply = await gateway.InvokeCommandAsync("control.roomMemberTypeChecked",
                new { playerUid = uid, roomCode = code, password, roomType, chuanSanSettings, expectedChuanSanRevision, expectedRoomType }, ct: timeout.Token);
            if (reply.Payload?["success"] is JsonValue flag && flag.TryGetValue<bool>(out var success) && !success)
                mayHaveChanged = false;
            RequireSuccess(reply);
        }
        catch (GatewayErrorException ex) when (ex.Code == "unsupported_operation")
        {
            throw new InvalidOperationException(checkedWrite ? "此服务器不支持房型版本校验，未修改房型。"
                : "此服务器尚未支持手动房间类型，请先更新服务器。", ex);
        }
        catch (Exception ex) when (mayHaveChanged)
        { throw new IOException("服务器房型写入结果待确认，请重新读取；不会自动重发。", ex); }
    }

    internal static async Task DeleteAsync(string server, string uid, string code, bool bypassProxy, string? memberPassword)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token);
        if (memberPassword is null)
        {
            await RequestOwnerAsync(gateway, uid, "delete", code, timeout.Token);
            return;
        }
        GatewayEnvelope response;
        try
        {
            response = await gateway.InvokeCommandAsync("control.roomMemberDelete", new { playerUid = uid, roomCode = code, password = memberPassword }, ct: timeout.Token);
        }
        catch (Exception ex) when (ex is not GatewayErrorException)
        { throw new IOException("服务器删除结果待确认，请刷新房间列表核对。", ex); }
        RequireSuccess(response);
    }

    private static async Task<GatewayEnvelope> RequestOwnerAsync(MhaGatewayClient gateway, string uid, string action, string code,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var key = OpenKey();
        GatewayEnvelope request;
        try
        {
            request = await gateway.QueryAsync("control.roomOwnerChallenge", new { action, playerUid = uid, roomCode = code }, ct: ct);
        }
        catch (GatewayErrorException ex) when (ex.Code == "unsupported_operation")
        { throw new InvalidOperationException("此服务器尚未更新房主管理功能。", ex); }
        RequireSuccess(request);
        var challenge = request.GetString("challenge");
        if (challenge.Length != 64 || !challenge.All(char.IsAsciiHexDigit)) throw new IOException("房主管理验证响应无效");
        var proof = new
        {
            playerUid = uid, roomCode = code, challenge,
            ownerPublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
            signature = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes($"{action}\n{uid}\n{code}\n{challenge}"), HashAlgorithmName.SHA256))
        };
        GatewayEnvelope response;
        try
        {
            response = action == "list"
                ? await gateway.QueryAsync("control.roomOwnerList", proof, ct: ct)
                : await gateway.InvokeCommandAsync("control.roomOwnerDelete", proof, ct: ct);
        }
        catch (Exception ex) when (action == "delete" && ex is not GatewayErrorException)
        { throw new IOException("服务器删除结果待确认，请刷新房间列表核对。", ex); }
        RequireSuccess(response);
        return response;
    }

    private static void RequireSuccess(GatewayEnvelope response)
    {
        if (response.Payload?["success"]?.GetValue<bool>() == false)
            throw new InvalidOperationException(response.GetString("reason", "服务器拒绝房主管理请求"));
        if (response.Payload?["success"]?.GetValue<bool>() != true)
            throw new IOException("服务器未确认房主管理操作，请刷新核对。");
    }

    // Keep the private key out of portable config, room books, room passwords and gateway messages.
    private static ECDsa OpenKey()
    {
        var path = Path.Combine(AssistantDataDirectory.Root, "assistant-room-owner.key");
        using var writeGate = ConfigFileWriteGate.Acquire(path);
        ConfigTransferTransaction.CheckPath(path);
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            byte[]? encrypted = null;
            try { encrypted = File.ReadAllBytes(path); }
            catch (FileNotFoundException) { }
            if (encrypted is not null)
            {
                var privateKey = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                try
                {
                    key.ImportPkcs8PrivateKey(privateKey, out var read);
                    if (read != privateKey.Length) throw new CryptographicException("本机房主管理凭证无效");
                }
                finally { CryptographicOperations.ZeroMemory(privateKey); }
                return key;
            }

            var bytes = key.ExportPkcs8PrivateKey();
            try
            {
                encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(encrypted);
                        stream.Flush(flushToDisk: true);
                    }
                    File.Move(temporary, path);
                }
                finally { File.Delete(temporary); }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return key;
        }
        catch { key.Dispose(); throw; }
    }
}
