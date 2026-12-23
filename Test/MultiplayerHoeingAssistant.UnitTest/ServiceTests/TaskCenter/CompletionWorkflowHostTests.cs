using System.Collections.Concurrent;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;

// Exercises the actual Host registration/driver path, including the request-key binding.
// Gates distinguish registration and first-node completion from completion of the entire run.
public sealed class CompletionWorkflowHostTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "completion-host-" + Guid.NewGuid().ToString("N"));
    private static readonly BgiEpoch Epoch = new() { ProcessId = 41, StartTicksUtc = 410 };
    public void Dispose() { try { Directory.Delete(_directory, recursive: true); } catch { } }

    private sealed class Boundary : IWorkflowExecutionBoundary
    {
        public string ExpectedEpoch { get; init; } = "41:410";
        public bool FailSecond { get; set; }
        public bool GateClosed { get; set; }
        public ConcurrentQueue<string> Nodes { get; } = new();
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SingleNativeSupported => false;
        public bool RequiresStopAuthority => true;
        public Task<WorkflowStopAuthorityRecord?> AcquireStopAuthorityAsync(string intentId, long timestamp, CancellationToken ct)
            => intentId == "direct-purchase" ? Task.FromResult<WorkflowStopAuthorityRecord?>(
                new("41:410", 3, intentId, timestamp, System.Diagnostics.Stopwatch.Frequency))
                : throw new InvalidOperationException("自动后继不得重签手动启动授权");
        public Task<bool?> InspectStopAuthorityAsync(WorkflowStopAuthorityRecord authority, CancellationToken ct)
            => Task.FromResult<bool?>(authority.Epoch == ExpectedEpoch && authority.Version == 3);
        public Task<BoundarySubmitResult> SubmitAsync(WorkflowSubmitRequest request, CancellationToken ct)
        {
            TerminalReleaseFixtureFacts.FreezeBody(request);
            Nodes.Enqueue(request.Occurrence.NodeId);
            if (request.Occurrence.NodeId == "first") FirstStarted.TrySetResult(); else SecondStarted.TrySetResult();
            return Task.FromResult(BoundarySubmitResult.AcceptedWith(request.Occurrence.NodeId));
        }
        public async Task<BoundaryTerminalResult> AwaitTerminalAsync(string jobId, CancellationToken ct)
        {
            await (jobId == "first" ? FirstExit.Task : SecondExit.Task).WaitAsync(ct);
            return BoundaryTerminalResult.Observed(FailSecond && jobId == "second" ? "failed" : "succeeded");
        }
        public Task RequestCancelAsync(string jobId, CancellationToken ct)
        { FirstExit.TrySetResult(); SecondExit.TrySetResult(); return Task.CompletedTask; }
    }
    private sealed class Prerequisites : IWorkflowPrerequisiteAdapter
    {
        public Task<PrerequisiteResult> ExecuteAsync(WorkflowStrategy strategy, WorkflowRunRecord run,
            WorkflowNodeOccurrence occurrence, CancellationToken ct) => Task.FromResult(PrerequisiteResult.ProceedInstance);
    }
    private sealed class Completion : IWorkflowTerminalExecutor
    {
        public Task<TerminalExecutionResult> ExecuteAsync(WorkflowTerminalAction action, WorkflowRunRecord run,
            CancellationToken ct) => Task.FromResult(TerminalExecutionResult.Executed("terminal"));
    }

    private TaskCenterHost Host(Boundary boundary, TaskCenterAdmissionSeams? admissionSeams = null) => new(
        Path.Combine(_directory, "flows"), Path.Combine(_directory, "runs"), Path.Combine(_directory, "catalog.json"),
        () => null, null, (_, workflows, runs) => new WorkflowRunner(workflows, runs, boundary, new Prerequisites(), new Completion(),
            new WorkflowRunnerOptions { OnlineHoeingSendClosed = () => boundary.GateClosed }),
        () => (true, null), admissionWired: true, onlineEpochProvider: () => Epoch,
        admissionSeams: admissionSeams ?? new TaskCenterAdmissionSeams { Epoch = "41:410", Occupied = false, FactsUnknown = false });

    // The round sees idle, then another task occupies the slot before the final atomic check.
    // The real admission service must persist RetryableRejected; no sender override manufactures it.
    private sealed class RegistrationRace
    {
        private long _utcTicks = DateTimeOffset.UtcNow.UtcTicks;
        private int _occupied;
        private int _occupyChecks;
        public int OccupyChecks => Volatile.Read(ref _occupyChecks);
        public TaskCenterAdmissionSeams Seams { get; }
        public RegistrationRace()
        {
            Seams = new()
            {
                Epoch = "41:410", FactsUnknown = false,
                OccupiedProvider = () => Volatile.Read(ref _occupied) != 0,
                UtcNow = () => new DateTimeOffset(Interlocked.Read(ref _utcTicks), TimeSpan.Zero),
                // Expiring the retry window must not also expire the unrelated owner lease.
                OwnershipTtlSeconds = 120, SuppressLeaseHeartbeatForTest = true,
                Barriers = new()
                {
                    BeforeOccupyPublish = () =>
                    {
                        if (Interlocked.Increment(ref _occupyChecks) == 1) Volatile.Write(ref _occupied, 1);
                        return Task.CompletedTask;
                    },
                },
            };
        }
        public void ReleaseOccupancy() => Volatile.Write(ref _occupied, 0);
        public void AdvancePast(DateTimeOffset deadline) => Interlocked.Exchange(ref _utcTicks, deadline.AddTicks(1).UtcTicks);
    }

    private OperationRecord Registration(RegistrationRace race)
    {
        var read = new ArbitrationLeaseStore(Path.Combine(_directory, "arbitration"), race.Seams.UtcNow).Read();
        Assert.NotNull(read.File?.Handoff);
        return Assert.Single(read.File!.Handoff!.Operations.Where(op => op.OperationType == OperationType.FlowRegistration));
    }

    private async Task<OperationRecord> RejectFirstRegistrationAsync(TaskCenterHost host, Boundary boundary,
        OnlineHoeingBatch batch, RegistrationRace race)
    {
        var rejected = await host.StartCompletionWorkflowAsync(batch, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("execution_occupied", rejected.ErrorCode);
        var run = Assert.Single(host.Runs.List());
        Assert.Equal(WorkflowRunState.Planned, run.State);
        Assert.Equal(run.RunId, batch.PolicyExecution!.WorkflowRunId);
        Assert.True(batch.PolicyStartAttempted);
        var registration = Registration(race);
        Assert.Equal(run.RunId, registration.RunBinding);
        Assert.Equal(batch.PolicyRequestKey, registration.WireSubmitKey);
        Assert.Equal(OperationRequestState.RetryableRejected, registration.RequestState);
        Assert.NotNull(registration.RetryWindowDeadlineUtc);
        Assert.Equal(0, registration.LastSendSeq);
        Assert.Empty(boundary.Nodes);
        return registration;
    }

    private static OnlineHoeingBatch Batch(WorkflowSnapshot snapshot, string mode = "beginning")
    {
        var batch = new OnlineHoeingBatch(new("workflow-successor", 9, 0, 0, 1, "completed", "")
        {
            Protocol = "hoeing.start.v2", ParticipantUids = ["self"],
            Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>> { ["self"] = [new("锄地", "group")] },
        }, "self", new TaskConflictPolicySettings
        {
            Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "workflow",
            SpecifiedTaskName = snapshot.Document.Name, SpecifiedWorkflowId = snapshot.Document.WorkflowId,
            SpecifiedConfigRevision = snapshot.Revision, SpecifiedStartMode = mode,
            SpecifiedStartTaskId = mode == "node" ? "second" : "", SpecifiedStartTaskName = mode == "node" ? "第二个" : "",
        }) { ExecutionEpoch = Epoch, StateContinuationEnabled = true, StateContinuationStopVersion = 3, PolicyTicketReleased = true };
        batch.MarkLocalSuccess(Epoch);
        return batch;
    }

    private static WorkflowSnapshot Seed(TaskCenterHost host)
    {
        var document = new WorkflowDocument
        {
            Name = "绑定计划表", Activation = new() { Status = "active" }, Nodes =
            [
                new() { NodeId = "first", Kind = "resource.oneDragonConfig", Ref = new() { Config = "A", Revision = "a" } },
                new() { NodeId = "second", Kind = "resource.oneDragonConfig", Ref = new() { Config = "B", Revision = "b" } },
            ],
        };
        host.SaveFlow(document, null);
        return host.LoadFlowSnapshot(document.WorkflowId!);
    }

    private static RoomOrchestrationLaunch RoomLaunch(WorkflowSnapshot snapshot, string id) => new(id,
        new TaskConflictPolicySettings
        {
            Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "workflow",
            SpecifiedTaskName = snapshot.Document.Name, SpecifiedWorkflowId = snapshot.Document.WorkflowId,
            SpecifiedConfigRevision = snapshot.Revision, SpecifiedStartMode = "node",
            SpecifiedStartTaskId = "second", SpecifiedStartTaskName = "第二个",
        }, Epoch, 3, System.Diagnostics.Stopwatch.GetTimestamp(), "confirmed-b");

    [Theory]
    [InlineData("ticket_suppressed", true)]
    [InlineData("pending_conflict", true)]
    [InlineData("f11_active", true)]
    [InlineData("configuration_revision_mismatch", false)]
    [InlineData("manual_stop_fence", false)]
    public void PurchaseRegistrationRetriesOnlyConfirmedTransientRefusals(string reason, bool retry)
    {
        var refusal = AdmissionResult.Of(AdmissionResultKind.TerminalRejected, reason, "终局拒绝。");
        Assert.Equal(retry, TaskCenterHost.CanRetryPurchaseRegistration(refusal));
        refusal.ResponsibilityState = ResponsibilityState.Pending;
        Assert.False(TaskCenterHost.CanRetryPurchaseRegistration(refusal));
        refusal.ResponsibilityState = ResponsibilityState.Settled;
        refusal.JobId = "already-admitted";
        Assert.False(TaskCenterHost.CanRetryPurchaseRegistration(refusal));
        refusal.JobId = null;
        refusal.Kind = AdmissionResultKind.NeedReconcile;
        Assert.False(TaskCenterHost.CanRetryPurchaseRegistration(refusal));
    }

    [Fact]
    public void PurchaseWaitsForUnsentF11GateButNeverRetriesUnconfirmedRegistration()
    {
        var refusal = AdmissionResult.Of(AdmissionResultKind.F11Blocked, "f11_active", "未产生租约副作用");
        Assert.True(TaskCenterHost.CanRetryPurchaseRegistration(refusal));
        refusal.ResponsibilityState = ResponsibilityState.Pending;
        Assert.False(TaskCenterHost.CanRetryPurchaseRegistration(refusal));
    }

    [Fact]
    public async Task ConcurrentDesktopCanStartPurchaseSuccessorAndResetWithoutTouchingTheOtherOwner()
    {
        // Reproduce a shared Windows profile with the first assistant still renewing its lease.
        // Distinct session numbers model the same boundary checked by the production pipe binding.
        var primary = TaskCenterExecutionScope.Bind(_directory, 2);
        Assert.Equal(_directory, primary);
        var secondary = TaskCenterExecutionScope.Bind(_directory, 3);
        Assert.NotEqual(primary, secondary);
        Assert.Equal(primary, TaskCenterExecutionScope.Bind(_directory, 2));
        var first = new Boundary { ExpectedEpoch = "42:420" };
        var second = new Boundary();
        var owner = Host(first, new TaskCenterAdmissionSeams { Epoch = first.ExpectedEpoch, Occupied = false, FactsUnknown = false });
        var other = new TaskCenterHost(Path.Combine(_directory, "flows"), Path.Combine(secondary, "runs"),
            Path.Combine(secondary, "catalog.json"), () => null, null,
            (_, flows, runs) => new WorkflowRunner(flows, runs, second, new Prerequisites(), new Completion()),
            () => (true, null), admissionWired: true,
            admissionSeams: new TaskCenterAdmissionSeams { Epoch = "41:410", Occupied = false, FactsUnknown = false });
        owner.FlowRuntime.IsRoomIdentityCurrent = other.FlowRuntime.IsRoomIdentityCurrent = room => room == "confirmed-b";
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        async Task<CommandResult> Launch(TaskCenterHost host, RoomOrchestrationLaunch request) =>
            await host.StartRoomOrchestrationWorkflowAsync(request, _ => Task.CompletedTask, budget.Token).WaitAsync(budget.Token);
        try
        {
            var plan = Seed(owner);
            var a = await Launch(owner, RoomLaunch(plan, "room-orch-purchase-primary") with
            { Epoch = new BgiEpoch { ProcessId = 42, StartTicksUtc = 420 } });
            Assert.True(a.Status == "success", a.Message);
            await first.SecondStarted.Task.WaitAsync(budget.Token);
            var request = RoomLaunch(plan, "room-orch-purchase-secondary");
            var b = await Launch(other, request);
            Assert.True(b.Status == "success", b.Message);
            await second.SecondStarted.Task.WaitAsync(budget.Token);
            await Launch(other, request);
            Assert.Equal(new[] { "second" }, second.Nodes.ToArray());
            Assert.NotEqual(a.JobId, b.JobId);
            Assert.Null(other.Runs.Load(a.JobId!));
            Assert.Null(owner.Runs.Load(b.JobId!));
            Assert.NotEqual(new ArbitrationLeaseStore(Path.Combine(primary, "arbitration")).Read().File!.Lease!.LeaseId,
                new ArbitrationLeaseStore(Path.Combine(secondary, "arbitration")).Read().File!.Lease!.LeaseId);
            await other.BeginManualResetAsync(budget.Token);
            var reset = await other.CompleteManualResetAfterPhysicalBgiResetAsync("本会话测试重置").WaitAsync(budget.Token);
            Assert.True(reset.SendGateOpened);
            Assert.True(other.Runs.IsPhysicallyAbandoned(other.Runs.Load(b.JobId!)!));
            Assert.False(owner.Runs.IsPhysicallyAbandoned(owner.Runs.Load(a.JobId!)!));
            Assert.False(first.SecondExit.Task.IsCompleted);
            Assert.True(owner.IsDriving(plan.Document.WorkflowId!));
        }
        finally
        {
            first.SecondExit.TrySetResult(); second.SecondExit.TrySetResult();
            await Task.WhenAll(owner.ShutdownAsync(), other.ShutdownAsync());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredLocalOwnerDoesNotStrandAnUnsentPurchasePlan(bool stopDuringRecovery)
    {
        var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var facts = new TaskCenterAdmissionSeams
        {
            Epoch = "41:410", Occupied = true, OwnershipTtlSeconds = 1,
            SuppressLeaseHeartbeatForTest = true, OnTakeoverObservationEntered = () => observing.TrySetResult()
        };
        var boundary = new Boundary();
        var host = Host(boundary, facts);
        host.FlowRuntime.IsRoomIdentityCurrent = room => room == "confirmed-b";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var request = RoomLaunch(Seed(host), "room-orch-purchase-expired");
            Task<CommandResult> Start() => host.StartRoomOrchestrationWorkflowAsync(request, _ => Task.CompletedTask, cancellation.Token);
            Assert.Equal("execution_occupied", (await Start()).ErrorCode);
            Assert.Empty(host.Runs.List());
            // Lease ownership uses elapsed monotonic time. A UTC jump alone cannot revoke a live owner.
            await Task.Delay(TimeSpan.FromMilliseconds(1200), cancellation.Token);
            facts.Occupied = false;
            var recovery = Start();
            await observing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (stopDuringRecovery) cancellation.Cancel();
            var result = await recovery.WaitAsync(TimeSpan.FromSeconds(5));
            if (stopDuringRecovery)
            {
                Assert.NotEqual("success", result.Status);
                Assert.Empty(boundary.Nodes);
                Assert.Empty(host.Runs.List());
                return;
            }
            Assert.True(result.Status == "success", result.Message);
            await boundary.SecondStarted.Task.WaitAsync(cancellation.Token);
            Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());
            Assert.Equal(request.IntentId, Assert.Single(host.Runs.List()).StopAuthority!.IntentId);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public void RestartOrderCannotTransferAnUnfinishedRunToAnotherSessionsReset()
    {
        var original = new RunStore(Path.Combine(TaskCenterExecutionScope.Bind(_directory, 2), "runs"));
        var work = original.CreateRun("original", "revision");
        work.State = WorkflowRunState.Running;
        original.Update(work);
        // Original process has exited. Session 3 starts first and resets its own physical BGI.
        var nextRoot = TaskCenterExecutionScope.Bind(_directory, 3);
        var other = new RunStore(Path.Combine(nextRoot, "runs"));
        Assert.Null(other.Load(work.RunId));
        other.PublishPhysicalResetBarrier(DateTimeOffset.UtcNow);
        var reopened = new RunStore(Path.Combine(TaskCenterExecutionScope.Bind(_directory, 2), "runs"));
        var recovered = reopened.Load(work.RunId)!;
        Assert.Equal(WorkflowRunState.Running, recovered.State);
        Assert.False(reopened.IsPhysicallyAbandoned(recovered));
        Assert.Equal(nextRoot, TaskCenterExecutionScope.Bind(_directory, 3));
    }

    [Fact]
    public async Task SimultaneousDesktopStartupAlwaysAgreesOnOneOriginalStore()
    {
        var sessions = Enumerable.Range(0, 8).Select(i => 2 + (i % 2)).ToArray();
        var paths = await Task.WhenAll(sessions.Select(s => Task.Run(() => TaskCenterExecutionScope.Bind(_directory, s))));
        Assert.Equal(2, paths.Distinct().Count());
        Assert.Contains(_directory, paths);
        for (var i = 0; i < sessions.Length; ++i)
            Assert.Equal(paths[i], TaskCenterExecutionScope.Bind(_directory, sessions[i]));
    }

    [Fact]
    public void ExistingLeaseFromAnOlderAssistantKeepsItsStoreAndSecondaryDoesNotChangeOnRestart()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var dir = Path.Combine(_directory, "arbitration");
        var lease = new ArbitrationLeaseStore(dir).TryAcquire("pid:" + self.Id);
        Assert.True(lease.Success, lease.Reason);
        var other = self.SessionId + 1;
        var secondary = TaskCenterExecutionScope.Bind(_directory, other);
        Assert.NotEqual(_directory, secondary);
        Assert.Equal(_directory, TaskCenterExecutionScope.Bind(_directory, self.SessionId));
        Assert.Equal(secondary, TaskCenterExecutionScope.Bind(_directory, other));
        Assert.Equal(lease.Lease!.LeaseId, new ArbitrationLeaseStore(dir).Read().File!.Lease!.LeaseId);
    }

    private static WorkflowStopAuthorityRecord PurchaseAuthority() => new("41:410", 3, "direct-purchase", 1234,
        System.Diagnostics.Stopwatch.Frequency);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurchaseWorkflowRestartResumesOnlyTheOriginalUnfinishedNodeAndReportsFailure(bool switched)
    {
        var boundary = new Boundary { FailSecond = true };
        var host = Host(boundary);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        const string room = "confirmed-b";
        var permitted = true;
        try
        {
            host.FlowRuntime.IsRoomIdentityCurrent = identity => permitted && identity == room;
            var snapshot = Seed(host);
            var policy = Batch(snapshot).Policy!;
            policy.SpecifiedTaskPriority = 9;
            var launch = RoomLaunch(snapshot, "room-orch-purchase-successor") with { Policy = policy };
            var authority = PurchaseAuthority();
            var intent = switched ? launch.IntentId : authority.IntentId;
            if (switched)
                Assert.Equal("success", (await host.StartRoomOrchestrationWorkflowAsync(launch, _ => Task.CompletedTask, budget.Token)).Status);
            else Assert.True((await host.StartPurchaseWorkflowAsync(policy, authority, budget.Token)).Ok);
            await boundary.FirstStarted.Task.WaitAsync(budget.Token);
            var run = Assert.Single(host.Runs.List());
            var lease = new ArbitrationLeaseStore(Path.Combine(_directory, "arbitration"));
            var registration = Assert.Single(lease.Read().File!.Handoff!.Operations.Where(op => op.OperationType == OperationType.FlowRegistration));
            Assert.Equal(9, registration.Candidate!.Priority);
            // 第二项的首次发送意图落盘前中断。宿主必须沿已完成的第一项之后接回，不能重建整条计划。
            host.Runs.PublishFaultForTest = current => current.CurrentSubmission?.NodeId == "second"
                ? new IOException("节点提交前中断") : null;
            boundary.FirstExit.TrySetResult();
            while (host.IsDriving(run.WorkflowId)) await Task.Delay(10, budget.Token);
            Assert.Equal(WorkflowRunState.Interrupted, host.Runs.Load(run.RunId)!.State);
            Assert.Equal("first", Assert.Single(boundary.Nodes));
            await host.ShutdownAsync();
            host = Host(boundary);
            var manual = 0;
            host.BeforeManualWorkflowAsync = _ => { manual++; return Task.CompletedTask; };
            host.FlowRuntime.IsRoomIdentityCurrent = identity => permitted && identity == room;
            Task<BgiTaskQueueStatus?> Recheck(bool current = true) => host.ContinuePurchaseWorkflowAsync(intent,
                () => current, budget.Token, run.RunId, switched ? room : null);
            await Recheck(current: false);
            Assert.Null(await host.ContinuePurchaseWorkflowAsync(intent + "-another", () => true, budget.Token, run.RunId));
            if (switched)
            {
                permitted = false;
                await Recheck();
                Assert.Null(await host.ContinuePurchaseWorkflowAsync(intent, () => true, budget.Token, run.RunId, "rebuilt-b"));
                permitted = true;
            }
            Assert.False(host.IsDriving(run.WorkflowId));
            Assert.Single(boundary.Nodes);
            await Recheck();
            await boundary.SecondStarted.Task.WaitAsync(budget.Token);
            Assert.False((await Recheck())!.ExecutionExitConfirmed);
            boundary.SecondExit.TrySetResult();
            while (host.IsDriving(run.WorkflowId)) await Task.Delay(10, budget.Token);
            var status = await Recheck();
            Assert.Equal("failed", status!.Status);
            Assert.True(status.ExecutionExitConfirmed);
            Assert.Equal(run.RunId, status.TaskHandle);
            if (switched) Assert.Equal("workflow_node_failed", status.ErrorCode);
            Assert.Equal(new[] { "first", "second" }, boundary.Nodes.ToArray());
            Assert.Equal(0, manual);
            Assert.Equal(run.RunId, Assert.Single(host.Runs.List()).RunId);
            Assert.Equal(registration.RequestIdentity, Assert.Single(lease.Read().File!.Handoff!.Operations
                .Where(op => op.OperationType == OperationType.FlowRegistration)).RequestIdentity);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task PurchaseRerunWithSameWorkflowKeepsItsOwnResultAndNeverReplaysTheFailedPredecessor()
    {
        var boundary = new Boundary { FailSecond = true };
        var host = Host(boundary);
        host.FlowRuntime.IsRoomIdentityCurrent = room => room == "confirmed-b";
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var snapshot = Seed(host);
            var first = RoomLaunch(snapshot, "room-orch-purchase-first");
            var old = await host.StartRoomOrchestrationWorkflowAsync(first, _ => Task.CompletedTask, budget.Token);
            Assert.Equal("success", old.Status);
            await boundary.SecondStarted.Task.WaitAsync(budget.Token);
            boundary.SecondExit.TrySetResult();
            while (host.IsDriving(first.Policy.SpecifiedWorkflowId)) await Task.Delay(10, budget.Token);
            var failed = await host.QueryRoomOrchestrationWorkflowAsync(old.JobId!, first.IntentId, budget.Token);
            Assert.Equal("failed", failed!.Status);
            Assert.Equal("workflow_node_failed", failed.ErrorCode);
            boundary.FailSecond = false;
            var second = RoomLaunch(snapshot, "room-orch-purchase-second");
            var next = await host.StartRoomOrchestrationWorkflowAsync(second, _ => Task.CompletedTask, budget.Token);
            Assert.Equal("success", next.Status);
            Assert.NotEqual(old.JobId, next.JobId);
            while (host.IsDriving(second.Policy.SpecifiedWorkflowId)) await Task.Delay(10, budget.Token);
            Assert.Null(await host.ContinuePurchaseWorkflowAsync(first.IntentId, () => true, budget.Token,
                next.JobId, first.RoomIdentity));
            var previous = await host.ContinuePurchaseWorkflowAsync(first.IntentId, () => false, budget.Token,
                old.JobId, first.RoomIdentity);
            Assert.Equal("failed", previous!.Status);
            Assert.Equal("completed", (await host.QueryRoomOrchestrationWorkflowAsync(next.JobId!, second.IntentId, budget.Token))!.Status);
            Assert.Equal(new[] { "second", "second" }, boundary.Nodes.ToArray());
        }
        finally { boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("receipt")]
    [InlineData("tail")]
    [InlineData("switch")]
    [InlineData("stop")]
    public async Task PurchaseWaitingPlanAtGapHonorsOnlyTheOriginalTicketAfterRestart(string next)
    {
        var boundary = new Boundary();
        var host = Host(boundary);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            var waiting = Batch(Seed(host)).Policy!;
            var authority = PurchaseAuthority();
            Assert.True((await host.StartPurchaseWorkflowAsync(waiting, authority, budget.Token)).Ok);
            await boundary.FirstStarted.Task.WaitAsync(budget.Token);
            var run = Assert.Single(host.Runs.List());
            if (next == "tail")
            {
                boundary.FirstExit.TrySetResult();
                await boundary.SecondStarted.Task.WaitAsync(budget.Token);
            }
            await host.CloseOnlineHoeingSendAsync(budget.Token, priority: true);
            boundary.GateClosed = true;
            if (next == "tail") boundary.SecondExit.TrySetResult();
            else boundary.FirstExit.TrySetResult();
            while (host.IsDriving(run.WorkflowId)) await Task.Delay(10, budget.Token);
            var parked = host.Runs.Load(run.RunId)!;
            Assert.True(parked.OnlineHoeingGateParked);
            Assert.Equal(next == "tail", parked.TailReached);
            if (next == "tail") Assert.Null(parked.Cursor);
            var prepared = host.PrepareArtifactsPurchase(7, new(true, false, 41, 410, null));
            Assert.True(prepared.Ready, prepared.Reason);
            Assert.Equal(run.RunId, prepared.ManagedRunId);
            const string ticket = "purchase-gap";
            const string receipt = "{\"status\":\"no_task\",\"takeoverTicket\":\"purchase-gap\",\"liveTask\":false}";
            if (next != "receipt") Assert.True(host.ConfirmOnlineHoeingSuspend(7, ticket, receipt));
            await host.ShutdownAsync();
            host = Host(boundary);
            await host.CloseOnlineHoeingSendAsync(budget.Token, priority: true);
            var policy = new TaskConflictPolicySettings { Policy = TaskConflictPolicy.Resume };
            if (next == "switch") policy.RoomSwitch = new();
            Assert.Null(await host.RestoreArtifactsPurchasePlanAsync(7, run.RunId, "another", Epoch, policy, receipt));
            Assert.Equal(run.RunId, await host.RestoreArtifactsPurchasePlanAsync(7, run.RunId, ticket, Epoch, policy, receipt));
            Assert.True((await host.StartPurchaseWorkflowAsync(waiting, authority, budget.Token)).Ok);
            if (next == "tail") Assert.Equal(new[] { "first", "second" }, boundary.Nodes.ToArray());
            else Assert.Equal("first", Assert.Single(boundary.Nodes));
            boundary.GateClosed = false;
            if (next is "switch" or "stop")
            {
                Assert.True(await host.SettleFailedOnlineHoeingAsync(7, run.RunId, true, "团购取消或切房", ticket, receipt, ct: budget.Token));
                await host.OpenOnlineHoeingSendAsync(priorityRecovery: true);
                Assert.False((await host.StartPurchaseWorkflowAsync(waiting, authority, budget.Token)).Ok);
                Assert.Equal(WorkflowRunState.Cancelled, host.Runs.Load(run.RunId)!.State);
                Assert.Single(boundary.Nodes);
                return;
            }
            Assert.True(await host.FinishOnlineGapAfterReleaseAsync(run.RunId, ticket));
            await boundary.SecondStarted.Task.WaitAsync(budget.Token);
            Assert.True(await host.FinishOnlineGapAfterReleaseAsync(run.RunId, ticket));
            Assert.True((await host.StartPurchaseWorkflowAsync(waiting, authority, budget.Token)).Ok);
            boundary.SecondExit.TrySetResult();
            while (host.IsDriving(run.WorkflowId)) await Task.Delay(10, budget.Token);
            var finished = Assert.Single(host.Runs.List());
            Assert.Equal(run.RunId, finished.RunId);
            Assert.Equal(WorkflowRunState.Succeeded, finished.State);
            Assert.Equal(new[] { "first", "second" }, boundary.Nodes.ToArray());
            Assert.Equal("released", Assert.Single(finished.OnlineHoeingHistory).Phase);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task PurchasePauseSurvivesRestartAndOnlyExplicitPlanOperationsYieldManualWork()
    {
        var boundary = new Boundary();
        var host = Host(boundary);
        var manual = new List<(long Timestamp, string? RunId)>();
        Task Yield(long timestamp)
        {
            Assert.True(host.TryGetPendingManualWorkflow(timestamp, out var runId));
            manual.Add((timestamp, runId));
            return Task.CompletedTask;
        }
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            host.BeforeManualWorkflowAsync = Yield;
            var policy = Batch(Seed(host)).Policy!;
            var authority = PurchaseAuthority();
            Assert.True((await host.StartPurchaseWorkflowAsync(policy, authority, budget.Token)).Ok);
            await boundary.FirstStarted.Task.WaitAsync(budget.Token);
            var original = Assert.Single(host.Runs.List());
            Assert.True((await host.RequestRunActionAsync(original.RunId, WorkflowRunAction.Pause)).Ok);
            boundary.FirstExit.TrySetResult();
            while (host.IsDriving(original.WorkflowId)) await Task.Delay(10, budget.Token);
            Assert.Equal(WorkflowRunState.Paused, host.Runs.Load(original.RunId)!.State);
            await host.ShutdownAsync();
            host = Host(boundary);
            host.BeforeManualWorkflowAsync = Yield;
            await host.ContinuePurchaseWorkflowAsync(authority.IntentId, () => true, budget.Token);
            Assert.True((await host.StartPurchaseWorkflowAsync(policy, authority, budget.Token)).Ok);
            Assert.Empty(manual);
            Assert.Single(boundary.Nodes);
            Assert.Equal(WorkflowRunState.Paused, host.Runs.Load(original.RunId)!.State);
            var resumed = await host.ResumeRunAsync(original.RunId);
            Assert.True(resumed.Ok, resumed.Message);
            await boundary.SecondStarted.Task.WaitAsync(budget.Token);
            var resume = Assert.Single(manual);
            Assert.Equal(original.RunId, resume.RunId);
            Assert.True(resume.Timestamp > 0);
            Assert.False(host.TryGetPendingManualWorkflow(resume.Timestamp, out _));
            Assert.False((await host.StartWorkflowAsync(original.WorkflowId)).Ok);
            Assert.Equal(2, manual.Count);
            Assert.Null(manual[1].RunId);
            Assert.False(host.TryGetPendingManualWorkflow(manual[1].Timestamp, out _));
            Assert.Equal(new[] { "first", "second" }, boundary.Nodes.ToArray());
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task DirectPurchaseWorkflowRetriesBeforeRegistrationThenStartsOnlyOnce()
    {
        var facts = new TaskCenterAdmissionSeams { Epoch = "41:410", Occupied = true };
        var boundary = new Boundary();
        var host = Host(boundary, facts);
        try
        {
            var snapshot = Seed(host);
            var original = new WorkflowStopAuthorityRecord("41:410", 3, "direct-purchase", 1234, System.Diagnostics.Stopwatch.Frequency);
            Task<HostActionResult> Start() => host.StartWorkflowAsync(snapshot.Document.WorkflowId!, "second", snapshot.Revision,
                purchaseIntentId: original.IntentId, purchaseAuthority: original);
            Assert.True((await Start()).PurchaseRetry);
            Assert.Empty(host.Runs.List());
            facts.Occupied = false;
            var started = await Start();
            Assert.True(started.Ok, started.Message);
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True((await Start()).Ok);
            Assert.Equal(original, Assert.Single(host.Runs.List()).StopAuthority);
            Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData("purchase", "beginning")]
    [InlineData("purchase", "node")]
    [InlineData("switch", "beginning")]
    [InlineData("switch", "node")]
    [InlineData("hoeing", "beginning")]
    [InlineData("hoeing", "node")]
    public async Task AutomaticWorkflowUsesCurrentRevisionAndKeepsItsRunOnReplay(string path, string mode)
    {
        var boundary = new Boundary();
        var host = Host(boundary);
        host.FlowRuntime.IsRoomIdentityCurrent = room => room == "confirmed-b";
        try
        {
            var snapshot = Seed(host);
            var batch = Batch(snapshot, mode);
            var policy = batch.Policy!;
            const string savedRevision = "old";
            policy.SpecifiedConfigRevision = savedRevision;
            Assert.Null(CompletionTargetCatalogService.ValidateShape(policy));
            var launch = RoomLaunch(snapshot, "room-orch-purchase-updated") with { Policy = policy };
            var authority = new WorkflowStopAuthorityRecord("41:410", 3, "direct-purchase", 1234, System.Diagnostics.Stopwatch.Frequency);
            async Task Start()
            {
                if (path == "purchase")
                {
                    var reply = await host.StartPurchaseWorkflowAsync(policy, authority, CancellationToken.None);
                    Assert.True(reply.Ok, reply.Message);
                }
                else if (path == "switch")
                {
                    var reply = await host.StartRoomOrchestrationWorkflowAsync(launch, _ => Task.CompletedTask, CancellationToken.None);
                    Assert.Equal(Assert.Single(host.Runs.List()).RunId, reply.JobId);
                }
                else Assert.Equal("success", (await host.StartCompletionWorkflowAsync(batch, CancellationToken.None)).Status);
            }
            await Start().WaitAsync(TimeSpan.FromSeconds(5));
            await (mode == "node" ? boundary.SecondStarted : boundary.FirstStarted).Task.WaitAsync(TimeSpan.FromSeconds(5));
            var run = Assert.Single(host.Runs.List());
            Assert.Equal(snapshot.Revision, run.WorkflowRevision);
            Assert.Equal(mode == "node" ? "second" : "first", Assert.Single(boundary.Nodes));
            if (path == "hoeing") batch = OnlineHoeingBatch.Restore(batch.CaptureRecovery());
            await Start().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(run.RunId, Assert.Single(host.Runs.List()).RunId);
            Assert.Single(boundary.Nodes);
            Assert.Equal(savedRevision, policy.SpecifiedConfigRevision);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAnUnregisteredRoomPreparationCanFollowAChangedPlan(bool changedAfterPreparation)
    {
        var boundary = new Boundary();
        var host = Host(boundary);
        host.FlowRuntime.IsRoomIdentityCurrent = room => room == "confirmed-b";
        try
        {
            var snapshot = Seed(host);
            host.EnsureRecovered();
            var launch = RoomLaunch(snapshot, "room-orch-purchase-recovery") with { IsUnwritten = () => true };
            launch.Policy.SpecifiedConfigRevision = "saved";
            var original = host.Runs.CreateRun(snapshot.Document.WorkflowId!, changedAfterPreparation ? "previous" : snapshot.Revision,
                handoff: new HandoffIdentity
                {
                    IntentKey = launch.IntentId, ExecutionId = launch.IntentId, StepId = "room-orchestration", Mode = StartupHandoffModes.Start,
                    ExtensionData = new() { ["roomOrchestrationRoomIdentity"] = System.Text.Json.JsonSerializer.SerializeToElement(launch.RoomIdentity) }
                }, stopAuthority: new("41:410", 3, launch.IntentId, launch.IntentTimestamp, System.Diagnostics.Stopwatch.Frequency),
                initialCursor: TaskCenterHost.ResolveCompletionWorkflowCursor(launch.Policy, snapshot));
            var reply = await host.StartRoomOrchestrationWorkflowAsync(launch, _ => Task.CompletedTask, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(reply.Status == "success", reply.Message);
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(changedAfterPreparation, reply.JobId != original.RunId);
            if (changedAfterPreparation) Assert.Equal(WorkflowRunState.Cancelled, host.Runs.Load(original.RunId)!.State);
            Assert.Equal(snapshot.Revision, host.Runs.Load(reply.JobId!)!.WorkflowRevision);
            Assert.Equal("second", Assert.Single(boundary.Nodes));
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData("default", "")]
    [InlineData("node", "deleted")]
    public async Task PurchaseWorkflowCannotGuessAnUnconfirmedEntry(string mode, string node)
    {
        var boundary = new Boundary();
        var host = Host(boundary);
        try
        {
            var policy = Batch(Seed(host), mode).Policy!;
            policy.SpecifiedStartTaskId = node;
            policy.SpecifiedConfigRevision = mode == "default" ? "" : "old";
            var authority = new WorkflowStopAuthorityRecord("41:410", 3, "direct-purchase", 1234, System.Diagnostics.Stopwatch.Frequency);
            var result = await host.StartPurchaseWorkflowAsync(policy, authority, CancellationToken.None);
            Assert.False(result.Ok);
            Assert.False(result.PurchaseRetry);
            Assert.Empty(host.Runs.List());
            Assert.Empty(boundary.Nodes);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task DirectPurchaseWorkflowCannotRenewItsAuthorityAfterF11()
    {
        var boundary = new Boundary();
        var host = Host(boundary);
        try
        {
            var snapshot = Seed(host);
            var stopped = new WorkflowStopAuthorityRecord("41:410", 2, "direct-purchase", 1234, System.Diagnostics.Stopwatch.Frequency);
            var result = await host.StartWorkflowAsync(snapshot.Document.WorkflowId!, "second", snapshot.Revision,
                purchaseIntentId: stopped.IntentId, purchaseAuthority: stopped);
            Assert.False(result.Ok);
            Assert.Empty(host.Runs.List());
            Assert.Empty(boundary.Nodes);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurchaseRoomWorkflowCanContinueAfterTemporaryOccupation(bool late)
    {
        var boundary = new Boundary();
        var facts = new TaskCenterAdmissionSeams { Epoch = "41:410", Occupied = !late, Barriers = new() };
        var occupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (late) facts.Barriers.BeforeOccupyPublish = () =>
        {
            facts.OccupiedProvider = () => { occupied.TrySetResult(); return true; };
            return Task.CompletedTask;
        };
        var host = Host(boundary, facts);
        host.FlowRuntime.IsRoomIdentityCurrent = room => room == "confirmed-b";
        try
        {
            var launch = RoomLaunch(Seed(host), "room-orch-purchase-workflow");
            Task<CommandResult> Start() => host.StartRoomOrchestrationWorkflowAsync(launch, _ => Task.CompletedTask, CancellationToken.None);
            var first = Start();
            if (late) await occupied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            else Assert.Equal("execution_occupied", (await first).ErrorCode);
            Assert.Empty(boundary.Nodes);
            facts.Barriers.BeforeOccupyPublish = null;
            facts.OccupiedProvider = null;
            facts.Occupied = false;
            var accepted = await (late ? first : Start()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(accepted.Status == "success", accepted.Message);
            Assert.Single(host.Runs.List());
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Start();
            Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task RoomSuccessorRegistrationReturnsBeforeRunExitAndQueryNeverReplays()
    {
        var boundary = new Boundary(); var host = Host(boundary);
        host.FlowRuntime.IsRoomIdentityCurrent = room => room == "confirmed-b";
        try
        {
            var launch = RoomLaunch(Seed(host), "room-successor");
            var receipt = await host.StartRoomOrchestrationWorkflowAsync(launch, _ => Task.CompletedTask, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("success", receipt.Status);
            Assert.False(receipt.IsTerminal);
            var run = Assert.Single(host.Runs.List());
            Assert.Equal(receipt.JobId, run.RunId);
            Assert.Equal("room-orchestration", Assert.Single(run.Handoffs).StepId);
            Assert.Equal(launch.IntentId, run.StopAuthority!.IntentId);
            Assert.Equal(launch.IntentTimestamp, run.StopAuthority.IntentTimestamp);
            Assert.Equal(3, run.StopAuthority.Version);
            Assert.Equal("second", run.ExplicitEntryNodeId);
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False((await host.QueryRoomOrchestrationWorkflowAsync(run.RunId, launch.IntentId, CancellationToken.None))!.ExecutionExitConfirmed);
            Assert.Null(await host.QueryRoomOrchestrationWorkflowAsync(run.RunId, "another-room-intent", CancellationToken.None));
            boundary.SecondExit.TrySetResult();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            BgiTaskQueueStatus? terminal;
            do
            {
                terminal = await host.QueryRoomOrchestrationWorkflowAsync("", launch.IntentId, budget.Token);
                if (terminal?.ExecutionExitConfirmed != true) await Task.Delay(10, budget.Token);
            } while (terminal?.ExecutionExitConfirmed != true);
            Assert.Equal("completed", terminal.Status);
            Assert.Equal(run.WireRunId, terminal.WorkflowRunId);
            Assert.Equal("confirmed-b", terminal.RoomIdentity);
            Assert.Equal(3L, terminal.StopVersion);
            Assert.False(terminal.StopRequested);
            await host.StartRoomOrchestrationWorkflowAsync(launch, _ => Task.CompletedTask, CancellationToken.None);
            Assert.Single(host.Runs.List());
            Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task RoomSuccessorFinalVerificationRefusalCancelsPreparedRunRatherThanParking()
    {
        var boundary = new Boundary(); var host = Host(boundary);
        host.FlowRuntime.IsRoomIdentityCurrent = _ => true;
        try
        {
            var launch = RoomLaunch(Seed(host), "room-final-refusal");
            var checks = 0;
            var receipt = await host.StartRoomOrchestrationWorkflowAsync(launch, ct =>
            {
                if (Interlocked.Increment(ref checks) >= 3) throw new OperationCanceledException("新联机批次优先", ct);
                return Task.CompletedTask;
            }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual("success", receipt.Status);
            Assert.True(checks >= 3);
            var run = Assert.Single(host.Runs.List());
            Assert.True(run.StopRequested);
            Assert.Equal(WorkflowRunState.Cancelled, run.State);
            Assert.False(run.OnlineHoeingGateParked);
            Assert.Empty(boundary.Nodes);
            Assert.False(host.IsDriving(run.WorkflowId));
            Assert.True((await host.QueryRoomOrchestrationWorkflowAsync(run.RunId, launch.IntentId, CancellationToken.None))!.StopRequested);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task SameRequestBindsOneRealRunAndTracksBothNodes()
    {
        var boundary = new Boundary(); var host = Host(boundary);
        try
        {
            var batch = Batch(Seed(host));
            var results = await Task.WhenAll(host.StartCompletionWorkflowAsync(batch, CancellationToken.None),
                host.StartCompletionWorkflowAsync(batch, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(results, result => Assert.Equal("success", result.Status));
            Assert.Equal(results[0].JobId, results[1].JobId);
            var run = Assert.Single(host.Runs.List());
            Assert.Equal(run.RunId, results[0].JobId);
            Assert.Equal(batch.PolicyRequestKey, Assert.Single(run.Handoffs).IntentKey);
            Assert.Equal(3, run.StopAuthority!.Version);
            Assert.Equal(batch.CompletionIntentTimestamp, run.StopAuthority.IntentTimestamp);
            await boundary.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False((await host.QueryCompletionWorkflowAsync(batch, CancellationToken.None))!.ExecutionExitConfirmed);
            boundary.FirstExit.TrySetResult();
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False((await host.QueryCompletionWorkflowAsync(batch, CancellationToken.None))!.ExecutionExitConfirmed);
            boundary.SecondExit.TrySetResult();
            BgiTaskQueueStatus? status = null;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            do
            {
                status = await host.QueryCompletionWorkflowAsync(batch, budget.Token);
                if (!status!.ExecutionExitConfirmed) await Task.Delay(10, budget.Token);
            } while (!status!.ExecutionExitConfirmed);
            Assert.Equal("completed", status.Status);
            Assert.Equal(new[] { "first", "second" }, boundary.Nodes.ToArray());
            var restored = OnlineHoeingBatch.Restore(batch.CaptureRecovery());
            Assert.Equal(run.RunId, restored.PolicyExecution!.WorkflowRunId);
            var replay = await host.StartCompletionWorkflowAsync(restored, CancellationToken.None);
            Assert.Equal(run.RunId, replay.JobId); Assert.Single(host.Runs.List());
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task NodeStartDoesNotRunEarlierNodeAndStopAddressesEntireRun()
    {
        var boundary = new Boundary(); var host = Host(boundary);
        try
        {
            var batch = Batch(Seed(host), "node");
            var accepted = await host.StartCompletionWorkflowAsync(batch, CancellationToken.None);
            Assert.Equal("success", accepted.Status);
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());
            var execution = batch.PolicyExecution!;
            Assert.Equal(accepted.JobId, execution.WorkflowRunId);
            Assert.True(await host.CancelCompletionWorkflowAsync(execution).WaitAsync(TimeSpan.FromSeconds(20)));
            var run = host.Runs.Load(execution.WorkflowRunId!);
            Assert.True(run!.StopRequested);
            Assert.Equal(WorkflowRunState.Cancelled, run.State);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task StoppedCompletionRecoversRegisteredWorkflowBeforeItsRunIdWasCheckpointed()
    {
        var boundary = new Boundary();
        var host = Host(boundary);
        try
        {
            var original = Batch(Seed(host), "node");
            var checkpoint = original.CaptureRecovery();
            var started = await host.StartCompletionWorkflowAsync(original, CancellationToken.None);
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stopped = OnlineHoeingBatch.Restore(checkpoint);
            stopped.Cancel();
            Assert.Null(stopped.PolicyExecution);
            stopped.ConfigurePolicyCancellation(host.CancelCompletionWorkflowAsync);
            host.RecoverCancelledCompletionWorkflow(stopped);
            Assert.True(await stopped.WaitPolicyCancellationAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(started.JobId, stopped.PolicyExecution!.WorkflowRunId);
            var run = Assert.Single(host.Runs.List());
            Assert.Equal(stopped.PolicyRequestKey, Assert.Single(run.Handoffs).IntentKey);
            Assert.Equal(WorkflowRunState.Cancelled, run.State);
            Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());
            stopped.MarkSettled();
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task CrashAfterCreateContinuesSameUnexecutedRecord()
    {
        var boundary = new Boundary(); var host = Host(boundary);
        try
        {
            var snapshot = Seed(host); var batch = Batch(snapshot, "node");
            host.EnsureRecovered();
            var run = host.Runs.CreateRun(snapshot.Document.WorkflowId!, snapshot.Revision,
                handoff: new HandoffIdentity { IntentKey = batch.PolicyRequestKey, ExecutionId = batch.BatchId,
                    StepId = "post-hoeing", Mode = StartupHandoffModes.Start },
                stopAuthority: new("41:410", 3, batch.PolicyRequestKey, batch.CompletionIntentTimestamp,
                    System.Diagnostics.Stopwatch.Frequency),
                initialCursor: TaskCenterHost.ResolveCompletionWorkflowCursor(batch.Policy!, snapshot));
            run.State = WorkflowRunState.Interrupted; host.Runs.Update(run);
            var accepted = await host.StartCompletionWorkflowAsync(batch, CancellationToken.None);
            Assert.Equal(run.RunId, accepted.JobId);
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(host.Runs.List()); Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task RetryableRegistrationReentersAdmissionAndDrivesSameRunExactlyOnce()
    {
        var boundary = new Boundary(); var race = new RegistrationRace(); var host = Host(boundary, race.Seams);
        try
        {
            var batch = Batch(Seed(host), "node");
            var rejected = await RejectFirstRegistrationAsync(host, boundary, batch, race);
            var original = host.Runs.Load(rejected.RunBinding!)!;
            race.ReleaseOccupancy();

            // Query is the real completion observer reentry; competing observers must share the registration.
            var queries = await Task.WhenAll(host.QueryCompletionWorkflowAsync(batch, CancellationToken.None),
                host.QueryCompletionWorkflowAsync(batch, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5));
            await boundary.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(queries, status =>
            {
                Assert.Equal(original.RunId, status!.TaskHandle);
                Assert.False(status.ExecutionExitConfirmed);
            });
            var accepted = Registration(race);
            Assert.Equal(rejected.RequestIdentity, accepted.RequestIdentity);
            Assert.Equal(rejected.RunBinding, accepted.RunBinding);
            Assert.Equal(rejected.WireSubmitKey, accepted.WireSubmitKey);
            Assert.Equal(rejected.RetryWindowDeadlineUtc, accepted.RetryWindowDeadlineUtc);
            Assert.Equal(1, accepted.LastSendSeq);
            Assert.Equal(2, race.OccupyChecks);
            Assert.Equal(original.StopAuthority, host.Runs.Load(original.RunId)!.StopAuthority);
            Assert.Equal(original.RunId, Assert.Single(host.Runs.List()).RunId);
            Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());

            boundary.SecondExit.TrySetResult();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            BgiTaskQueueStatus? terminal;
            do
            {
                terminal = await host.QueryCompletionWorkflowAsync(batch, budget.Token);
                if (!terminal!.ExecutionExitConfirmed) await Task.Delay(10, budget.Token);
            } while (!terminal!.ExecutionExitConfirmed);
            Assert.Equal("completed", terminal.Status);
            Assert.Equal(original.RunId, terminal.TaskHandle);
            await host.QueryCompletionWorkflowAsync(batch, budget.Token);
            Assert.Equal(1, Registration(race).LastSendSeq);
            Assert.Equal(new[] { "second" }, boundary.Nodes.ToArray());
            Assert.Single(host.Runs.List());
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryableRegistrationDoesNotRestartAfterBatchOrRunStop(bool stopRun)
    {
        var boundary = new Boundary(); var race = new RegistrationRace(); var host = Host(boundary, race.Seams);
        try
        {
            var batch = Batch(Seed(host), "node");
            var rejected = await RejectFirstRegistrationAsync(host, boundary, batch, race);
            var original = host.Runs.Load(rejected.RunBinding!)!;
            if (stopRun)
            {
                await host.RequestRunActionAsync(original.RunId, WorkflowRunAction.Stop).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.True(host.Runs.Load(original.RunId)!.StopRequested);
            }
            else batch.Cancel();
            race.ReleaseOccupancy();

            for (var i = 0; i < 2; i++)
                if (stopRun) await host.QueryCompletionWorkflowAsync(batch, CancellationToken.None);
                else await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => host.QueryCompletionWorkflowAsync(batch, CancellationToken.None));
            var retained = Registration(race);
            Assert.Equal(rejected.RequestIdentity, retained.RequestIdentity);
            Assert.Equal(rejected.RetryWindowDeadlineUtc, retained.RetryWindowDeadlineUtc);
            Assert.Equal(0, retained.LastSendSeq);
            Assert.Equal(1, race.OccupyChecks);
            Assert.Equal(original.StopAuthority, host.Runs.Load(original.RunId)!.StopAuthority);
            Assert.Single(host.Runs.List()); Assert.Empty(boundary.Nodes);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task RetryableRegistrationWindowExpiryCannotStartOrAllocateAnotherRun()
    {
        var boundary = new Boundary(); var race = new RegistrationRace(); var host = Host(boundary, race.Seams);
        try
        {
            var batch = Batch(Seed(host), "node");
            var rejected = await RejectFirstRegistrationAsync(host, boundary, batch, race);
            var original = host.Runs.Load(rejected.RunBinding!)!;
            race.ReleaseOccupancy();
            race.AdvancePast(rejected.RetryWindowDeadlineUtc!.Value);

            var status = await host.QueryCompletionWorkflowAsync(batch, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(status!.ExecutionExitConfirmed);
            Assert.True(status.Cancelled);
            var expired = Registration(race);
            Assert.Equal(OperationRequestState.TerminalRejected, expired.RequestState);
            Assert.Equal("retry_window_expired", expired.LastPrecheckResult!.ReasonCode);
            Assert.Equal(rejected.RequestIdentity, expired.RequestIdentity);
            Assert.Equal(rejected.RetryWindowDeadlineUtc, expired.RetryWindowDeadlineUtc);
            Assert.Equal(0, expired.LastSendSeq);
            await host.QueryCompletionWorkflowAsync(batch, CancellationToken.None);
            await host.StartCompletionWorkflowAsync(batch, CancellationToken.None);
            Assert.Equal(original.RunId, Assert.Single(host.Runs.List()).RunId);
            Assert.Equal(original.StopAuthority, host.Runs.Load(original.RunId)!.StopAuthority);
            Assert.Equal(0, Registration(race).LastSendSeq);
            Assert.Empty(boundary.Nodes);
        }
        finally { boundary.FirstExit.TrySetResult(); boundary.SecondExit.TrySetResult(); await host.ShutdownAsync(); }
    }

    [Fact]
    public async Task StoppedBatchCannotRegisterAutomaticSuccessor()
    {
        var boundary = new Boundary(); var host = Host(boundary);
        try
        {
            var batch = Batch(Seed(host)); batch.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.StartCompletionWorkflowAsync(batch, CancellationToken.None));
            Assert.Empty(host.Runs.List()); Assert.Empty(boundary.Nodes);
        }
        finally { await host.ShutdownAsync(); }
    }
}
