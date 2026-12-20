using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal readonly record struct PickupStopActivation(bool Enabled, string Reason)
{
    internal static PickupStopActivation Evaluate(
        AutoHoeingConfig? config, PathingTask task, bool cooperativeReplay, string? rerunSyncIdSuffix)
    {
        if (config?.EnablePickupStop != true)
            return new(false, "房主未启用罐子空采提前停止");
        if (cooperativeReplay)
            return new(false, "当前是协作重放路线");
        if (!string.IsNullOrEmpty(rerunSyncIdSuffix))
            return new(false, "当前是轮末重跑路线");

        // 罐子包的旧文件和转换后的快照可能丢失 info.type。实际采集脚本是更可靠的入口依据。
        if (task.Info.Type != PathingTaskType.Collect.Code
            && !task.Positions.Exists(PickupStopWindow.IsCollection))
            return new(false, $"路线类型不是采集且没有万叶采集脚本（{task.Info.Type}）");

        if (!task.Positions.Exists(PickupStopWindow.IsCollection))
            return new(false, "采集路线没有可识别的万叶采集脚本");

        return new(true, "已按罐子采集路线启用空采检查");
    }
}
