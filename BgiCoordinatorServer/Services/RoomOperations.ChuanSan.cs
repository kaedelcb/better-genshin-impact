using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;
using System.Text.Json;

namespace BgiCoordinatorServer.Services;

// 账号池和整批状态只在控制房间锁下读写。房间重建时使用新登记标识，不沿用旧批次。
internal sealed class ChuanSanState
{
    public sealed record Account(string Id, ChuanSanAccount Login, string? Uid = null);
    public sealed record Seat(string Environment, string Instance, string Id, string? AccountId, bool Next,
        string? Uid = null, bool Switch = false, bool Cancel = false, string? Binding = null, DateTimeOffset? RequestedAt = null);
    public sealed record Resume(string Id, string Instance, DateTimeOffset? ConfirmedAt = null);
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
    public List<Account> Accounts { get; set; } = [];
    public string? Batch { get; set; }
    public string? Request { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateOnly Day { get; set; }
    public string? End { get; set; }
    public string? Waiting { get; set; }
    public Dictionary<string, Seat> Seats { get; set; } = [];
    public Dictionary<string, string> Failed { get; set; } = [];
    public HashSet<string> Done { get; set; } = [];
    public HashSet<string> Withdrawn { get; set; } = [];
    public PotRound? Round { get; set; }
    public Dictionary<string, PotReport> Reports { get; set; } = [];
    public int RetryCount { get; set; }
    public bool ContinuingGroup { get; set; }
    public Dictionary<string, int> Usage { get; set; } = [];
    public HashSet<string> Woken { get; set; } = [];
    public HashSet<string> WakeRetried { get; set; } = [];
    public Dictionary<string, Resume> Resets { get; set; } = [];
    public bool Permit { get; set; }
    public bool CancelRound { get; set; }
    internal byte[]? LastSaved { get; set; }
    public bool Active => Batch != null && (End == null || Seats.Count != 0 || Round != null);
}

public sealed partial class ControlRoomAuth
{
    private string? ChuanSanFile(string code) => _path == null ? null : Path.Combine(Path.GetDirectoryName(_path)!,
        "chuansan", code + "." + GetRegistrationVersion(code) + ".json");

    internal ChuanSanState ReadChuanSan(string code)
    {
        var file = ChuanSanFile(code);
        if (file == null || !File.Exists(file)) return new();
        using var stream = File.OpenRead(file);
        return JsonSerializer.Deserialize<ChuanSanState>(stream, JsonOptions) ?? throw new JsonException("传三记录无效");
    }

    internal void SaveChuanSan(string code, ChuanSanState state)
    {
        if (ChuanSanFile(code) is not { } file) return;
        // 同步轮询不反复替换同一文件；受理、放行和释放仍在返回前持久化。
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
        if (state.LastSaved?.SequenceEqual(snapshot) == true) return;
        try { SaveFile(file, state); }
        catch (UnauthorizedAccessException) when (File.Exists(file))
        {
            // Windows 上短暂的文件占用可导致覆盖失败，只重试这次写入，不重新执行状态转移。
            SaveFile(file, state);
        }
        state.LastSaved = snapshot;
    }

    internal (ChuanSanRoomSettings Settings, string Revision, string? Owner, string[] Members)? ReadChuanSanRegistration(string code)
    {
        lock (_gate)
            return Load().GetValueOrDefault(code) is { Deleted: false, RoomType: ControlRoomType.ChuanSan,
                ChuanSanSettings: { } settings, ChuanSanRevision: { } revision } reg
                ? (settings, revision, reg.CreatorUid, reg.AllowedUids) : null;
    }
}

public sealed partial class RoomOperations
{
    private readonly Dictionary<string, ChuanSanState> _chuanSan = new(StringComparer.Ordinal);
    private ChuanSanState GetChuanSan(string code)
    {
        var scope = _controlRoomAuth.GetHostLaunchScope(code) ?? throw new InvalidOperationException("房间登记已变化");
        if (!_chuanSan.TryGetValue(scope, out var state)) _chuanSan[scope] = state = _controlRoomAuth.ReadChuanSan(code);
        return state;
    }

    private bool ChuanSanBusy(string group) => IsChuanSanRoom(group) && GetChuanSan(group[5..]).Active;
    private void SaveChuanSan(string code, ChuanSanState state)
    {
        var scope = _controlRoomAuth.GetHostLaunchScope(code)!;
        _controlRoomAuth.SaveChuanSan(code, state);
        _chuanSan[scope] = state;
    }

    internal ChuanSanPoolReply ManageChuanSanPool(ChuanSanPoolRequest? request)
    {
        if (request == null) return new(false, "缺少账号池请求");
        var code = request.RoomCode;
        var member = _controlRoomAuth.ReadMemberRegistration(code, request.PlayerUid, request.Password);
        lock (_batchGate)
        {
            if (!_controlRoomAuth.IsCurrentMember(member, request.PlayerUid) || _controlRoomAuth.ReadChuanSanRegistration(code) is not { } reg
                || reg.Owner != request.PlayerUid) return new(false, "仅传三房间创建者可以管理账号池");
            var state = GetChuanSan(code);
            if (request.Import != null || request.Remove != null || request.Bind != null)
            {
                if (state.Active || request.Revision != state.Revision) return new(false, "任务尚未结束或账号池已变化，请重新读取");
                var accounts = state.Accounts.Where(a => request.Remove?.Contains(a.Id) != true).ToList();
                var environments = reg.Members.Except(reg.Settings.MainUids).ToHashSet();
                if (request.Bind != null)
                {
                    if (request.Environment != null && !environments.Contains(request.Environment)
                        || request.Bind.Except(accounts.Select(a => a.Id)).Any()) return new(false, "小号或环境已变化，请重读");
                    accounts = accounts.Select(a => request.Bind.Contains(a.Id)
                        ? a with { Login = a.Login with { Environment = request.Environment } } : a).ToList();
                }
                foreach (var item in request.Import ?? [])
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Login) || string.IsNullOrEmpty(item.Password)
                        || item.Login.Any(char.IsControl) || item.Password.Any(char.IsControl)
                        || item.Environment != null && !environments.Contains(item.Environment)
                        || item.Nickname != null && !ControlRoomAuth.IsRecordedMemberName(item.Nickname))
                        return new(false, "请核对账号、密码及绑定的小号运行环境");
                    if (accounts.Any(a => a.Login.Login == item.Login)) return new(false, "存在重复账号，未覆盖原账号");
                    accounts.Add(new(Guid.NewGuid().ToString("N"), item));
                }
                state.Accounts = accounts;
                state.Revision = Guid.NewGuid().ToString("N");
                SaveChuanSan(code, state);
            }
            return new(true, Revision: state.Revision, Accounts: state.Accounts.Select(a => new ChuanSanAccountView(
                a.Id, a.Login.Login, a.Login.Environment, a.Uid, a.Login.Nickname, state.Failed.GetValueOrDefault(a.Id)
                    ?? (a.Uid != null && state.Done.Contains(a.Uid) ? "已完成" : null))).ToArray());
        }
    }

    private static string? BindingFor(ControlRoomPlayer player)
    {
        var names = player.OnlineHoeingGroupNames.Where((name, i) => (player.OnlineHoeingGroupTypes.Count == 0
            || player.OnlineHoeingGroupTypes.ElementAtOrDefault(i) == "group") && player.ConfigGroupTasks.GetValueOrDefault(name)
                ?.Any(task => task is "锄地一条龙（联机）" or "锄地一条龙") == true).Distinct().ToArray();
        return names.Length == 1 ? names[0] : null;
    }

    private bool SupportsChuanSan(ControlRoomPlayer player) => _capabilityLookup?.Supports(player.ConnectionId, ChuanSanPlan.Capability) == true;

    private static bool MatchesChuanSanStartTargets(IReadOnlyList<ConfirmedRoomExecutor>? confirmed, string[] mains,
        Dictionary<string, ControlRoomPlayer> live) => confirmed != null && confirmed.Count == mains.Length
        && confirmed.All(target => target != null && mains.Contains(target.Uid, StringComparer.Ordinal)
            && live.TryGetValue(target.Uid, out var player) && SameConfirmedRoomExecutor(target, player))
        && confirmed.DistinctBy(target => target.Uid, StringComparer.Ordinal).Count() == mains.Length;

    internal ChuanSanReply SyncChuanSan(GatewayHandlerContext ctx, ChuanSanRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RoomCode)
            || request.Operation is not ("sync" or "start" or "stop" or ChuanSanRequest.ConfirmedStartOperation))
            return new(false, "传三请求无效");
        var confirmedStart = request.Operation == ChuanSanRequest.ConfirmedStartOperation;
        if (!confirmedStart && request.ConfirmedExecutors != null) return new(false, "传三请求无效");
        var code = request.RoomCode;
        var group = "CTRL_" + code;
        lock (_batchGate)
        {
            if (_controlRoomAuth.ReadChuanSanRegistration(code) is not { } reg) return new(false, "当前不是传三房间");
            var players = _roomManager.GetControlRoomPlayers(group).Where(p => p.Online && p.ConnectionId.Length != 0).ToArray();
            var live = players.GroupBy(p => p.PlayerUid).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
            var player = players.SingleOrDefault(p => p.ConnectionId == ctx.ConnectionId);
            var sender = player?.PlayerUid ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId);
            if (sender == null || !_controlRoomAuth.CanUpdateMemberBgi(code, sender, sender)
                || _capabilityLookup?.Supports(ctx.ConnectionId, ChuanSanPlan.Capability) != true
                || player != null && (!live.ContainsKey(sender) || string.IsNullOrEmpty(player.ClientInstanceId)))
                return new(false, "请先确认本房唯一执行端和传三能力");
            var state = GetChuanSan(code);
            var settings = reg.Settings;
            var now = new DateTimeOffset(_roomManager.ControlUtcNow);
            if (confirmedStart || request.Operation == "start")
            {
                if (string.IsNullOrWhiteSpace(request.RequestId) || request.Revision != reg.Revision
                    || !settings.MainUids.Contains(sender) && reg.Owner != sender || confirmedStart && player == null)
                    return new(false, "请核对主号、请求编号及房间设置");
                if (state.Request != request.RequestId)
                {
                    if (state.Active || state.Batch != request.ExpectedBatch) return new(false, "原任务仍在执行或批次已变化，请重新读取");
                    // 进房、离房及重连共用 _batchGate。新批次必须使用原确认的全部主号连接，不能按 UID 改派。
                    if (confirmedStart && !MatchesChuanSanStartTargets(request.ConfirmedExecutors, settings.MainUids, live))
                        return new(false, "原主号执行端或连接已变化，请刷新后重新确认，未创建批次");
                    var occupied = OtherPotOccupants(_controlRoomAuth.GetHostLaunchScope(code)!, group, Pots);
                    if (settings.MainUids.Any(uid => !live.TryGetValue(uid, out var p) || !SupportsChuanSan(p) || !PotTaskAvailable(p)
                        || BindingFor(p) == null || _controlRoomAuth.IsBlocked(uid) || occupied.Contains(uid)
                        || occupied.Contains("\0" + PotInstance(p))) || settings.MainUids.Select(uid => PotInstance(live[uid])).Distinct().Count() != settings.MainUids.Length)
                        return new(false, "请确认全部主号在线、空闲并且各自绑定唯一的锄地一条龙配置组");
                    var environments = reg.Members.Except(settings.MainUids).Where(uid => !_controlRoomAuth.IsBlocked(uid)).ToArray();
                    var pinned = state.Accounts.Select(a => a.Login.Environment).Where(id => id != null && environments.Contains(id)).Distinct().Count();
                    var free = state.Accounts.Count(a => a.Login.Environment == null);
                    if (settings.HolderWorlds >= settings.HoldersPerGroup && state.Accounts.Count >= settings.HoldersPerGroup
                        && Math.Min(environments.Length, pinned + free) < settings.HoldersPerGroup)
                        return new(false, "小号绑定无法凑齐不同的运行环境，请调整绑定或增加环境");
                    state = new() { Accounts = state.Accounts, Revision = state.Revision, Batch = Guid.NewGuid().ToString("N"),
                        Request = request.RequestId, RequestedAt = now, Day = PotDay };
                    foreach (var uid in settings.MainUids)
                        state.Seats[uid] = new(uid, PotInstance(live[uid]), Guid.NewGuid().ToString("N"), null, false, Binding: BindingFor(live[uid]));
                }
            }
            else if (request.Operation == "stop" && state.Batch == request.ExpectedBatch) StopChuanSan(group, null);
            if (request.Login != null || request.Report != null || request.CompletedResetId != null)
            {
                if (player == null) return new(false, "仅执行端可上报");
                var instance = PotInstance(player);
                if (state.Resets.GetValueOrDefault(sender) is { ConfirmedAt: null } reset
                    && reset.Id == request.CompletedResetId && reset.Instance == instance)
                    state.Resets[sender] = reset with { ConfirmedAt = now };
                // 旧回执只按原席位核对。即使席位已释放，也要返回当前状态，让助手结清本机旧记录。
                if (state.Seats.GetValueOrDefault(sender) is { } seat && seat.Instance == instance)
                {
                    if (request.Login is { } login && seat.Id == login.Id && seat.Uid == null
                        && (seat.Cancel || !state.Resets.ContainsKey(sender))) ApplyChuanSanLogin(state, seat, login, settings);
                    if (request.Report is { } report && state.Round?.RoundId == report.RoundId && seat.Uid != null && !seat.Next)
                        ApplyChuanSanReport(state, seat, report);
                }
            }
            var advancing = state.Active;
            if (advancing) AdvanceChuanSan(code, state, settings, reg.Members, live);
            var done = state.Done.Count(uid => !settings.MainUids.Contains(uid));
            var summary = state.Batch == null ? "等待一键传三" : $"小号世界 {done}/{settings.HolderWorlds} · "
                + (state.End ?? state.Waiting ?? (state.Round == null ? "正在准备账号" : state.Permit ? "锄地中" : "等待全员入队"));
            if (advancing || request.Operation != "sync" || request.Login != null || request.Report != null || request.CompletedResetId != null)
                SaveChuanSan(code, state);
            ChuanSanPreparation? prep = null;
            PotAssignment? assignment = null;
            string? actual = null;
            if (player != null && state.Seats.GetValueOrDefault(sender) is { } own && own.Instance == PotInstance(player))
            {
                actual = own.Uid;
                if (own.Uid == null && (own.Cancel || !state.Resets.ContainsKey(sender)))
                {
                    var account = state.Accounts.FirstOrDefault(a => a.Id == own.AccountId)?.Login;
                    prep = new(own.Id, own.Switch && !own.Cancel ? account?.Login : null, own.Switch && !own.Cancel ? account?.Password : null,
                        own.Switch, own.Cancel, own.RequestedAt ?? state.RequestedAt);
                }
                else if (own.Uid != null && !own.Next && state.Round != null && state.Round.MemberNames.ContainsKey(own.Uid))
                    assignment = new(state.Round.ExecutionRulesJson == null ? state.Round : state.Round with { ExecutionEnvironmentUid = sender },
                        state.Permit && !state.CancelRound, state.CancelRound, own.RequestedAt ?? state.RequestedAt,
                        WasPermitted: state.Permit, StopRequested: state.Withdrawn.Contains(sender));
            }
            return new(true, BatchId: state.Batch, Active: state.Active, Summary: summary, Prepare: prep, Assignment: assignment,
                GameUid: actual, ServerTime: now, Revision: reg.Revision, Main: settings.MainUids.Contains(sender),
                MainBinding: player == null ? null : state.Seats.GetValueOrDefault(sender)?.Binding,
                ResumeResetId: player != null && state.Resets.GetValueOrDefault(sender) is { ConfirmedAt: null } pending
                    && pending.Instance == PotInstance(player) ? pending.Id : null);
        }
    }

    private static void ApplyChuanSanLogin(ChuanSanState state, ChuanSanState.Seat seat, ChuanSanLoginReport login, ChuanSanRoomSettings settings)
    {
        var uid = login.Uid;
        var entry = state.Accounts.FirstOrDefault(a => a.Id == seat.AccountId);
        if (seat.Cancel || login.ManualStop || state.End != null)
        {
            if (seat.Cancel && !login.ManualStop && state.End == null && state.Resets.ContainsKey(seat.Environment))
            {
                // 已确认旧准备退出，暂留账号，等本机复位确认后再发新编号。
                state.Seats[seat.Environment] = seat with { Id = Guid.NewGuid().ToString("N"), Cancel = false, Switch = false };
                return;
            }
            state.Seats.Remove(seat.Environment);
            state.Resets.Remove(seat.Environment);
            if (login.ManualStop) state.Withdrawn.Add(seat.Environment);
            if (entry == null && login.ManualStop) state.End = "主号人工停止";
            return;
        }
        if (entry != null && !seat.Switch && (entry.Uid == null || entry.Uid != uid))
        {
            // 首次不认领环境原号。已绑定的目标在当前窗口已登录时跳过切换。
            state.Seats[seat.Environment] = seat with { Id = Guid.NewGuid().ToString("N"), Switch = true };
            return;
        }
        if (uid is not { Length: > 0 and <= 20 } || !uid.All(char.IsAsciiDigit)
            || entry == null && uid != seat.Environment || entry != null && (settings.MainUids.Contains(uid)
                || entry.Uid != null && entry.Uid != uid || state.Accounts.Any(a => a.Id != entry.Id && a.Uid == uid))
            || state.Seats.Values.Any(s => s.Uid == uid))
        {
            var reason = login.Reason ?? "实际 UID 与本次分配不一致";
            if (entry == null) state.End = "主号账号核对失败：" + reason;
            else state.Failed[entry.Id] = reason;
            state.Seats.Remove(seat.Environment);
            return;
        }
        if (entry != null && entry.Uid == null)
        {
            var nickname = entry.Login.Nickname ?? (ControlRoomAuth.IsRecordedMemberName(login.Nickname) ? login.Nickname : null);
            state.Accounts[state.Accounts.IndexOf(entry)] = entry with { Uid = uid, Login = entry.Login with { Nickname = nickname } };
            state.Revision = Guid.NewGuid().ToString("N");
        }
        state.Seats[seat.Environment] = seat with { Uid = uid };
    }

    private void ResetChuanSan(string group, CoordinatedBatchResetResult reset, Dictionary<string, string> executors)
    {
        var code = group[5..];
        var state = GetChuanSan(code);
        if (!reset.OnlineAfterReset || state.End != null)
        {
            StopChuanSan(group, reset.TargetUids);
            return;
        }
        // 复位授权只用于当前批次和指定实例。旧账号准备或整组退队未结清前，不交付新的换号动作。
        foreach (var uid in reset.TargetUids)
        {
            if (!executors.TryGetValue(uid, out var instance) || string.IsNullOrEmpty(instance)) continue;
            if (state.Seats.GetValueOrDefault(uid) is { } seat)
            {
                if (state.Round != null && !seat.Next) state.CancelRound = true;
                else if (seat.Uid == null) state.Seats[uid] = seat with { Cancel = true };
            }
            state.Resets[uid] = new(reset.ResetId, "instance:" + instance);
            state.Withdrawn.Remove(uid);
        }
        SaveChuanSan(code, state);
    }

    private void StopChuanSan(string group, IReadOnlyCollection<string>? targets)
    {
        if (!ChuanSanBusy(group)) return;
        var code = group[5..];
        var state = GetChuanSan(code);
        if (targets == null || targets.Contains("*") || targets.Any(id => state.Seats.GetValueOrDefault(id) is { AccountId: null }))
            state.End = "人工停止";
        if (state.End != null) state.Resets.Clear();
        else foreach (var target in targets!)
        {
            state.Resets.Remove(target);
            state.Withdrawn.Add(target);
        }
        foreach (var seat in state.Seats.Values.ToArray())
        {
            if (state.End == null && targets?.Contains(seat.Environment) != true) continue;
            state.Withdrawn.Add(seat.Environment);
            if (seat.AccountId != null) state.Failed[seat.AccountId] = "已人工撤回";
            if (state.Round != null && !seat.Next) state.CancelRound = true;
            else if (seat.Uid == null) state.Seats[seat.Environment] = seat with { Cancel = true };
            else state.Seats.Remove(seat.Environment);
        }
        state.Revision = Guid.NewGuid().ToString("N");
        SaveChuanSan(code, state);
    }

    // 只有同组全部回执确认退队后才可以释放或换号。下一组准备独立于正在执行的世界。
    private void AdvanceChuanSan(string code, ChuanSanState state, ChuanSanRoomSettings settings,
        string[] members, Dictionary<string, ControlRoomPlayer> live)
    {
        state.Waiting = null;
        var group = "CTRL_" + code;
        var scope = _controlRoomAuth.GetHostLaunchScope(code)!;
        var mains = settings.MainUids;
        var size = settings.HoldersPerGroup;
        int Remaining() => settings.HolderWorlds - state.Done.Count(id => !mains.Contains(id));
        if (state.Day != PotDay) state.End ??= "已跨游戏日，原批次停止轮换";
        if (state.Round is { } round)
        {
            var party = round.MemberNames.Keys;
            foreach (var seat in state.Seats.Values.Where(s => !s.Next && s.Uid != null))
            {
                if (state.Reports.GetValueOrDefault(seat.Uid!)?.Stage == "released") continue;
                if (!live.TryGetValue(seat.Environment, out var currentPlayer) || PotInstance(currentPlayer) != seat.Instance)
                    state.Waiting ??= seat.Environment + " 等待原执行端连接并核对本轮结果";
                else if (state.CancelRound) state.Waiting ??= seat.Environment + " 等待原轮作业退出和退队";
                else if (!state.Permit && state.Reports.GetValueOrDefault(seat.Uid!)?.Stage != "prepared")
                    state.Waiting ??= seat.Environment + " 等待本轮准备完成";
            }
            if (!state.Permit && party.All(id => state.Reports.GetValueOrDefault(id)?.Stage == "prepared"))
            {
                var manifests = state.Reports.Values.Select(r => r.Manifest).Distinct().ToArray();
                if (manifests.Length != 1 || string.IsNullOrWhiteSpace(manifests[0]))
                { state.CancelRound = true; state.End = "各端传奇线路清单不一致"; }
                else if (!state.CancelRound && state.End == null) state.Permit = true;
            }
            if (state.End != null && state.End != "所有经验停止条件已满足") state.CancelRound = true;
            if (party.All(id => state.Reports.GetValueOrDefault(id)?.Stage == "released"))
            {
                var reports = state.Reports.Values.ToArray();
                foreach (var uid in round.ChuanSan!.Worlds)
                    if (state.Permit && reports.All(r => r.CompletedWorlds?.Contains(uid) == true)) state.Done.Add(uid);
                var success = reports.All(r => r.Result == "completed");
                state.ContinuingGroup = !success && round.ChuanSan.Worlds.Any(uid => !state.Done.Contains(uid))
                    && !state.Withdrawn.Overlaps(state.Seats.Values.Where(s => !s.Next).Select(s => s.Environment));
                var noRoutes = reports.All(r => r.Result == "noRoutes");
                foreach (var seat in state.Seats.Values.Where(s => !s.Next).ToArray())
                {
                    if (seat.AccountId != null && !state.Done.Contains(seat.Uid!) && (success || noRoutes))
                        state.Failed[seat.AccountId] = "本世界没有可用线路";
                    if (seat.AccountId != null && (state.Withdrawn.Contains(seat.Environment) || state.Failed.ContainsKey(seat.AccountId)
                        || !state.ContinuingGroup && state.Done.Contains(seat.Uid!)))
                        state.Seats.Remove(seat.Environment);
                }
                if (reports.Any(r => r.Result is "invalid" or "unknown")) state.End ??= "原作业结果待核对，未重复开锄";
                if (!success && !noRoutes && state.End == null && state.RetryCount++ >= 2)
                    state.End = "连续恢复失败：" + reports.First(r => r.Result != "completed").Reason;
                if (success || noRoutes) state.RetryCount = 0;
                if (noRoutes) state.ContinuingGroup = false;
                state.Round = null;
                state.Permit = state.CancelRound = false;
                state.Reports.Clear();
            }
        }
        if (state.End != null)
        {
            state.Resets.Clear();
            foreach (var seat in state.Seats.Values.Where(s => state.Round == null || s.Next).ToArray())
                if (seat.Uid == null) state.Seats[seat.Environment] = seat with { Cancel = true };
                else state.Seats.Remove(seat.Environment);
            _hostLaunch?.CancelForUserStop(scope, null);
            return;
        }
        var next = state.Round != null;
        // 仅在已核号且没有原轮占用，或原准备已明确退出后，允许新实例重新核号。
        foreach (var seat in state.Seats.Values.Where(s => !next || s.Next).ToArray())
        {
            var uid = seat.Environment;
            var reset = state.Resets.GetValueOrDefault(uid);
            if (seat.Cancel || !live.TryGetValue(uid, out var player) || !SupportsChuanSan(player) || !PotTaskAvailable(player)) continue;
            var instance = PotInstance(player);
            if (reset != null ? reset.ConfirmedAt == null || reset.Instance != instance : seat.Uid == null || seat.Instance == instance) continue;
            if (state.Seats.Values.Any(s => s.Environment != uid && s.Instance == instance)) continue;
            state.Seats[uid] = seat with { Id = Guid.NewGuid().ToString("N"), Instance = instance, Uid = null,
                Switch = false, RequestedAt = reset?.ConfirmedAt ?? seat.RequestedAt };
            state.Resets.Remove(uid);
        }
        if (!next && mains.Any(uid => !state.Seats.ContainsKey(uid)))
        { state.End = "主号未完成账号核对"; AdvanceChuanSan(code, state, settings, members, live); return; }
        if (next && (!settings.PrepareNext || Remaining() < 2 * size)) return;
        if (!next && !state.ContinuingGroup && Remaining() < size)
        {
            state.End = Remaining() == 0 ? "已完成" : $"剩余 {Remaining()} 个不足一组，结束";
            AdvanceChuanSan(code, state, settings, members, live);
            return;
        }
        if (!next)
        {
            foreach (var s in state.Seats.Values.Where(s => s.Next).ToArray())
                if (state.Seats.Values.Count(x => x.AccountId != null && !x.Next) < size)
                    state.Seats[s.Environment] = s with { Next = false };
        }
        var used = state.Seats.Values.Select(s => s.AccountId).ToHashSet();
        var pool = state.Accounts.Where(a => !used.Contains(a.Id) && !state.Failed.ContainsKey(a.Id)
            && (a.Uid == null || !state.Done.Contains(a.Uid))).ToList();
        var count = state.Seats.Values.Count(s => s.AccountId != null && s.Next == next && (!s.Cancel || state.Resets.ContainsKey(s.Environment)));
        if (pool.Count + count < size)
        {
            if (!next)
            {
                state.End = $"可用小号不足一组，未完成 {Remaining()} 个世界";
                AdvanceChuanSan(code, state, settings, members, live);
            }
            return;
        }
        var environments = members.Except(mains).Where(uid => !state.Seats.ContainsKey(uid) && !state.Withdrawn.Contains(uid)
            && !_controlRoomAuth.IsBlocked(uid)).ToArray();
        var occupied = OtherPotOccupants(scope, group, Pots);
        var online = _roomManager.GetControlRoomPlayers(group).Where(p => p.Online).Select(p => p.PlayerUid).ToHashSet();
        var devices = _hostLaunch?.ReadSettings(scope).Bindings ?? [];
        var missing = new List<string>();
        foreach (var env in environments.OrderByDescending(id => pool.Any(a => a.Login.Environment == id))
                     .ThenBy(id => state.Usage.GetValueOrDefault(id)))
        {
            if (count == size) break;
            var account = pool.FirstOrDefault(a => a.Login.Environment == env) ?? pool.FirstOrDefault(a => a.Login.Environment == null);
            if (account == null) continue;
            if (state.Resets.GetValueOrDefault(env) is { ConfirmedAt: null }) { missing.Add(env + " 等待本机复位确认"); continue; }
            if (occupied.Contains(env)) { missing.Add(env + " 被其他房间占用"); continue; }
            if (!live.TryGetValue(env, out var player))
            {
                if (online.Contains(env)) { missing.Add(env + " 存在重复连接"); continue; }
                if (devices.Any(b => b.Uid == env) && (state.Woken.Add(env)
                    || _hostLaunch!.CanRetryChuanSanWake(scope, env) && state.WakeRetried.Add(env)))
                    _hostLaunch!.Request(scope, [env], online, "start", automatic: true, single: false, newCycle: true);
                var status = _hostLaunch?.View(scope, [env], online).Rows?.FirstOrDefault()?.Status;
                missing.Add(env + (status switch
                {
                    "failed" or "expired" => " 启动未成功，等待连接",
                    "unknown" => " 启动回执未知，等待连接",
                    "missingAction" => " 启动动作缺失",
                    "deviceOffline" => " 启动器离线",
                    _ => " 等待助手连接"
                }));
                continue;
            }
            var instance = PotInstance(player);
            if (!SupportsChuanSan(player)) { missing.Add(env + " 助手不支持传三"); continue; }
            if (!PotTaskAvailable(player) || occupied.Contains("\0" + instance) || state.Seats.Values.Any(s => s.Instance == instance))
            { missing.Add(env + " 等待执行环境空闲"); continue; }
            if (state.Resets.GetValueOrDefault(env) is { } reset && reset.Instance != instance)
            { missing.Add(env + " 等待原复位实例连接"); continue; }
            state.Resets.Remove(env, out var resumed);
            state.Seats[env] = new(env, instance, Guid.NewGuid().ToString("N"), account.Id, next, RequestedAt: resumed?.ConfirmedAt);
            state.Usage[env] = state.Usage.GetValueOrDefault(env) + 1;
            pool.Remove(account);
            count++;
        }
        if (next) return;
        var current = state.Seats.Values.Where(s => !s.Next).ToArray();
        if (current.Length == settings.PartySize) missing.Clear();
        else if (missing.Count == 0) missing.Add("可用小号环境不足，等待未撤回的环境");
        foreach (var seat in current)
        {
            var uid = seat.Environment;
            if (!live.TryGetValue(uid, out var player)) missing.Add(uid + " 等待原助手连接或确认唯一实例");
            else if (PotInstance(player) != seat.Instance) missing.Add(uid + " 执行实例已变化，等待原账号准备退出");
            else if (seat.Cancel) missing.Add(uid + " 等待原账号准备退出");
            else if (state.Resets.ContainsKey(uid)) missing.Add(uid + " 等待本机复位确认或环境释放");
            else if (seat.Uid == null) missing.Add(uid + " 正在核对账号");
            else if (!PotTaskAvailable(player)) missing.Add(uid + " 等待执行环境空闲");
        }
        if (missing.Count > 0) { state.Waiting = string.Join("、", missing); return; }
        var registered = _controlRoomAuth.ReadGameNicknames(code);
        var names = current.ToDictionary(s => s.Uid!, s => state.Accounts.FirstOrDefault(a => a.Id == s.AccountId)?.Login.Nickname
            ?? registered.GetValueOrDefault(s.Environment) ?? live[s.Environment].PlayerName);
        if (names.Any(n => string.IsNullOrWhiteSpace(n.Value) || n.Value == n.Key) || names.Values.Distinct().Count() != names.Count)
        { state.Waiting = "请核对游戏昵称，不能缺失或重名"; return; }
        var worlds = (settings.MainWorlds ? mains : []).Concat(current.Where(s => s.AccountId != null).Select(s => s.Uid!))
            .Where(uid => !state.Done.Contains(uid)).ToArray();
        if (worlds.Length == 0) { state.End = "本组无剩余世界"; AdvanceChuanSan(code, state, settings, members, live); return; }
        var plan = new ChuanSanPlan(mains, worlds, settings.HoldersFollow, settings.StopOnAllExp);
        var supported = current.All(s => _capabilityLookup?.Supports(live[s.Environment].ConnectionId, RoomExecutionRules.ChuanSanCapability) == true);
        var rules = _controlRoomAuth.FreezeExecutionRules(code, "chuansan", supported);
        if (!supported && rules != null) { state.Waiting = "传三已设置统一参数，请更新本组成员助手"; return; }
        state.Round = new(Guid.NewGuid().ToString("N"), worlds[0], plan.Standby(worlds[0]), names, state.Day, plan)
        {
            ExecutionRulesJson = rules == null ? null : JsonSerializer.Serialize(rules)
        };
    }

    private static void ApplyChuanSanReport(ChuanSanState state, ChuanSanState.Seat seat, PotReport report)
    {
        var uid = seat.Uid!;
        var prior = state.Reports.GetValueOrDefault(uid);
        if (prior?.Stage == "released" || PotStage(report.Stage) <= 0 || PotStage(report.Stage) < PotStage(prior?.Stage)) return;
        if (!state.Permit && (report.Stage == "running" || report.HarvestStarted == true)) return;
        if (report.CompletedWorlds?.Except(state.Round!.ChuanSan!.Worlds).Any() == true) return;
        if (prior?.CompletedWorlds is { } done && done.Except(report.CompletedWorlds ?? []).Any()) return;
        state.Reports[uid] = report;
        if (report.ManualStop == true)
        {
            state.Resets.Remove(seat.Environment);
            state.Withdrawn.Add(seat.Environment);
            if (seat.AccountId != null) state.Failed[seat.AccountId] = "已人工撤回";
            if (seat.AccountId == null) state.End = "主号人工停止";
            state.CancelRound = true;
        }
        if (report.Result == "expCap" && state.Permit && state.Round!.ChuanSan!.StopOnAllExp) state.End = "所有经验停止条件已满足";
        if (report.Stage is "finished" or "released" && report.Result is not ("completed" or "expCap")) state.CancelRound = true;
    }
}
