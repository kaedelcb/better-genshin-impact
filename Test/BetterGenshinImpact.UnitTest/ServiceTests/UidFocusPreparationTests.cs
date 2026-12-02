using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.OneDragon;
using Xunit;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

public class UidFocusPreparationTests
{
    [Theory]
    [InlineData(JobSource.V2)]
    [InlineData(JobSource.Ext)]
    public void ColdStartGuard_OnlyAppliesToRemoteWin32GroupWithoutGame(JobSource source)
    {
        var descriptor = new JobDescriptor(JobKind.Group, "test", source);
        Assert.True(TaskRunner.NeedsColdStartForegroundConfirmation(descriptor,
            GameRuntimeKind.Win32Window, false, () => false));
        Assert.False(TaskRunner.NeedsColdStartForegroundConfirmation(descriptor,
            GameRuntimeKind.Win32Window, false, () => true));
        Assert.False(TaskRunner.NeedsColdStartForegroundConfirmation(descriptor,
            GameRuntimeKind.Win32Window, true, () => throw new Exception("Hot start must not probe")));
        Assert.False(TaskRunner.NeedsColdStartForegroundConfirmation(descriptor,
            GameRuntimeKind.WebPage, false, () => throw new Exception("Web runtime must not probe")));
        Assert.False(TaskRunner.NeedsColdStartForegroundConfirmation(descriptor with { Kind = JobKind.OneDragon },
            GameRuntimeKind.Win32Window, false, () => throw new Exception("Other jobs must not probe")));
    }

    [Theory]
    [InlineData(JobSource.Ui)]
    [InlineData(JobSource.Cli)]
    [InlineData(JobSource.Hotkey)]
    [InlineData(JobSource.Resume)]
    public void OtherEntrypoints_KeepOriginalStartup(JobSource source)
    {
        Assert.False(TaskRunner.NeedsColdStartForegroundConfirmation(new(JobKind.Group, "test", source),
            GameRuntimeKind.Win32Window, false, () => throw new Exception("Other entries must not probe")));
    }

    [Fact]
    public async Task AlreadyFocused_DoesNotActivateOrWait()
    {
        var activations = 0;
        var waits = 0;
        var result = await UidFocusPreparation.WaitAsync(
            () => activations++, () => true, CancellationToken.None,
            (_, _) => { waits++; return Task.CompletedTask; });

        Assert.True(result.Focused);
        Assert.Equal(0, activations);
        Assert.Equal(0, waits);
    }

    [Fact]
    public async Task FocusArrivesAfterStartupDelay_ContinuesOnlyAfterObservedFocus()
    {
        var activations = 0;
        var waits = 0;
        var result = await UidFocusPreparation.WaitAsync(
            () => activations++, () => waits >= 6, CancellationToken.None,
            (duration, _) =>
            {
                Assert.Equal(TimeSpan.FromMilliseconds(250), duration);
                waits++;
                return Task.CompletedTask;
            });

        Assert.True(result.Focused);
        Assert.Equal(6, waits);
        Assert.Equal(2, activations);
        Assert.Equal(activations, result.ActivationAttempts);
    }

    [Fact]
    public async Task OtherWindowKeepsFocus_StopsAtBoundWithoutClaimingSuccess()
    {
        var activations = 0;
        var waits = 0;
        var result = await UidFocusPreparation.WaitAsync(
            () => activations++, () => false, CancellationToken.None,
            (_, _) => { waits++; return Task.CompletedTask; });

        Assert.False(result.Focused);
        Assert.Equal(40, waits);
        Assert.Equal(10, activations);
        Assert.Equal(activations, result.ActivationAttempts);
    }

    [Fact]
    public async Task FocusArrivesAtLastObservation_IsAcceptedWithinBound()
    {
        var waits = 0;
        var result = await UidFocusPreparation.WaitAsync(
            () => { }, () => waits == 4, CancellationToken.None,
            (_, _) => { waits++; return Task.CompletedTask; }, pollTimes: 4);

        Assert.True(result.Focused);
        Assert.Equal(4, waits);
    }

    [Fact]
    public async Task AlreadyCancelled_DoesNotInspectOrActivateWindow()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var actions = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UidFocusPreparation.WaitAsync(
            () => actions++, () => { actions++; return false; }, cancellation.Token));

        Assert.Equal(0, actions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledWhileWaiting_DoesNotInspectOrActivateAgain(bool delayObservesCancellation)
    {
        using var cancellation = new CancellationTokenSource();
        var activations = 0;
        var reads = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UidFocusPreparation.WaitAsync(
            () => activations++, () => { reads++; return false; }, cancellation.Token,
            (_, token) =>
            {
                cancellation.Cancel();
                if (delayObservesCancellation) token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }));

        Assert.Equal(1, activations);
        Assert.Equal(1, reads);
    }
}
