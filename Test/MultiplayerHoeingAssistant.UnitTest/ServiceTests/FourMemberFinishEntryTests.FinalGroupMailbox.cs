using System.Diagnostics;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    [Fact]
    public Task FinalGroupMailboxAcksBeforeTheJobExitsAndGoesOnlineOnceAfterCleanup() =>
        WithFinalGroupMailboxAsync("success", async f =>
        {
            await f.OfferBoundTailAndWaitForReceiptAsync();
            f.RecordSuccess(0, f.Job, f.Epoch);
            // The signal is the last step of the FIRST group, not the last binding of the batch.
            f.FinishSecondBinding();
            await f.AssertStillInSourceAsync();
            f.ObserveTeam("completed", selfCleaned: false);
            await f.AssertStillInSourceAsync();

            f.ObserveTeam("completed", selfCleaned: true);
            f.Settle(cleanedReceipt: true);
            f.Settle(cleanedReceipt: true); // A duplicate cleanup notification is not another online intent.
            await f.AssertOnlineOnceAsync();
            Assert.False(f.Batch.IsCancellationRequested);
        });

    [Theory]
    [InlineData("unknown")]
    [InlineData("differentJob")]
    [InlineData("differentEpoch")]
    public Task FinalGroupMailboxCannotBorrowAnotherBindingOrJobSuccess(string receipt) =>
        WithFinalGroupMailboxAsync(receipt, async f =>
        {
            await f.OfferBoundTailAndWaitForReceiptAsync();
            if (receipt == "differentJob") f.RecordSuccess(0, Guid.NewGuid().ToString("N"), f.Epoch);
            if (receipt == "differentEpoch") f.RecordSuccess(0, f.Job, f.OtherEpoch);
            // Even a genuine success of the next binding, global success and cleanup cannot fill
            // in the original job/key/epoch receipt. "unknown" supplies no terminal for that job.
            f.FinishSecondBinding();
            f.ObserveTeam("completed", selfCleaned: true);
            f.Settle(cleanedReceipt: true);
            await f.AssertTailEndedWithoutSwitchAsync();
        });

    [Theory]
    [InlineData("localFailed")]
    [InlineData("peerFailed")]
    [InlineData("manualStop")]
    [InlineData("unconfirmedCleanup")]
    [InlineData("localStillCleaning")]
    [InlineData("retiredElsewhere")]
    public Task FinalGroupMailboxDoesNotSwitchOnFailureStopOrUnconfirmedRetirement(string outcome) =>
        WithFinalGroupMailboxAsync(outcome, async f =>
        {
            await f.OfferBoundTailAndWaitForReceiptAsync();
            if (outcome == "localFailed")
            {
                f.Batch.RecordLocalTasksFailure(f.Epoch, "绑定尾步失败", 0, 0, f.Job, f.Key(0));
                f.Batch.MarkLocalFinishedWithTaskErrors(f.Epoch);
            }
            else
            {
                f.RecordSuccess(0, f.Job, f.Epoch);
                f.FinishSecondBinding();
            }
            var teamPhase = outcome == "peerFailed" ? "aborted" : "completed";
            f.ObserveTeam(teamPhase, selfCleaned: true);
            // An F11 after ACK is authoritative even if an old successful terminal and cleanup arrive later.
            if (outcome == "manualStop") f.AdvanceManualStopFence();
            if (outcome == "retiredElsewhere") f.Batch.MarkSettled();
            f.Settle(cleanedReceipt: outcome != "unconfirmedCleanup", localCleanup: outcome != "localStillCleaning");
            await f.AssertTailEndedWithoutSwitchAsync();
        });

    [Fact]
    public Task FinalGroupMailboxRejectsOtherMembersBindingsAttemptsAndProcessIdentities() =>
        WithFinalGroupMailboxAsync("mismatch", async f =>
        {
            var job = f.Job;
            var key = f.Key(0);
            // Each signal has its own run ID: a rejected predecessor must not mask the next case.
            foreach (var (submissionKey, jobId, epoch) in new[]
            {
                (CoordinatedBatchLoop.RequestKey(f.Batch.BatchId, TailPeer, 0, 0), job, f.Epoch),
                (CoordinatedBatchLoop.RequestKey("other-batch", TailSelf, 0, 0), job, f.Epoch),
                (f.Key(1), job, f.Epoch), (f.Key(0, attempt: 1), job, f.Epoch),
                (key, Guid.NewGuid().ToString("N"), f.Epoch), (key, job, f.OtherEpoch),
            })
                Assert.False(await f.OfferAsync(submissionKey, jobId, epoch));
            await f.AssertStillInSourceAsync();
            // A rejected request must not poison a subsequent genuine one in the same mailbox.
            await f.OfferBoundTailAndWaitForReceiptAsync();
            f.RecordSuccess(0, job, f.Epoch);
            f.FinishSecondBinding();
            f.ObserveTeam("completed", selfCleaned: true);
            f.Settle(cleanedReceipt: true);
            await f.AssertOnlineOnceAsync();
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FinalGroupMailboxPreservesPriorityForOrdinaryJobsAndUnmarkedSignals(bool ordinaryJob) =>
        WithFinalGroupMailboxAsync(ordinaryJob ? "ordinary" : "unmarked", async f =>
        {
            // The unmarked wire frame omits the property, as an older BGI would. Conversely,
            // a normal job may genuinely be on its last row without belonging to this batch.
            Assert.True(await f.OfferAsync(ordinaryJob ? "standalone/other-group" : f.Key(0),
                ordinaryJob ? Guid.NewGuid().ToString("N") : f.Job, f.Epoch, final: ordinaryJob ? true : null));
            await WaitAsync(() => f.Batch.IsCancellationRequested, f.Diagnostics);
            Assert.True(f.Batch.ExplicitStopRequested);
            // The old priority path requires release, not successful completion of the interrupted job.
            f.Settle(cleanedReceipt: false);
            await f.AssertOnlineOnceAsync();
        });

    [Fact]
    public Task FinalGroupMailboxLeavesManualRoomSwitchInStandby() =>
        WithFinalGroupMailboxAsync("manual-standby", f => f.VerifyManualSwitchAsync());

    [Fact]
    public Task FlowRoomOnlineConfirmsTheTargetRegistration() =>
        WithFinalGroupMailboxAsync("flow-online", f => f.VerifyFlowOnlineAsync());

    private const string TailSelf = "100000071", TailPeer = "100000072", TailTargetPeer = "100000073";

    private Task WithFinalGroupMailboxAsync(string name, Func<FinalGroupMailbox, Task> scenario) =>
        RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync("tail-mailbox-" + name);
            await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true, RoomMailboxForTest = true };
            await using var targetPeer = new SignalRClient();
            var source = Profile("原房", TailPeer);
            var target = Profile("目标房", TailTargetPeer);
            source.OnlineHoeingGroupNames = ["本机甲", "本机乙"];
            source.OnlineHoeingGroupTypes = ["group", "group"];
            var previousExternal = BgiExternalClient.PipeNameOverrideForTest;
            var previousIpc = IpcClient.PipeNameOverrideForTest;
            BgiExternalClient? external = null;
            var vm = new MainViewModel();
            FinalGroupMailbox? fixture = null;
            try
            {
                pipe.Start();
                BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = pipe.PipeName;
                external = new BgiExternalClient(); // The constructor captures the pipe name.
                Assert.Equal(BgiExternalLinkState.Ready, await external.StartAsync());
                var config = new AssistConfig { ServerUrl = server.Url, PlayerUid = TailSelf, PlayerName = "末步隔离成员",
                    ClientInstanceId = Guid.NewGuid().ToString("N"), RoomProfiles = [source, target], ActiveRoomProfileId = source.Id,
                    BypassSystemProxy = true, DisclaimerAccepted = true };
                source.ApplyTo(config);
                Set(vm, "_config", config);
                Set(vm, "_configManager", new AssistConfigManager());
                Set(vm, "_reportStatusRunning", 1);
                Set(vm, "_externalClient", external);
                Set(vm, "_commandExecutor", new CommandExecutor(null!, "unused", () => external));
                vm.RoomCode = source.RoomCode;
                await ConnectProductionClientAsync(vm);
                await targetPeer.ConnectAsync(server.Url, target.RoomCode, target.Password, TailTargetPeer, TailTargetPeer,
                    target.TeamUids, clientInstanceId: TailTargetPeer, bypassSystemProxy: true);
                fixture = new FinalGroupMailbox(vm, pipe, external.ServerEpoch!, source, target, targetPeer, server);
                fixture.Start(external);
                await scenario(fixture);
            }
            finally
            {
                try
                {
                    Set(vm, "_disposing", true);
                    Call(vm, "StopBgiRoomMailbox");
                    fixture?.Batch.MarkSettled();
                    StopFixtureTimers(vm);
                    if (CurrentClient(vm) is { } local) await local.DisposeAsync();
                }
                finally
                {
                    try { external?.Dispose(); }
                    finally
                    {
                        BgiExternalClient.PipeNameOverrideForTest = previousExternal;
                        IpcClient.PipeNameOverrideForTest = previousIpc;
                    }
                }
            }

            AssistantRoomProfile Profile(string label, string peer) => new()
            {
                Id = Guid.NewGuid().ToString("N"), Name = label, ServerUrl = server.Url, TeamUids = [TailSelf, peer],
                RoomCode = AssistConfig.GenerateLegacyRoomCode([TailSelf, peer]), Password = "isolated-tail-room", ExpectedHoeingPlayers = 2,
            };
        });

    // Real producer/consumer, pipe ACKs and control rooms. Only batch progress/receipts are driven
    // by hand so the test can hold each boundary independently of BGI and server scheduling.
    private sealed class FinalGroupMailbox(MainViewModel vm, BgiInstancePipeDouble pipe, BgiEpoch epoch,
        AssistantRoomProfile source, AssistantRoomProfile target, SignalRClient targetPeer, IsolatedCoordinator server)
    {
        private sealed record Delivery(string Id, object Frame, TaskCompletionSource<bool> Ack);
        private Delivery? _delivery;
        private long _stopVersion, _revision = 1;
        public BgiEpoch Epoch => epoch;
        public BgiEpoch OtherEpoch => new() { ProcessId = epoch.ProcessId, StartTicksUtc = epoch.StartTicksUtc + 1 };
        public string Job { get; } = Guid.NewGuid().ToString("N");
        public OnlineHoeingBatch Batch { get; } = new(new CoordinatedBatchSnapshot(Guid.NewGuid().ToString("N"), 31, 0, 0, 1, "running", "")
        {
            Protocol = "hoeing.start.v2", StateContinuation = true, ParticipantUids = [TailSelf, TailPeer],
            Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>
            {
                [TailSelf] = [new("本机甲", "group"), new("本机乙", "group")],
                [TailPeer] = [new("队友甲", "group"), new("队友乙", "group")],
            },
        }, TailSelf, new() { Policy = TaskConflictPolicy.Stop })
        { Prepared = true, TakenOver = true, Phase = "running", ExecutionEpoch = epoch, StateContinuationEnabled = true, StateContinuationStopVersion = 0 };

        public string Key(int index, int attempt = 0) => CoordinatedBatchLoop.RequestKey(Batch.BatchId, TailSelf, index, attempt);

        public void Start(BgiExternalClient client)
        {
            Batch.FreezeControlContext((string)Call(vm, "CurrentControlContext")!);
            Batch.RecoveryProgress = new(0, 0, "takeoverConfirmed", "", "", BatchItemState.Submitted, Job, 1) { ItemEpoch = epoch };
            pipe.BodyForTest = Reply;
            Set(vm, "_activeBatch", Batch);
            Call(vm, "StartBgiRoomMailbox", client);
        }

        public Task<bool> OfferAsync(string key, string job, BgiEpoch signalEpoch, bool? final = true)
        {
            var id = Guid.NewGuid().ToString("N");
            var frame = new Dictionary<string, object?>
            {
                ["id"] = id, ["runId"] = Guid.NewGuid().ToString("N"), ["kind"] = "switchOnline", ["targetRoomName"] = target.Name,
                ["stopVersion"] = Interlocked.Read(ref _stopVersion), ["jobId"] = job, ["submissionKey"] = key,
                ["bgiEpoch"] = new { processId = signalEpoch.ProcessId, startTicksUtc = signalEpoch.StartTicksUtc },
            };
            if (final.HasValue) frame["isFinalGroupStep"] = final.Value;
            var delivery = new Delivery(id, frame, new(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref _delivery, delivery);
            return delivery.Ack.Task.WaitAsync(TimeSpan.FromSeconds(8));
        }

        public (bool, string?, string?, object?)? Reply(string op, JsonElement? data)
        {
            var offered = Volatile.Read(ref _delivery);
            if (op == "ext.roomAction.peek") return (true, null, null, new { signal = offered?.Frame });
            if (op == "ext.roomAction.ack")
            {
                var matches = offered is not null && offered.Id == data!.Value.GetProperty("id").GetString();
                if (matches) offered!.Ack.TrySetResult(data!.Value.GetProperty("accepted").GetBoolean());
                return (true, null, null, new { confirmed = matches });
            }
            if (op == "ext.execution.manualStopFence") return (true, null, null, new { stopVersion = Interlocked.Read(ref _stopVersion),
                bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc }, monotonicFrequency = Stopwatch.Frequency });
            return null;
        }

        public async Task OfferBoundTailAndWaitForReceiptAsync()
        {
            Assert.True(await OfferAsync(Key(0), Job, epoch)); // BGI cannot finish its group until this ACK.
            await WaitAsync(() => vm.CommandLogs.Any(l => l.Contains("已收件") && l.Contains("原批次")) || Batch.IsCancellationRequested, Diagnostics);
            Assert.False(Batch.LocalSucceeded);
            Assert.False(Batch.LocalCleanupConfirmed);
            await AssertStillInSourceAsync();
        }

        public void RecordSuccess(int index, string job, BgiEpoch resultEpoch)
        {
            var key = Key(index);
            Batch.RecordRoomBindingSuccess(index, 0, job, key, resultEpoch, new()
            {
                TaskHandle = job, IdempotencyKey = key, Epoch = resultEpoch, Status = "completed", ExecutionExitConfirmed = true,
                HoeingEvidence = new() { PlannedNativeCount = 1, Started = 1, Completed = 1, Sealed = true, JobResult = "Ran" },
            });
        }

        public void FinishSecondBinding()
        {
            var second = Guid.NewGuid().ToString("N");
            Batch.RecoveryProgress = new(1, 0, "takeoverConfirmed", "succeeded", "", BatchItemState.TerminalConfirmed, second, 1) { ItemEpoch = epoch };
            RecordSuccess(1, second, epoch);
            Batch.MarkLocalSuccess(epoch);
            Batch.MarkLocalExecutionReleased();
        }

        public void ObserveTeam(string phase, bool selfCleaned)
        {
            Batch.CoordinatedSucceeded = phase == "completed";
            Batch.ObserveRoomCompletionAuthority(Batch.Start! with
            {
                Index = phase == "completed" ? Batch.Bindings.Count : 1, Phase = phase, Revision = ++_revision,
                Reason = phase == "completed" ? "" : "local_failed",
                Members = [new(TailSelf, selfCleaned ? "cleaned" : "takeoverConfirmed", "") { Result = Batch.LocalTasksFailed ? "local_tasks_failed" : "succeeded" },
                    new(TailPeer, "takeoverConfirmed", "") { Result = phase == "completed" ? "succeeded" : "local_failed" }],
            });
        }

        public void AdvanceManualStopFence() => Interlocked.Increment(ref _stopVersion);

        public void Settle(bool cleanedReceipt, bool localCleanup = true)
        {
            Batch.LocalCleanupConfirmed = Batch.PolicyTicketReleased = Batch.CleanupConfirmed = localCleanup;
            Call(vm, "CompleteCoordinatedCleanup", Batch, cleanedReceipt);
        }

        public string Diagnostics() => vm.RoomSwitchStatus + "\n" + string.Join("\n", vm.CommandLogs.Take(15)) + "\n" + server.Output;
        private int OnlineReceipts => vm.CommandLogs.Count(l => l.Contains($"已确认在房间 {target.RoomCode} 上线"));

        private async Task<bool> TargetReadyAsync() => (await targetPeer.ReadRoomSnapshotAsync(CancellationToken.None))!.Players!
            .Any(p => p.PlayerUid == TailSelf && p.OnlineReady);

        public async Task VerifyFlowOnlineAsync()
        {
            Settle(cleanedReceipt: true);
            static Task Verify(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }
            var missing = await vm.ExecuteFlowRoomActionAsync(new(null, "不存在", true), Verify, default);
            Assert.False(missing.Success);
            Assert.Equal(source.Id, vm.ActiveRoomProfile!.Id);
            var result = await vm.ExecuteFlowRoomActionAsync(new(null, target.Name, true), Verify, default);
            Assert.True(result.Success, result.Message + Diagnostics());
            Assert.True(await TargetReadyAsync());
            var repeat = await vm.ExecuteFlowRoomActionAsync(new(null, null, true, result.Identity), Verify, default);
            Assert.True(repeat.Success, repeat.Message + Diagnostics());
            Assert.Equal(result.Identity, repeat.Identity);
            Assert.Single(vm.CommandLogs.Where(l => l.Contains("[流程上线]")));
        }

        public async Task VerifyManualSwitchAsync()
        {
            Settle(cleanedReceipt: true); // Idle manual switch: no BGI room action offered.
            var switched = await vm.SwitchAssistantRoomForFlowAsync(target.Id, null, CancellationToken.None);
            Assert.True(switched.Success, Diagnostics());
            Assert.Equal(target.RoomCode, CurrentClient(vm).CurrentRoomCode);
            Assert.False(await TargetReadyAsync());
            Assert.Equal(0, OnlineReceipts);
        }

        public async Task AssertStillInSourceAsync()
        {
            Assert.Same(Batch, Active(vm));
            Assert.False(Batch.IsCancellationRequested, Diagnostics());
            Assert.Equal(source.Id, vm.ActiveRoomProfile!.Id);
            Assert.False(await TargetReadyAsync());
            Assert.Equal(0, pipe.CountOf("ext.task.cancel"));
            Assert.Equal(0, pipe.CountOf("ext.task.stop"));
        }

        public async Task AssertTailEndedWithoutSwitchAsync()
        {
            // Synchronize on disposal of the accepted request, not a short sleep/absence of a switch so far.
            await WaitAsync(() => vm.CommandLogs.Any(l => l.Contains("末步") && (l.Contains("未执行") || l.Contains("已停止")))
                || vm.RoomCode != source.RoomCode, Diagnostics);
            Assert.Equal(source.Id, vm.ActiveRoomProfile!.Id);
            Assert.Equal(source.RoomCode, CurrentClient(vm).CurrentRoomCode);
            Assert.False(await TargetReadyAsync());
            Assert.Equal(0, OnlineReceipts);
        }

        public async Task AssertOnlineOnceAsync()
        {
            await WaitAsync(() => OnlineReceipts != 0, Diagnostics);
            // Keep the same signal visible for another peek AFTER the side effect, exercising the receipt ID deduplication.
            var peeks = pipe.CountOf("ext.roomAction.peek");
            await WaitAsync(() => pipe.CountOf("ext.roomAction.peek") > peeks, Diagnostics);
            Assert.Equal(target.Id, vm.ActiveRoomProfile!.Id);
            Assert.Equal(target.RoomCode, CurrentClient(vm).CurrentRoomCode);
            Assert.True(await TargetReadyAsync());
            Assert.Equal(1, OnlineReceipts);
        }
    }
}
