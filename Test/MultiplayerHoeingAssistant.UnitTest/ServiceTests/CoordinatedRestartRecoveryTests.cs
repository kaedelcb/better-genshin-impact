using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;
using Authority = BgiCoordinatorServer.Services.CoordinatedBatchState;
using AuthorityBinding = BgiCoordinatorServer.Services.CoordinatedBatchBinding;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

// Actual assistant loop plus coordinator state machine. No game/process or real User is accessed.
public sealed class CoordinatedRestartRecoveryTests
{
    private static readonly BgiEpoch Original = new() { ProcessId = 19, StartTicksUtc = 190 };
    private static readonly BgiEpoch Replacement = new() { ProcessId = 20, StartTicksUtc = 200 };
    private static CoordinatedBatchSnapshot Client(BgiCoordinatorServer.Services.CoordinatedBatchSnapshot snapshot)
        => JsonSerializer.Deserialize<CoordinatedBatchSnapshot>(JsonSerializer.Serialize(snapshot))!;

    private static (Authority Server, OnlineHoeingBatch Batch, string Layout) Enrolled(int count = 1)
    {
        IReadOnlyList<AuthorityBinding> bindings = Enumerable.Range(1, count).Select(i => new AuthorityBinding("绑定" + i, "group")).ToArray();
        var server = new Authority(17, ["self"], DateTime.UtcNow, "manual", "original-request",
            new Dictionary<string, IReadOnlyList<AuthorityBinding>> { ["self"] = bindings }, priorityRecovery: true);
        var batch = new OnlineHoeingBatch(Client(server.Snapshot()), "self", new TaskConflictPolicySettings())
        {
            Prepared = true, TakenOver = true, StateContinuationEnabled = true,
            TakeoverTicket = "original-ticket", ExecutionEpoch = Original, StateContinuationStopVersion = 7,
            RecoveryProgress = new(0, 0, "takeoverConfirmed", "", "", BatchItemState.Submitted, null, 0) { ItemEpoch = Original }
        };
        var layout = string.Join(',', Enumerable.Repeat("group", count));
        foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
            server.Apply("self", batch.Token, server.BatchId, layout, 0, 0, "", DateTime.UtcNow, stage);
        return (server, batch, layout);
    }

    [Theory]
    [InlineData("resaved")]
    [InlineData("different")]
    [InlineData("stop")]
    public async Task RevisionRaceAfterAcceptanceUsesOnlyTheNextServerAttempt(string scenario)
    {
        var (server, original, layout) = Enrolled();
        var batch = OnlineHoeingBatch.Restore(original.CaptureRecovery());
        var jobs = new Dictionary<string, string>();
        var checks = 0;
        var ok = await new CoordinatedBatchLoop(batch, new()
        {
            Exchange = (stage, result, reason, index, attempt, _) => Task.FromResult(Client(server.Apply("self", batch.Token,
                server.BatchId, layout, index, attempt, result, DateTime.UtcNow, stage, reason))),
            Prepare = _ => throw new InvalidOperationException(), Takeover = _ => throw new InvalidOperationException(),
            ReadBoundEpoch = () => Original, OriginalProcessAlive = _ => true,
            ReadJobs = _ => Task.FromResult<BgiJobListSnapshot?>(new() { Epoch = Original }),
            ReadTerminal = (_, _) => throw new InvalidOperationException(),
            ResolveOriginal = (key, _) =>
            {
                var exists = jobs.TryGetValue(key, out var job);
                var rejected = exists && jobs.Count == 1;
                return Task.FromResult<BgiTaskQueueStatus?>(new()
                {
                    Epoch = Original, IdempotencyKey = key, TaskHandle = job, ExecutionExitConfirmed = exists,
                    Status = !exists ? "not_found" : rejected ? "failed" : "completed",
                    ErrorCode = rejected ? "configuration_changed" : null,
                    HoeingEvidence = !exists ? null : rejected ? new() { Sealed = true, JobResult = "Failed" }
                        : new() { Sealed = true, JobResult = "Ran", Started = 1, Completed = 1 }
                });
            },
            CheckConfiguration = (_, _, _) =>
            {
                if (++checks == 2 && scenario == "different") throw new CoordinatedPermanentFailureException("任务已变化");
                return Task.CompletedTask;
            },
            VerifyStopFence = (_, _) => scenario == "stop" && jobs.Count > 0
                ? throw new BgiStateContinuationStoppedException("F11") : Task.CompletedTask,
            Submit = (item, _, _) =>
            {
                Assert.Equal(jobs.Count, server.Attempt);
                var job = Guid.NewGuid().ToString("N");
                jobs.Add(item.RequestKey, job);
                return Task.FromResult(new BgiTaskSubmitResult { Success = true, Status = "queued", TaskHandle = job });
            },
            Acknowledge = (_, _, _, _) => Task.FromResult(true), ReleaseTicket = (_, _, _) => Task.FromResult(true),
            CancelOwned = (_, _) => throw new InvalidOperationException(), RequireFinishEvidence = true,
            StateContinuationEnabled = true, PollInterval = TimeSpan.FromMilliseconds(2)
        }).RunAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(scenario == "resaved", ok);
        Assert.Equal(scenario == "stop", batch.ExplicitStopRequested);
        Assert.Equal(ok ? 2 : 1, jobs.Count);
        Assert.Equal(ok ? "completed" : "aborted", server.Phase);
    }

    [Theory]
    [InlineData("manual_stop_cooldown", false)]
    [InlineData("manual_stop_cooldown", true)]
    [InlineData("queue_full", false)]
    public async Task HistoricalCooldownRetriesSameCurrentBinding_WhileFenceConflictStopsIt(string firstCode, bool newerStop)
    {
        var (server, previous, layout) = Enrolled();
        var batch = OnlineHoeingBatch.Restore(previous.CaptureRecovery());
        var submitted = new List<string>();
        var notFoundReads = 0;
        var releases = 0;
        string? job = null;
        var key = CoordinatedBatchLoop.RequestKey(batch.BatchId, "self", 0, 0);
        var rejectedDiagnostic = new BgiJobInfo
        { JobId = Guid.NewGuid().ToString("N"), IdempotencyKey = key, State = "rejected", ErrorCode = "queue_full" };
        var ok = await new CoordinatedBatchLoop(batch, new()
        {
            Exchange = (stage, result, reason, index, attempt, _) => Task.FromResult(Client(server.Apply("self", batch.Token,
                server.BatchId, layout, index, attempt, result, DateTime.UtcNow, stage, reason))),
            Prepare = _ => throw new InvalidOperationException("No new preparation"),
            Takeover = _ => throw new InvalidOperationException("No new takeover"),
            ReadJobs = _ => Task.FromResult<BgiJobListSnapshot?>(new()
            {
                Epoch = Original,
                Jobs = submitted.Count > 0 && firstCode == "queue_full" ? [rejectedDiagnostic] : []
            }),
            ReadBoundEpoch = () => Original,
            ResolveOriginal = (request, _) =>
            {
                Assert.Equal(key, request);
                if (job is null) notFoundReads++;
                return Task.FromResult<BgiTaskQueueStatus?>(new()
                {
                    Epoch = Original, IdempotencyKey = key, Status = job is null ? "not_found" : "completed",
                    TaskHandle = job, ExecutionExitConfirmed = job is not null
                });
            },
            ReadTerminal = (_, _) => throw new InvalidOperationException("Use original key"),
            Submit = (item, epoch, _) =>
            {
                submitted.Add(item.RequestKey);
                Assert.Equal(7, batch.StateContinuationStopVersion);
                Assert.True(CoordinatedBatchLoop.SameEpoch(Original, epoch));
                if (submitted.Count == 1) return Task.FromResult(new BgiTaskSubmitResult { ErrorCode = firstCode });
                Assert.True(notFoundReads >= 2);
                if (newerStop) return Task.FromResult(new BgiTaskSubmitResult { ErrorCode = "manual_stop_version_conflict" });
                job = Guid.NewGuid().ToString("N");
                return Task.FromResult(new BgiTaskSubmitResult { Success = true, Status = "queued", TaskHandle = job });
            },
            Acknowledge = (_, _, _, _) => Task.FromResult(true),
            CancelOwned = (_, _) => throw new InvalidOperationException("No accepted live job to cancel"),
            ReleaseTicket = (_, _, _) => { releases++; return Task.FromResult(true); },
            OriginalProcessAlive = _ => true,
            StateContinuationEnabled = true, PollInterval = TimeSpan.FromMilliseconds(1),
            CleanupTimeout = TimeSpan.FromSeconds(1)
        }).RunAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(new[] { key, key }, submitted);
        Assert.Equal(previous.CompletionIntentTimestamp, batch.CompletionIntentTimestamp);
        Assert.Equal(!newerStop, ok);
        Assert.Equal(newerStop, batch.ExplicitStopRequested);
        Assert.Equal(newerStop ? "aborted" : "completed", server.Phase);
        Assert.Equal(newerStop ? 1 : 0, releases);
        if (newerStop) Assert.True(batch.CleanupConfirmed);
        Assert.Equal(0, server.Attempt); // Cooldown never creates a shared retry attempt.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewerServerReceiptDoesNotReplayTheCheckpointedBinding(bool alreadyCompleted)
    {
        var (server, previous, layout) = Enrolled(alreadyCompleted ? 1 : 2);
        // The old member sent its real success; its disk record remained before that receipt.
        server.Apply("self", previous.Token, server.BatchId, layout, 0, 0, "succeeded", DateTime.UtcNow, "takeoverConfirmed");
        var batch = OnlineHoeingBatch.Restore(previous.CaptureRecovery());
        var recovered = 0;
        var finalizations = 0;
        var sends = new List<string>();
        var expected = CoordinatedBatchLoop.RequestKey(batch.BatchId, "self", 1, 0);
        string? job = null;
        var result = await new CoordinatedBatchLoop(batch, new()
        {
            Exchange = (stage, report, reason, index, attempt, _) => Task.FromResult(Client(server.Apply("self", batch.Token,
                server.BatchId, layout, index, attempt, report, DateTime.UtcNow, stage, reason))),
            Prepare = _ => throw new InvalidOperationException("Unexpected preparation"),
            Takeover = _ => throw new InvalidOperationException("Unexpected takeover"),
            OriginalProcessAlive = epoch => CoordinatedBatchLoop.SameEpoch(epoch, Replacement),
            RecoverProcess = (epoch, _) =>
            {
                Assert.True(CoordinatedBatchLoop.SameEpoch(Original, epoch));
                recovered++;
                return Task.FromResult(Replacement);
            },
            ReadBoundEpoch = () => Replacement,
            ReadJobs = _ => Task.FromResult<BgiJobListSnapshot?>(new() { Epoch = Replacement }),
            ResolveOriginal = (key, _) =>
            {
                Assert.Equal(expected, key);
                return Task.FromResult<BgiTaskQueueStatus?>(new()
                {
                    Epoch = Replacement, IdempotencyKey = key, Status = job is null ? "not_found" : "completed",
                    TaskHandle = job, ExecutionExitConfirmed = job is not null
                });
            },
            ReadTerminal = (_, _) => throw new InvalidOperationException("Use original key"),
            Submit = (item, epoch, _) =>
            {
                Assert.Equal("绑定2", item.Name);
                Assert.True(CoordinatedBatchLoop.SameEpoch(Replacement, epoch));
                sends.Add(item.RequestKey);
                job = Guid.NewGuid().ToString("N");
                return Task.FromResult(new BgiTaskSubmitResult { Success = true, Status = "queued", TaskHandle = job });
            },
            CancelOwned = (_, _) => throw new InvalidOperationException("No original live job to stop"),
            Acknowledge = (_, _, _, _) => Task.FromResult(true),
            ReleaseTicket = (_, _, _) => throw new InvalidOperationException("Finalization owns release"),
            FinalizeLocal = (_, _) => { finalizations++; return Task.CompletedTask; },
            StateContinuationEnabled = true, PollInterval = TimeSpan.FromMilliseconds(1)
        }).RunAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(result);
        Assert.Equal(1, finalizations);
        Assert.Equal(alreadyCompleted ? 0 : 1, recovered);
        Assert.Equal(alreadyCompleted ? Array.Empty<string>() : new[] { expected }, sends);
        Assert.Equal("completed", server.Phase);
        Assert.True(batch.LocalSucceeded);
        Assert.False(batch.ExplicitStopRequested);
    }
}
