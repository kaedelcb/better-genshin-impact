using System.Text.Json;

namespace BgiCoordinatorServer.Models;

public sealed record MemberAvatar(string Id, string Ring);
public sealed record MemberAvatarChoice(string Id, string Name, string EnglishName, string Ring);

public static class MemberAvatarCatalog
{
    public const int Size = 128;
    public const int PixelBytes = Size * Size * 4;
    public const string Capability = "control.memberAvatar.v1";
    public const string SetOperation = "control.memberAvatar.set";
    private static readonly Lazy<IReadOnlyList<MemberAvatarChoice>> Catalog = new(() =>
    {
        using var stream = typeof(MemberAvatarCatalog).Assembly.GetManifestResourceStream("MemberAvatars/catalog.json")
            ?? throw new InvalidOperationException("角色头像资源清单缺失");
        return JsonSerializer.Deserialize<MemberAvatarChoice[]>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
    });
    public static IReadOnlyList<MemberAvatarChoice> Choices => Catalog.Value;
    public static MemberAvatarChoice? Find(string? id) => Choices.FirstOrDefault(c => c.Id == id);
    public static bool ValidRing(string? ring) => ring is { Length: 7 } && ring[0] == '#' && ring.Skip(1).All(char.IsAsciiHexDigit);
    public static bool IsCustom(string? id) => id is { Length: 104 } && id.StartsWith("custom-", StringComparison.Ordinal)
        && id[71] == '-' && id.AsSpan(7, 64).ToString().All(char.IsAsciiHexDigit)
        && id.AsSpan(72).ToString().All(char.IsAsciiHexDigit);
}
