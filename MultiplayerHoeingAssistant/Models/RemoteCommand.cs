namespace MultiplayerHoeingAssistant.Models;

public class RemoteCommand
{
    public string RoomCode { get; set; } = string.Empty;
    public string Cmd { get; set; } = string.Empty;
    public string Sender { get; set; } = string.Empty;
    public string SenderUid { get; set; } = string.Empty;
    public List<string> Target { get; set; } = [];
    /// <summary>仅远程中心使用：精确绑定执行端实例，避免同 UID 双开误投。</summary>
    public string? TargetInstanceId { get; set; }
    public string CommandId { get; set; } = string.Empty;
    public string Timestamp { get; set; } = string.Empty;
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public Dictionary<string, object>? Params { get; set; }
    // 只供本地小号管理的“关闭游戏”使用，不能从网络指定。
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool KeepBgiRunning { get; init; }
}
