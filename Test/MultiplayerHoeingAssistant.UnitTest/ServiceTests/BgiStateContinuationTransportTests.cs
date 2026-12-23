using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

/// <summary>Exercises the actual SDK on a private named pipe, including frozen start payloads and retained result frames.</summary>
[Collection("TaskCenterPipeTransport")]
public sealed class BgiStateContinuationTransportTests : IAsyncLifetime
{
    private readonly BgiInstancePipeDouble _pipe = new() { StateContinuationForTest = true };
    private readonly DateTimeOffset _expiry = DateTimeOffset.UtcNow.AddHours(1);
    private string? _previousPipe;
    private string? _previousIpcPipe;
    private BgiExternalClient _client = null!;
    private BgiEpoch Epoch => _client.ServerEpoch!;

    public async Task InitializeAsync()
    {
        _previousPipe = BgiExternalClient.PipeNameOverrideForTest;
        _previousIpcPipe = IpcClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = _pipe.PipeName;
        IpcClient.PipeNameOverrideForTest = _pipe.PipeName;
        _pipe.Start();
        _client = new BgiExternalClient();
        Assert.Equal(BgiExternalLinkState.Ready, await _client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(_client.HasCapability(BgiExternalClient.StateContinuationCapability));
        Assert.NotNull(_client.ServerEpoch);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _pipe.DisposeAsync();
        BgiExternalClient.PipeNameOverrideForTest = _previousPipe;
        IpcClient.PipeNameOverrideForTest = _previousIpcPipe;
    }

    [Fact]
    public async Task OrdinaryPurchaseActionKeepsTheOriginalStopVersionWithoutAcquiringRetention()
    {
        var epoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc };
        var reply = await _client.SubmitTaskStartAsync("等待任务", null, 0, 0,
            idempotencyKey: "purchase-action/original", bgiEpoch: epoch, expectedStopVersion: 7);
        Assert.True(reply.Success);
        var sent = Assert.Single(Starts());
        Assert.Equal(7L, sent.GetProperty("expectedStopVersion").GetInt64());
        Assert.False(sent.TryGetProperty("retainUntilAcknowledged", out _));
        await Assert.ThrowsAsync<BgiNotSentException>(() => _client.SubmitTaskStartAsync("后继任务", null, 0, 0,
            idempotencyKey: "purchase-action/other", bgiEpoch: epoch with { startTicksUtc = 1L }, expectedStopVersion: 7));
        Assert.Single(Starts());
    }

    [Fact]
    public async Task SpecifiedTaskCanBeWithdrawnWhileWaitingForPipeWrite()
    {
        var writeLock = (SemaphoreSlim)typeof(BgiExternalClient).GetField("_writeLock", PrivateInstance)!.GetValue(_client)!;
        using var intent = new CancellationTokenSource();
        await writeLock.WaitAsync();
        try
        {
            var launch = _client.SubmitTaskStartAsync("等待任务", null, 0, 0,
                idempotencyKey: "purchase-action/stopped", beforeWriteToken: intent.Token);
            Assert.False(launch.IsCompleted);
            intent.Cancel();
            var ex = await Assert.ThrowsAsync<BgiNotSentException>(() => launch.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(BgiNotSentException.LocalRequestRejected, ex.EvidenceCode);
            Assert.Empty(Starts());
        }
        finally { writeLock.Release(); }
    }

    private object Fence(long stopVersion) => new
    {
        stopVersion, monotonicFrequency = Stopwatch.Frequency,
        lastManualStopTimestamp = stopVersion > 0 ? (long?)Stopwatch.GetTimestamp() : null,
        bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc }
    };

    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private (ViewModels.MainViewModel Vm, OnlineHoeingBatch Batch) PrepareRoomSwitchCompletion(long stopVersion = 0, bool priority = false)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var batch = new OnlineHoeingBatch(new("room-switch-receipt", 31, 0, 0, 1, "completed", "")
        {
            Protocol = "hoeing.start.v2", StateContinuation = true, PriorityRecovery = priority, ParticipantUids = ["self"],
            Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>> { ["self"] = [new("锄地", "group")] }
        }, "self", new() { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "group", SpecifiedTaskName = "原房收尾" })
        {
            ExecutionEpoch = Epoch, StateContinuationEnabled = true, StateContinuationStopVersion = stopVersion,
            TakenOver = true, PolicyTicketReleased = true, CoordinatedSucceeded = true,
        };
        if (priority) batch.EnsureRecoveryStopSignal();
        batch.MarkLocalSuccess(Epoch);
        var vm = new ViewModels.MainViewModel();
        var type = vm.GetType();
        type.GetField("_commandExecutor", PrivateInstance)!.SetValue(vm, new CommandExecutor(null!, "unused", () => _client));
        type.GetField("_externalClient", PrivateInstance)!.SetValue(vm, _client);
        type.GetField("_activeBatch", PrivateInstance)!.SetValue(vm, batch);
        batch.FreezeControlContext((string)type.GetMethod("CurrentControlContext", PrivateInstance)!.Invoke(vm, null)!);
        return (vm, batch);
    }

    private static Task RunCompletion(ViewModels.MainViewModel vm, OnlineHoeingBatch batch) =>
        (Task)vm.GetType().GetMethod("ApplyPolicyTeardownOnceAsync", PrivateInstance)!.Invoke(vm, [batch, "联机锄地", false, null])!;

    private static void SwitchRoom(ViewModels.MainViewModel vm) =>
        vm.GetType().GetMethod("PreemptBatchForBgiRoomSwitch", PrivateInstance)!.Invoke(vm, null);

    private (bool Success, string? ErrorCode, string? ErrorMessage, object? Payload)? CompletionPreparation(string operation)
    {
        var epoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc };
        return operation switch
        {
            "ext.task.status" => (true, null, null, new { bgiEpoch = epoch, slotOccupied = false, executionIdentityAvailable = false }),
            "ext.config.describe" => (true, null, null, new { bgiEpoch = epoch, configRevision = "r1", tasks = new[] { new { enabled = true } } }),
            WorkflowStopAuthority.Operation => (true, null, null, Fence(0)),
            _ => null,
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RoomSwitchRecoversLostCompletionStartReceiptAndWaitsForExactJobExit(bool restoreStoppedCheckpoint)
    {
        var (vm, batch) = PrepareRoomSwitchCompletion(priority: restoreStoppedCheckpoint);
        var accepted = new TaskCompletionSource<(string Key, string Job)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var awaitingExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = "unavailable";
        var statusReads = 0;
        var exited = false;
        var acceptAck = false;
        var epoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc };
        _pipe.DropReplyForOperation = "ext.task.start";
        _pipe.BodyForTest = (op, data) =>
        {
            if (op == "ext.task.start")
            {
                var job = Guid.NewGuid().ToString("N");
                accepted.TrySetResult((data!.Value.GetProperty("idempotencyKey").GetString()!, job));
                return (true, null, null, new { status = "queued", taskHandle = job });
            }
            if (op == "ext.task.queueStatus")
            {
                var mode = Volatile.Read(ref lookup);
                if (mode == "unavailable") return (false, "state_unavailable", "暂不可读", null);
                var original = accepted.Task.GetAwaiter().GetResult();
                var terminal = Volatile.Read(ref exited);
                return (true, null, null, new { status = mode == "not_found" ? mode : terminal ? "queueCancelled" : "running",
                    executionExitConfirmed = terminal, cancelled = terminal,
                    idempotencyKey = mode == "other_key" ? "other" : original.Key,
                    taskHandle = mode == "not_found" ? null : mode == "bad_handle" ? "invalid" : original.Job,
                    bgiEpoch = mode == "other_epoch" ? new { epoch.processId, startTicksUtc = epoch.startTicksUtc + 1 } : epoch });
            }
            if (op == "ext.task.cancel") return (true, null, null, new { status = "stop_requested" });
            if (op == "ext.task.acknowledge") return Volatile.Read(ref acceptAck)
                ? (true, null, null, new { status = "acknowledged" }) : (false, "unavailable", "结果确认暂不可用", null);
            if (op == "ext.job.status")
            {
                var original = accepted.Task.GetAwaiter().GetResult();
                var read = Interlocked.Increment(ref statusReads);
                if (read >= 3) awaitingExit.TrySetResult();
                return (true, null, null, new { status = "cancelled", bgiEpoch = epoch, job = new { jobId = original.Job,
                    idempotencyKey = read == 1 ? "other" : original.Key, state = "cancelled", exitConfirmed = read == 1 || Volatile.Read(ref exited) } });
            }
            return CompletionPreparation(op);
        };
        var worker = RunCompletion(vm, batch);
        try
        {
            var original = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(batch.PolicyRequestKey, original.Key);
            Assert.Null(batch.PolicyExecution);
            SwitchRoom(vm);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(batch.ExplicitStopRequested);
            if (restoreStoppedCheckpoint)
            {
                Assert.False(await batch.WaitCancelledPolicyCleanupAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                var saved = batch.CaptureRecovery();
                var context = batch.ControlContext;
                batch.MarkSettled();
                batch = OnlineHoeingBatch.Restore(saved);
                batch.FreezeControlContext(context);
                vm.GetType().GetField("_activeBatch", PrivateInstance)!.SetValue(vm, batch);
                batch.RunTask = (Task)vm.GetType().GetMethod("RunAcceptedHoeingBatchAsync", PrivateInstance)!.Invoke(vm, [batch])!;
                await batch.RunTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(batch.HasPolicyCleanup);
                Assert.False(batch.LocalCleanupConfirmed);
                Assert.True(batch.IsAlive);
            }
            foreach (var mode in new[] { "unavailable", "not_found", "other_key", "other_epoch", "bad_handle" })
            {
                Volatile.Write(ref lookup, mode);
                Assert.False(await batch.WaitCancelledPolicyCleanupAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.True(batch.PolicySendUnknown);
                Assert.Null(batch.PolicyExecution);
                Assert.False(batch.LocalCleanupConfirmed);
                Assert.False(batch.CleanupConfirmed);
                Assert.Equal(0, _pipe.CountOf("ext.task.cancel"));
            }
            Volatile.Write(ref lookup, "original");
            var cleanup = batch.WaitCancelledPolicyCleanupAsync();
            await awaitingExit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(cleanup.IsCompleted);
            Assert.False(batch.LocalCleanupConfirmed);
            Assert.False(batch.CleanupConfirmed);
            Assert.Equal(0, _pipe.CountOf("ext.task.acknowledge"));
            Volatile.Write(ref exited, true);
            Assert.False(await cleanup.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(batch.PolicyTerminalResult?.ExecutionExitConfirmed);
            Assert.False(batch.CleanupConfirmed);
            Volatile.Write(ref acceptAck, true);
            Assert.True(await batch.WaitCancelledPolicyCleanupAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(batch.PolicyResultAcknowledged);
            Assert.True(batch.LocalCleanupConfirmed);
            Assert.True(batch.CleanupConfirmed);
            Assert.Equal(original.Job, batch.PolicyExecution!.JobId);
            Assert.False(batch.PolicySendUnknown);
            Assert.All(_pipe.Received.Where(r => r.Operation == "ext.task.queueStatus"), frame =>
                Assert.Equal(original.Key, frame.Data!.Value.GetProperty("idempotencyKey").GetString()));
            var cancel = Assert.Single(_pipe.Received.Where(r => r.Operation == "ext.task.cancel")).Data!.Value;
            Assert.Equal(original.Job, cancel.GetProperty("taskHandle").GetString());
            Assert.Equal("v1", cancel.GetProperty("ownedOnly").GetString());
            Assert.Equal(epoch.processId, cancel.GetProperty("bgiEpoch").GetProperty("processId").GetInt32());
            Assert.Equal(epoch.startTicksUtc, cancel.GetProperty("bgiEpoch").GetProperty("startTicksUtc").GetInt64());
            Assert.All(_pipe.Received.Where(r => r.Operation == "ext.job.status"), frame =>
                Assert.Equal(original.Job, frame.Data!.Value.GetProperty("jobId").GetString()));
            var acks = _pipe.Received.Where(frame => frame.Operation == "ext.task.acknowledge").ToArray();
            Assert.Equal(2, acks.Length);
            Assert.All(acks, frame =>
            {
                var ack = frame.Data!.Value;
                Assert.Equal(original.Key, ack.GetProperty("submissionKey").GetString());
                Assert.Equal(original.Job, ack.GetProperty("taskHandle").GetString());
                Assert.Equal(epoch.processId, ack.GetProperty("bgiEpoch").GetProperty("processId").GetInt32());
                Assert.Equal(epoch.startTicksUtc, ack.GetProperty("bgiEpoch").GetProperty("startTicksUtc").GetInt64());
            });
            Assert.Single(Starts());
            Assert.DoesNotContain(_pipe.Received, r => r.Operation is "task.start" or "ext.task.stop" or "task.stop");
        }
        finally
        {
            Volatile.Write(ref exited, true);
            batch.Cancel();
            batch.MarkSettled();
            if (vm.GetType().GetField("_taskCenterHost", PrivateInstance)!.GetValue(vm) is TaskCenterHost host)
                await host.ShutdownAsync();
        }
    }

    [Fact]
    public async Task RoomSwitchReleasesLostCompletionAfterOriginalProcessExitsWithoutTouchingReplacement()
    {
        var replacement = _client;
        OnlineHoeingBatch? batch = null;
        try
        {
            using (var original = await ReplacementBgiPipe.StartAsync(dropStartReply: true))
            {
                BgiExternalClient.PipeNameOverrideForTest = original.PipeName;
                using var originalClient = new BgiExternalClient();
                Assert.Equal(BgiExternalLinkState.Ready, await originalClient.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
                _client = originalClient;
                var prepared = PrepareRoomSwitchCompletion(stopVersion: 7);
                batch = prepared.Batch;
                batch.PolicySubmitPayload = CommandExecutor.FreezeCompletionStart(new("原房收尾", false, "r1", 0, null));
                var worker = RunCompletion(prepared.Vm, batch);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (original.CountOf("ext.task.start") == 0) await Task.Delay(10, timeout.Token);
                SwitchRoom(prepared.Vm);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.WaitAsync(timeout.Token));
                _client = replacement;
                Assert.True(CommandExecutor.ProbeOriginalBgiProcess(batch.ExecutionEpoch!));
                Assert.False(await batch.WaitCancelledPolicyCleanupAsync().WaitAsync(timeout.Token));
                Assert.False(batch.CleanupConfirmed);
                Assert.Equal(1, original.CountOf("ext.task.start"));
            }
            Assert.False(CommandExecutor.ProbeOriginalBgiProcess(batch.ExecutionEpoch!));
            Assert.True(await batch.WaitCancelledPolicyCleanupAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(batch.LocalCleanupConfirmed);
            Assert.True(batch.PolicySendUnknown);
            Assert.Null(batch.PolicyExecution);
            Assert.Null(batch.PolicyTerminalResult);
            Assert.DoesNotContain(_pipe.Received, frame => frame.Operation is "ext.task.start" or "ext.task.cancel"
                or "ext.task.acknowledge" or "ext.task.queueStatus" or "ext.job.status" or "task.stop" or "ext.task.stop");
        }
        finally { _client = replacement; BgiExternalClient.PipeNameOverrideForTest = _pipe.PipeName; batch?.Cancel(); batch?.MarkSettled(); }
    }

    [Fact]
    public async Task RoomSwitchDuringCompletionStopFenceReadCleansUpWithoutAnUnsentJob()
    {
        var (vm, batch) = PrepareRoomSwitchCompletion();
        var readingFence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipe.DropReplyForOperation = WorkflowStopAuthority.Operation;
        _pipe.BodyForTest = (op, _) =>
        {
            if (op == WorkflowStopAuthority.Operation) readingFence.TrySetResult();
            return CompletionPreparation(op);
        };
        var worker = RunCompletion(vm, batch);
        try
        {
            await readingFence.Task.WaitAsync(TimeSpan.FromSeconds(5));
            SwitchRoom(vm);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await batch.WaitCancelledPolicyCleanupAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(batch.PolicyStartAttempted);
            Assert.False(batch.PolicySendUnknown);
            Assert.Empty(Starts());
            Assert.DoesNotContain(_pipe.Received, r => r.Operation is "ext.task.queueStatus" or "ext.task.cancel" or "task.stop" or "ext.task.stop");
        }
        finally { batch.Cancel(); batch.MarkSettled(); }
    }

    [Fact]
    public async Task RetainedStartReadsProductionManualStopEndpoint_WhenTaskStatusHasNoStopVersion()
    {
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.task.status" => (true, null, null, new
            {
                running = true, slotOccupied = true,
                bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc }
            }),
            WorkflowStopAuthority.Operation => (true, null, null, Fence(7)),
            _ => null
        };
        var ordinaryStatus = await _client.SendCommandAsync("ext.task.status");
        using (var json = JsonDocument.Parse(ordinaryStatus.Data!))
            Assert.False(json.RootElement.TryGetProperty("stopVersion", out _));
        Assert.Equal(7L, await _client.ReadStateContinuationStopVersionAsync(Epoch));
        Assert.True((await Start("production-stop-fence", expectedStopVersion: 7)).Success);
        Assert.Equal(7, Assert.Single(Starts()).GetProperty("expectedStopVersion").GetInt64());
        Assert.Equal(2, _pipe.CountOf(WorkflowStopAuthority.Operation));
        Assert.Equal(1, _pipe.CountOf("ext.task.status"));
    }

    [Fact]
    public async Task ConfirmedExitedOldBatchClearsTicketAndFenceBeforeNextBatchSuspends()
    {
        var previousV2 = IpcClient.PipeNameOverrideForTest;
        IpcClient.PipeNameOverrideForTest = _pipe.PipeName;
        var executor = new CommandExecutor(null!, "unused", () => _client) { BgiRunningProbeOverride = () => true };
        var stopVersion = 6L;
        var suspends = new List<JsonElement>();
        using var oldSignal = Mistletoe.Shared.CoordinatedStopSignal.Create();
        using var newSignal = Mistletoe.Shared.CoordinatedStopSignal.Create();
        _pipe.BodyForTest = (operation, data) =>
        {
            if (operation == WorkflowStopAuthority.Operation) return (true, null, null, Fence(stopVersion));
            if (operation == "task.suspend")
            {
                var request = data!.Value;
                suspends.Add(request.Clone());
                return (true, null, null, new { status = "no_task", liveTask = false, quiesceConfirmed = true,
                    takeoverTicket = request.GetProperty("takeoverTicket").GetString(),
                    expectedExecutionInstanceId = (string?)null, expectedStateRevision = (long?)null });
            }
            if (operation == "task.resume") return (false, "stale_ticket", "old batch was manually stopped", null);
            if (operation is "task.status" or "ext.task.status")
                return (true, null, null, new { running = false, slotOccupied = true, executionSlotOccupied = true,
                    takeoverActive = false, hasSuspendedTaskContext = false,
                    bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc } });
            return null;
        };
        try
        {
            var idle = new CommandExecutor.ExecutionBoundarySnapshot(true, false, Epoch.ProcessId, Epoch.StartTicksUtc, null);
            Assert.Equal("success", (await executor.ExecuteSuspendAsync("old batch", idle, true,
                expectedStopVersion: 6, recoveryStopSignal: oldSignal.Name)).Status);
            var original = executor.TakeoverTicketSnapshot!;
            oldSignal.Stop(); stopVersion = 7;
            var release = await executor.ExecuteResumeAsync(cancel: true, expectedTicket: original);
            Assert.Equal("failed", release.Status);
            Assert.Equal("stale_ticket", release.ErrorCode);
            Assert.Equal(original, executor.TakeoverTicketSnapshot); // Internal ownedExit=false cannot dismiss the busy slot.
            Assert.True(await executor.ConfirmTakeoverRevokedAndClearAsync(original, Epoch,
                ownedExecutionExited: true, CancellationToken.None));
            Assert.Null(executor.TakeoverTicketSnapshot);
            Assert.Null(_client.TakeoverTicket);
            var privateFields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            Assert.Null(typeof(CommandExecutor).GetField("_retainedSuspendFenceTicket", privateFields)!.GetValue(executor));
            Assert.Null(typeof(CommandExecutor).GetField("_retainedSuspendStopVersion", privateFields)!.GetValue(executor));
            Assert.Equal("success", (await executor.ExecuteSuspendAsync("new explicit batch", idle, true,
                expectedStopVersion: 7, recoveryStopSignal: newSignal.Name)).Status);
            var replacement = executor.TakeoverTicketSnapshot;
            Assert.NotNull(replacement); Assert.NotEqual(original, replacement);
            Assert.Equal(2, suspends.Count);
            Assert.Equal(6, suspends[0].GetProperty("expectedStopVersion").GetInt64());
            Assert.Equal(7, suspends[1].GetProperty("expectedStopVersion").GetInt64());
            Assert.Equal(original, suspends[0].GetProperty("takeoverTicket").GetString());
            Assert.Equal(replacement, suspends[1].GetProperty("takeoverTicket").GetString());
            Assert.Equal(newSignal.Name, suspends[1].GetProperty("recoveryStopSignal").GetString());
            Assert.Equal(2, _pipe.CountOf(WorkflowStopAuthority.Operation));
            Assert.Empty(Starts());
        }
        finally { IpcClient.PipeNameOverrideForTest = previousV2; }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("negative")]
    [InlineData("malformed")]
    public async Task UnreadableManualStopFenceDoesNotDefaultToZeroOrSendStart(string kind)
    {
        _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation
            ? (true, null, null, kind == "negative" ? Fence(-1) : kind == "malformed"
                ? new { stopVersion = "invalid" } : new { }) : null;
        await Assert.ThrowsAsync<BgiNotSentException>(() => Start("unknown-stop-fence"));
        Assert.Empty(Starts());
    }

    private RoomOrchestrationLaunch RoomLaunch(string intentId, long stopVersion) => new(intentId,
        new MultiplayerHoeingAssistant.Models.TaskConflictPolicySettings
        {
            Policy = MultiplayerHoeingAssistant.Models.TaskConflictPolicy.RunSpecified,
            SpecifiedTaskType = "group", SpecifiedTaskName = "乙房准备", SpecifiedConfigRevision = "revision-frozen",
            SpecifiedStartMode = "beginning",
        }, Epoch, stopVersion, Stopwatch.GetTimestamp(), "confirmed-room-b");

    [Fact]
    public async Task RoomSuccessorExcludesSharedTicketBothAtFreezeAndActualSend()
    {
        _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation
            ? (true, null, null, Fence(7)) : null;
        _client.TakeoverTicket = "retired-ticket";
        var launch = RoomLaunch("successor-A-B", 7);
        var result = await _client.SubmitRoomOrchestrationTaskAsync(launch,
            new("乙房准备", false, "revision-frozen", 2, null), _ =>
            {
                _client.TakeoverTicket = "later-batch-ticket";
                return Task.CompletedTask;
            }, CancellationToken.None);
        Assert.True(result.Success);
        var sent = Assert.Single(Starts());
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("takeoverTicket").ValueKind);
        Assert.Equal(7, sent.GetProperty("expectedStopVersion").GetInt64());
        Assert.Equal("revision-frozen", sent.GetProperty("expectedConfigRevision").GetString());
        Assert.Equal("room-orchestration/successor-A-B", sent.GetProperty("idempotencyKey").GetString());
        Assert.Equal("confirmed-room-b", sent.GetProperty("roomOrchestrationRoomIdentity").GetString());
        Assert.True(sent.GetProperty("retainUntilAcknowledged").GetBoolean());
        Assert.Equal("later-batch-ticket", _client.TakeoverTicket); // Ordinary entries keep their own shared context.
    }

    [Fact]
    public async Task PurchaseSuccessorMarksTheWriteOnlyAfterTransientRoomRefreshRecovers()
    {
        _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation
            ? (true, null, null, Fence(7)) : null;
        var verifies = 0;
        var writes = 0;
        var launch = RoomLaunch("room-orch-purchase-refresh", 7) with
        {
            BeforeWriting = () => { Assert.Empty(Starts()); writes++; },
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await _client.SubmitRoomOrchestrationTaskAsync(launch,
            new("乙房准备", false, "revision-frozen", 2, null), _ =>
            {
                Assert.Equal(0, writes);
                if (++verifies == 1)
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "同房正在恢复连接");
                return Task.CompletedTask;
            }, deadline.Token);

        Assert.True(result.Success);
        Assert.Equal(2, verifies);
        Assert.Equal(1, writes);
        Assert.Single(Starts());
    }

    [Fact]
    public async Task CancellingPurchaseSuccessorWhileWaitingForChannelProvesNoWrite()
    {
        _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation
            ? (true, null, null, Fence(7)) : null;
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var launch = RoomLaunch("room-orch-purchase-cancel-wait", 7) with
        {
            BeforeWriting = () => throw new InvalidOperationException("Cancelled request must not enter the wire"),
        };
        var start = _client.SubmitRoomOrchestrationTaskAsync(launch, new("乙房准备", false, "revision-frozen", 2, null), _ =>
        {
            checking.TrySetResult();
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "同房正在恢复连接");
        }, cancel.Token);
        await checking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        var error = await Assert.ThrowsAsync<BgiNotSentException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(BgiNotSentException.LocalRequestRejected, error.EvidenceCode);
        Assert.Empty(Starts());
    }

    [Fact]
    public async Task RetriedUnwrittenPurchaseSuccessorKeepsItsWireIdentityAcrossRoomReconnect()
    {
        _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation
            ? (true, null, null, Fence(7)) : null;
        var launch = RoomLaunch("room-orch-purchase-reconnected", 7) with { WireRoomIdentity = "cutover-b" };
        var start = new CommandExecutor.CompletionStart("乙房准备", false, "revision-frozen", 2, null);
        await Assert.ThrowsAsync<BgiNotSentException>(() => _client.SubmitRoomOrchestrationTaskAsync(launch, start,
            _ => throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "原申请在发出前结束"), CancellationToken.None));
        Assert.Empty(Starts());
        var result = await _client.SubmitRoomOrchestrationTaskAsync(launch with { RoomIdentity = "reconnected-b" }, start,
            _ => Task.CompletedTask, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("cutover-b", Assert.Single(Starts()).GetProperty("roomOrchestrationRoomIdentity").GetString());
    }

    [Fact]
    public async Task RoomSuccessorStopDriftAndFinalVerifierRefusalNeverSend()
    {
        _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation
            ? (true, null, null, Fence(8)) : null;
        await Assert.ThrowsAsync<BgiStateContinuationStoppedException>(() => _client.SubmitRoomOrchestrationTaskAsync(
            RoomLaunch("stopped-before-freeze", 7), new("乙房准备", false, "revision-frozen", 2, null),
            _ => Task.CompletedTask, CancellationToken.None));
        await Assert.ThrowsAsync<BgiNotSentException>(() => _client.SubmitRoomOrchestrationTaskAsync(
            RoomLaunch("competing-online-batch", 8), new("乙房准备", false, "revision-frozen", 2, null),
            _ => throw new OperationCanceledException("乙批次已优先受理"), CancellationToken.None));
        Assert.Empty(Starts());
    }

    private Task<BgiTaskSubmitResult> Start(string key, string config = "收尾任务", string batch = "batch-A",
        IReadOnlyList<string>? participants = null, long? expectedStopVersion = null, BgiEpoch? targetEpoch = null)
    {
        var original = targetEpoch ?? Epoch;
        return _client.SubmitTaskStartAsync(null, config, 0, 43,
            idempotencyKey: key, expectedConfigRevision: "revision-frozen",
            bgiEpoch: new { processId = original.ProcessId, startTicksUtc = original.StartTicksUtc },
            expiresAtUtc: _expiry, coordinatedHoeing: true, hoeingBatchId: batch,
            hoeingParticipantUids: participants ?? ["100000001", "100000002"], retainUntilAcknowledged: true,
            expectedStopVersion: expectedStopVersion);
    }

    private JsonElement[] Starts() => _pipe.Received.Where(r => r.Operation == "ext.task.start")
        .Select(r => r.Data!.Value).ToArray();

    [Theory]
    [InlineData(false, false, false, false, 0)]
    [InlineData(false, true, false, false, 0)]
    [InlineData(true, false, false, false, 0)]
    [InlineData(false, false, true, false, 0)]
    [InlineData(false, false, false, true, 0)]
    [InlineData(true, false, false, true, 4)]
    public async Task OwnedExecutorExitRecoversFrozenCompletionOnlyAfterExitAndKeepsStopFence(bool native, bool loseReleaseReply,
        bool managed, bool lostSignal, long replacementVersion)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120" }) start.ArgumentList.Add(arg);
        using var oldProcess = Process.Start(start)!;
        var oldEpoch = new BgiEpoch { ProcessId = oldProcess.Id, StartTicksUtc = oldProcess.StartTime.ToUniversalTime().Ticks };
        var previousV2 = IpcClient.PipeNameOverrideForTest;
        IpcClient.PipeNameOverrideForTest = _pipe.PipeName;
        string? heldTicket = null;
        var reservations = 0; var releases = 0; var launches = 0; var managedCalls = 0;
        var newJob = Guid.NewGuid().ToString("N");
        Mistletoe.Shared.CoordinatedStopSignal? peerStop = null;
        JsonElement? resumedPayload = null;
        var batch = new OnlineHoeingBatch(new("process-completion", 9, 0, 0, 1, "completed", "")
        {
            Protocol = "hoeing.start.v2", PriorityRecovery = true, StateContinuation = true,
            ParticipantUids = ["self"], Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>
                { ["self"] = [new("original", "group")] }
        }, "self", new() { Policy = native || managed ? Models.TaskConflictPolicy.Resume : Models.TaskConflictPolicy.RunSpecified,
            SpecifiedTaskName = "frozen-config", SpecifiedTaskType = "group" })
        {
            ManagedRunId = managed ? "original-managed-run" : null,
            ExecutionEpoch = oldEpoch, StateContinuationEnabled = true, StateContinuationStopVersion = 7,
            TakenOver = true, TakeoverTicket = "old-reservation", PolicyStartAttempted = true,
            PolicySubmitPayload = new Dictionary<string, object?> { ["name"] = "frozen-config", ["oneDragon"] = false, ["revision"] = "frozen-revision" },
            SuspendedRawData = JsonSerializer.Serialize(new { recoverySnapshot = new { TaskType = "solo",
                ProjectName = "original-solo", ManagedByWorkflow = managed, NodeId = managed ? "B" : (string?)null, SoloSettingsJson = "{\"exact\":true}" } }),
        };
        batch.MarkLocalSuccess(oldEpoch); batch.EnsureRecoveryStopSignal();
        var oldJob = Guid.NewGuid().ToString("N");
        batch.RecordPolicyExecution(new(oldJob, oldEpoch, true));
        var oldKey = native || managed ? "resume/old-reservation" : batch.PolicyRequestKey;
        var originalSnapshot = batch.SuspendedRawData;
        var originalIntent = batch.CompletionIntentTimestamp;
        var oldSignalName = batch.RecoveryStopSignal!.Name;
        if (lostSignal)
        {
            var checkpoint = batch.CaptureRecovery();
            batch.RecoveryStopSignal.Dispose(); // Both old holders are gone after the simulated process exit.
            batch = OnlineHoeingBatch.Restore(checkpoint);
            Assert.Null(batch.RecoveryStopSignal);
        }
        var executor = new CommandExecutor(null!, "unused", () => _client);
        executor.SeedTakeoverStateForTest("old-reservation", oldEpoch);
        executor.CoordinatedTakeoverAllocated = (ticket, _) =>
        { batch.TakeoverTicket = ticket; batch.PolicyTicketReleased = false; batch.CompletionRecoveryReservationAcquired = false; };
        _pipe.BodyForTest = (op, data) =>
        {
            if (op == WorkflowStopAuthority.Operation) return (true, null, null, new
            {
                stopVersion = replacementVersion, monotonicFrequency = Stopwatch.Frequency,
                lastManualStopTimestamp = replacementVersion > 0 ? (long?)(originalIntent - 1) : null,
                previousPurchaseStopTimestamp = lostSignal ? (long?)(originalIntent - 1) : null,
                previousStopHistoryKnown = true,
                bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc }
            });
            if (op is "task.status" or "ext.task.status")
                return (true, null, null, new { running = false, slotOccupied = false, executionSlotOccupied = false,
                    executionIdentityAvailable = false, takeoverActive = heldTicket is not null, hasSuspendedTaskContext = false,
                    bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc } });
            if (op == "task.suspend")
            {
                reservations++; heldTicket = data!.Value.GetProperty("takeoverTicket").GetString();
                Assert.Equal(replacementVersion, data.Value.GetProperty("expectedStopVersion").GetInt64());
                peerStop = Mistletoe.Shared.CoordinatedStopSignal.Open(data.Value.GetProperty("recoveryStopSignal").GetString());
                Assert.NotNull(peerStop);
                return (true, null, null, new { takeoverTicket = heldTicket, quiesceConfirmed = true, liveTask = false,
                    expectedExecutionInstanceId = (string?)null, expectedStateRevision = (long?)null });
            }
            if (op == "task.resume")
            {
                if (data!.Value.TryGetProperty("cancel", out var cancel) && cancel.ValueKind == JsonValueKind.True)
                {
                    releases++; heldTicket = null;
                    if (loseReleaseReply && releases == 1) throw new IOException("release applied; reply lost");
                    return (true, null, null, new { status = "cleared_not_resumed" });
                }
                resumedPayload = data.Value.Clone(); heldTicket = null;
                return (true, null, null, new { status = "queued", attemptId = newJob, idempotencyKey = "resume/" + batch.TakeoverTicket });
            }
            if (op == "ext.task.start")
                return (true, null, null, new { status = "queued", taskHandle = newJob, queuePosition = 0 });
            return null;
        };
        async Task<bool> Recover() => await ViewModels.MainViewModel.EnsureCompletionExecutorAsync(batch, executor,
            () => _client, _ => { launches++; return Task.FromResult<string?>(null); }, () => oldKey,
            native, () => batch.Cts.Token.ThrowIfCancellationRequested(), batch.Cts.Token,
            managed ? (previous, replacement, token) =>
            {
                managedCalls++;
                Assert.True(oldProcess.HasExited);
                Assert.Equal(oldEpoch.ProcessId, previous.ProcessId);
                Assert.Equal(Epoch.ProcessId, replacement.ProcessId);
                Assert.NotNull(peerStop); Assert.False(peerStop.IsStopped);
                Assert.Null(heldTicket); Assert.Null(executor.TakeoverTicketSnapshot);
                Assert.Equal(replacementVersion, batch.StateContinuationStopVersion);
                token.ThrowIfCancellationRequested();
                return Task.FromResult(true); // Host/Runner callback itself is covered by the production-admission case.
            } : null);
        try
        {
            Assert.False(await Recover());
            Assert.Equal(0, launches); Assert.Equal(0, reservations);
            Assert.Same(oldEpoch, batch.ExecutionEpoch);
            oldProcess.Kill(); await oldProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await Recover());
            Assert.Equal(1, launches); Assert.Equal(1, reservations);
            Assert.Equal(native ? 0 : 1, releases);
            Assert.Null(batch.ProcessRecoveryPreviousEpoch);
            Assert.Equal(Epoch.ProcessId, batch.ExecutionEpoch!.ProcessId);
            Assert.Equal(replacementVersion, batch.StateContinuationStopVersion);
            Assert.Equal(originalIntent, batch.CompletionIntentTimestamp);
            if (lostSignal) Assert.NotEqual(oldSignalName, batch.RecoveryStopSignal!.Name);
            Assert.True(CoordinatedBatchLoop.SameEpoch(oldEpoch, batch.LocalSuccessEpoch));
            Assert.Equal(oldJob, Assert.Single(batch.FailedPolicyAttempts).TaskHandle);
            Assert.Equal("executor_exited_result_unknown", batch.FailedPolicyAttempts[0].ErrorCode);
            Assert.Equal(originalSnapshot, batch.SuspendedRawData);
            Assert.True(await Recover());
            Assert.Equal(1, reservations);
            if (managed)
            {
                Assert.Equal(1, managedCalls);
                Assert.Empty(Starts());
                peerStop!.Stop(); batch.ObserveRecoveryStopSignal();
                Assert.True(batch.IsCancellationRequested);
                return;
            }
            CommandResult sent;
            if (native)
            {
                Assert.True(CommandExecutor.TryReadNativeResumeSnapshot(batch.SuspendedRawData, out var original));
                sent = await executor.ExecuteResumeAsync(expectedTicket: batch.TakeoverTicket,
                    recoverySnapshot: original, expectedStopVersion: batch.StateContinuationStopVersion,
                    recoveryStopSignal: batch.RecoveryStopSignal!.Name);
                Assert.Equal("original-solo", resumedPayload!.Value.GetProperty("recoverySnapshot").GetProperty("ProjectName").GetString());
            }
            else
            {
                sent = await executor.StartRetainedCompletionActionAsync(batch, batch.Cts.Token);
                var request = Assert.Single(Starts());
                Assert.Equal("frozen-config", request.GetProperty("groupName").GetString());
                Assert.Equal("frozen-revision", request.GetProperty("expectedConfigRevision").GetString());
                Assert.NotEqual(oldKey, request.GetProperty("idempotencyKey").GetString());
                Assert.True(!request.TryGetProperty("takeoverTicket", out var releasedTicket) || releasedTicket.ValueKind == JsonValueKind.Null);
                Assert.Null(executor.TakeoverTicketSnapshot);
                Assert.Null(_client.TakeoverTicket);
            }
            Assert.Equal("success", sent.Status);
            peerStop!.Stop();
            batch.ObserveRecoveryStopSignal();
            Assert.True(batch.IsCancellationRequested);
        }
        finally
        {
            if (!oldProcess.HasExited) { oldProcess.Kill(); await oldProcess.WaitForExitAsync(); }
            peerStop?.Dispose(); batch.RecoveryStopSignal?.Dispose();
            IpcClient.PipeNameOverrideForTest = previousV2;
        }
    }

    [Fact]
    public async Task NativeResumeLostReplyAndUnavailableReleaseStatusEventuallyUseOneFreshReservation()
    {
        var previousV2 = IpcClient.PipeNameOverrideForTest;
        IpcClient.PipeNameOverrideForTest = _pipe.PipeName;
        var oldTicket = "lost-native-resume";
        var oldJob = Guid.NewGuid().ToString("N");
        var nextJob = Guid.NewGuid().ToString("N");
        var resumeCalls = 0; var suspends = 0; var statusReads = 0;
        string? nextTicket = null;
        JsonElement? newResumePayload = null;
        var batch = new OnlineHoeingBatch(new("native-reply-loss", 11, 0, 0, 1, "completed", "")
        {
            Protocol = "hoeing.start.v2", PriorityRecovery = true, StateContinuation = true,
            ParticipantUids = ["self"], Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>
                { ["self"] = [new("original", "group")] }
        }, "self", new() { Policy = Models.TaskConflictPolicy.Resume })
        {
            ExecutionEpoch = Epoch, StateContinuationEnabled = true, StateContinuationStopVersion = 7,
            TakeoverTicket = oldTicket, TakenOver = true, PolicyStartAttempted = true,
            SuspendedRawData = JsonSerializer.Serialize(new { recoverySnapshot = new
                { TaskType = "solo", ProjectName = "specific-solo", NodeId = (string?)null,
                    ManagedByWorkflow = false, SoloSettingsJson = "{\"mode\":\"frozen\"}" } })
        };
        batch.MarkLocalSuccess(Epoch); batch.EnsureRecoveryStopSignal();
        var executor = new CommandExecutor(null!, "unused", () => _client);
        executor.SeedTakeoverStateForTest(oldTicket, Epoch);
        executor.CoordinatedTakeoverAllocated = (ticket, _) =>
        { batch.TakeoverTicket = ticket; batch.PolicyTicketReleased = false; };
        _pipe.BodyForTest = (op, data) =>
        {
            if (op == "task.resume")
            {
                resumeCalls++;
                if (resumeCalls == 1) throw new IOException("accepted original resume, reply lost");
                newResumePayload = data!.Value.Clone();
                return (true, null, null, new { status = "queued", attemptId = nextJob,
                    idempotencyKey = "resume/" + nextTicket });
            }
            if (op == WorkflowStopAuthority.Operation) return (true, null, null, Fence(7));
            if (op is "task.status" or "ext.task.status")
            {
                statusReads++;
                if (statusReads <= 4) return (false, "state_unavailable", "temporary read failure", null);
                return (true, null, null, new { running = false, slotOccupied = false, executionSlotOccupied = false,
                    executionIdentityAvailable = false, takeoverActive = false, hasSuspendedTaskContext = false,
                    bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc } });
            }
            if (op == "task.suspend")
            {
                suspends++; nextTicket = data!.Value.GetProperty("takeoverTicket").GetString();
                return (true, null, null, new { takeoverTicket = nextTicket, quiesceConfirmed = true, liveTask = false,
                    expectedExecutionInstanceId = (string?)null, expectedStateRevision = (long?)null });
            }
            if (op == "ext.task.queueStatus")
            {
                var key = data!.Value.GetProperty("idempotencyKey").GetString();
                var original = key == "resume/" + oldTicket;
                return (true, null, null, new { idempotencyKey = key, taskHandle = original ? oldJob : nextJob,
                    status = original ? "failed" : "completed", executionExitConfirmed = true,
                    bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc } });
            }
            if (op == "ext.task.acknowledge") return (true, null, null, new { status = "acknowledged" });
            return null;
        };
        try
        {
            var lost = await executor.ExecuteResumeAsync(expectedTicket: oldTicket);
            Assert.Equal("failed", lost.Status); Assert.Equal(oldTicket, executor.TakeoverTicketSnapshot);
            await ViewModels.MainViewModel.RunCompletionContinuationAsync(batch, new()
            {
                RequireAuthority = () => { }, CanRetryNativeResume = true,
                ExpectedRequestKey = () => batch.TakeoverTicket is { } ticket ? "resume/" + ticket : null,
                Reconcile = async ct => { await executor.ReconcileCompletionTicketAsync(batch, ct); return true; },
                ConfirmRetryReservationReleased = async ct =>
                { await executor.ReconcileCompletionTicketAsync(batch, ct); return executor.TakeoverTicketSnapshot is null; },
                Prepare = async ct =>
                {
                    var idle = await executor.CaptureExecutionBoundarySnapshotAsync();
                    var reserved = await executor.ExecuteSuspendAsync("native retry", idle, true,
                        batch.StateContinuationStopVersion, batch.RecoveryStopSignal!.Name);
                    return reserved.Status == "success";
                },
                Start = async ct =>
                {
                    Assert.True(CommandExecutor.TryReadNativeResumeSnapshot(batch.SuspendedRawData, out var snapshot));
                    batch.PolicyStartAttempted = true;
                    var accepted = await executor.ExecuteResumeAsync(expectedTicket: batch.TakeoverTicket,
                        cancellationToken: ct, recoverySnapshot: snapshot,
                        expectedStopVersion: batch.StateContinuationStopVersion, recoveryStopSignal: batch.RecoveryStopSignal!.Name);
                    if (accepted.Status == "success") batch.PolicyTicketReleased = true;
                    return accepted;
                },
                Query = ct => _client.QueryTaskQueueStatusByKeyAsync("resume/" + batch.TakeoverTicket, ct),
                Acknowledge = (result, ct) => _client.AcknowledgeTaskResultAsync(result.IdempotencyKey!, result.TaskHandle!, result.Epoch!, ct),
                Delay = ct => Task.Delay(1, ct)
            }, batch.Cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, resumeCalls); Assert.Equal(1, suspends); Assert.True(statusReads > 4);
            Assert.NotEqual(oldTicket, nextTicket); Assert.Null(executor.TakeoverTicketSnapshot);
            Assert.Equal("specific-solo", newResumePayload!.Value.GetProperty("recoverySnapshot").GetProperty("ProjectName").GetString());
            Assert.Equal("{\"mode\":\"frozen\"}", newResumePayload.Value.GetProperty("recoverySnapshot").GetProperty("SoloSettingsJson").GetString());
            Assert.Equal(7, newResumePayload.Value.GetProperty("expectedStopVersion").GetInt64());
            Assert.Single(batch.FailedPolicyAttempts);
        }
        finally { IpcClient.PipeNameOverrideForTest = previousV2; batch.MarkSettled(); }
    }

    [Fact]
    public async Task PreparedRecoveryRecreatesLostSignalOnlyFromOriginalProcessAndFrozenStopFence()
    {
        var original = new OnlineHoeingBatch(new("prepared-signal", 9, 0, 0, 1, "preparing", "")
        {
            Protocol = "hoeing.start.v2", PriorityRecovery = true, StateContinuation = true,
            ParticipantUids = ["self"], Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>
                { ["self"] = [new("original", "group")] }
        }, "self", new()) { ExecutionEpoch = Epoch, StateContinuationStopVersion = 7, Prepared = true };
        original.EnsureRecoveryStopSignal();
        var snapshot = original.CaptureRecovery();
        original.RecoveryStopSignal!.Dispose(); // Prepared, no BGI holder yet: the old assistant has exited.
        var restored = OnlineHoeingBatch.Restore(snapshot);
        Assert.Null(restored.RecoveryStopSignal);
        Assert.Throws<IOException>(restored.EnsureRecoveryStopSignal);
        _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation ? (true, null, null, Fence(7)) : null;
        await _client.EnsureCoordinatedRecoveryStopAsync(restored, CancellationToken.None);
        Assert.NotNull(restored.RecoveryStopSignal);
        Assert.NotEqual(snapshot.RecoveryStopSignalName, restored.RecoveryStopSignal!.Name);
        using var bgiHolder = Mistletoe.Shared.CoordinatedStopSignal.Open(restored.RecoveryStopSignal.Name);
        Assert.NotNull(bgiHolder);
        var name = restored.RecoveryStopSignal.Name;
        restored.RecoveryStopSignal.Dispose();
        using var afterExit = Mistletoe.Shared.CoordinatedStopSignal.Open(name);
        Assert.NotNull(afterExit);
        var stopped = OnlineHoeingBatch.Restore(snapshot);
        _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation ? (true, null, null, Fence(8)) : null;
        await Assert.ThrowsAsync<BgiStateContinuationStoppedException>(() =>
            _client.EnsureCoordinatedRecoveryStopAsync(stopped, CancellationToken.None));
        Assert.Null(stopped.RecoveryStopSignal);
    }

    [Theory]
    [InlineData("newer-stop")]
    [InlineData("unknown-history")]
    [InlineData("legacy-no-time")]
    [InlineData("saved-stop")]
    public async Task LostBothStopHoldersDoNotInventMissingOrRevokedAuthority(string scenario)
    {
        // The PID still exists but its saved start time identifies an exited epoch.
        var retired = new BgiEpoch { ProcessId = Epoch.ProcessId, StartTicksUtc = Epoch.StartTicksUtc - 1 };
        var previous = new OnlineHoeingBatch(new("lost-stop-holders", 43, 0, 0, 1, "running", "")
        {
            Protocol = "hoeing.start.v2", PriorityRecovery = true, StateContinuation = true,
            ParticipantUids = ["self"], Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>
                { ["self"] = [new("原任务", "group")] }
        }, "self", new())
        {
            ExecutionEpoch = retired, StateContinuationStopVersion = 7, Prepared = true, TakenOver = true,
            TakeoverTicket = "original-ticket"
        };
        previous.EnsureRecoveryStopSignal();
        var saved = previous.CaptureRecovery();
        previous.RecoveryStopSignal!.Dispose();
        var batch = OnlineHoeingBatch.Restore(saved with
        {
            CompletionIntentTimestamp = scenario == "legacy-no-time" ? 0 : saved.CompletionIntentTimestamp,
            Stopped = scenario == "saved-stop"
        });
        try
        {
            Assert.Null(batch.RecoveryStopSignal);
            _pipe.BodyForTest = (op, _) => op == WorkflowStopAuthority.Operation ? (true, null, null, new
            {
                stopVersion = 0, monotonicFrequency = Stopwatch.Frequency, lastManualStopTimestamp = (long?)null,
                previousPurchaseStopTimestamp = scenario == "newer-stop" ? saved.CompletionIntentTimestamp + 1 : (long?)null,
                previousStopHistoryKnown = scenario != "unknown-history",
                bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc }
            }) : null;
            if (scenario is "newer-stop" or "saved-stop")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    _client.EnsureCoordinatedRecoveryStopAsync(batch, CancellationToken.None));
            else await Assert.ThrowsAsync<IOException>(() =>
                _client.EnsureCoordinatedRecoveryStopAsync(batch, CancellationToken.None));
            Assert.Null(batch.RecoveryStopSignal);
            Assert.Equal(retired.ProcessId, batch.ExecutionEpoch!.ProcessId);
            Assert.Equal(retired.StartTicksUtc, batch.ExecutionEpoch.StartTicksUtc);
            Assert.Equal(0, _pipe.CountOf("task.suspend"));
            Assert.Empty(Starts());
        }
        finally { batch.MarkSettled(); }
    }

    [Theory]
    [InlineData("late-link")]
    [InlineData("stop-signal")]
    [InlineData("stopped")]
    [InlineData("released")]
    [InlineData("different-process")]
    [InlineData("other-ticket")]
    [InlineData("other-owner")]
    public async Task RestoredBatchOnlyRepairsMissingLinkTicketForOriginalOwner(string scenario)
    {
        var original = new OnlineHoeingBatch(new("late-link", 43, 0, 0, 1, "running", "")
        {
            Protocol = "hoeing.start.v2", PriorityRecovery = true, StateContinuation = true,
            ParticipantUids = ["self"], Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>
                { ["self"] = [new("罐子", "group"), new("传奇", "group"), new("收尾", "group")] }
        }, "self", new())
        {
            ExecutionEpoch = scenario == "different-process"
                ? new BgiEpoch { ProcessId = Epoch.ProcessId, StartTicksUtc = Epoch.StartTicksUtc - 1 } : Epoch,
            StateContinuationStopVersion = 7, Prepared = true, TakenOver = true, TakeoverTicket = "original"
        };
        original.EnsureRecoveryStopSignal();
        var batch = OnlineHoeingBatch.Restore(original.CaptureRecovery());
        try
        {
            BgiExternalClient? link = null;
            var executor = new CommandExecutor(null!, "unused", () => link);
            executor.RestoreCoordinatedTakeover(batch); // The assistant recovers before the BGI handshake completes.
            Assert.Equal("original", executor.TakeoverTicketSnapshot);
            if (scenario == "other-owner") executor.SeedTakeoverStateForTest("successor", Epoch);
            link = _client;
            if (scenario == "other-ticket") link.TakeoverTicket = "successor";
            if (scenario == "stop-signal") original.RecoveryStopSignal!.Stop();
            if (scenario == "stopped") batch.Cancel();
            if (scenario == "released") batch.PolicyTicketReleased = true;

            var allowed = executor.EnsureCoordinatedStartTicket(batch, link, batch.ExecutionEpoch!);
            if (scenario != "late-link")
            {
                Assert.False(allowed);
                Assert.Equal(scenario == "other-ticket" ? "successor" : null, link.TakeoverTicket);
                Assert.Equal(scenario == "other-owner" ? "successor" : "original", executor.TakeoverTicketSnapshot);
                return;
            }
            Assert.True(allowed);
            _pipe.BodyForTest = (op, _) => op switch
            {
                WorkflowStopAuthority.Operation => (true, null, null, Fence(7)),
                "ext.task.start" => (true, null, null, new { status = "queued", taskHandle = Guid.NewGuid().ToString("N") }),
                _ => null
            };
            Assert.True((await Start("second", "传奇", batch.BatchId, ["self"], batch.StateContinuationStopVersion)).Success);
            var frame = Assert.Single(Starts());
            Assert.Equal("original", frame.GetProperty("takeoverTicket").GetString());
            Assert.Equal("second", frame.GetProperty("idempotencyKey").GetString());
            Assert.Equal(7, frame.GetProperty("expectedStopVersion").GetInt64());
        }
        finally { batch.MarkSettled(); original.MarkSettled(); }
    }

    [Fact]
    public async Task RestoredReleasedCompletionObservesLiveJob_ThenRetriesWithoutOldTicket()
    {
        var oldJob = Guid.NewGuid().ToString("N");
        var newJob = Guid.NewGuid().ToString("N");
        var starts = 0; var oldReads = 0;
        var original = new OnlineHoeingBatch(new("restored-completion", 9, 0, 0, 1, "completed", "")
        {
            Protocol = "hoeing.start.v2", PriorityRecovery = true, StateContinuation = true,
            ParticipantUids = ["self"], Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>
                { ["self"] = [new("original", "group")] }
        }, "self", new() { Policy = Models.TaskConflictPolicy.RunSpecified, SpecifiedTaskName = "after" })
        {
            StateContinuationEnabled = true, ExecutionEpoch = Epoch, StateContinuationStopVersion = 0,
            TakeoverTicket = "released-ticket", PolicyTicketReleased = true, PolicyStartAttempted = true,
            PolicySubmitPayload = new Dictionary<string, object?> { ["name"] = "after", ["oneDragon"] = false, ["revision"] = "revision" }
        };
        original.MarkLocalSuccess(Epoch);
        original.RecordPolicyExecution(new(oldJob, Epoch, true));
        var originalKey = original.PolicyRequestKey;
        var batch = OnlineHoeingBatch.Restore(original.CaptureRecovery());
        var executor = new CommandExecutor(null!, "unused", () => _client);
        executor.RestoreCoordinatedTakeover(batch);
        Assert.Null(_client.TakeoverTicket);
        _pipe.BodyForTest = (op, data) =>
        {
            if (op == WorkflowStopAuthority.Operation) return (true, null, null, Fence(0));
            if (op == "ext.task.start")
            {
                Assert.True(oldReads >= 3);
                if (data!.Value.TryGetProperty("takeoverTicket", out var ticket) && ticket.ValueKind != JsonValueKind.Null)
                    return (false, "takeover_conflict", "released ticket", null);
                starts++;
                return (true, null, null, new { status = "queued", taskHandle = newJob });
            }
            if (op == "ext.task.queueStatus")
            {
                var requestedKey = data!.Value.GetProperty("idempotencyKey").GetString();
                if (starts == 0 && requestedKey != originalKey)
                    return (true, null, null, new { idempotencyKey = requestedKey, status = "not_found",
                        bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc } });
                if (starts == 0) oldReads++;
                return (true, null, null, new { taskHandle = starts == 0 ? oldJob : newJob,
                    idempotencyKey = batch.PolicyRequestKey, status = starts == 0 ? oldReads < 3 ? "running" : "failed" : "completed",
                    executionExitConfirmed = starts > 0 || oldReads >= 3,
                    bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc } });
            }
            if (op == "ext.task.acknowledge") return (true, null, null, new { status = "acknowledged" });
            return null;
        };
        await ViewModels.MainViewModel.RunCompletionContinuationAsync(batch, new()
        {
            RequireAuthority = () => { }, RetainedResult = true, Prepare = _ => Task.FromResult(true),
            Start = ct => executor.StartRetainedCompletionActionAsync(batch, ct),
            Query = ct => _client.QueryTaskQueueStatusByKeyAsync(batch.PolicyRequestKey, ct),
            Reconcile = _ => Task.FromResult(true),
            Acknowledge = (result, ct) => _client.AcknowledgeTaskResultAsync(result.IdempotencyKey!, result.TaskHandle!, result.Epoch!, ct),
            Delay = ct => Task.Delay(1, ct)
        }, batch.Cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, starts);
        Assert.Equal(newJob, batch.PolicyExecution!.JobId);
        Assert.Single(batch.FailedPolicyAttempts);
        Assert.Null(executor.TakeoverTicketSnapshot);
    }

    [Fact]
    public async Task RecoveryCheckpointTravelsOnlyOnObservation_NotOnFrozenStartFingerprint()
    {
        _pipe.BodyForTest = (op, _) => op switch
        {
            WorkflowStopAuthority.Operation => (true, null, null, Fence(0)),
            "ext.task.status" => (true, null, null, new { running = false, slotOccupied = false }),
            _ => null
        };
        _client.CoordinatedRecoveryCheckpointJson = "{\"Revision\":1}";
        await _client.SendCommandAsync("ext.task.status");
        Assert.Contains(_pipe.Received, frame => frame.Operation == "ext.task.status"
            && frame.Data!.Value.TryGetProperty("assistantRecovery", out var value)
            && value.GetProperty("Revision").GetInt32() == 1);
        Assert.True((await Start("same-fingerprint")).Success);
        _client.CoordinatedRecoveryCheckpointJson = "{\"Revision\":2}";
        Assert.True((await Start("same-fingerprint")).Success);
        var starts = Starts();
        Assert.Equal(2, starts.Length);
        Assert.False(starts[0].TryGetProperty("assistantRecovery", out _));
        Assert.Equal(starts[0].GetRawText(), starts[1].GetRawText());
    }

    [Fact]
    public async Task RepeatedKeyKeepsOriginalStopFenceAndTicketInsteadOfAdoptingANewerStopState()
    {
        var stopVersion = 7L;
        var statusReads = 0;
        _pipe.BodyForTest = (operation, _) =>
        {
            if (operation != WorkflowStopAuthority.Operation) return null;
            Interlocked.Increment(ref statusReads);
            return (true, null, null, Fence(Volatile.Read(ref stopVersion)));
        };
        _client.TakeoverTicket = "original-ticket";
        Assert.True((await Start("same-start")).Success);
        Volatile.Write(ref stopVersion, 8);
        _client.TakeoverTicket = "later-ticket";
        Assert.True((await Start("same-start")).Success);

        var frames = Starts();
        Assert.Equal(2, frames.Length);
        Assert.Equal(1, statusReads);
        foreach (var frame in frames)
        {
            Assert.Equal(7, frame.GetProperty("expectedStopVersion").GetInt64());
            Assert.Equal("original-ticket", frame.GetProperty("takeoverTicket").GetString());
            Assert.Equal("same-start", frame.GetProperty("idempotencyKey").GetString());
            Assert.True(frame.GetProperty("retainUntilAcknowledged").GetBoolean());
        }
        Assert.Equal(frames[0].GetRawText(), frames[1].GetRawText());
    }

    [Fact]
    public async Task FailedFirstStopStateReadSendsNoStartAndCanRetryTheOriginalRequestLater()
    {
        var reads = 0;
        _pipe.BodyForTest = (operation, _) =>
        {
            if (operation != WorkflowStopAuthority.Operation) return null;
            return Interlocked.Increment(ref reads) == 1
                ? (false, "temporarily_unavailable", "status reply unavailable", null)
                : (true, null, null, Fence(9));
        };
        var error = await Assert.ThrowsAsync<BgiNotSentException>(() => Start("status-retry"));
        Assert.Equal(BgiNotSentException.ChannelNotReady, error.EvidenceCode);
        Assert.Empty(Starts());
        Assert.True((await Start("status-retry")).Success);
        var frame = Assert.Single(Starts());
        Assert.Equal("status-retry", frame.GetProperty("idempotencyKey").GetString());
        Assert.Equal(9, frame.GetProperty("expectedStopVersion").GetInt64());
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("batch")]
    [InlineData("participants")]
    public async Task SameKeyCannotSendChangedTaskOrCoordinatedIdentity(string changed)
    {
        _pipe.BodyForTest = (operation, _) => operation == WorkflowStopAuthority.Operation
            ? (true, null, null, Fence(7)) : null;
        Assert.True((await Start("frozen-content")).Success);

        var error = await Assert.ThrowsAsync<BgiNotSentException>(() => Start("frozen-content",
            config: changed == "task" ? "另外一个任务" : "收尾任务",
            batch: changed == "batch" ? "batch-B" : "batch-A",
            participants: changed == "participants" ? ["100000001", "100000003"] : null));
        Assert.Equal(BgiNotSentException.LocalRequestRejected, error.EvidenceCode);
        Assert.Single(Starts());
        Assert.Equal(1, _pipe.CountOf(WorkflowStopAuthority.Operation));
    }

    [Fact]
    public async Task ANewKeyAfterManualStopCannotReplaceTheBatchsOriginalStopFence()
    {
        var currentFence = 7L;
        _pipe.BodyForTest = (operation, _) => operation == WorkflowStopAuthority.Operation
            ? (true, null, null, Fence(Volatile.Read(ref currentFence))) : null;
        Assert.True((await Start("original-item", expectedStopVersion: 7)).Success);
        Volatile.Write(ref currentFence, 8);
        await Assert.ThrowsAsync<BgiStateContinuationStoppedException>(() => Start("next-item", expectedStopVersion: 7));
        Assert.Single(Starts());
        Assert.Equal(2, _pipe.CountOf(WorkflowStopAuthority.Operation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewBgiHandshakeCannotRetargetAnOriginalBatchRequest(bool sentBeforeReconnect)
    {
        var original = Epoch;
        _pipe.BodyForTest = (operation, _) => operation == WorkflowStopAuthority.Operation ? (true, null, null, Fence(7)) : null;
        if (sentBeforeReconnect) Assert.True((await Start("original-process", expectedStopVersion: 7, targetEpoch: original)).Success);
        var initialStarts = Starts().Length;
        var initialStatusReads = _pipe.CountOf(WorkflowStopAuthority.Operation);
        _client.Dispose();
        using var replacement = await ReplacementBgiPipe.StartAsync();
        BgiExternalClient.PipeNameOverrideForTest = replacement.PipeName;
        _client = new BgiExternalClient();
        try
        {
            Assert.Equal(BgiExternalLinkState.Ready, await _client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.NotEqual(original.ProcessId, Epoch.ProcessId);
            Assert.Equal(replacement.ProcessId, Epoch.ProcessId);
            Assert.Equal(replacement.StartTicksUtc, Epoch.StartTicksUtc);
            await Assert.ThrowsAsync<BgiNotSentException>(() => Start("original-process", expectedStopVersion: 7, targetEpoch: original));
            Assert.Equal(initialStarts, Starts().Length);
            Assert.Equal(initialStatusReads, _pipe.CountOf(WorkflowStopAuthority.Operation));
            Assert.Equal(0, replacement.CountOf("ext.task.start"));
            Assert.Equal(0, replacement.CountOf(WorkflowStopAuthority.Operation));
        }
        finally
        {
            _client.Dispose();
            BgiExternalClient.PipeNameOverrideForTest = _pipe.PipeName;
        }
    }

    [Fact]
    public async Task AStatusReplyFromADifferentProcessCannotSupplyTheOriginalRequestsStopFence()
    {
        var original = Epoch;
        _pipe.BodyForTest = (operation, _) => operation == WorkflowStopAuthority.Operation ? (true, null, null, new
        {
            stopVersion = 7L, lastManualStopTimestamp = Stopwatch.GetTimestamp(), monotonicFrequency = Stopwatch.Frequency,
            bgiEpoch = new { processId = original.ProcessId, startTicksUtc = original.StartTicksUtc + 1 }
        }) : null;
        await Assert.ThrowsAsync<BgiNotSentException>(() => Start("status-process-change", expectedStopVersion: 7, targetEpoch: original));
        Assert.Empty(Starts());
        Assert.Equal(1, _pipe.CountOf(WorkflowStopAuthority.Operation));
    }

    [Fact]
    public async Task QueueLookupAndAcknowledgementCarryTheExactOriginalKeyHandleAndProcess()
    {
        const string key = "post-hoeing/batch-A/shark";
        var job = Guid.NewGuid().ToString("N");
        _pipe.BodyForTest = (operation, data) => operation switch
        {
            "ext.task.queueStatus" => (true, null, null, new
            {
                status = "completed", taskHandle = job, idempotencyKey = key, executionExitConfirmed = true,
                bgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc },
                hoeingEvidence = new { started = 1, completed = 1, active = 0, @sealed = true, jobResult = "Ran" }
            }),
            "ext.task.acknowledge" => (true, null, null, new { status = "acknowledged" }),
            _ => null
        };

        var observed = await _client.QueryTaskQueueStatusByKeyAsync(key);
        Assert.NotNull(observed);
        Assert.Equal(job, observed.TaskHandle); Assert.Equal(key, observed.IdempotencyKey);
        Assert.Equal("completed", observed.Status); Assert.True(observed.ExecutionExitConfirmed);
        Assert.Equal(Epoch.ProcessId, observed.Epoch!.ProcessId);
        Assert.Equal(Epoch.StartTicksUtc, observed.Epoch.StartTicksUtc);
        Assert.Equal(1, observed.HoeingEvidence!.Completed);
        var query = Assert.Single(_pipe.Received.Where(r => r.Operation == "ext.task.queueStatus")).Data!.Value;
        Assert.Equal(key, query.GetProperty("idempotencyKey").GetString());
        Assert.False(query.TryGetProperty("taskHandle", out _));

        Assert.True(await _client.AcknowledgeTaskResultAsync(key, job, observed.Epoch));
        var acknowledgement = Assert.Single(_pipe.Received.Where(r => r.Operation == "ext.task.acknowledge")).Data!.Value;
        Assert.Equal(key, acknowledgement.GetProperty("submissionKey").GetString());
        Assert.Equal(job, acknowledgement.GetProperty("taskHandle").GetString());
        Assert.Equal("ack/" + key, acknowledgement.GetProperty("idempotencyKey").GetString());
        Assert.Equal(Epoch.ProcessId, acknowledgement.GetProperty("bgiEpoch").GetProperty("processId").GetInt32());
        Assert.Equal(Epoch.StartTicksUtc, acknowledgement.GetProperty("bgiEpoch").GetProperty("startTicksUtc").GetInt64());
        Assert.Empty(Starts());
    }

    // The SDK compares hello identity with the OS pipe-server identity. A replacement therefore
    // needs a real second process, rather than fabricated start ticks on this testhost's pipe.
    private sealed class ReplacementBgiPipe : IDisposable
    {
        private readonly Process _process;
        private readonly ConcurrentQueue<string> _operations = new();
        private readonly Task<string> _errors;
        private Task? _readOperations;
        internal string PipeName { get; }
        internal int ProcessId { get; }
        internal long StartTicksUtc { get; }

        private ReplacementBgiPipe(string pipeName, Process process)
        {
            PipeName = pipeName; _process = process;
            ProcessId = process.Id; StartTicksUtc = process.StartTime.ToUniversalTime().Ticks;
            _errors = process.StandardError.ReadToEndAsync();
        }

        internal int CountOf(string operation) => _operations.Count(value => value == operation);

        internal static async Task<ReplacementBgiPipe> StartAsync(bool dropStartReply = false)
        {
            var name = "Codex.StateContinuationReplacement." + Guid.NewGuid().ToString("N");
            var script = """
                $ErrorActionPreference = 'Stop'
                $server = [System.IO.Pipes.NamedPipeServerStream]::new('PIPE_NAME_TOKEN', [System.IO.Pipes.PipeDirection]::InOut, 1)
                try {
                    [Console]::WriteLine('READY')
                    [Console]::Out.Flush()
                    $server.WaitForConnection()
                    $process = [System.Diagnostics.Process]::GetCurrentProcess()
                    $epoch = @{ processId = $process.Id; startTicksUtc = $process.StartTime.ToUniversalTime().Ticks }
                    function Read-Exactly([byte[]] $buffer) {
                        $offset = 0
                        while ($offset -lt $buffer.Length) {
                            $count = $server.Read($buffer, $offset, $buffer.Length - $offset)
                            if ($count -eq 0) { throw 'Private client disconnected' }
                            $offset += $count
                        }
                    }
                    while ($server.IsConnected) {
                        $prefix = [byte[]]::new(4)
                        Read-Exactly $prefix
                        $length = [BitConverter]::ToInt32($prefix, 0)
                        if ($length -lt 1 -or $length -gt 1048576) { throw 'Invalid private frame length' }
                        if ($server.ReadByte() -ne 1) { throw 'Invalid private payload kind' }
                        $body = [byte[]]::new($length)
                        Read-Exactly $body
                        $request = [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json
                        $operation = [string] $request.operation
                        [Console]::WriteLine($operation)
                        [Console]::Out.Flush()
                        if ($operation -eq 'ext.hello') {
                            $data = @{
                                bgiVersion = 'replacement-fixture'; sessionId = 'replacement-private-session'
                                windowsSessionId = $process.SessionId; processId = $process.Id; bgiEpoch = $epoch
                                capabilities = @{ 'event.push' = $true; 'task.queue' = $true; 'task.stateContinuation.v1' = $true; 'execution.manualStopFence.v1' = $true }
                            }
                        } elseif ($operation -eq 'ext.execution.manualStopFence') {
                            $data = @{ stopVersion = 7; bgiEpoch = $epoch; lastManualStopTimestamp = [Diagnostics.Stopwatch]::GetTimestamp(); monotonicFrequency = [Diagnostics.Stopwatch]::Frequency }
                        } elseif ($operation -eq 'ext.task.status') {
                            $data = @{ running = $false; slotOccupied = $false; executionIdentityAvailable = $false; bgiEpoch = $epoch }
                        } elseif ($operation -eq 'ext.task.start') {
                            $data = @{ status = 'queued'; taskHandle = [Guid]::NewGuid().ToString('N'); queuePosition = 0 }
                            if ('DROP_START_REPLY' -eq 'yes') { continue }
                        } else { $data = @{} }
                        $response = @{ version = 2; requestId = $request.requestId; operation = 'response'; success = $true; data = $data }
                        $json = $response | ConvertTo-Json -Depth 12 -Compress
                        $bytes = [Text.Encoding]::UTF8.GetBytes($json)
                        $header = [BitConverter]::GetBytes([int] $bytes.Length)
                        $server.Write($header, 0, $header.Length)
                        $server.WriteByte(1)
                        $server.Write($bytes, 0, $bytes.Length)
                        $server.Flush()
                    }
                } finally { $server.Dispose() }
                """.Replace("PIPE_NAME_TOKEN", name, StringComparison.Ordinal)
                    .Replace("DROP_START_REPLY", dropStartReply ? "yes" : "no", StringComparison.Ordinal);
            var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("-NoLogo"); start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-EncodedCommand");
            start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            var helper = new ReplacementBgiPipe(name, Process.Start(start)
                ?? throw new InvalidOperationException("Cannot start the owned private pipe fixture"));
            try
            {
                var ready = await helper._process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("READY", ready);
                helper._readOperations = Task.Run(async () =>
                {
                    while (await helper._process.StandardOutput.ReadLineAsync() is { } operation)
                        helper._operations.Enqueue(operation);
                });
                return helper;
            }
            catch { helper.Dispose(); throw; }
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    Assert.Equal(ProcessId, _process.Id);
                    Assert.Equal(StartTicksUtc, _process.StartTime.ToUniversalTime().Ticks);
                    try { _process.Kill(); }
                    catch (InvalidOperationException) when (_process.HasExited) { }
                    catch (System.ComponentModel.Win32Exception) when (_process.HasExited) { }
                }
                Assert.True(_process.WaitForExit(5000), "Owned replacement pipe process must exit");
                _readOperations?.GetAwaiter().GetResult();
                _ = _errors.GetAwaiter().GetResult();
            }
            finally { _process.Dispose(); }
        }
    }
}
