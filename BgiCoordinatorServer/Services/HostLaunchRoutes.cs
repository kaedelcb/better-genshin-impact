namespace BgiCoordinatorServer.Services;

internal static class HostLaunchRoutes
{
    internal static void MapHostLaunch(this WebApplication app)
    {
        app.MapPost("/api/host-launch/pair", (Mistletoe.Shared.HostLaunchPairRequest request, HostLaunchBroker broker)
            => broker.Pair(request) is { } reply ? Results.Ok(reply) : Results.BadRequest());
        app.MapPost("/api/host-launch/{id}/unpair", (string id, HttpRequest request, HostLaunchBroker broker) =>
        {
            var authorization = request.Headers.Authorization.ToString();
            return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && broker.Unpair(id, authorization[7..])
                ? Results.NoContent() : Results.Unauthorized();
        });
        app.MapPost("/api/host-launch/{id}/poll", (string id, Mistletoe.Shared.HostLaunchPoll poll,
            HttpRequest request, HostLaunchBroker broker, RoomOperations rooms) =>
        {
            var authorization = request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Results.Unauthorized();
            var token = authorization[7..];
            if (broker.AuthenticatedScope(id, token) is not { } scope || !rooms.RefreshHolderLaunch(scope))
                return Results.Unauthorized();
            return broker.Poll(id, token, poll) is { } reply ? Results.Ok(reply) : Results.Unauthorized();
        });
        app.MapPost("/api/host-launch/{id}/logs", (string id, Mistletoe.Shared.HostLogBlock block,
            HttpRequest request, HostLaunchBroker broker, ControlRoomAuth auth) =>
        {
            var authorization = request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Results.Unauthorized();
            var token = authorization[7..];
            if (broker.AuthenticatedScope(id, token) is not { } scope) return Results.Unauthorized();
            var code = scope.Split(':', 2)[0];
            if (auth.GetHostLaunchScope(code) != scope) return Results.Unauthorized();
            return broker.ReceiveLog(id, token, block, auth.LogBackupAllowed(code)) ? Results.NoContent() : Results.BadRequest();
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(160 * 1024));
    }
}
