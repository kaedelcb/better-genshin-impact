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
    [InlineData(false, 1, 3)] // 战技开启图标与上车图标必须区分
    [InlineData(false, 2, 1)]
    [InlineData(false, 4, 0)]
    public void MavuikaBothRecognitionMethodsUseTheSameState(bool template, int icon, int expected) =>
        Assert.Equal((TeapotMavuikaIcon)expected, TeapotMavuikaRideState.Classify(template, icon));

    [Fact]
    public async Task BoardSequenceWaitsForCooldownBetweenSkillAndBoardAndNeverPressesAgainAfterBoard()
    {
        long tick = 0;
        var presses = new List<(TeapotMavuikaIcon Icon, long Tick)>();
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(() => Task.FromResult(
                presses.Count == 0 ? TeapotMavuikaIcon.SkillReady :
                presses.Count == 1 ? tick < 800 ? TeapotMavuikaIcon.Cooldown : TeapotMavuikaIcon.Boardable :
                tick < 1500 ? TeapotMavuikaIcon.Cooldown : tick < 1800 ? TeapotMavuikaIcon.Boardable : TeapotMavuikaIcon.Riding),
            (_, icon) => { presses.Add((icon, tick)); return MavuikaBoardInput.Sent; },
            ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
        Assert.True(result.BoardPressSent);
        Assert.Equal(new[] { TeapotMavuikaIcon.SkillReady, TeapotMavuikaIcon.Boardable }, presses.Select(p => p.Icon));
        Assert.True(presses[1].Tick >= 800);
        Assert.Equal(2, result.Presses);
    }

    [Theory]
    [InlineData(0)] // 失识
    [InlineData(1)] // 动画期间仍显示上车图标
    [InlineData(3)] // 错识成战技可用
    [InlineData(4)] // CD 白色连通块
    public async Task BoardSequenceDoesNotRepeatBoardingEUntilConfirmedOrTimeout(int afterBoard)
    {
        long tick = 0;
        int presses = 0;
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(
            () => Task.FromResult(presses == 0 ? TeapotMavuikaIcon.Boardable : (TeapotMavuikaIcon)afterBoard),
            (_, _) => { presses++; return MavuikaBoardInput.Sent; },
            ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(1, presses);
        Assert.Equal(MavuikaBoardOutcome.Unconfirmed, result.Outcome);
        Assert.True(result.BoardPressSent);
    }

    [Fact]
    public async Task BoardSequenceWaitsForFreshDistanceAndCompletesBoardingBelowOriginalStartupThreshold()
    {
        long tick = 1000;
        var distance = new TeapotTravelDistance();
        distance.Publish(52.3, tick, true);
        var presses = new List<int>();
        int staleWaits = 0;
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(() => Task.FromResult(presses.Count switch
        {
            0 => TeapotMavuikaIcon.SkillReady,
            1 => tick < 1300 ? TeapotMavuikaIcon.Cooldown : TeapotMavuikaIcon.Boardable,
            _ => TeapotMavuikaIcon.Riding
        }), (press, icon) =>
        {
            if (!distance.TryRead(tick, -1, out var sample, out _)) { staleWaits++; return MavuikaBoardInput.Wait; }
            if (sample!.Distance <= (press == 1 ? 45 : 10)) return MavuikaBoardInput.Stop;
            presses.Add(press);
            return MavuikaBoardInput.Sent;
        }, ms =>
        {
            tick += ms;
            if (tick >= 1550) distance.Publish(43.2, tick, true);
            return Task.CompletedTask;
        }, () => tick);
        Assert.True(staleWaits > 0);
        Assert.Equal(new[] { 1, 2 }, presses);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
    }

    [Fact]
    public async Task BoardSequenceStopsAtRealApproachBoundaryAndNeverBlindlyPressesUnknownIcon()
    {
        long tick = 0;
        int presses = 0;
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(
            () => Task.FromResult(presses == 0 ? TeapotMavuikaIcon.SkillReady : TeapotMavuikaIcon.Boardable),
            (_, _) =>
            {
                if (presses > 0) return MavuikaBoardInput.Stop;
                presses++;
                return MavuikaBoardInput.Sent;
            },
            ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(1, presses);
        Assert.Equal(MavuikaBoardOutcome.DistanceInsufficient, result.Outcome);
        Assert.False(result.BoardPressSent);
        var unknown = await TeapotMavuikaRideState.RunBoardSequenceAsync(() => Task.FromResult(TeapotMavuikaIcon.Unknown),
            (_, _) => throw new InvalidOperationException("失识不得按E"), ms => { tick += ms; return Task.CompletedTask; }, () => tick);
        Assert.Equal(0, unknown.Presses);
        Assert.Equal(MavuikaBoardOutcome.Unconfirmed, unknown.Outcome);
    }

    [Fact]
    public async Task AlreadyRidingStopsBoardSequenceBeforeAnyE()
    {
        var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(() => Task.FromResult(TeapotMavuikaIcon.Riding),
            (_, _) => throw new InvalidOperationException("已经在车上"), _ => Task.CompletedTask, () => 0);
        Assert.Equal(MavuikaBoardOutcome.Confirmed, result.Outcome);
        Assert.Equal(0, result.Presses);
    }

    [Fact]
    public async Task StopDuringTransitionPreventsBoardingE()
    {
        long tick = 0;
        int presses = 0;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await TeapotMavuikaRideState.RunBoardSequenceAsync(() => Task.FromResult(
                presses == 0 ? TeapotMavuikaIcon.SkillReady : TeapotMavuikaIcon.Cooldown),
                (_, _) => { presses++; return MavuikaBoardInput.Sent; }, ms =>
                {
                    tick += ms;
                    if (presses > 0) stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }, () => tick));
        Assert.Equal(1, presses);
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
