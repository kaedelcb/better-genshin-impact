using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using BetterGenshinImpact.Service.I18n;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

internal sealed record ArtifactsGroupPurchasingSettings(string P1EndingRoute, bool RunExtra, bool RunExtraSnezhnaya,
    string PartyName = "", string StartAvatarName = ArtifactsGroupPurchasingSettings.DefaultStartAvatarName)
{
    internal const string DefaultStartAvatarName = "枫原万叶";
    internal static readonly string[] P1Routes = ["枫丹高塔", "茶叶", "清籁丸", "风息花"];
    internal ArtifactsGroupPurchasingPickupSettings Pickup { get; init; } = ArtifactsGroupPurchasingPickupSettings.Read(_ => null);

    internal static ArtifactsGroupPurchasingSettings Read(Dictionary<string, object?>? settings)
    {
        object? Get(string name) => settings?.GetValueOrDefault(name) switch
        {
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            JValue value => value.Value,
            var value => value
        };
        bool Flag(string name) => Get(name) switch
        {
            bool flag => flag,
            string text => bool.TryParse(text, out var flag) && flag,
            _ => false
        };
        var route = Get("p1EndingRoute") as string;
        return new(P1Routes.Contains(route, StringComparer.Ordinal) ? route! : P1Routes[0],
            Flag("runExtra"), Flag("runExtraSnezhnaya"),
            (Get("partyName") as string)?.Trim() ?? string.Empty,
            (Get("startAvatarName") as string)?.Trim() ?? DefaultStartAvatarName)
        { Pickup = ArtifactsGroupPurchasingPickupSettings.Read(Get) };
    }

    internal static List<SoloTaskSettingItem> Definitions() =>
    [
        new() { Name = "partyName", Label = I18nService.Instance.Translate("联机队伍名称"), Type = "text", DefaultValue = string.Empty },
        new() { Name = "startAvatarName", Label = I18nService.Instance.Translate("联机起始角色名称"), Type = "text", DefaultValue = DefaultStartAvatarName },
        new() { Name = "p1EndingRoute", Label = I18nService.Instance.Translate("1P 主号先跑的路线"), Type = "select", DefaultValue = P1Routes[0], Options = [.. P1Routes] },
        new() { Name = "runExtra", Label = I18nService.Instance.Translate("回单人后加跑普通额外路线"), Type = "bool", DefaultValue = false },
        new() { Name = "runExtraSnezhnaya", Label = I18nService.Instance.Translate("回单人后加跑至冬罐罐路线"), Type = "bool", DefaultValue = false },
        .. ArtifactsGroupPurchasingPickupSettings.Options.Select(option => new SoloTaskSettingItem
        {
            Name = option.Name, Label = I18nService.Instance.Translate(option.Label), Type = "number", DefaultValue = option.DefaultValue
        })
    ];
}

internal sealed record ArtifactsGroupPurchasingPickupSettings(double MatchThreshold, int ScanDelayMs, int InteractionDelayMs)
{
    internal sealed record NumberOption(string Name, string Label, double DefaultValue, double Minimum, double Maximum, double Step, int Decimals)
    {
        internal double Read(object? value)
        {
            const NumberStyles style = NumberStyles.Float;
            var text = Convert.ToString(value is JValue j ? j.Value : value, CultureInfo.InvariantCulture);
            return (double.TryParse(text, style, CultureInfo.InvariantCulture, out var number)
                    || double.TryParse(text, style, CultureInfo.CurrentCulture, out number)) && double.IsFinite(number)
                ? Math.Round(Math.Clamp(number, Minimum, Maximum), Decimals, MidpointRounding.AwayFromZero)
                : DefaultValue;
        }
    }

    private static readonly NumberOption Match = new("pickupMatchThreshold", "拾取匹配阈值", 0.90, 0.5, 1.0, 0.01, 2);
    private static readonly NumberOption Scan = new("pickupScanDelayMs", "空扫等待（毫秒）", 50, 16, 1_000, 10, 0);
    private static readonly NumberOption Interaction = new("pickupInteractionDelayMs", "按 F 后等待（毫秒）", 100, 60, 2_000, 10, 0);
    internal static IReadOnlyList<NumberOption> Options { get; } = [Match, Scan, Interaction];

    internal static ArtifactsGroupPurchasingPickupSettings Read(Func<string, object?> get) =>
        new(Match.Read(get(Match.Name)), (int)Scan.Read(get(Scan.Name)), (int)Interaction.Read(get(Interaction.Name)));
}

internal sealed record ArtifactsGroupPurchasingPoint(double X, double Y)
{
    // 原 JS assets/info.json 中的站位要求使用 <=20 的原神地图坐标距离。
    public bool IsNear(double x, double y) => double.IsFinite(x) && double.IsFinite(y)
        && (x - X) * (x - X) + (y - Y) * (y - Y) <= 20 * 20;
}

/// <summary>只消费现有订阅包中的路线、锚点及模板，不读取原匹配信息、也不执行 JS。</summary>
internal sealed class ArtifactsGroupPurchasingRoutes(string assetsDirectory)
{
    public string AssetsDirectory { get; } = assetsDirectory;
    public string RouteDirectory { get; } = Path.Combine(assetsDirectory, "ArtifactsPath");
    public static string RegionForSeat(int seat) => seat switch
    {
        2 => "度假村", 3 => "智障厅", 4 => "踏鞴砂",
        _ => throw new ArgumentOutOfRangeException(nameof(seat))
    };

    public string Folder(string region, string stage) => Path.Combine(RouteDirectory, region, stage);
    public string RouteId(string path) => Path.GetRelativePath(RouteDirectory, path).Replace('\\', '/');

    public IReadOnlyList<string> Files(string region, string stage)
    {
        var folder = Folder(region, stage);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.json", SearchOption.AllDirectories)
                .OrderBy(path => IsHandoffRoute(path))
                .ThenBy(path => Path.GetRelativePath(folder, path), StringComparer.Ordinal).ToArray()
            : [];
    }

    // 按 v3 的规则从本轮选定的 1P 线路中选最短独立采集线，不移动或改写订阅包。
    public string? ShortCollectionRoute(string region)
    {
        string? best = null;
        var shortest = int.MaxValue;
        foreach (var path in Files(region, "前执行"))
        {
            if (IsHandoffRoute(path) || Path.GetFileName(path).Contains("复位程序")) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("positions", out var points)
                    || points.ValueKind != JsonValueKind.Array || points.GetArrayLength() == 0 || points.GetArrayLength() >= shortest) continue;
                if (points.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("type", out var type)
                    || type.ValueKind != JsonValueKind.String) || !points[0].GetProperty("type").ValueEquals("teleport")) continue;
                if (!points.EnumerateArray().Any(p => p.GetProperty("type").ValueEquals("target")
                    || p.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String && action.ValueEquals("combat_script"))) continue;
                best = path;
                shortest = points.GetArrayLength();
            }
            catch (JsonException) { continue; }
        }
        return best;
    }

    // 现有包三个区域的前执行末尾各有一条 9999...T人点 单点传送路线。
    // 它不是狗粮数量统计，而是原路线明确提供的交接点；不能在前一条路线结束时提前释放。
    public static bool IsHandoffRoute(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.StartsWith("9999", StringComparison.Ordinal) && name.EndsWith("T人点", StringComparison.Ordinal);
    }

    public ArtifactsGroupPurchasingPoint ReadAnchor(int seat)
    {
        var region = RegionForSeat(seat);
        var path = Path.Combine(AssetsDirectory, "info.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.GetProperty("name").GetString() != region) continue;
            var position = item.GetProperty("position");
            return new(position.GetProperty("x").GetDouble(), position.GetProperty("y").GetDouble());
        }
        throw new InvalidDataException($"{path} 中缺少 {region} 的占位锚点");
    }
}

internal enum ArtifactsGroupPurchasingAvailability { Waiting, Ready, Invalidated, HandedOff, Failed }

internal static class ArtifactsGroupPurchasingDecisions
{
    // 未到位小号撤回时，服务端要求旧作业退队，仍保留本轮等待它重新上线。恢复期限由服务端裁定。
    internal static bool IsTemporaryWithdrawal(ArtifactsGroupPurchasingMember member) => member is
    {
        Phase: ArtifactsGroupPurchasingPhase.Recovering, WasPositioned: false, ReleaseRequested: true,
        Released: false, RegionInvalid: false, HandoffComplete: false
    };

    internal static ArtifactsGroupPurchasingAvailability Availability(ArtifactsGroupPurchasingMember? member)
    {
        if (member is null || IsTemporaryWithdrawal(member)) return ArtifactsGroupPurchasingAvailability.Waiting;
        var releaseStarted = member.ReleaseRequested || member.Released || member.Phase is
            ArtifactsGroupPurchasingPhase.ReleaseRequested or ArtifactsGroupPurchasingPhase.Releasing or ArtifactsGroupPurchasingPhase.Released;
        if (member.RegionInvalid) return ArtifactsGroupPurchasingAvailability.Invalidated;
        if (!member.WasPositioned && (releaseStarted || member.HandoffComplete))
            return ArtifactsGroupPurchasingAvailability.Failed;
        if (member.HandoffComplete) return ArtifactsGroupPurchasingAvailability.HandedOff;
        // 未确认交接就已经开始退队，该站位不能再用于前执行、交接或后执行。
        if (releaseStarted || member.WasPositioned && member.Phase == ArtifactsGroupPurchasingPhase.LeftWorld)
            return ArtifactsGroupPurchasingAvailability.Invalidated;
        return member.Phase switch
        {
            ArtifactsGroupPurchasingPhase.Positioned when member.Seat is >= 2 and <= 4 => ArtifactsGroupPurchasingAvailability.Ready,
            ArtifactsGroupPurchasingPhase.Failed => ArtifactsGroupPurchasingAvailability.Failed,
            _ => ArtifactsGroupPurchasingAvailability.Waiting
        };
    }
}
