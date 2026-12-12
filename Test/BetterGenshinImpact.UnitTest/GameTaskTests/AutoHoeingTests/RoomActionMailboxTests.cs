using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoOnline;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

[Collection("TaskTakeoverIncident")]
public sealed class RoomActionMailboxTests
{
    [Theory]
    [InlineData(0, 1, false, false)] // 后面还有一行同名上线
    [InlineData(1, 0, false, false)] // 本行还要重复
    [InlineData(1, 1, false, true)]  // 余下原行均不会执行
    [InlineData(1, 1, true, false)]  // 后续原行仍可能插入优先项目
    public async Task ConfiguredOnlineTaskSendsTargetAndNeverFallsBackWhenRejected(
        int row, int repeat, bool priorityEnabled, bool expectedFinal)
    {
        var group = new ScriptGroup();
        group.Projects.Add(TargetedOnline(2));
        group.Projects.Add(TargetedOnline(2));
        group.Projects.Add(new() { Type = "Shell", Status = "Disabled" });
        group.Projects.Add(new() { Type = "Shell", Status = "Enabled", RunNum = 0 });
        group.Projects.Add(new() { Type = "Shell", Status = "Enabled", SkipFlag = true });
        group.Config.PathingConfig.Enabled = true;
        group.Config.PathingConfig.PreExecutionPriorityConfig.Enabled = priorityEnabled;
        group.Config.PathingConfig.PreExecutionPriorityConfig.GroupNames = "优先组";
        ScriptGroup.ResetGroupInfo(group);
        var job = Guid.NewGuid();
        var workflowRun = Guid.NewGuid();
        const string key = "hoeing.v2/room-a/42";
        using var scope = ExecutionScope.Start(new JobDescriptor(JobKind.Group, "targeted-online", JobSource.Ext,
            IdempotencyKey: key, JobId: job, WorkflowRunId: workflowRun));
        using var actions = ConfigurationGroupRoomActions.Begin(scope, "targeted-online", 0, false);
        using var step = ScriptService.EnterRoomActionStep(actions, group.Projects, row, repeat, preExecution: false);
        var generation = NotifyOnlineTask.CurrentGeneration;
        var signal = await PeekAndRejectAsync(group.Projects[row]);

        Assert.Equal("switchOnline", signal.Value<string>("kind"));
        Assert.Equal("房间 B", signal.Value<string>("targetRoomName"));
        Assert.Equal(JTokenType.Boolean, signal["isFinalGroupStep"]?.Type);
        Assert.Equal(expectedFinal, signal.Value<bool>("isFinalGroupStep"));
        Assert.Equal(job.ToString("N"), signal.Value<string>("jobId"));
        Assert.Equal(workflowRun.ToString("N"), signal.Value<string>("workflowRunId"));
        Assert.Equal(key, signal.Value<string>("submissionKey"));
        Assert.Equal(scope.StopVersion, (long?)signal["stopVersion"]);
        Assert.Equal(JobRegistry.CurrentEpoch.ProcessId, (int?)signal["bgiEpoch"]?["processId"]);
        Assert.Equal(JobRegistry.CurrentEpoch.StartTicksUtc, (long?)signal["bgiEpoch"]?["startTicksUtc"]);
        Assert.Equal(generation, NotifyOnlineTask.CurrentGeneration);
    }

    [Fact]
    public async Task NestedGroupsLastRowIsNotTheEndOfTheRootOneDragonJob()
    {
        var job = Guid.NewGuid();
        const string key = "hoeing.v2/room-a/43";
        using var root = ExecutionScope.Start(new JobDescriptor(JobKind.OneDragon, "dragon", JobSource.Ext,
            IdempotencyKey: key, JobId: job));
        using var actions = ConfigurationGroupRoomActions.Begin(root, "nested-group", 0, false);
        ScriptGroupProject[] projects = [TargetedOnline()];
        using var step = ScriptService.EnterRoomActionStep(actions, projects, 0, 0, preExecution: false);
        var signal = await PeekAndRejectAsync(projects[0]);
        Assert.False(signal.Value<bool?>("isFinalGroupStep"));
        Assert.Equal(job.ToString("N"), signal.Value<string>("jobId"));
        Assert.Equal(key, signal.Value<string>("submissionKey"));
    }

    [Fact]
    public async Task PriorityInsertionCannotBorrowTheFinalRowEvenWithTheSameTaskName()
    {
        using var scope = ExecutionScope.Start(new JobDescriptor(JobKind.Group, "priority", JobSource.Ui));
        using var actions = ConfigurationGroupRoomActions.Begin(scope, "priority", 0, false);
        ScriptGroupProject[] projects = [TargetedOnline()];
        using (var inserted = ScriptService.EnterRoomActionStep(actions, projects, 0, 0, preExecution: true))
        {
            Assert.Null(inserted);
            await Assert.ThrowsAsync<RoomActionHandoffException>(() =>
                new NotifyOnlineTask(projects[0].SoloTaskSettingsObject).Start(CancellationToken.None));
        }

        using var original = ScriptService.EnterRoomActionStep(actions, projects, 0, 0, preExecution: false);
        var signal = await PeekAndRejectAsync(projects[0]);
        Assert.True(signal.Value<bool>("isFinalGroupStep"));
        Assert.Equal(JTokenType.Null, signal["submissionKey"]?.Type);
        Assert.Equal(JTokenType.Null, signal["jobId"]?.Type);
    }

    [Fact]
    public async Task FinalSwitchDoesNotMarkOnlineHandoffAndUntargetedOnlineUsesLegacyRoute()
    {
        var change = ScriptGroupProject.BuildSoloTaskProject(SwitchAssistantRoomTask.TaskName);
        change.SoloTaskSettingsObject = new() { [SwitchAssistantRoomTask.TargetRoomName] = "房间 B" };
        var online = ScriptGroupProject.BuildSoloTaskProject(NotifyOnlineTask.TaskName);
        ScriptGroupProject[] projects = [online, change];
        using var scope = ExecutionScope.Start(new JobDescriptor(JobKind.Group, "legacy", JobSource.Ui));
        using var actions = ConfigurationGroupRoomActions.Begin(scope, "legacy", 1, false);
        using (var initial = ScriptService.EnterRoomActionStep(actions, projects, 0, 0, preExecution: false))
            Assert.Null(ConfigurationGroupRoomActions.TrySendOnlineAsync(null, CancellationToken.None));

        using var step = ScriptService.EnterRoomActionStep(actions, projects, 1, 0, preExecution: false);
        var signal = await PeekAndRejectAsync(change);
        Assert.Equal("switch", signal.Value<string>("kind"));
        Assert.False(signal.Value<bool?>("isFinalGroupStep"));
    }

    private static ScriptGroupProject TargetedOnline(int repeats = 1)
    {
        var project = ScriptGroupProject.BuildSoloTaskProject(NotifyOnlineTask.TaskName);
        project.RunNum = repeats;
        project.SoloTaskSettingsObject = new() { [SwitchAssistantRoomTask.TargetRoomName] = "房间 B" };
        return project;
    }

    private static async Task<JObject> PeekAndRejectAsync(ScriptGroupProject project)
    {
        using var lifetime = new CancellationTokenSource();
        var peer = Guid.NewGuid();
        var peek = InstanceIpcEnvelope.Request(ExternalInterfaceOperations.RoomActionPeek);
        try
        {
            Assert.Equal(JTokenType.Null, ExternalInterfaceSession.HandleRoomAction(peek, peer, lifetime.Token).Data?["signal"]?.Type);
            var task = SoloTaskRegistry.CreateTask(project.Name, null, project.SoloTaskSettingsObject)!;
            var execution = task.Start(CancellationToken.None);
            var response = ExternalInterfaceSession.HandleRoomAction(peek, peer, lifetime.Token);
            var signal = Assert.IsType<JObject>(response.Data?["signal"]);
            var ack = InstanceIpcEnvelope.Request(ExternalInterfaceOperations.RoomActionAck,
                new { id = signal.Value<string>("id"), accepted = false });
            Assert.True(ExternalInterfaceSession.HandleRoomAction(ack, peer, lifetime.Token).Success);
            await Assert.ThrowsAsync<RoomActionHandoffException>(() => execution);
            return signal;
        }
        finally
        {
            lifetime.Cancel();
        }
    }

    [Fact]
    public void OrdinaryOnlineSignalCapturesSourceIdentityAndOriginalStopVersion()
    {
        var job = Guid.NewGuid();
        var run = Guid.NewGuid();
        var triggered = DateTime.UtcNow;
        NotifyOnlineTask.Signal signal;
        using (var scope = ExecutionScope.Start(new JobDescriptor(JobKind.Group, "online-source", JobSource.Ext,
            IdempotencyKey: "room-orchestration/test", JobId: job, WorkflowRunId: run)))
        {
            signal = NotifyOnlineTask.CreateSignal(11, triggered, scope);
            Assert.Equal(scope.StopVersion, signal.StopVersion);
        }
        Assert.Equal(job, signal.JobId);
        Assert.Equal(run, signal.WorkflowRunId);
        Assert.Equal("room-orchestration/test", signal.SubmissionKey);
        Assert.Equal(11, signal.Generation);
        Assert.Equal(triggered, signal.TriggeredAt);
        var ordinary = NotifyOnlineTask.CreateSignal(12, triggered, null);
        Assert.Null(ordinary.JobId);
        Assert.Null(ordinary.WorkflowRunId);
        Assert.Null(ordinary.SubmissionKey);
        Assert.Null(ordinary.StopVersion);
    }

    [Fact]
    public void OnlySingleSwitchBeforeAnotherWorkflowDragonItemCanBeSkipped()
    {
        using var scope = ExecutionScope.Start(new JobDescriptor(JobKind.OneDragon, "dragon", JobSource.Ext,
            WorkflowRunId: Guid.NewGuid(), NodeId: "daily", Iteration: 0));
        var child = new JobDescriptor(JobKind.Group, "room", JobSource.OneDragonInternal);
        var change = new ScriptGroupProject { Type = "SoloTask", Name = SwitchAssistantRoomTask.TaskName, Status = "Enabled", RunNum = 1 };
        scope.SetDragonNode("switch", "local");
        Assert.True(ScriptService.IsPreparatoryRoomSwitch(scope, child, [change]));
        Assert.False(ScriptService.IsPreparatoryRoomSwitch(scope, child, [change, TargetedOnline()]));
        Assert.False(ScriptService.IsPreparatoryRoomSwitch(scope, child, [TargetedOnline()]));
        Assert.False(ScriptService.IsPreparatoryRoomSwitch(scope, null, [change]));
        scope.SetDragonNode("switch");
        Assert.False(ScriptService.IsPreparatoryRoomSwitch(scope, child, [change]));
    }

    [Fact]
    public async Task PreparatorySwitchKeepsOriginalRequestPastFiveSecondsAndHonorsStop()
    {
        using var peer = new CancellationTokenSource();
        var id = Guid.NewGuid();
        Assert.True(RoomActionMailbox.TryPeek(id, peer.Token, out _));
        try
        {
            using var scope = ExecutionScope.Start(new JobDescriptor(JobKind.OneDragon, "dragon", JobSource.Ext));
            using var actions = ConfigurationGroupRoomActions.Begin(scope, "room", 0, false, preparatorySwitch: true);
            using var step = actions.EnterStep(SwitchAssistantRoomTask.TaskName, 0, 0);
            var request = ConfigurationGroupRoomActions.SwitchAsync("B", scope.Token);
            Assert.True(RoomActionMailbox.TryPeek(id, peer.Token, out var first));
            Assert.NotNull(first);
            await Task.Delay(5200);
            Assert.True(RoomActionMailbox.TryPeek(id, peer.Token, out var pending));
            Assert.Equal(first, pending);
            Assert.True(RoomActionMailbox.Acknowledge(id, first.Id, true));
            await request;
            using var next = actions.EnterStep(SwitchAssistantRoomTask.TaskName, 1, 0);
            var second = ConfigurationGroupRoomActions.SwitchAsync("C", scope.Token);
            Assert.True(RoomActionMailbox.TryPeek(id, peer.Token, out var last));
            Assert.NotNull(last);
            ExecutionScope.StopActive(manual: true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            Assert.False(RoomActionMailbox.Acknowledge(id, last.Id, true));
            Assert.Equal(TaskRunResult.Cancelled, scope.Result);
        }
        finally
        {
            peer.Cancel();
        }
    }

    [Fact]
    public async Task MissingSwitchReceiptSkipsOnlyThePreparationAndRejectsLateAck()
    {
        using var peer = new CancellationTokenSource();
        var id = Guid.NewGuid();
        Assert.True(RoomActionMailbox.TryPeek(id, peer.Token, out _));
        try
        {
            using var scope = ExecutionScope.Start(new JobDescriptor(JobKind.OneDragon, "dragon", JobSource.Ext));
            using var actions = ConfigurationGroupRoomActions.Begin(scope, "room", 0, false, preparatorySwitch: true);
            using var step = actions.EnterStep(SwitchAssistantRoomTask.TaskName, 0, 0);
            using var channel = OneDragonItemResultChannel.OpenScoped();
            var request = ConfigurationGroupRoomActions.SwitchAsync("B", scope.Token);
            Assert.True(RoomActionMailbox.TryPeek(id, peer.Token, out var offered));
            Assert.NotNull(offered);
            var error = await Assert.ThrowsAsync<RoomActionHandoffException>(() => request);
            Assert.False(RoomActionMailbox.Acknowledge(id, offered.Id, true));
            Assert.False(ScriptService.TrySkipSwitchTimeout(scope, null, error));
            Assert.False(ScriptService.TrySkipSwitchTimeout(scope, channel, new RoomActionHandoffException("拒绝")));
            Assert.True(ScriptService.TrySkipSwitchTimeout(scope, channel, error));
            Assert.Equal(OneDragonItemOutcome.SkippedNormal, channel.Outcome);
            Assert.Contains("超时", channel.Reason);
            scope.Observe(TaskRunResult.Skipped);
            scope.Observe(TaskRunResult.Ran);
            Assert.True(BetterGenshinImpact.Service.OneDragon.OneDragonRootResultRule.ShouldRunTail(scope.Result));
            scope.Observe(TaskRunResult.Failed);
            Assert.False(BetterGenshinImpact.Service.OneDragon.OneDragonRootResultRule.ShouldRunTail(scope.Result));
        }
        finally
        {
            peer.Cancel();
        }
    }

    [Fact]
    public async Task OnlyOriginalIpcPeerCanReceiveAndContinueTheChain()
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var run = Guid.NewGuid();
        var stop = ExecutionScope.StopVersionNow;
        Assert.True(RoomActionMailbox.TryPeek(a, first.Token, out var empty));
        Assert.Null(empty);
        var change = new RoomActionMailbox.Signal(Guid.NewGuid(), run, "switch", "房间 B", stop);
        var pending = RoomActionMailbox.Post(change, null, CancellationToken.None);
        Assert.False(RoomActionMailbox.TryPeek(b, second.Token, out _));
        Assert.False(RoomActionMailbox.Acknowledge(b, change.Id, true));
        Assert.True(RoomActionMailbox.TryPeek(a, first.Token, out var offered));
        Assert.Equal(change, offered);
        Assert.True(RoomActionMailbox.Acknowledge(a, change.Id, true));
        Assert.True(RoomActionMailbox.Acknowledge(a, change.Id, true));
        Assert.Equal(a, (await RoomActionMailbox.WaitAsync(pending)).PeerId);
        first.Cancel();
        Assert.True(RoomActionMailbox.TryPeek(b, second.Token, out var next));
        Assert.Null(next);
        var online = new RoomActionMailbox.Signal(Guid.NewGuid(), run, "online", null, stop);
        Assert.False(online.IsFinalGroupStep);
        var rejected = RoomActionMailbox.Post(online, a, CancellationToken.None);
        Assert.False((await RoomActionMailbox.WaitAsync(rejected)).Accepted);
        Assert.True(RoomActionMailbox.TryPeek(b, second.Token, out next));
        Assert.Null(next);
        second.Cancel();
    }
}
