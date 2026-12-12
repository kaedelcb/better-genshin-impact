using System;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Helpers;

internal static class MemoryLog
{
    private const int MiB = 1024 * 1024;

    // 在实际加载边界取值，避免分钟采样错过短时变化。只读托管堆估计值，不触发 GC。
    internal static void Sample(ILogger logger, string stage)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            logger.LogDebug("[MEM] {Stage} Session={Session} BetterGI PID={Pid} MiB WS={WS} Private={Private} Managed={Managed} PeakWS={PeakWS}",
                stage, process.SessionId, process.Id, process.WorkingSet64 / MiB, process.PrivateMemorySize64 / MiB,
                GC.GetTotalMemory(false) / MiB, process.PeakWorkingSet64 / MiB);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            Debug.WriteLine(ex);
        }
    }
}
