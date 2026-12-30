using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using Moq;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

[Collection("GlobalConfigService")]
public class TeapotTravelStopTests : IDisposable
{
    private static readonly System.Reflection.PropertyInfo ConfigProperty = typeof(ConfigService).GetProperty(nameof(ConfigService.Config))!;
    private readonly AllConfig? _previousConfig = ConfigService.Config;

    public TeapotTravelStopTests() => ConfigProperty.SetValue(null, new AllConfig());

    public void Dispose() => ConfigProperty.SetValue(null, _previousConfig);

    private readonly Waypoint _previous = new() { X = 50, Y = 100, MoveMode = "run" };
    private readonly Waypoint _point = new() { X = 100, Y = 100, MoveMode = "dash" };
    private readonly TeapotApproachGuard _guard = new();
    private TeapotApproachAction Sample(float x, float y, long tick, bool eligible = true, bool allowPass = true, double radius = 4) =>
        _guard.Observe(_point, _previous, new Point2f(x, y), tick, eligible, radius, allowPass);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GroundAirOnlyPlungesOnceAfterTwoSecondsOfWhiteAcrossPoints(bool jumped)
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var guard = new GroundSpaceGuard();
        await using var point = new PathExecutor.TeapotHurryOnState { MwktiaoIn = jumped, GroundJumpSent = jumped };
        await using var next = new PathExecutor.TeapotHurryOnState();
        bool Frame(PathExecutor.TeapotHurryOnState state, bool white, long tick) =>
            PathExecutor.ApplyGroundAirFrame(guard, state, white, tick, tick, CancellationToken.None);
        Assert.False(Frame(point, false, 500));
        Assert.False(guard.Tracking);
        for (long tick = 1000; tick < 3000; tick += 200)
            Assert.False(Frame(tick < 2000 ? point : next, true, tick));
        Assert.False(Frame(next, true, 2999));
        channel.Verify(c => c.SimulateAction(GIActions.NormalAttack, It.IsAny<KeyType>()), Times.Never);
        Assert.True(Frame(next, true, 3000));
        Assert.True(Frame(next, true, 3200));
        Assert.False(Frame(next, false, 3300));
        Assert.False(guard.Tracking);
        Assert.False(guard.Landing);
        channel.Verify(c => c.SimulateAction(GIActions.NormalAttack, KeyType.KeyPress), Times.Once);
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, KeyType.KeyUp), Times.Once);
        channel.Verify(c => c.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp), Times.Once);
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, It.IsAny<KeyType>()), Times.Never);
    }

    [Fact]
    public async Task GroundJumpDarkPixelCannotTriggerEvenWhenJumpAndRideContinue()
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var guard = new GroundSpaceGuard();
        await using var point = new PathExecutor.TeapotHurryOnState { MwktiaoIn = true, GroundJumpSent = true };
        for (long tick = 1000; tick <= 5000; tick += 200)
            Assert.False(PathExecutor.ApplyGroundAirFrame(guard, point, false, tick, tick, CancellationToken.None));
        Assert.False(guard.Tracking);
        Assert.False(point.MwktiaoIn);
        Assert.True(point.GroundJumpSent);
        channel.Verify(c => c.SimulateAction(GIActions.NormalAttack, It.IsAny<KeyType>()), Times.Never);
    }

    [Fact]
    public void F073SecondJumpCannotInheritTimeAfterOneDarkFrame()
    {
        var guard = new GroundSpaceGuard();
        for (long tick = 1000; tick <= 1600; tick += 200) Assert.False(guard.Observe(true, tick, tick));
        Assert.False(guard.Observe(false, 1687, 1687));
        Assert.False(guard.Tracking);
        for (long tick = 2643; tick < 4643; tick += 200) Assert.False(guard.Observe(true, tick, tick));
        Assert.False(guard.Observe(true, 4642, 4642));
        Assert.True(guard.Observe(true, 4643, 4643));
    }

    [Theory]
    [InlineData(250, 250, 250, true)]
    [InlineData(255, 255, 255, true)]
    [InlineData(249, 255, 255, false)]
    [InlineData(255, 249, 255, false)]
    [InlineData(255, 255, 249, false)]
    [InlineData(255, 253, 255, true)]
    [InlineData(34, 31, 30, false)]
    public void GroundAirReadsOnlySecondSlotPixel(byte blue, byte green, byte red, bool expected)
    {
        Assert.Equal(expected, GroundSpaceGuard.HasAirIndicator(new Vec3b(blue, green, red)));
    }

    [Fact]
    public void GroundSpaceRequiresTextInSecondSlotNotJustWhitePixelOrOtherKey()
    {
        using var frame = new ImageRegion(new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black), 0, 0);
        using var template = new Mat(23, 60, MatType.CV_8UC1, Scalar.White);
        Cv2.PutText(template, "Space", new Point(4, 17), HersheyFonts.HersheySimplex, 0.5, Scalar.Black);
        using var color = new Mat();
        Cv2.CvtColor(template, color, ColorConversionCodes.GRAY2BGR);
        using var other = new Mat(frame.SrcMat, new Rect(1670, 1027, 60, 23));
        color.CopyTo(other);
        frame.SrcMat.Set(1028, 1584, new Vec3b(255, 255, 255));
        Assert.False(PathExecutor.ReadGroundSpace(frame, template));
        using var second = new Mat(frame.SrcMat, new Rect(1565, 1028, 60, 23));
        color.CopyTo(second);
        Assert.True(PathExecutor.ReadGroundSpace(frame, template));
        frame.SrcMat.Set(1028, 1584, new Vec3b(34, 31, 30));
        Assert.False(PathExecutor.ReadGroundSpace(frame, template));
    }

    [Fact]
    public void GroundSpaceWorksWithoutAnyTravelStateDuringFineApproach()
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var guard = new GroundSpaceGuard();
        for (long tick = 1000; tick < 3000; tick += 200)
            Assert.False(PathExecutor.ApplyGroundAirFrame(guard, null, true, tick, tick, CancellationToken.None));
        Assert.True(PathExecutor.ApplyGroundAirFrame(guard, null, true, 3000, 3000, CancellationToken.None));
        Assert.False(PathExecutor.ApplyGroundAirFrame(guard, null, false, 3100, 3100, CancellationToken.None));
        channel.Verify(c => c.SimulateAction(GIActions.NormalAttack, KeyType.KeyPress), Times.Once);
    }

    [Fact]
    public void GroundAirDoesNotCountMissingStaleOrRepeatedFrames()
    {
        var guard = new GroundSpaceGuard();
        Assert.False(guard.Observe(true, 1000, 1000));
        Assert.False(guard.Observe(false, 1000, 1000));
        Assert.True(guard.Tracking);
        Assert.False(guard.Observe(null, 1200, 1200));
        Assert.False(guard.Tracking);
        Assert.False(guard.Observe(true, 1500, 1500));
        Assert.False(guard.Observe(true, 4500, 4500)); // 采样中断不能证明持续亮灯
        for (long tick = 4800; tick < 6500; tick += 300) Assert.False(guard.Observe(true, tick, tick));
        Assert.False(guard.Observe(true, 6500, 7001));
        Assert.True(guard.Observe(true, 6500, 6500));
        Assert.False(guard.Observe(null, 6700, 6700));
        Assert.True(guard.Landing);
        Assert.False(guard.LandingExpired(9499));
        Assert.True(guard.LandingExpired(9500));
        guard.Reset();
        Assert.False(guard.Landing);
    }

    [Theory]
    [InlineData("dash", "", true)]
    [InlineData("run", "fight", true)]
    [InlineData("walk", "", true)]
    [InlineData("jump", "", true)]
    [InlineData("climb", "", true)]
    [InlineData("swim", "", true)]
    [InlineData("dash", "stop_flying", true)]
    [InlineData("fly", "", false)]
    [InlineData("fly", "stop_flying", false)]
    public void GroundAirDependsOnlyOnCurrentMoveMode(string move, string action, bool expected)
    {
        _point.MoveMode = move;
        _point.Action = action;
        Assert.Equal(expected, GroundSpaceGuard.Applies(_point));
    }

    [Fact]
    public void MavuikaClimbDropsOncePerConfirmedRideAcrossPointsAndIconLoss()
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var ride = new TeapotMavuikaRideState();
        bool Drop(string move, long tick, MotionStatus motion = MotionStatus.Climb) =>
            PathExecutor.TryDropMavuikaClimb(ride, move, motion, tick, tick, CancellationToken.None);
        Assert.False(Drop("dash", 900));
        ride.Observe(TeapotMavuikaIcon.Riding, 1000);
        Assert.False(Drop("climb", 1100));
        Assert.False(Drop("fly", 1200, MotionStatus.Fly));
        Assert.False(Drop("dash", 1300, MotionStatus.Normal));
        Assert.False(PathExecutor.TryDropMavuikaClimb(ride, "dash", MotionStatus.Climb, 1400, 1901, CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() => PathExecutor.TryDropMavuikaClimb(ride, "dash", MotionStatus.Climb, 1500, 1500, new CancellationToken(true)));
        Assert.True(Drop("dash", 1600));
        ride.Observe(TeapotMavuikaIcon.Unknown, 1700);
        Assert.False(Drop("run", 1800));
        ride.Observe(TeapotMavuikaIcon.Riding, 1900);
        Assert.False(Drop("jump", 2000));
        channel.Verify(c => c.SimulateAction(GIActions.Drop, KeyType.KeyPress), Times.Once);
        ride.Reset();
        Assert.False(Drop("dash", 2100));
        ride.Observe(TeapotMavuikaIcon.Riding, 2200);
        Assert.True(Drop("walk", 2300));
        channel.Verify(c => c.SimulateAction(GIActions.Drop, KeyType.KeyPress), Times.Exactly(2));
        channel.Verify(c => c.SimulateAction(GIActions.NormalAttack, It.IsAny<KeyType>()), Times.Never);
    }

    [Fact]
    public void ZF008FlightClimbDropsOnceWithoutCurrentRideIcon()
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var ride = new TeapotMavuikaRideState();
        bool Check(long tick, bool confirmed) => PathExecutor.TryDropMavuikaClimb(ride, "fly", MotionStatus.Climb,
            tick, tick, CancellationToken.None, confirmed);
        Assert.False(Check(900, false));
        Assert.True(Check(1000, true));
        for (int i = 1; i < 8; i++) Assert.False(Check(1000 + i * 350, true));
        channel.Verify(c => c.SimulateAction(GIActions.Drop, KeyType.KeyPress), Times.Once);
        channel.Verify(c => c.SimulateAction(GIActions.NormalAttack, It.IsAny<KeyType>()), Times.Never);
    }

    [Fact]
    public void ClimbAfterRideIconDisappearsStillHasOneDropUntilReset()
    {
        var ride = new TeapotMavuikaRideState();
        ride.Observe(TeapotMavuikaIcon.Riding, 1000);
        for (int i = 1; i <= 3; i++) ride.Observe(TeapotMavuikaIcon.Boardable, 1000 + 300 * i);
        Assert.False(ride.Active);
        Assert.True(ride.TryDropFromClimb(false));
        Assert.False(ride.TryDropFromClimb(false));
        ride.Reset();
        Assert.False(ride.TryDropFromClimb(false));
    }

    [Fact]
    public async Task GroundAirCancellationPreemptsAttack()
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var guard = new GroundSpaceGuard();
        await using var point = new PathExecutor.TeapotHurryOnState();
        for (long tick = 1000; tick < 3000; tick += 300) guard.Observe(true, tick, tick);
        Assert.Throws<OperationCanceledException>(() => PathExecutor.ApplyGroundAirFrame(guard, point,
            true, 3000, 3000, new CancellationToken(true)));
        Assert.False(guard.Landing);
        channel.Verify(c => c.SimulateAction(GIActions.NormalAttack, It.IsAny<KeyType>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrbitBrakesWithOrWithoutSkillAndOnlyConfirmedSkillNeedsExit(bool skillConfirmed)
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        await using var point = new PathExecutor.TeapotHurryOnState();
        Sample(110, 100, 100);
        Sample(107, 107, 400);
        var action = Sample(100, 110, 700);
        Assert.Equal(TeapotApproachAction.Brake, action);
        PathExecutor.BrakeApproach(point, action, 4, skillConfirmed);
        Assert.Equal(!skillConfirmed, point.OrdinaryMoveOnly);
        Assert.False(point.CanResumeForward);
        Assert.False(point.SprintMouseLogo);
        Assert.Equal(4, point.StopDistance);
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, KeyType.KeyUp), Times.Once);
        channel.Verify(c => c.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp), Times.Once);
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, It.IsAny<KeyType>()), Times.Never);
        point.FinishApproachTurn();
        Assert.Equal(!skillConfirmed, point.CanResumeForward);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedOrbitAfterBrakingAtSamePositionAsFightCanBrakeAgain(bool skillConfirmed)
    {
        await using var point = new PathExecutor.TeapotHurryOnState();
        var fight = new Waypoint { X = _point.X, Y = _point.Y, Action = "fight", MoveMode = "dash" };
        for (int lap = 0; lap < 2; lap++)
        {
            Assert.True(point.CanTrackApproach(_point, true));
            for (int i = 0; i <= 6; i++)
            {
                double angle = (i + lap * 6) * Math.PI / 10;
                var position = new Point2f(100 + (float)(7.3 * Math.Cos(angle)), 100 + (float)(7.3 * Math.Sin(angle)));
                var action = _guard.Observe(_point, fight, position, lap * 1000 + i * 100, true, point.StopDistance, true);
                Assert.Equal(i == 6 ? TeapotApproachAction.Brake : TeapotApproachAction.None, action);
            }
            point.BeginApproachStop(TeapotApproachAction.Brake, 4, skillConfirmed && lap == 0);
            _guard.Reset();
            Assert.False(point.CanTrackApproach(_point, true));
            point.TravelStopReady = skillConfirmed;
            point.ConfirmTravelStopped();
            Assert.False(point.CanTrackApproach(_point, true));
            point.FinishApproachTurn();
            Assert.True(point.CanTrackApproach(_point, true));
            Assert.True(point.TravelStopRequested);
            Assert.False(point.SprintMouseLogo);
        }
        Assert.False(point.CanTrackApproach(fight, true));
        Assert.False(point.CanTrackApproach(_point, false));
        Assert.False(point.CanTrackApproach(new Waypoint { MoveMode = "dash", SyncPointId = "sync" }, true));
        // 停车后的直线接近保留原到点判定，不能把停车前后的坐标连成一次穿点。
        for (int x = 108; x >= 103; x--)
            Assert.Equal(TeapotApproachAction.None, _guard.Observe(_point, fight, new Point2f(x, 100), 2000 + (108 - x) * 100, true, 4, true));
        point.BeginApproachStop(TeapotApproachAction.Passed, 4, false);
        Assert.False(point.CanTrackApproach(_point, true));
    }

    [Fact]
    public void CrossingAtSharpActualAngleFinishesOnlyThePlainPoint()
    {
        var next = new Waypoint { X = 150, Y = 100, MoveMode = "run" };
        double turn = ContinuousTravelDecisions.ActualTurnAngle(_previous, _point, next, new(104, 108), new Point2f(96, 92));
        Assert.True(ContinuousTravelDecisions.TurnTooSharp(turn, "玛薇卡"));
        Assert.Equal(TeapotApproachAction.None, Sample(96, 92, 100));
        Assert.Equal(TeapotApproachAction.Passed, Sample(104, 108, 200));
    }

    [Theory]
    [InlineData("target", null, null, true)]
    [InlineData("path", "fight", null, true)]
    [InlineData("path", "combat_script", null, true)]
    [InlineData("path", null, "sync", true)]
    [InlineData("path", null, null, false)]
    public void CrossingProtectedPointCanOnlyBrake(string type, string? action, string? sync, bool allowPass)
    {
        _point.Type = type;
        _point.Action = action;
        _point.SyncPointId = sync;
        Sample(92, 100, 100);
        Assert.Equal(TeapotApproachAction.Brake, Sample(108, 100, 200, allowPass: allowPass));
    }

    [Fact]
    public void NearMissNeedsTwoOutwardSamplesAndDoesNotWidenDenseRadius()
    {
        Sample(94, 103, 100, radius: 2);
        Assert.Equal(TeapotApproachAction.None, Sample(102, 103, 200, radius: 2));
        Assert.Equal(TeapotApproachAction.None, Sample(105, 103, 300, radius: 2));
        Assert.Equal(TeapotApproachAction.Brake, Sample(109, 103, 400, radius: 2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void BothOrbitDirectionsBrakeWithoutWaitingForAFullLap(int direction)
    {
        for (int i = 0; i <= 6; i++)
        {
            double angle = i * direction * Math.PI / 10;
            Assert.Equal(i == 6 ? TeapotApproachAction.Brake : TeapotApproachAction.None,
                Sample(100 + (float)(10 * Math.Cos(angle)), 100 + (float)(10 * Math.Sin(angle)), i * 100));
        }
    }

    [Fact]
    public void BackAndForthChasingBrakesEvenWhenAnglesCancel()
    {
        for (int i = 0; i < 15; i++)
            Assert.Equal(TeapotApproachAction.None, Sample(90, i % 2 == 0 ? 95 : 105, i * 100));
        Assert.Equal(TeapotApproachAction.Brake, Sample(90, 105, 1500));
    }

    [Fact]
    public void NormalApproachSmallWobbleAndStationaryWallDoNotBrake()
    {
        for (int i = 0; i < 15; i++) Assert.Equal(TeapotApproachAction.None, Sample(75 + i, 100, i * 100));
        for (int i = 15; i < 35; i++) Assert.Equal(TeapotApproachAction.None, Sample(90, 99 + i % 2, i * 100));
        for (int i = 35; i < 80; i++) Assert.Equal(TeapotApproachAction.None, Sample(90, 100, i * 100));
        Assert.Equal(TeapotApproachAction.None, Sample(98, 100, 8000));
    }

    [Fact]
    public void InvalidStaleRepeatedReversedAndJumpingSamplesNeverProvePassage()
    {
        Sample(92, 100, 100);
        Assert.Equal(TeapotApproachAction.None, Sample(108, 100, 100));
        Assert.Equal(TeapotApproachAction.None, Sample(108, 100, 700));
        Assert.Equal(TeapotApproachAction.None, Sample(92, 100, 800));
        Assert.Equal(TeapotApproachAction.None, Sample(100, 100, 900, eligible: false));
        Assert.Equal(TeapotApproachAction.None, Sample(108, 100, 1000));
        Assert.Equal(TeapotApproachAction.None, Sample(80, 100, 1100));
        Assert.Equal(TeapotApproachAction.None, Sample(120, 100, 1200));
    }

    [Fact]
    public async Task BrakeBlocksForwardUntilConfirmedAndTurnedAndResetsAtNextWaypoint()
    {
        await using var point = new PathExecutor.TeapotHurryOnState();
        point.BeginApproachStop(TeapotApproachAction.Brake, 2);
        Assert.False(point.CanResumeForward);
        point.TravelStopReady = true;
        point.ConfirmTravelStopped();
        Assert.False(point.CanResumeForward);
        point.FinishApproachTurn();
        Assert.True(point.CanResumeForward);
        Assert.True(point.TravelStopRequested);
        Assert.False(point.SprintMouseLogo);
        Assert.Equal(2, point.StopDistance);
        await using var next = new PathExecutor.TeapotHurryOnState();
        Assert.False(next.TravelStopRequested);
        Assert.True(next.SprintMouseLogo);
        Assert.Equal(4, next.StopDistance);
    }

    [Theory]
    [InlineData("玛薇卡", "dash", "fight")]
    [InlineData("安娜丝塔夏", "run", null)]
    [InlineData("希诺宁", "dash", null)]
    public async Task WalkingReviewKeepsForwardThroughDismountAndBrakesBeforeSwitch(string role, string move, string? action)
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var state = new TeapotTravelStopState();
        _point.Action = action;
        Assert.True(state.CanKeepWalking(true, role, _point, move, new(75, 100), 25, 1000, 0));
        var step = state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, true, role);
        int held = 0;
        Task Wait(int ms, CancellationToken token) { held += ms; return Task.CompletedTask; }
        await PathExecutor.ApplyStopInputAsync(state, TeapotFooting.ActiveSkill, step, CancellationToken.None, Wait);
        Assert.Equal(role == "玛薇卡" ? 70 : 0, held);
        Assert.True(state.CanKeepWalking(false, role, _point, move, new(79, 100), 21, 1100, 5));
        await PathExecutor.ApplyStopInputAsync(state, TeapotFooting.Transition, TeapotTravelStopStep.Wait, CancellationToken.None, Wait);
        if (role == "玛薇卡")
        {
            channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyDown), Times.Once);
            channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyUp), Times.Once);
            channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyPress), Times.Never);
        }
        else channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyPress), Times.Once);
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, It.IsAny<KeyType>()), Times.Never);
        await PathExecutor.ApplyStopInputAsync(state, TeapotFooting.ActiveSkill, TeapotTravelStopStep.Switch, CancellationToken.None, Wait);
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, KeyType.KeyUp), Times.Once);
        Assert.False(state.CanKeepWalking(false, role, _point, move, new(80, 100), 20, 1200, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MavuikaFlightSendsSingleTapsAndDoesNotReleaseForwardOnCancellation(bool cancel)
    {
        var channel = new Mock<IInputChannel>();
        var keyboard = new Mock<IKeyboardInput>();
        channel.SetupGet(c => c.Keyboard).Returns(keyboard.Object);
        using var route = new CancellationTokenSource();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        InputHub.Foreground.Keyboard.KeyDown(Vanara.PInvoke.User32.VK.VK_W);
        int elapsed = 0;
        Task Wait(int ms, CancellationToken token)
        {
            elapsed += ms;
            if (elapsed > 480 && cancel) route.Cancel();
            return Task.CompletedTask;
        }
        void Jump() => InputHub.Foreground.SimulateAction(GIActions.Jump);
        Task Flight() => MwkFlyJumpDecisions.RunRouteFlightAsync(900, 600, 200, () => true,
            () => { Jump(); return Task.CompletedTask; }, Jump, Wait, () => elapsed, route.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Flight);
        else await Flight();

        channel.Verify(c => c.SimulateAction(GIActions.Jump, KeyType.KeyPress), Times.Exactly(cancel ? 1 : 2));
        channel.Verify(c => c.SimulateAction(GIActions.Jump, KeyType.KeyDown), Times.Never);
        keyboard.Verify(k => k.KeyUp(Vanara.PInvoke.User32.VK.VK_W), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WalkingExitPulseDoesNotBlockNavigationOrLeakEOnStop(bool cancel)
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        using var route = new CancellationTokenSource();
        await using var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true, TravelStopRequested = true, MovementToken = route.Token };
        var state = point.TravelStop;
        _point.Action = "fight";
        Assert.True(state.CanKeepWalking(true, "玛薇卡", _point, "dash", new(45, 100), 55, 1000, 0));
        var step = state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, true, "玛薇卡");
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Press(CancellationToken token) => PathExecutor.ApplyStopInputAsync(state, TeapotFooting.ActiveSkill, step, token,
            (ms, ct) => { Assert.Equal(70, ms); return release.Task.WaitAsync(ct); });
        Assert.True(point.TryStartExitPulse(Press, route.Token));
        Assert.True(point.HurryInputBusy);
        Assert.False(point.TryStartExitPulse(Press, route.Token));
        Assert.True(state.CanKeepWalking(false, "玛薇卡", _point, "dash", new(48, 100), 52, 1100, 0));
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, It.IsAny<KeyType>()), Times.Never());
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyUp), Times.Never());
        if (!cancel)
        {
            release.SetResult(true);
            await point.MovementAction;
        }
        await point.StopRelayActionAsync(route.Token);
        Assert.False(point.ExitPulsePending);
        Assert.False(point.HurryInputBusy);
        Assert.False(route.IsCancellationRequested);
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyDown), Times.Once());
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyUp), Times.Once());
    }

    [Theory]
    [InlineData((int)TeapotFooting.GroundUncertain, true)]
    [InlineData((int)TeapotFooting.Unknown, false)]
    [InlineData((int)TeapotFooting.Airborne, false)]
    public async Task ExitReviewKeepsWOnlyForBriefSkillIconLossOnConfirmedGround(int value, bool keepWalking)
    {
        var footing = (TeapotFooting)value;
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var state = new TeapotTravelStopState();
        _point.Action = "fight";
        Assert.True(state.CanKeepWalking(true, "玛薇卡", _point, "dash", new(45, 100), 55, 1000, 0));
        var step = state.Observe(TeapotFooting.ActiveSkill, 1000, 1010, true, "玛薇卡");
        Task Wait(int ms, CancellationToken token) => Task.CompletedTask;
        await PathExecutor.ApplyStopInputAsync(state, TeapotFooting.ActiveSkill, step, CancellationToken.None, Wait);
        Assert.True(state.CanKeepWalking(false, "玛薇卡", _point, "dash", new(49, 100), 51, 1100, 0));
        step = state.Observe(footing, 1100, 1110, true, footing == TeapotFooting.Unknown ? null : "玛薇卡");
        await PathExecutor.ApplyStopInputAsync(state, footing, step, CancellationToken.None, Wait);
        Assert.Equal(keepWalking, state.Walking);
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, KeyType.KeyUp), keepWalking ? Times.Never() : Times.Once());
        if (keepWalking)
        {
            Assert.True(state.CanKeepWalking(false, "玛薇卡", _point, "dash", new(53, 100), 47, 1300, 0));
            step = state.Observe(footing, 1300, 1310, true, "玛薇卡");
            await PathExecutor.ApplyStopInputAsync(state, footing, step, CancellationToken.None, Wait);
            Assert.True(state.Walking);
            // 每帧定位都有效，技能图标直到下车动画结束仍可能未恢复。
            for (long tick = 1500; tick <= 2100; tick += 200)
            {
                Assert.True(state.CanKeepWalking(false, "玛薇卡", _point, "dash", new(54, 100), 46, tick, 0));
                step = state.Observe(footing, tick, tick + 10, true, "玛薇卡");
                await PathExecutor.ApplyStopInputAsync(state, footing, step, CancellationToken.None, Wait);
                Assert.True(state.Walking);
            }
            step = state.Observe(footing, 2200, 2210, true, "玛薇卡");
            await PathExecutor.ApplyStopInputAsync(state, footing, step, CancellationToken.None, Wait);
            Assert.False(state.Walking);
            channel.Verify(c => c.SimulateAction(GIActions.MoveForward, KeyType.KeyUp), Times.Once());
        }
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyDown), Times.Once());
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, KeyType.KeyUp), Times.Once());
    }

    [Theory]
    [InlineData("dash", "fly", "stop_flying", true, true)]
    [InlineData("dash", "fly", "stop_flying", false, false)]
    [InlineData("dash", "jump", "", true, true)]
    [InlineData("jump", "dash", "", true, true)]
    [InlineData("jump", "dash", "fight", true, false)]
    [InlineData("dash", "jump", "combat_script", true, false)]
    [InlineData("dash", "climb", "", true, false)]
    public void MavuikaBridgeKeepsOnlyCompatibleRouteActions(string from, string to, string action, bool fly, bool expected)
    {
        _point.MoveMode = from;
        var next = new Waypoint { X = 150, Y = 110, MoveMode = to, Action = action };
        bool bridge = ContinuousTravelDecisions.CanBridgeMavuika(_point, next, fly);
        Assert.Equal(expected, bridge);
        var point = new PathExecutor.TeapotHurryOnState { MavuikaBridgeTarget = bridge ? next : null };
        Assert.False(point.Bridges(next, "安娜丝塔夏"));
        Assert.False(point.Bridges(new Waypoint { MoveMode = to }, "玛薇卡"));
        var plan = point.TravelDistance.PlanGround("连续赶路", _point, next, 41.4, "玛薇卡", 45, false, point.Bridges(next, "玛薇卡"));
        Assert.Equal(!expected, plan.NeedsExit(20));
        Assert.True(point.TravelDistance.PlanGround("连续赶路", _point, next, 41.4, "玛薇卡", 45, true, bridge).NeedsExit(20));
        next.SyncPointId = "sync";
        Assert.False(ContinuousTravelDecisions.CanBridgeMavuika(_point, next, fly));
        next.SyncPointId = null;
        _point.PickupTargetCount = new(1, 0);
        Assert.False(ContinuousTravelDecisions.CanBridgeMavuika(_point, next, fly));
    }

    [Fact]
    public void ShortWalkBetweenTwoGroundSegmentsCanCarryButCannotStartSkill()
    {
        var walk = new Waypoint { X = 108, Y = 100, MoveMode = "walk" };
        var next = new Waypoint { X = 120, Y = 101, MoveMode = "run" };
        Assert.True(ContinuousTravelDecisions.WalkBetweenTravelPoints(_point, walk, next, "玛薇卡"));
        Assert.False(TeapotRelayDecisions.CanTravel("玛薇卡", walk.MoveMode, true));
        Assert.False(TeapotRelayDecisions.CanContinue("连续赶路", _point, walk, 8));
        var distance = new TeapotTravelDistance();
        Assert.False(distance.PlanGround("连续赶路", _point, walk, 8, "玛薇卡", 45, false, true).NeedsExit(4));
        Assert.False(distance.PlanGround("连续赶路", walk, next, 12, "玛薇卡", 45, false, true).NeedsExit(4));
        next.X = 100;
        Assert.False(ContinuousTravelDecisions.WalkBetweenTravelPoints(_point, walk, next, "玛薇卡"));
        next.X = 120;
        next.Action = "fight";
        Assert.False(ContinuousTravelDecisions.WalkBetweenTravelPoints(_point, walk, next, "玛薇卡"));
        next.Action = null;
        walk.SyncPointId = "sync";
        Assert.False(ContinuousTravelDecisions.WalkBetweenTravelPoints(_point, walk, next, "玛薇卡"));
    }

    [Fact]
    public void E005SwitchWaitsForFreshIdentityAndAllowsOneRetryWithoutBlockingIce()
    {
        Assert.True(TeapotRelayDecisions.WaitForGroundSwitch(1000, 1000, 1100, true));
        Assert.True(TeapotRelayDecisions.WaitForGroundSwitch(1000, 1150, 1150, false));
        Assert.False(TeapotRelayDecisions.WaitForGroundSwitch(1000, 1300, 1300, true));
        Assert.False(TeapotRelayDecisions.WaitForGroundSwitch(1000, 1000, 1600, false));
        var point = new PathExecutor.TeapotHurryOnState();
        var now = DateTime.UnixEpoch;
        Assert.Equal(now, point.GroundSwitchRetryAfter("玛薇卡", now));
        Assert.Equal(now.AddSeconds(3), point.GroundSwitchRetryAfter("玛薇卡", now));
        var candidates = TeapotRelayDecisions.StartupCandidates("玛薇卡", "安娜丝塔夏", ["玛薇卡", "安娜丝塔夏"],
            74.1, name => name == "玛薇卡" ? 45 : 25, _ => true);
        Assert.Equal("安娜丝塔夏", TeapotRelayDecisions.Choose("伊涅芙", candidates,
            name => name == "玛薇卡" ? TravelAvailability.Unavailable : TravelAvailability.Ready));
    }

    [Fact]
    public void FightHasNoPreBrakingAtAnySpeedAndKeepsStartDistance()
    {
        _point.Action = "fight";
        var distance = new TeapotTravelDistance();
        distance.Publish(72, 1000, true);
        distance.Publish(66, 1100, true);
        var plan = distance.PlanGround("连续赶路", _point, null, null, "玛薇卡", 45, false);
        Assert.Equal(0, plan.ExitDistance);
        Assert.False(plan.NeedsExit(66));
        Assert.False(plan.NeedsExit(10));
        Assert.False(plan.NeedsExit(66, starting: true));
        Assert.Equal(45, plan.StartDistance);
    }

    [Fact]
    public async Task B024BoardingRemainsStartupUntilBoardSequenceReportsRiding()
    {
        await using var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        _point.Action = "fight";
        var plan = point.TravelDistance.PlanGround("连续赶路", _point, null, null, "玛薇卡", 45, false);
        var ready = new TaskCompletionSource<bool>();
        point.SoloAction = ready.Task;
        point.MavuikaFirstPressAt = DateTime.UtcNow;
        // 第三次上车 E 后，脱困已经把等待确认算作赶路，实际还没有上车结论。
        point.ObserveSkillTravel(true, 1000, true);
        Assert.True(point.SkillTravelActive);
        Assert.False(point.NeedsGroundExit(plan, "玛薇卡", 51.9, point.StartingTravel));
        Assert.False(point.NeedsGroundExit(plan, "玛薇卡", 45, point.StartingTravel));
        Assert.False(point.NeedsGroundExit(plan, "玛薇卡", 43.5, point.StartingTravel)); // B048 已发完 6 次 E
        Assert.False(point.NeedsGroundExit(plan, "玛薇卡", 10, point.StartingTravel));
        _point.Action = "combat_script";
        var script = point.TravelDistance.PlanGround("连续赶路", _point, null, null, "玛薇卡", 45, false);
        Assert.True(point.NeedsGroundExit(script, "玛薇卡", 43.5, point.StartingTravel));
        point.MavuikaActivationObserved = true;
        Assert.False(point.NeedsGroundExit(plan, "玛薇卡", 51.9, point.StartingTravel));
        Assert.False(point.NeedsGroundExit(plan, "玛薇卡", 10, point.StartingTravel));
        ready.SetResult(true);
    }

    [Theory]
    [InlineData(1200, 49, 0, true)]
    [InlineData(1200, 49, 16, true)]
    [InlineData(1200, 49, 31, false)]
    [InlineData(1200, 11, 0, false)]
    [InlineData(1200, 57, 0, false)]
    [InlineData(1500, 49, 0, false)]
    public void MavuikaCanResumeAfterFreshGroundFrameBeforeStopConfirmation(long tick, double remaining, float angle, bool expected)
    {
        var state = new TeapotTravelStopState();
        _point.Action = "fight";
        Assert.True(state.CanKeepWalking(true, "玛薇卡", _point, "dash", new(45, 100), 55, 1000, 0));
        Assert.Equal(TeapotTravelStopStep.Dismount, state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, true, "玛薇卡"));
        var step = state.Observe(TeapotFooting.Unknown, 1100, 1100, true);
        Assert.False(state.CanMoveDuringReview(TeapotFooting.Unknown, step));
        state.StopWalking();
        step = state.Observe(TeapotFooting.Ground, tick, tick, true, "玛薇卡");
        Assert.Equal(TeapotTravelStopStep.Wait, step);
        Assert.True(state.CanMoveDuringReview(TeapotFooting.Ground, step));
        Assert.Equal(expected, state.TryResumeWalkingReview(_point, "dash", new((float)(100 - remaining), 100), remaining, tick, angle));
        Assert.Equal(expected, state.Walking);
        Assert.False(state.TryResumeWalkingReview(_point, "dash", new(51, 100), 49, tick, 0));
        if (tick == 1500)
        {
            Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, 1600, 1600, true, "玛薇卡"));
            Assert.True(state.TryResumeWalkingReview(_point, "dash", new(51, 100), 49, 1600, 0));
        }
    }

    [Fact]
    public void MavuikaCannotResumeAfterBrakeAtNodeOrWithoutPriorForwardMovement()
    {
        var state = new TeapotTravelStopState();
        state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, true, "玛薇卡");
        Assert.False(state.CanResumeWalkingReview);
        Assert.True(state.CanKeepWalking(true, "玛薇卡", _point, "dash", new(80, 100), 20, 1100, 0));
        state.StopWalking();
        state.Observe(TeapotFooting.Transition, 1200, 1200, true, "玛薇卡");
        Assert.False(state.TryResumeWalkingReview(_point, "dash", new(90.6f, 100), 9.4, 1200, 2));
        Assert.False(state.CanResumeWalkingReview);
    }

    [Theory]
    [InlineData("瓦雷莎", "run", "path", null)]
    [InlineData("希诺宁", "dash", "target", null)]
    [InlineData("玛薇卡", "walk", "path", null)]
    [InlineData("玛薇卡", "fly", "path", null)]
    [InlineData("玛薇卡", "dash", "target", null)]
    [InlineData("安娜丝塔夏", "dash", "path", "combat_script")]
    public void WalkingReviewExcludesOtherMovementAndActionBoundaries(string role, string move, string type, string? action)
    {
        _point.Type = type;
        _point.Action = action;
        Assert.False(new TeapotTravelStopState().CanKeepWalking(true, role, _point, move, new(75, 100), 25, 1000, 0));
    }

    [Fact]
    public void F021SlowSamplingDoesNotBrakeAt23UnitsWithStableHeading()
    {
        var state = new TeapotTravelStopState();
        _point.Action = "fight";
        Assert.True(state.CanKeepWalking(true, "玛薇卡", _point, "dash", new(65.4f, 100), 34.6, 1000, 0));
        Assert.True(state.CanKeepWalking(false, "玛薇卡", _point, "dash", new(76.5f, 100), 23.5, 1275, -3));
        Assert.False(state.CanKeepWalking(false, "玛薇卡", _point, "dash", new(90, 100), 10, 1490, 0));
    }

    [Theory]
    [InlineData(88f, 1100L, 0f)] // 已到制动距离
    [InlineData(84f, 1100L, 0f)] // 步幅过大，下一帧可能越点
    [InlineData(120f, 1100L, 0f)] // 经过节点
    [InlineData(74f, 1100L, 0f)] // 远离节点
    [InlineData(79f, 1000L, 0f)] // 重复帧
    [InlineData(79f, 1301L, 0f)] // 采样中断
    [InlineData(79f, 1100L, 15f)]
    [InlineData(79f, 1100L, null)]
    public void WalkingReviewRejectsUnsafeProgress(float x, long tick, float? angle)
    {
        var state = new TeapotTravelStopState();
        Assert.True(state.CanKeepWalking(true, "玛薇卡", _point, "dash", new(75, 100), 25, 1000, 0));
        Assert.False(state.CanKeepWalking(false, "玛薇卡", _point, "dash", new(x, 100), Math.Abs(100 - x), tick, angle));
    }

    [Theory]
    [InlineData("安娜丝塔夏")]
    [InlineData("玛薇卡")]
    [InlineData("奥黛塔")]
    [InlineData(null)]
    public void F002SwimmingContinuesTowardsPlainPointWithoutClaimingGround(string? role)
    {
        var point = new PathExecutor.TeapotHurryOnState { TravelStopRequested = true };
        var state = point.TravelStop;
        Assert.False(state.ObserveOrdinaryMovement(_point, role, true, false, 1000, false));
        Assert.False(state.ObserveOrdinaryMovement(_point, role, true, false, 1000, false));
        Assert.False(state.ObserveOrdinaryMovement(_point, role, true, false, 1400, false));
        Assert.True(state.ObserveOrdinaryMovement(_point, role, true, false, 1550, false));
        point.ResumeOrdinaryMovement();
        Assert.True(point.OrdinaryMoveOnly);
        Assert.False(point.TravelStopReady);
        Assert.False(point.CanResumeForward); // 只允许当前复核的新帧发 W
        Assert.False(point.SprintMouseLogo);
        Assert.False(state.ObserveOrdinaryMovement(_point, role, false, false, 1700, true));
        point.EndOrdinaryMovement();
        Assert.False(point.OrdinaryMoveOnly);
        Assert.False(point.TravelStopReady);
        Assert.NotSame(state, point.TravelStop);
    }

    [Fact]
    public void UnreadableSkillDoesNotNeedRouteRetryWhenMovementIsVerified()
    {
        var state = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Dismount, state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, true, "安娜丝塔夏"));
        Assert.False(state.ObserveOrdinaryMovement(_point, "安娜丝塔夏", false, true, 3999, false));
        Assert.False(state.ObserveOrdinaryMovement(_point, "安娜丝塔夏", false, true, 4000, false));
        Assert.False(state.ObserveOrdinaryMovement(_point, "玛薇卡", false, true, 4100, false));
        Assert.True(state.ObserveOrdinaryMovement(_point, "玛薇卡", false, true, 4200, false));
        Assert.False(state.ObserveOrdinaryMovement(_point, "玛薇卡", false, false, 4300, true));
    }

    [Theory]
    [InlineData("path", "fight", null)]
    [InlineData("path", "combat_script", null)]
    [InlineData("path", null, "sync")]
    [InlineData("target", null, null)]
    public void OrdinaryMovementFallbackNeverAuthorizesActions(string type, string? action, string? sync)
    {
        _point.Type = type;
        _point.Action = action;
        _point.SyncPointId = sync;
        var state = new TeapotTravelStopState();
        Assert.False(state.ObserveOrdinaryMovement(_point, "玛薇卡", true, false, 1000, false));
        Assert.False(state.ObserveOrdinaryMovement(_point, "玛薇卡", true, false, 1100, false));
        Assert.False(state.ObserveOrdinaryMovement(_point, "玛薇卡", false, true, 1200, true));
    }

    [Theory]
    [InlineData("玛薇卡", "fight")]
    [InlineData("安娜丝塔夏", null)]
    [InlineData("希诺宁", null)]
    public async Task OrdinaryNavigationDoesNotWaitForExitEvidenceOrBrakeAtTwelve(string role, string? action)
    {
        _point.Action = action;
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        await using var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true, TravelStopRequested = true };
        var state = point.TravelStop;
        state.NavigationOwnsForward = TeapotTravelStopState.CanReviewDuringNavigation(_point, "dash", role);
        Assert.True(point.ReviewingDuringNavigation);
        Assert.True(point.CanResumeForward);
        Assert.False(point.NeedsArrivalReview);
        Assert.False(point.TravelStopReady);
        var step = state.Observe(TeapotFooting.ActiveSkill, 1000, 1000, false, role);
        Assert.Equal(TeapotTravelStopStep.Dismount, step);
        await PathExecutor.ApplyStopInputAsync(state, TeapotFooting.ActiveSkill, step, CancellationToken.None, (_, _) => Task.CompletedTask);
        step = state.Observe(TeapotFooting.Unknown, 1200, 1200, false);
        await PathExecutor.ApplyStopInputAsync(state, TeapotFooting.Unknown, step, CancellationToken.None, (_, _) => Task.CompletedTask);
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, It.IsAny<KeyType>()), Times.Never);
        Assert.True(point.CanResumeForward);
        Assert.False(point.NeedsArrivalReview);
        point.BeginApproachStop(TeapotApproachAction.Brake, 2);
        Assert.False(point.CanResumeForward);
        Assert.True(point.AwaitingApproachTurn);
        Assert.True(point.OrdinaryMoveOnly);
        Assert.False(point.TravelStopReady);
        Assert.False(point.NeedsArrivalReview);
    }

    [Theory]
    [InlineData("target", null, null, "玛薇卡")]
    [InlineData("path", "combat_script", null, "玛薇卡")]
    [InlineData("path", null, "sync", "玛薇卡")]
    [InlineData("path", null, null, "瓦雷莎")]
    public void NavigationReviewPreservesPreciseAndBrakeBoundaries(string type, string? action, string? sync, string role)
    {
        _point.Type = type;
        _point.Action = action;
        _point.SyncPointId = sync;
        Assert.False(TeapotTravelStopState.CanReviewDuringNavigation(_point, "dash", role));
        _point.Type = "path";
        _point.Action = null;
        _point.SyncPointId = null;
        _point.PickupTargetCount = new(1, 0);
        Assert.False(TeapotTravelStopState.CanReviewDuringNavigation(_point, "dash", "玛薇卡"));
    }

    [Theory]
    [InlineData("attack(0.3);伊涅芙 e;芙宁娜 e;爱可菲 e;哥伦比娅 e;")]
    [InlineData("attack(0.3)")]
    public void F032ScriptUsesTwentyAndRestoresSprintWithoutChangingScript(string text)
    {
        var point = (WaypointForTrack)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WaypointForTrack));
        point.Type = "path";
        point.MoveMode = "dash";
        point.Action = "combat_script";
        point.CombatScript = CombatScriptParser.ParseContext(text, false);
        var distance = new TeapotTravelDistance();
        distance.Publish(92.4, 1000, true);
        distance.Publish(86.4, 1100, true);
        foreach (var role in new[] { "玛薇卡", "安娜丝塔夏", "希诺宁", "瓦雷莎" })
        {
            var plan = distance.PlanGround("连续赶路", point, null, null, role, 45, false);
            Assert.Equal(20, plan.ExitDistance);
            Assert.Equal(45, plan.StartDistance);
            Assert.False(plan.NeedsExit(86.4));
            Assert.False(plan.NeedsExit(20.1));
            Assert.True(plan.NeedsExit(20));
        }
        Assert.True(TeapotTravelStopState.CanReviewDuringNavigation(point, "dash", "玛薇卡"));
        Assert.True(TeapotRelayDecisions.CanRestoreApproachSprint("连续赶路", point, "dash", true, false));
        Assert.False(TeapotRelayDecisions.CanRestoreApproachSprint("连续赶路", point, "dash", true, true));
        point.SyncPointId = "sync";
        Assert.False(TeapotTravelStopState.CanReviewDuringNavigation(point, "dash", "玛薇卡"));
        point.SyncPointId = null;
        point.CombatScript.CombatCommands.Add(new CombatCommand("", "keypress(F)"));
        Assert.False(TeapotRelayDecisions.CanRestoreApproachSprint("连续赶路", point, "dash", true, false));
        Assert.False(TeapotTravelStopState.CanReviewDuringNavigation(point, "dash", "玛薇卡"));
        Assert.True(distance.PlanGround("连续赶路", point, null, null, "玛薇卡", 45, false).NeedsExit(86.4));
    }

    [Fact]
    public void F027WaitOnlyScriptDoesNotConsumeTheWholeApproach()
    {
        var point = (WaypointForTrack)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WaypointForTrack));
        point.Type = "path";
        point.MoveMode = "dash";
        point.Action = "combat_script";
        point.CombatScript = new CombatScript([], [new CombatCommand("", "wait(0.2)")]);
        var next = new Waypoint { MoveMode = "fly", Action = "stop_flying" };
        var distance = new TeapotTravelDistance();
        Assert.True(TeapotTravelStopDecisions.IsWaitOnly(point));
        foreach (var role in new[] { "玛薇卡", "安娜丝塔夏" })
        {
            Assert.True(TeapotTravelStopState.CanReviewDuringNavigation(point, "dash", role));
            Assert.False(distance.PlanGround("连续赶路", point, next, 35, role, 45, false).NeedsExit(100));
        }
        point.CombatScript.CombatCommands.Add(new CombatCommand("", "keypress(F)"));
        Assert.False(TeapotTravelStopDecisions.IsWaitOnly(point));
        Assert.True(distance.PlanGround("连续赶路", point, next, 35, "玛薇卡", 45, false).NeedsExit(88.8));
        point.CombatScript = null;
        Assert.False(TeapotTravelStopDecisions.IsWaitOnly(point));
    }

    [Fact]
    public void F027IceLongEIsNotCancelledAt23DuringActivation()
    {
        var activation = new TaskCompletionSource<bool>();
        var point = new PathExecutor.TeapotHurryOnState { IceStartup = activation.Task };
        _point.Action = "fight";
        var plan = point.TravelDistance.PlanGround("连续赶路", _point, null, null, "安娜丝塔夏", 25, false);
        Assert.False(point.NeedsGroundExit(plan, "安娜丝塔夏", 23.6, true));
        Assert.False(point.NeedsGroundExit(plan, "安娜丝塔夏", 10, true));
        activation.SetResult(true);
        Assert.False(point.NeedsGroundExit(plan, "安娜丝塔夏", 23.6, false));
        Assert.False(point.NeedsGroundExit(plan, "安娜丝塔夏", 10, false));
    }

    [Fact]
    public void ShortFightRejectsWastefulStartupWithoutForcingActiveSkillExit()
    {
        _point.Action = "fight";
        var distance = new TeapotTravelDistance();
        var fight = distance.PlanGround("连续赶路", _point, null, null, "玛薇卡", 45, false);
        Assert.False(fight.StartConflictsWithExit(10));
        distance.Publish(10, 1000, true);
        Assert.False(distance.TryStart(1000, fight, "玛薇卡", out _));
        Assert.False(fight.StartConflictsWithExit(10.1));
        Assert.Equal(45, fight.StartDistance);
        var ice = distance.PlanGround("连续赶路", _point, null, null, "安娜丝塔夏", 25, false);
        Assert.False(ice.StartConflictsWithExit(26.6));
        Assert.False(ice.StartConflictsWithExit(24));
        Assert.False(ice.StartConflictsWithExit(10));
        distance.Publish(26.6, 1100, true);
        Assert.False(distance.TryStart(1100, ice, "安娜丝塔夏", out _));
        _point.Action = null;
        var next = new Waypoint { MoveMode = "dash" };
        Assert.False(distance.PlanGround("连续赶路", _point, next, 20, "玛薇卡", 45, false).StartConflictsWithExit(46));
    }

    [Theory]
    [InlineData("path", "jump", "", false)]
    [InlineData("path", "fly", "stop_flying", false)]
    [InlineData("path", "dash", "fight", true)]
    [InlineData("target", "dash", "", true)]
    [InlineData("path", "dash", "combat_script", true)]
    public async Task SoloTravelFailureReleasesMovementAndDistinguishesMissedActions(string type, string move, string action, bool missed)
    {
        var point = RoutePoint(type, move, action);
        var next = RoutePoint("path", "dash", "");
        var executor = SoloExecutor(point);
        Assert.True(executor.SoloTravelPoint);
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        using var pickup = new PickupWaypointApproachWindow();
        var result = await executor.FinishFailedTravelPointAsync(pickup, [point, next]);
        Assert.Equal(missed, result.missed);
        Assert.Null(result.resume);
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, KeyType.KeyUp), Times.Once);
        channel.Verify(c => c.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp), Times.Once);
        point.SyncPointId = "sync";
        Assert.False(executor.SoloTravelPoint);
        point.SyncPointId = null;
        executor.PartyConfig.UseNewHurrySystem = true;
        Assert.False(executor.SoloTravelPoint);
    }

    private static WaypointForTrack RoutePoint(string type, string move, string action)
    {
        var point = (WaypointForTrack)RuntimeHelpers.GetUninitializedObject(typeof(WaypointForTrack));
        point.Type = type;
        point.MoveMode = move;
        point.Action = action;
        point.MapName = "A";
        point.MapMatchMethod = "B";
        return point;
    }

    private static PathExecutor SoloExecutor(WaypointForTrack point) => new(CancellationToken.None)
    {
        PartyConfig = new() { TeapotHurryOnAvatar = "玛薇卡", TravelMode = "连续赶路" },
        _combatScenes = (CombatScenes)RuntimeHelpers.GetUninitializedObject(typeof(CombatScenes)),
        CurWaypoint = (0, point)
    };

    [Fact]
    public async Task UnknownFootingTimeoutReturnsToOrdinaryMovementWithoutConfirmingGround()
    {
        var executor = SoloExecutor(RoutePoint("path", "dash", ""));
        var point = new PathExecutor.TeapotHurryOnState { TravelStopRequested = true };
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        using var frame = new ImageRegion(new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black), 0, 0);
        var tick = Environment.TickCount64;
        point.TravelStop.Observe(TeapotFooting.Unknown, tick - 12000, tick - 12000, false);
        point.TravelDistance.Publish(20, tick, true);
        Assert.False(await executor.AdvanceTeapotStopAsync(point.TravelStop, null, frame, tick,
            CancellationToken.None, false, point, TeapotFooting.Unknown));
        Assert.True(point.OrdinaryFallback);
        Assert.True(point.CanResumeForward);
        Assert.False(point.TravelStopReady);
        Assert.False(point.SprintMouseLogo);
        Assert.False(point.TravelDistance.TryRead(tick, -1, out _, out _));
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, KeyType.KeyDown), Times.Never);
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, It.IsAny<KeyType>()), Times.Never);
    }

    [Fact]
    public async Task ManualStopPreemptsFailedPointContinuation()
    {
        var executor = new PathExecutor(new CancellationToken(true));
        using var pickup = new PickupWaypointApproachWindow();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.FinishFailedTravelPointAsync(pickup, []));
    }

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
    public void PossessionUsesTheOriginalHealthPixelOrAConnectedBarOnTheCurrentFrame()
    {
        using var frame = new ImageRegion(new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black), 0, 0);
        frame.SrcMat.Set(1010, 814, new Vec3b(48, 205, 253));
        Assert.True(PathExecutor.IsPossessed(frame));
        frame.SrcMat.Set(1010, 814, new Vec3b(40, 190, 65));
        for (int x = 832; x < 836; x++) frame.SrcMat.Set(1010, x, new Vec3b(50, 204, 254));
        Assert.False(PathExecutor.IsPossessed(frame));
        frame.SrcMat.Set(1010, 836, new Vec3b(52, 203, 255));
        Assert.True(PathExecutor.IsPossessed(frame));
        frame.SrcMat.Set(1010, 834, new Vec3b(40, 190, 65));
        Assert.False(PathExecutor.IsPossessed(frame));
    }

    [Fact]
    public async Task PossessionPreemptsAirborneRecoveryAndNormalLandingResumesAfterExit()
    {
        var executor = new PathExecutor(CancellationToken.None);
        using var frame = new ImageRegion(new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black), 0, 0);
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var state = new TeapotTravelStopState();
        for (int x = 832; x < 841; x++) frame.SrcMat.Set(1010, x, new Vec3b(50, 204, 254));
        Assert.True(await executor.AdvanceTeapotStopAsync(state, null, frame, Environment.TickCount64,
            CancellationToken.None, true, observed: TeapotFooting.Airborne));
        channel.Verify(c => c.SimulateAction(It.IsAny<GIActions>(), It.IsAny<KeyType>()), Times.Never);

        frame.SrcMat.SetTo(Scalar.Black);
        Assert.False(await executor.AdvanceTeapotStopAsync(state, null, frame, Environment.TickCount64,
            CancellationToken.None, true, observed: TeapotFooting.Airborne));
        channel.Verify(c => c.SimulateAction(GIActions.NormalAttack, KeyType.KeyPress), Times.Once);
    }

    [Fact]
    public async Task PossessionCancelsPendingTravelAndReleasesRouteMovementBeforeTheNextFrame()
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        point.BeginApproachStop(TeapotApproachAction.Brake, 4);
        bool sent = false;
        Assert.True(point.TryStartRelayStartupAction(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            sent = true;
        }, CancellationToken.None));
        await point.SuspendForPossessionAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(sent);
        Assert.False(point.HurryInputBusy);
        Assert.False(point.TravelStopRequested);
        Assert.True(point.CanResumeForward);
        Assert.True(point.SprintMouseLogo);
        Assert.True(point.TryStartRelayStartupAction(_ => Task.CompletedTask, CancellationToken.None));
        await point.StopRelayActionAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RouteDescentDoesNotSendSpaceForEmptyParametersOrCancelledAction()
    {
        var channel = new Mock<IInputChannel>();
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        var point = (WaypointForTrack)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WaypointForTrack));
        point.ActionParams = "";
        Assert.False(await BetterGenshinImpact.GameTask.AutoPathing.Handler.StopFlyingHandler.PrepareDescentAsync(CancellationToken.None, point));
        point.ActionParams = "1800";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BetterGenshinImpact.GameTask.AutoPathing.Handler.StopFlyingHandler.PrepareDescentAsync(new CancellationToken(true), point));
        Assert.Equal("1800", point.ActionParams);
        channel.Verify(c => c.SimulateAction(It.IsAny<GIActions>(), It.IsAny<KeyType>()), Times.Never);
    }

    [Fact]
    public void A010PlungeIgnoresEarlyGroundAndLimitsRecoveryToOneAttack()
    {
        var state = TeapotTravelStopState.AfterMavuikaPlunge(1000);
        TeapotTravelStopStep Frame(int elapsed, TeapotFooting footing) =>
            state.Observe(footing, 1000 + elapsed, 1000 + elapsed, false, "玛薇卡");
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(14, TeapotFooting.Ground));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(514, TeapotFooting.Airborne));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(900, TeapotFooting.Airborne));
        Assert.Equal(TeapotTravelStopStep.Land, Frame(1200, TeapotFooting.Airborne));
        for (int ms = 1300; ms <= 3100; ms += 100)
            Assert.Equal(TeapotTravelStopStep.Wait, Frame(ms, TeapotFooting.Airborne));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(3200, TeapotFooting.Ground));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(3400, TeapotFooting.Ground));
        Assert.Equal(TeapotTravelStopStep.Ready, Frame(3600, TeapotFooting.Ground));
    }

    [Fact]
    public void RoutePlungeNormalLandingDoesNotRepeatAttackOrSwitchOnUnknownFrames()
    {
        var state = TeapotTravelStopState.AfterMavuikaPlunge(0);
        foreach (var tick in new[] { 100, 200, 300, 400, 500, 600 })
            Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Ground, tick, tick, false, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Ready, state.Observe(TeapotFooting.Ground, 700, 700, false, "玛薇卡"));
        state = TeapotTravelStopState.AfterMavuikaPlunge(0);
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Airborne, 600, 600, false, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Airborne, 600, 1400, false, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Airborne, 1600, 1600, false, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Airborne, 2000, 2000, false, "安娜丝塔夏"));
        Assert.Equal(TeapotTravelStopStep.Wait, state.Observe(TeapotFooting.Unknown, 2400, 2400, false, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Failed, state.Observe(TeapotFooting.Unknown, 12000, 12000, false, "玛薇卡"));
    }

    [Theory]
    [InlineData("玛薇卡")]
    [InlineData("伊涅芙")]
    public void B043LandingTimeoutCanResumeOnFreshGroundAndPosition(string role)
    {
        var initial = TeapotTravelStopState.AfterMavuikaPlunge(0);
        Assert.Equal(TeapotTravelStopStep.Failed, initial.Observe(TeapotFooting.Unknown, 12000, 12000, false));
        var recovery = new TeapotLandingRecovery(12000);
        TeapotTravelStopStep Frame(long tick, Point2f position) => recovery.Observe(role, TeapotFooting.Ground, position, tick, tick);
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(12000, new(100, 100)));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(12100, default));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(12200, new(100, 100)));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(12200, new(100, 100)));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(12400, new(150, 100)));
        Assert.Equal(TeapotTravelStopStep.Ready, Frame(12600, new(152, 100)));
    }

    [Fact]
    public void LandingRecoveryOnlyAttacksOnceOnSustainedAirborneEvidence()
    {
        var recovery = new TeapotLandingRecovery(12000);
        TeapotTravelStopStep Frame(long tick, string? role, TeapotFooting footing) =>
            recovery.Observe(role, footing, new(100, 100), tick, tick);
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(12100, "玛薇卡", TeapotFooting.Airborne));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(12400, null, TeapotFooting.Unknown));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(12500, "玛薇卡", TeapotFooting.Airborne));
        Assert.Equal(TeapotTravelStopStep.Land, Frame(13000, "玛薇卡", TeapotFooting.Airborne));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(13500, "玛薇卡", TeapotFooting.Airborne));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(14000, "玛薇卡", TeapotFooting.Airborne));
        Assert.Equal(TeapotTravelStopStep.Wait, Frame(14100, "玛薇卡", TeapotFooting.Ground));
        Assert.Equal(TeapotTravelStopStep.Ready, Frame(14300, "玛薇卡", TeapotFooting.Ground));
    }

    [Fact]
    public void LandingRecoveryRejectsStaleFramesAndMissingPositionUntilBoundedFailure()
    {
        var recovery = new TeapotLandingRecovery(12000);
        Assert.Equal(TeapotTravelStopStep.Wait, recovery.Observe("玛薇卡", TeapotFooting.Ground, new(100, 100), 12100, 12800));
        Assert.Equal(TeapotTravelStopStep.Wait, recovery.Observe("玛薇卡", TeapotFooting.Ground, new(100, 100), 12900, 12900));
        Assert.Equal(TeapotTravelStopStep.Wait, recovery.Observe("伊涅芙", TeapotFooting.Ground, new(100, 100), 13100, 13100));
        Assert.Equal(TeapotTravelStopStep.Wait, recovery.Observe("伊涅芙", TeapotFooting.Ground, default, 13300, 13300));
        Assert.Equal(TeapotTravelStopStep.Wait, recovery.Observe(null, TeapotFooting.Unknown, default, 14900, 14900));
        Assert.Equal(TeapotTravelStopStep.Failed, recovery.Observe(null, TeapotFooting.Unknown, default, 14900, 15000));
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
    public async Task PostFightDismountWaitsForIndependentGroundFramesBeforeSwitch()
    {
        long now = 0;
        var actions = new List<string>();
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = PostFightMavuikaDismount.VerifyAsync(state =>
        {
            var icon = now switch
            {
                0 => TeapotMavuikaIcon.Riding,
                100 => TeapotMavuikaIcon.Unknown,
                _ => TeapotMavuikaIcon.Boardable
            };
            return (state.ClassifyMavuika(icon, false), now == 300 ? 200 : now);
        }, () => now, async () => { await resume.Task; now += 100; },
            () => actions.Add($"E:{now}"), CancellationToken.None);
        var switching = PostFightMavuikaDismount.SwitchAfterCheckAsync(check, () =>
        {
            actions.Add($"Switch:{now}");
            return true;
        }, CancellationToken.None);
        Assert.False(switching.IsCompleted);
        Assert.Equal(new[] { "E:0" }, actions);
        resume.SetResult(true);
        Assert.True(await switching);
        Assert.Equal(PostFightMavuikaDismount.Result.Dismounted, await check);
        Assert.Equal(new[] { "E:0", "Switch:400" }, actions);
    }

    [Fact]
    public async Task PostFightDismountDoesNotPressOnSkillStarOrCooldownTransition()
    {
        long now = 0;
        var star = TeapotMavuikaRideState.Classify(false, 3, skillStar: true);
        var result = await PostFightMavuikaDismount.VerifyAsync(state =>
            (state.ClassifyMavuika(now < 200 ? TeapotMavuikaIcon.Riding : star, now < 200), now),
            () => now, () => { now += 100; return Task.CompletedTask; },
            () => Assert.Fail("冷却过渡和技能星形图标都不能触发 E"), CancellationToken.None);
        Assert.Equal(PostFightMavuikaDismount.Result.Ground, result);
        Assert.Equal(400, now);
    }

    [Fact]
    public async Task PostFightDismountRequiresFreshRetryAndStopsAfterTwoPresses()
    {
        long now = 0;
        var presses = new List<long>();
        var result = await PostFightMavuikaDismount.VerifyAsync(state =>
            (state.ClassifyMavuika(TeapotMavuikaIcon.Riding, false), now < 1400 ? 0 : now),
            () => now, () => { now += 100; return Task.CompletedTask; },
            () => presses.Add(now), CancellationToken.None);
        Assert.Equal(PostFightMavuikaDismount.Result.Unconfirmed, result);
        Assert.Equal(new long[] { 0, 1400 }, presses);
        Assert.Equal(3000, now);
    }

    [Fact]
    public void NonKazuhaReturnConsumesOnlyCurrentFrameAndIgnoresOtherRoles()
    {
        long now = 0;
        var review = new PostFightMavuikaDismount.Review(() => now,
            () => Assert.Fail("未确认玛薇卡骑行不能按 E"), CancellationToken.None, duringReturn: true);
        Assert.Null(review.Observe(_ => (TeapotFooting.Unknown, now)));
        Assert.Equal(0, now);
        now = 100;
        Assert.Equal(PostFightMavuikaDismount.Result.OtherRole, review.Observe(_ => (TeapotFooting.OtherRole, now)));
    }

    [Fact]
    public void NonKazuhaReturnIgnoresLateArrowWithoutWaitingForAnotherFrame()
    {
        long now = 0;
        var review = new PostFightMavuikaDismount.Review(() => now,
            () => Assert.Fail("超时后不能按 E"), CancellationToken.None, duringReturn: true);
        Assert.Null(review.Observe(_ => (TeapotFooting.Unknown, now)));
        now = 500;
        Assert.Equal(PostFightMavuikaDismount.Result.Unconfirmed, review.Observe(_ => (TeapotFooting.ActiveSkill, now)));
    }

    [Theory]
    [InlineData(false, 1600)]
    [InlineData(true, 1100)]
    public void NonKazuhaReturnReviewsDuringMovementWithoutBlockingAfterE(bool confirmed, int expectedMs)
    {
        long now = 0;
        var presses = new List<long>();
        var review = new PostFightMavuikaDismount.Review(() => now, () => presses.Add(now),
            CancellationToken.None, duringReturn: true);
        Assert.Null(review.Observe(_ => (TeapotFooting.Unknown, now)));
        now = 400;
        Assert.Null(review.Observe(_ => (TeapotFooting.ActiveSkill, now)));
        Assert.Equal(new long[] { 400 }, presses);
        // 回点已能继续，后续复核只消费移动中实际到来的帧。
        for (now = 600; now < expectedMs; now += 100)
            Assert.Null(review.Observe(state => (state.ClassifyMavuika(TeapotMavuikaIcon.Unknown, confirmed), now)));
        var result = review.Observe(state => (state.ClassifyMavuika(TeapotMavuikaIcon.Unknown, confirmed), now));
        Assert.Equal(confirmed ? PostFightMavuikaDismount.Result.Dismounted : PostFightMavuikaDismount.Result.Unconfirmed, result);
        Assert.Equal(new long[] { 400 }, presses);
    }

    [Fact]
    public async Task PostFightDismountSwitchAwayDoesNotConfirmExitOrPressAgain()
    {
        long now = 0;
        int presses = 0;
        var result = await PostFightMavuikaDismount.VerifyAsync(state =>
            (now == 0 ? TeapotFooting.ActiveSkill : TeapotFooting.OtherRole, now),
            () => now, () => { now += 100; return Task.CompletedTask; },
            () => presses++, CancellationToken.None);
        Assert.Equal(PostFightMavuikaDismount.Result.OtherRole, result);
        Assert.Equal(1, presses);
    }

    [Fact]
    public async Task PostFightDismountCancellationDuringRecognitionPreventsInput()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => PostFightMavuikaDismount.VerifyAsync(state =>
        {
            stop.Cancel();
            return (TeapotFooting.ActiveSkill, 0);
        }, () => 0, () => Task.CompletedTask, () => Assert.Fail("取消后不能按 E"), stop.Token));
    }

    [Fact]
    public void ReboardIconDuringCooldownConfirmsExitWithoutSecondE()
    {
        var state = new TeapotTravelStopState();
        TeapotTravelStopStep Observe(TeapotFooting footing, long tick) => state.Observe(footing, tick, tick, true, "玛薇卡");
        Assert.Equal(TeapotTravelStopStep.Dismount, Observe(TeapotFooting.ActiveSkill, 1000));
        var boardable = state.ClassifyMavuika(TeapotMavuikaIcon.Boardable, true);
        Assert.Equal(TeapotFooting.Boardable, boardable);
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(boardable, 1200));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(boardable, 1200));
        Assert.Equal(TeapotTravelStopStep.Ready, Observe(boardable, 1400));
        var ride = new TeapotMavuikaRideState();
        ride.MarkDismount(1000);
        ride.Reset(keepDismount: true);
        Assert.True(ride.DismountSettling(1400));
        Assert.False(ride.DismountSettling(2200));
    }

    [Fact]
    public void MavuikaWithoutSwitchPermissionDoesNotRepeatDismountIndefinitely()
    {
        var state = new TeapotTravelStopState();
        TeapotTravelStopStep Observe(long tick) => state.Observe(TeapotFooting.ActiveSkill, tick, tick, false, "玛薇卡");
        Assert.Equal(TeapotTravelStopStep.Dismount, Observe(1000));
        Assert.Equal(TeapotTravelStopStep.Dismount, Observe(2200));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(3400));
        Assert.Equal(TeapotTravelStopStep.Failed, Observe(13000));
    }

    [Fact]
    public void MavuikaExitCooldownNeedsDismountAndStableIndependentFrames()
    {
        var state = new TeapotTravelStopState();
        TeapotTravelStopStep Observe(TeapotFooting footing, long tick) => state.Observe(footing, tick, tick, true, "玛薇卡");
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.ExitCooldown, 100));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.ExitCooldown, 400));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.ExitCooldown, 700));
        Assert.Equal(TeapotTravelStopStep.Dismount, Observe(TeapotFooting.ActiveSkill, 1000));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.ExitCooldown, 1100));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.ExitCooldown, 1300));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.Transition, 1400)); // 下车箭头仍在
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.ExitCooldown, 1500));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.ExitCooldown, 2000));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.ExitCooldown, 2000));
        Assert.Equal(TeapotTravelStopStep.Ready, Observe(TeapotFooting.ExitCooldown, 2100));
    }

    [Fact]
    public void VaresaConfirmsGroundDuringBrakeWithoutASecondWait()
    {
        var state = new TeapotTravelStopState();
        TeapotTravelStopStep Observe(TeapotFooting footing, long tick) => state.Observe(footing, tick, tick, true, "瓦雷莎");
        Assert.Equal(TeapotTravelStopStep.Brake, Observe(TeapotFooting.BrakeRequired, 1000));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.Braking, 1100));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.Braking, 1200));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.Braking, 1299));
        Assert.Equal(TeapotTravelStopStep.Ready, Observe(TeapotFooting.Braking, 1300));
        Assert.False(state.NeedsReposition);
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(16, true)]
    public async Task VaresaResumesOnlyAfterConfirmedBrakeAndOnlyOutsideArrivalRadius(int distance, bool forward)
    {
        var channel = new Mock<IInputChannel>();
        channel.SetupGet(c => c.Keyboard).Returns(new Mock<IKeyboardInput>().Object);
        using var scope = InputHub.BeginOperation(CancellationToken.None, channel.Object);
        await using var point = new PathExecutor.TeapotHurryOnState { TravelStopRequested = true, HurryOnLogo = false };
        var state = point.TravelStop;
        state.Observe(TeapotFooting.BrakeRequired, 1000, 1000, true, "瓦雷莎");
        state.Observe(TeapotFooting.Braking, 1100, 1100, true, "瓦雷莎");
        Assert.False(PathExecutor.ContinueAfterGroundReview(point, false, distance, true));
        Assert.Equal(TeapotTravelStopStep.Ready, state.Observe(TeapotFooting.Braking, 1300, 1300, true, "瓦雷莎"));
        point.TravelStopReady = true;
        Assert.False(PathExecutor.ContinueAfterGroundReview(point, false, distance, false));
        Assert.True(PathExecutor.ContinueAfterGroundReview(point, false, distance, true));
        channel.Verify(c => c.SimulateAction(GIActions.MoveForward, KeyType.KeyDown), forward ? Times.Once() : Times.Never());
        channel.Verify(c => c.SimulateAction(GIActions.ElementalSkill, It.IsAny<KeyType>()), Times.Never);
    }

    [Fact]
    public void VaresaInterruptedBrakeRequiresFreshGroundEvidence()
    {
        var state = new TeapotTravelStopState();
        TeapotTravelStopStep Observe(TeapotFooting footing, long tick) => state.Observe(footing, tick, tick, true, "瓦雷莎");
        Assert.Equal(TeapotTravelStopStep.Brake, Observe(TeapotFooting.BrakeRequired, 1000));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.Braking, 1100));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.Unknown, 1200));
        Assert.Equal(TeapotTravelStopStep.Wait, Observe(TeapotFooting.Braking, 1300));
        Assert.Equal(TeapotTravelStopStep.Ready, Observe(TeapotFooting.Braking, 1400));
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
        Assert.True(TeapotTravelStopDecisions.NeedsStop("连续赶路", path, next, 70, 20, true, false));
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
