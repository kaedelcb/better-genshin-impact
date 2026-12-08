"""Configure daily coordinator deployment in Windows Task Scheduler."""

import argparse
import csv
from datetime import datetime
import json
import os
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid
import xml.etree.ElementTree as ET


SCRIPT = Path(__file__).resolve()
REPO = SCRIPT.parents[2]
TASK = r"\BetterGI Coordinator Scheduled Deployment"
XML_NS = {"task": "http://schemas.microsoft.com/windows/2004/02/mit/task"}
ACTION_PATH = "task:Actions/task:Exec/"
MARKER = "BetterGI Coordinator Schedule v1:"
RETRY_SECONDS = 15 * 60
DEFERRED = 75


def windows_command(*args):
    return subprocess.run(args, stdin=subprocess.DEVNULL, capture_output=True, encoding="oem", errors="replace")


def require_success(result):
    if result.returncode:
        raise RuntimeError(result.stderr.strip() or result.stdout.strip() or f"退出码 {result.returncode}")
    return result.stdout


def task_config():
    result = windows_command("schtasks.exe", "/Query", "/TN", TASK, "/XML")
    if result.returncode:
        listing = require_success(windows_command("schtasks.exe", "/Query", "/FO", "CSV", "/NH"))
        if any(row and row[0].casefold() == TASK.casefold() for row in csv.reader(listing.splitlines())):
            require_success(result)
        return None
    xml = result.stdout.partition("?>")[2] if result.stdout.startswith("<?xml") else result.stdout
    config = ET.fromstring(xml.strip())
    actions = config.find("task:Actions", XML_NS)
    arguments = config.findtext(ACTION_PATH + "task:Arguments", "", XML_NS)
    description = config.findtext("task:RegistrationInfo/task:Description", "", XML_NS)
    if actions is None or len(actions) != 1 or not description.startswith(MARKER):
        raise RuntimeError("同名计划任务属于其他工作区或程序，请在原工作区管理。")
    metadata = json.loads(description[len(MARKER):])
    if not isinstance(metadata, dict):
        raise RuntimeError("计划任务的设置不匹配，未修改任务。")
    repository = metadata.get("repo")
    if not isinstance(repository, str) or os.path.normcase(repository) != os.path.normcase(str(REPO)):
        raise RuntimeError("同名计划任务属于其他工作区，请在原工作区管理。")
    branch, token = metadata.get("branch"), metadata.get("token")
    if (not isinstance(branch, str) or not branch or not isinstance(token, str) or not re.fullmatch(r"[0-9a-f]{32}", token)
            or not arguments.endswith(" " + subprocess.list2cmdline(task_options(branch, token)))):
        raise RuntimeError("计划任务的设置不匹配，未修改任务。")
    return config, branch


def task_options(branch, token):
    return [f"--repo={REPO}", "run", f"--branch={branch}", f"--id={token}"]


def task_arguments(branch, token):
    return subprocess.list2cmdline(["-I", "-B", "-X", "utf8", str(SCRIPT), *task_options(branch, token)])


def task_definition(branch, at, sid):
    root = ET.Element("Task", {"version": "1.2", "xmlns": XML_NS["task"]})
    token = uuid.uuid4().hex
    ET.SubElement(ET.SubElement(root, "RegistrationInfo"), "Description").text = MARKER + json.dumps(
        {"repo": str(REPO), "branch": branch, "token": token}, ensure_ascii=True)
    triggers = ET.SubElement(root, "Triggers")
    trigger = ET.SubElement(triggers, "CalendarTrigger")
    ET.SubElement(trigger, "StartBoundary").text = at.isoformat()
    ET.SubElement(trigger, "Enabled").text = "true"
    ET.SubElement(ET.SubElement(trigger, "ScheduleByDay"), "DaysInterval").text = "1"
    principal = ET.SubElement(ET.SubElement(root, "Principals"), "Principal", {"id": "Author"})
    ET.SubElement(principal, "UserId").text = sid
    ET.SubElement(principal, "LogonType").text = "InteractiveToken"
    ET.SubElement(principal, "RunLevel").text = "LeastPrivilege"
    settings = ET.SubElement(root, "Settings")
    ET.SubElement(settings, "MultipleInstancesPolicy").text = "IgnoreNew"
    ET.SubElement(settings, "DisallowStartIfOnBatteries").text = "false"
    ET.SubElement(settings, "StopIfGoingOnBatteries").text = "false"
    ET.SubElement(settings, "Enabled").text = "true"
    ET.SubElement(settings, "ExecutionTimeLimit").text = "PT0S"
    action = ET.SubElement(ET.SubElement(root, "Actions", {"Context": "Author"}), "Exec")
    ET.SubElement(action, "Command").text = sys.executable
    ET.SubElement(action, "Arguments").text = task_arguments(branch, token)
    ET.SubElement(action, "WorkingDirectory").text = str(SCRIPT.parent)
    return ET.ElementTree(root)


def enable(branch, at):
    ref = f"refs/heads/{branch}"
    subprocess.run(["git", "-C", str(REPO), "check-ref-format", ref], check=True)
    subprocess.run(["git", "-C", str(REPO), "show-ref", "--verify", "--quiet", ref], check=True)
    hour = datetime.strptime(at, "%H:%M").time()
    sid = next(csv.reader(require_success(windows_command("whoami.exe", "/user", "/fo", "csv", "/nh")).splitlines()))[1]
    exists = task_config() is not None
    with tempfile.TemporaryDirectory(prefix="bgi-coordinator-task-") as temp:
        xml = Path(temp) / "task.xml"
        task_definition(branch, datetime.combine(datetime.now().date(), hour), sid).write(xml, encoding="utf-16")
        args = ["schtasks.exe", "/Create", "/TN", TASK, "/XML", str(xml)]
        if exists:
            args.append("/F")
        require_success(windows_command(*args))
    print(f"已启用：每天 {hour:%H:%M}（Windows 本机时间），本地分支 {branch}。")


def log_path():
    return Path(os.environ["LOCALAPPDATA"]) / "BetterGI" / "CoordinatorDeploy" / "last-scheduled-run.log"


def is_enabled(config):
    return config.findtext("task:Settings/task:Enabled", "true", XML_NS).lower() in {"true", "1"}


def status_data(item):
    data = {"configured": item is not None, "enabled": False, "log": str(log_path())}
    if item is not None:
        config, branch = item
        start = config.findtext("task:Triggers/task:CalendarTrigger/task:StartBoundary", "", XML_NS)
        data.update(enabled=is_enabled(config), branch=branch, at=datetime.fromisoformat(start).strftime("%H:%M"))
    return data


def run(branch, token):
    deadline = time.monotonic() + 2 * 60 * 60
    expected = task_arguments(branch, token)
    log = None
    try:
        while True:
            item = task_config()
            if item is None or not is_enabled(item[0]) or item[0].findtext(
                    ACTION_PATH + "task:Arguments", "", XML_NS) != expected:
                return 0
            if log is None:
                path = log_path()
                path.parent.mkdir(parents=True, exist_ok=True)
                log = path.open("w", encoding="utf-8")
                print(f"[{datetime.now():%F %T}] 定时更新本地分支 {branch}", file=log, flush=True)
            result = subprocess.run(
                [sys.executable, "-I", "-B", "-X", "utf8", str(SCRIPT.with_name("deploy.py")),
                 f"--repo={REPO}", f"--scheduled-branch={branch}"],
                cwd=SCRIPT.parent, stdout=log, stderr=subprocess.STDOUT, check=False,
            )
            print(f"[{datetime.now():%F %T}] 退出码 {result.returncode}", file=log, flush=True)
            if result.returncode != DEFERRED or time.monotonic() + RETRY_SECONDS > deadline:
                return result.returncode
            time.sleep(RETRY_SECONDS)
    finally:
        if log is not None:
            log.close()


def main():
    global REPO
    parser = argparse.ArgumentParser(description="管理协调服务器每天定时更新")
    parser.add_argument("--repo", type=Path, help=argparse.SUPPRESS)
    commands = parser.add_subparsers(dest="command", required=True)
    setup = commands.add_parser("enable", help="安装或更新每日计划任务")
    setup.add_argument("--at", required=True, help="Windows 本机时间 HH:MM")
    setup.add_argument("--branch", required=True, help="指定本地 Git 分支")
    status = commands.add_parser("status", help="查看状态、分支、执行时间和日志位置")
    status.add_argument("--json", action="store_true", help=argparse.SUPPRESS)
    commands.add_parser("disable", help="停止未来触发和等待中的重试")
    runner = commands.add_parser("run")
    runner.add_argument("--branch", required=True)
    runner.add_argument("--id", required=True)
    args = parser.parse_args()
    if args.repo is not None:
        REPO = args.repo.resolve(strict=True)
    if args.command == "enable":
        enable(args.branch, args.at)
    elif args.command == "run":
        return run(args.branch, args.id)
    elif args.command == "disable":
        if task_config() is not None:
            require_success(windows_command("schtasks.exe", "/Change", "/TN", TASK, "/Disable"))
        print("定时更新已关闭。已经进入部署的尝试可以完成。")
    else:
        item = task_config()
        if args.json:
            print(json.dumps(status_data(item), ensure_ascii=False))
        elif item is None:
            print("尚未配置定时更新。")
        else:
            result = windows_command("schtasks.exe", "/Query", "/TN", TASK, "/V", "/FO", "LIST")
            print(require_success(result).strip())
            print(f"最近一次运行日志：{log_path()}")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, RuntimeError, ValueError, ET.ParseError, subprocess.CalledProcessError) as error:
        print(f"[失败] {error}", file=sys.stderr)
        sys.exit(1)
