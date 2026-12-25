using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class KazuhaPickupApproachTests
{
    private readonly List<int> _presses = new();
    private int _elapsedMs;
    private int? _pressedAt;

    private void Forward(bool down)
    {
        if (down)
        {
            Assert.Null(_pressedAt);
            _pressedAt = _elapsedMs;
        }
        else
        {
            Assert.NotNull(_pressedAt);
            _presses.Add(_elapsedMs - _pressedAt.Value);
            _pressedAt = null;
        }
    }

    private Task<bool> RunAsync(double[] distances, int maxFineSteps = 1, double budget = 20, float?[]? angles = null)
    {
        int index = 0;
        return PathExecutor.RunCollectApproachAsync(
            () =>
            {
                int sample = index++;
                return Task.FromResult((distances[sample], angles == null ? (float?)0 : angles[sample]));
            },
            Forward, (ms, _) => { _elapsedMs += ms; return Task.CompletedTask; },
            () => _elapsedMs / 1000.0, budget, maxFineSteps, CancellationToken.None);
    }

    [Fact]
    public async Task FarApproachHoldsForwardThenSlowsAndSavesFineSteps()
    {
        Assert.True(await RunAsync(new[] { 10d, 8, 5.01, 5, 5, 4, 3, 2, 0.49 }));
        Assert.Equal(new[] { 240, 300, 220, 140, 60 }, _presses);
        Assert.Null(_pressedAt);
    }

    [Fact]
    public async Task ExactStopBoundaryStillNeedsMovementAndFinalSample()
    {
        Assert.False(await RunAsync(new[] { 0.5, 0.5 }));
        Assert.Equal(new[] { 60 }, _presses);
    }

    [Fact]
    public async Task AlreadyAtTargetDoesNotPressForward()
    {
        Assert.True(await RunAsync(new[] { 0.49 }));
        Assert.Empty(_presses);
    }

    [Fact]
    public async Task LostHeadingOrSharpTurnStopsBeforeResuming()
    {
        Assert.True(await RunAsync(new[] { 8, 7, 7, 7, 6, 0.4 }, angles: new float?[] { 0, null, 30, 0, 20, 0 }));
        Assert.Equal(new[] { 80, 80 }, _presses);
    }

    [Fact]
    public async Task UntrustedPositionStopsWithoutClaimingArrival()
    {
        Assert.False(await RunAsync(new[] { 8, double.NaN }));
        Assert.Equal(new[] { 80 }, _presses);
    }

    [Fact]
    public async Task StalledMovementExitsOnBudgetEvenWithoutFineSteps()
    {
        Assert.False(await RunAsync(new[] { 10d, 10, 10 }, budget: 0.1));
        Assert.Equal(new[] { 160 }, _presses);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(3)]
    [InlineData(1)]
    public async Task CancellationReleasesForwardInEveryRange(double distance)
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PathExecutor.RunCollectApproachAsync(
            () => Task.FromResult((distance, (float?)0)), Forward,
            (_, token) => { cancel.Cancel(); return Task.FromCanceled(token); },
            () => 0, 20, 6, cancel.Token));
        Assert.Null(_pressedAt);
        Assert.Single(_presses);
    }
}
