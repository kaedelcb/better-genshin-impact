using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    private const string PurchaseGroup = "隔离团购组";
    private const string SideGroup = "候场时人工指定的普通组";

    // 旧端通过真实网关留下离线重置和取消记录。新助手只接收一次 BGI 边沿，
    // 期间特意让第三个小号离线，把改选项、停止和正式派工分开观察。
    [Theory]
    [InlineData(0, false, true)]
    [InlineData(1, false, true)]
    [InlineData(5, false, true)]
    [InlineData(1, true, true)]
    [InlineData(0, false, false)]
    public Task PurchaseRecoveryAfterOfflineResetAndCancelledRound(int manualClicks, bool stopWhileWaiting, bool nativeCompleted)
        => ExercisePurchaseRecoveryAsync(manualClicks, stopWhileWaiting, nativeCompleted, false);

    [Fact]
    public Task PurchaseRecoveryManualSideWorkKeepsQueueAndDefersOnlyUntilItsRealExit()
        => ExercisePurchaseRecoveryAsync(1, false, true, true);

    private Task ExercisePurchaseRecoveryAsync(int manualClicks, bool stopWhileWaiting, bool nativeCompleted, bool sideWork)
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync($"purchase-recovery-{manualClicks}-{stopWhileWaiting}-{nativeCompleted}");
            var room = new RecoveryRoom(server.Url);
            await using var x = new SignalRClient();
            await using var y = new SignalRClient();
            await room.JoinAsync(x, room.Holders[0]);
            await room.JoinAsync(y, room.Holders[1]);
            var first = await room.CancelLegacyRoundAsync(x, y);
            await room.WaitForDisconnectAsync(x, room.Holders[2]);
            await room.WaitForDisconnectAsync(x, room.Main);

            await using var bgi = new RecoveryBgi(executor: true);
            var vm = room.CreateAssistant(observer: false);
            var config = vm.Config!;
            var root = Path.Combine(AssistantDataDirectory.Root, config.ClientInstanceId);
            var host = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
                () => bgi.External, null, null, () => (true, null), admissionWired: true, admissionSeams: new() { Occupied = false });
            using var monitor = new BgiProcessMonitor(config.BgiPath, launchGuard: (_, _) => throw new InvalidOperationException("禁止启动实际进程"));
            try
            {
                await bgi.StartAsync();
                Set(vm, "_externalClient", bgi.External);
                Set(vm, "_taskCenterHost", host);
                Set(vm, "_commandExecutor", new CommandExecutor(monitor, config.BgiPath, () => bgi.External, logger: vm.AddLog)
                {
                    BgiRunningProbeOverride = () => true, TaskStartBgiPresenceProbeOverride = () => true,
                    TaskStartBgiLaunchOverride = () => throw new InvalidOperationException("禁止启动实际进程"),
                    StopProcessOverrideForTest = _ => throw new InvalidOperationException("禁止停止实际进程"),
                    ResetProcessOverrideForTest = () => throw new InvalidOperationException("不应重复执行已确认的离线重置")
                });
                var local = await ConnectProductionClientAsync(vm);
                await local.ReportControlStatusAsync(room.Status(room.Main));
                Task Poll() => (Task)Call(vm, "PollArtifactsPurchaseRoomAsync", local, null!)!;
                string Diagnostics() => vm.CommandLogsText + "\n" + server.Output;
                await Poll();
                await (Task)Call(vm, "RefreshAssistantRoomSnapshotAsync", local)!;
                Assert.True(vm.IsArtifactsPurchaseRoom, Diagnostics());
                Assert.Equal(room.Main, Assert.Single(vm.GetManualPurchaseTargets(room.Main)).PlayerUid);
                var state = (ArtifactsPurchaseLocalState)Call(vm, "GetPurchaseState", false)!;
                void Edge() => Call(vm, "ApplyOnlineGenerationEdge", 45, DateTime.UtcNow, null!, null!, null!, null!,
                    bgi.External.ServerEpoch!, Stopwatch.GetTimestamp());
                Edge();
                async Task<PurchaseRoomView> RegisteredAsync()
                {
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    do
                    {
                        await Poll();
                        var view = (await room.ReadAsync(x)).View!;
                        if (state.OnlineGeneration > 45 && !state.RegistrationPending && room.Member(view).Registered == true) return view;
                        await Task.Delay(50);
                    } while (DateTime.UtcNow < deadline);
                    throw new TimeoutException($"原始边沿={state.LastRawGeneration}，登记号={state.OnlineGeneration}\n{Diagnostics()}");
                }
                var waiting = await RegisteredAsync();
                var registration = state.OnlineGeneration!.Value;
                var attempt = room.Member(waiting).AttemptId;
                Assert.Equal(45, state.LastRawGeneration);
                Assert.False(string.IsNullOrEmpty(attempt));
                Assert.Equal(first.BatchId, waiting.BatchId);
                Assert.Null(waiting.CurrentRoundId);
                Assert.Null(waiting.WaitUntilUtc); // 第三个小号已正式登记，仅断线，现代执行端接续不按缺员结束全部候场。
                Assert.Contains("恢复", waiting.WaitReason);
                var gateway = (MhaGatewayClient)typeof(SignalRClient).GetField("_gateway", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(local)!;
                var receipt = await gateway.QueryAsync(GatewayProtocol.Names.ControlOnlineReceipt, new { roomCode = room.Code, generation = registration });
                Assert.True(receipt.Payload?["accepted"]?.GetValue<bool>(), Diagnostics());
                var confirmed = await room.SyncAsync(local, new(room.Code, true, true, registration, RecoveryVersion: 1, RegistrationProbe: true));
                Assert.True(confirmed.Registration is { Registered: true, GenerationFloor: 0 }, JsonSerializer.Serialize(confirmed.Registration));
                Assert.Empty(confirmed.View!.ActiveRounds!);
                for (var click = 0; click < manualClicks; click++)
                {
                    if (manualClicks == 1)
                        await ConfirmRecoveryTargetAsync(vm, room.Main, PurchaseGroup, confirm: true);
                    else
                    {
                        var request = MainViewModel.CaptureManualPurchaseRequest(room.Code, [room.Main], waiting, supportsAttempts: true);
                        var accepted = await x.RequestManualArtifactsPurchaseAsync(request);
                        Assert.True(accepted?.Accepted, accepted?.Reason);
                        Assert.False(string.IsNullOrWhiteSpace(accepted!.Results![room.Main]));
                    }
                    var command = Assert.Single((await room.ReadAsync(local)).Instructions, i => i.Kind == "ManualOnline");
                    var updated = await RegisteredAsync();
                    Assert.True(state.IsHandled(command.Id));
                    Assert.DoesNotContain((await room.ReadAsync(local)).Instructions, i => i.Kind == "ManualOnline");
                    Assert.Equal(attempt, room.Member(updated).AttemptId);
                    Assert.Equal(waiting.WaitUntilUtc, updated.WaitUntilUtc);
                    Assert.Equal(registration, state.OnlineGeneration);
                }
                Assert.Equal(0, bgi.Pipe.CountOf("ext.task.start"));
                if (stopWhileWaiting)
                {
                    await (Task)Call(vm, "ClearLocalOnline", false)!;
                    await Poll();
                }
                Task<CommandResult>? ordinary = null;
                if (sideWork)
                {
                    ordinary = (Task<CommandResult>)Call(vm, "ExecuteCommandWithHoeingStopAsync", new RemoteCommand
                    {
                        Cmd = "start_group", CommandId = Guid.NewGuid().ToString("N"), Target = [room.Main],
                        Params = new() { ["groupName"] = SideGroup }
                    })!;
                    await WaitAsync(() => bgi.Jobs.ManualRunning || ordinary.IsCompleted, Diagnostics);
                    Assert.True(bgi.Jobs.ManualRunning, ordinary.IsCompleted ? (await ordinary).Message : Diagnostics());
                    await Poll();
                    Assert.True(state.ManualWorkPending);
                    Assert.Equal(registration, state.OnlineGeneration);
                }
                Edge(); // 同一 BGI 标记重放，不能撤销停止或换成另一份登记。
                await using var z = new SignalRClient();
                await room.JoinAsync(z, room.Holders[2]);
                Assert.True(await z.ReportOnlineEventAsync(2, true));
                await room.SyncAsync(z, new(room.Code, true, true, 2));
                await Poll();
                await Poll();
                if (ordinary != null)
                {
                    var during = (await room.ReadAsync(x)).View!;
                    Assert.Empty(during.ActiveRounds!);
                    Assert.True(room.Member(during).Registered);
                    Assert.Equal(0, bgi.Pipe.CountOf("task.suspend"));
                    var sideId = bgi.Jobs.ManualJobId!;
                    bgi.Jobs.CompleteManual();
                    await bgi.Pipe.PushEventAsync("task.completed", sideId, new { cancelled = false });
                    Assert.Equal("success", (await ordinary.WaitAsync(TimeSpan.FromSeconds(20))).Status);
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    while (state.Round?.NativeStarted != true)
                    {
                        await Poll();
                        await Task.Delay(50, deadline.Token);
                    }
                }
                var dispatched = await room.ReadAsync(x);
                if (stopWhileWaiting)
                {
                    Assert.Equal("Cancelled", room.Member(dispatched.View!).State);
                    Assert.Empty(dispatched.View!.ActiveRounds!);
                    Assert.Null(state.Round);
                    Assert.Equal(0, bgi.Pipe.CountOf("ext.task.start"));
                    foreach (var holder in new[] { x, y, z })
                        Assert.DoesNotContain((await room.ReadAsync(holder)).Instructions, i => i.Kind == "StartRound");
                    return;
                }
                var round = Assert.Single(dispatched.View!.ActiveRounds!);
                Assert.NotEqual(first.CurrentRoundId, round.RoundId);
                Assert.Equal(room.Main, round.MainUid);
                Assert.Equal(room.Holders, round.HolderUids);
                Assert.Equal(attempt, room.Member(dispatched.View).AttemptId);
                Assert.Equal(registration, state.OnlineGeneration);
                Assert.True(state.Round is { ConfigStarted: true, NativeStarted: true }, Diagnostics());
                Assert.Equal(round.RoundId, state.Round!.Context.RoundId);
                Assert.Equal(room.Member(dispatched.View).StartInstructionId, state.Round.InstructionId);
                Assert.Equal(manualClicks > 0, state.Round.ManualTakeover);
                Assert.Equal(bgi.Jobs.ManualJobId, state.Round.JobId);
                bgi.AssertPurchaseStart(state.Round, room);
                Assert.Equal("Gathering", room.Member(dispatched.View).State);
                await room.RunHoldersAsync([x, y, z], round.RoundId, bgi, Poll);
                if (nativeCompleted) bgi.Report(new(PurchasePhase.Completed));
                await Poll();
                Assert.NotEqual("Succeeded", room.Member((await room.ReadAsync(x)).View!).State);
                bgi.Jobs.CompleteManual();
                await Poll();
                await Poll();
                var settled = await room.ReadAsync(x);
                Assert.Equal(nativeCompleted ? "Succeeded" : "Failed", room.Member(settled.View!).State);
                if (!nativeCompleted) Assert.Contains("原生", room.Member(settled.View!).Reason);
                Assert.Empty(settled.View!.ActiveRounds!);
                Assert.Null(state.Round);
                Assert.Equal(waiting.BatchId, state.CompletedBatchId);
                Assert.Equal(sideWork ? 2 : 1, bgi.Jobs.ManualStarts);
                Assert.Equal(1, bgi.Pipe.CountOf("task.resume"));
                await WaitAsync(() => bgi.Jobs.CompletionAcknowledgements == 1, Diagnostics);
            }
            finally { await DisposeRecoveryAssistantAsync(vm, host); }
        });

    [Fact]
    public Task PurchaseHolderReturnsToStandbyAfterSettlementWithoutBgiOrAnotherMain()
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync("purchase-holder-standby");
            var room = new RecoveryRoom(server.Url);
            await using var first = new SignalRClient();
            await using var second = new SignalRClient();
            await room.JoinAsync(first, room.Main);
            await room.JoinAsync(second, room.Other);
            await room.ConfigureAsync(first);
            var uid = room.Holders[0];
            var vm = room.CreateAssistant(observer: false, executorUid: uid);
            try
            {
                var local = await ConnectProductionClientAsync(vm);
                await local.ReportControlStatusAsync(room.Status(uid));
                Task Poll() => (Task)Call(vm, "PollArtifactsPurchaseRoomAsync", local, null!)!;
                var state = (ArtifactsPurchaseLocalState)Call(vm, "GetPurchaseState", true)!;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                async Task<int> Standby(int previous)
                {
                    while (true)
                    {
                        await Poll();
                        if (state.OnlineGeneration is { } generation && generation > previous && !state.RegistrationPending
                            && (await first.ReadRoomSnapshotAsync(deadline.Token))!.Players!.Single(p => p.PlayerUid == uid).OnlineReady)
                            return generation;
                        await Task.Delay(50, deadline.Token);
                    }
                }
                var original = await Standby(0);
                foreach (var main in new[] { first, second })
                {
                    Assert.True(await main.ReportOnlineEventAsync(1, true));
                    await room.SyncAsync(main, new(room.Code, true, true, 1, "B", RecoveryVersion: 1));
                }
                var ended = (await room.ReadAsync(first)).View!;
                Assert.True(ended.Ended);
                var next = await Standby(original);
                await Poll();
                Assert.Equal(next, state.OnlineGeneration);
                Assert.False(state.Revoked);
                Assert.Null(state.Round);
                Assert.Null(state.Completion);
                Assert.Equal(ended.BatchId, (await room.ReadAsync(first)).View!.BatchId);
                Call(vm, "CancelArtifactsPurchaseIntent", false);
                await Poll();
                await Poll();
                Assert.True(state.Revoked);
                Assert.Equal(0, state.OnlineGeneration);
            }
            finally { await DisposeRecoveryAssistantAsync(vm); }
        });

    [Fact]
    public Task RestoredConfirmedHolderRenewsRegistrationThenOnlyStopsItsActualDispatchedRound()
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync("purchase-confirmed-holder-recovery");
            var room = new RecoveryRoom(server.Url);
            var uid = room.Holders[0];
            await using var hostClient = new SignalRClient();
            await room.JoinAsync(hostClient, room.Main);
            await room.ConfigureAsync(hostClient);
            await using (var previous = new SignalRClient())
            {
                await room.JoinAsync(previous, uid);
                Assert.True(await previous.ReportOnlineEventAsync(23, true));
                var registered = await room.SyncAsync(previous, new(room.Code, true, true, 23, RecoveryVersion: 1));
                Assert.True(registered.Registration?.Registered);
            }
            await room.WaitForDisconnectAsync(hostClient, uid);
            await using var bgi = new RecoveryBgi(executor: true);
            var vm = room.CreateAssistant(observer: false, executorUid: uid);
            var config = vm.Config!;
            var root = Path.Combine(AssistantDataDirectory.Root, config.ClientInstanceId);
            var taskCenter = new TaskCenterHost(Path.Combine(root, "flows"), Path.Combine(root, "runs"), Path.Combine(root, "catalog.json"),
                () => bgi.External, null, null, () => (true, null), admissionWired: true, admissionSeams: new() { Occupied = false });
            using var monitor = new BgiProcessMonitor(config.BgiPath, launchGuard: (_, _) => throw new InvalidOperationException("禁止启动实际进程"));
            try
            {
                await bgi.StartAsync();
                Set(vm, "_externalClient", bgi.External);
                Set(vm, "_taskCenterHost", taskCenter);
                Set(vm, "_commandExecutor", new CommandExecutor(monitor, config.BgiPath, () => bgi.External, logger: vm.AddLog)
                {
                    BgiRunningProbeOverride = () => true, TaskStartBgiPresenceProbeOverride = () => true,
                    TaskStartBgiLaunchOverride = () => throw new InvalidOperationException("禁止启动实际进程"),
                    StopProcessOverrideForTest = _ => throw new InvalidOperationException("禁止停止实际进程")
                });
                var originalIntent = Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency;
                var restored = new ArtifactsPurchaseLocalState
                {
                    Identity = (string)Call(vm, "PurchaseIdentity")!, LastGeneration = 13, OnlineGeneration = 13,
                    AutomaticHolderGeneration = 13, OnlineIntentTimestamp = originalIntent, RegistrationPending = false
                };
                Assert.True(restored.Save());
                // 旧 BGI 停止记录晚于待命报名，但仍早于本轮实际派工。
                bgi.PriorPurchaseStopTimestamp = Stopwatch.GetTimestamp();
                var local = await ConnectProductionClientAsync(vm);
                await local.ReportControlStatusAsync(room.Status(uid));
                Task Poll() => (Task)Call(vm, "PollArtifactsPurchaseRoomAsync", local, null!)!;
                string Diagnostics() => vm.CommandLogsText + "\n" + server.Output;
                ArtifactsPurchaseLocalState? state = null;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                while (true)
                {
                    await Poll();
                    state = (ArtifactsPurchaseLocalState?)Call(vm, "GetPurchaseState", false);
                    if (state is { OnlineGeneration: > 23, RegistrationPending: false } && !state.Revoked
                        && (await room.ReadAsync(hostClient)).View!.Members.Single(m => m.Uid == uid).Registered == true) break;
                    await Task.Delay(50, deadline.Token);
                }
                var generation = state.OnlineGeneration!.Value;
                Assert.Equal(originalIntent, state.OnlineIntentTimestamp);
                Assert.Equal(0, bgi.Pipe.CountOf("ext.task.start"));
                await using var y = new SignalRClient();
                await using var z = new SignalRClient();
                var holders = new[] { y, z };
                for (var i = 0; i < holders.Length; i++)
                {
                    await room.JoinAsync(holders[i], room.Holders[i + 1]);
                    Assert.True(await holders[i].ReportOnlineEventAsync(1, true));
                    await room.SyncAsync(holders[i], new(room.Code, true, true, 1, RecoveryVersion: 1));
                }
                Assert.True(await hostClient.ReportOnlineEventAsync(1, true));
                var opened = await room.SyncAsync(hostClient, new(room.Code, true, true, 1, "A", RecoveryVersion: 1));
                var round = Assert.Single(opened.View!.ActiveRounds!);
                while (state.Round?.JobId == null)
                {
                    await Poll();
                    await Task.Delay(50, deadline.Token);
                }
                Assert.False(state.Revoked, Diagnostics());
                Assert.Equal(generation, state.OnlineGeneration);
                Assert.Equal(originalIntent, state.OnlineIntentTimestamp);
                Assert.Equal(bgi.PriorPurchaseStopTimestamp, state.NonMatchingBgiStopTimestamp);
                Assert.Equal(round.RoundId, state.Round!.Context.RoundId);
                bgi.AssertPurchaseStart(state.Round, room);
                Assert.Equal(1, bgi.Pipe.CountOf("ext.task.start"));
                // 实际派工之后、同一 BGI 进程的新人工停止必须胜过这次恢复，不能自动重新待命。
                bgi.CurrentManualStopTimestamp = Stopwatch.GetTimestamp();
                await Poll();
                await Poll();
                Assert.True(state.Revoked, Diagnostics());
                Assert.Equal(0, state.OnlineGeneration);
                Assert.Equal(1, bgi.Pipe.CountOf("ext.task.start"));
                Assert.Equal(round.RoundId, (await room.ReadAsync(hostClient)).View!.RoundFor(room.Main));
            }
            finally { await DisposeRecoveryAssistantAsync(vm, taskCenter); }
        });

    // A1：两人都还在线时打开确认。乙在服务端首次受理前断连，回执丢失后恢复，重投不能扩大目标。
    [Fact]
    public Task PurchaseRecoveryMonitorReplaysTheOriginalDecisionAndOnlyNewConfirmationAddsTheSecondMain()
        => RunInIsolatedApplicationAsync(async () =>
        {
            await using var server = await IsolatedCoordinator.StartAsync("purchase-recovery-monitor");
            var room = new RecoveryRoom(server.Url);
            await using var first = new SignalRClient();
            await using var returning = new SignalRClient();
            await room.JoinAsync(first, room.Main);
            await room.ConfigureAsync(first);
            var monitor = room.CreateAssistant(observer: true);
            try
            {
                Assert.False(monitor.QuickPurchaseCommand.CanExecute(room.Main));
                PurchaseManualRequest request;
                SignalRClient remote;
                await using (var initial = new SignalRClient())
                {
                    await room.JoinAsync(initial, room.Other);
                    remote = await ConnectProductionClientAsync(monitor);
                    await (Task)Call(monitor, "RefreshAssistantRoomSnapshotAsync", remote)!;
                    await (Task)Call(monitor, "RefreshPurchaseMonitorRoomAsync", remote, true)!;
                    Assert.True(monitor.QuickPurchaseCommand.CanExecute(room.Main));
                    foreach (var card in monitor.Members) card.IsSelected = card.PlayerUid == room.Main || card.PlayerUid == room.Other;
                    var targets = monitor.GetManualPurchaseTargets().Select(m => m.PlayerUid).ToArray();
                    Assert.Equal(new[] { room.Main, room.Other }, targets);
                    var view = await room.ReadAsync(remote);
                    request = MainViewModel.CaptureManualPurchaseRequest(room.Code, targets, view.View, supportsAttempts: true);
                    Assert.All(request.ExpectedAttempts!, item => Assert.Equal("", item.Value));
                }
                await room.WaitForDisconnectAsync(first, room.Other);
                var sends = 0;
                string? instruction = null;
                PurchaseManualReply? original = null;
                async Task<PurchaseManualReply?> Send(PurchaseManualRequest sent, CancellationToken ct)
                {
                    Assert.Equal(request.OperationId, sent.OperationId);
                    var result = await remote.RequestManualArtifactsPurchaseAsync(sent, ct);
                    if (++sends > 1) return result;
                    original = result;
                    Assert.True(original?.Accepted);
                    Assert.Contains("不在线", original!.Results![room.Other]);
                    instruction = Assert.Single((await room.ReadAsync(first)).Instructions, i => i.Kind == "ManualOnline").Id;
                    await room.JoinAsync(returning, room.Other);
                    await (Task)Call(monitor, "RefreshAssistantRoomSnapshotAsync", remote)!;
                    return null;
                }
                var replay = await MainViewModel.SendManualPurchaseAsync(request, Send, () => remote.IsControlRoomReady);
                Assert.Equal(2, sends);
                Assert.True(replay?.Accepted);
                Assert.Equal(original!.Results!.OrderBy(r => r.Key), replay!.Results!.OrderBy(r => r.Key));
                var retained = await room.ReadAsync(first);
                Assert.Equal(instruction, Assert.Single(retained.Instructions, i => i.Kind == "ManualOnline").Id);
                var before = await room.ReadAsync(returning);
                Assert.DoesNotContain(before.Instructions, i => i.Kind is "ManualOnline" or "StartRound");
                Assert.Equal("", before.View!.Members.Single(m => m.Uid == room.Other).AttemptId);
                Assert.False((await remote.RequestManualArtifactsPurchaseAsync(request with { RunWaitingTask = true }))?.Accepted);

                await (Task)Call(monitor, "RefreshPurchaseMonitorRoomAsync", remote, true)!;
                await ConfirmRecoveryTargetAsync(monitor, room.Main, PurchaseGroup, confirm: false);
                await ConfirmRecoveryTargetAsync(monitor, room.Other, room.Status(room.Other).OnlineHoeingGroupNames.Single(), confirm: true, waiting: true);
                var second = await room.ReadAsync(returning);
                var added = Assert.Single(second.Instructions, i => i.Kind == "ManualOnline");
                Assert.NotEqual(instruction, added.Id);
                Assert.Equal(room.Member(retained.View!).AttemptId, room.Member(second.View!).AttemptId);
                Assert.Equal(instruction, Assert.Single((await room.ReadAsync(first)).Instructions, i => i.Kind == "ManualOnline").Id);
                Assert.True(await returning.ReportOnlineEventAsync(1, true));
                var registered = await room.SyncAsync(returning, new(room.Code, true, true, 1, "A", Acknowledged: [added.Id], RecoveryVersion: 1));
                Assert.True(registered.Registration?.Registered);
                Assert.Single(registered.Instructions, i => i.Kind == "WaitingTask");
                Assert.True(await first.ReportOnlineEventAsync(1, true));
                var unchanged = await room.SyncAsync(first, new(room.Code, true, true, 1, "A", Acknowledged: [instruction!], RecoveryVersion: 1));
                Assert.True(unchanged.Registration?.Registered);
                Assert.DoesNotContain(unchanged.Instructions, i => i.Kind == "WaitingTask");
                Assert.Null(Call(monitor, "GetPurchaseState", false));
                await (Task)Call(monitor, "RefreshPurchaseMonitorRoomAsync", remote, true)!;
                await (Task)Call(monitor, "GoStandaloneAsync", "隔离测试断开监控连接")!;
                Assert.False(monitor.IsConnected);
                Assert.True(monitor.IsPurchaseViewHistorical);
                Assert.False(monitor.QuickPurchaseCommand.CanExecute(room.Other));
                Assert.Empty(monitor.GetManualPurchaseTargets(room.Other));
                Assert.DoesNotContain(monitor.PurchaseMainShortcuts, m => m.Online);
                Assert.Contains(monitor.Members, m => m.PlayerUid == room.Other && m.ArtifactsPurchaseStatus.Contains("历史"));
                await (Task)Call(monitor, "ExecuteQuickPurchaseAsync", room.Other)!;
                Assert.DoesNotContain((await room.ReadAsync(returning)).Instructions, i => i.Kind == "ManualOnline");
            }
            finally { await DisposeRecoveryAssistantAsync(monitor); }
        });

    private static async Task ConfirmRecoveryTargetAsync(MainViewModel vm, string uid, string group, bool confirm, bool waiting = false)
    {
        var app = Application.Current;
        var previous = app.MainWindow;
        var owner = new Window { Width = 150, Height = 100, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        app.MainWindow = owner;
        owner.Show();
        QuickHoeingConfirmationWindow? dialog = null;
        try
        {
            Assert.True(vm.QuickPurchaseCommand.CanExecute(uid));
            var execution = app.Dispatcher.InvokeAsync<Task>(() => (Task)Call(vm, "ExecuteQuickPurchaseAsync", uid)!).Task.Unwrap();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while (!execution.IsCompleted && dialog == null)
            {
                await Task.Delay(25, deadline.Token);
                dialog = app.Windows.OfType<QuickHoeingConfirmationWindow>().SingleOrDefault(w => w.IsVisible);
            }
            Assert.True(dialog != null, vm.CommandLogsText);
            var rows = (StackPanel)((Grid)dialog!.Content).Children.OfType<ScrollViewer>().Single().Content;
            var row = Assert.Single(rows.Children.OfType<Border>().Select(card => card.Child).OfType<StackPanel>());
            Assert.Equal(uid, row.Tag);
            Assert.Contains(row.Children.OfType<TextBlock>(), t => t.Text.Contains(group));
            Assert.False(dialog.UseWaitingTasks);
            Assert.False(dialog.UseCompletionActions);
            if (confirm)
            {
                dialog.WaitingOption!.IsChecked = waiting;
                dialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else dialog.Close();
            await execution.WaitAsync(deadline.Token);
        }
        finally
        {
            if (dialog?.IsVisible == true) dialog.Close();
            app.MainWindow = previous;
            owner.Close();
        }
    }

    private sealed class RecoveryRoom(string serverUrl, params string[] extraMains)
    {
        private readonly List<string> _roster = ["100000071", "100000072", .. extraMains, "100000073", "100000074", "100000075"];
        private const string Password = "isolated-purchase-only";
        internal string Code => AssistConfig.GenerateLegacyRoomCode(_roster);
        internal string Main => _roster[0];
        internal string Other => _roster[1];
        internal List<string> Holders => _roster.TakeLast(3).ToList();
        private readonly string _instance = Guid.NewGuid().ToString("N");
        internal PurchaseMemberView Member(PurchaseRoomView view) => view.Members.Single(m => m.Uid == Main);
        private string Group(string uid) => uid == Other ? "另一个执行端的团购组" : PurchaseGroup;
        internal ControlStatus Status(string uid) => new()
        {
            PlayerUid = uid, PlayerName = uid, BgiStatus = "running", BgiVersion = CoordinatorEntryServerData.BgiVersion,
            ConfigGroups = [Group(uid), SideGroup], OnlineHoeingGroupNames = [Group(uid)], OnlineHoeingGroupTypes = ["group"],
            ConfigGroupTasksWithStatus = DirectoryFor(Group(uid)), ExpectedHoeingPlayers = 4
        };

        internal MainViewModel CreateAssistant(bool observer, string? executorUid = null)
        {
            var uid = executorUid ?? Main;
            var group = observer ? "监控端本机不可使用" : Group(uid);
            var profile = new AssistantRoomProfile
            {
                Id = Guid.NewGuid().ToString("N"), Name = "团购恢复", RoomCode = Code, Password = Password,
                TeamUids = _roster.ToList(), ServerUrl = serverUrl, ArtifactsPurchaseGroup = group,
                OnlineHoeingGroupNames = [group], OnlineHoeingGroupTypes = ["group"], OnlineHoeingCompletionPolicy = "stop"
            };
            var config = new AssistConfig
            {
                PlayerUid = uid, PlayerName = uid, ClientInstanceId = observer ? Guid.NewGuid().ToString("N") : uid == Main ? _instance : uid,
                ObserverMode = observer, BgiPath = Environment.ProcessPath!, ServerUrl = serverUrl, BypassSystemProxy = true,
                DisclaimerAccepted = true, RoomProfiles = [profile], ActiveRoomProfileId = profile.Id, ViewedRoomProfileId = profile.Id
            };
            profile.ApplyTo(config);
            var vm = new MainViewModel { RoomCode = Code };
            Set(vm, "_config", config);
            Set(vm, "_configManager", new AssistConfigManager());
            Set(vm, "_reportStatusRunning", 1);
            // 由测试逐次推进生产轮询，避免定时器在两次乱序消息之间抢先消费。
            Set(vm, "_purchaseTimer", new System.Threading.Timer(_ => { }));
            return vm;
        }

        internal async Task JoinAsync(SignalRClient client, string uid)
        {
            await client.ConnectAsync(serverUrl, Code, Password, uid, uid, _roster,
                clientInstanceId: uid == Main ? _instance : uid, bypassSystemProxy: true);
            await client.ReportControlStatusAsync(Status(uid));
        }

        internal async Task WaitForDisconnectAsync(SignalRClient witness, string uid)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var snapshot = await witness.ReadRoomSnapshotAsync(deadline.Token);
                if (snapshot?.Players != null && !snapshot.Players.Any(p => p.PlayerUid == uid && p.Online)) return;
                await Task.Delay(40, deadline.Token);
            }
        }

        internal async Task<PurchaseSyncReply> SyncAsync(SignalRClient client, PurchaseSyncRequest request)
        {
            var reply = await client.SyncArtifactsPurchaseAsync(request);
            Assert.True(reply?.IsPurchaseRoom);
            Assert.NotNull(reply!.View);
            return reply;
        }

        internal Task<PurchaseSyncReply> ReadAsync(SignalRClient client) => SyncAsync(client, new(Code, false, false, 0, RecoveryVersion: 1));
        internal Task<PurchaseSyncReply> ConfigureAsync(SignalRClient client) => SyncAsync(client,
            new(Code, true, false, 0, Settings: new(Holders, MainOnlineWaitSeconds: 60)));

        internal async Task<PurchaseRoomView> CancelLegacyRoundAsync(SignalRClient x, SignalRClient y)
        {
            Task<PurchaseSyncReply> ReadLegacyAsync(SignalRClient peer) => SyncAsync(peer, new(Code, false, false, 0));
            await using var z = new SignalRClient();
            await JoinAsync(z, Holders[2]);
            await using (var previous = new SignalRClient())
            {
                await JoinAsync(previous, Main);
                await ConfigureAsync(previous);
                Assert.True((await x.RequestManualArtifactsPurchaseAsync(new(Code, [Main])))?.Accepted);
                var command = Assert.Single((await ReadLegacyAsync(previous)).Instructions, i => i.Kind == "ManualOnline");
                Assert.True(await previous.ReportOnlineEventAsync(45, true));
                var registered = await SyncAsync(previous, new(Code, true, true, 45, "A", Acknowledged: [command.Id]));
                Assert.True(Member(registered.View!).Registered);
            }
            await WaitForDisconnectAsync(x, Main);
            var reset = await x.ResetCoordinatedBatchAsync("reset_" + Guid.NewGuid().ToString("N"), [Main]);
            await using var legacy = new SignalRClient();
            await JoinAsync(legacy, Main);
            Assert.Equal(reset.ResetId, Assert.Single((await ReadLegacyAsync(legacy)).Instructions, i => i.Kind == "ResetLocal").Id);
            await SyncAsync(legacy, new(Code, true, false, 0, Acknowledged: [reset.ResetId]));
            SignalRClient[] holders = [x, y, z];
            foreach (var holder in holders)
            {
                var pending = (await ReadLegacyAsync(holder)).Instructions;
                await SyncAsync(holder, new(Code, true, false, 0, Acknowledged: pending.Select(i => i.Id).ToArray()));
            }
            Assert.True(await legacy.ReportOnlineEventAsync(44, true));
            await SyncAsync(legacy, new(Code, true, true, 44, "A"));
            foreach (var holder in holders)
            {
                Assert.True(await holder.ReportOnlineEventAsync(1, true));
                await SyncAsync(holder, new(Code, true, true, 1));
            }
            var first = await SyncAsync(legacy, new(Code, true, true, 44, "A"));
            var start = Assert.Single(first.Instructions, i => i.Kind == "StartRound");
            await SyncAsync(legacy, new(Code, true, false, 44,
                Events: [new(start.RoundId, "groupCancelled", StartInstructionId: start.Id)], Acknowledged: [start.Id]));
            foreach (var holder in holders)
            {
                var offered = Assert.Single((await ReadLegacyAsync(holder)).Instructions, i => i.Kind == "StartRound");
                Assert.Equal(start.RoundId, offered.RoundId);
                await SyncAsync(holder, new(Code, true, true, 1,
                    Events: [new(start.RoundId, "groupNotStarted", StartInstructionId: offered.Id)], Acknowledged: [offered.Id]));
            }
            var stopped = await ReadLegacyAsync(legacy);
            Assert.Equal("Cancelled", Member(stopped.View!).State);
            Assert.Empty(stopped.View!.ActiveRounds!);
            // 旧 45 不能获得新派工，服务端必须能明确指出这次冲突。
            Assert.True(await legacy.ReportOnlineEventAsync(45, true));
            var conflict = await SyncAsync(legacy, new(Code, true, true, 45, "A", RecoveryVersion: 1));
            Assert.True(conflict.Registration is { Registered: false, GenerationFloor: >= 45, BlockedReason.Length: > 0 },
                JsonSerializer.Serialize(conflict.Registration));
            Assert.Equal("Cancelled", Member(conflict.View!).State);
            Assert.DoesNotContain(conflict.Instructions, i => i.Kind == "StartRound");
            return first.View!;
        }

        // 三个受控队友各持自己的房间连接和私有管道。按服务器给本人的实际派工提交，
        // 组执行与退队分开报告。主号的全部进度由生产助手读取 BGI 报告并同步。
        internal async Task RunHoldersAsync(SignalRClient[] clients, string roundId, RecoveryBgi main, Func<Task> poll)
        {
            await using var x = new RecoveryBgi();
            await using var y = new RecoveryBgi();
            await using var z = new RecoveryBgi();
            RecoveryBgi[] peers = [x, y, z];
            var jobs = new List<ArtifactsPurchaseLocalRound>();
            for (var i = 0; i < peers.Length; i++)
            {
                var assignment = await ReadAsync(clients[i]);
                var offered = Assert.Single(assignment.Instructions, instruction => instruction.Kind == "StartRound");
                Assert.Equal(roundId, offered.RoundId);
                Assert.Equal(Holders[i], offered.Context!.LocalUid);
                Assert.True(assignment.Rounds.Single(r => r.RoundId == roundId).Snapshot.HostReady);
                var peer = peers[i];
                await peer.StartAsync();
                var job = new ArtifactsPurchaseLocalRound
                {
                    Context = offered.Context, InstructionId = offered.Id, Group = PurchaseGroup, Epoch = peer.External.ServerEpoch
                };
                var submitted = await peer.External.SubmitTaskStartAsync(job.Group, null, 0, 0, idempotencyKey: job.Key,
                    retainUntilAcknowledged: true, expectedStopVersion: 0, artifactsGroupPurchasing: job.Context);
                Assert.True(submitted.Success, submitted.ErrorMessage);
                job.JobId = submitted.TaskHandle;
                Assert.Equal("running", (await peer.External.QueryTaskQueueStatusAsync(job.JobId!))?.Status);
                peer.AssertPurchaseStart(job, this);
                jobs.Add(job);
                await SyncAsync(clients[i], new(Code, true, true, i == 2 ? 2 : 1, RecoveryVersion: 1, Acknowledged: [offered.Id],
                    Events: [new(roundId, "report", new(PurchasePhase.Positioning, i + 2, Visit: 1), StartInstructionId: offered.Id),
                             new(roundId, "report", new(PurchasePhase.Positioned, i + 2, Visit: 1), StartInstructionId: offered.Id)]));
            }
            Assert.Equal(3, jobs.Select(j => j.InstructionId).Distinct().Count());
            Assert.Equal("Collecting", Member((await ReadAsync(clients[0])).View!).State);
            for (var i = 0; i < peers.Length; i++)
            {
                var uid = Holders[i];
                var job = jobs[i];
                main.Report(new(PurchasePhase.Collecting, i + 2, uid, Visit: 1));
                main.Report(new(PurchasePhase.ReleaseRequested, i + 2, uid, Visit: 1));
                await poll();
                var handoff = (await ReadAsync(clients[i])).Rounds.Single(r => r.RoundId == roundId).Snapshot;
                var member = handoff.Members.Single(m => m.Uid == uid);
                Assert.True(member.HandoffComplete && member.ReleaseRequested && !member.Released);
                Assert.True(peers[i].Jobs.ManualRunning);
                peers[i].Jobs.CompleteManual();
                var terminal = await peers[i].External.QueryTaskQueueStatusAsync(job.JobId!);
                Assert.Equal("groupCompleted", ArtifactsPurchaseBinding.GroupTerminalKind(terminal));
                // B2：提前收到退队或组退出都不能单独释放。第二份事实补齐后即使重投也只交棒一次。
                var left = new PurchaseEvent(roundId, "report", new(PurchasePhase.Released, i + 2, Visit: 1), StartInstructionId: job.InstructionId);
                var exited = new PurchaseEvent(roundId, "groupCompleted", StartInstructionId: job.InstructionId);
                var first = i == 1 ? exited : left;
                var second = i == 1 ? left : exited;
                var partial = await SyncAsync(clients[i], new(Code, true, true, i == 2 ? 2 : 1, RecoveryVersion: 1,
                    Events: [new(roundId, "report", new(PurchasePhase.Completed, i + 2, Visit: 1), StartInstructionId: job.InstructionId), first, first]));
                Assert.Equal(roundId, partial.View!.RoundFor(uid));
                var released = await SyncAsync(clients[i], new(Code, true, true, i == 2 ? 2 : 1, RecoveryVersion: 1,
                    Events: [second, second]));
                Assert.Null(released.View!.RoundFor(uid));
                Assert.DoesNotContain(released.Instructions, instruction => instruction.Kind == "StartRound");
                Assert.Equal(1, peers[i].Jobs.ManualStarts);
            }
        }
    }

    private sealed class RecoveryBgi : IAsyncDisposable
    {
        private readonly string? _oldIpc = IpcClient.PipeNameOverrideForTest;
        private readonly string? _oldExt = BgiExternalClient.PipeNameOverrideForTest;
        private readonly FinishBgiPeer _takeover = new(PurchaseGroup, SideGroup);
        private readonly List<ArtifactsPurchaseSequencedReport> _reports = [];
        internal readonly FinishBgiPeer Jobs = new(PurchaseGroup, SideGroup);
        internal readonly BgiInstancePipeDouble Pipe = new();
        internal BgiExternalClient External { get; }
        internal long? PriorPurchaseStopTimestamp { get; set; }
        internal long? CurrentManualStopTimestamp { get; set; }

        internal RecoveryBgi(bool executor = false)
        {
            Pipe.BodyForTest = Reply;
            Pipe.Start();
            // External 构造时固定管道名。小号的连接不能改变主号执行端之后使用的短连接。
            BgiExternalClient.PipeNameOverrideForTest = Pipe.PipeName;
            try { External = new BgiExternalClient(); }
            finally { BgiExternalClient.PipeNameOverrideForTest = _oldExt; }
            if (executor) BgiExternalClient.PipeNameOverrideForTest = IpcClient.PipeNameOverrideForTest = Pipe.PipeName;
        }

        internal async Task StartAsync()
        {
            Assert.Equal(BgiExternalLinkState.Ready, await External.StartAsync());
            await External.SubscribeAsync([]);
        }

        internal void Report(PurchaseReport report)
        {
            lock (_reports) _reports.Add(new(_reports.Count + 1, report));
        }

        private (bool, string?, string?, object?)? Reply(string op, JsonElement? data)
        {
            switch (op)
            {
                case "ext.execution.manualStopFence" when PriorPurchaseStopTimestamp != null || CurrentManualStopTimestamp != null:
                    return (true, null, null, new
                    {
                        bgiEpoch = new { processId = External.ServerEpoch!.ProcessId, startTicksUtc = External.ServerEpoch.StartTicksUtc },
                        stopVersion = CurrentManualStopTimestamp.HasValue ? 1L : 0L,
                        lastManualStopTimestamp = CurrentManualStopTimestamp,
                        previousPurchaseStopTimestamp = PriorPurchaseStopTimestamp,
                        monotonicFrequency = Stopwatch.Frequency
                    });
                case "config.list" or "ext.config.list":
                    return (true, null, null, new { configGroups = new[] { PurchaseGroup, SideGroup },
                        configGroupTasksWithStatus = DirectoryFor(PurchaseGroup) });
                case "ext.artifactsGroupPurchasing.bulkRoute": return (true, null, null, new { route = "A" });
                case "ext.artifactsGroupPurchasing.solo": return (true, null, null, new { solo = true, liveGameWindow = true, verifiedRelease = true });
                // 原锄地替身只允许带锄地标记的作业使用接管票据。团购保持自己的原始载荷，独立核对票据。
                case "task.suspend" or "task.resume":
                    if (Jobs.ManualRunning) return (false, "task_busy", "执行槽仍占用", null);
                    return _takeover.Reply(op, data);
                case "ext.artifactsGroupPurchasing.exchange" when data is { } exchange:
                    var key = exchange.GetProperty("idempotencyKey").GetString();
                    var sent = Pipe.Received.FirstOrDefault(m => m.Operation == "ext.task.start" && m.Data is { } start
                        && start.TryGetProperty("idempotencyKey", out var submitKey) && submitKey.GetString() == key).Data;
                    if (sent == null || sent.Value.GetProperty("artifactsGroupPurchasing").Deserialize<PurchaseContext>(GatewayJson.Options)?.RoundId
                        != exchange.GetProperty("roundId").GetString()) return (false, "unknown_dispatch", null, null);
                    lock (_reports)
                    {
                        if (_reports.Count == 0 && Jobs.ManualRunning) Report(new(PurchasePhase.HostReady));
                        var ack = exchange.GetProperty("acknowledged").GetInt64();
                        return (true, null, null, new ArtifactsPurchaseExchange(Jobs.ManualRunning, _reports.Where(r => r.Sequence > ack).ToArray()));
                    }
                default: return Jobs.Reply(op, data);
            }
        }

        internal void AssertPurchaseStart(ArtifactsPurchaseLocalRound round, RecoveryRoom room)
        {
            var sent = Assert.Single(Pipe.Received, m => m.Operation == "ext.task.start" && m.Data is { } body
                && body.TryGetProperty("artifactsGroupPurchasing", out _)).Data!.Value;
            var context = sent.GetProperty("artifactsGroupPurchasing").Deserialize<PurchaseContext>(GatewayJson.Options)!;
            Assert.Equal(room.Main, context.HostUid);
            Assert.Equal(round.Context.LocalUid, context.LocalUid);
            Assert.Equal(round.Context.RoundId, context.RoundId);
            Assert.Equal(room.Holders.Prepend(room.Main).Order(), context.MemberNames.Keys.Order());
            Assert.Equal(PurchaseGroup, sent.GetProperty("groupName").GetString());
            Assert.Equal(round.Key, sent.GetProperty("idempotencyKey").GetString());
            Assert.True(sent.GetProperty("retainUntilAcknowledged").GetBoolean());
            Assert.False(sent.TryGetProperty("coordinatedHoeing", out _));
            if (!round.IsHolder)
            {
                var suspend = Assert.Single(Pipe.Received, m => m.Operation == "task.suspend").Data!.Value;
                Assert.Equal(suspend.GetProperty("takeoverTicket").GetString(), sent.GetProperty("takeoverTicket").GetString());
            }
        }

        public async ValueTask DisposeAsync()
        {
            BgiExternalClient.PipeNameOverrideForTest = _oldExt;
            IpcClient.PipeNameOverrideForTest = _oldIpc;
            External.Dispose();
            await Pipe.DisposeAsync();
            Jobs.Dispose();
            _takeover.Dispose();
        }
    }

    private static Dictionary<string, List<object>> DirectoryFor(string group) => new()
    {
        [group] = [new { name = "狗粮团购", type = "SoloTask", enabled = true, index = 0 }]
    };

    private static async Task DisposeRecoveryAssistantAsync(MainViewModel vm, TaskCenterHost? host = null)
    {
        Set(vm, "_disposing", true);
        StopFixtureTimers(vm);
        (typeof(MainViewModel).GetField("_purchaseTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm) as IDisposable)?.Dispose();
        try { if (host != null) await host.ShutdownAsync(); }
        finally { if (CurrentClient(vm) is { } client) await client.DisposeAsync(); }
    }
}
