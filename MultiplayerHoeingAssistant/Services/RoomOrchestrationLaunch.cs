using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>冻结的后继任务授权；独立于原联机接管票据，并且只对已确认的新房间有效。</summary>
internal sealed record RoomOrchestrationLaunch(string IntentId, TaskConflictPolicySettings Policy,
    BgiEpoch Epoch, long StopVersion, long IntentTimestamp, string RoomIdentity)
{
    // 由本机编排保留的原团购指令编号，普通锄地切房不走团购轮候。
    internal bool IsPurchase => IntentId.StartsWith("room-orch-purchase-", StringComparison.Ordinal);
    internal Action? BeforeWriting { get; init; }
    internal Func<bool>? IsUnwritten { get; init; }
    internal string? WireRoomIdentity { get; init; }
}
