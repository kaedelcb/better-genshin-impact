using System.IO;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>Shared settings and plans, with execution state bound once per desktop instance.</summary>
public static class AssistantDataDirectory
{
    public const string EnvironmentVariable = "NEXUSBGI_DATA_ROOT";
    private static readonly string? ExplicitRoot = Environment.GetEnvironmentVariable(EnvironmentVariable);

    // Capture once: changing the environment later must not split a running
    // assistant between two stores. An invalid explicit root never falls back.
    public static string Root { get; } = ResolveRoot(ExplicitRoot,
        string.IsNullOrEmpty(ExplicitRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) : "");

    public static bool IsExplicit => !string.IsNullOrEmpty(ExplicitRoot);

    internal static string ExecutionRoot { get; private set; } = Root;

    internal static void BindDesktopExecution()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        ExecutionRoot = TaskCenterExecutionScope.Bind(Root, process.SessionId);
        Helpers.RuntimeLog.WriteLine($"[任务中心] 会话={process.SessionId}，PID={process.Id}，运行目录={(ExecutionRoot == Root ? "原目录" : "本会话独立目录")}");
    }

    internal static string ResolveRoot(string? explicitRoot, string applicationData)
    {
        if (string.IsNullOrEmpty(explicitRoot))
            return Path.Combine(applicationData, "NexusBGI");
        if (!Path.IsPathFullyQualified(explicitRoot))
            throw new ArgumentException("NEXUSBGI_DATA_ROOT must be an absolute directory path.", nameof(explicitRoot));
        return Path.GetFullPath(explicitRoot);
    }
}
