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
    public async Task PurchaseSuccessorReconcilesAnAbandonedAdmissionWhenTheWireMarkerWasNeverWritten()
    {
        var marked = false;
        var launch = Launch() with
        {
            IntentId = "room-orch-purchase-" + Guid.NewGuid().ToString("N"),
            BeforeWriting = () => marked = true,
            IsUnwritten = () => !marked,
        };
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
            admissionWired: true, admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false, FactsUnknown = false });
        host.FlowRuntime.IsRoomIdentityCurrent = identity => identity == launch.RoomIdentity;
        try
        {
            var target = "onedragon:" + launch.Policy.SpecifiedTaskName;
            await host.AdmitExternalStartAsync(new ExternalStartAdmissionRequest
            {
                Namespace = "system", WorkflowId = target, ResourceRef = target,
                TriggerOccurrenceId = "system:" + key, SourceDetail = "system:room-orchestration",
                WireSubmitKey = key, Tier = ArbitrationTier.Plan, Priority = launch.Policy.SpecifiedTaskPriority,
                RoomOrchestration = launch,
                ExecuteAsync = _ => Task.FromResult(ExternalStartExecution.UnknownWith("fixture: interrupted before the write marker")),
            }, CancellationToken.None);
            Assert.False(marked);
            Assert.Equal(0, _pipe.CountOf("ext.task.start"));
            var executor = new CommandExecutor(null!, "unused", () => _client, roomOrchestrationAdmission: host.AdmitExternalStartAsync);
            var result = await executor.StartRoomOrchestrationTaskAsync(launch, _ => Task.CompletedTask, CancellationToken.None);
            Assert.Equal(job, result.JobId);
            Assert.True(marked);
            Assert.Equal(1, _pipe.CountOf("ext.task.start"));
        }
        finally { await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartReceiptOrUnknownCanBeReconciledByOriginalKeyWithoutReplaying(bool loseReceipt)
    {
        var launch = Launch();
        var key = CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId);
        var job = Guid.NewGuid().ToString("N");
        var terminal = false;
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.config.describe" => (true, null, null, new { bgiEpoch = WireEpoch, configRevision = "r1",
                tasks = new[] { new { taskId = "node-1", enabled = true } } }),
            "ext.task.start" => loseReceipt ? (true, null, null, new { status = "queued" })
                : (true, null, null, new { status = "queued", taskHandle = job }),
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
            var result = await executor.StartRoomOrchestrationTaskAsync(launch, _ => Task.CompletedTask, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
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
