# 验证产物自动回收

2026-10-31 实现。与旧存储说明冲突时，本文件和 AGENTS 的回收规则优先。累计配额和磁盘余量底线不变。

## 日常验证

- 先选能判断本次改动的最小检查。纯说明走静态检查，不为验证本身再套一层验证。需要构建时，同一输入共用一次编译和已有依赖缓存；多项检查放在同一隔离任务，结束后不依赖临时 DLL。
- `validate_command.py` 默认对成功命令超过 128 KiB 的长文本标准输出保留首尾各约 32 KiB 和省略提示，原长度记在 `result.json`。失败、超时、标准错误和小日志不裁剪。需要完整输出用于解析、取证或发布时在 `--` 前传 `--keep-full-logs`。空间不足以安全替换时保留原件。
- `validate_command.py` 将 `--reserve-bytes` 作为初始估算。估算超过共享余额或磁盘可用空间时，在账本锁内自动缩小初始预约，最低为原申请值与 4 MiB 中较小者。实际写入仍按单次上限、累计上限和磁盘余量底线检查。直接使用 `IsolatedSession` 时可传 `fit_initial=True` 启用同一行为。
- `validate_command.py` 仅在启动前因其他预约暂时占用额度时提示等待。每两秒核对预约，不持锁等待、不反复扫描历史文件；等待窗口为 60 秒与命令超时的较小值。额度释放后重新完整核准一次。实际容量不足、未知进程或命令失败不走此重试，绝不重放已启动命令。
- 只记录结论和必要证据，不为普通成功另建报告、源码副本或整套运行环境。失败后定位原因，复用已有结果；来源不明的文件不得整目录清空。

## 默认验证入口

隔离构建和测试使用以下入口，命令中的 `{artifacts}` 会替换成当前验证独占的输出目录：

```powershell
python -B tools/mistletoe/validate_command.py --root . -- dotnet test Test/MultiplayerHoeingAssistant.UnitTest/MultiplayerHoeingAssistant.UnitTest.csproj --artifacts-path "{artifacts}" -p:DeployToBgiTools=false
```

入口调用已有 Windows Job Object 执行器，保留命令、退出码、标准输出、标准错误和进程终态。非零退出码仍是失败，不因清理成功变成通过。自 2026-12-10 起，该入口使用 `IsolatedSession`，已知规模可用 `--reserve-bytes <字节数>` 明确初始预约。整个独占输出的多命令流程也可在 `IsolatedSession(root, purpose, reserve_bytes=...)` 中使用 `guard.temporary_output()`，所有外部命令必须经 `process_runner.run` 登记与监管，不另起未受控子进程；待后续检查全部完成后再退出。隔离验证不同 nonce 目录可真实并行，预约、更新和结算使用短时共享账本锁；共享输出的旧 Session 仍然独占。

正常终止（包括已确认进程结束的失败）后，Session 自动回收上述独占输出中的 `.dll`、`.pdb`、`.exe`；另外回收 MSBuild `*.FileListAbsolute.txt` 明确登记且位于输出 bin/obj 下的模型、编译资源和复制的图片/本机库等资源。生成清单保留并绑定 SHA256；`.deps.json` 中 runtimeTargets/native 明确列出的本机库和跨平台包也可回收。未列入这些清单的图片、模型或压缩包不自动删除。日志、JSON、TRX、源码、截图、配置、User/data 子目录和受 Git 跟踪文件保留。进程终态未知，或恢复标记缺少同一 Job 的零进程终态证明时不清理。同一验证请求和 Job 已有 active_processes=0 的清理证明时，可以回收明确登记的产物，但原异常、恢复标记和失败状态完整保留，不授权恢复执行或改成成功。文件锁阻挡的项保留待回收清单；无其他活动预约时，后续 Session 在计算配额前自动重试已登记清单。当前隔离任务已确认终态后，仍持有自身预约，因而可以在不持共享账本锁的情况下回收独占输出；其他任务不能回收该范围。异常退出但已证明终态或未启动进程的临时输出，会在后续无活动预约时补做回收。

新建 `IsolatedSession.temporary_output()` 时，账本用 `temporary_msbuild` 标记本轮独占的 `artifacts`。仅此范围额外回收 `obj/<项目>` 下标准命名的 NuGet 还原文件、WPF 编译中间件（含未写入完整生成清单的 `.g.resources` 等），以及 MSBuild 的 `*.FileListAbsolute.txt` 或 `obj` 下 `PublishOutputs.*.txt` 清单明确列出的 `bin`、`out` 内 `Assets` 和 `dicts` 中的表格、字典、图片和模型副本。发布清单不授权删除发布包、普通日志或配置。成功和已确认结束的失败都执行；账本按清理后剩余文件计量。文件被占用时按原清单重试，身份或内容变化则保留。旧任务不补标，用户数据、快照、日志和其他证据的保护不变。

启动请求尚未写入便失败时，进程执行器在失败记录和同一 Job 的零活动进程清理记录中分别记录 `launch_attempted=false`。只有两份证据一致、且不存在启动中、进程身份、输出或运行终态记录，才允许结算缺失启动请求的预约。旧版 `validate_command.py` 的同类失败仅识别原有独占目录、命令记录、空 stdin、同一 Job 零进程清理及无启动证据的固定布局，不补造原请求、不改写失败记录；尝试过启动、证据不符或记录损坏仍阻断恢复。

隔离验证执行器确认辅助进程正常退出、同一 Job 活动进程为零并读到命令退出码后，先以小型终态记录写入 `validation-tree-terminal.json`，再做最终计量。若所有者在计量或发布结果时中断，仍保留原始失败和启动标记。标准 `validate_command.py` 布局中，缺少 `validation-cleanup.json` 时，只能依据已落盘的同一 Job 零进程终态、完整请求与命令、辅助进程身份和原退出结果一致性结算为 `failed`；不补写证明，不标绿，仍执行原计量及回收限制。缺失或冲突的证据、仅有命令退出码、进程号消失或 Job 名称无法打开均不足以解除 `unknown`。

这不是任意 bin/obj 的通用清空器。普通 `track()`、产品运行目录、源码快照和收据绑定输出不自动降级为临时目录。已有脚本要使用 `temporary_output()` 或上述入口才有收尾回收；无法安全分类的旧资料不会仅因过期被删除。

## 历史产物一次性登记与清理

先核对任务结论、目录来源、当前进程及引用，再指定 Build 下具体的生成输出目录，或 Test/<项目>/bin|obj 下的具体配置目录；不能传整个 Build、任务根或产品运行目录。Test 的资源生成清单可来自同项目 obj；分别指定的 bin/obj 输出也会共享清单核对。工具在共享锁内冻结精确文件清单及 SHA256，随后删除符合条件的二进制及有生成清单佐证的资源副本，保留目录和其他内容：

```powershell
python -B tools/mistletoe/storage_limits.py --root . --reclaim-output "绝对路径/Build/任务/artifacts" --reason "已完成任务的可重新生成隔离构建输出；结论保留于具体记录路径"
python -B tools/mistletoe/storage_limits.py --root . --reclaim-pending
```

回收记录存于 Git common-dir 的 `mistletoe-storage-control/reclamation`，记录路径、原文件大小、SHA256、删除结果及原因，不改历史失败状态，不清账本。重试时文件身份或内容改变则保留；拒绝链接/重解析路径，不修改硬链接的内容或属性；Windows 共享只读副本使用带映像占用检查的原生删除接口，仅移除核定的旧路径，失败则保留待处理。独立只读生成副本允许解除自身只读属性后删除。分别记录移除路径的逻辑字节和最后一个硬链接被移除的文件字节，后者仍不是 NTFS 实际簇释放量。

没有后台任务、轮询服务或扩容弹窗。容量不足时先处理已登记的回收项；仍不足则报告真实不足，不能悄悄提高上限或删除未登记的用户资料。

## 日常自动回收与存储阻断排查（2026-12-01）

- 普通隔离构建/测试继续使用 `validate_command.py`，默认复用 NuGet 自己的现有依赖缓存，不为每次验证复制整份包库。MSBuild 生成清单明确登记的 obj 中间文件（如 `.g.cs`、`.baml`、`.cache`）也纳入回收；未登记源码、日志、JSON、TRX、User/data 保留。
- 已登记的 `prepared-local-feed-verification` 独占离线 NuGet 缓存，在结束或下一次 Session 预约前核每个 restore Job 的零进程终态和明确的本地包源。仅当缓存归档与原包源的独立归档字节一致时，逐文件核归档成员内容并回收相同副本；原包源、修改过的文件、元数据及保护路径保留。没有匹配源或终态证据时不删除，不将该规则泛化到其他 `packages` 或共享 NuGet 目录。
- 回收记录和原失败状态保留，下一次预约前持共享锁处理已批准的回收计划，再按现存文件计量。回收结果在预约失败时也持久化。不以历史预约总量作为占用。
- `python -B tools/mistletoe/storage_limits.py --root . --status` 查询保留量、预约、可用额度、磁盘余量和锁状态。Windows 本地 NTFS 首次全扫，随后根据只读 USN 日志的文件和父目录编号重扫受影响的登记目录；跨目录硬链接仍按卷和文件身份去重。`measurement` 显示方式、复用和重扫的目录数。仅更新共享控制目录下可重建的 `status-index-v1.z`，不改账本、预约或系统日志。索引损坏、卷日志无权限、断档或变更跨度过大时，受影响范围退回全量扫描。
- 日常查询是诊断快照，不是配额许可。持续写入可能合并事件；已观察到未关闭的写入会继续复查。需要实时核准时用 `--status --full`，跳过索引且不更新它。预约、扩容和删除检查始终直接核对实际文件，不使用增量结果。
- `--reclaim-pending` 在无活动预约的共享锁内补做已知终态产物与上述离线缓存的回收并报告净减少量。不得抢现有长锁或回收活动/未知范围。真正的额度异常会报告保留量、活动预约、请求量和上限。
- 发布源码快照可能包括未提交修改，现有发布脚本只在其输入仍可验证时删除；历史快照不能仅凭已完成或存在 Git 提交就整目录回收。对已登记的 `local-release-package`，要求每个 Job 的零进程终态、明确的构建源码提交及其 Git 文件列表；只回收快照内具体 bin/obj 目录由 MSBuild 清单明确证明的生成文件，并排除原提交及当前索引中的文件、保护路径、未登记文件和收据绑定输出。保留原始源码、日志、最终发布包及其他证据。

2026-11-01 补齐：不再遗漏 MSBuild 生成清单中的资源副本和旧测试配置输出。只读硬链接删除标志参考 [Microsoft 文件处置说明](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddk/ns-ntddk-_file_disposition_information_ex)，本机测试确认保留链接的内容及属性不变。
