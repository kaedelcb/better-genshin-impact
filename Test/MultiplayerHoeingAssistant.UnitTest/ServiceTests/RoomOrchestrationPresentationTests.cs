using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class RoomOrchestrationPresentationTests
{
    private static AssistConfig Fixture()
    {
        var config = new AssistConfig
        {
            PlayerUid = "101", ServerUrl = "https://rooms.example.test", ActiveRoomProfileId = "a",
            OnlineHoeingGroupNames = ["新绑定"], OnlineHoeingGroupTypes = ["group"],
            RoomProfiles = [new() { Id = "a", Name = "甲", RoomCode = "AAAAAA", ServerUrl = "https://rooms.example.test" },
                new() { Id = "b", Name = "乙", RoomCode = "BBBBBB", ServerUrl = "https://rooms.example.test", OnlineHoeingGroupNames = ["乙任务"] },
                new() { Id = "c", Name = "丙", RoomCode = "CCCCCC", ServerUrl = "https://rooms.example.test" }]
        };
        return config;
    }

    private static RoomSwitchCompletion SetEdge(AssistConfig config, string source, string target, bool directOnline = false)
    {
        var choice = RoomSwitchCompletion.Choices(config, source).Single(x => x.TargetProfileId == target) with { DirectOnline = directOnline };
        CompletionPolicyFields.ApplyForProfile(config, source, new TaskConflictPolicySettings { Policy = TaskConflictPolicy.Stop, RoomSwitch = choice });
        return choice;
    }

    [Fact]
    public void ActualBatchIdentityKeepsEarlierCleanupEdgeAndFrozenTaskOrder()
    {
        var config = Fixture();
        var target = SetEdge(config, "a", "b");
        var key = new RoomOrchestrationRoomKey("a", target.SourceServerUrl, target.SourceRoomCode, config.PlayerUid);
        var now = DateTimeOffset.UtcNow;
        var run = new RoomOrchestrationRunSnapshot(key, "finished", 7,
            [new("旧冻结任务", "group", "completed")], "succeeded", "结清", now, true);
        var transition = new RoomOrchestrationTransitionSnapshot(key, "intent", target, "waiting", "none", "等待原组结清",
            now.AddSeconds(-1), SourceBatchId: run.BatchId, SourceGeneration: run.Generation);
        var result = RoomOrchestrationPresentation.Create(config, "a", null, "", true,
            p => p.Id == "a" ? run : null, p => p.Id == "a" ? transition : null);
        var a = result.Cards.First(c => c.Id == "a");
        Assert.Equal("旧冻结任务", Assert.Single(a.Tasks).Name);
        Assert.Equal("done", a.Tasks[0].Status.Kind);
        Assert.Equal("新绑定", Assert.Single(a.NextTasks).Name);
        Assert.Equal("waiting", a.Edge!.SwitchStatus.Kind);
        Assert.Null(a.PreviousEdge);
        Assert.Equal("waiting", result.CurrentStatus.Kind);
        Assert.Equal("none", result.Cards.First(c => c.Id == "b").Tasks[0].Status.Kind);
    }

    [Theory]
    [InlineData("pending", false, "waiting", "直接上线待确认")]
    [InlineData("running", false, "waiting", "直接上线待确认")]
    [InlineData("unknown", false, "unknown", "直接上线待核对")]
    [InlineData("completed", false, "unknown", "直接上线待核对")]
    [InlineData("completed", true, "done", "直接上线已受理")]
    [InlineData("failed", false, "failed", "直接上线失败")]
    [InlineData("cancelled", false, "stopped", "直接上线已取消")]
    public void DirectOnlineUsesTheReceiptAndKeepsTargetTaskProgressSeparate(string postState, bool confirmed, string kind, string label)
    {
        var config = Fixture();
        var target = SetEdge(config, "a", "b", directOnline: true);
        var key = new RoomOrchestrationRoomKey("a", target.SourceServerUrl, target.SourceRoomCode, config.PlayerUid);
        var record = new RoomOrchestrationTransitionSnapshot(key, "intent", target, "switched", postState, "切房记录",
            DateTimeOffset.UtcNow, OnlineConfirmed: confirmed);
        RoomOrchestrationPresentation Present(string? online) => RoomOrchestrationPresentation.Create(config, "b", online, "", true,
            _ => null, p => p.Id == "a" ? record : null);

        var view = Present(null);
        var edge = view.Cards.Single(c => c.Id == "a").Edge!;
        Assert.Equal("切换成功后：直接上线", edge.PostAction);
        Assert.Equal(new RoomOrchestrationStatus(kind, label), edge.PostStatus);
        Assert.Equal(confirmed ? "已连接" : label, view.CurrentStatus.Text);
        Assert.Equal("none", Assert.Single(view.Cards.Single(c => c.Id == "b").Tasks).Status.Kind);
        Assert.Equal("已上线等队友（1/4）", Present("已上线等队友（1/4）").CurrentStatus.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangingBetweenDirectOnlineAndStandbyMovesOldReceiptToHistory(bool directOnline)
    {
        var config = Fixture();
        var target = SetEdge(config, "a", "b", directOnline);
        var key = new RoomOrchestrationRoomKey("a", target.SourceServerUrl, target.SourceRoomCode, config.PlayerUid);
        var previous = new RoomOrchestrationTransitionSnapshot(key, "previous", target with { DirectOnline = !directOnline },
            "switched", directOnline ? "none" : "completed", "上次切房记录", DateTimeOffset.UtcNow, OnlineConfirmed: !directOnline);
        var view = RoomOrchestrationPresentation.Create(config, null, null, "", true, _ => null, p => p.Id == "a" ? previous : null);
        var card = view.Cards.Single(c => c.Id == "a");
        Assert.Equal(directOnline ? "切换成功后：直接上线" : "切换成功后：待命", card.Edge!.PostAction);
        Assert.Equal("pending", card.Edge.SwitchStatus.Kind);
        Assert.Null(card.Edge.PostStatus);
        Assert.Equal(directOnline ? "切房后：待命" : "切房后：直接上线", card.PreviousEdge!.PostAction);
        Assert.Equal(directOnline ? null : "直接上线已受理", card.PreviousEdge.PostStatus?.Text);
    }

    [Fact]
    public void CycleDrawsEachRoomExactlyOnceWithoutInventingSuccess()
    {
        var config = Fixture();
        SetEdge(config, "a", "b"); SetEdge(config, "b", "c"); SetEdge(config, "c", "a");
        var view = RoomOrchestrationPresentation.Create(config, null, null, "", true, _ => null, _ => null);
        Assert.Equal(new[] { "a", "b", "c" }, view.Cards.Select(c => c.Id));
        Assert.All(view.Cards, c => Assert.False(c.Current));
        Assert.True(view.Cards[0].Edge!.ContinuesToNext);
        Assert.True(view.Cards[1].Edge!.ContinuesToNext);
        Assert.False(view.Cards[2].Edge!.ContinuesToNext);
        Assert.Equal("unknown", view.CurrentStatus.Kind);
        Assert.DoesNotContain(view.Cards, c => c.Status.Kind == "done");
    }
}
