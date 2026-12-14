using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    // 真实协调服务、生产登录与重置轮询。只有 BGI 进程重建和状态读取走隔离管道替身。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PurchaseResetRearmsAStoppedHolderThroughTheRealRoom(bool delayedReadiness)
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync("purchase-reset-" + delayedReadiness);
            List<string> roster = ["100000031", "100000032", "100000033", "100000034", "100000035", "100000036", "100000037"];
            var uid = roster[4];
            var room = new AssistantRoomProfile
            {
                Id = Guid.NewGuid().ToString("N"), Name = "团购复位", ServerUrl = server.Url,
                RoomCode = AssistConfig.GenerateLegacyRoomCode(roster), TeamUids = roster,
                Password = "purchase-reset-fixture", ArtifactsPurchaseGroup = "团购配置组",
                OnlineHoeingGroupNames = ["团购配置组"], OnlineHoeingGroupTypes = ["group"]
            };
            var config = new AssistConfig
            {
                ServerUrl = server.Url, PlayerUid = uid, PlayerName = "占位复位", BgiPath = Environment.ProcessPath!,
                ClientInstanceId = Guid.NewGuid().ToString("N"), BypassSystemProxy = true, DisclaimerAccepted = true,
                RoomProfiles = [room], ActiveRoomProfileId = room.Id
            };
            room.ApplyTo(config);
            await using var owner = new SignalRClient();
            await owner.ConnectAsync(server.Url, room.RoomCode, room.Password, roster[0], "房主", roster,
                clientInstanceId: Guid.NewGuid().ToString("N"), bypassSystemProxy: true);
            var settings = new PurchaseRoomSettings(roster.Skip(4).ToList());
            var first = await owner.SyncArtifactsPurchaseAsync(new(room.RoomCode, true, false, 0, Settings: settings));
            Assert.True(first?.IsPurchaseRoom, server.Output);
            var resetId = "reset_" + Guid.NewGuid().ToString("N");
            await owner.ResetCoordinatedBatchAsync(resetId, [uid]); // 此时小号尚未连接，必须从同步收到重置。

            await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true };
            var previousExt = BgiExternalClient.PipeNameOverrideForTest;
            var previousIpc = IpcClient.PipeNameOverrideForTest;
            pipe.Start();
            BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = pipe.PipeName;
            using var ext = new BgiExternalClient();
            var vm = new MainViewModel();
            var root = Path.Combine(AssistantDataDirectory.Root, config.ClientInstanceId);
            var host = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
                () => ext, null, null, () => (true, null), admissionWired: true, admissionSeams: new() { Occupied = false });
            try
            {
                Assert.Equal(BgiExternalLinkState.Ready, await ext.StartAsync());
                await ext.SubscribeAsync([]);
                var epoch = ext.ServerEpoch!;
                var restarts = 0;
                var ready = !delayedReadiness;
                var executor = new CommandExecutor(null!, config.BgiPath, () => ext)
                {
                    ResetProcessOverrideForTest = () => Task.FromResult(Interlocked.Increment(ref restarts) == 1),
                    ResetReadyTimeoutForTest = TimeSpan.FromMilliseconds(120),
                    ResetStatusQueryOverrideForTest = _ => Task.FromResult<IpcResponse?>(Volatile.Read(ref ready) ? new()
                    {
                        Success = true, Data = JsonSerializer.Serialize(new
                        {
                            executionIdle = true, running = false, slotOccupied = false, takeoverActive = false,
                            hasSuspendedTaskContext = false, queueDepth = 0, currentTaskHandle = (string?)null,
                            onlineGeneration = 0, bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc }
                        })
                    } : null)
                };
                executor.SeedTakeoverStateForTest("old-ticket", new() { ProcessId = epoch.ProcessId, StartTicksUtc = epoch.StartTicksUtc - 1 });
                Set(vm, "_config", config);
                Set(vm, "_configManager", new AssistConfigManager());
                Set(vm, "_reportStatusRunning", 1);
                Set(vm, "_externalClient", ext);
                Set(vm, "_taskCenterHost", host);
                Set(vm, "_commandExecutor", executor);
                vm.RoomCode = room.RoomCode;
                var state = new ArtifactsPurchaseLocalState
                {
                    Identity = (string)Call(vm, "PurchaseIdentity")!, OnlineGeneration = 0, LastGeneration = 17,
                    Revoked = true, IsPurchaseRoom = true, Ticket = "old-ticket", SendGateClosed = true
                };
                Set(vm, "_purchaseState", state);
                var client = await ConnectProductionClientAsync(vm);
                Task Poll() => (Task)Call(vm, "PollArtifactsPurchaseRoomAsync", client, null!)!;
                string Diagnostics() => vm.CommandLogsText + "\n" + server.Output;
                await Poll();
                if (delayedReadiness)
                {
                    await WaitAsync(() => state.ResetRecovery?.BgiRebuilt == true, Diagnostics);
                    Assert.False(state.RearmHolderAfterReset);
                    Assert.False(state.IsHandled(resetId));
                    Volatile.Write(ref ready, true);
                }
                await WaitAsync(() => state.IsHandled(resetId) && state.OnlineGeneration > 17, Diagnostics);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (true)
                {
                    await Poll();
                    var snapshot = await owner.ReadRoomSnapshotAsync(deadline.Token);
                    var purchase = await owner.SyncArtifactsPurchaseAsync(new(room.RoomCode, true, false, 0), deadline.Token);
                    if (snapshot?.Players?.SingleOrDefault(p => p.PlayerUid == uid)?.OnlineReady == true
                        && purchase?.View?.Members.SingleOrDefault(m => m.Uid == uid)?.State == "waiting") break;
                    await Task.Delay(100, deadline.Token);
                }
                var before = state.OnlineGeneration;
                var duplicate = await (Task<CommandResult>)Call(vm, "ResetLocalExecutionStateAsync", resetId, "", 0)!;
                Assert.Equal("success", duplicate.Status);
                Assert.Equal(1, restarts);
                Assert.Null(state.Ticket);
                Assert.False(state.SendGateClosed);
                Assert.False(state.Revoked);
                Assert.Equal(before, state.OnlineGeneration);
                Assert.Equal(0, pipe.CountOf("ext.task.start"));
            }
            finally
            {
                Set(vm, "_disposing", true);
                StopFixtureTimers(vm);
                (typeof(MainViewModel).GetField("_purchaseTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm) as IDisposable)?.Dispose();
                try
                {
                    await host.ShutdownAsync();
                    if (CurrentClient(vm) is { } client) await client.DisposeAsync();
                }
                finally
                {
                    IpcClient.PipeNameOverrideForTest = previousIpc;
                    BgiExternalClient.PipeNameOverrideForTest = previousExt;
                }
            }
        });
}
