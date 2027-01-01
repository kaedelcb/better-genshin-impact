using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BgiCoordinatorServer.Services.Team;

internal sealed class TeamFailure(int status, string code, string message, string? field = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Field { get; } = field;
    public static TeamFailure Invalid(string message, string? field = null) => new(400, "INVALID", message, field);
    public static TeamFailure Denied() => new(403, "FORBIDDEN", "没有权限执行此操作。");
    public static TeamFailure Missing() => new(404, "NOT_FOUND", "内容不存在或已下架。");
    public static TeamFailure Changed() => new(409, "STATE_CHANGED", "资料已有变化，请刷新核对后再操作。");
}

internal sealed class TeamDatabase
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };
    private readonly string _connection;
    private readonly byte[] _emailKey;
    public TeamDatabase(string root, byte[] emailKey)
    {
        if (emailKey.Length < 32) throw new InvalidOperationException("组队邮箱去重密钥未配置。");
        _emailKey = emailKey;
        SQLitePCL.Batteries_V2.Init();
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "team.sqlite3");
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path, ForeignKeys = true, Pooling = false, DefaultTimeout = 3
        };
        using (var db = new SqliteConnection(builder.ToString()))
        {
            db.Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var sql = new TeamSql(db, transaction);
            var version = sql.Number("PRAGMA user_version");
            if (version is not (0 or 1)) throw new InvalidDataException("组队数据库版本不兼容。");
            if (version == 0)
            {
                if (sql.Number("SELECT COUNT(*) FROM sqlite_master WHERE type='table'") != 0)
                    throw new InvalidDataException("拒绝接管非空且无版本的数据库。");
                sql.Exec(Schema);
                sql.Exec("INSERT INTO team_meta VALUES ($0)", Mark("version:team-email-key-v1"));
            }
            if (!string.Equals(sql.One("SELECT email_key_check FROM team_meta", r => r.GetString(0)),
                Mark("version:team-email-key-v1"), StringComparison.Ordinal))
                throw new InvalidDataException("邮箱去重配置与数据库不匹配，拒绝开放组队模块。");
            if (sql.Number("SELECT COUNT(*) FROM team_users WHERE email_mark NOT IN (SELECT mark FROM email_claims)") != 0)
                throw new InvalidDataException("邮箱历史登记不完整，拒绝开放组队模块。");
            transaction.Commit();
        }
        builder.Mode = SqliteOpenMode.ReadWrite;
        _connection = builder.ToString();
    }

    public string Mark(string value) => Convert.ToHexString(HMACSHA256.HashData(_emailKey, Encoding.UTF8.GetBytes(value)));
    public T Read<T>(Func<TeamSql, T> action) => Run(action, true);
    public T Write<T>(Func<TeamSql, T> action) => Run(action, false);
    private T Run<T>(Func<TeamSql, T> action, bool deferred)
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var transaction = db.BeginTransaction(deferred);
        T result = action(new TeamSql(db, transaction));
        transaction.Commit();
        return result;
    }

    private const string Schema = """
        CREATE TABLE team_meta(email_key_check TEXT NOT NULL);
        CREATE TABLE email_claims(mark TEXT NOT NULL PRIMARY KEY);
        CREATE TABLE team_users (
            id TEXT PRIMARY KEY, username TEXT NOT NULL, name_key TEXT NOT NULL UNIQUE,
            email TEXT NOT NULL, email_mark TEXT NOT NULL UNIQUE REFERENCES email_claims(mark),
            password TEXT NOT NULL, registered INTEGER NOT NULL, login INTEGER NOT NULL,
            active INTEGER NOT NULL, participation INTEGER, restricted INTEGER NOT NULL DEFAULT 0,
            version INTEGER NOT NULL DEFAULT 1, profile TEXT NOT NULL DEFAULT '{}');
        CREATE INDEX user_active ON team_users(active, id);
        CREATE TABLE sessions(id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES team_users(id) ON DELETE CASCADE, expires INTEGER NOT NULL);
        CREATE INDEX session_user ON sessions(user_id, expires);
        CREATE TABLE signup_sources(source TEXT NOT NULL, at INTEGER NOT NULL);
        CREATE INDEX signup_source ON signup_sources(source, at);
        CREATE TABLE posts (
            id TEXT PRIMARY KEY, owner TEXT NOT NULL REFERENCES team_users(id) ON DELETE CASCADE,
            created INTEGER NOT NULL, updated INTEGER NOT NULL, closes INTEGER NOT NULL, ends INTEGER NOT NULL,
            contacts TEXT, paused INTEGER NOT NULL DEFAULT 0, ended INTEGER NOT NULL DEFAULT 0,
            hidden INTEGER NOT NULL DEFAULT 0, pinned INTEGER NOT NULL DEFAULT 0,
            version INTEGER NOT NULL DEFAULT 1, doc TEXT NOT NULL);
        CREATE INDEX post_owner ON posts(owner, ended, ends);
        CREATE INDEX post_public ON posts(hidden, closes, pinned, created);
        CREATE TABLE applications (
            id TEXT PRIMARY KEY, post_id TEXT NOT NULL REFERENCES posts(id) ON DELETE CASCADE,
            user_id TEXT NOT NULL REFERENCES team_users(id) ON DELETE CASCADE,
            status TEXT NOT NULL, version INTEGER NOT NULL DEFAULT 1,
            profile TEXT NOT NULL, message TEXT NOT NULL, contact TEXT,
            unread_user INTEGER NOT NULL DEFAULT 0, unread_owner INTEGER NOT NULL DEFAULT 1,
            UNIQUE(post_id, user_id));
        CREATE INDEX post_status ON applications(post_id, status);
        CREATE INDEX applicant_status ON applications(user_id, status);
        CREATE TABLE application_history(id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES team_users(id) ON DELETE CASCADE);
        CREATE INDEX history_user ON application_history(user_id);
        CREATE TABLE settings(id INTEGER PRIMARY KEY CHECK(id=1), register_open INTEGER NOT NULL DEFAULT 0,
            cap INTEGER NOT NULL DEFAULT 50, posts_cap INTEGER NOT NULL DEFAULT 3,
            announcement TEXT NOT NULL DEFAULT '', version INTEGER NOT NULL DEFAULT 1);
        INSERT INTO settings(id) VALUES (1);
        CREATE TABLE reports(id TEXT PRIMARY KEY, reporter TEXT REFERENCES team_users(id) ON DELETE SET NULL,
            type TEXT NOT NULL, object_id TEXT NOT NULL, label TEXT NOT NULL, reason TEXT NOT NULL, notes TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending', created INTEGER NOT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE UNIQUE INDEX repeat_report ON reports(reporter,type,object_id) WHERE status='pending';
        CREATE INDEX report_status ON reports(status,created);
        CREATE TABLE admin_actions(id TEXT PRIMARY KEY, by_admin TEXT NOT NULL, kind TEXT NOT NULL, reason TEXT NOT NULL,
            at INTEGER NOT NULL, count INTEGER NOT NULL);
        CREATE TABLE previews(id TEXT PRIMARY KEY, session TEXT NOT NULL, expires INTEGER NOT NULL, payload TEXT NOT NULL);
        CREATE TABLE requests(actor TEXT NOT NULL, id TEXT NOT NULL, intent TEXT NOT NULL, payload TEXT NOT NULL,
            at INTEGER NOT NULL, PRIMARY KEY(actor,id));
        PRAGMA user_version=1;
        """;
}

internal sealed class TeamSql(SqliteConnection db, SqliteTransaction transaction)
{
    public void Exec(string query, params object?[] values)
    {
        using var command = Command(query, values);
        command.ExecuteNonQuery();
    }
    public long Number(string query, params object?[] values)
    {
        using var command = Command(query, values);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
    public List<T> All<T>(string query, Func<SqliteDataReader, T> map, params object?[] values)
    {
        using var command = Command(query, values);
        using var rows = command.ExecuteReader();
        List<T> results = [];
        while (rows.Read()) results.Add(map(rows));
        return results;
    }
    public T? One<T>(string query, Func<SqliteDataReader, T> map, params object?[] values) where T : class
    {
        using var command = Command(query, values);
        using var rows = command.ExecuteReader();
        return rows.Read() ? map(rows) : null;
    }
    private SqliteCommand Command(string query, object?[] values)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = query;
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + i, values[i] ?? DBNull.Value);
        return command;
    }
}
