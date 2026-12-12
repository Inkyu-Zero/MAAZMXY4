"""Activity actions with synthetic controllers and no game input."""
from contextlib import ExitStack
import json
import os
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT/'agent'))


@unittest.skipUnless(os.getenv('NAVIGATION_NATIVE_TESTS') == '1', 'Maa Python binding required')
class ActivityTests(unittest.TestCase):
    def setUp(self):
        import numpy as np
        import fuguo_action as actions
        import script_task
        self.actions = actions
        self.script = script_task
        self.mocks = ExitStack()
        self.addCleanup(self.mocks.close)
        self.log = self.replace('_log')
        self.replace('_gui')
        self.sleep = self.mocks.enter_context(patch.object(actions.time, 'sleep'))
        self.frame = np.zeros((10, 12, 3), dtype=np.uint8)
        self.ctrl = Mock(info={'hwnd': 111, 'type': 'win32'})
        self.ctx = SimpleNamespace(tasker=SimpleNamespace(controller=self.ctrl, stopping=False))

    def replace(self, name, **kwargs):
        return self.mocks.enter_context(patch.object(self.actions, name, **kwargs))

    def test_voyage_output_batches_keep_order_and_both_log_formats(self):
        import voyage_action
        writes = []
        def append(path, text): writes.append((path, text))
        with patch.object(voyage_action, '_safe_print') as panel, patch.object(voyage_action,'append_log',side_effect=append):
            channel = voyage_action._VoyageOutput()
            for n in range(100):
                channel.write(str(n))
            self.assertEqual(panel.call_count,100)
            self.assertEqual(len(writes),6)
            channel.flush()
            channel.flush()
            self.assertEqual(len(writes),8)
            self.assertEqual(''.join(text for _, text in writes[::2]), ''.join(f'{i}{os.linesep}' for i in range(100)))
            lines = ''.join(text for _, text in writes[1::2]).splitlines()
            self.assertTrue(all(line.startswith('[') and line.endswith('] '+str(i)) for i,line in enumerate(lines)))

    def test_sweep_exception_is_failure(self):
        run = self.actions.JingJiChangRun()
        with patch.object(run, '_run', side_effect=RuntimeError('injected')) as fault:
            self.assertFalse(run.run(self.ctx, None))
            fault.assert_called_once()
            self.assertIn('injected', str(self.log.call_args_list))

    def test_sweep_no_blind_clicks_or_success_on_unreadable_count(self):
        self.replace('_grab_raw', return_value=self.frame)
        self.replace('_jingjichang_left', return_value=None)
        self.replace('_jingjichang_tong', return_value=(400, 222))
        self.replace('_jingjichang_ready', return_value=True)
        self.assertFalse(self.actions.JingJiChangRun().run(self.ctx, None))
        self.ctrl.post_click.assert_not_called()

    def test_sweep_uses_one_frame_per_decision_and_only_zero_is_done(self):
        grab = self.replace('_grab_raw', return_value=self.frame)
        left = self.replace('_jingjichang_left', side_effect=[2, 1, 0])
        self.replace('_jingjichang_tong', return_value=(400, 222))
        self.replace('_jingjichang_ready', return_value=True)
        self.assertTrue(self.actions.JingJiChangRun().run(self.ctx, None))
        self.assertEqual((left.call_count, grab.call_count, self.ctrl.post_click.call_count), (3, 3, 2))

    def test_sweep_never_succeeds_on_limit_or_stop(self):
        self.replace('_grab_raw', return_value=self.frame)
        self.replace('_jingjichang_left', return_value=1)
        self.replace('_jingjichang_ready', return_value=True)
        self.replace('_jingjichang_tong', return_value=(1, 2))
        self.assertFalse(self.actions.JingJiChangRun().run(self.ctx, None))
        self.assertEqual(self.ctrl.post_click.call_count, 3)
        self.ctrl.post_click.reset_mock()
        self.ctx.tasker.stopping = True
        self.assertFalse(self.actions.JingJiChangRun().run(self.ctx, None))
        self.ctrl.post_click.assert_not_called()

    def test_single_capture_budget_and_cancel(self):
        job = self.ctrl.post_screencap.return_value.wait.return_value
        job.succeeded = False
        with self.assertRaises(self.script.CaptureUnavailable):
            self.actions._grab_raw(self.ctx)
        self.assertEqual(self.ctrl.post_screencap.call_count, 3)
        self.assertEqual(self.sleep.call_count, 2)
        self.ctx.tasker.stopping = True
        with self.assertRaises(self.script.Cancelled):
            self.actions._grab_raw(self.ctx)
        self.assertEqual(self.ctrl.post_screencap.call_count, 3)
        self.assertEqual(self.sleep.call_count, 2)

    def test_transient_capture_and_stopping_during_pet_wait(self):
        failed = SimpleNamespace(succeeded=False)
        ok = SimpleNamespace(succeeded=True, get=lambda: self.frame)
        self.ctrl.post_screencap.return_value.wait.side_effect = [failed, ok]
        self.assertIs(self.actions._grab_raw(self.ctx), self.frame)
        self.ctx.tasker.stopping = True
        self.sleep.reset_mock()
        self.assertFalse(self.actions.DouChongWaitWin().run(self.ctx, None))
        self.sleep.assert_not_called()
        self.ctrl.post_click.assert_not_called()

    def test_crop_has_identical_thresholds_and_keeps_a_black_frame(self):
        import numpy as np
        for shape in ((95,147,3),(720,1147,3)):
            img = np.full(shape, 8, dtype=np.uint8)
            self.assertTrue(np.array_equal(self.actions._trim_border(img),img))
            img[5,7,2] = 9
            img[-9,-14,0] = 14
            self.assertTrue(np.array_equal(self.actions._trim_border(img),img[5:-8,7:-13]))

    def test_fruit_cancellation_and_timeout_release_input_without_claiming_success(self):
        window = self.replace('WindowLease')
        window.return_value.__enter__.return_value.hwnd = 111
        post = self.replace('_post')
        def cancel(context, argv, keys):
            keys.send(65, True)
            context.tasker.stopping = True
            keys.send(68, True)
        action = self.actions.FuguoRun()
        with patch.object(action, '_run_impl', side_effect=cancel):
            self.assertFalse(action.run(self.ctx,None))
        self.assertEqual([c.args for c in post.call_args_list],[(111,65,True),(111,65,False)])
        self.ctx.tasker.stopping = False
        self.replace('_grab', return_value=self.frame)
        self.replace('_player_x', return_value=5)
        with patch.dict(self.actions.VIS,round_timeout=-1):
            self.assertFalse(action.run(self.ctx,None))
        self.assertEqual(post.call_count,2)

    def test_fruit_reuses_ready_frame_and_releases_all_keys_on_send_error(self):
        window = self.replace('WindowLease').return_value.__enter__.return_value
        window.hwnd = 111
        grab = self.replace('_grab', return_value=self.frame)
        player = self.replace('_player_x', return_value=5)
        self.replace('_guard_warning', return_value=False)
        self.replace('_detect_fruits', return_value=[])
        success = self.replace('_find_success', return_value=True)
        with patch.dict(self.actions.VIS, claim_probe_interval=-1):
            self.assertTrue(self.actions.FuguoRun().run(self.ctx, None))
        grab.assert_called_once_with(self.ctx)
        player.assert_called_once_with(self.frame)
        success.assert_called_once_with(self.ctx, self.frame)
        keys = self.actions._FruitInput(self.ctx, window)
        post = self.replace('_post', side_effect=[None, None, OSError("send failed"), None])
        keys.send(65, True)
        keys.send(68, True)
        with self.assertRaisesRegex(OSError, "send failed"):
            keys.release()
        self.assertEqual({c.args[1] for c in post.call_args_list if not c.args[2]}, {65, 68})

    def test_no_attempts_is_distinct_from_capture_failure(self):
        grab = self.replace('capture', return_value=self.frame)
        left = self.replace('_fg_left', return_value=0)
        route = self.ctx.override_next = Mock(return_value=True)
        action = self.actions.FuguoEnterCheck()
        self.assertTrue(action.run(self.ctx, None))
        route.assert_called_once_with('福果来_判次数', ['福果来_结束'])
        route.reset_mock()
        left.return_value = 1
        self.assertTrue(action.run(self.ctx, None))
        grab.side_effect = self.script.CaptureUnavailable('failed capture')
        self.assertFalse(action.run(self.ctx, None))
        route.assert_not_called()

    def test_fruit_input_bound_to_controller_and_released_on_error(self):
        window = self.replace('WindowLease')
        lease = window.return_value.__enter__.return_value
        lease.hwnd = 111
        post = self.replace('_post')
        def fail(context, argv, keys):
            keys.send(65, True)
            raise RuntimeError('injected')
        action = self.actions.FuguoRun()
        with patch.object(action, '_run_impl', side_effect=fail):
            self.assertFalse(action.run(self.ctx, None))
        window.assert_called_once_with(111, adapt=False)
        self.assertEqual([c.args for c in post.call_args_list], [(111, 65, True), (111, 65, False)])
        self.assertGreaterEqual(lease.require_identity.call_count, 2)
        window.return_value.__exit__.assert_called_once()

    def test_fruit_missing_window_and_recycled_handle(self):
        window = self.replace('WindowLease')
        post = self.replace('_post')
        self.ctrl.info = {}
        self.assertFalse(self.actions.FuguoRun().run(self.ctx, None))
        window.assert_not_called()
        self.ctrl.info = {'hwnd': 222}
        lease = window.return_value.__enter__.return_value
        lease.hwnd = 222
        lease.require_identity.side_effect = [None, RuntimeError('changed'), RuntimeError('changed')]
        def recycle(context, argv, keys):
            keys.send(65, True)
            keys.send(68, True)
        action = self.actions.FuguoRun()
        with patch.object(action, '_run_impl', side_effect=recycle):
            self.assertFalse(action.run(self.ctx, None))
        post.assert_called_once_with(222, 65, True)


class SweepResourceTests(unittest.TestCase):
    def test_fruit_failures_never_loop_or_claim_a_finished_day(self):
        nodes = json.loads((ROOT/'assets/resource/base/pipeline/福果来.json').read_bytes())
        for node in ('福果来_判次数', '福果来_副本内', '福果来_结算'):
            self.assertFalse(nodes[node].get('on_error'))

    def test_reentry_has_a_limit(self):
        nodes = json.loads((ROOT/'assets/resource/base/pipeline/扫荡竞技场.json').read_bytes())
        self.assertGreater(nodes['扫荡竞技场_入口']['max_hit'], 1)
        self.assertLessEqual(nodes['扫荡竞技场_入口']['max_hit'], 20)
        self.assertGreater(nodes['扫荡竞技场_挑战流程']['max_hit'], 1)
        self.assertLessEqual(nodes['扫荡竞技场_挑战流程']['max_hit'], 3)
