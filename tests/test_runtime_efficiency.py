"""Session, frame and diagnostic lifetimes. No game or desktop input."""
import ast
from contextlib import redirect_stdout
import ctypes
import io
import os
from pathlib import Path
import sys
import tempfile
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'agent'))
import view_scale


class ScaleTests(unittest.TestCase):
    def setUp(self):
        self.state = patch.multiple(view_scale, _DONE=set(), _PENDING={})
        self.state.start()
        self.addCleanup(self.state.stop)

    def test_wrapper_churn_and_reconnect_reuse_a_handle(self):
        a = Mock(_handle=123)
        b = Mock(_handle=ctypes.c_void_p(123))
        for wrapper in [a, b, a, b]:
            self.assertTrue(view_scale.ensure_view_scale(wrapper))
        a.set_screenshot_target_short_side.assert_called_once_with(720)
        b.set_screenshot_target_short_side.assert_not_called()
        view_scale._controller_event(b, "Starting", "connect")
        view_scale._controller_event(b, "Succeeded", "connect")
        view_scale._controller_event(a, "Starting", "screencap")
        b.set_screenshot_target_short_side.assert_called_once_with(720)
        a.set_screenshot_target_short_side.assert_called_once_with(720)

    def test_prepared_first_frame_does_not_reset_native_touch_size(self):
        ctrl = Mock(_handle=45)
        self.assertTrue(view_scale.ensure_view_scale(ctrl, frame=SimpleNamespace(shape=(720,1147,3))))
        self.assertTrue(view_scale.ensure_view_scale(ctrl))
        ctrl.set_screenshot_target_short_side.assert_not_called()
        ctrl.set_screenshot_use_raw_size.assert_not_called()
        view_scale._controller_event(ctrl, "Starting", "connect")
        view_scale._controller_event(ctrl, "Succeeded", "connect")
        ctrl.set_screenshot_target_short_side.assert_called_once_with(720)

    def test_reentrant_callbacks_and_failed_setups_are_not_cached(self):
        controller = Mock(_handle=55)
        controller.set_screenshot_target_short_side.side_effect = [OSError(), True]
        def notify(_):
            view_scale._controller_event(controller, "Starting", "screencap")
            return True
        controller.set_screenshot_use_raw_size.side_effect = notify
        self.assertFalse(view_scale.ensure_view_scale(controller))
        self.assertTrue(view_scale.ensure_view_scale(controller))
        self.assertTrue(view_scale.ensure_view_scale(controller))
        self.assertEqual(controller.set_screenshot_use_raw_size.call_count, 2)

    @unittest.skipUnless(os.getenv('NAVIGATION_NATIVE_TESTS') == '1', 'native Maa binding')
    def test_real_connection_events_initialize_once_per_connect(self):
        from maa.controller import Controller, CustomController
        from maa.define import LoggingLevelEnum
        from maa.tasker import Tasker
        import numpy as np
        class Memory(CustomController):
            def connect(self): return True
            def request_uuid(self): return "memory-only"
            def screencap(self): return np.zeros((720, 1147, 3), np.uint8)
            def forbidden(self, *args): raise AssertionError("unexpected input")
            click = swipe = input_text = start_app = stop_app = key_down = key_up = forbidden
            touch_down = touch_up = touch_move = forbidden
        with tempfile.TemporaryDirectory() as temp:
            Tasker.set_log_dir(Path(os.environ.get('MAAZMXY4_TEST_LOG_DIR', temp))/'scale')
            Tasker.set_stdout_level(LoggingLevelEnum.Off)
            ctrl = Memory()
            sink = view_scale._create_sink()
            tag = ctrl.add_sink(sink)
            try:
                original = Controller.set_screenshot_target_short_side
                with patch.object(Controller, 'set_screenshot_target_short_side',
                                  autospec=True, side_effect=original) as setup:
                    for count in (1, 2):
                        self.assertTrue(ctrl.post_connection().wait().succeeded)
                        for _ in range(2):
                            self.assertTrue(ctrl.post_screencap().wait().succeeded)
                        self.assertEqual(setup.call_count, count)
            finally:
                ctrl.remove_sink(tag)


    @unittest.skipUnless(os.getenv('NAVIGATION_NATIVE_TESTS') == '1', 'native Maa binding')
    def test_missed_sweeps_end_in_failure_after_bounded_reentry(self):
        from maa.controller import CustomController
        from maa.custom_action import CustomAction
        from maa.resource import Resource
        from maa.tasker import Tasker
        from maa.define import LoggingLevelEnum
        import numpy as np
        import threading
        Tasker.set_log_dir(Path(os.environ['MAAZMXY4_TEST_LOG_DIR'])/'sweep')
        Tasker.set_stdout_level(LoggingLevelEnum.Off)
        class Pixels(CustomController):
            def connect(self): return True
            def request_uuid(self): return "sweep-memory"
            def screencap(self): return np.zeros((720, 1147, 3), np.uint8)
            def forbidden(self, *args): raise AssertionError("unexpected input")
            click = swipe = input_text = start_app = stop_app = key_down = key_up = forbidden
            touch_down = touch_up = touch_move = forbidden
        attempts = []
        class Miss(CustomAction):
            def run(self, context, argv):
                attempts.append(argv.node_name)
                return False
        controller, resource, tasker = Pixels(), Resource(), Tasker()
        self.assertTrue(controller.post_connection().wait().succeeded)
        self.assertTrue(resource.post_bundle(ROOT/'assets/resource/base').wait().succeeded)
        resource.register_custom_action("jingjichang_run", Miss())
        self.assertTrue(tasker.bind(resource,controller))
        # Keep both real max_hit limits and the failure edge, use a no-input
        # map fixture and a short recognition timeout instead of the live menu.
        entry, challenge = '扫荡竞技场_入口', '扫荡竞技场_挑战流程'
        patch_data = {entry:dict(action=dict(type='DoNothing'), next=[challenge],
                                 on_error=[], timeout=200, pre_delay=0, post_delay=0, rate_limit=50),
                      challenge:dict(timeout=200, pre_delay=0, post_delay=0)}
        job = tasker.post_task(entry,patch_data)
        waiter = threading.Thread(target=job.wait, daemon=True)
        waiter.start()
        waiter.join(8)
        if waiter.is_alive():
            tasker.post_stop().wait()
            waiter.join(2)
            self.fail(f"sweep loop stalled after {len(attempts)} attempts")
        self.assertFalse(job.succeeded)
        self.assertEqual(attempts, [challenge]*3)

        # A lost window or capture failure must terminate the task. It must
        # not be rerouted to a new round or to a successful daily finish.
        for name, handler in (('福果来_判次数', 'fuguo_enter_check'),
                              ('福果来_副本内', 'fuguo_run'),
                              ('福果来_结算', 'fuguo_check_score')):
            attempts.clear()
            resource.register_custom_action(handler, Miss())
            self.assertFalse(tasker.post_task(name).wait().succeeded, name)
            self.assertEqual(attempts, [name])


class RoomTests(unittest.TestCase):
    def setUp(self):
        # The executable runner initializes a Win32 window at module scope.
        # Compile just its callbacks, replacing all external effects.
        path = ROOT/'agent/voyage/run_zmxy4.py'
        module = ast.parse(path.read_bytes())
        module.body = [node for node in module.body if isinstance(node, ast.FunctionDef)
                       and node.name in {'_scene_ready', '_timed_gw_update', '_post', '_capture'}]
        self.img = object()
        self.g = dict(_frame_cache={}, _PROF=dict(cap=0, gwu=0), _bound_window=Mock(return_value=1),
                      _zg=Mock(grab=Mock(return_value=self.img)), W=940, H=590, cv2=Mock(),
                      _SCENE=dict(want=(2, None), t=0), _MM_DECIDED={'ok':False},
                      _VOYAGER_REF=[SimpleNamespace(new_level=True)], _DUMP_ROOMS=False,
                      _verify_map_index=Mock(), _grab_bgr=Mock(), time=time, win32gui=Mock())
        exec(compile(module, str(path), 'exec'), self.g)
        self.out = redirect_stdout(io.StringIO())
        self.out.__enter__()
        self.addCleanup(self.out.__exit__, None, None, None)

    def test_room_uses_only_detection_frame_and_no_default_png(self):
        def update(_):
            self.g['_capture']()
            self.g['_scene_ready'](1, 'ready')
        self.g['_orig_gw_update'] = update
        self.g['_timed_gw_update'](None)
        self.assertIsNone(self.g['_frame_cache']['room'])
        self.assertIs(self.g['_verify_map_index'].call_args.kwargs['img'], self.img)
        self.g['_zg'].grab.assert_called_once()
        self.g['_grab_bgr'].assert_not_called()
        self.g['cv2'].imencode.assert_not_called()

    def test_key_input_invalidates_room_frame(self):
        self.g['_capture']()
        self.g['_post'](0,0,0)
        self.g['_scene_ready'](1, 'ready')
        self.g['_grab_bgr'].assert_called_once()
        self.assertIsNot(self.g['_verify_map_index'].call_args.kwargs['img'], self.img)
