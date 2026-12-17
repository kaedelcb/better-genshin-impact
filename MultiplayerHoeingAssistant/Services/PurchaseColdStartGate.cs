using System.Security.Cryptography;
using System.Text;

namespace MultiplayerHoeingAssistant.Services;

// 每台机器、每轮团购只有一个冷启动标记。只用命名对象的创建原子性和句柄寿命，
// 不取得线程所有权，也不在团购同步锁内等待其他 Windows 会话。
internal sealed class PurchaseColdStartGate(ArtifactsPurchaseLocalRound round, Func<bool> gameRunning) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private Mutex? _marker;

    private bool Ended => round.StopRequested || round.EndRequested || round.TerminalKind != null;

    internal bool TryEnter()
    {
        if (!round.IsHolder) return true;
        if (Ended) return false;
        if (_marker != null || gameRunning()) return true;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(round.Context.RoundId)));
        try
        {
            var marker = new Mutex(false, $@"Global\NexusBGI_PurchaseColdStart_{key}", out var created);
            if (created)
            {
                _marker = marker;
                return true;
            }
            marker.Dispose();
        }
        catch (UnauthorizedAccessException)
        {
            // 其他 Windows 用户创建的同名对象可能不允许打开，等它释放后再试。
        }
        return false;
    }

    // 已提交或回执不明时只观察进程、释放句柄，绝不补发启动。
    internal async Task HoldForLaunchAsync(CancellationToken cancellation, Func<TimeSpan, Task>? delay = null)
    {
        if (_marker == null) return;
        using var marker = _marker;
        _marker = null;
        delay ??= Task.Delay;
        // 作业句柄只证明入队。未观察到游戏时从提交起最多等一个间隔，观察到则从实际启动再计时。
        for (var seconds = 0; ; seconds++)
        {
            bool running;
            try { running = gameRunning(); }
            catch
            {
                // 进程查询失败不能当成没有启动。
                await delay(Interval).ConfigureAwait(false);
                throw;
            }
            if (running)
            {
                await delay(Interval).ConfigureAwait(false);
                return;
            }
            if (cancellation.IsCancellationRequested || Ended || seconds >= Interval.TotalSeconds) return;
            await delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
    }

    public void Dispose() => _marker?.Dispose();
}
