using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

internal sealed partial class HostLaunchAgent
{
    private readonly Dictionary<string, string> _lastNetwork = [];
    private readonly HashSet<string> _sendingLogs = [];
    private DateOnly _prunedDay;
    private string LogRoot => Path.Combine(Path.GetDirectoryName(_settingsPath)!, "log");
    private string LogDirectory(LocalHostPair pair) => Path.Combine(LogRoot,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{pair.Server}\n{pair.DeviceId}\n{pair.Token}"))));
    private string LogPath(LocalHostPair pair, string day) => Path.Combine(LogDirectory(pair), $"host_launcher.{day}.log");
    private static bool Link(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    // 只记录固定业务文案。程序路径、参数、令牌、异常原文以及其他房间的动作名称不进入共享日志。
    private void Record(LocalHostPair pair, string message)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
            var path = LogPath(pair, now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(LogDirectory(pair));
            if (Link(LogRoot) || Link(LogDirectory(pair)) || File.Exists(path) && Link(path)) return;
            File.AppendAllText(path, $"[{now:yyyy-MM-dd HH:mm:ss.fff} +08:00] [房间 {pair.RoomCode ?? "待确认"}] {message}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { System.Diagnostics.Debug.WriteLine("启动器日志写入失败 " + ex.GetType().Name); }
    }

    private void PruneLogs()
    {
        var today = HostLogLimits.Today;
        if (_prunedDay == today) return;
        _prunedDay = today;
        try
        {
            if (!Directory.Exists(LogRoot) || Link(LogRoot)) return;
            foreach (var dir in new DirectoryInfo(LogRoot).EnumerateDirectories())
            {
                if (dir.Name.Length != 64 || !dir.Name.All(char.IsAsciiHexDigit) || Link(dir.FullName)) continue;
                foreach (var file in dir.EnumerateFiles("host_launcher.????-??-??.log"))
                    if (!Link(file.FullName) && DateOnly.TryParseExact(file.Name, "'host_launcher.'yyyy-MM-dd'.log'",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date <= today.AddDays(-HostLogLimits.Days))
                        file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine("启动器旧日志清理失败 " + ex.GetType().Name); }
    }

    private HostLogFile[] ListLogs(LocalHostPair pair)
    {
        var files = new List<HostLogFile>();
        try
        {
            if (!Directory.Exists(LogDirectory(pair)) || Link(LogRoot) || Link(LogDirectory(pair))) return [];
            var today = HostLogLimits.Today;
            for (int i = 0; i < HostLogLimits.Days; i++)
            {
                var day = today.AddDays(-i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var file = new FileInfo(LogPath(pair, day));
                if (file.Exists && !Link(file.FullName) && file.Length > 0) files.Add(new(day, file.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        return files.ToArray();
    }

    internal void SetLogSharing(string id, bool enabled)
    {
        lock (_gate)
        {
            var pair = _settings.Pairings.Single(p => p.DeviceId == id);
            var next = WithPair(_settings, pair with { ShareLogs = enabled });
            if (!enabled) _settings = next;
            Save(next);
            Record(pair, enabled ? "已允许共享本房间启动器日志" : "已关闭日志共享");
        }
    }

    private void Network(LocalHostPair pair, string message)
    {
        lock (_gate)
        {
            if (Current(pair) is not { } current) return;
            if (_lastNetwork.GetValueOrDefault(pair.DeviceId) != message)
            {
                _lastNetwork[pair.DeviceId] = message;
                Record(current, message);
            }
        }
        StatusChanged?.Invoke(pair.DeviceId, message);
    }

    private void SendLog(LocalHostPair pair, HostLogRequest request)
    {
        if (!pair.ShareLogs || !Guid.TryParseExact(request.Id, "N", out _) || !HostLogLimits.ValidDay(request.Day, HostLogLimits.Today)
            || !_sendingLogs.Add(pair.DeviceId)) return;
        _ = Task.Run(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            async Task Send(HostLogBlock block)
            {
                lock (_gate) if (Current(pair)?.ShareLogs != true) throw new OperationCanceledException();
                using var post = DeviceRequest(pair, "logs");
                post.Content = JsonContent.Create(block);
                using var response = await _http.SendAsync(post, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
            }
            try
            {
                var source = ListLogs(pair).Single(f => f.Day == request.Day);
                if (source.Size > HostLogLimits.Raw) throw new IOException();
                using var compressed = new MemoryStream();
                using (var input = File.Open(LogPath(pair, source.Day), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, true))
                {
                    var buffer = new byte[64 * 1024];
                    for (long left = source.Size; left > 0;)
                    {
                        int length = (int)Math.Min(left, buffer.Length);
                        await input.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
                        await gzip.WriteAsync(buffer.AsMemory(0, length), ct);
                        left -= length;
                    }
                }
                if (compressed.Length > HostLogLimits.Compressed) throw new IOException();
                for (int offset = 0; offset < compressed.Length; offset += HostLogLimits.Block)
                {
                    int count = (int)Math.Min(HostLogLimits.Block, compressed.Length - offset);
                    await Send(new(request.Id, offset, Convert.ToBase64String(compressed.GetBuffer(), offset, count), offset + count == compressed.Length));
                }
                Record(pair, request.Backup ? "当天启动器日志已备份" : $"已发送 {request.Day} 启动器日志");
            }
            catch (Exception ex)
            {
                Record(pair, "日志传输未完成 " + ex.GetType().Name);
                try { await Send(new(request.Id, 0, "", true, Failed: true)); } catch (Exception) { /* 请求已取消或连接中断 */ }
            }
            finally { lock (_gate) _sendingLogs.Remove(pair.DeviceId); }
        });
    }
}
