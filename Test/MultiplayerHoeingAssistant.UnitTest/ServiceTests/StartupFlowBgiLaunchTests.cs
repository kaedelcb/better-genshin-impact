using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

/// <summary>启动方式只消费当前模式参数；借助假进程、目录和命令执行器验证零误启动、重启闭环和移交事实。</summary>
public sealed class StartupFlowBgiLaunchTests
{
    private readonly List<(string Command, Dictionary<string, object>? Parameters)> _commands = [];
    private readonly List<(string StepId, NodeRunState State, string? Note)> _reports = [];
    private readonly List<StartupHandoffRequest> _handoffs = [];
    private readonly List<string> _events = [];
    private bool? _processRunning;
    private bool? _processAfterKill = false;
    private int _processReads;
    private CommandResult _killResult = new() { Status = "success", Message = "已退出" };
    private CommandResult _startResult = new() { Status = "success", Message = "已提交启动请求" };
    private StartupHandoffResult _handoffResult = StartupHandoffResult.Accepted("fixture-run", "受理不等于执行成功");
    private CompletionTargetCatalog _catalog = new([], null, ConfigGroups: ["组 A"], OneClickConfigs: ["龙 B"]);

    private StartupFlowRunner Runner(Func<StartupSourceIntent, bool, CancellationToken, Task<WorkflowStopAuthorityRecord?>>? authorityProvider = null,
        Action? beforeKillReturns = null, Action? beforeCatalogReturns = null)
    {
        var runner = new StartupFlowRunner((command, parameters) =>
        {
            _commands.Add((command, parameters));
            _events.Add(command);
            if (command == "kill_bgi")
            {
                _processRunning = _processAfterKill;
                beforeKillReturns?.Invoke();
                return Task.FromResult(_killResult);
            }
            return Task.FromResult(_startResult);
        }, (request, _) =>
        {
            _handoffs.Add(request);
            return Task.FromResult(_handoffResult);
        }, _ => { }, (_, _) => Task.FromResult((true, "fixture")), _ => { }, () => null, _ => { },
            sourceAuthorityProvider: authorityProvider,
            bgiCatalogProvider: _ =>
            {
                _events.Add("catalog");
                beforeCatalogReturns?.Invoke();
                return Task.FromResult(_catalog);
            },
            bgiProcessPresenceProbe: () => { _processReads++; return _processRunning; });
        runner.NodeStateSink = (step, state, note) => _reports.Add((step.Id, state, note));
        return runner;
    }

    private static StartupStep Start(string mode, string name = "") => new()
    {
        Kind = StartupStepKinds.StartBgi,
        BgiLaunchMode = mode,
        TaskName = name,
        TaskCenterFlowId = "fixture-plan",
        // Stale mode-specific fields must not change the active mode's execution.
        Arguments = "startOneDragon wrong",
        TaskCenterHandoffMode = StartupHandoffModes.ArmTrigger,
    };

    private static StartupStep Workflow() => Start(StartupBgiLaunchModes.Workflow, "保存的显示名称");
    private static StartupStep Wait() => new() { Kind = StartupStepKinds.Wait, WaitSeconds = 0 };
    private (string StepId, NodeRunState State, string? Note) LastReport(StartupStep step)
        => _reports.Last(r => r.StepId == step.Id);

    [Fact]
    public async Task OldJsonWithoutModeRetainsCustomArgumentsAndNewNodeDefaultsToNormal()
    {
        const string json = """{"kind":"startBgi","arguments":"--startGroups \"组 A\"","killBeforeStart":false}""";
        var step = JsonSerializer.Deserialize<StartupStep>(json)!;
        Assert.Equal(StartupBgiLaunchModes.Arguments, step.BgiLaunchMode);
        Assert.Equal(StartupBgiLaunchModes.Normal, StartupStepKinds.Create(StartupStepKinds.StartBgi).BgiLaunchMode);
        Assert.False(step.IsTaskCenterHandoff);

        await Runner().RunAsync([step], default);

        var command = Assert.Single(_commands);
        Assert.Equal("start_bgi", command.Command);
        Assert.Equal("--startGroups \"组 A\"", command.Parameters!["args"]);
        Assert.False(command.Parameters.ContainsKey("requireFreshStart"));
        Assert.Equal(NodeRunState.Success, LastReport(step).State);
    }

    [Theory]
    [InlineData(StartupBgiLaunchModes.Normal)]
    [InlineData(StartupBgiLaunchModes.Arguments)]
    [InlineData(StartupBgiLaunchModes.Group)]
    [InlineData(StartupBgiLaunchModes.OneDragon)]
    [InlineData(StartupBgiLaunchModes.Workflow)]
    public void JsonRoundTripRetainsSelectedModeAndInactiveFields(string mode)
    {
        var step = Start(mode, "原名称");
        step.KillBeforeStart = true;
        var json = JsonSerializer.Serialize(step);
        var saved = JsonSerializer.Deserialize<StartupStep>(json)!;
        Assert.Equal(mode, saved.BgiLaunchMode);
        Assert.Equal(step.Arguments, saved.Arguments);
        Assert.Equal(step.TaskName, saved.TaskName);
        Assert.Equal(step.TaskCenterFlowId, saved.TaskCenterFlowId);
        Assert.True(saved.KillBeforeStart);
        Assert.Equal(mode == StartupBgiLaunchModes.Workflow, saved.IsTaskCenterHandoff);
        Assert.DoesNotContain("IsTaskCenterHandoff", json);
    }

    [Theory]
    [InlineData(StartupBgiLaunchModes.Normal, false)]
    [InlineData(StartupBgiLaunchModes.Normal, true)]
    [InlineData(StartupBgiLaunchModes.Arguments, false)]
    [InlineData(StartupBgiLaunchModes.Arguments, true)]
    public async Task NormalAndCustomArgumentsKeepTheManualRestartOption(string mode, bool restart)
    {
        _processRunning = true;
        var step = Start(mode, "未选中的任务");
        step.KillBeforeStart = restart;
        await Runner().RunAsync([step], default);
        Assert.Equal(restart ? new[] { "kill_bgi", "start_bgi" } : new[] { "start_bgi" }, _events);
        var parameters = _commands.Last().Parameters;
        if (mode == StartupBgiLaunchModes.Arguments)
            Assert.Equal(step.Arguments, parameters!["args"]);
        else
            Assert.Null(parameters?.GetValueOrDefault("args"));
        Assert.Equal(restart, parameters?.ContainsKey("requireFreshStart") == true);
        Assert.Empty(_handoffs);
        Assert.Equal(NodeRunState.Success, LastReport(step).State);
    }

    [Theory]
    [InlineData(StartupBgiLaunchModes.Group, "组 A", "--startGroups \"组 A\"")]
    [InlineData(StartupBgiLaunchModes.OneDragon, "龙 B", "startOneDragon \"龙 B\"")]
    public async Task NamedTaskModesAlwaysRestartRunningBgiAfterValidatingExactName(string mode, string name, string args)
    {
        _processRunning = true;
        var step = Start(mode, name);
        step.KillBeforeStart = false;
        await Runner().RunAsync([step], default);

        Assert.Equal(new[] { "catalog", "kill_bgi", "start_bgi" }, _events);
        Assert.Equal(args, _commands.Last().Parameters!["args"]);
        Assert.True(Assert.IsType<bool>(_commands.Last().Parameters!["requireFreshStart"]));
        Assert.Equal(NodeRunState.Success, LastReport(step).State);
        Assert.False(step.KillBeforeStart); // Runner enforces mode semantics without editing persisted data.
        Assert.Equal("startOneDragon wrong", step.Arguments);
        Assert.Empty(_handoffs);
    }

    [Fact]
    public async Task EditingDuringDirectoryReadCannotChangeTaskAlreadySelectedForExecution()
    {
        _processRunning = true;
        var step = Start(StartupBgiLaunchModes.Group, "组 A");
        var runner = Runner(beforeCatalogReturns: () =>
        {
            step.BgiLaunchMode = StartupBgiLaunchModes.Workflow;
            step.TaskName = "另一名称";
        });
        await runner.RunAsync([step], default);
        Assert.Equal(new[] { "catalog", "kill_bgi", "start_bgi" }, _events);
        Assert.Equal("--startGroups \"组 A\"", _commands.Last().Parameters!["args"]);
        Assert.Equal(NodeRunState.Success, LastReport(step).State);
        Assert.Empty(_handoffs);
    }

    [Theory]
    [InlineData(StartupBgiLaunchModes.Group, "--startGroups")]
    [InlineData(StartupBgiLaunchModes.OneDragon, "startOneDragon")]
    public async Task NamedTaskColdStartDoesNotRequireIpcAndKeepsSingleQuotedName(string mode, string verb)
    {
        _processRunning = false;
        var step = Start(mode, "任务 \"A\"\\");
        await Runner(beforeCatalogReturns: () => throw new InvalidOperationException("冷启动不应读取目录"))
            .RunAsync([step], default);

        Assert.Equal(new[] { "start_bgi" }, _events);
        // A literal quote and trailing backslash must not split the selected name or swallow the closing quote.
        Assert.Equal(verb + " \"任务 \\\"A\\\"\\\\\"", Assert.Single(_commands).Parameters!["args"]);
        Assert.Equal(NodeRunState.Success, LastReport(step).State);
    }

    [Theory]
    [InlineData(StartupBgiLaunchModes.Group, "")]
    [InlineData(StartupBgiLaunchModes.OneDragon, "  ")]
    [InlineData(StartupBgiLaunchModes.Group, " 组 A")]
    [InlineData(StartupBgiLaunchModes.OneDragon, "--instance-name")]
    [InlineData(StartupBgiLaunchModes.Workflow, "保存的失效名称")]
    [InlineData("", "旧参数")]
    [InlineData(null, "旧参数")]
    [InlineData("future-mode", "旧参数")]
    public async Task InvalidActiveSelectionIsRejectedBeforeEvenCheckingSourceAuthority(string? mode, string name)
    {
        _processRunning = true;
        var step = Start(mode!, name);
        step.TaskCenterFlowId = " ";
        step.KillBeforeStart = true;
        var frozen = new WorkflowStopAuthorityRecord("42:99", 7, "fixture", 123, System.Diagnostics.Stopwatch.Frequency);
        var authorityReads = 0;
        await Runner((_, _, _) => { authorityReads++; return Task.FromResult<WorkflowStopAuthorityRecord?>(frozen); })
            .RunAsync([step], default, sourceIntent: StartupSourceIntent.Inherit(frozen));

        Assert.Equal(NodeRunState.Failed, LastReport(step).State);
        Assert.Equal(0, authorityReads);
        Assert.Equal(0, _processReads);
        Assert.Empty(_events);
        Assert.Empty(_handoffs);
    }

    [Theory]
    [InlineData(StartupBgiLaunchModes.Group, "龙 B")]
    [InlineData(StartupBgiLaunchModes.OneDragon, "组 A")]
    [InlineData(StartupBgiLaunchModes.Group, "组 a")]
    public async Task MissingNamedTaskInLiveCatalogCannotKillOrLaunchBgi(string mode, string name)
    {
        _processRunning = true;
        var step = Start(mode, name);
        var next = Workflow();
        await Runner().RunAsync([step, next], default);

        Assert.Equal(new[] { "catalog" }, _events);
        Assert.Equal(NodeRunState.Failed, LastReport(step).State);
        Assert.Contains("已不存在", LastReport(step).Note);
        Assert.Single(_handoffs); // No task request was sent, so no false mixed-usage fact.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningBgiWithUnavailableOrPartialCatalogIsNotKilledBlindly(bool partial)
    {
        _processRunning = true;
        // Missing/partial lists cannot establish that the selected target is currently available.
        _catalog = partial ? new([], null, ConfigGroups: ["组 A"])
            : new([], null, "目录未就绪");
        var step = Start(StartupBgiLaunchModes.Group, "组 A");
        await Runner().RunAsync([step], default);
        Assert.Equal(new[] { "catalog" }, _events);
        Assert.Equal(NodeRunState.Failed, LastReport(step).State);
        Assert.Contains(partial ? "未能核对" : "目录未就绪", LastReport(step).Note);
    }

    [Fact]
    public async Task UnknownProcessPresenceDoesNotAssumeBgiIsStopped()
    {
        _processRunning = null;
        var step = Start(StartupBgiLaunchModes.Group, "组 A");
        await Runner().RunAsync([step], default);
        Assert.Empty(_events);
        Assert.Equal(NodeRunState.Failed, LastReport(step).State);
        Assert.Contains("未确认", LastReport(step).Note);
    }

    [Theory]
    [InlineData(StartupBgiLaunchModes.Group, "组 A")]
    [InlineData(StartupBgiLaunchModes.OneDragon, "龙 B")]
    [InlineData(StartupBgiLaunchModes.Normal, "")]
    [InlineData(StartupBgiLaunchModes.Arguments, "")]
    public async Task FailedKillDoesNotLaunchEvenIfTheProcessProbeNowSaysAbsent(string mode, string name)
    {
        _processRunning = true;
        _killResult = new() { Status = "failed", Message = "无法终止现有 BGI" };
        var step = Start(mode, name);
        step.KillBeforeStart = true;
        await Runner().RunAsync([step], default);

        Assert.Equal("kill_bgi", Assert.Single(_commands).Command);
        Assert.Equal(NodeRunState.Failed, LastReport(step).State);
        Assert.Contains("无法终止", LastReport(step).Note);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task SuccessfulKillReceiptWithRemainingOrUnknownProcessIsNotAConfirmedRestart(bool? remaining)
    {
        _processRunning = true;
        _processAfterKill = remaining;
        var step = Start(StartupBgiLaunchModes.Group, "组 A");
        await Runner().RunAsync([step], default);

        Assert.Equal("kill_bgi", Assert.Single(_commands).Command);
        Assert.Equal(NodeRunState.Failed, LastReport(step).State);
        Assert.Contains("未确认", LastReport(step).Note);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringNameCheckOrAfterKillNeverSendsStart(bool cancelAfterKill)
    {
        using var cts = new CancellationTokenSource();
        _processRunning = true;
        var step = Start(StartupBgiLaunchModes.Group, "组 A");
        var runner = Runner(beforeKillReturns: cancelAfterKill ? cts.Cancel : null,
            beforeCatalogReturns: cancelAfterKill ? null : cts.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync([step], cts.Token));
        Assert.Equal(cancelAfterKill ? new[] { "catalog", "kill_bgi" } : new[] { "catalog" }, _events);
        Assert.Equal(NodeRunState.Skipped, LastReport(step).State);
    }

    [Theory]
    [InlineData(StartupHandoffModes.Resume, false)]
    [InlineData(StartupHandoffModes.ArmTrigger, true)]
    [InlineData("old-unsupported-mode", false)]
    public async Task WorkflowModeUsesStableIdAndStartHandoffWithoutAnyDirectBgiAction(string staleMode, bool replay)
    {
        _processRunning = true;
        var step = Workflow();
        step.KillBeforeStart = true;
        step.TaskCenterHandoffMode = staleMode;
        step.ContinueAfterTaskCenterHandoff = true;
        if (replay) _handoffResult = StartupHandoffResult.AlreadyAccepted("fixture-run", "原受理事实");
        var stop = new StartupStep { Kind = StartupStepKinds.StopBgi };
        var inner = Wait();
        var branch = new StartupStep { Kind = StartupStepKinds.ManualConfirm, NodeType = "condition", TrueSteps = [step, inner] };
        await Runner().RunAsync([branch, stop], default);

        var request = Assert.Single(_handoffs);
        Assert.Equal(step.TaskCenterFlowId, request.WorkflowId);
        Assert.Equal(StartupHandoffModes.Start, request.Mode);
        Assert.Equal(step.Id, request.StepId);
        Assert.Equal("manual:" + request.ExecutionId, request.IntentKey);
        Assert.Empty(_events);
        Assert.Equal(0, _processReads);
        Assert.DoesNotContain(_reports, r => r.StepId == stop.Id || r.StepId == inner.Id);
        Assert.Contains("fixture-run", LastReport(step).Note);
        Assert.Single(_reports.Where(r => r.StepId == step.Id && r.State == NodeRunState.Success));
    }

    [Fact]
    public async Task WorkflowAfterRoomSwitchPreservesOriginalRoomIdentityAndStopAuthority()
    {
        var frozen = new WorkflowStopAuthorityRecord("42:99", 7, "fixture", 123, System.Diagnostics.Stopwatch.Frequency);
        var room = new StartupStep { Kind = StartupStepKinds.SwitchAssistantRoom, RoomProfileId = "fixture-room" };
        var plan = Workflow();
        const string identity = "confirmed-room-session";
        var roomSourceReads = 0;
        var runner = new StartupFlowRunner((_, _) => throw new InvalidOperationException("不得直接启停 BGI"),
            (request, _) => { _handoffs.Add(request); return Task.FromResult(_handoffResult); },
            _ => { }, (_, _) => Task.FromResult((true, "fixture")), _ => { }, () => null, _ => { },
            sourceAuthorityProvider: (_, _, _) => throw new InvalidOperationException("切房后不得按普通来源重新绑定 BGI"),
            switchRoom: async (profile, verify, ct) =>
            {
                Assert.Equal(new FlowRoomAction(room.RoomProfileId, null, false), profile);
                await verify(ct);
                return new(true, false, "目标房间已就绪", identity);
            }, roomIdentityCurrent: value => value == identity,
            roomSourceAuthorityProvider: (_, _, _) =>
            {
                roomSourceReads++;
                return Task.FromResult<WorkflowStopAuthorityRecord?>(frozen);
            });
        await runner.RunAsync([room, plan], default, sourceIntent: StartupSourceIntent.Inherit(frozen));

        var request = Assert.Single(_handoffs);
        Assert.Equal(identity, request.AssistantRoomIdentity);
        Assert.Equal(frozen, request.StopAuthority);
        Assert.Equal(StartupHandoffModes.Start, request.Mode);
        Assert.True(roomSourceReads > 0);
    }

    [Theory]
    [InlineData(HandoffReasonCodes.Unknown, "待核对")]
    [InlineData(HandoffReasonCodes.NotReady, "尚未继续")]
    [InlineData(HandoffReasonCodes.BgiBusy, HandoffReasonCodes.BgiBusy)]
    public async Task WorkflowPendingOrRejectedUsesHandoffFailureAndDoesNotRunSuccessor(string reason, string hint)
    {
        var step = Workflow();
        step.ContinueAfterTaskCenterHandoff = true;
        _handoffResult = reason == HandoffReasonCodes.BgiBusy
            ? StartupHandoffResult.Rejected(reason, "busy")
            : StartupHandoffResult.AlreadyAccepted("fixture-run", "pending") with { ReasonCode = reason };
        var stop = new StartupStep { Kind = StartupStepKinds.StopBgi };
        await Runner().RunAsync([step, stop], default);

        Assert.Single(_handoffs);
        Assert.Equal(NodeRunState.Failed, LastReport(step).State);
        Assert.Contains(hint, LastReport(step).Note);
        Assert.Single(_reports.Where(r => r.StepId == step.Id && r.State == NodeRunState.Failed));
        Assert.DoesNotContain(_reports, r => r.StepId == step.Id && r.State == NodeRunState.Success);
        Assert.DoesNotContain(_reports, r => r.StepId == stop.Id);
        Assert.Empty(_commands);
    }

    [Theory]
    [InlineData(StartupBgiLaunchModes.Group, "组 A", "success", null, false)]
    [InlineData(StartupBgiLaunchModes.OneDragon, "龙 B", "success", null, false)]
    [InlineData(StartupBgiLaunchModes.Group, "组 A", "failed", "result_unknown", false)]
    [InlineData(StartupBgiLaunchModes.OneDragon, "龙 B", "failed", "task_busy", true)]
    [InlineData(StartupBgiLaunchModes.Group, "组 A", "failed", "bgi_process_unknown", true)]
    [InlineData(StartupBgiLaunchModes.Normal, "", "success", null, true)]
    [InlineData(StartupBgiLaunchModes.Arguments, "", "success", null, false)]
    public async Task TaskCommitFactsUseTheActiveModeAndGuardSubsequentWorkflowHandoff(string mode, string name,
        string status, string? code, bool expectHandoff)
    {
        _processRunning = false;
        _startResult = new() { Status = status, ErrorCode = code, Message = "fixture" };
        var launch = Start(mode, name);
        var plan = Workflow(); // Stale armTrigger must not bypass the mixed-usage guard.
        await Runner().RunAsync([launch, plan], default);

        Assert.Single(_commands);
        Assert.Equal(expectHandoff ? 1 : 0, _handoffs.Count);
        Assert.Equal(expectHandoff ? NodeRunState.Success : NodeRunState.Failed, LastReport(plan).State);
        if (!expectHandoff) Assert.Contains(HandoffReasonCodes.MixedUsage, LastReport(plan).Note);
    }

    [Fact]
    public async Task WorkflowDoesNotBypassAuxiliaryOrMonitorSourceGuard()
    {
        var plan = Workflow();
        await Runner().RunAsync([plan], default, sourceIntent: StartupSourceIntent.Explicit().ForAuxiliarySteps());
        Assert.Equal(NodeRunState.Failed, LastReport(plan).State);
        Assert.Contains("已移交任务中心", LastReport(plan).Note);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunAsync([plan], default,
            sourceIntent: StartupSourceIntent.LocalOnlyExplicit()));
        Assert.Equal(NodeRunState.Failed, LastReport(plan).State);
        Assert.Empty(_handoffs);
        Assert.Empty(_commands);
    }

    [Theory]
    [InlineData("\"--startGroups\" \"组 A\"")]
    [InlineData("--instance childsession startOneDragon \"龙 B\"")]
    [InlineData("--startGroups\t组A")]
    [InlineData("startContinuousOneDragon daily")]
    [InlineData("--startGroups \"unfinished")]
    public void TaskArgumentFactsFollowTheActualCommandLineTokens(string args)
        => Assert.True(StartupFlowRunner.HasBgiTaskArgs(args));
}
