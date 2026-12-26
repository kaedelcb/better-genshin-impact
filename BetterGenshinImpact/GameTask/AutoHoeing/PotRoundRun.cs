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
    internal ChuanSanPlan? Plan => Round.ChuanSan;
    internal bool IsStandby => Plan?.Standby(Uid) ?? (IsHost && Round.HostStandby);
    internal bool IsMain => Plan?.MainUids?.Contains(Uid) == true;
    internal string? Binding { get; set; }
    internal bool IsExecutor(string uid) => Plan == null ? !Round.HostStandby || uid != Round.HostUid : !Plan.Standby(uid);
    internal string Route => Plan == null ? RouteDirectory : ChuanSanPlan.RouteDirectory;
    internal bool Successful => Report.Result is "completed" or "empty" || Plan != null && Report.Result == "expCap";
    internal bool IsSolo => Round.MemberNames.Count == 1;
    internal string Key => $"pot/{Round.RoundId}/{Uid}";
    private PotWorldProbe? _party;
    internal PotWorldProbe? Party
    {
        get { lock (_gate) return _party; }
        set
        {
            lock (_gate)
            {
                if (value != null) Publish(_report with { GameEpoch = value.ProcessEpoch }, beforeEffect: true, partyTouched: !IsSolo);
                _party = value;
            }
        }
    }
    internal PotWorldProbe? RecoveryWorld { get; private set; }

    private readonly object _gate = new();
    private readonly TaskCompletionSource _permit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PotReport _report = new(round.RoundId, "starting", HarvestStarted: false, ManualStop: false);
    private bool _cancelled;
    private int _planned;
    private int _completed;
    private PotRoundReceiptStore? _store;
    private PotRoundReceipt? _receipt;
    private bool _dirty;
    internal PotReport Report { get { lock (_gate) return _report; } }
    internal PotRoundReceipt? Receipt { get { lock (_gate) return _receipt; } }

    internal void EnableRecovery(PotRoundReceiptStore store, string fingerprint, PotProcessEpoch epoch, long stopVersion)
    {
        lock (_gate)
        {
            var receipt = new PotRoundReceipt(Key, fingerprint, epoch, stopVersion, Round, Uid, _report);
            store.Save(receipt); // 本机记录必须先于入队。
            _store = store;
            _receipt = receipt;
            _dirty = false;
        }
    }

    internal void AttachRecoveryWorld(PotWorldProbe party)
    {
        lock (_gate)
        {
            // 这里只记录游戏身份；实际组队前由 Party 赋值写入可能改变队伍的边界。
            Publish(_report with { GameEpoch = party.ProcessEpoch }, beforeEffect: true);
            RecoveryWorld = party;
        }
    }

    private void Publish(PotReport next, bool beforeEffect = false, bool? partyTouched = null)
    {
        if (_receipt is { } current && _store != null)
        {
            var receipt = current with { Report = next, PartyTouched = partyTouched ?? current.PartyTouched };
            if (beforeEffect) _store.Save(receipt);
            _receipt = receipt;
            _dirty = !beforeEffect;
        }
        _report = next;
        // 完成、部分进度和退队已是事实。临时保存错误不能把真实结果改为失败；交换时继续补存。
        if (_dirty)
        {
            try { EnsureSaved(); }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine("[罐子] 原轮结果等待补存：" + error.Message); }
        }
    }

    internal void EnsureSaved()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            _store!.Save(_receipt!);
            _dirty = false;
        }
    }

    internal static bool ValidUid(string? value) => value is { Length: > 0 and <= 20 } && value.All(char.IsAsciiDigit);
    internal static bool ValidRoundId(string? id) => id is { Length: > 0 and <= 128 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal bool ValidRoster()
    {
        var names = Round.MemberNames;
        if (!ValidRoundId(Round.RoundId) || !ValidUid(Round.HostUid) || !ValidUid(Uid)
            || names is not { Count: >= 1 and <= 4 } || !names.ContainsKey(Uid) || !names.ContainsKey(Round.HostUid)
            || names.Keys.Any(id => !ValidUid(id)) || IsSolo && Round.HostStandby) return false;
        if (Plan != null && !Plan.Valid(Round)) return false;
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
        if (Plan is { } plan)
        {
            settings["selectedBuiltinRoute"] = Route;
            settings["multiWorldEnabled"] = true;
            settings["multiWorldCount"] = plan.Worlds.Length;
            settings["roomWhitelist"] = string.Join(',', plan.Worlds.Select(id => Round.MemberNames[id])
                .Concat(Round.MemberNames.Where(p => !plan.Worlds.Contains(p.Key)).Select(p => p.Value)));
            if (!IsMain) settings["accountName"] = "chuansan-" + Uid;
            settings["enableExpCapStop"] = settings["expCapDetectAllExp"] = plan.StopOnAllExp;
            settings["enablePickupStop"] = false;
        }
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
        if (Plan is { } plan)
        {
            var standby = Round.MemberNames.Keys.Where(plan.Standby).ToHashSet(StringComparer.Ordinal);
            if (!plan.Worlds.Contains(state.HostUid) || (standby.Count == 0 ? state.Phase != "regular"
                : !standby.SetEquals(state.StandbyUids ?? []) || !state.ExecutorUids.ToHashSet().SetEquals(Round.MemberNames.Keys.Except(standby))))
                throw new HoeingStartupException("传三组队", "实际房主或跟跑名单与派工不符");
            return;
        }
        if (state.HostUid != Round.HostUid || (Round.HostStandby
            ? state.StandbyUids is not [var holder] || holder != Round.HostUid
              || !state.ExecutorUids.ToHashSet(StringComparer.Ordinal).SetEquals(Round.MemberNames.Keys.Where(id => id != holder))
            : state.Phase != "regular"))
            throw new HoeingStartupException("罐子组队", "实际房主、待机或跟跑名单与本轮不一致");
    }

    internal void RequireHostSettings(RoomConfig config)
    {
        if (config.MultiWorldEnabled != (Plan != null) || Plan != null && config.MultiWorldCount != Plan.Worlds.Length || config.DebugMode || config.HoeingGuardMode || !config.UseFixedDebugRoutes
            || !string.IsNullOrEmpty(config.FixedDebugRoutePath) || config.SelectedBuiltinRoute != Route
            || config.StartRouteIndex != 0 || !string.IsNullOrEmpty(config.RouteFilterKeywords)
            || config.EnableExpCapStop != (Plan?.StopOnAllExp == true) || config.EnablePickupStop != (Plan == null)
            || Plan != null && config.ExpCapDetectAllExp != Plan.StopOnAllExp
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
            Publish(_report with { Stage = "prepared", Manifest = manifest, PlannedRoutes = routeCount, CompletedRoutes = 0 }, beforeEffect: true);
        }
        await _permit.Task.WaitAsync(ct);
        await verify(ct);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_cancelled || _report.Stage != "prepared") throw new OperationCanceledException(ct);
            if (Round.GameDay is { } day && day != DateOnly.FromDateTime(DateTime.UtcNow.AddHours(4)))
                throw new InvalidOperationException("原游戏日已刷新，本轮尚未开始采集，不使用旧许可");
            // 收到服务端许可不等于采集开始。实际进入原生线路之前必须保存这次副作用边界。
            Publish(_report with { Stage = "running", HarvestStarted = !IsStandby }, beforeEffect: true);
        }
    }

    internal void RecordWorld(string uid)
    {
        lock (_gate)
        {
            if (Plan == null || _report.Stage != "running" || !Plan.Worlds.Contains(uid))
                throw new InvalidOperationException("本组尚未放行或世界不在计划内");
            var done = _report.CompletedWorlds ?? [];
            if (!done.Contains(uid)) Publish(_report with { CompletedWorlds = [.. done, uid] });
        }
    }

    internal void CompleteChuanSan(bool expCap)
    {
        lock (_gate)
        {
            if (Plan == null || _report.Stage != "running" || expCap && !Plan.StopOnAllExp)
                throw new InvalidOperationException("未确认传三执行或停止条件");
            Finish(expCap ? "expCap" : "completed", expCap ? "所有经验停止条件已满足" : "已完成本组可执行世界");
        }
    }

    internal void RecordCompletedRoutes(int count)
    {
        lock (_gate)
        {
            if (count <= _completed || count > _planned || _report.Stage != "running") return;
            _completed = count;
            Publish(_report with { CompletedRoutes = count });
        }
    }

    internal void Complete(bool empty = false)
    {
        lock (_gate)
        {
            if (_report.Stage != "running") throw new InvalidOperationException("未获罐子开采许可，不能记录完成");
            var result = empty ? "empty" : IsStandby || _completed == _planned ? "completed" : "partial";
            Finish(result, empty ? "全员连续空采，提前结束" : IsStandby ? "已确认跟跑成员收尾" : Progress());
        }
    }

    internal void Fail(string reason, bool cancelled = false, bool manualStop = false)
    {
        lock (_gate)
        {
            if (_report.Stage is "finished" or "released") return;
            var partial = _report.Stage == "running" && !IsStandby;
            Finish(cancelled || _cancelled || manualStop ? "cancelled" : partial ? "partial" : "failed",
                partial ? $"{reason}；{Progress()}" : reason, manualStop);
        }
    }

    private string Progress() => $"已完整执行 {_completed}/{_planned} 条线路，跳过或未确认 {_planned - _completed} 条";

    internal void Finish(string result, string? reason, bool manualStop = false)
    {
        lock (_gate)
        {
            if (_report.Stage is "finished" or "released") return;
            Publish(_report with { Stage = "finished", Result = result, Reason = reason, ManualStop = manualStop });
        }
    }

    internal void ConfirmRelease(bool executionExited, bool leftWorld)
    {
        lock (_gate)
        {
            if (executionExited && leftWorld && _report.Stage == "finished")
            {
                Party = null;
                RecoveryWorld = null;
                Publish(_report with { Stage = "released" });
            }
        }
    }
}
