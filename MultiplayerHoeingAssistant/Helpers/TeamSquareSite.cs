using System.Diagnostics.CodeAnalysis;

namespace MultiplayerHoeingAssistant.Helpers;

internal sealed class TeamSquareSite
{
    private readonly Uri _origin;

    private TeamSquareSite(Uri origin, bool development)
    {
        _origin = origin;
        IsDevelopment = development;
        LandingPage = new Uri(origin, "/team");
    }

    internal Uri LandingPage { get; }
    internal bool IsDevelopment { get; }

    internal const string DefaultPublicUrl = "http://121.4.78.52:8080/team";

    internal static TeamSquareSite? FromEnvironment(string? configuredUrl = null)
    {
#if DEBUG
        // 隔离验证：仅 Debug 进程显式传 NEXUS_TEAM_DEV_ORIGIN=http(s)://127.0.0.1:<隔离端口>。
        // 开发地址配错时不回落到正式站点；Release 不读此变量。
        if (Environment.GetEnvironmentVariable("NEXUS_TEAM_DEV_ORIGIN") is { } developmentOrigin)
            return ParseOrigin(developmentOrigin, development: true);
#endif
        var configured = string.IsNullOrWhiteSpace(configuredUrl)
            ? Environment.GetEnvironmentVariable("NEXUS_TEAM_PUBLIC_ORIGIN") : configuredUrl;
        return ParsePublicUrl(string.IsNullOrWhiteSpace(configured) ? DefaultPublicUrl : configured);
    }

    internal static TeamSquareSite? ParseOrigin(string? value) => ParseOrigin(value, development: false);

    internal static TeamSquareSite? ParsePublicUrl(string? value)
        => TryNormalizePublicUrl(value, out var normalized, out _) ? new TeamSquareSite(new Uri(normalized[..^"/team".Length]), false) : null;

    internal static bool TryNormalizePublicUrl(string? value, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        var input = value?.Trim();
        if (string.IsNullOrEmpty(input) || input.IndexOfAny(['\\', '?', '#', '@', '%']) >= 0 ||
            input.Any(char.IsWhiteSpace) || !Uri.TryCreate(input, UriKind.Absolute, out var uri) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            error = "请输入完整的广场地址，例如 http://121.4.78.52:8080/team 或 https://www.autobgi.cn/team。";
            return false;
        }
        if (uri.Scheme == Uri.UriSchemeHttp && uri.HostNameType != UriHostNameType.IPv4)
        {
            error = "HTTP 仅支持 IP 地址；域名地址请使用 HTTPS。";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            error = "广场地址必须以 http:// 或 https:// 开头。";
            return false;
        }
        var path = uri.AbsolutePath;
        if (path is not ("" or "/" or "/team" or "/team/"))
        {
            error = "广场地址只能是站点根地址或 /team 页面地址。";
            return false;
        }
        normalized = $"{uri.Scheme}://{uri.Authority}/team";
        return true;
    }

    private static TeamSquareSite? ParseOrigin(string? value, bool development)
    {
        var origin = value?.Trim();
        if (string.IsNullOrEmpty(origin) || origin.IndexOfAny(['\\', '?', '#', '@', '%']) >= 0 ||
            origin.Any(char.IsWhiteSpace) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) || uri.Port <= 0)
            return null;

        if (uri.Scheme != Uri.UriSchemeHttps && !(development && uri.Scheme == Uri.UriSchemeHttp))
            return null;

        // Uri 会规范化点段；确认输入本身就是 origin，而不是被规约成根目录的一条路径。
        var schemePrefix = uri.Scheme + "://";
        if (!origin.StartsWith(schemePrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var slash = origin.IndexOf('/', schemePrefix.Length);
        if (slash >= 0 && slash != origin.Length - 1) return null;

        if (development)
        {
            var authority = origin[schemePrefix.Length..].TrimEnd('/');
            const string loopback = "127.0.0.1:";
            if (!authority.StartsWith(loopback, StringComparison.Ordinal) || authority.Length == loopback.Length ||
                !authority[loopback.Length..].All(char.IsAsciiDigit))
                return null;
        }
        return new TeamSquareSite(uri, development);
    }

    internal bool AllowsPage(string value)
    {
        if (!TryGetPath(value, out var path)) return false;
        if (path.EndsWith('/')) path = path[..^1];
        if (path is "/team" or "/team/new" or "/team/mine" or "/team/me" or "/team/guide" or "/team/login" or "/team/register")
            return true;

        const string post = "/team/post/";
        if (!path.StartsWith(post, StringComparison.Ordinal)) return false;
        var id = path[post.Length..];
        if (id.EndsWith("/edit", StringComparison.Ordinal)) id = id[..^5];
        return id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    internal bool AllowsApi(string value) => TryGetPath(value, out var path) && path.StartsWith("/api/team/", StringComparison.Ordinal);

    internal bool AllowsAsset(string value)
    {
        if (!TryGetPath(value, out var path)) return false;
        if (path is "/control-room.css" or "/team/team.css" or "/team/team.js") return true;
        return path.StartsWith("/gengdi-avatars/", StringComparison.Ordinal) && path.EndsWith(".png", StringComparison.Ordinal);
    }

    private bool TryGetPath(string value, [NotNullWhen(true)] out string? path)
    {
        path = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != _origin.Scheme ||
            uri.Port != _origin.Port || uri.UserInfo.Length != 0 ||
            !uri.IdnHost.Equals(_origin.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.IndexOfAny(['%', '\\', ';']) >= 0 || uri.AbsolutePath.Contains("//", StringComparison.Ordinal))
            return false;

        path = uri.AbsolutePath;
        return true;
    }
}
