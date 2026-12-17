using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using BgiCoordinatorServer.Services;
using Mistletoe.Shared;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public class AdminMonitorTests
{
    [Fact]
    public void Snapshot_ShowsConnectedControlRoomBeforeGameplayRoomExists()
    {
        var manager = new RoomManager();
        manager.AddToControlRoom("CTRL_TEAM01", "assistant-connection", "10001", "甲");

        var snapshot = RoomMonitorSnapshot.Create(manager, DateTime.UtcNow, TimeSpan.FromSeconds(120));

        Assert.Equal(0, snapshot.TotalRoomCount);
        Assert.Equal(1, snapshot.ConnectedControlRoomCount);
        Assert.Equal(1, snapshot.ConnectedControlMemberCount);
        var room = Assert.Single(snapshot.ControlRooms);
        Assert.Equal("TEAM01", room.Code);
        Assert.Equal("甲", Assert.Single(room.Members).Name);

        manager.RemoveFromControlRoom("CTRL_TEAM01", "assistant-connection");
        snapshot = RoomMonitorSnapshot.Create(manager, DateTime.UtcNow, TimeSpan.FromSeconds(120));
        Assert.Equal(0, snapshot.ConnectedControlRoomCount);
        Assert.Empty(snapshot.ControlRooms);
    }

    [Fact]
    public void Snapshot_ShowsStartedRoomMembersDurationAndRouteProgress()
    {
        var now = DateTime.UtcNow;
        var manager = new RoomManager();
        var code = manager.CreateRoom("host-connection", "房主", playerUid: "10001", expectedPlayerCount: 2);
        var room = manager.GetRoom(code)!;
        lock (room)
        {
            room.IsStarted = true;
            room.StartedAtUtc = now.AddMinutes(-42);
            room.CurrentWorldRound = 2;
            room.HostRouteListUploaded = true;
            room.HostRouteList = ["路线一", "路线二", "路线三"];
            room.Players[0].CurrentRouteIndex = 1;
            room.Players[0].LastHeartbeat = now.AddSeconds(-5);
        }

        var snapshot = RoomMonitorSnapshot.Create(manager, now, TimeSpan.FromSeconds(120));

        Assert.Equal(1, snapshot.TotalRoomCount);
        Assert.Equal(1, snapshot.StartedRoomCount);
        Assert.Equal(1, snapshot.OnlineMemberCount);
        var displayedRoom = Assert.Single(snapshot.Rooms);
        Assert.Equal("started", displayedRoom.Status);
        Assert.Equal(now.AddMinutes(-42), displayedRoom.StartedAtUtc);
        Assert.Equal(2, displayedRoom.WorldRound);
        Assert.Equal(3, displayedRoom.TotalRoutes);
        var member = Assert.Single(displayedRoom.Members);
        Assert.Equal("房主", member.Name);
        Assert.Equal("10001", member.Uid);
        Assert.Equal(2, member.RouteNumber);
    }

    [Fact]
    public void Snapshot_DoesNotCountStaleOrReconnectingMembersAsOnline()
    {
        var now = DateTime.UtcNow;
        var manager = new RoomManager();
        var code = manager.CreateRoom("host-connection", "房主", playerUid: "10001");
        var room = manager.GetRoom(code)!;
        lock (room)
        {
            room.IsStarted = true;
            room.StartedAtUtc = now.AddMinutes(-10);
            room.Players[0].LastHeartbeat = now.AddMinutes(-3);
            room.Players[0].CurrentRouteIndex = 1;
            room.HostRouteListUploaded = true;
            room.HostRouteList = ["一", "二"];
        }

        var snapshot = RoomMonitorSnapshot.Create(manager, now, TimeSpan.FromSeconds(120));
        Assert.Equal(0, snapshot.StartedRoomCount);
        Assert.Equal(1, snapshot.DisconnectedRoomCount);
        Assert.Null(Assert.Single(Assert.Single(snapshot.Rooms).Members).RouteNumber);

        lock (room)
        {
            room.Players[0].LastHeartbeat = now;
            room.GracePendingMembers["host-connection"] = now.AddSeconds(30);
        }
        snapshot = RoomMonitorSnapshot.Create(manager, now, TimeSpan.FromSeconds(120));
        Assert.Equal(0, snapshot.OnlineMemberCount);
        Assert.True(Assert.Single(Assert.Single(snapshot.Rooms).Members).Reconnecting);
    }

    [Fact]
    public void Snapshot_FirstStartedWorldIsShownAsRoundOne()
    {
        var now = DateTime.UtcNow;
        var manager = new RoomManager();
        var code = manager.CreateRoom("host-connection", "房主");
        var room = manager.GetRoom(code)!;
        lock (room)
        {
            room.IsStarted = true;
            room.StartedAtUtc = now;
            room.Players[0].LastHeartbeat = now;
        }

        Assert.Equal(1, Assert.Single(RoomMonitorSnapshot.Create(manager, now,
            TimeSpan.FromSeconds(120)).Rooms).WorldRound);
    }

    [Fact]
    public void Snapshot_ShowsPurchaseHandoffIndependentCleanupAndPersonalTerminalResults()
    {
        var now = DateTime.UtcNow;
        var auth = new ControlRoomAuth();
        string[] mains = ["10001", "10002", "10003", "10004"], holders = ["20001", "20002", "20003"];
        var code = auth.Create("fixture-password", mains[0], [.. mains, .. holders]).RoomCode;
        auth.UpdatePurchaseRoom(code, true, new PurchaseRoomSettings([.. holders]));
        auth.RememberMemberName(code, mains[0], "主号甲");
        var manager = new RoomManager();
        var group = "CTRL_" + code;
        manager.AddToControlRoom(group, "waiting-main", mains[1], "主号乙", initialStatus: new ControlStatus
        {
            BgiStatus = "running", TaskStatusAvailable = true, TaskRunning = true,
            CurrentTaskName = "普通任务", CurrentTaskGroupName = "轮候配置组"
        });
        manager.AddToControlRoom(group, "current-main", mains[2], "主号丙");
        manager.AddToControlRoom(group, "holder-x", holders[0], "小号甲");
        manager.AddToControlRoom(group, "holder-y", holders[1], "小号乙");
        manager.AddToControlRoom(group, "holder-z", holders[2], "小号丙");
        manager.AddToControlRoom("CTRL_LEGACY", "old-assistant", "30001", "锄地成员", initialStatus: new ControlStatus { AutoHoeingRunning = true });
        var view = new PurchaseRoomView("batch", mains[2], false,
            [new(mains[0], "main", "Finishing", Wholesale: "A"), new(mains[1], "main", "Waiting"),
             new(mains[2], "main", "Collecting"), new(mains[3], "main", "SkippedWholesaleB", "wholesale_extra_b", "B", true),
             new(holders[0], "holder", "Positioned"), new(holders[1], "holder", "Releasing"), new(holders[2], "holder", "Released")],
             BatchStartedAtUtc: now.AddMinutes(-10), CurrentRoundId: "batch:2");
        var purchases = new Dictionary<string, PurchaseRoomView> { [code] = view };

        var snapshot = RoomMonitorSnapshot.Create(manager, now, TimeSpan.FromMinutes(2), auth: auth, purchaseRooms: purchases);
        var room = snapshot.ControlRooms.Single(r => r.Code == code);
        Assert.Equal("purchase", room.Purpose);
        Assert.Equal(mains[2], room.Purchase!.CurrentHostUid);
        Assert.Equal("batch:2", room.Purchase.CurrentRoundId);
        Assert.Equal(7, room.MemberCount);
        Assert.Equal(5, room.OnlineCount);
        Assert.False(room.AutoHoeingRunning);
        Assert.Equal(new RoomMonitorPurchaseSummary(4, 1, 0, 1, 0, 0), room.PurchaseSummary);
        var firstMain = room.Members.Single(m => m.Uid == mains[0]);
        Assert.Equal("主号甲", firstMain.Name);
        Assert.False(firstMain.Online);
        Assert.Equal("Finishing", firstMain.Purchase!.State);
        var waiting = room.Members.Single(m => m.Uid == mains[1]);
        Assert.Equal("Waiting", waiting.Purchase!.State);
        Assert.Equal(true, waiting.TaskRunning);
        Assert.Equal("普通任务", waiting.CurrentTaskName);
        Assert.Null(room.Members.Single(m => m.Uid == mains[2]).TaskRunning);
        Assert.True(room.Members.Single(m => m.Uid == mains[3]).Purchase!.CompletionActionRequested);
        Assert.Equal("Released", room.Members.Single(m => m.Uid == holders[2]).Purchase!.State);
        Assert.Equal(0, snapshot.StartedRoomCount);
        Assert.Equal(2, snapshot.ConnectedControlRoomCount);
        Assert.Equal(6, snapshot.ConnectedControlMemberCount);
        var oldRoom = snapshot.ControlRooms.Single(r => r.Code == "LEGACY");
        Assert.Equal("hoeing", oldRoom.Purpose);
        Assert.True(oldRoom.AutoHoeingRunning);
        Assert.Null(oldRoom.Purchase);

        purchases[code] = view with { Members = view.Members.Select(m => m.Uid == mains[0] ? m with { State = "Succeeded" } : m).ToArray() };
        room = RoomMonitorSnapshot.Create(manager, now, TimeSpan.FromMinutes(2), auth: auth, purchaseRooms: purchases)
            .ControlRooms.Single(r => r.Code == code);
        Assert.Equal(new RoomMonitorPurchaseSummary(4, 2, 1, 1, 0, 0), room.PurchaseSummary);
        Assert.Equal(mains[2], room.Purchase!.CurrentHostUid);
        Assert.Equal("Succeeded", room.Members.Single(m => m.Uid == mains[0]).Purchase!.State);
    }

    [Fact]
    public void Snapshot_AllSkippedPurchaseStaysVisibleOfflineAndNeverCountsAsCollectionSuccess()
    {
        var auth = new ControlRoomAuth();
        string[] mains = ["10001", "10002", "10003", "10004"], holders = ["20001", "20002", "20003"];
        var code = auth.Create("fixture-password", mains[0], [.. mains, .. holders]).RoomCode;
        auth.UpdatePurchaseRoom(code, true, new PurchaseRoomSettings([.. holders]));
        var now = DateTime.UtcNow;
        var result = new PurchaseRoomView("batch", null, true,
            mains.Select(uid => new PurchaseMemberView(uid, "main", "SkippedWholesaleB"))
                .Concat(holders.Select(uid => new PurchaseMemberView(uid, "holder", "waiting"))).ToArray(),
            BatchStartedAtUtc: now.AddDays(-1), BatchEndedAtUtc: now);
        var purchases = new Dictionary<string, PurchaseRoomView> { [code] = result };

        var snapshot = RoomMonitorSnapshot.Create(new RoomManager(), now, TimeSpan.FromMinutes(2), auth: auth, purchaseRooms: purchases);
        var room = Assert.Single(snapshot.ControlRooms);
        Assert.Equal("purchase", room.Purpose);
        Assert.Equal(0, room.OnlineCount);
        Assert.Equal(7, room.MemberCount);
        Assert.All(room.Members, member => Assert.False(member.Online));
        Assert.Equal(new RoomMonitorPurchaseSummary(4, 4, 0, 4, 0, 0), room.PurchaseSummary);
        Assert.True(room.Purchase!.Ended);
        Assert.Null(room.Purchase.CurrentHostUid);
        Assert.Equal(0, snapshot.TotalRoomCount);
        Assert.Equal(0, snapshot.ConnectedControlRoomCount);
        purchases[code] = result with { BatchEndedAtUtc = now.AddDays(-1) };
        Assert.Empty(RoomMonitorSnapshot.Create(new RoomManager(), now, TimeSpan.FromMinutes(2), auth: auth, purchaseRooms: purchases).ControlRooms);
        purchases[code] = result;

        // If this room later binds hoeing, the same saved purchase result is history, not current room purpose or a hoeing run.
        auth.UpdatePurchaseRoom(code, false, null);
        room = Assert.Single(RoomMonitorSnapshot.Create(new RoomManager(), now, TimeSpan.FromMinutes(2), auth: auth, purchaseRooms: purchases).ControlRooms);
        Assert.Equal("hoeing", room.Purpose);
        Assert.Equal(result, room.Purchase);
        Assert.Empty(room.Members);
        Assert.False(room.AutoHoeingRunning);
    }

    [Fact]
    public void PurchaseSummary_CountsPartialFailedNotExecutedAndCancelledWithoutFalseCompletions()
    {
        var view = new PurchaseRoomView("batch", null, true,
            [new("a", "main", "Partial"), new("b", "main", "Failed"), new("c", "main", "NotExecuted"),
             new("d", "main", "Cancelled"), new("x", "holder", "Released")]);
        var summary = RoomMonitorPurchaseSummary.Create(view)!;
        Assert.Equal(new RoomMonitorPurchaseSummary(4, 4, 0, 0, 3, 1) { PartialCount = 1, FailedCount = 1 }, summary);
        Assert.Equal(1, summary.NotExecutedCount);
        Assert.Equal(0, summary.PendingCount);
    }

    [Fact]
    public void PurchaseRoom_DoesNotDisplayOneInstancesTaskForAnotherWithTheSameUid()
    {
        var auth = new ControlRoomAuth();
        var code = auth.Create("fixture-password", "10001", ["10001", "20001", "20002", "20003"]).RoomCode;
        auth.UpdatePurchaseRoom(code, true, new(["20001", "20002", "20003"]));
        var manager = new RoomManager();
        foreach (var instance in new[] { "a", "b" })
            manager.AddToControlRoom("CTRL_" + code, instance, "10001", "主号", instance,
                initialStatus: new ControlStatus { BgiStatus = "running", TaskStatusAvailable = true, TaskRunning = true, CurrentTaskName = instance });
        var snapshot = RoomMonitorSnapshot.Create(manager, DateTime.UtcNow, TimeSpan.FromMinutes(2), auth: auth);
        var members = Assert.Single(snapshot.ControlRooms).Members.Where(m => m.Uid == "10001").ToArray();
        Assert.NotEmpty(members);
        Assert.All(members, member =>
        {
            Assert.Equal("unknown", member.PurchaseReadiness);
            Assert.Null(member.CurrentTaskName);
            Assert.Null(member.TaskRunning);
        });
    }

    [Fact]
    public void PurchaseSummary_OnlyCountsParticipantsAndDoesNotLetAnEarlierAttemptSettleARetry()
    {
        var view = new PurchaseRoomView("batch", null, true,
            [new("a", "main", "Partial"), new("b", "main", "Succeeded"), new("c", "main", "Cancelled"),
             new("d", "main", "idle"), new("x", "holder", "Released")]);
        var summary = RoomMonitorPurchaseSummary.Create(view)!;
        Assert.Equal(4, summary.RoomMainCount);
        Assert.Equal(3, summary.MainCount);
        Assert.Equal(3, summary.SettledCount);
        Assert.Equal(0, summary.PendingCount);
        Assert.Equal(1, summary.CompletedCount);
        Assert.Equal(1, summary.PartialCount);
        var retry = view with { Ended = false, Members = [new("a", "main", "Waiting", Participating: true),
            new("b", "main", "Waiting", Participating: false)] };
        var active = RoomMonitorPurchaseSummary.Create(retry,
            [new("a", 1, (int)ArtifactsGroupPurchaseOutcome.Cancelled, "manual_stop")])!;
        Assert.Equal(1, active.MainCount);
        Assert.Equal(0, active.CancelledCount);
        Assert.Equal(1, active.PendingCount);
    }

    [Fact]
    public void PurchaseHistory_ReadsPriorAttemptsFromSavedSnapshotsWithoutCountingOnePersonTwice()
    {
        var root = Path.Combine(Path.GetTempPath(), "bgi-purchase-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            var auth = new ControlRoomAuth(root);
            var ended = DateTime.UtcNow;
            var view = new PurchaseRoomView(Guid.NewGuid().ToString("N"), null, true,
                [new("10001", "main", "idle"), new("10002", "main", "Succeeded"), new("10003", "main", "idle")]);
            auth.SavePurchaseHistory(new("123456", view, ended),
                [new("10001") { RoundNumber = 1, Outcome = ArtifactsGroupPurchaseOutcome.Cancelled, Reason = "manual_stop" },
                 new("10002") { RoundNumber = 2, Outcome = ArtifactsGroupPurchaseOutcome.Partial, Reason = "旧轮缺项" },
                 new("10002") { RoundNumber = 3, Outcome = ArtifactsGroupPurchaseOutcome.Cancelled }]);
            var saved = Assert.Single(new ControlRoomAuth(root).ReadPurchaseHistory(RoomLogArchive.GetDate(ended)));
            var batch = new AdminMonitorRoutes.AdminPurchaseHistoryBatch(saved.View, saved.EndedAtUtc, saved.PreviousMains);
            Assert.Equal(3, batch.PreviousMains!.Count);
            Assert.Equal(new PurchasePastAttempt("10002", 2, (int)ArtifactsGroupPurchaseOutcome.Partial, "旧轮缺项"), batch.PreviousMains[1]);
            Assert.Equal(new RoomMonitorPurchaseSummary(2, 2, 1, 0, 0, 1) { RoomMainCount = 3 }, batch.Summary);
            Assert.Equal("idle", batch.View.Members[0].State);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task AutoPurchaseRoom_RejectsWebHoeingBeforeAdmissionAndAllowsItAfterRebinding()
    {
        var auth = new ControlRoomAuth();
        var code = auth.Create("fixture-password", "10001", ["10001", "20001", "20002", "20003"]).RoomCode;
        auth.UpdatePurchaseRoom(code, true, new(["20001", "20002", "20003"]));
        Assert.Equal(ControlRoomType.Auto, auth.GetPurchaseRoom(code).RoomType);
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        var client = GatewayHandlerContext.V3("executor");
        await h.Dispatcher.DispatchAsync(client, GatewayTestHarness.HelloEnvelope());
        Assert.True((await h.Ops.JoinControlRoomAsync(client, code, "fixture-password", "10001", "主号",
            ["10001", "20001", "20002", "20003"], clientInstanceId: "assistant")).Success);
        await h.Ops.ReportControlStatusAsync(client, new ControlStatus { RoomCode = code, PlayerUid = "10001",
            OnlineHoeingGroupNames = ["锄地"], OnlineHoeingGroupTypes = ["group"] });
        var browser = GatewayHandlerContext.V3("browser");
        await h.Dispatcher.DispatchAsync(browser, GatewayTestHarness.HelloEnvelope());
        Assert.True((await h.Ops.JoinControlRoomAsync(browser, code, "fixture-password", "web_browser", "主号")).Success);
        var reply = await h.Dispatcher.DispatchAsync(browser, new GatewayEnvelope
        {
            Type = "command", Name = GatewayProtocol.Names.ControlBatchBegin, RequestId = Guid.NewGuid().ToString("N"),
            Payload = GatewayEnvelope.ToPayload(new { requestId = "web_hoeing_test", targetUids = new[] { "10001" } })
        });
        Assert.Contains("团购房间", reply.Payload!["error"]!["message"]!.GetValue<string>());
        Assert.Null(h.Ops.CurrentCoordinatedBatch(client));
        auth.UpdatePurchaseRoom(code, false, null);
        Assert.False(h.Ops.IsPurchaseRoom("CTRL_" + code));
        Assert.NotNull(await h.Ops.BeginManualCoordinatedBatchAsync(client, "after-rebind", ["10001"], null));
    }

    [Theory]
    [InlineData("SoloTask", true)]
    [InlineData("Javascript", false)]
    public async Task AutoPurchaseRoom_BeforeFirstSyncChecksTheNativeTaskAndNeverInfersFromName(string kind, bool purchase)
    {
        var auth = new ControlRoomAuth();
        var code = auth.Create("fixture-password", "10001", ["10001"]).RoomCode;
        var h = new GatewayTestHarness(controlRoomAuth: auth);
        var executor = GatewayHandlerContext.Legacy("assistant");
        Assert.True((await h.Ops.JoinControlRoomAsync(executor, code, "fixture-password", "10001", "主号", ["10001"], clientInstanceId: "executor")).Success);
        await h.Ops.ReportControlStatusAsync(executor, new ControlStatus { RoomCode = code, PlayerUid = "10001", BgiStatus = "running",
            OnlineHoeingGroupNames = ["绑定组"], OnlineHoeingGroupTypes = ["group"],
            ConfigGroupTasksWithStatus = new() { ["绑定组"] = [new { name = "狗粮团购", type = kind }] } });
        if (purchase)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Ops.BeginManualCoordinatedBatchAsync(executor, "start", ["10001"], null));
            Assert.Equal("hoeing_room_type_purchase", error.Message);
            Assert.Null(h.Ops.CurrentCoordinatedBatch(executor));
        }
        else Assert.NotNull(await h.Ops.BeginManualCoordinatedBatchAsync(executor, "start", ["10001"], null));
    }

    [Fact]
    public void RoomManagement_FiltersIdleRegisteredPurchaseByPurposeAndPreservesLegacyRooms()
    {
        var auth = new ControlRoomAuth();
        string[] uids = ["10001", "10002", "10003", "10004", "20001", "20002", "20003"];
        var purchaseCode = auth.Create("fixture-password", uids[0], uids).RoomCode;
        var hoeingCode = auth.Create("fixture-password", "30001", ["30001"]).RoomCode;
        auth.UpdatePurchaseRoom(purchaseCode, true, new PurchaseRoomSettings([.. uids.Skip(4)], 60, 1200, 600, 300));
        var h = new GatewayTestHarness(controlRoomAuth: auth);

        var purchasePage = h.Ops.SearchRegisteredControlRooms("", 1, 10, "idle", null, null, purpose: "purchase");
        var purchase = Assert.Single(purchasePage.Rooms);
        Assert.Equal(purchaseCode, purchase.RoomCode);
        Assert.Equal("purchase", purchase.Purpose);
        Assert.Equal(2, purchasePage.AllCount);
        Assert.False(purchase.Busy);
        Assert.Equal(uids.Skip(4), purchase.PurchaseSettings!.HolderUids);
        Assert.Equal(600, purchase.PurchaseSettings.HolderPreparationWaitSeconds);
        Assert.Equal(7, purchase.MemberCount);
        var hoeing = Assert.Single(h.Ops.SearchRegisteredControlRooms("", 1, 10, "idle", null, null, purpose: "hoeing").Rooms);
        Assert.Equal(hoeingCode, hoeing.RoomCode);
        Assert.Equal("hoeing", hoeing.Purpose);
        Assert.Null(hoeing.PurchaseSettings);
        Assert.True(h.Ops.DeleteRegisteredControlRoom(hoeingCode).Success);
        Assert.True(h.Ops.DeleteRegisteredControlRoom(purchaseCode).Success);
    }

    [Fact]
    public void RoomManagement_OfflineUnsettledPurchaseRemainsBusyUntilBatchSettles()
    {
        var root = Path.Combine(Path.GetTempPath(), "bgi-monitor-purchase-" + Guid.NewGuid().ToString("N"));
        try
        {
            var auth = new ControlRoomAuth(root);
            string[] mains = ["10001", "10002", "10003", "10004"], holders = ["20001", "20002", "20003"];
            var code = auth.Create("fixture-password", mains[0], [.. mains, .. holders]).RoomCode;
            auth.UpdatePurchaseRoom(code, true, new PurchaseRoomSettings([.. holders]));
            var state = new ArtifactsGroupPurchaseState([.. mains, .. holders], mains, holders);
            var now = DateTime.UtcNow;
            state.Register(mains[0], ArtifactsGroupPurchaseWholesale.A, now);
            Assert.True(state.Started);
            Assert.False(state.IsTerminal);
            void Save() => auth.SavePurchaseState(code, new PurchaseSavedRoom(state.Snapshot(), new(), new(), new(), new(), new(), new(), now));
            Save();

            var restored = new GatewayTestHarness(controlRoomAuth: new ControlRoomAuth(root));
            var room = Assert.Single(restored.Ops.SearchRegisteredControlRooms("", 1, 10, "busy", null, null, purpose: "purchase").Rooms);
            Assert.True(room.Busy);
            Assert.Empty(restored.RoomManager.GetControlRoomPlayers("CTRL_" + code));
            Assert.False(restored.Ops.DeleteRegisteredControlRoom(code).Success);

            state.Stop(now.AddSeconds(1));
            Assert.True(state.IsTerminal);
            Save();
            restored = new GatewayTestHarness(controlRoomAuth: new ControlRoomAuth(root));
            room = Assert.Single(restored.Ops.SearchRegisteredControlRooms("", 1, 10, "idle", null, null, purpose: "purchase").Rooms);
            Assert.False(room.Busy);
            Assert.True(restored.Ops.DeleteRegisteredControlRoom(code).Success);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AdminPassword_IsDisabledUntilStrongSecretIsConfigured()
    {
        Assert.False(new AdminMonitorAccess(null).Enabled);
        Assert.False(new AdminMonitorAccess("too-short").Enabled);
        var access = new AdminMonitorAccess("correct-password-123456");
        Assert.True(access.Enabled);
        Assert.True(access.Verify("correct-password-123456"));
        Assert.False(access.Verify("incorrect-password-123456"));
    }
}
