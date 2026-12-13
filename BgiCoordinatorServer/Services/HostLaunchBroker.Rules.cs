using System.Globalization;
using System.Text.Json;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class HostLaunchBroker
{
    internal string[] TimedRooms()
    {
        lock (_gate) return Load().Rooms.Where(pair => pair.Value.Rules is { Count: > 0 })
            .Select(pair => pair.Key).ToArray();
    }

    // 一个事件只消费一次，延迟动作保留触发时的目标和请求编号，不能应用到后来的同名任务。
    private sealed record DueAction(string Key, string Rule, string Uid, string? PreviousId, DateTimeOffset At,
        string? ReconnectInstance = null);

    private static string RuleId(HolderRule rule) => Hash(JsonSerializer.Serialize(rule));

    internal void Evaluate(string scope, IReadOnlyList<string> holders, IReadOnlyList<string> mains,
        IReadOnlySet<string> online, IReadOnlySet<string> elsewhere, HolderTaskEvent? evt = null,
        IReadOnlyCollection<string>? participants = null, bool batchEnd = false, Func<string, string?>? holderInstance = null)
    {
        lock (_gate)
        {
            var settings = ReadSettings(scope);
            if (settings.EffectiveRules() is not { Count: > 0 } rules) return;
            var state = State(scope);
            var now = _clock.GetUtcNow();
            var local = now.ToOffset(TimeSpan.FromHours(8));
            var dirty = false;
            var eligible = settings.Bindings.Where(b => holders.Contains(b.Uid)).Select(b => b.Uid).ToArray();
            foreach (var expired in state.Events.Where(e => now - e.Value > TimeSpan.FromDays(8) && !e.Key.StartsWith("present/"))
                         .Select(e => e.Key).ToArray()) dirty |= state.Events.Remove(expired);
            foreach (var rule in rules)
            {
                if (rule.Operation == "start" && !settings.Automatic) continue;
                var targets = rule.Targets is { Count: > 0 } ? eligible.Intersect(rule.Targets).ToArray() : eligible;
                if (targets.Length == 0) continue;
                var ruleId = RuleId(rule);
                var triggerMembers = rule.Members is { Count: > 0 } ? rule.Members : mains;
                var present = triggerMembers.Any(online.Contains);
                var presenceKey = "present/" + ruleId;
                string? occurrence = null;
                var delay = 0;
                if (evt != null)
                {
                    if (!(participants?.Intersect(triggerMembers).Any() ?? false)) continue;
                    if (rule.When == "batch" && batchEnd) delay = rule.Minutes;
                    else if (rule.TaskType != evt.Type || !string.IsNullOrWhiteSpace(rule.TaskName) && rule.TaskName != evt.Name
                             || !(rule.When == "taskStart" && evt.Phase == "start" || rule.When == "taskSuccess" && evt.Phase == "success"
                                 || rule.When == "taskEnd" && evt.Phase is "success" or "failed")) continue;
                    occurrence = evt.Type + "/" + evt.RunId + "/" + evt.Phase;
                }
                else if (rule.When == "time")
                {
                    if ((rule.Days & (1 << (((int)local.DayOfWeek + 6) % 7))) == 0 ||
                        local.ToString("HH:mm", CultureInfo.InvariantCulture) != rule.Time) continue;
                    occurrence = local.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                }
                else if (rule.When == "absent")
                {
                    // 从真实在线转为全部离开才开始计时；从未有主号在线的空房不执行关闭。
                    if (present)
                    {
                        if (!state.Events.TryGetValue(presenceKey, out var at) || at != DateTimeOffset.MaxValue)
                        { state.Events[presenceKey] = DateTimeOffset.MaxValue; dirty = true; }
                        continue;
                    }
                    if (triggerMembers.Count == 0 || !state.Events.TryGetValue(presenceKey, out var left)) continue;
                    if (left == DateTimeOffset.MaxValue)
                    {
                        state.Events[presenceKey] = left = now;
                        dirty = true;
                        TraceHolder(scope, $"触发范围内主号全部离房，延迟 {rule.Minutes} 分钟，目标 {targets.Length} 个");
                    }
                    if (now < left.AddMinutes(rule.Minutes)) continue;
                    occurrence = left.UtcTicks.ToString(CultureInfo.InvariantCulture);
                    state.Events.Remove(presenceKey);
                    dirty = true;
                }
                else if (rule.When != "uptime") continue;
                foreach (var uid in targets)
                {
                    var current = state.Runs.GetValueOrDefault(uid);
                    if (rule.When == "uptime")
                    {
                        if (current?.StartedAt is not { } since || current.Instruction.Operation != "start"
                            || now - since < TimeSpan.FromMinutes(rule.Minutes)) continue;
                        occurrence = current.Instruction.Id;
                    }
                    if (occurrence == null) continue;
                    var key = ruleId + "/" + uid + "/" + occurrence;
                    if (!state.Events.TryAdd(key, now)) continue;
                    dirty = true;
                    // 仅为刚断开的原执行端保留离房下线，不能把从未到场的小号下次进房当成重连。
                    var reconnect = rule is { When: "absent", Operation: "stop" } && !online.Contains(uid)
                        && current?.Status != "queued" ? holderInstance?.Invoke(uid) : null;
                    TraceHolder(scope, $"规则 {rule.When} 触发 {rule.Operation} UID={uid}" + (reconnect == null ? "" : "，等待原小号重连"));
                    state.Delayed.Add(new(key, ruleId, uid, current?.Instruction.Id, now.AddMinutes(delay), reconnect));
                }
            }
            foreach (var due in state.Delayed.ToArray())
            {
                var rule = rules.FirstOrDefault(r => RuleId(r) == due.Rule);
                var run = state.Runs.GetValueOrDefault(due.Uid);
                if (rule == null || !eligible.Contains(due.Uid) || rule.Operation == "start" && !settings.Automatic
                    || run?.Instruction.Id != due.PreviousId)
                {
                    TraceHolder(scope, $"跳过 UID={due.Uid}，规则、绑定或当前请求已改变");
                    dirty |= state.Delayed.Remove(due); continue;
                }
                if (now < due.At) continue;
                var absentStop = rule is { When: "absent", Operation: "stop" };
                if (due.ReconnectInstance != null)
                {
                    var members = rule.Members is { Count: > 0 } ? rule.Members : mains;
                    if (elsewhere.Contains(due.Uid) || members.Any(online.Contains) || now - due.At >= QueueLifetime)
                    {
                        var reason = elsewhere.Contains(due.Uid) ? "已切房" : members.Any(online.Contains) ? "主号已返回" : "等待重连超时";
                        TraceHolder(scope, $"取消补发 UID={due.Uid}，{reason}");
                        dirty |= state.Delayed.Remove(due); continue;
                    }
                    // 任务事件没有执行端快照，等待下一次房间核对。
                    if (!online.Contains(due.Uid) || holderInstance == null) continue;
                    if (holderInstance(due.Uid) != due.ReconnectInstance)
                    { TraceHolder(scope, $"取消补发 UID={due.Uid}，执行实例已变化"); dirty |= state.Delayed.Remove(due); continue; }
                    TraceHolder(scope, $"原小号已重连 UID={due.Uid}，重新核对下线请求");
                }
                if (rule.Operation == "stop" && run is { Instruction.Operation: "start", Status: "started" or "dispatching" } && !online.Contains(due.Uid))
                    continue;
                state.Delayed.Remove(due);
                dirty = true;
                // 主号重新到场又全部离开就是新一轮，独立于自动启动。保留人工抑制和未结清请求。
                var newCycle = absentStop && run is { Instruction: { Operation: "stop", Automatic: true },
                    Status: "stopped" or "closed" or "closeSent" or "failed" or "expired", AwaitDeparture: false }
                    || rule.Operation == "start" && (rule.When == "time"
                        || run?.Instruction is { Operation: "stop", Automatic: true } && rule.When is "taskStart" or "taskSuccess" or "taskEnd" or "batch");
                Request(scope, [due.Uid], online, rule.Operation, true, false, newCycle: newCycle, elsewhere: elsewhere);
            }
            if (dirty) SaveActivity();
        }
    }
}
