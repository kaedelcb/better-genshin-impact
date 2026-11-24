# 设计文档 / ADR

本目录存放设计文档与架构决策记录（Architecture Decision Record）。

每份 ADR 建议记录：背景、备选方案、决策结果，以及取舍原因。

## 文档列表

- [Pulonia 任务系统设计总览与开发计划](automation-system.md)
- [BetterGI 多实例命名管道协议](multi-instance-ipc.md)
- [BGI 统一作业注册表与槲寄生调度接管 · 总计划](unified-job-registry-master-plan.md)
- [一条龙恢复公版与槲寄生承接：代码审计及执行方案（2026-09-17）](onedragon-public-compatibility-audit-2026-09-17.md)
- [公版与茶包一条龙逐项对照表（用户审查稿）](onedragon-public-vs-teabag-comparison-2026-09-17.md)
- [一条龙 R0 基线与合同（2026-09-18）](onedragon-r0-baseline-2026-09-18.md)
- R1 只读迁移器（dry-run，2026-09-18）：`Test/OneDragonMigration/`（合同回归 27/27，迁移未激活）
- [一条龙 R2 兼容矩阵与旧写入入口清单（2026-09-18）](onedragon-r2-compat-matrix-2026-09-18.md)
- [BetterGI 输入层 InputHub 设计](input-hub.md)
- [遮罩窗口（MaskWindow）统一设计](mask-window.md)
- [配置持久化链路（AllConfig 保存）优化](config-persistence.md)
- [实时触发器生命周期与启停设计](realtime-trigger.md)
- [TaskTriggerDispatcher 依赖注入改造设计](task-trigger-dispatcher-di.md)
- [游戏文本多语言（GameText）改造设计](game-text-i18n.md)
