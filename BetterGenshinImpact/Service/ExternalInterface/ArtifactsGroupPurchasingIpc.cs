using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.OneDragon;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>团购游戏执行与本机助手之间的状态交换，沿用已认证的本机 ext 会话。</summary>
internal sealed class ArtifactsGroupPurchasingIpc : IArtifactsGroupPurchasingChannel
{
    internal const string SoloOperation = "ext.artifactsGroupPurchasing.solo";
    internal const string ReleaseOperation = "ext.artifactsGroupPurchasing.releaseAfterManualAction";
    private static readonly object Sync = new();
    private static ArtifactsGroupPurchasingIpc? _current;
    private readonly ArtifactsGroupPurchasingContext _context;
    private readonly string? _jobKey;
    private readonly List<(long Sequence, ArtifactsGroupPurchasingReport Report, long QueuedAt)> _reports = [];
    private long _sequence;
    private long _acknowledged;
    private TaskCompletionSource? _confirmation;
    private ArtifactsGroupPurchasingReport? _lastReport;
    private ArtifactsGroupPurchasingSnapshot? _snapshot;
    private long _snapshotAt;
    private long _observationId;
    private (long QueuedAt, DateTime ServerTime)? _confirmed;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);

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
        lock (Sync)
        {
            _current?._confirmation?.TrySetResult();
            _current = channel;
        }
        return new ArtifactsGroupPurchasingScope(context, channel);
    }

    public Task<ArtifactsGroupPurchasingSnapshot?> ReadAsync(ArtifactsGroupPurchasingContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Sync)
        {
            RequireCurrent(context);
            var elapsed = Stopwatch.GetElapsedTime(_snapshotAt);
            var snapshot = elapsed <= Lifetime ? _snapshot : null;
            if (snapshot?.ServerTimeUtc is { } projected)
            {
                // 服务端发出快照一定早于本机收到它。原样重传不能重置该时基，也不能延长某一席的站位。
                var earliest = projected + elapsed;
                snapshot = snapshot with
                {
                    ServerTimeUtc = earliest,
                    Members = snapshot.Members.Select(m => m.Phase == ArtifactsGroupPurchasingPhase.Positioned
                        && m.PositionedAtUtc is { } at && earliest - at > Lifetime
                            ? m with { Phase = ArtifactsGroupPurchasingPhase.Recovering } : m).ToArray()
                };
            }
            return Task.FromResult(snapshot);
        }
    }

    private void RequireCurrent(ArtifactsGroupPurchasingContext context)
    {
        if (_current != this || _context != context)
            throw new OperationCanceledException("团购作业已经更换，停止原作业");
    }

    public Task ReportAsync(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingReport report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Sync)
        {
            RequireCurrent(context);
            if (_lastReport == report && report.Phase != ArtifactsGroupPurchasingPhase.Positioned) return Task.CompletedTask;
            EnqueueReport(report);
        }
        return Task.CompletedTask;
    }

    private (long Sequence, ArtifactsGroupPurchasingReport Report) EnqueueReport(ArtifactsGroupPurchasingReport report)
    {
        _lastReport = report;
        if (report.Phase == ArtifactsGroupPurchasingPhase.Positioned)
        {
            // 只在新复验入队时编号。断线期间仅合并同一次入世、同一席位连续的站位报告。
            if (_reports.Count > 0 && _reports[^1].Report is { Phase: ArtifactsGroupPurchasingPhase.Positioned } prior
                && prior.Visit == report.Visit && prior.Seat == report.Seat) _reports.RemoveAt(_reports.Count - 1);
            report = report with { ObservationId = ++_observationId };
        }
        else if (report.Phase == ArtifactsGroupPurchasingPhase.Collecting && report.MemberUid != null && _confirmed is { } sample)
        {
            // 上次本机入队一定早于该次服务端确认。因此确认时刻加上此后本机经过时长是到点上界。
            report = report with { ObservedByUtc = sample.ServerTime + Stopwatch.GetElapsedTime(sample.QueuedAt) };
        }
        _reports.Add((++_sequence, report, Stopwatch.GetTimestamp()));
        return (_sequence, report);
    }

    public async Task<bool> CheckpointAsync(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingReport report, CancellationToken ct)
    {
        long sequence;
        lock (Sync)
        {
            ct.ThrowIfCancellationRequested();
            RequireCurrent(context);
            (sequence, report) = EnqueueReport(report);
        }
        // 助手只在同轮同步确认后推进回执。站位开书和采集还需要核对服务端快照。
        while (true)
        {
            Task changed;
            lock (Sync)
            {
                ct.ThrowIfCancellationRequested();
                RequireCurrent(context);
                if (_acknowledged >= sequence)
                {
                    if (report.Phase == ArtifactsGroupPurchasingPhase.Positioned)
                    {
                        if (_snapshot?.Members.Any(member => member.Uid == context.LocalUid && member.Visit == report.Visit
                            && member.Seat == report.Seat && member.ObservationId == report.ObservationId) == true)
                            return true;
                    }
                    else if (report.Phase == ArtifactsGroupPurchasingPhase.RouteStarted)
                    {
                        // 本机保存失败时，通用回执不足以证明该段已登记，必须读回这条断点。
                        if (_snapshot?.CollectionTimedOut == true)
                            throw new ArtifactsGroupPurchasingIncompleteException("本轮已结束，未再启动采集");
                        if (_snapshot?.CompletedRoutes?.Contains(report.Route!, StringComparer.Ordinal) == true) return false;
                        if (_snapshot?.UnconfirmedRoutes?.Contains(report.Route!, StringComparer.Ordinal) == true) return true;
                        if (_snapshot != null)
                        {
                            // 同轮仍未查到，随下一次交换补交同一条断点，不发送游戏输入。
                            sequence = ++_sequence;
                            _reports.Add((sequence, report, Stopwatch.GetTimestamp()));
                        }
                    }
                    else return true;
                }
                changed = (_confirmation ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal static InstanceIpcEnvelope Exchange(InstanceIpcEnvelope request)
    {
        lock (Sync)
        {
            var channel = _current;
            var roundId = request.Data?["roundId"]?.Value<string>();
            var jobKey = InstanceIpcProtocol.GetStringOrNull(request.Data, "idempotencyKey");
            if (channel == null || channel._context.RoundId != roundId || channel._jobKey != jobKey)
                return InstanceIpcEnvelope.Response(request, new { active = false });
            var acknowledged = request.Data?["acknowledged"]?.Value<long>() ?? 0;
            // 助手重启可能只保留较低的确认序号，仍需接收同作业新查到的房间事实。已消费序号只增不减。
            if (acknowledged >= 0 && acknowledged <= channel._sequence)
            {
                if (request.Data?["snapshot"] is JObject snapshot && snapshot.ToObject<ArtifactsGroupPurchasingSnapshot>() is { } next
                    && (next.CollectionTimedOut || channel._snapshot?.CollectionTimedOut != true
                        && !(next.ServerTimeUtc < channel._snapshot?.ServerTimeUtc)))
                {
                    if (next.ServerTimeUtc == null || next.ServerTimeUtc != channel._snapshot?.ServerTimeUtc)
                        channel._snapshotAt = Stopwatch.GetTimestamp();
                    channel._snapshot = next;
                    var local = next.Members.FirstOrDefault(m => m.Uid == channel._context.LocalUid);
                    channel._observationId = Math.Max(channel._observationId, local?.ObservationId ?? 0);
                    if (acknowledged > channel._acknowledged && next.ServerTimeUtc is { } serverTime)
                    {
                        var index = channel._reports.FindLastIndex(item => item.Sequence <= acknowledged);
                        if (index >= 0) channel._confirmed = (channel._reports[index].QueuedAt, serverTime);
                    }
                }
                if (acknowledged > channel._acknowledged)
                {
                    channel._acknowledged = acknowledged;
                    channel._reports.RemoveAll(item => item.Sequence <= acknowledged);
                }
                channel._confirmation?.TrySetResult();
                channel._confirmation = null;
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

    internal static async Task<InstanceIpcEnvelope> ReleaseAfterManualActionAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        var uid = request.Data?["uid"]?.Value<string>();
        var epoch = JobRegistry.CurrentEpoch;
        if (string.IsNullOrEmpty(uid) || !uid.All(char.IsAsciiDigit)
            || request.Data?["bgiEpoch"]?["processId"]?.Value<int>() != epoch.ProcessId
            || request.Data?["bgiEpoch"]?["startTicksUtc"]?.Value<long>() != epoch.StartTicksUtc
            || request.Data?["expectedStopVersion"]?.Value<long>() is not { } stopVersion)
            return InstanceIpcEnvelope.Failure(request, "invalid_request", "占位退队的账号、执行进程或停止版本无效");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            const string name = "团购手动操作后退出占位";
            using var execution = ExecutionScope.Start(new(JobKind.Solo, name, JobSource.Ext, ExpectedStopVersion: stopVersion));
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(execution.Token, budget.Token);
            var token = lifetime.Token;
            var runtime = App.GetService<GameRuntimeService>();
            if (runtime is null || !await runtime.StartAsync(token).ConfigureAwait(false))
                return InstanceIpcEnvelope.Failure(request, "game_not_ready", "本机游戏画面尚未就绪，等待恢复后确认占位退队");

            var solo = false;
            var outcome = await new TaskRunner().RunThreadAsync(async () =>
            {
                await PurchaseInput.WaitForObservationAsync(() => PurchaseInput.Paused, token).ConfigureAwait(false);
                using var input = PurchaseInput.Begin(token);
                await ExpectedUidGate.VerifyOrThrowAsync(uid, token).ConfigureAwait(false);
                solo = await ArtifactsGroupPurchasingGame.ObserveSoloAsync(token).ConfigureAwait(false) == true;
                if (!solo)
                {
                    var party = AutoPartyTask.ForGroupPurchasing();
                    if (request.Data?["recoveryContext"] is JObject saved)
                    {
                        var previous = saved.ToObject<ArtifactsGroupPurchasingContext>();
                        if (previous == null || previous.IsHost || previous.LocalUid != uid || previous.MemberNames is not { Count: 4 }
                            || !previous.MemberNames.ContainsKey(previous.HostUid) || !previous.MemberNames.ContainsKey(uid)
                            || await party.VerifyGroupPurchasingHostAsync(previous.HostUid, previous.MemberNames, token).ConfigureAwait(false) != true)
                            return; // 不退出后来由用户加入的其他世界。
                    }
                    await party.LeaveWorldAsync(token, releasingPlaceholder: true).ConfigureAwait(false);
                    RunnerContext.Instance.ClearCombatScenes();
                    solo = await ArtifactsGroupPurchasingGame.ObserveSoloAsync(token).ConfigureAwait(false) == true;
                }
            }, soloTaskName: name).ConfigureAwait(false);
            return outcome == TaskRunResult.Ran && solo
                ? InstanceIpcEnvelope.Response(request, new { solo = true })
                : InstanceIpcEnvelope.Failure(request, "holder_release_pending", "尚未确认游戏已退回单人世界");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ExecutionScope.StopVersionNow != stopVersion
                ? InstanceIpcEnvelope.Failure(request, "manual_stop_fence", "占位退队已被更新的人工停止撤销")
                : InstanceIpcEnvelope.Failure(request, "holder_release_pending", "占位退队尚未确认，将继续核对");
        }
    }

    internal static async Task<InstanceIpcEnvelope> SoloAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        var solo = await ArtifactsGroupPurchasingGame.ObserveSoloAsync(ct).ConfigureAwait(false);
        // 含云游戏、改名进程；已有明确绑定时不能只靠助手的 exe 名单判断游戏已退出。
        var liveGameWindow = GameTask.TaskContext.Instance().Runtime?.Window.IsAlive == true;
        return InstanceIpcEnvelope.Response(request, new JObject
        {
            ["solo"] = solo is { } value ? new JValue(value) : JValue.CreateNull(),
            ["liveGameWindow"] = liveGameWindow,
            ["verifiedRelease"] = true
        });
    }
}
