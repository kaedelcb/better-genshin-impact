using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mistletoe.Shared;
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

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task LostSwitchReplyQueriesAgainBeforeConsideringAnotherWrite(bool applied, int expectedWrites)
    {
        var writes = 0;
        var queries = 0;
        var effects = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var answer = await SignalRClient.ResolvePurchaseRoomWriteAsync<string>(_ =>
        {
            if (++writes == 1)
            {
                if (applied) effects++;
                throw new IOException("写回执丢失");
            }
            effects++;
            return Task.FromResult("同一请求补交");
        }, _ => ++queries switch
        {
            1 => throw new TimeoutException("首次核对也掉线"),
            2 => Task.FromResult<(bool?, string)>((null, "未知")),
            _ => Task.FromResult<(bool?, string)>((applied, "原请求已经生效"))
        }, () => { }, timeout.Token);
        Assert.Equal(applied ? "原请求已经生效" : "同一请求补交", answer);
        Assert.Equal(3, queries);
        Assert.Equal(expectedWrites, writes);
        Assert.Equal(1, effects);
    }

    [Fact]
    public async Task SupersessionDuringReadbackPreventsOldSwitchAndDoesNotConsumeItsLateReply()
    {
        var writes = 0;
        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SignalRClient.ResolvePurchaseRoomWriteAsync<string>(
            _ => { writes++; return Task.FromResult("不应提交"); }, _ =>
            {
                cancelled.Cancel();
                return Task.FromResult<(bool?, string)>((true, "旧请求的迟到回执"));
            }, cancelled.Token.ThrowIfCancellationRequested, cancelled.Token, queryFirst: true));
        Assert.Equal(0, writes);
    }

    [Fact]
    public void PreparedConnectionSnapshotRequiresThisUidThisInstanceAndThisConnection()
    {
        var player = new ControlRoomPlayer { ConnectionId = "old", PlayerUid = "self", ClientInstanceId = "executor", Online = true };
        var full = new ControlRoomPlayersUpdate { Full = true, Players = [player] };
        bool? Present() => SignalRClient.PurchaseSessionPresent(full, "old", "self", "executor");
        Assert.True(Present());
        player.ConnectionId = "replacement";
        Assert.Null(Present());
        player.ConnectionId = "old";
        player.ClientInstanceId = "another";
        Assert.Null(Present());
        player.ClientInstanceId = "executor";
        player.PlayerUid = "wrong-uid";
        Assert.Null(Present());
        player.Online = false;
        Assert.False(Present());
        full.Full = false;
        Assert.Null(Present());
    }

    [Theory]
    [InlineData("ManualOnline", 0, false, true)]
    [InlineData("ManualOnline", 0, true, false)]
    [InlineData("ResetLocal", 0, false, true)]
    [InlineData("StopPurchase", 6, false, false)]
    [InlineData("StopPurchase", 7, false, true)]
    [InlineData("CompletionAction", 7, false, false)]
    public void NewInstructionFencesTheOldPurchaseDeparture(string kind, int generation, bool consumed, bool superseded)
    {
        var instruction = new PurchaseInstruction("command", kind, "batch:1", OnlineGeneration: generation);
        var reply = new PurchaseSyncReply(true, null, null, [instruction], []);
        Assert.Equal(superseded, MainViewModel.PurchaseDepartureSuperseded(reply, "self", "batch:1", 7, _ => consumed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartOnlyQueriesMatchedSwitchWritesAndNewManualIntentPreventsRecovery(bool ready)
    {
        using var saved = new SavedSwitch();
        saved.Record["PurchaseSwitchRequestId"] = "request";
        saved.Record["ConfirmedLeaveRequestId"] = ready ? "request" : null;
        saved.Pending["ReadyAttempted"] = ready;
        var target = saved.Record["Policy"]!.Deserialize<TaskConflictPolicySettings>()!.RoomSwitch!;
        saved.Record["PurchaseTargetBinding"] = (string)Vm.GetMethod("PurchaseTargetBinding", Static)!.Invoke(null, [saved.Config, target])!;
        saved.Write();
        var vm = saved.Reopen();
        var record = Call(vm, "ReadRoomOrchestrationExecution", saved.Intent)!;
        Assert.Equal(true, Call(vm, "CanRecheckPurchaseSwitch", record));
        Assert.Equal(false, Call(vm, "CanResumeDepartedPurchaseSwitch", record));
        Assert.Equal(false, Call(vm, "CanResumeUnstartedPurchaseSwitch", record));
        saved.Config.ClientInstanceId = "replacement";
        Assert.Equal(false, Call(vm, "CanRecheckPurchaseSwitch", record));
        saved.Config.ClientInstanceId = "executor";
        var profile = saved.Config.RoomProfiles.Single(p => p.Id == target.TargetProfileId);
        profile.Password = "changed";
        Assert.Equal(false, Call(vm, "CanRecheckPurchaseSwitch", record));
        profile.Password = "";
        Assert.Equal(true, Call(vm, "CanRecheckPurchaseSwitch", record));
        Call(vm, "NoteRoomOrchestrationNewIntent", "用户取消");
        var next = saved.Reopen();
        var cancelled = Call(next, "ReadRoomOrchestrationExecution", saved.Intent)!;
        Assert.Equal(false, Call(next, "CanRecheckPurchaseSwitch", cancelled));
        Assert.Equal("cancelled", cancelled.GetType().GetProperty("PostState")!.GetValue(cancelled));
    }

    [Theory]
    [InlineData("original", true)]
    [InlineData("partly-migrated", true)]
    [InlineData("other-room", false)]
    [InlineData("other-run", false)]
    [InlineData("other-wire-run", false)]
    [InlineData("other-stop", false)]
    [InlineData("other-intent", false)]
    [InlineData("ordinary", false)]
    [InlineData("downgrade", false)]
    public void LegacyWorkflowObservationOnlyRecognizesItsOwnMigration(string scenario, bool matches)
    {
        using var saved = new SavedSwitch(switched: true);
        var wire = Guid.NewGuid().ToString("N");
        var room = "purchase-workflow/" + saved.Intent;
        saved.Record["IsArtifactsPurchase"] = scenario != "ordinary";
        saved.Record["RunId"] = "original-run";
        saved.Record["WireRunId"] = wire;
        saved.Record["SubmitAttempted"] = true;
        if (scenario == "downgrade") saved.Record["PurchaseWorkflowIdentity"] = room;
        saved.Write();
        var original = Call(saved.Reopen(), "ReadRoomOrchestrationExecution", saved.Intent)!;
        var status = new BgiTaskQueueStatus
        {
            TaskHandle = scenario == "other-run" ? "different-run" : "original-run",
            WorkflowRunId = scenario == "other-wire-run" ? Guid.NewGuid().ToString("N") : wire,
            StopVersion = scenario == "other-stop" ? 1 : 0,
            RoomIdentity = scenario switch
            {
                "original" or "downgrade" => "target", "other-room" => "replacement",
                "other-intent" => room + "-other", _ => room
            }
        };
        Assert.Equal(matches, Vm.GetMethod("MatchesRoomWorkflow", Static)!.Invoke(null, [original, status]));
    }

    [Fact]
    public void ReplacementProcessCannotUseAnotherBootsTimestampOrAnOlderRoomRegistration()
    {
        var origin = DateTime.UtcNow.AddDays(-1).Ticks;
        Assert.True(MainViewModel.PurchaseClockComparable(origin, origin, 10, 30));
        Assert.False(MainViewModel.PurchaseClockComparable(origin, origin, 31, 30));
        Assert.False(MainViewModel.PurchaseClockComparable(origin, DateTime.UtcNow.Ticks, 10, 30));
        var verify = Vm.GetMethod("RequireSamePurchaseRoomInstance", Static)!;
        verify.Invoke(null, ["original", new SignalRClient.PurchaseRoomAccess(true, false, "original")]);
        var rejected = Assert.Throws<TargetInvocationException>(() => verify.Invoke(null,
            ["original", new SignalRClient.PurchaseRoomAccess(true, false, "rebuilt")]));
        Assert.IsType<SignalRClient.RoomJoinRejectedException>(rejected.InnerException);
        var unavailable = Assert.Throws<TargetInvocationException>(() => verify.Invoke(null,
            ["original", new SignalRClient.PurchaseRoomAccess(true, false, null)]));
        Assert.IsType<ControlChannelUnavailableException>(unavailable.InnerException);
    }

    [Fact]
    public void ReplacementSessionRequiresTheExactPurchaseRegistrationOrClearProofOfNoAcceptance()
    {
        var current = new PurchaseMemberView("self", "main", "Waiting", Registered: false);
        var reply = new PurchaseSyncReply(true, null, new("batch", null, false, [current], ActiveRounds: []), [], [],
            Registration: new(false, BlockedReason: "等待正式报名"), Persisted: true, RecoveryVersion: 1);
        Assert.False(MainViewModel.PurchaseDirectRegistrationProof(reply, "self"));
        Assert.True(MainViewModel.PurchaseDirectRegistrationProof(reply with { Registration = new(true) }, "self"));
        Assert.Null(MainViewModel.PurchaseDirectRegistrationProof(reply with { RecoveryVersion = 0 }, "self"));
        Assert.Null(MainViewModel.PurchaseDirectRegistrationProof(reply with { Registration = new(false, 45) }, "self"));
        Assert.Null(MainViewModel.PurchaseDirectRegistrationProof(reply with { Persisted = false }, "self"));
        Assert.Null(MainViewModel.PurchaseDirectRegistrationProof(reply, "another"));
        Assert.Null(MainViewModel.PurchaseDirectRegistrationProof(reply with
            { View = reply.View! with { ActiveRounds = [new("batch:2", "self", [])] } }, "self"));
        Assert.Null(MainViewModel.PurchaseDirectRegistrationProof(reply with
            { Registration = new(true), Instructions = [new("later", "StopPurchase", "")] }, "self"));
    }

    [Theory]
    [InlineData("unwritten")]
    [InlineData("unknown")]
    [InlineData("running")]
    [InlineData("completed")]
    public void AcceptedManualRerunKeepsOldResultAndOnlyRevokesUnfinishedWork(string stage)
    {
        using var saved = new SavedSwitch(switched: true);
        var job = stage is "running" or "completed" ? Guid.NewGuid().ToString("N") : null;
        saved.Record["JobId"] = job;
        saved.Record["Policy"]!["SpecifiedTaskType"] = "group";
        saved.Record["SubmitAttempted"] = stage != "unwritten";
        saved.Record["PostState"] = stage == "unwritten" ? "pending" : stage;
        saved.Record["ResultAcknowledged"] = stage == "completed";
        saved.Write();
        var vm = saved.Reopen();
        var intents = (OnlineIntentLifecycle)Vm.GetField("_intentLifecycle", Instance)!.GetValue(vm)!;
        var state = new ArtifactsPurchaseLocalState { Identity = (string)Call(vm, "PurchaseIdentity")!, IsPurchaseRoom = true };
        Vm.GetField("_purchaseState", Instance)!.SetValue(vm, state);
        intents.RestoreArtifactsPurchaseIntent(92);
        Assert.Equal(92, state.AcceptManualOnline(new("rerun", "ManualOnline", "batch:2"), intents));
        Call(vm, "CancelRoomOrchestrationPending", "收到新的人工安排", false, false, null);
        var restarted = saved.Reopen();
        var old = JsonSerializer.SerializeToNode(Call(restarted, "ReadRoomOrchestrationExecution", saved.Intent))!;
        Assert.Equal("batch:1", old["BatchId"]!.GetValue<string>());
        Assert.Equal(job, old["JobId"]?.GetValue<string>());
        Assert.Equal(stage is "running" or "unknown", old["PurchaseStopRequested"]!.GetValue<bool>());
        Assert.Equal(stage == "unwritten" ? "cancelled" : stage == "completed" ? "completed" : "unknown", old["PostState"]!.GetValue<string>());
        Assert.Equal(92, intents.ArmedOnlineGeneration);
    }

    [Theory]
    [InlineData("registered", true)]
    [InlineData("renewing", true)]
    [InlineData("preflight", false)]
    [InlineData("reset", false)]
    [InlineData("other-uid", false)]
    [InlineData("different-generation", false)]
    public void OriginalGroupExitCanOnlyLeaveTheExactFormalPurchaseArmed(string mode, bool remainsArmed)
    {
        using var saved = new SavedSwitch(switched: true);
        saved.Record["SubmitAttempted"] = true;
        saved.Record["OnlineGeneration"] = 91;
        saved.Record["OnlineConfirmed"] = true;
        saved.Record["OnlineIntentTimestamp"] = 12345;
        saved.Record["JobId"] = Guid.NewGuid().ToString("N");
        saved.Record["Policy"]!["SpecifiedTaskType"] = "group";
        saved.Write();
        var vm = saved.Reopen();
        var intents = (OnlineIntentLifecycle)Vm.GetField("_intentLifecycle", Instance)!.GetValue(vm)!;
        intents.RestoreArtifactsPurchaseIntent(91, new(saved.Intent, 91, (string)Call(vm, "CurrentControlContext")!), 12345);
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)Call(vm, "PurchaseIdentity")!, OnlineGeneration = mode == "different-generation" ? 90 : 91,
            LastGeneration = 91, IsPurchaseRoom = true, Revoked = mode == "reset", RegistrationPending = mode is "preflight" or "renewing",
            UnconfirmedRegistrationFallback = mode == "renewing" ? 89 : null,
            RenewalGeneration = mode == "renewing" ? 91 : 0,
            ReplacedRegistrationGenerations = mode == "renewing" ? [89] : []
        };
        Vm.GetField("_purchaseState", Instance)!.SetValue(vm, state);
        if (mode == "other-uid") saved.Config.PlayerUid = "other";
        var old = Call(vm, "ReadRoomOrchestrationExecution", saved.Intent)!;
        Call(vm, "ObserveExitedRoomSuccessor", old);
        var current = Call(vm, "ReadRoomOrchestrationExecution", saved.Intent)!;
        Assert.Equal(!remainsArmed, current.GetType().GetProperty("OnlineRevoked")!.GetValue(current));
        Assert.Equal("unknown", current.GetType().GetProperty("PostState")!.GetValue(current));
        if (!remainsArmed) return;
        Assert.Equal(91, intents.ArmedOnlineGeneration);
        Assert.Equal(12345L, intents.ReadArmedIntentTimestamp(91));
        Call(vm, "CancelRoomOrchestrationPending", "人工停止", true, true, null);
        Assert.Null(intents.ArmedOnlineGeneration);
    }

    private sealed class SavedSwitch : IDisposable
    {
        private readonly string _path = (string)Vm.GetField("RoomOrchestrationExecutionPath", Static)!.GetValue(null)!;
        private readonly byte[]? _previous;
        private readonly AssistConfig _config;
        public AssistConfig Config => _config;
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
            _config = new AssistConfig { ServerUrl = "https://purchase-switch.example.test", PlayerUid = "local", ClientInstanceId = "executor",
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

public sealed partial class FourMemberFinishEntryTests
{
    internal static async Task WithPurchaseWorkflowRoomAsync(Func<AssistConfig, SignalRClient, Task> check)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        await using var server = await IsolatedCoordinator.StartAsync("purchase-workflow-restart");
        const string uid = "100000031", password = "fixture-password";
        List<string> members = [uid, "100000032"];
        var target = new AssistantRoomProfile { Id = "target", RoomCode = AssistConfig.GenerateLegacyRoomCode(members),
            TeamUids = members, Password = password };
        var config = new AssistConfig { ServerUrl = server.Url, PlayerUid = uid, ClientInstanceId = Guid.NewGuid().ToString("N"),
            ActiveRoomProfileId = target.Id, RoomProfiles = [new() { Id = "source", RoomCode = "ROOM-A" }, target],
            BgiPath = Environment.ProcessPath!, BypassSystemProxy = true };
        await using var client = new SignalRClient();
        await client.ConnectAsync(server.Url, target.RoomCode, password, uid, uid, members,
            clientInstanceId: config.ClientInstanceId, bypassSystemProxy: true);
        await check(config, client);
    }

    // 使用既有隔离协调服，丢弃实际写入之后的回复。查询走生产网关，不替换成员快照。
    [Fact]
    public Task PurchaseRoomLostLeaveAndReadyRepliesUseOriginalMembershipAndOnlyWriteOnce()
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync("purchase-switch-lost-replies");
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            const string self = "100000051";
            const string password = "fixture-password";
            List<string> from = [self, "100000052", "100000054", "100000055"], to = [self, "100000053"];
            var source = AssistConfig.GenerateLegacyRoomCode(from);
            var target = AssistConfig.GenerateLegacyRoomCode(to);
            var instance = Guid.NewGuid().ToString("N");
            await using var original = new LostPurchaseReplyClient();
            await using var peer = new SignalRClient();
            await using var candidate = new LostPurchaseReplyClient();
            await original.ConnectAsync(server.Url, source, password, self, self, from, clientInstanceId: instance,
                bypassSystemProxy: true, cancellationToken: budget.Token);
            await peer.ConnectAsync(server.Url, target, password, to[1], to[1], to, clientInstanceId: to[1],
                bypassSystemProxy: true, cancellationToken: budget.Token);
            Assert.True(await original.HasCurrentPurchaseSessionAsync(budget.Token));
            var completion = await RegisterPurchaseSourceAsync(original, source, from, 7);
            var left = await original.LeavePurchaseRoomAsync(completion.OnlineGeneration!.Value, () => { }, budget.Token);
            Assert.True(left.Success, server.Output);
            Assert.Equal(1, original.LeaveWrites);
            Assert.False((await original.ReadPurchaseRoomAccessAsync(budget.Token)).Joined);
            candidate.PrepareRoomSwitch();
            await candidate.ConnectAsync(server.Url, target, password, self, self, to, clientInstanceId: instance,
                bypassSystemProxy: true, cancellationToken: budget.Token);
            var ready = await candidate.ConfirmPurchaseRoomSwitchAsync(new ControlStatus
            {
                PlayerUid = self, PlayerName = self, BgiStatus = "running", BgiVersion = CoordinatorEntryServerData.BgiVersion,
                OnlineHoeingGroupNames = ["目标任务"], OnlineHoeingGroupTypes = ["group"], ExpectedHoeingPlayers = 2
            }, () => { }, budget.Token);
            Assert.Equal(1, candidate.ReadyWrites);
            Assert.Equal(instance, Assert.Single(ready.Players!, p => p.PlayerUid == self && p.Online).ClientInstanceId);
            candidate.CompleteRoomSwitch();
            var context = candidate.DesktopControlContext;
            Assert.True(await candidate.ReportRoomChainOnlineAsync(91, budget.Token));
            Assert.True(await candidate.ReadRoomChainReceiptAsync(context, 91, budget.Token));
            Assert.False(await candidate.ReadRoomChainReceiptAsync(context, 92, budget.Token));
            Assert.Null(await candidate.ReadRoomChainReceiptAsync(original.DesktopControlContext, 91, budget.Token));
        });

    private sealed class LostPurchaseReplyClient : SignalRClient
    {
        public int LeaveWrites { get; private set; }
        public int ReadyWrites { get; private set; }

        internal override async Task<(bool Success, bool Busy, string Reason, bool PurchaseCompletionStopped)> LeaveControlRoomForSwitchAsync(
            bool withdrawOnlineIntent, CancellationToken ct, int purchaseCompletionGeneration = 0)
        {
            var result = await base.LeaveControlRoomForSwitchAsync(withdrawOnlineIntent, ct, purchaseCompletionGeneration);
            if (++LeaveWrites == 1 && result.Success) throw new IOException("丢失离房回执");
            return result;
        }

        internal override async Task<ControlRoomPlayersUpdate> ConfirmRoomSwitchAsync(ControlStatus status, CancellationToken ct)
        {
            var result = await base.ConfirmRoomSwitchAsync(status, ct);
            if (++ReadyWrites == 1) throw new TimeoutException("丢失就绪回执");
            return result;
        }
    }
}
