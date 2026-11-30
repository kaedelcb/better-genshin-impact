using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record OwnedAssistantRoomMember(string Uid, string Name);
internal sealed record OwnedAssistantRoom(string RoomCode, bool Busy, IReadOnlyList<OwnedAssistantRoomMember>? Members = null);

internal static class AssistantRoomOwnership
{
    internal static string GetManagementId()
    {
        using var key = OpenKey();
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    internal static async Task<IReadOnlyList<OwnedAssistantRoom>> ListAsync(string server, string uid, bool bypassProxy, CancellationToken ct)
    {
        var result = await RequestAsync(server, uid, "list", "", bypassProxy, ct);
        if (result.Payload?["rooms"] is not JsonArray rooms) throw new IOException("服务器未返回有效房间列表");
        return rooms.Select(room =>
        {
            var code = room?["roomCode"]?.GetValue<string>() ?? "";
            if (code.Length != 6 || !code.All(char.IsAsciiLetterOrDigit) || room?["busy"]?.GetValue<bool>() is not bool busy)
                throw new IOException("服务器返回的房间登记不完整");
            // Keep querying rooms on older servers that don't include member details yet.
            var members = (room?["members"] as JsonArray)?.Select(member => new OwnedAssistantRoomMember(
                member?["uid"]?.GetValue<string>() ?? "", member?["name"]?.GetValue<string>() ?? "")).ToArray();
            return new OwnedAssistantRoom(code, busy, members);
        }).ToArray();
    }

    internal static async Task DeleteAsync(string server, string uid, string code, bool bypassProxy)
    {
        await RequestAsync(server, uid, "delete", code, bypassProxy);
    }

    private static async Task<GatewayEnvelope> RequestAsync(string server, string uid, string action, string code, bool bypassProxy,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var key = OpenKey();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token);
        GatewayEnvelope request;
        try
        {
            request = await gateway.QueryAsync("control.roomOwnerChallenge", new { action, playerUid = uid, roomCode = code }, ct: timeout.Token);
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
                ? await gateway.QueryAsync("control.roomOwnerList", proof, ct: timeout.Token)
                : await gateway.InvokeCommandAsync("control.roomOwnerDelete", proof, ct: timeout.Token);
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
