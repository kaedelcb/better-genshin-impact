using System.IO;
using System.IO.Compression;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record BackupMember(string Uid, string Name, string Version);
internal sealed record BackupList(string Day, BackupMember[] Members, bool CanUpload, bool? CanNotify = null)
{
    // 旧版服务端允许能上传的执行端发起通知。
    public bool CanNotifyMembers => CanNotify ?? CanUpload;
}

public partial class SignalRClient
{
    private const int BackupBlockSize = 192 * 1024;
    private const int MaxBackupBlocks = 400;
    private int _uploadingLogs;
    internal RoomLogSegments? LogSegments { get; private set; }
    internal event Action<string>? BackupRequested;

    internal void BeginRoomLogs(string? bgiPath)
    {
        if (_isRemote || _retired || LogSegments != null) return;
        try
        {
            LogSegments = new RoomLogSegments(_serverUrl, _roomCode, _playerUid,
                BgiLogTailService.ResolveBgiLogDir(bgiPath), LogFileBrowser.AssistantLogDir);
        }
        catch (Exception ex) { OnLog?.Invoke("无法记录本房间日志起点：" + ex.Message); }
    }

    private void EndRoomLogs()
    {
        var segments = LogSegments;
        LogSegments = null;
        try { segments?.Capture(closing: true); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("保存房间日志位置失败：" + ex.Message); }
    }

    private async Task<GatewayEnvelope> BackupCommandAsync(string action, CancellationToken token,
        string day = "", string targetUid = "", string version = "", int offset = 0, string data = "", bool last = false)
    {
        if (_gateway is not { } gateway || !IsControlRoomReady) throw new IOException("房间尚未连接");
        var reply = await gateway.InvokeCommandAsync("log.backup", new
            { roomCode = _roomCode, action, day, targetUid, version, offset, data, last }, ct: token).ConfigureAwait(false);
        if (!ReferenceEquals(gateway, _gateway) || !IsControlRoomReady) throw new IOException("房间连接已变更");
        if (reply.GetString("error") is { Length: > 0 } error) throw new IOException(error);
        return reply;
    }

    internal async Task<BackupList> ListBackupsAsync(CancellationToken token)
    {
        var reply = await BackupCommandAsync("list", token).ConfigureAwait(false);
        return reply.DeserializePayload<BackupList>() is { Members: not null, Day.Length: 10 } list
            ? list : throw new IOException("服务器未返回备份列表");
    }

    internal async Task<int> NotifyBackupAsync(string day, CancellationToken token)
    {
        var result = await BackupCommandAsync("notify", token, day).ConfigureAwait(false);
        return result.GetInt("notified") + result.GetInt("launchers");
    }

    internal async Task<string> UploadBackupAsync(string day)
    {
        if (_isRemote || LogSegments is not { } segments || !IsControlRoomReady) throw new IOException("当前没有可备份的本房间执行端");
        if (Interlocked.Exchange(ref _uploadingLogs, 1) != 0) throw new IOException("本机正在备份");
        try
        {
            var token = _connectionLifetime.Token;
            if (day != DateTime.Today.ToString("yyyy-MM-dd")) throw new IOException("本机与服务器日期不一致，无法备份");
            using var content = new MemoryStream();
            var sources = await Task.Run(() => segments.Capture().Where(s => s.IsForDay(day)).ToArray(), token).ConfigureAwait(false);
            if (sources.Length == 0) throw new IOException("今天没有可确认属于本房间的日志");
            if (sources.Length > 200 || sources.Sum(s => s.Length) > 200L * 1024 * 1024) throw new IOException("当天日志超过备份大小限制");
            using (var archive = new ZipArchive(content, ZipArchiveMode.Create, true))
            {
                foreach (var source in sources)
                {
                    using var output = archive.CreateEntry(Path.GetFileName(source.Path), CompressionLevel.Fastest).Open();
                    await source.CopyAsync(output, token).ConfigureAwait(false);
                }
            }
            if (content.Length > MaxBackupBlocks * BackupBlockSize) throw new IOException("压缩后的备份过大");
            var version = Guid.NewGuid().ToString("N");
            for (var offset = 0; offset < content.Length; offset += BackupBlockSize)
            {
                var count = Math.Min(BackupBlockSize, (int)content.Length - offset);
                var reply = await BackupCommandAsync("put", token, day, _playerUid, version, offset,
                    Convert.ToBase64String(content.GetBuffer(), offset, count), offset + count == content.Length).ConfigureAwait(false);
                if (reply.GetInt("received") != offset + count) throw new IOException("服务器未确认备份分块");
            }
            return $"本房间已备份 {sources.Length} 个文件（BGI {sources.Count(s => LogFileBrowser.BgiLogFileNameRegex.IsMatch(Path.GetFileName(s.Path)))} 个，助手 {sources.Count(s => Path.GetFileName(s.Path).StartsWith("assistant_runtime."))} 个）";
        }
        finally { Volatile.Write(ref _uploadingLogs, 0); }
    }

    internal async Task<MemoryStream> GetBackupAsync(string day, BackupMember member, CancellationToken token)
    {
        var content = new MemoryStream();
        for (var i = 0; i < MaxBackupBlocks; i++)
        {
            var reply = await BackupCommandAsync("get", token, day, member.Uid, member.Version, i * BackupBlockSize).ConfigureAwait(false);
            var block = Convert.FromBase64String(reply.GetString("data"));
            var last = reply.Payload?["last"]?.GetValue<bool>() == true;
            if (block.Length is 0 or > BackupBlockSize || !last && block.Length != BackupBlockSize) throw new IOException("服务器备份分块无效");
            content.Write(block);
            if (last) { content.Position = 0; return content; }
        }
        throw new IOException("备份超出大小限制");
    }
}
