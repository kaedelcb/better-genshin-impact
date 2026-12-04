using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    internal const string StartupBgiCatalogReceiptPrefix = "startup-bgi-catalog-";
    private const string WebStartupBgiCatalogReceiptPrefix = StartupBgiCatalogReceiptPrefix + "web-";

    private static bool IsStartupBgiCatalogOperation(string operation) => operation is
        "startup.bgiCatalog.get" or "startup.bgiCatalog.connect" or "startup.bgiCatalog.cancel";

    private static bool IsStartupBgiCatalogReceipt(string? id)
        => id?.StartsWith(StartupBgiCatalogReceiptPrefix, StringComparison.Ordinal) == true;

    private static bool OwnsStartupBgiCatalogReceipt(string id, WebRoomRequestContext? owner)
        => WebRoomPrefixes.Owns(id, owner?.Prefixes.StartupBgiCatalog ?? StartupBgiCatalogReceiptPrefix);

    private Func<bool> CaptureStartupBgiCatalogOrigin(Func<bool>? stillAuthorized)
    {
        var config = _config;
        var context = CurrentControlContext();
        var path = config?.BgiPath;
        var monitor = _processMonitor;
        return () => !_disposing && IsExecutorMode && config is not null && ReferenceEquals(config, _config)
            && context == CurrentControlContext() && path == config.BgiPath && ReferenceEquals(monitor, _processMonitor)
            && stillAuthorized?.Invoke() != false;
    }

    /// <summary>
    /// 普通读取只取当前已连接 BGI 的名称和本机已保存计划；仅显式按钮可通过共享确保门正常启动 BGI。
    /// 两种读取都不指定目标、不描述单个任务、不停止现有进程或发送任务执行请求。
    /// </summary>
    internal Task<CompletionTargetCatalog> LoadStartupBgiCatalogAsync(bool explicitStart, CancellationToken ct,
        Func<bool>? stillAuthorized = null)
        => LoadStartupBgiCatalogCoreAsync(explicitStart, ct, CaptureStartupBgiCatalogOrigin(stillAuthorized));

    private async Task<CompletionTargetCatalog> LoadStartupBgiCatalogCoreAsync(bool explicitStart, CancellationToken ct,
        Func<bool> originalOrigin)
    {
        void RequireOriginalOrigin()
        {
            ct.ThrowIfCancellationRequested();
            if (!originalOrigin())
                throw new OperationCanceledException("原执行端身份、BGI 路径或目录读取授权已变化。");
        }

        RequireOriginalOrigin();
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null) return new([], null, "房间正在切换，未读取目录。");
        if (!TryEnterConfigTransferOperation(explicitStart ? "start_bgi" : "startup.bgiCatalog.get", out var transferOperation))
            return new([], null, ConfigTransferBlockedMessage);
        using var operation = transferOperation;

        RequireOriginalOrigin();
        CompletionTargetCatalog catalog;
        if (explicitStart)
            catalog = await RefreshCompletionCatalogCoreAsync("group", "", "", ct, stillAuthorized: originalOrigin);
        else
        {
            // 普通读取不调用确保或主动连接，只消费当前已绑定的实时通道。
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // 同机远程中心的默认等待为 12 秒，保存计划的回退读取也须留有时间。
            budget.CancelAfter(TimeSpan.FromSeconds(10));
            try { catalog = await GetCompletionTargetCatalogService().RefreshAsync("group", "", "", budget.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { catalog = new([], null, "实时任务名称目录不可用或读取超时，请重试。"); }
        }
        RequireOriginalOrigin();
        // Name-only 读取传入空目标名。两个实时名称列表已经完整返回时，原完成动作的
        // “请选择执行目标”不是目录错误；合法的两个空列表也表示读取已确认。
        if (catalog.ConfigGroups is not null && catalog.OneClickConfigs is not null)
            return catalog with { Error = null };

        // 确保失败（或只读超时）可能未触达目录提供者。独立读取已保存的计划，不再请求 BGI。
        if (catalog.Workflows.Count == 0)
        {
            var saved = await GetCompletionTargetCatalogService().LoadAsync("workflow", "", "", ct);
            RequireOriginalOrigin();
            catalog = catalog with { Workflows = saved.Workflows };
        }
        return catalog with { ConfigGroups = null, OneClickConfigs = null,
            Error = catalog.Error ?? "执行端 BGI 实时任务名称目录未就绪。" };
    }

    private async Task<RemoteCenterReply> ExecuteStartupBgiCatalogRemoteOperationAsync(string requestId, string fingerprint,
        RemoteCenterRequest request, WebRoomRequestContext? owner)
    {
        var originalOrigin = CaptureStartupBgiCatalogOrigin(owner?.StillAuthorized);
        if (!originalOrigin() || _config is not { } config || request.TargetInstanceId != config.ClientInstanceId)
            return RemoteCenterReply.Rejected("原执行端身份或网页授权已变化，未执行目录请求");
        var uid = config.PlayerUid;

        async Task<RemoteCenterReply> ReadAsync(bool explicitStart, CancellationToken ct)
        {
            try
            {
                var catalog = await LoadStartupBgiCatalogCoreAsync(explicitStart, ct, originalOrigin);
                ct.ThrowIfCancellationRequested();
                if (!originalOrigin()) return RemoteCenterReply.Rejected("原执行端身份或网页授权已变化，未采用目录");
                // 这里的 ok 表示目录快照已返回；BGI 是否可用由两个名称列表和 Error 表达。
                return RemoteCenterReply.Ok(catalog, message: catalog.Error ?? "已读取执行端 BGI 任务名称及计划表目录");
            }
            catch (OperationCanceledException ex)
            { return RemoteCenterReply.Rejected("任务目录读取已取消：" + ex.Message); }
        }

        switch (request.Operation)
        {
            case "startup.bgiCatalog.get":
                return await ReadAsync(false, CancellationToken.None);
            case "startup.bgiCatalog.connect":
            {
                if (!OwnsStartupBgiCatalogReceipt(requestId, owner))
                    return RemoteCenterReply.Rejected("无效的启动 BGI 目录操作编号");
                // 从受理写盘之前监听全停止；不能在写入回执期间漏掉停止，再利用原请求拉起 BGI。
                var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(180));
                void StopRefresh() => TryCancelCompletionCatalogRefresh(cancellation);
                void ReleaseRefresh()
                {
                    StopAllAutomationRequested -= StopRefresh;
                    cancellation.Dispose();
                }
                StopAllAutomationRequested += StopRefresh;
                RemoteCenterReply accepted;
                try
                {
                    if (_localResetGate.CurrentCount == 0 || Volatile.Read(ref _ordinaryStopInProgress) > 0)
                        StopRefresh();
                    accepted = BeginOperationReceipt(requestId, fingerprint);
                }
                catch
                {
                    ReleaseRefresh();
                    throw;
                }
                _ = CompleteCenterOperationAsync(requestId, async () =>
                {
                    try
                    {
                        var key = (uid, requestId);
                        if (!TryRegisterCatalogRefresh(key, cancellation))
                            return RemoteCenterReply.Rejected("同一启动 BGI 目录刷新正在执行");
                        try { return await ReadAsync(true, cancellation.Token); }
                        finally { _completionCatalogRefreshes.TryRemove(key, out _); }
                    }
                    finally { ReleaseRefresh(); }
                });
                return accepted;
            }
            case "startup.bgiCatalog.cancel":
            {
                var id = Decode<string>(request.PayloadJson);
                if (!OwnsStartupBgiCatalogReceipt(id, owner))
                    return RemoteCenterReply.Rejected("该目录操作编号不属于原请求来源");
                CancelCatalogRefresh(uid, id);
                return RemoteCenterReply.Ok(message: "已请求取消启动 BGI 目录刷新");
            }
            default:
                return RemoteCenterReply.Rejected("不支持的启动 BGI 目录操作");
        }
    }
}
