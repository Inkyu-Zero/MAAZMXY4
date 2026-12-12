"""Ignored entry clicks retry on a fresh map frame, not a loading timeout."""
from copy import deepcopy
from types import SimpleNamespace
from unittest.mock import patch
import unittest

from test_bounty_candle import load_runtime, Context
from navigation.runtime import Navigator

runtime = load_runtime()


class FastEntryTests(unittest.TestCase):
    def enter(self, *, ignored=0, loading=0, cancel=False, recognition_costs=None,
              click_trace=None, cancel_after=1, blocked=False, stop_during_loading=False, load_seconds=None):
        ctx = Context(); ctx.tasker.controller.info = {}
        clock = [0.0]; calls = []; images = []; clicks = [] if click_trace is None else click_trace
        state = dict(parameters=dict(navigation=dict(kind='stage',target_node='Target'),
                                     round_flow=dict(scene_node='Scene',load_timeout_ms=15000)))
        current = ['map']; remaining = [loading]
        def capture():
            if current[0] == 'loading':
                if (clock[0] >= load_seconds if load_seconds is not None else remaining[0] == 0): current[0] = 'stage'
                else: remaining[0] -= 1
            image = (len(images)+1, current[0]); images.append(image); return image
        def recognize(name, image):
            calls.append((name, image))
            clock[0] += (recognition_costs or {}).get(name, 0)
            if cancel and name == 'Target' and len(clicks)>=cancel_after: ctx.tasker.stopping = True
            if stop_during_loading and name == 'Nav_StageLoading' and clock[0] > 120:
                ctx.tasker.stopping = True
            return SimpleNamespace(hit=(name == 'Scene' and image[1] == 'stage') or
                (name == 'Nav_StageLoading' and image[1] == 'loading') or
                (name == 'Target' and image[1] == 'map') or
                (name == 'Nav_BlockedDialog' and blocked), box=(image[0]*10,100,10,10))
        def action(name, box):
            self.assertEqual(name,'Target'); clicks.append((clock[0],box))
            if len(clicks)>ignored: current[0]='loading' if loading or load_seconds is not None else 'stage'
            clock[0] += .5  # existing game transition delay; no extra hover wait
            return SimpleNamespace(success=True)
        ctx.run_recognition=recognize;ctx.run_action=action
        nav=Navigator(ctx,{},capture=capture,check=lambda:runtime._check(ctx),log=lambda _:None,
                      clock=lambda:clock[0],wait=lambda t:clock.__setitem__(0,clock[0]+t))
        def navigate(*_):
            nav.deadline=clock[0]+120
            self.assertTrue(nav.recognize('Target').hit)
        with patch.object(runtime,'navigate_round',side_effect=navigate), \
                patch.object(Navigator,'_modal_state',return_value=None):
            try: result=runtime.enter_stage(ctx,state,nav)
            except runtime.Cancelled: result='cancelled'
        return result,clock[0],clicks,calls,images

    def test_ignored_click_retries_early_with_a_fresh_match(self):
        result,elapsed,clicks,_,_=self.enter(ignored=1)
        self.assertTrue(result)
        self.assertEqual(len(clicks),2)
        self.assertLess(clicks[1][0],2)
        self.assertNotEqual(clicks[0][1],clicks[1][1])
        self.assertLess(elapsed,3)

    def test_loading_frames_are_never_clicked(self):
        result,_,clicks,_,images=self.enter(loading=3)
        self.assertTrue(result);self.assertEqual(len(clicks),1)
        self.assertTrue(any(scene=='loading' for _,scene in images))

    def test_long_visible_loading_survives_navigation_deadline_without_more_input(self):
        result,elapsed,clicks,_,_=self.enter(loading=180,recognition_costs={'Scene':.8})
        self.assertTrue(result)
        self.assertGreater(elapsed,120)
        self.assertEqual(len(clicks),1)

    def test_early_loader_limits_ocr_and_capture_rate_without_replaying_input(self):
        result, elapsed, clicks, calls, images = self.enter(load_seconds=12.5)
        self.assertTrue(result)
        self.assertEqual(len(clicks), 1)
        self.assertLessEqual(elapsed, 13.5)
        self.assertLess(len(images), 21)
        self.assertLess(len(calls), 140)
        self.assertEqual(next(image[0] for name, image in calls if name == 'Nav_StageLoading'), 4)

    def test_slow_frames_share_the_polling_interval_and_ocr_is_throttled(self):
        for seconds in [1, 4, 8, 17, 40]:
            with self.subTest(seconds=seconds):
                ok, elapsed, clicks, calls, frames = self.enter(
                    load_seconds=seconds, recognition_costs={"Scene": .12})
                self.assertTrue(ok)
                self.assertEqual(len(clicks), 1)
                self.assertLess(elapsed - seconds, 1.15)
                probes = [n for n, _ in calls if n == "Nav_StageLoading"]
                self.assertLessEqual(len(probes), seconds/2 + 1)
                if seconds >= 8:
                    self.assertLess(len(probes), len(frames)/2)

    def test_long_visible_loading_can_be_stopped(self):
        result,_,clicks,_,_=self.enter(loading=1000,stop_during_loading=True)
        self.assertEqual(result,'cancelled')
        self.assertEqual(len(clicks),1)

    def test_third_click_is_reserved_until_the_loading_window_expires(self):
        result,_,clicks,_,_=self.enter(ignored=2)
        self.assertTrue(result)
        self.assertEqual(len(clicks),3)
        self.assertLess(clicks[1][0],2)
        self.assertGreaterEqual(clicks[2][0]-clicks[1][0],15)

    def test_slow_recognition_cannot_skip_the_last_entry_retry(self):
        # A real failed round crossed its deadline inside the final blocker
        # recognition. Instantaneous mocks used to miss this timeout boundary.
        for probe in ('Result_FailedClear', 'Bounty_StageSettings',
                      'Bounty_StagePause', 'Nav_BlockedDialog'):
            with self.subTest(probe=probe):
                result,_,clicks,_,_=self.enter(ignored=2,recognition_costs={probe:.31})
                self.assertIs(result,True)
                self.assertEqual(len(clicks),3)
                self.assertGreaterEqual(clicks[2][0]-clicks[1][0],15)

    def test_final_ignored_click_exhausts_the_budget_without_a_fourth_click(self):
        clicks=[]
        with self.assertRaisesRegex(runtime.NavigationError,'进关后未识别到通用战斗界面'):
            self.enter(ignored=3,recognition_costs={'Nav_BlockedDialog':.31},click_trace=clicks)
        self.assertEqual(len(clicks),3)

    def test_cancellation_at_the_final_retry_does_not_send_input(self):
        result,_,clicks,_,_=self.enter(ignored=2,cancel=True,cancel_after=2,
                                      recognition_costs={'Nav_BlockedDialog':.31})
        self.assertEqual(result,'cancelled')
        self.assertEqual(len(clicks),2)

    def test_blocker_is_not_overridden_by_a_remaining_retry(self):
        clicks=[]
        with self.assertRaisesRegex(runtime.NavigationError,'进关被登录或其他提示阻断'):
            self.enter(ignored=2,blocked=True,recognition_costs={'Nav_BlockedDialog':.31},click_trace=clicks)
        self.assertEqual(len(clicks),2)

    def test_cancel_before_retry_does_not_click_again(self):
        result,_,clicks,_,_=self.enter(ignored=1,cancel=True)
        self.assertEqual(result,'cancelled');self.assertEqual(len(clicks),1)

    def test_normal_scene_skips_failure_probes_and_uses_one_post_click_image(self):
        result,_,clicks,calls,images=self.enter()
        self.assertTrue(result);self.assertEqual(len(images),2)
        self.assertEqual(len(clicks),1)
        self.assertNotIn('Result_FailedClear',[n for n,_ in calls])
        self.assertNotIn('Nav_BlockedDialog',[n for n,_ in calls])


if __name__=='__main__':unittest.main()
