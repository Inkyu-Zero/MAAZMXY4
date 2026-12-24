"""迷宫寻宝：按当天地图 BFS 到最近的宝箱，走 WASD。

地图模板来自 zmxy4-treasure-hunt，七张按星期分，放在
`resource/base/maze/<0..6>.json`。地图 29x29：房间在奇数位，
房间之间靠夹缝里的通道相连，起点固定 (1, 1)。

这里只做两件事：算路线、发方向键。
"""

import json
import os
import time
from itertools import permutations
from collections import deque

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction



_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_MAPS_DIR = os.path.join(_ROOT, "resource", "base", "maze")
_LOG_PATH = os.path.join(_ROOT, "debug", "maze", "maze.log")

WALL, ROAD, PASSAGE, TREASURE = 2, 1, 3, 4
_START = (1, 1)
_VK = {"W": 0x57, "S": 0x53, "A": 0x41, "D": 0x44}

# 七天的最短路，每步 = 一个房间（地图上 2 格）。
# 用 maps/0..6.json 离线算出来，已逐条校验：不穿墙、四连通、收齐 8 个宝箱。
# 键是 current_weekday()：0=周日，1=周一 … 6=周六。
_ROUTES = {
    0: "DDSAASDDDSSSAAWASSDDAAWWDSDDWWWDWDSSADWWAWDDSSSDSSSDWWDWDDDSSDWSSAAWSDDWAWWAAASASSDDSAAASSSAASSAAAAWWDWWAWDASDSSASSDDDDWDSSAADDWWAWDDSSSDDDDDDWWAWWWASSSASDDAAWAWWDWAASSSSD",
    1: "SSDDWAWDASDSSASSDDDDWDSSAADDWWASAASSSSSSSAAWASSDDAAWWDSDDWWWDWDSSADWWAWDDSSSDSSSDWWDWDDDSSDWSSAAWSDDWAWWAAASASSAWWWDWDDDDDWWAAAWDDDWWAWWWASSSASDDAAWAWWDWAASSSSD",
    2: "DDSAASDDDDDDSDDDSSAWASSDDAAWWDSDDWWWDWDSSADWWASASSDDSSAASSDDSSSDSSAADDWWASAAAAWWDWWAWDASDSSAAAWWWAAAWAAWWDWDDDSSDWSSAAWSDDWAWWAAASASSDDSAAASSSSSSDDDDDDWWAWWWASSSASDDAAWAWWDWAASSSSD",
    3: "SSDDWAWDASDSSASSDDDDWDSSAADDWWAWDDDDSSAWASSDDAAWWDSDDWWWDWDSSADWWASASSDDSSAASDDDSSAAAAASASSSDWWDWDDDSSDWSSAAWSDDWAWWAAASASSAWWWAWWWAAAAAASSSSSSDDDDDDWWAWWWASSSASDDAAWAWWDWAASSSSD",
    4: "DDDDDDSSSDSSSDWWDWDDDSSDWSSAAWSDDWAWWAAASASSDDSSSDWDSSADWWASASSSAAWASSDDAAWWDSDWWAAAASSAAAAWWDWWAWDASDSSASSDDDDWDSSAADDWWAWWWAAWWDDDWWAWWWASSSASDDAAWAWWDWAASSSSD",
    5: "DDSAASDSASSSDWWDWDDDSSDWSSAAWSDDWAWWAAASASSDDSSSSSSAAWASSDDAAWWDSDDWWWDWDSSADWWAWDDSSSDDDWWAWDASDSSASSDDDDWDSSAADDWWAWWWAAWWDDDWWAWWWASSSASDDAAWAWWDWAASSSSD",
    6: "DDDDDDSSSDSSSDWWDWDDDSSDWSSAAWSDDWAWWAAASASSDDSSDDSSSDSSAADDWWASAAAAWWDWWAWDASDSSAAAWWWAASDSSADWWASASSSAAWASSDDAAWWDSDDWWWWWWDDDWWAWWWASSSASDDAAWAWWDWAASSSSD",
}

_STEP_GAP = 0.03     # 两格之间留一点，让游戏把上一步处理完
_KEY_HOLD = 0.20     # 一格按住时长（实测 0.20s 走 60~70px）
_POLL = 0.06         # 按住期间多久认一次角色
_DIR = {"W": (0, -1), "S": (0, 1), "A": (-1, 0), "D": (1, 0)}
_TOL_X = 12          # 到点容差（像素）
_TOL_Y = 12
_CELL_PX_X = 63      # 横向一格像素（KEYUP 重置后实测 -63px）
_CELL_PX_Y = 63      # 纵向一格像素（同横向）

def _log(msg):
    line = "[%s] [迷宫] %s" % (time.strftime("%H:%M:%S"), msg)
    print(line, flush=True)
    try:
        os.makedirs(os.path.dirname(_LOG_PATH), exist_ok=True)
        with open(_LOG_PATH, "a", encoding="utf-8") as f:
            f.write(line + "\n")
    except Exception:
        pass


def current_weekday():
    """周日用 0.json，周一到周六用 1~6.json。

    time.localtime().tm_wday 是 0=周一 ... 6=周日，+1 取模正好
    挪成 1~6 / 0，和地图编号对齐。
    """
    return (time.localtime().tm_wday + 1) % 7


def load_map(weekday=None):
    """读当天地图，返回 29x29 的字符二维表（'#' '.' '+' 'T'）。"""
    weekday = current_weekday() if weekday is None else weekday
    if not 0 <= weekday <= 6:
        raise ValueError("weekday 只能是 0~6")
    path = os.path.join(_MAPS_DIR, "%d.json" % weekday)
    with open(path, encoding="utf-8") as fp:
        data = json.load(fp)
    if data.get("weekday") != weekday:
        raise ValueError("地图编号对不上：%s" % path)
    grid = data["grid"]
    if len(grid) != 29 or any(len(row) != 29 for row in grid):
        raise ValueError("地图不是 29x29：%s" % path)
    return [list(row) for row in grid]


class Graph:
    """房间图：节点在 (奇数, 奇数)，边穿过夹缝里的通道格。"""

    def __init__(self, grid):
        self.grid = grid
        self.rows, self.cols = len(grid), len(grid[0])
        self.adj = {}
        for row in range(1, self.rows, 2):
            for col in range(1, self.cols, 2):
                if grid[row][col] not in (".", "T"):
                    continue
                neighbors = []
                for dr, dc in ((1, 0), (0, 1), (-1, 0), (0, -1)):
                    tr, tc = row + 2 * dr, col + 2 * dc
                    if (self._inside(tr, tc)
                            and grid[row + dr][col + dc] == "+"
                            and grid[tr][tc] in (".", "T")):
                        neighbors.append((tr, tc))
                self.adj[(row, col)] = neighbors

    def _inside(self, row, col):
        return 0 <= row < self.rows and 0 <= col < self.cols

    def _next(self, cell):
        row, col = cell
        if row % 2 == 1 and col % 2 == 1:
            return self.adj.get(cell, ())
        if row % 2 == 1:
            cand = ((row, col - 1), (row, col + 1))
        elif col % 2 == 1:
            cand = ((row - 1, col), (row + 1, col))
        else:
            return ()
        return [c for c in cand
                if self._inside(*c) and self.grid[c[0]][c[1]] in (".", "T")]

    def path_dfs_all(self, start=_START):
        """深度优先走遍所有可达房间，返回一条完整方向串。

        先把图拆成一棵树（DFS 生成树），再按「前序进入 + 原路返回」展开，
        得到一条从起点出发、覆盖每个可达房间的走法。回头路是必须的：
        撞到死路只能退回来，这不是浪费，是 DFS 的本性。
        """
        start = tuple(start)
        if start not in self.adj:
            return []
        order = []          # [(from, to)] 每一条腿
        seen = {start}
        left = {c for c in self.adj if self.grid[c[0]][c[1]] == "T"}

        def dfs(cur):
            if not left:
                return True                  # 宝箱全收齐，不再往下走
            for nxt in self.adj.get(cur, ()):
                if nxt in seen:
                    continue
                seen.add(nxt)
                if self.grid[nxt[0]][nxt[1]] == "T":
                    left.discard(nxt)
                order.append((cur, nxt))
                if dfs(nxt):
                    return True
                order.append((nxt, cur))     # 原路退回
            return False

        dfs(start)
        return moves_of(order)

    def path_visit_all_treasures(self, start=_START):
        """走过全部宝箱的最短路线（先算两两最短路，再穷举顺序）。

        8 个宝箱 + 起点 = 9 个点，8! = 40320 种顺序全排列可穷举。
        每条边用 BFS 得到的最短步数，拼起来就是总步数最少的走法。
        """
        start = tuple(start)
        if start not in self.adj:
            return []
        tsp = [c for c in self.adj if self.grid[c[0]][c[1]] == "T"]
        if not tsp:
            return []
        nodes = [start] + tsp
        idx = {c: i for i, c in enumerate(nodes)}
        # 两两最短路（BFS 记录父节点，便于还原路径）
        dist = {}
        parent = {}
        for src in nodes:
            d, par = self._bfs(src)
            dist[src] = d
            parent[src] = par

        best_len, best_order = None, None
        for perm in permutations(tsp):
            order = [start] + list(perm)
            total = 0
            ok = True
            for a, b in zip(order, order[1:]):
                if b not in dist[a]:
                    ok = False
                    break
                total += dist[a][b]
            if not ok:
                continue
            if best_len is None or total < best_len:
                best_len, best_order = total, order

        if best_order is None:
            return []
        # 拼接每一段的实际路径
        legs = []
        for a, b in zip(best_order, best_order[1:]):
            seg = []
            cur = b
            while cur != a:
                seg.append(cur)
                cur = parent[a][cur]
            seg.append(a)
            legs.extend(reversed(seg))
        return moves_of(legs)

    def _bfs(self, src):
        from collections import deque
        dist = {src: 0}
        parent = {src: None}
        q = deque([src])
        while q:
            cur = q.popleft()
            for nxt in self.adj.get(cur, ()):
                if nxt in dist:
                    continue
                dist[nxt] = dist[cur] + 1
                parent[nxt] = cur
                q.append(nxt)
        return dist, parent

    def path_to_nearest_treasure(self, start=_START):
        """BFS 找最近的宝箱，返回路径（含起点和终点）。"""
        start = tuple(start)
        if not self._inside(*start) or self.grid[start[0]][start[1]] == "#":
            return []
        parent = {start: None}
        queue = deque([start])
        while queue:
            node = queue.popleft()
            if self.grid[node[0]][node[1]] == "T":
                path = []
                while node is not None:
                    path.append(node)
                    node = parent[node]
                return path[::-1]
            for nxt in self._next(node):
                if nxt not in parent:
                    parent[nxt] = node
                    queue.append(nxt)
        return []


def moves_of(path):
    """把路径相邻两格的方向差压成 'WASD' 串。"""
    out = []
    for (r0, c0), (r1, c1) in zip(path, path[1:]):
        if r1 > r0:
            out.append("S")
        elif r1 < r0:
            out.append("W")
        elif c1 > c0:
            out.append("D")
        elif c1 < c0:
            out.append("A")
    return "".join(out)

# ============================================================================
# 输入层：走 MFA 的 controller，后台发键，不抢前台
# ============================================================================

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
        _log("取帧失败：%s" % error)
        return None


def _controller(context):
    try:
        return context.tasker.controller
    except Exception:
        return None


def _prepare_keys(ctrl):
    """把 WASD 声明成后台托管键。

    只有托管键才会在窗口失焦时照样送进渲染进程；不声明就要求窗口有前台
    激活，那就会把游戏拉到前面。
    """
    try:
        ok = ctrl.set_background_managed_keys(list(_VK.values()))
        _log("后台托管键注册%s" % ("成功" if ok else "失败"))
        return bool(ok)
    except Exception as error:
        _log("后台托管键注册异常：%s" % error)
        return False


def _press(ctrl, ch):
    """发一次完整的按下→松开。CEF 收到一次 KEYDOWN 只走一格。"""
    vk = _VK[ch]
    ctrl.post_key_down(vk).wait()
    time.sleep(_KEY_HOLD)
    ctrl.post_key_up(vk).wait()


def find_role(frame, near=None, max_jump=220):
    """找角色：霍夫圆找那个圆形头像章，判据只看环上暗像素占比，不看颜色。

    角色跑动时帧带运动模糊，固定的 param2 会漏；所以 param2 从严到松多试几档，
    先严后松可以避免在亮通道上误认。

    near: 上一帧的位置。给了就只在它附近 150px 内找，防止把宝箱/装饰当成角色。

    返回 (x, y) 或 None。
    """
    try:
        import cv2
        import numpy as np
    except Exception:
        return None
    if frame is None:
        return None
    try:
        gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
        sub = gray[230:600, 190:1010]
        blur = cv2.medianBlur(sub, 5)
        for param2 in (28, 25, 22, 20):
            circles = cv2.HoughCircles(
                blur, cv2.HOUGH_GRADIENT,
                dp=1.2, minDist=40, param1=120, param2=param2,
                minRadius=16, maxRadius=30,
            )
            if circles is None:
                continue
            best = None
            for x, y, r in np.round(circles[0]).astype(int):
                gx, gy = int(x) + 190, int(y) + 230
                ring = np.zeros_like(gray)
                cv2.circle(ring, (gx, gy), int(r), 255, 2)
                vals = gray[ring > 0]
                if not vals.size:
                    continue
                dark = float((vals < 75).mean())
                if dark <= 0.45:
                    continue
                if near is not None:
                    if abs(gx - near[0]) > 150 or abs(gy - near[1]) > 150:
                        continue
                if best is None or dark > best[0]:
                    best = (dark, gx, gy)
            if best is not None:
                return (best[1], best[2])
    except Exception as error:
        _log("找角色失败：%s" % error)
    return None


def _find_hwnd():
    """找造梦盒子主窗口。MFA 的 controller 发不了键，只能用窗口消息。"""
    try:
        import ctypes
        from ctypes import wintypes
    except Exception:
        return 0
    user32 = ctypes.windll.user32
    found = [0]

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def _cb(hwnd, _lparam):
        if user32.IsWindowVisible(hwnd):
            buf = ctypes.create_unicode_buffer(256)
            user32.GetWindowTextW(hwnd, buf, 256)
            if "造梦盒子" in buf.value:
                found[0] = hwnd
        return True

    user32.EnumWindows(_cb, 0)
    return found[0]


def _reset_keys(hwnd):
    """把四个方向全部 KEYUP 一遍。

    上一次运行若在 KEYUP 之前中断，游戏会认为那个键一直按着，
    后面的 KEYDOWN 全部无效（实测：按住 4 秒角色一动不动）。
    """
    import ctypes
    user32 = ctypes.windll.user32
    for vk in _VK.values():
        scan = user32.MapVirtualKeyW(vk, 0)
        user32.PostMessageW(hwnd, 0x0101, vk, 1 | (scan << 16) | 0xC0000000)


def _key_down(context, ch):
    """走 MAA 的 controller 发键（interface.json 里 keyboard=PostMessage）。"""
    ctrl = _controller(context)
    if ctrl is not None:
        ctrl.post_key_down(_VK[ch]).wait()
        return True
    return False


def _key_up(context, ch):
    ctrl = _controller(context)
    if ctrl is not None:
        ctrl.post_key_up(_VK[ch]).wait()
        return True
    return False


def _send_key(hwnd, vk, hold):
    """按住 vk 共 hold 秒再松开。走 PostMessage，不动光标、不抢前台。

    必须是 PostMessage 而不是 SendMessage：CEF 的渲染进程不吃同步消息，
    SendMessage 发出去角色一动不动（实测），PostMessage 投到队列才生效。
    """
    import ctypes
    user32 = ctypes.windll.user32
    scan = user32.MapVirtualKeyW(vk, 0)
    user32.PostMessageW(hwnd, 0x0100, vk, 1 | (scan << 16))
    time.sleep(hold)
    user32.PostMessageW(hwnd, 0x0101, vk, 1 | (scan << 16) | 0xC0000000)


def _stopping(context):
    try:
        return bool(context.tasker.stopping)
    except Exception:
        return False


# ============================================================================
# 执行层
# ============================================================================

def walk(context, moves):
    """直接盯着角色在哪：算出这一整段的目标屏幕坐标，按住方向键走到目标点再松手。

    不累加「走了多远」，每 60ms 拿一次绝对坐标，跟目标点比，误差不累积。
    """
    total = len(moves)
    if not total:
        return True, 0, ""

    ctrl = _controller(context)
    if ctrl is None:
        _log("拿不到 controller，没法发键")
        return False, 0, "没有 controller"

    hwnd = _find_hwnd()
    if hwnd:
        _reset_keys(hwnd)          # 清掉上次残留的按键状态
        time.sleep(0.30)
    if not hwnd:
        _log("找不到造梦盒子窗口")
        return False, 0, "找不到窗口"
    _log("窗口句柄 %s" % hwnd)

    runs = []
    for ch in moves:
        if runs and runs[-1][0] == ch:
            runs[-1][1] += 1
        else:
            runs.append([ch, 1])
    _log("方向串共 %d 步，合并成 %d 段：%s"
         % (total, len(runs), " ".join("%s%d" % (c, n) for c, n in runs[:12])))

    pos = find_role(_frame(context))
    if pos is None:
        _log("开局认不到角色，先等一下")
        for _ in range(10):
            time.sleep(0.1)
            pos = find_role(_frame(context))
            if pos is not None:
                break
    if pos is None:
        return False, 0, "认不到角色"
    _log("开局角色在 %s" % (pos,))

    done = 0
    t0 = time.time()
    _log("共 %d 段，开始发键" % len(runs))
    for ch, count in runs:
        if _stopping(context):
            _log("任务已停止，走到第 %d/%d 步" % (done, total))
            return False, done, "任务已停止"

        dx, dy = _DIR[ch]
        need = (_CELL_PX_X if dx else _CELL_PX_Y) * count
        vk = _VK[ch]
        _log("段 %d/%d %s x%d 需要 %dpx 起点 %s"
             % (done, len(runs), ch, count, need, pos))
        # 按住这一段的方向，一直读位置，到点才松手
        _key_down(context, ch)
        last = pos
        last_got = 0
        t_grow = time.time()
        t_seg = time.time()
        try:
            while time.time() - t_seg < 2.5:
                if _stopping(context):
                    break
                cur = find_role(_frame(context))
                if cur is None:
                    time.sleep(0.05)
                    continue
                last = cur
                got = (cur[0] - pos[0]) * dx + (cur[1] - pos[1]) * dy
                if got >= need - _TOL_X:
                    break
                # 撞墙：本段总位移 0.8 秒没再增长
                if got <= last_got:
                    if time.time() - t_grow > 0.8:
                        _log("  %s x%d 撞墙 %s（%dpx 后不再前进）"
                             % (ch, count, cur, got))
                        break
                else:
                    last_got = got
                    t_grow = time.time()
                time.sleep(0.05)
        finally:
            _key_up(context, ch)

        _log("  %s x%d 需要 %dpx 实走 %dpx %.2fs"
             % (ch, count, need, (last[0] - pos[0]) * dx + (last[1] - pos[1]) * dy,
                time.time() - t_seg))
        pos = last
        time.sleep(_STEP_GAP)

        done += count
        if done % 20 == 0 or done >= total:
            _log("已走 %d/%d 步  %.1fs  位置 %s" % (done, total, time.time() - t0, pos))

    _log("全部 %d 步走完，耗时 %.1f 秒" % (total, time.time() - t0))
    return True, total, ""


# ============================================================================
# 收尾
# ============================================================================

def _click(context, x, y):
    """点一下（走 MFA 的 controller，坐标系是当前截图尺寸）。"""
    try:
        context.tasker.controller.post_click(int(x), int(y)).wait()
        return True
    except Exception as error:
        _log("点击 (%s, %s) 失败：%s" % (x, y, error))
        return False


def _bottom_back(context, tries=2):
    """点底部「返回」回主线地图。不碰右上角的叉（各界面含义不同）。"""
    if context is None:
        return
    frame = _frame(context)
    if frame is None:
        return
    h, w = frame.shape[:2]
    kx, ky = w / 1147.0, h / 720.0
    for round_ in range(tries):
        if _stopping(context):
            return
        x, y = int(608 * kx), int(690 * ky)
        _click(context, x, y)
        _log("收尾第 %d 轮：点底部返回 (%d, %d)" % (round_ + 1, x, y))
        time.sleep(0.8)


# ============================================================================
# CustomAction 入口
# ============================================================================

@AgentServer.custom_action("maze_route")
class MazeRoute(CustomAction):
    """按当天地图算一条收齐所有宝箱的最短路，一格一格走过去。"""

    def run(self, context, argv):
        weekday = current_weekday()
        moves = _ROUTES.get(weekday)
        if not moves:
            _log("第 %d 天没有预置路线" % weekday)
            return False
        _log("第 %d 天（%s），预置路线 %d 步，合并后直接走"
             % (weekday, "日一二三四五六"[weekday], len(moves)))

        started = time.time()
        try:
            ok, stopped_at, reason = walk(context, moves)
        except Exception as error:
            import traceback
            _log("walk 抛异常：%s" % error)
            _log(traceback.format_exc().replace("\n", " | ")[:600])
            return False
        cost = time.time() - started

        if not ok:
            _log("%s：停在第 %d/%d 步，耗时 %.1f 秒" % (reason, stopped_at, len(moves), cost))
            return False

        _log("路线走完，%d 步耗时 %.1f 秒" % (len(moves), cost))
        _bottom_back(context)
        return True
