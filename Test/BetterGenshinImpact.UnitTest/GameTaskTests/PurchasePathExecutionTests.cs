using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public sealed class PurchasePathExecutionTests
{
    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, true)]
    public void HealingUsesTheNewObservationOnlyForCollection(bool collecting, bool attempted, bool stillLow, bool fallback)
        => Assert.Equal(fallback, PathExecutor.NeedsHealingFallback(collecting, attempted, stillLow));

    [Fact]
    public void AFailedPointKeepsItsReasonWithoutReplayingCollection()
    {
        var starts = 0;
        var collection = new PathExecutor.SinglePassCollection(() => starts++);
        collection.Start(CancellationToken.None);
        collection.MarkIncomplete(2, "未到达");
        collection.MarkIncomplete(4, "策略执行失败");
        collection.Start(CancellationToken.None);
        Assert.Equal("第 3 点：未到达", collection.FirstFailure);
        Assert.Equal(1, starts);
    }
}
