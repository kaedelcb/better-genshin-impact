using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Execution;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

/// <summary>供 IPC 读取的当前本机原生团购线路。只用于显示，不参与执行或路线续接。</summary>
internal sealed class ArtifactsGroupPurchasingRouteProgress : IDisposable
{
    private static ArtifactsGroupPurchasingRouteProgress? _active;
    private readonly string _name;
    private readonly CancellationToken _cancellation;

    private ArtifactsGroupPurchasingRouteProgress(string name, CancellationToken cancellation)
    {
        _name = name;
        _cancellation = cancellation;
    }

    internal static string? Current => Volatile.Read(ref _active) is { } route && !route._cancellation.IsCancellationRequested
        ? route._name : null;

    internal static ArtifactsGroupPurchasingRouteProgress Begin(string path, CancellationToken cancellation)
    {
        var route = new ArtifactsGroupPurchasingRouteProgress(Path.GetFileNameWithoutExtension(path), cancellation);
        Volatile.Write(ref _active, route);
        return route;
    }

    // 退出较晚的旧路线不能清除新路线。
    public void Dispose() => Interlocked.CompareExchange(ref _active, null, this);
}

/// <summary>同轮沿用服务端的已完成、未确认两份清单。竖线不可能是 Windows 文件名的一部分。</summary>
internal sealed class ArtifactsGroupPurchasingSegments(string fileId, HashSet<string> completed, HashSet<string> unconfirmed,
    ArtifactsGroupPurchasingContext context, IArtifactsGroupPurchasingChannel channel, Func<CancellationToken, Task> delay,
    PurchaseGroupProgress? local = null)
{
    internal Task<ArtifactsGroupPurchasingRouteResult> RunFileAsync(
        Func<CancellationToken, Task<ArtifactsGroupPurchasingRouteResult>> run, CancellationToken ct)
        => RetryBeforeEffectAsync(fileId, run, ct);

    internal async Task<ArtifactsGroupPurchasingRouteResult> RunSegmentAsync(int number,
        Func<CancellationToken, Task<ArtifactsGroupPurchasingRouteResult>> run, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id = $"{fileId}|第{number}段";
        if (completed.Contains(id)) return new(true);
        // 复用本次派工的组进度。断线期间仍可推进独立段，写盘暂不可用时改等原作业的远端确认。
        var key = "native/" + id;
        var saved = false;
        var finished = false;
        if (local != null)
        {
            try
            {
                saved = local.TryBegin(key, out finished);
                if (!saved && !finished && unconfirmed.Add(id))
                    await channel.ReportAsync(context, new(ArtifactsGroupPurchasingPhase.RouteStarted, Route: id), ct);
            }
            catch (IOException ex) { System.Diagnostics.Trace.WriteLine("[狗粮团购] 等待服务端确认分段进度：" + ex.Message); }
        }
        if (!finished && unconfirmed.Contains(id)) return new(false, Reason: "前次采集效果未确认，跳过本段");
        if (!finished)
        {
            var start = new ArtifactsGroupPurchasingReport(ArtifactsGroupPurchasingPhase.RouteStarted, Route: id);
            if (saved) await channel.ReportAsync(context, start, ct);
            else if (!await channel.CheckpointAsync(context, start, ct))
            {
                completed.Add(id);
                local?.Complete(key);
                return new(true);
            }
            unconfirmed.Add(id);
            var result = await RetryBeforeEffectAsync(id, run, ct);
            if (!result.Completed) return result with { Retryable = false }; // 文件层不能重跑本段及其前序段。
            local?.Complete(key);
        }
        completed.Add(id);
        unconfirmed.Remove(id);
        await channel.ReportAsync(context, new(ArtifactsGroupPurchasingPhase.RouteCompleted, Route: id), ct);
        return new(true);
    }

    private async Task<ArtifactsGroupPurchasingRouteResult> RetryBeforeEffectAsync(string id,
        Func<CancellationToken, Task<ArtifactsGroupPurchasingRouteResult>> run, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (ExecutionScope.Current?.Purchase is { } purchase) await purchase.WaitForInputAsync(ct);
            var result = await run(ct);
            ct.ThrowIfCancellationRequested();
            if (result.Completed || !result.Retryable || !result.NoEffect) return result;
            if (attempt == 3) return result with { Retryable = false, Reason = $"已尝试 {attempt} 次，{result.Reason}" };
            await channel.ReportAsync(context, new(ArtifactsGroupPurchasingPhase.Recovering, Route: id,
                Reason: $"第 {attempt} 次未产生采集操作，准备重试：{result.Reason}"), ct);
            await delay(ct);
        }
    }
}

internal sealed class ArtifactsGroupPurchasingPickupObservation
{
    private int _consecutiveErrors;
    private int _attempts;
    public bool SentInteraction => _attempts != 0;
    public bool UnknownInteraction => _attempts > Interactions;
    public bool RepeatedErrors { get; private set; }
    public int Interactions { get; private set; }

    // 即使输入调用抛错也不能推断游戏未收到。只启动扫描、打开滚轮都不算已经调查。
    public void SendingInteraction() => _attempts++;
    public void Sent() => Interactions++;
    public void Scanned() => _consecutiveErrors = 0;
    public void FailedScan()
    {
        if (++_consecutiveErrors >= 3) RepeatedErrors = true;
    }
}
