using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

public sealed record CoordinatedBatchSnapshot(string BatchId, int Generation, int Index, int Attempt,
    long Revision, string Phase, string Reason)
{
    public IReadOnlyList<string> MissingRegistrationUids { get; init; } = [];
    public string Protocol { get; init; } = "";
    public string Source { get; init; } = "";
    public string RequestId { get; init; } = "";
    public string QuickCommandKey { get; init; } = "";
    public IReadOnlyList<string> ParticipantUids { get; init; } = [];
    public IReadOnlyDictionary<string, int> IntentGenerations { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, IReadOnlyList<CoordinatedHoeingBinding>> Bindings { get; init; }
        = new Dictionary<string, IReadOnlyList<CoordinatedHoeingBinding>>();
    // 冻结受理时各成员上报的有效动作。手动未勾选完成动作的批次不消费此字典。
    public IReadOnlyDictionary<string, CoordinatedCompletionAction> ConfirmedCompletionActions { get; init; }
        = new Dictionary<string, CoordinatedCompletionAction>();
    public IReadOnlyList<CoordinatedHoeingMember> Members { get; init; } = [];
    public bool StateContinuation { get; init; }
    public bool PriorityRecovery { get; init; }
    public bool EarlyHoeingCompletion { get; init; }
    public bool UseCompletionActions { get; init; }
    public bool CleanupComplete { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionRulesJson { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RestartProof { get; init; }

    /// <summary>执行端冻结完整本机策略后，与受理的动作核对；不得从 Start 摘要重建房间配置。</summary>
    public bool MatchesRoomSwitchCompletion(string uid, TaskConflictPolicySettings settings)
        => CoordinatedCompletionAction.MatchesRoomSwitchConfirmation(
            ConfirmedCompletionActions?.GetValueOrDefault(uid), CoordinatedCompletionAction.FromSettings(settings));
}

// 仅在原批次循环中使用。断线前的 running 不能代替重连后对同一作业的再次观察。
internal sealed class HoeingRestartConfirmation
{
    private readonly HashSet<string> _groups = new(StringComparer.Ordinal);
    private (int Index, int Attempt) _item = (-1, -1);
    private string? _proof, _connection, _confirmingConnection;
    private long _received;
    private string _evidence = "pending";

    internal void CheckGroup(string group, JsonElement tasks)
    {
        _groups.Remove(group);
        var enabled = tasks.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object
            && t.TryGetProperty("enabled", out var flag) && flag.ValueKind == JsonValueKind.True).Take(2).ToArray();
        if (enabled.Length == 1 && enabled[0].TryGetProperty("name", out var name)
            && name.ValueKind == JsonValueKind.String && name.GetString() is "锄地一条龙（联机）" or "锄地一条龙")
            _groups.Add(group);
    }

    internal void Observe(int index, int attempt, BgiTaskQueueStatus job, bool exact)
    {
        if (_item != (index, attempt)) return;
        _evidence = "pending";
        if (!exact || job.Cancelled || job.StopRequested || job.HoeingEvidence is not
            { IsValid: true, PlannedNativeCount: 1, Started: 1, Completed: 0, Cancelled: 0 } native) return;
        if (job.Status == "running" && native.Active == 1 && !native.Sealed) _evidence = "active";
        if (job.Status == "failed" && job.ExecutionExitConfirmed && native.MatchesTerminal(job)
            && native.JobResult == "Failed" && native.Failed == 1 && job.ErrorCode is "hoeing_incomplete" or "task_start_failed")
            _evidence = "incomplete";
    }

    internal (bool Request, string? Proof, string? Evidence) BeforeUpdate(string group, int index, int attempt,
        string connection, string result)
    {
        if (!_groups.Contains(group)) return default;
        if (_item != (index, attempt))
        {
            _item = (index, attempt);
            _proof = null;
            _evidence = "pending";
        }
        if (_proof is null || _connection == connection)
            return (_proof is null || Environment.TickCount64 - _received > 60_000, null, null);
        if (result == "failed" && _evidence == "incomplete") return (false, _proof, _evidence);
        if (result != "") return default;
        var current = _confirmingConnection == connection ? _evidence : "pending";
        _confirmingConnection = connection;
        _evidence = "pending"; // 等待期间每次确认都必须有新观察。
        return (false, _proof, current);
    }

    internal void Accept(CoordinatedBatchSnapshot reply, string connection)
    {
        if (reply.Phase != "running" || _item != (reply.Index, reply.Attempt)) { _proof = null; return; }
        _connection = connection;
        if (string.IsNullOrEmpty(reply.RestartProof)) return;
        _proof = reply.RestartProof;
        _received = Environment.TickCount64;
    }
}

public sealed record CoordinatedHoeingBinding(string Name, string Type);
public sealed record CoordinatedHoeingMember(string Uid, string Stage, string Reason)
{
    public string Result { get; init; } = "";
    public bool HoeingFinished { get; init; }
}

public sealed record CoordinatedBatchResetResult
{
    public string ResetId { get; init; } = "";
    public bool OnlineAfterReset { get; init; }
    public bool Found { get; init; }
    public string BatchId { get; init; } = "";
    public int Generation { get; init; }
    public string Phase { get; init; } = "";
    public string Reason { get; init; } = "";
    public IReadOnlyList<string> TargetUids { get; init; } = [];
    public IReadOnlyList<string> MissingRegistrationUids { get; init; } = [];
}

/// <summary>成员已有“绑定”完成动作的只读展示与确认摘要，不传房间登录凭据、也不作为执行配置。</summary>
public sealed record CoordinatedCompletionAction(string Policy, string TaskType, string TaskName, int Priority,
    string StartMode = "default", string StartTaskId = "", string StartTaskName = "", string ConfigRevision = "", string WorkflowId = "",
    string TargetName = "", string TargetRoomCode = "", bool RunAfterSwitch = false, string ActionRevision = "", bool DirectOnline = false)
{
    public bool IsValid()
    {
        var validShape = Policy is "resume" or "stop" or "runSpecified" or "switchRoom"
            && TaskType is "group" or "onedragon" or "workflow" && TaskName != null && TaskName.Length <= 1024
            && StartMode is "default" or "beginning" or "node"
            && StartTaskId != null && StartTaskName != null && ConfigRevision != null && WorkflowId != null
            && StartTaskId.Length <= 1024 && StartTaskName.Length <= 1024 && ConfigRevision.Length <= 1024 && WorkflowId.Length <= 1024;
        if (!validShape || DirectOnline && (Policy != "switchRoom" || RunAfterSwitch)) return false;
        if (Policy == "switchRoom")
        {
            if (string.IsNullOrWhiteSpace(TargetName) || TargetName.Length > 1024
                || string.IsNullOrWhiteSpace(TargetRoomCode) || TargetRoomCode.Length > 1024
                || ActionRevision is not { Length: 67 } || !ActionRevision.StartsWith("v1:", StringComparison.Ordinal)
                || !ActionRevision[3..].All(Uri.IsHexDigit)) return false;
            if (!RunAfterSwitch) return true;
            // 新后继任务没有隐式旧入口：必须冻结具体任务、起点和目录修订。
            if (string.IsNullOrWhiteSpace(TaskName) || string.IsNullOrWhiteSpace(ConfigRevision)
                || (TaskType == "workflow" ? string.IsNullOrWhiteSpace(WorkflowId) : WorkflowId.Length > 0)) return false;
            return StartMode switch
            {
                "beginning" => StartTaskId.Length == 0 && StartTaskName.Length == 0,
                "node" => !string.IsNullOrWhiteSpace(StartTaskId) && !string.IsNullOrWhiteSpace(StartTaskName),
                _ => false
            };
        }
        return Policy != "runSpecified" || !string.IsNullOrWhiteSpace(TaskName)
            && (StartMode == "default" || !string.IsNullOrWhiteSpace(ConfigRevision))
            && (StartMode != "node" || !string.IsNullOrWhiteSpace(StartTaskId))
            && (TaskType != "workflow" || StartMode != "default" && !string.IsNullOrWhiteSpace(WorkflowId));
    }

    private string SpecifiedDescription => $"执行{(TaskType == "workflow" ? "计划表" : TaskType == "onedragon" ? "一条龙" : "配置组")}「{TaskName}」"
        + (StartMode == "beginning" ? "（从头）" : StartMode == "node" ? $"（从「{StartTaskName}」）" : "");

    [JsonIgnore]
    public string Description => Policy == "switchRoom"
        ? $"切换助手房间{(string.IsNullOrWhiteSpace(TargetName) ? "（未选择目标）" : $"「{TargetName} · {TargetRoomCode}」")}"
            + (DirectOnline ? "，切换成功后直接上线" : RunAfterSwitch ? $"，切换成功后{SpecifiedDescription}（优先级 {Priority}）" : "，切换成功后待命")
            + (!IsValid() ? "（配置无效，请核对）" : "")
        : !IsValid() ? "动作配置不完整"
        : Policy == "resume" ? "恢复原任务"
        : Policy == "stop" ? "锄完停止"
        : SpecifiedDescription;

    /// <summary>任何一侧涉及切房，必须显式确认同一完整有效动作；原三种动作不新增版本限制。</summary>
    public static bool MatchesRoomSwitchConfirmation(CoordinatedCompletionAction? confirmed, CoordinatedCompletionAction? actual)
    {
        if (confirmed?.Policy != "switchRoom" && actual?.Policy != "switchRoom") return true;
        return confirmed?.Policy == "switchRoom" && actual?.Policy == "switchRoom"
            && confirmed.IsValid() && actual.IsValid()
            && (confirmed with { TargetName = "" }) == (actual with { TargetName = "" });
    }

    public static CoordinatedCompletionAction FromSettings(TaskConflictPolicySettings settings, AssistConfig? config = null)
    {
        var action = new CoordinatedCompletionAction(
            settings.RoomSwitch != null ? "switchRoom" : settings.Policy switch
            {
                TaskConflictPolicy.Resume => "resume", TaskConflictPolicy.RunSpecified => "runSpecified", _ => "stop"
            },
            settings.SpecifiedTaskType ?? "group", settings.SpecifiedTaskName?.Trim() ?? "", settings.SpecifiedTaskPriority,
            settings.SpecifiedStartMode ?? "default", settings.SpecifiedStartTaskId ?? "", settings.SpecifiedStartTaskName ?? "",
            settings.SpecifiedConfigRevision ?? "", settings.SpecifiedWorkflowId ?? "");
        if (settings.RoomSwitch is not { } room) return action;
        var targetName = room.TargetName;
        var matchesConfig = config == null || (config.ActiveRoomProfileId == room.SourceProfileId
            && room.MatchesSource(config) && room.MatchesTarget(config)
            && RoomServerAddress.Same(config.ServerUrl, room.SourceServerUrl) && config.EffectiveRoomCode == room.SourceRoomCode);
        if (config != null && matchesConfig)
            targetName = config.RoomProfiles.Single(p => p is not null && p.Id == room.TargetProfileId).Name;
        action = action with
        {
            TargetName = string.IsNullOrWhiteSpace(targetName) ? room.TargetRoomCode ?? "" : targetName,
            TargetRoomCode = room.TargetRoomCode ?? "", RunAfterSwitch = room.RunAfterSwitch, DirectOnline = room.DirectOnline
        };
        if (!room.RunAfterSwitch)
            action = action with { TaskType = "group", TaskName = "", Priority = 0, StartMode = "default",
                StartTaskId = "", StartTaskName = "", ConfigRevision = "", WorkflowId = "" };
        if (!matchesConfig || !room.IsValid || settings.Policy != TaskConflictPolicy.Stop
            || !RoomServerAddress.TryNormalize(room.SourceServerUrl, out var sourceServer)
            || !RoomServerAddress.TryNormalize(room.TargetServerUrl, out var targetServer)) return action;

        // 只对实际执行语义生成确定性修订；房间显示名变化不改变稳定关系，待命不消费隐藏的旧任务字段。
        // 摘要从不包含密码、登录票据或配置文件内容，只有任务本身已确认的目录修订。
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            room.SourceProfileId, sourceServer, room.SourceRoomCode,
            room.TargetProfileId, targetServer, room.TargetRoomCode,
            // 保留旧动作的布尔序列化，确保已确认的旧批次修订仍能匹配。
            RunAfterSwitch = room.DirectOnline ? (object)"directOnline" : action.RunAfterSwitch,
            action.TaskType, action.TaskName, action.Priority, action.StartMode,
            action.StartTaskId, action.StartTaskName, action.ConfigRevision, action.WorkflowId
        });
        return action with { ActionRevision = "v1:" + Convert.ToHexString(SHA256.HashData(bytes)) };
    }
}
