using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Memory;
using static BgiCoordinatorServer.Services.Team.TeamValues;

namespace BgiCoordinatorServer.Services.Team;

internal sealed class TeamRequestIdentity
{
    internal string? UserId { get; set; }
    internal string? Token { get; set; }
}

internal sealed partial class TeamService(TeamDatabase db, TimeProvider clock, IMemoryCache cache,
    TeamRequestIdentity? identity = null, TeamAvailability? availability = null)
{
    private const long MinuteMs = 60_000, DayMs = 24 * 60 * MinuteMs;
    private static readonly PasswordHasher<string> _passwords = new();
    private static readonly string _unknownHash = _passwords.HashPassword("unknown", Guid.NewGuid().ToString("N"));
    private bool RegistrationReady => availability?.RegistrationReady ?? true;
    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();
    internal sealed record User(string Id, string Username, string Email, string Password, long Registered, long Login,
        long Active, long? Participation, bool Restricted, long Version, TeamProfile Profile);
    internal sealed record Session(string UserId, string Username, string Nickname, string Token, DateTimeOffset Expires, bool Remember);
    private sealed record Settings(bool RegisterOpen, int Limit, int ActivePostsLimit, string Announcement, long Version);
    private static Settings ReadSettings(TeamSql s) => s.One("SELECT register_open,cap,posts_cap,announcement,version FROM settings WHERE id=1",
        r => new Settings(r.GetBoolean(0), r.GetInt32(1), r.GetInt32(2), r.GetString(3), r.GetInt64(4))) ?? throw new InvalidDataException();
    private const string UserColumns = "id,username,email,password,registered,login,active,participation,restricted,version,profile";
    private static User ReadUser(Microsoft.Data.Sqlite.SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7),
        r.GetBoolean(8), r.GetInt64(9), Decode<TeamProfile>(r.GetString(10)));
    private static User? FindUser(TeamSql s, string? id) => id is null ? null : s.One("SELECT " + UserColumns + " FROM team_users WHERE id=$0", ReadUser, id);
    private User RequireUser(TeamSql s, string id)
    {
        if (FindUser(s, id) is not { Restricted: false } user) throw TeamFailure.Denied();
        if (identity?.UserId == id && (identity.Token is not { } token ||
            s.Number("SELECT COUNT(*) FROM sessions WHERE id=$0 AND user_id=$1 AND expires>$2", SessionId(token), id, Now) != 1))
            throw new TeamFailure(401, "SESSION_ENDED", "组队广场登录已失效，请重新登录后核对操作。");
        return user;
    }
    private static string Name(User user) => user.Profile.Nickname ?? "联机旅人";
    private static string SessionId(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public object PublicInfo() => db.Read(s =>
    {
        var settings = ReadSettings(s);
        return new { enabled = true, registerOpen = settings.RegisterOpen && RegistrationReady, registrationFull = s.Number("SELECT COUNT(*) FROM team_users") >= settings.Limit,
            tasks = Tasks, regions = Regions, settings.Announcement, groupNumber = GroupNumber, groupRules = GroupRules };
    });

    public Session Register(TeamLogin input, string source)
    {
        var username = (input.Username ?? "").Trim().Normalize(NormalizationForm.FormKC);
        if (!UserNamePattern().IsMatch(username)) throw TeamFailure.Invalid("用户名须为 3 至 32 位字母、数字、下划线或短横线。", "username");
        Password(input.Password);
        string email = Email(input.Email);
        var emailMark = db.Mark("email:" + email);
        var sourceMark = db.Mark("signup:" + source);
        var nameKey = username.ToUpperInvariant();
        var id = Id();
        var now = Now;
        // Hash outside the writer transaction. The authoritative checks run again before inserting anything.
        string password = _passwords.HashPassword(id, input.Password!);
        return db.Write(s =>
        {
            var settings = ReadSettings(s);
            if (!settings.RegisterOpen || !RegistrationReady) throw new TeamFailure(409, "SIGNUP_CLOSED", "管理员暂未开放注册，已有账号可正常登录。");
            if (s.Number("SELECT COUNT(*) FROM team_users") >= settings.Limit)
                throw new TeamFailure(409, "SIGNUP_FULL", "注册名额已满，已有账号可直接登录。");
            if (s.Number("SELECT COUNT(*) FROM team_users WHERE name_key=$0", nameKey) != 0)
                throw new TeamFailure(409, "USERNAME_USED", "这个用户名已被使用。", "username");
            if (s.Number("SELECT COUNT(*) FROM email_claims WHERE mark=$0", emailMark) != 0)
                throw new TeamFailure(409, "EMAIL_USED", "这个邮箱已登记过。清理旧账号不会释放原邮箱。", "email");
            s.Exec("DELETE FROM signup_sources WHERE at<=$0", now - DayMs);
            if (s.Number("SELECT COUNT(*) FROM signup_sources WHERE source=$0", sourceMark) >= 3 ||
                s.Number("SELECT COUNT(*) FROM signup_sources WHERE source=$0 AND at>$1", sourceMark, now - 10 * MinuteMs) != 0)
                throw new TeamFailure(429, "SIGNUP_SLOW", "此网络近期已注册账号，请稍后再试。");
            s.Exec("INSERT INTO email_claims VALUES($0)", emailMark);
            s.Exec("INSERT INTO team_users(id,username,name_key,email,email_mark,password,registered,login,active) VALUES($0,$1,$2,$3,$4,$5,$6,$6,$6)",
                id, username, nameKey, email, emailMark, password, now);
            s.Exec("INSERT INTO signup_sources VALUES($0,$1)", sourceMark, now);
            return NewSession(s, id, username, "联机旅人", input.Remember, now);
        });
    }

    public Session Login(TeamLogin input)
    {
        if (input.Username is null || input.Username.Length > 64 || input.Password is null || input.Password.Length > 128)
            throw LoginError();
        var key = input.Username.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        var user = db.Read(s => s.One("SELECT " + UserColumns + " FROM team_users WHERE name_key=$0", ReadUser, key));
        string? failureKey = user is null ? null : "team:failed:" + user.Id;
        if (failureKey is not null && cache.Get<int>(failureKey) >= 5)
            throw new TeamFailure(429, "LOGIN_SLOW", "登录尝试过多，请稍后再试。");
        var result = _passwords.VerifyHashedPassword(user?.Id ?? "unknown", user?.Password ?? _unknownHash, input.Password);
        if (user is null || user.Restricted || result == PasswordVerificationResult.Failed)
        {
            if (failureKey is not null) cache.Set(failureKey, cache.Get<int>(failureKey) + 1, TimeSpan.FromMinutes(5));
            throw LoginError();
        }
        cache.Remove(failureKey!);
        var upgraded = result == PasswordVerificationResult.SuccessRehashNeeded ? _passwords.HashPassword(user.Id, input.Password) : user.Password;
        var now = Now;
        return db.Write(s =>
        {
            var latest = RequireUser(s, user.Id);
            if (latest.Password != user.Password) throw LoginError();
            s.Exec("UPDATE team_users SET password=$0, login=MAX(login,$1), active=MAX(active,$1), version=version+1 WHERE id=$2", upgraded, now, user.Id);
            return NewSession(s, user.Id, user.Username, Name(latest), input.Remember, now);
        });
    }
    private static TeamFailure LoginError() => new(401, "LOGIN_FAILED", "用户名或密码不正确，或账号不可用。");
    private static Session NewSession(TeamSql s, string id, string username, string nickname, bool remember, long now)
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        long expires = now + (remember ? 30 * DayMs : DayMs);
        s.Exec("DELETE FROM sessions WHERE expires<=$0", now);
        s.Exec("INSERT INTO sessions VALUES($0,$1,$2)", SessionId(token), id, expires);
        return new(id, username, nickname, token, Date(expires), remember);
    }
    public bool ValidSession(string? id, string? token) => id is not null && token is not null && db.Read(s =>
        s.Number("SELECT COUNT(*) FROM sessions x JOIN team_users u ON u.id=x.user_id WHERE x.id=$0 AND u.id=$1 AND x.expires>$2 AND u.restricted=0",
            SessionId(token), id, Now) == 1);
    public object SessionInfo(string? id) => db.Read(s =>
    {
        var user = FindUser(s, id);
        return new { user = user is { Restricted: false } ? new { user.Id, user.Username, nickname = Name(user) } : null };
    });
    public void Logout(string id, string token) => db.Write(s =>
    {
        s.Exec("DELETE FROM sessions WHERE id=$0 AND user_id=$1", SessionId(token), id);
        return 0;
    });
    public void ChangePassword(string id, TeamPassword input)
    {
        Password(input.NewPassword);
        if (input.OldPassword is null || input.OldPassword.Length > 128) throw LoginError();
        var current = db.Read(s => RequireUser(s, id));
        if (_passwords.VerifyHashedPassword(id, current.Password, input.OldPassword) == PasswordVerificationResult.Failed) throw LoginError();
        var replacement = _passwords.HashPassword(id, input.NewPassword!);
        db.Write(s =>
        {
            if (RequireUser(s, id).Password != current.Password) throw TeamFailure.Changed();
            s.Exec("UPDATE team_users SET password=$0, active=MAX(active,$1), version=version+1 WHERE id=$2", replacement, Now, id);
            s.Exec("DELETE FROM sessions WHERE user_id=$0", id);
            return 0;
        });
    }
    public void Activity(string id, TeamActivity input)
    {
        _ = Choice(input.Kind, ["open", "browse", "search", "detail", "profile"], "kind");
        // Activity has its own timestamp; merely opening a page must not invalidate its freshly loaded edit version.
        long now = Now;
        if (db.Read(s => RequireUser(s, id)).Active + MinuteMs > now) return;
        db.Write(s =>
        {
            RequireUser(s, id);
            s.Exec("UPDATE team_users SET active=$0 WHERE id=$1 AND active<=$2", now, id, now - MinuteMs);
            return 0;
        });
    }
    public object Profile(string id) => db.Read(s =>
    {
        var user = RequireUser(s, id);
        return ProfileView(user.Profile, user.Version, user.Email);
    });
    public object SaveProfile(string id, TeamProfile input) => db.Write(s =>
    {
        var user = RequireUser(s, id);
        Version(user.Version, input.ExpectedVersion);
        var profile = NormalizeProfile(input, contact: true);
        s.Exec("UPDATE team_users SET profile=$0, active=MAX(active,$1), version=version+1 WHERE id=$2", Encode(profile), Now, id);
        return ProfileView(profile, user.Version + 1, user.Email);
    });
    private static object ProfileView(TeamProfile profile, long version = 0, string? email = null) => new
    {
        version, profile.Nickname, profile.Region, tasks = profile.Tasks ?? [], times = profile.Times ?? [], profile.Flexible,
        roles = profile.Roles ?? [], profile.AltAccounts, profile.Worlds, profile.Notes, profile.ContactNumber, email
    };
    private static TeamProfile NormalizeProfile(TeamProfile input, bool contact)
    {
        Resources(input.AltAccounts, input.Worlds);
        var times = Schedule(input.Times);
        if (times.Length == 0 && !input.Flexible) throw TeamFailure.Invalid("请选择可联机时间，或勾选时间可协商。", "times");
        return input with { ExpectedVersion = 0, Nickname = Plain(input.Nickname, 20, "nickname", true),
            Region = Choice(input.Region, Regions, "region"), Tasks = TaskSet(input.Tasks), Times = times,
            Roles = RoleSet(input.Roles), Notes = Plain(input.Notes, 200, "notes"), ContactNumber = contact ? Contact(input.ContactNumber) : null };
    }
    private static void Participate(TeamSql s, string id, long now) => s.Exec(
        "UPDATE team_users SET participation=MAX(COALESCE(participation,0),$0), active=MAX(active,$0), version=version+1 WHERE id=$1", now, id);
    private static void Version(long actual, long expected) { if (actual != expected) throw TeamFailure.Changed(); }
    private static void Password(string? value)
    {
        if (value is null || value.Length is < 8 or > 128 || value.All(char.IsWhiteSpace))
            throw TeamFailure.Invalid("密码须为 8 至 128 个字符。", "password");
    }
    private static string Email(string? value)
    {
        string raw = (value ?? "").Trim();
        if (raw.Length is < 5 or > 254 || !MailAddress.TryCreate(raw, out var address) || address.Address != raw || !address.Host.Contains('.'))
            throw TeamFailure.Invalid("请填写有效的邮箱地址。", "email");
        try { return address.User.Normalize(NormalizationForm.FormKC).ToUpperInvariant() + "@" + new IdnMapping().GetAscii(address.Host).ToUpperInvariant(); }
        catch (ArgumentException) { throw TeamFailure.Invalid("请填写有效的邮箱地址。", "email"); }
    }
    [GeneratedRegex(@"^[\p{L}\p{Nd}_-]{3,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex UserNamePattern();
}
