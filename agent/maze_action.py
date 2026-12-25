"""迷宫寻宝。按一段、松键、定位，直至确认领取宝箱。"""

import os
import time
from functools import lru_cache

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction

from maze_input import bind_input
from maze_tracking import DIRECTIONS, RouteTracker


_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_MAPS_DIR = os.path.join(_ROOT, "resource", "base", "maze")
_LOG_PATH = os.path.join(_ROOT, "debug", "maze", "maze.log")


def _log(msg):
    line = "[%s] [迷宫] %s" % (time.strftime("%H:%M:%S"), msg)
    print(line, flush=True)
    try:
        os.makedirs(os.path.dirname(_LOG_PATH), exist_ok=True)
        with open(_LOG_PATH, "a", encoding="utf-8") as f:
            f.write(line + "\n")
    except OSError as error:
        print(f"迷宫日志写入失败 {type(error).__name__}: {error}", flush=True)


def _frame(context):
    """从 MAA 拿一帧 BGR。只用 controller，不碰任何 win32。"""
    try:
        import numpy as np
        import cv2
        job = context.tasker.controller.post_screencap()
        job.wait()
        img = job.get()
        if img is None:
            return None
        img = np.ascontiguousarray(img)
        if img.ndim == 3 and img.shape[2] == 4:
            img = cv2.cvtColor(img, cv2.COLOR_BGRA2BGR)
        return img
    except Exception as error:
        _log("取帧失败：%s: %s" % (type(error).__name__, error))
        return None


@lru_cache(maxsize=3)
def _edge_restorer(width=620, height=344):
    from voyage.zmxy4_treasure_hunt.maze.vision.mask import MaskRestorer
    return MaskRestorer(width, height)


def _hit(context, name, frame):
    result = context.run_recognition("迷宫寻宝_" + name, frame)
    return bool(result and result.hit)


def _scene(frame):
    """只有完整视区、角色和墙面都确认后，才允许激活或移动。"""
    import cv2
    from voyage.zmxy4_treasure_hunt.maze.vision.viewport import locate_viewport
    from voyage.zmxy4_treasure_hunt.maze.vision.ring import find_character_ring

    try:
        x, y, right, bottom = locate_viewport(frame).box
    except ValueError:
        return None, None
    native = frame[y:bottom, x:right]
    height, width = native.shape[:2]
    view = cv2.resize(native, (620, 344), interpolation=cv2.INTER_AREA)
    restored = _edge_restorer().restore(view)
    ring = find_character_ring(restored.image, restored.valid_pixels) or find_character_ring(view)
    if ring is None and (width, height) != (620, 344):
        full = _edge_restorer(width, height).restore(native)
        candidate = find_character_ring(full.image, full.valid_pixels) or find_character_ring(native)
        if candidate is not None:
            cx, cy, radius, quality = candidate
            ring = (cx * 620/width, cy * 344/height, radius * 620/width, quality)
    if ring is None:
        return None, None
    pos = round(ring[0]), round(ring[1])
    point = x + round(pos[0] * width/620), y + round(pos[1] * height/344)
    return (restored, pos, ring[2]), point


def _wait(keys, seconds):
    end = time.monotonic() + seconds
    while True:
        keys.check()
        left = end - time.monotonic()
        if left <= 0:
            return
        time.sleep(min(.1, left))


def _walk(context, keys, tracker):
    deadline = time.monotonic() + 480
    progress = time.monotonic()
    speed = 150.0
    activated = not keys.lease
    previous = pending = None
    failures = 0
    resting = False
    reason = "等待迷宫画面"
    while time.monotonic() < deadline:
        keys.check()
        if time.monotonic() - progress > 30:
            raise TimeoutError("连续 30 秒没有进展，" + reason)
        frame = _frame(context)
        if frame is None:
            reason = "未收到截图"
            _wait(keys, .5)
            continue

        # 只有走向宝箱时才做文字识别。陷阱期间不点击跳过，不重复移除目标。
        if pending is not None:
            if not resting and _hit(context, "获得宝箱", frame):
                _log("确认获得迷宫宝箱 %s" % (pending,))
                return True
            if _hit(context, "等待恢复", frame):
                if not resting:
                    tracker.discard(pending)
                    _log("排除假宝箱 %s，等待休息结束" % (pending,))
                    resting = True
                progress = time.monotonic()
                _wait(keys, 1)
                continue

        scene, point = _scene(frame)
        pos = tracker.locate(scene)
        if pos is None:
            reason = "未确认迷宫视区或角色" if scene is None else "墙面无法确定当前位置"
            _wait(keys, .45)
            continue
        if resting:
            resting = False
            previous = pending = None
            progress = time.monotonic()
            _log("休息结束，从 %s 继续" % (pos.cell,))
        if not activated:
            keys.activate(point)
            activated = True
            _wait(keys, .2)
            continue

        if previous:
            start, move, seconds = previous
            dx, dy = DIRECTIONS[move.key]
            distance = (pos.x - start.x)*dx + (pos.y - start.y)*dy
            if distance > 5:
                progress = time.monotonic()
                failures = 0
                # 只从明显的位移平滑估速，避免短距离修正改变步长。
                if distance >= 35:
                    speed = .7*speed + .3*max(65, min(260, distance / seconds))
            else:
                failures += 1
                if failures == 3 and keys.lease and keys.alternate is None:
                    keys.switch_channel()
                    _wait(keys, .2)
                    previous = None
                    continue
            previous = None

        move = tracker.plan(pos, blocked=failures > 0)
        pending = move.chest
        if not move.distance:
            reason = "已在宝箱房间，未确认宝箱结果"
            _wait(keys, .4)
            continue
        seconds = min(2., max(.06, move.distance / speed))
        reason = "上次位置 %s，方向 %s" % (pos.cell, move.key)
        _log("房间 %s，坐标 (%.0f, %.0f)，匹配 %.2f，%s %.0fpx，按 %.2fs，估速 %.0fpx/s%s" %
             (pos.cell, pos.x, pos.y, pos.score, move.key, move.distance, seconds, speed,
              "，目标宝箱 %s" % (pending,) if pending else ""))
        if time.monotonic() + seconds >= deadline:
            break
        with keys.hold(ord(move.key)):
            _wait(keys, seconds)
        previous = pos, move, seconds
        _wait(keys, .15)
    raise TimeoutError("单轮达到 8 分钟上限，" + reason)


@AgentServer.custom_action("maze_route")
class MazeRoute(CustomAction):
    def run(self, context, argv):
        started = time.monotonic()
        try:
            tracker = RouteTracker(directory=_MAPS_DIR if os.path.isdir(_MAPS_DIR) else None)
            _log("地图 %d，从当前位置寻找最近宝箱" % tracker.weekday)
            with bind_input(context, _log) as keys:
                return _walk(context, keys, tracker)
        except Exception as error:
            _log("%s: %s" % (type(error).__name__, error))
            return False
        finally:
            _log("本轮耗时 %.1f 秒" % (time.monotonic() - started))
