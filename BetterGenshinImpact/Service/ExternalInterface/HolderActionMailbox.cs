using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoOnline;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>独立于切房队列。只有本机助手的业务结果能结束等待，领取和心跳都不能兑现请求。</summary>
internal static class HolderActionMailbox
{
    // 只限制通道静默时间。等待业务完成的时长由助手按 waitSeconds 掌握。
    private static readonly TimeSpan ContactTimeout = TimeSpan.FromSeconds(10);
    private static readonly object Gate = new();
    private static Guid _peerId;
    private static CancellationToken _peerLifetime;
    private static long _lastContact;
    private static Delivery? _pending;
    private static Receipt? _lastReceipt;

    private sealed record Receipt(Guid PeerId, string Id, bool Success, string Message);

    private sealed record Delivery(Guid PeerId, ManagedHoldersTask.Options Options, long StopVersion,
        CancellationToken Cancellation, CancellationTokenSource Silence)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public bool Claimed { get; set; }
        public TaskCompletionSource<(bool Success, string Message)> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static async Task<(bool Success, string Message)> RequestAsync(ManagedHoldersTask.Options options,
        long stopVersion, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var silence = new CancellationTokenSource(ContactTimeout);
        Delivery delivery;
        CancellationToken peer;
        lock (Gate)
        {
            if (_peerId == Guid.Empty || _peerLifetime.IsCancellationRequested || Stopwatch.GetElapsedTime(_lastContact) >= ContactTimeout)
                throw new RoomActionHandoffException("小号管理通道未就绪。请确认本机联机助手已运行、连接当前 BGI，并已更新到支持小号管理的版本。");
            if (_pending is not null)
                throw new RoomActionHandoffException("上一条小号管理请求仍在等待回执。");
            peer = _peerLifetime;
            _pending = delivery = new(_peerId, options, stopVersion, cancellation, silence);
        }
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation, peer, silence.Token);
            return await delivery.Result.Task.WaitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new RoomActionHandoffException(peer.IsCancellationRequested
                ? "本机助手连接已断开，小号管理结果未确认。"
                : "本机助手长时间未响应，小号管理结果未确认。");
        }
        finally
        {
            lock (Gate) _pending = null;
        }
    }

    internal static InstanceIpcEnvelope Exchange(InstanceIpcEnvelope request, Guid sessionId, CancellationToken lifetime)
    {
        var version = ExecutionScope.StopVersionNow;
        var id = request.Data?["id"];
        var success = request.Data?["success"];
        var message = request.Data?["message"];
        if ((id is not null && id.Type != JTokenType.String)
            || ((success is not null || message is not null)
                && (id is null || success?.Type != JTokenType.Boolean || message?.Type != JTokenType.String)))
            return InstanceIpcEnvelope.Failure(request, "invalid_request", "无效的小号管理回执");

        lock (Gate)
        {
            if (lifetime.IsCancellationRequested)
                return InstanceIpcEnvelope.Failure(request, "holder_action_disconnected", "小号管理连接已断开");
            _peerId = sessionId;
            _peerLifetime = lifetime;
            _lastContact = Stopwatch.GetTimestamp();
            var active = _pending;
            if (active is not null && (active.PeerId != sessionId || active.StopVersion != version
                || active.Cancellation.IsCancellationRequested || active.Silence.IsCancellationRequested || active.Result.Task.IsCompleted))
                active = null;

            if (id is null)
            {
                if (active is not { Claimed: false }) return InstanceIpcEnvelope.Response(request, new { });
                return InstanceIpcEnvelope.Response(request, new { active.Id, active.Options });
            }

            var requestId = id.Value<string>()!;
            if (success is null)
            {
                // 首次领取前再核对一次，随后用同一 ID 检测 F11、让位或原任务退出。
                if (active is null || active.Id != requestId)
                    return InstanceIpcEnvelope.Response(request, new { current = false });
                active.Claimed = true;
                active.Silence.CancelAfter(ContactTimeout);
                return InstanceIpcEnvelope.Response(request, new { current = true });
            }

            var receipt = new Receipt(sessionId, requestId, success.Value<bool>(), message!.Value<string>()!);
            if (active is { Claimed: true } && active.Id == requestId)
            {
                _lastReceipt = receipt;
                active.Result.SetResult((receipt.Success, receipt.Message));
            }
            // 响应丢失时只确认同一会话、同一请求的原结果，不能完成下一条请求。
            return InstanceIpcEnvelope.Response(request, new { confirmed = _lastReceipt == receipt });
        }
    }
}
