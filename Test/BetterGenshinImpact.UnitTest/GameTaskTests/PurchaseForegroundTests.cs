using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class PurchaseForegroundTests : IArtifactsGroupPurchasingChannel
{
    private ArtifactsGroupPurchasingSnapshot? _snapshot;
    private ArtifactsGroupPurchasingScope Round(string uid = "main") =>
        new(new("batch:1", uid, "main", new Dictionary<string, string>()), this);

    Task<ArtifactsGroupPurchasingSnapshot?> IArtifactsGroupPurchasingChannel.ReadAsync(ArtifactsGroupPurchasingContext context, CancellationToken ct)
        => Task.FromResult(_snapshot);
    Task IArtifactsGroupPurchasingChannel.ReportAsync(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingReport report, CancellationToken ct)
        => throw new InvalidOperationException("失焦不应上报轮次终态");

    [Fact]
    public async Task WaitsBeyondTenSecondsAndRechecksAfterWindowSettles()
    {
        using var round = Round();
        var elapsed = 0;
        var attempts = 0;
        var stableChecks = 0;
        var reports = new List<int>();
        await PurchaseForeground.WaitAsync(round, () => { }, () => elapsed >= 35_000, () => false,
            () => attempts++, reports.Add, default, 500, (ms, _) =>
            {
                elapsed += ms;
                if (ms == 500) stableChecks++;
                return Task.CompletedTask;
            }).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(35, attempts);
        Assert.Equal(35_500, elapsed);
        Assert.Equal(1, stableChecks);
        Assert.Equal([1, 10, 20, 30], reports);
    }

    [Fact]
    public async Task FocusRecoveryTimeoutStopsThisMemberAttempt()
    {
        using var round = Round("holder");
        var attempts = 0;
        var error = await Assert.ThrowsAsync<ArtifactsGroupPurchasingIncompleteException>(() =>
            PurchaseForeground.WaitAsync(round, () => { }, () => false, () => false, () => { }, _ => attempts++,
                default, 100, (ms, _) =>
                {
                    return Task.CompletedTask;
                }, TimeSpan.FromMilliseconds(500)));
        Assert.Contains("隔离当前小号", error.Message);
        Assert.True(attempts > 0);
    }

    [Fact]
    public async Task PausedAndBriefActivationDoNotPermitInput()
    {
        using var round = Round();
        var paused = true;
        var focused = false;
        var attempts = 0;
        var stableChecks = 0;
        await PurchaseForeground.WaitAsync(round, () => { }, () => focused, () => paused, () =>
        {
            Assert.False(paused);
            focused = true;
            attempts++;
        }, _ => { }, default, 100, (ms, _) =>
        {
            paused = false;
            if (ms == 100 && ++stableChecks == 1) focused = false;
            return Task.CompletedTask;
        });
        Assert.Equal(2, attempts);
        Assert.Equal(2, stableChecks);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("rebind")]
    [InlineData("end")]
    [InlineData("released")]
    public async Task StopOrChangedTargetDuringSettleCannotContinue(string reason)
    {
        using var round = Round(reason == "released" ? "holder" : "main");
        using var cts = new CancellationTokenSource();
        var current = true;
        var task = PurchaseForeground.WaitAsync(round, () =>
        {
            if (!current) throw new OperationCanceledException();
        }, () => true, () => false, () => throw new Exception("窗口已在前台"), _ => { }, cts.Token, 100, (_, _) =>
        {
            if (reason == "stop") cts.Cancel();
            if (reason == "rebind") current = false;
            if (reason == "end") _snapshot = new(false, [], CollectionTimedOut: true);
            if (reason == "released") _snapshot = new(false, [new("holder", 1, ArtifactsGroupPurchasingPhase.Releasing, ReleaseRequested: true)]);
            return Task.CompletedTask;
        });
        if (reason is "end" or "released") await Assert.ThrowsAsync<ArtifactsGroupPurchasingIncompleteException>(() => task);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }
}
