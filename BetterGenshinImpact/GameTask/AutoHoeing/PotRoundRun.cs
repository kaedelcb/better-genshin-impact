using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Models;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using Mistletoe.Shared;

namespace BetterGenshinImpact.GameTask.AutoHoeing;

/// <summary>一次派工的原生事实。既不从用户配置推断身份，也不以独立任务返回代替采集完成。</summary>
internal sealed class PotRoundRun(PotRound round, string uid)
{
    internal const string RouteDirectory = "【额外狗粮】至冬-盗罐者";
    internal const string TaskName = "锄地一条龙（联机）";
    internal PotRound Round { get; } = round;
    internal string Uid { get; } = uid;
    internal bool IsHost => Uid == Round.HostUid;
    internal bool IsStandby => IsHost && Round.HostStandby;
    internal bool IsSolo => Round.MemberNames.Count == 1;
    internal string Key => $"pot/{Round.RoundId}/{Uid}";
    internal PotWorldProbe? Party { get; set; }

    private readonly object _gate = new();
    private readonly TaskCompletionSource _permit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PotReport _report = new(round.RoundId, "starting");
    private bool _cancelled;
    private int _planned;
    private int _completed;
    internal PotReport Report { get { lock (_gate) return _report; } }

    internal static bool ValidUid(string? value) => value is { Length: > 0 and <= 20 } && value.All(char.IsAsciiDigit);
    internal static bool ValidRoundId(string? id) => id is { Length: > 0 and <= 128 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal bool ValidRoster()
    {
        var names = Round.MemberNames;
        if (!ValidRoundId(Round.RoundId) || !ValidUid(Round.HostUid) || !ValidUid(Uid)
            || names is not { Count: >= 1 and <= 4 } || !names.ContainsKey(Uid) || !names.ContainsKey(Round.HostUid)
            || names.Keys.Any(id => !ValidUid(id)) || IsSolo && Round.HostStandby) return false;
        if (IsSolo) return true;
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, name) in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name == id || name != name.Trim() || name.Contains(',') || name.Contains('，'))
                return false;
            var aliases = WhitelistMatchDecisions.ExtractNameCandidates(name);
            if (aliases.Count == 0 || aliases.Any(alias => !candidates.Add(alias))) return false;
        }
        return true;
    }

    internal Dictionary<string, object?> Settings()
    {
        var settings = new Dictionary<string, object?>
        {
            ["operationMode"] = "运行锄地路线", ["groupIndex"] = "路径组一",
            ["useFixedDebugRoutes"] = true, ["fixedDebugRoutePath"] = "", ["selectedBuiltinRoute"] = RouteDirectory,
            ["debugMode"] = false, ["soloDebugMode"] = false, ["autoUpdateRoutes"] = true,
            ["startRouteIndex"] = 0, ["routeFilterKeywords"] = "", ["skipValidation"] = false,
            ["multiplayerEnabled"] = !IsSolo, ["multiplayerRole"] = IsHost ? "host" : "member",
            ["standbyOnly"] = IsStandby, ["multiWorldEnabled"] = false, ["hoeingGuardMode"] = false,
            ["autoLaunchAssistant"] = false, ["enableExpCapStop"] = false, ["enablePickupStop"] = !IsSolo,
            ["memberJoinMode"] = "byHostName", ["targetHostName"] = Round.MemberNames[Round.HostUid],
            ["playerUid"] = Uid, ["playerName"] = Round.MemberNames[Uid], ["expectedPlayerCount"] = Round.MemberNames.Count,
            ["roomWhitelist"] = string.Join(',', Round.MemberNames.Where(p => p.Key != Round.HostUid).Select(p => p.Value)),
            ["partyTimeoutAction"] = 0
        };
        if (IsStandby)
        {
            settings["multiplayerPartyName"] = "";
            settings["multiplayerStartAvatarName"] = "";
        }
        return settings;
    }

    internal bool MatchesTarget(RoomSummary room) => room.HostUid == Round.HostUid
        && room.ExpectedPlayerCount == Round.MemberNames.Count && room.PlayerCount < room.ExpectedPlayerCount;

    internal void RequireRoles(HostWorldState state)
    {
        if (state.HostUid != Round.HostUid || (Round.HostStandby
            ? state.StandbyUids is not [var holder] || holder != Round.HostUid
              || !state.ExecutorUids.ToHashSet(StringComparer.Ordinal).SetEquals(Round.MemberNames.Keys.Where(id => id != holder))
            : state.Phase != "regular"))
            throw new HoeingStartupException("罐子组队", "实际房主、待机或跟跑名单与本轮不一致");
    }

    internal void RequireHostSettings(RoomConfig config)
    {
        if (config.MultiWorldEnabled || config.DebugMode || config.HoeingGuardMode || !config.UseFixedDebugRoutes
            || !string.IsNullOrEmpty(config.FixedDebugRoutePath) || config.SelectedBuiltinRoute != RouteDirectory
            || config.StartRouteIndex != 0 || !string.IsNullOrEmpty(config.RouteFilterKeywords)
            || config.EnableExpCapStop || !config.EnablePickupStop
            || !NexusBGI.RoutePackages.RoutePackageArchive.IsValidId(config.RoutePackageId))
            throw new HoeingStartupException("罐子组队", "房主未锁定本轮官方罐子线路及运行设置");
    }

    // 只接受已准备之后收到的许可；取消一经观察，即使许可的 continuation 已入队也不能开跑。
    internal void Signal(bool permit, bool cancel)
    {
        lock (_gate)
        {
            if (_report.Stage is "finished" or "released") return;
            if (cancel)
            {
                _cancelled = true;
                _permit.TrySetCanceled();
            }
            else if (permit && !_cancelled && _report.Stage == "prepared") _permit.TrySetResult();
        }
    }

    internal async Task WaitForPermitAsync(string manifest, int routeCount, Func<CancellationToken, Task> verify, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_cancelled) throw new OperationCanceledException(ct);
            if (_report.Stage != "starting" || routeCount <= 0 || string.IsNullOrEmpty(manifest))
                throw new InvalidOperationException("罐子本轮未取得有效清单或已申请过许可");
            _planned = routeCount;
            _report = _report with { Stage = "prepared", Manifest = manifest };
        }
        await _permit.Task.WaitAsync(ct);
        await verify(ct);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_cancelled || _report.Stage != "prepared") throw new OperationCanceledException(ct);
            _report = _report with { Stage = "running" };
        }
    }

    internal void RecordCompletedRoutes(int count) => _completed = count;

    internal void Complete(bool empty = false)
    {
        lock (_gate)
        {
            if (_report.Stage != "running") throw new InvalidOperationException("未获罐子开采许可，不能记录完成");
            var result = empty ? "empty" : IsStandby || _completed == _planned ? "completed" : "partial";
            Finish(result, empty ? "全员连续空采，提前结束" : IsStandby ? "已确认跟跑成员收尾" : Progress());
        }
    }

    internal void Fail(string reason, bool cancelled = false)
    {
        lock (_gate)
        {
            if (_report.Stage is "finished" or "released") return;
            var partial = _report.Stage == "running" && !IsStandby;
            Finish(cancelled || _cancelled ? "cancelled" : partial ? "partial" : "failed",
                partial ? $"{reason}；{Progress()}" : reason);
        }
    }

    private string Progress() => $"已完整执行 {_completed}/{_planned} 条线路，跳过或未确认 {_planned - _completed} 条";

    internal void Finish(string result, string? reason)
    {
        lock (_gate)
        {
            if (_report.Stage is "finished" or "released") return;
            _report = _report with { Stage = "finished", Result = result, Reason = reason };
        }
    }

    internal void ConfirmRelease(bool executionExited, bool leftWorld)
    {
        lock (_gate)
        {
            if (executionExited && leftWorld && _report.Stage == "finished")
            {
                Party = null;
                _report = _report with { Stage = "released" };
            }
        }
    }
}
