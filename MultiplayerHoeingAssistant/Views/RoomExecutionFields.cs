namespace MultiplayerHoeingAssistant.Views;

internal static class RoomExecutionFields
{
    internal sealed record Item(string Key, string Label, string Hint, string Page, string Card,
        string? Feature = null, bool Host = false, string? Copy = null, bool Global = false, bool Group = false);

    private const string Basic = "基础设置";
    private const string Routes = "组队与线路";
    private const string Sync = "联机同步";
    private const string Battle = "战斗设置";
    private const string Pickup = "拾取与吃药";
    private const string Teleport = "传送与识别";
    private const string Server = "服务器";
    internal static readonly string[] Pages = [Basic, Routes, Sync, Battle, Pickup, Teleport, Server];

    private const string CombatCopy = "通用战斗设置";
    private const string SkillCopy = "角色和技能设置";
    private const string ServerCopy = "原任务服务器地址";

    private const string BattleChecks = "战斗判断";
    private const string Guardian = "战斗盾奶位与自动释放技能";
    private const string Characters = "角色专属设置";
    private const string Medicine = "自动吃药";
    private const string Food = "按周期吃食物";

    // 展开项使用主开关的 BGI 字段名。相同的显示标题也按 Key 区分。
    private const string Detect = "检测战斗结束";
    private const string Seek = "旋转寻敌";
    private const string Return = "战斗中回点";
    private const string AutoSkills = "自动战斗技能";
    private const string TakeMedicine = "战斗中自动吃药";

    // 传三和罐子按实际返回的字段取交集。无绑定组时，个人设置也可包含组级字段。
    internal static readonly Item[] All =
    [
        new("角色", "联机角色", "房主创建房间，成员加入房间。", Basic, "玩家资料"),
        new("账户名称", "账户名称", "区分本机的锄地记录，单账户可用默认值。", Basic, "玩家资料"),
        new("玩家名称", "玩家名称", "使用游戏内昵称，方便房主识别成员。", Basic, "玩家资料"),
        new("玩家 UID", "玩家 UID", "用于加入世界及多世界轮换。", Basic, "玩家资料"),
        new("仅组队", "仅组队，不跟跑", "照常组队和换世界，跳过自己的跑线任务。", Basic, "玩家资料"),
        new("联机队伍", "联机队伍名称", "开锄前切换队伍，留空沿用当前队伍。", Basic, "队伍与角色"),
        new("联机起始角色", "联机起始角色", "切队后让该角色出场，留空不切换。", Basic, "队伍与角色"),
        new("地图追踪配置", "地图追踪行走配置", "关闭时使用 BGI 的地图追踪条件配置。", Basic, "配置组开关", Copy: CombatCopy, Group: true),
        new("组级战斗", "战斗配置", "开启行走配置后，可使用本组战斗参数。", Basic, "配置组开关", Copy: CombatCopy, Group: true),

        new("期望人数", "期望人数", "助手已指定参与名单时，以名单人数为准。", Routes, "组队与轮换", Host: true),
        new("组队超时（秒）", "组队超时（秒）", "房主最多等待成员组队的时间。", Routes, "组队与轮换", Host: true),
        new("组队超时动作", "组队超时动作", "等待超时后结束任务，或按现有人数开始。", Routes, "组队与轮换", Host: true),
        new("轮数", "多世界轮数", "本次最多执行几个世界，未到场的成员会跳过。", Routes, "组队与轮换", Host: true),
        new("多世界", "多世界连续锄地", "按顺序轮流进入其他成员的世界。", Routes, "组队与轮换", Host: true),
        new("锄地守护", "锄地守护模式", "掉线或未完成时，按冷却记录自动重开一次。", Routes, "组队与轮换", Host: true),
        new("未执行线路阈值", "未执行线路阈值（条）", "未执行线路达到这个数量时触发守护。", Routes, "组队与轮换", Host: true),
        new("白名单顺序", "白名单及轮换顺序", "勾选允许入房的成员，上下调整轮换顺序。全部取消则不限制入房。", Routes, "组队与轮换", Host: true),
        new("执行线路", "执行线路", "从房主执行端已有的线路中选择，沿用原线路模式。", Routes, "执行线路", Host: true),
        new("起始线路", "起始线路（0 按冷却记录过滤）", "填 0 按冷却记录筛选，填正数从指定序号开始。", Routes, "执行线路", Host: true),
        new("线路过滤关键词", "过滤关键词", "跳过文件名含任一关键词的线路，多个词用逗号分隔。", Routes, "执行线路", Host: true),
        new("线路重试关键词", "重试关键词", "命中时若有人复苏，全队回血后重跑本段一次。", Routes, "执行线路", Host: true),
        new("自动更新线路", "自动下载线路整包", "允许更新整包。关闭后成员也不能自行更新本批线路。", Routes, "执行线路", Host: true),
        new("落后追赶段数", "落后追赶段数", "落后指定段数时开始追赶，可选 1～3 段。", Routes, "执行线路", Host: true),
        new("调试模式（跳过线路一致性校验）", "跳过线路一致性验证", "仅供调试。打开后可能出现成员线路不一致。", Routes, "执行线路", Host: true),

        new("集合点距离", "集合点最小距离", "自动生成的集合点与战斗点之间的最小距离。", Sync, "集合点与战斗", Host: true),
        new("联机战斗超时（秒）", "战斗超时（秒）", "单次战斗最多等待多久，全员统一使用。", Sync, "集合点与战斗", Host: true),
        new("快速抢报", "快速同步点抢报", "允许符合条件的同步点提前上报到达。", Sync, "集合点与战斗", Host: true),
        new("抢报距离（米）", "路径抢报距离（米）", "离目标还有这段距离时，提前上报到达。", Sync, "集合点与战斗", Host: true),
        new("传送抢报延迟（毫秒）", "传送抢报延迟（毫秒）", "快速拖动传送进入加载画面后，等待多久上报。", Sync, "集合点与战斗", Host: true),
        new("共享战斗结束", "共享战斗结束", "达到指定比例的参战者结束战斗后，全员一起结束。", Sync, "集合点与战斗", Host: true),
        // BGI 读写 0～1，界面显示 0～100%。
        new("结束比例", "战斗结束人数比例（%）", "例如 4 人参战时，50% 表示 2 人即可。", Sync, "集合点与战斗", Host: true),
        new("万叶聚物", "万叶聚物同步", "战后由万叶聚拢掉落物，其他成员靠近后一起出发。", Sync, "万叶聚物", Host: true),
        new("聚物后停留（秒）", "聚物后停留（秒）", "聚物完成后额外留给队伍拾取的时间。", Sync, "万叶聚物", Host: true),
        new("聚物总超时（秒）", "聚物同步总超时（秒）", "整次聚物同步的等待上限，应大于技能等待时间。", Sync, "万叶聚物", Host: true),
        new("技能等待（秒）", "E 技能等待上限（秒）", "最多等多久让万叶的元素战技冷却。", Sync, "万叶聚物", Host: true),
        new("万叶精接近步数", "拾取前精接近步数", "非万叶玩家拾取前向聚物点靠近的最大步数。", Sync, "万叶聚物", Host: true),
        new("经验停止", "基于经验判断停止锄地", "连续战斗未获经验，满足上限判定后提前结束。", Sync, "停止条件", Host: true),
        new("检测全部经验", "检测所有经验", "开启后小怪经验也计入，关闭时只看精英经验。", Sync, "停止条件", Host: true),
        new("拾取停止", "基于采集拾取判断停止锄地", "跟跑者连续两个万叶采集点都无收获时，提前结束当前世界。", Sync, "停止条件", Host: true),

        new("固定联机策略", "固定使用联机战斗策略", "优先使用联机战斗策略文件。文件缺失时按原策略回退。", Battle, "战斗策略", Copy: CombatCopy),
        new("战斗策略", "选择战斗策略", "从该成员已有策略中选择，固定策略优先。", Battle, "战斗策略", Copy: CombatCopy, Group: true),
        new("技能 CD 调度", "按技能 CD 优化出招", "按技能冷却跳过出招。可填角色名或角色名加秒数，例如 白术;钟离,12。",
            Battle, "战斗策略", Copy: SkillCopy, Group: true),

        new(Detect, "自动检测战斗结束", "检测敌人是否已清空，结束本人的战斗流程。", Battle, BattleChecks, Copy: CombatCopy, Group: true),
        new("快速检查战斗结束", "更快检查结束战斗", "在一轮出招结束前也能检查战斗是否结束。", Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("快速检查参数", "快速检查参数", "填秒数或角色名，用分号隔开，例如 5;钟离。", Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("快速连续检查模式", "快速连续检查模式", "连续检查战斗是否已结束，减少等待。", Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("开战后暂不判定结束（毫秒）", "开战后暂不判定结束（毫秒）", "开战后暂时不判定结束，避免漏怪。",
            Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("检查战斗结束的延时（秒）", "检查战斗结束的延时（秒）", "一轮出招后多久检查，也可为角色单独填写，例如 1.5;钟离,1.0。",
            Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("派蒙检查模式", "派蒙检查模式", "通过派蒙头像判断状态，关闭后使用默认检测。", Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("默认检查延时（秒）", "默认检查延时（秒）", "触发检测后多久检查屏幕色块。", Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("快速检查延时（秒）", "派蒙检查延时（秒）", "触发检测后多久检查派蒙头像。", Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("派蒙模式二次检查", "派蒙模式二次检查", "再次确认派蒙头像，减少误判。", Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),
        new("二次检查间隔（毫秒）", "二次检查间隔（毫秒）", "两次派蒙头像检查之间的等待时间。", Battle, BattleChecks, Detect, Copy: CombatCopy, Group: true),

        new(Seek, "旋转寻敌", "判断附近是否有敌人，必要时旋转视角寻找。", Battle, BattleChecks, Copy: CombatCopy, Group: true),
        new("旋转寻敌系数", "旋转速度", "调整寻敌时单次旋转幅度，范围 1～13。", Battle, BattleChecks, Seek, Copy: CombatCopy, Group: true),
        new("旋转寻敌的 Q 前检测", "Q 前检测", "释放元素爆发前再次检查战斗是否结束。", Battle, BattleChecks, Seek, Copy: CombatCopy, Group: true),
        new("尝试面敌", "尝试面敌", "开战时尝试转向敌人。", Battle, BattleChecks, Seek, Copy: CombatCopy, Group: true),
        new("索敌距离", "单次接近敌人行走时间（毫秒）", "每次向目标敌人移动多久。", Battle, BattleChecks, Seek, Copy: CombatCopy, Group: true),
        new("不等待旋转结束", "不等待旋转结束", "发出旋转操作后直接继续判断。", Battle, BattleChecks, Seek, Copy: CombatCopy, Group: true),

        new(Return, "战斗中回点", "离开战斗开始点太远时，自动走回。", Battle, BattleChecks, Copy: CombatCopy, Group: true),
        new("回点间隔（毫秒）", "检测间隔（毫秒）", "每隔多久检查一次位置。", Battle, BattleChecks, Return, Copy: CombatCopy, Group: true),
        new("回点触发距离（米）", "触发距离", "距开战点达到该距离时开始回点。", Battle, BattleChecks, Return, Copy: CombatCopy, Group: true),
        new("回点停止距离（米）", "停止距离", "回到开战点这个距离内就停止移动。", Battle, BattleChecks, Return, Copy: CombatCopy, Group: true),
        new("定时回点", "按时间间隔回点", "持续找不到敌人时回点，需要启用旋转寻敌。", Battle, BattleChecks, Return, Copy: CombatCopy, Group: true),
        new("定时回点间隔（秒）", "时间间隔（秒）", "连续多少秒没找到敌人就回点。", Battle, BattleChecks, Return, Copy: CombatCopy, Group: true),
        new("回点异常坐标阈值", "回点异常坐标阈值", "回点时，偏差超过此值就重新识别坐标。", Battle, "万叶回点识别", Copy: SkillCopy),
        new("回点重识别次数", "回点重识别次数", "坐标异常时重新定位的重试次数。", Battle, "万叶回点识别", Copy: SkillCopy),
        new("零坐标重试窗口（毫秒）", "零坐标重试窗口（毫秒）", "定位结果为 (0,0) 时允许重试的时长。", Battle, "万叶回点识别", Copy: SkillCopy),

        new("战斗盾奶位", "战斗盾奶位", "选择战斗中优先放盾或治疗的队伍位置。", Battle, Guardian, Copy: SkillCopy, Group: true),
        new("长按 E 技能", "长按 E 技能", "盾奶位释放元素战技时使用长按。", Battle, Guardian, Copy: SkillCopy, Group: true),
        new("禁用盾奶位战斗策略", "禁用盾奶位战斗策略", "跳过盾奶位自己的常规战斗出招。", Battle, Guardian, Copy: SkillCopy, Group: true),
        new("自动释放 Q", "自动释放 Q", "允许盾奶位自动施放元素爆发。", Battle, Guardian, Copy: SkillCopy, Group: true),
        new(AutoSkills, "自动释放 E / Q", "按指定队伍顺序使用元素战技和元素爆发。", Battle, Guardian, Copy: SkillCopy, Group: true),
        new("Q 释放的序号顺序", "Q 释放的序号顺序", "用逗号分隔队伍编号。未列出的角色跳过自动 E / Q，编号后加 C 也跳过战斗策略。",
            Battle, Guardian, AutoSkills, Copy: SkillCopy, Group: true),
        new("自动 Q 过程中的技能设置", "自动 Q 过程中的技能设置", "先放 E 的队伍编号，用逗号分隔。H 长按，F 优先，A 接普攻，A(800) 表示普攻 800 毫秒。",
            Battle, Guardian, AutoSkills, Copy: SkillCopy, Group: true),

        new("玛薇卡摩托状态检测", "玛薇卡摩托状态检测", "根据摩托状态决定上车或下车。", Battle, Characters, Copy: SkillCopy, Group: true),
        new("阿蕾奇诺红血才放 Q", "阿蕾奇诺红血才放 Q", "限制阿蕾奇诺只在红血时释放元素爆发。", Battle, Characters, Copy: SkillCopy, Group: true),
        new("艾梅莉埃文本策略仅放一次 E", "艾梅莉埃文本策略仅放一次 E", "限制文本策略中的元素战技只释放一次。", Battle, Characters, Copy: SkillCopy, Group: true),
        new("阿蕾奇诺普攻自动 EQ", "阿蕾奇诺普攻自动 EQ", "普攻时根据生命之契和血量自动使用技能。", Battle, Characters, Copy: SkillCopy, Group: true),
        new("生命之契判断阈值", "生命之契判断阈值", "调节普攻自动使用技能时的契空判断，范围 0～220。", Battle, Characters, Copy: SkillCopy, Group: true),
        new("恰斯卡弹槽识别阈值", "恰斯卡弹槽识别阈值", "低于这个相似度的弹槽识别结果不采用，范围 0～1。", Battle, Characters, Copy: SkillCopy, Group: true),
        new("恰斯卡序列槽数量", "恰斯卡序列槽数量", "用于比对的近期弹槽记录数量，范围 1～5。", Battle, Characters, Copy: SkillCopy, Group: true),

        new("删除战后等待", "删除战后等待", "缩短战后等待，可能减少拾取掉落物的时间。", Battle, "战后等待与拾取", Host: true, Group: true),
        new("简易等待（毫秒）", "简易等待时间（毫秒）", "设置简易策略节点结束后的等待时长。", Battle, "战后等待与拾取", Host: true, Group: true),
        new("游泳检测", "战斗中游泳检测", "战斗中检测到游泳时尝试回点，失败则去神像。", Battle, "战后等待与拾取", Host: true, Group: true),
        new("战后光柱拾取", "战后扫描掉落物光柱", "无万叶时，战后旋转视角寻找光柱并靠近。", Battle, "战后等待与拾取", Host: true, Group: true),
        new("光柱拾取（秒）", "扫描光柱时长（秒）", "寻找掉落物光柱的最长时间，0 表示不扫描。", Battle, "战后等待与拾取", Host: true, Group: true),

        new("拾取方式", "拾取模式", "控制该成员沿途拾取哪些物品。", Pickup, "锄地拾取", Copy: Pickup),
        new("查找 F 间隔（毫秒）", "识别间隔（毫秒）", "两次检测 F 图标的间隔，建议 10～200 毫秒。", Pickup, "锄地拾取", Copy: Pickup),
        new("拾取延迟（毫秒）", "拾取后延时（毫秒）", "连续拾取同类物品有问题时，可适当调大。", Pickup, "锄地拾取", Copy: Pickup),
        new("滚动延迟（毫秒）", "滚动后延时（毫秒）", "列表滚动后再等待片刻，减少误拾。", Pickup, "锄地拾取", Copy: Pickup),
        new("滚动周期（毫秒）", "单次滚动周期（毫秒）", "上下滚动不完整时，可适当延长周期。", Pickup, "锄地拾取", Copy: Pickup),
        new("自动吃药", "地图追踪自动吃药", "移动中低血量或复活时尝试使用便携营养袋。", Pickup, Medicine, Copy: Pickup, Group: true),
        new(TakeMedicine, "战斗中自动吃药", "战斗期间检测血量并使用便携营养袋。", Pickup, Medicine, Copy: Pickup, Group: true),
        new("检测间隔（毫秒）", "检测间隔（毫秒）", "战斗中每隔多久检查血量。", Pickup, Medicine, TakeMedicine, Copy: Pickup, Group: true),
        new("吃药间隔（毫秒）", "吃药间隔（毫秒）", "两次使用食物的最小间隔。", Pickup, Medicine, TakeMedicine, Copy: Pickup, Group: true),
        new("单次吃药上限", "单次吃药上限", "单次回复最多允许吃几次。", Pickup, Medicine, TakeMedicine, Copy: Pickup, Group: true),
        new("战后检测吃药回血", "战后检测吃药回血", "战斗结束后再次检查是否需要回血。", Pickup, Medicine, TakeMedicine, Copy: Pickup, Group: true),
        new("战后仅通过技能回血", "战后仅通过技能回血", "战后只使用技能恢复血量。", Pickup, Medicine, TakeMedicine, Copy: Pickup, Group: true),
        .. Enumerable.Range(1, 4).SelectMany(i => new Item[]
        {
            new($"食物{i}槽位", $"食物 {i} · 槽位", "对应背包食物页前 4 格，先将目标食物加星置顶。", Pickup, Food, Copy: Pickup),
            new($"食物{i}周期", $"食物 {i} · 周期（秒）", "填 0 关闭周期使用，线路关键词仍可触发。", Pickup, Food, Copy: Pickup),
            new($"食物{i}线路关键词", $"食物 {i} · 线路关键词", "多个词用逗号分隔。命中任一词时，到达该线路的传送点就使用。", Pickup, Food, Copy: Pickup)
        }),

        new("传送", "传送模式", "联机锄地建议全员用茶包版快速拖动，允许手动切换。", Teleport, "大地图传送", Global: true),
        new("鼠标移动间隔（毫秒）", "鼠标移动间隔（毫秒）", "数值越小，鼠标拖动越快。范围 2～100 毫秒。", Teleport, "大地图传送", Global: true),
        new("传送整体识别延时", "传送整体识别延时", "0 为自动适配，识别不稳定时可调高到 1～5。", Teleport, "大地图传送", Global: true),
        new("地图匹配", "地图匹配方式", "影响地图追踪，BGI 原页面提示重启后生效。", Teleport, "地图识别", Global: true),
        new("新版物理边界算法", "新版物理边界算法", "切换小地图朝向识别算法，线路指定值优先。", Teleport, "地图识别", Global: true),
        new("低置信度时灰度回退", "低置信度时灰度回退", "朝向识别把握不足时尝试使用灰度算法。", Teleport, "地图识别", Global: true),

        new("联机服务器地址", "联机服务器地址", "建房、查房时使用。留空沿用默认服务器。", Server, "任务服务器", Copy: ServerCopy),
        new("线路下载地址", "线路下载地址", "用于下载线路，留空根据锄地服务器推导。", Server, "任务服务器", Host: true, Copy: ServerCopy),
        new("助手房间服务器", "助手房间统一地址", "覆盖本机所有助手房间的连接地址。", Server, "统一服务器地址", Global: true),
        new("锄地任务服务器", "锄地任务统一地址", "覆盖本机所有锄地任务的服务器地址。", Server, "统一服务器地址", Global: true),
        new("线路下载服务器", "线路下载统一地址", "覆盖本机所有配置组的线路下载地址。", Server, "统一服务器地址", Global: true)
    ];

    internal static readonly Item[] Purchase =
    [
        new("联机队伍", "联机队伍名称", "采集前切换队伍，留空沿用当前队伍。", Basic, "队伍与角色"),
        new("联机起始角色", "联机起始角色", "切队后让该角色出场，留空不切换。", Basic, "队伍与角色"),
        new("主号先跑路线", "主号先跑路线", "选择主号集合后先跑的路线。", Routes, "执行线路"),
        new("普通额外路线", "普通额外路线", "回到单人世界后加跑普通额外路线。", Routes, "执行线路"),
        new("至冬罐罐路线", "至冬罐罐路线", "回到单人世界后加跑至冬罐罐路线。", Routes, "执行线路"),
        new("拾取匹配阈值", "拾取匹配阈值", "拾取目标的最低匹配分数，范围 0.50～1.00，最多两位小数。", Pickup, "团购拾取", Copy: Pickup),
        new("空扫等待（毫秒）", "空扫等待（毫秒）", "未发现目标时，下一次扫描前等待 16～1000 毫秒。", Pickup, "团购拾取", Copy: Pickup),
        new("按 F 后等待（毫秒）", "按 F 后等待（毫秒）", "按 F 拾取后等待 60～2000 毫秒。", Pickup, "团购拾取", Copy: Pickup)
    ];

    internal static string? DisabledReason(string key, IReadOnlyDictionary<string, string> values)
    {
        bool Off(string field) => values.GetValueOrDefault(field) == "关闭";

        return key switch
        {
            "轮数" when Off("多世界") => "先开启多世界连续锄地。",
            "未执行线路阈值" when Off("锄地守护") => "先开启锄地守护模式。",
            "抢报距离（米）" or "传送抢报延迟（毫秒）" when Off("快速抢报") => "先开启快速同步点抢报。",
            "结束比例" when Off("共享战斗结束") => "先开启共享战斗结束。",
            "聚物后停留（秒）" or "聚物总超时（秒）" or "技能等待（秒）" or "万叶精接近步数"
                when Off("万叶聚物") => "先开启万叶聚物同步。",
            "检测全部经验" when Off("经验停止") => "先开启基于经验判断停止锄地。",

            "战斗策略" when values.GetValueOrDefault("固定联机策略") == "开启" => "关闭固定联机策略后可选择战斗策略。",
            "快速检查参数" when Off("快速检查战斗结束") => "先开启更快检查。",
            "开战后暂不判定结束（毫秒）" when Off("快速连续检查模式") => "快速连续检查开启后生效。",
            "检查战斗结束的延时（秒）" when values.GetValueOrDefault("快速连续检查模式") == "开启" => "关闭快速连续检查后生效。",
            "默认检查延时（秒）" when values.GetValueOrDefault("派蒙检查模式") == "开启" => "关闭派蒙模式后生效。",
            "快速检查延时（秒）" or "派蒙模式二次检查" or "二次检查间隔（毫秒）" when Off("派蒙检查模式") => "开启派蒙模式后生效。",
            "二次检查间隔（毫秒）" when Off("派蒙模式二次检查") => "开启二次检查后生效。",

            "旋转寻敌系数" or "旋转寻敌的 Q 前检测" or "尝试面敌" or "索敌距离" or "不等待旋转结束" or "定时回点" or "定时回点间隔（秒）"
                when Off(Seek) => "先开启旋转寻敌。",
            "回点间隔（毫秒）" or "回点触发距离（米）" or "回点停止距离（米）" or "定时回点" or "定时回点间隔（秒）"
                when Off(Return) => "先开启战斗中回点。",
            "定时回点间隔（秒）" when Off("定时回点") => "先开启按时间间隔回点。",
            "长按 E 技能" or "禁用盾奶位战斗策略" when values.GetValueOrDefault("战斗盾奶位") is "" or "不指定" => "先选择盾奶位。",
            "Q 释放的序号顺序" or "自动 Q 过程中的技能设置" when Off(AutoSkills) => "开启自动释放 E / Q 后生效。",
            "生命之契判断阈值" when Off("阿蕾奇诺普攻自动 EQ") => "先开启阿蕾奇诺普攻自动 EQ。",
            "光柱拾取（秒）" when Off("战后光柱拾取") => "先开启战后扫描掉落物光柱。",

            "查找 F 间隔（毫秒）" or "拾取延迟（毫秒）" or "滚动延迟（毫秒）" or "滚动周期（毫秒）"
                when values.GetValueOrDefault("拾取方式") is "BGI原版拾取" or "BGI 原版拾取" or "不拾取" => "选择模板匹配拾取后生效。",
            "检测间隔（毫秒）" or "吃药间隔（毫秒）" or "单次吃药上限" or "战后检测吃药回血" or "战后仅通过技能回血"
                when Off(TakeMedicine) => "开启战斗中自动吃药后生效。",
            "战后仅通过技能回血" when Off("战后检测吃药回血") => "先开启战后检测吃药回血。",
            "鼠标移动间隔（毫秒）" or "传送整体识别延时"
                when values.GetValueOrDefault("传送") is "公版" or "公版传送" => "切换为快速拖动后生效。",
            _ => null
        };
    }
}
