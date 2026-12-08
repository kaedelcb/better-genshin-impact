using System.IO;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

/// <summary>助手读取 BGI「联机服务器设置」里的统一房间服务器地址；读不到一律不统一。</summary>
[Collection("UnifiedRoomServer")]
public sealed class UnifiedRoomServerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "unified-room-server-" + Guid.NewGuid().ToString("N"));

    public UnifiedRoomServerTests()
    {
        Directory.CreateDirectory(_root);
        UnifiedRoomServer.UserRootOverrideForTest = () => _root;
    }

    public void Dispose()
    {
        UnifiedRoomServer.UserRootOverrideForTest = null;
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void WriteBgiConfig(string json) => File.WriteAllText(Path.Combine(_root, "config.json"), json);

    [Fact]
    public void FilledAddressOverridesEveryRoomAddress()
    {
        WriteBgiConfig("""{"onlineServerConfig":{"assistantRoomServerUrl":" http://121.4.78.52:8080 "}}""");
        Assert.Equal("http://121.4.78.52:8080", UnifiedRoomServer.Current());
        Assert.Equal("http://121.4.78.52:8080", UnifiedRoomServer.Apply("http://kelekele.autobgi.cn:8080"));
        Assert.Contains("暂不生效", UnifiedRoomServer.Hint(UnifiedRoomServer.Current()));
    }

    [Theory]
    [InlineData("""{"onlineServerConfig":{"assistantRoomServerUrl":""}}""")]
    [InlineData("""{"onlineServerConfig":{"assistantRoomServerUrl":"not a url"}}""")]
    [InlineData("""{"onlineServerConfig":{"assistantRoomServerUrl":"ftp://x.example"}}""")]
    [InlineData("""{"onlineServerConfig":{}}""")]
    [InlineData("""{"autoHoeingConfig":{}}""")]
    [InlineData("{ broken json")]
    public void EmptyInvalidOrMissingSettingKeepsRoomAddress(string json)
    {
        WriteBgiConfig(json);
        Assert.Null(UnifiedRoomServer.Current());
        Assert.Equal("http://room.example:8080", UnifiedRoomServer.Apply("http://room.example:8080"));
        Assert.Contains("统一填写", UnifiedRoomServer.Hint(null));
    }

    [Fact]
    public void MissingBgiConfigKeepsRoomAddress()
    {
        Assert.Null(UnifiedRoomServer.Current());
        UnifiedRoomServer.UserRootOverrideForTest = () => null;
        UnifiedRoomServer.BgiPathProvider = () => null;
        try { Assert.Equal("http://room.example:8080", UnifiedRoomServer.Apply("http://room.example:8080")); }
        finally { UnifiedRoomServer.BgiPathProvider = null; }
    }
}
