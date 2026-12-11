using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class HostLaunchBrokerTests : IDisposable
{
    private const string Room = "TEAM01";
    private const string FirstUid = "100000001";
    private const string SecondUid = "100000002";
    private const string ThirdUid = "100000003";
    private static readonly IReadOnlySet<string> NobodyOnline = new HashSet<string>();
    private static readonly HostLaunchActionInfo FirstAction = new("00000000000000000000000000000001", "First holder");
    private static readonly HostLaunchActionInfo SecondAction = new("00000000000000000000000000000002", "Second holder");
    private static readonly HostLaunchActionInfo ThirdAction = new("00000000000000000000000000000003", "Third holder");
    private static readonly HostLaunchActionInfo[] Actions = [FirstAction, SecondAction, ThirdAction];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bgi-host-launch-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new();
    private readonly HostLaunchBroker _broker;
    private string RegistryPath => Path.Combine(_root, "launchers.json");

    public HostLaunchBrokerTests() => _broker = new HostLaunchBroker(RegistryPath, _clock);

    [Fact]
    public void ManualStartAllWaitsUntilSixtySecondsBetweenStarts()
    {
        var device = Pair();
        string[] holders = [FirstUid, SecondUid];
        Configure(automatic: false, Bind(FirstUid, device, FirstAction), Bind(SecondUid, device, SecondAction));
        _broker.StartHolders(Room, holders, NobodyOnline, uid: null);
        var first = TakeJob(device, FirstAction);
        Assert.False(first.Pacing!.Bypass);
        Assert.Null(PollJob(device, new(first.RequestId, Started: true)));
        var nextStart = _clock.GetUtcNow().AddSeconds(60);

        _clock.AdvanceSeconds(59);
        Assert.Null(PollJob(device));
        var waiting = Assert.Single(_broker.View(Room, holders, NobodyOnline).Rows!, row => row.Uid == SecondUid);
        Assert.Equal("queued", waiting.Status);
        Assert.Equal(nextStart, waiting.EarliestStart);

        _clock.AdvanceSeconds(1);
        var second = TakeJob(device, SecondAction);
        Assert.NotEqual(first.RequestId, second.RequestId);
    }

    [Fact]
    public void DifferentDevicesCanStartAtTheSameTime()
    {
        var firstDevice = Pair("Host A");
        var secondDevice = Pair("Host B");
        string[] holders = [FirstUid, SecondUid];
        Configure(automatic: false, Bind(FirstUid, firstDevice, FirstAction), Bind(SecondUid, secondDevice, SecondAction));
        _broker.StartHolders(Room, holders, NobodyOnline, uid: null);

        TakeJob(firstDevice, FirstAction);
        TakeJob(secondDevice, SecondAction);
    }

    [Fact]
    public void ManualSingleHolderBypassesSpacingWhileAutomaticQueueStillWaits()
    {
        var device = Pair();
        string[] holders = [FirstUid, SecondUid, ThirdUid];
        Configure(automatic: true, Bind(FirstUid, device, FirstAction), Bind(SecondUid, device, SecondAction),
            Bind(ThirdUid, device, ThirdAction));
        _broker.Observe(Room, holders, NobodyOnline, hasMain: true, seedAutomatic: true);
        var first = TakeJob(device, FirstAction);
        Assert.Null(PollJob(device, new(first.RequestId, Started: true)));

        _clock.AdvanceSeconds(1);
        _broker.StartHolders(Room, holders, NobodyOnline, ThirdUid);
        var manual = TakeJob(device, ThirdAction);
        Assert.True(manual.Pacing!.Bypass);
        Assert.Null(PollJob(device, new(manual.RequestId, Started: true)));

        _clock.AdvanceSeconds(59);
        Assert.Null(PollJob(device));
        _clock.AdvanceSeconds(1);
        Assert.False(TakeJob(device, SecondAction).Pacing!.Bypass);
    }

    [Fact]
    public void AnotherCallerCanDispatchUnpacedWorkDuringPurchaseSpacing()
    {
        var device = Pair();
        string[] holders = [FirstUid, SecondUid];
        Configure(automatic: false, Bind(FirstUid, device, FirstAction), Bind(SecondUid, device, SecondAction));
        _broker.StartHolders(Room, holders, NobodyOnline, uid: null);
        var first = TakeJob(device, FirstAction);
        Assert.Null(PollJob(device, new(first.RequestId, Started: true)));
        _broker.Enqueue(Room, "separate-feature", [new("opaque-target", device.DeviceId, ThirdAction.Id)], manual: false);
        var unrelated = TakeJob(device, ThirdAction);
        Assert.Null(unrelated.Pacing);
        Assert.Null(PollJob(device, new(unrelated.RequestId, Started: true)));
    }

    [Fact]
    public void TransientFailureCanRetryOnlyOnce()
    {
        var device = Pair();
        string[] holders = [FirstUid];
        Configure(automatic: true, Bind(FirstUid, device, FirstAction));
        _broker.Observe(Room, holders, NobodyOnline, hasMain: true, seedAutomatic: true);
        var first = TakeJob(device, FirstAction);
        // A confirmed failure did not launch anything, so it need not consume a minute.
        var retry = Assert.IsType<HostLaunchJob>(PollJob(device, new(first.RequestId, Started: false, Retryable: true)));
        Assert.NotEqual(first.RequestId, retry.RequestId);
        Assert.Null(PollJob(device, new(retry.RequestId, Started: false, Retryable: true)));

        _clock.AdvanceSeconds(60);
        Assert.Null(PollJob(device));
        var row = Assert.Single(_broker.View(Room, holders, NobodyOnline).Rows!);
        Assert.Equal("failed", row.Status);
        Assert.Null(row.EarliestStart);
    }

    [Fact]
    public void InvalidCredentialsCannotPollForQueuedWork()
    {
        var device = Pair();
        string[] holders = [FirstUid];
        Configure(automatic: false, Bind(FirstUid, device, FirstAction));
        _broker.StartHolders(Room, holders, NobodyOnline, FirstUid);
        var wrongToken = (device.Token[0] == '0' ? "1" : "0") + device.Token[1..];
        var poll = new HostLaunchPoll(Actions, Receipt: null, CanStart: true);

        Assert.Null(_broker.Poll(device.DeviceId, wrongToken, poll));
        Assert.Null(_broker.Poll(Guid.Empty.ToString("N"), device.Token, poll));
        Assert.False(Assert.Single(_broker.View(Room, holders, NobodyOnline).Devices!).Online);
        TakeJob(device, FirstAction);
    }

    [Fact]
    public void HolderComingOnlinePreventsRepeatDispatchAndRetry()
    {
        var device = Pair();
        string[] holders = [FirstUid];
        Configure(automatic: true, Bind(FirstUid, device, FirstAction));
        _broker.Observe(Room, holders, NobodyOnline, hasMain: true, seedAutomatic: true);
        var first = TakeJob(device, FirstAction);

        var online = new HashSet<string> { FirstUid };
        _broker.Observe(Room, holders, online, hasMain: true, seedAutomatic: true);
        _broker.StartHolders(Room, holders, online, FirstUid);
        Assert.Null(PollJob(device, new(first.RequestId, Started: false, Retryable: true)));

        _clock.AdvanceSeconds(60);
        Assert.Null(PollJob(device));
        var row = Assert.Single(_broker.View(Room, holders, online).Rows!);
        Assert.Equal("online", row.Status);
        Assert.Null(row.EarliestStart);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AutostartCancellationRemovesQueuedWorkAndPreventsRetry(bool automatic, bool hasMain)
    {
        var device = Pair();
        string[] holders = [FirstUid, SecondUid];
        var firstBinding = Bind(FirstUid, device, FirstAction);
        var secondBinding = Bind(SecondUid, device, SecondAction);
        Configure(automatic: true, firstBinding, secondBinding);
        _broker.Observe(Room, holders, NobodyOnline, hasMain: true, seedAutomatic: true);
        var dispatched = Assert.IsType<HostLaunchJob>(PollJob(device));
        Assert.Single(_broker.View(Room, holders, NobodyOnline).Rows!, row => row.Status == "queued");

        Configure(automatic, firstBinding, secondBinding);
        _broker.Observe(Room, holders, NobodyOnline, hasMain, seedAutomatic: false);
        Assert.DoesNotContain(_broker.View(Room, holders, NobodyOnline).Rows!, row => row.Status == "queued");

        Assert.Null(PollJob(device, new(dispatched.RequestId, Started: false, Retryable: true)));
        var rows = _broker.View(Room, holders, NobodyOnline).Rows!;
        Assert.DoesNotContain(rows, row => row.Status == "queued" || row.EarliestStart is not null);
        _clock.AdvanceSeconds(60);
        Assert.Null(PollJob(device));
    }

    [Fact]
    public void PairingAndBindingsSurviveBrokerRestart()
    {
        var device = Pair("Saved host");
        string[] holders = [FirstUid];
        var binding = Bind(FirstUid, device, FirstAction);
        Configure(automatic: true, binding);

        var restarted = new HostLaunchBroker(RegistryPath, _clock);
        var room = restarted.View(Room, holders, NobodyOnline);
        var settings = Assert.IsType<HolderLaunchSettings>(room.Settings);
        Assert.True(settings.Automatic);
        Assert.Equal(binding, Assert.Single(settings.Bindings));
        var restoredDevice = Assert.Single(room.Devices!);
        Assert.Equal(device.DeviceId, restoredDevice.Id);
        Assert.Equal("Saved host", restoredDevice.Name);

        restarted.Observe(Room, holders, NobodyOnline, hasMain: true, seedAutomatic: true);
        var next = Assert.IsType<HostLaunchNext>(restarted.Poll(device.DeviceId, device.Token, new([FirstAction], null, true)));
        Assert.Equal(FirstAction.Id, Assert.IsType<HostLaunchJob>(next.Job).ActionId);
    }

    private HostLaunchPairReply Pair(string name = "Host") =>
        Assert.IsType<HostLaunchPairReply>(_broker.Pair(new(_broker.MakePairCode(Room), name)));

    private static HolderLaunchBinding Bind(string uid, HostLaunchPairReply device, HostLaunchActionInfo action) =>
        new(uid, device.DeviceId, action.Id);

    private void Configure(bool automatic, params HolderLaunchBinding[] bindings) =>
        Assert.True(_broker.SetSettings(Room, new(automatic, bindings), bindings.Select(binding => binding.Uid).ToArray()));

    private HostLaunchJob? PollJob(HostLaunchPairReply device, HostLaunchReceipt? receipt = null)
    {
        var reply = Assert.IsType<HostLaunchNext>(_broker.Poll(device.DeviceId, device.Token, new(Actions, receipt, CanStart: true)));
        return reply.Job;
    }

    private HostLaunchJob TakeJob(HostLaunchPairReply device, HostLaunchActionInfo action)
    {
        var job = Assert.IsType<HostLaunchJob>(PollJob(device));
        Assert.Equal(action.Id, job.ActionId);
        return job;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void AdvanceSeconds(int seconds) => _now = _now.AddSeconds(seconds);
    }
}
