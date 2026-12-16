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
        if (string.IsNullOrWhiteSpace(expectedUid)) return;
        // 配置组入口与原生节点共用此闸门。只在当前团购作业内等原窗口取得焦点，不重新派发配置组。
        if (ArtifactsGroupPurchasingScope.Current is { } round)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(expectedUid.Trim(), round.Context.LocalUid?.Trim(), StringComparison.Ordinal))
                throw new AccountMismatchException("本轮团购账号与作业期望 UID 不符");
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
                if (!ReferenceEquals(ArtifactsGroupPurchasingScope.Current, round)
                    || !ReferenceEquals(runtime, TaskContext.Instance().Runtime) || runtime.StopRequested
                    || !runtime.Window.IsAlive || runtime.Window.Handle != handle || TaskContext.Instance().GameHandle != handle)
                    throw new OperationCanceledException("团购轮次或原游戏窗口已失效，停止 UID 校验", token);
            }

            EnsureCurrent();
            var handoff = round.Preparing && runtime.Window.RequiresForeground
                && TaskContext.Instance().Config.OtherConfig.RestoreFocusOnLostEnabled;
            var account = new OneDragonAccountCapability();
            OneDragonAccountCapability.UidVerifyResult verified;
            do
            {
                if (handoff) await PurchaseForeground.PrepareAsync(round, runtime, token);
                EnsureCurrent();
                verified = await account.VerifyAccountUidStrictAsync(expectedUid, token, EnsureCurrent);
                EnsureCurrent();
                // 仅在明确未发出任何游戏输入时重试。已点击后读不到 UID 或账号不符不能重放。
            } while (handoff && verified.Status == OneDragonAccountCapability.UidVerifyStatus.PreparationNotStarted);
            RequireGroupUidMatch(verified);
            return;
        }
        var result = await new OneDragonAccountCapability().VerifyUidStrictAsync(expectedUid, ct);
        if (!result.Matched)
            throw new AccountMismatchException(result.Reason ?? "当前账号 UID 与期望不符");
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
