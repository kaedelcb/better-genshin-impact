using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

/// <summary>由助手为当前配置组作业分派的轮次身份。昵称用于游戏内组队核对，不是本机角色设置。</summary>
public sealed record ArtifactsGroupPurchasingContext(string RoundId, string LocalUid, string HostUid,
    IReadOnlyDictionary<string, string> MemberNames, bool ShortRouteMode = false)
{
    public bool IsHost => string.Equals(LocalUid, HostUid, StringComparison.Ordinal);
    public string? ExecutionRegistration { get; init; }
}

public enum ArtifactsGroupPurchasingPhase
{
    HostReady,
    Joining,
    Positioning,
    Positioned,
    Recovering,
    LeftWorld,
    Collecting,
    RouteStarted,
    RouteCompleted,
    ReleaseRequested,
    Releasing,
    Released,
    IndependentCleanup,
    Completed,
    Partial,
    Failed,
    Cancelled
}

/// <summary>Seat 记录本轮初次实测席位，退队后 HUD 编号变化不会改变区域归属。HandoffComplete 由服务器确认该区域已完成交接。</summary>
public sealed record ArtifactsGroupPurchasingMember(string Uid, int Seat, ArtifactsGroupPurchasingPhase Phase,
    bool WasPositioned = false, bool RegionInvalid = false, bool ReleaseRequested = false, bool Released = false,
    bool HandoffComplete = false, long Visit = 0, long ObservationId = 0, DateTime? PositionedAtUtc = null,
    bool ExitPending = false);

/// <summary>
/// 当前轮真实事实。通信暂不可用时 ReadAsync 返回 null，不得把掉线当作 LeftWorld 或 Released。
/// 路线 ID 是相对于 assets/ArtifactsPath 的路径（使用 /）；已完成与中断结果未知的路线随轮次接续。
/// </summary>
public sealed record ArtifactsGroupPurchasingSnapshot(bool HostReady, IReadOnlyList<ArtifactsGroupPurchasingMember> Members,
    bool CollectionTimedOut = false, IReadOnlyList<string>? CompletedRoutes = null, IReadOnlyList<string>? UnconfirmedRoutes = null, DateTime? ServerTimeUtc = null);

// 时间界限由同轮服务端快照和本机经过时长推导；不比较两台游戏机的系统时间。
public sealed record ArtifactsGroupPurchasingReport(ArtifactsGroupPurchasingPhase Phase, int Seat = 0,
    string? MemberUid = null, string? Route = null, string? Reason = null, long Visit = 0, long ObservationId = 0,
    DateTime? ObservedAfterUtc = null, DateTime? ObservedByUtc = null);

/// <summary>
/// 本机助手 IPC 适配点。每次读取/回报只归属当前作业的轮次和 UID。
/// ReadAsync 提供最新确认事实；无法确认时返回 null 或相应成员的恢复中状态。
/// ReportAsync 是本机发布入口，由适配器负责通信恢复和回报去重，不在游戏任务中另建连接。
/// ReleaseRequested 的 MemberUid 是具体小号；Released 仅证明游戏已退出，执行槽释放由现有作业终态确认。
/// </summary>
public interface IArtifactsGroupPurchasingChannel
{
    Task<ArtifactsGroupPurchasingSnapshot?> ReadAsync(ArtifactsGroupPurchasingContext context, CancellationToken ct);
    Task ReportAsync(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingReport report, CancellationToken ct);

    // 异步通道须等原作业确认。站位需读回本次观察，已完成的采集段返回 false。
    async Task<bool> CheckpointAsync(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingReport report, CancellationToken ct)
    {
        await ReportAsync(context, report, ct);
        return true;
    }
}

/// <summary>随现有配置组执行链流动，各轮之间不使用进程全局角色开关。</summary>
public sealed class ArtifactsGroupPurchasingScope : IDisposable
{
    private static readonly AsyncLocal<ArtifactsGroupPurchasingScope?> Ambient = new();
    private readonly ArtifactsGroupPurchasingScope? _previous;

    public ArtifactsGroupPurchasingScope(ArtifactsGroupPurchasingContext context, IArtifactsGroupPurchasingChannel channel)
    {
        Context = context;
        Channel = channel;
        _previous = Ambient.Value;
        Ambient.Value = this;
    }

    public ArtifactsGroupPurchasingContext Context { get; }
    public IArtifactsGroupPurchasingChannel Channel { get; }
    public static ArtifactsGroupPurchasingScope? Current => Ambient.Value;
    internal bool Preparing { get; set; } = true;

    public void Dispose()
    {
        if (ReferenceEquals(Ambient.Value, this)) Ambient.Value = _previous;
    }
}

/// <summary>业务未完整采集，配置组不能将其记作成功；助手仍可按真实轮次结清执行后动作。</summary>
public sealed class ArtifactsGroupPurchasingIncompleteException(string message) : InvalidOperationException(message);
