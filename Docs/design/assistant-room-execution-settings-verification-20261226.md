# 房间执行设置中心 · 验证方案与验收用例

2026-12-26 ｜ 对应[技术与实施方案](assistant-room-execution-settings-20261226.md) ｜ 基线 `010815097` ｜ 以下为验收用例，不是已通过记录

自动化入口：[BGI 任务、文件与管道](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoHoeingTests/RoomExecutionSettingsTests.cs)、[助手窗口](../../Test/MultiplayerHoeingAssistant.UnitTest/ServiceTests/RoomExecutionWindowTests.cs)、[服务端规则及并发](../../BgiCoordinatorServer.Tests/RoomExecutionRulesTests.cs)、[网关定向回执](../../Test/MultiplayerHoeingAssistant.LogRoom.IntegrationTest/RemoteLogRoomTests.ExecutionSettings.cs)。管道用独占名称连接实际助手客户端和 BGI 会话；网关测试用实际网关与三条连接，目标业务回复为替身，不代表四人实机验收。旧 `MultiWorldConfigLockingBugTests` 的四个探索用例在基线按旧行为模拟失败。现保留原断言，将模拟输入交给[首轮快照和轮换校验](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.WorldPlan.cs)，直接核对返回值、拒绝和日志。真实多世界连接与游戏内换房仍以独立用例为准。H16 原基线仅确认读写、同步和日志。现由[服务端阻塞者核对](../../BgiCoordinatorServer.Tests/WorldPlanSyncReplayTests.cs)与[客户端严格等待](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoHoeingTests/HoeingConnectionRecoveryBoundaryTests.cs)分别验证。测试压缩基础预算为 600 毫秒：匹配时 850 毫秒后仍能收到放行，不匹配、旧服务端或 0 秒则按原预算超时。另验证单次加时不续期、停止优先及异常状态清除。

## 1. 完成条件

一个新成员只需连接自己的 BGI、加入房间，不需要单独确认配置代管授权。房管可以从房间内识别目标、选择配置、补齐必要项目、核实保存结果并查看本次实际采用值。全程无需新人到各个 BGI 页面找参数。执行端原页面仍可修改同一对象，双端相互刷新。切换账号、房间或任务后，其他对象保持原样。

每次验收要区分以下证据。

| 层次 | 检查方式 | 能证明的内容 |
|---|---|---|
| 编辑 | 操作真实界面，检查控件、选项来源、差异预览和保存目标 | 用户能选对设置和对象 |
| 持久化 | 目标端重新读取原组、原任务、全局、房间覆盖或服务端记录，重启后再读 | 指定位置确实保存，其他值未变 |
| 通信 | 对照原操作号、目标实例、版本、分项回执及两端回显 | 目标收到并认可了哪一版，未知是否被正确显示 |
| 执行 | 从真实入口启动隔离任务，观察选路、组队、战斗、拾取或服务端决策实际使用的入参及结果 | 设置进入了对应分支。只看上传内容或任务开始日志不够 |
| 游戏效果 | 仅在具备授权的真实环境和相应证据时单列 | 游戏内是否达到预期。隔离替身、编译、界面截图无法证明这一项 |

## 2. 隔离环境和测试数据

- 按实施阶段只运行受影响的项目和依赖。记录分支、提交、相关未提交差异和测试版本。使用 [validate_command.py](../../tools/mistletoe/validate_command.py) 和 `{artifacts}`。多命令共用一次 `IsolatedSession` 与 `guard.temporary_output()`，复用编译产物及 NuGet 缓存。构建前复核 [BGI](../../BetterGenshinImpact/BetterGenshinImpact.csproj) 和 [助手](../../MultiplayerHoeingAssistant/MultiplayerHoeingAssistant.csproj) 的复制目标，受控构建使用 `DeployToBgiTools=false`。不部署到在用目录。
- 使用专属临时用户数据根、独立房间登记文件、独立通信端点、隔离协调服务器和合成身份。确认测试进程解析的绝对路径与实际写入根。禁止读取真实账号作为测试夹具、复制真实 User、对在用 BGI 发命令、修改订阅脚本或连接生产房间。原入口对照在相同的合成输入上运行。
- **甲服**设锄地房 A、锄地房 B、团购房 C、罐子房 D。**乙服**建与 A 同号的独立房。A、B 让同一执行端复用配置组 G，并另设同名但内容不同的其他实例。组 G 内含两个同名锄地任务、未选任务、未知扩展字段。另备缺旧任务 ID、禁用任务、无组、组级战斗关闭、启用及只读文件样例。
- **成员**用甲、乙、丙、丁四个测试执行端，另备一台监控端。甲有管理权，乙是新人，丙有不同策略和角色，丁可离线或仅提供世界。增加同 UID 新旧实例和同 UID 监控连接。团购另加一名主号，必要时扩大小号池。罐子分别构造单人、多人和待机世界主。两个目标的资源选项刻意不同，监控端只放一份目标没有的策略。
- **观测**以原始文件差异、对象重新加载、实际执行入参、服务端决定和调用计数相互核对。未触及的文件按字节比较，被修改文件按允许变化的字段及必要版本元数据比较，保留未知字段。记录开始前的任务计数、运行身份、队列、进度、完成动作、日额度、授权和在线登记。纯配置操作后的业务计数应不变。
- 每组分层执行。先跑字段、解析和持久化测试，再用真实网关、助手与 BGI 通信入口做进程间验证，最后操作真实桌面窗口。可替换游戏画面和输入输出边界，不能以直接调用解析函数代替完整启动。覆盖执行端本机、监控端未连接和已连接三态，包含从已连接切到另一台及断线回连。已接入的网页或本机管道路径也要做同权限对照。

## 3. 测试入口

这些是基线中已有的相邻测试，可复用其夹具并按用例补充断言。新增能力应有针对性的行为用例。原通过结果不作为新功能通过证明。

| 工程 | 优先复用的测试源码 | 新增覆盖重点 |
|---|---|---|
| [BGI 单测](../../Test/BetterGenshinImpact.UnitTest/BetterGenshinImpact.UnitTest.csproj) | [多世界锁定](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoHoeingTests/MultiWorldConfigLockingBugTests.cs)、[仅提供世界](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoHoeingTests/HostWorldClientTests.cs)、[万叶接近](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoPathingTests/KazuhaPickupApproachTests.cs)、[统一地址](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoHoeingTests/OnlineServerConfigTests.cs) | 三层原配置、房间覆盖、运行快照、同名任务定位、实际寻路和战斗参数 |
| BGI 团购和罐子 | [团购原生任务](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/ArtifactsGroupPurchasingTests.cs)、[团购组执行](../../Test/BetterGenshinImpact.UnitTest/ServiceTests/PurchaseGroupExecutionTests.cs)、[罐子派工](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoHoeingTests/PotRoomTests.cs)、[空采入口](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoPathingTests/PotPickupStopEntryTests.cs) | 八项读写、短线交接、额外线路、无组执行、无许可不采集 |
| [助手单测](../../Test/MultiplayerHoeingAssistant.UnitTest/MultiplayerHoeingAssistant.UnitTest.csproj) | [档案](../../Test/MultiplayerHoeingAssistant.UnitTest/AssistantRoomProfileTests.cs)、[远程编辑](../../Test/MultiplayerHoeingAssistant.UnitTest/ServiceTests/RemoteConfigEditingTests.cs)、[团购绑定](../../Test/MultiplayerHoeingAssistant.UnitTest/ArtifactsPurchaseBindingTests.cs)、[罐子编辑器](../../Test/MultiplayerHoeingAssistant.UnitTest/ServiceTests/PotRoomTests.cs)、[房间切换](../../Test/MultiplayerHoeingAssistant.UnitTest/ServiceTests/MemberBindingRoomSwitchTests.cs) | 目标读取、三态交互、单项和批量保存、切换目标、重连对账 |
| [协调服务器测试](../../BgiCoordinatorServer.Tests/BgiCoordinatorServer.Tests.csproj) | [实例路由](../../BgiCoordinatorServer.Tests/RemoteCommandInstanceRoutingTests.cs)、[配置回执](../../BgiCoordinatorServer.Tests/RemoteConfigReplyRoutingTests.cs)、[团购](../../BgiCoordinatorServer.Tests/ArtifactsGroupPurchaseIntegrationTests.cs)、[罐子](../../BgiCoordinatorServer.Tests/PotRoomGatewayTests.cs)、[切房](../../BgiCoordinatorServer.Tests/ControlRoomSwitchTests.cs) | 权限、定向交付、版本发布、重建隔离、旧端兼容及现有调度不变 |

## 4. 用例矩阵

以下编号与技术方案 S0～S6 对应。带多个输入的用例逐个执行，必须分别保留失败和未验证项。涉及写入的正向用例同时核对未选目标、重启后读回及下一次执行实际采用值。涉及拒绝的用例要断言没有落盘、没有新增任务，不能只检查错误文案。

### 4.1 基线和身份

| 编号 | 操作及输入 | 验收断言 |
|---|---|---|
| V01 | 比较 BGI、服务器 `RoomConfig` 属性、首次上传赋值、首轮接收、多世界两条路径、服务端和执行器读取。按 H01～H18 为每个字段登记读、写、传递、消费、取值范围和角色 | 基线 50 个属性、48 个显式赋值，当前 52 个属性、50 个显式赋值，H17 只读，H18 区分兼容行为。可调项分别改变值后验证实际决策。H16 不能仅凭日志通过。模型或消费新增未登记项时测试报出字段名 |
| V02 | 使用相同样例分别从旧 BGI 单机、原组、助手一键锄地、普通团购、罐子及原远程编辑入口执行。新能力关闭、开启但无覆盖各跑一次 | 原有任务选择、原值回退、启停、文件和结果一致。记录基线差异。不因新功能要求旧任务连接助手或新服务器 |
| V03 | 基线中令本机集合点距离 30、房主 10，精接近步数分别 6 和 2，旧回血开关相同但三态不同。构造能区分两距离的自动点、超过两步才能接近的目标和低血非传送点 | 记录当前消费值、生成的点及动作次数。保留原差异作为修复对照；修正后按 V10 复测，不把所有路线都假定为自动点 |
| V04 | 本机打开 A、监控未连接、连接乙、从乙切到丙、断开。查询策略、线路、角色、组、绑定和任务。让乙的读取晚于丙返回 | 选项属于实际目标，不混入监控机或上个目标资源。断线后标历史或未知，不能写个人设置。只读查看没有切房、自动绑定、生成默认组或上线副作用 |
| V05 | 甲编辑乙、乙自改、同房丙代改、非成员请求、预览后离房、移除成员、世界主轮换，分别测试个人、全局和资源权限 | 现有远程配置权限内可直接编辑，目标端无额外授权弹窗和开关。写入后由目标端读回。非成员、过期连接或错误实例被拒绝。世界主不因此取得房屋管理权限。不泄露秘密、策略正文或其他人的路径 |
| V06 | 同 UID 执行端和监控端并存、替换执行实例、同号跨服、同号删房重建、切换房型、同房不同档案。旧请求和旧回执延迟到达 | 写入只去原授权目标。过期身份不可复用。新目标不显示旧成功状态，不继承已删除房间的个人覆盖或授权。跨房查看不切执行房 |

### 4.2 双向编辑和执行参数

| 编号 | 操作及输入 | 验收断言 |
|---|---|---|
| V07 | 分别从 BGI 和房间编辑同一独立任务、组级策略、全局默认，另测无组个人值和旧覆盖解除 | 两端读回同一原值。房主改为 45 秒后下次同步采用 45 秒。旧值仍有效时提示并可明确解除。空值、0、关闭、继承不混淆。每次保存仅一次有效写入 |
| V08 | 同组两个同名任务只改第二项，再在预览后重排、删除、禁用或重绑。另测 A、B 共用 G 和旧无 ID 组 | 只有被选任务变化。身份不明确或修订变化须重新预览。共用 G 时明示影响，直接修改原 G，不另建覆盖。未知字段、未选任务、顺序、启动项和其他面板草稿保留 |
| V09 | BGI 未保存草稿和远程写并发，模拟保存延迟、拒绝写入、文件占用、版本变化、原结果丢失、重复请求、重复通知和进程重启 | 无静默覆盖或半份文件。失败不显示成功；已保存未确认时按原号核对。重复消息不会再写、再加任务或引发回写循环。旧值恢复不覆盖较新的人工修改 |
| V10 | 重放 V03。追加手工同步点、既有重跑清单、低血量任意点/仅传送/不回复、旧端布尔兼容、战后光柱 0 秒和非零、战后等待与游泳开关 | 自动点用 10，非万叶精接近上限为 2；手工点、重跑规则不变。三态分别验证传送与非传送实际判断。不能表达的三态明确告知。拾取和等待按实际执行来源读取，退出后全局与下一任务无残留 |
| V11 | 甲帮乙切换固定联机策略、指定策略、自动策略。组战斗开启/关闭、目标缺文件、同名不同目标文件、万叶和非万叶分别测试。联机后再启动单机 | 观察执行器选定的策略及超时。固定策略与特例显示正确，原有回退保留。联机锄地走茶包战斗。单机两套战斗路由和两套传送分发均保持基线 |
| V12 | 普通开锄、协调开锄、仅提供世界、成员迟到、换世界和重连。改白名单顺序、轮数、起始线路、路径组、重试词、线路变体。中途更换公共设置 | 核对 H01～H05、H12～H13、H17。实际人数、名单、路线包与本批一致。首任房主版本贯穿本批，新值下批生效。待机者不跟跑，不能绕过原限制。当前任务无重启、重复线路或已完成进度清零 |
| V13 | H06～H11、H14～H16、H18 分别切换开关和边界值。含抢报距离 5/30 米、延时 0/3000 毫秒、严格点、追赶 1/3 段、互等比例和稳定时间、战斗配额前后一人、万叶缺席和存在 | 合法值各端一致。越界和非法数值提示或按现有规则规范化并回显。对照到点时间、实际等待、战斗结束、跳过及重试决策。关闭后保留旧行为；无消费依据的字段列为未完成 |

### 4.3 团购与罐子

| 编号 | 操作及输入 | 验收断言 |
|---|---|---|
| V14 | P01～P04 八字段逐项往返。队伍缺省、启用组队伍、起始角色缺省与明确留空、四种首跑路线、额外路线开关全部组合、三项拾取合法上下限及超界 | 以实际切队调用、首条路线、额外路线列表和专用拾取循环入参验收。普通拾取、目标计数及派遣不会重新开启；不影响其他主号和罐子房 |
| V15 | 两名主号、三名及更多候选小号。调整四类等待、短线，模拟缺席、晚到、换人、交接、已释放重接、等待期间任务、前后置任务、主号人工停止 | 每轮一主三小。短线从各主号下一轮只采一条，保留三次交接，跳过额外段。前后置保留，原生任务不多跑，不重复发放占位或计为完成。改房间项不能代替原上线登记 |
| V16 | T01～T04 在无绑定组条件下运行单人、多人、待机房主、主号世界、小号世界、混合来源。验证上限 1/6、非法 0/7、未选来源、全为小号、重名和缺模板 | 使用固定官方线路，单人队伍和联机准备分别取值。待机房主不加载采集引擎。无效设置精准提示。采集者拾取模式与赶路值进入实际执行，原组和全局偏好不被普通房主参数覆盖 |
| V17 | 罐子准备后取消、未许可、旧许可迟到、跨游戏日、断线、连续空采、已完成未退队、下一轮切换世界。另提交改线路、跳校验、改身份等不允许的值 | 无许可不开采，取消优先。多人空采规则保持，单人不套用联机停止，空采状态不跨轮。无错扣、错退、重复采集、错误放行或绕过角色校验。未确认退队不报已释放 |

### 4.4 新人体验与其他功能保护

| 编号 | 操作及输入 | 验收断言 |
|---|---|---|
| V18 | 新人仅完成连接和入房。管理者从真实房间入口完成检查、选组、无组创建、添加缺失项、套用推荐并核对。覆盖多个候选、已禁用、资源不足、仅组队及取消预览 | 无需记忆或手填已有对象。唯一匹配能自动预选，多候选有可辨别信息。取消零写入；重复完善不重复创建。推荐项不拦截启动。各适用房型均可由管理者完成准备 |
| V19 | 在本机管道和真实隔离网关两条路径中分别写入。人为丢最后一条回执，延迟通知、乱序、断线重连、丢原会话后再查询 | 只对原目标写一次，无通道切换重发。原请求核对有明确状态。断线个人写不在重连后盲发，最新公共配置能补齐，未保存草稿不丢失 |
| V20 | M01～M10 按适用房型逐项切换，优先测角色与武器、模板名单、四组周期食物、赶路与接力、盾辅和回血、全局地址覆盖、重启策略、热键、定时、等待与完成动作 | 实际消费位置能观察新值。特定模式不生效时给出来源及原因。食物 CD、账号名、隐私项不被复制。切换配置不触发重启、热键、切房、定时或完成动作 |
| V21 | 选择全房批量修改两项，甲成功、乙离线、丙缺策略、丁并发改值。接着按角色筛选、复制指定成员、重试失败者、撤回成功项。期间一人再手工修改 | 分项结果与实际一致。成功者不重做，离线不假成功，冲突保留新值，缺资源可单独修复。未勾选项不变，撤回只改版本仍匹配的值。跨存储失败保留已确认步骤 |
| V22 | 打开真实助手和 BGI 两端窗口，在 100%、150%、200% 缩放下使用窄窗口、长组名、多人和混合值，切换目标、搜索、键盘操作、保存失败再修正 | 来源、目标、作用范围、生效时机和失败人始终可辨。关键操作可到达，不截断必要提示。连接前后反馈正确。双端不要求复制路径、手输已有名称或使用错误目标的文件选择器 |
| V23 | 新旧助手、BGI、服务器组合，每次仅一端为旧，再测全部旧语义。包含无扩展档案、老字段、多房簿导入、旧成员加入新房、旧端保存已有共享项 | 已支持功能如旧。能力不足精确到成员和字段，旧端保存不删除新值。无新记录不强制迁移，不为兼容改写原凭据、绑定或任务定义 |
| V24 | 保存或批量检查期间人工停止、重置、启动其他任务、切房、撤权。模拟任务完成、回执延迟、退出清理。随后走普通配置组、一条龙、原远程编辑和团购等待任务 | 最新人工指令保持优先。无隐式启动、重复完成动作、旧任务复活、无关成员被停或旧回执污染新状态。原有执行和记录语义不变 |
| V25 | 四成员正常局域网，两个方向各连续完成至少 30 次不同值单项保存，另做批量与断线补读。用同一观测时钟记录持有方确认、对端刷新、请求数及持续时间 | 分方向报告样本数、失败、未知、95 分位和最大值。正常成功链路目标 95 分位不超过 2 秒。失败不从总数抹去，不能用平均值代替。空闲无持续整组写回，界面仍可操作 |
| V26 | 在有新记录、有旧记录、保存中断和手工修改后分别演练关闭新增写入、切回原读取、按版本撤回原配置字段、重新开启。跑相邻旧路径 | 原任务可继续，已确认执行事实、其他房间、其他用户修改和未知扩展均保留。回退不触发运行。重新开启只读取仍有效的记录，无旧命令重放 |

### 4.5 单一弹窗专项验收

以下子项纳入 V22、V23 和 V24，第一次在 S1 验入口与切换，S2 验保存与回显，S3～S5 每接入一类设置均经过同一入口复测。使用真实桌面窗口记录打开的窗口数量、宿主关系、当前目标、可达操作及实际写入目标。

| 子项 | 操作 | 通过条件 |
|---|---|---|
| V22-a | 从管理房间主按钮、原团购、罐子和联机入口分别进入，连续双击，切分类，再选择策略、复制配置、查看差异及失败详情 | 同一宿主仅有一个执行设置弹窗。顶部切成员、左侧切分类、右侧编辑、底部提交。所有执行参数和结果在窗内完成，不再弹出第二层编辑窗口。原入口正确定位 |
| V22-b | 锄地只改乙的策略，切到拾取分类改乙一项，再切到丙、全选、筛选小号并清除搜索，返回乙 | 两项草稿仍在乙名下。丙不继承乙的输入，混合值不被猜测。隐藏分类和未选成员不产生变更。预览逐人显示字段、原值、新值和时机 |
| V22-c | 分别用关闭按钮、Esc、返回退出，尝试保留编辑、放弃、保存。模拟保存中关闭、部分成功、重复打开后旧结果才返回 | 有草稿时窗内处理，放弃零写入，保存只执行一次。已发送的请求可追查，迟到结果不覆盖新目标。重复打开无重复订阅，不产生第二次写入 |
| V22-d | 未建房、原页连接变更未保存、仅备注未保存分别进入。弹窗修改共享字段成功后，原页分别取消或保存，再重开 | 未确认身份不写入。未涉及的草稿保留。已成功设置不会被父窗口旧副本覆盖或回滚。原房间档案的保存范围清晰 |
| V23-a | 在自动未定、锄地、团购、罐子、传三（当前版本具备时）及未知类型间切换。让上一房的异步读取最后返回 | 只展示对应分类。未接入类型原有编辑和保存保持不变，不误绑锄地，不清空扩展字段，无跨房差异或写入 |
| V24-a | 保持弹窗打开时，触发原有人工停止、切换目标、撤销授权或断线重连，再尝试保存旧草稿 | 人工停止仍可到达并优先执行。旧草稿不能直接写入新上下文，窗口不冻结。重连后有明确的重新读取及核对入口 |

### 4.6 四端保存与刷新

[四端验证](../../Test/MultiplayerHoeingAssistant.LogRoom.IntegrationTest/RemoteLogRoomTests.ExecutionEndpoints.cs)与[独占管道宿主](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoHoeingTests/IsolatedSettingsPipeEndpoint.cs)使用同一次隔离构建。启用 `BGI_RUN_ISOLATED_SETTINGS=1` 后单独运行 `FourExecutorsPersistAndRefreshThroughGateway`。四个 BGI 测试进程各有独立用户根、管道和进程纪元；同一宿主中的四个助手视图模型经本机真实网关读写。用罐子房个人拾取延迟做正向和反向轮流写入，各 30 次。测量从发出保存开始到目标持久化、通知回传、窗口重新读取并显示新值为止。逐次核对版本、值与目标，最后核对其余成员未被覆盖。该结果不等同于四台物理设备、真实游戏或其他字段的性能结论。

### 4.7 传三专项

- 在原房间和监控端连接执行端后打开同一弹窗，切换主号和小号环境，核对共享设置预览、保存、回读及旧草稿保护。账号池导入、移除、指定环境沿用原入口，不随批量操作复制。
- 用 1 主 1 小、1 主 3 小、3 主 1 小分别核对派工。切换小号跟跑和仅组队，校验主号绑定、环境与游戏 UID 分离、轮换不串号、房主快照和经验停止。禁止以统一参数改线路、采集许可、人数、白名单或派工角色。
- 校验 `chuansan.execution.v1` 缺失、旧房无新规则、混合版本、重新连接、重置、停止、换组和重复回执。记录本轮版本与下一组版本，未确认的回执不算成功。

### 4.8 逐项核对边界

以下是核对入口及判定范围，不把字段存在、参数转换或版本回读视为实际游戏结果。

| 编号 | 实际入口、决策或系统约束 | 验证边界 |
|---|---|---|
| H01～H05 | [首轮和轮换](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs)组队预算、动作、名单、轮数、过滤、重试及调试；[线路包校验](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.WorldPlan.cs)先固定包，再处理更新 | 原绝对目录不下发给助手编辑，使用目标端线路名。实际游戏进房和切世界需单列 |
| H06～H08 | [寻路](../../BetterGenshinImpact/GameTask/AutoPathing/PathExecutor.cs)生成自动集合点，限制精接近步数；[聚物同步](../../BetterGenshinImpact/GameTask/AutoHoeing/Multiplayer/KazuhaCollectSyncCoordinator.cs)控制停留、总预算与技能等待 | 手工同步点、抢报和战斗超时按原分支判断，不能以自动点覆盖手工点 |
| H09～H11 | [同步点决策](../../BgiCoordinatorServer/Services/RoomOperations.SyncPoint.cs)区分正常到达、互等和异常恢复；[路线锚点](../../BgiCoordinatorServer/Services/RoomOperations.RouteAnchor.cs)单独协商 | 需区分配额、跳过和严格放行；锚点不改变普通同步点规则 |
| H12～H15 | [统一接收](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.WorldPlan.cs)对照经验停止、拾取停止、守护阈值、战后等待和回血；[战斗入口](../../BetterGenshinImpact/GameTask/AutoPathing/Handler/AutoFightHandler.cs)按实际任务设置和角色覆盖 | 原入口无三态时不推断旧布尔等价；普通锄地与罐子分别校验 |
| H16～H18 | 严格等待测试、派工身份及包校验；传送同步与追赶开关只读 | 额外等待只改截止时间，不能制造放行；模型的两个未赋值开关不是新设置 |
| M01、M06、M09 | [独立任务](../../BetterGenshinImpact/Service/ExternalInterface/RoomExecutionSettings.Write.cs)、[线路和换装](../../BetterGenshinImpact/Service/ExternalInterface/RoomExecutionSettings.Routes.cs)及原任务覆盖解析 | 不复制账号、食物冷却或其他人的换装；角色与武器按原生别名输入，线路变体按目标文件夹匹配 |
| M02～M04 | [组级配置](../../BetterGenshinImpact/Core/Config/PathingPartyConfig.cs)和[个人覆盖](../../BetterGenshinImpact/Service/ExternalInterface/RoomExecutionSettings.Personal.cs) | 固定联机策略优先；个人策略不自动启用原组战斗。角色触发、到点距离、步行和跳飞受系统及当前角色约束 |
| M05、M07、M08 | [全局字段](../../BetterGenshinImpact/Service/ExternalInterface/RoomExecutionSettings.Globals.cs)与[原生选项](../../BetterGenshinImpact/Service/ExternalInterface/RoomExecutionSettings.cs) | 本体拾取名单模式与实际名单文件不同；快捷键和昵称模板路径目前只读，不复制本机绝对路径；复苏保护与连续超时需按具体引擎核实 |
| M10 | [房间编排](../../MultiplayerHoeingAssistant/Views/RoomOrchestrationEditorWindow.cs)复用定时、等待和完成动作 | 当前连接的执行端本人档案；不向其他成员转发编排操作 |
| P01～P04 | [团购原生解析](../../BetterGenshinImpact/GameTask/AutoArtifactsGroupPurchasing/ArtifactsGroupPurchasingRoutes.cs)和[执行器](../../BetterGenshinImpact/GameTask/AutoArtifactsGroupPurchasing/ArtifactsGroupPurchasingRunner.cs) | 四种首跑路线和两类额外路线分别验证，短线保留交接。模板阈值与按键时长需区分原生解析和实际截图输入 |
| T01～T04 | [罐子原生派工](../../BetterGenshinImpact/GameTask/AutoHoeing/PotRoundRun.cs)及[调度](../../BgiCoordinatorServer/Services/RoomOperations.PotScheduling.cs) | 世界来源、上限、待机、线路、许可和空采条件不由个人覆盖改变；个人队伍及赶路按跟跑环境使用。未确认退队不算释放 |

## 5. 阶段判定和收尾

1. 每个编号记录输入版本、角色、触发入口、实际结果、前后值、证据位置及未验证内容。对批量操作按目标列出结果。日志与截图脱敏。只保存必要证据，成功记录放在现有验证流程内，不新增整套交付材料。
2. S0 只确认基线。S1～S5 逐步通过关联用例，S6 核对全部适用项。对每个 H、M、P、T 项，应能从设置页追到保存位置及实际消费或明确的系统约束。字段存在但未观察到决策变化时，结论为未验证。与基线相同的旧失败保留原结论和条件。
3. 任一越权、串房、串实例、配置丢失、意外执行、停止失效或错误终态立即停止对应写入测试，按技术方案回退，保留最小复现。修复后重跑原失败条件和相邻成功路径。禁止删断言、覆盖原记录或仅凭编译宣称通过。
4. 完成验证后确认仅本轮启动的进程退出，核实临时输出归属并按项目规则回收。未做真实跨端、运行消费或游戏内验证的项目分别标明。验收不涉及生产部署、更新真实双端或更改玩家数据。
