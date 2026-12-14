using System.Diagnostics;
using System.Reflection;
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
    private readonly BgiInstancePipeDouble _pipe = new() { StateContinuationForTest = true, QueueStatus = "not_found" };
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

    private async Task ConnectAsync(bool replacement = false)
    {
        _client = new BgiExternalClient();
        Assert.Equal(BgiExternalLinkState.Ready, await _client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await _client.SubscribeAsync([]);
        // 握手必须报告真实管道进程。握手后在隔离夹具模拟新进程纪元和空队列。
        if (replacement) typeof(BgiExternalClient).GetProperty(nameof(BgiExternalClient.ServerEpoch))!.SetValue(_client,
            new BgiEpoch { ProcessId = Epoch.ProcessId, StartTicksUtc = Epoch.StartTicksUtc + 1 });
        _host = new TaskCenterHost(Path.Combine(_root, "flows"), Path.Combine(_root, "runs"), Path.Combine(_root, "catalog.json"),
            () => _client, null, null, () => (true, null), admissionWired: true,
            admissionSeams: new() { Epoch = WorkflowStopAuthority.Epoch(Epoch), Occupied = false });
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
        var replay = await StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("success", replay.Status);
        Assert.Equal(handle, replay.JobId);
        Assert.Equal(1, _pipe.CountOf("ext.task.start"));
    }
}
