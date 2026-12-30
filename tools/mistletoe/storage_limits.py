"""Bound tooling artifacts and reclaim explicitly registered generated outputs."""
from __future__ import annotations
import argparse
import hashlib
from contextlib import contextmanager
from contextvars import ContextVar
from functools import wraps
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import time
import uuid
from review_support import Blocked, encode, load, lock, require, sha, _process_alive

GIB = 1024 ** 3
DEFAULT_RESERVATION_BYTES = 4 * 1024 ** 2
DEFAULTS = dict(operation_bytes=4*GIB, retained_bytes=16*GIB, min_free_bytes=8*GIB)
ACTIVE = ContextVar('mistletoe_storage', default=None)
GENERATED_DIRS = {'_build_tmp', '_buildcheck_tmp', 'testresults', 'codexreviewsnapshots'}

def regular_tree(root):
    """Never traverse a reparse point, including a replaced ancestor."""
    root = Path(root).absolute()
    for p in [root, *root.parents]:
        try:
            s = p.lstat()
        except (FileNotFoundError, NotADirectoryError):
            continue
        if stat.S_ISLNK(s.st_mode) or getattr(s, 'st_file_attributes', 0)&1024:
            raise Blocked('storage link/reparse forbidden: '+str(p))
    return root

def files_under(root, *, volatile=False, _paths=True, _directory_ids=None):
    root = regular_tree(root)
    if not root.exists(): return
    # Bulk accounting needs file identities, not a Path object for every entry.
    stack = [root if _paths else str(root)]
    while stack:
        p = stack.pop()
        try: s = p.lstat() if _paths else os.lstat(p)
        except FileNotFoundError:
            # Running compilers can unlink temporary files after enumeration.
            # Only live measurement may skip paths that no longer occupy space.
            if volatile: continue
            raise
        if stat.S_ISLNK(s.st_mode) or getattr(s,'st_file_attributes',0)&1024:
            raise Blocked('storage link/reparse forbidden: '+str(p))
        if stat.S_ISDIR(s.st_mode):
            if _directory_ids is not None:
                _directory_ids.append(s.st_ino)
            try:
                with os.scandir(p) as entries:
                    stack.extend(Path(e.path) if _paths else e.path for e in entries)
            except FileNotFoundError:
                if volatile: continue
                raise
        else:
            require(stat.S_ISREG(s.st_mode), 'irregular storage object')
            yield p, s

def _bulk_size(roots):
    # Windows DirEntry.stat() does not supply reliable volume/file IDs. Overlap
    # lstat calls instead, sharing one deduplication set across all workers.
    from concurrent.futures import ThreadPoolExecutor
    from threading import Lock
    from itertools import islice
    seen = set()
    lock = Lock()

    def measure(root):
        total = 0
        entries = ((s.st_dev, s.st_ino, s.st_size) for _, s in files_under(root, _paths=False))
        while batch := list(islice(entries, 1024)):
            with lock:
                for dev, ino, length in batch:
                    key = (dev, ino)
                    if key not in seen:
                        seen.add(key)
                        total += length
        return total

    with ThreadPoolExecutor(max_workers=8) as pool:
        return sum(pool.map(measure, roots))


def covering_roots(roots):
    # files_under validates each walked root immediately before enumeration.
    # Still check covered paths (including differently cased aliases) explicitly.
    paths = {str(p): p for p in (Path(root).absolute() for root in roots)}
    unique = set(paths.values())
    covering = set()
    for root in paths.values():
        if root in covering or not unique.isdisjoint(root.parents):
            regular_tree(root)
        else:
            covering.add(root)
    return covering


def size(roots, *, volatile=False):
    covering = covering_roots(roots)
    if os.name == 'nt' and not volatile and len(covering) >= 32:
        return _bulk_size(covering)
    seen = set(); total = 0
    for root in covering:
        for _, s in files_under(root,volatile=volatile):
            key = (s.st_dev,s.st_ino)
            if key not in seen: total += s.st_size; seen.add(key)
    return total

def control_dir(root):
    root = Path(root).resolve()
    p = subprocess.run(['git','-C',str(root),'rev-parse','--path-format=absolute','--git-common-dir'],
                       capture_output=True, text=True)
    base = Path(p.stdout.strip()) if p.returncode == 0 else root/'_workflow'
    return regular_tree(base/'mistletoe-storage-control')

def policy(root):
    p = regular_tree(Path(root)/'_workflow/storage-policy.json')
    value = load(p) if p.exists() else dict(DEFAULTS)
    require(isinstance(value,dict) and set(value)==set(DEFAULTS), 'invalid storage policy fields')
    require(all(type(n) is int and n>0 for n in value.values()), 'storage limits must be positive integers')
    require(value['retained_bytes']>=value['operation_bytes'], 'storage total smaller than operation')
    return value

@contextmanager
def ledger_lock(control, *, transaction=False):
    """Serialize ledger replacement and stale-lock recovery, never the isolated child."""
    control=regular_tree(control)
    control.mkdir(parents=True, exist_ok=True)
    gate=regular_tree(control/'ledger.lock')
    with gate.open('a+b') as stream:
        if os.name=='nt':
            import msvcrt
            def acquire():
                stream.seek(0); msvcrt.locking(stream.fileno(), msvcrt.LK_NBLCK, 1)
            def release():
                stream.seek(0); msvcrt.locking(stream.fileno(), msvcrt.LK_UNLCK, 1)
        else:
            import fcntl
            def acquire(): fcntl.flock(stream, fcntl.LOCK_EX|fcntl.LOCK_NB)
            def release(): fcntl.flock(stream, fcntl.LOCK_UN)
        deadline=time.monotonic()+(30 if transaction else 0)
        while True:
            try:
                acquire(); break
            except OSError:
                require(time.monotonic()<deadline, 'storage ledger locked; active transaction or exclusive writer remains')
                time.sleep(.05)
        try:
            with lock(control,transaction=transaction): yield
        finally:
            release()


def reservation_marker(entry):
    return {k:entry[k] for k in ('id','purpose','reserved_bytes')}


def active_entries(ledger):
    return [e for e in ledger['entries'] if e.get('state') in {'reserved','unknown'}]


def validate_ledger(control,ledger):
    require(ledger.get('version')==1 and ledger.get('domain')==str(control)
            and isinstance(ledger.get('entries'),list),'storage ledger damaged')
    entries=ledger['entries']; ids=[e.get('id') for e in entries]
    require(all(isinstance(i,str) and len(i)==32 and all(c in '0123456789abcdef' for c in i) for i in ids)
            and len(set(ids))==len(ids),'storage reservation identities damaged')
    markers={}
    for p in regular_tree(control/'reservations').glob('*.json'):
        regular_tree(p); marker=load(p)
        require(marker.get('id')==p.stem,'storage reservation marker damaged')
        markers[p.stem]=marker
    require(set(markers)==set(ids),'storage ledger reservation history missing or reset')
    for e in entries:
        require(markers[e['id']]==reservation_marker(e), 'storage reservation ownership drift')
        states={'retained','failed','cleaned'}
        if e.get('isolated') is True:
            states.update({'reserved','unknown'})
            namespace=regular_tree(e['namespace'])
            require(namespace.name==e['id'] and namespace.parent.name=='validation-runs'
                    and namespace.parent.parent.name=='Build' and e['roots']==[str(namespace)]
                    and type(e['owner_pid']) is int and e['owner_pid']>0,
                    'isolated reservation ownership drift')
        require(e.get('state') in states and isinstance(e.get('roots'),list), 'unresolved storage reservation')


def recover_isolated(ledger):
    """Only a dead owner and terminal/no-start evidence can settle its reservation."""
    import storage_reclaim
    for entry in active_entries(ledger):
        if entry.get('isolated') and not _process_alive(entry['owner_pid']):
            markers=any((Path(d)/name).exists() for d in entry.get('recovery_directories',[])
                        for name in ('inflight.json','recovery-required.json'))
            uncertain=storage_reclaim.unresolved_recovery(entry) or (entry['state']=='unknown' and not markers)
            entry['state']='unknown' if uncertain else 'failed'
            entry['failure']='isolated validation owner exited without settlement'
            if not uncertain: entry['actual_retained_bytes']=size(entry['roots'])


def read_ledger(control):
    ledger=control/'ledger.json'
    if ledger.exists():
        value=load(ledger)
    else:
        require(not (control/'initialized.json').exists(), 'missing initialized storage ledger')
        value=dict(version=1,domain=str(control),entries=[])
    validate_ledger(control,value)
    return value


def save_ledger(control,ledger):
    p=regular_tree(control/'ledger.json'); tmp=regular_tree(control/(uuid.uuid4().hex+'.tmp'))
    with tmp.open('xb') as f: f.write(encode(ledger)); f.flush(); os.fsync(f.fileno())
    os.replace(tmp,p)


def write_reservation(control,entry,*,replace=False):
    marker=regular_tree(control/'reservations'/(entry['id']+'.json'))
    marker.parent.mkdir(parents=True,exist_ok=True)
    tmp=regular_tree(control/(entry['id']+'.reservation.tmp')) if replace else marker
    with tmp.open('xb') as f:
        f.write(encode(reservation_marker(entry))); f.flush(); os.fsync(f.fileno())
    if replace: os.replace(tmp,marker)


def recover_terminal(root,control,ledger):
    import storage_reclaim
    storage_reclaim.recover_outputs(root,control,ledger)
    storage_reclaim.pending(root,control,ledger)
    storage_reclaim.recover_nuget_caches(root,control,ledger)
    storage_reclaim.recover_release_builds(root,control,ledger)

class Session:
    def __init__(self, root, purpose, *, reserve_bytes=None):
        self.root=Path(root).resolve(); self.control=control_dir(root)
        authority=self.control.parent.parent if self.control.parent.name=='.git' else self.root
        self.policy=policy(authority)
        self._operation_ceiling=self.policy['operation_bytes']
        self.reserve_bytes=reserve_bytes
        self.id=uuid.uuid4().hex; self.purpose=purpose; self.roots=[]; self.written=0
        self.process_unknown=False

    def __enter__(self):
        require(ACTIVE.get() is None,'storage domain locked; nested entry must use operation wrapper')
        ceiling=self.policy['operation_bytes']
        require(type(ceiling) is int and 0<ceiling<=self._operation_ceiling,
                'invalid storage operation ceiling')
        # Preserve callers that explicitly lowered operation_bytes before entry.
        requested=self.reserve_bytes
        if requested is None:
            requested=ceiling if ceiling!=self._operation_ceiling else min(DEFAULT_RESERVATION_BYTES,ceiling)
        require(type(requested) is int and 0<requested<=ceiling,
                'storage reservation must be positive integer bytes within operation ceiling')
        self.limit=requested
        self.lock=ledger_lock(self.control); self.lock.__enter__()
        try:
            self.ledger=read_ledger(self.control)
            before=encode(self.ledger)
            recover_isolated(self.ledger)
            if encode(self.ledger)!=before: self.save()
            require(not active_entries(self.ledger), 'storage domain locked; isolated validation active or uncertain')
            before=encode(self.ledger)
            recover_terminal(self.root,self.control,self.ledger)
            # Reclamation is useful even when the next requested operation still
            # cannot fit. Persist its evidence before the budget decision.
            if encode(self.ledger)!=before:
                self.save()
            self.old_roots=[p for e in self.ledger['entries'] for p in e['roots']]
            self.baseline=size(self.old_roots)
            require(len(self.ledger['entries'])<4096,'storage ledger entry limit reached; audited maintenance required')
            self.check_retained_budget(self.limit)
            self.entry=dict(id=self.id,purpose=self.purpose,state='reserved',reserved_bytes=self.limit,
                            roots=[],cleanup_eligible=False)
            marker=self.control/'reservations'/(self.id+'.json')
            marker.parent.mkdir(parents=True,exist_ok=True)
            with marker.open('xb') as f:
                f.write(encode({'id':self.id,'purpose':self.purpose,'reserved_bytes':self.limit}))
                f.flush(); os.fsync(f.fileno())
            self.ledger['entries'].append(self.entry); self.save()
            init=self.control/'initialized.json'
            if not init.exists(): init.write_bytes(encode({'version':1,'domain':str(self.control)}))
            self.token=ACTIVE.set(self)
            return self
        except BaseException:
            self.lock.__exit__(*__import__('sys').exc_info()); raise

    def save(self):
        p=self.control/'ledger.json'; tmp=self.control/(self.id+'.tmp')
        regular_tree(p); regular_tree(tmp)
        with tmp.open('xb') as f: f.write(encode(self.ledger)); f.flush(); os.fsync(f.fileno())
        os.replace(tmp,p)

    def track(self,p):
        p=regular_tree(p)
        owned_scratch=(self.purpose=='scratch' and self.entry.get('cleanup_eligible') is True
                       and p.is_relative_to(self.control/'scratch'/self.id))
        require(p != self.control and (not p.is_relative_to(self.control) or owned_scratch),
                'artifact overlaps storage control')
        if any(p==Path(q) or p.is_relative_to(Path(q)) for q in self.roots): return
        self.roots=[q for q in self.roots if not Path(q).is_relative_to(p)]
        if str(p) not in self.roots:
            self.roots.append(str(p)); self.entry['roots']=self.roots[:]; self.save()

    def check_retained_budget(self, required):
        require(self.baseline+required<=self.policy['retained_bytes'],
                'storage retained+reserved budget exceeded: '
                f'retained={self.baseline} bytes, requested={required} bytes, '
                f'limit={self.policy["retained_bytes"]} bytes, '
                f'available={max(0,self.policy["retained_bytes"]-self.baseline)} bytes')

    def _grow_limit(self, required):
        """Expand an under-sized reservation only within the authoritative limits.

        Build tools often replace a large output file while retaining the previous
        evidence copy. The real delta is therefore known only after the child
        starts. Keep the fail-closed ceilings, but do not turn a conservative
        initial estimate into a false failure when retained budget and disk space
        still prove the larger operation is safe.
        """
        require(type(required) is int and required >= 0, 'invalid storage reservation bytes')
        ceiling = self.policy['operation_bytes']
        require(required <= ceiling, 'storage operation budget exceeded')
        self.check_retained_budget(required)
        locations=[Path(p) for p in self.roots] or [self.root]
        volumes=set()
        for p in locations:
            while not p.exists(): p=p.parent
            volume=p.stat().st_dev
            if volume in volumes: continue
            volumes.add(volume)
            require(shutil.disk_usage(p).free >= self.policy['min_free_bytes'] +
                    (required - self.written), 'storage free-space reserve insufficient')
        self.limit=required
        self.entry['reserved_bytes']=required
        marker=self.control/'reservations'/(self.id+'.json')
        tmp=self.control/(self.id+'.reservation.tmp')
        with tmp.open('xb') as f:
            f.write(encode({'id':self.id,'purpose':self.purpose,'reserved_bytes':required}))
            f.flush(); os.fsync(f.fileno())
        os.replace(tmp,marker)
        self.save()

    def check(self, additional=0, measure=False, location=None):
        require(type(additional) is int and additional>=0, 'invalid storage reservation bytes')
        used=max(self.written, size(self.old_roots+self.roots)-self.baseline) if measure else self.written
        if measure: self.written=used
        required=used+additional
        if required>self.limit:
            self._grow_limit(required)
        require(used+additional<=self.limit, 'storage operation budget exceeded')
        locations=[Path(p) for p in self.roots]
        if location is not None: locations.append(Path(location))
        if not locations: locations=[self.root]
        volumes=set()
        for p in locations:
            while not p.exists(): p=p.parent
            volume=p.stat().st_dev
            if volume in volumes: continue
            volumes.add(volume)
            # Operations hold the common-dir lock throughout, so no other operation
            # in this domain has an outstanding reservation. Other projects are not a quota domain.
            require(shutil.disk_usage(p).free>=self.policy['min_free_bytes']+(self.limit-used),
                    'storage free-space reserve insufficient')
        return used

    def write(self,p,data,mode='xb'):
        p=regular_tree(p); require(isinstance(data,bytes), 'storage write requires bytes')
        self.track(p)
        previous=p.stat().st_size if p.exists() else 0
        delta=len(data) if 'a' in mode else max(0,len(data)-previous)
        self.check(delta,location=p)
        p.parent.mkdir(parents=True,exist_ok=True)
        with p.open(mode) as f:
            f.write(data); f.flush(); os.fsync(f.fileno())
        self.written+=delta

    def scratch(self):
        p=self.control/'scratch'/self.id
        # Scratch is a separate, unpublished namespace and never a source for receipts.
        require(self.purpose=='scratch' and not self.roots,'scratch must be standalone')
        owner=encode({'nonce':self.id,'unpublished':True})
        self.check(len(owner),location=p)
        p.mkdir(parents=True,exist_ok=False)
        self.roots=[str(p)]; self.entry['roots']=self.roots[:]
        self.entry['cleanup_eligible']=True
        (p/'owner.json').write_bytes(owner); self.written+=len(owner)
        self.save(); return p

    def temporary_output(self):
        """Fresh isolated build output, reclaimed at close; logs/data/source remain intact."""
        p=regular_tree(self.root/'Build'/'validation-runs'/self.id/'artifacts')
        require(not p.exists(), 'temporary build output already exists')
        self.track(p)
        self.entry.setdefault('temporary_outputs', []).append(str(p))
        if self.entry.get('isolated'):
            # Only new, exclusively owned outputs opt in. Never infer this from an old path.
            self.entry['temporary_msbuild'] = True
        self.save()
        p.mkdir(parents=True, exist_ok=False)
        return p

    def immutable(self,base,target,data):
        """Pool only independent byte copies, never live source/User inode aliases."""
        pool=regular_tree(Path(base)/'.storage-objects'/sha(str(self.control).encode()))
        obj=regular_tree(pool/sha(data))
        self.track(pool); self.track(target)
        if obj.exists():
            require(obj.is_file() and obj.read_bytes()==data, 'immutable storage object damaged')
        else: self.write(obj,data)
        target=regular_tree(target); target.parent.mkdir(parents=True,exist_ok=True)
        # Pool and destination must be on one volume. No silent copy fallback.
        os.link(obj,target)

    def __exit__(self,kind,error,tb):
        try:
            if kind is None:
                try: self.check(measure=True)
                except BaseException as failure:
                    self.entry['state']='failed'
                    self.entry['failure']=str(failure)
                    self.entry['actual_retained_bytes']=size(self.old_roots+self.roots)-self.baseline
                    self.save(); raise
            if self.process_unknown:
                (self.control/'recovery-required.json').write_bytes(encode({'id':self.id,'reason':'unknown owned process tree'}))
                self.entry['state']='unknown'
            else:
                self.entry['state']='failed' if kind else 'retained'
            self.entry['actual_retained_bytes']=size(self.old_roots+self.roots)-self.baseline
            self.save()
        finally:
            try:
                import storage_reclaim
                if (not self.process_unknown and self.entry.get('state') in {'retained','failed'}
                        and not (self.control/'inflight.json').exists()
                        and not (self.control/'recovery-required.json').exists()
                        and not storage_reclaim.unresolved_recovery(self.entry)
                        and self.entry.get('temporary_outputs')):
                    import storage_reclaim
                    try:
                        plan=storage_reclaim.prepare(self.root, self.control,
                            self.entry['temporary_outputs'], 'finished isolated validation '+self.id)
                        storage_reclaim.apply(self.control, plan)
                        self.entry['reclamation_id']=plan['id']
                        self.entry['released_unique_bytes']=plan['released_unique_bytes']
                    except (OSError, Blocked) as failure:
                        self.entry['cleanup_pending_reason']=str(failure)
                    self.save()
                    if self.entry['purpose']=='prepared-local-feed-verification':
                        storage_reclaim.recover_nuget_caches(self.root, self.control, {'entries':[self.entry]})
                        self.save()
                    elif self.entry['purpose']=='local-release-package':
                        storage_reclaim.recover_release_builds(self.root, self.control, {'entries':[self.entry]})
                        self.save()
            finally:
                ACTIVE.reset(self.token); self.lock.__exit__(kind,error,tb)

class ReservationBusy(Blocked):
    """The request fits without concurrent reservations. Not a command failure."""
    def __init__(self, message, max_reserved):
        super().__init__(message)
        self.max_reserved = max_reserved


class IsolatedSession(Session):
    """Concurrent validation: only the fresh nonce directory is writable.

    The ledger lock protects admission, reservation changes and settlement. The
    live reservation protects the entire namespace during child execution and
    the owner's cleanup; unrelated legacy operations remain exclusive.
    """
    def __init__(self,root,purpose='isolated-validation',*,reserve_bytes=None,fit_initial=False):
        super().__init__(root,purpose,reserve_bytes=reserve_bytes)
        self.fit_initial=fit_initial
        self.namespace=regular_tree(self.root/'Build'/'validation-runs'/self.id)
        self.roots=[str(self.namespace)]

    def _budget(self,ledger,required,*,initial=False):
        others=[e for e in ledger['entries'] if e['id']!=self.id]
        retained=size([p for e in others if e['state'] not in {'reserved','unknown'} for p in e['roots']])
        reserved=sum(e['reserved_bytes'] for e in active_entries({'entries':others}))
        available = self.policy['retained_bytes'] - retained
        if initial and self.fit_initial:
            # Fit the estimate before accounting for peers, so contention can
            # still use the existing bounded wait instead of starting too small.
            disk_capacity = shutil.disk_usage(self.root).free - self.policy['min_free_bytes']
            minimum = min(required, DEFAULT_RESERVATION_BYTES)
            require(disk_capacity >= minimum, 'storage free-space reserve insufficient')
            required = max(minimum, min(required, available, disk_capacity))
            if required + reserved <= available and required + reserved > disk_capacity:
                raise ReservationBusy('storage free-space reserve insufficient while peers are active',
                                      disk_capacity - required)
        if required + reserved > available:
            message = ('storage retained+reserved budget exceeded: '
                       f'retained={retained} bytes, active_reserved={reserved} bytes, requested={required} bytes, '
                       f'limit={self.policy["retained_bytes"]} bytes')
            if required <= available:
                raise ReservationBusy(message, available - required)
            raise Blocked(message)
        return required if initial else available - reserved

    def _disk(self,ledger,required,measured):
        # Charge other writers' complete reservations conservatively: their
        # outputs may be shrinking/regrowing between independent samples.
        reserved=sum(e['reserved_bytes'] for e in active_entries(ledger) if e['id']!=self.id)
        require(shutil.disk_usage(self.root).free>=self.policy['min_free_bytes']+
                reserved+max(0,required-measured), 'storage free-space reserve insufficient')

    def __enter__(self):
        require(ACTIVE.get() is None,'storage domain locked; nested entry must use operation wrapper')
        ceiling=self.policy['operation_bytes']
        require(type(ceiling) is int and 0<ceiling<=self._operation_ceiling,'invalid storage operation ceiling')
        requested=self.reserve_bytes
        if requested is None:
            requested=ceiling if ceiling!=self._operation_ceiling else min(DEFAULT_RESERVATION_BYTES,ceiling)
        require(type(requested) is int and 0<requested<=ceiling,
                'storage reservation must be positive integer bytes within operation ceiling')
        with ledger_lock(self.control,transaction=True):
            ledger=read_ledger(self.control)
            before=encode(ledger)
            recover_isolated(ledger)
            if encode(ledger)!=before: save_ledger(self.control,ledger)
            if not active_entries(ledger):
                before=encode(ledger)
                recover_terminal(self.root,self.control,ledger)
                if encode(ledger)!=before: save_ledger(self.control,ledger)
            require(not any(e['state']=='unknown' for e in active_entries(ledger)),
                    'storage isolated process recovery required before writes')
            require(len(ledger['entries'])<4096,'storage ledger entry limit reached; audited maintenance required')
            require(not self.namespace.exists(), 'isolated validation namespace already exists')
            require(not any(self.namespace.is_relative_to(Path(p)) or Path(p).is_relative_to(self.namespace)
                            for e in ledger['entries'] for p in e['roots']), 'isolated validation namespace overlaps tracked output')
            requested=self._budget(ledger,requested,initial=True)
            self._disk(ledger,requested,0)
            self.limit=requested
            self.entry=dict(id=self.id,purpose=self.purpose,state='reserved',reserved_bytes=requested,
                            roots=self.roots[:],cleanup_eligible=False,isolated=True,
                            owner_pid=os.getpid(),namespace=str(self.namespace))
            write_reservation(self.control,self.entry)
            ledger['entries'].append(self.entry); save_ledger(self.control,ledger)
            init=self.control/'initialized.json'
            if not init.exists(): init.write_bytes(encode({'version':1,'domain':str(self.control)}))
        self.token=ACTIVE.set(self)
        return self

    def _own_entry(self,ledger):
        entry=next((e for e in ledger['entries'] if e['id']==self.id),None)
        require(entry is not None and entry['state']=='reserved' and entry.get('isolated') is True
                and entry['owner_pid']==os.getpid() and entry['namespace']==str(self.namespace),
                'isolated reservation ownership lost')
        require(load(self.control/'reservations'/(self.id+'.json'))==reservation_marker(entry),
                'storage reservation ownership drift')
        return entry

    def _replace_entry(self,ledger):
        previous=self._own_entry(ledger)
        ledger['entries'][ledger['entries'].index(previous)]=self.entry.copy()

    def save(self):
        with ledger_lock(self.control,transaction=True):
            ledger=load(self.control/'ledger.json')
            self._replace_entry(ledger); save_ledger(self.control,ledger)

    def track(self,p):
        p=regular_tree(p)
        require(p.is_relative_to(self.namespace),'isolated validation output must remain in its own namespace')

    def scratch(self):
        raise Blocked('isolated validation cannot use shared scratch')

    def check(self,additional=0,measure=False,location=None):
        require(type(additional) is int and additional>=0,'invalid storage reservation bytes')
        if location is not None: self.track(location)
        measured=size(self.roots,volatile=True)
        if measure: self.written=max(self.written,measured)
        used=max(self.written,measured); required=used+additional
        require(required<=self.policy['operation_bytes'],'storage operation budget exceeded')
        if required>self.limit:
            with ledger_lock(self.control,transaction=True):
                ledger=read_ledger(self.control)
                previous=self._own_entry(ledger)
                available=self._budget(ledger,required)
                # Grow in bounded steps to avoid rescanning all retained paths
                # for every small build write. Never exceed available budget.
                limit=max(required,min(self.limit*2,self.policy['operation_bytes'],available))
                try: self._disk(ledger,limit,measured)
                except Blocked:
                    self._disk(ledger,required,measured); limit=required
                self.limit=limit; self.entry['reserved_bytes']=limit
                write_reservation(self.control,self.entry,replace=True)
                ledger['entries'][ledger['entries'].index(previous)]=self.entry.copy()
                save_ledger(self.control,ledger)
        else:
            # Read the latest reservations under a short lock (also avoids
            # holding a Windows file handle across another writer's replace).
            with ledger_lock(self.control,transaction=True):
                ledger=load(self.control/'ledger.json')
                self._own_entry(ledger)
                self._disk(ledger,self.limit,measured)
        return used

    def __exit__(self,kind,error,tb):
        import storage_reclaim
        try:
            failure=None
            if kind is None:
                try: self.check(measure=True)
                except BaseException as ex: failure=ex
            terminal=not self.process_unknown and not storage_reclaim.unresolved_recovery(self.entry)
            self.entry['state']=('failed' if kind or failure else 'retained') if terminal else 'unknown'
            if failure: self.entry['failure']=str(failure)
            # Keep the reservation live until cleanup finishes; no expensive
            # hashing or binary unlinks under the global ledger lock.
            if terminal and self.entry.get('temporary_outputs'):
                try:
                    plan=storage_reclaim.prepare(self.root,self.control,self.entry['temporary_outputs'],
                        'finished isolated validation '+self.id,owner=self.id)
                    # Retry the frozen file identities, not a new scan of a changed directory.
                    self.entry['reclamation_id']=plan['id']
                    storage_reclaim.apply(self.control,plan,owner=self.id)
                    self.entry['released_unique_bytes']=plan['released_unique_bytes']
                except (OSError,Blocked) as ex:
                    self.entry['cleanup_pending_reason']=str(ex)
            # The ledger reports what remains, not the build's pre-cleanup peak.
            self.entry['actual_retained_bytes']=size(self.roots)
            self.save()
            if failure: raise failure
        finally:
            ACTIVE.reset(self.token)


def operation(purpose,root_argument=0,request=False,*,reserve_full_limit=False):
    def decorate(fn):
        @wraps(fn)
        def wrapper(*args,**kwargs):
            root=args[root_argument] if len(args)>root_argument else kwargs['root' if not request else 'out']
            if request: root=load(Path(root)/'request.json')['source_root']
            current=ACTIVE.get()
            if current is not None:
                require(current.control==control_dir(root),'cross-domain nested storage operation')
                return fn(*args,**kwargs)
            guard=Session(root,purpose)
            if reserve_full_limit:
                # Optional legacy capture protocols retain their existing output allowance.
                # An already active outer reservation above is never enlarged.
                guard.reserve_bytes=guard.policy['operation_bytes']
            with guard: return fn(*args,**kwargs)
        return wrapper
    return decorate

def write(p,data,mode='xb'):
    s=ACTIVE.get()
    if s is None:
        # Legacy read-only verification helpers also publish tiny bookkeeping.
        p=Path(p); p.parent.mkdir(parents=True,exist_ok=True)
        with p.open(mode) as f: f.write(data); f.flush(); os.fsync(f.fileno())
    else: s.write(p,data,mode)

def immutable(base,target,data):
    s=ACTIVE.get(); require(s is not None,'immutable copy requires active storage reservation')
    s.immutable(base,target,data)

def preflight_objects(base,records):
    """Reject a known oversized capture before creating any snapshot/pool bytes."""
    current=ACTIVE.get(); require(current is not None,'missing storage reservation')
    pool=regular_tree(Path(base)/'.storage-objects'/sha(str(current.control).encode()))
    unseen={}; needed=0
    for digest,byte_count in records:
        require(isinstance(digest,str) and len(digest)==64 and all(c in '0123456789abcdef' for c in digest)
                and type(byte_count) is int and byte_count>=0,'invalid snapshot input size')
        if digest in unseen:
            require(unseen[digest]==byte_count,'inconsistent snapshot object size'); continue
        unseen[digest]=byte_count; obj=regular_tree(pool/digest)
        if obj.exists():
            require(obj.is_file() and obj.stat().st_size==byte_count,'immutable storage object damaged')
            h=hashlib.sha256()
            with obj.open('rb') as f:
                for chunk in iter(lambda:f.read(1024*1024),b''): h.update(chunk)
            require(h.hexdigest()==digest,'immutable storage object damaged')
        else: needed+=byte_count
    current.check(needed,location=base)
    return needed

def failure_record(p,value):
    """Small terminal/recovery proof must survive an already oversized child output.

    It remains charged at session close; this is not permission to publish a receipt.
    """
    data=encode(value); require(len(data)<=16384,'oversize emergency storage record')
    p=regular_tree(p); current=ACTIVE.get()
    if current is not None: current.track(p)
    p.parent.mkdir(parents=True,exist_ok=True)
    with p.open('xb') as f: f.write(data); f.flush(); os.fsync(f.fileno())

def prune_scratch(root,entry_id):
    """Only explicit unpublished scratch. Evidence and failed artifacts cannot downgrade."""
    control=control_dir(root)
    with ledger_lock(control):
        ledger=read_ledger(control)
        before=encode(ledger); recover_isolated(ledger)
        if encode(ledger)!=before: save_ledger(control,ledger)
        require(not active_entries(ledger), 'storage cleanup blocked by active or uncertain isolated validation')
        matches=[e for e in ledger['entries'] if e['id']==entry_id]
        require(len(matches)==1,'unknown storage entry')
        e=matches[0]
        require(e.get('purpose')=='scratch' and e.get('state')=='retained' and e.get('cleanup_eligible') is True,
                'published/failed/unknown evidence is not scratch')
        expected=regular_tree(control/'scratch'/entry_id)
        require(e['roots']==[str(expected)],'scratch ownership mismatch')
        owned=load(expected/'owner.json')
        require(owned=={'nonce':entry_id,'unpublished':True},'scratch ownership drift')
        files=list(files_under(expected))
        require(all(s.st_nlink==1 for _,s in files),'scratch has external hardlinks')
        require(not any(p.name in {'receipt.json','snapshot.json','request.json'} for p,_ in files),'scratch contains evidence')
        for p,_ in files: p.unlink()
        for directory,dirs,_ in os.walk(expected,topdown=False):
            for name in dirs: Path(directory,name).rmdir()
        expected.rmdir(); e['state']='cleaned'; e['roots']=[]
        tmp=control/(entry_id+'.cleanup.tmp')
        tmp.write_bytes(encode(ledger)); os.replace(tmp,control/'ledger.json')

if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__); p.add_argument('--root',required=True)
    commands=p.add_mutually_exclusive_group(required=True)
    commands.add_argument('--prune-scratch')
    commands.add_argument('--reclaim-output', action='append')
    commands.add_argument('--reclaim-pending', action='store_true')
    commands.add_argument('--status', action='store_true')
    p.add_argument('--full', action='store_true', help='with --status, scan all files without using the status index')
    p.add_argument('--reason', default='')
    a=p.parse_args()
    if a.full and not a.status:
        p.error('--full requires --status')
    if a.status:
        guard=Session(a.root,'status')
        ledger_path=guard.control/'ledger.json'
        entries=load(ledger_path)['entries'] if ledger_path.exists() else []
        active=active_entries({'entries':entries})
        roots=[p for e in entries if e not in active for p in e['roots']]
        if a.full or os.name != 'nt' or not roots:
            retained, measurement = size(roots), {'mode':'full'}
        else:
            # Only this diagnostic entry can reuse a prior inventory. Quota checks
            # and reclamation always call size() against live files.
            from storage_status import measure
            retained, measurement = measure(guard, roots, can_publish=not active)
        reserved=sum(e['reserved_bytes'] for e in active)
        print(json.dumps(dict(policy=guard.policy, retained_bytes=retained, measurement=measurement,
            active_reserved_bytes=reserved,
            active_reservations=[dict(id=e['id'],state=e['state'],owner_pid=e.get('owner_pid'),
                                   reserved_bytes=e['reserved_bytes'],namespace=e.get('namespace')) for e in active],
            available_bytes=max(0,guard.policy['retained_bytes']-retained-reserved),
            disk_free_bytes=shutil.disk_usage(guard.root).free, entries=len(entries),
            writer_lock=(guard.control/'writer.lock').exists(),
            recovery_required=(guard.control/'recovery-required.json').exists(),
            inflight=(guard.control/'inflight.json').exists()),indent=2))
    elif a.prune_scratch:
        prune_scratch(a.root,a.prune_scratch)
    else:
        import storage_reclaim
        root=Path(a.root).resolve(); control=control_dir(root)
        with ledger_lock(control):
            ledger=read_ledger(control)
            before=encode(ledger); recover_isolated(ledger)
            if encode(ledger)!=before: save_ledger(control,ledger)
            require(not active_entries(ledger), 'storage cleanup blocked by active or uncertain isolated validation')
            if a.reclaim_pending:
                roots=[p for e in ledger['entries'] for p in e['roots']]
                baseline=size(roots)
                previous=encode(ledger)
                storage_reclaim.recover_outputs(root,control,ledger)
                storage_reclaim.pending(root,control,ledger)
                storage_reclaim.recover_nuget_caches(root,control,ledger)
                storage_reclaim.recover_release_builds(root,control,ledger)
                if encode(ledger)!=previous:
                    tmp=control/(uuid.uuid4().hex+'.maintenance.tmp')
                    with tmp.open('xb') as stream:
                        stream.write(encode(ledger)); stream.flush(); os.fsync(stream.fileno())
                    os.replace(tmp,control/'ledger.json')
                remaining=size(roots)
                print(json.dumps(dict(before_bytes=baseline,after_bytes=remaining,
                    reclaimed_bytes=baseline-remaining)))
            else:
                plan=storage_reclaim.prepare(root,control,a.reclaim_output,a.reason)
                result=storage_reclaim.apply(control,plan)
                print(json.dumps({k:result[k] for k in ('id','state','unlinked_bytes','released_unique_bytes')}))
