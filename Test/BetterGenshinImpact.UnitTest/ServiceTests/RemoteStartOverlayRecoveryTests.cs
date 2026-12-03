using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service;
using Xunit;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

public class RemoteStartOverlayRecoveryTests
{
    [Theory]
    [InlineData(@"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\SearchHost.exe", true)]
    [InlineData(@"C:\Windows\SystemApps\MicrosoftWindows.Client.Core_cw5n1h2txyewy\SearchHost.exe", true)]
    [InlineData(@"c:\windows\systemapps\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\StartMenuExperienceHost.exe", true)]
    [InlineData(@"C:\Windows\SystemApps\Microsoft.Windows.Search_cw5n1h2txyewy\SearchApp.exe", true)]
    [InlineData(@"C:\Windows\explorer.exe", false)]
    [InlineData(@"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\other.exe", false)]
    [InlineData(@"D:\Downloads\SearchHost.exe", false)]
    [InlineData(@"C:\Windows\SystemApps Other\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\SearchHost.exe", false)]
    [InlineData(null, false)]
    public void OnlyKnownWindowsSystemOverlayCanBeDismissed(string? path, bool expected)
        => Assert.Equal(expected, RemoteStartOverlayRecovery.IsSystemOverlayImage(path, @"C:\Windows"));

    [Fact]
    public void ReopeningWinAfterReturningToGameCanBeRecoveredThreeTimesInOneStartup()
    {
        var budget = new RemoteStartOverlayRecovery.DismissalBudget();
        const int game = 42, search = 24;
        for (var episode = 0; episode < 3; episode++)
        {
            var now = 1000L * episode;
            budget.ObserveForeground(search, game);
            Assert.True(budget.CanAttempt(search, now));
            budget.RecordAttempt(search, now);
            budget.ObserveForeground(game, game);
        }
    }

    [Fact]
    public void ContinuousObstructionStaysBoundedEvenWithOtherWindowsOrUnknownForeground()
    {
        var budget = new RemoteStartOverlayRecovery.DismissalBudget();
        const int game = 42, search = 24;
        budget.RecordAttempt(search, 0);
        Assert.False(budget.CanAttempt(search, 399));
        Assert.True(budget.CanAttempt(search, 400));
        Assert.False(budget.CanTryActivationDespiteOverlay(400));
        budget.RecordAttempt(search, 400);
        Assert.False(budget.CanTryActivationDespiteOverlay(799));
        Assert.True(budget.CanTryActivationDespiteOverlay(800));
        budget.ObserveForeground(0, 0);
        budget.ObserveForeground(43, game);
        Assert.False(budget.CanAttempt(search, 1000));
        Assert.False(budget.CanAttempt(25, 1000));
        budget.ObserveForeground(game, game);
        Assert.True(budget.CanAttempt(search, 1001));
    }

    [Fact]
    public async Task LoginCompletedAndOverlayClosed_ActivatesGameBeforeReadingHomeScreen()
    {
        var events = new List<string>();
        var foreground = "search";
        await GameTaskStartupGate.PrepareAsync(true, _ => Task.FromResult(true), _ =>
        {
            if (!RemoteStartOverlayRecovery.CheckGameForeground(foreground == "search", false, () => { },
                () => foreground == "game", () => { events.Add("activate"); foreground = "game"; }))
                return false;
            events.Add("home-screen");
            return true;
        }, CancellationToken.None, delay: (_, _) =>
        {
            if (foreground == "search") foreground = "desktop";
            events.Add("next-frame");
            return Task.CompletedTask;
        });

        Assert.Equal(["next-frame", "activate", "next-frame", "home-screen"], events);
    }

    [Fact]
    public void OverlayStaysAfterEscape_CanRequestActivationWithoutClaimingReady()
    {
        var requests = 0;
        Assert.False(RemoteStartOverlayRecovery.CheckGameForeground(true, true, () => { },
            () => false, () => requests++));
        Assert.Equal(1, requests);
    }

    [Fact]
    public void StopDuringForegroundHandoffDoesNotRequestActivation()
    {
        var checks = 0;
        Assert.Throws<OperationCanceledException>(() => RemoteStartOverlayRecovery.CheckGameForeground(false, false,
            () => { if (++checks == 2) throw new OperationCanceledException(); }, () => false,
            () => throw new InvalidOperationException("Do not activate after stop")));
    }

    [Fact]
    public void VerifiedOverlayReceivesOneEscape()
    {
        var sent = 0;
        var result = RemoteStartOverlayRecovery.DismissIfStillForeground(24, () => 24, () => false,
            () => { }, () => { sent++; return 2; });
        Assert.Equal(2u, result);
        Assert.Equal(1, sent);
    }

    [Fact]
    public void FrontWindowChangingAfterProcessCheckDoesNotDismissOtherApp()
    {
        nint foreground = 24;
        Assert.Null(RemoteStartOverlayRecovery.DismissIfStillForeground(24, () => foreground,
            () => { foreground = 30; return false; }, () => { },
            () => throw new InvalidOperationException("Do not send Esc to the new foreground window")));
    }

    [Fact]
    public void HoldingWinDoesNotSendComposedShortcut()
    {
        Assert.Null(RemoteStartOverlayRecovery.DismissIfStillForeground(24, () => 24,
            () => true, () => { }, () => throw new InvalidOperationException("Do not send Win+Esc")));
    }

    [Fact]
    public void StopBeforeSendPreventsEscape()
    {
        var checks = 0;
        Assert.Throws<OperationCanceledException>(() => RemoteStartOverlayRecovery.DismissIfStillForeground(
            24, () => 24, () => false,
            () => { if (++checks == 2) throw new OperationCanceledException(); },
            () => throw new InvalidOperationException("Do not send Esc after stop")));
    }
}
