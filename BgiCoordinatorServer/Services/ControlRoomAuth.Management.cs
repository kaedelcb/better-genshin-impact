using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BgiCoordinatorServer.Services;

internal sealed record RegisteredControlRoom(string RoomCode, string? CreatorUid, bool OwnerBound, RoomHoeingMember[] Members,
    IReadOnlyDictionary<string, string>? GameNicknames = null, string RoomType = Mistletoe.Shared.ControlRoomType.Auto)
{
    internal string? RegistrationSalt { get; init; }
    internal Mistletoe.Shared.PurchaseRoomSettings? MemberPurchaseSettings { get; init; }
    internal Mistletoe.Shared.ChuanSanRoomSettings? ChuanSanSettings { get; init; }
    internal string? ChuanSanRevision { get; init; }
}
internal sealed record ControlRoomManagementResult(bool Success, string Reason = "");

public sealed partial class ControlRoomAuth
{
    internal const string BlockedUidReason = "该 UID 已被管理员禁止使用助手房间和世界房间";
    private const int PublicKeyLength = 124; // Base64 of the canonical P-256 SubjectPublicKeyInfo.
    private HashSet<string>? _blockedUids;

    internal bool IsBlocked(string uid)
    {
        lock (_gate) return LoadBlockedUids().Contains(uid);
    }

    internal string[] ReadBlockedUids()
    {
        lock (_gate) return LoadBlockedUids().Order(StringComparer.Ordinal).ToArray();
    }

    internal void SetBlockedUid(string uid, bool blocked)
    {
        lock (_gate)
        {
            var next = new HashSet<string>(LoadBlockedUids(), StringComparer.Ordinal);
            if (!(blocked ? next.Add(uid) : next.Remove(uid))) return;
            if (_path is not null) SaveFile(BlockedUidsPath, next.Order(StringComparer.Ordinal).ToArray());
            _blockedUids = next;
        }
    }

    private string BlockedUidsPath => Path.Combine(Path.GetDirectoryName(_path!)!, "blocked-uids.json");

    private HashSet<string> LoadBlockedUids()
    {
        if (_blockedUids is not null) return _blockedUids;
        if (_path is null) return _blockedUids = new(StringComparer.Ordinal);
        try
        {
            using var input = File.OpenRead(BlockedUidsPath);
            var uids = JsonSerializer.Deserialize<string[]>(input, JsonOptions);
            if (uids is null || uids.Any(uid => !IsMemberUid(uid))) throw new JsonException("助手房间 UID 黑名单格式无效");
            return _blockedUids = new(uids, StringComparer.Ordinal);
        }
        catch (FileNotFoundException) { return _blockedUids = new(StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { return _blockedUids = new(StringComparer.Ordinal); }
    }

    internal RegisteredControlRoom[] ReadRegistrations(string? creatorUid = null, string? ownerPublicKey = null)
    {
        lock (_gate)
            return Load().Where(pair => !pair.Value.Deleted && (creatorUid is null || pair.Value.CreatorUid == creatorUid)
                    && (ownerPublicKey is null || pair.Value.OwnerPublicKey == ownerPublicKey))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => DescribeRegistration(pair.Key, pair.Value)).ToArray();
    }

    private static RegisteredControlRoom DescribeRegistration(string code, Registration room) =>
        new(code, room.CreatorUid, room.OwnerPublicKey is not null,
            room.AllowedUids.Select(uid => new RoomHoeingMember(uid, room.MemberNames?.GetValueOrDefault(uid) ?? "")).ToArray(),
            room.GameNicknames is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(room.GameNicknames, StringComparer.Ordinal),
            room.RoomType ?? Mistletoe.Shared.ControlRoomType.Auto);

    internal RegisteredControlRoom? ReadMemberRegistration(string code, string uid, string password)
    {
        if (!IsRoomCode(code) || !IsMemberUid(uid) || !IsPassword(password)) return null;
        Registration? room;
        lock (_gate)
        {
            if (!Load().TryGetValue(code, out room) || !IsRegisteredMember(room, uid)) return null;
        }
        // The password derivation must not block room admission or hold the registration lock.
        if (!PasswordMatches(room, password)) return null;
        lock (_gate)
        {
            if (!Load().TryGetValue(code, out var current) || current.Salt != room.Salt || !IsRegisteredMember(current, uid)) return null;
            return DescribeRegistration(code, current) with { RegistrationSalt = current.Salt, MemberPurchaseSettings = GetPurchaseRoom(code).Settings,
                ChuanSanSettings = current.ChuanSanSettings, ChuanSanRevision = current.ChuanSanRevision };
        }
    }

    // 密码校验在批次锁外完成。进入写入区后再核对注销重建、成员和禁用状态。
    internal bool IsCurrentMember(RegisteredControlRoom? member, string uid)
    {
        lock (_gate)
            return member != null && Load().TryGetValue(member.RoomCode, out var current)
                && current.Salt == member.RegistrationSalt && IsRegisteredMember(current, uid);
    }

    // 已通过入房密码校验的连接仍须属于当前有效名单。旧版无名单房间不能跨机更新程序。
    internal bool CanUpdateMemberBgi(string code, string sender, string target)
    {
        lock (_gate)
            return IsMemberUid(sender) && IsMemberUid(target) && Load().TryGetValue(code, out var room)
                && IsRegisteredMember(room, sender) && IsRegisteredMember(room, target);
    }

    private bool IsRegisteredMember(Registration room, string uid) => !room.Deleted
        && room.AllowedUids.Contains(uid, StringComparer.Ordinal) && !LoadBlockedUids().Contains(uid);

    internal void RememberMemberName(string code, string uid, string name)
    {
        name = name.Trim();
        if (!IsRecordedMemberName(name) || name == uid) return;
        lock (_gate)
        {
            var rooms = Load();
            if (!rooms.TryGetValue(code, out var room) || room.Deleted || !room.AllowedUids.Contains(uid, StringComparer.Ordinal)
                || room.MemberNames?.GetValueOrDefault(uid) == name) return;
            var names = room.MemberNames is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new(room.MemberNames, StringComparer.Ordinal);
            names[uid] = name;
            SaveRegistration(rooms, code, room with { MemberNames = names });
        }
    }

    internal static bool IsRecordedMemberName(string? name) => name is { Length: > 0 and <= 128 } && !name.Any(char.IsControl);

    // Empty values remove an explicit name. Other edits must refer to registered UIDs.
    private static bool ValidNicknameEdits(IReadOnlyList<string> roster, IReadOnlyDictionary<string, string> edits) =>
        edits.Count <= roster.Count && edits.All(pair => roster.Contains(pair.Key, StringComparer.Ordinal)
            && pair.Value is { Length: <= 128 } && !pair.Value.Any(char.IsControl));

    internal ControlRoomManagementResult SaveGameNicknames(string code, string uid, IReadOnlyDictionary<string, string> edits)
    {
        lock (_gate)
        {
            var rooms = Load();
            if (!rooms.TryGetValue(code, out var room) || !IsRegisteredMember(room, uid))
                return new(false, "未确认登记成员身份");
            if (!ValidNicknameEdits(room.AllowedUids, edits)) return new(false, "游戏昵称或对应成员 UID 无效");
            var names = room.GameNicknames is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new(room.GameNicknames, StringComparer.Ordinal);
            foreach (var (memberUid, value) in edits)
            {
                if (string.IsNullOrWhiteSpace(value)) names.Remove(memberUid);
                else names[memberUid] = value.Trim();
            }
            SaveRegistration(rooms, code, room with { GameNicknames = names });
            return new(true);
        }
    }

    internal IReadOnlyDictionary<string, string> ReadGameNicknames(string code)
    {
        lock (_gate)
            return Load().TryGetValue(code, out var room) && !room.Deleted && room.GameNicknames != null
                ? new Dictionary<string, string>(room.GameNicknames, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
    }

    internal ControlRoomManagementResult BindOwner(string code, string creatorUid, string publicKey)
    {
        var key = NormalizePublicKey(publicKey);
        if (key is null || !IsMemberUid(creatorUid)) return new(false, "创建者 UID 或房主管理编号无效");
        lock (_gate)
        {
            var rooms = Load();
            if (!rooms.TryGetValue(code, out var room) || room.Deleted || room.CreatorUid != creatorUid)
                return new(false, "房间不存在或创建者 UID 不匹配");
            if (room.OwnerPublicKey != key) SaveRegistration(rooms, code, room with { OwnerPublicKey = key });
            return new(true);
        }
    }

    internal string GetRegistrationVersion(string code)
    {
        lock (_gate) return Load().GetValueOrDefault(code)?.Salt ?? "";
    }

    internal ControlRoomManagementResult Delete(string code, Func<bool> isBusy,
        string? creatorUid = null, string? ownerPublicKey = null, string? verifiedMemberUid = null)
    {
        lock (_gate)
        {
            var rooms = Load();
            if (!rooms.TryGetValue(code, out var room)
                || (creatorUid is not null && (room.CreatorUid != creatorUid || room.OwnerPublicKey != ownerPublicKey))
                || (verifiedMemberUid is not null && !IsRegisteredMember(room, verifiedMemberUid)))
                return new(false, "没有可删除的房间登记");
            if (room.Deleted) return new(true);
            if (isBusy()) return new(false, "房间仍有连接、入房请求或未结束的任务，请稍后重试");
            // Only explicit creation may reuse this code. Keep a roster digest to distinguish a short-code collision.
            SaveRegistration(rooms, code, room with { AllowedUids = [], PasswordHash = "", MemberNames = null, GameNicknames = null,
                Deleted = true, ChuanSanSettings = null, ChuanSanRevision = null, DeletedRosterHash = room.AllowedUids.Length == 0 ? null : RosterHash(room.AllowedUids) });
            return new(true);
        }
    }

    internal static string? NormalizePublicKey(string publicKey)
    {
        try
        {
            if (publicKey.Length != PublicKeyLength) return null;
            using var key = ImportOwnerKey(publicKey);
            return key is null ? null : Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return null; }
    }

    internal static bool VerifyOwnerSignature(string publicKey, string message, string signature)
    {
        try
        {
            if (publicKey.Length != PublicKeyLength || signature.Length != 88) return false;
            using var key = ImportOwnerKey(publicKey);
            return key?.VerifyData(Encoding.UTF8.GetBytes(message), Convert.FromBase64String(signature), HashAlgorithmName.SHA256) == true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    private static ECDsa? ImportOwnerKey(string publicKey)
    {
        var bytes = Convert.FromBase64String(publicKey);
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(bytes, out var bytesRead);
            if (bytesRead == bytes.Length && key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value)
                return key;
        }
        catch { key.Dispose(); throw; }
        key.Dispose();
        return null;
    }
}
