using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class TeapotRelayTests
{
    [Fact]
    public void ConfigPreservesOldDefaultAndSeparateOfficialSelection()
    {
        var old = JsonSerializer.Deserialize<PathingPartyConfig>("{}")!;
        Assert.Equal(PathingPartyConfig.NoTeapotRelay, old.TeapotRelayAvatar);
        Assert.Contains("安娜丝塔夏", old.TeapotHurryOnAvatarList);
        old.TeapotHurryOnAvatar = "安娜丝塔夏";
        old.TeapotRelayAvatar = "玛薇卡";
        Assert.True(old.TeapotMavuikaSelected);
        old.NewHurryOnAvatar = "夜兰";
        old.UseNewHurrySystem = true;
        var restored = JsonSerializer.Deserialize<PathingPartyConfig>(JsonSerializer.Serialize(old))!;
        Assert.Equal("夜兰", restored.HurryOnAvatar);
        restored.UseNewHurrySystem = false;
        Assert.Equal("安娜丝塔夏", restored.HurryOnAvatar);
        Assert.Equal("玛薇卡", restored.TeapotRelayAvatar);
        restored.TeapotHurryOnAvatar = "玛薇卡";
        Assert.Equal(PathingPartyConfig.NoTeapotRelay, restored.TeapotRelayAvatar);
        Assert.DoesNotContain("玛薇卡", restored.TeapotRelayAvatarList);
    }

    [Fact]
    public void AnastasyaIntervalVisibilityFollowsBothSelectionsAndHurryVersion()
    {
        var config = JsonSerializer.Deserialize<PathingPartyConfig>("{}")!;
        Assert.Equal(2d, config.AnastasyaSprintIntervalSeconds);
        Assert.False(config.TeapotAnastasyaSelected);
        var changes = new List<string?>();
        config.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        config.TeapotHurryOnAvatar = "安娜丝塔夏";
        Assert.True(config.TeapotAnastasyaSelected);
        Assert.Contains(nameof(PathingPartyConfig.TeapotAnastasyaSelected), changes);
        config.TeapotHurryOnAvatar = "玛薇卡";
        Assert.False(config.TeapotAnastasyaSelected);
        changes.Clear();
        config.TeapotRelayAvatar = "安娜丝塔夏";
        Assert.True(config.TeapotAnastasyaSelected);
        Assert.Contains(nameof(PathingPartyConfig.TeapotAnastasyaSelected), changes);

        changes.Clear();
        config.UseNewHurrySystem = true;
        Assert.False(config.TeapotAnastasyaSelected);
        Assert.Contains(nameof(PathingPartyConfig.TeapotAnastasyaSelected), changes);
        config.AnastasyaSprintIntervalSeconds = 1.25;
        var restored = JsonSerializer.Deserialize<PathingPartyConfig>(JsonSerializer.Serialize(config))!;
        Assert.Equal(1.25, restored.AnastasyaSprintIntervalSeconds);
        Assert.False(restored.TeapotAnastasyaSelected);
        restored.UseNewHurrySystem = false;
        Assert.True(restored.TeapotAnastasyaSelected);
        restored.TeapotHurryOnAvatar = "";
        Assert.False(restored.TeapotAnastasyaSelected);
        restored.TeapotRelayAvatar = PathingPartyConfig.NoTeapotRelay;
        restored.TeapotHurryOnAvatar = "自动";
        Assert.False(restored.TeapotAnastasyaSelected); // 未明确选择冰神。
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(0.01, 0.2)]
    [InlineData(0.3, 0.3)]
    [InlineData(1.75, 1.75)]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    public void AnastasyaIntervalUsesValidNonnegativeSeconds(double input, double expected)
    {
        var config = new PathingPartyConfig { AnastasyaSprintIntervalSeconds = input };
        Assert.Equal(expected, config.AnastasyaSprintIntervalSeconds);
    }

    [Fact]
    public void AnastasyaSprintIntervalStartsAfterReleaseAndDoesNotCatchUp()
    {
        Assert.Equal(800, TeapotRelayDecisions.AnastasyaStartupSprintHoldMs);
        const long release = 1800;
        Assert.False(TeapotRelayDecisions.IsAnastasyaSprintDue(null, 5000, 2));
        Assert.False(TeapotRelayDecisions.IsAnastasyaSprintDue(release, 3799, 2));
        Assert.True(TeapotRelayDecisions.IsAnastasyaSprintDue(release, 3800, 2));
        Assert.True(TeapotRelayDecisions.IsAnastasyaSprintDue(release, 9000, 2));
        // 上次实际点按更新为 9000 后，不补发期间错过的次数。
        Assert.False(TeapotRelayDecisions.IsAnastasyaSprintDue(9000, 9000, 2));
        Assert.True(TeapotRelayDecisions.IsAnastasyaSprintDue(9000, 10250, 1.25));
        Assert.False(TeapotRelayDecisions.IsAnastasyaSprintDue(release, 10000, 0));
        Assert.False(TeapotRelayDecisions.IsAnastasyaSprintDue(release, 10000, double.NaN));
    }

    [Fact]
    public async Task AnastasyaStartupReturnsControlDuringBothHoldsAndOwnsSprintUntilConsumed()
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        var releaseE = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredSprint = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSprint = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int navigationFrames = 0;

        Assert.True(point.TryStartAnastasyaAction(async token =>
        {
            await releaseE.Task.WaitAsync(token);
            enteredSprint.SetResult(true);
            await releaseSprint.Task.WaitAsync(token);
        }, CancellationToken.None));
        Assert.True(point.AnastasyaActionOwned);
        Assert.False(point.SoloAction.IsCompleted);
        Assert.False(point.SprintMouseLogo);
        // 实际调度入口返回而非等待长 E，主寻路可以继续一帧；此时不能再启动技能。
        navigationFrames++;
        Assert.False(point.TryStartAnastasyaAction(_ => Task.CompletedTask, CancellationToken.None));
        releaseE.SetResult(true);
        await enteredSprint.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(point.SoloAction.IsCompleted);
        Assert.False(point.SprintMouseLogo);
        navigationFrames++;
        releaseSprint.SetResult(true);
        await point.SoloAction.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, navigationFrames);
        Assert.True(point.AnastasyaActionOwned); // 主循环消费完成结果/换帧之前仍独占按键。
        Assert.False(point.TryStartAnastasyaAction(_ => Task.CompletedTask, CancellationToken.None));
        await point.StopRelayActionAsync(CancellationToken.None);
        Assert.False(point.AnastasyaActionOwned);
        Assert.True(point.SoloAction.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingAnastasyaActionReleasesCurrentHoldBeforeHandoff(bool sprintPhase)
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        bool eHeld = false, sprintHeld = false, subsequentSprint = false;
        Assert.True(point.TryStartAnastasyaAction(async token =>
        {
            eHeld = !sprintPhase;
            sprintHeld = sprintPhase;
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { eHeld = sprintHeld = false; }
            subsequentSprint = true;
        }, CancellationToken.None));
        Assert.Equal(!sprintPhase, eHeld);
        Assert.Equal(sprintPhase, sprintHeld);
        await point.StopRelayActionAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(eHeld);
        Assert.False(sprintHeld);
        Assert.False(subsequentSprint);
        Assert.False(point.AnastasyaActionOwned);
        Assert.True(point.TryStartAnastasyaAction(_ => Task.CompletedTask, CancellationToken.None));
        await point.StopRelayActionAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AnastasyaActionFailurePropagatesAndReturnsOwnership()
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        Assert.True(point.TryStartAnastasyaAction(_ => Task.FromException(new InvalidOperationException("test")), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => point.StopRelayActionAsync(CancellationToken.None));
        Assert.False(point.AnastasyaActionOwned);
        Assert.True(point.SoloAction.IsCompletedSuccessfully);
    }

    [Fact]
    public void AutomaticPrimaryExcludesSecondaryAndMissingRolesDegrade()
    {
        Assert.Equal(new[] { "玛薇卡", "安娜丝塔夏" }, TeapotRelayDecisions.Resolve("自动", "安娜丝塔夏", ["玛薇卡", "安娜丝塔夏", "班尼特"]));
        Assert.Equal(new[] { "安娜丝塔夏" }, TeapotRelayDecisions.Resolve("玛薇卡", "安娜丝塔夏", ["安娜丝塔夏"]));
        Assert.Equal(new[] { "玛薇卡" }, TeapotRelayDecisions.Resolve("玛薇卡", "玛薇卡", ["玛薇卡"]));
        Assert.Empty(TeapotRelayDecisions.Resolve("", "安娜丝塔夏", ["安娜丝塔夏"]));
    }

    [Theory]
    [InlineData("玛薇卡", "Active", "Ready", "玛薇卡")]
    [InlineData("玛薇卡", "Cooling", "Ready", "安娜丝塔夏")]
    [InlineData("安娜丝塔夏", "Ready", "Ready", "安娜丝塔夏")]
    [InlineData("玛薇卡", "Cooling", "Cooling", null)]
    [InlineData("玛薇卡", "Unknown", "Ready", "安娜丝塔夏")]
    [InlineData("玛薇卡", "Cooling", "Unknown", "安娜丝塔夏")]
    [InlineData("玛薇卡", "Unavailable", "Unavailable", null)]
    public void SelectsReadyRoleWithoutInterruptingActiveRole(string current, string first, string second, string? expected) =>
        Assert.Equal(expected, TeapotRelayDecisions.Choose(current, ["玛薇卡", "安娜丝塔夏"], name => Enum.Parse<TravelAvailability>(name == "玛薇卡" ? first : second)));

    [Fact]
    public void OnlyPlainContinuousGroundNodesCarryTravelOver()
    {
        var current = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Run.Code };
        var next = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Dash.Code };
        Assert.True(TeapotRelayDecisions.CanContinue("连续赶路", current, next, 60));
        Assert.False(TeapotRelayDecisions.CanContinue("精准靠近", current, next, 60));
        Assert.True(TeapotRelayDecisions.Approaching("连续赶路", current, next, 60, 20, 45, true));
        next.Type = WaypointType.Target.Code;
        Assert.True(TeapotRelayDecisions.Approaching("连续赶路", current, next, 60, 20, 45, false));
        Assert.False(TeapotRelayDecisions.CanTravel("安娜丝塔夏", MoveModeEnum.Climb.Code, true));
        Assert.True(TeapotRelayDecisions.CanTravel("玛薇卡", MoveModeEnum.Fly.Code, true));
        Assert.False(TeapotRelayDecisions.CanTravel("玛薇卡", MoveModeEnum.Fly.Code, false));
    }

    [Fact]
    public void StraightRouteIsNotASharpTurn()
    {
        var previous = new Waypoint { X = 0, Y = 0 };
        var current = new Waypoint { X = 10, Y = 0 };
        Assert.False(TeapotRelayDecisions.SharpTurn(previous, current, new Waypoint { X = 20, Y = 0 }, "玛薇卡"));
        Assert.True(TeapotRelayDecisions.SharpTurn(previous, current, new Waypoint { X = 10, Y = 10 }, "玛薇卡"));
        Assert.True(TeapotRelayDecisions.SharpTurn(previous, current, previous, "安娜丝塔夏"));
    }

    [Fact]
    public void IceQueenJumpsAtTwoSecondsAndExitsAtFourWithoutRestartingTimer()
    {
        var stall = new TeapotStallJump();
        Assert.Equal(TeapotStallAction.None, stall.Observe(100, 100, TimeSpan.Zero, true, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(100.1, 100.1, TimeSpan.FromSeconds(1.9), true, true));
        Assert.Equal(TeapotStallAction.Jump, stall.Observe(100.2, 100.2, TimeSpan.FromSeconds(2), true, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(100.3, 100.3, TimeSpan.FromSeconds(3), true, true));
        Assert.Equal(TeapotStallAction.ExitAnastasya, stall.Observe(100.3, 100.4, TimeSpan.FromSeconds(4), true, true));
    }

    [Fact]
    public void ProgressInvalidLocationAndNonGroundResetStall()
    {
        var stall = new TeapotStallJump();
        Assert.Equal(TeapotStallAction.None, stall.Observe(100, 100, TimeSpan.Zero, true, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(101, 100, TimeSpan.FromSeconds(2), true, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(0, 0, TimeSpan.FromSeconds(4), true, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(101, 100, TimeSpan.FromSeconds(5), true, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(101, 100, TimeSpan.FromSeconds(9), false, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(101, 100, TimeSpan.FromSeconds(10), true));
        Assert.Equal(TeapotStallAction.Jump, stall.Observe(101, 100, TimeSpan.FromSeconds(12), true));
        Assert.Equal(TeapotStallAction.Jump, stall.Observe(101, 100, TimeSpan.FromSeconds(14), true));
    }

    // 用户提供的两帧仅保存 E 图标 29×29 灰度裁区，不含角色列表、UID 或其他画面。
    [Theory]
    [InlineData((int)AnastasyaHurryIcon.State.ReadyIcon, "S0dERz45OTk6PUA8PTxoPD0+PkI9OTk4PkVIRkpKQkk7Ojk5OztAUlE+PY0/P0xbRD87Ozo8PERGSERESTo6Ozo8PEFDbV0+sEpPc0xAPz49PDw6QUVESURBPDw9PTw9PUBPjG7DeJ1eRUBAPz49PDo+RUQ8Ojo8RUI8PD08QElpvNXKhFVEQEA/P0NFOzo6Ojs8PT1FbEU/PT0+TI6B2aGcW0U/P0FIZ0A7Ojo6PD4/QEBIdUU/PkBsWXnZmk50Sj49R3NFOT09Ozo9QEFMQEFKbUJATko8itmpP0RXQURqQTo5RUc8PD9AQGVAQEFFSUE/Ozuc2sJAQUFFRz88OjpMVTw7QEBDgkA/QEJHTT1VPLDZ1UNOS0hJPTs7OmBoPTtHQUatPz8/QllbRpmFqtrJa8RLWFxIPzs7fH8+Q1FJTc8/PkFSUU5Mb81r2ZG4mkpSUVFGPT6OjUNPS1xw1U07REJCQ0NName3X3tUS0lIRE1EP7GgXUxKc47WYT86PEZum8u/bNSQn9WugFZGQkRDz7ZcYlmSltnOnj1ot9DY2Ni91sfX2trXwohHfsfYvGl8a7m72NmHOjk9R3ihk1XPfG6vil5GQUFc1djOqY132NrWtTs7OTo5OUhtw8jTiFdEQUFCQUGW2dnXl3PZ0dVsOzo6OzpIztnGt7PY129BQUFBQUrW1NSUT8l+11k6Ojo7Oz1ov5/Rra2JQ0FAQEBAQcqqp3dAiV7XTzs7Ojs7PT5Tn9i1T0NBQkFAQEJEupqOUz9XR9VROjw7Ojw9PD922ZM+QEBBQkBAREqng2lDP0FIwn2wVT06Ozw9Pk7Xg0JAQkBCQU6SrpJtSEI9Pz+Tk9rVuphxTzpAQc1rQT9IbZCs09rPhkdDQTw9PnJ01dnZ29raYEA/slNBRMna2dva16JyQUJAPDw+UUJKhsLa2dmIQUKLP0Nl2NvbzZhaQExBQD08Ozw/QUBAQXnK2aNAQV5ERYfZ05RIQkA/PT0+PTw7Ozs+P0BAPkqovT0/PkNDlb5fQkJDPz87PD0/R0RAOzw+QEA/PkGcQD9AQ0OMUkBCQkJAPz0/R0dBQkg7Ozs/Pz8+PkU/QEFCQ0hDP0BAQT88PUNIRg==")]
    [InlineData((int)AnastasyaHurryIcon.State.TravelIcon, "Tk1JTUE9Pz4+Pj4+Pj9XQkRDREJBQEBBRE1QT1NORU1AQD4+QEBAQUFAVsp3QENEQ0JBQUBBRE9NUEZFSz4/Pz9BQUFBQIB+vomNREFDQ0REQUFCSk9LTEhBPT8/SEFCQUGfoZvRuI6ZY0JCjGRDQ0BDTU4/PTo5QpSsQkJBVYPS1tnc2n54Q0O5sUNCQEFBQz08O2G6mLNGQkNewdva2dncxohCQ7xVQ0JCQEJCPD5516hGj1pCQUG319jY2trYU0BEakVCQ0hGQkI7QEJ1u7l9fUJEmdXW2dja2NmyXkNBRkyht1xDRD4/P0NAcL+lQERCfsfZ2dvDsENDQkJRvNrbz29CQkFAQEBAQ2hBQEF5qqrUvJWxQ0JBWcDLk2hKRERBQEA/QUA/Pz9AQHewttjHoLBBP02JakNCQUJDQ0FjnZV6XENCQkR/bNHb2drXhUJBQUBAP0NDQ0NEndiMQkJCQkJCl9XDu9vb3cy1pUNCQUNBQkJDQ0XY1EZAR4OSo7rX29nQ2tnZ2tvYkkNAUpWWlpiWk9rZVEBAP2SAiYiy17ra2tq5vdnGZ0JAcsBUQ3h6utucPkBAQUFDQUivstra3bFNsr5EPj5Dcr+tpERSs9iGQEBAQUFAP0XR2trbz0dHwps/QkE/jcxLREJEiM2pWEFAQUA+XtrZ2dfYe0BQsoRBQUBHzotEQkJBZtjXtnJIQECd29jY19jIQj9Ad2pBQUCX2HBCQEGn2N7UhUY/XcnY2dnY2cGEPz5BQUNAP5DZwEFEWtPRiko/P0Gsq9za2tjZpM5TPUxJRERn0NnaQEOlnVA/P0E+etqYytra2tOc2q1CVZS1y9HUxZA/RVI/QEA/QFXR2L6B2trYrKHZ2nVCQkJERkhGRT5BQj89Pz9Ludza2XHN29pyvNja0FxCQUFCRkVCPT9AQD89Ra3b29HZqILdz0fVy9rZzFdAQEBBQUA+PUA/P0Ss1c66uNrHRc7MR8raocrVwlJAPz8/QDw8Pj9ARVJPRkF51nFDtshFZNpqR05STT8+PkFCSkRAPz8/PUE/PkBsQkKfu0JDaEJBQkJEQT9BSktFREc/Pj4+Pz8/QEBBRJOgQUJCQkJCQkE+PkdOTA==")]
    public void RecognizesRealIconAndDarkerTranslucentVersion(int expected, string data)
    {
        byte[] pixels = Convert.FromBase64String(data);
        Assert.Equal((AnastasyaHurryIcon.State)expected, AnastasyaHurryIcon.Classify(pixels));
        Assert.Equal((AnastasyaHurryIcon.State)expected, AnastasyaHurryIcon.Classify(pixels.Select(value => (byte)(value * 0.55 + 45)).ToArray()));
        foreach (int dx in new[] { -1, 1 })
        {
            int size = AnastasyaHurryIcon.Size;
            var shifted = Enumerable.Repeat((byte)70, pixels.Length).ToArray();
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                if (x + dx >= 0 && x + dx < size) shifted[y * size + x + dx] = pixels[y * size + x];
            Assert.Equal((AnastasyaHurryIcon.State)expected, AnastasyaHurryIcon.Classify(shifted));
        }
        Assert.Equal(AnastasyaHurryIcon.State.Unknown, AnastasyaHurryIcon.Classify(Enumerable.Repeat((byte)80, pixels.Length).ToArray()));
    }
}
