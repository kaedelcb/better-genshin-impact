using BgiCoordinatorServer.Services;
using Xunit;
using ActionKind = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseActionKind;
using EventKind = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseEvent;
using MainPhase = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseMainPhase;
using HolderPhase = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseHolderPhase;
using Outcome = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseOutcome;
using Wholesale = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseWholesale;

namespace BgiCoordinatorServer.Tests;

public class ArtifactsGroupPurchaseStateTests
{
    private static readonly DateTime Origin = new(2026, 12, 11, 1, 0, 0, DateTimeKind.Utc);
    private static readonly string[] MainUids = ["a", "b", "c", "d"];
    private static readonly string[] HolderUids = ["x", "y", "z"];
    private static DateTime At(int seconds) => Origin.AddSeconds(seconds);
    private static ArtifactsGroupPurchaseState Create(ArtifactsGroupPurchaseWaitSettings? waits = null) =>
        new(["a", "x", "observer", "b", "y", "c", "z", "d", "a"], MainUids.Reverse(), HolderUids.Reverse(), waits);
    private static ArtifactsGroupPurchaseState Ready(ArtifactsGroupPurchaseWaitSettings? waits = null)
    {
        var state = Create(waits);
        foreach (var uid in HolderUids) state.Register(uid, Wholesale.Unknown, At(0));
        return state;
    }
    private static ArtifactsGroupPurchaseMainSnapshot Main(ArtifactsGroupPurchaseState s, string uid) =>
        s.Snapshot().Mains.Single(m => m.Uid == uid);
    private static ArtifactsGroupPurchaseHolderSnapshot Holder(ArtifactsGroupPurchaseState s, string uid) =>
        s.Snapshot().Holders.Single(h => h.Uid == uid);
    private static ArtifactsGroupPurchasePositionSnapshot Position(ArtifactsGroupPurchaseState s, string uid) =>
        s.Snapshot().CurrentRound!.Holders.Single(h => h.Uid == uid);
    private static string Round(ArtifactsGroupPurchaseState s) => s.Snapshot().CurrentRound!.RoundId;
    private static IReadOnlyList<ArtifactsGroupPurchaseAction> Event(ArtifactsGroupPurchaseState s, string round,
        string uid, EventKind kind, int seconds, string holderUid = "", int seat = 0) =>
        s.ApplyRoundEvent(round, uid, kind, At(seconds), holderUid, seat);
    private static ArtifactsGroupPurchaseAction One(IEnumerable<ArtifactsGroupPurchaseAction> actions, ActionKind kind) =>
        Assert.Single(actions.Where(a => a.Kind == kind));
    private static string[] CompletionTargets(IEnumerable<ArtifactsGroupPurchaseAction> actions) =>
        actions.Where(a => a.Kind == ActionKind.CompletionAction).Select(a => a.Uid).Order().ToArray();
    private static void Gather(ArtifactsGroupPurchaseState s, string round, string host, int seconds)
    {
        One(Event(s, round, host, EventKind.HostReady, seconds), ActionKind.BeginGathering);
        // 实际区域映射不是小号在房间里的填写顺序。
        Assert.DoesNotContain(Event(s, round, "x", EventKind.HolderPositioned, seconds, seat: 4), a => a.Kind == ActionKind.BeginCollecting);
        Assert.DoesNotContain(Event(s, round, "y", EventKind.HolderPositioned, seconds, seat: 2), a => a.Kind == ActionKind.BeginCollecting);
        One(Event(s, round, "z", EventKind.HolderPositioned, seconds, seat: 3), ActionKind.BeginCollecting);
    }
    private static IReadOnlyList<ArtifactsGroupPurchaseAction> Release(ArtifactsGroupPurchaseState s,
        string round, string host, string holder, int seconds)
    {
        Assert.Equal(holder, One(Event(s, round, host, EventKind.RegionHandoffComplete, seconds, holder), ActionKind.ReleaseHolder).Uid);
        return Event(s, round, holder, EventKind.HolderReleased, seconds);
    }
    private static IReadOnlyList<ArtifactsGroupPurchaseAction> ReleaseAll(ArtifactsGroupPurchaseState s, string round,
        string host, int seconds)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        foreach (var holder in HolderUids) actions.AddRange(Release(s, round, host, holder, seconds));
        return actions;
    }

    [Fact]
    public void RolesMustBeDistinctAndBelongToTheRoom()
    {
        string[] room = ["a", "x", "y", "z"];
        Assert.Throws<ArgumentException>(() => new ArtifactsGroupPurchaseState(room, [], HolderUids));
        Assert.Throws<ArgumentException>(() => new ArtifactsGroupPurchaseState(room, ["a"], ["x", "y"]));
        Assert.Throws<ArgumentException>(() => new ArtifactsGroupPurchaseState(room, ["a", "a"], HolderUids));
        Assert.Throws<ArgumentException>(() => new ArtifactsGroupPurchaseState(room, ["a"], [.. HolderUids, "x"]));
        Assert.Throws<ArgumentException>(() => new ArtifactsGroupPurchaseState(room, ["a", "x"], HolderUids));
        Assert.Throws<ArgumentException>(() => new ArtifactsGroupPurchaseState(room, ["a", "outside"], HolderUids));
    }

    private static ArtifactsGroupPurchaseState Pool(int count, ArtifactsGroupPurchaseWaitSettings? waits = null)
    {
        string[] holders = [.. HolderUids, .. Enumerable.Range(4, count - 3).Select(i => $"h{i}")];
        var state = new ArtifactsGroupPurchaseState([.. MainUids, .. holders], MainUids, holders, waits);
        foreach (var uid in holders) state.Register(uid, Wholesale.Unknown, At(0));
        foreach (var uid in MainUids) state.Register(uid, Wholesale.A, At(0));
        return state;
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 1)]
    [InlineData(6, 2)]
    [InlineData(7, 2)]
    [InlineData(9, 3)]
    [InlineData(12, 4)]
    [InlineData(13, 4)]
    public void PoolFillsAllAvailableGroupsAndNeverDispatchesOneHolderTwice(int count, int expected)
    {
        var state = Pool(count);
        var rounds = state.Snapshot().ActiveRounds;
        Assert.Equal(MainUids.Take(expected), rounds.Select(r => r.MainUid));
        Assert.All(rounds, r => Assert.Equal(3, r.Holders.Count));
        Assert.Equal(3 * expected, rounds.SelectMany(r => r.Holders).Select(h => h.Uid).Distinct().Count());
        Assert.Null(state.Snapshot().HolderPreparationDeadline);
        Assert.Empty(state.Tick(At(1)));
    }

    [Theory]
    [InlineData(4, 2)]
    [InlineData(5, 1)]
    public void ReuseOnlyAfterBothHandoffAndRealRelease(int count, int needed)
    {
        var s = Pool(count);
        var first = Round(s);
        Gather(s, first, "a", 1);
        if (needed == 2) Assert.Empty(Release(s, first, "a", "y", 2));
        One(Event(s, first, "a", EventKind.RegionHandoffComplete, 3, "x"), ActionKind.ReleaseHolder);
        Assert.Single(s.Snapshot().ActiveRounds);
        var second = One(Event(s, first, "x", EventKind.HolderReleased, 4), ActionKind.StartRound);
        Assert.Equal("b", second.MainUid);
        Assert.Equal(3, second.HolderUids.Count);
        Assert.Contains("x", second.HolderUids);
        Assert.Equal(first, s.Snapshot().OwnerOf("z")!.RoundId);
        Assert.Empty(Event(s, first, "x", EventKind.HolderReleased, 5));
        Assert.Empty(Event(s, first, "h4", EventKind.HolderPositioned, 5, seat: 2));
        Assert.Equal(second.RoundId, s.Snapshot().OwnerOf("x")!.RoundId);
        s.StopMember("a", At(6));
        Assert.Equal(MainPhase.Preparing, Main(s, "b").Phase);
        Assert.All(s.Snapshot().OwnerOf("x")!.Holders, h => Assert.Equal(HolderPhase.Reserved, h.Phase));
    }

    [Fact]
    public void PoolMixesTwoGroupsAcrossRestartAndScopesRecoveryDeadline()
    {
        var s = Pool(6, new(HolderPreparationWaitSeconds: 0, GatheringRecoveryWaitSeconds: 10));
        var first = Round(s);
        var second = Main(s, "b").RoundId;
        Gather(s, first, "a", 1);
        Event(s, second, "b", EventKind.HostReady, 1);
        for (int i = 4; i <= 6; ++i) Event(s, second, $"h{i}", EventKind.HolderPositioned, 1, seat: i - 2);
        Assert.Empty(Release(s, first, "a", "x", 2));
        Assert.Empty(Release(s, second, "b", "h4", 3));
        var snapshot = s.Snapshot();
        s = ArtifactsGroupPurchaseState.Restore(snapshot);
        Assert.Empty(s.SetAvailability(MainUids.Concat(snapshot.Holders.Select(h => h.Uid)), At(4)));
        var third = One(Release(s, first, "a", "y", 5), ActionKind.StartRound);
        Assert.Equal(new[] { "x", "y", "h4" }, third.HolderUids);
        Event(s, third.RoundId, "c", EventKind.HostReady, 6);
        s.SetAvailable("x", false, At(7));
        Assert.Equal("c", One(s.Tick(At(17)), ActionKind.EndRound).MainUid);
        Assert.Equal(MainPhase.Collecting, Main(s, "a").Phase);
        Assert.Equal(MainPhase.Collecting, Main(s, "b").Phase);
        Assert.Equal(MainPhase.Waiting, Main(s, "d").Phase);
        Assert.DoesNotContain(s.Stop(At(18)), a => a.Kind == ActionKind.StartRound);
        Assert.DoesNotContain(Event(s, third.RoundId, "y", EventKind.HolderReleased, 19), a => a.Kind == ActionKind.StartRound);
    }

    [Fact]
    public void ParallelBatchFinishesOnceWithoutSendingUnusedSpareACompletion()
    {
        var s = Pool(13);
        var rounds = s.Snapshot().ActiveRounds;
        s.RequestManual(["d"], false, true, At(1));
        s.RequestManual(["a"], false, false, At(2));
        var results = new List<ArtifactsGroupPurchaseAction>();
        foreach (var r in rounds.Reverse())
        {
            results.AddRange(Event(s, r.RoundId, r.MainUid, EventKind.HostSucceeded, 3));
            foreach (var holder in r.Holders) results.AddRange(Event(s, r.RoundId, holder.Uid, EventKind.HolderReleased, 4));
        }
        Assert.True(s.IsTerminal);
        One(results, ActionKind.BatchCompleted);
        var completions = results.Where(a => a.Kind == ActionKind.CompletionAction && !MainUids.Contains(a.Uid)).ToArray();
        Assert.Equal(12, completions.Length);
        Assert.All(completions, a => Assert.True(a.RunCompletionAction));
        Assert.DoesNotContain(completions, a => a.Uid == "h13");
    }

    [Fact]
    public void OneReservedGroupTimesOutWhileTheOtherHandsOffToTheThirdMain()
    {
        var s = Pool(6, new(HolderPreparationWaitSeconds: 7));
        var a = Round(s);
        var b = Main(s, "b").RoundId;
        var serving = new[] { "h4", "h5", "h6" };
        Event(s, b, "b", EventKind.HostReady, 1);
        for (var i = 0; i < serving.Length; i++) Event(s, b, serving[i], EventKind.HolderPositioned, 1, seat: i + 2);
        s.SetAvailable("x", false, At(2));
        Assert.Equal(At(9), s.Snapshot().HolderPreparationDeadline);
        Assert.Null(s.Snapshot().PendingHolderWaitStarted);
        var timeout = s.Tick(At(9));
        Assert.Equal(a, One(timeout, ActionKind.EndRound).RoundId);
        Assert.All(timeout.Where(a => a.Kind == ActionKind.ReleaseHolder), action => Assert.Equal(a, action.RoundId));
        Assert.Equal(MainPhase.Collecting, Main(s, "b").Phase);
        Assert.Equal(MainPhase.Waiting, Main(s, "c").Phase);
        Assert.Null(s.Snapshot().HolderPreparationDeadline);
        Assert.Equal(Outcome.NotExecuted, One(Event(s, a, "a", EventKind.HostFailed, 10), ActionKind.CompletionAction).Outcome);
        Assert.Empty(s.Tick(At(40)));
        for (var i = 0; i < serving.Length; i++) Event(s, b, serving[i], EventKind.HolderPositioned, 40, seat: i + 2);
        var actions = serving.SelectMany(uid => Release(s, b, "b", uid, 41)).ToArray();
        var third = One(actions, ActionKind.StartRound);
        Assert.Equal("c", third.MainUid);
        Assert.Equal(serving, third.HolderUids);
        Assert.Equal(a, s.Snapshot().OwnerOf("x")!.RoundId);
        Assert.Equal(MainPhase.Finishing, Main(s, "b").Phase);
        Assert.Equal(MainPhase.Waiting, Main(s, "d").Phase);
        Assert.False(s.IsTerminal);
    }

    [Fact]
    public void FailedHolderRetriesSameMainRoundBeforeIsolatingRegion()
    {
        var s = Ready();
        var round = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;

        var firstFailure = Event(s, round, "x", EventKind.HolderFailed, 1);
        Assert.Contains(firstFailure, action => action.Kind == ActionKind.ReleaseHolder && action.Uid == "x");
        Assert.DoesNotContain(firstFailure, action => action.Kind == ActionKind.SkipRegion);
        Assert.Equal(1, Position(s, "x").AutomaticRetryCount);

        var firstReleased = Event(s, round, "x", EventKind.HolderReleased, 2);
        Assert.Contains(firstReleased, action => action.Kind == ActionKind.RecoverHolder && action.Uid == "x");
        Assert.Equal(round, s.Snapshot().OwnerOf("x")!.RoundId);

        var secondFailure = Event(s, round, "x", EventKind.HolderFailed, 3);
        Assert.DoesNotContain(secondFailure, action => action.Kind == ActionKind.SkipRegion);
        Assert.Equal(2, Position(s, "x").AutomaticRetryCount);

        var secondReleased = Event(s, round, "x", EventKind.HolderReleased, 4);
        Assert.Contains(secondReleased, action => action.Kind == ActionKind.RecoverHolder && action.Uid == "x");

        var exhausted = Event(s, round, "x", EventKind.HolderFailed, 5);
        Assert.Contains(exhausted, action => action.Kind == ActionKind.SkipRegion && action.HolderUid == "x");
        Assert.Contains("x", Main(s, "a").InvalidHolderUids);
        Assert.True(Position(s, "x").Invalidated);
    }

    [Fact]
    public void UnverifiedOldReleaseKeepsOwnershipButCannotSuspendTheMissingPoolDeadlineAcrossRestore()
    {
        var s = Pool(3, new(HolderPreparationWaitSeconds: 7));
        var first = Round(s);
        s.StopMember("a", At(2));
        Assert.Equal(At(9), s.Snapshot().HolderPreparationDeadline);
        Event(s, first, "a", EventKind.HostCancelled, 3);
        Event(s, first, "x", EventKind.HolderReleased, 4);
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(MainUids.Concat(HolderUids), At(5));
        s.RequestManual(["b"], false, true, At(6));
        Event(s, first, "y", EventKind.HolderReleased, 7);
        Assert.Equal(At(9), s.Snapshot().HolderPreparationDeadline);
        Assert.Empty(s.Tick(At(8)));
        var timeout = s.Tick(At(9));
        Assert.Equal(new[] { "b", "c", "d" }, CompletionTargets(timeout));
        Assert.DoesNotContain(timeout, a => a.Kind is ActionKind.StartRound or ActionKind.BatchCompleted);
        Assert.Equal(first, s.Snapshot().OwnerOf("z")!.RoundId);
        Assert.False(s.IsTerminal);
        var finished = Event(s, first, "z", EventKind.HolderReleased, 11);
        One(finished, ActionKind.BatchCompleted);
        Assert.Equal(HolderUids, CompletionTargets(finished));
        Assert.True(s.IsTerminal);
    }

    [Fact]
    public void UnverifiedReleaseDoesNotHideTheReadyMainBehindAnOfflineCandidate()
    {
        var s = Ready(new(2, 0, 3));
        var old = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        s.Register("c", Wholesale.A, At(0));
        s.StopMember("a", At(1));
        Assert.Equal(At(3), s.Snapshot().MainOnlineDeadline);
        Assert.Equal("b", One(s.Tick(At(3)), ActionKind.Log).Uid);
        Assert.Equal("c", s.Snapshot().SelectedMainUid);
        Assert.Equal(At(6), s.Snapshot().HolderPreparationDeadline);
        Assert.Equal(new[] { "c" }, CompletionTargets(s.Tick(At(6))));
        Assert.Equal(old, s.Snapshot().OwnerOf("x")!.RoundId);
        Assert.Null(s.Snapshot().FinalOnlineDeadline);
        Assert.False(s.IsTerminal);
    }

    [Fact]
    public void PoolTimeoutOnlySettlesEligibleMainsWhileOtherAcceptedRequestsCanStillRecover()
    {
        var s = Create(new(0, 0, 3));
        s.RequestManual(["a", "b", "c"], false, true, At(0));
        s.SetManualDeferral("c", true);
        s.Register("c", Wholesale.A, At(0));
        s.Register("a", Wholesale.A, At(1));
        Assert.Equal(new[] { "a" }, CompletionTargets(s.Tick(At(4))));
        Assert.Equal(new[] { "b", "c" }, s.Snapshot().PendingQueue);
        Assert.False(s.IsTerminal);
        foreach (var uid in HolderUids) Assert.Empty(s.Register(uid, Wholesale.Unknown, At(5)));
        Assert.Empty(s.Tick(At(50)));
        Assert.Equal("b", One(s.Register("b", Wholesale.A, At(51)), ActionKind.StartRound).MainUid);
        s.SetManualDeferral("c", false);
        s.SetAvailability(MainUids.Concat(HolderUids), At(52));
        var b = Round(s);
        Gather(s, b, "b", 53);
        Assert.Equal("c", One(ReleaseAll(s, b, "b", 54), ActionKind.StartRound).MainUid);
    }

    [Fact]
    public void LegacySnapshotWithOnlyCurrentRoundRestoresItsOwnershipAndDeadline()
    {
        var old = Pool(3).Snapshot() with { ActiveRounds = [] };
        var restored = ArtifactsGroupPurchaseState.Restore(old);
        Assert.Equal(old.CurrentRound!.RoundId, restored.Snapshot().OwnerOf("x")!.RoundId);
        Assert.Equal(old.HostPreparationDeadline, restored.Snapshot().HostPreparationDeadline);
    }

    [Fact]
    public void OnlyFormalMainOnlineStartsBatchAndWholesaleBSettlesIndependently()
    {
        var s = Ready();
        s.SetAvailable("b", true, At(1));
        Assert.Empty(s.Tick(At(7200)));
        Assert.False(s.Started);
        Assert.Null(s.Snapshot().FinalOnlineDeadline);
        Assert.Equal(MainUids, s.Snapshot().Mains.Select(m => m.Uid).ToArray());
        Assert.Equal(HolderUids, s.Snapshot().Holders.Select(h => h.Uid).ToArray());
        Assert.Equal(new ArtifactsGroupPurchaseWaitSettings(180, 3600, 3600, 1200), s.Snapshot().Waits);

        var first = s.Register("b", Wholesale.B, At(7201));
        One(first, ActionKind.BatchStarted);
        Assert.Equal(new[] { "b" }, CompletionTargets(first));
        Assert.Equal(Outcome.SkippedWholesaleB, Main(s, "b").Outcome);
        Assert.Null(s.Snapshot().CurrentRound);
        Assert.Equal("a", s.Snapshot().SelectedMainUid);
        Assert.Equal(At(7381), s.Snapshot().MainOnlineDeadline);

        var unknown = s.Register("c", Wholesale.Unknown, At(7202));
        Assert.Equal("wholesale_unknown_join", One(unknown, ActionKind.Log).Reason);
        One(unknown, ActionKind.StartWaitingTask);
        Assert.Empty(s.Register("c", Wholesale.Unknown, At(7203)));
        var start = One(s.Register("a", Wholesale.A, At(7204)), ActionKind.StartRound);
        Assert.Equal("a", start.MainUid);
        Assert.Equal(HolderUids, start.HolderUids.ToArray());
        Assert.Equal(Wholesale.Unknown, Main(s, "c").Wholesale);
        Assert.Empty(s.Register("b", Wholesale.B, At(7205)));
    }

    [Fact]
    public void AllWholesaleBStartsNoRoundAndRequestsEachCompletionOnlyOnce()
    {
        var s = Ready();
        var actions = new List<ArtifactsGroupPurchaseAction>();
        foreach (var uid in MainUids) actions.AddRange(s.Register(uid, Wholesale.B, At(0)));
        Assert.DoesNotContain(actions, a => a.Kind == ActionKind.StartRound);
        Assert.Equal(MainUids.Concat(HolderUids).Order().ToArray(), CompletionTargets(actions));
        One(actions, ActionKind.BatchCompleted);
        Assert.True(s.IsTerminal);
        Assert.Equal(0, s.Snapshot().RoundsStarted);
        Assert.All(s.Snapshot().Mains, main => Assert.Equal(Outcome.SkippedWholesaleB, main.Outcome));
        Assert.Empty(s.Register("a", Wholesale.B, At(1)));
        Assert.Empty(s.Tick(At(4000)));
    }

    [Fact]
    public void AllThreeRealReleasesHandOffBeforePreviousMainCompletesItsGroup()
    {
        var s = Ready();
        var r1 = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        foreach (var uid in MainUids.Skip(1)) One(s.Register(uid, Wholesale.A, At(1)), ActionKind.StartWaitingTask);
        // 小号在主号实际到达团购节点前还不能集合。
        Assert.Empty(Event(s, r1, "x", EventKind.HolderPositioned, 1, seat: 4));
        Gather(s, r1, "a", 2);
        Assert.Empty(Event(s, r1, "a", EventKind.HostReachedRegion, 3, "x"));
        Assert.Equal(HolderPhase.Positioned, Position(s, "x").Phase);
        One(Event(s, r1, "a", EventKind.RegionHandoffComplete, 3, "x"), ActionKind.ReleaseHolder);
        Assert.Equal(r1, Round(s)); // 发出退队命令还不等于真实释放。
        Assert.Empty(Event(s, r1, "x", EventKind.HolderReleased, 4));
        Assert.Empty(Release(s, r1, "a", "y", 5));
        var handoff = Release(s, r1, "a", "z", 6);
        var r2 = One(handoff, ActionKind.StartRound).RoundId;
        Assert.Equal("b", s.Snapshot().CurrentRound!.MainUid);
        Assert.Equal(MainPhase.Finishing, Main(s, "a").Phase);
        Assert.Empty(CompletionTargets(handoff));

        Assert.Equal(new[] { "a" }, CompletionTargets(Event(s, r1, "a", EventKind.HostSucceeded, 7)));
        Assert.Empty(Event(s, r1, "a", EventKind.HostSucceeded, 8));
        Assert.Empty(Event(s, r1, "x", EventKind.HolderReleased, 8));
        s.SetAvailable("a", false, At(9)); // A 完成切房不影响 B。
        Assert.Equal(r2, Round(s));
        Assert.Equal(MainPhase.Preparing, Main(s, "b").Phase);
        Assert.Equal(HolderPhase.Reserved, Position(s, "x").Phase);

        string current = r2;
        foreach (var uid in new[] { "b", "c", "d" })
        {
            Gather(s, current, uid, 10);
            var next = ReleaseAll(s, current, uid, 10);
            Assert.Empty(CompletionTargets(next));
            var completion = Event(s, current, uid, EventKind.HostSucceeded, 10);
            if (uid == "d")
            {
                Assert.Equal(new[] { "d", "x", "y", "z" }, CompletionTargets(completion));
                One(completion, ActionKind.BatchCompleted);
            }
            else
            {
                Assert.Equal(new[] { uid }, CompletionTargets(completion));
                current = One(next, ActionKind.StartRound).RoundId;
            }
        }
        Assert.True(s.IsTerminal);
        Assert.Equal(4, s.Snapshot().RoundsStarted);
        Assert.All(s.Snapshot().Mains, m => Assert.Equal(Outcome.Succeeded, m.Outcome));
    }

    [Fact]
    public void OfflineMainIsDeferredOnceAndFirstAvailableDeferredMainGetsMakeupRound()
    {
        var s = Ready();
        s.Register("c", Wholesale.A, At(0));
        Assert.Equal("a", s.Snapshot().SelectedMainUid);
        Assert.Empty(s.Tick(At(179)));
        Assert.Equal("a", One(s.Tick(At(180)), ActionKind.Log).Uid);
        Assert.Equal("b", s.Snapshot().SelectedMainUid);
        var secondTimeout = s.Tick(At(360));
        Assert.Equal("b", One(secondTimeout, ActionKind.Log).Uid);
        var firstRound = One(secondTimeout, ActionKind.StartRound);
        Assert.Equal("c", firstRound.MainUid);
        Gather(s, firstRound.RoundId, "c", 361);
        ReleaseAll(s, firstRound.RoundId, "c", 362);
        Event(s, firstRound.RoundId, "c", EventKind.HostSucceeded, 363);
        Assert.Equal("d", s.Snapshot().SelectedMainUid);
        Assert.Equal("d", One(s.Tick(At(542)), ActionKind.Log).Uid);
        Assert.Equal(new[] { "a", "b", "d" }, s.Snapshot().PendingQueue.ToArray());
        Assert.Equal(At(4142), s.Snapshot().FinalOnlineDeadline);

        var makeup = s.Register("b", Wholesale.Unknown, At(543));
        Assert.Equal("b", One(makeup, ActionKind.StartRound).MainUid);
        Assert.Equal("wholesale_unknown_join", One(makeup, ActionKind.Log).Reason);
        Assert.True(Main(s, "a").Deferred);
        Assert.True(Main(s, "d").Deferred);
        Assert.Null(s.Snapshot().MainOnlineDeadline);
        Assert.Null(s.Snapshot().FinalOnlineDeadline);
        Assert.Equal(new[] { "a", "d" }, s.Snapshot().PendingQueue.ToArray());
        Assert.Equal(Outcome.Succeeded, Main(s, "c").Outcome);
    }

    [Fact]
    public void FinalWaitStartsAfterIndependentFinishingAndRestoresOriginalDeadline()
    {
        var s = Ready(new(MainOnlineWaitSeconds: 1, FinalOnlineWaitSeconds: 10));
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        Gather(s, r, "a", 1);
        ReleaseAll(s, r, "a", 1);
        s.Tick(At(2));
        s.Tick(At(3));
        s.Tick(At(4));
        Assert.Null(s.Snapshot().FinalOnlineDeadline);
        Assert.Empty(s.Tick(At(100)));
        Assert.Equal(new[] { "a" }, CompletionTargets(Event(s, r, "a", EventKind.HostSucceeded, 100)));
        Assert.Equal(At(110), s.Snapshot().FinalOnlineDeadline);

        // 服务端落盘/恢复使用原小台账，不因重连重起60分钟等待。
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        Assert.Empty(s.SetAvailability(HolderUids, At(105)));
        Assert.Equal(At(110), s.Snapshot().FinalOnlineDeadline);
        Assert.Empty(s.Tick(At(109)));
        var late = s.Register("b", Wholesale.A, At(111));
        Assert.Equal(HolderUids, CompletionTargets(late));
        One(late, ActionKind.BatchCompleted);
        Assert.Equal(Outcome.Succeeded, Main(s, "a").Outcome);
        foreach (var uid in new[] { "b", "c", "d" })
        {
            Assert.Equal(Outcome.NotExecuted, Main(s, uid).Outcome);
            Assert.False(Main(s, uid).CompletionActionRequested);
        }
        Assert.Empty(s.Register("b", Wholesale.A, At(112)));
    }

    [Fact]
    public void PreparedHoldersDoNotWaitForeverForAHostThatNeverStarts()
    {
        var s = Ready(new(HolderPreparationWaitSeconds: 7));
        var round = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        Assert.Equal(At(180), s.Snapshot().HostPreparationDeadline);
        var saved = s.Snapshot();
        Assert.False(saved.CurrentRound!.MayHaveJoinedWorld);
        s = ArtifactsGroupPurchaseState.Restore(saved);
        Assert.Empty(s.SetAvailability(MainUids.Concat(HolderUids), At(30)));
        Assert.True(s.Snapshot().CurrentRound!.MayHaveJoinedWorld);
        Assert.Empty(s.SetAvailable("x", false, At(100)));
        Assert.Equal(At(107), s.Snapshot().HolderPreparationDeadline);
        Assert.Empty(s.SetAvailable("x", true, At(105)));
        Assert.Empty(s.Tick(At(179)));
        var timeout = One(s.Tick(At(180)), ActionKind.EndRound);
        Assert.Equal(round, timeout.RoundId);
        Assert.Equal("host_preparation_timeout", timeout.Reason);
        Assert.Equal(MainPhase.Ending, Main(s, "a").Phase);
    }

    [Fact]
    public void ConfirmedHostDispatchSurvivesStateRestoreWithoutRearmingPreparationDeadline()
    {
        var s = Ready(new(HolderPreparationWaitSeconds: 7));
        var round = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        s.ConfirmHostStarted(round, "a");
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(MainUids.Concat(HolderUids), At(180));
        Assert.True(s.Snapshot().CurrentRound!.HostStarted);
        Assert.Null(s.Snapshot().HostPreparationDeadline);
        Assert.Equal(MainPhase.Preparing, Main(s, "a").Phase);
        One(s.RequestManual(["a"], false, true, At(181)), ActionKind.PrioritizeRound);
        Assert.Null(s.Snapshot().HostPreparationDeadline);
        Assert.Empty(s.Tick(At(3601)));
        One(Event(s, round, "a", EventKind.HostReady, 3602), ActionKind.BeginGathering);
        Assert.Equal(MainPhase.Gathering, Main(s, "a").Phase);
    }

    [Fact]
    public void PreparationTimeoutStartsWhenFirstDueMainOnlineAndSettlesOnlyRegisteredMainsWithActions()
    {
        var s = Create(new(HolderPreparationWaitSeconds: 7));
        s.Register("y", Wholesale.Unknown, At(0));
        s.Register("z", Wholesale.Unknown, At(0));
        var start = s.Register("a", Wholesale.A, At(0));
        Assert.Equal("a", One(start, ActionKind.StartWaitingTask).Uid);
        Assert.DoesNotContain(start, a => a.Kind == ActionKind.StartRound);
        Assert.Equal("a", s.Snapshot().SelectedMainUid);
        Assert.Equal(At(7), s.Snapshot().HolderPreparationDeadline);
        s.Register("b", Wholesale.Unknown, At(1));
        Assert.Equal(new[] { "c" }, CompletionTargets(s.Register("c", Wholesale.B, At(2))));
        Assert.Equal(At(7), s.Snapshot().HolderPreparationDeadline);
        Assert.Empty(s.Tick(At(6)));
        var timeout = s.Tick(At(7));
        Assert.Equal(new[] { "a", "b", "x", "y", "z" }, CompletionTargets(timeout));
        One(timeout, ActionKind.BatchCompleted);
        Assert.Equal(Outcome.NotExecuted, Main(s, "a").Outcome);
        Assert.Equal(Outcome.NotExecuted, Main(s, "b").Outcome);
        Assert.Equal(Outcome.SkippedWholesaleB, Main(s, "c").Outcome);
        Assert.Equal(Outcome.NotExecuted, Main(s, "d").Outcome);
        Assert.False(Main(s, "d").CompletionActionRequested);
        Assert.True(s.IsTerminal);
    }

    [Theory]
    [InlineData(3, 10)]
    [InlineData(5, 12)]
    public void LaterPreparationTimeoutDoesNotInterruptPreviousIndependentFinishing(int missingAt, int deadline)
    {
        var s = Ready(new(HolderPreparationWaitSeconds: 7));
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        s.Register("b", Wholesale.A, At(0));
        Gather(s, r, "a", 1);
        Release(s, r, "a", "x", 2);
        if (missingAt == 3) s.SetAvailable("x", false, At(3));
        Release(s, r, "a", "y", 4);
        if (missingAt == 5) s.SetAvailable("x", false, At(5));
        Assert.Equal(At(deadline), s.Snapshot().HolderPreparationDeadline);
        Release(s, r, "a", "z", 5);
        Assert.Equal(MainPhase.Finishing, Main(s, "a").Phase);
        Assert.Equal(At(deadline), s.Snapshot().HolderPreparationDeadline);
        Assert.Empty(s.Tick(At(deadline - 1)));
        var close = s.Tick(At(deadline));
        Assert.Equal(new[] { "b" }, CompletionTargets(close));
        Assert.DoesNotContain(close, a => a.Kind is ActionKind.StopMain or ActionKind.EndRound or ActionKind.BatchCompleted);
        Assert.Equal(MainPhase.Finishing, Main(s, "a").Phase);
        Assert.Equal(new[] { "a", "x", "y", "z" }, CompletionTargets(Event(s, r, "a", EventKind.HostSucceeded, 13)));
        Assert.True(s.IsTerminal);
    }

    [Theory]
    [InlineData(8, 116)]
    [InlineData(14, 122)]
    public void GatheringOfflineRecoveryUsesOwnTimerAndTimeoutConcludesOnlyCurrentRound(int preparation, int deadline)
    {
        var s = Ready(new(HolderPreparationWaitSeconds: preparation, GatheringRecoveryWaitSeconds: 5));
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        s.Register("b", Wholesale.A, At(0));
        Event(s, r, "a", EventKind.HostReady, 1);
        Assert.Empty(s.Tick(At(100))); // 普通寻路仍在推进，不套集合下线时长。
        s.SetAvailable("x", false, At(101));
        Assert.Equal(At(106), Position(s, "x").RecoveryDeadline);
        s.SetAvailable("x", true, At(102));
        Assert.Equal(At(106), Position(s, "x").RecoveryDeadline);
        Event(s, r, "x", EventKind.HolderPositioned, 104, seat: 4);
        Assert.Null(Position(s, "x").RecoveryDeadline);
        Assert.Empty(s.Tick(At(107)));

        s.SetAvailable("y", false, At(108));
        Assert.Equal(At(113), Position(s, "y").RecoveryDeadline);
        Assert.Equal(At(deadline), s.Snapshot().HolderPreparationDeadline);
        var timeout = s.Tick(At(113));
        Assert.Equal("gathering_recovery_timeout", One(timeout, ActionKind.EndRound).Reason);
        Assert.Equal(3, timeout.Count(a => a.Kind == ActionKind.ReleaseHolder));
        Assert.Empty(CompletionTargets(timeout)); // 等主号实际配置组终态，不把超时当物理完成。
        Assert.Equal(MainPhase.Ending, Main(s, "a").Phase);
        foreach (var holder in HolderUids) Event(s, r, holder, EventKind.HolderReleased, 114);
        Assert.Equal("b", s.Snapshot().SelectedMainUid);
        Assert.Equal(At(deadline), s.Snapshot().HolderPreparationDeadline);
        var result = One(Event(s, r, "a", EventKind.HostFailed, 115), ActionKind.CompletionAction);
        Assert.Equal(Outcome.Failed, result.Outcome);
        Assert.Equal("a", result.Uid);
        Assert.Equal("b", One(s.SetAvailable("y", true, At(deadline - 1)), ActionKind.StartRound).MainUid);
    }

    [Fact]
    public void ActualWorldExitBeforeHostArrivalInvalidatesOnlyAffectedAreaNotTransportLoss()
    {
        var s = Ready();
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        Gather(s, r, "a", 1);
        Assert.Empty(s.SetAvailable("x", false, At(2)));
        Assert.False(Position(s, "x").Invalidated);
        Event(s, r, "x", EventKind.HolderRecovering, 3);
        Assert.Equal(HolderPhase.Recovering, Position(s, "x").Phase);
        Assert.Empty(s.Tick(At(1998)));
        Assert.Equal(HolderPhase.Recovering, Position(s, "y").Phase);
        Assert.Equal(HolderPhase.Recovering, Position(s, "z").Phase);
        // 旧端不带入世号，同样只能由各人实际复验刷新驻留。
        Assert.Empty(Event(s, r, "y", EventKind.HolderPositioned, 1999, seat: 2));
        Assert.Empty(Event(s, r, "z", EventKind.HolderPositioned, 1999, seat: 3));
        Assert.Empty(s.Tick(At(2000)));
        var exit = Event(s, r, "x", EventKind.HolderExitedWorld, 2001);
        var skip = One(exit, ActionKind.SkipRegion);
        Assert.Equal("a", skip.Uid);
        Assert.Equal("x", skip.HolderUid);
        Assert.Equal(4, skip.Seat);
        One(exit, ActionKind.ReleaseHolder);
        Assert.Equal(HolderPhase.Positioned, Position(s, "y").Phase);
        Assert.Equal(HolderPhase.Positioned, Position(s, "z").Phase);
        Event(s, r, "x", EventKind.HolderReleased, 2002);
        Release(s, r, "a", "y", 2003);
        Release(s, r, "a", "z", 2004);
        var complete = One(Event(s, r, "a", EventKind.HostSucceeded, 2005), ActionKind.CompletionAction);
        Assert.Equal(Outcome.Partial, complete.Outcome);
        Assert.Equal(new[] { "x" }, Main(s, "a").InvalidHolderUids.ToArray());
        Assert.Equal(Outcome.Partial, Main(s, "a").Outcome);
    }

    [Fact]
    public void ReentryRejectsOldExitAndReleaseThenLosingOnlyTheNewSeatDoesNotBlockGathering()
    {
        var s = Pool(5, new(GatheringRecoveryWaitSeconds: 4));
        var first = Round(s);
        Event(s, first, "a", EventKind.HostReady, 1);
        s.ApplyRoundEvent(first, "x", EventKind.HolderPositioning, At(2), seat: 2, visit: 1);
        Assert.Equal(2, Position(s, "x").Seat);
        s.ApplyRoundEvent(first, "x", EventKind.HolderExitedWorld, At(3), visit: 1);
        Assert.Equal(At(7), Position(s, "x").RecoveryDeadline);
        Assert.Equal(0, Position(s, "x").Seat);
        s.ApplyRoundEvent(first, "x", EventKind.HolderPositioned, At(3), seat: 2, visit: 1);
        Assert.False(Position(s, "x").WasPositioned);
        s.ApplyRoundEvent(first, "x", EventKind.HolderPositioned, At(4), seat: 4, visit: 2);
        var actual = Position(s, "x");
        Assert.Equal(2L, actual.Visit);
        Assert.Equal(4, actual.Seat);
        Assert.Null(actual.RecoveryDeadline);
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(MainUids.Concat(HolderUids).Concat(["h4", "h5"]), At(4));
        foreach (var stale in new[] { EventKind.HolderPositioning, EventKind.HolderPositioned,
                     EventKind.HolderExitedWorld, EventKind.HolderReleased })
            Assert.Empty(s.ApplyRoundEvent(first, "x", stale, At(5), seat: 2, visit: 1));
        Assert.Equal(actual, Position(s, "x"));
        Assert.Equal(first, s.Snapshot().OwnerOf("x")!.RoundId);

        var exit = s.ApplyRoundEvent(first, "x", EventKind.HolderExitedWorld, At(6), visit: 2);
        Assert.Equal("x", One(exit, ActionKind.SkipRegion).HolderUid);
        Assert.Equal("x", One(exit, ActionKind.ReleaseHolder).Uid);
        Assert.Null(Position(s, "x").RecoveryDeadline);
        Assert.False(Position(s, "x").PhysicallyReleased);
        Assert.False(Position(s, "x").HandedOff);
        Assert.Empty(s.Tick(At(12)));
        Assert.Equal(MainPhase.Gathering, Main(s, "a").Phase);
        Assert.Equal(1, s.Snapshot().RoundsStarted);
        var released = s.ApplyRoundEvent(first, "x", EventKind.HolderReleased, At(13), visit: 2);
        var second = One(released, ActionKind.StartRound);
        Assert.Equal(new[] { "x", "h4", "h5" }, second.HolderUids);
        Assert.Empty(s.ApplyRoundEvent(first, "x", EventKind.HolderReleased, At(13), visit: 2));
        Assert.Equal(second.RoundId, s.Snapshot().OwnerOf("x")!.RoundId);
        s.ApplyRoundEvent(first, "y", EventKind.HolderPositioned, At(14), seat: 2, visit: 1);
        One(s.ApplyRoundEvent(first, "z", EventKind.HolderPositioned, At(15), seat: 3, visit: 1), ActionKind.BeginCollecting);
        Assert.Equal(Outcome.Partial, One(Event(s, first, "a", EventKind.HostSucceeded, 16), ActionKind.CompletionAction).Outcome);
        Assert.Equal(new[] { "x" }, Main(s, "a").InvalidHolderUids);
        Assert.Equal(MainPhase.Preparing, Main(s, "b").Phase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndingDuringReentryRetainsLatestVisitWithoutReopeningTheSeat(bool settled)
    {
        var s = Ready();
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        Event(s, r, "a", EventKind.HostReady, 1);
        s.ApplyRoundEvent(r, "x", EventKind.HolderPositioning, At(2), seat: 2, visit: 1);
        s.ApplyRoundEvent(r, "x", EventKind.HolderExitedWorld, At(3), visit: 1);
        s.StopMember("a", At(4));
        if (settled) Event(s, r, "a", EventKind.HostCancelled, 5);
        s.ApplyRoundEvent(r, "x", EventKind.HolderRecovering, At(6), visit: 2);
        Assert.Equal(2L, Position(s, "x").Visit);
        Assert.Equal(HolderPhase.Releasing, Position(s, "x").Phase);
        Assert.Empty(s.ApplyRoundEvent(r, "x", EventKind.HolderReleased, At(7), visit: 1));
        Assert.False(Position(s, "x").PhysicallyReleased);
        Assert.Equal(r, s.Snapshot().OwnerOf("x")!.RoundId);
        s.ApplyRoundEvent(r, "x", EventKind.HolderReleased, At(8), visit: 2);
        Assert.Equal(HolderPhase.Released, Position(s, "x").Phase);
        Assert.Null(s.Snapshot().OwnerOf("x"));
    }

    private static (ArtifactsGroupPurchaseState State, string RoundId) CollectWithObservations()
    {
        var s = Pool(5);
        var r = Round(s);
        Event(s, r, "a", EventKind.HostReady, 1);
        for (var i = 0; i < HolderUids.Length; i++)
            s.ApplyRoundEvent(r, HolderUids[i], EventKind.HolderPositioned, At(3), seat: i + 2, visit: 2,
                observationId: 41, observedAfterUtc: At(2));
        Assert.Equal(MainPhase.Collecting, Main(s, "a").Phase);
        return (s, r);
    }

    [Fact]
    public void ReplayedStandingCannotRenewTheOriginalObservationEvenAcrossRestore()
    {
        var (s, r) = CollectWithObservations();
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(MainUids.Concat(HolderUids).Concat(["h4", "h5"]), At(4));
        void Standing(int at, long id, int observed) => s.ApplyRoundEvent(r, "x", EventKind.HolderPositioned,
            At(at), seat: 2, visit: 2, observationId: id, observedAfterUtc: At(observed));
        Standing(18, 41, 2);
        Standing(23, 41, 23);
        Standing(23, 40, 23);
        Assert.Equal(At(2), Position(s, "x").LastPositionedAtUtc);
        Assert.Equal(HolderPhase.Recovering, Position(s, "x").Phase);
        Standing(24, 42, 3); // 首次送达也已过期。
        Assert.Equal(HolderPhase.Recovering, Position(s, "x").Phase);
        Standing(25, 43, 24);
        Assert.Equal(HolderPhase.Positioned, Position(s, "x").Phase);
        s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(26), "x", 2, visit: 2, observedByUtc: At(26));
        s.ApplyRoundEvent(r, "a", EventKind.RegionHandoffComplete, At(26), "x", 2, visit: 2);
        Standing(27, 43, 27);
        Assert.False(Position(s, "x").HandedOff);
        Standing(28, 44, 27);
        Assert.True(Position(s, "x").HandedOff);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DelayedArrivalCanProveHandoffAfterTheOriginalExitAndJobEnd(bool jobEndedFirst)
    {
        var (s, r) = CollectWithObservations();
        if (jobEndedFirst)
        {
            s.ApplyRoundEvent(r, "x", EventKind.HolderRecovering, At(7), visit: 2);
            s.ApplyRoundEvent(r, "x", EventKind.HolderReleased, At(8), visit: 2);
        }
        var left = s.ApplyRoundEvent(r, "x", EventKind.HolderExitedWorld, At(9), seat: 2, visit: 2, observedAfterUtc: At(7));
        Assert.DoesNotContain(left, a => a.Kind == ActionKind.SkipRegion);
        if (!jobEndedFirst) s.ApplyRoundEvent(r, "x", EventKind.HolderReleased, At(10), visit: 2);
        s.ApplyRoundEvent(r, "a", EventKind.RegionHandoffComplete, At(11), "x", 2, visit: 2);
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(MainUids.Concat(HolderUids).Concat(["h4", "h5"]), At(12));
        s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(13), "x", 3, visit: 2, observedByUtc: At(5));
        s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(13), "x", 2, visit: 1, observedByUtc: At(5));
        Assert.False(Position(s, "x").MainReached);
        Assert.False(Position(s, "x").HandedOff);
        Assert.Equal(r, s.Snapshot().OwnerOf("x")!.RoundId);
        var arrived = s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(14), "x", 2, visit: 2, observedByUtc: At(5));
        Assert.Equal(At(7), Position(s, "x").ExitedAfterUtc);
        Assert.True(Position(s, "x").HandedOff);
        Assert.Empty(Main(s, "a").InvalidHolderUids);
        Assert.Equal(One(arrived, ActionKind.StartRound).RoundId, s.Snapshot().OwnerOf("x")!.RoundId);
    }

    [Theory]
    [InlineData(1, 7)] // 早于服务器首次收到该席位的站位证明。
    [InlineData(null, 7)]
    [InlineData(5, null)]
    [InlineData(7, 7)]
    [InlineData(8, 7)]
    public void MissingOrOverlappingEvidenceExpiresOnlyTheAffectedRegion(int? arrival, int? exit)
    {
        var (s, r) = CollectWithObservations();
        s.ApplyRoundEvent(r, "x", EventKind.HolderExitedWorld, At(9), seat: 2, visit: 2,
            observedAfterUtc: exit.HasValue ? At(exit.Value) : null);
        s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(11), "x", 2, visit: 2,
            observedByUtc: arrival.HasValue ? At(arrival.Value) : null);
        s.ApplyRoundEvent(r, "a", EventKind.RegionHandoffComplete, At(12), "x", 2, visit: 2);
        s.ApplyRoundEvent(r, "a", EventKind.RegionHandoffComplete, At(28), "x", 2, visit: 2);
        Assert.False(Position(s, "x").HandedOff);
        Assert.False(Position(s, "x").Invalidated);
        Assert.Equal("x", One(s.Tick(At(29)), ActionKind.SkipRegion).HolderUid);
        Assert.Equal(new[] { "x" }, Main(s, "a").InvalidHolderUids);
        Assert.Equal(MainPhase.Collecting, Main(s, "a").Phase);
        Assert.Equal(r, s.Snapshot().OwnerOf("x")!.RoundId);
        Assert.False(Position(s, "x").PhysicallyReleased);
        Assert.False(Position(s, "x").HandedOff);
    }

    [Fact]
    public void FreshHolderObservationIsRequiredAfterSilenceAndTemporaryRecognitionFailureDoesNotStartOfflineTimer()
    {
        var s = Ready(new(GatheringRecoveryWaitSeconds: 1));
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        Event(s, r, "a", EventKind.HostReady, 1);
        s.ApplyRoundEvent(r, "x", EventKind.HolderRecovering, At(2), reason: "席位暂未确认", visit: 1);
        Assert.Null(Position(s, "x").RecoveryDeadline);
        Assert.Empty(s.Tick(At(4)));
        s.ApplyRoundEvent(r, "x", EventKind.HolderPositioned, At(5), seat: 2, visit: 1);
        s.SetAvailable("x", false, At(6));
        s.SetAvailable("x", true, At(7));
        s.ApplyRoundEvent(r, "y", EventKind.HolderPositioned, At(8), seat: 3, visit: 1);
        s.ApplyRoundEvent(r, "z", EventKind.HolderPositioned, At(8), seat: 4, visit: 1);
        Assert.Equal(MainPhase.Gathering, Main(s, "a").Phase);
        Assert.Equal(HolderPhase.Recovering, Position(s, "x").Phase);
        Assert.True(Position(s, "x").WasPositioned);
        Assert.False(Position(s, "x").Invalidated);
        Assert.Null(Position(s, "x").RecoveryDeadline);
        One(s.ApplyRoundEvent(r, "x", EventKind.HolderPositioned, At(9), seat: 2, visit: 1), ActionKind.BeginCollecting);

        // 只有另外两人复验，主号同步不能刷新 x 的驻留。
        s.ApplyRoundEvent(r, "y", EventKind.HolderPositioned, At(21), seat: 3, visit: 1);
        s.ApplyRoundEvent(r, "z", EventKind.HolderPositioned, At(21), seat: 4, visit: 1);
        s.SetAvailability(MainUids.Concat(HolderUids), At(30));
        Assert.Equal(At(9), Position(s, "x").LastPositionedAtUtc);
        Assert.Equal(HolderPhase.Recovering, Position(s, "x").Phase);
        Assert.Equal(HolderPhase.Positioned, Position(s, "y").Phase);
        Assert.Equal(HolderPhase.Positioned, Position(s, "z").Phase);
        Assert.Empty(s.ApplyRoundEvent(r, "a", EventKind.RegionHandoffComplete, At(31), "x", 2, visit: 1));
        Assert.Empty(s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(31), "x", 3, visit: 1));
        Assert.Empty(s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(31), "x", 2, visit: 2));
        Assert.False(Position(s, "x").MainReached);
        Assert.Empty(s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(31), "x", 2, visit: 1));
        Assert.False(Position(s, "x").HandedOff);
        One(s.ApplyRoundEvent(r, "x", EventKind.HolderPositioned, At(32), seat: 2, visit: 1), ActionKind.ReleaseHolder);
        Assert.True(Position(s, "x").HandedOff);
        Assert.False(Position(s, "x").PhysicallyReleased);
    }

    [Fact]
    public void UnexpectedSeatAndUnconfirmedArrivalCannotBecomeASuccessfulHandoffOnExit()
    {
        var s = Ready();
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        Event(s, r, "a", EventKind.HostReady, 1);
        for (var i = 0; i < HolderUids.Length; i++)
            s.ApplyRoundEvent(r, HolderUids[i], EventKind.HolderPositioned, At(2), seat: i + 2, visit: 1);
        s.ApplyRoundEvent(r, "x", EventKind.HolderPositioned, At(3), seat: 4, visit: 1);
        Assert.Equal(2, Position(s, "x").Seat);
        Assert.Equal(HolderPhase.Recovering, Position(s, "x").Phase);
        Assert.Equal(HolderPhase.Positioned, Position(s, "z").Phase);
        s.SetAvailable("x", false, At(4));
        s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(5), "x", 2, visit: 1);
        Assert.True(Position(s, "x").MainReached);
        Assert.False(Position(s, "x").PositionConfirmedAtArrival);
        Assert.Empty(s.ApplyRoundEvent(r, "a", EventKind.RegionHandoffComplete, At(6), "x", 2, visit: 1));
        s.SetAvailable("x", true, At(7));
        var left = s.ApplyRoundEvent(r, "x", EventKind.HolderExitedWorld, At(8), visit: 1);
        Assert.Equal("x", One(left, ActionKind.SkipRegion).HolderUid);
        Assert.True(Position(s, "x").Invalidated);
        Assert.False(Position(s, "x").HandedOff);
        Assert.Equal(r, s.Snapshot().OwnerOf("x")!.RoundId);
    }

    [Fact]
    public void ActualExitAfterArrivalWaitsForHandoffWithoutRedispatchingTheSameHolder()
    {
        var s = Pool(5);
        var r = Round(s);
        Event(s, r, "a", EventKind.HostReady, 1);
        for (var i = 0; i < HolderUids.Length; i++)
            s.ApplyRoundEvent(r, HolderUids[i], EventKind.HolderPositioned, At(2), seat: i + 2, visit: 2);
        s.ApplyRoundEvent(r, "a", EventKind.HostReachedRegion, At(3), "x", 2, visit: 2);
        Assert.Empty(s.ApplyRoundEvent(r, "x", EventKind.HolderExitedWorld, At(4), visit: 2));
        Assert.Empty(s.ApplyRoundEvent(r, "x", EventKind.HolderReleased, At(5), visit: 2));
        Assert.Empty(s.ApplyRoundEvent(r, "a", EventKind.RegionHandoffComplete, At(6), "x", 2, visit: 1));
        Assert.True(Position(s, "x").PhysicallyReleased);
        Assert.False(Position(s, "x").Invalidated);
        Assert.False(Position(s, "x").HandedOff);
        Assert.Equal(r, s.Snapshot().OwnerOf("x")!.RoundId);
        var next = One(s.ApplyRoundEvent(r, "a", EventKind.RegionHandoffComplete, At(7), "x", 2, visit: 2), ActionKind.StartRound);
        Assert.True(Position(s, "x").HandedOff);
        Assert.Equal(next.RoundId, s.Snapshot().OwnerOf("x")!.RoundId);
    }

    [Fact]
    public void StopPreviousMainIsIndependentAndStopBatchCannotReviveFromLateResults()
    {
        var s = Ready();
        var a = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        s.Register("b", Wholesale.A, At(0));
        Gather(s, a, "a", 1);
        var b = One(ReleaseAll(s, a, "a", 2), ActionKind.StartRound).RoundId;
        var stopA = s.StopMember("a", At(3));
        Assert.Equal("a", One(stopA, ActionKind.StopMain).Uid);
        Assert.DoesNotContain(stopA, action => action.Kind == ActionKind.ReleaseHolder);
        Assert.Empty(CompletionTargets(Event(s, a, "a", EventKind.HostSucceeded, 4)));
        Assert.Equal(Outcome.Cancelled, Main(s, "a").Outcome);
        Assert.Equal(b, Round(s));
        var stopAll = s.Stop(At(5));
        Assert.Equal("b", One(stopAll, ActionKind.StopMain).Uid);
        Assert.Empty(s.Register("d", Wholesale.A, At(6)));
        Assert.Empty(CompletionTargets(Event(s, b, "b", EventKind.HostSucceeded, 7)));
        foreach (var holder in HolderUids.Take(2)) Event(s, b, holder, EventKind.HolderReleased, 8);
        var end = Event(s, b, "z", EventKind.HolderReleased, 8);
        One(end, ActionKind.BatchCompleted);
        Assert.Empty(CompletionTargets(end));
        Assert.True(s.IsTerminal);
        Assert.All(s.Snapshot().Mains, main => Assert.Equal(Outcome.Cancelled, main.Outcome));
        Assert.Empty(s.Tick(At(7200)));
    }

    [Fact]
    public void ANewStopRevokesTheManualRetryRecoveredFromTheOriginalRound()
    {
        var s = Ready();
        var round = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        One(s.StopMember("a", At(1)), ActionKind.StopMain);
        Event(s, round, "a", EventKind.HostCancelled, 2);
        One(s.RequestManual(["a"], false, false, At(3)), ActionKind.RetryQueued);
        Assert.Empty(s.Register("a", Wholesale.B, At(4), explicitUserRequest: true));
        Assert.Equal(new ArtifactsGroupPurchaseRetry(false, false), Main(s, "a").RetryAfterRelease);

        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(MainUids.Concat(HolderUids), At(4));
        Assert.NotNull(Main(s, "a").RetryAfterRelease);
        s.StopMember("a", At(5));
        foreach (var holder in HolderUids)
            Assert.DoesNotContain(Event(s, round, holder, EventKind.HolderReleased, 6), a => a.Kind == ActionKind.ManualOnline);
        Assert.Null(Main(s, "a").RetryAfterRelease);
        Assert.Equal(Outcome.Cancelled, Main(s, "a").Outcome);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MakeupCanWaitForSuccessfulRoundReleaseOrStoppedIndependentTail(bool stoppedTail, bool stopAgain)
    {
        var s = Ready();
        s.RequestManual(["a"], false, true, At(0));
        var old = One(s.Register("a", Wholesale.A, At(1)), ActionKind.StartRound).RoundId;
        Gather(s, old, "a", 2);
        if (stoppedTail)
        {
            ReleaseAll(s, old, "a", 3);
            Assert.Empty(s.Snapshot().ActiveRounds);
            One(s.StopMember("a", At(4)), ActionKind.StopMain);
        }
        else
        {
            One(Event(s, old, "a", EventKind.HostSucceeded, 4), ActionKind.CompletionAction);
            Assert.Equal(Outcome.Succeeded, Main(s, "a").Outcome);
            Assert.Equal(old, s.Snapshot().OwnerOf("x")!.RoundId);
        }
        One(s.RequestManual(["a"], true, false, At(5)), ActionKind.RetryQueued);
        One(s.RequestManual(["a"], false, true, At(6)), ActionKind.RetryQueued);
        Assert.Equal(new ArtifactsGroupPurchaseRetry(false, true), Main(s, "a").RetryAfterRelease);
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(MainUids.Concat(HolderUids), At(7));
        if (stopAgain) s.StopMember("a", At(8));
        var released = new List<ArtifactsGroupPurchaseAction>();
        if (stoppedTail) released.AddRange(Event(s, old, "a", EventKind.HostSucceeded, 9));
        else foreach (var uid in HolderUids) released.AddRange(Event(s, old, uid, EventKind.HolderReleased, 9));
        var previous = stoppedTail ? Outcome.Cancelled : Outcome.Succeeded;
        if (stopAgain)
        {
            Assert.DoesNotContain(released, a => a.Kind is ActionKind.ManualOnline or ActionKind.StartRound);
            Assert.True(s.IsTerminal);
            Assert.Equal(previous, Main(s, "a").Outcome);
            return;
        }
        Assert.Equal("a", One(released, ActionKind.ManualOnline).Uid);
        Assert.Equal(previous, Assert.Single(s.Snapshot().PreviousMains).Outcome);
        Assert.Equal("a", Assert.Single(s.Snapshot().PendingQueue));
        Assert.True(Main(s, "a").RunCompletionAction);
        Assert.False(Main(s, "a").RunWaitingTask);
        Assert.False(Main(s, "a").Registered);
        Assert.Empty(s.Tick(At(10)));
        Assert.NotEqual(old, One(s.Register("a", Wholesale.B, At(11)), ActionKind.StartRound).RoundId);
        Assert.Empty(Event(s, old, "a", EventKind.HostCancelled, 12));
        Assert.Equal(2, s.Snapshot().RoundsStarted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParallelFinalChoiceComesFromLastDispatchEvenWhenItsHostEndsFirst(bool lastChoice)
    {
        string[] holders = [.. HolderUids, "h4", "h5", "h6", "spare"];
        var s = new ArtifactsGroupPurchaseState(["a", "b", .. holders], ["a", "b"], holders);
        foreach (var uid in holders) s.Register(uid, Wholesale.Unknown, At(0));
        s.RequestManual(["a"], false, !lastChoice, At(1));
        s.RequestManual(["b"], false, lastChoice, At(1));
        var a = One(s.Register("a", Wholesale.A, At(2)), ActionKind.StartRound);
        var b = One(s.Register("b", Wholesale.A, At(3)), ActionKind.StartRound);
        Assert.Equal(2, s.Snapshot().ActiveRounds.Count);
        var lastHost = One(Event(s, b.RoundId, "b", EventKind.HostSucceeded, 4), ActionKind.CompletionAction);
        Assert.Equal(lastChoice, lastHost.RunCompletionAction);
        foreach (var uid in b.HolderUids) Assert.Empty(CompletionTargets(Event(s, b.RoundId, uid, EventKind.HolderReleased, 5)));
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(holders.Concat(["a", "b"]), At(6));
        Assert.Equal(!lastChoice, One(Event(s, a.RoundId, "a", EventKind.HostPartial, 7), ActionKind.CompletionAction).RunCompletionAction);
        var done = a.HolderUids.SelectMany(uid => Event(s, a.RoundId, uid, EventKind.HolderReleased, 8)).ToArray();
        One(done, ActionKind.BatchCompleted);
        Assert.Equal(holders[..6].Order(), CompletionTargets(done));
        Assert.All(done.Where(action => action.Kind == ActionKind.CompletionAction), action => Assert.Equal(lastChoice, action.RunCompletionAction));
        Assert.False(Holder(s, "spare").CompletionActionRequested);
        Assert.Empty(Event(s, b.RoundId, "b", EventKind.HostFailed, 9));
        Assert.Equal(Outcome.Partial, Main(s, "a").Outcome);
        Assert.Equal(Outcome.Succeeded, Main(s, "b").Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ZeroRoundHolderChoiceFollowsTheLastValidPlanRatherThanLastRegistration(bool lastChoice)
    {
        var s = Create(new(0, 0, 4));
        s.RequestManual(["b"], false, !lastChoice, At(0));
        s.RequestManual(["a"], false, lastChoice, At(1));
        s.RequestManual(["d"], false, !lastChoice, At(1));
        s.StopMember("d", At(1));
        s.Register("a", Wholesale.B, At(2));
        s.Register("b", Wholesale.A, At(3));
        s.RequestManual(["b"], false, !lastChoice, At(4));
        Assert.Equal(new[] { "b", "a" }, s.Snapshot().PendingQueue);
        Assert.Equal(At(6), s.Snapshot().HolderPreparationDeadline);
        var done = s.Tick(At(6));
        One(done, ActionKind.BatchCompleted);
        Assert.Equal(0, s.Snapshot().RoundsStarted);
        Assert.Equal(new[] { "a", "b", "x", "y", "z" }, CompletionTargets(done));
        Assert.All(done.Where(a => a.Kind == ActionKind.CompletionAction), action =>
            Assert.Equal(action.Uid == "b" ? !lastChoice : lastChoice, action.RunCompletionAction));
        Assert.Empty(s.Tick(At(7)));
    }

    [Fact]
    public void ManuallyWithdrawnHolderIsNotRestartedByAutoOnlineButCanResumeByNewExplicitIntent()
    {
        var s = Ready();
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        Event(s, r, "a", EventKind.HostReady, 1);
        One(s.StopMember("x", At(2)), ActionKind.StopHolder);
        Assert.True(Holder(s, "x").Withdrawn);
        s.SetAvailable("x", true, At(3));
        Assert.Empty(s.Register("x", Wholesale.Unknown, At(3)));
        Assert.Empty(Event(s, r, "x", EventKind.HolderReleased, 4));
        Assert.Empty(Event(s, r, "x", EventKind.HolderPositioned, 4, seat: 4));
        Assert.True(Position(s, "x").PhysicallyReleased);
        var resumed = One(s.Register("x", Wholesale.Unknown, At(5), explicitUserRequest: true), ActionKind.RecoverHolder);
        Assert.Equal(r, resumed.RoundId);
        Event(s, r, "x", EventKind.HolderPositioned, 6, seat: 4);
        Event(s, r, "y", EventKind.HolderPositioned, 6, seat: 2);
        One(Event(s, r, "z", EventKind.HolderPositioned, 6, seat: 3), ActionKind.BeginCollecting);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void ManualBatchOnlyRunsSelectedMainsInRoomOrderAndIgnoresWholesaleB(int count)
    {
        // 同次请求反序回执，等三小号就绪时主号均已正式登记，才能检验同条件下的名单顺序。
        var s = Create();
        var selected = MainUids.TakeLast(count).ToArray();
        var request = s.RequestManual(selected.Reverse(), false, false, At(1), MainUids.Concat(HolderUids));
        One(request, ActionKind.BatchStarted);
        Assert.Equal(selected, request.Where(a => a.Kind == ActionKind.ManualOnline).Select(a => a.Uid));
        Assert.DoesNotContain(request, a => a.Kind == ActionKind.StartRound);
        Assert.Equal(selected, s.Snapshot().PendingQueue);
        foreach (var uid in MainUids.Except(selected))
            Assert.Empty(s.Register(uid, Wholesale.A, At(2)));
        foreach (var uid in selected.Reverse())
        {
            var registration = s.Register(uid, Wholesale.B, At(2));
            Assert.DoesNotContain(registration, a => a.Kind is ActionKind.StartWaitingTask or ActionKind.CompletionAction);
        }
        Assert.Equal(selected, s.Snapshot().PendingQueue);
        foreach (var holder in HolderUids) s.Register(holder, Wholesale.Unknown, At(2));
        foreach (var uid in selected)
        {
            var round = Round(s);
            Assert.Equal(uid, s.Snapshot().CurrentRound!.MainUid);
            Assert.True(Main(s, uid).Manual);
            Gather(s, round, uid, 3);
            var release = ReleaseAll(s, round, uid, 4);
            Assert.Empty(CompletionTargets(release));
            var done = Event(s, round, uid, EventKind.HostSucceeded, 5);
            Assert.Equal(uid == selected[^1] ? new[] { uid }.Concat(HolderUids).Order().ToArray() : new[] { uid }, CompletionTargets(done));
            Assert.All(done.Where(a => a.Kind == ActionKind.CompletionAction), a => Assert.Equal(false, a.RunCompletionAction));
        }
        Assert.True(s.IsTerminal);
        Assert.Equal(count, s.Snapshot().RoundsStarted);
        Assert.All(s.Snapshot().Mains.Where(m => !selected.Contains(m.Uid)), m =>
        {
            Assert.False(m.Participating);
            Assert.False(m.Registered);
            Assert.Equal(Outcome.None, m.Outcome);
            Assert.False(m.CompletionActionRequested);
        });
    }

    [Fact]
    public void ResetCancelledMainRejoinsAtNormalTailOnceWithoutReplayingPreviousWork()
    {
        var s = Ready();
        var first = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound);
        s.Register("b", Wholesale.A, At(1));
        s.Register("c", Wholesale.B, At(1));
        s.RequestManual(["d"], false, true, At(2));
        s.Register("d", Wholesale.B, At(2));
        s.StopMember("b", At(3));
        var cancelled = Main(s, "b");
        Assert.Empty(s.Register("b", Wholesale.A, At(4)));
        Assert.Equal(cancelled, Main(s, "b")); // 普通心跳不是经房间核实的新上线授权，不能复活单独停止。
        var original = s.Snapshot();
        Assert.Empty(s.ResetMembers(["b"], At(4)));
        Assert.Empty(s.ResetMembers(["b"], At(4)));
        Assert.Equal(cancelled, Assert.Single(s.Snapshot().PreviousMains));
        Assert.False(Main(s, "b").Participating);
        Assert.Equal(original.PendingQueue, s.Snapshot().PendingQueue);
        Assert.Equal(original.Holders, s.Snapshot().Holders);
        foreach (var other in original.Mains.Where(m => m.Uid != "b")) Assert.Equal(other, Main(s, other.Uid));

        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(MainUids.Concat(HolderUids), At(5));
        Assert.Empty(s.Register("b", Wholesale.A, At(6)));
        Assert.False(Main(s, "b").Registered);
        One(s.Register("b", Wholesale.A, At(7), explicitUserRequest: true), ActionKind.StartWaitingTask);
        Assert.Empty(s.Register("b", Wholesale.A, At(8), explicitUserRequest: true));
        Assert.Equal(new[] { "d", "b" }, s.Snapshot().PendingQueue);
        Assert.Equal(first.RoundId, Round(s));
        Gather(s, first.RoundId, "a", 9);
        var next = One(ReleaseAll(s, first.RoundId, "a", 10), ActionKind.StartRound);
        Assert.Equal("d", next.MainUid);
        Gather(s, next.RoundId, "d", 11);
        var resumed = One(ReleaseAll(s, next.RoundId, "d", 12), ActionKind.StartRound);
        Assert.Equal("b", resumed.MainUid);
        Assert.False(Main(s, "b").Manual);
        Assert.Empty(s.Snapshot().PendingQueue);
        Assert.Single(s.Snapshot().PreviousMains);
    }

    [Fact]
    public void ManualPriorityPreservesOccupyingMainAndExistingQueueWhileUpdatingWaitingChoiceOnce()
    {
        var s = Ready();
        var a = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        s.Register("d", Wholesale.A, At(1));
        s.RequestManual(["c"], false, false, At(2));
        Assert.Empty(s.Register("c", Wholesale.B, At(3)));
        s.RequestManual(["b"], false, false, At(4));
        s.Register("b", Wholesale.A, At(5));
        var updated = s.RequestManual(["c"], true, true, At(6));
        Assert.Equal("c", One(updated, ActionKind.StartWaitingTask).Uid);
        Assert.DoesNotContain(s.RequestManual(["c"], true, true, At(7)), x => x.Kind == ActionKind.StartWaitingTask);
        One(s.RequestManual(["a"], true, false, At(7)), ActionKind.PrioritizeRound); // 优先接管原轮，不重复派工。
        Assert.Equal(a, Round(s));
        Assert.True(Main(s, "a").Manual);
        Assert.Equal(new[] { "c", "b", "d" }, s.Snapshot().PendingQueue);
        Gather(s, a, "a", 8);
        var c = One(ReleaseAll(s, a, "a", 9), ActionKind.StartRound);
        Assert.Equal("c", c.MainUid);
        Assert.Equal(MainPhase.Finishing, Main(s, "a").Phase);
        Assert.Equal(false, One(Event(s, a, "a", EventKind.HostSucceeded, 10), ActionKind.CompletionAction).RunCompletionAction);
        Gather(s, c.RoundId, "c", 11);
        var b = One(ReleaseAll(s, c.RoundId, "c", 12), ActionKind.StartRound);
        Assert.Equal("b", b.MainUid);
        Assert.Equal(true, One(Event(s, c.RoundId, "c", EventKind.HostSucceeded, 13), ActionKind.CompletionAction).RunCompletionAction);
        Gather(s, b.RoundId, "b", 14);
        var d = One(ReleaseAll(s, b.RoundId, "b", 15), ActionKind.StartRound);
        Assert.Equal("d", d.MainUid);
        Assert.Equal(false, One(Event(s, b.RoundId, "b", EventKind.HostSucceeded, 16), ActionKind.CompletionAction).RunCompletionAction);
        Gather(s, d.RoundId, "d", 17);
        ReleaseAll(s, d.RoundId, "d", 18);
        var done = Event(s, d.RoundId, "d", EventKind.HostSucceeded, 19);
        Assert.Equal(new[] { "d", "x", "y", "z" }, CompletionTargets(done));
        Assert.All(done.Where(x => x.Kind == ActionKind.CompletionAction), x => Assert.Null(x.RunCompletionAction));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LastActualRoundDeterminesHolderCompletionEvenWhenPreviousMainFinishesLater(bool lastChoice)
    {
        var s = Ready();
        s.RequestManual(["a", "b"], false, !lastChoice, At(0));
        s.RequestManual(["b"], false, lastChoice, At(1));
        var a = One(s.Register("a", Wholesale.A, At(2)), ActionKind.StartRound).RoundId;
        s.Register("b", Wholesale.B, At(2));
        Gather(s, a, "a", 3);
        var b = One(ReleaseAll(s, a, "a", 4), ActionKind.StartRound).RoundId;
        Gather(s, b, "b", 5);
        ReleaseAll(s, b, "b", 6);
        var bDone = Event(s, b, "b", EventKind.HostSucceeded, 7);
        Assert.Equal(lastChoice, One(bDone, ActionKind.CompletionAction).RunCompletionAction);
        Assert.False(s.IsTerminal);
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        var aDone = Event(s, a, "a", EventKind.HostSucceeded, 8);
        Assert.Equal(!lastChoice, aDone.Single(x => x.Kind == ActionKind.CompletionAction && x.Uid == "a").RunCompletionAction);
        Assert.All(aDone.Where(x => x.Kind == ActionKind.CompletionAction && HolderUids.Contains(x.Uid)),
            x => Assert.Equal(lastChoice, x.RunCompletionAction));
        Assert.Equal(new[] { "a", "x", "y", "z" }, CompletionTargets(aDone));
        Assert.True(s.IsTerminal);
        Assert.Empty(s.Tick(At(9)));
    }

    [Fact]
    public void ExplicitMakeupAllocatesNewRoundAndRetainsOldSettledResultWithoutDuplicatingWork()
    {
        var s = Ready();
        s.RequestManual(["a", "b"], false, true, At(0));
        var a = One(s.Register("a", Wholesale.A, At(1)), ActionKind.StartRound).RoundId;
        s.Register("b", Wholesale.A, At(1));
        Gather(s, a, "a", 2);
        var b = One(ReleaseAll(s, a, "a", 3), ActionKind.StartRound).RoundId;
        Event(s, a, "a", EventKind.HostSucceeded, 4);
        var request = s.RequestManual(["a"], false, false, At(5));
        One(request, ActionKind.ManualOnline);
        Assert.DoesNotContain(request, x => x.Kind == ActionKind.StartRound);
        s.RequestManual(["a"], false, false, At(6));
        var old = Assert.Single(s.Snapshot().PreviousMains);
        Assert.Equal(a, old.RoundId);
        Assert.Equal(Outcome.Succeeded, old.Outcome);
        Assert.Equal(old, Assert.Single(ArtifactsGroupPurchaseState.Restore(s.Snapshot()).Snapshot().PreviousMains));
        Assert.Equal(new[] { "a" }, s.Snapshot().PendingQueue);
        Assert.False(Main(s, "a").Registered);
        s.Register("a", Wholesale.B, At(7));
        Gather(s, b, "b", 8);
        var makeup = One(ReleaseAll(s, b, "b", 9), ActionKind.StartRound);
        Assert.Equal("a", makeup.MainUid);
        Assert.NotEqual(a, makeup.RoundId);
        Assert.Empty(Event(s, a, "a", EventKind.HostFailed, 10));
        Assert.Equal(MainPhase.Preparing, Main(s, "a").Phase);
        Assert.Equal(Outcome.Succeeded, Assert.Single(s.Snapshot().PreviousMains).Outcome);
        Event(s, b, "b", EventKind.HostSucceeded, 11);
        Gather(s, makeup.RoundId, "a", 12);
        ReleaseAll(s, makeup.RoundId, "a", 13);
        var done = Event(s, makeup.RoundId, "a", EventKind.HostSucceeded, 14);
        Assert.All(done.Where(x => x.Kind == ActionKind.CompletionAction), x => Assert.Equal(false, x.RunCompletionAction));
        Assert.True(s.IsTerminal);
    }

    [Fact]
    public void AcceptedManualTargetsKeepOriginalWaitAndRecoveryRulesWithoutWaitingForUnselectedMains()
    {
        var s = Ready(new(MainOnlineWaitSeconds: 2, FinalOnlineWaitSeconds: 10));
        s.RequestManual(["b", "d"], false, false, At(0));
        var b = One(s.Register("b", Wholesale.B, At(1)), ActionKind.StartRound).RoundId;
        s.Register("d", Wholesale.A, At(1));
        s.SetAvailable("d", false, At(2));
        Gather(s, b, "b", 3);
        ReleaseAll(s, b, "b", 4);
        Event(s, b, "b", EventKind.HostSucceeded, 5);
        Assert.Equal(At(6), s.Snapshot().MainOnlineDeadline);
        One(s.Tick(At(6)), ActionKind.Log);
        Assert.Equal(At(16), s.Snapshot().FinalOnlineDeadline);
        Assert.Equal("d", One(s.SetAvailable("d", true, At(7)), ActionKind.StartRound).MainUid);
        Assert.All(s.Snapshot().Mains.Where(m => !m.Participating), m => Assert.Equal(Outcome.None, m.Outcome));
    }

    [Fact]
    public void ManualPreparationTimeoutConcludesSelectedScopeWithRequestedReleasePolicy()
    {
        var s = Create(new(HolderPreparationWaitSeconds: 2));
        s.RequestManual(["b"], true, false, At(0));
        var waiting = s.Register("b", Wholesale.B, At(1));
        Assert.Equal("b", One(waiting, ActionKind.StartWaitingTask).Uid);
        Assert.Null(s.Snapshot().CurrentRound);
        Assert.Equal(At(3), s.Snapshot().HolderPreparationDeadline);
        var done = s.Tick(At(3));
        Assert.Equal(new[] { "b", "x", "y", "z" }, CompletionTargets(done));
        Assert.All(done.Where(x => x.Kind == ActionKind.CompletionAction), x => Assert.Equal(false, x.RunCompletionAction));
        Assert.Equal(Outcome.NotExecuted, Main(s, "b").Outcome);
        Assert.True(s.IsTerminal);
        Assert.All(s.Snapshot().Mains.Where(m => !m.Participating), m => Assert.Equal(Outcome.None, m.Outcome));
    }

    [Theory]
    [InlineData(false, "b", "c")]
    [InlineData(true, "c", "b")]
    public void LaterManualWorkKeepsTheSamePlaceWithoutReservingOtherPlayers(bool newerWork, string next, string following)
    {
        var s = Ready(new(0, 0));
        var first = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        s.RequestManual(["b"], true, true, At(1));
        s.SetManualDeferral("b", newerWork);
        var waiting = s.Register("b", Wholesale.B, At(2));
        Assert.Equal(!newerWork, waiting.Any(a => a.Kind == ActionKind.StartWaitingTask));
        s.Register("c", Wholesale.A, At(2));
        s.Register("d", Wholesale.A, At(2));
        Assert.Equal(first, Round(s));
        Gather(s, first, "a", 3);
        var handedOff = One(ReleaseAll(s, first, "a", 4), ActionKind.StartRound);
        Assert.Equal(next, handedOff.MainUid);
        Assert.Equal(following, s.Snapshot().PendingQueue.First());
        Assert.Null(s.Snapshot().FinalOnlineDeadline);

        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        Assert.Equal(newerWork, Main(s, "b").DeferForManualWork);
        s.SetManualDeferral("b", false);
        Assert.DoesNotContain(s.SetAvailability(MainUids.Concat(HolderUids), At(5)), a => a.Kind == ActionKind.StartRound);
        Gather(s, handedOff.RoundId, next, 6);
        Assert.Equal(following, One(ReleaseAll(s, handedOff.RoundId, next, 7), ActionKind.StartRound).MainUid);
        Assert.Equal(3, s.Snapshot().RoundsStarted);
        Assert.True(Main(s, "b").RunCompletionAction);
        Assert.Empty(s.Snapshot().PreviousMains);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NewManualWorkDuringReservationOnlyResumesUnstartedAndUncancelledWork(bool stop, bool startedLate)
    {
        var resume = !stop && !startedLate;
        var s = Ready();
        s.RequestManual(["a", "b"], false, true, At(0));
        var r = One(s.Register("a", Wholesale.A, At(1)), ActionKind.StartRound).RoundId;
        s.Register("b", Wholesale.A, At(1));
        s.SetManualDeferral("a", true);
        var yielding = s.SetAvailability(MainUids.Concat(HolderUids), At(2));
        Assert.Equal(r, One(yielding, ActionKind.StopMain).RoundId);
        Assert.Equal(3, yielding.Count(a => a.Kind == ActionKind.ReleaseHolder));
        Assert.DoesNotContain(yielding, a => a.Kind == ActionKind.StartRound);
        if (stop) s.StopMember("a", At(3));
        if (startedLate) s.ConfirmHostStarted(r, "a");
        Assert.Empty(CompletionTargets(Event(s, r, "a", EventKind.HostCancelled, 4)));
        foreach (var uid in HolderUids.Take(2))
            Assert.DoesNotContain(Event(s, r, uid, EventKind.HolderReleased, 5), a => a.Kind == ActionKind.StartRound);
        var next = One(Event(s, r, "z", EventKind.HolderReleased, 6), ActionKind.StartRound);
        Assert.Equal("b", next.MainUid);
        Assert.Equal(resume, s.Snapshot().PendingQueue.Contains("a"));
        var state = s.Snapshot();
        var original = Assert.Single(state.Mains.Concat(state.PreviousMains), m => m.RoundId == r);
        Assert.Equal(Outcome.Cancelled, original.Outcome);
        Assert.False(original.ResumeAfterRelease);
        Assert.False(original.CompletionActionRequested);
        s.SetManualDeferral("a", false);
        Gather(s, next.RoundId, "b", 7);
        var released = ReleaseAll(s, next.RoundId, "b", 8);
        if (!resume)
        {
            Assert.Equal(Outcome.Cancelled, Main(s, "a").Outcome);
            Assert.DoesNotContain(released, a => a.Kind == ActionKind.StartRound);
        }
        else
        {
            Assert.Equal("a", One(released, ActionKind.StartRound).MainUid);
            Assert.NotEqual(r, Main(s, "a").RoundId);
            Assert.True(Main(s, "a").RunCompletionAction);
        }
    }

    [Fact]
    public void StandbyManualRegistrationAndRealDisconnectHaveDifferentWaits()
    {
        var s = Ready(new(10, 5));
        s.SetAvailable("a", true, At(0)); // 仅入房，没有本次上线意图。
        s.Register("c", Wholesale.A, At(0));
        s.Register("d", Wholesale.B, At(0));
        s.RequestManual(["b"], false, true, At(1), MainUids.Concat(HolderUids));
        s.UpdateWaitSettings(new(5, 5), At(2));
        Assert.Equal("a", s.Snapshot().SelectedMainUid);
        Assert.Equal(At(5), s.Snapshot().MainOnlineDeadline);
        var due = s.Tick(At(5));
        Assert.Equal("a", One(due, ActionKind.Log).Uid);
        Assert.Equal("c", One(due, ActionKind.StartRound).MainUid);
        Assert.False(Main(s, "b").Deferred);
        var round = Round(s);
        Gather(s, round, "c", 6);
        ReleaseAll(s, round, "c", 7);
        Event(s, round, "c", EventKind.HostSucceeded, 8);
        Assert.Empty(s.Tick(At(300)));
        Assert.Null(s.Snapshot().MainOnlineDeadline);
        Assert.Null(s.Snapshot().FinalOnlineDeadline);
        Assert.Null(s.Snapshot().HolderPreparationDeadline);
        s.SetAvailable("b", false, At(301));
        Assert.Equal(At(306), s.Snapshot().MainOnlineDeadline);
        Assert.Equal("b", One(s.Tick(At(306)), ActionKind.Log).Uid);
        Assert.Equal(At(311), s.Snapshot().FinalOnlineDeadline);
        s.SetAvailable("b", true, At(307));
        Assert.Null(s.Snapshot().FinalOnlineDeadline);
        Assert.Empty(s.Tick(At(400)));
        Assert.Equal("b", One(s.Register("b", Wholesale.B, At(401)), ActionKind.StartRound).MainUid);
        Assert.True(Main(s, "a").Deferred);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReenableOnlyReissuesTheUnacknowledgedWaitingTaskAndNeverExtendsDeadlines(bool acknowledged)
    {
        var s = Create(new(0, 0, 7));
        s.RequestManual(["a"], true, false, At(0));
        var actions = s.Register("a", Wholesale.A, At(1));
        One(actions, ActionKind.StartWaitingTask);
        if (acknowledged) s.ConfirmWaitingTask("a");
        s.RequestManual(["a"], false, false, At(2));
        s = ArtifactsGroupPurchaseState.Restore(s.Snapshot());
        s.SetAvailability(["a"], At(3));
        var reenabled = s.RequestManual(["a"], true, true, At(4));
        Assert.Equal(acknowledged ? 0 : 1, reenabled.Count(a => a.Kind == ActionKind.StartWaitingTask));
        for (var i = 5; i < 8; ++i)
        {
            Assert.DoesNotContain(s.RequestManual(["a"], true, true, At(i)), a => a.Kind == ActionKind.StartWaitingTask);
            Assert.Equal(At(8), s.Snapshot().HolderPreparationDeadline);
        }
        Assert.Equal(new[] { "a", "x", "y", "z" }, CompletionTargets(s.Tick(At(8))));
        Assert.Equal(Outcome.NotExecuted, Main(s, "a").Outcome);
        Assert.Empty(s.Tick(At(9)));
    }

    [Fact]
    public void RepeatedPriorityOnReservedRoundNeverMovesTheOriginalHostDeadline()
    {
        var s = Ready(new(HolderPreparationWaitSeconds: 1));
        var round = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        foreach (var time in new[] { 1, 17, 60, 120, 179 })
        {
            var actions = s.RequestManual(["a"], false, true, At(time));
            Assert.Equal(round, One(actions, ActionKind.PrioritizeRound).RoundId);
            Assert.DoesNotContain(actions, a => a.Kind == ActionKind.StartRound);
            Assert.Equal(At(180), s.Snapshot().HostPreparationDeadline);
        }
        Assert.Equal(round, One(s.Tick(At(180)), ActionKind.EndRound).RoundId);
        Assert.Single(s.Snapshot().ActiveRounds);
        Assert.Null(s.Snapshot().HostPreparationDeadline);
    }

    [Fact]
    public void EditedRoomWaitPreservesStartAndManualPriorityCanSelectOnlineMainImmediately()
    {
        var s = Ready();
        s.Register("c", Wholesale.A, At(0));
        Assert.Equal(At(180), s.Snapshot().MainOnlineDeadline);
        s.UpdateWaitSettings(new(MainOnlineWaitSeconds: 30), At(5));
        Assert.Equal(At(30), s.Snapshot().MainOnlineDeadline);
        Assert.Equal("c", One(s.PrioritizeMain("c", At(6)), ActionKind.StartRound).MainUid);
        Assert.Equal(new[] { "a", "b", "d" }, s.Snapshot().PendingQueue.ToArray());
    }
}
