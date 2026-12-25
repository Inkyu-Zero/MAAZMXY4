"""Complete, add-only stage inventory and shared lifecycle/resource contracts."""
from copy import deepcopy
import hashlib
import json
from pathlib import Path
import sys
import unittest

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'agent'))
sys.path.insert(0,str(ROOT/'tools'))
from mainline_tasks import names, LEGACY_STAGES, target_recognition
from task_catalog import task_catalog, task_key


def read(relative):return json.loads((ROOT/relative).read_text(encoding='utf-8'))


class MainlineTasksTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.stages=read('agent/data/navigation/mainline-stages.json')['stages']
        cls.scenes=read('agent/data/navigation/mainline-scenes.json')['stages']
        cls.interface=read('assets/interface.json')
        cls.nodes=read('assets/resource/base/pipeline/mainline.json')

    def assert_stage_recognition(self, actual, stage):
        # The percentage source rounds to 0.1% of the 1147 x 720 reference.
        # Compare every template and parameter, allowing only that quantization.
        expected = deepcopy(stage['recognition'])
        observed = deepcopy(actual)
        def compare_rois(left, right):
            if isinstance(left, dict) and isinstance(right, dict):
                if 'roi' in left:
                    source_roi = left.pop('roi')
                    runtime_roi = right.pop('roi')
                    self.assertEqual(len(source_roi), len(runtime_roi))
                    for source, runtime in zip(source_roi, runtime_roi):
                        self.assertLessEqual(abs(source - runtime), 1, stage['id'])
                for key in left.keys() & right.keys():
                    compare_rois(left[key], right[key])
            elif isinstance(left, list) and isinstance(right, list):
                for a, b in zip(left, right):
                    compare_rois(a, b)
        compare_rois(expected, observed)
        self.assertEqual(expected, observed)

    def test_all_six_maps_have_exact_complete_add_only_inventory(self):
        self.assertEqual([s['id'] for s in self.stages],list(range(1,67)))
        self.assertEqual([sum(s['town']==f'town{i}' for s in self.stages) for i in range(1,7)],[16,13,10,7,16,4])
        tasks=[t for t in self.interface['task'] if t['entry'].startswith('Mainline_')]
        self.assertEqual(len(tasks),66)
        for stage,task in zip(self.stages,tasks):
            self.assertEqual(task['entry'],names(stage)['entry'])
            self.assertIs(task['default_add'],False)
            self.assertEqual(task['group'],[stage['province']])
            self.assertEqual(task['option'],['挂机模式','盒子与脚本倍速','刷取次数','战斗录制内容','失败自动重试','战前心法'])
        for task in self.interface['task']:
            if task['name'] in LEGACY_STAGES:
                stage=next(s for s in self.stages if s['id']==LEGACY_STAGES[task['name']])
                self.assertEqual(task['group'],[stage['province']])
                profile=read('tools/script_task_profiles.json')[task['name']]
                node=read('assets/resource/base/pipeline/'+task['name']+'.json')[profile['target_node']]
                expected = target_recognition(stage)
                actual = deepcopy(node['recognition'])
                icon = actual['param']['all_of'][0]
                self.assert_stage_recognition(icon['recognition'], stage)
                icon['recognition'] = stage['recognition']
                self.assertEqual(actual, expected)
                self.assertEqual(task['entry'],profile['entry'])

    def test_each_stage_reuses_one_round_and_stable_independent_binding(self):
        catalog={task['entry']:task for task in task_catalog(ROOT,bindings={})}
        self.assertEqual(len(self.nodes),66*4)
        for stage in self.stages:
            spec=names(stage);task=catalog[spec['entry']]
            self.assertEqual(task['id'],task_key(spec['name'],spec['entry']))
            self.assertIsNone(task['binding'])
            self.assertEqual(task['playback_nodes'],[spec['play']])
            profile=task['management_profile'];params=profile['parameters']
            self.assertEqual(params['file'],'@task:'+task['id'])
            self.assertEqual(params['navigation']['kind'],'stage')
            self.assertEqual(params['round_flow']['scene_node'],'Nav_InStage')
            self.assertEqual(params['round_flow']['repeat_node'],spec['repeat'])
            self.assertEqual(self.interface['option']['刷取次数']['pipeline_override'][spec['repeat']],{'max_hit':'{刷取次数}'})

    def test_clicks_match_current_icon_with_province_normal_and_modal_guards(self):
        routines=read('agent/data/navigation/routines.json')
        for stage in self.stages:
            target=names(stage)['target'];node=self.nodes[target]
            parts=node['recognition']['param']['all_of']
            self.assert_stage_recognition(parts[0]['recognition'], stage)
            expected = ['Nav_Province_'+stage['town']]
            if stage['town'] not in ('town1', 'town2'):
                expected.append('GameManagement_NormalMap')
            self.assertEqual(parts[1:], [*expected, 'Nav_ClearMap'])
            self.assertEqual(node['recognition']['param']['box_index'],0)
            self.assertEqual(node['action'],{'type':'LongPress','param':{'duration':100}})
            self.assertEqual(node['pre_delay'],0)
            self.assertEqual(routines['stages'][target],stage['town'])
            self.assertLess(stage['roi'][2]*stage['roi'][3]/(1147*720),0.05)

    def test_archived_scene_assets_keep_provenance_but_are_not_entry_guards(self):
        self.assertEqual([s['id'] for s in self.scenes],list(range(1,63)))
        for scene in self.scenes:
            self.assertFalse(scene['source']['missing_layers'])
            self.assertEqual(len(scene['checks']),2)
            for check in scene['checks']:
                self.assertLess(check['roi'][2]*check['roi'][3]/(1147*720),0.08)
                self.assertEqual(hashlib.sha256((ROOT/'assets/resource/base/image'/check['template']).read_bytes()).hexdigest(),check['sha256'])
        for stage in self.stages:
            for variant in stage['variants']:
                self.assertEqual(hashlib.sha256((ROOT/'assets/resource/base/image'/variant['template']).read_bytes()).hexdigest(),variant['sha256'])

    def test_blood_sea_reuses_bounded_endpoint_gestures_only(self):
        scroll={item['target']:item for item in read('agent/data/navigation/stage-scroll.json')['maps']}
        for stage in self.stages:
            target=names(stage)['target']
            if stage['town']=='town6':
                recipe=scroll[target]
                self.assertEqual((recipe['axis'],recipe['end_y'],recipe['max_steps']),('y',20,12))
                if stage['id']==66:
                    self.assertEqual(recipe.get('reverse_end_y'),700)
                else:
                    self.assertNotIn('reverse_end_y',recipe)
                self.assertEqual(stage['offset_y'],2124)
                continue
            if stage['town']!='town5':self.assertNotIn(target,scroll);continue
            recipe=scroll[target];left=stage['endpoint']=='left'
            self.assertEqual(recipe['max_steps'],2)
            self.assertEqual(recipe['end_x'],1000 if left else 20)
            self.assertEqual(recipe['drag_node'],'GameManagement_town5_DragBack' if left else 'GameManagement_town5_Drag')

    def test_moyin_full_landmarks_in_bottom_and_return_views(self):
        # 1147 x 720 client. TemplateMatch needs the entire patch in its ROI.
        terrain=read('assets/resource/base/pipeline/game_management_scroll.json')['GameManagement_town6_Terrain']
        param=terrain['recognition']['param']
        self.assertIn('navigation/scroll/town6-25.png',param['template'])
        self.assertGreaterEqual(param['threshold'],0.83)
        stage=next(s for s in self.stages if s['id']==66)
        for roi,box in [(param['roi'],(750,313,92,79)),(stage['roi'],(633,439,100,33))]:
            x,y,w,h=roi
            left,top,width,height=box
            self.assertTrue(x<=left and left+width<=x+w and y<=top and top+height<=y+h)
        self.assertGreaterEqual(stage['roi'][1],255)

    def test_moyin_target_window_keeps_the_icon_in_the_middle_band(self):
        stage=next(s for s in self.stages if s['id']==66)
        roi=stage['roi']
        self.assertEqual(roi,[631,255,136,300])
        self.assertEqual(stage['recognition']['param']['roi'],roi)
        # 从底部回拖（约 offset 2366）后图标 f1/f3 预计出现在 y≈336；
        # 从顶部第 5 次手势（约 offset 2216）出现在 y≈486，都须在窗口内。
        for top in (336,486):
            for variant in stage['variants']:
                height=variant['box'][3]
                self.assertGreaterEqual(top,roi[1])
                self.assertLessEqual(top+height,roi[1]+roi[3])
                center_x=variant['box'][0]+variant['box'][2]//2
                self.assertTrue(roi[0] <= center_x <= roi[0]+roi[2])


if __name__=='__main__':unittest.main()
