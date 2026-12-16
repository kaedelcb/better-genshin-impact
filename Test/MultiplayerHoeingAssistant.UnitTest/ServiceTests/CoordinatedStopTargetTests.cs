using System.Reflection;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

[Collection("UnifiedHoeingStartLifecycle")]
public sealed class CoordinatedStopTargetTests
{
    private static OnlineHoeingBatch Batch(string id) => new(new CoordinatedBatchSnapshot(id, 1, 0, 0, 0, "running", "")
    {
        Protocol = "hoeing.start.v2",
        ParticipantUids = ["self"],
        Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>
        {
            ["self"] = new[] { new CoordinatedHoeingBinding("锄地", "group") }
        }
    }, "self", new TaskConflictPolicySettings());

    private static MainViewModel Vm(OnlineHoeingBatch batch)
    {
        Assert.True(AssistantDataDirectory.IsExplicit, "停止入口测试必须使用隔离 NEXUSBGI_DATA_ROOT");
        var vm = new MainViewModel();
        typeof(MainViewModel).GetField("_activeBatch", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, batch);
        return vm;
    }

    private static Task<CommandResult> Stop(MainViewModel vm, string? id, bool marked = true)
    {
        var command = new RemoteCommand
        {
            Cmd = "stop", Target = ["self"],
            Params = marked ? new() { ["hoeingBatchId"] = id ?? "" } : null
        };
        return (Task<CommandResult>)typeof(MainViewModel)
            .GetMethod("ExecuteCommandWithHoeingStopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, new object[] { command })!;
    }

    [Fact]
    public async Task QueuedReset_AfterRoomSwitchCannotTouchNewTarget()
    {
        var original = Batch("original");
        Assert.True(AssistantDataDirectory.IsExplicit);
        var vm = new MainViewModel();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainViewModel).GetField("_config", flags)!.SetValue(vm,
            new AssistConfig { PlayerUid = "self", ServerUrl = "http://127.0.0.1:1" });
        vm.RoomCode = "A12345";
        typeof(MainViewModel).GetField("_activeBatch", flags)!.SetValue(vm, original);
        var gate = (SemaphoreSlim)typeof(MainViewModel).GetField("_localResetGate", flags)!.GetValue(vm)!;
        await gate.WaitAsync();
        Task<CommandResult> Reset(string id) => (Task<CommandResult>)typeof(MainViewModel)
            .GetMethod("ResetLocalExecutionStateAsync", flags)!.Invoke(vm, [id, "original", 1])!;
        var first = Reset("first");
        var second = Reset("second");
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.False(original.IsCancellationRequested);
        var successor = Batch("successor");
        var originalCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = original.Cts.Token.Register(() => originalCancelled.TrySetResult());
        vm.RoomCode = "B12345";
        await originalCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        typeof(MainViewModel).GetField("_activeBatch", flags)!.SetValue(vm, successor);
        gate.Release();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.All(results, result => Assert.Equal("reset_superseded", result.ErrorCode));
        Assert.False(successor.IsCancellationRequested);
        Assert.True(original.IsCancellationRequested); // 切房只撤销原房间的批次。
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("self", true)]
    [InlineData("other", false)]
    public void ManualReset_WithdrawsOnlyConflictingPendingBegin(string? uid, bool cancelled)
    {
        var vm = Vm(Batch("old-room"));
        using var pending = new CancellationTokenSource();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainViewModel).GetField("_pendingCoordinatedBegin", flags)!.SetValue(vm, pending);
        typeof(MainViewModel).GetField("_pendingCoordinatedBeginTargets", flags)!.SetValue(vm, new[] { "self", "peer" });
        typeof(MainViewModel).GetMethod("CancelBeginForReset", flags)!.Invoke(vm, [uid]);
        Assert.Equal(cancelled, pending.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BgiRoomSwitchCancelsOldBatchAndItsCompletionEvenWhenJobReceiptArrivesLate(bool alreadyRunning)
    {
        var batch = Batch("old-room");
        var vm = Vm(batch);
        using var pending = new CancellationTokenSource();
        typeof(MainViewModel).GetField("_pendingCoordinatedBegin", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, pending);
        var execution = new HoeingPolicyExecution(Guid.NewGuid().ToString(), new BgiEpoch { ProcessId = 7, StartTicksUtc = 123 }, true, null);
        var cancelled = new TaskCompletionSource<HoeingPolicyExecution>(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.ConfigurePolicyCancellation(job => Task.FromResult(cancelled.TrySetResult(job)));
        if (alreadyRunning) batch.RecordPolicyExecution(execution);

        typeof(MainViewModel).GetMethod("PreemptBatchForBgiRoomSwitch", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, null);
        if (!alreadyRunning) batch.RecordPolicyExecution(execution);

        Assert.True(pending.IsCancellationRequested);
        Assert.True(batch.ExplicitStopRequested);
        Assert.Same(execution, await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(batch.IsAlive);
        Assert.False(batch.CleanupConfirmed);
    }

    [Fact]
    public async Task MatchingStopCancelsOwnedBatchAndReportsPendingCleanup()
    {
        var batch = Batch("owned");
        var result = await Stop(Vm(batch), "owned");
        Assert.Equal("success", result.Status);
        Assert.Equal(ResponsibilityState.Pending, result.ResponsibilityState);
        Assert.False(result.IsTerminal);
        Assert.True(batch.IsCancellationRequested);
        Assert.True(batch.IsAlive);
    }

    [Theory]
    [InlineData("previous", true)]
    [InlineData("", true)]
    [InlineData(null, false)]
    public async Task DelayedOrUnidentifiedStopCannotCancelCurrentBatch(string? expected, bool marked)
    {
        var batch = Batch("successor");
        var result = await Stop(Vm(batch), expected, marked);
        Assert.Equal("failed", result.Status);
        Assert.Equal("hoeing_stop_target_changed", result.ErrorCode);
        Assert.False(batch.IsCancellationRequested);
    }

    [Fact]
    public async Task OldBatchStopWithNoActiveBatchNeverFallsBackToGenericExecutor()
    {
        var vm = Vm(Batch("old"));
        typeof(MainViewModel).GetField("_activeBatch", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, null);
        var result = await Stop(vm, "old");
        Assert.Equal("hoeing_stop_target_changed", result.ErrorCode);
        Assert.Contains("未停止其他任务", result.Message);
    }

    [Fact]
    public void SelectingAnotherMemberFreezesOnlyTheirObservedTargetWithoutCancellingSelf()
    {
        var self = Batch("self-batch");
        var vm = Vm(self);
        typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new AssistConfig { PlayerUid = "self" });
        vm.Members.Add(new MemberViewModel
        {
            PlayerUid = "peer", HoeingBatchId = "peer-batch", HoeingStartPhase = "running"
        });
        var frozen = (Dictionary<string, object>)typeof(MainViewModel)
            .GetMethod("FreezeStopTargets", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, new object?[] { new[] { "peer" }, null })!;
        var targets = Assert.IsType<Dictionary<string, string>>(frozen["hoeingBatchIds"]);
        Assert.Equal("peer-batch", targets["peer"]);
        Assert.False(targets.ContainsKey("self"));
        Assert.False(self.IsCancellationRequested);
        vm.Members[0].HoeingBatchId = "peer-successor";
        Assert.Equal("peer-batch", targets["peer"]);
    }
    [Fact]
    public void ObserverUsingTheSameUidFreezesTheRemoteExecutorBatch()
    {
        var vm = Vm(Batch("unrelated-local-record"));
        typeof(MainViewModel).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new AssistConfig { PlayerUid = "self", ObserverMode = true });
        vm.Members.Add(new MemberViewModel
        {
            PlayerUid = "self", HoeingBatchId = "remote-same-uid", HoeingStartPhase = "running"
        });
        var frozen = (Dictionary<string, object>)typeof(MainViewModel)
            .GetMethod("FreezeStopTargets", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, new object?[] { new[] { "self" }, null })!;
        var targets = Assert.IsType<Dictionary<string, string>>(frozen["hoeingBatchIds"]);
        Assert.Equal("remote-same-uid", targets["self"]);
    }

}
