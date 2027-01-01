using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using BgiCoordinatorServer.Gateway;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private readonly byte[] _roomOwnerChallengeKey = RandomNumberGenerator.GetBytes(32);
    private readonly object _worldAdmissionGate = new();
    private readonly Dictionary<string, Action> _worldConnections = new(StringComparer.Ordinal);

    private string? WorldRoomAdmissionError(string uid) => !ControlRoomAuth.IsMemberUid(uid)
        ? "建立或加入世界房间需要有效的玩家 UID。"
        : _controlRoomAuth.IsBlocked(uid) ? ControlRoomAuth.BlockedUidReason : null;

    // Call under the admission gate, after allocating a world room or admitting a member.
    private void TrackWorldConnection(GatewayHandlerContext ctx)
    {
        if (ctx.AbortConnection is { } abort) _worldConnections[ctx.ConnectionId] = abort;
    }

    private bool HasWorldMemberUid(string connectionId, string uid)
    {
        var room = _roomManager.GetRoomByConnectionId(connectionId).Room;
        if (room is null) return false;
        lock (room) return room.Players.Any(player => player.ConnectionId == connectionId && player.PlayerUid == uid);
    }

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
        return new { success = true, rooms = DescribeRegisteredRooms(rooms) };
    }

    internal ControlRoomManagementResult DeleteOwnedControlRoom(GatewayHandlerContext ctx, string uid, string code,
        string key, string challenge, string signature)
    {
        lock (_batchGate)
        {
            var ownerKey = VerifyRoomOwner(ctx, "delete", uid, code, key, challenge, signature);
            return ownerKey is null ? new(false, "房主管理凭证无效或已过期")
                : _controlRoomAuth.Delete(code, () => ControlRoomBusy(code), uid, ownerKey);
        }
    }

    internal object GetMemberControlRoom(string code, string uid, string password)
    {
        var room = _controlRoomAuth.ReadMemberRegistration(code, uid, password);
        if (room is null) return new ControlRoomManagementResult(false, "未确认登记成员身份，请核对房号和入房密码");
        // 显式返回 false，便于助手区分关闭状态和未支持此设置的旧服务器。
        var settings = room.MemberPurchaseSettings;
        var view = DescribeRegisteredRooms([room]).Single() with
        {
            ChuanSanSettings = room.ChuanSanSettings, ChuanSanRevision = room.ChuanSanRevision,
            PurchaseSettings = settings is null ? null : settings with { ShortRouteMode = settings.ShortRouteMode ?? false }
        };
        return new { success = true, room = view, supportsPurchaseSettings = true };
    }

    internal ControlRoomManagementResult SaveMemberPurchaseSettings(string code, string uid, string password, PurchaseRoomSettings? settings,
        PurchaseRoomSettings? expectedSettings = null)
    {
        if (settings?.HolderUids is not { Count: >= 3 } || settings.MainOnlineWaitSeconds < 0 || settings.FinalOnlineWaitSeconds < 0
            || settings.HolderPreparationWaitSeconds < 0 || settings.GatheringRecoveryWaitSeconds < 0)
            return new(false, "请核对至少三个不同的占位小号和四项等待秒数");
        var member = _controlRoomAuth.ReadMemberRegistration(code, uid, password);
        lock (_batchGate)
        {
            if (!_controlRoomAuth.IsCurrentMember(member, uid)) return new(false, "未确认登记成员身份，请核对房号和入房密码");
            var reg = _controlRoomAuth.GetPurchaseRoom(code);
            if (reg.Settings is null) return new(false, "该房间当前不是团购房间，请重新读取档案");
            if (expectedSettings != null && (expectedSettings.HolderUids == null || !reg.Settings.HolderUids.SequenceEqual(expectedSettings.HolderUids)
                || (reg.Settings with { ShortRouteMode = reg.Settings.ShortRouteMode ?? false }) != (expectedSettings with { HolderUids = reg.Settings.HolderUids })))
                return new(false, "团购设置已变化，请重新读取");
            if (!TryPurchaseRoles(reg.Uids, settings, out _, out _)) return new(false, "请从登记成员中选择至少三个不同的占位小号，并保留至少一个主号");
            var saved = _controlRoomAuth.UpdatePurchaseRoom(code, true, settings);
            if (saved is null) return new(false, "未保存团购设置，请重新读取档案");
            var group = "CTRL_" + code;
            ApplyMonitorPurchaseSettings(group, reg.Uids, reg.Settings, saved, _roomManager.GetControlRoomPlayers(group), edited: true);
            return new(true);
        }
    }

    internal ControlRoomManagementResult SaveMemberGameNicknames(string code, string uid, string password,
        Dictionary<string, string>? edits)
    {
        if (edits == null) return new(false, "未填写游戏昵称名单");
        lock (_batchGate)
        {
            if (_controlRoomAuth.ReadMemberRegistration(code, uid, password) is null)
                return new(false, "未确认登记成员身份，请核对房号和入房密码");
            return _controlRoomAuth.SaveGameNicknames(code, uid, edits);
        }
    }

    internal ControlRoomManagementResult SaveMemberRoomType(string code, string uid, string password, string roomType,
        ChuanSanRoomSettings? chuanSanSettings = null, string? expectedChuanSanRevision = null, string? expectedRoomType = null)
    {
        lock (_batchGate)
        {
            if (_controlRoomAuth.ReadMemberRegistration(code, uid, password) is null)
                return new(false, "未确认登记成员身份，请核对房号和入房密码");
            return ChangeRegisteredRoomType(code, roomType, uid, chuanSanSettings, expectedChuanSanRevision, expectedRoomType);
        }
    }

    internal ControlRoomManagementResult ChangeRegisteredRoomType(string code, string roomType, string? memberUid = null,
        ChuanSanRoomSettings? chuanSanSettings = null, string? expectedChuanSanRevision = null, string? expectedRoomType = null)
    {
        lock (_batchGate)
        {
            var group = "CTRL_" + code;
            var previous = _controlRoomAuth.GetPurchaseRoom(code);
            var result = _controlRoomAuth.SetRoomType(code, roomType, () =>
                (_controlBatches.TryGetValue(group, out var batch) && !batch.IsTerminal)
                || PotRoomBusy(group) || PurchaseRoomBusy(group) || ChuanSanBusy(group)
                || _roomManager.GetControlRoomPlayers(group).Any(player => player.Online && player.AutoHoeingRunning
                    || RoomManager.HasLiveOnlineIntent(player, _roomManager.ControlUtcNow)),
                memberUid, chuanSanSettings, expectedChuanSanRevision, expectedRoomType);
            if (result.Success && previous.RoomType != roomType && previous.Settings == null
                && _controlRoomAuth.GetPurchaseRoom(code).Settings is { } settings)
                CurrentPurchaseRuntime(group, previous.Uids, settings, purposeChanged: true);
            return result;
        }
    }

    internal ControlRoomManagementResult DeleteMemberControlRoom(string code, string uid, string password)
    {
        lock (_batchGate)
        {
            if (_controlRoomAuth.ReadMemberRegistration(code, uid, password) is null)
                return new(false, "未确认登记成员身份或房间已注销，请刷新后核对");
            return _controlRoomAuth.Delete(code, () => ControlRoomBusy(code), verifiedMemberUid: uid);
        }
    }

    internal ControlRoomManagementResult DeleteRegisteredControlRoom(string code)
    {
        lock (_batchGate) return _controlRoomAuth.Delete(code, () => ControlRoomBusy(code));
    }

    internal sealed record RoomRegistrationView(string RoomCode, string? CreatorUid, string? CreatorName, bool OwnerBound,
        bool Busy, RoomHoeingMember[] Members, string? Note = null)
    {
        public int MemberCount => Members.Length;
        public bool LogBackupEnabled { get; init; }
        public IReadOnlyDictionary<string, string>? GameNicknames { get; init; }
        public string RoomType { get; init; } = ControlRoomType.Auto;
        // 成员查询只额外返回本房的共享设置，运行状态和用途说明仅用于后台列表。
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Purpose { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PurchaseRoomSettings? PurchaseSettings { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ChuanSanRoomSettings? ChuanSanSettings { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ChuanSanRevision { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PurchaseRoomView? Purchase { get; init; }
    }

    internal sealed record RoomRegistrationPage(RoomRegistrationView[] Rooms, int Page, int Pages, int Total, int AllCount);

    internal RoomRegistrationPage SearchRegisteredControlRooms(string query, int page, int pageSize,
        string? status, string? owner, string? sort, IReadOnlyDictionary<string, string>? notes = null, string? purpose = null)
    {
        var registrations = _controlRoomAuth.ReadRegistrations();
        var purchases = GetPurchaseRoomViews();
        var views = DescribeRegisteredRooms(registrations).Select(room =>
        {
            var settings = _controlRoomAuth.GetPurchaseRoom(room.RoomCode).Settings;
            var purchase = purchases.GetValueOrDefault(room.RoomCode);
            return room with { Note = notes?.GetValueOrDefault(room.RoomCode),
                LogBackupEnabled = _controlRoomAuth.LogBackupAllowed(room.RoomCode),
                Purpose = room.RoomType is ControlRoomType.Pot or ControlRoomType.ChuanSan ? room.RoomType : settings is not null || purchase is { Ended: false } && !string.IsNullOrEmpty(purchase.BatchId)
                    ? "purchase" : "hoeing", PurchaseSettings = settings, Purchase = purchase };
        });
        var matches = views.Where(room => (status is null || room.Busy == (status == "busy"))
            && (purpose is null || room.Purpose == purpose)
            && (owner switch { "bound" => room.OwnerBound, "unbound" => room.CreatorUid is not null && !room.OwnerBound,
                "unknown" => room.CreatorUid is null, _ => true })
            && (query.Length == 0 || Matches(room.RoomCode, query) || Matches(room.CreatorUid, query)
                || Matches(room.CreatorName, query) || Matches(room.Note, query)
                || room.Members.Any(member => Matches(member.Uid, query) || Matches(member.Name, query))));
        var sorted = (sort switch
        {
            "idle" => matches.OrderBy(room => room.Busy).ThenBy(room => room.RoomCode, StringComparer.Ordinal),
            "busy" => matches.OrderByDescending(room => room.Busy).ThenBy(room => room.RoomCode, StringComparer.Ordinal),
            "members" => matches.OrderByDescending(room => room.MemberCount).ThenBy(room => room.RoomCode, StringComparer.Ordinal),
            _ => matches.OrderBy(room => room.RoomCode, StringComparer.Ordinal)
        }).ToArray();
        var pages = Math.Max(1, (sorted.Length + pageSize - 1) / pageSize);
        page = Math.Clamp(page, 1, pages);
        return new(sorted.Skip((page - 1) * pageSize).Take(pageSize).ToArray(), page, pages, sorted.Length, registrations.Length);
    }

    private static bool Matches(string? value, string query) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

    private RoomRegistrationView[] DescribeRegisteredRooms(RegisteredControlRoom[] registrations)
    {
        // Read locks for registration, live state and history never overlap; history is display-only.
        return registrations.Select(room =>
        {
            bool busy;
            lock (_batchGate) busy = ControlRoomBusy(room.RoomCode);
            var recent = _roomManager.GetControlRoomPlayers("CTRL_" + room.RoomCode);
            var names = room.Members.Any(member => member.Name.Length == 0) ? _hoeingHistory?.ReadLatestMemberNames(room.RoomCode) : null;
            var members = room.Members.Select(member =>
            {
                var live = recent.FirstOrDefault(player => player.PlayerUid == member.Uid && player.Online)?.PlayerName?.Trim();
                return member with { Name = live != member.Uid && ControlRoomAuth.IsRecordedMemberName(live) ? live! :
                    member.Name.Length > 0 ? member.Name : names?.GetValueOrDefault(member.Uid) ?? "" };
            }).ToArray();
            return new RoomRegistrationView(room.RoomCode, room.CreatorUid, members.FirstOrDefault(member => member.Uid == room.CreatorUid)?.Name,
                room.OwnerBound, busy, members) { GameNicknames = room.GameNicknames, RoomType = room.RoomType };
        }).ToArray();
    }

    internal void SetControlRoomUidBlocked(string uid, bool blocked)
    {
        Action[] worldAborts;
        lock (_worldAdmissionGate)
        {
            _controlRoomAuth.SetBlockedUid(uid, blocked);
            if (!blocked) return;
            worldAborts = _worldConnections.Where(entry => HasWorldMemberUid(entry.Key, uid)).Select(entry => entry.Value).ToArray();
        }
        Action[] aborts;
        lock (_batchGate)
        {
            var sessions = _controlRoomSessions.Where(entry => entry.Value.PlayerUid == uid && entry.Value.Stage != ControlRoomStage.Left).ToArray();
            foreach (var (connectionId, session) in sessions)
            {
                if (session.Stage == ControlRoomStage.Ready) DetachControlRoomMember(session.Group, connectionId);
                session.Stage = ControlRoomStage.Leaving;
            }
            aborts = sessions.Select(entry => entry.Value.AbortConnection).OfType<Action>().ToArray();
        }
        foreach (var abort in aborts.Concat(worldAborts)) abort();
    }

    private bool ControlRoomBusy(string code)
    {
        var group = "CTRL_" + code;
        return _joiningControlRooms.Any(join => join.Group == group)
            || _controlRoomSessions.Values.Any(session => session.Group == group && session.Stage != ControlRoomStage.Left)
            || (_controlBatches.TryGetValue(group, out var batch) && !batch.IsTerminal)
            || _roomManager.GetControlRoomPlayers(group).Any(player => RoomManager.HasLiveOnlineIntent(player, _roomManager.ControlUtcNow))
            || PotRoomBusy(group) || PurchaseRoomBusy(group) || ChuanSanBusy(group);
    }

    private static bool ValidOwnerOperation(string action, string uid, string code) => ControlRoomAuth.IsMemberUid(uid)
        && (action == "list" && code.Length == 0 || action is "delete" or RoomExecutionRules.OwnerAction && code.Length == 6 && code.All(char.IsAsciiLetterOrDigit));

    private static long CurrentChallengeWindow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

    private string OwnerChallenge(GatewayHandlerContext ctx, string action, string uid, string code, long window)
        => Convert.ToHexString(HMACSHA256.HashData(_roomOwnerChallengeKey,
            Encoding.UTF8.GetBytes($"{ctx.ConnectionId}\n{window}\n{action}\n{uid}\n{code}\n{(action == "list" ? "" : _controlRoomAuth.GetRegistrationVersion(code))}")));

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
