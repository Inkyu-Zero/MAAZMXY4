"""The native resource owns one similarity threshold, including inline probes."""
import json
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]


def recognizers(value):
    if isinstance(value, dict):
        if value.get('type') == 'TemplateMatch' or value.get('recognition') == 'TemplateMatch':
            yield value.get('param', value)
        for child in value.values():
            yield from recognizers(child)
    elif isinstance(value, list):
        for child in value:
            yield from recognizers(child)


class RecognitionDefaultsTests(unittest.TestCase):
    def test_native_default_and_calibrated_template_thresholds(self):
        resource = ROOT/'assets/resource/base'
        default = json.loads((resource/'default_pipeline.json').read_text(encoding='utf8'))
        self.assertNotIn('TemplateMatch', default)
        files = list((resource/'pipeline').glob('*.json')) + [ROOT/'tools'/name for name in
                 ('navigation_library.json','script_task_profiles.json','bounty_task_template.json')]
        revive_layouts = [[f'navigation/outcomes/revive-layout-{player}-{state}.png'
                           for state in ('up', 'over', 'down')] for player in ('p1', 'p2')]
        standard = difference = 0
        for path in files:
            for params in recognizers(json.loads(path.read_text(encoding='utf8'))):
                if params.get('method', 5) == 1:
                    difference += 1
                    self.assertIn(params['threshold'], (.03, .045), path)
                else:
                    standard += 1
                    template = params.get('template')
                    threshold = params.get('threshold')
                    if template in revive_layouts:
                        self.assertEqual(threshold, .90, path)
                    elif isinstance(template, str) and template.startswith('navigation/scroll/town6-') and path.name == 'navigation.json':
                        self.assertEqual(threshold, .90 if template.endswith('24.png') else .83)
                    elif isinstance(template, list) and 'navigation/templates/daily-expanded/top-collapse.png' in template:
                        self.assertIn('navigation/templates/map-b/top-collapse.png', template)
                        self.assertEqual(threshold, .75)
                    elif template == 'navigation/settings/continue.png':
                        self.assertEqual(threshold, .80)
                    elif threshold is not None:
                        self.assertGreater(threshold, 0, path)
                        self.assertLessEqual(threshold, 1, path)
        self.assertGreater(standard, 100)
        self.assertGreater(difference, 0)

    def test_every_task_entry_uses_a_100ms_press_with_release_dwell(self):
        nodes = {}
        for path in (ROOT/'assets/resource/base/pipeline').glob('*.json'):
            nodes.update(json.loads(path.read_text(encoding='utf8')))
        checked = 0
        for node in nodes.values():
            action = node.get('action', {})
            if not isinstance(action, dict):
                continue
            params = action.get('param', {}).get('custom_action_param', {})
            if not isinstance(params, dict) or not params.get('round_flow'):
                continue
            target = nodes[params['navigation']['target_node']]
            self.assertEqual(target['action']['type'], 'LongPress')
            self.assertEqual(target['action']['param']['duration'], 100)
            self.assertEqual(target['pre_delay'], 0)
            self.assertEqual(target['post_delay'], 2000 if params['navigation']['kind']=='bounty' else 1000)
            checked += 1
        self.assertEqual(checked, 12+65)
