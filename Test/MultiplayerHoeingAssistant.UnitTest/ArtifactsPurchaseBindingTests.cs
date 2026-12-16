using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest;

public sealed class ArtifactsPurchaseBindingTests
{
    private static List<object> Tasks(params object[] entries)
        => entries.Select(entry => (object)JsonSerializer.SerializeToElement(entry)).ToList();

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
