using System.Globalization;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Models;

public enum AssistantFirstPage { Home, StartupCenter, TaskCenter }

public sealed record QuickStartSettings
{
    public bool Enabled { get; init; }
    public string WorkflowId { get; init; } = "";
    public bool Scheduled { get; init; }
    public string TriggerTime { get; init; } = "08:00";
    public bool RepeatDaily { get; init; }
    public bool LimitWindow { get; init; }
    public string Start { get; init; } = "08:00";
    public string End { get; init; } = "10:00";

    internal WorkflowTimeWindow? Window => !Scheduled && LimitWindow ? new() { Start = Start, End = End } : null;

    internal string? Validate()
    {
        if (string.IsNullOrWhiteSpace(WorkflowId)) return "请选择要执行的计划表。";
        if (Scheduled && !TimeOnly.TryParseExact(TriggerTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return "请选择有效的执行时间。";
        if (Window is not { } window) return null;
        if (!WorkflowTimeWindowPolicy.TryValidate(window, out var error)) return error;
        return Start == End ? "起止时间不能相同。全天执行请取消「仅限时段」。" : null;
    }

    // 以打开助手的本机时刻判定，初始化耗时不能改变时段判断，也不能错过期间到达的定时点。
    internal DateTime? FirstDue(DateTimeOffset openedAt)
    {
        if (!Enabled || Validate() != null) return null;
        if (!Scheduled) return WorkflowTimeWindowPolicy.Allows(Window, openedAt) ? openedAt.DateTime : null;
        var due = openedAt.Date + TimeOnly.ParseExact(TriggerTime, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan();
        return due.AddMinutes(1) <= openedAt.DateTime ? due.AddDays(1) : due;
    }

    internal DateTime? NextDue(DateTime previous, DateTime now)
    {
        if (!Scheduled || !RepeatDaily) return null;
        var next = now.Date + previous.TimeOfDay;
        if (next <= previous) return previous.AddDays(1);
        return next <= now ? next.AddDays(1) : next;
    }
}
