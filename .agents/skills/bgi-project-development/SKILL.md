---
name: bgi-project-development
description: BetterGI 茶包版日常开发、跨端排障与接力。沿实际调用路径定位，按当前任务做最小修改和必要验证。纯文件操作或其他项目不触发。
---

# BGI 项目开发协作

日常按[项目入口](../../../AGENTS.md)执行。旧规格、报告和历史待办只供定向检索，不扩大授权。仅明确整版交付时读取[完整交付流程](../../../_workflow/usable-delivery-20261003/DELIVERY-FIRST-POLICY.md)。

## 定位与修改

- 核对真实工作根、分支、HEAD、相关改动和在途写者。写入前、分支或 HEAD 变化后及提交前按[分支外预检](E:/CodexData/home/skills/bgi-source-intake/SKILL.md)核验。保留未提交成果，不替换其他会话的文件。
- 从实际入口追到配置、路由和直接调用方。BGI、助手和服务端分开核；战斗、传送要确认双实现及单机/联机使用路径。按需查 `references/project-knowledge.md` 或 `references/cross-end-diagnosis.md`，不整本加载旧资料。
- 普通任务只查当前仓库。任务中心、恢复、停止、迁移、运行数据或指定历史核对，按项目入口执行一次定向历史门并复用结果。只读命中特定归档；不扫描、写入或依赖旧根。

## 涉及 UI 与交互的开发

- **修改前**，按[UI 与交互设计原则](../../../AGENTS.md#ui-与交互设计原则)确认用户实际操作路径，定向查找已有同类交互、控件和数据来源。用户指定参考功能时，核对其实际界面操作方式。
- **实现时**，检查哪些信息可以由程序获取、匹配和校验，哪些目标可以自动带出或供用户直接选择。不得直接把底层参数逐项变成要求用户手填的表单。
- **助手界面**，按实际入口选同类窗口，查其资源加载方式及控件模板。成员操作弹窗参考[切换房间](../../../MultiplayerHoeingAssistant/Views/MemberRoomSwitchWindow.cs)，在弹窗上调用 `MemberDialogTheme.Apply`，复用 `MemberDialogCard`、`MemberDialogPrimaryButton` 及默认次按钮、列表项和滚动条样式。输入框优先复用 `BasicInput`，需要统一焦点边框和窗口标题栏时参考[头像弹窗](../../../MultiplayerHoeingAssistant/Views/MemberAvatarPickerWindow.cs)的 `CompositionUiTheme.ApplyEditor` 和 `CompositionInput`。下拉框及选项用 `GoldComboBox`、`GoldComboItem`。检查局部属性、显式样式和弹出内容是否覆盖或漏用主题。
- **视觉验证**，用实际窗口或隔离宿主渲染的真实控件和同类界面对照。按改动检查默认、悬停、焦点、选中、禁用和错误反馈，缩小窗口及展开附加内容时核对文字、滚动和操作区。只测逻辑或只看源码时，明确列出未验证的画面。
- **完成前**，从普通用户视角走通本次修改的正常操作路径，检查有无多余的输入、记忆、查找、跳转和重复操作。按用户目标和参考交互设计测试，不得把实现中不合理的操作方式固化为验收标准。
- **按需执行**，将上述检查融入现有定位、修改和验证过程，不新增独立计划、报告、设计审批或审查流程，不扩大本次任务范围。

## 验证与结束

- 按实际影响选检查。文档不构建，工具用隔离样例，产品只验直接路径和必要保护边界；先查部署目标，必要时使用项目已有的 `DeployToBgiTools=false`。同一输入复用一次编译和已通过结果。资源等待、宿主故障不等于产品失败，不盲目重跑整组。
- 隔离验证按[回收说明](../../../Docs/design/mistletoe-storage-reclamation.md)使用共享预约。真实 User、第三方 JS、原始输入、未提交差异和失败证据受保护。已结束的可再生成临时产物收尾即回收，普通成功不再单独制作报告包。
- 说明改动、实际验证范围和仍未确认的行为，按授权提交本次文件。达到目标就结束。仅集成并行成果时核相关索引，仅明确授权复核时按[复核流程](../../../Docs/design/mistletoe-review-process.md)和原计次执行。
- 只有有证据的新项目经验才按 `references/memory-curation.md` 处理；全局 memory 仅按用户明确要求更新。
