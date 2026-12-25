"""Offline movement and failure contracts. No window, network or real input."""
from pathlib import Path
from types import SimpleNamespace
from unittest import TestCase, mock
import importlib.util
import json
import sys

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'agent'))
from maze_tracking import CELL_X, CELL_Y, DIRECTIONS, Position, RouteTracker
from voyage.zmxy4_treasure_hunt.maze.navigation.maze import TREASURE, WALL

spec = importlib.util.spec_from_file_location('maze_under_test', ROOT / 'agent/maze_action.py')
maze = importlib.util.module_from_spec(spec)
with mock.patch.dict(sys.modules, {
    'maa.agent.agent_server': SimpleNamespace(AgentServer=SimpleNamespace(custom_action=lambda _: lambda cls: cls)),
    'maa.custom_action': SimpleNamespace(CustomAction=object),
}):
    spec.loader.exec_module(maze)

MAPS = ROOT/'assets/resource/base/maze'


class MazeTests(TestCase):
    def setUp(self):
        self.ctrl = mock.Mock()
        self.ctx = SimpleNamespace(tasker=SimpleNamespace(controller=self.ctrl, stopping=False))
        self.enterContext(mock.patch.object(maze, '_log'))
        self.clock = 0.
        self.enterContext(mock.patch.object(maze.time, 'sleep', self.advance))
        self.enterContext(mock.patch.object(maze.time, 'monotonic', lambda: self.clock))

    def advance(self, seconds):
        self.clock += seconds

    def simulate(self, day, speed):
        # 独立模拟走廊碰撞和陷阱，最后一箱才给奖励。只替换视觉与物理时钟。
        tracker = RouteTracker(day, MAPS)
        remaining = set(zip(*np.where(tracker.cells == TREASURE)))
        xy = [0., 0.]
        pitches = (CELL_X, CELL_Y)
        resting_until = 0.
        held = None

        def room():
            return tuple(1 + 2*round(xy[i]/pitches[i]) for i in (1, 0))

        def down(code):
            nonlocal held
            self.assertIsNone(held)
            self.assertGreaterEqual(self.clock, resting_until)
            held = self.clock
            return mock.DEFAULT

        def up(code):
            nonlocal held, resting_until
            dx, dy = DIRECTIONS[chr(code)]
            axis = int(bool(dy))
            duration = self.clock - held
            held = None
            # 小步推进，横向偏移过大时不能穿过路口。
            for _ in range(round(duration*speed)):
                r, c = room()
                offset = xy[axis] - round(xy[axis]/pitches[axis])*pitches[axis]
                cross = xy[1-axis] - round(xy[1-axis]/pitches[1-axis])*pitches[1-axis]
                if offset*(dx+dy) >= 12 and (abs(cross) > 13 or tracker.cells[r+dy,c+dx] == WALL):
                    break
                xy[axis] += dx + dy
                if room() in remaining and abs(offset) < 20:
                    remaining.remove(room())
                    resting_until = self.clock + 5
                    break
            return mock.DEFAULT

        def frame(context):
            self.assertIsNone(held)
            self.advance(.08)
            return Position(room(), *xy, 1, 50)

        def hit(context, name, image):
            return not remaining if name == '获得宝箱' else self.clock < resting_until

        self.ctrl.post_key_down.side_effect = down
        self.ctrl.post_key_up.side_effect = up
        tracker.locate = lambda scene: scene
        with mock.patch.object(maze, '_frame', frame), \
             mock.patch.object(maze, '_hit', hit), \
             mock.patch.object(maze, '_scene', lambda image: (image, None)), \
             maze.bind_input(self.ctx, maze._log) as keys:
            self.assertTrue(maze._walk(self.ctx, keys, tracker))
        self.assertFalse(remaining)
        self.assertLess(self.clock, 480)
        self.assertEqual(np.count_nonzero(tracker.model.maze == TREASURE), 1)

    def test_all_layouts_and_speeds(self):
        for day in range(7):
            for speed in (70, 100, 150, 200, 240):
                with self.subTest(day=day, speed=speed):
                    self.clock = 0.
                    self.simulate(day, speed)

    def test_replans_from_offset_or_passage(self):
        tracker = RouteTracker(5, MAPS)
        for pos in (Position((13, 3), 117, 470.5, 1, 50), Position((5, 1), 27, 159.5, 1, 50),
                    Position((1, 2), 42, 0, 1, 50)):
            self.assertEqual(tracker.plan(pos).key, "D")
        self.assertEqual(tracker.plan(Position((1, 1), 0, 28, 1, 50)).key, "W")

    def test_no_progress_and_unknown_screen(self):
        for pos in (None, Position((1, 1), 0, 0, 1, 50)):
            tracker = RouteTracker(5, MAPS)
            with mock.patch.object(maze, '_frame', return_value=object()), \
                 mock.patch.object(maze, '_scene', return_value=(None, None)), \
                 mock.patch.object(tracker, 'locate', return_value=pos), \
                 maze.bind_input(self.ctx, maze._log) as keys:
                with self.assertRaisesRegex(TimeoutError, "30 秒"):
                    maze._walk(self.ctx, keys, tracker)
            if pos is None:
                self.ctrl.post_key_down.assert_not_called()
            else:
                self.assertEqual(self.ctrl.post_key_down.call_count, self.ctrl.post_key_up.call_count)
            self.ctrl.post_click.assert_not_called()

    def test_stop_during_hold_releases_key(self):
        def cancel(code):
            self.ctx.tasker.stopping = True
            return mock.DEFAULT
        self.ctrl.post_key_down.side_effect = cancel
        with mock.patch.object(maze, '_MAPS_DIR', MAPS), \
             mock.patch.object(maze, '_frame', return_value=object()), \
             mock.patch.object(maze, '_scene', return_value=(None, None)), \
             mock.patch.object(RouteTracker, 'locate', return_value=Position((1, 1), 0, 0, 1, 50)):
            self.assertFalse(maze.MazeRoute().run(self.ctx, None))
        self.ctrl.post_key_up.assert_called_once_with(*self.ctrl.post_key_down.call_args.args)

    def test_resting_respects_round_limit_and_never_clicks(self):
        tracker = RouteTracker(5, MAPS)
        cell = tracker.model.graph.bfs((1, 1))[-1]
        pos = Position(cell, (cell[1]-1)*CELL_X/2, (cell[0]-1)*CELL_Y/2, 1., 40)
        with mock.patch.object(maze, '_frame', return_value=object()), \
             mock.patch.object(maze, '_hit', side_effect=lambda ctx, name, image: name == '等待恢复'), \
             mock.patch.object(maze, '_scene', return_value=(None, None)), \
             mock.patch.object(tracker, 'locate', return_value=pos), \
             maze.bind_input(self.ctx, maze._log) as keys:
            with self.assertRaisesRegex(TimeoutError, "8 分钟"):
                maze._walk(self.ctx, keys, tracker)
        self.assertLess(self.clock, 482)
        self.ctrl.post_click.assert_not_called()
        self.ctrl.post_key_down.assert_not_called()

    def test_arriving_is_not_reward(self):
        tracker = RouteTracker(5, MAPS)
        cell = tracker.model.graph.bfs((1, 1))[-1]
        pos = Position(cell, (cell[1]-1)*CELL_X/2, (cell[0]-1)*CELL_Y/2, 1., 40)
        with mock.patch.object(maze, '_frame', return_value=object()), \
             mock.patch.object(maze, '_hit', return_value=False), \
             mock.patch.object(maze, '_scene', return_value=(None, None)), \
             mock.patch.object(tracker, 'locate', return_value=pos), \
             maze.bind_input(self.ctx, maze._log) as keys:
            with self.assertRaisesRegex(TimeoutError, "未确认宝箱结果"):
                maze._walk(self.ctx, keys, tracker)
        self.ctrl.post_key_down.assert_not_called()

    def test_viewport_and_role_required(self):
        frame = np.zeros((720, 1148, 3), np.uint8)
        self.assertIsNone(maze._scene(frame)[0])
        cv2.rectangle(frame, (192, 201), (974, 646), (40, 160, 220), -1)
        cv2.rectangle(frame, (204, 213), (960, 632), (10, 10, 10), -1)
        frame[217:629, 208:957] = 170
        self.assertIsNone(maze._scene(frame)[0])
        cv2.circle(frame, (314, 324), 32, (15, 15, 15), 4)
        _, pos, _ = maze._scene(frame)[0]
        self.assertLessEqual(max(abs(v-90) for v in pos), 3)

    def test_shadowed_start_recovers_role_without_inventing_one(self):
        from voyage.zmxy4_treasure_hunt.maze.vision.ring import find_character_ring
        from voyage.zmxy4_treasure_hunt.maze.vision.viewport import locate_viewport

        # Same viewport and edge shadow as the 1148 x 720 client. No user image.
        frame = np.zeros((720, 1148, 3), np.uint8)
        cv2.rectangle(frame, (192, 201), (974, 646), (40, 160, 220), -1)
        cv2.rectangle(frame, (204, 213), (960, 632), (10, 10, 10), -1)
        view = np.full((344, 620, 3), 150, np.uint8)
        mask = maze._edge_restorer().transmission[..., None]

        def render():
            shaded = np.rint(view * mask).astype(np.uint8)
            frame[217:629, 208:957] = cv2.resize(shaded, (749, 412))

        render()
        self.assertIsNone(maze._scene(frame)[0])
        cv2.circle(view, (90, 90), 24, (10, 10, 10), 3)
        cv2.circle(view, (90, 90), 21, (110, 120, 138), -1)
        render()
        x, y, r, b = locate_viewport(frame).box
        raw = cv2.resize(frame[y:b, x:r], (620, 344), interpolation=cv2.INTER_AREA)
        self.assertIsNone(find_character_ring(raw))
        _, pos, _ = maze._scene(frame)[0]
        self.assertLessEqual(max(abs(v-90) for v in pos), 3)

    def test_pipeline_exposes_failure(self):
        nodes = json.loads((ROOT/'assets/resource/base/pipeline/迷宫寻宝.json').read_bytes())
        for name in ('迷宫寻宝_点图标', '迷宫寻宝_算路线'):
            self.assertFalse(nodes[name].get('on_error'))
            self.assertIn('Node.Action.Failed', nodes[name]['focus'])
