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
    private const string MainUid = "100000004";
    private static readonly string[] PurchaseHolders = [FirstUid, SecondUid, ThirdUid];
    private static readonly IReadOnlySet<string> MainOnline = new HashSet<string> { MainUid };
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
    public void LogTransferRequiresSharingAndOriginalConnectionAndNeverPreemptsStart()
    {
        var device = Pair();
        Configure(false, Bind(FirstUid, device, FirstAction));
        const string day = "2026-01-01";
        HostLaunchNext Poll(bool? share) => _broker.Poll(device.DeviceId, device.Token,
            new(Actions, null, true, ShareLogs: share, LogFiles: [new(day, 20)]))!;
        System.Text.Json.JsonElement Call(string action, string version = "", string viewer = "first") =>
            System.Text.Json.JsonSerializer.SerializeToElement(_broker.ReadLog(Room, viewer, device.DeviceId, action, day, version, 0, false));
        Assert.Null(Poll(null).LogRequest);
        Assert.True(Call("hostOpen").TryGetProperty("error", out _));
        Poll(true);
        var id = Call("hostOpen").GetProperty("version").GetString()!;
        _broker.StartHolders(Room, [FirstUid], NobodyOnline, FirstUid);
        var launch = Poll(true);
        Assert.NotNull(launch.Job);
        Assert.Null(launch.LogRequest);
        Assert.Equal(id, Poll(true).LogRequest?.Id);
        Assert.False(_broker.ReceiveLog(device.DeviceId, device.Token, new(id, 1, "YQ==", true), false));
        Assert.False(_broker.ReceiveLog(device.DeviceId, device.Token, new(id, 0, "YQ==", false), false));
        Assert.True(Call("hostCancel", id, "other").TryGetProperty("error", out _));
        Assert.True(Call("hostRead", id).GetProperty("pending").GetBoolean());
        Assert.True(Call("hostCancel", id).GetProperty("cancelled").GetBoolean());
        Assert.False(_broker.ReceiveLog(device.DeviceId, device.Token, new(id, 0, "YQ==", true), false));
        var expired = Call("hostOpen").GetProperty("version").GetString()!;
        _clock.AdvanceSeconds(61);
        Assert.Null(Poll(true).LogRequest);
        Assert.True(Call("hostRead", expired).TryGetProperty("error", out _));
        var revoked = Call("hostOpen").GetProperty("version").GetString()!;
        Assert.Null(Poll(false).LogRequest);
        Assert.True(Call("hostRead", revoked).TryGetProperty("error", out _));
        Assert.Empty(Assert.Single(_broker.ListLogs(Room, false).Devices).Files);
    }

    [Fact]
    public void AbsenceDecisionAndReceiptAreLoggedOnlyInOwningRoom()
    {
        var store = new RoomLogStore();
        using var provider = new RoomLogProvider(store);
        using var factory = new Microsoft.Extensions.Logging.LoggerFactory([provider]);
        var broker = new HostLaunchBroker(RegistryPath, _clock, new Microsoft.Extensions.Logging.Logger<HostLaunchBroker>(factory));
        var device = broker.Pair(new(broker.MakePairCode(Room), "host"))!;
        Assert.True(broker.SetSettings(Room, new(false, [Bind(FirstUid, device, FirstAction)], Rules: [new("absent", "stop")]), PurchaseHolders));
        broker.Evaluate(Room, PurchaseHolders, [MainUid], MainOnline, NobodyOnline);
        var onlyHolder = new HashSet<string> { FirstUid };
        broker.Evaluate(Room, PurchaseHolders, [MainUid], onlyHolder, NobodyOnline);
        var instruction = broker.InstructionFor(Room, FirstUid, false)!;
        Assert.True(broker.Report(Room, FirstUid, instruction.Id, "stopped"));
        var messages = store.Read(Room).Select(e => e.Message).ToArray();
        Assert.Contains(messages, m => m.Contains("全部离房"));
        Assert.Contains(messages, m => m.Contains("生成下线请求") && m.Contains(instruction.Id));
        Assert.Contains(messages, m => m.Contains("助手回执") && m.Contains("stopped"));
        Assert.DoesNotContain(messages, m => m.Contains(device.Token));
        Assert.Empty(store.Read("TEAM02"));
        broker.Evaluate(Room, PurchaseHolders, [MainUid], onlyHolder, NobodyOnline);
        Assert.Equal(messages.Length, store.Read(Room).Count);
    }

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

    [Fact]
    public void StartAllSkipsStartedHolderUntilExplicitSingleRestart()
    {
        var device = Pair();
        Configure(automatic: false, Bind(FirstUid, device, FirstAction), Bind(SecondUid, device, SecondAction));
        _broker.StartHolders(Room, PurchaseHolders, MainOnline, FirstUid);
        var first = TakeJob(device, FirstAction);
        Assert.Null(PollJob(device, new(first.RequestId, Started: true)));

        _broker.StartHolders(Room, PurchaseHolders, MainOnline, uid: null);
        var rows = _broker.View(Room, PurchaseHolders, MainOnline).Rows!;
        Assert.Equal("started", Assert.Single(rows, row => row.Uid == FirstUid).Status);
        _clock.AdvanceSeconds(59);
        Assert.Null(PollJob(device));
        _clock.AdvanceSeconds(1);
        var second = TakeJob(device, SecondAction);
        Assert.False(second.Pacing!.Bypass);
        Assert.Null(PollJob(device, new(second.RequestId, Started: true)));

        _broker.StartHolders(Room, PurchaseHolders, MainOnline, FirstUid);
        var restart = TakeJob(device, FirstAction);
        Assert.True(restart.Pacing!.Bypass);
        Assert.NotEqual(first.RequestId, restart.RequestId);
    }

    [Fact]
    public void PausingDuringDispatchDefersWithoutConsumingSpacingOrRetry()
    {
        var device = QueueAutomaticHolder();
        var dispatched = TakeJob(device, FirstAction);
        PollPaused(device, new(dispatched.RequestId, Started: false, Deferred: true));
        var paused = Assert.Single(_broker.View(Room, PurchaseHolders, MainOnline).Devices!);
        Assert.True(paused.Online);
        Assert.True(paused.Paused);

        var resumed = TakeJob(device, FirstAction);
        Assert.False(Assert.Single(_broker.View(Room, PurchaseHolders, MainOnline).Devices!).Paused);
        var retry = Assert.IsType<HostLaunchJob>(PollJob(device, new(resumed.RequestId, Started: false, Retryable: true)));
        Assert.Equal(FirstAction.Id, retry.ActionId);
        Assert.Null(PollJob(device, new(retry.RequestId, Started: false, Retryable: true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndispatchedAutomaticLaunchSurvivesElevenMinutesOfflineOrPaused(bool paused)
    {
        var device = QueueAutomaticHolder();
        for (var elapsed = 0; elapsed < 11 * 60; elapsed += 10)
        {
            if (paused) PollPaused(device);
            _clock.AdvanceSeconds(10);
        }

        _broker.Observe(Room, PurchaseHolders, MainOnline, hasMain: true, seedAutomatic: false);
        TakeJob(device, FirstAction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LongPendingAutomaticLaunchIsDroppedWhenMainLeavesOrHolderComesOnline(bool mainLeft)
    {
        var device = QueueAutomaticHolder();
        _clock.AdvanceSeconds(11 * 60);
        var online = mainLeft ? NobodyOnline : new HashSet<string> { MainUid, FirstUid };
        _broker.Observe(Room, PurchaseHolders, online, hasMain: !mainLeft, seedAutomatic: false);
        Assert.Null(PollJob(device));
    }

    [Fact]
    public void FreshSingleStartSurvivesEndOfLongAutomaticDemand()
    {
        var device = QueueAutomaticHolder();
        _clock.AdvanceSeconds(11 * 60);
        _broker.StartHolders(Room, PurchaseHolders, MainOnline, FirstUid);
        _broker.Observe(Room, PurchaseHolders, NobodyOnline, hasMain: false, seedAutomatic: false);

        Assert.True(TakeJob(device, FirstAction).Pacing!.Bypass);
    }

    [Fact]
    public void ExpiredSingleStartLeavesAutomaticDemandWithNormalSpacing()
    {
        var device = QueueAutomaticHolder();
        _broker.StartHolders(Room, PurchaseHolders, MainOnline, FirstUid);
        _clock.AdvanceSeconds(11 * 60);
        _broker.Observe(Room, PurchaseHolders, MainOnline, hasMain: true, seedAutomatic: false);

        Assert.False(TakeJob(device, FirstAction).Pacing!.Bypass);
    }

    [Fact]
    public void StandaloneManualLaunchStillExpiresWhileDeviceIsOffline()
    {
        var device = Pair();
        Configure(automatic: false, Bind(FirstUid, device, FirstAction));
        _broker.StartHolders(Room, PurchaseHolders, MainOnline, FirstUid);
        _clock.AdvanceSeconds(11 * 60);

        Assert.Null(PollJob(device));
        var rows = _broker.View(Room, PurchaseHolders, MainOnline).Rows!;
        Assert.Equal("expired", Assert.Single(rows, row => row.Uid == FirstUid).Status);
    }

    [Fact]
    public void RemovingOnePairPreservesTheOtherRoomAndRejectsOldPolls()
    {
        var first = Pair();
        var second = _broker.Pair(new(_broker.MakePairCode("22222:separate"), "Host"))!;
        Assert.Equal("22222", second.RoomCode);
        Configure(false, Bind(FirstUid, first, FirstAction));
        Assert.True(_broker.SetSettings("22222:separate", new(false, [Bind(FirstUid, second, FirstAction)]), [FirstUid]));
        Assert.False(_broker.Unpair(first.DeviceId, second.Token));
        Assert.True(_broker.Unpair(first.DeviceId, first.Token));
        var restarted = new HostLaunchBroker(RegistryPath, _clock);
        Assert.Null(restarted.Poll(first.DeviceId, first.Token, new(Actions, null, true)));
        Assert.Empty(restarted.ReadSettings(Room).Bindings);
        Assert.Single(restarted.ReadSettings("22222:separate").Bindings);
        Assert.Equal(second.RoomCode, restarted.Poll(second.DeviceId, second.Token, new(Actions, null, true))!.RoomCode);
    }

    [Fact]
    public void ConfiguredIntervalAndDeviceManagementAbilityAreIndependent()
    {
        var device = Pair();
        var settings = new HolderLaunchSettings(true, [Bind(FirstUid, device, FirstAction), Bind(SecondUid, device, SecondAction)], IntervalSeconds: 15);
        Assert.True(_broker.SetSettings(Room, settings, PurchaseHolders));
        _broker.StartHolders(Room, PurchaseHolders, MainOnline, null);
        var job = TakeJob(device, FirstAction);
        Assert.Equal(15, job.Pacing!.IntervalSeconds);
        Assert.Equal(FirstUid, job.Uid);
        Assert.False(Assert.Single(_broker.View(Room, PurchaseHolders, MainOnline).Devices!).SupportsManagement);
        Assert.Null(_broker.Poll(device.DeviceId, device.Token, new(Actions, new(job.RequestId, true), true, SupportsManagement: true))!.Job);
        Assert.True(Assert.Single(_broker.View(Room, PurchaseHolders, MainOnline).Devices!).SupportsManagement);
        _clock.AdvanceSeconds(14);
        Assert.Null(PollJob(device));
        _clock.AdvanceSeconds(1);
        TakeJob(device, SecondAction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CloseRequiresCurrentOwnerAndCapableDevice(bool updated)
    {
        var device = Pair();
        var action = FirstAction with { Uid = FirstUid, CloseKind = "custom" };
        var settings = new HolderLaunchSettings(true, [Bind(FirstUid, device, action)], StopMode: "session");
        Assert.True(_broker.SetSettings(Room, settings, PurchaseHolders));
        HostLaunchJob? Receive(bool modern, HostLaunchReceipt? receipt = null) => _broker.Poll(device.DeviceId,
            device.Token, new([action], receipt, true, SupportsManagement: modern))!.Job;
        _broker.Request(Room, [FirstUid], NobodyOnline, "start", false, true);
        var start = Assert.IsType<HostLaunchJob>(Receive(true));
        Assert.Null(Receive(true, new(start.RequestId, true)));
        var original = _broker.InstructionFor(Room, FirstUid, true)!;
        Assert.True(_broker.Report(Room, FirstUid, original.Id, "ready"));
        _broker.Request(Room, [FirstUid], new HashSet<string> { FirstUid }, "stop", false, true);
        var stop = _broker.InstructionFor(Room, FirstUid, false)!;
        Assert.Null(_broker.InstructionFor(Room, FirstUid, true));
        Assert.False(_broker.Report(Room, FirstUid, original.Id, "stopped"));
        Assert.True(_broker.Report(Room, FirstUid, stop.Id, "stopped"));
        Assert.Null(Receive(true)); // 助手尚未退出，不得仅凭收尾回执就发起关闭。
        _broker.Reconcile(Room, PurchaseHolders, NobodyOnline, NobodyOnline, NobodyOnline, false);
        Assert.Null(Receive(false)); // 老启动器会把收到的任何作业当成启动。
        if (!updated)
        {
            _broker.Request(Room, [FirstUid], NobodyOnline, "start", false, true);
            Assert.Equal("start", Receive(true)!.Operation);
            Assert.False(_broker.Report(Room, FirstUid, stop.Id, "stopped"));
            return;
        }
        var close = Assert.IsType<HostLaunchJob>(Receive(true));
        Assert.Equal("close", close.Operation);
        Assert.Equal(start.LeaseId, close.LeaseId);
        Assert.Null(Receive(true, new(close.RequestId, true, Result: "closeSent")));
        Assert.Equal("closeSent", _broker.ManagedView(Room, PurchaseHolders, NobodyOnline, NobodyOnline, false).Rows![0].Status);
        _broker.Request(Room, [FirstUid], NobodyOnline, "start", true, false);
        Assert.Null(Receive(true));
    }

    [Fact]
    public void RestartAndLateReceiptsCannotReplayDispatchedStartOrFollowAHolderIntoAnotherRoom()
    {
        var device = Pair();
        Configure(true, Bind(FirstUid, device, FirstAction));
        _broker.Request(Room, [FirstUid], NobodyOnline, "start", false, true);
        var job = TakeJob(device, FirstAction);
        var restarted = new HostLaunchBroker(RegistryPath, _clock);
        restarted.Reconcile(Room, PurchaseHolders, NobodyOnline, NobodyOnline, NobodyOnline, false);
        Assert.Null(restarted.Poll(device.DeviceId, device.Token, new(Actions, null, true))!.Job);
        restarted.Request(Room, [FirstUid], MainOnline, "stop", false, true);
        var stop = restarted.InstructionFor(Room, FirstUid, false)!;
        restarted.Reconcile(Room, PurchaseHolders, NobodyOnline, new HashSet<string> { FirstUid }, NobodyOnline, false);
        Assert.Null(restarted.InstructionFor(Room, FirstUid, false));
        Assert.False(restarted.Report(Room, FirstUid, stop.Id, "stopped"));
        Assert.Null(restarted.Poll(device.DeviceId, device.Token, new(Actions, new(job.RequestId, true), true))!.Job);
    }

    [Fact]
    public void BeijingScheduleWorksWithoutPlayersAndDoesNotReplayAfterRestart()
    {
        var device = Pair();
        var rule = new HolderRule("time", "start", Time: "08:01", Days: 8); // 2026-01-01 是周四
        var settings = new HolderLaunchSettings(true, [Bind(FirstUid, device, FirstAction)], Rules: [rule]);
        Assert.True(_broker.SetSettings(Room, settings, PurchaseHolders));
        void Tick(HostLaunchBroker broker) => broker.Evaluate(Room, PurchaseHolders, [MainUid], NobodyOnline, NobodyOnline);
        Tick(_broker);
        Assert.Null(PollJob(device));
        _clock.AdvanceSeconds(60);
        Tick(_broker);
        var job = TakeJob(device, FirstAction);
        Assert.False(job.Pacing!.Bypass);
        Assert.Null(PollJob(device, new(job.RequestId, true)));
        var restarted = new HostLaunchBroker(RegistryPath, _clock);
        Tick(restarted);
        Assert.Null(restarted.Poll(device.DeviceId, device.Token, new(Actions, null, true))!.Job);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("dragon")]
    [InlineData("workflow")]
    public void NamedTaskMatchesOnlySelectedMemberAndSuccessOnce(string kind)
    {
        var device = Pair();
        var rule = new HolderRule("taskSuccess", "start", [MainUid], TaskType: kind, TaskName: "准备", Targets: [FirstUid]);
        Assert.True(_broker.SetSettings(Room, new(true, [Bind(FirstUid, device, FirstAction), Bind(SecondUid, device, SecondAction)], Rules: [rule]), PurchaseHolders));
        void Event(string who, string phase) => _broker.Evaluate(Room, PurchaseHolders, [MainUid], MainOnline, NobodyOnline,
            new(kind, "准备", "run-1", phase), [who]);
        Event("12345", "success");
        Event(MainUid, "failed");
        Assert.Null(PollJob(device));
        Event(MainUid, "success");
        var job = TakeJob(device, FirstAction);
        Assert.Null(PollJob(device, new(job.RequestId, true)));
        _clock.AdvanceSeconds(300);
        Event(MainUid, "success");
        Assert.Null(PollJob(device));
    }

    [Fact]
    public void DelayedBatchStopIsScopedToOriginalRunAndReconnectCancelsAbsenceTimer()
    {
        var device = Pair();
        var online = new HashSet<string> { MainUid, FirstUid };
        var alone = new HashSet<string> { FirstUid };
        HolderRule[] rules = [new("batch", "stop", Minutes: 2), new("absent", "stop", Minutes: 3)];
        Assert.True(_broker.SetSettings(Room, new(false, [Bind(FirstUid, device, FirstAction)], Rules: rules), PurchaseHolders));
        void Tick(IReadOnlySet<string> present) => _broker.Evaluate(Room, PurchaseHolders, [MainUid], present, NobodyOnline);
        Tick(online);
        _broker.Evaluate(Room, PurchaseHolders, [MainUid], online, NobodyOnline, new("purchase", "狗粮团购", "original", "success"), [MainUid], true);
        Tick(alone);
        _clock.AdvanceSeconds(90);
        _broker.Request(Room, [FirstUid], online, "start", false, true);
        var start = _broker.InstructionFor(Room, FirstUid, false)!;
        Assert.True(_broker.Report(Room, FirstUid, start.Id, "ready"));
        Tick(online);
        _clock.AdvanceSeconds(100);
        Tick(online);
        Assert.Null(_broker.InstructionFor(Room, FirstUid, false));
        Tick(alone);
        _clock.AdvanceSeconds(180);
        Tick(alone);
        var stop = _broker.InstructionFor(Room, FirstUid, false)!;
        Assert.True(stop.Automatic && stop.WaitForIdle);
        Assert.Equal("stop", stop.Operation);
        Assert.True(_broker.Report(Room, FirstUid, stop.Id, "busy"));
        _broker.Request(Room, [FirstUid], alone, "cancelStop", false, true);
        Assert.False(_broker.Report(Room, FirstUid, stop.Id, "stopped"));
        Assert.Null(_broker.InstructionFor(Room, FirstUid, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConnectionAloneNeverFulfilsAReadyWaitEvenAfterTenMinutes(bool hoeing)
    {
        var device = Pair();
        Configure(false, Bind(FirstUid, device, FirstAction));
        var connected = new HashSet<string> { FirstUid };
        _broker.Request(Room, [FirstUid], connected, "start", false, true);
        HolderLaunchRow Read() => _broker.ManagedView(Room, [FirstUid], connected, NobodyOnline, hoeing).Rows!.Single();
        Assert.False(Read().Ready);
        _clock.AdvanceSeconds(601);
        _broker.Reconcile(Room, [FirstUid], connected, NobodyOnline, NobodyOnline, false);
        Assert.False(Read().Ready);
        Assert.Equal("notOnline", Read().Status);
    }

    [Fact]
    public void OtherRoomsAutomationCannotSupersedePendingManualStop()
    {
        var device = Pair();
        var second = _broker.Pair(new(_broker.MakePairCode("22222:separate"), "同一宿主"))!;
        Configure(true, Bind(FirstUid, device, FirstAction));
        Assert.True(_broker.SetSettings("22222:separate", new(true, [Bind(FirstUid, second, FirstAction)]), [FirstUid]));
        _broker.Request(Room, [FirstUid], new HashSet<string> { FirstUid }, "stop", false, true);
        var stop = _broker.InstructionFor(Room, FirstUid, false);
        Assert.NotNull(stop);
        _broker.Request("22222:separate", [FirstUid], NobodyOnline, "start", true, false, newCycle: true);
        Assert.Equal(stop, _broker.InstructionFor(Room, FirstUid, false));
        Assert.Null(PollJob(second));
    }

    [Fact]
    public void ANewTaskRunCanStartAfterAutomaticStopAndManualStartResetsUptime()
    {
        var device = Pair();
        var settings = new HolderLaunchSettings(true, [Bind(FirstUid, device, FirstAction)], Rules:
            [new("taskStart", "start", TaskType: "group"), new("uptime", "stop", Minutes: 1)]);
        Assert.True(_broker.SetSettings(Room, settings, PurchaseHolders));
        var connected = new HashSet<string> { FirstUid };
        void ManualStart()
        {
            _broker.Request(Room, [FirstUid], connected, "start", false, true);
            var current = _broker.InstructionFor(Room, FirstUid, false)!;
            Assert.True(_broker.Report(Room, FirstUid, current.Id, "ready"));
        }
        ManualStart();
        _clock.AdvanceSeconds(61);
        _broker.Evaluate(Room, PurchaseHolders, [MainUid], connected, NobodyOnline);
        var pending = _broker.InstructionFor(Room, FirstUid, false)!;
        Assert.Equal("stop", pending.Operation);
        ManualStart();
        _broker.Evaluate(Room, PurchaseHolders, [MainUid], connected, NobodyOnline);
        Assert.Null(_broker.InstructionFor(Room, FirstUid, false));
        _clock.AdvanceSeconds(61);
        _broker.Evaluate(Room, PurchaseHolders, [MainUid], connected, NobodyOnline);
        var stop = _broker.InstructionFor(Room, FirstUid, false)!;
        Assert.True(_broker.Report(Room, FirstUid, stop.Id, "stopped"));
        _broker.Evaluate(Room, PurchaseHolders, [MainUid], NobodyOnline, NobodyOnline, new("group", "准备", "run-2", "start"), [MainUid]);
        TakeJob(device, FirstAction);
    }

    [Fact]
    public void DisabledRulesAreRetainedAndNeverPerformOrReplayPendingStops()
    {
        var device = Pair();
        var online = new HashSet<string> { FirstUid, MainUid };
        HolderRule[] rules = [new("batch", "stop", Minutes: 2), new("taskSuccess", "stop", TaskType: "group")];
        var settings = new HolderLaunchSettings(false, [Bind(FirstUid, device, FirstAction)], Rules: rules, DisabledRules: [1]);
        Assert.True(_broker.SetSettings(Room, settings, PurchaseHolders));
        _broker.Evaluate(Room, PurchaseHolders, [MainUid], online, NobodyOnline, new("group", "准备", "g", "success"), [MainUid]);
        Assert.Null(_broker.InstructionFor(Room, FirstUid, false));
        _broker.Evaluate(Room, PurchaseHolders, [MainUid], online, NobodyOnline, new("purchase", "团购", "p", "success"), [MainUid], true);
        Assert.True(_broker.SetSettings(Room, settings with { AutoStop = false }, PurchaseHolders));
        var restarted = new HostLaunchBroker(RegistryPath, _clock);
        Assert.Equal(2, restarted.ReadSettings(Room).Rules!.Count);
        Assert.Empty(restarted.ReadSettings(Room).EffectiveRules()!);
        _clock.AdvanceSeconds(130);
        Assert.True(restarted.SetSettings(Room, settings, PurchaseHolders));
        restarted.Evaluate(Room, PurchaseHolders, [MainUid], online, NobodyOnline);
        Assert.Null(restarted.InstructionFor(Room, FirstUid, false));
    }

    [Fact]
    public void ManualCancelClearsTheCloseWaitingForAssistantExit()
    {
        var device = Pair();
        var action = FirstAction with { Uid = FirstUid, CloseKind = "custom" };
        var settings = new HolderLaunchSettings(false, [Bind(FirstUid, device, action)], StopMode: "session");
        Assert.True(_broker.SetSettings(Room, settings, PurchaseHolders));
        HostLaunchJob? Poll(HostLaunchReceipt? receipt = null) => _broker.Poll(device.DeviceId, device.Token,
            new([action], receipt, true, SupportsManagement: true))!.Job;
        _broker.Request(Room, [FirstUid], NobodyOnline, "start", false, true);
        var started = Assert.IsType<HostLaunchJob>(Poll());
        Assert.Null(Poll(new(started.RequestId, true)));
        var here = new HashSet<string> { FirstUid };
        _broker.Request(Room, [FirstUid], here, "stop", false, true);
        var instruction = _broker.InstructionFor(Room, FirstUid, false)!;
        Assert.True(_broker.Report(Room, FirstUid, instruction.Id, "stopped"));
        _broker.Request(Room, [FirstUid], here, "cancelStop", false, true);
        Assert.Equal("cancelled", _broker.ManagedView(Room, [FirstUid], here, NobodyOnline, false).Rows!.Single().Status);
        _broker.Reconcile(Room, PurchaseHolders, NobodyOnline, NobodyOnline, NobodyOnline, false);
        Assert.Null(Poll());
    }

    private HostLaunchPairReply QueueAutomaticHolder()
    {
        var device = Pair();
        Configure(automatic: true, Bind(FirstUid, device, FirstAction));
        Assert.Null(PollJob(device));
        _broker.Observe(Room, PurchaseHolders, MainOnline, hasMain: true, seedAutomatic: true);
        return device;
    }

    private void PollPaused(HostLaunchPairReply device, HostLaunchReceipt? receipt = null)
    {
        var reply = _broker.Poll(device.DeviceId, device.Token, new(Actions, receipt, CanStart: false));
        Assert.Null(Assert.IsType<HostLaunchNext>(reply).Job);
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
