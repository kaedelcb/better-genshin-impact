using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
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
        try
        {
            ct.ThrowIfCancellationRequested();
            // 配置组前置普通项目结束后，再复验本机当前账号并进入实际团购节点。
            using var inputScope = InputHub.BeginOperation(ct);
            await ExpectedUidGate.VerifyOrThrowAsync(context.LocalUid, ct);
            scope.Preparing = false;
            Logger.LogInformation("[狗粮团购] 开始当前轮 {Round} 的{Role}任务，外部资源 {Path}",
                context.RoundId, context.IsHost ? "主号" : "占位", resources.AssetsDirectory);
            using var game = new ArtifactsGroupPurchasingGame(context, resources, partyConfig, _settings.Pickup);
            result = await new ArtifactsGroupPurchasingRunner(context, scope.Channel, resources, _settings, game, Logger).RunAsync(ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is OperationCanceledException || ct.IsCancellationRequested)
        {
            // 取消后只通知本机协调状态；绝不再登录、传送、退队或自动复活旧任务。
            await ReportTerminalAsync(scope, new(ArtifactsGroupPurchasingPhase.Cancelled, Reason: "人工停止或当前作业已取消"));
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            await ReportTerminalAsync(scope, new(ArtifactsGroupPurchasingPhase.Failed, Reason: ex.Message));
            throw;
        }
        await ReportTerminalAsync(scope, result);
        if (result.Phase != ArtifactsGroupPurchasingPhase.Completed)
            throw new ArtifactsGroupPurchasingIncompleteException(result.Reason ?? "本轮狗粮团购未完整执行");
        Logger.LogInformation("[狗粮团购] 当前轮{Role}原生流程已完成", context.IsHost ? "主号" : "占位");
    }

    // 报告是现有本机协调入口的终态记录，不用于再触发游戏动作；原取消/异常不得被报告异常覆盖。
    private static async Task ReportTerminalAsync(ArtifactsGroupPurchasingScope scope, ArtifactsGroupPurchasingReport report)
    {
        try { await scope.Channel.ReportAsync(scope.Context, report, CancellationToken.None); }
        catch (Exception ex) { Logger.LogWarning(ex, "[狗粮团购] 本轮终态回报失败：{Phase} {Reason}", report.Phase, report.Reason); }
    }
}
