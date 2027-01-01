import json
import os
import stat
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import storage_limits as s
import storage_reclaim as reclaim
from review_support import Blocked, encode, load, lock


class ReclamationTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory(); self.addCleanup(self.temp.cleanup)
        self.root=Path(self.temp.name).resolve()
        subprocess.run(['git','init','-q',str(self.root)],check=True)
        p=self.root/'_workflow/storage-policy.json'; p.parent.mkdir()
        p.write_bytes(encode(dict(operation_bytes=4096,retained_bytes=16384,min_free_bytes=1)))

    def test_close_removes_binary_and_preserves_user_logs_and_source(self):
        with s.Session(self.root,'test') as guard:
            out=guard.temporary_output()
            for name in ('app.dll','app.pdb','run.log','result.trx','source.cs','User/plugin.dll','data/save.dll'):
                guard.write(out/name,b'content')
        self.assertFalse((out/'app.dll').exists())
        for name in ('run.log','result.trx','source.cs','User/plugin.dll','data/save.dll'):
            self.assertEqual((out/name).read_bytes(),b'content')
        self.assertEqual(load(guard.control/'ledger.json')['entries'][-1]['state'],'retained')

    def test_repeated_and_nested_roots_count_once_without_rewalking(self):
        out=self.root/'Build/old/artifacts'; out.mkdir(parents=True)
        (out/'a.dll').write_bytes(b'abcd')
        with patch.object(s,'files_under', wraps=s.files_under) as walk:
            self.assertEqual(s.size([out,out,out/'a.dll',out.parent]),4)
        self.assertEqual(walk.call_count,1)

    @unittest.skipUnless(os.name == 'nt', 'Windows retained process handles')
    def test_exited_process_with_open_handle_does_not_hold_lock(self):
        from review_support import _process_alive
        self.assertTrue(_process_alive(os.getpid()))
        proc=subprocess.Popen([sys.executable,'-c','pass'])
        proc.wait(timeout=10)
        try:
            self.assertFalse(_process_alive(proc.pid))
        finally:
            proc._handle.Close()

    def test_failure_keeps_failed_state_and_original_log(self):
        with self.assertRaisesRegex(RuntimeError,'test failed'):
            with s.Session(self.root,'test') as guard:
                out=guard.temporary_output()
                guard.write(out/'app.dll',b'output'); guard.write(out/'failure.log',b'original failure')
                raise RuntimeError('test failed')
        self.assertFalse((out/'app.dll').exists())
        self.assertEqual((out/'failure.log').read_bytes(),b'original failure')
        self.assertEqual(load(guard.control/'ledger.json')['entries'][-1]['state'],'failed')

    def test_unknown_process_preserves_binary(self):
        with s.Session(self.root,'test') as guard:
            out=guard.temporary_output(); guard.write(out/'app.dll',b'keep')
            guard.process_unknown=True
        self.assertTrue((out/'app.dll').exists())

    def test_recovery_marker_requires_matching_terminal_job_proof(self):
        for proof_job in ('wrong-job','same-job'):
            with self.assertRaisesRegex(RuntimeError,'original failure'):
                with s.Session(self.root,'failed-job') as guard:
                    out=guard.temporary_output();guard.write(out/'app.dll',b'generated')
                    records=out.parent/'records';recovery=records/'recovery'
                    guard.entry['recovery_directories']=[str(recovery)];guard.save()
                    request=records/'run-process-request.json'
                    guard.write(request,encode({'job':'same-job'}))
                    guard.write(recovery/'recovery-required.json',encode({'job':'same-job','request':str(request)}))
                    guard.write(records/'run-cleanup.json',encode({'job':proof_job,'active_processes':0}))
                    raise RuntimeError('original failure')
            self.assertEqual((out/'app.dll').exists(),proof_job != 'same-job')
            self.assertTrue((recovery/'recovery-required.json').exists())

    def test_interrupted_isolated_terminal_requires_matching_evidence(self):
        job = 'Local\\Mistletoe-' + 'b'*32
        for case in ('valid', 'missing', 'wrong-job', 'active', 'bool', 'wrong-identity', 'wrong-result', 'wrong-command',
                     'bad-cleanup', 'conflicting-marker', 'bad-state', 'duplicate-key'):
            with self.subTest(case=case):
                base = self.root / 'Build' / 'validation-runs' / case
                records = base / 'records'; recovery = records / 'recovery'; recovery.mkdir(parents=True)
                artifacts = base / 'artifacts'; artifacts.mkdir()
                request = records / 'validation-process-request.json'
                entry = dict(isolated=True, purpose='isolated-validation', namespace=str(base), state='unknown',
                             temporary_outputs=[str(artifacts)], recovery_directories=[str(recovery)],
                             owner_pid=1234, roots=[str(base)])
                command = dict(argv=['test', str(artifacts)], cwd=str(self.root))
                (records / 'command.json').write_bytes(encode(command))
                request.write_bytes(encode(dict(command, job=job, outcome=str(records / 'validation-process-result.json'))))
                marker = recovery / 'inflight.json'
                marker.write_bytes(encode(dict(job=job, request=str(request), state='bad' if case == 'bad-state' else 'starting')))
                if case == 'conflicting-marker':
                    (recovery / 'recovery-required.json').write_bytes(encode(dict(job=job, request=str(request), launch_attempted=False)))
                if case == 'duplicate-key':
                    marker.write_bytes(marker.read_bytes().replace(b'{', b'{"state":"starting",', 1))
                identity = dict(job=job, pid=345, creation_filetime=123456)
                if case == 'wrong-identity': identity['job'] = 'another-job'
                (records / 'validation-process-identity.json').write_bytes(encode(identity))
                (records / 'validation-process-result.json').write_bytes(encode(dict(exit_code=1 if case != 'wrong-result' else False)))
                proof = dict(job=job, active_processes=0, helper_exit=0)
                if case == 'wrong-job': proof['job'] = 'another-job'
                if case == 'active': proof['active_processes'] = 1
                if case == 'bool': proof['active_processes'] = False
                if case == 'wrong-command': (records / 'command.json').write_bytes(encode(dict(command, argv=['other'])))
                if case == 'bad-cleanup': (records / 'validation-cleanup.json').write_bytes(b'{')
                if case != 'missing': (records / 'validation-tree-terminal.json').write_bytes(encode(proof))
                with patch.object(s, '_process_alive', return_value=True):
                    s.recover_isolated(dict(entries=[entry]))
                    self.assertEqual(entry['state'], 'unknown')
                with patch.object(s, '_process_alive', return_value=False):
                    s.recover_isolated(dict(entries=[entry]))
                self.assertEqual(entry['state'], 'failed' if case == 'valid' else 'unknown')
                self.assertTrue(marker.is_file())
                self.assertEqual(load(records / 'validation-process-result.json')['exit_code'], 1 if case != 'wrong-result' else False)

    @unittest.skipUnless(os.name == 'nt', 'Windows Job containment')
    def test_job_accounting_persisted_before_final_measurement(self):
        import process_runner
        import validate_command
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=1024*1024,retained_bytes=4*1024*1024,min_free_bytes=1)))
        original = s.IsolatedSession.check
        def interrupted(guard, *args, **kwargs):
            records = guard.namespace / 'records'
            if kwargs.get('measure') and (records / 'validation-process-result.json').exists() and not guard.process_unknown:
                proof = load(records / 'validation-tree-terminal.json')
                self.assertEqual(proof['active_processes'], 0)
                self.assertEqual(proof['job'], load(records / 'validation-process-identity.json')['job'])
                raise Blocked('final measurement interrupted')
            return original(guard, *args, **kwargs)
        with patch.object(s.IsolatedSession, 'check', interrupted), self.assertRaisesRegex(Blocked, 'final measurement interrupted'):
            validate_command.run(self.root, [sys.executable, '-B', '-c', 'raise SystemExit(1)', '{artifacts}'], 15)
        entry = load(s.control_dir(self.root) / 'ledger.json')['entries'][-1]
        self.assertEqual(entry['state'], 'failed')
        self.assertEqual(load(Path(entry['namespace']) / 'records/validation-process-result.json')['exit_code'], 1)

    def test_missing_request_only_recovers_proven_prelaunch_failure(self):
        job='Local\\Mistletoe-'+'a'*32
        cases={'legacy':False,'explicit':False,'mismatched_job':True,'active_job':True,
               'inflight':True,'identity':True,'result':True,'stdout':True,'partial_request':True,
               'missing_command':True,'wrong_artifacts':True,'nonempty_stdin':True,
               'attempted':True,'conflicting_proof':True,'wrong_path':True}
        for case,unresolved in cases.items():
            with self.subTest(case=case):
                namespace=self.root/'Build/validation-runs'/case
                artifacts=namespace/'artifacts'; artifacts.mkdir(parents=True)
                records=namespace/'records'; recovery=records/'recovery'; recovery.mkdir(parents=True)
                request=records/'validation-process-request.json'
                marker=recovery/'recovery-required.json'
                failure={'job':job,'request':str(request),'reason':'cancel/error/unknown terminal; original request remains counted'}
                proof={'job':job,'active_processes':0}
                if case=='mismatched_job': proof['job']='Local\\Mistletoe-'+'b'*32
                if case=='active_job': proof['active_processes']=1
                if case in {'explicit','attempted','conflicting_proof'}:
                    failure['launch_attempted']=case=='attempted'
                    proof['launch_attempted']=case!='explicit'
                if case=='wrong_path': failure['request']=str(self.root/'validation-process-request.json')
                marker.write_bytes(encode(failure))
                (records/'validation-cleanup.json').write_bytes(encode(proof))
                if case not in {'explicit','missing_command'}:
                    (records/'command.json').write_bytes(encode({'argv':['tool',str(artifacts) if case!='wrong_artifacts' else 'other'],
                                                               'cwd':str(self.root)}))
                (records/'validation-stdin.txt').write_bytes(b'input' if case=='nonempty_stdin' else b'')
                if case=='inflight': (recovery/'inflight.json').write_bytes(encode(failure))
                if case in {'identity','result','stdout'}:
                    (records/('validation-'+{'identity':'process-identity.json','result':'process-result.json','stdout':'stdout.log'}[case])).write_bytes(b'launch evidence')
                if case=='partial_request': request.write_bytes(b'{')
                entry={'isolated':True,'namespace':str(namespace),'temporary_outputs':[str(artifacts)],
                       'recovery_directories':[str(recovery)]}
                self.assertEqual(reclaim.unresolved_recovery(entry),unresolved)
                self.assertTrue(marker.exists())
                self.assertEqual(request.exists(),case=='partial_request')

    @unittest.skipUnless(os.name == 'nt', 'Windows prelaunch Job proof')
    def test_request_publication_failure_does_not_block_next_validation(self):
        import process_runner
        import validate_command
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=1024*1024,retained_bytes=4*1024*1024,min_free_bytes=1)))
        original=process_runner.publish
        def fail_request(path,value):
            if path.name=='validation-process-request.json':
                raise Blocked('injected lock contention before process launch')
            return original(path,value)
        argv=[sys.executable,'-c',"raise RuntimeError('must not be launched')",'{artifacts}']
        with patch.object(process_runner,'publish',side_effect=fail_request), self.assertRaisesRegex(Blocked,'before process launch'):
            validate_command.run(self.root,argv,5)
        control=s.control_dir(self.root)
        entry=load(control/'ledger.json')['entries'][-1]
        self.assertEqual(entry['state'],'failed')
        records=Path(entry['namespace'])/'records'
        failure=load(records/'recovery/recovery-required.json'); proof=load(records/'validation-cleanup.json')
        self.assertIs(failure['launch_attempted'],False)
        self.assertEqual(proof,{'job':failure['job'],'active_processes':0,'launch_attempted':False})
        self.assertFalse((records/'validation-process-request.json').exists())
        self.assertFalse((records/'validation-stdout.log').exists())
        with s.IsolatedSession(self.root,reserve_bytes=4096): pass
        self.assertTrue((records/'recovery/recovery-required.json').exists())
        self.assertEqual(load(control/'ledger.json')['entries'][-2]['state'],'failed')

    def test_changed_or_tracked_files_are_kept(self):
        out=self.root/'Build/old/artifacts'; out.mkdir(parents=True)
        (out/'a.dll').write_bytes(b'old'); (out/'b.dll').write_bytes(b'keep')
        control=s.control_dir(self.root)
        with lock(control):
            plan=reclaim.prepare(self.root,control,[out],'explicit old outputs')
            (out/'a.dll').write_bytes(b'new')
            subprocess.run(['git','-C',str(self.root),'add','Build/old/artifacts/b.dll'],check=True)
            reclaim.apply(control,plan)
        self.assertEqual((out/'a.dll').read_bytes(),b'new')
        self.assertEqual((out/'b.dll').read_bytes(),b'keep')

    def test_msbuild_resources_removed_but_screenshots_and_user_assets_kept(self):
        with s.Session(self.root,'resources') as guard:
            out=guard.temporary_output()
            for name in ('bin/app/Assets/model.onnx','bin/app/Assets/icon.png',
                         'bin/app/User/photo.png','screenshot.png','result.json'):
                guard.write(out/name,b'content')
            manifest='\n'.join(str(out/name) for name in
                ('bin/app/Assets/model.onnx','bin/app/Assets/icon.png','bin/app/User/photo.png'))
            guard.write(out/'obj/app.csproj.FileListAbsolute.txt',manifest.encode())
        self.assertFalse((out/'bin/app/Assets/model.onnx').exists())
        self.assertFalse((out/'bin/app/Assets/icon.png').exists())
        for name in ('bin/app/User/photo.png','screenshot.png','result.json'):
            self.assertTrue((out/name).exists())

    def test_default_test_output_uses_sibling_obj_manifest(self):
        out=self.root/'Test/Example/bin/Debug';out.mkdir(parents=True)
        obj=self.root/'Test/Example/obj/Debug';obj.mkdir(parents=True)
        asset=out/'model.onnx';asset.write_bytes(b'generated')
        (out/'screenshot.png').write_bytes(b'keep')
        (obj/'Example.FileListAbsolute.txt').write_text(str(asset),encoding='utf-8')
        with lock(s.control_dir(self.root)):
            plan=reclaim.prepare(self.root,s.control_dir(self.root),[out],'finished test output')
            reclaim.apply(s.control_dir(self.root),plan)
        self.assertFalse(asset.exists());self.assertTrue((out/'screenshot.png').exists())
        with self.assertRaises(Blocked):reclaim.output_path(self.root,self.root/'BetterGenshinImpact/bin/Debug')

    def test_separately_selected_build_bin_and_obj_share_generation_lists(self):
        out=self.root/'Build/old/bin';obj=self.root/'Build/old/obj'
        out.mkdir(parents=True);obj.mkdir()
        asset=out/'model.onnx';asset.write_bytes(b'generated')
        (obj/'app.FileListAbsolute.txt').write_text(str(asset),encoding='utf-8')
        with lock(s.control_dir(self.root)):
            plan=reclaim.prepare(self.root,s.control_dir(self.root),[out,obj],'finished build')
            reclaim.apply(s.control_dir(self.root),plan)
        self.assertFalse(asset.exists())

    def test_deps_manifest_removes_copied_native_payload_not_arbitrary_archive(self):
        with s.Session(self.root,'native-assets') as guard:
            out=guard.temporary_output()
            guard.write(out/'bin/app/runtimes/ios/native/runtime.zip',b'generated')
            guard.write(out/'bin/app/user-archive.zip',b'keep')
            deps={'targets':{'net8':{'Package/1.0':{'runtimeTargets':{
                'runtimes/ios/native/runtime.zip':{'assetType':'native'}}}}}}
            guard.write(out/'bin/app/app.deps.json',encode(deps))
        self.assertFalse((out/'bin/app/runtimes/ios/native/runtime.zip').exists())
        self.assertTrue((out/'bin/app/user-archive.zip').exists())

    def test_malformed_dependency_record_preserved_without_blocking_known_outputs(self):
        with s.Session(self.root,'failed-build-metadata') as guard:
            out=guard.temporary_output()
            guard.write(out/'app.deps.json',b'')
            guard.write(out/'app.dll',b'generated')
            guard.write(out/'runtimes/linux/native/unknown.so',b'keep without evidence')
        self.assertFalse((out/'app.dll').exists())
        self.assertEqual((out/'app.deps.json').read_bytes(),b'')
        self.assertTrue((out/'runtimes/linux/native/unknown.so').exists())

    def test_manifest_only_generated_intermediates(self):
        with s.Session(self.root,'intermediate') as guard:
            out=guard.temporary_output()
            for name in ('obj/app/generated.g.cs','obj/app/generated.baml',
                         'obj/app/unknown.cs','obj/app/proof.json','bin/app/doc.xml'):
                guard.write(out/name,b'content')
            manifest='\n'.join(str(out/name) for name in
                ('obj/app/generated.g.cs','obj/app/generated.baml',
                 'obj/app/proof.json','bin/app/doc.xml'))
            guard.write(out/'obj/app/app.FileListAbsolute.txt',manifest.encode())
        self.assertFalse((out/'obj/app/generated.g.cs').exists())
        self.assertFalse((out/'obj/app/generated.baml').exists())
        for name in ('obj/app/unknown.cs','obj/app/proof.json','bin/app/doc.xml'):
            self.assertTrue((out/name).exists())

    def make_offline_cache(self, terminal=True, interrupted=True):
        import zipfile
        from contextlib import nullcontext
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=1024*1024,retained_bytes=4*1024*1024,min_free_bytes=1)))
        feed=self.root/'feed'; feed.mkdir()
        original=feed/'sample.1.0.nupkg'
        with zipfile.ZipFile(original,'w') as zip:
            zip.writestr('lib/resource.xml',b'original')
            zip.writestr('lib/modified.xml',b'original')
            zip.writestr('data/save.xml',b'original')
        with (patch.object(reclaim,'recover_nuget_caches') if interrupted else nullcontext()), \
                s.Session(self.root,'prepared-local-feed-verification') as guard:
            out=guard.temporary_output(); cache=out/'packages/sample/1.0'
            guard.write(cache/'sample.1.0.nupkg',original.read_bytes())
            guard.write(cache/'lib/resource.xml',b'original')
            guard.write(cache/'lib/modified.xml',b'changed')
            guard.write(cache/'data/save.xml',b'original')
            guard.write(cache/'.nupkg.metadata',b'metadata')
            records=out.parent/'records'
            guard.write(records/'0-process-request.json',encode({'job':'job',
                'argv':['dotnet','restore','project.csproj',f'-p:RestoreSources={feed}'],
                'cwd':str(out/'source')}))
            guard.write(records/'0-tree-terminal.json',encode({'job':'job',
                'active_processes':0 if terminal else 1}))
        return cache, original, guard

    def test_offline_cache_reclaimed_before_next_reservation(self):
        cache, original, guard=self.make_offline_cache()
        with s.Session(self.root,'next'): pass
        self.assertFalse((cache/'sample.1.0.nupkg').exists())
        self.assertFalse((cache/'lib/resource.xml').exists())
        self.assertEqual((cache/'lib/modified.xml').read_bytes(),b'changed')
        self.assertTrue((cache/'data/save.xml').exists())
        self.assertTrue((cache/'.nupkg.metadata').exists())
        self.assertTrue(original.exists())
        entry=load(guard.control/'ledger.json')['entries'][0]
        self.assertGreater(entry['cache_released_unique_bytes'],0)
        self.assertEqual(entry['state'],'retained')

    def test_cache_reclaimed_on_normal_close(self):
        cache, original, guard=self.make_offline_cache(interrupted=False)
        self.assertFalse((cache/'sample.1.0.nupkg').exists())
        self.assertFalse((cache/'lib/resource.xml').exists())
        self.assertTrue(original.exists())

    def test_cache_without_terminal_proof_is_preserved(self):
        cache, original, guard=self.make_offline_cache(terminal=False)
        with s.Session(self.root,'next'): pass
        self.assertTrue((cache/'sample.1.0.nupkg').exists())
        self.assertTrue((cache/'lib/resource.xml').exists())

    def test_cache_changed_source_before_apply_is_preserved(self):
        cache, original, guard=self.make_offline_cache()
        with lock(guard.control):
            entry=load(guard.control/'ledger.json')['entries'][0]
            plan=reclaim.prepare_nuget_cache(self.root,guard.control,entry)
            original.write_bytes(b'changed')
            reclaim.apply(guard.control,plan)
        self.assertTrue((cache/'sample.1.0.nupkg').exists())
        self.assertTrue((cache/'lib/resource.xml').exists())

    def test_release_snapshot_keeps_source_and_only_reclaims_manifest_outputs(self):
        (self.root/'project/bin').mkdir(parents=True)
        (self.root/'project/bin/tracked.dll').write_bytes(b'tracked')
        subprocess.run(['git','-C',str(self.root),'add','project/bin/tracked.dll'],check=True)
        subprocess.run(['git','-C',str(self.root),'-c','user.name=fixture','-c','user.email=fixture@example.invalid',
                        'commit','-qm','fixture'],check=True)
        commit=subprocess.check_output(['git','-C',str(self.root),'rev-parse','HEAD'],text=True).strip()
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=1024*1024,retained_bytes=4*1024*1024,min_free_bytes=1)))
        with s.Session(self.root,'local-release-package') as guard:
            out=guard.temporary_output(); snapshot=out/'input-snapshot'; p=snapshot/'project'
            for name in ('bin/generated.dll','bin/tracked.dll','bin/unknown.dll',
                         'bin/User/save.dll','obj/generated.g.cs','source.cs'):
                guard.write(p/name,b'content')
            manifest='\n'.join(str(p/name) for name in
                ('bin/generated.dll','bin/tracked.dll','bin/User/save.dll','obj/generated.g.cs'))
            guard.write(p/'obj/project.FileListAbsolute.txt',manifest.encode())
            records=out.parent/'records'
            guard.write(records/'0-process-request.json',encode({'job':'job',
                'argv':['dotnet','publish','project.csproj',f'-p:SourceRevisionId={commit}'],
                'cwd':str(snapshot)}))
            guard.write(records/'0-tree-terminal.json',encode({'job':'job','active_processes':0}))
        self.assertFalse((p/'bin/generated.dll').exists())
        self.assertFalse((p/'obj/generated.g.cs').exists())
        for name in ('bin/tracked.dll','bin/unknown.dll','bin/User/save.dll','source.cs'):
            self.assertTrue((p/name).exists(),name)
        self.assertTrue((p/'obj/project.FileListAbsolute.txt').exists())
        self.assertTrue(load(guard.control/'ledger.json')['entries'][-1]['release_reclamation_id'])

    def test_root_and_user_rejected(self):
        for p in (self.root,self.root/'Build',self.root/'Build/task',self.root/'Build/task/User',
                  self.root/'Build/task/artifacts/../../../outside'):
            with self.assertRaises(Blocked):reclaim.output_path(self.root,p)

    def test_receipt_bound_output_is_not_deleted(self):
        out=self.root/'Build/task/artifacts'; out.mkdir(parents=True)
        (out/'receipt.json').write_text('{}'); (out/'a.dll').write_bytes(b'keep')
        with self.assertRaisesRegex(Blocked,'receipt-bound'):
            with lock(s.control_dir(self.root)):
                reclaim.prepare(self.root,s.control_dir(self.root),[out],'old output')
        self.assertTrue((out/'a.dll').exists())

    def test_pending_cleanup_runs_before_budget_check(self):
        with s.Session(self.root,'old') as guard:
            out=self.root/'Build/old/artifacts'; guard.write(out/'a.dll',b'x'*4096)
        with lock(guard.control):
            reclaim.prepare(self.root,guard.control,[out],'reviewed disposable output')
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=4096,retained_bytes=4096,min_free_bytes=1)))
        with s.Session(self.root,'new') as new:
            new.write(self.root/'new.log',b'ok')
        self.assertFalse((out/'a.dll').exists())

    def test_hardlink_retained_copy_is_unchanged(self):
        out=self.root/'Build/old/artifacts'; out.mkdir(parents=True)
        keep=self.root/'keep.dll'; keep.write_bytes(b'keep')
        os.link(keep,out/'copy.dll')
        control=s.control_dir(self.root)
        with lock(control):
            plan=reclaim.prepare(self.root,control,[out],'duplicate')
            reclaim.apply(control,plan)
        self.assertEqual(keep.read_bytes(),b'keep')
        self.assertEqual(plan['released_unique_bytes'],0)

    @unittest.skipUnless(os.name == 'nt', 'Windows readonly hardlink semantics')
    def test_readonly_alias_removed_without_changing_retained_copy(self):
        out=self.root/'Build/old/artifacts';out.mkdir(parents=True)
        keep=self.root/'keep.dll';keep.write_bytes(b'keep')
        os.link(keep,out/'copy.dll');keep.chmod(stat.S_IREAD)
        try:
            attributes=keep.stat().st_file_attributes
            with lock(s.control_dir(self.root)):
                plan=reclaim.prepare(self.root,s.control_dir(self.root),[out],'old duplicate')
                reclaim.apply(s.control_dir(self.root),plan)
            self.assertFalse((out/'copy.dll').exists())
            self.assertEqual(keep.read_bytes(),b'keep')
            self.assertEqual(keep.stat().st_file_attributes,attributes)
        finally:
            keep.chmod(stat.S_IWRITE|stat.S_IREAD)

    def test_symlink_rejected(self):
        out=self.root/'Build/task/artifacts'; out.mkdir(parents=True)
        target=self.root/'keep.dll'; target.write_bytes(b'keep')
        try:(out/'link.dll').symlink_to(target)
        except OSError:self.skipTest('symlink unavailable')
        with self.assertRaises(Blocked):
            with lock(s.control_dir(self.root)):
                reclaim.prepare(self.root,s.control_dir(self.root),[out],'not safe')
        self.assertEqual(target.read_bytes(),b'keep')

    def test_isolated_msbuild_cleanup_is_opt_in_and_preserves_evidence(self):
        generated = ('obj/App/project.assets.json', 'obj/App/App.csproj.nuget.g.props',
                     'obj/App/release/App.g.resources', 'obj/App/release/Views/Main.g.cs',
                     'obj/App/release/Views/Main.baml', 'bin/App/release/Assets/Model/item.csv',
                     'bin/App/release/dicts/STPhrases.txt')
        keep = ('obj/App/release/notes.txt', 'obj/App/release/Source.cs', 'obj/App/result.json',
                'obj/App/release/User/App.g.resources', 'bin/App/release/Assets/unknown.csv',
                'bin/App/release/User/Assets/item.csv', 'bin/App/release/error.txt',
                'input-snapshot/obj/App/release/App.g.resources', 'proof.log', 'failure.trx')
        for session in (s.Session, s.IsolatedSession):
            with session(self.root, 'test') as guard:
                out=guard.temporary_output()
                for name in generated + keep:
                    guard.write(out/name,b'content')
                manifest = ('bin/App/release/Assets/Model/item.csv', 'bin/App/release/dicts/STPhrases.txt',
                            'bin/App/release/User/Assets/item.csv', 'bin/App/release/error.txt')
                guard.write(out/'obj/App/release/App.csproj.FileListAbsolute.txt',
                            '\n'.join(str(out/name) for name in manifest).encode())
            for name in generated:
                self.assertEqual((out/name).exists(), session is s.Session, name)
            for name in keep:
                self.assertEqual((out/name).read_bytes(), b'content', name)
            if session is s.IsolatedSession:
                entry=load(guard.control/'ledger.json')['entries'][-1]
                self.assertEqual(entry['actual_retained_bytes'],s.size([out.parent]))

    def test_publish_and_custom_output_reclaim_only_listed_temporary_assets(self):
        with s.IsolatedSession(self.root) as guard:
            out=guard.temporary_output()
            copies=('bin/ReleasePublish/Assets/map.png','bin/App/publish/dicts/items.txt',
                    'out/Assets/Model/slim.onnx')
            keep=('bin/ReleasePublish/App.zip','bin/ReleasePublish/User/Assets/mine.png',
                  'out/Assets/settings.json','out/report.txt','out/Assets/unlisted.png')
            for name in copies + keep:
                guard.write(out/name,b'original')
            guard.write(out/'obj/App/release/PublishOutputs.abc.txt',
                        '\n'.join(str(out/name) for name in copies[:2]+keep[:-1]).encode())
            guard.write(out/'obj/App/release/App.csproj.FileListAbsolute.txt',str(out/copies[2]).encode())
        for name in copies:
            self.assertFalse((out/name).exists(),name)
        for name in keep:
            self.assertEqual((out/name).read_bytes(),b'original',name)

    def test_isolated_retry_after_locked_file_rechecks_identity_and_remaining_bytes(self):
        original=Path.unlink
        def locked(path, *args, **kwargs):
            if path.name in ('App.g.resources','project.assets.json'): raise PermissionError('busy')
            return original(path, *args, **kwargs)
        with patch.object(Path, 'unlink', locked), s.IsolatedSession(self.root) as guard:
            out=guard.temporary_output()
            resource=out/'obj/App/release/App.g.resources'
            changed=out/'obj/App/project.assets.json'
            guard.write(resource,b'locked'); guard.write(changed,b'generated')
        self.assertTrue(resource.exists())
        changed.write_bytes(b'replaced')
        with s.IsolatedSession(self.root): pass
        self.assertFalse(resource.exists())
        self.assertEqual(changed.read_bytes(),b'replaced')
        entry=load(guard.control/'ledger.json')['entries'][0]
        self.assertEqual(entry['actual_retained_bytes'],len(b'replaced'))
        self.assertEqual(entry['released_unique_bytes'],len(b'locked'))

    def test_isolated_interrupted_cleanup_and_unknown_owner(self):
        with patch.object(reclaim, 'prepare', side_effect=OSError('interrupted')):
            with s.IsolatedSession(self.root) as guard:
                first=guard.temporary_output()/'obj/App/release/App.g.resources'
                guard.write(first,b'generated')
        self.assertTrue(first.exists())
        with s.IsolatedSession(self.root) as guard:
            self.assertFalse(first.exists())
            second=guard.temporary_output()/'obj/App/release/App.g.resources'
            guard.write(second,b'keep'); guard.process_unknown=True
        entries=load(guard.control/'ledger.json')['entries']
        self.assertEqual(entries[0]['actual_retained_bytes'],0)
        self.assertNotIn('cleanup_pending_reason',entries[0])
        self.assertEqual(entries[1]['state'],'unknown')
        self.assertEqual(second.read_bytes(),b'keep')

    def test_completed_output_recovered_after_interrupted_cleanup(self):
        with patch.object(reclaim,'prepare',side_effect=OSError('interrupted')):
            with s.Session(self.root,'old') as guard:
                out=guard.temporary_output(); guard.write(out/'a.dll',b'old')
        self.assertTrue((out/'a.dll').exists())
        with s.Session(self.root,'next'):pass
        self.assertFalse((out/'a.dll').exists())

    @unittest.skipUnless(os.name == 'nt', 'Windows Job Object entry')
    def test_actual_validation_entry_pass_and_fail_cleanup(self):
        import validate_command
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=1024*1024,retained_bytes=4*1024*1024,min_free_bytes=1)))
        for code in (0,7):
            argv=[sys.executable,'-c',
                "from pathlib import Path; import sys; p=Path(sys.argv[1]); "
                "(p/'test.dll').write_bytes(b'generated'); (p/'proof.log').write_text('proof'); "
                "obj=p/'obj/App/release'; obj.mkdir(parents=True); "
                "(obj/'App.g.resources').write_bytes(b'partial WPF build'); "
                "print('real runner'); sys.exit(int(sys.argv[2]))", '{artifacts}',str(code)]
            if code:
                with self.assertRaises(validate_command.ValidationFailed) as failure:
                    validate_command.run(self.root,argv,15)
                self.assertEqual(failure.exception.code,7)
                records=failure.exception.records
            else:
                records=validate_command.run(self.root,argv,15)
            self.assertFalse((records.parent/'artifacts/test.dll').exists())
            self.assertFalse((records.parent/'artifacts/obj/App/release/App.g.resources').exists())
            self.assertEqual((records.parent/'artifacts/proof.log').read_text(),'proof')
            self.assertEqual(load(records/'result.json')['exit_code'],code)
            self.assertIn('real runner',(records/'validation-stdout.log').read_text())

    def test_validation_estimate_fits_capacity_but_actual_bytes_remain_bounded(self):
        from contextlib import ExitStack
        import validate_command
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=8192, retained_bytes=16384, min_free_bytes=1)))
        with s.IsolatedSession(self.root) as seed:
            seed.write(seed.temporary_output()/'proof.log', b'x' * 8192)
        with s.IsolatedSession(self.root) as seed:
            seed.write(seed.temporary_output()/'proof.log', b'x' * 5808)
        with ExitStack() as stack, patch.object(s, 'DEFAULT_RESERVATION_BYTES', 1024):
            session = s.IsolatedSession(self.root, reserve_bytes=4096, fit_initial=True)
            guard = validate_command.admit(stack, session, 0)
            self.assertEqual(guard.limit, 2384)
            self.assertEqual(guard.entry['reserved_bytes'], 2384)
            out = guard.temporary_output()
            guard.write(out/'app.dll', b'x' * 2384)
            with self.assertRaisesRegex(Blocked, r'retained\+reserved'):
                guard.write(out/'excess.log', b'x')
            self.assertFalse((out/'excess.log').exists())
        self.assertFalse((out/'app.dll').exists())
        with self.assertRaisesRegex(Blocked, r'retained\+reserved'):
            with s.IsolatedSession(self.root, reserve_bytes=4096): pass

    @unittest.skipUnless(os.name == 'nt', 'Windows Job Object entry')
    def test_cli_runs_once_when_4gib_estimate_exceeds_shared_balance(self):
        import validate_command
        policy = self.root/'_workflow/storage-policy.json'
        policy.write_bytes(encode(dict(operation_bytes=8*s.GIB, retained_bytes=28*s.GIB, min_free_bytes=1)))
        retained = 28*s.GIB - 3407834449
        argv = [sys.executable, '-B', '-c',
                "from pathlib import Path; import sys; Path(sys.argv[1], 'app.dll').write_bytes(b'build'); print('ran')",
                '{artifacts}']
        # Simulate the retained total without creating 25 GiB of test data.
        actual_size = s.size
        def account(roots, **kwargs):
            return actual_size(roots, **kwargs) if roots else retained
        with patch.object(s, 'size', side_effect=account), patch.object(s.shutil, 'disk_usage') as disk:
            disk.return_value.free = 18*s.GIB
            records = validate_command.run(self.root, argv, 15, reserve_bytes=4*s.GIB)
        entry = s.read_ledger(s.control_dir(self.root))['entries'][-1]
        self.assertEqual(entry['reserved_bytes'], 3407834449)
        self.assertEqual(entry['state'], 'retained')
        self.assertEqual((records/'validation-stdout.log').read_text().strip(), 'ran')
        self.assertFalse((records.parent/'artifacts/app.dll').exists())

    def test_validation_estimate_respects_disk_floor_and_invalid_requests(self):
        with patch.object(s.shutil, 'disk_usage') as disk, patch.object(s, 'DEFAULT_RESERVATION_BYTES', 1024):
            disk.return_value.free = 2001
            with s.IsolatedSession(self.root, reserve_bytes=4096, fit_initial=True) as guard:
                self.assertEqual(guard.limit, 2000)
            disk.return_value.free = 1
            with self.assertRaisesRegex(Blocked, 'free-space'):
                with s.IsolatedSession(self.root, reserve_bytes=4096, fit_initial=True): pass
        for invalid in (0, -1, 4097):
            with self.assertRaisesRegex(Blocked, 'reservation must be positive'):
                with s.IsolatedSession(self.root, reserve_bytes=invalid, fit_initial=True): pass

    def test_wait_only_for_temporary_contention_before_command(self):
        from contextvars import Context
        from contextlib import ExitStack
        import validate_command
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=4096,retained_bytes=4096,min_free_bytes=1)))
        peer=s.IsolatedSession(self.root,reserve_bytes=4096)
        context=Context()
        context.run(peer.__enter__)
        with ExitStack() as stack, self.assertRaises(s.ReservationBusy):
            validate_command.admit(stack,s.IsolatedSession(self.root),0)
        def release(_):
            self.assertFalse((peer.control/'writer.lock').exists())
            context.run(peer.__exit__,None,None,None)
        with ExitStack() as stack, patch.object(validate_command, 'time') as clock:
            clock.monotonic.return_value=0
            clock.sleep.side_effect=release
            command=validate_command.admit(stack,s.IsolatedSession(self.root,fit_initial=True),10)
            clock.sleep.assert_called_once()
            self.assertEqual(len(s.active_entries(s.read_ledger(peer.control))),1)
            command.write(command.temporary_output()/'keep.log',b'proof')
        with ExitStack() as stack, patch.object(validate_command,'time') as clock:
            with self.assertRaisesRegex(Blocked,'retained\\+reserved'):
                validate_command.admit(stack,s.IsolatedSession(self.root,reserve_bytes=4096),10)
            clock.sleep.assert_not_called()

    @unittest.skipUnless(os.name == 'nt', 'Windows Job Object entry')
    def test_cli_compacts_only_long_success_stdout(self):
        import validate_command
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=1024*1024,retained_bytes=4*1024*1024,min_free_bytes=1)))
        text=b'begin\n'+b'line\n'*40000+b'end\n'
        for code,flags in ((0,[]),(0,['--keep-full-logs']),(7,[])):
            cmd=[sys.executable,'-B',validate_command.__file__,'--root',str(self.root),*flags,'--',
                 sys.executable,'-c',"import sys; sys.stdout.buffer.write(b'begin\\n'+b'line\\n'*40000+b'end\\n'); "
                 "sys.stderr.buffer.write(b'warning'*20000); sys.exit(int(sys.argv[1]))",str(code),'{artifacts}']
            proc=subprocess.run(cmd,capture_output=True,text=True,timeout=20)
            self.assertEqual(proc.returncode,code,proc.stderr)
            records=Path(proc.stdout.strip()); result=load(records/'result.json')
            data=Path(result['stdout']).read_bytes()
            self.assertEqual(Path(result['stderr']).read_bytes(),b'warning'*20000)
            if code or flags:
                self.assertEqual(data,text)
                self.assertNotIn('stdout_original_bytes',result)
            else:
                self.assertEqual(result['stdout_original_bytes'],len(text))
                self.assertLess(len(data),66000)
                self.assertTrue(data.startswith(b'begin\n') and data.endswith(b'end\n'))
                self.assertIn(b'bytes omitted',data)

    @unittest.skipUnless(os.name == 'nt', 'Windows Job Object entry')
    def test_parallel_worktree_validations_hold_independent_quota_and_cleanup(self):
        import time
        import validate_command
        self.root.joinpath('fixture').write_text('fixture')
        subprocess.run(['git','-C',str(self.root),'add','fixture'],check=True)
        subprocess.run(['git','-C',str(self.root),'-c','user.name=fixture','-c','user.email=fixture@example.invalid',
                        'commit','-qm','fixture'],check=True)
        with tempfile.TemporaryDirectory() as sibling:
            other=Path(sibling)/'worktree'
            subprocess.run(['git','-C',str(self.root),'worktree','add','--detach',str(other)],check=True,capture_output=True)
            (self.root/'_workflow/storage-policy.json').write_bytes(encode(
                dict(operation_bytes=65536,retained_bytes=2*65536,min_free_bytes=1)))
            script=str(Path(validate_command.__file__).resolve())
            child="""from pathlib import Path
import sys,time
p=Path(sys.argv[1]); (p/'test.dll').write_bytes(b'generated'); (p/'ready.log').write_text('ready')
for i in range(400):
    if (p/'release.log').exists(): break
    time.sleep(.05)
else: sys.exit(9)
"""
            procs=[]
            def start(root):
                proc=subprocess.Popen([sys.executable,'-B',script,'--root',str(root),'--timeout','25',
                    '--reserve-bytes','65536','--',sys.executable,'-c',child,'{artifacts}'],
                    stdout=subprocess.PIPE,stderr=subprocess.PIPE)
                procs.append(proc); return proc
            def ready(root,proc):
                deadline=time.monotonic()+10
                while time.monotonic()<deadline:
                    paths=list((root/'Build/validation-runs').glob('*/artifacts/ready.log'))
                    if paths: return paths[0].parent
                    if proc.poll() is not None: self.fail(str(proc.communicate()))
                    time.sleep(.05)
                self.fail('validation never reached its child barrier')
            def finish(proc):
                stdout,stderr=proc.communicate(timeout=15)
                self.assertEqual(proc.returncode,0,(stdout,stderr))
            try:
                a=start(self.root); out_a=ready(self.root,a)
                b=start(other); out_b=ready(other,b)
                self.assertIsNone(a.poll()); self.assertIsNone(b.poll())
                control=s.control_dir(self.root)
                with s.ledger_lock(control,transaction=True):
                    entries=s.active_entries(s.read_ledger(control))
                    self.assertEqual(len(entries),2)
                    self.assertEqual(sum(e['reserved_bytes'] for e in entries),2*65536)
                    with self.assertRaisesRegex(Blocked,'overlaps active'):
                        reclaim.prepare(self.root,control,[out_a],'must not delete live output')
                with self.assertRaisesRegex(Blocked,r'retained\+reserved'):
                    with s.IsolatedSession(self.root,reserve_bytes=1): pass
                (out_a/'release.log').write_text('continue'); finish(a)
                self.assertFalse((out_a/'test.dll').exists())
                self.assertTrue((out_b/'test.dll').exists()); self.assertIsNone(b.poll())
                (out_b/'release.log').write_text('continue'); finish(b)
                self.assertFalse((out_b/'test.dll').exists())
                entries=load(control/'ledger.json')['entries']
                self.assertEqual([e['state'] for e in entries],['retained','retained'])
                self.assertTrue(all(e.get('reclamation_id') for e in entries))
            finally:
                # Release only this fixture's children, even after an assertion.
                for root in (self.root,other):
                    for marker in (root/'Build/validation-runs').glob('*/artifacts/ready.log'):
                        marker.with_name('release.log').write_text('continue')
                for proc in procs:
                    if proc.poll() is None: proc.communicate(timeout=30)
                subprocess.run(['git','-C',str(self.root),'worktree','remove','--force',str(other)],check=True,capture_output=True)

    @unittest.skipUnless(os.name == 'nt', 'Windows terminated job proof')
    def test_actual_timeout_reclaims_payload_and_keeps_failure_markers(self):
        import validate_command
        (self.root/'_workflow/storage-policy.json').write_bytes(encode(
            dict(operation_bytes=1024*1024,retained_bytes=4*1024*1024,min_free_bytes=1)))
        argv=[sys.executable,'-c',
              "from pathlib import Path; import sys,time; "
              "(Path(sys.argv[1])/'timeout.dll').write_bytes(b'generated'); time.sleep(30)",'{artifacts}']
        with self.assertRaises(subprocess.TimeoutExpired):
            validate_command.run(self.root,argv,2)
        entry=load(s.control_dir(self.root)/'ledger.json')['entries'][-1]
        self.assertEqual(entry['state'],'failed')
        out=Path(entry['temporary_outputs'][0])
        self.assertFalse((out/'timeout.dll').exists())
        self.assertTrue((out.parent/'records/recovery/recovery-required.json').exists())
        self.assertEqual(load(out.parent/'records/validation-cleanup.json')['active_processes'],0)


if __name__=='__main__':unittest.main()
