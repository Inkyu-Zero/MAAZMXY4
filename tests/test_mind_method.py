"""Task-option wiring and backpack interaction on saved images, with no game window."""
import json
import os
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[1]


class MindMethodTests(unittest.TestCase):
    def test_settings_offer_three_modes_and_two_slots_for_combat_tasks(self):
        sys.path.insert(0, str(ROOT/'agent'))
        from task_catalog import task_catalog
        interface = json.loads((ROOT/'assets/interface.json').read_bytes())
        combat = {t['entry'] for t in task_catalog(ROOT, bindings={})
                  if (t['management_profile'] or {}).get('parameters', {}).get('round_flow')}
        self.assertIn('Arena', combat)
        self.assertEqual({t['entry'] for t in interface['task'] if '战前心法' in t.get('option', [])}, combat)
        modes = interface['option']['战前心法']
        self.assertEqual(modes['default_case'], '不检查')
        def values(case):
            return case['pipeline_override']['脚本任务设置']['action']['param']['custom_action_param']
        self.assertEqual([(values(c)['mind_method_mode'], c.get('option', [])) for c in modes['cases']],
                         [('off', []), ('task_start', ['目标心法']), ('before_entry', ['目标心法'])])
        self.assertEqual([values(c)['mind_method_slot'] for c in interface['option']['目标心法']['cases']], [1, 2])

    @unittest.skipUnless(os.environ.get('NAVIGATION_NATIVE_TESTS') == '1', 'opt-in native memory controller')
    def test_fixed_probes_follow_small_offsets_without_moving_the_click_target(self):
        import numpy as np
        from fixture_pixels import read_png_bgr
        from test_revival_anchor import RevivalAnchorNativeTests
        images = ROOT/'tests/fixtures/navigation'
        game = read_png_bgr(images/'map-a.png')
        bag = read_png_bgr(images/'profile.png')
        arena = read_png_bgr(images/'arena.png')

        def inspect(context, controller, events):
            for dx, dy in ((-3,-3), (3,-3), (0,1), (-3,3), (3,3)):
                def shift(frame):
                    return np.roll(frame, (dy,dx), axis=(0,1))
                entry = context.run_recognition('Nav_OpenProfile', shift(game))
                self.assertTrue(entry.hit, (dx,dy))
                x, y, width, height = entry.box
                self.assertEqual((width,height), (60,70))
                self.assertLessEqual(abs(x-135-dx), 1)
                self.assertLessEqual(abs(y-14-dy), 1)
                frame = shift(bag)
                self.assertTrue(context.run_recognition('Nav_Close_profile', frame).hit)
                self.assertTrue(context.run_recognition('Nav_MindSecondActive', frame).hit)
                self.assertFalse(context.run_recognition('Nav_MindFirstActive', frame).hit)
                self.assertTrue(context.run_recognition('Nav_Close_arena', shift(arena)).hit)
            for name in ('map-a', 'map-b', 'task-map-real', 'daily-expanded'):
                frame = read_png_bgr(images/(name+'.png'))
                hit = context.run_recognition('Nav_Go_map_daily_menu', frame).hit
                self.assertEqual(hit, name != 'daily-expanded', name)
            absent = game.copy()
            absent[7:95,120:210] = 0
            self.assertFalse(context.run_recognition('Nav_OpenProfile', absent).hit)
            self.assertFalse(context.run_recognition('Nav_OpenProfile', bag).hit)
            self.assertEqual(events, [])

        RevivalAnchorNativeTests().run_memory_case(inspect, game)

    @unittest.skipUnless(os.environ.get('NAVIGATION_NATIVE_TESTS') == '1', 'opt-in native memory controller')
    def test_adjacent_tabs_remain_distinct_after_rescaling(self):
        import numpy as np
        from fixture_pixels import read_png_bgr
        from test_revival_anchor import RevivalAnchorNativeTests
        images = ROOT/'tests/fixtures/navigation'
        groups = [('defend-south', 'defend-east', 'defend-north'), ('time-replay-1', 'time-replay-2')]
        def scaled(frame, width):
            cols = np.floor((np.arange(width)+0.5)*frame.shape[1]/width).astype(int)
            return np.ascontiguousarray(frame[:,cols])

        def inspect(context, controller, events):
            for group in groups:
                for selected in group:
                    frame = read_png_bgr(images/(selected+'.png'))
                    for width in (1140, 1147, 1156):
                        sample = scaled(frame, width)
                        hits = [name for name in group if context.run_recognition(
                            'Nav_See_'+name.replace('-', '_'), sample).hit]
                        self.assertEqual(hits, [selected], (selected,width))
            for screen in ('profile', 'arena', 'survival_week'):
                frame = read_png_bgr(images/(screen.replace('_','-')+'.png'))
                for width in (1140, 1156):
                    self.assertTrue(context.run_recognition('Nav_Close_'+screen, scaled(frame,width)).hit,
                                    (screen, width))
            self.assertEqual(events, [])

        RevivalAnchorNativeTests().run_memory_case(inspect, read_png_bgr(images/'defend-south.png'))

    @unittest.skipUnless(os.environ.get('NAVIGATION_NATIVE_TESTS') == '1', 'opt-in native memory controller')
    def test_close_profile_tolerates_resampled_button_edge(self):
        from fixture_pixels import read_png_bgr
        from test_revival_anchor import RevivalAnchorNativeTests
        frame = read_png_bgr(ROOT/'tests/fixtures/navigation/profile.png')
        # BGR samples from the 1148x720 failure frame. Only three of the
        # four original edge pixels are orange after window resampling.
        frame[41:43, 985:987] = [[(0, 72, 185), (0, 83, 224)],
                                [(0, 90, 253), (0, 84, 254)]]
        def inspect(context, controller, events):
            self.assertTrue(context.run_recognition('Nav_MindSecondActive', frame).hit)
            close = context.run_recognition('Nav_Close_profile', frame)
            self.assertTrue(close.hit)
            x, y, w, h = close.box
            self.assertTrue(971 <= x + w/2 <= 1042 and 26 <= y + h/2 <= 96)
            no_button = frame.copy()
            no_button[26:96, 971:1042] = 0
            no_button[39:45, 983:989] = (0, 83, 224)
            self.assertFalse(context.run_recognition('Nav_Close_profile', no_button).hit)
        RevivalAnchorNativeTests().run_memory_case(inspect, frame)

    @unittest.skipUnless(os.environ.get('NAVIGATION_NATIVE_TESTS') == '1', 'opt-in native memory controller')
    def test_backpack_clicks_and_selected_backgrounds(self):
        from fixture_pixels import read_png_bgr
        from test_revival_anchor import RevivalAnchorNativeTests
        from test_bounty_candle import runtime
        from navigation.catalog import task_routine
        from navigation.runtime import Navigator
        images = ROOT/'tests/fixtures/navigation'
        map_frame = read_png_bgr(images/'map-a.png')
        second = read_png_bgr(images/'profile.png')
        # Recorded panel has slot 2 selected. Exchange the two button
        # backgrounds for a synthetic slot-1 state in the same layout.
        first = second.copy()
        first[164:191,452:471] = second[164:191,518:537]
        first[164:191,518:537] = second[164:191,452:471]
        def inspect(context, controller, events):
            for slot, start, selected in ((1, second, first), (2, first, second), (2, second, second)):
                events.clear()
                def capture():
                    count = sum(e[0]=='up' for e in events)
                    return (map_frame, start, selected, map_frame)[min(count, 3)].copy()
                nav = Navigator(context, task_routine(context, dict(navigation=dict(kind='screen'))),
                                capture=capture, check=lambda:None, frame=map_frame)
                self.assertTrue(runtime.switch_mind_method(dict(parameters=dict(mind_method_slot=slot)), nav))
                clicks = [tuple(event[1:]) for event in events if event[0]=='down']
                self.assertEqual(len(clicks), 3, clicks)
                self.assertEqual(clicks[1], (482 if slot==1 else 548, 179))
                self.assertTrue(960<=clicks[2][0]<=1045 and 15<=clicks[2][1]<=100, clicks)
        RevivalAnchorNativeTests().run_memory_case(inspect, map_frame)
