using System;
using System.Collections.Generic;

namespace Mistletoe.Shared;

// 只描述独立任务页可排程的入口。保留名不能是 Windows 文件名，避免落入用户整龙配置。
internal static class IndependentTaskCatalog
{
    internal const string Capability = "task.independent.v1";
    internal const string ResourceName = "bgi:independent";
    internal const string NodeKind = "resource.independentTask";
    internal const string Revision = "independent-v1";
    internal const string Salvage = "artifactSalvage";
    internal static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["geniusInvokation"] = "自动七圣召唤",
        ["wood"] = "自动伐木",
        ["fight"] = "自动战斗",
        ["domain"] = "自动秘境",
        ["boss"] = "自动首领讨伐",
        ["stygianOnslaught"] = "自动幽境危战",
        ["fishing"] = "全自动钓鱼（单个鱼塘）",
        ["leyLine"] = "自动地脉花",
        ["music"] = "【乐曲】演奏单个乐曲",
        ["album"] = "【专辑】全自动完成整个专辑",
        ["cook"] = "自动烹饪",
        [Salvage] = "自动分解圣遗物",
    };
}
