using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

// Private pipe + real admission ledger: the switch callback can release its lock
// after receipt, while a retained result still owns normal external-start responsibility.
[Collection("TaskCenterPipeTransport")]
public sealed class RoomOrchestrationLaunchTransportTests : IAsyncLifetime
{
    private readonly BgiInstancePipeDouble _pipe = new() { StateContinuationForTest = true, ExplicitGroupStartForTest = true };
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
    [InlineData("not-ready")]
    [InlineData("reconnected")]
    [InlineData("ready")]
    public async Task PurchaseDirectOnlineMarksItsWriteOnlyAfterPreparationOnTheOriginalConnection(string scenario)
    {
        var originalConnection = true;
        var marked = 0;
        Task Prepare() => SignalRClient.PrepareDirectOnlineWriteAsync(
            () => { if (!originalConnection) throw new ControlChannelUnavailableException("原连接已重连"); },
            _ =>
            {
                Assert.Equal(0, marked);
                if (scenario == "reconnected") originalConnection = false;
                return Task.FromResult(scenario != "not-ready");
            }, () => marked++, CancellationToken.None, CancellationToken.None);
        if (scenario == "ready") await Prepare();
        else await Assert.ThrowsAsync<BgiNotSentException>(Prepare);
        Assert.Equal(scenario == "ready" ? 1 : 0, marked);
    }

    [Theory]
    [InlineData("group", true, "beginning", "normal", null)]
    [InlineData("onedragon", true, "beginning", "normal", null)]
    [InlineData("group", true, "node", "moved", null)]
    [InlineData("onedragon", true, "node", "moved", null)]
    [InlineData("group", false, "beginning", "normal", null)]
    [InlineData("onedragon", false, "beginning", "normal", null)]
    [InlineData("group", false, "node", "moved", null)]
    [InlineData("onedragon", false, "node", "moved", null)]
    [InlineData("group", false, "node", "disabled", "specified_task_missing")]
    [InlineData("onedragon", false, "node", "removed", "specified_task_missing")]
    [InlineData("onedragon", false, "node", "replaced", "specified_task_missing")]
    [InlineData("group", false, "node", "duplicateProject", "specified_task_missing")]
    [InlineData("group", true, "beginning", "disabled", "specified_task_missing")]
    [InlineData("group", true, "node", "disabled", "specified_task_missing")]
    [InlineData("onedragon", true, "node", "removed", "specified_task_missing")]
    [InlineData("onedragon", true, "node", "replaced", "specified_task_missing")]
    [InlineData("onedragon", true, "node", "legacyNoName", "specified_task_missing")]
    [InlineData("group", true, "node", "duplicateId", "specified_task_missing")]
    [InlineData("group", true, "node", "duplicateIndex", "specified_task_missing")]
    [InlineData("group", true, "node", "duplicateProject", "specified_task_missing")]
    public async Task ChangedRevisionResolvesOnlyConfirmedRoomSuccessors(string type, bool purchase, string mode, string scenario, string? error)
    {
        var launch = Launch(type: type);
        if (purchase) launch = launch with { IntentId = "room-orch-purchase-" + Guid.NewGuid().ToString("N") };
        var targetId = type == "group" ? "project:ABC:1" : scenario == "legacyNoName" ? "legacy:3" : "stable-node";
        launch.Policy.SpecifiedStartMode = mode;
        if (mode == "node")
        {
            launch.Policy.SpecifiedStartTaskId = targetId;
            if (scenario != "legacyNoName") launch.Policy.SpecifiedStartTaskName = "领取邮件";
        }
        // 指定节点之前有同名且启用的任务，不能按名称或首项代替原节点。
        var tasks = new[]
        {
            new { taskId = scenario switch { "duplicateId" => targetId, "duplicateProject" => "project:ABC:2", _ => "other" },
                name = "领取邮件", enabled = mode == "node", legacyIndex = scenario == "duplicateIndex" ? 3 : 1 },
            new { taskId = scenario == "removed" ? "replacement" : targetId,
                name = scenario == "replaced" ? "其他任务" : "领取邮件", enabled = scenario != "disabled", legacyIndex = 3 }
        };
        var job = Guid.NewGuid().ToString("N");
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.config.describe" => (true, null, null, new { bgiEpoch = WireEpoch, configRevision = "r2", tasks }),
            "ext.task.start" => (true, null, null, new { status = "queued", taskHandle = job }),
            _ => null
        };
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false });
        host.FlowRuntime.IsRoomIdentityCurrent = identity => identity == launch.RoomIdentity;
        try
        {
            var executor = new CommandExecutor(null!, "unused", () => _client, roomOrchestrationAdmission: host.AdmitExternalStartAsync);
            var result = await executor.StartRoomOrchestrationTaskAsync(launch, _ => Task.CompletedTask, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("r1", launch.Policy.SpecifiedConfigRevision);
            if (error != null)
            {
                Assert.Equal(error, result.ErrorCode);
                Assert.Equal(0, _pipe.CountOf("ext.task.start"));
                return;
            }
            Assert.Equal(job, result.JobId);
            var sent = Assert.Single(_pipe.Received.Where(r => r.Operation == "ext.task.start")).Data!.Value;
            Assert.Equal("r2", sent.GetProperty("expectedConfigRevision").GetString());
            Assert.Equal(CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId), sent.GetProperty("idempotencyKey").GetString());
            if (type == "group") Assert.Equal(3, sent.GetProperty("startFromIndex").GetInt32());
            else Assert.Equal(targetId, sent.GetProperty("startFromTaskId").GetString());
        }
        finally { await host.ShutdownAsync(); }
    }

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

    [Theory]
    [InlineData("queue_full", false)]
    [InlineData("queue_full", true)]
    [InlineData("service_unavailable", true)]
    [InlineData("takeover_conflict", true)]
    public async Task ClosedPurchaseRefusalAllowsTheSameOriginalKeyToRetry(string refusal, bool changed)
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
        _pipe.BodyForTest = (op, data) => op switch
        {
            "ext.config.describe" => (true, null, null, new { bgiEpoch = WireEpoch, configRevision = changed && starts > 0 ? "r2" : "r1",
                tasks = new[] { new { taskId = changed && starts > 0 ? "node-2" : "node-1", enabled = true } } }),
            "ext.task.start" when ++starts == 1 => (false, refusal, "暂不可用", refusal == "queue_full" ? null : new
            {
                executionDisposition = "server_rejected_before_acceptance", accepted = false,
                operation = op, bgiEpoch = WireEpoch, request = data
            }),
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
            Assert.Equal(refusal == "queue_full", RoomOrchestrationLaunch.CanRetryRejectedQueueFull(first));
            Assert.False(RoomOrchestrationLaunch.CanRetryRejectedQueueFull(new() { ErrorCode = first.ErrorCode,
                ResponsibilityState = ResponsibilityState.Pending }));
            Assert.True(TaskCenterHost.CanRetryPurchaseQueueRefusal(first), first.Message);
            Assert.Equal(first.ErrorCode, host.BoundPurchaseQueueRefusal(launch.IntentId, Epoch));
            Assert.Null(host.BoundPurchaseQueueRefusal(launch.IntentId, new BgiEpoch
                { ProcessId = Epoch.ProcessId, StartTicksUtc = Epoch.StartTicksUtc - 1 }));
            Assert.Null(host.BoundPurchaseQueueRefusal(launch.IntentId + "-other", Epoch));
            marked = false; // The caller can now clear the write marker only on the closed refusal receipt.
            Assert.Equal(accepted, (await Submit().WaitAsync(TimeSpan.FromSeconds(5))).JobId);
            Assert.Null(host.BoundPurchaseQueueRefusal(launch.IntentId, Epoch));
            var attempts = _pipe.Received.Where(x => x.Operation == "ext.task.start").ToArray();
            Assert.Equal(2, attempts.Length);
            Assert.Equal(changed ? "r2" : "r1", attempts[1].Data!.Value.GetProperty("expectedConfigRevision").GetString());
            Assert.Equal(changed ? "node-2" : "node-1", attempts[1].Data!.Value.GetProperty("startFromTaskId").GetString());
            Assert.All(attempts, packet => Assert.Equal(CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId),
                packet.Data!.Value.GetProperty("idempotencyKey").GetString()));
            Assert.True(marked);
        }
        finally { await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData("takeover_conflict", false)]
    [InlineData("service_unavailable", false)]
    [InlineData("manual_stop_fence", true)]
    public void UnconfirmedRefusalOrManualStopCannotReopenTheSwitch(string code, bool verified)
    {
        var result = new CommandResult
        {
            Status = "failed", ErrorCode = code, ResponsibilityState = ResponsibilityState.Settled,
            EvidenceSource = verified ? "ext:room-orchestration:before_acceptance" : "ext:unknown"
        };
        Assert.False(TaskCenterHost.CanRetryPurchaseQueueRefusal(result));
        result.EvidenceSource = "ext:room-orchestration:before_acceptance";
        result.ResponsibilityState = ResponsibilityState.Pending;
        Assert.False(TaskCenterHost.CanRetryPurchaseQueueRefusal(result));
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("newBatch")]
    [InlineData("reset")]
    [InlineData("laterUnknown")]
    public async Task InterruptedQueueFullRecoveryRequiresTheClosedOriginalSend(string scenario)
    {
        var launch = Launch() with
        {
            IntentId = "room-orch-purchase-" + Guid.NewGuid().ToString("N"),
            BeforeWriting = () => { },
        };
        var key = CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId);
        var sent = 0;
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.config.describe" => (true, null, null, new { bgiEpoch = WireEpoch, configRevision = "r1",
                tasks = new[] { new { taskId = "node-1", enabled = true } } }),
            "ext.task.start" when ++sent == 1 => (false, "queue_full", "队列暂满", null),
            "ext.task.start" => (true, null, null, new { status = "queued" }), // No handle: not proof of acceptance or refusal.
            "ext.task.queueStatus" => (true, null, null, new { bgiEpoch = WireEpoch, idempotencyKey = key, status = "not_found" }),
            _ => null,
        };
        var host = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"),
            Path.Combine(_directory, "catalog.json"), () => _client, null, null, () => (true, null),
            admissionWired: true, admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false });
        host.FlowRuntime.IsRoomIdentityCurrent = identity => identity == launch.RoomIdentity;
        try
        {
            var executor = new CommandExecutor(null!, "unused", () => _client, roomOrchestrationAdmission: host.AdmitExternalStartAsync);
            Task<CommandResult> Submit() => executor.StartRoomOrchestrationTaskAsync(launch, _ => Task.CompletedTask, CancellationToken.None);
            Assert.True(RoomOrchestrationLaunch.CanRetryRejectedQueueFull(await Submit().WaitAsync(TimeSpan.FromSeconds(5))));
            if (scenario == "laterUnknown") Assert.Equal("result_unknown", (await Submit().WaitAsync(TimeSpan.FromSeconds(5))).ErrorCode);
            using var file = new CommittedPurchaseFile(launch, directOnline: false);
            if (scenario is "newBatch" or "reset")
            {
                // Read before the original store is available, just as a contended startup read can do.
                var waiting = file.Reopen(_client);
                Assert.Equal(true, file.Property(waiting, "SubmitAttempted"));
                if (scenario == "newBatch")
                {
                    VmType.GetField("_taskCenterHost", Instance)!.SetValue(waiting, host);
                    Assert.True(await ((Task<bool>)Call(waiting, "ResolveQueuedRoomOrchestrationBeforeBatchAsync", CancellationToken.None)!)
                        .WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.Equal("cancelled", file.Property(waiting, "PostState"));
                }
                else Call(waiting, "CancelRoomOrchestrationPending", "本机用户重置状态", true, true, null);
            }
            var restarted = file.Reopen(_client, host);
            Assert.Equal(scenario == "laterUnknown", file.Property(restarted, "SubmitAttempted"));
            Assert.Equal(scenario == "restart" ? "pending" : scenario == "laterUnknown" ? "unknown" : "cancelled",
                file.Property(restarted, "PostState"));
            Assert.Equal(launch.IntentTimestamp, file.Property(restarted, "IntentTimestamp"));
            if (scenario == "laterUnknown")
                Assert.False(await ((Task<bool>)Call(restarted, "ResolveQueuedRoomOrchestrationBeforeBatchAsync", CancellationToken.None)!)
                    .WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, _pipe.CountOf("ext.task.cancel"));
            Assert.Equal(scenario == "laterUnknown" ? 2 : 1, _pipe.CountOf("ext.task.start"));
        }
        finally { await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData("unwritten")]
    [InlineData("legacy")]
    [InlineData("attempted")]
    [InlineData("reset")]
    public void RestartDistinguishesTheBoundDirectOnlineGenerationFromAPossibleWrite(string scenario)
    {
        using var file = new CommittedPurchaseFile(Launch() with
            { IntentId = "room-orch-purchase-" + Guid.NewGuid().ToString("N") }, directOnline: true);
        var vm = file.Reopen(_client);
        var lifecycle = (OnlineIntentLifecycle)VmType.GetField("_intentLifecycle", Instance)!.GetValue(vm)!;
        var generation = lifecycle.RaiseLocalIntent("command", file.IntentId, "target-context", onlyIfIdle: true);
        Assert.True(generation > 0);
        Assert.Equal(true, Call(vm, "IsUnconfirmedPurchaseDirectOnlineGeneration", generation));
        Assert.Equal(true, Call(vm, "BindRoomOrchestrationOnline", file.IntentId, generation, DateTime.UtcNow.Ticks, null, null, null, true));
        Assert.Equal(true, Call(vm, "IsUnconfirmedPurchaseDirectOnlineGeneration", generation));
        var saved = JsonNode.Parse(File.ReadAllText(file.Path))!;
        var record = saved["Records"]![0]!.AsObject();
        Assert.False(record["DirectOnlineSendAttempted"]!.GetValue<bool>());
        if (scenario == "reset") Call(vm, "CancelRoomOrchestrationPending", "本机用户重置状态", true, true, null);
        else if (scenario == "legacy")
        {
            record.Remove("DirectOnlineSendAttempted");
            File.WriteAllText(file.Path, saved.ToJsonString());
        }
        else if (scenario == "attempted")
        {
            record["DirectOnlineSendAttempted"] = true;
            File.WriteAllText(file.Path, saved.ToJsonString());
        }
        var restarted = file.Reopen(_client);
        Assert.Equal(generation, file.Property(restarted, "OnlineGeneration"));
        Assert.Equal(scenario == "unwritten" ? "pending" : scenario == "reset" ? "cancelled" : "unknown",
            file.Property(restarted, "PostState"));
        Assert.Equal(scenario == "unwritten", VmType.GetMethod("CanResumeUnsentPurchasePost", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [Call(restarted, "ReadRoomOrchestrationExecution", file.IntentId)]));
        var restored = (OnlineIntentLifecycle)VmType.GetField("_intentLifecycle", Instance)!.GetValue(restarted)!;
        Assert.Equal(0, restored.PendingOnlineReportGen);
    }

    private static readonly Type VmType = typeof(MainViewModel);
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object? Call(MainViewModel vm, string name, params object?[] args) => VmType.GetMethod(name, Instance)!.Invoke(vm, args);

    private sealed class CommittedPurchaseFile : IDisposable
    {
        private static readonly Type RecordType = VmType.GetNestedType("RoomOrchestrationExecutionRecord", BindingFlags.NonPublic)!;
        private readonly AssistConfig _config;
        private readonly byte[]? _previous;
        public string IntentId { get; }
        public string Path { get; }

        public CommittedPurchaseFile(RoomOrchestrationLaunch launch, bool directOnline)
        {
            Assert.True(AssistantDataDirectory.IsExplicit);
            Path = (string)VmType.GetField("RoomOrchestrationExecutionPath", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            Assert.StartsWith(AssistantDataDirectory.Root, Path);
            IntentId = launch.IntentId;
            var source = new AssistantRoomProfile { Id = "source", RoomCode = "ROOM-A" };
            var target = new AssistantRoomProfile { Id = "target", RoomCode = "ROOM-B" };
            _config = new AssistConfig { PlayerUid = "100000031", ServerUrl = "https://orchestration-restart.example.test",
                ActiveRoomProfileId = target.Id, RoomProfiles = [source, target] };
            var policy = launch.Policy.PostSwitchTask();
            policy.RoomSwitch = Assert.Single(RoomSwitchCompletion.Choices(_config, source.Id)) with
                { DirectOnline = directOnline, RunAfterSwitch = !directOnline };
            var sourceKey = new RoomOrchestrationRoomKey(source.Id, _config.ServerUrl, source.RoomCode, _config.PlayerUid);
            var at = DateTime.UtcNow.AddSeconds(-2).Ticks;
            var record = Activator.CreateInstance(RecordType, sourceKey, "original-batch", 9, IntentId, policy, launch.Epoch,
                launch.StopVersion, launch.IntentTimestamp, at, "source-context", "source-connection")!;
            void Set(string property, object value) => RecordType.GetProperty(property)!.SetValue(record, value);
            Set("IsArtifactsPurchase", true);
            Set("SwitchState", "switched");
            Set("CommittedAtUtc", at);
            Set("TargetIdentity", launch.RoomIdentity);
            Set("SubmitAttempted", !directOnline);
            var records = Array.CreateInstance(RecordType, 1);
            records.SetValue(record, 0);
            var fileType = VmType.GetNestedType("RoomOrchestrationExecutionFile", BindingFlags.NonPublic)!;
            var snapshot = Activator.CreateInstance(fileType, null, records, null)!;
            _previous = File.Exists(Path) ? File.ReadAllBytes(Path) : null;
            Assert.True(LocalPeerSyncService.WriteFileAtomic(Path, JsonSerializer.Serialize(snapshot, fileType)));
        }

        public MainViewModel Reopen(BgiExternalClient ext, TaskCenterHost? host = null)
        {
            var vm = new MainViewModel { RoomCode = _config.ActiveRoomProfile!.RoomCode };
            VmType.GetField("_config", Instance)!.SetValue(vm, _config);
            VmType.GetField("_externalClient", Instance)!.SetValue(vm, ext);
            VmType.GetField("_taskCenterHost", Instance)!.SetValue(vm, host);
            VmType.GetField("_disposing", Instance)!.SetValue(vm, true); // Stop detached observation; this fixture drives the readback.
            Call(vm, "LoadRoomOrchestrationExecution");
            return vm;
        }

        public object? Property(MainViewModel vm, string name) => RecordType.GetProperty(name)!
            .GetValue(Call(vm, "ReadRoomOrchestrationExecution", IntentId));

        public void Dispose()
        {
            if (_previous is null) File.Delete(Path);
            else File.WriteAllBytes(Path, _previous);
        }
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
