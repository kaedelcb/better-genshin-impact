using System.Text.Json;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.OneDragon;
using Microsoft.Extensions.Logging.Abstractions;
using Rect = OpenCvSharp.Rect;
using UidStatus = BetterGenshinImpact.Service.OneDragon.OneDragonAccountCapability.UidVerifyStatus;
using Phase = BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing.ArtifactsGroupPurchasingPhase;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public sealed class ArtifactsGroupPurchasingTests : IDisposable
{
    private readonly string _assets = Path.Combine(Path.GetTempPath(), "bgi-group-purchase-test-" + Guid.NewGuid().ToString("N"));
    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["host"] = "主号", ["x"] = "小号甲", ["y"] = "小号乙", ["z"] = "小号丙"
    };
    private static ArtifactsGroupPurchasingContext Context(string uid = "host") => new("round-1", uid, "host", Names);
    private static ArtifactsGroupPurchasingMember[] Positioned() =>
    [
        new("x", 2, Phase.Positioned, WasPositioned: true),
        new("y", 3, Phase.Positioned, WasPositioned: true),
        new("z", 4, Phase.Positioned, WasPositioned: true)
    ];

    [Fact]
    public void SoloTaskRegistry_OnlyAddsNativeGroupPurchasingWithOriginalDefaults()
    {
        Assert.Contains(AutoArtifactsGroupPurchasingTask.TaskName, SoloTaskRegistry.AvailableTasks);
        Assert.IsType<AutoArtifactsGroupPurchasingTask>(SoloTaskRegistry.CreateTask("狗粮团购", null));
        var definitions = SoloTaskRegistry.GetSettingItems("狗粮团购");
        var route = Assert.Single(definitions.Where(item => item.Name == "p1EndingRoute"));
        Assert.Equal("枫丹高塔", route.DefaultValue);
        Assert.Equal(new[] { "枫丹高塔", "茶叶", "清籁丸", "风息花" }, route.Options);
        Assert.All(definitions.Where(item => item.Type == "bool"), item => Assert.Equal(false, item.DefaultValue));
        Assert.Equal(string.Empty, Assert.Single(definitions, item => item.Name == "partyName").DefaultValue);
        Assert.Equal("枫原万叶", Assert.Single(definitions, item => item.Name == "startAvatarName").DefaultValue);
        Assert.Equal(8, definitions.Count);
        Assert.Equal(new[] { 0.90, 50.0, 100.0 }, definitions.Where(item => item.Type == "number").Select(item => Assert.IsType<double>(item.DefaultValue)));
        var defaults = ArtifactsGroupPurchasingSettings.Read(null);
        Assert.Equal(new ArtifactsGroupPurchasingSettings("枫丹高塔", false, false), defaults);
        Assert.Equal(new ArtifactsGroupPurchasingPickupSettings(0.90, 50, 100), defaults.Pickup);
    }

    [Fact]
    public void SerializedSettings_KeepFourRouteChoicesAndIndependentExtras()
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, object?>>("""
            {"p1EndingRoute":"风息花","runExtra":false,"runExtraSnezhnaya":true,"partyName":" 狗粮队 ","startAvatarName":" 钟离 "}
            """);
        Assert.Equal(new ArtifactsGroupPurchasingSettings("风息花", false, true, "狗粮队", "钟离"), ArtifactsGroupPurchasingSettings.Read(values));
        Assert.Equal(new ArtifactsGroupPurchasingSettings("茶叶", true, false, "", ""), ArtifactsGroupPurchasingSettings.Read(new()
        {
            ["p1EndingRoute"] = "茶叶", ["runExtra"] = true, ["startAvatarName"] = " "
        }));
    }

    [Theory]
    [InlineData("{\"pickupMatchThreshold\":0.94,\"pickupScanDelayMs\":72,\"pickupInteractionDelayMs\":145}", 0.94, 72, 145)]
    [InlineData("{\"pickupMatchThreshold\":\"1.4\",\"pickupScanDelayMs\":0,\"pickupInteractionDelayMs\":3000}", 1.0, 16, 2000)]
    [InlineData("{\"pickupMatchThreshold\":\"NaN\",\"pickupScanDelayMs\":null,\"pickupInteractionDelayMs\":\"invalid\"}", 0.90, 50, 100)]
    public void SerializedPickupSettings_UseOverridesAndKeepSafeFallbacks(string json, double threshold, int scanDelay, int interactionDelay)
    {
        var stored = JsonSerializer.Deserialize<Dictionary<string, object?>>(json);
        Assert.Equal(new ArtifactsGroupPurchasingPickupSettings(threshold, scanDelay, interactionDelay),
            ArtifactsGroupPurchasingSettings.Read(stored).Pickup);
    }

    [Fact]
    public void RouteSources_UseActualPackageFoldersAndHandoffFileLast()
    {
        var routes = CreateRoutes();
        CreateFile("度假村", "前执行", "030.json");
        var files = routes.Files("度假村", "前执行");
        Assert.Equal(new[] { "度假村/前执行/001.json", "度假村/前执行/030.json", "度假村/前执行/9999度假村T人点.json" },
            files.Select(routes.RouteId));
        Assert.True(ArtifactsGroupPurchasingRoutes.IsHandoffRoute(files[^1]));
        Assert.Equal(new ArtifactsGroupPurchasingPoint(14031, 440), routes.ReadAnchor(2));
        Assert.True(routes.ReadAnchor(2).IsNear(14031, 460));
        Assert.False(routes.ReadAnchor(2).IsNear(14031, 461));
    }

    [Fact]
    public async Task LastHolderLeaves_MissingHostLayoutWaitsForFreshFrame_WithoutBorrowingTwoPlayerSlots()
    {
        var host = new MultiGameStatus { IsHost = true, IsInMultiGame = true, PlayerCount = 1 };
        var two = new Dictionary<string, List<Rect>> { ["1p_2"] = [new(1, 1, 2, 2), new(1, 5, 2, 2)] };
        var pending = PartyAvatarSideIndexHelper.GetLegacyMultiplayerRects(host, two, two);
        Assert.Empty(pending.Indices);
        Assert.Empty(pending.Icons);
        Assert.Equal(4, host.MaxControlAvatarCount);

        var reads = 0;
        var waits = 0;
        var recovered = new List<Rect> { new(1, 1, 2, 2), new(1, 5, 2, 2), new(1, 9, 2, 2), new(1, 13, 2, 2) };
        var layout = await RunnerContext.RecognizeTeamAsync(() => ++reads < 3 ? null : recovered,
            NullLogger.Instance, CancellationToken.None, (ms, _) =>
            {
                Assert.True(ms >= 100);
                waits++;
                return Task.CompletedTask;
            });
        Assert.Same(recovered, layout);
        Assert.Equal(3, reads);
        Assert.Equal(2, waits);

        host.PlayerCount = 2;
        var ready = PartyAvatarSideIndexHelper.GetLegacyMultiplayerRects(host, two, two);
        Assert.Equal(two["1p_2"], ready.Indices);
        Assert.NotSame(two["1p_2"], ready.Icons);
        Assert.Empty(PartyAvatarSideIndexHelper.GetLegacyMultiplayerRects(host, two, new Dictionary<string, List<Rect>>()).Indices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingTeamLayout_IsBoundedAndNeverUsesPreviousTeamOrIgnoresStop(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var reads = 0;
        var pending = RunnerContext.RecognizeTeamAsync<object>(() => { reads++; return null; }, NullLogger.Instance,
            stop.Token, (_, _) => { if (cancel) stop.Cancel(); return Task.CompletedTask; });
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Equal(cancel ? 1 : 5, reads);
    }

    [Fact]
    public async Task EndOfShortCollectionWaitsForFirstScanAndHonorsCancellation()
    {
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(await ArtifactsGroupPurchasingGame.ConfirmFirstScanAsync(scanned.Task, default, 0));
        var waiting = ArtifactsGroupPurchasingGame.ConfirmFirstScanAsync(scanned.Task, default);
        Assert.False(waiting.IsCompleted);
        scanned.SetResult();
        Assert.True(await waiting);
        using var stop = new CancellationTokenSource();
        var pending = ArtifactsGroupPurchasingGame.ConfirmFirstScanAsync(new TaskCompletionSource().Task, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArtifactsGroupPurchasingGame.ConfirmFirstScanAsync(scanned.Task, stop.Token));
    }

    [Fact]
    public async Task HandoffPosition_RechecksOnlyObservationOnTransientCaptureOrMapFailure()
    {
        var reads = 0;
        var result = await ArtifactsGroupPurchasingGame.ObserveAsync<bool>(() => ++reads switch
        {
            1 => throw new RetryException("截图尚未恢复"),
            2 => throw new MapPositionNotRecognizedException("坐标暂未知"),
            3 => Task.FromResult<bool?>(null),
            _ => Task.FromResult<bool?>(true)
        }, NullLogger.Instance, CancellationToken.None, attempts: 5, delay: (_, _) => Task.CompletedTask);
        Assert.True(result);
        Assert.Equal(4, reads);
        var missed = await ArtifactsGroupPurchasingGame.ObserveAsync(() => Task.FromResult<bool?>(false),
            NullLogger.Instance, CancellationToken.None, attempts: 5, delay: (_, _) => throw new Exception("已确认的位置不能当未知重试"));
        Assert.False(missed);
    }

    [Fact]
    public void CollectionOnceStarted_CannotReplayAfterAnUnknownEffect_AndStopPreventsStarting()
    {
        var starts = 0;
        var collection = new PathExecutor.SinglePassCollection(() => { starts++; throw new RetryException("拾取结果未知"); });
        Assert.ThrowsAny<OperationCanceledException>(() => collection.Start(new CancellationToken(true)));
        Assert.False(collection.Started);
        Assert.Equal(0, starts);
        Assert.Throws<RetryException>(() => collection.Start(CancellationToken.None));
        Assert.True(collection.Started);
        collection.Start(CancellationToken.None);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task GroupUidGate_RejectsDifferentLocalAccountAndManualStopBeforeAnyGameAccess()
    {
        using var round = new ArtifactsGroupPurchasingScope(Context("x"), new Channel(new(true, Positioned()), []));
        await Assert.ThrowsAsync<AccountMismatchException>(() => ExpectedUidGate.VerifyOrThrowAsync("y", CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExpectedUidGate.VerifyOrThrowAsync("x", new CancellationToken(true)));
    }

    [Theory]
    [InlineData(UidStatus.PreparationNotStarted, JobErrorCodes.AccountPreparationNotStarted)]
    [InlineData(UidStatus.ReadFailed, JobErrorCodes.PrerequisiteOutcomeUnknown)]
    public void GroupUidGate_DistinguishesPreparationAndReadFailureFromActualMismatch(UidStatus status, string expectedCode)
    {
        var failure = Assert.Throws<PrerequisiteFailedException>(() => ExpectedUidGate.RequireGroupUidMatch(new(status, "未确认")));
        Assert.Equal(expectedCode, failure.Code);
        Assert.Throws<AccountMismatchException>(() => ExpectedUidGate.RequireGroupUidMatch(new(UidStatus.Mismatch, "账号不符")));
        ExpectedUidGate.RequireGroupUidMatch(new(UidStatus.Matched, null));
    }

    [Fact]
    public async Task SharedShortRoutesRunOneStandaloneCollectionAndAllThreeHandoffs()
    {
        var routes = CreateRoutes();
        var folder = routes.Folder("枫丹高塔", "前执行");
        File.WriteAllText(Path.Combine(folder, "引导.json"), """{"positions":[{"type":"teleport"}]}""");
        File.WriteAllText(Path.Combine(folder, "续跑.json"), """{"positions":[{"type":"target"}]}""");
        Assert.Null(routes.ShortCollectionRoute("枫丹高塔"));
        File.WriteAllText(Path.Combine(folder, "长线.json"), """{"positions":[{"type":"teleport"},{"type":"path"},{"type":"target"}]}""");
        File.WriteAllText(Path.Combine(folder, "短线.json"), """{"positions":[{"type":"teleport"},{"type":"target"}]}""");
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned()), timeline);
        var game = new Game(routes, timeline, observedSeat: 1);
        var result = await Runner(Context() with { ShortRouteMode = true }, routes, channel, game,
            new("枫丹高塔", true, true)).RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Completed, result.Phase);
        Assert.Equal(new[] { "route:枫丹高塔/前执行/短线.json:True:False", "route:度假村/前执行/9999度假村T人点.json:False:True",
            "release:x", "route:智障厅/前执行/9999智障厅T人点.json:False:True", "release:y",
            "route:踏鞴砂/前执行/9999踏鞴砂T人点.json:False:True", "release:z" },
            timeline.Where(s => s.StartsWith("route:") || s.StartsWith("release:")));
        Assert.Equal(5, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public async Task HostReleasesEachRealSeatAfterHandoff_AndRunsPostRoutesWithoutWaitingForOldSlots()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned()), timeline);
        var game = new Game(routes, timeline, observedSeat: 1)
        {
            HostPlayerCounts = new([4, 4, null, 3, 3, 3, 2, 2, 2, 1])
        };
        var runner = Runner(Context(), routes, channel, game, new("枫丹高塔", true, true));
        var result = await runner.RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Completed, result.Phase);
        Assert.Equal(0, game.AcceptCalls);
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("team:", StringComparison.Ordinal));
        Assert.Single(timeline, entry => entry == "avatar:枫原万叶");
        AssertBefore(timeline, "avatar:枫原万叶", "route:枫丹高塔/前执行/001.json:True:False");
        foreach (var (uid, area, playersAfterRelease) in new[] { ("x", "度假村", 3), ("y", "智障厅", 2), ("z", "踏鞴砂", 1) })
        {
            AssertBefore(timeline, $"route:{area}/前执行/001.json:True:False", $"route:{area}/前执行/9999{area}T人点.json:False:True");
            AssertBefore(timeline, $"route:{area}/前执行/9999{area}T人点.json:False:True", $"release:{uid}");
            AssertBefore(timeline, $"release:{uid}", $"players:{playersAfterRelease}");
            AssertBefore(timeline, $"players:{playersAfterRelease}", $"route:{area}/后执行/001.json:True:False");
        }
        AssertBefore(timeline, "release:z", "IndependentCleanup");
        AssertBefore(timeline, "IndependentCleanup", "route:踏鞴砂/后执行/001.json:True:False");
        AssertBefore(timeline, "leave", "route:额外/前执行/001.json:True:False");
        AssertBefore(timeline, "route:额外/前执行/001.json:True:False", "route:额外/至冬/001.json:True:False");
        AssertBefore(timeline, "rewards:1", "route:枫丹高塔/前执行/001.json:True:False");
        AssertBefore(timeline, "route:额外/至冬/001.json:True:False", "rewards:2");
        Assert.Empty(game.HostPlayerCounts);
        Assert.All(channel.Snapshot.Members, member => Assert.False(member.Released)); // 助手另核执行槽，不是主号后执行屏障
        Assert.DoesNotContain(timeline, entry => entry.Contains("route:茶叶/", StringComparison.Ordinal)
            || entry.Contains("route:清籁丸/", StringComparison.Ordinal) || entry.Contains("route:风息花/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("钟离")]
    [InlineData("")]
    public async Task HostPreparesConfiguredPartyAndOptionalAvatarBeforeInvitingHolders(string avatarName)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(false, Positioned()), timeline);
        var game = new Game(routes, timeline, observedSeat: 0);
        channel.OnReport = report =>
        {
            if (report.Phase == Phase.HostReady) game.SetSeat(1);
        };
        var settings = new ArtifactsGroupPurchasingSettings("枫丹高塔", false, false, "狗粮队", avatarName);

        var result = await Runner(Context(), routes, channel, game, settings).RunAsync(CancellationToken.None);

        Assert.Equal(Phase.Completed, result.Phase);
        AssertBefore(timeline, "team:狗粮队", "HostReady");
        if (avatarName.Length == 0)
            Assert.DoesNotContain(timeline, entry => entry.StartsWith("avatar:", StringComparison.Ordinal));
        else
        {
            Assert.Single(timeline, entry => entry == $"avatar:{avatarName}");
            AssertBefore(timeline, "team:狗粮队", $"avatar:{avatarName}");
            AssertBefore(timeline, $"avatar:{avatarName}", "HostReady");
        }
    }

    [Fact]
    public async Task HostSkipsActuallyLostRegion_ButDoesNotSkipOtherRoutesOrIndependentExtras()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var members = Positioned();
        members[0] = members[0] with { Phase = Phase.LeftWorld, RegionInvalid = true, Released = true };
        var result = await Runner(Context(), routes, new Channel(new(true, members), timeline), new Game(routes, timeline, 1),
            new("茶叶", false, true)).RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Partial, result.Phase);
        Assert.Contains("度假村", result.Reason);
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:度假村/", StringComparison.Ordinal));
        Assert.Contains("route:茶叶/前执行/001.json:True:False", timeline);
        Assert.Contains("route:智障厅/后执行/001.json:True:False", timeline);
        Assert.Contains("route:踏鞴砂/后执行/001.json:True:False", timeline);
        Assert.Contains("route:额外/至冬/001.json:True:False", timeline);
        Assert.DoesNotContain("route:额外/前执行/001.json:True:False", timeline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostReturnsFromF2WhenLastMemberJoins_ButWaitsForPositioningBeforeCollecting(bool cancelWhilePositioning)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var members = Positioned();
        var last = members[2];
        members[2] = new("z", 0, Phase.Joining);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var channel = new Channel(new(true, members), timeline);
        var game = new Game(routes, timeline, 1)
        {
            OnAccept = waiting =>
            {
                Assert.Equal("z", Assert.Single(waiting));
                timeline.Add("F2");
                members[2] = new("z", 4, Phase.Positioning);
            },
            OnObserveSeat = () =>
            {
                if (members[2].Phase != Phase.Positioning) return;
                timeline.Add("回到主界面");
                if (cancelWhilePositioning) timeout.Cancel();
                else members[2] = last;
            }
        };
        var runner = Runner(Context(), routes, channel, game);
        if (cancelWhilePositioning)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(timeout.Token));
            Assert.DoesNotContain("Collecting", timeline);
            Assert.DoesNotContain("leave", timeline);
        }
        else
        {
            var result = await runner.RunAsync(timeout.Token);
            Assert.Equal(Phase.Completed, result.Phase);
            AssertBefore(timeline, "回到主界面", "Collecting");
        }
        Assert.Equal(1, game.AcceptCalls);
        AssertBefore(timeline, "F2", "回到主界面");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostWaitsForWithdrawnHolderThenReleasesAfterRealHandoff(bool withdrawnOnEntry)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var positioned = Positioned();
        var members = Positioned();
        var withdrawn = new ArtifactsGroupPurchasingMember("z", 0, Phase.Recovering, ReleaseRequested: true);
        members[1] = new("y", 0, Phase.Joining);
        members[2] = withdrawnOnEntry ? withdrawn : new("z", 0, Phase.Joining);
        var channel = new Channel(new(true, members), timeline);
        var game = new Game(routes, timeline, 1)
        {
            OnAccept = waiting =>
            {
                if (members[2].Phase == Phase.Joining)
                {
                    Assert.Contains("z", waiting);
                    members[2] = withdrawn;
                }
                else if (members[2].ReleaseRequested)
                {
                    Assert.Equal("y", Assert.Single(waiting));
                    members[1] = positioned[1];
                    timeline.Add("reregister:z");
                    members[2] = withdrawn with { ReleaseRequested = false };
                }
                else
                {
                    Assert.Equal("z", Assert.Single(waiting));
                    timeline.Add("accept:z");
                    members[2] = positioned[2];
                }
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var result = await Runner(Context(), routes, channel, game).RunAsync(timeout.Token);

        Assert.Equal(Phase.Completed, result.Phase);
        AssertBefore(timeline, "reregister:z", "accept:z");
        AssertBefore(timeline, "accept:z", "Collecting");
        AssertBefore(timeline, "route:踏鞴砂/前执行/9999踏鞴砂T人点.json:False:True", "release:z");
        Assert.Single(timeline, entry => entry == "release:z");
        AssertBefore(timeline, "release:z", "route:踏鞴砂/后执行/001.json:True:False");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostWithAllHoldersWithdrawnWaitsForCancellationOrServerTimeout(bool cancel)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var withdrawn = Positioned().Select(m => new ArtifactsGroupPurchasingMember(m.Uid, 0, Phase.Recovering,
            ReleaseRequested: true)).ToArray();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var channel = new Channel(new(true, withdrawn), timeline)
        {
            OnRead = read =>
            {
                if (read != 3) return null; // 首次接续、集合等待后才收到停止或本轮结束。
                timeline.Add("end");
                if (cancel)
                {
                    stop.Cancel();
                    return null;
                }
                return new(false, withdrawn.Select(m => m with { Phase = Phase.Releasing }).ToArray(), CollectionTimedOut: true);
            }
        };
        var game = new Game(routes, timeline, 0);
        var runner = Runner(Context(), routes, channel, game);

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(stop.Token));
            Assert.DoesNotContain("leave", timeline);
            Assert.DoesNotContain(timeline, entry => entry.StartsWith("release:", StringComparison.Ordinal));
        }
        else
        {
            var result = await runner.RunAsync(stop.Token);
            Assert.Equal(Phase.Partial, result.Phase);
            AssertBefore(timeline, "end", "leave");
        }
        AssertBefore(timeline, "HostReady", "end");
        Assert.Equal(0, game.AcceptCalls);
        Assert.DoesNotContain("Collecting", timeline);
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GatheringTimeout_IsPartialAndLeavesWithoutPretendingToCollect()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var members = Positioned();
        members[1] = new("y", 0, Phase.Recovering);
        var channel = new Channel(new(true, members, CollectionTimedOut: true), timeline);
        var result = await Runner(Context(), routes, channel, new(routes, timeline, 1)).RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Partial, result.Phase);
        Assert.Contains("release:x", timeline);
        Assert.Contains("release:y", timeline);
        Assert.Contains("release:z", timeline);
        Assert.Contains("leave", timeline);
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HostArrivingAfterRoundEndedDoesNotStartSoloRoutes()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var released = Positioned().Select(member => member with { ReleaseRequested = true }).ToArray();
        var channel = new Channel(new(false, released, CollectionTimedOut: true), timeline);
        var result = await Runner(Context(), routes, channel, new(routes, timeline, 0)).RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Partial, result.Phase);
        Assert.DoesNotContain("Collecting", timeline);
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LastRegionCollectionUnknown_DoesNotReplayOrSuppressIndependentRoutes()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned()), timeline);
        const string affected = "踏鞴砂/后执行/001.json";
        var reports = new List<ArtifactsGroupPurchasingReport>();
        channel.OnReport = reports.Add;
        var game = new Game(routes, timeline, observedSeat: 1)
        {
            Execute = (path, collect, _) => collect && routes.RouteId(path) == affected
                ? new(false, true, "采集点执行结果未知") : new(true)
        };
        var report = await Runner(Context(), routes, channel, game, new("枫丹高塔", true, true)).RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Partial, report.Phase);
        Assert.Contains(affected, report.Reason);
        Assert.Single(timeline, entry => entry == $"route:{affected}:True:False");
        Assert.DoesNotContain(reports, item => item.Route == affected && item.Phase == Phase.RouteCompleted);
        AssertBefore(timeline, $"route:{affected}:True:False", "route:额外/前执行/001.json:True:False");
        AssertBefore(timeline, "route:额外/至冬/001.json:True:False", "rewards:2");
    }

    [Fact]
    public async Task FailedHandoff_DoesNotStartThatRegionPostRoutes_ButReleasesAndContinues()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned()), timeline);
        var game = new Game(routes, timeline, 1)
        {
            Execute = (path, _, _) => path.Contains("度假村", StringComparison.Ordinal) && ArtifactsGroupPurchasingRoutes.IsHandoffRoute(path)
                ? new(false, Reason: "交接点资源无法完成") : new(true)
        };
        var result = await Runner(Context(), routes, channel, game).RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Partial, result.Phase);
        Assert.DoesNotContain("route:度假村/后执行/001.json:True:False", timeline);
        Assert.Contains("release:x", timeline);
        Assert.Contains("route:智障厅/后执行/001.json:True:False", timeline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostResumeStartsPostRoutesOnlyAfterConfirmedHandoff(bool handoffComplete)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var members = Positioned();
        members[0] = members[0] with { Phase = Phase.Releasing, ReleaseRequested = true, HandoffComplete = handoffComplete };
        var snapshot = new ArtifactsGroupPurchasingSnapshot(true, members,
            CompletedRoutes: ["度假村/前执行/001.json", "度假村/前执行/9999度假村T人点.json"]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var result = await Runner(Context(), routes, new(snapshot, timeline), new(routes, timeline, 1)).RunAsync(timeout.Token);

        Assert.Equal(handoffComplete ? Phase.Completed : Phase.Partial, result.Phase);
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:度假村/前执行/", StringComparison.Ordinal));
        Assert.Equal(handoffComplete, timeline.Contains("route:度假村/后执行/001.json:True:False"));
        Assert.Contains("route:智障厅/后执行/001.json:True:False", timeline);
    }

    [Fact]
    public async Task HostResumeWithReleasedUnassignedHolderFinishesOtherRegions()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var members = Positioned().Select(member => member with
        {
            Phase = Phase.Released, ReleaseRequested = true, Released = true, HandoffComplete = true
        }).ToArray();
        members[0] = new("x", 0, Phase.Released, ReleaseRequested: true, Released: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var result = await Runner(Context(), routes, new(new(true, members), timeline), new(routes, timeline, 0)).RunAsync(timeout.Token);

        Assert.Equal(Phase.Partial, result.Phase);
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:度假村/", StringComparison.Ordinal));
        Assert.Contains("route:智障厅/后执行/001.json:True:False", timeline);
        Assert.Contains("route:踏鞴砂/后执行/001.json:True:False", timeline);
    }

    [Fact]
    public async Task Resume_DoesNotRepeatCompletedOrUnconfirmedCollectionRoutes()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned(), CompletedRoutes: ["枫丹高塔/前执行/001.json"],
            UnconfirmedRoutes: ["度假村/前执行/001.json"]), timeline);
        var result = await Runner(Context(), routes, channel, new(routes, timeline, 1)).RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Partial, result.Phase);
        Assert.DoesNotContain("route:枫丹高塔/前执行/001.json:True:False", timeline);
        Assert.DoesNotContain("route:度假村/前执行/001.json:True:False", timeline);
        Assert.Contains("route:智障厅/后执行/001.json:True:False", timeline);
    }

    [Fact]
    public async Task PlaceholderWaitsOnUnknownPositionAndKeepsConfirmedDriftUntilRepositioned()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned()), timeline);
        var game = new Game(routes, timeline, 2)
        {
            Positions = new([null, false, null, null, true]),
            OnHandbookOpened = () => channel.RequestRelease("x")
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await Runner(Context("x"), routes, channel, game).RunAsync(timeout.Token);
        Assert.Equal(Phase.Completed, result.Phase);
        Assert.Single(timeline, entry => entry == "Recovering");
        Assert.Equal(3, timeline.Count(entry => entry == "Positioning"));
        AssertBefore(timeline, "Recovering", "Positioning");
        AssertBefore(timeline, "Positioning", "route:度假村/占位/001.json:False:False");
        AssertBefore(timeline, "route:度假村/占位/001.json:False:False", "Positioned");
        AssertBefore(timeline, "Positioned", "handbook");
        AssertBefore(timeline, "handbook", "leave");
        AssertBefore(timeline, "leave", "Released");
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("avatar:", StringComparison.Ordinal));
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:", StringComparison.Ordinal) && entry.EndsWith(":True:False"));
        Assert.Equal(0, game.JoinCalls);
    }

    private static ArtifactsGroupPurchasingSnapshot Joining() => new(true,
        [new("x", 0, Phase.Joining), new("y", 0, Phase.Joining), new("z", 0, Phase.Joining)]);

    [Fact]
    public async Task EarlyHolderTravelsBeforeOtherSeatsButOnlyConfirmsOnCompleteDistinctMapping()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var traveled = false;
        var readsAfterTravel = 0;
        var channel = new Channel(Joining(), timeline)
        {
            OnRead = _ =>
            {
                if (!traveled) return null;
                switch (++readsAfterTravel)
                {
                    case 2: // 其他人已出现，但两人重席。
                        return new(true, [new("x", 2, Phase.Positioning), new("y", 3, Phase.Positioning), new("z", 3, Phase.Positioning)]);
                    case 4: // 三席齐了，但服务端还未收到本机的席位变化。
                        return new(true, [new("x", 3, Phase.Positioning), new("y", 2, Phase.Positioning), new("z", 4, Phase.Positioning)]);
                    case 6:
                        timeline.Add("seats-confirmed");
                        return new(true, [new("x", 2, Phase.Positioning), new("y", 3, Phase.Positioning), new("z", 4, Phase.Positioning)]);
                    default: return null;
                }
            }
        };
        var hostChecks = 0;
        var game = new Game(routes, timeline, 0)
        {
            VerifyHost = () => { if (++hostChecks == 1) return null; timeline.Add("host-confirmed"); return true; },
            Execute = (_, _, _) => { traveled = true; return new(true); },
            OnHandbookOpened = () => channel.RequestRelease("x")
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await Runner(Context("x"), routes, channel, game).RunAsync(budget.Token);
        Assert.Equal(Phase.Completed, result.Phase);
        var path = Assert.Single(timeline, entry => entry.StartsWith("route:"));
        AssertBefore(timeline, "host-confirmed", path);
        AssertBefore(timeline, path, "seats-confirmed");
        AssertBefore(timeline, "seats-confirmed", "Positioned");
        AssertBefore(timeline, "Positioned", "handbook");
        AssertBefore(timeline, "leave", "Released");
    }

    [Fact]
    public async Task SeatChangesBeforeConfirmationDiscardOldRouteAndRecheckHost()
    {
        var routes = CreateRoutes();
        CreateFile("度假村", "占位", "002.json");
        var timeline = new List<string>();
        var moved = false;
        var checks = 0;
        var channel = new Channel(Joining(), timeline)
        {
            OnRead = _ =>
            {
                if (!moved || timeline.Contains("seats-confirmed")) return null;
                timeline.Add("seats-confirmed");
                return new(true, [new("x", 3, Phase.Positioning), new("y", 2, Phase.Positioning), new("z", 4, Phase.Positioning)]);
            }
        };
        Game? game = null;
        game = new Game(routes, timeline, 2)
        {
            VerifyHost = () => { checks++; return true; },
            Execute = (_, _, _) =>
            {
                game!.SetSeat(3);
                moved = true;
                return new(true);
            },
            OnHandbookOpened = () => channel.RequestRelease("x")
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await Runner(Context("x"), routes, channel, game).RunAsync(budget.Token);
        Assert.Equal(Phase.Completed, result.Phase);
        Assert.Equal(3, result.Seat);
        Assert.Equal(2, checks);
        Assert.DoesNotContain("route:度假村/占位/002.json:False:False", timeline);
        AssertBefore(timeline, "route:度假村/占位/001.json:False:False", "route:智障厅/占位/001.json:False:False");
        AssertBefore(timeline, "route:智障厅/占位/001.json:False:False", "Positioned");
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    [InlineData("waiting")]
    [InlineData("timeout")]
    [InlineData("manual")]
    public async Task EarlyHolderStopsWithoutConfirmingOrReplayingWhenInterrupted(string stage)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var finished = false;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var channel = new Channel(Joining(), timeline)
        {
            OnRead = _ => finished && stage == "timeout" ? Joining() with { CollectionTimedOut = true } : null
        };
        channel.OnReport = report =>
        {
            if (stage == "before" && report.Phase == Phase.Positioning) channel.RequestRelease("x");
        };
        var game = new Game(routes, timeline, 2)
        {
            RouteOperation = async token =>
            {
                if (stage is "manual" or "during")
                {
                    if (stage == "manual") stop.Cancel();
                    else channel.RequestRelease("x");
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { timeline.Add("route-stopped"); }
                }
                finished = true;
                return new(true);
            },
            OnObserveSeat = () => { if (finished && stage == "waiting") channel.RequestRelease("x"); },
            LeaveResults = new([false, true])
        };
        var run = Runner(Context("x"), routes, channel, game).RunAsync(stop.Token);
        if (stage == "manual")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Contains("route-stopped", timeline);
            Assert.DoesNotContain("leave", timeline);
            Assert.DoesNotContain("Released", timeline);
        }
        else
        {
            Assert.Equal(stage == "timeout" ? Phase.Partial : Phase.Completed, (await run).Phase);
            if (stage == "during") AssertBefore(timeline, "route-stopped", "leave");
            Assert.Equal(2, timeline.Count(entry => entry == "leave"));
            Assert.True(timeline.LastIndexOf("leave") < timeline.IndexOf("Released"));
        }
        Assert.Equal(stage == "before" ? 0 : 1, timeline.Count(entry => entry.StartsWith("route:")));
        Assert.DoesNotContain("Positioned", timeline);
        Assert.DoesNotContain("handbook", timeline);
    }

    [Fact]
    public async Task PlaceholderRetriesJoinBeforePositioning_ThenUsesObservedSeatRatherThanRoomOrder()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var members = Positioned();
        members[0] = new("x", 0, Phase.Joining);
        var channel = new Channel(new(true, members), timeline);
        channel.OnReport = report =>
        {
            if (report.Phase == Phase.Positioned) channel.RequestRelease("x");
        };
        var game = new Game(routes, timeline, 0) { JoinResults = new([false, true]) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await Runner(Context("x"), routes, channel, game).RunAsync(timeout.Token);
        Assert.Equal(Phase.Completed, result.Phase);
        Assert.Equal(2, game.JoinCalls);
        Assert.Equal(new[] { "Joining", "Recovering", "Joining" }, timeline.Where(entry => entry is "Joining" or "Recovering"));
        AssertBefore(timeline, "Recovering", "Positioning");
        Assert.Contains("route:度假村/占位/001.json:False:False", timeline);
        Assert.Equal(2, channel.Snapshot.Members.Single(member => member.Uid == "x").Seat);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaceholderJoinInterruptedByReleaseOrManualCancellationDoesNotReportRecovery(bool manualCancellation)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var members = Positioned();
        members[0] = new("x", 0, Phase.Joining);
        var channel = new Channel(new(true, members), timeline);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var game = new Game(routes, timeline, 0)
        {
            JoinOperation = async token =>
            {
                var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() => result.TrySetResult(false));
                if (manualCancellation) stop.Cancel();
                else channel.RequestRelease("x");
                return await result.Task;
            }
        };

        var run = Runner(Context("x"), routes, channel, game).RunAsync(stop.Token);

        if (manualCancellation)
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Equal(stop.Token, cancelled.CancellationToken);
            Assert.DoesNotContain("leave", timeline);
            Assert.DoesNotContain("Released", timeline);
        }
        else
        {
            Assert.Equal(Phase.Completed, (await run).Phase);
            AssertBefore(timeline, "leave", "Released");
        }
        Assert.Equal(1, game.JoinCalls);
        Assert.DoesNotContain("Recovering", timeline);
    }

    [Fact]
    public async Task PlaceholderContinuesLocalObservationDuringTemporaryCommunicationLoss()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned()), timeline) { UnknownReadNumber = 2 };
        channel.OnReport = report => { if (report.Phase == Phase.Positioned) channel.RequestRelease("x"); };
        var game = new Game(routes, timeline, 2);
        var result = await Runner(Context("x"), routes, channel, game).RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Completed, result.Phase);
        AssertBefore(timeline, "unknown", "Positioned");
        AssertBefore(timeline, "Positioned", "Released");
        Assert.DoesNotContain("LeftWorld", timeline);
        Assert.Equal(0, game.JoinCalls);
    }

    [Fact]
    public async Task PreviouslyPositionedPlaceholderThatReallyLeaves_NeverRejoinsThatInvalidRegion()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var game = new Game(routes, timeline, 0);
        var result = await Runner(Context("x"), routes, new Channel(new(true, Positioned()), timeline), game)
            .RunAsync(CancellationToken.None);
        Assert.Equal(Phase.Partial, result.Phase);
        AssertBefore(timeline, "LeftWorld", "Released");
        Assert.Equal(0, game.JoinCalls);
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlaceholderRouteFailureKeepsRetryingReleaseUntilActualExit()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned().Select(member => member.Uid == "x"
            ? member with { WasPositioned = false, Phase = Phase.Positioning } : member).ToArray()), timeline);
        var game = new Game(routes, timeline, 2)
        {
            Execute = (_, _, _) => throw new InvalidOperationException("站位失败"),
            LeaveResults = new([false, true]),
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await Runner(Context("x"), routes, channel, game).RunAsync(budget.Token);
        Assert.Equal(Phase.Failed, result.Phase);
        Assert.Equal(2, timeline.Count(entry => entry == "leave"));
        Assert.True(timeline.LastIndexOf("leave") < timeline.IndexOf("Released"));
        Assert.Contains("Released", timeline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaceholderReleaseRetriesTransientLeaveFailureUntilConfirmedOrCancelled(bool cancelDuringRecovery)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned()), timeline);
        channel.RequestRelease("x");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        channel.OnReport = report => { if (cancelDuringRecovery && report.Phase == Phase.Recovering) stop.Cancel(); };
        var leaveAttempts = 0;
        var game = new Game(routes, timeline, 2)
        {
            OnLeave = () => { if (++leaveAttempts == 1) throw new RetryException("退队截图暂不可用"); }
        };

        var run = Runner(Context("x"), routes, channel, game).RunAsync(stop.Token);

        if (cancelDuringRecovery)
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Equal(stop.Token, cancelled.CancellationToken);
            Assert.Equal(new[] { "Releasing", "leave", "Recovering" }, timeline);
            return;
        }

        Assert.Equal(Phase.Completed, (await run).Phase);
        Assert.Equal(new[] { "Releasing", "leave", "Recovering", "leave", "Released" }, timeline);
    }

    [Fact]
    public async Task PlaceholderReleaseFailsWhenLeaveThrowsNonRetryableError()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        var channel = new Channel(new(true, Positioned()), timeline);
        channel.RequestRelease("x");
        const string reason = "退队操作无效";
        var game = new Game(routes, timeline, 2) { OnLeave = () => throw new InvalidOperationException(reason) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var result = await Runner(Context("x"), routes, channel, game).RunAsync(timeout.Token);

        Assert.Equal(Phase.Failed, result.Phase);
        Assert.Equal(reason, result.Reason);
        Assert.DoesNotContain("Recovering", timeline);
        Assert.DoesNotContain("Released", timeline);
    }

    [Fact]
    public async Task ManualCancellation_DoesNotAutomaticallyLeaveOrRejoinFromOldIntent()
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        using var stop = new CancellationTokenSource();
        var channel = new Channel(new(true, Positioned()), timeline);
        channel.OnReport = report => { if (report.Phase == Phase.Positioned) stop.Cancel(); };
        var game = new Game(routes, timeline, 2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner(Context("x"), routes, channel, game).RunAsync(stop.Token));
        Assert.DoesNotContain("handbook", timeline);
        Assert.DoesNotContain("leave", timeline);
        Assert.Equal(0, game.JoinCalls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ManualCancellationDuringIndependentCleanupStopsOldGameActions(int cancelAtReport)
    {
        var routes = CreateRoutes();
        var timeline = new List<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var channel = new Channel(new(true, Positioned()), timeline);
        var reports = 0;
        channel.OnReport = report =>
        {
            if (report.Phase == Phase.IndependentCleanup && ++reports == cancelAtReport) stop.Cancel();
        };
        var runner = Runner(Context(), routes, channel, new(routes, timeline, 1), new("枫丹高塔", true, true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(stop.Token));

        Assert.Equal(cancelAtReport, reports);
        AssertBefore(timeline, "release:z", "IndependentCleanup");
        Assert.Equal(cancelAtReport == 2, timeline.Contains("route:踏鞴砂/后执行/001.json:True:False"));
        Assert.DoesNotContain(timeline, entry => entry.StartsWith("route:额外/", StringComparison.Ordinal));
        Assert.DoesNotContain("rewards:2", timeline);
        Assert.DoesNotContain("leave", timeline);
    }

    [Fact]
    public void UnknownOrReleasedWithoutHandoffProof_IsNotReady()
    {
        Assert.Equal(ArtifactsGroupPurchasingAvailability.Waiting,
            ArtifactsGroupPurchasingDecisions.Availability(new("x", 2, Phase.Recovering, WasPositioned: true)));
        Assert.Equal(ArtifactsGroupPurchasingAvailability.Invalidated,
            ArtifactsGroupPurchasingDecisions.Availability(new("x", 2, Phase.LeftWorld, WasPositioned: true)));
        Assert.Equal(ArtifactsGroupPurchasingAvailability.Failed,
            ArtifactsGroupPurchasingDecisions.Availability(new("x", 0, Phase.Releasing, ReleaseRequested: true)));
        Assert.Equal(ArtifactsGroupPurchasingAvailability.Invalidated,
            ArtifactsGroupPurchasingDecisions.Availability(new("x", 2, Phase.Recovering, RegionInvalid: true, ReleaseRequested: true)));
        Assert.Equal(ArtifactsGroupPurchasingAvailability.Failed,
            ArtifactsGroupPurchasingDecisions.Availability(new("x", 2, Phase.Released, Released: true)));
        Assert.Equal(ArtifactsGroupPurchasingAvailability.Invalidated,
            ArtifactsGroupPurchasingDecisions.Availability(new("x", 2, Phase.Released, WasPositioned: true, ReleaseRequested: true, Released: true)));
        Assert.Equal(ArtifactsGroupPurchasingAvailability.HandedOff,
            ArtifactsGroupPurchasingDecisions.Availability(new("x", 2, Phase.Released, WasPositioned: true,
                ReleaseRequested: true, Released: true, HandoffComplete: true)));
    }

    private ArtifactsGroupPurchasingRunner Runner(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingRoutes routes,
        Channel channel, Game game, ArtifactsGroupPurchasingSettings? settings = null)
        => new(context, channel, routes, settings ?? ArtifactsGroupPurchasingSettings.Read(null), game, NullLogger.Instance, TimeSpan.FromMilliseconds(1));

    private ArtifactsGroupPurchasingRoutes CreateRoutes()
    {
        Directory.CreateDirectory(_assets);
        File.WriteAllText(Path.Combine(_assets, "info.json"), """
            [{"name":"度假村","position":{"x":14031,"y":440}},{"name":"智障厅","position":{"x":5319,"y":-2330}},{"name":"踏鞴砂","position":{"x":-3354,"y":-3578}}]
            """);
        foreach (var area in ArtifactsGroupPurchasingSettings.P1Routes) CreateFile(area, "前执行", "001.json");
        foreach (var area in new[] { "度假村", "智障厅", "踏鞴砂" })
        {
            CreateFile(area, "前执行", "001.json");
            CreateFile(area, "前执行", $"9999{area}T人点.json");
            CreateFile(area, "后执行", "001.json");
            CreateFile(area, "占位", "001.json");
        }
        CreateFile("额外", "前执行", "001.json");
        CreateFile("额外", "至冬", "001.json");
        return new(_assets);
    }

    private void CreateFile(string area, string phase, string name)
    {
        var dir = Path.Combine(_assets, "ArtifactsPath", area, phase);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name), "{}"); // runner 测试使用游戏操作替身，不把此测试文件假作原生地图路线
    }

    private static void AssertBefore(List<string> events, string first, string second)
    {
        Assert.True(events.Contains(first) && events.Contains(second) && events.IndexOf(first) < events.IndexOf(second),
            $"Expected {first} before {second}; actual: {string.Join(", ", events)}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_assets)) Directory.Delete(_assets, true);
    }

    private sealed class Channel(ArtifactsGroupPurchasingSnapshot initial, List<string> timeline) : IArtifactsGroupPurchasingChannel
    {
        public ArtifactsGroupPurchasingSnapshot Snapshot { get; private set; } = initial;
        public Action<ArtifactsGroupPurchasingReport>? OnReport { get; set; }
        public Func<int, ArtifactsGroupPurchasingSnapshot?>? OnRead { get; init; }
        public int? UnknownReadNumber { get; init; }
        private int _reads;
        public Task<ArtifactsGroupPurchasingSnapshot?> ReadAsync(ArtifactsGroupPurchasingContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (++_reads == UnknownReadNumber)
            {
                timeline.Add("unknown");
                return Task.FromResult<ArtifactsGroupPurchasingSnapshot?>(null);
            }
            Snapshot = OnRead?.Invoke(_reads) ?? Snapshot;
            return Task.FromResult<ArtifactsGroupPurchasingSnapshot?>(Snapshot);
        }
        public Task ReportAsync(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingReport report, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (report.Phase == Phase.ReleaseRequested && report.MemberUid is { } uid)
            {
                timeline.Add($"release:{uid}");
                RequestRelease(uid);
            }
            else timeline.Add(report.Phase.ToString());
            if (!context.IsHost && report.Phase is (Phase.Positioning or Phase.Positioned) && report.Seat is >= 2 and <= 4)
            {
                Snapshot = Snapshot with
                {
                    Members = Snapshot.Members.Select(member => member.Uid != context.LocalUid ? member : member with
                    {
                        Seat = report.Seat, Phase = report.Phase, WasPositioned = member.WasPositioned || report.Phase == Phase.Positioned
                    }).ToArray()
                };
            }
            OnReport?.Invoke(report);
            return Task.CompletedTask;
        }
        public void RequestRelease(string uid) => Snapshot = Snapshot with
        {
            Members = Snapshot.Members.Select(member => member.Uid == uid ? member with { ReleaseRequested = true } : member).ToArray()
        };
    }

    private sealed class Game(ArtifactsGroupPurchasingRoutes routes, List<string> timeline, int observedSeat) : IArtifactsGroupPurchasingGame
    {
        private int _seat = observedSeat;
        private int _rewardReads;
        public Action? OnHandbookOpened { get; init; }
        public Action? OnLeave { get; init; }
        public int JoinCalls { get; private set; }
        public int AcceptCalls { get; private set; }
        public Queue<bool?> Positions { get; init; } = new();
        public Queue<bool> JoinResults { get; init; } = new();
        public Func<CancellationToken, Task<bool>>? JoinOperation { get; init; }
        public Func<CancellationToken, Task<ArtifactsGroupPurchasingRouteResult>>? RouteOperation { get; init; }
        public Func<bool?>? VerifyHost { get; init; }
        public Queue<bool> LeaveResults { get; init; } = new();
        public Queue<int?> HostPlayerCounts { get; init; } = new();
        public Func<string, bool, bool, ArtifactsGroupPurchasingRouteResult>? Execute { get; init; }
        public Action<IReadOnlyList<string>>? OnAccept { get; init; }
        public Action? OnObserveSeat { get; init; }
        public Task<int?> ObserveSeatAsync(CancellationToken ct)
        {
            OnObserveSeat?.Invoke();
            return Task.FromResult<int?>(_seat);
        }
        public Task<int?> ObserveHostPlayerCountAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int? count = HostPlayerCounts.TryDequeue(out var next) ? next : 1;
            timeline.Add($"players:{count}");
            return Task.FromResult(count);
        }
        public void SetSeat(int seat) => _seat = seat;
        public Task<bool> PrepareTeamAsync(string? partyName, CancellationToken ct)
        {
            timeline.Add($"team:{partyName}");
            return Task.FromResult(true);
        }
        public void SwitchToAvatarIfPresent(string avatarName, CancellationToken ct) => timeline.Add($"avatar:{avatarName}");
        public Task AcceptMembersAsync(IReadOnlyList<string> waitingUids, CancellationToken ct)
        {
            AcceptCalls++;
            OnAccept?.Invoke(waitingUids);
            return Task.CompletedTask;
        }
        public async Task<bool> JoinAsync(CancellationToken ct)
        {
            JoinCalls++;
            var joined = JoinOperation is { } join
                ? await join(ct)
                : !JoinResults.TryDequeue(out var result) || result;
            if (joined) _seat = 2;
            return joined;
        }
        public Task<bool?> VerifyHostAsync(CancellationToken ct) => Task.FromResult<bool?>(VerifyHost == null ? true : VerifyHost());
        public Task<bool?> IsAtAsync(ArtifactsGroupPurchasingPoint point, CancellationToken ct)
            => Task.FromResult(Positions.TryDequeue(out var result) ? result : true);
        public Task<bool> OpenHandbookForRestAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            timeline.Add("handbook");
            OnHandbookOpened?.Invoke();
            return Task.FromResult(true);
        }
        public Task<ArtifactsGroupPurchasingRewards> ReadRewardsAsync(CancellationToken ct)
        {
            timeline.Add($"rewards:{++_rewardReads}");
            return Task.FromResult(new ArtifactsGroupPurchasingRewards(100L * _rewardReads, null));
        }
        public Task<ArtifactsGroupPurchasingRouteResult> RunRouteAsync(string path, bool collect, bool verifyHandoff, CancellationToken ct)
        {
            timeline.Add($"route:{routes.RouteId(path)}:{collect}:{verifyHandoff}");
            return RouteOperation?.Invoke(ct) ?? Task.FromResult(Execute?.Invoke(path, collect, verifyHandoff) ?? new(true));
        }
        public Task<bool> LeaveAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            timeline.Add("leave");
            OnLeave?.Invoke();
            var left = !LeaveResults.TryDequeue(out var result) || result;
            if (left) _seat = 0;
            return Task.FromResult(left);
        }
    }
}
