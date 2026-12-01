using System.Reflection;
using System.IO;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task TwoMemberPendingBeginOnlyOrdinaryStopRevokesPeerCompletion(bool switchFirst, bool replyLost)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        await using var server = await IsolatedCoordinator.StartAsync($"pending-begin-{switchFirst}-{replyLost}");
        await using var local = new SignalRClient();
        await using var peer = new SignalRClient();
        string[] uids = ["100000051", "100000052"];
        var room = AssistConfig.GenerateLegacyRoomCode(uids);
        const string password = "isolated-pending";
        var completion = new CoordinatedCompletionAction("runSpecified", "group", "收尾任务", 0);
        foreach (var (client, uid) in new[] { (local, uids[0]), (peer, uids[1]) })
        {
            await client.ConnectAsync(server.Url, room, password, uid, uid, uids.ToList(),
                clientInstanceId: Guid.NewGuid().ToString("N"), bypassSystemProxy: true);
            await client.ReportControlStatusAsync(new ControlStatus
            {
                PlayerUid = uid, PlayerName = uid, BgiStatus = "running", BgiVersion = CoordinatorEntryServerData.BgiVersion,
                ConfigGroups = ["隔离绑定", "收尾任务"], OnlineHoeingGroupNames = ["隔离绑定"], OnlineHoeingGroupTypes = ["group"],
                ExpectedHoeingPlayers = 2, HoeingCompletionAction = completion
            });
        }
        var vm = new MainViewModel { RoomCode = room };
        Set(vm, "_config", new AssistConfig { ServerUrl = server.Url, PlayerUid = uids[0], TeamUids = uids.ToList(),
            ControlRoomPassword = password, BypassSystemProxy = true });
        Set(vm, "_signalRClient", local);
        var received = new TaskCompletionSource<CoordinatedBatchSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.BeforeCoordinatedBeginReplyForTest = accepted =>
        {
            Assert.True(received.TrySetResult(accepted), "已受理的 Begin 被重发");
            return releaseReply.Task;
        };
        var request = Guid.NewGuid().ToString("N");
        var work = (Task<CoordinatedBatchSnapshot>)Call(vm, "BeginCoordinatedWithContinuationAsync", request, uids,
            true, "", new Dictionary<string, CoordinatedCompletionAction>())!;
        void CancelPending()
        {
            if (!switchFirst) Call(vm, "CancelPendingCoordinatedBegin");
            Call(vm, "PreemptBatchForBgiRoomSwitch");
            if (switchFirst) Call(vm, "CancelPendingCoordinatedBegin");
            // The switch's own wait can end while the original Begin is still reconciling.
            Set(vm, "_bgiRoomSwitchPreempting", false);
        }
        try
        {
            if (replyLost) CancelPending(); // The request has been sent, with no local batch or known reply yet.
            var start = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var leaving = new OnlineHoeingBatch(start, uids[0], new());
            leaving.FreezeControlContext((string)Call(vm, "CurrentControlContext")!);
            var peerVm = new MainViewModel();
            var remaining = new OnlineHoeingBatch(start, uids[1], new() { Policy = TaskConflictPolicy.RunSpecified,
                SpecifiedTaskName = completion.TaskName }) { StateContinuationEnabled = true };
            remaining.FreezeControlContext((string)Call(peerVm, "CurrentControlContext")!);
            Set(peerVm, "_activeBatch", remaining);
            Task<CoordinatedBatchSnapshot> Report(SignalRClient client, OnlineHoeingBatch batch, string stage, string result = "") =>
                client.UpdateCoordinatedBatchAsync(start.Generation, batch.Token, start.BatchId, "group", 0, 0,
                    result, CancellationToken.None, stage);
            foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
            {
                await Report(local, leaving, stage);
                await Report(peer, remaining, stage);
            }
            await Report(local, leaving, "takeoverConfirmed", "succeeded");
            var completed = await Report(peer, remaining, "takeoverConfirmed", "succeeded");
            Assert.Equal("completed", completed.Phase);
            Assert.False(completed.CleanupComplete);
            Assert.Equal(completion, completed.ConfirmedCompletionActions[uids[1]]);
            var peerJob = new HoeingPolicyExecution(Guid.NewGuid().ToString("N"), new BgiEpoch { ProcessId = 7, StartTicksUtc = 123 }, true, null);
            var cancelledJob = new TaskCompletionSource<HoeingPolicyExecution>(TaskCreationOptions.RunContinuationsAsynchronously);
            remaining.ConfigurePolicyCancellation(job => Task.FromResult(cancelledJob.TrySetResult(job)));
            remaining.RecordPolicyExecution(peerJob);

            Set(vm, "_activeBatch", leaving);
            if (replyLost) releaseReply.SetException(new IOException("原房间已受理，回包丢失"));
            else
            {
                CancelPending();
                completed = await Report(local, leaving, "cleaned");
                Assert.False(completed.CleanupComplete);
                Set(vm, "_activeBatch", null!); // The peer still owns its completion after local cleanup.
                releaseReply.SetResult();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(leaving.ExplicitStopRequested);
            var observed = (await peer.GetCurrentCoordinatedBatchAsync())!;
            Assert.Equal(start.BatchId, observed.BatchId);
            Assert.Equal(switchFirst ? "completed" : "aborted", observed.Phase);
            Assert.Equal(switchFirst ? completed.Reason : "begin_cancelled", observed.Reason);
            if (switchFirst) Assert.Equal(completed.Revision, observed.Revision);
            Call(peerVm, "OnCoordinatedBatchState", observed);
            Assert.Equal(!switchFirst, remaining.ExplicitStopRequested);
            if (switchFirst) Assert.False(cancelledJob.Task.IsCompleted);
            else Assert.Same(peerJob, await cancelledJob.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            if (!work.IsCompleted) Call(vm, "CancelPendingCoordinatedBegin");
            releaseReply.TrySetResult();
            try { await work.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task RunChangedRoomCancellationEntryAsync(bool replyLost)
    {
        string[] uids = ["100000041", "100000042", "100000043", "100000044"];
        await using var server = await IsolatedCoordinator.StartAsync("changed-room-" + replyLost);
        var room = "ORIGINAL-" + Guid.NewGuid().ToString("N")[..8];
        var clients = Enumerable.Range(0, 4).Select(_ => new SignalRClient()).ToArray();
        SignalRClient? originalControl = null;
        MainViewModel? vm = null;
        CoordinatedBatchSnapshot? originalBatch = null;
        try
        {
            for (var i = 0; i < clients.Length; i++)
            {
                await clients[i].ConnectAsync(server.Url, room, "isolated-cancel", uids[i], "隔离成员" + i,
                    uids.ToList(), clientInstanceId: Guid.NewGuid().ToString("N"), bypassSystemProxy: true);
                await clients[i].ReportControlStatusAsync(new ControlStatus
                {
                    PlayerUid = uids[i], PlayerName = "隔离成员" + i, BgiStatus = "running", BgiVersion = CoordinatorEntryServerData.BgiVersion,
                    ConfigGroups = ["隔离绑定"], OnlineHoeingGroupNames = ["隔离绑定"],
                    OnlineHoeingGroupTypes = ["group"], ExpectedHoeingPlayers = 4,
                    HoeingCompletionAction = new("stop", "group", "", 0),
                });
            }
            vm = new MainViewModel();
            Set(vm, "_config", new AssistConfig
            {
                ServerUrl = server.Url, PlayerUid = uids[0], PlayerName = "隔离遥控发起者",
                TeamUids = uids.ToList(), ControlRoomPassword = "isolated-cancel", ObserverMode = true,
                ClientInstanceId = Guid.NewGuid().ToString("N"), DisclaimerAccepted = true, BypassSystemProxy = true,
            });
            vm.RoomCode = room;
            originalControl = await ConnectProductionClientAsync(vm);
            vm.BeforeCoordinatedBeginReplyForTest = async accepted =>
            {
                originalBatch = accepted;
                vm.RoomCode = room + "-new";
                originalControl.RetireForReplacement();
                await originalControl.DisposeAsync(); // Force production fallback to original-room remote cleanup.
                if (replyLost) throw new IOException("old room accepted but reply was lost after switch");
            };
            var begin = typeof(MainViewModel).GetMethod("BeginCoordinatedWithContinuationAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var request = Guid.NewGuid().ToString("N");
            var work = (Task<CoordinatedBatchSnapshot>)begin.Invoke(vm, [request, uids, true, "", null])!;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.NotNull(originalBatch);
            var cancelled = (await clients[1].GetCurrentCoordinatedBatchAsync())!;
            Assert.Equal(originalBatch!.BatchId, cancelled.BatchId);
            Assert.Equal("aborted", cancelled.Phase);
            Assert.Equal("begin_cancelled", cancelled.Reason);
            Assert.True(cancelled.CleanupComplete); // None of the four members had registered for execution.
            Assert.Null(Active(vm));
            // Temporary remote cleanup did not evict any real member or change its instance identity.
            var next = await clients[1].BeginCoordinatedBatchAsync(Guid.NewGuid().ToString("N"), uids,
                DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.NotEqual(cancelled.BatchId, next.BatchId);
            Assert.Equal(uids, next.ParticipantUids);
            var replay = await clients[0].CancelCoordinatedBeginAsync(request,
                originalBatch.BatchId, originalBatch.Generation);
            Assert.Equal(originalBatch.BatchId, replay.BatchId);
            var successor = (await clients[1].GetCurrentCoordinatedBatchAsync())!;
            Assert.Equal(next.BatchId, successor.BatchId);
            Assert.Equal(next.Revision, successor.Revision);
            Assert.Equal(next.Phase, successor.Phase);
            await clients[1].ResetCoordinatedBatchAsync(Guid.NewGuid().ToString("N"), uids, next.Generation, next.BatchId);
            await using var newRoom = new SignalRClient();
            await newRoom.ConnectAsync(server.Url, room + "-new", "isolated-cancel", uids[0], "新房间观察",
                uids.ToList(), isRemote: true, clientInstanceId: Guid.NewGuid().ToString("N"), bypassSystemProxy: true);
            Assert.Null(await newRoom.GetCurrentCoordinatedBatchAsync());
        }
        finally
        {
            if (vm is not null)
            {
                vm.BeforeCoordinatedBeginReplyForTest = null;
                Set(vm, "_disposing", true);
                StopFixtureTimers(vm);
                var host = (TaskCenterHost?)typeof(MainViewModel)
                    .GetField("_taskCenterHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm);
                if (host is not null) await host.ShutdownAsync();
            }
            if (originalControl is not null) await originalControl.DisposeAsync();
            foreach (var client in clients) await client.DisposeAsync();
        }
    }
}
