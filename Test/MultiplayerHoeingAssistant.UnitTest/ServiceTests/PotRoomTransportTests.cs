using System.Diagnostics;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

[Collection("TaskCenterPipeTransport")]
public sealed class PotRoomTransportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivatePipeReconcilesSameJobAndCancelWinsOverPermit(bool cancel)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var original = BgiExternalClient.PipeNameOverrideForTest;
        await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true };
        using var process = Process.GetCurrentProcess();
        var epoch = new { processId = process.Id, startTicksUtc = process.StartTime.ToUniversalTime().Ticks };
        var id = Guid.NewGuid().ToString("N");
        var order = new PotAssignment(new(id, "100000002", true,
            new() { ["100000001"] = "主号", ["100000002"] = "小号" }));
        var handle = Guid.NewGuid().ToString("N");
        var work = PotRoundWork.Load(id, "100000002", id);
        pipe.BodyForTest = (op, data) =>
        {
            if (op == "ext.hello") return (true, null, null, new
            {
                bgiVersion = "test", sessionId = "private", windowsSessionId = process.SessionId,
                processId = process.Id, bgiEpoch = epoch,
                capabilities = new Dictionary<string, bool> { ["event.push"] = true, ["task.queue"] = true,
                    ["task.stateContinuation.v1"] = true, ["execution.manualStopFence.v1"] = true, ["pot.v1"] = true }
            });
            if (op == "ext.task.queueStatus") return (true, null, null, new { status = pipe.CountOf("ext.pot.start") == 0 ? "not_found" : "running", bgiEpoch = epoch });
            if (op == "ext.pot.start") return (true, null, null, new { status = "accepted", taskHandle = handle });
            if (op != "ext.pot.exchange") return null;
            var released = data!.Value.GetProperty("cancel").GetBoolean() || data.Value.GetProperty("permit").GetBoolean();
            return (true, null, null, new { active = !released, report = released
                ? new PotReport(id, "released", cancel ? "cancelled" : "completed") : new PotReport(id, "prepared", Manifest: "plan") });
        };
        try
        {
            BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
            pipe.Start();
            using var client = new BgiExternalClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            Assert.Equal(BgiExternalLinkState.Ready, await client.StartAsync().WaitAsync(deadline.Token));
            var orphan = PotRoundWork.Load(id + "-lost", work.Uid, id);
            await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => orphan.AdvanceAsync(client,
                order with { Permit = true }, () => true, deadline.Token));
            Assert.Equal(0, pipe.CountOf("ext.pot.start"));
            await work.AdvanceAsync(client, order, () => true, deadline.Token);
            Assert.Equal("prepared", work.Report?.Stage);
            Assert.Equal(handle, work.Handle);
            var resumed = PotRoundWork.Load(id, work.Uid, id);
            await resumed.AdvanceAsync(client, order with { Permit = true, Cancel = cancel }, () => true, deadline.Token);
            Assert.Equal("released", resumed.Report?.Stage);
            Assert.Equal(cancel ? "cancelled" : "completed", resumed.Report?.Result);
            Assert.Equal(1, pipe.CountOf("ext.pot.start"));
            Assert.Equal(0, pipe.CountOf("ext.task.start"));
            var start = pipe.Received.Single(f => f.Operation == "ext.pot.start").Data!.Value;
            Assert.Equal(work.Key, start.GetProperty("idempotencyKey").GetString());
            Assert.Equal(work.Uid, start.GetProperty("expectedUid").GetString());
            Assert.False(start.TryGetProperty("groupName", out _));
            var last = pipe.Received.Last(f => f.Operation == "ext.pot.exchange").Data!.Value;
            Assert.Equal(cancel, last.GetProperty("cancel").GetBoolean());
            Assert.Equal(!cancel, last.GetProperty("permit").GetBoolean());
        }
        finally { BgiExternalClient.PipeNameOverrideForTest = original; }
    }
}
