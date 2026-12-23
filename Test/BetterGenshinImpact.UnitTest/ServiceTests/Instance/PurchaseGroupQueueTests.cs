using System.Collections.Concurrent;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using QueueStatus = BetterGenshinImpact.Service.ExternalInterface.BgiTaskCoordinator.SubmitStatus;
using Submission = BetterGenshinImpact.Service.ExternalInterface.BgiTaskCoordinator.TaskSubmission;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Instance;

[Collection("TaskTakeoverIncident")]
public sealed class PurchaseGroupQueueTests
{
    private static BgiTaskCoordinator Coordinator(Func<bool>? free = null, Action<string, object?>? publish = null)
        => new(free ?? (() => true), publish ?? ((_, _) => { }), NullLogger.Instance,
            TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(3));

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(5, timeout.Token);
    }

    private static InstanceIpcEnvelope Start(string ticket, string instruction, string retry = "")
    {
        var epoch = JobRegistry.CurrentEpoch;
        return InstanceIpcEnvelope.Request(ExternalInterfaceOperations.TaskStart, new
        {
            groupName = "混合配置组", configName = (string?)null, startFromIndex = 0, generation = 0,
            idempotencyKey = $"purchase/batch:2/101/{instruction}{retry}/{epoch.StartTicksUtc}",
            bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
            expectedStopVersion = ExecutionScope.StopVersionNow, retainUntilAcknowledged = true,
            takeoverTicket = ticket,
            artifactsGroupPurchasing = new
            {
                roundId = "batch:2", localUid = "101", hostUid = "101",
                memberNames = new Dictionary<string, string> { ["101"] = "甲", ["102"] = "乙", ["103"] = "丙", ["104"] = "丁" },
                shortRouteMode = true
            }
        });
    }

    private static Submission Build(InstanceIpcEnvelope request, Func<Guid, CancellationToken, Task<bool>> execute)
    {
        Assert.Null(ExecutionRequestContract.Validate(request));
        Assert.Null(ExternalInterfaceCommandPlane.ValidateStateContinuationRequest(request));
        var submission = ExternalInterfaceCommandPlane.CreateStartSubmission(request, execute);
        Assert.False(submission.CoordinatedHoeing);
        Assert.False(submission.Preempt);
        Assert.NotNull(submission.PurchaseAssignment);
        return submission;
    }

    private static string Takeover()
    {
        PreemptionGate.Disarm();
        var ticket = Guid.NewGuid().ToString("N");
        PreemptionGate.Arm(ticket);
        Assert.True(PreemptionGate.RetainUntilReleased(ticket));
        return ticket;
    }

    [Fact]
    public async Task FullQueue_PurchaseAndItsResumeRunOnceBeforeAllEightOrdinaryJobs()
    {
        var ticket = Takeover();
        using var queue = Coordinator();
        var order = new ConcurrentQueue<string>();
        Task<bool> Run(string name) { order.Enqueue(name); return Task.FromResult(false); }
        try
        {
            for (int i = 0; i < 8; i++)
            {
                string name = "ordinary" + i;
                Assert.Equal(QueueStatus.Queued, queue.Submit(new Submission(i + 1, name, null, 0, (_, _) => Run(name))).Status);
            }
            var request = Start(ticket, Guid.NewGuid().ToString("N"));
            var purchase = Build(request, (_, _) => Run("purchase"));
            Assert.Equal(QueueStatus.QueueFull, queue.Submit(new Submission(99, "狗粮团购", null, 0, (_, _) => Run("fake"))
                { TakeoverTicket = ticket }).Status);
            Assert.Equal(QueueStatus.PurchaseTicketLost, queue.Submit(purchase with { TakeoverTicket = "other" }).Status);
            var accepted = queue.Submit(purchase);
            Assert.Equal(QueueStatus.Queued, accepted.Status);
            await Until(() => queue.QueryItemStatus(accepted.TaskHandle).ExecutionExitConfirmed);
            var adopted = queue.Submit(purchase);
            Assert.Equal(QueueStatus.Adopted, adopted.Status);
            Assert.Equal(accepted.TaskHandle, adopted.TaskHandle);
            Assert.Null(queue.QueryItemStatus(accepted.TaskHandle).HoeingEvidence);
            Assert.Equal(8, queue.QueueDepth);
            var resume = queue.Submit(new Submission(0, "恢复原任务", null, 0, (_, _) => Run("resume"))
            {
                RegistrySource = JobSource.Resume, TakeoverTicket = ticket, ExpectedStopVersion = ExecutionScope.StopVersionNow,
                IdempotencyKey = "resume/" + ticket, PayloadFingerprint = ticket, RetainUntilAcknowledged = true
            });
            Assert.Equal(QueueStatus.Queued, resume.Status);
            await Until(() => queue.QueryItemStatus(resume.TaskHandle).ExecutionExitConfirmed);
            Assert.Equal(new[] { "purchase", "resume" }, order);
            Assert.True(PreemptionGate.Release(ticket));
            await Until(() => order.Count == 10);
            Assert.Equal(Enumerable.Range(0, 8).Select(i => "ordinary" + i), order.Skip(2));
        }
        finally { PreemptionGate.Release(ticket); }
    }

    [Fact]
    public async Task StopBeforeDispatch_ReplayOldStartAndOldCancelCannotReachTheNewJob()
    {
        var ticket = Takeover();
        var ready = false;
        var oldCalls = 0;
        var newCalls = 0;
        using var queue = Coordinator(() => Volatile.Read(ref ready));
        try
        {
            var old = Build(Start(ticket, "old"), (_, _) => { Interlocked.Increment(ref oldCalls); return Task.FromResult(false); });
            var first = queue.Submit(old);
            Assert.Equal("pending", queue.QueryItemStatus(first.TaskHandle).Status);
            ExecutionScope.StopActive(manual: true);
            var stoppedAt = ExecutionScope.StopVersionNow;
            queue.CancelPurchasesBefore(stoppedAt);
            await Until(() => queue.QueryItemStatus(first.TaskHandle).ExecutionExitConfirmed);
            var cancelled = queue.QueryItemStatus(first.TaskHandle);
            Assert.Equal("queueCancelled", cancelled.Status);
            Assert.True(cancelled.ExecutionExitConfirmed);
            Assert.True(queue.Acknowledge(old.IdempotencyKey!, first.TaskHandle));
            ticket = Takeover();
            var next = Build(Start(ticket, "new"), (_, _) => { Interlocked.Increment(ref newCalls); return Task.FromResult(false); });
            var second = queue.Submit(next);
            Assert.Equal(QueueStatus.Queued, second.Status);
            Assert.Equal(first.TaskHandle, queue.Submit(old).TaskHandle);
            Assert.Equal(BgiTaskCoordinator.CancelOutcome.NotFound, queue.CancelByHandle(first.TaskHandle));
            Assert.Equal(second.TaskHandle, queue.PurchasePauseHandle);
            Assert.False(queue.TryTogglePurchasePause(first.TaskHandle));
            queue.CancelPurchasesBefore(stoppedAt);
            Assert.Equal("pending", queue.QueryItemStatus(second.TaskHandle).Status);
            Volatile.Write(ref ready, true);
            await Until(() => queue.QueryItemStatus(second.TaskHandle).ExecutionExitConfirmed);
            Assert.Equal(0, oldCalls);
            Assert.Equal(1, newCalls);
            Assert.Equal("completed", queue.QueryItemStatus(second.TaskHandle).Status);
        }
        finally { PreemptionGate.Release(ticket); }
    }

    [Fact]
    public async Task StopBetweenDispatchAndExecutorProducesNoInput()
    {
        var ticket = Takeover();
        var starts = 0;
        using var queue = Coordinator(publish: (name, _) =>
        {
            if (name == ExternalInterfaceEventNames.TaskStarted) ExecutionScope.StopActive(manual: true);
        });
        try
        {
            var item = Build(Start(ticket, "at-dispatch"), (_, _) => { starts++; return Task.FromResult(false); });
            var accepted = queue.Submit(item);
            await Until(() => queue.QueryItemStatus(accepted.TaskHandle).ExecutionExitConfirmed);
            Assert.Equal(0, starts);
            Assert.Equal("queueCancelled", queue.QueryItemStatus(accepted.TaskHandle).Status);
        }
        finally { PreemptionGate.Release(ticket); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnvironmentExitOnlyAllowsRecoveryWithoutAnExplicitStop(bool stop)
    {
        var ticket = Takeover();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = 0;
        using var queue = Coordinator();
        try
        {
            var submission = Build(Start(ticket, "round"), async (_, token) =>
            {
                entered.SetResult();
                await exit.Task;
                if (!token.IsCancellationRequested) Interlocked.Increment(ref inputs);
                throw new PurchaseEnvironmentLostException();
            });
            var item = queue.Submit(submission);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (stop)
            {
                Assert.Equal(BgiTaskCoordinator.CancelOutcome.StopRequestedPurchase, queue.CancelByHandle(item.TaskHandle));
                Assert.False(queue.QueryItemStatus(item.TaskHandle).ExecutionExitConfirmed);
                Assert.Equal("running", queue.QueryItemStatus(item.TaskHandle).Status);
            }
            exit.SetResult();
            await Until(() => queue.QueryItemStatus(item.TaskHandle).ExecutionExitConfirmed);
            var outcome = queue.QueryItemStatus(submission.IdempotencyKey!);
            var wire = ExternalInterfaceQueryPlane.MapTaskQueueStatusResponse(
                InstanceIpcEnvelope.Request(ExternalInterfaceOperations.TaskQueueStatus), outcome).Data!;
            Assert.Equal(stop, wire["cancelled"]!.Value<bool>());
            Assert.Equal(stop ? "completed" : "failed", wire["status"]!.Value<string>());
            Assert.Equal(stop ? null : "purchase_environment_lost", wire["errorCode"]?.Value<string>());
            Assert.True(wire["executionExitConfirmed"]!.Value<bool>());
            Assert.Equal(stop ? 0 : 1, inputs);
        }
        finally { exit.TrySetResult(); PreemptionGate.Release(ticket); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NormalBgiShutdownIsRecoverableUnlessTheOriginalWorkWasStopped(bool stop)
    {
        var ticket = Takeover();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queue = Coordinator();
        try
        {
            var submission = Build(Start(ticket, "shutdown"), async (_, token) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return false;
            });
            var item = queue.Submit(submission);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (stop) queue.CancelByHandle(item.TaskHandle);
            queue.Dispose();
            var outcome = queue.QueryItemStatus(submission.IdempotencyKey!);
            Assert.Equal(stop ? "completed" : "failed", outcome.Status);
            Assert.Equal(stop ? null : "purchase_environment_lost", outcome.ErrorCode);
            Assert.Equal(stop, outcome.Cancelled);
        }
        finally { PreemptionGate.Release(ticket); }
    }

    [Theory]
    [InlineData("QueueFull")]
    [InlineData("Unavailable")]
    public async Task RefusalBeforeAdmissionCarriesProofAndDoesNotCacheAFalseAcceptance(string refusal)
    {
        var status = Enum.Parse<QueueStatus>(refusal);
        var request = Start("ticket", "transient");
        var registry = new JobRegistry(startHeartbeatTimer: false);
        var calls = 0;
        var fingerprint = ExecutionRequestContract.Fingerprint(request);
        Task<InstanceIpcEnvelope> Submit() => registry.ExecuteRequestOnceAsync("key:transient", fingerprint, request,
            () => Task.FromResult(ExternalInterfaceCommandPlane.MapTaskStartQueueResult(request,
                ++calls == 1 ? new(status, Guid.Empty, 0) : new(QueueStatus.Queued, Guid.NewGuid(), 1), 0)), CancellationToken.None,
            (_, _) => null);
        var refused = await Submit();
        Assert.False(refused.Success);
        Assert.False(refused.Data!["accepted"]!.Value<bool>());
        Assert.True(JToken.DeepEquals(request.Data, refused.Data["request"]));
        Assert.Equal("server_rejected_before_acceptance", refused.Data["executionDisposition"]!.Value<string>());
        Assert.True((await Submit()).Success);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("purchase-action/")]
    [InlineData("room-orchestration/room-orch-purchase-")]
    public async Task WaitingAndSuccessorRespectCapacityAndCanRetryAfterProofOfRejection(string prefix)
    {
        PreemptionGate.Disarm();
        var available = false;
        using var queue = Coordinator(() => Volatile.Read(ref available));
        var waiting = Enumerable.Range(0, 8).Select(i => queue.Submit(new Submission(i + 1, "ordinary" + i, null, 0,
            (_, _) => Task.FromResult(false)))).ToArray();
        var epoch = JobRegistry.CurrentEpoch;
        var key = prefix + Guid.NewGuid().ToString("N");
        var request = InstanceIpcEnvelope.Request(ExternalInterfaceOperations.TaskStart, new
        {
            idempotencyKey = key, groupName = "团购后动作", retainUntilAcknowledged = true,
            expectedStopVersion = ExecutionScope.StopVersionNow,
            bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc }
        });
        var calls = 0;
        var start = ExternalInterfaceCommandPlane.CreateStartSubmission(request,
            (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(false); });
        var refused = ExternalInterfaceCommandPlane.MapTaskStartQueueResult(request, queue.Submit(start), 0);
        Assert.Equal("queue_full", refused.ErrorCode);
        Assert.False(refused.Data!["accepted"]!.Value<bool>());
        Assert.Equal("not_found", queue.QueryItemStatus(key).Status);
        Assert.Equal(BgiTaskCoordinator.CancelOutcome.CancelledQueued, queue.CancelByHandle(waiting[0].TaskHandle));
        Assert.Equal(QueueStatus.Queued, queue.Submit(start).Status);
        Volatile.Write(ref available, true);
        await Until(() => queue.QueryItemStatus(key).ExecutionExitConfirmed);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void RoundKeyRequiresTheLocalMemberAndRetainsAssignmentAcrossEnvironmentRecovery()
    {
        var first = Start("ticket", "original");
        var retry = Start("new-ticket", "original", "/resume-1");
        Assert.Equal("purchase/batch:2/101/original", PurchaseGroupExecution.Assignment(first.Data));
        Assert.Equal(PurchaseGroupExecution.Assignment(first.Data), PurchaseGroupExecution.Assignment(retry.Data));
        Assert.NotEqual(PurchaseGroupExecution.Assignment(first.Data), PurchaseGroupExecution.Assignment(Start("ticket", "next").Data));
        first.Data!["expectedUid"] = "104";
        Assert.Equal("invalid_request", ExternalInterfaceCommandPlane.ValidateStateContinuationRequest(first)?.ErrorCode);
        first.Data.Remove("expectedUid");
        first.Data["artifactsGroupPurchasing"]!["localUid"] = "104";
        Assert.Equal("invalid_request", ExternalInterfaceCommandPlane.ValidateStateContinuationRequest(first)?.ErrorCode);
    }
}
