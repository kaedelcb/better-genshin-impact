using BetterGenshinImpact.GameTask.AutoPathing.Model;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>连续疾冲只把前进键交给紧邻的普通路点；不跨目标、等待、重试或其他路线。由寻路主循环独占。</summary>
internal sealed class VaresaForwardHandoff
{
    private Waypoint? _next;
    private VaresaHurryState? _legacy;

    internal bool Pending => _next != null;
    internal bool Matches(Waypoint waypoint) => ReferenceEquals(_next, waypoint);

    internal static bool CanCarry(string travelMode, Waypoint current, Waypoint? next, double? nextDistance,
        string? activeAvatar, bool dashConfirmed, bool forwardDown, bool safeBoundary, bool turnTooSharp) =>
        activeAvatar == "瓦雷莎" && dashConfirmed && forwardDown && safeBoundary && !turnTooSharp &&
        TeapotRelayDecisions.CanContinue(travelMode, current, next, nextDistance);

    internal void Arm(Waypoint next, VaresaHurryState? legacy)
    {
        _next = next;
        _legacy = legacy;
    }

    // Claim only after the next point has a valid fresh frame/position and will actually keep W pressed.
    internal bool TryClaim(Waypoint waypoint, out VaresaHurryState? legacy)
    {
        legacy = null;
        if (!Matches(waypoint)) return false;
        legacy = _legacy;
        Clear();
        return true;
    }

    // Caller releases mapped forward key when a pending handoff is abandoned; never releases on a successful claim.
    internal bool Clear()
    {
        bool wasPending = Pending;
        _next = null;
        _legacy = null;
        return wasPending;
    }
}
