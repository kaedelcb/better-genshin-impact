# 独立罐子房间方案与可行性评估

2026-12-16 · 基于 `main-OldTeaBag-B192` 的 `ed4ef6541` · 三端源码核对修订版，尚未实现。第 1～4 节说明用户操作、调度和每日规则，第 5 节对照现有代码给出接入方案，第 6 节说明难度和验证。线路样本来自本机已安装的受管包，未查询线上服务器，未实机运行。

## 1. 结论与范围

**可行，整体难度中高。** 建议一个助手控制房间同一时刻只执行一个世界。需要两队并跑时，使用两个独立房间，各自启动、等待、停止和收尾。成员超过四人时在本房分轮参加。这样可以保留普通锄地的单批次模型，代价是换房主时可能多一次退队和重新组队。

**推荐分工**。助手负责房间设置、上线和小号启动。控制服务端负责每轮派谁、去哪一个世界、今天是否可用。各端 BGI 直接运行现有原生「锄地一条龙（联机）」独立任务，使用官方内置 `【额外狗粮】至冬-盗罐者`。游戏协调房负责本轮组队、线路一致和执行同步。狗粮团购只提供成员选择、轮次派工、状态核对和释放方式的参考。

**最先跑通的场景**。两端均不绑定配置组，1 主 1 小，只选小号世界。小号按需上线当房主，自动确认本轮申请人并发布线路，主号加入、跟跑，小号待机，最后双方退队。再用第二个房间竞争同一小号，验证只有一房能开采。成功的判断要同时看到真实线路、实际执行者、今日记录和双方释放。

### 已确定的要求

- 在「自动」「锄地」「团购」旁新增明确选择的「罐子」。普通锄地房、锄地一条龙、团购的既有操作和结果保持不变。
- 不限定主小号比例。至少一主一小即可触发符合所选来源的采集，不等四人、不等所有成员上线、不等凑齐六个世界。登记人数沿用现有上限，单个游戏队伍最多四人。
- **选择「罐子」即自动应用两条规则。** ① 所有标记为小号的成员自动开启「仅组队，不跟跑」，包括小号做房主时。主号正常跟跑。② 复用 BGI 原生「锄地一条龙（联机）」独立任务，自动选中至冬罐子线路，主号世界和小号世界都一样。无需主号或小号手动选线、绑定罐子专用配置组或修改原有锄地设置。
- 选择房型只确定本房运行规则。按原有授权和启动操作触发任务，不能因浏览、编辑或切换房间就启动游戏。自动设置仅对罐子任务生效。
- 用户可分别选择主号世界、小号世界或两者。每位主号每天最多参与六个不同世界的罐子执行。主号和小号的每一个世界每天最多开采一次，允许多人在同一次执行中共同采集。
- 有可执行的组合就推进。小号暂时不够时保留进度等待。最新人工操作优先，局部异常尽量局部处理，保留已完成结果。

### 建议默认值和边界

以下是本方案的建议，尚未由用户逐项确认。不要把建议固化为额外的启动门槛。

- 两种来源默认都选，优先使用就绪的主号世界。只选小号时不进入任何主号世界。只选主号时不唤醒小号，允许没有小号的主号互跑。无主号不能采集。仅一名主号跑自己的世界需验证正式单机路径，禁止借用单人调试模式。
- 「每位主号本次最多采集」默认 6，可选 1～6。今天在普通锄地已跑四个世界，可选「只采小号世界，最多 2 个」。同一主号今日已在罐子房参加 5 个，即使本次选 6，也只剩 1 次。重复启动不重置今日额度。
- 一次仅启动当前需要的小号。优先用已就绪的账号。预启动下一位、房内多队并行、自动跨房编排、等待时执行其他任务均不作为首版必需项。
- 首版沿用现有房号规则。需要两间独立房时，使用两份不同成员名单。完全相同名单同时保留两种房型涉及房号生成与兼容，需另行决定，禁止静默覆盖旧房。

## 2. 从用户操作到执行结果

### 房间管理

1. 在联机助手「管理房间」选择「罐子」，沿用现有房间档案、成员与昵称、小号管理。只在该类型显示罐子设置，隐藏普通锄地的固定开跑人数及团购的固定角色数量、区域和等待设置。
2. 从当前目标房间取得已登记成员，优先显示昵称，重名时补充 UID 尾号。复用成员列表勾选小号，其他成员作为主号，立即显示人数与角色。已有可核实的本房小号身份可以预选，保存前可改。已有成员无需重新录入 UID。名单很长时允许搜索。
3. 「采集哪些世界」提供两个复选框「主号的世界」「小号的世界」。全取消时就地提示「请至少选择一种世界」，保留草稿。数量使用下拉选项。小号行固定说明「仅提供世界，不跟跑」，不提供容易误改的第二个开关。
4. 选中房型即显示只读说明「锄地一条龙 · 自动使用至冬罐子线路」。不显示线路选择器、配置组绑定或额外确认步骤。选择世界来源只决定去哪位成员的世界，不改变线路。目标端离线时显示「上线后自动核对线路」，上线后自动检查并刷新。每台 BGI 从本机独立任务可用的线路包取得相同线路，管理机不替远端选择目录。
5. 小号管理复用现有启动器配对和授权。已在线的小号无需再启动，未配对的小号仍可自行上线。未授权自动启动时提示具体成员和原因，不替用户开启权限。房间角色为唯一来源，小号管理只绑定设备与启动动作，避免两份名单打架。
6. 一次保存房间设置，服务端确认后刷新。失败保留草稿，明确哪些设置未保存。切换档案后旧请求不得覆盖当前房。新建时如果命中已有房间，显示已有房型，提供打开对应档案的入口，不用新建草稿修改原登记。改类型必须是明确操作并检查当前任务占用。

**昵称要在开队前自动准备。** 当前[房间编辑器](../../MultiplayerHoeingAssistant/Views/AssistantRoomProfilesWindow.xaml.cs#L403)仅在团购显示游戏昵称区。罐子沿用同一成员数据和读取交互，优先使用登记的游戏昵称，缺项向对应执行端读取现有可核实信息。列表显示名、备注、UID 尾号只用于帮助用户辨认。不能把备注或 UID 当作游戏昵称下发。确实取不到或重名无法区分时，标出受影响成员，允许在原成员行确认已有候选或补全缺失信息，不让小号去 BGI 手填白名单。可确定的队伍仍可继续。

### 主界面和控件

- 沿用现有上线、手动开始、停止、重置及成员列表的位置、样式和权限。仅在罐子房显示「上线罐子」「一键罐子」。上线表示本人报名，手动开始沿用现有选人和确认体验，确认内容显示参与主号、世界来源、本次上限和预计缺口。在线、已报名、游戏就绪分别显示。
- 同一行看清「身份 / 本次进度 / 自己的世界 / 当前任务」。示例为「阿青 · 主号 · 1/2 · 自己的世界已用 · 正在小雨的世界采集」和「小雨 · 小号 · 提供世界中 · 不跟跑」。小号不显示需要完成的 0/6。今日累计另列或在明细中可查。
- 房间摘要直接说明下一步，例如「2 位主号各差 1 个世界，正在启动小雨」「已用完今日可选世界，阿青完成 4/6」「小雨的世界已经开始采集，正在核对结果」。列出未完成成员及原因，不用内部错误码代替解释。提前结束、部分完成、已取消与正常完成分开显示。
- 沿用 [项目交互原则](../../AGENTS.md)。能选不填，能自动不手动，复用原有交互和数据来源。避免新增向导、独立仪表盘和高级参数页。新增 UI 文案用项目 i18n，游戏识别文本单独走 GameTextService。实际检查小窗口、缩放、长昵称、离线、重名和保存失败，不能只凭编译通过认定完成。

## 3. 一间房怎样按任意配比调度

**以一个世界为一轮。** 让真正的世界所有者直接开本轮游戏房，指定其 UID 和本轮名单。结束后确认退队与本机作业结清，再选择下一世界。避免为了找队友先进入一个已用过或未选中的世界。首版无需用户安排轮换顺序。

| 所选来源 | 本轮成员 | 最大实际采集人数 |
|---|---|---|
| 主号世界 | 世界所属主号跟跑，再选最多 3 位主号 | 4 |
| 小号世界 | 世界所属小号待机，再选 1～3 位主号 | 3 |

每轮只需要当前世界的所有者。第二个小号无需提前入队占位。六个小号也可逐个上线。已有的两主两小固定队轮换可作为后续减少换队的优化，首版按相同世界顺序逐个执行即可。

### 选人和等待

1. 服务端按实际房型、权限、报名、游戏账号、区服、任务占用和可联机条件选人。上线是授权采集的意图，单纯连接上助手不等于报名。主号选择只影响本次参与者，不擅自使用未获授权的主号世界。
2. 过滤来源未选、已使用、已被预留、状态不明或当前不可进入的世界。先选就绪世界。没有合适世界时按缺口触发已授权的小号，沿用同机启动间隔，失败换下一个。不因某一台设备离线卡住其他可用组合。
3. 优先安排本次缺口较大、已等候较久的主号，同等条件按房间名单稳定排序。主号提供世界时必须为其保留席位，并检查其剩余额度。尽量坐满有资格的跟跑席位，不能为了满员阻塞已可开跑的组合。锁定名单后新上线的人从下一轮参加。
4. 开采前若人员变化，核对原任务确实未开采、未继续持有执行权后再重排。开采后不往同一个世界补派新队。成员超过席位数时轮流参加后续未使用世界。每位主号只记自己参与的轮次，不能给未上场的人加进度。
5. 未上线、正在准备、暂被占用或状态待核对时，显示等待原因，通过上线、释放及重连事件继续核对。建议沿用可取消的等待交互，不硬编码新的超时时间。确定所有所选世界今日都已消耗时结为部分完成，列出缺口，不等到第二天自动复跑。等待跨刷新点要重新核对授权和游戏日。
6. 单个主号达到目标便停止为其派工。仅在该成员本轮真实释放后执行已授权的结束动作，每人一次，不能每个世界执行一次。未派工的小号不执行收尾动作。整房结论汇总各人实际结果。

### 防止自动开跑浪费世界

- 一键选了 A、B、C 时，同一请求整体登记，先把已选并能参加的成员合并到同一轮。不能因为 A 的回执先到，就派 A 单独消耗唯一的小号世界。明确选中的人仍在准备时显示正在等谁，确认该人暂不可执行后按可行组合推进。自动上线沿用现有短暂合并时机，不额外要求凑齐整房。单独一个主号报名也可开跑。
- 对每位主号计算本次可参与轮数，取“本次上限减本次已开采数”和“6 减今日已开采数”两者较小值，再扣除尚未结清的预留。先排缺口较大的主号，避免同一批人一直占位。优先安排还有自己世界要提供的主号当房主，避免其作为跟跑者先满额而浪费世界。预计不足只提示，不拒绝可执行的轮次。
- 两房并行需要两批当前可独立执行的成员。若房间共用成员，先核对真实占用与最新人工意图，不能同时占用同一账号或同一本机执行槽。若 A、B、C、D 已在普通锄地互跑，用户可分别切到预先保存的 ABEF、CDGH 两房，每房勾选小号世界、数量 2。两房各自连续跑两轮，无需在每个世界后再手动切房。

### 数量推演

下表假设账号均就绪、世界未用、线路有效。人数可行不等于游戏实测通过。

| 场景 | 执行及预期 |
|---|---|
| 1 主 1 小，只选小号 | 两人立刻可开，主号采 1 个世界，小号原地待机。选 6 也不能重跑该世界 |
| 1 主 6 小，只选小号 | 逐个触发 6 个不同小号，主号最多 6 次，自己的世界保持可用 |
| 2 主 4 小，全选 | 两个主号世界加四个小号世界，两位主号各 6 次 |
| 3 主 3 小，全选 | 三个主号互跑后依次采三个小号世界，三人各 6 次 |
| 4 主 3 小，全选 | 先共同跑 A、B、C、D，再由 ABC 跑 E、ABD 跑 F、CD 跑 G，每人 6 次，七个世界各用一次 |
| 5 主 1 小，只选小号 | 只有 3 个跟跑位，剩下两人不会凭空获得进度。若还有未上线的小号则等待，否则说明资源用尽 |
| 两房各 2 主 2 小 | 从头全选时每人最多 4 个世界。已在别处互跑四个后，两房各选「只采小号，最多 2 个」可同时补跑 |
| 只选主号、有小号在线 | 只安排有资格的主号世界，不触发小号、不占用小号世界 |

## 4. 每日去重、进度和异常处理

### 两件事分别记录

| 记录 | 范围和用途 |
|---|---|
| 世界使用情况 | 同一协调服务内按游戏区服、游戏日、世界所有者 UID 唯一。房号、房型切换、重建、换电脑、改角色和重置任务均不能清除 |
| 主号参与情况 | 按游戏区服、游戏日、主号 UID 保存已开采世界集合、已确认完成集合和未确认项。本次目标按本次任务单独统计。重复回执不能重复计数 |

**一次开采和一次成功是两件事。** 建议开采前预留每个参与主号的额度，已开始的世界占用今日额度，确认完成才增加成功数。中途掉线的人显示部分或待核对，不按成功处理，也不自动追加第七次。全员连续空采按现有规则结束本轮，单列「空采提前结束」，不推断六世界已满。无可用线路、资源缺失、未进场不得按成功记账。

### 服务端如何防止重复

- 预留时在同一协调服务内统一检查世界、成员占用和主号额度。两个房间同时申请同一 UID，只有一个能取得有效预留。另一房只显示「暂不可用」并尝试其他候选，不泄露对方房间信息。不同房间的独立成员可并行。
- 下发前持久化预留与轮次身份。所有人确认实际入场、线路和执行名单后，在首次允许线路动作之前持久化唯一开采许可。没有许可不能开采。主号房与小号房都要经过此检查，不能只接待机房主的路线发布事件。写入失败时暂停相关派工，其他房间和普通功能照常运行。
- 记录同一房间登记实例、任务、轮次、世界、参与者、派工请求及实际 BGI 作业的对应关系。重发同一请求只返回原结果。断线或请求超时后按原身份查当前作业，不根据旧回执或离线判断空闲。确认未发许可且旧执行不能再启动时才释放预留。许可已发但回执丢失时保留占用并核对，不自动再开一场。
- 保存世界使用与成员额度要有一致的提交边界。可先用服务端专用持久化记录，单写入点、原子替换、重启先读回再派工，避免世界写成功而成员额度丢失。发现缺损时明确提示，不按空记录继续。已有团购存档只作参考，不共用数据格式。若运行多个独立服务实例，单进程锁不足以实现跨实例唯一性。
- 建议按对应游戏区服的刷新时刻分日，国服暂参考北京时间凌晨 4 点，实施前核实罐子真实刷新规则。跨日未结的执行先核对原轮，避免跨日重发和同一世界同时占用。上一日指令不可自动取得下一日许可。

**可保证的范围**是同一协调服务管理并经过本机制的罐子执行。外部手动采集、其他协调服务器、旧普通锄地任务没有可靠共享记录。首版不改普通锄地，不依据组名、日志或本地路线 CD 猜测今日世界已用。补跑用来源和本次数量控制，不能承诺自动识别所有外部消耗。

### 人工优先和任务接续

- 最新明确的停止、取消、切房、重置和新任务优先。先撤销受影响的自动唤醒、排队、等待和未开采许可，核实目标与实际占用，处理冲突后执行新指令。已停止任务不会因重连、旧计时器或历史回执再次启动。停止一房不能停止另一房或成员后来自己启动的任务。
- 部分成员掉线时先核对原场能否继续。允许原作业仍在运行时重新接收状态，不能以恢复名义重新进入已开采世界从头执行。需要全员同步时按原名单等待，确实无法继续时只结清受影响轮次。保留其他主号已完成的结果，仍可安排后续新世界。
- 区分已请求启动、助手已连接、已报名、BGI 已入队、游戏就绪、已入场、开始采集、完成、退队及释放。日志保留任务和轮次标识、状态变化、失败原因与未完成项。账号标识按现有规则脱敏，不记录密码和凭据。

## 5. 三条现有执行链与罐子接入方案

### 5.1 锄地一条龙独立任务

**现有入口。** [直接启动](../../BetterGenshinImpact/ViewModel/Pages/TaskSettingsPageViewModel.cs#L1071)使用 `TaskRunner.RunSoloTaskAsync`。配置组中的[独立任务节点](../../BetterGenshinImpact/Core/Script/Group/ScriptGroupProject.cs#L350)则克隆队伍设置、跳过配置组地图追踪切队，经 [SoloTaskRegistry](../../BetterGenshinImpact/GameTask/SoloTaskRegistry.cs#L37)把新旧两个显示名映射到 `AutoHoeingTask`。其 [StartCore](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L581) 收到非空设置才复制全局配置、重置部分字段并应用覆盖值。直接裸调无参数构造函数无法表达本房角色和线路。罐子使用同一注册入口和独立的本轮设置对象，不生成配置组文件。

**本机实际线路。** 已核对本机 2026-12-10 的受管包 `a6afae6af9f544a4a1289c915aab3327`。安装清单标记为 `published`。在 `builtin/【额外狗粮】至冬-盗罐者/` 中，下列 5 份 JSON 的长度和 SHA-256 均与本机 `installed.json` 一致。该版本号只用于说明样本，产品不能锁死这个版本。

| 文件前缀 | 内容 | 按现有万叶动作条件静态匹配的候选点 |
|---|---|---:|
| 07 | 旧基捷城西盗罐者 | 2 |
| 08 | 旧基捷城东盗罐者 | 7 |
| 09 | 旧基捷城东北盗罐者 | 2 |
| 10 | 旧基捷城西南盗罐者 | 3 |
| 99 | 璃月明蕴镇神像，只有传送点 | 0 |

五条文件同属一套线路，四条采集线合计 14 个脚本候选点。这些数字不能当作实机拾取数或世界次数。选整套官方目录，按原生加载器、变体与房主 CD 规则选出本轮有效清单。不能逐文件搜索「罐子」，也不能因 99 文件名不含「盗罐者」而删掉收尾。若过滤后只剩神像，不能把传送当采集。建议在进场前预检有效采集线，在房主最终清单上复核，只有辅助线时不发开采许可。包版本更新后按目录标识与实际内容校验，不写死文件数、序号或万叶点数。

**执行分支。** [RunTask](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L2180) 先加载账户 CD、脚本资源、模板和引擎，清理残留组队，准备队伍，再初始化联机。全主号的世界走[普通单世界](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L3334)，房主[过滤并上传清单](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L3652)。小号世界走[借世界分支](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.HostWorld.cs#L162)，待机房主准备清单和摘要，待机等待终态并根据核实的线路回执记录 CD，主号执行。两种联机分支的实际跑线端都进入 `ProcessRoutesByGroup`。本轮一世界时关闭内部多世界自动轮换，下一世界由控制房重新派工，避免第二套轮换器重访旧世界。

**退出分支。** [空清单会直接返回](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L4003)，[借世界收尾](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.HostWorld.cs#L396)也区分 `noRoutes`、`expCap` 和 `completed`。[成员退世界](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L2307)未确认时可能只记警告。因此原生方法返回、房间关闭、作业完成都不足以单独证明采集和退队成功。第 5.5 节给出单独核对办法。

### 5.2 锄地控制房与游戏房

- **控制房负责派任务。** 助手[上线登记](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.cs#L1539)生成本次意图并上报。服务端[接受上线](../../BgiCoordinatorServer/Services/RoomOperations.ControlRoom.cs#L595)后走普通人数判断。助手[一键锄地](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.cs#L7794)确认目标后走手动开始。二者汇入[普通统一批次](../../BgiCoordinatorServer/Services/RoomOperations.Batch.cs#L116)，每房一个当前批次、最多四个参与账号，检查绑定布局和能力。
- **助手再验证一次。** [本地准备](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.OnlineBatch.cs#L1339)核对绑定、进程、停止版本及配置目录和版本。[批次循环](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.CoordinatedBatch.cs#L492)按准备、接管、执行、停止推进，经 [BGI 客户端](../../MultiplayerHoeingAssistant/Services/BgiExternalClient.cs#L628)提交，再[核对作业和原生证据](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.CoordinatedBatch.cs#L827)。无法只在服务端放宽绑定就实现免配置。罐子走单独派工入口，复用执行权、占用、撤销和状态查询。
- **游戏房负责实际组队。** [控制与游戏协调服务允许分开部署](../../BgiCoordinatorServer/Services/RoomOperations.Batch.cs#L300)。游戏端只需合法批次标识和固定成员，不能跨进程查询控制房内存。每轮生成独立游戏批次，BGI 用 [CoordinatedHoeingScope](../../BetterGenshinImpact/Service/Execution/CoordinatedHoeingScope.cs#L56) 传递该批次和本轮 UID。[建房](../../BetterGenshinImpact/GameTask/AutoHoeing/Multiplayer/CoordinatorClient.cs#L1466)和[加入](../../BetterGenshinImpact/GameTask/AutoHoeing/Multiplayer/CoordinatorClient.cs#L1156)都带上身份，服务端[拒绝不同批次](../../BgiCoordinatorServer/Services/RoomOperations.Lifecycle.cs#L119)。独立房之间不能把另一房的成员拼进来。
- **游戏昵称影响能否入场。** 成员按[房主 UID 申请](../../BetterGenshinImpact/GameTask/AutoHoeing/Multiplayer/AutoPartyTask.cs#L308)。固定队房主若[没有可核对白名单](../../BetterGenshinImpact/GameTask/AutoHoeing/Multiplayer/AutoPartyTask.cs#L476)，会暂停自动同意。沿用[房间昵称来源](../../BgiCoordinatorServer/Services/RoomOperations.ArtifactsPurchase.cs#L814)和[申请者唯一匹配](../../BetterGenshinImpact/GameTask/AutoHoeing/Multiplayer/WhitelistMatchDecisions.cs#L114)，自动生成本轮 `playerName` 和 `roomWhitelist`，不扩大到整个房间。身份不明时不可默认放人。

### 5.3 狗粮团购可以借用什么

| 现有链路 | 罐子取舍 |
|---|---|
| [实际绑定识别](../../MultiplayerHoeingAssistant/Services/ArtifactsPurchaseBinding.cs#L10)、[手动开轮](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ArtifactsPurchaseQuick.cs#L136)、[自动小号登记](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ArtifactsPurchase.cs#L585) | 沿用从房间成员选人、确认窗口和目标变化复核。罐子显式识别房型，不能要求团购绑定、四主三小或批发路线信息 |
| [控制端同步](../../BgiCoordinatorServer/Services/RoomOperations.ArtifactsPurchase.cs#L188)、[可用小号筛选](../../BgiCoordinatorServer/Services/ArtifactsGroupPurchaseState.cs#L126)、[发出开轮指令](../../BgiCoordinatorServer/Services/RoomOperations.ArtifactsPurchase.cs#L748) | 参考按本人连接核实、每轮固定名单、逐人派工和旧消息去重。团购按一主三小开轮且小号释放后可复用。罐子按一个世界加实际跟跑者开轮，释放执行槽不恢复世界 |
| [助手接单](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ArtifactsPurchase.cs#L1113)、[入队](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ArtifactsPurchase.cs#L1316)、[报告交换](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ArtifactsPurchase.cs#L839) | 参考指令持久化、原作业查回、逐条确认报告和实际释放检查。团购仍需 `CurrentPurchaseGroup`，直接套用会卡住没有绑定的小号 |
| [团购原生入口](../../BetterGenshinImpact/GameTask/AutoArtifactsGroupPurchasing/AutoArtifactsGroupPurchasingTask.cs#L24)、[主号流程](../../BetterGenshinImpact/GameTask/AutoArtifactsGroupPurchasing/ArtifactsGroupPurchasingRunner.cs#L66)、[小号站位](../../BetterGenshinImpact/GameTask/AutoArtifactsGroupPurchasing/ArtifactsGroupPurchasingRunner.cs#L362) | 原生团购校验四人，主号是房主，小号进主号世界定位和交接。罐子恰好允许小号为房主、多个主号跟跑。绝不调用团购站位任务 |
| [团购额外至冬](../../BetterGenshinImpact/GameTask/AutoArtifactsGroupPurchasing/ArtifactsGroupPurchasingRunner.cs#L186)、[资源路径](../../BetterGenshinImpact/GameTask/AutoArtifactsGroupPurchasing/ArtifactsGroupPurchasingRoutes.cs#L89) | 该选项在释放占位、等主号回单人后执行 `ArtifactsPath/额外/至冬`。不能拿它代替锄地一条龙的受管联机线路，也不改变其原行为 |

### 5.4 代码落点和原功能保护

| 现有入口和约束 | 拟采取的最小改动 |
|---|---|
| [共享类型](../../BgiCoordinatorServer/Models/ArtifactsGroupPurchaseWire.cs#L16)、[建房](../../BgiCoordinatorServer/Services/ControlRoomAuth.cs#L61)、[助手预览房号](../../MultiplayerHoeingAssistant/Views/AssistantRoomProfilesWindow.xaml.cs#L494) | 仅新增明确房型 `pot`。单独定义罐子设置和状态，沿用成员权限、原房号算法与旧登记。新建命中旧房只返回已有结果 |
| [助手本地房型](../../MultiplayerHoeingAssistant/Models/AssistantRoomProfile.cs#L61)、[团购绑定识别](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ArtifactsPurchase.cs#L46)、[服务端自动识别](../../BgiCoordinatorServer/Services/ControlRoomAuth.ArtifactsPurchase.cs#L99) | 明确选择罐子后排除旧团购绑定推断。自动房仍按原规则识别，不由组名猜出罐子。保留原本地和共享设置，切回旧类型时仍可使用 |
| [房间编辑器](../../MultiplayerHoeingAssistant/Views/AssistantRoomProfilesWindow.xaml#L650)、[成员任务目录](../../MultiplayerHoeingAssistant/Models/ControlRoomPlayer.cs#L20)、[房型修改与监控](../../BgiCoordinatorServer/Services/RoomOperations.ControlRoomManagement.cs#L112) | 新增条件显示的设置和状态。切房、改型、删房和监控都识别罐子占用。旧监控无法展示时明确不支持，不能显示为锄地空闲 |
| [自动上线](../../BgiCoordinatorServer/Services/RoomOperations.ControlRoom.cs#L644)、[手动统一批次](../../BgiCoordinatorServer/Services/RoomOperations.Batch.cs#L126)、[团购选人](../../BgiCoordinatorServer/Services/ArtifactsGroupPurchaseState.cs#L930) | 罐子单独调度和核对状态。在自动、手动和旧客户端命令入口阻止误触普通锄地或团购。保留普通批次人数、组绑定、授权、去重和团购小号释放规则。成员占用核对须双向覆盖，不能只让罐子避开普通任务 |
| [服务端小号管理](../../BgiCoordinatorServer/Services/RoomOperations.HolderLaunch.cs#L20)、[助手登记](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.Registration.cs#L63) | 现有逻辑有锄地与团购二选一分支。新增明确的罐子登记和按需触发，复用设备配对、唤醒与授权。避免普通就绪规则与罐子调度重复拉起 |
| [启动请求校验](../../BetterGenshinImpact/Service/Execution/ExecutionRequestContract.cs#L123)、[实际入队入口](../../BetterGenshinImpact/Service/ExternalInterface/ExternalInterfaceCommandPlane.cs#L83)、[原生执行入口](../../BetterGenshinImpact/Service/Instance/MessageHandlers/InstanceRequestHandler.cs#L945) | 现有严格启动合同必须有组名或一条龙名。建议新增有版本和能力协商的罐子启动请求，复用作业队列、停止校验、接管权限、去重和结果查询。禁止放宽普通启动校验、伪造空组名、把参数写入用户配置或绕过执行占用 |
| [独立任务注册](../../BetterGenshinImpact/GameTask/SoloTaskRegistry.cs#L43)、[待机前置条件](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.HostWorld.cs#L47)、[房主发布线路](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.HostWorld.cs#L180)、[资源检查](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L663) | 罐子入口只构造本轮内存设置，调用原生 `AutoHoeingTask`，不执行整个配置组，不另写跑图任务。真实账号、角色和线路都要在开采前核对。小号做房主时仍准备并发布罐子清单，发布后原地待机，只有主号进入线路执行 |
| [固定成员](../../BgiCoordinatorServer/Services/RoomManager.cs#L85)、[轮换顺序](../../BgiCoordinatorServer/Services/WorldPlanState.cs#L59)、[执行者判定](../../BgiCoordinatorServer/Services/RoomOperations.Exp.cs#L13)、[空采收尾](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L4385) | 新请求明确指定当前世界和本轮队伍，验证实际加入身份。只在本轮覆盖角色和执行目标，不改全局白名单、四人限制、多世界顺序、战斗、传送、拾取、空采或线路 CD 规则。线路结果与每日去重各自记录 |

### 复用独立任务时的自动设置

1. 以服务端确认的罐子房型和本轮角色为准。每轮启动和重连核对时检查[独立任务实际读取的参数](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L5783)。小号显式使用 `standbyOnly=true`，主号使用 `false`，不受本机原开关和旧房主设置影响。角色与本轮名单不符时不按其他身份入场。结束、失败、取消或切房后释放临时设置，不写回全局或配置组。
2. 复用[独立任务的选线入口](../../BetterGenshinImpact/View/Pages/View/MultiplayerHoeingSettingsView.xaml.cs#L499)所用的线路目录和[原生加载逻辑](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L5218)。在本轮内存中使用正常运行锄地路线模式，开启内置线路选择（`useFixedDebugRoutes=true`，保持调试模式关闭），清空优先级更高的 `fixedDebugRoutePath`，将 `selectedBuiltinRoute` 设为当前线路包中核实的至冬罐子目录标识。避免旧起始序号和过滤条件导致跳过指定线路。普通锄地的选线优先级保持原样。
3. 按[官方目录标识](../../BetterGenshinImpact/GameTask/AutoHoeing/Services/RouteDirectoryScanner.cs#L37)设置 `selectedBuiltinRoute=【额外狗粮】至冬-盗罐者`，不带界面显示前缀、`builtin/`、`local/` 或绝对路径。经过[原生整包更新与本地校验](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L5090)，核对本轮包标识、实际目录和清单。更新失败时只接受能够证明与本轮一致的已有受管内容。不能因同名本地目录、关键词命中或[空选择的默认值](../../BetterGenshinImpact/GameTask/AutoHoeing/Services/AutoHoeingRoutePaths.cs#L16)而选错线路。目录缺失、改名或内容不匹配时自动复核，仍未解决则标明目标端和原因，保留未开采世界，继续其他可运行的组合。
4. [启动复制时](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L592)会关闭联机和采集停止、打开守护。罐子联机请求需显式给出 `multiplayerEnabled=true`、`multiplayerRole=host/member`、`playerUid`、`expectedPlayerCount`、本轮游戏昵称名单、`multiWorldEnabled=false`、`debugMode=false`、`soloDebugMode=false`、`startRouteIndex=0`、空过滤词、正常运行模式。主号和小号均不允许由守护擅自重开已开采的世界。不要把旧成员的本地切队、角色和前置动作下发给其他人。小号保留必要的[世界准入准备](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L1945)，不继承无关的跟跑前置动作。主号保留自己适用的角色与拾取偏好。
5. **采集停止是独立选项。** 建议罐子联机房默认启用 `enablePickupStop=true`，仅在房主本轮设置生效并同步，不更改普通锄地默认值。是否启用与用户确认的自动待机、自动选线分开。当前[路径执行器](../../BetterGenshinImpact/GameTask/AutoPathing/PathExecutor.cs#L886)仅在特定联机采集路径创建检测窗口，[万叶动作判定](../../BetterGenshinImpact/GameTask/AutoPathing/PickupStopWindow.cs#L29)与服务端执行者集合共同决定空采。单机、检测不完整、协同重跑都不能直接套用该结论。
6. **两种资源分别检查。** 受管线路包由原生更新器处理。现有[联机资源检查](../../BetterGenshinImpact/GameTask/AutoHoeing/Services/HoeingMissingResourceException.cs#L13)还要求 `JsScript/AutoHoeingOneDragon/assets`，在待机分支前就执行。本机存在此目录，干净小号环境未证实。已有[已订阅脚本更新入口](../../BetterGenshinImpact/Service/ApplicationHostService.cs#L174)不能证明会自动补齐未订阅资源。先核实待机房主实际需要的资源，优先将纯跑线模板初始化限定在执行端，必需资源缺失则通过现有授权的获取方式补齐。不能建空目录骗过检查、改第三方 JS 或要求小号手工配任务。干净环境没有通过前，免配置不能验收。
7. **仅一主跑自己世界需单独验证。** 正式单机分支默认解析旧目录，不能简单把联机开关关掉。若支持这一组合，限定在罐子入口复用同一已验证受管包，正常执行单人任务并单独回报，不带固定联机入场条件，也不使用调试模式。仅选小号时仍严格等待小号世界。此扩展不得阻塞 1 主 1 小的基本场景。

### 5.5 一轮任务从派发到释放

下列为建议新增的行为，具体协议名在开发时确定。每个动作都以服务端登记的房间、当前授权的账号和本轮身份为准。助手仅转交自己获准的指令，不接收任意脚本、外部目录或其他成员凭据。

| 阶段 | 必备事实及动作 | 可推进的条件 |
|---|---|---|
| 报名与预留 | 控制端核实房型、设置版本、选中的主号、可用来源和今日余额。记录本次任务、轮次、世界 UID、跟跑名单及逐人派工号 | 预留成功才唤醒对应小号。仅报名或已发送启动请求都不消耗世界 |
| 入队与接管 | 每台助手核对当前房、成员角色、授权、进程及停止版本，先确认能力，再处理本机冲突。用同一派工键查询或提交一次原生任务 | 任务句柄只证明已受理。成员预检失败按原轮撤回，确认未开采再选人 |
| 建房与加入 | 世界所有者创建绑定本轮批次的游戏房。将该房码、会话和房主 UID 经助手回报并下发本轮成员，定向加入。复用[游戏内实际人数确认](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L1577)及[固定名单入场核对](../../BetterGenshinImpact/GameTask/AutoHoeing/Multiplayer/CoordinatorClient.cs#L2012) | 只有本轮成员都确认入场、待机与跟跑名单一致才继续。不依赖随机房间或显示名碰运气。缺人时取消未开采的旧轮并以新名单重排 |
| 开采许可 | 待机房主回报已入场及已发布清单，执行主号在最终清单有效、包已锁定、共同重跑登记完成、[首线前最后一次准入核对](../../BetterGenshinImpact/GameTask/AutoHoeing/AutoHoeingTask.cs#L4103)后请求放行。控制端核对同轮、同一世界与计划，原子记录世界及每个参与主号的占用 | 只有服务端确认同一份许可才进入首次执行。待机房主不会进入跑线循环，绝不能等它发执行者就绪。不能放在更早的组队确认处或每条路线里重复扣次 |
| 采集与结算 | BGI 按原生同步、变体、拾取、CD 和重跑规则执行。每位主号报实际开跑、已完成/跳过/未确认线路、结束原因及作业结果。小号只报房主状态。原场内部的线路重试不另算世界 | 正常跑完记完成。空采提前结束单列并计入已使用次数。部分、取消、无有效线、结果未知分别记录。不得用「循环走到」「房主发布」「有人完成一条」代表每个主号都完成 |
| 退队与下一轮 | 等当前作业确定退出，结合实际单人状态、明确未进场或已核实的游戏退出。离线只触发复查。只释放已核清的成员 | 本房上一轮安全结束再换世界。已完成成员的后动作只执行一次，未释放成员不重派，其他独立房继续 |

**免绑定如何接入。** 普通 `ext.task.start` 会拒绝组名与一条龙名同时为空。增加限罐子的独立操作，参考[已有非配置组入队入口](../../BetterGenshinImpact/Service/ExternalInterface/ExternalInterfacePrerequisitePlane.cs#L33)使用 [TaskSubmission](../../BetterGenshinImpact/Service/ExternalInterface/BgiTaskCoordinator.cs#L82) 的真实任务类型、名称、请求指纹、幂等键和执行委托，保留停止版本、预期 UID 和接管授权。由执行端固定构造 `JobKind.Solo` 和注册表中的锄地任务。复用执行槽、游戏启动及 [TaskRunner](../../BetterGenshinImpact/GameTask/TaskRunner.cs#L312)，核实冷启动前台、取消和失败传播。不能给前置操作冒名，也不能把独立任务的无异常返回解释为已完成。若绕开原配置组入口，需显式处理原来由 [ScriptService](../../BetterGenshinImpact/Service/ScriptService.cs#L208) 登记的原生任务计划、作业终态和本轮结果。任何新增操作都须经已有通道认证与能力校验。

**三端如何同步。** 参考团购的[原生报告交换](../../BetterGenshinImpact/Service/ExternalInterface/ArtifactsGroupPurchasingIpc.cs#L40)，新增仅供本轮使用的状态交换。BGI 回报阶段和递增序号，助手按真实进程与作业键拉取，向控制端转交并在确认后推进序号。服务端返回最新授权、撤销或终态。不把团购 `HostUid == 主号` 的判断带进来。控制服务和游戏协调服务分开时仍由助手转交，游戏端的批次校验不能代替每日开采许可。回执丢失时查原轮和原作业，终态保留至确认。已发开采许可而进程丢失时，标为待核对并禁止自动另开同一世界。重连只能接回原轮仍有效的作业。

**人工操作如何隔离。** [助手停止入口](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.HoeingStop.cs#L18)、[切房入口](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.RoomSwitch.cs#L451)和[服务端离房](../../BgiCoordinatorServer/Services/RoomOperations.ControlRoomMembership.cs#L247)均需识别罐子未结占用。旧任务的取消只作用于目标轮次、本人和对应作业。停止时先阻止再派，再等真实释放。单停影响本轮固定队条件时按原生协同退出，其他成员保留原目标和已完成记录。后续可继续时另选未用世界，不复活被停成员。退队核对可参考[团购单人状态检查](../../BetterGenshinImpact/Service/ExternalInterface/ArtifactsGroupPurchasingIpc.cs#L96)，不可凭旧票据退出用户刚加入的新世界。

### 5.6 兼容和退出策略

- 服务端、助手和 BGI 在实际派工前确认罐子能力。不支持时提示哪一端需要更新，不自动退回普通锄地。旧版本可以继续使用原有房间。新增能力不得改变旧请求缺省值或要求旧房迁移。控制服务器与锄地任务服务器可能不同，开采许可由控制端统一发放，经助手与 BGI 核对执行房和轮次，禁止依赖两个服务恰好同进程。
- [助手建房回执](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.RoomSwitch.cs#L1353)需核对返回类型。现有[网页房主端](../../BgiCoordinatorServer/wwwroot/control-room-owner.js#L175)和[管理端](../../BgiCoordinatorServer/wwwroot/admin-room-management.js#L134)会把未知类型回退到自动，[监控](../../BgiCoordinatorServer/Services/RoomMonitorSnapshot.cs#L49)也有二分判断。最低兼容要求是准确显示类型、占用和不支持操作的原因，防止旧页面保存其他字段时覆盖类型。服务端同样校验显式改型权限、版本和空闲状态。此处不扩展为整套网页罐子管理。
- [成员卡片](../../MultiplayerHoeingAssistant/Views/MainWindow.xaml#L1667)原绑定按钮在罐子房改为只读的自动线路、角色或进度提示。状态从本轮真实报告进入服务端房间视图，助手首次加载、增量更新、重连全量、监控和离房清理均按房间实例与轮次更新。不能让旧团购标记或普通锄地进度覆盖本轮状态。
- 原有房间档案、宏、真实 User、普通线路 CD、团购历史、小号启动器绑定均需保留。只通过已有授权使用启动器，不改第三方 JS、SoulLink、资源包或部署规则。若确需扩展这些依赖，先说明原因、范围和成本再决定。
- 先在隔离环境启用罐子，逐端验证新旧组合。出现串房、误启动、重复领用、停止后复活或污染原配置时，停发新罐子轮次，保留查询和停止能力，结清在途执行并保留今日记录。旧版本会误判新房型时禁止直接降级带罐子登记的数据，先验证兼容读取或隔离新登记。无需重置普通房间。

## 6. 难度、实施顺序和验收

独立房间省去了房内并发批次、并行队伍间调人和分组停止的改造。已确认本机受管包中的准确目录、原生双分支、首条线路前的检查位置和非配置组入队范例。自动填入线路标识本身难度低。主要工作量是把角色及授权从控制房带到真实执行、处理小号资源与昵称、持久化每日唯一记录，并在故障后辨认原轮是否仍在运行。风险最高的是干净小号环境与跨进程交接。在这两项经隔离验证前，不承诺工期或零回归。

| 建议顺序 | 难度 | 先证明什么 |
|---|---|---|
| 1. 单世界最小执行 | 高 | 1 主 1 小均无罐子配置组，选罐子房后自动选中至冬罐子线路，小号自动待机并发布正确线路，只有主号跑，确认结果后双方退出。先验证线路包能否在干净环境自动准备 |
| 2. 唯一开采与跨房占用 | 高 | 两房抢同一世界只能开一次，重发、断线、重启不增加次数。两套服务地址也能核对同一轮 |
| 3. 独立房型、成员选择和多轮 | 中高 | 三种来源、任意配比、少人开跑、超过四人轮换、按需唤醒、缺员等待及各人结算成立 |
| 4. 桌面操作与兼容 | 中 | 从建房至收尾操作直观，旧档案可正常使用，切房和人工指令不误触其他人 |
| 5. 跨端故障和实机验证 | 高 | 并行两房互不干扰，掉线、取消、升级和退回都能解释每个世界和主号的最终状态 |

上述顺序是实施建议。当前只评估方案，不代表已获准修改协议、持久化或部署。每一步只改对应入口和直接调用点。若第一步无法自动解析小号端线路，优先解决线路来源和必要资源，不能要求用户自己在小号上补配置。

### 必须通过的回归检查

| 检查范围 | 验收结果 |
|---|---|
| 普通锄地与原生一条龙 | 同一旧档案在改动前后自动上线、一键锄地、绑定顺序、手动待机、多人轮换、空采判定和结束动作一致。罐子结束后再开普通锄地，成员身份、线路及本地开关不残留 |
| 自动房、团购、小号管理 | 自动识别不受影响。团购原有四主、三小及扩展小号池能并行、释放和复用。普通小号触发规则照常工作，罐子已用世界不会禁止其参加其他业务 |
| 新房及 UI | 逐项走通建房、同名单冲突、已有成员选择、远端读取、三种来源、切换档案、旧草稿、失联、未授权和重新保存。选择罐子立即显示自动线路和小号待机说明，双方均无需进入 BGI 设置。旧房界面不增加罐子参数 |
| 自动待机和自动选线 | 将主号本地设为待机、小号本地设为跟跑，并预先选其他线路或自定义目录。分别从上线和一键入口启动，核对主号房和小号房实际加载的线路、执行者名单及小号行为。每轮及重连均只跑至冬罐子，只有主号跟跑。线路缺失或歧义不回退。正常结束、失败和手动停止后核对原配置未变 |
| 线路与资源 | 官方和本地导入有同名目录、旧配置含自定义路径、只剩 99 神像、整套 CD、更新失败、不同包、缺脚本资源、干净小号冷启动分别验证。禁止错误回退、空跑记成功、待机号跟跑或把 5 份文件记作 5 个世界 |
| 实际组队 | 小号本地白名单为空、助手备注和游戏昵称不同、游戏昵称重名、跨房同名房主、非本轮申请者、同一主号重复连接分别验证。名单来自目标房，不能误入、误放，待机房主不参加跑线或空采投票 |
| 人数与每日额度 | 覆盖第 3 节全部算例、零主号、来源全关、部分人今日只剩一次、两个房间重复 UID、当天重建房、刷新前后。未参与者不加次数，已满者不再跟跑 |
| 许可及结果 | 分开部署两个服务。分别丢失预留、放行、完成、退队回执。开采前撤销可核实释放，放行后不会重派，待机成员不阻塞执行者就绪。原生无线路返回、正常完成但退队未确认、空采提前结束、末条失败都应有不同结果 |
| 失败与恢复 | 在请求发送前后、入队、进世界、发开采许可、第一条线路、空采、完成回执和退队各点注入中断。逐一核对可否重派、进度、实际占用和后续执行。无线路和缺资源不误报成功 |
| 人工指令 | 分别在等待、唤醒、执行和收尾时单停、全停、重置、切房、另启任务。旧回执不影响新任务，未关联房和成员继续，已使用世界仍保留 |
| 旧版及回退 | 旧助手、旧 BGI、旧服务端分别缺少能力时只拒绝不支持的罐子操作。确认普通房可用，旧批次可结清，拒绝时不打断已有作业 |

优先扩展现有 [房间档案测试](../../Test/MultiplayerHoeingAssistant.UnitTest/AssistantRoomProfileTests.cs)、[小号管理集成测试](../../BgiCoordinatorServer.Tests/HolderLaunchRoomIntegrationTests.cs)、[普通批次网关测试](../../BgiCoordinatorServer.Tests/CoordinatedBatchGatewayTests.cs)、[团购调度测试](../../BgiCoordinatorServer.Tests/ArtifactsGroupPurchaseStateTests.cs)、[服务端待机测试](../../BgiCoordinatorServer.Tests/HostWorldRoomTests.cs)、[BGI 待机测试](../../Test/BetterGenshinImpact.UnitTest/GameTaskTests/AutoHoeingTests/HostWorldClientTests.cs)和[启动合同测试](../../Test/BetterGenshinImpact.UnitTest/ServiceTests/Instance/CoordinatedBatchContractTests.cs)。新增罐子专属状态与跨端用例，旧断言原样保留。

后续实现按项目规则使用隔离数据根和受控构建。先跑受影响测试，再用实际助手窗口和隔离协调服验证完整入口。游戏内另核 1 主 1 小、3 主 1 小、两个独立房并行以及提前结束后的换世界。分别记录代码验证、界面验证和实机结果，未观察到的部分明确写未验证。
