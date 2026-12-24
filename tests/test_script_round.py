"""Shared round behavior: one observation per transition, real state/retry policy."""
from copy import deepcopy
from contextlib import redirect_stdout, contextmanager
import io
import json
from pathlib import Path
import sys
import tempfile
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import patch
from uuid import uuid4
from test_bounty_candle import load_runtime, Context, Frame, ROOT
from task_catalog import task_catalog
from navigation.runtime import Navigator

runtime=load_runtime()

class RoundTests(unittest.TestCase):
    def run_round(self, task, *, results=('map',), mode='recorded_return', retry=False, afk=False,
                  restart=False, entry_scene='stage', return_after=1, cancel=False, changed=False,
                  observed_failure=False, observed_success=False, observed_unknown_dialog=False, box_speed=1, speed_proof=None,
                  existing_entry_duration=None, guard_failure=None, settings_delay=0,
                  mind_mode='off', mind_slot=1, ignored_switches=0, close_visible=True, native_hit=1, managed_continuation=False,
                  bag_visible=True):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp);library=root/'recordings';library.mkdir()
            recording=library/'test.json'
            data=dict(version=1,name='fixture',base=[1148,720],duration_ms=2,
                      actions=[dict(t=0,op='keydown',key=65),dict(t=1,op='keyup',key=65)])
            recording.write_text(json.dumps(data),encoding='utf8')
            context=Context();context.scene='map';context.inputs=[];context.captures=[];context.recognitions=[]
            context.entry_durations=[]
            context.tasker.controller.cached_image=Frame()
            context.play_count=0;context.return_count=0;clock=[0.0]
            profile=task['management_profile'];params=deepcopy(profile['parameters'])
            params['skip_task_start_mind']=managed_continuation
            context.get_hit_count=lambda name:native_hit
            context.active_mind=None
            params.update(file=str(recording),exit_mode=mode,run_id=str(uuid4()),game_management=dict(restart_on_failure=restart))
            play=params['playback_node'];target=params['navigation']['target_node'];scene=params['round_flow']['scene_node']
            arena = params['navigation']['kind'] == 'arena'
            if arena: context.scene = 'arena'
            if existing_entry_duration is not None:
                context.nodes[target]['action']['param']['duration']=existing_entry_duration
            context.nodes[play]['action']['param']['custom_action_param']['file']=str(recording)
            context.nodes['脚本任务设置']['action']['param']['custom_action_param'].update(exit_mode=mode,afk_mode=afk,
                mind_method_mode=mind_mode,mind_method_slot=mind_slot,
                failure_retry=dict(enabled=retry,max_retries=1),box_speed=box_speed,box_speed_proof=speed_proof)
            def capture():
                if context.scene=='stage' and getattr(context,'settings_at',float('inf'))<=clock[0]:
                    context.scene='settings'
                    del context.settings_at
                context.captures.append((context.scene,len(context.inputs)))
                return Frame()
            def recognition(name,frame):
                context.recognitions.append((context.scene,name))
                possible={'map':{'Nav_ClearMap','Nav_TaskMap','Nav_OpenProfile'},'quest':{'Nav_QuestPanel','Nav_SelectBountyTab'},
                    'profile':{'Nav_See_profile','Nav_SelectMindFirst','Nav_SelectMindSecond','Nav_Close_profile',context.active_mind},
                    'arena':{'Nav_See_arena',target,'Nav_TaskTarget'},
                    'accepted':{'Nav_AcceptedBounties','Nav_ChooseBounty'},'detail':{target,'Nav_TaskTarget'},
                    'stage':{scene,play,'Bounty_OpenSettings'},'settings':{'Nav_SettingsMenu','Nav_SettingsReturn','Bounty_StageSettings'},
                    'paused':{'Bounty_StagePause','Bounty_ResumeStage'},
                    'failed':{'Result_Failed','Result_FailedClear','Result_FailedReturn'},
                    'succeeded':{'Result_Succeeded','Result_SucceededReturn'},'unknown':set()}
                if not bag_visible:
                    possible['map'].discard('Nav_OpenProfile')
                if not close_visible:
                    possible['profile'].discard('Nav_Close_profile')
                if context.scene=='map':
                    possible['map'].add('Nav_OpenQuest')
                    if params['navigation']['kind']=='stage':possible['map'].update([target,'Nav_TaskTarget'])
                return SimpleNamespace(hit=name in possible[context.scene],box=[100,100,30,20])
            def action(name,*,box):
                context.inputs.append(name)
                if name==target:
                    context.entry_durations.append(context.nodes[target]['action']['param']['duration'])
                    context.scene=entry_scene
                elif name=='Nav_OpenQuest':context.scene='quest'
                elif name=='Nav_OpenProfile':context.scene='profile'
                elif name=='Nav_Close_profile':context.scene='map'
                elif name in ('Nav_SelectMindFirst','Nav_SelectMindSecond'):
                    if context.inputs.count(name)>ignored_switches:
                        context.active_mind=name.replace('Nav_SelectMind','Nav_Mind')+'Active'
                elif name=='Nav_SelectBountyTab':context.scene='accepted'
                elif name=='Nav_ChooseBounty':context.scene='detail'
                elif name=='Bounty_ResumeStage':context.scene='stage'
                elif name=='Bounty_OpenSettings':
                    context.settings_box=box
                    context.settings_at=clock[0]+settings_delay
                elif name=='Result_FailedReturn':
                    context.return_count+=1
                    if cancel:context.tasker.stopping=True
                    if changed:recording.write_text('{}',encoding='utf8')
                    if context.return_count>=return_after:context.scene='arena' if arena else 'map'
                elif name in ('Nav_SettingsReturn','Result_SucceededReturn'):context.scene='arena' if arena else 'map'
                else:raise AssertionError(name)
                return SimpleNamespace(success=True)
            context.run_recognition=recognition;context.run_action=action
            def navigator(ctx,state,*,targets=None,frame=None):
                routine=runtime.task_routine(ctx,state['parameters'],targets=targets)
                return Navigator(ctx,routine,capture=capture,frame=frame,check=lambda:runtime._check(ctx),
                    clock=lambda:clock[0],wait=lambda delay:clock.__setitem__(0,clock[0]+delay))
            player=ModuleType('battle_player')
            class Player:
                def run_managed(self,ctx,argv):
                    context.inputs.append('play');context.play_count+=1
                    if guard_failure in ('playback','playback-cancel'):
                        from background_mouse_guard import MouseGuardError
                        if guard_failure=='playback-cancel':context.tasker.stopping=True
                        raise MouseGuardError('后台鼠标保护清理未确认（Windows 1460）')
                    context.scene=results[min(context.play_count-1,len(results)-1)]
                    if observed_failure and context.play_count==1:
                        context.nodes[play]['next']=[dict(name='Result_Failed')]
                    elif observed_success:
                        context.nodes[play]['next']=[dict(name='Result_Succeeded')]
                    elif observed_unknown_dialog:
                        context.nodes[play]['next']=[dict(name='Result_MonitorUnrecognizedDialog')]
                    else:context.nodes[play]['next']=[dict(name='Round_PlayDone')]
                    return True
            player.BattlePlay=Player
            @contextmanager
            def guard(_):
                yield
                if guard_failure=='navigation':
                    from background_mouse_guard import MouseGuardError
                    raise MouseGuardError('后台鼠标保护清理未确认（Windows 1460）')
            with patch.multiple(runtime,ROOT=root,RECORDINGS=library,STATUS_DIRECTORY=root/'debug/task-runs'), \
                    patch('navigation.runtime.hold_background_mouse',guard), \
                    patch.object(runtime,'_navigator',side_effect=navigator), \
                    patch.dict(Navigator._modal_state.__globals__,modal_present=lambda *_:False), \
                    patch.dict(sys.modules,{'battle_player':player}),redirect_stdout(io.StringIO()):
                result=runtime.ScriptTaskState().run(context,SimpleNamespace(custom_action_param=params,node_name=profile['entry'],task_detail=SimpleNamespace(task_id=10)))
            status=json.loads((root/'debug/task-runs'/(params['run_id']+'.json')).read_text(encoding='utf8'))
            return result,status,context

    def tasks(self):
        return [t for t in task_catalog(ROOT,bindings={}) if t['management_profile'] and t['entry'] != 'Arena']

    def test_feedback_cannot_forward_free_text_or_uncorrelated_messages(self):
        output = io.StringIO()
        with redirect_stdout(output):
            runtime.emit_progress(True, 'enter')
            runtime.emit_progress(7, 'personal')
            runtime.emit_progress(7, 'failure', reason='accountName', slot='private name',
                                  run='private-path', retries={'name': 'hidden'})
        lines = output.getvalue().splitlines()
        self.assertEqual(len(lines), 1)
        self.assertEqual(json.loads(lines[0].removeprefix('[task_progress] ')),
                         dict(job=7, stage='failure', reason='', slot=0, run='', retries=0))

    def test_mind_check_frequency_across_retries_and_host_rounds(self):
        task=self.tasks()[0]
        for mode,hit,continuation,opens in [('off',1,False,0),('task_start',1,False,1),
                ('task_start',2,False,0),('task_start',1,True,0),('before_entry',2,True,2)]:
            with self.subTest(mode=mode,hit=hit,continuation=continuation):
                ok,status,ctx=self.run_round(task,mind_mode=mode,native_hit=hit,managed_continuation=continuation,
                                             retry=True,results=['failed','map'])
                self.assertTrue(ok,status)
                self.assertEqual(ctx.inputs.count('Nav_OpenProfile'),opens)
                self.assertEqual(ctx.inputs.count('Nav_SelectMindFirst'),opens)
                self.assertEqual(ctx.inputs.count('Nav_Close_profile'),opens)

    def test_unrecognized_bag_on_known_map_is_not_restartable(self):
        for mode in ('task_start', 'before_entry'):
            ok, status, ctx = self.run_round(self.tasks()[0], mind_mode=mode, mind_slot=2,
                                             restart=True, afk=True, bag_visible=False)
            self.assertFalse(ok)
            self.assertEqual((status['status'], status['reason']), ('fatal', 'navigation_bag_entry_missing'))
            self.assertIn('背包', status['message'])
            self.assertEqual(ctx.inputs, [])
            self.assertEqual(ctx.play_count, 0)

    def test_mind_verifies_once_per_click_and_stops_before_battle_on_second_miss(self):
        for ignored in (0,1,2):
            with self.subTest(ignored=ignored):
                ok,status,ctx=self.run_round(self.tasks()[0],mind_mode='before_entry',mind_slot=2,ignored_switches=ignored)
                count=min(ignored+1,2)
                self.assertEqual(ctx.inputs[:count+2],['Nav_OpenProfile']+['Nav_SelectMindSecond']*count+['Nav_Close_profile'])
                self.assertEqual(ctx.recognitions.count(('profile','Nav_MindSecondActive')),count)
                self.assertEqual(ctx.play_count,int(ignored<2))
                self.assertEqual(ok,ignored<2,status)
                if ignored==2:self.assertEqual(status['reason'],'mind_method_unconfirmed')

    def test_chosen_mind_and_missing_close_button_do_not_trigger_another_switch(self):
        ok, status, ctx = self.run_round(self.tasks()[0], mind_mode='before_entry', mind_slot=2,
                                         close_visible=False)
        self.assertFalse(ok)
        self.assertEqual(status['reason'], 'mind_bag_close_failed')
        self.assertIn('第二心法已选中', status['message'])
        self.assertEqual(ctx.inputs, ['Nav_OpenProfile', 'Nav_SelectMindSecond'])

    def test_pinned_reference_checks_bytes_path_and_binding_mode_without_reparsing(self):
        import os
        from script_library import INDEX_FILE
        with tempfile.TemporaryDirectory() as temp, patch.object(runtime, 'RECORDINGS', Path(temp)):
            directory = Path(temp)
            source = directory/'one.json'
            data = dict(version=1, name='a', base=[1148,720], duration_ms=2,
                        actions=[dict(t=0, op='keydown', key=65),dict(t=1, op='keyup', key=65)])
            raw = json.dumps(data).encode()
            source.write_bytes(raw)
            (directory/'same.json').write_bytes(raw)
            def bind(name, mode='pipeline'):
                (directory/INDEX_FILE).write_text(json.dumps(dict(version=2, tasks={
                    'task': dict(file=name, mode=mode)})), encoding='utf8')
            bind('one.json')
            state = dict(reference='@task:task', recording=runtime.inspect_recording('@task:task'))
            with patch.object(runtime.RecordingDocument, 'from_dict', side_effect=AssertionError('重复解码')):
                runtime.check_recording(state)
                stamp = source.stat()
                source.write_bytes(raw.replace(b'"a"', b'"b"'))
                os.utime(source, ns=(stamp.st_atime_ns, stamp.st_mtime_ns))
                with self.assertRaises(runtime.RecordingChanged):
                    runtime.check_recording(state)
                source.write_bytes(raw)
                for name, mode in [('same.json', 'pipeline'), ('one.json', 'replace'), ('missing.json','pipeline')]:
                    bind(name, mode)
                    with self.subTest(name=name), self.assertRaises(runtime.RecordingChanged):
                        runtime.check_recording(state)

    def test_slow_settings_menu_uses_one_center_click_before_return(self):
        ok,status,ctx=self.run_round(self.tasks()[0],results=['stage'],mode='battle_only',settings_delay=1)
        self.assertTrue(ok,status)
        self.assertEqual(ctx.inputs.count('Bounty_OpenSettings'),1)
        self.assertEqual(ctx.settings_box,[115,110,1,1])

    def test_unresponsive_settings_button_stops_after_two_clicks(self):
        ok,status,ctx=self.run_round(self.tasks()[0],results=['stage'],mode='battle_only',
                                     settings_delay=float('inf'),restart=True)
        self.assertFalse(ok)
        self.assertEqual(ctx.inputs.count('Bounty_OpenSettings'),2)
        self.assertNotIn('Nav_SettingsReturn',ctx.inputs)
        self.assertEqual(status['status'],'recoverable')
        self.assertIn('两次点击副本设置',status['message'])

    def test_arena_requires_victory_and_never_exits_unfinished_battle(self):
        task=next(t for t in task_catalog(ROOT,bindings={}) if t['entry']=='Arena')
        for scene in ('stage','settings','arena','unknown'):
            with self.subTest(scene=scene):
                ok,status,ctx=self.run_round(task,results=[scene])
                self.assertFalse(ok)
                self.assertEqual((status['status'],status['reason']),('failed','victory_not_observed'))
                self.assertNotIn('Bounty_OpenSettings',ctx.inputs)
                self.assertNotIn('Nav_SettingsReturn',ctx.inputs)
                self.assertNotIn('Result_SucceededReturn',ctx.inputs)

    def test_arena_success_and_observed_monitor_result_return_to_lobby(self):
        task=next(t for t in task_catalog(ROOT,bindings={}) if t['entry']=='Arena')
        for scene,observed in [('succeeded',False),('arena',True)]:
            ok,status,ctx=self.run_round(task,results=[scene],observed_success=observed)
            self.assertTrue(ok)
            self.assertEqual(status['status'],'success')
            self.assertEqual(ctx.scene,'arena')

    def test_arena_defeat_retry_shares_current_round_and_resets_victory(self):
        task=next(t for t in task_catalog(ROOT,bindings={}) if t['entry']=='Arena')
        ok,status,ctx=self.run_round(task,results=['failed','succeeded'],retry=True)
        self.assertTrue(ok)
        self.assertEqual(ctx.play_count,2)
        self.assertEqual(status['failure_retries'],1)

    def test_guard_failure_never_restarts_even_with_afk_and_recovery_enabled(self):
        for phase in ('navigation','playback'):
            with self.subTest(phase=phase):
                ok,status,ctx=self.run_round(self.tasks()[0],afk=True,retry=True,restart=True,guard_failure=phase)
                self.assertFalse(ok)
                self.assertEqual(status['status'],'fatal')
                self.assertEqual(status['reason'],'navigation_input_guard_failed' if phase=='navigation' else 'input_guard_failed')
                self.assertEqual(status['failure_retries'],0)
                self.assertEqual(ctx.play_count,0 if phase=='navigation' else 1)

    def test_manual_stop_during_guard_cleanup_remains_cancelled(self):
        ok,status,ctx=self.run_round(self.tasks()[0],afk=True,restart=True,guard_failure='playback-cancel')
        self.assertFalse(ok)
        self.assertEqual((status['status'],status['reason']),('cancelled','user_cancelled'))

    def test_all_eleven_profiles_reuse_verified_frames_and_preserve_bindings(self):
        for task in self.tasks():
            with self.subTest(task=task['name']):
                ok,status,ctx=self.run_round(task,existing_entry_duration=50)
                self.assertTrue(ok);self.assertEqual(status['status'],'success')
                self.assertEqual(ctx.play_count,1)
                self.assertEqual(ctx.entry_durations,[100])
                target=task['management_profile']['parameters']['navigation']['target_node']
                is_map=task['management_profile']['parameters']['navigation']['kind']=='stage'
                self.assertEqual(ctx.nodes[target].get('repeat',1),2 if is_map else 1)
                self.assertEqual(ctx.nodes[target].get('repeat_delay',0),50 if is_map else 0)
                play=task['management_profile']['parameters']['playback_node']
                self.assertIsNone(ctx.nodes[play]['action']['param']['custom_action_param']['box_speed_proof'])
                self.assertEqual(len(ctx.captures),len(ctx.inputs))
                self.assertEqual(len({n for _,n in ctx.captures}),len(ctx.captures))

    def test_existing_map_and_settings_return_are_checked_before_opening_settings(self):
        task=self.tasks()[0]
        for result,expected in [('map',[]),('settings',['Nav_SettingsReturn']),('stage',['Bounty_OpenSettings','Nav_SettingsReturn'])]:
            with self.subTest(result=result):
                ok,status,ctx=self.run_round(task,results=[result],mode='battle_only')
                self.assertTrue(ok)
                self.assertEqual([n for n in ctx.inputs if n in ('Nav_SettingsReturn','Bounty_OpenSettings')],expected)

    def test_double_speed_reaches_shared_playback_and_missing_ack_stops_before_input(self):
        task=self.tasks()[0];proof=dict(state='ready',speed=2,pid=123)
        ok,status,ctx=self.run_round(task,box_speed=2,speed_proof=proof)
        self.assertTrue(ok,status)
        play=task['management_profile']['parameters']['playback_node']
        params=ctx.nodes[play]['action']['param']['custom_action_param']
        self.assertEqual(params['speed'],2)
        self.assertEqual(params['box_speed_proof'],proof)
        ok,status,ctx=self.run_round(task,box_speed=2)
        self.assertFalse(ok)
        self.assertEqual(status['reason'],'configuration_or_recording_error')
        self.assertEqual(ctx.play_count,0)
        self.assertEqual(ctx.inputs,[])

    def test_every_stage_and_bounty_entry_uses_50ms_at_confirmed_double_speed(self):
        for task in self.tasks():
            with self.subTest(task=task['name']):
                ok,status,ctx=self.run_round(task,box_speed=2,speed_proof=dict(state='ready',speed=2),
                                            existing_entry_duration=100)
                self.assertTrue(ok,status)
                self.assertEqual(ctx.entry_durations,[50])
                target=task['management_profile']['parameters']['navigation']['target_node']
                is_map=task['management_profile']['parameters']['navigation']['kind']=='stage'
                self.assertEqual(ctx.nodes[target].get('repeat',1),2 if is_map else 1)

    def test_double_speed_retry_does_not_halve_an_already_scaled_entry_again(self):
        ok,status,ctx=self.run_round(self.tasks()[0],results=['failed','map'],retry=True,box_speed=2,
                                    speed_proof=dict(state='ready',speed=2),existing_entry_duration=50)
        self.assertTrue(ok,status)
        self.assertEqual(ctx.entry_durations,[50,50])

    def test_recorded_return_miss_recovers_through_shared_settings_for_every_task(self):
        for task in self.tasks():
            for result,expected in [('map',[]),('settings',['Nav_SettingsReturn']),
                                    ('stage',['Bounty_OpenSettings','Nav_SettingsReturn'])]:
                with self.subTest(task=task['name'],result=result):
                    ok,status,ctx=self.run_round(task,results=[result],mode='recorded_return')
                    self.assertTrue(ok,status)
                    self.assertEqual(status['status'],'success')
                    self.assertEqual(ctx.play_count,1)
                    self.assertEqual([n for n in ctx.inputs if n in ('Nav_SettingsReturn','Bounty_OpenSettings')],expected)

    def test_successful_return_does_not_probe_error_or_settings_screens(self):
        ok,_,ctx=self.run_round(self.tasks()[0])
        self.assertTrue(ok)
        self.assertFalse(any(scene=='map' and name in ('Result_Failed','Result_Succeeded','Nav_SettingsMenu','Bounty_OpenSettings')
                             for scene,name in ctx.recognitions))

    def test_failed_round_retries_without_reinitializing_or_counting_success_early(self):
        for afk in (False,True):
            ok,status,ctx=self.run_round(self.tasks()[0],results=['failed','map'],retry=True,afk=afk,restart=True)
            self.assertTrue(ok);self.assertEqual(ctx.play_count,2)
            self.assertEqual(status['failure_retries'],1);self.assertEqual(status['status'],'success')

    def test_retry_exhaustion_hands_off_only_when_enabled(self):
        for restart in (False,True):
            ok,status,ctx=self.run_round(self.tasks()[0],results=['failed'],retry=True,restart=restart)
            self.assertFalse(ok);self.assertEqual(ctx.play_count,2)
            self.assertEqual(status['reason'],'battle_retry_exhausted')
            self.assertEqual(status['status'],'recoverable' if restart else 'fatal')

    def test_disabled_retry_returns_without_playing_again(self):
        ok,status,ctx=self.run_round(self.tasks()[0],results=['failed'])
        self.assertFalse(ok);self.assertEqual(ctx.play_count,1)
        self.assertEqual(ctx.scene,'map');self.assertEqual(status['reason'],'battle_failed')

    def test_pause_settings_and_unknown_loading_do_not_play(self):
        task=next(t for t in self.tasks() if t['management_profile']['parameters']['navigation']['kind']=='stage')
        for scene,reason in [('paused','stage_paused'),('settings','stage_settings_open'),('unknown','navigation_transition_failed')]:
            ok,status,ctx=self.run_round(task,entry_scene=scene)
            self.assertFalse(ok);self.assertEqual(ctx.play_count,0);self.assertEqual(status['reason'],reason)

    def test_return_retry_is_bounded_and_cancel_stops_more_input(self):
        task=self.tasks()[0]
        ok,status,ctx=self.run_round(task,results=['failed'],return_after=2)
        self.assertFalse(ok);self.assertEqual(ctx.return_count,2);self.assertEqual(ctx.scene,'map')
        ok,status,ctx=self.run_round(task,results=['failed'],return_after=100)
        self.assertFalse(ok);self.assertEqual(ctx.return_count,3)
        ok,status,ctx=self.run_round(task,results=['failed'],return_after=100,cancel=True)
        self.assertFalse(ok);self.assertEqual(ctx.return_count,1);self.assertEqual(status['status'],'cancelled')

    def test_recording_change_stops_before_an_additional_return_click(self):
        ok,status,ctx=self.run_round(self.tasks()[0],results=['failed'],return_after=100,changed=True)
        self.assertFalse(ok);self.assertEqual(ctx.return_count,1)
        self.assertEqual(status['reason'],'recording_changed')

    def test_unknown_dialog_survives_input_cleanup_and_does_not_count_success(self):
        for restart in (False,True):
            ok,status,ctx=self.run_round(self.tasks()[0],results=['map'],afk=True,restart=restart,
                                         observed_unknown_dialog=True)
            self.assertFalse(ok)
            self.assertEqual(ctx.play_count,1)
            self.assertEqual(status['status'],'recoverable' if restart else 'fatal')
            self.assertEqual(status['reason'],'task_failed' if restart else 'unrecognized_dialog')
            self.assertEqual(status['failure_retries'],0)

    def test_native_observed_defeat_survives_input_cleanup_returning_to_map(self):
        ok,status,ctx=self.run_round(self.tasks()[0],results=['map'],retry=True,observed_failure=True)
        self.assertTrue(ok);self.assertEqual(ctx.play_count,2)
        self.assertEqual(status['failure_retries'],1)

if __name__=='__main__':unittest.main()
