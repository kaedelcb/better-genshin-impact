using System.Text.Json;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class HoeingRestartConfirmationTests
{
    private static HoeingRestartConfirmation Ready()
    {
        var session = new HoeingRestartConfirmation();
        session.CheckGroup("A", JsonSerializer.SerializeToElement(new[] { new { enabled = true, name = "锄地一条龙（联机）" } }));
        Assert.True(session.BeforeUpdate("A", 0, 0, "first", "").Request);
        session.Accept(new("batch", 10, 0, 0, 5, "running", "") { RestartProof = "proof" }, "first");
        return session;
    }

    [Fact]
    public void MixedGroupAndOtherTasksNeverOptIn()
    {
        var session = Ready();
        foreach (var names in new[] { new[] { "锄地一条龙（联机）", "脚本" }, new[] { "脚本" } })
        {
            session.CheckGroup("A", JsonSerializer.SerializeToElement(names.Select(name => new { enabled = true, name })));
            var update = session.BeforeUpdate("A", 0, 0, "second", "");
            Assert.False(update.Request);
            Assert.Null(update.Proof);
        }
    }

    [Fact]
    public void RunningNeedsFreshObservationOnNewConnection()
    {
        var session = Ready();
        var job = new BgiTaskQueueStatus { Status = "running", HoeingEvidence = new() { PlannedNativeCount = 1, Started = 1, Active = 1 } };
        session.Observe(0, 0, job, true);
        Assert.Null(session.BeforeUpdate("A", 0, 0, "first", "").Proof);
        Assert.Equal("pending", session.BeforeUpdate("A", 0, 0, "second", "").Evidence);
        session.Observe(0, 0, job, true);
        Assert.Equal("active", session.BeforeUpdate("A", 0, 0, "second", "").Evidence);
        Assert.Equal("pending", session.BeforeUpdate("A", 0, 0, "second", "").Evidence);
    }

    [Theory]
    [InlineData(true, true, false, 1, "hoeing_incomplete", true)]
    [InlineData(true, true, false, 1, "task_start_failed", true)]
    [InlineData(false, true, false, 1, "hoeing_incomplete", false)]
    [InlineData(true, false, false, 1, "hoeing_incomplete", false)]
    [InlineData(true, true, true, 1, "hoeing_incomplete", false)]
    [InlineData(true, true, false, 2, "hoeing_incomplete", false)]
    [InlineData(true, true, false, 1, "task_cancelled", false)]
    public void OnlyOriginalFailedHoeingCanVote(bool exact, bool exited, bool cancelled, int count, string error, bool allow)
    {
        var session = Ready();
        session.Observe(0, 0, new BgiTaskQueueStatus
        {
            Status = "failed", ExecutionExitConfirmed = exited, Cancelled = cancelled, ErrorCode = error,
            HoeingEvidence = new() { PlannedNativeCount = count, Started = 1, Failed = 1, Sealed = true, JobResult = "Failed" }
        }, exact);
        Assert.Null(session.BeforeUpdate("A", 0, 0, "first", "failed").Proof);
        var update = session.BeforeUpdate("A", 0, 0, "second", "failed");
        Assert.Equal(allow ? "proof" : null, update.Proof);
        Assert.Equal(allow ? "incomplete" : null, update.Evidence);
        Assert.Null(session.BeforeUpdate("A", 0, 1, "second", "failed").Proof);
    }
}
