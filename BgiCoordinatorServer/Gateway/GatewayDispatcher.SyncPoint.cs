namespace BgiCoordinatorServer.Gateway;

/// <summary>路由表注册：同步点族（sync.reportArrival/waitForAllPlayers）。</summary>
public sealed partial class GatewayDispatcher
{
    partial void RegisterSyncPoint()
    {
        // ReportArrival / ReportArrivalWithExpectedCount 聚合：expectedCount 缺省 0，
        // ==0 走 ReportArrival 等价路径，>0 走 WithExpectedCount 等价路径（两方法日志文案不同，保留两条 ops 方法）
        _commands[GatewayProtocol.Names.SyncReportArrival] = async (env, ctx) =>
        {
            var syncPointId = GetString(env, "syncPointId");
            var expectedCount = GetInt(env, "expectedCount", 0);
            if (expectedCount > 0)
                await _ops.ReportArrivalWithExpectedCountAsync(ctx, syncPointId, expectedCount);
            else
                await _ops.ReportArrivalAsync(ctx, syncPointId);
            return new { ack = true };
        };

        // 轮末神像门禁失败：只广播本次门禁失败，让客户端安全取消本次重跑。
        // 不复用 sync.reportCoordinatedAbort，避免触发整组退出和守护重开。
        _commands[GatewayProtocol.Names.SyncReportBarrierFailure] = async (env, ctx) =>
        {
            await _ops.ReportBarrierFailureAsync(ctx,
                GetString(env, "syncPointId"),
                GetString(env, "reason"));
            return new { ack = true };
        };

        _queries["sync.waitBlockers"] = (env, ctx) =>
        {
            var status = _ops.ReadSyncBlockers(ctx, GetString(env, "syncId"), GetLong(env, "syncProgress", -1), GetString(env, "revision"));
            return Task.FromResult<object?>(new { fighting = status.Fighting, recovering = status.Recovering });
        };
        _commands[GatewayProtocol.Names.SyncWaitForAllPlayers] = async (env, ctx) =>
        {
            await _ops.WaitForAllPlayersAsync(ctx,
                GetString(env, "syncId"),
                GetLong(env, "syncProgress", -1));
            return new { ack = true };
        };

        // 集体跳段执行确认（collective-skip-applied-ack）：客户端按 skipId 回报本地跳段结果。
        // 纯新增命令——旧客户端从不发送，既有命令语义零变化。
        _commands[GatewayProtocol.Names.SyncReportCollectiveSkipApplied] = async (env, ctx) =>
        {
            await _ops.ReportCollectiveSkipAppliedAsync(ctx,
                GetString(env, "skipId"),
                GetLong(env, "actualProgress", -1),
                GetBool(env, "success", true),
                GetString(env, "reason"));
            return new { ack = true };
        };

        // 协同中止（hoeing-multiplayer-coordinated-abort-restart）：房间级幂等广播，首报 wins。
        // 纯新增命令——旧客户端从不发送，既有命令语义零变化。
        _commands[GatewayProtocol.Names.SyncReportCoordinatedAbort] = async (env, ctx) =>
        {
            await _ops.ReportCoordinatedAbortAsync(ctx,
                GetString(env, "reason"),
                GetString(env, "reporterUid"));
            return new { ack = true };
        };
    }
}
