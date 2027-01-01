using System.Collections.Concurrent;
using System.Diagnostics;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    [Fact]
    public Task CleanRoomSwitchLetsFourthMemberStartInTargetWhileSourcePeerIsCleaning() => RunInIsolatedApplicationAsync(async () =>
    {
        await using var server = await IsolatedCoordinator.StartAsync("clean-switch-four-online");
        string[] targetRoster = ["100000051", "100000052", "100000053", "100000054"];
        string[] sourceRoster = [targetRoster[3], "100000055"];
        var source = AssistConfig.GenerateLegacyRoomCode(sourceRoster.ToList());
        var target = AssistConfig.GenerateLegacyRoomCode(targetRoster.ToList());
        await using var moving = new SignalRClient();
        await using var staying = new SignalRClient();
        await using var first = new SignalRClient();
        await using var second = new SignalRClient();
        await using var third = new SignalRClient();
        await using var fourth = new SignalRClient();
        SignalRClient[] clients = [first, second, third, fourth];
        async Task Join(SignalRClient client, string room, string uid, string[] roster)
        {
            var binding = room == source ? "原房锄地" : "目标房锄地";
            var status = new ControlStatus
            {
                PlayerUid = uid, PlayerName = uid, BgiStatus = "running", BgiVersion = CoordinatorEntryServerData.BgiVersion,
                ConfigGroups = [binding], OnlineHoeingGroupNames = [binding], OnlineHoeingGroupTypes = ["group"],
                ExpectedHoeingPlayers = roster.Length,
            };
            if (client == fourth) client.PrepareRoomSwitch();
            await client.ConnectAsync(server.Url, room, "fixture-password", uid, uid, roster.ToList(),
                clientInstanceId: uid, bypassSystemProxy: true);
            if (client == fourth)
            {
                await client.ConfirmRoomSwitchAsync(status, CancellationToken.None);
                client.CompleteRoomSwitch();
            }
            else await client.ReportControlStatusAsync(status);
        }
        await Join(moving, source, sourceRoster[0], sourceRoster);
        await Join(staying, source, sourceRoster[1], sourceRoster);
        var old = await moving.BeginCoordinatedBatchAsync("prior", sourceRoster, DateTimeOffset.UtcNow.AddMinutes(1));
        Task<CoordinatedBatchSnapshot> Report(SignalRClient client, string stage, string result = "") =>
            client.UpdateCoordinatedBatchAsync(old.Generation, client == moving ? "moving" : "staying", old.BatchId,
                "group", 0, 0, result, CancellationToken.None, stage);
        foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
        {
            await Report(moving, stage);
            await Report(staying, stage);
        }
        await Report(moving, "takeoverConfirmed", "succeeded");
        await Report(staying, "takeoverConfirmed", "succeeded");
        Assert.True((await moving.LeaveControlRoomForSwitchAsync(false, CancellationToken.None)).Busy);
        await Report(moving, "cleaned");
        for (var i = 0; i < 3; i++)
        {
            await Join(clients[i], target, targetRoster[i], targetRoster);
            Assert.True(await clients[i].ReportRoomChainOnlineAsync(1, CancellationToken.None));
        }
        Assert.Null(await first.GetCurrentCoordinatedBatchAsync());
        Assert.True((await moving.LeaveControlRoomForSwitchAsync(false, CancellationToken.None)).Success);
        await Join(fourth, target, targetRoster[3], targetRoster);
        Assert.True(await fourth.ReportRoomChainOnlineAsync(1, CancellationToken.None));
        var next = Assert.IsType<CoordinatedBatchSnapshot>(await first.GetCurrentCoordinatedBatchAsync());
        Assert.Equal("online", next.Source);
        Assert.Equal("registering", next.Phase);
        Assert.Equal(targetRoster.Order(), next.ParticipantUids.Order());
        Assert.All(targetRoster, uid => Assert.Equal("目标房锄地", Assert.Single(next.Bindings[uid]).Name));
        Assert.NotEqual(old.BatchId, next.BatchId);
        Assert.False((await staying.GetCurrentCoordinatedBatchAsync())!.CleanupComplete);
        Assert.True((await Report(staying, "cleaned")).CleanupComplete);
        Assert.True(await fourth.ReportRoomChainOnlineAsync(1, CancellationToken.None));
        Assert.Equal(next.BatchId, (await fourth.GetCurrentCoordinatedBatchAsync())!.BatchId);
        foreach (var stage in new[] { "registered", "prepared", "takeoverConfirmed" })
            for (var i = 0; i < clients.Length; i++)
                await clients[i].UpdateCoordinatedBatchAsync(next.Generation, targetRoster[i], next.BatchId, "group",
                    0, 0, "", CancellationToken.None, stage);
        Assert.Equal("running", (await fourth.GetCurrentCoordinatedBatchAsync())!.Phase);
    });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public Task ConfirmedRoomRegistrationResumesAfterBgiReconnect(bool cancelOnlineBeforeReconnect, bool sameProcess, bool stopChanged)
        => RunRoomRegistrationAsync(cancelOnlineBeforeReconnect, sameProcess, stopChanged, coldStart: false);

    [Fact]
    public Task FourMembersResumeOriginalRegistrationAfterMissingBgiStartsOnce()
        => RunRoomRegistrationAsync(false, false, false, coldStart: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OrdinarySwitchChecksPreviousStopBeforeBindingReplacement(bool stoppedBeforeRestart)
        => RunRoomRegistrationAsync(false, false, false, coldStart: false, stoppedBeforeRestart);

    private Task RunRoomRegistrationAsync(bool cancelOnlineBeforeReconnect, bool sameProcess, bool stopChanged, bool coldStart,
        bool? stoppedBeforeRestart = null)
        => RunInIsolatedApplicationAsync(async () =>
    {
        const string self = "100000081", other = "100000082", group = "联机主体";
        List<string> roster = coldStart ? [self, other, "100000083", "100000084"] : [self, other];
        await using var server = await IsolatedCoordinator.StartAsync("room-online-bgi-restart");
        await using var pipe = new BgiInstancePipeDouble();
        using var bgi = new FinishBgiPeer(group, "其他任务");
        var stopVersion = 0L;
        var stopFenceUnavailable = 0;
        long? previousStop = null;
        using var testProcess = Process.GetCurrentProcess();
        var processStart = testProcess.StartTime.ToUniversalTime().Ticks;
        pipe.BodyForTest = (op, data) =>
        {
            if (op != "ext.execution.manualStopFence") return bgi.Reply(op, data);
            if (Volatile.Read(ref stopFenceUnavailable) != 0) return (false, "temporarily_unavailable", null, null);
            var version = Interlocked.Read(ref stopVersion);
            return (true, null, null, new { bgiEpoch = new { processId = Environment.ProcessId, startTicksUtc = processStart },
                stopVersion = version, lastManualStopTimestamp = version == 0 ? (long?)null : Stopwatch.GetTimestamp(),
                previousPurchaseStopTimestamp = previousStop, previousStopHistoryKnown = true,
                monotonicFrequency = Stopwatch.Frequency });
        };
        pipe.Start();
        var previous = BgiExternalClient.PipeNameOverrideForTest;
        var previousIpc = IpcClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = pipe.PipeName;
        using var external = new BgiExternalClient();
        bool? present = coldStart ? null : true;
        var launches = 0;
        var failLaunch = true;
        using var monitor = new BgiProcessMonitor(Environment.ProcessPath!, launchGuard: (path, _) =>
        {
            Assert.Equal(Environment.ProcessPath, path);
            launches++;
            if (failLaunch) return false;
            present = true;
            return true; // 不执行真实 Process.Start，后续握手使用隔离管道。
        });
        using var oldMailbox = new CancellationTokenSource();
        var config = new AssistConfig { ServerUrl = server.Url, PlayerUid = self, PlayerName = self, TeamUids = roster,
            ControlRoomPassword = "fixture-room-password", ClientInstanceId = Guid.NewGuid().ToString("N"), BgiPath = Environment.ProcessPath!,
            OnlineHoeingGroupNames = [group], OnlineHoeingGroupTypes = ["group"], ExpectedHoeingPlayers = roster.Count,
            DisclaimerAccepted = true, BypassSystemProxy = true };
        var vm = new MainViewModel();
        await using var teammate = new SignalRClient();
        await using var third = new SignalRClient();
        await using var fourth = new SignalRClient();
        using var done = new CancellationTokenSource();
        var peerTasks = new List<Task>();
        MainViewModel? observer = null;
        try
        {
            Assert.Equal(BgiExternalLinkState.Ready, await external.StartAsync());
            var executor = new CommandExecutor(monitor, config.BgiPath, () => external, logger: vm.AddLog);
            executor.BgiRunningProbeOverride = () => true;
            executor.TaskStartBgiPresenceProbeOverride = () => present;
            executor.TaskStartBgiLaunchOverride = () => throw new InvalidOperationException("禁止启动真实进程");
            Set(vm, "_config", config);
            Set(vm, "_processMonitor", monitor);
            Set(vm, "_commandExecutor", executor);
            Set(vm, "_reportStatusRunning", 1);
            vm.RoomCode = "RESTART-" + Guid.NewGuid().ToString("N")[..8];
            var local = await ConnectProductionClientAsync(vm);
            await teammate.ConnectAsync(server.Url, vm.RoomCode, config.ControlRoomPassword, other, other,
                config.TeamUids, clientInstanceId: other, bypassSystemProxy: true);
            ControlStatus Status(string uid) => new() { PlayerUid = uid, PlayerName = uid, BgiStatus = "running",
                BgiVersion = CoordinatorEntryServerData.BgiVersion, ConfigGroups = [group], OnlineHoeingGroupNames = [group],
                OnlineHoeingGroupTypes = ["group"], ExpectedHoeingPlayers = roster.Count };
            await local.ReportControlStatusAsync(Status(self));
            await teammate.ReportControlStatusAsync(Status(other));
            if (coldStart)
            {
                foreach (var (member, uid) in new[] { (third, roster[2]), (fourth, roster[3]) })
                {
                    await member.ConnectAsync(server.Url, vm.RoomCode, config.ControlRoomPassword, uid, uid,
                        roster, clientInstanceId: uid, bypassSystemProxy: true);
                    await member.ReportControlStatusAsync(Status(uid));
                    Assert.True(await member.ReportRoomChainOnlineAsync(1, CancellationToken.None));
                    peerTasks.Add(new ControlledPeer(member, uid, false).RunAsync(done.Token));
                }
            }
            var replacement = external.ServerEpoch!;
            // Represent the exited process by the same PID with an earlier start time. The replacement
            // must pass the real OS process binding and read its own stop version through the pipe.
            var original = sameProcess ? replacement : new BgiEpoch { ProcessId = replacement.ProcessId, StartTicksUtc = replacement.StartTicksUtc - 1 };
            var originalStopVersion = sameProcess || stoppedBeforeRestart == true ? 0L : 7L;
            var originalReads = 0;
            var origin = new OnlineIntentLifecycle.RoomChainOrigin(local.DesktopControlContext, original, originalStopVersion,
                ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (sameProcess && Interlocked.Increment(ref originalReads) > 1)
                        throw new TimeoutException("模拟登记成功后原 IPC 暂不可读");
                    return Task.CompletedTask;
                }, oldMailbox.Token);
            if (stoppedBeforeRestart is null)
                Assert.True(await (Task<bool>)Call(vm, "ReportAssistantRoomChainOnlineAsync", origin, oldMailbox.Token, !sameProcess)!);
            else
            {
                // 模拟已登记的旧进程。替换进程的真实身份由当前管道核对，旧 PID 的启动标记已不同。
                Call(vm, "LoadOrdinaryOnlineRecord");
                var life = (OnlineIntentLifecycle)typeof(MainViewModel).GetField("_intentLifecycle",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(vm)!;
                var now = Stopwatch.GetTimestamp();
                var request = (OrdinaryOnlineOrigin)Call(vm, "CaptureOrdinaryOnlineOrigin", false, DateTime.UtcNow,
                    now, original, originalStopVersion, null!)!;
                origin.PendingRegistration = new(self, config.BgiPath, (string)Call(vm, "CurrentControlContext")!, true);
                var gen = life.RaiseLocalIntent("command", null, null, roomChain: origin,
                    ordinary: request with { RoomSwitchBgiPath = config.BgiPath });
                var pending = life.ReadOrdinaryPending()!;
                var access = await local.ReadPurchaseRoomAccessAsync(done.Token);
                var receipt = await local.ReadRecoverableOnlineStateAsync(gen, done.Token);
                Assert.Equal("not_seen", receipt.State);
                Assert.True(await local.ReportOnlineEventAsync(gen, true, beforeWriting: () => life.TryMarkOrdinaryDispatch(
                    pending, local.DesktopControlContext, access.RoomInstanceId, receipt.ServerEpoch, false, false), intentTimestamp: now));
                life.NoteReportDelivered(gen);
                if (stoppedBeforeRestart == true) previousStop = Stopwatch.GetTimestamp();
            }
            oldMailbox.Cancel();
            var peer = new ControlledPeer(teammate, other, false);
            peerTasks.Add(peer.RunAsync(done.Token));
            Assert.True(await teammate.ReportRoomChainOnlineAsync(1, CancellationToken.None));
            var start = (await teammate.GetCurrentCoordinatedBatchAsync())!;
            string Diagnostics() => string.Join("\n", vm.CommandLogs.Take(15)) + "\n" + server.Output;
            await (Task)Call(vm, "OnCoordinatedBatchStartAsync", start)!;
            Assert.Null(Active(vm)); // Replacement still disconnected; retain the original registration.
            Assert.Equal("registering", (await teammate.GetCurrentCoordinatedBatchAsync())!.Phase);
            Assert.Equal(0, launches); // 枚举未知或已有进程时，只等重连。
            if (coldStart)
            {
                await WaitAsync(() => peer.Last?.Members.Count(m => m.Stage == "registered") == 3, Diagnostics);
                Assert.Equal(self, Assert.Single(peer.Last!.Members.Where(m => m.Stage == "pending")).Uid);
                Task ReplayStart(CoordinatedBatchSnapshot snapshot) => (Task)Call(vm, "OnCoordinatedBatchStartAsync", snapshot)!;
                observer = new MainViewModel { RoomCode = vm.RoomCode };
                Set(observer, "_config", new AssistConfig
                {
                    ServerUrl = server.Url, PlayerUid = self, PlayerName = "同 UID 监控端", ObserverMode = true,
                    TeamUids = roster, ControlRoomPassword = config.ControlRoomPassword, BypassSystemProxy = true,
                    ClientInstanceId = Guid.NewGuid().ToString("N"), DisclaimerAccepted = true
                });
                await (Task)Call(observer, "OnCoordinatedBatchStartAsync", start)!;
                Assert.Null(Active(observer));
                var remote = await ConnectProductionClientAsync(observer);
                Assert.Equal("registering", (await remote.GetCurrentCoordinatedBatchAsync())!.Phase);
                Assert.Null(Active(observer));
                present = false;
                await ReplayStart(start with { BatchId = "stale-batch" });
                monitor.HoldAutomaticRestartForUserStop();
                await ReplayStart(start);
                Assert.Equal(0, launches);
                monitor.ResumeAutomaticRestartForUserStart();
                await ReplayStart(start);
                Assert.Equal(1, launches);
                Assert.Contains(vm.CommandLogs, line => line.Contains("启动 BGI 失败") && line.Contains(start.BatchId));
                failLaunch = false;
                await Task.WhenAll(ReplayStart(start), ReplayStart(start));
                Assert.Equal(2, launches); // 一次失败，一次成功，重复通知不再启动。
                Assert.Null(Active(vm));
                Assert.Equal(0, bgi.CooperativeStarts);
                Assert.Equal("registering", (await teammate.GetCurrentCoordinatedBatchAsync())!.Phase);
            }
            if (cancelOnlineBeforeReconnect) await (Task)Call(vm, "ClearLocalOnline", false)!;
            if (stopChanged) Interlocked.Increment(ref stopVersion);
            Set(vm, "_externalClient", external);
            if (sameProcess && !cancelOnlineBeforeReconnect && !stopChanged)
            {
                Volatile.Write(ref stopFenceUnavailable, 1);
                await (Task)Call(vm, "OnCoordinatedBatchStartAsync", start)!;
                Assert.Null(Active(vm));
                Assert.Equal("registering", (await teammate.GetCurrentCoordinatedBatchAsync())!.Phase);
                Volatile.Write(ref stopFenceUnavailable, 0);
            }
            Call(vm, "RetryPendingCoordinatedCleanupAfterConnection"); // Fetch and replay the server's original batch.
            if (cancelOnlineBeforeReconnect || stopChanged || stoppedBeforeRestart == true)
            {
                await WaitAsync(() => peer.Last?.Phase == "aborted", Diagnostics);
                Assert.Null(Active(vm));
                Assert.Equal(0, bgi.CooperativeStarts);
                return;
            }
            await WaitAsync(() => bgi.CooperativeStarts == 1 && Active(vm)?.Phase == "running", Diagnostics);
            var batch = Active(vm)!;
            Assert.Equal(start.BatchId, batch.BatchId);
            Assert.True(CoordinatedBatchLoop.SameEpoch(replacement, batch.ExecutionEpoch));
            Assert.Equal(0L, batch.StateContinuationStopVersion);
            await (Task)Call(vm, "OnCoordinatedBatchStartAsync", start)!;
            Assert.Same(batch, Active(vm));
            Assert.Equal(1, bgi.CooperativeStarts);
            if (observer is not null)
            {
                var remote = CurrentClient(observer);
                var running = (await remote.GetCurrentCoordinatedBatchAsync())!;
                Assert.Equal(start.BatchId, running.BatchId);
                Assert.Equal("running", running.Phase);
                Assert.Null(Active(observer));
                observer.RoomCode += "-other";
                remote.RetireForReplacement();
                await remote.DisposeAsync();
                var otherRoom = await ConnectProductionClientAsync(observer);
                Assert.Null(await otherRoom.GetCurrentCoordinatedBatchAsync());
                Assert.Same(batch, Active(vm));
                Assert.Equal(2, launches);
            }
            bgi.CompleteCooperative();
            await WaitAsync(() => Active(vm) is null, Diagnostics);
        }
        finally
        {
            done.Cancel();
            try { await Task.WhenAll(peerTasks); } catch (OperationCanceledException) { }
            if (observer is not null)
            {
                Set(observer, "_disposing", true);
                StopFixtureTimers(observer);
                if (CurrentClient(observer) is { } remote) await remote.DisposeAsync();
            }
            Set(vm, "_disposing", true);
            StopFixtureTimers(vm);
            if (CurrentClient(vm) is { } local) await local.DisposeAsync();
            BgiExternalClient.PipeNameOverrideForTest = previous;
            IpcClient.PipeNameOverrideForTest = previousIpc;
        }
    });

    [Theory]
    [InlineData("refresh")]
    [InlineData("reconnect")]
    [InlineData("clear")]
    [InlineData("clear-during-recovery")]
    [InlineData("stop")]
    [InlineData("switch")]
    public Task BgiSwitchOnlineKeepsOriginalRegistrationWhileWaitingForFour(string scenario) => RunInIsolatedApplicationAsync(async () =>
    {
        const string group = "联机主体";
        List<string> roster = ["100000091", "100000092", "100000093", "100000094"];
        var self = roster[0];
        await using var server = await IsolatedCoordinator.StartAsync("waiting-" + scenario);
        await using var pipe = new BgiInstancePipeDouble();
        using var bgi = new FinishBgiPeer(group, "采集") { RoomMailbox = true };
        using var monitor = new BgiProcessMonitor(Environment.ProcessPath!);
        using var done = new CancellationTokenSource();
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkingStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCheck = new ManualResetEventSlim();
        var holdCheck = 0;
        long stopVersion = 0;
        var profile = new AssistantRoomProfile
        {
            Id = Guid.NewGuid().ToString("N"), Name = "联机锄地", ServerUrl = server.Url,
            RoomCode = AssistConfig.GenerateLegacyRoomCode(roster), Password = "waiting-room-password",
            TeamUids = roster, ExpectedHoeingPlayers = 4, OnlineHoeingGroupNames = [group], OnlineHoeingGroupTypes = ["group"]
        };
        var other = new AssistantRoomProfile
        {
            Id = Guid.NewGuid().ToString("N"), Name = "另一房", ServerUrl = server.Url,
            RoomCode = AssistConfig.GenerateLegacyRoomCode([self, "100000095"]), Password = profile.Password,
            TeamUids = [self, "100000095"], ExpectedHoeingPlayers = 2
        };
        var signal = new { id = Guid.NewGuid().ToString("N"), runId = Guid.NewGuid().ToString("N"),
            kind = "switchOnline", targetRoomName = profile.Name, stopVersion = 0L };
        pipe.BodyForTest = (op, data) =>
        {
            if (op == "ext.roomAction.peek") return (true, null, null, new { signal = ack.Task.IsCompleted ? null : signal });
            if (op == "ext.roomAction.ack")
            {
                ack.TrySetResult(data!.Value.GetProperty("accepted").GetBoolean());
                return (true, null, null, new { confirmed = true });
            }
            if (op == "ext.execution.manualStopFence" && Interlocked.Exchange(ref holdCheck, 0) == 1)
            {
                checkingStop.TrySetResult();
                releaseCheck.Wait(TimeSpan.FromSeconds(5));
            }
            if (op == "ext.execution.manualStopFence" && Interlocked.Read(ref stopVersion) != 0)
                return (true, null, null, new { bgiEpoch = new { processId = Environment.ProcessId,
                    startTicksUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks },
                    stopVersion = 1L, lastManualStopTimestamp = Stopwatch.GetTimestamp(), monotonicFrequency = Stopwatch.Frequency });
            return bgi.Reply(op, data);
        };
        pipe.Start();
        var previous = BgiExternalClient.PipeNameOverrideForTest;
        var previousIpc = IpcClient.PipeNameOverrideForTest;
        BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = pipe.PipeName;
        using var external = new BgiExternalClient();
        var vm = new MainViewModel();
        var observer = new MainViewModel();
        await using var second = new SignalRClient();
        await using var third = new SignalRClient();
        await using var fourth = new SignalRClient();
        SignalRClient[] teammates = [second, third, fourth];
        var peers = teammates.Select((client, i) => new ControlledPeer(client, roster[i + 1], false)).ToArray();
        Task[] peerTasks = [];
        string Info() => Diagnostics(vm, bgi, peers, server);
        bool Ready(MainViewModel view) => view.Members.Any(m => m.PlayerUid == self && m.OnlineReady);
        ControlStatus Status(string uid) => new()
        {
            PlayerUid = uid, PlayerName = uid, BgiStatus = "running", BgiVersion = CoordinatorEntryServerData.BgiVersion,
            ConfigGroups = [group, "采集"], OnlineHoeingGroupNames = [group], OnlineHoeingGroupTypes = ["group"],
            ExpectedHoeingPlayers = 4, HoeingCompletionAction = new("stop", "group", "", 0)
        };
        try
        {
            Assert.Equal(BgiExternalLinkState.Ready, await external.StartAsync());
            // 既覆盖同房上线，也从另一个房间实际切入目标房间再恢复。
            var source = scenario == "reconnect" ? other : profile;
            var config = new AssistConfig { PlayerUid = self, PlayerName = self, ClientInstanceId = Guid.NewGuid().ToString("N"),
                BgiPath = Environment.ProcessPath!, RoomProfiles = [profile, other], ActiveRoomProfileId = source.Id,
                BypassSystemProxy = true, DisclaimerAccepted = true };
            source.ApplyTo(config);
            var executor = new CommandExecutor(monitor, config.BgiPath, () => external, logger: vm.AddLog);
            executor.BgiRunningProbeOverride = () => true;
            executor.TaskStartBgiPresenceProbeOverride = () => true;
            executor.TaskStartBgiLaunchOverride = () => throw new InvalidOperationException("禁止启动真实进程");
            executor.StopProcessOverrideForTest = _ => throw new InvalidOperationException("禁止停止真实进程");
            Set(vm, "_config", config);
            Set(vm, "_configManager", new AssistConfigManager());
            Set(vm, "_externalClient", external);
            Set(vm, "_processMonitor", monitor);
            Set(vm, "_commandExecutor", executor);
            vm.RoomCode = source.RoomCode;
            Call(vm, "LoadOrdinaryOnlineRecord");
            var lifecycle = (OnlineIntentLifecycle)typeof(MainViewModel).GetField("_intentLifecycle",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(vm)!;
            var local = await ConnectProductionClientAsync(vm);
            await local.ReportControlStatusAsync(Status(self));
            Set(observer, "_config", new AssistConfig { ServerUrl = server.Url, PlayerUid = self, PlayerName = "监控端",
                TeamUids = roster, ControlRoomPassword = profile.Password, ClientInstanceId = Guid.NewGuid().ToString("N"),
                ObserverMode = true, BypassSystemProxy = true, DisclaimerAccepted = true });
            observer.RoomCode = profile.RoomCode;
            Assert.False(Ready(observer));
            await ConnectProductionClientAsync(observer);
            for (var i = 0; i < teammates.Length; i++)
            {
                var uid = roster[i + 1];
                await teammates[i].ConnectAsync(server.Url, profile.RoomCode, profile.Password, uid, uid, roster,
                    clientInstanceId: uid, bypassSystemProxy: true);
                await teammates[i].ReportControlStatusAsync(Status(uid));
            }
            Call(vm, "StartBgiRoomMailbox", external);
            Assert.True(await ack.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            await WaitAsync(() => Ready(vm) && Ready(observer) && lifecycle.ReadOrdinaryPending()?.Phase == OrdinaryOnlinePhase.Registered, Info);
            Assert.Equal(profile.RoomCode, vm.RoomCode);
            Assert.Equal(profile.Id, config.ActiveRoomProfileId);
            if (source != profile) Assert.NotSame(local, CurrentClient(vm));
            local = CurrentClient(vm);
            await local.ReportControlStatusAsync(Status(self));
            var original = lifecycle.ReadOrdinaryPending()!;
            Assert.NotNull(original.DispatchServerEpoch);
            Assert.NotNull(original.RoomInstanceId);
            Assert.Null(await second.GetCurrentCoordinatedBatchAsync());
            Assert.Equal(0, bgi.CooperativeStarts);
            if (scenario == "refresh")
            {
                for (var i = 0; i < 5; i++)
                {
                    var previousConnection = CurrentClient(vm).DesktopControlContext;
                    Assert.True(await (Task<bool>)Call(vm, "RefreshAsync")!);
                    Assert.NotEqual(previousConnection, CurrentClient(vm).DesktopControlContext);
                }
            }
            else
            {
                await local.DisposeAsync();
                await WaitAsync(() => !Ready(observer), Info);
                if (scenario == "clear") await (Task)Call(vm, "ClearLocalOnline", false)!;
                if (scenario == "stop") Interlocked.Increment(ref stopVersion);
                if (scenario == "clear-during-recovery") Volatile.Write(ref holdCheck, 1);
                await ConnectProductionClientAsync(vm);
                if (scenario == "clear-during-recovery")
                {
                    await checkingStop.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    var clearing = (Task)Call(vm, "ClearLocalOnline", false)!;
                    Assert.Null(lifecycle.ReadOrdinaryPending());
                    releaseCheck.Set();
                    await clearing;
                }
            }
            if (scenario is "clear" or "stop" or "clear-during-recovery")
            {
                await WaitAsync(() => lifecycle.ReadOrdinaryPending() is null, Info);
                using var withdrawal = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while ((await CurrentClient(vm).ReadRecoverableOnlineStateAsync(original.Generation, withdrawal.Token)).State != "withdrawn")
                {
                    await (Task)Call(vm, "ResumeOrdinaryOnlineAsync")!;
                    await Task.Delay(80, withdrawal.Token);
                }
                Assert.False(Ready(vm));
                Assert.False(Ready(observer));
                Assert.Equal(0, bgi.CooperativeStarts);
                Assert.Null(await second.GetCurrentCoordinatedBatchAsync());
                return;
            }
            await WaitAsync(() => Ready(vm) && Ready(observer) && lifecycle.ReadOrdinaryPending()?.DispatchConnection
                == CurrentClient(vm).DesktopControlContext, Info);
            Assert.Equal(original.Id, lifecycle.ReadOrdinaryPending()!.Id);
            Assert.Equal(original.Generation, lifecycle.ArmedOnlineGeneration);
            Assert.Equal("pending", (await CurrentClient(vm).ReadRecoverableOnlineStateAsync(original.Generation, done.Token)).State);
            Assert.Equal(1, pipe.CountOf("ext.roomAction.ack"));
            if (scenario == "switch")
            {
                Assert.True((await vm.SwitchAssistantRoomForFlowAsync(other.Id, null, done.Token)).Success);
                await WaitAsync(() => !Ready(observer), Info);
                Assert.Null(lifecycle.ReadOrdinaryPending());
                Assert.Equal(other.RoomCode, vm.RoomCode);
                Assert.False(Ready(vm));
                Assert.Equal(0, bgi.CooperativeStarts);
                return;
            }
            peerTasks = peers.Select(p => p.RunAsync(done.Token)).ToArray();
            foreach (var teammate in teammates) Assert.True(await teammate.ReportRoomChainOnlineAsync(1, done.Token));
            await WaitAsync(() => bgi.CooperativeStarts == 1 && Active(vm)?.Phase == "running" && peers.All(p => p.Last?.Phase == "running"), Info);
            var batch = (await second.GetCurrentCoordinatedBatchAsync())!;
            Assert.Equal(original.Generation, batch.IntentGenerations[self]);
            Assert.Equal(batch.BatchId, Active(vm)!.BatchId);
            Assert.Null(Active(observer));
            await (Task)Call(vm, "ResumeOrdinaryOnlineAsync")!;
            Assert.Equal(1, bgi.CooperativeStarts);
            bgi.CompleteCooperative();
            await WaitAsync(() => Active(vm) is null && peers.All(p => p.Last?.CleanupComplete == true), Info);
            var finished = (await second.GetCurrentCoordinatedBatchAsync())!;
            Assert.Equal(batch.BatchId, finished.BatchId);
            Assert.Equal("completed", finished.Phase);
            Assert.Equal(1, bgi.CooperativeStarts);
        }
        finally
        {
            releaseCheck.Set();
            done.Cancel();
            Call(vm, "StopBgiRoomMailbox");
            foreach (var view in new[] { vm, observer })
            {
                Set(view, "_disposing", true);
                StopFixtureTimers(view);
                if (CurrentClient(view) is { } current) await current.DisposeAsync();
            }
            BgiExternalClient.PipeNameOverrideForTest = previous;
            IpcClient.PipeNameOverrideForTest = previousIpc;
            try { await Task.WhenAll(peerTasks); } catch (OperationCanceledException) { }
        }
    });

    [Fact]
    public Task BgiMailboxRetainsSwitchUntilCleanupAndHonorsStop() => RunInIsolatedApplicationAsync(async () =>
    {
        const string self = "100000041";
        var source = Profile("原房", [self, "100000042"]);
        var target = Profile("目标房", [self, "100000043"]);
        await using var server = await IsolatedCoordinator.StartAsync("bgi-priority-switch");
        await using var pipe = new BgiInstancePipeDouble { StateContinuationForTest = true, RoomMailboxForTest = true };
        var previousPipe = BgiExternalClient.PipeNameOverrideForTest;
        var previousLegacyPipe = IpcClient.PipeNameOverrideForTest;
        object? offered = null;
        var replies = new ConcurrentDictionary<string, bool>();
        long stopVersion = 0;
        var startObserved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelObserved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExit = false;
        var job = Guid.NewGuid().ToString("N");
        var epoch = new { processId = Environment.ProcessId, startTicksUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks };
        pipe.DropReplyForOperation = "ext.task.start";
        pipe.BodyForTest = (op, data) =>
        {
            if (op == "ext.roomAction.peek") return (true, null, null, new { signal = Volatile.Read(ref offered) });
            if (op == "ext.roomAction.ack")
            {
                var id = data!.Value.GetProperty("id").GetString()!;
                if (replies.TryAdd(id, data.Value.GetProperty("accepted").GetBoolean()) && replies.Count == 1)
                    Thread.Sleep(2300); // BGI has consumed the signal, but its first ACK reply misses the IPC deadline.
                return (true, null, null, new { confirmed = true });
            }
            if (op == "ext.execution.manualStopFence")
            {
                var version = Interlocked.Read(ref stopVersion);
                return (true, null, null, new { bgiEpoch = epoch, stopVersion = version,
                    lastManualStopTimestamp = version == 0 ? (long?)null : Stopwatch.GetTimestamp(), monotonicFrequency = Stopwatch.Frequency });
            }
            if (op == "ext.task.status") return (true, null, null, new { bgiEpoch = epoch, slotOccupied = false, executionIdentityAvailable = false });
            if (op == "ext.config.describe") return (true, null, null, new { bgiEpoch = epoch, configRevision = "1", tasks = new[] { new { enabled = true } } });
            if (op == "ext.task.start")
            {
                startObserved.TrySetResult(data!.Value.GetProperty("idempotencyKey").GetString()!);
                return (true, null, null, new { status = "queued", taskHandle = job }); // BGI accepts; the pipe drops only the reply.
            }
            if (op == "ext.task.queueStatus" && startObserved.Task.IsCompletedSuccessfully)
                return (true, null, null, new { idempotencyKey = startObserved.Task.Result, taskHandle = job, bgiEpoch = epoch,
                    status = Volatile.Read(ref allowExit) ? "queueCancelled" : "running", executionExitConfirmed = Volatile.Read(ref allowExit) });
            if (op == "ext.task.cancel")
            {
                cancelObserved.TrySetResult(data!.Value.GetProperty("taskHandle").GetString()!);
                return (true, null, null, new { status = "stop_requested" });
            }
            if (op == "ext.job.status" && startObserved.Task.IsCompletedSuccessfully) return (true, null, null,
                new { status = "cancelled", bgiEpoch = epoch, job = new { jobId = job, idempotencyKey = startObserved.Task.Result,
                    state = "cancelled", exitConfirmed = Volatile.Read(ref allowExit) } });
            if (op == "ext.task.acknowledge") return (Volatile.Read(ref allowExit), null, null, new { });
            return null;
        };
        pipe.Start();
        BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = pipe.PipeName;
        using var external = new BgiExternalClient();
        var vm = new MainViewModel();
        try
        {
            Assert.Equal(BgiExternalLinkState.Ready, await external.StartAsync());
            var config = new AssistConfig { ServerUrl = server.Url, PlayerUid = self, PlayerName = "隔离成员", BgiPath = Environment.ProcessPath!,
                ClientInstanceId = Guid.NewGuid().ToString("N"), BypassSystemProxy = true, DisclaimerAccepted = true,
                RoomProfiles = [source, target], ActiveRoomProfileId = source.Id };
            source.ServerUrl = target.ServerUrl = server.Url;
            source.ApplyTo(config);
            Set(vm, "_config", config);
            Set(vm, "_configManager", new AssistConfigManager());
            Set(vm, "_reportStatusRunning", 1);
            Set(vm, "_externalClient", external);
            vm.RoomCode = source.RoomCode;
            await ConnectProductionClientAsync(vm);
            var batch = new OnlineHoeingBatch(new("isolated-prior-batch", 31, 0, 0, 1, "completed", "")
            {
                Protocol = "hoeing.start.v2", StateContinuation = true, ParticipantUids = [self],
                Bindings = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>> { [self] = [new("锄地", "group")] }
            }, self, new() { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "group", SpecifiedTaskName = "采集CD" })
            {
                ExecutionEpoch = external.ServerEpoch, StateContinuationEnabled = true, StateContinuationStopVersion = 0,
                TakenOver = true, PolicyTicketReleased = true, CoordinatedSucceeded = true,
            };
            batch.MarkLocalSuccess(external.ServerEpoch!);
            batch.FreezeControlContext((string)Call(vm, "CurrentControlContext")!);
            Set(vm, "_commandExecutor", new CommandExecutor(null!, "unused", () => external));
            Set(vm, "_activeBatch", batch);
            batch.RunTask = (Task)Call(vm, "ApplyPolicyTeardownOnceAsync", batch, "锄地", false, null!)!;
            Assert.Equal(batch.PolicyRequestKey, await startObserved.Task.WaitAsync(TimeSpan.FromSeconds(8)));
            Assert.Null(batch.PolicyExecution);
            Call(vm, "StartBgiRoomMailbox", external);
            Assert.True(await Offer("first", "switchOnline", target.Name));
            Assert.Equal(job, await cancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.RunTask.WaitAsync(TimeSpan.FromSeconds(5)));
            // BGI has received the exact cancel, but still cannot confirm that its worker exited.
            await Task.Delay(TimeSpan.FromSeconds(46));
            Assert.Equal(source.RoomCode, vm.RoomCode);
            Assert.Contains("确认后自动继续", vm.RoomSwitchStatus);
            Assert.False(batch.LocalCleanupConfirmed);
            Volatile.Write(ref allowExit, true);
            await WaitAsync(() => vm.CommandLogs.Any(line => line.Contains($"已确认在房间 {target.RoomCode} 上线")), Diagnostics);
            var snapshot = await CurrentClient(vm).ReadRoomSnapshotAsync(CancellationToken.None);
            Assert.True(snapshot!.Players!.Single(member => member.PlayerUid == self).OnlineReady);
            Assert.True(batch.LocalCleanupConfirmed);
            Assert.Equal(1, pipe.CountOf("ext.task.start"));
            Assert.Equal(0, pipe.CountOf("ext.task.stop"));
            Assert.True(pipe.CountOf("ext.roomAction.ack") >= 2);
            Assert.Single(vm.CommandLogs.Where(line => line.Contains($"已确认在房间 {target.RoomCode} 上线")));
            Assert.Equal(target.Id, config.ActiveRoomProfileId);

            // A user stop revokes a queued return. The same failed run must get a negative receipt.
            Set(vm, "_ordinaryStopInProgress", 1);
            Assert.True(await Offer("return", "switch", source.Name));
            await WaitAsync(() => vm.RoomSwitchStatus.Contains("确认后自动继续"), Diagnostics);
            Interlocked.Increment(ref stopVersion);
            await WaitAsync(() => vm.RoomSwitchStatus.Contains("已停止"), Diagnostics);
            Set(vm, "_ordinaryStopInProgress", 0);
            Assert.True(await Offer("other-run", "switch", "不存在的目标"));
            await WaitAsync(() => vm.RoomSwitchStatus.Contains("找不到唯一的目标房间"), Diagnostics);
            Assert.False(await Offer("return", "switch", source.Name));
            Assert.Equal(target.RoomCode, vm.RoomCode);

            // The online registration predates F11. A later teammate can form the server batch,
            // but its matching generation must not authorize this BGI to run after the stop.
            await using var teammate = new SignalRClient();
            var peerUid = target.TeamUids.Single(uid => uid != self);
            await teammate.ConnectAsync(server.Url, target.RoomCode, target.Password, peerUid, peerUid,
                target.TeamUids, clientInstanceId: peerUid, bypassSystemProxy: true);
            foreach (var (member, uid) in new[] { (CurrentClient(vm), self), (teammate, peerUid) })
                await member.ReportControlStatusAsync(new ControlStatus { PlayerUid = uid, BgiStatus = "running",
                    BgiVersion = CoordinatorEntryServerData.BgiVersion, ExpectedHoeingPlayers = 2,
                    OnlineHoeingGroupNames = ["目标绑定"], OnlineHoeingGroupTypes = ["group"] });
            Assert.True(await teammate.ReportRoomChainOnlineAsync(1, CancellationToken.None));
            using var rejectedBy = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            CoordinatedBatchSnapshot? rejected;
            while ((rejected = await teammate.GetCurrentCoordinatedBatchAsync(rejectedBy.Token))?.Phase != "aborted")
                await Task.Delay(100, rejectedBy.Token);
            Assert.Contains("原切房上线的连接或停止授权已变化", rejected.Reason);
            Assert.Equal(1, pipe.CountOf("ext.task.start"));
        }
        finally
        {
            Set(vm, "_disposing", true);
            Call(vm, "StopBgiRoomMailbox");
            StopFixtureTimers(vm);
            if (CurrentClient(vm) is { } client) await client.DisposeAsync();
            BgiExternalClient.PipeNameOverrideForTest = previousPipe;
            IpcClient.PipeNameOverrideForTest = previousLegacyPipe;
        }

        string Diagnostics() => vm.RoomSwitchStatus + "\n" + string.Join("\n", vm.CommandLogs.Take(12)) + "\n" + server.Output;
        async Task<bool> Offer(string runId, string kind, string name)
        {
            var id = Guid.NewGuid().ToString("N");
            Volatile.Write(ref offered, new { id, runId, kind, targetRoomName = name, stopVersion = Interlocked.Read(ref stopVersion) });
            await WaitAsync(() => replies.ContainsKey(id), Diagnostics);
            return replies[id];
        }
        static AssistantRoomProfile Profile(string name, List<string> roster) => new()
        {
            Id = Guid.NewGuid().ToString("N"), Name = name, RoomCode = AssistConfig.GenerateLegacyRoomCode(roster),
            TeamUids = roster, Password = "test-room-password", ExpectedHoeingPlayers = 2,
        };
    });
}
