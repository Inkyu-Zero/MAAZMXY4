"""Real Maa Agent transport for adventure strategy selection, without game input."""
from copy import deepcopy
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[1]


def serve(identifier):
    sys.path.insert(0, str(ROOT/'agent'))
    from maa.agent.agent_server import AgentServer
    from maa.custom_action import CustomAction
    import adventure
    import script_task
    script_task.ROOT = Path.cwd()
    script_task.STATUS_DIRECTORY = Path.cwd()/'debug/task-runs'
    adventure.LOG_DIR = str(Path.cwd()/'debug/adventure')
    adventure.LOG_PATH = str(Path(adventure.LOG_DIR)/'adventure.log')
    adventure.PANEL_FILE = str(Path(adventure.LOG_DIR)/'panel.md')
    adventure.COLLECTED_PATH = str(Path(adventure.LOG_DIR)/'collected.jsonl')

    @AgentServer.custom_action('fixture_questions')
    class Questions(CustomAction):
        def run(self, context, argv):
            # Supply only the pixels' decoded contents and locations. Keep the
            # matcher, per-question ledger, model and native click dispatch.
            names = "冒险前没好武器 联盟招人 造梦威廉 四头虫 登山黑影 老者打坐 螺旋地狱 幻境阁 哮天犬 火之祖巫".split()
            events = adventure._events()
            def options(*args):
                index = len(adventure.STATE.score_by_q)
                return [o["text"] for o in events[names[index]]["options"]]
            adventure._locate_options = lambda _: [[100, 200+80*i, 80, 30] for i in range(4)]
            adventure._locate_question = lambda _: None
            adventure._ocr = lambda *args, **kwargs: "你会选择哪个选项"
            adventure._is_result_panel = lambda *args: False
            adventure._read_character = lambda *args: "玉兔"
            adventure._read_attrs = lambda *args: {}
            adventure._read_options = options
            adventure._ocr_detail = lambda *args: object()
            adventure._texts_and_boxes = lambda _: [("获得100积分", [100,100,100,30])]
            return True

    @AgentServer.custom_action('report_strategy')
    class Report(CustomAction):
        def run(self, context, argv):
            if adventure.STATE.policy is None:
                print('STRATEGY dp', flush=True)
            else:
                events = adventure._events()
                start = adventure.STATE.start_question
                name = '四头虫' if start else '冒险前没好武器'
                adventure.STATE.character = '小玉'
                choice = adventure._select_answer(events, name, adventure.logic.CHARACTERS['小玉'],
                                                   adventure._event_question(events, name))
                print('STRATEGY', choice.plan, start, choice.index, flush=True)
            return True

    AgentServer.start_up(identifier)
    AgentServer.join()
    AgentServer.shut_down()


def offline_client():
    from maa.agent_client import AgentClient
    from maa.controller import CustomController
    from maa.resource import Resource
    from maa.tasker import Tasker
    from maa.define import LoggingLevelEnum
    import numpy as np

    class Pixels(CustomController):
        def connect(self): return True
        def request_uuid(self): return 'adventure-memory'
        completed = 0
        def screencap(self):
            frame = np.zeros((720, 1147, 3), dtype=np.uint8)
            for n in range(self.completed):
                x = round(355 + n * 71.7)
                frame[142:159, x-8:x+9] = (20, 190, 245)
            return frame
        def forbidden(self, *args): raise AssertionError('Unexpected input')
        swipe = input_text = start_app = stop_app = key_down = key_up = touch_move = forbidden
        def click(self, x, y):
            self.points.append((x, y))
            return True
        def touch_down(self, contact, x, y, pressure): return self.click(x, y)
        def touch_up(self, contact): return True

    data = json.loads((ROOT/'assets/interface.json').read_bytes())
    cases = data['option']['生存大冒险答题策略']['cases']
    init, takeover = '生存大冒险_初始化', '生存大冒险_接管'
    wd = Path(sys.argv[-1])
    Tasker.set_log_dir(wd/'native')
    Tasker.set_stdout_level(LoggingLevelEnum.Off)
    resource, controller, tasker = Resource(), Pixels(), Tasker()
    controller.points = []
    assert controller.post_connection().wait().succeeded
    assert resource.post_bundle(ROOT/'assets/resource/base').wait().succeeded
    assert tasker.bind(resource, controller)
    client = AgentClient()
    client.set_timeout(15000)
    assert client.bind(resource)
    log = wd/'output.log'
    with log.open('wb') as output:
        child = subprocess.Popen([sys.executable, '-B', '-E', '-s', '-X', 'utf8', '-u',
                                  str(Path(__file__).resolve()), '--serve', client.identifier],
                                 stdout=output, stderr=output, cwd=wd,
                                 creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        try:
            assert client.connect()
            for entry, index in [(init, None), (init, 1), (takeover, 1), (init, 0)]:
                patch = deepcopy(cases[index]['pipeline_override']) if index is not None else {}
                patch['__ReportStrategy'] = dict(recognition=dict(type='DirectHit'),
                    action=dict(type='Custom', param=dict(custom_action='report_strategy')), next=[])
                patch.setdefault(entry, {})['next'] = ['__ReportStrategy']
                run = str(uuid4())
                if index == 1:
                    values = patch[init]['action']['param']['custom_action_param']
                    values['management_checkpoint'] = dict(instance_id='memory', run_id=run)
                controller.completed = 4 if entry == takeover else 0
                job = tasker.post_task(entry, patch)
                assert job.wait().succeeded, log.read_text(encoding='utf8', errors='replace')[-1800:]
                if index == 1:
                    status = json.loads((wd/f'debug/task-runs/{run}.json').read_bytes())
                    assert status['status'] == 'running' and status['run_id'] == run
            lines = [line for line in log.read_text(encoding='utf8', errors='replace').splitlines()
                     if line.startswith('STRATEGY ')]
            assert lines == ['STRATEGY dp', 'STRATEGY rl 0 1', 'STRATEGY rl 4 3', 'STRATEGY dp'], lines
            assert not controller.points
            print('PASS strategy IPC', lines, flush=True)

            run = str(uuid4())
            patch = deepcopy(cases[1]['pipeline_override'])
            patch[init]['action']['param']['custom_action_param']['management_checkpoint'] = dict(
                instance_id='memory', run_id=run)
            patch[init]['next'] = ['__Questions']
            patch['__Questions'] = dict(action=dict(type='Custom', param=dict(custom_action='fixture_questions')),
                                        next=['__Q0'], post_delay=0, timeout=2500)
            for i in range(10):
                patch[f'__Q{i}'] = dict(
                    recognition=dict(type='Custom', param=dict(custom_recognition='adventure_read')),
                    action=dict(type='Click'), next=[f'__Q{i+1}' if i<9 else '__Settlement'],
                    timeout=2500, post_delay=0)
            patch['__Settlement'] = dict(
                recognition=dict(type='Custom', param=dict(custom_recognition='adventure_result',
                    custom_recognition_param={'phase': 'check'})), action=dict(type='DoNothing'), next=[])
            done = tasker.post_task(init, patch).wait().succeeded
            transcript = log.read_text(encoding='utf8', errors='replace')
            assert done, transcript[-1400:]
            status = json.loads((wd/f'debug/task-runs/{run}.json').read_bytes())
            assert status['status']=='success' and status['reason']=='adventure_finished', status
            assert '预计 100 分' in transcript and '一致' in transcript, transcript[-700:]
            expected = [1,3,2,2,2,2,3,3,2,0]
            # The original UI sends a direct center press and a second click
            # inside the same row via the native pipeline.
            assert len(controller.points) == 20, controller.points
            for (x, y), index in zip(controller.points, [item for row in expected for item in (row,row)]):
                assert 100 <= x <= 180 and 200+80*index <= y <= 230+80*index, controller.points
            print('PASS question->model->row->settlement', expected, flush=True)
        finally:
            child.terminate()
            child.wait(timeout=8)
    os._exit(0)


@unittest.skipUnless(os.environ.get('MAA_AGENT_NATIVE_TESTS') == '1', 'opt-in memory controller IPC')
class AdventureTransportTests(unittest.TestCase):
    def test_selected_policy_arrives_on_fresh_and_resumed_games(self):
        with tempfile.TemporaryDirectory(prefix='adventure-ipc-') as wd:
            result = subprocess.run([sys.executable, '-B', '-E', '-s', '-X', 'utf8',
                                     str(Path(__file__).resolve()), '--client', wd], cwd=wd,
                                    capture_output=True, text=True, encoding='utf8', errors='replace', timeout=75)
        self.assertEqual(result.returncode, 0, result.stdout[-2000:] + result.stderr[-2000:])
        self.assertIn('PASS strategy IPC', result.stdout)
        self.assertIn('PASS question->model->row->settlement', result.stdout)
        print(result.stdout[-230:])


if __name__ == '__main__':
    if '--serve' in sys.argv:
        serve(sys.argv[-1])
    elif '--client' in sys.argv:
        offline_client()
    else:
        unittest.main()
