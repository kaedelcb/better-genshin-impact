# 腾讯云协调服务器一键更新

在这台 Windows 电脑上双击 [Deploy-Coordinator.cmd](Deploy-Coordinator.cmd)，就会更新 `bgi-coordinator:/opt/bgi-coordinator` 的协调服务。工具使用本机现有的 Git、Python 和 SSH 配置，无需打开腾讯云控制台。

工具从当前仓库的 **HEAD 提交** 打包 `BgiCoordinatorServer`。请先确认切到了要发布的版本并提交改动；暂存但未提交的内容也不会上传。终端会显示实际提交号。同一提交已经在线且健康时不会重启。

上传校验和 Docker 构建完成后，工具才会重建 `coordinator`，重建期间联机会短暂断开。服务器上的 Compose 主文件、override、房间日志和 `bgi-update` 安装包均保留；本工具更新的是协调服务程序，发布 BGI 客户端安装包仍是单独的操作。

看到“已部署”即表示新镜像和 `/health` 均已确认。切换失败时工具会尝试恢复旧镜像，只有确认旧服务恢复才显示“已回退”。如果连接断开或提示“需检查”，先用下方命令核对现网；旧镜像保留在 `bgi-coordinator-coordinator:deploy-previous`。不要在工具运行时同时执行手工部署或修改 Compose 配置。

在仓库根目录执行以下命令，只检查 SSH、Compose 和服务健康，不上传、不重启：

```powershell
python -X utf8 tools/coordinator-deploy/deploy.py --check
```

如果换电脑，需先配置名为 `bgi-coordinator` 的 SSH 连接及密钥，核对并登记服务器主机指纹。脚本使用现有 SSH 凭据，不保存服务器密码。

## 定时自动更新

发布工作台中打开「服务器部署 → 定时部署」，选择本地分支和执行时间。主界面会直接显示当前计划。可以在设置窗口查看状态、关闭计划、打开最近日志或查看历史。计划任务运行 `%LOCALAPPDATA%\BetterGI\CoordinatorDeploy\tool` 下的稳定副本，工作台更新后仍可执行；再次保存计划会刷新这份副本。

每次定时运行都会在 `%LOCALAPPDATA%\BetterGI\CoordinatorDeploy\runs\` 下保留一份带时间的日志，并把结果（已部署、跳过、推迟、失败）追加到 `history.jsonl`。最近一次运行仍写入 `last-scheduled-run.log`。工作台最小化后会缩到托盘，双击托盘图标恢复。

也可以在仓库根目录运行以下命令，按 Windows 本机时区注册每日定时任务。示例使用本机时间 `04:30` 和本地分支 `main-OldTeaBag-B192`，按需替换。任务由当前 Windows 账户执行，届时电脑需处于唤醒状态且该账户已登录，发布工作台可以关闭。

```powershell
python -B -X utf8 tools/coordinator-deploy/schedule.py enable --at 04:30 --branch main-OldTeaBag-B192
```

任务比较该本地分支的最新提交和现网镜像标注的提交，不自动拉取远端或切换分支。只有确认分支接续现网提交且 `BgiCoordinatorServer` 源码有变化才构建。构建前和切换前均核对房间任务，忙碌或等待重连时每隔 15 分钟重试，最多等待两小时。房间状态无法确认或版本无法比较时，日志会记录失败原因。手动部署可以在定时候选镜像构建期间继续进行，定时任务会在切换前重新检查现网。

查看开关、下次执行时间、上次结果和日志路径：

```powershell
python -B -X utf8 tools/coordinator-deploy/schedule.py status
```

停止未来触发和等待中的重试，已经进入部署的尝试可以完成：

```powershell
python -B -X utf8 tools/coordinator-deploy/schedule.py disable
```
