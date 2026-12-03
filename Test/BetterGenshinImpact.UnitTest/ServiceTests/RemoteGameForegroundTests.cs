using BetterGenshinImpact.GameTask.Runtime.Win32;
using Xunit;
using static BetterGenshinImpact.GameTask.Runtime.Win32.RemoteGameForeground.ShellLaunch;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

public class RemoteGameForegroundTests
{
    [Theory]
    [InlineData(5, 5, "Shell_TrayWnd", true)]
    [InlineData(5, 5, "Shell_SecondaryTrayWnd", true)]
    [InlineData(5, 5, "Progman", true)]
    [InlineData(5, 5, "WorkerW", true)]
    [InlineData(5, 5, "CabinetWClass", false)]
    [InlineData(8, 5, "Shell_TrayWnd", false)]
    [InlineData(0, 0, "Shell_TrayWnd", false)]
    public void OnlyTheSystemDesktopOrTaskbarCanLaunchThroughForegroundShell(int foregroundPid, int shellPid,
        string windowClass, bool expected)
    {
        Assert.Equal(expected, RemoteGameForeground.IsShellSurface((uint)foregroundPid, (uint)shellPid, windowClass));
    }

    [Theory]
    [InlineData((int)NotDispatched, true)]
    [InlineData((int)Dispatched, false)]
    [InlineData((int)OutcomeUnknown, false)]
    public void RemoteColdGroupOnlyFallsBackWhenShellLaunchWasNotDispatched(int result, bool direct)
    {
        var launches = 0;
        Assert.Equal(direct, RemoteGameForeground.UseDirectLaunch(remoteColdStart: true, startWithCmd: false,
            () => { launches++; return (RemoteGameForeground.ShellLaunch)result; }));
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ExistingLocalAndExplicitCommandLineLaunchesDoNotConsultShell(bool remoteColdStart, bool startWithCmd)
    {
        Assert.True(RemoteGameForeground.UseDirectLaunch(remoteColdStart, startWithCmd,
            () => throw new InvalidOperationException("Must keep the configured launch path")));
    }

    [Fact]
    public void StopDuringShellPreparationDoesNotContinueToDirectLaunch()
    {
        Assert.Throws<OperationCanceledException>(() => RemoteGameForeground.UseDirectLaunch(
            remoteColdStart: true, startWithCmd: false, () => throw new OperationCanceledException()));
    }
}
