using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.Service;
using Moq;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

[Collection("GlobalConfigService")]
public class TeapotVaresaVisionTests
{
    private static readonly VaresaCharges Full = new(VaresaChargeDot.Ready, VaresaChargeDot.Ready);
    private static readonly VaresaCharges One = new(VaresaChargeDot.Ready, VaresaChargeDot.Depleted);
    private static readonly VaresaCharges Empty = new(VaresaChargeDot.Depleted, VaresaChargeDot.Depleted);

    [Theory]
    [InlineData("连续赶路", "walk", "walk", true, true, false, true)]
    [InlineData("连续赶路", "dash", "walk", true, true, false, true)]
    [InlineData("连续赶路", "walk", "run", true, true, false, true)]
    [InlineData("连续赶路", "run", "dash", true, true, false, true)]
    [InlineData("精准靠近", "run", "dash", true, true, false, false)]
    [InlineData("连续赶路", "run", "dash", false, true, false, false)]
    [InlineData("连续赶路", "run", "dash", true, false, false, false)]
    [InlineData("连续赶路", "run", "dash", true, true, true, false)]
    [InlineData("连续赶路", "run", "jump", true, true, false, false)]
    public void ForwardHandoffCarriesOrdinaryGroundMovementAcrossSafeContinuousNodes(string mode, string currentMove,
        string nextMove, bool forwardDown, bool safeBoundary, bool sharpTurn, bool expected)
    {
        var current = new Waypoint { Type = WaypointType.Path.Code, MoveMode = currentMove };
        var next = new Waypoint { Type = WaypointType.Path.Code, MoveMode = nextMove };
        Assert.Equal(expected, ContinuousTravelDecisions.CanCarry(mode, current, next, next,
            forwardDown, safeBoundary, sharpTurn));
    }

    [Fact]
    public void ForwardHandoffEntersTargetAndFightButCannotPassActionClimbOrEndOfRoute()
    {
        var current = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Run.Code };
        var next = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Run.Code };
        bool CanCarry(Waypoint? following) => ContinuousTravelDecisions.CanCarry("连续赶路", current, following, following,
            true, true, false);
        Assert.True(CanCarry(next));
        Assert.False(CanCarry(null));
        next.Type = WaypointType.Target.Code;
        Assert.True(CanCarry(next));
        Assert.False(ContinuousTravelDecisions.CanCarry("连续赶路", next, current, current, true, true, false));
        next.Type = WaypointType.Path.Code;
        next.Action = ActionEnum.Fight.Code;
        Assert.True(CanCarry(next));
        Assert.False(ContinuousTravelDecisions.CanCarry("连续赶路", next, current, current, true, true, false));
        next.SyncPointId = "sync";
        Assert.False(CanCarry(next));
        next.SyncPointId = null;
        next.Action = string.Empty;
        next.MoveMode = MoveModeEnum.Climb.Code;
        Assert.False(CanCarry(next));
        next.MoveMode = MoveModeEnum.Run.Code;
        current.Action = ActionEnum.CombatScript.Code;
        Assert.False(CanCarry(next));
    }

    [Fact]
    public void ForwardHandoffClaimsOnlyExactNextNodeAndPreservesConfirmedLegacyDash()
    {
        var handoff = new ContinuousTravelHandoff();
        var legacy = new VaresaHurryState();
        legacy.BeginAttempt(Full);
        Assert.True(legacy.Observe(One, true, 100));
        var next = new Waypoint { X = 20, Y = 30 };
        handoff.Arm(next, legacy);
        Assert.True(handoff.Pending);
        Assert.False(handoff.TryClaim(new Waypoint { X = 20, Y = 30 }, out _, out _));
        Assert.True(handoff.Pending);
        Assert.True(handoff.TryClaim(next, out var carried, out var startup));
        Assert.Null(startup);
        Assert.Same(legacy, carried);
        Assert.True(carried!.Observe(One, true, 2000));
        Assert.False(handoff.Pending);
        Assert.False(handoff.Clear()); // 已接手的 W 由下一路段拥有，旧交接不能再松键。
        Assert.False(handoff.TryClaim(next, out _, out _));
    }

    [Fact]
    public void ForwardHandoffCanBeAbandonedBeforeClaimAndCannotBeReused()
    {
        var handoff = new ContinuousTravelHandoff();
        var next = new Waypoint();
        handoff.Arm(next, null);
        Assert.True(handoff.Clear()); // 等待、取消或定位失败时通知调用方松开 W。
        Assert.False(handoff.Pending);
        Assert.False(handoff.Clear());
        Assert.False(handoff.TryClaim(next, out _, out _));
    }

    [Theory]
    [InlineData(null, false, 4)]
    [InlineData(null, true, 6)]
    [InlineData("瓦雷莎", false, 10)]
    [InlineData("玛薇卡", true, 8)]
    [InlineData("希诺宁", true, 6)]
    [InlineData("安娜丝塔夏", true, 6)]
    public void ContinuousArrivalUsesActualTravelProfile(string? role, bool sprinting, double radius)
    {
        Assert.Equal(radius, ContinuousTravelDecisions.RoleRadius(new PathingPartyConfig(), role, sprinting));
    }

    [Theory]
    [InlineData("瓦雷莎", true, true, true, 10)]
    [InlineData("瓦雷莎", true, false, true, 4)] // 已实际放过 E，但疾冲已结束。
    [InlineData("瓦雷莎", true, true, false, 4)] // 切人后夜魂条可见，不代表已启动疾冲。
    [InlineData("瓦雷莎", false, true, true, 4)]
    [InlineData("玛薇卡", true, true, false, 8)]
    [InlineData("玛薇卡", true, false, false, 4)]
    [InlineData("玛薇卡", false, true, false, 4)]
    [InlineData("希诺宁", true, true, false, 6)]
    [InlineData("希诺宁", true, false, false, 4)]
    [InlineData("安娜丝塔夏", true, true, false, 6)]
    [InlineData("安娜丝塔夏", true, false, false, 4)]
    [InlineData("安娜丝塔夏", false, true, false, 4)]
    public void SkillArrivalRadiusRequiresCurrentActiveAvatarAndCurrentTravelEvidence(string avatar, bool active,
        bool visible, bool varesaConsumed, double expected)
    {
        string? confirmed = ContinuousTravelDecisions.ConfirmedTravelRole(avatar, active, visible, varesaConsumed);
        Assert.Equal(expected, ContinuousTravelDecisions.RoleRadius(new PathingPartyConfig(), confirmed, false));
        if (confirmed == null) Assert.Equal(6, ContinuousTravelDecisions.RoleRadius(new PathingPartyConfig(), confirmed, true)); // 另有实际普通冲刺时仍用普通冲刺半径。
    }

    [Fact]
    public void VaresaTenUnitArrivalIsNotClippedByOldEightUnitCandidateGate()
    {
        var previous = new Waypoint { X = 70, Y = 100, MoveMode = "dash" };
        var current = new Waypoint { X = 100, Y = 100, MoveMode = "dash" };
        var next = new Waypoint { X = 130, Y = 100, MoveMode = "dash" };
        var position = new Point2f(90.5f, 100);
        Assert.True(ContinuousTravelDecisions.Reached(current, previous, position, null, ContinuousTravelDecisions.MaxArrivalRadius(new PathingPartyConfig())));
        Assert.False(ContinuousTravelDecisions.Reached(current, previous, position, null, 8));
        var active = ContinuousTravelDecisions.ConfirmedTravelRole("瓦雷莎", true, true, true);
        Assert.Equal(10, ContinuousTravelDecisions.ArrivalRadius(new PathingPartyConfig(), active, false, previous, current, next));
        Assert.True(ContinuousTravelDecisions.Reached(current, previous, position, null,
            ContinuousTravelDecisions.ArrivalRadius(new PathingPartyConfig(), active, false, previous, current, next)));
        var expired = ContinuousTravelDecisions.ConfirmedTravelRole("瓦雷莎", true, false, true);
        Assert.False(ContinuousTravelDecisions.Reached(current, previous, position, null,
            ContinuousTravelDecisions.ArrivalRadius(new PathingPartyConfig(), expired, true, previous, current, next)));
    }

    [Theory]
    [InlineData("玛薇卡", 18)]
    [InlineData("瓦雷莎", 16)]
    [InlineData("希诺宁", 14)]
    [InlineData("安娜丝塔夏", 12)]
    public void ConfiguredArrivalDistanceAppliesBeyondOriginalCandidateGate(string role, double radius)
    {
        var config = new PathingPartyConfig
        {
            TeapotMavuikaArrivalDistance = 18, TeapotVaresaArrivalDistance = 16,
            TeapotXilonenArrivalDistance = 14, TeapotAnastasyaArrivalDistance = 12
        };
        var previous = new Waypoint { X = 40, Y = 100, MoveMode = "dash" };
        var current = new Waypoint { X = 100, Y = 100, MoveMode = "dash" };
        var next = new Waypoint { X = 160, Y = 100, MoveMode = "dash" };
        var position = new Point2f((float)(100 - radius), 100);
        var active = ContinuousTravelDecisions.ConfirmedTravelRole(role, true, true, true);
        Assert.True(ContinuousTravelDecisions.Reached(current, previous, position, null, ContinuousTravelDecisions.MaxArrivalRadius(config)));
        Assert.Equal(radius, ContinuousTravelDecisions.ArrivalRadius(config, active, false, previous, current, next));
        Assert.True(ContinuousTravelDecisions.Reached(current, previous, position, null, radius));
        Assert.False(ContinuousTravelDecisions.Reached(current, previous, position, null,
            ContinuousTravelDecisions.ArrivalRadius(config, null, true, previous, current, next)));
        Assert.Equal(4, ContinuousTravelDecisions.ArrivalRadius(config, active, false, previous, current, next, 70));
        next.X = 105;
        Assert.Equal(2, ContinuousTravelDecisions.ArrivalRadius(config, active, false, previous, current, next));
    }

    [Fact]
    public void SmallerConfiguredDistancesKeepOrdinarySprintCandidateRadius()
    {
        var config = new PathingPartyConfig
        {
            TeapotMavuikaArrivalDistance = 1, TeapotVaresaArrivalDistance = 2,
            TeapotXilonenArrivalDistance = 3, TeapotAnastasyaArrivalDistance = 4
        };
        Assert.Equal(6, ContinuousTravelDecisions.MaxArrivalRadius(config));
        Assert.Equal(2, ContinuousTravelDecisions.RoleRadius(config, "瓦雷莎", true));
        Assert.Equal(6, ContinuousTravelDecisions.RoleRadius(config, null, true));
    }

    [Fact]
    public void RepeatedArrivalFrameDoesNotRefreshSkillEvidenceAge()
    {
        var clock = new ContinuousArrivalFrameClock();
        Assert.Equal(1000, clock.Observe(10, 1000));
        long repeated = clock.Observe(10, 1600);
        Assert.Equal(1000, repeated);
        Assert.False(ContinuousTravelDecisions.FreshArrivalFrame(repeated, 1600));
        long fresh = clock.Observe(11, 1610);
        Assert.True(ContinuousTravelDecisions.FreshArrivalFrame(fresh, 2110));
        Assert.False(ContinuousTravelDecisions.FreshArrivalFrame(fresh, 2111));
        Assert.Equal(2000, clock.Observe(null, 2000));
        Assert.Equal(2100, clock.Observe(null, 2100));
    }

    [Fact]
    public void VaresaArrivalDoesNotUseAnimationGraceOrLaterConfirmationForOldFrame()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(Full);
        Assert.False(state.ConfirmedForFrame(true, 100));
        Assert.True(state.Observe(One, false, 200)); // 启动动画宽限只用于维持动作调度。
        Assert.False(state.ConfirmedForFrame(false, 200));
        Assert.False(state.ConfirmedForFrame(true, 199));
        Assert.True(state.ConfirmedForFrame(true, 200));
        Assert.False(state.ConfirmedForFrame(false, 300)); // 即使调度还处于宽限，半径已立即降回普通移动。
        state.Reset();
        Assert.False(state.ConfirmedForFrame(true, 1000));
    }

    [Fact]
    public void VaresaNaturalSlowdownCanEndDashEvenWithNightsoulBarStillVisible()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(Full, 100);
        Assert.True(state.Observe(One, true, 200));
        Assert.False(state.ObserveMovement(100, 100, 200, true));
        Assert.False(state.ObserveMovement(109, 100, 500, true));
        Assert.False(state.ObserveMovement(118, 100, 800, true));
        Assert.Equal(30, state.ReferenceSpeed, 3);
        Assert.True(state.ConfirmedForFrame(true, 800));
        Assert.False(state.ObserveMovement(121.6, 100, 1100, true)); // 首个低速窗口：先回退提前到达半径，仍不抢冲刺。
        Assert.False(state.ConfirmedForFrame(true, 1100));
        Assert.True(state.ObserveMovement(125.2, 100, 1400, true)); // 连续同向且速度稳定，触发受控退出。
        Assert.True(state.DashConfirmed); // 降速仅是证据，主调度实际松 W 后才收回本次疾冲。
        state.Reset();
        Assert.False(state.Observe(One, true, 1500)); // 夜魂条残留不重新建立疾冲。
        Assert.False(state.ConfirmedForFrame(true, 1500));
    }

    [Fact]
    public void MissingFrameAfterSlowdownDoesNotRestoreTenUnitRadiusUntilObservedFastAgain()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(Full, 100);
        Assert.True(state.Observe(One, true, 200));
        state.ObserveMovement(100, 100, 200, true);
        state.ObserveMovement(109, 100, 500, true);
        state.ObserveMovement(118, 100, 800, true);
        Assert.False(state.ObserveMovement(121.6, 100, 1100, true));
        Assert.False(state.ConfirmedForFrame(true, 1100));
        Assert.False(state.ObserveMovement(121.6, 100, 1200, false));
        Assert.False(state.ConfirmedForFrame(true, 1201)); // 失识不会把仍然存在的夜魂条重新当作高速。
        state.ObserveMovement(123, 100, 1300, true);
        state.ObserveMovement(132, 100, 1600, true);
        Assert.False(state.ConfirmedForFrame(true, 1600));
        state.ObserveMovement(141, 100, 1900, true);
        Assert.True(state.ConfirmedForFrame(true, 1900));
    }

    [Theory]
    [InlineData("stall")]
    [InlineData("turn")]
    [InlineData("lost")]
    [InlineData("jump")]
    [InlineData("duplicate")]
    public void VaresaMotionDoesNotMistakeShortTerrainOrFrameAnomalyForExit(string anomaly)
    {
        var motion = new VaresaDashMotion();
        Assert.False(motion.Observe(100, 100, 0, true));
        Assert.False(motion.Observe(109, 100, 300, true));
        Assert.False(motion.Observe(118, 100, 600, true));
        Assert.True(motion.ReferenceSpeed > 0);
        switch (anomaly)
        {
            case "stall":
                Assert.False(motion.Observe(118.1, 100, 900, true));
                Assert.False(motion.Observe(118.2, 100, 1200, true));
                break;
            case "turn":
                Assert.False(motion.Observe(118, 103, 900, true));
                Assert.False(motion.Observe(118, 106, 1200, true));
                break;
            case "lost":
                Assert.False(motion.Observe(120, 100, 2000, false));
                Assert.False(motion.Observe(123, 100, 2300, true));
                break;
            case "jump":
                Assert.False(motion.Observe(250, 100, 900, true));
                Assert.False(motion.Observe(253, 100, 1200, true));
                break;
            default:
                Assert.False(motion.Observe(118, 100, 600, true));
                Assert.False(motion.Observe(118, 100, 600, true));
                break;
        }
        Assert.False(motion.HasSlowEvidence);
    }

    [Fact]
    public void PendingVaresaAttemptHasBoundedConfirmationGraceAndRejectsOlderFrame()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(Full, 1000);
        Assert.False(state.Observe(One, true, 999));
        Assert.True(state.AwaitingStart(1000));
        Assert.True(state.AwaitingStart(1800));
        Assert.False(state.AwaitingStart(1801));
        Assert.True(state.CanRetry(Full));
        state.Reset();
        Assert.False(state.AwaitingStart(1802));
    }

    [Fact]
    public void ShortSegmentsAndCornersLimitRadiusRatherThanRequireTwentyFiveUnits()
    {
        var previous = new Waypoint { X = 100, Y = 100, MoveMode = "dash" };
        var current = new Waypoint { X = 120, Y = 100, MoveMode = "dash" };
        var next = new Waypoint { X = 130, Y = 100, MoveMode = "dash" };
        Assert.True(TeapotRelayDecisions.CanContinue("连续赶路", current, next, 10));
        Assert.Equal(4, ContinuousTravelDecisions.ArrivalRadius(new PathingPartyConfig(), "瓦雷莎", true, previous, current, next));
        next.X = 150;
        Assert.Equal(8, ContinuousTravelDecisions.ArrivalRadius(new PathingPartyConfig(), "瓦雷莎", true, previous, current, next));
        next.X = 140; next.Y = 125;
        Assert.Equal(6, ContinuousTravelDecisions.ArrivalRadius(new PathingPartyConfig(), "瓦雷莎", true, previous, current, next));
        next.X = 120; next.Y = 130;
        Assert.True(ContinuousTravelDecisions.TurnTooSharp(ContinuousTravelDecisions.TurnAngle(previous, current, next), "瓦雷莎"));
        next.MoveMode = "walk";
        Assert.True(TeapotRelayDecisions.CanContinue("连续赶路", current, next, 30));
        Assert.False(TeapotRelayDecisions.CanTravel("瓦雷莎", next.MoveMode, false));
    }

    [Fact]
    public void SweptArrivalRecognizesPassingThroughButRejectsOffRouteReverseAndJump()
    {
        var prior = new Waypoint { X = 80, Y = 100 };
        var point = new Waypoint { X = 100, Y = 100 };
        Assert.True(ContinuousTravelDecisions.Reached(point, prior, new Point2f(108, 100), new Point2f(92, 100), 6));
        Assert.False(ContinuousTravelDecisions.Reached(point, prior, new Point2f(108, 109), new Point2f(92, 109), 6));
        Assert.False(ContinuousTravelDecisions.Reached(point, prior, new Point2f(92, 100), new Point2f(108, 100), 6));
        Assert.False(ContinuousTravelDecisions.Reached(point, prior, new Point2f(150, 100), new Point2f(50, 100), 6));
        Assert.False(ContinuousTravelDecisions.Reached(point, prior, new Point2f(108, 100), null, 6));
        Assert.True(ContinuousTravelDecisions.Reached(point, prior, new Point2f(105, 100), null, 6));
    }

    [Fact]
    public void SweptSampleCanCarryAcrossTwoDenseNodesWithoutTurningBack()
    {
        var from = new Point2f(101, 100);
        var to = new Point2f(110, 100);
        var previous = new Waypoint { X = 95, Y = 100 };
        var first = new Waypoint { X = 104, Y = 100, MoveMode = "dash" };
        var second = new Waypoint { X = 108, Y = 100, MoveMode = "dash" };
        var third = new Waypoint { X = 120, Y = 100, MoveMode = "dash" };
        Assert.True(ContinuousTravelDecisions.Reached(first, previous, to, from,
            ContinuousTravelDecisions.ArrivalRadius(new PathingPartyConfig(), "瓦雷莎", true, previous, first, second)));
        var lease = new ContinuousTravelHandoff();
        lease.Arm(second, previousSample: from, latestSample: to, sampleTick: 1000, sprinting: true);
        Point2f? carriedSample = lease.PriorSample(1120);
        Assert.Equal(from, carriedSample);
        Assert.Null(lease.PriorSample(1501));
        Assert.True(lease.TryClaim(second, out _, out _));
        Assert.True(ContinuousTravelDecisions.Reached(second, first, to, carriedSample,
            ContinuousTravelDecisions.ArrivalRadius(new PathingPartyConfig(), "瓦雷莎", true, first, second, third)));
        Assert.False(ContinuousTravelDecisions.TurnTooSharp(
            ContinuousTravelDecisions.ActualTurnAngle(first, second, third, to, carriedSample), "瓦雷莎"));
    }

    [Fact]
    public void ActualApproachDirectionRejectsSharpTurnEvenWithoutDistinctPreviousWaypoint()
    {
        var current = new Waypoint { X = 100, Y = 100 };
        var next = new Waypoint { X = 100, Y = 120 };
        var position = new Point2f(93, 100);
        var before = new Point2f(85, 100);
        Assert.Equal(0, ContinuousTravelDecisions.TurnAngle(null, current, next));
        Assert.True(ContinuousTravelDecisions.TurnTooSharp(
            ContinuousTravelDecisions.ActualTurnAngle(null, current, next, position, before), "玛薇卡"));
        Assert.True(ContinuousTravelDecisions.TurnTooSharp(
            ContinuousTravelDecisions.ActualTurnAngle(current, current, next, position, before), "安娜丝塔夏"));
    }

    [Fact]
    public void PureOrientationCanRetargetSameLeaseOnlyWhenFollowingDirectionIsCompatible()
    {
        var current = new Waypoint { X = 100, Y = 100, MoveMode = "run" };
        var direction = new Waypoint { Type = WaypointType.Orientation.Code, X = 150, Y = 100 };
        var next = new Waypoint { X = 130, Y = 101, MoveMode = "dash" };
        var position = new Point2f(100, 100);
        Assert.True(ContinuousTravelDecisions.CanCarry("连续赶路", current, direction, next, true, true, false));
        Assert.True(ContinuousTravelDecisions.OrientationCompatible(position, direction, next));
        var lease = new ContinuousTravelHandoff();
        lease.Arm(direction);
        Assert.False(lease.Retarget(current, next));
        Assert.True(lease.Retarget(direction, next));
        Assert.True(lease.TryClaim(next, out _, out _));
        Assert.False(lease.Pending);
        direction.Action = ActionEnum.CombatScript.Code;
        Assert.False(ContinuousTravelDecisions.CanCarry("连续赶路", current, direction, next, true, true, false));
        direction.Action = null;
        direction.SyncPointId = "wait";
        Assert.False(ContinuousTravelDecisions.PlainOrientation(direction));
        direction.SyncPointId = null;
        next.Y = 160;
        Assert.False(ContinuousTravelDecisions.OrientationCompatible(position, direction, next));
        // 用预计到达位置做技能预判，最终仍按实际位置复核，不因途中短暂的 16° 差异过早刹车。
        var shortDirection = new Waypoint { X = 103, Y = 102, Type = WaypointType.Orientation.Code };
        var following = new Waypoint { X = 130, Y = 120 };
        Assert.True(ContinuousTravelDecisions.OrientationCompatible(position, shortDirection, following));
        Assert.False(ContinuousTravelDecisions.OrientationCompatible(new Point2f(94, 100), shortDirection, following));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RelayOrLegacyVaresaStartupTaskAndCancellationOwnerAreTransferredWithoutWaitingOrRestarting(bool relay)
    {
        using var parent = new CancellationTokenSource();
        var old = new PathExecutor.TeapotHurryOnState { RelayManaged = relay, StallManaged = !relay, MovementToken = parent.Token };
        var next = new PathExecutor.TeapotHurryOnState { RelayManaged = relay, StallManaged = !relay, MovementToken = parent.Token };
        CancellationToken actionToken = default;
        Assert.True(old.TryStartRelayStartupAction(token => { actionToken = token; return Task.Delay(Timeout.Infinite, token); }, parent.Token));
        var action = old.SoloAction;
        Assert.True(old.CanTransferStartup);
        old.KeepForwardOnDispose = old.KeepStartupOnDispose = true;
        await old.DisposeAsync();
        Assert.False(action.IsCompleted);
        Assert.False(actionToken.IsCancellationRequested);
        var lease = new ContinuousTravelHandoff();
        var orientation = new Waypoint { Type = WaypointType.Orientation.Code };
        var destination = new Waypoint();
        lease.Arm(orientation, legacy: relay ? null : old.LegacyVaresa, startup: old, avatar: relay ? "安娜丝塔夏" : "瓦雷莎");
        Assert.True(lease.Retarget(orientation, destination));
        Assert.True(lease.TryClaim(destination, out var legacy, out var owner));
        Assert.Same(old, owner);
        if (!relay)
        {
            Assert.Same(old.LegacyVaresa, legacy);
            next.LegacyVaresa = legacy!;
        }
        owner!.TransferStartupTo(next);
        Assert.Same(action, next.SoloAction);
        Assert.True(next.RelayStartupActionOwned);
        Assert.False(old.RelayStartupActionOwned);
        Assert.False(next.TryStartRelayStartupAction(_ => Task.CompletedTask, parent.Token));
        await old.StopRelayActionAsync(parent.Token);
        Assert.False(actionToken.IsCancellationRequested);
        await next.StopRelayActionAsync(parent.Token);
        Assert.True(actionToken.IsCancellationRequested);
        Assert.False(next.RelayStartupActionOwned);
    }

    [Fact]
    public void RepeatedFrameAtHandoffCanBeIgnoredBeforeTrustedPositionRead()
    {
        var seed = new Point2f(100, 100);
        var next = new Point2f(105, 100);
        var scope = new TrustedMiniMapPosition("Teyvat", "SIFT", seed);
        Assert.False(scope.IsRepeatedFrame(10));
        Assert.Equal(seed, scope.Sample(true, 20, (_, accept) => accept(seed) ? seed : default, 10));
        Assert.True(scope.IsRepeatedFrame(10));
        Assert.True(scope.IsRepeatedFrame(10)); // 预检查不消耗独立帧，也不改变可信锚点。
        Assert.Equal(seed, scope.Anchor);
        Assert.False(scope.IsRepeatedFrame(11));
        Assert.Equal(next, scope.Sample(true, 20, (_, accept) => accept(next) ? next : default, 11));
        Assert.True(scope.IsRepeatedFrame(11));
        Assert.False(scope.IsRepeatedFrame(null)); // 无原始帧标识的截图后端保留原行为。
    }

    [Theory]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(false, true, true, true, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(true, false, true, false, true)]
    public async Task PointDisposalKeepsOnlyForwardOnValidHandoff(bool relay, bool stallManaged, bool keep, bool cancelled, bool transferStartup)
    {
        // 使用实际点状态 DisposeAsync 和可取消输入作用域，模拟记录按键，绝不触碰真实键盘。
        var property = typeof(ConfigService).GetProperty(nameof(ConfigService.Config))!;
        var previous = ConfigService.Config;
        property.SetValue(null, new AllConfig());
        try
        {
            var pressed = new HashSet<User32.VK>();
            var ups = new List<User32.VK>();
            var channel = new Mock<IInputChannel>(MockBehavior.Strict);
            var keyboard = new Mock<IKeyboardInput>(MockBehavior.Strict);
            void Release(User32.VK key) { pressed.Remove(key); ups.Add(key); }
            channel.SetupGet(c => c.Keyboard).Returns(keyboard.Object);
            channel.Setup(c => c.IsKeyDown(It.IsAny<User32.VK>())).Returns((User32.VK key) => pressed.Contains(key));
            keyboard.Setup(k => k.KeyUp(It.IsAny<User32.VK>())).Callback((User32.VK key) => Release(key)).Returns(keyboard.Object);
            channel.Setup(c => c.SimulateAction(It.IsAny<GIActions>(), It.IsAny<KeyType>())).Callback((GIActions action, KeyType type) =>
            {
                var key = action.ToActionKey().ToVK();
                if (type == KeyType.KeyDown) pressed.Add(key);
                else if (type == KeyType.KeyUp) Release(key);
            }).Returns(channel.Object);
            using var stop = new CancellationTokenSource();
            var forward = GIActions.MoveForward.ToActionKey().ToVK();
            using (InputHub.BeginOperation(CancellationToken.None, channel.Object))
            {
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyDown);
                InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyDown);
                var point = new PathExecutor.TeapotHurryOnState
                {
                    RelayManaged = relay, StallManaged = stallManaged, KeepForwardOnDispose = keep, MovementToken = stop.Token,
                    ContinuousGroundMovement = true, KeepStartupOnDispose = transferStartup
                };
                if (transferStartup)
                    Assert.True(point.TryStartRelayStartupAction(token => Task.Delay(Timeout.Infinite, token), stop.Token));
                if (cancelled) stop.Cancel();
                await point.DisposeAsync();
                if (transferStartup)
                {
                    Assert.Equal(3, pressed.Count); // 长 E 或末次长按冲刺不被路点交接提前松开。
                    Assert.Empty(ups);
                    var next = new PathExecutor.TeapotHurryOnState { RelayManaged = true, ContinuousGroundMovement = true, MovementToken = stop.Token };
                    point.TransferStartupTo(next);
                    await next.DisposeAsync();
                    Assert.Empty(pressed);
                }
                else if (keep && !cancelled)
                {
                    Assert.Equal(new[] { forward }, pressed);
                    Assert.DoesNotContain(forward, ups);
                }
                else
                {
                    Assert.Empty(pressed);
                    Assert.Contains(forward, ups);
                }
            }
            Assert.Empty(pressed); // 路线收尾仍释放前进，交接不能泄漏到路线外。
            Assert.Equal(1, ups.Count(key => key == forward));
        }
        finally { property.SetValue(null, previous); }
    }

    // 仅保存两枚菱形各 13×13 RGB 裁区：双亮来自用户提供的高清原图；一亮一灰/双灰来自现场连续观察。
    // 不含角色名单、地图、UID 或其他原始画面。
    [Theory]
    [InlineData(2, "J0RYJkNXJ0FWKj9WKEBYIUVZH0dcIkhdJUZbJ0RaKUNYKEJZKEJZJ0RYIj5SHjtPIj1PFztMDklZFldqEEddHEpfKElbL0lcJ0FWJ0BYJkNXIj5SHDtPGj5QDEZXAmN1RbTHHX2VAk5nGUhdJUJWJ0BYJ0BYJkJZIj5SGT1REUJYAFFlKMLVG87jKcjlAGuJCUllID9bJUFaJ0BYJUNbGkFWCUNZAExlMrXNFdXrBNvyDNXxIMPjAGaFB0ZjGkZeI0JYGT5WAz9WAF52Kr7cGNPvBNnxANzzAN73DNfyI8vnA4GbB05mHEFZG0JbF1hvRLLKIMrqBtX0A972AN72ANz2Bt75FdXvMsTbLX2SHUVaGTxVDUBYLYiiJ8XfD9XwBtryBeL8ANv7BdT0HcvkKaq+D1VnL1RjI0JaGD1VCU9lAX2TI8vfE9fwB9n0B9PyHtLwD5mvAFZoEktYHj5KLEZdL0leIkpcElZkBXWDH8vgEtHqIM3lCJKmAEpYDUJNHUJMHz1ILkRaLUBTJ0BOGD5FAEVRC46hLMHYI6K0AFVmEkVPIj5HIz9IIT1IKj5SJztJJT1HHzhEETxLAEhaNoyfB0ZaFEFSIj9MJj5IJD1HITxKJzpPJTxJJztJITVFJD9RFkNUFEFUHj1QKkBSJTxJIjlDJT5KITxKIz5OITxKIDtHHjpFHj1FGzxFFjtFFzZFHDJEITBEITBEITBEHzFCIz5OITxKIDtHHjpFHzlCFDxFA0VUA0JRFDRCHi49HS08Gi07HC48Ij1NIDtJHjpFGjpGFkJMAUVSNqW4Pay/AUVSEzpGGTI+HjA8HS89ID5NHjxJHjpFET5KAEtYHJmqJMvlIsvjGputAEVUEjlFHi85HS87Ij1PGT5NC0JPAEpYEJSlJtDmDtj4CtT0JdDoE5anAEFMCDNAFjI/JTxUDEJXAFNkLcDTINfwDtr5Btf/A9X+Edn3F8zjJ7vLAEtYCjdFITZODkZaQbTGJ8zgD9fzAtv/Atj/Adj/ANb1DNbtIMXZPbHBBjlFMUdZG0hZFm9/Nr7SFM7qANb2Adj7ANr5AN30E9fpOr/SCV1uDTZDIDRCGjxJCUZWAFluKb/aEczoCNXyCdj0F9ruI8HSAFhpBjxMFTM/ITZBGzVBETVEADpNAENYLrXMGNPvF9LuMrvWAFVqC0JRHD1JJTxJITZBHzQ/GzFAEzJFATVGAEpcNMHaNMHcAE9oBjhLFTJBHS87ITRAHzZDIDVAITBCGy8/EjA9CDhFElpvDVRsCDVIEi09HS87Gyk1HS06HzZFIDRCITBCHi49Gi86GTI+FTVIEzJFGS09FSUyGCYxGyk1Gys4")]
    [InlineData(1, "S0RXS0RXS0RXSkNSSURSPEZWO0JUSUJXTkNZTENUTERUTERWTERWSkNWSkNWSkNWSERXQERXHkhiKVVxN0xuNENlSzxVUT9WS0JTSkJSSkNWSkNWSkNWPkFVMDxSIGJ9X6bDUn+hK0lqRDpVVERdTENTSkJRSkNWTkJVSUJWIT9YIFpzCcnaFOL0H83kDoSeLUNjPENiS0NTTUJQS0RXRkRYOkFWIVdwUqa+DeDxAeP1FOD3GcfgM2aFMkpoR0JSTEJRTEpeEFlyCW+ICsfcEdvxA9ryBeL8BOH8B9z2F8zmDo6nP05fRkZXQkBVFmV9Qa7GEd3wAtnuAdrzAdv0AN/2A9/2Gtz3IMPdX3OETExcQkFSQExcZomZHczbD9noAtjqANvtAN7uBdfpM8PfL6TAT1xtTkxdSUZWQUFQQE5dD46dFsjVCdztBNrsCNnqCdDiHJGtFF15Q0haRUFTWk5eV1BdTEtXLkxXOnaBGcvbG9rsNMnmHZy4PFFkSUhaV09iV01iV0lZUUpWTElUNkNQMlJfEZ2tIsnbLanGFnmWX2BzdWh6dWl9cmZ8UUhdTlFeUFVjXFh1XFx4UHCAZoqaWW6BWWd8cmSFd2aHe2yCfW+EYlluYWFvYWRyb2yIbGqHW2x8YXGBZ2l7a2p8cmWCdGWEc2R5d2l+SkJUSUFUSUFUSUFUR0JWR0JXRUBVREBVSENYSURZSURZS0VZUEZcSkJSSkJSSkJSSUFRQDxKQT1MRkJRR0NSQDxLREBPR0NRS0dVTkRaSkJRSkJRS0JRSUFQPztISUVTfHiGgn6LSERRPztJQT5LQj5MTUNYTEJRTUNRTEJSSD9OSkVRd3N9lpKdlJCceHN/TEhTOzhCQz1KTkNYS0FSS0FQSkBOUklWcGt0l5ObnZqgmJWbmJWcc293RkJMREFKTkRYRjxTRDlMXE9Vin6AlZKHlZSGlZSAlJOBl5aIlZOIh4SFU09TTEFVSD9WTEFViHuBoZWWlpSJk5ODlJN8lJN9kpGBlZOGlpOUd3N4UEZaUElfTERXa2Fmk4qLmJWOlJOJlJODlJODk5GIlZKMiYWLWlVgTEFWSEFXRT5QRz9DVk9Qh4SAlpWOlZSHlJOGlJKMhoSBUExWQDxJTEJXQDtRQD1PPz9AOzs8RUJKgn6FmJWVmpiYg3+GU09ZRkJYT0lhU0heQDxSQD1PPj9BOz0+NDE7UExWh4SIiYaKT0xWOTRCQTxWT0hjUUZcPTtSPT1QOUBAOT9BPjtLQTxOUU1XS0dROzdIPjtNQDtcRT9hS0FZPTtQPT1OOj9AOz9BPjtLPjpMPTlFPTlEQT5OPzpPQTtbQz1dSkBW")]
    [InlineData(0, "UC2KUC2KUC2JTiyATSt9TCp+TCh/TymMUy2UVjCiWzKnby+xby2xTix9Tix+Tix7SittSyxsSytjVzdwTS5zTi13VDGQWTKXZi2jZiqhTix6Tix7Tix5SixoRyhhYkRzl3ind1iUTzBwUS+HWzaWZS2fYimcUC52US53Ty1yRyhTXD1ioIKYspWrooKmaElzSypwUCx6YCyWYiuZTzB0Ti5zTCxtVzpfk3eVrJGhsZanq4+qn4KjYEF8SytvXSyRYC2VSzZvRjFpXUh7lIWYn5Kfm5CTpJmbnpOXn5SZk4iWZFZtWDd9Ui9/STRsW0Z9loO0oZWmm4+bmpGUmZGRm5KToZmbopukmY6ge1ydVTJ+RC5oTzhxhG2hlIqfmpKilo+Xl5GYm5WbnJeelo+fhHqSZUKEWzV/STNsRS1mTjZsX1RsjYSXnJOempKcmZKbmpGcbGV3RTpSUi1uWDF5WT54Vjt0VDlwUDlgZlBymoWepJCooYykfmmCWEBjWT9mckeDdEeHWj14VjlzWz92VTtlVjtigWeEooikmX6ac1h1fmGJjG2ZnXKsnW+tWjt1YkJ6b02EglWLhlqMh1uEpXmhlGmRkWWOoXKmonOpqHewq3qzdlWOhWKajWmhm2+noXOqmWyYmGyYmm+anG+bo3SqoXKpnnCppXevYy2fYSybWyqVWCqSRyqBQyh8RCV6RiR8TyeJUymOVSeXWCmdZiytXC6QWCuMUimHTymCQituQCtoSTFpTDJsSyl1Sid5TCSMViuaZCymWS2LVSqHTyeCTSl+QixoSzZtg22ch2+gUDB0SSZxTiiMVSyXYyykWC+KVS2GTiqCSCd4TTljfWqMo46lo4yjgGGPWThvTyiAViuNYyuhVy+IVC2FSyh8VDN/dmKFno2opJGhn4qbo4ithGaVWTSCUCeAYyqfUC2GTiuAXjx4kXOjoZGZn5OTnZKLm4+Kn5Ocm4+chnqSTz1jXyqYWDWOVzOIl3awq427o5Sbm5COm5KKnZSMn5acnJOdlo+gfW+PZTGdYTySXzqMe1aVoYG1nJOflI+Tl5OSmZaVlpOgl5SkhoWfVU91XS2VVjCEVi+AVC1tY0B3hXqKlpCZlI+Sko6SlZChfnqOTUtqOzJdXS+SYDN9YDN9YDN6WjByUzhdjneVpZGopJGpi3eeVD9qRjNpSzVxZTuVcEGIcEGJcUKMbECEVjdgak1xoIWinIGfWT9rPiVVRS1pTjN1XzaOdEKFdkSKdkORdEOMbz90az1ufE96eU14YTVtYDVwXjJ7XDJ+WDKGc0SGc0WIdEOMdkaNc0N6azxwaj1rbUBvbkJ8aj57aT6GaT2JYjmL")]
    public void DistinguishesRealChargeDots(int expected, string sample)
    {
        byte[] pixels = Convert.FromBase64String(sample);
        int slotSize = TeapotVaresaVision.DotSize * TeapotVaresaVision.DotSize * 3;
        var charges = new VaresaCharges(TeapotVaresaVision.ClassifyDot(pixels.AsSpan(0, slotSize)),
            TeapotVaresaVision.ClassifyDot(pixels.AsSpan(slotSize, slotSize)));
        Assert.True(charges.BothKnown);
        Assert.Equal(expected, charges.ReadyCount);
        Assert.Equal(expected == 0, charges.AllDepleted);
    }

    [Fact]
    public void UniformGrayOrCyanBackgroundIsNotAChargeDot()
    {
        int n = TeapotVaresaVision.DotSize * TeapotVaresaVision.DotSize;
        Assert.Equal(VaresaChargeDot.Unknown, TeapotVaresaVision.ClassifyDot(Enumerable.Repeat((byte)145, n * 3).ToArray()));
        Assert.Equal(VaresaChargeDot.Unknown, TeapotVaresaVision.ClassifyDot(Enumerable.Range(0, n).SelectMany(_ => new byte[] { 1, 217, 243 }).ToArray()));
    }

    // 仅存 240 行的粉色像素计数。负样本来自用户高清图（旧算法误识别 191 像素），正样本来自现场疾冲。
    [Theory]
    [InlineData(false, "AgIBAQEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQwMDAwLCgkJCAgHBwcHBwcGBQUEBAQEBAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEBAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(true, "AAAAAAAAAAAAAAAAAAAAAAAAAwMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQABAgMEBgUIBwcGBQQEBAcFBAUFBwICBQUHCQAAAgEFBQcGAwICAQ0NCg0MCwgJBAQHCAYFBwYEBAQEBAQHBw4NDhASEg8PCQgGBgYDBQUGBAgLCgcJCQYGBwUMCQ8TDg4NDAwNDBMSFBQWGxsZGBcXGRkVFRAPDQ0MCwgJCwcGBQUCAQAAAgEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(true, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAICAwAAAAAAAAEBAAAAAAEBAQEDAwYGBAMDAwMEAAMEBAoNCwwJCgcFBwYEBAwLDw8QEBETCwwNDgwMCQkHBgoKCAgNDAAABAQPEBAPEA8QEBAREBEPEA0OEhEREhMVExQUFBMSERAPDQwKCggHBwYFBQMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void NightsoulShapeRejectsPinkBackgroundAndKeepsRealBar(bool expected, string sample)
    {
        var rows = Convert.FromBase64String(sample).Select(p => (int)p).ToArray();
        Assert.Equal(240, rows.Length);
        Assert.Equal(expected, TeapotVaresaVision.HasNightsoulShape(rows, 1));
    }

    [Fact]
    public void SwitchingInWithTwoChargesAndNightsoulDoesNotMeanDashStarted()
    {
        var state = new VaresaHurryState();
        Assert.False(state.Observe(Full, true, 0));
        state.BeginAttempt(Full);
        Assert.False(state.Observe(Full, true, 100)); // 仅夜魂条出现，充能未减少。
        Assert.False(state.Observe(default, true, 200)); // 图标漏检不算消耗。
        Assert.True(state.Observe(One, true, 300));
        Assert.True(state.DashConfirmed);
        Assert.True(state.Observe(One, true, 2000));
        Assert.False(state.Observe(One, false, 2100));
        state.Reset();
        Assert.False(state.Observe(One, true, 2200));
        state.BeginAttempt(One);
        Assert.True(state.Observe(Empty, true, 2500)); // 第二次实际消耗；数值 CD 不妨碍正在疾冲。
    }

    [Fact]
    public void ConsumptionCanPrecedeNightsoulRefreshButCannotBeInheritedAcrossSwitch()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(Full);
        Assert.True(state.Observe(One, false, 100)); // 消耗已确认，短暂等夜魂条刷新，不会重新按 E。
        Assert.True(state.Observe(One, false, 900));
        Assert.False(state.Observe(One, false, 901));
        Assert.True(state.Observe(One, true, 1000));
        state.Reset();
        Assert.False(state.Observe(Empty, true, 1100));
    }

    [Fact]
    public void ConfirmedUnchangedChargesCanRetryButUnknownOrConsumedCannot()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(Full);
        Assert.True(state.CanRetry(Full));
        Assert.False(state.CanRetry(default));
        Assert.False(state.CanRetry(One));
        Assert.True(state.Observe(One, true, 100));
        Assert.False(state.CanRetry(One));
    }

    [Fact]
    public void UnknownChargeBeforeCannotConfirmPreexistingNightsoul()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(default);
        Assert.False(state.Observe(One, true, 100));
        state.BeginAttempt(new VaresaCharges(VaresaChargeDot.Unknown, VaresaChargeDot.Depleted));
        Assert.False(state.Observe(One, true, 400)); // 未知→亮、既有灰点没有变化，不能确认本次消耗。
        Assert.False(state.Observe(Empty, true, 500)); // 未知→灰同样不是已证实的消耗。
    }
}
