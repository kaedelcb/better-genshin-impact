using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class TrustedMiniMapPositionTests
{
    private static readonly Point2f Seed = new(13427.84f, 13884.04f);
    private static readonly Point2f Global = new(-1, -1);

    private static TrustedMiniMapPosition Create(double? radius = null) => new("Teyvat", "template", Seed, radius);

    private static Point2f Read(TrustedMiniMapPosition scope, Point2f local, Point2f global, bool ready = true, long? frameIdentity = null)
        => scope.Sample(ready, 50, (anchor, accept) => NavigationInstance.MatchRecoveryPosition(
            anchor, p => p == Global ? global : local, accept, 0, out _), frameIdentity);

    [Theory]
    [InlineData(false)] // D014：传送 → 脚本朝向点
    [InlineData(true)]  // D015：传送 → 日志朝向点 → 脚本朝向点
    public void TeleportOriginSurvivesLogButExpiresAtScript(bool logFirst)
    {
        var origin = Seed;
        var script = new Waypoint { Type = "orientation", Action = "combat_script" };
        if (logFirst)
        {
            var log = new Waypoint { Type = "orientation", Action = "log_output" };
            Assert.Equal(Seed, PathExecutor.TakeTeleportOrientationOrigin(ref origin, log));
        }
        Assert.Equal(Seed, PathExecutor.TakeTeleportOrientationOrigin(ref origin, script));
        Assert.Equal(default, PathExecutor.TakeTeleportOrientationOrigin(ref origin, script));
    }

    [Theory]
    [InlineData("path", null)]
    [InlineData("target", null)]
    [InlineData("path", "combat_script")]
    [InlineData("actionOnly", "combat_script")]
    [InlineData("orientation", "fight")]
    [InlineData("orientation", "up_down_grab_leaf")]
    public void MovementOrOtherActionsInvalidateTeleportOrigin(string type, string? action)
    {
        var origin = Seed;
        var turn = new Waypoint { Type = "orientation" };
        Assert.Equal(Seed, PathExecutor.TakeTeleportOrientationOrigin(ref origin, turn));
        var point = new Waypoint { Type = type, Action = action };
        Assert.Equal(default, PathExecutor.TakeTeleportOrientationOrigin(ref origin, point));
        Assert.Equal(default, PathExecutor.TakeTeleportOrientationOrigin(ref origin, turn));
    }

    [Fact]
    public async Task RouteRecoveryContinuesAfterThreeMissesAndUsesFreshPosition()
    {
        var scope = Create();
        var recovered = new Point2f(Seed.X + 3, Seed.Y);
        int attempts = 0;
        long elapsed = 0;
        var result = await PathExecutor.RetryTrustedMovementAsync(true, () => elapsed, () =>
        {
            elapsed += 100;
            var sample = ++attempts < 5 ? default : recovered;
            return Task.FromResult(Read(scope, sample, default, frameIdentity: attempts));
        });
        Assert.Equal(5, attempts);
        Assert.Equal(recovered, result);
        Assert.Equal(recovered, scope.Anchor);
    }

    [Theory]
    [InlineData(true, 20)]
    [InlineData(false, 3)]
    public async Task PersistentLossUsesRouteTimeBudgetButKeepsReturnAttemptLimit(bool isPoint, int expectedAttempts)
    {
        long elapsed = 0;
        int attempts = 0;
        var result = await PathExecutor.RetryTrustedMovementAsync(isPoint, () => elapsed, () =>
        {
            attempts++;
            elapsed += 1000;
            return Task.FromResult(default(Point2f));
        });
        Assert.Equal(expectedAttempts, attempts);
        Assert.Equal(default, result);
    }

    [Fact]
    public async Task PostFightRecoveryContinuesAfterThreeMisses()
    {
        var scope = new TrustedMiniMapPosition("Teyvat", "template", Seed, 50, isPostFightReturn: true);
        var recovered = new Point2f(Seed.X + 3, Seed.Y);
        long elapsed = 0;
        int attempts = 0;
        var result = await PathExecutor.RetryTrustedMovementAsync(false, () => elapsed, () =>
        {
            elapsed += 100;
            var sample = ++attempts < 5 ? default : recovered;
            return Task.FromResult(Read(scope, sample, default, frameIdentity: attempts));
        }, scope.IsPostFightReturn);
        Assert.Equal(5, attempts);
        Assert.Equal(recovered, result);
    }

    [Fact]
    public async Task PostFightRecoveryUsesTenSecondBudgetAndSupportsCancellation()
    {
        long elapsed = 0;
        int attempts = 0;
        var result = await PathExecutor.RetryTrustedMovementAsync(false, () => elapsed, () =>
        {
            elapsed += 1000;
            attempts++;
            return Task.FromResult(default(Point2f));
        }, isPostFightReturn: true);
        Assert.Equal(10, attempts);
        Assert.Equal(default, result);
        attempts = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            PathExecutor.RetryTrustedMovementAsync(false, () => 0, () =>
            {
                if (++attempts == 4) throw new OperationCanceledException();
                return Task.FromResult(default(Point2f));
            }, isPostFightReturn: true));
        Assert.Equal(4, attempts);
    }

    [Fact]
    public void PostFightCanConfirmOutsideOriginalRadiusWithoutAcceptingRemoteOrDuplicateFrame()
    {
        var scope = new TrustedMiniMapPosition("Teyvat", "template", Seed, 50, isPostFightReturn: true);
        var nearEdge = new Point2f(Seed.X + 43, Seed.Y);
        var outside = new Point2f(Seed.X + 55, Seed.Y);
        var remote = new Point2f(Seed.X + 250, Seed.Y);
        Assert.Equal(nearEdge, Read(scope, nearEdge, default, frameIdentity: 1));
        Assert.Equal(default, Read(scope, outside, outside, frameIdentity: 2));
        Assert.Equal(default, Read(scope, outside, outside, frameIdentity: 2));
        Assert.Equal(nearEdge, scope.Anchor);
        Assert.Equal(outside, Read(scope, default, outside, frameIdentity: 3));
        Assert.Equal(default, Read(scope, remote, remote, frameIdentity: 4));
        Assert.Equal(default, Read(scope, remote, remote, frameIdentity: 5));
        Assert.Equal(outside, scope.Anchor);
        var returning = new Point2f(Seed.X + 52, Seed.Y);
        Assert.Equal(returning, Read(scope, returning, default, frameIdentity: 6));
        Assert.Equal(nearEdge, Read(scope, nearEdge, default, frameIdentity: 7));
    }

    [Fact]
    public void PostFightRejectsDisagreeingOutsideCandidatesAndClearsOnUiLoss()
    {
        var scope = new TrustedMiniMapPosition("Teyvat", "template", Seed, 50, isPostFightReturn: true);
        var first = new Point2f(Seed.X + 60, Seed.Y);
        var second = new Point2f(Seed.X - 60, Seed.Y);
        Assert.Equal(default, Read(scope, first, default, frameIdentity: 1));
        Assert.Equal(default, Read(scope, second, default, frameIdentity: 2));
        Assert.Equal(default, Read(scope, second, second, ready: false, frameIdentity: 3));
        Assert.Equal(default, Read(scope, second, second, frameIdentity: 4));
        Assert.Equal(Seed, scope.Anchor);
        Assert.Equal(second, Read(scope, second, default, frameIdentity: 5));
    }

    [Fact]
    public async Task RouteRecoveryRespectsInterruption()
    {
        int attempts = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            PathExecutor.RetryTrustedMovementAsync(true, () => 0, () =>
            {
                if (++attempts == 4) throw new OperationCanceledException();
                return Task.FromResult(default(Point2f));
            }));
        Assert.Equal(4, attempts);
    }

    [Fact]
    public void NormalLocalFrameDoesNotSearchGlobally()
    {
        var scope = Create();
        var candidate = new Point2f(Seed.X + 3, Seed.Y - 2);
        var point = scope.Sample(true, 50, (anchor, accept) => NavigationInstance.MatchRecoveryPosition(anchor,
            p => p == Global ? throw new InvalidOperationException("不应进行全局匹配") : candidate, accept, 0, out _));
        Assert.Equal(candidate, point);
        Assert.Equal(candidate, scope.Anchor);
    }

    [Fact]
    public void InvalidUiOrFarNonzeroMatchDoesNotAdvanceAnchor()
    {
        var scope = Create();
        var far = new Point2f(25000, 6000);
        Assert.Equal(default, scope.Sample(false, 50, (_, _) => throw new InvalidOperationException("非主界面不应匹配")));
        Assert.Equal(default, Read(scope, far, far));
        Assert.Equal(default, Read(scope, far, far));
        Assert.Equal(Seed, scope.Anchor);
        var good = new Point2f(Seed.X + 1, Seed.Y + 1);
        Assert.Equal(good, Read(scope, default, good));
        Assert.Equal(good, scope.Anchor);
    }

    [Fact]
    public void LargePlausibleDisplacementRequiresSeparateFreshFrame()
    {
        var scope = Create();
        // 本次日志中的一次非零结果，换算后距目标约70.5图像单位。
        var recovered = new Point2f(13391.389f, 13823.684f);
        Assert.Equal(default, Read(scope, recovered, recovered)); // 同一张图的局部/全局一致不能充当两次确认。
        Assert.Equal(Seed, scope.Anchor);
        Assert.Equal(recovered, Read(scope, recovered, default));
        Assert.Equal(recovered, scope.Anchor);
    }

    [Fact]
    public void CachedFrameCannotConfirmCandidateEvenIfBothMatchesAgree()
    {
        var scope = Create();
        var candidate = new Point2f(Seed.X + 80, Seed.Y);
        Assert.Equal(default, Read(scope, candidate, candidate, frameIdentity: 21));
        Assert.Equal(default, Read(scope, candidate, candidate, frameIdentity: 21));
        Assert.Equal(Seed, scope.Anchor);
        Assert.Equal(candidate, Read(scope, candidate, candidate, frameIdentity: 22));
    }

    [Fact]
    public void ChangingBadLocalCandidateDoesNotPreventConsistentGlobalRecovery()
    {
        var scope = Create();
        var good = new Point2f(Seed.X + 70, Seed.Y);
        Assert.Equal(default, Read(scope, new Point2f(Seed.X - 80, Seed.Y), good, frameIdentity: 1));
        Assert.Equal(good, Read(scope, new Point2f(Seed.X - 110, Seed.Y), good, frameIdentity: 2));
    }

    [Fact]
    public void NonTeleportRouteCanEstablishDistantInitialPositionWithoutRelaxingLaterGuard()
    {
        var scope = new TrustedMiniMapPosition("Teyvat", "template", Seed, allowDistantInitial: true);
        var actual = new Point2f(Seed.X + 600, Seed.Y);
        Assert.Equal(default, Read(scope, default, actual, frameIdentity: 1));
        Assert.Equal(actual, Read(scope, default, actual, frameIdentity: 2));
        Assert.Equal(default, Read(scope, Seed, Seed, frameIdentity: 3));
        Assert.Equal(default, Read(scope, Seed, Seed, frameIdentity: 4));
        Assert.Equal(actual, scope.Anchor);
    }

    [Fact]
    public void RecoveryCanStopBeforeGlobalAndUseFreshFrameInstead()
    {
        var scope = Create();
        bool stopped = false;
        var result = scope.Sample(true, 50, (anchor, accept) => NavigationInstance.MatchRecoveryPosition(anchor,
            p => p == Global ? throw new InvalidOperationException("应先松键等待新帧") : default,
            accept, 0, out _, () => { stopped = true; return false; }));
        Assert.Equal(default, result);
        Assert.True(stopped);
        Assert.Equal(Seed, scope.Anchor);
    }

    [Fact]
    public void UnreadyFrameBreaksConfirmationAndDisagreeingSampleIsNotAccepted()
    {
        var scope = Create();
        var first = new Point2f(Seed.X - 80, Seed.Y);
        var second = new Point2f(Seed.X + 80, Seed.Y);
        Assert.Equal(default, Read(scope, first, default));
        Assert.Equal(default, Read(scope, default, second));
        Assert.Equal(default, Read(scope, default, second, ready: false));
        Assert.Equal(default, Read(scope, default, second));
        Assert.Equal(Seed, scope.Anchor);
        Assert.Equal(second, Read(scope, second, default));
    }

    [Fact]
    public void LongRouteCanAdvanceWithoutBeingNearItsFinalWaypoint()
    {
        var scope = Create();
        for (var i = 1; i <= 30; i++)
        {
            var legitimate = new Point2f(Seed.X + i * 30, Seed.Y);
            Assert.Equal(legitimate, Read(scope, legitimate, default));
        }
        Assert.Equal(new Point2f(Seed.X + 900, Seed.Y), scope.Anchor);
    }

    [Fact]
    public void ReturnScopeKeepsOriginalFightPointBoundEvenAfterAcceptedLocalMoves()
    {
        var scope = Create(50);
        var first = new Point2f(Seed.X + 40, Seed.Y);
        var outside = new Point2f(Seed.X + 55, Seed.Y);
        Assert.Equal(first, Read(scope, first, default));
        Assert.Equal(default, Read(scope, outside, outside));
        Assert.Equal(first, scope.Anchor);
        Assert.Equal(Seed, Read(scope, Seed, default));
    }

    [Fact]
    public void GeneralReturnAllowsConfirmedLegalKnockbackWithinExistingRadius()
    {
        var scope = Create(180);
        var knockedBack = new Point2f(Seed.X + 130, Seed.Y);
        Assert.Equal(default, Read(scope, knockedBack, knockedBack));
        Assert.Equal(knockedBack, Read(scope, knockedBack, default));
    }

    [Fact]
    public void ZeroAndNonfiniteSamplesNeverCountAsPosition()
    {
        var scope = Create();
        Assert.Equal(default, Read(scope, default, default));
        Assert.Equal(default, Read(scope, new Point2f(float.NaN, Seed.Y), new Point2f(Seed.X, float.PositiveInfinity)));
        Assert.Equal(Seed, scope.Anchor);
    }
}
