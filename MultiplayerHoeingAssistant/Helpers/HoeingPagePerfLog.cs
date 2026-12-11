using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace MultiplayerHoeingAssistant.Helpers;

/// <summary>短期现场诊断：启用后才采样，独立文件不经过助手的 UI 日志。</summary>
internal sealed class HoeingPagePerfLog(TimeProvider clock, TimeSpan? initialCpuTime) : IDisposable
{
    internal const string Argument = "--hoeing-perf-log";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private Timer? _timer;
    private int _sampling;
    private long _lastSample = clock.GetTimestamp();
    private long? _viewSince;
    private TimeSpan? _lastCpuTime = initialCpuTime;
    private string _page = "unknown";
    private string _roomView = "unknown";
    private double _hoeingPageMs;
    private int _viewChanges;
    private int _cards;
    private int _spectators;
    private int _fullUpdates;
    private int _deltaUpdates;
    private long _upserts;
    private long _removals;
    private int _spectatorChanges;
    private Timing _memberUi;
    private Timing _rebuild;

    internal static bool IsRequested(IEnumerable<string> arguments)
        => arguments.Contains(Argument, StringComparer.OrdinalIgnoreCase);

    internal static HoeingPagePerfLog Start()
    {
        var log = new HoeingPagePerfLog(TimeProvider.System, ReadCpuTime());
        log._timer = new Timer(_ => log.WriteSample(), null, Interval, Interval);
        return log;
    }

    internal long Timestamp() => clock.GetTimestamp();

    internal void SetView(string page, string roomView)
    {
        lock (_gate)
        {
            if (_page == page && _roomView == roomView) return;
            AdvanceViewTime(Timestamp());
            _page = page;
            _roomView = roomView;
            _viewChanges++;
        }
    }

    internal void RecordMemberUpdate(long started, bool full, int upserts, int removals)
    {
        var elapsed = clock.GetElapsedTime(started).TotalMilliseconds;
        lock (_gate)
        {
            if (full) _fullUpdates++; else _deltaUpdates++;
            _upserts += upserts;
            _removals += removals;
            _memberUi.Add(elapsed);
        }
    }

    internal void RecordSpectatorChange()
    {
        lock (_gate) _spectatorChanges++;
    }

    internal void RecordRebuild(long started, int cards, int spectators)
    {
        var elapsed = clock.GetElapsedTime(started).TotalMilliseconds;
        lock (_gate)
        {
            _rebuild.Add(elapsed);
            _cards = cards;
            _spectators = spectators;
        }
    }

    private void AdvanceViewTime(long now)
    {
        if (_page == "hoeing" && _viewSince is { } since)
            _hoeingPageMs += clock.GetElapsedTime(since, now).TotalMilliseconds;
        _viewSince = now;
    }

    internal string CaptureSample(TimeSpan? cpuTime)
    {
        lock (_gate)
        {
            var now = Timestamp();
            AdvanceViewTime(now);
            var windowMs = clock.GetElapsedTime(_lastSample, now).TotalMilliseconds;
            var cpu = _lastCpuTime is { } previous && cpuTime is { } current && current >= previous && windowMs > 0
                ? (100 * (current - previous).TotalMilliseconds / windowMs / Environment.ProcessorCount).ToString("F1", CultureInfo.InvariantCulture)
                : "unknown";
            var line = FormattableString.Invariant($"[耕地机性能] windowMs={windowMs:F0} cpuPct={cpu} page={_page} roomView={_roomView} hoeingPageMs={_hoeingPageMs:F0} viewChanges={_viewChanges} cards={_cards} spectatorSessions={_spectators}")
                + FormattableString.Invariant($" fullUpdates={_fullUpdates} deltaUpdates={_deltaUpdates} upserts={_upserts} explicitRemovals={_removals} spectatorChanges={_spectatorChanges}")
                + FormattableString.Invariant($" memberUiMs={_memberUi.Total:F1} memberUiMaxMs={_memberUi.Max:F1} rebuilds={_rebuild.Count} rebuildMs={_rebuild.Total:F1} rebuildMaxMs={_rebuild.Max:F1}");

            _lastSample = now;
            _lastCpuTime = cpuTime;
            _hoeingPageMs = 0;
            _viewChanges = _fullUpdates = _deltaUpdates = _spectatorChanges = 0;
            _upserts = _removals = 0;
            _memberUi = _rebuild = default;
            return line;
        }
    }

    private static TimeSpan? ReadCpuTime()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.TotalProcessorTime;
        }
        catch (Win32Exception) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private void WriteSample()
    {
        if (Interlocked.Exchange(ref _sampling, 1) != 0) return;
        try
        {
            var sample = CaptureSample(ReadCpuTime());
            var now = DateTime.Now;
            var name = $"hoeing_perf.{now:yyyy-MM-dd}.p{Environment.ProcessId}.log";
            var primary = Path.Combine(AppContext.BaseDirectory, "log", name);
            var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusBGI", "log", name);
            RuntimeLog.WriteRecord(primary, fallback, $"[{now:yyyy-MM-dd HH:mm:ss.fff}] {sample}\n");
        }
        finally { Volatile.Write(ref _sampling, 0); }
    }

    public void Dispose() => Interlocked.Exchange(ref _timer, null)?.Dispose();

    private struct Timing
    {
        public int Count;
        public double Total;
        public double Max;

        public void Add(double elapsed)
        {
            Count++;
            Total += elapsed;
            Max = Math.Max(Max, elapsed);
        }
    }
}
