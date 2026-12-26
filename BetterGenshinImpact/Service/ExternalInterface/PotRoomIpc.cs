using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using Microsoft.Extensions.Logging;
using Mistletoe.Shared;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>同进程、跨助手连接的罐子派工。撤回与入队共锁，迟到的 start 不会复活旧轮。</summary>
internal sealed class PotRoomIpc(BgiTaskCoordinator coordinator,
    Func<PotRoundRun, JobDescriptor, CancellationToken, Task<bool>>? execute = null,
    PotRoundReceiptStore? receipts = null, Func<PotProcessEpoch, bool?>? processExited = null,
    Func<CancellationToken, Task<bool>>? observeReleased = null)
{
    internal const string StartOperation = "ext.pot.start";
    internal const string ExchangeOperation = "ext.pot.exchange";
    internal const string SoloOperation = "ext.pot.solo";

    internal static async Task<InstanceIpcEnvelope> SoloAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        if (ExecutionRequestContract.Validate(request) is { } invalid) return invalid;
        var solo = TaskContext.Instance().Runtime is { } runtime
            ? await new PotWorldProbe(runtime).ObserveSoloAsync(ct).ConfigureAwait(false) : null;
        var exited = PotWorldProbe.ObserveGameExited();
        return InstanceIpcEnvelope.Response(request, new JObject
        {
            ["solo"] = solo.HasValue ? new JValue(solo.Value) : JValue.CreateNull(),
            ["gameExited"] = exited.HasValue ? new JValue(exited.Value) : JValue.CreateNull()
        });
    }

    private static readonly Lazy<PotRoomIpc> Shared = new(() => new(BgiTaskCoordinator.Instance, receipts: PotRoundReceiptStore.OpenDefault()));
    internal static PotRoomIpc Instance => Shared.Value;

    private sealed record Entry(PotRoundRun Run, string Fingerprint, Guid Handle, long StopVersion);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _withdrawn = new(StringComparer.Ordinal);

    internal static PotRoundRun? ReadRun(JObject? data)
    {
        if (data?["round"] is not JObject round || data["expectedUid"] is not JValue { Value: string uid }
            || data["expectedStopVersion"]?.Type != JTokenType.Integer || data["bgiEpoch"] is not JObject epoch
            || epoch["processId"]?.Type != JTokenType.Integer || epoch["startTicksUtc"]?.Type != JTokenType.Integer
            || data["idempotencyKey"] is not JValue { Value: string key }
            || data["groupName"] != null || data["configName"] != null || data["settings"] != null
            || round.GetValue("roundId", StringComparison.OrdinalIgnoreCase) is not JValue { Value: string id }
            || round.GetValue("hostUid", StringComparison.OrdinalIgnoreCase) is not JValue { Value: string host }
            || round.GetValue("hostStandby", StringComparison.OrdinalIgnoreCase) is not JValue { Value: bool standby }
            || round.GetValue("memberNames", StringComparison.OrdinalIgnoreCase) is not JObject names
            || names.Count is < 1 or > 4 || names.Properties().Any(p => p.Value.Type != JTokenType.String)) return null;
        DateOnly? day = null;
        if (round.GetValue("gameDay", StringComparison.OrdinalIgnoreCase) is { Type: not JTokenType.Null } gameDay)
        {
            if (!DateOnly.TryParseExact(gameDay.ToString(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsedDay)) return null;
            day = parsedDay;
        }
        var planNode = round.GetValue("chuanSan", StringComparison.OrdinalIgnoreCase);
        var plan = planNode is null or { Type: JTokenType.Null } ? null : planNode.ToObject<ChuanSanPlan>();
        if (planNode is { Type: not JTokenType.Null } && plan == null) return null;
        var rules = round.GetValue("executionRulesJson", StringComparison.OrdinalIgnoreCase);
        var environment = round.GetValue("executionEnvironmentUid", StringComparison.OrdinalIgnoreCase)?.ToString();
        if (rules is { Type: not JTokenType.Null } && (rules.Type != JTokenType.String
            || !RoomExecutionSettings.TryReadRules(rules.ToString(), plan == null ? "pot" : "chuansan", out _)
            || plan != null && (!PotRoundRun.ValidUid(environment) || plan.MainUids == null || plan.MainUids.Contains(uid) != (environment == uid)
                || !plan.MainUids.Contains(uid) && plan.MainUids.Contains(environment)))) return null;
        if (environment != null && (plan == null || rules is null or { Type: JTokenType.Null })) return null;
        var run = new PotRoundRun(new PotRound(id, host, standby, names.ToObject<Dictionary<string, string>>()!, day, plan)
        {
            ExecutionRulesJson = rules?.Value<string>(), ExecutionEnvironmentUid = environment
        }, uid);
        if (plan != null)
        {
            run.Binding = InstanceIpcProtocol.GetStringOrNull(data, "mainBinding");
            if (run.IsMain != !string.IsNullOrWhiteSpace(run.Binding)) return null;
        }
        else if (data["mainBinding"] is { Type: not JTokenType.Null }) return null;
        return key == run.Key && run.ValidRoster() ? run : null;
    }

    internal InstanceIpcEnvelope Start(InstanceIpcEnvelope request)
    {
        InstanceIpcEnvelope Reject(InstanceIpcEnvelope error) => ExecutionRequestContract.RejectBeforeAcceptance(request, error);
        InstanceIpcEnvelope Accepted(Guid handle) => InstanceIpcEnvelope.Response(request,
            new { status = "accepted", taskHandle = handle.ToString("N") });
        var run = ReadRun(request.Data);
        if (run == null) return Reject(InstanceIpcEnvelope.Failure(request, "invalid_request", "本轮标识、名单、昵称、账号或停止版本无效"));
        var fingerprint = ExecutionRequestContract.Fingerprint(request);
        var ticket = InstanceIpcProtocol.GetStringOrNull(request.Data, "takeoverTicket");
        lock (_gate)
        {
            if (_entries.TryGetValue(run.Key, out var previous))
                return previous.Fingerprint == fingerprint ? Accepted(previous.Handle)
                    : InstanceIpcEnvelope.Failure(request, "idempotency_conflict", "原罐子派工已受理，不能更换内容");
            if (ExecutionRequestContract.Validate(request) is { } invalid) return Reject(invalid);
            if (_withdrawn.Contains(run.Key))
                return Reject(InstanceIpcEnvelope.Failure(request, "pot_withdrawn", "本轮罐子任务已经撤回"));
            if (_entries.Values.Any(item => item.Run.Report.Stage != "released"))
                return Reject(InstanceIpcEnvelope.Failure(request, "task_busy", "上一轮罐子作业尚未确认退出并退队"));
            if (!PreemptionGate.Authorize(ticket))
                return Reject(InstanceIpcEnvelope.Failure(request, "takeover_conflict", "本轮接管票据无效或执行权属于其他任务"));

            var stop = ExecutionRequestContract.ReadExpectedStopVersion(request.Data)!.Value;
            if (receipts != null)
            {
                try
                {
                    var epoch = new PotProcessEpoch(JobRegistry.CurrentEpoch.ProcessId, JobRegistry.CurrentEpoch.StartTicksUtc);
                    var original = receipts.Read(run.Key);
                    if (original != null && (original.Epoch != epoch || original.Fingerprint != fingerprint
                        || original.Report.Stage != "starting" || original.PartyTouched))
                        return Reject(InstanceIpcEnvelope.Failure(request, "pot_recovery_required", "须先核对原罐子作业，不能按同一轮重新开采"));
                    run.EnableRecovery(receipts, fingerprint, epoch, stop);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    return Reject(InstanceIpcEnvelope.Failure(request, "pot_storage_unavailable", "本轮记录暂不可保存：" + error.Message));
                }
            }
            var submission = new BgiTaskCoordinator.TaskSubmission(0, null, null, 0, (handle, token) =>
            {
                var descriptor = new JobDescriptor(JobKind.Solo, PotRoundRun.TaskName, JobSource.Ext,
                    IdempotencyKey: run.Key, JobId: handle, TakeoverTicket: ticket, ExpectedUid: run.Uid,
                    ExpectedStopVersion: stop, RequestOperation: StartOperation, RequestFingerprint: fingerprint,
                    RetainUntilAcknowledged: true);
                return (execute ?? ExecuteAsync)(run, descriptor, token);
            })
            {
                RegistryKind = JobKind.Solo, RegistryName = PotRoundRun.TaskName, CoordinatedHoeing = true,
                IdempotencyKey = run.Key, PayloadFingerprint = fingerprint, RequestOperation = StartOperation,
                ExpectedStopVersion = stop, TakeoverTicket = ticket, RetainUntilAcknowledged = true
            };
            var result = coordinator.Submit(submission);
            if (result.Status != BgiTaskCoordinator.SubmitStatus.Queued)
            {
                if (result.Status is BgiTaskCoordinator.SubmitStatus.IdempotencyConflict or BgiTaskCoordinator.SubmitStatus.Adopted)
                    return InstanceIpcEnvelope.Failure(request, "idempotency_conflict", "该编号已被其他作业占用，需核对原作业");
                return Reject(ExternalInterfaceCommandPlane.MapTaskStartQueueResult(request, result, 0));
            }
            _entries.Add(run.Key, new(run, fingerprint, result.TaskHandle, stop));
            return Accepted(result.TaskHandle);
        }
    }

    internal async Task<InstanceIpcEnvelope> ExchangeAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        if (ExecutionRequestContract.Validate(request) is { } invalid) return invalid;
        var id = (request.Data?["roundId"] as JValue)?.Value as string;
        var prefix = $"pot/{id}/";
        if (id == null || !PotRoundRun.ValidRoundId(id)
            || request.Data?["idempotencyKey"] is not JValue { Value: string key } || !key.StartsWith(prefix, StringComparison.Ordinal)
            || !PotRoundRun.ValidUid(key[prefix.Length..]) || request.Data["permit"] is not JValue { Value: bool permit }
            || request.Data["cancel"] is not JValue { Value: bool cancel })
            return InstanceIpcEnvelope.Failure(request, "invalid_request", "罐子状态交换需要原轮次、派工键及放行和撤销决定");
        if (request.Data["originalBgiEpoch"] is JObject original)
        {
            if (original["processId"]?.Type != JTokenType.Integer || original["startTicksUtc"]?.Type != JTokenType.Integer
                || original["processId"]!.Value<int>() <= 0 || original["startTicksUtc"]!.Value<long>() <= 0)
                return InstanceIpcEnvelope.Failure(request, "invalid_request", "原罐子进程纪元无效");
            return await RecoverExitedAsync(request, id, key, new(original["processId"]!.Value<int>(), original["startTicksUtc"]!.Value<long>()), ct);
        }
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry))
            {
                if (receipts?.Read(key) is { } saved && (saved.Epoch != new PotProcessEpoch(JobRegistry.CurrentEpoch.ProcessId, JobRegistry.CurrentEpoch.StartTicksUtc)
                    || saved.PartyTouched || saved.Report.Stage != "starting"))
                    return InstanceIpcEnvelope.Failure(request, "pot_recovery_required", "原轮有历史作业记录，需核对原进程及退队结果");
                if (cancel) _withdrawn.Add(key);
                var withdrawn = _withdrawn.Contains(key);
                return InstanceIpcEnvelope.Response(request, new
                {
                    active = false,
                    report = withdrawn ? new PotReport(id, "released", "rejected", "本轮入队前已经撤回", HarvestStarted: false, ManualStop: false) : null
                });
            }
        }

        var run = entry.Run;
        if (run.Report.Stage is not ("finished" or "released"))
        {
            ct.ThrowIfCancellationRequested();
            run.Signal(permit, cancel);
            if (cancel) coordinator.CancelByHandle(entry.Handle, ownedOnly: true);
        }
        var status = coordinator.QueryItemStatus(entry.Handle);
        if (status.ExecutionExitConfirmed && status.Status is "queueCancelled" or "failed" or "completed"
            && run.Report.Stage != "released")
        {
            // 等槽取消、建根拒绝、掉线及游戏退出都可能没有开始采集。只有停止围栏实际变化才是本机人工停止。
            var manual = entry.StopVersion != ExecutionScope.StopVersionNow;
            run.Fail(status.Message ?? (status.Status == "queueCancelled" ? "入队后、启动前已退出" : "未取得原生任务完成凭证"),
                cancelled: status.Status == "queueCancelled", manualStop: manual);
            var released = run.Receipt is { PartyTouched: false }
                || (run.Party ?? run.RecoveryWorld) is not { } party || await party.ReleasedAsync(ct).ConfigureAwait(false);
            if (!released && !manual && run.Receipt is { } receipt)
                released = await TryRecoverPartyAsync(receipt, request, ct).ConfigureAwait(false);
            run.ConfirmRelease(true, released);
        }
        run.EnsureSaved();
        var report = run.Report;
        return InstanceIpcEnvelope.Response(request, new { active = report.Stage != "released", report });
    }

    private async Task<InstanceIpcEnvelope> RecoverExitedAsync(InstanceIpcEnvelope request, string id, string key,
        PotProcessEpoch original, CancellationToken ct)
    {
        // 当前进程的 not_found 不能证明旧作业无副作用。先独立确认原进程退出，才读取其最后的原生记录。
        if ((processExited ?? PotWorldProbe.ProcessExited)(original) != true)
            return InstanceIpcEnvelope.Failure(request, "pot_original_process_pending", "尚未确认原罐子进程退出");
        if (!await _recoveryGate.WaitAsync(0, ct).ConfigureAwait(false))
            return InstanceIpcEnvelope.Failure(request, "task_busy", "正在核对原罐子作业");
        try
        {
            var saved = receipts?.Read(key);
            if (saved != null && saved.Epoch != original)
                return InstanceIpcEnvelope.Failure(request, "pot_recovery_conflict", "罐子记录不属于原执行进程");
            var released = saved is { PartyTouched: false } || saved?.Report.Stage == "released"
                || saved?.Report.GameEpoch is { } game && (processExited ?? PotWorldProbe.ProcessExited)(game) == true
                || (observeReleased != null ? await observeReleased(ct).ConfigureAwait(false)
                    : await ObserveWorldReleasedAsync(saved?.Report.GameEpoch, ct).ConfigureAwait(false));
            if (!released && saved != null) released = await TryRecoverPartyAsync(saved, request, ct).ConfigureAwait(false);
            var report = PotRoundReceiptStore.ReleasedAfterExit(id, saved?.Report);
            if (!released) report = report with { Stage = "finished" };
            else if (saved != null) receipts!.Save(saved with { Report = report });
            return InstanceIpcEnvelope.Response(request, new { active = !released, report,
                originalBgiEpoch = new { processId = original.ProcessId, startTicksUtc = original.StartTicksUtc } });
        }
        finally { _recoveryGate.Release(); }
    }

    private static async Task<bool> ObserveWorldReleasedAsync(PotProcessEpoch? originalGame, CancellationToken ct)
    {
        if (originalGame is null) return PotWorldProbe.ObserveGameExited() == true;
        if (PotWorldProbe.ProcessExited(originalGame) == true) return true;
        if (TaskContext.Instance().Runtime is not { } runtime) return false;
        var probe = new PotWorldProbe(runtime);
        return probe.ProcessEpoch == originalGame && await probe.ObserveSoloAsync(ct).ConfigureAwait(false) == true;
    }

    private async Task<bool> TryRecoverPartyAsync(PotRoundReceipt receipt, InstanceIpcEnvelope request, CancellationToken ct)
    {
        // 退队恢复不是再次采集。不启动新的游戏进程，不抢占其他任务，不用旧轮次退出另一房主的世界。
        if (request.Data?["recoverParty"]?.Type != JTokenType.Boolean || request.Data["recoverParty"]!.Value<bool>() != true
            || ExecutionRequestContract.ReadExpectedStopVersion(request.Data) is not { } stop
            || receipt.Report.GameEpoch is not { } epoch || PotWorldProbe.ProcessExited(epoch) != false
            || coordinator.QueueDepth != 0 || System.Windows.Application.Current is not { } app)
            return false;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(24));
            return await app.Dispatcher.InvokeAsync(async () =>
            {
                if (ExecutionScope.StopVersionNow != stop || GameTask.Common.TaskControl.TaskSemaphore.CurrentCount == 0)
                    return false;
                using var root = ExecutionScope.Start(new(JobKind.Solo, "罐子原轮退队核对", JobSource.Ext, ExpectedStopVersion: stop));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(root.Token, budget.Token);
                var token = linked.Token;
                var service = App.GetService<GameRuntimeService>();
                if (service is not { Kind: GameRuntimeKind.Win32Window }) return false;
                if (service.Current == null)
                {
                    var handle = SystemControl.FindGenshinImpactHandle();
                    using var game = handle != IntPtr.Zero ? SystemControl.GetProcessByHandle(handle) : null;
                    if (game == null || game.Id != epoch.ProcessId || game.StartTime.ToUniversalTime().Ticks != epoch.StartTicksUtc) return false;
                    root.ThrowIfStopped();
                    token.ThrowIfCancellationRequested();
                    if (!service.Start(App.GetService<Win32RuntimeProvider>()!.AttachTo(handle))) return false;
                }
                if (service.Current is not { } runtime) return false;
                var probe = new PotWorldProbe(runtime);
                if (probe.ProcessEpoch != epoch) return false;
                var cancelled = CancellationContext.Instance;
                cancelled.Set();
                bool left = false;
                try
                {
                    var outcome = await Task.Run(() => new TaskRunner().RunCurrentAsync(async () =>
                    {
                        using var input = InputHub.BeginOperation(token);
                        await probe.RequireUidAsync(receipt.Uid, token);
                        if (await probe.ObserveSoloAsync(token) == true) { left = true; return; }
                        var party = AutoPartyTask.ForGroupPurchasing();
                        if (receipt.Uid == receipt.Round.HostUid)
                        {
                            // 房主只在确认本世界已没有访客后退出联机状态，不踢可能后来加入的新成员。
                            if (!await probe.ObserveHostAloneAsync(token)) return;
                        }
                        else if (await party.VerifyGroupPurchasingHostAsync(receipt.Round.HostUid, receipt.Round.MemberNames, token) != true)
                            return;
                        await probe.LeaveAsync(token);
                        left = await probe.ReleasedAsync(token);
                    }, resetCancellationContext: false, soloTaskName: "罐子原轮退队核对"));
                    root.Observe(outcome);
                    return outcome == TaskRunResult.Ran && left;
                }
                finally { if (!cancelled.IsDisposed) cancelled.Clear(); }
            }).Task.Unwrap().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            GameTask.Common.TaskControl.Logger.LogDebug(error, "[罐子] 原轮退队仍待核对");
            return false;
        }
    }

    private static Task<bool> ExecuteAsync(PotRoundRun run, JobDescriptor job, CancellationToken token)
        => System.Windows.Application.Current.Dispatcher.InvokeAsync(() => RunOwnedAsync(run, job, token)).Task.Unwrap();

    private static async Task<bool> RunOwnedAsync(PotRoundRun run, JobDescriptor job, CancellationToken token)
    {
        if (token.IsCancellationRequested) throw new ExecutionNotStartedException(job.JobId, "启动前已撤回");
        if (GameTask.Common.TaskControl.TaskSemaphore.CurrentCount == 0)
            throw new ExecutionNotStartedException(job.JobId, "task_busy: 原任务尚未退出", JobErrorCodes.TaskBusy);
        using var root = ExecutionScope.Start(job);
        using var coordinated = new CoordinatedHoeingScope(true, run.Round.RoundId, run.Round.MemberNames.Keys,
            evidence => BgiTaskCoordinator.Instance.RecordHoeingEvidence(job.JobId!.Value, evidence));
        coordinated.TryRegisterNativePlan(1);
        var context = CancellationContext.Instance;
        context.Set();
        var result = TaskRunResult.Failed;
        try
        {
            var runtime = App.GetService<GameRuntimeService>()!;
            var cold = runtime.Kind == GameRuntimeKind.Win32Window && !runtime.IsRunning
                && SystemControl.FindGenshinImpactHandle() == IntPtr.Zero;
            using (token.Register(root.Cancel))
                result = await ScriptService.StartGameTask(waitForMainUi: true, remoteColdStart: cold);
            if (result == TaskRunResult.Ran)
            {
                result = TaskRunResult.Failed; // 启动准备成功并非本轮执行成功。
                result = await Task.Run(() => new TaskRunner().RunCurrentAsync(
                    () => RunNativeAsync(run, root, token), resetCancellationContext: false,
                    soloTaskName: job.Name, job: job, confirmColdStartForeground: cold));
            }
            if (result is TaskRunResult.Cancelled or TaskRunResult.Preempted)
            {
                var manual = job.ExpectedStopVersion != ExecutionScope.StopVersionNow;
                run.Fail(manual ? "本轮已收到人工停止" : "本轮执行暂时中断，等待原轮退出", manualStop: manual);
                return true;
            }
            if (result != TaskRunResult.Ran || !run.Successful)
            {
                result = TaskRunResult.Failed;
                run.Fail("游戏启动、账号校验或原生锄地任务未完成");
                throw new InvalidOperationException(run.Report.Reason);
            }
            return false;
        }
        finally
        {
            if (!context.IsDisposed) context.Clear();
            root.Observe(result);
            coordinated.Seal(result);
        }
    }

    private static async Task<AutoHoeingTask> CreateNativeTaskAsync(PotRoundRun run, CancellationToken ct)
    {
        var settings = run.Settings();
        if (!run.IsMain) return (AutoHoeingTask)SoloTaskRegistry.CreateTask(PotRoundRun.TaskName, null, settings)!;
        // 从实际绑定读取独立任务副本，不执行配置组的其它项目，也不写回原始设置。
        var snapshot = await TaskConfigurationContract.Default.ReadAsync(run.Binding!, false, ct);
        var group = Core.Script.Group.ScriptGroup.FromJson(snapshot.Document.ToString(Newtonsoft.Json.Formatting.None));
        var tasks = group.Projects.Where(p => p.Type == "SoloTask" && p.Status == "Enabled" && p.RunNum > 0
            && p.Name is "锄地一条龙（联机）" or "锄地一条龙").ToArray();
        if (tasks.Length != 1) throw new InvalidOperationException("请在主号绑定的配置组中启用唯一的锄地一条龙任务");
        var personal = new Dictionary<string, object?>(tasks[0].SoloTaskSettingsObject ?? []);
        foreach (var (key, value) in settings) personal[key] = value;
        var task = (AutoHoeingTask)SoloTaskRegistry.CreateTask(PotRoundRun.TaskName, group.Config.PathingConfig, personal, run.Binding)!;
        if (run.Round.ExecutionRulesJson != null) task.RoomTaskIdentity = RoomExecutionSettings.TaskIdentity(tasks[0]);
        return task;
    }

    private static async Task RunNativeAsync(PotRoundRun run, ExecutionScope root, CancellationToken token)
    {
        var owner = CancellationContext.Instance.Token;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, root.Token, owner);
        var ct = lifetime.Token;
        var logger = GameTask.Common.TaskControl.Logger;
        try
        {
            using var input = InputHub.BeginOperation(ct);
            ct.ThrowIfCancellationRequested();
            root.ThrowIfStopped();
            var window = new PotWorldProbe(TaskContext.Instance().Runtime ?? throw new InvalidOperationException("未绑定游戏窗口"));
            await window.RequireUidAsync(run.Uid, ct);
            run.AttachRecoveryWorld(window); // 原生入队与退队证据跨进程保存，必须先于任何可能改变队伍的操作。
            logger.LogInformation("[罐子] 轮次 {Round} 已核对本机账号，身份：{Role}", run.Round.RoundId,
                run.IsStandby ? "房主待机" : run.IsHost ? "房主采集" : "跟跑采集");
            var task = await CreateNativeTaskAsync(run, ct);
            await task.StartPotAsync(run, window, ct);
            if (!run.Successful)
                throw new InvalidOperationException(run.Report.Reason ?? "未取得完整的采集结果");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var manual = root.StopVersion != ExecutionScope.StopVersionNow;
            run.Fail(manual ? "本轮已收到人工停止" : "本轮执行暂时中断", manualStop: manual);
            throw;
        }
        catch (Exception ex)
        {
            run.Fail(ex.Message, manualStop: root.StopVersion != ExecutionScope.StopVersionNow);
            throw new InvalidOperationException(run.Report.Reason, ex);
        }
        finally
        {
            // 派工撤销只取消原线路，仍在原执行槽内退队；F11、人工让位或换窗口则禁止继续发输入。
            if (run.Party is { } party && !run.IsSolo && root.IsCurrentOwner && !owner.IsCancellationRequested)
                await party.LeaveAsync(owner);
            logger.LogInformation("[罐子] 轮次 {Round} 结果：{Result}，{Reason}", run.Round.RoundId, run.Report.Result, run.Report.Reason);
        }
    }
}
