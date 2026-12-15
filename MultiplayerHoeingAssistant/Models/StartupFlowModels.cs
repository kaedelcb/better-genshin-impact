using System.Text.Json.Serialization;

namespace MultiplayerHoeingAssistant.Models;

/// <summary>
/// 启动流程节点的运行态（执行路径可视化用，纯运行态不持久化）。
/// 每次执行前重置为 None；执行中由 StartupFlowRunner 逐节点回报。
/// </summary>
public enum NodeRunState
{
    /// <summary>本次执行尚未走到。</summary>
    None,
    /// <summary>正在执行。</summary>
    Running,
    /// <summary>动作执行成功。</summary>
    Success,
    /// <summary>动作执行失败或结果未确认；是否终止后继由节点策略决定。</summary>
    Failed,
    /// <summary>节点已禁用，被跳过。</summary>
    Skipped,
    /// <summary>条件判断成立，走「是」分支。</summary>
    CondTrue,
    /// <summary>条件判断不成立，走「否」分支。</summary>
    CondFalse,
    /// <summary>任务中心步骤已确认受理，未等待目标完成。</summary>
    Accepted,
    /// <summary>任务中心步骤结束了限时等待，实际进度见运行记录。</summary>
    WaitEnded,
    /// <summary>仅中断工作流等待，原小号指令的结果未确认。</summary>
    WaitCancelled,
}

/// <summary>
/// 槲寄生 · 启动中心——启动流程配置（助手启动后 → 进入任务中心前的环境准备动作链）。
/// 持久化到 %APPDATA%/NexusBGI/startup-flow.json（按 Windows 用户隔离，不走 SignalR 同步）。
/// 序列化风格与 AssistConfig 一致（System.Text.Json + camelCase）。
/// </summary>
public class StartupFlowConfig
{
    /// <summary>助手启动完成后是否自动执行一遍启动流程。</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = false;

    [JsonPropertyName("automaticStopAuthority")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkflowStopAuthorityRecord? AutomaticStopAuthority { get; set; }

    /// <summary>用户明确开启自动启动的持久意图；与某次 BGI 进程的运行授权分开保存。</summary>
    [JsonPropertyName("automaticAuthorization")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StartupAutomaticAuthorization? AutomaticAuthorization { get; set; }

    /// <summary>自动执行前的延迟秒数（等 SignalR/IPC 稳定，默认 5 秒）。</summary>
    [JsonPropertyName("delaySeconds")]
    public int DelaySeconds { get; set; } = 5;

    /// <summary>主流程节点链（顺序即执行顺序；条件节点内嵌是/否子链）。</summary>
    [JsonPropertyName("steps")]
    public List<StartupStep> Steps { get; set; } = [];

    /// <summary>执行时自动展开实际走到的分支（默认开；未走到的分支保持折叠并灰显）。</summary>
    [JsonPropertyName("autoExpandBranch")]
    public bool AutoExpandBranch { get; set; } = true;
}

public sealed record StartupAutomaticAuthorization(string IntentId, long IntentTimestamp, bool Revoked = false)
{
    public static StartupAutomaticAuthorization FromExplicit(StartupSourceIntent source)
        => new(source.IntentId, source.IntentTimestamp);
}

/// <summary>
/// 槲寄生 · 启动中心——已保存的方案快照（命名保存整份启动流程配置，改坏了可一键恢复）。
/// 列表持久化到 %APPDATA%/NexusBGI/startup-flow-schemes.json（与主配置同目录，按 Windows 用户隔离）。
/// </summary>
public class StartupFlowScheme
{
    /// <summary>方案名（用户命名；同名保存视为覆盖更新）。</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>保存时间（本机时间，列表展示用）。</summary>
    [JsonPropertyName("savedAt")]
    public DateTime SavedAt { get; set; } = DateTime.Now;

    /// <summary>完整配置快照（深拷贝，与当前配置互不影响）。</summary>
    [JsonPropertyName("config")]
    public StartupFlowConfig Config { get; set; } = new();
}

/// <summary>
/// 启动流程节点。NodeType 区分「条件判断」与「动作」两大类；
/// Kind 是具体类型键（见 StartupStepKinds 目录）；参数采用扁平字段（按 Kind 取用对应字段），
/// 新增节点类型不需要改序列化格式。
///
/// 分支模型（2026-09-08 二轮）：条件节点带 TrueSteps/FalseSteps 两条子链，
/// 判断成立走「是」链、不成立走「否」链，子链执行完后回到父链继续（分支汇合）；
/// 子链可再嵌套条件，形成树形流程图。旧版 OnFail（终止/跳过/忽略）字段已被分支取代，废弃不序列化。
/// </summary>
public class StartupStep
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>"condition"=条件判断 / "action"=动作。</summary>
    [JsonPropertyName("nodeType")]
    public string NodeType { get; set; } = "action";

    /// <summary>节点类型键，见 StartupStepKinds。</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    /// <summary>用户可改的显示名（空时 UI 显示类型默认名）。</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>是否启用（禁用的节点执行时跳过，UI 半透明显示）。</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    // ===== 分支（仅条件节点使用） =====

    /// <summary>条件成立（是）时执行的子链。</summary>
    [JsonPropertyName("trueSteps")]
    public List<StartupStep> TrueSteps { get; set; } = [];

    /// <summary>条件不成立（否）时执行的子链。</summary>
    [JsonPropertyName("falseSteps")]
    public List<StartupStep> FalseSteps { get; set; } = [];

    /// <summary>到点执行的子链（timerTrigger 用；流程跑到该节点时挂载定时器，到点执行此链）。
    /// watchdog 复用此字段作为「触发执行」子链（条件由不成立变成立时执行）。
    /// logTrigger 复用此字段作为「触发执行」子链（日志命中关键字时执行）。</summary>
    [JsonPropertyName("fireSteps")]
    public List<StartupStep> FireSteps { get; set; } = [];

    /// <summary>设置节点专用；与任务中心后续复用相同的十位写入合同。</summary>
    [JsonPropertyName("registerWrite")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RegisterWriteSettings? RegisterWrite { get; set; }

    /// <summary>判断节点专用；只读取，不写入。</summary>
    [JsonPropertyName("registerCondition")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RegisterConditionSettings? RegisterCondition { get; set; }

    // ===== 条件判断参数 =====

    /// <summary>期望处于运行状态（bgiRunning/gameRunning/processRunning/bgiTaskRunning 用）：true=正在运行（在跑任务）才通过，false=未运行（空闲）才通过。
    /// bgiTaskName 复用此字段作为匹配方向：true=任务名包含匹配文本才通过（默认），false=不包含才通过（BGI 空闲/无任务在跑也算不包含）。</summary>
    [JsonPropertyName("expectRunning")]
    public bool ExpectRunning { get; set; } = true;

    /// <summary>指定进程名（processRunning 用，可带或不带 .exe）。</summary>
    [JsonPropertyName("processName")]
    public string ProcessName { get; set; } = "";

    /// <summary>时间区间起点 HH:mm（timeRange 用）。</summary>
    [JsonPropertyName("timeStart")]
    public string TimeStart { get; set; } = "00:00";

    /// <summary>时间区间终点 HH:mm（timeRange 用；起点&gt;终点表示跨零点）。</summary>
    [JsonPropertyName("timeEnd")]
    public string TimeEnd { get; set; } = "23:59";

    /// <summary>星期集合（weekday 用；1=周一 … 7=周日）。</summary>
    [JsonPropertyName("weekdays")]
    public List<int> Weekdays { get; set; } = [];

    /// <summary>弹窗提示内容（manualConfirm 用；空时显示节点名）。</summary>
    [JsonPropertyName("confirmMessage")]
    public string ConfirmMessage { get; set; } = "";

    /// <summary>超时秒数（manualConfirm 用；0=不限时等人点）。</summary>
    [JsonPropertyName("confirmTimeoutSeconds")]
    public int ConfirmTimeoutSeconds { get; set; } = 60;

    /// <summary>超时后自动走的分支（manualConfirm 用）：true=走「是」，false=走「否」。</summary>
    [JsonPropertyName("confirmTimeoutGoTrue")]
    public bool ConfirmTimeoutGoTrue { get; set; } = false;

    // ===== 动作参数 =====

    /// <summary>程序路径（startGame/startProgram 用）。</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    /// <summary>启动参数 / CMD 命令文本（startGame/startProgram/runCmd 用）。</summary>
    [JsonPropertyName("arguments")]
    public string Arguments { get; set; } = "";

    /// <summary>startBgi 启动方式。旧配置缺失该字段时保留原手填参数行为。</summary>
    [JsonPropertyName("bgiLaunchMode")]
    public string BgiLaunchMode { get; set; } = StartupBgiLaunchModes.Arguments;

    [JsonIgnore]
    public bool IsTaskCenterHandoff => Kind == StartupStepKinds.EnterTaskCenter
        || (Kind == StartupStepKinds.StartBgi && BgiLaunchMode == StartupBgiLaunchModes.Workflow);

    /// <summary>第三方程序的目标 Windows 账号；留空沿用当前账号，填写时只使用该账号已登录的交互会话。</summary>
    [JsonPropertyName("windowsUserName")]
    public string WindowsUserName { get; set; } = "";

    /// <summary>等待秒数（wait 用）。</summary>
    [JsonPropertyName("waitSeconds")]
    public int WaitSeconds { get; set; } = 10;

    /// <summary>切换助手房间的本机档案 ID；不按名称或房间号回退。</summary>
    [JsonPropertyName("roomProfileId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RoomProfileId { get; set; }

    /// <summary>按执行端档案名选择房间。与本机档案 ID 互斥，不作为失效 ID 的回退。</summary>
    [JsonPropertyName("targetRoomName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetRoomName { get; set; }

    /// <summary>任务中心流程专用。其余步骤保持原序列化形状。</summary>
    [JsonPropertyName("managedHolders")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkflowHolderSettings? ManagedHolders { get; set; }

    /// <summary>触发时间 HH:mm（timerTrigger 用；今天的该时刻已过则顺延到明天）。</summary>
    [JsonPropertyName("triggerTime")]
    public string TriggerTime { get; set; } = "08:00";

    /// <summary>是否每天重复触发（timerTrigger 用；false=只触发一次）。</summary>
    [JsonPropertyName("repeatDaily")]
    public bool RepeatDaily { get; set; } = false;

    // ===== 电子狗参数（watchdog 用；被盯条件的参数复用上方的条件参数字段） =====

    /// <summary>被盯的条件类型（watchdog 用），取值限 <see cref="StartupStepKinds.WatchableKinds"/>。</summary>
    [JsonPropertyName("watchKind")]
    public string WatchKind { get; set; } = StartupStepKinds.BgiTaskRunning;

    /// <summary>检测间隔秒数（watchdog 用；下限 1 秒）。防抖按 WatchConfirmSeconds×WatchConfirmTimes 配置复核，
    /// 等效确认延迟 ≈ 间隔（发现事件）+ 复核秒数×复核次数（默认 1s×1 ≈ 1 秒）。</summary>
    [JsonPropertyName("watchIntervalSeconds")]
    public int WatchIntervalSeconds { get; set; } = 30;

    /// <summary>触发后行为（watchdog 用）：true=触发后继续循环（默认，条件每次由不成立变成立都触发）；
    /// false=触发后停止（触发一次后自动撤下）。编辑器以「触发后：继续循环/停止」下拉呈现。
    /// logTrigger 复用此字段：true=循环触发（默认，执行完触发链后继续盯日志，命中再次触发）；false=触发一次后停止（自动撤下）。</summary>
    [JsonPropertyName("watchRepeat")]
    public bool WatchRepeat { get; set; } = true;

    /// <summary>防抖复核的间隔秒数（watchdog 用）：发现新状态后每隔这么久复核一轮。默认 1 秒。</summary>
    [JsonPropertyName("watchConfirmSeconds")]
    public int WatchConfirmSeconds { get; set; } = 1;

    /// <summary>防抖复核的次数（watchdog 用）：全部复核轮一致为新状态才认定翻转。默认 1 次。</summary>
    [JsonPropertyName("watchConfirmTimes")]
    public int WatchConfirmTimes { get; set; } = 1;

    /// <summary>普通启动/自定义参数模式：启动前是否关闭本会话 BGI，使启动参数生效。
    /// 配置组、一条龙模式必须先关闭旧进程；计划表模式由任务中心接管，不读取本字段。</summary>
    [JsonPropertyName("killBeforeStart")]
    public bool KillBeforeStart { get; set; } = false;

    /// <summary>状态来源：本会话（默认）、按 BGI 启动顺序、按 Windows 用户名/SID。</summary>
    [JsonPropertyName("statusSource")]
    public string StatusSource { get; set; } = StartupStatusSource.CurrentSession;

    /// <summary>按启动顺序选择的逻辑序号，1 开始。</summary>
    [JsonPropertyName("statusTargetOrder")]
    public int StatusTargetOrder { get; set; } = 1;

    /// <summary>按用户名选择时的 Windows 用户名。</summary>
    [JsonPropertyName("statusTargetUser")]
    public string StatusTargetUser { get; set; } = "";

    /// <summary>startBgi 的配置组/一条龙名称，或计划表的保存显示名称（计划表执行使用 TaskCenterFlowId）。
    /// bgiTaskName 条件复用此字段存匹配文本；旧 startGroup/startOneClick 节点仍使用此字段。</summary>
    [JsonPropertyName("taskName")]
    public string TaskName { get; set; } = "";

    /// <summary>任务中心触发范围：flow / task / round。启动中心忽略。</summary>
    [JsonPropertyName("triggerScope")]
    public string TriggerScope { get; set; } = "round";
    [JsonPropertyName("targetNodeId")]
    public string TargetNodeId { get; set; } = "";
    [JsonPropertyName("beforeAttemptSteps")]
    public List<StartupStep> BeforeAttemptSteps { get; set; } = [];

    // ===== 日志触发器参数（logTrigger 用；触发子链复用 FireSteps，循环/停止复用 WatchRepeat） =====

    /// <summary>日志关键字（logTrigger 用）：挂载后本机 BGI 新日志任一条目的正文/来源/异常段包含该文本即触发
    /// （不区分大小写，纯文本包含匹配）。只盯挂载之后产生的新日志，不回扫历史。</summary>
    [JsonPropertyName("logKeyword")]
    public string LogKeyword { get; set; } = "";

    // ===== 任务中心移交参数（enterTaskCenter / startBgi 的计划表模式） =====

    /// <summary>目标任务中心流程稳定身份（WorkflowId）。空 = 未配置，不移交（节点 Failed、链继续）。</summary>
    [JsonPropertyName("taskCenterFlowId")]
    public string TaskCenterFlowId { get; set; } = "";

    /// <summary>enterTaskCenter 移交语义（R4.9 §4）：start（默认，立即执行）/ resume（恢复既有运行）/ armTrigger（挂载流程触发器）。
    /// 显式未知值运行时响亮拒绝（Rejected UnsupportedMode，不静默回落 start）；startBgi 计划表模式固定从头执行。</summary>
    [JsonPropertyName("taskCenterHandoffMode")]
    public string TaskCenterHandoffMode { get; set; } = "start";

    /// <summary>enterTaskCenter 明确受理后继续辅助启动步骤；旧配置默认终止，保留既有行为。startBgi 计划表模式不读取本字段。</summary>
    [JsonPropertyName("continueAfterTaskCenterHandoff")]
    public bool ContinueAfterTaskCenterHandoff { get; set; }

    /// <summary>跳转目标节点的稳定身份（jumpTo 用，指向 <see cref="Id"/>）。空或目标已删除 = 运行时节点失败、链继续。</summary>
    [JsonPropertyName("jumpTargetId")]
    public string JumpTargetId { get; set; } = "";
}

/// <summary>启动流程节点编号：按「节点 → 是分支 → 否分支 → 触发链」先序遍历从 1 编号。
/// 编号只用于显示，增删节点后会重排；跳转关系保存的是节点 Id，不受编号变化影响。</summary>
public static class StartupStepNumbering
{
    /// <summary>节点实际生效的子链（与执行器、流程图、网页 mtChains 同口径：条件看是/否，三种触发器看触发链）。</summary>
    public static IEnumerable<List<StartupStep>> ChildChains(StartupStep s)
    {
        if (s.NodeType == "condition")
        {
            yield return s.TrueSteps;
            yield return s.FalseSteps;
        }
        else if (s.Kind is StartupStepKinds.TimerTrigger or StartupStepKinds.Watchdog or StartupStepKinds.LogTrigger)
        {
            yield return s.FireSteps;
        }
    }

    /// <summary>只遍历主链及条件的是/否子链，不进入后台触发链。</summary>
    internal static IEnumerable<StartupStep> OrdinarySteps(IEnumerable<StartupStep> chain)
    {
        foreach (var step in chain)
        {
            yield return step;
            if (step.NodeType == "condition")
                foreach (var child in OrdinarySteps(step.TrueSteps.Concat(step.FalseSteps))) yield return child;
        }
    }

    public static Dictionary<string, int> Build(IEnumerable<StartupStep> root)
    {
        var map = new Dictionary<string, int>();
        void Walk(IEnumerable<StartupStep> chain)
        {
            foreach (var s in chain)
            {
                map.TryAdd(s.Id, map.Count + 1);
                foreach (var c in ChildChains(s)) Walk(c);
            }
        }
        Walk(root);
        return map;
    }

    /// <summary>链（含各层子链）里是否有指定 Id 的节点。</summary>
    public static bool Contains(IEnumerable<StartupStep> chain, string id)
        => chain.Any(s => s.Id == id || ChildChains(s).Any(c => Contains(c, id)));

    /// <summary>跳转到 targetId 是否会再次走到 jumpId 自己（目标所在链从目标起的剩余部分含跳转节点）。</summary>
    public static bool JumpWouldLoop(IReadOnlyList<StartupStep> root, string jumpId, string targetId)
        => Locate(root, targetId) is { } hit && Contains(hit.Chain.Skip(hit.Index), jumpId);

    /// <summary>在整棵树里按 Id 找节点所在链与下标；找不到返回 null。</summary>
    public static (IReadOnlyList<StartupStep> Chain, int Index)? Locate(IReadOnlyList<StartupStep> chain, string id)
    {
        for (var i = 0; i < chain.Count; i++)
        {
            var s = chain[i];
            if (s.Id == id) return (chain, i);
            foreach (var c in ChildChains(s))
                if (Locate(c, id) is { } hit) return hit;
        }
        return null;
    }
}

/// <summary>
/// 启动流程节点类型目录。Key 即 StartupStep.Kind；新增类型时在此加目录项，
/// 并在 StartupFlowRunner 加执行分支、MistletoePage 编辑器加字段区。
/// 启动中心定位：起 BGI/游戏/三方程序/CMD/等待等环境准备；startBgi 可选定一个直接启动的任务，
/// 具体任务序列仍由任务中心计划表负责。
/// </summary>
public static class StartupStatusSource
{
    public const string CurrentSession = "currentSession";
    public const string StartupOrder = "startupOrder";
    public const string UserName = "userName";

    public static readonly string[] All = [CurrentSession, StartupOrder, UserName];
}

public sealed record FlowRoomAction(string? ProfileId, string? Name, bool Online, string? ExpectedIdentity = null)
{
    public static FlowRoomAction From(StartupStep step, string? expectedIdentity = null)
        => new(step.RoomProfileId, step.TargetRoomName?.Trim(), step.Kind == StartupStepKinds.NotifyOnline, expectedIdentity);

    public bool HasTarget => !string.IsNullOrWhiteSpace(ProfileId) || !string.IsNullOrWhiteSpace(Name);
    public string? Error => !string.IsNullOrWhiteSpace(ProfileId) && !string.IsNullOrWhiteSpace(Name)
        ? "房间档案 ID 和名称不能同时指定"
        : !Online && !HasTarget ? "切换助手房间必须选择目标房间档案" : null;

    public string Describe(string? display = null)
    {
        var target = display ?? (string.IsNullOrWhiteSpace(Name) ? "已选房间" : Name);
        return Error ?? (Online ? HasTarget ? $"切换到{target}并上线" : "在当前房间上线" : $"等待{target}就绪");
    }
}

public delegate Task<FlowRoomSwitchResult> FlowRoomActionHandler(FlowRoomAction action,
    Func<CancellationToken, Task> verifySource, CancellationToken ct);

/// <summary>流程只消费业务终态；Identity 是不落盘的已就绪连接身份。</summary>
public sealed record FlowRoomSwitchResult(bool Success, bool Unknown, string Message, string? Identity = null)
{
    internal bool RetryableSourceUnavailable { get; init; }
}

/// <summary>两个本机流程编辑器只消费档案 ID 与展示文本。</summary>
public sealed record RoomSwitchChoice(string Id, string Display, string? Name = null)
{
    public override string ToString() => Display;
}

/// <summary>startBgi 节点的持久化启动方式。显式未知值由执行器拒绝，不退回原参数。</summary>
public static class StartupBgiLaunchModes
{
    public const string Normal = "normal";
    public const string Arguments = "arguments";
    public const string Group = "group";
    public const string OneDragon = "onedragon";
    public const string Workflow = "workflow";

    public static readonly string[] All = [Normal, Arguments, Group, OneDragon, Workflow];

    public static bool IsKnown(string? mode) => mode is Normal or Arguments or Group or OneDragon or Workflow;
    public static bool RequiresRestart(string? mode) => mode is Group or OneDragon;
}

public static class StartupStepKinds
{
    // ---- 条件判断 ----
    public const string TimeRange = "timeRange";
    public const string Weekday = "weekday";
    public const string BgiRunning = "bgiRunning";
    public const string GameRunning = "gameRunning";
    public const string ProcessRunning = "processRunning";
    /// <summary>BGI 任务状态：按 BGI 当前是否有任务在执行分两支（读 10s 状态快照，任务级判断，区别于进程级的 bgiRunning）。</summary>
    public const string BgiTaskRunning = "bgiTaskRunning";
    /// <summary>BGI 当前任务名：当前任务名/配置组名包含指定文本走「是」分支（读同一份状态快照）。</summary>
    public const string BgiTaskName = "bgiTaskName";
    /// <summary>人工确认：弹窗由人点「是/否」决定走哪条分支；可设超时，超时自动走预设分支。</summary>
    public const string ManualConfirm = "manualConfirm";

    public const string JudgeRegister = "judgeRegister";

    // ---- 动作 ----
    public const string SetRegister = "setRegister";
    public const string StartBgi = "startBgi";
    public const string StopBgi = "stopBgi";
    public const string StartGame = "startGame";
    public const string StartProgram = "startProgram";
    public const string KillProgram = "killProgram";
    public const string RunCmd = "runCmd";
    public const string Wait = "wait";
    public const string SwitchAssistantRoom = "switchAssistantRoom";
    public const string NotifyOnline = "notifyOnline";
    public static bool IsRoomAction(string kind) => kind is SwitchAssistantRoom or NotifyOnline;
    // 只加入 TaskFlowNodeCatalog，不出现在启动中心的动作库。
    public const string ManageHolders = "manageHolders";
    internal static readonly KindInfo ManageHoldersInfo = new(ManageHolders, "action", "小号管理", "▶",
        "启动或关闭指定房间的小号，也可以取消启动或关闭请求");
    /// <summary>进入任务中心执行：流程走到此节点，携带双重身份向任务中心宿主移交（R4.9；受理成功/已受理即终止本启动链）。</summary>
    public const string EnterTaskCenter = "enterTaskCenter";
    /// <summary>结束流程：立即终止整条启动流程（含所有外层链）。</summary>
    public const string EndFlow = "endFlow";
    /// <summary>定时触发器：流程跑到此节点时挂载定时器，到指定时间执行 FireSteps 子链；定时中页面显示状态、可取消。</summary>
    public const string TimerTrigger = "timerTrigger";
    /// <summary>电子狗：流程跑到此节点时挂载循环检测，每 N 秒求值一次被盯条件，
    /// 条件由不成立变成立（边沿）时执行 FireSteps 子链；盯梢中页面显示状态、可查看流程、可取消。</summary>
    public const string Watchdog = "watchdog";
    /// <summary>日志触发器：流程跑到此节点时挂载日志监听，本机 BGI 新日志命中关键字时执行 FireSteps 子链；
    /// 默认循环触发（执行完触发链后继续盯），可改为触发一次后停止；监听中页面显示状态、可查看流程、可取消。</summary>
    public const string LogTrigger = "logTrigger";
    /// <summary>跳转：链尾节点。执行目标节点及其所在链的后续节点，然后结束跳转所在的这条链
    /// （外层链照常继续）；带循环检测与嵌套层数上限。</summary>
    public const string JumpTo = "jumpTo";

    /// <summary>链尾节点：之后不能再有节点（结束流程 / 跳转）。</summary>
    public static bool IsChainTerminal(string kind) => kind is EndFlow or JumpTo;

    // ---- 旧版遗留（不在目录中，Runner 保留执行分支兼容旧配置） ----
    public const string StartGroup = "startGroup";
    public const string StartOneClick = "startOneClick";

    public sealed record KindInfo(string Key, string NodeType, string DisplayName, string Icon, string Description);

    /// <summary>全部可选节点类型（目录顺序即「添加节点」弹层的展示顺序）。</summary>
    public static readonly KindInfo[] All =
    [
        // 条件判断
        new(TimeRange, "condition", "时间区间", "◇", "当前时间落在起止时间之间走「是」分支，否则走「否」分支（支持跨零点）"),
        new(Weekday, "condition", "星期判断", "◇", "今天属于勾选的星期走「是」分支，否则走「否」分支"),
        new(BgiRunning, "condition", "BGI 进程状态", "◇", "按当前会话的 BGI 是否正在运行分两支"),
        new(GameRunning, "condition", "游戏进程状态", "◇", "按当前会话的原神是否正在运行分两支"),
        new(ProcessRunning, "condition", "指定进程状态", "◇", "按任意进程名是否存在分两支（可用来等第三方工具）"),
        new(BgiTaskRunning, "condition", "BGI 任务状态", "◇", "按 BGI 当前是否有任务在执行分两支（读任务状态快照，区别于「BGI 进程状态」只查进程）"),
        new(BgiTaskName, "condition", "BGI 当前任务名", "◇", "BGI 当前任务名/配置组名包含指定文本走「是」分支（读任务状态快照）"),
        new(JudgeRegister, "condition", "判断寄存器", "◇", "只读取选中寄存器，按全部或任一条件走是/否分支"),
        new(ManualConfirm, "condition", "人工确认", "◇", "弹窗由人点「是/否」决定走哪条分支，弹窗列出两条分支的后续动作；可设超时自动走向"),
        // 动作
        new(SetRegister, "action", "设置寄存器", "▶", "对10位寄存器分别保持、置0或置1；只设置，不判断"),
        new(StartBgi, "action", "启动 BGI", "▶", "普通启动、自定义参数、启动指定配置组或一条龙，或从头执行指定任务中心计划表"),
        new(StopBgi, "action", "关闭 BGI", "▶", "强制结束当前会话的 BGI 进程"),
        new(StartGame, "action", "启动游戏", "▶", "按路径启动原神（Yuanshen.exe / GenshinImpact.exe）"),
        new(StartProgram, "action", "启动第三方程序", "▶", "按路径启动任意程序，可带参数"),
        new(KillProgram, "action", "关闭程序", "▶", "按进程名强制结束当前会话的指定程序（如第三方工具）"),
        new(RunCmd, "action", "执行 CMD 命令", "▶", "以 cmd /c 隐藏窗口执行一条命令，不等待结果"),
        new(Wait, "action", "等待", "▶", "流程内延时 N 秒（等程序就绪时常用）"),
        new(NotifyOnline, "action", "联机锄地上线", "▶", "默认在当前房间上线，也可先切到指定房间。收到上线登记确认后继续"),
        new(SwitchAssistantRoom, "action", "切换助手房间", "▶", "选择本机房间档案；目标房间就绪后才继续。仅支持主链和普通条件分支"),
        new(EnterTaskCenter, "action", "进入任务中心执行", "➤", "环境准备完毕，移交任务中心受理并接管执行（受理成功后终止本启动链；目标流程与移交语义在节点参数里设置）"),
        new(TimerTrigger, "action", "定时触发器", "⏰", "挂载定时器，到指定时间执行「到点执行」子链；定时中显示状态、可随时取消"),
        new(Watchdog, "action", "电子狗", "🐕", "循环盯梢：每 N 秒检查条件，由不成立变成立时执行「触发执行」子链；触发后默认继续循环，可改为触发后停止；防抖复核可调，挂载时已成立则确认后触发一次"),
        new(LogTrigger, "action", "日志触发器", "📜", "盯本机 BGI 新日志：日志中出现关键字时执行「触发执行」子链；默认循环触发（执行完触发链后继续盯，命中再次触发），可改为触发一次后停止；只盯挂载后的新日志"),
        new(JumpTo, "action", "跳转", "↪", "接到指定编号的节点：执行它及它后面的节点，本分支到此结束（必须是链的最后一个节点）；用于把空分支接到别处已有的节点（如定时触发器）"),
        new(EndFlow, "action", "结束流程", "■", "立即终止整条启动流程（常用于「否」分支收尾）"),
    ];

    /// <summary>电子狗可盯的条件类型（数组顺序即编辑器下拉框顺序）。
    /// timeRange/weekday 已由定时触发器与星期条件覆盖，manualConfirm 是交互弹窗、不适合无人值守循环。</summary>
    public static readonly string[] WatchableKinds = [BgiRunning, GameRunning, ProcessRunning, BgiTaskRunning, BgiTaskName];

    /// <summary>该类型键是否可作为电子狗的被盯条件。</summary>
    public static bool IsWatchableKind(string kind) => WatchableKinds.Contains(kind);

    public static KindInfo? Find(string kind) => kind == ManageHolders ? ManageHoldersInfo : All.FirstOrDefault(k => k.Key == kind);

    /// <summary>按类型键创建一个新节点（带合理默认值）。</summary>
    public static StartupStep Create(string kind)
    {
        var info = Find(kind);
        var step = new StartupStep
        {
            NodeType = info?.NodeType ?? "action",
            Kind = kind,
        };
        switch (kind)
        {
            case SetRegister:
                step.RegisterWrite = new();
                break;
            case JudgeRegister:
                step.RegisterCondition = new();
                break;
            case Weekday:
                step.Weekdays = [1, 2, 3, 4, 5, 6, 7];
                break;
            case ProcessRunning:
                step.ProcessName = "notepad";
                break;
            case ManualConfirm:
                step.ConfirmTimeoutSeconds = 60;
                step.ConfirmTimeoutGoTrue = false;
                break;
            case StartBgi:
                // 既有配置的缺省值仍由 StartupStep 保持 arguments；新建节点从普通启动开始。
                step.BgiLaunchMode = StartupBgiLaunchModes.Normal;
                break;
            case KillProgram:
                step.ProcessName = "";
                break;
            case RunCmd:
                step.Arguments = "echo hello";
                break;
            case ManageHolders:
                step.ManagedHolders = new() { Operation = "start", Uids = [] };
                break;
            case Wait:
                step.WaitSeconds = 10;
                break;
            case TimerTrigger:
                step.TriggerTime = "08:00";
                break;
            case Watchdog:
                step.WatchKind = BgiTaskRunning;
                step.ExpectRunning = true;
                step.WatchIntervalSeconds = 30;
                step.WatchRepeat = true;
                break;
            case LogTrigger:
                step.LogKeyword = "";
                step.WatchRepeat = true; // 默认循环触发
                break;
        }
        return step;
    }
}
