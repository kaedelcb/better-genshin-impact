using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;

[Collection("TaskCenterPipeTransport")]
public sealed class PurchaseLeaseResetTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "purchase-lease-" + Guid.NewGuid().ToString("N"));
    private readonly TaskCenterAdmissionSeams _facts = new() { Epoch = "9:900", Occupied = false };
    private readonly List<string> _log = [];
    private bool _local = true;
    private int _sent;
    private TaskCenterHost _host = null!;
    private string Dir => Path.Combine(_root, "arbitration");
    private string Lease => Path.Combine(Dir, "arbitration-lease.json");
    private string[] Backups => Directory.GetFiles(Dir, "arbitration-lease.json.invalid-*");

    private readonly BgiInstancePipeDouble _pipe = new() { StateContinuationForTest = true, QueueStatus = "not_found" };
    private BgiExternalClient _client = null!;
    private string? _previous;
    private bool _switchProcess;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Dir);
        _previous = BgiExternalClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = _pipe.PipeName;
        _pipe.Start();
        _client = new BgiExternalClient();
        Assert.Equal(BgiExternalLinkState.Ready, await _client.StartAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var epoch = _client.ServerEpoch!;
        _facts.Epoch = WorkflowStopAuthority.Epoch(epoch);
        _pipe.BodyForTest = (op, _) => op == "ext.job.list" ? (true, null, null, new
        {
            bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc + (_switchProcess ? 1 : 0) },
            jobs = Array.Empty<object>()
        }) : null;
        _host = new TaskCenterHost(Path.Combine(_root, "flows"), Path.Combine(_root, "runs"), Path.Combine(_root, "catalog.json"),
            () => _client, _log.Add, null, () => (true, null), localExecutionCapability: () => _local,
            admissionWired: true, admissionSeams: _facts);
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _host.ShutdownAsync();
            _client.Dispose();
            await _pipe.DisposeAsync();
        }
        finally
        {
            BgiExternalClient.PipeNameOverrideForTest = _previous;
            Directory.Delete(_root, true);
        }
    }

    private Task<ExternalStartAdmissionOutcome> Start(string instruction) => _host.AdmitPurchaseWaitingStartAsync(new()
    {
        Namespace = "system", WorkflowId = "group:落单小怪", ResourceRef = "group:落单小怪",
        TriggerOccurrenceId = "system:remote:{requestIdentity}", SourceDetail = "fixture:external_start",
        WireSubmitKey = "purchase-action/" + instruction, Tier = ArbitrationTier.Plan,
        ExecuteAsync = _ =>
        {
            Interlocked.Increment(ref _sent);
            return Task.FromResult(ExternalStartExecution.AcceptedWith(Guid.NewGuid().ToString("N")));
        }
    }, default);

    private async Task<bool> Reset()
    {
        await _host.BeginManualResetAsync(default);
        return (await _host.ForceAbandonOnlineHoeingForManualResetAsync("隔离物理重建", true)).SendGateOpened;
    }

    [Theory]
    [InlineData("{truncated")]
    [InlineData("{\"version\":5,\"revision\":4,\"lastGeneration\":7,\"handoff\":{}}")]
    public async Task BrokenLeaseIsNotDiscardedByWaiting_ButResetRepairsBeforeNextDispatch(string content)
    {
        File.WriteAllText(Lease, content);
        var original = File.ReadAllBytes(Lease);
        var refused = await Start("old");
        Assert.Equal("facade_init_failed", refused.Code);
        Assert.Contains("corrupt", refused.Message);
        Assert.Contains(content.StartsWith("{truncated") ? "解析失败" : "责任段集合缺失", refused.Message);
        Assert.Equal(0, _sent);
        Assert.Empty(Backups);
        Assert.Equal(original, File.ReadAllBytes(Lease));
        Assert.True(await Reset(), string.Join("\n", _log));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Backups)));
        var lease = new ArbitrationLeaseStore(Dir).Read();
        Assert.Equal(ArbitrationLeaseStatus.Valid, lease.Status);
        if (content.Contains("lastGeneration")) Assert.Equal(8, lease.File!.Lease!.Generation);
        Assert.Equal(0, _sent);
        _facts.F11Active = true;
        Assert.Equal("f11_active", (await Start("after-reset")).Code);
        _facts.F11Active = false;
        var receipt = await Start("new");
        Assert.True(receipt.Status == ExternalStartAdmissionStatus.Accepted, receipt.Message);
        await Start("new");
        Assert.Equal(1, _sent);
        Assert.True(await Reset());
        Assert.Single(Backups);
        Assert.Equal(1, _sent);
    }

    [Theory]
    [InlineData("occupied")]
    [InlineData("unknown")]
    [InlineData("stopped")]
    [InlineData("monitor")]
    [InlineData("switch")]
    [InlineData("residue")]
    [InlineData("unsupported")]
    public async Task UnsafeResetKeepsOriginalAndDoesNotClaimReadiness(string condition)
    {
        _facts.Occupied = condition == "occupied";
        _facts.FactsUnknown = condition == "unknown";
        _facts.F11Active = condition == "stopped";
        _local = condition != "monitor";
        if (condition == "residue") File.WriteAllText(Path.Combine(Dir, ".lease-open.tmp"), "pending");
        var content = condition switch
        {
            "unsupported" => "{\"version\":999}",
            "switch" => "{\"version\":5,\"diag\":{\"switchGateActive\":true},\"handoff\":{}}",
            _ => "{broken"
        };
        File.WriteAllText(Lease, content);
        Assert.False(await Reset());
        Assert.False(_host.CanOpenOnlineSendAfterBatch);
        Assert.Equal(content, File.ReadAllText(Lease));
        Assert.Empty(Backups);
        Assert.Equal(0, _sent);
    }

    [Fact]
    public async Task CorruptionAfterInitializationRevokesOldWriterAndVerifiesNewOwner()
    {
        Assert.True(await Reset());
        var original = _host.Runs;
        var backup = File.ReadAllText(Lease);
        File.WriteAllText(Lease, "{damaged");
        Assert.True(await Reset(), string.Join("\n", _log));
        Assert.NotSame(original, _host.Runs);
        Assert.Throws<RunRecordConflictException>(() => original.VerifyBoundOwner());
        _host.Runs.VerifyBoundOwner();
        Assert.Equal("{damaged", File.ReadAllText(Assert.Single(Backups)));
        Assert.NotEqual(backup, File.ReadAllText(Lease));
    }

    [Fact]
    public async Task TemporarySharingFailureRetainsOriginalAndWaitingCanRetry()
    {
        File.WriteAllText(Lease, "{\"version\":5,\"lastGeneration\":9}");
        using (File.Open(Lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var refused = await Start("same");
            Assert.Equal("facade_init_failed", refused.Code);
            Assert.Contains("不可读", refused.Message);
            Assert.Equal(0, _sent);
        }
        Assert.Equal(ExternalStartAdmissionStatus.Accepted, (await Start("same")).Status);
        Assert.Equal(10, new ArbitrationLeaseStore(Dir).Read().File!.Lease!.Generation);
        Assert.Empty(Backups);
        Assert.Equal(1, _sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundExecutionPipeMustConfirmTheSameIdleProcess(bool switchProcess)
    {
        await _host.ShutdownAsync();
        _switchProcess = switchProcess;
        _host = new TaskCenterHost(Path.Combine(_root, "flows"), Path.Combine(_root, "runs"), Path.Combine(_root, "catalog.json"),
            () => _client, localExecutionCapability: () => true, statusSnapshotProvider: () => new ControlStatus
            {
                TaskStatusAvailable = true, TaskStatusBgiEpoch = _facts.Epoch,
                TaskStatusObservedAtUtc = DateTimeOffset.UtcNow, TaskRunning = false
            }, log: _log.Add);
        File.WriteAllText(Lease, "{broken");
        Assert.True(await Reset() == !switchProcess, string.Join("\n", _log));
        Assert.Equal(1, _pipe.CountOf("ext.job.list"));
        Assert.Equal(switchProcess ? 0 : 1, Backups.Length);
        if (switchProcess) Assert.Equal("{broken", File.ReadAllText(Lease));
        else Assert.Equal(ArbitrationLeaseStatus.Valid, new ArbitrationLeaseStore(Dir).Read().Status);
        Assert.Equal(0, _pipe.CountOf("ext.task.start"));
    }

    [Fact]
    public void ChangedRecordIsNeverReplacedByAnEarlierObservation()
    {
        File.WriteAllText(Lease, "{one");
        var store = new ArbitrationLeaseStore(Dir);
        var observed = store.Read();
        File.WriteAllText(Lease, "{two");
        Assert.Throws<RunRecordConflictException>(() => store.RebuildAfterPhysicalReset(observed.InvalidContent!, () => { }));
        Assert.Empty(Backups);
        Assert.Equal("{two", File.ReadAllText(Lease));
    }
}
