"""Ordinary South/East Province entry must not depend on a nonexistent toggle."""
import hashlib
import json
import os
from pathlib import Path
import sys
import unittest

ROOT=Path(__file__).resolve().parents[1]
FIXTURES=ROOT/'tests/fixtures/navigation/plain-map'


class PlainMapTests(unittest.TestCase):
    @unittest.skipUnless(os.environ.get('NAVIGATION_NATIVE_TESTS')=='1','opt-in memory-only recognition')
    def test_cloud_on_northern_map_does_not_identify_town6(self):
        import numpy as np
        from test_revival_anchor import RevivalAnchorNativeTests
        from fixture_pixels import read_png_bgr
        folder=FIXTURES.parent/'regressions'
        case=json.loads((folder/'town3-cloud.json').read_bytes())
        self.assertEqual(hashlib.sha256((folder/'town3-cloud.png').read_bytes()).hexdigest(),case['sha256'])
        width,height=case['frame_size']
        frame=np.zeros((height,width,3),dtype=np.uint8)
        x,y,w,h=case['roi']
        frame[y:y+h,x:x+w]=read_png_bgr(folder/'town3-cloud.png')
        def inspect(context,controller,events):
            self.assertFalse(context.run_recognition('Nav_Province_town6',frame).hit)
            actual=frame.copy()
            actual[y:y+h,x:x+w]=read_png_bgr(ROOT/'assets/resource/base/image/navigation/scroll/town6-24.png')
            self.assertTrue(context.run_recognition('Nav_Province_town6',actual).hit)
            self.assertEqual(events,[])
        RevivalAnchorNativeTests().run_memory_case(inspect,frame)

    def test_mode_requirement_is_scoped_to_provinces_with_the_switch(self):
        nodes=json.loads((ROOT/'assets/resource/base/pipeline/mainline.json').read_text(encoding='utf8'))
        stages=json.loads((ROOT/'agent/data/navigation/mainline-stages.json').read_text(encoding='utf8'))['stages']
        for stage in stages:
            checks=nodes[f'Mainline_{stage["id"]:03d}_Target']['recognition']['param']['all_of']
            self.assertEqual('GameManagement_NormalMap' in checks,stage['town'] not in ('town1','town2'))

    def test_fixture_provenance_and_privacy_masks(self):
        for case in json.loads((FIXTURES/'cases.json').read_text(encoding='utf8'))['cases']:
            self.assertEqual(len(case['source_sha256']),64)
            self.assertTrue(case['redactions'])
            self.assertEqual(hashlib.sha256((FIXTURES/case['file']).read_bytes()).hexdigest(),case['sha256'])

    @unittest.skipUnless(os.environ.get('NAVIGATION_NATIVE_TESTS')=='1','opt-in memory-only recognition')
    def test_real_map_without_toggle_still_identifies_requested_entry(self):
        sys.path.insert(0,str(ROOT/'tests'))
        from test_revival_anchor import RevivalAnchorNativeTests
        from fixture_pixels import read_png_bgr
        cases=json.loads((FIXTURES/'cases.json').read_text(encoding='utf8'))['cases']
        def inspect(context,controller,events):
            for case in cases:
                frame=read_png_bgr(FIXTURES/case['file'])
                self.assertFalse(context.run_recognition('GameManagement_NormalMap',frame).hit)
                self.assertTrue(context.run_recognition(case['entry'],frame).hit,case['file'])
            self.assertEqual(events,[])
        RevivalAnchorNativeTests().run_memory_case(inspect,read_png_bgr(FIXTURES/cases[0]['file']))


if __name__=='__main__':unittest.main()
