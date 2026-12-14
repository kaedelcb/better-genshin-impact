using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>团购游戏执行与本机助手之间的状态交换，沿用已认证的本机 ext 会话。</summary>
internal sealed class ArtifactsGroupPurchasingIpc : IArtifactsGroupPurchasingChannel
{
    internal const string SoloOperation = "ext.artifactsGroupPurchasing.solo";
    private static readonly object Sync = new();
    private static ArtifactsGroupPurchasingIpc? _current;
    private readonly ArtifactsGroupPurchasingContext _context;
    private readonly string? _jobKey;
    private readonly List<(long Sequence, ArtifactsGroupPurchasingReport Report)> _reports = [];
    private long _sequence;
    private ArtifactsGroupPurchasingReport? _lastReport;
    private ArtifactsGroupPurchasingSnapshot? _snapshot;
    private DateTime _snapshotAtUtc;

    private ArtifactsGroupPurchasingIpc(ArtifactsGroupPurchasingContext context, string? jobKey)
    {
        _context = context;
        _jobKey = jobKey;
    }

    internal static IDisposable? Enter(InstanceIpcEnvelope? request)
    {
        var context = request?.Data?["artifactsGroupPurchasing"]?.ToObject<ArtifactsGroupPurchasingContext>();
        if (context == null) return null;
        var channel = new ArtifactsGroupPurchasingIpc(context, InstanceIpcProtocol.GetStringOrNull(request?.Data, "idempotencyKey"));
        lock (Sync) _current = channel;
        return new ArtifactsGroupPurchasingScope(context, channel);
    }

    public Task<ArtifactsGroupPurchasingSnapshot?> ReadAsync(ArtifactsGroupPurchasingContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Sync) return Task.FromResult(DateTime.UtcNow - _snapshotAtUtc <= TimeSpan.FromSeconds(20) ? _snapshot : null);
    }

    public Task ReportAsync(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingReport report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Sync)
        {
            if (_lastReport != report)
            {
                _lastReport = report;
                _reports.Add((++_sequence, report));
            }
        }
        return Task.CompletedTask;
    }

    internal static InstanceIpcEnvelope Exchange(InstanceIpcEnvelope request)
    {
        lock (Sync)
        {
            var channel = _current;
            var roundId = request.Data?["roundId"]?.Value<string>();
            var jobKey = InstanceIpcProtocol.GetStringOrNull(request.Data, "idempotencyKey");
            if (channel == null || channel._context.RoundId != roundId || jobKey != null && channel._jobKey != jobKey)
                return InstanceIpcEnvelope.Response(request, new { active = false });
            var acknowledged = request.Data?["acknowledged"]?.Value<long>() ?? 0;
            channel._reports.RemoveAll(item => item.Sequence <= acknowledged);
            if (request.Data?["snapshot"] is JObject snapshot)
            {
                channel._snapshot = snapshot.ToObject<ArtifactsGroupPurchasingSnapshot>();
                channel._snapshotAtUtc = DateTime.UtcNow;
            }
            return InstanceIpcEnvelope.Response(request, new
            {
                active = true,
                reports = channel._reports.Select(item => new { sequence = item.Sequence, report = item.Report }).ToArray()
            });
        }
    }

    internal static InstanceIpcEnvelope BulkRoute(InstanceIpcEnvelope request) => InstanceIpcEnvelope.Response(request,
        new { route = ArtifactBulkEndingRoute.ReadToday(request.Data?["uid"]?.Value<string>()) });

    internal static async Task<InstanceIpcEnvelope> SoloAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        var solo = await ArtifactsGroupPurchasingGame.ObserveSoloAsync(ct).ConfigureAwait(false);
        // 含云游戏、改名进程；已有明确绑定时不能只靠助手的 exe 名单判断游戏已退出。
        var liveGameWindow = GameTask.TaskContext.Instance().Runtime?.Window.IsAlive == true;
        return InstanceIpcEnvelope.Response(request, new JObject
        {
            ["solo"] = solo is { } value ? new JValue(value) : JValue.CreateNull(),
            ["liveGameWindow"] = liveGameWindow
        });
    }
}
