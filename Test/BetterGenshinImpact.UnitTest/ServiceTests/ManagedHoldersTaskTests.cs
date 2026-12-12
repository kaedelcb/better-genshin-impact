using System.Text.Json;
using BetterGenshinImpact.GameTask.AutoOnline;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

public class ManagedHoldersTaskTests
{
    [Theory]
    [InlineData("start", 0)]
    [InlineData("stop", -1)]
    [InlineData("cancelStart", 15)]
    [InlineData("cancelStop", 0)]
    public void SavedSelectionNeverWidensToAll(string operation, int wait)
    {
        var values = new Dictionary<string, object?> { ["room"] = "团购", ["operation"] = operation, ["waitSeconds"] = wait };
        Assert.NotNull(ManagedHoldersTask.ParseSettings(values, out _));
        values["uids"] = new[] { "10001", "10002" };
        var saved = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(values));
        Assert.Null(ManagedHoldersTask.ParseSettings(saved, out var parsed));
        Assert.Equal(operation, parsed!.Operation);
        Assert.Equal(wait, parsed.WaitSeconds);
        Assert.Equal(new[] { "10001", "10002" }, parsed.Uids);
        values["uids"] = new JArray("10002", "");
        Assert.NotNull(ManagedHoldersTask.ParseSettings(values, out _));
        values["uids"] = new JArray();
        Assert.Null(ManagedHoldersTask.ParseSettings(values, out var all));
        Assert.Empty(all!.Uids);
    }

    [Fact]
    public async Task ConfigurationGroupDispatchWaitsForTheAssistantBusinessReply()
    {
        using var peer = new CancellationTokenSource();
        var id = Guid.NewGuid();
        JObject Exchange(object? data = null) => HolderActionMailbox.Exchange(
            InstanceIpcEnvelope.Request("ext.holderAction.exchange", data), id, peer.Token).Data!;
        try
        {
            Exchange();
            Assert.Contains(ManagedHoldersTask.TaskName, global::BetterGenshinImpact.GameTask.SoloTaskRegistry.AvailableTasks);
            var task = global::BetterGenshinImpact.GameTask.SoloTaskRegistry.CreateTask(ManagedHoldersTask.TaskName, null,
                new() { ["room"] = "团购", ["operation"] = "start", ["uids"] = new[] { "21001" }, ["waitSeconds"] = -1 });
            var execution = Assert.IsType<ManagedHoldersTask>(task).Start(peer.Token);
            var pending = Exchange();
            Assert.Equal("团购", (string?)pending["options"]!["room"]);
            var key = (string)pending["id"]!;
            Assert.True((bool)Exchange(new { id = key })["current"]!);
            Assert.False(execution.IsCompleted);
            Assert.True((bool)Exchange(new { id = key, success = true, message = "目标已上线" })["confirmed"]!);
            await execution.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { peer.Cancel(); }
    }

    [Fact]
    public async Task ClaimIsNotCompletionAndOldAcknowledgementCannotFinishAnotherRequest()
    {
        using var peer = new CancellationTokenSource();
        try
        {
            var id = Guid.NewGuid();
            JObject Exchange(object? data = null) => HolderActionMailbox.Exchange(
                InstanceIpcEnvelope.Request("ext.holderAction.exchange", data), id, peer.Token).Data!;
            Exchange();
            var options = new ManagedHoldersTask.Options("锄地", "start", ["10001"], -1);
            var first = HolderActionMailbox.RequestAsync(options, ExecutionScope.StopVersionNow, peer.Token);
            var next = Exchange();
            Assert.Equal("10001", (string?)next["options"]!["uids"]![0]);
            var key = (string)next["id"]!;
            Assert.True((bool)Exchange(new { id = key })["current"]!);
            Assert.False(first.IsCompleted);
            var receipt = new { id = key, success = true, message = "已报名" };
            Assert.True((bool)Exchange(receipt)["confirmed"]!);
            Assert.True((await first).Success);
            using var cancel = new CancellationTokenSource();
            var second = HolderActionMailbox.RequestAsync(options, ExecutionScope.StopVersionNow, cancel.Token);
            Assert.True((bool)Exchange(receipt)["confirmed"]!);
            Assert.False(second.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        }
        finally { peer.Cancel(); }
    }
}
