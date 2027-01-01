"""Explicit generated-output reclamation; callers must hold the storage-domain lock."""
from pathlib import Path
import hashlib
import json
import os
import stat
import ctypes
import subprocess
import time
import uuid
import zipfile
from review_support import require, encode

# Only explicit MSBuild output manifests may authorize these intermediate files.
INTERMEDIATE_SUFFIXES = {'.cache', '.baml', '.g.cs', '.g.i.cs', '.xml', '.editorconfig'}


def generated_suffix(path):
    return path.suffix.lower() in RESOURCE_SUFFIXES or any(
        path.name.lower().endswith(suffix) for suffix in INTERMEDIATE_SUFFIXES)


def stream_digest(stream):
    h = hashlib.sha256()
    for chunk in iter(lambda: stream.read(1024 * 1024), b''):
        h.update(chunk)
    return h.hexdigest()

BINARY_SUFFIXES = {'.dll', '.pdb', '.exe'}
RESOURCE_SUFFIXES = {'.resources', '.onnx', '.png', '.webp', '.zip', '.dylib',
                     '.so', '.bin', '.aar', '.mp3', '.jpg', '.jpeg', '.ico'}
PROTECTED = {'user', 'data', 'userdata', '.git', '.kiro', '.storage-objects',
             'input-snapshot', 'source-before', 'snapshot', 'snapshots', 'node_modules'}


def digest(path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b''):
            h.update(chunk)
    return h.hexdigest()


def unlink_readonly_alias(path):
    """Remove one Windows name without changing shared inode attributes/content.

    Uses DELETE | FORCE_IMAGE_SECTION_CHECK | IGNORE_READONLY_ATTRIBUTE, not
    POSIX deletion of an in-use image. Unsupported systems fail without fallback.
    """
    require(os.name == 'nt', 'readonly alias removal requires Windows')
    k=ctypes.WinDLL('kernel32',use_last_error=True)
    k.CreateFileW.argtypes=[ctypes.c_wchar_p,ctypes.c_uint32,ctypes.c_uint32,
                           ctypes.c_void_p,ctypes.c_uint32,ctypes.c_uint32,ctypes.c_void_p]
    k.CreateFileW.restype=ctypes.c_void_p
    k.SetFileInformationByHandle.argtypes=[ctypes.c_void_p,ctypes.c_int,ctypes.c_void_p,ctypes.c_uint32]
    k.SetFileInformationByHandle.restype=ctypes.c_int
    k.CloseHandle.argtypes=[ctypes.c_void_p]
    handle=k.CreateFileW(str(path),0x10000,7,None,3,0x200000,None)
    if handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        flags=ctypes.c_uint32(0x15)
        if not k.SetFileInformationByHandle(handle,21,ctypes.byref(flags),ctypes.sizeof(flags)):
            raise ctypes.WinError(ctypes.get_last_error())
    finally:
        k.CloseHandle(handle)


def output_path(root, path, *, release_snapshot=None):
    import storage_limits as storage
    root = Path(root).resolve()
    require('..' not in Path(path).parts, 'cleanup path traversal forbidden')
    path = storage.regular_tree(Path(path).absolute())
    require(path.is_relative_to(root), 'cleanup output must be inside repository')
    relative = path.relative_to(root).parts
    build_output = len(relative) >= 3 and relative[0] == 'Build'
    test_output = (len(relative) >= 4 and relative[0] == 'Test'
                   and relative[2] in {'bin', 'obj'})
    require(build_output or test_output, 'cleanup requires isolated Build or Test bin/obj output')
    parts = relative[1:]
    if release_snapshot is not None:
        require(path.is_relative_to(release_snapshot) and path.name.lower() in {'bin','obj'},
                'release cleanup requires specific generated bin/obj')
        parts = path.relative_to(release_snapshot).parts
    require(not any(p.lower() in PROTECTED for p in parts),
            'cleanup requires a specific generated output, not a task or protected directory')
    return path


def save(control, value):
    import storage_limits as storage
    directory = storage.regular_tree(control / 'reclamation')
    directory.mkdir(exist_ok=True)
    target = storage.regular_tree(directory / (value['id'] + '.json'))
    tmp = directory / (uuid.uuid4().hex + '.tmp')
    with tmp.open('xb') as f:
        f.write(encode(value)); f.flush(); os.fsync(f.fileno())
    os.replace(tmp, target)


def tracked(root):
    result = subprocess.run(['git', '-C', str(root), 'ls-files', '-z'], capture_output=True)
    require(result.returncode == 0, 'cleanup requires a readable Git index')
    return {os.path.normcase(str(Path(root) / os.fsdecode(p)))
            for p in result.stdout.split(b'\0') if p}


def temporary_intermediate(output, path):
    """SDK-owned names under --artifacts-path/obj, including partial WPF builds."""
    parts = path.relative_to(output).parts
    if len(parts) < 3 or parts[0].lower() != 'obj':
        return False
    name = path.name.lower()
    if len(parts) == 3:
        project = parts[1].lower() + '.csproj.nuget.'
        return name in {'project.assets.json', 'project.nuget.cache', project+'dgspec.json',
                        project+'g.props', project+'g.targets'}
    return name.endswith(('.g.resources', '.g.cs', '.g.i.cs', '.baml', '.assets.cache',
                          '.assemblyinfoinputs.cache', '.generatedmsbuildeditorconfig.editorconfig'))


def temporary_asset(output, path):
    # Only copies listed by MSBuild. Exclude final packages, reports and settings.
    parts = [part.lower() for part in path.relative_to(output).parts]
    return (len(parts) >= 3 and parts[0] in {'bin', 'out'} and any(p in {'assets', 'dicts'} for p in parts[1:-1])
            and path.suffix.lower() in {'.csv', '.txt', '.onnx', '.bin', '.png', '.webp', '.jpg', '.jpeg'})


def publish_list(output, path):
    return path.is_relative_to(output/'obj') and path.match('PublishOutputs.*.txt')


def generated_resources(output, files, *, temporary=False):
    """MSBuild's explicit output list distinguishes copied assets from screenshots/data."""
    result = {}
    for manifest, _ in files:
        if manifest.name.endswith('.deps.json'):
            try:
                data = json.loads(manifest.read_text(encoding='utf-8-sig'))
            except (OSError, UnicodeError, json.JSONDecodeError):
                continue  # A failed build's empty/malformed record is not deletion evidence.
            targets = data.get('targets', {}) if isinstance(data, dict) else {}
            if not isinstance(targets, dict):
                continue
            for target in targets.values():
                if not isinstance(target, dict):
                    continue
                for library in target.values():
                    if not isinstance(library, dict):
                        continue
                    for section in ('runtimeTargets', 'native'):
                        items = library.get(section, {})
                        if not isinstance(items, dict):
                            continue
                        for name in items:
                            relative = Path(name)
                            if relative.is_absolute() or '..' in relative.parts:
                                continue
                            p = manifest.parent / relative
                            if p.is_relative_to(output) and p.suffix.lower() in RESOURCE_SUFFIXES:
                                result[os.path.normcase(str(p))] = str(manifest)
            continue
        published = temporary and publish_list(output, manifest)
        if not published and not manifest.name.endswith('.FileListAbsolute.txt'):
            continue
        try:
            lines = manifest.read_text(encoding='utf-8-sig').splitlines()
        except (OSError, UnicodeError):
            continue
        for line in lines:
            p = Path(line.strip())
            if not p.is_absolute() or '..' in p.parts or not p.is_relative_to(output):
                continue
            if temporary and temporary_asset(output, p):
                result[os.path.normcase(str(p))] = str(manifest)
                continue
            if (not published and any(part.lower() in {'bin', 'obj'} for part in p.parts[:-1])
                    and (p.suffix.lower() in RESOURCE_SUFFIXES | BINARY_SUFFIXES or
                         (generated_suffix(p) and 'obj' in [part.lower() for part in p.parts[:-1]]))):
                result[os.path.normcase(str(p))] = str(manifest)
    return result


def check_output_scope(root, control, paths, *, owner=None):
    """Reject live peers; grant extended cleanup only for one registered temporary output."""
    from review_support import load
    import storage_limits as storage
    ledger=control/'ledger.json'
    if owner:
        guard=storage.ACTIVE.get()
        require(isinstance(guard,storage.IsolatedSession) and guard.id==owner and not guard.process_unknown
                and not unresolved_recovery(guard.entry)
                and all(str(p) in guard.entry.get('temporary_outputs',[]) for p in paths),
                'isolated cleanup needs current owner and terminal proof')
    if not ledger.exists(): return False
    from contextlib import nullcontext
    # Owner cleanup runs outside the short lock; all maintenance callers already
    # hold it. Snapshot active leases before hashing / removing owned files.
    with (storage.ledger_lock(control,transaction=True) if owner else nullcontext()):
        snapshot = load(ledger)
        for entry in storage.active_entries(snapshot):
            if not entry.get('isolated'): continue  # Legacy cleanup holds the exclusive lock.
            namespace=Path(entry['namespace'])
            for path in paths:
                path=Path(path)
                if path.is_relative_to(namespace) or namespace.is_relative_to(path):
                    require(owner==entry['id'] and entry['state']=='reserved' and entry['owner_pid']==os.getpid()
                            and path.is_relative_to(namespace), 'cleanup overlaps active or uncertain isolated validation')
    if len(paths) != 1:
        return False
    out = paths[0]
    run_id = out.parent.name
    if out != Path(root).resolve()/'Build'/'validation-runs'/run_id/'artifacts':
        return False
    entry = next((e for e in snapshot['entries'] if e['id'] == run_id), {})
    return (entry.get('isolated') is True and entry.get('temporary_msbuild') is True
            and entry.get('namespace') == str(out.parent) and entry.get('temporary_outputs') == [str(out)]
            and (entry['state'] in {'retained', 'failed'} or (owner == run_id and entry['state'] == 'reserved'))
            and not unresolved_recovery(entry))


def prepare(root, control, paths, reason, *, release=None, owner=None):
    """Freeze exact generated binary identities before removing anything. No directory deletion."""
    import storage_limits as storage
    require(bool(reason.strip()), 'cleanup reason required')
    snapshot, snapshot_index = release[1:] if release else (None, set())
    outputs = [output_path(root, p, release_snapshot=snapshot) for p in paths]
    temporary = check_output_scope(root,control,outputs,owner=owner)
    indexed = tracked(root)
    records = {}
    output_files = {output: list(storage.files_under(output)) for output in outputs}
    generation_lists = [(p, st) for output, files in output_files.items() for p, st in files
                        if p.name.endswith(('.FileListAbsolute.txt', '.deps.json'))
                        or (temporary and publish_list(output, p))]
    for output in outputs:
        # Refuse a whole output containing an authenticated execution receipt.
        files = output_files[output]
        require(not any(p.name.lower() in {'receipt.json', 'snapshot.json', 'request.json'}
                        for p, _ in files), 'receipt-bound output must remain available')
        manifests = generation_lists
        relative = output.relative_to(Path(root).resolve()).parts
        if relative[0] == 'Test' and relative[2] == 'bin':
            # Default MSBuild outputs keep their generation lists in sibling obj.
            manifests = generation_lists + list(storage.files_under(Path(root)/'Test'/relative[1]/'obj'))
        generated = generated_resources(output, manifests, temporary=temporary)
        manifest_hashes = {p: digest(Path(p)) for p in set(generated.values())}
        for p, st in files:
            key = os.path.normcase(str(p))
            if ((p.suffix.lower() not in BINARY_SUFFIXES and key not in generated
                 and not (temporary and temporary_intermediate(output, p)))
                    or (release and (key not in generated or key in snapshot_index))
                    or any(part.lower() in PROTECTED for part in p.relative_to(output).parts)
                    or key in indexed):
                continue
            records[str(p)] = dict(path=str(p), size=st.st_size, sha256=digest(p),
                                   device=st.st_dev, inode=st.st_ino, status='pending')
            if release or (key in generated and p.suffix.lower() not in BINARY_SUFFIXES):
                records[str(p)]['generated_by'] = generated[key]
                records[str(p)]['generated_by_sha256'] = manifest_hashes[records[str(p)]['generated_by']]
    value = dict(id=uuid.uuid4().hex, root=str(Path(root).resolve()), reason=reason,
                 created_ns=time.time_ns(), outputs=[str(p) for p in outputs],
                 files=list(records.values()), state='pending', unlinked_bytes=0,
                 released_unique_bytes=0)
    if release:
        value.update(kind='release-build',entry_id=release[0])
    save(control, value)
    return value


def terminal_release_scope(root, entry):
    """Keep the source snapshot, but recognize manifest-bound compiler output."""
    import storage_limits as storage
    if (entry.get('purpose') != 'local-release-package'
            or entry.get('state') not in {'retained','failed'} or unresolved_recovery(entry)):
        return None
    out=Path(root)/'Build'/'validation-runs'/entry['id']/'artifacts'
    if entry.get('temporary_outputs') != [str(out)]:
        return None
    snapshot=storage.regular_tree(out/'input-snapshot')
    if not snapshot.is_dir():
        return None
    requests=list(storage.regular_tree(out.parent/'records').glob('*-process-request.json'))
    commits=set()
    for request in requests:
        try:
            data=json.loads(storage.regular_tree(request).read_text(encoding='utf-8'))
            proof=request.with_name(request.name.replace('-process-request.json','-tree-terminal.json'))
            terminal=json.loads(storage.regular_tree(proof).read_text(encoding='utf-8'))
            if (not data.get('job') or terminal.get('job')!=data['job']
                    or type(terminal.get('active_processes')) is not int or terminal['active_processes']!=0):
                return None
            argv=data['argv']
            if argv[:2] in (['dotnet','publish'],['dotnet','build']) and Path(data['cwd'])==snapshot:
                revisions=[a.split('=',1)[1] for a in argv if a.startswith('-p:SourceRevisionId=')]
                if len(revisions)!=1 or len(revisions[0])!=40 or not all(c in '0123456789abcdef' for c in revisions[0]):
                    return None
                commits.add(revisions[0])
        except (OSError, ValueError, KeyError, TypeError, storage.Blocked):
            return None
    if len(commits)!=1:
        return None
    result=subprocess.run(['git','-C',str(root),'ls-tree','-r','-z','--name-only',commits.pop()],capture_output=True)
    if result.returncode:
        return None
    snapshot_index={os.path.normcase(str(snapshot/os.fsdecode(p))) for p in result.stdout.split(b'\0') if p}
    # Also exclude currently tracked source names, even in case of uncommitted builds.
    source_index=tracked(root)
    snapshot_index.update(os.path.normcase(str(snapshot/Path(p).relative_to(root))) for p in source_index)
    return snapshot,snapshot_index


def prepare_release_build(root, control, entry):
    import storage_limits as storage
    verified=terminal_release_scope(root,entry)
    if verified is None:
        return None
    snapshot,_=verified
    outputs=set()
    for manifest, _ in storage.files_under(snapshot):
        if not manifest.name.endswith('.FileListAbsolute.txt'):
            continue
        relative=manifest.relative_to(snapshot)
        if any(part.lower() in PROTECTED for part in relative.parts):
            continue
        obj=next((p for p in manifest.parents if p.name.lower()=='obj' and p.is_relative_to(snapshot)),None)
        if obj is None:
            continue
        outputs.add(obj)
        if (obj.parent/'bin').is_dir():
            outputs.add(obj.parent/'bin')
    if not outputs:
        return None
    return prepare(root,control,sorted(outputs),'terminal release compiler output '+entry['id'],
                   release=(entry['id'],*verified))


def terminal_restore_feed(root, entry):
    """Recognize only the isolated offline-restore verification protocol.

    A directory called packages is not by itself a disposable cache. Require
    the original local feed and a matching zero-process proof for every job.
    """
    import storage_limits as storage
    if (entry.get('purpose') != 'prepared-local-feed-verification'
            or entry.get('state') not in {'retained', 'failed'}
            or unresolved_recovery(entry)):
        return None
    out = Path(root)/'Build'/'validation-runs'/entry['id']/'artifacts'
    if entry.get('temporary_outputs') != [str(out)]:
        return None
    records = out.parent/'records'
    requests = list(storage.regular_tree(records).glob('*-process-request.json'))
    if not requests:
        return None
    feeds = set()
    for request in requests:
        try:
            data = json.loads(storage.regular_tree(request).read_text(encoding='utf-8'))
            proof = request.with_name(request.name.replace('-process-request.json', '-tree-terminal.json'))
            terminal = json.loads(storage.regular_tree(proof).read_text(encoding='utf-8'))
            argv = data['argv']
            if (not data.get('job') or terminal.get('job') != data['job']
                    or type(terminal.get('active_processes')) is not int
                    or terminal['active_processes'] != 0 or argv[:2] != ['dotnet', 'restore']
                    or not Path(data['cwd']).is_relative_to(out/'source')):
                return None
            sources = [a.split('=', 1)[1] for a in argv if a.startswith('-p:RestoreSources=')]
            if len(sources) != 1 or not Path(sources[0]).is_absolute():
                return None
            feeds.add(storage.regular_tree(sources[0]))
        except (OSError, ValueError, KeyError, TypeError, storage.Blocked):
            return None
    if len(feeds) != 1:
        return None
    feed = feeds.pop()
    return (out/'packages', feed) if feed.is_dir() else None


def prepare_nuget_cache(root, control, entry):
    """Freeze only bytes reproducible from the original, independent feed.

    Metadata and unmatched files remain, including modified package payloads.
    Never read or extract a zip path as a filesystem destination.
    """
    import storage_limits as storage
    verified = terminal_restore_feed(root, entry)
    if not verified:
        return None
    cache, feed = verified
    cache = output_path(root, cache)
    if not cache.is_dir():
        return None
    files = list(storage.files_under(cache))
    if any(p.name.lower() in {'receipt.json', 'snapshot.json', 'request.json'} for p, _ in files):
        return None
    indexed = tracked(root)
    packages = {}
    for p, st in files:
        parts = p.relative_to(cache).parts
        if len(parts) >= 3:
            packages.setdefault(parts[:2], []).append((p, st))
    records = []
    for (name, version), members in packages.items():
        folder = cache/name/version
        archive = folder/(name+'.'+version+'.nupkg')
        original = storage.regular_tree(feed/archive.name)
        if not archive.is_file() or not original.is_file():
            continue
        if original.is_relative_to(cache) or original.stat().st_ino == archive.stat().st_ino and original.stat().st_dev == archive.stat().st_dev:
            continue
        archive_hash = digest(original)
        if digest(archive) != archive_hash:
            continue
        with zipfile.ZipFile(original) as package:
            names = {}
            for member in package.infolist():
                key = member.filename.casefold()
                names[key] = member if key not in names else None
            for p, st in members:
                relative = p.relative_to(folder)
                if (os.path.normcase(str(p)) in indexed or
                        any(part.lower() in PROTECTED for part in p.relative_to(cache).parts)):
                    continue
                file_hash = digest(p)
                if p != archive:
                    member = names.get(relative.as_posix().casefold())
                    if member is None or member.is_dir() or member.file_size != st.st_size:
                        continue
                    with package.open(member) as stream:
                        if stream_digest(stream) != file_hash:
                            continue
                records.append(dict(path=str(p), size=st.st_size, sha256=file_hash,
                    device=st.st_dev, inode=st.st_ino, status='pending',
                    cache_archive=str(original), cache_archive_sha256=archive_hash))
    value = dict(id=uuid.uuid4().hex, root=str(Path(root).resolve()),
                 reason='terminal offline NuGet restore cache '+entry['id'],
                 created_ns=time.time_ns(), outputs=[str(cache)], kind='nuget-cache',
                 entry_id=entry['id'], files=records, state='pending',
                 unlinked_bytes=0, released_unique_bytes=0)
    save(control, value)
    return value


def apply(control, value, *, owner=None):
    import storage_limits as storage
    root = Path(value['root'])
    require(storage.control_dir(root) == control, 'cleanup domain mismatch')
    indexed = tracked(root)
    snapshot, snapshot_index = None, set()
    if value.get('kind')=='release-build':
        ledger=json.loads((control/'ledger.json').read_text(encoding='utf-8'))
        entry=next((e for e in ledger['entries'] if e['id']==value.get('entry_id')), {})
        verified=terminal_release_scope(root,entry)
        if verified is None:
            value['blocked_reason']='release ownership or terminal proof unavailable'
            save(control,value)
            return value
        snapshot,snapshot_index=verified
    outputs = [output_path(root, p, release_snapshot=snapshot) for p in value['outputs']]
    temporary = check_output_scope(root,control,outputs,owner=owner)
    checked_manifests = {}
    cache_feed = None
    if value.get('kind') == 'nuget-cache':
        ledger = json.loads((control/'ledger.json').read_text(encoding='utf-8'))
        entry = next((e for e in ledger['entries'] if e['id'] == value.get('entry_id')), {})
        verified = terminal_restore_feed(root, entry)
        if verified is None or outputs != [verified[0]]:
            value['blocked_reason'] = 'cache ownership, source or terminal proof unavailable'
            save(control, value)
            return value
        cache_feed = verified[1]
    if any(p.name.lower() in {'receipt.json', 'snapshot.json', 'request.json'}
           for output in outputs for p, _ in storage.files_under(output)):
        value['blocked_reason']='output now contains a receipt or published input'
        save(control,value)
        return value
    for record in value['files']:
        if record['status'] != 'pending':
            continue
        require('..' not in Path(record['path']).parts, 'cleanup path traversal forbidden')
        p = storage.regular_tree(Path(record['path']))
        require(any(p.is_relative_to(o) for o in outputs)
                and (cache_feed is not None or p.suffix.lower() in BINARY_SUFFIXES or
                     (temporary and temporary_intermediate(outputs[0], p)) or
                     (record.get('generated_by') and (generated_suffix(p) or
                         (temporary and temporary_asset(outputs[0], p))))),
                'cleanup manifest path outside approved output')
        require(not any(part.lower() in PROTECTED for part in p.relative_to(snapshot or root).parts),
                'protected cleanup path')
        if snapshot is not None:
            require(record.get('generated_by'), 'release output requires generation manifest')
            if os.path.normcase(str(p)) in snapshot_index:
                record['status']='changed-kept'
                continue
        if cache_feed is not None:
            relative = p.relative_to(outputs[0]).parts
            require(len(relative) >= 3, 'cache file outside package version')
            archive = storage.regular_tree(Path(record['cache_archive']))
            require(archive == cache_feed/(relative[0]+'.'+relative[1]+'.nupkg'),
                    'cache archive outside verified source')
            if str(archive) not in checked_manifests:
                checked_manifests[str(archive)] = digest(archive) if archive.is_file() else None
            if checked_manifests[str(archive)] != record.get('cache_archive_sha256'):
                record['status'] = 'changed-kept'
                continue
        if record.get('generated_by'):
            manifest = storage.regular_tree(Path(record['generated_by']))
            same_test_obj = (p.is_relative_to(root/'Test') and len(p.relative_to(root).parts)>=4
                             and manifest.is_relative_to(root/'Test'/p.relative_to(root).parts[1]/'obj'))
            require(any(manifest.is_relative_to(o) for o in outputs) or same_test_obj,
                    'output manifest outside cleanup scope')
            if str(manifest) not in checked_manifests:
                checked_manifests[str(manifest)] = digest(manifest) if manifest.is_file() else None
            if checked_manifests[str(manifest)] != record.get('generated_by_sha256'):
                record['status'] = 'changed-kept'
                continue
        if not p.exists():
            record['status'] = 'already-absent'
            continue
        st = p.stat()
        if (os.path.normcase(str(p)) in indexed or st.st_size != record['size']
                or st.st_dev != record['device'] or st.st_ino != record['inode']
                or digest(p) != record['sha256']):
            record['status'] = 'changed-kept'
            continue
        try:
            # Never change shared inode attributes. Independent generated readonly
            # copies can be removed without changing any retained source copy.
            readonly = bool(getattr(st, 'st_file_attributes', 0) & 1)
            if readonly and st.st_nlink > 1:
                unlink_readonly_alias(p)
            else:
                if readonly:
                    p.chmod(st.st_mode | stat.S_IWRITE)
                p.unlink()
        except OSError as error:
            if p.exists() and st.st_nlink == 1:
                p.chmod(st.st_mode)
            record['last_error'] = str(error)
            continue
        record['status'] = 'removed'
        value['unlinked_bytes'] += st.st_size
        if st.st_nlink == 1:
            value['released_unique_bytes'] += st.st_size
    value['state'] = 'pending' if any(f['status'] == 'pending' for f in value['files']) else 'complete'
    save(control, value)
    return value


def update_retry_accounting(entry, plan):
    import storage_limits as storage
    if (entry.get('temporary_msbuild') and entry.get('state') in {'retained', 'failed'}
            and entry.get('temporary_outputs') == plan['outputs']):
        entry['actual_retained_bytes'] = storage.size(entry['roots'])
        entry['released_unique_bytes'] = plan['released_unique_bytes']
        if plan['state'] == 'complete':
            entry.pop('cleanup_pending_reason', None)


def pending(root, control, ledger):
    """Retry only previously approved, byte-bound files; never discover old data implicitly."""
    import storage_limits as storage
    directory = storage.regular_tree(control / 'reclamation')
    for path in directory.glob('*.json'):
        storage.regular_tree(path)
        value = json.loads(path.read_text(encoding='utf-8'))
        if value.get('state') == 'pending' and value.get('root') == str(Path(root).resolve()):
            apply(control, value)
            for entry in ledger['entries']:
                if entry.get('reclamation_id') == value['id']:
                    update_retry_accounting(entry, value)
                    break


def missing_record(path):
    import storage_limits as storage
    try:
        storage.regular_tree(path).lstat()
        return False
    except FileNotFoundError:
        return True


def prelaunch_cleanup_proven(entry, marker, request, failure, proof):
    """A missing request is recoverable only before launch, with the same zeroed Job."""
    import storage_limits as storage
    prefix=request.name.removesuffix('-process-request.json')
    job=failure['job']
    suffix=job.removeprefix('Local\\Mistletoe-')
    if (marker.name != 'recovery-required.json' or not job.startswith('Local\\Mistletoe-')
            or len(suffix)!=32 or any(c not in '0123456789abcdef' for c in suffix)
            or not missing_record(marker.with_name('inflight.json'))
            or any(not missing_record(request.with_name(prefix+name)) for name in
                   ('-process-identity.json','-process-result.json','-tree-terminal.json','-stdout.log','-stderr.log'))):
        return False
    if 'launch_attempted' in failure or 'launch_attempted' in proof:
        return failure.get('launch_attempted') is False and proof.get('launch_attempted') is False

    # Legacy validate_command wrote command.json and empty stdin before the
    # request, and could only launch after publishing both request and inflight.
    # Recover that exact prelaunch layout; missing arbitrary request records
    # or any evidence of a launch remain unresolved. Never recreate a request.
    if not entry.get('isolated') or failure.get('reason') != 'cancel/error/unknown terminal; original request remains counted':
        return False
    namespace=Path(entry['namespace'])
    records=namespace/'records'
    artifacts=namespace/'artifacts'
    if (entry.get('temporary_outputs') != [str(artifacts)]
            or request != records/'validation-process-request.json'
            or marker != records/'recovery'/'recovery-required.json'):
        return False
    command=json.loads(storage.regular_tree(records/'command.json').read_text(encoding='utf-8'))
    argv=command.get('argv')
    stdin=storage.regular_tree(records/'validation-stdin.txt').stat()
    return (command.get('cwd') == str(namespace.parents[2]) and isinstance(argv,list)
            and all(isinstance(arg,str) for arg in argv) and any(str(artifacts) in arg for arg in argv)
            and stat.S_ISREG(stdin.st_mode) and stdin.st_size==0)


def _isolated_terminal_proven(entry, marker, request, job):
    """The runner may have fsynced the terminal result before the owner exited.

    Only the standard isolated validation layout qualifies. Require the original
    command, request, helper, result and terminal accounting to agree; never infer
    the process count from absence of a PID, a Job name, or an exit code alone.
    """
    import storage_limits as storage
    from review_support import load
    if entry.get('isolated') is not True or entry.get('purpose') != 'isolated-validation':
        return False
    namespace = Path(entry['namespace'])
    records = namespace / 'records'
    artifacts = namespace / 'artifacts'
    if (entry.get('temporary_outputs') != [str(artifacts)] or
            entry['recovery_directories'] != [str(records / 'recovery')] or
            marker.parent != records / 'recovery' or request != records / 'validation-process-request.json'):
        return False
    if not isinstance(job, str):
        return False
    evidence = load(storage.regular_tree(marker))
    if marker.name == 'inflight.json' and evidence.get('state') != 'starting':
        return False
    if marker.name == 'recovery-required.json' and evidence.get('launch_attempted') is not True:
        return False
    if evidence.get('job') != job or evidence.get('request') != str(request):
        return False
    suffix = job.removeprefix('Local\\Mistletoe-')
    if not job.startswith('Local\\Mistletoe-') or len(suffix) != 32 or any(c not in '0123456789abcdef' for c in suffix):
        return False
    def read(name):
        return load(storage.regular_tree(records / ('validation-' + name + '.json')))
    terminal = read('tree-terminal')
    identity = read('process-identity')
    result = read('process-result')
    original = read('process-request')
    command = load(storage.regular_tree(records / 'command.json'))
    return (terminal.get('job') == identity.get('job') == original.get('job') == job and
            type(terminal.get('active_processes')) is int and terminal['active_processes'] == 0 and
            type(terminal.get('helper_exit')) is int and terminal['helper_exit'] == 0 and
            type(identity.get('pid')) is int and identity['pid'] > 0 and
            type(identity.get('creation_filetime')) is int and identity['creation_filetime'] > 0 and
            type(result.get('exit_code')) is int and
            original.get('outcome') == str(records / 'validation-process-result.json') and
            command.get('cwd') == original.get('cwd') == str(namespace.parents[2]) and
            command.get('argv') == original.get('argv') and isinstance(command['argv'], list) and
            all(isinstance(arg, str) for arg in command['argv']) and any(str(artifacts) in arg for arg in command['argv']))


def unresolved_recovery(entry):
    """Keep uncertainty, but a job-bound zero-process cleanup proof permits disposal.

    Original recovery/failure markers remain untouched; this does not mark a
    validation successful or authorize resuming a failed command.
    """
    import storage_limits as storage
    parents=[Path(p).parent for p in entry.get('temporary_outputs', [])]
    for directory in entry.get('recovery_directories', []):
        directory=Path(directory)
        markers=[directory/name for name in ('inflight.json','recovery-required.json')
                 if (directory/name).exists()]
        for marker in markers:
            try:
                value=json.loads(storage.regular_tree(marker).read_text(encoding='utf-8'))
                request=Path(value['request'])
                if (not request.is_absolute() or '..' in request.parts
                        or not any(request.is_relative_to(p) for p in parents)
                        or not request.name.endswith('-process-request.json')):
                    return True
                proof_path=request.with_name(request.name.removesuffix('-process-request.json')+'-cleanup.json')
                if missing_record(proof_path) and _isolated_terminal_proven(entry, marker, request, value['job']):
                    continue
                proof=json.loads(storage.regular_tree(proof_path).read_text(encoding='utf-8'))
                if (not isinstance(value.get('job'),str) or not value['job'] or proof.get('job') != value['job']
                        or type(proof.get('active_processes')) is not int or proof['active_processes'] != 0):
                    return True
                if missing_record(request):
                    if not prelaunch_cleanup_proven(entry, marker, request, value, proof):
                        return True
                else:
                    original=json.loads(storage.regular_tree(request).read_text(encoding='utf-8'))
                    if original.get('job') != value['job']:
                        return True
            except (OSError, ValueError, KeyError, TypeError, AttributeError, IndexError, storage.Blocked):
                return True
    return False


def recover_nuget_caches(root, control, ledger):
    """Only the known offline verification protocol is eligible for discovery."""
    import storage_limits as storage
    for entry in ledger['entries']:
        if (entry.get('purpose') != 'prepared-local-feed-verification'
                or entry.get('cache_reclamation_id')):
            continue
        try:
            plan = prepare_nuget_cache(root, control, entry)
            if plan is not None:
                apply(control, plan)
                entry['cache_reclamation_id'] = plan['id']
                entry['cache_released_unique_bytes'] = plan['released_unique_bytes']
                entry.pop('cache_cleanup_pending_reason', None)
        except (OSError, ValueError, zipfile.BadZipFile, storage.Blocked) as error:
            entry['cache_cleanup_pending_reason'] = str(error)


def recover_release_builds(root, control, ledger):
    import storage_limits as storage
    for entry in ledger['entries']:
        if entry.get('purpose')!='local-release-package' or entry.get('release_reclamation_id'):
            continue
        try:
            plan=prepare_release_build(root,control,entry)
            if plan is not None:
                apply(control,plan)
                entry['release_reclamation_id']=plan['id']
                entry['release_released_unique_bytes']=plan['released_unique_bytes']
                entry.pop('release_cleanup_pending_reason',None)
        except (OSError, ValueError, storage.Blocked) as error:
            entry['release_cleanup_pending_reason']=str(error)


def recover_outputs(root, control, ledger):
    """Recover terminal sessions interrupted before their cleanup manifest was published."""
    import storage_limits as storage
    for entry in ledger['entries']:
        if (entry.get('state') not in {'retained', 'failed'} or entry.get('reclamation_id')
                or not entry.get('temporary_outputs')):
            continue
        if unresolved_recovery(entry):
            continue
        # Another worktree shares the ledger; only reclaim this root's outputs here.
        if not all(Path(p).is_relative_to(Path(root)/'Build'/'validation-runs')
                   for p in entry['temporary_outputs']):
            continue
        try:
            plan=prepare(root,control,entry['temporary_outputs'],'recover terminal validation '+entry['id'])
            apply(control,plan)
            entry['reclamation_id']=plan['id']
            update_retry_accounting(entry, plan)
        except (OSError, storage.Blocked) as error:
            entry['cleanup_pending_reason']=str(error)
