using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Service.Execution;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoOnline;

/// <summary>
/// "联机锄地上线"独立任务。指定房间时由助手接收切房上线请求；未指定房间时沿用普通上线信号。
/// 普通上线由助手通过 IPC task.status 的 onlineGeneration 字段检测新代序号，再通过 SignalR 上报服务端。
/// 该任务本身不做任何网络操作，纯粹轻量状态标记。
/// 设计符合"助手做决策，BGI 做执行"的架构原则（bgi-implementation-patterns.md §31）。
/// generation 单调递增，作为每次上线事件的唯一标识，用于边沿检测与幂等。
/// generation 持久化到 User/online_generation.txt，保证 BGI 重启后不复位（止血 P0-B）：
/// 服务端 RoomManager 会丢弃 generation ≤ 历史值的事件，BGI 重启后若从 1 重新开始会被永久丢弃。
/// </summary>
public class NotifyOnlineTask : ISoloTask
{
    /// <summary>任务注册名（SoloTaskRegistry 注册名）。挂起/恢复链路用它识别"信号任务"，单一事实来源。</summary>
    public const string TaskName = "联机锄地上线";

    public string Name => TaskName;

    private readonly string? _targetRoomName;

    public NotifyOnlineTask(Dictionary<string, object?>? settings = null)
    {
        _targetRoomName = SwitchAssistantRoomTask.ReadTargetRoomName(settings);
    }

    internal static bool HasTargetRoom(Dictionary<string, object?>? settings) =>
        !string.IsNullOrWhiteSpace(SwitchAssistantRoomTask.ReadTargetRoomName(settings));

    private static int? _nextGeneration;
    private static readonly object _genLock = new();
    private static Signal _signal = new(0, DateTime.MinValue, null);
    internal sealed record Signal(int Generation, DateTime TriggeredAt, Guid? WorkflowRunId,
        Guid? JobId = null, string? SubmissionKey = null, long? StopVersion = null, long? MonotonicTimestamp = null);

    private static string GenerationFilePath => Global.Absolute("User/online_generation.txt");

    internal static Signal ReadSignal() => Volatile.Read(ref _signal);

    /// <summary>当前普通上线事件的代序号（单调递增）。0 = 从未触发。</summary>
    public static int CurrentGeneration => ReadSignal().Generation;

    /// <summary>最近一次普通上线的触发时间戳（UTC）。MinValue = 从未触发。</summary>
    public static DateTime LastTriggeredAt => ReadSignal().TriggeredAt;

    public Task Start(CancellationToken ct)
    {
        // 指定房间或切过房间的配置组走本机收件通道，不落回普通上线广播。
        if (ConfigurationGroupRoomActions.TrySendOnlineAsync(_targetRoomName, ct) is { } handoff)
            return handoff;

        int generation;
        lock (_genLock)
        {
            generation = _nextGeneration ?? LoadPersistedGeneration();
            var source = ExecutionScope.Current;
            var signal = CreateSignal(generation, DateTime.UtcNow, source);
            ct.ThrowIfCancellationRequested();
            source?.ThrowIfStopped();
            var nextGeneration = generation + 1;
            _nextGeneration = nextGeneration;
            Volatile.Write(ref _signal, signal);
            // 保持普通上线跨 BGI 重启的单调序号。
            PersistGeneration(nextGeneration);
        }
        Serilog.Log.ForContext<NotifyOnlineTask>().Information(
            "[联机锄地上线] BGI 已生成普通上线信号（序号 {Generation}）。由本机助手读取并向房间登记，登记结果见助手日志。", generation);
        return Task.CompletedTask;
    }

    // 信号保留产生时的执行根身份及围栏，不使用推送/轮询时的当前任务或当前停止水位。
    internal static Signal CreateSignal(int generation, DateTime triggeredAt, ExecutionScope? source)
        => new(generation, triggeredAt, source?.Descriptor.WorkflowRunId, source?.Descriptor.JobId,
            source?.Descriptor.IdempotencyKey, source?.StopVersion, System.Diagnostics.Stopwatch.GetTimestamp());

    /// <summary>从持久化文件读取下一个 generation。文件不存在/解析失败则从 1 开始（单机用户无感知）。</summary>
    private static int LoadPersistedGeneration()
    {
        try
        {
            var path = GenerationFilePath;
            var fileExists = File.Exists(path);
            if (fileExists
                && int.TryParse(File.ReadAllText(path).Trim(), out var saved)
                && saved >= 1)
            {
                return saved;
            }
            if (fileExists)
            {
                Serilog.Log.ForContext<NotifyOnlineTask>().Warning(
                    "[联机锄地上线] online_generation.txt 中的上线序号无效，应为大于 0 的整数。本次从序号 1 开始，房间可能忽略已登记过的序号。");
            }
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogWarning(ex, "[联机锄地上线] 读取 online_generation.txt 失败，本次上线从序号 1 开始。房间可能忽略已登记过的序号。原因：{Reason}", ex.Message);
        }
        return 1;
    }

    /// <summary>自增后写盘。失败仅记日志，不影响本次上线事件。</summary>
    private static void PersistGeneration(int nextGeneration)
    {
        try
        {
            File.WriteAllText(GenerationFilePath, nextGeneration.ToString());
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogWarning(ex, "[联机锄地上线] 写入 online_generation.txt 失败，下次上线序号 {NextGeneration} 未保存。本次信号仍可读取，重启 BGI 后可能重复使用旧序号。原因：{Reason}",
                nextGeneration, ex.Message);
        }
    }
}