using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class TeapotTravelStopTests
{
    [Fact]
    public async Task ForwardResumeWaitsForStopConfirmationAndRespectsStallPause()
    {
        await using var point = new PathExecutor.TeapotHurryOnState();
        Assert.True(point.CanResumeForward);
        point.TravelStopRequested = true;
        Assert.False(point.CanResumeForward);
        point.ConfirmTravelStopped(); // 后台赶路清理本身不能代替停车确认。
        Assert.False(point.CanResumeForward);
        point.TravelStopReady = true;
        Assert.True(point.CanResumeForward);
        point.StallPauseUntil = long.MaxValue;
        Assert.False(point.CanResumeForward);
    }

    [Fact]
    public void AirborneAtArrivalLandsBeforeDismountAndRequiresTwoGroundFrames()
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Land, state.Observe(TeapotFooting.Airborne, 1000, 1000, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Airborne, 1200, 1200, true));
        Assert.Equal(TeapotTravelStopStep.Land, state.Observe(TeapotFooting.Airborne, 1800, 1800, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.ActiveSkill, 2100, 2100, true)); // 空格提示瞬时消失不等于已落地
        Assert.Equal(TeapotTravelStopStep.Dismount, state.Observe(TeapotFooting.ActiveSkill, 2400, 2400, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Transition, 2600, 2600, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 3100, 3100, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 3100, 3200, true)); // 重复截图不能确认
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 3200, 3200, true));
        Assert.Equal(TeapotTravelStopStep.Ready, state.Observe(TeapotFooting.Ground, 3300, 3300, true));
        Assert.True(state.HasActed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedDismountRetriesAndOnlySwitchesWhenAllowed(bool allowSwitch)
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Dismount, state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, allowSwitch));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.ActiveSkill, 1500, 1500, allowSwitch));
        Assert.Equal(TeapotTravelStopStep.Dismount, state.Observe(TeapotFooting.ActiveSkill, 2200, 2200, allowSwitch));
        Assert.Equal(allowSwitch ? TeapotTravelStopStep.Switch : TeapotTravelStopStep.Dismount,
            state.Observe(TeapotFooting.ActiveSkill, 3400, 3400, allowSwitch));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Unknown, 3700, 3700, allowSwitch));
        Assert.Equal(TeapotTravelStopStep.Failed, state.Observe(TeapotFooting.Unknown, 13000, 13000, allowSwitch));
    }

    [Fact]
    public void UnknownOrTransitionDoesNotSendEOrPretendGroundConfirmed()
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Unknown, 1000, 1000, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Transition, 5000, 5000, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 5100, 5100, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Unknown, 5200, 5200, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 5300, 5300, true));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 5400, 5400, true));
        Assert.Equal(TeapotTravelStopStep.Ready, state.Observe(TeapotFooting.Ground, 5500, 5500, true));
        Assert.False(state.HasActed);
    }

    [Theory]
    [InlineData("玛薇卡")]
    [InlineData("希诺宁")]
    [InlineData("安娜丝塔夏")]
    public void ActiveSkillRolesLeaveWithEAndConfirmGround(string role)
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Dismount, state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, true, role));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Transition, 1100, 1100, true, role));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 1500, 1500, true, role));
        Assert.Equal(TeapotTravelStopStep.Ready, state.Observe(TeapotFooting.Ground, 1700, 1700, true, role));
        Assert.True(state.NeedsReposition);
    }

    [Fact]
    public void VaresaBrakesWithOriginal300MsAndNeverSendsE()
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Brake, state.Observe(TeapotFooting.BrakeRequired, 1000, 1000, true, "瓦雷莎"));
        Assert.False(state.BrakeConfirmed("瓦雷莎", 1299));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.BrakeRequired, 1200, 1200, true, "瓦雷莎"));
        Assert.True(state.BrakeConfirmed("瓦雷莎", 1300));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 1300, 1300, true, "瓦雷莎"));
        Assert.Equal(TeapotTravelStopStep.Ready, state.Observe(TeapotFooting.Ground, 1500, 1500, true, "瓦雷莎"));
        Assert.False(state.NeedsReposition); // 单纯松W不应反复补走精确节点
    }

    [Fact]
    public void SwitchingToAnotherTravelRoleRequiresThatRoleToStopToo()
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Dismount, state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, true, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Dismount, state.Observe(TeapotFooting.ActiveSkill, 2200, 2200, true, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Switch, state.Observe(TeapotFooting.ActiveSkill, 3400, 3400, true, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Brake, state.Observe(TeapotFooting.BrakeRequired, 3600, 3600, true, "瓦雷莎"));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 3900, 3900, true, "瓦雷莎"));
        Assert.Equal(TeapotTravelStopStep.Ready, state.Observe(TeapotFooting.Ground, 4100, 4100, true, "瓦雷莎"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UncertainSkillOnConfirmedGroundUsesSwitchFallbackNotBlindE(bool allowSwitch)
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.GroundUncertain, 1000, 1000, allowSwitch, "安娜丝塔夏"));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.GroundUncertain, 3900, 3900, allowSwitch, "安娜丝塔夏"));
        Assert.Equal(allowSwitch ? TeapotTravelStopStep.Switch : TeapotTravelStopStep.Wait,
            state.Observe(TeapotFooting.GroundUncertain, 4000, 4000, allowSwitch, "安娜丝塔夏"));
        Assert.Equal(TeapotTravelStopStep.Land, state.Observe(TeapotFooting.Airborne, 4100, 4100, allowSwitch, "安娜丝塔夏")); // 空中只允许落地，不切角色。
    }

    [Fact]
    public void ConfirmedOtherRoleCanContinueWithoutE()
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Ready, state.Observe(TeapotFooting.OtherRole, 1000, 1000, true));
        Assert.False(state.HasActed);
    }

    [Fact]
    public void CompatibleContinuousPointDoesNotForceLandingButTargetAndSharpTurnDo()
    {
        var path = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Dash.Code };
        var next = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Dash.Code };
        Assert.False(TeapotTravelStopDecisions.NeedsStop("连续赶路", path, next, 70, 4, false, false));
        Assert.True(TeapotTravelStopDecisions.NeedsStop("连续赶路", path, next, 70, 38, true, false));
        Assert.False(TeapotTravelStopDecisions.NeedsStop("连续赶路", path, next, 70, 41, true, false));
        path.Type = WaypointType.Target.Code;
        Assert.True(TeapotTravelStopDecisions.RequiresFineFooting(path));
        Assert.True(TeapotTravelStopDecisions.NeedsStop("连续赶路", path, next, 70, 5, false, true));
        path.MoveMode = MoveModeEnum.Walk.Code;
        Assert.True(TeapotTravelStopDecisions.NeedsStop("连续赶路", path, next, 70, 80, false, true));
        path.MoveMode = MoveModeEnum.Fly.Code;
        Assert.False(TeapotTravelStopDecisions.NeedsStop("连续赶路", path, next, 70, 4, true, true));
    }

    [Theory]
    [InlineData("pick_around", true)]
    [InlineData("pick_up_collect", true)]
    [InlineData("nahida_collect", true)]
    [InlineData("mining", true)]
    [InlineData("fight", false)]
    [InlineData("stop_flying", false)]
    [InlineData("log_output", false)]
    public void FineActionsRequireFootingWithoutAffectingExplicitAirActions(string action, bool expected)
    {
        var point = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Run.Code, Action = action };
        Assert.Equal(expected, TeapotTravelStopDecisions.RequiresFineFooting(point));
    }

    [Fact]
    public void GenericFineScriptIsProtectedButExplicitSkillOrJumpScriptRetainsItsBehavior()
    {
        var point = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Run.Code, Action = ActionEnum.CombatScript.Code };
        var fine = new CombatScript([], [new CombatCommand("", "w(0.2)"), new CombatCommand("", "keypress(F)")]);
        var skill = new CombatScript(["玛薇卡"], [new CombatCommand("玛薇卡", "e"), new CombatCommand("", "w(0.2)")]);
        var jump = new CombatScript([], [new CombatCommand("", "j"), new CombatCommand("", "w(0.2)")]);
        Assert.True(TeapotTravelStopDecisions.RequiresFineFooting(point, fine));
        Assert.False(TeapotTravelStopDecisions.RequiresFineFooting(point, skill));
        Assert.False(TeapotTravelStopDecisions.RequiresFineFooting(point, jump));
        Assert.True(TeapotTravelStopDecisions.IsSpecialScript(skill));
        Assert.True(TeapotTravelStopDecisions.IsSpecialScript(jump));
    }
}
