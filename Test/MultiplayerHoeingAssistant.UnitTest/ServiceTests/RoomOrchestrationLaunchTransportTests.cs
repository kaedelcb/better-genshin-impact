using System.Diagnostics;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

// Private pipe + real admission ledger: the switch callback can release its lock
// after receipt, while a retained result still owns normal external-start responsibility.
[Collection("TaskCenterPipeTransport")]
public sealed class RoomOrchestrationLaunchTransportTests : IAsyncLifetime
{
    private readonly BgiInstancePipeDouble _pipe = new() { StateContinuationForTest = true };
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "room-successor-" + Guid.NewGuid().ToString("N"));
    private string? _previousPipe;
    private BgiExternalClient _client = null!;
    private BgiEpoch Epoch => _client.ServerEpoch!;
    private object WireEpoch => new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc };

    public async Task InitializeAsync()
    {
        _previousPipe = BgiExternalClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = _pipe.PipeName;
        _pipe.Start();
        _client = new BgiExternalClient();
        Assert.Equal(BgiExternalLinkState.Ready, await _client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _pipe.DisposeAsync();
        BgiExternalClient.PipeNameOverrideForTest = _previousPipe;
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private RoomOrchestrationLaunch Launch(long stop = 0, string type = "onedragon") => new("intent-" + Guid.NewGuid().ToString("N"), new()
    {
        Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskName = "乙房准备", SpecifiedTaskType = type,
        SpecifiedStartMode = "beginning", SpecifiedConfigRevision = "r1", SpecifiedTaskPriority = 15,
    }, Epoch, stop, Stopwatch.GetTimestamp(), "confirmed-B");

    [Theory]
    [InlineData("occupied")]
    [InlineData("lateUnknown")]
    [InlineData("lateOccupied")]
    [InlineData("connectionNotReady")]
    public async Task PurchaseRoomSuccessorRetriesOnlyBeforeSending(string scenario)
    {
        var launch = Launch() with { IntentId = "room-orch-purchase-" + Guid.NewGuid().ToString("N") };
        var job = Guid.NewGuid().ToString("N");
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.config.describe" => (true, null, null, new { bgiEpoch = WireEpoch, configRevision = "r1",
                tasks = new[] { new { taskId = "node-1", enabled = true } } }),
            "ext.task.start" => (true, null, null, new { status = "queued", taskHandle = job }),
            _ => null
        };
        var facts = new TaskCenterAdmissionSeams { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = scenario == "occupied", Barriers = new() };
        facts.Barriers.AfterRoundSnapshot = () =>
        {
            facts.FactsUnknown = scenario == "lateUnknown";
            facts.Occupied = scenario is "occupied" or "lateOccupied";
            return Task.CompletedTask;
        };
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: facts);
        host.FlowRuntime.IsRoomIdentityCurrent = identity => identity == launch.RoomIdentity;
        try
        {
            var executor = new CommandExecutor(null!, "unused", () => _client, roomOrchestrationAdmission: host.AdmitExternalStartAsync);
            var connectionReady = scenario != "connectionNotReady";
            Task<CommandResult> Submit() => executor.StartRoomOrchestrationTaskAsync(launch, _ => connectionReady
                ? Task.CompletedTask : throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待目标房间连接"), CancellationToken.None);
            var pending = await Submit().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, _pipe.CountOf("ext.task.start"));
            Assert.Contains(pending.ErrorCode, new[] { "execution_occupied", "state_unavailable" });
            facts.Barriers.AfterRoundSnapshot = null;
            facts.FactsUnknown = facts.Occupied = false;
            connectionReady = true;
            Assert.Equal(job, (await Submit()).JobId);
            Assert.NotEqual("success", (await Submit()).Status);
            Assert.Equal(1, _pipe.CountOf("ext.task.start"));
        }
        finally { await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task QueueFullClosesTheFirstPurchaseAdmissionAndAllowsTheSameOriginalKeyToRetry()
    {
        var marked = false;
        var accepted = Guid.NewGuid().ToString("N");
        var starts = 0;
        var launch = Launch() with
        {
            IntentId = "room-orch-purchase-" + Guid.NewGuid().ToString("N"),
            BeforeWriting = () => marked = true,
            IsUnwritten = () => !marked,
        };
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.config.describe" => (true, null, null, new { bgiEpoch = WireEpoch, configRevision = "r1",
                tasks = new[] { new { taskId = "node-1", enabled = true } } }),
            "ext.task.start" when ++starts == 1 => (false, "queue_full", "队列暂满", null),
            "ext.task.start" => (true, null, null, new { status = "queued", taskHandle = accepted }),
            _ => null
        };
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false });
        host.FlowRuntime.IsRoomIdentityCurrent = identity => identity == launch.RoomIdentity;
        try
        {
            var executor = new CommandExecutor(null!, "unused", () => _client, roomOrchestrationAdmission: host.AdmitExternalStartAsync);
            Task<CommandResult> Submit() => executor.StartRoomOrchestrationTaskAsync(launch, _ => Task.CompletedTask, CancellationToken.None);
            var first = await Submit().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(marked);
            Assert.True(RoomOrchestrationLaunch.CanRetryRejectedQueueFull(first));
            Assert.False(RoomOrchestrationLaunch.CanRetryRejectedQueueFull(new() { ErrorCode = first.ErrorCode,
                ResponsibilityState = ResponsibilityState.Pending }));
            marked = false; // The caller can now clear the write marker only on the closed refusal receipt.
            Assert.Equal(accepted, (await Submit().WaitAsync(TimeSpan.FromSeconds(5))).JobId);
            var attempts = _pipe.Received.Where(x => x.Operation == "ext.task.start").ToArray();
            Assert.Equal(2, attempts.Length);
            Assert.All(attempts, packet => Assert.Equal(CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId),
                packet.Data!.Value.GetProperty("idempotencyKey").GetString()));
            Assert.True(marked);
        }
        finally { await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurchaseSuccessorReconcilesAnAbandonedAdmissionWhenTheWireMarkerWasNeverWritten(bool originalExited)
    {
        var marked = false;
        var launch = Launch() with
        {
            IntentId = "room-orch-purchase-" + Guid.NewGuid().ToString("N"),
            BeforeWriting = () => marked = true,
            IsUnwritten = () => !marked,
            WireRoomIdentity = "confirmed-B",
        };
        // A reused PID with different process creation ticks also proves that the original epoch exited.
        var previous = originalExited ? new BgiEpoch { ProcessId = Epoch.ProcessId, StartTicksUtc = Epoch.StartTicksUtc - 1 } : Epoch;
        var facts = new TaskCenterAdmissionSeams { Epoch = WorkflowStopAuthority.Epoch(previous), Occupied = false, FactsUnknown = false };
        var room = launch.RoomIdentity;
        var key = CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId);
        var job = Guid.NewGuid().ToString("N");
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.config.describe" => (true, null, null, new { bgiEpoch = WireEpoch, configRevision = "r1",
                tasks = new[] { new { taskId = "node-1", enabled = true } } }),
            "ext.task.start" => (true, null, null, new { status = "queued", taskHandle = job }),
            _ => null,
        };
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: facts);
        host.FlowRuntime.IsRoomIdentityCurrent = identity => identity == room;
        try
        {
            var target = "onedragon:" + launch.Policy.SpecifiedTaskName;
            await host.AdmitExternalStartAsync(new ExternalStartAdmissionRequest
            {
                Namespace = "system", WorkflowId = target, ResourceRef = target,
                TriggerOccurrenceId = "system:" + key, SourceDetail = "system:room-orchestration",
                WireSubmitKey = key, Tier = ArbitrationTier.Plan, Priority = launch.Policy.SpecifiedTaskPriority,
                RoomOrchestration = launch with { Epoch = previous, IsUnwritten = null }, // simulate an older interrupted host
                ExecuteAsync = _ => Task.FromResult(ExternalStartExecution.UnknownWith("fixture: interrupted before the write marker")),
            }, CancellationToken.None);
            Assert.False(marked);
            Assert.Equal(0, _pipe.CountOf("ext.task.start"));
            facts.Epoch = WorkflowStopAuthority.Epoch(Epoch);
            room = "reconnected-B";
            var executor = new CommandExecutor(null!, "unused", () => _client, roomOrchestrationAdmission: host.AdmitExternalStartAsync);
            var result = await executor.StartRoomOrchestrationTaskAsync(launch with { RoomIdentity = room }, _ => Task.CompletedTask, CancellationToken.None);
            Assert.Equal(job, result.JobId);
            Assert.True(marked);
            var sent = Assert.Single(_pipe.Received.Where(request => request.Operation == "ext.task.start")).Data!.Value;
            Assert.Equal("confirmed-B", sent.GetProperty("roomOrchestrationRoomIdentity").GetString());
            Assert.Equal(Epoch.StartTicksUtc, sent.GetProperty("bgiEpoch").GetProperty("startTicksUtc").GetInt64());
        }
        finally { await host.ShutdownAsync(); }
    }

    private WorkflowSnapshot SeedRoomWorkflow(TaskCenterHost host)
    {
        var flow = new WorkflowDocument
        {
            Name = "切房后计划", Activation = new() { Status = "active" },
            Nodes = [new() { NodeId = "entry", Kind = "resource.singleTask", Ref = new() { Config = "领取邮件", TaskId = "mail", Revision = "r1" } }],
        };
        host.SaveFlow(flow, null);
        return host.LoadFlowSnapshot(flow.WorkflowId!);
    }

    private RoomOrchestrationLaunch PurchaseWorkflowLaunch(WorkflowSnapshot snapshot) => new(
        "room-orch-purchase-" + Guid.NewGuid().ToString("N"), new()
        {
            Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "workflow", SpecifiedTaskName = snapshot.Document.Name,
            SpecifiedWorkflowId = snapshot.Document.WorkflowId, SpecifiedConfigRevision = snapshot.Revision, SpecifiedStartMode = "beginning",
        }, Epoch, 0, Stopwatch.GetTimestamp(), "confirmed-B");

    [Fact]
    public async Task CancellingAnUnwrittenSuccessorClosesItsSubmissionAndDoesNotBlockTheNextWorkflow()
    {
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verified = 0;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var launch = Launch() with
        {
            IntentId = "room-orch-purchase-" + Guid.NewGuid().ToString("N"),
            BeforeWriting = () => throw new InvalidOperationException("Must not send while room is unavailable"),
            IsUnwritten = () => true,
        };
        var key = CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId);
        _pipe.BodyForTest = (op, _) => op == "ext.config.describe"
            ? (true, null, null, new { bgiEpoch = WireEpoch, configRevision = "r1", tasks = new[] { new { taskId = "entry", enabled = true } } }) : null;
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: new()
            {
                Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false, FactsUnknown = false,
                Barriers = new() { BeforeRejectedSubmissionClose = () => { closing.TrySetResult(); return release.Task; } },
            });
        host.FlowRuntime.IsRoomIdentityCurrent = room => room == launch.RoomIdentity;
        try
        {
            var snapshot = SeedRoomWorkflow(host);
            var executor = new CommandExecutor(null!, "unused", () => _client, roomOrchestrationAdmission: host.AdmitExternalStartAsync);
            var first = executor.StartRoomOrchestrationTaskAsync(launch, _ =>
            {
                if (Interlocked.Increment(ref verified) == 1) return Task.CompletedTask;
                checking.TrySetResult();
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待同房重连");
            }, cancel.Token);
            await checking.Task.WaitAsync(TimeSpan.FromSeconds(5));
            host.RoomOrchestrationNewIntent = _ => cancel.Cancel();
            host.CancelledPurchasePostNeedsAdmissionDrain = () => cancel.IsCancellationRequested && !first.IsCompleted;
            var next = host.StartWorkflowAsync(snapshot.Document.WorkflowId!, "entry", snapshot.Revision);
            await closing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(next.IsCompleted);
            release.TrySetResult();
            var stopped = await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("start_cancelled", stopped.ErrorCode);
            Assert.Equal(ResponsibilityState.Settled, stopped.ResponsibilityState);
            Assert.True((await next.WaitAsync(TimeSpan.FromSeconds(5))).Ok);
            Assert.Equal(0, _pipe.CountOf("ext.task.start"));
            var handoff = new ArbitrationLeaseStore(Path.Combine(_directory, "arbitration")).Read().File!.Handoff!;
            var old = Assert.Single(handoff.Operations.Concat(handoff.ArchivedOperations.Select(a => a.Operation))
                .Where(op => op.WireSubmitKey == key));
            Assert.NotEqual(old.SubmissionIdentity, handoff.Submission?.SubmissionIdentity);
            Assert.Equal(OperationRequestState.TerminalRejected, old.RequestState);
            Assert.Equal(RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor, old.LastResult!.ReasonCode);
        }
        finally { release.TrySetResult(); cancel.Cancel(); await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurchaseWorkflowFinalCheckRetainsOnePreparationAcrossRefreshOrManualCancellation(bool cancelDuringRefresh)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var room = "confirmed-B";
        var checks = 0;
        var currentRoom = "confirmed-B";
        var marked = false;
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false, FactsUnknown = false });
        host.FlowRuntime.IsRoomIdentityCurrent = identity => identity == currentRoom;
        try
        {
            var launch = PurchaseWorkflowLaunch(SeedRoomWorkflow(host)) with
            {
                BeforeWriting = () => marked = true,
                IsUnwritten = () => !marked,
                ReadRoomIdentity = () => room,
            };
            string? prepared = null;
            Task Verify(CancellationToken _)
            {
                if (++checks == 3)
                {
                    prepared = Assert.Single(host.Runs.List()).RunId;
                    currentRoom = "reconnected-B";
                    if (cancelDuringRefresh) cancel.Cancel();
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "目标房间正在重连");
                }
                if (checks > 3) room = currentRoom;
                return Task.CompletedTask;
            }
            var result = await host.StartRoomOrchestrationWorkflowAsync(launch, Verify, cancel.Token).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(prepared);
            Assert.Equal(prepared, Assert.Single(host.Runs.List()).RunId);
            if (cancelDuringRefresh)
            {
                Assert.Equal("start_cancelled", result.ErrorCode);
                Assert.False(marked);
                Assert.True(host.Runs.Load(prepared!)!.StopRequested);
                room = currentRoom;
                var retry = await host.StartRoomOrchestrationWorkflowAsync(launch, Verify, CancellationToken.None);
                Assert.Equal("result_unknown", retry.ErrorCode);
                Assert.Equal(0, _pipe.CountOf("ext.task.start"));
            }
            else
            {
                Assert.Equal("success", result.Status);
                Assert.True(marked);
                Assert.Equal(prepared, result.JobId);
                var observed = await host.QueryRoomOrchestrationWorkflowAsync(prepared!, launch.IntentId, CancellationToken.None);
                Assert.Equal("reconnected-B", observed!.RoomIdentity);
            }
            Assert.Single(host.Runs.List());
        }
        finally { cancel.Cancel(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task PersistentRefreshReleasesWorkflowAdmissionAndAllowsTheOriginalIntentToContinue()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false, FactsUnknown = false });
        host.FlowRuntime.IsRoomIdentityCurrent = _ => true;
        try
        {
            var checks = 0;
            var marked = false;
            var launch = PurchaseWorkflowLaunch(SeedRoomWorkflow(host)) with
            {
                BeforeWriting = () => marked = true,
                IsUnwritten = () => !marked,
            };
            Task BeforeRegistration(CancellationToken _) => ++checks <= 2 ? Task.CompletedTask
                : throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "同房仍失联");
            var first = await host.StartRoomOrchestrationWorkflowAsync(launch, BeforeRegistration, budget.Token);
            Assert.Equal(RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor, first.ErrorCode);
            Assert.False(marked);
            var previous = Assert.Single(host.Runs.List());
            Assert.Equal(WorkflowRunState.Cancelled, previous.State);
            Assert.False(previous.StopRequested);
            var healthyChecks = 0;
            Task HealthyConnection(CancellationToken ct) => ++healthyChecks == 3
                ? Task.Delay(TimeSpan.FromMilliseconds(1200), ct) : Task.CompletedTask;
            var result = await host.StartRoomOrchestrationWorkflowAsync(launch, HealthyConnection, budget.Token);
            Assert.Equal("success", result.Status);
            Assert.True(marked);
            Assert.NotEqual(previous.RunId, result.JobId);
        }
        finally { await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StartReceiptOrUnknownCanBeReconciledByOriginalKeyWithoutReplaying(bool loseReceipt, bool cancelAfterWrite)
    {
        using var sendLifetime = new CancellationTokenSource();
        var marked = false;
        var launch = Launch();
        if (cancelAfterWrite) launch = launch with
        {
            IntentId = "room-orch-purchase-" + launch.IntentId,
            BeforeWriting = () => marked = true,
            IsUnwritten = () => !marked,
        };
        var key = CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId);
        var job = Guid.NewGuid().ToString("N");
        var terminal = false;
        (bool, string?, string?, object?) StartReply()
        {
            if (cancelAfterWrite) sendLifetime.Cancel();
            return loseReceipt ? (true, null, null, new { status = "queued" })
                : (true, null, null, new { status = "queued", taskHandle = job });
        }
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.config.describe" => (true, null, null, new { bgiEpoch = WireEpoch, configRevision = "r1",
                tasks = new[] { new { taskId = "node-1", enabled = true } } }),
            "ext.task.start" => StartReply(),
            "ext.task.queueStatus" => (true, null, null, new { bgiEpoch = WireEpoch, idempotencyKey = key,
                taskHandle = job, status = Volatile.Read(ref terminal) ? "completed" : "running",
                executionExitConfirmed = Volatile.Read(ref terminal) }),
            _ => null,
        };
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false, FactsUnknown = false });
        host.FlowRuntime.IsRoomIdentityCurrent = identity => identity == launch.RoomIdentity;
        try
        {
            var executor = new CommandExecutor(null!, "unused", () => _client, roomOrchestrationAdmission: host.AdmitExternalStartAsync);
            var result = await executor.StartRoomOrchestrationTaskAsync(launch, _ => Task.CompletedTask, sendLifetime.Token)
                .WaitAsync(TimeSpan.FromSeconds(10));
            if (cancelAfterWrite) Assert.True(marked && sendLifetime.IsCancellationRequested);
            Assert.Equal(loseReceipt ? "failed" : "success", result.Status);
            if (loseReceipt) Assert.Equal("result_unknown", result.ErrorCode);
            else Assert.Equal(job, result.JobId);
            Assert.False(result.IsTerminal);
            Assert.Equal(1, _pipe.CountOf("ext.task.start"));
            var duplicate = await executor.StartRoomOrchestrationTaskAsync(launch, _ => Task.CompletedTask, CancellationToken.None);
            Assert.NotEqual("success", duplicate.Status);
            Assert.Equal(1, _pipe.CountOf("ext.task.start"));

            Volatile.Write(ref terminal, true);
            var settled = await _client.QueryTaskQueueStatusByKeyAsync(key);
            Assert.True(settled!.ExecutionExitConfirmed);
            Assert.True(await host.ReconcileRoomOrchestrationTaskAsync(launch.IntentId, Epoch, settled, CancellationToken.None));
            Assert.True(await host.ReconcileRoomOrchestrationTaskAsync(launch.IntentId, Epoch, settled, CancellationToken.None));
            Assert.Equal(1, _pipe.CountOf("ext.task.start"));
        }
        finally { await host.ShutdownAsync(); }
    }
}
