# SoulLink × 茶包联机助手：多用户插件接入方案

**v2.1｜2026-12-14｜历史方案与试验记录**

> **2026-12-15 更新：助手内 SoulLink 工作区已撤回。** 下文保留当时的设计、候选包和验证记录，其中工作区的入口、启用方式及兼容说明仅供查阅。小号启动器与可选接令插件的记录仍可独立参考。撤回原因和重新验证的起点见 [SoulLink 工作区复盘](soullink-workspace-retrospective-20261215.md)。

## 1. 结论：接入现有工具，不重做小号管理

**房间联动的主方案：把「茶包小号启动器」做成 SoulLink 的可选桌面插件。** 在运行小号的电脑上，只需运行 SoulLink 并启用该插件；不用再启动 `小号启动器.exe`，也不用为了接令让管理用的助手窗口一直开着。独立启动器保留，为没有 SoulLink 的用户服务，也可由用户明确切回。目标子桌面里的助手和 BGI 仍按原方式运行。

两个入口可以独立使用：**助手内 SoulLink 工作区**供人工管理多个桌面；**「茶包小号启动器」是由 SoulLink 加载和启停的插件**，为助手现有房间接令。它不是装在助手里的插件，不把接令逻辑写死在 SoulLink 本体，也不搬入助手的房间调度器。开关工作区不会影响插件接令。**两个入口默认均不启用，分别选择**：不使用 SoulLink 的用户不用安装、不会被启动 SoulLink，助手和原独立启动器照常使用。启用工作区不自动启用接令插件；只启用接令插件也无需开启助手工作区。

| 用户要做什么 | 在哪里操作 | 沿用谁的逻辑 |
|---|---|---|
| 建用户、改密码、改连接设置 | 助手内 SoulLink 工作区 | SoulLink 原账号与会话页、RDP 设置页和确认对话框 |
| 多画面、全屏、键鼠接管、恢复、断开、注销 | 同一工作区 | SoulLink 原远程控制页及已选后端 |
| 在子用户桌面启动程序 | 工作区内使用 SoulLink 已有快捷动作；原助手流程仍可使用原启动步骤 | 谁创建的动作谁执行，不双发 |
| 决定什么时候拉起小号、需要哪个 UID、向哪台设备发令 | 房间档案 → 小号管理 | 助手和协调端现有规则、配对、间隔、取消和切房 |
| 让运行 SoulLink 的电脑接收房间启动请求 | SoulLink → 茶包小号启动器模块 | 模块复用房间接令核心，调用 SoulLink 已有会话和动作；房间仍只下发设备绑定和已登记的动作 ID |
| 没有 SoulLink，或明确切回独立版 | 原小号启动器 | EXE、`.rdp`、BAT 和现有本机授权照常使用；不要求安装 SoulLink |
| 确认上线、报名、下线和收尾 | 原小号管理及目标用户自己的助手 | 现有房间状态和授权；SoulLink 的画面状态不代表游戏状态 |

**首要技术问题是能否在助手区域内复用正在运行的 SoulLink 原视图，并保持原连接与输入行为。** 不是先建一整套 OpenAPI，更不是先改小号业务。若这个问题不解决，做再多命令按钮也达不到“在助手内完整操作”。

### 已确定的要求

- **完整多用户管理（B）**。包括 Windows 账号、密码、隐藏/显示、权限、RDP 配置及参数、批量会话操作、跨用户程序启动。分阶段是验证顺序，不是删减功能，也不要求分开发版。
- **同机同用户**。管理助手和 SoulLink 桌面版由同一 Windows 用户运行。被管理的子桌面可各自运行助手和 BGI，不需要每个子用户各开一个 SoulLink 主程序。远端参加现有房间不等于获得本机桌面权限。
- **助手内完整操作（A）**。能同时看多个桌面、放大、切换、全屏、用键鼠操作。必须复用 SoulLink，不能只给缩略图或跳转，不移植源码、不再开一套 RDP 引擎。
- **SoulLink 插件为主，独立启动器保留**。已获确认。启用模块后由 SoulLink 常驻接令，不能把“后台悄悄再开独立启动器”作为主方案；同一份配对同一时刻只能由一个接令端处理。
- **对应成员在本房上线**。以发出本次请求的房间、目标 UID 和现有报名要求判断。已在别房时使用原切房流程，不再开一份环境。
- **收尾由用户配置（D）**。保留按用户设置、批量设置以及保持原状、仅断画面、注销的需求。先复用房间规则、已有授权和已有动作；具体差异见第 6 节，不能据此再建一套下线规则。
- **SoulLink 联机狗粮等是通用功能**，公版 BGI 也能使用。全部阶段均不依赖、安装或调用这些模块。可以一直不接；即便将来考虑，也排在最后。下文提到团购、锄地均指助手现有房间业务。

### 相比前版，撤回哪些假设

不再假设要新建“准备小号”业务、再选一套就绪条件、另建批次结束监听、增加全套槲寄生节点、复制账号编辑表单，或让每个账号同时在两套软件中配置一遍。**保留现有功能、设置、默认值和人工控制路径，缺少的只是具体衔接能力。** v2.0 的“独立小号启动器调用 SoulLink”降为已验证的兼容路径，不再是装有 SoulLink 时的默认操作方式。

## 2. 两边实际已有的功能

### 2.1 SoulLink：优先接现有页面，不按按钮拆接口

源码基准为用户 Fork [kaedelcb/SoulLink @ 731ba44](https://github.com/kaedelcb/SoulLink/tree/731ba44b0b6e377d661348380e5b644f95d3dfb3)。以下是当前实现，不是拟造的公开 SDK。

| 源码事实 | 对方案的约束 |
|---|---|
| [主窗口菜单](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/MainWindow.xaml#L267-L329)中 `remote` 是账号与会话，`rdp-settings` 是 RDP 设置，`console` 是远程控制，`sessions` 实际是联机大厅 | 首批只承载前三处及必要对话框；不能按名称猜 `sessions` 是 Windows 会话管理 |
| [RemoteAdminPage](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/RemoteAdminPage.xaml.cs#L366-L375)有隐藏/显示、改密码、密码过期和删除；[改密、删除与新建](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/RemoteAdminPage.xaml.cs#L484-L621)还处理关联连接凭据、活跃登录提醒、移除配置、可选自动生成配置与列表刷新 | 不直接绕过页面调用系统用户服务，不把密码带进助手。建用户与建立连接配置不是同一步；失败时先核对实际建立了什么 |
| [LocalUserService.CreateAsync](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/LocalUserService.cs#L339-L376)创建时可选择管理员组和远程桌面用户组，后续入组有单项结果 | 已确认创建时的权限选择；在上述既有账号菜单中没有看到完整的事后用户组编辑。不能声称这一项已有。先核对 Fork 其他入口，确实缺失才在 SoulLink 补，不能靠助手提权替代 |
| [连接配置菜单](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.xaml.cs#L2627-L2661)支持编辑、复制、移除此配置；[保存与删除](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.xaml.cs#L2982-L3076)已有生效和重连提示 | 复用原编辑器、导入和保存流程。移除连接配置不等于删除 Windows 用户，更不等于删除用户目录 |
| [批量打开](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.xaml.cs#L3160-L3188)固定所选目标，逐项打开并汇总错误；[多画面布局](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.Tiles.cs#L569-L629)能排列常规格子和原生标签画面 | 不在助手重新拼图、截屏刷新或实现用户选择器。已确认批量打开，不因此推断批量断开、批量注销均已具备 |
| [命令入口](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/App.RdpCommand.cs#L57-L82)核对同一调用用户、允许调用开关、唯一目标、本机非主用户；[执行路径](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.RdpCommand.cs#L18-L137)按配置和 Windows 身份互斥，区分连接、断开、注销、重启 | 原命令可供联调和已有 EXE 动作使用。程序化联动优先从稳定账号 ID 解析目标，复用内部授权和操作路径，不能按备注或模糊用户名下命令 |
| [重新连接判定](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/RdpReconnectSession.cs#L55-L85)检查控制台、重复登录、归属和登录变化；[会话服务](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/RdpSessionOperation.cs#L164-L253)再次核对实际目标 | 恢复原登录不能偷偷降级为新登录。断画面、暂停渲染、注销和重启是四类不同操作；同一个会话号也不保证是原登录 |
| [ModuleMessaging](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/ModuleMessaging.cs#L50-L120)已有目标与登录校验标识，[主窗口](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/MainWindow.xaml.cs#L252-L260)把会话操作接回 `ConsoleView` | 借用已有校验和委托的实现，不把内部模块授权直接授予外部程序；尤其不能把 `SetRdpResultAsync(..., false, ...)` 当成断开画面，它走注销 |
| [快捷动作](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/ActionService.cs#L362-L386)已有互斥和执行前授权；[目标解析](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/ActionService.cs#L579-L606)的校验模式会核对所属用户；[程序投送](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/SessionProgramDispatch.cs#L29-L53)已有目标登录检查 | 使用原动作执行器并提供授权复核。不能把所有名为“启动”的动作开放给房间，因为动作还可包含批量、关闭原程序或向 BGI 提交任务 |
| [受信任桌面插件契约](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/DesktopPluginContract.cs#L9-L26)与[宿主启停](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/DesktopPlugins.cs#L1183-L1216)可承载随程序运行的模块；[公共社区 SDK](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/ModuleSdk/SoulLink.ModuleSdk/DesktopModule.cs#L3-L12)没有调用已保存 RDP 配置和动作的权限 | 优先用 Fork 的受信任模块机制。若确实缺宿主调用能力，只补供受信任模块使用的最小接口，不把敏感控制扩大到公共 SDK |

### 2.2 助手：小号已经是完整业务，不是“启动一个 EXE”

| 现有步骤 | 真实实现与结论 |
|---|---|
| 选房、选小号、设备配对 | [小号管理帮助](../../MultiplayerHoeingAssistant/Views/HolderLaunchHelpWindow.xaml#L22-L58)、[房间入口](../../BgiCoordinatorServer/Services/RoomOperations.HolderLaunch.cs#L217-L291)：锄地房从登记成员选，团购沿用固定占位号。可保存档案、配对设备、绑定动作；服务端检查身份、名单和授权。插件不另建房间账号表 |
| 手动、自动和编排触发 | [任务事件](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.HolderEvents.cs#L75-L119)、[批次事件](../../BgiCoordinatorServer/Services/RoomOperations.HolderRules.cs#L31-L64)、[规则计算](../../BgiCoordinatorServer/Services/HostLaunchBroker.Rules.cs#L34-L140)已覆盖入房/报名、定时、任务开始/成功/结束、批次完成、主号离房、运行时长。不得另设一个“任务结束即关闭桌面”的监听器 |
| 决定是否需要宿主启动 | [HostLaunchBroker.Management](../../BgiCoordinatorServer/Services/HostLaunchBroker.Management.cs#L140-L186)：目标已在本房或别房时不再向宿主新派启动任务；已有助手自行处理报名或切房。仅确需启动的目标由设备上的当前接令端处理（SoulLink 模块或独立启动器） |
| 设备领令 | [设备契约](../../BgiCoordinatorServer/Models/HostLaunchContracts.cs#L3-L17)、[派发](../../BgiCoordinatorServer/Services/HostLaunchBroker.cs#L318-L374)、[启动器轮询](../../MultiplayerHoeingAssistant/Services/HostLaunchAgent.cs#L271-L342)：房间只选动作 ID，启动器按房间、设备、暂停、动作快照、请求号和同机节奏核对；本机路径、脚本、密码不经服务器 |
| 程序发起 | [启动器动作](../../MultiplayerHoeingAssistant/Services/HostLaunchAgent.Actions.cs#L108-L198)先保存归属和执行前记录，再发起；[Launch](../../MultiplayerHoeingAssistant/Services/HostLaunchAgent.Actions.cs#L234-L251)只确认进程发起。已有 `.rdp` 最终也是 [mstsc.exe 加路径](../../MultiplayerHoeingAssistant/Views/HostLauncherWindow.xaml.cs#L539-L568)。这是最窄的自动化接入点 |
| 首次进房、异房切换 | [首连前检查](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.cs#L118-L176)查本机已保存档案；[运行中检查](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.cs#L269-L318)走原切房流程。不能由 SoulLink 修改助手房间档案，不能用重开 Windows 用户替代切房 |
| 上线与报名 | [目标助手](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.Registration.cs#L16-L50)核对 UID 和执行实例；[登记](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.Registration.cs#L63-L136)区分锄地与团购；[状态回显](../../BgiCoordinatorServer/Services/HostLaunchBroker.Tracking.cs#L145-L167)区分 `online` 和 `Ready`。是否自动报名继续沿用房间设置 |
| 编排等待 | [工作流](../../MultiplayerHoeingAssistant/Services/TaskCenter/TaskFlowRuntime.cs#L475)、[BGI 邮箱](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.HolderMailbox.cs#L47)已使用[同一小号命令](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.HolderCommands.cs#L58-L95)。受理后继续、等待完成、限时继续三者不同。限时继续不代表成员已经上线。无需造第二个房间启动节点 |
| 下线与退出 | [五种下线方式](../../MultiplayerHoeingAssistant/Views/HolderLaunchCard.xaml#L50-L64)、[小号本机执行](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.Stop.cs#L119-L275)、[回执后退出](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.Registration.cs#L35-L51)已有等待空闲、撤回上线、关闭游戏、关闭 BGI、退出助手、正常注销或宿主接手等分支。继续沿用，详见第 6 节 |

还需保留两个与插件无关但容易被误改的入口：

- [WindowsUserProgramLauncher](../../MultiplayerHoeingAssistant/Services/WindowsUserProgramLauncher.cs#L14-L70)已经能向唯一的已登录桌面投送程序，且明确拒绝未登录或存在多个登录的用户。原启动中心、工作流不改道。SoulLink 的新增价值是管理登录和画面，并复用其现成动作，而不是替换所有跨用户启动。
- [助手按 Windows 会话运行，小号启动器按用户独立启动](../../MultiplayerHoeingAssistant/App.xaml.cs#L18-L82)。[BGI 客户端](../../MultiplayerHoeingAssistant/Services/BgiExternalClient.cs#L1164-L1184)验证管道进程与当前会话，不能为了多用户方便把这项检查取消。主用户的助手不能代替子桌面助手向别的 BGI 管道发任务。

## 3. 在助手里怎样使用

### 入口一：本机 SoulLink 工作区

使用[槲寄生的三方接入页](../../MultiplayerHoeingAssistant/Views/MistletoePage.xaml#L1883-L1896)作为 SoulLink 入口，不做通用插件商店。点击进入能占满助手内容区的工作区，与 SoulLink 原窗口共用一个实际运行实例、一份配置和一组桌面连接。

- **第一次使用**：选择已安装的 SoulLink 桌面版；能识别既有实例就复用。没有安装 SoulLink、该版本不支持工作区承载、运行用户不同或权限不足时说明具体原因。是否安装小号启动器插件不影响人工工作区。不开网页远控、不静默更改系统策略、不自动更新两个程序。
- **日常管理**：工作区内使用原有的「账号与会话」「RDP 设置」「远程控制」及需要的快捷动作界面。用户在 SoulLink 中已配置的显示、输入、降帧、遮罩、后端选择和凭据不再填一遍。只有涉及房间绑定时才回到助手的小号管理。
- **进出页面**：打开时显示正在使用的连接，切到助手其他页面时释放输入焦点，遵循原可见性和降耗逻辑。返回后接续同一画面。退出助手、关闭工作区均不隐含断开、注销或退出原工具。明确退出 SoulLink 才走其正常退出流程。
- **运行与窗口分别控制**：启用工作区且选择程序后，助手正常启动时会启动或复用 SoulLink，不自动切页。顶部快捷入口仅在启用后显示。7.3.1 和 7.5.0 沿用原托盘和退出入口；助手关闭工作区不会擅自退出 SoulLink。这不改变接令插件或任务的启停规则。
- **监控端**：工作区及其快捷入口固定指向本机，不随槲寄生切换远程执行端。保留[宿主页](../../MultiplayerHoeingAssistant/Views/MainWindow.xaml#L2030)的配置传输期间禁用限制。
- **兼容旧版**：未安装小号启动器插件时，助手工作区按 SoulLink 版本的视图承载能力判断；独立启动器仍可使用原有动作，包括受当前 SoulLink 版本支持的 CLI。缺少具体能力才提示对应功能不可用，不改写旧动作。

### 入口二：SoulLink 的「茶包小号启动器」插件（主方案）

运行小号的电脑上，管理员打开 SoulLink，在它的插件入口启用「茶包小号启动器」，用助手现有配对码配对，再选择 SoulLink 里已配置的 Windows 子用户和启动动作。用户把 SoulLink 收进托盘后，模块仍可接令；**不用再开独立启动器，也不用保持管理工作区打开**。禁用模块或正常退出 SoulLink 则不再领取新请求，不会因此自动关闭已有桌面、子助手或 BGI。

```text
茶包助手房间 → 原协调端派发 → SoulLink 加载的小号启动器插件接令
                                   ↓
                    SoulLink 已有 RDP／本机动作
                                   ↓
                     子桌面助手按原规则进入房间
```

房间继续绑定设备和动作 ID。Windows 账号、密码、RDP 参数和动作本身都留在 SoulLink，不为每个房间重填。没有 SoulLink 的宿主继续走独立启动器；已有独立启动器的用户主动选择切换后，须先停止旧端接令，新插件才能接手，具体见第 5.3 节。

| 当前实际情况 | 插件应做什么 |
|---|---|
| A2 已经在本房 | 沿用助手现有状态；需要报名由原助手处理，不重新连接桌面 |
| A2 的助手在另一房 | 等原助手处理异房指令；插件不重复启动，不自行切房 |
| A2 没有 Windows 登录 | 由 SoulLink 用原配置连接。如果该用户登录后自动启动助手，只需接通环境，不再投送第二次 |
| A2 保留登录但画面断开 | 先看已登记动作是否需要画面。能直接使用原登录就不强制重连；确需恢复时必须确认原登录，不确定就保留现场 |
| A2 已登录但目标助手未启动 | 本轮接入只核对现有 Windows 连接，不代开子助手。子助手沿用该账号的原设置和人工启动方式；不凭未入房盲目重试 |
| A2 未设 BGI 路径 | 仍可在多用户工作区管理。只有需要相应 BGI 操作时才提示缺少配置 |
| A2 和 A3 中一个配置失效 | 单独显示原因，其余目标继续。全员步骤是否等待由原任务决定 |

## 4. 最重要的验证：复用完整交互视图

### 为什么不能只接网页或直接加载控件

1. [助手](../../MultiplayerHoeingAssistant/MultiplayerHoeingAssistant.csproj#L4-L16)为 .NET 8 WPF，[SoulLink](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/SoulLink.csproj#L14)目标是 .NET 11 Windows。其[公共模块 SDK](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/ModuleSdk/SoulLink.ModuleSdk/DesktopModule.cs#L3-L10)是给 SoulLink 加模块，不是向助手导出 WPF 控件。不能直接引用其 EXE 或把另一进程的 WPF 对象赋给助手的 `Content`。
2. [ConsolePage 的编辑器分离](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.AutoConnectNavigation.cs#L18-L38)是**同一进程内**移动控件；[主窗口](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/MainWindow.xaml.cs#L1412-L1442)还负责切页、激活、可见性。[RdpViewportHost](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Controls/RdpViewportHost.cs#L8-L27)包含原生窗口裁剪，[原生标签](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.SoulLinkRdpTabs.cs#L183-L210)另有显示和全屏条件。仅把整个 EXE 窗口改父窗口，没有解决焦点、遮挡、缩放或退出问题。
3. [网页](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/docs/web-index.html#L5002-L5018)确有播放和[输入通道](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/docs/web-index.html#L5370-L5396)。但[网页列表](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/WebServer.cs#L2221-L2255)和[该本机网页直播源](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/WebServer.cs#L2635-L2673)要求绑定 BGI 路径，另有网页与账号远控条件。`online` 来自 Relay，不是本房上线。不能让刚建的纯 Windows 用户因为没装 BGI 就消失。
4. [独立远控客户端](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/tools/remote-client/MainWindow.xaml.cs#L88-L138)使用 WebView2 和自身嵌入的播放器，另有连接与键盘处理。不能据此认定已有可直接嵌入的完整桌面管理 SDK。

### 推荐先试：SoulLink 自己显示原界面，助手提供承载区域

这是**待验证的技术方案**，不是声称现有发布版已经支持嵌入。

- 在 Fork 中先做最小的本机协作显示模式。保留原 `MainWindow`、`ConsoleView`、Dispatcher、账号编辑器和后端；由 SoulLink 自己切换到精简外框的工作区显示，助手给出自己的可见内容区及激活、隐藏、退出信号。优先复用现有窗口，不开第二个桌面实例，不把每块 RDP 画面拆成外部数据源。
- 先验证受控的窗口跟随方式是否真能像助手内部区域一样工作。它在技术上仍可能是独立顶层窗口，不能用置顶遮挡来冒充嵌入。必须验证裁剪、模态窗口、任务切换、焦点、快捷键和最小化。若无法达标，才评估由 SoulLink 提供真正的专用宿主视图；不直接强行挂接现有主窗口。
- 使用现有独立窗口时记录原位置、显示状态和当前页面；工作区内使用同一实例。用户主动返回独立模式时交还显示权，不能同时让两个窗口接管同一输入。助手异常退出时 SoulLink 能自主恢复独立窗口，不能跟随销毁会话。若现有实例正在编辑或弹出确认，先让用户完成，不抢走窗口。
- 视图在 SoulLink 进程内执行，密码、系统授权和敏感确认留在原程序。不同权限级别不能因界面嵌入就放宽操作权限。窗口控制只针对刚核实的本机双方实例，不接受任意进程窗口作为目标。
- 仅当原有远控组件能够覆盖所有目标、遵守原权限且不需要第二次 RDP 登录时，才考虑其已有播放器作为替代。**不能用截屏轮询、网页跳转、自制解码器代替 A。** 若两条路径都不成立，报告具体卡点和最小的 Fork 改动，停在试验阶段，不把预览版算完成。

### 首个试验的通过条件

两个隔离子用户，一个仅配置 Windows/RDP，另一个已有 BGI。独立 SoulLink 先打开一个桌面，再进入助手工作区打开另一个。检验：

- 同时可见、点击放大、全屏返回、切换和输入均成功；切换期间按键、鼠标捕获和快捷键不残留到旧目标。错误目标收到输入即判不通过。
- 在助手窗口移动、跨 DPI 显示器、缩放、最小化、叠放、弹出确认、切页和异常退出后不遮挡、不失控，原窗口可恢复。已有登录和连接数量不因打开工作区而增加。
- 在实际可用的系统 RDP、FreeRDP、SoulLink RDP 后端分别检查；未安装的标为未验证，不为通过测试自动装模块。比较同账号、同布局下独立版与承载版的 CPU、GPU、内存、首帧、切页及隐藏后的渲染行为，确认没有第二路采集或解码。

## 5. 最小程序接口和启动器衔接

### 5.1 助手工作区只走最小本机接口

[现有 IPC](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/Ipc.cs#L127-L153)读取一行请求，反序列化为 `InvokeRequest`，检查是否为同一 Windows 用户后交给[应用分派](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/App.xaml.cs#L672-L693)。**可复用传输和检查，不等于已经有这些公开接口。** 先核对旧版本兼容性；旧端可能忽略未知字段，不直接向旧命令入口试发新增写操作。只有原管道不能安全区分版本/隔离授权时才增加独立的同用户入口。

| 建议能力，名称待实测 | 最少交换信息 | 不做什么 |
|---|---|---|
| 识别实例和能力 | 桌面版身份、启动实例、支持的工作区、当前授权 | 不按进程名猜便携副本，不把同用户当成所有操作都已获准 |
| 工作区显示与交还 | 指定原页面，可见区域、激活/隐藏、释放、实例丢失 | 不传视频帧，不把键鼠重新编码转发，不暴露任意窗口控制 |

上述 IPC 用于助手承载界面，不承担房间接令。模块在 SoulLink 内部完成动作选择和调用，不需要把动作库、用户名或命令参数导出给助手，也不必为了接令增加本地 HTTP 服务。原 [RequestHandler](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/RequestHandler.cs#L197-L217)与[工作台](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/WebServer.Workbench.cs#L538-L628)已有动作目标核对、快照、操作号与 `runId`，优先复用适用的检查。工作台回执有时效且是进程内记录，重启后不能假定旧动作未执行。

### 5.2 SoulLink 插件与独立版，共用启动器核心

1. **先复用，再拆最小边界。** [HostLaunchAgent](../../MultiplayerHoeingAssistant/Services/HostLaunchAgent.cs#L271-L342)已处理配对、接令、暂停、节奏、防重、回执和日志，现有 [启动器窗口](../../MultiplayerHoeingAssistant/Views/HostLauncherWindow.xaml.cs#L124-L146)只是配置和状态入口。把可复用的接令核心及设备契约作为单一来源供两种接令端使用；不把整套 WPF 启动器源码复制到 Fork，不把房间、BGI、通用联机模块拉进依赖。如何打包共享核心要先验证两个目标运行时和发布许可，不先规定新的发布方式。
2. **SoulLink 插件只调用原能力。** 插件通过现有受信任桌面插件机制随 SoulLink 启停；SoulLink 本体如需调整，只提供最小的通用调用接口。插件负责开启／暂停接令、配对、登记已授权的本机动作并显示结果。动作引用使用稳定的账号/动作 ID 和必要版本，执行前仍核对实际 Windows 登录及授权。优先连接已有配置并沿用子用户登录启动，或调用一个确切的 SoulLink 启动动作；不能两边无条件各启动一次。现有程序接力与房间 `online` / `Ready` 判定不变。
3. **独立版仍是原外壳。** 保留 EXE、`.rdp`、BAT、配对配置、日志和原退出方式。现有 EXE 调用 SoulLink CLI 可继续使用，且已在本机 P0 验证；不需要为了兼容改写所有旧动作。主方案不通过在后台再启动 `小号启动器.exe` 来冒充内置模块。
4. **不扩大权限和协议。** [已有编号](../../BgiCoordinatorServer/Models/HostLaunchContracts.cs#L37-L56)区分房间意图、一次设备派发 `RequestId` 和启动归属 `LeaseId`。两种接令端使用现有契约，房间只引用已登记的本机动作，不能下发任意路径、脚本或密码。自动触发只允许本机确认过的单目标动作，不自动授权关游戏、重启、批量动作或 [BGI 插队](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Services/BgiQueueControl.cs#L43-L164)。

### 5.3 切换接令端：可回退，不双开执行

- **默认不接管。** 安装或启动 SoulLink 不改变旧启动器的配置、自启、在线状态或关闭授权。首次配对且无旧端接管的设备，用户启用插件后可按原流程配对并接令；迁移已有绑定必须由用户明确选择接管，等旧端停止轮询后才由插件接令。
- **同一份绑定只由一个接令端拥有。** 共用本机明确的占用判定，以现有启动器的[同用户单例](../../MultiplayerHoeingAssistant/App.xaml.cs#L45-L55)为兼容起点，不能只靠 UI 开关。切换先暂停旧端发出新操作，结清或核对已领取的请求与未交回执，再让新端接手。两端并存安装没问题；不能同时轮询或发起同一绑定的动作。
- **能安全沿用才保留旧绑定。** 优先验证设备身份、动作 ID 和去重/未完成记录是否能明确交接，让房间少重配。若不能确认授权、目标、状态或兼容性，则保留原端或由用户重新配对并绑定；不复制令牌到两份可同时接令的配置、不继承不明确的关闭权、不重放未知结果。切回独立版执行同样检查。
- **退出与更新。** 收起 SoulLink、切离模块页或关闭主助手窗口不会停接令；禁用模块或退出 SoulLink 才停止新接收。更新或恢复时先核对真实运行和已有回执，不对运行中的子桌面自动断开、注销或改账号。

### 5.4 不能同步等待桌面连好再交普通回执

这里有一个可由代码证明的时间差，不是推测性重构理由：

- 协调端[派发窗口 30 秒](../../BgiCoordinatorServer/Services/HostLaunchBroker.cs#L23-L24)，超时可进入 `unknown`；[设备轮询](../../BgiCoordinatorServer/Services/HostLaunchBroker.cs#L334-L354)可接收对应的迟到回执。启动器现有[动作执行在宿主锁中](../../MultiplayerHoeingAssistant/Services/HostLaunchAgent.cs#L295-L340)。
- SoulLink [原生后端连接分支](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.RdpCommand.cs#L150-L190)有 35 秒的截止时间，并核对画面和登录。不是每次都等 35 秒，但存在超过派发窗口的路径。

因此，先沿用原“已发起”语义：确认受信的本机执行确已发起才回执，不能把尚未发送的内存排队当成功。短时保留原执行前登记，长时间连接或等待不占宿主锁，回写时复核动作和配对。连接失败在本机明确显示原因，房间是否就绪继续由原 `online` / `Ready` 判定。请求未确认时先恢复查询；不得为赶 30 秒报假成功。

现有协议并不保证把设备首次回执之后的每一个 RDP 错误实时送回房间。先用原有[本机分房日志](../../MultiplayerHoeingAssistant/Services/HostLaunchAgent.Logs.cs#L23-L35)和房间状态定位，不把敏感参数写入共享日志。若实测现有通道无法满足必要的取消、回执或结果要求，先说明具体缺口，不预先扩展服务端。

## 6. 第 5 项 D 怎样落在现有体系里

**需要先分清两个动作：房间让某个小号下线；Windows 桌面是否结束。** 两者有关联，但不是同一件事。D 是用户有选择权，不是授权另建一套房间规则。

| 用户意图 | 现有路径 | 这次接入的处理 |
|---|---|---|
| 保持 Windows 登录和画面 | 原“仅取消上线”“关闭游戏”“关闭游戏和 BGI”“退出助手”等各自按原语义结束 | 插件不附加会话动作，也不擅自把用户原来的注销设置改掉 |
| 仅断开 RDP 画面 | SoulLink 已有[断开操作](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.RdpCommand.cs#L96-L106)，Windows 登录及程序保留 | 人工点断开直接走原功能。自动断画面不是房间“已下线”或“已关闭”；不得偷偷映射为 `session` |
| 注销专用 Windows 用户 | 原 `session` 模式、[小号本机授权](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.Stop.cs#L29-L55)和[核对当前登录后自行注销](../../MultiplayerHoeingAssistant/Services/ManagedHolderLocal.cs#L14-L40) | 首选原路径，不再从管理桌面重复注销。用户在工作区主动注销是独立的 SoulLink 人工操作 |
| 使用原有自定义关闭程序 | [协调端派发关闭](../../BgiCoordinatorServer/Services/HostLaunchBroker.Tracking.cs#L104-L138)及[宿主本次启动归属检查](../../MultiplayerHoeingAssistant/Services/HostLaunchAgent.Actions.cs#L123-L132) | 不替换或绕过原授权。`closeSent` 仍表示动作已发出、结果待确认 |

**确认存在的粒度差异**：[HolderLaunchSettings](../../BgiCoordinatorServer/Models/HostLaunchContracts.cs#L37-L48)中的 `StopMode` 是房间设置，`HolderRule.Targets` 可选不同 UID；这不是每个 UID 各自一套 `StopMode`。[现有派发](../../BgiCoordinatorServer/Services/HostLaunchBroker.Management.cs#L198-L215)也只在特定 `session` 路径给宿主自定义关闭任务。SoulLink 的[连接前先断开](https://github.com/kaedelcb/SoulLink/blob/731ba44b0b6e377d661348380e5b644f95d3dfb3/Views/ConsolePage.xaml#L509-L510)更不是任务结束策略。

**具体落点**：原设置能表达的继续使用原设置。若要按 Windows 用户批量选择自动断画面，先查可复用的原动作和实际完成通知。没有等价设置时，最多在现有本机绑定上补“原业务确认结束后的桌面动作”，不加触发器。仅在能证明当前配对、房间、目标、原登录和本次操作仍一致，且用户已明确授权时才执行；新人工登录、切房或撤权后旧动作失效。普通下线并不保证发通知给管理桌面，不能靠观察离线、进程消失或定时猜测来注销。

**未解决项**：如果同房不同 UID 必须分别执行保留、断屏、注销，而现有指令既不提供差异化方式也没有可靠完成通知，不能声称仅加本机按钮就实现了 D。先用同房两号不同策略验证；缺口成立时另列最小契约变更（哪条通知、谁发、怎样兼容旧版）和影响，再取得授权。当前不改 `StopMode`、配对模型或服务器。未配置插件附加动作时保持现场，原助手明确设置仍有效。

## 7. 分期与停止条件

**本轮接入判据**：助手能打开、操作及交还 SoulLink 原工作区；插件接到房间指令后，由 SoulLink 连到绑定的 Windows 账号，不误连或重复执行；独立启动器仍可选用。子账号内助手是否自动启动、是否配置进房和报名，仍由该账号的原助手设置决定，不作为这轮接入的放行条件。以下保留已有的房间链路证据，但不把它混作接口验收。

**历史工作区候选验证**：双进程隔离试验覆盖默认关闭、运行实例复用、同权限冷启动、原页面导航和交还。带专用工作区接口的候选还验证了[托盘显示及正常退出](../../Build/validation-runs/16879c4f405a49a185bfd05a76ac62f8/records/pass.txt)。当前只改助手端的实测范围见第 8 节。

历史候选的前台实测覆盖两路真实 RDP 的原生焦点、鼠标命中位置、单屏全屏与还原，以及交还不重连。手动试验已在两个临时桌面记录到实际点击；J/K 送达和跨 DPI 仍待验收。

P2 插件源码已提交。[真实本机 HTTP 与 SignalR 回环试验](../../Build/validation-runs/e7c7be65128e4fe885de43cb2f6f8e85/records/validation-stdout.log#L162)证明同一 UID 在别房上线不算本房上线。[真实本机入房链路](../../Build/validation-runs/f25a10dac5594253a3390c4b80121716/records/holder-room-chain-stdout.log#L2-L20)进一步确认：真实插件经原 HTTP 入口配对、领单，SoulLink 创建真实临时 RDP 会话并回执；当时房间仍只显示 `started`。试验任务把助手隔离入口投送到同一 Windows SID 和会话，助手用原 SignalR 客户端进入目标房间，协调器分别确认 `online` 与 `Ready`。停用插件保持该 Windows 登录，临时任务、账号和构建副本均已清理。真实运行[退出码为 0](../../Build/validation-runs/f25a10dac5594253a3390c4b80121716/records/holder-room-chain-process-result.json)，[进程归零](../../Build/validation-runs/f25a10dac5594253a3390c4b80121716/records/holder-room-chain-tree-terminal.json)；外层脚本在打印日志时因 GBK 编码异常退出，不将外层状态记为通过。早期轮次曾遇到 RDP 超时或子助手投送失败，保留原日志。

[接令互斥及交还试验](../../Build/validation-runs/a311bafc32fd46b280d8aaadc6276fed/records/receiver-switch-pass.txt)已通过：轻量宿主运行实际插件源码，独立端占位进程按原启动器的互斥规则持锁时，插件不创建接令器；释放后插件能接手并拒绝竞争进程；停用后独立端规则可再次获得锁。该试验只替换隔离锁名和宿主外壳。[实际独立启动器与插件接令切换试验](../../Build/validation-runs/91b013198eb542f9b974c6dab85377c9/records/receiver-compatibility-stdout.log)进一步通过真实 `小号启动器.exe` 和插件源码，经本机 HTTP 使用原协调器派发。旧端接令时插件不轮询，退出后显式改绑才能接手；两边各收到同请求重送，但只执行一次。停插件后独立版恢复接令，不重做过去的请求。独立端执行隔离的小程序，插件用计数宿主，未进一步重复 RDP；仅验证忙碌时推迟变更的模块接口，不替代正式签名目录安装和热更新。

**助手登录自启：独立设置，不阻塞本轮接入。** 本轮试验复用临时账号和回环房间，在第一次登录里调用原自启登记，准备在注销后二次登录时由 Windows 的用户启动项执行 `NexusBGI.Startup.exe`。通过条件是原启动器在二次登录的同一会话启动助手一次，并由协调器分别确认该 UID `online` 和 `Ready`。[首轮隔离编译](../../Build/validation-runs/93500cb6d10d4d7596f9983114f1b1e8/records/build-room-child-assistant-stdout.log)在共享工作区的团购改动处报 `CS1061`，未创建测试用户或执行登录。共享存储阻塞解除后，改用提交 `7a94664e2` 的固定助手和服务端输入。[固定输入首轮运行](../../Build/validation-runs/84fa32cc5efa4cd4836055496fb4c5cf/records/holder-room-chain-stderr.log)打开首个临时 RDP，但试验登记任务未产生回执，未进入第二次登录。退出后按已核对的临时 SID 清理该用户和配置。[直接调用原登记 EXE 的轮次](../../Build/validation-runs/cc9a7f44fb5b497daab52730e0aee8b4/records/holder-room-chain-stdout.log)确认进入正确的临时 RDP 会话，但原登记返回 1，未确认匹配的 Windows Run 项，未进入第二次登录。临时任务、账号和配置已清理。按本轮验收边界，后续诊断[在创建账号或打开 RDP 前跳过](../../Build/validation-runs/dd71bed38d65460187b622c38ee9e94d/records/holder-room-chain-stdout.log)，没有继续排查原助手设置。

目标 Windows 登录已活动、但子助手未启动时，[现有宿主](../../Build/soullink-holder-fork/Services/DesktopLocalSessions.cs#L61-L71)只核对现有登录，不重复连接，也不替该账号启动助手。它不声称已入房；这符合本轮只接桌面的边界。

P3 已复核原有保护。[协调服务定向回归 11 项通过](../../Build/validation-runs/11180016abdc4f8f802ac738304b76f8/records/validation-stdout.log#L45-L49)，涵盖别房报名需主动撤回，以及换登录、离房、撤销或超时后不补发旧指令。[两路临时 RDP 的原 `rdp disconnect` 试验](soullink-p0-local-validation-20261214.md#试验和结论)确认只断开选定画面，保留该 Windows 登录和另一条连接。

[协调器](../../BgiCoordinatorServer/Services/HostLaunchBroker.Management.cs#L188)逐个 UID 生成下线指令时读取同一房间的 `StopMode`。[隔离回归 9 项通过](../../Build/validation-runs/0107107dbfb143878f8fc4eaddb7eec5/records/holder-stop-contract-stdout.log)：五种模式逐一验证两个同房 UID 可分别选中但采用同一方式；另外验证旧设备不会收到关闭命令、换房或重启后旧回执不能重放、取消能阻止仍在等待的自定义关闭。现有模式不提供从房间下线触发的仅断画面动作。每个 UID 自动采用不同收尾方式需要新的策略表达和可核对的完成结果。`game`、`bgi`、`assistant`、`session` 的实际关闭或注销仍待配套候选实测。当前[助手的显式隔离数据模式](../../MultiplayerHoeingAssistant/ViewModels/MainViewModel.ManagedHolder.Stop.cs#L167)会拒绝这些动作；现有 `session` 路径还要求目标绑定和小号用户本机授权。

| 顺序 | 交付或验证内容 | 通过依据 | 不通过时 |
|---|---|---|---|
| P0 已有实测与余项 | [已在本机验证](soullink-p0-local-validation-20261214.md)原视图在两路真实 Windows RDP 下保持连接，原独立启动器能调用 SoulLink，重复指令不重发 | P0 本身未验收真实键鼠或房间入房；后续 P1/P2 各自记录已取得的证据 | 不为验证内置模块而重复构建旧路径或用真实账号、真实房间凑证据 |
| P1 人工多用户工作区 | 连接管理、原账号与会话、RDP 设置、完整交互、跨用户手动启动 | 纯 RDP 账号可见；创建、改密、隐藏、权限、编辑、移除配置与删除用户均按原授权验证；原有及新开画面不重复连接 | 记录未覆盖的权限编辑或批量操作，优先在 Fork 补真正缺失能力，不把退回独立窗口算作完成 |
| P2 SoulLink 小号启动器插件＋独立版兼容 | 使用同一启动器核心，由 SoulLink 加载的插件选择原 SoulLink 目标/动作；独立版保持现有方式 | 不开独立启动器、不打开管理用的助手工作区时，SoulLink 能配对、接令，并由 Windows 确认已登录正确的测试账号；接令端切换或同一请求重送时不重复执行 | 不阻塞其他设备或房间；无法确认时保留状态，不二次发起 |
| P3 收尾差异及兼容 | 按 D 验证同房不同用户、批量设置和原五种下线方式 | 保留不误断、断屏不注销、注销不重复；旧租约或新登录不被关闭，用户可取消待执行动作 | 只列实测缺口，不暗改房间契约，不以“已发出”当完成 |

### 最小回归场景

1. **无插件、旧版、未授权、退出或更新中**：旧助手功能和原启动器动作可用。默认不迁移、不覆盖旧配置；对缺失能力只给局部原因。
2. **只开 SoulLink、独立端已运行、主动切回独立版**：验证主路径不启动独立 EXE；切换前后同一绑定最多一端接令，不重复操作，已有子桌面不被关闭。切换失败临时保留原方式，不擅自改变旧房间绑定。
3. **同名配置、同用户两次登录、注销后会话号被复用**：不按显示名或旧会话号执行；单个目标无法确认不影响其他目标。
4. **已在本房、别房、尚未登录、原登录断画面**：四种情况各走对应分支。锄地自动报名开关、团购报名继续沿原条件，`started` 不计 `online`。流程“受理后继续”不被改成强制等待。
5. **首帧慢、操作回执丢失、重复派发、用户中途停止**：不占用其他房间的宿主锁，不重复创建程序，迟到结果不恢复旧意图，已完成目标不被回滚。
6. **同房不同收尾、本机收回注销授权、手工新开画面**：验证第 6 节，不把人工操作当成插件拥有的资源。全部使用隔离测试用户，禁止用真实用户做删除、注销或改密试验。

## 8. 最小变更清单与交付边界

助手里的工作区只承载 SoulLink 原窗口；远程桌面、账号、RDP 设置和快捷动作仍由 SoulLink 实现。反过来安装在 SoulLink 的茶包插件只接小号启动请求并调用本机会话接口。子助手继续用原来的登录启动、入房、报名和下线逻辑。这三层各自验收，Windows 登录回执不等于房间上线。

| 项目 | 先复用 | 只在确实缺少时增加 |
|---|---|---|
| 茶包助手 | 三方接入入口、原启动器和房间业务 | 本机工作区承载；以最小方式共享原接令核心和契约，独立启动器继续使用同一实现。已有房间绑定能安全接续就不要求重配 |
| [用户 Fork](https://github.com/kaedelcb/SoulLink) | 受信任模块机制、主窗口、账号管理、原 RDP 控制台和动作执行器 | 可独立启停的「茶包小号启动器」插件、原工作区协作显示、确有缺失时补少量受限的宿主调用。“茶包房间”只出现在模块，SoulLink 的 RDP 和动作宿主不依赖房间、游戏 UID 或通用联机模块 |
| 协调服务器、共享契约、BGI | 现有小号任务、事件、回执和 BGI 同会话校验 | 默认零修改。只有证实第 5 或第 6 节的必要条件不成立时，单独申请范围 |

**发布建议而非已决策**：助手带轻量适配，SoulLink 由用户独立安装或选择已有版本。小号启动器以 SoulLink 插件形式交付，沿用 SoulLink 的插件加载和版本管理方式；是否随安装包提供不影响其可选、可启停的插件身份。先按能力兼容，不另建市场、不代管整包升级。工作区由运行中的 SoulLink 提供，兼容版本的原视图和功能随 SoulLink 更新体现，不要求助手同步发版。仅当现有接口无法兼容或要为新功能新增助手联动时，才需要更新助手；检测到不支持时只停用相关入口。当前只改助手，不修改、不推送 SoulLink；若后来确需修改，须先取得用户明确同意。[上游 xxwz77/SoulLink](https://github.com/xxwz77/SoulLink)的 PR 由用户自行提交。

[插件隔离验证](soullink-holder-plugin-delivery-20261214.md#验证)已覆盖 SoulLink 在独立启动器未运行时的接令、RDP 登录、防重和停用；第 7 节的本机实测已确认真实临时用户的子助手由测试协调器判定入房。P1 尚缺两路实际按键回显、异 DPI 双屏，以及通过承载区操作原账号页的完整权限和管理回归。P2 的正式验收需要作者签名包和可信模块目录条目，覆盖安装、忙碌后自动换版、失败恢复、回退和篡改拒绝。两端的旧动作格式与配对存储独立。第 7 节的回环验证覆盖两候选接令器、显式改绑、重送和交还；不等同于正式模块目录中的安装或切换。P3 的实测边界和同房策略缺口见第 7 节。

### 历史本机候选：7.3.2（Windows x64）

[安装说明、两份 ZIP、对应源码及 SHA-256](../../Build/validation-runs/26111bf4015f4356a044aa02985d9220/records/可安装候选/安装说明.md)已生成。助手基于提交 `144858181` 加本机工作区候选，SoulLink 基于 `6a9c5dbe0` 加工作区候选，版本为 `7.3.2`。均从新目录解压运行，不替换在用安装。两包分别通过[助手解包启动](../../Build/validation-runs/26111bf4015f4356a044aa02985d9220/records/evidence/assistant-archive-start-stdout.log)和 [SoulLink 解包离线窗口验收](../../Build/validation-runs/26111bf4015f4356a044aa02985d9220/records/evidence/soullink-archive-start-stdout.log)；接口实际附着、交还和临时账号 RDP 继续引用第 7 节已有实测，不将此处的离线启动说成正式模块联调。

本包可使用助手里的本机工作区，也保留原 `小号启动器.exe`。新接令模块所需的受信任仓库条目和作者签名包未提供；安装包未包含未签名模块、未放宽校验，未进行官方发布。

### 当前接入边界：只改助手，兼容 SoulLink 7.3.1 和 7.5.0

SoulLink `6a9c5db`（7.3.1）是兼容基线，不回退已有助手功能或已有分支。助手保留历史候选的工作区接口路径，并为 7.3.1 和 7.5.0 复用 SoulLink 原有 `Show` / `UiPage` 命令；按所选程序路径、同一 Windows 用户及会话核对窗口，由助手处理窗口还原、布局和交还。两版保留原托盘和退出入口，不需要小号启动器。修改 SoulLink 源码必须事先取得用户明确同意。

三方接入用可复用的摘要及展开设置卡片。只有一项接入时不占侧栏，增加接入项后选择对应页面，每次只显示一个；已连接的工作区保留紧凑工具栏，低频操作收在「更多」。交互参考 [Windows 展开区](https://learn.microsoft.com/en-us/windows/apps/develop/ui/controls/expander)和 [VS Code 扩展管理](https://code.visualstudio.com/docs/configure/extensions/extension-marketplace)，视觉沿用助手资源，不另建主题。

[助手隔离构建](../../Build/validation-runs/68591b18836641189f20eb338ccfdc55/records/assistant-731-debug-process-result.json)、[WPF 交互验证](../../Build/validation-runs/68591b18836641189f20eb338ccfdc55/records/verify-ui-stdout.log)及 [7.3.1 离线命令契约测试](../../Build/validation-runs/af03bb42282846f68c4b919782762eb0/records/legacy-probe-run-stdout.log)通过。随后分别用[真实 7.3.1](../../Build/validation-runs/7516f959298a42cb8b5d8465d331a265/records/real-assistant-soullink-workspace-stdout.log)（助手提交 `1f763e128`）和[原版 7.5.0](../../Build/validation-runs/21b3cd661996482e9a0dd49b4e780a5e/records/real-assistant-soullink-workspace-stdout.log)（助手提交 `7eb70d4e9`）验证了启动、还原、嵌入、切页、缩放和交还。两次均未连接真实 RDP 账号或房间；链接为本机验证记录，不随源码提交。

## 9. 本次实际阅读与验证范围

- **版本**：分析时 Fork 与上游默认分支 `main` 均为 `731ba44b0b6e377d661348380e5b644f95d3dfb3`。茶包源码为 `main-OldTeaBag-B192`，`9e3119d1e21b3211c8418fce0a66e5c0ad65762e`。本地源码引用使用当前仓库相对路径，SoulLink 链接固定到 Fork 该提交。
- **全量文本检索**：按源码、项目、界面和脚本扩展名筛选 SoulLink 源码树，在内存逐文件读取 1,639 个文件、347,488 行，包含工具、测试、研究脚本及网页；逐文件与 Git 树对象核对，所选文件无缺失或内容不符。助手项目目录下 Git 跟踪的 `.cs`、`.xaml`、`.csproj`、`.targets` 共 436 个文件、158,819 行，含登录启动器；另查工程显式链接的共享文件、资源以及协调端小号实现。数字是检索范围，不是有效生产代码行数。
- **人工逐段核读**：本文所列真实入口、目标判断、调用链和关键分支，涉及账号、RDP 各后端、网页/独立客户端、IPC、快捷动作、启动器、房间规则、投送、上线、切房、下线及授权。不是对约 50 万行文本逐行人工精读，也不宣称无关模块均已审计。
- **验证范围**：v2.0 源码分析本身不包含实机运行；后续 [P0 离线](soullink-p0-validation-20261214.md)与 [P0 本机实测](soullink-p0-local-validation-20261214.md)另有原始结果。v2.1 确认设计后，另完成了[小号启动器插件最小试验](soullink-holder-plugin-p0-20261214.md)：隔离 SoulLink 载入独立插件，启用接令、真实 RDP、防重及停用通过。这项插件试验未覆盖正式签名分发、真实房间上线或主备接令端切换。工作区的真实键鼠和托盘验证进度见第 7 节。
