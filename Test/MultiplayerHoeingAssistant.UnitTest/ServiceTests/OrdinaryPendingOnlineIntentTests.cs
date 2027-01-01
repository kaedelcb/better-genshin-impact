using System.Diagnostics;
using System.IO;
using System.Reflection;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class OrdinaryPendingOnlineIntentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ordinary-online-test-").FullName;
    private const string Target = "room/uid/instance";
    private static readonly BgiEpoch OriginalEpoch = new() { ProcessId = 17, StartTicksUtc = 25 };
    private static readonly BgiEpoch ReplacementEpoch = new() { ProcessId = 18, StartTicksUtc = 26 };
    private string RecordPath => Path.Combine(_root, "ordinary.json");
    private string GenerationPath => Path.Combine(_root, "generation.txt");
    private OrdinaryPendingOnlineStore Store => new(RecordPath);

    private OnlineIntentLifecycle Life(string target = Target, OrdinaryPendingOnlineStore? store = null)
    {
        var life = new OnlineIntentLifecycle(_ => { }, GenerationPath);
        life.LoadOrdinaryPending(store ?? Store, target, _root);
        return life;
    }

    private OrdinaryOnlineOrigin Origin(bool pot = false, long? timestamp = null)
    {
        var now = Stopwatch.GetTimestamp();
        var utc = DateTimeOffset.UtcNow;
        return new(Target, _root, pot, utc, timestamp ?? now,
            OrdinaryPendingOnlineIntent.ClockOrigin(now, utc.UtcDateTime.Ticks), OriginalEpoch, 3, null)
        { RoomInstanceId = "room-registration-1" };
    }

    private static void AssertOrigin(OrdinaryOnlineOrigin expected, OrdinaryOnlineOrigin actual)
    {
        Assert.Equal(expected with { Epoch = null }, actual with { Epoch = null });
        Assert.Equal(expected.Epoch?.ProcessId, actual.Epoch?.ProcessId);
        Assert.Equal(expected.Epoch?.StartTicksUtc, actual.Epoch?.StartTicksUtc);
    }

    [Theory]
    [InlineData(ControlRoomType.Hoeing)]
    [InlineData(ControlRoomType.Pot)]
    public void ActualBgiEdgeEntryPersistsAcceptedRequestBeforeAControlConnectionExists(string roomType)
    {
        Assert.True(AssistantDataDirectory.IsExplicit, "必须在隔离助手数据根验证实际入口");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var vm = new MainViewModel();
        var profile = new AssistantRoomProfile { Id = "fixture", RoomCode = "fixture-room", RoomType = roomType };
        var config = new AssistConfig
        {
            ServerUrl = "http://localhost:5000", PlayerUid = "100000001", ClientInstanceId = "fixture-" + Guid.NewGuid().ToString("N"),
            BgiPath = Path.Combine(_root, "BetterGI.exe"), RoomProfiles = [profile], ActiveRoomProfileId = profile.Id
        };
        typeof(MainViewModel).GetField("_config", flags)!.SetValue(vm, config);
        vm.RoomCode = profile.RoomCode;
        var life = Assert.IsType<OnlineIntentLifecycle>(typeof(MainViewModel).GetField("_intentLifecycle", flags)!.GetValue(vm));
        var target = Assert.IsType<string>(typeof(MainViewModel).GetMethod("OrdinaryOnlineTarget", flags)!.Invoke(vm, null));
        life.LoadOrdinaryPending(Store, target, _root);
        var issuedAt = DateTime.UtcNow;
        var timestamp = Stopwatch.GetTimestamp();

        typeof(MainViewModel).GetMethod("ApplyOnlineGenerationEdge", flags)!.Invoke(vm,
            [12, issuedAt, null, null, null, 3L, OriginalEpoch, timestamp]);

        var saved = Assert.IsType<OrdinaryPendingOnlineIntent>(Store.Load());
        Assert.Equal(OrdinaryOnlinePhase.WaitingDispatch, saved.Phase);
        Assert.Equal(12, saved.RawGeneration);
        Assert.Equal(timestamp, saved.Origin.IntentTimestamp);
        Assert.Equal(new DateTimeOffset(issuedAt), saved.Origin.RequestedAtUtc);
        Assert.Equal(roomType == ControlRoomType.Pot, saved.Origin.Pot);
        Assert.Equal(target, saved.Origin.Target);
        Assert.Equal(saved.Generation, life.ArmedOnlineGeneration);
        Assert.Null(saved.DispatchConnection);
    }

    [Fact]
    public void RestoresTheAcceptedRawEdgeWithoutInventingAnotherRegistrationNumber()
    {
        File.WriteAllText(GenerationPath, "30"); // local scheduled registrations may have advanced past BGI's raw counter
        var original = Life();
        var origin = Origin();
        Assert.Equal(OnlineEdgeResult.Accepted, original.ApplyEdge(21, DateTime.UtcNow, out var gen,
            null, null, origin.IntentTimestamp, ordinary: origin));
        Assert.Equal(31, gen);
        var saved = Assert.IsType<OrdinaryPendingOnlineIntent>(Store.Load());
        Assert.Equal(21, saved.RawGeneration);
        Assert.Equal(31, saved.Generation);
        AssertOrigin(origin, saved.Origin);
        Assert.Equal(OrdinaryOnlinePhase.WaitingDispatch, saved.Phase);
        Assert.Null(saved.DispatchConnection);

        var reopened = Life();
        Assert.Equal(OnlineIntentState.Idle, reopened.State); // disk read alone grants no execution authority
        Assert.Equal(OnlineEdgeResult.NoEdge, reopened.ApplyEdge(21, DateTime.UtcNow, out _, null, null, ordinary: origin));
        var pending = Assert.IsType<OrdinaryPendingOnlineIntent>(reopened.ReadOrdinaryPending());
        Assert.True(reopened.RestoreOrdinaryIntent(pending));
        Assert.True(reopened.TryGetReReportGen(out var report));
        Assert.Equal(gen, report);
        Assert.True(reopened.TryMarkOrdinaryDispatch(pending, "new-connection", "room-registration-1", "server-epoch", false, false));
        Assert.Equal(OrdinaryOnlinePhase.DispatchPossible, Store.Load()!.Phase);
        reopened.NoteReportDelivered(gen);
        Assert.Equal(OrdinaryOnlinePhase.Registered, Store.Load()!.Phase);
        AssertOrigin(origin, Store.Load()!.Origin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StopOrResetBeforeRearmIsDurableAndAStillFreshRawSignalCannotReturn(bool reset)
    {
        var life = Life();
        var origin = Origin();
        Assert.Equal(OnlineEdgeResult.Accepted, life.ApplyEdge(13, DateTime.UtcNow, out var gen,
            null, null, origin.IntentTimestamp, ordinary: origin));
        var reopened = Life();
        Assert.Equal(OnlineIntentState.Idle, reopened.State);
        if (reset) reopened.OnResetCleared(); else reopened.OnManualCleared();
        reopened.NoteReportDelivered(gen); // late ACK/failure from the previous process cannot cancel this tombstone
        reopened.NoteReportPending(gen);
        Assert.Equal(OrdinaryOnlinePhase.Withdrawn, Store.Load()!.Phase);
        var next = Life();
        Assert.Null(next.ReadOrdinaryPending());
        Assert.Equal(OnlineEdgeResult.NoEdge, next.ApplyEdge(13, DateTime.UtcNow, out _, null, null, ordinary: origin));
        Assert.False(next.TryGetReReportGen(out _));
    }

    [Fact]
    public void TargetChangeWithdrawsOriginalRequestAndNewOrdinaryRequestSupersedesOldReceipt()
    {
        var original = Life();
        var old = original.RaiseLocalIntent("scheduled", null, null, ordinary: Origin());
        var first = Assert.IsType<OrdinaryPendingOnlineIntent>(Store.Load());
        var switched = Life("other-room/uid/instance");
        Assert.Null(switched.ReadOrdinaryPending());
        Assert.Equal(OrdinaryOnlinePhase.Withdrawn, Store.Load()!.Phase);
        var newer = switched.RaiseLocalIntent("command", null, null,
            ordinary: Origin() with { Target = "other-room/uid/instance" });
        Assert.True(newer > old);
        Assert.True(switched.OrdinaryDispatchWasWithdrawn(first));
        switched.NoteReReportDelivered(old);
        Assert.Equal(newer, switched.PendingOnlineReportGen);
        Assert.Equal(newer, Store.Load()!.Generation);
    }

    [Fact]
    public void PossibleWriteAcrossConnectionsNeedsTheOriginalServerEpochAndPendingReceipt()
    {
        var life = Life();
        life.RaiseLocalIntent("command", null, null, ordinary: Origin());
        var pending = life.ReadOrdinaryPending()!;
        Assert.False(life.TryMarkOrdinaryDispatch(pending, "connection-a", "different-room", "server-a", false, false));
        Assert.True(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        var sent = Store.Load()!;
        Assert.True(sent.CanSendOn("connection-a"));
        Assert.False(sent.CanSendOn("connection-b"));
        Assert.False(sent.HasOriginalServerReplayProof("not_seen", "server-restarted"));
        Assert.False(sent.HasOriginalServerReplayProof(null, "server-a"));
        Assert.False(sent.HasOriginalServerReplayProof("consumed", "server-a"));
        Assert.False(sent.HasOriginalServerReplayProof("withdrawn", "server-a"));
        Assert.True(sent.HasOriginalServerReplayProof("not_seen", "server-a"));
        Assert.True(sent.HasOriginalServerReplayProof("pending", "server-a"));
        Assert.True(sent.CanSendOn("connection-b", sent.HasOriginalServerReplayProof("pending", "server-a")));
        var pot = sent with { Origin = sent.Origin with { Pot = true } };
        Assert.True(pot.HasOriginalServerReplayProof("not_seen", "pot-server-restarted")); // durable per-instance ledger
        Assert.False(pot.HasOriginalServerReplayProof("consumed", "pot-server-restarted"));
        Assert.False((pot with { DispatchServerEpoch = null }).HasOriginalServerReplayProof("not_seen", "server-b"));
    }

    [Fact]
    public void AcceptedBatchCrashWindowCanOnlyResumeTheSameBatchWithoutReReporting()
    {
        var life = Life();
        var gen = life.RaiseLocalIntent("command", null, null, ordinary: Origin());
        var pending = life.ReadOrdinaryPending()!;
        Assert.False(life.TryBeginCoordinatedBatch("old-unrelated-batch", 299, false, gen));
        Assert.True(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        Assert.True(life.TryBeginCoordinatedBatch("accepted-batch", 300, false, gen));
        var accepted = Store.Load()!;
        Assert.Equal(OrdinaryOnlinePhase.BatchAccepted, accepted.Phase);
        Assert.False(accepted.CanSendOn("connection-a", true));

        var restarted = Life(); // first batch checkpoint might not have been persisted before the owner exited
        var restored = restarted.ReadOrdinaryPending()!;
        Assert.False(restarted.RestoreOrdinaryIntent(restored, "different-batch"));
        Assert.True(restarted.RestoreOrdinaryIntent(restored, "accepted-batch"));
        Assert.False(restarted.TryGetReReportGen(out _));
        Assert.True(restarted.TryBeginCoordinatedBatch("accepted-batch", 300, false, gen));
        restarted.FinishCoordinatedBatch("accepted-batch", "complete");
        Assert.Equal(OrdinaryOnlinePhase.Consumed, Store.Load()!.Phase);
        Assert.Null(Life().ReadOrdinaryPending());
    }

    [Fact]
    public void WithdrawnAcceptedBatchCannotBeReadmittedFromAnOldCheckpoint()
    {
        var life = Life();
        var generation = life.RaiseLocalIntent("command", null, null, ordinary: Origin());
        var pending = life.ReadOrdinaryPending()!;
        Assert.True(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        Assert.True(life.TryBeginCoordinatedBatch("accepted", 300, false, generation));
        var restarted = Life();
        restarted.WithdrawOrdinaryPending();
        Assert.False(Life().TryBeginCoordinatedBatch("accepted", 300, false, generation, resuming: true));
    }

    [Fact]
    public void DurablePotReceiptClosesMatchingRequestEvenBeforeLocalRearmAndNeverTheNewerRequest()
    {
        var life = Life();
        var gen = life.RaiseLocalIntent("command", null, null, ordinary: Origin(pot: true));
        var old = life.ReadOrdinaryPending()!;
        Assert.True(life.TryMarkOrdinaryDispatch(old, "connection-a", "room-registration-1", null, false, true));
        var restarted = Life();
        Assert.Equal(OnlineIntentState.Idle, restarted.State);
        restarted.NotePotRegistrationConsumed(gen);
        Assert.False(restarted.OrdinaryDispatchWasWithdrawn(old)); // actual consumption, not cancellation
        Assert.Equal(OrdinaryOnlinePhase.Consumed, Store.Load()!.Phase);
        Assert.Null(Life().ReadOrdinaryPending());
        var next = restarted.RaiseLocalIntent("command", null, null, ordinary: Origin(pot: true));
        Assert.False(restarted.OrdinaryDispatchWasWithdrawn(old)); // 新报名不应把已消费的旧报名重新解释为撤回。
        restarted.NotePotRegistrationConsumed(gen);
        Assert.Equal(next, restarted.ArmedOnlineGeneration);
        Assert.Equal(OrdinaryOnlinePhase.WaitingDispatch, Store.Load()!.Phase);
    }

    [Fact]
    public void StopFenceUsesOriginalVersionAndTimeAcrossReplacementWithoutTreatingUnknownHistoryAsClean()
    {
        var now = Stopwatch.GetTimestamp();
        var utc = DateTime.UtcNow.Ticks;
        var intended = Math.Max(2, now - Stopwatch.Frequency);
        var origin = new OrdinaryOnlineOrigin(Target, _root, false, DateTimeOffset.UtcNow, intended,
            OrdinaryPendingOnlineIntent.ClockOrigin(now, utc), OriginalEpoch, 3, null);
        var pending = new OrdinaryPendingOnlineIntent("request", origin, 40, 20, 20, "command");
        var same = new ManualStopFence(WorkflowStopAuthority.Epoch(OriginalEpoch)!, 3, intended - 1, Stopwatch.Frequency);
        Assert.Equal(OrdinaryOnlineStopDecision.Current, pending.CompareStop(OriginalEpoch, same, now, utc, _ => true));
        Assert.Equal(OrdinaryOnlineStopDecision.Stopped, pending.CompareStop(OriginalEpoch,
            same with { Version = 4, LastManualStopTimestamp = intended }, now, utc, _ => true));
        var replacement = new ManualStopFence(WorkflowStopAuthority.Epoch(ReplacementEpoch)!, 0, null, Stopwatch.Frequency)
        { PreviousPurchaseStopTimestamp = intended - 1 };
        Assert.Equal(OrdinaryOnlineStopDecision.Current, pending.CompareStop(ReplacementEpoch, replacement, now, utc, _ => false));
        Assert.Equal(OrdinaryOnlineStopDecision.Unknown, pending.CompareStop(ReplacementEpoch, replacement, now, utc, _ => null));
        Assert.Equal(OrdinaryOnlineStopDecision.Stopped, pending.CompareStop(ReplacementEpoch,
            replacement with { PreviousPurchaseStopTimestamp = intended }, now, utc, _ => false));
        Assert.Equal(OrdinaryOnlineStopDecision.Unknown, pending.CompareStop(ReplacementEpoch,
            replacement with { PreviousStopHistoryKnown = false }, now, utc, _ => false));
        Assert.Equal(OrdinaryOnlineStopDecision.Unknown, pending.CompareStop(ReplacementEpoch, replacement,
            now, utc + TimeSpan.FromMinutes(1).Ticks, _ => false));
    }

    [Fact]
    public void SwitchFirstDispatchWaitsForBothIdentitiesAndKeepsTheOriginalNumber()
    {
        var life = Life();
        var gen = life.RaiseLocalIntent("command", null, null, ordinary: Origin() with { RoomSwitchBgiPath = "BetterGI.exe" });
        var pending = life.ReadOrdinaryPending()!;
        Assert.False(life.TryMarkOrdinaryDispatch(pending, "connection-a", null, "server-a", false, false));
        Assert.False(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", null, false, false));
        Assert.Equal(OrdinaryOnlinePhase.WaitingDispatch, Store.Load()!.Phase);
        Assert.True(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        Assert.Equal(gen, Store.Load()!.Generation);
        Assert.False(life.TryMarkOrdinaryDispatch(pending, "connection-b", "room-registration-1", "server-b", true, false));
        Assert.Equal("server-a", Store.Load()!.DispatchServerEpoch);
    }

    [Fact]
    public void LateWaitingCheckCannotWithdrawAnAcceptedBatchButManualStopCan()
    {
        var life = Life();
        var gen = life.RaiseLocalIntent("command", null, null, ordinary: Origin() with { RoomSwitchBgiPath = "BetterGI.exe" });
        var pending = life.ReadOrdinaryPending()!;
        Assert.True(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        life.NoteReportDelivered(gen);
        var beforeCheck = life.ReadOrdinaryPending()!;
        Assert.True(life.TryBeginCoordinatedBatch("batch-a", 1, false, gen));
        Assert.False(life.WithdrawOrdinaryPending(beforeCheck, onlyWhileWaiting: true));
        var restored = Life().ReadOrdinaryPending()!;
        Assert.Equal(OrdinaryOnlinePhase.BatchAccepted, restored.Phase);
        Assert.Equal("batch-a", restored.BatchId);
        life.OnManualCleared();
        Assert.Null(Life().ReadOrdinaryPending());
        Assert.Equal(OrdinaryOnlinePhase.Withdrawn, Store.Load()!.Phase);
    }

    [Fact]
    public void StorageFailureCannotCrossFirstDispatchBoundaryAndSameRecordCanBeSavedAfterRecovery()
    {
        var blockedParent = Path.Combine(_root, "not-a-directory-yet");
        Directory.CreateDirectory(blockedParent);
        var store = new OrdinaryPendingOnlineStore(Path.Combine(blockedParent, "intent.json"));
        var life = Life(store: store);
        Directory.Delete(blockedParent);
        File.WriteAllText(blockedParent, "wrong-kind");
        var gen = life.RaiseLocalIntent("command", null, null, ordinary: Origin());
        var pending = life.ReadOrdinaryPending()!;
        Assert.Equal(gen, pending.Generation);
        Assert.False(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        File.Delete(blockedParent);
        Directory.CreateDirectory(blockedParent);
        Assert.True(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        Assert.Equal(gen, store.Load()!.Generation);
        Assert.Equal(OrdinaryOnlinePhase.DispatchPossible, store.Load()!.Phase);
    }

    [Fact]
    public void UnreadableOrdinaryRecordIsNotOverwrittenOrInterpretedAsNoPriorRequest()
    {
        const string damaged = "{unknown";
        File.WriteAllText(RecordPath, damaged);
        var life = Life();
        Assert.Null(life.ReadOrdinaryPending());
        life.RaiseLocalIntent("command", null, null, ordinary: Origin());
        var pending = life.ReadOrdinaryPending()!;
        Assert.False(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        Assert.Equal(damaged, File.ReadAllText(RecordPath));
    }

    [Fact]
    public void WithdrawnPossibleWriteRemainsAWithdrawalOnlyAcrossRestartUntilServerConfirms()
    {
        var life = Life();
        var gen = life.RaiseLocalIntent("command", null, null, ordinary: Origin());
        var pending = life.ReadOrdinaryPending()!;
        Assert.True(life.TryMarkOrdinaryDispatch(pending, "connection-a", "room-registration-1", "server-a", false, false));
        life.OnManualCleared();
        var restarted = Life();
        Assert.Null(restarted.ReadOrdinaryPending());
        var withdrawn = Assert.IsType<OrdinaryPendingOnlineIntent>(restarted.ReadOrdinaryWithdrawal());
        Assert.Equal(gen, withdrawn.Generation);
        Assert.False(withdrawn.CanSendOn("connection-a", true));
        Assert.False(restarted.TryGetReReportGen(out _));
        restarted.NoteOrdinaryWithdrawalConfirmed(withdrawn);
        var persisted = Life();
        Assert.Null(persisted.ReadOrdinaryPending());
        Assert.Null(persisted.ReadOrdinaryWithdrawal());
        Assert.Equal(OrdinaryOnlinePhase.Withdrawn, Store.Load()!.Phase);
        Assert.True(Store.Load()!.WithdrawalConfirmed);
    }

    [Fact]
    public void DirectRoomChainAndPurchaseRecoveryDoNotCreateASecondOrdinaryRecord()
    {
        var life = Life();
        var chain = new OnlineIntentLifecycle.RoomChainOrigin("target-session", OriginalEpoch, 3,
            _ => Task.CompletedTask, CancellationToken.None);
        life.RaiseLocalIntent("command", null, null, roomChain: chain);
        Assert.Null(Store.Load());
        life.OnResetCleared();
        life.RestoreArtifactsPurchaseIntent(100);
        Assert.Null(Store.Load());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
