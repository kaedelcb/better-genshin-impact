using Mistletoe.Shared;
using Xunit;
using Filter = MultiplayerHoeingAssistant.ViewModels.MainViewModel.HolderEventFilter;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class HolderEventFilterTests
{
    private static HolderRule Rule(string when, string type = "group", string? name = null) =>
        new(when, "start", TaskType: type, TaskName: name);

    [Fact]
    public void MissingOrInvalidRulesDoNotEnableReporting()
    {
        Assert.Null(Filter.Sync(null, "client:1", "A", null));
        Assert.Null(Filter.Sync(null, "client:1", "A", []));
        Assert.Null(Filter.Sync(null, "client:1", "A", [Rule("batch"), Rule("taskStart", "hoeing"),
            Rule("taskEnd", "purchase"), Rule("taskSuccess") with { Operation = "unknown" }]));
    }

    [Fact]
    public void UnmatchedNameOrTypeDoesNotReportEitherPhase()
    {
        var filter = Filter.Sync(null, "client:1", "A", [Rule("taskStart", name: "Daily"), Rule("taskEnd", name: "Daily")])!;
        Assert.Null(filter.Observe("group", "daily", "1", "start"));
        Assert.Null(filter.Observe("dragon", "Daily", "2", "start"));
        Assert.Null(filter.Observe("", "", "1", "success"));
        Assert.Null(filter.Observe("", "", "2", "failed"));
        Assert.Null(filter.Observe("group", "Daily", "", "start"));
    }

    [Theory]
    [InlineData("taskSuccess", "group", "success", true)]
    [InlineData("taskSuccess", "group", "failed", false)]
    [InlineData("taskEnd", "dragon", "success", true)]
    [InlineData("taskEnd", "workflow", "failed", true)]
    [InlineData("taskEnd", "workflow", "cancel", false)]
    public void TerminalOnlyRuleKeepsStartLocalAcrossPeriodicSync(string when, string type, string phase, bool report)
    {
        var filter = Filter.Sync(null, "client:1", "A", [Rule(when, type)])!;
        Assert.Null(filter.Observe(type, "Daily", "run", "start"));
        var refreshed = Filter.Sync(filter, "client:1", "A", [Rule(when, type)])!;
        Assert.Same(filter, refreshed);
        Assert.Null(refreshed.Observe("", "", "other", phase));
        var task = refreshed.Observe("", "", "run", phase);
        if (report) Assert.Equal(new HolderTaskEvent(type, "Daily", "run", phase), task);
        else Assert.Null(task);
        Assert.Null(refreshed.Observe("", "", "run", "success"));
    }

    [Fact]
    public void StartOnlyRuleDoesNotSendDuplicatesOrTerminalEvents()
    {
        var filter = Filter.Sync(null, "client:1", "A", [Rule("taskStart"), Rule("taskStart", name: "Daily")])!;
        Assert.Equal(new HolderTaskEvent("group", "Daily", "run", "start"), filter.Observe("group", "Daily", "run", "start"));
        Assert.Null(filter.Observe("group", "Daily", "run", "start"));
        Assert.Null(filter.Observe("", "", "run", "success"));
    }

    [Fact]
    public void RuleChangeOrClearInvalidatesQueuedAndPendingEventsEvenAfterRestoringRules()
    {
        HolderRule[] rules = [Rule("taskStart"), Rule("taskEnd")];
        var first = Filter.Sync(null, "client:1", "A", rules)!;
        Assert.NotNull(first.Observe("group", "Daily", "run", "start"));
        Assert.True(first.IsCurrent(first, "client:1"));
        var changed = Filter.Sync(first, "client:1", "A", [Rule("taskEnd", name: "Daily")])!;
        Assert.False(first.IsCurrent(changed, "client:1"));
        Assert.Null(changed.Observe("", "", "run", "success"));
        Assert.Null(changed.Observe("group", "Daily", "next", "start"));
        var cleared = Filter.Sync(changed, "client:1", "A", null);
        Assert.Null(cleared);
        var restored = Filter.Sync(cleared, "client:1", "A", rules)!;
        Assert.False(first.IsCurrent(restored, "client:1"));
        Assert.Null(restored.Observe("", "", "next", "success"));
    }

    [Theory]
    [InlineData("client:2:A", "A")]
    [InlineData("other:1:A", "A")]
    [InlineData("client:2:B", "B")]
    public void ReconnectionOrRoomChangeDropsOldRunAndQueuedNotifications(string identity, string room)
    {
        HolderRule[] rules = [Rule("taskStart"), Rule("taskEnd")];
        var first = Filter.Sync(null, "client:1:A", "A", rules)!;
        Assert.NotNull(first.Observe("group", "Daily", "run", "start"));
        Assert.False(first.IsCurrent(first, null));
        Assert.False(first.IsCurrent(first, identity));
        var next = Filter.Sync(first, identity, room, rules)!;
        Assert.False(first.IsCurrent(next, identity));
        Assert.Null(next.Observe("", "", "run", "failed"));
        Assert.NotNull(next.Observe("group", "Daily", "new", "start"));
        Assert.NotNull(next.Observe("", "", "new", "success"));
    }
}
