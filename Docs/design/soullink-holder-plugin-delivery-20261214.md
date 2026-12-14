# SoulLink 小号启动器插件：源码交付记录

本轮范围是正式插件和最低限度宿主接线，不包含助手内远控桌面工作区或托盘行为。SoulLink 开发分支 `nexus-bgi-holder-plugin`，从用户 Fork `kaedelcb/SoulLink@731ba44b` 建立；助手工作区起点 `507040ec3`。沿用[主方案](soullink-multi-user-integration.md)和[最小试验证据](soullink-holder-plugin-p0-20261214.md)。

## 实现边界

- [SoulLink 插件项目](../../Build/soullink-holder-fork/Plugins/NexusBgiHolder/README.md)：可选官方桌面模块，编译时引用同一份茶包接令源码。普通 SoulLink 构建不依赖茶包源码。原独立启动器保留，插件使用与原版相同的当前 Windows 用户互斥门，不复制配对或自动接管旧端。
- [SoulLink 宿主](../../Build/soullink-holder-fork/Services/DesktopLocalSessions.cs)：双签名官方插件绑定受限的本机目标接口，账号、配置版本、登录身份和模块启用状态由宿主核对，只调用已配置的 RDP 账号，不向房间传 Windows 凭据，也不重复连接已活动的登录。
- [共用启动器](../../MultiplayerHoeingAssistant/Services/HostLaunchAgent.Hosted.cs)：沿用配对、设备、房间、UID、请求号、租约与防重，RDP 等待不占用接令锁。结果未知时保留预记录，按旧协调端超时规则呈现，不补假成功。原 EXE、`.rdp`、BAT 路径和协调服务协议未改。
- 插件的设置视图只负责本机配对、绑定、暂停、删除动作和显式核对旧记录；停用等待接令停止，不注销任何账号。已有连接时延后更新，签名与可信装载机制沿用 SoulLink 原规则。

## 验证

- [Fork 宿主及插件源码构建](../../Build/validation-runs/97b4ee20865a46c4b8595df925ac3328/records/holder-build-summary.json)通过。候选包只含 `plugin.dll`，用于审核，不是正式安装包。
- [实际插件启停与 RDP](../../Build/validation-runs/05adf68b79bd499b8e45994fa416c62b/records/run-real-module-stdout.log#L1-L6)通过：用当前插件源码、正式宿主调用接口和本机临时账号运行；失效目标拒绝，重复派发只登录一次，停用结束接令并保留测试登录。试验使用隔离加载入口和本地派发替身，没有替换正式签名校验、没有启动独立启动器或触碰在用用户。
- [作者签名候选打包](../../Build/validation-runs/05adf68b79bd499b8e45994fa416c62b/records/pack-with-temporary-test-key-stdout.log)通过。工具用临时测试作者密钥执行签名、自校验和审核信息生成。没有使用正式密钥、发布目录条目或测试正式仓库安装。
- [助手旧启动器与新接令核心定向用例](../../Build/validation-runs/05adf68b79bd499b8e45994fa416c62b/records/test-receiver-stdout.log#L273-L276) **25 个通过**，含长连接期间可暂停、未知结果不重放、错房/错 UID 拒绝和配对兼容。整个隔离运行[退出码为 0](../../Build/validation-runs/05adf68b79bd499b8e45994fa416c62b/records/holder-build-summary.json)。
- 临时 Windows 用户已删除，原助手仍在原会话。隔离源码、构建文件和临时签名密钥已回收。没有运行正式房间入房或游戏任务，也未做官方模块目录安装、热更新实测或实际用户鼠标键盘验收。本文的 `Build/` 证据链接指本机保留的记录，不随源码提交。

## 官方安装准备

已从此前交付的对应源码重建基于 SoulLink 7.3.2 的 Fork 候选宿主和 `nexus-bgi-holder` 1.0.0。此记录只涉及小号接令插件，不是助手工作区的安装或签名要求。[待官方签名审核包](../../Build/validation-runs/711d39b90a67476f9458bcce634314f0/records/茶包小号启动器-1.0.0-待官方签名.zip)包含单一 `plugin.dll`、提交说明、版本及对应源码 SHA-256；[程序集身份检查](../../Build/validation-runs/711d39b90a67476f9458bcce634314f0/records/validate-module-identity-stdout.log)和包完整性核对均通过。保留已交付、与审核包清单对应的 `对应源码-workspace.zip`。

该审核包不能直接安装。SoulLink 的本机会话接口仅附给带作者身份的官方模块；社区离线导入不能代替。授权维护者需完成作者签名，再由官方仓库签署发布条目、展示和作者绑定并上架，之后才能从模块仓库验证安装与启停。未访问私钥、生产登录或模块后台，未改信任规则。

## 如何提 PR

1. 这次是两仓配套改动。先核对并提交茶包侧共用接令核心与测试，记下该版本，再在 SoulLink PR 写明 `NexusBgiSourceRoot` 使用的提交。SoulLink 侧分支为 [本地 Fork](../../Build/soullink-holder-fork/README.md) 的 `nexus-bgi-holder-plugin`。
2. SoulLink 分支只推送到 `kaedelcb/SoulLink`，后续由用户以 `xxwz77/SoulLink:main` 为目标提源码 PR。不要提交测试账号、真实配置、签名密钥、构建目录或未签名 ZIP。
3. 源码审核与正式模块发布各自独立。正式安装由维护者使用已有作者签名和仓库签名流程，先确认 GPL v3 对应源码和组合分发条件。源码 PR 不需要把正式签名或后台配置一并提交。
