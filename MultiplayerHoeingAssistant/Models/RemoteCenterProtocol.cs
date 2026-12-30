using System.Text.Json;
using System.Security.Cryptography;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Models;

/// <summary>监控端与执行端共用的中心请求。两种传输只负责送达，执行端负责全部读写和运行。</summary>
public sealed class RemoteCenterRequest
{
    public const int CurrentVersion = 1;
    public int Version { get; set; } = CurrentVersion;
    public string Operation { get; set; } = "";
    public string TargetInstanceId { get; set; } = "";
    public string? ExpectedMachineId { get; set; }
    public string? PayloadJson { get; set; }
    public string? ExpectedRevision { get; set; }
    public int? FlowEditVersion { get; set; }
}

public sealed class RemoteCenterReply
{
    public int Version { get; set; } = RemoteCenterRequest.CurrentVersion;
    public string TargetInstanceId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
    public string? PayloadJson { get; set; }
    public string? Revision { get; set; }
    public string? OperationId { get; set; }

    public static RemoteCenterReply Ok(object? data = null, string? revision = null, string message = "") => new()
    {
        Status = "ok", Message = message,
        PayloadJson = data is null ? null : JsonSerializer.Serialize(data), Revision = revision
    };

    public static RemoteCenterReply Rejected(string message) => new() { Status = "rejected", Message = message };
    public static RemoteCenterReply Unknown(string operationId, string message) => new()
    { Status = "unknown", OperationId = operationId, Message = message };
}

public static class RemoteCenterProtocol
{
    public const string RequestCommand = "center.request";
    public const string ReplyCommand = "center.data";
    public const string PayloadKey = "centerPayload";

    public static string? PayloadOf(RemoteCommand command)
        => command.Params?.GetValueOrDefault(PayloadKey)?.ToString();

    internal static string QuickStartRevision(QuickStartSettings settings) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(settings)));

    internal static string RequestFingerprint(RemoteCommand command, RemoteCenterRequest request)
        => Convert.ToHexString(SHA256.HashData(request.ExpectedMachineId is not null ? JsonSerializer.SerializeToUtf8Bytes(new
        {
            command.RoomCode, command.SenderUid, request.Version, request.TargetInstanceId, request.ExpectedMachineId,
            request.Operation, request.ExpectedRevision, request.PayloadJson, request.FlowEditVersion
        }) : request.FlowEditVersion is null ? JsonSerializer.SerializeToUtf8Bytes(new
        {
            command.RoomCode, command.SenderUid,
            request.Version, request.TargetInstanceId, request.Operation,
            request.ExpectedRevision, request.PayloadJson
        }) : JsonSerializer.SerializeToUtf8Bytes(new
        {
            command.RoomCode, command.SenderUid,
            request.Version, request.TargetInstanceId, request.Operation,
            request.ExpectedRevision, request.PayloadJson, request.FlowEditVersion
        })));

    internal static bool CanSaveFlow(RemoteCenterRequest request, WorkflowDocument incoming, WorkflowDocument? current)
        => request.FlowEditVersion == 1 || !incoming.Nodes.Any(IsComposition) && (current is null || !current.Nodes.Any(IsComposition));

    // Older editors drop the launch-mode field when serializing. New modes may keep inactive legacy arguments,
    // so allowing that write could change which task is executed. Reuse the existing editor-version handshake.
    internal static bool ContainsBgiLaunchModes(IEnumerable<StartupStep> steps)
        => steps.Any(s => (s.Kind == StartupStepKinds.StartBgi && s.BgiLaunchMode != StartupBgiLaunchModes.Arguments)
            || ContainsBgiLaunchModes(s.TrueSteps) || ContainsBgiLaunchModes(s.FalseSteps) || ContainsBgiLaunchModes(s.FireSteps));

    internal static bool CanSaveStartup(RemoteCenterRequest request, StartupFlowConfig incoming, StartupFlowConfig current)
        => request.FlowEditVersion == 1 || !ContainsBgiLaunchModes(incoming.Steps) && !ContainsBgiLaunchModes(current.Steps);
    private static bool IsComposition(WorkflowNode node) => node.Kind is "control.flow" or "control.lanes";

    public static RemoteCommand Request(string roomCode, string senderUid, string senderName,
        string targetUid, RemoteCenterRequest request, string? commandId = null) => new()
    {
        Cmd = RequestCommand, RoomCode = roomCode, SenderUid = senderUid, Sender = senderName,
        Target = [targetUid], TargetInstanceId = request.TargetInstanceId,
        CommandId = commandId ?? Guid.NewGuid().ToString("N"),
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(20),
        Params = new Dictionary<string, object> { [PayloadKey] = JsonSerializer.Serialize(request) }
    };

    public static RemoteCommand Reply(RemoteCommand source, string executorUid, string executorName,
        RemoteCenterReply reply) => new()
    {
        Cmd = ReplyCommand, RoomCode = source.RoomCode, SenderUid = executorUid, Sender = executorName,
        Target = [source.SenderUid], CommandId = source.CommandId,
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(20),
        Params = new Dictionary<string, object> { [PayloadKey] = JsonSerializer.Serialize(reply) }
    };
}

public sealed class RemoteCenterTarget
{
    public string PlayerUid { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public string ClientInstanceId { get; set; } = "";
    public string MachineId { get; set; } = "";
    public bool Online { get; set; }
    public bool ForceLocal { get; set; }
    public string Label => $"{PlayerName} · {PlayerUid} · {ClientInstanceId[..Math.Min(8, ClientInstanceId.Length)]}";
    public override string ToString() => Label;
}

public sealed class RemoteStartupSnapshot
{
    // 旧执行端不提供快速启动，监控端不能用自己的配置代替。
    public QuickStartSettings? QuickStart { get; set; }
    public bool HasPendingQuickStart { get; set; }
    public bool StartupBgiLaunchModesV1 { get; set; }
    public RegisterBankSnapshot? Registers { get; set; }
    public StartupFlowConfig Config { get; set; } = new();
    public string? Revision { get; set; }
    public List<StartupFlowScheme> Schemes { get; set; } = [];
    public string? SchemesRevision { get; set; }
    public bool IsRunning { get; set; }
    public string StatusText { get; set; } = "";
    public bool AutoLaunchOnBoot { get; set; }
    public int AutoLaunchOnBootModeIndex { get; set; }
    public string? AutoLaunchRevision { get; set; }
    public bool? HideBgi { get; set; }
    public List<string> Timers { get; set; } = [];
    public List<string> Watchdogs { get; set; } = [];
    public List<string> LogTriggers { get; set; } = [];
    public List<RemoteTriggerInfo> Triggers { get; set; } = [];
    public UnifiedTriggerSnapshot? UnifiedTriggers { get; set; }
    public List<RemotePromptInfo> Prompts { get; set; } = [];
    public List<RemotePromptInfo> TaskPrompts { get; set; } = [];
    public List<RemoteNodeRunState> NodeStates { get; set; } = [];
}

public sealed record RemoteTriggerInfo(string RuntimeId, string Kind, string Text,
    StartupStep? Step = null, string? Note = null);
public sealed record RemoteNodeRunState(string StepId, NodeRunState State, string Note);
public sealed record RemotePromptInfo(string RuntimeId, string Message,
    string YesPreview, string NoPreview, int RemainingSeconds, string Source = "startup");

public sealed class RemoteStartupStatusSnapshot
{
    public RegisterBankSnapshot? Registers { get; set; }
    public bool IsRunning { get; set; }
    public string StatusText { get; set; } = "";
    public List<RemoteTriggerInfo> Triggers { get; set; } = [];
    public UnifiedTriggerSnapshot? UnifiedTriggers { get; set; }
    public List<RemotePromptInfo> Prompts { get; set; } = [];
    public List<RemotePromptInfo> TaskPrompts { get; set; } = [];
    public List<RemoteNodeRunState>? NodeStates { get; set; }
}

public sealed class RemoteTaskListSnapshot
{
    public List<StartupStep> AllowedTaskPrograms { get; set; } = [];
    /// <summary>执行端当前本机时刻（含时区偏移）；旧端缺省为空，不以缓存目录时间代替。</summary>
    public DateTimeOffset? ServerTime { get; set; }
    public List<WorkflowCatalogEntry> Flows { get; set; } = [];
    public List<WorkflowRunRecord> Active { get; set; } = [];
    public List<WorkflowRunRecord> History { get; set; } = [];
    /// <summary>执行端确认已清除当前路径展示的运行；历史事实仍保留。</summary>
    public HashSet<string> ClearedRunTraceIds { get; set; } = new(StringComparer.Ordinal);
    public ResourceCatalogSnapshot Catalog { get; set; } = new();
    public List<TaskCenterResourceEntry> StoredResourceEntries { get; set; } = [];
    public List<WorkflowDeletionReceipt> Deleted { get; set; } = [];
    public Dictionary<string, WorkflowSnapshot> ActiveFlowSnapshots { get; set; } = new(StringComparer.Ordinal);
    public List<string> DrivingWorkflowIds { get; set; } = [];
}

/// <summary>真实挂载的只读投影；旧 Triggers 继续仅表示启动中心。</summary>
public sealed class UnifiedTriggerSnapshot
{
    public int Version { get; init; } = 1;
    public string Epoch { get; init; } = "";
    public long Sequence { get; init; }
    public DateTimeOffset CapturedAtUtc { get; init; }
    public bool TaskCenterAvailable { get; init; } = true;
    public List<UnifiedTriggerInfo> Items { get; init; } = [];
}

public sealed record UnifiedTriggerInfo(string RuntimeId, string Source, string Kind, string Text,
    string? Note = null, StartupStep? Step = null, string? WorkflowId = null, string? RunId = null,
    string? FlowNodeId = null, string? StepId = null, bool CanCancel = true, bool IsRootTimer = false)
{
    public string Key => Source + ":" + RuntimeId;
}
public sealed record TaskTriggerCancelArgs(string RuntimeId, string RunId);
