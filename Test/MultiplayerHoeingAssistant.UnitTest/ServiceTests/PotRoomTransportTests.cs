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
    private static object Hello(Process process, object epoch) => new
    {
        bgiVersion = "test", sessionId = "private", windowsSessionId = process.SessionId,
        processId = process.Id, bgiEpoch = epoch,
        capabilities = new Dictionary<string, bool> { ["event.push"] = true, ["task.queue"] = true,
            ["task.stateContinuation.v1"] = true, ["execution.manualStopFence.v1"] = true, ["pot.v1"] = true }
    };

    [Theory]
    [InlineData("queue_full")]
    [InlineData("task_busy")]
    [InlineData("manual_stop_cooldown")]
    [InlineData("queue_unavailable")]
    public async Task TransientStartFailureRetriesSameKeyAcrossReloadAndNewStopStillCancels(string errorCode)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var original = BgiExternalClient.PipeNameOverrideForTest;
        await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true };
        using var process = Process.GetCurrentProcess();
        var epoch = new { processId = process.Id, startTicksUtc = process.StartTime.ToUniversalTime().Ticks };
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var historicalStop = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 10;
        var order = new PotAssignment(new(id, "100000001", false, new() { ["100000001"] = "主号" })
        {
            ExecutionRulesJson = """{"RoomType":"pot","Values":{}}"""
        }, RequestedAtUtc: now.AddSeconds(-2));
        var work = PotRoundWork.Load(id, "100000001", id);
        work.BindRequest(order, now, now);
        var handle = Guid.NewGuid().ToString("N");
        bool accepted = false, manual = false;
        var attempts = 0;
        pipe.BodyForTest = (op, data) =>
        {
            if (op == "ext.hello") return (true, null, null, Hello(process, epoch));
            if (op == "ext.execution.manualStopFence") return (true, null, null, new
            {
                bgiEpoch = epoch, stopVersion = manual ? 1L : 0L,
                lastManualStopTimestamp = manual ? Stopwatch.GetTimestamp() : (long?)null,
                previousPurchaseStopTimestamp = historicalStop, monotonicFrequency = Stopwatch.Frequency
            });
            if (op == "ext.task.queueStatus") return (true, null, null, new { status = accepted ? "running" : "not_found", bgiEpoch = epoch });
            if (op == "ext.pot.start")
            {
                if (++attempts == 1) return (false, errorCode, "暂时不可用", null);
                accepted = true;
                return (true, null, null, new { taskHandle = handle });
            }
            if (op != "ext.pot.exchange") return null;
            var cancel = data!.Value.GetProperty("cancel").GetBoolean();
            PotReport? report = cancel ? new(id, "released", "cancelled", HarvestStarted: false, ManualStop: true)
                : accepted ? new(id, "prepared", Manifest: "manifest", HarvestStarted: false) : null;
            return (true, null, null, new { active = accepted && !cancel, report });
        };
        try
        {
            BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
            pipe.Start();
            using var client = new BgiExternalClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Assert.Equal(BgiExternalLinkState.Ready, await client.StartAsync().WaitAsync(deadline.Token));
            await work.AdvanceAsync(client, order, () => true, deadline.Token);
            Assert.False(work.Cancel);
            Assert.Equal("starting", work.Report?.Stage);
            var resumed = PotRoundWork.Load(id, work.Uid, id);
            Assert.Equal(work.IntentTimestamp, resumed.IntentTimestamp);
            await resumed.AdvanceAsync(client, order, () => true, deadline.Token);
            Assert.Equal("prepared", resumed.Report?.Stage);
            Assert.False(resumed.Cancel);
            Assert.Equal(2, pipe.CountOf("ext.pot.start"));
            var starts = pipe.Received.Where(f => f.Operation == "ext.pot.start").Select(f => f.Data!.Value).ToArray();
            Assert.All(starts, data => Assert.Equal(work.Key, data.GetProperty("idempotencyKey").GetString()));
            Assert.All(starts, data => Assert.Equal(0, data.GetProperty("expectedStopVersion").GetInt64()));
            Assert.All(starts, data => Assert.DoesNotContain(data.GetProperty("round").EnumerateObject(), property =>
                property.Name.Equals("executionRulesJson", StringComparison.OrdinalIgnoreCase)));
            manual = true;
            var pendingStop = order with { Permit = true, WasPermitted = true, Round = order.Round with
            {
                ExecutionRulesJson = """{"RoomType":"pot","Values":{"partyTimeoutSeconds":"60"}}"""
            } };
            await resumed.AdvanceAsync(client, pendingStop, () => true, deadline.Token);
            Assert.True(resumed.ManualCancel);
            Assert.Equal("released", resumed.Report?.Stage);
            Assert.True(resumed.Report!.ManualStop);
            var last = pipe.Received.Last(f => f.Operation == "ext.pot.exchange").Data!.Value;
            Assert.False(last.GetProperty("permit").GetBoolean());
            Assert.True(last.GetProperty("cancel").GetBoolean());
            Assert.Equal(2, pipe.CountOf("ext.pot.start"));
        }
        finally { BgiExternalClient.PipeNameOverrideForTest = original; }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ConfirmedExitedProcessUsesOriginalReceiptOrUnknownGameExitWithoutReplayingHarvest(bool durable, bool newerStop)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var original = BgiExternalClient.PipeNameOverrideForTest;
        await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true };
        using var process = Process.GetCurrentProcess();
        var epoch = new { processId = process.Id, startTicksUtc = process.StartTime.ToUniversalTime().Ticks };
        var old = new BgiEpoch { ProcessId = process.Id, StartTicksUtc = epoch.startTicksUtc - 1 };
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var order = new PotAssignment(new(id, "100000001", false, new() { ["100000001"] = "主号" }),
            Permit: true, RequestedAtUtc: now.AddSeconds(-3), WasPermitted: true);
        var work = PotRoundWork.Load(id, "100000001", id);
        work.BindRequest(order, now, now);
        work.Epoch = old;
        work.StopVersion = 0;
        work.Report = new(id, "prepared", Manifest: "manifest", HarvestStarted: false);
        work.Save();
        var stopAt = Stopwatch.GetTimestamp() - Stopwatch.Frequency * (newerStop ? 1 : 10);
        pipe.BodyForTest = (op, data) =>
        {
            if (op == "ext.hello") return (true, null, null, Hello(process, epoch));
            if (op == "ext.execution.manualStopFence") return (true, null, null, new
            {
                bgiEpoch = epoch, stopVersion = 0L, previousPurchaseStopTimestamp = stopAt, monotonicFrequency = Stopwatch.Frequency
            });
            if (op == "ext.pot.exchange") return durable ? (true, null, null, new
            {
                originalBgiEpoch = new { processId = old.ProcessId, startTicksUtc = old.StartTicksUtc },
                report = new PotReport(id, "released", "failed", HarvestStarted: false, ManualStop: false)
            }) : (true, null, null, new { active = false });
            if (op == "ext.pot.solo") return (true, null, null, new { solo = (bool?)null, gameExited = true });
            return null;
        };
        try
        {
            BgiExternalClient.PipeNameOverrideForTest = pipe.PipeName;
            pipe.Start();
            using var client = new BgiExternalClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Assert.Equal(BgiExternalLinkState.Ready, await client.StartAsync().WaitAsync(deadline.Token));
            var resumed = PotRoundWork.Load(id, work.Uid, id);
            await resumed.AdvanceAsync(client, order, () => true, deadline.Token);
            Assert.Equal("released", resumed.Report?.Stage);
            Assert.Equal(durable ? "failed" : "unknown", resumed.Report?.Result);
            Assert.Equal(durable ? false : (bool?)null, resumed.Report!.HarvestStarted);
            Assert.Equal(newerStop, resumed.ManualCancel);
            Assert.Equal(0, pipe.CountOf("ext.pot.start"));
            var query = pipe.Received.Single(f => f.Operation == "ext.pot.exchange").Data!.Value;
            Assert.Equal(old.StartTicksUtc, query.GetProperty("originalBgiEpoch").GetProperty("startTicksUtc").GetInt64());
            Assert.False(query.GetProperty("permit").GetBoolean());
            Assert.Equal(!newerStop, query.GetProperty("recoverParty").GetBoolean());
        }
        finally { BgiExternalClient.PipeNameOverrideForTest = original; }
    }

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
