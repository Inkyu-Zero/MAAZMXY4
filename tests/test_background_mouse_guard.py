"""Input ownership boundaries; no OS input, screenshots or game access."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/'agent'))
import background_mouse_guard as guard


class GuardTests(unittest.TestCase):
    def test_memory_controller_and_non_air_window_do_not_load_native_module(self):
        with patch.object(guard, '_native') as native, patch.object(guard, '_air_window', return_value=False):
            for controller in (None, SimpleNamespace(info={}), SimpleNamespace(info={'hwnd': 42})):
                with guard.hold_background_mouse(controller): pass
            native.assert_not_called()

    def test_exception_and_cancellation_release_the_same_lease(self):
        lib = SimpleNamespace(MaaMouseGuardBegin=Mock(return_value=123), MaaMouseGuardEnd=Mock(return_value=True))
        with patch.object(guard, '_native', return_value=lib), patch.object(guard, '_air_window', return_value=True):
            for error in (ValueError('input failed'), KeyboardInterrupt('cancelled')):
                with self.assertRaises(type(error)):
                    with guard.hold_background_mouse(hwnd=42): raise error
                self.assertEqual(lib.MaaMouseGuardEnd.call_args.args[0], 123)
        self.assertEqual(lib.MaaMouseGuardEnd.call_count, 2)

    def test_failure_to_start_never_sends_input(self):
        lib = SimpleNamespace(MaaMouseGuardBegin=Mock(return_value=None), MaaMouseGuardEnd=Mock())
        sent = []
        with patch.object(guard, '_native', return_value=lib), patch.object(guard, '_air_window', return_value=True), \
             patch.object(guard.ctypes, 'get_last_error', return_value=170, create=True):
            with self.assertRaisesRegex(RuntimeError, '未发送输入'):
                with guard.hold_background_mouse(hwnd=42): sent.append(True)
        self.assertFalse(sent)
        lib.MaaMouseGuardEnd.assert_not_called()
        # 窗口繁忙以外的错误不拖延、不重试。
        lib.MaaMouseGuardBegin.assert_called_once_with(42)

    def test_begin_timeout_retries_until_air_pumps_messages(self):
        lib = SimpleNamespace(MaaMouseGuardBegin=Mock(side_effect=[None, None, 321]),
                              MaaMouseGuardEnd=Mock(return_value=True))
        sent = []
        with patch.object(guard, '_native', return_value=lib), patch.object(guard, '_air_window', return_value=True), \
             patch.object(guard.ctypes, 'get_last_error', return_value=1460, create=True), \
             patch.object(guard.time, 'sleep') as sleep:
            with guard.hold_background_mouse(hwnd=42): sent.append(True)
        self.assertEqual(sent, [True])
        self.assertEqual(lib.MaaMouseGuardBegin.call_count, 3)
        self.assertEqual(sleep.call_count, 2)
        self.assertEqual(lib.MaaMouseGuardEnd.call_args.args[0], 321)

    def test_begin_timeout_remains_bounded_and_never_sends_input(self):
        lib = SimpleNamespace(MaaMouseGuardBegin=Mock(return_value=None), MaaMouseGuardEnd=Mock())
        sent = []
        with patch.object(guard, '_native', return_value=lib), patch.object(guard, '_air_window', return_value=True), \
             patch.object(guard.ctypes, 'get_last_error', return_value=1460, create=True), \
             patch.object(guard.time, 'sleep') as sleep:
            with self.assertRaisesRegex(RuntimeError, 'Windows 1460.*未发送输入'):
                with guard.hold_background_mouse(hwnd=42): sent.append(True)
        self.assertEqual(sent, [])
        self.assertEqual(lib.MaaMouseGuardBegin.call_count, guard._BEGIN_ATTEMPTS)
        self.assertEqual(sleep.call_count, guard._BEGIN_ATTEMPTS - 1)
        lib.MaaMouseGuardEnd.assert_not_called()

    def test_missing_module_and_closed_window_fail_before_input(self):
        sent = []
        for which in ('_air_window', '_native'):
            with patch.object(guard, '_air_window', return_value=True), \
                 patch.object(guard, which, side_effect=RuntimeError('unavailable')):
                with self.assertRaisesRegex(RuntimeError, 'unavailable'):
                    with guard.hold_background_mouse(hwnd=42): sent.append(True)
        self.assertFalse(sent)

    def test_failed_cleanup_is_not_published_as_success(self):
        lib = SimpleNamespace(MaaMouseGuardBegin=Mock(return_value=123), MaaMouseGuardEnd=Mock(return_value=False))
        with patch.object(guard, '_native', return_value=lib), patch.object(guard, '_air_window', return_value=True), \
             patch.object(guard.ctypes, 'get_last_error', return_value=5, create=True):
            with self.assertRaisesRegex(guard.MouseGuardError, '清理未确认.*不自动重启'):
                with guard.hold_background_mouse(hwnd=42): pass


if __name__ == '__main__': unittest.main()
