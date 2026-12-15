using System.Reflection;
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
