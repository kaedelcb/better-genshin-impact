using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.ExternalInterface;
using Newtonsoft.Json.Linq;
using Serilog;

namespace BetterGenshinImpact.GameTask.AutoOnline;

/// <summary>在本机助手管理指定房间的小号，不切房、不向 BGI 再提交作业。</summary>
public sealed class ManagedHoldersTask(Dictionary<string, object?>? settings) : ISoloTask
{
    public const string TaskName = "小号管理";
    public string Name => TaskName;

    internal sealed record Options(string Room, string Operation, string[] Uids, int WaitSeconds);

    public static List<SoloTaskSettingItem> GetSettingDefinitions() =>
    [
        new() { Name = "room", Label = "房间档案名或房号", DefaultValue = "" },
        new() { Name = "operation", Label = "操作", Type = "select", Options = ["start", "stop", "cancelStart", "cancelStop"] },
        new() { Name = "uids", Label = "小号 UID" },
        new() { Name = "waitSeconds", Label = "等待秒数", Type = "number", DefaultValue = 0 }
    ];

    internal static string? ParseSettings(Dictionary<string, object?>? values, out Options? options)
    {
        options = null;
        // 配置组读盘、复制和原生恢复分别可能提供 CLR 值、JsonElement 或 JArray。
        static string? Text(object? value) => value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JValue { Value: string text } => text,
            _ => null
        };

        var operation = Text(values?.GetValueOrDefault("operation"));
        if (values is null || operation is not ("start" or "stop" or "cancelStart" or "cancelStop"))
            return "请先在小号管理中选择操作。";
        var room = Text(values.GetValueOrDefault("room", ""))?.Trim();
        if (room is null || room.Length > 128 || room.Any(char.IsControl))
            return "房间档案名或房号无效。";

        // 只有显式空数组才表示全部。缺失字段、类型错误或单项无效均不能扩大执行范围。
        string[]? uids = values.GetValueOrDefault("uids") switch
        {
            string[] items => items,
            JsonElement { ValueKind: JsonValueKind.Array } items => items.EnumerateArray().Select(x => Text(x) ?? "").ToArray(),
            JArray items => items.Select(x => Text(x) ?? "").ToArray(),
            _ => null
        };
        if (uids is null || uids.Any(uid => uid is not { Length: >= 1 and <= 16 } || !uid.All(char.IsAsciiDigit)))
            return "请填写有效的小号 UID，或明确选择全部小号。";
        if (uids.Distinct(StringComparer.Ordinal).Count() != uids.Length)
            return "小号 UID 不能重复。";

        var wait = Convert.ToString(values.GetValueOrDefault("waitSeconds", 0), CultureInfo.InvariantCulture);
        if (!int.TryParse(wait, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds < -1)
            return "等待秒数必须为 -1、0 或正整数。";
        options = new(room, operation, uids, seconds);
        return null;
    }

    public async Task Start(CancellationToken ct)
    {
        var scope = ExecutionScope.Current;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, scope?.Token ?? CancellationToken.None);
        lifetime.Token.ThrowIfCancellationRequested();
        scope?.ThrowIfStopped();
        var error = ParseSettings(settings, out var options);
        if (options is null) throw new RoomActionHandoffException(error ?? "小号管理参数无效。");
        var logger = Log.ForContext<ManagedHoldersTask>();
        logger.Information("[小号管理] 请求本机助手执行 {Operation}，房间 {Room}，目标 {Targets}，等待秒数 {WaitSeconds}",
            options.Operation, options.Room.Length == 0 ? "当前控制房" : options.Room,
            options.Uids.Length == 0 ? "全部小号" : $"{options.Uids.Length} 个小号", options.WaitSeconds);
        var result = await HolderActionMailbox.RequestAsync(options, scope?.StopVersion ?? ExecutionScope.StopVersionNow,
            lifetime.Token).ConfigureAwait(false);
        lifetime.Token.ThrowIfCancellationRequested();
        scope?.ThrowIfStopped();
        if (!result.Success) throw new RoomActionHandoffException($"小号管理未完成。{result.Message}");
        // 0 仅确认受理，限时等待也可能仍有未完成项。按助手原始结果记录，不推断操作终态。
        logger.Information("[小号管理] {Message:l}", result.Message);
    }
}
