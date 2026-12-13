using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>仅在正式接管、离房和手动取件时读取文件边界。未确认归属的旧内容不属于任何房间。</summary>
internal sealed class RoomLogSegments
{
    internal record SpanInfo(string Name, long Created, long Start, long End, DateTime LastWrite);
    internal sealed record Source(string Path, SpanInfo[] Parts)
    {
        internal long Length => Parts.Sum(p => p.End - p.Start);
        internal DateTime LastWrite => Parts[^1].LastWrite;

        internal bool IsForDay(string day)
        {
            var name = System.IO.Path.GetFileName(Path);
            if (name.StartsWith("assistant_runtime.", StringComparison.Ordinal))
                return name.StartsWith($"assistant_runtime.{day}.", StringComparison.Ordinal);
            if (name.StartsWith("better-genshin-impact" + day.Replace("-", ""), StringComparison.Ordinal)) return true;
            // 不带日期的旧文件不能仅凭今天被追加过就上传以前的内容。
            return name == "better-genshin-impact.log" && LastWrite.ToString("yyyy-MM-dd") == day
                && new DateTime(Parts[0].Created, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd") == day;
        }

        internal async Task CopyAsync(Stream destination, CancellationToken token)
        {
            using var input = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (File.GetCreationTimeUtc(Path).Ticks != Parts[0].Created || input.Length < Parts[^1].End)
                throw new IOException("源日志已更换，请重新获取列表");
            var buffer = new byte[65536];
            foreach (var part in Parts)
            {
                input.Position = part.Start;
                var remaining = part.End - part.Start;
                while (remaining > 0)
                {
                    var size = (int)Math.Min(remaining, buffer.Length);
                    await input.ReadExactlyAsync(buffer.AsMemory(0, size), token).ConfigureAwait(false);
                    await destination.WriteAsync(buffer.AsMemory(0, size), token).ConfigureAwait(false);
                    remaining -= size;
                }
            }
        }
    }

    private readonly string? _bgiDir;
    private readonly string _assistantDir;
    private readonly string _index;
    private readonly int _session;
    private readonly Dictionary<string, SpanInfo> _start;
    private readonly object _gate = new();
    private bool _closed;

    internal RoomLogSegments(string server, string code, string uid, string? bgiDir, string assistantDir)
    {
        _bgiDir = bgiDir;
        _assistantDir = assistantDir;
        using var process = Process.GetCurrentProcess();
        _session = process.SessionId;
        RoomServerAddress.TryNormalize(server, out var address);
        var key = JsonSerializer.Serialize(new { server = address, code, uid, bgiDir, assistantDir, _session });
        _index = Path.Combine(AssistantDataDirectory.Root, "log-positions", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
        _start = Files().Select(Snapshot).ToDictionary(p => p.Name);
    }

    private IEnumerable<FileInfo> Files()
    {
        if (Directory.Exists(_bgiDir))
            foreach (var file in new DirectoryInfo(_bgiDir).EnumerateFiles("better-genshin-impact*.log"))
                if (LogFileBrowser.BgiLogFileNameRegex.IsMatch(file.Name)) yield return file;
        if (Directory.Exists(_assistantDir))
            foreach (var file in new DirectoryInfo(_assistantDir).EnumerateFiles($"assistant_runtime.*.s{_session}.log"))
                if (MemberLogShareService.FileNameRegex.IsMatch(file.Name)) yield return file;
    }

    private static SpanInfo Snapshot(FileInfo f) => new(f.Name, f.CreationTimeUtc.Ticks, 0, f.Length, f.LastWriteTime);

    internal Source[] Capture(bool closing = false)
    {
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("原房间已退出");
            _closed = closing;
            var saved = File.Exists(_index) ? JsonSerializer.Deserialize<SpanInfo[]>(File.ReadAllBytes(_index)) ?? [] : [];
            var result = new List<Source>();
            foreach (var file in Files())
            {
                var now = Snapshot(file);
                var start = _start.TryGetValue(file.Name, out var before) && before.Created == now.Created ? before.End : 0;
                if (start > now.End) continue;
                var parts = saved.Where(p => p.Name == file.Name && p.Created == now.Created && p.Start >= 0
                    && p.Start < p.End && p.End <= start).ToList();
                if (now.End > start) parts.Add(now with { Start = start });
                if (parts.Count > 0) result.Add(new(file.FullName, parts.ToArray()));
            }
            if (closing)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_index)!);
                var temp = _index + ".tmp";
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(result.SelectMany(s => s.Parts)));
                File.Move(temp, _index, true);
            }
            return result.ToArray();
        }
    }
}
