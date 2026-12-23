using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class HolderPurchaseTests
{
    [Fact]
    public void PurchaseHolderWaitRechecksEveryTargetAfterDisconnectAndUnknownReceipt()
    {
        var a = new HolderLaunchRow("a", "online", RequestId: "start-a", Ready: true);
        var b = new HolderLaunchRow("b", "started", RequestId: "start-b");
        var initial = new HolderLaunchRoomReply(Rows: [a, b]);
        var wait = new MainViewModel.ManagedHolderWait("start", ["a", "b"], initial);
        wait.Observe(initial);
        Assert.Equal("b", Assert.Single(wait.Pending));
        wait.Observe(null);
        Assert.True(wait.Pending.SetEquals(["a", "b"]));
        b = b with { Status = "online", Ready = true };
        wait.Observe(new(Rows: [a with { Status = "unknown", Ready = false }, b]));
        Assert.Equal("a", Assert.Single(wait.Pending));
        wait.Observe(new(Rows: [a with { Ready = false }, b]));
        Assert.Equal("a", Assert.Single(wait.Pending));
        wait.Observe(new(Rows: [a, b]));
        Assert.Empty(wait.Pending);
        Assert.Empty(wait.Failed);
    }

    [Fact]
    public void PurchaseWaitCannotCountAReplacementRequestAsTheOriginalStart()
    {
        var a = new HolderLaunchRow("a", "online", RequestId: "original", Ready: true);
        var b = new HolderLaunchRow("b", "online", RequestId: "other");
        var initial = new HolderLaunchRoomReply(Rows: [a, b]);
        var wait = new MainViewModel.ManagedHolderWait("start", ["a", "b"], initial);
        wait.Observe(initial);
        wait.Observe(new(Rows: [a with { RequestId = "replacement" }, b with { Ready = true }]));
        Assert.Empty(wait.Pending);
        Assert.Equal("a", Assert.Single(wait.Failed).Key);
    }

    [Fact]
    public void OnlyExplicitStartCanConfirmTheSamePendingAutomaticSignupOnce()
    {
        var state = new ArtifactsPurchaseLocalState
        {
            OnlineGeneration = 8, LastGeneration = 8, AutomaticHolderGeneration = 8, RegistrationPending = true
        };
        var request = new HolderInstruction("start-a", "start", "a", "room", "offline", false, false, true);
        Assert.False(MainViewModel.ConfirmManualHolderStart(state, request with { Automatic = true }, 8));
        Assert.False(MainViewModel.ConfirmManualHolderStart(state, request, 7));
        state.Revoked = true;
        Assert.False(MainViewModel.ConfirmManualHolderStart(state, request, 8));
        Assert.Equal(8, state.AutomaticHolderGeneration);
        state.Revoked = false;
        Assert.True(MainViewModel.ConfirmManualHolderStart(state, request, 8));
        Assert.Null(state.AutomaticHolderGeneration);
        Assert.Equal(8, state.OnlineGeneration);
        Assert.True(state.RegistrationPending);
        Assert.False(MainViewModel.ConfirmManualHolderStart(state, request, 8));
    }

    [Fact]
    public void PurchaseHolderDoesNotReportReadyForAnOldIdentityPendingRegistrationOrRevokedIntent()
    {
        var state = new ArtifactsPurchaseLocalState { Identity = "room/a", OnlineGeneration = 8, LastGeneration = 8 };
        var holder = new PurchaseMemberView("a", "holder", "waiting", Registered: true);
        bool Ready(PurchaseMemberView member, int generation = 8, bool ended = false) =>
            MainViewModel.PurchaseHolderRegistered(state, "room/a", new("batch", null, ended, [member]), "a", generation);
        Assert.True(Ready(holder));
        Assert.False(Ready(holder, generation: 7));
        Assert.False(Ready(holder with { Registered = false }));
        Assert.False(Ready(holder with { State = "Recovering" })); // 原登记仍有效，但新连接的当前回执未恢复。
        Assert.False(Ready(holder with { Role = "main" }));
        Assert.False(Ready(holder with { Uid = "b" }));
        state.RegistrationPending = true;
        Assert.False(Ready(holder));
        Assert.False(Ready(holder, ended: true));
        state.RegistrationPending = false;
        Assert.True(Ready(holder with { Registered = false }, ended: true)); // 已确认重新待命，上批历史保持不变。
        state.Revoked = true;
        Assert.False(Ready(holder));
        state.Revoked = false;
        state.Identity = "another-room/a";
        Assert.False(Ready(holder));
    }
}
