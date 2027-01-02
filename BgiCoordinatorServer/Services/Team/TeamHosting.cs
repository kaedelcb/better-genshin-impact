using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using BgiCoordinatorServer.Models;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;

namespace BgiCoordinatorServer.Services.Team;

internal static class TeamHosting
{
    private const string Scheme = "NexusTeam";
    private const string AdminScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    private const string TokenClaim = "team-session";
    private const string Header = "X-CSRF-Token";
    private const string UserPolicy = "TeamUser";
    private const string AdminPolicy = "TeamAdmin";
    private const string AdminSession = RoutePackageAccess.SessionClaim;

    public static void AddTeamSquare(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton(new TeamAvailability(builder.Configuration.GetValue<bool>("TEAM_ENABLED"),
            builder.Configuration.GetValue<bool?>("TEAM_REGISTRATION_READY") ?? builder.Environment.IsDevelopment(),
            builder.Configuration.GetValue<bool>("TEAM_ALLOW_HTTP")));
        builder.Services.AddSingleton(sp => new TeamDatabase(DataRoot(builder.Environment, builder.Configuration),
            Convert.FromBase64String(builder.Configuration["TEAM_EMAIL_KEY"] ?? "")));
        builder.Services.AddScoped<TeamRequestIdentity>();
        builder.Services.AddScoped<TeamService>();
        builder.Services.AddHostedService<TeamContactSweep>();
        builder.Services.AddAntiforgery(options =>
        {
            options.HeaderName = Header;
            options.Cookie.Name = "NexusTeamCsrf";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });
        builder.Services.AddAuthentication().AddCookie(Scheme, options =>
        {
            options.Cookie.Name = "NexusTeam";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.SlidingExpiration = false;
            options.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
            options.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
            options.Events.OnValidatePrincipal = c =>
            {
                if (!c.HttpContext.RequestServices.GetRequiredService<TeamService>().ValidSession(c.Principal?.FindFirstValue(ClaimTypes.NameIdentifier),
                    c.Principal?.FindFirstValue(TokenClaim))) c.RejectPrincipal();
                return Task.CompletedTask;
            };
        });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(UserPolicy, p => { p.AddAuthenticationSchemes(Scheme); p.RequireAuthenticatedUser(); });
            options.AddPolicy(AdminPolicy, p => { p.AddAuthenticationSchemes(AdminScheme); p.RequireAuthenticatedUser(); p.RequireClaim(AdminSession); });
        });
        builder.Services.AddRateLimiter(options => options
            .AddPolicy("team-signup", c => RateLimitPartition.GetFixedWindowLimiter(Source(c), _ => Window(10)))
            .AddPolicy("team-login", c => RateLimitPartition.GetFixedWindowLimiter(Source(c), _ => Window(12)))
            .AddPolicy("team-write", c => RateLimitPartition.GetFixedWindowLimiter(Source(c), _ => Window(90))));
    }

    private static FixedWindowRateLimiterOptions Window(int permits) => new()
    {
        PermitLimit = permits, Window = TimeSpan.FromMinutes(1), AutoReplenishment = true, QueueLimit = 0
    };
    private static string Source(HttpContext c)
    {
        var address = c.Connection.RemoteIpAddress;
        return (address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address)?.ToString() ?? "unknown";
    }
    internal static string DataRoot(IWebHostEnvironment environment, IConfiguration config)
    {
        string root = config["TEAM_DATA_ROOT"] ?? throw new InvalidOperationException("TEAM_DATA_ROOT 未配置。");
        if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("组队数据根必须为绝对路径。");
        root = Normalize(root);
        var web = Normalize(environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot"));
        foreach (string? publicRoot in new[] { web, config["BGI_UPDATE_ROOT"] })
        {
            if (!string.IsNullOrWhiteSpace(publicRoot) && (Contains(Normalize(publicRoot), root) || Contains(root, Normalize(publicRoot))))
                throw new InvalidOperationException("组队数据根不得与任何公开目录重叠。");
        }
        for (DirectoryInfo? item = new(root); item is not null; item = item.Parent)
        {
            if (item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("组队数据根不能经过重解析点或符号链接。");
        }
        return root;
    }
    private static string Normalize(string value) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    private static bool Contains(string parent, string child) => parent.Equals(child, StringComparison.OrdinalIgnoreCase) ||
        child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static bool Secure(HttpContext c) => c.Request.IsHttps ||
        c.RequestServices.GetRequiredService<IWebHostEnvironment>().IsDevelopment() &&
        c.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip) && c.Request.Host.Host == "127.0.0.1";
    private static bool SameOrigin(HttpContext c) => c.Request.Headers.Origin.Count == 1 &&
        Uri.TryCreate(c.Request.Headers.Origin[0], UriKind.Absolute, out var origin) &&
        Uri.TryCreate(c.Request.Scheme + "://" + c.Request.Host.Value, UriKind.Absolute, out var host) &&
        origin.Scheme == host.Scheme && origin.IdnHost.Equals(host.IdnHost, StringComparison.OrdinalIgnoreCase) && origin.Port == host.Port;
    private static IResult Error(TeamFailure e) => Results.Json(new { code = e.Code, message = e.Message, field = e.Field }, statusCode: e.Status);
    private static bool IsTeam(PathString path) => path.StartsWithSegments("/team") || path.StartsWithSegments("/admin/team") ||
        path.StartsWithSegments("/api/team") || path.StartsWithSegments("/api/admin/team");

    public static void UseTeamBoundary(this WebApplication app)
    {
        app.Use(async (c, next) =>
        {
            if (!IsTeam(c.Request.Path)) { await next(c); return; }
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers.XContentTypeOptions = "nosniff";
            c.Response.Headers["Referrer-Policy"] = "same-origin";
            c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
            var team = c.RequestServices.GetRequiredService<TeamAvailability>();
            bool secured = Secure(c) || team.AllowHttp;
            bool available = team.Enabled && secured;
            if (HttpMethods.IsGet(c.Request.Method) && c.Request.Path.Equals("/api/team/available", StringComparison.OrdinalIgnoreCase))
            {
                await c.Response.WriteAsJsonAsync(new { enabled = available });
                return;
            }
            if (!available)
            {
                c.Response.StatusCode = !secured ? 400 : 503;
                if (c.Request.Path.StartsWithSegments("/api"))
                    await c.Response.WriteAsJsonAsync(new { code = "TEAM_UNAVAILABLE", message = "组队广场暂不可用，请从正式 HTTPS 控制台进入。" });
                else
                {
                    c.Response.ContentType = "text/html; charset=utf-8";
                    await c.Response.WriteAsync("<!doctype html><html lang=zh-CN><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>组队广场暂不可用</title><link rel=stylesheet href=/control-room.css><main class=container><section class=panel><h1>组队广场暂不可用</h1><p>请从正式 HTTPS 控制台进入，或稍后重试。</p><a href=/>返回控制台</a></section></main></html>");
                }
                return;
            }
            if (!HttpMethods.IsGet(c.Request.Method) && !HttpMethods.IsHead(c.Request.Method))
            {
                if (!SameOrigin(c)) { await Error(TeamFailure.Denied()).ExecuteAsync(c); return; }
                const long limit = 64 * 1024;
                if (c.Request.ContentLength > limit) { c.Response.StatusCode = 413; return; }
                if (c.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = limit;
            }
            try { await next(c); }
            catch (TeamFailure e) when (!c.Response.HasStarted) { await Error(e).ExecuteAsync(c); }
            catch (Exception e) when (!c.Response.HasStarted && e is SqliteException or IOException or UnauthorizedAccessException or
                InvalidOperationException or FormatException or DllNotFoundException or TypeInitializationException)
            {
                app.Logger.LogWarning("组队广场请求失败：{FailureType}", e.GetType().Name);
                await Error(new TeamFailure(503, "TEAM_UNAVAILABLE", "组队广场暂不可用，其他控制台功能不受影响。" )).ExecuteAsync(c);
            }
        });
    }

    public static void MapTeamSquare(this WebApplication app)
    {
        foreach (var path in new[] { "/team", "/team/post/{id}", "/team/post/{id}/edit", "/team/new", "/team/me", "/team/mine", "/team/guide", "/team/login", "/team/register" })
            app.MapGet(path, () => Results.File(Path.Combine(app.Environment.WebRootPath, "team", "index.html"), "text/html; charset=utf-8")).WithMetadata(new Microsoft.AspNetCore.Cors.DisableCorsAttribute());
        string adminPage = Path.Combine(app.Environment.ContentRootPath, "Pages", "TeamAdmin.html");
        if (!File.Exists(adminPage)) adminPage = Path.Combine(AppContext.BaseDirectory, "Pages", "TeamAdmin.html");
        app.MapGet("/admin/team", () => Results.File(adminPage, "text/html; charset=utf-8")).RequireAuthorization(AdminPolicy).WithMetadata(new Microsoft.AspNetCore.Cors.DisableCorsAttribute());

        var front = app.MapGroup("/api/team").WithMetadata(new Microsoft.AspNetCore.Cors.DisableCorsAttribute());
        front.AddEndpointFilter(async (context, next) =>
        {
            var c = context.HttpContext;
            // The control-console's default administrator cookie is not the identity for this group.
            c.User = (await c.AuthenticateAsync(Scheme)).Principal ?? new ClaimsPrincipal();
            var identity = c.RequestServices.GetRequiredService<TeamRequestIdentity>();
            identity.UserId = c.User.FindFirstValue(ClaimTypes.NameIdentifier);
            identity.Token = c.User.FindFirstValue(TokenClaim);
            if (!HttpMethods.IsGet(c.Request.Method) && !HttpMethods.IsHead(c.Request.Method))
            {
                var af = c.RequestServices.GetRequiredService<IAntiforgery>();
                if (!c.Request.Headers.ContainsKey(Header) || !await af.IsRequestValidAsync(c)) return Error(TeamFailure.Denied());
            }
            return await next(context);
        });
        front.MapGet("/csrf", (IAntiforgery af, HttpContext c) =>
        {
            c.Response.Headers.CacheControl = "no-cache, no-store";
            c.Response.Headers.Pragma = "no-cache";
            return new { token = af.GetAndStoreTokens(c).RequestToken };
        });
        front.MapGet("/public", (TeamService s) => s.PublicInfo());
        front.MapGet("/characters", () => MemberAvatarCatalog.Choices.Select(r => new { r.Id, r.Name, r.EnglishName }));
        front.MapGet("/session", (TeamService s, HttpContext c) => s.SessionInfo(c.User.FindFirstValue(ClaimTypes.NameIdentifier)));
        front.MapPost("/register", async (TeamLogin input, TeamService s, HttpContext c) => await SignIn(c, s.Register(input, Source(c))))
            .RequireRateLimiting("team-signup");
        front.MapPost("/login", async (TeamLogin input, TeamService s, HttpContext c) => await SignIn(c, s.Login(input)))
            .RequireRateLimiting("team-login");
        front.MapGet("/posts", (TeamService s, HttpContext c, string? q, string? task, string? region, string? type,
            string? character, bool? open, bool? match, string? slot, int? page) =>
            s.Posts(c.User.FindFirstValue(ClaimTypes.NameIdentifier), q, task, region, type, character, open, match, slot, page));
        front.MapGet("/posts/{id}", (TeamService s, string id) => s.PublicPost(id));

        var member = front.MapGroup("").RequireAuthorization(UserPolicy);
        member.MapPost("/logout", async (TeamService s, HttpContext c) =>
        { s.Logout(User(c), c.User.FindFirstValue(TokenClaim)!); await c.SignOutAsync(Scheme); return Results.NoContent(); });
        member.MapPost("/password", async (TeamPassword input, TeamService s, HttpContext c) =>
        { s.ChangePassword(User(c), input); await c.SignOutAsync(Scheme); return Results.NoContent(); }).RequireRateLimiting("team-login");
        member.MapPost("/activity", (TeamActivity input, TeamService s, HttpContext c) =>
        { s.Activity(User(c), input); return Results.NoContent(); }).RequireRateLimiting("team-write");
        member.MapGet("/me", (TeamService s, HttpContext c) => s.Profile(User(c)));
        member.MapPut("/me", (TeamProfile input, TeamService s, HttpContext c) => s.SaveProfile(User(c), input)).RequireRateLimiting("team-write");
        member.MapPost("/posts", (TeamPostInput input, TeamService s, HttpContext c) => s.SavePost(User(c), null, input)).RequireRateLimiting("team-write");
        member.MapGet("/posts/{id}/owner", (string id, TeamService s, HttpContext c) => s.OwnerPost(User(c), id));
        member.MapPut("/posts/{id}", (string id, TeamPostInput input, TeamService s, HttpContext c) => s.SavePost(User(c), id, input)).RequireRateLimiting("team-write");
        member.MapPost("/posts/{id}/state", (string id, TeamAction input, TeamService s, HttpContext c) => s.PostState(User(c), id, input)).RequireRateLimiting("team-write");
        member.MapGet("/mine", (TeamService s, HttpContext c) => s.Mine(User(c)));
        member.MapPost("/mine/read", (TeamRead input, TeamService s, HttpContext c) =>
        { s.MarkRead(User(c), input); return Results.NoContent(); }).RequireRateLimiting("team-write");
        member.MapGet("/posts/{id}/applications", (string id, TeamService s, HttpContext c) => s.Applications(User(c), id));
        member.MapPost("/posts/{id}/applications", (string id, TeamApplicationInput input, TeamService s, HttpContext c) => s.SaveApplication(User(c), id, null, input)).RequireRateLimiting("team-write");
        member.MapPut("/applications/{id}", (string id, TeamApplicationInput input, TeamService s, HttpContext c) => s.SaveApplication(User(c), null, id, input)).RequireRateLimiting("team-write");
        member.MapPost("/applications/{id}/state", (string id, TeamAction input, TeamService s, HttpContext c) => s.ApplicationState(User(c), id, input)).RequireRateLimiting("team-write");
        member.MapGet("/applications/{id}/contact", (string id, TeamService s, HttpContext c) => s.ContactFor(User(c), id));
        member.MapPost("/reports", (TeamReportInput input, TeamService s, HttpContext c) => s.Report(User(c), input)).RequireRateLimiting("team-write");

        var admin = app.MapGroup("/api/admin/team").RequireAuthorization(AdminPolicy).WithMetadata(new Microsoft.AspNetCore.Cors.DisableCorsAttribute());
        admin.AddEndpointFilter(async (context, next) =>
        {
            var c = context.HttpContext;
            if (!HttpMethods.IsGet(c.Request.Method) && !HttpMethods.IsHead(c.Request.Method))
            {
                var access = c.RequestServices.GetRequiredService<RoutePackageAccess>();
                if (!c.Request.Headers.TryGetValue(Header, out var token) || token.Count != 1 || !access.VerifyCsrf(c.User, token[0]))
                    return Error(TeamFailure.Denied());
            }
            return await next(context);
        });
        admin.MapGet("/csrf", (HttpContext c, RoutePackageAccess access) => new { token = access.IssueCsrf(c.User) });
        admin.MapGet("/overview", (TeamService s) => s.Overview());
        admin.MapPost("/users/query", (TeamUserQuery input, TeamService s) => s.Users(input));
        admin.MapGet("/users/{id}", (string id, TeamService s) => s.UserDetails(id));
        admin.MapPost("/users/{id}/state", (string id, TeamAction input, TeamService s, HttpContext c) => s.UserState(id, input, User(c)));
        admin.MapPost("/cleanup/preview", (TeamCleanupInput input, TeamService s, HttpContext c) => s.CleanupPreview(input, User(c), c.User.FindFirstValue(AdminSession)!));
        admin.MapPost("/cleanup/confirm", (TeamCleanupConfirm input, TeamService s, HttpContext c) => s.CleanupConfirm(input, User(c), c.User.FindFirstValue(AdminSession)!));
        admin.MapGet("/cleanup/receipt", (string id, string requestId, TeamService s, HttpContext c) =>
            s.CleanupReceipt(id, requestId, User(c), c.User.FindFirstValue(AdminSession)!));
        admin.MapGet("/posts", (TeamService s, string? q, int? page) => s.AdminPosts(q, page));
        admin.MapPost("/posts/{id}/state", (string id, TeamAction input, TeamService s, HttpContext c) => s.AdminPostState(id, input, User(c)));
        admin.MapGet("/reports", (TeamService s, int? page) => s.Reports(page));
        admin.MapPost("/reports/{id}/resolve", (string id, TeamAction input, TeamService s, HttpContext c) => s.ResolveReport(id, input, User(c)));
        admin.MapGet("/settings", (TeamService s) => s.GetSettings());
        admin.MapPut("/settings", (TeamSettingsInput input, TeamService s, HttpContext c) => s.SaveSettings(input, User(c)));
    }

    private static string User(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw TeamFailure.Denied();
    private static async Task<IResult> SignIn(HttpContext c, TeamService.Session session)
    {
        var identity = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, session.UserId), new(TokenClaim, session.Token)], Scheme);
        await c.SignInAsync(Scheme, new ClaimsPrincipal(identity), new AuthenticationProperties
        { IsPersistent = session.Remember, ExpiresUtc = session.Expires });
        return Results.Json(new { user = new { id = session.UserId, session.Username, session.Nickname } });
    }
}

internal sealed record TeamAvailability(bool Enabled, bool RegistrationReady, bool AllowHttp = false);
internal sealed class TeamContactSweep(TeamAvailability active, IServiceProvider services, ILogger<TeamContactSweep> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!active.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = services.CreateScope();
                scope.ServiceProvider.GetRequiredService<TeamService>().Sweep();
            }
            catch (Exception e) { logger.LogWarning("组队联络信息清理暂未完成：{Type}", e.GetType().Name); }
        }
    }
}
