using System;
using System.IO;
using System.Threading;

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
