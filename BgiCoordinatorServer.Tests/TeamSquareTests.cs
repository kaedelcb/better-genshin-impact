using System.Text.Json;
using BgiCoordinatorServer.Services.Team;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace BgiCoordinatorServer.Tests;

public sealed class TeamSquareTests
{
    private const string Password = "fixture-password-only";
    private const string CaptainNumber = "209900001";
    private const string ApplicantNumber = "209900002";
    private const string ProfileNumber = "209900003";
    private const string Furina = "10000089";
    private const string Mavuika = "10000106";

    [Fact]
    public async Task LastRegistrationPlaceBelongsToOneCommittedAccount()
    {
        using var fixture = new Fixture();
        var service = fixture.Service;
        Assert.Equal(50L, fixture.Database.Read(s => s.Number("SELECT cap FROM settings")));
        Failure(() => service.Register(Login("closed"), "closed-fixture"), "SIGNUP_CLOSED", 409);

        fixture.SetSignup(open: true, limit: 2);
        var existing = fixture.Register("existing");
        var first = Login("first");
        var second = Login("second");
        var outcomes = await Race(
            () => FailureCode(() => service.Register(first, "source-first")),
            () => FailureCode(() => service.Register(second, "source-second")));

        Assert.Single(outcomes.Where(code => code is null));
        Assert.Contains("SIGNUP_FULL", outcomes);
        Assert.Equal((2L, 2L, 2L, 2L), RegistrationRows(fixture.Database));

        var (loser, source) = outcomes[0] == "SIGNUP_FULL" ? (first, "source-first") : (second, "source-second");
        fixture.SetSignup(open: true, limit: 1);
        Assert.Equal(existing.UserId, service.Login(Login("existing")).UserId);
        Assert.Equal(2L, fixture.Database.Read(s => s.Number("SELECT COUNT(*) FROM team_users")));
        Failure(() => service.Register(loser, source), "SIGNUP_FULL", 409);

        fixture.SetSignup(open: false, limit: 1);
        Failure(() => service.Register(loser, source), "SIGNUP_CLOSED", 409);
        fixture.SetSignup(open: true, limit: 3);
        var retried = service.Register(loser, source);
        Assert.True(service.ValidSession(retried.UserId, retried.Token));
        Assert.Equal((3L, 3L, 3L, 4L), RegistrationRows(fixture.Database));
    }

    [Theory]
    [InlineData("  SAME-NAME  ", "other@example.invalid", "USERNAME_USED")]
    [InlineData("other-name", "  SHARED+ONE@EXAMPLE.INVALID  ", "EMAIL_USED")]
    public async Task ConcurrentRegistrationRejectsNormalizedDuplicates(string username, string email, string expectedCode)
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true);
        var outcomes = await Race(
            () => FailureCode(() => fixture.Service.Register(Login("same-name", "shared+one@example.invalid"), "source-first")),
            () => FailureCode(() => fixture.Service.Register(Login(username, email), "source-second")));

        Assert.Single(outcomes.Where(code => code is null));
        Assert.Contains(expectedCode, outcomes);
        Assert.Equal((1L, 1L, 1L, 1L), RegistrationRows(fixture.Database));
        fixture.Service.Register(Login("new-alias", "shared+two@example.invalid"), "source-alias");
        Assert.Equal((2L, 2L, 2L, 2L), RegistrationRows(fixture.Database));
    }

    [Fact]
    public void SourceQuotaCountsSuccessfulRegistrationsWithinBothWindows()
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true);
        var service = fixture.Service;
        const string source = "reused-fixture-source";
        var first = service.Register(Login("first"), source);
        var storedPassword = fixture.Database.Read(s => s.One("SELECT password FROM team_users WHERE id=$0", r => r.GetString(0), first.UserId));
        Assert.False(string.IsNullOrWhiteSpace(storedPassword));
        Assert.NotEqual(Password, storedPassword);

        Failure(() => service.Register(Login("second"), source), "SIGNUP_SLOW", 429);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(10);
        service.Register(Login("second"), source);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(10);
        service.Register(Login("third"), source);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(10);
        Failure(() => service.Register(Login("fourth"), source), "SIGNUP_SLOW", 429);
        fixture.Register("independent");
        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        service.Register(Login("fourth"), source);
        Assert.Equal(5L, fixture.Database.Read(s => s.Number("SELECT COUNT(*) FROM team_users")));
    }

    [Fact]
    public void MatchingUsesCrossWeekOverlapAndSubmittedRoleSnapshots()
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true);
        var service = fixture.Service;
        var captain = fixture.Register("captain").UserId;
        var player = fixture.Register("player").UserId;
        var original = Profile("候选旅人") with
        {
            ExpectedVersion = Version(Json(service.Profile(player))),
            Flexible = false,
            Times = [new(7, "23:00", "01:00", true)],
            Roles = [new(Furina, 0), new(Mavuika, null)]
        };
        Failure(() => service.SaveProfile(player, original with { Roles = [new(Furina, 7)] }), "INVALID", 400, "roles");
        var saved = Json(service.SaveProfile(player, original));
        Assert.Equal(0, saved.GetProperty("roles")[0].GetProperty("constellation").GetInt32());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("roles")[1].GetProperty("constellation").ValueKind);

        var overlap = Post() with
        {
            Flexible = false,
            Times = [new(1, "00:30", "02:00", false)],
            Requirements = [new(Mavuika, 2, Required: true)]
        };
        var matching = Id(Json(service.SavePost(captain, null, overlap)));
        service.SavePost(captain, null, overlap with { Times = [new(1, "01:00", "02:00", false)], RequestId = RequestId() });
        service.SavePost(captain, null, overlap with { Region = "B服", RequestId = RequestId() });

        var list = Json(service.Posts(player, null, null, null, null, null, open: true, match: true, slot: null, page: 1));
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal(matching, Id(Assert.Single(list.GetProperty("items").EnumerateArray())));

        var snapshot = Apply() with { Profile = original with { Roles = [new(Furina, 0)] } };
        Assert.Equal("pending", Text(Json(Submit(service,player, matching, null, snapshot)), "status"));
        service.SaveProfile(player, original with { ExpectedVersion = Version(Json(service.Profile(player))), Roles = [new(Mavuika, 6)] });

        var entry = Assert.Single(Json(service.Applications(captain, matching)).EnumerateArray());
        var role = Assert.Single(entry.GetProperty("profile").GetProperty("roles").EnumerateArray());
        Assert.Equal(Furina, Id(role));
        Assert.Equal(0, role.GetProperty("constellation").GetInt32());
    }

    [Fact]
    public async Task LastDirectPlaceIsAllocatedOnceAndAnOldRetryCannotUndoLeaving()
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true);
        var service = fixture.Service;
        var captain = fixture.Register("captain").UserId;
        var first = fixture.Register("first").UserId;
        var second = fixture.Register("second").UserId;
        var post = Id(Json(service.SavePost(captain, null, Post(mode: "direct"))));
        var firstInput = Apply();
        var secondInput = Apply();
        Failure(() => Submit(service,captain, post, null, Apply()), "FORBIDDEN", 403);

        var outcomes = await Race(
            () => FailureCode(() => Submit(service,first, post, null, firstInput)),
            () => FailureCode(() => Submit(service,second, post, null, secondInput)));

        Assert.Single(outcomes.Where(code => code is null));
        Assert.Contains("TEAM_FULL", outcomes);
        var (winner, input) = outcomes[0] is null ? (first, firstInput) : (second, secondInput);
        var winnerView = Assert.Single(Json(service.Applications(captain, post)).EnumerateArray());
        Assert.Equal(winner, Text(winnerView, "userId"));
        Assert.Equal("joined", Text(winnerView, "status"));
        Assert.Equal(3, winnerView.GetProperty("profile").GetProperty("altAccounts").GetInt32());
        var full = Json(service.PublicPost(post));
        Assert.Equal("full", Text(full, "state"));
        Assert.Equal(4, full.GetProperty("existing").GetInt32() + full.GetProperty("joined").GetInt32());
        Assert.Equal(0, full.GetProperty("remaining").GetInt32());

        var retry = Json(Submit(service,winner, post, null, input));
        Assert.Equal(Id(winnerView), Id(retry));
        Assert.Equal(Version(winnerView), Version(retry));
        service.ApplicationState(winner, Id(retry), Command("leave", retry));
        var lateRetry = Json(Submit(service,winner, post, null, input));
        Assert.Equal(Id(retry), Id(lateRetry));
        Assert.Equal("left", Text(lateRetry, "status"));
        Assert.Equal(1, Json(service.PublicPost(post)).GetProperty("remaining").GetInt32());
        Failure(() => service.ContactFor(winner, Id(retry)), "FORBIDDEN", 403);
    }

    [Fact]
    public void ApprovalRechecksSnapshotVersionAndResolvesOtherPendingApplications()
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true);
        var service = fixture.Service;
        var captain = fixture.Register("captain").UserId;
        var first = fixture.Register("first").UserId;
        var second = fixture.Register("second").UserId;
        var post = Id(Json(service.SavePost(captain, null, Post())));
        var firstApp = Json(Submit(service,first, post, null, Apply()));
        var secondApp = Json(Submit(service,second, post, null, Apply()));
        Assert.Equal(1, Json(service.PublicPost(post)).GetProperty("remaining").GetInt32());
        var oldApproval = Command("accept", firstApp);
        Failure(() => service.ApplicationState(second, Id(firstApp), oldApproval), "FORBIDDEN", 403);

        var edit = Apply() with { ExpectedVersion = Version(firstApp), Message = "资料已补充" };
        var updated = Json(Submit(service,first, null, Id(firstApp), edit));
        Failure(() => service.ApplicationState(captain, Id(firstApp), oldApproval), "STATE_CHANGED", 409);
        Assert.Equal(1, Json(service.PublicPost(post)).GetProperty("remaining").GetInt32());
        var approval = Command("accept", updated);
        Assert.Equal("joined", Text(Json(service.ApplicationState(captain, Id(updated), approval)), "status"));
        var excluded = Assert.Single(Json(service.Mine(second)).GetProperty("applications").EnumerateArray());
        Assert.Equal(Id(secondApp), Id(excluded));
        Assert.Equal("notSelected", Text(excluded, "status"));
        Assert.True(excluded.GetProperty("unread").GetBoolean());
        Assert.Equal(0, Json(service.PublicPost(post)).GetProperty("remaining").GetInt32());
        Failure(() => service.ContactFor(second, Id(secondApp)), "FORBIDDEN", 403);
    }

    [Theory]
    [InlineData("group", ApplicantNumber)]
    [InlineData("qq", null)]
    public void TemporaryPostContactSurvivesTheSignupCutoffAndEndsWithTheActivity(string kind, string? applicantNumber)
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true);
        var service = fixture.Service;
        var captain = fixture.Register("captain");
        var player = fixture.Register("player");
        var outsider = fixture.Register("outsider");
        service.SaveProfile(player.UserId, Profile("候选旅人") with
        {
            ExpectedVersion = Version(Json(service.Profile(player.UserId))),
            ContactNumber = ProfileNumber
        });
        var start = fixture.Clock.Now.AddHours(12);
        var end = start.AddHours(2);
        var cutoff = start.AddMinutes(-10);
        var draft = Post(kind: kind) with { Type = "short", Slots = 2, StartsAt = start, ClosesAt = cutoff, EndsAt = end };
        Failure(() => service.SavePost(captain.UserId, null, draft with { Notes = $"QQ {CaptainNumber}" }), "INVALID", 400, "notes");
        var post = Id(Json(service.SavePost(captain.UserId, null, draft)));
        AssertPublicPostPrivateFieldsAreAbsent(Json(service.PublicPost(post)));
        var listed = Json(service.Posts(null, null, null, null, null, null, null, null, null, null));
        AssertPublicPostPrivateFieldsAreAbsent(Assert.Single(listed.GetProperty("items").EnumerateArray()));
        Failure(() => service.OwnerPost(outsider.UserId, post), "FORBIDDEN", 403);
        Failure(() => service.Applications(outsider.UserId, post), "FORBIDDEN", 403);
        Failure(() => service.SavePost(outsider.UserId, post, draft), "FORBIDDEN", 403);

        fixture.Clock.Now = cutoff.AddSeconds(-1);
        var pending = Json(Submit(service,player.UserId, post, null,
            Apply() with { ContactNumber = applicantNumber, Profile = Profile("候选旅人") with { ContactNumber = ProfileNumber } }));
        var application = Id(pending);
        var review = Assert.Single(Json(service.Applications(captain.UserId, post)).EnumerateArray());
        Assert.DoesNotContain(ApplicantNumber, review.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(ProfileNumber, review.GetRawText(), StringComparison.Ordinal);
        Failure(() => service.ContactFor(captain.UserId, application), "FORBIDDEN", 403);
        Failure(() => service.ContactFor(player.UserId, application), "FORBIDDEN", 403);
        service.ApplicationState(captain.UserId, application, Command("accept", pending));
        Assert.Equal(CaptainNumber, Text(Json(service.ContactFor(player.UserId, application)), "number"));
        Assert.Equal(kind, Text(Json(service.ContactFor(player.UserId, application)), "kind"));
        Assert.Equal(applicantNumber, Json(service.ContactFor(captain.UserId, application)).GetProperty("number").GetString());
        Failure(() => service.ContactFor(outsider.UserId, application), "FORBIDDEN", 403);
        AssertPublicPostPrivateFieldsAreAbsent(Json(service.PublicPost(post)));

        fixture.Reopen();
        service = fixture.Service;
        Assert.True(service.ValidSession(player.UserId, player.Token));
        fixture.Clock.Now = cutoff;
        Assert.Equal("expired", Text(Json(service.PublicPost(post)), "state"));
        Failure(() => Submit(service,outsider.UserId, post, null, Apply()), "STATE_CHANGED", 409);
        fixture.Clock.Now = cutoff.AddSeconds(1);
        Failure(() => Submit(service,outsider.UserId, post, null, Apply()), "STATE_CHANGED", 409);
        fixture.Clock.Now = start;
        Assert.Equal(CaptainNumber, Text(Json(service.ContactFor(player.UserId, application)), "number"));
        fixture.Clock.Now = end.AddSeconds(-1);
        Assert.Equal(CaptainNumber, Text(Json(service.ContactFor(player.UserId, application)), "number"));
        fixture.Clock.Now = end;
        Failure(() => service.ContactFor(player.UserId, application), "FORBIDDEN", 403);
        Failure(() => service.ContactFor(captain.UserId, application), "FORBIDDEN", 403);
        Assert.Equal(JsonValueKind.Null, Json(service.OwnerPost(captain.UserId, post)).GetProperty("contactNumber").ValueKind);
        service.Sweep();
        var remainingCopies = fixture.Database.Read(s => (
            s.Number("SELECT COUNT(*) FROM posts WHERE id=$0 AND contacts IS NOT NULL", post),
            s.Number("SELECT COUNT(*) FROM applications WHERE id=$0 AND contact IS NOT NULL", application)));
        Assert.Equal((0L, 0L), remainingCopies);
        Assert.Equal(ProfileNumber, Text(Json(service.Profile(player.UserId)), "contactNumber"));
    }

    [Fact]
    public void CleanupRechecksReturningUsersAndRetainsTheOriginalEmailClaimAfterRestart()
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true, limit: 6);
        var service = fixture.Service;
        const string email = "retired+fixture@example.invalid";
        const string admin = "fixture-admin";
        const string session = "fixture-admin-session";
        var idle = fixture.Register("idle-user", email, remember: true);
        var oldProfile = Profile("待清理名片") with
        {
            ExpectedVersion = Version(Json(service.Profile(idle.UserId))),
            ContactNumber = ProfileNumber
        };
        service.SaveProfile(idle.UserId, oldProfile);
        Failure(() => service.Register(Login("same-email", email), "before-cleanup"), "EMAIL_USED", 409, "email");
        var returning = fixture.Register("returning", remember: true);
        var captain = fixture.Register("captain");
        var pending = fixture.Register("pending");
        var restricted = fixture.Register("restricted");
        var reporter = fixture.Register("reporter");
        var post = Id(Json(service.SavePost(captain.UserId, null, Post())));
        Submit(service,pending.UserId, post, null, Apply());
        service.PostState(captain.UserId, post, Command("pause", Json(service.PublicPost(post))));
        service.UserState(restricted.UserId, Command("restrict", Json(service.UserDetails(restricted.UserId)), "测试账号限制"), admin);
        service.Report(reporter.UserId, new TeamReportInput("post", post, "其他", "待处理的测试举报"));

        // Both old accounts still have valid remembered sessions when the seven-day inactivity threshold has passed.
        fixture.Clock.Now = fixture.Clock.Now.AddDays(8);
        Assert.True(service.ValidSession(idle.UserId, idle.Token));
        Assert.True(service.ValidSession(returning.UserId, returning.Token));
        var selection = new TeamCleanupInput([idle.UserId, returning.UserId, captain.UserId, pending.UserId, restricted.UserId, reporter.UserId], 7);
        var expiring = Json(service.CleanupPreview(selection, admin, session));
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(5);
        Failure(() => service.CleanupConfirm(new TeamCleanupConfirm(Id(expiring), RequestId()), admin, session), "PREVIEW_EXPIRED", 409);
        var preview = Json(service.CleanupPreview(selection, admin, session));
        Assert.Equal(new[] { idle.UserId, returning.UserId }.Order(), preview.GetProperty("eligible").EnumerateArray().Select(Id).Order());
        var skips = preview.GetProperty("skipped").EnumerateArray().ToDictionary(Id, item => Text(item, "reason"));
        Assert.Contains("召集", skips[captain.UserId], StringComparison.Ordinal);
        Assert.Contains("报名", skips[pending.UserId], StringComparison.Ordinal);
        Assert.Contains("限制", skips[restricted.UserId], StringComparison.Ordinal);
        Assert.Contains("举报", skips[reporter.UserId], StringComparison.Ordinal);
        var confirm = new TeamCleanupConfirm(Id(preview), RequestId());
        Failure(() => service.CleanupConfirm(confirm, admin, "different-admin-session"), "PREVIEW_EXPIRED", 409);
        Assert.Equal(6L, RegistrationRows(fixture.Database).Users);

        var lastLogin = Json(service.UserDetails(returning.UserId)).GetProperty("lastLoginAt").GetDateTimeOffset();
        service.Activity(returning.UserId, new TeamActivity("search"));
        var updated = Json(service.UserDetails(returning.UserId));
        Assert.Equal(lastLogin, updated.GetProperty("lastLoginAt").GetDateTimeOffset());
        Assert.Equal(fixture.Clock.Now, updated.GetProperty("lastActiveAt").GetDateTimeOffset());
        fixture.SetSignup(open: false, limit: 6);
        var cleaned = Json(service.CleanupConfirm(confirm, admin, session));
        Assert.Equal(1, cleaned.GetProperty("removed").GetInt32());
        Assert.Equal(5L, cleaned.GetProperty("used").GetInt64());
        var skippedReturning = Assert.Single(cleaned.GetProperty("skipped").EnumerateArray().Where(item => Id(item) == returning.UserId));
        Assert.Contains("主动活动", Text(skippedReturning, "reason"), StringComparison.Ordinal);
        Assert.Equal(1, Json(service.CleanupConfirm(confirm, admin, session)).GetProperty("removed").GetInt32());
        Assert.Equal(1L, fixture.Database.Read(s => s.Number("SELECT COUNT(*) FROM admin_actions WHERE kind='cleanup' AND count=1")));
        Assert.False(service.ValidSession(idle.UserId, idle.Token));
        Assert.True(service.ValidSession(returning.UserId, returning.Token));
        Failure(() => service.Profile(idle.UserId), "FORBIDDEN", 403);
        Failure(() => service.Login(Login("idle-user")), "LOGIN_FAILED", 401);
        Failure(() => service.Register(Login("replacement"), "closed-after-cleanup"), "SIGNUP_CLOSED", 409);

        fixture.SetSignup(open: true, limit: 6);
        var counts = RegistrationRows(fixture.Database);
        Assert.Equal(5L, counts.Users);
        Assert.Equal(6L, counts.Claims);
        Failure(() => service.Register(Login("reuse-email", email), "open-after-cleanup"), "EMAIL_USED", 409, "email");
        Assert.Equal(counts, RegistrationRows(fixture.Database));

        fixture.Reopen();
        service = fixture.Service;
        var settings = Json(service.GetSettings());
        Assert.True(settings.GetProperty("registerOpen").GetBoolean());
        Assert.Equal(6, settings.GetProperty("limit").GetInt32());
        Assert.Equal(counts, RegistrationRows(fixture.Database));
        Failure(() => service.Register(Login("reuse-email", "  RETIRED+FIXTURE@EXAMPLE.INVALID  "), "restart-source"), "EMAIL_USED", 409, "email");
        Assert.Equal(counts, RegistrationRows(fixture.Database));
        var replacement = service.Register(Login("replacement"), "restart-source");
        var freshProfile = Json(service.Profile(replacement.UserId));
        Assert.NotEqual(idle.UserId, replacement.UserId);
        Assert.Equal(JsonValueKind.Null, freshProfile.GetProperty("nickname").ValueKind);
        Assert.Equal(JsonValueKind.Null, freshProfile.GetProperty("contactNumber").ValueKind);
        Assert.Empty(Json(service.Mine(replacement.UserId)).GetProperty("applications").EnumerateArray());
        Assert.Equal(6L, RegistrationRows(fixture.Database).Users);
        Assert.Equal(7L, RegistrationRows(fixture.Database).Claims);
    }

    [Fact]
    public void AStorageFailureRollsBackCleanupAndKeepsThePreviewUsable()
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true, limit: 2);
        var service = fixture.Service;
        const string admin = "fixture-admin";
        const string session = "fixture-admin-session";
        var first = fixture.Register("first", remember: true);
        var second = fixture.Register("second", remember: true);
        fixture.Clock.Now = fixture.Clock.Now.AddDays(8);
        var preview = Json(service.CleanupPreview(new TeamCleanupInput([first.UserId, second.UserId], 7), admin, session));
        var confirm = new TeamCleanupConfirm(Id(preview), RequestId());
        fixture.Database.Write(s =>
        {
            s.Exec("""
                CREATE TRIGGER fixture_cleanup_failure BEFORE INSERT ON admin_actions
                WHEN NEW.kind='cleanup' BEGIN SELECT RAISE(ABORT, 'fixture cleanup write failure'); END
                """);
            return 0;
        });

        Assert.Throws<SqliteException>(() => service.CleanupConfirm(confirm, admin, session));
        Assert.Equal(2L, RegistrationRows(fixture.Database).Users);
        Assert.True(service.ValidSession(first.UserId, first.Token));
        Assert.True(service.ValidSession(second.UserId, second.Token));
        fixture.Database.Write(s =>
        {
            s.Exec("DROP TRIGGER fixture_cleanup_failure");
            return 0;
        });
        Assert.Equal(2, Json(service.CleanupConfirm(confirm, admin, session)).GetProperty("removed").GetInt32());
        Assert.Equal(0L, RegistrationRows(fixture.Database).Users);
        Assert.Equal(2L, RegistrationRows(fixture.Database).Claims);
    }

    [Fact]
    public void ResolvingReportsAndRestoringHiddenPostsPreservesTheOriginalCutoff()
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true);
        var service = fixture.Service;
        var captain = fixture.Register("captain").UserId;
        var player = fixture.Register("player").UserId;
        const string admin = "fixture-admin";
        var cutoff = fixture.Clock.Now.AddHours(2);
        var post = Id(Json(service.SavePost(captain, null, Post(mode: "direct") with { ClosesAt = cutoff })));
        var application = Id(Json(Submit(service,player, post, null, Apply())));
        var reportInput = new TeamReportInput("post", post, "虚假召集", "测试举报");
        service.Report(player, reportInput);
        service.Report(player, reportInput);
        var report = Assert.Single(Json(service.Reports(1)).GetProperty("items").EnumerateArray());
        var dismissed = Json(service.ResolveReport(Id(report), Command("dismiss", report, "测试驳回"), admin)).GetProperty("item");
        Assert.Equal("dismissed", Text(dismissed, "status"));
        Assert.Equal("full", Text(Json(service.PublicPost(post)), "state"));

        var hidden = Json(service.AdminPostState(post, Command("hide", Json(service.PublicPost(post)), "测试下架"), admin)).GetProperty("item");
        Assert.Equal("hidden", Text(hidden, "state"));
        Failure(() => service.PublicPost(post), "NOT_FOUND", 404);
        Failure(() => service.ContactFor(player, application), "FORBIDDEN", 403);
        fixture.Clock.Now = cutoff;
        var restored = Json(service.AdminPostState(post, Command("restore", hidden, "测试恢复"), admin)).GetProperty("item");
        Assert.Equal("expired", Text(restored, "state"));
        Assert.Equal(cutoff, restored.GetProperty("closesAt").GetDateTimeOffset());
        Assert.Equal("expired", Text(Json(service.PublicPost(post)), "state"));
        Failure(() => service.ContactFor(player, application), "FORBIDDEN", 403);
    }

    [Fact]
    public void RestrictingAnApplicantReleasesTheirPlaceAndRevokesTheirSession()
    {
        using var fixture = new Fixture();
        fixture.SetSignup(open: true);
        var service = fixture.Service;
        var captain = fixture.Register("captain");
        var player = fixture.Register("player", remember: true);
        const string admin = "fixture-admin";
        var post = Id(Json(service.SavePost(captain.UserId, null, Post(mode: "direct"))));
        var application = Id(Json(Submit(service,player.UserId, post, null, Apply())));
        Assert.True(service.ValidSession(player.UserId, player.Token));
        Assert.Equal(ApplicantNumber, Text(Json(service.ContactFor(captain.UserId, application)), "number"));

        var user = Json(service.UserDetails(player.UserId));
        var restricted = Json(service.UserState(player.UserId, Command("restrict", user, "测试限制"), admin)).GetProperty("item");
        Assert.True(restricted.GetProperty("restricted").GetBoolean());
        Assert.False(service.ValidSession(player.UserId, player.Token));
        Assert.Equal(1, Json(service.PublicPost(post)).GetProperty("remaining").GetInt32());
        Failure(() => service.ContactFor(captain.UserId, application), "FORBIDDEN", 403);
        var restored = Json(service.UserState(player.UserId, Command("unrestrict", restricted, "测试解除限制"), admin)).GetProperty("item");
        Assert.False(restored.GetProperty("restricted").GetBoolean());
        Assert.False(service.ValidSession(player.UserId, player.Token));
        var newSession = service.Login(Login("player"));
        Assert.True(service.ValidSession(player.UserId, newSession.Token));
        Assert.Equal("removed", Text(Assert.Single(Json(service.Mine(player.UserId)).GetProperty("applications").EnumerateArray()), "status"));
    }

    private static void AssertPublicPostPrivateFieldsAreAbsent(JsonElement post)
    {
        Assert.False(post.TryGetProperty("contactNumber", out _));
        Assert.False(post.TryGetProperty("email", out _));
        var json = post.GetRawText();
        Assert.DoesNotContain(CaptainNumber, json, StringComparison.Ordinal);
        Assert.DoesNotContain(ApplicantNumber, json, StringComparison.Ordinal);
        Assert.DoesNotContain(ProfileNumber, json, StringComparison.Ordinal);
        Assert.DoesNotContain("example.invalid", json, StringComparison.OrdinalIgnoreCase);
    }

    private static (long Users, long Claims, long Sources, long Sessions) RegistrationRows(TeamDatabase database) => database.Read(s => (
        s.Number("SELECT COUNT(*) FROM team_users"),
        s.Number("SELECT COUNT(*) FROM email_claims"),
        s.Number("SELECT COUNT(*) FROM signup_sources"),
        s.Number("SELECT COUNT(*) FROM sessions")));

    private static string? FailureCode(Action operation)
    {
        var error = Record.Exception(operation);
        return error is null ? null : Assert.IsType<TeamFailure>(error).Code;
    }

    private static TeamFailure Failure(Action operation, string code, int status, string? field = null)
    {
        var failure = Assert.Throws<TeamFailure>(operation);
        Assert.Equal(code, failure.Code);
        Assert.Equal(status, failure.Status);
        Assert.Equal(field, failure.Field);
        return failure;
    }

    private static async Task<T[]> Race<T>(Func<T> first, Func<T> second)
    {
        using var barrier = new Barrier(2);
        Task<T> Run(Func<T> operation) => Task.Factory.StartNew(() =>
        {
            Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(10)), "Both test writers must reach the start gate.");
            return operation();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return await Task.WhenAll(Run(first), Run(second));
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, TeamDatabase.Json);
    private static string Text(JsonElement value, string field) => value.GetProperty(field).GetString()!;
    private static string Id(JsonElement value) => Text(value, "id");
    private static long Version(JsonElement value) => value.GetProperty("version").GetInt64();
    private static string RequestId() => Guid.NewGuid().ToString("N");
    private static TeamAction Command(string action, JsonElement current, string? reason = null) =>
        new(action, reason, RequestId(), Version(current));
    private static TeamLogin Login(string name, string? email = null, bool remember = false) =>
        new(name, Password, email ?? $"{name}@example.invalid", remember);

    private static TeamProfile Profile(string nickname) => new(ExpectedVersion: 0, Nickname: nickname, Region: "官服", Tasks: ["联机锄地"],
        Times: null, Flexible: true, Roles: null, AltAccounts: 3, Worlds: 1, Notes: null, ContactNumber: null);

    private static TeamApplicationInput Apply() => new(Profile("候选旅人"), null, ApplicantNumber, RequestId(), 0);

    private static object Submit(TeamService service, string user, string? post, string? application, TeamApplicationInput input)
        => service.SaveApplication(user, post, application, post is null ? input : input with { PostVersion = Version(Json(service.PublicPost(post))) });

    private static TeamPostInput Post(string mode = "approval", string kind = "group") => new(Title: "联机锄地测试", Type: "long", Region: "官服",
        Tasks: ["联机锄地"], Times: null, Flexible: true, Roles: null, Requirements: null, Existing: 3, Slots: 1, StartsAt: null, EndsAt: null,
        ClosesAt: null, Notes: null, AltAccounts: 0, Worlds: 0, AcceptsNew: true, RecruitMode: mode, ContactKind: kind,
        ContactNumber: CaptainNumber, RequestId: RequestId(), ExpectedVersion: 0);

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2027, 2, 8, 10, 0, 0, TimeSpan.FromHours(8));
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("team-square-");
        private readonly byte[] _key = Enumerable.Repeat((byte)42, 32).ToArray();
        private MemoryCache _cache = new(new MemoryCacheOptions());
        internal TestClock Clock { get; } = new();
        internal TeamDatabase Database { get; private set; } = null!;
        internal TeamService Service { get; private set; } = null!;

        internal Fixture()
        {
            try { Open(); }
            catch { Dispose(); throw; }
        }

        private void Open()
        {
            Database = new TeamDatabase(_directory.FullName, _key);
            Service = new TeamService(Database, Clock, _cache);
        }

        internal void Reopen()
        {
            _cache.Dispose();
            _cache = new MemoryCache(new MemoryCacheOptions());
            Open();
        }

        internal void SetSignup(bool open, int limit = 50)
        {
            var current = Json(Service.GetSettings());
            Service.SaveSettings(new TeamSettingsInput(open, limit, 3, "测试公告", Version(current)), "fixture-admin");
        }

        internal TeamService.Session Register(string name, string? email = null, bool remember = false) =>
            Service.Register(Login(name, email, remember), $"source-{name}");

        public void Dispose()
        {
            _cache.Dispose();
            _directory.Delete(recursive: true);
        }
    }
}
