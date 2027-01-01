using System.Net;
using System.Security.Claims;
using System.Text.Json;
using BgiCoordinatorServer.Services;
using BgiCoordinatorServer.Services.Team;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class TeamSquareHttpTests
{
    private const string Site = "https://team.example.invalid";
    private const string AdminScheme = CookieAuthenticationDefaults.AuthenticationScheme;

    [Fact]
    public async Task DisabledTeamRoutesDoNotInitializeTheDatabase()
    {
        await using var http = new InProcessHttp(enabled: false);
        var probe = await http.Send("GET", "/api/team/available");
        Assert.Equal(200, probe.Status);
        Assert.False(probe.Json.GetProperty("enabled").GetBoolean());
        Assert.Equal(503, (await http.Send("GET", "/api/team/public")).Status);
        Assert.Equal(503, (await http.Send("GET", "/team/post/fixture")).Status);
        Assert.Equal(200, (await http.Send("GET", "/unrelated")).Status);
        Assert.False(Directory.Exists(http.DataRoot));
    }

    [Fact]
    public async Task PublicMemberAndAdminRoutesUseTheirOwnCookiesAndAntiforgeryTokens()
    {
        await using var http = new InProcessHttp(enabled: true);
        var member = new CookieContainer();
        var admin = new CookieContainer();
        var credentials = new TeamLogin("fixture-member", "fixture-password-only", "fixture-member@example.invalid", true);

        Assert.Equal(200, (await http.Send("GET", "/api/team/public")).Status);
        Assert.Equal(401, (await http.Send("GET", "/api/team/me")).Status);
        Assert.Equal(401, (await http.Send("GET", "/api/admin/team/settings")).Status);
        var guestToken = await http.Csrf("/api/team/csrf", member);
        await http.IssueAdminCookie(admin);
        Assert.Equal(JsonValueKind.Null, (await http.Send("GET", "/api/team/session", admin)).Json.GetProperty("user").ValueKind);
        Assert.Equal(401, (await http.Send("GET", "/api/team/me", admin)).Status);

        var settings = await http.Send("GET", "/api/admin/team/settings", admin);
        Assert.Equal(200, settings.Status);
        Assert.Contains("no-store", settings.CacheControl, StringComparison.Ordinal);
        Assert.False(settings.Json.GetProperty("registerOpen").GetBoolean());
        var update = new TeamSettingsInput(true, 50, 3, "测试公告", settings.Json.GetProperty("version").GetInt64());
        var adminToken = await http.Csrf("/api/admin/team/csrf", admin);
        Assert.Equal(403, (await http.Send("PUT", "/api/admin/team/settings", admin, update, guestToken)).Status);
        Assert.Equal(200, (await http.Send("PUT", "/api/admin/team/settings", admin, update, adminToken)).Status);

        Assert.Equal(403, (await http.Send("POST", "/api/team/register", member, credentials)).Status);
        Assert.Equal(403, (await http.Send("POST", "/api/team/register", member, credentials, guestToken, "https://other.example.invalid")).Status);
        Assert.Equal(403, (await http.Send("POST", "/api/team/register", member, credentials, adminToken)).Status);
        var signup = await http.Send("POST", "/api/team/register", member, credentials, guestToken);
        Assert.Equal(200, signup.Status);
        Assert.Equal("fixture-member", signup.Json.GetProperty("user").GetProperty("username").GetString());
        var teamCookie = Assert.IsType<Cookie>(member.GetCookies(new Uri(Site))["NexusTeam"]);
        Assert.True(teamCookie.Secure);
        Assert.True(teamCookie.HttpOnly);
        Assert.Equal(200, (await http.Send("GET", "/api/team/me", member)).Status);
        Assert.Equal(401, (await http.Send("GET", "/api/admin/team/settings", member)).Status);
        Assert.Equal(302, (await http.Send("GET", "/admin/team", member)).Status);

        await http.IssueAdminCookie(member);
        var dualAdminToken = await http.Csrf("/api/admin/team/csrf", member);
        var memberToken = await http.Csrf("/api/team/csrf", member);
        var session = await http.Send("GET", "/api/team/session", member);
        Assert.Equal("fixture-member", session.Json.GetProperty("user").GetProperty("username").GetString());
        Assert.Equal(403, (await http.Send("POST", "/api/team/logout", member, csrf: dualAdminToken)).Status);
        Assert.Equal(204, (await http.Send("POST", "/api/team/logout", member, csrf: memberToken)).Status);
        Assert.Equal(401, (await http.Send("GET", "/api/team/me", member)).Status);
        Assert.Equal(200, (await http.Send("GET", "/api/admin/team/settings", member)).Status);
    }

    // Uses the mapped production endpoints with real cookie and antiforgery middleware, without binding a port.
    private sealed class InProcessHttp : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("team-square-http-");
        private readonly AdminMonitorAccess _admin = new("fixture-admin-password-only");
        private readonly WebApplication _app;
        private readonly RequestDelegate _pipeline;
        internal string DataRoot => Path.Combine(_root.FullName, "team-data");

        internal InProcessHttp(bool enabled)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _root.FullName, EnvironmentName = "Production" });
            builder.Logging.ClearProviders(); // The synthetic host must not write to the workstation's Windows Event Log.
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TEAM_ENABLED"] = enabled ? "true" : "false",
                ["TEAM_REGISTRATION_READY"] = "true",
                ["TEAM_DATA_ROOT"] = DataRoot,
                ["TEAM_EMAIL_KEY"] = Convert.ToBase64String(new byte[32]),
                ["BGI_UPDATE_ROOT"] = Path.Combine(_root.FullName, "update-data")
            });
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddSingleton(new RoutePackageAccess(null));
            builder.Services.AddAuthentication(AdminScheme).AddCookie(options =>
            {
                options.Cookie.Name = "BgiAdminMonitor";
                options.Events.OnRedirectToLogin = context =>
                {
                    if (context.Request.Path.StartsWithSegments("/api")) context.Response.StatusCode = 401;
                    else context.Response.Redirect("/admin/login");
                    return Task.CompletedTask;
                };
                options.Events.OnValidatePrincipal = context =>
                {
                    if (context.Principal?.FindFirstValue(AdminMonitorAccess.RevisionClaim) != _admin.Revision)
                        context.RejectPrincipal();
                    return Task.CompletedTask;
                };
            });
            builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
            builder.AddTeamSquare();
            _app = builder.Build();
            _app.UseTeamBoundary();
            _app.UseRouting();
            _app.UseCors();
            _app.UseRateLimiter();
            _app.UseAuthentication();
            _app.UseAuthorization();
            _app.MapTeamSquare();
            _app.MapGet("/unrelated", () => Results.Ok());
            _app.UseEndpoints(_ => { });
            _pipeline = ((IApplicationBuilder)_app).Build();
        }

        // Issue the same cookie identity as admin login without initializing unrelated room-management stores.
        internal async Task IssueAdminCookie(CookieContainer cookies)
        {
            using var scope = _app.Services.CreateScope();
            var context = Context(scope.ServiceProvider, "POST", new Uri(Site + "/api/admin/login"));
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "fixture-admin"),
                 new Claim(AdminMonitorAccess.RevisionClaim, _admin.Revision),
                 new Claim(RoutePackageAccess.SessionClaim, Guid.NewGuid().ToString("N"))], AdminScheme);
            await context.SignInAsync(AdminScheme, new ClaimsPrincipal(identity));
            RememberCookies(cookies, new Uri(Site), context);
        }

        internal async Task<string> Csrf(string path, CookieContainer cookies)
        {
            var response = await Send("GET", path, cookies);
            Assert.Equal(200, response.Status);
            return response.Json.GetProperty("token").GetString()!;
        }

        internal async Task<Reply> Send(string method, string path, CookieContainer? cookies = null, object? body = null,
            string? csrf = null, string origin = Site)
        {
            using var scope = _app.Services.CreateScope();
            var uri = new Uri(Site + path);
            var context = Context(scope.ServiceProvider, method, uri);
            context.Request.Headers.Origin = origin;
            if (cookies is not null) context.Request.Headers.Cookie = cookies.GetCookieHeader(uri);
            if (csrf is not null) context.Request.Headers["X-CSRF-Token"] = csrf;
            byte[] payload = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, TeamDatabase.Json);
            using var input = new MemoryStream(payload);
            context.Request.ContentLength = payload.Length;
            context.Request.ContentType = "application/json";
            context.Request.Body = input;
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(payload.Length != 0));
            using var output = new MemoryStream();
            context.Response.Body = output;
            await _pipeline(context);
            if (cookies is not null) RememberCookies(cookies, uri, context);
            return new(context.Response.StatusCode, output.ToArray(), context.Response.Headers.CacheControl.ToString());
        }

        private static DefaultHttpContext Context(IServiceProvider services, string method, Uri uri)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Method = method;
            context.Request.Scheme = uri.Scheme;
            context.Request.Host = new HostString(uri.Host);
            context.Request.Path = uri.AbsolutePath;
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
            return context;
        }

        private static void RememberCookies(CookieContainer cookies, Uri uri, HttpContext context)
        {
            foreach (var header in context.Response.Headers.SetCookie)
                if (header is not null) cookies.SetCookies(uri, header);
        }

        public async ValueTask DisposeAsync()
        {
            try { await _app.DisposeAsync(); }
            finally { _root.Delete(recursive: true); }
        }
    }

    private sealed record BodyDetection(bool CanHaveBody) : IHttpRequestBodyDetectionFeature;
    private sealed record Reply(int Status, byte[] Body, string CacheControl)
    {
        internal JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
    }
}
