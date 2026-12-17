using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest;

[Collection("MultiRoomWpf")]
public sealed class ArtifactsPurchaseFinalWaitTests
{
    private static void Publish(MainViewModel vm, PurchaseRoomView? view)
    {
        var reply = new PurchaseSyncReply(true, new(["5", "6", "7"]), view, [], []);
        typeof(MainViewModel).GetMethod("PublishPurchaseRoom", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, [reply]);
        (typeof(MainViewModel).GetField("_purchaseTimer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm) as Timer)?.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisconnectRetainsHistoryButCannotActUntilANewSnapshotArrives(bool observer)
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var vm = new MainViewModel();
        var profile = new AssistantRoomProfile { Id = "purchase", RoomCode = "ROOM-A" };
        var config = new AssistConfig { ObserverMode = observer, RoomProfiles = [profile], ActiveRoomProfileId = profile.Id,
            TeamUids = ["1", "2", "5", "6", "7"] };
        typeof(MainViewModel).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, config);
        vm.Members.Add(new() { PlayerUid = "1", Online = true, IsSelected = true });
        var wait = new PurchaseFinalWait("batch", DateTime.UtcNow.AddMinutes(2), ["2"], "once");
        var view = new PurchaseRoomView("batch", null, false, [new("1", "main", "Succeeded"), new("2", "main", "Waiting")],
            WaitUntilUtc: wait.WaitUntilUtc, FinalWait: wait);
        Publish(vm, view);
        Assert.True(vm.CanEndPurchaseFinalWait);
        vm.MarkPurchaseViewDisconnected();
        Assert.True(vm.IsPurchaseViewHistorical);
        Assert.StartsWith("历史", vm.Members[0].ArtifactsPurchaseStatus);
        Assert.Empty(vm.GetManualPurchaseTargets());
        Assert.False(vm.CanEndPurchaseFinalWait);
        Assert.False(vm.QuickPurchaseCommand.CanExecute(null));
        vm.IsConnected = true;
        Assert.False(vm.IsCurrentPurchaseFinalWait(wait));
        Publish(vm, view with { FinalWait = wait with { ConfirmationId = "new" } });
        Assert.False(vm.IsPurchaseViewHistorical);
        Assert.False(vm.IsCurrentPurchaseFinalWait(wait));
        Assert.Equal("已完成", vm.Members[0].ArtifactsPurchaseStatus);
        Assert.Single(vm.GetManualPurchaseTargets());
    }

    [Fact]
    public async Task ExecutorAndWebShareOnlyTheTargetRoomsWaitingTaskAndRejectOldRevisions()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var active = new AssistantRoomProfile { Id = "a", Name = "甲", RoomCode = "A11111", ServerUrl = "https://fixture.invalid",
            TeamUids = ["123456789"], Password = "fixture-a", ArtifactsPurchaseWaitingTask = new() { SpecifiedTaskName = "原房间等待" } };
        var target = new AssistantRoomProfile { Id = "b", Name = "乙", RoomCode = "B11111", ServerUrl = active.ServerUrl,
            TeamUids = ["123456789"], Password = "fixture-b", RoomType = ControlRoomType.Purchase,
            ArtifactsPurchaseWaitingTask = new() { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskName = "旧入口" } };
        var config = new AssistConfig { PlayerUid = "123456789", ClientInstanceId = Guid.NewGuid().ToString("N"),
            StandaloneMode = true, RoomProfiles = [active, target], ActiveRoomProfileId = active.Id, LocalRoomProfileId = active.Id };
        active.ApplyTo(config);
        var vm = new MainViewModel();
        var manager = new AssistConfigManager();
        var path = Path.Combine(AssistantDataDirectory.Root, "purchase-editor-" + config.ClientInstanceId + ".json");
        typeof(AssistConfigManager).GetField("_configPath", flags)!.SetValue(manager, path);
        typeof(MainViewModel).GetField("_config", flags)!.SetValue(vm, config);
        typeof(MainViewModel).GetField("_configManager", flags)!.SetValue(vm, manager);
        var store = new WorkflowStore(WorkflowStore.DefaultFlowsDir());
        var flow = new WorkflowDocument { Name = "候场计划", Nodes = [new() { NodeId = "last", Kind = "control.end" }] };
        var version = store.Save(flow, null);
        try
        {
            Assert.True(manager.TrySave(config));
            var method = typeof(MainViewModel).GetMethod("ExecuteMistletoeWebAsync", flags)!;
            async Task<JsonObject> Web(string op, object? payload = null, string? revision = null, string? instance = null)
            {
                var request = new JsonObject { ["operation"] = op, ["targetInstanceId"] = instance ?? config.ClientInstanceId,
                    ["requestId"] = Guid.NewGuid().ToString("N"), ["expectedMachineId"] = HostMachineIdentity.Current,
                    ["payload"] = JsonSerializer.SerializeToNode(payload), ["expectedRevision"] = revision };
                var response = await (Task<object>)method.Invoke(vm, [request, "bridge", true, CancellationToken.None])!;
                return JsonSerializer.SerializeToNode(response)!.AsObject();
            }
            Task<RemoteCenterReply> Remote(string op, object payload, string? revision = null) =>
                vm.ExecuteRoomOrchestrationRemoteOperationAsync(new RemoteCenterRequest { Operation = op,
                    TargetInstanceId = config.ClientInstanceId, PayloadJson = JsonSerializer.Serialize(payload), ExpectedRevision = revision });
            async Task<RemoteOrchestrationEdit> ReadEdit() => JsonSerializer.Deserialize<RemoteOrchestrationEdit>(
                (await Remote("room.orchestration.edit", target.Id)).PayloadJson!)!;
            var opened = await ReadEdit();
            Assert.True(opened.Snapshot.CanEditPurchaseWaitingTask);
            Assert.Equal("旧入口", JsonSerializer.Deserialize<TaskConflictPolicySettings>(opened.Snapshot.PurchaseWaitingTaskJson)!.SpecifiedTaskName);
            var before = await Web("room.profiles.get");
            var revision = before["revision"]!.GetValue<string>();
            var directory = await Remote("room.orchestration.catalog", new RemoteOrchestrationCatalogRequest(target.Id, "workflow", "", flow.WorkflowId!));
            var catalog = JsonSerializer.Deserialize<CompletionTargetCatalog>(directory.PayloadJson!)!;
            Assert.Equal(version, catalog.Target!.Revision);
            var node = Assert.Single(catalog.Target.Nodes);
            var waiting = new TaskConflictPolicySettings { Policy = TaskConflictPolicy.RunSpecified, SpecifiedTaskType = "workflow",
                SpecifiedTaskName = flow.Name, SpecifiedWorkflowId = flow.WorkflowId!, SpecifiedConfigRevision = version,
                SpecifiedStartMode = "node", SpecifiedStartTaskId = node.TaskId, SpecifiedStartTaskName = node.Name, SpecifiedTaskPriority = 17 };
            var save = new RemoteOrchestrationSaveRequest(target.Id, new() { PurchaseWaitingTask = waiting }, null);
            var reply = await Remote("room.orchestration.save", save, opened.Revision);
            Assert.True(reply.Status == "ok", reply.Message);
            Assert.Equal(JsonSerializer.Serialize(waiting), (await ReadEdit()).Snapshot.PurchaseWaitingTaskJson);
            Assert.Equal("rejected", (await Remote("room.orchestration.save", save, opened.Revision)).Status);
            var draft = new { profileId = target.Id, name = target.Name, note = target.Note, serverUrl = target.ServerUrl,
                roomCode = target.RoomCode, memberUids = target.TeamUids, expectedPlayers = target.ExpectedHoeingPlayers,
                purchaseWaitingTask = waiting };
            var current = await Web("room.profiles.get");
            var latest = current["revision"]!.GetValue<string>();
            Assert.NotEqual(revision, latest);
            Assert.Equal("rejected", (await Web("room.profiles.save", draft, revision))["status"]!.GetValue<string>());
            Assert.Equal("rejected", (await Web("room.profiles.save", draft, latest, "another-executor"))["status"]!.GetValue<string>());
            waiting.SpecifiedConfigRevision = "outdated";
            Assert.Equal("rejected", (await Web("room.profiles.save", draft, latest))["status"]!.GetValue<string>());
            waiting.SpecifiedConfigRevision = version;
            waiting.SpecifiedStartTaskId = "removed";
            Assert.Equal("rejected", (await Web("room.profiles.save", draft, latest))["status"]!.GetValue<string>());
            waiting.SpecifiedStartTaskId = waiting.SpecifiedStartTaskName = "";
            waiting.SpecifiedStartMode = "beginning";
            var saved = await Web("room.profiles.save", draft, latest);
            Assert.True(saved["status"]!.GetValue<string>() == "ok", saved["message"]?.GetValue<string>());
            var readback = JsonSerializer.Deserialize<AssistConfig>(manager.ReadRawJson())!;
            Assert.Equal(active.Id, readback.ActiveRoomProfileId);
            Assert.Equal("原房间等待", readback.ActiveRoomProfile!.ArtifactsPurchaseWaitingTask!.SpecifiedTaskName);
            Assert.Equal(JsonSerializer.Serialize(waiting), JsonSerializer.Serialize(readback.RoomProfiles.Single(p => p.Id == target.Id).ArtifactsPurchaseWaitingTask));
            config.RoomProfiles.Single(p => p.Id == target.Id).ArtifactsPurchaseSettings = new([config.PlayerUid]);
            Assert.False((await ReadEdit()).Snapshot.CanEditPurchaseWaitingTask);
            Assert.Equal("rejected", (await Web("room.profiles.save", draft, saved["revision"]!.GetValue<string>()))["status"]!.GetValue<string>());
        }
        finally
        {
            File.Delete(Path.Combine(store.RootDirectory, flow.WorkflowId + ".flow.json"));
            File.Delete(path);
        }
    }

    [Fact]
    public void FinalWaitShowsNamesUidFallbackAndLocalDeadlineAndRejectsStaleDialog()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        var vm = new MainViewModel();
        var room = new AssistantRoomProfile { Id = "purchase", RoomCode = "ROOM-A" };
        var config = new AssistConfig { RoomProfiles = [room], ActiveRoomProfileId = room.Id, TeamUids = ["1", "2", "3", "4", "5", "6", "7"] };
        typeof(MainViewModel).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, config);
        vm.Members.Add(new() { PlayerUid = "2", PlayerName = "待到主号" });
        var deadline = new DateTime(2026, 12, 15, 13, 16, 14, DateTimeKind.Utc);
        var wait = new PurchaseFinalWait("batch", deadline, ["2", "4"], "server-confirmation");
        var view = new PurchaseRoomView("batch", null, false, [new("2", "main", "Waiting"), new("4", "main", "Waiting")],
            WaitUntilUtc: deadline, WaitReason: "最终等待主号 2、4", FinalWait: wait);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Publish(vm, view);
        Assert.True(vm.HasPurchaseFinalWait);
        Assert.True(vm.CanEndPurchaseFinalWait);
        Assert.Contains(nameof(vm.PurchaseFinalWaitText), changed);
        Assert.Contains("待到主号（2）、4", vm.PurchaseFinalWaitText);
        Assert.Contains(deadline.ToLocalTime().ToString("MM-dd HH:mm:ss"), vm.PurchaseFinalWaitText);
        Assert.True(vm.IsCurrentPurchaseFinalWait(wait with { MainUids = ["2", "4"] }));
        Assert.False(vm.IsCurrentPurchaseFinalWait(wait with { MainUids = ["4"] }));
        Assert.False(vm.IsCurrentPurchaseFinalWait(wait with { BatchId = "old" }));
        Assert.False(vm.IsCurrentPurchaseFinalWait(wait with { WaitUntilUtc = deadline.AddMinutes(1) }));
        Assert.False(vm.IsCurrentPurchaseFinalWait(wait with { ConfirmationId = "old" }));

        vm.Members[0].Online = true;
        Assert.False(vm.IsCurrentPurchaseFinalWait(wait));
        Assert.False(vm.CanEndPurchaseFinalWait);
        vm.Members[0].Online = false;
        Publish(vm, view with { ActiveRounds = [new("round", "1", ["5"])] });
        Assert.False(vm.CanEndPurchaseFinalWait);
        Publish(vm, view with { FinalWait = wait with { MainUids = ["2", "2"] } });
        Assert.False(vm.CanEndPurchaseFinalWait);
        Publish(vm, view with { FinalWait = wait with { MainUids = ["2", "7"] } });
        Assert.False(vm.CanEndPurchaseFinalWait);
        Publish(vm, view with { FinalWait = wait with { ConfirmationId = null } });
        Assert.True(vm.HasPurchaseFinalWait);
        Assert.False(vm.CanEndPurchaseFinalWait);
        Assert.False(vm.IsCurrentPurchaseFinalWait(wait));
        Publish(vm, view with { FinalWait = null }); // 旧版服务器不具备人工结束能力。
        Assert.False(vm.HasPurchaseFinalWait);
        Assert.False(vm.CanEndPurchaseFinalWait);
        Publish(vm, view with { Ended = true });
        Assert.Empty(vm.PurchaseFinalWaitText);
        Assert.False(vm.CanEndPurchaseFinalWait);
    }
}
