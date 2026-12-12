using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Execution;
using Serilog;

namespace BetterGenshinImpact.GameTask.AutoOnline;

/// <summary>每次配置组调用独有的房间动作链；只有该调用的联机让位恢复能续用它。</summary>
internal sealed class ConfigurationGroupRoomActions : IDisposable
{
    private static readonly AsyncLocal<Step?> CurrentStep = new();
    private static readonly object RecoveryGate = new();
    // 原生联机接管同一时刻只保存一个被让位的现场。该附属内存状态不进入配置或恢复快照。
    private static Recovery? _suspended;

    private sealed record Key(Guid RootRunId, string GroupName, string? DragonTaskId, string? NodeId,
        int? Iteration, int? Occurrence);
    private sealed record Recovery(Key Key, long StopVersion, Chain Chain);
    private sealed record Step(ConfigurationGroupRoomActions Owner, string Name, int Row, int Repeat, bool IsFinalGroupStep);
    private sealed class Chain
    {
        public Guid RunId { get; } = Guid.NewGuid();
        public bool Started { get; set; }
        public string? Interruption { get; set; }
        public Guid? PeerId { get; set; }
        // 组内行的各次重复按顺序执行。只保留每行最后一个已确认收件的重复序号。
        public Dictionary<int, int> ReceivedThrough { get; } = new();
    }

    private readonly ExecutionScope _owner;
    private readonly Key _key;
    private readonly Chain _chain;
    private readonly int _firstRoomActionRow;
    private readonly bool _preparatorySwitch;

    private ConfigurationGroupRoomActions(ExecutionScope owner, Key key, Chain chain, int firstRoomActionRow, bool preparatorySwitch)
    {
        _owner = owner;
        _key = key;
        _chain = chain;
        _firstRoomActionRow = firstRoomActionRow;
        _preparatorySwitch = preparatorySwitch;
    }

    public bool RoutesOnlineThroughMailbox(int row) => _chain.Started || (_chain.Interruption is not null && row >= _firstRoomActionRow);

    public static ConfigurationGroupRoomActions Begin(ExecutionScope owner, string groupName, int firstRoomActionRow, bool isRecovery, bool preparatorySwitch = false)
    {
        var descriptor = owner.Descriptor;
        var key = new Key(owner.RunId, groupName, owner.Checkpoint?.OneDragonTaskId,
            descriptor.NodeId, descriptor.Iteration, descriptor.Occurrence);
        lock (RecoveryGate)
        {
            if (_suspended is { } suspended)
            {
                if (suspended.StopVersion != owner.StopVersion)
                    _suspended = null;
                else if (descriptor.Source == JobSource.Resume && key == suspended.Key)
                {
                    _suspended = null;
                    return new(owner, key, suspended.Chain, firstRoomActionRow, preparatorySwitch);
                }
            }
        }
        return new(owner, key, new Chain
        {
            Interruption = isRecovery ? "原配置组房间动作的收件状态无法确认；不重复切房或改用普通上线。" : null
        }, firstRoomActionRow, preparatorySwitch);
    }

    public IDisposable EnterStep(string name, int row, int repeat, bool isFinalGroupStep = false)
    {
        var previous = CurrentStep.Value;
        CurrentStep.Value = new(this, name, row, repeat, isFinalGroupStep);
        return new StepBinding(previous);
    }

    private sealed class StepBinding(Step? previous) : IDisposable
    {
        public void Dispose() => CurrentStep.Value = previous;
    }

    public static Task SwitchAsync(string? targetRoomName, CancellationToken ct)
        => CurrentStep.Value is { Name: SwitchAssistantRoomTask.TaskName } step
            ? step.Owner.SendAsync(step, "switch", targetRoomName, ct)
            : Task.FromException(new RoomActionHandoffException("切换助手房间须在实际配置组中运行，不能作为其他配置组的优先插入项目发出。"));

    public static Task? TrySendOnlineAsync(string? targetRoomName, CancellationToken ct)
    {
        var explicitTarget = !string.IsNullOrWhiteSpace(targetRoomName);
        if (CurrentStep.Value is { Name: NotifyOnlineTask.TaskName } step
            && (explicitTarget || step.Owner.RoutesOnlineThroughMailbox(step.Row)))
        {
            // 使用独立动作类型，旧助手会拒绝它，避免忽略目标房间而在原房间上线。
            return step.Owner.SendAsync(step, explicitTarget ? "switchOnline" : "online", targetRoomName, ct);
        }
        return explicitTarget
            ? Task.FromException(new RoomActionHandoffException("指定房间的联机上线须在实际配置组中运行。"))
            : null;
    }

    private async Task SendAsync(Step step, string kind, string? targetRoomName, CancellationToken ct)
    {
        _chain.Started = true;
        var logger = Log.ForContext<ConfigurationGroupRoomActions>();
        var target = string.IsNullOrWhiteSpace(targetRoomName) ? "未填写" : targetRoomName;
        var action = kind switch
        {
            "switch" => $"切换到房间「{target}」",
            "switchOnline" => $"切换到房间「{target}」并上线",
            "online" => "在前序动作指定的房间上线",
            _ => kind
        };
        var stepLabel = $"配置组「{_key.GroupName}」执行列表第 {step.Row + 1} 项（第 {step.Repeat + 1} 次），{action}";
        if (_chain.ReceivedThrough.TryGetValue(step.Row, out var received) && step.Repeat <= received)
        {
            logger.Information("[联机房间] {Step:l}。房间动作已由本机助手收件；恢复时不重发。", stepLabel);
            return;
        }
        if (_chain.Interruption is { } interruption)
        {
            logger.Warning("[联机房间] {Step:l}。BGI 未发送本次请求。原因：{Reason}", stepLabel, interruption);
            throw new RoomActionHandoffException(interruption);
        }

        try
        {
            if (kind is "switch" or "switchOnline" && string.IsNullOrWhiteSpace(targetRoomName))
                throw new RoomActionHandoffException("切换助手房间需要填写目标房间名称。");
            ct.ThrowIfCancellationRequested();
            _owner.ThrowIfStopped();
            var signal = new RoomActionMailbox.Signal(Guid.NewGuid(), _chain.RunId, kind, targetRoomName, _owner.StopVersion,
                _owner.Descriptor.JobId, _owner.Descriptor.IdempotencyKey, _owner.Descriptor.WorkflowRunId,
                IsFinalGroupStep: kind == "switchOnline" && step.IsFinalGroupStep && _owner.Descriptor.Kind == JobKind.Group);
            logger.Information("[联机房间] {Step:l}。BGI 正在请求本机助手收件（请求 {SignalId:N}）。", stepLabel, signal.Id);
            var delivery = RoomActionMailbox.Post(signal, _chain.PeerId, ct, _preparatorySwitch && kind == "switch");
            var outcome = await RoomActionMailbox.WaitAsync(delivery).ConfigureAwait(false);
            if (!outcome.Accepted || outcome.PeerId is not { } peerId)
            {
                ct.ThrowIfCancellationRequested();
                _owner.ThrowIfStopped();
                throw new RoomActionHandoffException(outcome.Error ?? "无法确认本机助手的收件会话。",
                    ReferenceEquals(outcome, RoomActionMailbox.TimedOut));
            }

            _chain.PeerId = peerId;
            _chain.ReceivedThrough[step.Row] = step.Repeat;
            logger.Information("[联机房间] {Step:l}{FinalStep:l}。本机助手已确认收件；房间请求由助手继续处理。实际处理结果见助手日志（请求 {SignalId:N}）。",
                stepLabel, signal.IsFinalGroupStep ? "（配置组末步）" : "", signal.Id);
        }
        catch (RoomActionHandoffException ex)
        {
            _chain.Interruption = ex.Message;
            logger.Warning("[联机房间] {Step:l}。BGI 未取得助手收件确认，本次配置组后续房间请求已中断。原因：{Reason}", stepLabel, ex.Message);
            throw;
        }
        catch (OperationCanceledException)
        {
            _chain.Interruption = "停止或让位前未确认房间信号收件；原房间动作链已中断，不会重发。";
            logger.Warning("[联机房间] {Step:l}。{Reason}", stepLabel, _chain.Interruption);
            throw;
        }
    }

    public void Dispose()
    {
        if (_owner.Result != TaskRunResult.Preempted || _owner.StopVersion != ExecutionScope.StopVersionNow)
            return;
        lock (RecoveryGate)
            _suspended = new(_key, _owner.StopVersion, _chain);
    }
}

internal sealed class RoomActionHandoffException(string message, bool timedOut = false) : InvalidOperationException(message)
{
    internal bool TimedOut { get; } = timedOut;
}
