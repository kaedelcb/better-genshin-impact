using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Handler;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.Service;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

[Collection("GlobalUserRoot")]
public sealed class PickupCombatScriptExecutorTests
{
    [Theory]
    [InlineData("万叶 attack(0.08),keydown(E),keyup(E)", true)]
    [InlineData("keypress(F),keypress(F);枫原万叶 e(hold)", true)]
    [InlineData("keypress(F)", false)]
    [InlineData("attack(0.1);万叶 e", false)]
    [InlineData("夜兰 e;万叶 e", false)]
    [InlineData("万叶 wait(1)", false)]
    public void PreSwitchRequiresKazuhaAsFirstActorAfterOptionalPickupKeys(string text, bool expected)
    {
        var script = CombatScriptParser.ParseContext(text, false);
        Assert.Equal(expected, PickupCombatScriptExecutor.StartsWithKazuha(script));
    }

    [Theory]
    [InlineData(1, GIActions.SwitchMember1)]
    [InlineData(2, GIActions.SwitchMember2)]
    [InlineData(3, GIActions.SwitchMember3)]
    [InlineData(4, GIActions.SwitchMember4)]
    public void PreSwitchSendsOnlyOneMappedPressAcrossApproachFrames(int slot, GIActions action)
    {
        var input = new Mock<IInputChannel>(MockBehavior.Strict);
        input.Setup(x => x.SimulateAction(action, KeyType.KeyPress)).Returns(input.Object);
        using var progress = PickupWaypointProgress.TryBegin(1, counting: false)!;
        int active = slot == 1 ? 2 : 1;
        Assert.False(progress.TryPreSwitchKazuha(input.Object, active, slot, 4));
        Assert.True(progress.ActivateCounting());
        Assert.False(progress.TryPreSwitchKazuha(input.Object, -1, slot, 4));
        Assert.False(progress.TryPreSwitchKazuha(input.Object, slot, slot, 4));
        Assert.False(progress.TryPreSwitchKazuha(input.Object, active, 0, 4));
        Assert.False(progress.TryPreSwitchKazuha(input.Object, active, 5, 4));
        Assert.True(progress.TryPreSwitchKazuha(input.Object, active, slot, 4));
        Assert.False(progress.TryPreSwitchKazuha(input.Object, active, slot, 4));
        input.Verify(x => x.SimulateAction(action, KeyType.KeyPress), Times.Once);
        input.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("reached")]
    [InlineData("cancelled")]
    [InlineData("departing")]
    [InlineData("disposed")]
    public void PreSwitchDoesNotSendAfterPickupWindowEnds(string reason)
    {
        using var route = new CancellationTokenSource();
        using var progress = PickupWaypointProgress.TryBegin(1, route.Token)!;
        if (reason == "reached")
        {
            for (var i = 0; i < 3; i++) progress.Observe(new PickupRowObservation(true, []));
            var row = new PickupRowObservation(true, [new PickupVisualRow(563, 0x789CE33256DBE2AC)]);
            progress.Observe(row);
            progress.Observe(row);
            Assert.True(progress.ReachedToken.IsCancellationRequested);
        }
        if (reason == "cancelled") route.Cancel();
        if (reason == "departing") Assert.True(progress.BeginDeparture());
        if (reason == "disposed") progress.Dispose();
        var input = new Mock<IInputChannel>(MockBehavior.Strict);
        Assert.False(progress.TryPreSwitchKazuha(input.Object, 1, 2, 4));
        input.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelDuringWait_ReleasesOnlyKeysOwnedByThisNodeAndKeepsCancellationReason(bool stopRoute)
    {
        var keyboard = new Mock<IKeyboardInput>(MockBehavior.Strict);
        var channel = new Mock<IInputChannel>(MockBehavior.Strict);
        var alreadyHeld = User32.VK.VK_W;
        var pickupHeld = User32.VK.VK_R; // 例如 E 在用户配置中映射到 R。
        channel.SetupGet(x => x.Keyboard).Returns(keyboard.Object);
        channel.Setup(x => x.IsKeyDown(alreadyHeld)).Returns(true);
        channel.Setup(x => x.IsKeyDown(pickupHeld)).Returns(false);
        keyboard.Setup(x => x.KeyDown(alreadyHeld)).Returns(keyboard.Object);
        keyboard.Setup(x => x.KeyDown(pickupHeld)).Returns(keyboard.Object);
        keyboard.Setup(x => x.KeyUp(pickupHeld)).Returns(keyboard.Object);

        using var route = new CancellationTokenSource();
        using var reached = new CancellationTokenSource();
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var advanced = false;
        var running = PickupCombatScriptExecutor.RunWithOwnedInputsAsync(channel.Object, route.Token, reached.Token,
            NullLogger.Instance, async (held, stop) =>
        {
            held.Press(alreadyHeld);
            held.Press(pickupHeld);
            waitStarted.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), stop);
            advanced = true;
        });

        await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (stopRoute) route.Cancel();
        reached.Cancel();

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(stopRoute ? route.Token : reached.Token, canceled.CancellationToken);
        Assert.False(advanced);
        keyboard.Verify(x => x.KeyUp(pickupHeld), Times.Once);
        keyboard.Verify(x => x.KeyUp(alreadyHeld), Times.Never);
    }

    [Fact]
    public async Task ReachedWhileApproachingDoesNotStartSendingNodeCommands()
    {
        var channel = new Mock<IInputChannel>(MockBehavior.Strict);
        using var reached = new CancellationTokenSource();
        reached.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PickupCombatScriptExecutor.RunWithOwnedInputsAsync(channel.Object, CancellationToken.None, reached.Token,
                NullLogger.Instance, (_, _) => throw new InvalidOperationException("达标后不应开始策略动作")));

        Assert.Equal(reached.Token, error.CancellationToken);
        channel.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidMoveCommandDoesNotAbortRouteUnlessOwnedKeyCannotBeReleased(bool releaseFails)
    {
        var keyboard = new Mock<IKeyboardInput>(MockBehavior.Strict);
        var channel = new Mock<IInputChannel>(MockBehavior.Strict);
        var key = User32.VK.VK_E;
        channel.SetupGet(x => x.Keyboard).Returns(keyboard.Object);
        channel.Setup(x => x.IsKeyDown(key)).Returns(false);
        keyboard.Setup(x => x.KeyDown(key)).Returns(keyboard.Object);
        var keyUp = keyboard.Setup(x => x.KeyUp(key));
        var releaseError = new InvalidOperationException("松键失败");
        if (releaseFails)
            keyUp.Throws(releaseError);
        else
            keyUp.Returns(keyboard.Object);

        var badCommand = new CombatCommand("万叶", "moveby(foo,0)");
        var running = PickupCombatScriptExecutor.RunWithOwnedInputsAsync(channel.Object, CancellationToken.None,
            CancellationToken.None, NullLogger.Instance, (held, _) =>
            {
                held.Press(key);
                badCommand.Execute(avatar: null!); // 解析坐标时抛错，尚未发送移动操作。
                return Task.CompletedTask;
            });

        if (releaseFails)
        {
            var error = await Assert.ThrowsAsync<AggregateException>(() => running);
            Assert.Same(releaseError, Assert.Single(error.InnerExceptions));
        }
        else
        {
            Assert.False(await running);
        }

        keyboard.Verify(x => x.KeyUp(key), Times.Once);
    }

    [Fact]
    public async Task CommandErrorAtPickupNodeReleasesTheKeyAndRetiresObservationWithoutSkippingTheNextPoint()
    {
        Waypoint[] segment =
        [
            new() { Type = "target", Action = "combat_script", PickupTargetCount = new PickupTarget(99, 1) },
            new(),
            new()
        ];
        var plannedResume = PickupWaypointSkipDecisions.GetResumeIndex(segment, 0, 1);
        Assert.Equal(2, plannedResume); // 达标原本会跳过第一个补捡点。

        var keyboard = new Mock<IKeyboardInput>(MockBehavior.Strict);
        var channel = new Mock<IInputChannel>(MockBehavior.Strict);
        var key = User32.VK.VK_A;
        channel.SetupGet(x => x.Keyboard).Returns(keyboard.Object);
        channel.Setup(x => x.IsKeyDown(key)).Returns(false);
        var order = new List<string>();
        keyboard.Setup(x => x.KeyDown(key)).Callback(() => order.Add("按下")).Returns(keyboard.Object);
        keyboard.Setup(x => x.KeyUp(key)).Callback(() => order.Add("松开")).Returns(keyboard.Object);

        using var window = new PickupWaypointApproachWindow();
        using var pickup = PickupWaypointProgress.TryBegin(99)!;
        window.Start(0, pickup, plannedResume);
        var badCommand = new CombatCommand("万叶", "moveby(foo,0)");
        var shouldSkip = await CombatScriptHandler.RunPickupCommandsAsync(CancellationToken.None, pickup,
            segment[0], "测试线路 · 第 1 点", keepObservingAfterAction: true, NullLogger.Instance,
            () => PickupCombatScriptExecutor.RunWithOwnedInputsAsync(channel.Object, CancellationToken.None,
                pickup.ReachedToken, NullLogger.Instance, (held, _) =>
                {
                    held.Press(key);
                    badCommand.Execute(avatar: null!);
                    return Task.CompletedTask;
                }));
        order.Add("动作返回");

        Assert.Equal(new[] { "按下", "松开", "动作返回" }, order);
        Assert.False(shouldSkip);
        Assert.Null(PickupWaypointProgress.Capture());
        Assert.False(window.BeginDeparture(0, plannedResume!.Value));
        Assert.False(pickup.TargetCompleted);
        window.CompletePoint(segment, 0);
        Assert.False(window.EnterPoint(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlySuccessfulReachedActionCompletionCanAccelerateTheNextMove(bool commandSucceeded)
    {
        using var window = new PickupWaypointApproachWindow();
        using var progress = PickupWaypointProgress.TryBegin(1)!;
        Waypoint[] segment =
        [
            new() { PickupTargetCount = new PickupTarget(1, 0) }, new(), new()
        ];
        window.Start(0, progress, null);
        var result = await CombatScriptHandler.RunPickupCommandsAsync(CancellationToken.None, progress,
            segment[0], "完成状态测试", false, NullLogger.Instance, () =>
            {
                for (var i = 0; i < 3; i++) progress.Observe(new PickupRowObservation(true, []));
                var row = new PickupRowObservation(true, [new PickupVisualRow(563, 0x789CE33256DBE2AC)]);
                progress.Observe(row);
                progress.Observe(row);
                // 指令报错与达到数量同时发生时，仍按指令失败处理。
                return Task.FromResult(commandSucceeded);
            });

        Assert.True(progress.ReachedToken.IsCancellationRequested);
        Assert.Equal(commandSucceeded, result);
        Assert.Equal(commandSucceeded, progress.TargetCompleted);
        window.CompletePoint(segment, 0);
        Assert.Equal(commandSucceeded, window.EnterPoint(1));
        Assert.False(window.EnterPoint(2));
    }

    [Theory]
    [InlineData("万叶", "wait(30)")]
    [InlineData("万叶", "walk(a,30)")]
    [InlineData("万叶", "charge(30)")]
    [InlineData("万叶", "keypress(q)")]
    [InlineData("万叶", "scroll(1)")]
    [InlineData("坎蒂丝", "e(hold)")]
    [InlineData("阿蕾奇诺", "attack(30)")]
    public async Task PreviouslyExcludedCommandsRemainCancelableBeforeSendingInput(string name, string text)
    {
        using var runtime = new CommandRuntime(name);
        runtime.Avatar.ArlecchinoAutoEnabled = name == "阿蕾奇诺";
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var command = Assert.Single(CombatScriptParser.ParseContext($"{name} {text}", false).CombatCommands);
        var held = new PickupCombatScriptExecutor.HeldInputs(runtime.Channel.Object);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PickupCombatScriptExecutor.ExecuteCommandAsync(command, runtime.Avatar, held, stop.Token));

        runtime.Channel.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("坎蒂丝", "e(hold)", GIActions.ElementalSkill, User32.VK.VK_E)]
    [InlineData("枫原万叶", "charge(30)", GIActions.NormalAttack, User32.VK.VK_LBUTTON)]
    public async Task LegacyHoldAndChargeCommandsUseTheOriginalDownActionAndReleaseOnCancellation(
        string name, string text, GIActions action, User32.VK key)
    {
        using var runtime = new CommandRuntime(name);
        using var reached = new CancellationTokenSource();
        runtime.Channel.Setup(x => x.IsKeyDown(key)).Returns(false);
        runtime.Channel.Setup(x => x.SimulateAction(action, KeyType.KeyDown))
            .Callback(() => reached.Cancel()).Returns(runtime.Channel.Object);
        runtime.Keyboard.Setup(x => x.KeyUp(key)).Returns(runtime.Keyboard.Object);
        var command = Assert.Single(CombatScriptParser.ParseContext($"{name} {text}", false).CombatCommands);

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PickupCombatScriptExecutor.RunWithOwnedInputsAsync(runtime.Channel.Object, CancellationToken.None,
                reached.Token, NullLogger.Instance, (held, stop) =>
                    PickupCombatScriptExecutor.ExecuteCommandAsync(command, runtime.Avatar, held, stop))
                .WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(reached.Token, canceled.CancellationToken);
        runtime.Channel.Verify(x => x.SimulateAction(action, KeyType.KeyDown), Times.Once);
        runtime.Keyboard.Verify(x => x.KeyUp(key), Times.Once);
    }

    [Fact]
    public async Task LegacyWalkCommandReleasesItsMovementKeyWithoutWaitingForTheOldDuration()
    {
        using var runtime = new CommandRuntime();
        using var reached = new CancellationTokenSource();
        var key = User32.VK.VK_A;
        runtime.Channel.Setup(x => x.IsKeyDown(key)).Returns(false);
        runtime.Keyboard.Setup(x => x.KeyDown(key)).Callback(() => reached.Cancel()).Returns(runtime.Keyboard.Object);
        runtime.Keyboard.Setup(x => x.KeyUp(key)).Returns(runtime.Keyboard.Object);
        var command = Assert.Single(CombatScriptParser.ParseContext("万叶 walk(a,30)", false).CombatCommands);

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PickupCombatScriptExecutor.RunWithOwnedInputsAsync(runtime.Channel.Object, CancellationToken.None,
                reached.Token, NullLogger.Instance, (held, stop) =>
                    PickupCombatScriptExecutor.ExecuteCommandAsync(command, runtime.Avatar, held, stop))
                .WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(reached.Token, canceled.CancellationToken);
        runtime.Keyboard.Verify(x => x.KeyUp(key), Times.Once);
    }

    [Theory]
    [InlineData("x", User32.VK.VK_X, false)]
    [InlineData("q", User32.VK.VK_Q, false)]
    [InlineData("r", User32.VK.VK_R, true)]
    public async Task AnyKeypressInTheRealCommandLoopStopsBeforeFollowingCommandsAndReleasesHeldKeys(string text, User32.VK key, bool stopRoute)
    {
        using var runtime = new CommandRuntime();
        using var route = new CancellationTokenSource();
        using var reached = new CancellationTokenSource();
        runtime.Channel.Setup(x => x.IsKeyDown(User32.VK.VK_E)).Returns(false);
        runtime.Keyboard.Setup(x => x.KeyDown(User32.VK.VK_E)).Returns(runtime.Keyboard.Object);
        runtime.Keyboard.Setup(x => x.KeyUp(User32.VK.VK_E)).Returns(runtime.Keyboard.Object);
        runtime.Channel.Setup(x => x.IsKeyDown(key)).Returns(false);
        runtime.Keyboard.Setup(x => x.KeyUp(key)).Returns(runtime.Keyboard.Object);
        runtime.Keyboard.Setup(x => x.KeyPress(key)).Callback(() =>
        {
            if (stopRoute) route.Cancel();
            reached.Cancel();
        }).Returns(runtime.Keyboard.Object);
        var script = CombatScriptParser.ParseContext($"万叶 keydown(E),keypress({text}),keydown(W);", false);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PickupCombatScriptExecutor.ExecuteAsync(script, runtime.Scenes, route.Token, reached.Token, NullLogger.Instance)
                .WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(stopRoute ? route.Token : reached.Token, error.CancellationToken);
        runtime.Keyboard.Verify(x => x.KeyPress(key), Times.Once);
        runtime.Keyboard.Verify(x => x.KeyUp(User32.VK.VK_E), Times.Once);
        runtime.Keyboard.Verify(x => x.KeyDown(User32.VK.VK_W), Times.Never);
    }

    [Fact]
    public async Task ResolvedCurrentAvatarAttackCancelsItsLongWaitAndReleasesOnlyOwnedKeys()
    {
        using var runtime = new CommandRuntime();
        using var reached = new CancellationTokenSource();
        var owned = User32.VK.VK_E;
        var foreign = User32.VK.VK_A;
        runtime.Channel.Setup(x => x.IsKeyDown(owned)).Returns(false);
        runtime.Channel.Setup(x => x.IsKeyDown(foreign)).Returns(true);
        runtime.Keyboard.Setup(x => x.KeyDown(owned)).Returns(runtime.Keyboard.Object);
        runtime.Keyboard.Setup(x => x.KeyDown(foreign)).Returns(runtime.Keyboard.Object);
        runtime.Keyboard.Setup(x => x.KeyUp(owned)).Returns(runtime.Keyboard.Object);
        runtime.Channel.Setup(x => x.IsKeyDown(User32.VK.VK_LBUTTON)).Returns(false);
        runtime.Keyboard.Setup(x => x.KeyUp(User32.VK.VK_LBUTTON)).Returns(runtime.Keyboard.Object);
        runtime.Channel.Setup(x => x.SimulateAction(GIActions.NormalAttack, KeyType.KeyPress))
            .Callback(() => reached.Cancel()).Returns(runtime.Channel.Object);
        var command = Assert.Single(CombatScriptParser.ParseContext("attack(30)", false).CombatCommands);
        Assert.Equal(CombatScriptParser.CurrentAvatarName, command.Name);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PickupCombatScriptExecutor.RunWithOwnedInputsAsync(runtime.Channel.Object, CancellationToken.None,
                reached.Token, NullLogger.Instance, async (held, stop) =>
                {
                    held.Press(owned);
                    held.Press(foreign);
                    await PickupCombatScriptExecutor.ExecuteCommandAsync(command, runtime.Avatar, held, stop);
                }).WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(reached.Token, error.CancellationToken);
        runtime.Channel.Verify(x => x.SimulateAction(GIActions.NormalAttack, KeyType.KeyPress), Times.Once);
        runtime.Keyboard.Verify(x => x.KeyUp(owned), Times.Once);
        runtime.Keyboard.Verify(x => x.KeyUp(foreign), Times.Never);
    }

    private sealed class CommandRuntime : IDisposable
    {
        private static readonly PropertyInfo ConfigProperty = typeof(ConfigService).GetProperty(nameof(ConfigService.Config))!;
        private static readonly FieldInfo BackendField = typeof(InputHub).GetField("_backend", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? _originalConfig;
        private readonly object? _originalBackend;

        internal CommandRuntime(string name = "枫原万叶")
        {
            _originalConfig = ConfigProperty.GetValue(null);
            ConfigProperty.SetValue(null, new AllConfig());
            Keyboard = new Mock<IKeyboardInput>(MockBehavior.Strict);
            Channel = new Mock<IInputChannel>(MockBehavior.Strict);
            Channel.SetupGet(x => x.Keyboard).Returns(Keyboard.Object);
            var backend = new Mock<IInputBackend>(MockBehavior.Strict);
            backend.SetupGet(x => x.Foreground).Returns(Channel.Object);
            _originalBackend = BackendField.GetValue(null);
            BackendField.SetValue(null, backend.Object);
            Avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
            Avatar.Name = name;
            Scenes = (CombatScenes)RuntimeHelpers.GetUninitializedObject(typeof(CombatScenes));
            Scenes.Avatars = [Avatar];
            Avatar.CombatScenes = Scenes;
        }

        internal Avatar Avatar { get; }
        internal CombatScenes Scenes { get; }
        internal Mock<IKeyboardInput> Keyboard { get; }
        internal Mock<IInputChannel> Channel { get; }

        public void Dispose()
        {
            BackendField.SetValue(null, _originalBackend);
            ConfigProperty.SetValue(null, _originalConfig);
        }
    }

}
