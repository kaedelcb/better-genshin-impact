using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.Service.Execution;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

/// <summary>只编排本轮游戏操作。下一主号、房间等待及后动作均不属于本任务。</summary>
internal sealed class ArtifactsGroupPurchasingRunner(
    ArtifactsGroupPurchasingContext context,
    IArtifactsGroupPurchasingChannel channel,
    ArtifactsGroupPurchasingRoutes routes,
    ArtifactsGroupPurchasingSettings settings,
    IArtifactsGroupPurchasingGame game,
    ILogger logger,
    TimeSpan? observationInterval = null)
{
    private readonly TimeSpan _interval = observationInterval ?? TimeSpan.FromSeconds(2);
    private readonly string[] _placeholderUids = context.MemberNames.Keys.Where(uid => uid != context.HostUid).ToArray();
    private readonly HashSet<string> _completedRoutes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unconfirmedRoutes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _releaseRequests = new(StringComparer.Ordinal);
    private readonly List<string> _incomplete = [];
    private bool _readFailed;
    private bool _hostReady;
    private bool _placeholderWorldInUse;
    private bool _teamPrepared;
    private int _seat;
    private long _visit;
    internal long Visit => _visit;

    public async Task<ArtifactsGroupPurchasingReport> RunAsync(CancellationToken ct)
    {
        try
        {
            if (context.IsHost) await RunHostAsync(ct);
            else await RunPlaceholderAsync(ct);
            ct.ThrowIfCancellationRequested();
            return new(_incomplete.Count == 0 ? ArtifactsGroupPurchasingPhase.Completed : ArtifactsGroupPurchasingPhase.Partial,
                _seat, Reason: _incomplete.Count == 0 ? null : string.Join("；", _incomplete), Visit: _visit);
        }
        catch (OperationCanceledException) { throw; }
        catch (PurchaseEnvironmentLostException) { throw; }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            ExecutionScope.Current?.Purchase?.CheckWindow();
            logger.LogWarning(ex, "[狗粮团购] 本轮发生无法继续的异常");
            try
            {
                if (context.IsHost && _hostReady)
                {
                    await ReleaseRemainingAsync("主号未完成，结束本轮占位", ct);
                    await WaitForSoloAsync(ct);
                }
                else if (!context.IsHost && _placeholderWorldInUse)
                    // 识别或点击暂时失败时，不能先结束占位作业，令原房永远只等无法继续执行的退队动作。
                    await ReleasePlaceholderAsync(ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception cleanupError) { logger.LogWarning(cleanupError, "[狗粮团购] 无法确认异常收尾已完成"); }
            Incomplete(ex.Message);
            return new(ArtifactsGroupPurchasingPhase.Failed, _seat, Reason: string.Join("；", _incomplete), Visit: _visit);
        }
    }

    private async Task RunHostAsync(CancellationToken ct)
    {
        var snapshot = await WaitSnapshotAsync(ct);
        _completedRoutes.UnionWith(snapshot.CompletedRoutes ?? []);
        _unconfirmedRoutes.UnionWith(snapshot.UnconfirmedRoutes ?? []);
        _unconfirmedRoutes.ExceptWith(_completedRoutes);
        foreach (var member in snapshot.Members)
            if (member.ReleaseRequested && !ArtifactsGroupPurchasingDecisions.IsTemporaryWithdrawal(member))
                _releaseRequests.Add(member.Uid);
        var startAvatarPrepared = false;
        ArtifactsGroupPurchasingRewards? rewardsBefore = null;
        // 独立收尾重接时不要求已释放的小号再集合。
        if (_placeholderUids.Any(uid => !_releaseRequests.Contains(uid) && Member(snapshot, uid)?.Released != true))
        {
            if (await WaitForOwnWorldAsync(ct) == 0 && !snapshot.HostReady)
            {
                await PrepareTeamOnceAsync(ct, settings.PartyName);
                await PrepareStartAvatarAsync(ct);
                startAvatarPrepared = true;
                rewardsBefore = await ReadRewardsSafelyAsync(ct);
            }
            await ReportAsync(ArtifactsGroupPurchasingPhase.HostReady, ct);
            _hostReady = true;
            if (!await GatherAsync(ct))
            {
                Incomplete("集合超时或必需占位资源无法完成，本轮未开始采集");
                await ReleaseRemainingAsync("集合未完成", ct);
                await WaitForSoloAsync(ct);
                return;
            }
        }
        else
        {
            if (snapshot.CollectionTimedOut)
            {
                Incomplete("原轮已结束，未启动采集");
                return;
            }
            _hostReady = true;
        }

        if (!startAvatarPrepared) await PrepareStartAvatarAsync(ct);
        if (rewardsBefore is null)
        {
            await WaitForOwnWorldAsync(ct);
            rewardsBefore = await ReadRewardsSafelyAsync(ct);
        }
        await ReportAsync(ArtifactsGroupPurchasingPhase.Collecting, ct);
        if (context.ShortRouteMode)
        {
            var route = routes.ShortCollectionRoute(settings.P1EndingRoute);
            if (route == null) Incomplete($"短线调试：{settings.P1EndingRoute} 未找到可独立起跑的采集线");
            else
            {
                logger.LogInformation("[狗粮团购] 全房短线调试：本轮只采集 {Route}，保留三次占位交接，跳过后执行和额外采集", routes.RouteId(route));
                await RunHostFilesAsync([route], null, ct);
            }
        }
        else await RunHostFolderAsync(settings.P1EndingRoute, "前执行", null, ct);

        for (var seat = 2; seat <= 4; seat++)
        {
            var region = ArtifactsGroupPurchasingRoutes.RegionForSeat(seat);
            var member = await WaitForRegionAsync(seat, ct);
            if (member is null)
            {
                Incomplete($"{region}：未确认对应小号，必要占位阶段未完成");
                continue;
            }
            var availability = ArtifactsGroupPurchasingDecisions.Availability(member);
            if (availability == ArtifactsGroupPurchasingAvailability.Invalidated)
            {
                Incomplete($"{region}：占位已失效或开始释放，缺少有效交接，跳过剩余区域路线");
                if (!member.ReleaseRequested && !member.Released) await RequestReleaseAsync(member.Uid, seat, "区域失效", ct, member.Visit);
                continue;
            }
            if (availability == ArtifactsGroupPurchasingAvailability.Failed)
            {
                Incomplete($"{region}：小号无法完成必要占位");
                await RequestReleaseAsync(member.Uid, seat, "占位失败", ct, member.Visit);
                continue;
            }
            // 交接与采集分开记。重接时不能因小号已交棒而抹掉前执行未完成的段。
            if (availability == ArtifactsGroupPurchasingAvailability.HandedOff && !context.ShortRouteMode)
            {
                foreach (var file in routes.Files(region, "前执行").Where(path => !ArtifactsGroupPurchasingRoutes.IsHandoffRoute(path)))
                {
                    var id = routes.RouteId(file);
                    if (!_completedRoutes.Contains(id) && !_unconfirmedRoutes.Contains(id))
                        Incomplete($"{id}：已交接，前执行未确认完整采集");
                }
            }
            // 退队后重新识别队伍用，人数变化不作为交接证明。
            var maxPlayersAfterRelease = 5 - seat;
            if (availability != ArtifactsGroupPurchasingAvailability.HandedOff)
            {
                var preFiles = routes.Files(region, "前执行");
                var handoff = preFiles.LastOrDefault(ArtifactsGroupPurchasingRoutes.IsHandoffRoute);
                // 不把任意末尾文件或曾经的到位日志当成交接点。
                if (handoff is null)
                {
                    Incomplete($"缺少交接路线：{routes.Folder(region, "前执行")}/9999...T人点.json");
                    await RequestReleaseAsync(member.Uid, seat, "交接点资源缺失，区域未完成", ct, member.Visit);
                    continue;
                }
                var beforeHandoff = context.ShortRouteMode || await RunHostFilesAsync(preFiles.Where(path => path != handoff), member, ct);
                if (!beforeHandoff)
                {
                    Incomplete($"{region}：途中必要占位失效，剩余区域跳过");
                    await RequestReleaseAsync(member.Uid, seat, "区域无法继续", ct, member.Visit);
                    continue;
                }
                if (!await RunHandoffAsync(handoff, member, ct))
                {
                    Incomplete($"{region}：交接点未确认，后执行未完成");
                    await RequestReleaseAsync(member.Uid, seat, "交接未完成", ct, member.Visit);
                    continue;
                }
                // 以释放前实测人数为准，前序小号已提前离开时也要等这次 HUD 变化。
                if (await game.ObserveHostPlayerCountAsync(ct) is { } playersBeforeRelease)
                    maxPlayersAfterRelease = Math.Max(1, playersBeforeRelease - 1);
                await RequestReleaseAsync(member.Uid, seat, null, ct, member.Visit);
                if (!await ConfirmHandoffAsync(member, ct))
                {
                    Incomplete($"{region}：本次到点后未确认对应小号交接，跳过后执行");
                    continue;
                }
            }
            if (seat == 4)
                await ReportAsync(ArtifactsGroupPurchasingPhase.IndependentCleanup, ct);
            if (!member.Released)
                await WaitForTeamAfterReleaseAsync(maxPlayersAfterRelease, ct);
            if (!context.ShortRouteMode) await RunHostFolderAsync(region, "后执行", null, ct);
        }

        // 客观不能继续的区域也结清其占位资源，不能拖住其他主号。释放命令不是释放事实。
        await ReleaseRemainingAsync("本轮依赖占位的工作已结清", ct);
        await ReportAsync(ArtifactsGroupPurchasingPhase.IndependentCleanup, ct);
        await WaitForSoloAsync(ct);
        if (!context.ShortRouteMode && settings.RunExtra) await RunHostFolderAsync("额外", "前执行", null, ct);
        if (!context.ShortRouteMode && settings.RunExtraSnezhnaya) await RunHostFolderAsync("额外", "至冬", null, ct);
        ct.ThrowIfCancellationRequested();
        foreach (var id in snapshot.UnconfirmedRoutes ?? [])
            if (_unconfirmedRoutes.Contains(id) && !ArtifactsGroupPurchasingRoutes.IsHandoffRoute(id))
                Incomplete($"{id}：前次执行结果未确认，不重复调查");
        var rewardsAfter = await ReadRewardsSafelyAsync(ct);
        logger.LogInformation("[狗粮团购] 本次执行收益估算：狗粮经验 {Experience}，摩拉 {Mora}",
            FormatGain(rewardsBefore.Value.ArtifactExperience, rewardsAfter.ArtifactExperience),
            FormatGain(rewardsBefore.Value.Mora, rewardsAfter.Mora));
    }

    private async Task<ArtifactsGroupPurchasingRewards> ReadRewardsSafelyAsync(CancellationToken ct)
    {
        try { return await game.ReadRewardsAsync(ct); }
        catch (Exception ex) when (ex is not PurchaseEnvironmentLostException && !ct.IsCancellationRequested)
        {
            ExecutionScope.Current?.Purchase?.CheckWindow();
            logger.LogWarning(ex, "[狗粮团购] 收益读取未确认，保留实际采集结果");
            return default;
        }
    }

    private static string FormatGain(long? before, long? after)
        => before is { } start && after is { } end && end >= start ? (end - start).ToString("N0") : "未能确认";

    private async Task PrepareStartAvatarAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(settings.StartAvatarName)) return;
        await WaitForOwnWorldAsync(ct);
        game.SwitchToAvatarIfPresent(settings.StartAvatarName, ct);
    }

    private async Task<bool> GatherAsync(CancellationToken ct)
    {
        var acceptingMembers = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await WaitSnapshotAsync(ct);
            if (snapshot.CollectionTimedOut) return false;
            var members = _placeholderUids.Select(uid => Member(snapshot, uid)).ToArray();
            var statuses = members.Select(ArtifactsGroupPurchasingDecisions.Availability).ToArray();
            if (statuses.Contains(ArtifactsGroupPurchasingAvailability.Failed)) return false;
            if (statuses.All(s => s is ArtifactsGroupPurchasingAvailability.Ready or ArtifactsGroupPurchasingAvailability.Invalidated
                    or ArtifactsGroupPurchasingAvailability.HandedOff)
                && members.Select(m => m?.Seat).OrderBy(seat => seat).SequenceEqual(new int?[] { 2, 3, 4 }))
            {
                // 协调事实仍有已到位小号时，本机必须实际处于自己的多人世界。
                // 本机已回单人、状态回执还没刷新时不能误开依赖占位的路线。
                if (!statuses.Contains(ArtifactsGroupPurchasingAvailability.Ready) || await game.ObserveSeatAsync(ct) == 1)
                    return true;
                await PauseAsync(ct);
                continue;
            }
            var waiting = _placeholderUids.Where(uid => NeedsJoining(Member(snapshot, uid))).ToArray();
            if (waiting.Length > 0)
            {
                await game.AcceptMembersAsync(waiting, ct);
                acceptingMembers = true;
            }
            else if (acceptingMembers)
            {
                // 最后一位可能在两轮放人之间进队。先回主界面等占位，采集仍须上面的到位和 1P 复核。
                acceptingMembers = await game.ObserveSeatAsync(ct) is null;
            }
            await PauseAsync(ct);
        }
    }

    internal static bool NeedsJoining(ArtifactsGroupPurchasingMember? member) => member is { WasPositioned: false, ReleaseRequested: false }
        && ArtifactsGroupPurchasingDecisions.Availability(member) == ArtifactsGroupPurchasingAvailability.Waiting
        && member.Phase is ArtifactsGroupPurchasingPhase.Joining or ArtifactsGroupPurchasingPhase.LeftWorld
            or ArtifactsGroupPurchasingPhase.Recovering;

    private async Task<ArtifactsGroupPurchasingMember?> WaitForRegionAsync(int seat, CancellationToken ct,
        ArtifactsGroupPurchasingMember? expected = null)
    {
        while (true)
        {
            var snapshot = await WaitSnapshotAsync(ct);
            if (snapshot.CollectionTimedOut) return null;
            if (expected != null && Member(snapshot, expected.Uid) is { } prior && prior.Visit < expected.Visit)
            {
                await PauseAsync(ct);
                continue;
            }
            var member = snapshot.Members.FirstOrDefault(m => m.Seat == seat && _placeholderUids.Contains(m.Uid));
            if (member is not null && ArtifactsGroupPurchasingDecisions.Availability(member) != ArtifactsGroupPurchasingAvailability.Waiting)
                return member;
            if (member is null && _placeholderUids.Select(uid => Member(snapshot, uid)).All(candidate =>
                candidate is { Seat: >= 2 and <= 4 } || ArtifactsGroupPurchasingDecisions.Availability(candidate) != ArtifactsGroupPurchasingAvailability.Waiting))
                return null; // 本轮已没有可补到该席位的小号。
            if (NeedsJoining(member))
                await game.AcceptMembersAsync(member is null ? _placeholderUids.Where(uid => NeedsJoining(Member(snapshot, uid))).ToArray() : [member.Uid], ct);
            await PauseAsync(ct);
        }
    }

    private async Task RunHostFolderAsync(string region, string stage, ArtifactsGroupPurchasingMember? member, CancellationToken ct)
    {
        var files = routes.Files(region, stage);
        if (files.Count == 0)
        {
            Incomplete($"缺少路线：{routes.Folder(region, stage)}");
            return;
        }
        await RunHostFilesAsync(files, member, ct);
    }

    // false 表示该区域的真实驻留条件已不可逆丢失，而不是任意一条路线失败。
    private async Task<bool> RunHostFilesAsync(IEnumerable<string> files, ArtifactsGroupPurchasingMember? member, CancellationToken ct)
    {
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            var id = routes.RouteId(path);
            if (_completedRoutes.Contains(id)) continue;
            if (member is not null && !await IsRegionAvailableAsync(member, ct)) return false;
            if (_unconfirmedRoutes.Contains(id)) continue; // 旧版只有文件级断点，不能推断哪些段没有调查过。
            if (member is null) await WaitForOwnWorldAsync(ct);
            var progress = new ArtifactsGroupPurchasingSegments(id, _completedRoutes, _unconfirmedRoutes, context, channel,
                PauseAsync, ExecutionScope.Current?.Purchase?.Progress);
            Task<ArtifactsGroupPurchasingRouteResult> RunFile(CancellationToken token) => progress.RunFileAsync(
                current => game.RunRouteAsync(path, true, false, current, progress), token);
            var (result, interrupted) = member is null
                ? (await RunFile(ct), false)
                : await ObserveDuringAsync(RunFile, snapshot => RegionInterrupted(snapshot, member), ct);
            while (interrupted && member != null)
            {
                Incomplete($"{id}：占位条件变化，正在执行的段未确认完成");
                if (!await IsRegionAvailableAsync(member, ct)) return false;
                // 归位后仍使用原分段清单，跳过已完成段及中断时正在调查的段。
                (result, interrupted) = await ObserveDuringAsync(RunFile, snapshot => RegionInterrupted(snapshot, member), ct);
            }
            if (result.Completed)
            {
                _completedRoutes.Add(id);
                await ReportAsync(ArtifactsGroupPurchasingPhase.RouteCompleted, ct, route: id);
            }
            else
            {
                Incomplete($"{id}：{result.Reason}");
                await ReportAsync(ArtifactsGroupPurchasingPhase.Recovering, ct, route: id, reason: result.Reason);
            }
        }
        return true;
    }

    private async Task<bool> RunHandoffAsync(string path, ArtifactsGroupPurchasingMember member, CancellationToken ct)
    {
        var id = routes.RouteId(path);
        // 交接文件只有单点传送，没有重复调查副作用；即使重接到此步骤也可重试到真实点位。
        var attempt = 0;
        while (await IsRegionAvailableAsync(member, ct))
        {
            await ReportAsync(ArtifactsGroupPurchasingPhase.RouteStarted, ct, route: id);
            var (result, interrupted) = await ObserveDuringAsync(token => game.RunRouteAsync(path, false, true, token),
                snapshot => RegionInterrupted(snapshot, member), ct);
            if (interrupted && result is not { Completed: true }) continue;
            if (result.Completed)
            {
                // 传送点坐标已复验。先报到点，不等后续 HUD、退队或路线回执，避免离世先被判为提前退出。
                await channel.ReportAsync(context, new(ArtifactsGroupPurchasingPhase.Collecting, member.Seat,
                    member.Uid, Route: id, Visit: member.Visit), ct);
                if (RegionInterrupted(await WaitSnapshotAsync(ct), member, arrived: true)) return false;
                _completedRoutes.Add(id);
                await ReportAsync(ArtifactsGroupPurchasingPhase.RouteCompleted, ct, route: id);
                return true;
            }
            if (!result.Retryable || ++attempt >= 3)
            {
                Incomplete($"{id}：{result.Reason}");
                return false;
            }
            await ReportAsync(ArtifactsGroupPurchasingPhase.Recovering, ct, route: id, reason: result.Reason);
            await PauseAsync(ct);
        }
        return false;
    }

    private async Task<bool> IsRegionAvailableAsync(ArtifactsGroupPurchasingMember expected, CancellationToken ct)
    {
        var seat = expected.Seat;
        var member = await WaitForRegionAsync(seat, ct, expected);
        if (member == null || member.Uid != expected.Uid || member.Visit != expected.Visit
            || ArtifactsGroupPurchasingDecisions.Availability(member) != ArtifactsGroupPurchasingAvailability.Ready)
            return false;
        if (await WaitForOwnWorldAsync(ct) == 1) return true;
        // 原有世界真实退回单人，意味着此前占位者实际已不在该世界；不能照旧到位回报跑失效路线。
        Incomplete($"{ArtifactsGroupPurchasingRoutes.RegionForSeat(seat)}：主号已观察到回单人世界，必要占位失效");
        return false;
    }

    private async Task<bool> ConfirmHandoffAsync(ArtifactsGroupPurchasingMember expected, CancellationToken ct)
    {
        while (true)
        {
            var snapshot = await WaitSnapshotAsync(ct);
            var current = Member(snapshot, expected.Uid);
            if (snapshot.CollectionTimedOut || current != null && current.Visit > expected.Visit) return false;
            if (current != null && current.Visit == expected.Visit)
            {
                if (current.RegionInvalid || current.Seat != expected.Seat) return false;
                if (current is { WasPositioned: true, HandoffComplete: true }) return true;
                // 旧单轮没有入世编号，保留原本机已实测到点且对应席仍在驻留的交接路径。
                if (current.Visit == 0 && current is { Phase: ArtifactsGroupPurchasingPhase.Positioned,
                        WasPositioned: true, ReleaseRequested: true, Released: false }) return true;
                if (!current.ExitPending && (current.Released || current.ReleaseRequested || current.Phase is ArtifactsGroupPurchasingPhase.LeftWorld
                    or ArtifactsGroupPurchasingPhase.Released or ArtifactsGroupPurchasingPhase.Failed)) return false;
            }
            await PauseAsync(ct);
        }
    }

    private static bool RegionInterrupted(ArtifactsGroupPurchasingSnapshot snapshot, ArtifactsGroupPurchasingMember expected, bool arrived = false)
    {
        var member = Member(snapshot, expected.Uid);
        if (member != null && member.Visit < expected.Visit) return snapshot.CollectionTimedOut;
        // 离世先到时停止依赖驻留的操作；已经实测到点的原席仍须交给服务端核对，不能改报区域失败。
        if (member is { ExitPending: true, RegionInvalid: false } && member.Seat == expected.Seat && member.Visit == expected.Visit)
            return snapshot.CollectionTimedOut || !arrived;
        var availability = ArtifactsGroupPurchasingDecisions.Availability(member);
        return snapshot.CollectionTimedOut || member != null && (member.Seat != expected.Seat || member.Visit != expected.Visit)
            || availability is ArtifactsGroupPurchasingAvailability.Invalidated
            or ArtifactsGroupPurchasingAvailability.Failed or ArtifactsGroupPurchasingAvailability.HandedOff
            || member is { WasPositioned: true, Phase: ArtifactsGroupPurchasingPhase.Positioning };
    }

    private async Task RunPlaceholderAsync(CancellationToken ct)
    {
        var snapshot = await WaitSnapshotAsync(ct);
        var local = Member(snapshot, context.LocalUid);
        var wasPositioned = local?.WasPositioned == true;
        _visit = Math.Max(0, local?.Visit ?? 0);
        var repairingPosition = wasPositioned && local?.Phase == ArtifactsGroupPurchasingPhase.Positioning;
        // 只有已正式到位的区域不可改派。重接时未到位的席位可能已随进退队变化。
        _seat = wasPositioned && local?.Seat is >= 2 and <= 4 ? local.Seat : 0;
        var routeCompleted = false;
        var release = ShouldLeave(snapshot) ? snapshot : null;
        var verifiedHost = false;
        int? lastObservedSeat = local?.Seat is >= 2 and <= 4 ? local.Seat : null;
        var hostReady = snapshot.HostReady;
        var observedAfterUtc = snapshot.ServerTimeUtc;
        _placeholderWorldInUse = lastObservedSeat.HasValue;
        ArtifactsGroupPurchasingPoint? anchor = null;
        IReadOnlyList<string>? positioningFiles = null;
        long nextStandingCheckAt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // 通信未知时，占位端仍独立核对本机环境并保持/恢复站位；不把未收到释放命令当作离世。
            var observation = release ?? await ReadAsync(ct);
            if (observation is not null)
            {
                local = Member(observation, context.LocalUid);
                hostReady = observation.HostReady;
                // 只用本次识别前读到的协调服时刻。识别后收到的新快照不能倒推离世或到位时间。
                observedAfterUtc = observation.ServerTimeUtc;
                if (ShouldLeave(observation))
                {
                    if (observation.CollectionTimedOut && !wasPositioned) Incomplete("集合超时，未完成占位");
                    if (local?.RegionInvalid == true) Incomplete("已到位后实际离开目标世界，区域失效");
                    logger.LogInformation("[狗粮团购] 本轮 {Round} 席位 {Seat} 收到释放状态，停止 F1 节能和占位复验",
                        context.RoundId, _seat);
                    await ReleasePlaceholderAsync(ct);
                    return;
                }
            }
            if ((!hostReady && !verifiedHost && !wasPositioned) || Environment.TickCount64 < nextStandingCheckAt)
            {
                // 开书期间仍按原频率读取释放指令，不为游戏画面复验拖延退队。
                await PauseAsync(ct);
                continue;
            }

            // 复验恢复主界面，使真实离开、失位和识别暂未知继续走原有分支。
            var actual = await game.ObserveSeatAsync(ct);
            if (actual is null)
            {
                verifiedHost = false; // 加载或失去 HUD 后不能继续信任先前的目标世界证据。
                await ReportUnconfirmedPositionAsync("当前界面或席位尚未确认");
                await PauseAsync(ct);
                continue;
            }
            if (actual <= 1)
            {
                verifiedHost = false;
                if (wasPositioned)
                {
                    // 两次稳定的真实单人/房主视角证明已经不在此前的目标世界；不能重新加入已失效区域。
                    await ReportAsync(ArtifactsGroupPurchasingPhase.LeftWorld, ct, reason: "已到位后实际退出目标世界", observedAfterUtc: observedAfterUtc);
                    Incomplete("已到位后实际退出目标世界，区域失效");
                    await ReleasePlaceholderAsync(ct);
                    return;
                }
                // 上次进队尚未站稳就离开。离世归原尝试，重入须清除原席位和终点。
                if (lastObservedSeat.HasValue || _seat != 0)
                    await ReportAsync(ArtifactsGroupPurchasingPhase.LeftWorld, ct, reason: "未到位即退出目标世界，重新申请入世");
                lastObservedSeat = null;
                _seat = 0;
                anchor = null;
                positioningFiles = null;
                routeCompleted = false;
                if (observation is null || local is null || !hostReady) { await PauseAsync(ct); continue; }
                if (actual == 1 && !await game.LeaveAsync(ct)) { await PauseAsync(ct); continue; }
                await PrepareTeamOnceAsync(ct);
                _visit = checked(Math.Max(_visit, local.Visit) + 1);
                await channel.CheckpointAsync(context, new(ArtifactsGroupPurchasingPhase.Joining, Visit: _visit), ct);
                var beforeJoin = await WaitSnapshotAsync(ct);
                if (ObserveRelease(beforeJoin) || !beforeJoin.HostReady || Member(beforeJoin, context.LocalUid) == null) continue;
                _placeholderWorldInUse = true;
                var (joined, interrupted) = await ObserveDuringAsync(game.JoinAsync, ObserveRelease, ct);
                if (interrupted) continue;
                if (!joined)
                    await ReportAsync(ArtifactsGroupPurchasingPhase.Recovering, ct, reason: "未能加入本轮房主世界，继续恢复");
                await PauseAsync(ct);
                continue;
            }
            if (lastObservedSeat.HasValue && lastObservedSeat != actual) verifiedHost = false;
            if (_visit == 0) _visit = 1; // 接续旧快照，已在多人世界的首次真实观测。
            lastObservedSeat = actual;
            if (!verifiedHost)
            {
                var verified = await VerifyPlaceholderHostAsync();
                if (release != null) continue;
                if (verified != true)
                {
                    await ReportUnconfirmedPositionAsync("尚未核对到本轮目标房主");
                    if (verified == false)
                    {
                        if (wasPositioned)
                        {
                            await ReportAsync(ArtifactsGroupPurchasingPhase.LeftWorld, ct, reason: "已确认不在本轮房主世界", observedAfterUtc: observedAfterUtc);
                            Incomplete("已到位后目标世界发生变化");
                            await ReleasePlaceholderAsync(ct);
                            return;
                        }
                        routeCompleted = false;
                        await game.LeaveAsync(ct);
                    }
                    await PauseAsync(ct);
                    continue;
                }
                verifiedHost = true;
                _placeholderWorldInUse = true;
            }
            if (_seat == 0 || !wasPositioned && _seat != actual.Value)
            {
                // 核对房主后按本机实际席位先行。正式到位前换席，旧路线和终点都不再适用。
                _seat = actual.Value;
                anchor = null;
                positioningFiles = null;
                routeCompleted = false;
            }
            anchor ??= routes.ReadAnchor(_seat);
            var atPosition = await game.IsAtAsync(anchor, ct);
            if (atPosition == true && (wasPositioned || routeCompleted))
            {
                if (!wasPositioned)
                {
                    // 先到者只等待席位确认，不重复跑路线，也不提前开书或宣告到位。
                    var latest = await ReadAsync(ct);
                    if (latest != null && ObserveRelease(latest)) continue;
                    if (latest is not { HostReady: true } || Member(latest, context.LocalUid) is not { } current
                        || current.Seat != _seat || current.Visit != 0 && current.Visit != _visit
                        || !_placeholderUids.Select(uid => Member(latest, uid)?.Seat).OrderBy(seat => seat)
                            .SequenceEqual(new int?[] { 2, 3, 4 }))
                    {
                        await PauseAsync(ct);
                        continue;
                    }
                    wasPositioned = true;
                }
                await RestAtPositionAsync();
                continue;
            }
            if ((wasPositioned || routeCompleted) && atPosition is null)
            {
                // 定位暂未知不等于失位。先重新确认，不为了识图抖动主动离开真实站位。
                await ReportUnconfirmedPositionAsync("站位坐标暂未确认");
                await PauseAsync(ct);
                continue;
            }
            // 已确认的失位在重新到位前持续发布 Positioning，避免途中一张未知画面掩盖真实失位。
            repairingPosition = wasPositioned;
            await ReportAsync(ArtifactsGroupPurchasingPhase.Positioning, ct,
                reason: repairingPosition ? "确认偏离站点，恢复占位" : null);
            positioningFiles ??= routes.Files(ArtifactsGroupPurchasingRoutes.RegionForSeat(_seat), "占位");
            if (positioningFiles.Count == 0)
                throw new InvalidDataException($"缺少路线：{routes.Folder(ArtifactsGroupPurchasingRoutes.RegionForSeat(_seat), "占位")}");
            routeCompleted = false;
            var positioned = true;
            for (var i = 0; i < positioningFiles.Count; i++)
            {
                var path = positioningFiles[i];
                if (i > 0 && !wasPositioned && await game.ObserveSeatAsync(ct) != _seat)
                {
                    verifiedHost = false;
                    positioned = false;
                    break;
                }
                // 核对房主和定位也耗时。每段出发前再查一次，避免在取消后才启动传送。
                var latest = await ReadAsync(ct);
                if (latest != null && ObserveRelease(latest)) break;
                if (!wasPositioned && (latest is not { HostReady: true } || Member(latest, context.LocalUid) == null))
                {
                    positioned = false;
                    break;
                }
                var (result, interrupted) = await ObserveDuringAsync(token => game.RunRouteAsync(path, false, false, token), ObserveRelease, ct);
                if (interrupted) break;
                if (result.Completed) continue;
                if (!result.Retryable) throw new InvalidDataException($"{path}：{result.Reason}");
                positioned = false;
                logger.LogWarning("[狗粮团购] 占位路线待恢复 {File}：{Reason}", path, result.Reason);
                break;
            }
            if (release != null) continue;
            if (positioned && !wasPositioned)
            {
                // 回到循环复验本机席位和终点，途中掉线或换席不能沿用出发时的结果。
                routeCompleted = true;
                await PauseAsync(ct);
                continue;
            }
            if (positioned && await game.ObserveSeatAsync(ct) is >= 2 and <= 4
                && await VerifyPlaceholderHostAsync() == true && await game.IsAtAsync(anchor, ct) == true)
            {
                wasPositioned = true;
                await RestAtPositionAsync();
                continue;
            }
            if (release != null) continue;
            await ReportUnconfirmedPositionAsync("占位终点尚未确认");
            await PauseAsync(ct);
        }

        async Task<bool?> VerifyPlaceholderHostAsync()
        {
            if (await ReadAsync(ct) is { } before && ObserveRelease(before)) return null;
            var (verified, interrupted) = await ObserveDuringAsync(game.VerifyHostAsync, ObserveRelease, ct);
            if (interrupted || await ReadAsync(ct) is { } after && ObserveRelease(after)) return null;
            return verified;
        }

        Task ReportUnconfirmedPositionAsync(string reason) => ReportAsync(
            repairingPosition ? ArtifactsGroupPurchasingPhase.Positioning : ArtifactsGroupPurchasingPhase.Recovering, ct, reason: reason);

        async Task RestAtPositionAsync()
        {
            repairingPosition = false;
            verifiedHost = false; // 同一席位也可能已经换世界，下一次站位报告必须重新核对。
            var checkAt = Environment.TickCount64 + 7_000;
            var report = new ArtifactsGroupPurchasingReport(ArtifactsGroupPurchasingPhase.Positioned, _seat,
                Visit: _visit, ObservedAfterUtc: observedAfterUtc);
            var (confirmed, interrupted) = await ObserveDuringAsync(ConfirmStandingAsync, ObserveRelease, ct);
            if (interrupted) return;
            var latest = await ReadAsync(ct);
            if (latest != null && ObserveRelease(latest)) return;
            if (confirmed && CanRest(latest))
            {
                // 确认晚到时继续在主界面驻留，避免刚开 F1 就立即关书进行下一次 F2 复验。
                // 预留两帧确认、开书动画和至少一个完整的协调状态轮询。
                if (checkAt - Environment.TickCount64 < 3_500 || await game.OpenHandbookForRestAsync(CanOpenNowAsync, ct))
                    nextStandingCheckAt = checkAt;
                if (release != null) return;
            }
            await PauseAsync(ct);

            bool CanRest(ArtifactsGroupPurchasingSnapshot? current) => current is { HostReady: true }
                && Member(current, context.LocalUid) is { Phase: ArtifactsGroupPurchasingPhase.Positioned } member
                && member.Seat == _seat && (member.Visit == 0 || member.Visit == _visit);

            async Task<bool> CanOpenNowAsync()
            {
                var current = await ReadAsync(ct);
                if (current != null && ObserveRelease(current)) return false;
                return CanRest(current) && checkAt - Environment.TickCount64 >= 2_700;
            }

            async Task<bool> ConfirmStandingAsync(CancellationToken token)
            {
                // 等待期间不按 F1，超时后照常复验站位，避免断线使占位停止。
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromSeconds(7));
                try { return await channel.CheckpointAsync(context, report, budget.Token); }
                catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    return false;
                }
            }
        }

        // 中断子任务后下一次通信可能暂不可读，已收到的释放事实不能丢。
        bool ObserveRelease(ArtifactsGroupPurchasingSnapshot observed)
        {
            if (!ShouldLeave(observed)) return false;
            release = observed;
            return true;
        }

        bool ShouldLeave(ArtifactsGroupPurchasingSnapshot observed)
        {
            if (observed.CollectionTimedOut) return true;
            var member = Member(observed, context.LocalUid);
            // 旧端主号已结清时可能没有 CollectionTimedOut，但整轮已不再入世且明确要求释放。
            if (!observed.HostReady && member is { ReleaseRequested: true, Phase: ArtifactsGroupPurchasingPhase.Releasing or ArtifactsGroupPurchasingPhase.Released })
                return true;
            if (member == null || member.Visit > 0 && member.Visit < _visit) return false;
            if (member.Visit > _visit) throw new OperationCanceledException("本机已开始更新的入世尝试，停止旧占位");
            return member.ReleaseRequested || member.RegionInvalid || member.Released || member.ExitPending;
        }
    }

    private async Task ReleasePlaceholderAsync(CancellationToken ct)
    {
        await ReportAsync(ArtifactsGroupPurchasingPhase.Releasing, ct);
        await WaitForSoloAsync(ct);
        await ReportAsync(ArtifactsGroupPurchasingPhase.Released, ct);
    }

    private async Task RequestReleaseAsync(string uid, int seat, string? reason, CancellationToken ct, long visit)
    {
        if (_releaseRequests.Contains(uid)) return;
        var request = new ArtifactsGroupPurchasingReport(ArtifactsGroupPurchasingPhase.ReleaseRequested, seat, uid, Reason: reason, Visit: visit);
        if (reason == null && visit == 0) await channel.CheckpointAsync(context, request, ct);
        else await channel.ReportAsync(context, request, ct);
        _releaseRequests.Add(uid);
    }

    private async Task ReleaseRemainingAsync(string reason, CancellationToken ct)
    {
        var snapshot = await ReadAsync(ct);
        foreach (var uid in _placeholderUids)
        {
            var member = Member(snapshot, uid);
            if (member?.Released == true) continue;
            await RequestReleaseAsync(uid, member?.Seat ?? 0, reason, ct, member?.Visit ?? 0);
        }
    }

    private async Task WaitForTeamAfterReleaseAsync(int maxPlayers, CancellationToken ct)
    {
        // 不等小号的作业结算。主号看到 HUD 稳定变化后，路线入口会从新画面重新识别角色。
        for (var attempt = 0; attempt < 15; attempt++)
        {
            await PauseAsync(ct);
            if (await game.ObserveHostPlayerCountAsync(ct) is { } players && players <= maxPlayers)
                return;
        }
        logger.LogWarning("[狗粮团购] 等待退队后的队伍变化超时，按当前画面重新识别角色并继续");
    }

    private async Task<int> WaitForOwnWorldAsync(CancellationToken ct)
    {
        while (true)
        {
            var seat = await game.ObserveSeatAsync(ct);
            if (seat is 0 or 1) return seat.Value;
            await ReportAsync(ArtifactsGroupPurchasingPhase.Recovering, ct, reason: "主号世界或主界面未确认，正在恢复");
            if (seat is >= 2 and <= 4) await game.LeaveAsync(ct);
            await PauseAsync(ct);
        }
    }

    private async Task PrepareTeamOnceAsync(CancellationToken ct, string? partyName = null)
    {
        if (_teamPrepared) return;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (await game.PrepareTeamAsync(partyName, ct))
            {
                _teamPrepared = true;
                return;
            }
            if (attempt == 3) break;
            await ReportAsync(ArtifactsGroupPurchasingPhase.Recovering, ct, reason: $"第 {attempt} 次切队未确认，重新核对单人世界后重试");
            await PauseAsync(ct);
            if (await game.ObserveSeatAsync(ct) != 0) break;
        }
        _teamPrepared = true;
        Incomplete("未能确认切换到指定队伍，保留当前队伍继续可执行路线");
    }

    private async Task WaitForSoloAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var reason = "未确认返回单人世界，继续恢复";
            var left = false;
            try
            {
                left = await game.LeaveAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is RetryException or IOException or AutoTrackPath.MapPositionNotRecognizedException)
            {
                reason = $"{reason}：{ex.Message}";
            }
            ct.ThrowIfCancellationRequested();
            if (left) return;
            await ReportAsync(ArtifactsGroupPurchasingPhase.Recovering, ct, reason: reason);
            await PauseAsync(ct);
        }
    }

    // 路线/加入游戏过程中只轮询当前轮的协调事实，不在后台抢占本机游戏输入。仅明确失效或释放指令中断子操作。
    private async Task<(T Result, bool Interrupted)> ObserveDuringAsync<T>(Func<CancellationToken, Task<T>> action,
        Func<ArtifactsGroupPurchasingSnapshot, bool> interrupt, CancellationToken ct)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = action(operation.Token);
        var interrupted = false;
        try
        {
            while (!task.IsCompleted)
            {
                var tick = PauseAsync(ct);
                if (await Task.WhenAny(task, tick) == task) break;
                await tick;
                var snapshot = await ReadAsync(ct);
                if (snapshot is null || !interrupt(snapshot)) continue;
                interrupted = true;
                operation.Cancel();
                break;
            }
            return (await task, interrupted);
        }
        catch (Exception) when (interrupted && !ct.IsCancellationRequested)
        {
            return (default!, true);
        }
        finally
        {
            if (!task.IsCompleted)
            {
                operation.Cancel();
                try { await task; } catch (Exception) when (operation.IsCancellationRequested) { }
            }
            ct.ThrowIfCancellationRequested();
        }
    }

    private Task PauseAsync(CancellationToken ct) => Task.Delay(_interval, ct);

    private async Task<ArtifactsGroupPurchasingSnapshot> WaitSnapshotAsync(CancellationToken ct)
    {
        while (true)
        {
            if (await ReadAsync(ct) is { } snapshot) return snapshot;
            await PauseAsync(ct);
        }
    }

    private async Task<ArtifactsGroupPurchasingSnapshot?> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ExecutionScope.Current?.Purchase is { } purchase) await purchase.WaitForInputAsync(ct);
        try
        {
            var snapshot = await channel.ReadAsync(context, ct);
            if (snapshot is not null) _readFailed = false;
            return snapshot;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (!_readFailed) logger.LogWarning(ex, "[狗粮团购] 本轮状态暂不可核对，等待恢复");
            _readFailed = true;
            return null;
        }
    }

    private static ArtifactsGroupPurchasingMember? Member(ArtifactsGroupPurchasingSnapshot? snapshot, string uid)
        => snapshot?.Members.FirstOrDefault(member => member.Uid == uid);

    private Task ReportAsync(ArtifactsGroupPurchasingPhase phase, CancellationToken ct, string? route = null, string? reason = null,
        DateTime? observedAfterUtc = null)
        => channel.ReportAsync(context, new(phase, _seat, Route: route, Reason: reason, Visit: _visit, ObservedAfterUtc: observedAfterUtc), ct);

    private void Incomplete(string reason)
    {
        _incomplete.Add(reason);
        logger.LogWarning("[狗粮团购] {Reason}", reason);
    }
}
