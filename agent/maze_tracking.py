"""按当日格网定位，每次只规划到下一个转弯或宝箱。"""

from dataclasses import dataclass

from voyage.zmxy4_treasure_hunt.maze.navigation.grid import Grid
from voyage.zmxy4_treasure_hunt.maze.navigation.maze import Maze, ROAD, WALL
from voyage.zmxy4_treasure_hunt.maze.navigation.templates import load_weekday_map
from voyage.zmxy4_treasure_hunt.maze.vision.scene import Character, detect_walls


CELL_X, CELL_Y = 85.5, 77.5
DIRECTIONS = {"W": (0, -1), "S": (0, 1), "A": (-1, 0), "D": (1, 0)}


@dataclass(frozen=True)
class Position:
    cell: tuple
    x: float
    y: float
    score: float
    compared: int

    def delta(self, cell):
        return ((cell[1]-1)*CELL_X/2 - self.x, (cell[0]-1)*CELL_Y/2 - self.y)


@dataclass(frozen=True)
class Move:
    key: str
    distance: float
    chest: tuple | None = None


def _axis_move(x, y):
    if abs(x) > abs(y):
        return Move("D" if x > 0 else "A", abs(x))
    return Move("S" if y > 0 else "W", abs(y))


class RouteTracker:
    def __init__(self, weekday=None, directory=None):
        template = load_weekday_map(weekday, directory)
        self.weekday = template.weekday
        self.model = Maze(620, 344, template.cells)
        self.cells = self.model.layout

    def discard(self, chest):
        # 只修改本轮搜索的目标，房间连通关系和定位底图不变。
        self.model.maze[chest] = ROAD

    def plan(self, pos, blocked=False):
        path = self.model.graph.bfs(pos.cell)
        if not path:
            raise RuntimeError("没有可达的剩余宝箱，未确认领奖")
        if len(path) == 1:
            # 已在宝箱房间，靠近中心后等结果，不能以到达代替领奖。
            move = _axis_move(*pos.delta(pos.cell))
            return Move(move.key, move.distance if move.distance > 8 else 0, pos.cell)

        horizontal = path[1][0] == pos.cell[0]
        fixed_axis = 0 if horizontal else 1
        x, y = pos.delta(pos.cell)
        correction = _axis_move(0, y) if horizontal else _axis_move(x, 0)
        if correction.distance > (6 if blocked else 16):
            return correction

        end = path[1]
        for cell in path[2:]:
            if cell[fixed_axis] != pos.cell[fixed_axis]:
                break
            end = cell
        x, y = pos.delta(end)
        move = _axis_move(x, 0) if horizontal else _axis_move(0, y)
        dx, dy = DIRECTIONS[move.key]
        # 尽头让墙挡住，侧路略早松键。下一帧从实际落点重新算。
        wall = self.cells[end[0]+dy, end[1]+dx] == WALL
        distance = max(8, move.distance + (16 if wall else -6))
        return Move(move.key, distance, end if end == path[-1] else None)

    def locate(self, scene):
        if scene is None:
            return None
        restored, pos, radius = scene
        player = Character(*pos, round(radius * 1.4), radius)
        # 标准视区的格距固定。稀疏墙面不一定能同时观测到宽、窄两种间隔。
        grid = Grid(620, 344)
        grid.interval0x = grid.interval0y = 10.5
        grid.interval1x, grid.interval1y = CELL_X - grid.interval0x, CELL_Y - grid.interval0y
        try:
            walls = detect_walls(restored.image, player, restored.valid_pixels)
            grid.update(walls.vertical_lines, walls.horizontal_lines)
            view, local, _ = grid.analyze(walls.image, pos, (), walls.valid_pixels)
        except ValueError:
            return None

        # 用可见墙面独立比对全部同奇偶位置。
        candidates = []
        h, w = view.shape
        for r in range(1-int(grid.horizontal_start_small), self.cells.shape[0]-h+1, 2):
            for c in range(1-int(grid.vertical_start_small), self.cells.shape[1]-w+1, 2):
                cell = r + int(local[0]), c + int(local[1])
                if self.cells[cell] == WALL:
                    continue
                match = self.model.comparison(view, (r, c))
                if match["compared_cells"] >= 20:
                    candidates.append((match["score"], cell, match["compared_cells"]))
        if not candidates:
            return None
        candidates.sort(reverse=True)
        score, cell, compared = candidates[0]
        if score < .88 or (len(candidates) > 1 and score - candidates[1][0] < .06):
            return None
        row, col = local
        center_x = (grid.vertical_lines[col] + grid.vertical_lines[col+1]) / 2
        center_y = (grid.horizontal_lines[row] + grid.horizontal_lines[row+1]) / 2
        return Position(cell, (cell[1]-1)*CELL_X/2 + pos[0]-center_x,
                        (cell[0]-1)*CELL_Y/2 + pos[1]-center_y, score, compared)
