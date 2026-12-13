using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

public partial class SignalRClient
{
    internal async Task<HostLogList> ListHostLogsAsync(CancellationToken token)
    {
        var reply = await BackupCommandAsync("hostList", token).ConfigureAwait(false);
        var list = reply.DeserializePayload<HostLogList>();
        if (list is not { Devices.Length: <= 20 } || list.Devices.Any(d => d == null || !Guid.TryParseExact(d.Id, "N", out _)
            || d.Files is not { Length: <= HostLogLimits.Days } || d.Files.Any(f => !HostLogLimits.ValidDay(f.Day, HostLogLimits.Today))))
            throw new IOException("服务器未返回有效的启动器列表");
        return list;
    }

    internal async Task<(byte[] Data, bool Backup)> DownloadHostLogAsync(string id, string day, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, _connectionLifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = budget.Token;
        var gateway = _gateway;
        var opened = await BackupCommandAsync("hostOpen", ct, day, id).ConfigureAwait(false);
        var version = opened.GetString("version");
        if (!Guid.TryParseExact(version, "N", out _)) throw new IOException("服务器没有确认启动器下载请求");
        var complete = false;
        try
        {
            using var body = new MemoryStream();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (gateway != _gateway) throw new IOException("日志连接已切换");
                var reply = await BackupCommandAsync("hostRead", ct, day, id, version, (int)body.Length).ConfigureAwait(false);
                if (reply.Payload?["pending"]?.GetValue<bool>() == true) { await Task.Delay(500, ct).ConfigureAwait(false); continue; }
                var block = Convert.FromBase64String(reply.GetString("data"));
                var last = reply.Payload?["last"]?.GetValue<bool>() == true;
                if (block.Length is 0 or > HostLogLimits.Block || !last && block.Length != HostLogLimits.Block
                    || body.Length + block.Length > HostLogLimits.Compressed) throw new IOException("启动器分块无效或超限");
                body.Write(block);
                if (last) break;
            }
            complete = true;
            if (body.Length < 18) throw new InvalidDataException("启动器压缩日志不完整");
            var size = BinaryPrimitives.ReadUInt32LittleEndian(body.GetBuffer().AsSpan((int)body.Length - 4));
            if (size is 0 or > HostLogLimits.Raw) throw new InvalidDataException("启动器日志为空或超过 16 MiB");
            body.Position = 0;
            using var gzip = new GZipStream(body, CompressionMode.Decompress);
            var data = new byte[size];
            await gzip.ReadExactlyAsync(data.AsMemory(), ct).ConfigureAwait(false);
            if (gzip.ReadByte() != -1) throw new InvalidDataException("启动器日志长度不符");
            return (data, opened.Payload?["backup"]?.GetValue<bool>() == true);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("启动器未及时响应或连接已断开"); }
        finally
        {
            if (!complete && gateway == _gateway && IsControlRoomReady)
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await BackupCommandAsync("hostCancel", cancel.Token, day, id, version).ConfigureAwait(false); }
                catch (Exception) { /* 服务端到期回收未完成请求 */ }
            }
        }
    }
}
