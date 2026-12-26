using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoHoeing.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.Service.Execution;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoHoeing;

public partial class AutoHoeingTask
{
    private PotRoundRun? _pot;
    private PotWorldProbe? _potWindow;
    private bool _potEmpty;

    // 只有已受理的独立作业可绑定本轮通道，普通配置组的 settings 无法打开此分支。
    internal Task StartPotAsync(PotRoundRun run, PotWorldProbe window, CancellationToken ct)
    {
        var scope = CoordinatedHoeingScope.Current;
        if (scope?.BatchId != run.Round.RoundId || ExecutionScope.Current?.ExpectedUid != run.Uid
            || !scope.ExpectedParticipantUids.ToHashSet(StringComparer.Ordinal).SetEquals(run.Round.MemberNames.Keys))
            throw new HoeingStartupException("罐子派工", "原生任务与本轮作业身份不一致");
        _pot = run;
        _potWindow = window;
        return Start(ct);
    }

    private void RequirePotIdentity()
    {
        var run = _pot!;
        if (_config.PlayerUid != run.Uid || _config.MultiplayerEnabled == run.IsSolo
            || _config.MultiplayerRole != (run.IsHost ? "host" : "member") || _standbyOnly != run.IsStandby
            || _config.MultiWorldEnabled != (run.Plan != null) || run.Plan != null && _config.MultiWorldCount != run.Plan.Worlds.Length
            || _config.DebugMode || _config.SoloDebugMode || !_config.UseFixedDebugRoutes
            || _config.EnablePickupStop != (run.Plan == null && !run.IsSolo) || _config.EnableExpCapStop != (run.Plan?.StopOnAllExp == true)
            || run.Plan != null && _config.ExpCapDetectAllExp != run.Plan.StopOnAllExp || (!run.IsSolo && _config.HoeingGuardMode)
            || _config.SelectedBuiltinRoute != run.Route || !string.IsNullOrEmpty(_config.FixedDebugRoutePath)
            || _config.StartRouteIndex != 0 || !string.IsNullOrEmpty(_config.RouteFilterKeywords)
            || _config.OperationMode != "运行锄地路线" || _config.ExpectedPlayerCount != run.Round.MemberNames.Count)
            throw new HoeingStartupException("罐子派工", "本轮实际组队或选线设置与派工不一致");
    }

    internal static string? PotManifest(string pin, string verified, IReadOnlyList<RouteInfo> routes,
        Func<RouteInfo, bool> isCollection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!NexusBGI.RoutePackages.RoutePackageArchive.IsValidId(pin) || verified != pin)
            throw new HoeingStartupException("罐子线路", "受管整包未通过校验或与房主锁定的包不一致");
        if (routes.Select(r => r.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != routes.Count)
            throw new HoeingStartupException("罐子线路", "官方目录内存在重名线路，不能唯一确定清单");
        var hasCollection = false;
        foreach (var route in routes)
        {
            ct.ThrowIfCancellationRequested();
            hasCollection |= isCollection(route); // 每条都要能加载，不能因第一条有效放过损坏的尾线。
        }
        if (!hasCollection) return null;
        // 与原生借世界一致：文件使用变体替换前的共同代表，实际变体另由原生 schema 协商。
        var digest = ComputeHostWorldManifestDigest(routes.Select(r => r.FullPath), ct);
        var plan = pin + "\n" + string.Join('\n', routes.Select(r => r.FileName)) + "\n" + digest;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan)));
    }

    private string CheckPotPackage(List<RouteInfo> routes)
    {
        RequirePotIdentity();
        var directory = ResolveSelectedRouteDirectory() + Path.DirectorySeparatorChar;
        bool HasCollection(RouteInfo route)
        {
            var (actual, _) = ResolveAndLoadActualVariant(route.FileName, route.FullPath, Path.GetDirectoryName(route.FullPath)!);
            if (actual?.Positions is not { Count: > 0 } || !Path.GetFullPath(actual.FullPath).StartsWith(directory, StringComparison.OrdinalIgnoreCase))
                throw new HoeingStartupException("罐子线路", "本轮官方目录中无法核实线路：" + route.FileName);
            return _pot!.Plan != null || actual.Positions.Any(PickupStopWindow.IsCollection);
        }
        return PotManifest(_routePackageId, _confirmedRoutePackageId, routes, HasCollection, _ct) ?? throw NoPotRoutes();
    }

    private HoeingStartupException NoPotRoutes()
    {
        const string reason = "本轮没有可采集的罐子线路（已在冷却或仅剩辅助线路），未开采";
        _pot!.Finish("noRoutes", reason);
        return new HoeingStartupException("罐子线路", reason);
    }

    private async Task RequirePotWorldAsync(bool solo, CancellationToken ct)
    {
        var run = _pot!;
        var expected = solo ? 1 : run.Round.MemberNames.Count;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            ExecutionScope.Current!.ThrowIfStopped();
            if (!_potWindow!.Current) throw new HoeingStartupException("罐子组队", "原游戏窗口已经失效");
            var host = run.Plan != null && !solo ? _coordinatorClientRef!.IsHost : run.IsHost;
            if (await _potWindow.ConfirmAsync(host, expected, ct)) return;
            if (attempt < 2) await Task.Delay(500, ct);
        }
        throw new HoeingStartupException("罐子组队", solo ? "未确认已在自己单人世界" : "游戏内人数或房主身份与本轮不符");
    }

    private async Task VerifyPotAdmissionAsync(CancellationToken ct)
    {
        EnsureCooperativeExecutionAllowed();
        var run = _pot!;
        RequirePotIdentity();
        await RequirePotWorldAsync(run.IsSolo, ct);
        if (run.IsSolo) return;
        var client = _coordinatorClientRef!;
        if (run.Plan != null && !client.CurrentPlayerList.Select(p => p.PlayerUid).ToHashSet().SetEquals(run.Round.MemberNames.Keys))
            throw new HoeingStartupException("传三组队", "本组实际成员与派工不一致");
        if (!client.NegotiatesPlayerStandby || client.MyPlayerUid != run.Uid
            || !(run.Plan?.Worlds ?? [run.Round.HostUid]).Contains(client.HostPlayerUid)
            || client.IsHostWorldOnlyRoom != run.Round.MemberNames.Keys.Any(id => !run.IsExecutor(id))
            || run.Round.MemberNames.Keys.Any(id => client.IsRouteExecutor(id) != run.IsExecutor(id)))
            throw new HoeingStartupException("罐子组队", "实际房主、执行者或待机身份不匹配");
        await RequireStartupAdmissionAsync(client, ct);
    }

    private async Task WaitForPotPermitAsync(string manifest, int count)
    {
        var run = _pot!;
        await VerifyPotAdmissionAsync(_ct);
        if (run.Plan != null && run.Report.Stage == "running")
        {
            // 同一组换世界沿用本组许可，不重新申请开工；重新核对当前房主和实际队伍。
            await _potWindow!.RequireUidAsync(run.Uid, _ct);
            await VerifyPotAdmissionAsync(_ct);
            return;
        }
        _logger.LogInformation("[罐子] 轮次 {Round} 已确认 {Count} 条线路，等待控制房放行", run.Round.RoundId, count);
        await run.WaitForPermitAsync(manifest, count, async token =>
        {
            // 等待期间可能换号、退队或失去原房间；不可只凭旧的 prepared 开始操作。
            await _potWindow!.RequireUidAsync(run.Uid, token);
            await Task.Delay(500, token);
            await VerifyPotAdmissionAsync(token);
        }, _ct);
        _logger.LogInformation("[罐子] 轮次 {Round} 已获许可，{Action}", run.Round.RoundId, run.IsStandby ? "房主原地待机" : "开始采集");
    }

    private async Task VerifyPotHostAsync(AutoPartyTask autoParty)
    {
        var run = _pot!;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var verified = await autoParty.VerifyGroupPurchasingHostAsync(_coordinatorClientRef!.HostPlayerUid, run.Round.MemberNames, _ct);
            if (verified == true) return;
            if (verified == false) break;
            await Task.Delay(500, _ct);
        }
        throw new HoeingStartupException("罐子组队", "未能在实际游戏队伍中确认本轮房主");
    }
}
