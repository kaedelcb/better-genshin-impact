using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class TeapotHurryDistanceTests
{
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
    [InlineData("连续赶路", 30, false, true, true)]
    public void StartupDistanceDoesNotChangeExistingApproachRules(string mode, double distance,
        bool nextHasAction, bool continuousApproach, bool expected) =>
        Assert.Equal(expected, TeapotTravelDistance.LegacyApproach(mode, distance, nextHasAction, "玛薇卡", continuousApproach));

    [Theory]
    [InlineData(false, 3, 2)] // 下车图标命中时，即使旧摩托模板失识仍判在车上
    [InlineData(true, 1, 2)]
    [InlineData(false, 1, 1)]
    [InlineData(false, 2, 1)]
    [InlineData(false, 4, 0)]
    public void MavuikaBothRecognitionMethodsUseTheSameState(bool template, int icon, int expected) =>
        Assert.Equal((TeapotMavuikaIcon)expected, TeapotMavuikaRideState.Classify(template, icon));

    [Theory]
    [InlineData(2)] // 第一次 E 已经上车
    [InlineData(0)] // 动画期间识别不明，也不能继续盲按
    public async Task BoardSequenceStopsWhenRidingOrUnknown(int nextIcon)
    {
        int presses = 0;
        var waits = new List<int>();
        await TeapotMavuikaRideState.RunBoardSequenceAsync(
            () => presses == 0 ? TeapotMavuikaIcon.Boardable : (TeapotMavuikaIcon)nextIcon,
            _ => { presses++; return true; }, ms => { waits.Add(ms); return Task.CompletedTask; });
        Assert.Equal(1, presses);
        Assert.Equal(new[] { 200 }, waits);
    }

    [Fact]
    public async Task BoardSequenceKeepsOriginalTimingButChecksLatestDistanceForEachPress()
    {
        long tick = 1000;
        var distance = new TeapotTravelDistance();
        distance.Publish(52.3, tick, true);
        var presses = new List<int>();
        var waits = new List<int>();
        await TeapotMavuikaRideState.RunBoardSequenceAsync(() => TeapotMavuikaIcon.Boardable, press =>
        {
            if (!distance.TryRead(tick, 45, out _, out _)) return false;
            presses.Add(press);
            return true;
        }, ms =>
        {
            tick += ms;
            waits.Add(ms);
            distance.Publish(presses.Count == 1 ? 48 : 43.2, tick, true);
            return Task.CompletedTask;
        });
        Assert.Equal(new[] { 1, 2 }, presses);
        Assert.Equal(new[] { 200, 300 }, waits);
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
    public void MavuikaRideRequiresTwoCompatibleCooldownObservationsAndDiscardsOnRecovery()
    {
        var ride = new TeapotMavuikaRideState();
        var now = DateTime.UtcNow;
        ride.Observe(TeapotMavuikaIcon.Riding, 1000);
        ride.Observe(TeapotMavuikaIcon.Unknown, 1100);
        ride.Observe(TeapotMavuikaIcon.Unknown, 1300);
        ride.Observe(TeapotMavuikaIcon.Unknown, 1600);
        Assert.True(ride.CanProbeCooldown);
        Assert.False(ride.ConfirmCooldown(TeapotMavuikaIcon.Unknown, 9, now));
        Assert.False(ride.ConfirmCooldown(TeapotMavuikaIcon.Unknown, 9, now));
        Assert.True(ride.Observe(TeapotMavuikaIcon.Riding, 1700));
        ride.Observe(TeapotMavuikaIcon.Unknown, 1800);
        ride.Observe(TeapotMavuikaIcon.Unknown, 2000);
        ride.Observe(TeapotMavuikaIcon.Unknown, 2300);
        Assert.False(ride.ConfirmCooldown(TeapotMavuikaIcon.Unknown, 8, now.AddSeconds(1)));
        Assert.False(ride.ConfirmCooldown(TeapotMavuikaIcon.Unknown, 2, now.AddSeconds(1.2))); // 不相容的误读
        Assert.True(ride.ConfirmCooldown(TeapotMavuikaIcon.Unknown, 1.5, now.AddSeconds(1.7)));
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
    [InlineData(30, true)]
    [InlineData(100, false)]
    [InlineData(100, false)] // 即使数值仍大于阈值，失识也不补按
    public async Task JumpSequenceStopsAfterLatestDistanceBecomesIneligible(double nextDistance, bool matched)
    {
        long tick = 1000;
        var distance = new TeapotTravelDistance();
        var presses = new List<int>();
        distance.Publish(100, tick, true);
        await MwkFlyJumpDecisions.RunJumpSequenceAsync(press =>
        {
            if (!distance.TryRead(tick, 45, out _, out _)) return false;
            presses.Add(press);
            return true;
        }, ms =>
        {
            tick += ms;
            distance.Publish(nextDistance, tick, matched);
            return Task.CompletedTask;
        });
        Assert.Equal(new[] { 1 }, presses);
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
