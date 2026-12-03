using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using Xunit;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

public class RunningTaskForegroundRecoveryTests
{
    [Theory]
    [InlineData(true, false, false, false, true, true)]
    [InlineData(false, false, false, false, true, false)]
    [InlineData(true, true, false, false, true, false)]
    [InlineData(true, false, true, false, true, false)]
    [InlineData(true, false, false, true, true, false)]
    [InlineData(true, false, false, false, false, false)]
    public void RecoveryIsLimitedToEnabledRunningTask(bool enabled, bool paused, bool stopped, bool networkWaiting,
        bool ownsRuntime, bool allowed)
        => Assert.Equal(allowed, RunningTaskForegroundRecovery.CanRecover(enabled, paused, stopped, networkWaiting, ownsRuntime));

    [Fact]
    public void InputWaitsUntilGameActuallyReceivesForeground()
    {
        var events = new List<string>();
        var focused = false;
        RunningTaskForegroundRecovery.WaitForForegroundForInput(() => focused, () => { },
            () => events.Add("request"), () => false,
            () => { events.Add("verify-next"); focused = true; });
        events.Add("game-input");
        Assert.Equal(["request", "verify-next", "game-input"], events);
    }

    [Fact]
    public void ActivationRequestAloneDoesNotPermitInput()
    {
        var attempts = 0;
        Assert.Throws<RetryException>(() => RunningTaskForegroundRecovery.WaitForForegroundForInput(
            () => false, () => { }, () => attempts++, () => true,
            () => throw new InvalidOperationException("Must stop waiting")));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void StopBeforeForegroundConfirmationCancelsEvenIfActivationSucceeded()
    {
        var stopped = false;
        var focused = false;
        Assert.Throws<OperationCanceledException>(() => RunningTaskForegroundRecovery.WaitForForegroundForInput(
            () => focused, () => { if (stopped) throw new OperationCanceledException(); },
            () => { focused = true; stopped = true; }, () => false,
            () => throw new InvalidOperationException("Must not wait after stop")));
    }
}
