"""Disposable NTFS inventory for --status only. Never used for quota or deletion."""
import ctypes
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import struct
import tempfile
import zlib
from concurrent.futures import ThreadPoolExecutor

import storage_limits as storage

# Bound both reading unrelated volume activity and the disposable index itself.
MAX_DELTA = 32 << 20
MAX_INDEX = 32 << 20
MAX_JSON = 96 << 20


def changed_ids(buffer, length, changed, open_files):
    # USN_RECORD_V2: read only the file ID and parent ID. Never keep file names.
    offset = 8
    while offset < length:
        size, version, _, file_id, parent = struct.unpack_from('<IHHQQ', buffer, offset)
        if version != 2 or size < 60 or offset + size > length:
            raise ValueError('unsupported USN record')
        changed.update((file_id, parent))
        # NTFS may coalesce subsequent writes until the final handle closes.
        reason, = struct.unpack_from('<I', buffer, offset + 40)
        if reason & 0x80000000:  # USN_REASON_CLOSE
            open_files.discard(file_id)
        else:
            open_files.add(file_id)
        offset += size


def journal_window(drive, previous):
    """Sample the end *before* walking, so changes during a scan are replayed."""
    if len(drive) != 2 or drive[1] != ':':
        raise ValueError('not a local drive')
    k = ctypes.WinDLL('kernel32', use_last_error=True)
    handle, word, ptr = ctypes.c_void_p, ctypes.c_uint32, ctypes.c_void_p
    k.CreateFileW.argtypes = [ctypes.c_wchar_p, word, word, ptr, word, word, handle]
    k.CreateFileW.restype = handle
    k.CloseHandle.argtypes = [handle]
    k.DeviceIoControl.argtypes = [handle, word, ptr, word, ptr, word, ptr, ptr]
    fs = ctypes.create_unicode_buffer(32)
    if not k.GetVolumeInformationW(drive+'\\', None, 0, None, None, None, fs, len(fs)) or fs.value != 'NTFS':
        raise ValueError('not NTFS')
    volume = k.CreateFileW('\\\\.\\'+drive, 0x80000000, 7, None, 3, 0, None)
    if volume == handle(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    buffer = ctypes.create_string_buffer(256 << 10)

    def read(code, request=None):
        n = word()
        if not k.DeviceIoControl(volume, code, request, len(request or b''), buffer, len(buffer),
                                 ctypes.byref(n), None):
            raise ctypes.WinError(ctypes.get_last_error())
        return n.value

    try:
        if read(0x900F4) < 32:  # FSCTL_QUERY_USN_JOURNAL
            raise ValueError('short journal header')
        journal, first, end, lowest = struct.unpack_from('<Qqqq', buffer)
        cursor = [journal, end, []]
        if (not previous or len(previous) != 3 or previous[0] != journal
                or not max(first, lowest, end-MAX_DELTA) <= previous[1] <= end):
            return cursor, None, set()
        start = previous[1]
        open_files = set(previous[2])
        changed = open_files.copy()
        while start < end:
            request = struct.pack('<qIIQQQ', start, 0xffffffff, 0, 0, 0, journal)
            n = read(0x900BB, request)  # FSCTL_READ_USN_JOURNAL; never enable or resize it
            next_usn, = struct.unpack_from('<q', buffer)
            if n < 8 or next_usn <= start:
                raise ValueError('incomplete change history')
            changed_ids(buffer, n, changed, open_files)
            start = next_usn
        return cursor, changed, open_files
    finally:
        k.CloseHandle(volume)


def read_index(path):
    try:
        if path.stat().st_size > MAX_INDEX:
            return {}, {}
        data = path.read_bytes()
        if hashlib.sha256(data[32:]).digest() != data[:32]:
            return {}, {}
        decoder = zlib.decompressobj()
        raw = decoder.decompress(data[32:], MAX_JSON)
        if not decoder.eof:
            return {}, {}
        index = json.loads(raw)
        if not isinstance(index['cursors'], dict) or not isinstance(index['roots'], dict):
            return {}, {}
        return index['cursors'], index['roots']
    except (OSError, ValueError, KeyError, TypeError, zlib.error):
        return {}, {}


def publish(path, cursors, rows, floor):
    raw = json.dumps({'cursors':cursors, 'roots':rows}, separators=(',', ':')).encode('ascii')
    if len(raw) > MAX_JSON:
        return False
    data = zlib.compress(raw, 1)
    if len(data)+32 > MAX_INDEX or shutil.disk_usage(path.parent).free < floor + len(data)+32:
        return False
    # A status reader may race another reader. Each snapshot has its own cursors;
    # replacing an older or newer snapshot atomically is safe in either order.
    tmp = tempfile.NamedTemporaryFile(dir=path.parent, prefix='status-', delete=False)
    try:
        with tmp:
            tmp.write(hashlib.sha256(data).digest())
            tmp.write(data)
        os.replace(tmp.name, path)
    except BaseException:
        Path(tmp.name).unlink(missing_ok=True)
        raise
    return True


def measure(guard, roots, *, can_publish=True):
    """Reuse unchanged per-root inventories, then deduplicate across all roots."""
    covering = storage.covering_roots(roots)
    cache = storage.regular_tree(guard.control/'status-index-v1.z')
    previous, rows = read_index(cache)
    cursors, changes, open_files = {}, {}, {}
    for drive in {p.drive.upper() for p in covering}:
        try:
            cursors[drive], changes[drive], open_files[drive] = journal_window(drive, previous.get(drive))
        except (OSError, ValueError, struct.error):
            changes[drive] = None
    if not cursors:
        return storage.size(covering), {'mode':'full', 'reason':'journal unavailable'}

    def inventory(root):
        storage.regular_tree(root)
        try:
            st = root.lstat()
        except FileNotFoundError:
            return None, False
        if not stat.S_ISDIR(st.st_mode):
            if not stat.S_ISREG(st.st_mode):
                raise storage.Blocked('irregular storage object')
            return [st.st_dev, st.st_ino, [st.st_ino], [st.st_size]], False
        old = rows.get(str(root))
        dirty = changes[root.drive.upper()]
        if (dirty is not None and old and old[:2] == [st.st_dev, st.st_ino]
                and dirty.isdisjoint(old[2])):
            return old, True
        ids, sizes, directories = [], [], []
        for _, info in storage.files_under(root, _paths=False, _directory_ids=directories):
            if info.st_dev != st.st_dev:
                raise storage.Blocked('storage volume changed during scan')
            ids.append(info.st_ino)
            sizes.append(info.st_size)
        # Appending the directory IDs lets creations and moves invalidate this
        # root by parent ID. Existing files are also matched through other links.
        ids.extend(directories)
        return [st.st_dev, st.st_ino, ids, sizes], False

    current, files = {}, {}
    hits = scanned = 0
    with ThreadPoolExecutor(max_workers=8) as pool:
        for root, (row, hit) in zip(covering, pool.map(inventory, covering)):
            if row is None:
                continue
            dev, _, ids, sizes = row
            files.setdefault(dev, {}).update(zip(ids, sizes))
            if len(ids) > len(sizes):  # single-file roots are always stat'ed directly
                hits += int(hit)
                scanned += int(not hit)
                drive = root.drive.upper()
                if drive in cursors:
                    current[str(root)] = row
                    # Store only outstanding IDs inside registered roots, never
                    # unrelated activity from the volume journal.
                    if not hit and open_files[drive]:
                        cursors[drive][2].extend(open_files[drive].intersection(ids))
    updated = False
    if (can_publish and (scanned or current.keys() != rows.keys() or not previous)
            and not any((guard.control/name).exists() for name in
                        ('writer.lock', 'inflight.json', 'recovery-required.json'))):
        try:
            updated = publish(cache, cursors, current, guard.policy['min_free_bytes'])
        except OSError:
            pass  # A failed cache write cannot invalidate a live measurement.
    return sum(sum(group.values()) for group in files.values()), {
        'mode':'incremental' if hits else 'full', 'reused_directories':hits,
        'scanned_directories':scanned, 'index_updated':updated}
