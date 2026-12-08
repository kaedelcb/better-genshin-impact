using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

/// <summary>BGI「联机服务器设置」：留空不改变任何地址；填写后统一覆盖锄地任务服务器和线路下载地址。</summary>
public class OnlineServerConfigTests
{
    [Fact]
    public void FreshInstallLeavesAllThreeUnifiedServersEmpty()
    {
        var config = new OnlineServerConfig();
        Assert.Equal("", config.AssistantRoomServerUrl);
        Assert.Equal("", config.HoeingTaskServerUrl);
        Assert.Equal("", config.RouteDownloadServerUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("举例：https://bgi-sync.example.com")]
    public void EmptyUnifiedAddressKeepsEachPlaceOwnAddress(string? unified)
    {
        var config = new OnlineServerConfig { HoeingTaskServerUrl = unified!, RouteDownloadServerUrl = unified! };
        Assert.Equal("http://kelekele.autobgi.cn:8080/hub", OnlineServerConfig.HoeingTaskServer(config, "http://kelekele.autobgi.cn:8080/hub"));
        Assert.Equal("http://group.example:8080", OnlineServerConfig.RouteDownloadServer(config, "http://group.example:8080"));
        Assert.Equal("", OnlineServerConfig.RouteDownloadServer(config, ""));
        Assert.Equal("x", OnlineServerConfig.HoeingTaskServer(null, "x"));
    }

    [Fact]
    public void FilledUnifiedAddressOverridesEveryGroupAddress()
    {
        var config = new OnlineServerConfig { HoeingTaskServerUrl = " http://121.4.78.52:8080 ", RouteDownloadServerUrl = "http://121.4.78.52:8080" };
        foreach (var group in new[] { "http://kelekele.autobgi.cn:8080/hub", "http://www.autobgi.cn:8080/hub", "", "https://autohoeing.autobgi.cn" })
        {
            Assert.Equal("http://121.4.78.52:8080", OnlineServerConfig.HoeingTaskServer(config, group));
            Assert.Equal("http://121.4.78.52:8080", OnlineServerConfig.RouteDownloadServer(config, group));
        }
    }

    [Fact]
    public void UnifiedRouteDownloadIsUsedExactlyWithHttpAndIp()
    {
        var config = new OnlineServerConfig { RouteDownloadServerUrl = "http://121.4.78.52:8080" };
        var (address, exact) = AutoHoeingRouteUpdater.SelectDownloadAddress(
            OnlineServerConfig.RouteDownloadServer(config, ""), "https://autohoeing.autobgi.cn");
        Assert.True(exact);
        Assert.Equal("http://121.4.78.52:8080/", AutoHoeingRouteUpdater.RequireExactServerUri(address).AbsoluteUri);
    }

    [Fact]
    public void RouteDownloadFallsBackToUnifiedTaskServerWhenOnlyTaskServerIsUnified()
    {
        var config = new OnlineServerConfig { HoeingTaskServerUrl = "https://my-own.example.org" };
        var (address, exact) = AutoHoeingRouteUpdater.SelectDownloadAddress(
            OnlineServerConfig.RouteDownloadServer(config, ""),
            OnlineServerConfig.HoeingTaskServer(config, "http://kelekele.autobgi.cn:8080/hub"));
        Assert.False(exact);
        Assert.Equal("https://my-own.example.org/", AutoHoeingRouteUpdater.RequireServerUri(address).AbsoluteUri);
    }

    [Fact]
    public void HintsExplainBothUnifiedAndNotUnifiedStates()
    {
        var unset = OnlineServerConfig.Hint("", "锄地一条龙任务服务器");
        Assert.Contains("联机服务器设置", unset);
        Assert.Contains("统一填写", unset);
        var set = OnlineServerConfig.Hint("http://121.4.78.52:8080", "锄地一条龙任务服务器");
        Assert.Contains("http://121.4.78.52:8080", set);
        Assert.Contains("暂不生效", set);
        var config = new OnlineServerConfig();
        Assert.Contains("统一填写", config.HoeingTaskServerHint);
        config.RouteDownloadServerUrl = "http://121.4.78.52:8080";
        Assert.Contains("暂不生效", config.RouteDownloadServerHint);
    }

    [Fact]
    public void SavedConfigUsesTheKeysTheAssistantReads()
    {
        var all = new AllConfig();
        all.OnlineServerConfig.AssistantRoomServerUrl = "http://121.4.78.52:8080";
        var json = JsonSerializer.Serialize(all, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        var section = doc.RootElement.GetProperty("onlineServerConfig");
        Assert.Equal("http://121.4.78.52:8080", section.GetProperty("assistantRoomServerUrl").GetString());
        Assert.False(section.TryGetProperty("hoeingTaskServerHint", out _));
    }
}
