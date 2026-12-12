import copy
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))
import release_actions as release


class FakeGitHub:
    def __init__(self, version="0.66.3+lcb.23.0-NexusBGI-offline-test"):
        self.version = version
        self.repo = {"id": 961, "default_branch": "main"}
        self.workflow = {"id": 161}
        self.run = {"id": 123, "repository": {"id": 961}, "head_repository": {"id": 961},
                    "workflow_id": 161, "path": release.WORKFLOW, "event": "workflow_dispatch",
                    "status": "in_progress", "conclusion": None, "head_branch": "main-OldTeaBag-B185",
                    "head_sha": "a" * 40, "display_title": "BetterGI release:" + version, "run_attempt": 1}
        self.archives = {}
        self.artifacts = []
        self.releases = []
        self.tag = None
        self.writes = []
        self.uploads = []
        self.downloads = []
        self.bad_remote_digest = False
        self.upload_without_asset = False
        self.upload_transport_error = False
        self.change_tag_after_upload = False
        self.tag_race = False
        self.create_failure = False
        self.patch_failure = False
        self.change_attempt_during_download = False
        for number, (kind, (template, magic)) in enumerate(release.KINDS.items(), 1):
            self.set_zip(number, kind, [(template.format(version=version), magic + b"offline-fixture" * 8)])

    def set_zip(self, number, kind, entries, *, symlink=False, compressed=False):
        data = io.BytesIO()
        with zipfile.ZipFile(data, "w", compression=zipfile.ZIP_DEFLATED if compressed else zipfile.ZIP_STORED) as bundle:
            for name, content in entries:
                info = zipfile.ZipInfo(name)
                if symlink:
                    info.external_attr = 0o120777 << 16
                bundle.writestr(info, content)
        raw = data.getvalue()
        self.archives[number] = raw
        artifact = {"id": number, "name": kind, "size_in_bytes": len(raw),
                    "digest": "sha256:" + hashlib.sha256(raw).hexdigest(), "expired": False,
                    "workflow_run": {"id": 123, "head_sha": self.run["head_sha"]}}
        self.artifacts = [a for a in self.artifacts if a["id"] != number] + [artifact]

    def get(self, path):
        base = "repos/" + release.REPOSITORY
        if path == base:
            return copy.deepcopy(self.repo)
        if path == base + "/actions/workflows/publish.yml":
            return copy.deepcopy(self.workflow)
        if path == base + "/actions/runs/123":
            return copy.deepcopy(self.run)
        if "/git/ref/tags/" in path:
            if self.tag is None:
                raise release.NotFound("absent")
            return {"object": {"type": "commit", "sha": self.tag}}
        if path == base + "/releases/50":
            return copy.deepcopy(self.releases[0])
        raise AssertionError("Unexpected read " + path)

    def pages(self, path, key=None):
        if path.endswith("/artifacts"):
            return copy.deepcopy(self.artifacts)
        if path.endswith("/releases"):
            return copy.deepcopy(self.releases)
        raise AssertionError("Unexpected page " + path)

    def download(self, artifact, target):
        self.downloads.append(artifact["id"])
        target.write_bytes(self.archives[artifact["id"]])
        if self.change_attempt_during_download:
            self.run["run_attempt"] = 2

    def write(self, method, path, payload):
        self.writes.append((method, path, copy.deepcopy(payload)))
        if path.endswith("/git/refs"):
            if self.tag_race:
                raise release.ReleaseError("atomic tag reservation conflict")
            assert self.tag is None
            self.tag = payload["sha"]
            return {"object": {"sha": self.tag}}
        if method == "POST" and path.endswith("/releases"):
            self.releases = [dict(payload, id=50, assets=[], html_url="https://example.invalid/offline-release")]
            if self.create_failure:
                raise release.ReleaseError("unknown create response")
            return copy.deepcopy(self.releases[0])
        if method == "PATCH":
            if self.patch_failure:
                raise release.ReleaseError("unknown publication response")
            self.releases[0].update(payload)
            return copy.deepcopy(self.releases[0])
        raise AssertionError("Unexpected mutation " + path)

    def upload(self, tag, path):
        self.uploads.append(path.name)
        if self.upload_without_asset:
            return 1
        digest = "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()
        if self.bad_remote_digest:
            digest = "sha256:" + "0" * 64
        self.releases[0]["assets"].append({"name": path.name, "state": "uploaded", "size": path.stat().st_size, "digest": digest})
        if self.change_tag_after_upload:
            self.tag = "b" * 40
        return 1 if self.upload_transport_error else 0


class SourceTests(unittest.TestCase):
    def setUp(self):
        self.api = FakeGitHub()

    def reject_change(self, container, key, value):
        container[key] = value
        with self.assertRaises(release.ReleaseError):
            release.inspect_build(self.api, 123)
        self.assertEqual([], self.api.writes)

    def test_valid_current_build_and_both_artifacts(self):
        build = release.inspect_build(self.api, "123")
        self.assertEqual((123, 1, "a" * 40, self.api.version), (build.run_id, build.attempt, build.sha, build.version))
        self.assertEqual(2, len(build.artifacts))

    def test_manual_input_cannot_inject_shell_or_url(self):
        for value in ("", "0", "-1", "1/../2", "123?x=y", "1; echo injected", "1\n2", "1" * 30, True):
            with self.subTest(value=value), self.assertRaises(release.ReleaseError):
                release.run_id(value)

    def test_fork_rejected(self):
        self.reject_change(self.api.run, "head_repository", {"id": 999})

    def test_missing_head_repository_rejected(self):
        self.reject_change(self.api.run, "head_repository", None)

    def test_wrong_repository_rejected(self):
        self.reject_change(self.api.run, "repository", {"id": 999})

    def test_wrong_workflow_id_rejected(self):
        self.reject_change(self.api.run, "workflow_id", 999)

    def test_wrong_workflow_path_rejected(self):
        self.reject_change(self.api.run, "path", ".github/workflows/repo-bot.yml")

    def test_pr_trigger_rejected(self):
        self.reject_change(self.api.run, "event", "pull_request")

    def test_completed_build_cannot_be_selected_by_this_workflow(self):
        self.reject_change(self.api.run, "status", "completed")

    def test_untrusted_branches_rejected(self):
        for branch in ("feature/test", "main-OldTeaBag-B185-evil", "main-OldTeaBag-Babc", "main"):
            with self.subTest(branch=branch):
                self.reject_change(self.api.run, "head_branch", branch)

    def test_bad_sha_rejected(self):
        self.reject_change(self.api.run, "head_sha", "main")

    def test_bad_version_rejected(self):
        for title in ("BetterGI release:1.2.3;echo x", "BetterGI release:../1.2.3", "BetterGI release:1.2", "BetterGI 1.2.3"):
            with self.subTest(title=title):
                self.reject_change(self.api.run, "display_title", title)

    def test_missing_duplicate_expired_and_unverifiable_artifacts(self):
        originals = copy.deepcopy(self.api.artifacts)
        variants = [originals[:1], originals + [originals[0]],
                    [dict(originals[0], expired=True), originals[1]],
                    [dict(originals[0], digest=None), originals[1]],
                    [dict(originals[0], workflow_run={"id": 999, "head_sha": "a" * 40}), originals[1]],
                    [dict(originals[0], workflow_run={"id": 123, "head_sha": "b" * 40}), originals[1]]]
        for artifacts in variants:
            with self.subTest(artifacts=artifacts):
                self.api.artifacts = artifacts
                with self.assertRaises(release.ReleaseError):
                    release.inspect_build(self.api, 123)


class PublishTests(unittest.TestCase):
    def setUp(self):
        self.api = FakeGitHub()
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.path = Path(self.folder.name)

    def publish(self):
        return release.publish(self.api, release.inspect_build(self.api, 123), self.path, "修复任务启动问题")

    def assert_private(self):
        self.assertFalse(any(m == "PATCH" for m, _, _ in self.api.writes))
        if self.api.releases:
            self.assertTrue(self.api.releases[0]["draft"])

    def test_two_verified_original_files_published_after_uploads(self):
        status, result = self.publish()
        self.assertEqual("published", status)
        self.assertFalse(result["draft"])
        self.assertFalse(result["prerelease"])
        self.assertEqual("a" * 40, self.api.tag)
        self.assertEqual(2, len(self.api.uploads))
        self.assertEqual("legacy", self.api.writes[-1][2]["make_latest"])
        self.assertIn("/actions/runs/123", result["body"])
        self.assertIn("a" * 40, result["body"])

    def test_reviewed_notes_preserve_markdown_and_provenance(self):
        notes = "## 问题修复\n\n- 关闭 `F2` 面板。\n- 保留 **格式** 和 ${{ text }}。"
        _, result = release.publish(self.api, release.inspect_build(self.api, 123), self.path, notes)
        self.assertTrue(result["body"].startswith(notes + "\n\n"))
        self.assertEqual(result["body"].count("https://space.bilibili.com/388020395"), 1)
        self.assertIn(f"/blob/{result['target_commitish']}/README.md", result["body"])
        for text in ("Actions #123", "a" * 40, f"BetterGI_v{self.api.version}.7z", f"BetterGI.Install.{self.api.version}.exe"):
            self.assertIn(text, result["body"])

    def test_invalid_notes_stop_before_tag_creation(self):
        for notes in (None, "", " \t\n　", "a" * 12001, "x\0y"):
            with self.assertRaises(release.ReleaseError):
                release.publish(self.api, release.inspect_build(self.api, 123), self.path, notes)
        self.assertEqual([], self.api.writes)

    def test_stable_release_uses_github_latest_version_order(self):
        self.api = FakeGitHub("1.2.3")
        _, result = self.publish()
        self.assertFalse(result["prerelease"])
        self.assertEqual("legacy", self.api.writes[-1][2]["make_latest"])

    def test_alpha_with_teabag_metadata_never_becomes_latest(self):
        self.api = FakeGitHub("0.66.3-alpha.1+lcb.23.0-NexusBGI-fix8")
        _, result = self.publish()
        self.assertTrue(result["prerelease"])
        self.assertEqual("false", self.api.writes[-1][2]["make_latest"])

    def test_published_same_version_is_idempotent_without_download(self):
        _, prior = self.publish()
        self.api.writes.clear()
        self.api.downloads.clear()
        status, found = self.publish()
        self.assertEqual(("already-published", prior["id"]), (status, found["id"]))
        self.assertEqual([], self.api.writes)
        self.assertEqual([], self.api.downloads)

    def test_existing_draft_is_preserved_without_upload(self):
        self.api.releases = [{"tag_name": self.api.version, "draft": True}]
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assertEqual([], self.api.writes)
        self.assertEqual([], self.api.uploads)

    def test_existing_tag_is_never_moved(self):
        for sha in ("a" * 40, "b" * 40):
            self.api.tag = sha
            with self.subTest(sha=sha), self.assertRaises(release.ReleaseError):
                self.publish()
        self.assertEqual([], self.api.writes)

    def test_published_wrong_commit_is_not_overwritten(self):
        self.publish()
        self.api.tag = "b" * 40
        self.api.writes.clear()
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assertEqual([], self.api.writes)

    def test_zip_digest_mismatch_cannot_create_tag(self):
        self.api.artifacts[0]["digest"] = "sha256:" + "0" * 64
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assertEqual([], self.api.writes)

    def test_zip_slip_version_extra_file_symlink_and_bad_magic(self):
        template, magic = release.KINDS["BetterGI_7z"]
        name = template.format(version=self.api.version)
        cases = [([("../" + name, magic)], False), ([("wrong-version.7z", magic)], False),
                 ([(name, magic), ("extra.exe", b"MZ")], False), ([(name, magic)], True), ([(name, b"bad")], False)]
        for entries, symlink in cases:
            with self.subTest(entries=entries, symlink=symlink), tempfile.TemporaryDirectory() as folder:
                api = FakeGitHub()
                api.set_zip(1, "BetterGI_7z", entries, symlink=symlink)
                with self.assertRaises(release.ReleaseError):
                    release.publish(api, release.inspect_build(api, 123), Path(folder), "修复任务启动问题")
                self.assertEqual([], api.writes)

    def test_crc_corruption_is_detected_even_with_matching_outer_digest(self):
        artifact = self.api.artifacts[0]
        raw = bytearray(self.api.archives[artifact["id"]])
        offset = 30 + struct.unpack_from("<H", raw, 26)[0] + struct.unpack_from("<H", raw, 28)[0]
        raw[offset] ^= 1
        self.api.archives[artifact["id"]] = bytes(raw)
        artifact["digest"] = "sha256:" + hashlib.sha256(raw).hexdigest()
        with self.assertRaises(zipfile.BadZipFile):
            self.publish()
        self.assertEqual([], self.api.writes)

    def test_rerun_during_download_fails_before_tag_reservation(self):
        self.api.change_attempt_during_download = True
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assertEqual([], self.api.writes)

    def test_atomic_tag_race_fails_without_draft(self):
        self.api.tag_race = True
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assertEqual(1, len(self.api.writes))
        self.assertEqual([], self.api.releases)

    def test_unknown_create_is_not_retried_or_published(self):
        self.api.create_failure = True
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assertEqual(2, len(self.api.writes))
        self.assert_private()

    def test_failed_upload_leaves_private_draft_and_does_not_retry(self):
        self.api.upload_without_asset = True
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assertEqual(1, len(self.api.uploads))
        self.assert_private()

    def test_remote_hash_mismatch_leaves_draft(self):
        self.api.bad_remote_digest = True
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assert_private()

    def test_confirmed_server_upload_is_not_repeated_after_transport_error(self):
        self.api.upload_transport_error = True
        self.publish()
        self.assertEqual(2, len(self.api.uploads))

    def test_tag_changed_before_publication_leaves_private_draft(self):
        self.api.change_tag_after_upload = True
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assert_private()

    def test_unknown_publication_is_not_retried(self):
        self.api.patch_failure = True
        with self.assertRaises(release.ReleaseError):
            self.publish()
        self.assertEqual(1, sum(m == "PATCH" for m, _, _ in self.api.writes))
        self.assertTrue(self.api.releases[0]["draft"])


class NativeDependenciesTests(unittest.TestCase):
    script = ROOT / "Build" / "ReleaseNativeDependencies.ps1"
    files = {
        "Microsoft.ML.OnnxRuntime.DirectML": {
            "onnxruntime.dll": "runtimes/win-x64/native/onnxruntime.dll",
        },
        "Microsoft.AI.DirectML": {
            "DirectML.dll": "bin/x64-win/DirectML.dll",
            "DirectML.Debug.dll": "bin/x64-win/DirectML.Debug.dll",
        },
        "Melanchall.DryWetMidi": {
            "Melanchall_DryWetMidi_Native64.dll": "build/Melanchall_DryWetMidi_Native64.dll",
        },
        "Microsoft.Diagnostics.Tracing.TraceEvent": {
            "amd64/KernelTraceControl.dll": "build/native/amd64/KernelTraceControl.dll",
            "amd64/msdia140.dll": "build/native/amd64/msdia140.dll",
        },
        "Microsoft.Web.WebView2": {
            "runtimes/win-x64/native/WebView2Loader.dll": "runtimes/win-x64/native/WebView2Loader.dll",
        },
    }

    def setUp(self):
        self.pwsh = shutil.which("pwsh")
        if not self.pwsh:
            self.skipTest("需要 PowerShell 验证发行包原生依赖")
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.dist = self.root / "BetterGI"
        self.dist.mkdir()

    def run_script(self, *args):
        return subprocess.run([self.pwsh, "-NoProfile", "-File", str(self.script),
                               "-DistributionDirectory", str(self.dist), *map(str, args)],
                              cwd=self.root, capture_output=True, encoding="utf-8", errors="replace")

    def test_stage_uses_the_resolved_win_x64_packages_and_rejects_missing_source(self):
        cache = self.root / "NuGet cache"
        assets = {"targets": {"net8.0/win-x64": {}}, "libraries": {}, "packageFolders": {str(cache): {}}}
        expected = {}
        for index, (package, entries) in enumerate(self.files.items()):
            key = f"{package}/1.2.{index}"
            package_path = key.lower()
            assets["targets"]["net8.0/win-x64"][key] = {"type": "package"}
            assets["libraries"][key] = {"type": "package", "path": package_path}
            for destination, relative_source in entries.items():
                source = cache / package_path / relative_source
                source.parent.mkdir(parents=True, exist_ok=True)
                source.write_bytes(source.name.encode())
                expected[destination] = source
        (self.dist / "onnxruntime.dll").write_bytes(b"stale runtime")
        assets_file = self.root / "project.assets.json"
        assets_file.write_text(json.dumps(assets), encoding="utf-8")
        result = self.run_script("-ProjectAssets", assets_file)
        self.assertEqual(0, result.returncode, result.stderr)
        for destination, source in expected.items():
            self.assertEqual(source.read_bytes(), (self.dist / destination).read_bytes())
        expected["onnxruntime.dll"].unlink()
        result = self.run_script("-ProjectAssets", assets_file)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("onnxruntime.dll", result.stderr)

    def test_archive_rejects_missing_native_dependency_even_when_staged(self):
        seven_zip = shutil.which("7z")
        if not seven_zip:
            self.skipTest("需要 7-Zip 验证实际 7z 目录")
        for entries in self.files.values():
            for relative_path in entries:
                path = self.dist / relative_path
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"native fixture")
        for archive, options in [("complete.7z", []), ("missing.7z", ["-xr!onnxruntime.dll"])]:
            subprocess.run([seven_zip, "a", archive, "BetterGI", *options], cwd=self.root,
                           check=True, capture_output=True)
        result = self.run_script("-ArchivePath", self.root / "complete.7z")
        self.assertEqual(0, result.returncode, result.stderr)
        result = self.run_script("-ArchivePath", self.root / "missing.7z")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("BetterGI/onnxruntime.dll", result.stderr)


class WorkflowTests(unittest.TestCase):
    def load(self, name):
        import yaml
        return yaml.load((ROOT / ".github/workflows" / name).read_text(encoding="utf-8"), Loader=yaml.BaseLoader)

    def test_publication_uses_existing_dispatch_and_waits_for_all_packages(self):
        data = self.load("publish.yml")
        self.assertEqual({"workflow_dispatch"}, set(data["on"]))
        inputs = data["on"]["workflow_dispatch"]["inputs"]
        self.assertEqual({"version", "expected-sha", "release-notes", "kachina-channel", "create-release", "upload-to-steambird"}, set(inputs))
        self.assertEqual("string", inputs["release-notes"]["type"])
        self.assertEqual("false", inputs["release-notes"]["required"])
        draft = next(step for job in data["jobs"].values() for step in job.get("steps", []) if step.get("name") == "Create Release")
        self.assertIn("inputs['release-notes']", draft["with"]["body"])
        self.assertIn("https://space.bilibili.com/388020395", draft["with"]["body"])
        publish = data["jobs"]["publish_release"]
        self.assertEqual({"validate", "build_dist", "build_installer", "build_setup"}, set(publish["needs"]))
        self.assertIn("needs.validate.outputs.publish == 'true'", publish["if"])
        self.assertIn("!inputs.create-release", publish["if"])
        self.assertNotIn("always()", publish["if"])

    def test_native_dependencies_are_staged_and_verified_before_upload(self):
        steps = self.load("publish.yml")["jobs"]["build_dist"]["steps"]
        names = [step.get("name") for step in steps]
        copy = names.index("🧹 Clear & Move Files")
        stage = names.index("Stage required x64 native dependencies")
        archive = names.index("📦 Generate archive")
        verify = names.index("Verify native dependencies in the release archive")
        upload = next(i for i, step in enumerate(steps) if step.get("with", {}).get("name") == "BetterGI_7z")
        self.assertEqual([copy, stage, archive, verify, upload], sorted([copy, stage, archive, verify, upload]))
        self.assertIn("ReleaseNativeDependencies.ps1", steps[stage]["run"])
        self.assertIn("ReleaseNativeDependencies.ps1", steps[verify]["run"])
        self.assertEqual("error", steps[upload]["with"]["if-no-files-found"])

    def test_micasetup_uses_last_successful_version_and_requires_artifact(self):
        steps = self.load("publish.yml")["jobs"]["build_setup"]["steps"]
        download = next(s for s in steps if s.get("with", {}).get("repository") == "lemutec/MicaSetup")
        self.assertEqual("v2.5.6", download["with"]["tag"])
        self.assertEqual("MicaSetup_v2.5.6.7z", download["with"]["fileName"])
        self.assertNotIn("latest", download["with"])
        upload = next(s for s in steps if s.get("with", {}).get("name") == "BetterGI_Setup")
        self.assertEqual("error", upload["with"]["if-no-files-found"])
        self.assertEqual("BetterGI_Setup_v${{ needs.validate.outputs.version }}.exe", upload["with"]["path"])

    def test_micasetup_failure_or_missing_output_stops_before_rename(self):
        pwsh = shutil.which("pwsh")
        if not pwsh:
            self.skipTest("需要 PowerShell 验证 Actions 的实际打包守卫")
        steps = self.load("publish.yml")["jobs"]["build_setup"]["steps"]
        pack = next(s["run"] for s in steps if "makemica.exe micasetup.json" in s.get("run", ""))
        _, separator, guard = pack.rpartition("\\makemica.exe micasetup.json\n")
        self.assertTrue(separator)
        guard = guard.replace("${{ needs.validate.outputs.version }}", "1.2.3")
        for exit_code, has_output in [(7, False), (7, True), (0, False), (0, True)]:
            with self.subTest(exit_code=exit_code, has_output=has_output), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                if has_output:
                    (root / "BetterGI_Setup.exe").write_bytes(b"fixture")
                # 模拟外部工具返回值，执行工作流原文中的产物检查和重命名。
                script = f"$ErrorActionPreference = 'Stop'; $global:LASTEXITCODE = {exit_code};\n" + guard
                result = subprocess.run([pwsh, "-NoProfile", "-Command", script], cwd=root, capture_output=True)
                succeeds = exit_code == 0 and has_output
                self.assertEqual(succeeds, result.returncode == 0, result.stderr.decode("utf-8", "replace"))
                self.assertEqual(succeeds, (root / "BetterGI_Setup_v1.2.3.exe").is_file())
                self.assertEqual(has_output and not succeeds, (root / "BetterGI_Setup.exe").is_file())
                if not succeeds:
                    expected = "exit code 7" if exit_code else "did not generate BetterGI_Setup.exe"
                    self.assertIn(expected, result.stderr.decode("utf-8", "replace"))

    def test_expected_sha_guard_allows_matching_or_empty_and_rejects_mismatch(self):
        data = self.load("publish.yml")
        option = data["on"]["workflow_dispatch"]["inputs"]["expected-sha"]
        self.assertEqual("false", option["required"])
        step = data["jobs"]["validate"]["steps"][0]
        self.assertEqual("${{ inputs['expected-sha'] }}", step["env"]["EXPECTED_SHA"])
        guard, separator, _ = step["run"].partition('\nversion=')
        self.assertTrue(separator, '提交守卫必须在版本处理之前执行')
        git = shutil.which('git')
        candidate = Path(git).resolve().parent.parent / 'bin' / 'bash.exe' if git and os.name == 'nt' else None
        bash = str(candidate) if candidate and candidate.is_file() else shutil.which('bash')
        if not bash:
            self.skipTest('需要 Bash 验证 Actions 的实际守卫')
        sha = 'a' * 40
        for expected, succeeds in [('', True), (sha, True), ('b' * 40, False), ('not-a-sha', False)]:
            with self.subTest(expected=expected):
                env = os.environ.copy()
                env.update({'EXPECTED_SHA': expected, 'GITHUB_SHA': sha})
                result = subprocess.run([bash, '-c', guard], env=env, capture_output=True)
                self.assertEqual(succeeds, result.returncode == 0, result.stdout.decode('utf-8', 'replace'))

    def test_publication_requires_notes_but_build_only_does_not(self):
        step = self.load("publish.yml")["jobs"]["validate"]["steps"][0]
        self.assertEqual("${{ inputs['release-notes'] }}", step["env"]["RELEASE_NOTES"])
        git = shutil.which('git')
        candidate = Path(git).resolve().parent.parent / 'bin' / 'bash.exe' if git and os.name == 'nt' else None
        bash = str(candidate) if candidate and candidate.is_file() else shutil.which('bash')
        if not bash:
            self.skipTest('需要 Bash 验证实际发布入口')
        for version, notes, success in [('1.2.3', '', True), ('release:1.2.3', '', False),
                                        ('release:1.2.3', ' \t\n', False), ('release:1.2.3', 'a' * 12001, False),
                                        ('release:1.2.3', '## 更新\n- 改进 `F2` 显示', True)]:
            with self.subTest(version=version, length=len(notes)), tempfile.TemporaryDirectory() as folder:
                env = dict(os.environ, REQUESTED_VERSION=version, RELEASE_NOTES=notes, CREATE_DRAFT='false',
                           EXPECTED_SHA='', GITHUB_REPOSITORY=release.REPOSITORY, GITHUB_OUTPUT='result',
                           GITHUB_REF='refs/heads/main-OldTeaBag-B192')
                result = subprocess.run([bash, '-e', '-c', step['run']], cwd=folder, env=env, capture_output=True)
                self.assertEqual(success, result.returncode == 0, result.stdout)
                if success:
                    self.assertIn('publish=' + str(version.startswith('release:')).lower(), (Path(folder) / 'result').read_text())
                else:
                    self.assertIn(b'release-notes', result.stdout)

    def test_permissions_concurrency_and_trusted_checkout(self):
        publish = self.load("publish.yml")["jobs"]["publish_release"]
        self.assertEqual({"contents": "write", "actions": "read"}, publish["permissions"])
        self.assertIn("needs.validate.outputs.version", publish["concurrency"]["group"])
        self.assertEqual("false", publish["concurrency"]["cancel-in-progress"])
        self.assertEqual("max", publish["concurrency"]["queue"])
        checkout = publish["steps"][0]
        self.assertEqual("${{ github.sha }}", checkout["with"]["ref"])
        self.assertEqual("false", checkout["with"]["persist-credentials"])

    def test_push_validation_cannot_publish_and_has_no_write_token(self):
        data = self.load("release-artifacts-check.yml")
        self.assertEqual({"contents": "read"}, data["permissions"])
        self.assertNotIn("workflow_dispatch", data["on"])
        text = json.dumps(data)
        self.assertNotIn("python -B tools/release_actions.py", text)
        self.assertNotIn("GH_TOKEN", text)

    def test_local_real_entry_is_blocked_before_network(self):
        environment = os.environ.copy()
        environment.pop("GITHUB_ACTIONS", None)
        result = subprocess.run([sys.executable, "-B", str(ROOT / "tools/release_actions.py")],
                                env=environment, capture_output=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("GitHub Actions", result.stdout.decode("utf-8", "replace"))


if __name__ == "__main__":
    unittest.main()
