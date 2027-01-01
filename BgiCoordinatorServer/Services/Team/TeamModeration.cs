using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using static BgiCoordinatorServer.Services.Team.TeamValues;

namespace BgiCoordinatorServer.Services.Team;

internal sealed partial class TeamService
{
    private const int CleanupSelectionLimit = 20;
    private const string AdminUsersSql = """
        SELECT u.id,u.username,u.email,u.profile,u.registered,u.login,COALESCE(NULLIF(u.active,0),u.registered) AS last_active,
               u.participation,u.restricted,u.version,
               (SELECT COUNT(*) FROM posts p WHERE p.owner=u.id),
               (SELECT COUNT(*) FROM applications a WHERE a.user_id=u.id),
               (SELECT COUNT(*) FROM posts p WHERE p.owner=u.id AND p.ended=0 AND p.ends>$0) +
               (SELECT COUNT(*) FROM applications a JOIN posts p ON p.id=a.post_id
                WHERE a.user_id=u.id AND a.status IN ('pending','joined') AND p.ended=0 AND p.ends>$0)
        FROM team_users u
        """;
    private const string AdminReportsSql = "SELECT id,type,object_id,label,reason,notes,status,created,version FROM reports";

    private sealed record AdminUserRow(string Id, string Username, string Nickname, string EmailMasked, DateTimeOffset RegisteredAt,
        DateTimeOffset LastLoginAt, DateTimeOffset LastActiveAt, DateTimeOffset? LastParticipationAt, long PostCount,
        long ApplicationCount, long ActiveRelations, bool Restricted, long Version);
    private sealed record AdminReportRow(string Id, string Type, string ObjectId, string Label, string Reason, string Notes,
        string Status, DateTimeOffset CreatedAt, long Version);
    private sealed record CleanupCandidate(string Id, long Version, DateTimeOffset Activity);
    private sealed record CleanupChoice(string Id, string Username, long Version);
    private sealed record CleanupSkip(string Id, string Username, string Reason);
    private sealed record CleanupPlan(long Cutoff, int Days, CleanupCandidate[] Candidates, CleanupSkip[] Skipped);
    private sealed record CleanupResult(int Removed, CleanupSkip[] Skipped, long Used, int Limit);

    public object Overview() => db.Read(s =>
    {
        long now = Now;
        int limit = ReadSettings(s).Limit;
        var counts = s.One("""
            SELECT COUNT(*),COUNT(CASE WHEN COALESCE(NULLIF(active,0),registered)>=$0 THEN 1 END),
                   COUNT(CASE WHEN COALESCE(NULLIF(active,0),registered)<$1 THEN 1 END),COUNT(*)-COUNT(participation)
            FROM team_users
            """, r => new { used = r.GetInt64(0), active7 = r.GetInt64(1), inactive30 = r.GetInt64(2), neverParticipated = r.GetInt64(3) },
            now - 7 * DayMs, now - 30 * DayMs) ?? throw new InvalidDataException();
        return new { counts.used, limit, remaining = Math.Max(0L, limit - counts.used), counts.active7, counts.inactive30,
            counts.neverParticipated, pendingReports = s.Number("SELECT COUNT(*) FROM reports WHERE status='pending'") };
    });

    public object Users(TeamUserQuery input)
    {
        string query = ModerationQuery(input.Q, 254);
        string accountQuery = query.Normalize(NormalizationForm.FormKC);
        string mode = Choice(input.Mode ?? "all", ["all", "today", "active", "inactive", "never", "restricted"], "mode");
        bool descending = Choice(input.Sort ?? "lastActiveAsc", ["lastActiveAsc", "lastActiveDesc"], "sort") == "lastActiveDesc";
        int days = ModerationDays(input.Days ?? (mode == "active" ? 7 : 30));
        string? emailMark = null;
        if (query.Contains('@'))
        {
            try { emailMark = db.Mark("email:" + Email(query)); }
            catch (TeamFailure) { /* A partial address can match a nickname, never an email. */ }
        }
        return db.Read(s =>
        {
            long now = Now;
            var beijing = Date(now).ToOffset(TimeSpan.FromHours(8));
            long boundary = mode == "today" ? new DateTimeOffset(beijing.Date, beijing.Offset).ToUnixTimeMilliseconds() : now - days * DayMs;
            var rows = s.All(AdminUsersSql + " " + """
                WHERE ($1 IS NULL OR u.email_mark=$1) AND CASE $2
                    WHEN 'today' THEN last_active>=$3 WHEN 'active' THEN last_active>=$3 WHEN 'inactive' THEN last_active<$3
                    WHEN 'never' THEN u.participation IS NULL WHEN 'restricted' THEN u.restricted=1 ELSE 1 END
                ORDER BY CASE WHEN $4 THEN last_active END DESC, CASE WHEN NOT $4 THEN last_active END, u.id
                """, ReadAdminUser, now, emailMark, mode, boundary, descending);
            return Page(rows.Where(u => emailMark is not null || u.Username.Contains(accountQuery, StringComparison.OrdinalIgnoreCase)
                || u.Nickname.Contains(query, StringComparison.OrdinalIgnoreCase)), input.Page);
        });
    }

    public object UserDetails(string id) => db.Read(s => FindAdminUser(s, id, Now) ?? throw TeamFailure.Missing());
    private static AdminUserRow? FindAdminUser(TeamSql s, string id, long now)
        => s.One(AdminUsersSql + " WHERE u.id=$1", ReadAdminUser, now, id);
    private static AdminUserRow ReadAdminUser(SqliteDataReader r) => new(r.GetString(0), r.GetString(1),
        Decode<TeamProfile>(r.GetString(3)).Nickname ?? "联机旅人", MaskEmail(r.GetString(2)), Date(r.GetInt64(4)), Date(r.GetInt64(5)),
        Date(r.GetInt64(6)), r.IsDBNull(7) ? null : Date(r.GetInt64(7)), r.GetInt64(10), r.GetInt64(11), r.GetInt64(12), r.GetBoolean(8), r.GetInt64(9));
    private static string MaskEmail(string email) => email.LastIndexOf('@') is > 0 and var at ? "***" + email[at..] : "***";

    public object UserState(string id, TeamAction input, string admin)
    {
        var action = Choice(input.Action, ["restrict", "restore", "unrestrict"], "action") == "restrict" ? "restrict" : "unrestrict";
        return ModerationChange("user", id, input, action, admin, (s, now) =>
        {
            var user = FindUser(s, id) ?? throw TeamFailure.Missing();
            Version(user.Version, input.ExpectedVersion);
            return SetRestriction(s, user, action == "restrict", now);
        }, (s, now) => FindAdminUser(s, id, now) ?? throw TeamFailure.Missing());
    }

    private static long SetRestriction(TeamSql s, User user, bool restricted, long now)
    {
        if (user.Restricted == restricted) return 0;
        s.Exec("UPDATE team_users SET restricted=$0,version=version+1 WHERE id=$1", restricted, user.Id);
        long affected = s.Number("SELECT COUNT(*) FROM posts WHERE owner=$0 AND ended=0 AND ends>$1", user.Id, now);
        // Owner posts are frozen by the effective state, not by overwriting the independent moderation flag.
        s.Exec("UPDATE posts SET version=version+1 WHERE owner=$0 AND ended=0 AND ends>$1", user.Id, now);
        s.Exec("""
            UPDATE applications SET unread_user=1,version=version+1
            WHERE status IN ('pending','joined') AND post_id IN (SELECT id FROM posts WHERE owner=$0 AND ended=0 AND ends>$1)
            """, user.Id, now);
        if (!restricted) return affected;

        s.Exec("DELETE FROM sessions WHERE user_id=$0", user.Id);
        const string elsewhere = """
            FROM applications a JOIN posts p ON p.id=a.post_id
            WHERE a.user_id=$0 AND a.status IN ('pending','joined') AND p.owner<>$0 AND p.ended=0 AND p.ends>$1
            """;
        affected += s.Number("SELECT COUNT(*) " + elsewhere, user.Id, now);
        s.Exec("UPDATE posts SET version=version+1 WHERE id IN (SELECT p.id " + elsewhere + ")", user.Id, now);
        s.Exec("""
            UPDATE applications SET status='removed',contact=NULL,unread_user=1,unread_owner=1,version=version+1
            WHERE id IN (SELECT a.id
            """ + " " + elsewhere + ")", user.Id, now);
        return affected;
    }

    public object CleanupPreview(TeamCleanupInput input, string admin, string session)
    {
        int days = ModerationDays(input.Days);
        var ids = input.Ids;
        if (ids is null || ids.Length is < 1 or > CleanupSelectionLimit ||
            ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 64 || id.Any(char.IsControl)))
            throw TeamFailure.Invalid("请选择当前页的账号来预览清理。", "ids");
        string binding = CleanupBinding(admin, session);
        return db.Write(s =>
        {
            long now = Now, cutoff = now - days * DayMs, expires = now + 5 * MinuteMs;
            List<CleanupChoice> eligible = [];
            List<CleanupCandidate> candidates = [];
            List<CleanupSkip> skipped = [];
            foreach (string userId in ids.Distinct(StringComparer.Ordinal))
            {
                var user = FindAdminUser(s, userId, now);
                if (CleanupReason(s, user, cutoff) is { } reason)
                    skipped.Add(new(userId, user?.Username ?? "已不存在的账号", reason));
                else
                {
                    eligible.Add(new(userId, user!.Username, user.Version));
                    candidates.Add(new(userId, user.Version, user.LastActiveAt));
                }
            }
            string id = Id();
            s.Exec("DELETE FROM previews WHERE expires<=$0", now);
            s.Exec("INSERT INTO previews(id,session,expires,payload) VALUES($0,$1,$2,$3)", id, binding, expires,
                Encode(new CleanupPlan(cutoff, days, candidates.ToArray(), skipped.ToArray())));
            long used = s.Number("SELECT COUNT(*) FROM team_users");
            return new { id, eligible, skipped, used, limit = ReadSettings(s).Limit, expiresAt = Date(expires),
                asOf = Date(now), days, projectedUsed = used - eligible.Count };
        });
    }

    public object CleanupConfirm(TeamCleanupConfirm input, string admin, string session)
    {
        string id = Request(input.Id), request = Request(input.RequestId);
        string actor = ModerationActor(admin), binding = CleanupBinding(admin, session);
        string intent = "cleanup:" + id + ":" + binding;
        List<string> removed = [];
        var result = db.Write(s =>
        {
            if (Recall(s, actor, request, intent) is { } completed) return Decode<CleanupResult>(completed);
            long now = Now;
            string payload = s.One("SELECT payload FROM previews WHERE id=$0 AND session=$1 AND expires>$2", r => r.GetString(0), id, binding, now)
                ?? throw new TeamFailure(409, "PREVIEW_EXPIRED", "清理预览已失效，请重新预览。");
            var plan = Decode<CleanupPlan>(payload);
            var skipped = plan.Skipped.ToList();
            s.Exec("PRAGMA secure_delete=ON");
            foreach (var entry in plan.Candidates)
            {
                var user = FindAdminUser(s, entry.Id, now);
                if (CleanupReason(s, user, plan.Cutoff, entry) is { } reason)
                {
                    skipped.Add(new(entry.Id, user?.Username ?? "已不存在的账号", reason));
                    continue;
                }
                // Keep minimal report history without labels or notes from deleted objects or their author.
                s.Exec("""
                    UPDATE reports SET object_id='',label='原对象已清理',notes='',version=version+1
                    WHERE (type='post' AND object_id IN (SELECT id FROM posts WHERE owner=$0))
                       OR (type='application' AND object_id IN (SELECT a.id FROM applications a JOIN posts p ON p.id=a.post_id
                           WHERE a.user_id=$0 OR p.owner=$0))
                    """, entry.Id);
                s.Exec("UPDATE reports SET notes='',version=version+1 WHERE reporter=$0 AND notes<>''", entry.Id);
                s.Exec("DELETE FROM requests WHERE actor=$0", entry.Id);
                // Counterparties keep a history entry without any deleted user's content or identifiers.
                s.Exec("""
                    INSERT OR IGNORE INTO application_history(id,user_id)
                    SELECT a.id,a.user_id FROM applications a JOIN posts p ON p.id=a.post_id
                    WHERE p.owner=$0 AND a.user_id<>$0
                    """, entry.Id);
                // Sessions, owned posts and application relationships cascade; the email_claims entry does not.
                s.Exec("DELETE FROM team_users WHERE id=$0", entry.Id);
                removed.Add(entry.Id);
            }
            s.Exec("DELETE FROM previews WHERE id=$0", id);
            var outcome = new CleanupResult(removed.Count, skipped.ToArray(), s.Number("SELECT COUNT(*) FROM team_users"), ReadSettings(s).Limit);
            var counts = string.Join("；", skipped.GroupBy(x => x.Reason).Select(x => $"{x.Key}：{x.Count()}"));
            ModerationAudit(s, admin, "cleanup", $"未活跃阈值 {plan.Days} 天；跳过 {skipped.Count} 个。{counts}", now, removed.Count);
            Finish(s, actor, request, intent, Encode(outcome), now);
            return outcome;
        });
        foreach (var removedId in removed) cache.Remove("team:failed:" + removedId);
        return result;
    }

    public object CleanupReceipt(string id, string requestId, string admin, string session) => db.Read(s =>
    {
        string intent = "cleanup:" + Request(id) + ":" + CleanupBinding(admin, session);
        var result = Recall(s, ModerationActor(admin), Request(requestId), intent);
        return result is null ? throw TeamFailure.Missing() : Decode<CleanupResult>(result);
    });

    private static string? CleanupReason(TeamSql s, AdminUserRow? user, long cutoff, CleanupCandidate? before = null)
    {
        if (user is null) return "账号不存在或已清理";
        if (before is not null && user.LastActiveAt != before.Activity) return "预览后已有主动活动";
        if (user.LastActiveAt.ToUnixTimeMilliseconds() >= cutoff) return "尚未超过指定的未活跃天数";
        if (user.Restricted) return "账号已限制，不纳入常规清理";
        if (user.ActiveRelations != 0) return "仍有未结束的召集、待确认报名或组队关系";
        if (s.Number("""
            SELECT EXISTS(SELECT 1 FROM reports r WHERE r.status='pending' AND
                (r.reporter=$0 OR (r.type='post' AND EXISTS(SELECT 1 FROM posts p WHERE p.id=r.object_id AND p.owner=$0))
                 OR (r.type='application' AND EXISTS(SELECT 1 FROM applications a JOIN posts p ON p.id=a.post_id
                     WHERE a.id=r.object_id AND (a.user_id=$0 OR p.owner=$0)))))
            """, user.Id) != 0) return "仍有待处理的相关举报";
        return before is not null && user.Version != before.Version ? "预览后账号状态已变化" : null;
    }

    public object AdminPosts(string? q, int? page)
    {
        string query = ModerationQuery(q, 128);
        return db.Read(s =>
        {
            long now = Now;
            var posts = s.All(PostSelect + " ORDER BY p.created DESC,p.id", ReadPost);
            return Page(posts.Where(p => query.Length == 0 || p.Doc.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || p.Nickname.Contains(query, StringComparison.OrdinalIgnoreCase)).Select(p => AdminPostView(p, now)), page);
        });
    }

    public object AdminPostState(string id, TeamAction input, string admin)
    {
        var action = Choice(input.Action, ["hide", "restore", "pin", "unpin"], "action");
        return ModerationChange("post", id, input, action, admin, (s, now) =>
        {
            var post = GetPost(s, id);
            Version(post.Version, input.ExpectedVersion);
            return SetPostModeration(s, post, action, now);
        }, (s, now) => AdminPostView(GetPost(s, id), now));
    }

    private static object AdminPostView(Post post, long now) => new { post.Id, post.Doc.Title, post.Nickname, state = State(post, now),
        post.Pinned, post.Version, closesAt = Date(post.Closes), moderationHidden = post.Hidden, ownerRestricted = post.Restricted };

    private static long SetPostModeration(TeamSql s, Post post, string action, long now)
    {
        bool hidden = action == "hide" || action != "restore" && post.Hidden;
        bool pinned = action == "pin" || action != "unpin" && post.Pinned;
        if (hidden == post.Hidden && pinned == post.Pinned) return 0;
        s.Exec("UPDATE posts SET hidden=$0,pinned=$1,updated=MAX(updated,$2),version=version+1 WHERE id=$3", hidden, pinned, now, post.Id);
        if (hidden != post.Hidden && !post.Restricted && !post.Ended && post.Ends > now)
            s.Exec("""
                UPDATE applications SET unread_user=1,version=version+1 WHERE post_id=$0 AND status IN ('pending','joined')
                """, post.Id);
        return 1;
    }

    public object Reports(int? page) => db.Read(s => Page(s.All(AdminReportsSql + " ORDER BY status!='pending',created DESC,id", ReadAdminReport), page));
    private static AdminReportRow ReadAdminReport(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        r.GetString(4), r.GetString(5), r.GetString(6), Date(r.GetInt64(7)), r.GetInt64(8));
    private static AdminReportRow GetAdminReport(TeamSql s, string id)
        => s.One(AdminReportsSql + " WHERE id=$0", ReadAdminReport, id) ?? throw TeamFailure.Missing();

    public object ResolveReport(string id, TeamAction input, string admin)
    {
        var action = Choice(input.Action, ["resolve", "dismiss", "hide", "restrict"], "action");
        return ModerationChange("report", id, input, action, admin, (s, now) =>
        {
            var report = GetAdminReport(s, id);
            Version(report.Version, input.ExpectedVersion);
            if (report.Status != "pending") throw TeamFailure.Changed();
            long affected = 1;
            if (action == "hide")
            {
                if (report.Type != "post") throw TeamFailure.Invalid("只能通过召集帖举报下架对应召集。", "action");
                affected += SetPostModeration(s, GetPost(s, report.ObjectId), "hide", now);
            }
            else if (action == "restrict")
            {
                string userId = report.Type switch
                {
                    "post" => GetPost(s, report.ObjectId).Owner,
                    "application" => GetApplication(s, report.ObjectId).UserId,
                    _ => throw TeamFailure.Changed()
                };
                affected += SetRestriction(s, FindUser(s, userId) ?? throw TeamFailure.Missing(), true, now);
            }
            s.Exec("UPDATE reports SET status=$0,version=version+1 WHERE id=$1", action == "dismiss" ? "dismissed" : "resolved", id);
            return affected;
        }, (s, _) => GetAdminReport(s, id));
    }

    public object GetSettings() => db.Read(s =>
    {
        var settings = ReadSettings(s);
        return settings with { RegisterOpen = settings.RegisterOpen && RegistrationReady };
    });
    public object SaveSettings(TeamSettingsInput input, string admin)
    {
        _ = ModerationActor(admin);
        if (input.RegisterOpen && !RegistrationReady)
            throw new TeamFailure(409, "SIGNUP_NOT_READY", "登记记录尚未核对，暂不能开放注册。", "registerOpen");
        if (input.Limit < 1) throw TeamFailure.Invalid("注册总上限须为正整数。", "limit");
        if (input.ActivePostsLimit < 1) throw TeamFailure.Invalid("有效召集上限须为正整数。", "activePostsLimit");
        string announcement = Plain(input.Announcement, 500, "announcement");
        return db.Write(s =>
        {
            Version(ReadSettings(s).Version, input.ExpectedVersion);
            s.Exec("UPDATE settings SET register_open=$0,cap=$1,posts_cap=$2,announcement=$3,version=version+1 WHERE id=1",
                input.RegisterOpen, input.Limit, input.ActivePostsLimit, announcement);
            ModerationAudit(s, admin, "settings", "更新注册、召集限制或普通公告。", Now, 1);
            return ReadSettings(s);
        });
    }

    private object ModerationChange<T>(string kind, string id, TeamAction input, string action, string admin,
        Func<TeamSql, long, long> apply, Func<TeamSql, long, T> read)
    {
        string actor = ModerationActor(admin), request = Request(input.RequestId);
        string reason = Plain(input.Reason, 200, "reason", required: true);
        string intent = db.Mark("admin-action:" + Encode(new { kind, id, action, reason, input.ExpectedVersion }));
        return db.Write(s =>
        {
            long now = Now;
            string? old = Recall(s, actor, request, intent);
            long affected = old is null ? apply(s, now) : Decode<long>(old);
            if (old is null)
            {
                ModerationAudit(s, admin, kind + ":" + action, reason, now, affected);
                Finish(s, actor, request, intent, Encode(affected), now);
            }
            return new { item = read(s, now), affected };
        });
    }

    private string CleanupBinding(string admin, string session)
    {
        if (string.IsNullOrWhiteSpace(session)) throw TeamFailure.Denied();
        return db.Mark("admin-cleanup:" + Encode(new { actor = ModerationActor(admin), session }));
    }
    private static string ModerationActor(string admin)
        => string.IsNullOrWhiteSpace(admin) ? throw TeamFailure.Denied() : "admin:" + admin;
    private static void ModerationAudit(TeamSql s, string admin, string kind, string reason, long now, long count)
        => s.Exec("INSERT INTO admin_actions(id,by_admin,kind,reason,at,count) VALUES($0,$1,$2,$3,$4,$5)", Id(), admin, kind, reason, now, count);
    private static int ModerationDays(int days) => days is >= 1 and <= 365 ? days : throw TeamFailure.Invalid("请输入 1 至 365 天。", "days");
    private static string ModerationQuery(string? value, int max)
    {
        string query = (value ?? "").Trim();
        return query.Length <= max && !query.Any(char.IsControl) ? query : throw TeamFailure.Invalid("搜索条件无效。", "q");
    }
}
