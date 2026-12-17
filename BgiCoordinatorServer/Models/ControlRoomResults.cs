namespace BgiCoordinatorServer.Models;

public sealed record ControlRoomResult(bool Success, string Reason = "");
public sealed record ControlRoomCreateResult(bool Success, string RoomCode = "", string Reason = "",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? NicknamesSaved = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? RoomType = null, bool Created = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool Rebuilt { get; init; }
}
public sealed record ControlRoomPlayersResult(bool Success, string Reason = "", ControlRoomPlayersUpdate? PlayersUpdate = null);
public sealed record ControlRoomLeaveResult(bool Success, bool Busy = false, string Reason = "", bool PurchaseCompletionStopped = false);
public sealed record ControlRoomAccessResult(bool Success, bool Busy = false, bool Joined = false, string Reason = "",
    string? RoomInstanceId = null);
