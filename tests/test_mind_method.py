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
