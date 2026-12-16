using System.Text.Json;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>仅从绑定的配置组内实际原生任务识别团购；组名、JS 名、等待任务均不作为依据。</summary>
internal static class ArtifactsPurchaseBinding
{
    // 目录缺失、旧缓存缺 type 与实际普通绑定不是同一个结论。
    internal static (string? Group, bool Known) ResolveGroup(IReadOnlyList<string>? names, IReadOnlyList<string>? types,
        IReadOnlyDictionary<string, List<object>>? tasks)
    {
        if (names is null || names.Count == 0 || tasks is null) return (null, false);
        var known = true;
        for (var i = 0; i < names.Count; i++)
        {
            if (types is { Count: > 0 })
            {
                if (i >= types.Count) { known = false; continue; }
                if (types[i] != "group") { if (types[i] != "onedragon") known = false; continue; }
            }
            if (!tasks.TryGetValue(names[i], out var entries) || entries.Count == 0) { known = false; continue; }
            foreach (var item in entries)
            {
                var task = item is JsonElement element ? element : JsonSerializer.SerializeToElement(item, Gateway.GatewayJson.Options);
                if (task.ValueKind != JsonValueKind.Object
                    || !task.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                    || !task.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                    || string.IsNullOrEmpty(type.GetString()))
                { known = false; continue; }
                if (name.ValueEquals("狗粮团购") && type.ValueEquals("SoloTask")) return (names[i], true);
            }
        }
        return (null, known);
    }

    internal static string? FindGroup(IReadOnlyList<string>? names, IReadOnlyList<string>? types,
        IReadOnlyDictionary<string, List<object>>? tasks, string? confirmedGroup = null)
    {
        var result = ResolveGroup(names, types, tasks);
        if (result.Known || confirmedGroup == null || names == null) return result.Group;
        // 只在原绑定的实际类型暂不可读时保留已确认身份；不凭组名判断新绑定。
        for (var i = 0; i < names.Count; i++)
            if (names[i] == confirmedGroup && (types is not { Count: > 0 } || i < types.Count && types[i] == "group"))
                return confirmedGroup;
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

    private static bool GenericGroupFailure(string? message) => message?.Trim() is
        "task_start_failed: 任务未成功完成: Failed" or "任务未成功完成: Failed" or "task_start_failed" or "Failed";

    // 只选择说明文字，不改变配置组终态、个人结算或完成后动作。
    internal static string? TerminalReason(string? kind, PurchasePhase? phase, string? nativeReason, string? groupMessage)
        => kind == "groupFailed" && phase is PurchasePhase.Partial or PurchasePhase.Failed
            && !string.IsNullOrWhiteSpace(nativeReason) && (string.IsNullOrWhiteSpace(groupMessage) || GenericGroupFailure(groupMessage))
            ? nativeReason : groupMessage ?? nativeReason;

    internal static string ReasonText(string state, string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "";
        var partial = state.Equals("partial", StringComparison.OrdinalIgnoreCase);
        if (!partial && !state.Equals("failed", StringComparison.OrdinalIgnoreCase)) return reason;
        if (GenericGroupFailure(reason)) return partial
            ? "本轮未全部完成，具体原因请查看该成员的 BGI 日志"
            : "团购配置组执行失败，具体原因请查看该成员的 BGI 日志";
        if (!partial || !reason.Contains("回血完成后重试路线-", StringComparison.Ordinal)) return reason;

        // 兼容已有 BGI 的重试异常文案。仅压缩能明确识别的路线名，未知格式保留原文。
        var text = System.Text.RegularExpressions.Regex.Replace(reason,
            @"(^|；)([^/；]+)/[^/；]+/[^/；]+-\2([①-⑳])-\d+\.json：第 (\d+) 段：", "$1$2$3 第$4段：");
        return text.Replace("回血完成后重试路线-1", "低血量回神像，回血后未重跑本段")
            .Replace("回血完成后重试路线-2", "复苏后回神像，回血后未重跑本段");
    }

    internal static string Describe(PurchaseRoomView? view, Func<string, string?> memberName)
    {
        if (view is null) return "待同步";
        if (view.Ended) return "本批已结清";
        if (view.ActiveRounds is { Count: > 1 } rounds) return $"并行 {rounds.Count} 轮";
        var uid = view.ActiveRounds?.FirstOrDefault()?.MainUid ?? view.CurrentHostUid;
        if (string.IsNullOrEmpty(uid)) return "等待轮次";

        var name = memberName(uid);
        if (string.IsNullOrWhiteSpace(name)) name = "主号";
        var host = view.Members.FirstOrDefault(member => member.Uid == uid);
        return host is null ? name : $"{name} · {StateText(host.State)}";
    }

    internal static string DescribeCounts(PurchaseRoomView? view)
    {
        if (view is null) return "";
        int collecting = 0, waiting = 0, positioned = 0, exceptions = 0;
        foreach (var member in view.Members)
        {
            switch (member.State.ToLowerInvariant())
            {
                case "collecting": collecting++; break;
                case "waiting" or "deferred" when member.Role.Equals("main", StringComparison.OrdinalIgnoreCase): waiting++; break;
                case "positioned": positioned++; break;
                case "partial" or "failed": exceptions++; break;
            }
        }

        List<string> counts = [];
        if (collecting > 0 && !view.Ended) counts.Add($"采集 {collecting}");
        if (waiting > 0 && !view.Ended) counts.Add($"等待 {waiting}");
        if (positioned > 0 && !view.Ended) counts.Add($"已占位 {positioned}");
        if (exceptions > 0) counts.Add($"异常 {exceptions}");
        return string.Join(" · ", counts);
    }

    internal static string[] MainUids(IReadOnlyList<string>? roomUids, PurchaseRoomSettings? settings)
        => settings?.HolderUids.Count >= 3 && roomUids != null
            ? roomUids.Where(uid => !settings.HolderUids.Contains(uid, StringComparer.Ordinal)).ToArray() : [];

    internal static (string Role, string Status) DescribeMember(string uid, PurchaseRoomSettings? settings, PurchaseRoomView? view)
    {
        // 有实际轮次时使用该轮冻结的角色；未建批或本批不参与时使用当前共享角色。
        var member = view?.Members.FirstOrDefault(m => m.Uid == uid);
        if (member != null)
            return (member.Role.ToLowerInvariant(), StateText(member.State)
                + (ReasonText(member.State, member.Reason) is { Length: > 0 } reason ? " · " + reason : ""));
        if (settings?.HolderUids.Count is not >= 3) return ("", "等待配置占位小号");
        var role = settings.HolderUids.Contains(uid, StringComparer.Ordinal) ? "holder" : "main";
        return (role, "待同步");
    }

    internal static string CompletionDescription(CoordinatedCompletionAction? action)
        => action?.Description switch { "锄完停止" => "团购后停止", { } description => description, _ => "尚未上报" };

    internal static string BulkRouteText(string? route) => route switch
    {
        "A" => "收尾额外A", "B" => "收尾额外B", _ => "无法判定"
    };

    internal static string RoleText(string role) => role.ToLowerInvariant() switch
    {
        "holder" => "占位小号", "main" => "主号", _ => role
    };

    internal static string StateText(string state) => state.ToLowerInvariant() switch
    {
        "idle" => "待命", "offline" => "未上线", "waiting" => "等待", "preparing" => "准备", "gathering" => "集合", "collecting" => "采集",
        "finishing" or "independentcleanup" => "独立收尾", "positioned" => "已占位", "released" => "已释放",
        "recovering" => "恢复中", "releasing" => "正在退队", "succeeded" or "completed" => "已完成",
        "skippedwholesaleb" or "skippedb" => "无需团购（批发B）", "notexecuted" => "本批未执行",
        "partial" => "部分完成", "failed" => "失败", "cancelled" => "已取消", "deferred" => "顺延待补轮",
        _ => state
    };
}
