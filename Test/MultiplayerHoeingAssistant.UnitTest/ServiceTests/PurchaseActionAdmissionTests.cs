using System.Diagnostics;
using System.Reflection;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

[Collection("TaskCenterPipeTransport")]
public sealed class PurchaseActionAdmissionTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "purchase-action-" + Guid.NewGuid().ToString("N"));
    private readonly BgiInstancePipeDouble _pipe = new() { StateContinuationForTest = true, ExplicitGroupStartForTest = true, QueueStatus = "not_found" };
    private readonly string _id = Guid.NewGuid().ToString("N");
    private string Key => "purchase-action/" + _id;
    private string? _previous;
    private BgiExternalClient _client = null!;
    private TaskCenterHost _host = null!;
    private BgiEpoch Epoch => _client.ServerEpoch!;
    private object WireEpoch => new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc };
    private LeaseHandoffSegment Handoff => new ArbitrationLeaseStore(Path.Combine(_root, "arbitration")).Read().File!.Handoff!;

    public async Task InitializeAsync()
    {
        _previous = BgiExternalClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = _pipe.PipeName;
        _pipe.Start();
        await ConnectAsync();
    }

    private async Task ConnectAsync(bool replacement = false, Func<int, long, bool?>? processAlive = null)
    {
        _client = new BgiExternalClient();
        Assert.Equal(BgiExternalLinkState.Ready, await _client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await _client.SubscribeAsync([]);
        // 握手必须报告真实管道进程。握手后在隔离夹具模拟新进程纪元和空队列。
        if (replacement) typeof(BgiExternalClient).GetProperty(nameof(BgiExternalClient.ServerEpoch))!.SetValue(_client,
            new BgiEpoch { ProcessId = Epoch.ProcessId, StartTicksUtc = Epoch.StartTicksUtc + 1 });
        _host = new TaskCenterHost(Path.Combine(_root, "flows"), Path.Combine(_root, "runs"), Path.Combine(_root, "catalog.json"),
            () => _client, null, null, () => (true, null), admissionWired: true,
            admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false },
            onlineHandoffProcessAlive: processAlive);
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _host.ShutdownAsync();
            _client.Dispose();
            await _pipe.DisposeAsync();
        }
        finally
        {
            BgiExternalClient.PipeNameOverrideForTest = _previous;
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private Task<CommandResult> StartAsync(bool describe = false, string? instructionId = null)
    {
        var executor = new CommandExecutor(null!, "unused", () => _client);
        return executor.StartSpecifiedTaskViaAdmissionAsync(new TaskConflictPolicySettings
        {
            Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskName = "团购后继", SpecifiedTaskType = "onedragon",
            SpecifiedStartMode = describe ? "beginning" : "default", SpecifiedConfigRevision = describe ? "r1" : "",
        }, _host.AdmitPurchaseWaitingStartAsync, purchaseAuthority: new(WorkflowStopAuthority.Epoch(Epoch)!, 7,
            instructionId ?? _id, 123, Stopwatch.Frequency));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task FirstDispatchCannotAdoptANewerStopThanTheOnlineIntent(bool waiting, bool previousProcess)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        _pipe.BodyForTest = (op, _) => op == "ext.execution.manualStopFence" ? (true, null, null, new
        {
            bgiEpoch = WireEpoch, stopVersion = previousProcess ? 0L : 1L, monotonicFrequency = Stopwatch.Frequency,
            lastManualStopTimestamp = previousProcess ? (long?)null : 200L,
            previousPurchaseStopTimestamp = previousProcess ? 200L : (long?)null,
        }) : null;
        var policy = new TaskConflictPolicySettings { Policy = TaskConflictPolicy.RunSpecified,
            SpecifiedTaskType = "onedragon", SpecifiedTaskName = "团购后继" };
        var config = new AssistConfig { BgiPath = Environment.ProcessPath!, ClientInstanceId = _id, PlayerUid = "main",
            ActiveRoomProfileId = "purchase", RoomProfiles = [new() { Id = "purchase", RoomCode = "A", ArtifactsPurchaseWaitingTask = policy }] };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var vm = new MainViewModel();
        void Set(string field, object value) => typeof(MainViewModel).GetField(field, flags)!.SetValue(vm, value);
        Set("_config", config);
        Set("_externalClient", _client);
        Set("_taskCenterHost", _host);
        Set("_commandExecutor", new CommandExecutor(null!, config.BgiPath, () => _client));
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            OnlineGeneration = 42, LastGeneration = 42, OnlineIntentTimestamp = 100, Policy = policy,
            Waiting = waiting ? new(_id, "WaitingTask", "") : null,
            Completion = waiting ? null : new(_id, "CompletionAction", "batch:1"),
        };
        Set("_purchaseState", state);
        await using var client = new SignalRClient();
        var method = typeof(MainViewModel).GetMethod(waiting ? "StartPurchaseWaitingAsync" : "ApplyPurchaseCompletionAsync", flags)!;
        await (Task)method.Invoke(vm, waiting ? [state] : [client, state])!;
        Assert.True(state.Revoked);
        Assert.Null(state.WaitingLaunch);
        Assert.Null(state.CompletionLaunch);
        Assert.Equal(0, _pipe.CountOf("ext.task.start"));
    }

    [Theory]
    [InlineData("ticket_suppressed")]
    [InlineData("pending_conflict")]
    [InlineData("not_selected")]
    [InlineData("lease_not_valid")]
    [InlineData("prerequisite_not_ready")]
    [InlineData(BgiNotSentException.LocalRequestRejected)]
    public void OnlyProvenRejectionCanRetry(string reason)
    {
        var result = new CommandResult { ErrorCode = reason };
        Assert.Equal(PurchaseLaunchResult.Retry, MainViewModel.ClassifyPurchaseLaunch(result));
        result.ResponsibilityState = ResponsibilityState.Pending;
        Assert.Equal(PurchaseLaunchResult.Unconfirmed, MainViewModel.ClassifyPurchaseLaunch(result));
        result.JobId = Guid.NewGuid().ToString("N");
        result.ExecutionDisposition = ExecutionDisposition.ExecutionFailed;
        result.IsTerminal = true;
        Assert.Equal(PurchaseLaunchResult.Accepted, MainViewModel.ClassifyPurchaseLaunch(result));
    }

    [Theory]
    [InlineData("takeover_conflict", true)]
    [InlineData("manual_stop_fence", true)]
    [InlineData("takeover_conflict", false)]
    public async Task OnlyBoundRefusalAllowsTheOriginalKeyToContinue(string code, bool bound)
    {
        _pipe.BodyForTest = (op, data) => op == "ext.task.start" ? (false, code, "拒绝", bound ? new
        {
            executionDisposition = "server_rejected_before_acceptance", accepted = false,
            operation = op, bgiEpoch = WireEpoch, request = data
        } : null) : null;
        var first = await StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var expected = !bound ? PurchaseLaunchResult.Unconfirmed : code == "manual_stop_fence"
            ? PurchaseLaunchResult.Revoked : PurchaseLaunchResult.Retry;
        Assert.Equal(expected, MainViewModel.ClassifyPurchaseLaunch(first));
        Assert.Contains(code, first.Message);
        Assert.Contains("发送序号=1", first.Message);
        Assert.Equal(expected, await _host.ReconcilePurchaseActionAsync(Key, default));
        Assert.Equal(expected != PurchaseLaunchResult.Retry, _host.NeedsPriorPurchaseBindingCheck(Key, "changed-workflow"));
        Assert.Equal(1, _pipe.CountOf("ext.task.start"));
        if (expected != PurchaseLaunchResult.Retry) return;
        _pipe.BodyForTest = null;
        _pipe.AcceptTaskStart = false;
        var next = await StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("queue_full", next.ErrorCode);
        Assert.Equal(2, _pipe.CountOf("ext.task.start"));
        Assert.All(_pipe.Received.Where(p => p.Operation == "ext.task.start"), p =>
        {
            Assert.Equal(Key, p.Data!.Value.GetProperty("idempotencyKey").GetString());
            Assert.Equal(7, p.Data.Value.GetProperty("expectedStopVersion").GetInt32());
        });
    }

    private void PreparePurchasePipe(string job, Func<bool>? stopped = null)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        _pipe.BodyForTest = (op, data) => op switch
        {
            "ext.task.status" or "task.status" => (true, null, null, new
                { bgiEpoch = WireEpoch, running = false, slotOccupied = false, executionIdentityAvailable = false }),
            "ext.config.describe" when data?.GetProperty("groupName").GetString() == "旧配置组"
                => (false, "configuration_failed", "configuration_not_found", null),
            "ext.config.describe" => (true, null, null, new
            {
                bgiEpoch = WireEpoch, configRevision = "r2", tasks = new[]
                {
                    new { taskId = "disabled", name = "已禁用", enabled = false, legacyIndex = 1 },
                    new { taskId = "first", name = "同名任务", enabled = true, legacyIndex = 2 },
                    new { taskId = "second", name = "同名任务", enabled = true, legacyIndex = 5 }
                }
            }),
            "ext.task.start" => (true, null, null, new { status = "queued", taskHandle = job, queuePosition = 1 }),
            "ext.execution.manualStopFence" when stopped?.Invoke() == true => (true, null, null, new { bgiEpoch = WireEpoch, stopVersion = 1L,
                monotonicFrequency = Stopwatch.Frequency, lastManualStopTimestamp = Stopwatch.GetTimestamp() }),
            _ => null
        };
    }

    private (MainViewModel Vm, ArtifactsPurchaseLocalState State, Func<Task> Poll) PrepareWaiting(
        TaskConflictPolicySettings policy, string job, Func<bool>? stopped = null)
    {
        PreparePurchasePipe(job, stopped);
        var config = new AssistConfig { BgiPath = Environment.ProcessPath!, ClientInstanceId = _id, PlayerUid = "main",
            ActiveRoomProfileId = "purchase", RoomProfiles = [new() { Id = "purchase", RoomCode = "A", ArtifactsPurchaseWaitingTask = policy }] };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var vm = new MainViewModel();
        void Set(string field, object value) => typeof(MainViewModel).GetField(field, flags)!.SetValue(vm, value);
        Set("_config", config);
        Set("_externalClient", _client);
        Set("_taskCenterHost", _host);
        Set("_commandExecutor", new CommandExecutor(null!, config.BgiPath, () => _client));
        var instruction = new PurchaseInstruction(_id, "WaitingTask", "batch:1");
        var state = new ArtifactsPurchaseLocalState
        {
            Identity = (string)typeof(MainViewModel).GetMethod("PurchaseIdentity", flags)!.Invoke(vm, [])!,
            OnlineGeneration = 42, LastGeneration = 42, OnlineIntentTimestamp = Stopwatch.GetTimestamp(), Waiting = instruction
        };
        Set("_purchaseState", state);
        var advance = typeof(MainViewModel).GetMethod("StartPurchaseWaitingAsync", flags)!;
        return (vm, state, () => (Task)advance.Invoke(vm, [state])!);
    }

    [Theory]
    [InlineData("group", "beginning")]
    [InlineData("group", "node")]
    [InlineData("onedragon", "beginning")]
    [InlineData("onedragon", "node")]
    public async Task WaitingDispatchUsesCurrentStartOnceWithoutRebinding(string type, string mode)
    {
        var job = Guid.NewGuid().ToString("N");
        var policy = new TaskConflictPolicySettings
        {
            Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = type, SpecifiedTaskName = "落单小怪",
            SpecifiedConfigRevision = "r1", SpecifiedStartMode = mode,
            SpecifiedStartTaskId = mode == "node" ? "second" : "", SpecifiedStartTaskName = mode == "node" ? "同名任务" : ""
        };
        var (_, state, poll) = PrepareWaiting(policy, job);
        await poll();
        var packet = await ConfirmWaitingAsync(state, poll, job);
        Assert.Equal("r1", policy.SpecifiedConfigRevision);
        Assert.Equal(1, _pipe.CountOf("ext.config.describe"));
        Assert.Equal("落单小怪", packet.GetProperty(type == "group" ? "groupName" : "configName").GetString());
        Assert.Equal(0L, packet.GetProperty("expectedStopVersion").GetInt64());
        if (type == "group") Assert.Equal(mode == "node" ? 5 : 2, packet.GetProperty("startFromIndex").GetInt32());
        else Assert.Equal(mode == "node" ? "second" : "first", packet.GetProperty("startFromTaskId").GetString());
    }

    [Theory]
    [InlineData("group", "beginning")]
    [InlineData("group", "node")]
    [InlineData("onedragon", "beginning")]
    [InlineData("onedragon", "node")]
    public async Task DirectPurchaseCompletionResolvesTheCurrentRevisionBeforeAdmission(string type, string mode)
    {
        var policy = new TaskConflictPolicySettings
        {
            Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskName = "个人收尾", SpecifiedTaskType = type,
            SpecifiedStartMode = mode, SpecifiedConfigRevision = "r1",
            SpecifiedStartTaskId = mode == "node" ? "second" : "", SpecifiedStartTaskName = mode == "node" ? "同名任务" : ""
        };
        var job = Guid.NewGuid().ToString("N");
        PreparePurchasePipe(job);
        var executor = new CommandExecutor(null!, "unused", () => _client);
        var accepted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = executor.StartSpecifiedTaskViaAdmissionAsync(policy, _host.AdmitPurchaseWaitingStartAsync,
            executionAccepted: (result, _) => { accepted.TrySetResult(result.JobId); return Task.CompletedTask; },
            purchaseAuthority: new(WorkflowStopAuthority.Epoch(Epoch)!, 7, _id, 123, Stopwatch.Frequency));
        Assert.Equal(job, await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await _pipe.PushEventAsync("task.completed", job);
        Assert.Equal("success", (await execution.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        var packet = Assert.Single(_pipe.Received.Where(p => p.Operation == "ext.task.start")).Data!.Value;
        Assert.Equal("r2", packet.GetProperty("expectedConfigRevision").GetString());
        Assert.Equal(7, packet.GetProperty("expectedStopVersion").GetInt32());
        Assert.Equal(Key, packet.GetProperty("idempotencyKey").GetString());
        if (type == "group") Assert.Equal(mode == "node" ? 5 : 2, packet.GetProperty("startFromIndex").GetInt32());
        else Assert.Equal(mode == "node" ? "second" : "first", packet.GetProperty("startFromTaskId").GetString());
    }

    [Theory]
    [InlineData("repair")]
    [InlineData("legacy")]
    [InlineData("stop")]
    [InlineData("round")]
    public async Task InvalidWaitingBindingKeepsTheDispatchOnlyWhileStillWaiting(string next)
    {
        var job = Guid.NewGuid().ToString("N");
        var stopped = false;
        var legacy = next == "legacy";
        var policy = legacy
            ? new TaskConflictPolicySettings { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskName = "旧配置组" }
            : new TaskConflictPolicySettings { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "onedragon",
                SpecifiedTaskName = "等待脚本", SpecifiedConfigRevision = "r1", SpecifiedStartMode = "node",
                SpecifiedStartTaskId = "removed", SpecifiedStartTaskName = "同名任务" };
        var (vm, state, Poll) = PrepareWaiting(policy, job, () => stopped);
        var instruction = state.Waiting!;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        await Poll();
        Assert.Equal(PurchaseLaunchResult.Failed, await state.WaitingLaunch!.WaitAsync(TimeSpan.FromSeconds(5)));
        await Poll();
        await Poll();
        Assert.Equal(instruction, state.Waiting);
        Assert.Empty(state.PendingAcks());
        Assert.Equal(1, _pipe.CountOf("ext.config.describe"));
        Assert.Equal(0, _pipe.CountOf("ext.task.start"));
        var error = (string)typeof(MainViewModel).GetField("_purchaseLastError", flags)!.GetValue(vm)!;
        Assert.Contains("specified_task_missing", error);
        Assert.Contains(legacy ? "指定配置不存在" : "指定起点已不存在", error);
        Assert.Contains(_id, error);

        if (next == "round")
        {
            // 本轮团购绑定还没读到，已有开轮指令也应阻止旧等待继续申请。
            var context = new PurchaseContext("round", "main", "main", new Dictionary<string, string>());
            var start = new PurchaseInstruction("start", "StartRound", "round", context);
            typeof(MainViewModel).GetMethod("AcceptPurchaseInstructions", flags)!.Invoke(vm,
                [state, new PurchaseSyncReply(true, new PurchaseRoomSettings(["a", "b", "c"]), null, [instruction, start], [])]);
            Assert.False(state.IsHandled(start.Id));
        }
        stopped = next == "stop";
        if (legacy) policy.SpecifiedTaskName = "可用配置组";
        else { policy.SpecifiedConfigRevision = "r2"; policy.SpecifiedStartTaskId = "first"; }
        await Poll();
        if (next is "stop" or "round")
        {
            Assert.Null(state.Waiting);
            Assert.Equal(0, _pipe.CountOf("ext.task.start"));
            return;
        }
        var startPacket = await ConfirmWaitingAsync(state, Poll, job);
        if (legacy)
        {
            Assert.Equal("可用配置组", startPacket.GetProperty("groupName").GetString());
            Assert.Equal(0, startPacket.GetProperty("startFromIndex").GetInt32());
        }
        else Assert.Equal("first", startPacket.GetProperty("startFromTaskId").GetString());
    }

    private async Task<System.Text.Json.JsonElement> ConfirmWaitingAsync(ArtifactsPurchaseLocalState state, Func<Task> poll, string job)
    {
        Assert.Equal(PurchaseLaunchResult.Accepted, await state.WaitingLaunch!.WaitAsync(TimeSpan.FromSeconds(5)));
        await _pipe.PushEventAsync("task.completed", job);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!Handoff.Operations.Any(op => op.WireSubmitKey == Key && op.RequestState == OperationRequestState.TerminalCompleted))
            await Task.Delay(20, budget.Token);
        await poll();
        await poll();
        Assert.Null(state.Waiting);
        Assert.Equal(_id, Assert.Single(state.PendingAcks()));
        var startPacket = Assert.Single(_pipe.Received.Where(p => p.Operation == "ext.task.start")).Data!.Value;
        Assert.Equal(Key, startPacket.GetProperty("idempotencyKey").GetString());
        Assert.Equal("r2", startPacket.GetProperty("expectedConfigRevision").GetString());
        return startPacket;
    }

    [Fact]
    public async Task DescribeTimeoutClosesOnlyTheUnsentAttemptAndRetryKeepsTheOriginalFence()
    {
        _pipe.DropReplyForOperation = "ext.config.describe";
        _pipe.AcceptTaskStart = false;
        _pipe.BodyForTest = (op, _) => op == "ext.config.describe" ? (true, null, null, new
            { bgiEpoch = WireEpoch, configRevision = "r1", tasks = new[] { new { taskId = "first", enabled = true } } }) : null;
        var first = await StartAsync(describe: true).WaitAsync(TimeSpan.FromSeconds(12));
        Assert.Equal("state_unavailable", first.ErrorCode);
        Assert.Equal(PurchaseLaunchResult.Retry, MainViewModel.ClassifyPurchaseLaunch(first));
        Assert.Null(Handoff.Submission);
        Assert.Equal(0, _pipe.CountOf("ext.task.start"));
        _pipe.DropReplyForOperation = null;
        var next = await StartAsync(describe: true).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("queue_full", next.ErrorCode);
        var packet = Assert.Single(_pipe.Received.Where(p => p.Operation == "ext.task.start")).Data!.Value;
        Assert.Equal(7L, packet.GetProperty("expectedStopVersion").GetInt64());
        Assert.Equal(Key, packet.GetProperty("idempotencyKey").GetString());
        Assert.Equal(Epoch.StartTicksUtc, packet.GetProperty("bgiEpoch").GetProperty("startTicksUtc").GetInt64());
    }

    [Fact]
    public async Task RejectedJobClosesOnlyItsOriginalSendAndCannotClearALaterUnknown()
    {
        var rejected = Guid.NewGuid().ToString("N");
        var at = DateTime.UtcNow;
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.task.start" => (false, "result_unknown", "未取得回执", null),
            "ext.job.list" => (true, null, null, new { bgiEpoch = WireEpoch, jobs = new[] { new { idempotencyKey = Key,
                requestOperation = "ext.task.start", jobId = rejected, state = "rejected", errorCode = "queue_full", enqueuedAtUtc = at } } }),
            _ => null,
        };
        Assert.Equal("result_unknown", (await StartAsync()).ErrorCode);
        var first = Handoff.Submission!;
        at = first.RecordedAtUtc.UtcDateTime;
        Assert.Equal(PurchaseLaunchResult.Retry, await _host.ReconcilePurchaseActionAsync(Key, default));
        Assert.Null(Handoff.Submission);
        Assert.Equal("result_unknown", (await StartAsync()).ErrorCode);
        var second = Handoff.Submission!;
        Assert.NotEqual(first.SubmissionIdentity, second.SubmissionIdentity);
        at = second.RecordedAtUtc.UtcDateTime.AddTicks(-1);
        Assert.Equal(PurchaseLaunchResult.Unconfirmed, await _host.ReconcilePurchaseActionAsync(Key, default));
        Assert.Equal(second.SubmissionIdentity, Handoff.Submission!.SubmissionIdentity);
        Assert.Equal(2, _pipe.CountOf("ext.task.start"));
        Assert.Empty(new ExternalStartLedger(_root).Read().File?.Entries ?? []);
    }

    [Theory]
    [InlineData("wrong_key")]
    [InlineData("wrong_epoch")]
    [InlineData("unknown_state")]
    [InlineData("invalid_handle")]
    [InlineData("wrong_list_epoch")]
    public async Task UnknownIsNotReplayedAndOnlyTheOriginalJobCanSettleIt(string invalid)
    {
        var handle = Guid.NewGuid().ToString("N");
        var recovered = false;
        _pipe.BodyForTest = (op, _) => op switch
        {
            "ext.task.start" => (false, "result_unknown", "未取得回执", null),
            "ext.task.queueStatus" when _pipe.CountOf("ext.task.start") > 0 && !recovered && invalid != "wrong_list_epoch" =>
                (true, null, null, new { status = invalid == "unknown_state" ? "result_unknown" : "running",
                    taskHandle = invalid == "invalid_handle" ? "not-a-job" : handle, idempotencyKey = invalid == "wrong_key" ? "other" : Key,
                    bgiEpoch = invalid == "wrong_epoch" ? new { processId = 7, startTicksUtc = 1L } : WireEpoch }),
            "ext.job.list" => (true, null, null, new { bgiEpoch = recovered ? WireEpoch : new { processId = 7, startTicksUtc = 1L },
                jobs = new[] { new { idempotencyKey = Key, requestOperation = "ext.task.start", jobId = handle, state = "succeeded",
                    exitConfirmed = true, exitDisposition = "execution_exited" } } }),
            _ => null,
        };
        Assert.Equal("result_unknown", (await StartAsync()).ErrorCode);
        var send = Handoff.Submission!;
        Assert.Equal(PurchaseLaunchResult.Unconfirmed, await _host.ReconcilePurchaseActionAsync(Key, default));
        Assert.Equal(send.SubmissionIdentity, Handoff.Submission!.SubmissionIdentity);
        recovered = true;
        Assert.Equal(PurchaseLaunchResult.Accepted, await _host.ReconcilePurchaseActionAsync(Key, default));
        Assert.Null(Handoff.Submission);
        var entry = Assert.Single(new ExternalStartLedger(_root).Read().File!.Entries);
        Assert.Equal((send.SubmissionIdentity, send.SendSeq, handle, LedgerEntryState.Terminal),
            (entry.SubmissionIdentity, entry.SendSeq, entry.JobId, entry.State));
        Assert.Equal(1, _pipe.CountOf("ext.task.start"));
    }

    [Theory]
    [InlineData("succeeded", "execution_exited")]
    [InlineData("rejected", "never_started")]
    public async Task SuccessorReconcilesAnEarlierWaitingSendEvenAfterTheWaitingInstructionDisappears(string terminal, string disposition)
    {
        var handle = Guid.NewGuid().ToString("N");
        var next = Guid.NewGuid().ToString("N");
        var confirmed = false;
        _pipe.BodyForTest = (op, data) => op switch
        {
            "ext.task.start" when data?.GetProperty("idempotencyKey").GetString() == Key => (false, "result_unknown", "丢失等待回执", null),
            "ext.task.start" => (false, "queue_full", "后继已到达执行端", null),
            "ext.job.list" => (true, null, null, new { bgiEpoch = WireEpoch, jobs = new[] { new { idempotencyKey = Key,
                requestOperation = "ext.task.start", jobId = handle, state = terminal, exitConfirmed = confirmed,
                exitDisposition = disposition, errorCode = terminal == "rejected" ? "configuration_changed" : null } } }),
            _ => null
        };
        Assert.Equal("result_unknown", (await StartAsync()).ErrorCode);
        var send = Handoff.Submission!;
        if (terminal == "rejected")
        {
            var deferred = await StartAsync(instructionId: next);
            Assert.Equal(PurchaseLaunchResult.Retry, MainViewModel.ClassifyPurchaseLaunch(deferred));
            Assert.Equal(send.SubmissionIdentity, Handoff.Submission!.SubmissionIdentity);
            Assert.Equal(1, _pipe.CountOf("ext.task.start"));
        }
        confirmed = true;
        var successor = await StartAsync(instructionId: next);
        Assert.Equal("queue_full", successor.ErrorCode);
        Assert.Equal(2, _pipe.CountOf("ext.task.start"));
        Assert.Null(Handoff.Submission);
        var operation = Assert.Single(Handoff.Operations.Where(op => op.SubmissionIdentity == send.SubmissionIdentity));
        Assert.Equal(OperationRequestState.TerminalCompleted, operation.RequestState);
        Assert.Equal(handle, operation.ExecutionResult!.JobId);
        if (terminal == "rejected") Assert.Equal("configuration_changed", operation.ExecutionResult.ExecutionErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task OnlyProvenProcessExitFreesTheUnconfirmedSendForAnotherInstruction(bool? initiallyAlive)
    {
        var old = Epoch;
        _pipe.BodyForTest = (op, _) => op == "ext.task.start" ? (false, "result_unknown", "原发送回执丢失", null) : null;
        Assert.Equal("result_unknown", (await StartAsync()).ErrorCode);
        var original = Handoff.Submission!;
        await _host.ShutdownAsync();
        _client.Dispose();
        _pipe.BodyForTest = null;
        _pipe.AcceptTaskStart = false;
        bool? alive = initiallyAlive;
        await ConnectAsync(replacement: true, processAlive: (pid, ticks) =>
            (pid, ticks) == (old.ProcessId, old.StartTicksUtc) ? alive : true);
        var next = Guid.NewGuid().ToString("N");
        Assert.Equal("state_unavailable", (await StartAsync(instructionId: next)).ErrorCode);
        Assert.Equal(original.SubmissionIdentity, Handoff.Submission!.SubmissionIdentity);
        Assert.Equal(1, _pipe.CountOf("ext.task.start"));

        alive = false;
        Assert.Equal("queue_full", (await StartAsync(instructionId: next)).ErrorCode);
        var after = Handoff;
        Assert.Null(after.Submission);
        var retired = Assert.Single(after.RetiredUnknownOperations).Operation;
        Assert.Equal(Key, retired.WireSubmitKey);
        Assert.Equal(OperationRequestState.Reconciling, retired.RequestState);
        Assert.Null(retired.ExecutionResult);
        Assert.Equal(original.SubmissionIdentity, Assert.Single(after.RetiredUnknownSubmissions).Submission.SubmissionIdentity);
        Assert.Equal(PurchaseLaunchResult.Unconfirmed, await _host.ReconcilePurchaseActionAsync(Key, default));
        Assert.Equal(PurchaseLaunchResult.Unconfirmed, MainViewModel.ClassifyPurchaseLaunch(await StartAsync()));
        Assert.Equal(new[] { Key, "purchase-action/" + next }, _pipe.Received.Where(p => p.Operation == "ext.task.start")
            .Select(p => p.Data!.Value.GetProperty("idempotencyKey").GetString()).ToArray());
    }

    [Fact]
    public async Task RestartRechecksAcceptedPurchaseUntilItsOwnExecutionHasExited()
    {
        var handle = Guid.NewGuid().ToString("N");
        _pipe.BodyForTest = (op, _) => op == "ext.task.start" ? (false, "result_unknown", "回执丢失", null) : null;
        Assert.Equal("result_unknown", (await StartAsync()).ErrorCode);
        _pipe.BodyForTest = (op, _) => op == "ext.task.queueStatus" ? (true, null, null, new
            { status = "running", taskHandle = handle, idempotencyKey = Key, bgiEpoch = WireEpoch }) : null;
        Assert.Equal(PurchaseLaunchResult.Accepted, await _host.ReconcilePurchaseActionAsync(Key, default));
        var original = Assert.Single(Handoff.Operations.Where(op => op.WireSubmitKey == Key));
        await _host.ShutdownAsync();
        _client.Dispose();
        await ConnectAsync();
        var queried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmed = false;
        _pipe.BodyForTest = (op, data) =>
        {
            if (op != "ext.task.queueStatus" || data?.GetProperty("idempotencyKey").GetString() != Key) return null;
            var match = Volatile.Read(ref confirmed);
            queried.TrySetResult();
            return (true, null, null, new { status = "failed", errorCode = "successor_failed", executionExitConfirmed = true,
                taskHandle = match ? handle : Guid.NewGuid().ToString("N"), idempotencyKey = Key, bgiEpoch = WireEpoch });
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await Task.Run(_host.EnsureRecovered).WaitAsync(budget.Token);
        await queried.Task.WaitAsync(budget.Token);
        Assert.Null(Assert.Single(Handoff.Operations.Where(op => op.WireSubmitKey == Key)).ExecutionResult);
        Volatile.Write(ref confirmed, true);
        OperationRecord settled;
        while ((settled = Assert.Single(Handoff.Operations.Where(op => op.WireSubmitKey == Key))).RequestState
            != OperationRequestState.TerminalCompleted) await Task.Delay(20, budget.Token);
        Assert.Equal(original.SubmissionIdentity, settled.SubmissionIdentity);
        Assert.Equal(handle, settled.ExecutionResult!.JobId);
        Assert.Equal(ExecutionResultKind.Failed, settled.ExecutionResult.Kind);
        Assert.Equal("successor_failed", settled.ExecutionResult.ExecutionErrorCode);
        Assert.Equal(1, _pipe.CountOf("ext.task.start"));
    }

    [Fact]
    public async Task CompletionSurvivesBothRestartsEvenWhenTheNewQueueIsEmpty()
    {
        var handle = Guid.NewGuid().ToString("N");
        _pipe.BodyForTest = (op, _) => op == "ext.task.start" ? (false, "result_unknown", "未取得回执", null) : null;
        Assert.Equal("result_unknown", (await StartAsync()).ErrorCode);
        _pipe.BodyForTest = (op, _) => op == "ext.task.queueStatus" ? (true, null, null, new
            { status = "running", taskHandle = handle, idempotencyKey = Key, bgiEpoch = WireEpoch }) : null;
        Assert.Equal(PurchaseLaunchResult.Accepted, await _host.ReconcilePurchaseActionAsync(Key, default));
        Assert.Null(Handoff.Submission);
        await _pipe.PushEventAsync("task.completed", handle);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!Handoff.Operations.Any(op => op.WireSubmitKey == Key && op.RequestState == OperationRequestState.TerminalCompleted))
            await Task.Delay(20, budget.Token);
        await _host.ShutdownAsync();
        _client.Dispose();
        _pipe.BodyForTest = null;
        _pipe.AcceptTaskStart = false;
        await ConnectAsync(replacement: true);
        Assert.True(_host.NeedsPriorPurchaseBindingCheck(Key, "changed-workflow"));
        var replay = await StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("success", replay.Status);
        Assert.Equal(handle, replay.JobId);
        Assert.Equal(1, _pipe.CountOf("ext.task.start"));
    }
}
