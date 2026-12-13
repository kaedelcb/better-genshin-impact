using System.Text;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class HostLaunchBroker
{
    // 只保留待取的压缩数据，按配对和请求连接隔离。单设备仅一个传输，启动作业始终先派发。
    private sealed class Transfer(HostLogRequest request, string? owner, DateTimeOffset expires)
    {
        public HostLogRequest Request { get; } = request;
        public string? Owner { get; } = owner;
        public DateTimeOffset Expires { get; } = expires;
        public MemoryStream Content { get; } = new();
        public bool Ready;
        public bool FromBackup;
    }

    private readonly Dictionary<string, Transfer> _transfers = new(StringComparer.Ordinal);
    private DateOnly LogToday => DateOnly.FromDateTime(_clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8)).DateTime);
    private string BackupPath(Device device) => Path.Combine(Path.GetDirectoryName(path)!, "launcher-logs", Hash(device.Scope + "/" + device.Id) + ".gzdata");

    internal void ExpireLogTransfers()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var pair in _transfers.Where(p => p.Value.Expires <= now).ToArray()) _transfers.Remove(pair.Key);
        }
    }

    private void ForgetLogs(Device device)
    {
        _transfers.Remove(device.Id);
        try { if (File.Exists(BackupPath(device))) File.Delete(BackupPath(device)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { TraceHolder(device.Scope, "启动器备份清理失败"); }
    }

    private void UpdateLogSharing(Device device, DeviceRuntime state, HostLaunchPoll poll)
    {
        if (poll.ShareLogs != true && (state.Shared != poll.ShareLogs || state.Seen == default)) ForgetLogs(device);
        state.Shared = poll.ShareLogs;
        state.LogFiles = poll.ShareLogs == true && poll.LogFiles is { Count: <= HostLogLimits.Days } files
            ? files.Where(f => f is { Size: > 0 } && HostLogLimits.ValidDay(f.Day, LogToday)).DistinctBy(f => f.Day).ToArray() : [];
    }

    private HostLaunchNext LogPoll(Device device)
    {
        var transfer = _transfers.GetValueOrDefault(device.Id);
        return new(null, RoomCode(device.Scope), transfer is { Ready: false } && transfer.Expires > _clock.GetUtcNow()
            && transfer.Content.Length == 0 ? transfer.Request : null);
    }

    private long BackupSize(Device device, string day)
    {
        try
        {
            using var stream = File.OpenRead(BackupPath(device));
            Span<byte> header = stackalloc byte[10];
            stream.ReadExactly(header);
            return Encoding.ASCII.GetString(header) == day && stream.Length <= HostLogLimits.Compressed + 10 ? stream.Length - 10 : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private bool LogOnline(DeviceRuntime state) => _clock.GetUtcNow() - state.Seen < TimeSpan.FromSeconds(15);

    internal HostLogList ListLogs(string scope, bool backups)
    {
        lock (_gate)
        {
            var day = LogToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            return new(day, Load().Devices.Values.Where(d => d.Scope == scope).Select(d =>
            {
                var state = DeviceState(d.Id);
                var online = LogOnline(state);
                var size = !online && backups && (state.Shared == true || state.Seen == default) ? BackupSize(d, day) : 0;
                return new HostLogDevice(d.Id, d.Name, online, state.Shared, online ? state.LogFiles : size > 0 ? [new(day, size)] : [], size > 0);
            }).ToArray());
        }
    }

    private Transfer? BeginLog(string id, string day, string? owner)
    {
        ExpireLogTransfers();
        if (_transfers.Count >= 16 || _transfers.ContainsKey(id)) return null;
        return _transfers[id] = new(new(Secret(), day, owner == null), owner, _clock.GetUtcNow().AddSeconds(60));
    }

    internal int NotifyLogBackup(string scope, string day)
    {
        lock (_gate)
        {
            if (day != LogToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)) return 0;
            return Load().Devices.Values.Count(d => d.Scope == scope && DeviceState(d.Id) is { Shared: true } state
                && LogOnline(state) && state.LogFiles.Any(f => f.Day == day) && BeginLog(d.Id, day, null) != null);
        }
    }

    internal object ReadLog(string scope, string owner, string id, string action, string day, string version, int offset, bool backups)
    {
        lock (_gate)
        {
            if (!IsKey(id) || Load().Devices.GetValueOrDefault(id) is not { } device || device.Scope != scope)
                return new { error = "启动器未配对或房间已变化" };
            var state = DeviceState(id);
            ExpireLogTransfers();
            if (action == "hostOpen")
            {
                if (!HostLogLimits.ValidDay(day, LogToday)) return new { error = "日志日期无效" };
                var online = LogOnline(state);
                if (online && state.Shared != true) return new { error = state.Shared == false ? "启动器未共享日志" : "启动器版本不支持日志" };
                if (online && !state.LogFiles.Any(f => f.Day == day)) return new { error = "启动器没有该日期日志" };
                if (!online && (!backups || state.Seen != default && state.Shared != true
                    || day != LogToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) || BackupSize(device, day) <= 0))
                    return new { error = "启动器离线，当天备份不可用" };
                if (BeginLog(id, day, owner) is not { } created) return new { error = "启动器日志正在传输，请稍后重试" };
                if (!online)
                {
                    try
                    {
                        using var input = File.OpenRead(BackupPath(device));
                        input.Position = 10;
                        input.CopyTo(created.Content);
                        created.FromBackup = true;
                        created.Ready = true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { _transfers.Remove(id); return new { error = "启动器备份读取失败" }; }
                }
                return new { version = created.Request.Id, backup = !online };
            }
            if (!_transfers.TryGetValue(id, out var transfer) || transfer.Owner != owner || transfer.Request.Id != version)
                return new { error = "启动器传输已结束、取消或超时" };
            if (action == "hostCancel") { _transfers.Remove(id); return new { cancelled = true }; }
            if (action != "hostRead") return new { error = "无效的启动器日志操作" };
            if (transfer.FromBackup && (!backups || transfer.Request.Day != LogToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)))
            { _transfers.Remove(id); return new { error = "已停止共享备份或日期已变化" }; }
            if (!transfer.Ready) return new { pending = true };
            if (offset < 0 || offset % HostLogLimits.Block != 0 || offset >= transfer.Content.Length) return new { error = "日志分块无效" };
            var count = (int)Math.Min(HostLogLimits.Block, transfer.Content.Length - offset);
            var last = offset + count == transfer.Content.Length;
            var data = Convert.ToBase64String(transfer.Content.GetBuffer(), offset, count);
            if (last) _transfers.Remove(id);
            return new { data, last };
        }
    }

    internal bool ReceiveLog(string id, string token, HostLogBlock block, bool backups)
    {
        lock (_gate)
        {
            if (Authenticate(id, token) is not { } device || DeviceState(id).Shared != true
                || !_transfers.TryGetValue(id, out var t) || t.Ready || t.Request.Id != block.Id || t.Expires <= _clock.GetUtcNow()) return false;
            if (block.Failed) { _transfers.Remove(id); return true; }
            if (block.Offset != t.Content.Length || block.Data is not { Length: > 0 and <= HostLogLimits.Block * 4 / 3 }) return false;
            var bytes = new byte[HostLogLimits.Block];
            if (!Convert.TryFromBase64String(block.Data, bytes, out var count) || count == 0 || (!block.Last && count != bytes.Length)
                || t.Content.Length + count > HostLogLimits.Compressed) return false;
            t.Content.Write(bytes, 0, count);
            if (!block.Last) return true;
            if (!t.Request.Backup) { t.Ready = true; return true; }
            _transfers.Remove(id);
            if (!backups || t.Request.Day != LogToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)) return false;
            var target = BackupPath(device);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var file = File.Create(target + ".writing"))
            {
                file.Write(Encoding.ASCII.GetBytes(t.Request.Day));
                t.Content.WriteTo(file);
            }
            File.Move(target + ".writing", target, true);
            return true;
        }
    }
}
