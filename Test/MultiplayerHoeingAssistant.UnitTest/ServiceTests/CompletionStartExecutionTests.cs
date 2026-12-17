using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

// These cases decide whether a saved starting point may execute or must be rejected. In
// particular, an invalid stable ID must never turn into index zero or the saved cursor.
[Collection("TaskCenterPipeTransport")]
public sealed class CompletionStartExecutionTests
{
    private static readonly BgiEpoch Epoch = new() { ProcessId = 41, StartTicksUtc = 410 };
    private static TaskConflictPolicySettings Policy(string type = "group", string mode = "node") => new()
    {
        Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = type, SpecifiedTaskName = "后续任务",
        SpecifiedStartMode = mode, SpecifiedStartTaskId = mode == "node" ? "stable-b" : "",
        SpecifiedStartTaskName = "第二任务", SpecifiedConfigRevision = "r1", SpecifiedWorkflowId = type == "workflow" ? "flow-test" : "",
    };
    private static JsonElement Description(string revision = "r1") => JsonSerializer.SerializeToElement(new
    {
        configRevision = revision,
        tasks = new[]
        {
            new { taskId = "disabled-a", name = "未启用", enabled = false, legacyIndex = 1 },
            new { taskId = "stable-b", name = "重名", enabled = true, legacyIndex = 4 },
            new { taskId = "stable-c", name = "重名", enabled = true, legacyIndex = 7 },
        },
    });

    [Theory]
    [InlineData("group", "beginning", 4, null)]
    [InlineData("group", "node", 4, null)]
    [InlineData("onedragon", "beginning", 0, "stable-b")]
    [InlineData("onedragon", "node", 0, "stable-b")]
    public void ExplicitStartsUseFirstEnabledOrStableIdentity(string type, string mode, int index, string? taskId)
    {
        var start = CommandExecutor.ResolveCompletionStart(Policy(type, mode), Description());
        Assert.Equal(index, start.Index);
        Assert.Equal(taskId, start.TaskId);
        Assert.Equal("r1", start.Revision);
    }

    [Theory]
    [InlineData("missing", "r1", "specified_task_missing")]
    [InlineData("disabled-a", "r1", "specified_task_missing")]
    [InlineData("stable-b", "old", "configuration_revision_mismatch")]
    public void MissingDisabledOrStaleNodeIsRejected(string id, string revision, string error)
    {
        var policy = Policy(); policy.SpecifiedStartTaskId = id; policy.SpecifiedConfigRevision = revision;
        var failure = Assert.Throws<CommandExecutor.CompletionStartException>(() => CommandExecutor.ResolveCompletionStart(policy, Description()));
        Assert.Equal(error, failure.Code);
    }

    [Fact]
    public void HoeingBeginningUsesCurrentGroupRevisionAndFirstEnabledIndex()
    {
        var start = CommandExecutor.ResolveCompletionStart(Policy(mode: "beginning"), Description("r2"),
            resolveCurrentStart: true);
        Assert.Equal(4, start.Index);
        Assert.Equal("r2", start.Revision);
    }

    [Theory]
    [InlineData("node", "r1", "specified_task_missing")]
    [InlineData("node", "", "configuration_revision_mismatch")]
    [InlineData("beginning", "", "configuration_revision_mismatch")]
    public void HoeingRejectsChangedNodeNameOrMissingSavedRevision(string mode, string savedRevision, string error)
    {
        var policy = Policy(mode: mode);
        policy.SpecifiedConfigRevision = savedRevision;
        var failure = Assert.Throws<CommandExecutor.CompletionStartException>(() =>
            CommandExecutor.ResolveCompletionStart(policy, Description("r2"), resolveCurrentStart: true));
        Assert.Equal(error, failure.Code);
    }

    [Fact]
    public void DuplicateTaskNamesDoNotChangeSelectedStableId()
    {
        var policy = Policy("onedragon"); policy.SpecifiedStartTaskId = "stable-c";
        Assert.Equal("stable-c", CommandExecutor.ResolveCompletionStart(policy, Description()).TaskId);
    }

    [Fact]
    public void RecoveryMaterializedLongKeepsFrozenGroupIndex()
    {
        var start = CommandExecutor.ResolveCompletionStart(Policy(), Description());
        var json = JsonSerializer.Serialize(CommandExecutor.FreezeCompletionStart(start));
        var recovered = CoordinatedRecoveryStore.Materialize(JsonSerializer.Deserialize<Dictionary<string, object?>>(json))!;
        Assert.IsType<long>(recovered["startFromIndex"]);
        Assert.Equal(start, CommandExecutor.ReadFrozenCompletionStart(recovered));
        recovered["startFromIndex"] = (long)int.MaxValue + 1;
        Assert.Throws<CommandExecutor.CompletionStartException>(() => CommandExecutor.ReadFrozenCompletionStart(recovered));
    }

    [Fact]
    public void LegacyDefaultRetainsLegacyCursorSemantics()
    {
        var policy = Policy(mode: "default"); policy.SpecifiedConfigRevision = "";
        var start = CommandExecutor.ResolveCompletionStart(policy, Description());
        Assert.Equal(0, start.Index); Assert.Null(start.TaskId);
    }

    [Fact]
    public void BatchSnapshotAndRecoveryKeepEveryStartField()
    {
        var policy = Policy("workflow");
        var batch = Batch(policy);
        policy.SpecifiedStartTaskId = "changed-after-snapshot";
        var saved = batch.CaptureRecovery();
        var restored = OnlineHoeingBatch.Restore(saved);
        Assert.Equal("stable-b", restored.Policy!.SpecifiedStartTaskId);
        Assert.Equal("第二任务", restored.Policy.SpecifiedStartTaskName);
        Assert.Equal("r1", restored.Policy.SpecifiedConfigRevision);
        Assert.Equal("flow-test", restored.Policy.SpecifiedWorkflowId);
        Assert.Equal("node", restored.Policy.SpecifiedStartMode);
        Assert.Equal(batch.CompletionIntentTimestamp, restored.CompletionIntentTimestamp);
    }

    private static OnlineHoeingBatch Batch(TaskConflictPolicySettings? policy = null, BgiEpoch? epoch = null)
    {
        var batch = new OnlineHoeingBatch(new("completion-start", 8, 0, 0, 1, "completed", "")
        {
            Protocol = "hoeing.start.v2", ParticipantUids = ["self"],
            Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>> { ["self"] = [new("锄地", "group")] },
        }, "self", policy ?? Policy("workflow")) { ExecutionEpoch = epoch ?? Epoch, StateContinuationEnabled = true };
        batch.MarkLocalSuccess(epoch ?? Epoch);
        return batch;
    }

    private static TaskConflictPolicySettings SavedHoeingPolicy(string type, string mode)
    {
        var policy = Policy(type, mode);
        policy.SpecifiedStartTaskName = mode == "node" ? "重名" : "";
        if (mode == "node") policy.SpecifiedStartTaskId = "stable-c";
        return policy;
    }

    private static void AssertHoeingStart(JsonElement request, string type, string mode)
    {
        Assert.Equal("后续任务", request.GetProperty(type == "group" ? "groupName" : "configName").GetString());
        Assert.Equal("r2", request.GetProperty("expectedConfigRevision").GetString());
        if (type == "group") Assert.Equal(mode == "node" ? 7 : 4, request.GetProperty("startFromIndex").GetInt32());
        else Assert.Equal(mode == "node" ? "stable-c" : "stable-b", request.GetProperty("startFromTaskId").GetString());
    }

    [Theory]
    [InlineData("group", "beginning")]
    [InlineData("group", "node")]
    [InlineData("onedragon", "beginning")]
    [InlineData("onedragon", "node")]
    public async Task LegacyHoeingAdmissionUsesLiveStartAndPreservesQueueRefusal(string type, string mode)
    {
        await using var pipe = new BgiInstancePipeDouble { ExplicitGroupStartForTest = true, AcceptTaskStart = false };
        var previousPipe = BgiExternalClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
        pipe.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var client = new BgiExternalClient();
            Assert.Equal(BgiExternalLinkState.Ready, await client.StartAsync().WaitAsync(stop.Token));
            var epoch = client.ServerEpoch!;
            pipe.BodyForTest = (op, _) => op == "ext.config.describe" ? (true, null, null, new
            {
                bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                configRevision = "r2", tasks = Description("r2").GetProperty("tasks")
            }) : null;
            var executor = new CommandExecutor(null!, "unused", () => client);
            var result = await executor.StartSpecifiedTaskViaAdmissionAsync(SavedHoeingPolicy(type, mode), async (request, ct) =>
            {
                var reply = await request.ExecuteAsync(ct);
                return new ExternalStartAdmissionOutcome(ExternalStartAdmissionStatus.Rejected, reply.Reason!, "队列已满");
            }, stop.Token);
            Assert.Equal("queue_full", result.ErrorCode);
            AssertHoeingStart(Assert.Single(pipe.Received, entry => entry.Operation == "ext.task.start").Data!.Value, type, mode);
        }
        finally { BgiExternalClient.PipeNameOverrideForTest = previousPipe; }
    }

    [Theory]
    [InlineData("onedragon", "beginning", 0L, true)]
    [InlineData("onedragon", "beginning", 1L, false)]
    [InlineData("group", "beginning", 0L, true)]
    [InlineData("group", "node", 0L, true)]
    [InlineData("onedragon", "node", 0L, true)]
    [InlineData("group", "node", 1L, false)]
    public async Task StaleHoeingBindingSubmitsCurrentStartOnlyWithOriginalStopFence(string type, string mode, long stopVersion, bool starts)
    {
        await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true, ExplicitGroupStartForTest = true };
        var previousPipe = BgiExternalClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
        pipe.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var client = new BgiExternalClient();
            Assert.Equal(BgiExternalLinkState.Ready, await client.StartAsync().WaitAsync(stop.Token));
            var epoch = client.ServerEpoch!;
            // The retained queue requires a real job ID. The pipe double's generic fixture-handle-N
            // deliberately isn't a GUID and must not be accepted as a production receipt.
            var jobId = Guid.NewGuid().ToString("N");
            pipe.BodyForTest = (operation, _) => operation switch
            {
                "ext.config.describe" => (true, null, null, new
                {
                    bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                    configRevision = "r2", tasks = Description("r2").GetProperty("tasks"),
                }),
                "ext.task.start" => (true, null, null, new { status = "queued", taskHandle = jobId, queuePosition = 0 }),
                _ => null
            };
            var batch = Batch(SavedHoeingPolicy(type, mode), epoch);
            batch.PolicyTicketReleased = true;
            batch.StateContinuationStopVersion = stopVersion;
            var executor = new CommandExecutor(null!, "unused", () => client);

            if (!starts)
            {
                await Assert.ThrowsAsync<BgiStateContinuationStoppedException>(() =>
                    executor.StartRetainedCompletionActionAsync(batch, stop.Token));
                Assert.Equal(0, pipe.CountOf("ext.task.start"));
                return;
            }

            var result = await executor.StartRetainedCompletionActionAsync(batch, stop.Token);
            Assert.Equal("success", result.Status);
            Assert.Equal(jobId, result.JobId);
            var request = Assert.Single(pipe.Received, entry => entry.Operation == "ext.task.start").Data!.Value;
            AssertHoeingStart(request, type, mode);
            Assert.Equal(batch.PolicyRequestKey, request.GetProperty("idempotencyKey").GetString());
            Assert.Equal(stopVersion, request.GetProperty("expectedStopVersion").GetInt64());
            Assert.Equal("r1", batch.Policy!.SpecifiedConfigRevision);
        }
        finally { BgiExternalClient.PipeNameOverrideForTest = previousPipe; }
    }

    // The real SDK and CommandExecutor classify the configuration-plane reply before any start.
    // Only proven absence releases the continuation; ordinary configuration/IO faults retain it.
    [Theory]
    [InlineData("configuration_failed", "configuration_not_found", true)]
    [InlineData("configuration_not_found", "missing configuration", true)]
    [InlineData("configuration_failed", "invalid_project_list", false)]
    [InlineData("configuration_failed", "The process cannot access the file because it is being used by another process.", false)]
    [InlineData("io_error", "configuration_not_found", false)]
    public async Task ConfigurationDescribeFailureReleasesOnlyProvenMissingCompletion(
        string errorCode, string errorMessage, bool missing)
    {
        await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true };
        pipe.BodyForTest = (operation, _) => operation == "ext.config.describe"
            ? (false, errorCode, errorMessage, null) : null;
        var previousPipe = BgiExternalClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
        pipe.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var client = new BgiExternalClient();
            Assert.Equal(BgiExternalLinkState.Ready, await client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(client.HasCapability(BgiExternalClient.StateContinuationCapability));
            var batch = Batch(Policy(mode: "default"), client.ServerEpoch!);
            batch.PolicyTicketReleased = true; // Production Prepare releases the original ticket before Start.
            var executor = new CommandExecutor(null!, "unused", () => client);
            CommandResult? result = null;
            var starts = 0;
            var continuation = MainViewModel.RunCompletionContinuationAsync(batch, new()
            {
                RequireAuthority = () => { }, Prepare = _ => Task.FromResult(true),
                Reconcile = _ => Task.FromResult(true),
                Start = async ct =>
                {
                    starts++;
                    return result = await executor.StartRetainedCompletionActionAsync(batch, ct);
                },
                Query = _ => throw new InvalidOperationException("A rejected description cannot have an accepted job."),
                Acknowledge = (_, _) => throw new InvalidOperationException("No submitted result can be acknowledged."),
                Delay = _ =>
                {
                    if (!missing) stop.Cancel(); // Observe one retryable failure without spinning or a wall-clock wait.
                    return Task.CompletedTask;
                },
            }, stop.Token);
            if (missing)
                await continuation.WaitAsync(TimeSpan.FromSeconds(5));
            else
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => continuation.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.NotNull(result);
            Assert.Equal(missing ? "specified_task_missing" : "state_unavailable", result.ErrorCode);
            Assert.Equal(missing, batch.PolicyRejectedBeforeStart);
            Assert.Equal(missing, batch.LocalExecutionReleased);
            if (missing) Assert.Contains("配置不存在", batch.CompletionActionWarning);
            else Assert.Equal(errorMessage, result.Message);
            Assert.Equal(1, starts);
            Assert.Equal(1, pipe.CountOf("ext.config.describe"));
            Assert.Equal(0, pipe.CountOf("ext.task.start"));
            Assert.False(batch.PolicyStartAttempted);
            Assert.Null(batch.PolicySubmitPayload);
            Assert.Null(batch.PolicyExecution);
        }
        finally
        {
            stop.Cancel();
            BgiExternalClient.PipeNameOverrideForTest = previousPipe;
        }
    }

    [Fact]
    public async Task WorkflowRegistrationWaitsForEntireRunAndNeverUsesGuidJobIdentity()
    {
        var batch = Batch(); var reads = 0; var starts = 0;
        const string runId = "run-stable123456";
        await MainViewModel.RunCompletionContinuationAsync(batch, new()
        {
            WorkflowRun = true, RegisteredJob = false, RequireAuthority = () => { },
            Prepare = _ => Task.FromResult(true), Reconcile = _ => Task.FromResult(true),
            Start = _ =>
            {
                starts++;
                return Task.FromResult(new CommandResult { Status = "success", JobId = runId,
                    TargetProcessId = Epoch.ProcessId, TargetStartTicksUtc = Epoch.StartTicksUtc.ToString() });
            },
            Query = _ =>
            {
                reads++;
                Assert.False(batch.LocalExecutionReleased);
                Assert.Equal(runId, batch.PolicyExecution!.WorkflowRunId);
                return Task.FromResult<BgiTaskQueueStatus?>(new()
                {
                    TaskHandle = runId, Epoch = Epoch, IdempotencyKey = batch.PolicyRequestKey,
                    Status = reads == 3 ? "completed" : "running", ExecutionExitConfirmed = reads == 3,
                });
            },
            Acknowledge = (_, _) => Task.FromResult(true), ExpectedRequestKey = () => batch.PolicyRequestKey,
            Delay = _ => Task.CompletedTask,
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, starts); Assert.Equal(3, reads); Assert.True(batch.LocalExecutionReleased);
    }

    [Fact]
    public void StructuralWorkflowBeginningDoesNotStartAtFirstStoredLaneMember()
    {
        var document = new WorkflowDocument
        {
            WorkflowId = "flow-test", Name = "双车道", Nodes =
            [
                new() { NodeId = "side", Kind = "resource.oneDragonConfig", Path = new() { Next = "$end" },
                    ExtensionData = new() { ["scheduleLane"] = JsonSerializer.SerializeToElement(1) } },
                new() { NodeId = "head", Kind = "resource.oneDragonConfig", Path = new() { Next = "$end" } },
            ],
            ExtensionData = new() { ["scheduleLanes"] = JsonSerializer.SerializeToElement(new[] { "主", "侧" }) },
        };
        var cursor = TaskCenterHost.ResolveCompletionWorkflowCursor(Policy("workflow", "beginning"), new(document, "r1"));
        Assert.Equal("head", cursor.NodeId);
    }

    [Theory]
    [InlineData("missing", "r1", "specified_task_missing")]
    [InlineData("missing", "old", "specified_task_missing")]
    [InlineData("stable-b", "", "configuration_revision_mismatch")]
    public void WorkflowInvalidSelectionNeverFallsBackToHead(string nodeId, string revision, string error)
    {
        var policy = Policy("workflow"); policy.SpecifiedStartTaskId = nodeId; policy.SpecifiedConfigRevision = revision;
        var document = new WorkflowDocument { WorkflowId = "flow-test", Nodes = [new() { NodeId = "stable-b", Kind = "resource.oneDragonConfig" }] };
        Assert.Equal(error, Assert.Throws<CommandExecutor.CompletionStartException>(() =>
            TaskCenterHost.ResolveCompletionWorkflowCursor(policy, new(document, "r1"))).Code);
    }

    [Fact]
    public void WorkflowChangedRevisionDoesNotPermitAReplacedOrDisabledNode()
    {
        var policy = Policy("workflow");
        var document = new WorkflowDocument { WorkflowId = "flow-test", Nodes =
        [
            new() { NodeId = "other", Kind = "resource.oneDragonConfig" },
            new() { NodeId = "stable-b", Kind = "resource.oneDragonConfig",
                ExtensionData = new() { ["planDisabled"] = JsonSerializer.SerializeToElement(true) } }
        ] };
        Assert.Equal("specified_task_missing", Assert.Throws<CommandExecutor.CompletionStartException>(() =>
            TaskCenterHost.ResolveCompletionWorkflowCursor(policy, new(document, "r2"))).Code);
        document.WorkflowId = "replacement";
        Assert.Equal("invalid_request", Assert.Throws<CommandExecutor.CompletionStartException>(() =>
            TaskCenterHost.ResolveCompletionWorkflowCursor(policy, new(document, "r2"))).Code);
    }

    [Theory]
    [InlineData(WorkflowRunState.Planned, false, "queued")]
    [InlineData(WorkflowRunState.Running, false, "running")]
    [InlineData(WorkflowRunState.Unknown, false, "result_unknown")]
    [InlineData(WorkflowRunState.Interrupted, false, "interrupted")]
    [InlineData(WorkflowRunState.Completing, false, "completing")]
    [InlineData(WorkflowRunState.Succeeded, true, "completed")]
    [InlineData(WorkflowRunState.Failed, true, "failed")]
    [InlineData(WorkflowRunState.Cancelled, true, "queueCancelled")]
    public void WorkflowTerminalRequiresWholeRunExit(WorkflowRunState state, bool exited, string status)
    {
        var result = TaskCenterHost.CompletionWorkflowStatus(new() { RunId = "run-whole", State = state }, "request");
        Assert.Equal(exited, result.ExecutionExitConfirmed);
        Assert.Equal(status, result.Status);
    }
}
