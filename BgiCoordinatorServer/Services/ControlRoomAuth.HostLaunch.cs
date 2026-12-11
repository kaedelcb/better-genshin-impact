namespace BgiCoordinatorServer.Services;

public sealed partial class ControlRoomAuth
{
    // Deterministic room codes can be reused after deletion; a new registration has a new salt.
    internal string? GetHostLaunchScope(string room)
    {
        lock (_gate)
            return Load().TryGetValue(room, out var registration) && !registration.Deleted
                ? $"{room}:{registration.Salt}" : null;
    }
}
