"""Runtime rebuild failures against isolated directories only."""
from contextlib import ExitStack
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import setup_runtime as setup


class RuntimeStagingTests(unittest.TestCase):
    def setUp(self):
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        self.root = Path(self.stack.enter_context(tempfile.TemporaryDirectory())).resolve()
        self.live = self.root/"python"
        self.live.mkdir()
        (self.live/"old.dll").write_bytes(b"original")

        def build(prefix, path):
            self.assertTrue((self.live/"old.dll").exists())
            self.assertEqual(path.parent.parent, self.root)
            path.mkdir()
            (path/"python.exe").write_bytes(b"candidate")
        self.builder = self.stack.enter_context(patch.object(setup, "build", side_effect=build))
        self.install = self.stack.enter_context(patch.object(setup, "install_dependencies"))
        self.verify = self.stack.enter_context(patch.object(setup, "verify_candidate"))

    def assert_original(self):
        self.assertEqual((self.live/"old.dll").read_bytes(), b"original")
        self.assertEqual(list(self.root.iterdir()), [self.live])

    def test_download_failure_never_replaces_working_runtime(self):
        self.install.side_effect = subprocess.CalledProcessError(1, ["pip"])
        with self.assertRaises(subprocess.CalledProcessError):
            setup.rebuild("fixture", self.live)
        self.install.assert_called_once()
        self.verify.assert_not_called()
        self.assert_original()

    def test_missing_module_or_model_keeps_old_directory(self):
        self.verify.side_effect = subprocess.CalledProcessError(1, ["probe"])
        with self.assertRaises(subprocess.CalledProcessError):
            setup.rebuild("fixture", self.live)
        self.verify.assert_called_once()
        self.assert_original()

    def test_occupied_dll_and_failed_second_rename_roll_back(self):
        rename = Path.rename
        for first in (True, False):
            hit = []
            def fail(path, to):
                if (path == self.live if first else to == self.live and path.name == 'python'):
                    hit.append(path)
                    raise PermissionError("locked fixture")
                return rename(path, to)
            with self.subTest(first=first), patch.object(Path, "rename", fail), self.assertRaises(PermissionError):
                setup.rebuild("fixture", self.live)
            self.assertEqual(len(hit), 1)
            self.assert_original()

    def test_success_keeps_rollback_and_validates_exact_candidate(self):
        backup = setup.rebuild("fixture", self.live)
        self.assertEqual((backup/"old.dll").read_bytes(), b"original")
        self.assertEqual((self.live/"python.exe").read_bytes(), b"candidate")
        self.assertEqual(self.builder.call_args.args[1], self.install.call_args.args[1])
        self.assertEqual(self.verify.call_args.args[0], self.install.call_args.args[1])

    def test_target_replaced_during_probe_is_not_overwritten(self):
        def swap(_):
            self.live.rename(self.root/"moved")
            self.live.mkdir()
            (self.live/"external").write_bytes(b"new")
        self.verify.side_effect = swap
        with self.assertRaisesRegex(ValueError, "已变化"):
            setup.rebuild("fixture", self.live)
        self.assertTrue((self.live/"external").is_file())
        self.assertTrue((self.root/"moved/old.dll").is_file())
