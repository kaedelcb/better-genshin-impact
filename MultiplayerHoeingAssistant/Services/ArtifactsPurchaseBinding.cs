using System.Text.Json;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>仅从绑定的配置组内实际原生任务识别团购；组名、JS 名、等待任务均不作为依据。</summary>
internal static class ArtifactsPurchaseBinding
{
    internal static string? FindGroup(IReadOnlyList<string>? names, IReadOnlyList<string>? types,
        IReadOnlyDictionary<string, List<object>>? tasks)
    {
        if (names is null || tasks is null) return null;
        for (var i = 0; i < names.Count; i++)
        {
            if (types is { Count: > 0 } && (i >= types.Count || types[i] != "group")) continue;
            if (!tasks.TryGetValue(names[i], out var entries)) continue;
            foreach (var item in entries)
            {
                var task = item is JsonElement element ? element : JsonSerializer.SerializeToElement(item, Gateway.GatewayJson.Options);
                if (task.ValueKind == JsonValueKind.Object
                    && task.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.ValueEquals("狗粮团购")
                    && task.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("SoloTask"))
                    return names[i];
            }
        }
        return null;
    }

    internal static string? GroupTerminalKind(BgiTaskQueueStatus? terminal)
        => terminal is not { ExecutionExitConfirmed: true } ? null : terminal.Status switch
        {
            "completed" when terminal.Cancelled => "groupCancelled",
            "queueCancelled" => "groupCancelled",
            "completed" => "groupCompleted",
            "failed" => "groupFailed",
            _ => null
        };

    internal static string Describe(PurchaseRoomView? view)
    {
        if (view is null) return "狗粮团购 · 待同步";
        var heading = view.Ended ? "狗粮团购 · 本批已结清"
            : !string.IsNullOrEmpty(view.CurrentHostUid) ? "狗粮团购 · 当前主号 " + view.CurrentHostUid
            : "狗粮团购 · 等待轮次";
        return heading + (string.IsNullOrEmpty(view.WaitReason) ? "" : " · " + view.WaitReason)
            + (view.WaitUntilUtc is { } until ? $"（剩余 {Math.Max(0, (int)Math.Ceiling((until.ToUniversalTime() - DateTime.UtcNow).TotalSeconds))} 秒）" : "")
            + (view.Members.Count == 0 ? "" : "\n" + string.Join("；", view.Members.Select(m => $"{m.Uid} {RoleText(m.Role)}：{StateText(m.State)}" + (string.IsNullOrEmpty(m.Reason) ? "" : "（" + m.Reason + "）"))));
    }

    internal static string RoleText(string role) => role.ToLowerInvariant() switch
    {
        "holder" => "占位小号", "main" => "主号", _ => role
    };

    internal static string StateText(string state) => state.ToLowerInvariant() switch
    {
        "waiting" => "等待", "preparing" => "准备", "gathering" => "集合", "collecting" => "采集",
        "finishing" or "independentcleanup" => "独立收尾", "positioned" => "已占位", "released" => "已释放",
        "recovering" => "恢复中", "releasing" => "正在退队", "succeeded" or "completed" => "已完成",
        "skippedwholesaleb" or "skippedb" => "无需团购（批发B）", "notexecuted" => "本批未执行",
        "partial" => "部分完成", "failed" => "失败", "cancelled" => "已取消", "deferred" => "顺延待补轮",
        _ => state
    };
}
