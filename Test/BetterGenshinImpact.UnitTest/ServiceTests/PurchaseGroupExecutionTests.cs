using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script.Group;
using Moq;
using Vanara.PInvoke;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.GameLoading;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.OneDragon;
using Microsoft.Extensions.Logging.Abstractions;
using UidStatus = BetterGenshinImpact.Service.OneDragon.OneDragonAccountCapability.UidVerifyStatus;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

[Collection("TaskTakeoverIncident")]
public sealed class PurchaseGroupExecutionTests
{
    private static ScriptGroup Mixed() => ScriptGroup.FromJson("""
        {"name":"混合组","taskCenterStartTaskId":"tail","projects":[
          {"index":1,"type":"KeyMouse","name":"前置","taskCenterTaskId":"head","status":"Enabled"},
          {"index":2,"type":"SoloTask","name":"狗粮团购","taskCenterTaskId":"native","status":"Enabled"},
          {"index":3,"type":"Javascript","name":"狗粮团购","folderName":"tail","taskCenterTaskId":"tail","nextFlag":true,"status":"Enabled"}
        ]}
        """);

    [Fact]
    public void PurchaseIgnoresSavedCursorWithoutConsumingEitherOrdinarySetting()
    {
        var group = Mixed();
        var original = group.ToJson();
        var selection = PurchaseGroupExecution.SelectProjects(group, 0);
        Assert.All(selection, row => Assert.False(row.SkipFlag));
        Assert.True(selection[2].NextFlag);
        Assert.Equal("tail", group.TaskCenterStartTaskId);
        Assert.Equal(original, group.ToJson());
        Assert.Same(group.Projects[1], Assert.Single(selection.Where(PurchaseGroupExecution.IsNative)));
        Assert.Throws<InvalidOperationException>(() => PurchaseGroupExecution.SelectProjects(group, 3));
        group.Projects[1].Status = "Disabled";
        Assert.Throws<InvalidOperationException>(() => PurchaseGroupExecution.SelectProjects(group, 0));
        group.Projects[1].Status = "Enabled";
        group.Projects[1].RunNum = 2;
        group.Projects[2].RunNum = 3;
        var repeated = PurchaseGroupExecution.SelectProjects(group, 0);
        Assert.Equal(1, PurchaseGroupExecution.EffectiveRepeatCount(repeated[1]));
        Assert.Equal(2, group.Projects[1].RunNum);
        Assert.Equal(3, PurchaseGroupExecution.EffectiveRepeatCount(repeated[2]));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task GroupAndNativeUidChecksStopWrongAccountBeforeFollowingInput(bool initialMatch, bool nativeMatch, bool completed)
    {
        var context = new ArtifactsGroupPurchasingContext("round", "101", "102",
            new Dictionary<string, string> { ["101"] = "甲", ["102"] = "乙", ["103"] = "丙", ["104"] = "丁" });
        Assert.Equal("101", ExpectedUidGate.PurchaseUid(context, null));
        Assert.Throws<AccountMismatchException>(() => ExpectedUidGate.PurchaseUid(context, "102"));
        var inputs = new List<string>();
        var probes = 0;
        Task Verify(bool correct) => ExpectedUidGate.VerifyPurchaseAsync(() =>
        {
            probes++;
            return Task.FromResult(new OneDragonAccountCapability.UidVerifyResult(
                correct ? UidStatus.Matched : UidStatus.Mismatch, null));
        }, false, CancellationToken.None);
        Task Execute() => ExpectedUidGate.RunPurchaseGroupAsync(context, null, CancellationToken.None, async () =>
        {
            foreach (var row in PurchaseGroupExecution.SelectProjects(Mixed(), 0))
            {
                if (PurchaseGroupExecution.IsNative(row)) await Verify(nativeMatch);
                inputs.Add(row.Type);
            }
        }, (expected, _) =>
        {
            Assert.Equal("101", expected);
            return Verify(initialMatch);
        });
        if (completed) await Execute();
        else await Assert.ThrowsAsync<AccountMismatchException>(Execute);
        Assert.Equal(initialMatch ? 2 : 1, probes);
        Assert.Equal(completed ? new[] { "KeyMouse", "SoloTask", "Javascript" }
            : initialMatch ? new[] { "KeyMouse" } : Array.Empty<string>(), inputs);
    }

    [Fact]
    public async Task UnreadableUidRetriesOnlyTheReadAndStopDuringRetryPreventsInput()
    {
        var calls = 0;
        await ExpectedUidGate.VerifyPurchaseAsync(() => Task.FromResult(new OneDragonAccountCapability.UidVerifyResult(
            ++calls == 1 ? UidStatus.ReadFailed : UidStatus.Matched, null)), false, CancellationToken.None,
            (_, _) => Task.CompletedTask);
        Assert.Equal(2, calls);
        calls = 0;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExpectedUidGate.VerifyPurchaseAsync(() =>
        {
            calls++;
            return Task.FromResult(new OneDragonAccountCapability.UidVerifyResult(UidStatus.ReadFailed, "等待新帧"));
        }, false, stop.Token, (_, _) => { stop.Cancel(); return Task.CompletedTask; }));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PausedRestartHoldsColdStartAndClearCannotResumeIt(bool stopFirst)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "progress.json");
            var version = ExecutionScope.StopVersionNow;
            var first = new PurchaseGroupProgress("round-one", path);
            Assert.True(first.TogglePause(version));
            var restored = new PurchaseGroupProgress("round-one", path);
            restored.Activate();
            try
            {
                var inputs = 0;
                using var ct = new CancellationTokenSource();
                var startup = GameTaskStartupGate.PrepareWithResourceUpdateAsync(true, _ => Task.FromResult(true),
                    (_, _, inspect) => inspect(new(GameResourceUpdateState.NotUpdating), _ => { inputs++; return true; }),
                    ct.Token, waitForPurchase: restored.WaitForContinueAsync);
                RunnerContext.Instance.Clear();
                Assert.True(RunnerContext.Instance.IsSuspend);
                Assert.False(startup.IsCompleted);
                Assert.Equal(0, inputs);
                if (stopFirst)
                {
                    ExecutionScope.StopActive(manual: true);
                    ct.Cancel();
                    Assert.False(restored.TogglePause(version));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.Equal(0, inputs);
                }
                else
                {
                    Assert.True(restored.TogglePause(version));
                    await startup.WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.Equal(1, inputs);
                    Assert.False(new PurchaseGroupProgress("round-one", path).Paused);
                }
            }
            finally { restored.Deactivate(); }
            Assert.False(PurchaseGroupProgress.ManuallyPaused);
            Assert.Throws<InvalidDataException>(() => new PurchaseGroupProgress("other-round", path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinueOnlyAllowsUidReadUntilTheSameAccountIsConfirmed(bool matched)
    {
        var directory = Directory.CreateTempSubdirectory();
        var progress = new PurchaseGroupProgress("round", Path.Combine(directory.FullName, "group.json"));
        var version = ExecutionScope.StopVersionNow;
        progress.Activate();
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var keyboard = new Mock<IKeyboardInput>();
            var mouse = new Mock<IMouseInput>();
            var channel = new Mock<IInputChannel>();
            channel.SetupGet(input => input.Keyboard).Returns(keyboard.Object);
            channel.SetupGet(input => input.Mouse).Returns(mouse.Object);
            var pickup = new ArtifactsGroupPurchasingPickupObservation();
            var companion = new PurchaseInput(channel.Object, () => progress.CanSendInput(true), pickup);
            var main = new PurchaseInput(channel.Object, () => progress.CanSendInput(false));
            var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var watch = progress.WatchContinues(progress.NextContinue, async token =>
            {
                // ExpectedUidGate 本身也重入等待与主输入。不能等主线程先从 TrySuspend 返回。
                await progress.WaitForContinueAsync(token);
                Assert.False(PurchaseGroupProgress.ManuallyPaused);
                main.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                companion.Keyboard.KeyPress(User32.VK.VK_F);
                reading.SetResult();
                await finish.Task.WaitAsync(token);
                ExpectedUidGate.RequireGroupUidMatch(new(matched ? UidStatus.Matched : UidStatus.Mismatch, null));
            }, stop.Token, interrupted.SetResult);
            Assert.True(progress.TogglePause(version));
            var waiting = progress.WaitForContinueAsync(stop.Token);
            Assert.True(progress.TogglePause(version));
            await reading.Task.WaitAsync(stop.Token);
            Assert.True(PurchaseGroupProgress.ManuallyPaused);
            Assert.False(waiting.IsCompleted);
            main.Mouse.LeftButtonClick();
            companion.Keyboard.KeyPress(User32.VK.VK_F);
            companion.Mouse.VerticalScroll(1);
            Assert.False(pickup.SentInteraction);
            Assert.Empty(mouse.Invocations);
            keyboard.Verify(keys => keys.KeyPress(User32.VK.VK_ESCAPE), Times.Once);
            finish.SetResult();
            if (matched)
            {
                await waiting;
                Assert.False(interrupted.Task.IsCompleted);
                companion.Keyboard.KeyPress(User32.VK.VK_F);
                Assert.Equal(1, pickup.Interactions);
            }
            else
            {
                await interrupted.Task.WaitAsync(stop.Token);
                await Assert.ThrowsAsync<AccountMismatchException>(() => waiting);
                Assert.Throws<AccountMismatchException>(() => main.Mouse.LeftButtonClick());
                Assert.Throws<AccountMismatchException>(() => companion.Keyboard.KeyPress(User32.VK.VK_F));
                Assert.False(pickup.SentInteraction);
                Assert.Empty(mouse.Invocations);
            }
        }
        finally { progress.Deactivate(); directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task LateUidMatchCannotReleaseAnotherPauseOrOverrideStop()
    {
        var directory = Directory.CreateTempSubdirectory();
        var progress = new PurchaseGroupProgress("round", Path.Combine(directory.FullName, "group.json"));
        var version = ExecutionScope.StopVersionNow;
        progress.Activate();
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            await using var watch = progress.WatchContinues(progress.NextContinue, async token =>
            {
                if (++attempts == 1)
                {
                    first.SetResult();
                    await late.Task.WaitAsync(token);
                }
                else
                {
                    second.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
            }, stop.Token);
            Assert.True(progress.TogglePause(version));
            Assert.True(progress.TogglePause(version));
            await first.Task.WaitAsync(stop.Token);
            Assert.True(progress.TogglePause(version));
            Assert.True(progress.TogglePause(version));
            late.SetResult();
            await second.Task.WaitAsync(stop.Token);
            Assert.False(progress.CanSendInput(true));
            var waiting = progress.WaitForContinueAsync(stop.Token);
            Assert.False(waiting.IsCompleted);
            stop.Cancel();
            Assert.False(progress.TogglePause(version, () => !stop.IsCancellationRequested));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Equal(2, attempts);
        }
        finally { progress.Deactivate(); directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UidReadWaitingForNetworkCannotDeadlockThePausedRecoveryOrOverrideStop(bool stopFirst)
    {
        using var stop = new CancellationTokenSource();
        var network = false;
        var read = PurchaseGroupExecution.VerifyAfterContinueAsync(token =>
        {
            if (stopFirst) stop.Cancel();
            Volatile.Write(ref network, true);
            return Task.Delay(Timeout.Infinite, token);
        }, () => Volatile.Read(ref network), stop.Token).WaitAsync(TimeSpan.FromSeconds(3));
        if (stopFirst) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        else
        {
            var error = await Assert.ThrowsAsync<PrerequisiteFailedException>(() => read);
            Assert.Equal(JobErrorCodes.PrerequisiteOutcomeUnknown, error.Code);
        }
    }

    [Fact]
    public async Task FailedPauseWriteHoldsInputsAndRetriesWithoutContinuing()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "progress.json");
        var progress = new PurchaseGroupProgress("round", path);
        var version = ExecutionScope.StopVersionNow;
        progress.Activate();
        try
        {
            var signal = progress.NextContinue;
            Directory.CreateDirectory(path); // 目标被占用，原子替换失败。
            Assert.False(progress.TogglePause(version));
            Assert.True(progress.Paused);
            Assert.False(progress.CanSendInput(true));
            Assert.False(progress.TogglePause(version));
            Assert.False(signal.IsCompleted);
            Directory.Delete(path);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(path)) await Task.Delay(20, timeout.Token);
            Assert.True(new PurchaseGroupProgress("round", path).Paused);
            Assert.True(progress.Paused);
            Assert.False(signal.IsCompleted);
            Assert.True(progress.TogglePause(version));
            Assert.True(signal.IsCompleted);
            Assert.False(new PurchaseGroupProgress("round", path).Paused);

            Assert.True(progress.TogglePause(version));
            var currentChecks = 0;
            var stopped = progress.NextContinue;
            Assert.False(progress.TogglePause(version, () => ++currentChecks == 1)); // 写入期间原句柄被撤销。
            Assert.False(stopped.IsCompleted);
            Assert.True(progress.Paused);
            Assert.True(new PurchaseGroupProgress("round", path).Paused);
        }
        finally { progress.Deactivate(); directory.Delete(recursive: true); }
    }

    [Fact]
    public void PriorityItemKeepsItsSourceTargetAndRepeatAfterEarlierItemsAreFiltered()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "progress.json");
            var before = new PurchaseGroupProgress("round", path);
            var source = Mixed().Projects[2];
            var target = Mixed().Projects[1];
            var key = PurchaseGroupProgress.ItemKey(source, 1, 1, 0, target);
            Assert.True(before.TryBegin(key, out _));
            before.Complete(key);
            Assert.True(before.TryBegin(PurchaseGroupProgress.ItemKey(source, 1, 1, 1, target), out _));
            var after = new PurchaseGroupProgress("round", path);
            source = Mixed().Projects[2];
            target = Mixed().Projects[1];
            Assert.False(after.TryBegin(PurchaseGroupProgress.ItemKey(source, 0, 0, 0, target), out var completed));
            Assert.True(completed);
            Assert.False(after.TryBegin(PurchaseGroupProgress.ItemKey(source, 0, 0, 1, target), out completed));
            Assert.False(completed);
            Assert.True(after.TryBegin(PurchaseGroupProgress.ItemKey(source, 0, 0, 2, target), out _));
            Assert.True(after.TryBegin(PurchaseGroupProgress.ItemKey(source, 0, 0, 0, Mixed().Projects[0]), out _));
            source.TaskCenterTaskId = "other";
            Assert.True(after.TryBegin(PurchaseGroupProgress.ItemKey(source, 0, 0, 0, target), out _));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void RestartPreservesCompletedAndUncertainOrdinaryItemsAndCanRunTheIndependentTail()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "group.json");
            var before = new PurchaseGroupProgress("round", path);
            var group = Mixed();
            var first = PurchaseGroupProgress.ItemKey(group.Projects[0], 0, -1, 0);
            var repeated = PurchaseGroupProgress.ItemKey(group.Projects[0], 0, -1, 1);
            var last = PurchaseGroupProgress.ItemKey(group.Projects[2], 2, -1, 0);
            Assert.True(before.TryBegin(first, out _));
            before.Complete(first);
            Assert.True(before.TryBegin(repeated, out _));
            var after = new PurchaseGroupProgress("round", path);
            Assert.False(after.TryBegin(first, out var complete));
            Assert.True(complete);
            Assert.False(after.TryBegin(repeated, out complete));
            Assert.False(complete);
            Assert.True(after.TryBegin(last, out _));
            File.WriteAllText(path, "broken");
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => new PurchaseGroupProgress("round", path));
            Assert.Equal("broken", File.ReadAllText(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void StatisticsWriteFailureDoesNotSkipTheRemainingPurchaseGroupOrSwallowCancellation()
    {
        var attempts = 0;
        foreach (var row in PurchaseGroupExecution.SelectProjects(Mixed(), 0))
        {
            ScriptService.SaveGroupProgress(true, () => throw new IOException("locked"), NullLogger.Instance);
            attempts++;
            ScriptService.SaveGroupProgress(true, () => throw new UnauthorizedAccessException(), NullLogger.Instance);
        }
        Assert.Equal(3, attempts);
        Assert.Throws<OperationCanceledException>(() => ScriptService.SaveGroupProgress(true,
            () => throw new OperationCanceledException(), NullLogger.Instance));
        Assert.Throws<IOException>(() => ScriptService.SaveGroupProgress(false,
            () => throw new IOException(), NullLogger.Instance));
    }

    [Fact]
    public void RuntimeExitIncrementAndASubsequentManualStopAreDifferentFacts()
    {
        Assert.False(PurchaseGroupExecution.RuntimeStopped(initial: 4, exit: 5, current: 5, bound: true));
        Assert.True(PurchaseGroupExecution.RuntimeStopped(initial: 4, exit: 5, current: 6, bound: true));
        Assert.True(PurchaseGroupExecution.RuntimeStopped(initial: 4, exit: 0, current: 5, bound: false));
    }

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, true, false)]
    public void OnlyProvenEnvironmentLossAndNoStopCanRecover(bool stopped, bool exited, bool lost, bool recover)
        => Assert.Equal(recover, PurchaseGroupExecution.IsEnvironmentLost(stopped, exited, lost));
}
