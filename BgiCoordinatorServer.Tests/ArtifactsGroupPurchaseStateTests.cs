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
    public void PreparationTimeoutStartsWhenFirstDueMainOnlineAndSettlesOnlyRegisteredMainsWithActions()
    {
        var s = Create(new(HolderPreparationWaitSeconds: 7));
        s.Register("y", Wholesale.Unknown, At(0));
        s.Register("z", Wholesale.Unknown, At(0));
        var start = s.Register("a", Wholesale.A, At(0));
        Assert.DoesNotContain(start, a => a.Kind == ActionKind.StartRound);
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

    [Fact]
    public void LaterPreparationTimeoutDoesNotInterruptPreviousIndependentFinishing()
    {
        var s = Ready(new(HolderPreparationWaitSeconds: 7));
        var r = One(s.Register("a", Wholesale.A, At(0)), ActionKind.StartRound).RoundId;
        s.Register("b", Wholesale.A, At(0));
        Gather(s, r, "a", 1);
        Release(s, r, "a", "x", 2);
        s.SetAvailable("x", false, At(3));
        Release(s, r, "a", "y", 4);
        Release(s, r, "a", "z", 5);
        Assert.Equal(MainPhase.Finishing, Main(s, "a").Phase);
        Assert.Equal(At(12), s.Snapshot().HolderPreparationDeadline);
        var close = s.Tick(At(12));
        Assert.Equal(new[] { "b" }, CompletionTargets(close));
        Assert.DoesNotContain(close, a => a.Kind is ActionKind.StopMain or ActionKind.EndRound or ActionKind.BatchCompleted);
        Assert.Equal(MainPhase.Finishing, Main(s, "a").Phase);
        Assert.Equal(new[] { "a", "x", "y", "z" }, CompletionTargets(Event(s, r, "a", EventKind.HostSucceeded, 13)));
        Assert.True(s.IsTerminal);
    }

    [Fact]
    public void GatheringOfflineRecoveryUsesOwnTimerAndTimeoutConcludesOnlyCurrentRound()
    {
        var s = Ready(new(HolderPreparationWaitSeconds: 8, GatheringRecoveryWaitSeconds: 5));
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
        var timeout = s.Tick(At(113));
        Assert.Equal("gathering_recovery_timeout", One(timeout, ActionKind.EndRound).Reason);
        Assert.Equal(3, timeout.Count(a => a.Kind == ActionKind.ReleaseHolder));
        Assert.Empty(CompletionTargets(timeout)); // 等主号实际配置组终态，不把超时当物理完成。
        Assert.Equal(MainPhase.Ending, Main(s, "a").Phase);
        foreach (var holder in HolderUids) Event(s, r, holder, EventKind.HolderReleased, 114);
        Assert.Equal("b", s.Snapshot().SelectedMainUid);
        Assert.Equal(At(122), s.Snapshot().HolderPreparationDeadline);
        var result = One(Event(s, r, "a", EventKind.HostFailed, 115), ActionKind.CompletionAction);
        Assert.Equal(Outcome.Failed, result.Outcome);
        Assert.Equal("a", result.Uid);
        Assert.Equal("b", One(s.SetAvailable("y", true, At(116)), ActionKind.StartRound).MainUid);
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
