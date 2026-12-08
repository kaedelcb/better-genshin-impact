using System.Reflection;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed partial class FourMemberFinishEntryTests
{
    // 人工与任务完成优先：原切房上线登记只是核对不上时，开锄照常进行（记 LOG），
    // 只有用户已停止/取消上线时才拒绝。
    [Fact]
    public Task RoomOnlineContinuationOnlyRejectsUserStopAndOtherwiseStartsFresh() => RunInIsolatedApplicationAsync(async () =>
    {
        const string self = "100000071";
        var vm = new MainViewModel();
        try
        {
            var config = new AssistConfig { PlayerUid = self, PlayerName = "隔离成员", BgiPath = @"C:\BGI\BetterGI.exe" };
            Set(vm, "_config", config);
            var life = (OnlineIntentLifecycle)typeof(MainViewModel)
                .GetField("_intentLifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
            var context = (string)Call(vm, "CurrentControlContext")!;

            async Task<(BgiEpoch? Epoch, long? StopVersion, bool Pending, bool Fresh)> Check(
                OnlineIntentLifecycle.ConfirmedRoomRegistration? registration, bool revoke = false)
            {
                var origin = new OnlineIntentLifecycle.RoomChainOrigin("target-session", new() { ProcessId = 1, StartTicksUtc = 2 },
                    0, _ => Task.CompletedTask, CancellationToken.None) { Registration = registration };
                var generation = life.RaiseLocalIntent("command", null, null, roomChain: origin);
                if (revoke) Assert.True(life.RevokeArmedIntent(generation, "用户停止", expectedRoomChain: origin));
                var task = (Task<(BgiEpoch?, long?, bool, bool)>)Call(vm, "CheckRoomOnlineContinuationAsync", generation, origin)!;
                return await task;
            }

            // 核对不上：BGI 路径变了 / 没有已确认登记 → 照常开锄，不沿用原进程身份，并写明原因。
            var pathChanged = await Check(new(self, @"D:\Other\BetterGI.exe", context, false));
            Assert.True(pathChanged.Fresh);
            Assert.False(pathChanged.Pending);
            Assert.Null(pathChanged.Epoch);
            var unregistered = await Check(null);
            Assert.True(unregistered.Fresh);
            Assert.Contains(vm.CommandLogs, line => line.Contains("BGI 路径与上线登记不一致") && line.Contains("照常开锄"));

            // 用户已取消上线 / 已离开该控制房间 → 仍然拒绝。
            var cancelled = await Check(new(self, config.BgiPath, context, false), revoke: true);
            Assert.False(cancelled.Fresh);
            Assert.False(cancelled.Pending);
            Assert.Null(cancelled.Epoch);
            var otherRoom = await Check(new(self, config.BgiPath, context + "-changed", false));
            Assert.False(otherRoom.Fresh);
            Assert.Null(otherRoom.Epoch);
        }
        finally
        {
            Set(vm, "_disposing", true);
            StopFixtureTimers(vm);
        }
    });
}
