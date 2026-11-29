using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mistletoe.Shared;

namespace BetterGenshinImpact.GameTask.AutoOnline;

/// <summary>请求本机联机助手切换到一个已保存的房间档案。</summary>
public sealed class SwitchAssistantRoomTask : ISoloTask
{
    public const string TaskName = "切换助手房间";
    internal const string TargetRoomName = "targetRoomName";
    private readonly string? _targetRoomName;

    public SwitchAssistantRoomTask(Dictionary<string, object?>? settings)
    {
        _targetRoomName = ReadTargetRoomName(settings);
    }

    internal static string? ReadTargetRoomName(Dictionary<string, object?>? settings)
    {
        if (settings?.TryGetValue(TargetRoomName, out var value) != true) return null;
        return (value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            Newtonsoft.Json.Linq.JValue { Value: string text } => text,
            _ => null,
        })?.Trim();
    }

    private sealed record AssistantRoomIndex(bool ObserverMode, List<AssistantRoomPickerPipe.Room?>? RoomProfiles);
    private static readonly JsonSerializerOptions RoomIndexJsonOptions = new() { PropertyNameCaseInsensitive = true };

    internal static async Task<AssistantRoomPickerPipe.Reply> ReadRoomChoicesAsync(string? explicitRoot, string roamingAppData,
        string bgiUserRoot, Func<string, string, Task<AssistantRoomPickerPipe.Reply>>? requestExecutor = null)
    {
        var root = string.IsNullOrEmpty(explicitRoot) ? Path.Combine(roamingAppData, "NexusBGI") : explicitRoot;
        var config = await Task.Run(() => ReadRoomIndex(root)).ConfigureAwait(false);
        if (config?.ObserverMode != true)
            return new(AssistantRoomPickerPipe.SelectNames(config?.RoomProfiles ?? []));

        // 监控端的房间档案绝不能作为执行档案。旧助手或执行端不可用时禁止保存此选择。
        var remote = await (requestExecutor ?? AssistantRoomPickerPipe.ReadAsync)(AssistantRoomPickerPipe.PipeName(root),
            AssistantRoomPickerPipe.PathScope(bgiUserRoot)).ConfigureAwait(false);
        return remote.Error is null && string.IsNullOrWhiteSpace(remote.SourceId)
            ? new([], Error: AssistantRoomPickerPipe.Unavailable) : remote;
    }

    private static AssistantRoomIndex? ReadRoomIndex(string root)
    {
        try
        {
            if (!Path.IsPathFullyQualified(root)) return null;
            using var file = File.Open(Path.Combine(root, "assistant-config.json"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<AssistantRoomIndex>(file, RoomIndexJsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    public string Name => TaskName;

    public Task Start(CancellationToken ct) => ConfigurationGroupRoomActions.SwitchAsync(_targetRoomName, ct);

    public static List<SoloTaskSettingItem> GetSettingDefinitions() =>
    [
        new() { Name = TargetRoomName, Label = "目标房间", DefaultValue = "" },
    ];
}
