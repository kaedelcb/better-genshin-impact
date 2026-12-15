using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using Microsoft.Extensions.Logging;
using Mistletoe.Shared;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>同进程、跨助手连接的罐子派工。撤回与入队共锁，迟到的 start 不会复活旧轮。</summary>
internal sealed class PotRoomIpc(BgiTaskCoordinator coordinator,
    Func<PotRoundRun, JobDescriptor, CancellationToken, Task<bool>>? execute = null)
{
    internal const string StartOperation = "ext.pot.start";
    internal const string ExchangeOperation = "ext.pot.exchange";
    internal const string SoloOperation = "ext.pot.solo";

    internal static async Task<InstanceIpcEnvelope> SoloAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        if (ExecutionRequestContract.Validate(request) is { } invalid) return invalid;
        var solo = TaskContext.Instance().Runtime is { } runtime
            ? await new PotWorldProbe(runtime).ObserveSoloAsync(ct).ConfigureAwait(false) : null;
        return InstanceIpcEnvelope.Response(request, new JObject { ["solo"] = solo.HasValue ? new JValue(solo.Value) : JValue.CreateNull() });
    }

    private static readonly Lazy<PotRoomIpc> Shared = new(() => new(BgiTaskCoordinator.Instance));
    internal static PotRoomIpc Instance => Shared.Value;

    private sealed record Entry(PotRoundRun Run, string Fingerprint, Guid Handle);
    private readonly object _gate = new();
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
        var run = new PotRoundRun(new PotRound(id, host, standby, names.ToObject<Dictionary<string, string>>()!), uid);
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

            var stop = ExecutionRequestContract.ReadExpectedStopVersion(request.Data);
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
            _entries.Add(run.Key, new(run, fingerprint, result.TaskHandle));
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
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry))
            {
                if (cancel) _withdrawn.Add(key);
                var withdrawn = _withdrawn.Contains(key);
                return InstanceIpcEnvelope.Response(request, new
                {
                    active = false,
                    report = withdrawn ? new PotReport(id, "released", "rejected", "本轮入队前已经撤回") : null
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
            // 等槽取消、建根拒绝等可能没有进入原生方法；不能把没有结果的返回猜成成功。
            if (status.Status == "queueCancelled") run.Finish("cancelled", "入队后、启动前已取消");
            else run.Fail(status.Message ?? "未取得原生任务完成凭证", status.Cancelled);
            run.ConfirmRelease(true, run.Party is not { } party || await party.ReleasedAsync(ct).ConfigureAwait(false));
        }
        var report = run.Report;
        return InstanceIpcEnvelope.Response(request, new { active = report.Stage != "released", report });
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
                run.Fail("本轮已停止", cancelled: true);
                return true;
            }
            if (result != TaskRunResult.Ran || run.Report.Result is not ("completed" or "empty"))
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
            logger.LogInformation("[罐子] 轮次 {Round} 已核对本机账号，身份：{Role}", run.Round.RoundId,
                run.IsStandby ? "房主待机" : run.IsHost ? "房主采集" : "跟跑采集");
            var task = (AutoHoeingTask)SoloTaskRegistry.CreateTask(PotRoundRun.TaskName, null, run.Settings())!;
            await task.StartPotAsync(run, window, ct);
            if (run.Report.Result is not ("completed" or "empty"))
                throw new InvalidOperationException(run.Report.Reason ?? "未取得完整的采集结果");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Fail("本轮已停止", cancelled: true);
            throw;
        }
        catch (Exception ex)
        {
            run.Fail(ex.Message);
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
