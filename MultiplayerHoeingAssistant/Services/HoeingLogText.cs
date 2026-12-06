namespace MultiplayerHoeingAssistant.Services;

/// <summary>只供日志和成员卡显示。不得用显示文字作批次判断或回传协调服务。</summary>
internal static class HoeingLogText
{
    internal static string Intent(OnlineIntentState state) => state switch
    {
        OnlineIntentState.Idle => "无待开锄请求", OnlineIntentState.Armed => "已发起上线，等待开锄",
        OnlineIntentState.Executing => "已受理开锄", _ => state.ToString(),
    };

    internal static string Phase(string phase) => phase switch
    {
        "registering" => "成员登记", "preparing" => "开锄准备", "takeover" => "接管本机任务",
        "running" => "执行中", "stopping" => "等待成员停止", "cleaning" => "本机清理",
        "cleanupPending" => "等待清理确认", "localCompleted" => "本机已完成", "completionPending" => "等待完成动作",
        "completed" => "已完成", "aborted" => "已中止", "failed" => "失败", "cancelled" => "已取消",
        "reconciling" => "核对原任务状态", "partialCompleted" or "partial_completed" => "部分完成",
        "unknown" => "结果未确认", _ => phase,
    };

    internal static string Result(string result) => result switch
    {
        "preparation_failed" => "开锄准备失败", "takeover_failed" => "未能接管本机任务", "local_failed" => "本机任务失败",
        "local_tasks_failed" => "本机普通任务失败", "succeeded" => "已完成", "stopped" => "已停止", _ => Phase(result),
    };

    // Only decode the coordinator's known wire formats, never split arbitrary exception messages or URLs.
    internal static string Reason(string? raw, bool diagnostic = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "未提供原因";
        var fields = raw.Split(':', 4);
        var member = fields.Length > 1 ? Member(fields[1]) : "";
        string? explanation = fields[0] switch
        {
            "participant_preparation_failed" or "participant_takeover_failed" or "participant_cancelled" or "participant_unknown" or "participant_local_failed"
                when fields.Length >= 3 && member.Length > 0 => $"{member}在“{Phase(fields[2])}”阶段报告：{Result(fields[0][12..])}"
                    + (fields.Length == 4 && fields[3].Length > 0 ? $"。{Detail(fields[3])}" : ""),
            "batch_binding_missing" when fields.Length == 2 => $"{member}未绑定联机锄地任务；请在该成员的绑定设置中选择任务",
            "batch_participant_unavailable_or_ambiguous" when fields.Length == 2 => $"无法唯一确定{member}的在线执行端，请核对是否离线或重复连接",
            "hoeing_completion_action_changed" when fields.Length == 2 => $"{member}的完成动作与确认时不一致，请重新核对完成动作",
            "hoeing_completion_action_invalid" when fields.Length == 2 => $"{member}上报的完成动作配置无效，请检查该成员的完成动作",
            "hoeing_start_capability_required" or "hoeing_local_finish_capability_required" or "hoeing_local_task_failure_capability_required"
                or "hoeing_quick_command_completion_capability_required" or "hoeing_completion_choice_capability_required"
                when fields.Length == 2 => $"{member}的助手未声明本次开锄需要的能力，请核对助手版本",
            "participant_room_switch" when fields.Length == 2 => $"服务器收到{member}的切房清理报告，原房间批次已中止",
            "batch_layout_mismatch" when fields.Length == 2 => $"{member}的任务顺序或类型与本批次登记的不一致",
            "participant_failed_after_peer_completed" when fields.Length == 2 => $"{member}报告失败；已有成员完成当前任务，本批不再整组重跑",
            "participant_failed" when fields.Length == 2 => $"{member}报告当前联机任务失败",
            "local_tasks_failed" or "completed_with_task_errors" when fields.Length == 2 => $"以下成员的本机普通任务出错：{string.Join("、", fields[1].Split(',').Select(Member))}",
            _ => raw switch
            {
                "registration_timeout" => "在规定时间内未收齐成员登记", "preparation_timeout" => "在规定时间内未收齐成员的准备确认",
                "takeover_timeout" => "在规定时间内未收齐本机任务的接管确认", "cleanup_timeout" => "在规定时间内未收齐清理确认",
                "participant_lease_expired" => "未及时收到成员状态更新；不能据此判断是哪个成员或是否掉线",
                "begin_cancelled" => "本次开始请求已取消", "manual_reset" => "已执行手动状态重置", "user_stop_all" => "收到了全部停止请求",
                "manual_start_superseded" => "等待登记的自动开锄已让位给人工一键开锄",
                "previous_batch_active" => "本房间上一批任务或清理尚未结束", "participant_batch_active_in_another_room" => "参与成员仍有其他房间的批次未结束",
                "batch_roster" => "参与名单不符合要求（需要 1 至 4 名不重复的成员）", "request_expired" => "开始请求已过期",
                "batch_control_room_required" => "当前连接未加入控制房间", "batch_identity_required" => "服务端未确认发起人的房间身份",
                "hoeing_required_version_unconfigured" => "服务器要求的 BGI 版本配置无效", "hoeing_route_package_uninitialized" => "服务器尚未发布本次开锄所需的线路包",
                "hoeing_required_version_mismatch" => "上报的 BGI 版本不符合服务器要求", "hoeing_route_package_unavailable" => "指定的线路包标识无效或不可用",
                "conflicting_terminal_result" => "同一任务收到相互矛盾的结束结果", "unexpected_stop" => "未进入停止阶段却收到成员已停止的报告",
                "partial_completion_no_replay" => "已有成员完成任务或清理，不再整组重跑", "recovery_budget_exhausted" => "本批允许的重试次数已用完",
                "shared_recovery" => "本批有全队重试记录", _ => null,
            },
        };
        return explanation is null ? Detail(raw) : diagnostic ? $"{explanation}（原因码：{fields[0]}）" : explanation;
    }

    internal static string BeginError(Exception error)
    {
        if (error is not Gateway.GatewayErrorException gateway) return error.Message;
        var prefix = $"[gateway:{gateway.Code}] ";
        var detail = error.Message.StartsWith(prefix, StringComparison.Ordinal) ? error.Message[prefix.Length..] : error.Message;
        var code = gateway.Code == "internal_error" ? detail : gateway.Code;
        var text = Reason(code, diagnostic: true);
        if (text == code || string.IsNullOrWhiteSpace(code)) return error.Message;
        return string.IsNullOrWhiteSpace(detail) || detail == code ? text : $"{text}。服务器说明：{detail}";
    }

    internal static string TeamSnapshot(CoordinatedBatchSnapshot snapshot)
    {
        var reason = string.IsNullOrEmpty(snapshot.Reason) ? "" : "；原因：" + Reason(snapshot.Reason, diagnostic: true);
        var missing = snapshot.Reason == "registration_timeout" && snapshot.MissingRegistrationUids is { Count: > 0 } uids
            ? "；未完成登记：" + string.Join("、", uids.Select(Member)) : "";
        return $"[全队批次] 服务器状态：{Phase(snapshot.Phase)}{reason}{missing}（批次={snapshot.BatchId}，修订={snapshot.Revision}，任务索引={snapshot.Index}，重试序号={snapshot.Attempt}）";
    }

    private static string Detail(string text) => text == "原切房上线的连接或停止授权已变化"
        ? "开锄前未能确认这次切房上线仍然有效，本机没有开始接管。请对照该成员同一时刻的助手和 BGI 日志。" : text;

    private static string Member(string uid) => uid.Length == 0 ? "" : "成员 " + (uid.Length >= 9 ? uid[..2] + "****" + uid[^3..] : uid);

    internal static string? Message(string? message, bool diagnostic = false)
    {
        if (message is null) return null;
        foreach (var prefix in MessagePrefixes)
            if (message.StartsWith(prefix, StringComparison.Ordinal)) return prefix + Reason(message[prefix.Length..], diagnostic);
        return message;
    }

    private static readonly string[] MessagePrefixes = ["全队批次已中止：", "联机锄地失败：", "联机锄地结果未确认：", "联机锄地已中止：", "联机锄地已完成，本机普通任务失败："];
}
