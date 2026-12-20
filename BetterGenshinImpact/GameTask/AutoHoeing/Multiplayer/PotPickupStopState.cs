using System;

namespace BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;

/// <summary>本机罐子空采连续状态。状态只属于一个游戏世界轮次，不能跨轮继承。</summary>
internal sealed class PotPickupStopState
{
    private readonly object _gate = new();
    private int _round = -1;
    private string _previousEmptyPoint = "";
    private bool _ended;

    internal string PreviousEmptyPoint
    {
        get { lock (_gate) return _previousEmptyPoint; }
    }

    internal bool Ended
    {
        get { lock (_gate) return _ended; }
    }

    internal void BeginRound(int round)
    {
        lock (_gate)
        {
            if (_round == round) return;
            _round = round;
            _previousEmptyPoint = "";
            _ended = false;
        }
    }

    internal string ConsumePreviousEmptyPoint()
    {
        lock (_gate)
        {
            var previous = _previousEmptyPoint;
            _previousEmptyPoint = "";
            return previous;
        }
    }

    internal bool Apply(string point, string previous, bool empty, string decision)
    {
        ArgumentException.ThrowIfNullOrEmpty(point);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(decision);

        lock (_gate)
        {
            if (_ended) return true;
            if (decision == "skip" && empty && previous.Length > 0)
            {
                _ended = true;
                _previousEmptyPoint = "";
                return true;
            }

            _previousEmptyPoint = empty && decision == "continue" ? point : "";
            return false;
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _round = -1;
            _previousEmptyPoint = "";
            _ended = false;
        }
    }
}
