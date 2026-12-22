using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.GameLoading;
using BetterGenshinImpact.GameTask.I18n;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service;
using Moq;
using OpenCvSharp;
using Xunit;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

public class GameTaskStartupGateTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
        public Task Delay(TimeSpan duration, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Advance(duration);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdOrAlreadyBound_WaitsThroughLoginLoadingAndRewardsBeforeBody(bool runtimeRunning)
    {
        var clock = new Clock();
        var frames = new Queue<string>(["login", "loading", "welkin", "primogem", "main"]);
        var events = new List<string>();
        var starts = 0;
        var expectedStarts = runtimeRunning ? 0 : 1;
        await GameTaskStartupGate.PrepareAsync(true,
            _ =>
            {
                if (!runtimeRunning) { starts++; runtimeRunning = true; }
                return Task.FromResult(true);
            }, _ =>
            {
                var frame = frames.Dequeue();
                events.Add(frame);
                return frame == "main";
            }, CancellationToken.None, delay: (duration, token) =>
            {
                events.Add("wait");
                return clock.Delay(duration, token);
            }, timeProvider: clock);
        events.Add("body");
        Assert.True(runtimeRunning);
        Assert.Equal(expectedStarts, starts);
        Assert.Equal(["login", "wait", "loading", "wait", "welkin", "wait", "primogem", "wait", "main", "body"], events);
    }

    [Fact]
    public async Task CancelledColdStartThenRestart_RechecksScreenAlthoughRuntimeRemainsBound()
    {
        using var first = new CancellationTokenSource();
        var running = false;
        var starts = 0;
        var reads = 0;
        Task<bool> EnsureRuntime(CancellationToken _)
        {
            if (!running) { running = true; starts++; }
            return Task.FromResult(true);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartupGate.PrepareAsync(true,
            EnsureRuntime, _ => { reads++; return false; }, first.Token,
            delay: (_, token) => { first.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; }));
        Assert.True(running);
        Assert.Equal(1, reads);

        var clock = new Clock();
        var restartReads = 0;
        await GameTaskStartupGate.PrepareAsync(true, EnsureRuntime,
            _ => ++restartReads == 3, CancellationToken.None, delay: clock.Delay, timeProvider: clock);
        Assert.Equal(1, starts);
        Assert.Equal(3, restartReads);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AlreadyBoundWindow_RecoversBeforeReadingScreen(bool minimized, bool foreground)
    {
        var clock = new Clock();
        var window = new Mock<IGameWindow>();
        window.SetupGet(w => w.RequiresForeground).Returns(true);
        window.SetupGet(w => w.IsMinimized).Returns(() => minimized);
        window.SetupGet(w => w.IsForeground).Returns(() => foreground);
        var events = new List<string>();
        window.Setup(w => w.Activate()).Callback(() =>
        {
            events.Add("activate");
            minimized = false;
            foreground = true;
        });

        await GameTaskStartupGate.PrepareAsync(true, _ => Task.FromResult(true), token =>
        {
            if (!ScriptService.PrepareStartupWindow(window.Object, false, true, token.ThrowIfCancellationRequested))
                return false;
            events.Add("capture");
            return true;
        }, CancellationToken.None, delay: (duration, token) =>
        {
            events.Add("wait");
            return clock.Delay(duration, token);
        }, timeProvider: clock);

        Assert.Equal(["activate", "wait", "capture"], events);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    public void ReadyOrBackgroundCapableWindow_DoesNotRequestActivation(bool requiresForeground, bool foreground, bool requireForeground)
    {
        var window = new Mock<IGameWindow>();
        window.SetupGet(w => w.RequiresForeground).Returns(requiresForeground);
        window.SetupGet(w => w.IsForeground).Returns(foreground);
        Assert.True(ScriptService.PrepareStartupWindow(window.Object, false, requireForeground, () => { }));
        window.Verify(w => w.Activate(), Times.Never);
    }

    [Fact]
    public void PausedOrStoppedStartup_DoesNotRestoreWindow()
    {
        var window = new Mock<IGameWindow>();
        window.SetupGet(w => w.IsMinimized).Returns(true);
        Assert.False(ScriptService.PrepareStartupWindow(window.Object, true, true, () => { }));
        var checks = 0;
        Assert.Throws<OperationCanceledException>(() => ScriptService.PrepareStartupWindow(window.Object, false, true, () =>
        {
            if (++checks == 2) throw new OperationCanceledException();
        }));
        window.Verify(w => w.Activate(), Times.Never);
    }

    [Fact]
    public async Task WindowRecoveryInProgress_DefersConfiguredRecoveryAndRestart()
    {
        var clock = new Clock();
        var probes = 0;
        var windowReady = false;
        var actions = new List<string>();
        await GameTaskStartupGate.PrepareWithResourceUpdateAsync(true, _ => Task.FromResult(true),
            (_, _, inspect) =>
            {
                if (++probes < 4) return;
                windowReady = true;
                inspect(new(GameResourceUpdateState.NotUpdating), _ => true);
            }, CancellationToken.None, delay: clock.Delay, timeProvider: clock,
            softRecover: (_, _) => { actions.Add("recover"); return Task.CompletedTask; }, softRecoverAfter: TimeSpan.FromSeconds(1),
            restartGame: (_, _) => { actions.Add("restart"); return Task.FromResult(true); }, restartAfter: TimeSpan.FromSeconds(2),
            canRecover: () => windowReady);
        Assert.Equal(["recover", "restart"], actions);
        Assert.Equal(6, probes);
    }

    [Fact]
    public async Task WindowLostImmediatelyBeforeRestart_RequiresNewReadyProbe()
    {
        var clock = new Clock();
        var probes = 0;
        var ready = true;
        var restarted = 0;
        var requests = 0;
        await GameTaskStartupGate.PrepareWithResourceUpdateAsync(true, _ => Task.FromResult(true),
            (_, _, inspect) =>
            {
                probes++;
                // 第一次重启请求的实际执行前，窗口再次最小化。
                ready = probes != 3;
                if (ready) inspect(new(GameResourceUpdateState.NotUpdating), _ => restarted > 0);
            }, CancellationToken.None, delay: clock.Delay, timeProvider: clock,
            restartGame: (_, verify) =>
            {
                requests++;
                verify();
                restarted++;
                return Task.FromResult(true);
            }, restartAfter: TimeSpan.FromSeconds(1), canRecover: () => ready);
        Assert.Equal(2, requests);
        Assert.Equal(1, restarted);
        Assert.Equal(6, probes);
    }

    [Fact]
    public async Task AlreadyReady_DoesNotAddFixedDelay()
    {
        await GameTaskStartupGate.PrepareAsync(true, _ => Task.FromResult(true), _ => true,
            CancellationToken.None, delay: (_, _) => throw new Exception("Already ready must not wait"));
    }

    [Fact]
    public async Task SpecialTask_PreparesRuntimeButDoesNotInspectOrClickScreen()
    {
        var starts = 0;
        await GameTaskStartupGate.PrepareAsync(false, _ => { starts++; return Task.FromResult(true); },
            _ => throw new Exception("Special task must bypass the screen gate"), CancellationToken.None,
            delay: (_, _) => throw new Exception("Special task must not wait"));
        Assert.Equal(1, starts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeStartFailed_NeverInspectsScreenOrRunsBody(bool waitForMainUi)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GameTaskStartupGate.PrepareAsync(
            waitForMainUi, _ => Task.FromResult(false), _ => throw new Exception("Must not inspect"), CancellationToken.None));
        Assert.Contains("运行环境未就绪", error.Message);
    }

    [Fact]
    public async Task CancelledBeforeStarting_DoesNotLaunchGame()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => throw new Exception("Must not start runtime"), _ => throw new Exception("Must not inspect"), stop.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedDuringRuntimeBinding_DoesNotContinueEvenForSpecialTask(bool waitForMainUi)
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartupGate.PrepareAsync(waitForMainUi,
            _ => { stop.Cancel(); return Task.FromResult(true); },
            _ => throw new Exception("Must not inspect after stop"), stop.Token));
    }

    [Fact]
    public async Task StoppedDuringRecognition_DoesNotAcceptReadyFrame()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => { stop.Cancel(); return true; }, stop.Token));
    }

    [Fact]
    public async Task StopInterruptsAnInFlightDelay_WithoutWaitingForAnotherFrame()
    {
        using var stop = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var preparation = GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => { reads++; return false; }, stop.Token,
            delay: (_, token) =>
            {
                waiting.SetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ReplacementToken_DoesNotReviveCancelledWaitOrSendAnotherClick()
    {
        using var original = new CancellationTokenSource();
        using var replacement = new CancellationTokenSource();
        var globalToken = original.Token;
        var clicks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), token => { token.ThrowIfCancellationRequested(); clicks++; return false; }, globalToken,
            delay: (_, token) =>
            {
                original.Cancel();
                globalToken = replacement.Token;
                return Task.CompletedTask; // 即使等待实现忽略取消，下一帧仍必须检查原令牌。
            }));
        Assert.False(globalToken.IsCancellationRequested);
        Assert.Equal(1, clicks);
    }

    [Fact]
    public async Task OwnerLostDuringRecognition_DoesNotAcceptReadyFrame()
    {
        var owned = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => { owned = false; return true; }, CancellationToken.None,
            verifyOwnership: () => { if (!owned) throw new OperationCanceledException(); }));
    }

    [Fact]
    public async Task LoadingNeverCompletes_TimesOutWithoutRunningBody()
    {
        var clock = new Clock();
        var reads = 0;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => { reads++; return false; }, CancellationToken.None,
            delay: clock.Delay, timeProvider: clock, timeout: TimeSpan.FromSeconds(3)));
        Assert.Equal(3, reads);
        Assert.Contains("未开始执行任务", error.Message);
    }

    [Fact]
    public async Task NotReadyAtRestartThreshold_RestartsOnceThenWaitsFullTimeoutAgain()
    {
        var clock = new Clock();
        var restarts = 0;
        var reads = 0;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => { reads++; return false; }, CancellationToken.None,
            delay: clock.Delay, timeProvider: clock, timeout: TimeSpan.FromSeconds(10),
            restartGame: _ => { restarts++; return Task.FromResult(true); }, restartAfter: TimeSpan.FromSeconds(4)));
        Assert.Equal(1, restarts);
        // 4 秒触发重启并重新计时，之后再等满 10 秒才超时。
        Assert.Equal(14, reads);
        Assert.Contains("未开始执行任务", error.Message);
    }

    [Fact]
    public async Task SoftRecover_RunsOnceBeforeRestart_AndFailureDoesNotBlockRestart()
    {
        var clock = new Clock();
        var order = new List<string>();
        await Assert.ThrowsAsync<TimeoutException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => false, CancellationToken.None,
            delay: clock.Delay, timeProvider: clock, timeout: TimeSpan.FromSeconds(10),
            softRecover: _ => { order.Add("soft"); throw new InvalidOperationException("esc failed"); },
            softRecoverAfter: TimeSpan.FromSeconds(2),
            restartGame: _ => { order.Add("restart"); return Task.FromResult(true); },
            restartAfter: TimeSpan.FromSeconds(4)));
        Assert.Equal(["soft", "restart"], order);
    }

    [Fact]
    public async Task SoftRecover_ReadyBeforeThreshold_NeverRuns()
    {
        var clock = new Clock();
        var runs = 0;
        var reads = 0;
        await GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => ++reads >= 2, CancellationToken.None,
            delay: clock.Delay, timeProvider: clock,
            softRecover: _ => { runs++; return Task.CompletedTask; }, softRecoverAfter: TimeSpan.FromSeconds(5));
        Assert.Equal(0, runs);
    }

    [Fact]
    public async Task RestartDeclined_KeepsOriginalTimeoutWindow()
    {
        var clock = new Clock();
        var reads = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => { reads++; return false; }, CancellationToken.None,
            delay: clock.Delay, timeProvider: clock, timeout: TimeSpan.FromSeconds(10),
            restartGame: _ => Task.FromResult(false), restartAfter: TimeSpan.FromSeconds(4)));
        Assert.Equal(10, reads);
    }

    [Fact]
    public async Task ReadyBeforeThreshold_NeverRestarts()
    {
        var clock = new Clock();
        var restarts = 0;
        var reads = 0;
        await GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => ++reads >= 3, CancellationToken.None,
            delay: clock.Delay, timeProvider: clock,
            restartGame: _ => { restarts++; return Task.FromResult(true); }, restartAfter: TimeSpan.FromSeconds(4));
        Assert.Equal(0, restarts);
    }

    [Fact]
    public async Task RecognitionFailure_PropagatesInsteadOfTreatingUnknownScreenAsReady()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ => Task.FromResult(true), _ => throw new InvalidOperationException("capture lost"), CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopAndRuntimeOrCaptureFailureArriveTogether_CancellationWins(bool duringBinding)
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTaskStartupGate.PrepareAsync(true,
            _ =>
            {
                if (duringBinding)
                {
                    stop.Cancel();
                    throw new InvalidOperationException("window closed during binding");
                }
                return Task.FromResult(true);
            }, _ =>
            {
                stop.Cancel();
                throw new InvalidOperationException("capture disposed by stop");
            }, stop.Token));
    }

    [Fact]
    public void DownloadText_ParsesScreenshotProgressAndTransferSize()
    {
        var observation = GameResourceUpdateDetector.ParseText("下载 资源中\n４．３５％\n31.91 MB / 733.58 MB\n中止下载",
            "下载资源中", "中止下载");

        Assert.Equal(GameResourceUpdateState.Updating, observation.State);
        Assert.Equal<decimal?>(4.35m, observation.ProgressPercent);
        Assert.Equal<decimal?>(31.91m * 1024 * 1024, observation.DownloadedBytes);
        Assert.Equal<decimal?>(733.58m * 1024 * 1024, observation.TotalBytes);
    }

    [Theory]
    [InlineData("元素充能效率 104.35%", false)]
    [InlineData("4.35%", false)]
    [InlineData("31,91 Mo / 733,58 Mo", false)]
    [InlineData("90% 31,91 Mo / 733,58 Mo", false)]
    [InlineData("4,35 %\n31,91 Mo / 733,58 Mo", true)]
    [InlineData("中止 下载", true)]
    [InlineData("资源更新不可读", false)]
    [InlineData(null, false)]
    public void DownloadText_RequiresUpdateLabelOrCorroboratedTransfer(string? text, bool updating)
    {
        var observation = GameResourceUpdateDetector.ParseText(text, "下载资源中", "中止下载");
        Assert.Equal(updating ? GameResourceUpdateState.Updating : GameResourceUpdateState.Unknown, observation.State);
    }

    [Fact]
    public void DownloadWait_RequiresTwoConsecutiveDistinctConfirmedNonUpdateFrames()
    {
        var wait = new GameResourceUpdateWait(new Clock());
        GameResourceUpdateObservation NonUpdate(long id) => new(GameResourceUpdateState.NotUpdating, FrameIdentity: id);

        Assert.Equal(GameResourceUpdateWaitStatus.NotUpdating, wait.Observe(default));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(new(GameResourceUpdateState.Updating, 4.35m)));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(NonUpdate(10)));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(default));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(NonUpdate(11)));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(NonUpdate(11)));
        Assert.True(wait.IsWaiting);
        Assert.Equal(GameResourceUpdateWaitStatus.Completed, wait.Observe(NonUpdate(12)));
        Assert.False(wait.IsWaiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DownloadWait_ReadableIncreaseRefreshesNoProgressDeadline(bool useDownloadedBytes)
    {
        var clock = new Clock();
        var wait = new GameResourceUpdateWait(clock);
        var before = new GameResourceUpdateObservation(GameResourceUpdateState.Updating, 4.35m, 32m, 734m);
        var after = useDownloadedBytes ? before with { DownloadedBytes = 33m } : before with { ProgressPercent = 4.36m };
        wait.Observe(before);
        clock.Advance(TimeSpan.FromMinutes(9));
        wait.Observe(after);
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(after));
        Assert.Equal<GameResourceUpdateObservation?>(after, wait.LastProgress);

        clock.Advance(TimeSpan.FromMinutes(1));
        var error = Assert.Throws<GameResourceUpdateTimeoutException>(() => wait.Observe(after));
        Assert.Contains("10分钟", error.Message);
    }

    [Fact]
    public void DownloadWait_StageChangeAndUnreadableProgressDoNotResetCumulativeHardDeadline()
    {
        var clock = new Clock();
        var wait = new GameResourceUpdateWait(clock);
        var first = new GameResourceUpdateObservation(GameResourceUpdateState.Updating, 99m, 99m, 100m);
        var next = new GameResourceUpdateObservation(GameResourceUpdateState.Updating, 1m, 10m, 1000m);
        var noNumbers = new GameResourceUpdateObservation(GameResourceUpdateState.Updating);
        var nonUpdate = new GameResourceUpdateObservation(GameResourceUpdateState.NotUpdating);
        wait.Observe(first);
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(next));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(noNumbers));
        Assert.Equal<GameResourceUpdateObservation?>(next, wait.LastProgress);
        clock.Advance(TimeSpan.FromMinutes(19));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(default));
        wait.Observe(nonUpdate);
        Assert.Equal(GameResourceUpdateWaitStatus.Completed, wait.Observe(nonUpdate));
        Assert.Equal(TimeSpan.FromMinutes(39), wait.ElapsedUpdateTime);

        clock.Advance(TimeSpan.FromMinutes(5));
        wait.Observe(noNumbers);
        Assert.Null(wait.LastProgress);
        clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(GameResourceUpdateWaitStatus.Waiting, wait.Observe(noNumbers));
        clock.Advance(TimeSpan.FromMinutes(1));
        var error = Assert.Throws<GameResourceUpdateTimeoutException>(() => wait.Observe(next));
        Assert.Contains("60分钟", error.Message);
    }

    [Fact]
    public async Task UpdatingAtNormalDeadline_BlocksRecoveryAndUsesNewTrueMainUiFrameAfterwards()
    {
        var clock = new Clock();
        GameResourceUpdateObservation NonUpdate(long id) => new(GameResourceUpdateState.NotUpdating, FrameIdentity: id);
        GameResourceUpdateObservation[] frames =
        [
            default, new(GameResourceUpdateState.Updating, 4.35m), default,
            NonUpdate(1), default, NonUpdate(2), NonUpdate(2), NonUpdate(3), NonUpdate(3), NonUpdate(4), NonUpdate(5)
        ];
        var frameIndex = 0;
        var checks = new List<(int Frame, bool RequireMainUi)>();
        var recoveries = 0;
        await GameTaskStartupGate.PrepareWithResourceUpdateAsync(true, _ => Task.FromResult(true),
            (_, _, inspect) =>
            {
                var current = frameIndex++;
                inspect(frames[current], requireMainUi =>
                {
                    checks.Add((current, requireMainUi));
                    return current == 10;
                });
            }, CancellationToken.None,
            delay: (duration, token) => clock.Delay(frameIndex switch
            {
                1 => TimeSpan.FromSeconds(5), // 更新恰在软恢复、重启、普通超时同时到点的帧出现。
                2 => TimeSpan.FromMinutes(6),
                _ => duration
            }, token), timeProvider: clock, timeout: TimeSpan.FromSeconds(5),
            softRecover: (_, _) => { recoveries++; return Task.CompletedTask; }, softRecoverAfter: TimeSpan.FromSeconds(5),
            restartGame: (_, _) => { recoveries++; return Task.FromResult(true); }, restartAfter: TimeSpan.FromSeconds(5));

        Assert.Equal(0, recoveries);
        Assert.Equal([(0, false), (9, true), (10, true)], checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryInterruptedByUpdate_KeepsProtectionThroughOcrMiss(bool testRestart)
    {
        var clock = new Clock();
        var frames = new Queue<GameResourceUpdateObservation>(
        [
            default, default, new(GameResourceUpdateState.Updating), default,
            new(GameResourceUpdateState.NotUpdating), new(GameResourceUpdateState.NotUpdating), new(GameResourceUpdateState.NotUpdating)
        ]);
        var checks = 0;
        var actions = 0;
        Task<bool> Recover(CancellationToken ct, Action verifyNoUpdate)
        {
            verifyNoUpdate();
            actions++;
            return Task.FromResult(true);
        }

        await GameTaskStartupGate.PrepareWithResourceUpdateAsync(true, _ => Task.FromResult(true),
            (_, _, inspect) => inspect(frames.Dequeue(), requireMainUi => { checks++; return requireMainUi; }),
            CancellationToken.None, delay: (duration, token) => clock.Delay(frames.Count == 6 ? TimeSpan.FromSeconds(2) : duration, token),
            timeProvider: clock, restartGame: testRestart ? Recover : null, restartAfter: TimeSpan.FromSeconds(2),
            softRecover: testRestart ? null : (token, verify) => Recover(token, verify), softRecoverAfter: TimeSpan.FromSeconds(2));

        Assert.Equal(0, actions);
        Assert.Equal(2, checks);
    }

    [Fact]
    public async Task CancelledDuringUpdate_StopsWithoutClicking()
    {
        using var stop = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparation = GameTaskStartupGate.PrepareWithResourceUpdateAsync(true, _ => Task.FromResult(true),
            (_, _, inspect) => inspect(new(GameResourceUpdateState.Updating), _ => throw new Exception("Do not click updating UI")), stop.Token,
            delay: (_, token) =>
            {
                waiting.SetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparation.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task StalledUpdate_FailsDistinctlyWithoutRecovery()
    {
        var clock = new Clock();
        var error = await Assert.ThrowsAsync<GameResourceUpdateTimeoutException>(() =>
            GameTaskStartupGate.PrepareWithResourceUpdateAsync(true, _ => Task.FromResult(true),
                (_, _, inspect) => inspect(new(GameResourceUpdateState.Updating, 4.35m), _ => throw new Exception("Must not inspect")),
                CancellationToken.None, delay: (_, token) => clock.Delay(TimeSpan.FromMinutes(10), token), timeProvider: clock,
                restartGame: (_, _) => throw new Exception("Must not restart"), restartAfter: TimeSpan.FromSeconds(1),
                softRecover: (_, _) => throw new Exception("Must not recover"), softRecoverAfter: TimeSpan.FromSeconds(1)));

        Assert.Contains("10分钟", error.Message);
    }

    [Fact]
    public async Task ScreenshotDownloadOcr_OptIn_RecognizesUserFrame()
    {
        var path = Environment.GetEnvironmentVariable("BGI_RESOURCE_UPDATE_SCREENSHOT");
        if (string.IsNullOrWhiteSpace(path)) return;
        Assert.True(Environment.GetEnvironmentVariable("BGI_UNIT_TEST_ISOLATED_INSTANCE") == "1", "必须显式使用隔离测试环境");
        Assert.True(Path.IsPathFullyQualified(path) && File.Exists(path), "必须指定可读的本地原图绝对路径");
        using var stream = File.OpenRead(path);
        using var image = Mat.FromStream(stream, ImreadModes.Color);
        Assert.False(image.Empty(), "原图无法解码");

        // 纯游戏截图省略此变量。远程窗口全图按 X,Y,宽,高 指定实际游戏画面（排除窗口标题栏与外边框）。
        var gameRect = Environment.GetEnvironmentVariable("BGI_RESOURCE_UPDATE_GAME_RECT");
        using var crop = string.IsNullOrWhiteSpace(gameRect) ? null : new Mat(image, ParseGameRect(gameRect, image));
        var inference = App.GetService<InferenceRuntimeService>()!;
        await inference.InitializeAsync();
        var observation = GameResourceUpdateDetector.ObserveDownloadRegion(crop ?? image, GameTextService.BaseLanguage);
        Assert.Equal(GameResourceUpdateState.Updating, observation.State);
        Assert.Equal<decimal?>(4.35m, observation.ProgressPercent);
        Assert.Equal<decimal?>(31.91m * 1024 * 1024, observation.DownloadedBytes);
        Assert.Equal<decimal?>(733.58m * 1024 * 1024, observation.TotalBytes);

        static Rect ParseGameRect(string value, Mat image)
        {
            var parts = value.Split(',');
            var coordinates = new int[4];
            Assert.Equal(4, parts.Length);
            for (var i = 0; i < coordinates.Length; ++i)
                Assert.True(int.TryParse(parts[i], out coordinates[i]), "游戏可视区域需要 4 个整数");
            var (x, y, width, height) = (coordinates[0], coordinates[1], coordinates[2], coordinates[3]);
            Assert.True(x >= 0 && y >= 0 && width > 0 && height > 0
                        && x <= image.Width - width && y <= image.Height - height, "游戏可视区域必须在原图内");
            return new Rect(x, y, width, height);
        }
    }
}
