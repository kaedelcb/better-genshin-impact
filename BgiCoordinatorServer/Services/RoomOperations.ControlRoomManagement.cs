using System.Security.Cryptography;
using System.Text;
using BgiCoordinatorServer.Gateway;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private readonly byte[] _roomOwnerChallengeKey = RandomNumberGenerator.GetBytes(32);

    internal object GetRoomOwnerChallenge(GatewayHandlerContext ctx, string action, string uid, string code)
    {
        if (!ValidOwnerOperation(action, uid, code)) return new ControlRoomManagementResult(false, "房主管理请求无效");
        return new { success = true, challenge = OwnerChallenge(ctx, action, uid, code, CurrentChallengeWindow()) };
    }

    internal object ListOwnedControlRooms(GatewayHandlerContext ctx, string uid, string key, string challenge, string signature)
    {
        var ownerKey = VerifyRoomOwner(ctx, "list", uid, "", key, challenge, signature);
        if (ownerKey is null) return new ControlRoomManagementResult(false, "房主管理凭证无效或已过期");
        var rooms = _controlRoomAuth.ReadRegistrations(uid, ownerKey);
        lock (_batchGate)
            return new { success = true, rooms = rooms.Select(room => new { room.RoomCode, Busy = ControlRoomBusy(room.RoomCode) }).ToArray() };
    }

    internal ControlRoomManagementResult DeleteOwnedControlRoom(GatewayHandlerContext ctx, string uid, string code,
        string key, string challenge, string signature)
    {
        var ownerKey = VerifyRoomOwner(ctx, "delete", uid, code, key, challenge, signature);
        if (ownerKey is null) return new(false, "房主管理凭证无效或已过期");
        lock (_batchGate) return _controlRoomAuth.Delete(code, () => ControlRoomBusy(code), uid, ownerKey);
    }

    internal ControlRoomManagementResult DeleteRegisteredControlRoom(string code)
    {
        lock (_batchGate) return _controlRoomAuth.Delete(code, () => ControlRoomBusy(code));
    }

    internal object SearchRegisteredControlRooms(string query, int page)
    {
        const int pageSize = 40;
        var matches = _controlRoomAuth.ReadRegistrations().Where(room => room.RoomCode.Contains(query, StringComparison.OrdinalIgnoreCase)
            || room.CreatorUid == query).ToArray();
        var pages = Math.Max(1, (matches.Length + pageSize - 1) / pageSize);
        page = Math.Clamp(page, 1, pages);
        lock (_batchGate)
        {
            var rooms = matches.Skip((page - 1) * pageSize).Take(pageSize).Select(room => new
            {
                room.RoomCode, room.CreatorUid, room.MemberCount, room.OwnerBound, Busy = ControlRoomBusy(room.RoomCode)
            }).ToArray();
            return new { rooms, page, pages, total = matches.Length };
        }
    }

    internal void SetControlRoomUidBlocked(string uid, bool blocked)
    {
        Action[] aborts;
        lock (_batchGate)
        {
            _controlRoomAuth.SetBlockedUid(uid, blocked);
            if (!blocked) return;
            var sessions = _controlRoomSessions.Where(entry => entry.Value.PlayerUid == uid && entry.Value.Stage != ControlRoomStage.Left).ToArray();
            foreach (var (connectionId, session) in sessions)
            {
                if (session.Stage == ControlRoomStage.Ready) DetachControlRoomMember(session.Group, connectionId);
                session.Stage = ControlRoomStage.Leaving;
            }
            aborts = sessions.Select(entry => entry.Value.AbortConnection).OfType<Action>().ToArray();
        }
        foreach (var abort in aborts) abort();
    }

    private bool ControlRoomBusy(string code)
    {
        var group = "CTRL_" + code;
        return _joiningControlRooms.Any(join => join.Group == group)
            || _controlRoomSessions.Values.Any(session => session.Group == group && session.Stage != ControlRoomStage.Left)
            || (_controlBatches.TryGetValue(group, out var batch) && !batch.IsTerminal)
            || _roomManager.GetControlRoomPlayers(group).Any(player => RoomManager.HasLiveOnlineIntent(player, _roomManager.ControlUtcNow));
    }

    private static bool ValidOwnerOperation(string action, string uid, string code) => ControlRoomAuth.IsMemberUid(uid)
        && (action == "list" && code.Length == 0 || action == "delete" && code.Length == 6 && code.All(char.IsAsciiLetterOrDigit));

    private static long CurrentChallengeWindow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

    private string OwnerChallenge(GatewayHandlerContext ctx, string action, string uid, string code, long window)
        => Convert.ToHexString(HMACSHA256.HashData(_roomOwnerChallengeKey,
            Encoding.UTF8.GetBytes($"{ctx.ConnectionId}\n{window}\n{action}\n{uid}\n{code}")));

    private string? VerifyRoomOwner(GatewayHandlerContext ctx, string action, string uid, string code,
        string publicKey, string challenge, string signature)
    {
        if (!ValidOwnerOperation(action, uid, code) || challenge.Length != 64) return null;
        // Bind a signature to one connection, operation and room. The private key is never sent.
        var window = CurrentChallengeWindow();
        if (challenge != OwnerChallenge(ctx, action, uid, code, window)
            && challenge != OwnerChallenge(ctx, action, uid, code, window - 1)) return null;
        var key = ControlRoomAuth.NormalizePublicKey(publicKey);
        return key is not null && ControlRoomAuth.VerifyOwnerSignature(key, $"{action}\n{uid}\n{code}\n{challenge}", signature)
            ? key : null;
    }
}
