using System.Linq;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoSwitchRoles;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

public class PerRouteSwitchRolesMatchTests
{
    [Theory]
    [InlineData("钟离", "枫原万叶", "钟离", "枫原万叶", null, null)]
    [InlineData("钟离", "枫原万叶", "钟离", "纳西妲", null, "枫原万叶")]
    [InlineData("钟离", "枫原万叶", "纳西妲", "枫原万叶", "钟离", null)]
    [InlineData("钟离", "枫原万叶", "枫原万叶", "钟离", "钟离", "枫原万叶")]
    [InlineData(null, "枫原万叶", "钟离", "枫原万叶", null, null)]
    [InlineData("钟离", "枫原万叶", "未知角色", "枫原万叶", "钟离", null)]
    [InlineData("未知角色", null, "未知角色", "枫原万叶", "未知角色", null)]
    public void ClearsOnlyTargetsMatchedInTheSameRecognizedSlot(
        string? target1, string? target2, string current1, string current2, string? expected1, string? expected2)
    {
        var result = PerRouteSwitchRolesDecisions.FilterMatchedTargets([target1, target2], [current1, current2]);

        Assert.Equal(new[] { expected1, expected2 }, result.ToArray());
    }

    [Fact]
    public void MatchesResolvedAliasInAOneSlotTeam()
    {
        var aliases = AutoSwitchRolesDecisions.BuildAliasMap("""[{"Name":"钟离","Alias":["帝君"]}]""");
        var targets = PerRouteSwitchRolesDecisions.ResolveEntryTargets(
            new RouteRoleEntry { Position1 = " 帝君 ", Position2 = "枫原万叶" }, aliases);
        var operableTargets = PerRouteSwitchRolesDecisions.ClampTargetsToOperableCount(targets, 1);

        Assert.Null(Assert.Single(PerRouteSwitchRolesDecisions.FilterMatchedTargets(operableTargets, ["钟离"])));
    }

    [Fact]
    public void DoesNotTreatMissingRecognitionAsAMatch()
    {
        var result = PerRouteSwitchRolesDecisions.FilterMatchedTargets(["钟离", "枫原万叶"], []);

        Assert.Equal(new[] { "钟离", "枫原万叶" }, result.ToArray());
    }
}
