using System.Reflection;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Handler;
using BetterGenshinImpact.Shared.CooperativeRerun;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

public class CooperativeExecutionTests
{
    [Fact]
    public async Task FightStopDoesNotCancelRouteOrNextFight()
    {
        using var route = new CancellationTokenSource();
        var skip = false;
        using (var fight = new CooperativeFightScope("s0:f0", () => skip, route.Token))
        {
            skip = true;
            fight.CheckStop();
            Assert.True(fight.IsInterrupted);
            Assert.True(fight.Token.IsCancellationRequested);
            Assert.False(route.IsCancellationRequested);
            await fight.StopMonitoringAsync();
        }
        using var next = new CooperativeFightScope("s0:f1", () => false, route.Token);
        Assert.False(next.IsInterrupted);
        Assert.False(next.Token.IsCancellationRequested);
        await next.StopMonitoringAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FightCancellationLeavesRouteAvailableForRevival(bool legacyCancellation)
    {
        using var route = new CancellationTokenSource();
        var stopFight = false;
        using var fight = new CooperativeFightScope("s0:f0", () => stopFight, route.Token);

        var interrupted = await AutoFightHandler.RunFightAsync(fight, route.Token, async token =>
        {
            stopFight = true;
            fight.CheckStop();
            try
            {
                await Task.Delay(Timeout.Infinite, token).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException) when (legacyCancellation)
            {
                throw new NormalEndException("取消自动任务");
            }
        });

        Assert.True(interrupted);
        Assert.False(route.IsCancellationRequested);
    }

    [Fact]
    public async Task RouteStopStillPropagatesWhenFightWasInterrupted()
    {
        using var route = new CancellationTokenSource();
        var stopFight = false;
        using var fight = new CooperativeFightScope("s0:f0", () => stopFight, route.Token);

        await Assert.ThrowsAsync<NormalEndException>(() => AutoFightHandler.RunFightAsync(fight, route.Token, _ =>
        {
            stopFight = true;
            fight.CheckStop();
            route.Cancel();
            return Task.FromException(new NormalEndException("取消自动任务"));
        }));
    }

    [Fact]
    public async Task RevivalHandoffWaitsForAnInFlightObservation()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var release = new ManualResetEventSlim();
        var detector = new AnomalyDetector();
        var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var markRegistered = false;
        var observation = Task.Run(() => detector.SettleRevivalAsync(false, () =>
        {
            observing.SetResult();
            release.Wait(bound.Token);
            markRegistered = true;
        }, bound.Token), bound.Token);

        try
        {
            await observing.Task.WaitAsync(bound.Token);
            var handoff = detector.SettleRevivalAsync(false, () => Assert.True(markRegistered), bound.Token);
            Assert.False(handoff.IsCompleted);
            release.Set();
            await handoff;
        }
        finally
        {
            release.Set();
            await observation;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FightRevivalHandoffOnlyRecoversAfterConfirmedObservation(bool revivalConfirmed)
    {
        await using var client = new CoordinatorClient();
        await using var coordinator = new MultiplayerCoordinator(client, new SyncPointResolver(), new AutoHoeingConfig());
        var executor = new PathExecutor(CancellationToken.None) { MultiplayerCoordinator = coordinator };
        var point = new PathExecutor.FightRevivalPoint(0, 2, "s0:f0");
        var pointField = typeof(PathExecutor).GetField("_fightRevivalPoint", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var signalField = typeof(PathExecutor).GetField("_multiplayerRevivalDetected", BindingFlags.NonPublic | BindingFlags.Instance)!;
        pointField.SetValue(executor, point);
        var checkedFrame = false;
        executor.SettleFightRevivalAsync = (checkFrame, completeHandoff, _) =>
        {
            checkedFrame = checkFrame;
            Assert.Same(point, executor.CurrentFightRevivalPoint);
            // 模拟检测器已在原战斗点完成上报、置位；不调用截图或键鼠。
            if (revivalConfirmed) signalField.SetValue(executor, 1);
            completeHandoff!();
            return Task.CompletedTask;
        };

        if (revivalConfirmed)
        {
            // 已在神像时不重复传送，但仍按原战斗点进入复苏重试。
            var exception = await Assert.ThrowsAnyAsync<RetryException>(
                () => executor.FinishFightRevivalHandoffAsync(checkFrame: false, alreadyAtStatue: true));
            Assert.Equal("FightRevivalRetryException", exception.GetType().Name);
            Assert.False(checkedFrame);
        }
        else
        {
            // 正常收尾仍查最后一帧，但不执行神像传送，也不重试。
            await executor.FinishFightRevivalHandoffAsync(checkFrame: true);
            Assert.True(checkedFrame);
        }

        Assert.Null(executor.CurrentFightRevivalPoint);
        Assert.Equal(0, signalField.GetValue(executor));
    }

    [Theory]
    [InlineData(true, false, false, false, RerunRouteOutcome.Completed)]
    [InlineData(true, true, false, false, RerunRouteOutcome.Incomplete)]
    [InlineData(false, false, false, false, RerunRouteOutcome.Incomplete)]
    [InlineData(true, false, true, false, RerunRouteOutcome.Failed)]
    [InlineData(true, false, false, true, RerunRouteOutcome.Cancelled)]
    // 取消/失败优先级高于"完整"。
    [InlineData(true, false, true, true, RerunRouteOutcome.Cancelled)]
    [InlineData(false, false, true, false, RerunRouteOutcome.Failed)]
    public void OutcomeNeverHidesIncompleteOrCancellation(bool completed, bool incomplete,
        bool failed, bool cancelled, RerunRouteOutcome expected)
        => Assert.Equal(expected, CooperativeExecutionDecisions.Outcome(completed, incomplete, failed, cancelled));

    /// <summary>
    /// 该纯函数是 RouteExecutionEngine 计算协作终态的**唯一生产入口**（引擎已改为调用它），
    /// 因此这些用例覆盖真实结果分类，而不是无人调用的影子实现。
    /// 被请求跳整线时，即使跑完末节点也不得算"完整"。
    /// </summary>
    [Theory]
    [InlineData(true, false, false, false, true, RerunRouteOutcome.Incomplete)]
    [InlineData(true, false, false, false, false, RerunRouteOutcome.Completed)]
    public void SkipRouteRequestedDowngradesCompleted(bool completed, bool incomplete, bool failed,
        bool cancelled, bool skipRouteRequested, RerunRouteOutcome expected)
        => Assert.Equal(expected, CooperativeExecutionDecisions.Outcome(
            completed, incomplete, failed, cancelled, skipRouteRequested));

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, true, false)]
    public void ReplayDoesNotSupplyNegativeExperienceEvidence(bool replay, bool interrupted, bool hasExp, bool expected)
        => Assert.Equal(expected, CooperativeExecutionDecisions.ShouldReportExperience(replay, interrupted, hasExp));
}
