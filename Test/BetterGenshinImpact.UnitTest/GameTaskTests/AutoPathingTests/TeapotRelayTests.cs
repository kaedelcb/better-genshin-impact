using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoFight.Script;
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
        Assert.True(restored.TeapotAnastasyaSelected); // 自动选择可能使用冰神。
    }

    [Fact]
    public void OldDistanceMigratesOnceAndNewDistancesRemainIndependent()
    {
        var options = BetterGenshinImpact.Service.ConfigService.JsonOptions;
        var config = JsonSerializer.Deserialize<PathingPartyConfig>("""{"distance": 62, "teapotVaresaDistance": 60, "teapotAnastasyaDistance": 30}""", options)!;
        Assert.Equal(62, config.TeapotMavuikaDistance);
        Assert.Equal(62, config.TeapotXilonenDistance);
        Assert.Equal(60, config.TeapotVaresaDistance);
        Assert.Equal(30, config.TeapotAnastasyaDistance);
        config.Distance = 90;
        config.TeapotHurryOnAvatar = "瓦雷莎";
        config.TeapotRelayAvatar = "安娜丝塔夏";
        Assert.Equal(60, config.TeapotPrimaryDistance);
        Assert.Equal(30, config.TeapotSecondaryDistance);
        Assert.False(config.TeapotOtherVaresa);
        Assert.False(config.TeapotOtherAnastasya);
        config.TeapotPrimaryDistance = 70;
        config.TeapotSecondaryDistance = 25;
        config.TeapotHurryOnAvatar = "希诺宁";
        Assert.Equal(62, config.TeapotPrimaryDistance);
        Assert.Equal(70, config.TeapotVaresaDistance);
        Assert.True(config.TeapotOtherVaresa);
        config.TeapotXilonenDistance = -3;
        Assert.Equal(0, config.TeapotXilonenDistance);
        var restored = JsonSerializer.Deserialize<PathingPartyConfig>(JsonSerializer.Serialize(config, options), options)!;
        Assert.Equal(90, restored.Distance);
        Assert.Equal(70, restored.TeapotVaresaDistance);
        Assert.Equal(25, restored.TeapotAnastasyaDistance);
        Assert.Equal(0, restored.TeapotXilonenDistance);
        Assert.Equal(62, restored.TeapotMavuikaDistance);
        Assert.Equal(70, restored.CloneForSoloTask().TeapotVaresaDistance);
        Assert.Equal(45, new PathingPartyConfig().TeapotVaresaDistance);
    }

    [Fact]
    public void ArrivalDistancesPreserveOldDefaultsAndSerializeIndependently()
    {
        var options = BetterGenshinImpact.Service.ConfigService.JsonOptions;
        var config = JsonSerializer.Deserialize<PathingPartyConfig>("""{"distance": 62, "teapotVaresaDistance": 60}""", options)!;
        Assert.Equal(8, config.TeapotMavuikaArrivalDistance);
        Assert.Equal(10, config.TeapotVaresaArrivalDistance);
        Assert.Equal(6, config.TeapotXilonenArrivalDistance);
        Assert.Equal(6, config.TeapotAnastasyaArrivalDistance);
        config.TeapotMavuikaArrivalDistance = 18;
        config.TeapotVaresaArrivalDistance = 12;
        config.TeapotXilonenArrivalDistance = 3;
        config.TeapotAnastasyaArrivalDistance = 7;
        var restored = JsonSerializer.Deserialize<PathingPartyConfig>(JsonSerializer.Serialize(config, options), options)!;
        Assert.Equal(18, restored.TeapotMavuikaArrivalDistance);
        Assert.Equal(12, restored.TeapotVaresaArrivalDistance);
        Assert.Equal(3, restored.TeapotXilonenArrivalDistance);
        Assert.Equal(7, restored.TeapotAnastasyaArrivalDistance);
        Assert.Equal(60, restored.TeapotVaresaDistance);
        Assert.Equal(12, restored.CloneForSoloTask().TeapotVaresaArrivalDistance);
        restored.TeapotVaresaArrivalDistance = -1;
        Assert.Equal(1, restored.TeapotVaresaArrivalDistance);
    }

    [Theory]
    [InlineData(61, "瓦雷莎")]
    [InlineData(60, "安娜丝塔夏")]
    [InlineData(40, "安娜丝塔夏")]
    [InlineData(30, null)]
    public void StartupDistanceFiltersRolesBeforeShortCooldownWaiting(double distance, string? expected)
    {
        var candidates = TeapotRelayDecisions.StartupCandidates("瓦雷莎", "安娜丝塔夏",
            ["瓦雷莎", "安娜丝塔夏"], distance, name => name == "瓦雷莎" ? 60 : 30, _ => true);
        var chosen = TeapotRelayDecisions.Choose("瓦雷莎", candidates, _ => TravelAvailability.Ready);
        Assert.Equal(expected, chosen);
        Assert.Equal(distance > 30 ? "安娜丝塔夏" : null, TeapotRelayDecisions.Choose("瓦雷莎", candidates,
            name => name == "瓦雷莎" ? TravelAvailability.ShortCooldown : TravelAvailability.Ready));
    }

    [Fact]
    public void AutomaticPrimarySelectsOneEligibleRoleAndDistinctExplicitRelay()
    {
        string[] team = ["安娜丝塔夏", "瓦雷莎", "玛薇卡", "希诺宁", "班尼特"];
        var pool = TeapotRelayDecisions.ResolvePool("自动", "希诺宁", team);
        int Distance(string name) => name is "瓦雷莎" or "玛薇卡" ? 60 : 30;
        Assert.Equal(new[] { "安娜丝塔夏", "希诺宁" }, TeapotRelayDecisions.StartupCandidates("自动", "希诺宁",
            pool, 40, Distance, _ => true));
        Assert.Equal(new[] { "希诺宁" }, TeapotRelayDecisions.StartupCandidates("自动", PathingPartyConfig.NoTeapotRelay,
            pool, 40, Distance, _ => true));
        Assert.Equal(new[] { "玛薇卡", "希诺宁" }, TeapotRelayDecisions.StartupCandidates("自动", "希诺宁",
            pool, 80, Distance, _ => true));
        Assert.Empty(TeapotRelayDecisions.StartupCandidates("自动", "希诺宁", pool, 80, Distance, _ => false));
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

        Assert.True(point.TryStartRelayStartupAction(async token =>
        {
            await releaseE.Task.WaitAsync(token);
            enteredSprint.SetResult(true);
            await releaseSprint.Task.WaitAsync(token);
        }, CancellationToken.None));
        Assert.True(point.RelayStartupActionOwned);
        Assert.False(point.SoloAction.IsCompleted);
        Assert.False(point.SprintMouseLogo);
        // 实际调度入口返回而非等待长 E，主寻路可以继续一帧；此时不能再启动技能。
        navigationFrames++;
        Assert.False(point.TryStartRelayStartupAction(_ => Task.CompletedTask, CancellationToken.None));
        releaseE.SetResult(true);
        await enteredSprint.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(point.SoloAction.IsCompleted);
        Assert.False(point.SprintMouseLogo);
        navigationFrames++;
        releaseSprint.SetResult(true);
        await point.SoloAction.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, navigationFrames);
        Assert.True(point.RelayStartupActionOwned); // 主循环消费完成结果/换帧之前仍独占按键。
        Assert.False(point.TryStartRelayStartupAction(_ => Task.CompletedTask, CancellationToken.None));
        await point.StopRelayActionAsync(CancellationToken.None);
        Assert.False(point.RelayStartupActionOwned);
        Assert.True(point.SoloAction.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingAnastasyaActionReleasesCurrentHoldBeforeHandoff(bool sprintPhase)
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        bool eHeld = false, sprintHeld = false, subsequentSprint = false;
        Assert.True(point.TryStartRelayStartupAction(async token =>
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
        Assert.False(point.RelayStartupActionOwned);
        Assert.True(point.TryStartRelayStartupAction(_ => Task.CompletedTask, CancellationToken.None));
        await point.StopRelayActionAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AnastasyaActionFailurePropagatesAndReturnsOwnership()
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true };
        Assert.True(point.TryStartRelayStartupAction(_ => Task.FromException(new InvalidOperationException("test")), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => point.StopRelayActionAsync(CancellationToken.None));
        Assert.False(point.RelayStartupActionOwned);
        Assert.True(point.SoloAction.IsCompletedSuccessfully);
    }

    [Fact]
    public void A010ShortJumpJitterGetsOneSidestepThenOrdinaryRecoveryOnGround()
    {
        var window = new JumpApproachWindow();
        for (int i = 0; i <= 6; i++)
            Assert.Equal(JumpApproachWindow.Step.Continue, window.Observe(38.2 + i % 2, i * 500, true, i != 6));
        Assert.Equal(JumpApproachWindow.Step.Continue, window.Observe(38, 3000, true, true)); // 重复帧
        Assert.Equal(JumpApproachWindow.Step.Sidestep, window.Observe(38, 3200, true, true));
        for (int i = 1; i <= 3; i++)
            Assert.Equal(JumpApproachWindow.Step.Continue, window.Observe(37, 3200 + i * 1000, true, i != 3));
        Assert.Equal(JumpApproachWindow.Step.Recover, window.Observe(37, 6400, true, true));
    }

    [Fact]
    public void JumpProgressLostTrackingAndSkillOwnershipDoNotTriggerEscape()
    {
        var window = new JumpApproachWindow();
        for (int i = 0; i < 15; i++)
            Assert.Equal(JumpApproachWindow.Step.Continue, window.Observe(45 - i * 2, i * 500, true, true));
        for (int i = 0; i < 10; i++)
            Assert.Equal(JumpApproachWindow.Step.Continue, window.Observe(34, 8000 + i * 500, i % 5 != 4, true));
        foreach (var distance in new[] { 0d, 9, 61, double.NaN, 35 })
            Assert.Equal(JumpApproachWindow.Step.Continue, window.Observe(distance, 20000, true, true));
        Assert.Equal(JumpApproachWindow.Step.Continue, window.Observe(35, 26000, true, true));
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
    [InlineData(45.1, "Ready")]
    [InlineData(111.6, "Unknown")]
    [InlineData(185.7, "Ready")]
    public void PrimaryMavuikaGetsOneBoardCheckBeforeSwitchingToIce(double distance, string secondary)
    {
        var access = new TeapotMavuikaBoardAccess();
        var now = DateTime.UnixEpoch.AddSeconds(30);
        var cast = now.AddSeconds(-5);
        var candidates = TeapotRelayDecisions.StartupCandidates("玛薇卡", "安娜丝塔夏", ["玛薇卡", "安娜丝塔夏"],
            distance, role => role == "玛薇卡" ? 45 : 25, _ => true);
        TravelAvailability Status(string role) => role == "玛薇卡"
            ? access.Background(TravelAvailability.Cooling, now, cast) : Enum.Parse<TravelAvailability>(secondary);
        Assert.Equal("安娜丝塔夏", TeapotRelayDecisions.Choose("奥黛塔", candidates, Status));
        Assert.Equal("玛薇卡", TeapotRelayDecisions.Choose("奥黛塔", candidates, Status, true));
        access.ConsumeForSwitch(cast);
        Assert.Equal("安娜丝塔夏", TeapotRelayDecisions.Choose("奥黛塔", candidates, Status, true));
        Assert.False(TeapotMavuikaRideState.CanStart(TeapotMavuikaIcon.Cooldown));
    }

    [Theory]
    [InlineData("Active", "安娜丝塔夏")]
    [InlineData("Ready", "安娜丝塔夏")]
    [InlineData("CheckingCooldown", null)]
    [InlineData("ShortCooldown", null)]
    public void BoardCheckDoesNotPreemptActiveTravelOrShortWait(string status, string? expected)
    {
        TravelAvailability Status(string role) => role == "玛薇卡" ? TravelAvailability.CheckBoard : Enum.Parse<TravelAvailability>(status);
        Assert.Equal(expected, TeapotRelayDecisions.Choose("安娜丝塔夏", ["玛薇卡", "安娜丝塔夏"], Status, true));
        Assert.Null(TeapotRelayDecisions.Choose("奥黛塔", [], Status, true));
    }

    [Theory]
    [InlineData("玛薇卡", "Active", "Ready", "玛薇卡")]
    [InlineData("玛薇卡", "Cooling", "Ready", "安娜丝塔夏")]
    [InlineData("安娜丝塔夏", "Ready", "Ready", "安娜丝塔夏")]
    [InlineData("玛薇卡", "Cooling", "Cooling", null)]
    [InlineData("玛薇卡", "ShortCooldown", "Ready", "安娜丝塔夏")]
    [InlineData("玛薇卡", "CheckingCooldown", "Ready", "安娜丝塔夏")]
    [InlineData("安娜丝塔夏", "Ready", "ShortCooldown", "玛薇卡")]
    [InlineData("安娜丝塔夏", "Ready", "CheckingCooldown", "玛薇卡")]
    [InlineData("安娜丝塔夏", "Reboard", "ShortCooldown", "玛薇卡")]
    [InlineData("安娜丝塔夏", "Reboard", "CheckingCooldown", "玛薇卡")]
    [InlineData("安娜丝塔夏", "Reboard", "Active", "安娜丝塔夏")]
    [InlineData("安娜丝塔夏", "Reboard", "Ready", "安娜丝塔夏")]
    [InlineData("安娜丝塔夏", "CheckBoard", "Cooling", "玛薇卡")]
    [InlineData("安娜丝塔夏", "CheckBoard", "ShortCooldown", null)]
    [InlineData("安娜丝塔夏", "CheckBoard", "CheckingCooldown", null)]
    [InlineData("玛薇卡", "CheckingCooldown", "Unknown", null)]
    [InlineData("玛薇卡", "TrySkill", "Ready", "玛薇卡")]
    [InlineData("安娜丝塔夏", "Ready", "TrySkill", "安娜丝塔夏")]
    [InlineData("玛薇卡", "Unknown", "Ready", "安娜丝塔夏")]
    [InlineData("玛薇卡", "Cooling", "Unknown", "安娜丝塔夏")]
    [InlineData("玛薇卡", "Unavailable", "Unavailable", null)]
    public void SelectsReadyRoleWithoutInterruptingActiveRole(string current, string first, string second, string? expected) =>
        Assert.Equal(expected, TeapotRelayDecisions.Choose(current, ["玛薇卡", "安娜丝塔夏"], name => Enum.Parse<TravelAvailability>(name == "玛薇卡" ? first : second)));

    [Theory]
    [InlineData("玛薇卡")]
    [InlineData("瓦雷莎")]
    [InlineData("希诺宁")]
    [InlineData("安娜丝塔夏")]
    public void StartupTrialDoesNotRequireAnOcrResultButRespectsKnownCdAndAttempt(string avatar)
    {
        var now = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        // 无可信 CD，无论 OCR 是否尚未启动或正在工作都可以试一次。
        Assert.True(TeapotRelayDecisions.CanTrialStartup(avatar, true, false, default, default, now));
        Assert.False(TeapotRelayDecisions.CanTrialStartup(avatar, true, true, default, default, now));
        Assert.False(TeapotRelayDecisions.CanTrialStartup(avatar, true, false, now.AddSeconds(1.5), default, now));
        Assert.False(TeapotRelayDecisions.CanTrialStartup(avatar, true, false, now.AddSeconds(5), default, now));
        Assert.True(TeapotRelayDecisions.CanTrialStartup(avatar, true, false, now, default, now));
        Assert.False(TeapotRelayDecisions.CanTrialStartup(avatar, true, false, default, now.AddMilliseconds(500), now));
        Assert.Equal(avatar is not ("安娜丝塔夏" or "玛薇卡"), TeapotRelayDecisions.CanTrialStartup(avatar, false, false, default, default, now));
    }

    [Fact]
    public void ForegroundCdUsesOnlyCurrentObservationAndDoesNotRequireSecondReadAtExpiry()
    {
        var now = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        var old = now.AddSeconds(-5);
        var latest = now.AddSeconds(-1);
        var shortCd = TeapotRelayDecisions.ForegroundCooldownUntil(true, now.AddSeconds(1.5), latest, old);
        Assert.Equal(now.AddSeconds(1.5), shortCd);
        Assert.Equal(TravelAvailability.ShortCooldown, TeapotRelayDecisions.ActiveCooldown(shortCd, now));
        // 切到前台后旧推算不能挡住安全试放，即使旧就绪时间还未到。
        Assert.Equal(default, TeapotRelayDecisions.ForegroundCooldownUntil(false, now.AddSeconds(10), old, latest));
        Assert.Equal(default, TeapotRelayDecisions.ForegroundCooldownUntil(true, now.AddSeconds(10), old, latest));
        var expired = TeapotRelayDecisions.ForegroundCooldownUntil(true, now, latest, old);
        Assert.True(TeapotRelayDecisions.CanTrialStartup("安娜丝塔夏", true, false, expired, default, now));
    }

    [Fact]
    public void FailedTrialRequiresPostCastProbeWhenParallelReadIsEmptyOrExpired()
    {
        var capturedAt = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        var now = capturedAt.AddSeconds(1);
        Assert.True(TeapotRelayDecisions.ShouldReprobeAfterTrial(true, null, capturedAt, now));
        Assert.True(TeapotRelayDecisions.ShouldReprobeAfterTrial(true, 0.2, capturedAt, now));
        Assert.True(TeapotRelayDecisions.ShouldReprobeAfterTrial(true, 1, capturedAt, now));
        Assert.False(TeapotRelayDecisions.ShouldReprobeAfterTrial(true, 1.5, capturedAt, now));
        Assert.False(TeapotRelayDecisions.ShouldReprobeAfterTrial(false, 0.2, capturedAt, now));
    }

    [Fact]
    public void ActualCdAtTwoSecondBoundaryKeepsCurrentUntilRechecked()
    {
        var now = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TravelAvailability.Cooling, TeapotRelayDecisions.ActiveCooldown(now.AddMilliseconds(2001), now));
        Assert.Equal(TravelAvailability.ShortCooldown, TeapotRelayDecisions.ActiveCooldown(now.AddSeconds(2), now));
        Assert.Equal(TravelAvailability.ShortCooldown, TeapotRelayDecisions.ActiveCooldown(now.AddMilliseconds(1), now));
        Assert.Equal(TravelAvailability.CheckingCooldown, TeapotRelayDecisions.ActiveCooldown(now, now));
        Assert.Equal(TravelAvailability.CheckingCooldown, TeapotRelayDecisions.ActiveCooldown(now.AddSeconds(-1), now));
    }

    [Theory]
    [InlineData("1.8", 1.8)]
    [InlineData("08", 0.8)]
    [InlineData("1,5", 1.5)]
    [InlineData("2.1", 2.1)]
    [InlineData("18", null)]
    [InlineData("0", null)]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void CooldownParserDistinguishesShortCdAndUnknown(string? text, double? expected) =>
        Assert.Equal(expected, TeapotRelayDecisions.ParseCooldown(text, 15));

    [Fact]
    public void MavuikaBoardableFrameCompletesGroundReviewWithoutBreakingForward()
    {
        var stop = new TeapotTravelStopState();
        Assert.Equal(TeapotTravelStopStep.Dismount, stop.Observe(TeapotFooting.ActiveSkill, 1000, 1000, true, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Wait, stop.Observe(TeapotFooting.Boardable, 1100, 1100, true, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Wait, stop.Observe(TeapotFooting.Boardable, 1100, 1300, true, "玛薇卡"));
        Assert.Equal(TeapotTravelStopStep.Ready, stop.Observe(TeapotFooting.Boardable, 1300, 1300, true, "玛薇卡"));
    }

    [Fact]
    public void MavuikaCanBeSelectedForReboardingDuringBattleCooldownButCannotPressFromCache()
    {
        var now = new DateTime(2026, 12, 26, 16, 47, 2, DateTimeKind.Utc);
        var cast = now.AddSeconds(-6);
        var access = new TeapotMavuikaBoardAccess();
        var skill = TeapotRelayDecisions.BackgroundCooldown(false, now, default, false, default, cast, 9, 0, default, default);
        Assert.Equal(TravelAvailability.Cooling, skill);
        access.Observe(TeapotMavuikaIcon.Boardable, now);
        Assert.Equal(TravelAvailability.Reboard, access.Background(skill, now.AddMilliseconds(500), cast));
        access.ConsumeForSwitch(cast);
        Assert.Equal(TravelAvailability.Cooling, access.Background(skill, now.AddSeconds(1), cast));
        Assert.False(TeapotMavuikaRideState.CanStart(TeapotMavuikaIcon.Cooldown));
        Assert.False(TeapotMavuikaRideState.CanStart(TeapotMavuikaIcon.Unknown));
        Assert.True(TeapotMavuikaRideState.CanStart(TeapotMavuikaIcon.Boardable));
    }

    [Fact]
    public void A031ConfirmedRideAllowsOneNewCheckWithoutPersistingHealthAsCooldown()
    {
        var now = DateTime.UnixEpoch.AddSeconds(30);
        var cast = now.AddSeconds(-13);
        var access = new TeapotMavuikaBoardAccess();
        access.ConsumeForSwitch(cast);
        access.RememberRide(now.AddSeconds(-1.4));
        TravelAvailability Status() => access.Background(TravelAvailability.Cooling, now, cast);
        Assert.Equal(TravelAvailability.CheckBoard, Status());
        Assert.Equal(TravelAvailability.CheckBoard, access.Background(TravelAvailability.Cooling, now, cast));
        access.ConsumeForSwitch(cast);
        Assert.Equal(TravelAvailability.Cooling, Status());
        access.RememberRide(now.AddSeconds(-2.1));
        Assert.Equal(TravelAvailability.Cooling, Status());
        access.RememberRide(now);
        access.Observe(TeapotMavuikaIcon.Unknown, now);
        Assert.Equal(TravelAvailability.Cooling, Status());
    }

    [Theory]
    [InlineData(true, "path", true)]
    [InlineData(true, "target", true)]
    [InlineData(true, "teleport", false)]
    [InlineData(true, "orientation", false)]
    [InlineData(false, "path", false)]
    public void TeapotHealthRecoveryRunsAtMovementEndpointOnly(bool teapot, string type, bool expected) =>
        Assert.Equal(expected, PathExecutor.RecoverAtArrival(teapot, type));

    [Fact]
    public void ConfirmedReboardTakesPriorityOverIdleRelayButNotOngoingTravel()
    {
        string[] roles = ["玛薇卡", "安娜丝塔夏"];
        string? Choose(TravelAvailability ice) => TeapotRelayDecisions.Choose(roles[1], roles,
            name => name == roles[0] ? TravelAvailability.Reboard : ice, true);
        Assert.Equal(roles[0], Choose(TravelAvailability.Ready));
        Assert.Equal(roles[1], Choose(TravelAvailability.Active));
    }

    [Fact]
    public void C006EstimatedCooldownElapsedAllowsOneCheckButNotBlindSkillUse()
    {
        var now = DateTime.UnixEpoch.AddSeconds(40);
        var cast = now.AddSeconds(-18);
        var access = new TeapotMavuikaBoardAccess();
        var skill = TeapotRelayDecisions.BackgroundCooldown(false, now, default, false, default, cast, null, 0, default, default);
        Assert.Equal(TravelAvailability.Unknown, skill);
        string? Choose() => TeapotRelayDecisions.Choose("伊涅芙", ["玛薇卡", "安娜丝塔夏"],
            name => name == "玛薇卡" ? access.Background(skill, now, cast) : TravelAvailability.Ready, true);
        Assert.Equal("玛薇卡", Choose());
        Assert.Equal("玛薇卡", Choose()); // 切人失败尚未消耗复核机会
        access.ConsumeForSwitch(cast);
        Assert.Equal("安娜丝塔夏", Choose());
        Assert.False(TeapotMavuikaRideState.CanStart(TeapotMavuikaIcon.Unknown));
        Assert.Equal(TravelAvailability.CheckBoard, access.Background(skill, now, now.AddSeconds(-1)));
    }

    [Fact]
    public void MavuikaBackgroundProbeIsBoundedPerCastAndDoesNotRenewStaleEvidence()
    {
        var now = new DateTime(2026, 12, 26, 16, 47, 2, DateTimeKind.Utc);
        var cast = now.AddSeconds(-6);
        var access = new TeapotMavuikaBoardAccess();
        Assert.Equal(TravelAvailability.CheckBoard, access.Background(TravelAvailability.Cooling, now, cast));
        access.ConsumeForSwitch(cast);
        Assert.Equal(TravelAvailability.Cooling, access.Background(TravelAvailability.Cooling, now, cast));
        access.Observe(TeapotMavuikaIcon.Boardable, now);
        Assert.Equal(TravelAvailability.Cooling, access.Background(TravelAvailability.Cooling, now.AddSeconds(3), cast));
        Assert.Equal(TravelAvailability.CheckBoard, access.Background(TravelAvailability.Cooling, now.AddSeconds(1), now.AddMilliseconds(1)));
        access.Observe(TeapotMavuikaIcon.Riding, now);
        Assert.Equal(TravelAvailability.Cooling, access.Background(TravelAvailability.Cooling, now, cast));
        Assert.Equal(TravelAvailability.Cooling, access.Background(TravelAvailability.Cooling, now, default));
    }

    [Fact]
    public void NewerBattleCooldownOverridesOldReadyAndSingleCdDoesNotProveNoVaresaCharges()
    {
        var now = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        var previousObservation = now.AddSeconds(-10);
        var latestCast = now.AddSeconds(-1);
        Assert.Equal(TravelAvailability.Cooling, TeapotRelayDecisions.BackgroundCooldown(false, now, default, true,
            previousObservation, latestCast, 5, 0, default, default));
        Assert.Equal(TravelAvailability.Cooling, TeapotRelayDecisions.BackgroundCooldown(false, now, default, true,
            previousObservation, latestCast, null, 12, default, default));
        Assert.Equal(TravelAvailability.Ready, TeapotRelayDecisions.BackgroundCooldown(false, now, now.AddSeconds(5), false,
            previousObservation, latestCast, 0, 0, default, default));
        // JSON/其他茶包战斗入口可能使用不同 Avatar 对象；较新的共享跟踪记录也必须压过战前就绪缓存。
        Assert.Equal(TravelAvailability.Cooling, TeapotRelayDecisions.BackgroundCooldown(false, now, default, true,
            previousObservation, previousObservation, 0, 0, latestCast, now.AddSeconds(4)));
        Assert.Equal(TravelAvailability.Ready, TeapotRelayDecisions.BackgroundCooldown(false, now, default, true,
            latestCast, previousObservation, 0, 0, previousObservation, now.AddSeconds(4)));
        Assert.Equal(TravelAvailability.Unknown, TeapotRelayDecisions.BackgroundCooldown(true, now, default, false,
            default, latestCast, 5, 5, latestCast, now.AddSeconds(5)));
        Assert.Equal(TravelAvailability.Cooling, TeapotRelayDecisions.BackgroundCooldown(true, now, now.AddSeconds(3), false,
            previousObservation, latestCast, 5, 5, latestCast, now.AddSeconds(5)));
    }

    [Fact]
    public void SharedCooldownTrackerRetainsLatestObservationAndAcceptsConfirmedReady()
    {
        var name = $"relay-cd-test-{Guid.NewGuid():N}";
        var now = DateTime.UtcNow;
        ESkillCdTracker.RecordObservation(name, 5, now);
        ESkillCdTracker.RecordObservation(name, 15, now.AddSeconds(-1));
        var observation = ESkillCdTracker.GetLatestObservation(name);
        Assert.NotNull(observation);
        Assert.Equal(now, observation.Value.ObservedAt);
        Assert.Equal(now.AddSeconds(5), observation.Value.ReadyAt);
        ESkillCdTracker.RecordObservation(name, 0, now.AddMilliseconds(10));
        Assert.Equal(now.AddMilliseconds(10), ESkillCdTracker.GetLatestObservation(name)!.Value.ReadyAt);
        ESkillCdTracker.RecordObservation(name, 10, now);
        Assert.Equal(now.AddMilliseconds(10), ESkillCdTracker.GetLatestObservation(name)!.Value.ReadyAt);
        Assert.Equal(0, ESkillCdTracker.Record(name, double.NaN));
        Assert.Equal(0, ESkillCdTracker.Record(name, double.PositiveInfinity));
        Assert.Equal(now.AddMilliseconds(10), ESkillCdTracker.GetLatestObservation(name)!.Value.ReadyAt);
    }

    [Fact]
    public void UnknownVaresaChargeMayProbeOnlyIfThereIsNoReadyOrActualCoolingChoice()
    {
        string[] roles = ["瓦雷莎", "希诺宁"];
        Assert.Equal("瓦雷莎", TeapotRelayDecisions.Choose("瓦雷莎", roles, name =>
            name == "瓦雷莎" ? TravelAvailability.Unknown : TravelAvailability.Cooling));
        Assert.Equal("希诺宁", TeapotRelayDecisions.Choose("瓦雷莎", roles, name =>
            name == "瓦雷莎" ? TravelAvailability.Unknown : TravelAvailability.Ready));
        Assert.Null(TeapotRelayDecisions.Choose("瓦雷莎", roles, _ => TravelAvailability.Cooling));
        Assert.Equal("瓦雷莎", TeapotRelayDecisions.Choose("瓦雷莎", roles, _ => TravelAvailability.Ready));
    }

    private sealed class CdProbeImage : IDisposable
    {
        private int _disposed;
        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public void Dispose() => Volatile.Write(ref _disposed, 1);
    }

    [Fact]
    public void CooldownProbeDoesNotWaitOrDuplicateOcrAndReleasesOwnedCrop()
    {
        var probe = new TeapotCooldownProbe();
        var owner = new object();
        var capturedAt = DateTime.UtcNow;
        var image = new CdProbeImage();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            Assert.True(probe.TryStart(owner, capturedAt, () => image, copy =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return 1.5;
            }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            // 实际 OCR 被测试屏障阻塞时，主循环仍能查询状态（不等待），也不能再启动一个 OCR。
            Assert.False(probe.TryTake(owner, out _));
            Assert.False(probe.TryStart(owner, capturedAt, () => throw new InvalidOperationException("duplicate crop"), (CdProbeImage _) => 2d));
            Assert.False(image.Disposed);
        }
        finally { release.Set(); }
        TeapotCooldownProbe.Observation result = default;
        Assert.True(SpinWait.SpinUntil(() => probe.TryTake(owner, out result), TimeSpan.FromSeconds(5)));
        Assert.Equal(capturedAt, result.CapturedAt);
        Assert.Equal(1.5, result.Seconds);
        Assert.Null(result.Error);
        Assert.True(image.Disposed);
        Assert.False(probe.TryTake(owner, out _));
    }

    [Fact]
    public async Task SwitchingRoleOrBattleDiscardsOldOcrAndDoesNotQueueAnotherWhileBusy()
    {
        var oldProbe = new TeapotCooldownProbe();
        var newProbe = new TeapotCooldownProbe();
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true, RelayCdProbe = oldProbe };
        var oldOwner = new object();
        var newOwner = new object();
        var oldImage = new CdProbeImage();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            Assert.True(oldProbe.TryStart(oldOwner, DateTime.UtcNow, () => oldImage, copy =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return 9d;
            }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            // 实际路线交接入口必须立即结束，不等待仍被屏障阻塞的 OCR。
            await point.StopRelayActionAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(oldImage.Disposed);
            Assert.False(newProbe.TryStart(newOwner, DateTime.UtcNow, () => throw new InvalidOperationException("busy"), (CdProbeImage _) => 0.5));
        }
        finally { release.Set(); }
        var newImage = new CdProbeImage();
        Assert.True(SpinWait.SpinUntil(() => newProbe.TryStart(newOwner, DateTime.UtcNow, () => newImage, _ => 0.5), TimeSpan.FromSeconds(5)));
        Assert.True(oldImage.Disposed);
        Assert.False(oldProbe.TryTake(oldOwner, out _));
        TeapotCooldownProbe.Observation result = default;
        Assert.True(SpinWait.SpinUntil(() => newProbe.TryTake(newOwner, out result), TimeSpan.FromSeconds(5)));
        Assert.Equal(0.5, result.Seconds);
        Assert.True(newImage.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkillStartsWhileOcrIsBlockedAndCompletionKeepsOnlyUsableResult(bool castSucceeded)
    {
        var probe = new TeapotCooldownProbe();
        var point = new PathExecutor.TeapotHurryOnState { RelayManaged = true, RelayCdProbe = probe };
        var owner = new object();
        var image = new CdProbeImage();
        var capturedAt = DateTime.UtcNow;
        using var ocrEntered = new ManualResetEventSlim();
        using var releaseOcr = new ManualResetEventSlim();
        var releaseSkill = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool keyDown = false;
        try
        {
            Assert.True(probe.TryStart(owner, capturedAt, () => image, _ =>
            {
                ocrEntered.Set();
                if (!releaseOcr.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return 1.5;
            }));
            Assert.True(ocrEntered.Wait(TimeSpan.FromSeconds(5)));
            // CD recognition is deliberately blocked. The actual controlled skill-start API still issues its input now.
            Assert.True(point.TryStartRelayStartupAction(async token =>
            {
                keyDown = true;
                try { await releaseSkill.Task.WaitAsync(token); }
                finally { keyDown = false; }
            }, CancellationToken.None));
            Assert.True(keyDown);
            Assert.False(probe.TryTake(owner, out _));
            Assert.False(point.SoloAction.IsCompleted);
            Assert.False(point.TryStartRelayStartupAction(_ => Task.CompletedTask, CancellationToken.None));
            releaseSkill.SetResult(true);
            await point.SoloAction.WaitAsync(TimeSpan.FromSeconds(5));
            await point.StopRelayActionAsync(CancellationToken.None, discardCooldownProbe: castSucceeded).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(keyDown);
            Assert.False(point.RelayStartupActionOwned);
            Assert.False(image.Disposed); // neither successful nor unsuccessful completion waits for OCR.
        }
        finally { releaseSkill.TrySetResult(true); releaseOcr.Set(); }
        if (!castSucceeded)
        {
            TeapotCooldownProbe.Observation result = default;
            Assert.True(SpinWait.SpinUntil(() => probe.TryTake(owner, out result), TimeSpan.FromSeconds(5)));
            Assert.Equal(capturedAt, result.CapturedAt);
            Assert.Equal(1.5, result.Seconds);
        }
        else
        {
            Assert.True(SpinWait.SpinUntil(() => image.Disposed, TimeSpan.FromSeconds(5)));
            Assert.False(probe.TryTake(owner, out _));
            // A later probe cannot be queued on top of old OCR; wait only in this test, never in navigation.
            var nextProbe = new TeapotCooldownProbe();
            var nextOwner = new object();
            Assert.True(SpinWait.SpinUntil(() => nextProbe.TryStart(nextOwner, DateTime.UtcNow, () => new CdProbeImage(), _ => null), TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => nextProbe.TryTake(nextOwner, out _), TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public void MavuikaStartupConfirmationIsProtectedAcrossDistanceThreshold()
    {
        var cast = DateTime.UtcNow;
        Assert.True(TeapotRelayDecisions.AwaitingMavuikaStart(true, cast, cast.AddMilliseconds(1500)));
        Assert.False(TeapotRelayDecisions.AwaitingMavuikaStart(true, cast, cast.AddSeconds(2)));
        Assert.False(TeapotRelayDecisions.AwaitingMavuikaStart(false, cast, cast.AddMilliseconds(100)));
    }

    [Fact]
    public void StartupAndBrakingAreSeparateAndIceRemainsEligibleAfterMavuikaEnds()
    {
        var point = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Dash.Code };
        var straight = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Dash.Code };
        var fight = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Dash.Code, Action = ActionEnum.Fight.Code };
        Assert.False(TeapotRelayDecisions.Approaching("连续赶路", point, straight, 60, 29, "玛薇卡", 45, false));
        Assert.False(TeapotRelayDecisions.Approaching("连续赶路", point, straight, 60, 38, "玛薇卡", 20, true));
        Assert.False(TeapotRelayDecisions.Approaching("连续赶路", point, fight, 60, 20, "玛薇卡", 90, false));
        Assert.False(TeapotRelayDecisions.Approaching("连续赶路", point, fight, 60, 35, "安娜丝塔夏", 30, false));
        Assert.False(TeapotRelayDecisions.Approaching("连续赶路", point, fight, 60, 35, "瓦雷莎", 30, false));
        Assert.False(TeapotRelayDecisions.Approaching("连续赶路", point, fight, 60, 29, "希诺宁", 30, false));
        var eligible = TeapotRelayDecisions.StartupCandidates("玛薇卡", "安娜丝塔夏",
            ["玛薇卡", "安娜丝塔夏"], 35, role => role == "玛薇卡" ? 45 : 30,
            role => !TeapotRelayDecisions.Approaching("连续赶路", point, fight, 60, 35, role, role == "玛薇卡" ? 45 : 30, false));
        Assert.Equal(new[] { "安娜丝塔夏" }, eligible); // 只在先前技能确认结束后才走启动筛选
    }

    [Fact]
    public void OnlyPlainContinuousGroundNodesCarryTravelIntoApproachNotOutOfIt()
    {
        var current = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Run.Code };
        var next = new Waypoint { Type = WaypointType.Path.Code, MoveMode = MoveModeEnum.Dash.Code };
        Assert.True(TeapotRelayDecisions.CanContinue("连续赶路", current, next, 60));
        Assert.False(TeapotRelayDecisions.CanContinue("精准靠近", current, next, 60));
        Assert.True(TeapotRelayDecisions.Approaching("连续赶路", current, next, 60, 20, "玛薇卡", 45, true));
        next.Type = WaypointType.Target.Code;
        Assert.False(TeapotRelayDecisions.Approaching("连续赶路", current, next, 60, 20, "玛薇卡", 45, false));
        Assert.False(TeapotRelayDecisions.CanContinue("连续赶路", next, current, 60));
        Assert.True(TeapotRelayDecisions.Approaching("精准靠近", current, next, 60, 20, "玛薇卡", 45, false));
        Assert.False(TeapotRelayDecisions.CanTravel("安娜丝塔夏", MoveModeEnum.Climb.Code, true));
        Assert.True(TeapotRelayDecisions.CanTravel("玛薇卡", MoveModeEnum.Fly.Code, true));
        Assert.False(TeapotRelayDecisions.CanTravel("玛薇卡", MoveModeEnum.Fly.Code, false));
    }

    [Theory]
    [InlineData("连续赶路", "fight", "dash", true, false, true)]
    [InlineData("连续赶路", "fight", "run", true, false, true)]
    [InlineData("连续赶路", "fight", "walk", true, false, true)]
    [InlineData("连续赶路", "", "dash", true, false, true)]
    [InlineData("连续赶路", "fight", "dash", true, true, false)] // 技能仍在持续，不抢普通右键。
    [InlineData("连续赶路", "fight", "dash", false, false, false)]
    [InlineData("连续赶路", "fight", "jump", true, false, false)]
    [InlineData("连续赶路", "combat_script", "dash", true, false, false)]
    [InlineData("精准靠近", "fight", "dash", true, false, false)]
    public void OrdinarySprintResumesAfterTravelOnlyAtAllowedGroundApproach(string mode, string action,
        string move, bool ground, bool activeSkill, bool expected)
    {
        var point = new Waypoint { Type = WaypointType.Path.Code, Action = action, MoveMode = move };
        Assert.Equal(expected, TeapotRelayDecisions.CanRestoreApproachSprint(mode, point, move, ground, activeSkill));
        point.Type = WaypointType.Target.Code;
        if (action != ActionEnum.Fight.Code)
            Assert.False(TeapotRelayDecisions.CanRestoreApproachSprint(mode, point, move, ground, activeSkill));
    }

    [Theory]
    [InlineData(true, 5.1, true, false, true)]
    [InlineData(true, 5, true, false, false)]
    [InlineData(false, 35, true, false, false)]
    [InlineData(true, 21, false, false, true)]
    [InlineData(true, 21, false, true, false)]
    [InlineData(true, 36, false, true, true)]
    [InlineData(false, 60, false, false, false)]
    public void OrdinarySprintRespectsFightThresholdAndRestoredNormalDistance(bool allowed, double distance, bool fight,
        bool slowApproach, bool expected) =>
        Assert.Equal(expected, TeapotRelayDecisions.ShouldOrdinarySprint(allowed, distance, fight, slowApproach));

    [Fact]
    public void OrdinarySprintPermissionDoesNotReopenSpecialTravelOrPretendKeyAlreadyPressed()
    {
        var point = new PathExecutor.TeapotHurryOnState { RelayApproaching = true, HurryOnLogo = false };
        point.SuppressOrdinarySprint();
        Assert.False(TeapotRelayDecisions.ShouldOrdinarySprint(point.SprintMouseLogo, 25, true));
        point.RestoreOrdinarySprint();
        Assert.True(point.RelayApproaching);
        Assert.False(point.HurryOnLogo);
        Assert.True(point.OrdinarySprintAfterTravel);
        Assert.True(TeapotRelayDecisions.ShouldOrdinarySprint(point.SprintMouseLogo, 10, true));
        Assert.True(TeapotRelayDecisions.NeedsRunSprintUpdate(true, true, false)); // 旧 fastMode=true，但此前从没按下右键。
        Assert.False(TeapotRelayDecisions.NeedsRunSprintUpdate(true, true, true));
        Assert.True(TeapotRelayDecisions.NeedsRunSprintUpdate(false, true, true));
        Assert.True(TeapotRelayDecisions.NeedsRunSprintUpdate(false, false, true)); // 许可关闭、记录清零，但真实右键仍按住，必须松键。
        Assert.False(TeapotRelayDecisions.NeedsRunSprintUpdate(false, false, false));
        point.SuppressOrdinarySprint();
        Assert.False(point.OrdinarySprintAfterTravel);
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
    public void AllSupportedRolesJumpAtTwoSecondsAndExitAtFourWithoutRestartingTimer()
    {
        foreach (string role in new[] { "玛薇卡", "瓦雷莎", "希诺宁", "安娜丝塔夏" })
        {
            var stall = new TeapotStallJump();
            bool travelRole = TeapotStallJump.ExitForRole(role) != TeapotStallExit.None;
            Assert.Equal(TeapotStallAction.None, stall.Observe(100, 100, TimeSpan.Zero, true, travelRole));
            Assert.Equal(TeapotStallAction.None, stall.Observe(100.1, 100.1, TimeSpan.FromSeconds(1.9), true, travelRole));
            Assert.Equal(TeapotStallAction.Jump, stall.Observe(100.2, 100.2, TimeSpan.FromSeconds(2), true, travelRole));
            Assert.Equal(TeapotStallAction.None, stall.Observe(100.3, 100.3, TimeSpan.FromSeconds(3), true, travelRole));
            Assert.Equal(TeapotStallAction.ExitHurry, stall.Observe(100.3, 100.4, TimeSpan.FromSeconds(4), true, travelRole));
        }
        Assert.Equal(TeapotStallExit.Dismount, TeapotStallJump.ExitForRole("玛薇卡"));
        Assert.Equal(TeapotStallExit.Brake, TeapotStallJump.ExitForRole("瓦雷莎"));
        Assert.Equal(TeapotStallExit.LeaveSkill, TeapotStallJump.ExitForRole("希诺宁"));
        Assert.Equal(TeapotStallExit.LeaveSkill, TeapotStallJump.ExitForRole("安娜丝塔夏"));
        Assert.Equal(TeapotStallExit.None, TeapotStallJump.ExitForRole("班尼特"));
    }

    [Fact]
    public void IceStallJumpBlocksRestartAndExitRefreshesFiveSecondsEvenAfterMoving()
    {
        const string ice = TeapotRelayDecisions.Anastasya;
        var stall = new TeapotStallJump();
        Assert.True(stall.CanResumeTravel(ice, TimeSpan.Zero));
        stall.Observe(100, 100, TimeSpan.Zero, true, true);
        var jump = stall.Observe(100, 100, TimeSpan.FromSeconds(2), true, true);
        Assert.Equal(TeapotStallAction.Jump, jump);
        stall.MarkRecoveryIssued(jump, ice, TimeSpan.FromSeconds(2));
        Assert.False(stall.CanResumeTravel(ice, TimeSpan.FromSeconds(2)));
        Assert.False(stall.CanResumeTravel(ice, TimeSpan.FromMilliseconds(6999)));
        Assert.True(stall.CanResumeTravel(ice, TimeSpan.FromSeconds(7)));

        var exit = stall.Observe(100, 100, TimeSpan.FromSeconds(4), true, true, true);
        Assert.Equal(TeapotStallAction.ExitHurry, exit);
        stall.MarkRecoveryIssued(exit, ice, TimeSpan.FromSeconds(4));
        stall.BlockAt(100, 100);
        Assert.False(stall.IsBlocked(101, 100, true));
        stall.Observe(0, 0, TimeSpan.Zero, false); // 切人时清理采样窗口。
        Assert.False(stall.CanResumeTravel(ice, TimeSpan.FromMilliseconds(8999)));
        Assert.True(stall.CanResumeTravel(ice, TimeSpan.FromSeconds(9)));
    }

    [Fact]
    public void IceStallCooldownAllowsOtherRelayCandidatesAndIgnoresTheirRecovery()
    {
        const string ice = TeapotRelayDecisions.Anastasya;
        var stall = new TeapotStallJump();
        stall.MarkRecoveryIssued(TeapotStallAction.ExitHurry, "玛薇卡", TimeSpan.FromSeconds(1));
        Assert.True(stall.CanResumeTravel(ice, TimeSpan.FromSeconds(2)));
        stall.MarkRecoveryIssued(TeapotStallAction.Jump, ice, TimeSpan.FromSeconds(2));
        string[] Candidates(int seconds) => TeapotRelayDecisions.StartupCandidates("自动", null,
            ["玛薇卡", ice], 100, _ => 25, name => stall.CanResumeTravel(name, TimeSpan.FromSeconds(seconds)));
        stall.Reset();
        Assert.False(stall.CanResumeTravel(ice, TimeSpan.FromSeconds(3)));
        Assert.True(new TeapotStallJump().CanResumeTravel(ice, TimeSpan.FromSeconds(3)));
        Assert.Equal(new[] { "玛薇卡" }, Candidates(6));
        Assert.Equal(new[] { ice }, Candidates(7));
    }

    [Fact]
    public void OwnJumpTransientFlightAndMissingCoordinatesDoNotResetFourSecondWindow()
    {
        var stall = new TeapotStallJump();
        Assert.Equal(TeapotStallAction.None, stall.Observe(100, 100, TimeSpan.Zero, true, true));
        Assert.Equal(TeapotStallAction.Jump, stall.Observe(100.2, 100, TimeSpan.FromSeconds(2), true, true));
        stall.MarkRecoveryIssued(TeapotStallAction.Jump, null, TimeSpan.FromSeconds(2));
        // 真实跳跃可能暂时被识别为飞行/攀爬，或小地图丢帧。期间绝不执行退出，但保留原窗口。
        Assert.Equal(TeapotStallAction.None, stall.Observe(100.3, 100, TimeSpan.FromSeconds(2.4), false, false, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(0, 0, TimeSpan.FromSeconds(3.1), false, false, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(100.4, 100, TimeSpan.FromSeconds(3.8), false, true, true));
        Assert.Equal(TeapotStallAction.ExitHurry, stall.Observe(100.4, 100, TimeSpan.FromSeconds(4.1), true, true, true));
    }

    [Fact]
    public void TravelStateFlickerDoesNotRestartCoordinateTimer()
    {
        var stall = new TeapotStallJump();
        stall.Observe(100, 100, TimeSpan.Zero, true, true);
        Assert.Equal(TeapotStallAction.Jump, stall.Observe(100, 100, TimeSpan.FromSeconds(2), true, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(100, 100, TimeSpan.FromSeconds(3), true, false));
        Assert.Equal(TeapotStallAction.ExitHurry, stall.Observe(100, 100, TimeSpan.FromSeconds(4), true, true));
    }

    [Fact]
    public void JumpThatActuallyMovesAtLeastOneStartsNewWindowAndBlockRequiresFreshProgress()
    {
        var stall = new TeapotStallJump();
        stall.Observe(100, 100, TimeSpan.Zero, true, true);
        Assert.Equal(TeapotStallAction.Jump, stall.Observe(100, 100, TimeSpan.FromSeconds(2), true, true));
        stall.MarkRecoveryIssued(TeapotStallAction.Jump, null, TimeSpan.FromSeconds(2));
        Assert.Equal(TeapotStallAction.None, stall.Observe(101, 100, TimeSpan.FromSeconds(2.5), false, true, true));
        Assert.Equal(TeapotStallAction.None, stall.Observe(101, 100, TimeSpan.FromSeconds(4), true, true, true));
        stall.BlockAt(100, 100);
        Assert.True(stall.IsBlocked(101.2, 100, false));
        Assert.True(stall.IsBlocked(100.99, 100, true));
        Assert.True(stall.IsBlocked(0, 0, true));
        Assert.False(stall.IsBlocked(101, 100, true));
        Assert.False(stall.IsBlocked(100, 100, true));
    }

    [Theory]
    [InlineData(false, "玛薇卡")]
    [InlineData(false, "瓦雷莎")]
    [InlineData(false, "希诺宁")]
    [InlineData(true, "安娜丝塔夏")]
    [InlineData(true, "玛薇卡")]
    [InlineData(true, "瓦雷莎")]
    [InlineData(true, "希诺宁")]
    public void OrdinaryEscapeRequiresAnEntireNewWindowAfterConfirmedExit(bool relay, string role)
    {
        var point = new PathExecutor.TeapotHurryOnState { StallManaged = !relay, RelayManaged = relay };
        var stall = new TeapotStallJump();
        var location = new OpenCvSharp.Point2f(100, 100);
        var start = DateTime.UnixEpoch;
        var window = new OrdinaryStuckWindow(start);
        bool Stuck(int ms) => window.Observe(location, start.AddMilliseconds(ms), 0, point.OwnsStallDetection);

        // 先积累到再来一个样本就会触发的程度。只配置角色、尚未启动技能时普通寻路照常采样。
        for (int i = 1; i <= 8; i++) Assert.False(Stuck(i * 1001));
        for (int i = 0; i <= 4; i++)
        {
            int tick = 9000 + i * 1000;
            var now = TimeSpan.FromMilliseconds(tick);
            // 跳跃后持续漏检至第 4 秒，不能清掉这轮计时，也不能把旧样本交回普通脱困。
            point.ObserveSkillTravel(i <= 2, tick, !stall.InJumpGrace(now));
            Assert.True(point.OwnsStallDetection);
            Assert.False(Stuck(tick));
            var action = stall.Observe(100, 100, now, point.SkillTravelActive, true, true);
            if (action == TeapotStallAction.Jump) stall.MarkRecoveryIssued(TeapotStallAction.Jump, null, now);
            Assert.Equal(i == 2 ? TeapotStallAction.Jump : i == 4 ? TeapotStallAction.ExitHurry : TeapotStallAction.None, action);
        }

        point.BeginStallExit(location);
        var exit = Assert.IsType<TeapotTravelStopState>(point.StallExit);
        var brake = role == "瓦雷莎";
        Assert.Equal(brake ? TeapotTravelStopStep.Brake : TeapotTravelStopStep.Dismount,
            exit.Observe(brake ? TeapotFooting.BrakeRequired : TeapotFooting.ActiveSkill, 13100, 13100, false, role));
        Assert.Equal(TeapotTravelStopStep.Wait, exit.Observe(TeapotFooting.Unknown, 13400, 13400, false, role));
        Assert.True(point.StallMovementPaused);
        Assert.False(Stuck(14134));
        Assert.Equal(TeapotTravelStopStep.Wait, exit.Observe(TeapotFooting.Ground, 14300, 14300, false, role));
        Assert.Equal(TeapotTravelStopStep.Ready, exit.Observe(TeapotFooting.Ground, 14500, 14500, false, role));
        stall.BlockAt(100, 100);
        point.StallBlockedLastFrame = true;
        point.ConfirmTravelStopped();
        Assert.False(point.TravelStopRequested);
        Assert.False(point.StallMovementPaused);
        Assert.True(point.StallSuppressSprint);
        Assert.False(point.OwnsStallDetection);
        Assert.False(Stuck(15000));
        for (int i = 1; i <= 8; i++)
        {
            Assert.True(stall.IsBlocked(100, 100, true));
            Assert.False(Stuck(15000 + i * 1034));
        }
        Assert.True(Stuck(15000 + 9 * 1034));
        Assert.False(stall.IsBlocked(101, 100, true));
    }

    [Fact]
    public void FreshWalkingAfterTravelPreservesOrdinarySamplingAndProgressThresholds()
    {
        var start = DateTime.UnixEpoch;
        var window = new OrdinaryStuckWindow(start);
        bool Stuck(int ms, float x, int compensation = 0) =>
            window.Observe(new OpenCvSharp.Point2f(x, 100), start.AddMilliseconds(ms), compensation, false);
        for (int i = 1; i <= 8; i++) Assert.False(Stuck(i * 1001, 100));
        Assert.False(Stuck(9508, 100, 500)); // 严格大于 1000ms + 补偿时间
        Assert.True(Stuck(9509, 100, 500));
        window.Suspend();
        Assert.False(Stuck(30000, 100));
        for (int i = 1; i <= 8; i++) Assert.False(Stuck(30000 + i * 1001, 100));
        Assert.False(Stuck(39009, 103)); // 位移等于 3 时不能脱困
        for (int i = 10; i <= 20; i++) Assert.False(Stuck(30000 + i * 1001, 103 + i));
    }

    [Fact]
    public void SkillStartupAndUnknownFramesDoNotHandControlToOrdinaryEscape()
    {
        var point = new PathExecutor.TeapotHurryOnState { StallManaged = true };
        Assert.False(point.OwnsStallDetection);
        point.MarkSkillInput();
        Assert.True(point.OwnsStallDetection);
        point.ConfirmTravelStopped();
        point.ObserveSkillTravel(true, 1000, true);
        point.ObserveSkillTravel(false, 1100, true);
        point.ObserveSkillTravel(false, 1300, false);
        point.ObserveSkillTravel(null, 1400, true);
        point.ObserveSkillTravel(false, 1500, true);
        point.ObserveSkillTravel(false, 1500, true);
        Assert.True(point.OwnsStallDetection);
        point.ObserveSkillTravel(false, 1700, true);
        Assert.False(point.OwnsStallDetection);
        point.BeginStallExit(new OpenCvSharp.Point2f(100, 100));
        Assert.True(point.OwnsStallDetection);
        var exit = point.StallExit!;
        Assert.Equal(TeapotTravelStopStep.Wait, exit.Observe(TeapotFooting.Unknown, 2000, 2000, false));
        Assert.Equal(TeapotTravelStopStep.Failed, exit.Observe(TeapotFooting.Unknown, 14000, 14000, false));
        Assert.True(point.OwnsStallDetection);
    }

    [Fact]
    public async Task StallCancellationRequestReturnsBeforeBothInputOwnersRelease()
    {
        var point = new PathExecutor.TeapotHurryOnState { StallManaged = true };
        var token = point.RelayToken(CancellationToken.None);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var skillReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var movementReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        point.SoloAction = HoldUntilCancelled(skillReleased);
        point.MovementAction = HoldUntilCancelled(movementReleased);
        point.RequestHurryStop();
        Assert.True(token.IsCancellationRequested);
        Assert.True(point.HurryInputBusy); // cleanup is deliberately delayed; the navigation thread did not wait.
        release.SetResult(true);
        await Task.WhenAll(skillReleased.Task, movementReleased.Task).WaitAsync(TimeSpan.FromSeconds(5));
        await point.StopRelayActionAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(point.HurryInputBusy);

        async Task HoldUntilCancelled(TaskCompletionSource<bool> released)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { await release.Task; released.SetResult(true); }
        }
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
