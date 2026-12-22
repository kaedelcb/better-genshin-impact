using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>茶包赶路的单次异步 CD 读屏。只有导航主循环接收结果；识别任务只持有独立的小图，绝不操作游戏或角色状态。</summary>
internal sealed class TeapotCooldownProbe
{
    private static int _busy; // 跨路线最多一个 CD OCR，不排队堆积截图。
    private Task<Observation>? _pending;
    private object? _owner;

    internal readonly record struct Observation(DateTime CapturedAt, double? Seconds, Exception? Error);

    // main thread only: capture a tiny owned copy before scheduling; the original frame can be disposed immediately.
    internal bool TryStart<T>(object owner, DateTime capturedAt, Func<T> copy, Func<T, double?> recognize) where T : IDisposable
    {
        if (_pending != null || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;
        T image;
        try { image = copy(); }
        catch (Exception ex)
        {
            Volatile.Write(ref _busy, 0);
            _owner = owner;
            _pending = Task.FromResult(new Observation(capturedAt, null, ex));
            return true;
        }

        _owner = owner;
        try
        {
            _pending = Task.Run(() =>
            {
                try
                {
                    using (image) return new Observation(capturedAt, recognize(image), null);
                }
                catch (Exception ex) { return new Observation(capturedAt, null, ex); }
                finally { Volatile.Write(ref _busy, 0); }
            });
        }
        catch (Exception ex)
        {
            try { image.Dispose(); }
            finally { Volatile.Write(ref _busy, 0); }
            _pending = Task.FromResult(new Observation(capturedAt, null, ex));
        }
        return true;
    }

    internal bool TryTake(object owner, out Observation result)
    {
        result = default;
        if (!ReferenceEquals(owner, _owner)) { Invalidate(); return false; }
        if (_pending is not { IsCompletedSuccessfully: true } task) return false;
        result = task.Result; // already completed; never waits in the navigation loop.
        Invalidate();
        return true;
    }

    // Native recognition cannot be interrupted safely. Discard its result immediately; it disposes the crop and
    // releases the one-worker gate on completion. Do not wait for it on arrival, combat, switch or cancellation.
    internal void Invalidate()
    {
        _owner = null;
        _pending = null;
    }
}
