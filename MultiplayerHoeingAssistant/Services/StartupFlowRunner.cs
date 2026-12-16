using System.Diagnostics;
using System.IO;
using System.Linq;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

internal sealed class StartupRoomSwitchException(string message) : Exception(message);

/// <summary>
/// 槲寄生 · 启动中心——启动流程执行引擎（树形分支版）。
/// 主链顺序执行；条件节点求值后递归执行「是」或「否」子链，子链跑完回到父链继续（分支汇合）。
/// 「结束流程」节点经 <see cref="FlowEndException"/> 逐层展开终止整条流程。
/// 全程可取消（CancellationToken），每步结果经 _log 写入冒险日志。
///
/// BGI 进程级动作（启动/关闭）经注入的 _bgiExecutor 委托路由到 MainViewModel → CommandExecutor，
/// 继承既有跨会话守卫；监控端（无本地 BGI）由该委托返回失败，引擎记日志后继续后续节点。
/// 「进入任务中心执行」节点经 _enterTaskCenter 委托真实移交（R4.9：双重身份 + 结构化回执，移交终态后逐层终止本启动链）。
/// </summary>
public sealed class StartupFlowRunner
{
    /// <summary>BGI 命令执行入口（cmd, params）→ 结果。由 MainViewModel 注入。</summary>
    private readonly RegisterBankService? _registers;
    private readonly Func<string, Dictionary<string, object>?, Task<CommandResult>> _bgiExecutor;
    /// <summary>只读实时任务名称目录；配置组/一条龙启动前已有 BGI 时用于核对名称，不允许拉起 BGI。</summary>
    private readonly Func<CancellationToken, Task<CompletionTargetCatalog>>? _bgiCatalogProvider;
    private readonly Func<bool?> _bgiProcessPresenceProbe;
    /// <summary>进入任务中心移交入口（R4.9：携带双重身份请求 → 结构化回执；由宿主 VM 注入，路由到 TaskCenterHost.RegisterHandoffAsync）。</summary>
    private readonly Func<StartupHandoffRequest, CancellationToken, Task<StartupHandoffResult>> _enterTaskCenter;
    private readonly FlowRoomActionHandler? _switchRoom;
    private readonly Func<string, bool>? _roomIdentityCurrent;
    private readonly Func<StartupSourceIntent, bool, CancellationToken, Task<WorkflowStopAuthorityRecord?>>? _roomSourceAuthorityProvider;
    /// <summary>定时触发器挂载入口（由宿主 VM 注入：负责登记定时状态、到点执行 FireSteps、取消）。</summary>
    private readonly Action<StartupStep> _armTimer;
    /// <summary>电子狗挂载入口（由宿主 VM 注入：负责登记盯梢状态、边沿触发执行 FireSteps、取消）。</summary>
    private readonly Action<StartupStep> _armWatchdog;
    /// <summary>日志触发器挂载入口（由宿主 VM 注入：负责订阅日志流、命中关键字执行 FireSteps、取消）。可为 null（宿主未接日志源时该节点记日志跳过）。</summary>
    private readonly Action<StartupStep>? _armLogTrigger;
    private readonly Func<StartupSourceIntent, bool, CancellationToken, Task<WorkflowStopAuthorityRecord?>>? _sourceAuthorityProvider;
    private readonly Action<StartupStep, StartupSourceIntent>? _armTimerWithSource;
    private readonly Action<StartupStep, StartupSourceIntent>? _armWatchdogWithSource;
    private readonly Action<StartupStep, StartupSourceIntent>? _armLogWithSource;
    /// <summary>人工确认弹窗入口（由宿主 VM 注入：UI 线程弹窗，返回 (是/否, 判断依据描述)）。</summary>
    private readonly Func<StartupStep, CancellationToken, Task<(bool passed, string desc)>> _confirmHandler;
    /// <summary>BGI 任务状态快照提供方（bgiTaskRunning/bgiTaskName 条件用；由宿主注入，读 MainViewModel 的 10s 状态缓存，不新起 IPC）。</summary>
    private readonly Func<ControlStatus?> _statusProvider;
    private readonly Func<StartupStep, CancellationToken, Task<ControlStatus?>> _targetStatusProvider;
    private readonly Action<string> _log;
    private readonly Func<string, string, string, CancellationToken, Task<string>> _userProgramLauncher;
    /// <summary>跳转节点查找目标用的整棵启动流程树（宿主注入当前配置）。触发器的触发链单独执行时也要能跳到树里其他节点；
    /// 未注入时只在本次执行传入的节点链里查找。</summary>
    private readonly Func<IReadOnlyList<StartupStep>>? _jumpRoot;
    /// <summary>宿主查询某触发器节点（按 Id）当前是否已有挂载实例。只在跳转路径上使用，普通执行的挂载行为保持原样。</summary>
    private readonly Func<string, bool>? _isTriggerArmed;

    /// <summary>跳转嵌套层数上限：A 跳 B、B 又跳回 A 这类循环最多展开这么多层，超出即终止本次流程。</summary>
    internal const int MaxJumpDepth = 16;

    /// <summary>
    /// 节点运行态回报（可选，由宿主 VM 设置）：每个节点 执行前→Running、执行后→终态，
    /// 条件节点回报 CondTrue/CondFalse 并附判断依据。执行路径可视化的数据来源。
    /// </summary>
    public Action<StartupStep, NodeRunState, string?>? NodeStateSink { get; set; }

    /// <summary>游戏进程名（国服 Yuanshen / 国际服 GenshinImpact），与 ScreenshotService 口径一致。</summary>
    private static readonly string[] GameProcessNames = ["Yuanshen", "GenshinImpact"];
    private static readonly string[] PurchaseGameProcessNames = [.. GameProcessNames, "Genshin Impact Cloud Game", "Genshin Impact Cloud"];
    internal static bool IsPurchaseGameProcess(string name) => PurchaseGameProcessNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    public StartupFlowRunner(
        Func<string, Dictionary<string, object>?, Task<CommandResult>> bgiExecutor,
        Func<StartupHandoffRequest, CancellationToken, Task<StartupHandoffResult>> enterTaskCenter,
        Action<StartupStep> armTimer,
        Func<StartupStep, CancellationToken, Task<(bool passed, string desc)>> confirmHandler,
        Action<string> log,
        Func<ControlStatus?> statusProvider,
        Action<StartupStep> armWatchdog,
        Func<StartupStep, CancellationToken, Task<ControlStatus?>>? targetStatusProvider = null,
        Action<StartupStep>? armLogTrigger = null,
        Func<StartupSourceIntent, bool, CancellationToken, Task<WorkflowStopAuthorityRecord?>>? sourceAuthorityProvider = null,
        Action<StartupStep, StartupSourceIntent>? armTimerWithSource = null,
        Action<StartupStep, StartupSourceIntent>? armWatchdogWithSource = null,
        Action<StartupStep, StartupSourceIntent>? armLogWithSource = null,
        Func<string, string, string, CancellationToken, Task<string>>? userProgramLauncher = null,
        RegisterBankService? registerBank = null,
        Func<IReadOnlyList<StartupStep>>? jumpRoot = null,
        Func<string, bool>? isTriggerArmed = null,
        FlowRoomActionHandler? switchRoom = null,
        Func<string, bool>? roomIdentityCurrent = null,
        Func<StartupSourceIntent, bool, CancellationToken, Task<WorkflowStopAuthorityRecord?>>? roomSourceAuthorityProvider = null,
        Func<CancellationToken, Task<CompletionTargetCatalog>>? bgiCatalogProvider = null,
        Func<bool?>? bgiProcessPresenceProbe = null)
    {
        _jumpRoot = jumpRoot;
        _bgiCatalogProvider = bgiCatalogProvider;
        _bgiProcessPresenceProbe = bgiProcessPresenceProbe ?? ReadBgiProcessPresence;
        _roomSourceAuthorityProvider = roomSourceAuthorityProvider;
        _switchRoom = switchRoom;
        _roomIdentityCurrent = roomIdentityCurrent;
        _isTriggerArmed = isTriggerArmed;
        _registers = registerBank;
        _bgiExecutor = bgiExecutor;
        _enterTaskCenter = enterTaskCenter;
        _armTimer = armTimer;
        _confirmHandler = confirmHandler;
        _log = log;
        _statusProvider = statusProvider;
        _targetStatusProvider = targetStatusProvider ?? ((_, _) => Task.FromResult<ControlStatus?>(null));
        _armWatchdog = armWatchdog;
        _armLogTrigger = armLogTrigger;
        _sourceAuthorityProvider = sourceAuthorityProvider;
        _armTimerWithSource = armTimerWithSource;
        _armWatchdogWithSource = armWatchdogWithSource;
        _armLogWithSource = armLogWithSource;
        _userProgramLauncher = userProgramLauncher ?? WindowsUserProgramLauncher.StartAsync;
    }

    /// <summary>「结束流程」节点抛出的内部控制流异常（逐层展开到顶层捕获，终止整条流程）。</summary>
    private sealed class FlowEndException(string reason = "启动流程已由「结束流程」节点终止") : Exception(reason);

    /// <summary>「进入任务中心执行」节点终态已定（移交成功/已受理/拒绝且须终止链）后抛出的内部控制流异常
    /// （R4.9 §7：逐层终止当前启动链及全部分支回溯，仅最外层 RunAsync 捕获）。</summary>
    private sealed class HandoffCompletedException(string message) : Exception(message);

    /// <summary>
    /// 一次启动链执行的上下文（R4.9 §2/§6.1）：每次 RunAsync 一个实例，参数透传到每个动作节点（不用共享字段，四入口并发共存）。
    /// ExecutionId=本次执行身份；Trigger=触发来源（手动/自动主流程为 null）；
    /// BgiTaskCommitFacts=本链内直接提交 BGI 任务的提交事实（混用检测主证据，成功或结果不确定均计、明确失败不计）；
    /// FailureNote=动作节点返回 false 时附带的可读原因（RunChainAsync 单处回报后消费）。
    /// </summary>
    private sealed class RunContext
    {
        public required string ExecutionId { get; init; }
        public StartupTriggerInfo? Trigger { get; init; }
        public StartupSourceIntent? SourceIntent { get; set; }
        public bool PassiveTriggerMounted { get; set; }
        public bool TaskCenterAccepted { get; set; }
        public string? AssistantRoomIdentity { get; set; }
        public WorkflowStopAuthorityRecord? AssistantRoomSourceAuthority { get; set; }
        /// <summary>本次执行传入的节点链（跳转目标的后备查找范围）。</summary>
        public IReadOnlyList<StartupStep> RootSteps { get; init; } = [];
        /// <summary>当前跳转嵌套层数。</summary>
        public int JumpDepth { get; set; }
        /// <summary>正在展开的跳转节点 Id（防循环：目标链会再次走到其中任一跳转时拒绝执行）。</summary>
        public HashSet<string> ActiveJumpIds { get; } = [];
        /// <summary>本次执行已挂载的触发器节点 Id：跳转让同一触发器第二次被走到时不重复挂载。</summary>
        public HashSet<string> MountedTriggerIds { get; } = [];
        public List<string> BgiTaskCommitFacts { get; } = [];
        public string? FailureNote { get; set; }
        /// <summary>执行身份短码（日志/回报用，并发执行可区分，R4.9 §7）。</summary>
        public string ShortId => ExecutionId.Length >= 8 ? ExecutionId[..8] : ExecutionId;
    }

    /// <summary>
    /// 从主链开始执行整条启动流程。普通动作失败沿用各自策略；
    /// 切房失败或待核对，以及取消，传给调用方显示且不执行后继。
    /// </summary>
    public async Task RunAsync(IReadOnlyList<StartupStep> steps, CancellationToken ct, StartupTriggerInfo? trigger = null, StartupSourceIntent? sourceIntent = null)
    {
        if (steps.Count == 0)
        {
            _log("[槲寄生] 启动流程为空，无节点可执行");
            return;
        }

        var source = trigger?.SourceIntent ?? (trigger?.StopAuthority is { } inherited
            ? StartupSourceIntent.Inherit(inherited) : sourceIntent);
        if (source is null && trigger is null) source = StartupSourceIntent.Explicit();
        if (_sourceAuthorityProvider is not null && source is null)
            throw new OperationCanceledException("自动启动/回调缺少原来源授权；请手动运行或重新挂载，不能刷新当前版本", ct);
        using var lifetime = source is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, source.LifetimeToken);
        ct = lifetime?.Token ?? ct;
        var ctx = new RunContext { ExecutionId = Guid.NewGuid().ToString("N"), Trigger = trigger, SourceIntent = source, TaskCenterAccepted = source?.AuxiliaryOnly == true, RootSteps = steps };
        _log($"[槲寄生] 启动流程开始执行（主链 {steps.Count} 个节点，执行 {ctx.ShortId}）");
        try
        {
            await RunChainAsync(steps, ct, ctx, depth: 0, allowRoomSwitch: trigger is null || trigger.Kind == "startup");
            _log($"[槲寄生] 启动流程执行完毕（执行 {ctx.ShortId}）");
        }
        catch (FlowEndException ex)
        {
            _log($"[槲寄生] {ex.Message}（执行 {ctx.ShortId}）");
        }
        catch (HandoffCompletedException ex)
        {
            _log($"[槲寄生] {ex.Message}（执行 {ctx.ShortId}）");
        }
    }

    /// <summary>递归执行一条节点链（主链或条件的子链）。depth 仅用于日志缩进可读性。</summary>
    private async Task VerifySourceAsync(RunContext ctx, bool required, CancellationToken ct, bool roomSwitch = false)
    {
        var provider = roomSwitch ? _roomSourceAuthorityProvider ?? _sourceAuthorityProvider : _sourceAuthorityProvider;
        if (provider is null) return; // component seams do not prove production authority.
        if (ctx.SourceIntent is null) throw new OperationCanceledException("原来源意图缺失", ct);
        try { await ctx.SourceIntent.GetOrCheckAsync(provider, required, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw new OperationCanceledException("来源停止权威已撤销或不可确认；旧回调停止", ex, ct); }
    }

    private async Task RunChainAsync(IReadOnlyList<StartupStep> steps, CancellationToken ct, RunContext ctx, int depth, bool allowRoomSwitch)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (ctx.SourceIntent?.Revoked == true) throw new OperationCanceledException("来源已撤销", ct);
            var step = steps[i];
            var indent = new string('　', depth); // 全角空格缩进，分支层级一目了然
            var display = DisplayName(step, i);
            // 来源权威复核可能拉起尚未就绪的 BGI；无效的启动方式/空目标应先拒绝，不产生这些副作用。
            if (step.Enabled && step.Kind == StartupStepKinds.StartBgi && BgiLaunchConfigurationError(step) is { } launchError)
            {
                _log($"[槲寄生] {indent}节点「{display}」执行未成功：{launchError}，继续后续节点");
                Report(step, NodeRunState.Failed, launchError);
                continue;
            }
            // 新来源的被动触发器由独立循环在触发前核来源；主链后续有副作用的动作仍须先核。
            // 已冻结来源继续逐节点复核，停止后的旧来源连新触发器也不能挂载。
            var frozenSource = ctx.SourceIntent?.Authority is not null;
            if (_sourceAuthorityProvider is not null && !StartupStepKinds.IsRoomAction(step.Kind)
                && (frozenSource || (ctx.PassiveTriggerMounted && !IsBackgroundTrigger(step.Kind)
                    && NeedsSourceBeforeAction(step))))
                await VerifySourceAsync(ctx, required: frozenSource && ctx.SourceIntent?.AuxiliaryOnly != true, ct,
                    roomSwitch: step.IsTaskCenterHandoff && ctx.AssistantRoomIdentity is not null);

            if (!step.Enabled)
            {
                _log($"[槲寄生] {indent}节点「{display}」已禁用，跳过");
                Report(step, NodeRunState.Skipped, "已禁用");
                continue;
            }

            if ((step.Kind == StartupStepKinds.SetRegister && step.NodeType != "action")
                || (step.Kind == StartupStepKinds.JudgeRegister && step.NodeType != "condition"))
            {
                Report(step, NodeRunState.Failed, "寄存器节点类型与参数不符");
                throw new FlowEndException("寄存器节点类型无效，已终止本次流程");
            }
            if (StartupStepKinds.IsRoomAction(step.Kind) && (!allowRoomSwitch || step.NodeType != "action"))
            {
                const string detail = "房间动作只支持主链和普通条件分支，未执行此节点";
                Report(step, NodeRunState.Failed, detail);
                throw new StartupRoomSwitchException(detail);
            }
            if (step.NodeType == "condition")
            {
                Report(step, NodeRunState.Running);
                // 人工确认是异步交互（UI 弹窗）；其余条件走带防抖的求值（外部状态类条件需稳定性确认）
                bool? passed;
                string desc;
                try
                {
                    (passed, desc) = step.Kind == StartupStepKinds.ManualConfirm
                        ? await _confirmHandler(step, ct)
                        : await EvaluateConditionStableAsync(step, ct);
                }
                catch (OperationCanceledException ex)
                {
                    Report(step, ct.IsCancellationRequested ? NodeRunState.Skipped : NodeRunState.Failed,
                        ct.IsCancellationRequested ? "已取消" : ex.InnerException?.Message ?? ex.Message);
                    throw;
                }
                if (passed is null)
                {
                    _log($"[槲寄生] {indent}条件「{display}」状态未知：{desc}；终止本次流程，不执行任一分支");
                    Report(step, NodeRunState.Failed, desc);
                    throw new FlowEndException(step.Kind == StartupStepKinds.JudgeRegister
                        ? "寄存器判断未确认，已终止本次流程" : "条件状态未确认，已终止本次流程");
                }
                _log($"[槲寄生] {indent}条件「{display}」：{desc} → {(passed.Value ? "是" : "否")}");
                Report(step, passed.Value ? NodeRunState.CondTrue : NodeRunState.CondFalse, desc);
                var branch = passed.Value ? step.TrueSteps : step.FalseSteps;
                if (branch.Count == 0)
                {
                    _log($"[槲寄生] {indent}「{(passed.Value ? "是" : "否")}」分支为空，继续后续节点");
                }
                else
                {
                    await RunChainAsync(branch, ct, ctx, depth + 1, allowRoomSwitch);
                }
                continue;
            }

            if (step.Kind == StartupStepKinds.JumpTo)
            {
                await RunJumpAsync(step, display, indent, ct, ctx, depth, allowRoomSwitch);
                // 跳转是链尾节点：本链到此结束；旧配置里跳转后面残留的节点不执行，如实标为跳过
                for (var k = i + 1; k < steps.Count; k++)
                    Report(steps[k], NodeRunState.Skipped, "位于跳转之后，不执行");
                if (i + 1 < steps.Count)
                    _log($"[槲寄生] {indent}跳转「{display}」之后还有 {steps.Count - i - 1} 个节点，跳转是链尾节点，这些节点不执行");
                return;
            }

            // 动作节点
            Report(step, NodeRunState.Running);
            // 目录读取/移交可能异步等待；终态判定要对应本次实际分发方式，不受编辑中的模式切换影响。
            var handoffAction = step.IsTaskCenterHandoff;
            bool ok;
            try { ok = await ExecuteActionAsync(step, display, indent, ct, ctx); }
            catch (StartupRoomSwitchException ex)
            {
                Report(step, NodeRunState.Failed, ex.Message);
                throw;
            }
            catch (OperationCanceledException ex)
            {
                Report(step, ct.IsCancellationRequested ? NodeRunState.Skipped : NodeRunState.Failed,
                    ct.IsCancellationRequested ? "已取消" : ex.InnerException?.Message ?? ex.Message);
                throw;
            }
            if (!ok)
            {
                // 动作失败统一记日志后继续后续节点（启动期动作失败不应阻塞整链，
                // 需要严格守门时用条件节点包一层分支）；FailureNote 单次消费，不污染后续节点
                var note = ctx.FailureNote;
                ctx.FailureNote = null;
                if (step.Kind == StartupStepKinds.SetRegister)
                {
                    Report(step, NodeRunState.Failed, note);
                    throw new FlowEndException("设置寄存器未确认，已停止后续节点：" + note);
                }
                _log($"[槲寄生] {indent}节点「{display}」执行未成功{(note is null ? "" : $"：{note}")}，继续后续节点");
                Report(step, NodeRunState.Failed, note);
            }
            else if (!handoffAction)
            {
                Report(step, NodeRunState.Success);
            }
        }
    }

    /// <summary>跳转：从目标节点开始执行它所在链的剩余节点；返回后由调用方结束跳转所在的链。
    /// 目标未选/已删除 → 节点失败、链继续；嵌套超过 <see cref="MaxJumpDepth"/> 层 → 终止本次流程（防循环）。</summary>
    private async Task RunJumpAsync(StartupStep step, string display, string indent, CancellationToken ct, RunContext ctx, int depth, bool allowRoomSwitch)
    {
        Report(step, NodeRunState.Running);
        var targetId = (step.JumpTargetId ?? "").Trim();
        if (targetId.Length == 0)
        {
            _log($"[槲寄生] {indent}跳转「{display}」未选择目标节点，继续后续节点");
            Report(step, NodeRunState.Failed, "未选择跳转目标");
            return;
        }
        if (ctx.JumpDepth >= MaxJumpDepth)
        {
            _log($"[槲寄生] {indent}跳转「{display}」嵌套已达 {MaxJumpDepth} 层，可能形成了循环；终止本次流程");
            Report(step, NodeRunState.Failed, $"跳转嵌套超过 {MaxJumpDepth} 层");
            throw new FlowEndException($"跳转嵌套超过 {MaxJumpDepth} 层（可能形成了循环），已终止本次流程");
        }

        List<StartupStep>? tail = null;
        int? number = null;
        foreach (var root in JumpSearchRoots(ctx))
        {
            try
            {
                if (StartupStepNumbering.Locate(root, targetId) is not { } hit) continue;
                // 取快照再执行：执行中编辑器改动链结构不影响本次跳转
                tail = hit.Chain.Skip(hit.Index).ToList();
                allowRoomSwitch &= StartupStepNumbering.OrdinarySteps(root).Any(s => ReferenceEquals(s, tail[0]));
                number = StartupStepNumbering.Build(root).TryGetValue(targetId, out var n) ? n : null;
                break;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
            {
                // 编辑器恰好在改这棵树（集合已修改）：换下一个查找范围
            }
        }
        if (tail is not { Count: > 0 })
        {
            _log($"[槲寄生] {indent}跳转「{display}」的目标节点已不存在，继续后续节点");
            Report(step, NodeRunState.Failed, "跳转目标已不存在");
            return;
        }

        var target = tail[0];
        var targetText = $"{(number is { } no ? $"#{no} " : "")}{DisplayName(target, 0)}";
        // 防循环：目标之后的节点会再次走到本跳转（或外层正在展开的跳转）→ 不执行，避免程序被反复启动
        if (StartupStepNumbering.Contains(tail, step.Id) || ctx.ActiveJumpIds.Any(id => StartupStepNumbering.Contains(tail, id)))
        {
            _log($"[槲寄生] {indent}跳转「{display}」→「{targetText}」会再次走到跳转节点本身，形成循环；未执行，继续后续节点");
            Report(step, NodeRunState.Failed, "跳转会形成循环，未执行");
            return;
        }
        _log($"[槲寄生] {indent}跳转「{display}」→「{targetText}」，执行 {tail.Count} 个节点，本分支到此结束");
        Report(step, NodeRunState.Success, $"跳到「{targetText}」");
        ctx.JumpDepth++;
        ctx.ActiveJumpIds.Add(step.Id);
        try { await RunChainAsync(tail, ct, ctx, depth + 1, allowRoomSwitch); }
        finally
        {
            ctx.ActiveJumpIds.Remove(step.Id);
            ctx.JumpDepth--;
        }
    }

    private IEnumerable<IReadOnlyList<StartupStep>> JumpSearchRoots(RunContext ctx)
    {
        IReadOnlyList<StartupStep>? root = null;
        try { root = _jumpRoot?.Invoke(); }
        catch (Exception ex) { _log($"[槲寄生] 读取启动流程树失败：{ex.Message}"); }
        if (root is not null) yield return root;
        yield return ctx.RootSteps;
    }

    /// <summary>同一次执行里同一触发器节点只挂载一次（跳转可能让流程第二次走到它）。返回 false = 已挂载过，跳过。</summary>
    private bool TryMarkTriggerMounted(StartupStep step, string display, string indent, RunContext ctx)
    {
        if (!ctx.MountedTriggerIds.Add(step.Id))
        {
            _log($"[槲寄生] {indent}「{display}」本次执行已挂载过，跳过重复挂载");
            return false;
        }
        // 经跳转走到的触发器（例如触发链里跳回挂载它的节点）：已有挂载实例就不再叠加第二份
        if (ctx.JumpDepth > 0 && _isTriggerArmed?.Invoke(step.Id) == true)
        {
            _log($"[槲寄生] {indent}「{display}」已在挂载中，经跳转再次走到时不重复挂载");
            return false;
        }
        return true;
    }

    private static bool IsBackgroundTrigger(string kind) => kind is
        StartupStepKinds.TimerTrigger or StartupStepKinds.Watchdog or StartupStepKinds.LogTrigger;

    private static bool NeedsSourceBeforeAction(StartupStep step) => step.Enabled
        && step.NodeType != "condition"
        && !step.IsTaskCenterHandoff
        && step.Kind is not (StartupStepKinds.Wait or StartupStepKinds.EndFlow or StartupStepKinds.JumpTo);

    /// <summary>向宿主回报节点运行态（未设置接收方时为空操作）。</summary>
    private void Report(StartupStep step, NodeRunState state, string? note = null)
    {
        try
        {
            NodeStateSink?.Invoke(step, state, note);
        }
        catch
        {
            // 可视化回报绝不影响流程执行
        }
    }

    /// <summary>节点显示名（用户命名优先，否则用类型默认名；旧版遗留类型显示原名）。</summary>
    public static string DisplayName(StartupStep step, int index)
    {
        if (!string.IsNullOrWhiteSpace(step.Name)) return step.Name;
        return StartupStepKinds.Find(step.Kind)?.DisplayName ?? step.Kind;
    }

    // ================= 条件求值 =================

    /// <summary>稳定性确认的读取间隔（防抖窗口）。</summary>
    private const int StabilityConfirmDelayMs = 1500;

    /// <summary>需要稳定性确认的条件类型：读外部进程/BGI 状态，可能撞上进程重启、任务切换间隙的中间态。
    /// timeRange/weekday 是本机确定性判断、manualConfirm 是人工交互，不在此列。</summary>
    private static bool NeedsStabilityConfirm(string kind) => kind is
        StartupStepKinds.BgiRunning or StartupStepKinds.GameRunning or StartupStepKinds.ProcessRunning
        or StartupStepKinds.BgiTaskRunning or StartupStepKinds.BgiTaskName;

    /// <summary>
    /// 带防抖的条件求值（容错）：外部状态类条件连续读取两次，一致才出结果；不一致再读第三次，
    /// 以第三次为准（bool 三次读取中第三次必与前两次之一相同，即多数派）。全部读取依据写入 desc 留痕。
    /// 代价：外部状态类条件固定多 1.5s（不稳定时 3s）延迟，换取不被中间态误导分支走向。
    /// </summary>
    private async Task<(bool? passed, string desc)> EvaluateConditionStableAsync(StartupStep step, CancellationToken ct)
    {
        if (!NeedsStabilityConfirm(step.Kind))
            return await ReadConditionAsync(step, ct);

        var first = await ReadConditionAsync(step, ct);
        await Task.Delay(StabilityConfirmDelayMs, ct);
        var second = await ReadConditionAsync(step, ct);
        if (first.passed is null) return first;
        if (second.passed is null) return second;
        if (first.passed == second.passed)
            return (second.passed, $"{second.desc}（二次确认一致）");

        await Task.Delay(StabilityConfirmDelayMs, ct);
        var third = await ReadConditionAsync(step, ct);
        return (third.passed, $"状态不稳定（{first.passed}→{second.passed}→{third.passed}），以第三次读取为准：{third.desc}");
    }


    public async Task<(bool? passed, string desc)> ReadConditionAsync(StartupStep step, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (step.Kind == StartupStepKinds.JudgeRegister)
            {
                var registerResult = (_registers ?? throw new InvalidOperationException("寄存器服务不可用")).Evaluate(
                    step.RegisterCondition ?? throw new ArgumentException("未配置寄存器判断条件"));
                return (registerResult.Passed, registerResult.Description);
            }
            ControlStatus? status = null;
            if (step.Kind is StartupStepKinds.BgiTaskRunning or StartupStepKinds.BgiTaskName)
            {
                status = await GetStatusAsync(step, ct);
                if (status is null && step.StatusSource != StartupStatusSource.CurrentSession)
                    return (null, "目标任务状态查询失败或目标不唯一");
            }
            var result = EvaluateCondition(step, status);
            return (result.passed, result.desc);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log($"[槲寄生] 状态读取失败：{ex.Message}");
            return (null, ex.Message);
        }
    }

    private async Task<ControlStatus?> GetStatusAsync(StartupStep step, CancellationToken ct)
    {
        if (step.StatusSource == StartupStatusSource.CurrentSession)
            return _statusProvider();
        return await _targetStatusProvider(step, ct).ConfigureAwait(false);
    }

    /// <summary>求值条件节点，返回 (是否通过, 人类可读的判断依据)。
    /// status 为 BGI 任务状态快照（bgiTaskRunning/bgiTaskName 用），null=无快照（视为未在跑任务，依据中留痕）。</summary>
    public static (bool passed, string desc) EvaluateCondition(StartupStep step, ControlStatus? status = null)
    {
        switch (step.Kind)
        {
            case StartupStepKinds.TimeRange:
            {
                if (!TimeOnly.TryParse(step.TimeStart, out var start) || !TimeOnly.TryParse(step.TimeEnd, out var end))
                    return (false, $"时间格式无效（{step.TimeStart}~{step.TimeEnd}）");
                var now = TimeOnly.FromDateTime(DateTime.Now);
                // 起点<=终点：区间内；起点>终点：跨零点（>=起点 或 <=终点）
                var inRange = start <= end
                    ? now >= start && now <= end
                    : now >= start || now <= end;
                return (inRange, $"当前 {now:HH:mm}，区间 {step.TimeStart}~{step.TimeEnd}");
            }
            case StartupStepKinds.Weekday:
            {
                var d = (int)DateTime.Now.DayOfWeek;
                d = d == 0 ? 7 : d; // 1=周一 … 7=周日
                return (step.Weekdays.Contains(d), $"今天周{"一二三四五六日"[d - 1]}，勾选 [{string.Join(",", step.Weekdays)}]");
            }
            case StartupStepKinds.BgiRunning:
            {
                var targets = BgiProcessMonitor.SelectBgiProcesses(step.StatusSource, step.StatusTargetOrder, step.StatusTargetUser);
                var running = targets.Length > 0;
                foreach (var target in targets) target.Dispose();
                return (running == step.ExpectRunning, $"BGI {(running ? "正在运行" : "未运行")}，期望 {(step.ExpectRunning ? "运行" : "未运行")}");
            }
            case StartupStepKinds.GameRunning:
            {
                var session = BgiProcessMonitor.ResolveStatusSession(step.StatusSource, step.StatusTargetOrder, step.StatusTargetUser);
                var running = IsGameRunning(session, step.StatusSource != StartupStatusSource.CurrentSession);
                return (running == step.ExpectRunning, $"游戏 {(running ? "正在运行" : "未运行")}，期望 {(step.ExpectRunning ? "运行" : "未运行")}");
            }
            case StartupStepKinds.ProcessRunning:
            {
                if (string.IsNullOrWhiteSpace(step.ProcessName))
                    return (false, "未填写进程名");
                var running = IsProcessRunning(step.ProcessName);
                return (running == step.ExpectRunning, $"进程 {step.ProcessName} {(running ? "存在" : "不存在")}，期望 {(step.ExpectRunning ? "存在" : "不存在")}");
            }
            case StartupStepKinds.BgiTaskRunning:
            {
                // 判断口径用快照 TaskRunning（权威：BGI 侧任务信号量），不用任务名非空——任务停止后任务名有残留窗口
                var running = status?.TaskRunning ?? false;
                var actual = status == null ? "无状态快照，视为未在跑任务" : running ? "有任务在执行" : "空闲";
                return (running == step.ExpectRunning, $"BGI {actual}，期望 {(step.ExpectRunning ? "在跑任务" : "空闲")}");
            }
            case StartupStepKinds.BgiTaskName:
            {
                if (string.IsNullOrWhiteSpace(step.TaskName))
                    return (false, "未填写任务名");
                // ExpectRunning 复用为匹配方向：true=包含才通过（默认）；false=不包含才通过。
                // 无任务在跑时没有任务名可匹配：「包含」不成立、「不包含」成立
                // （电子狗场景：被盯任务已停止/被切走时「不匹配」应触发，而不是永不触发）
                var expectMatch = step.ExpectRunning;
                if (status == null || !status.TaskRunning)
                {
                    var idlePassed = !expectMatch;
                    return (idlePassed, $"BGI 未在跑任务{(status == null ? "（无状态快照）" : "")}，按「{(expectMatch ? "匹配" : "不匹配")}」判定{(idlePassed ? "成立" : "不成立")}");
                }
                var hit = (status.CurrentTaskName?.Contains(step.TaskName, StringComparison.OrdinalIgnoreCase) ?? false)
                       || (status.CurrentTaskGroupName?.Contains(step.TaskName, StringComparison.OrdinalIgnoreCase) ?? false);
                var current = status.CurrentTaskGroupName is { Length: > 0 } g
                    ? status.CurrentTaskName is { Length: > 0 } n ? $"{g} · {n}" : g
                    : status.CurrentTaskName ?? "（未上报任务名）";
                var passed = expectMatch ? hit : !hit;
                return (passed, $"当前任务「{current}」{(hit ? "包含" : "不包含")}「{step.TaskName}」，按「{(expectMatch ? "匹配" : "不匹配")}」判定{(passed ? "成立" : "不成立")}");

            }
            default:
                return (false, $"未知条件类型 {step.Kind}（按不满足处理）");
        }
    }


    private static string DescribeStatusSource(StartupStep step) => step.StatusSource switch
    {
        StartupStatusSource.StartupOrder => $"启动顺序第 {Math.Max(1, step.StatusTargetOrder)} 个目标",
        StartupStatusSource.UserName => $"用户「{step.StatusTargetUser}」目标",
        _ => "本会话"
    };

    // ================= 动作执行 =================

    private async Task<bool> ExecuteActionAsync(StartupStep step, string display, string indent, CancellationToken ct, RunContext ctx)
    {
        try
        {
            var directBgiAction = !step.IsTaskCenterHandoff && step.Kind is
                (StartupStepKinds.StartBgi or StartupStepKinds.StopBgi or StartupStepKinds.StartGroup or StartupStepKinds.StartOneClick);
            if (ctx.SourceIntent?.LocalOnly == true && directBgiAction)
            {
                ctx.FailureNote = "监控端来源不能执行本机 BGI 动作";
                return false;
            }
            if (ctx.TaskCenterAccepted && directBgiAction)
            {
                ctx.FailureNote = "已移交任务中心，BGI 启停及任务执行由原计划负责；本节点未执行";
                return false;
            }
            switch (step.Kind)
            {
                case StartupStepKinds.SetRegister:
                    (_registers ?? throw new InvalidOperationException("寄存器服务不可用")).Set(
                        step.RegisterWrite ?? throw new ArgumentException("未配置寄存器写入参数"), ct);
                    _log($"[槲寄生] {indent}已设置寄存器（未选择的位保持不变）");
                    return true;
                case StartupStepKinds.StartBgi when !step.IsTaskCenterHandoff:
                    return await ExecuteBgiLaunchAsync(step, display, indent, ct, ctx);
                case StartupStepKinds.StopBgi:
                {
                    var r = await _bgiExecutor("kill_bgi", null);
                    _log($"[槲寄生] {indent}关闭 BGI：{r.Message}");
                    return r.Status == "success";
                }
                case StartupStepKinds.NotifyOnline:
                case StartupStepKinds.SwitchAssistantRoom:
                    await SwitchRoomAsync(step, ctx, ct);
                    return true;
                case StartupStepKinds.StartBgi: // 计划表模式，不直接启停 BGI。
                case StartupStepKinds.EnterTaskCenter:
                {
                    // R4.9 §5/§7：真实移交。校验顺序与宿主一致（三轮 重要5：显式未知 mode 先于空目标检查，
                    // 不允许空目标短路掩盖未知语义）；链继续路径（ConfigMissing）由 RunChainAsync 经 FailureNote 单处回报（三轮 重要3）
                    var continueAfterHandoff = step.Kind == StartupStepKinds.EnterTaskCenter && step.ContinueAfterTaskCenterHandoff;
                    var handoff = await ExecuteHandoffAsync(step, display, indent, ct, ctx);
                    if (continueAfterHandoff
                        && handoff.Outcome is HandoffOutcome.Accepted or HandoffOutcome.AlreadyAccepted
                        && handoff.ReasonCode is not (HandoffReasonCodes.Unknown or HandoffReasonCodes.NotReady))
                    {
                        ct.ThrowIfCancellationRequested();
                        ctx.TaskCenterAccepted = true;
                        ctx.SourceIntent = ctx.SourceIntent?.ForAuxiliarySteps(handoff.RunId);
                        _log($"[槲寄生] 任务中心已受理，继续后续启动步骤（执行 {ctx.ShortId}）");
                        return true;
                    }
                    // Accepted/AlreadyAccepted 或 Rejected+TerminateChain：终态已在 ExecuteHandoffAsync 单处回报，
                    // 抛控制流逐层终止本启动链（含分支回溯）——后续节点（含 StopBgi）一律不执行
                    if (handoff.Outcome != HandoffOutcome.Rejected || handoff.TerminateChain)
                        throw new HandoffCompletedException(HandoffChainEndMessage(handoff));
                    ctx.FailureNote = $"{handoff.ReasonCode}：{handoff.Reason}（执行 {ctx.ShortId}）"; // 四轮 建议1：链继续路径回报同样附执行短码
                    return false;
                }
                case StartupStepKinds.EndFlow:
                {
                    _log($"[槲寄生] {indent}「{display}」：终止启动流程");
                    Report(step, NodeRunState.Success, "已终止整条流程");
                    throw new FlowEndException();
                }
                case StartupStepKinds.TimerTrigger:
                {
                    if (!TimeOnly.TryParse(step.TriggerTime, out _))
                    {
                        _log($"[槲寄生] {indent}定时触发器「{display}」时间格式无效（{step.TriggerTime}），跳过");
                        return false;
                    }
                    if (step.FireSteps.Count == 0)
                    {
                        _log($"[槲寄生] {indent}定时触发器「{display}」的「到点执行」链为空，不挂载");
                        return false;
                    }
                    if (!TryMarkTriggerMounted(step, display, indent, ctx)) return true;
                    if (_armTimerWithSource is not null) _armTimerWithSource(step, ctx.SourceIntent!);
                    else _armTimer(step);
                    ctx.PassiveTriggerMounted = true;
                    return true;
                }
                case StartupStepKinds.Watchdog:
                {
                    if (!StartupStepKinds.IsWatchableKind(step.WatchKind))
                    {
                        _log($"[槲寄生] {indent}电子狗「{display}」的被盯条件类型无效（{step.WatchKind}），跳过");
                        return false;
                    }
                    // 空链也是合法的状态监控器：显示盯梢状态，不提交任何触发动作。
                    if (!TryMarkTriggerMounted(step, display, indent, ctx)) return true;
                    if (_armWatchdogWithSource is not null) _armWatchdogWithSource(step, ctx.SourceIntent!);
                    else _armWatchdog(step);
                    ctx.PassiveTriggerMounted = true;
                    return true;
                }
                case StartupStepKinds.LogTrigger:
                {
                    if (string.IsNullOrWhiteSpace(step.LogKeyword))
                    {
                        _log($"[槲寄生] {indent}日志触发器「{display}」未填写日志关键字，跳过");
                        return false;
                    }
                    if (step.FireSteps.Count == 0)
                    {
                        _log($"[槲寄生] {indent}日志触发器「{display}」的「触发执行」链为空，不挂载");
                        return false;
                    }
                    if (_armLogTrigger == null)
                    {
                        _log($"[槲寄生] {indent}日志触发器「{display}」的日志源不可用（宿主未接入日志流），跳过");
                        return false;
                    }
                    if (!TryMarkTriggerMounted(step, display, indent, ctx)) return true;
                    if (_armLogWithSource is not null) _armLogWithSource(step, ctx.SourceIntent!);
                    else _armLogTrigger(step);
                    ctx.PassiveTriggerMounted = true;
                    return true;
                }
                // 旧版遗留节点（目录已移除，旧配置仍可执行）
                case StartupStepKinds.StartGroup:
                {
                    if (string.IsNullOrWhiteSpace(step.TaskName))
                    {
                        _log($"[槲寄生] {indent}节点「{display}」未填写配置组名，跳过");
                        return false;
                    }
                    var r = await ExecuteBgiTaskCommitAsync(ctx, display, "start_group", new Dictionary<string, object> { ["groupName"] = step.TaskName });
                    _log($"[槲寄生] {indent}启动配置组「{step.TaskName}」（旧版节点）：{r.Message}");
                    return r.Status == "success";
                }
                case StartupStepKinds.StartOneClick:
                {
                    if (string.IsNullOrWhiteSpace(step.TaskName))
                    {
                        _log($"[槲寄生] {indent}节点「{display}」未填写一条龙名，跳过");
                        return false;
                    }
                    var r = await ExecuteBgiTaskCommitAsync(ctx, display, "start_oneclick", new Dictionary<string, object> { ["configName"] = step.TaskName });
                    _log($"[槲寄生] {indent}启动一条龙「{step.TaskName}」（旧版节点）：{r.Message}");
                    return r.Status == "success";
                }
                case StartupStepKinds.StartGame:
                case StartupStepKinds.StartProgram:
                {
                    if (step.Kind == StartupStepKinds.StartProgram && !string.IsNullOrWhiteSpace(step.WindowsUserName))
                    {
                        var result = await _userProgramLauncher(step.Path, step.Arguments, step.WindowsUserName.Trim(), ct);
                        _log($"[槲寄生] {indent}{result}");
                        return true;
                    }
                    return StartProcess(step, display, indent);
                }
                case StartupStepKinds.KillProgram:
                {
                    return KillProcess(step, display, indent);
                }
                case StartupStepKinds.RunCmd:
                {
                    if (string.IsNullOrWhiteSpace(step.Arguments))
                    {
                        _log($"[槲寄生] {indent}节点「{display}」未填写 CMD 命令，跳过");
                        return false;
                    }
                    var psi = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = "/c " + step.Arguments,
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden,
                    };
                    Process.Start(psi);
                    _log($"[槲寄生] {indent}已执行 CMD：{step.Arguments}");
                    return true;
                }
                case StartupStepKinds.Wait:
                {
                    var seconds = Math.Max(0, step.WaitSeconds);
                    _log($"[槲寄生] {indent}等待 {seconds} 秒…");
                    await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
                    return true;
                }
                default:
                    _log($"[槲寄生] {indent}未知动作类型 {step.Kind}，跳过");
                    return false;
            }
        }
        catch (FlowEndException)
        {
            throw; // 流程终止控制流，逐层展开
        }
        catch (HandoffCompletedException)
        {
            throw; // 移交终态控制流，逐层展开（R4.9 §7：绝不能被通用 catch 吞掉）
        }
        catch (StartupRoomSwitchException) { throw; } // 切房失败/未知不能按普通动作失败继续。
        catch (OperationCanceledException)
        {
            throw; // 取消是正常控制流，抛给 RunAsync 的调用方处理
        }
        catch (Exception ex)
        {
            ctx.FailureNote = ex.Message;
            _log($"[槲寄生] {indent}节点「{display}」执行异常：{ex.Message}");
            return false;
        }
    }

    private static string? BgiLaunchConfigurationError(StartupStep step)
    {
        if (step.NodeType != "action") return "启动 BGI 节点类型无效";
        if (!StartupBgiLaunchModes.IsKnown(step.BgiLaunchMode))
            return $"未知 BGI 启动方式「{step.BgiLaunchMode}」，未执行";
        if (StartupBgiLaunchModes.RequiresRestart(step.BgiLaunchMode))
        {
            var name = step.TaskName;
            if (string.IsNullOrWhiteSpace(name))
                return step.BgiLaunchMode == StartupBgiLaunchModes.Group ? "请选择配置组" : "请选择一条龙";
            // BGI 解析时会去除首尾空白和全局选项；不能把选择的名称改成另一任务或省略它（省略一条龙名称另有默认语义）。
            if (name != name.Trim() || name.Contains('\0') || name.Contains('\r') || name.Contains('\n')
                || ConfigTransferResources.IsBgiGlobalOption(name))
                return "所选任务名称无法作为明确的 BGI 命令行参数，请修改名称后重新选择";
        }
        if (step.BgiLaunchMode == StartupBgiLaunchModes.Workflow && string.IsNullOrWhiteSpace(step.TaskCenterFlowId))
            return $"{HandoffReasonCodes.ConfigMissing}：未配置目标任务中心流程";
        return null;
    }

    private static bool? ReadBgiProcessPresence()
    {
        if (!BgiProcessMonitor.TryGetCurrentSessionBgiProcessesStrict(out var processes, out _)) return null;
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private async Task<bool> ExecuteBgiLaunchAsync(StartupStep step, string display, string indent, CancellationToken ct, RunContext ctx)
    {
        // 在等待目录/关闭进程之前固定本次所选方式和参数；保存的非当前模式字段不能参与执行。
        if (BgiLaunchConfigurationError(step) is { } error)
        {
            ctx.FailureNote = error;
            return false;
        }
        var mode = step.BgiLaunchMode;
        var name = step.TaskName;
        var namedTask = StartupBgiLaunchModes.RequiresRestart(mode);
        var restart = namedTask || step.KillBeforeStart;
        var args = mode switch
        {
            StartupBgiLaunchModes.Normal => null,
            StartupBgiLaunchModes.Arguments => step.Arguments,
            StartupBgiLaunchModes.Group => "--startGroups " + ConfigTransferResources.QuoteArgument(name),
            StartupBgiLaunchModes.OneDragon => "startOneDragon " + ConfigTransferResources.QuoteArgument(name),
            _ => throw new InvalidOperationException("启动方式无效，未执行 BGI 启动")
        };
        void RequireActiveSource()
        {
            ct.ThrowIfCancellationRequested();
            if (ctx.SourceIntent?.Revoked == true) throw new OperationCanceledException("来源已撤销", ct);
        }
        RequireActiveSource();
        if (restart)
        {
            var running = _bgiProcessPresenceProbe();
            if (running is null)
            {
                ctx.FailureNote = "本会话 BGI 进程状态未确认，未执行重启";
                return false;
            }
            if (namedTask && running == true)
            {
                // 已有 BGI 时先尝试由实时目录精确核对名称，避免为已失效的目标关闭进程。
                // 冷启动不依赖 IPC；不为读取目录另行启动进程或切换任务。
                var catalog = _bgiCatalogProvider == null ? null : await _bgiCatalogProvider(ct);
                RequireActiveSource();
                if (catalog is not { ConfigGroups: not null, OneClickConfigs: not null } || !string.IsNullOrWhiteSpace(catalog.Error))
                {
                    ctx.FailureNote = "BGI 正在运行，但未能核对实时任务名称；未关闭或启动 BGI"
                        + (string.IsNullOrWhiteSpace(catalog?.Error) ? "" : "：" + catalog.Error);
                    return false;
                }
                var names = mode == StartupBgiLaunchModes.Group ? catalog.ConfigGroups : catalog.OneClickConfigs;
                if (!names.Contains(name, StringComparer.Ordinal))
                {
                    ctx.FailureNote = $"所选任务「{name}」已不存在，未关闭或启动 BGI";
                    return false;
                }
            }
            if (running == true)
            {
                RequireActiveSource();
                var stopped = await _bgiExecutor("kill_bgi", null);
                _log($"[槲寄生] {indent}启动前先关闭 BGI：{stopped.Message}");
                if (stopped.Status != "success")
                {
                    ctx.FailureNote = "关闭原 BGI 未成功，未发送启动请求：" + stopped.Message;
                    return false;
                }
            }
            RequireActiveSource();
            // kill_bgi 的受控终止本身已等待实际退出；再严格核对一次，不能把残留进程/枚举未知当成退净。
            if (_bgiProcessPresenceProbe() != false)
            {
                ctx.FailureNote = "未确认本会话 BGI 已全部退出，未发送启动请求";
                return false;
            }
        }

        var p = string.IsNullOrWhiteSpace(args) ? null : new Dictionary<string, object> { ["args"] = args };
        if (restart)
        {
            p ??= new();
            p["requireFreshStart"] = true;
        }
        RequireActiveSource();
        var taskArgs = namedTask || HasBgiTaskArgs(args);
        var result = taskArgs
            ? await ExecuteBgiTaskCommitAsync(ctx, display, "start_bgi", p)
            : await _bgiExecutor("start_bgi", p);
        _log($"[槲寄生] {indent}启动 BGI{(taskArgs ? "（带任务参数）" : "")}：{result.Message}");
        if (result.Status != "success") ctx.FailureNote = result.Message;
        else if (namedTask) _log($"[槲寄生] {indent}已提交任务「{name}」的启动请求，任务执行结果尚未确认");
        return result.Status == "success";
    }

    private async Task SwitchRoomAsync(StartupStep step, RunContext ctx, CancellationToken ct)
    {
        if (ctx.TaskCenterAccepted || ctx.SourceIntent?.LocalOnly == true)
            throw new StartupRoomSwitchException("当前启动来源无本机切房授权，或已移交任务中心");
        var action = FlowRoomAction.From(step, ctx.AssistantRoomIdentity);
        if (action.Error is { } error) throw new StartupRoomSwitchException(error);
        var switchRoom = _switchRoom ?? throw new StartupRoomSwitchException("助手切房入口未就绪");
        // Switching the assistant room is allowed before BGI starts; once a BGI stop fence
        // exists it must still be positively verified, never refreshed onto another process.
        await VerifySourceAsync(ctx, required: ctx.SourceIntent?.Authority is not null, ct, roomSwitch: true);
        var original = ctx.SourceIntent?.Authority;
        async Task Verify(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await VerifySourceAsync(ctx, required: original is not null, token, roomSwitch: true);
            if (ctx.SourceIntent?.Authority != original)
                throw new OperationCanceledException("原切房来源的 BGI 实例或停止授权已变化", token);
        }

        FlowRoomSwitchResult result;
        try { result = await switchRoom(action, Verify, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw new StartupRoomSwitchException("房间动作结果待核对：" + ex.Message); }
        if (result.Unknown || result.Success && string.IsNullOrWhiteSpace(result.Identity))
            throw new StartupRoomSwitchException("房间动作结果待核对：" + result.Message);
        ct.ThrowIfCancellationRequested();
        if (!result.Success) throw new StartupRoomSwitchException(result.Message);
        await Verify(ct);
        ctx.AssistantRoomIdentity = result.Identity;
        ctx.AssistantRoomSourceAuthority = original;
        _log("[槲寄生] " + result.Message);
    }

    /// <summary>「进入任务中心执行」移交（R4.9 §6/§7）：语义校验 → 混用守卫（主证据）→ 构建双重身份请求 → 委托回执 → 节点终态单处回报。</summary>
    private async Task<StartupHandoffResult> ExecuteHandoffAsync(StartupStep step, string display, string indent, CancellationToken ct, RunContext ctx)
    {
        // startBgi 的计划表方式只支持从头执行，旧 enterTaskCenter 节点继续消费自己的移交语义。
        var mode = step.Kind == StartupStepKinds.StartBgi ? StartupHandoffModes.Start : step.TaskCenterHandoffMode;
        var workflowId = step.TaskCenterFlowId;
        // 校验顺序与宿主 RegisterHandoffAsync 一致（三轮 重要5）：显式未知 mode 最先（终止链），空目标其次（旧配置兼容链继续）
        if (!StartupHandoffModes.IsKnown(mode))
        {
            var bad = StartupHandoffResult.Rejected(HandoffReasonCodes.UnsupportedMode,
                $"未支持的移交语义「{mode}」（支持 start/resume/armTrigger，不静默回落 start）");
            _log($"[槲寄生] {indent}移交被拒绝[{bad.ReasonCode}]：{bad.Reason}（执行 {ctx.ShortId}）");
            Report(step, NodeRunState.Failed, $"{bad.ReasonCode}：{bad.Reason}（执行 {ctx.ShortId}）");
            return bad;
        }
        if (string.IsNullOrWhiteSpace(workflowId))
        {
            // 空目标=旧配置兼容：不在这里 Report——返回 TerminateChain=false 的拒绝，由 RunChainAsync 经 FailureNote 单处回报（三轮 重要3）
            _log($"[槲寄生] {indent}「{display}」未配置目标任务中心流程，跳过移交（旧配置兼容，继续后续节点，执行 {ctx.ShortId}）");
            return StartupHandoffResult.Rejected(HandoffReasonCodes.ConfigMissing, "未配置目标任务中心流程");
        }
        if (ctx.TaskCenterAccepted)
        {
            var duplicate = StartupHandoffResult.Rejected(HandoffReasonCodes.MixedUsage, "本启动链已移交任务中心，未再次移交");
            Report(step, NodeRunState.Failed, duplicate.Reason);
            return duplicate;
        }
        // 混用检测（§6.1 主证据）：本执行已直接提交 BGI 任务 + start/resume → 拒绝；armTrigger 挂载等待不占槽位，不受限
        if (mode != StartupHandoffModes.ArmTrigger && ctx.BgiTaskCommitFacts.Count > 0)
        {
            var mixed = StartupHandoffResult.Rejected(HandoffReasonCodes.MixedUsage,
                $"本启动链已直接提交 BGI 任务（{string.Join("、", ctx.BgiTaskCommitFacts)}），与任务中心移交混用，请二选一");
            _log($"[槲寄生] {indent}移交被拒绝[{mixed.ReasonCode}]：{mixed.Reason}（执行 {ctx.ShortId}）");
            Report(step, NodeRunState.Failed, $"{mixed.ReasonCode}：{mixed.Reason}（执行 {ctx.ShortId}）");
            return mixed;
        }

        // 双重身份（§2）：ExecutionId=本次执行；IntentKey=计划出现（触发器=种类:实例:日程日；手动=每次新意图）
        if (ctx.SourceIntent?.LocalOnly == true)
            throw new OperationCanceledException("监控端来源不能移交任务中心", ct);
        await VerifySourceAsync(ctx, required: true, ct, roomSwitch: ctx.AssistantRoomSourceAuthority is not null);
        if (ctx.AssistantRoomSourceAuthority is not null && ctx.SourceIntent?.Authority != ctx.AssistantRoomSourceAuthority)
            throw new StartupRoomSwitchException("前置切房的原 BGI 停止授权已变化，未移交任务中心");
        StartupHandoffRequest CreateRequest() => new StartupHandoffRequest
        {
            StopAuthority = ctx.SourceIntent?.Authority,
            AssistantRoomIdentity = ctx.AssistantRoomIdentity,
            ExecutionId = ctx.ExecutionId,
            StepId = step.Id,
            TriggerKind = ctx.Trigger?.Kind,
            TriggerInstanceId = ctx.Trigger?.InstanceId,
            FireDate = ctx.Trigger?.OccurrenceKey,
            IntentKey = ctx.Trigger is { } trig
                ? $"{trig.Kind}:{trig.InstanceId}:{trig.OccurrenceKey}"
                : $"manual:{ctx.ExecutionId}",
            WorkflowId = workflowId,
            Mode = mode,
            IntentNote = display,
        };
        var request = CreateRequest();
        StartupHandoffResult result;
        try
        {
            var waiting = false;
            while (true)
            {
                if (request.AssistantRoomIdentity is { } identity && _roomIdentityCurrent?.Invoke(identity) != true)
                    throw new StartupRoomSwitchException("前置切房的目标连接已变化，未移交任务中心");
                result = await _enterTaskCenter(request, ct);
                if (result.ReasonCode == HandoffReasonCodes.AssistantRoomChanged)
                    throw new StartupRoomSwitchException(result.Reason ?? "前置切房身份不再有效，未移交任务中心");
                if (request.AssistantRoomIdentity is not null || ctx.SourceIntent?.AllowProcessRecovery != true || result.Outcome != HandoffOutcome.Rejected
                    || result.ReasonCode is not (HandoffReasonCodes.NotReady or HandoffReasonCodes.StatusUncertain)) break;
                if (!waiting) _log($"[槲寄生] 等待任务中心恢复：{result.Reason}（保留同一执行身份）");
                waiting = true;
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                await VerifySourceAsync(ctx, required: true, ct);
                request = CreateRequest();
            }
        }
        catch (OperationCanceledException)
        {
            throw; // 取消语义原样上传
        }
        catch (StartupRoomSwitchException) { throw; }
        catch (Exception ex)
        {
            // 委托异常=受理事实未决（可能已受理）——按 Rejected+终止链兜底，绝不假装成功
            result = StartupHandoffResult.Rejected(HandoffReasonCodes.HandoffError,
                $"移交通道异常：{ex.Message}（受理事实未决）");
        }

        if (result.Outcome == HandoffOutcome.Rejected)
        {
            _log($"[槲寄生] {indent}移交被拒绝[{result.ReasonCode}]：{result.Reason}（执行 {ctx.ShortId}）");
            // 三轮 重要3：链继续路径（TerminateChain=false，仅 ConfigMissing）不在此 Report——由 RunChainAsync 经 FailureNote 单处回报
            if (result.TerminateChain)
                Report(step, NodeRunState.Failed, $"{result.ReasonCode}：{result.Reason}（执行 {ctx.ShortId}）");
            return result;
        }
        if (result.Outcome == HandoffOutcome.AlreadyAccepted
            && result.ReasonCode is HandoffReasonCodes.Unknown or HandoffReasonCodes.NotReady)
        {
            var pending = result.ReasonCode == HandoffReasonCodes.Unknown ? "原运行结果待核对" : "原运行尚未继续";
            var note = $"同一计划此前已受理（运行 {result.RunId}），{pending}：{result.Reason}";
            _log($"[槲寄生] {indent}「{display}」{note}（执行 {ctx.ShortId}）");
            Report(step, NodeRunState.Failed, $"{note}（执行 {ctx.ShortId}）");
            return result;
        }
        // S4：保留宿主回执 Reason（含「受理≠执行成功/驱动激活受阻」等说明）+ 执行短码（§7/S10 并发可区分）
        var okNote = (result.Outcome == HandoffOutcome.Accepted
            ? $"已移交任务中心（运行 {result.RunId}），任务中心接管"
            : $"同一计划出现此前已受理（运行 {result.RunId}）")
            + (result.Reason is null ? "" : $"——{result.Reason}");
        _log($"[槲寄生] {indent}「{display}」{okNote}（执行 {ctx.ShortId}）");
        Report(step, NodeRunState.Success, $"{okNote}（执行 {ctx.ShortId}）");
        return result;
    }

    /// <summary>移交终态后终止启动链的日志文案（R4.9 §7）。</summary>
    private static string HandoffChainEndMessage(StartupHandoffResult r) => r.Outcome switch
    {
        HandoffOutcome.Accepted => "已移交任务中心，本次启动链到此终止（后续节点不再执行）",
        HandoffOutcome.AlreadyAccepted when r.ReasonCode == HandoffReasonCodes.Unknown =>
            "同一计划此前已受理，但原运行结果待核对，本次启动链到此终止（未重新发送任务）",
        HandoffOutcome.AlreadyAccepted when r.ReasonCode == HandoffReasonCodes.NotReady =>
            "同一计划此前已受理，但原运行尚未继续，本次启动链到此终止（原因见移交结果）",
        HandoffOutcome.AlreadyAccepted => "同一计划出现已受理，本次启动链到此终止（后续节点不再执行）",
        _ => $"移交被拒绝（{r.ReasonCode}），按策略终止本次启动链（后续节点不再执行）",
    };

    /// <summary>执行会直接提交 BGI 任务的命令并登记提交事实（R4.9 §6.1 混用检测主证据：成功或结果不确定均计，明确失败不计）。</summary>
    private async Task<CommandResult> ExecuteBgiTaskCommitAsync(RunContext ctx, string display, string cmd, Dictionary<string, object>? p)
    {
        if (ctx.TaskCenterAccepted)
            return new CommandResult { Status = "failed", ErrorCode = "mixed_usage",
                Message = "已移交任务中心，后续启动步骤不能直接提交另一 BGI 任务" };
        try
        {
            var r = await _bgiExecutor(cmd, p);
            if (r.Status == "success")
                ctx.BgiTaskCommitFacts.Add(cmd == "start_bgi"
                    ? $"节点「{display}」（{cmd} 启动请求已提交，任务执行未确认）"
                    : $"节点「{display}」（{cmd} 已受理）");
            else if (!IsProvenNotCommitted(r.ErrorCode))
                // R4.10 终审复核（重要4）：仅白名单（副作用前准入/合同拒绝）可证实未提交；
                // 空白码=无有效业务信封，非白名单码（result_unknown/quiesce_timeout/直通码等）=命令可能已送达已执行
                // （连接建立后传输失败 at-least-once，超时≠未执行，见 CommandExecutor 分层超时注释）——保守计入提交事实
                ctx.BgiTaskCommitFacts.Add($"节点「{display}」（{cmd} 结果不确定：{r.Message}）");
            // 白名单错误码 = 副作用前拒绝（确定未提交）——不计
            return r;
        }
        catch (Exception)
        {
            // IPC/执行异常=结果不确定（命令可能已送达）——保守计入提交事实，再按既有容错路径返回失败
            ctx.BgiTaskCommitFacts.Add($"节点「{display}」（{cmd} 结果不确定）");
            throw;
        }
    }

    /// <summary>
    /// 提交事实登记分类（纯函数，R4.10 终审复核 重要4）：仅副作用前准入/合同拒绝（白名单：过期未发送/能力拒绝/
    /// 起点索引不支持/批次占用/任务占用/已在运行/新进程启动前的枚举拒绝）可证实未提交 → true（不计入混用事实）；空白码（无有效业务信封）/
    /// result_unknown/quiesce_timeout/直通码/未知码 → false（保守计入不确定事实——混用守卫不得被绕过）。
    /// 与 BgiWorkflowExecutionBoundary.IsPreSideEffectRejection 同纪律、词表各自独立（本层为 v2/命令执行器码）。
    /// </summary>
    internal static bool IsProvenNotCommitted(string? errorCode)
        => errorCode is "request_expired" or "capability_required" or "legacy_start_index_not_supported"
            or "batch_busy" or "task_busy" or "task_already_running" or "bgi_process_unknown";

    /// <summary>BGI 启动参数是否可能直接提交任务（R4.9 §6.1）：按实际命令行 token 及全局选项过滤后的首个动词判定。
    /// 裸 start 仅启截图器，不计作任务；无法可靠解析的自定义参数仍按原样发送，但保守计入可能的提交事实。</summary>
    internal static bool HasBgiTaskArgs(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) return false;
        try
        {
            var first = ConfigTransferResources.ReadBgiCommandVerb(args);
            return first != null && (first.Contains("startOneDragon", StringComparison.OrdinalIgnoreCase)
                || first.Equals("startContinuousOneDragon", StringComparison.OrdinalIgnoreCase)
                || first.Equals("--startContinuousOneDragon", StringComparison.OrdinalIgnoreCase)
                || first.Equals("--startGroups", StringComparison.OrdinalIgnoreCase)
                || first.Equals("--TaskProgress", StringComparison.OrdinalIgnoreCase));
        }
        catch (InvalidDataException) { return true; }
    }

    private bool StartProcess(StartupStep step, string display, string indent)
    {
        if (string.IsNullOrWhiteSpace(step.Path))
        {
            _log($"[槲寄生] {indent}节点「{display}」未填写程序路径，跳过");
            return false;
        }
        if (!File.Exists(step.Path))
        {
            _log($"[槲寄生] {indent}节点「{display}」路径不存在：{step.Path}");
            return false;
        }
        var psi = new ProcessStartInfo
        {
            FileName = step.Path,
            Arguments = step.Arguments,
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(step.Path) ?? "",
        };
        Process.Start(psi);
        _log($"[槲寄生] {indent}已启动程序：{step.Path}{(string.IsNullOrWhiteSpace(step.Arguments) ? "" : $"（参数 {step.Arguments}）")}");
        return true;
    }

    /// <summary>按进程名强制结束当前会话的指定程序（与条件检测同口径：仅当前 Windows 会话，不碰其他用户/会话的同名进程）。</summary>
    private bool KillProcess(StartupStep step, string display, string indent)
    {
        if (string.IsNullOrWhiteSpace(step.ProcessName))
        {
            _log($"[槲寄生] {indent}节点「{display}」未填写进程名，跳过");
            return false;
        }
        var name = step.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? step.ProcessName[..^4]
            : step.ProcessName;
        var session = Process.GetCurrentProcess().SessionId;
        Process[] targets;
        try
        {
            targets = Process.GetProcessesByName(name).Where(p => p.SessionId == session).ToArray();
        }
        catch (Exception ex)
        {
            _log($"[槲寄生] {indent}枚举进程 {name} 失败：{ex.Message}");
            return false;
        }
        if (targets.Length == 0)
        {
            _log($"[槲寄生] {indent}进程 {name} 当前会话中不存在，无需关闭");
            return true;
        }
        var killed = 0;
        foreach (var p in targets)
        {
            try
            {
                p.Kill();
                killed++;
            }
            catch (Exception ex)
            {
                _log($"[槲寄生] {indent}结束进程 {name}（PID {p.Id}）失败：{ex.Message}");
            }
            finally
            {
                p.Dispose();
            }
        }
        _log($"[槲寄生] {indent}已结束进程 {name} ×{killed}/{targets.Length}");
        return killed == targets.Length;
    }

    // ================= 进程检测（全部按当前 Windows 会话过滤） =================

    internal static bool IsGameRunning(int? targetSession = null, bool strict = false, bool includeCloud = false)
    {
        try
        {
            var session = targetSession ?? Process.GetCurrentProcess().SessionId;
            foreach (var name in includeCloud ? PurchaseGameProcessNames : GameProcessNames)
            {
                var processes = Process.GetProcessesByName(name);
                try { if (processes.Any(p => p.SessionId == session)) return true; }
                finally { foreach (var process in processes) process.Dispose(); }
            }
        }
        catch
        {
            if (strict) throw;
            // 本会话保留既有容错；跨会话异常由 ReadConditionAsync 转换为未知。
        }
        return false;
    }

    private static bool IsProcessRunning(string processName)
    {
        var name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;
        var session = Process.GetCurrentProcess().SessionId;
        try
        {
            return Process.GetProcessesByName(name).Any(p => p.SessionId == session);
        }
        catch
        {
            return false;
        }
    }
}
