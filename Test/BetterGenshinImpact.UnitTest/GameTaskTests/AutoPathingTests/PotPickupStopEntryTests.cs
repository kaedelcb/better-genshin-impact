using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

[Collection("GlobalUserRoot")]
public sealed class PotPickupStopEntryTests
{
    [Fact]
    public void RealRouteEntryUsesCollectionScriptWhenMetadataTypeWasLost()
    {
        var task = PathingTask.BuildFromJson("""
            {
              "info": { "type": "farming" },
              "positions": [
                {
                  "type": "target",
                  "action": "combat_script",
                  "action_params": ";万叶 attack(0.02),keydown(E),wait(0.47),keyup(E)"
                },
                {
                  "type": "target",
                  "action": "combat_script",
                  "action_params": "wait(0.5)"
                }
              ]
            }
            """);

        var decision = PickupStopActivation.Evaluate(
            new AutoHoeingConfig { EnablePickupStop = true }, task, cooperativeReplay: false, rerunSyncIdSuffix: null);

        Assert.True(decision.Enabled);
        Assert.Contains("启用", decision.Reason);
    }

    [Fact]
    public void RealRouteEntryRejectsReplayAndRerunBeforeCreatingTheWindow()
    {
        var task = PathingTask.BuildFromJson("""
            {
              "info": { "type": "collect" },
              "positions": [
                {
                  "type": "target",
                  "action": "combat_script",
                  "action_params": ";万叶 keydown(E),wait(0.47),keyup(E)"
                }
              ]
            }
            """);
        var config = new AutoHoeingConfig { EnablePickupStop = true };

        Assert.False(PickupStopActivation.Evaluate(config, task, cooperativeReplay: true, null).Enabled);
        Assert.False(PickupStopActivation.Evaluate(config, task, cooperativeReplay: false, "_rerun_r1").Enabled);
    }

    [Fact]
    public void CollectionMetadataWithoutCollectionScriptDoesNotEnableTheStopper()
    {
        var task = PathingTask.BuildFromJson("""
            {
              "info": { "type": "collect" },
              "positions": [{ "type": "path", "action": "" }]
            }
            """);

        var decision = PickupStopActivation.Evaluate(
            new AutoHoeingConfig { EnablePickupStop = true }, task, cooperativeReplay: false, rerunSyncIdSuffix: null);

        Assert.False(decision.Enabled);
        Assert.Contains("没有可识别", decision.Reason);
    }

    [Fact]
    public void EmptyStopStateCannotLeakAcrossWorldRounds()
    {
        var state = new PotPickupStopState();
        state.BeginRound(3);

        Assert.False(state.Apply("3:route:5", "", empty: true, decision: "continue"));
        Assert.Equal("3:route:5", state.ConsumePreviousEmptyPoint());
        Assert.True(state.Apply("3:route:8", "3:route:5", empty: true, decision: "skip"));
        Assert.True(state.Ended);

        state.BeginRound(4);
        Assert.False(state.Ended);
        Assert.Equal("", state.PreviousEmptyPoint);
    }

    [Fact]
    public void NonEmptyOrUnconfirmedResultsClearTheLocalCandidate()
    {
        var state = new PotPickupStopState();
        state.BeginRound(1);
        Assert.False(state.Apply("1:a", "", empty: true, decision: "continue"));
        Assert.Equal("1:a", state.PreviousEmptyPoint);

        Assert.False(state.Apply("1:b", "1:a", empty: false, decision: "continue"));
        Assert.Equal("", state.PreviousEmptyPoint);
        Assert.False(state.Apply("1:c", "", empty: true, decision: ""));
    }
}
