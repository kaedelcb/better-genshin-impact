// These replace ONLY external boundaries. Assertions exercise linked production
// framing/session/command plane/query plane/queue/registry/gate, not these handlers.
// No disk configuration, real pipes, UI, input, process control or network APIs.
using BetterGenshinImpact.Service.Instance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace MultiplayerHoeingAssistant.Helpers
{
    internal static class RuntimeLog { public static void WriteLine(string text) { } }
}

namespace BetterGenshinImpact
{
    public sealed class App : System.Windows.Application
    {
        public static IServiceProvider ServiceProvider { get; } = new ServiceCollection()
            .AddSingleton<Service.Interface.IScriptService, Service.Interface.InertScriptService>().BuildServiceProvider();
        public static T? GetService<T>() => ServiceProvider.GetService<T>();
        public static ILogger<T> GetLogger<T>() => NullLogger<T>.Instance;
    }
}
namespace BetterGenshinImpact.Core.Config
{
    public static class Global
    {
        public const string Version = "isolated-contract-audit";
        public static string UserRoot { get; } = Path.Combine(Path.GetTempPath(), "ipc-audit-" + Guid.NewGuid().ToString("N"));
        public static string Absolute(string path) => Path.Combine(UserRoot, path);
    }
    internal sealed class OneDragonFlowConfig
    {
        public string Name { get; set; } = "";
        public string NextTaskId { get; set; } = "";
    }
}
namespace BetterGenshinImpact.Core.Script.Group
{
    internal sealed class ScriptGroup { public string Name { get; init; } = ""; }
    internal sealed class ScriptGroupProject
    {
        public ScriptGroup? GroupInfo { get; init; }
        public string? TaskCenterTaskId { get; init; }
        public string? Type { get; init; }
        public string? FolderName { get; init; }
        public string? Name { get; init; }
    }
}
namespace BetterGenshinImpact.GameTask
{
    internal sealed class RunnerContext
    {
        public static RunnerContext Instance { get; } = new();
        public bool IsSuspend { get; set; }
    }
}
namespace BetterGenshinImpact.GameTask.AutoOnline
{
    internal sealed class RoomActionHandoffException(string message) : InvalidOperationException(message);
    internal static class ManagedHoldersTask
    {
        internal sealed record Options(string Room, string Operation, string[] Uids, int WaitSeconds);
    }
}
namespace BetterGenshinImpact.GameTask.Common
{
    public static class TaskControl { public static SemaphoreSlim TaskSemaphore { get; } = new(1, 1); }
}
namespace BetterGenshinImpact.Service.Execution
{
    // Ownership behavior is covered separately by IpcIncidentAudit's real ExecutionScope.
    public static class ExecutionScope
    {
        public static bool HasActive => false;
        public static long StopVersionNow => 0;
        public static (long StopVersion, long? LastManualStopTimestamp) GetManualStopFence() => (StopVersionNow, null);
        public static BgiJob? GetActiveSnapshot() => null;
    }
    internal static class CoordinatedAssistantRecovery { internal static void Poll() { } }
    internal sealed class ExecutionNotStartedException(Guid? jobId, string message, string reasonCode = "manual_stop_version_conflict")
        : OperationCanceledException(message)
    {
        internal Guid? JobId => jobId;
        internal string ReasonCode => reasonCode;
    }
    internal sealed class PurchaseEnvironmentLostException : Exception
    {
        internal const string Code = "purchase_environment_lost";
    }
    internal sealed class PurchaseResumeCheck
    {
        internal PurchaseResumeCheck(PurchaseGroupProgress progress, Task first, Func<CancellationToken, Task> verify,
            CancellationToken token, Action? interrupt) => throw new InvalidOperationException("Game input is forbidden in this audit");
        internal bool Pending => throw new InvalidOperationException();
        internal bool ReadingUid => throw new InvalidOperationException();
        internal void ThrowIfFailed() => throw new InvalidOperationException();
    }
    internal static class PurchaseGroupExecution
    {
        internal static string? Assignment(JObject? data) => data?["artifactsGroupPurchasing"] is null or { Type: JTokenType.Null }
            ? null : throw new InvalidOperationException("Live purchase execution is forbidden in this audit");
    }
}
namespace BetterGenshinImpact.Service.Interface
{
    public interface IScriptService;
    public sealed class InertScriptService : IScriptService;
}
namespace BetterGenshinImpact.Service.Instance
{
    internal sealed class InstanceBootstrap
    {
        internal static InstanceBootstrap Current { get; } = new();
        internal (bool IsRoot, int SessionId) Context => (false, 0);
    }
    public sealed class InstanceConnection
    {
        public int? ClientProcessId => null;
        public Task WriteJsonAsync(InstanceIpcEnvelope envelope, CancellationToken token)
            => throw new InvalidOperationException("Live event transport is forbidden in this audit");
    }
}
namespace MultiplayerHoeingAssistant.Services
{
    // The audit exercises the SDK wire format, not the desktop's persisted workflow or game recovery.
    internal sealed record ManualStopFence(long Version);
    internal static class WorkflowStopAuthority
    {
        internal const string Capability = "execution.manualStopFence.v1", Operation = "ext.execution.manualStopFence";
        internal static string? Epoch(BgiEpoch? epoch) => epoch is null ? null : $"{epoch.ProcessId}:{epoch.StartTicksUtc}";
        internal static ManualStopFence? Parse(BgiExternalResponse response, string? before, string? after)
            => throw new InvalidOperationException("Live stop authority is outside this audit");
    }
    internal sealed class OnlineHoeingBatch
    {
        internal CancellationTokenSource Cts => throw new InvalidOperationException();
        internal Action? PersistRecovery => throw new InvalidOperationException();
        internal void ObserveRecoveryStopSignal() => throw new InvalidOperationException("Game recovery is outside this audit");
        internal long ConfirmRecoveryStopFence(BgiEpoch epoch, ManualStopFence fence, Func<BgiEpoch, bool?> probe)
            => throw new InvalidOperationException();
    }
    internal static class CommandExecutor
    {
        internal sealed record CompletionStart(string Name, bool OneDragon, string Revision, int Index, string? TaskId);
        internal static bool? ProbeOriginalBgiProcess(BgiEpoch epoch) => throw new InvalidOperationException();
        internal static string RoomOrchestrationTaskKey(string intentId) => "room-orchestration/" + intentId;
    }
    internal sealed record RoomOrchestrationLaunch(string IntentId, BgiEpoch Epoch, long StopVersion, string RoomIdentity)
    {
        internal bool IsPurchase => IntentId.StartsWith("room-orch-purchase-", StringComparison.Ordinal);
        internal string? WireRoomIdentity { get; init; }
        internal Action? BeforeWriting { get; init; }
        internal Func<bool>? IsUnwritten { get; init; }
    }
}
namespace MultiplayerHoeingAssistant.Models
{
    public sealed record ServerRejectionEvidence(string Epoch, string Key, string Fingerprint, string Operation);
}
namespace MultiplayerHoeingAssistant.ViewModels
{
    internal static class CoordinatedBatchLoop
    {
        internal static bool SameEpoch(Services.BgiEpoch? expected, Services.BgiEpoch? actual)
            => expected != null && actual != null && expected.ProcessId == actual.ProcessId
                && expected.StartTicksUtc == actual.StartTicksUtc;
    }
}
namespace System.Windows.Threading
{
    public enum DispatcherPriority { Normal }
    public sealed class DispatcherOperation<T>
    {
        public Task<T> Task => throw new InvalidOperationException("UI is forbidden in this audit");
    }
    public sealed class Dispatcher
    {
        public DispatcherOperation<T> InvokeAsync<T>(Func<T> action, DispatcherPriority priority, CancellationToken token)
            => throw new InvalidOperationException("UI is forbidden in this audit");
    }
}
namespace System.Windows
{
    public class Application
    {
        public static Application Current => null!;
        public Threading.Dispatcher Dispatcher => throw new InvalidOperationException("UI is forbidden in this audit");
    }
}
namespace BetterGenshinImpact.Service
{
    internal static class AssistantPresentation
    {
        internal static object Apply(int pid, string action) => throw new InvalidOperationException("UI is forbidden in this audit");
    }
}
namespace BetterGenshinImpact.Service.ExternalInterface
{
    // These operations require a real desktop or game. They must not report success in this fixture.
    internal static class AuditBoundary
    {
        internal static InstanceIpcEnvelope Reject(InstanceIpcEnvelope request)
            => InstanceIpcEnvelope.Failure(request, "unsupported_operation", "External operation outside the isolated audit");
    }
    internal static class RoomExecutionSettings
    {
        internal static bool WritesEnabled => false;
        internal static bool OverridesEnabled => false;
        internal static Task<InstanceIpcEnvelope> ReadAsync(InstanceIpcEnvelope request, CancellationToken token)
            => Task.FromResult(AuditBoundary.Reject(request));
        internal static Task<InstanceIpcEnvelope> WriteAsync(InstanceIpcEnvelope request, Func<bool> current,
            IReadOnlyList<Core.Script.Group.ScriptGroup>? groups) => Task.FromResult(AuditBoundary.Reject(request));
    }
    internal static class ExternalResourceEditor
    {
        internal static Task<InstanceIpcEnvelope> DispatchAsync(InstanceIpcEnvelope request) => Task.FromResult(AuditBoundary.Reject(request));
    }
    internal static class StandardConfigurationMigration
    {
        internal static Task<InstanceIpcEnvelope> DispatchAsync(InstanceIpcEnvelope request) => Task.FromResult(AuditBoundary.Reject(request));
    }
    internal static class ChuanSanAccountIpc
    {
        internal const string Operation = "ext.chuansan.account";
        internal static InstanceIpcEnvelope Exchange(InstanceIpcEnvelope request) => AuditBoundary.Reject(request);
    }
    internal sealed class PotRoomIpc
    {
        internal const string StartOperation = "ext.pot.start", ExchangeOperation = "ext.pot.exchange", SoloOperation = "ext.pot.solo";
        internal static PotRoomIpc Instance { get; } = new();
        internal InstanceIpcEnvelope Start(InstanceIpcEnvelope request) => AuditBoundary.Reject(request);
        internal Task<InstanceIpcEnvelope> ExchangeAsync(InstanceIpcEnvelope request, CancellationToken token) => Task.FromResult(AuditBoundary.Reject(request));
        internal static Task<InstanceIpcEnvelope> SoloAsync(InstanceIpcEnvelope request, CancellationToken token) => Task.FromResult(AuditBoundary.Reject(request));
    }
    internal static class ArtifactsGroupPurchasingIpc
    {
        internal const string SoloOperation = "ext.artifactsGroupPurchasing.solo", ReleaseOperation = "ext.artifactsGroupPurchasing.releaseAfterManualAction";
        internal static InstanceIpcEnvelope Exchange(InstanceIpcEnvelope request) => AuditBoundary.Reject(request);
        internal static InstanceIpcEnvelope BulkRoute(InstanceIpcEnvelope request) => AuditBoundary.Reject(request);
        internal static Task<InstanceIpcEnvelope> SoloAsync(InstanceIpcEnvelope request, CancellationToken token) => Task.FromResult(AuditBoundary.Reject(request));
        internal static Task<InstanceIpcEnvelope> ReleaseAfterManualActionAsync(InstanceIpcEnvelope request, CancellationToken token) => Task.FromResult(AuditBoundary.Reject(request));
    }
    public sealed class ExternalInterfaceEventHub
    {
        public static ExternalInterfaceEventHub Instance { get; } = new();
        public long CurrentRevision => 0;
        public void Publish(string name, object? payload) { }
        public void PublishJobTransition(Execution.BgiJob job) { }
        public void PublishJobHeartbeat(Execution.BgiJob job) { }
        public (IReadOnlyList<JObject>, bool) GetReplayEvents(long revision, Func<string, bool> filter) => ([], true);
        public void Subscribe(Guid id, InstanceConnection connection, List<string> events) { }
        public void Unsubscribe(Guid id, List<string> events) { }
    }
}
namespace BetterGenshinImpact.Service.Instance.MessageHandlers
{
    public sealed class InstanceRequestHandler
    {
        public Func<InstanceIpcEnvelope, Task<InstanceIpcEnvelope>> Write { get; set; }
            = r => Task.FromResult(InstanceIpcEnvelope.Response(r, new { status = "inert_write" }));
        public int Executions;
        /// <summary>[会诊第二轮 #6] 记录最近一次到达执行边界的参数，供断言「准备阶段的配置/任务确实到达执行段」。</summary>
        public string? LastGroup; public string? LastConfig; public int LastIndex = -1; public string? LastTaskId;
        public static InstanceIpcEnvelope? CheckManualStopCooldown(InstanceIpcEnvelope r, string source) => null;
        public static string[]? ParseBatchGroupNames(string? json) => null;
        internal static bool HasDirectionalStopIntent(InstanceIpcEnvelope request)
            => request.Data is { } data && (data.ContainsKey("executionInstanceId") || data.ContainsKey("executionStateRevision"));
        internal static InstanceIpcEnvelope? ValidateCoordinatedHoeingRequest(InstanceIpcEnvelope request)
            => request.Data is { } data && (data.ContainsKey("coordinatedHoeing") || data.ContainsKey("executionRulesJson")
                || data.ContainsKey("hoeingBatchId") || data.ContainsKey("hoeingParticipantUids"))
                ? InstanceIpcEnvelope.Failure(request, "unsupported_operation", "Coordinated game execution is outside this audit") : null;
        public Task<bool> ExecuteTaskStartCoreAsync(Interface.IScriptService service, string? group, string? config,
            int index, string? taskId, string[]? batch, int generation, Guid handle, bool preempt, string? ticket, CancellationToken token,
            Guid? workflowRunId = null, Execution.JobExecutionIdentity? executionIdentity = null,
            InstanceIpcEnvelope? executionRequest = null, bool acceptedStateContinuation = false)
        {
            Interlocked.Increment(ref Executions);
            LastGroup = group; LastConfig = config; LastIndex = index;
            LastTaskId = executionIdentity?.TaskId ?? taskId;
            return Task.FromResult(false);
        }
        public Task<InstanceIpcEnvelope> HandleTaskStart(InstanceConnection c, InstanceIpcEnvelope r)
            => throw new InvalidOperationException("Fallback to product handler is forbidden");
        public Task<InstanceIpcEnvelope> HandleSetTaskEnabled(InstanceConnection c, InstanceIpcEnvelope r) => Write(r);
        internal void RefreshResourceEditorsAfterLayout(InstanceIpcEnvelope r) { }
        public Task<InstanceIpcEnvelope> HandleTaskSuspend(InstanceConnection c, InstanceIpcEnvelope r) => Write(r);
        public Task<InstanceIpcEnvelope> HandleTaskResume(InstanceConnection c, InstanceIpcEnvelope r) => Write(r);
        public Task<InstanceIpcEnvelope> HandleConfigApplyGroup(InstanceConnection c, InstanceIpcEnvelope r) => Write(r);
        public Task<InstanceIpcEnvelope> HandleExecuteHotkey(InstanceConnection c, InstanceIpcEnvelope r) => Write(r);
        public InstanceIpcEnvelope HandleTaskStop(InstanceConnection c, InstanceIpcEnvelope r)
            => InstanceIpcEnvelope.Response(r, new { status = "inert_stop" });
        public InstanceIpcEnvelope HandlePrerequisiteOperation(InstanceConnection c, InstanceIpcEnvelope r)
            => InstanceIpcEnvelope.Response(r, new { status = "inert_prerequisite" });
        public InstanceIpcEnvelope HandleCloseGame(InstanceConnection c, InstanceIpcEnvelope r)
            => throw new InvalidOperationException("Game operations are forbidden");
        public InstanceIpcEnvelope HandleConfigPullGroup(InstanceConnection c, InstanceIpcEnvelope r)
            => throw new InvalidOperationException("Configuration file access is forbidden");
        public InstanceIpcEnvelope HandleConfigOpenRemoteEditor(InstanceConnection c, InstanceIpcEnvelope r)
            => throw new InvalidOperationException("UI is forbidden");
        public InstanceIpcEnvelope HandleConfigRemoteEditorResult(InstanceConnection c, InstanceIpcEnvelope r)
            => throw new InvalidOperationException("UI is forbidden");
        public InstanceIpcEnvelope HandleTaskStatus(InstanceConnection c, InstanceIpcEnvelope r)
            => InstanceIpcEnvelope.Response(r, new { running = false });
        public InstanceIpcEnvelope HandleConfigList(InstanceConnection c, InstanceIpcEnvelope r)
            => throw new InvalidOperationException("Configuration file access is forbidden");
    }
}
