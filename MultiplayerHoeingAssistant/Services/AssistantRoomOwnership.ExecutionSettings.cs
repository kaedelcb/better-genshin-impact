using System.IO;
using System.Security.Cryptography;
using System.Text;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.Services;

internal static partial class AssistantRoomOwnership
{
    internal static async Task<RoomExecutionRules?> ReadExecutionRulesAsync(string server, string uid, string room, string password,
        bool bypassProxy, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token, useUnifiedRoomServer: false);
        if (!gateway.ServerCapabilities.Contains(RoomExecutionRules.Capability, StringComparer.Ordinal)) return null;
        var result = await gateway.QueryAsync(RoomExecutionRules.Read, new { playerUid = uid, roomCode = room, password }, ct: timeout.Token);
        var reply = result.DeserializePayload<RoomExecutionRuleReply>();
        if (reply is not { Success: true, Rules: { } rules } || rules.RoomCode != room || rules.Validate() != null)
            throw new InvalidOperationException(reply?.Reason ?? "未取得有效房间设置");
        return rules;
    }

    internal static async Task<RoomExecutionRuleReply> SaveExecutionRulesAsync(string server, string uid, string room,
        bool bypassProxy, RoomExecutionRuleEdit edit, Action verify)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var gateway = new MhaGatewayClient();
        await gateway.ConnectAsync(server, bypassProxy, timeout.Token, useUnifiedRoomServer: false);
        if (!gateway.ServerCapabilities.Contains(RoomExecutionRules.Capability, StringComparer.Ordinal))
            return new(false, "此服务器尚未支持房间执行设置");
        var action = RoomExecutionRules.OwnerAction;
        var challengeRequest = await gateway.QueryAsync("control.roomOwnerChallenge", new { action, playerUid = uid, roomCode = room }, ct: timeout.Token);
        RequireSuccess(challengeRequest);
        var challenge = challengeRequest.GetString("challenge");
        if (challenge.Length != 64 || !challenge.All(char.IsAsciiHexDigit)) throw new IOException("房主管理验证响应无效");
        verify();
        if (!File.Exists(Path.Combine(AssistantDataDirectory.Root, "assistant-room-owner.key"))) return new(false, "当前执行端没有房主管理凭证");
        using var key = OpenKey();
        var proof = new
        {
            playerUid = uid, roomCode = room, challenge, edit,
            ownerPublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
            signature = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes($"{action}\n{uid}\n{room}\n{challenge}"), HashAlgorithmName.SHA256))
        };
        verify();
        var response = await gateway.InvokeCommandAsync(RoomExecutionRules.Save, proof, ct: timeout.Token);
        verify();
        var reply = response.DeserializePayload<RoomExecutionRuleReply>() ?? throw new IOException("未收到房间设置确认");
        if (reply.Success && (reply.Rules is not { } rules || rules.RoomCode != room || rules.Registration != edit.Registration
            || rules.RoomType != edit.RoomType || rules.LastOperation != edit.OperationId || rules.Validate() != null))
            throw new IOException("房间设置结果待核对");
        return reply;
    }
}
