namespace MultiplayerHoeingAssistant.Models;

internal sealed record MemberRoomSwitchRequest(RoomSwitchCompletion? Room, bool Online);

internal sealed record MemberRoomSwitchReply(string Status, string Message, RoomSwitchCompletion[]? Choices = null);
