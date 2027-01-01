using System.Globalization;
using System.Text.RegularExpressions;
using BgiCoordinatorServer.Models;

namespace BgiCoordinatorServer.Services.Team;

internal record TeamSlot(int Day, string? Start, string? End, bool NextDay);
internal record TeamRole(string? Id, int? Constellation, bool Required = false);
internal record TeamProfile(long ExpectedVersion, string? Nickname, string? Region, string[]? Tasks, TeamSlot[]? Times,
    bool Flexible, TeamRole[]? Roles, int AltAccounts, int Worlds, string? Notes, string? ContactNumber);
internal record TeamPostInput(string? Title, string? Type, string? Region, string[]? Tasks, TeamSlot[]? Times,
    bool Flexible, TeamRole[]? Roles, TeamRole[]? Requirements, int Existing, int Slots, DateTimeOffset? StartsAt,
    DateTimeOffset? EndsAt, DateTimeOffset? ClosesAt, string? Notes, int AltAccounts, int Worlds, bool AcceptsNew,
    string? RecruitMode, string? ContactKind, string? ContactNumber, string? RequestId, long ExpectedVersion);
internal record TeamApplicationInput(TeamProfile? Profile, string? Message, string? ContactNumber, string? RequestId, long ExpectedVersion, long PostVersion = 0);
internal record TeamAction(string? Action, string? Reason, string? RequestId, long ExpectedVersion);
internal record TeamLogin(string? Username, string? Password, string? Email, bool Remember);
internal record TeamPassword(string? OldPassword, string? NewPassword);
internal record TeamActivity(string? Kind);
internal record TeamRead(string? Id, long ExpectedVersion);
internal record TeamSettingsInput(bool RegisterOpen, int Limit, int ActivePostsLimit, string? Announcement, long ExpectedVersion);
internal record TeamUserQuery(string? Q, int? Days, string? Mode, int? Page, string? Sort);
internal record TeamCleanupInput(string[]? Ids, int Days);
internal record TeamCleanupConfirm(string? Id, string? RequestId);
internal record TeamReportInput(string? Type, string? ObjectId, string? Reason, string? Notes);

internal static partial class TeamValues
{
    public static readonly string[] Tasks = ["联机锄地", "狗粮团购", "罐子", "传三", "其他"];
    public static readonly string[] Regions = ["官服", "B服", "国际服·亚服", "国际服·美服", "国际服·欧服", "国际服·港澳台服"];
    public static readonly string[] ReportReasons = ["广告", "虚假召集", "骚扰", "交易诈骗", "隐私", "其他"];
    public const string GroupNumber = "1102650321";
    public const string GroupRules = "严正声明：本群不接受潜水。被踢出群后，将被加入黑名单。请确认能积极参与交流后再申请入群。";
    public static string Plain(string? raw, int limit, string field, bool required = false)
    {
        string value = (raw ?? "").Trim();
        if (value.Length > limit || required && value.Length == 0)
            throw TeamFailure.Invalid($"请填写有效内容（不超过 {limit} 字）。", field);
        if (value.IndexOfAny(['<', '>']) >= 0 || PublicContact().IsMatch(value.Normalize(System.Text.NormalizationForm.FormKC)) ||
            value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw TeamFailure.Invalid("只接受纯文本。请勿在说明中填写链接、联系方式或控制字符。", field);
        return value;
    }
    public static string? Contact(string? raw, bool required = false)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value) && !required) return null;
        if (value is null || !ContactDigits().IsMatch(value)) throw TeamFailure.Invalid("请填写有效的 QQ 或 QQ 群号。", "contactNumber");
        return value;
    }
    public static string Choice(string? value, string[] choices, string field)
        => value is not null && choices.Contains(value, StringComparer.Ordinal) ? value : throw TeamFailure.Invalid("请选择有效选项。", field);
    public static string[] TaskSet(string[]? values)
    {
        if (values is null || values.Length is < 1 or > 5) throw TeamFailure.Invalid("请选择至少一项联机内容。", "tasks");
        return values.Select(v => Choice(v, Tasks, "tasks")).Distinct(StringComparer.Ordinal).ToArray();
    }
    public static TeamRole[] RoleSet(TeamRole[]? values, bool needs = false)
    {
        if (values is null) return [];
        if (values.Length > 99 || values.Any(v => v is null || v.Id is null || MemberAvatarCatalog.Find(v.Id) is null || v.Constellation is < 0 or > 6)
            || values.Select(v => v.Id).Distinct(StringComparer.Ordinal).Count() != values.Length)
            throw TeamFailure.Invalid("请检查角色是否重复或命座是否为 0 至 6。", needs ? "requirements" : "roles");
        return values.Select(v => v with { Required = needs && v.Required }).ToArray();
    }
    public static TeamSlot[] Schedule(TeamSlot[]? values)
    {
        if (values is null) return [];
        if (values.Length > 14 || values.Any(v => v is null || v.Day is < 1 or > 7 || !Minute(v.Start, out var a) || !Minute(v.End, out var b)
            || a == b || v.NextDay != (b < a))) throw TeamFailure.Invalid("请检查星期和起止时间，跨午夜请选择次日。", "times");
        return values.Distinct().ToArray();
    }
    public static bool Minute(string? value, out int minute)
    {
        bool ok = TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time);
        minute = time.Hour * 60 + time.Minute;
        return ok;
    }
    public static bool Overlap(TeamSlot[]? a, TeamSlot[]? b)
        => Segments(a).Any(x => Segments(b).Any(y => Math.Max(x.From, y.From) < Math.Min(x.To, y.To)));
    private static IEnumerable<(int From, int To)> Segments(TeamSlot[]? source)
    {
        foreach (var slot in source ?? [])
        {
            if (!Minute(slot.Start, out var a) || !Minute(slot.End, out var b)) continue;
            int from = (slot.Day - 1) * 1440 + a, to = (slot.Day - 1 + (slot.NextDay ? 1 : 0)) * 1440 + b;
            if (to > 10080) { yield return (from, 10080); yield return (0, to - 10080); }
            else yield return (from, to);
        }
    }
    public static void Resources(int alt, int worlds)
    {
        if (alt is < 0 or > 99 || worlds is < 0 or > 99) throw TeamFailure.Invalid("资源数量须在 0 至 99 之间。", "altAccounts");
    }
    public static string Id() => Guid.NewGuid().ToString("N");
    public static string Request(string? id) => Guid.TryParse(id, out var guid) ? guid.ToString("N") : throw TeamFailure.Invalid("操作编号无效，请刷新后重试。");
    public static DateTimeOffset Date(long time) => DateTimeOffset.FromUnixTimeMilliseconds(time);
    public static DateTimeOffset? Date(long? time) => time is long n ? Date(n) : null;
    public static string Encode<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, TeamDatabase.Json);
    public static T Decode<T>(string value) => System.Text.Json.JsonSerializer.Deserialize<T>(value, TeamDatabase.Json) ?? throw new InvalidDataException();

    [GeneratedRegex(@"(?:https?\s*[:：]|www\.|[\p{L}\d._%+\-]+@[\p{L}\d.-]+\.[\p{L}]{2,}|(?:qq(?:群号|号码?|群)?|群号|微信|vx)\s*[:：=]?\s*[0-9]{5,}|(?<![\d-])[1-9]\d{7,11}(?![\d-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublicContact();
    [GeneratedRegex("^[1-9][0-9]{4,11}$", RegexOptions.CultureInvariant)]
    private static partial Regex ContactDigits();
}
