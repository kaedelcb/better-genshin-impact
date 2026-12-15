using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class HostLaunchEndpointTests
{
    [Theory]
    [InlineData("http://8.8.8.8:8080")]
    [InlineData("http://[2606:4700::1111]:8080")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://[::1]:8080")]
    [InlineData("https://coordinator.example")]
    public async Task SupportedAddressCanPairPollAndUnpair(string server)
    {
        var directory = Directory.CreateTempSubdirectory("host-launch-endpoint-");
        try
        {
            var settingsPath = Path.Combine(directory.FullName, "settings.json");
            var transport = new PairingTransport(server);
            using (var agent = new HostLaunchAgent(settingsPath, transport, null))
            {
                await agent.PairAsync(server, new string('A', 32), "测试设备", default);
                var added = Assert.Single(agent.Settings.Pairings);
                Assert.Equal(server, added.Server);
                Assert.True(added.ShareLogs);
                agent.SetLogSharing(added.DeviceId, false);
            }

            transport = new PairingTransport(server);
            using var reopened = new HostLaunchAgent(settingsPath, transport, null);
            var pairing = Assert.Single(reopened.Settings.Pairings);
            Assert.False(pairing.ShareLogs);
            await reopened.PollAsync(pairing, default);
            await reopened.UnpairAsync(pairing.DeviceId, default);
            Assert.Equal(new[] { "device/poll", "device/unpair" }, transport.Operations);
            Assert.Empty(reopened.Settings.Pairings);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("http://coordinator.example:8080")]
    [InlineData("http://192.168.1.20:8080")]
    [InlineData("http://100.64.0.1:8080")]
    [InlineData("http://[::ffff:10.0.0.1]:8080")]
    [InlineData("http://[fd00::1]:8080")]
    [InlineData("http://user@8.8.8.8:8080")]
    [InlineData("http://8.8.8.8:8080?param=1")]
    [InlineData("http://8.8.8.8:8080#fragment")]
    [InlineData("ftp://8.8.8.8:8080")]
    public async Task UnsupportedAddressIsRejectedBeforeAnyRequest(string server)
    {
        var directory = Directory.CreateTempSubdirectory("host-launch-endpoint-");
        try
        {
            var transport = new PairingTransport(server);
            using var agent = new HostLaunchAgent(Path.Combine(directory.FullName, "settings.json"), transport, null);
            await Assert.ThrowsAsync<InvalidOperationException>(() => agent.PairAsync(server, new string('A', 32), "测试设备", default));
            Assert.Empty(transport.Operations);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void OldPairWithoutLogFieldUsesTheNewDefault()
    {
        var pair = System.Text.Json.JsonSerializer.Deserialize<LocalHostPair>(
            """{"Server":"https://example.invalid","DeviceId":"fixture","Name":"desk","Token":"test"}""");
        Assert.True(pair!.ShareLogs);
    }

    private sealed class PairingTransport(string server) : HttpMessageHandler
    {
        public List<string> Operations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var operation = request.RequestUri!.AbsolutePath["/api/host-launch/".Length..];
            Assert.Equal(new Uri(server + "/api/host-launch/" + operation), request.RequestUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Operations.Add(operation);

            if (operation != "pair") Assert.Equal("Bearer test-token", request.Headers.Authorization?.ToString());
            var response = operation switch
            {
                "pair" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new HostLaunchPairReply("device", "test-token", "room"))
                },
                "device/poll" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new HostLaunchNext(null, "room"))
                },
                "device/unpair" => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => throw new InvalidOperationException($"Unexpected operation: {operation}")
            };
            return Task.FromResult(response);
        }
    }
}
