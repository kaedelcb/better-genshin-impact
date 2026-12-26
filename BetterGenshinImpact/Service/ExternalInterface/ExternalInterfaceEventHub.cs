using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Instance;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>
/// ext.event 事件中心（进程级单例）。
/// 职责：订阅表（按会话隔离）、事件扇出（每订阅者专属有序写入循环 → InstanceConnection.WriteJsonAsync）、
/// stateRevision 版本号、近因环形缓冲（断线续传补发，切片4）、
/// 观察器生命周期（第一个订阅者启动、最后一个退订停止——A1 单机零感知）。
/// Publish 全程无 I/O：revision 递增 + 缓冲/发件箱入队在 _publishLock 内完成（线序 = revision 序），
/// 绝不在任务/管道线程上挂起等待 I/O（§3.8-6）。
/// </summary>
internal sealed class ExternalInterfaceEventHub
{
    /// <summary>近因事件环形缓冲容量（《通信方案》§4.6 有界事件日志在模块一通道的对应实现）。</summary>
    public const int RecentEventCapacity = 500;

    private static readonly ExternalInterfaceEventHub SharedInstance = new();

    /// <summary>
    /// 进程级单例。App.xaml.cs 的 DI 注册（挂载点②）以工厂方式返回本实例，
    /// 保证 DI 注入与模块内静态访问拿到同一个对象。
    /// </summary>
    public static ExternalInterfaceEventHub Instance => SharedInstance;

    private readonly ConcurrentDictionary<Guid, EventSubscriber> _subscribers = new();
    private readonly ExternalInterfaceEventObserver _observer = new();
    private readonly ILogger _logger;
    private long _stateRevision;

    /// <summary>
    /// 近因事件环形缓冲（有界 500 条）：断线重连恢复订阅时按 lastKnownRevision 补发缺失事件。
    /// 只在 Publish 时入队（观察器仅在存在订阅者时运行，suspend/resumed 挂载点写入量可忽略）。
    /// </summary>
    private readonly Queue<BufferedEvent> _recentEvents = new();

    /// <summary>
    /// [有序推送 2026-09-09] 发布临界区锁：revision 递增 + 近因缓冲入队 + 各订阅者发件箱入队
    /// 在同一把锁内完成，保证每个连接的线上帧序严格等于 revision 序。
    /// 原实现每条 Publish 起一个 fire-and-forget 任务抢连接写锁，帧可能乱序上线——
    /// 客户端 revision 过滤会把乱序到达的 task.completed 终态事件当"重复帧"静默丢弃，
    /// 等待方永久挂起（实机确诊：批次跑完第一个组后停摆）。锁内只做内存操作，无 I/O 等待。
    /// （原独立 _recentLock 已并入本锁，GetReplayEvents 同样走它。）
    /// </summary>
    private readonly object _publishLock = new();

    private ExternalInterfaceEventHub()
    {
        try
        {
            // 库级状态机可在无产品 App 的隔离宿主运行，读取日志器不能启动真实 IPC/提权/应用单例。
            _logger = System.Windows.Application.Current is App ? ReadDesktopLogger() : NullLogger.Instance;
        }
        catch
        {
            _logger = NullLogger.Instance;
        }
    }

    // 在隔离宿主的 JIT 路径上不要提前触发拥有全局 Host 初始化器的 App 类型。
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ILogger ReadDesktopLogger() => App.GetService<ILogger<ExternalInterfaceEventHub>>() ?? (ILogger)NullLogger.Instance;

    /// <summary>当前状态版本号：每条事件 +1，ext.task.status 快照同源携带。</summary>
    public long CurrentRevision => Interlocked.Read(ref _stateRevision);
    internal bool HasSubscribers => !_subscribers.IsEmpty;

    public void Subscribe(
        Guid sessionId,
        InstanceConnection connection,
        IReadOnlyList<string> events)
    {
        var isNewSession = !_subscribers.TryGetValue(sessionId, out var subscriber);
        if (isNewSession)
        {
            subscriber = _subscribers.GetOrAdd(sessionId, _ => new EventSubscriber(sessionId, connection));
        }

        // [有序推送] 订阅者专属写入循环只在首次创建时拉起（GetOrAdd 竞态下也可能拿到既有实例，
        // TryStartWriter 的内部联锁保证全进程只启动一次）
        if (subscriber!.TryStartWriter())
        {
            _ = Task.Run(() => SubscriberWriterLoopAsync(subscriber));
        }

        var changed = subscriber.AddEvents(events);
        _observer.Start();
        // 降噪：只在"新会话"或"订阅集实际变化"时打日志——
        // 客户端订阅确认丢失时的幂等重试不再逐次刷屏（2026-09-05 实机反馈）
        if (isNewSession || changed)
        {
            _logger.LogDebug(
                "ext.event 订阅：session={SessionId} events=[{Events}]（当前订阅会话数 {Count}）",
                sessionId,
                string.Join(",", events.Count == 0 ? ExternalInterfaceEventNames.All : events),
                _subscribers.Count);
        }
    }

    /// <summary>退订。events 为空表示退订全部（会话级注销）。</summary>
    public void Unsubscribe(Guid sessionId, IReadOnlyList<string> events)
    {
        if (events.Count == 0)
        {
            RemoveSession(sessionId);
            return;
        }

        if (_subscribers.TryGetValue(sessionId, out var subscriber)
            && !subscriber.RemoveEvents(events))
        {
            RemoveSession(sessionId);
        }
    }

    /// <summary>连接断开/写失败时注销会话订阅，防止向死连接累积推送（A5/A9）。</summary>
    public void RemoveSession(Guid sessionId)
    {
        if (_subscribers.TryRemove(sessionId, out var subscriber))
        {
            // 关闭发件箱：写入循环排空（或写失败）后自行退出
            subscriber.CompleteOutbox();
            _logger.LogDebug("ext.event 订阅已注销：session={SessionId}", sessionId);
        }

        if (_subscribers.IsEmpty)
        {
            _observer.Stop();
        }
    }

    /// <summary>
    /// 发布事件：revision 递增 + 入近因缓冲 + 扇出入队各订阅者发件箱，全程在 _publishLock 内完成——
    /// 每个连接的线上帧序 = revision 序（有序推送），客户端 revision 过滤不再需要容忍乱序帧。
    /// 锁内只做内存操作（JObject 构造 + 入队），I/O 由订阅者专属写入循环异步排空。
    /// </summary>
    public void Publish(string eventName, object? payload)
    {
        lock (_publishLock)
        {
            var revision = ++_stateRevision;
            var eventData = ExternalInterfaceProtocol.BuildEventData(eventName, revision, payload);
            var envelope = InstanceIpcEnvelope.Request(ExternalInterfaceOperations.EventPush, eventData);

            _recentEvents.Enqueue(new BufferedEvent(revision, eventName, eventData));
            while (_recentEvents.Count > RecentEventCapacity)
            {
                _recentEvents.Dequeue();
            }

            foreach (var (sessionId, subscriber) in _subscribers)
            {
                if (!subscriber.IsSubscribedTo(eventName))
                {
                    continue;
                }

                // 连接已死 → 注销并跳过（探针"连上立刻断"等场景不留残留）
                if (subscriber.Connection.Completion.IsCompleted)
                {
                    RemoveSession(sessionId);
                    continue;
                }

                subscriber.TryEnqueue(envelope);
            }
        }
    }

    /// <summary>task.suspended / task.resumed 由 HandleTaskSuspend/HandleTaskResume 成功路径末尾调用（挂载点③）。</summary>
    public void PublishTaskSuspended(string taskType, string? groupName, int taskIndex)
        => Publish(ExternalInterfaceEventNames.TaskSuspended, new { taskType, groupName, taskIndex });

    public void PublishTaskResumed(string taskType, string? groupName)
        => Publish(ExternalInterfaceEventNames.TaskResumed, new { taskType, groupName });

    /// <summary>
    /// [切片7] 槽位释放全局信号：唯一挂载点 = TaskRunner.RunCurrentAsync 的 TaskSemaphore.Release() 之后一行。
    /// 无 handle（手动任务结束也发，助手 settle 判定统一靠它）。
    /// 挂载在任务引擎 finally 路径上，发布异常绝不外抛影响引擎收尾。
    /// </summary>
    public void PublishTaskSlotReleased()
    {
        try
        {
            Publish(ExternalInterfaceEventNames.TaskSlotReleased, new { });
        }
        catch
        {
            // 事件发布失败不影响任务引擎 finally（只读 fire-and-forget）
        }
    }

    /// <summary>
    /// [实机修复 2026-09-06] task.started/task.stopped 引擎直挂点：唯一挂载点 = TaskRunner.RunCurrentAsync
    /// 拿锁成功处 / finally 收尾处。观察器 200ms 轮询边沿会漏掉"上一条目放锁→下一条目立刻拿锁"的连续切换
    /// （实测间隔 3ms），一条龙内除首个条目外的任务开始事件全丢、订阅端状态快照永不刷新（任务名永远上报不出）；
    /// 引擎直挂后逐次必达。观察器边沿检测保留不动：AutoTrackPathTask/AutoTrackTask 等不经 RunCurrentAsync 的
    /// 拿锁路径仍靠它兜底；重复事件对订阅端幂等（SDK 快照刷新有 300ms 节流 + 在飞去重）。
    /// </summary>
    public void PublishTaskStarted(string? taskName)
    {
        try
        {
            Publish(ExternalInterfaceEventNames.TaskStarted, new { taskName, groupName = (string?)null });
        }
        catch
        {
            // 事件发布失败不影响任务引擎（只读 fire-and-forget）
        }
    }

    /// <summary>见 PublishTaskStarted 注释。wasCancelled 由调用方在 CancellationContext.Clear() 之前捕获传入。</summary>
    public void PublishTaskStopped(bool wasCancelled)
    {
        try
        {
            Publish(ExternalInterfaceEventNames.TaskStopped, new { wasCancelled });
        }
        catch
        {
            // 事件发布失败不影响任务引擎 finally（只读 fire-and-forget）
        }
    }

    /// <summary>
    /// [A3.1] 注册表状态转换 → job.* 事件（总计划 §6.4，唯一挂载点 = JobRegistry.Transitioned）。
    /// 状态映射：Queued→job.queued / Running→job.started / Succeeded→job.completed /
    /// Failed|Rejected→job.failed（errorCode 区分原因：task_busy/queue_full/task_start_failed）/
    /// Cancelled→job.cancelled；Cancelling 过渡态不发布（留 stateHistory，A4 按需再加）。
    /// 纪元由 BuildEventData 全帧携带，payload 不重复。绝不外抛（注册表锁外触发的最后一道防线）。
    /// </summary>
    public void PublishJobTransition(BetterGenshinImpact.Service.Execution.BgiJob job)
    {
        try
        {
            var eventName = job.State switch
            {
                BetterGenshinImpact.Service.Execution.JobState.Queued => ExternalInterfaceEventNames.JobQueued,
                BetterGenshinImpact.Service.Execution.JobState.Running => ExternalInterfaceEventNames.JobStarted,
                BetterGenshinImpact.Service.Execution.JobState.Succeeded => ExternalInterfaceEventNames.JobCompleted,
                BetterGenshinImpact.Service.Execution.JobState.Failed
                    or BetterGenshinImpact.Service.Execution.JobState.Rejected => ExternalInterfaceEventNames.JobFailed,
                BetterGenshinImpact.Service.Execution.JobState.Cancelled => ExternalInterfaceEventNames.JobCancelled,
                _ => null,
            };
            if (eventName is null)
            {
                return;
            }

            Publish(eventName, new
            {
                jobId = job.JobId.ToString("N"),
                parentJobId = job.ParentJobId?.ToString("N"),
                workflowRunId = job.WorkflowRunId?.ToString("N"),
                nodeId = job.NodeId,
                iteration = job.Iteration,
                attemptId = job.JobId.ToString("N"),
                taskId = job.TaskId,
                configRevision = job.ConfigRevision,
                kind = job.Kind.ToString(),
                name = job.Name,
                source = job.Source.ToString(),
                generation = job.Generation,
                errorCode = job.ErrorCode,
                errorMessage = job.ErrorMessage,
                wasCancelled = job.WasCancelled,
                atUtc = DateTime.UtcNow,
            });
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "[job.*] 注册表转换事件发布失败 state={State}", job.State);
        }
    }

    /// <summary>
    /// [A3-心跳] 在跑作业存活信号 → job.heartbeat（唯一挂载点 = JobRegistry.Heartbeated，15s 节拍）。
    /// 定位：事件侧活性探针/唤醒提示；事实源仍是 ext.job.list pull（助手 reconcile 不依赖心跳推进流程）。
    /// 绝不外抛（注册表定时器回调的最后一道防线）。
    /// </summary>
    public void PublishJobHeartbeat(BetterGenshinImpact.Service.Execution.BgiJob job)
    {
        try
        {
            Publish(ExternalInterfaceEventNames.JobHeartbeat, new
            {
                jobId = job.JobId.ToString("N"),
                parentJobId = job.ParentJobId?.ToString("N"),
                workflowRunId = job.WorkflowRunId?.ToString("N"),
                nodeId = job.NodeId,
                iteration = job.Iteration,
                attemptId = job.JobId.ToString("N"),
                taskId = job.TaskId,
                configRevision = job.ConfigRevision,
                kind = job.Kind.ToString(),
                name = job.Name,
                source = job.Source.ToString(),
                generation = job.Generation,
                lastHeartbeatAtUtc = job.LastHeartbeatAtUtc,
                atUtc = DateTime.UtcNow,
            });
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "[job.*] 心跳事件发布失败 jobId={JobId}", job.JobId);
        }
    }

    /// <summary>
    /// [A5-3] 龙父作业进度 → job.progress（父作业视角：currentIndex/total/currentItemName）。
    /// 唯一挂载点 = OneDragonFlowViewModel 执行循环水位线推进处；外部观察者凭此事件族 +
    /// ext.job.list 即可还原一条龙执行轨迹（总计划 §10 A5 验收）。绝不外抛。
    /// </summary>
    public void PublishJobProgress(Guid parentJobId, int currentIndex, int total, string currentItemName)
    {
        try
        {
            Publish(ExternalInterfaceEventNames.JobProgress, new
            {
                jobId = parentJobId.ToString("N"),
                currentIndex,
                total,
                currentItemName,
                atUtc = DateTime.UtcNow,
            });
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "[job.*] 进度事件发布失败 jobId={JobId}", parentJobId);
        }
    }

    /// <summary>
    /// 断线续传：取 lastKnownRevision 之后的缓冲事件（按订阅兴趣过滤）。
    /// 返回 resyncRequired=true 表示缺口超出缓冲（或缓冲为空但确有缺失/版本号回退），
    /// 客户端应主动拉 ext.task.status 快照校准（LSP 文档同步模型，§4.6 模块一对应实现）。
    /// 调用时序约定：注册订阅者之前调用并推送，缺口窗口由客户端跳号检测+快照兜底。
    /// </summary>
    public (List<JObject> ReplayEvents, bool ResyncRequired) GetReplayEvents(
        long lastKnownRevision,
        Func<string, bool> isInterested)
    {
        lock (_publishLock)
        {
            var current = CurrentRevision;
            if (lastKnownRevision < 0 || lastKnownRevision > current)
            {
                // 版本号回退（BGI 重启后 revision 归零）或非法值：无法续传，走快照校准
                return ([], true);
            }

            if (lastKnownRevision == current)
            {
                return ([], false); // 无缺失
            }

            if (_recentEvents.Count == 0)
            {
                // 有缺失但缓冲为空（如无订阅者期间发布的事件未入队前的边界），走快照校准
                return ([], true);
            }

            var oldest = _recentEvents.Peek().Revision;
            if (oldest > lastKnownRevision + 1)
            {
                // 缺口最老部分已出缓冲，补发无法保证完整 → 快照校准
                return ([], true);
            }

            var replay = new List<JObject>();
            foreach (var buffered in _recentEvents)
            {
                if (buffered.Revision > lastKnownRevision && isInterested(buffered.Name))
                {
                    replay.Add(buffered.Data);
                }
            }

            return (replay, false);
        }
    }

    /// <summary>
    /// [有序推送 2026-09-09] 订阅者专属写入循环：单消费者按发件箱顺序逐帧写连接，
    /// 线上帧序严格等于 Publish 入队序（= revision 序）。写失败 → 注销会话（与原
    /// fire-and-forget PushToSubscriberAsync 的失败语义一致）；发件箱关闭（RemoveSession）后排空退出。
    /// </summary>
    private async Task SubscriberWriterLoopAsync(EventSubscriber subscriber)
    {
        try
        {
            await foreach (var envelope in subscriber.Outbox.ReadAllAsync().ConfigureAwait(false))
            {
                await subscriber.Connection
                    .WriteJsonAsync(envelope, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException
                                          or ObjectDisposedException
                                          or OperationCanceledException
                                          or InvalidOperationException)
        {
            _logger.LogDebug(exception, "ext.event 推送失败，注销订阅会话 {SessionId}", subscriber.SessionId);
            RemoveSession(subscriber.SessionId);
        }
        catch (Exception exception)
        {
            // 非预期异常：绝不逃逸为未观测异常，注销会话让客户端重连重建订阅
            _logger.LogWarning(exception, "ext.event 订阅者写入循环异常退出：session={SessionId}", subscriber.SessionId);
            RemoveSession(subscriber.SessionId);
        }
    }

    /// <summary>近因缓冲条目：revision + 事件名（订阅过滤用）+ 完整事件帧 data（补发直接复用）。</summary>
    private sealed record BufferedEvent(long Revision, string Name, JObject Data);

    private sealed class EventSubscriber
    {
        private readonly object _lock = new();
        private readonly HashSet<string> _events = new(StringComparer.Ordinal);
        private bool _subscribeAll;

        /// <summary>[有序推送] 待发事件帧发件箱（无界：帧小、速率低、连接本地可信）；
        /// 单消费者写入循环按入队序写连接，保证线序 = revision 序。</summary>
        private readonly Channel<InstanceIpcEnvelope> _outbox = Channel.CreateUnbounded<InstanceIpcEnvelope>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

        /// <summary>写入循环启动一次性门（GetOrAdd 竞态/重复订阅时防多重启动）。</summary>
        private int _writerStarted;

        public EventSubscriber(Guid sessionId, InstanceConnection connection)
        {
            SessionId = sessionId;
            Connection = connection;
        }

        public Guid SessionId { get; }

        public InstanceConnection Connection { get; }

        public ChannelReader<InstanceIpcEnvelope> Outbox => _outbox.Reader;

        /// <summary>写入循环只启动一次。返回 true = 本次调用负责启动。</summary>
        public bool TryStartWriter() => Interlocked.CompareExchange(ref _writerStarted, 1, 0) == 0;

        /// <summary>入队待发帧（Publish 持锁调用，入队序即 revision 序）。false = 发件箱已关闭（会话注销中）。</summary>
        public bool TryEnqueue(InstanceIpcEnvelope envelope) => _outbox.Writer.TryWrite(envelope);

        /// <summary>关闭发件箱：写入循环排空后退出（RemoveSession 时调用）。</summary>
        public void CompleteOutbox() => _outbox.Writer.TryComplete();

        /// <summary>空列表 = 订阅全部已知事件。返回 true = 订阅集实际发生变化（供调用方降噪日志）。</summary>
        public bool AddEvents(IReadOnlyList<string> events)
        {
            lock (_lock)
            {
                if (events.Count == 0)
                {
                    if (_subscribeAll)
                    {
                        return false; // 已是"订阅全部"，重复订阅无变化
                    }

                    _subscribeAll = true;
                    _events.Clear();
                    return true;
                }

                if (_subscribeAll)
                {
                    return false; // 已是"订阅全部"，追加具体事件无变化
                }

                var added = false;
                foreach (var name in events)
                {
                    added |= _events.Add(name);
                }

                return added;
            }
        }

        /// <summary>返回 false 表示该订阅者已无任何兴趣，调用方应注销会话。</summary>
        public bool RemoveEvents(IReadOnlyList<string> events)
        {
            lock (_lock)
            {
                if (events.Count == 0)
                {
                    _subscribeAll = false;
                    _events.Clear();
                    return false;
                }

                if (_subscribeAll)
                {
                    // 从"全部"退订若干：退化为"全部减去退订项"
                    _subscribeAll = false;
                    _events.Clear();
                    foreach (var name in ExternalInterfaceEventNames.All)
                    {
                        _events.Add(name);
                    }
                }

                foreach (var name in events)
                {
                    _events.Remove(name);
                }

                return _subscribeAll || _events.Count > 0;
            }
        }

        public bool IsSubscribedTo(string eventName)
        {
            lock (_lock)
            {
                return _subscribeAll || _events.Contains(eventName);
            }
        }
    }
}
