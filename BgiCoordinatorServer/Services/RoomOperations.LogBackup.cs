using System.Security.Cryptography;
using System.Text;
using BgiCoordinatorServer.Gateway;

namespace BgiCoordinatorServer.Services;

public sealed partial class ControlRoomAuth
{
    internal bool LogBackupAllowed(string code)
    {
        lock (_gate) return Load().TryGetValue(code, out var room) && !room.Deleted && room.LogBackupEnabled;
    }

    internal ControlRoomManagementResult SetLogBackup(string code, bool enabled)
    {
        lock (_gate)
        {
            var rooms = Load();
            if (!rooms.TryGetValue(code, out var room) || room.Deleted) return new(false, "房间未登记");
            if (enabled && room.AllowedUids.Length == 0) return new(false, "房间没有登记成员，无法启用日志备份");
            if (room.LogBackupEnabled != enabled) SaveRegistration(rooms, code, room with { LogBackupEnabled = enabled });
            return new(true);
        }
    }

    internal (string Root, RoomHoeingMember[] Members)? BackupScope(string code)
    {
        lock (_gate)
        {
            if (_path == null || !Load().TryGetValue(code, out var room) || room.Deleted || !room.LogBackupEnabled) return null;
            // 重新登记同一房号也不能访问原登记的文件。路径不使用客户端提供的房号、UID 或文件名。
            var root = Path.Combine(Path.GetDirectoryName(_path)!, "member-logs", room.Salt);
            return (root, DescribeRegistration(code, room).Members);
        }
    }
}

public sealed partial class RoomOperations
{
    private readonly Dictionary<string, DateTime> _lastBackupNotice = new();
    private readonly object[] _backupLocks = Enumerable.Range(0, 32).Select(_ => new object()).ToArray();
    private const int BackupBlock = 192 * 1024;
    private const int BackupLimit = 400 * BackupBlock;

    internal async Task<object?> MemberLogBackupAsync(GatewayHandlerContext ctx, string roomCode, string action,
        string day, string targetUid, string version, int offset, string data, bool last)
    {
        var group = "CTRL_" + roomCode;
        if (!IsInControlRoomOrRemote(ctx, group)) return new { error = "日志房间连接已失效" };
        var uid = _roomManager.GetUidByConnectionId(group, ctx.ConnectionId);
        var today = RoomLogArchive.GetDate(DateTime.UtcNow).ToString("yyyy-MM-dd");
        if (action is "hostList" or "hostOpen" or "hostRead" or "hostCancel")
        {
            if (_hostLaunch == null || _controlRoomAuth.GetHostLaunchScope(roomCode) is not { } registered)
                return new { error = "房间未启用启动器" };
            var allowBackup = _controlRoomAuth.LogBackupAllowed(roomCode);
            return action == "hostList" ? _hostLaunch.ListLogs(registered, allowBackup)
                : _hostLaunch.ReadLog(registered, ctx.ConnectionId, targetUid, action, day, version, offset, allowBackup);
        }
        if (_controlRoomAuth.BackupScope(roomCode) is not { } scope)
            return new { error = "本房间未加入日志备份白名单" };
        bool Member(string? id) => ControlRoomAuth.IsMemberUid(id) && scope.Members.Any(m => m.Uid == id)
            && !_controlRoomAuth.IsBlocked(id!);
        string Slot(string id) => Path.Combine(scope.Root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))));
        var requester = uid ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId);
        if (action == "list")
        {
            var members = scope.Members.Select(m => new { uid = m.Uid, name = m.Name,
                version = Member(m.Uid) ? BackupVersion(Slot(m.Uid), today) : "" }).ToArray();
            return new { day = today, members, canUpload = Member(uid), canNotify = Member(requester) };
        }
        if (day != today) return new { error = "只支持当天日志，请刷新后重试（北京时间）" };
        if (action == "notify")
        {
            if (!Member(requester)) return new { error = "仅本房间登记的成员可通知备份" };
            lock (_lastBackupNotice)
            {
                var now = DateTime.UtcNow;
                if (_lastBackupNotice.TryGetValue(roomCode, out var time) && now - time < TimeSpan.FromSeconds(30))
                    return new { error = "本房间刚刚通知过，请稍后再试" };
                _lastBackupNotice[roomCode] = now;
            }
            var targets = _roomManager.GetControlRoomPlayers(group).Where(p => p.Online && Member(p.PlayerUid))
                .Select(p => p.ConnectionId).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToArray();
            var payload = new { roomCode, day, requester };
            if (targets.Length > 0) await _broadcaster.SendToConnectionsAsync(targets, "MemberLogBackupRequested", payload, payload);
            var launchers = _controlRoomAuth.GetHostLaunchScope(roomCode) is { } registered
                ? _hostLaunch?.NotifyLogBackup(registered, today) ?? 0 : 0;
            return new { notified = targets.Length, launchers };
        }
        if (action is not ("get" or "put") || !Member(targetUid) || (action == "put" && uid != targetUid)
            || !Guid.TryParseExact(version, "N", out _) || offset is < 0 or >= BackupLimit || offset % BackupBlock != 0)
            return new { error = "备份成员或分块无效" };

        var slot = Slot(targetUid);
        // 每位成员仅保留一份快照。新上传未完整落盘时仍可以下载上一次成功的备份。
        lock (_backupLocks[(uint)slot.GetHashCode() % _backupLocks.Length])
        {
            try
            {
                var header = Encoding.ASCII.GetBytes(today + version);
                if (action == "get")
                {
                    using var input = File.OpenRead(slot + ".zipdata");
                    if (!MatchesHeader(input, header) || input.Length <= header.Length + offset)
                        return new { error = "备份已更新，请重新获取列表" };
                    input.Position += offset;
                    var bytes = new byte[Math.Min(BackupBlock, input.Length - input.Position)];
                    input.ReadExactly(bytes);
                    return new { data = Convert.ToBase64String(bytes), last = input.Position == input.Length };
                }
                if (data.Length is 0 or > BackupBlock * 4 / 3) return new { error = "备份分块过大或为空" };
                var block = Convert.FromBase64String(data);
                if (block.Length == 0 || (!last && block.Length != BackupBlock)) return new { error = "备份分块不完整" };
                Directory.CreateDirectory(scope.Root);
                var pending = slot + ".upload";
                using (var output = File.Open(pending, offset == 0 ? FileMode.Create : FileMode.Open, FileAccess.ReadWrite))
                {
                    if (offset == 0) output.Write(header);
                    else if (!MatchesHeader(output, header) || output.Length != header.Length + offset)
                        return new { error = "上传已中断或被替换，请重新备份" };
                    output.Position = output.Length;
                    output.Write(block);
                }
                if (last) File.Move(pending, slot + ".zipdata", true);
                return new { received = offset + block.Length };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                return new { error = "备份数据无效或服务器读写失败" };
            }
        }
    }

    private static bool MatchesHeader(Stream input, byte[] header)
    {
        Span<byte> actual = stackalloc byte[header.Length];
        input.ReadExactly(actual);
        return actual.SequenceEqual(header);
    }

    private static string BackupVersion(string slot, string today)
    {
        try
        {
            using var input = File.Open(slot + ".zipdata", FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!MatchesHeader(input, Encoding.ASCII.GetBytes(today))) return "";
            var version = new byte[32];
            input.ReadExactly(version);
            return Encoding.ASCII.GetString(version);
        }
        catch (FileNotFoundException) { return ""; }
        catch (DirectoryNotFoundException) { return ""; }
    }
}
