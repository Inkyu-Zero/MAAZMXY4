"""Managed login/round discovery without a window, process restart, or real input."""
from copy import deepcopy
import importlib.util
import json
from pathlib import Path
import sys
from types import ModuleType, SimpleNamespace
import unittest
import tempfile
from contextlib import ExitStack
from uuid import uuid4
from unittest.mock import Mock, patch

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'agent'))
sys.path.insert(0,str(ROOT/'tools'))
from task_catalog import task_catalog
from test_bounty_candle import runtime


def load_login():
    modules={name:ModuleType(name) for name in ('maa','maa.agent','maa.agent.agent_server','maa.custom_action')}
    modules['maa.agent.agent_server'].AgentServer=SimpleNamespace(custom_action=lambda _:lambda cls:cls)
    modules['maa.custom_action'].CustomAction=object
    modules['script_task']=runtime
    spec=importlib.util.spec_from_file_location('isolated_game_login',ROOT/'agent/game_management_login.py')
    module=importlib.util.module_from_spec(spec)
    with patch.dict(sys.modules,modules):spec.loader.exec_module(module)
    return module


login=load_login()


class GameManagementTests(unittest.TestCase):
    def test_all_eleven_recording_tasks_declare_a_single_round_and_actual_counter(self):
        tasks=task_catalog(ROOT,bindings={},overrides={'朱电（琉璃宫）-刷取次数':{'max_hit':37}})
        managed=[t for t in tasks if t['management_profile']]
        self.assertEqual(len(managed),12+66)
        stage=next(t for t in managed if t['name']=='朱电（琉璃宫）')['management_profile']
        self.assertTrue(stage['native_repeat']);self.assertEqual(stage['repeat_limit'],37)
        candle=next(t for t in managed if t['name']=='悬赏（守卫宝烛）')['management_profile']
        self.assertFalse(candle['native_repeat']);self.assertEqual(candle['repeat_limit'],1)
        adventure=next(t for t in tasks if t['entry']=='生存大冒险_入口')
        self.assertEqual(adventure['management_checkpoint_node'],'生存大冒险_初始化')
        self.assertTrue(adventure['management_completion_only'])
        self.assertIsNone(adventure['management_profile'])

    def scenario(self,states,*,frame_size=(1147,720),**params):
        class Context:
            def __init__(self):
                self.index=0;self.actions=[];self.patches=[];self.recognitions=[];self.now=0
                self.tasker=SimpleNamespace(stopping=False,controller=SimpleNamespace(post_screencap=lambda:
                    SimpleNamespace(wait=lambda:SimpleNamespace(succeeded=True,get=lambda:SimpleNamespace(ndim=3,shape=(frame_size[1],frame_size[0],3))))))
            def override_pipeline(self,p):self.patches.append(deepcopy(p));return True
            def run_recognition(self,name,frame):
                self.recognitions.append(name)
                return SimpleNamespace(hit=name.removeprefix('GameManagement_') in states[self.index],box=[361,158,146,30])
            def run_action(self,name,*,box):
                self.actions.append(name);self.index=min(self.index+1,len(states)-1)
                self.slot_box=box
                return SimpleNamespace(success=True)
            def run_task(self,name,overrides):
                self.assert_wrapper=(name=='GameManagement_Invoke' and overrides[name]['action']['type']=='DoNothing')
                self.actions.append(overrides[name]['next'][0]);self.index=min(self.index+1,len(states)-1)
                return SimpleNamespace(status=SimpleNamespace(succeeded=True))
            def sleep(self,seconds):self.now+=seconds
        ctx=Context()
        values=dict(account_name='历史昵称',role_name='角色名',save_slot=1) | params
        return ctx,lambda:login.restore(ctx,values,clock=lambda:ctx.now,sleep=ctx.sleep)

    def test_optional_names_independently_select_checks(self):
        for account in ('   ', '账号'):
            for role in ('', '角色'):
                with self.subTest(account=account,role=role):
                    ctx,run=self.scenario([{'BoxLogin','AccountSelected'}, {'SavePage','Slot8','ChooseRole'},
                                           {'MapReady'}], account_name=account,role_name=role,save_slot=8)
                    run()
                    self.assertEqual('GameManagement_AccountSelected' in ctx.recognitions,bool(account.strip()))
                    self.assertEqual('GameManagement_SelectAccount' in ctx.patches[0],bool(account.strip()))
                    self.assertEqual('GameManagement_ChooseRole' in ctx.patches[0],bool(role))
                    self.assertEqual(ctx.actions,['GameManagement_LoginBox',
                                     'GameManagement_ChooseRole' if role else 'GameManagement_Slot8'])

    def test_near_reference_login_frame_sizes_are_accepted_but_larger_deviations_stop(self):
        for width in (1140,1141,1147,1149,1154):
            with self.subTest(width=width):
                ctx,run=self.scenario([{'MapReady'}],frame_size=(width,720),allow_existing_map=True)
                run()
                self.assertIn('GameManagement_MapReady',ctx.recognitions)
                self.assertEqual(ctx.actions,[])
        for size in ((1139,720),(1155,720),(1147,719),(1147,721)):
            with self.subTest(size=size):
                ctx,run=self.scenario([{'MapReady'}],frame_size=size,allow_existing_map=True)
                with self.assertRaisesRegex(ValueError,rf'盒子画面比例.*{size[0]}×{size[1]}.*还原盒子窗口'):run()
                self.assertEqual(ctx.recognitions,[])
                self.assertEqual(ctx.actions,[])

    def test_full_saved_account_login_is_guarded_and_checks_role_before_map(self):
        ctx,run=self.scenario([{'BoxLogin'},{'BoxLogin','SelectAccount'},{'BoxLogin','AccountSelected'},
                              {'StartGame'},{'SavePage','ChooseRole'},{'MapReady'}])
        run()
        self.assertTrue(ctx.assert_wrapper)
        self.assertEqual(ctx.actions,['GameManagement_'+s for s in ['OpenAccounts','SelectAccount','LoginBox','StartGame','ChooseRole']])

    def test_captcha_wrong_slot_and_unverified_map_never_click(self):
        for state in ({'Blocking','BoxLogin'},{'SavePage'},{'MapReady'}):
            ctx,run=self.scenario([state])
            with self.assertRaises(ValueError):run()
            self.assertEqual(ctx.actions,[])

    def test_explicitly_connecting_selected_map_does_not_relogin(self):
        ctx,run=self.scenario([{'MapReady'}],allow_existing_map=True);run();self.assertEqual(ctx.actions,[])

    def test_loading_wait_crossing_deadline_never_sleeps_negative(self):
        ctx,run=self.scenario([{'Loading'},{'MapReady'}],allow_existing_map=True)
        original_check=login._check
        def check(context):
            original_check(context)
            # A reverse RPC can consume the rest of the sleep interval.
            if ctx.now >= .25:
                ctx.now += .1
                ctx.index=1
        original_sleep=ctx.sleep
        def sleep(seconds):
            self.assertGreaterEqual(seconds,0)
            original_sleep(seconds)
        ctx.sleep=sleep
        with patch.object(login,'_check',side_effect=check):run()
        self.assertEqual(ctx.actions,[])

    def test_selected_role_waits_through_title_transition_without_starting_again(self):
        ctx,run=self.scenario([{'SavePage','ChooseRole'},{'StartGame'},{'MapReady'}])
        def sleep(seconds):
            ctx.now+=seconds
            if ctx.index==1 and ctx.now>=2:ctx.index=2
        ctx.sleep=sleep
        run()
        self.assertEqual(ctx.actions,['GameManagement_ChooseRole'])

    def test_scene_change_between_probe_and_action_is_rechecked(self):
        ctx,run=self.scenario([{'StartGame'},{'SavePage','ChooseRole'},{'MapReady'}])
        original=ctx.run_task
        def dispatch(name,overrides):
            if ctx.index==0:
                ctx.index=1
                return SimpleNamespace(status=SimpleNamespace(succeeded=False))
            return original(name,overrides)
        ctx.run_task=dispatch
        run()
        self.assertEqual(ctx.actions,['GameManagement_ChooseRole'])

    def test_selected_role_wait_is_cancellable_and_times_out_without_relogin(self):
        for cancel in (True,False):
            with self.subTest(cancel=cancel):
                ctx,run=self.scenario([{'SavePage','ChooseRole'},{'StartGame'}])
                def sleep(seconds):
                    ctx.now+=seconds
                    if cancel and ctx.now>=1:ctx.tasker.stopping=True
                ctx.sleep=sleep
                with patch.object(login,'white_frame',return_value=False), self.assertRaises(runtime.Cancelled if cancel else ValueError):run()
                self.assertEqual(ctx.actions,['GameManagement_ChooseRole'])

    def test_failed_role_click_cannot_authorize_an_existing_map(self):
        ctx,run=self.scenario([{'SavePage','ChooseRole'},{'MapReady'}])
        def dispatch(name,*,box):
            ctx.index=1
            return SimpleNamespace(success=False)
        ctx.run_action=dispatch
        with self.assertRaises(ValueError):run()

    def test_slot_click_reuses_verified_frame_before_save_page_disappears(self):
        ctx,run=self.scenario([{'SavePage','ChooseRole'},{'MapReady'}])
        def expired_wrapper(*args):
            ctx.index=1
            return SimpleNamespace(status=SimpleNamespace(succeeded=False))
        ctx.run_task=expired_wrapper
        run()
        self.assertEqual(ctx.actions,['GameManagement_ChooseRole'])
        self.assertEqual(ctx.slot_box,[434,173,1,1])

    def test_repeated_failed_action_remains_bounded(self):
        ctx,run=self.scenario([{'StartGame'}]);calls=[]
        def dispatch(*args):
            calls.append(ctx.now)
            return SimpleNamespace(status=SimpleNamespace(succeeded=False))
        ctx.run_task=dispatch
        with self.assertRaisesRegex(ValueError,'恢复操作未确认'):run()
        self.assertEqual(len(calls),3)
        self.assertTrue(all(b-a>=2 for a,b in zip(calls,calls[1:])))

    def test_stop_and_missing_recognition_never_advance(self):
        ctx,run=self.scenario([{'BoxLogin'}]);ctx.tasker.stopping=True
        with self.assertRaises(runtime.Cancelled):run()
        self.assertEqual(ctx.actions,[])
        ctx,run=self.scenario([set()]);ctx.run_recognition=lambda *_:None
        with self.assertRaisesRegex(ValueError,'缺少恢复节点'):run()

    def test_account_and_role_are_literal_and_eight_slots_stay_in_their_rows(self):
        first=login.login_overrides('name.*','role(1)',1)
        third=login.login_overrides('name.*','role(1)',3)
        roi=lambda p:p['GameManagement_ChooseRole']['recognition']['param']['all_of'][1]['recognition']['param']
        import re
        pattern=roi(first)['expected'][0]
        self.assertRegex('role(1) Lv.72',pattern)
        self.assertIsNone(re.fullmatch(pattern,'role(1)其它 Lv.72'))
        self.assertLess(roi(first)['roi'][1],roi(third)['roi'][1])
        eighth=login.login_overrides('name','role',8)
        self.assertEqual(roi(eighth)['roi'][:2],[655,504])
        with self.assertRaises(ValueError):login.login_overrides('name','role',9)

    def test_scroll_fallback_is_independent_of_game_process_management(self):
        NavigationError = runtime.NavigationError
        recording = dict(path='bound.json', sha256='a'*64)
        state = dict(reference='@task:fixture', recording=recording,
                     parameters=dict(game_management=dict(restart_on_failure=False),
                                     navigation=dict(kind='stage', target_node='target')))
        for management in (None, {}, {'restart_on_failure': False}):
            state['parameters']['game_management'] = management
            navigator=SimpleNamespace(run=Mock(side_effect=[NavigationError('offscreen',reason='unreachable'),'task_destination']))
            with self.subTest(management=management), patch.object(runtime, '_check'), \
                 patch.object(runtime, 'inspect_recording', return_value=recording), \
                 patch.object(runtime, '_navigator', return_value=navigator), \
                 patch.object(runtime, 'wait_stage_ready', return_value=False), \
                 patch.object(runtime, 'restore_stage_view', return_value=True) as restore:
                self.assertEqual(runtime.navigate_round(None, state), 'task_destination')
                restore.assert_called_once_with(None,navigator,'target')

    def test_transient_stage_miss_uses_native_wait_before_any_map_drag(self):
        recording=dict(path='bound.json',sha256='a'*64)
        state=dict(reference='bound',recording=recording,parameters=dict(navigation=dict(kind='stage',target_node='target')))
        nav=SimpleNamespace(run=Mock(side_effect=[runtime.NavigationError('miss',reason='unreachable'),'task_destination']))
        with patch.object(runtime,'_check'),patch.object(runtime,'inspect_recording',return_value=recording), \
             patch.object(runtime,'_navigator',return_value=nav),patch.object(runtime,'wait_stage_ready',return_value=True) as wait, \
             patch.object(runtime,'restore_stage_view') as drag:
            self.assertEqual(runtime.navigate_round(None,state),'task_destination')
            wait.assert_called_once_with(None,nav,'target')
            drag.assert_not_called()

    def test_scroll_does_not_recover_non_stage_or_other_navigation_failures(self):
        recording = dict(path='bound.json', sha256='a'*64)
        for kind, reason in [('bounty', 'unreachable'), ('stage', 'unknown'),
                             ('stage', 'blocked'), ('stage', 'budget')]:
            state = dict(reference='bound', recording=recording,
                         parameters=dict(navigation=dict(kind=kind, target_node='target')))
            nav = SimpleNamespace(run=lambda: (_ for _ in ()).throw(runtime.NavigationError('stopped', reason=reason)))
            with self.subTest(kind=kind, reason=reason), patch.object(runtime, '_check'), \
                 patch.object(runtime, 'inspect_recording', return_value=recording), \
                 patch.object(runtime, '_navigator', return_value=nav), patch.object(runtime, 'restore_stage_view') as restore:
                with self.assertRaises(runtime.NavigationError): runtime.navigate_round(None, state)
                restore.assert_not_called()

    def test_release_collection_contains_management_and_no_test_frames(self):
        spec = importlib.util.spec_from_file_location('managed_package', ROOT/'tools/build_release.py')
        builder = importlib.util.module_from_spec(spec); spec.loader.exec_module(builder)
        files = {relative for _, relative in builder.collect(str(ROOT))}
        expected = {'agent/game_management_login.py', 'agent/navigation/stage_view.py',
                    'agent/data/navigation/game-management.json', 'agent/data/navigation/stage-scroll.json',
                    'resource/base/pipeline/game_management.json', 'resource/base/pipeline/game_management_scroll.json',
                    'resource/base/pipeline/bounty_common.json'}
        self.assertTrue(expected <= files, expected-files)
        self.assertFalse(any('tests/' in path or 'fixtures/' in path for path in files))
        data = json.loads((ROOT/'agent/data/navigation/stage-scroll.json').read_text(encoding='utf8'))
        self.assertTrue(all('resource/base/image/'+asset['path'] in files for asset in data['assets']))


class AdventureBoundaryTests(unittest.TestCase):
    def setUp(self):
        self.scope=ExitStack();self.addCleanup(self.scope.close)
        directory=Path(self.scope.enter_context(tempfile.TemporaryDirectory())).resolve()
        self.scope.enter_context(patch.object(runtime,'ROOT',directory))
        self.scope.enter_context(patch.object(runtime,'STATUS_DIRECTORY',directory/'debug/task-runs'))
        modules={name:ModuleType(name) for name in ('maa','maa.agent','maa.agent.agent_server','maa.custom_action','maa.context','maa.custom_recognition')}
        decorator=lambda _:lambda cls:cls
        modules['maa.agent.agent_server'].AgentServer=SimpleNamespace(custom_action=decorator,custom_recognition=decorator)
        modules['maa.custom_action'].CustomAction=object
        modules['maa.custom_recognition'].CustomRecognition=object
        modules['maa.context'].Context=object
        modules['script_task']=runtime
        self.scope.enter_context(patch.dict(sys.modules,modules))
        spec=importlib.util.spec_from_file_location('isolated_managed_adventure',ROOT/'agent/adventure.py')
        self.adventure=importlib.util.module_from_spec(spec);spec.loader.exec_module(self.adventure)
        self.adventure._log=lambda *_:None;self.adventure._panel=lambda *_:None;self.adventure._hook=None
        run=str(uuid4());self.path=directory/'debug/task-runs'/(run+'.json')
        params=dict(management_checkpoint=dict(run_id=run,instance_id='test',status_path=str(self.path)))
        self.assertTrue(self.adventure.AdventureInit().run(None,SimpleNamespace(custom_action_param=json.dumps(params))))

    def test_rl_takeover_uses_instance_settings_and_resets_to_dp_without_them(self):
        module = self.adventure
        self.assertIsNone(module.STATE.policy)
        options = {'strategy': 'rl', 'management_checkpoint': {
            'instance_id': 'test', 'run_id': self.path.stem, 'status_path': str(self.path)}}
        node = {'action': {'param': {'custom_action_param': json.dumps(options)}}}
        context = Mock()
        context.get_node_data.return_value = node
        with patch.object(module, '_question_from_progress', return_value=4), \
                patch.object(module.logic, 'choose', side_effect=AssertionError('不能改用 DP')), \
                patch.object(module.logic, 'save_exact_cache', side_effect=AssertionError('不应写 DP 表')):
            self.assertTrue(module.AdventureTakeover().run(context, SimpleNamespace(image=None)))
            events = module._events()
            for name, number in [('四头虫',4), ('四头虫',4), ('老者打坐',5), ('幻境阁',6)]:
                self.assertEqual(module._event_question(events, name), number)
                self.assertEqual(module._select_answer(events, name,
                    module.logic.CHARACTERS['小唐'], number).plan, 'rl')
            module._log_result(context, '冒险成功', '冒险成功')
            self.assertEqual(json.loads(self.path.read_bytes())['reason'], 'adventure_finished')
        self.assertTrue(module.AdventureInit().run(None, SimpleNamespace(custom_action_param='{}')))
        self.assertIsNone(module.STATE.policy)
        self.assertIsNone(module.STATE.management_checkpoint)
        self.assertEqual(module.STATE.stage_seen, {})

    def test_adventure_late_takeover_is_eligible_for_existing_result_node(self):
        a = self.adventure
        # A resumed user completes only six questions in this process.
        a.STATE.start_question = 4
        a.STATE.question = 10
        a.STATE.stage_seen = {3: ["登山黑影", "老者打坐"], 4: ["螺旋地狱", "幻境阁", "哮天犬"], 5: ["火之祖巫"]}
        with patch.object(a, "_ocr_detail", return_value=object()) as ocr, \
                patch.object(a, "_texts_and_boxes", return_value=[("获得 81 积分", [1,2,3,4])]), \
                patch.object(a, "CustomRecognition", SimpleNamespace(AnalyzeResult=lambda **kwargs: kwargs)):
            result = a.AdventureResult().analyze(None, SimpleNamespace(image=object(), custom_recognition_param='{"phase":"check"}'))
        self.assertIsNotNone(result)
        ocr.assert_called_once()
        self.assertEqual(json.loads(self.path.read_bytes())["reason"], "adventure_finished")

    def test_actor_missing_stops_at_entry_without_touching_the_game(self):
        module = self.adventure
        context = Mock()
        context.get_node_data.return_value = {'action': {'param': {'custom_action_param': {'strategy':'rl'}}}}
        with patch('adventure_policy.load_policy', side_effect=FileNotFoundError()) as load:
            self.assertFalse(module.AdventureEntryRoute().run(context, SimpleNamespace(custom_action_param='{}')))
            load.assert_called_once()
            self.assertFalse(context.tasker.controller.mock_calls)

    def test_same_question_after_ignored_click_does_not_apply_gains_twice(self):
        a = self.adventure
        a._start_adventure({'strategy':'rl'})
        for name, value in {'_locate_options': [[1,2,3,4]]*4, '_locate_question': None,
                            '_ocr':'一段题干', '_is_result_panel':False, '_read_attrs':{},
                            '_read_options':['甲','乙','丙','丁'], '_looks_like_question':True,
                            '_match_event':'冒险前没好武器', '_read_character':'玉兔'}.items():
            self.scope.enter_context(patch.object(a, name, return_value=value))
        callback = a.AdventureRead()
        with patch.object(callback, '_click_answer', side_effect=lambda ctx, boxes, detail: detail), \
                patch.object(a, '_select_answer', wraps=a._select_answer) as choose:
            arg = SimpleNamespace(image=None)
            detail = callback._analyze(None, arg)
            self.assertEqual(detail['option'], 2)
            after = dict(a.STATE.attrs)
            self.assertIsNone(callback._analyze(None, arg))
            a.STATE.repeat_count = a._REPEAT_LIMIT
            self.assertEqual(callback._analyze(None, arg), detail)
            self.assertEqual(a.STATE.attrs, after)
            self.assertEqual(a.STATE.total_score(), 6)
            choose.assert_called_once()

    def test_continue_on_card_reads_existing_progress_and_uses_only_later_scores(self):
        import numpy as np
        a = self.adventure
        a._start_adventure({'strategy': 'rl'})
        frame = np.zeros((720, 1147, 3), dtype=np.uint8)
        for x in (355, 427, 498, 570):
            frame[142:159, x-8:x+9] = [20, 190, 245]
        for method, value in {'_locate_options': [[1,2,3,4]]*4, '_locate_question': None,
                              '_ocr':'你会选择哪一个', '_is_result_panel':False,
                              '_read_attrs':dict(a.logic.CHARACTERS['小玉']),
                              '_read_options':['甲','乙','丙','丁'], '_match_event':'四头虫',
                              '_read_character':'玉兔'}.items():
            self.scope.enter_context(patch.object(a, method, return_value=value))
        callback = a.AdventureRead()
        with patch.object(callback, '_click_answer', side_effect=lambda ctx, boxes, detail: detail):
            detail = callback._analyze(None, SimpleNamespace(image=frame))
        self.assertEqual((detail['question'], detail['option'], detail['total']), (5, 4, 9))
        self.assertIn("接管后累计 9 分", detail["brief"])
        with patch.object(a, "_panel") as panel:
            a._log_result(None, '冒险成功 获得81积分', '冒险成功')
            self.assertIn("接管后预计 9 分", panel.call_args.args[0])

    def test_end_button_alone_does_not_count_as_an_adventure_result(self):
        a = self.adventure
        self.assertEqual(a._result_mark('结束冒险'), '')
        self.assertTrue(a._result_mark('结束冒险 获得 77 积分'))
        a.STATE.result_clicked = True
        with patch.object(a, "_ocr_detail", return_value=object()), \
                patch.object(a, "_texts_and_boxes", return_value=[("结束冒险", [1,2,3,4])]):
            self.assertIsNone(a.AdventureResult().analyze(None, SimpleNamespace(image=None)))
        self.assertEqual(json.loads(self.path.read_bytes())["status"], "running")

    def test_only_recognized_adventure_result_confirms_the_boundary(self):
        self.assertEqual(json.loads(self.path.read_text(encoding='utf8'))['status'],'running')
        self.adventure._log_result(None,'冒险成功 获得75积分','冒险成功')
        state=json.loads(self.path.read_text(encoding='utf8'))
        self.assertEqual((state['status'],state['reason']),('success','adventure_finished'))

    def test_stalled_adventure_reports_fatal_and_never_continues_ocr_or_input(self):
        self.adventure.STATE.last_progress_ts=1
        with patch.object(self.adventure.time,'monotonic',return_value=200), \
             patch.object(self.adventure,'_locate_options',side_effect=AssertionError('Must stop before reading/clicking')):
            self.assertIsNone(self.adventure.AdventureRead()._analyze(None,SimpleNamespace(image=None)))
        self.assertIsNone(self.adventure.AdventureRead()._analyze(None,SimpleNamespace(image=None)))
        state=json.loads(self.path.read_text(encoding='utf8'))
        self.assertEqual((state['status'],state['reason']),('fatal','adventure_stalled'))
        self.adventure.STATE.question = 10
        with patch.object(self.adventure, "_ocr_detail") as ocr:
            self.assertIsNone(self.adventure.AdventureResult().analyze(None, SimpleNamespace(image=object())))
            ocr.assert_not_called()

    def test_result_panel_recognized_even_without_nine_recorded_questions(self):
        # 12-14 00:48 局第 8、9 题识别失败只记了 8 题：旧实现的「done<9 不跑
        # OCR」闸门让结算页的「冒险成功」从未被读到，继续冒险模板反而在
        # 结算页「领取奖励」按钮上误命中。这里确保结算页始终会被识别。
        self.adventure.CustomRecognition=SimpleNamespace(AnalyzeResult=lambda **kw:SimpleNamespace(**kw))
        self.adventure.STATE.stage_seen={0:['危险任务','远洋大船','雪莲幼苗','彪悍虎精',
                                             '登山黑影','烤机外挂','琉璃宫','水之祖巫']}
        class Context:
            def run_recognition(self,node,image):
                return SimpleNamespace(filtered_results=[
                    SimpleNamespace(text='冒险成功',box=[500,96,160,60]),
                    SimpleNamespace(text='获得52积分',box=[600,430,200,40]),
                ])
        hit=self.adventure.AdventureResult().analyze(
            Context(),SimpleNamespace(image=None,custom_recognition_param='{"phase":"check"}'))
        self.assertIsNotNone(hit, '结算页有「冒险成功」时必须命中，不能被已记录题数挡住')
        self.assertEqual(hit.detail['mark'],'冒险成功')
        state=json.loads(self.path.read_text(encoding='utf8'))
        self.assertEqual((state['status'],state['reason']),('success','adventure_finished'))

    def test_answer_question_page_is_not_mistaken_for_result_panel(self):
        # 答题页只有题干和选项，不能触发结算收尾，否则第一题就会被提前结束。
        self.adventure.CustomRecognition=SimpleNamespace(AnalyzeResult=lambda **kw:SimpleNamespace(**kw))
        self.adventure.STATE.stage_seen={0:['危险任务']}
        class Context:
            def run_recognition(self,node,image):
                return SimpleNamespace(filtered_results=[
                    SimpleNamespace(text='在阻止通天教主释放十二祖巫过程中',box=[320,240,600,40]),
                    SimpleNamespace(text='乘船去湖中心一探究竟',box=[340,380,500,40]),
                ])
        self.assertIsNone(self.adventure.AdventureResult().analyze(
            Context(),SimpleNamespace(image=None,custom_recognition_param='{"phase":"check"}')))


if __name__=='__main__':unittest.main()
