using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.Service.Execution;

namespace BetterGenshinImpact.Service.OneDragon;

/// <summary>
/// R4.6 E2-9 期望 UID 闸门：在执行权已取得（ExecutionScope 已建立）、首个资源副作用之前复验当前账号。
/// 不符即抛 <see cref="AccountMismatchException"/>（作业终态 account_mismatch）；expectedUid 为空 = 不校验。
/// 诚实边界：闸门覆盖受协调入口（ext/恢复/页面启动的描述符路径），直接人工操作游戏不在保护边界内。
/// </summary>
internal static class ExpectedUidGate
{
    public static async Task VerifyOrThrowAsync(string? expectedUid, CancellationToken ct)
    {
        // 配置组入口与原生节点共用此闸门。只在当前团购作业内等原窗口取得焦点，不重新派发配置组。
        if (ArtifactsGroupPurchasingScope.Current is { } round)
        {
            ct.ThrowIfCancellationRequested();
            expectedUid = PurchaseUid(round.Context, expectedUid);
            var owner = ExecutionScope.Current;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, owner?.Token ?? default);
            var token = lifetime.Token;
            using var input = InputHub.BeginOperation(token);
            var runtime = TaskContext.Instance().Runtime;
            var handle = TaskContext.Instance().GameHandle;
            if (runtime is null || handle == IntPtr.Zero || !runtime.Window.IsAlive)
                throw new PrerequisiteFailedException(JobErrorCodes.AccountPreparationNotStarted, "尚未绑定可用游戏窗口，未执行 UID 点击");
            void EnsureCurrent()
            {
                token.ThrowIfCancellationRequested();
                owner?.ThrowIfStopped();
                owner?.Purchase?.CheckWindow();
                if (owner?.Purchase?.Progress.Paused == true) throw new PauseDuringUidReadException();
                if (!ReferenceEquals(ArtifactsGroupPurchasingScope.Current, round) || runtime.StopRequested)
                    throw new OperationCanceledException("团购轮次已变更或原游戏已被停止，停止 UID 校验", token);
                if (!ReferenceEquals(runtime, TaskContext.Instance().Runtime) || !runtime.Window.IsAlive
                    || runtime.Window.Handle != handle || TaskContext.Instance().GameHandle != handle)
                    throw new PurchaseEnvironmentLostException();
            }

            var handoff = round.Preparing && runtime.Window.RequiresForeground
                && TaskContext.Instance().Config.OtherConfig.RestoreFocusOnLostEnabled;
            var account = new OneDragonAccountCapability();
            await VerifyPurchaseAsync(async () =>
            {
                if (owner?.Purchase is { } purchase) await purchase.WaitForInputAsync(token);
                EnsureCurrent();
                if (handoff) await PurchaseForeground.PrepareAsync(round, runtime, token);
                EnsureCurrent();
                var verified = await account.VerifyAccountUidStrictAsync(expectedUid, token, EnsureCurrent);
                token.ThrowIfCancellationRequested();
                if (verified.Status == OneDragonAccountCapability.UidVerifyStatus.Mismatch) RequireGroupUidMatch(verified);
                EnsureCurrent();
                return verified;
            }, handoff, token);
            return;
        }
        if (string.IsNullOrWhiteSpace(expectedUid)) return;
        var result = await new OneDragonAccountCapability().VerifyUidStrictAsync(expectedUid, ct);
        if (!result.Matched)
            throw new AccountMismatchException(result.Reason ?? "当前账号 UID 与期望不符");
    }

    internal static async Task RunPurchaseGroupAsync(ArtifactsGroupPurchasingContext context, string? expectedUid,
        CancellationToken token, Func<Task> run, Func<string?, CancellationToken, Task>? verify = null)
    {
        token.ThrowIfCancellationRequested();
        var uid = PurchaseUid(context, expectedUid);
        verify ??= VerifyOrThrowAsync;
        await verify(uid, token);
        token.ThrowIfCancellationRequested();
        await run();
    }

    internal static string PurchaseUid(ArtifactsGroupPurchasingContext context, string? expected)
    {
        var uid = context.LocalUid?.Trim();
        if (string.IsNullOrWhiteSpace(uid) || expected != null && expected.Trim() != uid)
            throw new AccountMismatchException("本轮团购账号与作业期望 UID 不符");
        return uid;
    }

    private sealed class PauseDuringUidReadException : Exception { }

    internal static async Task VerifyPurchaseAsync(Func<Task<OneDragonAccountCapability.UidVerifyResult>> read,
        bool handoff, CancellationToken token, Func<int, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        var readFailures = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            OneDragonAccountCapability.UidVerifyResult verified;
            try { verified = await read(); }
            catch (PauseDuringUidReadException) { continue; } // 继续后从新画面重新读取，丢弃暂停前的菜单坐标。
            token.ThrowIfCancellationRequested();
            if (handoff && verified.Status == OneDragonAccountCapability.UidVerifyStatus.PreparationNotStarted) continue;
            // UID 只读，允许回到主界面后重新观察。明确错号时绝不尝试切号或继续组内项目。
            if (verified.Status == OneDragonAccountCapability.UidVerifyStatus.ReadFailed && ++readFailures < 3)
            {
                await delay(500, token);
                continue;
            }
            RequireGroupUidMatch(verified);
            return;
        }
    }

    internal static void RequireGroupUidMatch(OneDragonAccountCapability.UidVerifyResult result)
    {
        if (result.Matched) return;
        if (result.Status == OneDragonAccountCapability.UidVerifyStatus.PreparationNotStarted)
            throw new PrerequisiteFailedException(JobErrorCodes.AccountPreparationNotStarted, result.Reason ?? "尚未取得游戏焦点");
        if (result.Status == OneDragonAccountCapability.UidVerifyStatus.ReadFailed)
            throw new PrerequisiteFailedException(JobErrorCodes.PrerequisiteOutcomeUnknown, result.Reason ?? "未能确认当前账号 UID");
        throw new AccountMismatchException(result.Reason ?? "当前账号 UID 与期望不符");
    }
}
