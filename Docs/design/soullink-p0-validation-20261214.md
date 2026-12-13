# SoulLink 接入 P0 验证记录

日期：2026-12-14。依据：[接入方案 v2.0](soullink-multi-user-integration.md)。助手基线 `9e3119d1e`，[SoulLink Fork](https://github.com/kaedelcb/SoulLink/tree/731ba44b0b6e377d661348380e5b644f95d3dfb3)基线 `731ba44b`。本轮只做技术验证，不实施 P1，不修改现有业务。

**结论：离线承载路径验证通过，P0 的真实双桌面和房间端到端验收未完成。** 现有 SoulLink WPF 窗口可以在模拟连接不中断的前提下接受并释放跨进程窗口所有权。助手与协调端现有业务通过 135 个定向用例。保留复用原视图与原小号流程的方案，不据此宣布产品化嵌入已通过。

## 验证边界

- 当前机器已有两份真实助手运行。本轮不操作这些进程，不读写其真实配置，不新建、连接、改密或注销真实用户，不连接真实房间。
- 用户批准安装 .NET 11。由 WinGet 安装微软 `Microsoft.DotNet.SDK.11` `11.0.101`，安装包校验通过；复核 SDK 和 Windows Desktop Runtime `11.0.1` 已就绪，保留原有 .NET 7/8/10。
- 下列测试只有在实际运行、输出满足条件时才标为通过。模拟用户、模拟传输及进程内房间不是实际 RDP 和联机验收。

## 已取得的证据

| 检查 | 结果 | 能证明及不能证明的内容 |
|---|---|---|
| 两个真实但独立的离屏 WPF 窗口 | 通过。不同进程建立窗口所有权，解除后窗口在宿主退出时存活；本机试验中未解除的窗口也仍存在且可见 | 可以尝试由插件自己承载和交还视图；不能假定宿主退出会自动隐藏或释放视图。实验不代表 SoulLink 控件或真实桌面已接入 |
| 助手相关用例 | 实际测试 64 通过，命令退出码 `0` | 当前代码通过本机启动动作兼容、重复请求、配对、登录启动及任务事件相关用例；没有调用 SoulLink 或运行真实小号 |

- 窗口：[输出](../../Build/validation-runs/2176becc3f0e44e7a7c03334b8707776/records/validation-stdout.log)、[零进程终态](../../Build/validation-runs/2176becc3f0e44e7a7c03334b8707776/records/validation-tree-terminal.json)。
- 助手：[命令](../../Build/validation-runs/4af25c245298453b9ebfea0df033f7fe/records/command.json)、[测试结论](../../Build/validation-runs/4af25c245298453b9ebfea0df033f7fe/records/validation-stdout.log#L312-L315)、[零进程终态](../../Build/validation-runs/4af25c245298453b9ebfea0df033f7fe/records/validation-tree-terminal.json)。构建出现既有 `SharpCompress 0.38.0` 包告警 `NU1902`，不属于本次修改或通过条件。
- 初次并发预约隔离输出时遇到存储账本锁。安装程序的直接下载尝试未执行安装；最终走 WinGet。重试按顺序使用原 `IsolatedSession`，没有绕开存储限制、改写账本或关闭其他进程。

## SoulLink 实际窗口和房间夹具结果

- SoulLink 构建：首轮校验 1,788 个 Fork 文件并[编译零错误](../../Build/validation-runs/a2b6e62cfa604b25a7084207ce220840/records/build-offline-soullink-stdout.log#L223)，但命令退出后仍有本次子构建进程存活，验证入口按失败处理且[清理归零](../../Build/validation-runs/a2b6e62cfa604b25a7084207ce220840/records/build-offline-soullink-cleanup.json)。禁用本次嵌套共享编译后[构建和进程终态通过](../../Build/validation-runs/096a479bdb9946659b0f416c42f9839d/records/build-offline-soullink-tree-terminal.json)。
- 原始 SoulLink 离线启动夹具 [通过](../../Build/validation-runs/096a479bdb9946659b0f416c42f9839d/records/desktop-startup-stdout.log)，覆盖原窗口启动、按账号授权、两个模拟目标以及手动打开不重复连接。
- 原始标签页夹具 [前段通过](../../Build/validation-runs/096a479bdb9946659b0f416c42f9839d/records/desktop-tabs-stdout.log)，覆盖打开两个所选账号、保持已有模拟连接、隐藏后不重开、恢复帧和比例。整组退出码 `68`：[仅渲染夹具等待超时](../../Build/validation-runs/096a479bdb9946659b0f416c42f9839d/records/desktop-tabs-stderr.log)，尚未确定原因。不把前段通过当整组通过；跨进程承载用单独探针验证。
- 首次承载探针未实际设置窗口所有者：它在[自身窗口的屏幕外位置/初始所有者联合前置断言处停止](../../Build/validation-runs/56bc498ef377455b889b4ef3c0def755/records/desktop-owned-stderr.log)。这不是对 SoulLink 承载能力的否定；最后一次定向重试改为核对本试验窗口确属离线进程、已有所有者若非空也属于该进程，再将自己的测试窗口移到屏幕外。未解除账号、进程或授权边界。
- 房间上线及回执定向测试已完成：[71 个用例通过](../../Build/validation-runs/1537c796a59a4600aed0edab964aff1d/records/validation-stdout.log#L112-L115)，Job [确认归零](../../Build/validation-runs/1537c796a59a4600aed0edab964aff1d/records/validation-tree-terminal.json)。进程内房间覆盖了连接不等于 `Ready`、正确成员在正确房间报名、迟到回执和重启不导致重复动作；并没有运行真实小号。
- **最终承载探针通过**：[输出](../../Build/validation-runs/98921fbe777e4d0bb8b7e6f8ba065559/records/desktop-owned-stdout.log#L1-L7)、[退出码](../../Build/validation-runs/98921fbe777e4d0bb8b7e6f8ba065559/records/hosted-result.json)、[零进程终态](../../Build/validation-runs/98921fbe777e4d0bb8b7e6f8ba065559/records/desktop-owned-tree-terminal.json)。只在隔离源码副本给现有离线夹具加定向断言。在真实的 SoulLink WPF 窗口同时持有两个模拟连接时，设另一个进程的离屏 WPF 窗口为所有者，验证隐藏、显示、解除所有权；原 HWND 和 A2/A3 的连接引用不变，未重复启动或释放连接。该探针在完成目标后退出，不修复也不掩盖原始标签页夹具的超时。

## 对选型的影响和剩余验收

- 优先保留原生视图承载路线。目前证明的是**独立窗口所有权与连接生命周期可配合**，不是内容区裁剪、触控/键鼠、跨权限窗口操作或完整嵌入已经解决。临时探针没有在助手里实现插件入口。
- 宿主退出时不能假定被管理窗口自行隐藏；应由 SoulLink 检测宿主离开并恢复独立显示。不要为了嵌入提升助手权限或削弱 SoulLink 原授权。
- 现有启动、房间、报名逻辑继续复用。135 个用例没有执行 SoulLink → 真实 RDP → 子会话助手 → 隔离房间上线的完整链路。
- **下一项只做真实隔离联调**：使用一台可测试的 Windows 虚拟机或专用测试机，两个可安全处置的测试账号（其中一个不绑定 BGI）、独立配置和隔离房间。核对同一 RDP 实例、多画面、键鼠归属、跨 DPI/全屏、退出恢复、以及正确成员的实际上线和慢连接回执。未发现本机已有可用隔离双用户样本或 Windows 沙箱；不使用正在运行的助手和真实房间凑验收。
- 本轮自建 Fork 快照和编译副本已清理。助手和协调端构建输出由预约工具回收生成程序及符合条件的资源，保留小型元数据、警告日志、验证命令和证据。未动其他会话产物。没有提交或推送。
