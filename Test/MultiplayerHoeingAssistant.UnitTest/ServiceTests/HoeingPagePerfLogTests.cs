using MultiplayerHoeingAssistant.Helpers;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class HoeingPagePerfLogTests
{
    [Fact]
    public void LaunchArgumentIsOptInAndDoesNotMatchPrefixes()
    {
        Assert.False(HoeingPagePerfLog.IsRequested([]));
        Assert.False(HoeingPagePerfLog.IsRequested(["--manual-start", "--hoeing-perf-log-later"]));
        Assert.True(HoeingPagePerfLog.IsRequested(["--manual-start", "--HOEING-PERF-LOG"]));
    }

    [Fact]
    public void SampleAggregatesWorkAndResetsCountersButRetainsViewAndCardCounts()
    {
        var clock = new TestClock();
        using var log = new HoeingPagePerfLog(clock, TimeSpan.Zero);
        log.SetView("hoeing", "all");
        var memberStart = log.Timestamp();
        clock.Advance(20);
        log.RecordMemberUpdate(memberStart, full: true, upserts: 4, removals: 0);
        memberStart = log.Timestamp();
        clock.Advance(5);
        log.RecordMemberUpdate(memberStart, full: false, upserts: 1, removals: 2);
        log.RecordSpectatorChange();
        var rebuildStart = log.Timestamp();
        clock.Advance(10);
        log.RecordRebuild(rebuildStart, cards: 6, spectators: 2);
        clock.Advance(9_965);
        var cpuTime = TimeSpan.FromSeconds(Environment.ProcessorCount);
        var sample = log.CaptureSample(cpuTime);

        Assert.Contains("windowMs=10000 cpuPct=10.0 page=hoeing roomView=all hoeingPageMs=10000 viewChanges=1 cards=6 spectatorSessions=2", sample);
        Assert.Contains("fullUpdates=1 deltaUpdates=1 upserts=5 explicitRemovals=2 spectatorChanges=1", sample);
        Assert.Contains("memberUiMs=25.0 memberUiMaxMs=20.0 rebuilds=1 rebuildMs=10.0 rebuildMaxMs=10.0", sample);

        clock.Advance(4_000);
        log.SetView("Settings", "all");
        clock.Advance(6_000);
        sample = log.CaptureSample(cpuTime);
        Assert.Contains("windowMs=10000 cpuPct=0.0 page=Settings roomView=all hoeingPageMs=4000 viewChanges=1 cards=6 spectatorSessions=2", sample);
        Assert.Contains("fullUpdates=0 deltaUpdates=0 upserts=0 explicitRemovals=0 spectatorChanges=0", sample);
        Assert.Contains("memberUiMs=0.0 memberUiMaxMs=0.0 rebuilds=0 rebuildMs=0.0 rebuildMaxMs=0.0", sample);
    }

    [Fact]
    public void MissingCpuReadingDoesNotAppearAsZeroUsage()
    {
        var clock = new TestClock();
        using var log = new HoeingPagePerfLog(clock, TimeSpan.Zero);
        clock.Advance(10_000);
        Assert.Contains("cpuPct=unknown", log.CaptureSample(null));
        clock.Advance(10_000);
        Assert.Contains("cpuPct=unknown", log.CaptureSample(TimeSpan.FromSeconds(1)));
        clock.Advance(10_000);
        Assert.Contains("cpuPct=0.0", log.CaptureSample(TimeSpan.FromSeconds(1)));
    }

    private sealed class TestClock : TimeProvider
    {
        private long _milliseconds;
        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => _milliseconds;
        public void Advance(long milliseconds) => _milliseconds += milliseconds;
    }
}
