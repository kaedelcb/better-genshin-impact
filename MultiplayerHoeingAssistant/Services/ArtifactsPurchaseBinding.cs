using System.Text.Json;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>仅从绑定的配置组内实际原生任务识别团购；组名、JS 名、等待任务均不作为依据。</summary>
internal static class ArtifactsPurchaseBinding
{
    // 旧单轮只有当前轮。并行时必须能从活动列表唯一确认本人归属，不能回退到房间的首轮。
    internal static bool MatchesDispatch(PurchaseSyncReply reply, PurchaseInstruction start)
    {
        if (start.Context is not { } context || context.RoundId != start.RoundId || string.IsNullOrEmpty(start.Id)) return false;
        var view = reply.View;
        if (view?.Ended == true) return false;
        var id = view?.Members.FirstOrDefault(m => m.Uid == context.LocalUid)?.StartInstructionId;
        if (id != null && id != start.Id) return false;
        if (view?.ActiveRounds is not { } active)
            return reply.Settings?.HolderUids.Count is not > 3 && (view?.CurrentRoundId == null || view.CurrentRoundId == start.RoundId)
                && (view?.CurrentHostUid == null || view.CurrentHostUid == context.HostUid);
        var owned = active.Where(r => r.MainUid == context.LocalUid || r.HolderUids.Contains(context.LocalUid)).ToArray();
        return owned.Length == 1 && owned[0].RoundId == start.RoundId && owned[0].MainUid == context.HostUid
            && context.MemberNames.Count == 4 && context.MemberNames.ContainsKey(context.HostUid)
            && owned[0].HolderUids.All(context.MemberNames.ContainsKey);
    }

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
        return reason switch
        {
            "manual_stop" => "人工停止",
            "manual_reset" => "人工重置",
            "manual_work_priority" => "已让位给新的人工任务",
            "host_preparation_timeout" => "主号准备超时",
            "holder_left_before_main_arrived" => "主号到达前占位小号已离队",
            "wholesale_extra_b" => "当日批发收尾额外 B",
            "holders_preparation_timeout" => "等待小号准备超时",
            "gathering_recovery_timeout" => "集合恢复超时",
            "final_online_wait_timeout" => "最终等待主号上线超时",
            "region_invalid" => "部分占位区域不可用",
            _ => RouteReason(state, reason)
        };
    }

    private static string RouteReason(string state, string reason)
    {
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
        int collecting = 0, waiting = 0, positioned = 0, exceptions = 0, cancelled = 0;
        foreach (var member in view.Members)
        {
            if (member.Participating == false) continue;
            var main = member.Role.Equals("main", StringComparison.OrdinalIgnoreCase);
            switch (member.State.ToLowerInvariant())
            {
                case "collecting" when main: collecting++; break;
                case "waiting" or "deferred" when main: waiting++; break;
                case "positioned" when !main: positioned++; break;
                case "partial" or "failed" or "notexecuted" when main: exceptions++; break;
                case "cancelled" when main: cancelled++; break;
            }
        }

        List<string> counts = [];
        if (collecting > 0 && !view.Ended) counts.Add($"采集 {collecting}");
        if (waiting > 0 && !view.Ended) counts.Add($"等待 {waiting}");
        if (positioned > 0 && !view.Ended) counts.Add($"已占位 {positioned}");
        if (exceptions > 0) counts.Add($"异常 {exceptions}");
        if (cancelled > 0) counts.Add($"取消 {cancelled}");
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
        {
            var roleNow = member.Role.ToLowerInvariant();
            var state = member.State.ToLowerInvariant();
            var status = (roleNow, state) switch
            {
                ("main", _) when member.Participating == false && !string.IsNullOrEmpty(view?.BatchId) => "本次未参与",
                ("main", "waiting") when member.Registered == true => "已登记排队",
                ("main", "waiting") when member.Registered == false => "等待登记",
                ("holder", "waiting") when member.Registered == true => "等待服务",
                _ => StateText(state)
            };
            var reason = ReasonText(member.State, member.Reason);
            if (reason.Length > 0) status += " · " + reason;
            if (state == "waiting" && member.Participating != false && !string.IsNullOrWhiteSpace(member.CurrentTask))
                status += " · 当前任务 " + member.CurrentTask;
            if (member.CompletionActionRequested) status += " · 已请求后动作，结果待确认";
            if (view is { Ended: false, WaitReason.Length: > 0 } && member.Participating != false
                && state is "waiting" or "deferred" or "preparing" or "gathering" or "recovering" or "releasing" or "ending")
            {
                if (reason != view.WaitReason) status += " · " + view.WaitReason;
                if (view.WaitUntilUtc is { } until) status += $"，截止 {until.ToLocalTime():MM-dd HH:mm:ss}";
            }
            return (roleNow, status);
        }
        if (settings?.HolderUids.Count is not >= 3) return ("", "等待配置占位小号");
        var role = settings.HolderUids.Contains(uid, StringComparer.Ordinal) ? "holder" : "main";
        return (role, "待同步");
    }

    internal static string ManualActionText(PurchaseMemberView? member) => member?.State.ToLowerInvariant() switch
    {
        "succeeded" or "completed" or "partial" or "failed" or "cancelled" or "notexecuted" or "skippedwholesaleb" or "skippedb"
            => $"上次{StateText(member.State)}，确认后补跑",
        "ending" => "原轮结清中，确认后等待补跑",
        "gathering" or "collecting" or "finishing" or "independentcleanup" => "已在执行，不重复启动",
        "waiting" or "deferred" when member.Participating != false => "候场中，确认后更新本次选项",
        "preparing" => "本轮正在准备，不重复启动",
        _ => ""
    };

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
        "finishing" or "independentcleanup" => "独立收尾", "ending" => "结清处理中", "reserved" => "本轮预留",
        "positioning" => "正在站位", "positioned" => "已占位", "released" => "已释放",
        "recovering" => "恢复中", "releasing" => "正在退队", "succeeded" or "completed" => "已完成",
        "skippedwholesaleb" or "skippedb" => "无需团购（批发B）", "notexecuted" => "本批未执行",
        "partial" => "部分完成", "failed" => "失败", "cancelled" => "已取消", "deferred" => "顺延待补轮",
        _ => state
    };
}
