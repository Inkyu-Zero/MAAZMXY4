"""Restore visible stage icons on source-calibrated, scrollable normal maps."""
from functools import lru_cache
import json
from pathlib import Path

from . import NavigationError

DATA = Path(__file__).resolve().parents[1] / 'data/navigation/stage-scroll.json'


@lru_cache(maxsize=1)
def _recipes():
    return {item['target']: item for item in json.loads(DATA.read_text(encoding='utf8'))['maps']}


def has_standard_view(target):
    return any(key in _recipes().get(target, {}) for key in ('end_x', 'end_y'))


def wait_stage_ready(context, navigator, target):
    """Observe a temporarily missing icon using the navigator's current frame."""
    navigator._check()
    remaining = max(1, int((navigator.deadline-navigator.clock())*1000))
    navigator.log('等待关卡图标稳定：仅重新识别，不发送点击。')
    result=navigator.wait_for(['Nav_CachedModal',target],min(1200,remaining))
    navigator._check()
    # A modal can also end the wait. The caller must re-localize the full scene
    # before it can return success or attempt a guarded viewport restoration.
    return result is not None


def restore_stage_view(context, navigator, target):
    recipe = _recipes().get(target)
    if recipe is None:
        return False
    # Locate, terrain and the actual drag share a single current observation.
    if getattr(navigator,'deadline',None) is None:
        navigator.deadline = navigator.clock() + 120
    previous_guard_box = None
    reversed_once = False
    for step in range(recipe['max_steps'] + 1):
        navigator._check()
        state = navigator.locate()
        if state == 'task_destination':
            return True
        if state not in ('map',):
            return False
        if step == recipe['max_steps']:
            return False
        guard = navigator.recognize(recipe['drag_node'])
        navigator._check()
        if not guard.hit:
            navigator.log('大地图视野未恢复：未确认地图、普通模式或可拖动地形，已停止。')
            return False
        navigator.log(f"恢复大地图视野：{recipe['task']}（{step+1}/{recipe['max_steps']}）")
        endpoint = any(key in recipe for key in ('end_x', 'end_y'))
        if endpoint:
            # Only this freshly recognized non-interactive terrain supplies the
            # press point. A directional gesture approaches the requested edge;
            # no scroll-offset estimate or old click coordinate is retained.
            x, y, width, height = guard.box
            cx, cy = int(x + width // 2), int(y + height // 2)
            end_x, end_y = recipe.get('end_x', cx), recipe.get('end_y', cy)
            # In a 1147 x 720 frame the final two town6 landmarks have
            # centers at x=796 (client) or x=815 (reference render).
            # When the map clamps, dragging through y=185 can press S66.
            # Keep the end below its padded bottom. Reversal still uses
            # only a fresh, unchanged terrain hit on the next observation.
            if recipe.get('town') == 'town6' and 768 <= cx <= 848:
                end_y = max(end_y, 220)
            # An entry window in the middle of a tall map can be unreachable
            # while the map already rests at the far edge the usual gesture
            # approaches. A frame whose terrain guard did not move is that
            # boundary: retract once so the icon returns to the window. This
            # only applies to recipes that opt in; all other maps keep their
            # original single-direction gestures.
            unchanged = previous_guard_box is not None and tuple(guard.box) == previous_guard_box
            if recipe.get('reverse_end_y') is not None and unchanged and not reversed_once:
                navigator.log('大地图已到边界：反向拖动一次，让关卡图标回到识别区域。')
                end_x, end_y = recipe.get('end_x', cx), recipe['reverse_end_y']
                reversed_once = True
            override = {recipe['drag_node']: {'action': {'type': 'Swipe', 'param': {
                'begin': [cx, cy, 1, 1], 'end': [end_x, end_y, 1, 1],
                'begin_offset': [0, 0, 0, 0], 'end_offset': [0, 0, 0, 0]}}}}
            result = navigator.perform(recipe['drag_node'],guard,pipeline_override=override)
        else:
            result = navigator.perform(recipe['drag_node'],guard)
        navigator._check()
        if not result:
            raise NavigationError('大地图拖动未确认，已停止。', reason='transition_failed')
        if endpoint:
            previous_guard_box = tuple(guard.box)
            # Native swipe already includes its transition delay. The target
            # includes the map guard, so one new frame also rejects mis-entry.
            if navigator.recognize(target).hit:
                return True
            # A game frame can miss part of a gesture. Re-localize and match
            # safe terrain on the new frame before the one corrective swipe.
            # Mis-entry, dialogs and missing terrain never receive a blind drag.
            continue
        navigator._settle()
    return False
