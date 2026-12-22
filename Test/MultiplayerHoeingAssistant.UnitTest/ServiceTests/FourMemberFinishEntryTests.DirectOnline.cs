using System.Diagnostics;
using System.Reflection;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    [Theory]
    [InlineData("ready")]
    [InlineData("lastMember")]
    [InlineData("stopAfterSwitch")]
    [InlineData("accountChanged")]
    [InlineData("wrongPassword")]
    public Task DirectOnlineAfterRoomSwitchUsesOnlyTheConfirmedMemberSession(string scenario) => RunRoomSwitchAsync(scenario);

    [Theory]
    [InlineData("purchaseBusy")]
    [InlineData("purchaseStop")]
    [InlineData("purchaseRefresh")]
    [InlineData("purchaseManual")]
    public Task PurchaseReturnsOnceAndStartsOnlyAfterIdleUnlessStopped(string scenario) => RunRoomSwitchAsync(scenario);

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task PurchaseDirectOnlineHonorsResetOrder(bool resetFirst, bool manual)
        => RunPurchaseDirectResetAsync(resetFirst, manual);

    [Theory]
    [InlineData("normal")]
    [InlineData("released")]
    [InlineData("exited")]
    [InlineData("retry")]
    [InlineData("liveReset")]
    public Task LatePurchaseMainQueuesDuringActiveRound(string scenario)
        => RunPurchaseDirectResetAsync(resetFirst: true, manual: true, scenario);

    [Fact]
    public Task NewPurchaseResetStillWinsAfterServerGenerationRollback()
        => RunPurchaseDirectResetAsync(resetFirst: false, manual: true, generationRollback: true);

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "normal")]
    [InlineData(false, null)]
    public Task QuickEliteDirectOnlineStartsAfterResetOfIdleOfflineMain(bool beforeFinish, string? lateScenario)
        => RunPurchaseDirectResetAsync(resetFirst: false, manual: true, lateScenario,
            quickCommandKey: "一键精英", resetDuringHoeing: beforeFinish);

    private Task RunPurchaseDirectResetAsync(bool resetFirst, bool manual, string? lateScenario = null, bool generationRollback = false,
        string quickCommandKey = "", bool resetDuringHoeing = false)
        => RunInIsolatedApplicationAsync(async () =>
        {
            const string leaderUid = "100000076", waitingUid = "100000077";
            var late = lateScenario != null;
            await using var server = await IsolatedCoordinator.StartAsync($"purchase-direct-reset-{resetFirst}-{manual}-{lateScenario}");
            var room = late ? new RecoveryRoom(server.Url, leaderUid, waitingUid) : new RecoveryRoom(server.Url);
            await using var leader = new SignalRClient();
            await using var waiting = new SignalRClient();
            await using var third = new SignalRClient();
            await using var x = new SignalRClient();
            await using var y = new SignalRClient();
            await using var z = new SignalRClient();
            SignalRClient[] holders = [x, y, z];
            for (var i = 0; i < holders.Length; i++) await room.JoinAsync(holders[i], room.Holders[i]);
            await room.ConfigureAsync(x);
            foreach (var holder in holders)
            {
                Assert.True(await holder.ReportOnlineEventAsync(1, true));
                await room.SyncAsync(holder, new(room.Code, true, true, 1, RecoveryVersion: 1));
            }

            await using var bgi = new RecoveryBgi(executor: true);
            var vm = room.CreateAssistant(observer: false);
            var config = vm.Config!;
            var target = config.ActiveRoomProfile!;
            var roster = target.TeamUids.Except(room.Holders).ToList();
            if (lateScenario is "released" or "exited")
            {
                var prior = (ArtifactsPurchaseLocalState)Call(vm, "GetPurchaseState", true)!;
                prior.Ticket = "previous-ticket";
                prior.SendGateClosed = true;
                prior.TakeoverReleased = lateScenario == "released";
                if (lateScenario == "exited")
                {
                    using var process = Process.GetCurrentProcess();
                    prior.Epoch = new() { ProcessId = process.Id, StartTicksUtc = process.StartTime.ToUniversalTime().Ticks - 1 };
                    Assert.False(CommandExecutor.ProbeOriginalBgiProcess(prior.Epoch));
                }
                Assert.True(prior.Save());
                Set(vm, "_purchaseState", null!);
            }
            var source = new AssistantRoomProfile { Id = Guid.NewGuid().ToString("N"), Name = "锄地", ServerUrl = server.Url,
                RoomCode = AssistConfig.GenerateLegacyRoomCode(roster), TeamUids = roster, Password = "source-password" };
            config.RoomProfiles.Add(source);
            config.ActiveRoomProfileId = config.ViewedRoomProfileId = source.Id;
            source.ApplyTo(config);
            vm.RoomCode = source.RoomCode;
            var policy = new TaskConflictPolicySettings
            {
                RoomSwitch = Assert.Single(RoomSwitchCompletion.Choices(config, source.Id)) with { DirectOnline = true }
            };
            CompletionPolicyFields.Apply(config, policy);
            var restarts = 0;
            var root = Path.Combine(AssistantDataDirectory.Root, config.ClientInstanceId);
            var host = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
                () => bgi.External, null, null, () => (true, null), admissionWired: true, admissionSeams: new() { Occupied = false });
            using var monitor = new BgiProcessMonitor(config.BgiPath, launchGuard: (_, _) => throw new InvalidOperationException());
            try
            {
                await bgi.StartAsync();
                Set(vm, "_externalClient", bgi.External);
                Set(vm, "_taskCenterHost", host);
                Set(vm, "_commandExecutor", new CommandExecutor(monitor, config.BgiPath, () => bgi.External, logger: vm.AddLog)
                {
                    BgiRunningProbeOverride = () => true, TaskStartBgiPresenceProbeOverride = () => true,
                    StopProcessOverrideForTest = _ => throw new InvalidOperationException(),
                    ResetProcessOverrideForTest = () => Task.FromResult(Interlocked.Increment(ref restarts) == 1),
                    ResetReadyTimeoutForTest = TimeSpan.FromMilliseconds(200),
                    ResetStatusQueryOverrideForTest = _ => Task.FromResult<IpcResponse?>(new() { Success = true,
                        Data = System.Text.Json.JsonSerializer.Serialize(new { executionIdle = true, running = false, slotOccupied = false,
                            takeoverActive = false, hasSuspendedTaskContext = false, queueDepth = 0, onlineGeneration = 0,
                            currentTaskHandle = (string?)null, bgiEpoch = new { processId = bgi.External.ServerEpoch!.ProcessId,
                                startTicksUtc = bgi.External.ServerEpoch.StartTicksUtc } }) })
                });
                await ConnectProductionClientAsync(vm);
                var resetId = "reset_" + Guid.NewGuid().ToString("N");
                var idleMain = quickCommandKey.Length > 0;
                async Task<int> Reset()
                {
                    // 保留原旧指令时序用例：旧团购房有可接收的执行端时确实会登记物理复位。
                    await using var prior = new SignalRClient();
                    if (!idleMain) await room.JoinAsync(prior, room.Main);
                    var reset = await x.ResetCoordinatedBatchAsync(resetId, idleMain ? ["*"] : roster.ToArray());
                    Assert.Equal(resetId, reset.ResetId);
                    Assert.False(reset.Found);
                    Assert.True(reset.Generation > 0);
                    if (!idleMain)
                    {
                        Assert.Contains((await room.ReadAsync(prior)).Instructions, i => i.Kind == "ResetLocal" && i.Id == resetId);
                        await prior.DisposeAsync();
                        await room.WaitForDisconnectAsync(x, room.Main);
                    }
                    else
                    {
                        // 现场全房重置时只有占位小号在房；清理和新上线按原协议完成。
                        foreach (var holder in holders)
                        {
                            Assert.Contains((await room.ReadAsync(holder)).Instructions, i => i.Kind == "ResetLocal" && i.Id == resetId);
                            await room.SyncAsync(holder, new(room.Code, true, false, 0, Acknowledged: [resetId], RecoveryVersion: 1));
                            Assert.True(await holder.ReportOnlineEventAsync(2, true));
                            Assert.True((await room.SyncAsync(holder, new(room.Code, true, true, 2, RecoveryVersion: 1))).Registration?.Registered);
                        }
                    }
                    return reset.Generation;
                }
                var generation = resetFirst ? await Reset() + 1 : generationRollback ? int.MaxValue - 1 : 23;
                var batch = CreateRoomSwitchBatch(room.Main, policy, bgi.External.ServerEpoch!,
                    (string)Call(vm, "CurrentControlContext")!, manual, generation, quickCommandKey);
                if (!resetDuringHoeing) FinishRoomSwitchBatch(batch);
                if (!resetFirst)
                {
                    // 让重置与开锄、收尾落在可区分的时点，模拟主号不在团购房时留下的指令。
                    await Task.Delay(100);
                    var resetGeneration = await Reset();
                    if (generationRollback) Assert.True(resetGeneration < generation);
                    else Assert.True(resetGeneration > generation);
                }
                if (resetDuringHoeing) FinishRoomSwitchBatch(batch);
                var expectOnline = idleMain || manual && resetFirst;
                string? activeRound = null;
                if (late)
                {
                    async Task Register(SignalRClient peer, string uid)
                    {
                        await room.JoinAsync(peer, uid);
                        await room.SyncAsync(peer, new(room.Code, true, false, 0, Acknowledged: [resetId], RecoveryVersion: 1));
                        Assert.True(await peer.ReportOnlineEventAsync(2, true));
                        var registered = await room.SyncAsync(peer, new(room.Code, true, true, 2, "A", RecoveryVersion: 1));
                        Assert.True(registered.Registration?.Registered, registered.Registration?.BlockedReason);
                    }
                    await Register(leader, leaderUid);
                    await Register(waiting, waitingUid);
                    if (lateScenario is "released" or "liveReset") await Register(third, room.Other);
                    activeRound = (await room.ReadAsync(x)).View!.RoundFor(leaderUid);
                    Assert.NotNull(activeRound);
                }
                string Diagnostics() => vm.RoomSwitchStatus + "\n" + vm.CommandLogsText + "\n" + server.Output;
                // 控制首次准备上线的时序，让实时通知先到，或让轮询落在发送超时与原编号重试之间。
                var gate = lateScenario is "retry" or "liveReset" ? (SemaphoreSlim)typeof(MainViewModel)
                    .GetField("_purchaseGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)! : null;
                if (gate != null) await gate.WaitAsync();
                try
                {
                    Set(vm, "_activeBatch", batch);
                    Call(vm, "CompleteCoordinatedCleanup", batch, true);
                    await WaitAsync(() => config.ActiveRoomProfileId == target.Id && CurrentClient(vm)?.IsControlRoomReady == true, Diagnostics);
                    if (lateScenario == "retry")
                        await WaitAsync(() => vm.CommandLogsText.Contains("保留原直接上线，暂不登记"), Diagnostics);
                    if (lateScenario == "liveReset")
                    {
                        var current = CurrentClient(vm);
                        var pending = Assert.Single((await room.ReadAsync(current)).Instructions, i => i.Id == resetId);
                        var result = await (Task<CommandResult>)Call(vm, "ReceivePurchaseResetAsync", current,
                            Call(vm, "GetPurchaseState", true)!, resetId, "", pending.ResetGeneration!.Value, pending.RequestedAtUtc!.Value)!;
                        Assert.Equal("reset_superseded", result.ErrorCode);
                    }
                }
                finally { gate?.Release(); }
                var client = CurrentClient(vm);
                await client.ReportControlStatusAsync(room.Status(room.Main));
                Task Poll() => (Task)Call(vm, "PollArtifactsPurchaseRoomAsync", client, null!)!;
                var state = (ArtifactsPurchaseLocalState)Call(vm, "GetPurchaseState", true)!;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!deadline.IsCancellationRequested && !(late ? restarts > 0 || room.Member((await room.ReadAsync(x)).View!).Registered == true
                    : expectOnline ? state.Round?.NativeStarted == true : state.IsHandled(resetId)))
                {
                    if (state.ResetRecovery != null) await (Task)Call(vm, "ResumePendingPurchaseResetAsync", state)!;
                    await Poll();
                    await Task.Delay(50);
                }
                if (late)
                {
                    Assert.True(restarts == 0, Diagnostics());
                    await Poll();
                    var view = (await room.ReadAsync(x)).View!;
                    Assert.True(room.Member(view).Registered, Diagnostics());
                    Assert.Equal(activeRound, view.RoundFor(leaderUid));
                    Assert.True(view.Members.Single(m => m.Uid == waitingUid).Registered);
                    if (third.IsControlRoomReady) Assert.True(view.Members.Single(m => m.Uid == room.Other).Registered);
                    Assert.Null(view.RoundFor(room.Main));
                    Assert.Equal(!idleMain, state.IsHandled(resetId));
                    Assert.Null(state.Ticket);
                    Assert.False(state.SendGateClosed);
                    Assert.DoesNotContain((await room.ReadAsync(client)).Instructions, i => i.Id == resetId);
                    var observer = room.CreateAssistant(observer: true);
                    try
                    {
                        Assert.False(observer.QuickPurchaseCommand.CanExecute(room.Main));
                        var remote = await ConnectProductionClientAsync(observer);
                        await (Task)Call(observer, "RefreshAssistantRoomSnapshotAsync", remote)!;
                        await (Task)Call(observer, "RefreshPurchaseMonitorRoomAsync", remote, true)!;
                        Assert.True(observer.Members.Single(m => m.PlayerUid == room.Main).OnlineReady);
                        Assert.True(room.Member((await room.ReadAsync(remote)).View!).Registered);
                        Assert.Null(Call(observer, "GetPurchaseState", false));
                    }
                    finally { await DisposeRecoveryAssistantAsync(observer); }
                    Assert.Equal(0, bgi.Jobs.ManualStarts);
                    Assert.Equal(0, restarts);
                    if (lateScenario == "released")
                    {
                        // 新的单人重置仍应撤销刚登记的主号，不影响正在运行的队友。
                        var fresh = "reset_" + Guid.NewGuid().ToString("N");
                        Assert.Equal(fresh, (await x.ResetCoordinatedBatchAsync(fresh, [room.Main])).ResetId);
                        while (!deadline.IsCancellationRequested && !state.IsHandled(fresh))
                        {
                            await Poll();
                            if (state.ResetRecovery != null) await (Task)Call(vm, "ResumePendingPurchaseResetAsync", state)!;
                            await Task.Delay(50);
                        }
                        Assert.True(state.IsHandled(fresh), Diagnostics());
                        Assert.Equal(1, restarts);
                        Assert.True(state.Revoked);
                        var after = (await room.ReadAsync(x)).View!;
                        Assert.False(room.Member(after).Registered);
                        Assert.Equal(activeRound, after.RoundFor(leaderUid));
                    }
                    return;
                }
                Assert.True(state.IsHandled(resetId) == !idleMain, Diagnostics());
                await Poll();
                Assert.DoesNotContain((await room.ReadAsync(client)).Instructions, i => i.Id == resetId);
                if (expectOnline)
                {
                    Assert.Equal(0, restarts);
                    Assert.True(state.Round is { NativeStarted: true, ManualTakeover: false }, Diagnostics());
                    bgi.AssertPurchaseStart(state.Round!, room);
                    Assert.Equal(state.Round!.Context.RoundId, (await room.ReadAsync(x)).View!.RoundFor(room.Main));
                    if (idleMain)
                    {
                        var replay = await (Task<CommandResult>)Call(vm, "ReceivePurchaseResetAsync", client,
                            state, resetId, "", generation, DateTimeOffset.UtcNow)!;
                        Assert.Equal("reset_unconfirmed", replay.ErrorCode);
                    }
                    else
                    {
                        var replay = await (Task<CommandResult>)Call(vm, "ResetLocalExecutionStateAsync", resetId, "", 0)!;
                        Assert.Equal("reset_superseded", replay.ErrorCode);
                    }
                    await Poll();
                    Assert.Equal(0, restarts);
                    Assert.Equal(1, bgi.Jobs.ManualStarts);
                }
                else
                {
                    Assert.Equal(1, restarts);
                    Assert.True(state.Revoked);
                    Assert.Equal(0, bgi.Pipe.CountOf("ext.task.start"));
                }
            }
            finally { await DisposeRecoveryAssistantAsync(vm, host); }
        });

    private Task RunRoomSwitchAsync(string scenario)
        => RunInIsolatedApplicationAsync(async () =>
        {
            const string self = "100000051";
            const string peer = "100000053";
            const string targetBinding = "目标房联机任务";
            await using var server = await IsolatedCoordinator.StartAsync("direct-online-" + scenario);
            var purchase = scenario.StartsWith("purchase", StringComparison.Ordinal);
            var source = Profile("原房", purchase ? [self, "100000052", "100000054", "100000055"] : [self, "100000052"]);
            var target = Profile("目标房", [self, peer]);
            var config = new AssistConfig { ServerUrl = server.Url, PlayerUid = self, PlayerName = "隔离成员",
                ClientInstanceId = Guid.NewGuid().ToString("N"), BypassSystemProxy = true, DisclaimerAccepted = true,
                RoomProfiles = [source, target], ActiveRoomProfileId = source.Id };
            source.ApplyTo(config);
            var policy = new TaskConflictPolicySettings
            {
                RoomSwitch = Assert.Single(RoomSwitchCompletion.Choices(config, source.Id)) with { DirectOnline = true },
            };
            if (purchase)
            {
                config.BgiPath = Environment.ProcessPath!;
                policy.RoomSwitch = policy.RoomSwitch with { DirectOnline = false, RunAfterSwitch = true };
                policy.SpecifiedTaskType = "onedragon";
                policy.SpecifiedTaskName = "收尾";
                policy.SpecifiedStartMode = "node";
                policy.SpecifiedStartTaskId = "bottle";
                policy.SpecifiedStartTaskName = "只要大瓶";
                policy.SpecifiedConfigRevision = "r1";
            }
            CompletionPolicyFields.Apply(config, policy);

            await using var targetPeer = new SignalRClient();
            await targetPeer.ConnectAsync(server.Url, target.RoomCode, target.Password, peer, "目标房队友", target.TeamUids,
                clientInstanceId: Guid.NewGuid().ToString("N"), bypassSystemProxy: true);
            if (scenario == "lastMember")
            {
                target.OnlineHoeingGroupNames = [targetBinding];
                target.OnlineHoeingGroupTypes = ["group"];
                await targetPeer.ReportControlStatusAsync(new ControlStatus { PlayerUid = peer, BgiStatus = "running",
                    BgiVersion = CoordinatorEntryServerData.BgiVersion, ExpectedHoeingPlayers = 2,
                    OnlineHoeingGroupNames = [targetBinding], OnlineHoeingGroupTypes = ["group"] });
                Assert.True(await targetPeer.ReportRoomChainOnlineAsync(1, CancellationToken.None));
            }
            if (scenario == "wrongPassword") target.Password = "changed-test-password";

            using var process = Process.GetCurrentProcess();
            var wireEpoch = new { processId = process.Id, startTicksUtc = process.StartTime.ToUniversalTime().Ticks };
            long stopTimestamp = 0;
            void Stop() => Interlocked.Exchange(ref stopTimestamp, Stopwatch.GetTimestamp());
            using var bgi = new FinishBgiPeer(targetBinding, "隔离手动任务");
            var busy = 0;
            var switches = 0;
            await using var pipe = new BgiInstancePipeDouble();
            pipe.BodyForTest = (op, data) =>
            {
                if (purchase && op == "ext.config.describe")
                    return (true, null, null, new { bgiEpoch = wireEpoch, configRevision = "r1",
                        tasks = new[] { new { taskId = "first", enabled = true }, new { taskId = "bottle", enabled = true } } });
                if (Volatile.Read(ref busy) == 1 && op is "ext.task.status" or "task.status")
                    return (true, null, null, new { bgiEpoch = wireEpoch, slotOccupied = true, executionIdentityAvailable = false });
                if (op != "ext.execution.manualStopFence") return bgi.Reply(op, data);
                var at = Interlocked.Read(ref stopTimestamp);
                return (true, null, null, new { bgiEpoch = wireEpoch, stopVersion = at == 0 ? 0 : 1,
                    lastManualStopTimestamp = at == 0 ? (long?)null : at, monotonicFrequency = Stopwatch.Frequency });
            };
            var previousExternal = BgiExternalClient.PipeNameOverrideForTest;
            var previousIpc = IpcClient.PipeNameOverrideForTest;
            pipe.Start();
            BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = pipe.PipeName;
            using var external = new BgiExternalClient();
            var vm = new MainViewModel();
            try
            {
                Assert.Equal(BgiExternalLinkState.Ready, await external.StartAsync());
                Set(vm, "_config", config);
                Set(vm, "_configManager", new AssistConfigManager());
                Set(vm, "_reportStatusRunning", 1);
                Set(vm, "_externalClient", external);
                Set(vm, "_commandExecutor", new CommandExecutor(null!, "unused", () => external));
                vm.RoomCode = source.RoomCode;
                await ConnectProductionClientAsync(vm);
                var sourceKey = vm.GetRoomOrchestrationKey(source)!;
                var store = (RoomOrchestrationStateStore)typeof(MainViewModel).GetField("_roomOrchestrationState",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
                vm.AssistantRoomChanged += () =>
                {
                    if (scenario == "stopAfterSwitch") Stop();
                    if (scenario == "accountChanged") config.PlayerUid = peer;
                    if (purchase) { Interlocked.Increment(ref switches); Volatile.Write(ref busy, 1); }
                };

                if (purchase)
                {
                    var root = Path.Combine(AssistantDataDirectory.Root, config.ClientInstanceId);
                    var host = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
                        () => external, null, null, () => (true, null), admissionWired: true, admissionSeams: new() { Occupied = false });
                    host.FlowRuntime.IsRoomIdentityCurrent = vm.IsAssistantRoomIdentityCurrent;
                    Set(vm, "_taskCenterHost", host);
                    Set(vm, "_commandExecutor", new CommandExecutor(null!, config.BgiPath, () => external,
                        roomOrchestrationAdmission: host.AdmitRoomOrchestrationStartAsync));
                    // 用真实原房间颁发的完成指令验证切房，而不是在普通两人房伪造一个团购批次。
                    var completion = await RegisterPurchaseSourceAsync(CurrentClient(vm), source.RoomCode, source.TeamUids, 13);
                    var state = new ArtifactsPurchaseLocalState
                    {
                        Identity = (string)Call(vm, "PurchaseIdentity")!, OnlineGeneration = 13, LastGeneration = 13,
                        Epoch = external.ServerEpoch, StopVersion = 0, Policy = policy, Completion = completion
                    };
                    Set(vm, "_purchaseState", state);
                    await (Task)Call(vm, "ApplyPurchaseCompletionAsync", CurrentClient(vm), state)!;
                    await WaitAsync(() => store.GetTransition(sourceKey)?.Message.Contains("空闲") == true
                        || store.GetTransition(sourceKey)?.PostState is "failed" or "cancelled", Diagnostics);
                    Assert.Equal(target.Id, config.ActiveRoomProfileId);
                    Assert.Equal("pending", store.GetTransition(sourceKey)!.PostState);
                    Assert.Equal(0, bgi.ManualStarts);
                    if (scenario == "purchaseRefresh") Assert.True(await (Task<bool>)Call(vm, "RefreshAsync")!);
                    if (scenario == "purchaseManual") Call(vm, "NoteRoomOrchestrationNewIntent", "测试人工任务接管");
                    if (scenario == "purchaseStop") Stop();
                    Volatile.Write(ref busy, 0);
                    await WaitAsync(() => bgi.ManualRunning || store.GetTransition(sourceKey)?.PostState is "cancelled" or "failed", Diagnostics);
                    var cancelled = scenario is "purchaseStop" or "purchaseManual";
                    if (cancelled) Assert.Equal("cancelled", store.GetTransition(sourceKey)!.PostState);
                    else
                    {
                        Assert.True(bgi.ManualRunning, Diagnostics());
                        var start = Assert.Single(pipe.Received.Where(x => x.Operation == "ext.task.start"));
                        Assert.Equal("bottle", start.Data!.Value.GetProperty("startFromTaskId").GetString());
                        bgi.CompleteManual();
                        await WaitAsync(() => store.GetTransition(sourceKey)?.PostState == "completed", Diagnostics);
                    }
                    Assert.Equal(1, switches);
                    Assert.Equal(cancelled ? 0 : 1, pipe.CountOf("ext.task.start"));
                    return;
                }

                var batch = CreateRoomSwitchBatch(self, policy, external.ServerEpoch!, (string)Call(vm, "CurrentControlContext")!);
                FinishRoomSwitchBatch(batch);
                Set(vm, "_activeBatch", batch);
                Call(vm, "CompleteCoordinatedCleanup", batch, true);
                string Diagnostics() => vm.RoomSwitchStatus + "\n" + store.GetTransition(sourceKey)?.Message + "\n" + server.Output;
                await WaitAsync(() => store.GetTransition(sourceKey)?.PostState is "completed" or "failed" or "cancelled" or "unknown", Diagnostics);
                var transition = store.GetTransition(sourceKey)!;
                var snapshot = (await targetPeer.ReadRoomSnapshotAsync(CancellationToken.None))!;
                var ready = scenario is "ready" or "lastMember";
                Assert.Equal(scenario == "wrongPassword" ? "failed" : "switched", transition.SwitchState);
                Assert.Equal(ready ? "completed" : "cancelled", transition.PostState);
                Assert.Equal(ready, transition.OnlineConfirmed);
                Assert.Equal(scenario == "wrongPassword" ? source.Id : target.Id, config.ActiveRoomProfileId);
                Assert.Equal(scenario == "ready", snapshot.Players!.Any(player => player.PlayerUid == self && player.OnlineReady));
                Assert.False(snapshot.Players!.Single(player => player.PlayerUid == peer).OnlineReady);
                Assert.Null(transition.JobId);
                Assert.Null(transition.RunId);
                Assert.Equal(0, pipe.CountOf("ext.task.start"));
                Assert.Equal(0, pipe.CountOf("task.start"));
                if (!ready) return;
                if (scenario == "lastMember")
                {
                    // The peer stays at registration, so the new room can form a real batch without starting a BGI task.
                    var formed = (await targetPeer.GetCurrentCoordinatedBatchAsync())!;
                    Assert.Equal("online", formed.Source);
                    Assert.Contains(self, formed.ParticipantUids);
                    Assert.Contains(peer, formed.ParticipantUids);
                    await WaitAsync(() => Active(vm)?.IncomingRoomOrchestrationIntentId == transition.IntentId, Diagnostics);
                    Assert.Equal(formed.BatchId, Active(vm)!.BatchId);
                    return;
                }

                var lifecycle = (OnlineIntentLifecycle)typeof(MainViewModel).GetField("_intentLifecycle",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
                var origin = lifecycle.CurrentOrchestrationOrigin!;
                Assert.Equal(transition.IntentId, origin.IntentId);
                Call(vm, "CompleteCoordinatedCleanup", batch, true);
                Assert.Equal(origin, lifecycle.CurrentOrchestrationOrigin);
                Assert.True(await VerifyOnline());
                Stop();
                Assert.False(await VerifyOnline());
                Assert.Null(lifecycle.ArmedOnlineGeneration);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                while ((await targetPeer.ReadRoomSnapshotAsync(timeout.Token))!.Players!.Single(player => player.PlayerUid == self).OnlineReady)
                    await Task.Delay(50, timeout.Token);

                Task<bool> VerifyOnline() => (Task<bool>)Call(vm, "VerifyRoomOrchestrationOnlineReportAsync", origin.Generation, origin.IntentId, CancellationToken.None)!;
            }
            finally
            {
                try
                {
                    if (Active(vm) is { } running)
                    {
                        running.Cancel();
                        if (running.RunTask is { } drive) await drive.WaitAsync(TimeSpan.FromSeconds(30));
                    }
                }
                finally
                {
                    Set(vm, "_disposing", true);
                    StopFixtureTimers(vm);
                    try
                    {
                        if (typeof(MainViewModel).GetField("_taskCenterHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)
                            is TaskCenterHost host) await host.ShutdownAsync();
                        if (CurrentClient(vm) is { } client) await client.DisposeAsync();
                    }
                    finally
                    {
                        BgiExternalClient.PipeNameOverrideForTest = previousExternal;
                        IpcClient.PipeNameOverrideForTest = previousIpc;
                    }
                }
            }

            AssistantRoomProfile Profile(string name, List<string> roster) => new()
            {
                Id = Guid.NewGuid().ToString("N"), Name = name, ServerUrl = server.Url,
                RoomCode = AssistConfig.GenerateLegacyRoomCode(roster), TeamUids = roster,
                Password = "test-room-password", ExpectedHoeingPlayers = 2,
            };
        });

    private static async Task<Mistletoe.Shared.PurchaseInstruction> RegisterPurchaseSourceAsync(
        SignalRClient client, string code, IEnumerable<string> roster, int generation)
    {
        // 原有单轮端正式报批发 B，不需操纵游戏也能走通个人结清及离房授权。
        var result = await client.SyncArtifactsPurchaseAsync(new(code, true, true, generation, "B",
            Settings: new(roster.Skip(1).ToList())));
        Assert.True(result?.IsPurchaseRoom);
        var completion = Assert.Single(result!.Instructions, i => i.Kind == "CompletionAction");
        Assert.Equal(generation, completion.OnlineGeneration);
        return completion;
    }

    private static OnlineHoeingBatch CreateRoomSwitchBatch(string self, TaskConflictPolicySettings policy, BgiEpoch epoch, string context,
        bool manual = false, int generation = 23, string quickCommandKey = "")
    {
        var start = new CoordinatedBatchSnapshot(Guid.NewGuid().ToString("N"), generation, 1, 0, 1, "running", "")
        {
            Protocol = "hoeing.start.v2", ParticipantUids = [self], Source = manual ? "manual" : "online", UseCompletionActions = manual,
            QuickCommandKey = quickCommandKey,
            Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>> { [self] = [new("锄地", "group")] },
        };
        var batch = new OnlineHoeingBatch(start, self, policy) { ExecutionEpoch = epoch, StateContinuationStopVersion = 0, TakenOver = true };
        batch.FreezeControlContext(context);
        return batch;
    }

    private static void FinishRoomSwitchBatch(OnlineHoeingBatch batch)
    {
        var epoch = batch.ExecutionEpoch!;
        var job = Guid.NewGuid().ToString("N");
        var key = CoordinatedBatchLoop.RequestKey(batch.BatchId, batch.SelfUid, 0, 0);
        batch.RecordRoomBindingSuccess(0, 0, job, key, epoch, new() { TaskHandle = job, IdempotencyKey = key,
            Epoch = epoch, Status = "completed", ExecutionExitConfirmed = true,
            HoeingEvidence = new() { Started = 1, Completed = 1, Sealed = true, JobResult = "Ran" } });
        batch.MarkLocalSuccess(epoch);
        batch.RecordRoomReleaseBoundary();
        batch.PolicyTicketReleased = true;
        batch.LocalCleanupConfirmed = true;
        batch.MarkLocalExecutionReleased();
        batch.ObserveRoomCompletionAuthority(batch.Start! with { Phase = "completed", Revision = 2,
            Members = [new(batch.SelfUid, "cleaned", "") { Result = "succeeded" }] });
    }
}
