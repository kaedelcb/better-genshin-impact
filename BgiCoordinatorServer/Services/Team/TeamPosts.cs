using Microsoft.Data.Sqlite;
using static BgiCoordinatorServer.Services.Team.TeamValues;

namespace BgiCoordinatorServer.Services.Team;

internal sealed partial class TeamService
{
    private sealed record Post(string Id, string Owner, string Nickname, bool Restricted, long Created, long Updated, long Closes, long Ends,
        string? Contact, bool Paused, bool Ended, bool Hidden, bool Pinned, long Version, TeamPostInput Doc, int Joined);
    private sealed record Application(string Id, string PostId, string UserId, string Status, long Version, TeamProfile Profile,
        string Message, string? Contact, bool UnreadUser, bool UnreadOwner);
    private sealed record Repeat(string Intent, string Value);
    private const string PostSelect = """
        SELECT p.id,p.owner,u.profile,u.restricted,p.created,p.updated,p.closes,p.ends,p.contacts,p.paused,p.ended,p.hidden,p.pinned,p.version,p.doc,
               (SELECT COUNT(*) FROM applications a WHERE a.post_id=p.id AND a.status='joined')
        FROM posts p JOIN team_users u ON u.id=p.owner
        """;
    private const string ApplicationSelect = "SELECT id,post_id,user_id,status,version,profile,message,contact,unread_user,unread_owner FROM applications";
    private static Post ReadPost(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), Decode<TeamProfile>(r.GetString(2)).Nickname ?? "联机旅人",
        r.GetBoolean(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8),
        r.GetBoolean(9), r.GetBoolean(10), r.GetBoolean(11), r.GetBoolean(12), r.GetInt64(13), Decode<TeamPostInput>(r.GetString(14)), r.GetInt32(15));
    private static Application ReadApplication(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
        Decode<TeamProfile>(r.GetString(5)), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetBoolean(8), r.GetBoolean(9));
    private static Post GetPost(TeamSql s, string id) => s.One(PostSelect + " WHERE p.id=$0", ReadPost, id) ?? throw TeamFailure.Missing();
    private static Application GetApplication(TeamSql s, string id) => s.One(ApplicationSelect + " WHERE id=$0", ReadApplication, id) ?? throw TeamFailure.Missing();
    private static string State(Post p, long now) => p.Hidden || p.Restricted ? "hidden" : p.Ended ? "ended" : p.Closes <= now ? "expired" :
        p.Paused ? "paused" : p.Joined >= p.Doc.Slots ? "full" : "open";
    private static bool CanContact(Post p, long now) => !p.Hidden && !p.Restricted && !p.Ended && p.Ends > now;
    private static string AppStatus(Application application, Post post, long now) => application.Status switch
    {
        "pending" when post.Ended || post.Closes <= now => "closed",
        "joined" when post.Ended || post.Ends <= now => "closed",
        _ => application.Status
    };
    private static object Card(Post post, long now) => new
    {
        post.Id, ownerId = post.Owner, post.Nickname, post.Version, state = State(post, now),
        createdAt = Date(post.Created), updatedAt = Date(post.Updated), closesAt = Date(post.Closes), endsAt = Date(post.Ends),
        post.Doc.StartsAt, post.Doc.Type, post.Doc.Title, post.Doc.Region, post.Doc.Tasks, post.Doc.Times, post.Doc.Flexible,
        post.Doc.Roles, post.Doc.Requirements, post.Doc.Existing, post.Doc.Slots, post.Joined, remaining = post.Doc.Slots - post.Joined,
        post.Doc.Notes, post.Doc.AltAccounts, post.Doc.Worlds, post.Doc.AcceptsNew, post.Doc.ContactKind, post.Doc.RecruitMode, post.Pinned
    };
    private static object ApplicationView(Application row, Post post, long now, bool self, bool embedPost)
    {
        string status = AppStatus(row, post, now);
        bool privatePost = State(post, now) == "hidden" && self;
        return new { row.Id, row.PostId, row.UserId, profile = ProfileView(row.Profile), row.Message, status,
            row.Version, unread = self ? row.UnreadUser : row.UnreadOwner,
            contactNumber = self && status is "pending" or "joined" && CanContact(post, now) ? row.Contact : null,
            post = embedPost ? privatePost ? new { post.Id, state = "hidden", title = "召集帖已下架" } : Card(post, now) : null };
    }

    public object Posts(string? viewer, string? query, string? task, string? region, string? type, string? character,
        bool? open, bool? match, string? slot, int? page) => db.Read(s =>
    {
        if (query?.Length > 100 || slot?.Length > 10 || character?.Length > 100) throw TeamFailure.Invalid("筛选条件过长。");
        var now = Now;
        var cards = s.All(PostSelect + " WHERE p.hidden=0 AND u.restricted=0 ORDER BY p.pinned DESC,p.created DESC,p.id DESC", ReadPost);
        var profile = match == true && viewer is not null ? RequireUser(s, viewer).Profile : null;
        bool filteringTime = Minute(slot, out var minute);
        return Page(cards.Where(p =>
        {
            var postState = State(p, now);
            if (open != false && postState != "open") return false;
            if (!string.IsNullOrWhiteSpace(query) && !string.Join(' ', p.Doc.Title, p.Doc.Notes, p.Nickname).Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(task) && !p.Doc.Tasks!.Contains(task)) return false;
            if (!string.IsNullOrEmpty(region) && p.Doc.Region != region) return false;
            if (!string.IsNullOrEmpty(type) && p.Doc.Type != type) return false;
            if (!string.IsNullOrEmpty(character) && !p.Doc.Requirements!.Concat(p.Doc.Roles!).Any(r => r.Id == character)) return false;
            var times = Availability(p.Doc);
            if (filteringTime && !times.Any(t => Minute(t.Start, out var start) && Minute(t.End, out var end) &&
                (t.NextDay ? minute >= start || minute < end : minute >= start && minute < end))) return false;
            return profile is null || p.Doc.Region == profile.Region && p.Doc.Tasks!.Intersect(profile.Tasks ?? []).Any() &&
                (profile.Flexible || p.Doc.Flexible || Overlap(times, profile.Times));
        }).Select(p => Card(p, now)), page);
    });
    private static TeamSlot[] Availability(TeamPostInput doc)
    {
        if (doc.Type != "short" || doc.StartsAt is not { } starts || doc.EndsAt is not { } ends) return doc.Times ?? [];
        var begin = starts.ToOffset(TimeSpan.FromHours(8));
        var end = ends.ToOffset(TimeSpan.FromHours(8));
        return [new(((int)begin.DayOfWeek + 6) % 7 + 1, begin.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            end.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), begin.Date != end.Date)];
    }
    private static object Page<T>(IEnumerable<T> records, int? page)
    {
        const int pageSize = 20;
        var list = records.ToList();
        var current = Math.Clamp(page ?? 1, 1, Math.Max(1, (list.Count + pageSize - 1) / pageSize));
        return new { items = list.Skip((current - 1) * pageSize).Take(pageSize).ToArray(), total = list.Count, page = current, pageSize };
    }
    public object PublicPost(string id) => db.Read(s =>
    {
        var post = GetPost(s, id);
        return State(post, Now) == "hidden" ? throw TeamFailure.Missing() : Card(post, Now);
    });
    public object OwnerPost(string userId, string id) => db.Read(s =>
    {
        RequireUser(s, userId);
        var post = GetPost(s, id);
        if (post.Owner != userId) throw TeamFailure.Denied();
        return new { post = Card(post, Now), contactNumber = CanContact(post, Now) ? post.Contact : null };
    });
    public object SavePost(string userId, string? id, TeamPostInput input) => db.Write(s =>
    {
        RequireUser(s, userId);
        var now = Now;
        var command = id is null ? Request(input.RequestId) : null;
        if (command is not null && Recall(s, userId, command, "post:create") is { } old) return Card(GetPost(s, old), now);
        var current = id is null ? null : GetPost(s, id);
        if (current is not null)
        {
            if (current.Owner != userId) throw TeamFailure.Denied();
            Version(current.Version, input.ExpectedVersion);
            if (State(current, now) is "hidden" or "ended" or "expired") throw TeamFailure.Changed();
        }
        var doc = NormalizePost(input, current, now, out var contact, out long closes, out long ends);
        if (current is null)
        {
            if (s.Number("SELECT COUNT(*) FROM posts WHERE owner=$0 AND ended=0 AND ends>$1", userId, now) >= ReadSettings(s).ActivePostsLimit)
                throw new TeamFailure(409, "POST_LIMIT", "进行中的召集已达上限，请先结束或等待到期。");
            id = Id();
            s.Exec("INSERT INTO posts(id,owner,created,updated,closes,ends,contacts,doc) VALUES($0,$1,$2,$2,$3,$4,$5,$6)",
                id, userId, now, closes, ends, contact, Encode(doc));
            Finish(s, userId, command!, "post:create", id, now);
        }
        else
        {
            bool active = s.Number("SELECT COUNT(*) FROM applications WHERE post_id=$0 AND status IN ('pending','joined')", id) != 0;
            if (doc.Slots < current.Joined) throw TeamFailure.Invalid("招募名额不能少于已加入人数。", "slots");
            if (active && (current.Doc.Region != doc.Region || current.Doc.Type != doc.Type || !current.Doc.Tasks!.SequenceEqual(doc.Tasks!) ||
                !current.Doc.Times!.SequenceEqual(doc.Times!) || current.Doc.StartsAt != doc.StartsAt || current.Ends != ends && doc.Type == "short" ||
                closes < current.Closes || current.Doc.RecruitMode != doc.RecruitMode || current.Doc.ContactKind != doc.ContactKind || current.Contact != contact))
                throw TeamFailure.Invalid("已有报名，不能更改队伍时间、区服、任务或联系方式；可另发新帖。", "type");
            s.Exec("UPDATE posts SET updated=$0,closes=$1,ends=$2,contacts=$3,doc=$4,version=version+1 WHERE id=$5", now, closes, ends, contact, Encode(doc), id);
            if (doc.Slots == current.Joined) ClosePending(s, id!, "notSelected");
        }
        Participate(s, userId, now);
        ExpireContacts(s, now);
        return Card(GetPost(s, id!), now);
    });
    private static TeamPostInput NormalizePost(TeamPostInput input, Post? current, long now, out string? contact, out long closes, out long ends)
    {
        var type = Choice(input.Type, ["short", "long"], "type");
        var region = Choice(input.Region, Regions, "region");
        var tasks = TaskSet(input.Tasks);
        var times = type == "long" ? Schedule(input.Times) : [];
        var notes = Plain(input.Notes, 500, "notes");
        var title = Plain(input.Title, 60, "title", true);
        Resources(input.AltAccounts, input.Worlds);
        if (tasks.Contains("其他") && notes.Length == 0) throw TeamFailure.Invalid("请选择联机内容，或在说明中补充“其他”的具体内容。", "notes");
        if (input.Existing < 1 || input.Slots < 1 || input.Existing > 98 || input.Slots > 99 - input.Existing)
            throw TeamFailure.Invalid("已有和新增的总玩家数须在 2 至 99 之间。", "slots");
        if (type == "short")
        {
            if (input.StartsAt is not { } start) throw TeamFailure.Invalid("请选择开组时间。", "startsAt");
            var end = input.EndsAt ?? start.AddHours(2);
            if (end <= start || end - start >= TimeSpan.FromDays(1)) throw TeamFailure.Invalid("活动结束必须在开始后 24 小时以内。", "endsAt");
            var cutoff = input.ClosesAt ?? start;
            if (cutoff > start) throw TeamFailure.Invalid("报名截止时间不能晚于开组时间。", "closesAt");
            input = input with { StartsAt = start, EndsAt = end };
            closes = cutoff.ToUnixTimeMilliseconds(); ends = end.ToUnixTimeMilliseconds();
        }
        else
        {
            if (times.Length == 0 && !input.Flexible) throw TeamFailure.Invalid("请选择常用时间，或勾选时间可协商。", "times");
            closes = input.ClosesAt?.ToUnixTimeMilliseconds() ?? current?.Closes ?? now + 14 * DayMs;
            ends = closes; input = input with { StartsAt = null, EndsAt = null };
        }
        if (closes <= now || closes > now + 90 * DayMs) throw TeamFailure.Invalid("报名截止须在未来 90 天内。", "closesAt");
        contact = Contact(input.ContactNumber, true);
        return input with { Title = title, Type = type, Region = region, Tasks = tasks, Times = times, Roles = RoleSet(input.Roles),
            Requirements = RoleSet(input.Requirements, true), Notes = notes, RecruitMode = Choice(input.RecruitMode, ["approval", "direct"], "recruitMode"),
            ContactKind = Choice(input.ContactKind, ["group", "qq"], "contactKind"), ContactNumber = null, RequestId = null, ExpectedVersion = 0 };
    }
    public object PostState(string owner, string id, TeamAction input) => db.Write(s =>
    {
        RequireUser(s, owner);
        var now = Now;
        var post = GetPost(s, id);
        if (post.Owner != owner) throw TeamFailure.Denied();
        var request = Request(input.RequestId);
        string intent = $"post:{id}:{input.Action}";
        if (Recall(s, owner, request, intent) is not null) return Card(post, now);
        Version(post.Version, input.ExpectedVersion);
        var state = State(post, now);
        switch (input.Action)
        {
            case "pause" when state is "open" or "full":
                s.Exec("UPDATE posts SET paused=1 WHERE id=$0", id); break;
            case "resume" when state == "paused":
                s.Exec("UPDATE posts SET paused=0 WHERE id=$0", id); break;
            case "renew" when (state is "open" or "full" or "paused") && post.Doc.Type == "long":
                long until = post.Closes + 14 * DayMs;
                if (until > now + 90 * DayMs) throw TeamFailure.Invalid("续期后不能超过未来 90 天。");
                s.Exec("UPDATE posts SET closes=$0,ends=$0 WHERE id=$1", until, id); break;
            case "end" when !post.Ended && post.Ends > now:
                s.Exec("UPDATE posts SET ended=1, contacts=NULL WHERE id=$0", id);
                s.Exec("UPDATE applications SET status='closed',contact=NULL,unread_user=1,unread_owner=0,version=version+1 WHERE post_id=$0 AND status IN ('pending','joined')", id);
                break;
            default: throw TeamFailure.Changed();
        }
        s.Exec("UPDATE posts SET updated=$0,version=version+1 WHERE id=$1", now, id);
        Participate(s, owner, now);
        Finish(s, owner, request, intent, id, now);
        return Card(GetPost(s, id), now);
    });
    public object Applications(string owner, string id) => db.Read(s =>
    {
        RequireUser(s, owner);
        var post = GetPost(s, id);
        if (post.Owner != owner) throw TeamFailure.Denied();
        return s.All(ApplicationSelect + " WHERE post_id=$0 ORDER BY status!='pending', rowid DESC", ReadApplication, id)
            .Select(row => ApplicationView(row, post, Now, false, false)).ToArray();
    });
    public object Mine(string userId) => db.Read(s =>
    {
        RequireUser(s, userId);
        var now = Now;
        var posts = s.All(PostSelect + " WHERE p.owner=$0 ORDER BY p.created DESC,p.id DESC", ReadPost, userId);
        var apps = s.All(ApplicationSelect + " WHERE user_id=$0 ORDER BY rowid DESC", ReadApplication, userId);
        var unread = apps.Count(a => a.UnreadUser) + s.Number("""
            SELECT COUNT(*) FROM applications a JOIN posts p ON p.id=a.post_id
            WHERE p.owner=$0 AND a.unread_owner=1 AND (a.status='removed' OR p.closes>$1 AND p.ended=0 AND a.status='pending')
            """, userId, now);
        var history = s.All("SELECT id FROM application_history WHERE user_id=$0 ORDER BY rowid DESC", r => (object)new
        {
            id = r.GetString(0), postId = "", userId, status = "closed", version = 1, unread = false,
            post = new { state = "ended", title = "原召集已结束（发起账号已清理）" }
        }, userId);
        return new { posts = posts.Select(p => Card(p, now)).ToArray(), applications = apps.Select(a =>
            ApplicationView(a, GetPost(s, a.PostId), now, true, true)).Concat(history).ToArray(), unread };
    });
    public void MarkRead(string userId, TeamRead input) => db.Write(s =>
    {
        RequireUser(s, userId);
        var row = GetApplication(s, input.Id ?? "");
        var post = GetPost(s, row.PostId);
        Version(row.Version, input.ExpectedVersion);
        if (row.UserId == userId) s.Exec("UPDATE applications SET unread_user=0 WHERE id=$0", row.Id);
        else if (post.Owner == userId) s.Exec("UPDATE applications SET unread_owner=0 WHERE id=$0", row.Id);
        else throw TeamFailure.Denied();
        return 0;
    });
    public object SaveApplication(string userId, string? postId, string? applicationId, TeamApplicationInput input) => db.Write(s =>
    {
        RequireUser(s, userId);
        var now = Now;
        var current = applicationId is null ? null : GetApplication(s, applicationId);
        var post = GetPost(s, postId ?? current!.PostId);
        if (post.Owner == userId || current is not null && current.UserId != userId) throw TeamFailure.Denied();
        string request = Request(input.RequestId);
        string intent = $"application:{post.Id}:{(current is null ? "new" : "edit")}";
        if (Recall(s, userId, request, intent) is { } previous) return ApplicationView(GetApplication(s, previous), post, now, true, true);
        var state = State(post, now);
        if (state == "full") throw new TeamFailure(409, "TEAM_FULL", "队伍已满，请查看最新人数。");
        if (current is null && state != "open" || current is not null && state is not ("open" or "paused")) throw TeamFailure.Changed();
        var profile = NormalizeProfile(input.Profile ?? throw TeamFailure.Invalid("请填写本次报名资料。", "profile"), contact: false);
        var message = Plain(input.Message, 200, "message");
        var contact = Contact(input.ContactNumber);
        if (current is not null)
        {
            Version(current.Version, input.ExpectedVersion);
            if (current.Status != "pending") throw TeamFailure.Changed();
            s.Exec("UPDATE applications SET profile=$0,message=$1,contact=$2,unread_owner=1,version=version+1 WHERE id=$3",
                Encode(profile), message, contact, current.Id);
        }
        else
        {
            current = s.One(ApplicationSelect + " WHERE post_id=$0 AND user_id=$1", ReadApplication, post.Id, userId);
            Version(post.Version, input.PostVersion);
            Version(current?.Version ?? 0, input.ExpectedVersion);
            var status = post.Doc.RecruitMode == "direct" ? "joined" : "pending";
            if (current is null)
            {
                applicationId = Id();
                s.Exec("INSERT INTO applications(id,post_id,user_id,status,profile,message,contact) VALUES($0,$1,$2,$3,$4,$5,$6)",
                    applicationId, post.Id, userId, status, Encode(profile), message, contact);
            }
            else
            {
                if (current.Status is not ("withdrawn" or "left" or "notSelected")) throw TeamFailure.Changed();
                applicationId = current.Id;
                s.Exec("UPDATE applications SET status=$0,profile=$1,message=$2,contact=$3,unread_user=0,unread_owner=1,version=version+1 WHERE id=$4",
                    status, Encode(profile), message, contact, applicationId);
            }
            if (status == "joined" && post.Joined + 1 == post.Doc.Slots) ClosePending(s, post.Id, "notSelected");
        }
        s.Exec("UPDATE posts SET version=version+1 WHERE id=$0", post.Id);
        Participate(s, userId, now);
        Finish(s, userId, request, intent, applicationId!, now);
        ExpireContacts(s, now);
        return ApplicationView(GetApplication(s, applicationId!), GetPost(s, post.Id), now, true, true);
    });
    public object ApplicationState(string userId, string id, TeamAction input) => db.Write(s =>
    {
        RequireUser(s, userId);
        var now = Now;
        var row = GetApplication(s, id);
        var post = GetPost(s, row.PostId);
        bool self = row.UserId == userId;
        bool owner = post.Owner == userId;
        if (!self && !owner) throw TeamFailure.Denied();
        string request = Request(input.RequestId);
        string intent = $"application:{id}:{input.Action}";
        if (Recall(s, userId, request, intent) is not null) return ApplicationView(row, post, now, self, true);
        Version(row.Version, input.ExpectedVersion);
        var appState = AppStatus(row, post, now);
        var state = State(post, now);
        string next = input.Action switch
        {
            "withdraw" when self && appState == "pending" => "withdrawn",
            "leave" when self && appState == "joined" => "left",
            "accept" when owner && appState == "pending" && state == "open" => "joined",
            "decline" when owner && appState == "pending" && state is "open" or "paused" => "declined",
            "remove" when owner && appState == "joined" && state != "hidden" => "removed",
            "accept" when owner && state == "full" => throw new TeamFailure(409, "TEAM_FULL", "最后一个名额已被占用，请刷新。"),
            _ => throw TeamFailure.Changed()
        };
        if (next == "joined") RequireUser(s, row.UserId);
        s.Exec("UPDATE applications SET status=$0,contact=$1,unread_user=$2,unread_owner=$3,version=version+1 WHERE id=$4",
            next, next == "joined" ? row.Contact : null, !self, self, id);
        if (next == "joined" && post.Joined + 1 == post.Doc.Slots) ClosePending(s, post.Id, "notSelected");
        s.Exec("UPDATE posts SET version=version+1 WHERE id=$0", post.Id);
        Participate(s, userId, now);
        Finish(s, userId, request, intent, id, now);
        ExpireContacts(s, now);
        return ApplicationView(GetApplication(s, id), GetPost(s, post.Id), now, self, true);
    });
    public object ContactFor(string userId, string id) => db.Read(s =>
    {
        RequireUser(s, userId);
        var row = GetApplication(s, id);
        var post = GetPost(s, row.PostId);
        if (row.Status != "joined" || !CanContact(post, Now) || FindUser(s, row.UserId) is not { Restricted: false }) throw TeamFailure.Denied();
        if (row.UserId == userId) return new { kind = post.Doc.ContactKind!, number = post.Contact };
        if (post.Owner == userId) return new { kind = "qq", number = row.Contact };
        throw TeamFailure.Denied();
    });
    public object Report(string userId, TeamReportInput input) => db.Write(s =>
    {
        RequireUser(s, userId);
        string type = Choice(input.Type, ["post", "application"], "type");
        string objectId = input.ObjectId ?? "";
        string reason = input.Reason switch
        {
            "advertising" => "广告", "fake" => "虚假召集", "harassment" => "骚扰", "fraud" => "交易诈骗",
            "privacy" => "隐私", "other" => "其他", _ => Choice(input.Reason, ReportReasons, "reason")
        };
        string notes = Plain(input.Notes, 200, "notes");
        var post = type == "post" ? GetPost(s, objectId) : GetPost(s, GetApplication(s, objectId).PostId);
        if (type == "post" ? State(post, Now) == "hidden" : post.Owner != userId && GetApplication(s, objectId).UserId != userId)
            throw TeamFailure.Missing();
        var now = Now;
        if (s.Number("SELECT COUNT(*) FROM reports WHERE reporter=$0 AND created>$1", userId, now - DayMs) >= 10)
            throw new TeamFailure(429, "REPORT_SLOW", "举报过于频繁，请稍后再试。");
        s.Exec("INSERT OR IGNORE INTO reports(id,reporter,type,object_id,label,reason,notes,created) VALUES($0,$1,$2,$3,$4,$5,$6,$7)",
            Id(), userId, type, objectId, post.Doc.Title, reason, notes, now);
        return new { submitted = true };
    });
    private static void ClosePending(TeamSql s, string post, string status) => s.Exec("""
        UPDATE applications SET status=$0,contact=NULL,unread_user=1,unread_owner=0,version=version+1 WHERE post_id=$1 AND status='pending'
        """, status, post);
    internal void Sweep() => db.Write(s => { ExpireContacts(s, Now); return 0; });
    private static void ExpireContacts(TeamSql s, long now)
    {
        s.Exec("UPDATE posts SET contacts=NULL WHERE id IN (SELECT id FROM posts WHERE contacts IS NOT NULL AND (ended=1 OR ends<=$0) LIMIT 100)", now);
        s.Exec("""
            UPDATE applications SET status='closed',contact=NULL,version=version+1,unread_user=1,unread_owner=0
            WHERE id IN (SELECT a.id FROM applications a JOIN posts p ON p.id=a.post_id
              WHERE (a.status='pending' AND (p.ended=1 OR p.closes<=$0)) OR (a.status='joined' AND (p.ended=1 OR p.ends<=$0)) LIMIT 100)
            """, now);
    }
    private static string? Recall(TeamSql s, string actor, string id, string intent)
    {
        var old = s.One("SELECT intent,payload FROM requests WHERE actor=$0 AND id=$1", r => new Repeat(r.GetString(0), r.GetString(1)), actor, id);
        if (old is not null && old.Intent != intent) throw TeamFailure.Changed();
        return old?.Value;
    }
    private static void Finish(TeamSql s, string actor, string id, string intent, string payload, long now)
    {
        s.Exec("DELETE FROM requests WHERE at<$0", now - 7 * DayMs);
        s.Exec("INSERT INTO requests VALUES($0,$1,$2,$3,$4)", actor, id, intent, payload, now);
    }
}
