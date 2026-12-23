using System;
using System.Diagnostics;
using System.IO;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.Service.Execution;

// 助手和 BGI 同时退出后，原进程的内存停止版本不再可读。只保留本机当前系统启动期间的最后一次停止。
internal static class PurchaseManualStopHistory
{
    private static readonly object Gate = new();
    private static bool _loaded;
    private static bool _historyKnown;
    private static long? _last;

    private static string HistoryPath()
    {
        using var process = Process.GetCurrentProcess();
        return Global.Absolute($"User/purchase-last-stop.s{process.SessionId}.txt");
    }

    internal static long? LastStop
    {
        get
        {
            lock (Gate)
            {
                if (_loaded) return _last;
                try
                {
                    var data = File.ReadAllText(HistoryPath());
                    var parts = data.Split('|');
                    // 可读的上一系统启动周期历史不适用于当前单调时钟；格式损坏则不是“没有停止”。
                    _historyKnown = parts.Length == 3 && long.TryParse(parts[0], out var stamp) && stamp > 0
                        && long.TryParse(parts[1], out var utc) && utc > 0 && long.TryParse(parts[2], out var frequency)
                        && frequency > 0;
                    _last = ReadTimestamp(data, Stopwatch.GetTimestamp(), DateTime.UtcNow.Ticks);
                    _loaded = _historyKnown;
                }
                catch (FileNotFoundException) { _historyKnown = _loaded = true; }
                catch (DirectoryNotFoundException) { _historyKnown = _loaded = true; }
                catch (Exception ex) { _historyKnown = false; Trace.WriteLine("[狗粮团购] 旧进程停止时间读取失败：" + ex.Message); }
                return _last;
            }
        }
    }

    internal static (long? Timestamp, bool Known) ReadHistory()
    {
        lock (Gate)
        {
            var timestamp = LastStop;
            return (timestamp, _historyKnown);
        }
    }

    internal static long? ReadTimestamp(string data, long now, long nowUtcTicks)
    {
        var parts = data.Split('|');
        if (parts.Length != 3 || !long.TryParse(parts[0], out var stopped) || !long.TryParse(parts[1], out var utcTicks)
            || !long.TryParse(parts[2], out var frequency) || frequency != Stopwatch.Frequency || stopped <= 0 || stopped > now)
            return null;
        var monotonicElapsed = Stopwatch.GetElapsedTime(stopped, now).Ticks;
        return Math.Abs((double)nowUtcTicks - utcTicks - monotonicElapsed) <= TimeSpan.FromSeconds(5).Ticks ? stopped : null;
    }

    internal static void Record(long stopped)
    {
        lock (Gate)
        {
            if (_last >= stopped) return;
            _last = stopped;
            _loaded = true;
            _historyKnown = true;
            try
            {
                var path = HistoryPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp." + Environment.ProcessId;
                var when = DateTime.UtcNow.Ticks - Stopwatch.GetElapsedTime(stopped).Ticks;
                File.WriteAllText(tmp, $"{stopped}|{when}|{Stopwatch.Frequency}");
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex) { Trace.WriteLine("[狗粮团购] 本机已停止，跨进程停止时间保存失败：" + ex.Message); }
        }
    }
}
