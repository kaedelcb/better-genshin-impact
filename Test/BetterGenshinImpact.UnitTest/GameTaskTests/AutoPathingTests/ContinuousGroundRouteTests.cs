using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.AutoPathing.ContinuousGroundRoute;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class ContinuousGroundRouteTests
{
    private static WaypointForTrack Point(double x, double y = 100, string type = "path", string move = "dash", string action = "")
    {
        var point = (WaypointForTrack)RuntimeHelpers.GetUninitializedObject(typeof(WaypointForTrack));
        point.MapName = "A";
        point.MapMatchMethod = "B";
        point.X = x;
        point.Y = y;
        point.Type = type;
        point.MoveMode = move;
        point.Action = action;
        return point;
    }

    [Theory]
    [InlineData("玛薇卡", 45)]
    [InlineData("安娜丝塔夏", 25)]
    [InlineData("瓦雷莎", 45)]
    [InlineData("希诺宁", 45)]
    public void StartsAcrossDenseNodesAndDoesNotCrossPrecisionBoundary(string role, int configured)
    {
        WaypointForTrack[] points = [Point(100), Point(115, move: "run"), Point(135), Point(170),
            Point(250), Point(350, type: "target"), Point(700)];
        var distance = new TeapotTravelDistance();
        var span = LookAhead(points, 1, role, _ => false);
        Assert.Equal(Boundary.Precision, span.End);
        Assert.Equal(4, span.Points);
        Assert.Equal(235, span.Ahead);
        var plan = distance.PlanGround(span, role, configured);
        distance.Publish(15, 1000, true);
        Assert.True(distance.TryStart(1000, plan, role, out var remaining));
        Assert.Equal(250, remaining);
        Assert.False(plan.NeedsExit(1));
        Assert.False(distance.TryStart(1301, plan, role, out _));
        distance.Invalidate();
        Assert.False(distance.TryStart(1001, plan, role, out _));
        distance.Publish(15, 1100, false);
        Assert.False(distance.TryStart(1100, plan, role, out _));
        var final = distance.PlanGround(LookAhead(points, 5, role, _ => false), role, configured);
        Assert.True(final.NeedsExit(final.ExitDistance));
        Assert.False(final.NeedsExit(final.ExitDistance + 0.1));
        Assert.False(ContinuousTravelDecisions.CanCarry("连续赶路", points[5], points[6], points[6], true, true, false));
    }

    [Fact]
    public void SameRouteKeepsSkillUntilActualPrecisionStoppingZone()
    {
        WaypointForTrack[] points = [Point(100), Point(120), Point(140, type: "target")];
        var distance = new TeapotTravelDistance();
        var plan = distance.PlanGround(LookAhead(points, 1, "安娜丝塔夏", _ => false), "安娜丝塔夏", 25);
        Assert.Equal(25, plan.ExitDistance);
        Assert.Equal(5, plan.LocalExitDistance);
        Assert.False(plan.NeedsExit(6));
        Assert.True(plan.NeedsExit(5));
        distance.Publish(10, 1000, true);
        Assert.False(distance.TryStart(1000, plan, "安娜丝塔夏", out var remaining));
        Assert.Equal(30, remaining);
        Assert.False(plan.NeedsExit(10));
        distance.Publish(6, 1100, true);
        plan = distance.PlanGround(LookAhead(points, 1, "安娜丝塔夏", _ => false), "安娜丝塔夏", 25);
        Assert.Equal(34, plan.ExitDistance);
        Assert.True(plan.NeedsExit(6));
    }

    [Fact]
    public void IceSprintUsesFreshStoppingPlanAfterHandoffNotOldStartupMinimum()
    {
        var distance = new TeapotTravelDistance();
        var route = new Span(20, 1, Boundary.Precision, 0);
        distance.Publish(10, 1000, true, route);
        Assert.True(distance.TryReadIceSprint(1000, out _));
        Assert.False(distance.TryStart(1000, distance.PlanGround(route, "安娜丝塔夏", 25), "安娜丝塔夏", out _));
        distance.Publish(6, 1100, true, route);
        Assert.False(distance.TryReadIceSprint(1100, out _));
        distance.Invalidate();
        Assert.False(distance.TryReadIceSprint(1200, out _));
        distance.Publish(22, 1250, true, new Span(0, 0, Boundary.Fight, 0));
        Assert.True(distance.TryReadIceSprint(1250, out _));
        Assert.False(distance.TryReadIceSprint(1551, out _));
        distance.Publish(5, 1600, true); // 非连续模式仍按原定位有效性复核。
        Assert.True(distance.TryReadIceSprint(1600, out _));
    }

    [Theory]
    [InlineData("玛薇卡", true)]
    [InlineData("玛薇卡", false)]
    [InlineData("希诺宁", false)]
    public async Task GroundStartupCarriesSameTaskAndReceivesOnlyNewPointEvidence(string role, bool relay)
    {
        using var stop = new CancellationTokenSource();
        var old = new PathExecutor.TeapotHurryOnState
        {
            GroundStartupRole = role, RelayManaged = relay, StallManaged = !relay, MovementToken = stop.Token,
            KeepForwardOnDispose = true, KeepStartupOnDispose = true
        };
        var next = new PathExecutor.TeapotHurryOnState { RelayManaged = relay, StallManaged = !relay };
        var completion = new TaskCompletionSource<bool>();
        old.RelayToken(stop.Token);
        old.SoloAction = completion.Task;
        var first = new Span(120, 2, Boundary.Fight, 0);
        old.TravelDistance.Publish(15, 1000, true, first, first);
        var plan = old.TravelDistance.PlanGround(first, role, 45);
        Assert.True(old.CanTransferStartup);
        await old.DisposeAsync();
        old.TransferStartupTo(next);
        Assert.Same(completion.Task, next.SoloAction);
        Assert.False(next.TravelDistance.TryStart(1001, plan, role, out _));
        var last = new Span(0, 0, Boundary.Fight, 0);
        next.TravelDistance.Publish(20, 1100, true, last, last);
        Assert.False(next.TravelDistance.TryStart(1100, plan, role, out var remaining));
        Assert.Equal(20, remaining);
        old.MavuikaActivationObserved = true;
        old.LegacyXilonenSprintRequest = 1;
        completion.SetResult(true);
        await next.SoloAction;
        Assert.True(next.MavuikaActivationObserved);
        Assert.Equal(1, next.LegacyXilonenSprintRequest);
        await next.StopRelayActionAsync(stop.Token);
        Assert.False(next.CanTransferStartup);
        Assert.Null(next.GroundStartupRole);
    }

    [Fact]
    public void RelayUsesRoleSpecificTurnAndCurrentFreshDistance()
    {
        WaypointForTrack[] points = [Point(100), Point(115), Point(150, 200), Point(185, 300, action: "fight")];
        var distance = new TeapotTravelDistance();
        distance.Publish(15, 1000, true);
        TeapotTravelDistance.GroundPlan Plan(string name) => distance.PlanGround(LookAhead(points, 1, name, _ => false), name, 45);
        Assert.Equal(Boundary.Turn, Plan("玛薇卡").Span!.Value.End);
        Assert.Equal(Boundary.Fight, Plan("安娜丝塔夏").Span!.Value.End);
        var candidates = TeapotRelayDecisions.StartupCandidates("玛薇卡", "安娜丝塔夏", ["玛薇卡", "安娜丝塔夏"], 15,
            _ => 45, name => distance.TryStart(1000, Plan(name), name, out _), name => Plan(name).Remaining(15));
        Assert.Equal(new[] { "安娜丝塔夏" }, candidates);
        Assert.False(Plan("安娜丝塔夏").NeedsExit(1));
    }

    [Fact]
    public void HandoffRespectsDenseWalkAndOrientationWithoutAddingOrientationDistance()
    {
        WaypointForTrack[] points = [Point(100), Point(120), Point(126, move: "walk"), Point(132),
            Point(500, type: "orientation"), Point(150), Point(150), Point(300, action: "fight")];
        var span = LookAhead(points, 1, "玛薇卡", _ => false);
        Assert.Equal(180, span.Ahead);
        Assert.Equal(5, span.Points);
        Assert.Equal(Boundary.Fight, span.End);
        Assert.False(TeapotRelayDecisions.CanTravel("玛薇卡", points[2].MoveMode, true));
        points[4].Y = 300;
        Assert.Equal(12, LookAhead(points, 1, "玛薇卡", _ => false).Ahead);
        points[4].Y = 100;
        points[7].X = 80;
        Assert.Equal(Boundary.Turn, LookAhead(points, 1, "玛薇卡", _ => false).End);
        Assert.Equal(30, LookAhead(points, 1, "玛薇卡", _ => false).Ahead);
    }

    [Fact]
    public void SyncPickupMapAndUnsupportedActionsPreventCrossingEvenFromEarlierNodes()
    {
        WaypointForTrack[] points = [Point(100), Point(120), Point(140), Point(300, action: "fight")];
        double Ahead() => LookAhead(points, 1, "玛薇卡", _ => false).Ahead;
        Assert.Equal(20, LookAhead(points, 1, "玛薇卡", i => i == 3).Ahead);
        points[3].SyncPointId = "sync";
        Assert.Equal(20, Ahead());
        Assert.False(CanEnter(points[3]));
        points[3].SyncPointId = null;
        points[3].PickupTargetCount = new(1, 0);
        Assert.Equal(20, Ahead());
        points[3].PickupTargetCount = null;
        points[3].MapName = "C";
        Assert.Equal(20, Ahead());
        points[3].MapName = "A";
        points[3].MapMatchMethod = "C";
        Assert.Equal(20, Ahead());
        points[3].MapMatchMethod = "B";
        points[3].MoveMode = "climb";
        Assert.Equal(20, Ahead());
        points[3].MoveMode = "dash";
        points[3].Action = "force_tp";
        Assert.Equal(20, Ahead());
    }

    [Theory]
    [InlineData("path")]
    [InlineData("target")]
    public void FightReachesOnFreshForwardCrossingOnly(string type)
    {
        var point = Point(100, type: type, action: "fight");
        var previous = Point(50);
        bool Reached(Point2f from, Point2f to, bool fresh = true, bool safe = true) =>
            ReachedFight(point, previous, to, from, fresh, safe);
        Assert.True(Reached(new(88, 100), new(112, 100)));
        Assert.True(Reached(new(85, 100), new(90, 100)));
        Assert.False(Reached(new(88, 100), new(112, 100), fresh: false));
        Assert.False(Reached(new(88, 100), new(112, 100), safe: false));
        Assert.False(Reached(new(112, 100), new(88, 100)));
        Assert.False(Reached(new(88, 111), new(112, 111)));
        Assert.False(Reached(new(80, 100), new(120, 100)));
        Assert.False(PathExecutor.IsTargetPoint(point, continuous: true));
        Assert.Equal(type == "target", PathExecutor.IsTargetPoint(point, continuous: false));
        point.SyncPointId = "group";
        Assert.False(Reached(new(88, 100), new(112, 100)));
    }

    [Fact]
    public void FightAndWaitDoNotEraseExplicitActionOrTargetRequirements()
    {
        var point = Point(100, action: "combat_script");
        point.CombatScript = new CombatScript([], [new CombatCommand("", "wait(0.5)")]);
        Assert.Equal(Boundary.Wait, StopAt(point));
        Assert.False(PreciseAction(point));
        point.Type = "target";
        Assert.Equal(Boundary.Precision, StopAt(point));
        Assert.True(PreciseAction(point));
        point.Type = "path";
        point.CombatScript.CombatCommands.Add(new CombatCommand("", "attack(0.2)"));
        Assert.Equal(Boundary.Action, StopAt(point));
        point.CombatScript.CombatCommands.Add(new CombatCommand("", "keypress(F)"));
        Assert.Equal(Boundary.Precision, StopAt(point));
        Assert.True(PreciseAction(point));
        point.Action = "hydro_collect";
        Assert.True(PathExecutor.IsTargetPoint(point, continuous: true));
        Assert.False(PathExecutor.IsTargetPoint(point, continuous: false));
        Assert.Equal(Boundary.Precision, StopAt(point));
        point.Type = "actionOnly";
        Assert.False(PathExecutor.IsTargetPoint(point, continuous: true));
        Assert.False(CanEnter(point));
    }

    [Fact]
    public void LoggedApproachToFightKeepsMovingAtPreviousPointAndEndsAtFight()
    {
        var current = Point(100);
        var fight = Point(251.2, action: "fight");
        WaypointForTrack[] points = [Point(50), current, fight, Point(420)];
        var distance = new TeapotTravelDistance();
        var span = LookAhead(points, 1, "玛薇卡", _ => false);
        Assert.Equal(Boundary.Fight, span.End);
        var plan = distance.PlanGround(span, "玛薇卡", 45);
        Assert.Equal(166.4, plan.Remaining(15.2), 2);
        Assert.False(plan.NeedsExit(15.2));
        Assert.True(ContinuousTravelDecisions.CanCarry("连续赶路", current, fight, fight, true, true, false));
        Assert.False(ContinuousTravelDecisions.CanCarry("精准靠近", current, fight, fight, true, true, false));
        Assert.False(ContinuousTravelDecisions.CanCarry("连续赶路", fight, points[3], points[3], true, true, false));
        Assert.False(distance.PlanGround(LookAhead(points, 2, "安娜丝塔夏", _ => false), "安娜丝塔夏", 25).NeedsExit(7.7));
        Assert.True(ReachedFight(fight, current, new Point2f(243.5f, 100), null, true, true));
    }
}
