using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

/// <summary>只保存控制房间登记，不保存连接或批次。未提供目录时供独立测试使用内存登记。</summary>
public sealed partial class ControlRoomAuth
{
    public const int DefaultMaxRoomsPerUid = 30;
    private const int PasswordIterations = 100_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string? _path;
    private readonly int _maxRoomsPerUid;
    private readonly object _gate = new();
    private Dictionary<string, Registration>? _rooms;

    public ControlRoomAuth(string? root = null, int maxRoomsPerUid = DefaultMaxRoomsPerUid)
    {
        _path = root is null ? null : Path.Combine(Path.GetFullPath(root), "registry.json");
        _maxRoomsPerUid = maxRoomsPerUid > 0 ? maxRoomsPerUid : throw new ArgumentOutOfRangeException(nameof(maxRoomsPerUid));
    }

    private sealed record Registration(string? CreatorUid, string[] AllowedUids, string Salt, string PasswordHash,
        string? OwnerPublicKey = null, bool Deleted = false, Dictionary<string, string>? MemberNames = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Mistletoe.Shared.PurchaseRoomSettings? PurchaseSettings = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        bool? PurchaseEnabled = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, string>? GameNicknames = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? RoomType = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? DeletedRosterHash = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool Rebuilt = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool LogBackupEnabled = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        PendingPurchaseStop[]? PendingPurchaseStops = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ChuanSanRoomSettings? ChuanSanSettings = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? ChuanSanRevision = null);

    private static string RosterHash(IEnumerable<string> roster)
    {
        var ordered = roster.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // Match the assistant's UID algorithm. A legacy gateway identifier containing a comma needs an unambiguous encoding.
        var input = ordered.Any(uid => uid.Contains(',')) ? "\n" + JsonSerializer.Serialize(ordered) : string.Join(",", ordered);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    internal ControlRoomCreateResult Create(string password, string playerUid, IReadOnlyList<string> allowedUids,
        string ownerPublicKey = "", Dictionary<string, string>? gameNicknames = null, string? roomType = null,
        ChuanSanRoomSettings? chuanSanSettings = null)
    {
        if (!IsMemberUid(playerUid) || !IsPassword(password) || !IsRoster(allowedUids, playerUid) || allowedUids.Count == 0)
            return new(false, Reason: "房间密码或成员 UID 无效");
        if (roomType != null && !ControlRoomType.IsValid(roomType)) return new(false, Reason: "房间类型无效");
        if (ChuanSanSettingsError(roomType, chuanSanSettings, allowedUids) is { } error) return new(false, Reason: error);
        if (gameNicknames != null && !ValidNicknameEdits(allowedUids, gameNicknames))
            return new(false, Reason: "游戏昵称或对应成员 UID 无效");
        var ownerKey = ownerPublicKey.Length == 0 ? null : NormalizePublicKey(ownerPublicKey);
        if (ownerPublicKey.Length > 0 && ownerKey is null) return new(false, Reason: "房主管理编号无效");
        var rosterHash = RosterHash(allowedUids);
        var roomCode = rosterHash[..6];
        lock (_gate)
        {
            if (LoadBlockedUids().Contains(playerUid)) return new(false, Reason: BlockedUidReason);
            var rooms = Load();
            var roster = allowedUids.ToHashSet(StringComparer.Ordinal);
            if (rooms.TryGetValue(roomCode, out var prior))
            {
                if (!prior.Deleted)
                {
                    if (prior.AllowedUids.Length != 0 && !roster.SetEquals(prior.AllowedUids))
                        return new(false, Reason: "算出的房间号已被另一份成员名单使用，未改动原房间");
                    return ExistingReceipt(roomCode, prior);
                }
                if (prior.DeletedRosterHash is { } deletedHash && deletedHash != rosterHash)
                    return new(false, Reason: "算出的房间号属于另一份成员名单，未改动原登记");
            }
            else
            {
                // Reuse a unique registration from before fixed numbering instead of stranding its users.
                var oldRooms = rooms.Where(pair => !pair.Value.Deleted && roster.SetEquals(pair.Value.AllowedUids)).Take(2).ToArray();
                if (oldRooms.Length == 1) return ExistingReceipt(oldRooms[0].Key, oldRooms[0].Value);
                if (oldRooms.Length > 1)
                    return new(false, Reason: "旧版本用这份成员名单建过多个房间。请填写队友正在用的房号，点「保存已有房间」。");
            }
            if (prior is null && rooms.Values.Count(room => !room.Deleted && room.CreatorUid == playerUid) >= _maxRoomsPerUid)
                return new(false, Reason: $"该 UID 已达到创建房间上限（{_maxRoomsPerUid}）");
            var registration = NewRegistration(playerUid, allowedUids, password) with
            {
                OwnerPublicKey = ownerKey,
                RoomType = roomType,
                ChuanSanSettings = chuanSanSettings,
                ChuanSanRevision = chuanSanSettings == null ? null : Guid.NewGuid().ToString("N"),
                GameNicknames = gameNicknames?.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                    .ToDictionary(pair => pair.Key, pair => pair.Value.Trim(), StringComparer.Ordinal),
                Rebuilt = prior is not null
            };
            SaveRegistration(rooms, roomCode, registration);
            return Receipt(roomCode, registration) with { Rebuilt = registration.Rebuilt, Created = true };
        }

        ControlRoomCreateResult ExistingReceipt(string code, Registration registration) => PasswordMatches(registration, password)
            ? Receipt(code, registration) : new(false, Reason: "请输入队友正在使用的房间密码，原房间设置未改动");

        ControlRoomCreateResult Receipt(string code, Registration registration) => new(true, code,
            NicknamesSaved: gameNicknames?.All(pair => (registration.GameNicknames?.GetValueOrDefault(pair.Key) ?? "") == pair.Value.Trim()),
            RoomType: registration.RoomType ?? ControlRoomType.Auto);
    }

    // 只给已核准的房间访问回执附带不可逆的实例标签。重建即换签，不暴露口令或登记原件。
    internal ControlRoomAuthResult AuthenticateRoomAccess(string code, string password, string uid, out string? instance)
    {
        instance = null;
        lock (_gate)
        {
            var result = Authenticate(code, password, uid, []);
            if (result == ControlRoomAuthResult.Joined && Load().GetValueOrDefault(code) is { Deleted: false } room)
                instance = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("room-instance:v1:" + code + ":" + room.Salt)));
            return result;
        }
    }

    internal ControlRoomAuthResult Authenticate(string roomCode, string password, string playerUid,
        IReadOnlyList<string> allowedUids, bool allowLegacyCreate = false, bool allowLegacyMigration = false)
    {
        if (!IsRoomCode(roomCode) || !IsUid(playerUid) || !IsPassword(password) || !IsRoster(allowedUids, playerUid))
            return ControlRoomAuthResult.Rejected;

        Registration? registration;
        lock (_gate)
        {
            if (LoadBlockedUids().Contains(playerUid)) return ControlRoomAuthResult.UidBlocked;
            var rooms = Load();
            if (!rooms.TryGetValue(roomCode, out registration))
            {
                var confirmedLegacyCode = roomCode.Length == 6 && roomCode.All(char.IsAsciiHexDigit)
                    && allowedUids.Count > 0
                    && RoomLogContext.ComputeControlCode(allowedUids.OrderBy(uid => uid).ToArray()) == roomCode;
                if (!IsMemberUid(playerUid) || (!allowLegacyCreate && !(allowLegacyMigration && confirmedLegacyCode)))
                    return ControlRoomAuthResult.RoomNotFound;
                SaveRegistration(rooms, roomCode, NewRegistration(null, confirmedLegacyCode ? allowedUids : [], password));
                return ControlRoomAuthResult.Joined;
            }
            if (registration.Deleted) return ControlRoomAuthResult.RoomNotFound;
        }

        // 网页控制端继续用密码 + 原房间昵称校验，日志协助旁观端凭房号和密码只读查看，都不是可执行成员；其他连接不能绕过登记的名单。
        if (IsMemberUid(playerUid) && registration.AllowedUids.Length > 0
            && !registration.AllowedUids.Contains(playerUid, StringComparer.Ordinal)) return ControlRoomAuthResult.Rejected;
        return PasswordMatches(registration, password) ? ControlRoomAuthResult.Joined : ControlRoomAuthResult.Rejected;
    }

    private Dictionary<string, Registration> Load()
    {
        if (_rooms is not null) return _rooms;
        if (_path is null) return _rooms = new(StringComparer.Ordinal);
        try
        {
            using var stream = File.OpenRead(_path);
            var rooms = JsonSerializer.Deserialize<Dictionary<string, Registration>>(stream, JsonOptions);
            if (rooms is null || rooms.Any(pair => !IsRoomCode(pair.Key) || !IsValidRegistration(pair.Value)))
                throw new JsonException("控制房间登记文件格式无效");
            return _rooms = rooms;
        }
        catch (FileNotFoundException) { return _rooms = new(StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { return _rooms = new(StringComparer.Ordinal); }
    }

    private void SaveRegistration(Dictionary<string, Registration> rooms, string roomCode, Registration registration)
    {
        if (_path is not null)
            SaveFile(_path, new Dictionary<string, Registration>(rooms, StringComparer.Ordinal) { [roomCode] = registration });
        rooms[roomCode] = registration;
    }

    private static void SaveFile<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static Registration NewRegistration(string? creator, IReadOnlyList<string> roster, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return new(creator, roster.Distinct(StringComparer.Ordinal).ToArray(), Convert.ToHexString(salt),
            Convert.ToHexString(DerivePassword(password, salt)));
    }

    private static bool PasswordMatches(Registration room, string password) => CryptographicOperations.FixedTimeEquals(
        DerivePassword(password, Convert.FromHexString(room.Salt)), Convert.FromHexString(room.PasswordHash));

    private static byte[] DerivePassword(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, 32);

    internal static bool IsRoomCode(string value) => value.Length is > 0 and <= 128
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static bool IsUid(string? value) => value is { Length: > 0 and <= 128 }
        && value == value.Trim() && !value.Any(char.IsControl);
    internal static bool IsWebUid(string? value) =>
        IsUid(value) && value!.StartsWith("web_", StringComparison.Ordinal);
    internal static bool IsLogViewerUid(string? value) =>
        IsUid(value) && value!.StartsWith("log_viewer_", StringComparison.Ordinal);
    internal static bool IsMemberUid(string? value) =>
        IsUid(value) && !IsWebUid(value) && !IsLogViewerUid(value);
    private static bool IsPassword(string value) => value.Length is > 0 and <= 128;
    private static bool IsRoster(IReadOnlyList<string> roster, string playerUid) => roster.Count <= 64 &&
        roster.All(IsUid) && (roster.Count == 0 || roster.Contains(playerUid, StringComparer.Ordinal));
    private static string? ChuanSanSettingsError(string? type, ChuanSanRoomSettings? settings, IReadOnlyCollection<string> members)
        => type == ControlRoomType.ChuanSan
            ? settings == null ? "请一并提交传三设置。" : settings.Validate(members)
            : settings == null ? null : "传三设置只能用于传三房间。";

    private static bool IsValidRegistration(Registration? room) => room is not null
        && (room.CreatorUid is null || IsMemberUid(room.CreatorUid))
        && (room.OwnerPublicKey is null || room.CreatorUid is not null && room.OwnerPublicKey.Length == PublicKeyLength)
        && room.AllowedUids is { Length: <= 64 } && room.AllowedUids.All(IsUid)
        && (room.MemberNames is null || room.MemberNames.Count <= room.AllowedUids.Length
            && room.MemberNames.All(pair => room.AllowedUids.Contains(pair.Key, StringComparer.Ordinal) && IsRecordedMemberName(pair.Value)))
        && (room.RoomType == null || Mistletoe.Shared.ControlRoomType.IsValid(room.RoomType))
        && (room.Deleted || ChuanSanSettingsError(room.RoomType, room.ChuanSanSettings, room.AllowedUids) == null)
        && (room.GameNicknames is null || room.GameNicknames.Count <= room.AllowedUids.Length
            && room.GameNicknames.All(pair => room.AllowedUids.Contains(pair.Key, StringComparer.Ordinal) && IsRecordedMemberName(pair.Value)))
        && (room.DeletedRosterHash is null || room.Deleted && room.DeletedRosterHash.Length == 64 && room.DeletedRosterHash.All(char.IsAsciiHexDigit))
        && (room.Deleted
            ? room.AllowedUids.Length == 0 && (room.Salt == "" || room.Salt is { Length: 32 } && room.Salt.All(char.IsAsciiHexDigit)) && room.PasswordHash == ""
            : room.Salt is { Length: 32 } && room.Salt.All(char.IsAsciiHexDigit)
                && room.PasswordHash is { Length: 64 } && room.PasswordHash.All(char.IsAsciiHexDigit));
}

public enum ControlRoomAuthResult
{
    Joined,
    Rejected,
    RoomNotFound,
    UidBlocked,
}
