using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class TeapotHurryDistanceTests
{
    [Theory]
    [InlineData("玛薇卡", 45)]
    [InlineData("安娜丝塔夏", 25)]
    [InlineData("瓦雷莎", 20)]
    [InlineData("希诺宁", 30)]
    public void ConfiguredDistanceAppliesToEveryRoleOnStraightTurnAndFight(string role, int configured)
    {
        var settings = new BetterGenshinImpact.Core.Config.PathingPartyConfig
        {
            TeapotMavuikaDistance = 45, TeapotAnastasyaDistance = 25,
            TeapotVaresaDistance = 20, TeapotXilonenDistance = 30
        };
        var distance = new TeapotTravelDistance();
        var point = new Waypoint { MoveMode = "dash" };
        var next = new Waypoint { MoveMode = "run" };
        distance.Publish(configured + 6.1, 1000, true);
        distance.Publish(configured + 0.1, 1100, true);
        var straight = distance.PlanGround("连续赶路", point, next, 60, role, configured, false);
        var turn = distance.PlanGround("连续赶路", point, next, 60, role, configured, true);
        point.Action = "fight";
        var fight = distance.PlanGround("连续赶路", point, null, null, role, configured, false);
        Assert.False(straight.NeedsExit(0));
        foreach (var plan in new[] { straight, turn, fight })
        {
            Assert.Equal(configured, plan.StartDistance);
            Assert.True(distance.TryRead(1100, settings.GetTeapotDistance(role), out _, out _));
            Assert.False(plan.NeedsExit(configured + 0.1, starting: true));
            var candidates = TeapotRelayDecisions.StartupCandidates(role, null, [role], configured + 0.1,
                settings.GetTeapotDistance, name => TeapotRelayDecisions.CanTravel(name, point.MoveMode, true) &&
                    !plan.NeedsExit(configured + 0.1, starting: true));
            Assert.Equal(role, TeapotRelayDecisions.Choose("奥黛塔", candidates, _ => TravelAvailability.Ready));
            Assert.Equal(role, TeapotRelayDecisions.Choose(role, candidates, _ => TravelAvailability.Ready));
            Assert.Null(TeapotRelayDecisions.Choose("奥黛塔", candidates, _ => TravelAvailability.Cooling));
        }
        Assert.True(turn.NeedsExit(turn.ExitDistance));
        Assert.False(fight.NeedsExit(fight.ExitDistance));
        Assert.False(turn.NeedsExit(turn.ExitDistance + 1));
        Assert.Empty(TeapotRelayDecisions.StartupCandidates(role, null, [role], configured, settings.GetTeapotDistance, _ => true));
        Assert.Equal(300, distance.PlanGround("连续赶路", point, next, 60, role, 300, true).StartDistance);
    }

    [Fact]
    public void F021FightAllowsDirectEntryButUnresolvedScriptKeepsBrakingDistance()
    {
        var distance = new TeapotTravelDistance();
        var target = new Waypoint { MoveMode = "dash", Action = "fight" };
        var fight = distance.PlanGround("连续赶路", target, null, null, "玛薇卡", 45, false);
        Assert.Equal(0, fight.ExitDistance);
        Assert.False(fight.NeedsExit(10.1));
        Assert.False(fight.NeedsExit(10));
        Assert.False(fight.NeedsExit(45, starting: true));
        Assert.True(distance.PlanGround("精准靠近", target, null, null, "玛薇卡", 45, false).NeedsExit(10));
        target.Action = "combat_script";
        var script = distance.PlanGround("连续赶路", target, null, null, "玛薇卡", 45, false);
        Assert.True(script.NeedsExit(88.8, starting: true));
        Assert.False(script.NeedsExit(112.8, starting: true));
    }

    [Theory]
    [InlineData("玛薇卡")]
    [InlineData("安娜丝塔夏")]
    [InlineData("瓦雷莎")]
    [InlineData("希诺宁")]
    public void WalkCarriesExistingTravelWithoutStartingAndRespectsExitBoundaries(string role)
    {
        var distance = new TeapotTravelDistance();
        var a = new Waypoint { MoveMode = "dash" };
        var b = new Waypoint { MoveMode = "walk" };
        var c = new Waypoint { MoveMode = "dash" };
        bool Stops(Waypoint current, Waypoint next, double length, bool sharp = false) =>
            distance.PlanGround("连续赶路", current, next, length, role, 45, sharp).NeedsExit(1);

        Assert.False(Stops(a, b, 25));
        Assert.False(Stops(b, c, 60));
        Assert.False(TeapotRelayDecisions.CanTravel(role, b.MoveMode, true));
        Assert.True(Stops(a, b, 24.9));
        Assert.True(Stops(b, c, 24.9));
        Assert.True(Stops(a, b, 60, sharp: true));
        Assert.True(Stops(b, c, 60, sharp: true));
        Assert.False(TeapotRelayDecisions.CanContinue("精准靠近", a, b, 60));
        Assert.False(TeapotRelayDecisions.CanContinue("连续赶路", a, b, null));
        Assert.False(TeapotRelayDecisions.CanContinue("连续赶路", a, b, double.NaN));
        c.Action = "fight";
        Assert.True(Stops(b, c, 60));
        b.SyncPointId = "sync";
        Assert.True(Stops(a, b, 60));
    }

    [Theory]
    [InlineData("jump", 45, false)]
    [InlineData("jump", 45.1, true)]
    [InlineData("jump", 49.0, true)]
    [InlineData("fly", 45.1, true)]
    public void MavuikaJumpAndFlightUseConfiguredStartupDistance(string move, double remaining, bool start)
    {
        var distance = new TeapotTravelDistance();
        var candidates = TeapotRelayDecisions.StartupCandidates("玛薇卡", "安娜丝塔夏",
            ["玛薇卡", "安娜丝塔夏"], remaining, name => name == "玛薇卡" ? 45 : 25,
            name => TeapotRelayDecisions.CanTravel(name, move, true));
        Assert.Equal(start, candidates.Contains("玛薇卡"));
        Assert.DoesNotContain("安娜丝塔夏", candidates);
        distance.Publish(remaining, 1000, true);
        Assert.Equal(start, distance.TryRead(1000, 45, out _, out _));
        Assert.True(distance.TryRead(1000, TeapotRelayDecisions.MavuikaMovementMinimum(true, 45, 40), out _, out _));
        Assert.False(distance.TryRead(1301, 45, out _, out _));
    }

    [Theory]
    [InlineData(38, true)] // F042：从冲刺交接，终点指定收翼
    [InlineData(34.9, true)]
    [InlineData(10.1, true)]
    [InlineData(10, false)]
    public void F042RidingIntoFlightDoesNotDismountOrRequireNewSkillDistance(double remaining, bool takeoff)
    {
        var ground = new Waypoint { MoveMode = "dash" };
        var flight = new Waypoint { MoveMode = "fly", Action = "stop_flying", ActionParams = "1500" };
        var next = new Waypoint { MoveMode = "walk", Action = "fight" };
        Assert.True(ContinuousTravelDecisions.CanBridgeMavuika(ground, flight, true));
        Assert.False(TeapotRelayDecisions.ApproachingNonGround("连续赶路", flight, next, 0, remaining,
            "玛薇卡", 45, false, flyEnabled: true, starting: false));
        Assert.False(TeapotRelayDecisions.ApproachingNonGround("连续赶路", flight, next, 0, remaining,
            "玛薇卡", 45, false, flyEnabled: true, starting: true));
        var distance = new TeapotTravelDistance();
        distance.Publish(remaining, 1000, true);
        bool route = TeapotRelayDecisions.IsMavuikaRouteFlight("玛薇卡", flight.MoveMode, true);
        var riding = TeapotRelayDecisions.MavuikaMovementMinimum(true, 45, 40, route);
        Assert.Equal(takeoff, distance.TryRead(1000, riding, out _, out _));
        Assert.False(distance.TryRead(1301, riding, out _, out _));
        Assert.False(distance.TryRead(1000, TeapotRelayDecisions.MavuikaMovementMinimum(false, 45, 40, route), out _, out _));
        Assert.Equal("1500", flight.ActionParams);
    }

    [Theory]
    [InlineData("玛薇卡", "fly", false)]
    [InlineData("安娜丝塔夏", "fly", true)]
    [InlineData("玛薇卡", "jump", true)]
    [InlineData("玛薇卡", "climb", true)]
    public void FlightHandoffExemptionIsOnlyForEnabledMavuikaRouteFlight(string role, string move, bool enabled)
    {
        var point = new Waypoint { MoveMode = move };
        Assert.False(TeapotRelayDecisions.IsMavuikaRouteFlight(role, move, enabled));
        Assert.True(TeapotRelayDecisions.ApproachingNonGround("连续赶路", point, null, null, 20,
            role, 45, false, enabled, starting: false));
    }

    [Fact]
    public void A001SwitchUsesConfiguredDistanceForBothRoles()
    {
        string? Choose(double remaining, string active)
        {
            var candidates = TeapotRelayDecisions.StartupCandidates("玛薇卡", "安娜丝塔夏",
                ["玛薇卡", "安娜丝塔夏"], remaining, name => name == "玛薇卡" ? 45 : 25,
                name => TeapotRelayDecisions.CanTravel(name, "dash", true));
            return TeapotRelayDecisions.Choose(active, candidates, _ => TravelAvailability.Ready);
        }
        Assert.Equal("玛薇卡", Choose(45.1, "玛薇卡"));
        Assert.Equal("玛薇卡", Choose(45.1, "奥黛塔"));
        Assert.Equal("安娜丝塔夏", Choose(45, "玛薇卡"));
        Assert.Equal("安娜丝塔夏", Choose(25.1, "奥黛塔"));
        Assert.Null(Choose(25, "奥黛塔"));
    }

    [Fact]
    public void A003AndA010DoNotBrakeImmediatelyAfterHandoffOrOneFastSample()
    {
        var distance = new TeapotTravelDistance();
        var path = new Waypoint { MoveMode = "dash" };
        var fight = new Waypoint { MoveMode = "walk", Action = "fight" };
        TeapotTravelDistance.GroundPlan Plan() => distance.PlanGround("连续赶路", path, fight, 35, "玛薇卡", 45, true);
        distance.Publish(88.8, 1000, true);
        Assert.False(Plan().NeedsExit(88.8));
        distance.Publish(128.3, 2000, true);
        distance.Publish(119.8, 2100, true);
        Assert.False(Plan().NeedsExit(119.8));
        Assert.True(Plan().NeedsExit(20));
        Assert.False(Plan().NeedsExit(20.1));
        path.PickupTargetCount = new(1, 0);
        Assert.True(Plan().NeedsExit(88.8));
    }

    [Theory]
    [InlineData(50.9, 40, false)] // A003：独立跳飞安全检查仍保留，不把跳飞余量当成下车距离
    [InlineData(47.8, 40, false)]
    [InlineData(70.4, 40, false)]
    [InlineData(70.5, 40, true)]
    [InlineData(60, 60, false)]
    [InlineData(103, 60, true)]
    public void GroundJumpRechecksTravelBeforeFirstPressOnly(double remaining, double speed, bool expected)
    {
        var distance = new TeapotTravelDistance();
        distance.Publish(81.4, 1000, true);
        var previous = new Waypoint { MoveMode = "dash", X = -582.105, Y = 1471.250 };
        var path = new Waypoint { MoveMode = "dash", X = -618.184, Y = 1495.503 };
        var next = new Waypoint { MoveMode = "dash", X = -636.209, Y = 1481.853 };
        bool sharp = ContinuousTravelDecisions.TurnTooSharp(ContinuousTravelDecisions.TurnAngle(previous, path, next), "玛薇卡");
        var plan = distance.PlanGround("连续赶路", path, next, 90, "玛薇卡", 45, sharp);
        Assert.Equal(20, plan.ExitDistance);
        Assert.True(distance.TryRead(1000, plan.StartDistance, out _, out _));
        distance.Publish(remaining + speed / 10, 2400, true);
        distance.Publish(remaining, 2500, true);
        Assert.Equal(expected, distance.CanStartGroundJump(2500, plan.ExitDistance, out var measured, plan.DynamicJumpExit));
        Assert.Equal(remaining, measured);
        Assert.False(distance.CanStartGroundJump(2801, plan.ExitDistance, out _));
        distance.Publish(100, 2900, false);
        Assert.False(distance.CanStartGroundJump(2900, plan.ExitDistance, out _));
    }

    [Theory]
    [InlineData(45, 0, false)]
    [InlineData(45.1, 60, true)]
    [InlineData(74, 0, true)]
    [InlineData(88.1, 22, true)]
    [InlineData(96, 35, true)]
    public void NewSkillAndReboardUseSameFreshDistance(double remaining, double speed, bool expected)
    {
        var distance = new TeapotTravelDistance();
        distance.Publish(remaining + speed / 10, 1000, true);
        distance.Publish(remaining, 1100, true);
        var fight = new Waypoint { MoveMode = "dash", Action = "fight" };
        var plan = distance.PlanGround("连续赶路", fight, null, null, "玛薇卡", 45, false);
        bool CanPress(TeapotMavuikaIcon icon, long now) => TeapotMavuikaRideState.CanStart(icon) &&
            distance.TryRead(now, plan.StartDistance, out _, out _);
        Assert.Equal(expected, CanPress(TeapotMavuikaIcon.Boardable, 1100));
        Assert.Equal(expected, CanPress(TeapotMavuikaIcon.SkillReady, 1100));
        Assert.False(CanPress(TeapotMavuikaIcon.Boardable, 1401));
        Assert.False(CanPress(TeapotMavuikaIcon.Unknown, 1100));
        Assert.False(CanPress(TeapotMavuikaIcon.Cooldown, 1100));
        Assert.False(CanPress(TeapotMavuikaIcon.Riding, 1100));
        distance.Publish(remaining, 1200, false);
        Assert.False(CanPress(TeapotMavuikaIcon.SkillReady, 1200));
    }

    [Fact]
    public void ExitLeadTracksFreshClosingSpeedAndIgnoresDuplicateOrLostFrames()
    {
        var distance = new TeapotTravelDistance();
        distance.Publish(120, 1000, true);
        var slow = distance.PlanGround("连续赶路", "玛薇卡", 45, true);
        distance.Publish(109, 1200, true);
        var fast = distance.PlanGround("连续赶路", "玛薇卡", 45, true);
        Assert.True(fast.ExitDistance > slow.ExitDistance);
        distance.Publish(80, 1200, true);
        Assert.Equal(fast, distance.PlanGround("连续赶路", "玛薇卡", 45, true));
        distance.Publish(80, 1300, false);
        Assert.False(distance.TryRead(1300, -1, out _, out _));
        distance.Publish(77, 1400, true);
        Assert.Equal(slow, distance.PlanGround("连续赶路", "玛薇卡", 45, true));
    }

    [Fact]
    public void LatestDistanceOverridesActionStartupDistance()
    {
        var distance = new TeapotTravelDistance();
        distance.Publish(100, 1000, true);
        Assert.True(distance.TryRead(1010, 45, out var initial, out _));
        distance.Publish(30, 1100, true);
        Assert.False(distance.TryRead(1110, 45, out var current, out var reason));
        Assert.Equal(100, initial!.Distance);
        Assert.Equal(30, current!.Distance);
        Assert.Equal("剩余距离不足", reason);
        distance.Publish(46, 1200, true);
        Assert.True(distance.TryRead(1210, 45, out _, out _));
    }

    [Theory]
    [InlineData(45, 45, false)]
    [InlineData(45.01, 45, true)]
    [InlineData(59, 60, false)]
    [InlineData(600, 45, true)] // 真实稳定的长路段不被固定 500 阈值拒绝
    public void StartupThresholdIsStrictAndIndependent(double actual, double threshold, bool expected)
    {
        var distance = new TeapotTravelDistance();
        distance.Publish(actual, 1000, true);
        Assert.Equal(expected, distance.TryRead(1000, threshold, out _, out _));
    }

    [Fact]
    public void CachedAndRepeatedFramesCannotRefreshActionPermission()
    {
        var distance = new TeapotTravelDistance();
        distance.Publish(100, 1000, true);
        Assert.True(distance.TryRead(1000 + TeapotTravelDistance.MaxAgeMs, 45, out _, out _));
        distance.Publish(100, 1000, true); // 同一 WGC 原始帧，观察时间保持不变
        Assert.False(distance.TryRead(1001 + TeapotTravelDistance.MaxAgeMs, 45, out _, out var stale));
        Assert.Equal("定位帧过期", stale);
        distance.Publish(100, 1500, false); // 锁超时/历史坐标不是本帧匹配
        Assert.False(distance.TryRead(1500, 45, out _, out var invalid));
        Assert.Equal("无有效本帧定位", invalid);
        distance.Publish(80, 1600, true);
        Assert.True(distance.TryRead(1600, 45, out _, out _));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    public void InvalidNumbersCannotAuthorizeInput(double value)
    {
        var distance = new TeapotTravelDistance();
        distance.Publish(value, 1000, true);
        Assert.False(distance.TryRead(1000, 45, out _, out _));
    }

    [Fact]
    public void ExitingOrChangingPointCannotReusePreviousDistance()
    {
        var oldPoint = new TeapotTravelDistance();
        oldPoint.Publish(100, 1000, true);
        var nextPoint = new TeapotTravelDistance();
        oldPoint.Invalidate();
        Assert.False(oldPoint.TryRead(1001, 45, out _, out _));
        Assert.False(nextPoint.TryRead(1001, 45, out _, out _));
        nextPoint.Publish(80, 1100, true);
        Assert.True(nextPoint.TryRead(1100, 45, out _, out _));
        Assert.False(oldPoint.TryRead(1100, 45, out _, out _));
    }

    [Fact]
    public async Task TransferredStartupReadsOnlyNewPointsDistance()
    {
        using var route = new CancellationTokenSource();
        var old = new PathExecutor.TeapotHurryOnState { RelayManaged = true, MovementToken = route.Token };
        var next = new PathExecutor.TeapotHurryOnState { RelayManaged = true, MovementToken = route.Token };
        var actionDistance = old.TravelDistance;
        actionDistance.Publish(90, 1000, true);
        Assert.True(old.TryStartRelayStartupAction(token => Task.Delay(Timeout.Infinite, token), route.Token));
        old.KeepForwardOnDispose = old.KeepStartupOnDispose = true;
        await old.DisposeAsync();
        Assert.False(actionDistance.TryRead(1010, -1, out _, out _));
        old.TransferStartupTo(next);
        next.TravelDistance.Publish(30, 1100, true);
        Assert.Same(actionDistance, next.TravelDistance);
        Assert.True(actionDistance.TryRead(1110, -1, out var current, out _));
        Assert.Equal(30, current!.Distance);
        await next.StopRelayActionAsync(route.Token);
    }

    [Theory]
    [InlineData("精准靠近", 30, false, true, false)]
    [InlineData("精准靠近", 24.9, false, false, true)]
    [InlineData("精准靠近", 29, true, false, true)]
    [InlineData("连续赶路", 30, false, false, false)]
    [InlineData("连续赶路", 30, false, true, false)]
    [InlineData("连续赶路", 20, false, true, true)]
    public void StartupDistanceDoesNotChangeExistingApproachRules(string mode, double distance,
        bool nextHasAction, bool continuousApproach, bool expected) =>
        Assert.Equal(expected, TeapotTravelDistance.LegacyApproach(mode, distance, nextHasAction, "玛薇卡", continuousApproach));

    [Theory]
    [InlineData(false, 3, false, 0)] // 特征模型单独命中下车不能确认摩托
    [InlineData(false, 3, true, 3)] // 实际白/金星形图标不是下车箭头
    [InlineData(true, 1, false, 2)]
    [InlineData(false, 1, false, 3)]
    [InlineData(false, 2, false, 1)]
    [InlineData(false, 4, false, 0)]
    public void MavuikaOnlyDismountArrowConfirmsRide(bool arrow, int icon, bool star, int expected) =>
        Assert.Equal((TeapotMavuikaIcon)expected, TeapotMavuikaRideState.Classify(arrow, icon, star));

    [Fact]
    public async Task SkillCooldownDoesNotBlockReboardingOrResetCastTime()
    {
        var ride = new TeapotMavuikaRideState();
        TeapotMavuikaIcon WithSkillCooldown(TeapotMavuikaIcon icon, long tick) =>
            TeapotMavuikaRideState.NeedsSkillCooldownCheck(icon, ride.AwaitingBoardConfirmation(tick))
                ? TeapotMavuikaIcon.Cooldown : icon;

        var board = WithSkillCooldown(TeapotMavuikaIcon.Boardable, 0);
        Assert.Equal(TeapotMavuikaIcon.Boardable, board);
        Assert.Equal(TeapotMavuikaIcon.Cooldown, WithSkillCooldown(TeapotMavuikaIcon.SkillReady, 0));
        Assert.Equal(TeapotMavuikaIcon.Cooldown, WithSkillCooldown(TeapotMavuikaIcon.Unknown, 0));
        ride.MarkBoardPressed(0);
        Assert.Equal(TeapotMavuikaIcon.Cooldown, WithSkillCooldown(TeapotMavuikaIcon.Boardable, 1999));
        Assert.Equal(TeapotMavuikaIcon.Cooldown, WithSkillCooldown(TeapotMavuikaIcon.Riding, 1999));
        Assert.Equal(board, WithSkillCooldown(TeapotMavuikaIcon.Boardable, 2000));

        long tick = 2000;
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(board, _ => true,
            () => Task.FromResult(TeapotMavuikaIcon.Riding),
            ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
        Assert.Equal(6, result.Presses);
        Assert.False(result.SkillPressSent);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task BoardSequenceUsesFixedTimeBurstBeforeAnyObservation(int initial)
    {
        long tick = 0;
        var presses = new List<long>();
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync((TeapotMavuikaIcon)initial,
            _ => { presses.Add(tick); return true; }, () =>
            {
                Assert.Equal(6, presses.Count); // 整组按键不读取图标，不会被确认边界截断
                Assert.True(tick >= 950);
                return Task.FromResult(tick < 1100 ? TeapotMavuikaIcon.Cooldown : TeapotMavuikaIcon.Riding);
            }, ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(new long[] { 0, 150, 300, 450, 600, 750 }, presses);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
        Assert.Equal(6, result.Presses);
        Assert.Equal(initial == 3, result.SkillPressSent);
    }

    [Theory]
    [InlineData(0, 6)] // 无可靠画面，不在组间盲按
    [InlineData(1, 12)] // 确认未上车，补完整下一组
    [InlineData(3, 12)]
    [InlineData(4, 6)] // CD期间只观察，不发新组
    public async Task BoardSequenceRetriesOnlyAfterGroupAndRespectsTotalDeadline(int after, int expected)
    {
        long tick = 0;
        var presses = new List<long>();
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(TeapotMavuikaIcon.SkillReady,
            _ => { presses.Add(tick); return true; }, () => Task.FromResult((TeapotMavuikaIcon)after),
            ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(expected, presses.Count);
        Assert.Equal(MavuikaBoardOutcome.Unconfirmed, result.Outcome);
        Assert.True(tick >= TeapotMavuikaRideState.BoardStartupMs);
        Assert.True(tick <= TeapotMavuikaRideState.BoardStartupMs + 100);
    }

    [Fact]
    public async Task LateDismountArrowDoesNotCauseAnotherBurstDuringBoardAnimation()
    {
        long tick = 0;
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(TeapotMavuikaIcon.SkillReady,
            _ => true, () => Task.FromResult(tick < 1500 ? TeapotMavuikaIcon.Boardable : TeapotMavuikaIcon.Riding),
            ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
        Assert.Equal(6, result.Presses);
    }

    [Fact]
    public async Task A009JumpWaypointReleasesOrdinaryJumpAfterBoardCancellation()
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true, MavuikaJumpOwned = true };
        point.SoloAction = Task.Delay(Timeout.Infinite, point.RelayToken(CancellationToken.None));
        Assert.True(point.MavuikaJumpBusy);
        Assert.False(point.MavuikaRouteFlightBusy);
        await point.StopRelayActionAsync(CancellationToken.None);
        Assert.False(point.MavuikaJumpBusy);
        Assert.False(point.MavuikaJumpOwned);
    }

    [Fact]
    public async Task LostFirstGroupContinuesSecondCompleteGroupWithoutRepeatingStartupDecision()
    {
        long tick = 0;
        int presses = 0;
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(TeapotMavuikaIcon.SkillReady,
            _ => { presses++; return true; }, () => Task.FromResult(presses < 12
                ? TeapotMavuikaIcon.Boardable : TeapotMavuikaIcon.Riding),
            ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(12, presses);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
        Assert.True(tick < TeapotMavuikaRideState.BoardStartupMs);
    }

    [Theory]
    [InlineData(false, 75, 100, false, false)]
    [InlineData(true, 75, 100, false, true)]
    [InlineData(true, 75, 75, false, false)]
    [InlineData(true, 0, 100, false, false)]
    [InlineData(true, 75, 100, true, false)]
    public void MavuikaGroundJumpRespectsFlightSwitchAndDistance(bool flyEnabled, int threshold,
        double distance, bool isFlying, bool expected) =>
        Assert.Equal(expected, MwkFlyJumpDecisions.ShouldTriggerMwkFlyJump(flyEnabled, threshold, distance, isFlying));

    [Fact]
    public async Task BoardSequenceUsesStartupDistanceOnlyForFirstPress()
    {
        long tick = 1000;
        var distance = new TeapotTravelDistance();
        distance.Publish(65, tick, true);
        bool jumpAuthorized = distance.TryRead(tick, 60, out _, out _);
        var presses = new List<int>();
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(TeapotMavuikaIcon.SkillReady, press =>
        {
            if (press == 1 && !distance.TryRead(tick, 45, out _, out _)) return false;
            presses.Add(press);
            return true;
        }, () => Task.FromResult(TeapotMavuikaIcon.Riding), ms =>
        {
            tick += ms;
            distance.Publish(43.2, 1000, true); // 已跌破45且帧过期，不能拆散已开始的序列
            return Task.CompletedTask;
        }, () => tick);
        Assert.Equal(Enumerable.Range(1, 6), presses);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
        // 第一次判断65已批准跳飞，等上车后43.2仍执行本次动作；真正制动区例外。
        distance.Publish(43.2, tick, true);
        Assert.True(jumpAuthorized);
        Assert.False(distance.TryRead(tick, 60, out _, out _));
        var jumps = new List<int>();
        await MwkFlyJumpDecisions.RunJumpSequenceAsync(press =>
        {
            if (!jumpAuthorized || !distance.CanContinueStartedJump(tick, 40, false)) return false;
            jumps.Add(press);
            return true;
        }, ms => { tick += ms; return Task.CompletedTask; });
        Assert.Equal(new[] { 1, 2, 3, 4 }, jumps);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(4, false)]
    [InlineData(2, true)]
    public async Task NoNewBoardSequenceWhenAlreadyRidingOrNotReady(int initial, bool confirmed)
    {
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync((TeapotMavuikaIcon)initial,
            _ => throw new InvalidOperationException("未授权不得按E"), () => throw new InvalidOperationException(),
            _ => Task.CompletedTask, () => 0);
        Assert.Equal(0, result.Presses);
        Assert.Equal(confirmed ? MavuikaBoardOutcome.Confirmed : MavuikaBoardOutcome.Unconfirmed, result.Outcome);
    }

    [Theory]
    [InlineData(true, 0, true)] // 飞行路点确认上车后直接接入计划飞行
    [InlineData(true, 1, false)]
    [InlineData(true, 2, false)]
    [InlineData(false, 0, false)] // 地面上车不进入路线飞行
    public void OnlyConfirmedBoardContinuesIntoRequestedRouteFlight(bool requested, int outcome, bool expected) =>
        Assert.Equal(expected, new MavuikaBoardResult(6, (MavuikaBoardOutcome)outcome, true).ContinueIntoRouteFlight(requested));

    [Theory]
    [InlineData(255, 255, 255, true)]
    [InlineData(254, 255, 255, false)]
    [InlineData(255, 250, 255, false)]
    [InlineData(255, 255, 0, false)]
    public void MotorcycleFlightUsesOnlyOriginalWhitePixel(byte blue, byte green, byte red, bool expected) =>
        Assert.Equal(expected, MwkFlyJumpDecisions.IsWhitePoint(blue, green, red));

    [Theory]
    [InlineData("1800", "2124")] // A010
    [InlineData("1500", "1770")] // A014
    [InlineData("3000", "3450")]
    [InlineData("1000", "1200")]
    [InlineData("", "1000")]
    [InlineData(null, "1000")]
    public void OriginalDescentDelayIsAppliedToTheFlightPoint(string? original, string expected) =>
        Assert.Equal(expected, MwkFlyJumpDecisions.DescentTime(original));

    [Theory]
    [InlineData(49.4, 17.1, false)] // F028：计划 0ms
    [InlineData(51.8, 23.3, false)] // F026：计划 10ms
    [InlineData(57.1, 48.8, false)] // F027：计划 80ms
    [InlineData(70.2, 48.4, false)] // 上车后已进入短段
    [InlineData(100, 60, false)]
    [InlineData(100, 60.1, true)]
    [InlineData(147.8, 130.1, true)]
    public async Task FlightRechecksRemainingDistanceBeforeSendingAnyMotorcycleJump(double initial, double remaining, bool expected)
    {
        var point = new PathExecutor.TeapotHurryOnState { MavuikaGlideReady = true };
        long now = 1000;
        int presses = 0;
        int planned = point.PlanMavuikaRouteFlight(initial, true, true);
        point.TravelDistance.Publish(initial, now, true);
        Task Wait(int ms, CancellationToken token)
        {
            now += ms;
            point.TravelDistance.Publish(remaining, now, true);
            return Task.CompletedTask;
        }
        Assert.Equal(expected, await MwkFlyJumpDecisions.RunRouteFlightAsync(planned, 600, 200, () => true,
            () => point.TryTakeOverFlight(planned, now, () => presses++), () => presses++, Wait, () => now, CancellationToken.None));
        Assert.Equal(expected ? 2 : 0, presses);
        Assert.True(point.MavuikaRouteHandled);
        Assert.False(point.TryTakeOverFlight(planned, now, () => presses++));
    }

    [Fact]
    public void OrdinaryGlideAndMotorcycleCannotBothPressOnTheSameFrame()
    {
        var pending = new TaskCompletionSource<bool>();
        var point = new PathExecutor.TeapotHurryOnState { MavuikaGlideReady = true, MavuikaRouteFlightOwned = true, SoloAction = pending.Task };
        int presses = 0;
        long now = Environment.TickCount64;
        point.TravelDistance.Publish(90, now, true);
        Assert.True(point.TrySendGlideJump(now, () => presses++));
        Assert.False(point.TryTakeOverFlight(900, now, () => presses++));
        Assert.Equal(1, presses);
        now = Environment.TickCount64 + 150;
        point.TravelDistance.Publish(85, now, true);
        Assert.True(point.TryTakeOverFlight(900, now, () => presses++));
        Assert.False(point.TrySendGlideJump(now, () => presses++));
        Assert.Equal(2, presses);
        pending.SetResult(true);
    }

    [Fact]
    public void TakeoverRejectsStaleDistanceAndRecentOrdinaryJumpWithoutConsumingTheFlight()
    {
        var point = new PathExecutor.TeapotHurryOnState { MavuikaGlideReady = true };
        int presses = 0;
        point.TravelDistance.Publish(100, 1000, true);
        Assert.False(point.TryTakeOverFlight(900, 1301, () => presses++));
        point.TravelDistance.Publish(90, 1301, true);
        point.MarkMavuikaJump(1301);
        Assert.False(point.TryTakeOverFlight(900, 1302, () => presses++));
        Assert.False(point.MavuikaRouteHandled);
        Assert.Equal(0, presses);
        Assert.True(point.TryTakeOverFlight(900, 1451, () => presses++));
        Assert.Equal(1, presses);
    }

    [Theory]
    [InlineData(270, 0, 270, true)]
    [InlineData(900, 0, 900, true)]
    [InlineData(2100, 0, 2100, true)]
    [InlineData(2100, 1, 800, false)]
    [InlineData(2100, 2, 1000, false)]
    [InlineData(700, 1, 700, false)]
    public async Task RouteFlightRechecksWhiteAndOnlyFinishesWithFlightEvidence(int planned, int lostAt, int duration, bool finish)
    {
        long elapsed = 0;
        var samples = new List<long>();
        var jumps = new List<long>();
        bool? Read()
        {
            samples.Add(elapsed);
            return lostAt == 0 || samples.Count - 1 < lostAt;
        }
        Task Wait(int ms, CancellationToken token) { elapsed += ms; return Task.CompletedTask; }
        Assert.True(await MwkFlyJumpDecisions.RunRouteFlightAsync(planned, 600, 200, Read,
            () => { jumps.Add(elapsed); return true; }, () => jumps.Add(elapsed), Wait, () => elapsed, CancellationToken.None));
        Assert.Equal(finish ? new long[] { 480, 480 + duration } : new long[] { 480 }, jumps);
        Assert.Equal(480, samples[0]);
        if (lostAt > 0) Assert.Equal(lostAt + 2, samples.Count);
        Assert.Equal(480 + duration, elapsed);
    }

    [Fact]
    public async Task WhitePointReturningOnNextSampleKeepsTheOriginalFlightTimer()
    {
        int elapsed = 0, samples = 0, finishes = 0;
        await MwkFlyJumpDecisions.RunRouteFlightAsync(900, 600, 200, () => ++samples != 2,
            () => true, () => finishes++, (ms, _) => { elapsed += ms; return Task.CompletedTask; },
            () => elapsed, CancellationToken.None);
        Assert.Equal(3, samples);
        Assert.Equal(1380, elapsed);
        Assert.Equal(1, finishes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task NoWhitePointLeavesOrdinaryGlideInControl(bool? white)
    {
        int elapsed = 0;
        int jumps = 0;
        Assert.False(await MwkFlyJumpDecisions.RunRouteFlightAsync(900, 600, 200, () => white,
            () => { jumps++; return true; }, () => jumps++, (ms, _) => { elapsed += ms; return Task.CompletedTask; },
            () => elapsed, CancellationToken.None));
        Assert.Equal(480, elapsed);
        Assert.Equal(0, jumps);
    }

    [Fact]
    public async Task UnavailableFrameDuringFlightDoesNotEndTheTimerEarly()
    {
        int elapsed = 0, samples = 0, finishes = 0;
        await MwkFlyJumpDecisions.RunRouteFlightAsync(900, 600, 200, () => ++samples == 1 ? true : null,
            () => true, () => finishes++, (ms, _) => { elapsed += ms; return Task.CompletedTask; },
            () => elapsed, CancellationToken.None);
        Assert.Equal(3, samples);
        Assert.Equal(1380, elapsed);
        Assert.Equal(1, finishes);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    public async Task CancellingFlightStopsAllFurtherJumpInput(int cancelAt, int expected)
    {
        using var route = new CancellationTokenSource();
        int elapsed = 0, waits = 0, jumps = 0;
        if (cancelAt == 0) route.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MwkFlyJumpDecisions.RunRouteFlightAsync(
            900, 600, 200, () => true, () => { jumps++; return true; }, () => jumps++, (ms, token) =>
            {
                elapsed += ms;
                if (++waits == cancelAt) route.Cancel();
                return Task.CompletedTask;
            }, () => elapsed, route.Token));
        Assert.Equal(expected, jumps);
    }

    [Fact]
    public void C006GroundJumpReservesTravelForExitAfterBoarding()
    {
        var distance = new TeapotTravelDistance();
        distance.Publish(70, 1000, true);
        Assert.False(distance.CanStartGroundJump(1000, 40, out _, dynamicExit: true));
        distance.Publish(90, 1200, true);
        Assert.True(distance.CanStartGroundJump(1200, 40, out _, dynamicExit: true));
        distance.Publish(78, 1400, true);
        Assert.False(distance.CanStartGroundJump(1400, 40, out _, dynamicExit: true));
    }

    [Fact]
    public void F017RouteJumpAllowsClimbingButNotFlightOrRepeatedSkillJump()
    {
        var point = new PathExecutor.TeapotHurryOnState();
        Assert.False(point.CanSendRouteJump(MotionStatus.Fly, true));
        Assert.False(point.CanSendRouteJump(MotionStatus.Normal, false));
        Assert.False(point.CanSendRouteJump(MotionStatus.Climb, false));
        Assert.True(point.CanSendRouteJump(MotionStatus.Normal, true));
        Assert.True(point.CanSendRouteJump(MotionStatus.Climb, true));
        point.GroundJumpSent = true;
        Assert.False(point.CanSendRouteJump(MotionStatus.Normal, true));
        Assert.False(point.CanSendRouteJump(MotionStatus.Climb, true));
        Assert.True(new PathExecutor.TeapotHurryOnState().CanSendRouteJump(MotionStatus.Normal, true));
    }

    [Fact]
    public void ClimbingRouteJumpWaitsForTravelInputAndExitConfirmation()
    {
        var action = new TaskCompletionSource<bool>();
        var point = new PathExecutor.TeapotHurryOnState { SoloAction = action.Task };
        Assert.False(point.CanSendRouteJump(MotionStatus.Climb, true));
        action.SetResult(true);
        point.TravelStopRequested = true;
        Assert.False(point.CanSendRouteJump(MotionStatus.Climb, true));
        point.TravelStopRequested = false;
        point.ObserveSkillTravel(true, 1000, false);
        Assert.False(point.CanSendRouteJump(MotionStatus.Climb, true));
        point.ObserveSkillTravel(false, 1100, true);
        point.ObserveSkillTravel(false, 1300, true);
        Assert.True(point.CanSendRouteJump(MotionStatus.Climb, true));
    }

    [Fact]
    public void F020GlideDoesNotRepeatOnStationaryOrStaleFrames()
    {
        var point = new PathExecutor.TeapotHurryOnState();
        Assert.True(point.TryOrdinaryGlide(38, 1000, true));
        Assert.False(point.TryOrdinaryGlide(38, 1000, true));
        Assert.True(point.TryOrdinaryGlide(38, 1350, true));
        Assert.False(point.TryOrdinaryGlide(38, 1700, true));
        Assert.False(point.TryOrdinaryGlide(36.4, 2050, true));
        Assert.True(point.TryOrdinaryGlide(32.8, 2400, true));
        Assert.False(point.TryOrdinaryGlide(30.9, 2750, false));
        Assert.True(point.TryOrdinaryGlide(30.9, 3100, true));
    }

    [Fact]
    public void OrdinaryGlideWaitsForANewFrameAfterMotorcycleFinishJump()
    {
        var point = new PathExecutor.TeapotHurryOnState();
        Assert.False(point.MavuikaJumpSettling(100));
        point.MarkMavuikaJump(1000);
        Assert.True(point.MavuikaJumpSettling(990));
        Assert.True(point.MavuikaJumpSettling(1149));
        Assert.False(point.MavuikaJumpSettling(1150));
    }

    [Fact]
    public void OrdinaryGlideRunsWhileWaitingForWhiteAndResumesAfterMotorcycleFinish()
    {
        var action = new TaskCompletionSource<bool>();
        var point = new PathExecutor.TeapotHurryOnState { MavuikaRouteFlightOwned = true, SoloAction = action.Task };
        Assert.True(point.BlockOrdinaryGlideJump(1000)); // 上车中
        point.MavuikaGlideReady = true;
        Assert.False(point.BlockOrdinaryGlideJump(1000)); // 等待白点
        point.MavuikaGlideReady = false;
        point.MavuikaRouteHandled = true;
        Assert.True(point.BlockOrdinaryGlideJump(2000)); // 计时中
        point.MarkMavuikaJump(2000);
        action.SetResult(true);
        Assert.True(point.BlockOrdinaryGlideJump(2149));
        Assert.False(point.BlockOrdinaryGlideJump(2150));
    }

    [Fact]
    public async Task RouteFlightOwnsOrdinarySpaceUntilTheCurrentActionEnds()
    {
        using var route = new CancellationTokenSource();
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true, MavuikaRouteFlightOwned = true };
        point.SoloAction = Task.Delay(Timeout.Infinite, point.RelayToken(route.Token));
        Assert.True(point.MavuikaRouteFlightBusy);
        Assert.False(point.CanTransferStartup); // 计划飞行捕获当前路点，不可跨点迁移
        await point.StopRelayActionAsync(route.Token);
        Assert.False(point.MavuikaRouteFlightBusy);
        Assert.False(point.MavuikaRouteFlightOwned);
        Assert.True(point.SoloAction.IsCompletedSuccessfully);
        Assert.False(route.IsCancellationRequested);
    }

    [Theory]
    [InlineData(195, 4500)] // 狗粮首个飞行点旧日志
    [InlineData(82, 900)]
    [InlineData(60, 80)]
    [InlineData(50, 0)]
    [InlineData(221, 5900)]
    public void RouteFlightPreservesOriginalDistanceTiming(double distance, int milliseconds) =>
        Assert.Equal(milliseconds, MwkFlyJumpDecisions.RouteFlightTime(distance));

    [Theory]
    [InlineData(76.4, 65.1, 500)]
    [InlineData(126.4, 96.5, 2400)]
    [InlineData(92.9, 69.9, 900)]
    [InlineData(87.8, 61.1, 900)]
    [InlineData(81.2, 57.6, 900)]
    [InlineData(67.6, 52.8, 270)]
    [InlineData(136, 108.2, 2400)]
    [InlineData(70.1, 56.9, 500)]
    [InlineData(154.3, 130.1, 3500)]
    [InlineData(81.7, 61.1, 900)]
    [InlineData(87.2, 72.5, 900)]
    public void SmallMonsterFlyPointKeepsStartupTimingAfterBoarding(double initial, double afterBoarding, int expected)
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        point.TravelDistance.Publish(initial, 1000, true);
        int planned = point.PlanMavuikaRouteFlight(initial, requested: true, owned: true);
        point.TravelDistance.Publish(afterBoarding, 2500, true);
        Assert.True(point.TravelDistance.TryRead(2500, 10, out var latest, out _));
        Assert.Equal(expected, planned);
        Assert.True(planned > MwkFlyJumpDecisions.RouteFlightTime(latest!.Distance));
        Assert.True(point.MavuikaRouteFlightOwned);
    }

    [Fact]
    public void FlightPlanDoesNotAuthorizeUnsafeTakeoffOrClaimGroundJump()
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        Assert.Equal(0, point.PlanMavuikaRouteFlight(126.4, requested: false, owned: true));
        Assert.False(point.MavuikaRouteFlightOwned);
        Assert.Equal(2400, point.PlanMavuikaRouteFlight(126.4, requested: true, owned: true));
        point.TravelDistance.Publish(6, 1000, true);
        Assert.False(point.TravelDistance.TryRead(1000, 6, out _, out _));
        point.TravelDistance.Publish(10, 1100, true);
        Assert.False(point.TravelDistance.TryRead(1100, 10, out _, out _));
        point.TravelDistance.Publish(90, 1200, true);
        Assert.False(point.TravelDistance.TryRead(1501, 10, out _, out _));
    }

    [Theory]
    [InlineData("提前到点")]
    [InlineData("接近节点")]
    public async Task FlightStopReasonIsVisibleDuringCancellationOnly(string reason)
    {
        using var route = new CancellationTokenSource();
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        int planned = point.PlanMavuikaRouteFlight(126.4, requested: true, owned: true);
        var token = point.RelayToken(route.Token);
        string? observed = null;
        async Task WaitForFlightAsync()
        {
            try { await Task.Delay(planned, token); }
            finally { observed = point.FlightStopReason; }
        }
        point.SoloAction = WaitForFlightAsync();
        await point.StopRelayActionAsync(route.Token, flightStopReason: reason);
        Assert.Equal(reason, observed);
        Assert.Null(point.FlightStopReason);
        Assert.False(point.MavuikaRouteFlightBusy);
        Assert.False(route.IsCancellationRequested);
    }

    [Fact]
    public async Task StopDuringFixedSequencePreventsFurtherE()
    {
        long tick = 0;
        int presses = 0;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await TeapotMavuikaRideState.RunBoardSequenceAsync(TeapotMavuikaIcon.SkillReady,
                _ => { presses++; return true; }, () => Task.FromResult(TeapotMavuikaIcon.Unknown), ms =>
                {
                    tick += ms;
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }, () => tick));
        Assert.Equal(1, presses);
    }

    [Theory]
    [InlineData(113.8, 101.1)] // A032
    [InlineData(175.5, 165.6)] // B017
    public async Task SwitchArrowBeforeFirstEDoesNotTriggerAnUnmountedJump(double initial, double remaining)
    {
        var ride = new TeapotMavuikaRideState();
        var actions = new List<string>();
        long tick = 1000;
        var first = ride.FilterTravelIcon(TeapotMavuikaIcon.Riding, tick);
        Assert.Equal(TeapotMavuikaIcon.Unknown, first);
        Assert.True(ride.PendingArrow);
        Assert.False(ride.Observe(first, tick));
        Assert.True(MwkFlyJumpDecisions.ShouldTriggerMwkFlyJump(true, 60, initial, false));
        tick += 150;
        var ready = ride.FilterTravelIcon(TeapotMavuikaIcon.Boardable, tick);
        Assert.False(ride.PendingArrow);
        Assert.True(TeapotMavuikaRideState.CanStart(ready));
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(ready, _ =>
        {
            ride.MarkBoardPressed(tick);
            actions.Add("E");
            return true;
        }, () => Task.FromResult(TeapotMavuikaIcon.Riding), ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
        Assert.True(ride.Observe(ride.FilterTravelIcon(TeapotMavuikaIcon.Riding, tick), tick));
        Assert.True(MwkFlyJumpDecisions.ShouldTriggerMwkFlyJump(true, 60, remaining, false));
        await MwkFlyJumpDecisions.RunJumpSequenceAsync(_ => { actions.Add("跳"); return true; }, _ => Task.CompletedTask);
        Assert.Equal(new[] { "E", "E", "E", "E", "E", "E", "跳", "跳", "跳", "跳" }, actions);
    }

    [Theory]
    [InlineData(477)] // B016
    [InlineData(524)] // B015
    public void StopClearsOldRidingEvidenceAndRejectsTransientArrows(int delay)
    {
        var ride = new TeapotMavuikaRideState();
        ride.Observe(TeapotMavuikaIcon.Riding, 100);
        ride.Reset();
        Assert.Equal(TeapotMavuikaIcon.Unknown, ride.FilterTravelIcon(TeapotMavuikaIcon.Riding, delay));
        Assert.Equal(TeapotMavuikaIcon.Unknown, ride.FilterTravelIcon(TeapotMavuikaIcon.Riding, delay));
        Assert.Equal(TeapotMavuikaIcon.Boardable, ride.FilterTravelIcon(TeapotMavuikaIcon.Boardable, delay + 130));
        Assert.False(ride.Active);
        Assert.False(ride.PendingArrow);
    }

    [Fact]
    public void PendingArrowDefersOrdinaryJumpOnlyForTheSameFrame()
    {
        var point = new PathExecutor.TeapotHurryOnState();
        long tick = Environment.TickCount64;
        point.HoldMavuikaSpace(tick);
        Assert.True(point.HoldingMavuikaSpace(tick));
        Assert.False(point.HoldingMavuikaSpace(tick + 1));
        point.HoldMavuikaSpace(tick - 600);
        Assert.False(point.HoldingMavuikaSpace(tick - 600));
    }

    [Fact]
    public void JumpExitDoesNotImmediatelyPressEAgainAtTheNextPoint()
    {
        var ride = new TeapotMavuikaRideState();
        ride.MarkDismount(1000);
        Assert.True(ride.DismountSettling(1690)); // A032 跳跃点与下一点停车仅隔 690ms
        Assert.True(ride.DismountSettling(2199));
        Assert.False(ride.DismountSettling(2200));
        ride.MarkDismount(3000);
        ride.Reset();
        Assert.False(ride.DismountSettling(3100));
    }

    [Fact]
    public void AlreadyMountedCanContinueAfterStableIndependentFramesWithoutAnE()
    {
        var ride = new TeapotMavuikaRideState();
        TeapotMavuikaIcon Frame(long tick) => ride.FilterTravelIcon(TeapotMavuikaIcon.Riding, tick);
        Assert.Equal(TeapotMavuikaIcon.Unknown, Frame(100));
        Assert.Equal(TeapotMavuikaIcon.Unknown, Frame(600)); // 旧帧不能拼接
        Assert.Equal(TeapotMavuikaIcon.Unknown, Frame(850));
        Assert.Equal(TeapotMavuikaIcon.Unknown, Frame(850));
        Assert.True(ride.Observe(Frame(1100), 1100));
        Assert.Equal(TeapotMavuikaIcon.Riding, Frame(1200));
        Assert.False(ride.PendingArrow);
    }

    [Fact]
    public void BoardPressProtectionSurvivesCancelledPointActionUntilConfirmationWindowExpires()
    {
        var ride = new TeapotMavuikaRideState();
        Assert.False(ride.AwaitingBoardConfirmation(1000));
        ride.MarkBoardPressed(1000);
        Assert.True(ride.AwaitingBoardConfirmation(1100));
        ride.Observe(TeapotMavuikaIcon.Unknown, 1200);
        Assert.True(ride.AwaitingBoardConfirmation(2999));
        Assert.False(ride.AwaitingBoardConfirmation(3000));
        ride.MarkBoardPressed(4000);
        Assert.True(ride.AwaitingBoardConfirmation(4100));
        Assert.True(ride.Observe(TeapotMavuikaIcon.Riding, 4200));
        Assert.False(ride.AwaitingBoardConfirmation(4200)); // 已确认实际在车上，允许必要的路线退出
        ride.MarkBoardPressed(5000);
        ride.Reset(); // 实际角色/战斗变化，旧上车证据不得泄漏
        Assert.False(ride.AwaitingBoardConfirmation(5100));
    }

    [Fact]
    public void MavuikaRideSurvivesBriefLossAndRepeatedFramesAndRequiresStableExit()
    {
        var ride = new TeapotMavuikaRideState();
        Assert.True(ride.Observe(TeapotMavuikaIcon.Riding, 1000));
        Assert.True(ride.Observe(TeapotMavuikaIcon.Unknown, 1100));
        Assert.True(ride.Observe(TeapotMavuikaIcon.Unknown, 1200));
        Assert.True(ride.Observe(TeapotMavuikaIcon.Unknown, 1300));
        Assert.True(ride.Observe(TeapotMavuikaIcon.Unknown, 1300)); // 同一帧重复读取不计数
        Assert.False(ride.CanProbeCooldown);
        Assert.True(ride.Observe(TeapotMavuikaIcon.Riding, 1400)); // 复现日志中 0.3 秒恢复
        Assert.False(ride.Missing);
        Assert.True(ride.Observe(TeapotMavuikaIcon.Boardable, 1500));
        Assert.True(ride.Observe(TeapotMavuikaIcon.Boardable, 1800));
        Assert.False(ride.Observe(TeapotMavuikaIcon.Boardable, 2000));
        ride.Reset();
        Assert.False(ride.Active);
    }

    [Fact]
    public void MavuikaRideRequiresSustainedCooldownWhiteBlocksAndDiscardsOnRecovery()
    {
        var ride = new TeapotMavuikaRideState();
        ride.Observe(TeapotMavuikaIcon.Riding, 1000);
        ride.Observe(TeapotMavuikaIcon.Unknown, 1100);
        ride.Observe(TeapotMavuikaIcon.Cooldown, 1300);
        Assert.False(ride.ConfirmCooldown(true, 1300)); // 失识宽限未结束
        ride.Observe(TeapotMavuikaIcon.Cooldown, 1600);
        Assert.True(ride.CanProbeCooldown);
        Assert.False(ride.ConfirmCooldown(true, 1600));
        Assert.False(ride.ConfirmCooldown(true, 1600)); // 同一原始帧只算一次
        Assert.True(ride.Observe(TeapotMavuikaIcon.Riding, 1700));
        ride.Observe(TeapotMavuikaIcon.Unknown, 1800);
        ride.Observe(TeapotMavuikaIcon.Cooldown, 2000);
        ride.Observe(TeapotMavuikaIcon.Cooldown, 2300);
        Assert.False(ride.ConfirmCooldown(true, 2300));
        ride.Observe(TeapotMavuikaIcon.Unknown, 2400);
        Assert.False(ride.ConfirmCooldown(false, 2400)); // 孤立白块不能确认退出
        ride.Observe(TeapotMavuikaIcon.Cooldown, 2500);
        Assert.False(ride.ConfirmCooldown(true, 2500));
        ride.Observe(TeapotMavuikaIcon.Cooldown, 2800);
        Assert.False(ride.ConfirmCooldown(true, 2800));
        ride.Observe(TeapotMavuikaIcon.Cooldown, 3000);
        Assert.True(ride.ConfirmCooldown(true, 3000));
        Assert.False(ride.Active);
    }

    [Theory]
    [InlineData(true, 45, 0, 10)]
    [InlineData(true, 90, 40, 40)]
    [InlineData(false, 45, 0, 45)]
    [InlineData(false, 20, 40, 20)]
    public void RidingAccelerationUsesRouteBrakingInsteadOfStartupDistance(bool riding, int startup, double approach, double expected) =>
        Assert.Equal(expected, TeapotRelayDecisions.MavuikaMovementMinimum(riding, startup, approach));

    [Theory]
    [InlineData(56.2, true, 40, 4)] // 实际日志：60启动后56.2，仍应完成四跳
    [InlineData(30, true, 40, 1)] // 真正的路线制动区才提前停止
    [InlineData(30, true, 0, 4)] // 兼容直线路段不因低于启动距离停止
    [InlineData(100, false, 40, 4)] // 短暂失识不拆散既已授权的跳跃序列
    [InlineData(5, true, 0, 1)]
    public async Task JumpSequenceOnlyStopsForRealApproachNotStartupThreshold(double nextDistance, bool matched, int approach, int expectedPresses)
    {
        long tick = 1000;
        var distance = new TeapotTravelDistance();
        var presses = new List<int>();
        distance.Publish(60.1, tick, true);
        await MwkFlyJumpDecisions.RunJumpSequenceAsync(press =>
        {
            if (press == 1 ? !distance.TryRead(tick, 60, out _, out _)
                : !distance.CanContinueStartedJump(tick, approach, false)) return false;
            presses.Add(press);
            return true;
        }, ms =>
        {
            tick += ms;
            distance.Publish(nextDistance, tick, matched);
            return Task.CompletedTask;
        });
        Assert.Equal(Enumerable.Range(1, expectedPresses), presses);
        Assert.False(distance.CanContinueStartedJump(tick, approach, true));
    }

    [Fact]
    public async Task JumpSequenceKeepsOriginalTimingWhileAllFourPressesAreEligible()
    {
        long tick = 1000;
        var distance = new TeapotTravelDistance();
        var presses = new List<int>();
        var waits = new List<int>();
        distance.Publish(120, tick, true);
        await MwkFlyJumpDecisions.RunJumpSequenceAsync(press =>
        {
            if (!distance.TryRead(tick, 60, out _, out _)) return false;
            presses.Add(press);
            return true;
        }, ms =>
        {
            waits.Add(ms);
            tick += ms;
            distance.Publish(120 - 10 * presses.Count, tick, true);
            return Task.CompletedTask;
        });
        Assert.Equal(new[] { 1, 2, 3, 4 }, presses);
        Assert.Equal(new[] { 150, 100, 10, 150 }, waits);
    }

    [Fact]
    public void CancelledApproachSwitchStopsBeforeReadingGameOrSendingInput()
    {
        // 不建立游戏上下文；取消必须在截图或访问角色数据前生效。
        var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => avatar.TrySwitch2(5, actionToken: stop.Token));
    }

    [Fact]
    public async Task NonGroundMavuikaActionCanBeCancelledAndReownedWithoutCancellingRoute()
    {
        using var route = new CancellationTokenSource();
        var point = new PathExecutor.TeapotHurryOnState { ManagedMavuika = true, MovementToken = route.Token };
        var token = point.RelayToken(route.Token);
        point.SoloAction = Task.Delay(Timeout.Infinite, token);
        point.RequestHurryStop();
        await point.StopRelayActionAsync(route.Token);
        Assert.True(token.IsCancellationRequested);
        Assert.False(route.IsCancellationRequested);
        Assert.True(point.SoloAction.IsCompletedSuccessfully);
        Assert.False(point.RelayToken(route.Token).IsCancellationRequested);
        await point.StopRelayActionAsync(route.Token);
    }
}
