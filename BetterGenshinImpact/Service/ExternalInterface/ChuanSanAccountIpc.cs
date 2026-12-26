using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.OneDragon;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

// 账密只进入一次本机作业。查询、取消及回执均只以分配号寻址。
internal static class ChuanSanAccountIpc
{
    internal const string Operation = "ext.chuansan.account";
    private sealed class Preparation(string fingerprint)
    {
        internal readonly string Fingerprint = fingerprint;
        internal Guid Handle;
        internal string? Uid;
        internal string? Nickname;
        internal string? Error;
    }
    private static readonly Dictionary<string, Preparation> Jobs = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Withdrawn = new(StringComparer.Ordinal);

    internal static InstanceIpcEnvelope Exchange(InstanceIpcEnvelope request)
    {
        var data = request.Data;
        var id = InstanceIpcProtocol.GetStringOrNull(data, "assignment");
        var action = InstanceIpcProtocol.GetStringOrNull(data, "action");
        if (!Guid.TryParseExact(id, "N", out _) || data?["bgiEpoch"] is not JObject || action is not ("start" or "read" or "cancel"))
            return InstanceIpcEnvelope.Failure(request, "invalid_request", "缺少本次换号分配或进程身份");
        if (ExecutionRequestContract.Validate(request) is { } invalid) return invalid;
        var coordinator = BgiTaskCoordinator.Instance;
        lock (Jobs)
        {
            if (action == "cancel") Withdrawn.Add(id!);
            if (Jobs.TryGetValue(id!, out var job))
            {
                if (action == "start" && job.Fingerprint != ExecutionRequestContract.Fingerprint(request))
                    return InstanceIpcEnvelope.Failure(request, "idempotency_conflict", "分配内容已变化");
                if (action == "cancel") coordinator.CancelByHandle(job.Handle, ownedOnly: true);
                var status = coordinator.QueryItemStatus(job.Handle);
                var exited = status.ExecutionExitConfirmed;
                return InstanceIpcEnvelope.Response(request, new { status = exited ? "released" : "running",
                    uid = exited ? job.Uid : null, nickname = exited ? job.Nickname : null,
                    error = exited && job.Uid == null ? job.Error ?? "账号准备未完成" : null });
            }
            if (Withdrawn.Contains(id!)) return InstanceIpcEnvelope.Response(request, new { status = "released", error = "已撤销" });
            if (action == "read") return InstanceIpcEnvelope.Response(request, new { status = "not_found" });
            if (data!["expectedStopVersion"]?.Type != JTokenType.Integer || data["switchAccount"] is not JValue { Value: bool change })
                return InstanceIpcEnvelope.Failure(request, "invalid_request", "缺少换号动作或停止版本");
            var stop = data["expectedStopVersion"]!.Value<long>();
            var account = data["account"]?.Value<string>();
            var password = data["password"]?.Value<string>();
            if (change && (string.IsNullOrWhiteSpace(account) || string.IsNullOrEmpty(password)))
                return InstanceIpcEnvelope.Failure(request, "invalid_request", "缺少小号登录资料");
            var key = "chuansan/account/" + id;
            job = new Preparation(ExecutionRequestContract.Fingerprint(request));
            var submission = new BgiTaskCoordinator.TaskSubmission(0, null, null, 0, (handle, token) =>
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() => RunAsync(job, id!, handle, stop, change, account, password, token)).Task.Unwrap())
            {
                RegistryKind = JobKind.Prerequisite, RegistryName = "传三账号准备", IdempotencyKey = key,
                RequestOperation = Operation, ExpectedStopVersion = stop, PayloadFingerprint = job.Fingerprint, RetainUntilAcknowledged = true
            };
            var result = coordinator.Submit(submission);
            if (result.Status != BgiTaskCoordinator.SubmitStatus.Queued)
                return ExternalInterfaceCommandPlane.MapTaskStartQueueResult(request, result, 0);
            job.Handle = result.TaskHandle;
            Jobs[id!] = job;
            return InstanceIpcEnvelope.Response(request, new { status = "accepted" });
        }
    }

    private static async Task<bool> RunAsync(Preparation job, string id, Guid handle, long stop, bool change,
        string? account, string? password, CancellationToken token)
    {
        var descriptor = new JobDescriptor(JobKind.Prerequisite, "传三账号准备", JobSource.Ext, JobId: handle,
            ExpectedStopVersion: stop, RequestOperation: Operation, RequestFingerprint: job.Fingerprint,
            IdempotencyKey: "chuansan/account/" + id, RetainUntilAcknowledged: true);
        using var scope = ExecutionScope.Start(descriptor);
        using var cancel = token.Register(scope.Cancel);
        var context = CancellationContext.Instance;
        context.Set();
        var result = TaskRunResult.Failed;
        try
        {
            token.ThrowIfCancellationRequested();
            scope.ThrowIfStopped();
            if (await ScriptService.StartGameTask(waitForMainUi: false) != TaskRunResult.Ran)
                throw new InvalidOperationException("游戏启动未就绪");
            result = await Task.Run(() => new TaskRunner().RunCurrentAsync(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Token, context.Token);
                var login = new ChuanSanAccountSwitch();
                job.Uid = await login.RunAsync(account, password, change, linked.Token);
                job.Nickname = login.Nickname;
            }, resetCancellationContext: false, soloTaskName: descriptor.Name, job: descriptor));
            if (result != TaskRunResult.Ran) job.Uid = null;
            return result is TaskRunResult.Cancelled or TaskRunResult.Preempted;
        }
        catch (OperationCanceledException) { job.Uid = null; job.Error = "账号准备已取消"; return true; }
        catch (Exception ex) { job.Uid = null; job.Error = ex.Message; throw; }
        finally
        {
            if (!context.IsDisposed) context.Clear();
            scope.Observe(result);
        }
    }
}
