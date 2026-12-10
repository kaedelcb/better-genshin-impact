using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest;

public sealed class ArtifactsPurchaseRecognitionTests
{
    [Fact]
    public void MissingTypeMetadataDoesNotClearPreviouslyConfirmedPurchaseBinding()
    {
        var oldCache = new Dictionary<string, List<object>>
        {
            ["联机测试"] = [new { name = "狗粮团购", status = "Enabled" }]
        };
        Assert.False(ArtifactsPurchaseBinding.ResolveGroup(["联机测试"], ["group"], oldCache).Known);
        Assert.Equal("联机测试", ArtifactsPurchaseBinding.FindGroup(["联机测试"], ["group"], oldCache, "联机测试"));
        Assert.Null(ArtifactsPurchaseBinding.FindGroup(["另一个组"], ["group"], oldCache, "联机测试"));
        Assert.Null(ArtifactsPurchaseBinding.FindGroup(["联机测试"], ["group"], oldCache));
    }

    [Fact]
    public void ActualTaskTypeWinsOverTheSavedIdentity()
    {
        var catalog = new Dictionary<string, List<object>>
        {
            ["联机测试"] = [new { name = "狗粮团购", type = "Javascript" }]
        };
        Assert.True(ArtifactsPurchaseBinding.ResolveGroup(["联机测试"], ["group"], catalog).Known);
        Assert.Null(ArtifactsPurchaseBinding.FindGroup(["联机测试"], ["group"], catalog, "联机测试"));
        catalog["联机测试"] = [new { name = "狗粮团购", type = "SoloTask" }];
        Assert.Equal("联机测试", ArtifactsPurchaseBinding.FindGroup(["联机测试"], ["group"], catalog));
    }
}
