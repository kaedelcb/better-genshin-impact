"""Ship the committed coordinator source to the configured SSH target."""

import argparse
import base64
import hashlib
import os
from pathlib import Path
import re
import shlex
import subprocess
import sys


TOOL_DIR = Path(__file__).resolve().parent
REPO = TOOL_DIR.parents[1]
SSH_TARGET = "bgi-coordinator"
SERVER_ROOT = "/opt/bgi-coordinator"
HEALTH_URL = "http://127.0.0.1:8080/health"


def git(*args):
    return subprocess.check_output(["git", "-C", str(REPO), *args])


def remote(script, mode, revision="", archive=b"", base="", *, read_revision=False):
    digest = hashlib.sha256(archive).hexdigest() if archive else ""
    args = ["bash", "-c", script, "coordinator-deploy", mode, SERVER_ROOT, HEALTH_URL, revision, digest, base]
    if mode in {"scheduled", "scheduled-revision"}:
        # Keep the Windows SSH command constant; send the script and binary archive over stdin.
        encoded = base64.b64encode(archive)
        command = "python3 -I -B -"
        payload = (
            "import base64, subprocess\n"
            f"result = subprocess.run({args!r}, input=base64.b64decode({encoded!r}))\n"
            "raise SystemExit(result.returncode)\n"
        ).encode("utf-8")
    else:
        # Send the script as ASCII base64: Windows OpenSSH can mangle the
        # non-ASCII messages in apply.sh before the remote shell parses it.
        encoded = base64.b64encode(script.encode("utf-8")).decode("ascii")
        remote_args = shlex.join(["coordinator-deploy", mode, SERVER_ROOT, HEALTH_URL, revision, digest, base])
        command, payload = f"bash -c \"$(printf %s '{encoded}' | base64 -d)\" {remote_args}", archive
    result = subprocess.run([
        "ssh", "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
        "-o", "UpdateHostKeys=no", "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15",
        "-o", "ServerAliveCountMax=3", "-o", "LogLevel=ERROR", SSH_TARGET, command,
    ], input=payload, stdout=subprocess.PIPE if read_revision else None, check=False)
    if result.returncode == 255:
        print("SSH 连接失败或中断，无法确认本次结果。请先运行 --check 核对现网版本。", file=sys.stderr)
    return result


def scheduled_deploy(script, branch):
    common = Path(os.fsdecode(git("rev-parse", "--path-format=absolute", "--git-common-dir").rstrip(b"\r\n")))
    if not common.is_absolute() or not common.is_dir():
        raise OSError("无法确认工作台的服务器任务记录位置。")
    try:
        (common / "release-studio" / "coordinator-pending.json").lstat()
    except FileNotFoundError:
        pass
    else:
        print("[推迟] 发布工作台还有未确认的服务器任务，请先检查服务器。", flush=True)
        return 75
    ref = f"refs/heads/{branch}"
    git("check-ref-format", ref)
    revision = git("rev-parse", "--verify", f"{ref}^{{commit}}").decode("ascii").strip()
    current = remote(script, "scheduled-revision", read_revision=True)
    if current.returncode:
        return current.returncode
    base = current.stdout.strip()
    if not re.fullmatch(rb"[0-9a-f]{40}", base):
        print("[失败] 现网镜像缺少可信提交号，请先核对现网版本。", file=sys.stderr)
        return 1
    base = base.decode("ascii")
    if base == revision:
        print(f"[跳过] {branch} 的提交已在运行：{revision}", flush=True)
        return 0
    ancestry = subprocess.run(
        ["git", "-C", str(REPO), "merge-base", "--is-ancestor", base, revision], check=False,
    )
    if ancestry.returncode:
        print(f"[失败] 无法确认 {branch} 接续现网提交 {base}，请核对定时更新分支。", file=sys.stderr)
        return 1
    if git("rev-parse", f"{base}:BgiCoordinatorServer") == git("rev-parse", f"{revision}:BgiCoordinatorServer"):
        print(f"[跳过] {branch} 的协调服务器源码与现网提交相同。", flush=True)
        return 0
    print(f"定时更新：{branch} / {revision}，现网提交：{base}", flush=True)
    archive = git("archive", "--format=tar.gz", f"{revision}:BgiCoordinatorServer")
    return remote(script, "scheduled", revision, archive, base).returncode


def main():
    global REPO
    parser = argparse.ArgumentParser(description="更新腾讯云 BetterGI 协调服务器")
    parser.add_argument("--repo", type=Path, help=argparse.SUPPRESS)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", action="store_true", help="只读检查连接、现网健康和部署前提")
    mode.add_argument("--scheduled-branch", metavar="BRANCH", help="有变更且房间空闲时部署指定本地分支")
    args = parser.parse_args()
    if args.repo is not None:
        REPO = args.repo.resolve(strict=True)

    script = (TOOL_DIR / "apply.sh").read_text(encoding="utf-8")
    print(f"目标：{SSH_TARGET}:{SERVER_ROOT}", flush=True)
    if args.check:
        return remote(script, "check").returncode
    if args.scheduled_branch is not None:
        return scheduled_deploy(script, args.scheduled_branch)

    revision = git("rev-parse", "--verify", "HEAD^{commit}").decode("ascii").strip()
    print(f"版本：{revision}（当前已提交的协调服务器源码）", flush=True)
    if git("status", "--porcelain", "--untracked-files=normal", "--", "BgiCoordinatorServer"):
        print("检测到未提交的协调服务器改动，本次不会包含。", flush=True)
    archive = git("archive", "--format=tar.gz", f"{revision}:BgiCoordinatorServer")
    return remote(script, "deploy", revision, archive).returncode


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, subprocess.CalledProcessError) as error:
        print(f"无法完成操作：{error}", file=sys.stderr)
        sys.exit(1)
