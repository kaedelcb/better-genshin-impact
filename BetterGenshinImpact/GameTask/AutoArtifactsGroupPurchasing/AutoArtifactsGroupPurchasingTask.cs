using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.OneDragon;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

/// <summary>配置组中的原生狗粮团购任务，同一入口执行助手分派的主号/占位分支。</summary>
public sealed class AutoArtifactsGroupPurchasingTask(PathingPartyConfig? partyConfig = null,
    Dictionary<string, object?>? settings = null) : ISoloTask
{
    public const string TaskName = "狗粮团购";
    internal static string AssetsDirectory => Path.Combine(Global.UserRoot, "JsScript", "ArtifactsGroupPurchasing", "assets");
    private readonly ArtifactsGroupPurchasingSettings _settings = ArtifactsGroupPurchasingSettings.Read(settings);
    public string Name => TaskName;
    public static List<SoloTaskSettingItem> GetSettingDefinitions() => ArtifactsGroupPurchasingSettings.Definitions();

    public async Task Start(CancellationToken ct)
    {
        var scope = ArtifactsGroupPurchasingScope.Current
            ?? throw new InvalidOperationException("狗粮团购需要助手分派本轮主号和占位小号，请从团购房间上线并开始");
        var context = scope.Context;
        if (string.IsNullOrWhiteSpace(context.RoundId) || string.IsNullOrWhiteSpace(context.LocalUid)
            || string.IsNullOrWhiteSpace(context.HostUid) || context.MemberNames.Count != 4
            || !context.MemberNames.ContainsKey(context.LocalUid) || !context.MemberNames.ContainsKey(context.HostUid))
            throw new InvalidOperationException("狗粮团购未收到本轮四个实际账号的角色上下文");

        var resources = new ArtifactsGroupPurchasingRoutes(AssetsDirectory);
        ArtifactsGroupPurchasingReport result;
        ArtifactsGroupPurchasingRunner? runner = null;
        var purchase = ExecutionScope.Current?.Purchase;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (purchase != null) await purchase.WaitForInputAsync(ct);
            // 配置组前置普通项目结束后，再复验本机当前账号并进入实际团购节点。
            using var inputScope = PurchaseInput.Begin(ct);
            await ExpectedUidGate.VerifyOrThrowAsync(context.LocalUid, ct);
            scope.Preparing = false;
            Logger.LogInformation("[狗粮团购] 开始当前轮 {Round} 的{Role}任务，外部资源 {Path}",
                context.RoundId, context.IsHost ? "主号" : "占位", resources.AssetsDirectory);
            using var game = new ArtifactsGroupPurchasingGame(context, resources, partyConfig, _settings.Pickup);
            runner = new ArtifactsGroupPurchasingRunner(context, scope.Channel, resources, _settings, game, Logger);
            result = await runner.RunAsync(ct);
            purchase?.CheckWindow();
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            // 游戏退出也会取消叶子令牌。恢复交回同一派工，不能按人工撤销上报或在本节点自行重开配置组。
            var stopped = purchase?.Stopped ?? ct.IsCancellationRequested;
            var lost = ex is PurchaseEnvironmentLostException || purchase?.EnvironmentLost == true;
            var interrupted = InterruptedReport(stopped, lost, ex.Message, runner?.Visit ?? 0);
            await ReportTerminalAsync(scope, interrupted);
            if (stopped) throw new OperationCanceledException(interrupted.Reason, ex, ct);
            if (lost) throw new PurchaseEnvironmentLostException();
            if (ex is OperationCanceledException) throw new ArtifactsGroupPurchasingIncompleteException(interrupted.Reason!);
            throw;
        }
        await ReportTerminalAsync(scope, result);
        if (ShouldAbortAfterTerminalReport(result.Phase))
            throw new ArtifactsGroupPurchasingIncompleteException(result.Reason ?? "本轮狗粮团购执行失败");
        Logger.LogInformation(result.Phase == ArtifactsGroupPurchasingPhase.Partial
            ? "[狗粮团购] 当前轮{Role}已完成，存在部分未确认路线：{Reason}"
            : "[狗粮团购] 当前轮{Role}原生流程已完成",
            context.IsHost ? "主号" : "占位", result.Reason ?? "");
    }

    internal static bool ShouldAbortAfterTerminalReport(ArtifactsGroupPurchasingPhase phase)
        => phase == ArtifactsGroupPurchasingPhase.Failed;

    internal static ArtifactsGroupPurchasingReport InterruptedReport(bool stopped, bool environmentLost, string reason, long visit)
        => stopped ? new(ArtifactsGroupPurchasingPhase.Cancelled, Reason: "当前作业已停止或让位", Visit: visit)
            : environmentLost ? new(ArtifactsGroupPurchasingPhase.Recovering, Reason: "原游戏窗口已失效，等待按原轮进度恢复", Visit: visit)
            : new(ArtifactsGroupPurchasingPhase.Failed, Reason: reason, Visit: visit);

    // 报告是现有本机协调入口的终态记录，不用于再触发游戏动作；原取消/异常不得被报告异常覆盖。
    private static async Task ReportTerminalAsync(ArtifactsGroupPurchasingScope scope, ArtifactsGroupPurchasingReport report)
    {
        try { await scope.Channel.ReportAsync(scope.Context, report, CancellationToken.None); }
        catch (Exception ex) { Logger.LogWarning(ex, "[狗粮团购] 本轮终态回报失败：{Phase} {Reason}", report.Phase, report.Reason); }
    }
}
