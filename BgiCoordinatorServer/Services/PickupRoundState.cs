namespace BgiCoordinatorServer.Services;

// 由房间锁保护。仅连续两个空点才需要等其他执行者，重复查询返回同一个决定。
internal sealed class PickupRoundState
{
    private sealed class Point(long started)
    {
        internal readonly long Started = started;
        internal readonly Dictionary<string, (bool Empty, string Previous)> Reports = new();
        internal string? Decision;
    }

    private readonly Dictionary<string, Point> _points = new();

    internal string Report(string[] executors, string uid, string point, string previous, bool empty, long now)
    {
        if (!executors.Contains(uid) || executors.Distinct().Count() != executors.Length
            || point.Length is 0 or > 256 || previous.Length > 256 || previous == point)
            return "continue";

        if (!_points.TryGetValue(point, out var current))
        {
            if (_points.Count >= 4096) return "continue";
            _points[point] = current = new Point(now);
        }
        if (current.Decision == "skip") return "skip";
        if (current.Reports.TryGetValue(uid, out var prior) && prior != (empty, previous))
            current.Reports[uid] = (false, ""); // 重跑或冲突的结果不能证明空采
        else
            current.Reports[uid] = (empty, previous);

        // 本点不触发结束，也保留它本身的结果，供下一点核对。
        if (current.Decision != null) return current.Decision;
        if (!empty || previous.Length == 0 || now - current.Started >= 15000
            || !_points.TryGetValue(previous, out var first)
            || current.Reports.Values.Any(r => !r.Empty || r.Previous != previous)
            || first.Reports.Values.Any(r => !r.Empty))
            return current.Decision = "continue";

        if (executors.All(id => first.Reports.ContainsKey(id) && current.Reports.ContainsKey(id)))
            return current.Decision = "skip";
        return "pending";
    }
}
