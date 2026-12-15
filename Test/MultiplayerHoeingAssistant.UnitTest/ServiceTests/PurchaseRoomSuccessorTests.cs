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

[Collection("TaskCenterPipeTransport")]
public sealed class PurchaseRoomSuccessorTests
{
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type Vm = typeof(MainViewModel);
    private static object? Call(MainViewModel vm, string name, params object?[] args) => Vm.GetMethod(name, Instance)!.Invoke(vm, args);

    [Theory]
    [InlineData("confirmed", true)]
    [InlineData("leaveUnknown", false)]
    [InlineData("readyUnknown", false)]
    [InlineData("otherRequest", false)]
    [InlineData("otherTarget", false)]
    [InlineData("otherMember", false)]
    [InlineData("ordinary", false)]
    public void RestartRequiresConfirmedLeaveAndTheSameUnwrittenTarget(string scenario, bool canContinue)
    {
        using var saved = new SavedSwitch();
        saved.Record["ConfirmedLeaveRequestId"] = scenario == "leaveUnknown" ? null : "request";
        saved.Record["IsArtifactsPurchase"] = scenario != "ordinary";
        saved.Pending["ReadyAttempted"] = scenario == "readyUnknown";
        if (scenario == "otherRequest") saved.Pending["RequestId"] = "other";
        if (scenario == "otherTarget") saved.Pending["TargetRoom"] = "OTHER";
        if (scenario == "otherMember") saved.Pending["Uid"] = "other";
        saved.Write();
        var vm = saved.Reopen();
        var record = Call(vm, "ReadRoomOrchestrationExecution", saved.Intent)!;
        Assert.Equal(canContinue, Call(vm, "CanResumeDepartedPurchaseSwitch", record));
        Assert.Equal(false, Call(vm, "CanResumeUnstartedPurchaseSwitch", record));
        Assert.Equal(canContinue ? "switching" : "unknown", record.GetType().GetProperty("SwitchState")!.GetValue(record));
        if (!canContinue) return;
        Call(vm, "NoteRoomOrchestrationNewIntent", "人工换房");
        var next = saved.Reopen();
        var revoked = Call(next, "ReadRoomOrchestrationExecution", saved.Intent)!;
        Assert.Equal(false, Call(next, "CanResumeDepartedPurchaseSwitch", revoked));
        Assert.Equal("cancelled", revoked.GetType().GetProperty("PostState")!.GetValue(revoked));
    }

    [Fact]
    public void TargetPreparationRetriesOnlyWhileItsReadOnlyStepIsRecoverable()
    {
        using var budget = new CancellationTokenSource();
        bool Retry(Exception error) => (bool)Vm.GetMethod("IsTemporaryPurchasePreparationFailure", Static)!
            .Invoke(null, [error, budget.Token])!;
        Assert.True(Retry(new ControlChannelUnavailableException("连接已断开")));
        Assert.True(Retry(new TimeoutException()));
        Assert.False(Retry(new SignalRClient.RoomJoinRejectedException("房间密码错误")));
        Assert.False(Retry(new OperationCanceledException("人工改令")));
        budget.Cancel();
        Assert.True(Retry(new OperationCanceledException(budget.Token)));
        Assert.False(Retry(new BgiStateContinuationStoppedException("原授权已停止")));
    }

    [Fact]
    public void ExpiredDepartureDoesNotBlockOnAnUnsentSuccessor()
    {
        using var saved = new SavedSwitch();
        saved.Record["ConfirmedLeaveRequestId"] = "request";
        saved.Record["ReleaseBoundaryUtc"] = DateTime.UtcNow.AddHours(-7).Ticks;
        saved.Write();
        var vm = saved.Reopen();
        var record = Call(vm, "ReadRoomOrchestrationExecution", saved.Intent)!;
        Assert.Equal(false, Call(vm, "CanResumeDepartedPurchaseSwitch", record));
        Assert.Equal("failed", record.GetType().GetProperty("SwitchState")!.GetValue(record));
        Assert.Equal("cancelled", record.GetType().GetProperty("PostState")!.GetValue(record));
    }

    [Fact]
    public async Task MissingCredentialsCannotSupersedeAnAlreadyConfirmedDeparture()
    {
        using var saved = new SavedSwitch();
        saved.Record["ConfirmedLeaveRequestId"] = "request";
        saved.Write();
        var vm = saved.Reopen();
        var config = (AssistConfig)Vm.GetField("_config", Instance)!.GetValue(vm)!;
        config.RoomProfiles.Add(new AssistantRoomProfile { Id = "third", RoomCode = "OTHER", Password = "" });
        Assert.Equal(true, Call(vm, "IsPreparingPurchaseTarget"));
        var result = await vm.SwitchAssistantRoomForFlowAsync("third", null, default);
        Assert.False(result.Success);
        Assert.Contains("密码", result.Message);
        Assert.Equal(true, Call(vm, "IsPreparingPurchaseTarget"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledDepartureWaitsForTheSwitchGateAndOnlyClearsItsOwnPendingRecord(bool replaced)
    {
        using var saved = new SavedSwitch();
        saved.Record["ConfirmedLeaveRequestId"] = "request";
        saved.Write();
        var vm = saved.Reopen();
        ((AssistConfig)Vm.GetField("_config", Instance)!.GetValue(vm)!).StandaloneMode = true;
        Vm.GetField("_disposing", Instance)!.SetValue(vm, false);
        var gate = (SemaphoreSlim)Vm.GetField("_assistantRoomSwitchGate", Instance)!.GetValue(vm)!;
        var pending = Vm.GetField("_unconfirmedRoomSwitch", Instance)!;
        Assert.True(gate.Wait(0));
        Task cleanup;
        try
        {
            cleanup = (Task)Call(vm, "RestoreRoomAfterCancelledPurchaseDepartureAsync", "request", saved.Intent)!;
            Assert.False(cleanup.IsCompleted);
            if (replaced)
            {
                saved.Pending["RequestId"] = "newer";
                pending.SetValue(vm, saved.Pending.Deserialize(pending.FieldType));
            }
        }
        finally { gate.Release(); }
        await cleanup.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(replaced, pending.GetValue(vm) != null);
    }

    [Theory]
    [InlineData("人工停止")]
    [InlineData("本机用户重置状态")]
    [InlineData("有更新的手动或流程切房请求")]
    [InlineData("新的本机任务")]
    public void LaterCommandKeepsTheConfirmedSwitchAndOriginalDiagnostic(string reason)
    {
        using var saved = new SavedSwitch(switched: true);
        var recordType = Vm.GetNestedType("RoomOrchestrationExecutionRecord", BindingFlags.NonPublic)!;
        var original = saved.Record.Deserialize(recordType)!;
        saved.Record["Message"] = "运行记录暂不可读";
        var waiting = Vm.GetMethod("ReviseRoomOrchestration", Static)!.Invoke(null,
            [original, saved.Record.Deserialize(recordType), "state_unavailable"]);
        saved.Write(JsonSerializer.SerializeToNode(waiting, recordType));
        var vm = saved.Reopen();
        Call(vm, "CancelRoomOrchestrationPending", reason, true, true, null);
        var record = Call(saved.Reopen(), "ReadRoomOrchestrationExecution", saved.Intent)!;
        var snapshot = JsonSerializer.SerializeToNode(record)!;
        Assert.Equal("switched", snapshot["SwitchState"]!.GetValue<string>());
        Assert.Equal("cancelled", snapshot["PostState"]!.GetValue<string>());
        Assert.False(snapshot["SubmitAttempted"]!.GetValue<bool>());
        Assert.Equal(reason, snapshot["Message"]!.GetValue<string>());
        Assert.Equal("state_unavailable", snapshot["FirstFailure"]!["ReasonCode"]!.GetValue<string>());
        Assert.Equal("运行记录暂不可读", snapshot["FirstFailure"]!["Message"]!.GetValue<string>());
        Assert.Equal("start_cancelled", snapshot["Transitions"]!.AsArray().Last()!["ReasonCode"]!.GetValue<string>());
        Assert.Equal(false, Vm.GetMethod("CanResumeUnsentPurchasePost", Static)!.Invoke(null, [record]));
    }

    [Theory]
    [InlineData("state_unavailable", false, true)]
    [InlineData("execution_occupied", false, true)]
    [InlineData("start_cancelled", true, true)]
    [InlineData("start_cancelled", false, false)]
    [InlineData("result_unknown", true, false)]
    [InlineData("manual_stop_fence", true, false)]
    [InlineData("configuration_revision_mismatch", false, false)]
    [InlineData("workflow_preflight_failed", false, false)]
    public void OnlyTemporaryUnwrittenRefusalsCanRetry(string code, bool timedOut, bool retry)
    {
        var reply = new CommandResult { ErrorCode = code };
        Assert.Equal(retry, MainViewModel.CanRetryUnwrittenPurchaseSuccessor(reply, timedOut));
        reply.ResponsibilityState = ResponsibilityState.Pending;
        Assert.False(MainViewModel.CanRetryUnwrittenPurchaseSuccessor(reply, timedOut));
        reply.ResponsibilityState = ResponsibilityState.Settled;
        reply.JobId = "original";
        Assert.False(MainViewModel.CanRetryUnwrittenPurchaseSuccessor(reply, timedOut));
    }

    [Theory]
    [InlineData("workflow", "queued", false, "queued", "已登记")]
    [InlineData("workflow", "waiting", false, "queued", "等待执行条件")]
    [InlineData("onedragon", "pending", false, "queued", "已入队")]
    [InlineData("onedragon", "running", false, "running", "执行中")]
    [InlineData("workflow", "completed", false, "unknown", "待核对")]
    [InlineData("workflow", "completed", true, "completed", "执行完成")]
    [InlineData("onedragon", "failed", true, "failed", "具体错误")]
    [InlineData("onedragon", "queueCancelled", true, "cancelled", "已取消")]
    public void RegistrationStartAndTerminalAreIndependent(string type, string status, bool exited, string expected, string detail)
    {
        var projected = MainViewModel.DescribeRoomSuccessor(new BgiTaskQueueStatus
        {
            Status = status, TaskHandle = "original", ExecutionExitConfirmed = exited,
            ErrorCode = status == "failed" ? "node_failed" : null, ErrorMessage = "具体错误"
        }, type, "收尾");
        Assert.Equal(expected, projected.State);
        Assert.Contains("original", projected.Detail);
        Assert.Contains(detail, projected.Detail);
        if (status == "failed") Assert.Equal("node_failed", projected.Code);
    }

    [Fact]
    public async Task QueueUnavailableRetriesTheSameKeyOnceAndAnUnknownReceiptCannotReleaseIt()
    {
        await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true };
        var previous = BgiExternalClient.PipeNameOverrideForTest;
        var root = Path.Combine(Path.GetTempPath(), "purchase-room-" + Guid.NewGuid().ToString("N"));
        try
        {
            BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
            pipe.Start();
            using var client = new BgiExternalClient();
            Assert.Equal(BgiExternalLinkState.Ready, await client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            var epoch = client.ServerEpoch!;
            var starts = 0;
            pipe.BodyForTest = (op, _) => op switch
            {
                "ext.config.describe" => (true, null, null, new { bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                    configRevision = "r1", tasks = new[] { new { taskId = "node-1", enabled = true } } }),
                "ext.task.start" when ++starts == 1 => (false, "queue_unavailable", "队列尚未就绪", null),
                "ext.task.start" => (true, null, null, new { status = "queued" }),
                _ => null
            };
            var host = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
                () => client, null, null, () => (true, null), admissionWired: true,
                admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(epoch), Occupied = false });
            try
            {
                var written = false;
                var launch = new RoomOrchestrationLaunch("room-orch-purchase-" + Guid.NewGuid().ToString("N"), new()
                {
                    Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "onedragon", SpecifiedTaskName = "收尾",
                    SpecifiedConfigRevision = "r1", SpecifiedStartMode = "beginning", SpecifiedTaskPriority = 15
                }, epoch, 0, Stopwatch.GetTimestamp(), "target") { BeforeWriting = () => written = true, IsUnwritten = () => !written };
                host.FlowRuntime.IsRoomIdentityCurrent = room => room == launch.RoomIdentity;
                var executor = new CommandExecutor(null!, "unused", () => client, roomOrchestrationAdmission: host.AdmitRoomOrchestrationStartAsync);
                Task<CommandResult> Submit() => executor.StartRoomOrchestrationTaskAsync(launch, _ => Task.CompletedTask, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                var rejected = await Submit();
                Assert.True(written);
                Assert.True(TaskCenterHost.CanRetryPurchaseQueueRefusal(rejected), rejected.Message);
                Assert.Equal("queue_unavailable", host.BoundPurchaseQueueRefusal(launch.IntentId, epoch));
                written = false;
                var unknown = await Submit();
                Assert.Equal("result_unknown", unknown.ErrorCode);
                Assert.False(TaskCenterHost.CanRetryPurchaseQueueRefusal(unknown));
                Assert.Null(host.BoundPurchaseQueueRefusal(launch.IntentId, epoch));
                Assert.NotEqual("success", (await Submit()).Status);
                Assert.Equal(2, pipe.CountOf("ext.task.start"));
                Assert.All(pipe.Received.Where(p => p.Operation == "ext.task.start"), p =>
                    Assert.Equal(CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId), p.Data!.Value.GetProperty("idempotencyKey").GetString()));
            }
            finally { await host.ShutdownAsync(); }
        }
        finally
        {
            BgiExternalClient.PipeNameOverrideForTest = previous;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class SavedSwitch : IDisposable
    {
        private readonly string _path = (string)Vm.GetField("RoomOrchestrationExecutionPath", Static)!.GetValue(null)!;
        private readonly byte[]? _previous;
        private readonly AssistConfig _config;
        public string Intent { get; } = "room-orch-purchase-" + Guid.NewGuid().ToString("N");
        public JsonObject Record { get; }
        public JsonObject Pending { get; }

        public SavedSwitch(bool switched = false)
        {
            Assert.True(AssistantDataDirectory.IsExplicit);
            Assert.StartsWith(AssistantDataDirectory.Root, _path);
            _previous = File.Exists(_path) ? File.ReadAllBytes(_path) : null;
            var source = new AssistantRoomProfile { Id = "source", RoomCode = "ROOM-A" };
            var target = new AssistantRoomProfile { Id = "target", RoomCode = "ROOM-B" };
            _config = new AssistConfig { ServerUrl = "https://purchase-switch.example.test", PlayerUid = "local",
                RoomProfiles = [source, target], ActiveRoomProfileId = switched ? target.Id : source.Id };
            var now = DateTime.UtcNow.AddSeconds(-1).Ticks;
            Record = JsonSerializer.SerializeToNode(new
            {
                IntentId = Intent, Source = new RoomOrchestrationRoomKey(source.Id, _config.ServerUrl, source.RoomCode, _config.PlayerUid),
                BatchId = "batch:1", Generation = 7, Epoch = new BgiEpoch { ProcessId = 9, StartTicksUtc = 90 },
                StopVersion = 0, IntentTimestamp = 12, ReleaseBoundaryUtc = now, SourceContext = "context", SourceIdentity = "source",
                Policy = new TaskConflictPolicySettings { Policy = TaskConflictPolicy.Stop, SpecifiedTaskType = "workflow", SpecifiedTaskName = "收尾",
                    RoomSwitch = Assert.Single(RoomSwitchCompletion.Choices(_config, source.Id)) with { RunAfterSwitch = true } },
                IsArtifactsPurchase = true, SwitchState = switched ? "switched" : "switching", PostState = "pending",
                CommittedAtUtc = switched ? now : 0, TargetIdentity = switched ? "target" : null, SubmitAttempted = false
            })!.AsObject();
            Pending = JsonSerializer.SerializeToNode(new
            {
                RequestId = "request", _config.ServerUrl, Uid = _config.PlayerUid, OriginalProfileId = source.Id, TargetProfileId = target.Id,
                OriginalRoom = source.RoomCode, TargetRoom = target.RoomCode, TargetServerUrl = _config.ServerUrl, OrchestrationIntentId = Intent
            })!.AsObject();
        }

        public void Write(JsonNode? record = null) => Assert.True(LocalPeerSyncService.WriteFileAtomic(_path,
            JsonSerializer.Serialize(new { Records = new[] { record ?? Record } })));

        public MainViewModel Reopen()
        {
            var vm = new MainViewModel { RoomCode = _config.ActiveRoomProfile!.RoomCode };
            Vm.GetField("_config", Instance)!.SetValue(vm, _config);
            Vm.GetField("_disposing", Instance)!.SetValue(vm, true);
            var field = Vm.GetField("_unconfirmedRoomSwitch", Instance)!;
            if (_config.ActiveRoomProfileId == "source") field.SetValue(vm, Pending.Deserialize(field.FieldType));
            Call(vm, "LoadRoomOrchestrationExecution");
            return vm;
        }

        public void Dispose()
        {
            if (_previous == null) File.Delete(_path);
            else File.WriteAllBytes(_path, _previous);
        }
    }
}
