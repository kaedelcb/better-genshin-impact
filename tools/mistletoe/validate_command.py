"""Run isolated validation with retained logs and automatic generated-binary cleanup.

Example: python -B tools/mistletoe/validate_command.py --root . -- dotnet test
Test/Example.csproj --artifacts-path {artifacts} -p:DeployToBgiTools=false
"""
import argparse
from contextlib import ExitStack
import os
import time
from pathlib import Path
import sys
import storage_limits as storage
import process_runner
from review_support import encode, load, require


def compact_success_stdout(guard, path):
    """Keep the start and summary of long text output from a finished command."""
    edge = 32 * 1024
    path = storage.regular_tree(path)
    guard.track(path)
    size = path.stat().st_size
    if size <= 4 * edge or guard.written + 2 * edge + 128 > guard.limit:
        return None
    with path.open('rb') as stream:
        first = stream.read(edge)
        stream.seek(-edge, os.SEEK_END)
        last = stream.read(edge)
    if b'\0' in first or b'\0' in last:
        return None
    if b'\n' in first:
        first = first[:first.rindex(b'\n') + 1]
    if b'\n' in last[:-1]:
        last = last[last.index(b'\n') + 1:]
    notice = f'\n[... {size-len(first)-len(last)} bytes omitted; use --keep-full-logs for full stdout ...]\n'
    tmp = path.with_suffix('.summary.tmp')
    guard.write(tmp, first + notice.encode('ascii') + last)
    try:
        os.replace(tmp, path)
    except OSError:
        tmp.unlink(missing_ok=True)
        raise
    return size


def admit(stack, session, wait_seconds):
    # Retry admission once, never the child command. Waiting holds no reservation.
    try:
        return stack.enter_context(session)
    except storage.ReservationBusy as busy:
        print(f'等待其他验证释放额度（最多 {wait_seconds} 秒）：{busy}', file=sys.stderr, flush=True)
        deadline = time.monotonic() + wait_seconds
        while True:
            with storage.ledger_lock(session.control, transaction=True):
                active = storage.active_entries(load(session.control/'ledger.json'))
            require(not any(e['state']=='unknown' for e in active), 'storage isolated process recovery required')
            if sum(e['reserved_bytes'] for e in active) <= busy.max_reserved:
                break
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise
            time.sleep(min(2, remaining))
    return stack.enter_context(session)


def run(root, argv, timeout=600, *, reserve_bytes=None, keep_full_logs=False):
    root=Path(root).resolve()
    require(any('{artifacts}' in a for a in argv), 'command must use isolated {artifacts} output')
    with ExitStack() as stack:
        session = storage.IsolatedSession(root, reserve_bytes=reserve_bytes, fit_initial=True)
        guard = admit(stack, session, min(60, timeout))
        artifacts=guard.temporary_output()
        records=artifacts.parent/'records'
        recovery=records/'recovery'
        expanded=[a.replace('{artifacts}',str(artifacts)) for a in argv]
        guard.write(records/'command.json', encode({'argv':expanded,'cwd':str(root)}))
        code, stdout, stderr=process_runner.run(expanded, cwd=root, env=os.environ.copy(),
            directory=records,recovery_directory=recovery,phase='validation',timeout=timeout)
        result = {'exit_code':code, 'stdout':str(stdout), 'stderr':str(stderr)}
        if code == 0 and not keep_full_logs:
            try:
                original = compact_success_stdout(guard, stdout)
                if original is not None:
                    result['stdout_original_bytes'] = original
            except OSError as exc:
                print(f'Unable to shorten validation stdout: {exc}', file=sys.stderr)
        guard.write(records/'result.json', encode(result))
        if code:
            # A nonzero command is a failed validation, even though containment completed normally.
            raise ValidationFailed(code, records)
    return records


class ValidationFailed(Exception):
    def __init__(self, code, records):
        self.code=code; self.records=records
        super().__init__('validation failed: '+str(code))


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root',required=True)
    parser.add_argument('--timeout',type=int,default=600)
    parser.add_argument('--reserve-bytes',type=int,help='initial reservation for this isolated output')
    parser.add_argument('--keep-full-logs',action='store_true',help='retain full stdout even on success')
    parser.add_argument('command',nargs=argparse.REMAINDER)
    args=parser.parse_args()
    command=args.command[1:] if args.command[:1]==['--'] else args.command
    try:
        print(run(args.root,command,args.timeout,reserve_bytes=args.reserve_bytes,keep_full_logs=args.keep_full_logs))
    except ValidationFailed as error:
        print(error.records)
        sys.exit(error.code)
