using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class PurchaseColdStartGateTests
{
    private readonly string _roundId = Guid.NewGuid().ToString("N") + ":1";

    private PurchaseColdStartGate Gate(string uid, Func<bool>? running = null, string? roundId = null) =>
        new(new ArtifactsPurchaseLocalRound
        {
            Context = new(roundId ?? _roundId, uid, "main", new Dictionary<string, string>()), Group = "团购"
        }, running ?? (() => false));

    [Fact]
    public async Task ThreeColdHoldersOnlyAdmitOneAtATimeAndMeasureFromGameDetection()
    {
        var running = new HashSet<string>();
        using var first = Gate("one", () => running.Contains("one"));
        using var second = Gate("two", () => running.Contains("two"));
        using var third = Gate("three", () => running.Contains("three"));
        var names = new Dictionary<PurchaseColdStartGate, string> { [first] = "one", [second] = "two", [third] = "three" };
        var pending = new List<PurchaseColdStartGate> { first, second, third };
        for (var i = 0; i < 3; i++)
        {
            var entries = await Task.WhenAll(pending.Select(g => Task.Run(() => (Gate: g, Won: g.TryEnter()))));
            var winner = Assert.Single(entries.Where(e => e.Won)).Gate;
            pending.Remove(winner);
            Assert.True(winner.TryEnter()); // 准备后再次核对不能被自己的标记挡住。
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delays = new List<TimeSpan>();
            var hold = winner.HoldForLaunchAsync(CancellationToken.None, duration =>
            {
                delays.Add(duration);
                if (duration == TimeSpan.FromSeconds(1))
                {
                    running.Add(names[winner]);
                    return Task.CompletedTask;
                }
                return release.Task;
            });
            winner.Dispose();
            try
            {
                Assert.False(hold.IsCompleted);
                Assert.Equal(TimeSpan.FromSeconds(60), delays.Last());
                Assert.All(pending, other => Assert.False(other.TryEnter()));
            }
            finally { release.SetResult(); }
            await hold;
        }
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 60)]
    public async Task PendingLaunchReleasesOnCancellationOrMissingReceipt(bool cancel, int expectedSeconds)
    {
        using var owner = Gate("one");
        using var next = Gate("two");
        using var lifetime = new CancellationTokenSource();
        Assert.True(owner.TryEnter());
        var waited = TimeSpan.Zero;
        await owner.HoldForLaunchAsync(lifetime.Token, duration =>
        {
            Assert.False(next.TryEnter());
            waited += duration;
            if (cancel) lifetime.Cancel();
            return Task.CompletedTask;
        });
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), waited);
        Assert.True(next.TryEnter());
    }

    [Fact]
    public void RunningGameMainAndOtherRoundBypassTheCurrentRound()
    {
        using var cold = Gate("one");
        using var main = Gate("main", () => throw new InvalidOperationException());
        var running = false;
        using var waiting = Gate("two", () => running);
        using var otherRound = Gate("three", roundId: _roundId + "next");
        Assert.True(cold.TryEnter());
        Assert.True(main.TryEnter());
        Assert.True(otherRound.TryEnter());
        Assert.False(waiting.TryEnter());
        running = true;
        Assert.True(waiting.TryEnter());
    }

    [Fact]
    public async Task AlreadyRunningGameDoesNotConsumeAnIntervalAndUnsubmittedOwnerReleasesImmediately()
    {
        using var warm = Gate("one", () => true);
        Assert.True(warm.TryEnter());
        await warm.HoldForLaunchAsync(CancellationToken.None, _ => throw new InvalidOperationException());
        using var next = Gate("three");
        using (var cancelled = Gate("two"))
        {
            Assert.True(cancelled.TryEnter());
            Assert.False(next.TryEnter());
        }
        Assert.True(next.TryEnter());
    }
}
