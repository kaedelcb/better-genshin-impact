# SoulLink P0：本机临时用户验证

日期：2026-12-14。接续 [P0 离线记录](soullink-p0-validation-20261214.md)，不替换此前产物或补写此前的验收结论。助手基线 `9e3119d1e`，SoulLink Fork `731ba44b`。用户确认在本电脑使用临时用户继续验证，不借用在用用户、助手配置和房间。

## 实机前置检查

- 本机 Windows 11 Pro。通过 Windows 会话接口观察到两个不同登录同时为 `Active`：当前控制台及既有 RDP 会话；不是根据 `fSingleSessionPerUser` 推断并发。RDP 监听已运行，系统未报告有限的连接上限。以上只是该机预检事实，不代表其他 Windows 11 机器均支持并发。
- 两个测试环回地址 TCP 可达；预检没有尝试登录，没有改 RDP 服务、策略、监听端口或用户配置。
- 验证只使用本轮生成的两个标准本地用户，分别核对唯一 SID。仅授予原有「远程桌面用户」组权限，不给管理员权限；密码经匿名管道传入，不写配置或日志。记录原会话的 ID、登录时间、所在账号及状态；只报告保护结果，不记真实账号身份。

## 试验和结论

隔离副本增加仅 P0 可触发的入口，复用 SoulLink 原 `rdp` 命令、IPC、账号核验、Windows RDP ActiveX 界面和会话控制。该入口关闭代理投送，不走正常产品启动，不注册自动任务。宿主为独立离屏窗口，既有 WPF 视图的归属切换不触碰在用桌面。此轮不声明各后端已通过，也不连接真实房间。

**首次运行**：[两次原 `rdp connect` 均成功](../../Build/validation-runs/000255ba1f38419a9d0336140bf1ff1a/records/local-real-rdp-stdout.log#L1-L7)，Windows 确认两个新用户各有独立活动会话，原登录状态未变；两名临时用户及本轮产生的用户配置已清理，[进程数归零](../../Build/validation-runs/000255ba1f38419a9d0336140bf1ff1a/records/local-real-rdp-tree-terminal.json)。整体退出码非零：[宿主切换试验的前置断言停止](../../Build/validation-runs/000255ba1f38419a9d0336140bf1ff1a/records/local-real-rdp-stderr.log)，原因是试验用代理可能填充的控件缓存字段判定 Windows 会话；本轮关闭代理，不能以该字段为空推定 RDP 没连上。改用原会话服务核对当前登录 ID、SID、登录时间，并以原控件连接代次检查是否重连，只调整隔离试验，不调整产品。

**定向重试最终通过**，试验退出码 `0`。[原始日志](../../Build/validation-runs/156764a0eb7b4db09af77620b78986ca/records/local-real-rdp-stdout.log#L1-L12) · [退出码](../../Build/validation-runs/156764a0eb7b4db09af77620b78986ca/records/p0-local-result.json) · [零进程终态](../../Build/validation-runs/156764a0eb7b4db09af77620b78986ca/records/local-real-rdp-tree-terminal.json)。

| 本机试验 | 结果 |
|---|---|
| 小号启动器 → SoulLink | 链接当前助手未修改的 `HostLaunchAgent` 并调用真正的 `Process.Start`。启动器拉起原 `rdp connect`，实际登录第一个临时 Windows 用户；重复派发沿用原回执，没有重复发起。作业由进程内测试替身注入，不经真实房间。 |
| 两路桌面同时在线 | 第二个临时用户通过原 CLI 实际连接。两个临时桌面都处于活动状态，两个原有 Windows 登录身份与状态不变。此轮实际后端为 SoulLink 的 Windows RDP。 |
| 原视图切换与交还 | 同一真实 SoulLink WPF 窗口由独立离屏宿主承载。切换目标、隐藏、恢复、交还窗口后，两个控件实例、连接代次和 Windows 登录身份均不变。这里验证的是视图选择与连接保持，不等于人工键鼠、全屏、跨 DPI 均已通过。 |
| 仅断开画面 | 对其中一个临时用户执行原 `rdp disconnect`，该 Windows 登录仍存在；另一测试桌面和既有登录不变。 |
| 清理 | 两个本轮创建的测试用户及其本轮配置已清理，复查余数 `0`；原有两份助手仍在原有 Windows 会话。隔离源码及编译副本已回收，保存日志与试验结果。 |

**结论**：本机可用临时用户验证，另一台电脑或虚拟机并非必要条件。证据支持沿用 SoulLink 原窗口和助手原启动链；未用真实房间、未跑游戏任务、未验证成员上线，也没有改动、提交或推送产品源码。
