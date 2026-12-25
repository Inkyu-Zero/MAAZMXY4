"""Cross-process Maa controller test with synthetic frames and no live game input."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
NODE = '迷宫寻宝_算路线'
FONT = Path('C:/Windows/Fonts/msyh.ttc')


def serve(identifier):
    sys.path.insert(0, str(ROOT/'agent'))
    from maa.agent.agent_server import AgentServer
    import maze_action
    maze_action._LOG_PATH = str(Path.cwd()/'maze.log')
    from maze_tracking import Move, Position
    # 仅模拟落点与奖励。实际截图、按键和任务完成经过原生代理。
    maze_action.RouteTracker.locate = lambda self, scene: Position((1, 1), 0, 0, 1, 50) if scene else None
    maze_action.RouteTracker.plan = lambda *a, **kw: Move("D", 32, (1, 3))
    if not FONT.is_file():
        maze_action._hit = lambda ctx, name, frame: name == '获得宝箱' and frame[0, 0, 0] > 128
    AgentServer.start_up(identifier)
    AgentServer.join()
    AgentServer.shut_down()


def replay():
    import cv2
    import numpy as np
    from maa.agent_client import AgentClient
    from maa.controller import CustomController
    from maa.resource import Resource
    from maa.tasker import Tasker
    from maa.define import LoggingLevelEnum

    class Pixels(CustomController):
        rested = False

        def connect(self): return True
        def request_uuid(self): return 'maze-memory'

        def screencap(self):
            if self.keys and self.keys[-1][0] == 'down':
                self.during_hold = True
            frame = np.zeros((720, 1148, 3), np.uint8)
            cv2.rectangle(frame, (192, 201), (974, 646), (40, 160, 220), -1)
            cv2.rectangle(frame, (204, 213), (960, 632), (10, 10, 10), -1)
            frame[217:629, 208:957] = 170
            cv2.circle(frame, (314, 324), 32, (15, 15, 15), 4)
            if self.keys and self.keys[-1][0] == 'up' and (not self.rested or len(self.keys) > 2):
                if FONT.is_file():
                    from PIL import Image, ImageDraw, ImageFont
                    image = Image.fromarray(frame)
                    text = '邪恶缠身，稍作休息，才能继续寻宝' if len(self.keys) == 2 and not self.rested else '恭喜获得迷宫宝箱'
                    ImageDraw.Draw(image).text((350, 360), text, font=ImageFont.truetype(str(FONT), 24), fill='white', stroke_width=2, stroke_fill='black')
                    frame = np.asarray(image)
                    self.rested = True
                else:
                    frame[0:16, 0:16] = 255
            return frame

        def key_down(self, key):
            self.keys.append(('down', key))
            return True

        def key_up(self, key):
            self.keys.append(('up', key))
            return True

        def forbidden(self, *args):
            raise AssertionError('Unexpected input')

        click = swipe = input_text = start_app = stop_app = touch_down = touch_move = touch_up = forbidden

    Tasker.set_log_dir(Path.cwd()/'native')
    Tasker.set_stdout_level(LoggingLevelEnum.Off)
    resource, controller, tasker = Resource(), Pixels(), Tasker()
    controller.keys, controller.during_hold = [], False
    assert controller.post_connection().wait().succeeded
    controller.set_screenshot_use_raw_size(True)
    assert resource.post_bundle(ROOT/'assets/resource/base').wait().succeeded
    assert tasker.bind(resource, controller)
    client = AgentClient()
    client.set_timeout(15000)
    assert client.bind(resource)
    log = Path.cwd()/'worker.log'
    with log.open('wb') as output:
        worker = subprocess.Popen([sys.executable, '-B', '-E', '-s', '-X', 'utf8', '-u',
                                   str(Path(__file__).resolve()), '--serve', client.identifier],
                                  stdout=output, stderr=output, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        try:
            assert client.connect()
            ok = tasker.post_task(NODE).wait().succeeded
            print(log.read_text(encoding='utf8', errors='replace')[-1200:], controller.keys, flush=True)
            if FONT.is_file():
                assert '排除假宝箱' in log.read_text(encoding='utf8')
            assert controller.keys == [('down', 68), ('up', 68)] * (2 if FONT.is_file() else 1)
            assert ok and not controller.during_hold
        finally:
            if worker.poll() is None:
                worker.terminate()
            worker.wait(timeout=8)
    os._exit(0)


@unittest.skipUnless(os.environ.get('MAA_AGENT_NATIVE_TESTS') == '1', 'opt-in memory controller IPC')
class MazeTransportTests(unittest.TestCase):
    def test_no_screenshot_until_release(self):
        env = os.environ.copy()
        native = ROOT/'app/runtimes/win-x64/native'
        if native.is_dir():
            env.setdefault('MAAFW_BINARY_PATH', str(native))
        with tempfile.TemporaryDirectory(prefix='maze-ipc-') as wd:
            result = subprocess.run([sys.executable, '-B', '-E', '-s', '-X', 'utf8',
                                     str(Path(__file__).resolve()), '--client'], cwd=wd, env=env,
                                    capture_output=True, text=True, encoding='utf8', errors='replace', timeout=45)
        self.assertEqual(result.returncode, 0, result.stdout[-1500:] + result.stderr[-800:])


if __name__ == '__main__':
    if '--serve' in sys.argv:
        serve(sys.argv[-1])
    elif '--client' in sys.argv:
        replay()
    else:
        unittest.main()
