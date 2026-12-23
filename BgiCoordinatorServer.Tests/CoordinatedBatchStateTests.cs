using BgiCoordinatorServer.Services;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public class CoordinatedBatchStateTests
{
    private readonly DateTime _now = DateTime.UtcNow;
    private CoordinatedBatchState Create() => new(7, new[] { "a", "b", "c", "d" }, _now);
    private CoordinatedBatchSnapshot Send(CoordinatedBatchState s, string uid, string result = "", int index = 0,
        int attempt = 0, int seconds = 0, string layout = "group,group", string? token = null, string stage = "registered")
        => s.Apply(uid, token ?? uid, s.BatchId, layout, index, attempt, result, _now.AddSeconds(seconds), stage);
    private void Enroll(CoordinatedBatchState s)
    {
        foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
            foreach (var uid in new[] { "a", "b", "c", "d" }) Send(s, uid, stage: stage);
    }

    [Fact]
    public void PriorityRecovery_RetriesOnlyUnfinishedJointIndex_AfterAllOriginalExecutionsExit()
    {
        var s = new CoordinatedBatchState(7, new[] { "a", "b", "c", "d" }, _now,
            priorityRecovery: true);
        Enroll(s);
        foreach (var uid in new[] { "a", "b", "c", "d" }) Send(s, uid, "succeeded");
        Assert.Equal(1, s.Index); // The first jointly completed binding stays complete.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Send(s, "a", "succeeded", index: 1, attempt: attempt);
            Assert.Equal("stopping", Send(s, "b", "local_failed", index: 1, attempt: attempt).Phase);
            Send(s, "c", "stopped", index: 1, attempt: attempt);
            Assert.Equal(attempt, s.Attempt); // Fourth original execution has not exited.
            var ready = Send(s, "d", "stopped", index: 1, attempt: attempt);
            Assert.Equal("running", ready.Phase);
            Assert.Equal(attempt + 1, ready.Attempt);
            Assert.Equal(1, ready.Index);
            // A delayed old failure cannot advance the new attempt a second time.
            Assert.Equal(attempt + 1, Send(s, "b", "local_failed", index: 1, attempt: attempt).Attempt);
        }
        foreach (var uid in new[] { "a", "b", "c", "d" }) Send(s, uid, "succeeded", index: 1, attempt: 3);
        Assert.Equal("completed", s.Phase);
    }

    [Fact]
    public void PriorityRecovery_ExplicitStopCannotBeRevivedByLateRecoveryResults()
    {
        var s = new CoordinatedBatchState(7, new[] { "a", "b", "c", "d" }, _now,
            priorityRecovery: true);
        Enroll(s);
        Send(s, "a", "failed");
        s.Abort("user_stop_all");
        foreach (var uid in new[] { "b", "c", "d" }) Send(s, uid, "stopped");
        Assert.Equal("aborted", s.Phase);
        Assert.Equal("user_stop_all", s.Reason);
        Assert.Equal(0, s.Attempt);
    }

    [Fact] public void DoesNotStartUntilAllFourEnroll()
    {
        var s = Create();
        foreach (var uid in new[] { "a", "b", "c" }) Assert.Equal("registering", Send(s, uid).Phase);
        Assert.Equal("preparing", Send(s, "d").Phase);
        foreach (var uid in new[] { "a", "b", "c" }) Assert.Equal("preparing", Send(s, uid, stage: "prepared").Phase);
        Assert.Equal("takeover", Send(s, "d", stage: "prepared").Phase);
        foreach (var uid in new[] { "a", "b", "c" }) Assert.Equal("takeover", Send(s, uid, stage: "takeoverConfirmed").Phase);
        Assert.Equal("running", Send(s, "d", stage: "takeoverConfirmed").Phase);
    }
    [Fact] public void DoesNotAdvanceUntilAllFourSucceed()
    {
        var s = Create(); Enroll(s);
        foreach (var uid in new[] { "a", "b", "c" }) Assert.Equal(0, Send(s, uid, "succeeded").Index);
        Assert.Equal(1, Send(s, "d", "succeeded").Index);
        // Replayed acknowledgements from the preceding group do not complete the next group.
        foreach (var uid in new[] { "a", "b", "c", "d" }) Send(s, uid, "succeeded");
        Assert.Equal("running", s.Phase);
        foreach (var uid in new[] { "a", "b", "c", "d" }) Send(s, uid, "succeeded", index: 1);
        Assert.Equal("completed", s.Phase);
    }
    [Fact] public void RecoveryWaitsForCleanupAndIsSharedAndBounded()
    {
        var s = Create(); Enroll(s);
        Assert.Equal("stopping", Send(s, "a", "failed").Phase);
        Send(s, "b", "stopped"); Send(s, "c", "stopped");
        Assert.Equal(0, s.Attempt);
        Assert.Equal(1, Send(s, "d", "stopped").Attempt);
        Assert.Equal(0, s.Index);
        // Late failure and duplicate stop cannot poison the new attempt.
        Send(s, "a", "failed"); Send(s, "d", "stopped");
        Assert.Equal("running", s.Phase);
        Send(s, "a", "failed", attempt: 1);
        foreach (var uid in new[] { "b", "c", "d" }) Send(s, uid, "stopped", attempt: 1);
        Assert.Equal("aborted", s.Phase);
        Assert.Equal("recovery_budget_exhausted", s.Reason);
        Assert.Equal(0, s.Index);
    }
    [Theory] [InlineData("cancelled")] [InlineData("unknown")]
    public void CancellationAndUnknownNeverRecoverOrAdvance(string result)
    {
        var s = Create(); Enroll(s); Send(s, "a", result);
        foreach (var uid in new[] { "b", "c", "d" }) Send(s, uid, "succeeded");
        Assert.Equal("aborted", s.Phase); Assert.Equal(0, s.Index); Assert.Equal(0, s.Attempt);
    }
    [Fact] public void RestartedAssistantCannotAdoptOldExecution()
    {
        var s = Create(); Enroll(s);
        Assert.Throws<InvalidOperationException>(() => Send(s, "a", token: "replacement"));
        Assert.Equal("running", s.Phase);
    }
    [Fact] public void MissingParticipantLeaseAbortsEvenWhenOthersKeepPolling()
    {
        var s = Create(); Enroll(s);
        foreach (var uid in new[] { "a", "b", "c" }) Send(s, uid, seconds: 60);
        Assert.Equal("aborted", Send(s, "a", seconds: 91).Phase);
    }
    [Fact] public void RegistrationHasBound()
    { var s = Create(); Send(s, "a"); Assert.Equal("aborted", Send(s, "a", seconds: 181).Phase); }
    [Fact] public void RegistrationTimeoutReportsOnlyMissingRegistrationUids()
    {
        var s = Create();
        Send(s, "a");
        var snapshot = Send(s, "a", seconds: 181);
        Assert.Equal("registration_timeout", snapshot.Reason);
        Assert.Equal(new[] { "b", "c", "d" }, snapshot.MissingRegistrationUids);
    }
    [Fact]
    public void RegistrationReplayIsRateLimitedAndRequiresTheFrozenExecutor()
    {
        var s = new CoordinatedBatchState(7, ["a", "b"], _now,
            executorInstances: new Dictionary<string, string> { ["a"] = "instance-a", ["b"] = "instance-b" },
            stateContinuation: true);

        Assert.Null(s.TryReplayRegistration("a", "replacement", _now));
        var first = Assert.IsType<CoordinatedBatchSnapshot>(s.TryReplayRegistration("a", "instance-a", _now));
        Assert.Equal(s.BatchId, first.BatchId);
        Assert.Equal(s.Generation, first.Generation);
        Assert.Equal(0, first.Revision);
        Assert.Null(s.TryReplayRegistration("a", "instance-a", _now.AddSeconds(9)));
        Assert.NotNull(s.TryReplayRegistration("a", "instance-a", _now.AddSeconds(10)));
        Assert.NotNull(s.TryReplayRegistration("b", "instance-b", _now.AddSeconds(1)));

        Assert.Equal("registering", Send(s, "a", seconds: 11).Phase);
        Assert.Null(s.TryReplayRegistration("a", "instance-a", _now.AddSeconds(21)));
        s.Abort("user_stop_all");
        Assert.Null(s.TryReplayRegistration("b", "instance-b", _now.AddSeconds(21)));
    }

    [Fact]
    public void SameExecutorCanRefetchRegisteredPriorityBatch_WithoutNewTokenOrReplayingCleanedMember()
    {
        var s = new CoordinatedBatchState(7, ["a", "b"], _now,
            executorInstances: new Dictionary<string, string> { ["a"] = "instance-a", ["b"] = "instance-b" },
            priorityRecovery: true);
        foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
            foreach (var uid in new[] { "a", "b" }) Send(s, uid, stage: stage);
        var revision = s.Revision;
        Assert.Null(s.TryReplayRegistration("a", "instance-a", _now.AddSeconds(9)));
        Assert.Null(s.TryReplayRegistration("a", "different-instance", _now.AddSeconds(11)));
        var replay = s.TryReplayRegistration("a", "instance-a", _now.AddSeconds(11));
        Assert.NotNull(replay);
        Assert.Equal(s.BatchId, replay.BatchId);
        Assert.Equal(s.Generation, replay.Generation);
        Assert.Equal(revision, replay.Revision);
        Assert.Equal("running", replay.Phase);
        Assert.Null(s.TryReplayRegistration("a", "instance-a", _now.AddSeconds(12)));
        Assert.Throws<InvalidOperationException>(() => Send(s, "a", token: "different-token"));
        // The original result and token still own progress, and a late replay cannot restart it.
        foreach (var uid in new[] { "a", "b" }) Send(s, uid, "succeeded", seconds: 13);
        foreach (var uid in new[] { "a", "b" }) Send(s, uid, "succeeded", index: 1, seconds: 14);
        Assert.Equal("completed", s.Phase);
        Assert.True(s.ReleaseOfflineCompletionWait("a"));
        var completion = s.TryReplayRegistration("a", "instance-a", _now.AddSeconds(25));
        Assert.NotNull(completion);
        Assert.Equal("succeeded", completion.Members.Single(m => m.Uid == "a").Result);
        Send(s, "a", stage: "cleaned", seconds: 26);
        Assert.Null(s.TryReplayRegistration("a", "instance-a", _now.AddSeconds(40)));
    }

    [Fact] public void ManualAbortDoesNotInventRegistrationDiagnostic()
    {
        var s = Create();
        s.Abort("manual_reset");
        Assert.Empty(s.Snapshot().MissingRegistrationUids);
        Assert.Equal("manual_reset", s.Snapshot().Reason);
    }
    [Fact] public void ConflictingLayoutCannotRunMismatchedGroups()
    { var s = Create(); Send(s, "a"); Assert.Equal("aborted", Send(s, "b", layout: "group").Phase); }
    [Fact] public void UnknownUidAndWrongBatchCannotMutateState()
    {
        var s = Create(); Enroll(s);
        Assert.Throws<InvalidOperationException>(() => Send(s, "intruder", "succeeded"));
        Assert.Throws<InvalidOperationException>(() => s.Apply("a", "a", "old-batch", "group,group", 0, 0, "failed", _now));
        Assert.Equal("running", s.Phase);
    }
    [Fact] public void ConfirmedSuccessSurvivesLaterConflictingObservation()
    { var s = Create(); Enroll(s); Send(s, "a", "succeeded"); Assert.Equal("running", Send(s, "a", "failed").Phase); Assert.Equal("succeeded", s.Snapshot().Members.Single(m => m.Uid == "a").Result); }
    [Fact] public void CleanupCannotWaitForeverEvenWithLiveParticipants()
    {
        var s = Create(); Enroll(s); Send(s, "a", "failed");
        foreach (var uid in new[] { "a", "b", "c", "d" }) Send(s, uid, seconds: 60);
        Assert.Equal("aborted", Send(s, "a", seconds: 91).Phase);
        Assert.Equal("cleanup_timeout", s.Reason);
    }

    [Fact] public void TakeoverCannotBeClaimedBeforeEveryMemberIsPrepared()
    {
        var s = Create();
        Send(s, "a"); Send(s, "a", stage: "prepared");
        Assert.Throws<InvalidOperationException>(() => Send(s, "a", stage: "takeoverConfirmed"));
        Assert.Equal("registering", s.Phase);
    }

    [Fact] public void AbortedOwnershipPersistsUntilAllRegisteredMembersClean()
    {
        var s = Create(); Send(s, "a"); Send(s, "b");
        s.Abort("preparation_failed");
        Assert.False(s.IsTerminal);
        Send(s, "a", stage: "cleaned");
        Assert.False(s.IsTerminal);
        Assert.True(Send(s, "b", stage: "cleaned").CleanupComplete);
    }

    [Fact] public void LateUnknownFromPreviousAttemptCannotAbortRecovery()
    {
        var s = Create(); Enroll(s);
        Send(s, "a", "failed");
        foreach (var uid in new[] { "b", "c", "d" }) Send(s, uid, "stopped");
        Assert.Equal(1, s.Attempt);
        Send(s, "a", "unknown", attempt: 0);
        Assert.Equal("running", s.Phase);
    }
}
