using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services.Gateway;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Services;

// 同一助手身份只保留最后一轮。首次写入 BGI 前固定原进程和停止围栏；重启后只查原轮，不重复开采已放行的世界。
internal sealed class PotRoundWork
{
    public required string Identity { get; init; }
    public required string RoundId { get; init; }
    public required string Uid { get; init; }
    public BgiEpoch? Epoch { get; set; }
    public long? StopVersion { get; set; }
    public DateTimeOffset? RequestedAtUtc { get; set; }
    public long? IntentTimestamp { get; set; }
    public DateTimeOffset? IntentLocalUtc { get; set; }
    public string? Handle { get; set; }
    public PotReport? Report { get; set; }
    public string? PermanentRejection { get; set; }
    private volatile bool _cancel;
    private volatile bool _manualCancel;
    public bool Cancel { get => _cancel; set { if (value) _cancel = true; } }
    public bool ManualCancel { get => _manualCancel; set { if (value) _manualCancel = true; } }
    public string Key => $"pot/{RoundId}/{Uid}";
    private readonly object _saveGate = new();
    private string? _lastSaved;
    private static string FileName(string identity, string prefix = "pot-") => Path.Combine(AssistantDataDirectory.ExecutionRoot,
        prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32] + ".json");

    private sealed record IntentHistory(string Identity, int Generation = 0, long? OnlineStamp = null,
        DateTimeOffset? OnlineUtc = null, long? StopStamp = null, DateTimeOffset? StopUtc = null, bool RegistrationPending = false);
    private static readonly object AuthorityGate = new();

    private static IntentHistory ReadIntentHistory(string identity)
    {
        var path = FileName(identity, "pot-intent-");
        if (!File.Exists(path)) return new(identity);
        var history = JsonSerializer.Deserialize<IntentHistory>(File.ReadAllText(path));
        return history?.Identity == identity ? history : throw new InvalidDataException("本机罐子原请求身份无法核对");
    }

    private static void SaveIntentHistory(IntentHistory history)
    {
        if (!LocalPeerSyncService.WriteFileAtomic(FileName(history.Identity, "pot-intent-"), JsonSerializer.Serialize(history)))
            throw new IOException("罐子本机意图尚未保存");
    }

    internal static void RememberOnlineIntent(string identity, int generation, long timestamp, bool pending = true)
    {
        lock (AuthorityGate)
        {
            var history = ReadIntentHistory(identity);
            if (history.Generation >= generation)
            {
                if (history.Generation == generation && !pending && history.RegistrationPending)
                    SaveIntentHistory(history with { RegistrationPending = false });
                return;
            }
            SaveIntentHistory(history with { Generation = generation, OnlineStamp = timestamp,
                OnlineUtc = DateTimeOffset.UtcNow - Stopwatch.GetElapsedTime(timestamp), RegistrationPending = pending });
        }
    }

    internal static void ConfirmOnlineIntent(string identity, int generation)
    {
        lock (AuthorityGate)
        {
            var history = ReadIntentHistory(identity);
            if (history.Generation == generation && history.RegistrationPending)
                SaveIntentHistory(history with { RegistrationPending = false });
        }
    }

    internal static (int Generation, long Timestamp)? PendingOnlineIntent(string identity)
    {
        lock (AuthorityGate)
        {
            var history = ReadIntentHistory(identity);
            if (!history.RegistrationPending || history.Generation <= 0 || history.OnlineUtc == null
                || ComparableTimestamp(history.OnlineStamp, history.OnlineUtc) is not { } original
                || ComparableTimestamp(history.StopStamp, history.StopUtc) is { } stopped && stopped >= original) return null;
            // 不把昨日还未受理的报名换签为今日任务。
            if (DateOnly.FromDateTime(history.OnlineUtc.Value.UtcDateTime.AddHours(4)) != DateOnly.FromDateTime(DateTime.UtcNow.AddHours(4)))
                return null;
            return (history.Generation, original);
        }
    }

    internal static void RememberLocalStop(string identity)
    {
        lock (AuthorityGate)
            SaveIntentHistory(ReadIntentHistory(identity) with { StopStamp = Stopwatch.GetTimestamp(), StopUtc = DateTimeOffset.UtcNow,
                RegistrationPending = false });
    }

    // 单调时间适用于助手/BGI 的进程重启。机器重启后才用已保存的原 UTC 锚点换算，不把当前查询时间当作新授权。
    internal static long? ComparableTimestamp(long? stamp, DateTimeOffset? utc)
    {
        if (utc == null) return stamp;
        var now = Stopwatch.GetTimestamp();
        var age = Math.Max(0, (DateTimeOffset.UtcNow - utc.Value).TotalSeconds);
        if (stamp is > 0)
        {
            if (stamp <= now && Math.Abs(Stopwatch.GetElapsedTime(stamp.Value, now).TotalSeconds - age) < 5) return stamp;
            // 墙钟调整不应把原请求推进到停止之后。保留原单调时点；若原时点明显属于上次系统启动，只使用旧请求的下界。
            if (stamp > now || age > TimeSpan.FromMilliseconds(Environment.TickCount64).TotalSeconds + 5) return 1;
            return stamp;
        }
        return (long)Math.Max(1, now - age * Stopwatch.Frequency);
    }

    private long? OriginalTimestamp => ComparableTimestamp(IntentTimestamp, IntentLocalUtc);

    internal void BindRequest(PotAssignment assignment, DateTimeOffset? serverTime, DateTimeOffset sentAt)
    {
        BindRequest(assignment.Round.RoundId, assignment.RequestedAtUtc, assignment.OnlineGeneration, assignment.StopRequested, serverTime, sentAt);
    }

    private void BindRequest(string round, DateTimeOffset? requestedAt, int generation, bool stoppedByUser, DateTimeOffset? serverTime, DateTimeOffset sentAt)
    {
        if (round != RoundId || RequestedAtUtc != null && requestedAt != null
            && RequestedAtUtc != requestedAt)
            throw new InvalidDataException("原轮授权身份发生变化");
        RequestedAtUtc ??= requestedAt;
        IntentHistory history;
        lock (AuthorityGate) history = ReadIntentHistory(Identity);
        if (IntentTimestamp == null)
        {
            if (generation > 0 && history.Generation == generation && history.OnlineStamp is { } original)
            {
                IntentTimestamp = original;
                IntentLocalUtc = history.OnlineUtc;
            }
            else if (RequestedAtUtc is { } requested && serverTime is { } server && server >= requested)
            {
                // 服务端与执行机时钟可有偏差；同步发包时刻减去服务端给出的原请求年龄。
                IntentLocalUtc = sentAt - (server - requested);
                IntentTimestamp = ComparableTimestamp(null, IntentLocalUtc);
            }
        }
        if (stoppedByUser || OriginalTimestamp is { } intended
            && ComparableTimestamp(history.StopStamp, history.StopUtc) is { } stopped
            && (intended == 1 && stopped == 1 && IntentLocalUtc != null && history.StopUtc != null
                ? history.StopUtc >= IntentLocalUtc : stopped >= intended))
            MarkManualStop();
        Save();
    }

    internal async Task<ChuanSanLoginReport?> PrepareAccountAsync(BgiExternalClient client, ChuanSanPreparation preparation,
        DateTimeOffset? serverTime, DateTimeOffset sentAt, Func<bool> current, CancellationToken ct)
    {
        BindRequest(preparation.Id, preparation.RequestedAt, 0, false, serverTime, sentAt);
        if (client.ServerEpoch is not { } epoch || !client.HasCapability(ChuanSanPlan.Capability) || !current()) return null;
        var fence = await client.ReadStateContinuationStopFenceAsync(epoch, ct);
        if (!current() || fence == null || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return null;
        var same = CoordinatedBatchLoop.SameEpoch(Epoch, epoch);
        var authority = IntentSurvives(OriginalTimestamp, StopVersion, same, fence);
        if (authority == false) MarkManualStop();
        if (Epoch != null && !same)
        {
            if (CommandExecutor.ProbeOriginalBgiProcess(Epoch) != false) return null;
            return new(preparation.Id, null, "原换号进程已退出，需重新核对账号", ManualCancel);
        }
        if (authority == null && !preparation.Cancel && !Cancel) return null;
        Epoch = epoch;
        StopVersion ??= fence.Version;
        Save();
        var bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc };
        var cancel = preparation.Cancel || Cancel;
        var response = await client.SendCommandAsync("ext.chuansan.account", new
        {
            assignment = preparation.Id, action = cancel ? "cancel" : "read", bgiEpoch
        }, TimeSpan.FromSeconds(8), ct);
        if (!current()) return null;
        if (!response.Success || response.Data == null) throw new IOException(response.ErrorMessage ?? "等待 BGI 确认账号准备状态");
        using var body = JsonDocument.Parse(response.Data);
        var result = body.RootElement;
        var status = result.GetProperty("status").GetString();
        if (status == "not_found" && !cancel && current())
        {
            var start = await client.SendCommandAsync("ext.chuansan.account", new
            {
                assignment = preparation.Id, action = "start", bgiEpoch, expectedStopVersion = StopVersion,
                switchAccount = preparation.Switch, account = preparation.Login, password = preparation.Password
            }, TimeSpan.FromSeconds(8), ct);
            if (!start.Success && start.ErrorCode == "invalid_request") return new(preparation.Id, null, "账号准备参数无效");
        }
        if (status != "released") return null;
        var uid = result.TryGetProperty("uid", out var value) ? value.GetString() : null;
        var error = result.TryGetProperty("error", out var msg) ? msg.GetString() : null;
        var key = "chuansan/account/" + preparation.Id;
        var job = await client.QueryTaskQueueStatusByKeyAsync(key, ct);
        if (job?.TaskHandle is { Length: > 0 } handle && current()) await client.AcknowledgeTaskResultAsync(key, handle, epoch, ct);
        var nickname = result.TryGetProperty("nickname", out var name) ? name.GetString() : null;
        return new(preparation.Id, uid, error, ManualCancel, nickname);
    }

    // 重置成功的回执按房间和执行实例保存。只在服务端仍要求这个编号时补交，重启不重复复位。
    internal static void SaveChuanSanReset(string identity, string resetId)
    {
        if (!LocalPeerSyncService.WriteFileAtomic(FileName(identity, "chuansan-reset-"), resetId))
            throw new IOException("传三复位回执未保存，等待重新核对");
    }

    internal static bool HasChuanSanReset(string identity, string resetId)
    {
        var path = FileName(identity, "chuansan-reset-");
        return File.Exists(path) && File.ReadAllText(path) == resetId;
    }

    internal static PotRoundWork Load(string identity, string uid, string roundId)
    {
        var path = FileName(identity);
        if (File.Exists(path))
        {
            var previous = JsonSerializer.Deserialize<PotRoundWork>(File.ReadAllText(path));
            if (previous == null || previous.Identity != identity || previous.Uid != uid)
                throw new InvalidDataException("罐子记录身份无法核对，未启动新任务");
            if (previous.RoundId == roundId) return previous;
        }
        return new() { Identity = identity, RoundId = roundId, Uid = uid };
    }

    internal void Save()
    {
        lock (_saveGate)
        {
            var json = JsonSerializer.Serialize(this);
            if (_lastSaved == json) return;
            if (!LocalPeerSyncService.WriteFileAtomic(FileName(Identity), json))
                throw new IOException("本机罐子派工记录未保存，等待恢复");
            _lastSaved = json;
        }
    }

    internal void MarkManualStop()
    {
        lock (_saveGate)
        {
            ManualCancel = true;
            Cancel = true;
            Report = (Report ?? new(RoundId, "starting")) with { ManualStop = true };
            Save();
        }
    }

    internal void WaitFor(string reason)
    {
        lock (_saveGate)
        {
            if (Report?.Stage is null or "starting") Report = new(RoundId, "starting", Reason: reason, ManualStop: ManualCancel);
            Save();
        }
    }

    internal void Reject(string reason, bool permanent = false)
    {
        lock (_saveGate)
        {
            if (Epoch != null) throw new InvalidOperationException("已提交的罐子轮次须先核对原作业");
            Report = new(RoundId, "released", permanent ? "invalid" : Cancel ? "cancelled" : "rejected", reason,
                HarvestStarted: false, ManualStop: ManualCancel);
            Save();
        }
    }

    internal static bool? IntentSurvives(long? originalTimestamp, long? recordedStop, bool sameEpoch, ManualStopFence fence)
    {
        if (sameEpoch && recordedStop.HasValue && recordedStop != fence.Version) return false;
        if (!fence.PreviousStopHistoryKnown && fence.LastManualStopTimestamp == null && !(sameEpoch && recordedStop.HasValue)) return null;
        if (fence.PurchaseStopTimestamp is not { } stopped) return true;
        if (originalTimestamp is { } intended) return intended > stopped;
        // 兼容旧记录：已有同进程原围栏仍是证据。换进程时不可推测历史停止前后关系。
        return sameEpoch && recordedStop.HasValue ? true : null;
    }

    private sealed record ExchangeResponse(PotReport? Report, PotProcessEpoch? OriginalBgiEpoch = null);

    private static int Stage(string? stage) => stage switch
    { "starting" => 1, "prepared" => 2, "running" => 3, "finished" => 4, "released" => 5, _ => 0 };

    private void Record(PotReport next)
    {
        if (next.RoundId != RoundId) return;
        lock (_saveGate)
        {
            if (Report is { } previous)
            {
                if (previous.Stage == "released" || Stage(next.Stage) < Stage(previous.Stage)) return;
                if (previous.HarvestStarted == true) next = next with { HarvestStarted = true };
                if (previous.Stage == "finished" && previous.Result is "completed" or "empty" or "expCap")
                    next = next with { Result = previous.Result, Reason = previous.Reason };
                next = next with { CompletedRoutes = Math.Max(next.CompletedRoutes ?? 0, previous.CompletedRoutes ?? 0),
                    PlannedRoutes = next.PlannedRoutes ?? previous.PlannedRoutes, GameEpoch = next.GameEpoch ?? previous.GameEpoch,
                    CompletedWorlds = next.CompletedWorlds ?? previous.CompletedWorlds };
            }
            if (ManualCancel) next = next with { ManualStop = true };
            if (PermanentRejection is { } invalid && next.Stage == "released" && next.HarvestStarted == false && next.Result is not ("completed" or "empty"))
                next = next with { Result = "invalid", Reason = invalid };
            Report = next;
            Save();
        }
    }

    private void SettleLostProcess(PotAssignment assignment)
    {
        // 旧版 BGI 无原生恢复记录，只能用已观察的完成事实或原许可核对。prepared 是过去的事实，不能证明后来未开采。
        var known = Report?.Stage == "finished" ? Report.Result : null;
        var started = Report?.HarvestStarted == true ? true : assignment.Permit || assignment.WasPermitted ? (bool?)null : false;
        Record(new(RoundId, "released", known ?? (started == false ? "failed" : "unknown"),
            known != null ? Report?.Reason : started == false ? "原 BGI 已退出，尚未开采，等待续办" : "原 BGI 已退出，采集结果待核对，保留世界使用额度",
            Manifest: Report?.Manifest, HarvestStarted: started, ManualStop: ManualCancel, CompletedWorlds: Report?.CompletedWorlds));
    }

    internal bool SettleStoppedProcessWithoutPeer(PotAssignment assignment)
    {
        if (!ManualCancel || Epoch == null || CommandExecutor.ProbeOriginalBgiProcess(Epoch) != false
            || Report?.GameEpoch is not { } game || CommandExecutor.ProbeOriginalBgiProcess(new BgiEpoch
                { ProcessId = game.ProcessId, StartTicksUtc = game.StartTicksUtc }) != false) return false;
        // 人工停止并关闭软件后只核实进程退出，不为结清旧轮重新拉起 BGI。
        SettleLostProcess(assignment);
        return true;
    }

    internal async Task AdvanceAsync(BgiExternalClient client, PotAssignment assignment,
        Func<bool> current, CancellationToken ct, string? mainBinding = null)
    {
        if (Report?.Stage == "released" || assignment.Round.RoundId != RoundId || !current()) return;
        if (client.ServerEpoch is not { } epoch) return;
        Cancel |= assignment.Cancel;
        if (assignment.StopRequested) MarkManualStop();
        var sameEpoch = CoordinatedBatchLoop.SameEpoch(Epoch, epoch);
        if (Epoch == null)
        {
            // 已放行必有本机 prepared 回执；丢失本地记录不能按全新轮次再跑一次。
            if (assignment.Permit || assignment.WasPermitted)
                throw new InvalidDataException("已放行的罐子轮次缺少原作业记录，等待核对，未重复开采");
            if (Cancel) { Reject("本轮启动已撤销"); return; }
        }
        if (assignment.Round.ChuanSan != null && !client.HasCapability(ChuanSanPlan.Capability))
        { WaitFor("BGI 不支持传三独立任务，未启动"); return; }
        // 设置能力只约束新启动。旧作业的终态核对、人工撤销和退队不能被新设置拦住。
        if (!client.HasCapability("pot.v1") || !client.HasCapability(BgiExternalClient.StateContinuationCapability))
        { WaitFor("BGI 暂不支持罐子恢复，等待版本更新"); return; }
        var fence = await client.ReadStateContinuationStopFenceAsync(epoch, ct);
        if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
        var authority = fence == null ? null : IntentSurvives(OriginalTimestamp, StopVersion, sameEpoch, fence);
        if (authority == false) MarkManualStop();
        if (Epoch == null)
        {
            if (Cancel) { Reject("本轮已收到人工停止"); return; }
            if (authority != true || fence == null) { WaitFor("等待核对原请求与 BGI 停止状态"); return; }
            StopVersion = fence.Version;
            Epoch = epoch;
            sameEpoch = true;
        }
        Save();
        var bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc };
        if (!sameEpoch)
        {
            if (CommandExecutor.ProbeOriginalBgiProcess(Epoch) != false) return;
            var recoverParty = !ManualCancel && authority == true;
            var recovery = await client.SendCommandAsync("ext.pot.exchange", new
            {
                roundId = RoundId, idempotencyKey = Key, bgiEpoch, permit = false, cancel = false,
                originalBgiEpoch = new { processId = Epoch.ProcessId, startTicksUtc = Epoch.StartTicksUtc },
                recoverParty, expectedStopVersion = recoverParty ? fence?.Version : null
            }, TimeSpan.FromSeconds(30), ct);
            if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
            if (recovery is { Success: true, Data: { } recovered })
            {
                var receipt = JsonSerializer.Deserialize<ExchangeResponse>(recovered, GatewayJson.Options);
                // 旧版 ext.pot.exchange 可能忽略恢复字段。只采用明确对应原进程的恢复结果。
                if (receipt?.OriginalBgiEpoch == new PotProcessEpoch(Epoch.ProcessId, Epoch.StartTicksUtc) && receipt.Report is { } report)
                { Record(report); return; }
                // 只有旧版没有恢复回执时才回退至独立退队/游戏退出证明，不掩盖新版存储或身份错误。
                var solo = await client.SendCommandAsync("ext.pot.solo", null, TimeSpan.FromSeconds(4), ct);
                if (!solo.Success || solo.Data == null || !current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
                using var body = JsonDocument.Parse(solo.Data);
                var root = body.RootElement;
                if (IsTrue(root, "solo") || IsTrue(root, "gameExited")) SettleLostProcess(assignment);
            }
            else WaitFor(recovery.ErrorMessage ?? "等待原 BGI 作业及退队结果核对");
            return;
        }
        if (authority == null && !Cancel) { WaitFor("等待核对 BGI 停止状态"); return; }

        var job = await client.QueryTaskQueueStatusByKeyAsync(Key, ct);
        if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch) || job == null
            || job.Epoch != null && !CoordinatedBatchLoop.SameEpoch(epoch, job.Epoch)) return;
        if (job.TaskHandle is { Length: > 0 } handle) Handle = handle;
        if (job.Status == "not_found" && Handle == null && !Cancel && Report?.Stage is null or "starting")
        {
            var round = assignment.Round;
            if (!client.CanUseRoomExecutionRules(round.ExecutionRulesJson))
            { WaitFor("BGI 不支持本轮房间设置，请先更新执行端"); return; }
            if (round.ExecutionRulesJson != null && !client.HasCapability(round.ChuanSan == null
                    ? RoomExecutionRules.Capability : RoomExecutionRules.ChuanSanCapability))
                round = round with { ExecutionRulesJson = null, ExecutionEnvironmentUid = null };
            var result = await client.SendCommandAsync("ext.pot.start", new
            {
                round, expectedUid = Uid, idempotencyKey = Key, mainBinding,
                expectedStopVersion = StopVersion, bgiEpoch, takeoverTicket = (string?)null
            }, TimeSpan.FromSeconds(8), ct);
            if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
            if (!result.Success)
            {
                // 队列忙、冷却、网络/管道故障均按原键查回重试，不因错误码撤回原请求。
                WaitFor(result.ErrorMessage ?? "启动尚未确认，正在按原请求重试");
                if (result.ErrorCode == "invalid_request")
                {
                    PermanentRejection = result.ErrorMessage ?? "本轮派工参数无效";
                    Cancel = true; // 同键撤回先于释放，再确认没有原作业被接受。
                }
                else if (result.ErrorCode == "pot_withdrawn") Cancel = true;
            }
            else if (result.Data != null)
            {
                using var body = JsonDocument.Parse(result.Data);
                if (body.RootElement.TryGetProperty("taskHandle", out var id)) Handle = id.GetString();
            }
            Save();
        }
        if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
        var permit = assignment.Permit && !Cancel && authority == true;
        var cleanup = !ManualCancel && authority == true;
        var exchange = await client.SendCommandAsync("ext.pot.exchange", new
        {
            roundId = RoundId, idempotencyKey = Key, bgiEpoch,
            permit, cancel = Cancel, recoverParty = cleanup,
            expectedStopVersion = permit || cleanup ? StopVersion : null
        }, TimeSpan.FromSeconds(30), ct);
        if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
        if (exchange is not { Success: true, Data: { } data })
            throw new IOException(exchange.ErrorMessage ?? "等待原罐子作业回执");
        if (JsonSerializer.Deserialize<ExchangeResponse>(data, GatewayJson.Options)?.Report is { } next) Record(next);
    }

    private static bool IsTrue(JsonElement root, string property) => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}
