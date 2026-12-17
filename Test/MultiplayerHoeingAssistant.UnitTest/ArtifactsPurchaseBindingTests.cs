using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest;

public sealed class ArtifactsPurchaseBindingTests
{
    private static List<object> Tasks(params object[] entries)
        => entries.Select(entry => (object)JsonSerializer.SerializeToElement(entry)).ToList();

    [Fact]
    public void LegacySingleRoundAndParallelDispatchRequireTheCorrectOwner()
    {
        string[] trio = ["x", "y", "z"];
        var names = trio.Append("b").ToDictionary(uid => uid);
        var start = new PurchaseInstruction("dispatch", "StartRound", "r2", new("r2", "x", "b", names));
        var view = new PurchaseRoomView("batch", "b", false, [new("x", "holder", "Reserved")], CurrentRoundId: "r2");
        var reply = new PurchaseSyncReply(true, new([.. trio]), view, [start], []);
        Assert.True(ArtifactsPurchaseBinding.MatchesDispatch(reply, start));
        var pool = reply with { Settings = new([.. trio, "u", "v", "w"]) };
        Assert.False(ArtifactsPurchaseBinding.MatchesDispatch(pool, start));
        var first = new PurchaseActiveRound("r1", "a", ["u", "v", "w"]);
        var second = new PurchaseActiveRound("r2", "b", trio);
        var parallel = view with { CurrentRoundId = "r1", CurrentHostUid = "a", ActiveRounds = [first, second] };
        Assert.True(ArtifactsPurchaseBinding.MatchesDispatch(pool with { View = parallel }, start));
        Assert.False(ArtifactsPurchaseBinding.MatchesDispatch(pool with { View = parallel with { ActiveRounds = [first] } }, start));
        Assert.False(ArtifactsPurchaseBinding.MatchesDispatch(pool with { View = parallel with
            { Members = [new("x", "holder", "Reserved", StartInstructionId: "new-dispatch")] } }, start));
    }

    [Fact]
    public void PurposeComesFromNativeNodeAndNotTheGroupName()
    {
        var directory = new Dictionary<string, List<object>>
        {
            ["狗粮团购"] = Tasks(new { name = "狗粮团购", type = "Javascript", enabled = true }),
            ["每日收尾"] = Tasks(new { name = "普通任务", type = "Javascript", enabled = true },
                new { name = "狗粮团购", type = "SoloTask", enabled = true })
        };
        Assert.Null(ArtifactsPurchaseBinding.FindGroup(["狗粮团购"], ["group"], directory));
        Assert.Null(ArtifactsPurchaseBinding.FindGroup(["每日收尾"], ["onedragon"], directory));
        Assert.Equal("每日收尾", ArtifactsPurchaseBinding.FindGroup(["狗粮团购", "每日收尾"], ["group", "group"], directory));
        Assert.Equal("每日收尾", ArtifactsPurchaseBinding.FindGroup(["每日收尾"], [], directory));
    }

    [Fact]
    public void DisabledNodeStillIdentifiesPurposeWithoutAddingConfigurationRestrictions()
    {
        var directory = new Dictionary<string, List<object>>
        {
            ["任意组"] = Tasks(new { name = "狗粮团购", type = "SoloTask", enabled = false },
                new { name = "狗粮团购", type = "SoloTask", enabled = true })
        };
        Assert.Equal("任意组", ArtifactsPurchaseBinding.FindGroup(["任意组"], ["group"], directory));
    }

    [Theory]
    [InlineData("running", true, false, null)]
    [InlineData("completed", false, false, null)]
    [InlineData("completed", true, false, "groupCompleted")]
    [InlineData("completed", true, true, "groupCancelled")]
    [InlineData("failed", true, false, "groupFailed")]
    [InlineData("queueCancelled", true, false, "groupCancelled")]
    [InlineData("not_found", true, false, null)]
    public void OnlyConfirmedGroupExitCreatesAGroupTerminalReport(string status, bool exit, bool cancelled, string? expected)
        => Assert.Equal(expected, ArtifactsPurchaseBinding.GroupTerminalKind(new()
        {
            Status = status, ExecutionExitConfirmed = exit, Cancelled = cancelled
        }));

    [Fact]
    public void PartialGroupPreservesRouteReasonWithoutChangingFailureOrCancellation()
    {
        const string generic = "task_start_failed: 任务未成功完成: Failed";
        const string route = "踏鞴砂/前执行/305【收尾】稻妻-踏鞴砂①-10.json：第 1 段：回血完成后重试路线-1";
        var kind = ArtifactsPurchaseBinding.GroupTerminalKind(new() { Status = "failed", ExecutionExitConfirmed = true });
        Assert.Equal("groupFailed", kind);
        Assert.Equal(route, ArtifactsPurchaseBinding.TerminalReason(kind, PurchasePhase.Partial, route, generic));
        Assert.Equal("原神未取得焦点", ArtifactsPurchaseBinding.TerminalReason(kind, PurchasePhase.Failed, "原神未取得焦点", generic));
        Assert.Equal("人工停止", ArtifactsPurchaseBinding.TerminalReason("groupCancelled", PurchasePhase.Partial, route, "人工停止"));
        Assert.Equal("后置脚本异常", ArtifactsPurchaseBinding.TerminalReason(kind, PurchasePhase.Partial, route, "后置脚本异常"));
        Assert.Equal(generic, ArtifactsPurchaseBinding.TerminalReason(kind, PurchasePhase.Completed, null, generic));
        Assert.Equal("本轮未全部完成，具体原因请查看该成员的 BGI 日志", ArtifactsPurchaseBinding.ReasonText("Partial", generic));
        Assert.Equal("第 2 段：复苏后回神像，回血后未重跑本段", ArtifactsPurchaseBinding.ReasonText("partial", "第 2 段：回血完成后重试路线-2"));
        Assert.Equal("集合超时", ArtifactsPurchaseBinding.ReasonText("partial", "集合超时"));
    }

    [Fact]
    public void PurchaseHeaderShowsCurrentHostAndOperationalCounts()
    {
        var view = new PurchaseRoomView("batch", "101", false,
        [
            new("101", "main", "Collecting"), new("102", "main", "Waiting"),
            new("103", "main", "IndependentCleanup"), new("104", "main", "Partial", "原始错误"),
            new("201", "holder", "Positioned"), new("202", "holder", "Waiting")
        ]);
        Assert.Equal("队长 · 采集", ArtifactsPurchaseBinding.Describe(view, _ => "队长"));
        Assert.Equal("主号 · 采集", ArtifactsPurchaseBinding.Describe(view, _ => null));
        Assert.Equal("采集 1 · 等待 1 · 已占位 1 · 异常 1", ArtifactsPurchaseBinding.DescribeCounts(view));
        Assert.Equal("本批已结清", ArtifactsPurchaseBinding.Describe(view with { Ended = true }, _ => null));
        Assert.Equal("异常 1", ArtifactsPurchaseBinding.DescribeCounts(view with { Ended = true }));
        Assert.Empty(ArtifactsPurchaseBinding.DescribeCounts(null));
        var concurrent = view with { ActiveRounds = [new("a", "101", ["201"]), new("b", "103", ["202"])] };
        Assert.Equal("并行 2 轮", ArtifactsPurchaseBinding.Describe(concurrent, _ => null));
    }

    [Fact]
    public void MemberCardsSeparateRegistrationWaitingAndOutcomesWithoutCountingNonParticipants()
    {
        var view = new PurchaseRoomView("batch", null, false,
            [new("a", "main", "Waiting", Registered: false), new("b", "main", "Waiting", Registered: true),
             new("c", "main", "NotExecuted", "final_online_wait_timeout"), new("d", "main", "Cancelled", "manual_stop"),
             new("e", "main", "Waiting", Participating: false), new("f", "main", "Ending"),
             new("g", "holder", "Reserved"), new("h", "holder", "Positioning")],
            WaitUntilUtc: DateTime.UtcNow.AddMinutes(4), WaitReason: "等待小号 5 退队");
        string Status(string uid) => ArtifactsPurchaseBinding.DescribeMember(uid, null, view).Status;
        Assert.Equal("等待 2 · 异常 1 · 取消 1", ArtifactsPurchaseBinding.DescribeCounts(view));
        Assert.StartsWith("等待登记", Status("a"));
        Assert.Contains("等待小号 5 退队", Status("a"));
        Assert.Contains("截止", Status("b"));
        Assert.StartsWith("已登记排队", Status("b"));
        Assert.Equal("本批未执行 · 最终等待主号上线超时", Status("c"));
        Assert.Equal("已取消 · 人工停止", Status("d"));
        Assert.Equal("本次未参与", Status("e"));
        Assert.StartsWith("结清处理中", Status("f"));
        Assert.Equal("本轮预留", Status("g"));
        Assert.Equal("正在站位", Status("h"));
        Assert.Contains("更新本次选项", ArtifactsPurchaseBinding.ManualActionText(view.Members[0]));
        Assert.Contains("补跑", ArtifactsPurchaseBinding.ManualActionText(view.Members[2]));
        Assert.Contains("不重复启动", ArtifactsPurchaseBinding.ManualActionText(new("i", "main", "Collecting")));
    }

    [Fact]
    public async Task ManualRequest_FreezesAttemptsAndRetriesLostReceiptWithSameTargetsAndOperation()
    {
        var members = new List<PurchaseMemberView> { new("a", "main", "Waiting", AttemptId: "first"),
            new("b", "main", "idle", AttemptId: ""), new("c", "main", "Waiting", AttemptId: "ignored") };
        var view = new PurchaseRoomView("batch", null, false, members);
        var request = MainViewModel.CaptureManualPurchaseRequest("room", ["a", "b"], view, true) with { RunWaitingTask = true };
        members[0] = members[0] with { AttemptId = "successor" };
        Assert.Equal("first", request.ExpectedAttempts!["a"]);
        Assert.Equal("", request.ExpectedAttempts["b"]);
        Assert.False(request.ExpectedAttempts.ContainsKey("c"));
        Assert.False(string.IsNullOrWhiteSpace(request.OperationId));
        Assert.False(request.RunCompletionAction);
        var calls = new List<PurchaseManualRequest>();
        Task<PurchaseManualReply?> Send(PurchaseManualRequest current, CancellationToken token)
        {
            calls.Add(current);
            if (calls.Count == 1) throw new TimeoutException();
            return Task.FromResult<PurchaseManualReply?>(new(true, "受理一人", new Dictionary<string, string>
                { ["a"] = "已登记排队", ["b"] = "目标不在线，未安排" }));
        }
        var reply = await MainViewModel.SendManualPurchaseAsync(request, Send, () => true);
        Assert.Equal(2, calls.Count);
        Assert.Same(calls[0], calls[1]);
        Assert.Equal("已登记排队", MainViewModel.PurchaseReceiptText(reply, "a"));
        Assert.Equal("目标不在线，未安排", MainViewModel.PurchaseReceiptText(reply, "b"));
        Assert.Equal("受理结果待确认", MainViewModel.PurchaseReceiptText(reply, "unknown"));
        var next = MainViewModel.CaptureManualPurchaseRequest("room", ["a", "b"], view, true);
        Assert.NotEqual(next.OperationId, request.OperationId);
        Assert.Equal("successor", next.ExpectedAttempts!["a"]);
    }

    [Fact]
    public async Task ManualRequest_StopsOnContextChangeAndDoesNotRetryLegacyOrExplicitRejection()
    {
        var view = new PurchaseRoomView("old", "a", false, [new("a", "main", "Waiting", StartInstructionId: "old-dispatch")]);
        var legacy = MainViewModel.CaptureManualPurchaseRequest("room", ["a"], view, false);
        Assert.Null(legacy.ExpectedAttempts);
        var calls = 0;
        Task<PurchaseManualReply?> Lose(PurchaseManualRequest request, CancellationToken token)
        {
            calls++;
            return Task.FromResult<PurchaseManualReply?>(null);
        }
        Assert.Null(await MainViewModel.SendManualPurchaseAsync(legacy, Lose, () => true));
        Assert.Equal(1, calls);
        var request = MainViewModel.CaptureManualPurchaseRequest("room", ["a"], view, true);
        Assert.Equal("", request.ExpectedAttempts!["a"]);
        Assert.Null(await MainViewModel.SendManualPurchaseAsync(request, Lose, () => calls == 1));
        Assert.Equal(2, calls);
        var rejected = await MainViewModel.SendManualPurchaseAsync(request, (_, _) =>
        {
            calls++;
            return Task.FromResult<PurchaseManualReply?>(new(false, "原待办已变化"));
        }, () => true);
        Assert.Equal(3, calls);
        Assert.Equal("原待办已变化", MainViewModel.PurchaseReceiptText(rejected, "a"));
    }

    [Fact]
    public void PurchaseWaitingTaskStaysWithItsRoomAndDoesNotReplaceCompletionPolicy()
    {
        var room = new AssistantRoomProfile
        {
            Id = "purchase", ArtifactsPurchaseGroup = "本地团购组", OnlineHoeingGroupNames = ["本地团购组"],
            OnlineHoeingCompletionPolicy = "resume", ArtifactsPurchaseWaitingTask = new()
            { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "workflow", SpecifiedWorkflowId = "waiting-flow", SpecifiedTaskName = "等待计划" },
            ArtifactsPurchaseSettings = new(["1", "2", "3"])
        };
        var ordinary = new AssistantRoomProfile { Id = "ordinary", OnlineHoeingGroupNames = ["普通锄地"] };
        var config = new AssistConfig();
        room.ApplyTo(config);
        room.Capture(config);
        ordinary.ApplyTo(config);
        Assert.Equal("本地团购组", room.ArtifactsPurchaseGroup);
        Assert.Equal("resume", room.OnlineHoeingCompletionPolicy);
        Assert.Null(ordinary.ArtifactsPurchaseWaitingTask);
        var saved = JsonSerializer.Deserialize<AssistantRoomProfile>(JsonSerializer.Serialize(room))!;
        Assert.Equal("waiting-flow", saved.ArtifactsPurchaseWaitingTask?.SpecifiedWorkflowId);
        Assert.Null(saved.ArtifactsPurchaseSettings); // 共享四时长/角色以服务器读取为准
        Assert.Equal("本地团购组", Assert.Single(saved.OnlineHoeingGroupNames));
        Assert.Null(JsonSerializer.Deserialize<AssistantRoomProfile>("{\"id\":\"legacy\"}")!.ArtifactsPurchaseGroup);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("onedragon")]
    [InlineData("workflow")]
    public void WaitingWritesRequireAnExplicitStartWithTheSelectedCatalogRevision(string type)
    {
        var settings = new TaskConflictPolicySettings { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = type,
            SpecifiedTaskName = "等待任务", SpecifiedWorkflowId = type == "workflow" ? "flow" : "" };
        Assert.NotNull(MainViewModel.ValidatePurchaseWaitingShape(settings));
        settings.SpecifiedStartMode = "beginning";
        Assert.NotNull(MainViewModel.ValidatePurchaseWaitingShape(settings));
        settings.SpecifiedConfigRevision = "version";
        Assert.Null(MainViewModel.ValidatePurchaseWaitingShape(settings));
        settings.SpecifiedStartMode = "node";
        Assert.NotNull(MainViewModel.ValidatePurchaseWaitingShape(settings));
        settings.SpecifiedStartTaskId = "start";
        Assert.Null(MainViewModel.ValidatePurchaseWaitingShape(settings));
        settings.Policy = TaskConflictPolicy.Resume;
        Assert.NotNull(MainViewModel.ValidatePurchaseWaitingShape(settings));
        settings.Policy = TaskConflictPolicy.Stop;
        Assert.Null(MainViewModel.ValidatePurchaseWaitingShape(settings));
    }

    [Fact]
    public void RoundRequestKeyAndReportWatermarkSurviveAssistantRestart()
    {
        var state = new ArtifactsPurchaseLocalState
        {
            LastGeneration = 42, OnlineGeneration = 42, Handled = ["start-instruction"],
            Round = new()
            {
                Context = new("round-a", "2", "1", new Dictionary<string, string> { ["2"] = "占位" }), Group = "团购配置",
                Epoch = new() { ProcessId = 5, StartTicksUtc = 10 }, Submitted = true, AcknowledgedSequence = 6
            }
        };
        var restored = JsonSerializer.Deserialize<ArtifactsPurchaseLocalState>(JsonSerializer.Serialize(state))!;
        Assert.Equal(state.Round!.Key, restored.Round!.Key);
        Assert.Equal(6L, restored.Round.AcknowledgedSequence);
        Assert.Contains("start-instruction", restored.Handled);
        Assert.Equal(42, restored.OnlineGeneration);
        restored.Round.Epoch = new() { ProcessId = 6, StartTicksUtc = 20 };
        Assert.NotEqual(state.Round.Key, restored.Round.Key);
    }
}
